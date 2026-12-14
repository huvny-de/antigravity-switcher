using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace app;

internal partial class ProfileFilters : UserControl
{
    private sealed record TagOption(string Label, string? Tag = null, bool All = false);
    private sealed record SortOption(ProfileSort Sort, string Label);
    private readonly Dictionary<ProfileFilter, RadioButton> _options = [];
    private bool _updating = true;
    public event EventHandler? Changed;

    public ProfileFilters()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            double width = e.NewSize.Width;
            ListTitle.Visibility = width < 865 ? Visibility.Collapsed : Visibility.Visible;
            bool inline = width >= 1580;
            Grid.SetRow(States, inline ? 0 : 1);
            Grid.SetColumn(States, inline ? 1 : 0);
            Grid.SetColumnSpan(States, inline ? 1 : 3);
            States.Margin = inline ? new Thickness(0, 0, 20, 4) : default;
            foreach (var option in _options.Values)
            {
                double side = width < 790 ? 3 : 8;
                option.Padding = new Thickness(side, 0, side, 0);
            }
        };
        SortBy.ItemsSource = new SortOption[]
        {
            new(ProfileSort.Default, "Ưu tiên có sao"),
            new(ProfileSort.Email, "Email A → Z"),
            new(ProfileSort.Newest, "Mới lưu trước"),
            new(ProfileSort.LastTest, "Test gần nhất"),
            new(ProfileSort.GeminiWeek, "Gemini tuần ↓"),
            new(ProfileSort.ThirdPartyWeek, "Claude/GPT tuần ↓")
        };
        SortBy.SelectedIndex = 0;
        SetTags([]);
        AddOption(ProfileFilter.All, "Tất cả");
        AddOption(ProfileFilter.Favorites, "★ Có sao");
        AddOption(ProfileFilter.NeedsLogin, "Cần khôi phục", "Phiên hết hạn hoặc chưa cấu hình làm mới");
        AddOption(ProfileFilter.LowQuota, "Dưới 15%", "Còn dưới 15% ở ít nhất một hạn mức tuần hoặc 5 giờ");
        AddOption(ProfileFilter.TestPassed, "Test OK");
        AddOption(ProfileFilter.TestFailed, "Test lỗi", "Xem các tài khoản test lỗi, kể cả những tài khoản đang ẩn");
        AddOption(ProfileFilter.Untested, "Chưa test");
        _options[ProfileFilter.All].IsChecked = true;
        _updating = false;
    }

    private void AddOption(ProfileFilter filter, string label, string? hint = null)
    {
        var button = new RadioButton { Content = label, ToolTip = hint, Tag = "0" };
        button.Checked += FilterChanged;
        _options.Add(filter, button);
        StatusOptions.Children.Add(button);
    }

    internal void RememberVisibility(string directory, Action<string> reportError)
    {
        var path = Path.Combine(directory, "hide-test-errors.txt");
        try
        {
            HideTestErrors.IsChecked = File.Exists(path) && bool.TryParse(File.ReadAllText(path), out var hide) && hide;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reportError("Không đọc được tùy chọn ẩn tài khoản test lỗi.");
        }

        void Save(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(path, (HideTestErrors.IsChecked == true).ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reportError("Chưa lưu được tùy chọn ẩn tài khoản test lỗi.");
            }
        }
        HideTestErrors.Checked += Save;
        HideTestErrors.Unchecked += Save;
    }

    private void SetTags(IEnumerable<ProfileListItem> rows)
    {
        var options = new List<TagOption> { new("Tất cả nhóm", All: true), new("Chưa gán nhóm") };
        options.AddRange(rows.Select(row => row.Details.Tag).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)
            .Select(tag => new TagOption(tag, tag)));
        if (Tags.ItemsSource is List<TagOption> old && options.SequenceEqual(old)) return;
        var previous = Tags.SelectedItem as TagOption;
        Tags.ItemsSource = options;
        Tags.SelectedItem = options.FirstOrDefault(t => previous != null && t.All == previous.All &&
            string.Equals(t.Tag, previous.Tag, StringComparison.OrdinalIgnoreCase)) ?? options[0];
    }

    public ProfileListItem[] Apply(ProfileListItem[] rows)
    {
        _updating = true;
        try { SetTags(rows); }
        finally { _updating = false; }

        string[] terms = Search.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var tag = (TagOption)Tags.SelectedItem;
        var matches = rows.Where(row => tag.All || string.Equals(tag.Tag, row.Details.Tag, StringComparison.OrdinalIgnoreCase))
            .Where(row => row.Matches(terms)).ToArray();
        int failures = matches.Count(row => row.Details.HasTestError);
        if (HideTestErrors.IsChecked == true)
            matches = matches.Where(row => !row.Details.HasTestError).ToArray();
        var filter = ProfileFilter.All;
        foreach (var (option, button) in _options)
        {
            button.Tag = (option == ProfileFilter.TestFailed ? failures : matches.Count(row => row.Matches(option))).ToString();
            if (button.IsChecked == true) filter = option;
        }
        var sort = ((SortOption)SortBy.SelectedItem).Sort;
        var visible = ProfileListItem.Sort(matches.Where(row => row.Matches(filter)), sort).ToArray();
        VisibleCount.Text = visible.Length == rows.Length ? rows.Length.ToString() : $"{visible.Length} / {rows.Length}";
        return visible;
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        _updating = true;
        try
        {
            var failed = _options[ProfileFilter.TestFailed];
            if (sender == failed) HideTestErrors.IsChecked = false;
            if (HideTestErrors.IsChecked == true && failed.IsChecked == true)
                _options[ProfileFilter.All].IsChecked = true;
        }
        finally { _updating = false; }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        bool empty = Search.Text.Length == 0;
        Placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        FilterChanged(sender, e);
    }

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Search.Clear();
        e.Handled = true;
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        Search.Focus();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _updating = true;
        Search.Clear();
        Tags.SelectedIndex = SortBy.SelectedIndex = 0;
        HideTestErrors.IsChecked = false;
        _options[ProfileFilter.All].IsChecked = true;
        _updating = false;
        FilterChanged(sender, e);
    }
}
