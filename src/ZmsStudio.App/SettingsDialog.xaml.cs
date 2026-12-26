using System.Windows;
using Microsoft.Win32;
using ZmsStudio.App.Settings;

namespace ZmsStudio.App;

public partial class SettingsDialog : Window
{
    private readonly AppSettings _settings;

    public SettingsDialog(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        TxtZmusicV2Path.Text = settings.ZmusicV2ExePath;
        ChkPcm8Poly.IsChecked = settings.Pcm8PolyMode;
        TxtFontSize.Text = settings.FontSize.ToString("0.#");
    }

    private void OnBrowseZmusicV2(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "ZMUSIC.X (v2) を選択",
            Filter = "X68000 実行ファイル (*.X)|*.X|すべてのファイル (*.*)|*.*",
            FileName = "ZMUSIC.X"
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtZmusicV2Path.Text = dlg.FileName;
        }
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        _settings.ZmusicV2ExePath = TxtZmusicV2Path.Text.Trim();
        _settings.Pcm8PolyMode = ChkPcm8Poly.IsChecked == true;
        if (double.TryParse(TxtFontSize.Text, out double fs))
        {
            _settings.FontSize = Math.Clamp(fs, 8.0, 36.0);
        }
        _settings.Save();
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
