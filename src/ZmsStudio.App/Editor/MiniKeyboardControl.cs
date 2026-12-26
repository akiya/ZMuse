using System.Windows;
using System.Windows.Media;

namespace ZmsStudio.App.Editor;

/// <summary>
/// 1 チャンネル分の軽量リアルタイムピアノ鍵盤コントロール（C1〜B7 / MIDI 24〜107）。
/// </summary>
public sealed class MiniKeyboardControl : FrameworkElement
{
    private const int FirstMidiNote = 24; // C1
    private const int LastMidiNote = 107; // B7
    private const int WhiteKeyCount = 49; // 7 オクターブ

    private static readonly bool[] IsBlackKey =
    [
        false, true, false, true, false, false, true, false, true, false, true, false
    ];

    private static readonly Pen WhiteKeyBorderPen;
    private static readonly SolidColorBrush WhiteKeyBrush;
    private static readonly SolidColorBrush BlackKeyBrush;
    private static readonly Pen BlackKeyBorderPen;

    static MiniKeyboardControl()
    {
        WhiteKeyBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC));
        WhiteKeyBrush.Freeze();

        WhiteKeyBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)), 0.8);
        WhiteKeyBorderPen.Freeze();

        BlackKeyBrush = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x26));
        BlackKeyBrush.Freeze();

        BlackKeyBorderPen = new Pen(new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x12)), 0.8);
        BlackKeyBorderPen.Freeze();
    }

    private int _activeMidiNote = -1;
    private bool _isKeyOn;
    private Color _activeColor = Color.FromRgb(0x26, 0x8B, 0xD2);
    private SolidColorBrush _activeBrush;

    public MiniKeyboardControl()
    {
        _activeBrush = new SolidColorBrush(_activeColor);
        _activeBrush.Freeze();
        Height = 26;
        SnapsToDevicePixels = true;
    }

    /// <summary>
    /// 点灯させるノート番号と発音状態を更新する。変化時のみ再描画する。
    /// </summary>
    public void SetActiveNote(int midiNote, bool isKeyOn, Color activeColor)
    {
        int normalized = isKeyOn && midiNote >= FirstMidiNote && midiNote <= LastMidiNote ? midiNote : -1;
        if (normalized == _activeMidiNote && isKeyOn == _isKeyOn && activeColor == _activeColor)
        {
            return;
        }

        _activeMidiNote = normalized;
        _isKeyOn = isKeyOn && normalized >= 0;
        if (activeColor != _activeColor)
        {
            _activeColor = activeColor;
            _activeBrush = new SolidColorBrush(_activeColor);
            _activeBrush.Freeze();
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        double whiteW = w / WhiteKeyCount;
        double blackW = whiteW * 0.62;
        double blackH = h * 0.60;

        // 1. 白鍵を先に全描画
        int whiteIdx = 0;
        for (int note = FirstMidiNote; note <= LastMidiNote; note++)
        {
            if (IsBlackKey[note % 12]) continue;
            double x = whiteIdx * whiteW;
            var brush = (_isKeyOn && note == _activeMidiNote) ? _activeBrush : WhiteKeyBrush;
            dc.DrawRectangle(brush, WhiteKeyBorderPen, new Rect(x, 0, whiteW, h));
            whiteIdx++;
        }

        // 2. 黒鍵を上に重ねて描画
        whiteIdx = 0;
        for (int note = FirstMidiNote; note <= LastMidiNote; note++)
        {
            if (!IsBlackKey[note % 12])
            {
                whiteIdx++;
                continue;
            }
            double x = whiteIdx * whiteW - blackW * 0.5;
            var brush = (_isKeyOn && note == _activeMidiNote) ? _activeBrush : BlackKeyBrush;
            dc.DrawRectangle(brush, BlackKeyBorderPen, new Rect(x, 0, blackW, blackH));
        }
    }
}
