using System.Configuration;
using System.Data;
using System.Windows;
using System.IO;

namespace app;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnExit(ExitEventArgs e)
    {
        ProxyRelay.StopAll();
        base.OnExit(e);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() != SessionLaunch.SecondaryFlag)
        {
            StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
            return;
        }

        // Under another Windows identity open only the launcher, never the profile/credential reader.
        try
        {
            bool inSandbox = string.Equals(Environment.UserName, "WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetDirectoryName(Environment.ProcessPath), AuthorizationHost.GuestRoot, StringComparison.OrdinalIgnoreCase);
            var request = AuthorizationHost.Parse(e.Args, SessionLaunch.WindowsSid(), inSandbox);
            var dialog = new SessionDialog(request.Key, request.Options, request.Portal, request.Host);
            dialog.ShowInTaskbar = true;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Closed += (_, _) => dialog.Dispose();
            MainWindow = dialog;
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Không mở được phiên riêng", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
        }
    }
}

