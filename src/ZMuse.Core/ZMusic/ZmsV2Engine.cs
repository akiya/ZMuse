#nullable enable
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using MDPlayer.Driver.ZMS.nise68;
using MDSound.NX68Sound;
using ZMuse.Core.Sound;

namespace ZMuse.Core.ZMusic;

/// <summary>
/// ZMUSIC.X のコンパイルエラー情報。
/// </summary>
public sealed record CompileError(string FileName, int Line, string Message);

/// <summary>
/// ZMS コンパイル結果。
/// </summary>
public sealed class CompileResult
{
    public bool Success { get; init; }
    public byte[] ZmdBytes { get; init; } = Array.Empty<byte>();
    public ZmdInfo? ZmdInfo { get; init; }
    public ZmsSourceMap? SourceMap { get; init; }
    public IReadOnlyList<CompileError> Errors { get; init; } = Array.Empty<CompileError>();
    public string ConsoleOutput { get; init; } = string.Empty;
    public int ReturnCode { get; init; }
}

/// <summary>
/// 再生中の各トラック状態。
/// </summary>
public sealed record TrackRuntimeState(
    int TrackIndex,
    string ChannelLabel,
    byte Status,
    ushort StepCount,
    uint RawDataPointer,
    int ZmdOffset,
    SourceLocation? Location,
    string Snippet,
    HighlightRange? Range = null);

/// <summary>
/// 途中再生（ミュート高速スキップ）およびシークの実行結果。
/// </summary>
public sealed record SkipResult(
    bool Reached,
    double ElapsedAudioSeconds,
    double ElapsedWallMilliseconds,
    double SpeedMultiplier,
    int FinalZmdOffset,
    int TargetZmdOffset);

/// <summary>
/// 巻き戻し／早送りシークの実行結果。
/// </summary>
public sealed record SeekResult(
    double TargetSeconds,
    double ActualSeconds,
    double ElapsedWallMilliseconds,
    bool UsedSnapshot,
    double SnapshotSeconds);

/// <summary>
/// 各チャンネル（FM 0..7 / PCM8 0..7）のリアルタイム発音モニタ状態。
/// 簡易レベルメーターおよび鍵盤モニター表示に使用する。
/// </summary>
public readonly record struct ChannelMonitorState(
    int ChannelIndex,
    bool IsPcm,
    bool IsKeyOn,
    int KeyOnSerial,
    int MidiNote,
    float Velocity);

/// <summary>
/// ZMUSIC v2（ZMUSIC.X + PCM8）用のコンパイル・演奏・ソースマップ・シーク・スナップショットエンジン。
/// </summary>
public sealed partial class ZmsV2Engine : IDisposable
{
    private const uint OpmClockHz = 4_000_000;
    private const int ZmusicTrapNo = 3 + 32; // trap #3
    private const double SnapshotIntervalSeconds = 5.0;
    private const int MaxSnapshots = 64;

    private readonly object _sync = new();

    private nise68? _nise68;
    private FileMng? _fileMng;
    private X68Sound? _x68Sound;
    private OpmTimer? _opmTimer;
    private ZmdInfo? _zmdInfo;
    private ZmsSourceMap? _sourceMap;

    private int _sampleRate = 44100;
    private double _speedAccum;
    private long _playedFrames;
    private int _statusCheckCountdown;
    private uint _zmdBaseAddress;

    // ミュート／スキップ制御
    private readonly bool[] _fmMuted = new bool[8];
    private readonly bool[] _pcm8Muted = new bool[8];
    private bool _suppressSoundOutput;

    // OPM レジスタシャドウ（スナップショット復元用）
    private readonly byte[] _opmShadowRegs = new byte[256];
    private readonly bool[] _opmRegWritten = new bool[256];

    // チャンネルリアルタイム発音状態（レベルメーター・鍵盤モニター用）
    private readonly bool[] _fmKeyOn = new bool[8];
    private readonly int[] _fmKeyOnSerial = new int[8];
    private readonly int[] _fmMidiNote = new int[8];
    private readonly float[] _fmVelocity = new float[8];

    private readonly bool[] _pcmKeyOn = new bool[8];
    private readonly int[] _pcmKeyOnSerial = new int[8];
    private readonly int[] _pcmMidiNote = new int[8];
    private readonly float[] _pcmVelocity = new float[8];

    // スナップショット管理
    private sealed record EngineSnapshot(
        long PlayedFrames,
        uint CurrentLoop,
        bool Stopped,
        Dictionary<int, byte[]> DirtyPages,
        RegisterSnapshot Registers,
        OpmTimerState TimerState,
        byte[] OpmShadowRegs,
        bool[] OpmRegWritten,
        Dictionary<int, uint> PrevTrackPointers,
        MidiSnapshot Midi);

    private readonly List<EngineSnapshot> _snapshots = new();
    private long _nextSnapshotFrame;

    // 統計カウンタ
    private int _opmWriteCount;
    private int _fmKeyOnCount;
    private int _pcm8KeyOnCount;

    // 直前の割り込み前の p_data_pointer を保持
    private readonly Dictionary<int, uint> _prevTrackPointers = new();
    private readonly uint[] _playWorkCache = new uint[80];

    public bool Stopped { get; private set; } = true;
    public uint CurrentLoop { get; private set; }
    public double PositionSeconds
    {
        get
        {
            lock (_sync)
            {
                return _sampleRate > 0 ? (double)_playedFrames / _sampleRate : 0.0;
            }
        }
    }
    public int SampleRate => _sampleRate;
    public ZmdInfo? CurrentZmdInfo => _zmdInfo;
    public ZmsSourceMap? CurrentSourceMap => _sourceMap;
    public int OpmWriteCount => _opmWriteCount;
    public int FmKeyOnCount => _fmKeyOnCount;
    public int Pcm8KeyOnCount => _pcm8KeyOnCount;

    public bool IsLoaded
    {
        get
        {
            lock (_sync)
            {
                return _nise68 != null && _x68Sound != null;
            }
        }
    }

    public int SnapshotCount
    {
        get
        {
            lock (_sync)
            {
                return _snapshots.Count;
            }
        }
    }

    public void SetFmMute(int ch, bool muted)
    {
        lock (_sync)
        {
            if ((uint)ch < 8) _fmMuted[ch] = muted;
        }
    }

    public void SetPcm8Mute(int ch, bool muted)
    {
        lock (_sync)
        {
            if ((uint)ch < 8) _pcm8Muted[ch] = muted;
        }
    }

    public void SetChannelMutes(ReadOnlySpan<bool> fmMuted, ReadOnlySpan<bool> pcm8Muted)
    {
        lock (_sync)
        {
            int fn = Math.Min(8, fmMuted.Length);
            for (int i = 0; i < fn; i++) _fmMuted[i] = fmMuted[i];
            int pn = Math.Min(8, pcm8Muted.Length);
            for (int i = 0; i < pn; i++) _pcm8Muted[i] = pcm8Muted[i];
        }
    }

    /// <summary>
    /// 環境変数 zmusic に設定する検索ディレクトリ一覧（";" または改行区切り）を
    /// 仮想ドライブ (Z:\0, Z:\1, ...) にマウントし、niseHuman.EnvVars["zmusic"] へ設定する。
    /// ZMUSIC.X / ZPCNV.R の search_env は変数名 "zmusic"（小文字）を厳密一致で参照する。
    /// </summary>
    internal static void ApplyZmusicEnvPaths(nise68 nise, FileMng fileMng, string? zmusicEnvPaths)
    {
        if (string.IsNullOrWhiteSpace(zmusicEnvPaths)) return;

        var dirs = zmusicEnvPaths
            .Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p))
            .Select(p => Path.GetFullPath(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (dirs.Count == 0) return;

        var virtualDirs = new List<string>(dirs.Count);
        for (int i = 0; i < dirs.Count; i++)
        {
            string virtualPrefix = $"Z:\\{i}";
            fileMng.AddMount(virtualPrefix, dirs[i]);
            virtualDirs.Add(virtualPrefix);
        }

        nise.hmn.EnvVars["zmusic"] = string.Join(";", virtualDirs);
    }

    /// <summary>
    /// ファイルパス指定で ZMS をコンパイルする。
    /// </summary>
    public static CompileResult Compile(string zmsPath, string zmusicXPath, string? zmusicEnvPaths = null)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (!File.Exists(zmsPath))
            throw new FileNotFoundException("ZMS ファイルが見つかりません。", zmsPath);

        string fullZmsPath = Path.GetFullPath(zmsPath);
        string dir = Path.GetDirectoryName(fullZmsPath) ?? Environment.CurrentDirectory;
        string zmsName = Path.GetFileName(fullZmsPath);
        byte[] zmsBytes = File.ReadAllBytes(fullZmsPath);
        return CompileFromBytes(zmsBytes, zmsName, dir, zmusicXPath, zmusicEnvPaths);
    }

    /// <summary>
    /// エディタ上の未保存テキストを Shift_JIS エンコードして直接コンパイルする。
    /// </summary>
    public static CompileResult CompileFromText(string zmsText, string virtualFileName, string baseDir, string zmusicXPath, string? zmusicEnvPaths = null)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // X68000 / ZMUSIC は CRLF を前提とするため改行を正規化
        string normalized = zmsText.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
        byte[] zmsBytes = Encoding.GetEncoding(932).GetBytes(normalized);
        string safeName = string.IsNullOrWhiteSpace(virtualFileName) ? "untitled.zms" : Path.GetFileName(virtualFileName);
        if (!safeName.EndsWith(".zms", StringComparison.OrdinalIgnoreCase) &&
            !safeName.EndsWith(".opm", StringComparison.OrdinalIgnoreCase))
        {
            safeName = Path.ChangeExtension(safeName, ".zms");
        }
        return CompileFromBytes(zmsBytes, safeName, baseDir, zmusicXPath, zmusicEnvPaths);
    }

    private static CompileResult CompileFromBytes(byte[] zmsBytes, string zmsName, string baseDir, string zmusicXPath, string? zmusicEnvPaths)
    {
        if (!File.Exists(zmusicXPath))
            throw new FileNotFoundException("ZMUSIC.X が見つかりません。", zmusicXPath);

        string zmdName = Path.ChangeExtension(zmsName, ".ZMD");
        string safeBaseDir = Directory.Exists(baseDir) ? baseDir : Environment.CurrentDirectory;

        var fileMng = new FileMng(safeBaseDir);
        fileMng.SetVFile(zmusicXPath);
        fileMng.SetVFile(zmsName, zmsBytes);

        var nise = new nise68();
        nise.SetMIDI((_, _) => 0, 44100);
        nise.SetSCC_A((_, _) => 0, 44100);
        nise.Init(null, true, fileMng);
        // 環境変数 zmusic を設定（ZMUSIC.X のインクルード／データ探索用）
        ApplyZmusicEnvPaths(nise, fileMng, zmusicEnvPaths);

        var consoleStream = new MemoryStream();
        var tracker = new ZmsSourceMap.CompilerTracker(zmsName, zmdName, zmsBytes, () => nise.reg.A[0]);

        nise.hmn.OnConsolePrintBytes = raw => consoleStream.Write(raw, 0, raw.Length);
        nise.hmn.OnFileRead = tracker.OnFileRead;
        nise.hmn.OnFileWrite = tracker.OnFileWrite;
        nise.iocs.OnDmaCopyByte = tracker.OnDmaCopyByte;
        nise.mem.OnAnyByteWrite = tracker.OnByteWrite;

        int rc = nise.LoadRun(Path.GetFileName(zmusicXPath), "-C " + zmsName, 0x0001_2000, false, true, false, 100_000_000);

        nise.mem.OnAnyByteWrite = null;
        nise.iocs.OnDmaCopyByte = null;

        string output = DecodeX68ConsoleOutput(consoleStream.ToArray());
        var errors = ParseCompileErrors(output, zmsName);

        byte[]? zmdBytes = fileMng.VReadAllBytes(zmdName);
        if (zmdBytes == null || zmdBytes.Length < 10)
        {
            return new CompileResult
            {
                Success = false,
                Errors = errors,
                ConsoleOutput = output,
                ReturnCode = rc
            };
        }

        ZmdInfo? zmdInfo = null;
        ZmsSourceMap? sourceMap = null;
        bool parseOk = false;
        try
        {
            zmdInfo = ZmdParser.ParseV2(zmdBytes);
            sourceMap = tracker.Build(zmdBytes.Length);
            parseOk = true;
        }
        catch (Exception ex)
        {
            errors.Add(new CompileError(zmdName, 0, "ZMD 解析エラー: " + ex.Message));
        }

        return new CompileResult
        {
            Success = parseOk && rc == 0 && errors.Count == 0,
            ZmdBytes = zmdBytes,
            ZmdInfo = zmdInfo,
            SourceMap = sourceMap,
            Errors = errors,
            ConsoleOutput = output,
            ReturnCode = rc
        };
    }

    /// <summary>
    /// コンパイル済み ZMD をロードして演奏開始状態にする。
    /// </summary>
    public void LoadAndPlay(
        byte[] zmdBytes,
        string baseDir,
        string zmusicXPath,
        ZmsSourceMap? sourceMap = null,
        bool pcm8PolyMode = false,
        int sampleRate = 44100,
        string? zmusicEnvPaths = null)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        lock (_sync)
        {
            StopInternal();

            if (!File.Exists(zmusicXPath))
                throw new FileNotFoundException("ZMUSIC.X が見つかりません。", zmusicXPath);

            _sampleRate = sampleRate;
            _sourceMap = sourceMap;
            _zmdInfo = ZmdParser.ParseV2(zmdBytes);
            _playedFrames = 0;
            _speedAccum = 0;
            _statusCheckCountdown = 100;
            _opmWriteCount = 0;
            _fmKeyOnCount = 0;
            _pcm8KeyOnCount = 0;
            _suppressSoundOutput = false;
            ResetMidi();
            _prevTrackPointers.Clear();
            Array.Clear(_playWorkCache);
            Array.Clear(_opmShadowRegs);
            Array.Clear(_opmRegWritten);
            Array.Clear(_fmKeyOn);
            Array.Clear(_fmKeyOnSerial);
            Array.Fill(_fmMidiNote, -1);
            Array.Clear(_fmVelocity);
            Array.Clear(_pcmKeyOn);
            Array.Clear(_pcmKeyOnSerial);
            Array.Fill(_pcmMidiNote, -1);
            Array.Clear(_pcmVelocity);
            _snapshots.Clear();
            Stopped = false;
            CurrentLoop = 0;

            _x68Sound = new X68Sound();
            _x68Sound.X68Sound_StartPcm(sampleRate, 1, 1, 5);
            _x68Sound.X68Sound_OpmClock((int)OpmClockHz);

            _opmTimer = new OpmTimer(sampleRate, OpmClockHz);

            string safeBaseDir = Directory.Exists(baseDir) ? baseDir : Environment.CurrentDirectory;
            _fileMng = new FileMng(safeBaseDir);
            string zmusicFileName = Path.GetFileName(zmusicXPath);
            byte[] zmusicBytes = File.ReadAllBytes(zmusicXPath);
            _fileMng.SetVFile(zmusicFileName, zmusicBytes);

            _nise68 = new nise68();
            _nise68.SetMPCM(Pcm8CallBack);
            _nise68.SetOPM(OpmCallBack);
            _nise68.SetMIDI(MidiCallBack, sampleRate);
            _nise68.SetSCC_A((_, _) => 0, sampleRate);
            _nise68.Init(new List<string> { safeBaseDir }, true, _fileMng);
            // 環境変数 zmusic を設定（ZMUSIC.X の ZPD 探索用）
            ApplyZmusicEnvPaths(_nise68, _fileMng, zmusicEnvPaths);

            _nise68.hmn.memMng = new memMng((uint)(0x0001_2000 + (9212 + 2048) * 1024 + zmusicBytes.Length));

            string options = pcm8PolyMode ? "-P9212 -T2048 -O" : "-P9212 -T2048";
            int rc = _nise68.LoadRun(zmusicFileName, options, 0x0001_2000, false, true, false, 100_000_000);
            if (rc != 0)
            {
                throw new InvalidOperationException($"ZMUSIC.X の常駐に失敗しました (returnCode={rc})。");
            }

            _x68Sound.MountMemory(_nise68.mem.mem);

            uint fileSize = (uint)zmdBytes.Length;
            int ptr = _nise68.hmn.memMng.Malloc(fileSize);
            if (ptr < 0)
            {
                throw new InvalidOperationException("68000 メモリ上の ZMD バッファ確保に失敗しました。");
            }
            uint filePtr = (uint)ptr;
            for (int i = 0; i < zmdBytes.Length; i++)
            {
                _nise68.mem.PokeB(filePtr + (uint)i, zmdBytes[i]);
            }

            _nise68.reg.SetDl(1, 0x11);
            _nise68.reg.SetDl(2, (uint)(zmdBytes.Length - 7));
            _nise68.reg.SetAl(1, filePtr + 7);
            _nise68.Trap(ZmusicTrapNo);

            CalibrateZmdBaseAddress();

            // 初期状態以降の書き換えのみを追跡し、0 秒時点のスナップショットを保存
            _nise68.mem.EnableDirtyPageTracking();
            SaveSnapshotInternal();
            _nextSnapshotFrame = (long)(SnapshotIntervalSeconds * _sampleRate);
        }
    }

    /// <summary>
    /// 指定フレーム数分のステレオ 16bit PCM サンプル（L,R インターリーブ）をレンダリングする。
    /// </summary>
    public void RenderSamples(short[] interleavedStereo, int frameCount, double speed = 1.0)
    {
        lock (_sync)
        {
            if (_nise68 == null || _x68Sound == null || _opmTimer == null || Stopped)
            {
                Array.Clear(interleavedStereo, 0, Math.Min(interleavedStereo.Length, frameCount * 2));
                return;
            }

            if (speed <= 0) speed = 1.0;
            short[] oneFrame = new short[2];

            for (int i = 0; i < frameCount; i++)
            {
                _speedAccum += speed;
                while (_speedAccum >= 1.0)
                {
                    _speedAccum -= 1.0;
                    StepOneTick();
                }

                _outputFrames++;

                _x68Sound.X68Sound_GetPcm(oneFrame, 0, 2);
                interleavedStereo[i * 2 + 0] = oneFrame[0];
                interleavedStereo[i * 2 + 1] = oneFrame[1];

                if (--_statusCheckCountdown <= 0)
                {
                    _statusCheckCountdown = 256;
                    UpdatePlaybackStatus();
                    if (Stopped)
                    {
                        int remain = (frameCount - i - 1) * 2;
                        if (remain > 0)
                        {
                            Array.Clear(interleavedStereo, (i + 1) * 2, remain);
                        }
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// 指定秒数へシークする（5 秒戻る / 5 秒進む用）。
    /// 最寄りのスナップショットを復元したうえで差分だけミュート高速スキップする。
    /// </summary>
    public SeekResult SeekToSeconds(double targetSeconds)
    {
        lock (_sync)
        {
            if (_nise68 == null || _opmTimer == null || _x68Sound == null)
            {
                return new SeekResult(targetSeconds, 0, 0, false, 0);
            }

            if (targetSeconds < 0) targetSeconds = 0;
            long targetFrame = (long)(targetSeconds * _sampleRate);
            var sw = Stopwatch.StartNew();
            SilenceMidiForSeek();

            bool usedSnapshot = false;
            double snapshotSec = 0.0;

            // 現在位置より手前、または遠い前方ならスナップショットを選択して復元
            EngineSnapshot? chosen = null;
            for (int i = _snapshots.Count - 1; i >= 0; i--)
            {
                if (_snapshots[i].PlayedFrames <= targetFrame)
                {
                    chosen = _snapshots[i];
                    break;
                }
            }

            if (chosen != null && (targetFrame < _playedFrames || chosen.PlayedFrames > _playedFrames))
            {
                RestoreSnapshotInternal(chosen);
                usedSnapshot = true;
                snapshotSec = (double)chosen.PlayedFrames / _sampleRate;
            }
            else if (targetFrame < _playedFrames && _snapshots.Count > 0)
            {
                RestoreSnapshotInternal(_snapshots[0]);
                usedSnapshot = true;
                snapshotSec = (double)_snapshots[0].PlayedFrames / _sampleRate;
            }

            // 目標フレームまで OPM/PCM8 音声出力を抑制しつつ、次割り込みまで一括ジャンプして高速進行
            bool prevSuppress = _suppressSoundOutput;
            _suppressSoundOutput = true;
            try
            {
                _speedAccum = 0;
                while (_playedFrames < targetFrame)
                {
                    StepSkipChunk(targetFrame - _playedFrames);
                }
            }
            finally
            {
                _suppressSoundOutput = prevSuppress;
                if (!prevSuppress)
                {
                    SyncX68SoundFromShadowRegs();
                    SyncMidiFromState();
                }
                sw.Stop();
            }

            UpdatePlaybackStatus();
            double actualSec = (double)_playedFrames / _sampleRate;
            return new SeekResult(targetSeconds, actualSec, sw.Elapsed.TotalMilliseconds, usedSnapshot, snapshotSec);
        }
    }

    /// <summary>
    /// 指定したトラックが目標 ZMD オフセットに到達するまで高速に早送りする。
    /// 到達不能なループ終端などの場合はループ検知または実時間タイムアウトで安全に打ち切る。
    /// </summary>
    public SkipResult SkipToZmdOffset(
        int trackIndex,
        int targetZmdOffset,
        double maxAudioSeconds = 900.0,
        double maxWallMilliseconds = 15000.0)
    {
        lock (_sync)
        {
            if (_nise68 == null || _opmTimer == null || _zmdInfo == null)
            {
                return new SkipResult(false, 0, 0, 0, -1, targetZmdOffset);
            }

            if (trackIndex < 0 || trackIndex >= _zmdInfo.Tracks.Count)
            {
                return new SkipResult(false, 0, 0, 0, -1, targetZmdOffset);
            }

            var track = _zmdInfo.Tracks[trackIndex];
            int trkStart = track.DataOffset;
            int trkEnd = track.DataOffset + track.DataLength;
            long maxTicks = (long)(maxAudioSeconds * _sampleRate);
            long ticks = 0;
            int iter = 0;
            int finalOffset = -1;
            int prevOffset = -1;
            int loopbackCount = 0;
            bool reached = false;

            bool prevSuppress = _suppressSoundOutput;
            _suppressSoundOutput = true;
            SilenceMidiForSeek();
            var sw = Stopwatch.StartNew();

            try
            {
                uint workAddr = GetPlayWorkAddress(trackIndex);
                while (ticks < maxTicks)
                {
                    long advanced = StepSkipChunk(maxTicks - ticks);
                    ticks += advanced;
                    iter++;

                    // 実時間タイムアウト安全弁
                    if ((iter & 0xFF) == 0 && sw.Elapsed.TotalMilliseconds >= maxWallMilliseconds)
                    {
                        break;
                    }

                    if (workAddr != 0)
                    {
                        uint ptr = _nise68.mem.PeekL(workAddr + 0x04);
                        int zmdOff = (int)(ptr - _zmdBaseAddress);
                        finalOffset = zmdOff;
                        if (zmdOff >= targetZmdOffset && zmdOff >= trkStart && zmdOff < trkEnd)
                        {
                            reached = true;
                            break;
                        }

                        // 大きく巻き戻った場合（リピート・[loop]）を監視し、周回後は到達不能とみなして打ち切る
                        if (prevOffset > zmdOff && (prevOffset - zmdOff) > 16)
                        {
                            loopbackCount++;
                            if (loopbackCount >= 4)
                            {
                                UpdatePlaybackStatus();
                                if (CurrentLoop >= 1)
                                {
                                    break;
                                }
                            }
                        }
                        prevOffset = zmdOff;

                        byte alive = _nise68.mem.PeekB(workAddr + 0x0A);
                        if (alive == 1 || alive == 0xFF)
                        {
                            break;
                        }
                    }
                }
            }
            finally
            {
                sw.Stop();
                _suppressSoundOutput = prevSuppress;
                if (!prevSuppress)
                {
                    SyncX68SoundFromShadowRegs();
                    SyncMidiFromState();
                }
            }

            UpdatePlaybackStatus();
            double audioSec = (double)ticks / _sampleRate;
            double wallMs = sw.Elapsed.TotalMilliseconds;
            double mult = wallMs > 0 ? audioSec / (wallMs / 1000.0) : 0.0;

            return new SkipResult(reached, audioSec, wallMs, mult, finalOffset, targetZmdOffset);
        }
    }

    /// <summary>
    /// 全アクティブトラックの現在の演奏位置・ソース位置・ハイライト範囲を取得する。
    /// </summary>
    public List<TrackRuntimeState> GetTrackStates()
    {
        lock (_sync)
        {
            var list = new List<TrackRuntimeState>();
            if (_nise68 == null || _zmdInfo == null) return list;

            foreach (var trk in _zmdInfo.Tracks)
            {
                uint workAddr = GetPlayWorkAddress(trk.TrackIndex);
                if (workAddr == 0) continue;

                ushort stepCount = _nise68.mem.PeekW(workAddr + 0x00);
                uint dataPtr = _nise68.mem.PeekL(workAddr + 0x04);
                byte status = _nise68.mem.PeekB(workAddr + 0x0A);

                int zmdOff = (int)(dataPtr - _zmdBaseAddress);
                int lookupOff = zmdOff;
                if (_prevTrackPointers.TryGetValue(trk.TrackIndex, out uint prevPtr) && prevPtr != dataPtr)
                {
                    int prevOff = (int)(prevPtr - _zmdBaseAddress);
                    if (prevOff >= trk.DataOffset && prevOff < trk.DataOffset + trk.DataLength)
                    {
                        lookupOff = prevOff;
                    }
                }
                else if (zmdOff > trk.DataOffset)
                {
                    lookupOff = zmdOff - 1;
                }

                SourceLocation? loc = null;
                HighlightRange? range = null;
                string snippet = string.Empty;
                if (_sourceMap != null && _sourceMap.TryGetSourceLocation(lookupOff, out var found, trk.DataOffset))
                {
                    loc = found;
                    range = _sourceMap.GetHighlightRange(found);
                    snippet = _sourceMap.GetSnippet(found);
                }

                list.Add(new TrackRuntimeState(
                    trk.TrackIndex,
                    trk.ChannelLabel,
                    status,
                    stepCount,
                    dataPtr,
                    zmdOff,
                    loc,
                    snippet,
                    range));
            }

            return list;
        }
    }

    /// <summary>
    /// FM 1〜8ch および PCM8 1〜8ch の計 16 チャンネル分のリアルタイム発音モニタ状態を返す。
    /// </summary>
    public ChannelMonitorState[] GetChannelMonitorStates()
    {
        lock (_sync)
        {
            var result = new ChannelMonitorState[16];

            // PCM8 のトラックワークから現在ノート番号（p_note = +$42）を取得
            if (_nise68 != null && _zmdInfo != null)
            {
                foreach (var trk in _zmdInfo.Tracks)
                {
                    byte chByte = (byte)(trk.RawChannelWord & 0xFF);
                    int pcmIdx = -1;
                    if (chByte == 8) pcmIdx = 0;
                    else if (chByte >= 25 && chByte <= 31) pcmIdx = chByte - 24;
                    if (pcmIdx < 0) continue;

                    uint workAddr = GetPlayWorkAddress(trk.TrackIndex);
                    if (workAddr != 0)
                    {
                        byte note = _nise68.mem.PeekB(workAddr + 0x42);
                        // ZMUSIC v2 ではキーオフ時に bit7 が立つことがあるため 0xFF 以外を下位 7bit で扱う
                        if (note != 0xFF)
                        {
                            _pcmMidiNote[pcmIdx] = note & 0x7F;
                        }
                    }
                }
            }

            for (int ch = 0; ch < 8; ch++)
            {
                result[ch] = new ChannelMonitorState(
                    ch,
                    IsPcm: false,
                    _fmKeyOn[ch],
                    _fmKeyOnSerial[ch],
                    _fmMidiNote[ch],
                    _fmVelocity[ch]);
            }

            for (int ch = 0; ch < 8; ch++)
            {
                bool active = _pcmKeyOn[ch];
                if (active && _x68Sound != null && _x68Sound.opm.Pcm8_GetRest(ch) == 0)
                {
                    active = false;
                    _pcmKeyOn[ch] = false;
                }
                result[8 + ch] = new ChannelMonitorState(
                    ch,
                    IsPcm: true,
                    active,
                    _pcmKeyOnSerial[ch],
                    _pcmMidiNote[ch],
                    _pcmVelocity[ch]);
            }

            return result;
        }
    }

    /// <summary>
    /// 指定した長さの WAV ファイルを書き出す。
    /// </summary>
    public static void ExportWav(
        byte[] zmdBytes,
        string baseDir,
        string zmusicXPath,
        string outWavPath,
        double durationSeconds,
        bool pcm8PolyMode = false,
        int sampleRate = 44100,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        string? zmusicEnvPaths = null)
    {
        int totalFrames = (int)Math.Max(1, Math.Round(durationSeconds * sampleRate));
        using var engine = new ZmsV2Engine();
        engine.LoadAndPlay(zmdBytes, baseDir, zmusicXPath, null, pcm8PolyMode, sampleRate, zmusicEnvPaths);

        int chunkFrames = sampleRate / 10; // 0.1秒単位
        short[] chunk = new short[chunkFrames * 2];

        using var fs = File.Create(outWavPath);
        using var bw = new BinaryWriter(fs);
        WriteWavHeader(bw, sampleRate, 2, 16, totalFrames);

        int written = 0;
        while (written < totalFrames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = Math.Min(chunkFrames, totalFrames - written);
            engine.RenderSamples(chunk, n, 1.0);
            for (int i = 0; i < n * 2; i++)
            {
                bw.Write(chunk[i]);
            }
            written += n;
            progress?.Report((double)written / totalFrames);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            StopInternal();
        }
    }

    public void Dispose()
    {
        Stop();
    }

    private void StopInternal()
    {
        if (_x68Sound != null)
        {
            _x68Sound.X68Sound_Free();
            _x68Sound = null;
        }
        _nise68?.mem?.DisableDirtyPageTracking();
        _nise68 = null;
        _opmTimer = null;
        _fileMng = null;
        _snapshots.Clear();
        Stopped = true;
    }

    private void StepOneTick()
    {
        if (_opmTimer == null || _nise68 == null) return;

        _opmTimer.Tick();
        _playedFrames++;

        int safety = 0;
        while ((_opmTimer.ReadStatus() & 0x03) != 0 && safety++ < 64)
        {
            RecordPreInterruptPointers();
            _nise68.TrapOPM();
        }

        if (_playedFrames >= _nextSnapshotFrame)
        {
            SaveSnapshotInternal();
            _nextSnapshotFrame = _playedFrames + (long)(SnapshotIntervalSeconds * _sampleRate);
        }
    }

    /// <summary>
    /// スキップ／シーク時専用：次のタイマー割り込み（またはスナップショット境界）まで一括で時間を進める。
    /// </summary>
    private long StepSkipChunk(long maxTicks)
    {
        if (_opmTimer == null || _nise68 == null || maxTicks <= 0) return 0;

        long limit = maxTicks;
        long toSnap = _nextSnapshotFrame - _playedFrames;
        if (toSnap > 0 && toSnap < limit)
        {
            limit = toSnap;
        }

        long advanced = _opmTimer.AdvanceToNextInterrupt(limit);
        _playedFrames += advanced;

        int safety = 0;
        while ((_opmTimer.ReadStatus() & 0x03) != 0 && safety++ < 64)
        {
            _nise68.TrapOPM();
        }

        if (_playedFrames >= _nextSnapshotFrame)
        {
            SaveSnapshotInternal();
            _nextSnapshotFrame = _playedFrames + (long)(SnapshotIntervalSeconds * _sampleRate);
        }

        return advanced > 0 ? advanced : 1;
    }

    private void SaveSnapshotInternal()
    {
        if (_nise68 == null || _opmTimer == null) return;

        // 既に同時刻以降のスナップショットがあれば上書き整理
        while (_snapshots.Count > 0 && _snapshots[^1].PlayedFrames >= _playedFrames)
        {
            _snapshots.RemoveAt(_snapshots.Count - 1);
        }

        var regsCopy = new byte[256];
        Array.Copy(_opmShadowRegs, regsCopy, 256);
        var writtenCopy = new bool[256];
        Array.Copy(_opmRegWritten, writtenCopy, 256);

        var snap = new EngineSnapshot(
            _playedFrames,
            CurrentLoop,
            Stopped,
            _nise68.mem.CaptureDirtyPages(),
            _nise68.reg.CaptureSnapshot(),
            _opmTimer.CaptureState(),
            regsCopy,
            writtenCopy,
            new Dictionary<int, uint>(_prevTrackPointers),
            CaptureMidi());

        _snapshots.Add(snap);

        // 上限超過時は 0 秒時点を残して古い中間を間引く
        if (_snapshots.Count > MaxSnapshots && _snapshots.Count > 2)
        {
            _snapshots.RemoveAt(1);
        }
    }

    private void RestoreSnapshotInternal(EngineSnapshot snap)
    {
        if (_nise68 == null || _opmTimer == null || _x68Sound == null) return;

        _nise68.mem.RestoreDirtyPages(snap.DirtyPages);
        _nise68.reg.RestoreSnapshot(snap.Registers);
        _opmTimer.RestoreState(snap.TimerState);

        _playedFrames = snap.PlayedFrames;
        CurrentLoop = snap.CurrentLoop;
        Stopped = false;
        _nextSnapshotFrame = snap.PlayedFrames + (long)(SnapshotIntervalSeconds * _sampleRate);

        _prevTrackPointers.Clear();
        foreach (var kv in snap.PrevTrackPointers)
        {
            _prevTrackPointers[kv.Key] = kv.Value;
        }

        Array.Copy(snap.OpmShadowRegs, _opmShadowRegs, 256);
        Array.Copy(snap.OpmRegWritten, _opmRegWritten, 256);
        RestoreMidi(snap.Midi);
        SyncX68SoundFromShadowRegs();
    }

    /// <summary>
    /// X68Sound をリセットし、シャドウレジスタの最新状態を反映する。
    /// スキップ／シーク中の早送り音が CmndBuf キューから漏れるのを防ぐために使用する。
    /// </summary>
    private void SyncX68SoundFromShadowRegs()
    {
        if (_x68Sound == null) return;

        Array.Clear(_fmKeyOn);
        Array.Clear(_pcmKeyOn);

        _x68Sound.X68Sound_Reset();
        _x68Sound.X68Sound_Pcm8_Abort();
        for (int ch = 0; ch < 8; ch++)
        {
            _x68Sound.X68Sound_y(0x08, (byte)ch);
        }
        for (int reg = 0; reg < 256; reg++)
        {
            if (reg == 0x08) continue;
            if (!_opmRegWritten[reg]) continue;
            _x68Sound.X68Sound_y((byte)reg, _opmShadowRegs[reg]);
        }
    }

    private void RecordPreInterruptPointers()
    {
        if (_nise68 == null || _zmdInfo == null) return;
        foreach (var trk in _zmdInfo.Tracks)
        {
            uint workAddr = GetPlayWorkAddress(trk.TrackIndex);
            if (workAddr != 0)
            {
                _prevTrackPointers[trk.TrackIndex] = _nise68.mem.PeekL(workAddr + 0x04);
            }
        }
    }

    private void CalibrateZmdBaseAddress()
    {
        if (_nise68 == null || _zmdInfo == null || _zmdInfo.Tracks.Count == 0)
        {
            _zmdBaseAddress = 0;
            return;
        }

        // 全トラックの演奏ワークアドレスを事前キャッシュ（コールバック内の再入防止）
        foreach (var trk in _zmdInfo.Tracks)
        {
            _ = GetPlayWorkAddress(trk.TrackIndex);
        }

        var first = _zmdInfo.Tracks[0];
        uint workAddr = _playWorkCache[first.TrackIndex];
        if (workAddr != 0)
        {
            uint dataPtr = _nise68.mem.PeekL(workAddr + 0x04);
            _zmdBaseAddress = (uint)(dataPtr - first.DataOffset);
        }
    }

    private uint GetPlayWorkAddress(int trackIndex)
    {
        if (_nise68 == null || (uint)trackIndex >= 80) return 0;

        uint cached = _playWorkCache[trackIndex];
        if (cached != 0) return cached;

        _nise68.reg.SetDl(1, 0x3c);
        _nise68.reg.SetDl(2, (uint)(trackIndex + 1));
        _nise68.Trap(ZmusicTrapNo);
        uint addr = _nise68.reg.GetAl(0);
        _playWorkCache[trackIndex] = addr;
        return addr;
    }

    private void UpdatePlaybackStatus()
    {
        if (_nise68 == null) return;

        _nise68.reg.SetDl(1, 0x09);
        _nise68.reg.SetDl(2, 0);
        _nise68.Trap(ZmusicTrapNo);
        if (_nise68.reg.GetDl(0) == 0)
        {
            Stopped = true;
        }

        _nise68.reg.SetDl(1, 0x4d);
        _nise68.Trap(ZmusicTrapNo);
        uint loop = _nise68.reg.GetDl(0);
        CurrentLoop = loop > 0 ? loop - 1 : 0;
    }

    private int OpmCallBack(int adr, int dat)
    {
        _opmWriteCount++;
        int reg = adr & 0xFF;
        _opmShadowRegs[reg] = (byte)dat;
        _opmRegWritten[reg] = true;

        if (reg == 0x08)
        {
            int ch = dat & 0x07;
            bool isKeyOn = (dat & 0x78) != 0;
            if (isKeyOn)
            {
                _fmKeyOnCount++;
                if (_fmMuted[ch])
                {
                    _fmKeyOn[ch] = false;
                    dat = ch;
                }
                else if (_suppressSoundOutput)
                {
                    // 高速スキップ／シーク中は発音モニター状態を更新しない（直後の休符で跳ねるのを防ぐ）
                    _fmKeyOn[ch] = false;
                }
                else
                {
                    _fmKeyOn[ch] = true;
                    _fmKeyOnSerial[ch]++;
                    // TL4 (オペレータ4のトータルレベル: $78+ch) から簡易的なベロシティを推定
                    int tl = _opmShadowRegs[0x78 + ch] & 0x7F;
                    _fmVelocity[ch] = Math.Clamp(1.0f - (tl / 127.0f) * 0.65f, 0.3f, 1.0f);
                }
            }
            else
            {
                _fmKeyOn[ch] = false;
            }
        }
        else if (reg >= 0x28 && reg <= 0x2F)
        {
            int ch = reg - 0x28;
            _fmMidiNote[ch] = ConvertOpmKcToMidiNote((byte)dat);
        }

        // 高速スキップ／シーク中は X68Sound の CmndBuf キューへ発音コマンドを積まない
        if (!_suppressSoundOutput)
        {
            _x68Sound?.X68Sound_y((byte)reg, (byte)dat);
        }
        _opmTimer?.WriteReg((byte)reg, (byte)dat);
        return 0;
    }

    private int Pcm8CallBack(int n)
    {
        if (_nise68 == null || _x68Sound == null) return 0;

        int ch = n & 0x07;
        switch (n & 0xFFF0)
        {
            case 0x0000:
            {
                int mode = (int)_nise68.reg.GetDl(1);
                int len = (int)_nise68.reg.GetDl(2);
                uint adrs = _nise68.reg.GetAl(1);

                // len == 0 は PCM8 キーオフ（ZMSC2.HAS の PCM8KOFF / 休符時も毎回呼ばれるため発音扱いしない）
                if (len == 0)
                {
                    _pcmKeyOn[ch] = false;
                    if (!_suppressSoundOutput)
                    {
                        _x68Sound.X68Sound_Pcm8_Out(n & 0xFF, null, adrs, mode, 0);
                    }
                    break;
                }

                // len < 0 は再生残量問い合わせ（発音状態は変更しない）
                if (len < 0)
                {
                    int rest = _x68Sound.X68Sound_Pcm8_Out(n & 0xFF, null, adrs, mode, len);
                    _nise68.reg.SetDl(0, (uint)rest);
                    break;
                }

                // 実際の発音要求 (len > 0)
                if (_suppressSoundOutput || _pcm8Muted[ch])
                {
                    _pcmKeyOn[ch] = false;
                    return 0;
                }

                // パン OFF (mode 下位 2bit == 0) は無音のためキーオンモニターを更新しない
                if ((mode & 0x03) == 0)
                {
                    _pcmKeyOn[ch] = false;
                    _x68Sound.X68Sound_Pcm8_Out(n & 0xFF, null, adrs, mode, len);
                    break;
                }

                _pcm8KeyOnCount++;
                int vol = (mode >> 16) & 0x0F;
                if (vol == 0x0F && (mode & 0x00FF0000) == 0x00FF0000) vol = 15;
                _pcmKeyOn[ch] = true;
                _pcmKeyOnSerial[ch]++;
                _pcmVelocity[ch] = 0.35f + 0.65f * (vol / 15.0f);
                // 発音開始時のワークキャッシュからノート番号（p_note = +$42）を取得（Trap 再入を避けるためキャッシュのみ参照）
                if (_zmdInfo != null)
                {
                    foreach (var trk in _zmdInfo.Tracks)
                    {
                        byte chByte = (byte)(trk.RawChannelWord & 0xFF);
                        int pIdx = chByte == 8 ? 0 : (chByte >= 25 && chByte <= 31 ? chByte - 24 : -1);
                        if (pIdx != ch) continue;
                        uint wa = _playWorkCache[trk.TrackIndex];
                        if (wa != 0)
                        {
                            byte note = _nise68.mem.PeekB(wa + 0x42);
                            if (note != 0xFF) _pcmMidiNote[ch] = note & 0x7F;
                        }
                    }
                }
                _x68Sound.X68Sound_Pcm8_Out(
                    n & 0xFF,
                    null,
                    adrs,
                    mode,
                    len);
                break;
            }

            case 0x0100:
                switch (n & 0xFFFF)
                {
                    case 0x0100:
                        _pcmKeyOn[ch] = false;
                        _x68Sound.X68Sound_Pcm8_Out(n & 0xFF, null, 0, 0, 0);
                        break;
                    case 0x0101:
                        Array.Clear(_pcmKeyOn);
                        _x68Sound.X68Sound_Pcm8_Abort();
                        break;
                }
                break;

            case 0x01F0:
                if ((n & 0xFFFF) == 0x01FC)
                {
                    _nise68.reg.SetDl(0, 1);
                }
                break;
        }
        return 0;
    }

    /// <summary>
    /// YM2151 の KC レジスタ値を MIDI ノート番号（C4 = 60, A4 = 69）に変換する。
    /// X68000 の YM2151 は 4MHz 駆動で標準クロック（3.579545MHz）より約 2 半音高く発音するため、
    /// ZMUSIC v2（key_code_tbl）は KC を 2 半音低く書き込んで音程を補正している。
    /// そのため標準基準（+12）に 4MHz 補正（+2）を加えた +14 をオフセットとする。
    /// </summary>
    private static int ConvertOpmKcToMidiNote(byte kc)
    {
        int oct = (kc >> 4) & 0x07;
        int noteCode = kc & 0x0F;
        // 各 noteCode の括弧内は 3.58MHz 基準音名 → X68000 4MHz 時の実音（+2 半音）
        int semitone = noteCode switch
        {
            0 => 1,  // C# → D#
            1 => 2,  // D  → E
            2 => 3,  // D# → F
            4 => 4,  // E  → F#
            5 => 5,  // F  → G
            6 => 6,  // F# → G#
            8 => 7,  // G  → A
            9 => 8,  // G# → A#
            10 => 9, // A  → B
            12 => 10,// A# → C（次のオクターブ）
            13 => 11,// B  → C#（次のオクターブ）
            14 => 12,// C  → D（次のオクターブ）
            _ => -1
        };
        if (semitone < 0) return -1;
        // 3.58MHz 基準 +12 ＋ X68000 4MHz 補正 +2 = +14（例: o4 c = KC $3C → 3*12+10+14 = 60）
        return Math.Clamp(oct * 12 + semitone + 14, 0, 127);
    }

    /// <summary>
    /// X68000 コンソール出力の生バイト列から ANSI エスケープシーケンス・外字を除去し、
    /// $F3 半角2倍角プリフィックスを展開して Shift_JIS でデコードする。
    /// </summary>
    internal static string DecodeX68ConsoleOutput(byte[] raw)
    {
        if (raw.Length == 0) return string.Empty;

        var cleaned = new List<byte>(raw.Length);
        int i = 0;
        while (i < raw.Length)
        {
            byte b = raw[i];

            // ESC シーケンス除去
            if (b == 0x1B)
            {
                i++;
                if (i < raw.Length && raw[i] == (byte)'[')
                {
                    i++;
                    // CSI パラメータ・中間バイトをスキップし終端バイト (0x40..0x7E) まで飛ばす
                    while (i < raw.Length && (raw[i] < 0x40 || raw[i] > 0x7E))
                    {
                        i++;
                    }
                    if (i < raw.Length) i++;
                }
                else if (i < raw.Length)
                {
                    i++;
                }
                continue;
            }

            // X68000 独自 半角2倍角プリフィックス ($F3 + ASCII可視文字)
            if (b == 0xF3 && i + 1 < raw.Length && raw[i + 1] >= 0x20 && raw[i + 1] <= 0x7E)
            {
                cleaned.Add(raw[i + 1]);
                i += 2;
                continue;
            }

            // X68000 外字領域 ($F0..$F9 + 1バイト) を除去
            if (b >= 0xF0 && b <= 0xF9 && i + 1 < raw.Length)
            {
                i += 2;
                continue;
            }

            // Shift_JIS 2バイト文字はそのまま保持
            if ((b >= 0x81 && b <= 0x9F) || (b >= 0xE0 && b <= 0xEF))
            {
                if (i + 1 < raw.Length)
                {
                    cleaned.Add(b);
                    cleaned.Add(raw[i + 1]);
                    i += 2;
                    continue;
                }
            }

            cleaned.Add(b);
            i++;
        }

        string decoded = Encoding.GetEncoding(932).GetString(cleaned.ToArray());
        // ZMSC.HAS の prt_zmt は外字差し替えで「・-・・・・・」と出力して Z-MUSIC ロゴを描画する
        decoded = decoded.Replace("・-・・・・・", "Z-MUSIC ");
        return decoded;
    }

    private static List<CompileError> ParseCompileErrors(string consoleOutput, string defaultFileName)
    {
        var result = new List<CompileError>();
        if (string.IsNullOrEmpty(consoleOutput)) return result;

        string[] lines = consoleOutput.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        var regex = ErrorLineRegex();

        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) continue;

            var m = regex.Match(line);
            if (m.Success)
            {
                string fn = m.Groups[1].Value.Trim();
                int lineNo = int.TryParse(m.Groups[2].Value, out int n) ? n : 0;
                string msg = m.Groups[3].Value.Trim();
                result.Add(new CompileError(string.IsNullOrEmpty(fn) ? defaultFileName : fn, lineNo, msg));
            }
        }

        return result;
    }

    private static void WriteWavHeader(BinaryWriter bw, int sampleRate, short channels, short bitsPerSample, int totalFrames)
    {
        int dataSize = totalFrames * channels * (bitsPerSample / 8);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
    }

    [GeneratedRegex(@"^([^\t]+\.(?:zms|opm|ZMS|OPM))\t+(\d+)\t+(.+)$")]
    private static partial Regex ErrorLineRegex();
}
