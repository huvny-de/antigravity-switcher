using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace app
{
    public partial class MainWindow : Window
    {
        private const string ProfilePrefix = GoogleAccountService.ProfileTargetPrefix;
        private const string CredUser = GoogleAccountService.CredentialUserName;
        private const string UnverifiedActiveKey = "\u0001live-session";
        private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromMinutes(15);

        private static readonly Brush GoodBrush = BrushFromHex("#34D399");
        private static readonly Brush WarnBrush = BrushFromHex("#F59E0B");
        private static readonly Brush BadBrush = BrushFromHex("#EF4444");
        private static readonly Brush MutedBrush = BrushFromHex("#919FB8");
        private static readonly Brush LabelBrush = BrushFromHex("#94A3B8");
        private static readonly Brush SubtleBrush = BrushFromHex("#8E9CB2");

        private readonly AccountNetwork _network = new();
        private readonly SessionRecovery _sessions = SessionRecovery.Windows;
        private readonly ModelListCache _modelLists = new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntigravitySwitcher", "Models"));
        private readonly ConcurrentDictionary<string, (AccountSnapshot Snapshot, DateTime FetchedAt, string Proxy)> _snapshotCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _refreshLock = new(1, 1);
        private DateTime _lastRefreshUtc = DateTime.MinValue;
        private bool _isLoaded;
        private bool _isActionBusy;

        private string? _cachedEndpoint;
        private string? _cachedUserAgent;

        // What is currently shown (used by switch/export).
        private List<ProfileEntry> _profiles = new();
        private ActiveSession? _active;

        /// <summary>A saved slot. Verified = Google confirmed the email for this session in this app run.</summary>
        internal sealed record ProfileEntry(string Target, string Blob, string Email, bool Verified, string? RefreshToken);

        /// <summary>The live Antigravity session. Trusted = email confirmed by Google or by an identical saved session.</summary>
        private sealed record ActiveSession(string Target, string Blob, string? Email, bool Trusted, string? RefreshToken);

        private ProfileCatalog _catalog = new();
        private readonly Dictionary<string, ProfileCard> _cards = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<(string Target, string Proxy)> _pendingProxyTests = [];
        private readonly CancellationTokenSource _closing = new();
        private readonly Dictionary<string, SnapshotResult> _currentQuotas = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ProfileEntry> _visibleProfiles = [];
        private readonly List<(CheckBox Selector, IReadOnlyList<string> Targets)> _groupSelectors = new();

        public MainWindow()
        {
            InitializeComponent();
            Closed += (_, _) =>
            {
                _closing.Cancel();
                _network.Dispose();
                _closing.Dispose();
            };
            const double screenFraction = 0.92;
            var workArea = SystemParameters.WorkArea;
            MinWidth = Math.Min(MinWidth, workArea.Width);
            MinHeight = Math.Min(MinHeight, workArea.Height);
            Width = Math.Max(MinWidth, Math.Round(workArea.Width * screenFraction));
            Height = Math.Max(MinHeight, Math.Round(workArea.Height * screenFraction));
            CompactMode.IsChecked = Width >= 1200;
            UpdatePinButtonColor();
            Filters.Changed += (_, _) =>
            {
                ShowGroups();
                ProfileScroll.ScrollToTop();
            };
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control || _isActionBusy) return;
                Filters.Search.Focus();
                Filters.Search.SelectAll();
                e.Handled = true;
            };

            // Refocusing after signing in should immediately show the new account, even inside the cooldown.
            Activated += async (s, e) =>
            {
                if (!_isLoaded || _isActionBusy || _refreshLock.CurrentCount == 0)
                {
                    return;
                }

                try
                {
                    if ((DateTime.UtcNow - _lastRefreshUtc).TotalMinutes < 2)
                    {
                        var live = LiveCredential.Read();
                        if (live.Blob == _active?.Blob && (_active == null || live.Target == _active.Target)) return;
                    }
                    await RefreshAllAsync(false);
                }
                catch (Exception ex)
                {
                    ShowErrorStatus($"Lỗi làm mới: {ex.Message}");
                }
            };

            Loaded += async (s, e) =>
            {
                _isLoaded = true;
                try
                {
                    TxtStatus.Text = "Đang xác minh tài khoản & tải hạn mức...";
                    TxtStatus.Foreground = Brushes.SkyBlue;
                    var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "AntigravitySwitcher");
                    Filters.RememberVisibility(directory, ShowErrorStatus);
                    try
                    {
                        _catalog = new ProfileCatalog(Path.Combine(directory, "profiles.json"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    {
                        ShowErrorStatus("Không đọc được cấu hình proxy trong profiles.json. Đã dừng kết nối.");
                        BtnAddCurrent.IsEnabled = BtnAddGmail.IsEnabled = BtnRefresh.IsEnabled = false;
                        return;
                    }
                    await RefreshAllAsync(true);
                    if (TxtStatus.Foreground == Brushes.SkyBlue)
                    {
                        ShowOkStatus($"✓ Đã cập nhật lúc {DateTime.Now:HH:mm:ss}");
                    }
                }
                catch (Exception ex)
                {
                    ShowErrorStatus($"Lỗi khởi tạo: {ex.Message}");
                }
            };
        }

        #region Window chrome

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

        private void ShowOkStatus(string message)
        {
            TxtStatus.Text = message;
            TxtStatus.Foreground = Brushes.LightGreen;
        }

        private void SetActionBusy(bool busy)
        {
            _isActionBusy = busy;
            BtnAddGmail.IsEnabled = BtnAddCurrent.IsEnabled = !busy;
            BtnRefresh.IsEnabled = !busy;
            ProfileToolbar.IsEnabled = !busy;
            BtnExportSelected.IsEnabled = !busy && SelectedProfiles().Any();
            ProfilesContainer.IsEnabled = !busy;
        }

        private void UpdatePinButtonColor()
        {
            BtnPin.Foreground = Topmost ? BrushFromHex("#B6A6FF") : BrushFromHex("#8E9CB2");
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

        private void CompactMode_Click(object sender, RoutedEventArgs e)
        {
            foreach (var card in _cards.Values) card.SetCompact(CompactMode.IsChecked == true);
        }

        private void BtnMin_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        #endregion

        #region Antigravity core detection

        private readonly record struct CoreInfo(int[] ProcessIds, string Endpoint, string UserAgent)
        {
            public bool Running => ProcessIds.Length > 0;
        }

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

        /// <summary>Reads the Cloud Code endpoint and user agent Antigravity's language_server was launched with.</summary>
        private CoreInfo GetCoreInfo()
        {
            string? endpoint = null, ideVersion = null, uaName = null, subclient = null;

            string userSid = SessionLaunch.WindowsSid();
            var procs = Process.GetProcessesByName("language_server");
            var processIds = new List<int>();
            try
            {
                foreach (var proc in procs)
                {
                    if (!UserProcesses.Owns(proc, userSid)) continue;
                    processIds.Add(proc.Id);
                    try
                    {
                        using var searcher = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {proc.Id}");
                        foreach (ManagementObject obj in searcher.Get())
                        {
                            using (obj)
                            {
                                string? cmd = obj["CommandLine"]?.ToString();
                                if (string.IsNullOrEmpty(cmd)) continue;
                                endpoint ??= ExtractLastFlag(cmd, "--cloud_code_endpoint")?.TrimEnd('/');
                                ideVersion ??= ExtractLastFlag(cmd, "--override_ide_version");
                                uaName ??= ExtractLastFlag(cmd, "--override_user_agent_name");
                                subclient ??= ExtractLastFlag(cmd, "--subclient_type");
                            }
                        }
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (var proc in procs)
                {
                    proc.Dispose();
                }
            }

            if ((endpoint == null && _cachedEndpoint == null) || (ideVersion == null && _cachedUserAgent == null))
            {
                // Antigravity is not running: recover the flags from its last launch.
                string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Antigravity", "logs", "main.log");
                try
                {
                    if (File.Exists(logPath))
                    {
                        string text = ReadLogTail(logPath);
                        endpoint ??= ExtractLastFlag(text, "--cloud_code_endpoint")?.TrimEnd('/');
                        ideVersion ??= ExtractLastFlag(text, "--override_ide_version");
                        uaName ??= ExtractLastFlag(text, "--override_user_agent_name");
                        subclient ??= ExtractLastFlag(text, "--subclient_type");
                    }
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(endpoint))
            {
                _cachedEndpoint = endpoint;
            }

            string arch = RuntimeInformation.OSArchitecture == Architecture.X64
                ? "amd64" : RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
            if (!string.IsNullOrEmpty(ideVersion))
            {
                string name = uaName ?? GoogleAccountService.DefaultUserAgent;
                _cachedUserAgent = string.Equals(subclient, "hub", StringComparison.OrdinalIgnoreCase)
                    ? $"{name}/hub/{ideVersion} windows/{arch}"
                    : $"{name}/{ideVersion} (aidev_client; os_type=windows; arch={arch})";
            }

            return new CoreInfo(
                processIds.ToArray(),
                _cachedEndpoint ?? GoogleAccountService.DefaultEndpoint,
                _cachedUserAgent ?? GoogleAccountService.DefaultUserAgent);
        }

        #endregion

        #region Refresh pipeline

        private AccountRoutes Routes() => new(_catalog, _profiles.Select(p => (p.Target, p.RefreshToken)));

        private string? KnownLiveEmail(string blob) =>
            _active is { Trusted: true, RefreshToken: not null } active &&
            GoogleAccountService.ParseBlob(blob).RefreshToken == active.RefreshToken ? active.Email : null;

        private string LiveProxy(LiveCredential live) => live.Blob == null ? "" :
            Routes().Resolve(live.Target, live.Blob, KnownLiveEmail(live.Blob));

        private string? CurrentProxy()
        {
            var live = LiveCredential.Read();
            return live.Blob == null ? null : LiveProxy(live);
        }

        // SetActionBusy prevents new automatic refreshes while settings or the live login change.
        private async Task FinishRefreshAsync()
        {
            if (_refreshLock.CurrentCount != 0) return;
            await _refreshLock.WaitAsync(_closing.Token);
            _refreshLock.Release();
        }

        private void SetNetworkPreferences(string target, SessionPreferences options)
        {
            var previous = _catalog.Get(target).Session;
            _catalog.SetSessionPreferences(target, options);
            try { _catalog.Save(); }
            catch
            {
                // Failed removal must never switch this account to direct traffic.
                if (!string.IsNullOrEmpty(previous?.Proxy)) _catalog.SetSessionPreferences(target, previous);
                throw;
            }
            if (previous?.Proxy != options.Proxy)
            {
                var email = GoogleAccountService.EmailFromTarget(target);
                if (email != null)
                {
                    _snapshotCache.TryRemove(email, out _);
                    _currentQuotas.Remove(email);
                }
                _lastRefreshUtc = DateTime.MinValue;
            }
        }

        private async Task RefreshAllAsync(bool forceQuota)
        {
            if (!_catalog.CanPersist) return;
            if (!forceQuota && _refreshLock.CurrentCount == 0)
            {
                return;
            }

            await _refreshLock.WaitAsync();
            try
            {
                var core = await Task.Run(GetCoreInfo);

                // 1. Live session + saved slots
                var initial = LiveCredential.Read();
                string? liveRefresh = GoogleAccountService.ParseBlob(initial.Blob).RefreshToken;

                var slots = WinCredNative.ListProfiles(ProfilePrefix)
                    .Select(p => (p.Target, p.LastWritten, Blob: WinCredNative.Read(p.Target)))
                    .Where(s => !string.IsNullOrEmpty(s.Blob))
                    .Select(s => (s.Target, s.LastWritten, Blob: s.Blob!))
                    .ToList();
                foreach (var slot in slots)
                    _catalog.Remember(slot.Target, slot.LastWritten, estimated: true);

                // 2. Ask Google who each session really belongs to (network only once per session per app run)
                var routes = new AccountRoutes(_catalog, slots.Select(s =>
                    (s.Target, GoogleAccountService.ParseBlob(s.Blob).RefreshToken)));
                var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var identityErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var recoveredTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var notes = new List<string>();
                async Task<SessionCheck> VerifyAsync(string target, string blob, string? knownEmail = null)
                {
                    try
                    {
                        var proxy = routes.Resolve(target, blob, knownEmail);
                        var google = _network.For(proxy);
                        var result = await google.CheckIdentityAsync(target, blob, useCache: true);
                        // A background refresh can repair a saved slot, never the shared Windows login.
                        if (GoogleAccountService.EmailFromTarget(target) is not { } email)
                            return result;
                        // A shared sign-in may have overwritten the wrong profile. Protect its
                        // independent copy instead of merging it into someone else's account.
                        bool misplaced = result.Email != null && !string.Equals(result.Email, email, StringComparison.OrdinalIgnoreCase)
                            && _sessions.HasBackup(email);
                        if (!misplaced && (!result.CanRetry ||
                            (liveRefresh != null && GoogleAccountService.ParseBlob(blob).RefreshToken == liveRefresh)))
                            return result;
                        var (retry, recovered) = await _sessions.ResolveAsync(email, misplaced ? null : blob, candidate =>
                        {
                            if (!misplaced && candidate == blob) return Task.FromResult(result);
                            if (routes.Resolve(target, candidate, email) != proxy) throw new ProxyFailure();
                            return google.CheckSessionAsync(target, candidate);
                        });
                        if (misplaced && !recovered)
                            throw new InvalidOperationException($"Phiên trong hồ sơ {email} thuộc email khác. Đã giữ bản dự phòng.");
                        if (recovered) recoveredTargets.Add(target);
                        return retry;
                    }
                    catch (ProxyFailure)
                    {
                        blocked.Add(target);
                        return new SessionCheck(SnapshotStatus.ProxyBlocked, blob);
                    }
                    catch (InvalidOperationException ex)
                    {
                        identityErrors.Add(target);
                        ShowErrorStatus($"Dừng kiểm tra hồ sơ. {ex.Message}");
                        return new SessionCheck(SnapshotStatus.Failed, blob);
                    }
                }
                async Task<string?> VerifyLiveAsync(LiveCredential session) => session.Blob != null
                    ? (await VerifyAsync(session.Target, session.Blob, KnownLiveEmail(session.Blob))).Email
                    : null;
                var activeEmailTask = VerifyLiveAsync(initial);
                var slotEmailTasks = slots.Select(s => VerifyAsync(s.Target, s.Blob)).ToList();
                await Task.WhenAll(slotEmailTasks.Cast<Task>().Append(activeEmailTask));
                if (_closing.IsCancellationRequested) return;

                // 3. Profile entries; slots whose name doesn't match the account inside get repaired
                var verifiedByTarget = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < slots.Count; i++)
                {
                    verifiedByTarget[slots[i].Target] = WinCredNative.Read(slots[i].Target) == slots[i].Blob
                        ? slotEmailTasks[i].Result.Email : null;
                }

                var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var profiles = new List<ProfileEntry>();
                for (int i = 0; i < slots.Count; i++)
                {
                    string target = slots[i].Target;
                    if (handled.Contains(target)) continue;

                    // Never attribute a concurrent edit to the identity we just verified.
                    string blob = slots[i].Blob;
                    if (WinCredNative.Read(target) != blob) continue;
                    string? verified = verifiedByTarget[target];
                    if (verified != null)
                    {
                        var checkedBlob = slotEmailTasks[i].Result.Blob;
                        if (checkedBlob != blob && string.Equals(GoogleAccountService.EmailFromTarget(target), verified, StringComparison.OrdinalIgnoreCase))
                        {
                            bool recovered = recoveredTargets.Contains(target);
                            _sessions.SaveVerified(verified, checkedBlob, blob, previousVerified: false, restored: recovered);
                            if (recovered) notes.Add($"khôi phục hồ sơ {verified}");
                            blob = GoogleAccountService.WithEmail(checkedBlob, verified);
                        }
                        bool merged;
                        (target, blob, merged) = RepairSlot(target, blob, verified, verifiedByTarget, notes);
                        if (merged || handled.Contains(target)) continue;
                        if (string.Equals(target, GoogleAccountService.ProfileTargetFor(verified), StringComparison.OrdinalIgnoreCase))
                            _sessions.SeedVerified(verified, blob);
                    }

                    handled.Add(target);
                    var tokens = GoogleAccountService.ParseBlob(blob);
                    string email = verified ?? GoogleAccountService.EmailFromTarget(target) ?? tokens.StoredEmail ?? "Unknown";
                    profiles.Add(new ProfileEntry(target, blob, email, verified != null, tokens.RefreshToken));
                }

                // 4. Live session identity: Google's answer, else a verified slot holding the same refresh token.
                // A sign-in can finish while the saved slots are being verified.
                var live = LiveCredential.Read();
                ActiveSession? active = null;
                if (live.Blob is { } activeBlob)
                {
                    var t = GoogleAccountService.ParseBlob(activeBlob);
                    string? verifiedEmail = initial.SameSession(live) ? activeEmailTask.Result : await VerifyLiveAsync(live);
                    string? email = verifiedEmail
                        ?? profiles.FirstOrDefault(p => p.Verified && p.RefreshToken != null && p.RefreshToken == t.RefreshToken)?.Email;
                    bool trusted = email != null;
                    email ??= t.StoredEmail; // last resort only: may be stale after Antigravity signs into another account
                    active = new ActiveSession(live.Target, activeBlob, email, trusted, t.RefreshToken);

                    if (trusted && live.SameSession(LiveCredential.Read()))
                    {
                        profiles = SyncLiveSessionIntoSlot(active, profiles);
                    }
                }

                _active = active;

                RenderActiveHeader(active);
                RenderProfileCards(profiles);
                if (notes.Count > 0 && TxtStatus.Foreground != Brushes.Tomato)
                {
                    TxtStatus.Text = "🛠 Đã " + string.Join("; ", notes);
                    TxtStatus.Foreground = Brushes.Gold;
                }
                SaveCatalog();

                // 5. Quota + plan, one fetch per account (the live session has the freshest tokens)
                string? activeKey = active == null ? null : (active.Trusted && active.Email != null ? active.Email : UnverifiedActiveKey);
                var sources = new Dictionary<string, (string Target, string Blob)>(StringComparer.OrdinalIgnoreCase);
                if (active != null && activeKey != null)
                {
                    sources[activeKey] = (active.Target, active.Blob);
                }
                foreach (var p in profiles)
                {
                    sources.TryAdd(p.Email, (p.Target, p.Blob));
                }

                await Task.WhenAll(sources.Select(async kv =>
                {
                    var (target, blob) = kv.Value;
                    try
                    {
                        if (blocked.Contains(target)) throw new ProxyFailure();
                        if (identityErrors.Contains(target))
                        {
                            ApplySnapshot(kv.Key, SnapshotResult.Failed, false, activeKey, core);
                            return;
                        }
                        var proxy = routes.Resolve(target, blob, kv.Key == UnverifiedActiveKey ? KnownLiveEmail(blob) : kv.Key);
                        var (result, stale) = await GetSnapshotAsync(kv.Key, target, blob, core, forceQuota, proxy);
                        ApplySnapshot(kv.Key, result, stale, activeKey, core);
                    }
                    catch (ProxyFailure)
                    {
                        blocked.Add(target);
                        ApplySnapshot(kv.Key, SnapshotResult.ProxyBlocked, false, activeKey, core);
                    }
                }));
                if (blocked.Count > 0)
                    ShowErrorStatus("Đã dừng yêu cầu của phiên có proxy lỗi hoặc chưa xác định được proxy. Kiểm tra cấu hình trong Mở phiên.");

                // Recount and reorder once, after all quota requests have completed.
                ShowGroups();
                _lastRefreshUtc = DateTime.UtcNow;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        /// <summary>
        /// Slot names must match the account inside. Older versions could save a session under the wrong
        /// name when Antigravity's id_token_email was stale; move such a slot to the right name.
        /// </summary>
        private (string Target, string Blob, bool Merged) RepairSlot(
            string target, string blob, string verifiedEmail, IReadOnlyDictionary<string, string?> verifiedByTarget, List<string> notes)
        {
            string? storedEmail = GoogleAccountService.ParseBlob(blob).StoredEmail;
            string correctTarget = GoogleAccountService.ProfileTargetFor(verifiedEmail);

            if (string.Equals(target, correctTarget, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(storedEmail, verifiedEmail, StringComparison.OrdinalIgnoreCase))
                {
                    string fixedBlob = GoogleAccountService.WithEmail(blob, verifiedEmail);
                    if (WinCredNative.Write(target, CredUser, fixedBlob))
                    {
                        blob = fixedBlob;
                    }
                }
                return (target, blob, false);
            }

            string wrongName = GoogleAccountService.EmailFromTarget(target) ?? target;

            // A correctly named slot that Google also confirmed already exists: this one is a duplicate.
            if (verifiedByTarget.TryGetValue(correctTarget, out var other) &&
                string.Equals(other, verifiedEmail, StringComparison.OrdinalIgnoreCase))
            {
                _sessions.Forget(target);
                WinCredNative.Delete(target);
                _catalog.Rename(target, correctTarget);
                notes.Add($"gộp slot trùng {wrongName} → {verifiedEmail}");
                return (correctTarget, blob, true);
            }

            string movedBlob = GoogleAccountService.WithEmail(blob, verifiedEmail);
            if (!WinCredNative.Write(correctTarget, CredUser, movedBlob))
            {
                return (target, blob, false);
            }

            _sessions.Forget(target);
            WinCredNative.Delete(target);
            _catalog.Rename(target, correctTarget);
            notes.Add($"đổi tên slot {wrongName} → {verifiedEmail} (token bên trong là của {verifiedEmail})");
            return (correctTarget, movedBlob, false);
        }

        /// <summary>Copies the live session's tokens into its own slot when they are newer (Antigravity refreshes/rotates them).</summary>
        private List<ProfileEntry> SyncLiveSessionIntoSlot(ActiveSession active, List<ProfileEntry> profiles)
        {
            int idx = profiles.FindIndex(p =>
                string.Equals(p.Email, active.Email, StringComparison.OrdinalIgnoreCase) &&
                (p.Verified || (p.RefreshToken != null && p.RefreshToken == active.RefreshToken)));
            if (idx < 0 || active.Email == null) return profiles;

            var slot = profiles[idx];
            var live = GoogleAccountService.ParseBlob(active.Blob);
            var saved = GoogleAccountService.ParseBlob(slot.Blob);
            bool newer = live.RefreshToken != null &&
                         (live.RefreshToken != saved.RefreshToken || live.AccessToken != saved.AccessToken) &&
                         (live.ExpiryUtc ?? DateTime.MinValue) > (saved.ExpiryUtc ?? DateTime.MinValue);
            if (!newer) return profiles;

            string synced = GoogleAccountService.WithEmail(active.Blob, active.Email);
            _sessions.SaveVerified(active.Email, synced, slot.Blob, slot.Verified);
            profiles[idx] = slot with { Blob = synced, RefreshToken = live.RefreshToken };
            return profiles;
        }

        private async Task<(SnapshotResult Result, bool Stale)> GetSnapshotAsync(string key, string target, string blob, CoreInfo core, bool force, string proxy)
        {
            if (!force && _snapshotCache.TryGetValue(key, out var cached) && cached.Proxy == proxy &&
                DateTime.Now - cached.FetchedAt < SnapshotCacheTtl)
            {
                return (new SnapshotResult(SnapshotStatus.Ok, cached.Snapshot), false);
            }

            var cloudTask = _network.For(proxy).FetchSnapshotAsync(target, blob, core.Endpoint, core.UserAgent);
            // A pre-existing Desktop or CLI process may use a different network configuration.
            bool verifiedActive = proxy.Length == 0 && target == _active?.Target && key != UnverifiedActiveKey;
            var local = verifiedActive
                ? await AntigravityQuotaService.TryFetchAsync(core.ProcessIds, key)
                : null;
            var result = await cloudTask;
            if (verifiedActive && !QuotaParser.HasReportedWeekly(local?.Gemini) &&
                !QuotaParser.HasReportedWeekly(result.Snapshot?.Gemini))
            {
                var cli = await AntigravityCliQuotaService.TryFetchAsync(target, blob);
                if (QuotaParser.HasReportedWeekly(cli?.Gemini))
                {
                    local = new SummaryGroups(
                        QuotaParser.PreferSummary(local?.Gemini, cli?.Gemini),
                        QuotaParser.PreferSummary(local?.ThirdParty, cli?.ThirdParty));
                }
            }
            if (local != null)
            {
                result = new SnapshotResult(SnapshotStatus.Ok, new AccountSnapshot(
                    QuotaParser.PreferSummary(local.Gemini, result.Snapshot?.Gemini),
                    QuotaParser.PreferSummary(local.ThirdParty, result.Snapshot?.ThirdParty),
                    result.Snapshot?.Plan));
            }
            if (result.Status == SnapshotStatus.Ok && result.Snapshot != null)
            {
                _snapshotCache[key] = (result.Snapshot, DateTime.Now, proxy);
                return (result, false);
            }

            if (result.Status == SnapshotStatus.Failed && _snapshotCache.TryGetValue(key, out cached) && cached.Proxy == proxy)
            {
                return (new SnapshotResult(SnapshotStatus.Ok, cached.Snapshot), true);
            }
            return (result, false);
        }

        private void ApplySnapshot(string key, SnapshotResult result, bool stale, string? activeKey, CoreInfo core)
        {
            if (stale) _currentQuotas.Remove(key);
            else _currentQuotas[key] = result;
            foreach (var profile in _profiles.Where(p => string.Equals(p.Email, key, StringComparison.OrdinalIgnoreCase)))
            {
                RenderCard(_cards[profile.Target], result, stale);
            }

            if (activeKey != null && string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase))
            {
                string? message = result.Status switch
                {
                    SnapshotStatus.NeedsLogin => "Thử khôi phục phiên từ hồ sơ",
                    SnapshotStatus.ProxyBlocked => "Đã dừng kết nối · Kiểm tra proxy",
                    SnapshotStatus.RefreshUnavailable => "Chưa cấu hình tự làm mới OAuth",
                    SnapshotStatus.Failed => core.Running ? "Không tải được hạn mức" : "Không tải được (Antigravity đang tắt?)",
                    _ => null
                };
                RenderActivePanel(result.Snapshot, stale, message);
                RenderPlanChip(ActivePlanChip, TxtActivePlan, result.Snapshot?.Plan);
            }
        }

        #endregion

        #region Rendering

        private static Brush LevelBrush(double pct) => pct < 15 ? BadBrush : pct < 40 ? WarnBrush : GoodBrush;

        private static string FormatPct(double pct) => pct.ToString("0.#", CultureInfo.InvariantCulture) + "%";

        private static string FormatCountdown(TimeSpan span)
        {
            if (span <= TimeSpan.Zero) return "đang làm mới";
            if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d {span.Hours}h";
            if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
            return $"{Math.Max(1, span.Minutes)}m";
        }

        private void Overview_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.WidthChanged) return;
            bool stacked = e.NewSize.Width < 1050;
            Grid.SetColumnSpan(SessionPanel, stacked ? 2 : 1);
            SessionPanel.Margin = stacked ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 10, 0);
            Grid.SetRow(UsagePanels, stacked ? 1 : 0);
            Grid.SetColumn(UsagePanels, stacked ? 0 : 1);
            Grid.SetColumnSpan(UsagePanels, stacked ? 2 : 1);
        }

        private void RenderActiveHeader(ActiveSession? active)
        {
            ActiveLabel.Text = active == null ? "Phiên hiện tại" : active.Trusted ? "Đang sử dụng" : "Chưa xác minh";
            ActivePlanChip.Visibility = Visibility.Collapsed;
            RenderActivePanel(null, false, active == null ? "Chưa đăng nhập" : "Đang cập nhật…");
            if (active?.Email is { } email)
            {
                TxtActiveEmail.Text = email;
                TxtActiveEmail.ToolTip = active.Trusted ? email : $"{email} · Chưa xác minh được với Google";
                TxtAvatarLetter.Text = GetAvatarBadge(email, true).label;
                ActiveDot.Background = active.Trusted ? GoodBrush : WarnBrush;
            }
            else
            {
                TxtActiveEmail.Text = active == null ? "Chưa đăng nhập" : "Không xác định được tài khoản";
                TxtActiveEmail.ToolTip = null;
                TxtAvatarLetter.Text = "?";
                ActiveDot.Background = active == null ? MutedBrush : WarnBrush;
            }

        }

        private void RenderActivePanel(AccountSnapshot? snapshot, bool stale, string? message)
        {
            RenderGauge(GemWeek, snapshot?.Gemini?.Weekly, weekly: true, message, stale);
            RenderGauge(GemShort, snapshot?.Gemini?.FiveHour, weekly: false, message, stale);
            RenderGauge(TpWeek, snapshot?.ThirdParty?.Weekly, weekly: true, message, stale);
            RenderGauge(TpShort, snapshot?.ThirdParty?.FiveHour, weekly: false, message, stale);
        }

        private static void RenderGauge(QuotaMeter gauge, QuotaWindow? window, bool weekly, string? message, bool stale)
        {
            var pctText = gauge.Percent;
            var bar = gauge.Bar;
            var resetText = gauge.Reset;
            resetText.ToolTip = null;
            resetText.Foreground = MutedBrush;

            if (window is not { } w)
            {
                pctText.Text = "—";
                pctText.Foreground = MutedBrush;
                bar.Value = 0;
                resetText.Text = message ?? "Không có dữ liệu";
                resetText.ToolTip = resetText.Text;
                return;
            }

            if (w.Disabled)
            {
                pctText.Text = "Khoá";
                pctText.Foreground = MutedBrush;
                bar.Value = 0;
                resetText.Text = "Tạm khoá";
                resetText.ToolTip = "Google đang khoá cửa sổ này (thường do đã hết hạn mức tuần).";
                return;
            }

            if (!w.IsKnown)
            {
                pctText.Text = "--";
                pctText.Foreground = MutedBrush;
                bar.Value = 0;
                resetText.Text = "Không có dữ liệu";
                return;
            }

            var brush = LevelBrush(w.Percent);
            pctText.Text = (w.IsLowerBound ? "≥" : "") + FormatPct(w.Percent);
            pctText.Foreground = brush;
            bar.Foreground = w.IsLowerBound ? MutedBrush : brush;
            bar.Value = w.Percent;

            string text;
            if (w.IsLowerBound)
            {
                text = "Ước lượng tối thiểu";
                resetText.ToolTip = "Google chỉ trả mức thấp nhất giữa Weekly và 5 giờ cho tài khoản này, nên cửa sổ này còn ÍT NHẤT bằng giá trị hiển thị.";
            }
            else if (w.ResetLocal is { } reset && reset > DateTime.Now)
            {
                string at = weekly ? reset.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture) : reset.ToString("HH:mm", CultureInfo.InvariantCulture);
                text = $"Còn {FormatCountdown(reset - DateTime.Now)} · {at}";
            }
            else
            {
                text = w.Percent >= 99.95 ? "Hạn mức đầy" : "Chưa rõ giờ đặt lại";
            }

            resetText.Text = stale ? text + " (cũ)" : text;
            resetText.ToolTip ??= resetText.Text;
        }

        private static void RenderPlanChip(Border chip, TextBlock text, PlanInfo? plan)
        {
            if (plan == null)
            {
                chip.Visibility = Visibility.Collapsed;
                return;
            }

            string label = plan.ShortLabel;
            (string bg, string border, string fg) = label switch
            {
                _ when label.StartsWith("Ultra", StringComparison.OrdinalIgnoreCase) => ("#2B2012", "#F59E0B", "#FCD34D"),
                _ when label.StartsWith("Pro", StringComparison.OrdinalIgnoreCase) => ("#1A1F3B", "#6366F1", "#A5B4FC"),
                _ when label.StartsWith("Plus", StringComparison.OrdinalIgnoreCase) => ("#122826", "#14B8A6", "#5EEAD4"),
                _ => ("#1E293B", "#475569", "#94A3B8")
            };

            chip.Background = BrushFromHex(bg);
            chip.BorderBrush = BrushFromHex(border);
            text.Foreground = BrushFromHex(fg);
            text.Text = label.ToUpperInvariant();
            chip.ToolTip = $"Plan: {plan.FullName} ({plan.TierId})";
            chip.Visibility = Visibility.Visible;
        }

        private static void RenderGroupLine(TextBlock tb, string label, QuotaGroup? group)
        {
            tb.Inlines.Clear();
            tb.Inlines.Add(new Run(label + "  ") { Foreground = LabelBrush });
            if (group == null)
            {
                tb.Inlines.Add(new Run("không có dữ liệu") { Foreground = MutedBrush });
                return;
            }

            AddWindowRun(tb, "W", group.Weekly);
            tb.Inlines.Add(new Run(" · ") { Foreground = MutedBrush });
            AddWindowRun(tb, "5H", group.FiveHour);
        }

        private static void AddWindowRun(TextBlock tb, string name, QuotaWindow w)
        {
            string value = w.Disabled ? "khoá" : w.IsKnown ? (w.IsLowerBound ? "≥" : "") + FormatPct(w.Percent) : "--";
            Brush brush = w.IsKnown ? LevelBrush(w.Percent) : MutedBrush;
            tb.Inlines.Add(new Run($"{name} {value}") { Foreground = brush });
        }

        private static string BuildResetSummary(AccountSnapshot s)
        {
            var parts = new List<string>();
            AddLimitingReset(parts, "Gemini", s.Gemini);
            AddLimitingReset(parts, "Claude", s.ThirdParty);
            if (parts.Count > 0) return "⏳ " + string.Join(" • ", parts);
            return QuotaParser.AllWindowsFull(s) ? "✓ Hạn mức đang đầy" : "Chưa có giờ đặt lại hạn mức";
        }

        /// <summary>Adds when the most depleted window of a group refills.</summary>
        private static void AddLimitingReset(List<string> parts, string label, QuotaGroup? group)
        {
            if (group == null) return;
            var now = DateTime.Now;
            var limiting = new[] { (Name: "5H", Window: group.FiveHour, Weekly: false), (Name: "tuần", Window: group.Weekly, Weekly: true) }
                .Where(c => c.Window.IsKnown && !c.Window.IsLowerBound && c.Window.Percent < 99.95 && c.Window.ResetLocal > now)
                .OrderBy(c => c.Window.Percent)
                .FirstOrDefault();
            if (limiting.Name == null) return;

            var reset = limiting.Window.ResetLocal!.Value;
            string at = limiting.Weekly ? reset.ToString("dd/MM", CultureInfo.InvariantCulture) : reset.ToString("HH:mm", CultureInfo.InvariantCulture);
            // Non-breaking spaces: the line may wrap between groups, never inside one.
            parts.Add($"{label} {limiting.Name} {at} ({FormatCountdown(reset - now)})".Replace(' ', ' '));
        }

        private static void RenderCard(ProfileCard card, SnapshotResult result, bool stale)
        {
            card.ThirdPartyLine.Visibility = Visibility.Visible;
            card.ResetLine.Foreground = SubtleBrush;
            bool expired = result.Status is SnapshotStatus.RefreshUnavailable or SnapshotStatus.NeedsLogin;
            card.RecoverButton.Visibility = expired ? Visibility.Visible : Visibility.Collapsed;
            card.NormalAction.Visibility = expired ? Visibility.Collapsed : Visibility.Visible;

            switch (result.Status)
            {
                case SnapshotStatus.ProxyBlocked:
                    card.GeminiLine.Text = "Đã dừng kết nối · Kiểm tra proxy";
                    card.GeminiLine.Foreground = BadBrush;
                    card.ThirdPartyLine.Visibility = Visibility.Collapsed;
                    card.ResetLine.Text = "";
                    return;
                case SnapshotStatus.RefreshUnavailable:
                case SnapshotStatus.NeedsLogin:
                    card.GeminiLine.Inlines.Clear();
                    card.GeminiLine.Inlines.Add(new Run(result.Status == SnapshotStatus.RefreshUnavailable
                        ? "Chưa cấu hình tự làm mới OAuth"
                        : "Phiên đã hết hạn") { Foreground = WarnBrush });
                    card.ThirdPartyLine.Visibility = Visibility.Collapsed;
                    card.ResetLine.Text = "";
                    return;

                case SnapshotStatus.Failed:
                    card.GeminiLine.Inlines.Clear();
                    card.GeminiLine.Inlines.Add(new Run("Không tải được hạn mức") { Foreground = MutedBrush });
                    card.ThirdPartyLine.Visibility = Visibility.Collapsed;
                    card.ResetLine.Text = "";
                    return;
            }

            var s = result.Snapshot!;
            RenderGroupLine(card.GeminiLine, "Gemini", s.Gemini);
            RenderGroupLine(card.ThirdPartyLine, "Claude/GPT", s.ThirdParty);
            card.ResetLine.Text = BuildResetSummary(s) + (stale ? " (dữ liệu cũ)" : "");
            RenderPlanChip(card.PlanChip, card.PlanText, s.Plan);
        }

        internal void RenderProfileCards(List<ProfileEntry> profiles)
        {
            var selected = SelectedProfiles().ToDictionary(p => p.Target, p => p.Email, StringComparer.OrdinalIgnoreCase);
            _profiles = profiles;
            var emails = profiles.Select(p => p.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string key in _currentQuotas.Keys.Where(k => !emails.Contains(k)).ToArray())
                _currentQuotas.Remove(key);
            _cards.Clear();
            foreach (var entry in profiles)
            {
                bool wasSelected = selected.TryGetValue(entry.Target, out var previousEmail) &&
                    string.Equals(entry.Email, previousEmail, StringComparison.OrdinalIgnoreCase);
                _cards.Add(entry.Target, BuildCard(entry, wasSelected));
            }
            ShowGroups();
        }

        private void Grouping_Checked(object sender, RoutedEventArgs e)
        {
            if (ProfilesContainer == null) return; // Initial radio selection during InitializeComponent.
            ShowGroups();
            ProfileScroll.ScrollToTop();
        }

        private void ShowGroups()
        {
            ProfilesContainer.Children.Clear();
            _groupSelectors.Clear();
            _visibleProfiles.Clear();
            var byTarget = _profiles.ToDictionary(p => p.Target, StringComparer.OrdinalIgnoreCase);
            var rows = Filters.Apply(_profiles.Select(p => new ProfileListItem(
                p.Target, p.Email, _catalog.Get(p.Target), _currentQuotas.GetValueOrDefault(p.Email))).ToArray());
            var visibleTargets = rows.Select(r => r.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (target, card) in _cards)
                if (!visibleTargets.Contains(target)) card.Selector.IsChecked = false;

            if (rows.Length == 0)
            {
                ProfilesContainer.Children.Add(new TextBlock
                {
                    Text = _profiles.Count == 0
                        ? "Bấm “Thêm Gmail” để đăng nhập hoặc “Lưu hiện tại” để giữ phiên đang dùng."
                        : "Không tìm thấy tài khoản phù hợp. Bấm “Đặt lại” để xem tất cả.",
                    Foreground = LabelBrush,
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(12, 32, 12, 12)
                });
            }

            // Reuse the existing controls so regrouping never restarts a quota request or loses its result.
            var mode = GroupByDate.IsChecked == true ? ProfileGrouping.CreatedOn :
                GroupByTag.IsChecked == true ? ProfileGrouping.Tag : ProfileGrouping.None;
            foreach (var group in _catalog.Group(rows.Select(r => r.Target), mode))
            {
                if (group.Title != null)
                {
                    var selector = new CheckBox
                    {
                        Content = new TextBlock
                        {
                            Text = $"{group.Title}  ·  {group.Targets.Count}",
                            TextTrimming = TextTrimming.CharacterEllipsis
                        },
                        ToolTip = $"Chọn hoặc bỏ chọn nhóm {group.Title}",
                        Foreground = Brushes.LightSkyBlue,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(13, 6, 0, 8)
                    };
                    selector.Click += (_, _) => ToggleSelection(group.Targets);
                    _groupSelectors.Add((selector, group.Targets));
                    ProfilesContainer.Children.Add(selector);
                }
                foreach (string target in group.Targets)
                {
                    _visibleProfiles.Add(byTarget[target]);
                    RefreshCardDetails(target);
                    ProfilesContainer.Children.Add(_cards[target]);
                }
            }
            UpdateSelection();
        }

        private void RefreshCardDetails(string target)
        {
            if (!_cards.TryGetValue(target, out var card)) return;
            var details = _catalog.Get(target);
            card.SetDetails(details, details.Session?.Proxy is { } proxy && _pendingProxyTests.Contains((target, proxy)));
        }

        internal IEnumerable<ProfileEntry> SelectedProfiles() =>
            _visibleProfiles.Where(p => _cards[p.Target].Selector.IsChecked == true);

        private void SelectAll_Click(object sender, RoutedEventArgs e) =>
            ToggleSelection(_visibleProfiles.Select(p => p.Target).ToArray());

        private void ToggleSelection(IReadOnlyCollection<string> targets)
        {
            bool select = targets.Any(t => _cards[t].Selector.IsChecked != true);
            foreach (var target in targets)
                _cards[target].Selector.IsChecked = select;
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            static bool? State(int count, int total) => count == 0 ? false : count == total ? true : null;

            int count = SelectedProfiles().Count();
            SelectAll.IsEnabled = _visibleProfiles.Count > 0;
            SelectAll.IsChecked = State(count, _visibleProfiles.Count);
            SelectAll.ToolTip = $"Chọn các dòng đang hiển thị ({_visibleProfiles.Count} / {_profiles.Count})";
            foreach (var (selector, targets) in _groupSelectors)
                selector.IsChecked = State(targets.Count(t => _cards[t].Selector.IsChecked == true), targets.Count);

            TxtProfileCount.Text = $"Đã chọn {count} / {_visibleProfiles.Count}";
            BtnCopyEmails.IsEnabled = count > 0;
            BtnTagSelected.IsEnabled = count > 0;
            BtnExportSelected.IsEnabled = !_isActionBusy && count > 0;
            BtnExportSelected.Content = $"Xuất JSON ({count})";
        }

        private void BtnTagSelected_Click(object sender, RoutedEventArgs e) =>
            EditProfiles(SelectedProfiles().ToList());

        private void BtnCopyEmails_Click(object sender, RoutedEventArgs e)
        {
            if (_isActionBusy) return;
            var emails = SelectedProfiles().Select(p => p.Email).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (emails.Length == 0) return;
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, emails));
                ShowOkStatus($"Đã sao chép {emails.Length} địa chỉ email.");
            }
            catch (ExternalException)
            {
                ShowErrorStatus("Không truy cập được bộ nhớ tạm. Hãy thử lại.");
            }
        }

        private void EditProfiles(IReadOnlyList<ProfileEntry> entries)
        {
            if (_isActionBusy || entries.Count == 0) return;
            SetActionBusy(true);
            try
            {
                var tags = _profiles.Select(p => _catalog.Get(p.Target).Tag).OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
                var editor = new ProfileEditor(
                    entries.Count == 1 ? entries[0].Email : $"{entries.Count} tài khoản đã chọn",
                    entries.Count == 1 ? _catalog.Get(entries[0].Target) : null, tags, allowNote: true) { Owner = this };
                if (editor.ShowDialog() != true) return;
                foreach (var entry in entries)
                    _catalog.Edit(entry.Target, editor.GroupTag, editor.CorrectedDate, editor.Note);
                ShowGroups();
                ShowOkStatus($"Đã cập nhật {entries.Count} tài khoản.");
                SaveCatalog();
            }
            finally
            {
                SetActionBusy(false);
            }
        }

        private void SaveCatalog()
        {
            if (!_catalog.CanPersist)
            {
                ShowErrorStatus("Không đọc được profiles.json. Thay đổi chỉ có trong phiên này.");
                return;
            }
            try
            {
                _catalog.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowErrorStatus($"Chưa lưu được thông tin hồ sơ trên máy. {ex.Message}");
            }
        }

        private void RememberNewProfile(string target)
        {
            _catalog.Remember(target, DateOnly.FromDateTime(DateTime.Today));
            SaveCatalog();
        }

        private ProfileCard BuildCard(ProfileEntry entry, bool selected)
        {
            var card = new ProfileCard();
            if (CompactMode.IsChecked == true) card.SetCompact(true);
            bool isActive = IsLiveAccount(entry);
            var badge = GetAvatarBadge(entry.Email, isActive);
            card.Avatar.Background = badge.bg;
            card.Avatar.BorderBrush = badge.border;
            card.Initials.Foreground = badge.fg;
            card.Initials.Text = badge.label;
            card.Email.Text = entry.Email;
            card.Email.ToolTip = entry.Verified ? entry.Email :
                $"{entry.Email}\nChưa xác minh được với Google (mạng lỗi hoặc phiên hết hạn).";
            if (!entry.Verified) card.Email.Foreground = BrushFromHex("#FCD34D");
            card.Selector.IsChecked = selected;
            card.Selector.ToolTip = $"Chọn {entry.Email}";
            card.Selector.Click += (_, _) => UpdateSelection();
            card.FavoriteButton.Click += (_, _) =>
            {
                if (_isActionBusy) return;
                _catalog.ToggleFavorite(entry.Target);
                ShowGroups();
                ShowOkStatus(_catalog.Get(entry.Target).Favorite
                    ? $"Đã đánh dấu sao cho {entry.Email}." : $"Đã bỏ dấu sao cho {entry.Email}.");
                SaveCatalog();
            };
            card.EditButton.Click += (_, _) => EditProfiles([entry]);
            card.ActiveBadge.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
            card.SwitchButton.Visibility = isActive ? Visibility.Collapsed : Visibility.Visible;
            card.TestButton.ToolTip = $"Chọn model và gửi test bằng phiên agy của {entry.Email}";
            card.TestButton.Click += (_, _) => TestProfile(entry);
            card.ProxyTestButton.Click += async (_, _) => await TestProxyAsync(entry);
            card.SessionButton.Click += async (_, _) => await OpenSessionAsync(entry);
            async void SwitchOrRecover(object sender, RoutedEventArgs args)
            {
                try
                {
                    await SwitchToAccountAsync(entry);
                }
                catch (SessionExpiredException ex)
                {
                    ShowErrorStatus($"Chưa chuyển sang {entry.Email}. {ex.Message}");
                    if (MessageBox.Show(this, $"{ex.Message}\nĐã kiểm tra phiên lưu và bản dự phòng của {entry.Email}.\n\nMở đăng nhập lại cho tài khoản này?",
                            "Khôi phục phiên", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                        == MessageBoxResult.Yes)
                        await AddProfileAsync(signIn: true, reauthenticate: entry.Email);
                }
                catch (Exception ex)
                {
                    ShowErrorStatus($"Lỗi đổi tài khoản: {ex.Message}");
                }
            }
            card.SwitchButton.Click += SwitchOrRecover;
            card.RecoverButton.Click += SwitchOrRecover;
            card.ExportButton.Click += (_, _) => ExportProfiles([entry]);
            card.DeleteButton.Click += async (_, _) =>
            {
                if (_isActionBusy) return;
                var answer = MessageBox.Show(this,
                    $"Xóa {entry.Email} khỏi danh sách?\nPhiên đã lưu và bản dự phòng sẽ bị xóa khỏi Windows Credential Manager. Phiên Antigravity đang chạy vẫn được giữ.",
                    "Xóa tài khoản", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) return;

                SetActionBusy(true);
                try
                {
                    await FinishRefreshAsync();
                    _sessions.Forget(entry.Target);
                    if (!WinCredNative.Delete(entry.Target))
                    {
                        ShowErrorStatus($"Không xóa được {entry.Email} khỏi Windows Credential Manager.");
                        return;
                    }
                    _snapshotCache.TryRemove(entry.Email, out _);
                    TxtStatus.Text = $"Đã xóa {entry.Email}";
                    TxtStatus.Foreground = Brushes.Salmon;
                    _catalog.Remove(entry.Target);
                    SaveCatalog();
                    await RefreshAllAsync(false);
                }
                catch (Exception ex)
                {
                    ShowErrorStatus($"Lỗi xóa tài khoản: {ex.Message}");
                }
                finally
                {
                    SetActionBusy(false);
                }
            };
            return card;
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
                return (BrushFromHex("#1E293B"), BrushFromHex("#475569"), BrushFromHex("#94A3B8"), "?");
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
                return (BrushFromHex("#13362B"), BrushFromHex("#10B981"), BrushFromHex("#34D399"), label);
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
            return (BrushFromHex(chosen.bg), BrushFromHex(chosen.border), BrushFromHex(chosen.fg), label);
        }

        #endregion

        #region Actions

        private async Task TestProxyAsync(ProfileEntry entry)
        {
            var proxy = _catalog.Get(entry.Target).Session?.Proxy;
            if (_isActionBusy || string.IsNullOrWhiteSpace(proxy) || !_pendingProxyTests.Add((entry.Target, proxy))) return;
            try
            {
                RefreshCardDetails(entry.Target);
                var result = await ProxyTestService.Default.TestAsync(proxy, _closing.Token);
                if (_catalog.TryRecordProxyTest(entry.Target, proxy, result)) SaveCatalog();
            }
            catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
            catch (Exception)
            {
                ShowErrorStatus("Không thể kiểm tra proxy. Hãy kiểm tra cấu hình trong Mở phiên.");
            }
            finally
            {
                _pendingProxyTests.Remove((entry.Target, proxy));
                if (!_closing.IsCancellationRequested) RefreshCardDetails(entry.Target);
            }
        }

        private void SaveDialogProxyCheck(string target, SessionDialog dialog)
        {
            if (dialog.LastProxyCheck is not { } test || !_catalog.TryRecordProxyTest(target, test.Proxy, test.Result)) return;
            SaveCatalog();
            RefreshCardDetails(target);
        }

        private async Task OpenSessionAsync(ProfileEntry entry)
        {
            if (_isActionBusy) return;
            SetActionBusy(true);
            bool pinned = Topmost;
            try
            {
                // The separate browser, console and Windows user prompt must be reachable.
                await FinishRefreshAsync();
                Topmost = false;
                var dialog = new SessionDialog(SessionLaunch.AccountKey(entry.Email),
                    _catalog.Get(entry.Target).Session, entry.Email, options =>
                    {
                        if (!_profiles.Any(p => p.Target == entry.Target && p.Email == entry.Email))
                            throw new InvalidOperationException("Hồ sơ đã thay đổi. Đóng cửa sổ và chọn lại tài khoản.");
                        if (!_catalog.CanPersist)
                            throw new InvalidOperationException("Không đọc được profiles.json để lưu cấu hình.");
                        SetNetworkPreferences(entry.Target, options);
                        RefreshCardDetails(entry.Target);
                    }) { Owner = this, CurrentProxy = CurrentProxy };
                dialog.ShowDialog();
                SaveDialogProxyCheck(entry.Target, dialog);
                if (dialog.OpenedWindow && pinned) WindowState = WindowState.Minimized;
            }
            catch (Exception ex)
            {
                ShowErrorStatus($"Không mở được phiên. {ex.Message}");
            }
            finally
            {
                Topmost = pinned;
                SetActionBusy(false);
            }
        }

        private void TestProfile(ProfileEntry entry)
        {
            if (_isActionBusy) return;
            SetActionBusy(true);
            try
            {
                string proxy = Routes().Resolve(entry.Target, entry.Blob, entry.Email);
                var cli = AntigravityCli.ForModelTest(proxy);
                Task<CliResponse> Run(string[] args, CancellationToken token)
                {
                    if (CurrentProxy() is { Length: > 0 } current && current != proxy)
                        throw new ProxyFailure("Phiên hiện tại có proxy khác. Hãy đổi sang đúng tài khoản để test.");
                    return cli.RunAsync(args, token);
                }
                var service = new ModelTestService(Run, _modelLists, proxy);
                var dialog = new ModelTestDialog(service, entry.Email, _catalog.Get(entry.Target).LastTest) { Owner = this };
                if (dialog.ShowDialog() != true || dialog.Result is not { } result) return;

                // A refresh already in progress can replace the rows while the dialog is open.
                if (!_cards.TryGetValue(entry.Target, out var card) ||
                    !string.Equals(card.Email.Text, entry.Email, StringComparison.OrdinalIgnoreCase))
                {
                    ShowErrorStatus("Hồ sơ đã thay đổi. Không lưu kết quả test.");
                    return;
                }

                RecordTest(entry, result);
            }
            catch (Exception ex)
            {
                ShowErrorStatus($"Không thể test model. {ex.Message}");
            }
            finally
            {
                SetActionBusy(false);
            }
        }

        internal void RecordTest(ProfileEntry entry, ModelTestResult result)
        {
            _catalog.RecordTest(entry.Target, result);
            ShowGroups();
            string summary = $"{entry.Email} · {result.Model} · {result.DurationMs / 1000.0:0.##} s";
            if (result.Error == null) ShowOkStatus($"✓ Test OK · {summary}");
            else
            {
                string hidden = Filters.HideTestErrors.IsChecked == true ? " · Đã ẩn khỏi danh sách" : "";
                ShowErrorStatus($"Test lỗi · {summary}{hidden}\n{result.Error}");
            }
            SaveCatalog();
        }

        private bool PreviouslyVerified(string target, string? blob) =>
            blob != null && _profiles.Any(p => p.Verified && p.Blob == blob &&
                string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase));

        private async Task<(string Email, string Profile)> SaveCurrentProfileAsync(
            LiveCredential live, string? expectedEmail, SessionPreferences? options, CancellationToken token)
        {
            var resolved = live.Blob == null ? "" : Routes().Resolve(live.Target, live.Blob, expectedEmail ?? KnownLiveEmail(live.Blob));
            var proxy = options?.Proxy ?? resolved;
            if (resolved.Length > 0 && proxy.Length == 0)
                throw new ProxyFailure("Phiên này đã có proxy. Đã dừng để tránh kết nối trực tiếp.");
            string? known = expectedEmail ?? (live.Blob == null ? null : KnownLiveEmail(live.Blob));
            var original = known == null ? null : WinCredNative.Read(GoogleAccountService.ProfileTargetFor(known));
            var google = _network.For(proxy);
            var (email, profile) = await live.PrepareBackupAsync(
                google.CheckSessionAsync, LiveCredential.Read, expectedEmail).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            string targetName = GoogleAccountService.ProfileTargetFor(email);
            string? previous = WinCredNative.Read(targetName);
            if (string.Equals(known, email, StringComparison.OrdinalIgnoreCase) && previous != original)
                throw new InvalidOperationException("Hồ sơ đã thay đổi trong lúc sao lưu. Hãy làm mới và thử lại.");
            if (options != null) SetNetworkPreferences(targetName, options);
            _sessions.SaveVerified(email, profile, previous, PreviouslyVerified(targetName, previous));
            RememberNewProfile(targetName);
            return (email, profile);
        }

        private async Task<(string Email, string Profile)?> BackupBeforeLeavingAsync(
            LiveCredential live, string? expectedEmail, CancellationToken token)
        {
            if (live.Blob == null) return null;
            try
            {
                return await SaveCurrentProfileAsync(live, expectedEmail, null, token);
            }
            catch (SessionExpiredException)
            {
                // Never replace a usable saved session with an expired live copy.
                // We can leave it if this grant is already accounted for in its own slot.
                var refresh = GoogleAccountService.ParseBlob(live.Blob).RefreshToken;
                if (refresh != null && _profiles.Any(p =>
                    (expectedEmail == null || string.Equals(expectedEmail, p.Email, StringComparison.OrdinalIgnoreCase)) &&
                    _sessions.ContainsGrant(p.Target, refresh)))
                    return null;
                throw new InvalidOperationException("Phiên hiện tại đã hết hạn và chưa có bản lưu tương ứng. Đã dừng để giữ phiên này.");
            }
        }

        private async void BtnAddGmail_Click(object sender, RoutedEventArgs e) => await AddProfileAsync(signIn: true);
        private async void BtnAddCurrent_Click(object sender, RoutedEventArgs e) => await AddProfileAsync(signIn: false);

        private async Task AddProfileAsync(bool signIn, string? reauthenticate = null)
        {
            if (_isActionBusy) return;
            SetActionBusy(true);
            bool pinned = Topmost;
            string? savedEmail = null;
            try
            {
                await FinishRefreshAsync();
                if (signIn)
                {
                    Topmost = false;
                    var before = LiveCredential.Read();
                    var dialog = new SessionDialog(_catalog, async (email, options, token) =>
                    {
                        savedEmail = (await SaveCurrentProfileAsync(LiveCredential.Read(), email, options, token)).Email;
                    }, reauthenticate)
                    {
                        Owner = this,
                        CurrentProxy = CurrentProxy,
                        BeforeLogout = async (email, token) =>
                        {
                            var live = LiveCredential.Read();
                            if (live.Blob == null || LiveProxy(live) != LiveProxy(before) || !before.SameSession(live))
                                throw new InvalidOperationException("Phiên hiện tại đã thay đổi. Hãy đóng cửa sổ và thử lại.");
                            await BackupBeforeLeavingAsync(live, email, token);
                            if (!live.SameSession(LiveCredential.Read()))
                                throw new InvalidOperationException("Phiên vừa thay đổi. Đã dừng trước khi đăng xuất.");
                        }
                    };
                    dialog.ShowDialog();
                    Topmost = pinned;
                    if (savedEmail != null) SaveDialogProxyCheck(GoogleAccountService.ProfileTargetFor(savedEmail), dialog);
                    // Canceling after a confirmed logout may also change the live header.
                    if (savedEmail == null && before.SameSession(LiveCredential.Read())) return;
                    if (savedEmail == null && dialog.PendingLogin is { Options.Proxy.Length: > 0 } attempt &&
                        LiveCredential.Read().Blob != null)
                    {
                        // OAuth may finish just before cancellation or the proxy may fail at verification.
                        // Keep only the routing policy for the new live identity, never an unverified profile.
                        SetNetworkPreferences(GoogleAccountService.ProfileTargetFor(attempt.Email), attempt.Options);
                    }
                }
                else
                {
                    TxtStatus.Text = "Đang xác minh tài khoản với Google…";
                    TxtStatus.Foreground = Brushes.SkyBlue;
                    savedEmail = (await SaveCurrentProfileAsync(LiveCredential.Read(), null, null, _closing.Token)).Email;
                }
                if (savedEmail != null) ShowOkStatus($"✓ Đã lưu phiên và bản dự phòng của {savedEmail}.");
                await RefreshAllAsync(true);
                if (savedEmail != null && _cards.TryGetValue(GoogleAccountService.ProfileTargetFor(savedEmail), out var card))
                {
                    if (card.IsVisible) card.BringIntoView();
                    else if (TxtStatus.Foreground == Brushes.LightGreen) TxtStatus.Text += " Bộ lọc đang ẩn tài khoản này.";
                }
            }
            catch (Exception ex)
            {
                ShowErrorStatus(savedEmail == null ? $"Lỗi khi thêm tài khoản. {ex.Message}"
                    : $"Đã lưu {savedEmail} nhưng chưa làm mới được danh sách. {ex.Message}");
            }
            finally
            {
                Topmost = pinned;
                SetActionBusy(false);
            }
        }

        private async Task SwitchToAccountAsync(ProfileEntry entry)
        {
            if (_isActionBusy) return;
            SetActionBusy(true);
            try
            {
                TxtStatus.Text = $"Đang chuyển sang {entry.Email}...";
                TxtStatus.Foreground = Brushes.SkyBlue;
                await FinishRefreshAsync();

                // A running client keeps the environment it started with after a Windows session switch.
                var live = LiveCredential.Read();
                var currentProxy = LiveProxy(live);
                if (!string.Equals(GoogleAccountService.EmailFromTarget(entry.Target), entry.Email, StringComparison.OrdinalIgnoreCase) ||
                    !_profiles.Any(p => p.Target == entry.Target && p.Email == entry.Email))
                    throw new InvalidOperationException("Hồ sơ đã thay đổi. Hãy làm mới và chọn lại.");
                var routes = Routes();
                string? primary = WinCredNative.Read(entry.Target);
                var targetProxy = routes.Resolve(entry.Target, primary ?? "", entry.Email);
                bool guarded = targetProxy.Length != 0 || currentProxy.Length != 0;
                if (guarded)
                {
                    await AccountNetwork.RequireProxyAsync(targetProxy, _closing.Token);
                    if (await Task.Run(UserProcesses.HasSharedClient))
                        throw new ProxyFailure("Đóng Antigravity và agy trước khi đổi phiên có proxy. Sau đó dùng Mở phiên để khởi động đúng proxy.");
                }

                // 1. A failed backup always stops the switch. A successful one may already
                // be the requested identity (repairing the current account).
                var token = _closing.Token;
                var saved = await BackupBeforeLeavingAsync(live, null, token);
                bool same = saved != null && string.Equals(saved.Value.Email, entry.Email, StringComparison.OrdinalIgnoreCase);
                if (same) primary = saved!.Value.Profile;

                // 2. Validate the actual target, including the identity returned by Google.
                // A failed proxy or transport check must never try a second route.
                async Task<SessionCheck> VerifyAsync(string blob)
                {
                    if (routes.Resolve(entry.Target, blob, entry.Email) != targetProxy)
                        throw new ProxyFailure("Proxy của bản lưu không khớp. Đã dừng khôi phục.");
                    if (same && blob == primary && targetProxy == currentProxy)
                        return new SessionCheck(SnapshotStatus.Ok, blob, entry.Email);
                    return await _network.For(targetProxy).CheckSessionAsync(entry.Target, blob);
                }
                var (check, recovered) = await _sessions.ResolveAsync(entry.Email, primary, VerifyAsync).WaitAsync(token);
                if (check.CanRetry) throw new SessionExpiredException(check.Status);
                if (check.Status != SnapshotStatus.Ok)
                    throw new InvalidOperationException("Chưa xác minh được với Google. Kiểm tra kết nối rồi thử lại.");
                string targetBlob = live.PrepareForSwitch(check.Blob, entry.Email);

                // 3. Write only to the same entry we backed up, even if migration happened mid-switch.
                if (guarded && await Task.Run(UserProcesses.HasSharedClient))
                    throw new ProxyFailure("Ứng dụng dùng chung phiên vừa mở. Đã dừng đổi tài khoản.");
                token.ThrowIfCancellationRequested();
                var current = LiveCredential.Read();
                if (live.Target != current.Target || live.Blob != current.Blob)
                {
                    ShowErrorStatus("Phiên Antigravity đã thay đổi. Hãy thử lại.");
                    return;
                }
                _sessions.SaveVerified(entry.Email, check.Blob, primary, PreviouslyVerified(entry.Target, primary), recovered);
                if (!WinCredNative.Write(live.Target, live.UserName, targetBlob, out int win32Err))
                {
                    ShowErrorStatus($"Lỗi: Không thể cập nhật phiên Antigravity (Win32={win32Err})");
                    return;
                }

                // 4. Restart language_server so Antigravity picks up the new session
                string userSid = SessionLaunch.WindowsSid();
                foreach (var lsProc in guarded ? Array.Empty<Process>() : Process.GetProcessesByName("language_server"))
                {
                    try
                    {
                        if (UserProcesses.Owns(lsProc, userSid)) lsProc.Kill();
                    }
                    catch { }
                    finally
                    {
                        lsProc.Dispose();
                    }
                }

                ShowOkStatus($"✓ Đã chuyển sang {entry.Email}! Đang nạp lại...");

                // Wait for Antigravity Electron to restart language_server and reconnect
                await Task.Delay(2500);
                await RefreshAllAsync(true);
                if (TxtStatus.Foreground == Brushes.Tomato) return;
                if (_active is { Trusted: true } && _active.Target == live.Target &&
                    string.Equals(_active.Email, entry.Email, StringComparison.OrdinalIgnoreCase))
                    ShowOkStatus(recovered ? $"✓ Đã khôi phục và chuyển sang {entry.Email}." : $"✓ Đang chạy trên {entry.Email}");
                else
                    ShowErrorStatus("Chưa xác nhận được phiên mới. Hãy làm mới để kiểm tra lại.");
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
                TxtStatus.Text = "Đang làm mới quota tất cả tài khoản...";
                TxtStatus.Foreground = Brushes.SkyBlue;
                await RefreshAllAsync(true);
                if (TxtStatus.Foreground == Brushes.SkyBlue)
                {
                    ShowOkStatus($"✓ Đã cập nhật lúc {DateTime.Now:HH:mm:ss}");
                }
            }
            catch (Exception ex)
            {
                ShowErrorStatus($"Lỗi làm mới: {ex.Message}");
            }
            finally
            {
                SetActionBusy(false);
            }
        }

        #endregion

        #region Export

        /// <summary>Format picker for the requested profiles. Null when cancelled.</summary>
        private ExportDialog? AskExportOptions(string subtitle)
        {
            var dlg = new ExportDialog(subtitle) { Owner = this };
            return dlg.ShowDialog() == true ? dlg : null;
        }

        private string? AskSavePath(string defaultName)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Lưu tài khoản dưới dạng JSON",
                Filter = "JSON (*.json)|*.json",
                DefaultExt = ".json",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = defaultName,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            return dlg.ShowDialog(this) == true ? dlg.FileName : null;
        }

        private static string SafeFileName(string text)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string(text.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        }

        private static void WriteJsonFile(string path, string json)
        {
            File.WriteAllText(path, json, new UTF8Encoding(false));
        }

        private bool IsLiveAccount(ProfileEntry entry) =>
            _active != null &&
            ((_active.RefreshToken != null && _active.RefreshToken == entry.RefreshToken) ||
             (_active.Trusted && string.Equals(_active.Email, entry.Email, StringComparison.OrdinalIgnoreCase)));

        private ExportItem ToExportItem(ProfileEntry entry) =>
            new(entry.Email,
                entry.Target,
                WinCredNative.Read(entry.Target) ?? entry.Blob,
                IsLiveAccount(entry),
                _snapshotCache.TryGetValue(entry.Email, out var cached) ? cached.Snapshot.Plan : null);

        private void RunExport(IReadOnlyList<ProfileEntry> entries)
        {
            bool single = entries.Count == 1;
            string subtitle = single ? entries[0].Email : $"{entries.Count} tài khoản đã chọn";
            var options = AskExportOptions(subtitle);
            if (options == null) return;

            var items = entries.Select(ToExportItem).ToList();
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
            string stem = single ? "-" + SafeFileName(entries[0].Email) : string.Empty;

            if (options.Format == ExportFormat.TokenList)
            {
                var (json, count, skipped) = CredentialExport.BuildTokenList(items);
                if (count == 0)
                {
                    ShowErrorStatus("Không có refresh token nào để xuất (" + string.Join(", ", skipped) + ").");
                    return;
                }

                string? listPath = AskSavePath($"antigravity-accounts{stem}-{stamp}.json");
                if (listPath == null) return;

                WriteJsonFile(listPath, json);
                string note = skipped.Count > 0 ? $" — bỏ qua {skipped.Count} tài khoản thiếu refresh token: {string.Join(", ", skipped)}" : string.Empty;
                ShowOkStatus($"✓ Đã xuất {count} tài khoản → {Path.GetFileName(listPath)}{note}");
                return;
            }

            string backupJson = single
                ? CredentialExport.BuildSingleBackup(items[0])
                : CredentialExport.BuildBackup(items);
            string? path = AskSavePath(single
                ? $"antigravity{stem}-{stamp}.json"
                : $"antigravity-credentials-{stamp}.json");
            if (path == null) return;

            WriteJsonFile(path, backupJson);
            ShowOkStatus(items.Count == 1
                ? $"✓ Đã xuất {items[0].Email} → {Path.GetFileName(path)}"
                : $"✓ Đã xuất {items.Count} tài khoản → {Path.GetFileName(path)}");
        }

        private void BtnExportSelected_Click(object sender, RoutedEventArgs e) =>
            ExportProfiles(SelectedProfiles().ToList());

        private void ExportProfiles(IReadOnlyList<ProfileEntry> entries)
        {
            if (_isActionBusy || entries.Count == 0) return;
            SetActionBusy(true);
            try
            {
                RunExport(entries);
            }
            catch (Exception ex)
            {
                ShowErrorStatus($"Lỗi xuất JSON: {ex.Message}");
            }
            finally
            {
                SetActionBusy(false);
            }
        }

        #endregion
    }
}
