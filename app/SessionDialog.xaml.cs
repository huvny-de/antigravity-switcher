using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace app;

internal partial class SessionDialog : Window, IDisposable
{
    private readonly string _key = "";
    private readonly Action<SessionPreferences>? _save;
    private readonly LoginHost? _guest;
    private LoginPortal Portal => DesktopPortal.IsChecked == true ? LoginPortal.Desktop : LoginPortal.Cli;
    private LoginHost Host => OtherWindowsUser.IsChecked == true ? LoginHost.OtherWindowsUser : LoginHost.Sandbox;
    private readonly CancellationTokenSource _closing = new();
    private SessionPreferences? _saved;
    public bool OpenedWindow { get; private set; }
    public (string Proxy, ProxyTestResult Result)? LastProxyCheck { get; private set; }
    public Func<string?>? CurrentProxy { get; init; }
    private readonly List<string> _draftIds = [];
    private string? _draftId;
    private bool _keepSavedLogin;
    private bool _settingFields;
    private bool _requireLogin;
    private bool _authRemoved;

    public void Dispose()
    {
        foreach (var id in _draftIds) ProxyVault.Windows.Discard(id);
        _draftIds.Clear();
        ProxyPassword.Clear();
    }

    private SessionDialog()
    {
        InitializeComponent();
        DataObject.AddPastingHandler(Proxy, PasteProxy);
        Proxy.LostKeyboardFocus += (_, _) =>
        {
            try
            {
                if (ProxyLogin.Parse(Proxy.Text).Login is { } login) FillProxy(login);
            }
            catch (InvalidOperationException ex) { Message(ex.Message, true); }
        };
        ProxyUser.TextChanged += (_, _) => AuthEdited();
        ProxyPassword.PasswordChanged += (_, _) => AuthEdited();
        Proxy.TextChanged += (_, _) =>
        {
            if (_settingFields) return;
            if (_keepSavedLogin || _draftId != null || ProxyPassword.Password.Length > 0)
            {
                ResetAuth();
                ProxyHint.Text = "Đã đổi địa chỉ. Nhập lại thông tin xác thực cho máy chủ mới nếu cần.";
            }
        };
        WindowsUser.Text = "Môi trường đăng nhập";
        Sandbox.Checked += (_, _) => UpdateScope();
        OtherWindowsUser.Checked += (_, _) => UpdateScope();
        UpdateScope();
        Closed += (_, _) =>
        {
            _closing.Cancel();
            _closing.Dispose();
        };
    }

    private void UpdateScope()
    {
        WindowsFeatures.Visibility = Host == LoginHost.Sandbox && !AuthorizationHost.SandboxAvailable
            ? Visibility.Visible : Visibility.Collapsed;
        Scope.Text = Host == LoginHost.Sandbox
            ? AuthorizationHost.SandboxAvailable
                ? "Máy ảo tạm. Dữ liệu mất khi đóng Sandbox. Phiên và mã đăng nhập không chuyển về máy chính."
                : "Windows Sandbox chưa bật. Switcher sẽ dừng nếu máy ảo không khả dụng."
            : "Dùng tài khoản Windows khác trên cùng máy. Phiên được giữ trong tài khoản đó.";
    }

    private void WindowsFeatures_Click(object sender, RoutedEventArgs e)
    {
        if (_guest != null) return;
        try
        {
            using var features = Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "OptionalFeatures.exe"))
                { UseShellExecute = true });
            Message("Chọn Windows Sandbox nếu muốn dùng máy ảo. Windows có thể yêu cầu khởi động lại.");
        }
        catch (Win32Exception) { Message("Chưa mở Windows Features. Cấu hình máy vẫn được giữ nguyên.", true); }
    }

    private void SetOptions(SessionPreferences? preferences)
    {
        ResetAuth();
        _settingFields = true;
        _authRemoved = false;
        Proxy.Text = preferences?.Proxy ?? "";
        ProxyHint.Text = "Bỏ trống hai ô nếu proxy không cần xác thực. Kết nối sẽ dừng khi proxy lỗi.";
        _requireLogin = preferences?.ProxyAuthId == Guid.Empty.ToString("N");
        ClearAuth.IsEnabled = !_requireLogin;
        if (preferences?.ProxyAuthId is { } id)
        {
            try
            {
                if (_requireLogin) throw new ProxyFailure("Hãy nhập lại user và mật khẩu cho người dùng Windows này.");
                var login = ProxyVault.Windows.Load(id, preferences.Proxy);
                ProxyUser.Text = login.User;
                _keepSavedLogin = true;
                SavedPassword.Visibility = Visibility.Visible;
                ProxyHint.Text = "Đã lưu trong Windows Credential Manager. Giữ Switcher mở khi dùng phiên này.";
            }
            catch (ProxyFailure ex) { ProxyHint.Text = ex.Message; }
        }
        _settingFields = false;
        Edge.IsChecked = preferences?.UseEdge ?? SessionLaunch.FindBrowser(false) == null;
        Chrome.IsChecked = Edge.IsChecked != true;
    }

    private void ResetAuth()
    {
        _settingFields = true;
        _keepSavedLogin = false;
        _draftId = null;
        SavedPassword.Visibility = Visibility.Collapsed;
        ProxyUser.Clear();
        ProxyPassword.Clear();
        _settingFields = false;
    }

    private void ClearAuth_Click(object sender, RoutedEventArgs e)
    {
        ResetAuth();
        _authRemoved = true;
        ProxyHint.Text = "Sẽ bỏ xác thực khi lưu cấu hình. Địa chỉ proxy vẫn được giữ.";
    }

    private void AuthEdited()
    {
        if (_settingFields) return;
        _draftId = null;
        _keepSavedLogin = false;
        _authRemoved = false;
        SavedPassword.Visibility = Visibility.Collapsed;
        ProxyHint.Text = "Giữ Switcher mở khi dùng proxy có xác thực. Mật khẩu được lưu trong Windows Credential Manager.";
    }

    private void FillProxy(ProxyLogin login)
    {
        ResetAuth();
        Proxy.Text = login.Endpoint;
        ProxyUser.Text = login.User;
        ProxyPassword.Password = login.Password;
    }

    private void PasteProxy(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string input) return;
        if (!input.Contains('@') && input.Count(c => c == ':') < 3) return;
        e.CancelCommand();
        try
        {
            var (address, login) = ProxyLogin.Parse(input);
            if (login != null) FillProxy(login);
            else Proxy.Text = address;
            Message("Đã tách địa chỉ proxy. Bấm Kiểm tra proxy để thử kết nối.");
        }
        catch (InvalidOperationException ex) { Message(ex.Message, true); }
    }

    internal SessionPreferences ReadOptions()
    {
        var (address, login) = ProxyLogin.Parse(Proxy.Text);
        if (login != null) FillProxy(login);
        _settingFields = true;
        Proxy.Text = address;
        _settingFields = false;
        var options = new SessionPreferences(address, Edge.IsChecked == true);
        if (_keepSavedLogin && _saved?.Proxy == address)
            return options with { ProxyAuthId = _saved.ProxyAuthId };

        if (ProxyUser.Text.Length == 0 && ProxyPassword.Password.Length == 0)
        {
            if (_requireLogin || (_saved?.ProxyAuthId != null && !_authRemoved && address.Length > 0))
                throw new ProxyFailure("Nhập lại user và mật khẩu hoặc chọn Gỡ xác thực.");
            return options;
        }
        if (address.Length == 0) throw new ProxyFailure("Nhập địa chỉ proxy trước khi lưu xác thực.");
        if (_draftId == null)
        {
            _draftId = ProxyVault.Windows.Stage(new ProxyLogin(address, ProxyUser.Text, ProxyPassword.Password));
            _draftIds.Add(_draftId);
        }
        return options with { ProxyAuthId = _draftId };
    }

    public SessionDialog(string key, SessionPreferences? preferences, string? email = null,
        Action<SessionPreferences>? save = null) : this()
    {
        _key = key;
        _saved = preferences;
        _save = save;
        Account.Text = email == null ? $"Tài khoản đã chọn · #{key[..8]}" : $"{email}  ·  #{key[..8]}";
        SetOptions(preferences);
        Message("OAuth riêng mở môi trường đã chọn. Các nút Mở CLI và Antigravity chỉ dùng phiên đã đăng nhập.");
        if (save == null) Save.Visibility = Visibility.Collapsed;
    }

    internal SessionDialog(string key, SessionPreferences options, LoginPortal portal, LoginHost host)
        : this(key, options)
    {
        _guest = host;
        WindowsFeatures.Visibility = Visibility.Collapsed;
        CliPortal.IsEnabled = portal == LoginPortal.Cli;
        DesktopPortal.IsEnabled = portal == LoginPortal.Desktop;
        DesktopPortal.IsChecked = portal == LoginPortal.Desktop;
        CliPortal.IsChecked = portal == LoginPortal.Cli;
        Heading.Text = Title = portal == LoginPortal.Desktop ? "Đăng nhập Antigravity 2.0" : "Đăng nhập agy CLI";
        IsolationChoices.Visibility = Visibility.Collapsed;
        WindowsUser.Text = host == LoginHost.Sandbox ? "Windows Sandbox · phiên tạm" : "Tài khoản Windows riêng";
        Scope.Text = "Đối chiếu mã tài khoản với cửa sổ chính. Hoàn tất xác minh QR trong Google nếu được yêu cầu.";
        SessionActions.Visibility = Visibility.Collapsed;
        SignInAndSave.Visibility = RecheckLogin.Visibility = Visibility.Visible;
        SignInAndSave.Content = "Bắt đầu đăng nhập";
        Message(options.ProxyAuthId != null
            ? "Nhập lại user và mật khẩu proxy tại đây. Thông tin xác thực được tách khỏi máy chính."
            : "Chọn Bắt đầu đăng nhập. Nếu Google yêu cầu quét QR, hoàn tất rồi bấm Kiểm tra sau khi quét QR.");
    }

    public SessionDialog(ProfileCatalog catalog, string? reauthenticate = null) : this()
    {
        Heading.Text = Title = "Thêm Gmail";
        const string hint = "Nhập địa chỉ Google hoặc phần tên trước @gmail.com.";
        Account.Text = hint;
        Save.Visibility = SessionActions.Visibility = Visibility.Collapsed;
        EmailInput.Visibility = SignInAndSave.Visibility = Visibility.Visible;
        SignInAndSave.IsDefault = true;
        SetOptions(null);
        Message("Chọn agy CLI hoặc Antigravity 2.0. Môi trường riêng sẽ yêu cầu nhập lại mật khẩu proxy nếu có. Không thay phiên trên máy chính.");
        Loaded += (_, _) => Gmail.Focus();
        Gmail.TextChanged += (_, _) =>
        {
            EmailHint.Visibility = Gmail.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            string text = Gmail.Text.Trim();
            string email = text.Contains('@') ? text : text + "@gmail.com";
            var details = catalog.Get(GoogleAccountService.ProfileTargetFor(email));
            Account.Text = details.CreatedOn != null ? "Đã có tài khoản này. Phiên riêng không thay thế hồ sơ hiện tại." : hint;
            if (details.Session != _saved) SetOptions(details.Session);
            _saved = details.Session;
        };
        if (reauthenticate != null)
        {
            Heading.Text = Title = "Đăng nhập lại";
            Gmail.Text = reauthenticate;
            Gmail.IsReadOnly = true;
            Account.Text = "Đăng nhập riêng. Phiên trên máy chính vẫn được giữ nguyên.";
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
        Controls.IsEnabled = Save.IsEnabled = GuestCliButton.IsEnabled = RecheckLogin.IsEnabled = SignInAndSave.IsEnabled = false;
        try
        {
            var options = ReadOptions();
            if ((launch || _guest != null) && !string.IsNullOrEmpty(_saved?.Proxy) && options.Proxy.Length == 0)
                throw new ProxyFailure("Tài khoản đã có proxy. Để gỡ, vào Mở phiên, xóa địa chỉ rồi bấm Lưu cấu hình.");
            if (persist && _save != null && _saved != options)
            {
                _save(options);
                _saved = options;
                SetOptions(options);
            }
            var token = _closing.Token;
            if (launch && options.Proxy.Length != 0)
            {
                Message("Đang kiểm tra proxy trước khi mở phiên…");
                await AccountNetwork.RequireProxyAsync(options.Route, token);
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
            Controls.IsEnabled = Save.IsEnabled = GuestCliButton.IsEnabled = RecheckLogin.IsEnabled = SignInAndSave.IsEnabled = true;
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
        var result = await ProxyTestService.Default.TestAsync(options.Route, token);
        LastProxyCheck = (options.Route, result);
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
        var start = SessionLaunch.Window(path, key, options, desktop: false);
        UserProcesses.CheckBrowserReuse(start);
        return start;
    }

    private async void Browser_Click(object sender, RoutedEventArgs e) => await RunAsync((options, _) =>
    {
        Launch(Browser(options, _key));
        return Task.CompletedTask;
    });

    private async Task<bool> SignedInAsync(SessionPreferences options, CancellationToken token)
    {
        Message("Đang xác nhận tài khoản trong agy…");
        if (CurrentProxy?.Invoke() is { Length: > 0 } current && current != options.Route)
            throw new ProxyFailure("Phiên đang dùng có proxy khác. Hãy đổi sang đúng tài khoản trước.");
        var login = await SessionLaunch.CheckAsync(_key, options.Route, token);
        token.ThrowIfCancellationRequested();
        if (login == SessionLogin.Different)
            throw new InvalidOperationException("agy đang đăng nhập bằng email khác. Đã dừng để giữ nguyên phiên đó. Hãy dùng một người dùng Windows riêng.");
        return login == SessionLogin.Matching;
    }

    private async void OAuth_Click(object sender, RoutedEventArgs e)
    {
        if (_guest == null)
        {
            // Do not run even an agy status check on the parent as part of authorization.
            await RunAsync((options, token) =>
            {
                var key = _key.Length == 0 ? SessionLaunch.AccountKey(SessionLaunch.NormalizeEmail(Gmail.Text)) : _key;
                if (_saved?.Proxy.Length > 0 && options.Proxy.Length == 0)
                    throw new ProxyFailure("Hồ sơ đã có proxy. Đã dừng để tránh kết nối trực tiếp.");
                var start = AuthorizationHost.Prepare(key, options, Portal, Host);
                token.ThrowIfCancellationRequested();
                using var child = Start(start);
                OpenedWindow = true;
                Message($"Đã yêu cầu mở phiên #{key[..8]}. Đối chiếu mã bên cửa sổ riêng rồi đăng nhập tại đó. Phiên chính được giữ nguyên.");
                return Task.CompletedTask;
            }, persist: false, launch: false);
            return;
        }

        await RunAsync(async (options, token) =>
        {
            var portal = Portal;
            Message("Đang kiểm tra phiên riêng…");
            bool complete = await SessionLaunch.StartAuthorizationAsync(portal,
                () => CheckGuestAsync(portal, options, token),
                ct => RunLoginAsync(Browser(options, _key),
                    SessionLaunch.Terminal(GuestCli(), SessionLaunch.Home, options.Route, oauth: true), ct),
                () =>
                {
                    if (UserProcesses.IsRunning("Antigravity"))
                        throw new InvalidOperationException("Antigravity đã mở trong phiên riêng. Hoàn tất xác minh rồi bấm kiểm tra lại.");
                    string desktop = _guest == LoginHost.Sandbox
                        ? Path.Combine(AuthorizationHost.GuestDesktop, "Antigravity.exe") : SessionLaunch.FindDesktop();
                    using var browser = Start(Browser(options, _key));
                    using var process = Start(SessionLaunch.Window(desktop, _key, options, desktop: true));
                    Message("Trong Antigravity 2.0, chọn Sign in. Dùng trình duyệt riêng, quét QR nếu Google yêu cầu rồi bấm kiểm tra lại.");
                }, token);
            if (complete) ShowVerified();
        });
    }

    private string GuestCli() => _guest == LoginHost.Sandbox
        ? Path.Combine(AuthorizationHost.GuestRoot, "agy.exe")
        : AntigravityCli.FindExecutable();

    private async Task<SessionLogin> CheckGuestAsync(LoginPortal portal, SessionPreferences options, CancellationToken token)
    {
        if (_guest == null) throw new InvalidOperationException("Chỉ kiểm tra được trong phiên riêng.");
        if (portal == LoginPortal.Cli)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var cli = new AntigravityCli(GuestCli(), SessionLaunch.Home, options.Route);
            return SessionLaunch.ReadLogin(await cli.RunAsync(["login", "--status"], timeout.Token), _key);
        }

        // Desktop authorization does not depend on agy being installed or signed in.
        var live = LiveCredential.Read();
        if (live.Blob == null) return SessionLogin.SignedOut;
        var saved = GoogleAccountService.ParseBlob(live.Blob).StoredEmail;
        if (saved != null && SessionLaunch.AccountKey(saved) != _key) return SessionLogin.Different;
        using var network = new AccountNetwork();
        var check = await network.For(options.Route).CheckSessionAsync(live.Target, live.Blob).WaitAsync(token);
        if (!live.SameSession(LiveCredential.Read()))
            throw new InvalidOperationException("Phiên vừa thay đổi. Hãy bấm kiểm tra lại.");
        if (check.Email == null)
            throw new InvalidOperationException("Chưa xác nhận được phiên Antigravity 2.0. Kiểm tra Google và proxy rồi bấm kiểm tra lại.");
        return SessionLaunch.AccountKey(check.Email) == _key ? SessionLogin.Matching : SessionLogin.Different;
    }

    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        if (_guest == null) return;
        await RunAsync(async (options, token) =>
        {
            Message("Đang kiểm tra lại phiên riêng…");
            var state = await CheckGuestAsync(Portal, options, token);
            if (state == SessionLogin.Matching) ShowVerified();
            else Message(state == SessionLogin.Different
                ? "Email đăng nhập không khớp. Đã dừng, không đăng xuất phiên hiện tại."
                : "Chưa thấy phiên đăng nhập. Hoàn tất xác minh QR và quay lại ứng dụng đã mở. Sau đó bấm kiểm tra lại.", true);
        });
    }

    private void ShowVerified()
    {
        if (Portal == LoginPortal.Cli) GuestCliButton.Visibility = Visibility.Visible;
        Message(_guest == LoginHost.Sandbox
            ? "Đã xác nhận đúng tài khoản trong máy ảo. Đóng Sandbox sẽ xóa phiên tạm."
            : "Đã xác nhận đúng tài khoản trong Windows riêng. Phiên trên máy chính vẫn được giữ nguyên.");
    }

    private async void GuestCli_Click(object sender, RoutedEventArgs e)
    {
        if (_guest == null || Portal != LoginPortal.Cli) return;
        await RunAsync(async (options, token) =>
        {
            if (await CheckGuestAsync(LoginPortal.Cli, options, token) != SessionLogin.Matching)
                throw new InvalidOperationException("Phiên agy đã thay đổi. Đã dừng mở CLI.");
            using var terminal = Start(SessionLaunch.Terminal(GuestCli(), SessionLaunch.Home, options.Route, oauth: false));
            Message("Đã mở agy trong phiên riêng. Giữ Switcher mở khi sử dụng proxy có xác thực.");
        });
    }

    private async Task<int> RunLoginAsync(ProcessStartInfo browser, ProcessStartInfo login, CancellationToken token)
    {
        Message("Dán liên kết của agy vào trình duyệt riêng, quét QR nếu Google yêu cầu. Chỉ nhập mã xác nhận vào đúng cửa sổ agy đang chờ.");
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
            Launch(SessionLaunch.Terminal(AntigravityCli.FindExecutable(), folder.FolderName, options.Route, oauth: false));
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
