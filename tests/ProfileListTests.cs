using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class ProfileListTests
{
    private static readonly ProfileListItem Plain =
        new("target", "demo@example.test", new ProfileDetails(null, false), null);

    private static ProfileListItem WithQuota(QuotaWindow weekly, bool gemini = true)
    {
        var group = new QuotaGroup("model", weekly, QuotaWindow.Unknown);
        var snapshot = new AccountSnapshot(gemini ? group : null, gemini ? null : group, null);
        return Plain with { Quota = new SnapshotResult(SnapshotStatus.Ok, snapshot) };
    }

    [Fact]
    public void SearchMatchesWordsAcrossFieldsAndIgnoresCaseAndAccents()
    {
        var details = new ProfileDetails(null, false, "Thiết kế",
            new ModelTestResult("gemini-test", DateTimeOffset.UtcNow, 300, null), true, "Nội bộ");
        var row = Plain with { Details = details };
        Assert.True(row.Matches(["demo@", "thiet", "KE", "noi", "gemini"]));
        Assert.False(row.Matches(["demo", "other"]));
        Assert.True(row.Matches(ProfileFilter.Favorites));
        Assert.True(row.Matches(ProfileFilter.TestPassed));
        Assert.False(row.Matches(ProfileFilter.Untested));
        Assert.True(Plain.Matches(ProfileFilter.Untested));
        Assert.False(Plain.Matches(ProfileFilter.TestPassed));
        Assert.False(Plain.Matches(ProfileFilter.TestFailed));
    }

    [Fact]
    public void ExpiryIsSeparateFromNetworkErrorsAndLowQuota()
    {
        Assert.True((Plain with { Quota = SnapshotResult.NeedsLogin }).Matches(ProfileFilter.NeedsLogin));
        Assert.True((Plain with { Quota = SnapshotResult.RefreshUnavailable }).Matches(ProfileFilter.NeedsLogin));
        Assert.False((Plain with { Quota = SnapshotResult.Failed }).Matches(ProfileFilter.NeedsLogin));
        Assert.False(Plain.Matches(ProfileFilter.LowQuota));
        Assert.True(WithQuota(new QuotaWindow(0, null, false)).Matches(ProfileFilter.LowQuota));
        Assert.True(WithQuota(new QuotaWindow(14.9, null, false), false).Matches(ProfileFilter.LowQuota));
        Assert.False(WithQuota(new QuotaWindow(15, null, false)).Matches(ProfileFilter.LowQuota));
        Assert.False(WithQuota(new QuotaWindow(1, null, false, true)).Matches(ProfileFilter.LowQuota));
        Assert.False(WithQuota(new QuotaWindow(0, null, true)).Matches(ProfileFilter.LowQuota));
        Assert.False(WithQuota(QuotaWindow.Unknown).Matches(ProfileFilter.LowQuota));
    }

    [Fact]
    public void SortUsesSelectedQuotaAndPlacesUnknownReadingsLast()
    {
        var low = WithQuota(new QuotaWindow(0, null, false));
        var high = WithQuota(new QuotaWindow(80, null, false));
        var third = WithQuota(new QuotaWindow(75, null, false), false);
        ProfileListItem[] rows = [Plain, low, high, third];
        Assert.Equal([high, low, Plain, third], ProfileListItem.Sort(rows, ProfileSort.GeminiWeek));
        Assert.Equal([third, Plain, low, high], ProfileListItem.Sort(rows, ProfileSort.ThirdPartyWeek));
    }

    [Fact]
    public void DefaultOrderIsStableAndOtherSortsUseTheirOwnField()
    {
        var test = new ModelTestResult("model", DateTimeOffset.UtcNow, 100, "Lỗi");
        var older = Plain with { Email = "z@example.test",
            Details = new ProfileDetails(new DateOnly(2026, 1, 1), false, LastTest: test, Favorite: true) };
        var newer = Plain with { Email = "a@example.test", Details = new ProfileDetails(
            new DateOnly(2026, 1, 2), false, LastTest: test with { TestedAt = test.TestedAt.AddHours(-1) }) };
        ProfileListItem[] rows = [Plain, older, newer];
        Assert.True(older.Matches(ProfileFilter.TestFailed));
        Assert.Equal([older, Plain, newer], ProfileListItem.Sort(rows, ProfileSort.Default));
        Assert.Equal([newer, Plain, older], ProfileListItem.Sort(rows, ProfileSort.Email));
        Assert.Equal([newer, older, Plain], ProfileListItem.Sort(rows, ProfileSort.Newest));
        Assert.Equal([older, newer, Plain], ProfileListItem.Sort(rows, ProfileSort.LastTest));
    }
}
