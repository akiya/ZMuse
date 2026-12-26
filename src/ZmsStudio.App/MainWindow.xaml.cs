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
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Microsoft.Win32;
using ZmsStudio.App.Audio;
using ZmsStudio.App.Editor;
using ZmsStudio.App.Settings;
using ZmsStudio.Core.ZMusic;

namespace ZmsStudio.App;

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
    }

    private readonly AppSettings _settings;
    private readonly ZmsAudioPlayer _player = new();
    private readonly PlaybackHighlightRenderer _highlightRenderer;
    private readonly DispatcherTimer _uiTimer;

    private KeyboardWindow? _keyboardWindow;

    private string _currentFilePath = string.Empty;
    private bool _isDirty;
    private bool _suppressDirty;
    private bool _initializing = true;

    private CompileResult? _lastCompile;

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

    private sealed class ChannelRowUi
    {
        public required Grid RowRoot { get; init; }
        public required Border NameBg { get; init; }
        public required TextBlock NameText { get; init; }
        public required ToggleButton MuteButton { get; init; }
        public required ToggleButton SoloButton { get; init; }
        public required Border MeterFill { get; init; }
        public required TextBlock LineText { get; init; }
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
        Editor.TextArea.Caret.PositionChanged += OnCaretPositionChanged;

        // チャンネル Mute / Solo / レベルメーター パネルを構築
        BuildChannelPanel();
        ApplyUsedChannelStyles();

        // 設定値を反映
        Editor.FontSize = _settings.FontSize;
        ChkPcm8Poly.IsChecked = _settings.Pcm8PolyMode;
        ChkAutoScroll.IsChecked = _settings.AutoScrollFollow;

        // プレイヤー終了イベント
        _player.PlaybackEnded += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            Editor.IsReadOnly = false;
            _activeTraceSlot = -1;
            UpdateTraceHighlightVisual();
            TxtStatus.Text = "停止";
            _highlightRenderer.UpdateHighlights(Array.Empty<TrackHighlightEntry>());
            Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());
        });

        // 60Hz UI 更新タイマー
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _uiTimer.Tick += OnUiTimerTick;
        _uiTimer.Start();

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
            using var stream = asm.GetManifestResourceStream("ZmsStudio.App.Editor.ZmsSyntaxHighlighting.xshd");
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

    private ChannelRowUi CreateChannelRow(string label, int ch, bool isPcm)
    {
        int slot = isPcm ? 8 + ch : ch;

        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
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
            Margin = new Thickness(0, 0, 2, 0),
            Background = TransparentBrush,
            Cursor = Cursors.Hand,
            ToolTip = "クリックしてこのチャンネルをトレース（演奏中）／行へジャンプ",
            Child = nameText
        };
        Grid.SetColumn(nameBg, 1);
        grid.Children.Add(nameBg);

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
        Grid.SetColumn(muteBtn, 2);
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
        Grid.SetColumn(soloBtn, 3);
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
        Grid.SetColumn(meterBg, 4);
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
        Grid.SetColumn(lineTxt, 5);
        grid.Children.Add(lineTxt);

        var rowUi = new ChannelRowUi
        {
            RowRoot = grid,
            NameBg = nameBg,
            NameText = nameText,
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
            if (_player.IsPlaying)
            {
                _traceChannelSlot = slot;
                _activeTraceSlot = slot;
                UpdateTraceHighlightVisual();
                if (rowUi.LastLine >= 1)
                {
                    ScrollAndMoveCaret(rowUi.LastLine, rowUi.LastColumn);
                }
            }
            else if (rowUi.LastLine >= 1)
            {
                JumpToLine(rowUi.LastLine);
            }
        }
        nameBg.MouseLeftButtonDown += ClickHandler;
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

    private void UpdateUsedChannels(ZmdInfo? zmdInfo)
    {
        Array.Clear(_usedChannels);
        if (zmdInfo != null)
        {
            foreach (var trk in zmdInfo.Tracks)
            {
                int slot = MapChannelLabelToSlot(trk.ChannelLabel);
                if (slot >= 0 && slot < 16)
                {
                    _usedChannels[slot] = true;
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
        TxtSpeed.Text = $"{_player.PlaybackSpeed:0.0}x";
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
                if (ms.KeyOnSerial != row.LastKeyOnSerial)
                {
                    row.LastKeyOnSerial = ms.KeyOnSerial;
                    row.Level = Math.Max(row.Level, Math.Clamp(ms.Velocity, 0.35f, 1.0f));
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
                entries.Add(new TrackHighlightEntry(st.TrackIndex, st.Range.Value, isPcm));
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

        if (_settings.AutoScrollFollow && followLine >= 1 && followLine <= Editor.Document.LineCount)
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
            "ZmsStudio",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        OnOpenSettings(this, new RoutedEventArgs());
        return !string.IsNullOrWhiteSpace(_settings.ZmusicV2ExePath) && File.Exists(_settings.ZmusicV2ExePath);
    }

    private CompileResult? RunCompile()
    {
        if (!EnsureZmusicV2Exists()) return null;

        string baseDir = !string.IsNullOrEmpty(_currentFilePath)
            ? Path.GetDirectoryName(_currentFilePath) ?? Environment.CurrentDirectory
            : Environment.CurrentDirectory;
        string fileName = !string.IsNullOrEmpty(_currentFilePath)
            ? Path.GetFileName(_currentFilePath)
            : "untitled.zms";

        CompileResult res;
        try
        {
            res = ZmsV2Engine.CompileFromText(Editor.Text, fileName, baseDir, _settings.ZmusicV2ExePath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"コンパイル中に例外が発生しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }

        _lastCompile = res;
        TxtLog.Text = res.ConsoleOutput;
        LstErrors.ItemsSource = res.Errors;
        TabErrors.Header = $"エラー一覧 ({res.Errors.Count})";
        _highlightRenderer.UpdateErrorLines(res.Errors.Select(e => e.Line));
        Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());
        UpdateUsedChannels(res.ZmdInfo);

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

        string baseDir = !string.IsNullOrEmpty(_currentFilePath)
            ? Path.GetDirectoryName(_currentFilePath) ?? Environment.CurrentDirectory
            : Environment.CurrentDirectory;

        int startTrk = -1;
        int startOff = -1;
        if (fromCaret)
        {
            int caretLine = Editor.TextArea.Caret.Line;
            int caretCol = Editor.TextArea.Caret.Column;
            int trkIdx = cr.SourceMap.FindTrackIndexAtLine(caretLine);
            if (trkIdx >= 0 && trkIdx < cr.ZmdInfo.Tracks.Count)
            {
                int srcByteOff = cr.SourceMap.GetByteOffsetFromLineAndCharCol(caretLine, caretCol);
                if (cr.SourceMap.TryFindZmdOffsetForSource(cr.ZmdInfo.Tracks[trkIdx], srcByteOff, out int zmdOff))
                {
                    startTrk = trkIdx;
                    startOff = zmdOff;
                    int slot = MapChannelLabelToSlot(cr.ZmdInfo.Tracks[trkIdx].ChannelLabel);
                    if (slot >= 0) _traceChannelSlot = slot;
                }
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
                startOff);
            // 再生中は文字入力・改行によるハイライトズレを防ぐため読み取り専用にする
            Editor.IsReadOnly = true;
            ApplyMuteSoloStates();
            TxtStatus.Text = fromCaret && startTrk >= 0
                ? $"再生中 (Trk{startTrk + 1} カーソル位置から)"
                : "再生中";
        }
        catch (Exception ex)
        {
            Editor.IsReadOnly = false;
            MessageBox.Show(this, $"再生の開始に失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = "再生失敗";
        }
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        _player.Stop();
        Editor.IsReadOnly = false;
        _activeTraceSlot = -1;
        UpdateTraceHighlightVisual();
        _highlightRenderer.UpdateHighlights(Array.Empty<TrackHighlightEntry>());
        Editor.TextArea.TextView.InvalidateLayer(AvalonEditLayer());
        TxtStatus.Text = "停止";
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

    private void OnSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbSpeed.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out double speed))
        {
            _player.PlaybackSpeed = speed;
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
        if (e.Key == Key.Escape && _player.IsPlaying)
        {
            OnStopClick(sender, e);
            e.Handled = true;
            return;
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
        }
    }

    private void OnErrorDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LstErrors.SelectedItem is CompileError err && err.Line >= 1)
        {
            JumpToLine(err.Line);
        }
    }

    private void JumpToLine(int line1Based)
    {
        if (line1Based < 1 || line1Based > Editor.Document.LineCount) return;
        var docLine = Editor.Document.GetLineByNumber(line1Based);
        Editor.TextArea.Caret.Offset = docLine.Offset;
        Editor.ScrollToLine(line1Based);
        Editor.Focus();
    }

    private void OnCaretPositionChanged(object? sender, EventArgs e)
    {
        var loc = Editor.TextArea.Caret.Location;
        TxtCaret.Text = $"Ln {loc.Line}, Col {loc.Column}";
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_suppressDirty) return;
        if (!_isDirty)
        {
            _isDirty = true;
            UpdateTitle();
        }
    }

    private void SetEditorText(string text, bool markClean)
    {
        _suppressDirty = true;
        Editor.Document.Text = text;
        _suppressDirty = false;
        if (markClean)
        {
            _isDirty = false;
        }
        UpdateTitle();
    }

    private void UpdateTitle()
    {
        string name = string.IsNullOrEmpty(_currentFilePath) ? "無題.zms" : Path.GetFileName(_currentFilePath);
        string dirty = _isDirty ? " *" : string.Empty;
        Title = $"{name}{dirty} - ZmsStudio (ZMUSIC v2)";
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
        OnStopClick(sender, e);
        _currentFilePath = string.Empty;
        _lastCompile = null;
        _traceChannelSlot = null;
        UpdateUsedChannels(null);
        _highlightRenderer.UpdateErrorLines(Array.Empty<int>());
        _highlightRenderer.UpdateHighlights(Array.Empty<TrackHighlightEntry>());
        SetEditorText(GetInitialTemplate(), markClean: true);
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
            OnStopClick(this, new RoutedEventArgs());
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
            TxtStatus.Text = $"読み込み完了: {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"ファイルを開けませんでした:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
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
        try
        {
            string normalized = Editor.Text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
            File.WriteAllBytes(path, Sjis.GetBytes(normalized));
            _currentFilePath = Path.GetFullPath(path);
            _settings.LastOpenedFile = _currentFilePath;
            _settings.Save();
            _isDirty = false;
            UpdateTitle();
            TxtStatus.Text = $"保存完了: {Path.GetFileName(path)}";
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"保存に失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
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

        TxtStatus.Text = "WAV 書き出し中...";
        var progress = new Progress<double>(p => TxtStatus.Text = $"WAV 書き出し中... {p * 100:0}%");

        try
        {
            await Task.Run(() => ZmsV2Engine.ExportWav(cr.ZmdBytes, baseDir, zmusicPath, outPath, 60.0, poly, 44100, progress));
            TxtStatus.Text = $"WAV 書き出し完了: {Path.GetFileName(outPath)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"WAV 書き出しに失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = "WAV 書き出し失敗";
        }
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_settings) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            Editor.FontSize = _settings.FontSize;
            _initializing = true;
            ChkPcm8Poly.IsChecked = _settings.Pcm8PolyMode;
            _initializing = false;
        }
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
        _uiTimer.Stop();
        _keyboardWindow?.Close();
        _player.Dispose();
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
