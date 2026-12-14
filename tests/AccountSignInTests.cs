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

    private sealed class FakeCli(string? current)
    {
        public string? Current = current;
        public List<string> Calls { get; } = [];
        public bool LogoutFails { get; init; }

        public Task<CliResponse> RunAsync(string[] args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(string.Join(' ', args));
            if (args is ["login", "--status"])
                return Task.FromResult(Current == null ? new CliResponse(1, "") :
                    new CliResponse(0, $"Signed in as {Current} (Google OAuth)."));
            Assert.Equal(["logout"], args);
            if (!LogoutFails) Current = null;
            return Task.FromResult(new CliResponse(0, ""));
        }

        public Task<int> LoginAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Null(Current);
            Calls.Add("interactive");
            Current = Email;
            return Task.FromResult(0);
        }
    }

    [Fact]
    public async Task NewAddressOpensOneLoginThenVerifiesAndReusesItWhenAlreadySignedIn()
    {
        var cli = new FakeCli(null);
        Assert.True(await SessionLaunch.SignInAsync(Key, cli.RunAsync, cli.LoginAsync, null, TestContext.Current.CancellationToken));
        Assert.Equal(["login --status", "interactive", "login --status"], cli.Calls);
        cli.Calls.Clear();
        cli.Current = Email.ToUpperInvariant();
        Assert.True(await SessionLaunch.SignInAsync(Key, cli.RunAsync, cli.LoginAsync, null, TestContext.Current.CancellationToken));
        Assert.Equal(["login --status"], cli.Calls);
    }

    [Fact]
    public async Task NormalLauncherAndDeclinedReplacementKeepTheOtherSession()
    {
        var cli = new FakeCli(Other);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SessionLaunch.SignInAsync(Key, cli.RunAsync, cli.LoginAsync, null, TestContext.Current.CancellationToken));
        Assert.False(await SessionLaunch.SignInAsync(Key, cli.RunAsync, cli.LoginAsync, _ => false, TestContext.Current.CancellationToken));
        Assert.Equal(["login --status", "login --status"], cli.Calls);
        Assert.Equal(Other, cli.Current);
    }

    [Fact]
    public async Task ExplicitConfirmationChecksOldEmailAndSignOutBeforeOpeningLogin()
    {
        var cli = new FakeCli(Other);
        Assert.True(await SessionLaunch.SignInAsync(Key, cli.RunAsync, cli.LoginAsync,
            current => current == Other, TestContext.Current.CancellationToken));
        Assert.Equal(["login --status", "login --status", "logout", "login --status", "interactive", "login --status"], cli.Calls);
    }

    [Fact]
    public async Task FailedOrDeclinedBackupNeverLogsOutThePreviousAccount()
    {
        var cli = new FakeCli(Other);
        var token = TestContext.Current.CancellationToken;
        Assert.False(await SessionLaunch.SignInAsync(Key, cli.RunAsync, cli.LoginAsync, _ => false, token,
            (_, _) => throw new Exception("No backup expected")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionLaunch.SignInAsync(Key,
            cli.RunAsync, cli.LoginAsync, _ => true, token, (current, _) =>
            {
                Assert.Equal(Other, current);
                throw new InvalidOperationException("backup failed");
            }));
        Assert.Equal(Other, cli.Current);
        Assert.DoesNotContain("logout", cli.Calls);
    }

    [Fact]
    public async Task ExplicitReauthenticationChecksTheSameEmailAgainAfterBackup()
    {
        var cli = new FakeCli(Email);
        Assert.True(await SessionLaunch.SignInAsync(Key, cli.RunAsync, cli.LoginAsync, email => email == Email,
            TestContext.Current.CancellationToken, (email, _) =>
            {
                Assert.Equal(Email, email);
                cli.Calls.Add("backup");
                return Task.CompletedTask;
            }, reauthenticate: true));
        Assert.Equal(["login --status", "backup", "login --status", "logout", "login --status", "interactive", "login --status"], cli.Calls);
    }

    [Fact]
    public async Task ConcurrentChangeOrFailedLogoutStopsLogin()
    {
        var cli = new FakeCli(Other) { LogoutFails = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionLaunch.SignInAsync(Key,
            cli.RunAsync, cli.LoginAsync, _ => { cli.Current = "changed@example.test"; return true; }, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("logout", cli.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionLaunch.SignInAsync(Key,
            cli.RunAsync, cli.LoginAsync, _ => true, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("interactive", cli.Calls);
    }

    [Theory]
    [InlineData(0, Other)]
    [InlineData(0, null)]
    [InlineData(1, Email)]
    public async Task UnsuccessfulOrWrongSignInCannotProceedToSave(int exitCode, string? current)
    {
        var cli = new FakeCli(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionLaunch.SignInAsync(Key, cli.RunAsync,
            _ => { cli.Current = current; return Task.FromResult(exitCode); }, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancelEvenAsLoginCompletesDoesNotReachSave()
    {
        var cli = new FakeCli(null);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SessionLaunch.SignInAsync(Key, cli.RunAsync,
            _ => { cli.Current = Email; stop.Cancel(); return Task.FromResult(0); }, null, stop.Token));
    }
}
