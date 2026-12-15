using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace app;

internal sealed class ProxyAuthenticationFailed : IOException
{
    public ProxyAuthenticationFailed() : base("Proxy từ chối xác thực.") { }
}

// Network requests and the external-client relay use the exact same authenticated tunnel.
// Only the proxy hostname goes through local DNS. TLS to the origin remains end-to-end.
internal static class ProxyTunnel
{
    internal static async ValueTask<Stream> ConnectAsync(ProxyLogin login, string host, int port, CancellationToken token)
    {
        var proxy = new Uri(login.Endpoint);
        if (port is < 1 or > 65535 || Uri.CheckHostName(host) == UriHostNameType.Unknown ||
            host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':' or '_')))
            throw new IOException("Đích kết nối không hợp lệ.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        Stream? stream = null;
        try
        {
            await socket.ConnectAsync(proxy.IdnHost, proxy.Port, token);
            stream = new NetworkStream(socket, ownsSocket: true);
            if (proxy.Scheme == "https")
            {
                var tls = new SslStream(stream);
                stream = tls;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = proxy.IdnHost }, token);
            }
            if (proxy.Scheme == "socks5") await SocksAsync(stream, login, host, port, token);
            else await HttpAsync(stream, login, host, port, token);
            return stream;
        }
        catch
        {
            stream?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    internal static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        // Do not consume any bytes from the tunneled protocol after the header.
        byte[] header = new byte[16384];
        for (int length = 1; length <= header.Length; length++)
        {
            await stream.ReadExactlyAsync(header.AsMemory(length - 1, 1), token);
            if (length >= 4 && header.AsSpan(length - 4, 4).SequenceEqual("\r\n\r\n"u8))
                return Encoding.ASCII.GetString(header, 0, length);
        }
        throw new IOException("Header proxy quá dài.");
    }

    private static async Task HttpAsync(Stream stream, ProxyLogin login, string host, int port, CancellationToken token)
    {
        string destination = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(login.User + ":" + login.Password));
        var request = $"CONNECT {destination} HTTP/1.1\r\nHost: {destination}\r\nProxy-Authorization: Basic {auth}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), token);
        var status = (await ReadHeaderAsync(stream, token)).Split("\r\n", 2)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (status.Length < 2 || status[0] is not ("HTTP/1.0" or "HTTP/1.1")) throw new IOException();
        if (status[1] == "407") throw new ProxyAuthenticationFailed();
        if (status[1] != "200") throw new IOException("Proxy từ chối kết nối.");
    }

    // RFC 1928 and RFC 1929. Offer only username/password, without anonymous fallback.
    private static async Task SocksAsync(Stream stream, ProxyLogin login, string host, int port, CancellationToken token)
    {
        await stream.WriteAsync(new byte[] { 5, 1, 2 }, token);
        var reply = new byte[4];
        await stream.ReadExactlyAsync(reply.AsMemory(0, 2), token);
        if (reply[0] != 5 || reply[1] != 2) throw new ProxyAuthenticationFailed();

        byte[] user = Encoding.UTF8.GetBytes(login.User), password = Encoding.UTF8.GetBytes(login.Password);
        byte[] auth = [1, (byte)user.Length, .. user, (byte)password.Length, .. password];
        await stream.WriteAsync(auth, token);
        await stream.ReadExactlyAsync(reply.AsMemory(0, 2), token);
        if (reply[0] != 1 || reply[1] != 0) throw new ProxyAuthenticationFailed();

        byte[] address;
        if (IPAddress.TryParse(host, out var ip))
            address = [(byte)(ip.AddressFamily == AddressFamily.InterNetwork ? 1 : 4), .. ip.GetAddressBytes()];
        else
        {
            byte[] name = Encoding.ASCII.GetBytes(host);
            if (name.Length > 255) throw new IOException();
            address = [3, (byte)name.Length, .. name];
        }
        byte[] request = [5, 1, 0, .. address, (byte)(port >> 8), (byte)port];
        await stream.WriteAsync(request, token);
        await stream.ReadExactlyAsync(reply, token);
        if (reply[0] != 5 || reply[1] != 0 || reply[2] != 0) throw new IOException("SOCKS5 từ chối kết nối.");
        int length = reply[3] switch { 1 => 4, 4 => 16, 3 => -1, _ => throw new IOException() };
        if (length < 0)
        {
            await stream.ReadExactlyAsync(reply.AsMemory(0, 1), token);
            length = reply[0];
        }
        await stream.ReadExactlyAsync(new byte[length + 2], token);
    }
}
