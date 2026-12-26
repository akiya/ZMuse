#nullable enable
using System.Text;
using System.Text.RegularExpressions;

namespace ZMuse.Core.ZMusic;

/// <summary>
/// エディタ上でのハイライト範囲（行内の UTF-16 文字位置基準）。
/// 改行コード（CRLF/LF）の違いに影響されないよう行番号と行内文字オフセットで表現する。
/// </summary>
public readonly record struct HighlightRange(int Line, int CharStartInLine, int CharLength);

/// <summary>
/// ZMS ソースファイル内の位置情報。
/// </summary>
/// <param name="ByteOffset">Shift_JIS 生バイト列における先頭からのオフセット（0-based）</param>
/// <param name="Line">行番号（1-based）</param>
/// <param name="Column">列番号（1-based、Shift_JIS バイト単位）</param>
public readonly record struct SourceLocation(int ByteOffset, int Line, int Column);

/// <summary>
/// ZMD バイナリオフセット ⇔ ZMS ソース位置の双方向マップ。
/// ZMUSIC.X を一切改変せず、nise68 のメモリ書き込み・DMA・ファイル入出力フックから構築する。
/// </summary>
public sealed partial class ZmsSourceMap
{
    private static readonly Encoding Sjis = Encoding.GetEncoding(932);

    private readonly int[] _zmdToSrcByteOffset;
    private readonly int[] _lineStartByteOffsets;
    private readonly byte[] _zmsBytes;
    private readonly string[] _lines;

    /// <summary>ZMD 全体のバイト数。</summary>
    public int ZmdLength => _zmdToSrcByteOffset.Length;

    /// <summary>ソースに紐付けられたバイト数（統計用）。</summary>
    public int MappedByteCount { get; }

    /// <summary>
    /// ソースマップを構築する。
    /// </summary>
    /// <param name="zmsBytes">元の ZMS ファイルの生バイト列（Shift_JIS）</param>
    /// <param name="zmdToSrcByteOffset">ZMD 各バイトに対応する ZMS バイトオフセット（未対応は -1）</param>
    public ZmsSourceMap(byte[] zmsBytes, int[] zmdToSrcByteOffset)
    {
        _zmsBytes = zmsBytes;
        _zmdToSrcByteOffset = zmdToSrcByteOffset;

        var starts = new List<int> { 0 };
        for (int i = 0; i < zmsBytes.Length; i++)
        {
            if (zmsBytes[i] == (byte)'\n' && i + 1 <= zmsBytes.Length)
            {
                starts.Add(i + 1);
            }
        }
        _lineStartByteOffsets = starts.ToArray();

        string fullText = Sjis.GetString(zmsBytes);
        _lines = fullText.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

        int mapped = 0;
        for (int i = 0; i < zmdToSrcByteOffset.Length; i++)
        {
            if (zmdToSrcByteOffset[i] >= 0) mapped++;
        }
        MappedByteCount = mapped;
    }

    /// <summary>
    /// 指定された ZMD オフセットに対応する ZMS ソース位置を取得する。
    /// </summary>
    /// <param name="zmdOffset">ZMD ファイル先頭からのオフセット</param>
    /// <param name="location">見つかったソース位置</param>
    /// <param name="trackDataStart">
    /// トラックデータ開始オフセット。未マップ位置に当たった場合、この範囲内で直前のマップ済み位置へ遡る。
    /// </param>
    public bool TryGetSourceLocation(int zmdOffset, out SourceLocation location, int trackDataStart = 0)
    {
        location = default;
        if (_zmdToSrcByteOffset.Length == 0) return false;

        int idx = Math.Clamp(zmdOffset, 0, _zmdToSrcByteOffset.Length - 1);
        int floor = Math.Clamp(trackDataStart, 0, idx);

        for (int i = idx; i >= floor; i--)
        {
            int srcOff = _zmdToSrcByteOffset[i];
            if (srcOff >= 0)
            {
                location = ByteOffsetToLocation(srcOff);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 指定されたトラックデータ範囲内で、ZMS ソースのバイトオフセットに最も近い（以降または直前の）ZMD オフセットを探す。
    /// カーソル位置からの途中再生に使用する。
    /// </summary>
    public bool TryFindZmdOffsetForSource(ZmdTrackInfo track, int targetSrcByteOffset, out int zmdOffset)
    {
        zmdOffset = -1;
        int start = Math.Clamp(track.DataOffset, 0, _zmdToSrcByteOffset.Length);
        int end = Math.Clamp(track.DataOffset + track.DataLength, start, _zmdToSrcByteOffset.Length);

        int bestExactOrAfter = -1;
        int bestExactOrAfterSrc = int.MaxValue;
        int lastBefore = -1;
        int lastBeforeSrc = -1;

        for (int i = start; i < end; i++)
        {
            int src = _zmdToSrcByteOffset[i];
            if (src < 0) continue;

            if (src >= targetSrcByteOffset && src < bestExactOrAfterSrc)
            {
                bestExactOrAfterSrc = src;
                bestExactOrAfter = i;
            }
            if (src <= targetSrcByteOffset && src >= lastBeforeSrc)
            {
                lastBeforeSrc = src;
                lastBefore = i;
            }
        }

        if (bestExactOrAfter >= 0)
        {
            zmdOffset = bestExactOrAfter;
            return true;
        }
        if (lastBefore >= 0)
        {
            zmdOffset = lastBefore;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 指定した行・列以降で最も近い MML コマンドのトラックおよび ZMD オフセットを検索する。
    /// 指定行に MML が無い場合は次の MML 行へフォールバックし、以降に無ければ false（先頭再生）を返す。
    /// </summary>
    public bool TryFindPlaybackStart(
        ZmdInfo zmdInfo,
        int startLine1Based,
        int startCharCol1Based,
        out int trackIndex,
        out int zmdOffset,
        out int resolvedLine)
    {
        trackIndex = -1;
        zmdOffset = -1;
        resolvedLine = -1;

        if (_zmdToSrcByteOffset.Length == 0 || zmdInfo.Tracks.Count == 0)
        {
            return false;
        }

        int targetByteOff = GetByteOffsetFromLineAndCharCol(startLine1Based, startCharCol1Based);

        int bestSrc = int.MaxValue;
        int bestTrk = -1;
        int bestOff = -1;
        var linePlayableCache = new Dictionary<int, bool>();

        foreach (var trk in zmdInfo.Tracks)
        {
            int start = Math.Clamp(trk.DataOffset, 0, _zmdToSrcByteOffset.Length);
            int end = Math.Clamp(trk.DataOffset + trk.DataLength, start, _zmdToSrcByteOffset.Length);

            for (int i = start; i < end; i++)
            {
                int src = _zmdToSrcByteOffset[i];
                if (src < targetByteOff) continue;
                if (src >= bestSrc) continue;

                int lineNo = ByteOffsetToLocation(src).Line;
                if (!linePlayableCache.TryGetValue(lineNo, out bool playable))
                {
                    playable = HasPlayableNoteOrRest(GetLineText(lineNo));
                    linePlayableCache[lineNo] = playable;
                }
                if (!playable) continue;

                bestSrc = src;
                bestTrk = trk.TrackIndex;
                bestOff = i;
                if (src == targetByteOff)
                {
                    break;
                }
            }
        }

        if (bestTrk >= 0)
        {
            trackIndex = bestTrk;
            zmdOffset = bestOff;
            resolvedLine = ByteOffsetToLocation(bestSrc).Line;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 指定行に演奏可能な音符（a〜g）または休符（r）が含まれるか判定する。
    /// コメント・括弧コマンド・角括弧コマンド（[loop] 等）・@コマンドは除外する。
    /// </summary>
    private static bool HasPlayableNoteOrRest(string line)
    {
        if (string.IsNullOrEmpty(line)) return false;

        int commentIdx = line.IndexOf('/');
        string code = commentIdx >= 0 ? line[..commentIdx] : line;
        if (string.IsNullOrWhiteSpace(code)) return false;

        // (...)・[...]・@コマンドを除去して判定
        code = ParenCmdRegex().Replace(code, " ");
        code = BracketCmdRegex().Replace(code, " ");
        code = AtCmdRegex().Replace(code, " ");

        return NoteOrRestRegex().IsMatch(code);
    }

    /// <summary>
    /// 指定された 1-based 行番号の先頭バイトオフセットを返す。
    /// </summary>
    public int GetLineStartByteOffset(int line1Based)
    {
        int idx = Math.Clamp(line1Based - 1, 0, _lineStartByteOffsets.Length - 1);
        return _lineStartByteOffsets[idx];
    }

    /// <summary>
    /// 1-based 行番号と 1-based UTF-16 文字位置から Shift_JIS バイトオフセットを計算する。
    /// </summary>
    public int GetByteOffsetFromLineAndCharCol(int line1Based, int charCol1Based)
    {
        int lineStart = GetLineStartByteOffset(line1Based);
        string line = GetLineText(line1Based);
        int charIdx = Math.Clamp(charCol1Based - 1, 0, line.Length);
        if (charIdx == 0) return lineStart;
        return lineStart + Sjis.GetByteCount(line.AsSpan(0, charIdx));
    }

    /// <summary>
    /// 指定行（1-based）から上方向へ直近の (tN) 指定を走査し、0-based トラックインデックスを返す。
    /// 見つからない場合は -1 を返す。
    /// </summary>
    public int FindTrackIndexAtLine(int line1Based)
    {
        var regex = TrackSelectRegex();
        int start = Math.Clamp(line1Based, 1, _lines.Length);
        for (int lineNo = start; lineNo >= 1; lineNo--)
        {
            string text = _lines[lineNo - 1];
            // コメント部分（/ 以降）を除外して走査
            int commentIdx = text.IndexOf('/');
            string code = commentIdx >= 0 ? text[..commentIdx] : text;
            var matches = regex.Matches(code);
            if (matches.Count > 0)
            {
                var last = matches[^1];
                if (int.TryParse(last.Groups[1].Value, out int trkNo) && trkNo >= 1)
                {
                    return trkNo - 1;
                }
            }
        }
        return -1;
    }

    /// <summary>
    /// SourceLocation から、エディタで視認しやすいトークン単位のハイライト範囲を計算する。
    /// ZMSC.HAS の a0 はコマンド読み進め直後を指すため、直前の音符／コマンドの先頭まで逆算する。
    /// </summary>
    public HighlightRange GetHighlightRange(SourceLocation loc)
    {
        string line = GetLineText(loc.Line);
        if (string.IsNullOrEmpty(line))
        {
            return new HighlightRange(loc.Line, 0, 1);
        }

        int lineStart = GetLineStartByteOffset(loc.Line);
        int byteLen = Math.Clamp(loc.ByteOffset - lineStart, 0, Math.Max(0, _zmsBytes.Length - lineStart));
        int charPos = Sjis.GetString(_zmsBytes, lineStart, byteLen).Length;
        charPos = Math.Clamp(charPos, 0, line.Length);

        // 末尾の空白を戻す
        int end = charPos;
        while (end > 0 && (line[end - 1] == ' ' || line[end - 1] == '\t'))
        {
            end--;
        }
        if (end == 0)
        {
            return new HighlightRange(loc.Line, 0, Math.Min(1, line.Length));
        }

        // トークンの先頭を簡易逆算（音符+音長 / @コマンド / 数字付きコマンド / リピート記号）
        int start = end - 1;
        char last = line[start];

        if (start > 0 && ((line[start - 1] == '|' && last == ':') || (line[start - 1] == ':' && last == '|')))
        {
            start--;
        }
        else if (last == ']')
        {
            int open = line.LastIndexOf('[', start);
            if (open >= 0 && start - open <= 10) start = open;
        }
        else if (IsTokenTailChar(last))
        {
            // 末尾が音長・付点・臨時記号・数字列の場合のみ先頭まで巻き戻す
            while (start > 0 && IsTokenTailChar(line[start - 1]))
            {
                start--;
            }
            // 直前に @ やコマンド文字が付いていればそれも含める
            if (start > 0 && IsCommandHeadChar(line[start - 1]))
            {
                start--;
                if (start > 0 && line[start - 1] == '@')
                {
                    start--;
                }
            }
        }
        else if (start > 0 && line[start - 1] == '@')
        {
            // @k のような 1 文字 @ コマンドのみ '@' を含める（単独音符が連続する場合は前の音符を巻き込まない）
            start--;
        }

        int length = Math.Max(1, end - start);
        return new HighlightRange(loc.Line, start, length);
    }

    private static bool IsTokenTailChar(char c) =>
        (c >= '0' && c <= '9') || c == '.' || c == '+' || c == '-' || c == '#' || c == '^' || c == '%' || c == '*';

    private static bool IsCommandHeadChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '@' || c == '_';

    [GeneratedRegex(@"\(\s*[tT]\s*(\d+)\s*\)")]
    private static partial Regex TrackSelectRegex();

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex ParenCmdRegex();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex BracketCmdRegex();

    [GeneratedRegex(@"@[A-Za-z]?-?\d*")]
    private static partial Regex AtCmdRegex();

    [GeneratedRegex(@"[a-gA-GrR]")]
    private static partial Regex NoteOrRestRegex();

    /// <summary>
    /// バイトオフセットを行番号・列番号（ともに 1-based）に変換する。
    /// </summary>
    public SourceLocation ByteOffsetToLocation(int byteOffset)
    {
        int clamped = Math.Clamp(byteOffset, 0, _zmsBytes.Length);
        int idx = Array.BinarySearch(_lineStartByteOffsets, clamped);
        int lineIdx = idx >= 0 ? idx : (~idx) - 1;
        lineIdx = Math.Clamp(lineIdx, 0, _lineStartByteOffsets.Length - 1);
        int col = clamped - _lineStartByteOffsets[lineIdx] + 1;
        return new SourceLocation(clamped, lineIdx + 1, col);
    }

    /// <summary>
    /// 指定行（1-based）のテキストを取得する。
    /// </summary>
    public string GetLineText(int line1Based)
    {
        int idx = line1Based - 1;
        if (idx < 0 || idx >= _lines.Length) return string.Empty;
        return _lines[idx];
    }

    /// <summary>
    /// ソース位置付近の短いテキスト断片を返す（CLI 検証・デバッグ表示用）。
    /// </summary>
    public string GetSnippet(SourceLocation loc, int radius = 12)
    {
        string line = GetLineText(loc.Line);
        if (string.IsNullOrEmpty(line)) return string.Empty;

        // Shift_JIS バイト列 → 列の概算を文字位置へ変換
        int lineStart = GetLineStartByteOffset(loc.Line);
        int byteLen = Math.Clamp(loc.ByteOffset - lineStart, 0, Math.Max(0, _zmsBytes.Length - lineStart));
        int charCol = Sjis.GetString(_zmsBytes, lineStart, byteLen).Length;
        charCol = Math.Clamp(charCol, 0, line.Length);

        int s = Math.Max(0, charCol - radius);
        int e = Math.Min(line.Length, charCol + radius);
        string prefix = line[s..charCol];
        string suffix = line[charCol..e];
        return $"{prefix}»{suffix}";
    }

    /// <summary>
    /// トラック単位でどの程度のバイトがソースにマップされたか（%）を返す。
    /// </summary>
    public (int Mapped, int Total) GetTrackCoverage(ZmdTrackInfo track)
    {
        int start = Math.Clamp(track.DataOffset, 0, _zmdToSrcByteOffset.Length);
        int end = Math.Clamp(track.DataOffset + track.DataLength, start, _zmdToSrcByteOffset.Length);
        int mapped = 0;
        for (int i = start; i < end; i++)
        {
            if (_zmdToSrcByteOffset[i] >= 0) mapped++;
        }
        return (mapped, end - start);
    }

    /// <summary>
    /// コンパイル実行中の nise68 フックから ZMD → ZMS バイトオフセット表を収集するトラッカー。
    /// </summary>
    internal sealed class CompilerTracker
    {
        private readonly string _targetZmsFileName;
        private readonly string _targetZmdFileName;
        private readonly byte[] _zmsBytes;
        private readonly Dictionary<uint, int> _memToSrcOffset = new();
        private readonly Dictionary<uint, byte> _memLastWrittenByte = new();

        private uint _srcStart;
        private uint _srcEnd;
        private bool _hasSrcRange;

        private uint _zmdWriteAddr;
        private uint _zmdWriteSize;
        private bool _hasZmdWrite;

        // 最新の PokeB 書き込み時のソース位置を素早く引くための参照
        private readonly Func<uint> _getA0;

        public CompilerTracker(string zmsFileName, string zmdFileName, byte[] zmsBytes, Func<uint> getA0)
        {
            _targetZmsFileName = Path.GetFileName(zmsFileName).ToUpperInvariant();
            _targetZmdFileName = Path.GetFileName(zmdFileName).ToUpperInvariant();
            _zmsBytes = zmsBytes;
            _getA0 = getA0;
        }

        public void OnFileRead(string filename, uint memAddr, uint bytesRead)
        {
            string name = Path.GetFileName(filename).ToUpperInvariant();
            if (name == _targetZmsFileName)
            {
                _srcStart = memAddr;
                _srcEnd = memAddr + bytesRead;
                _hasSrcRange = true;
            }
        }

        public void OnByteWrite(uint addr, byte value)
        {
            if (!_hasSrcRange) return;

            // ZMS ソースバッファ自身の初期化／読み込みは除外
            if (addr >= _srcStart && addr < _srcEnd) return;

            uint a0 = _getA0();
            if (a0 >= _srcStart && a0 <= _srcEnd)
            {
                int srcOff = (int)(a0 - _srcStart);
                // 既に確定済みのバイト（wrt_data の仮終端 $FF 以外）への後からの書き戻しは、
                // 連符 (_renp_ed) の音長／ゲートタイム書き換えやリピートオフセット補正などのバックパッチであるため、
                // 元の音符・コマンドのソース位置を保持して上書きしない。
                if (_memToSrcOffset.ContainsKey(addr) &&
                    _memLastWrittenByte.TryGetValue(addr, out byte prevVal) &&
                    prevVal != 0xFF)
                {
                    _memLastWrittenByte[addr] = value;
                    return;
                }

                _memToSrcOffset[addr] = srcOff;
                _memLastWrittenByte[addr] = value;
            }
        }

        public void OnDmaCopyByte(uint srcAddr, uint dstAddr)
        {
            if (_memToSrcOffset.TryGetValue(srcAddr, out int srcOff))
            {
                _memToSrcOffset[dstAddr] = srcOff;
            }
            else
            {
                _memToSrcOffset.Remove(dstAddr);
            }
        }

        public void OnFileWrite(string filename, uint memAddr, uint bytesWritten)
        {
            string name = Path.GetFileName(filename).ToUpperInvariant();
            if (name == _targetZmdFileName)
            {
                _zmdWriteAddr = memAddr;
                _zmdWriteSize = bytesWritten;
                _hasZmdWrite = true;
            }
        }

        public ZmsSourceMap Build(int actualZmdLength)
        {
            int len = actualZmdLength;
            var table = new int[len];
            Array.Fill(table, -1);

            if (_hasZmdWrite)
            {
                int copyLen = (int)Math.Min((uint)len, _zmdWriteSize);
                for (int i = 0; i < copyLen; i++)
                {
                    if (_memToSrcOffset.TryGetValue(_zmdWriteAddr + (uint)i, out int srcOff))
                    {
                        table[i] = srcOff;
                    }
                }
            }

            return new ZmsSourceMap(_zmsBytes, table);
        }
    }
}
