using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace app;

internal partial class ModelTestDialog : Window
{
    private readonly ModelTestService _service;
    private readonly string? _previousModel;
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource? _refresh;
    private TestModel[] _models = [];
    private bool _sending;
    public ModelTestResult? Result { get; private set; }

    public ModelTestDialog(ModelTestService service, string email, ModelTestResult? previous)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height - 12;
        _service = service;
        Account.Text = email;
        Account.ToolTip = email;
        _previousModel = previous?.Model;
        if (previous == null) Previous.Visibility = Visibility.Collapsed;
        else
        {
            LastTest.Text = ProfileCard.DescribeTest(previous);
            LastTest.Foreground = previous.Error == null ? Brushes.MediumAquamarine : Brushes.LightSalmon;
        }

        // Paint the saved list in the first layout pass, before launching any subprocess.
        if (_service.Cached(email) is { } list) Display(list);
        Closed += (_, _) =>
        {
            _closing.Cancel();
            _closing.Dispose();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_service.Cached(Account.Text)?.IsFresh(DateTimeOffset.UtcNow) != true)
            await RefreshAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_refresh != null || _sending) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _refresh = request;
        Reload.IsEnabled = false;
        ListInfo.Text = _models.Length == 0 ? "Đang tải danh sách…" : "Đang cập nhật…";
        Hint.Visibility = Visibility.Collapsed;
        try
        {
            await _service.ListAsync(Account.Text, request.Token, force: true);
            if (!request.IsCancellationRequested && _service.Cached(Account.Text) is { } current)
                Display(current);
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ListInfo.Text = _models.Length == 0 ? "Chưa tải được danh sách" : "Đang dùng danh sách đã lưu";
            if (_models.Length == 0) Empty.Text = "Bấm Tải lại để thử lại";
            ShowError(ex);
        }
        finally
        {
            _refresh = null;
            Reload.IsEnabled = !_sending;
        }
    }

    private void Display(ModelList list)
    {
        string? selection = (Models.SelectedItem as TestModel)?.Id;
        _models = list.Models;
        ListInfo.Text = $"{_models.Length} model  ·  Cập nhật {list.FetchedAt.LocalDateTime:dd/MM HH:mm}";
        Query.IsEnabled = true;
        ApplyQuery();
        // A background update must not silently substitute a different model for a pending test.
        if (selection != null && !_models.Any(m => m.Id == selection))
        {
            Models.SelectedItem = null;
            Hint.Text = "Model đã chọn không còn trong danh sách. Hãy chọn model khác.";
            Hint.Foreground = Brushes.LightSalmon;
            Hint.Visibility = Visibility.Visible;
        }
    }

    private void ModelSelected(object sender, SelectionChangedEventArgs e)
    {
        Send.IsEnabled = !_sending && Models.SelectedItem is TestModel;
        if (Send.IsEnabled) Hint.Visibility = Visibility.Collapsed;
    }

    private void QueryChanged(object sender, TextChangedEventArgs e) => ApplyQuery();

    private void ApplyQuery()
    {
        string[] terms = Query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = terms.Length == 0 ? _models : _models.Where(m => terms.All(word =>
            m.Id.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            m.Name.Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
        string? selected = (Models.SelectedItem as TestModel)?.Id;
        Models.ItemsSource = matches;
        Models.SelectedItem = matches.FirstOrDefault(m => m.Id == selected)
            ?? matches.FirstOrDefault(m => m.Id == _previousModel)
            ?? matches.FirstOrDefault(m => m.Id.StartsWith("gemini-") && m.Id.EndsWith("-low"))
            ?? matches.FirstOrDefault();
        if (Models.SelectedItem != null) Models.ScrollIntoView(Models.SelectedItem);
        Empty.Text = "Không tìm thấy model phù hợp";
        Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Send.Visibility = _models.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Send.IsEnabled = !_sending && matches.Length > 0;
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_sending || !Send.IsEnabled || Models.SelectedItem is not TestModel model) return;
        _sending = true;
        _refresh?.Cancel();
        Send.IsEnabled = Reload.IsEnabled = Models.IsEnabled = Query.IsEnabled = false;
        Send.Content = "Đang test…";
        Hint.Foreground = Brushes.LightSteelBlue;
        Hint.Text = $"Đang kiểm tra phiên agy và test {model.Name}…";
        Hint.Visibility = Visibility.Visible;
        try
        {
            var result = await _service.TestAsync(Account.Text, model, _closing.Token);
            if (_closing.IsCancellationRequested) return;
            Result = result;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            if (_closing.IsCancellationRequested) return;
            _sending = false;
            Send.Content = "Gửi test";
            Send.IsEnabled = Models.IsEnabled = Query.IsEnabled = true;
            Reload.IsEnabled = _refresh == null;
            if (_service.Cached(Account.Text) is { } current) Display(current);
            ShowError(ex);
        }
    }

    private void ShowError(Exception error)
    {
        Hint.Visibility = Visibility.Visible;
        Hint.Foreground = Brushes.LightSalmon;
        Hint.Text = error switch
        {
            InvalidOperationException => error.Message,
            OperationCanceledException => "Hết thời gian chờ agy. Hãy thử lại.",
            _ => "Không chạy được agy. Hãy kiểm tra cài đặt Antigravity CLI."
        };
    }
}
