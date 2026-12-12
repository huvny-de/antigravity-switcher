using System.Windows.Controls;

namespace app;

internal partial class ProfileCard : UserControl
{
    public ProfileCard() => InitializeComponent();

    public void SetDetails(ProfileDetails details)
    {
        TagName.Text = details.TagLabel;
        CreatedOn.Text = "·  " + (details.Estimated ? "≈ " : "") + details.DateLabel;
        string hint = details.Estimated ? "Ngày ước tính từ lần ghi hồ sơ gần nhất" : "Ngày tạo hồ sơ";
        EditButton.ToolTip = $"{details.TagLabel}\n{hint} · {details.DateLabel}\nBấm để chỉnh sửa";
    }
}
