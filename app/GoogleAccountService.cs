using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace app
{
    public sealed record SessionTokens(string? AccessToken, string? RefreshToken, DateTime? ExpiryUtc, string? StoredEmail);

    public enum SnapshotStatus { Ok, NeedsLogin, Failed, RefreshUnavailable, ProxyBlocked }

    // Keep credentials out of generated record ToString() output.
    internal sealed class SessionCheck(SnapshotStatus status, string blob, string? email = null)
    {
        public SnapshotStatus Status { get; } = status;
        public string Blob { get; } = blob;
        public string? Email { get; } = email;
        public bool CanRetry => Status is SnapshotStatus.NeedsLogin or SnapshotStatus.RefreshUnavailable;
    }

    public sealed record SnapshotResult(SnapshotStatus Status, AccountSnapshot? Snapshot)
    {
        public static readonly SnapshotResult NeedsLogin = new(SnapshotStatus.NeedsLogin, null);
        public static readonly SnapshotResult Failed = new(SnapshotStatus.Failed, null);
        public static readonly SnapshotResult RefreshUnavailable = new(SnapshotStatus.RefreshUnavailable, null);
        public static readonly SnapshotResult ProxyBlocked = new(SnapshotStatus.ProxyBlocked, null);
    }

    /// <summary>
    /// Google-side operations for stored Antigravity sessions: OAuth refresh, identity (email),
    /// quota and subscription tier. Refreshed tokens are written back only to the switcher's own
    /// profile slots, never to the live Antigravity credential.
    /// </summary>
    public sealed class GoogleAccountService
    {
        public const string ProfileTargetPrefix = "gemini:antigravity_profile_";
        public const string CredentialUserName = "antigravity";
        public const string DefaultEndpoint = "https://daily-cloudcode-pa.googleapis.com";
        public const string DefaultUserAgent = "antigravity";

        private const string LoadCodeAssistBody =
            "{\"metadata\":{\"ideType\":\"ANTIGRAVITY\",\"platform\":\"WINDOWS_AMD64\",\"pluginType\":\"GEMINI\"}}";

        private static readonly TimeSpan ExpirySkew = TimeSpan.FromMinutes(2);
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

        private readonly ConcurrentDictionary<string, string> _verifiedEmailByRefreshToken = new();
        private readonly ConcurrentDictionary<string, TokenGrant> _grantByRefreshToken = new();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _refreshGates = new();
        private readonly HttpClient _client;
        private readonly bool _proxied;

        internal const string ClientIdVariable = "ANTIGRAVITY_SWITCHER_CLIENT_ID";
        internal const string ClientSecretVariable = "ANTIGRAVITY_SWITCHER_CLIENT_SECRET";
        private readonly string? _clientId;
        private readonly string? _clientSecret;

        public GoogleAccountService() : this(Http, Environment.GetEnvironmentVariable(ClientIdVariable),
            Environment.GetEnvironmentVariable(ClientSecretVariable)) { }

        internal GoogleAccountService(HttpClient tokenClient, string? clientId, string? clientSecret, bool proxied = false)
        {
            _client = tokenClient;
            _proxied = proxied;
            _clientId = clientId;
            _clientSecret = clientSecret;
        }

        internal bool CanRefresh => !string.IsNullOrWhiteSpace(_clientId) && !string.IsNullOrWhiteSpace(_clientSecret);

        #region Blob helpers

        public static bool IsProfileTarget(string target) =>
            target.StartsWith(ProfileTargetPrefix, StringComparison.OrdinalIgnoreCase);

        public static string ProfileTargetFor(string email) => ProfileTargetPrefix + email;

        public static string? EmailFromTarget(string target) =>
            IsProfileTarget(target) && target.Length > ProfileTargetPrefix.Length ? target[ProfileTargetPrefix.Length..] : null;

        public static SessionTokens ParseBlob(string? blob)
        {
            if (string.IsNullOrEmpty(blob)) return new SessionTokens(null, null, null, null);
            string? at = null, rt = null, email = null;
            DateTime? expiry = null;
            try
            {
                using var doc = JsonDocument.Parse(blob);
                var root = doc.RootElement;
                if (root.TryGetProperty("token", out var tok) && tok.ValueKind == JsonValueKind.Object)
                {
                    at = GetString(tok, "access_token");
                    rt = GetString(tok, "refresh_token");
                    if (GetString(tok, "expiry") is { } exp &&
                        DateTimeOffset.TryParse(exp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                    {
                        expiry = dto.UtcDateTime;
                    }
                }

                email = GetString(root, "id_token_email");
                if (string.IsNullOrWhiteSpace(email))
                {
                    email = ExtractEmailFromIdToken(GetString(root, "id_token"));
                }
            }
            catch { }

            return new SessionTokens(
                string.IsNullOrEmpty(at) ? null : at,
                string.IsNullOrEmpty(rt) ? null : rt,
                expiry,
                string.IsNullOrWhiteSpace(email) ? null : email);
        }

        /// <summary>Returns the blob with <c>id_token_email</c> set, keeping it under the Credential Manager size limit.</summary>
        public static string WithEmail(string blob, string email, bool? unified = null)
        {
            if (string.IsNullOrEmpty(blob) || string.IsNullOrWhiteSpace(email)) return blob;
            try
            {
                if (JsonNode.Parse(blob) is JsonObject obj)
                {
                    obj["id_token_email"] = email;
                    // Only adapt the format when activating a slot. Saved profiles keep their original fields.
                    if (unified == true) obj["unified"] = true;
                    if (unified == false) obj.Remove("unified");
                    return Fit(obj);
                }
            }
            catch { }
            return blob;
        }

        public static string PrettyPrint(string blob)
        {
            try
            {
                var node = JsonNode.Parse(blob);
                if (node != null)
                {
                    return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                }
            }
            catch { }
            return blob;
        }

        private static string Fit(JsonObject obj)
        {
            string json = obj.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) > WinCredNative.MaxBlobBytes && obj.ContainsKey("id_token"))
            {
                obj.Remove("id_token");
                json = obj.ToJsonString();
            }
            return json;
        }

        private static string? ExtractEmailFromIdToken(string? idToken)
        {
            if (string.IsNullOrWhiteSpace(idToken)) return null;
            try
            {
                var parts = idToken.Split('.');
                if (parts.Length < 2) return null;

                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
                var email = GetString(doc.RootElement, "email");
                return string.IsNullOrWhiteSpace(email) ? null : email;
            }
            catch { }
            return null;
        }

        private static string? GetString(JsonElement e, string name) =>
            e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        #endregion

        #region Tokens

        private sealed record TokenGrant(string AccessToken, DateTime ExpiryUtc, string? NewRefreshToken, string? Email);

        private static bool IsFresh(string? accessToken, DateTime? expiryUtc) =>
            !string.IsNullOrEmpty(accessToken) && expiryUtc.HasValue && expiryUtc.Value > DateTime.UtcNow + ExpirySkew;

        /// <summary>Email Google confirmed for this session in this app run (userinfo / id_token), if any.</summary>
        public string? CachedVerifiedEmail(string? blob)
        {
            var rt = ParseBlob(blob).RefreshToken;
            return rt != null && _verifiedEmailByRefreshToken.TryGetValue(rt, out var email) ? email : null;
        }

        /// <summary>
        /// Returns a usable access token, refreshing it when it is expired or when Google just rejected
        /// <paramref name="rejectedToken"/> (401). AccessToken is null when the session cannot be used;
        /// NeedsLogin tells whether Google rejected the refresh token itself.
        /// </summary>
        public async Task<(string? AccessToken, string Blob, bool NeedsLogin)> GetAccessTokenAsync(string target, string blob, string? rejectedToken = null, bool persist = true)
        {
            var t = ParseBlob(blob);
            bool Usable(string? token, DateTime? expiryUtc) => IsFresh(token, expiryUtc) && token != rejectedToken;

            if (Usable(t.AccessToken, t.ExpiryUtc) ||
                (!CanRefresh && t.AccessToken != null && t.AccessToken != rejectedToken && t.ExpiryUtc > DateTime.UtcNow))
                return (t.AccessToken, blob, false);
            if (t.RefreshToken == null) return (null, blob, true);
            if (!CanRefresh) return (null, blob, false);

            // Switching uses the returned blob. A cached token alone would leave an expired token in it.
            if (_grantByRefreshToken.TryGetValue(t.RefreshToken, out var cached) && Usable(cached.AccessToken, cached.ExpiryUtc))
            {
                return (cached.AccessToken, ApplyGrant(blob, cached), false);
            }

            var gate = _refreshGates.GetOrAdd(t.RefreshToken, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                // Another caller (same account, e.g. live session + its slot) may have refreshed meanwhile.
                if (_grantByRefreshToken.TryGetValue(t.RefreshToken, out cached) && Usable(cached.AccessToken, cached.ExpiryUtc))
                {
                    return (cached.AccessToken, ApplyGrant(blob, cached), false);
                }

                var (grant, invalidGrant) = await RequestTokenAsync(t.RefreshToken);
                if (grant == null) return (null, blob, invalidGrant);

                _grantByRefreshToken[t.RefreshToken] = grant;
                if (grant.NewRefreshToken != null)
                {
                    _grantByRefreshToken[grant.NewRefreshToken] = grant;
                }
                if (grant.Email != null)
                {
                    _verifiedEmailByRefreshToken[t.RefreshToken] = grant.Email;
                    if (grant.NewRefreshToken != null) _verifiedEmailByRefreshToken[grant.NewRefreshToken] = grant.Email;
                }

                string updated = ApplyGrant(blob, grant);
                // A manual save can replace the slot while the refresh request is in flight.
                if (persist && IsProfileTarget(target) && WinCredNative.Read(target) == blob)
                {
                    WinCredNative.Write(target, CredentialUserName, updated, out _);
                }
                return (grant.AccessToken, updated, false);
            }
            finally
            {
                gate.Release();
            }
        }

        private static string ApplyGrant(string blob, TokenGrant grant)
        {
            try
            {
                if (JsonNode.Parse(blob) is JsonObject root && root["token"] is JsonObject tok)
                {
                    tok["access_token"] = grant.AccessToken;
                    tok["expiry"] = grant.ExpiryUtc.ToString("o", CultureInfo.InvariantCulture);
                    if (grant.NewRefreshToken != null) tok["refresh_token"] = grant.NewRefreshToken;
                    if (grant.Email != null) root["id_token_email"] = grant.Email;
                    return Fit(root);
                }
            }
            catch { }
            return blob;
        }

        private async Task<(TokenGrant? Grant, bool InvalidGrant)> RequestTokenAsync(string refreshToken)
        {
            try
            {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = _clientId!,
                    ["client_secret"] = _clientSecret!,
                    ["refresh_token"] = refreshToken,
                    ["grant_type"] = "refresh_token"
                });
                using var res = await _client.PostAsync("https://oauth2.googleapis.com/token", content);
                string json = await res.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!res.IsSuccessStatusCode)
                {
                    // invalid_grant = refresh token revoked/expired -> user must sign in again.
                    return (null, res.StatusCode == HttpStatusCode.BadRequest && GetString(root, "error") == "invalid_grant");
                }

                string? at = GetString(root, "access_token");
                if (string.IsNullOrEmpty(at)) return (null, false);

                int expiresIn = root.TryGetProperty("expires_in", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : 3600;
                return (new TokenGrant(
                    at,
                    DateTime.UtcNow.AddSeconds(expiresIn),
                    GetString(root, "refresh_token"),
                    ExtractEmailFromIdToken(GetString(root, "id_token"))), false);
            }
            catch (Exception ex) when (_proxied && ex is HttpRequestException or OperationCanceledException)
            {
                throw new ProxyFailure();
            }
            catch
            {
                return (null, false);
            }
        }

        #endregion

        #region Identity

        // An explicit switch or backup always asks Google. Cached identity alone says nothing
        // about whether this access token still works. Never persist a candidate before matching it.
        internal Task<SessionCheck> CheckSessionAsync(string target, string blob) =>
            CheckIdentityAsync(target, blob, useCache: false);

        public async Task<string?> VerifyEmailAsync(string target, string blob) =>
            (await CheckIdentityAsync(target, blob, useCache: true)).Email;

        internal async Task<SessionCheck> CheckIdentityAsync(string target, string blob, bool useCache)
        {
            string? rejected = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var (access, updated, invalid) = await GetAccessTokenAsync(target, blob, rejected, persist: false);
                blob = updated;
                if (access == null)
                    return new SessionCheck(invalid ? SnapshotStatus.NeedsLogin :
                        CanRefresh ? SnapshotStatus.Failed : SnapshotStatus.RefreshUnavailable, blob);

                if (useCache && CachedVerifiedEmail(blob) is { } granted)
                    return new SessionCheck(SnapshotStatus.Ok, blob, granted);

                var (email, unauthorized) = await FetchUserInfoEmailAsync(access);
                if (email != null)
                {
                    if (ParseBlob(blob).RefreshToken is { } refresh)
                        _verifiedEmailByRefreshToken[refresh] = email;
                    return new SessionCheck(SnapshotStatus.Ok, blob, email);
                }
                if (!unauthorized) return new SessionCheck(SnapshotStatus.Failed, blob);
                rejected = access;
            }
            return new SessionCheck(SnapshotStatus.NeedsLogin, blob);
        }

        private async Task<(string? Email, bool Unauthorized)> FetchUserInfoEmailAsync(string accessToken)
        {
            int unauthorized = 0;
            foreach (string url in new[]
            {
                "https://www.googleapis.com/oauth2/v2/userinfo",
                "https://openidconnect.googleapis.com/v1/userinfo"
            })
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {accessToken}");
                    using var res = await _client.SendAsync(req);
                    if (res.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        unauthorized++;
                        continue;
                    }
                    if (!res.IsSuccessStatusCode) continue;

                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    var email = GetString(doc.RootElement, "email");
                    if (!string.IsNullOrWhiteSpace(email)) return (email, false);
                }
                catch (Exception ex) when (_proxied && ex is HttpRequestException or OperationCanceledException)
                {
                    throw new ProxyFailure();
                }
                catch { }
            }
            return (null, unauthorized == 2);
        }

        #endregion

        #region Quota + plan

        public async Task<SnapshotResult> FetchSnapshotAsync(string target, string blob, string endpoint, string userAgent)
        {
            SnapshotResult Unavailable(bool needsLogin) => needsLogin ? SnapshotResult.NeedsLogin
                : CanRefresh ? SnapshotResult.Failed : SnapshotResult.RefreshUnavailable;

            var (at, updatedBlob, needsLogin) = await GetAccessTokenAsync(target, blob);
            if (at == null) return Unavailable(needsLogin);

            var (result, unauthorized) = await QueryAsync(at, endpoint, userAgent);
            if (unauthorized)
            {
                (at, _, needsLogin) = await GetAccessTokenAsync(target, updatedBlob, rejectedToken: at);
                if (at == null) return Unavailable(needsLogin);
                (result, _) = await QueryAsync(at, endpoint, userAgent);
            }
            return result;
        }

        private async Task<(SnapshotResult Result, bool Unauthorized)> QueryAsync(string accessToken, string endpoint, string userAgent)
        {
            var summaryTask = PostAsync(accessToken, userAgent, $"{endpoint}/v1internal:retrieveUserQuotaSummary", "{}", QuotaParser.ParseSummary);
            var modelsTask = PostAsync(accessToken, userAgent, $"{endpoint}/v1internal:retrieveUserQuota", "{}", QuotaParser.ParsePerModel);
            var planTask = PostAsync(accessToken, userAgent, $"{endpoint}/v1internal:loadCodeAssist", LoadCodeAssistBody,
                root => (Plan: QuotaParser.ParsePlan(root), Project: GetString(root, "cloudaicompanionProject")));
            await Task.WhenAll(summaryTask, modelsTask, planTask);

            var summary = summaryTask.Result;
            var models = modelsTask.Result;
            var plan = planTask.Result;

            if (summary.Status == HttpStatusCode.Unauthorized || models.Status == HttpStatusCode.Unauthorized)
            {
                return (SnapshotResult.Failed, true);
            }
            if (!summary.Ok && !models.Ok)
            {
                return (SnapshotResult.Failed, false);
            }

            var now = DateTime.Now;
            var groups = summary.Value;
            if (!QuotaParser.HasReportedWeekly(groups?.Gemini) && !string.IsNullOrWhiteSpace(plan.Value.Project))
            {
                string body = JsonSerializer.Serialize(new { project = plan.Value.Project });
                var projectSummary = await PostAsync(accessToken, userAgent, $"{endpoint}/v1internal:retrieveUserQuotaSummary",
                    body, QuotaParser.ParseSummary);
                if (projectSummary.Value is { } projectGroups)
                {
                    groups = new SummaryGroups(
                        QuotaParser.PreferSummary(projectGroups.Gemini, groups?.Gemini),
                        QuotaParser.PreferSummary(groups?.ThirdParty, projectGroups.ThirdParty));
                }
            }

            var floors = models.Value;

            var gemini = QuotaParser.Merge("Gemini", groups?.Gemini, floors?.Gemini, now);
            // Per-model Claude/GPT figures do not track the weekly bucket, so only use them
            // when the summary call worked but had no Claude/GPT group at all.
            var thirdParty = groups == null
                ? null
                : QuotaParser.Merge("Claude/GPT", groups.ThirdParty, groups.ThirdParty == null ? floors?.ThirdParty : null, now);

            return (new SnapshotResult(SnapshotStatus.Ok, new AccountSnapshot(gemini, thirdParty, plan.Value.Plan)), false);
        }

        private async Task<(bool Ok, T? Value, HttpStatusCode? Status)> PostAsync<T>(
            string accessToken, string userAgent, string url, string body, Func<JsonElement, T> parse)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {accessToken}");
                req.Headers.TryAddWithoutValidation("User-Agent", userAgent);

                using var res = await _client.SendAsync(req);
                if (!res.IsSuccessStatusCode) return (false, default, res.StatusCode);

                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                return (true, parse(doc.RootElement), res.StatusCode);
            }
            catch (Exception ex) when (_proxied && ex is HttpRequestException or OperationCanceledException)
            {
                throw new ProxyFailure();
            }
            catch
            {
                return (false, default, null);
            }
        }

        #endregion
    }
}
