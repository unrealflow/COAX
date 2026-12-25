using System.Text.RegularExpressions;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>终端内搜索匹配策略（U-06 自 TerminalViewModel 拆出的纯函数，行为等价）。</summary>
internal static class TerminalSearch
{
    internal static Regex? BuildRegex(string query, bool regex, bool wholeWord, bool caseSensitive, out string? error)
    {
        error = null;
        if (!regex || query.Length == 0) return null;
        try
        {
            var pattern = wholeWord ? $@"\b(?:{query})\b" : query;
            var options = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
            return new Regex(pattern, options, TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException ex)
        {
            error = "Invalid regex: " + ex.Message;
            return null;
        }
    }

    /// <summary>行内命中（列区间）。普通串按大小写 / 整词过滤，正则直接用匹配区间。</summary>
    internal static List<(int Start, int End)> FindSpans(string text, string query, Regex? regex, bool wholeWord, bool caseSensitive)
    {
        var charSpans = new List<(int Start, int End)>();
        const int cap = 400;
        if (regex is not null)
        {
            try
            {
                foreach (Match match in regex.Matches(text))
                {
                    if (match.Length == 0) continue;
                    charSpans.Add((match.Index, match.Index + match.Length));
                    if (charSpans.Count >= cap) break;
                }
            }
            catch (RegexMatchTimeoutException) { /* 复杂表达式放弃这一行，不拖住 UI */ }
        }
        else
        {
            var cmp = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var at = 0;
            while (at <= text.Length - query.Length)
            {
                var index = text.IndexOf(query, at, cmp);
                if (index < 0) break;
                if (!wholeWord || IsWordBounded(text, index, query.Length))
                    charSpans.Add((index, index + query.Length));
                at = index + Math.Max(1, query.Length);
                if (charSpans.Count >= cap) break;
            }
        }
        return ToColumnSpans(text, charSpans);
    }

    /// <summary>字符下标 → 显示列（宽字符占两格）；命中区间按格切，渲染层不必再算宽度。</summary>
    private static List<(int Start, int End)> ToColumnSpans(string text, List<(int Start, int End)> charSpans)
    {
        var result = new List<(int Start, int End)>(charSpans.Count);
        if (charSpans.Count == 0) return result;
        var map = TerminalLinks.ColumnMap(text);
        foreach (var (start, end) in charSpans)
        {
            var s = map[Math.Clamp(start, 0, text.Length)];
            var e = map[Math.Clamp(end, 0, text.Length)];
            if (e > s) result.Add((s, e));
        }
        return result;
    }

    private static bool IsWordBounded(string text, int start, int length)
    {
        var before = start == 0 || !IsWordChar(text[start - 1]);
        var end = start + length;
        var after = end >= text.Length || !IsWordChar(text[end]);
        return before && after;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

}
