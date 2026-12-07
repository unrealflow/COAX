using System.Buffers;
using System.Globalization;
using System.Text;

namespace Coax.Acp;

/// <summary>
/// 折叠预览的行预算（Grok 的 <c>read.rs</c> / <c>execute.rs</c> / web·MCP 内联预算）：
/// Read 前 5 + 单独一行 <c>…</c> + 后 3；Execute 前 2 + <c>… +N lines</c> + 后 3；
/// 其余工具前 3 + <c>… +N lines</c>（Grok 的 <c>... (N more lines, ...)</c> 计数语义）。
/// Grok 先按终端列宽换成视觉行再截断（<c>read.rs:249</c>、<c>user.rs</c> 的 <c>wrap_prompt_lines</c>），
/// 这里的预算同样按视觉行计数：列宽用 Unicode 显示宽度（CJK / emoji 占 2 列）折算。
/// 纯字符串逻辑，桌面行模型与单测共用。
/// </summary>
public static class FoldPreviewContract
{
    public const int ReadHeadLines = 5;

    public const int ReadTailLines = 3;

    public const int ExecuteHeadLines = 2;

    public const int ExecuteTailLines = 3;

    public const int DefaultHeadLines = 3;

    /// <summary>
    /// 工具预览的列宽预算：等宽 12px 下约 346px，覆盖 900px 窗口里最窄的会话内容列（约 400px）。
    /// 预览按显示宽度预折行，控件以 NoWrap + MaxLines 兜底，视觉行不会超过首尾预算。
    /// </summary>
    public const int PreviewColumns = 48;

    /// <summary>
    /// 用户提示折叠的列宽预算：13px 正文字号下按窄气泡（520px 上限、900px 窗口）折算。
    /// 气泡更宽时只会更早折叠，不会把实际超过 3 行的提示完整展开。
    /// </summary>
    public const int PromptColumns = 48;

    /// <summary>按工具类型裁剪预览正文。空正文返回空串。</summary>
    public static string For(string kind, string text) => For(kind, text, PreviewColumns);

    /// <summary>按工具类型裁剪预览正文；行预算按 <paramref name="columns"/> 折算出的视觉行计。</summary>
    public static string For(string kind, string text, int columns)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (columns < 8) columns = 8;
        return kind switch
        {
            // Grok read.rs:305 的省略行是裸 `…`，首尾之间不写条数。
            "read" or "list" => HeadTailVisual(text, ReadHeadLines, ReadTailLines, withCount: false, columns),
            "execute" => HeadTailVisual(text, ExecuteHeadLines, ExecuteTailLines, withCount: true, columns),
            _ => HeadTailVisual(text, DefaultHeadLines, 0, withCount: true, columns),
        };
    }

    /// <summary>按当前列宽把正文折成视觉行（Grok 的 word wrap：优先在行内空格处断开）。</summary>
    public static IReadOnlyList<string> WrapLines(string text, int columns = PreviewColumns)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;
        if (columns < 1) columns = 1;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            AppendWrapped(result, text[start..i], columns);
            start = i + 1;
        }
        // 以换行结尾时不补一个空行：Grok 按 `str::lines` 的口径计数（trailing newline 不增行）。
        if (start < text.Length) AppendWrapped(result, text[start..], columns);
        return result;
    }

    /// <summary>按列宽折算的视觉行数（长用户提示是否折叠、预览预算共用）。</summary>
    public static int VisualLineCount(string text, int columns = PreviewColumns) =>
        string.IsNullOrEmpty(text) ? 0 : WrapLines(text, columns).Count;

    /// <summary>Unicode 显示宽度：CJK / emoji 占 2 列，组合符占 0 列。</summary>
    public static int DisplayWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var width = 0;
        var span = text.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            if (Rune.DecodeFromUtf16(span[i..], out var rune, out var consumed) != OperationStatus.Done)
            {
                width++;
                i++;
                continue;
            }
            width += RuneWidth(rune);
            i += consumed;
        }
        return width;
    }

    /// <summary>
    /// 长提示折叠态：前 N 个视觉行。超出时最后一行按预算截到 `columns-2` 列后追加 `" …"`，
    /// 省略号留在最后一行内（Grok user.rs 的 <c>wrap_prompt_lines</c>）。
    /// </summary>
    public static string HeadVisual(string text, int lines = 3, int columns = PromptColumns)
    {
        if (string.IsNullOrEmpty(text) || lines <= 0) return "";
        if (columns < 8) columns = 8;
        var wrapped = WrapLines(text, columns);
        if (wrapped.Count <= lines) return string.Join("\n", wrapped);

        var head = new List<string>(lines);
        for (var i = 0; i < lines; i++) head.Add(wrapped[i]);

        var budget = Math.Max(1, columns - 2);
        head[lines - 1] = TrimToWidth(head[lines - 1], budget).TrimEnd() + " …";
        return string.Join("\n", head);
    }

    private static string HeadTailVisual(string text, int first, int last, bool withCount, int columns)
    {
        var lines = WrapLines(text, columns);
        var total = lines.Count;
        if (total <= first + last) return string.Join("\n", lines);

        var output = new StringBuilder();
        for (var i = 0; i < first && i < total; i++)
        {
            if (i > 0) output.Append('\n');
            output.Append(lines[i]);
        }

        if (last <= 0)
        {
            output.Append('\n').Append(withCount ? $"… +{total - first} lines" : "…");
            return output.ToString();
        }

        output.Append('\n').Append(withCount ? $"… +{total - first - last} lines" : "…");
        for (var i = total - last; i < total; i++) output.Append('\n').Append(lines[i]);
        return output.ToString();
    }

    /// <summary>
    /// 视觉行切分：按显示宽度累计列数，优先在行内空格处断开；CJK / 长 token 按列硬断，
    /// 断点不落在代理对中间。
    /// </summary>
    private static void AppendWrapped(List<string> output, string line, int columns)
    {
        var end = line.Length;
        if (end > 0 && line[end - 1] == '\r') end--;
        if (end == 0)
        {
            output.Add("");
            return;
        }

        var start = 0;
        while (start < end)
        {
            var width = 0;
            var lastSpace = -1;
            var i = start;
            while (i < end)
            {
                if (Rune.DecodeFromUtf16(line.AsSpan(i, end - i), out var rune, out var consumed) !=
                    OperationStatus.Done)
                {
                    rune = Rune.ReplacementChar;
                    consumed = 1;
                }
                var cell = RuneWidth(rune);
                if (width + cell > columns && i > start) break;
                if (rune.Value == ' ') lastSpace = i;
                width += cell;
                i += consumed;
            }

            if (i >= end)
            {
                output.Add(line[start..end]);
                return;
            }

            var cut = lastSpace > start ? lastSpace : i;
            output.Add(line[start..cut]);
            start = lastSpace > start ? lastSpace + 1 : i;
            while (start < end && line[start] == ' ') start++;
        }
    }

    private static string TrimToWidth(string line, int maxWidth)
    {
        var width = 0;
        var i = 0;
        var span = line.AsSpan();
        while (i < span.Length)
        {
            if (Rune.DecodeFromUtf16(span[i..], out var rune, out var consumed) != OperationStatus.Done) break;
            var cell = RuneWidth(rune);
            if (width + cell > maxWidth) break;
            width += cell;
            i += consumed;
        }
        return line[..i];
    }

    private static int RuneWidth(Rune rune)
    {
        if (rune.Value == 0) return 0;
        if (Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;
        return IsWide(rune.Value) ? 2 : 1;
    }

    /// <summary>East Asian Wide / Fullwidth 与 emoji 的常用区段（Grok 的终端按 2 列计）。</summary>
    private static bool IsWide(int value) => value is
        >= 0x1100 and <= 0x115F or
        0x2329 or 0x232A or
        >= 0x2E80 and <= 0x303E or
        >= 0x3041 and <= 0x33FF or
        >= 0x3400 and <= 0x4DBF or
        >= 0x4E00 and <= 0x9FFF or
        >= 0xA000 and <= 0xA4CF or
        >= 0xA960 and <= 0xA97F or
        >= 0xAC00 and <= 0xD7A3 or
        >= 0xF900 and <= 0xFAFF or
        >= 0xFE10 and <= 0xFE19 or
        >= 0xFE30 and <= 0xFE6F or
        >= 0xFF00 and <= 0xFF60 or
        >= 0xFFE0 and <= 0xFFE6 or
        >= 0x1F300 and <= 0x1F64F or
        >= 0x1F900 and <= 0x1F9FF or
        >= 0x1FA70 and <= 0x1FAFF or
        >= 0x20000 and <= 0x3FFFD;
}
