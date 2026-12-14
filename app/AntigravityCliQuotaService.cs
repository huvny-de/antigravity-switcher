using System.ComponentModel;
using System.IO;
using System.Text.Json;

namespace app
{
    internal static class AntigravityCliQuotaService
    {
        public static async Task<SummaryGroups?> TryFetchAsync(string activeTarget, string activeBlob)
        {
            string cli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "agy", "bin", "agy.exe");
            if (!File.Exists(cli)) return null;

            // Only attribute the result if the same sign-in is active before and after the command.
            string? refreshToken = GoogleAccountService.ParseBlob(activeBlob).RefreshToken;
            if (refreshToken == null || !IsCurrentSession(activeTarget, refreshToken)) return null;

            var command = new AntigravityCli(cli, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var result = await command.RunAsync(
                    ["-p", "/usage", "--output-format", "json", "--print-timeout", "8s", "--log-file", "NUL"], timeout.Token);
                if (result.ExitCode != 0 || !IsCurrentSession(activeTarget, refreshToken)) return null;

                using var response = JsonDocument.Parse(result.Output);
                return QuotaParser.ParseCliSummary(response.RootElement);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or JsonException or OperationCanceledException)
            {
                return null;
            }
        }

        private static bool IsCurrentSession(string activeTarget, string refreshToken)
        {
            try
            {
                var current = LiveCredential.Read();
                if (current.Target != activeTarget || GoogleAccountService.ParseBlob(current.Blob).RefreshToken != refreshToken)
                    return false;

                // Older agy builds may still use the legacy entry. /usage does not identify its account.
                if (!current.IsUnified) return true;
                string? legacy = WinCredNative.Read(LiveCredential.LegacyTarget);
                return string.IsNullOrEmpty(legacy) || GoogleAccountService.ParseBlob(legacy).RefreshToken == refreshToken;
            }
            catch (Win32Exception) { return false; }
        }
    }
}
