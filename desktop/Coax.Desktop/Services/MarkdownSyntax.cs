namespace Coax.Desktop.Services;

/// <summary>
/// Markdown 公式的纯语法判定：行内 <c>\(…\)</c> 的收尾定位与块级 <c>$$</c> 围栏的封口查找。
/// 从 MarkdownBlock 抽出来单独成类，是因为这两条规则决定了「shell 变量 / 价格写法会不会被当成公式」以及
/// 「未闭合的 <c>$$</c> 会不会把后续正文整段吞进公式」，属于必须能被单测钉住的判据。
/// </summary>
public static class MarkdownSyntax
{
    /// <summary>
    /// 行内公式 <c>\(…\)</c> 的收尾定位（与 ChatACP 的 <c>splitMath</c> 同口径）。
    /// 单个 <c>$…$</c> 不是定界符：<c>POST "$env:COAX_URL"</c> 与 <c>$5 and $6</c> 都会被误判成公式。
    /// 返回收尾 <c>\)</c> 之前的反斜杠下标；找不到返回 -1。
    /// </summary>
    public static int FindInlineParenMathEnd(string text, int contentStart, int end)
    {
        if (text is null) return -1;
        var limit = System.Math.Min(end, text.Length);
        for (var i = contentStart; i + 1 < limit; i++)
        {
            if (text[i] != '\\') continue;
            if (text[i + 1] == ')') return i;
            i++; // 跳过被转义的字符：只有未转义的 `\)` 才封口。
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
