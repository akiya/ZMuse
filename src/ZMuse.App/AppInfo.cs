using System.Reflection;

namespace ZMuse.App;

/// <summary>
/// 実行アセンブリに埋め込まれた製品名・バージョン・著作権情報を提供するヘルパークラス。
/// 値はリポジトリルートの Directory.Build.props で一元管理される。
/// </summary>
internal static class AppInfo
{
    private static readonly Assembly EntryAsm = Assembly.GetExecutingAssembly();

    /// <summary>製品名（例: ZMuse）。</summary>
    public static string ProductName { get; } =
        EntryAsm.GetCustomAttribute<AssemblyProductAttribute>()?.Product is { Length: > 0 } product
            ? product
            : "ZMuse";

    /// <summary>表示用バージョン文字列（例: 1.0.0）。</summary>
    public static string Version { get; } = ResolveVersion();

    /// <summary>著作権表記（例: © 2026 micosoft / akiya）。</summary>
    public static string Copyright { get; } =
        EntryAsm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright is { Length: > 0 } copyright
            ? copyright
            : "© 2026 micosoft / akiya";

    /// <summary>
    /// アセンブリ情報からバージョン文字列を解決する。
    /// InformationalVersion に '+' 以降のメタデータが含まれる場合は除去する。
    /// </summary>
    private static string ResolveVersion()
    {
        var infoVersion = EntryAsm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            int plusIndex = infoVersion.IndexOf('+');
            return plusIndex >= 0 ? infoVersion[..plusIndex] : infoVersion;
        }

        var asmVersion = EntryAsm.GetName().Version;
        if (asmVersion != null)
        {
            return $"{asmVersion.Major}.{asmVersion.Minor}.{asmVersion.Build}";
        }

        return "1.0.0";
    }
}
