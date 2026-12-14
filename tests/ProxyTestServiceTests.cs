using app;
using System.IO;
using System.Net.Http;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class ProxyTestServiceTests
{
    private const string Endpoint = "http://proxy.example.test:8080";

    [Theory]
    [InlineData(200, true)]
    [InlineData(302, true)]
    [InlineData(403, false)]
    [InlineData(503, false)]
    public async Task UsesChosenProxyAndReportsHttpStatus(int code, bool success)
    {
        var service = new ProxyTestService((proxy, _) =>
        {
            Assert.Equal(Endpoint, proxy);
            return Task.FromResult(code);
        });
        var result = await service.TestAsync(Endpoint, TestContext.Current.CancellationToken);
        Assert.Equal(success, result.Success);
        Assert.Equal(code, result.StatusCode);
        Assert.Contains($"HTTP {code}", result.Description());
        Assert.True(result.DurationMs >= 0);
    }

    [Fact]
    public async Task OnlySavesSafeErrorDescriptionsAndDistinguishesCancelFromTimeout()
    {
        var service = new ProxyTestService((_, _) => throw new HttpRequestException("private diagnostics"));
        var failed = await service.TestAsync(Endpoint, TestContext.Current.CancellationToken);
        Assert.False(failed.Success);
        Assert.False(failed.TimedOut);
        Assert.DoesNotContain("private", failed.Description());
        Assert.DoesNotContain("private", System.Text.Json.JsonSerializer.Serialize(failed));

        var timeout = new ProxyTestService((_, _) => throw new TaskCanceledException());
        var expired = await timeout.TestAsync(Endpoint, TestContext.Current.CancellationToken);
        Assert.True(expired.TimedOut);
        Assert.False(expired.Success);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var delayed = new ProxyTestService((_, _) => { stop.Cancel(); return Task.FromResult(200); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delayed.TestAsync(Endpoint, stop.Token));
    }

    [Fact]
    public void LatestProxyTestIsSeparateFromModelAndSurvivesReloadAndBrowserChange()
    {
        string file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var catalog = new ProfileCatalog(file);
            var proxy = new SessionPreferences(Endpoint, false);
            var now = DateTimeOffset.UtcNow;
            var model = new ModelTestResult("example", now, 111, null);
            var first = new ProxyTestResult(now, 100, 200);
            var second = new ProxyTestResult(now.AddMinutes(1), 10000, null, true);
            catalog.SetSessionPreferences("target", proxy);
            catalog.RecordTest("target", model);
            Assert.True(catalog.TryRecordProxyTest("target", Endpoint, first));
            Assert.True(catalog.TryRecordProxyTest("target", Endpoint, second));
            Assert.False(catalog.TryRecordProxyTest("target", Endpoint, first));
            catalog.SetSessionPreferences("target", proxy with { UseEdge = true });
            catalog.Save();
            var details = new ProfileCatalog(file).Get("target");
            Assert.Equal(second, details.LastProxyTest);
            Assert.Equal(model, details.LastTest);
            Assert.False(details.HasTestError);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("socks5://127.0.0.1:1080")]
    public void ChangeOrRemovalDiscardsStaleTestsAndNeverRecreatesDeletedEntry(string replacement)
    {
        var catalog = new ProfileCatalog();
        var result = new ProxyTestResult(DateTimeOffset.UtcNow, 250, 200);
        Assert.False(catalog.TryRecordProxyTest("target", Endpoint, result));
        catalog.SetSessionPreferences("target", new(Endpoint, false));
        Assert.True(catalog.TryRecordProxyTest("target", Endpoint, result));
        catalog.SetSessionPreferences("target", new(replacement, false));
        Assert.Null(catalog.Get("target").LastProxyTest);
        Assert.False(catalog.TryRecordProxyTest("target", Endpoint, result));
        catalog.Remove("target");
        Assert.False(catalog.TryRecordProxyTest("target", replacement, result));
        Assert.Equal(new ProfileDetails(null, false), catalog.Get("target"));
    }
}
