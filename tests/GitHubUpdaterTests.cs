using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public sealed class GitHubUpdaterTests : IDisposable
{
    private static readonly Version Next = new(GitHubUpdater.Current.Major, GitHubUpdater.Current.Minor + 1, 0);
    private readonly string _folder = Directory.CreateTempSubdirectory("switcher-updates-").FullName;
    private string Target => Path.Combine(_folder, "AntigravitySwitcher.exe");

    public GitHubUpdaterTests() =>
        File.Copy(Path.Combine(AppContext.BaseDirectory, "AntigravitySwitcher.exe"), Target);

    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class FakeGitHub(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.Null(request.Headers.ProxyAuthorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.StartsWith("AntigravitySwitcher/", request.Headers.UserAgent.ToString());
            return Task.FromResult(respond(request.RequestUri!.AbsoluteUri));
        }
    }

    private static HttpResponseMessage Redirect(string url) =>
        new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };

    [Fact]
    public async Task UsesStableGitHubReleaseAndNumericVersionOrdering()
    {
        using var client = new HttpClient(new FakeGitHub(url =>
        {
            Assert.Equal(GitHubUpdater.Releases + "/latest", url);
            return Redirect(GitHubUpdater.Releases + "/tag/v1.10.0");
        }));
        var value = await new GitHubUpdater(client).LatestAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new Version(1, 10, 0), value);
        Assert.True(value > new Version(1, 9, 9));
        Assert.False(GitHubUpdater.CanInstall());
        Assert.Equal(GitHubUpdater.Current, GitHubUpdater.ReadVersion(Target));
    }

    [Theory]
    [InlineData("https://github.com/another/antigravity-switcher/releases/tag/v9.9.9")]
    [InlineData("https://github.com/huvny-de/antigravity-switcher/releases/tag/v2.0.0-beta")]
    [InlineData("https://github.com/huvny-de/antigravity-switcher/releases/tag/v2.0.0.1")]
    [InlineData("https://github.com/huvny-de/antigravity-switcher/releases/tag/v2.0.0?x=1")]
    [InlineData("http://github.com/huvny-de/antigravity-switcher/releases/tag/v2.0.0")]
    [InlineData("/other")]
    public async Task RejectsInvalidReleaseRedirect(string url)
    {
        using var client = new HttpClient(new FakeGitHub(_ => Redirect(url)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new GitHubUpdater(client).LatestAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DoesNotFetchDowngradesOrSameVersion()
    {
        using var client = new HttpClient(new FakeGitHub(_ => throw new Exception("Unexpected request")));
        foreach (var version in new[] { GitHubUpdater.Current, new Version(1, 0, 0) })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new GitHubUpdater(client).InstallAsync(version, Target, null, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/file")]
    [InlineData("https://release-assets.githubusercontent.com.example.test/file")]
    [InlineData("https://user@release-assets.githubusercontent.com/file")]
    [InlineData("https://release-assets.githubusercontent.com:8443/file")]
    [InlineData("https://localhost/file")]
    public async Task FollowsOnlyOriginalGitHubAssetHost(string redirected)
    {
        using var client = new HttpClient(new FakeGitHub(url =>
        {
            Assert.Equal($"{GitHubUpdater.Releases}/download/v{Next}/{GitHubUpdater.Package}.sha256", url);
            return Redirect(redirected);
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new GitHubUpdater(client).InstallAsync(Next, Target, null, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("wrong-version")]
    [InlineData("extra-file")]
    [InlineData("traversal")]
    [InlineData("invalid-digest")]
    [InlineData("missing-asset")]
    [InlineData("oversize")]
    public async Task RejectsBadPackagesWithoutChangingTheInstalledFile(string problem)
    {
        byte[] before = File.ReadAllBytes(Target);
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            var name = problem == "traversal" ? "../wrong-path" : "AntigravitySwitcher.exe";
            using (var entry = archive.CreateEntry(name).Open()) entry.Write(before);
            if (problem == "extra-file") archive.CreateEntry("unexpected.txt");
        }
        byte[] bytes = stream.ToArray();
        string checksum = problem switch
        {
            "hash" => new string('0', 64),
            "invalid-digest" => "invalid",
            _ => Convert.ToHexStringLower(SHA256.HashData(bytes))
        };
        string package = $"{GitHubUpdater.Releases}/download/v{Next}/{GitHubUpdater.Package}";
        const string cdn = "https://release-assets.githubusercontent.com/test.zip";
        using var client = new HttpClient(new FakeGitHub(url =>
        {
            if (url == package + ".sha256") return new() { Content = new StringContent(checksum) };
            if (url == package) return Redirect(cdn);
            Assert.Equal(cdn, url);
            if (problem == "missing-asset") return new(HttpStatusCode.NotFound);
            var content = new ByteArrayContent(bytes);
            if (problem == "oversize") content.Headers.ContentLength = int.MaxValue;
            return new() { Content = content };
        }));
        var error = await Record.ExceptionAsync(() =>
            new GitHubUpdater(client).InstallAsync(Next, Target, null, TestContext.Current.CancellationToken));
        if (problem == "missing-asset") Assert.IsType<HttpRequestException>(error);
        else Assert.IsType<InvalidDataException>(error);
        Assert.Equal(before, File.ReadAllBytes(Target));
        Assert.Equal([Target], Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task DownloadCancellationLeavesOnlyOriginalExecutable()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var original = File.ReadAllBytes(Target);
        using var client = new HttpClient(new FakeGitHub(url => new()
        {
            Content = url.EndsWith(".sha256")
                ? new StringContent(new string('a', 64))
                : new ByteArrayContent(new byte[1024 * 1024])
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GitHubUpdater(client).InstallAsync(Next, Target, new CancelAfterFirstBlock(stop), stop.Token));
        Assert.Equal(original, File.ReadAllBytes(Target));
        Assert.Equal([Target], Directory.GetFiles(_folder));
    }

    private sealed class CancelAfterFirstBlock(CancellationTokenSource source) : IProgress<int>
    {
        public void Report(int value) => source.Cancel();
    }

    [Fact]
    public void AutomaticUpdateDefaultsOnAndRemembersOptOut()
    {
        Assert.True(UpdateSettings.Enabled(_folder));
        UpdateSettings.Save(_folder, false);
        Assert.False(UpdateSettings.Enabled(_folder));
        UpdateSettings.Save(_folder, true);
        Assert.True(UpdateSettings.Enabled(_folder));
    }
}
