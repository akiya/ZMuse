using ICSharpCode.AvalonEdit.Document;
using ZMuse.Core.ZMusic;

namespace ZMuse.App.Editor;

/// <summary>
/// 再生開始時（コンパイル時点）のドキュメントスナップショットと現在の編集状態との間で、
/// 音符ハイライト範囲およびトレース行・列のオフセットを自動追従させるトラッカー。
/// AvalonEdit の ITextSourceVersion.MoveOffsetTo を利用するため、
/// 別の行の追加・削除・改行・Undo/Redo が発生してもズレずに追跡できる。
/// </summary>
public sealed class PlaybackSourceTracker
{
    private readonly ITextSourceVersion _baseVersion;
    private readonly int[] _lineStartOffsets;
    private readonly int[] _lineLengths;

    /// <summary>
    /// 現在のドキュメント状態を基準スナップショットとして記録する。
    /// </summary>
    /// <param name="document">コンパイル対象となった TextDocument。</param>
    public PlaybackSourceTracker(TextDocument document)
    {
        _baseVersion = document.Version;

        int lineCount = document.LineCount;
        _lineStartOffsets = new int[lineCount];
        _lineLengths = new int[lineCount];

        for (int i = 0; i < lineCount; i++)
        {
            var line = document.GetLineByNumber(i + 1);
            _lineStartOffsets[i] = line.Offset;
            _lineLengths[i] = line.Length;
        }
    }

    /// <summary>
    /// コンパイル時点のハイライト範囲を、現在のドキュメント上のオフセットと文字長へ変換する。
    /// 対象範囲が削除された場合や別ドキュメントに差し替わった場合は false を返す。
    /// </summary>
    public bool TryMapRange(
        HighlightRange range,
        TextDocument currentDocument,
        out int startOffset,
        out int length)
    {
        startOffset = 0;
        length = 0;

        if (!_baseVersion.BelongsToSameDocumentAs(currentDocument.Version))
        {
            return false;
        }

        int lineIndex = range.Line - 1;
        if (lineIndex < 0 || lineIndex >= _lineStartOffsets.Length)
        {
            return false;
        }

        int maxLen = _lineLengths[lineIndex];
        if (maxLen <= 0)
        {
            return false;
        }

        int startInLine = Math.Clamp(range.CharStartInLine, 0, maxLen - 1);
        int baseLen = Math.Clamp(range.CharLength, 1, maxLen - startInLine);
        int baseStart = _lineStartOffsets[lineIndex] + startInLine;
        int baseEnd = baseStart + baseLen;

        // 編集が発生していない場合は変換コストを省く
        if (_baseVersion.CompareAge(currentDocument.Version) == 0)
        {
            startOffset = baseStart;
            length = baseLen;
            return true;
        }

        // 範囲の直前・直後に文字が挿入されても対象トークンだけを追うよう移動方向を指定する
        int newStart = _baseVersion.MoveOffsetTo(currentDocument.Version, baseStart, AnchorMovementType.AfterInsertion);
        int newEnd = _baseVersion.MoveOffsetTo(currentDocument.Version, baseEnd, AnchorMovementType.BeforeInsertion);

        int docLen = currentDocument.TextLength;
        newStart = Math.Clamp(newStart, 0, docLen);
        newEnd = Math.Clamp(newEnd, 0, docLen);

        // 対象範囲が丸ごと削除された場合はハイライトを描画しない
        if (newEnd <= newStart)
        {
            return false;
        }

        startOffset = newStart;
        length = newEnd - newStart;
        return true;
    }

    /// <summary>
    /// コンパイル時点の 1-based 行・列番号を、現在のドキュメント上の 1-based 行・列番号へ変換する。
    /// </summary>
    public bool TryMapLocation(
        int line1Based,
        int col1Based,
        TextDocument currentDocument,
        out int currentLine,
        out int currentCol)
    {
        currentLine = line1Based;
        currentCol = col1Based;

        if (!_baseVersion.BelongsToSameDocumentAs(currentDocument.Version))
        {
            return false;
        }

        int lineIndex = line1Based - 1;
        if (lineIndex < 0 || lineIndex >= _lineStartOffsets.Length)
        {
            return false;
        }

        int clampedCol = Math.Clamp(col1Based, 1, _lineLengths[lineIndex] + 1);
        int baseOffset = _lineStartOffsets[lineIndex] + (clampedCol - 1);

        // 編集が発生していない場合は元の行・列をそのまま返す
        if (_baseVersion.CompareAge(currentDocument.Version) == 0)
        {
            currentLine = line1Based;
            currentCol = clampedCol;
            return true;
        }

        int movedOffset = _baseVersion.MoveOffsetTo(currentDocument.Version, baseOffset, AnchorMovementType.AfterInsertion);
        movedOffset = Math.Clamp(movedOffset, 0, currentDocument.TextLength);

        var loc = currentDocument.GetLocation(movedOffset);
        currentLine = loc.Line;
        currentCol = loc.Column;
        return true;
    }
}
