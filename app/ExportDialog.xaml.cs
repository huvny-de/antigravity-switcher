using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace app
{
    public enum ExportFormat
    {
        /// <summary>The full Antigravity credential blob(s), for restoring later.</summary>
        Backup,

        /// <summary><c>[{"email","refresh_token","proxy_url"}]</c> for tools that import account lists.</summary>
        TokenList
    }

    /// <summary>Asks how to export: format, plus an optional proxy_url for the token-list format.</summary>
    public partial class ExportDialog : Window
    {
        private static readonly string[] AllowedProxySchemes = { "socks5", "socks5h", "socks4", "socks4a", "http", "https" };

        // Remembered for the rest of the app session.
        private static ExportFormat _lastFormat = ExportFormat.Backup;
        private static string _lastProxy = string.Empty;

        public ExportFormat Format { get; private set; }

        public string ProxyUrl { get; private set; } = string.Empty;

        public ExportDialog(string subtitle)
        {
            InitializeComponent();
            TxtSubtitle.Text = subtitle;
            RbBackup.IsChecked = _lastFormat == ExportFormat.Backup;
            RbTokenList.IsChecked = _lastFormat == ExportFormat.TokenList;
            TxtProxy.Text = _lastProxy;

            RbBackup.Checked += (_, _) => UpdateProxyState();
            RbTokenList.Checked += (_, _) => UpdateProxyState();
            UpdateProxyState();
        }

        /// <summary>Empty is allowed; otherwise scheme://[user:pass@]host[:port] with a known proxy scheme.</summary>
        public static bool IsValidProxyUrl(string proxy, out string? error)
        {
            error = null;
            if (string.IsNullOrEmpty(proxy)) return true;

            if (!Uri.TryCreate(proxy, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            {
                error = "proxy_url không hợp lệ. Ví dụ: socks5://192.0.2.10:1080";
                return false;
            }

            if (!AllowedProxySchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase))
            {
                error = $"Scheme \"{uri.Scheme}\" không hỗ trợ. Dùng: {string.Join(", ", AllowedProxySchemes)}.";
                return false;
            }

            if (uri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase) && uri.Port <= 0)
            {
                error = "Proxy SOCKS cần có cổng, ví dụ socks5://host:1080";
                return false;
            }

            return true;
        }

        private void UpdateProxyState()
        {
            bool enabled = RbTokenList.IsChecked == true;
            ProxyPanel.IsEnabled = enabled;
            ProxyPanel.Opacity = enabled ? 1.0 : 0.45;
            if (!enabled)
            {
                TxtProxyError.Visibility = Visibility.Collapsed;
            }
        }

        private void TxtProxy_TextChanged(object sender, TextChangedEventArgs e)
        {
            TxtProxyError.Visibility = Visibility.Collapsed;
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            var format = RbTokenList.IsChecked == true ? ExportFormat.TokenList : ExportFormat.Backup;
            string proxy = TxtProxy.Text.Trim();

            if (format == ExportFormat.TokenList && !IsValidProxyUrl(proxy, out var error))
            {
                TxtProxyError.Text = error;
                TxtProxyError.Visibility = Visibility.Visible;
                TxtProxy.Focus();
                return;
            }

            Format = format;
            ProxyUrl = format == ExportFormat.TokenList ? proxy : string.Empty;
            _lastFormat = format;
            _lastProxy = proxy;
            DialogResult = true;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }
    }
}
