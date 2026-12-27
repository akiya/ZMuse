using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace ZMuse.App.Editor;

/// <summary>
/// AvalonEdit 上に検索一致箇所の背景ハイライトを描画するレンダラー。
/// </summary>
public sealed class SearchHighlightRenderer : IBackgroundRenderer
{
    private static readonly SolidColorBrush MatchBrush;
    private static readonly Pen MatchPen;

    static SearchHighlightRenderer()
    {
        // 再生ハイライト・選択色と区別しやすい半透明アンバー系で描画する
        MatchBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xEA, 0xA2, 0x00));
        MatchBrush.Freeze();

        var edgeBrush = new SolidColorBrush(Color.FromArgb(0xAA, 0xF5, 0xB8, 0x2E));
        edgeBrush.Freeze();
        MatchPen = new Pen(edgeBrush, 1.0);
        MatchPen.Freeze();
    }

    private readonly TextDocument _document;
    private readonly List<SearchMatch> _matches = new();

    public KnownLayer Layer => KnownLayer.Background;

    public SearchHighlightRenderer(TextDocument document)
    {
        _document = document;
    }

    /// <summary>
    /// ハイライト対象の検索一致一覧を更新する。
    /// </summary>
    public void UpdateMatches(IReadOnlyList<SearchMatch> matches)
    {
        _matches.Clear();
        _matches.AddRange(matches);
    }

    /// <summary>
    /// 検索ハイライトをすべて解除する。
    /// </summary>
    public void Clear()
    {
        _matches.Clear();
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid || _matches.Count == 0 || textView.VisualLines.Count == 0)
        {
            return;
        }

        // 現在表示中のオフセット範囲を求め、可視範囲と重なる一致のみ描画する
        int firstVisibleOffset = textView.VisualLines[0].FirstDocumentLine.Offset;
        int lastVisibleOffset = textView.VisualLines[^1].LastDocumentLine.EndOffset;
        int docLength = _document.TextLength;

        foreach (var match in _matches)
        {
            if (match.Length <= 0 || match.Offset < 0 || match.Offset >= docLength)
            {
                continue;
            }

            int endOffset = match.Offset + match.Length;
            if (endOffset <= firstVisibleOffset)
            {
                continue;
            }
            if (match.Offset > lastVisibleOffset)
            {
                // 一致一覧は昇順なので、可視範囲を超えた時点で終了できる
                break;
            }

            int clampedLength = Math.Min(match.Length, docLength - match.Offset);
            var segment = new TextSegment
            {
                StartOffset = match.Offset,
                Length = clampedLength
            };

            var geoBuilder = new BackgroundGeometryBuilder
            {
                CornerRadius = 2.0,
                AlignToWholePixels = true
            };
            geoBuilder.AddSegment(textView, segment);
            var geo = geoBuilder.CreateGeometry();
            if (geo != null)
            {
                drawingContext.DrawGeometry(MatchBrush, MatchPen, geo);
            }
        }
    }
}
