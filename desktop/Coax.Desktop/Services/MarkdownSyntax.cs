namespace Coax.Desktop.Services;

/// <summary>
/// Markdown 公式的纯语法判定：行内 <c>$…$</c> 的收尾定位与块级 <c>$$</c> 围栏的封口查找。
/// 从 MarkdownBlock 抽出来单独成类，是因为这两条规则决定了「价格写法会不会被当成公式」以及
/// 「未闭合的 <c>$$</c> 会不会把后续正文整段吞进公式」，属于必须能被单测钉住的判据。
/// </summary>
public static class MarkdownSyntax
{
    /// <summary>
    /// 行内 <c>$…$</c> 的收尾定位：GitHub 规则要求开符号后非空白、收符号前非空白，
    /// 且收符号后不是数字（<c>$5 and $6</c> 是价格，不是公式）。找不到返回 -1。
    /// </summary>
    public static int FindInlineMathEnd(string text, int open)
    {
        if (open < 0 || open + 1 >= text.Length) return -1;
        if (char.IsWhiteSpace(text[open + 1]) || text[open + 1] == '$') return -1;
        for (var i = open + 2; i < text.Length; i++)
        {
            if (text[i] != '$') continue;
            if (char.IsWhiteSpace(text[i - 1])) continue;
            if (i + 1 < text.Length && char.IsDigit(text[i + 1])) continue;
            return i;
        }
        return -1;
    }

    /// <summary>
    /// 从 <paramref name="startLine"/> 起找块级 <c>$$</c> 的收尾行（行尾出现 <c>$$</c> 即可，
    /// 与渲染侧的「行尾封口」一致）；<paramref name="endLine"/> 为开区间上界。
    /// 找不到返回 -1 —— 调用方据此把整段当普通正文，绝不把后续内容渲染成公式。
    /// </summary>
    public static int FindMathFenceClose(System.Collections.Generic.IReadOnlyList<string> lines, int startLine, int endLine)
    {
        if (lines is null) return -1;
        var end = System.Math.Min(endLine, lines.Count);
        for (var i = System.Math.Max(0, startLine); i < end; i++)
        {
            var trimmed = (lines[i] ?? "").Trim();
            if (trimmed.Length >= 2 && trimmed.EndsWith("$$", System.StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    /// <summary>收尾行去掉末尾 <c>$$</c> 之后的行内正文（供块体最后一行拼接）。</summary>
    public static string ClosingLineTail(string line)
    {
        var trimmed = (line ?? "").Trim();
        // 收尾行形如 "c $$"：去掉封口记号后还要清掉尾随空白，否则公式体会带一个多余空格。
        return trimmed.Length >= 2 && trimmed.EndsWith("$$", System.StringComparison.Ordinal)
            ? trimmed[..^2].TrimEnd()
            : trimmed;
    }
}
