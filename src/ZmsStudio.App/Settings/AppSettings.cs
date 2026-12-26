using System.IO;
using System.Text.Json;

namespace ZmsStudio.App.Settings;

/// <summary>
/// ZmsStudio のユーザー設定。
/// </summary>
public sealed class AppSettings
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZmsStudio",
        "settings.json");

    /// <summary>ZMUSIC v2 の実行ファイル (ZMUSIC.X) パス。</summary>
    public string ZmusicV2ExePath { get; set; } = string.Empty;

    /// <summary>PCM8 ポリモード (-O) で常駐させるか。</summary>
    public bool Pcm8PolyMode { get; set; }

    /// <summary>再生位置にエディタを自動スクロール追従させるか。</summary>
    public bool AutoScrollFollow { get; set; } = true;

    /// <summary>エディタのフォントファミリー名。</summary>
    public string FontFamily { get; set; } = "Consolas";

    /// <summary>エディタのフォントサイズ。</summary>
    public double FontSize { get; set; } = 14.0;

    /// <summary>最後に開いた ZMS ファイルパス。</summary>
    public string LastOpenedFile { get; set; } = string.Empty;

    /// <summary>
    /// 設定ファイルを読み込む。存在しない場合はデフォルト値と自動検出したパスを返す。
    /// </summary>
    public static AppSettings Load()
    {
        AppSettings settings;
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
            else
            {
                settings = new AppSettings();
            }
        }
        catch
        {
            settings = new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(settings.ZmusicV2ExePath) || !File.Exists(settings.ZmusicV2ExePath))
        {
            settings.ZmusicV2ExePath = AutoDetectZmusicV2Path();
        }

        return settings;
    }

    /// <summary>
    /// 設定ファイルを保存する。
    /// </summary>
    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // 保存失敗は致命的ではないため握りつぶす
        }
    }

    /// <summary>
    /// 実行ファイル周辺や親ディレクトリから ZMUSIC/Ver2/ZMSC208X/ZMUSIC.X を自動探索する。
    /// </summary>
    public static string AutoDetectZmusicV2Path()
    {
        string[] relativeCandidates =
        [
            @"ZMUSIC\Ver2\ZMSC208X\ZMUSIC.X",
            @"ZMUSIC.X",
        ];

        var roots = new List<string> { Environment.CurrentDirectory, AppContext.BaseDirectory };
        string? cur = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(cur); i++)
        {
            cur = Path.GetDirectoryName(cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(cur)) roots.Add(cur);
        }

        foreach (string r in roots)
        {
            foreach (string rel in relativeCandidates)
            {
                string cand = Path.Combine(r, rel);
                if (File.Exists(cand)) return Path.GetFullPath(cand);
            }
        }

        return string.Empty;
    }
}
