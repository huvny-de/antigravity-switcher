using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class LiveCredentialTests
{
    private const string Email = "verified@example.test";
    private const string Legacy = """
        {"token":{"access_token":"a","refresh_token":"old"},"id_token_email":"old@example.test"}
        """;
    private const string Unified = """
        {"token":{"access_token":"b","refresh_token":"new"},"unified":true,"id_token_email":"stale@example.test","writer_id":"desktop"}
        """;

    private static LiveCredential Resolve(string? unified, string? legacy, bool marker = false) =>
        LiveCredential.Resolve(target => target switch
        {
            "gemini:antigravity-unified" => unified,
            "gemini:antigravity" => legacy,
            _ => throw new InvalidOperationException("Unexpected credential lookup")
        }, marker);

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, Legacy)]
    [InlineData(false, null)]
    [InlineData(false, Legacy)]
    public async Task SavesUnifiedSessionUnderVerifiedEmail(bool marker, string? legacy)
    {
        var live = Resolve(Unified, legacy, marker);
        var (email, profile) = await live.PrepareBackupAsync((target, blob) =>
        {
            Assert.Equal("gemini:antigravity-unified", target);
            Assert.Equal(Unified, blob);
            return Task.FromResult(new SessionCheck(SnapshotStatus.Ok, blob, Email));
        }, () => live);

        Assert.Equal(Email, email);
        var session = GoogleAccountService.ParseBlob(profile);
        Assert.Equal(Email, session.StoredEmail);
        Assert.Equal("new", session.RefreshToken);
        using var doc = JsonDocument.Parse(profile);
        Assert.True(doc.RootElement.GetProperty("unified").GetBoolean());
        Assert.Equal("desktop", doc.RootElement.GetProperty("writer_id").GetString());
    }

    [Fact]
    public async Task OlderInstallationStillSavesLegacySession()
    {
        var live = Resolve(null, Legacy);
        Assert.Equal("gemini:antigravity", live.Target);
        var (_, profile) = await live.PrepareBackupAsync(Verify, () => live);
        Assert.Equal("old", GoogleAccountService.ParseBlob(profile).RefreshToken);
    }

    [Fact]
    public async Task SignedOutAfterMigrationDoesNotReadLegacyAccount()
    {
        var live = LiveCredential.Resolve(target =>
        {
            Assert.Equal("gemini:antigravity-unified", target);
            return null;
        }, unifiedMarker: true);
        Assert.True(live.IsUnified);
        Assert.Null(live.Blob);
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.PrepareBackupAsync(
            (_, _) => throw new Exception("No Google request expected"), () => live));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"token":{"access_token":"partial"}}""")]
    public async Task IncompleteSessionCannotReplaceSavedProfile(string incomplete)
    {
        var live = Resolve(incomplete, Legacy, marker: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.PrepareBackupAsync(
            (_, _) => throw new Exception("No Google request expected"), () => live));
    }

    [Fact]
    public void WindowsErrorCannotSelectAnUnrelatedLegacyLogin()
    {
        var error = Assert.Throws<Win32Exception>(() => LiveCredential.Resolve(
            target => target == LiveCredential.UnifiedTarget ? throw new Win32Exception(5) : Legacy, false));
        Assert.Equal(5, error.NativeErrorCode);
    }

    [Fact]
    public async Task CannotSaveUnverifiedEmailFromSession()
    {
        var live = Resolve(Unified, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.PrepareBackupAsync(
            (_, blob) => Task.FromResult(new SessionCheck(SnapshotStatus.Failed, blob)), () => live));
    }

    [Fact]
    public async Task AddAccountChecksTheVerifiedLiveIdentityAgainstTheRequestedEmail()
    {
        var live = Resolve(Unified, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            live.PrepareBackupAsync(Verify, () => live, "stale@example.test"));
        var (email, profile) = await live.PrepareBackupAsync(Verify, () => live, Email.ToUpperInvariant());
        Assert.Equal(Email, email);
        Assert.Equal(Email, GoogleAccountService.ParseBlob(profile).StoredEmail);
    }

    [Fact]
    public async Task ChangeDuringVerificationCancelsSave()
    {
        var live = Resolve(Unified, null);
        foreach (var changed in new[] { Resolve(Legacy, null), Resolve(null, Unified), Resolve(null, null, true) })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => live.PrepareBackupAsync(Verify, () => changed));
        }
    }

    [Fact]
    public async Task AccessTokenRenewalDuringVerificationSavesLatestCopy()
    {
        var live = Resolve(Unified, null);
        var renewed = Resolve(Unified.Replace("\"b\"", "\"renewed\""), null);
        var (_, profile) = await live.PrepareBackupAsync(Verify, () => renewed);
        Assert.Equal("renewed", GoogleAccountService.ParseBlob(profile).AccessToken);
    }

    [Fact]
    public async Task CachedRenewalUpdatesTheProfileUsedForSwitching()
    {
        var handler = new StubRefreshHandler();
        using var client = new HttpClient(handler);
        var service = new GoogleAccountService(client, "test-client", "test-value");
        var live = Resolve(Unified, Legacy);
        await service.GetAccessTokenAsync(live.Target, Unified);

        var slot = Legacy.Replace("\"old\"", "\"new\"");
        var result = await service.GetAccessTokenAsync(GoogleAccountService.ProfileTargetFor(Email), slot);
        var session = GoogleAccountService.ParseBlob(live.PrepareForSwitch(result.Blob, Email));
        Assert.Equal(1, handler.Count);
        Assert.Equal("renewed", session.AccessToken);
        Assert.Equal("rotated", session.RefreshToken);
        Assert.True(session.ExpiryUtc > DateTime.UtcNow);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("test-client", " ")]
    [InlineData(null, "test-value")]
    public async Task MissingLocalConfigurationSkipsRenewalButAllowsFreshSessions(string? id, string? value)
    {
        var handler = new StubRefreshHandler();
        using var client = new HttpClient(handler);
        var service = new GoogleAccountService(client, id, value);
        var result = await service.FetchSnapshotAsync("test", Unified, "https://example.test", "test");
        Assert.Equal(SnapshotStatus.RefreshUnavailable, result.Status);
        var fresh = Unified.Replace("\"access_token\"", "\"expiry\":\"2099-01-01T00:00:00Z\",\"access_token\"");
        Assert.Equal("b", (await service.GetAccessTokenAsync("test", fresh)).AccessToken);
        Assert.Equal(0, handler.Count);
    }

    private sealed class StubRefreshHandler : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"renewed","refresh_token":"rotated","expires_in":3600}""")
            });
        }
    }

    [Fact]
    public void SwitchAdaptsOldSlotToMigratedInstallationAndViceVersa()
    {
        var migrated = Resolve(null, Legacy, marker: true);
        Assert.Equal("antigravity-unified", migrated.UserName);
        using var toNew = JsonDocument.Parse(migrated.PrepareForSwitch(Legacy, Email));
        Assert.True(toNew.RootElement.GetProperty("unified").GetBoolean());
        Assert.Equal("old", toNew.RootElement.GetProperty("token").GetProperty("refresh_token").GetString());

        var old = Resolve(null, null);
        Assert.Equal("antigravity", old.UserName);
        using var toOld = JsonDocument.Parse(old.PrepareForSwitch(Unified, Email));
        Assert.False(toOld.RootElement.TryGetProperty("unified", out _));
        Assert.Equal("new", toOld.RootElement.GetProperty("token").GetProperty("refresh_token").GetString());
    }

    [Fact]
    public void UnifiedFlagIsIncludedBeforeCheckingWindowsSizeLimit()
    {
        string profile = Legacy[..^1] + ",\"id_token\":\"\"}";
        int room = WinCredNative.MaxBlobBytes - Encoding.UTF8.GetByteCount(GoogleAccountService.WithEmail(profile, Email));
        profile = profile.Replace("\"\"", "\"" + new string('x', room) + "\"");
        string converted = Resolve(Unified, null).PrepareForSwitch(profile, Email);
        Assert.True(Encoding.UTF8.GetByteCount(converted) <= WinCredNative.MaxBlobBytes);
        Assert.Equal("old", GoogleAccountService.ParseBlob(converted).RefreshToken);
        using var doc = JsonDocument.Parse(converted);
        Assert.True(doc.RootElement.GetProperty("unified").GetBoolean());
    }

    private static Task<SessionCheck> Verify(string target, string blob) =>
        Task.FromResult(new SessionCheck(SnapshotStatus.Ok, blob, Email));
}
