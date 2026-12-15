using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace app;

internal sealed class ProxyFailure(string message = "Không kết nối được qua proxy. Đã dừng, không dùng mạng trực tiếp.")
    : InvalidOperationException(message);

// Resolve a route locally, before sending any bearer token or asking Google who is signed in.
// The email in a live credential can be stale. A matching saved session is stronger evidence.
internal sealed class AccountRoutes(ProfileCatalog catalog, IEnumerable<(string Target, string? RefreshToken)> slots)
{
    private readonly ILookup<string, string> _bySession = slots.Where(s => !string.IsNullOrEmpty(s.RefreshToken))
        .ToLookup(s => s.RefreshToken!, s => s.Target, StringComparer.Ordinal);

    public string Resolve(string target, string blob, string? verifiedEmail = null)
    {
        var session = GoogleAccountService.ParseBlob(blob);
        var saved = GoogleAccountService.IsProfileTarget(target);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (saved) candidates.Add(target);
        if (session.RefreshToken is { } refresh) candidates.UnionWith(_bySession[refresh]);
        if (!string.IsNullOrWhiteSpace(verifiedEmail))
            candidates.Add(GoogleAccountService.ProfileTargetFor(verifiedEmail));
        bool linked = candidates.Count > 0;
        if (!string.IsNullOrWhiteSpace(session.StoredEmail))
            candidates.Add(GoogleAccountService.ProfileTargetFor(session.StoredEmail));

        string proxy = "";
        foreach (var candidate in candidates)
        {
            var value = catalog.Get(candidate).Session?.Route;
            if (string.IsNullOrEmpty(value)) continue;
            var endpoint = AccountNetwork.Endpoint(value);
            if (proxy.Length != 0 && proxy != endpoint)
                throw new ProxyFailure("Phiên khớp nhiều cấu hình proxy. Đã dừng để tránh dùng nhầm mạng.");
            proxy = endpoint;
        }

        if (proxy.Length == 0 && !linked && catalog.HasProxy)
            throw new ProxyFailure("Chưa xác định được proxy của phiên hiện tại. Hãy dùng Thêm Gmail để xác nhận tài khoản.");
        return proxy;
    }
}

internal sealed class AccountNetwork : IDisposable
{
    private readonly Dictionary<string, (HttpClient Http, GoogleAccountService Google)> _clients = [];
    private bool _disposed;

    public static string Endpoint(string proxy)
    {
        var (endpoint, id) = ProxyVault.Split(proxy);
        return id == null ? endpoint : endpoint + "#" + id;
    }

    public GoogleAccountService For(string proxy)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var endpoint = Endpoint(proxy);
        var (address, id) = ProxyVault.Split(endpoint);
        if (id != null) _ = ProxyVault.Windows.Load(id, address);
        if (_clients.TryGetValue(endpoint, out var client)) return client.Google;
        var http = CreateClient(endpoint);
        var google = new GoogleAccountService(http, Environment.GetEnvironmentVariable(GoogleAccountService.ClientIdVariable),
            Environment.GetEnvironmentVariable(GoogleAccountService.ClientSecretVariable), endpoint.Length != 0);
        _clients.Add(endpoint, (http, google));
        return google;
    }

    public static HttpClient CreateClient(string proxy, ProxyVault? vault = null)
    {
        var handler = new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false };
        var (address, id) = ProxyVault.Split(proxy);
        if (id != null)
        {
            vault ??= ProxyVault.Windows;
            _ = vault.Load(id, address);
            // The callback opens only an authenticated tunnel, including for loopback destinations.
            handler.UseProxy = false;
            handler.ConnectCallback = (context, token) =>
                ProxyTunnel.ConnectAsync(vault.Load(id, address), context.DnsEndPoint.Host, context.DnsEndPoint.Port, token);
        }
        else if (proxy.Length > 0)
        {
            var endpoint = new Uri(Endpoint(proxy));
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(endpoint) { BypassProxyOnLocal = false };
            // Even if the HTTP stack requests a bypass, it cannot create a socket to the origin.
            handler.ConnectCallback = async (context, token) =>
            {
                var destination = context.DnsEndPoint;
                if (destination.Port != endpoint.Port ||
                    !string.Equals(destination.Host.Trim('[', ']'), endpoint.IdnHost, StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("Kết nối ngoài proxy bị chặn.");

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(endpoint.IdnHost, endpoint.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
    }

    public static async Task RequireProxyAsync(string proxy, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (proxy.Length == 0) return;
        var check = await ProxyTestService.Default.TestAsync(Endpoint(proxy), token);
        if (check.StatusCode == 407) throw new ProxyFailure(check.Description());
        if (!check.Success) throw new ProxyFailure();
    }

    internal void Forget(string route)
    {
        if (_clients.Remove(route, out var client)) client.Http.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var client in _clients.Values) client.Http.Dispose();
        _clients.Clear();
    }
}
