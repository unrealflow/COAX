using Coax.Acp;
using Coax.Desktop.Controls;

namespace Coax.Desktop.Services;

/// <summary>行内片段的样式类别（与 mdText / mdLink / mdFileRef 等主题类一一对应）。</summary>
public enum MdInlineStyle
{
    Normal,
    Bold,
    Italic,
    /// <summary>`***x***`：粗体 + 斜体。</summary>
    BoldItalic,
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

/// <summary>表格列对齐（GFM 分隔行的 `:` 标记）。</summary>
public enum MdTableAlign
{
    None,
    Left,
    Center,
    Right,
}

public sealed class MdTable(
    IReadOnlyList<MdTableRow> rows, int columns, IReadOnlyList<MdTableAlign> alignments, int startLine)
    : MdBlock(startLine)
{
    public IReadOnlyList<MdTableRow> Rows { get; } = rows;

    public int Columns { get; } = columns;

    /// <summary>每列对齐；长度可能小于 <see cref="Columns"/>，缺省为左对齐。</summary>
    public IReadOnlyList<MdTableAlign> Alignments { get; } = alignments;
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
    private readonly List<string> _quoteLines = [];
    private List<string>? _math;
    private int _paragraphStartLine = -1;
    private int _tableStartLine = -1;
    private int _quoteStartLine = -1;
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
        _quoteLines.Clear();
        _quoteStartLine = -1;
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
                FlushQuote();
                FlushParagraph();
                FlushTable();
                _fence = trimmed[3..].Trim();
                _fenceStartLine = lineIndex;
                continue;
            }

            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                FlushQuote();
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
                FlushQuote();
                FlushParagraph();
                FlushTable();
                continue;
            }

            if (trimmed.StartsWith('|') && trimmed.EndsWith('|') && trimmed.Length > 2)
            {
                FlushQuote();
                FlushParagraph();
                if (_table.Count == 0) _tableStartLine = lineIndex;
                _table.Add(line);
                continue;
            }

            FlushTable();
            var indent = line.Length - trimmed.Length;

            if (trimmed.StartsWith("> ", StringComparison.Ordinal) || trimmed == ">")
            {
                FlushParagraph();
                FlushTable();
                if (_quoteLines.Count == 0) _quoteStartLine = lineIndex;
                _quoteLines.Add(trimmed.Length > 2 ? trimmed[2..] : "");
                continue;
            }

            FlushQuote();

            if (trimmed[0] == '#')
            {
                var level = trimmed.TakeWhile(c => c == '#').Count();
                // 参考端口径：`#` 后必须有空格；`##标题` 按普通段落。
                if (level <= 6 && level < trimmed.Length && (trimmed[level] == ' ' || trimmed[level] == '\t'))
                {
                    var body = trimmed[level..].Trim();
                    // 去掉结尾的闭合井号：`## 标题 ##`。
                    var hash = body.Length;
                    while (hash > 0 && body[hash - 1] == '#') hash--;
                    if (hash < body.Length && hash > 0 && (body[hash - 1] == ' ' || body[hash - 1] == '\t'))
                        body = body[..hash].TrimEnd();
                    if (body.Length > 0)
                    {
                        FlushParagraph();
                        Add(new MdHeading(level, ParseInlines(body), lineIndex));
                        continue;
                    }
                }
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
        FlushQuote();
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

    /// <summary>连续 `>` 行并成一个引用块，行间用硬换行，左竖条连续。</summary>
    private void FlushQuote()
    {
        if (_quoteLines.Count == 0) return;
        var inlines = new List<MdInline>();
        for (var i = 0; i < _quoteLines.Count; i++)
        {
            if (i > 0) inlines.Add(MdInline.LineBreak);
            inlines.AddRange(ParseInlines(_quoteLines[i]));
        }
        Add(new MdQuote(inlines, _quoteStartLine));
        _quoteLines.Clear();
        _quoteStartLine = -1;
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

        var alignments = hasSeparator
            ? rows[1].Select(ParseAlign).Concat(Enumerable.Repeat(MdTableAlign.None, Math.Max(0, columns - rows[1].Count))).ToArray()
            : [];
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
        Add(new MdTable(parsedRows, columns, alignments, _tableStartLine));
    }

    /// <summary>
    /// 行内语法，口径对齐 ChatACP 参考端：`code`、**粗体**、*斜体*（`_` 不参与强调）、~~删除线~~、
    /// [文本](链接)、![alt](src)（行内降级为 alt）、\(…\)、反斜杠转义与硬换行。
    /// 单词内的 `_` 一律按字面输出，标识符（create_session / TODO_UNKNOWN_ID）不会被强调吞掉。
    /// </summary>
    public static IReadOnlyList<MdInline> ParseInlines(string text) => AppendInlines(text);

    private static List<MdInline> AppendInlines(string text)
    {
        var target = new List<MdInline>();
        AppendInlineRange(text, 0, text.Length, MdInlineStyle.Normal, target);
        return target;
    }

    private static void AppendInlineRange(string text, int start, int end, MdInlineStyle baseStyle, List<MdInline> target)
    {
        var buffer = new System.Text.StringBuilder();

        void Flush()
        {
            if (buffer.Length == 0) return;
            AddTextWithFileRefs(target, buffer.ToString(), baseStyle);
            buffer.Clear();
        }

        for (var i = start; i < end; i++)
        {
            var c = text[i];

            // 行内公式：`\(…\)`（对齐 ChatACP）。单个 `$` 保持字面：`POST "$env:COAX_URL"` 与
            // `$5 and $6` 曾被单 `$` 配对吞成公式，`_` 变下标、空格丢失。
            if (c == '\\' && i + 1 < end && text[i + 1] == '(')
            {
                var mathClose = MarkdownSyntax.FindInlineParenMathEnd(text, i + 2, end);
                if (mathClose > i + 2)
                {
                    Flush();
                    target.Add(MdInline.Math(text[(i + 2)..mathClose]));
                    i = mathClose + 1;
                    continue;
                }
            }

            // 反斜杠转义：标点按字面输出；行尾反斜杠按硬换行。
            if (c == '\\' && i + 1 < end)
            {
                var next = text[i + 1];
                if (next == '\n')
                {
                    Flush();
                    target.Add(MdInline.LineBreak);
                    i++;
                    continue;
                }
                if (IsAsciiPunctuation(next))
                {
                    buffer.Append(next);
                    i++;
                    continue;
                }
                buffer.Append('\\');
                continue;
            }

            // 行内代码：不跨行；path:line 形态按文件引用处理。
            if (c == '`')
            {
                var close = text.IndexOf('`', i + 1, end - i - 1);
                if (close > i && text.AsSpan(i + 1, close - i - 1).IndexOf('\n') < 0)
                {
                    Flush();
                    var code = text[(i + 1)..close];
                    target.Add(MdInline.TextRun(code, MdInlineStyle.Code, FileRefParser.LooksLikeFileRef(code)));
                    i = close;
                    continue;
                }
            }

            // 行内图片没有块级布局：显示 alt（对齐 GitHub 的降级行为）。
            if (c == '!' && i + 1 < end && text[i + 1] == '[' &&
                TryParseImage(text[i..end], out var alt, out _))
            {
                var close = text.IndexOf(']', i + 2, end - i - 2);
                var paren = close > i ? text.IndexOf(')', close + 2, end - close - 2) : -1;
                if (close > i && paren > close)
                {
                    Flush();
                    target.Add(MdInline.TextRun(alt, MdInlineStyle.ImageAlt));
                    i = paren;
                    continue;
                }
            }

            if (c == '~' && i + 1 < end && text[i + 1] == '~')
            {
                var close = text.IndexOf("~~", i + 2, end - i - 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    Flush();
                    AppendInlineRange(text, i + 2, close, MdInlineStyle.Strikethrough, target);
                    i = close + 1;
                    continue;
                }
            }

            // 强调只用 `*`：`***` 粗斜体、`**` 粗体、`*` 斜体；`_` 保持字面（参考端口径）。
            if (c == '*')
            {
                var run = 1;
                while (i + run < end && text[i + run] == '*' && run < 3) run++;
                var contentStart = i + run;
                if (contentStart < end && text[contentStart] != ' ' && text[contentStart] != '\n')
                {
                    var close = FindEmphasisClose(text, contentStart, end, run);
                    if (close > contentStart)
                    {
                        Flush();
                        var add = run switch
                        {
                            1 => MdInlineStyle.Italic,
                            2 => MdInlineStyle.Bold,
                            _ => MdInlineStyle.BoldItalic,
                        };
                        AppendInlineRange(text, contentStart, close, CombineStyle(baseStyle, add), target);
                        i = close + run - 1;
                        continue;
                    }
                }
                buffer.Append('*');
                continue;
            }

            if (c == '[')
            {
                var close = text.IndexOf(']', i + 1, end - i - 1);
                if (close > i && close + 1 < end && text[close + 1] == '(')
                {
                    var paren = text.IndexOf(')', close + 2, end - close - 2);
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

            // 换行：硬换行（行尾两个空格）与普通换行都断行，参考端以 <br> 呈现。
            if (c == '\n')
            {
                var trimmed = buffer.Length;
                while (trimmed > 0 && buffer[trimmed - 1] == ' ') trimmed--;
                if (trimmed < buffer.Length) buffer.Length = trimmed;
                Flush();
                target.Add(MdInline.LineBreak);
                continue;
            }

            buffer.Append(c);
        }

        Flush();
    }

    /// <summary>从内容起点找强调闭合符；跳过转义与更长的一串星号。</summary>
    private static int FindEmphasisClose(string text, int contentStart, int end, int run)
    {
        for (var j = contentStart; j + run <= end; j++)
        {
            if (text[j] != '*') continue;
            if (IsEscaped(text, j)) continue;
            var matches = 1;
            while (matches < run && j + matches < end && text[j + matches] == '*') matches++;
            if (matches < run)
            {
                j += matches - 1;
                continue;
            }
            // 更长的一串星号属于外层强调，不作为本次闭合。
            if (j + run < end && text[j + run] == '*') continue;
            if (j > contentStart && (text[j - 1] == ' ' || text[j - 1] == '\n')) continue;
            return j;
        }
        return -1;
    }

    private static bool IsEscaped(string text, int index)
    {
        var slashes = 0;
        for (var k = index - 1; k >= 0 && text[k] == '\\'; k--) slashes++;
        return slashes % 2 == 1;
    }

    private static bool IsAsciiPunctuation(char c) =>
        c is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~';

    private static MdInlineStyle CombineStyle(MdInlineStyle baseStyle, MdInlineStyle add)
    {
        if (baseStyle == MdInlineStyle.Strikethrough) return MdInlineStyle.Strikethrough;
        var bold = baseStyle is MdInlineStyle.Bold or MdInlineStyle.BoldItalic ||
                   add is MdInlineStyle.Bold or MdInlineStyle.BoldItalic;
        var italic = baseStyle is MdInlineStyle.Italic or MdInlineStyle.BoldItalic ||
                     add is MdInlineStyle.Italic or MdInlineStyle.BoldItalic;
        if (bold && italic) return MdInlineStyle.BoldItalic;
        if (bold) return MdInlineStyle.Bold;
        return italic ? MdInlineStyle.Italic : baseStyle;
    }

    /// <summary>纯文本段按 <see cref="FileRefParser.Scan"/> 切开：命中段记为文件引用。</summary>
    private static void AddTextWithFileRefs(List<MdInline> target, string text, MdInlineStyle style)
    {
        var spans = FileRefParser.Scan(text);
        if (spans.Count == 0)
        {
            target.Add(MdInline.TextRun(text, style));
            return;
        }

        var cursor = 0;
        foreach (var span in spans)
        {
            if (span.Start > cursor) target.Add(MdInline.TextRun(text[cursor..span.Start], style));
            var value = text.Substring(span.Start, span.Length);
            target.Add(MdInline.TextRun(value, style, fileRef: true));
            cursor = span.Start + span.Length;
        }
        if (cursor < text.Length) target.Add(MdInline.TextRun(text[cursor..], style));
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

    /// <summary>GFM 分隔格：可选冒号 + 至少 1 个短横线；参考端同样按 1+ 容错。</summary>
    private static bool IsSeparatorCell(string cell)
    {
        var t = cell.Trim();
        if (t.Length == 0) return false;
        var core = t.TrimStart(':').TrimEnd(':');
        return core.Length >= 1 && core.All(c => c == '-');
    }

    private static MdTableAlign ParseAlign(string cell)
    {
        var t = cell.Trim();
        var left = t.StartsWith(':');
        var right = t.EndsWith(':');
        return left && right ? MdTableAlign.Center : right ? MdTableAlign.Right : left ? MdTableAlign.Left : MdTableAlign.None;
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
