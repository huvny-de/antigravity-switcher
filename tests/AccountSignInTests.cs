using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class AccountSignInTests
{
    private const string Email = "person@gmail.com";
    private const string Other = "other@example.test";
    private static readonly string Key = SessionLaunch.AccountKey(Email);

    [Theory]
    [InlineData(" PERSON ", Email)]
    [InlineData("Person@GMAIL.com", Email)]
    [InlineData("user.name@workspace.example", "user.name@workspace.example")]
    public void NormalizesGoogleAddress(string input, string expected) =>
        Assert.Equal(expected, SessionLaunch.NormalizeEmail(input));

    [Theory]
    [InlineData(" ")]
    [InlineData("Person <person@gmail.com>")]
    [InlineData("user@domain")]
    [InlineData("a@b@c.test")]
    [InlineData("person@gmail.com\nother@gmail.com")]
    [InlineData("person..name")]
    [InlineData("user:password")]
    public void RejectsInvalidAddressBeforeOpeningLogin(string input) =>
        Assert.Throws<InvalidOperationException>(() => SessionLaunch.NormalizeEmail(input));

    private static Task NoWait(TimeSpan _, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task LateCliStatusIsRetriedWithoutOpeningAnotherLogin()
    {
        int checks = 0, launches = 0;
        bool result = await SessionLaunch.StartAuthorizationAsync(LoginPortal.Cli,
            () => Task.FromResult(++checks < 4 ? SessionLogin.SignedOut : SessionLogin.Matching),
            _ => { launches++; return Task.FromResult(0); }, () => throw new Exception("Unexpected desktop"),
            TestContext.Current.CancellationToken, NoWait);
        Assert.True(result);
        Assert.Equal(4, checks);
        Assert.Equal(1, launches);
    }

    [Fact]
    public async Task DesktopOpensWithoutCliAndWaitsForInteractiveVerification()
    {
        int opened = 0;
        Assert.False(await SessionLaunch.StartAuthorizationAsync(LoginPortal.Desktop,
            () => Task.FromResult(SessionLogin.SignedOut), _ => throw new Exception("Unexpected CLI"), () => opened++,
            TestContext.Current.CancellationToken, NoWait));
        Assert.Equal(1, opened);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NeitherPortalLogsOutAnotherSession(bool desktop)
    {
        var portal = desktop ? LoginPortal.Desktop : LoginPortal.Cli;
        Task<bool> Open(SessionLogin state) => SessionLaunch.StartAuthorizationAsync(portal,
            () => Task.FromResult(state), _ => throw new Exception("No CLI expected"), () => throw new Exception("No desktop expected"),
            TestContext.Current.CancellationToken, NoWait);
        Assert.True(await Open(SessionLogin.Matching));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(SessionLogin.Different));
    }

    [Theory]
    [InlineData(0, 1, "email khác")]
    [InlineData(0, 2, "5 lần")]
    [InlineData(7, 0, "mã lỗi 7")]
    public async Task FailureMessagesSeparateWrongAccountPendingStatusAndLoginError(int exit, int kind, string expected)
    {
        int checks = 0;
        var state = kind == 1 ? SessionLogin.Different : kind == 2 ? SessionLogin.SignedOut : SessionLogin.Matching;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SessionLaunch.ConfirmCliAsync(exit,
            () => { checks++; return Task.FromResult(state); }, TestContext.Current.CancellationToken, NoWait));
        Assert.Contains(expected, error.Message);
        Assert.Equal(kind == 2 ? 5 : 1, checks);
    }

    [Fact]
    public async Task CancelEvenAsLoginCompletesDoesNotReachVerification()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int checks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SessionLaunch.StartAuthorizationAsync(LoginPortal.Cli, () => { checks++; return Task.FromResult(SessionLogin.SignedOut); },
                _ => { stop.Cancel(); return Task.FromResult(0); }, () => throw new Exception("Unexpected desktop"), stop.Token, NoWait));
        Assert.Equal(1, checks);
    }

    [Fact]
    public void CliStatusCanUseStderrButNeverAcceptsAnUnrelatedEmail()
    {
        Assert.Equal(SessionLogin.Matching, SessionLaunch.ReadLogin(new(0, "", $"Signed in as {Email} (Google OAuth)."), Key));
        Assert.Equal(SessionLogin.Different, SessionLaunch.ReadLogin(new(0, "", $"Signed in as {Other} (Google OAuth)."), Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SandboxOnlyMapsReadOnlyApplicationFilesAndDoesNotPassSecrets(bool desktop)
    {
        var portal = desktop ? LoginPortal.Desktop : LoginPortal.Cli;
        var prefs = new SessionPreferences("socks5://proxy.example.test:1080", true, Guid.NewGuid().ToString("N"));
        var args = AuthorizationHost.Arguments(Key, prefs, portal, LoginHost.Sandbox);
        var doc = AuthorizationHost.BuildSandbox(@"C:\runtime", desktop ? @"C:\desktop" : null, args);
        Assert.Equal("Disable", doc.Root!.Element("ClipboardRedirection")!.Value);
        Assert.Equal(desktop ? 2 : 1, doc.Descendants("MappedFolder").Count());
        Assert.All(doc.Descendants("ReadOnly"), item => Assert.Equal("true", item.Value));
        Assert.DoesNotContain(Email, doc.ToString());
        Assert.DoesNotContain(prefs.ProxyAuthId!, doc.ToString());
        Assert.Throws<InvalidOperationException>(() => AuthorizationHost.Parse(args, SessionLaunch.WindowsSid(), true));
        Assert.Throws<InvalidOperationException>(() => AuthorizationHost.Parse(args, "S-1-5-21-123", false));
        var guest = AuthorizationHost.Parse(args, "S-1-5-21-123", true);
        Assert.Equal(portal, guest.Portal);
        Assert.Equal(Key, guest.Key);
        Assert.NotNull(guest.Options.ProxyAuthId);
    }
}
