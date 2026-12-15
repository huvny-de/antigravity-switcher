using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class ProxyAuthTests
{
    [Theory]
    [InlineData("http://demo:sample@localhost:9000", "http://localhost:9000", "demo", "sample")]
    [InlineData("https://demo:pass%40word%3A2@proxy.test:443", "https://proxy.test:443", "demo", "pass@word:2")]
    [InlineData("socks5://demo%40org:p%25%23@127.0.0.1:1080", "socks5://127.0.0.1:1080", "demo@org", "p%#")]
    [InlineData("127.0.0.1:8080:demo:abc:@extra", "http://127.0.0.1:8080", "demo", "abc:@extra")]
    [InlineData("socks5://[::1]:8000:demo:example", "socks5://[::1]:8000", "demo", "example")]
    public void ParseSeparatesEndpointAndAuthentication(string text, string endpoint, string user, string password)
    {
        var (address, login) = ProxyLogin.Parse(text);
        Assert.Equal(endpoint, address);
        Assert.NotNull(login);
        Assert.Equal(user, login.User);
        Assert.Equal(password, login.Password);
        Assert.DoesNotContain(password, login.ToString()!);
    }

    [Theory]
    [InlineData("socks5://demo@host:1234")]
    [InlineData("http://demo:@host:1234")]
    [InlineData("http://:sample@host:1234")]
    [InlineData("host:9000:demo:")]
    [InlineData("socks5://demo:%0d%0apass@host:1234")]
    [InlineData("http://demo:sample@host:1234;direct://")]
    [InlineData("http://demo:sample@host:1234/path")]
    public void PartialOrUnsafeLoginIsRejectedWithoutEchoingInput(string text)
    {
        var error = Assert.ThrowsAny<InvalidOperationException>(() => ProxyLogin.Parse(text));
        Assert.DoesNotContain("demo", error.Message);
        Assert.DoesNotContain("sample", error.Message);
    }

    [Fact]
    public void CatalogRetainsOnlyAReferenceAndMissingOrReplacedSecretsStayBlocked()
    {
        var store = new Dictionary<string, string>();
        var vault = new ProxyVault(key => store.GetValueOrDefault(key),
            (key, value) => { store[key] = value; return true; }, store.Remove);
        const string address = "socks5://proxy.example.test:1080";
        var id = vault.Stage(new ProxyLogin(address, "proxy-user", "private-test-value"));
        var options = new SessionPreferences(address, true, id);
        Assert.Empty(store);
        Assert.True(vault.Persist(options));
        Assert.Single(store);
        Assert.Equal("proxy-user", vault.Load(id, address).User);
        Assert.Throws<ProxyFailure>(() => vault.Load(id, "http://different.test:8080"));
        var path = Path.GetTempFileName();
        try
        {
            File.Delete(path);
            var catalog = new ProfileCatalog(path);
            string target = GoogleAccountService.ProfileTargetFor("one@example.test");
            catalog.SetSessionPreferences(target, options);
            Assert.True(catalog.TryRecordProxyTest(target, options.Route, new(DateTimeOffset.UtcNow, 1, 200)));
            catalog.Save();
            string data = File.ReadAllText(path);
            Assert.DoesNotContain("proxy-user", data);
            Assert.DoesNotContain("private-test-value", data);
            Assert.DoesNotContain("#", data);
            catalog = new ProfileCatalog(path);
            Assert.Equal(options, catalog.Get(target).Session);
            Assert.Equal(options.Route, new AccountRoutes(catalog, []).Resolve(target, "{}"));
            catalog.SetSessionPreferences(target, options with { ProxyAuthId = Guid.NewGuid().ToString("N") });
            Assert.Null(catalog.Get(target).LastProxyTest);
            Assert.False(catalog.TryRecordProxyTest(target, options.Route, new(DateTimeOffset.UtcNow, 1, 200)));
            vault.Forget(id);
            Assert.Empty(store);
            Assert.Throws<ProxyFailure>(() => AccountNetwork.CreateClient(options.Route, vault));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LauncherNeverPassesAProxyLoginInArgumentsOrEnvironment()
    {
        const string address = "socks5://127.0.0.1:8000";
        var id = ProxyVault.Windows.Stage(new ProxyLogin(address, "fake-username", "fake-password"));
        try
        {
            var options = new SessionPreferences(address, false, id);
            var key = SessionLaunch.AccountKey("example@example.test");
            var browser = SessionLaunch.Window("chrome", key, options, false);
            var desktop = SessionLaunch.Window("desktop", key, options, true);
            var terminal = SessionLaunch.Terminal("agy", ".", options.Route, oauth: true);
            string local = browser.Environment["HTTPS_PROXY"]!;
            Assert.StartsWith("http://127.0.0.1:", local);
            foreach (var command in new[] { browser, desktop, terminal })
            {
                Assert.Equal(local, command.Environment["ALL_PROXY"]);
                Assert.Equal(local, command.Environment["HTTP_PROXY"]);
                Assert.Equal(local, command.Environment["HTTPS_PROXY"]);
                foreach (var arg in command.ArgumentList)
                {
                    Assert.DoesNotContain("fake-", arg);
                    Assert.DoesNotContain(address, arg);
                    Assert.DoesNotContain(id, arg);
                }
            }
            Assert.Contains("--proxy-server=" + local, browser.ArgumentList);
            Assert.True(UserProcesses.HasBrowserProtection(string.Join(' ', browser.ArgumentList)));
            var other = SessionLaunch.AnotherUser(key, options);
            var args = other.ArgumentList.ToArray();
            Assert.DoesNotContain("fake-", string.Join(" ", args));
            Assert.DoesNotContain(id, string.Join(" ", args));
            var secondary = SessionLaunch.ParseSecondary(args, "S-1-5-21-456");
            Assert.Equal(address, secondary.Options.Proxy);
            Assert.NotNull(secondary.Options.ProxyAuthId);
            Assert.NotEqual(id, secondary.Options.ProxyAuthId);
        }
        finally { ProxyVault.Windows.Discard(id); }
    }

    private static CancellationTokenSource Timeout()
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(8));
        return stop;
    }

    [Fact]
    public void InlineProxyLoginCannotBeSerializedEvenBypassingTheDialog()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var catalog = new ProfileCatalog(path);
        catalog.SetSessionPreferences("target", new("localhost:8080:fake-user:sample", false));
        Assert.Throws<JsonException>(() => catalog.Save());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task AuthenticatedHttpTunnelForwardsOnlyTheProxyHeaderAndKeepsTheOriginIsolated()
    {
        using var timeout = Timeout();
        var ct = timeout.Token;
        using var fake = new TcpListener(IPAddress.Loopback, 0);
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        fake.Start();
        origin.Start();
        var address = $"http://{fake.LocalEndpoint}";
        var id = ProxyVault.Windows.Stage(new ProxyLogin(address, "test-user", "test-pass"));
        try
        {
            using var http = AccountNetwork.CreateClient(new SessionPreferences(address, false, id).Route);
            var request = http.GetStringAsync($"http://{origin.LocalEndpoint}/check", ct);
            using var peer = await fake.AcceptTcpClientAsync(ct);
            var stream = peer.GetStream();
            string header = await ProxyTunnel.ReadHeaderAsync(stream, ct);
            Assert.StartsWith($"CONNECT {origin.LocalEndpoint} HTTP/1.1", header);
            Assert.Contains("Proxy-Authorization: Basic ", header);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), ct);
            var destination = await ProxyTunnel.ReadHeaderAsync(stream, ct);
            Assert.StartsWith("GET /check HTTP/1.1", destination);
            Assert.DoesNotContain("Proxy-Authorization", destination);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray(), ct);
            Assert.Equal("OK", await request);
            fake.Stop();
            await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() =>
                http.GetStringAsync($"http://{origin.LocalEndpoint}/check", ct));
            Assert.False(origin.Pending());
        }
        finally { ProxyVault.Windows.Discard(id); }
    }

    [Fact]
    public async Task Http407ReportsAuthenticationFailureWithoutRetryOrDirectAccess()
    {
        using var timeout = Timeout();
        var ct = timeout.Token;
        using var fake = new TcpListener(IPAddress.Loopback, 0);
        fake.Start();
        var address = $"http://{fake.LocalEndpoint}";
        var id = ProxyVault.Windows.Stage(new ProxyLogin(address, "tester", "dummy"));
        try
        {
            var request = ProxyTestService.Default.TestAsync(new SessionPreferences(address, false, id).Route, ct);
            using var upstream = await fake.AcceptTcpClientAsync(ct);
            var stream = upstream.GetStream();
            var head = await ProxyTunnel.ReadHeaderAsync(stream, ct);
            Assert.StartsWith("CONNECT accounts.google.com:443 HTTP/1.1", head);
            Assert.Contains("Proxy-Authorization: Basic " + Convert.ToBase64String("tester:dummy"u8), head);
            await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"u8.ToArray(), ct);
            var result = await request;
            Assert.Equal(407, result.StatusCode);
            Assert.False(result.Success);
            Assert.False(fake.Pending());
        }
        finally { ProxyVault.Windows.Discard(id); }
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int count, CancellationToken ct)
    {
        var data = new byte[count];
        await stream.ReadExactlyAsync(data, ct);
        return data;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SocksRejectsAnonymousDowngradeAndWrongPassword(bool downgrade)
    {
        using var timeout = Timeout();
        var ct = timeout.Token;
        using var fake = new TcpListener(IPAddress.Loopback, 0);
        fake.Start();
        var address = $"socks5://{fake.LocalEndpoint}";
        var id = ProxyVault.Windows.Stage(new ProxyLogin(address, "tester", "dummy"));
        try
        {
            var probe = ProxyTestService.Default.TestAsync(new SessionPreferences(address, false, id).Route, ct);
            using var peer = await fake.AcceptTcpClientAsync(ct);
            var stream = peer.GetStream();
            Assert.Equal(new byte[] { 5, 1, 2 }, await ReadAsync(stream, 3, ct));
            await stream.WriteAsync(new byte[] { 5, downgrade ? (byte)0 : (byte)2 }, ct);
            if (!downgrade)
            {
                Assert.Equal("\x01\x06tester\u0005dummy"u8.ToArray(), await ReadAsync(stream, 14, ct));
                await stream.WriteAsync(new byte[] { 1, 1 }, ct);
            }
            Assert.Equal(407, (await probe).StatusCode);
            Assert.False(fake.Pending());
        }
        finally { ProxyVault.Windows.Discard(id); }
    }

    [Fact]
    public async Task BrowserConnectTunnelUsesSocksRemoteDnsAndForwardsBytesBothWays()
    {
        using var timeout = Timeout();
        var ct = timeout.Token;
        using var fake = new TcpListener(IPAddress.Loopback, 0);
        fake.Start();
        using var relay = new ProxyRelay(() => new ProxyLogin($"socks5://{fake.LocalEndpoint}", "user", "sample"));
        using var browser = new TcpClient();
        await browser.ConnectAsync(IPAddress.Loopback, new Uri(relay.Endpoint).Port, ct);
        var client = browser.GetStream();
        await client.WriteAsync("CONNECT example.test:443 HTTP/1.1\r\nHost: example.test:443\r\n\r\n"u8.ToArray(), ct);
        using var upstream = await fake.AcceptTcpClientAsync(ct);
        var proxy = upstream.GetStream();
        Assert.Equal(new byte[] { 5,1,2 }, await ReadAsync(proxy, 3, ct));
        await proxy.WriteAsync(new byte[] { 5,2 }, ct);
        Assert.Equal("\x01\x04user\x06sample"u8.ToArray(), await ReadAsync(proxy, 13, ct));
        await proxy.WriteAsync(new byte[] { 1,0 }, ct);
        Assert.Equal(new byte[] { 5,1,0,3,12 }, await ReadAsync(proxy, 5, ct));
        Assert.Equal("example.test", Encoding.ASCII.GetString(await ReadAsync(proxy, 12, ct)));
        Assert.Equal(new byte[] { 1,187 }, await ReadAsync(proxy, 2, ct));
        await proxy.WriteAsync(new byte[] { 5,0,0,1,127,0,0,1,0,1 }, ct);
        Assert.StartsWith("HTTP/1.1 200", await ProxyTunnel.ReadHeaderAsync(client, ct));
        await client.WriteAsync("ping"u8.ToArray(), ct);
        Assert.Equal("ping"u8.ToArray(), await ReadAsync(proxy, 4, ct));
        await proxy.WriteAsync("pong"u8.ToArray(), ct);
        Assert.Equal("pong"u8.ToArray(), await ReadAsync(client, 4, ct));
    }
}
