using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace app
{
    public sealed record ExportItem(string Email, string Target, string Blob, bool Active, PlanInfo? Plan);

    /// <summary>Builds the JSON text of credential exports (no I/O, no UI).</summary>
    public static class CredentialExport
    {
        private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>One account: the raw credential blob (same shape as gemini:antigravity) with id_token_email set.</summary>
        public static string BuildSingleBackup(ExportItem item) =>
            GoogleAccountService.PrettyPrint(GoogleAccountService.WithEmail(item.Blob, item.Email));

        /// <summary>Several accounts with metadata, each carrying its full credential blob.</summary>
        public static string BuildBackup(IReadOnlyList<ExportItem> items)
        {
            var accounts = new JsonArray();
            foreach (var item in items)
            {
                accounts.Add(new JsonObject
                {
                    ["email"] = item.Email,
                    ["credential_target"] = item.Target,
                    ["active"] = item.Active,
                    ["plan"] = item.Plan?.ShortLabel,
                    ["plan_name"] = item.Plan?.FullName,
                    ["credential"] = JsonNode.Parse(GoogleAccountService.WithEmail(item.Blob, item.Email))
                });
            }

            var root = new JsonObject
            {
                ["format"] = "antigravity-switcher/credentials-v1",
                ["exported_at"] = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture),
                ["accounts"] = accounts
            };
            return root.ToJsonString(Indented);
        }

        /// <summary>
        /// <c>[{"email":"…","refresh_token":"…","proxy_url":"…"}]</c>, one account per line so proxies are easy
        /// to edit by hand. Accounts without a refresh token are left out and reported in <c>Skipped</c>.
        /// </summary>
        public static (string Json, int Count, List<string> Skipped) BuildTokenList(IReadOnlyList<ExportItem> items, string proxyUrl)
        {
            var lines = new List<string>();
            var skipped = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in items)
            {
                if (!seen.Add(item.Email)) continue;

                string? refreshToken = GoogleAccountService.ParseBlob(item.Blob).RefreshToken;
                if (string.IsNullOrEmpty(refreshToken))
                {
                    skipped.Add(item.Email);
                    continue;
                }

                var entry = new JsonObject
                {
                    ["email"] = item.Email,
                    ["refresh_token"] = refreshToken,
                    ["proxy_url"] = proxyUrl ?? string.Empty
                };
                lines.Add("  " + entry.ToJsonString(Compact));
            }

            var sb = new StringBuilder();
            sb.Append('[');
            if (lines.Count > 0)
            {
                sb.Append(Environment.NewLine);
                sb.Append(string.Join("," + Environment.NewLine, lines));
                sb.Append(Environment.NewLine);
            }
            sb.Append(']');
            sb.Append(Environment.NewLine);
            return (sb.ToString(), lines.Count, skipped);
        }
    }
}
