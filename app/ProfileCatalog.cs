using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace app;

internal enum ProfileGrouping { None, CreatedOn, Tag }

internal sealed record ProfileDetails(DateOnly? CreatedOn, bool Estimated, string? Tag = null)
{
    public string DateLabel => CreatedOn?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "Chưa rõ ngày";
    public string TagLabel => Tag ?? "Chưa gán nhóm";
}

internal sealed record ProfileGroup(string? Title, IReadOnlyList<string> Targets);

/// <summary>Local organization only. Neither account names nor session data belong in this file.</summary>
internal sealed class ProfileCatalog
{
    private readonly string? _path;
    private readonly Dictionary<string, ProfileDetails> _entries;
    private bool _dirty;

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
            if (_entries.Values.Any(details => details is null))
                throw new JsonException("Dữ liệu nhóm không hợp lệ.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _entries = new();
        }
    }

    private static string Key(string target) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant())));

    public ProfileDetails Get(string target) =>
        _entries.GetValueOrDefault(Key(target)) ?? new ProfileDetails(null, false);

    // The first observed write date is only an estimate for profiles predating this catalog.
    // Later token updates must never move a profile into a different day.
    public void Remember(string target, DateOnly? date, bool estimated = false) =>
        _dirty |= _entries.TryAdd(Key(target), new ProfileDetails(date, estimated && date.HasValue));

    public void Rename(string source, string destination)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(source, destination)) return;
        if (_entries.Remove(Key(source), out var details))
        {
            _entries.TryAdd(Key(destination), details);
            _dirty = true;
        }
    }

    public void Remove(string target) => _dirty |= _entries.Remove(Key(target));

    public void Edit(string target, string tag, DateOnly? correctedDate = null)
    {
        var details = Get(target);
        _entries[Key(target)] = details with
        {
            Tag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim(),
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
