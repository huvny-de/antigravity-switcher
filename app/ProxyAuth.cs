using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app;

// Only the endpoint and a random reference may cross the catalog boundary.
internal sealed class ProxyLogin
{
    public string Endpoint { get; }
    public string User { get; }
    public string Password { get; }

    public ProxyLogin(string endpoint, string user, string password)
    {
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password) ||
            user.Any(char.IsControl) || password.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(user) > 255 || Encoding.UTF8.GetByteCount(password) > 255 ||
            (!endpoint.StartsWith("socks5://", StringComparison.Ordinal) && user.Contains(':')))
            throw new ProxyFailure("Nhập đủ tên đăng nhập và mật khẩu proxy, tối đa 255 byte mỗi ô.");
        Endpoint = endpoint;
        User = user;
        Password = password;
    }

    public static (string Endpoint, ProxyLogin? Login) Parse(string input)
    {
        var value = input.Trim();
        if (value.Length == 0) return ("", null);
        if (value.Length > 4096 || value.Any(char.IsControl))
            throw new ProxyFailure("Định dạng proxy không hợp lệ.");
        var scheme = Regex.Match(value, @"\A(?:https?|socks5)://", RegexOptions.IgnoreCase);
        string prefix = scheme.Success ? scheme.Value : "http://";
        var authority = value[scheme.Length..];
        int at = authority.LastIndexOf('@');
        var parts = Regex.Match(authority, @"\A(?<host>\[[0-9a-fA-F:]+\]|[a-zA-Z0-9.-]+):(?<port>[0-9]{1,5}):(?<user>[^:]+):(?<pass>.*)\z");
        string endpoint, user, password;
        if (parts.Success)
        {
            endpoint = SessionLaunch.NormalizeProxy(prefix + parts.Groups["host"].Value + ":" + parts.Groups["port"].Value);
            user = parts.Groups["user"].Value;
            password = parts.Groups["pass"].Value;
        }
        else if (at >= 0)
        {
            var info = authority[..at];
            int colon = info.IndexOf(':');
            if (colon < 1 || Regex.IsMatch(info, @"%(?![0-9a-fA-F]{2})"))
                throw new ProxyFailure("Dùng user:pass@máy-chủ:cổng hoặc nhập riêng tên và mật khẩu.");
            endpoint = SessionLaunch.NormalizeProxy(prefix + authority[(at + 1)..]);
            user = Uri.UnescapeDataString(info[..colon]);
            password = Uri.UnescapeDataString(info[(colon + 1)..]);
        }
        else return (SessionLaunch.NormalizeProxy(value), null);
        return (endpoint, new ProxyLogin(endpoint, user, password));
    }
}

internal sealed class ProxyVault(Func<string, string?> read, Func<string, string, bool> write, Func<string, bool> delete)
{
    public static readonly ProxyVault Windows = new(WinCredNative.Read,
        (target, value) => WinCredNative.Write(target, "AntigravitySwitcher", value), WinCredNative.Delete);

    private readonly ConcurrentDictionary<string, ProxyLogin> _pending = new();
    private static string Target(string id) => "AntigravitySwitcher:proxy:" + id;
    private static ProxyFailure Missing() => new("Thiếu thông tin xác thực proxy. Hãy nhập lại user và mật khẩu trong Mở phiên.");

    public static (string Endpoint, string? Id) Split(string route)
    {
        int separator = route.IndexOf('#');
        string address = separator < 0 ? route : route[..separator];
        string? id = separator < 0 ? null : route[(separator + 1)..];
        if (id != null && !Guid.TryParseExact(id, "N", out _)) throw Missing();
        string endpoint;
        try { endpoint = SessionLaunch.NormalizeProxy(address); }
        catch (InvalidOperationException) { throw new ProxyFailure("Proxy không hợp lệ. Kiểm tra địa chỉ và cổng."); }
        if (route.Length > 0 && endpoint.Length == 0) throw Missing();
        return (endpoint, id);
    }

    public string Stage(ProxyLogin login)
    {
        string id = Guid.NewGuid().ToString("N");
        _pending[id] = login;
        return id;
    }

    public ProxyLogin Load(string id, string endpoint)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw Missing();
        try
        {
            if (!_pending.TryGetValue(id, out var login))
                login = JsonSerializer.Deserialize<ProxyLogin>(read(Target(id)) ?? "null");
            if (login == null || login.Endpoint != endpoint) throw Missing();
            return login;
        }
        catch (Exception ex) when (ex is JsonException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            throw Missing();
        }
    }

    public bool Persist(SessionPreferences preferences)
    {
        var (endpoint, id) = Split(preferences.Route);
        if (id == null) return false;
        var login = Load(id, endpoint);
        if (!_pending.ContainsKey(id)) return false;
        if (!write(Target(id), JsonSerializer.Serialize(login)))
            throw new ProxyFailure("Không lưu được xác thực proxy vào Windows Credential Manager.");
        _pending.TryRemove(id, out _);
        return true;
    }

    public void Discard(string? id)
    {
        if (id != null && _pending.TryRemove(id, out _)) ProxyRelay.Stop(id);
    }

    public void Forget(string? id)
    {
        if (id == null || !Guid.TryParseExact(id, "N", out _)) return;
        _pending.TryRemove(id, out _);
        ProxyRelay.Stop(id);
        if (read(Target(id)) != null && !delete(Target(id)))
            throw new ProxyFailure("Không xóa được xác thực proxy khỏi Windows Credential Manager.");
    }
}
