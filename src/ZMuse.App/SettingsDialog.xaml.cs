using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using ZMuse.App.Settings;

namespace ZMuse.App;

public partial class SettingsDialog : Window
{
    private readonly AppSettings _settings;
    private readonly bool _initialized;

    public SettingsDialog(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        TxtZmusicV2Path.Text = settings.ZmusicV2ExePath;
        TxtZpcnvRPath.Text = settings.ZpcnvRExePath;
        TxtZmusicEnvPaths.Text = settings.ZmusicEnvPaths;
        ChkPcm8Poly.IsChecked = settings.Pcm8PolyMode;

        // インストール済みフォントを名前順で列挙
        var fontNames = Fonts.SystemFontFamilies
            .Select(f => f.Source)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        CmbFontFamily.ItemsSource = fontNames;

        string targetFont = string.IsNullOrWhiteSpace(settings.FontFamily) ? "Consolas" : settings.FontFamily;
        int idx = fontNames.FindIndex(n => string.Equals(n, targetFont, StringComparison.OrdinalIgnoreCase));
        CmbFontFamily.SelectedIndex = idx >= 0 ? idx : (fontNames.Count > 0 ? 0 : -1);

        TxtFontSize.Text = settings.FontSize.ToString("0.#");
        _initialized = true;
        UpdatePreview();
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

    private void OnBrowseZpcnvR(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "ZPCNV.R を選択",
            Filter = "X68000 実行ファイル (*.R)|*.R|すべてのファイル (*.*)|*.*",
            FileName = "ZPCNV.R"
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtZpcnvRPath.Text = dlg.FileName;
        }
    }

    private void OnAddZmusicEnvFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "環境変数 zmusic に追加するフォルダを選択"
        };
        if (dlg.ShowDialog(this) == true)
        {
            string current = TxtZmusicEnvPaths.Text.Trim();
            TxtZmusicEnvPaths.Text = string.IsNullOrEmpty(current)
                ? dlg.FolderName
                : current.TrimEnd(';') + ";" + dlg.FolderName;
        }
    }

    private void OnFontPreviewChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (CmbFontFamily.SelectedItem is string familyName && !string.IsNullOrWhiteSpace(familyName))
        {
            TxtFontPreview.FontFamily = new FontFamily(familyName);
        }
        if (double.TryParse(TxtFontSize.Text, out double fs))
        {
            TxtFontPreview.FontSize = Math.Clamp(fs, 8.0, 36.0);
        }
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        _settings.ZmusicV2ExePath = TxtZmusicV2Path.Text.Trim();
        _settings.ZpcnvRExePath = TxtZpcnvRPath.Text.Trim();
        _settings.ZmusicEnvPaths = TxtZmusicEnvPaths.Text.Trim();
        _settings.Pcm8PolyMode = ChkPcm8Poly.IsChecked == true;
        if (CmbFontFamily.SelectedItem is string familyName && !string.IsNullOrWhiteSpace(familyName))
        {
            _settings.FontFamily = familyName;
        }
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
