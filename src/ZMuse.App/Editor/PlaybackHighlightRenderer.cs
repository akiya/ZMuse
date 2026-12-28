using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using ZMuse.Core.ZMusic;

namespace ZMuse.App.Editor;

/// <summary>
/// 再生中のトラックごとのハイライト表示項目（現在ドキュメント上のオフセットと文字長）。
/// </summary>
public readonly record struct TrackHighlightEntry(
    int TrackIndex,
    int StartOffset,
    int Length,
    bool IsPcm);

/// <summary>
/// AvalonEdit 上に「再生中の音符・コマンド」および「コンパイルエラー行」の背景ハイライトを描画するレンダラー。
/// </summary>
public sealed class PlaybackHighlightRenderer : IBackgroundRenderer
{
    // FM トラック用（青・シアン・緑・黄・水色系）と PCM トラック用（マゼンタ・オレンジ系）
    private static readonly SolidColorBrush[] TrackBrushes;
    private static readonly Pen[] TrackPens;
    private static readonly SolidColorBrush ErrorLineBrush;
    private static readonly SolidColorBrush MarkedLineBrush;
    private static readonly SolidColorBrush MarkedBarBrush;
    private static readonly Pen CaretUnderlinePen;

    static PlaybackHighlightRenderer()
    {
        Color[] colors =
        [
            Color.FromArgb(0xB8, 0x26, 0x8B, 0xD2), // FM1
            Color.FromArgb(0xB8, 0x2A, 0xA1, 0x98), // FM2
            Color.FromArgb(0xB8, 0x5B, 0xB9, 0x5B), // FM3
            Color.FromArgb(0xB8, 0xB5, 0x89, 0x00), // FM4
            Color.FromArgb(0xB8, 0x3D, 0x7A, 0xFF), // FM5
            Color.FromArgb(0xB8, 0x00, 0xA6, 0xB6), // FM6
            Color.FromArgb(0xB8, 0x85, 0x99, 0x00), // FM7
            Color.FromArgb(0xB8, 0x6C, 0x71, 0xC4), // FM8
            Color.FromArgb(0xB8, 0xD3, 0x36, 0x82), // PCM1
            Color.FromArgb(0xB8, 0xCB, 0x4B, 0x16), // PCM2
            Color.FromArgb(0xB8, 0xE0, 0x52, 0x63), // PCM3
            Color.FromArgb(0xB8, 0xE6, 0x7E, 0x22), // PCM4
            Color.FromArgb(0xB8, 0xBA, 0x68, 0xC8), // PCM5
            Color.FromArgb(0xB8, 0xF0, 0x62, 0x92), // PCM6
            Color.FromArgb(0xB8, 0xFF, 0x70, 0x43), // PCM7
            Color.FromArgb(0xB8, 0xF5, 0x9E, 0x0B), // PCM8
        ];

        TrackBrushes = new SolidColorBrush[colors.Length];
        TrackPens = new Pen[colors.Length];
        for (int i = 0; i < colors.Length; i++)
        {
            var b = new SolidColorBrush(colors[i]);
            b.Freeze();
            TrackBrushes[i] = b;

            var edge = Color.FromArgb(0xFF, colors[i].R, colors[i].G, colors[i].B);
            var p = new Pen(new SolidColorBrush(edge), 1.0);
            p.Freeze();
            TrackPens[i] = p;
        }

        ErrorLineBrush = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0x3B, 0x30));
        ErrorLineBrush.Freeze();

        MarkedLineBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xF5, 0xA6, 0x23));
        MarkedLineBrush.Freeze();
        MarkedBarBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xF5, 0xA6, 0x23));
        MarkedBarBrush.Freeze();

        var underlineBrush = new SolidColorBrush(Color.FromArgb(0xC0, 0x4E, 0xC9, 0xB0));
        underlineBrush.Freeze();
        CaretUnderlinePen = new Pen(underlineBrush, 1.5);
        CaretUnderlinePen.Freeze();
    }

    private readonly TextDocument _document;
    private readonly List<TrackHighlightEntry> _highlights = new();
    private readonly HashSet<int> _errorLines = new();
    private int _caretLine = 1;
    private int? _markedLine;

    public KnownLayer Layer => KnownLayer.Background;

    public PlaybackHighlightRenderer(TextDocument document)
    {
        _document = document;
    }

    /// <summary>
    /// トラックIndex（0..15）に対応する表示色を返す（右パネルの色バッジと共通利用）。
    /// </summary>
    public static Brush GetTrackBadgeBrush(int trackIndex, bool isPcm)
    {
        int colorIdx = isPcm ? 8 + (trackIndex % 8) : (trackIndex % 8);
        return TrackBrushes[colorIdx];
    }

    /// <summary>
    /// 現在の演奏ハイライト一覧を更新する。
    /// </summary>
    public void UpdateHighlights(IEnumerable<TrackHighlightEntry> entries)
    {
        _highlights.Clear();
        _highlights.AddRange(entries);
    }

    /// <summary>
    /// エラー行（1-based）一覧を更新する。
    /// </summary>
    public void UpdateErrorLines(IEnumerable<int> lines1Based)
    {
        _errorLines.Clear();
        foreach (int line in lines1Based)
        {
            if (line >= 1) _errorLines.Add(line);
        }
    }

    /// <summary>
    /// 現在のカーソル行（1-based）を更新する。
    /// </summary>
    public void UpdateCaretLine(int line1Based)
    {
        _caretLine = line1Based;
    }

    /// <summary>
    /// マーク行（1-based、未設定時は null）を更新する。
    /// </summary>
    public void UpdateMarkedLine(int? line1Based)
    {
        _markedLine = line1Based;
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid) return;

        int firstVisibleLine = textView.VisualLines.Count > 0
            ? textView.VisualLines[0].FirstDocumentLine.LineNumber
            : 1;
        int lastVisibleLine = textView.VisualLines.Count > 0
            ? textView.VisualLines[^1].LastDocumentLine.LineNumber
            : _document.LineCount;

        // エラー行背景を描画
        if (_errorLines.Count > 0)
        {
            foreach (int lineNo in _errorLines)
            {
                if (lineNo < firstVisibleLine || lineNo > lastVisibleLine) continue;
                if (lineNo < 1 || lineNo > _document.LineCount) continue;
                var docLine = _document.GetLineByNumber(lineNo);
                foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, docLine))
                {
                    var fullRect = new Rect(0, rect.Top, Math.Max(textView.ActualWidth, rect.Width), rect.Height);
                    drawingContext.DrawRectangle(ErrorLineBrush, null, fullRect);
                }
            }
        }

        // マーク行（再生開始ブックマーク）背景と左端アクセントバーを描画
        if (_markedLine.HasValue && _markedLine.Value >= firstVisibleLine &&
            _markedLine.Value <= lastVisibleLine && _markedLine.Value >= 1 &&
            _markedLine.Value <= _document.LineCount)
        {
            var docLine = _document.GetLineByNumber(_markedLine.Value);
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, docLine))
            {
                var fullRect = new Rect(0, rect.Top, Math.Max(textView.ActualWidth, rect.Width), rect.Height);
                drawingContext.DrawRectangle(MarkedLineBrush, null, fullRect);
                drawingContext.DrawRectangle(MarkedBarBrush, null, new Rect(0, rect.Top, 4, rect.Height));
            }
        }

        // 現在カーソル行のアンダーラインを描画（カーソル見失い防止）
        if (_caretLine >= firstVisibleLine && _caretLine <= lastVisibleLine &&
            _caretLine >= 1 && _caretLine <= _document.LineCount)
        {
            var docLine = _document.GetLineByNumber(_caretLine);
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, docLine))
            {
                double y = Math.Round(rect.Bottom) - 0.75;
                double w = Math.Max(textView.ActualWidth, rect.Right);
                drawingContext.DrawLine(CaretUnderlinePen, new Point(0, y), new Point(w, y));
            }
        }

        // 再生中の音符・コマンドハイライトを描画（オフセット直接指定）
        if (_highlights.Count > 0 && textView.VisualLines.Count > 0)
        {
            int firstVisibleOffset = textView.VisualLines[0].FirstDocumentLine.Offset;
            int lastVisibleOffset = textView.VisualLines[^1].LastDocumentLine.EndOffset;
            int docLength = _document.TextLength;

            foreach (var entry in _highlights)
            {
                if (entry.Length <= 0 || entry.StartOffset < 0 || entry.StartOffset >= docLength)
                {
                    continue;
                }

                int endOffset = entry.StartOffset + entry.Length;
                if (endOffset <= firstVisibleOffset || entry.StartOffset > lastVisibleOffset)
                {
                    continue;
                }

                int clampedLength = Math.Min(entry.Length, docLength - entry.StartOffset);
                var segment = new TextSegment
                {
                    StartOffset = entry.StartOffset,
                    Length = clampedLength
                };

                int colorIdx = entry.IsPcm ? 8 + (entry.TrackIndex % 8) : (entry.TrackIndex % 8);
                var brush = TrackBrushes[colorIdx];
                var pen = TrackPens[colorIdx];

                var geoBuilder = new BackgroundGeometryBuilder
                {
                    CornerRadius = 2.5,
                    AlignToWholePixels = true
                };
                geoBuilder.AddSegment(textView, segment);
                var geo = geoBuilder.CreateGeometry();
                if (geo != null)
                {
                    drawingContext.DrawGeometry(brush, pen, geo);
                }
            }
        }
    }
}
