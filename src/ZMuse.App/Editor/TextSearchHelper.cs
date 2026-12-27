namespace ZMuse.App.Editor;

/// <summary>
/// テキスト検索で一致した1件の範囲（ドキュメント先頭からのオフセットと文字数）を表す。
/// </summary>
public readonly record struct SearchMatch(int Offset, int Length);

/// <summary>
/// エディタ内の文字列検索および前後移動インデックス計算を行うヘルパークラス。
/// </summary>
public static class TextSearchHelper
{
    /// <summary>
    /// 指定テキスト内から検索語に一致するすべての箇所を、重ならないように先頭から列挙する。
    /// </summary>
    /// <param name="text">検索対象テキスト。</param>
    /// <param name="query">検索文字列。</param>
    /// <param name="matchCase">true の場合は大文字・小文字を区別する。</param>
    /// <returns>一致範囲の一覧。テキストまたは検索語が空の場合は空リスト。</returns>
    public static List<SearchMatch> FindAllMatches(string text, string query, bool matchCase)
    {
        var matches = new List<SearchMatch>();
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query))
        {
            return matches;
        }

        StringComparison comparison = matchCase
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        int index = 0;
        while (index <= text.Length - query.Length)
        {
            int found = text.IndexOf(query, index, comparison);
            if (found < 0)
            {
                break;
            }

            matches.Add(new SearchMatch(found, query.Length));
            // 重ならないように一致箇所の直後から次を探す
            index = found + query.Length;
        }

        return matches;
    }

    /// <summary>
    /// 指定オフセット以降の最初の一致インデックスを返す。末尾まで見つからない場合は先頭へ折り返す。
    /// </summary>
    /// <param name="matches">検索一致一覧（オフセット昇順）。</param>
    /// <param name="startOffset">検索開始オフセット（この位置以上を対象とする）。</param>
    /// <param name="wrapped">末尾から先頭へ折り返した場合 true。</param>
    /// <returns>一致インデックス。一覧が空の場合は -1。</returns>
    public static int FindNextIndex(IReadOnlyList<SearchMatch> matches, int startOffset, out bool wrapped)
    {
        wrapped = false;
        if (matches.Count == 0)
        {
            return -1;
        }

        for (int i = 0; i < matches.Count; i++)
        {
            if (matches[i].Offset >= startOffset)
            {
                return i;
            }
        }

        // 末尾まで一致しなかったため先頭へ折り返す
        wrapped = true;
        return 0;
    }

    /// <summary>
    /// 指定オフセットより前の最後の一致インデックスを返す。先頭まで見つからない場合は末尾へ折り返す。
    /// </summary>
    /// <param name="matches">検索一致一覧（オフセット昇順）。</param>
    /// <param name="startOffset">検索開始オフセット（この位置未満を対象とする）。</param>
    /// <param name="wrapped">先頭から末尾へ折り返した場合 true。</param>
    /// <returns>一致インデックス。一覧が空の場合は -1。</returns>
    public static int FindPreviousIndex(IReadOnlyList<SearchMatch> matches, int startOffset, out bool wrapped)
    {
        wrapped = false;
        if (matches.Count == 0)
        {
            return -1;
        }

        for (int i = matches.Count - 1; i >= 0; i--)
        {
            if (matches[i].Offset < startOffset)
            {
                return i;
            }
        }

        // 先頭まで一致しなかったため末尾へ折り返す
        wrapped = true;
        return matches.Count - 1;
    }
}
