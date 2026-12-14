using System.Globalization;
using System.Windows;

namespace app;

internal partial class ProfileEditor : Window
{
    private readonly string _initialDate;
    public string GroupTag => GroupName.Text.Trim();
    public string? Note => NotePanel.Visibility == Visibility.Visible ? NoteField.Text : null;
    public DateOnly? CorrectedDate { get; private set; }

    public ProfileEditor(string subtitle, ProfileDetails? single, IEnumerable<string> tags, bool allowNote = false)
    {
        InitializeComponent();
        Subtitle.Text = subtitle;
        GroupName.ItemsSource = tags;
        GroupName.Text = single?.Tag ?? "";
        _initialDate = single?.CreatedOn != null ? single.DateLabel : "";
        DateField.Text = _initialDate;
        DatePanel.Visibility = single == null ? Visibility.Collapsed : Visibility.Visible;
        if (allowNote && single != null)
        {
            Title = Heading.Text = "Chỉnh sửa tài khoản";
            NotePanel.Visibility = Visibility.Visible;
            NoteField.Text = single.Note ?? "";
        }
        DateHint.Text = single?.Estimated == true
            ? "Hồ sơ cũ dùng ngày ghi gần nhất làm ước tính. Bạn có thể sửa lại ngày lưu đầu tiên."
            : "Ngày lưu tài khoản lần đầu trên máy này.";
        Loaded += (_, _) => GroupName.Focus();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (DateField.Text.Trim() != _initialDate)
        {
            if (!DateOnly.TryParseExact(DateField.Text.Trim(), "d/M/yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) || date > DateOnly.FromDateTime(DateTime.Today))
            {
                Error.Text = "Nhập ngày hợp lệ theo dd/MM/yyyy, không sau hôm nay.";
                DateField.Focus();
                return;
            }
            CorrectedDate = date;
        }
        DialogResult = true;
    }
}
