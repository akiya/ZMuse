using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ZMuse.App.Editor;
using ZMuse.Core.ZMusic;

namespace ZMuse.App;

public partial class KeyboardWindow : Window
{
    private static readonly string[] NoteNames =
    [
        "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"
    ];

    private sealed class KeyRowUi
    {
        public required Grid Root { get; init; }
        public required TextBlock NameText { get; init; }
        public required TextBlock NoteText { get; init; }
        public required Border MeterFill { get; init; }
        public required MiniKeyboardControl Keyboard { get; init; }
        public required Color Color { get; init; }
        public int LastKeyOnSerial { get; set; }
        public float Level { get; set; }
    }

    private readonly KeyRowUi[] _rows = new KeyRowUi[16];
    private static readonly SolidColorBrush ActiveNameBrush;
    private static readonly SolidColorBrush MutedNameBrush;

    static KeyboardWindow()
    {
        ActiveNameBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEA, 0xEA));
        ActiveNameBrush.Freeze();
        MutedNameBrush = new SolidColorBrush(Color.FromRgb(0x5E, 0x5E, 0x66));
        MutedNameBrush.Freeze();
    }

    public KeyboardWindow()
    {
        InitializeComponent();
        BuildRows();
    }

    private void BuildRows()
    {
        RowsPanel.Children.Clear();
        AddHeader("FM 音源 (YM2151)", new Thickness(0, 0, 0, 4));
        for (int ch = 0; ch < 8; ch++)
        {
            _rows[ch] = CreateRow($"FM{ch + 1}", ch, isPcm: false);
        }

        AddHeader("PCM8 (ADPCM / PCM)", new Thickness(0, 10, 0, 4));
        for (int ch = 0; ch < 8; ch++)
        {
            _rows[8 + ch] = CreateRow($"PCM{ch + 1}", ch, isPcm: true);
        }
    }

    private void AddHeader(string text, Thickness margin)
    {
        RowsPanel.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0xA7)),
            FontSize = 11,
            Margin = margin
        });
    }

    private KeyRowUi CreateRow(string label, int ch, bool isPcm)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var badgeBrush = PlaybackHighlightRenderer.GetTrackBadgeBrush(ch, isPcm);
        Color rowColor = badgeBrush is SolidColorBrush sb
            ? Color.FromRgb(sb.Color.R, sb.Color.G, sb.Color.B)
            : Colors.DeepSkyBlue;

        var badge = new Border
        {
            Width = 5,
            Height = 20,
            CornerRadius = new CornerRadius(2),
            Background = badgeBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(badge, 0);
        grid.Children.Add(badge);

        var nameText = new TextBlock
        {
            Text = label,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Foreground = ActiveNameBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(nameText, 1);
        grid.Children.Add(nameText);

        var noteText = new TextBlock
        {
            Text = "--",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xC2)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(noteText, 2);
        grid.Children.Add(noteText);

        var meterBg = new Border
        {
            Width = 34,
            Height = 8,
            Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x30)),
            CornerRadius = new CornerRadius(2),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var meterFill = new Border
        {
            Width = 0,
            Height = 8,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new LinearGradientBrush(
                Color.FromRgb(0x4C, 0xAF, 0x50),
                Color.FromRgb(0xFF, 0xEB, 0x3B),
                0)
        };
        meterBg.Child = meterFill;
        Grid.SetColumn(meterBg, 3);
        grid.Children.Add(meterBg);

        var kb = new MiniKeyboardControl();
        Grid.SetColumn(kb, 4);
        grid.Children.Add(kb);

        RowsPanel.Children.Add(grid);
        return new KeyRowUi
        {
            Root = grid,
            NameText = nameText,
            NoteText = noteText,
            MeterFill = meterFill,
            Keyboard = kb,
            Color = rowColor
        };
    }

    /// <summary>
    /// 60Hz タイマーから全 16 チャンネルの最新状態を反映する。
    /// </summary>
    public void UpdateStates(
        IReadOnlyList<ChannelMonitorState>? states,
        ReadOnlySpan<bool> effectiveMuted,
        ReadOnlySpan<bool> usedChannels)
    {
        for (int i = 0; i < 16; i++)
        {
            var row = _rows[i];
            bool used = i < usedChannels.Length && usedChannels[i];
            bool muted = i < effectiveMuted.Length && effectiveMuted[i];

            row.Root.Opacity = used ? 1.0 : 0.35;
            row.NameText.Foreground = muted ? MutedNameBrush : ActiveNameBrush;

            if (states != null && i < states.Count)
            {
                var st = states[i];
                if (st.KeyOnSerial > row.LastKeyOnSerial)
                {
                    row.LastKeyOnSerial = st.KeyOnSerial;
                    row.Level = Math.Max(row.Level, Math.Clamp(st.Velocity, 0.35f, 1.0f));
                }
                else if (st.KeyOnSerial < row.LastKeyOnSerial)
                {
                    // 新規再生などでシリアルが巻き戻った場合は誤点灯させずリセットする
                    row.LastKeyOnSerial = st.KeyOnSerial;
                    row.Level = 0;
                }
                else
                {
                    row.Level *= st.IsKeyOn ? 0.94f : 0.84f;
                    if (row.Level < 0.02f) row.Level = 0;
                }

                row.MeterFill.Width = 34.0 * row.Level;
                row.Keyboard.SetActiveNote(st.MidiNote, st.IsKeyOn && !muted, row.Color);
                row.NoteText.Text = (st.IsKeyOn && st.MidiNote >= 0 && st.MidiNote < 128)
                    ? FormatMidiNote(st.MidiNote)
                    : "--";
            }
            else
            {
                row.LastKeyOnSerial = 0;
                row.Level *= 0.80f;
                if (row.Level < 0.02f) row.Level = 0;
                row.MeterFill.Width = 34.0 * row.Level;
                row.Keyboard.SetActiveNote(-1, false, row.Color);
                row.NoteText.Text = "--";
            }
        }
    }

    private static string FormatMidiNote(int midiNote)
    {
        int oct = (midiNote / 12) - 1;
        return $"{NoteNames[midiNote % 12]}{oct}";
    }
}
