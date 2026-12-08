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
        // 预览源已按首尾片段裁剪（<see cref="ToolOutputStore.BuildPreviewSource"/> 插入
        // <see cref="ToolOutputStore.PreviewMarker"/>）时，中间的行数不可知：
        // 省略行写裸省略号，避免把「首尾片段里的行数」当成全文行数展示。
        var countVisible = !HasPreviewMarker(text);
        return kind switch
        {
            // Grok read.rs:305 的省略行是裸 `…`，首尾之间不写条数。
            "read" or "list" => HeadTailVisual(text, ReadHeadLines, ReadTailLines, withCount: false, columns),
            "execute" => HeadTailVisual(text, ExecuteHeadLines, ExecuteTailLines, withCount: countVisible, columns),
            _ => HeadTailVisual(text, DefaultHeadLines, 0, withCount: countVisible, columns),
        };
    }

    /// <summary>
    /// 单个逻辑行超过这个长度才改用尾部窗口折行（产品路径的预览源已被
    /// <see cref="ToolOutputStore.BuildPreviewSource"/> 夹到首尾切片，远小于此值）。
    /// </summary>
    private const int MaxExactLineChars = 64 * 1024;

    /// <summary>
    /// 省略行写精确条数的正文字符上限。产品路径里预览源最多 32K（首尾各 16K），
    /// diff 正文上限 200K，都在此上限内；更大的外部输入改为只扫首尾片段并写裸省略号，
    /// 成本与正文长度无关。
    /// </summary>
    private const int MaxExactCountChars = 256 * 1024;

    /// <summary>
    /// 标记只会落在首片段之后（<see cref="ToolOutputStore.BuildPreviewSource"/> 的 head 预算内），
    /// 只查前缀即可，避免对大正文做整段 <c>Contains</c>。
    /// </summary>
    private static bool HasPreviewMarker(string text)
    {
        var scan = Math.Min(text.Length, ToolOutputStore.PreviewSliceChars + 16);
        return text.AsSpan(0, scan).IndexOf(ToolOutputStore.PreviewMarker, StringComparison.Ordinal) >= 0;
    }

    /// <summary>按当前列宽把正文折成视觉行（Grok 的 word wrap：优先在行内空格处断开）。</summary>
    public static IReadOnlyList<string> WrapLines(string text, int columns = PreviewColumns)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;
        if (columns < 1) columns = 1;
        var walker = new VisualLineWalker(text, columns);
        while (walker.Next(out var start, out var length))
            result.Add(text.Substring(start, length));
        return result;
    }

    /// <summary>按列宽折算的视觉行数（长用户提示是否折叠、预览预算共用）。</summary>
    public static int VisualLineCount(string text, int columns = PreviewColumns)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (columns < 1) columns = 1;
        var count = 0;
        var walker = new VisualLineWalker(text, columns);
        while (walker.Next(out _, out _)) count++;
        return count;
    }

    /// <summary>
    /// 最多数到 <paramref name="limit"/> 行就停：判断「超过 3 行」不需要扫完整段正文。
    /// 返回值大于等于 <paramref name="limit"/> 时只保证「至少这么多」。
    /// </summary>
    public static int CountVisualLinesUpTo(string text, int columns, int limit)
    {
        if (string.IsNullOrEmpty(text) || limit <= 0) return 0;
        if (columns < 1) columns = 1;
        var count = 0;
        var walker = new VisualLineWalker(text, columns);
        while (count < limit && walker.Next(out _, out _)) count++;
        return count;
    }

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
        // 只物化前 lines+1 行：再多一行就足以判「超预算」，不必把后文全部折开。
        var head = new List<string>(lines + 1);
        var walker = new VisualLineWalker(text, columns);
        while (head.Count <= lines && walker.Next(out var start, out var length))
            head.Add(text.Substring(start, length));
        if (head.Count <= lines) return string.Join("\n", head);

        head.RemoveAt(head.Count - 1);
        var budget = Math.Max(1, columns - 2);
        head[lines - 1] = TrimToWidth(head[lines - 1], budget).TrimEnd() + " …";
        return string.Join("\n", head);
    }

    private static string HeadTailVisual(string text, int first, int last, bool withCount, int columns)
    {
        first = Math.Max(0, first);
        last = Math.Max(0, last);

        // 不写精确计数（read / list，或正文超过精确计数上限）时只扫「首尾预算 + 1 行」：
        // 越预算即停，成本与正文长度无关。需要精确计数（execute / 默认工具）时才有界地扫全文。
        var countVisible = withCount && text.Length <= MaxExactCountChars;
        var walker = new VisualLineWalker(text, columns);
        var head = new List<(int Start, int Length)>(Math.Min(first + 1, 16));
        var total = 0;
        var scanCap = countVisible ? int.MaxValue : first + last + 1;
        while (total < scanCap && walker.Next(out var start, out var length))
        {
            if (total < first) head.Add((start, length));
            total++;
        }

        if (total <= first + last)
            return string.Join('\n', WrapLines(text, columns));

        var marker = countVisible ? $"… +{total - first - last} lines" : "…";

        var output = new StringBuilder(Math.Min(text.Length, 4096));
        for (var i = 0; i < first && i < head.Count; i++)
        {
            if (i > 0) output.Append('\n');
            output.Append(text, head[i].Start, head[i].Length);
        }
        output.Append('\n').Append(marker);

        if (last > 0 && total > first)
        {
            var tail = TailVisual(text, last, columns);
            for (var i = 0; i < tail.Count; i++)
                output.Append('\n').Append(text, tail[i].Start, tail[i].Length);
        }
        return output.ToString();
    }

    /// <summary>从正文尾部反向取最后 <paramref name="last"/> 个视觉行（按原顺序返回）。</summary>
    private static List<(int Start, int Length)> TailVisual(string text, int last, int columns)
    {
        var tail = new List<(int Start, int Length)>(last);
        var pos = text.Length;
        while (pos > 0 && tail.Count < last)
        {
            var end = pos;
            if (end > 0 && text[end - 1] == '\n') end--;
            // 行尾的 '\r' 交给 walker 剥掉一次；这里再剥会吃掉连续 '\r' 中的第二个。
            var start = end > 0 ? text.LastIndexOf('\n', end - 1) + 1 : 0;
            CollectLineTail(text, start, end, columns, last - tail.Count, tail);
            pos = start;
        }
        tail.Reverse();
        return tail;
    }

    /// <summary>
    /// 取一个逻辑行的最后若干视觉行（逆序写入）。常规长度整行精确折行；
    /// 超长单行（产品路径不会出现）退化为尾部窗口，断点可能与行首对齐结果差一两列。
    /// </summary>
    private static void CollectLineTail(
        string text, int start, int end, int columns, int need, List<(int Start, int Length)> outReverse)
    {
        if (start >= end)
        {
            // 空逻辑行也是一个视觉行：漏掉它会让 tail 整体错位一行。
            if (need > 0) outReverse.Add((start, 0));
            return;
        }

        if (end - start <= MaxExactLineChars)
        {
            var lines = WrapRange(text, start, end, columns);
            var taken = 0;
            for (var i = lines.Count - 1; i >= 0 && taken < need; i--)
            {
                outReverse.Add(lines[i]);
                taken++;
            }
            return;
        }

        var cursor = end;
        var added = 0;
        while (cursor > start && added < need)
        {
            var window = Math.Min(Math.Max(columns * 2, 128), cursor - start);
            var windowStart = cursor - window;
            var lines = WrapRange(text, windowStart, cursor, columns);
            if (lines.Count == 0)
            {
                // 窗口内全是零宽组合符：再往前扩一个窗口。
                cursor = windowStart;
                continue;
            }
            var slice = lines[^1];
            outReverse.Add(slice);
            added++;
            cursor = slice.Start;
        }
    }

    /// <summary>把 [<paramref name="from"/>, <paramref name="to"/>) 折成视觉行切片（绝对下标）。</summary>
    private static List<(int Start, int Length)> WrapRange(string text, int from, int to, int columns)
    {
        var result = new List<(int Start, int Length)>();
        var walker = new VisualLineWalker(text, columns, from, to);
        while (walker.Next(out var start, out var length))
            result.Add((start, length));
        return result;
    }

    /// <summary>
    /// 逐条产出视觉行切片（原文下标 + 长度），不切字符串。折叠只需要首尾若干行，
    /// 用它替代「先把每一行都物化进 List&lt;string&gt;」可以消掉 O(行数) 的分配。
    /// </summary>
    private struct VisualLineWalker
    {
        private readonly string _text;
        private readonly int _columns;
        private readonly int _to;
        private int _logicalStart;
        private int _lineEnd;
        private int _next;
        private int _cursor;
        private bool _lineActive;
        private bool _done;

        public VisualLineWalker(string text, int columns, int from = 0, int to = -1)
        {
            _text = text;
            _columns = columns;
            _to = to < 0 ? text.Length : Math.Min(to, text.Length);
            _logicalStart = from;
            _done = from >= _to;
        }

        public bool Next(out int start, out int length)
        {
            start = 0;
            length = 0;
            while (!_done)
            {
                if (!_lineActive)
                {
                    if (_logicalStart >= _to)
                    {
                        _done = true;
                        return false;
                    }
                    var newline = _text.IndexOf('\n', _logicalStart);
                    if (newline < 0 || newline >= _to) newline = -1;
                    _lineEnd = newline < 0 ? _to : newline;
                    if (_lineEnd > _logicalStart && _text[_lineEnd - 1] == '\r') _lineEnd--;
                    _next = newline < 0 ? _to : newline + 1;
                    _cursor = _logicalStart;
                    _lineActive = true;
                }

                var end = _lineEnd;
                if (_cursor >= end)
                {
                    // 空逻辑行算一个视觉行；已被消费完的行则推进到下一逻辑行。
                    if (_cursor == _logicalStart)
                    {
                        start = _logicalStart;
                        length = 0;
                        AdvanceLogical();
                        return true;
                    }
                    AdvanceLogical();
                    continue;
                }

                var width = 0;
                var lastSpace = -1;
                var i = _cursor;
                while (i < end)
                {
                    var ch = _text[i];
                    if (ch < 128)
                    {
                        // ASCII 快路径：不经过 Rune 解码（正文绝大多数是 ASCII）。
                        var cell = ch == '\0' ? 0 : 1;
                        if (width + cell > _columns && i > _cursor) break;
                        if (ch == ' ') lastSpace = i;
                        width += cell;
                        i++;
                        continue;
                    }
                    if (Rune.DecodeFromUtf16(_text.AsSpan(i, end - i), out var rune, out var consumed) !=
                        OperationStatus.Done)
                    {
                        rune = Rune.ReplacementChar;
                        consumed = 1;
                    }
                    var wideCell = RuneWidth(rune);
                    if (width + wideCell > _columns && i > _cursor) break;
                    if (rune.Value == ' ') lastSpace = i;
                    width += wideCell;
                    i += consumed;
                }

                if (i >= end)
                {
                    start = _cursor;
                    length = end - _cursor;
                    AdvanceLogical();
                    return true;
                }

                var cut = lastSpace > _cursor ? lastSpace : i;
                start = _cursor;
                length = cut - _cursor;
                _cursor = lastSpace > _cursor ? lastSpace + 1 : i;
                while (_cursor < end && _text[_cursor] == ' ') _cursor++;
                return true;
            }
            return false;
        }

        private void AdvanceLogical()
        {
            _lineActive = false;
            _logicalStart = _next;
            _cursor = _next;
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
