using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Microsoft.Win32;
using ZMuse.App.Audio;
using ZMuse.App.Editor;
using ZMuse.App.Settings;
using ZMuse.Core.ZMusic;

namespace ZMuse.App;

public partial class MainWindow : Window
{
    private static readonly Encoding Sjis = Encoding.GetEncoding(932);
    private const double MeterMaxWidth = 38.0;

    private static readonly SolidColorBrush ActiveNameBrush;
    private static readonly SolidColorBrush MutedNameBrush;
    private static readonly SolidColorBrush TraceBgBrush;
    private static readonly SolidColorBrush TransparentBrush;
    private static readonly SolidColorBrush ToggleOffBg;
    private static readonly SolidColorBrush ToggleOffFg;
    private static readonly SolidColorBrush MuteOnBg;
    private static readonly SolidColorBrush SoloOnBg;
    private static readonly SolidColorBrush PlayFromCaretBg;
    private static readonly SolidColorBrush PlayFromMarkBg;
    private static readonly SolidColorBrush MarkOffBg;
    private static readonly SolidColorBrush MarkOnBg;

    static MainWindow()
    {
        ActiveNameBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEA, 0xEA));
        ActiveNameBrush.Freeze();
        MutedNameBrush = new SolidColorBrush(Color.FromRgb(0x5E, 0x5E, 0x66));
        MutedNameBrush.Freeze();
        TraceBgBrush = new SolidColorBrush(Color.FromRgb(0x0E, 0x63, 0x9C));
        TraceBgBrush.Freeze();
        TransparentBrush = Brushes.Transparent;
        ToggleOffBg = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x30));
        ToggleOffBg.Freeze();
        ToggleOffFg = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0xA7));
        ToggleOffFg.Freeze();
        MuteOnBg = new SolidColorBrush(Color.FromRgb(0xA3, 0x2C, 0x2C));
        MuteOnBg.Freeze();
        SoloOnBg = new SolidColorBrush(Color.FromRgb(0xC7, 0x78, 0x00));
        SoloOnBg.Freeze();
        PlayFromCaretBg = new SolidColorBrush(Color.FromRgb(0x0E, 0x63, 0x9C));
        PlayFromCaretBg.Freeze();
        PlayFromMarkBg = new SolidColorBrush(Color.FromRgb(0xB8, 0x6B, 0x00));
        PlayFromMarkBg.Freeze();
        MarkOffBg = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x37));
        MarkOffBg.Freeze();
        MarkOnBg = new SolidColorBrush(Color.FromRgb(0x8C, 0x58, 0x00));
        MarkOnBg.Freeze();
    }

    private readonly AppSettings _settings;
    private readonly ZmsAudioPlayer _player = new();
    private readonly PlaybackHighlightRenderer _highlightRenderer;
    private readonly SearchHighlightRenderer _searchHighlightRenderer;
    private readonly DispatcherTimer _uiTimer;
    private readonly ExternalFileWatcher _fileWatcher;

    private KeyboardWindow? _keyboardWindow;

    private string _currentFilePath = string.Empty;
    private bool _isDirty;
    private bool _suppressDirty;
    private bool _initializing = true;
    private bool _pendingExternalReloadCheck;
    private bool _isReloadPromptOpen;

    private CompileResult? _lastCompile;
    private CancellationTokenSource? _zpdCts;

    // チャンネル Mute / Solo / 使用有無状態（FM 0..7, PCM8 8..15）
    private readonly bool[] _fmMute = new bool[8];
    private readonly bool[] _fmSolo = new bool[8];
    private readonly bool[] _pcmMute = new bool[8];
    private readonly bool[] _pcmSolo = new bool[8];
    private readonly bool[] _effectiveMuted = new bool[16];
    private readonly bool[] _usedChannels = new bool[16];

    // 現在トレース中のチャンネルスロット（0..7: FM1..8, 8..15: PCM1..8, null: 先頭自動）
    private int? _traceChannelSlot;
    private int _activeTraceSlot = -1;

    // 再生開始マーク行のアンカー（編集・改行に追従し、行削除時は自動解除）
    private TextAnchor? _markAnchor;

    // 演奏開始時のソース位置スナップショット（演奏中の編集時にハイライト・トレース位置を自動追従）
    private PlaybackSourceTracker? _playbackTracker;
    private bool _playbackEdited;
    private bool _autoScrollPausedByEdit;

    private sealed class ChannelRowUi
    {
        public required Grid RowRoot { get; init; }
        public required Border NameBg { get; init; }
        public required TextBlock NameText { get; init; }
        public required TextBlock TrackNoText { get; init; }
        public required ToggleButton MuteButton { get; init; }
        public required ToggleButton SoloButton { get; init; }
        public required Border MeterFill { get; init; }
        public required TextBlock LineText { get; init; }
        public int InitialLine { get; set; }
        public int LastLine { get; set; }
        public int LastColumn { get; set; } = 1;
        public int LastKeyOnSerial { get; set; }
        public float Level { get; set; }
    }

    private readonly ChannelRowUi[] _fmRows = new ChannelRowUi[8];
    private readonly ChannelRowUi[] _pcmRows = new ChannelRowUi[8];

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();

        // シンタックスハイライト定義を読み込む
        LoadSyntaxHighlighting();

        // 再生中ハイライト＆エラー行レンダラーを登録
        _highlightRenderer = new PlaybackHighlightRenderer(Editor.Document);
        Editor.TextArea.TextView.BackgroundRenderers.Add(_highlightRenderer);

        // 検索一致ハイライトレンダラーと検索・置換バーを接続
        _searchHighlightRenderer = new SearchHighlightRenderer(Editor.Document);
        Editor.TextArea.TextView.BackgroundRenderers.Add(_searchHighlightRenderer);
        FindReplaceBar.AttachEditor(Editor, _searchHighlightRenderer, msg => TxtStatus.Text = msg);

        Editor.TextArea.Caret.PositionChanged += OnCaretPositionChanged;
        Editor.Document.UndoStack.PropertyChanged += OnUndoStackPropertyChanged;

        // チャンネル Mute / Solo / レベルメーター パネルを構築
        BuildChannelPanel();
        ApplyUsedChannelStyles();

        // 設定値を反映
        ApplyEditorFont();
        ChkPcm8Poly.IsChecked = _settings.Pcm8PolyMode;
        ChkAutoScroll.IsChecked = _settings.AutoScrollFollow;

        // プレイヤー終了イベント（曲末到達時に自動でエディタモードへ戻す）
        _player.PlaybackEnded += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            // 終了通知が UI スレッドに届く前に再再生が始まっていた場合は無視する
            if (_player.IsPlaying) return;
            _player.Stop();
            ExitPlaybackMode("演奏終了");
        });

        // 60Hz UI 更新タイマー
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _uiTimer.Tick += OnUiTimerTick;
        _uiTimer.Start();

        // 外部プロセスによるファイル変更監視を初期化
        _fileWatcher = new ExternalFileWatcher(Dispatcher);
        _fileWatcher.FileChanged += OnExternalFileChanged;

        _initializing = false;

        // 最後に開いていたファイル、または起動テンプレートを読み込む
        if (!string.IsNullOrEmpty(_settings.LastOpenedFile) && File.Exists(_settings.LastOpenedFile))
        {
            LoadFile(_settings.LastOpenedFile);
        }
        else
        {
            SetEditorText(GetInitialTemplate(), markClean: true);
            UpdateTitle();
        }
    }

    private static ICSharpCode.AvalonEdit.Rendering.KnownLayer AvalonEditLayer() =>
        ICSharpCode.AvalonEdit.Rendering.KnownLayer.Background;

    private void LoadSyntaxHighlighting()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("ZMuse.App.Editor.ZmsSyntaxHighlighting.xshd");
            if (stream == null) return;
            using var reader = new XmlTextReader(stream);
            Editor.SyntaxHighlighting = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        }
        catch
        {
            // 読み込み失敗時はプレーンテキストで継続
        }
    }

    private void BuildChannelPanel()
    {
        ChannelPanel.Children.Clear();

        ChannelPanel.Children.Add(new TextBlock
        {
            Text = "FM 音源 (YM2151)",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0xA7)),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 3)
        });
        for (int i = 0; i < 8; i++)
        {
            _fmRows[i] = CreateChannelRow($"FM{i + 1}", i, isPcm: false);
        }

        ChannelPanel.Children.Add(new TextBlock
        {
            Text = "PCM8 (ADPCM)",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0xA7)),
            FontSize = 11,
            Margin = new Thickness(0, 10, 0, 3)
        });
        for (int i = 0; i < 8; i++)
        {
            _pcmRows[i] = CreateChannelRow($"PCM{i + 1}", i, isPcm: true);
        }
    }

    private void ApplyEditorFont()
    {
        string family = string.IsNullOrWhiteSpace(_settings.FontFamily) ? "Consolas" : _settings.FontFamily;
        Editor.FontFamily = new FontFamily($"{family}, Meiryo UI");
        Editor.FontSize = Math.Clamp(_settings.FontSize, 8.0, 36.0);
    }

    private ChannelRowUi CreateChannelRow(string label, int ch, bool isPcm)
    {
        int slot = isPcm ? 8 + ch : ch;

        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(MeterMaxWidth + 6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var badge = new Border
        {
            Width = 5,
            Height = 16,
            CornerRadius = new CornerRadius(2),
            Background = PlaybackHighlightRenderer.GetTrackBadgeBrush(ch, isPcm),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(badge, 0);
        grid.Children.Add(badge);

        var nameText = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Foreground = ActiveNameBrush
        };
        var nameBg = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(3, 1, 3, 1),
            Margin = new Thickness(0, 0, 1, 0),
            Background = TransparentBrush,
            Cursor = Cursors.Hand,
            ToolTip = "クリックしてこのチャンネルのトラック行へ移動／トレース（演奏中）",
            Child = nameText
        };
        Grid.SetColumn(nameBg, 1);
        grid.Children.Add(nameBg);

        var trackNoText = new TextBlock
        {
            Text = "",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xDC, 0xFE)),
            Cursor = Cursors.Hand,
            ToolTip = "MML 上のトラック番号 (tN)"
        };
        Grid.SetColumn(trackNoText, 2);
        grid.Children.Add(trackNoText);

        var muteBtn = new ToggleButton
        {
            Content = "M",
            Style = (Style)FindResource("MixerToggle"),
            Margin = new Thickness(2, 0, 2, 0),
            ToolTip = $"{label} ミュート"
        };
        muteBtn.Click += (_, _) =>
        {
            if (isPcm) _pcmMute[ch] = muteBtn.IsChecked == true;
            else _fmMute[ch] = muteBtn.IsChecked == true;
            ApplyMuteSoloStates();
        };
        Grid.SetColumn(muteBtn, 3);
        grid.Children.Add(muteBtn);

        var soloBtn = new ToggleButton
        {
            Content = "S",
            Style = (Style)FindResource("MixerToggle"),
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = $"{label} ソロ"
        };
        soloBtn.Click += (_, _) =>
        {
            if (isPcm) _pcmSolo[ch] = soloBtn.IsChecked == true;
            else _fmSolo[ch] = soloBtn.IsChecked == true;
            ApplyMuteSoloStates();
        };
        Grid.SetColumn(soloBtn, 4);
        grid.Children.Add(soloBtn);

        var meterBg = new Border
        {
            Width = MeterMaxWidth,
            Height = 7,
            Background = ToggleOffBg,
            CornerRadius = new CornerRadius(2),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var meterFill = new Border
        {
            Width = 0,
            Height = 7,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new LinearGradientBrush(
                Color.FromRgb(0x4C, 0xAF, 0x50),
                Color.FromRgb(0xFF, 0xEB, 0x3B),
                0)
        };
        meterBg.Child = meterFill;
        Grid.SetColumn(meterBg, 5);
        grid.Children.Add(meterBg);

        var lineTxt = new TextBlock
        {
            Text = "-",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            Foreground = ToggleOffFg,
            Cursor = Cursors.Hand
        };
        Grid.SetColumn(lineTxt, 6);
        grid.Children.Add(lineTxt);

        var rowUi = new ChannelRowUi
        {
            RowRoot = grid,
            NameBg = nameBg,
            NameText = nameText,
            TrackNoText = trackNoText,
            MuteButton = muteBtn,
            SoloButton = soloBtn,
            MeterFill = meterFill,
            LineText = lineTxt
        };

        void ClickHandler(object sender, MouseButtonEventArgs e)
        {
            if (!_usedChannels[slot] && _lastCompile?.ZmdInfo != null)
            {
                return;
            }

            int targetLine = rowUi.LastLine >= 1 ? rowUi.LastLine : rowUi.InitialLine;
            int targetCol = rowUi.LastLine >= 1 ? rowUi.LastColumn : 1;
            e.Handled = true;

            if (_player.IsPlaying)
            {
                _traceChannelSlot = slot;
                _activeTraceSlot = slot;
                // チャンネルを明示クリックした場合は編集による追従一時停止を解除する
                _autoScrollPausedByEdit = false;
                UpdateTraceHighlightVisual();
                if (targetLine >= 1)
                {
                    ScrollAndMoveCaret(targetLine, targetCol);
                    FocusEditor();
                }
            }
            else if (targetLine >= 1)
            {
                JumpToLine(targetLine);
            }
        }
        nameBg.MouseLeftButtonDown += ClickHandler;
        trackNoText.MouseLeftButtonDown += ClickHandler;
        lineTxt.MouseLeftButtonDown += ClickHandler;

        ChannelPanel.Children.Add(grid);
        return rowUi;
    }

    private ChannelRowUi GetRowBySlot(int slot) => slot < 8 ? _fmRows[slot] : _pcmRows[slot - 8];

    private void UpdateTraceHighlightVisual()
    {
        bool playing = _player.IsPlaying;
        for (int s = 0; s < 16; s++)
        {
            var row = GetRowBySlot(s);
            bool isTracing = playing && s == _activeTraceSlot;
            row.NameBg.Background = isTracing ? TraceBgBrush : TransparentBrush;
        }
    }

    private void UpdateUsedChannels(ZmdInfo? zmdInfo, ZmsSourceMap? sourceMap = null)
    {
        Array.Clear(_usedChannels);
        var trkLists = new List<int>[16];
        for (int s = 0; s < 16; s++)
        {
            var row = GetRowBySlot(s);
            row.TrackNoText.Text = string.Empty;
            row.InitialLine = 0;
            row.LastLine = 0;
            row.LineText.Text = "-";
            trkLists[s] = new List<int>();
        }

        if (zmdInfo != null)
        {
            foreach (var trk in zmdInfo.Tracks)
            {
                int slot = MapChannelLabelToSlot(trk.ChannelLabel);
                if (slot < 0 || slot >= 16) continue;

                _usedChannels[slot] = true;
                var row = GetRowBySlot(slot);

                int mmlTrkNo = trk.TrackIndex + 1;
                if (sourceMap != null && sourceMap.TryGetSourceLocation(trk.DataOffset, out var loc, trk.DataOffset))
                {
                    if (row.InitialLine == 0)
                    {
                        row.InitialLine = loc.Line;
                    }
                    int foundTrk = sourceMap.FindTrackIndexAtLine(loc.Line);
                    if (foundTrk >= 0)
                    {
                        mmlTrkNo = foundTrk + 1;
                    }
                }

                if (!trkLists[slot].Contains(mmlTrkNo))
                {
                    trkLists[slot].Add(mmlTrkNo);
                }
            }

            for (int s = 0; s < 16; s++)
            {
                if (trkLists[s].Count == 0) continue;
                var row = GetRowBySlot(s);
                row.TrackNoText.Text = trkLists[s].Count == 1
                    ? $"T{trkLists[s][0]}"
                    : $"T{trkLists[s][0]}+";
                row.TrackNoText.ToolTip = "MML トラック: " + string.Join(", ", trkLists[s].Select(n => $"t{n}"));
                if (row.InitialLine >= 1)
                {
                    row.LineText.Text = $"L{row.InitialLine}";
                }
            }
        }
        ApplyUsedChannelStyles();
    }

    private void ApplyUsedChannelStyles()
    {
        bool hasSong = _lastCompile?.ZmdInfo != null;
        for (int s = 0; s < 16; s++)
        {
            var row = GetRowBySlot(s);
            row.RowRoot.Opacity = (!hasSong || _usedChannels[s]) ? 1.0 : 0.35;
        }
    }

    private static int MapChannelLabelToSlot(string label)
    {
        if (label.StartsWith("FM", StringComparison.Ordinal) &&
            int.TryParse(label[2..], out int fmCh) && fmCh >= 1 && fmCh <= 8)
        {
            return fmCh - 1;
        }
        if (label.StartsWith("PCM8-", StringComparison.Ordinal) &&
            int.TryParse(label[5..], out int pcmCh) && pcmCh >= 1 && pcmCh <= 8)
        {
            return 8 + (pcmCh - 1);
        }
        if (label.StartsWith("PCM", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("ADPCM", StringComparison.OrdinalIgnoreCase))
        {
            return 8;
        }
        return -1;
    }

    private void ApplyMuteSoloStates()
    {
        bool anySolo = _fmSolo.Any(s => s) || _pcmSolo.Any(s => s);
        bool[] effectiveFm = new bool[8];
        bool[] effectivePcm = new bool[8];

        for (int i = 0; i < 8; i++)
        {
            effectiveFm[i] = anySolo ? !_fmSolo[i] : _fmMute[i];
            effectivePcm[i] = anySolo ? !_pcmSolo[i] : _pcmMute[i];
            _effectiveMuted[i] = effectiveFm[i];
            _effectiveMuted[8 + i] = effectivePcm[i];

            _fmRows[i].MuteButton.Background = _fmMute[i] ? MuteOnBg : ToggleOffBg;
            _fmRows[i].MuteButton.Foreground = _fmMute[i] ? Brushes.White : ToggleOffFg;
            _fmRows[i].SoloButton.Background = _fmSolo[i] ? SoloOnBg : ToggleOffBg;
            _fmRows[i].SoloButton.Foreground = _fmSolo[i] ? Brushes.White : ToggleOffFg;
            _fmRows[i].NameText.Foreground = effectiveFm[i] ? MutedNameBrush : ActiveNameBrush;

            _pcmRows[i].MuteButton.Background = _pcmMute[i] ? MuteOnBg : ToggleOffBg;
            _pcmRows[i].MuteButton.Foreground = _pcmMute[i] ? Brushes.White : ToggleOffFg;
            _pcmRows[i].SoloButton.Background = _pcmSolo[i] ? SoloOnBg : ToggleOffBg;
            _pcmRows[i].SoloButton.Foreground = _pcmSolo[i] ? Brushes.White : ToggleOffFg;
            _pcmRows[i].NameText.Foreground = effectivePcm[i] ? MutedNameBrush : ActiveNameBrush;
        }

        _player.SetChannelMutes(effectiveFm, effectivePcm);
    }

    private void OnClearMuteSoloClick(object sender, RoutedEventArgs e)
    {
        Array.Clear(_fmMute);
        Array.Clear(_fmSolo);
        Array.Clear(_pcmMute);
        Array.Clear(_pcmSolo);
        for (int i = 0; i < 8; i++)
        {
            _fmRows[i].MuteButton.IsChecked = false;
            _fmRows[i].SoloButton.IsChecked = false;
            _pcmRows[i].MuteButton.IsChecked = false;
            _pcmRows[i].SoloButton.IsChecked = false;
        }
        ApplyMuteSoloStates();
    }

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        double pos = _player.PositionSeconds;
        TxtTime.Text = FormatTime(pos);
        TxtLoop.Text = $"Loop: {_player.CurrentLoop}";
        TxtSpeed.Text = FormatSpeed(_player.PlaybackSpeed);
        TxtSnapshots.Text = $"Snap: {_player.SnapshotCount}";

        bool playing = _player.IsPlaying;
        ChannelMonitorState[]? monitorStates = playing ? _player.GetChannelMonitorStates() : null;

        // 簡易レベルメーターの更新（再生中・停止直後の減衰含む）
        for (int s = 0; s < 16; s++)
        {
            var row = GetRowBySlot(s);
            if (monitorStates != null)
            {
                var ms = monitorStates[s];
                if (ms.KeyOnSerial > row.LastKeyOnSerial)
                {
                    row.LastKeyOnSerial = ms.KeyOnSerial;
                    row.Level = Math.Max(row.Level, Math.Clamp(ms.Velocity, 0.35f, 1.0f));
                }
                else if (ms.KeyOnSerial < row.LastKeyOnSerial)
                {
                    // 新規再生などでシリアルが巻き戻った場合は誤点灯させずリセットする
                    row.LastKeyOnSerial = ms.KeyOnSerial;
                    row.Level = 0;
                }
                else
                {
                    row.Level *= ms.IsKeyOn ? 0.93f : 0.84f;
                }
            }
            else
            {
                row.Level *= 0.80f;
            }
            if (row.Level < 0.02f) row.Level = 0;
            row.MeterFill.Width = MeterMaxWidth * row.Level;
        }

        // 鍵盤モニターウィンドウが開いていれば同期更新
        if (_keyboardWindow != null && _keyboardWindow.IsVisible)
        {
            _keyboardWindow.UpdateStates(monitorStates, _effectiveMuted, _usedChannels);
        }

        if (!playing)
        {
            if (_activeTraceSlot != -1)
            {
                _activeTraceSlot = -1;
                UpdateTraceHighlightVisual();
            }
            return;
        }

        var states = _player.GetTrackStates();
        var entries = new List<TrackHighlightEntry>(states.Count);

        for (int i = 0; i < 8; i++)
        {
            _fmRows[i].LineText.Text = "-";
            _pcmRows[i].LineText.Text = "-";
        }

        int followLine = -1;
        int followCol = 1;
        int followSlot = -1;
        int firstActiveLine = -1;
        int firstActiveCol = 1;
        int firstActiveSlot = -1;

        foreach (var st in states)
        {
            bool isPcm = st.ChannelLabel.StartsWith("PCM", StringComparison.OrdinalIgnoreCase) ||
                         st.ChannelLabel.StartsWith("ADPCM", StringComparison.OrdinalIgnoreCase);
            int slot = MapChannelLabelToSlot(st.ChannelLabel);

            if (st.Location.HasValue)
            {
                int lineNo = st.Location.Value.Line;
                int colNo = st.Range.HasValue ? st.Range.Value.CharStartInLine + 1 : 1;

                // 演奏開始後に編集されていれば現在の行・列番号へ変換して追従させる
                if (_playbackTracker != null &&
                    _playbackTracker.TryMapLocation(lineNo, colNo, Editor.Document, out int mappedLine, out int mappedCol))
                {
                    lineNo = mappedLine;
                    colNo = mappedCol;
                }

                if (slot >= 0 && slot < 16)
                {
                    var row = GetRowBySlot(slot);
                    row.LineText.Text = $"L{lineNo}";
                    row.LastLine = lineNo;
                    row.LastColumn = colNo;
                }

                if (st.Status == 0)
                {
                    if (firstActiveLine < 0)
                    {
                        firstActiveLine = lineNo;
                        firstActiveCol = colNo;
                        firstActiveSlot = slot;
                    }
                    if (_traceChannelSlot.HasValue && slot == _traceChannelSlot.Value)
                    {
                        followLine = lineNo;
                        followCol = colNo;
                        followSlot = slot;
                    }
                }
            }

            if (st.Range.HasValue && st.Status == 0)
            {
                // 演奏開始時のハイライト範囲を現在のドキュメントオフセットへ変換する（削除された箇所はスキップ）
                if (_playbackTracker != null &&
                    _playbackTracker.TryMapRange(st.Range.Value, Editor.Document, out int startOff, out int len))
                {
                    entries.Add(new TrackHighlightEntry(st.TrackIndex, startOff, len, isPcm));
                }
            }
        }

        // 指定トレース対象がなければ先頭のアクティブトラックを自動追従
        if (followLine < 0 && firstActiveLine >= 1)
        {
            followLine = firstActiveLine;
            followCol = firstActiveCol;
            followSlot = firstActiveSlot;
        }

        if (_activeTraceSlot != followSlot)
        {
            _activeTraceSlot = followSlot;
            UpdateTraceHighlightVisual();
        }

        _highlightRenderer.UpdateHighlights(entries);
        Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());

        if (_settings.AutoScrollFollow && !_autoScrollPausedByEdit && followLine >= 1 && followLine <= Editor.Document.LineCount)
        {
            var tv = Editor.TextArea.TextView;
            if (tv.VisualLinesValid && tv.VisualLines.Count > 0)
            {
                int top = tv.VisualLines[0].FirstDocumentLine.LineNumber;
                int bottom = tv.VisualLines[^1].LastDocumentLine.LineNumber;
                if (followLine < top || followLine > bottom)
                {
                    // スクロール時にカーソルも追従行へ移動し、カーソル操作時のガタつきを防止する
                    ScrollAndMoveCaret(followLine, followCol);
                }
            }
        }
    }

    private void ScrollAndMoveCaret(int line1Based, int col1Based)
    {
        if (line1Based < 1 || line1Based > Editor.Document.LineCount) return;
        var docLine = Editor.Document.GetLineByNumber(line1Based);
        int col = Math.Clamp(col1Based, 1, docLine.Length + 1);
        Editor.TextArea.Caret.Line = line1Based;
        Editor.TextArea.Caret.Column = col;
        Editor.ScrollToLine(line1Based);
    }

    private bool EnsureZmusicV2Exists()
    {
        if (!string.IsNullOrWhiteSpace(_settings.ZmusicV2ExePath) && File.Exists(_settings.ZmusicV2ExePath))
        {
            return true;
        }

        MessageBox.Show(
            this,
            "ZMUSIC.X (Ver.2) のパスが設定されていません。\n環境設定から ZMUSIC.X を指定してください。",
            "ZMuse",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        OnOpenSettings(this, new RoutedEventArgs());
        return !string.IsNullOrWhiteSpace(_settings.ZmusicV2ExePath) && File.Exists(_settings.ZmusicV2ExePath);
    }

    private CompileResult? RunCompile(bool silentIfMissing = false)
    {
        if (silentIfMissing)
        {
            if (string.IsNullOrWhiteSpace(_settings.ZmusicV2ExePath) || !File.Exists(_settings.ZmusicV2ExePath))
                return null;
        }
        else if (!EnsureZmusicV2Exists())
        {
            return null;
        }

        string baseDir = !string.IsNullOrEmpty(_currentFilePath)
            ? Path.GetDirectoryName(_currentFilePath) ?? Environment.CurrentDirectory
            : Environment.CurrentDirectory;
        string fileName = !string.IsNullOrEmpty(_currentFilePath)
            ? Path.GetFileName(_currentFilePath)
            : "untitled.zms";

        CompileResult res;
        try
        {
            res = ZmsV2Engine.CompileFromText(Editor.Text, fileName, baseDir, _settings.ZmusicV2ExePath, _settings.ZmusicEnvPaths);
        }
        catch (Exception ex)
        {
            if (!silentIfMissing)
            {
                MessageBox.Show(this, $"コンパイル中に例外が発生しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return null;
        }

        _lastCompile = res;
        TxtLog.Text = res.ConsoleOutput;
        LstErrors.ItemsSource = res.Errors;
        TabErrors.Header = $"エラー一覧 ({res.Errors.Count})";
        _highlightRenderer.UpdateErrorLines(res.Errors.Select(e => e.Line));
        Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());
        UpdateUsedChannels(res.ZmdInfo, res.SourceMap);

        if (res.Success)
        {
            TxtStatus.Text = $"コンパイル成功 ({res.ZmdBytes.Length:N0} bytes)";
        }
        else
        {
            TxtStatus.Text = $"コンパイルエラー ({res.Errors.Count} 件)";
            BottomTabs.SelectedIndex = 0;
        }
        return res;
    }

    private void OnCompileClick(object sender, RoutedEventArgs e)
    {
        RunCompile();
    }

    private void OnPlayFromStartClick(object sender, RoutedEventArgs e)
    {
        StartPlayback(fromCaret: false);
    }

    private void OnPlayFromCaretClick(object sender, RoutedEventArgs e)
    {
        StartPlayback(fromCaret: true);
    }

    private void StartPlayback(bool fromCaret)
    {
        var cr = RunCompile();
        if (cr == null || !cr.Success || cr.ZmdInfo == null || cr.SourceMap == null) return;

        // コンパイル直後のドキュメント状態を記録し、演奏中の編集でもハイライト位置を追従させる
        var tracker = new PlaybackSourceTracker(Editor.Document);

        string baseDir = !string.IsNullOrEmpty(_currentFilePath)
            ? Path.GetDirectoryName(_currentFilePath) ?? Environment.CurrentDirectory
            : Environment.CurrentDirectory;

        int startTrk = -1;
        int startOff = -1;
        string statusText = "再生中";
        if (fromCaret)
        {
            bool useMark = _markAnchor != null && !_markAnchor.IsDeleted;
            int targetLine = useMark ? _markAnchor!.Line : Editor.TextArea.Caret.Line;
            int targetCol = useMark ? 1 : Editor.TextArea.Caret.Column;

            if (cr.SourceMap.TryFindPlaybackStart(cr.ZmdInfo, targetLine, targetCol, out int trkIdx, out int zmdOff, out int resolvedLine))
            {
                startTrk = trkIdx;
                startOff = zmdOff;
                int slot = MapChannelLabelToSlot(cr.ZmdInfo.Tracks[trkIdx].ChannelLabel);
                if (slot >= 0) _traceChannelSlot = slot;

                if (useMark)
                {
                    statusText = resolvedLine == targetLine
                        ? $"再生中 (マーク L{targetLine} Trk{trkIdx + 1} から)"
                        : $"再生中 (マーク L{targetLine} → L{resolvedLine} Trk{trkIdx + 1} から)";
                }
                else
                {
                    statusText = resolvedLine == targetLine
                        ? $"再生中 (カーソル L{targetLine} Trk{trkIdx + 1} から)"
                        : $"再生中 (カーソル L{targetLine} → L{resolvedLine} Trk{trkIdx + 1} から)";
                }
            }
            else
            {
                statusText = useMark
                    ? $"再生中 (マーク L{targetLine} 以降にMMLなし・最初から)"
                    : "再生中 (カーソル以降にMMLなし・最初から)";
            }
        }

        // トレース対象が未使用チャンネルのままになっていたらリセット
        if (_traceChannelSlot.HasValue && !_usedChannels[_traceChannelSlot.Value])
        {
            _traceChannelSlot = null;
        }

        // レベルメーターのシリアル番号をリセット
        for (int s = 0; s < 16; s++)
        {
            var row = GetRowBySlot(s);
            row.LastKeyOnSerial = 0;
            row.Level = 0;
        }

        try
        {
            _player.Play(
                cr.ZmdBytes,
                baseDir,
                _settings.ZmusicV2ExePath,
                cr.SourceMap,
                _settings.Pcm8PolyMode,
                startTrk,
                startOff,
                _settings.ZmusicEnvPaths,
                _settings.MidiOutDeviceName,
                _settings.MidiAudioDelayMs);
            _playbackTracker = tracker;
            _playbackEdited = false;
            _autoScrollPausedByEdit = false;
            ApplyMuteSoloStates();
            TxtStatus.Text = _player.MidiDeviceUnavailable
                ? $"{statusText} ※MIDI 出力デバイス「{_settings.MidiOutDeviceName}」を開けません"
                : statusText;
        }
        catch (Exception ex)
        {
            _playbackTracker = null;
            _playbackEdited = false;
            _autoScrollPausedByEdit = false;
            MessageBox.Show(this, $"再生の開始に失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = "再生失敗";
        }
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        _player.Stop();
        ExitPlaybackMode("停止");
    }

    /// <summary>
    /// 再生モードを解除し、再生ハイライトとソース位置トラッカーをクリアする。
    /// </summary>
    private void ExitPlaybackMode(string statusText, bool checkExternalChanges = true)
    {
        _playbackTracker = null;
        _playbackEdited = false;
        _autoScrollPausedByEdit = false;
        _activeTraceSlot = -1;
        UpdateTraceHighlightVisual();
        _highlightRenderer.UpdateHighlights(Array.Empty<TrackHighlightEntry>());
        Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());
        TxtStatus.Text = statusText;

        // 監視イベントの取りこぼしに備え、エディタモード復帰時にも外部変更を確認する
        if (checkExternalChanges)
        {
            _pendingExternalReloadCheck = false;
            CheckAndHandleExternalFileChange();
        }
    }

    private void OnSeekBack5Click(object sender, RoutedEventArgs e)
    {
        PerformSeek(-5.0);
    }

    private void OnSeekForward5Click(object sender, RoutedEventArgs e)
    {
        PerformSeek(+5.0);
    }

    private void PerformSeek(double deltaSeconds)
    {
        if (!_player.IsPlaying) return;
        var res = _player.SeekRelative(deltaSeconds);
        if (res != null)
        {
            string dir = deltaSeconds < 0 ? "戻る" : "進む";
            TxtStatus.Text = $"{Math.Abs(deltaSeconds):0}秒{dir} → {FormatTime(res.ActualSeconds)} ({res.ElapsedWallMilliseconds:0}ms)";
        }
    }

    private void OnToggleMarkClick(object sender, RoutedEventArgs e)
    {
        ToggleMarkAtCaret();
    }

    private void OnClearMarkClick(object sender, RoutedEventArgs e)
    {
        ClearMark();
    }

    private void ToggleMarkAtCaret()
    {
        int caretLine = Editor.TextArea.Caret.Line;
        if (_markAnchor != null && !_markAnchor.IsDeleted && _markAnchor.Line == caretLine)
        {
            ClearMark();
            TxtStatus.Text = $"マークを解除しました (L{caretLine})";
            return;
        }

        if (caretLine < 1 || caretLine > Editor.Document.LineCount) return;

        DetachMarkAnchor();
        var docLine = Editor.Document.GetLineByNumber(caretLine);
        _markAnchor = Editor.Document.CreateAnchor(docLine.Offset);
        _markAnchor.SurviveDeletion = false;
        _markAnchor.Deleted += OnMarkAnchorDeleted;
        UpdateMarkUi();
        TxtStatus.Text = $"マークを設定しました (L{caretLine})";
    }

    private void ClearMark()
    {
        DetachMarkAnchor();
        UpdateMarkUi();
    }

    private void DetachMarkAnchor()
    {
        if (_markAnchor != null)
        {
            _markAnchor.Deleted -= OnMarkAnchorDeleted;
            _markAnchor = null;
        }
    }

    private void OnMarkAnchorDeleted(object? sender, EventArgs e)
    {
        // マーク行が削除された場合は自動でマークを解除する
        ClearMark();
        TxtStatus.Text = "マーク行が削除されたためマークを解除しました";
    }

    private void UpdateMarkUi()
    {
        if (_markAnchor != null && !_markAnchor.IsDeleted)
        {
            int line = _markAnchor.Line;
            BtnPlayFromCaretOrMark.Content = $"⇥ マークから L{line} (Shift+F5)";
            BtnPlayFromCaretOrMark.Background = PlayFromMarkBg;
            BtnToggleMark.Background = MarkOnBg;
            MenuPlayFromCaretOrMark.Header = $"マーク位置から再生 L{line}(_K)";
            _highlightRenderer.UpdateMarkedLine(line);
        }
        else
        {
            BtnPlayFromCaretOrMark.Content = "⇥ カーソルから (Shift+F5)";
            BtnPlayFromCaretOrMark.Background = PlayFromCaretBg;
            BtnToggleMark.Background = MarkOffBg;
            MenuPlayFromCaretOrMark.Header = "カーソル位置から再生(_K)";
            _highlightRenderer.UpdateMarkedLine(null);
        }
        Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());
    }

    private void OnOpenKeyboardMonitorClick(object sender, RoutedEventArgs e)
    {
        if (_keyboardWindow == null || !_keyboardWindow.IsLoaded)
        {
            _keyboardWindow = new KeyboardWindow { Owner = this };
            _keyboardWindow.Closed += (_, _) => _keyboardWindow = null;
            _keyboardWindow.Show();
        }
        else
        {
            _keyboardWindow.Activate();
        }
    }

    private void OnSpeedUpClick(object sender, RoutedEventArgs e) => StepSpeed(+1);
    private void OnSpeedDownClick(object sender, RoutedEventArgs e) => StepSpeed(-1);

    private void StepSpeed(int delta)
    {
        int next = Math.Clamp(CmbSpeed.SelectedIndex + delta, 0, CmbSpeed.Items.Count - 1);
        if (next != CmbSpeed.SelectedIndex)
        {
            CmbSpeed.SelectedIndex = next;
        }
    }

    private void OnSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbSpeed.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out double speed))
        {
            _player.PlaybackSpeed = speed;
            if (TxtSpeed != null) TxtSpeed.Text = FormatSpeed(speed);
        }
    }

    private void OnPcm8ModeChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.Pcm8PolyMode = ChkPcm8Poly.IsChecked == true;
        _settings.Save();
    }

    private void OnAutoScrollChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.AutoScrollFollow = ChkAutoScroll.IsChecked == true;
        // ユーザーが追従スクロールを ON に戻した場合は編集による一時停止を解除する
        if (_settings.AutoScrollFollow)
        {
            _autoScrollPausedByEdit = false;
        }
        _settings.Save();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            StartPlayback(fromCaret: true);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F5)
        {
            StartPlayback(fromCaret: false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F7)
        {
            RunCompile();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F3 && (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            FindReplaceBar.FindPrevious();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F3)
        {
            FindReplaceBar.FindNext();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            // 検索・置換バーにフォーカスがあれば再生中でもバーを閉じることを優先する
            if (FindReplaceBar.IsOpen && FindReplaceBar.IsKeyboardFocusWithin)
            {
                FindReplaceBar.CloseBar();
                e.Handled = true;
                return;
            }
            if (_player.IsPlaying)
            {
                OnStopClick(sender, e);
                e.Handled = true;
                return;
            }
            if (FindReplaceBar.IsOpen)
            {
                FindReplaceBar.CloseBar();
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.Left && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && _player.IsPlaying)
        {
            PerformSeek(-5.0);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Right && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && _player.IsPlaying)
        {
            PerformSeek(+5.0);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            StepSpeed(+1);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            StepSpeed(-1);
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            if (e.Key == Key.O)
            {
                OnOpenFile(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                OnSaveFileAs(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.S)
            {
                OnSaveFile(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.N)
            {
                OnNewFile(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.F)
            {
                FindReplaceBar.OpenFind();
                e.Handled = true;
            }
            else if (e.Key == Key.H)
            {
                FindReplaceBar.OpenReplace();
                e.Handled = true;
            }
            else if (e.Key == Key.M || e.Key == Key.F2)
            {
                ToggleMarkAtCaret();
                e.Handled = true;
            }
        }
    }

    private void OnErrorDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LstErrors.SelectedItem is CompileError err && err.Line >= 1)
        {
            JumpToLine(err.Line);
        }
    }

    private void OnWindowContentRendered(object? sender, EventArgs e)
    {
        // 起動時の初回描画完了後にエディタ（AvalonEdit の TextArea）へ確実にキーボードフォーカスを移す
        FocusEditor();
    }

    private void FocusEditor()
    {
        // マウスクリック処理完了後に AvalonEdit の TextArea へ確実にキーボードフォーカスを移す
        Dispatcher.BeginInvoke(() =>
        {
            Editor.Focus();
            Editor.TextArea.Focus();
            Keyboard.Focus(Editor.TextArea);
        }, DispatcherPriority.Input);
    }

    private void JumpToLine(int line1Based)
    {
        if (line1Based < 1 || line1Based > Editor.Document.LineCount) return;
        var docLine = Editor.Document.GetLineByNumber(line1Based);
        Editor.TextArea.Caret.Offset = docLine.Offset;
        Editor.ScrollToLine(line1Based);
        FocusEditor();
    }

    private void OnCaretPositionChanged(object? sender, EventArgs e)
    {
        var loc = Editor.TextArea.Caret.Location;
        TxtCaret.Text = $"Ln {loc.Line}, Col {loc.Column}";
        _highlightRenderer.UpdateCaretLine(loc.Line);
        Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());
    }

    private void OnFindClick(object sender, RoutedEventArgs e) => FindReplaceBar.OpenFind();
    private void OnFindNextClick(object sender, RoutedEventArgs e) => FindReplaceBar.FindNext();
    private void OnFindPreviousClick(object sender, RoutedEventArgs e) => FindReplaceBar.FindPrevious();
    private void OnReplaceClick(object sender, RoutedEventArgs e) => FindReplaceBar.OpenReplace();

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_markAnchor != null)
        {
            if (_markAnchor.IsDeleted)
            {
                ClearMark();
            }
            else
            {
                UpdateMarkUi();
            }
        }

        // 編集中に検索バーが開いていればハイライトと一致件数を同期する
        FindReplaceBar.RefreshHighlightsIfOpen();

        if (_suppressDirty) return;

        // 演奏中にソースが編集されたら、カーソル奪取を防ぐため追従スクロールを一時停止して通知する
        if (_player.IsPlaying && !_playbackEdited)
        {
            _playbackEdited = true;
            _autoScrollPausedByEdit = true;
            TxtStatus.Text = "再生中 (編集あり・再再生で反映)";
        }
        else if (_player.IsPlaying)
        {
            _autoScrollPausedByEdit = true;
        }
    }

    private void OnUndoStackPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_suppressDirty) return;
        if (e.PropertyName == nameof(UndoStack.IsOriginalFile) || string.IsNullOrEmpty(e.PropertyName))
        {
            // AvalonEdit の Undo/Redo は TextChanged 発火後に IsOriginalFile を更新するため、ここで同期する
            bool newDirty = !Editor.Document.UndoStack.IsOriginalFile;
            if (_isDirty != newDirty)
            {
                _isDirty = newDirty;
                UpdateTitle();
            }
        }
    }

    private void SetEditorText(string text, bool markClean, bool clearUndoStack = true)
    {
        _suppressDirty = true;
        Editor.Document.Text = text;
        if (markClean)
        {
            if (clearUndoStack)
            {
                // 前ファイルの Undo/Redo 履歴へ戻らないようクリアする
                Editor.Document.UndoStack.ClearAll();
            }
            // 現在の内容を未保存判定の基準点として記録する
            Editor.Document.UndoStack.MarkAsOriginalFile();
            _isDirty = false;
        }
        _suppressDirty = false;
        _highlightRenderer.UpdateCaretLine(Editor.TextArea.Caret.Line);
        Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());
        UpdateTitle();
    }

    private void UpdateTitle()
    {
        string name = string.IsNullOrEmpty(_currentFilePath) ? "無題.zms" : Path.GetFileName(_currentFilePath);
        string dirty = _isDirty ? " *" : string.Empty;
        Title = $"{name}{dirty} - {AppInfo.ProductName} v{AppInfo.Version} (ZMUSIC v2)";
    }

    private bool ConfirmDiscardIfDirty()
    {
        if (!_isDirty) return true;
        var r = MessageBox.Show(
            this,
            "未保存の変更があります。保存しますか？",
            "確認",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        if (r == MessageBoxResult.Yes) return SaveCurrentFile();
        return true;
    }

    private void OnNewFile(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardIfDirty()) return;
        _player.Stop();
        ExitPlaybackMode("停止", checkExternalChanges: false);
        _fileWatcher.Stop();
        _pendingExternalReloadCheck = false;
        _currentFilePath = string.Empty;
        _lastCompile = null;
        _traceChannelSlot = null;
        ClearMark();
        UpdateUsedChannels(null);
        _highlightRenderer.UpdateErrorLines(Array.Empty<int>());
        _highlightRenderer.UpdateHighlights(Array.Empty<TrackHighlightEntry>());
        SetEditorText(GetInitialTemplate(), markClean: true);
        FindReplaceBar.RefreshHighlightsIfOpen();
        TxtStatus.Text = "新規作成";
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardIfDirty()) return;
        var dlg = new OpenFileDialog
        {
            Title = "ZMS ファイルを開く",
            Filter = "ZMUSIC ソース (*.zms;*.opm)|*.zms;*.opm|すべてのファイル (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            LoadFile(dlg.FileName);
        }
    }

    private void LoadFile(string path)
    {
        try
        {
            _player.Stop();
            ExitPlaybackMode("停止", checkExternalChanges: false);
            byte[] bytes = File.ReadAllBytes(path);
            string text = Sjis.GetString(bytes);
            _currentFilePath = Path.GetFullPath(path);
            _lastCompile = null;
            _traceChannelSlot = null;
            UpdateUsedChannels(null);
            _settings.LastOpenedFile = _currentFilePath;
            _settings.Save();
            _highlightRenderer.UpdateErrorLines(Array.Empty<int>());
            _highlightRenderer.UpdateHighlights(Array.Empty<TrackHighlightEntry>());
            SetEditorText(text, markClean: true);
            _pendingExternalReloadCheck = false;
            _fileWatcher.Watch(_currentFilePath, bytes);
            FindReplaceBar.RefreshHighlightsIfOpen();
            TxtStatus.Text = $"読み込み完了: {Path.GetFileName(path)}";
            // 読み込み直後から右パネルのトラック番号表示・未使用グレーアウト・クリック移動を使えるようにする
            RunCompile(silentIfMissing: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"ファイルを開けませんでした:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnExternalFileChanged(object? sender, EventArgs e)
    {
        // 確認ダイアログ表示中は多重表示を防ぎ、閉じた後に再チェックする
        if (_isReloadPromptOpen)
        {
            _pendingExternalReloadCheck = true;
            return;
        }
        CheckAndHandleExternalFileChange();
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_initializing) return;

        // ウィンドウ復帰時の取りこぼし対策。確認ダイアログ表示中のみ閉じた後へ保留する
        if (_isReloadPromptOpen)
        {
            _pendingExternalReloadCheck = true;
            return;
        }
        CheckAndHandleExternalFileChange();
    }

    private void CheckAndHandleExternalFileChange()
    {
        if (string.IsNullOrEmpty(_currentFilePath) || _isReloadPromptOpen)
        {
            return;
        }

        _pendingExternalReloadCheck = false;
        if (!_fileWatcher.TryCheckExternalChange(out byte[]? newBytes, out var snapshot) ||
            newBytes == null || snapshot == null)
        {
            return;
        }

        bool isPlaying = _player.IsPlaying;
        if (!isPlaying && !_isDirty)
        {
            // エディタモードかつ未編集状態なら確認なしで自動再読み込みする
            ReloadCurrentFileFromDisk(newBytes, snapshot);
            return;
        }

        // 演奏中または未保存の変更がある場合はユーザーに確認ダイアログを表示する
        _isReloadPromptOpen = true;
        try
        {
            string fileName = Path.GetFileName(_currentFilePath);
            string message;
            if (isPlaying && _isDirty)
            {
                message = $"ファイル \"{fileName}\" が他のプロセスによって変更されました。\n演奏を停止し、未保存の変更を破棄して再読み込みしますか？";
            }
            else if (isPlaying)
            {
                message = $"ファイル \"{fileName}\" が他のプロセスによって変更されました。\n演奏を停止して再読み込みしますか？";
            }
            else
            {
                message = $"ファイル \"{fileName}\" が他のプロセスによって変更されました。\n未保存の変更を破棄して再読み込みしますか？";
            }

            var result = MessageBox.Show(
                this,
                message,
                "ファイルの再読み込み確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                // ダイアログ表示中にさらに更新されていた場合は最新の内容を採用する
                byte[] reloadBytes = newBytes;
                ExternalFileWatcher.FileSnapshot reloadSnapshot = snapshot;
                if (_fileWatcher.TryCheckExternalChange(out byte[]? latestBytes, out var latestSnapshot) &&
                    latestBytes != null && latestSnapshot != null)
                {
                    reloadBytes = latestBytes;
                    reloadSnapshot = latestSnapshot;
                }

                // 再生中のまま再読み込みするとトレース位置やハイライトがずれるため、先に演奏を停止する
                if (_player.IsPlaying)
                {
                    _player.Stop();
                    ExitPlaybackMode("停止", checkExternalChanges: false);
                }
                ReloadCurrentFileFromDisk(reloadBytes, reloadSnapshot);
            }
            else
            {
                // 現在の演奏・編集内容を維持し、停止後も含めて同じ変更に対する再通知を抑止する
                _fileWatcher.AcceptSnapshot(snapshot);
            }
        }
        finally
        {
            _isReloadPromptOpen = false;
        }

        // ダイアログ表示中に別の外部変更が通知されていた場合は続けてチェックする
        if (_pendingExternalReloadCheck)
        {
            Dispatcher.BeginInvoke(CheckAndHandleExternalFileChange);
        }
    }

    private void ReloadCurrentFileFromDisk(byte[] bytes, ExternalFileWatcher.FileSnapshot snapshot)
    {
        // 再読み込み後に可能な限り同じ閲覧位置を維持するため、カーソル・スクロール・マーク行を退避する
        int savedLine = Editor.TextArea.Caret.Line;
        int savedCol = Editor.TextArea.Caret.Column;
        double savedVerticalOffset = Editor.VerticalOffset;
        double savedHorizontalOffset = Editor.HorizontalOffset;
        int? savedMarkLine = _markAnchor != null && !_markAnchor.IsDeleted ? _markAnchor.Line : null;

        // テキスト置換時にマーク削除イベントが誤発火しないよう事前に解除する
        DetachMarkAnchor();

        string text = Sjis.GetString(bytes);
        // 再読み込み自体を 1 回の Undo 操作として残し、現在位置をクリーン基準点にする
        SetEditorText(text, markClean: true, clearUndoStack: false);
        _fileWatcher.AcceptSnapshot(snapshot);

        // カーソル位置を行数・列数の範囲内へクランプして復元する
        int lineCount = Math.Max(1, Editor.Document.LineCount);
        int targetLine = Math.Clamp(savedLine, 1, lineCount);
        var docLine = Editor.Document.GetLineByNumber(targetLine);
        int targetCol = Math.Clamp(savedCol, 1, docLine.Length + 1);
        Editor.TextArea.Caret.Line = targetLine;
        Editor.TextArea.Caret.Column = targetCol;

        // スクロール位置を復元する
        Editor.ScrollToVerticalOffset(savedVerticalOffset);
        Editor.ScrollToHorizontalOffset(savedHorizontalOffset);

        // マーク行が有効範囲内なら再設定し、範囲外なら解除する
        if (savedMarkLine.HasValue && savedMarkLine.Value >= 1 && savedMarkLine.Value <= lineCount)
        {
            var markLine = Editor.Document.GetLineByNumber(savedMarkLine.Value);
            _markAnchor = Editor.Document.CreateAnchor(markLine.Offset);
            _markAnchor.SurviveDeletion = false;
            _markAnchor.Deleted += OnMarkAnchorDeleted;
            UpdateMarkUi();
        }
        else
        {
            ClearMark();
        }

        FindReplaceBar.RefreshHighlightsIfOpen();
        var cr = RunCompile(silentIfMissing: true);

        string fileName = Path.GetFileName(_currentFilePath);
        if (cr != null && !cr.Success)
        {
            TxtStatus.Text = $"外部変更を再読み込みしました: {fileName} (エラー {cr.Errors.Count} 件)";
        }
        else
        {
            TxtStatus.Text = $"外部変更を検出したため再読み込みしました: {fileName}";
        }
    }

    private void OnSaveFile(object sender, RoutedEventArgs e)
    {
        SaveCurrentFile();
    }

    private void OnSaveFileAs(object sender, RoutedEventArgs e)
    {
        SaveFileAs();
    }

    private bool SaveCurrentFile()
    {
        if (string.IsNullOrEmpty(_currentFilePath))
        {
            return SaveFileAs();
        }
        return WriteFile(_currentFilePath);
    }

    private bool SaveFileAs()
    {
        var dlg = new SaveFileDialog
        {
            Title = "ZMS ファイルを保存",
            Filter = "ZMUSIC ソース (*.zms)|*.zms|OPM ファイル (*.opm)|*.opm|すべてのファイル (*.*)|*.*",
            FileName = string.IsNullOrEmpty(_currentFilePath) ? "untitled.zms" : Path.GetFileName(_currentFilePath)
        };
        if (dlg.ShowDialog(this) == true)
        {
            return WriteFile(dlg.FileName);
        }
        return false;
    }

    private bool WriteFile(string path)
    {
        string normalized = Editor.Text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
        byte[] writtenBytes = Sjis.GetBytes(normalized);
        string fullPath = path;
        bool saved = false;

        // 自身による保存で外部変更通知が誤発火しないよう監視を一時抑止する
        _fileWatcher.BeginInternalWrite();
        try
        {
            File.WriteAllBytes(path, writtenBytes);
            fullPath = Path.GetFullPath(path);
            _currentFilePath = fullPath;
            _settings.LastOpenedFile = _currentFilePath;
            _settings.Save();
            Editor.Document.UndoStack.MarkAsOriginalFile();
            _isDirty = false;
            _pendingExternalReloadCheck = false;
            UpdateTitle();
            TxtStatus.Text = $"保存完了: {Path.GetFileName(path)}";
            saved = true;
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"保存に失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _fileWatcher.EndInternalWrite(fullPath, saved ? writtenBytes : null);
        }
    }

    private async void OnExportWav(object sender, RoutedEventArgs e)
    {
        var cr = RunCompile();
        if (cr == null || !cr.Success) return;

        var dlg = new SaveFileDialog
        {
            Title = "WAV ファイルを書き出し（60秒分）",
            Filter = "WAV ファイル (*.wav)|*.wav",
            FileName = string.IsNullOrEmpty(_currentFilePath)
                ? "output.wav"
                : Path.ChangeExtension(Path.GetFileName(_currentFilePath), ".wav")
        };
        if (dlg.ShowDialog(this) != true) return;

        string baseDir = !string.IsNullOrEmpty(_currentFilePath)
            ? Path.GetDirectoryName(_currentFilePath) ?? Environment.CurrentDirectory
            : Environment.CurrentDirectory;
        string outPath = dlg.FileName;
        bool poly = _settings.Pcm8PolyMode;
        string zmusicPath = _settings.ZmusicV2ExePath;
        string zmusicEnvPaths = _settings.ZmusicEnvPaths;

        TxtStatus.Text = "WAV 書き出し中...";
        var progress = new Progress<double>(p => TxtStatus.Text = $"WAV 書き出し中... {p * 100:0}%");

        try
        {
            await Task.Run(() => ZmsV2Engine.ExportWav(cr.ZmdBytes, baseDir, zmusicPath, outPath, 60.0, poly, 44100, progress, CancellationToken.None, zmusicEnvPaths));
            TxtStatus.Text = $"WAV 書き出し完了: {Path.GetFileName(outPath)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"WAV 書き出しに失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = "WAV 書き出し失敗";
        }
    }

    private bool EnsureZpcnvRExists()
    {
        if (!string.IsNullOrWhiteSpace(_settings.ZpcnvRExePath) && File.Exists(_settings.ZpcnvRExePath))
        {
            return true;
        }

        MessageBox.Show(
            this,
            "ZPCNV.R のパスが設定されていません。\n環境設定から ZPCNV.R を指定してください。",
            "ZMuse",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        OnOpenSettings(this, new RoutedEventArgs());
        return !string.IsNullOrWhiteSpace(_settings.ZpcnvRExePath) && File.Exists(_settings.ZpcnvRExePath);
    }

    private async void OnBuildZpd(object sender, RoutedEventArgs e)
    {
        if (_zpdCts != null)
        {
            MessageBox.Show(this, "現在 ZPD を作成中です。", "ZMuse", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!EnsureZpcnvRExists()) return;

        string? initialDir = !string.IsNullOrEmpty(_currentFilePath)
            ? Path.GetDirectoryName(_currentFilePath)
            : null;

        var openDlg = new OpenFileDialog
        {
            Title = "変換元の PCM 定義ファイル (.CNF) を選択",
            Filter = "ADPCM 定義ファイル (*.cnf)|*.cnf|すべてのファイル (*.*)|*.*",
            InitialDirectory = initialDir ?? string.Empty
        };
        if (openDlg.ShowDialog(this) != true) return;

        string cnfPath = openDlg.FileName;
        var saveDlg = new SaveFileDialog
        {
            Title = "出力先の PCM データ (.ZPD) を指定",
            Filter = "ZMUSIC PCM データ (*.ZPD)|*.ZPD|すべてのファイル (*.*)|*.*",
            InitialDirectory = Path.GetDirectoryName(cnfPath) ?? string.Empty,
            FileName = Path.ChangeExtension(Path.GetFileName(cnfPath), ".ZPD")
        };
        if (saveDlg.ShowDialog(this) != true) return;

        string outZpdPath = saveDlg.FileName;
        string zpcnvPath = _settings.ZpcnvRExePath;
        string zmusicEnvPaths = _settings.ZmusicEnvPaths;

        using var cts = new CancellationTokenSource();
        _zpdCts = cts;
        BtnCancelBackgroundTask.Visibility = Visibility.Visible;
        TxtStatus.Text = $"ZPD 作成中: {Path.GetFileName(cnfPath)} ...";

        try
        {
            ZpcnvResult res = await Task.Run(
                () => ZpcnvRunner.Convert(cnfPath, outZpdPath, zpcnvPath, zmusicEnvPaths, displayComments: false, cancellationToken: cts.Token),
                cts.Token);

            TxtLog.Text = res.ConsoleOutput;
            BottomTabs.SelectedIndex = 1;

            if (res.Cancelled)
            {
                TxtStatus.Text = "ZPD 作成を中止しました";
            }
            else if (res.Success)
            {
                TxtStatus.Text = $"ZPD 作成完了: {Path.GetFileName(res.OutputZpdPath)} ({res.ZpdBytes.Length:N0} bytes, {res.ElapsedMilliseconds:F0}ms)";
                // 完了を分かりやすく知らせる情報ダイアログを表示する
                MessageBox.Show(
                    this,
                    $"ZPD ファイルの作成が完了しました。\n\n" +
                    $"出力先: {res.OutputZpdPath}\n" +
                    $"サイズ: {res.ZpdBytes.Length:N0} bytes\n" +
                    $"所要時間: {res.ElapsedMilliseconds:F0} ms",
                    "ZPD 作成完了",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                TxtStatus.Text = $"ZPD 作成失敗 (終了コード={res.ReturnCode})";
                MessageBox.Show(this, $"ZPD 作成に失敗しました (終了コード={res.ReturnCode})。\nログタブを確認してください。", "ZPCNV.R エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (OperationCanceledException)
        {
            TxtStatus.Text = "ZPD 作成を中止しました";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"ZPD 作成中に例外が発生しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = "ZPD 作成失敗";
        }
        finally
        {
            _zpdCts = null;
            BtnCancelBackgroundTask.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCancelBackgroundTask(object sender, RoutedEventArgs e)
    {
        if (_zpdCts != null && !_zpdCts.IsCancellationRequested)
        {
            TxtStatus.Text = "ZPD 作成を中止しています...";
            _zpdCts.Cancel();
        }
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_settings) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            ApplyEditorFont();
            _initializing = true;
            ChkPcm8Poly.IsChecked = _settings.Pcm8PolyMode;
            _initializing = false;
        }
    }

    private void OnOpenAbout(object sender, RoutedEventArgs e)
    {
        var dlg = new AboutDialog { Owner = this };
        dlg.ShowDialog();
    }

    private void OnExit(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!ConfirmDiscardIfDirty())
        {
            e.Cancel = true;
            return;
        }
        _zpdCts?.Cancel();
        _uiTimer.Stop();
        _fileWatcher.Dispose();
        _keyboardWindow?.Close();
        _player.Dispose();
    }

    private static string FormatSpeed(double speed)
    {
        if (Math.Abs(speed - 0.125) < 0.01) return "1/8x";
        if (Math.Abs(speed - 0.25) < 0.01) return "1/4x";
        if (Math.Abs(speed - 0.5) < 0.01) return "1/2x";
        return $"{speed:0.#}x";
    }

    private static string FormatTime(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
    }

    private static string GetInitialTemplate() =>
        """
        / ZMUSIC v2 サンプルテンプレート
        .COMMENT Sample Song

        (i)
        (b0)
        (m1,4000)(a FM1,1)

        (@1, 21, 10, 0, 7, 2, 24, 1, 1, 0, 0, 0
             21, 10, 0, 7, 2,  0, 1, 1, 0, 0, 0
             21, 10, 0, 7, 2, 24, 1, 1, 3, 0, 0
             21, 10, 0, 7, 2,  0, 1, 1, 3, 0, 0
              4,  5, 15)

        (t1) t140 @1 q8 v14 o4 l8 |: cdefgfed c4 r4 :|
        """;
}
