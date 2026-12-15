using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace app;

internal enum SessionLogin { SignedOut, Matching, Different }

internal static class SessionLaunch
{
    public const string SecondaryFlag = "--session-window";
    // crbug.com/541310282: either Autofill feature can trigger an OS password
    // check during startup, before the first page is loaded on Windows.
    internal const string BrowserAutofillSwitch =
        "--disable-features=AutofillAiWalletPrivatePasses,AutofillAmbientAutofill";
    // A non-empty, non-routable allowlist avoids the Windows intranet default.
    internal const string BrowserAuthSwitch = "--auth-server-allowlist=switcher-no-sso.invalid";
    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string Programs => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string ProgramsX86 => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string WindowsSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("Không xác định được người dùng Windows.");
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string AccountKey(string email) => Hash(email.Trim().ToUpperInvariant());

    public static string NormalizeEmail(string input)
    {
        string email = input.Trim();
        if (!email.Contains('@')) email += "@gmail.com";
        if (email.Length > 254 || !Regex.IsMatch(email,
            @"\A[a-zA-Z0-9_+-]+(?:\.[a-zA-Z0-9_+-]+)*@(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?\.)+[a-zA-Z]{2,63}\z",
            RegexOptions.NonBacktracking) || email.IndexOf('@') > 64)
            throw new InvalidOperationException("Nhập địa chỉ Gmail hợp lệ, ví dụ tenban@gmail.com.");
        return email.ToLowerInvariant();
    }

    // A single explicit endpoint, never a proxy list, direct fallback or URL containing secrets.
    public static string NormalizeProxy(string? input)
    {
        string value = input?.Trim() ?? "";
        if (value.Length == 0) return "";
        if (!value.Contains("://")) value = "http://" + value;
        if (value.Length > 320 || !Regex.IsMatch(value,
                @"\A(?:https?|socks5)://(?:[a-z0-9.-]+|\[[0-9a-f:]+\]):[0-9]{1,5}/?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Port is < 1 or > 65535 || uri.HostNameType == UriHostNameType.Basic)
            throw new InvalidOperationException(
                "Địa chỉ proxy không hợp lệ. Kiểm tra giao thức, máy chủ và cổng.");
        return $"{uri.Scheme}://{uri.Host}:{uri.Port}";
    }

    public static void ConfigureEnvironment(ProcessStartInfo start, string proxy)
    {
        foreach (string name in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "GOOGLE_APPLICATION_CREDENTIALS",
            "AGY_ADC_AUTH", GoogleAccountService.ClientIdVariable, GoogleAccountService.ClientSecretVariable })
            start.Environment.Remove(name);

        string endpoint = ProxyRelay.ExternalEndpoint(proxy);
        if (endpoint.Length == 0) return;
        // Replace inherited bypass rules, including differently cased environment keys.
        foreach (var name in start.Environment.Keys.Where(k => k.Equals("no_proxy", StringComparison.OrdinalIgnoreCase)
                     || k.Equals("all_proxy", StringComparison.OrdinalIgnoreCase)
                     || k.Equals("https_proxy", StringComparison.OrdinalIgnoreCase)
                     || k.Equals("http_proxy", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
            start.Environment[name] = endpoint;
        start.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
    }

    public static async Task<int> ProbeProxyAsync(string proxy, CancellationToken token)
    {
        string endpoint = AccountNetwork.Endpoint(proxy);
        if (endpoint.Length == 0) throw new InvalidOperationException("Nhập địa chỉ proxy cần kiểm tra.");
        using var http = AccountNetwork.CreateClient(endpoint);
        http.Timeout = TimeSpan.FromSeconds(10);
        using var request = new HttpRequestMessage(HttpMethod.Head, "https://accounts.google.com/");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        return (int)response.StatusCode;
    }

    private static string? ReadEmail(CliResponse status)
    {
        if (status.ExitCode == 1) return null;
        // Some CLI builds write the status line to stderr. Never display raw output
        // from a sign-in command, which can include an OAuth URL or a code.
        var output = string.IsNullOrWhiteSpace(status.Output) ? status.Diagnostics : status.Output;
        var text = Regex.Replace(output, @"\x1B\[[0-9;]*m", "").Trim();
        var match = Regex.Match(text, @"\ASigned in as ([^\s@()]+@[^\s@()]+) \(Google OAuth\)\.?\z");
        if (status.ExitCode != 0 || !match.Success)
            throw new InvalidOperationException("Không xác nhận được email Google qua agy login --status.");
        return match.Groups[1].Value;
    }

    public static SessionLogin ReadLogin(CliResponse status, string key)
    {
        string? email = ReadEmail(status);
        if (email == null) return SessionLogin.SignedOut;
        return AccountKey(email) == key ? SessionLogin.Matching : SessionLogin.Different;
    }

    public static async Task<SessionLogin> CheckAsync(string key, string proxy, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var cli = new AntigravityCli(AntigravityCli.FindExecutable(), Home, proxy);
        return ReadLogin(await cli.RunAsync(["login", "--status"], timeout.Token), key);
    }

    // This flow runs only in the isolated worker. An occupied account is never signed out.
    internal static async Task<bool> StartAuthorizationAsync(LoginPortal portal, Func<Task<SessionLogin>> check,
        Func<CancellationToken, Task<int>> runCli, Action startDesktop, CancellationToken cancellation,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var state = await check();
        cancellation.ThrowIfCancellationRequested();
        if (state == SessionLogin.Matching) return true;
        if (state == SessionLogin.Different)
            throw new InvalidOperationException("Môi trường riêng đang đăng nhập email khác. Hãy dùng môi trường trống. Không đăng xuất tài khoản hiện có.");
        if (portal == LoginPortal.Desktop)
        {
            startDesktop();
            return false; // The desktop flow is completed interactively, including any QR challenge.
        }
        var exitCode = await runCli(cancellation);
        await ConfirmCliAsync(exitCode, check, cancellation, delay);
        return true;
    }

    internal static async Task ConfirmCliAsync(int exitCode, Func<Task<SessionLogin>> current,
        CancellationToken cancellation, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        // A delayed keyring write can make the first --status return signed out.
        // Poll only status. Never reuse a code or repeat the interactive login.
        foreach (var milliseconds in new[] { 0, 400, 900, 1800, 3000 })
        {
            cancellation.ThrowIfCancellationRequested();
            if (milliseconds > 0) await delay(TimeSpan.FromMilliseconds(milliseconds), cancellation);
            var state = await current();
            cancellation.ThrowIfCancellationRequested();
            if (state == SessionLogin.Different)
                throw new InvalidOperationException("agy xác nhận email khác. Đã dừng và chưa lưu hồ sơ.");
            if (exitCode != 0)
                throw new InvalidOperationException($"agy login kết thúc với mã lỗi {exitCode}. Kiểm tra thông báo trong agy và proxy. Nếu thử lại, dùng liên kết và mã mới của cùng lần đăng nhập.");
            if (state == SessionLogin.Matching) return;
        }
        throw new InvalidOperationException("agy login đã đóng nhưng agy login --status vẫn báo chưa đăng nhập sau 5 lần kiểm tra. Kiểm tra phiên Windows rồi thử lại.");
    }

    private static ProcessStartInfo Command(string exe, string folder, string proxy)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = folder };
        ConfigureEnvironment(start, proxy);
        return start;
    }

    public static ProcessStartInfo Terminal(string exe, string folder, string proxy, bool oauth)
    {
        var start = Command(exe, folder, proxy);
        if (oauth)
        {
            // The visible agy console owns the entire exchange, including the authorization code.
            start.ArgumentList.Add("login");
            start.ArgumentList.Add("--no-browser");
        }
        return start;
    }

    public static string? FindBrowser(bool edge)
    {
        string relative = edge ? @"Microsoft\Edge\Application\msedge.exe" : @"Google\Chrome\Application\chrome.exe";
        return new[] { Programs, ProgramsX86, Local }.Where(root => root.Length != 0)
            .Select(root => Path.Combine(root, relative)).FirstOrDefault(File.Exists);
    }

    public static string FindDesktop() =>
        new[] { Path.Combine(Local, "Programs", "antigravity", "Antigravity.exe"),
                Path.Combine(Programs, "Antigravity", "Antigravity.exe"),
                Path.Combine(Programs, "Google", "Antigravity", "Antigravity.exe") }
            .FirstOrDefault(File.Exists)
        ?? throw new InvalidOperationException("Chưa cài Antigravity Desktop cho người dùng Windows này.");

    // A running browser reuses its original proxy. Give each account/endpoint its own directory.
    public static ProcessStartInfo Window(string exe, string key, SessionPreferences options, bool desktop)
    {
        string proxy = ProxyRelay.ExternalEndpoint(options.Route);
        var start = Command(exe, Home, proxy);
        string product = desktop ? "Desktop" : options.UseEdge ? "Edge" : "Chrome";
        string folder = Path.Combine(Local, "AntigravitySwitcher", "Sessions", product, Hash(key + "|" + options.Route));
        start.ArgumentList.Add("--user-data-dir=" + folder);
        if (proxy.Length > 0)
        {
            start.ArgumentList.Add("--proxy-server=" + proxy);
            start.ArgumentList.Add("--disable-quic");
            start.ArgumentList.Add("--force-webrtc-ip-handling-policy=disable_non_proxied_udp");
        }
        if (!desktop)
        {
            start.ArgumentList.Add(BrowserAutofillSwitch);
            start.ArgumentList.Add(BrowserAuthSwitch);
            start.ArgumentList.Add("--no-first-run");
            start.ArgumentList.Add("--no-default-browser-check");
            start.ArgumentList.Add("--new-window");
            start.ArgumentList.Add("about:blank");
        }
        return start;
    }

    public static ProcessStartInfo AnotherUser(string key, SessionPreferences options)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Thiếu đường dẫn Switcher.");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = true, Verb = "runasuser", WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        string proxy = AccountNetwork.Endpoint(options.Proxy);
        // A different Windows account must supply its own proxy login.
        if (options.ProxyAuthId != null) proxy = "auth+" + proxy;
        foreach (string arg in new[] { SecondaryFlag, WindowsSid(), key, options.UseEdge ? "edge" : "chrome",
                     proxy.Length == 0 ? "-" : proxy })
            start.ArgumentList.Add(arg);
        return start;
    }

    public static (string Key, SessionPreferences Options) ParseSecondary(string[] args, string currentSid)
    {
        if (args is not [SecondaryFlag, var sourceSid, var key, "chrome" or "edge", var proxy] ||
            !Regex.IsMatch(key, @"\A[A-F0-9]{64}\z") || !Regex.IsMatch(sourceSid, @"\AS-[0-9-]+\z"))
            throw new InvalidOperationException("Thông tin mở phiên không hợp lệ.");
        if (sourceSid == currentSid)
            throw new InvalidOperationException("Hãy chọn một người dùng Windows khác để tách phiên đăng nhập.");
        bool requiresLogin = proxy.StartsWith("auth+", StringComparison.Ordinal);
        string endpoint = requiresLogin ? NormalizeProxy(proxy[5..]) : proxy == "-" ? "" : NormalizeProxy(proxy);
        if (requiresLogin && endpoint.Length == 0) throw new ProxyFailure();
        return (key, new SessionPreferences(endpoint, args[3] == "edge", requiresLogin ? Guid.Empty.ToString("N") : null));
    }
}
