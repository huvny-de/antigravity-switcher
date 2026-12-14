using app;
using System.IO;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class ModelTestServiceTests
{
    private const string Email = "alice@example.test";
    private static readonly CliResponse SignedIn = new(0, "Signed in as Alice@example.test (Google OAuth).\r\n");
    private static readonly CliResponse Other = new(0, "Signed in as bob@example.test (Google OAuth).");
    private static readonly TestModel Model = new("gemini-test-low", "Gemini Test (Low)");

    private sealed class Script(params CliResponse[] responses)
    {
        public List<string[]> Calls { get; } = [];
        public Task<CliResponse> Run(string[] args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(args);
            return Task.FromResult(responses[Calls.Count - 1]);
        }
    }

    [Fact]
    public async Task ListsOnlyUsableModelsWithoutSendingAPrompt()
    {
        var script = new Script(SignedIn, new(0, "Fetching available models...\r\n" +
            "gemini-test-low\tGemini Test (Low)\r\ngemini-test-low\tDuplicate\r\n" +
            "--flag\tInvalid\r\ninvalid name\tBad\r\nother-1.2\tOther (High)\r\n"));
        var models = await new ModelTestService(script.Run).ListAsync(Email, TestContext.Current.CancellationToken);
        Assert.Equal([Model, new TestModel("other-1.2", "Other (High)")], models);
        Assert.Equal(["login --status", "models"], script.Calls.Select(args => string.Join(' ', args)));
    }

    [Fact]
    public async Task ReopeningAndRestartingUseSavedModelsWithoutStartingAgy()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            const string proxy = "http://proxy.example.test:8181";
            var token = TestContext.Current.CancellationToken;
            var script = new Script(SignedIn, new(0, $"{Model.Id}\t{Model.Name}\n", "diagnostics"));
            var service = new ModelTestService(script.Run, new ModelListCache(temp.FullName), proxy);
            Assert.Equal([Model], await service.ListAsync(Email, token));
            Assert.Equal([Model], await service.ListAsync(Email.ToUpperInvariant(), token));
            Assert.Equal(2, script.Calls.Count);
            var file = Assert.Single(temp.GetFiles());
            var json = File.ReadAllText(file.FullName);
            Assert.DoesNotContain(Email, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(proxy, json);
            Assert.DoesNotContain("diagnostics", json);

            var reloaded = new ModelListCache(temp.FullName);
            var next = new Script(Other);
            var reopened = new ModelTestService(next.Run, reloaded, proxy);
            Assert.Equal([Model], await reopened.ListAsync(Email, token));
            Assert.Empty(next.Calls);
            Assert.Null(reloaded.Get("bob@example.test", proxy));
            Assert.Null(reloaded.Get(Email, ""));
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.TestAsync(Email, Model, token));
            Assert.Equal(["login", "--status"], Assert.Single(next.Calls));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task ExpiredListAndManualRefreshReplaceOnlyOnSuccess()
    {
        var cache = new ModelListCache();
        var token = TestContext.Current.CancellationToken;
        var old = new ModelList(DateTimeOffset.UtcNow.AddDays(-2), [Model]);
        cache.Store(Email, "", old);
        var script = new Script(SignedIn, new(0, "new-1\tNew model"), SignedIn, new(1, "error"),
            SignedIn, new(0, "new-2\tSecond model"));
        var service = new ModelTestService(script.Run, cache);
        Assert.Same(old, service.Cached(Email));
        Assert.Equal("new-1", Assert.Single(await service.ListAsync(Email, token)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListAsync(Email, token, force: true));
        Assert.Equal("new-1", Assert.Single(await service.ListAsync(Email, token)).Id);
        Assert.Equal("new-2", Assert.Single(await service.ListAsync(Email, token, force: true)).Id);
        Assert.Equal(6, script.Calls.Count);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"FetchedAt":"2026-01-01T00:00:00Z","Models":[null]}""")]
    [InlineData("""{"FetchedAt":"2026-01-01T00:00:00Z","Models":[{"Id":"--flag","Name":"bad"}]}""")]
    public void CorruptOrUnsafeDiskEntriesAreIgnored(string contents)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            new ModelListCache(temp.FullName).Store(Email, "", new(DateTimeOffset.UtcNow, [Model]));
            File.WriteAllText(Assert.Single(temp.GetFiles()).FullName, contents);
            Assert.Null(new ModelListCache(temp.FullName).Get(Email, ""));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task SendsOnePromptWithSelectedModelAndChecksIdentityTwice()
    {
        var script = new Script(SignedIn, new(0, "OK\r\n"), SignedIn);
        var result = await new ModelTestService(script.Run).TestAsync(Email, Model, TestContext.Current.CancellationToken);
        Assert.Null(result.Error);
        Assert.Equal(Model.Id, result.Model);
        Assert.NotEqual(default, result.TestedAt);
        Assert.True(result.DurationMs >= 0);
        Assert.Equal(3, script.Calls.Count);
        Assert.Equal(["login", "--status"], script.Calls[0]);
        Assert.Equal(["login", "--status"], script.Calls[2]);
        var prompt = script.Calls[1];
        Assert.Equal("-p", prompt[0]);
        Assert.Equal(Model.Id, prompt[Array.IndexOf(prompt, "--model") + 1]);
        Assert.DoesNotContain(Email, string.Join(" ", prompt));
    }

    [Theory]
    [InlineData(0, "", "")]
    [InlineData(0, "unexpected private response", "")]
    [InlineData(3, "OK", "AGY_ERROR: RESOURCE_EXHAUSTED private details")]
    [InlineData(1, "private", "private details")]
    public async Task DetectsFailuresWithoutSavingRawResponses(int exitCode, string output, string diagnostics)
    {
        var script = new Script(SignedIn, new(exitCode, output, diagnostics), SignedIn);
        var result = await new ModelTestService(script.Run).TestAsync(Email, Model, TestContext.Current.CancellationToken);
        Assert.NotNull(result.Error);
        Assert.DoesNotContain("private", result.Error);
        if (exitCode == 3) Assert.Contains("hạn mức", result.Error);
    }

    [Fact]
    public async Task NeverSendsForWrongAccountOrReturnsResultAfterASwitch()
    {
        var token = TestContext.Current.CancellationToken;
        foreach (var invalid in new[] { Other, new CliResponse(1, ""), new CliResponse(0, "unknown") })
        {
            var before = new Script(invalid);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new ModelTestService(before.Run).TestAsync(Email, Model, token));
            Assert.Equal(["login", "--status"], Assert.Single(before.Calls));

            var after = new Script(SignedIn, new(0, "OK"), invalid);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new ModelTestService(after.Run).TestAsync(Email, Model, token));
            Assert.Equal(3, after.Calls.Count);
        }
    }

    [Fact]
    public async Task TimeoutIsAResultButCancelDoesNotReplaceThePreviousTest()
    {
        using var cancel = new CancellationTokenSource();
        var timedOut = new ModelTestService((args, _) => args[0] == "-p"
            ? throw new OperationCanceledException() : Task.FromResult(SignedIn));
        var result = await timedOut.TestAsync(Email, Model, TestContext.Current.CancellationToken);
        Assert.Contains("Hết thời gian", result.Error);

        var canceled = new ModelTestService((args, token) =>
        {
            if (args[0] == "-p") cancel.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(SignedIn);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.TestAsync(Email, Model, cancel.Token));
    }
}
