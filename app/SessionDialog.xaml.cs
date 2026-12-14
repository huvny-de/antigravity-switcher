using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace app;

internal partial class SessionDialog : Window
{
    private readonly string _key = "";
    private readonly Action<SessionPreferences>? _save;
    private readonly Func<string, SessionPreferences, CancellationToken, Task>? _addAccount;
    private readonly CancellationTokenSource _closing = new();
    private SessionPreferences? _saved;
    public bool OpenedWindow { get; private set; }
    public (string Proxy, ProxyTestResult Result)? LastProxyCheck { get; private set; }
    public Func<string?>? CurrentProxy { get; init; }
    public Func<string, CancellationToken, Task>? BeforeLogout { get; init; }
    private readonly bool _reauthenticate;
    public (string Email, SessionPreferences Options)? PendingLogin { get; private set; }

    private SessionDialog()
    {
        InitializeComponent();
        WindowsUser.Text = $@"Windows · {Environment.UserDomainName}\{Environment.UserName}";
        Closed += (_, _) =>
        {
            _closing.Cancel();
            _closing.Dispose();
        };
    }

    private void SetOptions(SessionPreferences? preferences)
    {
        Proxy.Text = preferences?.Proxy ?? "";
        Edge.IsChecked = preferences?.UseEdge ?? SessionLaunch.FindBrowser(false) == null;
        Chrome.IsChecked = Edge.IsChecked != true;
    }

    public SessionDialog(string key, SessionPreferences? preferences, string? email = null,
        Action<SessionPreferences>? save = null) : this()
    {
        _key = key;
        _saved = preferences;
        _save = save;
        Account.Text = email == null ? $"Tài khoản đã chọn · #{key[..8]}" : $"{email}  ·  #{key[..8]}";
        SetOptions(preferences);
        if (save == null)
        {
            Save.Visibility = OtherUser.Visibility = Visibility.Collapsed;
            Scope.Text = "Phiên Windows riêng. Dùng đúng email đã chọn trong Switcher. Các thay đổi ở đây chỉ áp dụng cho cửa sổ này.";
        }
    }

    public SessionDialog(ProfileCatalog catalog, Func<string, SessionPreferences, CancellationToken, Task> addAccount,
        string? reauthenticate = null) : this()
    {
        _addAccount = addAccount;
        Heading.Text = Title = "Thêm Gmail";
        const string hint = "Nhập địa chỉ Google hoặc phần tên trước @gmail.com.";
        Account.Text = hint;
        Scope.Text = "agy và Antigravity dùng chung đăng nhập. Switcher sẽ hỏi trước khi đăng xuất phiên khác.";
        OtherUser.Visibility = Save.Visibility = SessionActions.Visibility = Visibility.Collapsed;
        EmailInput.Visibility = SignInAndSave.Visibility = Visibility.Visible;
        SignInAndSave.IsDefault = true;
        SetOptions(null);
        Message("Dán liên kết từ agy vào trình duyệt riêng, đăng nhập rồi nhập mã trong agy. Switcher tự lưu khi xác nhận đúng email.");
        Loaded += (_, _) => Gmail.Focus();
        Gmail.TextChanged += (_, _) =>
        {
            EmailHint.Visibility = Gmail.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            string text = Gmail.Text.Trim();
            string email = text.Contains('@') ? text : text + "@gmail.com";
            var details = catalog.Get(GoogleAccountService.ProfileTargetFor(email));
            Account.Text = details.CreatedOn != null ? "Đã có tài khoản này. Lưu lại sẽ cập nhật phiên và giữ nguyên nhóm." : hint;
            if (details.Session != _saved) SetOptions(details.Session);
            _saved = details.Session;
        };
        if (reauthenticate != null)
        {
            _reauthenticate = true;
            Heading.Text = Title = "Đăng nhập lại";
            Gmail.Text = reauthenticate;
            Gmail.IsReadOnly = true;
            Account.Text = "Cập nhật phiên và giữ nguyên nhóm, ghi chú, lịch sử test.";
        }
    }

    private void DragTitle(object sender, MouseButtonEventArgs e) => DragMove();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Message(string text, bool error = false)
    {
        Status.Text = text;
        Status.Foreground = error ? Brushes.LightSalmon : Brushes.LightSteelBlue;
    }

    private async Task RunAsync(Func<SessionPreferences, CancellationToken, Task> operation, bool persist = true,
        bool launch = true)
    {
        if (!Controls.IsEnabled) return;
        Controls.IsEnabled = Save.IsEnabled = SignInAndSave.IsEnabled = false;
        try
        {
            var options = new SessionPreferences(SessionLaunch.NormalizeProxy(Proxy.Text), Edge.IsChecked == true);
            Proxy.Text = options.Proxy;
            if (launch && !string.IsNullOrEmpty(_saved?.Proxy) && options.Proxy.Length == 0)
                throw new ProxyFailure("Tài khoản đã có proxy. Để gỡ, vào Mở phiên, xóa địa chỉ rồi bấm Lưu cấu hình.");
            if (persist && _save != null && _saved != options)
            {
                _save(options);
                _saved = options;
            }
            var token = _closing.Token;
            if (launch && options.Proxy.Length != 0)
            {
                Message("Đang kiểm tra proxy trước khi mở phiên…");
                await AccountNetwork.RequireProxyAsync(options.Proxy, token);
            }
            token.ThrowIfCancellationRequested();
            await operation(options, token);
        }
        catch (Exception ex)
        {
            if (_closing.IsCancellationRequested) return;
            Message(ex switch
            {
                OperationCanceledException => "Hết thời gian chờ. Hãy kiểm tra kết nối.",
                Win32Exception { NativeErrorCode: 1223 } => "Đã hủy mở phiên.",
                HttpRequestException => "Không thể kết nối HTTPS qua proxy. Kiểm tra máy chủ, cổng và quyền truy cập.",
                InvalidOperationException => ex.Message,
                _ => $"Không thực hiện được thao tác. {ex.Message}"
            }, true);
        }
        finally
        {
            Controls.IsEnabled = Save.IsEnabled = SignInAndSave.IsEnabled = true;
            Done.Content = "Đóng";
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await RunAsync((_, _) =>
    {
        Message("Đã lưu cấu hình. Đóng các phiên cũ và mở lại từ Switcher để áp dụng proxy mới.");
        return Task.CompletedTask;
    }, launch: false);

    private async void CheckProxy_Click(object sender, RoutedEventArgs e) => await RunAsync(async (options, token) =>
    {
        Message("Đang thử kết nối tới accounts.google.com qua proxy…");
        var result = await ProxyTestService.Default.TestAsync(options.Proxy, token);
        LastProxyCheck = (options.Proxy, result);
        Message($"{result.Description()}  ·  {result.DurationMs} ms", !result.Success);
    }, persist: false, launch: false);

    private static Process Start(ProcessStartInfo start) => Process.Start(start)
        ?? throw new InvalidOperationException("Không mở được cửa sổ mới.");

    private void Launch(ProcessStartInfo start)
    {
        using var process = Start(start);
        OpenedWindow = true;
        if (_save != null) Close();
        else Message("Đã gửi yêu cầu mở cửa sổ.");
    }

    private ProcessStartInfo Browser(SessionPreferences options, string key)
    {
        string path = SessionLaunch.FindBrowser(options.UseEdge)
            ?? throw new InvalidOperationException("Không tìm thấy trình duyệt đã chọn. Hãy thử trình duyệt còn lại.");
        return SessionLaunch.Window(path, key, options, desktop: false);
    }

    private async void Browser_Click(object sender, RoutedEventArgs e) => await RunAsync((options, _) =>
    {
        Launch(Browser(options, _key));
        return Task.CompletedTask;
    });

    private async void OtherUser_Click(object sender, RoutedEventArgs e) => await RunAsync((options, _) =>
    {
        // Windows prompts for the other account. No passwords are collected by Switcher.
        using var process = Process.Start(SessionLaunch.AnotherUser(_key, options));
        Message("Đã yêu cầu Windows mở phiên riêng. Đối chiếu mã tài khoản ở đầu hai cửa sổ.");
        return Task.CompletedTask;
    });

    private async Task<bool> SignedInAsync(SessionPreferences options, CancellationToken token)
    {
        Message("Đang xác nhận tài khoản trong agy…");
        if (CurrentProxy?.Invoke() is { Length: > 0 } current && current != options.Proxy)
            throw new ProxyFailure("Phiên đang dùng có proxy khác. Hãy đổi sang đúng tài khoản trước.");
        var login = await SessionLaunch.CheckAsync(_key, options.Proxy, token);
        token.ThrowIfCancellationRequested();
        if (login == SessionLogin.Different)
            throw new InvalidOperationException("agy đang đăng nhập bằng email khác. Đã dừng để giữ nguyên phiên đó. Hãy dùng một người dùng Windows riêng.");
        return login == SessionLogin.Matching;
    }

    private async void OAuth_Click(object sender, RoutedEventArgs e) => await RunAsync(async (options, token) =>
    {
        string? email = _addAccount == null ? null : SessionLaunch.NormalizeEmail(Gmail.Text);
        if (email != null) Gmail.Text = email;
        string key = email == null ? _key : SessionLaunch.AccountKey(email);
        string exe = AntigravityCli.FindExecutable();
        var cli = new AntigravityCli(exe, SessionLaunch.Home, options.Proxy);
        // Until logout completes, status checks and logout belong to the old identity.
        string? activeProxy = CurrentProxy?.Invoke();
        var currentCli = string.IsNullOrEmpty(activeProxy) || activeProxy == options.Proxy
            ? cli : new AntigravityCli(exe, SessionLaunch.Home, activeProxy);
        bool guarded = !string.IsNullOrEmpty(activeProxy) || options.Proxy.Length != 0;
        ProcessStartInfo? browser = null;
        bool ConfirmLogout(string current)
        {
            // Check prerequisites before asking to end the current sign-in.
            browser = Browser(options, key);
            if (guarded && UserProcesses.HasSharedClient())
                throw new ProxyFailure("Đóng Antigravity và agy trước khi đổi tài khoản có proxy.");
            return MessageBox.Show(this,
                $"Đăng xuất {current} để đăng nhập {email}?\n\n" +
                "Thao tác này ảnh hưởng cả agy và Antigravity trên Windows này. Nếu hủy giữa chừng, bạn có thể phải đăng nhập lại.\n\n" +
                "Switcher sẽ lưu phiên còn hợp lệ trước khi đăng xuất. Google có thể thu hồi phiên cũ.",
                "Đổi phiên đăng nhập", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        Message("Đang kiểm tra phiên agy…");
        bool verified = await SessionLaunch.SignInAsync(key, (args, ct) => currentCli.RunAsync(args, ct),
            async ct =>
            {
                currentCli = cli;
                if (guarded && await Task.Run(UserProcesses.HasSharedClient, ct))
                    throw new ProxyFailure("Đóng Antigravity và agy trước khi đăng nhập tài khoản có proxy.");
                await AccountNetwork.RequireProxyAsync(options.Proxy, ct);
                if (email != null) PendingLogin = (email, options);
                return await RunLoginAsync(browser ?? Browser(options, key),
                    SessionLaunch.Terminal(exe, SessionLaunch.Home, options.Proxy, oauth: true), ct);
            },
            _addAccount == null ? null : ConfirmLogout, token, BeforeLogout, _reauthenticate);
        if (!verified)
        {
            Message("Đã giữ nguyên phiên hiện tại. Chưa lưu tài khoản mới.");
            return;
        }
        if (_addAccount == null)
        {
            Message("Đã xác nhận đúng tài khoản. Có thể mở CLI hoặc Antigravity.");
            return;
        }
        token.ThrowIfCancellationRequested();
        PendingLogin = (email!, options);
        Message("Đang xác nhận email với Google và lưu phiên…");
        await _addAccount(email!, options, token);
        if (!token.IsCancellationRequested) DialogResult = true;
    });

    private async Task<int> RunLoginAsync(ProcessStartInfo browser, ProcessStartInfo login, CancellationToken token)
    {
        Message("Dán đường dẫn từ agy vào trình duyệt vừa mở. Đăng nhập đúng email rồi nhập mã trong cửa sổ agy.");
        Done.Content = "Hủy đăng nhập";
        using var browserProcess = Start(browser);
        using var console = Start(login);
        using var stop = token.Register(() =>
        {
            try { if (!console.HasExited) console.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        });
        await console.WaitForExitAsync(token);
        return console.ExitCode;
    }

    private async void Cli_Click(object sender, RoutedEventArgs e)
    {
        var folder = new OpenFolderDialog { Title = "Chọn thư mục làm việc cho agy" };
        if (folder.ShowDialog(this) != true) return;
        await RunAsync(async (options, token) =>
        {
            if (!await SignedInAsync(options, token))
                throw new InvalidOperationException("Chưa đăng nhập. Bấm OAuth để đăng nhập trước.");
            Launch(SessionLaunch.Terminal(AntigravityCli.FindExecutable(), folder.FolderName, options.Proxy, oauth: false));
        });
    }

    private async void Desktop_Click(object sender, RoutedEventArgs e) => await RunAsync(async (options, token) =>
    {
        var path = SessionLaunch.FindDesktop();
        if (!await SignedInAsync(options, token))
            throw new InvalidOperationException("Chưa đăng nhập. Bấm OAuth để đăng nhập trước.");
        if (await Task.Run(() => UserProcesses.IsRunning("Antigravity"), token))
            throw new InvalidOperationException("Antigravity đang mở trong tài khoản Windows này. Đóng ứng dụng đó trước để áp dụng proxy mới.");
        token.ThrowIfCancellationRequested();
        Launch(SessionLaunch.Window(path, _key, options, desktop: true));
    });
}
