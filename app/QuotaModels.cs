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
    public readonly record struct QuotaWindow(double Percent, DateTime? ResetLocal, bool Disabled, bool IsLowerBound = false)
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
    ///  - retrieveUserQuota returns per-model buckets whose remainingFraction is the most restrictive
    ///    window for that model; its resetTime tells which window it is (&lt;= 5h away => 5-hour window).
    ///  - remainingFraction is a proto oneof, so 0 is sent explicitly; a missing value means "unknown".
    /// </summary>
    public static class QuotaParser
    {
        private enum Family { Other, Gemini, ThirdParty }

        private enum Window { Unknown, Weekly, FiveHour }

        // A 5-hour window always resets within 5 hours; allow a little clock skew.
        private static readonly TimeSpan FiveHourHorizon = TimeSpan.FromHours(5) + TimeSpan.FromMinutes(10);

        private const double FullPercent = 99.95;

        public static SummaryGroups ParseSummary(JsonElement root)
        {
            QuotaGroup? gemini = null, thirdParty = null;
            if (!root.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            {
                return new SummaryGroups(null, null);
            }

            foreach (var g in groups.EnumerateArray())
            {
                if (!g.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                Family family = FamilyFromGroupName(GetString(g, "displayName"));
                var weekly = QuotaWindow.Unknown;
                var fiveHour = QuotaWindow.Unknown;

                foreach (var b in buckets.EnumerateArray())
                {
                    string bucketId = GetString(b, "bucketId") ?? string.Empty;
                    if (family == Family.Other)
                    {
                        family = FamilyFromBucketId(bucketId);
                    }

                    var parsed = new QuotaWindow(ReadPercent(b), ReadReset(b), GetBool(b, "disabled"));
                    switch (WindowOf(bucketId, GetString(b, "window")))
                    {
                        case Window.Weekly: weekly = parsed; break;
                        case Window.FiveHour: fiveHour = parsed; break;
                    }
                }

                if (family == Family.Gemini)
                {
                    gemini ??= new QuotaGroup("Gemini", weekly, fiveHour);
                }
                else if (family == Family.ThirdParty)
                {
                    thirdParty ??= new QuotaGroup("Claude/GPT", weekly, fiveHour);
                }
            }

            return new SummaryGroups(gemini, thirdParty);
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

            if (floor is { } f)
            {
                bool weeklyOpen = !weekly.IsKnown && !weekly.Disabled;
                bool fiveHourOpen = !fiveHour.IsKnown && !fiveHour.Disabled;

                if (f.Percent >= FullPercent)
                {
                    if (weeklyOpen) weekly = new QuotaWindow(100, weekly.ResetLocal, false);
                    if (fiveHourOpen) fiveHour = new QuotaWindow(100, fiveHour.ResetLocal, false);
                }
                else if (f.ResetLocal is { } reset && reset - nowLocal <= FiveHourHorizon)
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
            if (name.Contains("Gemini", StringComparison.OrdinalIgnoreCase)) return Family.Gemini;
            if (name.Contains("Claude", StringComparison.OrdinalIgnoreCase) || name.Contains("GPT", StringComparison.OrdinalIgnoreCase)) return Family.ThirdParty;
            return Family.Other;
        }

        private static Family FamilyFromBucketId(string bucketId)
        {
            if (bucketId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)) return Family.Gemini;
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
            if (bucket.TryGetProperty("remainingFraction", out var p) && p.ValueKind == JsonValueKind.Number)
            {
                return Math.Round(Math.Clamp(p.GetDouble() * 100, 0, 100), 1);
            }
            return -1;
        }

        private static DateTime? ReadReset(JsonElement bucket)
        {
            string? s = GetString(bucket, "resetTime");
            return !string.IsNullOrEmpty(s) &&
                   DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                ? dto.ToLocalTime().DateTime
                : null;
        }

        private static string? GetString(JsonElement e, string name) =>
            e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        private static bool GetBool(JsonElement e, string name) =>
            e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
    }
}
