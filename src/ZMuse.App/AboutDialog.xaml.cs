using System.Windows;

namespace ZMuse.App;

/// <summary>
/// ZMuse のバージョン情報・著作権を表示する About ダイアログ。
/// </summary>
public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();

        // Directory.Build.props で一元管理されているメタデータをアセンブリ属性から反映する
        Title = $"About - {AppInfo.ProductName}";
        TxtAppName.Text = AppInfo.ProductName;
        TxtVersion.Text = $"Version {AppInfo.Version}";
        TxtCopyright.Text = AppInfo.Copyright;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
