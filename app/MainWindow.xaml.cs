using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        private const string ActiveTarget = GoogleAccountService.ActiveCredentialTarget;
        private const string ProfilePrefix = GoogleAccountService.ProfileTargetPrefix;
        private const string CredUser = GoogleAccountService.CredentialUserName;
        private const string UnverifiedActiveKey = "\u0001live-session";
        private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromMinutes(15);

        private static readonly Brush GoodBrush = BrushFromHex("#34D399");
        private static readonly Brush WarnBrush = BrushFromHex("#F59E0B");
        private static readonly Brush BadBrush = BrushFromHex("#EF4444");
        private static readonly Brush MutedBrush = BrushFromHex("#64748B");
        private static readonly Brush LabelBrush = BrushFromHex("#94A3B8");
        private static readonly Brush SubtleBrush = BrushFromHex("#8E9CB2");

        private readonly GoogleAccountService _google = new();
        private readonly ConcurrentDictionary<string, (AccountSnapshot Snapshot, DateTime FetchedAt)> _snapshotCache = new(StringComparer.OrdinalIgnoreCase);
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
        private sealed record ProfileEntry(string Target, string Blob, string Email, bool Verified, string? RefreshToken);

        /// <summary>The live Antigravity session. Trusted = email confirmed by Google or by an identical saved session.</summary>
        private sealed record ActiveSession(string Blob, string? Email, bool Trusted, string? RefreshToken);

        private sealed class CardView
        {
            public required ProfileEntry Entry { get; init; }
            public required TextBlock GeminiLine { get; init; }
            public required TextBlock ThirdPartyLine { get; init; }
            public required TextBlock ResetLine { get; init; }
            public required Border PlanChip { get; init; }
            public required TextBlock PlanText { get; init; }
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
            BtnAddCurrent.IsEnabled = !busy;
            BtnRefresh.IsEnabled = !busy;
            BtnExportAll.IsEnabled = !busy;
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

            var procs = Process.GetProcessesByName("language_server");
            int[] processIds = procs.Select(proc => proc.Id).ToArray();
            try
            {
                foreach (var proc in procs)
                {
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
                processIds,
                _cachedEndpoint ?? GoogleAccountService.DefaultEndpoint,
                _cachedUserAgent ?? GoogleAccountService.DefaultUserAgent);
        }

        #endregion

        #region Refresh pipeline

        private async Task RefreshAllAsync(bool forceQuota)
        {
            if (!forceQuota && _refreshLock.CurrentCount == 0)
            {
                return;
            }

            await _refreshLock.WaitAsync();
            try
            {
                var core = await Task.Run(GetCoreInfo);

                // 1. Live session + saved slots
                string? activeBlob = WinCredNative.Read(ActiveTarget);
                if (string.IsNullOrEmpty(activeBlob)) activeBlob = null;

                var slots = WinCredNative.ListTargets(ProfilePrefix)
                    .Select(t => (Target: t, Blob: WinCredNative.Read(t)))
                    .Where(s => !string.IsNullOrEmpty(s.Blob))
                    .Select(s => (s.Target, Blob: s.Blob!))
                    .ToList();

                // 2. Ask Google who each session really belongs to (network only once per session per app run)
                var activeEmailTask = activeBlob != null
                    ? _google.VerifyEmailAsync(ActiveTarget, activeBlob)
                    : Task.FromResult<string?>(null);
                var slotEmailTasks = slots.Select(s => _google.VerifyEmailAsync(s.Target, s.Blob)).ToList();
                await Task.WhenAll(slotEmailTasks.Append(activeEmailTask));

                // 3. Profile entries; slots whose name doesn't match the account inside get repaired
                var verifiedByTarget = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < slots.Count; i++)
                {
                    verifiedByTarget[slots[i].Target] = slotEmailTasks[i].Result;
                }

                var notes = new List<string>();
                var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var profiles = new List<ProfileEntry>();
                for (int i = 0; i < slots.Count; i++)
                {
                    string target = slots[i].Target;
                    if (handled.Contains(target)) continue;

                    // Re-read: verification may have refreshed and persisted new tokens.
                    string blob = WinCredNative.Read(target) ?? slots[i].Blob;
                    string? verified = slotEmailTasks[i].Result;
                    if (verified != null)
                    {
                        bool merged;
                        (target, blob, merged) = RepairSlot(target, blob, verified, verifiedByTarget, notes);
                        if (merged || handled.Contains(target)) continue;
                    }

                    handled.Add(target);
                    var tokens = GoogleAccountService.ParseBlob(blob);
                    string email = verified ?? tokens.StoredEmail ?? GoogleAccountService.EmailFromTarget(target) ?? "Unknown";
                    profiles.Add(new ProfileEntry(target, blob, email, verified != null, tokens.RefreshToken));
                }

                // 4. Live session identity: Google's answer, else a verified slot holding the same refresh token.
                ActiveSession? active = null;
                if (activeBlob != null)
                {
                    var t = GoogleAccountService.ParseBlob(activeBlob);
                    string? email = activeEmailTask.Result
                        ?? profiles.FirstOrDefault(p => p.Verified && p.RefreshToken != null && p.RefreshToken == t.RefreshToken)?.Email;
                    bool trusted = email != null;
                    email ??= t.StoredEmail; // last resort only: may be stale after Antigravity signs into another account
                    active = new ActiveSession(activeBlob, email, trusted, t.RefreshToken);

                    if (trusted)
                    {
                        profiles = SyncLiveSessionIntoSlot(active, profiles);
                    }
                }

                _profiles = profiles;
                _active = active;

                RenderActiveHeader(active);
                var cards = RenderProfileCards(profiles, active);
                if (notes.Count > 0)
                {
                    TxtStatus.Text = "🛠 Đã " + string.Join("; ", notes);
                    TxtStatus.Foreground = Brushes.Gold;
                }

                // 5. Quota + plan, one fetch per account (the live session has the freshest tokens)
                string? activeKey = active == null ? null : (active.Trusted && active.Email != null ? active.Email : UnverifiedActiveKey);
                var sources = new Dictionary<string, (string Target, string Blob)>(StringComparer.OrdinalIgnoreCase);
                if (active != null && activeKey != null)
                {
                    sources[activeKey] = (ActiveTarget, active.Blob);
                }
                foreach (var p in profiles)
                {
                    sources.TryAdd(p.Email, (p.Target, p.Blob));
                }

                if (active == null)
                {
                    RenderActivePanel(null, false, "Chưa có session");
                }

                await Task.WhenAll(sources.Select(async kv =>
                {
                    var (result, stale) = await GetSnapshotAsync(kv.Key, kv.Value.Target, kv.Value.Blob, core, forceQuota);
                    ApplySnapshot(kv.Key, result, stale, cards, activeKey, core);
                }));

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
                WinCredNative.Delete(target);
                notes.Add($"gộp slot trùng {wrongName} → {verifiedEmail}");
                return (correctTarget, blob, true);
            }

            string movedBlob = GoogleAccountService.WithEmail(blob, verifiedEmail);
            if (!WinCredNative.Write(correctTarget, CredUser, movedBlob))
            {
                return (target, blob, false);
            }

            WinCredNative.Delete(target);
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
                         (live.RefreshToken != saved.RefreshToken ||
                          (live.AccessToken != saved.AccessToken && (live.ExpiryUtc ?? DateTime.MinValue) > (saved.ExpiryUtc ?? DateTime.MinValue)));
            if (!newer) return profiles;

            string synced = GoogleAccountService.WithEmail(active.Blob, active.Email);
            if (WinCredNative.Write(slot.Target, CredUser, synced))
            {
                profiles[idx] = slot with { Blob = synced, RefreshToken = live.RefreshToken };
            }
            return profiles;
        }

        private async Task<(SnapshotResult Result, bool Stale)> GetSnapshotAsync(string key, string target, string blob, CoreInfo core, bool force)
        {
            if (!force && _snapshotCache.TryGetValue(key, out var cached) && DateTime.Now - cached.FetchedAt < SnapshotCacheTtl)
            {
                return (new SnapshotResult(SnapshotStatus.Ok, cached.Snapshot), false);
            }

            var cloudTask = _google.FetchSnapshotAsync(target, blob, core.Endpoint, core.UserAgent);
            bool verifiedActive = target == ActiveTarget && key != UnverifiedActiveKey;
            var local = verifiedActive
                ? await AntigravityQuotaService.TryFetchAsync(core.ProcessIds, key)
                : null;
            var result = await cloudTask;
            if (verifiedActive && !QuotaParser.HasReportedWeekly(local?.Gemini) &&
                !QuotaParser.HasReportedWeekly(result.Snapshot?.Gemini))
            {
                var cli = await AntigravityCliQuotaService.TryFetchAsync(blob);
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
                _snapshotCache[key] = (result.Snapshot, DateTime.Now);
                return (result, false);
            }

            if (result.Status == SnapshotStatus.Failed && _snapshotCache.TryGetValue(key, out cached))
            {
                return (new SnapshotResult(SnapshotStatus.Ok, cached.Snapshot), true);
            }
            return (result, false);
        }

        private void ApplySnapshot(string key, SnapshotResult result, bool stale, List<CardView> cards, string? activeKey, CoreInfo core)
        {
            foreach (var card in cards.Where(c => string.Equals(c.Entry.Email, key, StringComparison.OrdinalIgnoreCase)))
            {
                RenderCard(card, result, stale);
            }

            if (activeKey != null && string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase))
            {
                string? message = result.Status switch
                {
                    SnapshotStatus.NeedsLogin => "Phiên hết hạn — đăng nhập lại",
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

        private void RenderActiveHeader(ActiveSession? active)
        {
            if (active?.Email is { } email)
            {
                TxtActiveEmail.Text = email;
                TxtActiveEmail.ToolTip = active.Trusted ? null : "Chưa xác minh được với Google — email lấy từ session, có thể đã cũ";
                TxtAvatarLetter.Text = GetAvatarBadge(email, true).label;
                ActiveDot.Background = active.Trusted ? GoodBrush : WarnBrush;
            }
            else
            {
                TxtActiveEmail.Text = active == null ? "Chưa có session" : "Không xác định được tài khoản";
                TxtActiveEmail.ToolTip = null;
                TxtAvatarLetter.Text = "?";
                ActiveDot.Background = active == null ? MutedBrush : WarnBrush;
            }

            if (active == null)
            {
                ActivePlanChip.Visibility = Visibility.Collapsed;
            }
        }

        private void RenderActivePanel(AccountSnapshot? snapshot, bool stale, string? message)
        {
            RenderGauge(TxtGemWPct, PbGemW, TxtGemWReset, snapshot?.Gemini?.Weekly, weekly: true, message, stale);
            RenderGauge(TxtGem5Pct, PbGem5, TxtGem5Reset, snapshot?.Gemini?.FiveHour, weekly: false, message, stale);
            RenderGauge(TxtTpWPct, PbTpW, TxtTpWReset, snapshot?.ThirdParty?.Weekly, weekly: true, message, stale);
            RenderGauge(TxtTp5Pct, PbTp5, TxtTp5Reset, snapshot?.ThirdParty?.FiveHour, weekly: false, message, stale);
        }

        private static void RenderGauge(TextBlock pctText, ProgressBar bar, TextBlock resetText, QuotaWindow? window, bool weekly, string? message, bool stale)
        {
            resetText.ToolTip = null;
            resetText.Foreground = MutedBrush;

            if (window is not { } w)
            {
                pctText.Text = "--";
                pctText.Foreground = MutedBrush;
                bar.Value = 0;
                resetText.Text = message ?? "Không có dữ liệu";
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
                text = $"Reset {FormatCountdown(reset - DateTime.Now)} · {at}";
            }
            else
            {
                text = w.Percent >= 99.95 ? "Đầy 100%" : "Reset: --";
            }

            resetText.Text = stale ? text + " (cũ)" : text;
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
            return parts.Count == 0 ? "✓ Hạn mức đang đầy" : "⏳ " + string.Join(" • ", parts);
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

        private static void RenderCard(CardView card, SnapshotResult result, bool stale)
        {
            card.ThirdPartyLine.Visibility = Visibility.Visible;
            card.ResetLine.Foreground = SubtleBrush;

            switch (result.Status)
            {
                case SnapshotStatus.NeedsLogin:
                    card.GeminiLine.Inlines.Clear();
                    card.GeminiLine.Inlines.Add(new Run("Phiên hết hạn — cần đăng nhập lại tài khoản này") { Foreground = WarnBrush });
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

        private List<CardView> RenderProfileCards(List<ProfileEntry> profiles, ActiveSession? active)
        {
            TxtProfileCount.Text = $"DANH SÁCH TÀI KHOẢN ({profiles.Count})";
            ProfilesContainer.Children.Clear();
            var cards = new List<CardView>();

            if (profiles.Count == 0)
            {
                ProfilesContainer.Children.Add(new Border
                {
                    Background = BrushFromHex("#151A26"),
                    CornerRadius = new CornerRadius(10),
                    BorderBrush = BrushFromHex("#20FFFFFF"),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(14),
                    Margin = new Thickness(0, 4, 0, 4),
                    Child = new TextBlock
                    {
                        Text = "Chưa có tài khoản nào được lưu.\nBấm '➕ Lưu tài khoản' ở trên để thêm phiên hiện tại vào danh sách!",
                        Foreground = LabelBrush,
                        FontSize = 11,
                        TextAlignment = TextAlignment.Center
                    }
                });
                return cards;
            }

            foreach (var entry in profiles)
            {
                bool isActive = active != null &&
                                ((active.RefreshToken != null && active.RefreshToken == entry.RefreshToken) ||
                                 (active.Trusted && string.Equals(active.Email, entry.Email, StringComparison.OrdinalIgnoreCase)));
                cards.Add(BuildCard(entry, isActive));
            }
            return cards;
        }

        private CardView BuildCard(ProfileEntry entry, bool isActive)
        {
            var card = new Border
            {
                Background = BrushFromHex(isActive ? "#1A2B23" : "#181D2B"),
                CornerRadius = new CornerRadius(10),
                BorderBrush = BrushFromHex(isActive ? "#10B981" : "#25FFFFFF"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 8, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34, GridUnitType.Pixel) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Avatar badge
            var badgeStyle = GetAvatarBadge(entry.Email, isActive);
            var letterBorder = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = badgeStyle.bg,
                BorderBrush = badgeStyle.border,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Top,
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

            // Email + plan chip, then Gemini line, Claude/GPT line, reset timeline
            var infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock
            {
                Text = entry.Email,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = entry.Verified ? Brushes.White : BrushFromHex("#FCD34D"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 165,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = entry.Verified ? entry.Email : $"{entry.Email}\nChưa xác minh được với Google (mạng lỗi hoặc phiên hết hạn)."
            });
            var planText = new TextBlock { FontSize = 8.5, FontWeight = FontWeights.Bold };
            var planChip = new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4, 0, 4, 1),
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Child = planText
            };
            titleRow.Children.Add(planChip);
            infoPanel.Children.Add(titleRow);

            var geminiLine = new TextBlock { FontSize = 10, Margin = new Thickness(0, 2, 0, 0) };
            geminiLine.Inlines.Add(new Run("Đang kiểm tra...") { Foreground = LabelBrush });
            var thirdPartyLine = new TextBlock { FontSize = 10, Margin = new Thickness(0, 1, 0, 0), Visibility = Visibility.Collapsed };
            var resetLine = new TextBlock { FontSize = 9.5, Foreground = SubtleBrush, Margin = new Thickness(0, 1, 0, 0), TextWrapping = TextWrapping.Wrap };
            infoPanel.Children.Add(geminiLine);
            infoPanel.Children.Add(thirdPartyLine);
            infoPanel.Children.Add(resetLine);

            Grid.SetColumn(infoPanel, 1);
            grid.Children.Add(infoPanel);

            // Active badge or Switch button
            if (isActive)
            {
                var badge = new Border
                {
                    Background = BrushFromHex("#13362B"),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 4, 7, 4),
                    Margin = new Thickness(4, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "● ĐANG DÙNG",
                        FontSize = 9.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = GoodBrush
                    }
                };
                Grid.SetColumn(badge, 2);
                grid.Children.Add(badge);
            }
            else
            {
                var switchBtn = new Button
                {
                    Content = "⇄ Đổi sang",
                    Style = (Style)FindResource("AccentButton"),
                    Height = 28,
                    Padding = new Thickness(9, 2, 9, 2),
                    FontSize = 11,
                    Margin = new Thickness(4, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                switchBtn.Click += async (s, e) =>
                {
                    if (_isActionBusy) return;
                    try
                    {
                        await SwitchToAccountAsync(entry);
                    }
                    catch (Exception ex)
                    {
                        ShowErrorStatus($"Lỗi đổi tài khoản: {ex.Message}");
                    }
                };
                Grid.SetColumn(switchBtn, 2);
                grid.Children.Add(switchBtn);
            }

            // Export JSON button
            var exportBtn = new Button
            {
                Content = "⤓",
                ToolTip = "Xuất credential JSON của tài khoản này",
                Style = (Style)FindResource("WindowCtrlButton"),
                Width = 24,
                Height = 24,
                FontSize = 12,
                Foreground = LabelBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            exportBtn.Click += (s, e) =>
            {
                if (_isActionBusy) return;
                try
                {
                    ExportSingle(entry);
                }
                catch (Exception ex)
                {
                    ShowErrorStatus($"Lỗi xuất JSON: {ex.Message}");
                }
            };
            Grid.SetColumn(exportBtn, 3);
            grid.Children.Add(exportBtn);

            // Delete button
            var delBtn = new Button
            {
                Content = "✕",
                ToolTip = "Xóa tài khoản này khỏi danh sách",
                Style = (Style)FindResource("WindowCtrlButton"),
                Width = 24,
                Height = 24,
                FontSize = 11,
                Foreground = LabelBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            delBtn.Click += async (s, e) =>
            {
                if (_isActionBusy) return;
                var answer = MessageBox.Show(this,
                    $"Xóa {entry.Email} khỏi danh sách?\nToken đã lưu của tài khoản này sẽ bị xóa khỏi Windows Credential Manager (phiên Antigravity đang chạy không bị ảnh hưởng).",
                    "Xóa tài khoản", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) return;

                SetActionBusy(true);
                try
                {
                    WinCredNative.Delete(entry.Target);
                    _snapshotCache.TryRemove(entry.Email, out _);
                    TxtStatus.Text = $"Đã xóa {entry.Email}";
                    TxtStatus.Foreground = Brushes.Salmon;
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
            Grid.SetColumn(delBtn, 4);
            grid.Children.Add(delBtn);

            card.Child = grid;
            ProfilesContainer.Children.Add(card);

            return new CardView
            {
                Entry = entry,
                GeminiLine = geminiLine,
                ThirdPartyLine = thirdPartyLine,
                ResetLine = resetLine,
                PlanChip = planChip,
                PlanText = planText
            };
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

        private async void BtnAddCurrent_Click(object sender, RoutedEventArgs e)
        {
            if (_isActionBusy) return;
            SetActionBusy(true);
            try
            {
                string? cur = WinCredNative.Read(ActiveTarget);
                if (string.IsNullOrEmpty(cur))
                {
                    ShowErrorStatus("Lỗi: Không tìm thấy session đăng nhập hiện tại!");
                    return;
                }

                TxtStatus.Text = "Đang xác minh tài khoản với Google...";
                TxtStatus.Foreground = Brushes.SkyBlue;

                // Always ask Google: the email stored in the live session can be stale.
                string? email = await _google.VerifyEmailAsync(ActiveTarget, cur);
                if (email == null)
                {
                    ShowErrorStatus("Lỗi: Không xác minh được tài khoản với Google (kiểm tra mạng hoặc đăng nhập lại Antigravity).");
                    return;
                }

                string targetName = GoogleAccountService.ProfileTargetFor(email);
                if (WinCredNative.Write(targetName, CredUser, GoogleAccountService.WithEmail(cur, email), out int win32Err))
                {
                    ShowOkStatus($"✓ Đã lưu tài khoản {email} vào danh sách!");
                    await RefreshAllAsync(true);
                }
                else
                {
                    ShowErrorStatus($"Lỗi: Không thể ghi vào Windows Credential (Win32={win32Err})");
                }
            }
            catch (Exception ex)
            {
                ShowErrorStatus($"Lỗi lưu tài khoản: {ex.Message}");
            }
            finally
            {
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

                // 1. Back up the live session into its own slot first. Only when Google (or an identical saved
                //    session) confirms whose it is, so a stale email can never overwrite another account's slot.
                string? curBlob = WinCredNative.Read(ActiveTarget);
                if (!string.IsNullOrEmpty(curBlob))
                {
                    string? curRt = GoogleAccountService.ParseBlob(curBlob).RefreshToken;
                    string? curEmail = await _google.VerifyEmailAsync(ActiveTarget, curBlob)
                        ?? _profiles.FirstOrDefault(p => p.Verified && curRt != null && p.RefreshToken == curRt)?.Email;
                    if (curEmail != null && !curEmail.Equals(entry.Email, StringComparison.OrdinalIgnoreCase))
                    {
                        WinCredNative.Write(GoogleAccountService.ProfileTargetFor(curEmail), CredUser, GoogleAccountService.WithEmail(curBlob, curEmail), out _);
                    }
                }

                // 2. Target slot with a fresh access token
                string? targetBlob = WinCredNative.Read(entry.Target);
                if (string.IsNullOrEmpty(targetBlob))
                {
                    ShowErrorStatus("Lỗi: Không tìm thấy profile đích!");
                    return;
                }

                var (accessToken, freshBlob, needsLogin) = await _google.GetAccessTokenAsync(entry.Target, targetBlob);
                if (accessToken == null && needsLogin)
                {
                    ShowErrorStatus($"Phiên của {entry.Email} đã hết hạn — đăng nhập lại tài khoản này trong Antigravity rồi bấm Lưu.");
                    return;
                }
                targetBlob = GoogleAccountService.WithEmail(freshBlob, entry.Email);

                // 3. Make it the live Antigravity session
                if (!WinCredNative.Write(ActiveTarget, CredUser, targetBlob, out int win32Err))
                {
                    ShowErrorStatus($"Lỗi: Không thể cập nhật session gemini:antigravity (Win32={win32Err})");
                    return;
                }

                // 4. Restart language_server so Antigravity picks up the new session
                foreach (var lsProc in Process.GetProcessesByName("language_server"))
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

                ShowOkStatus($"✓ Đã chuyển sang {entry.Email}! Đang nạp lại...");

                // Wait for Antigravity Electron to restart language_server and reconnect
                await Task.Delay(2500);
                await RefreshAllAsync(true);
                ShowOkStatus($"✓ Đang chạy trên {entry.Email}");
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

        /// <summary>Format picker (backup vs email/refresh_token/proxy_url list). Null when cancelled.</summary>
        private ExportDialog? AskExportOptions(string subtitle)
        {
            var dlg = new ExportDialog(subtitle) { Owner = this };
            return dlg.ShowDialog() == true ? dlg : null;
        }

        private string? AskSavePath(string defaultName)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Lưu credential JSON",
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

        /// <summary>Asks for the format and the file, then writes it. <paramref name="nameStem"/> is the email or null for "all".</summary>
        private void RunExport(IReadOnlyList<ExportItem> items, string? nameStem)
        {
            if (items.Count == 0)
            {
                ShowErrorStatus("Chưa có tài khoản nào để xuất.");
                return;
            }

            string subtitle = items.Count == 1 ? items[0].Email : $"{items.Count} tài khoản";
            var options = AskExportOptions(subtitle);
            if (options == null) return;

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
            string stem = nameStem == null ? string.Empty : "-" + SafeFileName(nameStem);

            if (options.Format == ExportFormat.TokenList)
            {
                var (json, count, skipped) = CredentialExport.BuildTokenList(items, options.ProxyUrl);
                if (count == 0)
                {
                    ShowErrorStatus("Không có refresh token nào để xuất (" + string.Join(", ", skipped) + ").");
                    return;
                }

                string? listPath = AskSavePath($"antigravity-accounts{stem}-{stamp}.json");
                if (listPath == null) return;

                WriteJsonFile(listPath, json);
                string note = skipped.Count > 0 ? $" — bỏ qua {skipped.Count} tài khoản thiếu refresh token: {string.Join(", ", skipped)}" : string.Empty;
                string proxyNote = string.IsNullOrEmpty(options.ProxyUrl) ? "proxy trống" : "proxy " + options.ProxyUrl;
                ShowOkStatus($"✓ Đã xuất {count} tài khoản ({proxyNote}) → {Path.GetFileName(listPath)}{note}");
                return;
            }

            string backupJson = nameStem != null && items.Count == 1
                ? CredentialExport.BuildSingleBackup(items[0])
                : CredentialExport.BuildBackup(items);
            string? path = AskSavePath(nameStem != null
                ? $"antigravity{stem}-{stamp}.json"
                : $"antigravity-credentials-{stamp}.json");
            if (path == null) return;

            WriteJsonFile(path, backupJson);
            ShowOkStatus(items.Count == 1
                ? $"✓ Đã xuất {items[0].Email} → {Path.GetFileName(path)}"
                : $"✓ Đã xuất {items.Count} tài khoản → {Path.GetFileName(path)}");
        }

        /// <summary>Exports one account (card ⤓ button).</summary>
        private void ExportSingle(ProfileEntry entry)
        {
            RunExport(new[] { ToExportItem(entry) }, entry.Email);
        }

        private void BtnExportAll_Click(object sender, RoutedEventArgs e)
        {
            if (_isActionBusy) return;
            try
            {
                var items = _profiles.Select(ToExportItem).ToList();

                // Include the live session too when it has not been saved yet.
                if (_active is { Trusted: true, Email: { } liveEmail } live &&
                    !items.Any(i => string.Equals(i.Email, liveEmail, StringComparison.OrdinalIgnoreCase)))
                {
                    PlanInfo? plan = _snapshotCache.TryGetValue(liveEmail, out var cached) ? cached.Snapshot.Plan : null;
                    items.Add(new ExportItem(liveEmail, ActiveTarget, live.Blob, true, plan));
                }

                RunExport(items, null);
            }
            catch (Exception ex)
            {
                ShowErrorStatus($"Lỗi xuất JSON: {ex.Message}");
            }
        }

        #endregion
    }
}
