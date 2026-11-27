using System.Text.RegularExpressions;

namespace Coax.Desktop.Services;

public enum TerminalLinkKind
{
    Url,
    File,
}

/// <summary>终端行内检测到的链接区间（字符下标，含行号后缀）。</summary>
public readonly record struct TerminalLinkSpan(int Start, int Length, string Target, TerminalLinkKind Kind);

/// <summary>
/// 普通文本链接检测（R3）：URL 与「路径[:行[:列]]」。
/// <para>
/// 只认形如 <c>https?://…</c> 的 URL，以及带目录分隔符且带扩展名的路径，避免把普通单词
/// 当成链接劫持输出。VS Code 也把这类嗅探做成可关闭项，这里默认开启但只对 Ctrl+悬停生效。
/// </para>
/// </summary>
public static class TerminalLinks
{
    private static readonly Regex UrlPattern = new(
        @"https?://[^\s<>""'`\]]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    // 目录前缀（盘符 / 相对 / 绝对 / 一级目录）+ 文件名 + 扩展名 + 可选 :line[:col]。
    private static readonly Regex FilePattern = new(
        @"(?:(?:[A-Za-z]:[\\/])|(?:\.{1,2}[\\/])|(?:[A-Za-z0-9_.-]+[\\/]))[^\s:*?""<>|]+\.(?:[A-Za-z0-9]{1,10})(?::\d+(?::\d+)?)?",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    private static readonly char[] Trailing = ['.', ',', ';', ':', ')', ']', '}', '\'', '"', '。', '，', '；', '）', '】'];

    /// <summary>行内全部链接（按起点升序，URL 优先于文件路径）。</summary>
    public static List<TerminalLinkSpan> Find(string text)
    {
        var spans = new List<TerminalLinkSpan>();
        if (string.IsNullOrEmpty(text)) return spans;

        try
        {
            foreach (Match match in UrlPattern.Matches(text))
            {
                var value = match.Value.TrimEnd(Trailing);
                if (value.Length <= "https://".Length) continue;
                spans.Add(new TerminalLinkSpan(match.Index, value.Length, value, TerminalLinkKind.Url));
            }
        }
        catch (RegexMatchTimeoutException) { /* 极长行：放弃这一行的 URL 检测 */ }

        try
        {
            foreach (Match match in FilePattern.Matches(text))
            {
                var value = match.Value;
                if (spans.Count > 0 && spans.Any(s => match.Index < s.Start + s.Length && match.Index + value.Length > s.Start))
                    continue;   // URL 已经覆盖这一段
                spans.Add(new TerminalLinkSpan(match.Index, value.Length, value, TerminalLinkKind.File));
            }
        }
        catch (RegexMatchTimeoutException) { /* 同上 */ }

        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        return spans;
    }

    /// <summary>字符下标 → 显示列（宽字符占两格）。搜索命中与链接命中共用这一张表。</summary>
    public static int[] ColumnMap(string text)
    {
        var map = new int[text.Length + 1];
        var col = 0;
        var pos = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var width = Math.Max(1, VtScreen.RuneWidth(rune.Value));
            var len = rune.Utf16SequenceLength;
            for (var i = 0; i < len && pos + i < map.Length; i++) map[pos + i] = col;
            pos += len;
            col += width;
            if (pos < map.Length) map[pos] = col;
        }
        if (pos < map.Length) map[pos] = col;
        return map;
    }
}
