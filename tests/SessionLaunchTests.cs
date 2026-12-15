using app;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class SessionLaunchTests
{
    private const string Email = "test@example.test";
    private const string Proxy = "http://127.0.0.1:8181";
    private static readonly string Key = SessionLaunch.AccountKey(Email);

    [Theory]
    [InlineData(" ", "")]
    [InlineData("127.0.0.1:8181", Proxy)]
    [InlineData(" HTTPS://Host.Example:443/ ", "https://host.example:443")]
    [InlineData("socks5://[::1]:1080", "socks5://[::1]:1080")]
    public void AcceptsOnlySingleProxyEndpoints(string input, string expected) =>
        Assert.Equal(expected, SessionLaunch.NormalizeProxy(input));

    [Theory]
    [InlineData("http://user:password@host:1234")]
    [InlineData("127.0.0.1:1000:user:pass")]
    [InlineData("http://host:80,direct://")]
    [InlineData("host:8080;direct://")]
    [InlineData("https://example.test")]
    [InlineData("http://host:80/config")]
    [InlineData("http://host:80?pass=abc")]
    [InlineData("socks5://host:0")]
    [InlineData("host:65536")]
    [InlineData("file://host:80")]
    [InlineData("localhost:80 --flag")]
    public void RejectsSecretsInvalidPortsAndProxyFallbacks(string text) =>
        Assert.Throws<InvalidOperationException>(() => SessionLaunch.NormalizeProxy(text));

    [Fact]
    public async Task ProxyProbeUsesTheSpecifiedLocalProxyAndStopsIfItRefusesTheTunnel()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var probe = SessionLaunch.ProbeProxyAsync($"http://{proxy.LocalEndpoint}", timeout.Token);
        using var client = await proxy.AcceptTcpClientAsync(timeout.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        var line = await reader.ReadLineAsync(timeout.Token);
        Assert.Equal("CONNECT accounts.google.com:443 HTTP/1.1", line);
        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(timeout.Token)))
            Assert.DoesNotContain("Authorization", line, StringComparison.OrdinalIgnoreCase);
        await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), timeout.Token);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => probe);
    }

    [Fact]
    public async Task VerifyingAnAddedAccountUsesItsProxyAndDoesNotFallBackToDirectAccess()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        const string blob = """{"token":{"access_token":"fake-for-test","refresh_token":"test-only","expiry":"2099-01-01T00:00:00Z"}}""";
        using var network = new AccountNetwork();
        var google = network.For($"http://{proxy.LocalEndpoint}");
        var verify = google.CheckSessionAsync(LiveCredential.UnifiedTarget, blob).WaitAsync(timeout.Token);
        {
            using var client = await proxy.AcceptTcpClientAsync(timeout.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            Assert.Equal("CONNECT www.googleapis.com:443 HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
            await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), timeout.Token);
        }
        await Assert.ThrowsAsync<ProxyFailure>(() => verify);
        Assert.False(proxy.Pending());
        Assert.Null(google.CachedVerifiedEmail(blob));
    }

    [Fact]
    public void BrowserSeparatesAccountsBrowsersAndProxiesAndDoesNotChangeSystemSettings()
    {
        var original = Environment.GetEnvironmentVariable("HTTPS_PROXY");
        var options = new SessionPreferences(Proxy, false);
        var browser = SessionLaunch.Window("chrome.exe", Key, options, false);
        var desktop = SessionLaunch.Window("Antigravity.exe", Key, options, true);
        foreach (var process in new[] { browser, desktop })
        {
            Assert.Contains("--proxy-server=" + Proxy, process.ArgumentList);
            Assert.Equal(Proxy, process.Environment["HTTPS_PROXY"]);
            Assert.DoesNotContain(Email, string.Join(' ', process.ArgumentList));
        }
        Assert.Contains("about:blank", browser.ArgumentList);
        Assert.DoesNotContain("about:blank", desktop.ArgumentList);
        static string Data(ProcessStartInfo info) => info.ArgumentList.Single(a => a.StartsWith("--user-data-dir="));
        Assert.NotEqual(Data(browser), Data(desktop));
        Assert.Equal(Data(browser), Data(SessionLaunch.Window("chrome", Key, options, false)));
        Assert.NotEqual(Data(browser), Data(SessionLaunch.Window("chrome", "another", options, false)));
        Assert.NotEqual(Data(browser), Data(SessionLaunch.Window("edge", Key, options with { UseEdge = true }, false)));
        var system = SessionLaunch.Window("chrome", Key, options with { Proxy = "" }, false);
        Assert.NotEqual(Data(browser), Data(system));
        Assert.DoesNotContain(system.ArgumentList, a => a.StartsWith("--proxy-server="));
        Assert.Equal(original, Environment.GetEnvironmentVariable("HTTPS_PROXY"));
    }

    [Fact]
    public void ChromeAndEdgeAvoidWindowsPasswordChecksWithAndWithoutAProxy()
    {
        foreach (bool edge in new[] { false, true })
        foreach (string proxy in new[] { "", Proxy, "socks5://127.0.0.1:1080" })
        {
            var browser = SessionLaunch.Window(edge ? "msedge.exe" : "chrome.exe", Key, new(proxy, edge), false);
            var args = browser.ArgumentList;
            Assert.Equal("--disable-features=AutofillAiWalletPrivatePasses,AutofillAmbientAutofill",
                Assert.Single(args, arg => arg.StartsWith("--disable-features=")));
            Assert.Contains("--auth-server-allowlist=switcher-no-sso.invalid", args);
            Assert.True(UserProcesses.HasBrowserProtection(string.Join(' ', args)));
            Assert.False(browser.UseShellExecute);
            Assert.True(string.IsNullOrEmpty(browser.UserName));
            Assert.Null(browser.Password);
            Assert.DoesNotContain("--no-sandbox", args);
        }
        Assert.DoesNotContain(SessionLaunch.BrowserAutofillSwitch,
            SessionLaunch.Window("desktop", Key, new(Proxy, false), true).ArgumentList);
        Assert.DoesNotContain(SessionLaunch.BrowserAutofillSwitch,
            SessionLaunch.Terminal("agy", ".", Proxy, oauth: true).ArgumentList);
    }

    [Fact]
    public void BrowserReuseRejectsOlderOrPartialStartupSettings()
    {
        const string previous = @"""C:\Program Files\Chrome\chrome.exe"" --user-data-dir=folder --new-window about:blank";
        Assert.False(UserProcesses.HasBrowserProtection(previous));
        Assert.False(UserProcesses.HasBrowserProtection($"{previous} {SessionLaunch.BrowserAutofillSwitch}"));
        Assert.False(UserProcesses.HasBrowserProtection($"{previous} --disable-features=AutofillAiWalletPrivatePasses {SessionLaunch.BrowserAuthSwitch}"));
        Assert.True(UserProcesses.HasBrowserProtection($"{previous} {SessionLaunch.BrowserAutofillSwitch} {SessionLaunch.BrowserAuthSwitch}"));
    }

    [Fact]
    public void OAuthAndInteractiveTerminalHaveMatchingProxyAndNoRedirects()
    {
        var login = SessionLaunch.Terminal("agy", "home", Proxy, oauth: true);
        var cli = SessionLaunch.Terminal("agy", "folder with spaces", Proxy, oauth: false);
        Assert.Equal(["login", "--no-browser"], login.ArgumentList);
        Assert.Empty(cli.ArgumentList);
        Assert.Equal("folder with spaces", cli.WorkingDirectory);
        foreach (var process in new[] { login, cli })
        {
            Assert.False(process.UseShellExecute);
            Assert.False(process.RedirectStandardInput || process.RedirectStandardOutput || process.RedirectStandardError);
            Assert.False(process.CreateNoWindow);
            Assert.Equal(Proxy, process.Environment["HTTP_PROXY"]);
            Assert.Equal(Proxy, process.Environment["HTTPS_PROXY"]);
            Assert.Equal(Proxy, process.Environment["ALL_PROXY"]);
            Assert.Contains("127.0.0.1", process.Environment["NO_PROXY"]);
            Assert.False(process.Environment.ContainsKey("GEMINI_API_KEY"));
            Assert.False(process.Environment.ContainsKey("AGY_ADC_AUTH"));
        }
    }

    [Fact]
    public void DetectsMismatchAndUnrecognizedIdentity()
    {
        Assert.Equal(SessionLogin.SignedOut, SessionLaunch.ReadLogin(new(1, ""), Key));
        Assert.Equal(SessionLogin.Matching, SessionLaunch.ReadLogin(new(0, "Signed in as TEST@example.test (Google OAuth).\n"), Key));
        Assert.Equal(SessionLogin.Different, SessionLaunch.ReadLogin(new(0, "Signed in as other@example.test (Google OAuth)."), Key));
        Assert.Throws<InvalidOperationException>(() => SessionLaunch.ReadLogin(new(0, "API key"), Key));
        Assert.Throws<InvalidOperationException>(() => SessionLaunch.ReadLogin(new(2, "error"), Key));
    }

    [Fact]
    public void SecondaryWindowRequiresDifferentWindowsUserAndPassesNoLoginSecrets()
    {
        var options = new SessionPreferences(Proxy, true);
        var start = SessionLaunch.AnotherUser(Key, options);
        Assert.True(start.UseShellExecute);
        Assert.Equal("runasuser", start.Verb);
        string[] args = start.ArgumentList.ToArray();
        Assert.DoesNotContain(Email, string.Join(' ', args));
        Assert.Throws<InvalidOperationException>(() => SessionLaunch.ParseSecondary(args, SessionLaunch.WindowsSid()));
        Assert.Equal((Key, options), SessionLaunch.ParseSecondary(args, "S-1-5-21-456"));
        args[^1] = "http://user:pw@host:8080";
        Assert.Throws<InvalidOperationException>(() => SessionLaunch.ParseSecondary(args, "S-1-5-21-456"));
    }

    [Fact]
    public void WindowsOwnerCheckAcceptsSelfAndRejectsAnotherSid()
    {
        using var current = Process.GetCurrentProcess();
        Assert.True(UserProcesses.Owns(current, SessionLaunch.WindowsSid()));
        Assert.False(UserProcesses.Owns(current, "S-1-5-21-456"));
    }

    [Fact]
    public void PreferencesFollowProfileAndDoNotLeakIntoAnotherOne()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var catalog = new ProfileCatalog(path);
            var preferences = new SessionPreferences(Proxy, true);
            catalog.SetSessionPreferences(Email, preferences);
            catalog.Edit(Email, "Team");
            catalog.ToggleFavorite(Email);
            catalog.Rename(Email, "new");
            catalog.Save();
            var restored = new ProfileCatalog(path);
            Assert.Equal(preferences, restored.Get("new").Session);
            Assert.Null(restored.Get("other").Session);
            Assert.Null(restored.Get(Email).Session);
            Assert.DoesNotContain(Email, File.ReadAllText(path));
            restored.Remove("new");
            restored.Save();
            Assert.DoesNotContain(Proxy, File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }
}
