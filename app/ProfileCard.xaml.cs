using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace app;

internal partial class ProfileCard : UserControl
{
    private bool _compact;

    public ProfileCard()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) ArrangeDetails();
        };
    }

    public void SetCompact(bool compact)
    {
        _compact = compact;
        Frame.Padding = compact ? new Thickness(12, 5, 9, 5) : new Thickness(12, 10, 9, 10);
        Margin = new Thickness(0, 0, 0, compact ? 3 : 6);
        EditButton.Margin = new Thickness(0, compact ? 1 : 5, 0, 0);
        QuotaLines.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        GeminiLine.Margin = new Thickness(0, 0, compact ? 12 : 0, 0);
        ArrangeDetails();
    }

    private void ArrangeDetails()
    {
        SessionLabel.Visibility = ActualWidth >= 850 ? Visibility.Visible : Visibility.Collapsed;
        ModelTestLabel.Text = ActualWidth >= 850 ? "Test model" : "Test";
        bool separate = _compact && ActualWidth >= 1100;
        if (separate == (WideDetails.Child != null)) return;
        if (separate)
        {
            AccountInfo.Children.Remove(DetailsPanel);
            DetailsColumn.Width = new GridLength(9, GridUnitType.Star);
            WideDetails.Child = DetailsPanel;
        }
        else
        {
            WideDetails.Child = null;
            DetailsColumn.Width = new GridLength(0);
            AccountInfo.Children.Add(DetailsPanel);
        }
    }

    public void SetDetails(ProfileDetails details, bool checkingProxy = false)
    {
        TagName.Text = details.TagLabel;
        CreatedOn.Text = "·  " + (details.Estimated ? "≈ " : "") + details.DateLabel;
        string hint = details.Estimated ? "Ngày ước tính từ lần ghi hồ sơ gần nhất" : "Ngày tạo hồ sơ";
        EditButton.ToolTip = $"{details.TagLabel}\n{hint} · {details.DateLabel}\nSửa nhóm, ngày tạo và ghi chú";
        FavoriteButton.Content = details.Favorite ? "★" : "☆";
        FavoriteButton.Foreground = details.Favorite ? Brushes.Gold : Brushes.LightSlateGray;
        FavoriteButton.ToolTip = details.Favorite ? "Bỏ dấu sao" : "Đánh dấu sao để ưu tiên tài khoản";
        System.Windows.Automation.AutomationProperties.SetName(FavoriteButton, (string)FavoriteButton.ToolTip);
        NoteLine.Visibility = details.Note == null ? Visibility.Collapsed : Visibility.Visible;
        NoteLine.Text = details.Note ?? "";
        NoteLine.ToolTip = details.Note;
        ShowProxy(details, checkingProxy);

        var test = details.LastTest;
        TestSummary.Visibility = test == null ? Visibility.Collapsed : Visibility.Visible;
        TestErrorBadge.Visibility = details.HasTestError ? Visibility.Visible : Visibility.Collapsed;
        if (test == null) return;
        string prefix = details.HasTestError ? "" : "✓ Test OK  ·  ";
        TestLine.Foreground = details.HasTestError ? Brushes.LightSalmon : Brushes.MediumAquamarine;
        TestLine.Text = $"{prefix}{test.TestedAt.LocalDateTime:dd/MM HH:mm}  ·  {test.Model}";
        TestSummary.ToolTip = DescribeTest(test);
    }

    private void ShowProxy(ProfileDetails details, bool checking)
    {
        bool configured = !string.IsNullOrWhiteSpace(details.Session?.Proxy);
        ProxyStrip.Visibility = ProxyDot.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        SessionButton.ToolTip = configured ? "Mở phiên · Sửa proxy" : "Mở phiên · Trình duyệt, OAuth, CLI, Antigravity và proxy";
        ProxyAddress.Text = ProxyStatus.Text = "";
        ProxyAddress.ToolTip = ProxyStatus.ToolTip = null;
        ProxyTestButton.IsEnabled = configured && !checking;
        if (!configured) return;
        try
        {
            // A manually edited catalog may contain a URL with credentials. Never display it.
            ProxyAddress.Text = SessionLaunch.NormalizeProxy(details.Session?.Proxy);
            if (details.Session?.ProxyAuthId != null) ProxyAddress.Text += "  ·  Có xác thực";
            ProxyAddress.ToolTip = ProxyAddress.Text;
        }
        catch (InvalidOperationException)
        {
            ProxyAddress.Text = "Proxy không hợp lệ · Sửa trong Mở phiên";
            ProxyTestButton.IsEnabled = false;
            return;
        }
        ProxyStatus.Foreground = Brushes.LightSlateGray;
        if (checking || details.LastProxyTest == null)
        {
            ProxyStatus.Text = checking ? "Đang thử kết nối…" : "Chưa kiểm tra";
            return;
        }
        var result = details.LastProxyTest;
        ProxyStatus.Foreground = result.Success ? Brushes.MediumAquamarine : Brushes.LightSalmon;
        ProxyStatus.Text = $"{result.Label()}  ·  {result.DurationMs} ms  ·  {result.TestedAt.LocalDateTime:dd/MM HH:mm}";
        ProxyStatus.ToolTip = $"{result.Description()}\n{result.TestedAt.LocalDateTime:dd/MM/yyyy HH:mm:ss}  ·  {result.DurationMs} ms";
    }

    internal static string DescribeTest(ModelTestResult test) =>
        $"{test.Model}  ·  {test.TestedAt.LocalDateTime:dd/MM/yyyy HH:mm:ss}  ·  {test.DurationMs / 1000.0:0.##} s\n" +
        (test.Error ?? "Model đã trả lời “OK”.");
}
