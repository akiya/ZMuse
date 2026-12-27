using System.Text;
using ZMuse.Core.ZMusic;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
if (!Directory.Exists(Path.Combine(root, "ZMUSIC")))
{
    root = Environment.CurrentDirectory;
}

string zmusicX = Path.Combine(root, "ZMUSIC", "Ver2", "ZMSC208X", "ZMUSIC.X");
string workDir = Path.Combine(root, "work");
Directory.CreateDirectory(workDir);

if (!File.Exists(zmusicX))
{
    Console.Error.WriteLine($"ZMUSIC.X が見つかりません: {zmusicX}");
    return 1;
}

Console.WriteLine($"=== ZMUSIC v2 コアエンジン PoC 検証 ===");
Console.WriteLine($"ワークスペース: {root}");
Console.WriteLine($"ZMUSIC.X: {zmusicX}");
Console.WriteLine();

// 1. 正常系テスト（3曲）
var targets = new (string Name, string RelPath, bool PolyMode, string WavName)[]
{
    ("TQ31_TITLE", @"ZMUSIC\Ver2\TQ31_TITLE.ZMS", false, "tq31_title.wav"),
    ("BF07_", @"ZMUSIC\Sample\BF07_\BF07_.ZMS", false, "bf07.wav"),
    ("AB2_City202", @"ZMUSIC\Sample\AB2_CITY\AB2_City202.ZMS", false, "ab2_city202.wav"),
};

bool testZpcnv = args.Contains("--test-zpcnv");
if (testZpcnv)
{
    Console.WriteLine("=== ZPCNV.R (CNF -> ZPD) 動作検証 ===");
    string zpcnvR = Path.Combine(root, "ZMUSIC", "Ver2", "ZMSC208X", "ZPCNV.R");
    if (!File.Exists(zpcnvR))
    {
        Console.Error.WriteLine($"ZPCNV.R が見つかりません: {zpcnvR}");
        return 1;
    }

    int failures = 0;

    // テスト1: GR2TTN.CNF (ピッチシフト・ミックス・カット・3バンク)
    string gr2Cnf = Path.Combine(root, "ZMUSIC", "Sample", "GR2TTN", "GR2TTN.CNF");
    string gr2Out = Path.Combine(workDir, "test_gr2ttn.zpd");
    string gr2Ref = Path.Combine(root, "ZMUSIC", "Sample", "GR2TTN", "GR2TTN.ZPD");
    Console.WriteLine();
    Console.WriteLine($"[テスト1] GR2TTN.CNF -> {gr2Out}");
    if (File.Exists(gr2Cnf))
    {
        var r1 = ZpcnvRunner.Convert(gr2Cnf, gr2Out, zpcnvR);
        Console.WriteLine($"  Success={r1.Success}, Cancelled={r1.Cancelled}, RC={r1.ReturnCode}, Size={r1.ZpdBytes.Length:N0} bytes, Elapsed={r1.ElapsedMilliseconds:F1}ms");
        foreach (var line in r1.ConsoleOutput.Replace("\r\n", "\n").Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(line)) Console.WriteLine($"    | {line}");
        }
        if (!r1.Success) failures++;
        if (r1.Success && File.Exists(gr2Ref))
        {
            byte[] refBytes = File.ReadAllBytes(gr2Ref);
            bool exact = r1.ZpdBytes.AsSpan().SequenceEqual(refBytes);
            Console.WriteLine($"  参照 ZPD 比較 ({refBytes.Length:N0} bytes): 完全一致={exact}");
            if (!exact)
            {
                int diffPos = FirstDiffIndex(r1.ZpdBytes, refBytes);
                Console.WriteLine($"    先頭差異位置: 0x{diffPos:X}");
            }
        }
    }
    else
    {
        Console.WriteLine("  スキップ: GR2TTN.CNF が見つかりません");
    }

    // テスト2: TQ_ADP.CNF + 環境変数 zmusic による PCM フォルダ解決
    string tqCnf = Path.Combine(workDir, "TQ", "TQ_ADP.CNF");
    string tqAdpcmDir = Path.Combine(workDir, "TQ", "adpcm");
    string tqOut = Path.Combine(workDir, "test_tq_adp.zpd");
    string tqRef = Path.Combine(workDir, "TQ", "TQ_ADP.ZPD");
    Console.WriteLine();
    Console.WriteLine($"[テスト2] TQ_ADP.CNF (zmusic={tqAdpcmDir}) -> {tqOut}");
    if (File.Exists(tqCnf) && Directory.Exists(tqAdpcmDir))
    {
        var r2 = ZpcnvRunner.Convert(tqCnf, tqOut, zpcnvR, zmusicEnvPaths: tqAdpcmDir);
        Console.WriteLine($"  Success={r2.Success}, Cancelled={r2.Cancelled}, RC={r2.ReturnCode}, Size={r2.ZpdBytes.Length:N0} bytes, Elapsed={r2.ElapsedMilliseconds:F1}ms");
        foreach (var line in r2.ConsoleOutput.Replace("\r\n", "\n").Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(line)) Console.WriteLine($"    | {line}");
        }
        if (!r2.Success) failures++;
        if (r2.Success && File.Exists(tqRef))
        {
            byte[] refBytes = File.ReadAllBytes(tqRef);
            bool exact = r2.ZpdBytes.AsSpan().SequenceEqual(refBytes);
            Console.WriteLine($"  参照 ZPD 比較 ({refBytes.Length:N0} bytes): 完全一致={exact}");
            if (!exact)
            {
                int diffPos = FirstDiffIndex(r2.ZpdBytes, refBytes);
                Console.WriteLine($"    先頭差異位置: 0x{diffPos:X}");
            }
        }
    }
    else
    {
        Console.WriteLine("  スキップ: TQ_ADP.CNF または adpcm ディレクトリが見つかりません");
    }

    // テスト3: CancellationToken によるキャンセル検証
    Console.WriteLine();
    Console.WriteLine("[テスト3] CancellationToken キャンセル検証");
    if (File.Exists(gr2Cnf))
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r3 = ZpcnvRunner.Convert(gr2Cnf, Path.Combine(workDir, "test_cancel.zpd"), zpcnvR, cancellationToken: cts.Token);
        Console.WriteLine($"  Cancelled={r3.Cancelled}, Success={r3.Success}, Elapsed={r3.ElapsedMilliseconds:F1}ms");
        if (!r3.Cancelled || r3.Success) failures++;
    }

    // テスト4: ZMUSIC.X で環境変数 zmusic を渡しても正常にコンパイル・再生初期化できること
    Console.WriteLine();
    Console.WriteLine("[テスト4] ZMUSIC.X 環境変数 zmusic 受け渡し確認");
    string bfCheck = Path.Combine(root, @"ZMUSIC\Sample\BF07_\BF07_.ZMS");
    if (File.Exists(bfCheck))
    {
        var crEnv = ZmsV2Engine.Compile(bfCheck, zmusicX, zmusicEnvPaths: tqAdpcmDir);
        Console.WriteLine($"  Compile(with zmusic env): Success={crEnv.Success}, ZMD={crEnv.ZmdBytes.Length} bytes");
        if (!crEnv.Success) failures++;
    }

    Console.WriteLine();
    Console.WriteLine($"=== 検証完了 (失敗={failures}) ===");
    return failures == 0 ? 0 : 1;

    static int FirstDiffIndex(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            if (a[i] != b[i]) return i;
        }
        return n;
    }
}

bool verifyFixes = args.Contains("--verify-fixes");
if (verifyFixes)
{
    Console.WriteLine("[検証] TQ35_P8.ZMS (8bit Signed PCM) & コンソールログ整形 & チャンネルモニタ状態");
    // ワークディレクトリ配下のテスト用 ZMS ファイルを相対的に解決する
    string tqPath = Path.Combine(workDir, "1", "PCM8", "TQ35_P8.ZMS");
    if (File.Exists(tqPath))
    {
        var cr = ZmsV2Engine.Compile(tqPath, zmusicX);
        Console.WriteLine($"  TQ35_P8 Compile: Success={cr.Success}, ZMD={cr.ZmdBytes.Length} bytes, Errors={cr.Errors.Count}");
        Console.WriteLine($"  ESC残存={cr.ConsoleOutput.Contains('\x1B')}, ログ:");
        foreach (var l in cr.ConsoleOutput.Replace("\r\n", "\n").Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(l)) Console.WriteLine($"    | {l}");
        }

        if (cr.Success && cr.ZmdInfo != null)
        {
            string outWav = Path.Combine(workDir, "tq35_p8_test.wav");
            using var eng = new ZmsV2Engine();
            eng.LoadAndPlay(cr.ZmdBytes, Path.GetDirectoryName(tqPath)!, zmusicX, cr.SourceMap, false, 44100);
            short[] buf = new short[44100 * 2];
            short peak = 0;
            using (var fs = File.Create(outWav))
            using (var bw = new BinaryWriter(fs))
            {
                WriteWavHeader(bw, 44100, 2, 16, 44100 * 10);
                for (int s = 0; s < 10; s++)
                {
                    eng.RenderSamples(buf, 44100, 1.0);
                    for (int i = 0; i < buf.Length; i++)
                    {
                        short abs = buf[i] == short.MinValue ? short.MaxValue : Math.Abs(buf[i]);
                        if (abs > peak) peak = abs;
                        bw.Write(buf[i]);
                    }
                    if (s == 1 || s == 3)
                    {
                        var ms = eng.GetChannelMonitorStates();
                        var active = ms.Where(m => m.KeyOnSerial > 0).Select(m => $"{(m.IsPcm ? "PCM" : "FM")}{m.ChannelIndex + 1}(n={m.MidiNote},on={m.IsKeyOn},cnt={m.KeyOnSerial})");
                        Console.WriteLine($"    t={s + 1}s monitor: {string.Join(", ", active)}");
                    }
                }
            }
            Console.WriteLine($"  TQ35_P8 WAV: {outWav} (peak={peak}, PCM8 KeyOn={eng.Pcm8KeyOnCount})");
        }
    }

    string bfPath = Path.Combine(root, @"ZMUSIC\Sample\BF07_\BF07_.ZMS");
    if (File.Exists(bfPath))
    {
        var cr = ZmsV2Engine.Compile(bfPath, zmusicX);
        Console.WriteLine($"  BF07_ Compile: Success={cr.Success}, ESC残存={cr.ConsoleOutput.Contains('\x1B')}");
        foreach (var l in cr.ConsoleOutput.Replace("\r\n", "\n").Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(l)) Console.WriteLine($"    | {l}");
        }
        using var eng = new ZmsV2Engine();
        eng.LoadAndPlay(cr.ZmdBytes, Path.GetDirectoryName(bfPath)!, zmusicX, cr.SourceMap, false, 44100);
        short[] buf = new short[44100 * 2];
        eng.RenderSamples(buf, 44100, 1.0);
        eng.RenderSamples(buf, 44100, 1.0);
        var ms = eng.GetChannelMonitorStates();
        var fmActive = ms.Take(8).Where(m => m.KeyOnSerial > 0).Select(m => $"FM{m.ChannelIndex + 1}(midi={m.MidiNote},on={m.IsKeyOn},cnt={m.KeyOnSerial})");
        Console.WriteLine($"  BF07_ t=2s FM monitor: {string.Join(", ", fmActive)}");

        // SkipToZmdOffset 直後の音漏れ検証（中盤へスキップ後、直後 10ms はキーオンが残っていない／通常通り立ち上がること）
        using var skipEng = new ZmsV2Engine();
        skipEng.LoadAndPlay(cr.ZmdBytes, Path.GetDirectoryName(bfPath)!, zmusicX, cr.SourceMap, false, 44100);
        var trk0 = cr.ZmdInfo!.Tracks[0];
        int targetOff = trk0.DataOffset + trk0.DataLength / 2;
        var sr = skipEng.SkipToZmdOffset(trk0.TrackIndex, targetOff, 120.0);
        short[] afterSkip10ms = new short[441 * 2];
        skipEng.RenderSamples(afterSkip10ms, 441, 1.0);
        short peak10ms = afterSkip10ms.Max(v => v == short.MinValue ? short.MaxValue : Math.Abs(v));
        short[] afterSkip1s = new short[44100 * 2];
        skipEng.RenderSamples(afterSkip1s, 44100, 1.0);
        short peak1s = afterSkip1s.Max(v => v == short.MinValue ? short.MaxValue : Math.Abs(v));
        Console.WriteLine($"  BF07_ Skip直後検証: Reached={sr.Reached}, wall={sr.ElapsedWallMilliseconds:F1}ms, 直後10ms peak={peak10ms}, 次1s peak={peak1s}");

        // TryFindPlaybackStart の 3 ケース検証（A: MML行, B: コメント/音色行→次MML, C: 末尾→false）
        if (cr.SourceMap != null)
        {
            bool okA = cr.SourceMap.TryFindPlaybackStart(cr.ZmdInfo!, 82, 1, out int trkA, out int offA, out int lineA);
            bool okB = cr.SourceMap.TryFindPlaybackStart(cr.ZmdInfo!, 10, 1, out int trkB, out int offB, out int lineB);
            bool okC = cr.SourceMap.TryFindPlaybackStart(cr.ZmdInfo!, 9999, 1, out int trkC, out int offC, out int lineC);
            Console.WriteLine($"  TryFindPlaybackStart A(L82): found={okA}, trk={trkA + 1}, off=0x{offA:X4}, resolvedLine={lineA}");
            Console.WriteLine($"  TryFindPlaybackStart B(L10): found={okB}, trk={trkB + 1}, off=0x{offB:X4}, resolvedLine={lineB}");
            Console.WriteLine($"  TryFindPlaybackStart C(末尾): found={okC}, trk={trkC + 1}, off={offC}, resolvedLine={lineC}");

            // ケース D: BF07_.ZMS 86行目 (t1)[loop] はスキップされて次の音符行 (L89) が選ばれること
            bool okD = cr.SourceMap.TryFindPlaybackStart(cr.ZmdInfo!, 86, 1, out int trkD, out int offD, out int lineD);
            Console.WriteLine($"  TryFindPlaybackStart D(L86 [loop]): found={okD}, trk={trkD + 1}, off=0x{offD:X4}, resolvedLine={lineD}");
            if (okD)
            {
                using var loopSkip = new ZmsV2Engine();
                loopSkip.LoadAndPlay(cr.ZmdBytes, Path.GetDirectoryName(bfPath)!, zmusicX, cr.SourceMap, false, 44100);
                var lr = loopSkip.SkipToZmdOffset(trkD, offD);
                Console.WriteLine($"    Skip結果: Reached={lr.Reached}, wall={lr.ElapsedWallMilliseconds:F1}ms");
            }

            // ケース E: 直接 Trk1 末尾付近 ([loop] 相当の到達不能オフセット) を渡した場合に安全弁で短時間脱出すること
            using var unreachableSkip = new ZmsV2Engine();
            unreachableSkip.LoadAndPlay(cr.ZmdBytes, Path.GetDirectoryName(bfPath)!, zmusicX, cr.SourceMap, false, 44100);
            int unreachableOff = trk0.DataOffset + trk0.DataLength - 2;
            var ur = unreachableSkip.SkipToZmdOffset(trk0.TrackIndex, unreachableOff);
            Console.WriteLine($"  到達不能オフセット安全弁検証 (Trk1 -> 0x{unreachableOff:X4}): Reached={ur.Reached}, wall={ur.ElapsedWallMilliseconds:F1}ms, audio={ur.ElapsedAudioSeconds:F1}s");
        }
    }

    // dq3_18.zms 134行目からの長尺スキップ検証
    string dq18Path = Path.Combine(root, @"ZMUSIC\Sample\DQ3_ALL\dq3_18.zms");
    if (File.Exists(dq18Path))
    {
        var cr18 = ZmsV2Engine.Compile(dq18Path, zmusicX);
        Console.WriteLine($"  dq3_18 Compile: Success={cr18.Success}, ZMD={cr18.ZmdBytes.Length} bytes");
        if (cr18.Success && cr18.SourceMap != null && cr18.ZmdInfo != null)
        {
            bool ok18 = cr18.SourceMap.TryFindPlaybackStart(cr18.ZmdInfo, 134, 1, out int trk18, out int off18, out int line18);
            Console.WriteLine($"  dq3_18 L134 TryFindPlaybackStart: found={ok18}, trk={trk18 + 1}, off=0x{off18:X4}, resolvedLine={line18}");
            if (ok18)
            {
                using var eng18 = new ZmsV2Engine();
                eng18.LoadAndPlay(cr18.ZmdBytes, Path.GetDirectoryName(dq18Path)!, zmusicX, cr18.SourceMap, false, 44100);
                var r18 = eng18.SkipToZmdOffset(trk18, off18);
                short[] buf18 = new short[44100 * 2];
                eng18.RenderSamples(buf18, 44100, 1.0);
                short peak18 = buf18.Max(v => v == short.MinValue ? short.MaxValue : Math.Abs(v));
                Console.WriteLine($"    dq3_18 L134 Skip: Reached={r18.Reached}, audio={r18.ElapsedAudioSeconds:F2}s, wall={r18.ElapsedWallMilliseconds:F1}ms, 速度={r18.SpeedMultiplier:F1}x, 到達=0x{r18.FinalZmdOffset:X4}, 次1s peak={peak18}, snap={eng18.SnapshotCount}");
            }

            // 連符トレース検証: dq3_18.zms L149 ({cfa<cfc>af...}1) にマップされた ZMD バイトが {} 内の各音符を指すことを確認
            var trk2 = cr18.ZmdInfo.Tracks[1];
            var l149Tokens = new List<string>();
            for (int off = trk2.DataOffset; off < trk2.DataOffset + trk2.DataLength && l149Tokens.Count < 18; off++)
            {
                if (cr18.SourceMap.TryGetSourceLocation(off, out var loc, trk2.DataOffset) && loc.Line == 149)
                {
                    var hr = cr18.SourceMap.GetHighlightRange(loc);
                    string lineText = cr18.SourceMap.GetLineText(149);
                    string tok = (hr.CharStartInLine >= 0 && hr.CharStartInLine + hr.CharLength <= lineText.Length)
                        ? lineText.Substring(hr.CharStartInLine, hr.CharLength)
                        : "?";
                    l149Tokens.Add($"[{tok}]");
                }
            }
            Console.WriteLine($"  dq3_18 L149 連符マップ先頭18バイト: {string.Join("", l149Tokens)}");
        }
    }

    return 0;
}

bool seekOnly = args.Contains("--seek-only");
if (!seekOnly)
{
foreach (var t in targets)
{
    Console.WriteLine($"------------------------------------------------------------");
    Console.WriteLine($"[テスト] {t.Name} ({t.RelPath})");
    string zmsPath = Path.Combine(root, t.RelPath);
    if (!File.Exists(zmsPath))
    {
        Console.WriteLine($"  スキップ: ファイルが見つかりません ({zmsPath})");
        continue;
    }

    var cr = ZmsV2Engine.Compile(zmsPath, zmusicX);
    Console.WriteLine($"  コンパイル: Success={cr.Success}, ReturnCode={cr.ReturnCode}, ZMD={cr.ZmdBytes.Length} bytes, Errors={cr.Errors.Count}");
    if (cr.Errors.Count > 0)
    {
        foreach (var e in cr.Errors)
            Console.WriteLine($"    ERR: {e.FileName}:{e.Line} {e.Message}");
    }
    if (!cr.Success || cr.ZmdInfo == null || cr.SourceMap == null)
    {
        Console.WriteLine("  コンソール出力:");
        Console.WriteLine(cr.ConsoleOutput);
        continue;
    }

    Console.WriteLine($"  コメント: {cr.ZmdInfo.Comment}");
    Console.WriteLine($"  ソースマップ全体: {cr.SourceMap.MappedByteCount}/{cr.SourceMap.ZmdLength} bytes マップ済み");
    foreach (var trk in cr.ZmdInfo.Tracks)
    {
        var (mapped, total) = cr.SourceMap.GetTrackCoverage(trk);
        double pct = total > 0 ? 100.0 * mapped / total : 0;
        Console.WriteLine($"    Trk{trk.TrackIndex + 1,2} ({trk.ChannelLabel,-10}): offset=0x{trk.DataOffset:X4}, len={trk.DataLength,5}, map={mapped}/{total} ({pct:F1}%)");
    }

    // WAV レンダリング（10 秒）
    const int sampleRate = 44100;
    const int seconds = 10;
    string baseDir = Path.GetDirectoryName(zmsPath)!;
    string wavPath = Path.Combine(workDir, t.WavName);

    using var engine = new ZmsV2Engine();
    engine.LoadAndPlay(cr.ZmdBytes, baseDir, zmusicX, cr.SourceMap, t.PolyMode, sampleRate);

    short[] chunk = new short[sampleRate * 2]; // 1秒分
    short peak = 0;
    var traceLogs = new List<string>();

    using (var fs = File.Create(wavPath))
    using (var bw = new BinaryWriter(fs))
    {
        WriteWavHeader(bw, sampleRate, 2, 16, sampleRate * seconds);

        for (int s = 0; s < seconds; s++)
        {
            engine.RenderSamples(chunk, sampleRate, 1.0);
            for (int i = 0; i < chunk.Length; i++)
            {
                short abs = chunk[i] == short.MinValue ? short.MaxValue : Math.Abs(chunk[i]);
                if (abs > peak) peak = abs;
                bw.Write(chunk[i]);
            }

            if (s < 5)
            {
                var states = engine.GetTrackStates();
                var top = states.Take(3).Select(st =>
                    st.Location.HasValue
                        ? $"{st.ChannelLabel}@L{st.Location.Value.Line}:{st.Location.Value.Column}[{st.Snippet}]"
                        : $"{st.ChannelLabel}@off=0x{st.ZmdOffset:X4}(未マップ)");
                traceLogs.Add($"    t={s + 1}s: {string.Join(" | ", top)}");
            }
        }
    }

    Console.WriteLine($"  WAV 出力: {wavPath} (peak={peak}, OPM書込={engine.OpmWriteCount}, FM KeyOn={engine.FmKeyOnCount}, PCM8 KeyOn={engine.Pcm8KeyOnCount})");
    Console.WriteLine("  演奏トレース (先頭5秒・先頭3トラック):");
    foreach (var log in traceLogs) Console.WriteLine(log);

    // スキップ再生テスト（最初のトラックの中盤オフセットへスキップ）
    var targetTrack = cr.ZmdInfo.Tracks[0];
    int midTarget = targetTrack.DataOffset + targetTrack.DataLength / 2;
    using var skipEngine = new ZmsV2Engine();
    skipEngine.LoadAndPlay(cr.ZmdBytes, baseDir, zmusicX, cr.SourceMap, t.PolyMode, sampleRate);
    var skipRes = skipEngine.SkipToZmdOffset(targetTrack.TrackIndex, midTarget, 120.0);
    Console.WriteLine($"  スキップ検証 (Trk1 -> 0x{midTarget:X4}): Reached={skipRes.Reached}, 曲内={skipRes.ElapsedAudioSeconds:F2}s, 実時間={skipRes.ElapsedWallMilliseconds:F1}ms, 速度={skipRes.SpeedMultiplier:F1}x, 到達=0x{skipRes.FinalZmdOffset:X4}");
}
}

// 2. 異常系テスト（意図的な構文エラー）
Console.WriteLine();
Console.WriteLine("------------------------------------------------------------");
Console.WriteLine("[テスト] スナップショット・5秒戻る/進む シーク検証 (BF07_.ZMS)");
string bfZms = Path.Combine(root, @"ZMUSIC\Sample\BF07_\BF07_.ZMS");
if (File.Exists(bfZms))
{
    string bfText = Encoding.GetEncoding(932).GetString(File.ReadAllBytes(bfZms));
    var crText = ZmsV2Engine.CompileFromText(bfText, "BF07_.ZMS", Path.GetDirectoryName(bfZms)!, zmusicX);
    Console.WriteLine($"  CompileFromText: Success={crText.Success}, ZMD={crText.ZmdBytes.Length} bytes");
    if (crText.Success && crText.SourceMap != null && crText.ZmdInfo != null)
    {
        int sampleTrk = crText.SourceMap.FindTrackIndexAtLine(82);
        Console.WriteLine($"  FindTrackIndexAtLine(82) => Trk{sampleTrk + 1}");

        using var seekEng = new ZmsV2Engine();
        seekEng.LoadAndPlay(crText.ZmdBytes, Path.GetDirectoryName(bfZms)!, zmusicX, crText.SourceMap, false, 44100);
        short[] buf = new short[44100 * 2];

        // 15秒再生してスナップショットを蓄積
        for (int s = 0; s < 15; s++)
        {
            seekEng.RenderSamples(buf, 44100, 1.0);
        }
        var st15 = seekEng.GetTrackStates()[0];
        Console.WriteLine($"  15s 到達: pos={seekEng.PositionSeconds:F2}s, snap={seekEng.SnapshotCount}, FM1={st15.Location?.Line}:{st15.Location?.Column}, range={st15.Range} [{st15.Snippet}]");

        // 5秒戻る (15s -> 10s)
        var back = seekEng.SeekToSeconds(10.0);
        seekEng.RenderSamples(buf, 44100, 1.0);
        short peakBack = buf.Max(v => v == short.MinValue ? short.MaxValue : Math.Abs(v));
        var st10 = seekEng.GetTrackStates()[0];
        Console.WriteLine($"  5秒戻る(->10s): actual={back.ActualSeconds:F2}s, wall={back.ElapsedWallMilliseconds:F1}ms, usedSnap={back.UsedSnapshot}@{back.SnapshotSeconds:F1}s, +1s後peak={peakBack}, FM1={st10.Location?.Line}:{st10.Location?.Column} [{st10.Snippet}]");

        // 5秒進む (-> 16s)
        var fwd = seekEng.SeekToSeconds(16.0);
        seekEng.RenderSamples(buf, 44100, 1.0);
        short peakFwd = buf.Max(v => v == short.MinValue ? short.MaxValue : Math.Abs(v));
        var st16 = seekEng.GetTrackStates()[0];
        Console.WriteLine($"  5秒進む(->16s): actual={fwd.ActualSeconds:F2}s, wall={fwd.ElapsedWallMilliseconds:F1}ms, usedSnap={fwd.UsedSnapshot}@{fwd.SnapshotSeconds:F1}s, +1s後peak={peakFwd}, FM1={st16.Location?.Line}:{st16.Location?.Column} [{st16.Snippet}]");

        // 先頭へ戻る (-> 0s)
        var zero = seekEng.SeekToSeconds(0.0);
        var st0 = seekEng.GetTrackStates()[0];
        Console.WriteLine($"  先頭へ(->0s): actual={zero.ActualSeconds:F2}s, wall={zero.ElapsedWallMilliseconds:F1}ms, usedSnap={zero.UsedSnapshot}@{zero.SnapshotSeconds:F1}s, FM1={st0.Location?.Line}:{st0.Location?.Column} [{st0.Snippet}]");
    }
}

Console.WriteLine();
Console.WriteLine("------------------------------------------------------------");
Console.WriteLine("[テスト] 構文エラー捕捉 (work/err_test.zms)");
string errZmsPath = Path.Combine(workDir, "err_test.zms");
string errSource = "(i)\r\n(b0)\r\n(m1,1000)(a FM1,1)\r\n(t1) o4 cde @INVALID_CMD\r\n";
File.WriteAllBytes(errZmsPath, Encoding.GetEncoding(932).GetBytes(errSource));
var errRes = ZmsV2Engine.Compile(errZmsPath, zmusicX);
Console.WriteLine($"  Success={errRes.Success}, ReturnCode={errRes.ReturnCode}, Errors={errRes.Errors.Count}");
foreach (var e in errRes.Errors)
{
    Console.WriteLine($"    ERR: {e.FileName}:{e.Line} {e.Message}");
}
if (errRes.Errors.Count == 0)
{
    Console.WriteLine("  生コンソール出力:");
    Console.WriteLine(errRes.ConsoleOutput);
}

Console.WriteLine();
Console.WriteLine("=== 検証完了 ===");
return 0;

static void WriteWavHeader(BinaryWriter bw, int sampleRate, short channels, short bitsPerSample, int totalFrames)
{
    int dataSize = totalFrames * channels * (bitsPerSample / 8);
    bw.Write(Encoding.ASCII.GetBytes("RIFF"));
    bw.Write(36 + dataSize);
    bw.Write(Encoding.ASCII.GetBytes("WAVE"));
    bw.Write(Encoding.ASCII.GetBytes("fmt "));
    bw.Write(16);
    bw.Write((short)1); // PCM
    bw.Write(channels);
    bw.Write(sampleRate);
    bw.Write(sampleRate * channels * (bitsPerSample / 8));
    bw.Write((short)(channels * (bitsPerSample / 8)));
    bw.Write(bitsPerSample);
    bw.Write(Encoding.ASCII.GetBytes("data"));
    bw.Write(dataSize);
}
