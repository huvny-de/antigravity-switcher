using System.Windows;
using System.Windows.Input;

namespace app
{
    public enum ExportFormat
    {
        Backup,
        TokenList
    }

    public partial class ExportDialog : Window
    {
        private static ExportFormat _lastFormat = ExportFormat.TokenList;

        public ExportFormat Format { get; private set; }

        public ExportDialog(string subtitle)
        {
            InitializeComponent();
            TxtSubtitle.Text = subtitle;
            RbBackup.IsChecked = _lastFormat == ExportFormat.Backup;
            RbTokenList.IsChecked = _lastFormat == ExportFormat.TokenList;
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            Format = RbTokenList.IsChecked == true ? ExportFormat.TokenList : ExportFormat.Backup;
            _lastFormat = Format;
            DialogResult = true;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }
    }
}
