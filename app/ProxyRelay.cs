using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace app;

// Chromium and agy get only this loopback endpoint, never upstream credentials.
// Serve HTTPS CONNECT for this Windows user while Switcher is running.
internal sealed class ProxyRelay : IDisposable
{
    private static readonly Dictionary<string, ProxyRelay> Running = [];
    public static bool HasActiveRelays { get { lock (Running) return Running.Count != 0; } }
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _capacity = new(64);
    private readonly Func<ProxyLogin> _getLogin;
    private readonly string _sid = SessionLaunch.WindowsSid();
    internal string Endpoint { get; }

    internal ProxyRelay(Func<ProxyLogin> getLogin)
    {
        _getLogin = getLogin;
        _listener.ExclusiveAddressUse = true;
        _listener.Start();
        Endpoint = $"http://{_listener.LocalEndpoint}";
        _ = Task.Run(() => AcceptAsync(_stop.Token));
    }

    public static string ExternalEndpoint(string route)
    {
        var (endpoint, id) = ProxyVault.Split(route);
        if (id == null) return endpoint;
        ProxyLogin GetLogin() => ProxyVault.Windows.Load(id, endpoint);
        _ = GetLogin();
        lock (Running)
        {
            if (!Running.TryGetValue(id, out var relay))
                Running[id] = relay = new ProxyRelay(GetLogin);
            return relay.Endpoint;
        }
    }

    public static void Stop(string id)
    {
        lock (Running)
            if (Running.Remove(id, out var relay)) relay.Dispose();
    }

    public static void StopAll()
    {
        lock (Running)
        {
            foreach (var relay in Running.Values) relay.Dispose();
            Running.Clear();
        }
    }

    private async Task AcceptAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(stop);
                if (!_capacity.Wait(0)) { client.Dispose(); continue; }
                _ = ServeAsync(client, stop);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            var local = client.GetStream();
            string header = await ProxyTunnel.ReadHeaderAsync(local, token);
            var request = Regex.Match(header, @"\ACONNECT ([a-zA-Z0-9.-]+|\[[a-fA-F0-9:]+\]):443 HTTP/1\.[01]\r\n");
            if (!request.Success || !UserProcesses.IsLocalPeer(client.Client, _sid)) return;
            using var remote = await ProxyTunnel.ConnectAsync(_getLogin(), request.Groups[1].Value.Trim('[', ']'), 443, token);
            await local.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), token);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            var upload = local.CopyToAsync(remote, token);
            var download = remote.CopyToAsync(local, token);
            await Task.WhenAny(upload, download);
            deadline.Cancel();
            await Task.WhenAll(upload, download);
        }
        catch (Exception)
        {
            // Closing this tunnel is the sole failure response. Never echo upstream errors.
        }
        finally
        {
            client.Dispose();
            _capacity.Release();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
