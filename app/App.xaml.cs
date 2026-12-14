using System.Configuration;
using System.Data;
using System.Windows;

namespace app;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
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
            var (key, preferences) = SessionLaunch.ParseSecondary(e.Args, SessionLaunch.WindowsSid());
            MainWindow = new SessionDialog(key, preferences)
            {
                ShowInTaskbar = true, WindowStartupLocation = WindowStartupLocation.CenterScreen
            };
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Không mở được phiên riêng", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
        }
    }
}

