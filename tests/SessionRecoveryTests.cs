using System.Net;
using System.Net.Http;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class SessionRecoveryTests
{
    private const string Email = "me@example.test";
    private const string Other = "other@example.test";
    private const string First = """
        {"token":{"access_token":"first","refresh_token":"one","expiry":"2099-01-01T00:00:00Z"},"id_token_email":"me@example.test"}
        """;
    private const string Second = """
        {"token":{"access_token":"second","refresh_token":"two","expiry":"2099-01-01T01:00:00Z"},"id_token_email":"me@example.test"}
        """;
    private static readonly string Target = GoogleAccountService.ProfileTargetFor(Email);
    private static readonly string Backup = SessionRecovery.BackupTarget(Email);
    private readonly Dictionary<string, string> _store = new(StringComparer.OrdinalIgnoreCase);
    private readonly SessionRecovery _recovery;
    private int _writes;
    private bool _readOnly;

    public SessionRecoveryTests()
    {
        _recovery = new SessionRecovery(key => _store.GetValueOrDefault(key), (key, blob) =>
        {
            if (_readOnly) return false;
            _writes++;
            _store[key] = blob;
            return true;
        }, _store.Remove);
    }

    [Fact]
    public void IndependentBackupIsBoundToOneEmailAndExcludedFromProfileEnumeration()
    {
        Assert.False(GoogleAccountService.IsProfileTarget(Backup));
        Assert.DoesNotContain(Email, Backup);
        Assert.Equal(Backup, SessionRecovery.BackupTarget(Email.ToUpperInvariant()));
        _store[Target] = First;
        _recovery.SeedVerified(Email, First);
        _recovery.SeedVerified(Email, First);
        Assert.Equal(1, _writes);
        _recovery.SaveVerified(Email, Second, First, previousVerified: true);
        Assert.Equal(Second, _store[Target]);
        Assert.Equal(First, _store[Backup]);
        _recovery.SaveVerified(Email, Second, Second, previousVerified: true);
        Assert.Equal(2, _writes);
        string other = SessionRecovery.BackupTarget(Other);
        _store[other] = "unrelated";
        _recovery.Forget(Target);
        Assert.False(_store.ContainsKey(Backup));
        Assert.Equal("unrelated", _store[other]);
        Assert.Equal(Second, _store[Target]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-json")]
    [InlineData(Second)]
    public async Task MissingDamagedOrRejectedSlotCanRecoverExactlyOnce(string? primary)
    {
        _store[Backup] = First;
        if (primary != null) _store[Target] = primary;
        var calls = new List<string>();
        var (result, recovered) = await _recovery.ResolveAsync(Email, primary, blob =>
        {
            calls.Add(blob);
            return Task.FromResult(blob == First ? new SessionCheck(SnapshotStatus.Ok, blob, Email.ToUpperInvariant())
                : new SessionCheck(SnapshotStatus.NeedsLogin, blob));
        });
        Assert.True(recovered);
        Assert.Equal(primary == Second ? new[] { Second, First } : new[] { First }, calls);
        Assert.Equal(0, _writes);
        _recovery.SaveVerified(Email, result.Blob, primary, previousVerified: true, restored: recovered);
        Assert.Equal(First, _store[Target]);
        Assert.Equal(First, _store[Backup]);
    }

    [Theory]
    [InlineData(SnapshotStatus.Failed, 1)]
    [InlineData(SnapshotStatus.ProxyBlocked, 1)]
    [InlineData(SnapshotStatus.NeedsLogin, 2)]
    [InlineData(SnapshotStatus.RefreshUnavailable, 2)]
    public async Task OnlyAuthenticationFailuresTryADifferentSession(SnapshotStatus status, int expected)
    {
        _store[Backup] = First;
        int calls = 0;
        var (result, recovered) = await _recovery.ResolveAsync(Email, Second, blob =>
        {
            calls++;
            return Task.FromResult(new SessionCheck(status, blob));
        });
        Assert.Equal(status, result.Status);
        Assert.False(recovered);
        Assert.Equal(expected, calls);
        Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task SameSessionIsNotSubmittedTwiceEvenWhenMetadataDiffers()
    {
        _store[Backup] = First.Replace("{\"token\"", "{\"unified\":true,\"token\"");
        int calls = 0;
        await _recovery.ResolveAsync(Email, First, blob =>
        {
            calls++;
            return Task.FromResult(new SessionCheck(SnapshotStatus.NeedsLogin, blob));
        });
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task WrongGoogleAccountOrWrongLocalBackupCannotReplacePrimary()
    {
        _store[Backup] = First.Replace(Email, Other);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _recovery.ResolveAsync(Email, null, _ => throw new Exception("Unexpected request")));
        _store[Backup] = First;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _recovery.ResolveAsync(Email, null, blob => Task.FromResult(new SessionCheck(SnapshotStatus.Ok, blob, Other))));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _recovery.ResolveAsync(Email, Second, blob => Task.FromResult(new SessionCheck(SnapshotStatus.Ok, blob, Other))));
        Assert.Equal(0, _writes);
    }

    [Fact]
    public void ConcurrentEditOrFailedBackupLeavesOriginalProfileIntact()
    {
        _store[Target] = Second;
        Assert.Throws<InvalidOperationException>(() => _recovery.SaveVerified(Email, First, null, false));
        _readOnly = true;
        Assert.Throws<InvalidOperationException>(() => _recovery.SaveVerified(Email, First, Second, true));
        Assert.Equal(0, _writes);
        Assert.Equal(Second, _store[Target]);
    }

    private sealed class FakeGoogle(params (int Code, string Json)[] replies) : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            var reply = replies[Hosts.Count - 1];
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)reply.Code) { Content = new StringContent(reply.Json) });
        }
    }

    [Fact]
    public async Task ExplicitChecksIgnoreStaleIdentityAndBackupIncludesRotatedGrant()
    {
        var http = new FakeGoogle((200, """{"email":"other@example.test"}"""),
            (401, "{}"), (401, "{}"), (200, """{"access_token":"renewed","refresh_token":"rotated","expires_in":3600}"""),
            (200, """{"email":"me@example.test"}"""));
        using var client = new HttpClient(http);
        var google = new GoogleAccountService(client, "client", "secret");
        var live = LiveCredential.Resolve(_ => First, true);
        Assert.Equal(Other, await google.VerifyEmailAsync(live.Target, First));
        var (email, profile) = await live.PrepareBackupAsync(google.CheckSessionAsync, () => live, Email);
        Assert.Equal(Email, email);
        Assert.Equal("renewed", GoogleAccountService.ParseBlob(profile).AccessToken);
        Assert.Equal("rotated", GoogleAccountService.ParseBlob(profile).RefreshToken);
        Assert.Equal(5, http.Hosts.Count);
        Assert.Equal("oauth2.googleapis.com", http.Hosts[3]);
    }

    [Theory]
    [InlineData(400, "invalid_grant", SnapshotStatus.NeedsLogin)]
    [InlineData(400, "invalid_client", SnapshotStatus.Failed)]
    [InlineData(503, "invalid_grant", SnapshotStatus.Failed)]
    public async Task OnlyRejectedGrantRequestsNewLogin(int code, string error, SnapshotStatus status)
    {
        var http = new FakeGoogle((code, "{\"error\":\"" + error + "\"}"));
        using var client = new HttpClient(http);
        var google = new GoogleAccountService(client, "client", "test");
        var check = await google.CheckSessionAsync(Target, First.Replace("2099", "2000"));
        Assert.Equal(status, check.Status);
        Assert.Single(http.Hosts);
    }

    [Fact]
    public async Task RevokedPrimaryUsesAnotherGrantAndVerifiesBeforeRestoring()
    {
        var primary = Second.Replace("2099", "2001");
        _store[Target] = primary;
        _store[Backup] = First;
        var http = new FakeGoogle((400, """{"error":"invalid_grant"}"""), (200, """{"email":"me@example.test"}"""));
        using var client = new HttpClient(http);
        var google = new GoogleAccountService(client, "client", "test");
        Assert.True(_recovery.ContainsGrant(Target, "one"));
        Assert.False(_recovery.ContainsGrant(GoogleAccountService.ProfileTargetFor(Other), "one"));
        var (result, restored) = await _recovery.ResolveAsync(Email, primary, blob => google.CheckSessionAsync(Target, blob));
        Assert.True(restored);
        Assert.Equal(First, result.Blob);
        Assert.Equal(primary, _store[Target]);
        Assert.Equal(["oauth2.googleapis.com", "www.googleapis.com"], http.Hosts);
        _recovery.SaveVerified(Email, result.Blob, primary, previousVerified: false, restored: true);
        Assert.Equal(First, _store[Target]);
    }

    [Fact]
    public async Task AnotherExpiredCopyDoesNotResubmitTheSameRevokedGrant()
    {
        _store[Backup] = First.Replace("2099", "2000");
        var http = new FakeGoogle((400, """{"error":"invalid_grant"}"""));
        using var client = new HttpClient(http);
        var google = new GoogleAccountService(client, "client", "test");
        var (result, restored) = await _recovery.ResolveAsync(Email, First.Replace("2099", "2001"),
            blob => google.CheckSessionAsync(Target, blob));
        Assert.False(restored);
        Assert.Equal(SnapshotStatus.NeedsLogin, result.Status);
        Assert.Single(http.Hosts);
    }

    [Fact]
    public async Task PartialOutageAndCancellationNeverAskForLoginOrChangeStoredSession()
    {
        _store[Backup] = First;
        var http = new FakeGoogle((401, "{}"), (502, "{}"));
        using var client = new HttpClient(http);
        var google = new GoogleAccountService(client, "client", "test");
        var (check, _) = await _recovery.ResolveAsync(Email, Second, blob => google.CheckSessionAsync(Target, blob));
        Assert.Equal(SnapshotStatus.Failed, check.Status);
        Assert.Equal(2, http.Hosts.Count);
        await Assert.ThrowsAsync<ProxyFailure>(() => _recovery.ResolveAsync(Email, Second, _ => throw new ProxyFailure()));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _recovery.ResolveAsync(Email, Second, _ => throw new OperationCanceledException()));
        Assert.Equal(0, _writes);
    }
}
