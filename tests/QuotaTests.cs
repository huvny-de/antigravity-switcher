using System.Text.Json;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class QuotaTests
{
    [Fact]
    public void AllModelsPlaceholderDoesNotFillAnyWindow()
    {
        using var all = JsonDocument.Parse("""
            {"groups":[{"displayName":"All Models","buckets":[
              {"bucketId":"gemini-4-neon-high","remainingFraction":1},
              {"bucketId":"claude-opus-5-5-high","remainingFraction":1}
            ]}]}
            """);
        using var models = JsonDocument.Parse("""
            {"buckets":[{"modelId":"gemini-4-neon-high","remainingFraction":1},
                        {"modelId":"claude-opus-5-5-high","remainingFraction":1}]}
            """);
        var summary = QuotaParser.ParseSummary(all.RootElement);
        var floors = QuotaParser.ParsePerModel(models.RootElement);
        var gemini = QuotaParser.Merge("Gemini", summary.Gemini, floors.Gemini, DateTime.Now);
        var other = QuotaParser.Merge("Claude/GPT", summary.ThirdParty, floors.ThirdParty, DateTime.Now);
        Assert.Null(gemini);
        Assert.Null(other);
        Assert.False(QuotaParser.AllWindowsFull(new AccountSnapshot(gemini, other, null)));
    }

    [Fact]
    public void ExplicitLimitsMatchViewUsageIncludingZeroAndDifferentFamilies()
    {
        using var usage = JsonDocument.Parse("""
            {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
              {"name":"Gemini Models","buckets":[
                {"id":"gemini-weekly","remaining_fraction":0.18,"reset_time":"2026-12-18T16:00:00Z"},
                {"id":"gemini-5h","remaining_fraction":0,"reset_time":"2026-12-12T08:00:00Z"}]},
              {"name":"Claude and GPT models","buckets":[
                {"id":"3p-weekly","remaining_fraction":1},
                {"id":"3p-5h","remaining_fraction":1}]}
            ]}}}
            """);
        var summary = QuotaParser.ParseCliSummary(usage.RootElement);
        Assert.NotNull(summary?.Gemini);
        Assert.NotNull(summary.ThirdParty);
        var result = QuotaParser.Merge("Gemini", summary.Gemini, new ModelFloor(100, null), DateTime.Now);
        Assert.NotNull(result);
        Assert.Equal(18, result.Weekly.Percent);
        Assert.Equal(0, result.FiveHour.Percent);
        Assert.True(result.FiveHour.IsKnown);
        Assert.NotEqual(result.Weekly.ResetLocal, result.FiveHour.ResetLocal);
        Assert.Equal(100, summary.ThirdParty.Weekly.Percent);
        Assert.Equal(100, summary.ThirdParty.FiveHour.Percent);
        Assert.False(QuotaParser.AllWindowsFull(new AccountSnapshot(result, summary.ThirdParty, null)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"remaining_fraction":null}""")]
    [InlineData("""{"remaining_fraction":-1}""")]
    [InlineData("""{"remaining_fraction":18}""")]
    [InlineData("""{"remaining_amount":0}""")]
    public void UnknownIsNotAFullOrExhaustedWindow(string incomplete)
    {
        using var usage = JsonDocument.Parse("""
            {"groups":[{"display_name":"Gemini Models","buckets":[
                {"bucket_id":"gemini-weekly","remaining_fraction":1},
                {"bucket_id":"gemini-5h", "window":"5h", REPLACE}
            ]}]}
            """.Replace(", REPLACE", incomplete == "{}" ? "" : ", " + incomplete[1..^1]));
        var summary = QuotaParser.ParseCliSummary(usage.RootElement);
        var gemini = QuotaParser.Merge("Gemini", summary?.Gemini, new ModelFloor(100, null), DateTime.Now);
        Assert.NotNull(gemini);
        Assert.Equal(100, gemini.Weekly.Percent);
        Assert.False(gemini.FiveHour.IsKnown);
        Assert.False(QuotaParser.AllWindowsFull(new AccountSnapshot(gemini, null, null)));
    }

    [Fact]
    public void DisabledLimitDoesNotBecomeZeroOrFull()
    {
        using var usage = JsonDocument.Parse("""
            {"groups":[{"buckets":[{"id":"gemini-5h","disabled":true,"remaining_fraction":1}]}]}
            """);
        var summary = QuotaParser.ParseCliSummary(usage.RootElement);
        Assert.NotNull(summary?.Gemini);
        Assert.True(summary.Gemini.FiveHour.Disabled);
        Assert.False(summary.Gemini.FiveHour.IsKnown);
    }
}
