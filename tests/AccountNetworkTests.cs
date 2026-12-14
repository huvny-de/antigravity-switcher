using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.IO;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class AccountNetworkTests
{
    private const string First = "http://127.0.0.1:8181";
    private const string Other = "socks5://[::1]:10080";
    private const string Live = LiveCredential.UnifiedTarget;
    private static readonly string A = GoogleAccountService.ProfileTargetFor("a@example.test");
    private static readonly string B = GoogleAccountService.ProfileTargetFor("b@example.test");
    private const string Fresh = """{"token":{"access_token":"dummy","expiry":"2099-01-01T00:00:00Z","refresh_token":"same"},"id_token_email":"a@example.test"}""";
    private const string Unknown = """{"token":{"refresh_token":"new"}}""";

    [Fact]
    public void ResolvesBeforeVerificationAndNeverDropsProxyOnStaleEmail()
    {
        var catalog = new ProfileCatalog();
        var routes = new AccountRoutes(catalog, [(A, "same"), (B, "other")]);
        Assert.Empty(routes.Resolve(Live, Unknown));
        catalog.SetSessionPreferences(A, new(First, false));
        Assert.Equal(First, routes.Resolve(A, Unknown));
        Assert.Equal(First, routes.Resolve(B, Fresh));
        Assert.Equal(First, routes.Resolve(Live, Fresh.Replace("a@example", "old@example")));
        Assert.Equal(First, routes.Resolve(Live, Unknown, "A@example.test"));
        Assert.Equal(First, routes.Resolve(Live, Fresh.Replace("same", "new")));
        Assert.Empty(routes.Resolve(B, Unknown));
        Assert.Empty(routes.Resolve(Live, Unknown.Replace("new", "other")));
        Assert.Throws<ProxyFailure>(() => routes.Resolve(Live, Unknown));

        catalog.SetSessionPreferences(B, new(Other, true));
        Assert.Equal(Other, routes.Resolve(B, Unknown));
        Assert.Throws<ProxyFailure>(() => routes.Resolve(B, Fresh));
        Assert.Throws<ProxyFailure>(() => routes.Resolve(Live, Fresh, "b@example.test"));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("http://proxy:9999,direct://")]
    [InlineData("user:password@host:1234")]
    public void InvalidProxyDoesNotConstructDirectClient(string proxy)
    {
        using var network = new AccountNetwork();
        Assert.Throws<ProxyFailure>(() => network.For(proxy));
        var catalog = new ProfileCatalog();
        catalog.SetSessionPreferences(A, new(proxy, false));
        Assert.Throws<ProxyFailure>(() => new AccountRoutes(catalog, []).Resolve(A, Unknown));
    }

    [Fact]
    public void ClientsAndCachedGrantsAreIsolatedByRoute()
    {
        using var network = new AccountNetwork();
        Assert.Same(network.For(First), network.For("127.0.0.1:8181"));
        Assert.NotSame(network.For(First), network.For(""));
        Assert.NotSame(network.For(First), network.For(Other));
    }

    [Fact]
    public void OverridesInheritedBypassSettingsOnlyForGuardedProcesses()
    {
        var process = new ProcessStartInfo("example");
        process.Environment["no_proxy"] = "*";
        process.Environment["https_proxy"] = "http://wrong.example:8888";
        SessionLaunch.ConfigureEnvironment(process, First);
        Assert.Equal(First, process.Environment["HTTPS_PROXY"]);
        Assert.DoesNotContain("*", process.Environment["NO_PROXY"]!);
        var browser = SessionLaunch.Window("browser", "test", new(First, false), false);
        Assert.Contains("--disable-quic", browser.ArgumentList);
        Assert.DoesNotContain(browser.ArgumentList, arg => arg.Contains("direct://"));
    }

    private static async Task<string?> RejectTunnel(TcpListener proxy, CancellationToken token)
    {
        using var peer = await proxy.AcceptTcpClientAsync(token);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        string? head = await reader.ReadLineAsync(token);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
        await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), token);
        return head;
    }

    [Fact]
    public async Task IdentityRefreshAndAllQuotaRequestsStopAtRefusingProxy()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        origin.Start();
        using var client = AccountNetwork.CreateClient($"http://{proxy.LocalEndpoint}");
        var google = new GoogleAccountService(client, "test-client", "test-secret", proxied: true);
        var verify = google.VerifyEmailAsync(A, Fresh);
        Assert.Equal("CONNECT www.googleapis.com:443 HTTP/1.1", await RejectTunnel(proxy, timeout.Token));
        await Assert.ThrowsAsync<ProxyFailure>(() => verify);
        var refresh = google.GetAccessTokenAsync(A, Unknown);
        Assert.Equal("CONNECT oauth2.googleapis.com:443 HTTP/1.1", await RejectTunnel(proxy, timeout.Token));
        await Assert.ThrowsAsync<ProxyFailure>(() => refresh);
        var quota = google.FetchSnapshotAsync(A, Fresh, $"https://{origin.LocalEndpoint}", "test");
        for (int i = 0; i < 3; i++)
            Assert.Equal($"CONNECT {origin.LocalEndpoint} HTTP/1.1", await RejectTunnel(proxy, timeout.Token));
        await Assert.ThrowsAsync<ProxyFailure>(() => quota);
        Assert.False(origin.Pending());
        Assert.False(proxy.Pending());
    }

    [Fact]
    public void MergingDuplicateSlotsDoesNotLoseProtection()
    {
        var catalog = new ProfileCatalog();
        catalog.SetSessionPreferences(A, new(First, true));
        catalog.Remember(A, new DateOnly(2026, 12, 1));
        Assert.Equal(new DateOnly(2026, 12, 1), catalog.Get(A).CreatedOn);
        catalog.Edit(B, "Team");
        catalog.Rename(A, B);
        Assert.Equal("Team", catalog.Get(B).Tag);
        Assert.Equal(First, catalog.Get(B).Session?.Proxy);
        catalog.SetSessionPreferences(A, new(Other, false));
        catalog.Rename(A, B);
        Assert.Equal(First, catalog.Get(B).Session?.Proxy);
    }

    [Fact]
    public async Task AProxyThatDropsAfterOneSuccessCannotTriggerDirectRetry()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        proxy.Start();
        using var client = AccountNetwork.CreateClient($"http://{proxy.LocalEndpoint}");
        string address = $"http://{origin.LocalEndpoint}/probe";
        var first = client.GetStringAsync(address, timeout.Token);
        using (var connection = await proxy.AcceptTcpClientAsync(timeout.Token))
        {
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            Assert.Equal($"GET {address} HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray(), timeout.Token);
        }
        Assert.Equal("OK", await first);
        proxy.Stop();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(address, timeout.Token));
        Assert.False(origin.Pending());
    }

    [Fact]
    public async Task DeadProxyNeverConnectsToOriginOrStartsTheCli()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        proxy.Start();
        var address = $"http://{proxy.LocalEndpoint}";
        proxy.Stop();
        using var client = AccountNetwork.CreateClient(address);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"https://{origin.LocalEndpoint}/", TestContext.Current.CancellationToken));
        Assert.False(origin.Pending());
        var cli = new AntigravityCli("must-not-run.exe", ".", address);
        await Assert.ThrowsAsync<ProxyFailure>(() => cli.RunAsync(["models"], TestContext.Current.CancellationToken));
    }
}
