using System.IO;
using System.Text.Json;

namespace ZMuse.App.Settings;

/// <summary>
/// ZMuse のユーザー設定。
/// </summary>
public sealed class AppSettings
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZMuse",
        "settings.json");

    /// <summary>ZMUSIC v2 の実行ファイル (ZMUSIC.X) パス。</summary>
    public string ZmusicV2ExePath { get; set; } = string.Empty;

    /// <summary>ZPCNV.R (v2) の実行ファイルパス。</summary>
    public string ZpcnvRExePath { get; set; } = string.Empty;

    /// <summary>環境変数 zmusic に設定する検索フォルダ一覧（セミコロン区切り）。</summary>
    public string ZmusicEnvPaths { get; set; } = string.Empty;

    /// <summary>MIDI 出力デバイス名（空の場合は MIDI を出力しない）。</summary>
    public string MidiOutDeviceName { get; set; } = string.Empty;

    /// <summary>MIDI 出力時に FM / PCM の音を遅らせる時間（ミリ秒）。MIDI 音源の発音遅れに合わせる。</summary>
    public int MidiAudioDelayMs { get; set; }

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

        if (string.IsNullOrWhiteSpace(settings.ZpcnvRExePath) || !File.Exists(settings.ZpcnvRExePath))
        {
            settings.ZpcnvRExePath = AutoDetectZpcnvRPath(settings.ZmusicV2ExePath);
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

    /// <summary>
    /// ZMUSIC.X の同フォルダや実行ファイル周辺から ZPCNV.R を自動探索する。
    /// </summary>
    public static string AutoDetectZpcnvRPath(string? zmusicV2ExePath)
    {
        if (!string.IsNullOrWhiteSpace(zmusicV2ExePath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(zmusicV2ExePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string sibling = Path.Combine(dir, "ZPCNV.R");
                    if (File.Exists(sibling)) return Path.GetFullPath(sibling);
                }
            }
            catch
            {
                // 不正パスは無視して周辺探索へフォールバック
            }
        }

        string[] relativeCandidates =
        [
            @"ZMUSIC\Ver2\ZMSC208X\ZPCNV.R",
            @"ZPCNV.R",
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
