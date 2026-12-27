#nullable enable
using System.Diagnostics;
using System.Text;
using MDPlayer.Driver.ZMS.nise68;

namespace ZMuse.Core.ZMusic;

/// <summary>
/// ZPCNV.R の実行結果。
/// </summary>
public sealed class ZpcnvResult
{
    public bool Success { get; init; }
    public bool Cancelled { get; init; }
    public int ReturnCode { get; init; }
    public string OutputZpdPath { get; init; } = string.Empty;
    public byte[] ZpdBytes { get; init; } = Array.Empty<byte>();
    public string ConsoleOutput { get; init; } = string.Empty;
    public double ElapsedMilliseconds { get; init; }
}

/// <summary>
/// Nise68 エミュレータ上で ZPCNV.R をクロック無視で全力実行し、.CNF から .ZPD を生成するランナー。
/// </summary>
public static class ZpcnvRunner
{
    private const uint ProgramLoadAddress = 0x0001_2000;

    /// <summary>
    /// 指定された定義ファイル (.CNF) を ZPCNV.R で変換し、PCM データブロック (.ZPD) を生成する。
    /// ステップ上限は設けず、cancellationToken で随時中止できる。
    /// </summary>
    public static ZpcnvResult Convert(
        string cnfPath,
        string? outputZpdPath,
        string zpcnvRPath,
        string? zmusicEnvPaths = null,
        bool displayComments = false,
        CancellationToken cancellationToken = default)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (!File.Exists(cnfPath))
            throw new FileNotFoundException("CNF ファイルが見つかりません。", cnfPath);
        if (!File.Exists(zpcnvRPath))
            throw new FileNotFoundException("ZPCNV.R が見つかりません。", zpcnvRPath);

        string fullCnfPath = Path.GetFullPath(cnfPath);
        string cnfDir = Path.GetDirectoryName(fullCnfPath) ?? Environment.CurrentDirectory;
        string cnfName = Path.GetFileName(fullCnfPath);

        string resolvedOutPath = string.IsNullOrWhiteSpace(outputZpdPath)
            ? Path.ChangeExtension(fullCnfPath, ".ZPD")
            : Path.GetFullPath(outputZpdPath);

        // ZPCNV.R の出力ファイル名解析は '.' で打ち切って強制的に ".ZPD" を付与するため、
        // 仮想ドライブ上の出力名は「拡張子なしベース名 + .ZPD」として扱う
        string virtualOutBase = Path.GetFileNameWithoutExtension(resolvedOutPath);
        if (string.IsNullOrWhiteSpace(virtualOutBase))
        {
            virtualOutBase = Path.GetFileNameWithoutExtension(cnfName);
        }
        string virtualOutZpdName = virtualOutBase + ".ZPD";

        var fileMng = new FileMng(cnfDir);
        fileMng.SetVFile(zpcnvRPath);

        var nise = new nise68();
        nise.SetMIDI((_, _) => 0, 44100);
        nise.SetSCC_A((_, _) => 0, 44100);
        nise.Init(null, true, fileMng);
        // 環境変数 zmusic を設定（ZPCNV.R の PCM 探索用）
        ZmsV2Engine.ApplyZmusicEnvPaths(nise, fileMng, zmusicEnvPaths);

        var consoleStream = new MemoryStream();
        nise.hmn.OnConsolePrintBytes = raw => consoleStream.Write(raw, 0, raw.Length);

        string option = displayComments
            ? $"-D {cnfName} {virtualOutZpdName}"
            : $"{cnfName} {virtualOutZpdName}";

        var sw = Stopwatch.StartNew();
        int rc;
        try
        {
            // ステップ上限なし (useStepCounter: false) ＋ CancellationToken によるキャンセル対応で全力実行
            rc = nise.LoadRun(
                Path.GetFileName(zpcnvRPath),
                option,
                ProgramLoadAddress,
                dispReg: false,
                useStepCounter: false,
                dispStepCounter: false,
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new ZpcnvResult
            {
                Success = false,
                Cancelled = true,
                ReturnCode = -1,
                OutputZpdPath = resolvedOutPath,
                ConsoleOutput = ZmsV2Engine.DecodeX68ConsoleOutput(consoleStream.ToArray()),
                ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
            };
        }
        sw.Stop();

        string output = ZmsV2Engine.DecodeX68ConsoleOutput(consoleStream.ToArray());

        if (rc != 0)
        {
            return new ZpcnvResult
            {
                Success = false,
                ReturnCode = rc,
                OutputZpdPath = resolvedOutPath,
                ConsoleOutput = output,
                ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
            };
        }

        byte[]? zpdBytes = fileMng.VReadAllBytes(virtualOutZpdName);
        if (zpdBytes == null || zpdBytes.Length == 0)
        {
            return new ZpcnvResult
            {
                Success = false,
                ReturnCode = rc,
                OutputZpdPath = resolvedOutPath,
                ConsoleOutput = output,
                ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
            };
        }

        string? outDir = Path.GetDirectoryName(resolvedOutPath);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }
        File.WriteAllBytes(resolvedOutPath, zpdBytes);

        return new ZpcnvResult
        {
            Success = true,
            ReturnCode = rc,
            OutputZpdPath = resolvedOutPath,
            ZpdBytes = zpdBytes,
            ConsoleOutput = output,
            ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
        };
    }
}
