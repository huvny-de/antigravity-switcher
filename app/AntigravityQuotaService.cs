using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app
{
    internal static class AntigravityQuotaService
    {
        private const string RpcPath = "/exa.language_server_pb.LanguageServerService/";
        private static readonly HttpClient Http = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        }) { MaxResponseContentBufferSize = 2 * 1024 * 1024 };

        public static async Task<SummaryGroups?> TryFetchAsync(int[] processIds, string email)
        {
            if (processIds.Length == 0) return null;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                var ports = await FindPortsAsync(processIds, timeout.Token);
                var probes = ports.Select(port => TryFetchFromPortAsync(port, email, timeout.Token)).ToList();
                while (probes.Count > 0)
                {
                    var probe = await Task.WhenAny(probes);
                    if (await probe is { } summary)
                    {
                        timeout.Cancel();
                        return summary;
                    }
                    probes.Remove(probe);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                // The desktop app may be stopped or restarting.
            }
            return null;
        }

        private static async Task<HashSet<int>> FindPortsAsync(int[] processIds, CancellationToken token)
        {
            // Only connect to IPv4 loopback listeners owned by the detected language_server processes.
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netstat.exe"), "-ano -p TCP")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var process = Process.Start(start);
            var ports = new HashSet<int>();
            if (process == null) return ports;

            using var output = new StringReader(await process.StandardOutput.ReadToEndAsync(token));
            while (output.ReadLine() is { } line)
            {
                var match = Regex.Match(line, @"^\s*TCP\s+127\.0\.0\.1:(\d+)\s+\S+\s+LISTENING\s+(\d+)\s*$");
                if (match.Success && int.TryParse(match.Groups[1].Value, out int port) &&
                    int.TryParse(match.Groups[2].Value, out int pid) && processIds.Contains(pid))
                {
                    ports.Add(port);
                }
            }
            return ports;
        }

        private static async Task<SummaryGroups?> TryFetchFromPortAsync(int port, string email, CancellationToken token)
        {
            var address = new Uri($"http://127.0.0.1:{port}");
            try
            {
                using var root = await Http.GetAsync(address, token);
                if (!root.IsSuccessStatusCode) return null;

                string html = await root.Content.ReadAsStringAsync(token);
                string csrfToken = Regex.Match(html, @"""csrfToken""\s*:\s*""([a-zA-Z0-9_.~+/=-]{1,512})""").Groups[1].Value;
                if (csrfToken.Length == 0) return null;

                if (!await IsSameAccountAsync(address, csrfToken, email, token)) return null;
                using var quota = await CallAsync(address, csrfToken, "RetrieveUserQuotaSummary", token);
                if (quota == null) return null;

                var summary = QuotaParser.ParseSummary(quota.RootElement);
                if (summary.Gemini == null && summary.ThirdParty == null) return null;
                return await IsSameAccountAsync(address, csrfToken, email, token) ? summary : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                return null;
            }
        }

        private static async Task<bool> IsSameAccountAsync(Uri address, string csrfToken, string email, CancellationToken token)
        {
            using var status = await CallAsync(address, csrfToken, "GetUserStatus", token);
            return status?.RootElement is { ValueKind: JsonValueKind.Object } root &&
                root.TryGetProperty("userStatus", out var user) && user.ValueKind == JsonValueKind.Object &&
                user.TryGetProperty("email", out var value) && value.ValueKind == JsonValueKind.String &&
                string.Equals(value.GetString()?.Trim(), email, StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<JsonDocument?> CallAsync(Uri address, string csrfToken, string method, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, RpcPath + method))
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Connect-Protocol-Version", "1");
            request.Headers.Add("X-Codeium-Csrf-Token", csrfToken);

            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return null;

            await using var body = await response.Content.ReadAsStreamAsync(token);
            return await JsonDocument.ParseAsync(body, cancellationToken: token);
        }
    }
}
