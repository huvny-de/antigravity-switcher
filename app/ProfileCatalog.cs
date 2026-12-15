using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace app;

internal enum ProfileGrouping { None, CreatedOn, Tag }

internal sealed record ModelTestResult(string Model, DateTimeOffset TestedAt, long DurationMs, string? Error);

internal sealed record ProxyTestResult(DateTimeOffset TestedAt, long DurationMs, int? StatusCode, bool TimedOut = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Success => StatusCode is >= 200 and < 400;

    public string Label() => Success ? "✓ OK" : StatusCode is int code ? $"HTTP {code}"
        : TimedOut ? "Hết thời gian" : "Lỗi kết nối";

    public string Description() => StatusCode == 407 ? "Proxy từ chối xác thực. Kiểm tra user, mật khẩu và loại proxy."
        : StatusCode is int code ? $"accounts.google.com trả về HTTP {code}."
        : TimedOut ? "Hết thời gian chờ kết nối qua proxy."
        : "Không kết nối được tới accounts.google.com qua proxy. Kiểm tra địa chỉ, cổng và quyền truy cập.";
}

internal sealed record SessionPreferences(string Proxy, bool UseEdge, string? ProxyAuthId = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Route => ProxyAuthId == null ? Proxy : Proxy + "#" + ProxyAuthId;
}

internal sealed record ProfileDetails(DateOnly? CreatedOn, bool Estimated, string? Tag = null,
    ModelTestResult? LastTest = null, bool Favorite = false, string? Note = null,
    SessionPreferences? Session = null, ProxyTestResult? LastProxyTest = null)
{
    public string DateLabel => CreatedOn?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "Chưa rõ ngày";
    public string TagLabel => Tag ?? "Chưa gán nhóm";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasTestError => LastTest?.Error != null;
}

internal sealed record ProfileGroup(string? Title, IReadOnlyList<string> Targets);

/// <summary>Local profile metadata. Neither account names nor session data belong in this file.</summary>
internal sealed class ProfileCatalog
{
    private readonly string? _path;
    private readonly Dictionary<string, ProfileDetails> _entries;
    private bool _dirty;
    public bool CanPersist => _path != null;
    public bool HasProxy => _entries.Values.Any(entry => !string.IsNullOrEmpty(entry.Session?.Proxy));

    public ProfileCatalog(string? path = null)
    {
        _path = path;
        if (path == null)
        {
            _entries = new();
            return;
        }
        try
        {
            _entries = JsonSerializer.Deserialize<Dictionary<string, ProfileDetails>>(File.ReadAllText(path))
                ?? throw new JsonException("Thiếu dữ liệu nhóm.");
            ValidateProxySettings();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _entries = new();
        }
    }

    private void ValidateProxySettings()
    {
        foreach (var details in _entries.Values)
        {
            if (details == null) throw new JsonException("Dữ liệu nhóm không hợp lệ.");
            if (details.Session is not { } session) continue;
            // Refuse inline secrets even if the file was edited outside the UI.
            try
            {
                if (session.Proxy == null || SessionLaunch.NormalizeProxy(session.Proxy) != session.Proxy ||
                    (session.ProxyAuthId != null && (session.Proxy.Length == 0 || !Guid.TryParseExact(session.ProxyAuthId, "N", out _))))
                    throw new JsonException("Cấu hình proxy không hợp lệ.");
            }
            catch (InvalidOperationException) { throw new JsonException("Cấu hình proxy không hợp lệ."); }
        }
    }

    private static string Key(string target) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant())));

    public ProfileDetails Get(string target) =>
        _entries.GetValueOrDefault(Key(target)) ?? new ProfileDetails(null, false);

    // The first observed write date is only an estimate for profiles predating this catalog.
    // Later token updates must never move a profile into a different day.
    public void Remember(string target, DateOnly? date, bool estimated = false)
    {
        var key = Key(target);
        if (_entries.TryGetValue(key, out var details))
        {
            // A proxy policy may predate the first verified save.
            if (details.CreatedOn != null || date == null) return;
            _entries[key] = details with { CreatedOn = date, Estimated = estimated };
        }
        else _entries[key] = new ProfileDetails(date, estimated && date.HasValue);
        _dirty = true;
    }

    public void Rename(string source, string destination)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(source, destination)) return;
        if (_entries.Remove(Key(source), out var details))
        {
            var key = Key(destination);
            if (!_entries.TryAdd(key, details) && !string.IsNullOrEmpty(details.Session?.Proxy)
                && string.IsNullOrEmpty(_entries[key].Session?.Proxy))
                _entries[key] = _entries[key] with { Session = details.Session, LastProxyTest = null };
            _dirty = true;
        }
    }

    public void Remove(string target) => _dirty |= _entries.Remove(Key(target));

    public void RecordTest(string target, ModelTestResult result)
    {
        _entries[Key(target)] = Get(target) with { LastTest = result };
        _dirty = true;
    }

    public void SetSessionPreferences(string target, SessionPreferences preferences)
    {
        var previous = Get(target);
        _entries[Key(target)] = previous with
        {
            Session = preferences,
            LastProxyTest = previous.Session?.Route == preferences.Route ? previous.LastProxyTest : null
        };
        _dirty = true;
    }

    public bool TryRecordProxyTest(string target, string proxy, ProxyTestResult result)
    {
        var details = Get(target);
        // A profile can be edited, removed or tested again while a connection is pending.
        if (string.IsNullOrWhiteSpace(proxy) || details.Session?.Route != proxy ||
            details.LastProxyTest?.TestedAt > result.TestedAt) return false;
        _entries[Key(target)] = details with { LastProxyTest = result };
        _dirty = true;
        return true;
    }

    public void ToggleFavorite(string target)
    {
        var details = Get(target);
        _entries[Key(target)] = details with { Favorite = !details.Favorite };
        _dirty = true;
    }

    public void Edit(string target, string tag, DateOnly? correctedDate = null, string? note = null)
    {
        var details = Get(target);
        _entries[Key(target)] = details with
        {
            Tag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim(),
            Note = note == null ? details.Note : string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedOn = correctedDate ?? details.CreatedOn,
            Estimated = correctedDate == null && details.Estimated
        };
        _dirty = true;
    }

    public IEnumerable<ProfileGroup> Group(IEnumerable<string> targets, ProfileGrouping mode)
    {
        var rows = targets.Select(target => (Target: target, Details: Get(target)));
        return mode switch
        {
            ProfileGrouping.CreatedOn => rows.GroupBy(r => r.Details.CreatedOn)
                .OrderByDescending(g => g.Key)
                .Select(g => new ProfileGroup(g.First().Details.DateLabel, g.Select(r => r.Target).ToList())),
            ProfileGrouping.Tag => rows.GroupBy(r => r.Details.Tag, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key == null)
                .ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(g => new ProfileGroup(g.First().Details.TagLabel, g.Select(r => r.Target).ToList())),
            _ => [new ProfileGroup(null, targets.ToList())]
        };
    }

    public void Save()
    {
        if (!_dirty || _path == null) return;
        ValidateProxySettings();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_entries));
            File.Move(temp, _path, overwrite: true);
            _dirty = false;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
