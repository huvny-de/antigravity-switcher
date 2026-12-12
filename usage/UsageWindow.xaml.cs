using System.Windows;
using System.Windows.Input;
using app;

namespace usage;

public partial class UsageWindow : Window
{
    private readonly CancellationTokenSource _closed = new();

    public UsageWindow()
    {
        InitializeComponent();
        Display(null);
        Closed += (_, _) => { _closed.Cancel(); _closed.Dispose(); };
    }

    private void DragTitle(object sender, MouseButtonEventArgs e) => DragMove();
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private async void RefreshUsage(object sender, RoutedEventArgs e)
    {
        Refresh.IsEnabled = false;
        Display(null);
        Status.Text = "Đang đọc từ Antigravity CLI…";
        try
        {
            Display(await UsageCommand.ReadAsync(_closed.Token));
            Status.Text = $"Đã cập nhật lúc {DateTime.Now:HH:mm:ss}";
            Refresh.Content = "Làm mới";
        }
        catch (OperationCanceledException) { Status.Text = "CLI chưa phản hồi sau 15 giây."; }
        catch (InvalidOperationException ex) { Status.Text = ex.Message; }
        catch (Exception) { Status.Text = "Không đọc được dữ liệu từ Antigravity CLI."; }
        finally { Refresh.IsEnabled = true; }
    }

    internal void Display(SummaryGroups? data)
    {
        GeminiWeekly.Content = Meter.From("Tuần", data?.Gemini?.Weekly);
        GeminiShort.Content = Meter.From("5 giờ", data?.Gemini?.FiveHour);
        OtherWeekly.Content = Meter.From("Tuần", data?.ThirdParty?.Weekly);
        OtherShort.Content = Meter.From("5 giờ", data?.ThirdParty?.FiveHour);
    }

    private sealed record Meter(string Name, string Value, double Percent, string Color, string Reset)
    {
        public static Meter From(string name, QuotaWindow? quota)
        {
            if (quota is { Disabled: true })
                return new(name, "Khóa", 0, "#AAB8CB", "Tạm khóa");
            if (quota is not { IsKnown: true, IsReported: true } q)
                return new(name, "—", 0, "#AAB8CB", "Chưa có dữ liệu");

            string reset = q.ResetLocal is { } time && time > DateTime.Now
                ? $"Đặt lại {time:dd/MM HH:mm}" : "Chưa có giờ đặt lại";
            string color = q.Percent < 15 ? "#FF838C" : q.Percent < 40 ? "#FFC064" : "#46DCB0";
            return new(name, $"{q.Percent:0.#}%", q.Percent, color, reset);
        }
    }
}
