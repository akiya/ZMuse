using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Rendering;

namespace ZMuse.App.Editor;

/// <summary>
/// AvalonEdit 用のインライン検索・置換バー。
/// Ctrl+F（検索）・Ctrl+H（置換）・F3 / Shift+F3（前後検索）に対応する。
/// </summary>
public partial class FindReplaceBar : UserControl
{
    private TextEditor? _editor;
    private SearchHighlightRenderer? _highlightRenderer;
    private Action<string>? _reportStatus;
    private bool _suppressIncrementalSearch;

    /// <summary>
    /// 検索・置換バーが現在表示されているかどうか。
    /// </summary>
    public bool IsOpen => Visibility == Visibility.Visible;

    public FindReplaceBar()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 対象の TextEditor と検索ハイライトレンダラーを紐付ける。
    /// </summary>
    public void AttachEditor(
        TextEditor editor,
        SearchHighlightRenderer highlightRenderer,
        Action<string>? reportStatus = null)
    {
        _editor = editor;
        _highlightRenderer = highlightRenderer;
        _reportStatus = reportStatus;
        UpdateReadOnlyState(editor.IsReadOnly);
    }

    /// <summary>
    /// 検索モードでバーを開く（置換行は折りたたむ）。
    /// </summary>
    public void OpenFind()
    {
        OpenInternal(showReplace: false);
    }

    /// <summary>
    /// 置換モードでバーを開く（置換行を展開する）。
    /// </summary>
    public void OpenReplace()
    {
        OpenInternal(showReplace: true);
    }

    private void OpenInternal(bool showReplace)
    {
        SetReplaceRowVisible(showReplace);

        // 単一行の選択テキストがあれば検索語として自動入力する
        if (_editor != null && _editor.SelectionLength > 0)
        {
            string selected = _editor.SelectedText;
            if (!string.IsNullOrEmpty(selected) &&
                !selected.Contains('\r') &&
                !selected.Contains('\n'))
            {
                _suppressIncrementalSearch = true;
                TxtFind.Text = selected;
                _suppressIncrementalSearch = false;
            }
        }

        Visibility = Visibility.Visible;
        UpdateMatchesAndVisuals(currentIndex: FindCurrentExactMatchIndex());

        // フォーカス移動と全選択を確実に行うため Input 優先度で実行する
        Dispatcher.BeginInvoke(() =>
        {
            TxtFind.Focus();
            TxtFind.SelectAll();
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// バーを閉じ、検索ハイライトを解除してエディタへフォーカスを戻す。
    /// 検索語と大文字・小文字区別設定は、閉じた後の F3 / Shift+F3 用に保持する。
    /// </summary>
    public void CloseBar()
    {
        Visibility = Visibility.Collapsed;
        _highlightRenderer?.Clear();
        InvalidateEditorBackground();

        if (_editor != null)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _editor.Focus();
                _editor.TextArea.Focus();
                Keyboard.Focus(_editor.TextArea);
            }, DispatcherPriority.Input);
        }
    }

    /// <summary>
    /// 次の検索一致位置へ移動する。検索語が空の場合は検索バーを開く。
    /// </summary>
    public void FindNext()
    {
        NavigateMatch(forward: true);
    }

    /// <summary>
    /// 前の検索一致位置へ移動する。検索語が空の場合は検索バーを開く。
    /// </summary>
    public void FindPrevious()
    {
        NavigateMatch(forward: false);
    }

    /// <summary>
    /// 選択中の箇所が検索語に一致していれば置換して次へ移動し、一致していなければ次の一致を検索する。
    /// </summary>
    public void ReplaceCurrentAndFindNext()
    {
        if (_editor == null) return;
        if (_editor.IsReadOnly)
        {
            _reportStatus?.Invoke("再生中は置換できません");
            return;
        }

        string query = TxtFind.Text;
        if (string.IsNullOrEmpty(query))
        {
            return;
        }

        string replacement = TxtReplace.Text;
        bool matchCase = IsMatchCaseEnabled();
        StringComparison comparison = matchCase
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        int selStart = _editor.SelectionStart;
        int selLength = _editor.SelectionLength;

        if (selLength > 0 && string.Equals(_editor.SelectedText, query, comparison))
        {
            // 現在選択中の一致箇所を置換し、置換後の直後から次を検索する
            _editor.Document.Replace(selStart, selLength, replacement);
            int nextStartOffset = selStart + replacement.Length;
            NavigateMatchFromOffset(nextStartOffset, forward: true);
        }
        else
        {
            // 未選択または別文字列を選択中の場合は、まず一致箇所を選択する
            NavigateMatch(forward: true);
        }
    }

    /// <summary>
    /// 検索語に一致するすべての箇所を一括置換する（1回の Undo で元に戻せる）。
    /// </summary>
    public void ReplaceAll()
    {
        if (_editor == null) return;
        if (_editor.IsReadOnly)
        {
            _reportStatus?.Invoke("再生中は置換できません");
            return;
        }

        string query = TxtFind.Text;
        if (string.IsNullOrEmpty(query))
        {
            return;
        }

        string replacement = TxtReplace.Text;
        bool matchCase = IsMatchCaseEnabled();
        var matches = TextSearchHelper.FindAllMatches(_editor.Document.Text, query, matchCase);

        if (matches.Count == 0)
        {
            TxtMatchCount.Text = "一致なし";
            _highlightRenderer?.Clear();
            InvalidateEditorBackground();
            _reportStatus?.Invoke("一致する文字列が見つかりません");
            return;
        }

        // オフセットずれを防ぎ、1回の Undo 操作にまとめるため RunUpdate 内で末尾から置換する
        using (_editor.Document.RunUpdate())
        {
            for (int i = matches.Count - 1; i >= 0; i--)
            {
                var m = matches[i];
                _editor.Document.Replace(m.Offset, m.Length, replacement);
            }
        }

        UpdateMatchesAndVisuals(currentIndex: -1);
        _reportStatus?.Invoke($"{matches.Count} 件置換しました");
    }

    /// <summary>
    /// バーが開いている場合にハイライトと一致件数表示を最新のドキュメント内容で更新する。
    /// </summary>
    public void RefreshHighlightsIfOpen()
    {
        if (!IsOpen || _editor == null)
        {
            return;
        }

        UpdateMatchesAndVisuals(currentIndex: FindCurrentExactMatchIndex());
    }

    /// <summary>
    /// エディタの読み取り専用状態（再生中など）に合わせて置換ボタンの有効状態を更新する。
    /// </summary>
    public void UpdateReadOnlyState(bool isReadOnly)
    {
        BtnReplace.IsEnabled = !isReadOnly;
        BtnReplaceAll.IsEnabled = !isReadOnly;
    }

    private void SetReplaceRowVisible(bool visible)
    {
        ReplaceRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleReplace.Content = visible ? "▼" : "▶";
    }

    private bool IsMatchCaseEnabled() => ChkMatchCase.IsChecked == true;

    private void NavigateMatch(bool forward)
    {
        if (_editor == null) return;

        string query = TxtFind.Text;
        if (string.IsNullOrEmpty(query))
        {
            OpenFind();
            return;
        }

        // 次検索は選択末尾（なければキャレット）、前検索は選択先頭（なければキャレット）から探す
        int startOffset = forward
            ? (_editor.SelectionLength > 0 ? _editor.SelectionStart + _editor.SelectionLength : _editor.CaretOffset)
            : (_editor.SelectionLength > 0 ? _editor.SelectionStart : _editor.CaretOffset);

        NavigateMatchFromOffset(startOffset, forward);
    }

    private void NavigateMatchFromOffset(int startOffset, bool forward)
    {
        if (_editor == null) return;

        string query = TxtFind.Text;
        if (string.IsNullOrEmpty(query))
        {
            return;
        }

        var matches = TextSearchHelper.FindAllMatches(_editor.Document.Text, query, IsMatchCaseEnabled());
        if (matches.Count == 0)
        {
            if (IsOpen)
            {
                TxtMatchCount.Text = "一致なし";
                _highlightRenderer?.Clear();
                InvalidateEditorBackground();
            }
            _reportStatus?.Invoke("一致する文字列が見つかりません");
            return;
        }

        int targetIndex = forward
            ? TextSearchHelper.FindNextIndex(matches, startOffset, out bool wrapped)
            : TextSearchHelper.FindPreviousIndex(matches, startOffset, out wrapped);

        if (targetIndex < 0)
        {
            return;
        }

        SelectAndScrollToMatch(matches[targetIndex]);

        if (IsOpen)
        {
            _highlightRenderer?.UpdateMatches(matches);
            InvalidateEditorBackground();
            TxtMatchCount.Text = $"{targetIndex + 1} / {matches.Count}";
        }

        if (wrapped)
        {
            _reportStatus?.Invoke(forward ? "先頭から再検索しました" : "末尾から再検索しました");
        }
    }

    private void UpdateMatchesAndVisuals(int currentIndex)
    {
        if (_editor == null) return;

        string query = TxtFind.Text;
        if (string.IsNullOrEmpty(query))
        {
            TxtMatchCount.Text = string.Empty;
            _highlightRenderer?.Clear();
            InvalidateEditorBackground();
            return;
        }

        var matches = TextSearchHelper.FindAllMatches(_editor.Document.Text, query, IsMatchCaseEnabled());
        _highlightRenderer?.UpdateMatches(matches);
        InvalidateEditorBackground();

        if (matches.Count == 0)
        {
            TxtMatchCount.Text = "一致なし";
        }
        else if (currentIndex >= 0 && currentIndex < matches.Count)
        {
            TxtMatchCount.Text = $"{currentIndex + 1} / {matches.Count}";
        }
        else
        {
            TxtMatchCount.Text = $"{matches.Count} 件";
        }
    }

    private int FindCurrentExactMatchIndex()
    {
        if (_editor == null || string.IsNullOrEmpty(TxtFind.Text) || _editor.SelectionLength == 0)
        {
            return -1;
        }

        var matches = TextSearchHelper.FindAllMatches(_editor.Document.Text, TxtFind.Text, IsMatchCaseEnabled());
        int selStart = _editor.SelectionStart;
        int selLen = _editor.SelectionLength;
        for (int i = 0; i < matches.Count; i++)
        {
            if (matches[i].Offset == selStart && matches[i].Length == selLen)
            {
                return i;
            }
        }
        return -1;
    }

    private void SelectAndScrollToMatch(SearchMatch match)
    {
        if (_editor == null) return;

        _editor.Select(match.Offset, match.Length);
        var loc = _editor.Document.GetLocation(match.Offset);
        _editor.ScrollTo(loc.Line, loc.Column);
    }

    private void InvalidateEditorBackground()
    {
        _editor?.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
    }

    private void OnToggleReplaceClick(object sender, RoutedEventArgs e)
    {
        SetReplaceRowVisible(ReplaceRow.Visibility != Visibility.Visible);
    }

    private void OnFindTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressIncrementalSearch || _editor == null)
        {
            return;
        }

        string query = TxtFind.Text;
        if (string.IsNullOrEmpty(query))
        {
            UpdateMatchesAndVisuals(currentIndex: -1);
            return;
        }

        // インクリメンタル検索: 現在の選択先頭（なければキャレット）以降で一致する箇所へ移動する
        int startOffset = _editor.SelectionLength > 0 ? _editor.SelectionStart : _editor.CaretOffset;
        NavigateMatchFromOffset(startOffset, forward: true);
    }

    private void OnMatchCaseChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || !IsOpen)
        {
            return;
        }

        UpdateMatchesAndVisuals(currentIndex: FindCurrentExactMatchIndex());
    }

    private void OnFindPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 置換行が表示中の場合、Tab キーで置換先入力欄へ直接フォーカスを移す
        if (e.Key == Key.Tab &&
            (Keyboard.Modifiers & ModifierKeys.Shift) == 0 &&
            ReplaceRow.Visibility == Visibility.Visible)
        {
            TxtReplace.Focus();
            TxtReplace.SelectAll();
            e.Handled = true;
        }
    }

    private void OnReplacePreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Shift+Tab で置換元の入力欄へ直接フォーカスを戻す
        if (e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            TxtFind.Focus();
            TxtFind.SelectAll();
            e.Handled = true;
        }
    }

    private void OnFindKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                FindPrevious();
            }
            else
            {
                FindNext();
            }
            e.Handled = true;
        }
    }

    private void OnReplaceKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ReplaceCurrentAndFindNext();
            e.Handled = true;
        }
    }

    private void OnFindPrevClick(object sender, RoutedEventArgs e) => FindPrevious();
    private void OnFindNextClick(object sender, RoutedEventArgs e) => FindNext();
    private void OnReplaceClick(object sender, RoutedEventArgs e) => ReplaceCurrentAndFindNext();
    private void OnReplaceAllClick(object sender, RoutedEventArgs e) => ReplaceAll();
    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseBar();
}
