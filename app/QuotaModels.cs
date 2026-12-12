using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app
{
    /// <summary>
    /// One quota window (weekly or rolling 5-hour).
    /// <see cref="Percent"/> &lt; 0 means the server did not report it.
    /// <see cref="IsLowerBound"/> means only a floor is known ("at least N%").
    /// </summary>
    public readonly record struct QuotaWindow(
        double Percent, DateTime? ResetLocal, bool Disabled, bool IsLowerBound = false, bool IsReported = false)
    {
        public static QuotaWindow Unknown => new(-1, null, false);

        public bool IsKnown => Percent >= 0 && !Disabled;
    }

    public sealed record QuotaGroup(string Label, QuotaWindow Weekly, QuotaWindow FiveHour);

    public sealed record PlanInfo(string ShortLabel, string FullName, string TierId);

    public sealed record AccountSnapshot(QuotaGroup? Gemini, QuotaGroup? ThirdParty, PlanInfo? Plan);

    public sealed record SummaryGroups(QuotaGroup? Gemini, QuotaGroup? ThirdParty);

    /// <summary>Lowest remaining fraction across the per-model buckets of one model family.</summary>
    public readonly record struct ModelFloor(double Percent, DateTime? ResetLocal);

    public sealed record ModelFloors(ModelFloor? Gemini, ModelFloor? ThirdParty);

    /// <summary>
    /// Parses the Cloud Code quota/tier responses.
    ///
    /// Observed behaviour (Antigravity 2.39, Dec 2026):
    ///  - retrieveUserQuotaSummary returns groups per model family, but the "Gemini Models" group is
    ///    missing for some accounts (e.g. Google AI Ultra) and may carry only the weekly bucket.
    ///  - Per-model limits can hint at a restrictive window when a reset is present.
    ///    In 2.40 an "All Models" response can contain only 1.0 placeholders with no reset times.
    ///  - remainingFraction is a proto oneof, so 0 is sent explicitly; a missing value means "unknown".
    /// </summary>
    public static class QuotaParser
    {
        private enum Family { Other, Gemini, ThirdParty }

        private enum Window { Unknown, Weekly, FiveHour }

        // A 5-hour window always resets within 5 hours; allow a little clock skew.
        private static readonly TimeSpan FiveHourHorizon = TimeSpan.FromHours(5) + TimeSpan.FromMinutes(10);

        private const double FullPercent = 99.95;

        public static SummaryGroups? ParseCliSummary(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("status", out var status) &&
                (status.ValueKind != JsonValueKind.String || status.GetString() != "SUCCESS"))
            {
                return null;
            }
            if (root.TryGetProperty("num_turns", out var turns) &&
                (turns.ValueKind != JsonValueKind.Number || !turns.TryGetInt32(out int count) || count != 0))
            {
                return null;
            }
            if (root.TryGetProperty("command", out var command))
            {
                if (GetString(command, "name") != "usage" || !command.TryGetProperty("data", out root))
                {
                    return null;
                }
            }

            var summary = ParseSummary(root);
            return summary.Gemini == null && summary.ThirdParty == null ? null : summary;
        }

        public static SummaryGroups ParseSummary(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new SummaryGroups(null, null);
            }
            if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
            {
                root = response;
            }

            QuotaGroup? gemini = null, thirdParty = null;
            if (!root.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            {
                return new SummaryGroups(null, null);
            }

            foreach (var g in groups.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object ||
                    !g.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                Family groupFamily = FamilyFromGroupName(GetString(g, "displayName") ?? GetString(g, "display_name") ?? GetString(g, "name"));

                foreach (var b in buckets.EnumerateArray())
                {
                    if (b.ValueKind != JsonValueKind.Object) continue;
                    string bucketId = GetString(b, "bucketId") ?? GetString(b, "bucket_id") ?? GetString(b, "id") ?? string.Empty;
                    Family family = FamilyFromBucketId(bucketId);
                    if (family == Family.Other)
                    {
                        if (bucketId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)) continue;
                        family = groupFamily;
                    }

                    Window window = WindowOf(bucketId, GetString(b, "window"));
                    var parsed = new QuotaWindow(ReadPercent(b), ReadReset(b), GetBool(b, "disabled"), IsReported: true);
                    if (window == Window.Unknown || (!parsed.IsKnown && !parsed.Disabled)) continue;

                    if (family == Family.Gemini)
                    {
                        gemini = AddWindow(gemini, "Gemini", window, parsed);
                    }
                    else if (family == Family.ThirdParty)
                    {
                        thirdParty = AddWindow(thirdParty, "Claude/GPT", window, parsed);
                    }
                }
            }

            return new SummaryGroups(gemini, thirdParty);
        }

        private static QuotaGroup AddWindow(QuotaGroup? group, string label, Window window, QuotaWindow value)
        {
            group ??= new QuotaGroup(label, QuotaWindow.Unknown, QuotaWindow.Unknown);
            return window == Window.Weekly ? group with { Weekly = value } : group with { FiveHour = value };
        }

        public static QuotaGroup? PreferSummary(QuotaGroup? preferred, QuotaGroup? fallback)
        {
            if (preferred == null || fallback == null) return preferred ?? fallback;
            return preferred with
            {
                Weekly = preferred.Weekly.IsKnown || preferred.Weekly.Disabled ? preferred.Weekly : fallback.Weekly,
                FiveHour = preferred.FiveHour.IsKnown || preferred.FiveHour.Disabled ? preferred.FiveHour : fallback.FiveHour
            };
        }

        public static bool HasReportedWeekly(QuotaGroup? group) =>
            group?.Weekly is { IsReported: true };

        public static bool AllWindowsFull(AccountSnapshot snapshot)
        {
            static bool Full(QuotaWindow w) => w.IsReported && w.IsKnown && !w.IsLowerBound && w.Percent >= FullPercent;
            static bool Both(QuotaGroup? group) => group != null && Full(group.Weekly) && Full(group.FiveHour);
            return Both(snapshot.Gemini) && Both(snapshot.ThirdParty);
        }

        public static ModelFloors ParsePerModel(JsonElement root)
        {
            ModelFloor? gemini = null, thirdParty = null;
            if (!root.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
            {
                return new ModelFloors(null, null);
            }

            foreach (var b in buckets.EnumerateArray())
            {
                Family family = FamilyFromModelId(GetString(b, "modelId"));
                double pct = ReadPercent(b);
                if (family == Family.Other || pct < 0)
                {
                    continue;
                }

                var floor = new ModelFloor(pct, ReadReset(b));
                if (family == Family.Gemini)
                {
                    gemini = Lower(gemini, floor);
                }
                else
                {
                    thirdParty = Lower(thirdParty, floor);
                }
            }

            return new ModelFloors(gemini, thirdParty);
        }

        /// <summary>
        /// Fills windows the summary did not report using the per-model floor.
        /// The floor is min(weekly, 5h), so the other window is at least that value.
        /// </summary>
        public static QuotaGroup? Merge(string label, QuotaGroup? summary, ModelFloor? floor, DateTime nowLocal)
        {
            var weekly = summary?.Weekly ?? QuotaWindow.Unknown;
            var fiveHour = summary?.FiveHour ?? QuotaWindow.Unknown;

            // A full per-model bucket does not establish either remaining window.
            // Only explicit weekly/5h buckets can confirm 100%.
            if (floor is { Percent: >= 0 and < FullPercent } f)
            {
                bool weeklyOpen = !weekly.IsKnown && !weekly.Disabled;
                bool fiveHourOpen = !fiveHour.IsKnown && !fiveHour.Disabled;

                if (f.ResetLocal is not { } reset || reset <= nowLocal)
                {
                    if (f.Percent > 0)
                    {
                        if (weeklyOpen) weekly = weekly with { Percent = f.Percent, IsLowerBound = true };
                        if (fiveHourOpen) fiveHour = fiveHour with { Percent = f.Percent, IsLowerBound = true };
                    }
                }
                else if (reset - nowLocal <= FiveHourHorizon)
                {
                    if (fiveHourOpen) fiveHour = new QuotaWindow(f.Percent, reset, false);
                    // "at least 0%" says nothing, so only keep a meaningful floor.
                    if (weeklyOpen && f.Percent > 0) weekly = new QuotaWindow(f.Percent, null, false, IsLowerBound: true);
                }
                else
                {
                    if (weeklyOpen) weekly = new QuotaWindow(f.Percent, f.ResetLocal, false);
                    if (fiveHourOpen && f.Percent > 0) fiveHour = new QuotaWindow(f.Percent, null, false, IsLowerBound: true);
                }
            }

            bool anything = weekly.IsKnown || fiveHour.IsKnown || weekly.Disabled || fiveHour.Disabled;
            return anything ? new QuotaGroup(label, weekly, fiveHour) : null;
        }

        public static PlanInfo? ParsePlan(JsonElement root)
        {
            bool paid = root.TryGetProperty("paidTier", out var tier) && tier.ValueKind == JsonValueKind.Object;
            if (!paid && !(root.TryGetProperty("currentTier", out tier) && tier.ValueKind == JsonValueKind.Object))
            {
                return null;
            }

            string id = GetString(tier, "id") ?? string.Empty;
            string name = GetString(tier, "name") ?? id;
            return new PlanInfo(ShortPlanLabel(id, name, paid), name, id);
        }

        /// <summary>Maps tier ids/names (g1-ultra-tier, g1-pro-tier, g1-plus-tier, ...) to a short badge text.</summary>
        public static string ShortPlanLabel(string id, string name, bool paid)
        {
            string core = id.ToLowerInvariant();
            if (core.StartsWith("g1-", StringComparison.Ordinal)) core = core[3..];
            if (core.EndsWith("-tier", StringComparison.Ordinal)) core = core[..^5];

            string text = $"{core} {name}".ToLowerInvariant();
            string label;
            if (text.Contains("ultra")) label = "Ultra";
            else if (Regex.IsMatch(text, @"\bpro\b")) label = "Pro";
            else if (text.Contains("plus")) label = "Plus";
            else if (!paid && core is "free" or "") label = "Free";
            else label = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(core.Replace('-', ' '));

            // Usage multipliers such as "x5" / "x20" / "20x".
            var m = Regex.Match(text, @"\bx\s?(\d{1,3})\b|\b(\d{1,3})\s?x\b");
            if (m.Success)
            {
                label += " x" + (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            }

            return label;
        }

        private static ModelFloor Lower(ModelFloor? current, ModelFloor candidate)
        {
            if (current is not { } c) return candidate;
            if (candidate.Percent < c.Percent) return candidate;
            if (candidate.Percent == c.Percent && c.ResetLocal == null) return candidate;
            return c;
        }

        private static Family FamilyFromGroupName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return Family.Other;
            if (name.Equals("Gemini Models", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Gemini", StringComparison.OrdinalIgnoreCase)) return Family.Gemini;
            if (name.Contains("Claude", StringComparison.OrdinalIgnoreCase) || name.Contains("GPT", StringComparison.OrdinalIgnoreCase)) return Family.ThirdParty;
            return Family.Other;
        }

        private static Family FamilyFromBucketId(string bucketId)
        {
            if (bucketId.Equals("gemini-weekly", StringComparison.OrdinalIgnoreCase) ||
                bucketId.Equals("gemini-5h", StringComparison.OrdinalIgnoreCase)) return Family.Gemini;
            if (bucketId.StartsWith("3p-", StringComparison.OrdinalIgnoreCase)) return Family.ThirdParty;
            return Family.Other;
        }

        private static Family FamilyFromModelId(string? modelId)
        {
            if (string.IsNullOrEmpty(modelId)) return Family.Other;
            if (modelId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)) return Family.Gemini;
            if (modelId.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ||
                modelId.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase)) return Family.ThirdParty;
            return Family.Other;
        }

        private static Window WindowOf(string bucketId, string? window)
        {
            if (string.Equals(window, "weekly", StringComparison.OrdinalIgnoreCase) ||
                bucketId.EndsWith("-weekly", StringComparison.OrdinalIgnoreCase))
            {
                return Window.Weekly;
            }

            if (string.Equals(window, "5h", StringComparison.OrdinalIgnoreCase) ||
                bucketId.EndsWith("-5h", StringComparison.OrdinalIgnoreCase))
            {
                return Window.FiveHour;
            }

            return Window.Unknown;
        }

        private static double ReadPercent(JsonElement bucket)
        {
            if ((bucket.TryGetProperty("remainingFraction", out var p) ||
                 bucket.TryGetProperty("remaining_fraction", out p)) && p.ValueKind == JsonValueKind.Number)
            {
                if (p.TryGetDouble(out double fraction) && fraction is >= 0 and <= 1)
                    return Math.Round(fraction * 100, 1);
            }
            return -1;
        }

        private static DateTime? ReadReset(JsonElement bucket)
        {
            string? s = GetString(bucket, "resetTime") ?? GetString(bucket, "reset_time");
            return !string.IsNullOrEmpty(s) &&
                   DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto) &&
                   dto > DateTimeOffset.UnixEpoch
                ? dto.ToLocalTime().DateTime
                : null;
        }

        private static string? GetString(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        private static bool GetBool(JsonElement e, string name) =>
            e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
    }
}
