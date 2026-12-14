using System.Globalization;

namespace app;

internal enum ProfileFilter { All, Favorites, NeedsLogin, LowQuota, TestPassed, TestFailed, Untested }
internal enum ProfileSort { Default, Email, Newest, LastTest, GeminiWeek, ThirdPartyWeek }

// A row's display data only. Searching and sorting never need the credential blob.
internal sealed record ProfileListItem(string Target, string Email, ProfileDetails Details, SnapshotResult? Quota)
{
    public bool Matches(string[] terms) => terms.All(term =>
        Contains(Email, term) || Contains(Details.Tag, term) || Contains(Details.Note, term)
        || Contains(Details.LastTest?.Model, term) || (Details.HasTestError && Contains("Test lỗi", term)));

    private static bool Contains(string? value, string term) => value != null &&
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(value, term,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    private static double? Reported(QuotaWindow? window) =>
        window is { IsKnown: true, IsLowerBound: false } w ? w.Percent : null;

    private static bool Low(QuotaGroup? group) =>
        Reported(group?.Weekly) < 15 || Reported(group?.FiveHour) < 15;

    public bool Matches(ProfileFilter filter) => filter switch
    {
        ProfileFilter.Favorites => Details.Favorite,
        ProfileFilter.NeedsLogin => Quota?.Status is SnapshotStatus.NeedsLogin or SnapshotStatus.RefreshUnavailable,
        ProfileFilter.LowQuota => Low(Quota?.Snapshot?.Gemini) || Low(Quota?.Snapshot?.ThirdParty),
        ProfileFilter.TestPassed => Details.LastTest is { Error: null },
        ProfileFilter.TestFailed => Details.HasTestError,
        ProfileFilter.Untested => Details.LastTest == null,
        _ => true
    };

    public static IEnumerable<ProfileListItem> Sort(IEnumerable<ProfileListItem> rows, ProfileSort sort) =>
        sort switch
        {
            ProfileSort.Email => rows.OrderBy(r => r.Email, StringComparer.OrdinalIgnoreCase),
            ProfileSort.Newest => rows.OrderByDescending(r => r.Details.CreatedOn),
            ProfileSort.LastTest => rows.OrderByDescending(r => r.Details.LastTest?.TestedAt),
            ProfileSort.GeminiWeek => rows.OrderByDescending(r => Reported(r.Quota?.Snapshot?.Gemini?.Weekly)),
            ProfileSort.ThirdPartyWeek => rows.OrderByDescending(r => Reported(r.Quota?.Snapshot?.ThirdParty?.Weekly)),
            _ => rows.OrderByDescending(r => r.Details.Favorite)
        };
}
