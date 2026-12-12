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

        private static JsonNode BackupCredential(ExportItem item)
        {
            var node = JsonNode.Parse(GoogleAccountService.WithEmail(item.Blob, item.Email))
                ?? throw new JsonException("Dữ liệu phiên không hợp lệ.");
            RemoveProxyFields(node);
            return node;
        }

        private static void RemoveProxyFields(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                foreach (var (key, value) in obj.ToArray())
                {
                    if (key.Contains("proxy", StringComparison.OrdinalIgnoreCase))
                        obj.Remove(key);
                    else
                        RemoveProxyFields(value);
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var value in array) RemoveProxyFields(value);
            }
        }

        /// <summary>One account in the original session shape, excluding proxy settings.</summary>
        public static string BuildSingleBackup(ExportItem item) =>
            BackupCredential(item).ToJsonString(Indented);

        /// <summary>Several accounts with metadata, excluding proxy settings.</summary>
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
                    ["credential"] = BackupCredential(item)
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
        /// Only email and refresh_token, one account per line. Missing tokens are reported in Skipped.
        /// </summary>
        public static (string Json, int Count, List<string> Skipped) BuildTokenList(IReadOnlyList<ExportItem> items)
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
                    ["refresh_token"] = refreshToken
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
