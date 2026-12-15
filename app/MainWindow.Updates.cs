using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;

namespace app;

public partial class MainWindow
{
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    private readonly string _updateDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntigravitySwitcher");
    private CancellationTokenSource? _updating;
    private bool _exitAfterCleanup;
    private Version? _offered;
    private Version? _installed;

    private void InitializeUpdates()
    {
        UpdateVersion.Text = $"Switcher v{GitHubUpdater.Current}";
        _updateTimer.Tick += async (_, _) => await AutomaticUpdateAsync();
        Loaded += async (_, _) =>
        {
            if (!GitHubUpdater.CanInstall())
            {
                AutoUpdate.IsEnabled = false;
                UpdateStatus.Text = "Bản chạy từ mã nguồn chỉ hỗ trợ kiểm tra phiên bản.";
                return;
            }
            try
            {
                AutoUpdate.IsChecked = UpdateSettings.Enabled(_updateDirectory);
                _updateTimer.Start();
                await AutomaticUpdateAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AutoUpdate.IsChecked = false;
                UpdateStatus.Text = "Không đọc được tùy chọn. Đã tắt cập nhật tự động.";
            }
        };
        Closing += (_, e) =>
        {
            // Keep the dispatcher alive while the worker removes any partial download.
            if (_updating == null || UpdateProgress.Visibility != Visibility.Visible) return;
            e.Cancel = true;
            _exitAfterCleanup = true;
            UpdateStatus.Text = "Đang dừng tải xuống…";
            _updating.Cancel();
        };
        Closed += (_, _) =>
        {
            _updateTimer.Stop();
            _updating?.Cancel();
        };
    }

    private void BtnUpdates_Click(object sender, RoutedEventArgs e) =>
        UpdatePanel.Visibility = UpdatePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private async void AutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = AutoUpdate.IsChecked == true;
        try
        {
            UpdateSettings.Save(_updateDirectory, enabled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutoUpdate.IsChecked = !enabled;
            UpdateStatus.Text = "Không lưu được tùy chọn cập nhật. Kiểm tra quyền ghi.";
            return;
        }
        if (enabled) await AutomaticUpdateAsync();
        else _updating?.Cancel();
    }

    private Task AutomaticUpdateAsync() =>
        AutoUpdate.IsChecked == true ? UpdateAsync(install: true) : Task.CompletedTask;

    private async void UpdateAction_Click(object sender, RoutedEventArgs e)
    {
        if (_updating != null) { _updating.Cancel(); return; }
        if (_installed != null) { RestartUpdatedApp(); return; }
        await UpdateAsync(install: _offered != null);
    }

    private async Task UpdateAsync(bool install)
    {
        if (_updating != null || _installed != null || _exitAfterCleanup) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _updating = operation;
        var token = operation.Token;
        _offered = null;
        UpdateAction.Content = "Hủy";
        UpdateLabel.Text = "Kiểm tra…";
        UpdateStatus.Foreground = LabelBrush;
        UpdateStatus.Text = "Đang kiểm tra bản ổn định trên GitHub…";
        try
        {
            operation.CancelAfter(TimeSpan.FromSeconds(30));
            var updater = GitHubUpdater.Default;
            var latest = await updater.LatestAsync(token);
            if (latest <= GitHubUpdater.Current)
            {
                UpdateStatus.Text = $"Đang dùng bản mới nhất · Đã kiểm tra lúc {DateTime.Now:HH:mm}.";
                return;
            }
            if (!GitHubUpdater.CanInstall())
            {
                UpdateStatus.Text = $"Có v{latest}. Hãy dùng bản đóng gói Windows x64 để tự cập nhật.";
                return;
            }
            _offered = latest;
            if (!install)
            {
                UpdateStatus.Text = $"Có v{latest}. Bản mới sẽ áp dụng vào lần mở tiếp theo.";
                return;
            }

            UpdateLabel.Text = "Đang tải…";
            UpdateStatus.Text = $"Đang tải v{latest} và kiểm tra SHA-256…";
            UpdateProgress.Value = 0;
            UpdateProgress.Visibility = Visibility.Visible;
            var progress = new Progress<int>(percent =>
            {
                if (_updating != operation) return;
                UpdateProgress.Value = percent;
                UpdateLabel.Text = percent < 100 ? $"Đang tải {percent}%" : "Xác minh…";
            });
            operation.CancelAfter(TimeSpan.FromMinutes(15));
            await Task.Run(() => updater.InstallAsync(latest, Environment.ProcessPath!, progress, token), token);
            _installed = latest;
            UpdateStatus.Foreground = GoodBrush;
            UpdateStatus.Text = $"Đã cài v{latest}. Có thể tiếp tục làm việc và dùng bản mới vào lần mở sau.";
        }
        catch (OperationCanceledException)
        {
            UpdateStatus.Text = "Đã hủy hoặc hết thời gian cập nhật. Có thể thử lại.";
        }
        catch (Exception ex)
        {
            UpdateStatus.Foreground = WarnBrush;
            UpdateStatus.Text = ex switch
            {
                HttpRequestException => "Chưa tải được bản phát hành từ GitHub. Hãy thử lại sau.",
                InvalidDataException or BadImageFormatException => "Không xác minh được bản phát hành. Đã dừng cập nhật.",
                UnauthorizedAccessException or IOException => "Không ghi được bản mới. Kiểm tra quyền ghi, dung lượng và các phiên Switcher khác.",
                _ => "Cập nhật chưa hoàn tất. Hãy thử lại sau."
            };
        }
        finally
        {
            _updating = null;
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateAction.Content = _installed != null ? "Mở lại" : _offered != null ? "Tải và cài" : "Kiểm tra";
            UpdateLabel.Text = _installed != null ? "Đã cập nhật" : _offered != null ? $"Có v{_offered}" : "Cập nhật";
            BtnUpdates.Foreground = _installed != null ? GoodBrush : _offered != null ? WarnBrush : UpdateVersion.Foreground;
            BtnUpdates.ToolTip = UpdateStatus.Text;
            if (_exitAfterCleanup) _ = Dispatcher.InvokeAsync(Close);
        }
    }

    private void RestartUpdatedApp()
    {
        if (ProxyRelay.HasActiveRelays)
        {
            UpdateStatus.Text = "Switcher đang giữ proxy cho các phiên riêng. Hãy đóng các phiên đó rồi tự thoát và mở lại Switcher.";
            return;
        }
        if (_isActionBusy || _pendingProxyTests.Count > 0 || _refreshLock.CurrentCount == 0)
        {
            UpdateStatus.Text = "Đợi tác vụ hiện tại hoàn tất rồi nhấn Mở lại.";
            return;
        }
        try
        {
            string path = Environment.ProcessPath!;
            if (GitHubUpdater.ReadVersion(path) != _installed) throw new InvalidDataException();
            using var next = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
            if (next == null) throw new InvalidOperationException();
            Close();
        }
        catch (Exception)
        {
            UpdateStatus.Text = "Không mở được bản mới. Hãy kiểm tra tệp Switcher trước khi thoát.";
        }
    }
}

internal static class UpdateSettings
{
    private const string Disabled = "auto-update.off";

    internal static bool Enabled(string directory)
    {
        try { _ = File.GetAttributes(Path.Combine(directory, Disabled)); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    internal static void Save(string directory, bool enabled)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Disabled);
        if (enabled) File.Delete(path);
        else File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read).Dispose();
    }
}
