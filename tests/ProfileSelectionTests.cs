using System.IO;
using System.Windows;
using System.Windows.Controls;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class ProfileSelectionTests
{
    [Fact]
    public async Task SelectionSurvivesRegroupingAndDropsRemovedOrReplacedProfiles()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // Construct controls only. Showing the window would start live session and quota reads.
                var application = new App();
                application.InitializeComponent();
                var window = new MainWindow();
                Assert.Contains(GitHubUpdater.Current.ToString(), window.UpdateVersion.Text);
                Assert.Equal(Visibility.Collapsed, window.UpdatePanel.Visibility);
                window.BtnUpdates.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, window.UpdatePanel.Visibility);
                window.BtnUpdates.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Collapsed, window.UpdatePanel.Visibility);
                var first = new MainWindow.ProfileEntry("a", "{}", "a@example.test", true, null);
                var second = first with { Target = "b", Email = "b@example.test" };
                var third = first with { Target = "c", Email = "c@example.test" };
                window.RenderProfileCards([first, second, third]);
                Assert.Empty(window.SelectedProfiles());
                Assert.False(window.BtnExportSelected.IsEnabled);
                CheckFilteredSelection(window, first, second, third);
                CheckHiddenFailures(window, first, second, third);
                CheckAddDialog();
                CheckProxyLogin();
                CheckProxyDisplay();
                CheckModelPicker();

                var row = (ProfileCard)window.ProfilesContainer.Children[1];
                row.Selector.IsChecked = true;
                row.Selector.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                window.GroupByDate.IsChecked = true;
                window.GroupByTag.IsChecked = true;
                Assert.Equal([second], window.SelectedProfiles());
                Assert.True(window.BtnExportSelected.IsEnabled);
                Assert.Null(window.SelectAll.IsChecked);

                var group = (CheckBox)window.ProfilesContainer.Children[0];
                group.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Equal([first, second, third], window.SelectedProfiles());
                window.RenderProfileCards([second, first with { Email = "other@example.test" }]);
                Assert.Equal([second], window.SelectedProfiles());
                window.SelectAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.True(window.SelectAll.IsChecked);
                window.SelectAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Empty(window.SelectedProfiles());
                Assert.False(window.BtnExportSelected.IsEnabled);
                window.Close();
                application.Shutdown();
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task;
    }

    private static void CheckModelPicker()
    {
        const string email = "user@example.test";
        var cache = new ModelListCache();
        TestModel[] models = [new("first-low", "First model"), new("second", "Gemini second")];
        cache.Store(email, "", new(DateTimeOffset.UtcNow, models));
        int calls = 0;
        var service = new ModelTestService((args, _) =>
        {
            calls++;
            return Task.FromResult(args[0] == "login" ? new CliResponse(0, $"Signed in as {email} (Google OAuth).")
                : new CliResponse(0, "first-low\tFirst model\nsecond\tGemini second\nthird\tOther"));
        }, cache);
        var dialog = new ModelTestDialog(service, email, null);
        Assert.Equal(2, dialog.Models.Items.Count);
        dialog.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Assert.True(dialog.Send.IsEnabled);
        Assert.Equal(0, calls);
        dialog.Query.Text = "missing";
        Assert.False(dialog.Send.IsEnabled);
        dialog.Query.Text = "GEM second";
        Assert.Same(models[1], dialog.Models.SelectedItem);
        dialog.Query.Clear();
        dialog.Reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2, calls);
        Assert.Equal(3, dialog.Models.Items.Count);
        Assert.Equal(models[1], dialog.Models.SelectedItem);
        dialog.Close();

        var removed = new ModelTestService((args, _) => Task.FromResult(args[0] == "login"
            ? new CliResponse(0, $"Signed in as {email} (Google OAuth).")
            : new CliResponse(0, "replacement\tOther")), cache);
        var changed = new ModelTestDialog(removed, email, null);
        changed.Reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Null(changed.Models.SelectedItem);
        Assert.False(changed.Send.IsEnabled);
        changed.Models.SelectedIndex = 0;
        Assert.True(changed.Send.IsEnabled);
        changed.Close();

        cache.Store(email, "", new(DateTimeOffset.UtcNow.AddDays(-2), models));
        var pending = new TaskCompletionSource<CliResponse>();
        bool canceled = false;
        var slow = new ModelTestService((_, token) =>
        {
            token.Register(() => { canceled = true; pending.TrySetCanceled(token); });
            return pending.Task;
        }, cache);
        var stale = new ModelTestDialog(slow, email, null);
        stale.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Assert.True(stale.Send.IsEnabled);
        Assert.False(stale.Reload.IsEnabled);
        Assert.Same(models[0], stale.Models.SelectedItem);
        stale.Close();
        Assert.True(canceled);
        Assert.Same(models, cache.Get(email, "")!.Models);
    }

    private static void CheckProxyDisplay()
    {
        var card = new ProfileCard();
        var plain = new ProfileDetails(null, false);
        var proxy = plain with { Session = new("socks5://127.0.0.1:9999", false) };
        card.SetDetails(proxy);
        Assert.Equal(Visibility.Visible, card.ProxyStrip.Visibility);
        Assert.Equal(proxy.Session!.Proxy, card.ProxyAddress.Text);
        Assert.True(card.ProxyTestButton.IsEnabled);
        card.SetDetails(proxy, checkingProxy: true);
        Assert.False(card.ProxyTestButton.IsEnabled);
        card.SetDetails(proxy with { LastProxyTest = new(DateTimeOffset.UtcNow, 212, 302) });
        Assert.Contains("212 ms", card.ProxyStatus.Text);
        Assert.Contains("OK", card.ProxyStatus.Text);
        Assert.True(card.ProxyTestButton.IsEnabled);
        card.SetDetails(proxy with { LastProxyTest = new(DateTimeOffset.UtcNow, 652, 403) });
        Assert.Contains("HTTP 403", card.ProxyStatus.Text);
        Assert.Equal(Visibility.Collapsed, card.TestErrorBadge.Visibility);
        card.SetDetails(proxy with { Session = new("https://user:secret@host:8080", true) });
        Assert.DoesNotContain("secret", card.ProxyAddress.Text);
        Assert.Null(card.ProxyAddress.ToolTip);
        Assert.False(card.ProxyTestButton.IsEnabled);
        card.SetDetails(plain);
        Assert.Empty(card.ProxyAddress.Text);
        Assert.Equal(Visibility.Collapsed, card.ProxyStrip.Visibility);
    }

    private static void CheckProxyLogin()
    {
        using var dialog = new SessionDialog(new ProfileCatalog());
        dialog.Proxy.Text = "socks5://mock-user:mock-password@127.0.0.1:9000";
        var options = dialog.ReadOptions();
        Assert.Equal("socks5://127.0.0.1:9000", dialog.Proxy.Text);
        Assert.Equal("mock-user", dialog.ProxyUser.Text);
        Assert.Equal("mock-password", dialog.ProxyPassword.Password);
        Assert.NotNull(options.ProxyAuthId);
        Assert.Equal(options, dialog.ReadOptions());
        var row = new ProfileCard();
        row.SetDetails(new ProfileDetails(null, false, Session: options));
        Assert.DoesNotContain("mock", row.ProxyAddress.Text);
        Assert.Contains("Có xác thực", row.ProxyAddress.Text);
        dialog.Proxy.Text = "http://localhost:9001";
        Assert.Empty(dialog.ProxyPassword.Password);
        Assert.Empty(dialog.ProxyUser.Text);
        dialog.ProxyUser.Text = "incomplete";
        Assert.Throws<ProxyFailure>(() => dialog.ReadOptions());
        dialog.Close();
    }

    private static void CheckAddDialog()
    {
        var catalog = new ProfileCatalog();
        var target = GoogleAccountService.ProfileTargetFor("demo@gmail.com");
        var options = new SessionPreferences("http://example.test:8181", true);
        catalog.Remember(target, new DateOnly(2025, 12, 5));
        catalog.SetSessionPreferences(target, options);
        using var dialog = new SessionDialog(catalog);
        Assert.True(dialog.Sandbox.IsChecked);
        Assert.True(dialog.CliPortal.IsChecked);
        Assert.Equal(Visibility.Collapsed, dialog.RecheckLogin.Visibility);
        Assert.Equal(Visibility.Visible, dialog.SignInAndSave.Visibility);
        Assert.Equal(Visibility.Collapsed, dialog.SessionActions.Visibility);
        dialog.Gmail.Text = "demo";
        Assert.Equal(options.Proxy, dialog.Proxy.Text);
        Assert.True(dialog.Edge.IsChecked);
        dialog.Gmail.Text = "other@gmail.com";
        Assert.Empty(dialog.Proxy.Text);
        dialog.Gmail.Text = "invalid@";
        dialog.SignInAndSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("hợp lệ", dialog.Status.Text);
        Assert.False(dialog.OpenedWindow);
        Assert.Equal(options, catalog.Get(target).Session);
        dialog.Close();
    }

    private static void CheckHiddenFailures(MainWindow window, params MainWindow.ProfileEntry[] entries)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var filters = window.Filters;
            filters.RememberVisibility(directory.FullName, Assert.Fail);
            window.SelectAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            var result = new ModelTestResult("gemini-test", DateTimeOffset.UtcNow, 500, "Lỗi");
            window.RecordTest(entries[1], result);
            var row = (ProfileCard)window.ProfilesContainer.Children[1];
            Assert.Equal(Visibility.Visible, row.TestErrorBadge.Visibility);
            filters.HideTestErrors.IsChecked = true;
            Assert.Equal([entries[0], entries[2]], window.SelectedProfiles());
            Assert.Equal(2, window.ProfilesContainer.Children.Count);
            var errors = (RadioButton)filters.StatusOptions.Children[(int)ProfileFilter.TestFailed];
            Assert.Equal("1", errors.Tag);
            var restored = new ProfileFilters();
            restored.RememberVisibility(directory.FullName, Assert.Fail);
            Assert.True(restored.HideTestErrors.IsChecked);

            errors.IsChecked = true;
            Assert.False(filters.HideTestErrors.IsChecked);
            Assert.Empty(window.SelectedProfiles());
            Assert.Same(row, Assert.Single(window.ProfilesContainer.Children.OfType<ProfileCard>()));
            filters.HideTestErrors.IsChecked = true;
            Assert.False(errors.IsChecked);
            window.RecordTest(entries[1], result with { Error = null });
            Assert.Equal(3, window.ProfilesContainer.Children.Count);
            Assert.Equal(Visibility.Collapsed, row.TestErrorBadge.Visibility);
            filters.Reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(filters.HideTestErrors.IsChecked);
            var reset = new ProfileFilters();
            reset.RememberVisibility(directory.FullName, Assert.Fail);
            Assert.False(reset.HideTestErrors.IsChecked);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CheckFilteredSelection(MainWindow window, params MainWindow.ProfileEntry[] entries)
    {
        var filters = window.Filters;
        var second = (ProfileCard)window.ProfilesContainer.Children[1];
        second.FavoriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Same(second, window.ProfilesContainer.Children[0]);
        window.SelectAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        filters.Search.Text = "B@EXAMPLE";
        Assert.Equal([entries[1]], window.SelectedProfiles());
        Assert.True(window.BtnCopyEmails.IsEnabled);
        Assert.True(window.SelectAll.IsChecked);
        filters.Search.Text = "nobody";
        Assert.Empty(window.SelectedProfiles());
        Assert.False(window.SelectAll.IsEnabled);
        Assert.False(window.BtnCopyEmails.IsEnabled);
        Assert.False(window.BtnExportSelected.IsEnabled);

        filters.Search.Clear();
        var favorites = (RadioButton)filters.StatusOptions.Children[(int)ProfileFilter.Favorites];
        favorites.IsChecked = true;
        Assert.Single(window.ProfilesContainer.Children.OfType<ProfileCard>());
        window.SelectAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.Equal([entries[1]], window.SelectedProfiles());
        window.RenderProfileCards(entries.ToList());
        Assert.Equal([entries[1]], window.SelectedProfiles());
        ((ProfileCard)window.ProfilesContainer.Children[0]).FavoriteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Empty(window.SelectedProfiles());
        filters.Reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(3, window.ProfilesContainer.Children.Count);
    }
}
