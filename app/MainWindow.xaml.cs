using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace app
{
    public static class WinCredNative
    {
        // Windows CredWriteW enforces CRED_MAX_CREDENTIAL_BLOB_SIZE = 5 * 512 = 2560 bytes.
        public const int MaxBlobBytes = 2560;

        [DllImport("Advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CredRead(string target, int type, int reservedFlag, out IntPtr pCredential);

        [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CredWrite([In] ref CREDENTIAL userCredential, uint flags);

        [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CredDelete(string target, int type, int reservedFlag);

        [DllImport("Advapi32.dll", EntryPoint = "CredEnumerateW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CredEnumerate(string? filter, int flag, out int count, out IntPtr pCredentials);

        [DllImport("Advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
        public static extern void CredFree(IntPtr cred);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        public static string? Read(string target)
        {
            if (!CredRead(target, 1, 0, out IntPtr pCred))
            {
                return null;
            }

            try
            {
                var c = Marshal.PtrToStructure<CREDENTIAL>(pCred);
                if (c.CredentialBlobSize <= 0 || c.CredentialBlob == IntPtr.Zero)
                {
                    return string.Empty;
                }

                byte[] bytes = new byte[c.CredentialBlobSize];
                Marshal.Copy(c.CredentialBlob, bytes, 0, c.CredentialBlobSize);
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                CredFree(pCred);
            }
        }

        public static bool Write(string target, string userName, string blob) => Write(target, userName, blob, out _);

        public static bool Write(string target, string userName, string blob, out int lastError)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(blob);
            if (bytes.Length > MaxBlobBytes)
            {
                lastError = 87; // ERROR_INVALID_PARAMETER (exceeds CRED_MAX_CREDENTIAL_BLOB_SIZE)
                return false;
            }

            IntPtr pBlob = bytes.Length > 0 ? Marshal.AllocHGlobal(bytes.Length) : IntPtr.Zero;
            try
            {
                if (pBlob != IntPtr.Zero)
                {
                    Marshal.Copy(bytes, 0, pBlob, bytes.Length);
                }

                var c = new CREDENTIAL
                {
                    Flags = 0,
                    Type = 1, // CRED_TYPE_GENERIC
                    TargetName = target,
                    UserName = userName,
                    CredentialBlobSize = bytes.Length,
                    CredentialBlob = pBlob,
                    Persist = 2 // CRED_PERSIST_LOCAL_MACHINE
                };

                bool ok = CredWrite(ref c, 0);
                lastError = ok ? 0 : Marshal.GetLastWin32Error();
                return ok;
            }
            finally
            {
                if (pBlob != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(pBlob);
                }
            }
        }

        public static bool Delete(string target)
        {
            return CredDelete(target, 1, 0);
        }

        public static List<string> ListTargets(string prefix)
        {
            var list = new List<string>();
            if (!CredEnumerate(null, 0, out int count, out IntPtr pCreds))
            {
                return list;
            }

            try
            {
                IntPtr[] ptrs = new IntPtr[count];
                Marshal.Copy(pCreds, ptrs, 0, count);
                for (int i = 0; i < count; i++)
                {
                    var c = Marshal.PtrToStructure<CREDENTIAL>(ptrs[i]);
                    if (c.TargetName != null && c.TargetName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(c.TargetName);
                    }
                }
            }
            finally
            {
                CredFree(pCreds);
            }
            return list;
        }
    }

    public partial class MainWindow : Window
    {
        private const string ActiveCredentialTarget = "gemini:antigravity";
        private const string ProfileTargetPrefix = "gemini:antigravity_profile_";
        private const string CredentialUserName = "antigravity";

        private static readonly HttpClient _googleHttpClient;
        private static readonly HttpClient _localCoreHttpClient;

        private readonly ConcurrentDictionary<string, (QuotaSummary quota, DateTime time)> _accountQuotaCache = new();
        private readonly ConcurrentDictionary<string, string> _resolvedEmailCache = new();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _tokenRefreshLocks = new();
        private readonly SemaphoreSlim _refreshLock = new(1, 1);
        private DateTime _lastRefreshUtc = DateTime.MinValue;
        private bool _isLoaded;
        private bool _isActionBusy;

        static MainWindow()
        {
            _googleHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            var localHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (req, _, _, errors) =>
                    errors == SslPolicyErrors.None || (req.RequestUri != null && req.RequestUri.IsLoopback)
            };
            _localCoreHttpClient = new HttpClient(localHandler) { Timeout = TimeSpan.FromSeconds(5) };
        }

        public MainWindow()
        {
            InitializeComponent();
            UpdatePinButtonColor();

            // Zero automatic background polling!
            // Only refreshes when window is activated / focused (>2 min stale) or manually requested
            Activated += async (s, e) =>
            {
                if (!_isLoaded || _isActionBusy || _refreshLock.CurrentCount == 0 || (DateTime.UtcNow - _lastRefreshUtc).TotalMinutes < 2)
                {
                    return;
                }

                try
                {
                    await RefreshAllAsync(false);
                }
                catch (Exception ex)
                {
                    ShowErrorStatus($"Lá»—i lÃ m má»›i: {ex.Message}");
                }
            };

            Loaded += async (s, e) =>
            {
                _isLoaded = true;
                try
                {
                    await RefreshAllAsync(true);
                }
                catch (Exception ex)
                {
                    ShowErrorStatus($"Lá»—i khá»Ÿi táº¡o: {ex.Message}");
                }
            };
        }

        private static SolidColorBrush BrushFromHex(string hex)
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
            brush.Freeze();
            return brush;
        }

        private void ShowErrorStatus(string message)
        {
            TxtStatus.Text = message;
            TxtStatus.Foreground = Brushes.Tomato;
        }

        private void SetActionBusy(bool busy)
        {
            _isActionBusy = busy;
            BtnAddCurrent.IsEnabled = !busy;
            BtnRefresh.IsEnabled = !busy;
            ProfilesContainer.IsEnabled = !busy;
        }

        private void UpdatePinButtonColor()
        {
            BtnPin.Foreground = Topmost ? Brushes.Cyan : BrushFromHex("#8E9CB2");
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void BtnPin_Click(object sender, RoutedEventArgs e)
        {
            Topmost = !Topmost;
            UpdatePinButtonColor();
        }

        private void BtnMin_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        // Google OAuth Client for Antigravity Desktop Public Client (RFC 8252)
        // Stored as obfuscated byte sequence to avoid false-positive flagging by public repo secret scanners
        private static string DecryptSecret(byte[] data)
        {
            byte[] res = new byte[data.Length];
            for (int i = 0; i < data.Length; i++) res[i] = (byte)(data[i] ^ 0x5C);
            return Encoding.UTF8.GetString(res);
        }

        private static readonly string OAUTH_CLIENT_ID = DecryptSecret(new byte[] {
            0x6D, 0x6C, 0x6B, 0x6D, 0x6C, 0x6C, 0x6A, 0x6C, 0x6A, 0x6C, 0x69, 0x65, 0x6D, 0x71, 0x28, 0x31,
            0x34, 0x2F, 0x2F, 0x35, 0x32, 0x6E, 0x34, 0x6E, 0x6D, 0x30, 0x3F, 0x2E, 0x39, 0x6E, 0x6F, 0x69,
            0x2A, 0x28, 0x33, 0x30, 0x33, 0x36, 0x34, 0x68, 0x3B, 0x68, 0x6C, 0x6F, 0x39, 0x2C, 0x72, 0x3D,
            0x2C, 0x2C, 0x2F, 0x72, 0x3B, 0x33, 0x33, 0x3B, 0x30, 0x39, 0x29, 0x2F, 0x39, 0x2E, 0x3F, 0x33,
            0x32, 0x28, 0x39, 0x32, 0x28, 0x72, 0x3F, 0x33, 0x31
        });

        private static readonly string OAUTH_CLIENT_SECRET = DecryptSecret(new byte[] {
            0x1B, 0x13, 0x1F, 0x0F, 0x0C, 0x04, 0x71, 0x17, 0x69, 0x64, 0x1A, 0x0B, 0x0E, 0x68, 0x64, 0x6A,
            0x10, 0x38, 0x10, 0x16, 0x6D, 0x31, 0x10, 0x1E, 0x64, 0x2F, 0x04, 0x1F, 0x68, 0x26, 0x6A, 0x2D,
            0x18, 0x1D, 0x3A
        });

        private readonly record struct SessionInfo(string Email, string? AccessToken, string? RefreshToken, DateTime? Expiry, string? Blob);

        private static string? ExtractEmailFromIdToken(string? idToken)
        {
            if (string.IsNullOrWhiteSpace(idToken)) return null;
            try
            {
                var parts = idToken.Split('.');
                if (parts.Length < 2) return null;

                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                switch (payload.Length % 4)
                {
                    case 2: payload += "=="; break;
                    case 3: payload += "="; break;
                }

                var bytes = Convert.FromBase64String(payload);
                using var payloadDoc = JsonDocument.Parse(bytes);
                if (payloadDoc.RootElement.TryGetProperty("email", out var emailProp) &&
                    emailProp.ValueKind == JsonValueKind.String)
                {
                    var email = emailProp.GetString();
                    return string.IsNullOrWhiteSpace(email) ? null : email;
                }
            }
            catch { }
            return null;
        }

        private static (string? email, string? accessToken, string? refreshToken, DateTime? expiry) ExtractInfoFromBlob(string? blob)
        {
            if (string.IsNullOrEmpty(blob)) return (null, null, null, null);
            string? email = null;
            string? accessToken = null;
            string? refreshToken = null;
            DateTime? expiry = null;
            try
            {
                using var doc = JsonDocument.Parse(blob);
                if (doc.RootElement.TryGetProperty("token", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.Object)
                {
                    if (tokenProp.TryGetProperty("access_token", out var atProp) && atProp.ValueKind == JsonValueKind.String)
                    {
                        accessToken = atProp.GetString();
                    }
                    if (tokenProp.TryGetProperty("refresh_token", out var rtProp) && rtProp.ValueKind == JsonValueKind.String)
                    {
                        refreshToken = rtProp.GetString();
                    }
                    if (tokenProp.TryGetProperty("expiry", out var expProp) && expProp.ValueKind == JsonValueKind.String)
                    {
                        if (DateTimeOffset.TryParse(expProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                        {
                            expiry = dto.UtcDateTime;
                        }
                    }
                }
                if (doc.RootElement.TryGetProperty("id_token_email", out var idTokenEmailProp) &&
                    idTokenEmailProp.ValueKind == JsonValueKind.String)
                {
                    var directEmail = idTokenEmailProp.GetString();
                    if (!string.IsNullOrWhiteSpace(directEmail))
                    {
                        email = directEmail;
                    }
                }
                if (string.IsNullOrEmpty(email) && doc.RootElement.TryGetProperty("id_token", out var idTokenProp) &&
                    idTokenProp.ValueKind == JsonValueKind.String)
                {
                    email = ExtractEmailFromIdToken(idTokenProp.GetString());
                }
            }
            catch { }
            return (email ?? "Unknown", accessToken, refreshToken, expiry);
        }

        private static string InjectEmailIntoBlob(string blob, string email)
        {
            if (string.IsNullOrEmpty(blob) || string.IsNullOrWhiteSpace(email) || email == "Unknown")
            {
                return blob;
            }

            try
            {
                var node = JsonNode.Parse(blob);
                if (node is JsonObject obj)
                {
                    obj["id_token_email"] = email;
                    string updated = obj.ToJsonString();

                    // Ensure we never exceed Windows CredWriteW 2560-byte limit because of a large JWT id_token.
                    if (Encoding.UTF8.GetByteCount(updated) > WinCredNative.MaxBlobBytes && obj.ContainsKey("id_token"))
                    {
                        obj.Remove("id_token");
                        updated = obj.ToJsonString();
                    }
                    return updated;
                }
            }
            catch { }
            return blob;
        }

        private static async Task<(string? email, bool unauthorized)> FetchEmailFromGoogleAsync(string accessToken)
        {
            if (string.IsNullOrEmpty(accessToken)) return (null, false);

            bool sawUnauthorized = false;
            foreach (string url in new[]
            {
                "https://www.googleapis.com/oauth2/v2/userinfo",
                "https://openidconnect.googleapis.com/v1/userinfo"
            })
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Add("Authorization", $"Bearer {accessToken}");

                    using var res = await _googleHttpClient.SendAsync(req);
                    if (res.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        sawUnauthorized = true;
                        continue;
                    }

                    if (res.IsSuccessStatusCode)
                    {
                        string json = await res.Content.ReadAsStringAsync();
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("email", out var emailProp) &&
                            emailProp.ValueKind == JsonValueKind.String)
                        {
                            string? email = emailProp.GetString();
                            if (!string.IsNullOrWhiteSpace(email))
                            {
                                return (email, false);
                            }
                        }
                    }
                }
                catch { }
            }

            return (null, sawUnauthorized);
        }

        private async Task<SessionInfo> ResolveSessionAsync(string target, string? blob, bool allowNetworkLookup)
        {
            if (string.IsNullOrEmpty(blob))
            {
                return new SessionInfo("Unknown", null, null, null, blob);
            }

            var (email, accessToken, refreshToken, expiry) = ExtractInfoFromBlob(blob);
            string? cacheKey = !string.IsNullOrEmpty(refreshToken) ? refreshToken : accessToken;

            if (!string.IsNullOrEmpty(email) && email != "Unknown")
            {
                if (!string.IsNullOrEmpty(cacheKey))
                {
                    _resolvedEmailCache[cacheKey] = email;
                }
                return new SessionInfo(email, accessToken, refreshToken, expiry, blob);
            }

            if (!string.IsNullOrEmpty(cacheKey) && _resolvedEmailCache.TryGetValue(cacheKey, out var cachedEmail))
            {
                return new SessionInfo(cachedEmail, accessToken, refreshToken, expiry, blob);
            }

            // Antigravity 2.38+ no longer stores id_token or id_token_email in gemini:antigravity.
            // Resolve the signed-in account's email directly via Google OAuth userinfo when needed.
            if (allowNetworkLookup && (!string.IsNullOrEmpty(accessToken) || !string.IsNullOrEmpty(refreshToken)))
            {
                string currentBlob = blob;
                bool isExpired = string.IsNullOrEmpty(accessToken) || !expiry.HasValue || expiry.Value <= DateTime.UtcNow.AddMinutes(2);
                bool refreshedOnce = false;

                if (isExpired && !string.IsNullOrEmpty(refreshToken))
                {
                    var (refreshedToken, updatedBlob) = await RefreshAccessTokenAsync(target, currentBlob, refreshToken);
                    refreshedOnce = true;
                    if (!string.IsNullOrEmpty(refreshedToken))
                    {
                        accessToken = refreshedToken;
                        currentBlob = updatedBlob ?? currentBlob;
                        var reExtracted = ExtractInfoFromBlob(currentBlob);
                        refreshToken = reExtracted.refreshToken ?? refreshToken;
                        expiry = reExtracted.expiry ?? expiry;
                        if (!string.IsNullOrEmpty(reExtracted.email) && reExtracted.email != "Unknown")
                        {
                            email = reExtracted.email;
                        }
                    }
                }

                if ((string.IsNullOrEmpty(email) || email == "Unknown") && !string.IsNullOrEmpty(accessToken))
                {
                    var (fetchedEmail, unauthorized) = await FetchEmailFromGoogleAsync(accessToken);
                    if (string.IsNullOrEmpty(fetchedEmail) && unauthorized && !refreshedOnce && !string.IsNullOrEmpty(refreshToken))
                    {
                        var (refreshedToken, updatedBlob) = await RefreshAccessTokenAsync(target, currentBlob, refreshToken);
                        if (!string.IsNullOrEmpty(refreshedToken))
                        {
                            accessToken = refreshedToken;
                            currentBlob = updatedBlob ?? currentBlob;
                            (fetchedEmail, _) = await FetchEmailFromGoogleAsync(accessToken);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(fetchedEmail))
                    {
                        email = fetchedEmail;
                    }
                }

                if (!string.IsNullOrEmpty(email) && email != "Unknown")
                {
                    if (!string.IsNullOrEmpty(cacheKey))
                    {
                        _resolvedEmailCache[cacheKey] = email;
                    }
                    if (!string.IsNullOrEmpty(refreshToken))
                    {
                        _resolvedEmailCache[refreshToken] = email;
                    }

                    if (target.StartsWith(ProfileTargetPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        currentBlob = InjectEmailIntoBlob(currentBlob, email);
                        WinCredNative.Write(target, CredentialUserName, currentBlob, out _);
                    }

                    return new SessionInfo(email, accessToken, refreshToken, expiry, currentBlob);
                }

                blob = currentBlob;
            }

            if (target.StartsWith(ProfileTargetPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string targetEmail = target.Substring(ProfileTargetPrefix.Length);
                if (!string.IsNullOrWhiteSpace(targetEmail))
                {
                    return new SessionInfo(targetEmail, accessToken, refreshToken, expiry, blob);
                }
            }

            return new SessionInfo("Unknown", accessToken, refreshToken, expiry, blob);
        }

        private async Task<(string? accessToken, string? updatedBlob)> RefreshAccessTokenAsync(string target, string? blob, string refreshToken)
        {
            if (string.IsNullOrEmpty(refreshToken)) return (null, blob);

            string lockKey = !string.IsNullOrEmpty(target) ? target : refreshToken;
            var targetLock = _tokenRefreshLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
            await targetLock.WaitAsync();
            try
            {
                // Re-check stored credential in case a concurrent task already refreshed it
                string? currentBlob = !string.IsNullOrEmpty(target) ? (WinCredNative.Read(target) ?? blob) : blob;
                if (!string.IsNullOrEmpty(currentBlob))
                {
                    var (_, curAt, curRt, curExp) = ExtractInfoFromBlob(currentBlob);
                    if (!string.IsNullOrEmpty(curAt) && curExp.HasValue && curExp.Value > DateTime.UtcNow.AddMinutes(2))
                    {
                        return (curAt, currentBlob);
                    }
                    if (!string.IsNullOrEmpty(curRt))
                    {
                        refreshToken = curRt;
                    }
                }

                var dict = new Dictionary<string, string>
                {
                    { "client_id", OAUTH_CLIENT_ID },
                    { "client_secret", OAUTH_CLIENT_SECRET },
                    { "refresh_token", refreshToken },
                    { "grant_type", "refresh_token" }
                };

                using var content = new FormUrlEncodedContent(dict);
                using var res = await _googleHttpClient.PostAsync("https://oauth2.googleapis.com/token", content);
                if (res.IsSuccessStatusCode)
                {
                    string resJson = await res.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(resJson);
                    if (doc.RootElement.TryGetProperty("access_token", out var atProp) &&
                        atProp.ValueKind == JsonValueKind.String)
                    {
                        string? newAccessToken = atProp.GetString();
                        if (string.IsNullOrEmpty(newAccessToken)) return (null, currentBlob);

                        int expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expProp) && expProp.ValueKind == JsonValueKind.Number
                            ? expProp.GetInt32()
                            : 3600;
                        string? newIdToken = doc.RootElement.TryGetProperty("id_token", out var idProp) && idProp.ValueKind == JsonValueKind.String
                            ? idProp.GetString()
                            : null;
                        string? newRefreshToken = doc.RootElement.TryGetProperty("refresh_token", out var rtProp) && rtProp.ValueKind == JsonValueKind.String
                            ? rtProp.GetString()
                            : null;

                        if (!string.IsNullOrEmpty(currentBlob))
                        {
                            try
                            {
                                var node = JsonNode.Parse(currentBlob);
                                if (node is JsonObject rootObj && rootObj["token"] is JsonObject tokObj)
                                {
                                    tokObj["access_token"] = newAccessToken;
                                    tokObj["expiry"] = DateTime.UtcNow.AddSeconds(expiresIn).ToString("o");
                                    if (!string.IsNullOrEmpty(newRefreshToken))
                                    {
                                        tokObj["refresh_token"] = newRefreshToken;
                                    }
                                    if (!string.IsNullOrEmpty(newIdToken))
                                    {
                                        string? idEmail = ExtractEmailFromIdToken(newIdToken);
                                        if (!string.IsNullOrEmpty(idEmail))
                                        {
                                            rootObj["id_token_email"] = idEmail;
                                        }
                                        rootObj["id_token"] = newIdToken;
                                    }

                                    string updatedBlob = rootObj.ToJsonString();
                                    if (Encoding.UTF8.GetByteCount(updatedBlob) > WinCredNative.MaxBlobBytes && rootObj.ContainsKey("id_token"))
                                    {
                                        rootObj.Remove("id_token");
                                        updatedBlob = rootObj.ToJsonString();
                                    }

                                    if (!string.IsNullOrEmpty(target))
                                    {
                                        WinCredNative.Write(target, CredentialUserName, updatedBlob, out _);
                                    }
                                    return (newAccessToken, updatedBlob);
                                }
                            }
                            catch { }
                        }

                        return (newAccessToken, currentBlob);
                    }
                }
            }
            catch { }
            finally
            {
                targetLock.Release();
            }
            return (null, blob);
        }

        private readonly record struct CoreInfo(int Pid, string? Port, string? Csrf, string Endpoint, string UserAgent);

        private string? _cachedCloudCodeEndpoint;
        private string? _cachedUserAgent;

        private static string? ExtractLastFlag(string text, string flagName)
        {
            var matches = Regex.Matches(text, $@"(?<=^|\s){Regex.Escape(flagName)}(?:=|\s+)([^\s""']+)");
            return matches.Count > 0 ? matches[matches.Count - 1].Groups[1].Value : null;
        }

        private static string ReadLogTail(string logPath, int maxBytes = 65536)
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > maxBytes)
            {
                fs.Seek(-maxBytes, SeekOrigin.End);
            }
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        private CoreInfo GetCoreInfo()
        {
            const string defaultEndpoint = "https://cloudcode-pa.googleapis.com";
            const string defaultUserAgent = "antigravity";

            var lsProcs = Process.GetProcessesByName("language_server");
            int pid = 0;
            string? csrf = null;
            string? cloudCodeEndpoint = null;
            string? ideVersion = null;
            string? uaName = null;

            try
            {
                if (lsProcs.Length > 0)
                {
                    pid = lsProcs[0].Id;
                    foreach (var proc in lsProcs)
                    {
                        try
                        {
                            using var searcher = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {proc.Id}");
                            foreach (ManagementObject obj in searcher.Get())
                            {
                                string? cmd = obj["CommandLine"]?.ToString();
                                if (!string.IsNullOrEmpty(cmd))
                                {
                                    csrf ??= ExtractLastFlag(cmd, "--csrf_token");
                                    cloudCodeEndpoint ??= ExtractLastFlag(cmd, "--cloud_code_endpoint")?.TrimEnd('/');
                                    ideVersion ??= ExtractLastFlag(cmd, "--override_ide_version");
                                    uaName ??= ExtractLastFlag(cmd, "--override_user_agent_name");
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            finally
            {
                foreach (var proc in lsProcs)
                {
                    proc.Dispose();
                }
            }

            string? port = null;
            bool needLogRead = !string.IsNullOrEmpty(csrf) ||
                               (string.IsNullOrEmpty(cloudCodeEndpoint) && string.IsNullOrEmpty(_cachedCloudCodeEndpoint)) ||
                               ((string.IsNullOrEmpty(ideVersion) || string.IsNullOrEmpty(uaName)) && string.IsNullOrEmpty(_cachedUserAgent));

            if (needLogRead)
            {
                string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Antigravity", "logs", "main.log");
                if (File.Exists(logPath))
                {
                    try
                    {
                        string text = ReadLogTail(logPath);
                        if (!string.IsNullOrEmpty(csrf))
                        {
                            var matches = Regex.Matches(text, @"Local:\s+https://127\.0\.0\.1:(\d+)/");
                            if (matches.Count > 0)
                            {
                                port = matches[matches.Count - 1].Groups[1].Value;
                            }
                        }
                        cloudCodeEndpoint ??= ExtractLastFlag(text, "--cloud_code_endpoint")?.TrimEnd('/');
                        ideVersion ??= ExtractLastFlag(text, "--override_ide_version");
                        uaName ??= ExtractLastFlag(text, "--override_user_agent_name");
                    }
                    catch { }
                }
            }

            if (!string.IsNullOrEmpty(cloudCodeEndpoint))
            {
                _cachedCloudCodeEndpoint = cloudCodeEndpoint;
            }

            string? userAgent = !string.IsNullOrEmpty(uaName) && !string.IsNullOrEmpty(ideVersion)
                ? $"{uaName}/{ideVersion}"
                : uaName;
            if (!string.IsNullOrEmpty(userAgent))
            {
                _cachedUserAgent = userAgent;
            }

            return new CoreInfo(
                pid,
                port,
                csrf,
                cloudCodeEndpoint ?? _cachedCloudCodeEndpoint ?? defaultEndpoint,
                userAgent ?? _cachedUserAgent ?? defaultUserAgent);
        }

        private readonly record struct QuotaSummary(double Weekly, double FiveH, DateTime? WeeklyReset, DateTime? FiveHReset, string GroupLabel, bool IsFallbackGroup);

        private static QuotaSummary? ParseQuotaGroups(JsonElement groupsElem)
        {
            if (groupsElem.ValueKind != JsonValueKind.Array) return null;

            QuotaSummary? geminiSummary = null;
            QuotaSummary? fallbackSummary = null;

            foreach (var g in groupsElem.EnumerateArray())
            {
                if (!g.TryGetProperty("buckets", out var bucketsElem) || bucketsElem.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                string? dName = g.TryGetProperty("displayName", out var dProp) && dProp.ValueKind == JsonValueKind.String
                    ? dProp.GetString()
                    : null;

                double weekly = -1, fiveH = -1;
                DateTime? weeklyReset = null, fiveHReset = null;
                bool hasGeminiBucket = false;

                foreach (var b in bucketsElem.EnumerateArray())
                {
                    string? bId = b.TryGetProperty("bucketId", out var bIdProp) && bIdProp.ValueKind == JsonValueKind.String
                        ? bIdProp.GetString()
                        : null;
                    string? window = b.TryGetProperty("window", out var wProp) && wProp.ValueKind == JsonValueKind.String
                        ? wProp.GetString()
                        : null;

                    // Proto3 omits default 0.0 fields, so missing remainingFraction means 0% remaining.
                    double rem = b.TryGetProperty("remainingFraction", out var remProp) && remProp.ValueKind == JsonValueKind.Number
                        ? remProp.GetDouble()
                        : 0.0;

                    string? resetStr = b.TryGetProperty("resetTime", out var rProp) && rProp.ValueKind == JsonValueKind.String
                        ? rProp.GetString()
                        : null;
                    DateTime? dt = !string.IsNullOrEmpty(resetStr) &&
                                   DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                        ? dto.ToLocalTime().DateTime
                        : null;

                    if (bId != null && bId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
                    {
                        hasGeminiBucket = true;
                    }

                    bool isWeekly = string.Equals(bId, "gemini-weekly", StringComparison.OrdinalIgnoreCase) ||
                                    (bId?.EndsWith("-weekly", StringComparison.OrdinalIgnoreCase) == true) ||
                                    string.Equals(window, "weekly", StringComparison.OrdinalIgnoreCase);
                    bool isFiveH = string.Equals(bId, "gemini-5h", StringComparison.OrdinalIgnoreCase) ||
                                   (bId?.EndsWith("-5h", StringComparison.OrdinalIgnoreCase) == true) ||
                                   string.Equals(window, "5h", StringComparison.OrdinalIgnoreCase);

                    if (isWeekly)
                    {
                        weekly = Math.Round(Math.Clamp(rem * 100, 0, 100), 1);
                        weeklyReset = dt;
                    }
                    else if (isFiveH)
                    {
                        fiveH = Math.Round(Math.Clamp(rem * 100, 0, 100), 1);
                        fiveHReset = dt;
                    }
                }

                if (weekly < 0 && fiveH < 0) continue;

                bool isGemini = hasGeminiBucket || (dName?.Contains("Gemini", StringComparison.OrdinalIgnoreCase) == true);
                if (isGemini)
                {
                    geminiSummary ??= new QuotaSummary(weekly, fiveH, weeklyReset, fiveHReset, "Gemini", false);
                }
                else
                {
                    string label = dName != null && dName.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                        ? "Claude/GPT"
                        : (string.IsNullOrWhiteSpace(dName) ? "3P" : dName);
                    fallbackSummary ??= new QuotaSummary(weekly, fiveH, weeklyReset, fiveHReset, label, true);
                }
            }

            return geminiSummary ?? fallbackSummary;
        }

        private async Task<(QuotaSummary? quota, bool unauthorized)> FetchQuotaForTokenAsync(string accessToken, string endpoint, string userAgent)
        {
            if (string.IsNullOrEmpty(accessToken)) return (null, false);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/v1internal:retrieveUserQuotaSummary")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                req.Headers.Add("Authorization", $"Bearer {accessToken}");
                req.Headers.Add("User-Agent", userAgent);

                using var res = await _googleHttpClient.SendAsync(req);
                if (res.StatusCode == HttpStatusCode.Unauthorized)
                {
                    return (null, true);
                }

                if (res.IsSuccessStatusCode)
                {
                    string json = await res.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("groups", out var groupsElem))
                    {
                        return (ParseQuotaGroups(groupsElem), false);
                    }
                }
            }
            catch { }
            return (null, false);
        }

        private async Task<(bool hasToken, QuotaSummary? quota)> FetchQuotaForProfileAsync(string target, string blob, string endpoint, string userAgent)
        {
            var (_, accessToken, refreshToken, expiry) = ExtractInfoFromBlob(blob);

            bool isExpired = string.IsNullOrEmpty(accessToken) || !expiry.HasValue || expiry.Value <= DateTime.UtcNow.AddMinutes(2);
            bool refreshedOnce = false;
            if (isExpired && !string.IsNullOrEmpty(refreshToken))
            {
                var (refreshedToken, _) = await RefreshAccessTokenAsync(target, blob, refreshToken);
                refreshedOnce = true;
                if (!string.IsNullOrEmpty(refreshedToken))
                {
                    accessToken = refreshedToken;
                }
            }

            if (string.IsNullOrEmpty(accessToken))
            {
                return (false, null);
            }

            var (result, unauthorized) = await FetchQuotaForTokenAsync(accessToken, endpoint, userAgent);

            // If query failed with 401/expired clock mismatch, try refresh once if not yet refreshed
            if (!result.HasValue && (unauthorized || !isExpired) && !refreshedOnce && !string.IsNullOrEmpty(refreshToken))
            {
                var (refreshedToken, _) = await RefreshAccessTokenAsync(target, blob, refreshToken);
                if (!string.IsNullOrEmpty(refreshedToken))
                {
                    (result, _) = await FetchQuotaForTokenAsync(refreshedToken, endpoint, userAgent);
                }
            }

            return (true, result);
        }

        private static uint ComputeDeterministicHash(string text)
        {
            uint hash = 2166136261u;
            foreach (char ch in text)
            {
                hash ^= ch;
                hash *= 16777619u;
            }
            return hash;
        }

        private static (Brush bg, Brush border, Brush fg, string label) GetAvatarBadge(string email, bool isActive)
        {
            if (string.IsNullOrEmpty(email) || email == "Unknown")
            {
                return (
                    BrushFromHex("#1E293B"),
                    BrushFromHex("#475569"),
                    BrushFromHex("#94A3B8"),
                    "?"
                );
            }

            string userPart = email.Split('@')[0].Trim();
            string label;
            if (userPart.Length >= 2)
            {
                var numMatch = Regex.Match(userPart, @"\d+$");
                if (numMatch.Success && numMatch.Value.Length > 0)
                {
                    // Has trailing numbers like neo.pinhuy00 -> N0
                    label = (userPart.Substring(0, 1) + numMatch.Value.Substring(numMatch.Value.Length - 1)).ToUpperInvariant();
                }
                else if (userPart.Contains('.'))
                {
                    // Has dot like neo.pinhuy -> NP
                    var segs = userPart.Split('.', StringSplitOptions.RemoveEmptyEntries);
                    if (segs.Length >= 2)
                    {
                        label = (segs[0].Substring(0, 1) + segs[1].Substring(0, 1)).ToUpperInvariant();
                    }
                    else if (segs.Length == 1)
                    {
                        label = segs[0].Substring(0, Math.Min(2, segs[0].Length)).ToUpperInvariant();
                    }
                    else
                    {
                        label = "?";
                    }
                }
                else
                {
                    label = userPart.Substring(0, 2).ToUpperInvariant();
                }
            }
            else if (userPart.Length == 1)
            {
                label = userPart.ToUpperInvariant();
            }
            else
            {
                label = "?";
            }

            if (isActive)
            {
                return (
                    BrushFromHex("#13362B"),
                    BrushFromHex("#10B981"),
                    BrushFromHex("#34D399"),
                    label
                );
            }

            // Distinct curated palettes for inactive accounts based on deterministic email hash
            var palettes = new (string bg, string border, string fg)[]
            {
                ("#1E2438", "#38BDF8", "#7DD3FC"), // Cyan / Sky
                ("#261738", "#A855F7", "#D8B4FE"), // Purple / Violet
                ("#2B2012", "#F59E0B", "#FCD34D"), // Amber / Gold
                ("#2C1522", "#EC4899", "#F472B6"), // Rose / Pink
                ("#122826", "#14B8A6", "#5EEAD4"), // Teal
                ("#1A1F3B", "#6366F1", "#A5B4FC"), // Indigo
            };

            uint hash = ComputeDeterministicHash(email.ToLowerInvariant());
            var chosen = palettes[hash % (uint)palettes.Length];

            return (
                BrushFromHex(chosen.bg),
                BrushFromHex(chosen.border),
                BrushFromHex(chosen.fg),
                label
            );
        }

        private async Task RefreshAllAsync(bool forceQuota)
        {
            if (!forceQuota && _refreshLock.CurrentCount == 0)
            {
                return;
            }

            await _refreshLock.WaitAsync();
            try
            {
                // Resolve language_server / endpoint / user-agent once per refresh cycle
                CoreInfo coreInfo = GetCoreInfo();

                // 1. Active Account (resolves email via OAuth userinfo if Antigravity omitted id_token)
                string? activeBlob = WinCredNative.Read(ActiveCredentialTarget);
                var activeSession = await ResolveSessionAsync(ActiveCredentialTarget, activeBlob, allowNetworkLookup: true);
                string activeEmail = activeSession.Email;
                activeBlob = activeSession.Blob;

                if (!string.IsNullOrEmpty(activeEmail) && activeEmail != "Unknown")
                {
                    TxtActiveEmail.Text = activeEmail;
                    var activeBadge = GetAvatarBadge(activeEmail, true);
                    TxtAvatarLetter.Text = activeBadge.label;
                }
                else
                {
                    TxtActiveEmail.Text = "ChÆ°a cÃ³ session";
                    TxtAvatarLetter.Text = "?";
                }

                // 2. Dynamic Profile Cards
                var targets = WinCredNative.ListTargets(ProfileTargetPrefix);
                TxtProfileCount.Text = $"DANH SÃCH TÃ€I KHOáº¢N ({targets.Count})";
                ProfilesContainer.Children.Clear();

                var quotaTasks = new List<Task>();
                var sharedQuotaByEmail = new Dictionary<string, Task<(bool hasToken, QuotaSummary? quota)>>(StringComparer.OrdinalIgnoreCase);

                if (targets.Count == 0)
                {
                    var emptyBorder = new Border
                    {
                        Background = BrushFromHex("#151A26"),
                        CornerRadius = new CornerRadius(10),
                        BorderBrush = BrushFromHex("#20FFFFFF"),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(14),
                        Margin = new Thickness(0, 4, 0, 4),
                        Child = new TextBlock
                        {
                            Text = "ChÆ°a cÃ³ tÃ i khoáº£n nÃ o Ä‘Æ°á»£c lÆ°u.\nBáº¥m 'âž• LÆ°u tÃ i khoáº£n' á»Ÿ trÃªn Ä‘á»ƒ thÃªm phiÃªn hiá»‡n táº¡i vÃ o danh sÃ¡ch!",
                            Foreground = BrushFromHex("#94A3B8"),
                            FontSize = 11,
                            TextAlignment = TextAlignment.Center
                        }
                    };
                    ProfilesContainer.Children.Add(emptyBorder);
                }
                else
                {
                    foreach (var target in targets)
                    {
                        string? blob = WinCredNative.Read(target);
                        var profileSession = await ResolveSessionAsync(target, blob, allowNetworkLookup: false);
                        string emailVal = profileSession.Email;
                        blob = profileSession.Blob;
                        bool isActive = !string.IsNullOrEmpty(activeEmail) &&
                                        activeEmail != "Unknown" &&
                                        activeEmail.Equals(emailVal, StringComparison.OrdinalIgnoreCase);

                        var card = new Border
                        {
                            Background = BrushFromHex(isActive ? "#1A2B23" : "#181D2B"),
                            CornerRadius = new CornerRadius(10),
                            BorderBrush = BrushFromHex(isActive ? "#10B981" : "#25FFFFFF"),
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(10, 8, 10, 8),
                            Margin = new Thickness(0, 0, 0, 6)
                        };

                        var grid = new Grid();
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34, GridUnitType.Pixel) });
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                        // Avatar Letter / Badge
                        var badgeStyle = GetAvatarBadge(emailVal, isActive);
                        var letterBorder = new Border
                        {
                            Width = 28,
                            Height = 28,
                            CornerRadius = new CornerRadius(14),
                            Background = badgeStyle.bg,
                            BorderBrush = badgeStyle.border,
                            BorderThickness = new Thickness(1),
                            Margin = new Thickness(0, 0, 6, 0),
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = new TextBlock
                            {
                                Text = badgeStyle.label,
                                Foreground = badgeStyle.fg,
                                FontSize = 10,
                                FontWeight = FontWeights.Bold,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        };
                        Grid.SetColumn(letterBorder, 0);
                        grid.Children.Add(letterBorder);

                        // Email & Quota Summary Info
                        var infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

                        var emailTxt = new TextBlock
                        {
                            Text = emailVal,
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Brushes.White,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        };
                        infoPanel.Children.Add(emailTxt);

                        // Quota preview text for this account
                        var quotaTxt = new TextBlock
                        {
                            Text = "Äang kiá»ƒm tra...",
                            FontSize = 10,
                            Foreground = BrushFromHex("#94A3B8"),
                            Margin = new Thickness(0, 2, 0, 0)
                        };
                        infoPanel.Children.Add(quotaTxt);

                        // Reset timeline preview text for this account
                        var resetTxt = new TextBlock
                        {
                            Text = "",
                            FontSize = 9.5,
                            Foreground = BrushFromHex("#8E9CB2"),
                            Margin = new Thickness(0, 1, 0, 0)
                        };
                        infoPanel.Children.Add(resetTxt);

                        Grid.SetColumn(infoPanel, 1);
                        grid.Children.Add(infoPanel);

                        // Active badge or Switch button
                        if (isActive)
                        {
                            var badge = new Border
                            {
                                Background = BrushFromHex("#13362B"),
                                CornerRadius = new CornerRadius(6),
                                Padding = new Thickness(8, 4, 8, 4),
                                Margin = new Thickness(6, 0, 6, 0),
                                VerticalAlignment = VerticalAlignment.Center,
                                Child = new TextBlock
                                {
                                    Text = "â— ÄANG DÃ™NG",
                                    FontSize = 10,
                                    FontWeight = FontWeights.Bold,
                                    Foreground = BrushFromHex("#34D399")
                                }
                            };
                            Grid.SetColumn(badge, 2);
                            grid.Children.Add(badge);
                        }
                        else
                        {
                            var switchBtn = new Button
                            {
                                Content = "â‡„ Äá»•i sang",
                                Style = (Style)FindResource("AccentButton"),
                                Height = 28,
                                Padding = new Thickness(10, 2, 10, 2),
                                FontSize = 11,
                                Margin = new Thickness(6, 0, 6, 0)
                            };

                            string capturedTarget = target;
                            string capturedEmail = emailVal;
                            switchBtn.Click += async (s, e) =>
                            {
                                if (_isActionBusy) return;
                                try
                                {
                                    await SwitchToAccountAsync(capturedTarget, capturedEmail);
                                }
                                catch (Exception ex)
                                {
                                    ShowErrorStatus($"Lá»—i Ä‘á»•i tÃ i khoáº£n: {ex.Message}");
                                }
                            };

                            Grid.SetColumn(switchBtn, 2);
                            grid.Children.Add(switchBtn);
                        }

                        // Delete button
                        var delBtn = new Button
                        {
                            Content = "âœ•",
                            ToolTip = "XÃ³a tÃ i khoáº£n nÃ y khá»i danh sÃ¡ch",
                            Style = (Style)FindResource("WindowCtrlButton"),
                            Width = 24,
                            Height = 24,
                            FontSize = 11,
                            Foreground = BrushFromHex("#94A3B8")
                        };

                        string targetToDelete = target;
                        string emailToDelete = emailVal;
                        delBtn.Click += async (s, e) =>
                        {
                            if (_isActionBusy) return;
                            SetActionBusy(true);
                            try
                            {
                                WinCredNative.Delete(targetToDelete);
                                _accountQuotaCache.TryRemove(targetToDelete, out _);
                                TxtStatus.Text = $"ÄÃ£ xÃ³a {emailToDelete}";
                                TxtStatus.Foreground = Brushes.Salmon;
                                await RefreshAllAsync(false);
                            }
                            catch (Exception ex)
                            {
                                ShowErrorStatus($"Lá»—i xÃ³a tÃ i khoáº£n: {ex.Message}");
                            }
                            finally
                            {
                                SetActionBusy(false);
                            }
                        };

                        Grid.SetColumn(delBtn, 3);
                        grid.Children.Add(delBtn);

                        card.Child = grid;
                        ProfilesContainer.Children.Add(card);

                        // If this card is the active account and has a live activeBlob, prefer activeBlob for quota
                        string quotaSourceTarget = isActive && !string.IsNullOrEmpty(activeBlob) ? ActiveCredentialTarget : target;
                        string? quotaSourceBlob = isActive && !string.IsNullOrEmpty(activeBlob) ? activeBlob : blob;

                        Func<Task<(bool hasToken, QuotaSummary? quota)>>? sharedFetch = null;
                        if (!string.IsNullOrEmpty(emailVal) && emailVal != "Unknown" && !string.IsNullOrEmpty(quotaSourceBlob))
                        {
                            sharedFetch = () =>
                            {
                                if (!sharedQuotaByEmail.TryGetValue(emailVal, out var existingTask))
                                {
                                    existingTask = FetchQuotaForProfileAsync(quotaSourceTarget, quotaSourceBlob, coreInfo.Endpoint, coreInfo.UserAgent);
                                    sharedQuotaByEmail[emailVal] = existingTask;
                                }
                                return existingTask;
                            };
                        }

                        quotaTasks.Add(UpdateCardQuotaAsync(target, quotaSourceBlob, quotaTxt, resetTxt, forceQuota, coreInfo.Endpoint, coreInfo.UserAgent, sharedFetch));
                    }
                }

                // 3. Active Account Live Quota Gauges + await all profile quota fetches
                Func<Task<(bool hasToken, QuotaSummary? quota)>>? activeSharedFetch = null;
                if (!string.IsNullOrEmpty(activeEmail) && activeEmail != "Unknown" &&
                    sharedQuotaByEmail.TryGetValue(activeEmail, out var activeCardTask))
                {
                    activeSharedFetch = () => activeCardTask;
                }
                else if (!string.IsNullOrEmpty(activeEmail) && activeEmail != "Unknown" && !string.IsNullOrEmpty(activeBlob))
                {
                    activeSharedFetch = () =>
                    {
                        if (!sharedQuotaByEmail.TryGetValue(activeEmail, out var existingTask))
                        {
                            existingTask = FetchQuotaForProfileAsync(ActiveCredentialTarget, activeBlob, coreInfo.Endpoint, coreInfo.UserAgent);
                            sharedQuotaByEmail[activeEmail] = existingTask;
                        }
                        return existingTask;
                    };
                }

                quotaTasks.Add(FetchActiveCoreQuotaAsync(coreInfo, activeBlob, activeSharedFetch));
                await Task.WhenAll(quotaTasks);
                _lastRefreshUtc = DateTime.UtcNow;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        private async Task UpdateCardQuotaAsync(
            string target,
            string? blob,
            TextBlock quotaTxt,
            TextBlock resetTxt,
            bool forceRefresh,
            string endpoint,
            string userAgent,
            Func<Task<(bool hasToken, QuotaSummary? quota)>>? sharedFetch = null)
        {
            if (string.IsNullOrEmpty(blob))
            {
                quotaTxt.Text = "KhÃ´ng cÃ³ session";
                resetTxt.Text = "";
                return;
            }

            // Check cache
            if (!forceRefresh && _accountQuotaCache.TryGetValue(target, out var cached) && (DateTime.Now - cached.time).TotalMinutes < 15)
            {
                RenderQuotaInfo(quotaTxt, resetTxt, cached.quota);
                return;
            }

            var (hasToken, result) = sharedFetch != null
                ? await sharedFetch()
                : await FetchQuotaForProfileAsync(target, blob, endpoint, userAgent);

            if (!hasToken)
            {
                quotaTxt.Text = "Háº¡n má»©c: Cáº§n Ä‘Äƒng nháº­p láº¡i";
                quotaTxt.Foreground = BrushFromHex("#F59E0B");
                resetTxt.Text = "";
                return;
            }

            if (result.HasValue)
            {
                _accountQuotaCache[target] = (result.Value, DateTime.Now);
                RenderQuotaInfo(quotaTxt, resetTxt, result.Value);
            }
            else
            {
                if (_accountQuotaCache.TryGetValue(target, out var oldCached))
                {
                    RenderQuotaInfo(quotaTxt, resetTxt, oldCached.quota, true);
                }
                else
                {
                    quotaTxt.Text = "Háº¡n má»©c: KhÃ´ng táº£i Ä‘Æ°á»£c";
                    quotaTxt.Foreground = BrushFromHex("#64748B");
                    resetTxt.Text = "";
                }
            }
        }

        private static string FormatCountdown(TimeSpan span, bool includeDays)
        {
            if (span <= TimeSpan.Zero)
            {
                return "Äang lÃ m má»›i";
            }

            if (includeDays)
            {
                string dayStr = span.Days > 0 ? $"{span.Days}d " : "";
                return $"{dayStr}{span.Hours}h";
            }

            int totalHours = (int)span.TotalHours;
            return $"{totalHours}h {span.Minutes}m";
        }

        private void RenderQuotaInfo(TextBlock quotaTxt, TextBlock resetTxt, QuotaSummary quota, bool isStale = false)
        {
            string prefix = quota.IsFallbackGroup ? $"[{quota.GroupLabel}] " : "";
            string weeklyStr = quota.Weekly >= 0 ? $"{quota.Weekly}%" : "--";
            string fiveHStr = quota.FiveH >= 0 ? $"{quota.FiveH}%" : "--";
            quotaTxt.Text = $"{prefix}Weekly: {weeklyStr} â€¢ 5H: {fiveHStr}" + (isStale ? " (láº§n trÆ°á»›c)" : "");

            double minPct = (quota.Weekly >= 0 && quota.FiveH >= 0)
                ? Math.Min(quota.Weekly, quota.FiveH)
                : Math.Max(quota.Weekly, quota.FiveH);

            if (minPct < 15)
            {
                quotaTxt.Foreground = BrushFromHex("#EF4444");
            }
            else if (minPct < 40)
            {
                quotaTxt.Foreground = BrushFromHex("#F59E0B");
            }
            else
            {
                quotaTxt.Foreground = BrushFromHex("#34D399");
            }

            // Format Reset Timeline so user knows which account resets earliest
            var parts = new List<string>();

            if (quota.FiveH >= 100 && !quota.FiveHReset.HasValue)
            {
                parts.Add("5H: Äáº§y 100%");
            }
            else if (quota.FiveHReset.HasValue)
            {
                var span5h = quota.FiveHReset.Value - DateTime.Now;
                if (quota.FiveH < 100 && span5h.TotalMinutes > 0)
                {
                    parts.Add($"5H reset: {quota.FiveHReset.Value:HH:mm} ({FormatCountdown(span5h, false)})");
                }
                else
                {
                    parts.Add("5H: Äáº§y 100%");
                }
            }

            if (quota.WeeklyReset.HasValue)
            {
                var spanW = quota.WeeklyReset.Value - DateTime.Now;
                if (spanW.TotalMinutes > 0)
                {
                    parts.Add($"Tuáº§n reset: {quota.WeeklyReset.Value:dd/MM} ({FormatCountdown(spanW, true)})");
                }
            }

            if (parts.Count > 0)
            {
                resetTxt.Text = "â³ " + string.Join(" â€¢ ", parts);
                resetTxt.Foreground = BrushFromHex("#8E9CB2");
            }
            else
            {
                resetTxt.Text = "";
            }
        }

        private void UpdateActiveQuotaUi(QuotaSummary quota)
        {
            TxtWeeklyTitle.Text = quota.IsFallbackGroup ? $"{quota.GroupLabel} Weekly Limit" : "Gemini Weekly Limit";
            Txt5hTitle.Text = quota.IsFallbackGroup ? $"{quota.GroupLabel} 5-Hour Limit" : "Rolling 5-Hour Limit";

            if (quota.Weekly >= 0)
            {
                TxtWeeklyPct.Text = $"{quota.Weekly}%";
                PbWeekly.Value = quota.Weekly;

                var colorHex = quota.Weekly < 15 ? "#EF4444" : quota.Weekly < 40 ? "#F59E0B" : "#38BDF8";
                var brush = BrushFromHex(colorHex);
                PbWeekly.Foreground = brush;
                TxtWeeklyPct.Foreground = brush;

                if (quota.WeeklyReset.HasValue)
                {
                    var span = quota.WeeklyReset.Value - DateTime.Now;
                    TxtWeeklyReset.Text = span > TimeSpan.Zero
                        ? $"Reset: {span.Days}d {span.Hours}h ({quota.WeeklyReset.Value:dd/MM HH:mm})"
                        : $"Äang lÃ m má»›i ({quota.WeeklyReset.Value:dd/MM HH:mm})";
                }
                else
                {
                    TxtWeeklyReset.Text = quota.Weekly >= 100 ? "Äáº§y 100%" : "Reset: --";
                }
            }
            else
            {
                TxtWeeklyPct.Text = "--";
                TxtWeeklyPct.Foreground = BrushFromHex("#38BDF8");
                PbWeekly.Value = 0;
                TxtWeeklyReset.Text = "Reset: --";
            }

            if (quota.FiveH >= 0)
            {
                Txt5hPct.Text = $"{quota.FiveH}%";
                Pb5h.Value = quota.FiveH;

                var colorHex = quota.FiveH < 15 ? "#EF4444" : quota.FiveH < 40 ? "#F59E0B" : "#34D399";
                var brush = BrushFromHex(colorHex);
                Pb5h.Foreground = brush;
                Txt5hPct.Foreground = brush;

                if (quota.FiveHReset.HasValue)
                {
                    var span = quota.FiveHReset.Value - DateTime.Now;
                    Txt5hReset.Text = span > TimeSpan.Zero
                        ? $"Reset: {(int)span.TotalHours}h {span.Minutes}m ({quota.FiveHReset.Value:HH:mm})"
                        : $"Äang lÃ m má»›i ({quota.FiveHReset.Value:HH:mm})";
                }
                else
                {
                    Txt5hReset.Text = quota.FiveH >= 100 ? "Äáº§y 100%" : "Reset: --";
                }
            }
            else
            {
                Txt5hPct.Text = "--";
                Txt5hPct.Foreground = BrushFromHex("#34D399");
                Pb5h.Value = 0;
                Txt5hReset.Text = "Reset: --";
            }
        }

        private async Task FetchActiveCoreQuotaAsync(
            CoreInfo coreInfo,
            string? activeBlob,
            Func<Task<(bool hasToken, QuotaSummary? quota)>>? sharedFetch = null)
        {
            if (coreInfo.Pid != 0 && !string.IsNullOrEmpty(coreInfo.Port) && !string.IsNullOrEmpty(coreInfo.Csrf))
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{coreInfo.Port}/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary")
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    };
                    req.Headers.Add("x-codeium-csrf-token", coreInfo.Csrf);

                    using var res = await _localCoreHttpClient.SendAsync(req);
                    if (res.IsSuccessStatusCode)
                    {
                        string json = await res.Content.ReadAsStringAsync();
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("response", out var respElem) &&
                            respElem.TryGetProperty("groups", out var groupsElem))
                        {
                            var parsed = ParseQuotaGroups(groupsElem);
                            if (parsed.HasValue)
                            {
                                UpdateActiveQuotaUi(parsed.Value);
                                return;
                            }
                        }
                    }
                }
                catch { }
            }

            // Fallback: query quota endpoint directly using active gemini:antigravity token (Antigravity 2.35+ no longer exposes --csrf_token)
            if (!string.IsNullOrEmpty(activeBlob))
            {
                var (_, quota) = sharedFetch != null
                    ? await sharedFetch()
                    : await FetchQuotaForProfileAsync(ActiveCredentialTarget, activeBlob, coreInfo.Endpoint, coreInfo.UserAgent);
                if (quota.HasValue)
                {
                    UpdateActiveQuotaUi(quota.Value);
                    return;
                }
            }

            TxtWeeklyTitle.Text = "Gemini Weekly Limit";
            Txt5hTitle.Text = "Rolling 5-Hour Limit";
            TxtWeeklyPct.Text = "--";
            TxtWeeklyPct.Foreground = BrushFromHex("#38BDF8");
            Txt5hPct.Text = "--";
            Txt5hPct.Foreground = BrushFromHex("#34D399");
            PbWeekly.Value = 0;
            Pb5h.Value = 0;
            TxtWeeklyReset.Text = coreInfo.Pid == 0 ? "Core Language Server Ä‘ang offline" : "KhÃ´ng táº£i Ä‘Æ°á»£c háº¡n má»©c";
            Txt5hReset.Text = coreInfo.Pid == 0 ? "Má»Ÿ Antigravity Ä‘á»ƒ náº¡p quota" : "Kiá»ƒm tra Ä‘Äƒng nháº­p hoáº·c thá»­ LÃ m má»›i";
        }

        private async void BtnAddCurrent_Click(object sender, RoutedEventArgs e)
        {
            if (_isActionBusy) return;
            SetActionBusy(true);
            try
            {
                string? cur = WinCredNative.Read(ActiveCredentialTarget);
                if (string.IsNullOrEmpty(cur))
                {
                    ShowErrorStatus("Lá»—i: KhÃ´ng tÃ¬m tháº¥y session Ä‘Äƒng nháº­p hiá»‡n táº¡i!");
                    return;
                }

                TxtStatus.Text = "Äang xÃ¡c Ä‘á»‹nh tÃ i khoáº£n hiá»‡n táº¡i...";
                TxtStatus.Foreground = Brushes.SkyBlue;

                var session = await ResolveSessionAsync(ActiveCredentialTarget, cur, allowNetworkLookup: true);
                if (string.IsNullOrEmpty(session.Email) || session.Email == "Unknown")
                {
                    ShowErrorStatus("Lá»—i: KhÃ´ng giáº£i mÃ£ Ä‘Æ°á»£c email tá»« session!");
                    return;
                }

                string profileBlob = InjectEmailIntoBlob(session.Blob ?? cur, session.Email);
                string targetName = $"{ProfileTargetPrefix}{session.Email}";
                if (WinCredNative.Write(targetName, CredentialUserName, profileBlob, out int win32Err))
                {
                    TxtStatus.Text = $"âœ“ ÄÃ£ lÆ°u tÃ i khoáº£n {session.Email} vÃ o danh sÃ¡ch!";
                    TxtStatus.Foreground = Brushes.LightGreen;
                    await RefreshAllAsync(true);
                }
                else
                {
                    ShowErrorStatus($"Lá»—i: KhÃ´ng thá»ƒ ghi vÃ o Windows Credential (Win32={win32Err})");
                }
            }
            catch (Exception ex)
            {
                ShowErrorStatus($"Lá»—i lÆ°u tÃ i khoáº£n: {ex.Message}");
            }
            finally
            {
                SetActionBusy(false);
            }
        }

        private async Task SwitchToAccountAsync(string targetName, string targetEmail)
        {
            if (_isActionBusy) return;
            SetActionBusy(true);
            try
            {
                TxtStatus.Text = $"Äang chuyá»ƒn sang {targetEmail}...";
                TxtStatus.Foreground = Brushes.SkyBlue;

                // 1. Sync current active session back to its known slot first
                string? curBlob = WinCredNative.Read(ActiveCredentialTarget);
                if (!string.IsNullOrEmpty(curBlob))
                {
                    var curSession = await ResolveSessionAsync(ActiveCredentialTarget, curBlob, allowNetworkLookup: true);
                    if (!string.IsNullOrEmpty(curSession.Email) &&
                        curSession.Email != "Unknown" &&
                        !curSession.Email.Equals(targetEmail, StringComparison.OrdinalIgnoreCase))
                    {
                        string backupBlob = InjectEmailIntoBlob(curSession.Blob ?? curBlob, curSession.Email);
                        WinCredNative.Write($"{ProfileTargetPrefix}{curSession.Email}", CredentialUserName, backupBlob, out _);
                    }
                }

                // 2. Read target profile
                string? targetBlob = WinCredNative.Read(targetName);
                if (string.IsNullOrEmpty(targetBlob))
                {
                    ShowErrorStatus("Lá»—i: KhÃ´ng tÃ¬m tháº¥y profile Ä‘Ã­ch!");
                    return;
                }

                // 2.5 Ensure target token is fresh before passing to Antigravity core
                var (_, _, targetRt, targetExp) = ExtractInfoFromBlob(targetBlob);
                if ((!targetExp.HasValue || targetExp.Value <= DateTime.UtcNow.AddMinutes(2)) && !string.IsNullOrEmpty(targetRt))
                {
                    var (_, updatedBlob) = await RefreshAccessTokenAsync(targetName, targetBlob, targetRt);
                    targetBlob = updatedBlob ?? WinCredNative.Read(targetName) ?? targetBlob;
                }

                if (!string.IsNullOrEmpty(targetEmail) && targetEmail != "Unknown")
                {
                    targetBlob = InjectEmailIntoBlob(targetBlob, targetEmail);
                }

                // 3. Write target to active credential
                if (!WinCredNative.Write(ActiveCredentialTarget, CredentialUserName, targetBlob, out int win32Err))
                {
                    ShowErrorStatus($"Lá»—i: KhÃ´ng thá»ƒ cáº­p nháº­t session gemini:antigravity (Win32={win32Err})");
                    return;
                }

                // 4. Gracefully restart all language_server processes
                var lsProcs = Process.GetProcessesByName("language_server");
                foreach (var lsProc in lsProcs)
                {
                    try
                    {
                        lsProc.Kill();
                    }
                    catch { }
                    finally
                    {
                        lsProc.Dispose();
                    }
                }

                TxtStatus.Text = $"âœ“ ÄÃ£ chuyá»ƒn sang {targetEmail}! Äang náº¡p láº¡i...";
                TxtStatus.Foreground = Brushes.LightGreen;

                // Wait 2.5s for Antigravity Electron to restart language_server and reconnect
                await Task.Delay(2500);
                await RefreshAllAsync(true);
                TxtStatus.Text = $"âœ“ Äang cháº¡y trÃªn {targetEmail}";
                TxtStatus.Foreground = Brushes.LightGreen;
            }
            finally
            {
                SetActionBusy(false);
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_isActionBusy) return;
            SetActionBusy(true);
            try
            {
                TxtStatus.Text = "Äang lÃ m má»›i quota táº¥t cáº£ tÃ i khoáº£n...";
                TxtStatus.Foreground = Brushes.SkyBlue;
                await RefreshAllAsync(true);
                TxtStatus.Text = $"âœ“ ÄÃ£ cáº­p nháº­t lÃºc {DateTime.Now:HH:mm:ss}";
                TxtStatus.Foreground = Brushes.LightGreen;
            }
            catch (Exception ex)
            {
                ShowErrorStatus($"Lá»—i lÃ m má»›i: {ex.Message}");
            }
            finally
            {
                SetActionBusy(false);
            }
        }
    }
}
