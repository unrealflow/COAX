using Coax.Acp;
using Coax.Desktop.Controls;

namespace Coax.Desktop.Services;

/// <summary>行内片段的样式类别（与 mdText / mdLink / mdFileRef 等主题类一一对应）。</summary>
public enum MdInlineStyle
{
    Normal,
    Bold,
    Italic,
    Strikethrough,
    Code,
    Link,
    ImageAlt,
}

/// <summary>行内片段的种类：普通文字 / 行内公式 / 硬换行。</summary>
public enum MdInlineKind
{
    Text,
    Math,
    LineBreak,
}

/// <summary>
/// 行内片段。公式只保留 TeX 原文，排版由 <see cref="MarkdownView"/> 用可绘制 run 进入文字流；
/// 文件引用与链接的目标挂在片段上，命中按字符位置回查，不再依赖 Run 弱表。
/// </summary>
public sealed class MdInline
{
    private MdInline(MdInlineKind kind, string text, MdInlineStyle style, string? target, bool isFileRef)
    {
        Kind = kind;
        Text = text;
        Style = style;
        Target = target;
        IsFileRef = isFileRef;
    }

    public MdInlineKind Kind { get; }

    /// <summary>文字内容；公式片段为 TeX 原文。</summary>
    public string Text { get; }

    public MdInlineStyle Style { get; }

    /// <summary>Markdown 链接目标（仅 <see cref="MdInlineStyle.Link"/>）。</summary>
    public string? Target { get; }

    /// <summary>命中后按文件引用打开（行内代码里的 path:line 与正文裸路径）。</summary>
    public bool IsFileRef { get; }

    public static MdInline TextRun(string text, MdInlineStyle style = MdInlineStyle.Normal, bool fileRef = false) =>
        new(MdInlineKind.Text, text, style, null, fileRef);

    public static MdInline Link(string text, string target) =>
        new(MdInlineKind.Text, text, MdInlineStyle.Link, target, false);

    public static MdInline Math(string latex) =>
        new(MdInlineKind.Math, latex, MdInlineStyle.Normal, null, false);

    public static MdInline LineBreak { get; } = new(MdInlineKind.LineBreak, "\n", MdInlineStyle.Normal, null, false);

    /// <summary>供 PlainText / 无障碍摘要使用的展示文字（公式用 TeX 原文）。</summary>
    public string DisplayText => Text;
}

/// <summary>Markdown 块模型：解析产物不可变，块对象身份即排版缓存键。</summary>
public abstract class MdBlock
{
    protected MdBlock(int startLine) => StartLine = startLine;

    /// <summary>块在源文本中的起始行（0 基），流式尾部复用时据此回退。</summary>
    public int StartLine { get; }
}

public sealed class MdParagraph(IReadOnlyList<MdInline> inlines, int startLine) : MdBlock(startLine)
{
    public IReadOnlyList<MdInline> Inlines { get; } = inlines;
}

public sealed class MdHeading(int level, IReadOnlyList<MdInline> inlines, int startLine) : MdBlock(startLine)
{
    public int Level { get; } = level;

    public IReadOnlyList<MdInline> Inlines { get; } = inlines;
}

public sealed class MdListItem(
    string marker, int indent, bool isTask, bool taskDone, IReadOnlyList<MdInline> inlines, int startLine)
    : MdBlock(startLine)
{
    public string Marker { get; } = marker;

    /// <summary>源行前导空格数（嵌套缩进）。</summary>
    public int Indent { get; } = indent;

    public bool IsTask { get; } = isTask;

    public bool TaskDone { get; } = taskDone;

    public IReadOnlyList<MdInline> Inlines { get; } = inlines;
}

public sealed class MdQuote(IReadOnlyList<MdInline> inlines, int startLine) : MdBlock(startLine)
{
    public IReadOnlyList<MdInline> Inlines { get; } = inlines;
}

public sealed class MdCodeFence(string language, string code, int startLine) : MdBlock(startLine)
{
    /// <summary>围栏语言原文（空语言为空串）。</summary>
    public string Language { get; } = language;

    public string Code { get; } = code;
}

public sealed class MdTableRow(bool isHeader, IReadOnlyList<IReadOnlyList<MdInline>> cells)
{
    public bool IsHeader { get; } = isHeader;

    public IReadOnlyList<IReadOnlyList<MdInline>> Cells { get; } = cells;
}

public sealed class MdTable(IReadOnlyList<MdTableRow> rows, int columns, int startLine) : MdBlock(startLine)
{
    public IReadOnlyList<MdTableRow> Rows { get; } = rows;

    public int Columns { get; } = columns;
}

public sealed class MdImage(string alt, string source, int startLine) : MdBlock(startLine)
{
    public string Alt { get; } = alt;

    public string Source { get; } = source;
}

public sealed class MdRule(int startLine) : MdBlock(startLine);

public sealed class MdMathBlock(string latex, int startLine) : MdBlock(startLine)
{
    public string Latex { get; } = latex;
}

public sealed class MdMermaidBlock(string source, int startLine) : MdBlock(startLine)
{
    public string Source { get; } = source;
}

public sealed class MdJsonBlock(string raw, string json, bool truncated, int startLine) : MdBlock(startLine)
{
    /// <summary>原始围栏 / 段落文本（复制用）。</summary>
    public string Raw { get; } = raw;

    /// <summary>能解析的前缀（可能等于 <see cref="Raw"/>）。</summary>
    public string Json { get; } = json;

    public bool Truncated { get; } = truncated;
}

/// <summary>一次解析得到的块序列。</summary>
public sealed class MarkdownDocument(IReadOnlyList<MdBlock> blocks)
{
    public IReadOnlyList<MdBlock> Blocks { get; } = blocks;
}

/// <summary>
/// Markdown 语法解析（从旧 <c>MarkdownBlock</c> 原样抽出）：段落 / 标题 / 列表 / 引用 / 围栏 / 表格 /
/// 图片 / 分隔线 / 公式 / Mermaid / JSON 卡。语法规则逐条照搬，不扩子集。
/// <para>
/// 同一个实例支持流式增量：<see cref="Rewind"/> 丢掉尾部块后从尾部行重解析；
/// <see cref="Finish"/> 记录末尾未封口段落，供下一拍尾部复用。
/// </para>
/// </summary>
public sealed class MarkdownParser
{
    private readonly List<MdBlock> _blocks = [];
    private string? _fence;
    private readonly List<string> _fenceBody = [];
    private readonly List<string> _paragraph = [];
    private readonly List<string> _table = [];
    private List<string>? _math;
    private int _paragraphStartLine = -1;
    private int _tableStartLine = -1;
    private int _fenceStartLine = -1;
    private int _mathStartLine = -1;
    private int _segmentStartLine;

    public IReadOnlyList<MdBlock> Blocks => _blocks;

    /// <summary>末尾未封口段落（流式尾部）的起始行；没有则为 -1。</summary>
    public int TailParagraphStartLine { get; private set; } = -1;

    /// <summary>末尾未封口表格（流式尾部）的起始行；没有则为 -1。</summary>
    public int TailTableStartLine { get; private set; } = -1;

    public void Reset()
    {
        _blocks.Clear();
        ClearBuffers();
        _paragraphStartLine = -1;
        _tableStartLine = -1;
        _fenceStartLine = -1;
        _mathStartLine = -1;
        _segmentStartLine = 0;
        TailParagraphStartLine = -1;
        TailTableStartLine = -1;
    }

    /// <summary>丢掉起始行不小于 <paramref name="startLine"/> 的尾部块，并从干净状态重解析。</summary>
    public void Rewind(int startLine)
    {
        while (_blocks.Count > 0 && _blocks[^1].StartLine >= startLine) _blocks.RemoveAt(_blocks.Count - 1);
        ClearBuffers();
        _paragraphStartLine = -1;
        _tableStartLine = -1;
        _fenceStartLine = -1;
        _mathStartLine = -1;
        _segmentStartLine = startLine;
        TailParagraphStartLine = -1;
        TailTableStartLine = -1;
    }

    private void ClearBuffers()
    {
        _fence = null;
        _fenceBody.Clear();
        _paragraph.Clear();
        _table.Clear();
        _math = null;
    }

    /// <summary>解析 <c>[start, end)</c> 行；行号相对整篇文本（0 基）。</summary>
    public void ParseLines(IReadOnlyList<string> lines, int start, int end)
    {
        _segmentStartLine = start;
        for (var lineIndex = start; lineIndex < end; lineIndex++)
        {
            var raw = lines[lineIndex];
            var line = raw.TrimEnd();

            if (_fence is not null)
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    AddFence(_fence, _fenceBody, _fenceStartLine);
                    _fence = null;
                    _fenceBody.Clear();
                    _fenceStartLine = -1;
                }
                else
                {
                    _fenceBody.Add(raw);
                }
                continue;
            }

            if (_math is not null)
            {
                var trimmedMath = line.Trim();
                if (trimmedMath.EndsWith("$$", StringComparison.Ordinal))
                {
                    var tail = MarkdownSyntax.ClosingLineTail(line);
                    if (tail.Trim().Length > 0) _math.Add(tail);
                    Add(new MdMathBlock(string.Join("\n", _math), _mathStartLine));
                    _math = null;
                    _mathStartLine = -1;
                }
                else
                {
                    _math.Add(raw);
                }
                continue;
            }

            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                FlushTable();
                _fence = trimmed[3..].Trim();
                _fenceStartLine = lineIndex;
                continue;
            }

            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                FlushParagraph();
                FlushTable();
                var rest = trimmed[2..];
                if (rest.Length >= 2 && rest.EndsWith("$$", StringComparison.Ordinal))
                {
                    Add(new MdMathBlock(rest[..^2].Trim(), lineIndex));
                }
                else if (MarkdownSyntax.FindMathFenceClose(lines, lineIndex + 1, end) >= 0 || end < lines.Count)
                {
                    // 有封口行（或这一片只是分块边界，封口行落在下一片）：进入公式态，由下一轮收尾。
                    _math = [];
                    _mathStartLine = lineIndex;
                    if (rest.Trim().Length > 0) _math.Add(rest);
                }
                else
                {
                    // 未闭合的 `$$`：整段不渲染成公式，按普通正文逐行处理。
                    if (_paragraph.Count == 0) _paragraphStartLine = lineIndex;
                    _paragraph.Add(line);
                }
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                FlushTable();
                continue;
            }

            if (trimmed.StartsWith('|') && trimmed.EndsWith('|') && trimmed.Length > 2)
            {
                FlushParagraph();
                if (_table.Count == 0) _tableStartLine = lineIndex;
                _table.Add(line);
                continue;
            }

            FlushTable();
            var indent = line.Length - trimmed.Length;

            if (trimmed[0] == '#')
            {
                FlushParagraph();
                var level = trimmed.TakeWhile(c => c == '#').Count();
                var body = trimmed[level..].Trim();
                if (body.Length == 0) body = trimmed;
                var inlines = ParseInlines(body);
                Add(new MdHeading(level > 6 ? 6 : level, inlines, lineIndex));
                continue;
            }

            if (IsBullet(trimmed, out var bulletBody))
            {
                FlushParagraph();
                AddListItem("•", bulletBody, indent, lineIndex);
                continue;
            }

            if (IsOrdered(trimmed, out var marker, out var orderedBody))
            {
                FlushParagraph();
                AddListItem(marker, orderedBody, indent, lineIndex);
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal) || trimmed == ">")
            {
                FlushParagraph();
                var quote = trimmed.Length > 2 ? trimmed[2..] : "";
                Add(new MdQuote(ParseInlines(quote), lineIndex));
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                FlushParagraph();
                Add(new MdRule(lineIndex));
                continue;
            }

            if (_paragraph.Count == 0) _paragraphStartLine = lineIndex;
            _paragraph.Add(line);
        }
    }

    /// <summary>收尾：把最后一段围栏 / 公式 / 段落 / 表格落到块序列（分片时只在最后一片后调用）。</summary>
    public void Finish(IReadOnlyList<string> lines)
    {
        if (_fence is not null)
        {
            AddFence(_fence, _fenceBody, _fenceStartLine);
            _fence = null;
            _fenceBody.Clear();
            _fenceStartLine = -1;
        }
        // 走到收尾仍未封口的 `$$`：正文原样落成段落，不再当成公式（否则后续正文整段错排）。
        if (_math is not null)
        {
            if (_paragraph.Count == 0) _paragraphStartLine = Math.Max(0, _mathStartLine);
            _paragraph.Add("$$");
            foreach (var line in _math) _paragraph.Add(line);
            _math = null;
            _mathStartLine = -1;
        }
        var tail = _paragraph.Count > 0;
        var tailTable = _table.Count > 0 && _tableStartLine >= 0;
        var tailParagraphStart = _paragraphStartLine;
        var tailTableStart = _tableStartLine;
        FlushParagraph();
        FlushTable();
        TailParagraphStartLine = tail ? tailParagraphStart : -1;
        TailTableStartLine = tailTable ? tailTableStart : -1;
        _ = lines;
    }

    private void Add(MdBlock block) => _blocks.Add(block);

    private void AddFence(string language, List<string> body, int startLine)
    {
        var lang = language.Trim().ToLowerInvariant();
        var fenced = string.Join("\n", body);
        if (lang is "mermaid")
        {
            Add(new MdMermaidBlock(fenced, startLine));
            return;
        }
        if (lang is "math" or "latex" or "tex")
        {
            Add(new MdMathBlock(fenced, startLine));
            return;
        }
        // ```json 或语言留空的围栏，只要整段能解析就按 JSON 卡渲染（对齐 ChatACP 的围栏段）。
        if (lang is "json" or "" && JsonText.TryParse(fenced, out var json, out var truncated))
        {
            Add(new MdJsonBlock(fenced, json, truncated, startLine));
            return;
        }
        Add(new MdCodeFence(language, fenced, startLine));
    }

    private void AddListItem(string marker, string body, int indent, int lineIndex)
    {
        var glyph = marker;
        var text = body;
        var isTask = false;
        var done = false;
        // 任务列表：`- [ ]` / `- [x]`（marker 之后先出现方括号）。GitHub 语义，勾选态只读展示。
        if (body.Length >= 3 && body[0] == '[' && body[2] == ']')
        {
            isTask = true;
            done = body.Length > 1 && (body[1] == 'x' || body[1] == 'X');
            glyph = done ? "☑" : "☐";
            text = body[3..].TrimStart();
        }
        Add(new MdListItem(glyph, indent, isTask, done, ParseInlines(text), lineIndex));
    }

    private void FlushParagraph()
    {
        if (_paragraph.Count == 0) return;
        // 整段只有一张图片时按块级图片渲染（`![alt](path)`）。
        if (_paragraph.Count == 1 && TryParseImage(_paragraph[0].Trim(), out var alt, out var src))
        {
            Add(new MdImage(alt, src, _paragraphStartLine));
            _paragraph.Clear();
            return;
        }
        var joined = string.Join("\n", _paragraph);
        // 裸 JSON 段落（整段就是一份对象 / 数组）按卡渲染；其余段落保持原排版。
        if (JsonText.TryParse(joined, out var json, out var truncated))
        {
            Add(new MdJsonBlock(joined, json, truncated, _paragraphStartLine));
            _paragraph.Clear();
            return;
        }
        Add(new MdParagraph(ParseInlines(joined), _paragraphStartLine));
        _paragraph.Clear();
    }

    private void FlushTable()
    {
        if (_table.Count == 0) return;
        var rows = _table.Select(SplitCells).Where(c => c.Count > 0).ToList();
        _table.Clear();
        if (rows.Count == 0) return;

        var hasSeparator = rows.Count > 1 && rows[1].All(IsSeparatorCell);
        var columns = rows.Max(c => c.Count);
        if (columns == 0) return;

        var parsedRows = new List<MdTableRow>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            if (hasSeparator && i == 1) continue;
            var cells = new List<IReadOnlyList<MdInline>>(columns);
            for (var c = 0; c < columns; c++)
            {
                var value = c < rows[i].Count ? rows[i][c] : "";
                cells.Add(ParseInlines(value));
            }
            parsedRows.Add(new MdTableRow(i == 0, cells));
        }
        Add(new MdTable(parsedRows, columns, _tableStartLine));
    }

    /// <summary>行内语法：`code`、**粗体**、*斜体* / _斜体_、~~删除线~~、[文本](链接)、![alt](src)（行内降级为 alt）、$…$。</summary>
    public static IReadOnlyList<MdInline> ParseInlines(string text) => AppendInlines(text);

    private static List<MdInline> AppendInlines(string text)
    {
        var target = new List<MdInline>();
        var buffer = new System.Text.StringBuilder();

        void Flush()
        {
            if (buffer.Length == 0) return;
            AddTextWithFileRefs(target, buffer.ToString());
            buffer.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            // 行内公式：TeX 原文交给排版层的可绘制 run（Unicode 上下标靠字体字形，缺字会渲染成点）。
            if (text[i] == '$')
            {
                var mathEnd = MarkdownSyntax.FindInlineMathEnd(text, i);
                if (mathEnd > i)
                {
                    Flush();
                    target.Add(MdInline.Math(text[(i + 1)..mathEnd]));
                    i = mathEnd;
                    continue;
                }
            }

            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    var code = text[(i + 1)..end];
                    target.Add(MdInline.TextRun(code, MdInlineStyle.Code, FileRefParser.LooksLikeFileRef(code)));
                    i = end;
                    continue;
                }
            }

            if (text[i] == '!' && i + 1 < text.Length && text[i + 1] == '[' &&
                TryParseImage(text[i..], out var alt, out _))
            {
                // 行内图片没有块级布局：显示 alt（对齐 GitHub 的降级行为）。
                var close = text.IndexOf(']', i + 2);
                var paren = text.IndexOf(')', close + 2);
                if (close > i && paren > close)
                {
                    Flush();
                    target.Add(MdInline.TextRun(alt, MdInlineStyle.ImageAlt));
                    i = paren;
                    continue;
                }
            }

            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    Flush();
                    target.Add(MdInline.TextRun(text[(i + 2)..end], MdInlineStyle.Bold));
                    i = end + 1;
                    continue;
                }
            }

            if (text[i] == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    Flush();
                    target.Add(MdInline.TextRun(text[(i + 2)..end], MdInlineStyle.Strikethrough));
                    i = end + 1;
                    continue;
                }
            }

            if ((text[i] == '*' || text[i] == '_') && i + 1 < text.Length && text[i + 1] != ' ')
            {
                var end = text.IndexOf(text[i], i + 1);
                if (end > i + 1)
                {
                    Flush();
                    target.Add(MdInline.TextRun(text[(i + 1)..end], MdInlineStyle.Italic));
                    i = end;
                    continue;
                }
            }

            if (text[i] == '[')
            {
                var close = text.IndexOf(']', i + 1);
                if (close > i && close + 1 < text.Length && text[close + 1] == '(')
                {
                    var paren = text.IndexOf(')', close + 2);
                    if (paren > close)
                    {
                        Flush();
                        var linkTarget = text[(close + 2)..paren].Trim();
                        target.Add(linkTarget.Length > 0
                            ? MdInline.Link(text[(i + 1)..close], linkTarget)
                            : MdInline.TextRun(text[(i + 1)..close], MdInlineStyle.Link));
                        i = paren;
                        continue;
                    }
                }
            }

            buffer.Append(text[i]);
        }

        Flush();
        return target;
    }

    /// <summary>纯文本段按 <see cref="FileRefParser.Scan"/> 切开：命中段记为文件引用。</summary>
    private static void AddTextWithFileRefs(List<MdInline> target, string text)
    {
        var spans = FileRefParser.Scan(text);
        if (spans.Count == 0)
        {
            target.Add(MdInline.TextRun(text));
            return;
        }

        var cursor = 0;
        foreach (var span in spans)
        {
            if (span.Start > cursor) target.Add(MdInline.TextRun(text[cursor..span.Start]));
            var value = text.Substring(span.Start, span.Length);
            target.Add(MdInline.TextRun(value, MdInlineStyle.Normal, fileRef: true));
            cursor = span.Start + span.Length;
        }
        if (cursor < text.Length) target.Add(MdInline.TextRun(text[cursor..]));
    }

    private static List<string> SplitCells(string line)
    {
        var body = line.Trim();
        if (body.StartsWith('|')) body = body[1..];
        if (body.EndsWith('|') && !body.EndsWith("\\|", StringComparison.Ordinal)) body = body[..^1];

        var cells = new List<string>();
        var buffer = new System.Text.StringBuilder();
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '\\' && i + 1 < body.Length && body[i + 1] == '|')
            {
                buffer.Append('|');
                i++;
                continue;
            }
            if (body[i] == '|')
            {
                cells.Add(buffer.ToString().Trim());
                buffer.Clear();
                continue;
            }
            buffer.Append(body[i]);
        }
        cells.Add(buffer.ToString().Trim());
        return cells;
    }

    private static bool IsSeparatorCell(string cell)
    {
        var t = cell.Trim();
        if (t.Length < 3) return false;
        t = t.TrimStart(':').TrimEnd(':');
        return t.Length >= 3 && t.All(c => c == '-');
    }

    private static bool TryParseImage(string line, out string alt, out string source)
    {
        alt = "";
        source = "";
        if (!line.StartsWith("![", StringComparison.Ordinal)) return false;
        var close = line.IndexOf(']', 2);
        if (close < 0 || close + 1 >= line.Length || line[close + 1] != '(') return false;
        var paren = line.LastIndexOf(')');
        if (paren <= close + 2) return false;
        alt = line[2..close];
        source = line[(close + 2)..paren].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return source.Length > 0;
    }

    private static bool IsBullet(string trimmed, out string body)
    {
        if (trimmed.Length > 2 && (trimmed[0] == '-' || trimmed[0] == '*' || trimmed[0] == '+') && trimmed[1] == ' ')
        {
            body = trimmed[2..];
            return true;
        }
        body = "";
        return false;
    }

    private static bool IsOrdered(string trimmed, out string marker, out string body)
    {
        marker = "";
        body = "";
        var i = 0;
        while (i < trimmed.Length && char.IsDigit(trimmed[i])) i++;
        if (i == 0 || i + 1 >= trimmed.Length || trimmed[i] != '.' || trimmed[i + 1] != ' ') return false;
        marker = trimmed[..(i + 1)];
        body = trimmed[(i + 2)..];
        return true;
    }
}
