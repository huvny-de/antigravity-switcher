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
                var first = new MainWindow.ProfileEntry("a", "{}", "a@example.test", true, null);
                var second = first with { Target = "b", Email = "b@example.test" };
                var third = first with { Target = "c", Email = "c@example.test" };
                window.RenderProfileCards([first, second, third]);
                Assert.Empty(window.SelectedProfiles());
                Assert.False(window.BtnExportSelected.IsEnabled);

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
}
