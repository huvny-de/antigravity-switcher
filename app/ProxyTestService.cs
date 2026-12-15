using System.Diagnostics;
using System.Net.Http;

namespace app;

internal sealed class ProxyTestService(Func<string, CancellationToken, Task<int>> probe)
{
    public static readonly ProxyTestService Default = new(SessionLaunch.ProbeProxyAsync);

    public async Task<ProxyTestResult> TestAsync(string proxy, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        int? status = null;
        bool timedOut = false;
        try
        {
            status = await probe(proxy, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch (HttpRequestException ex) when (ex.GetBaseException() is ProxyAuthenticationFailed ||
            ex.StatusCode == System.Net.HttpStatusCode.ProxyAuthenticationRequired)
        {
            status = 407;
        }
        catch (HttpRequestException)
        {
            // Store no exception text or headers from the proxy.
        }

        token.ThrowIfCancellationRequested();
        return new ProxyTestResult(DateTimeOffset.UtcNow, timer.ElapsedMilliseconds, status, timedOut);
    }
}
