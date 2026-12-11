using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace app
{
    internal static class AntigravityCliQuotaService
    {
        public static async Task<SummaryGroups?> TryFetchAsync(string activeBlob)
        {
            string cli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "agy", "bin", "agy.exe");
            if (!File.Exists(cli)) return null;

            // On Windows agy uses the same Credential Manager entry. Attribute the result
            // to the verified live session only if that sign-in still matches after the command.
            string? refreshToken = GoogleAccountService.ParseBlob(activeBlob).RefreshToken;
            if (refreshToken == null || !IsCurrentSession(refreshToken)) return null;

            var start = new ProcessStartInfo(cli)
            {
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            foreach (string arg in new[] { "-p", "/usage", "--output-format", "json", "--print-timeout", "8s", "--log-file", "NUL" })
            {
                start.ArgumentList.Add(arg);
            }
            foreach (string variable in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "GOOGLE_APPLICATION_CREDENTIALS" })
            {
                start.Environment.Remove(variable);
            }

            using var process = new Process { StartInfo = start };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                if (!process.Start()) return null;
                process.StandardInput.Close();

                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                await Task.WhenAll(process.WaitForExitAsync(timeout.Token), output, errors);
                if (process.ExitCode != 0 || !IsCurrentSession(refreshToken)) return null;

                using var response = JsonDocument.Parse(await output);
                return QuotaParser.ParseCliSummary(response.RootElement);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited) process.Kill();
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                return null;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or JsonException)
            {
                return null;
            }
        }

        private static bool IsCurrentSession(string refreshToken)
        {
            string? blob = WinCredNative.Read(GoogleAccountService.ActiveCredentialTarget);
            return GoogleAccountService.ParseBlob(blob).RefreshToken == refreshToken;
        }
    }
}
