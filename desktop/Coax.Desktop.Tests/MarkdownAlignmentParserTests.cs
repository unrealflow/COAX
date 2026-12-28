using System.Linq;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 行内 / 块级解析与 ChatACP 参考端口径对齐：`_` 保持字面、`*` 强调可嵌套、
/// 反斜杠转义与硬换行、GFM 表格对齐、ATX 标题必须带空格、连续引用合并。
/// </summary>
public sealed class MarkdownAlignmentParserTests
{
    private static MdBlock[] Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var parser = new MarkdownParser();
        parser.ParseLines(lines, 0, lines.Length);
        parser.Finish(lines);
        return parser.Blocks.ToArray();
    }

    private static MdInline[] Inlines(string text) =>
        MarkdownParser.ParseInlines(text).ToArray();

    [Fact]
    public void UnderscoreIdentifiersStayLiteral()
    {
        var runs = Inlines("create_session / list_recent_sessions / TODO_UNKNOWN_ID / _turns / __dunder__");
        Assert.All(runs, run => Assert.Equal(MdInlineStyle.Normal, run.Style));
        Assert.Equal("create_session / list_recent_sessions / TODO_UNKNOWN_ID / _turns / __dunder__",
            string.Concat(runs.Select(run => run.Text)));
    }

    [Fact]
    public void StarEmphasis_NestsWithoutLeakingAsterisks()
    {
        var triple = Inlines("***粗斜体***");
        Assert.Single(triple);
        Assert.Equal(MdInlineStyle.BoldItalic, triple[0].Style);
        Assert.Equal("粗斜体", triple[0].Text);

        var nested = Inlines("**粗 *斜* 粗**");
        Assert.Equal(new[] { "粗 ", "斜", " 粗" }, nested.Select(run => run.Text).ToArray());
        Assert.Equal(new[] { MdInlineStyle.Bold, MdInlineStyle.BoldItalic, MdInlineStyle.Bold },
            nested.Select(run => run.Style).ToArray());
    }

    [Fact]
    public void BackslashEscapesAreLiteral()
    {
        var runs = Inlines(@"\*不是斜体\* 与 \_下划线\_ 与 \\");
        Assert.All(runs, run => Assert.Equal(MdInlineStyle.Normal, run.Style));
        Assert.Equal(@"*不是斜体* 与 _下划线_ 与 \", string.Concat(runs.Select(run => run.Text)));
    }

    [Fact]
    public void BackslashAtLineEndIsHardBreak()
    {
        var runs = Inlines("第一行\\\n第二行");
        Assert.Contains(runs, run => run.Kind == MdInlineKind.LineBreak);
        Assert.Equal("第一行\n第二行", string.Concat(runs.Select(run => run.Text)));
    }

    [Fact]
    public void HeadingsRequireSpaceAndStripClosingHashes()
    {
        var spaced = Parse("## 标题 ##\n");
        var heading = Assert.IsType<MdHeading>(Assert.Single(spaced));
        Assert.Equal(2, heading.Level);
        Assert.Equal("标题", string.Concat(heading.Inlines.Select(run => run.Text)));

        var glued = Parse("##标题\n");
        Assert.IsType<MdParagraph>(Assert.Single(glued));
    }

    [Fact]
    public void TablesParseAlignmentsAndDropSeparatorRow()
    {
        var blocks = Parse("| A | B | C |\n|:---|:---:|---:|\n| 1 | 2 | 3 |\n");
        var table = Assert.IsType<MdTable>(Assert.Single(blocks));
        Assert.Equal(3, table.Columns);
        Assert.Equal(
            new[] { MdTableAlign.Left, MdTableAlign.Center, MdTableAlign.Right },
            table.Alignments.ToArray());
        Assert.Equal(2, table.Rows.Count);
        Assert.True(table.Rows[0].IsHeader);
        Assert.Equal("1", string.Concat(table.Rows[1].Cells[0].Select(run => run.Text)));
    }

    [Fact]
    public void TablesAcceptSingleDashSeparator()
    {
        var blocks = Parse("| A | B |\n|-|-|\n| 1 | 2 |\n");
        var table = Assert.IsType<MdTable>(Assert.Single(blocks));
        Assert.Equal(2, table.Rows.Count);
    }

    [Fact]
    public void ConsecutiveQuoteLinesMergeIntoOneBlock()
    {
        var blocks = Parse("> 第一行\n> 第二行\n\n正文\n");
        var quote = Assert.IsType<MdQuote>(blocks[0]);
        Assert.Contains(quote.Inlines, run => run.Kind == MdInlineKind.LineBreak);
        Assert.Equal("第一行\n第二行", string.Concat(quote.Inlines.Select(run => run.Text)));
    }

    [Fact]
    public void InlineCodeKeepsUnderscoresAndDoesNotCrossLines()
    {
        var runs = Inlines("`snake_case **not bold**`");
        var code = Assert.Single(runs);
        Assert.Equal(MdInlineStyle.Code, code.Style);
        Assert.Equal("snake_case **not bold**", code.Text);

        var crossLine = Inlines("`a\nb`");
        Assert.DoesNotContain(crossLine, run => run.Style == MdInlineStyle.Code);
    }

    [Fact]
    public void DollarSignsStayLiteral()
    {
        // 单 `$` 不是公式定界符（对齐 ChatACP splitMath）：曾经的 `$env:…$` 配对会把整段当数学，
        // `_` 变下标、空格丢失；`POST "$env:COAX_URL"` 是最短的复现。
        const string passage =
            "URL 读环境变量 $env:COAX_URL，token 读 $env:COAX_TOKEN，POST \"$env:COAX_TODO_BRIDGE_URL/call\"," +
            " Header \"Authorization: Bearer $env:COAX_TODO_BRIDGE_TOKEN\"，body（照抄下面这份，替换内容）：";

        var runs = Inlines(passage);
        var run = Assert.Single(runs);
        Assert.Equal(MdInlineKind.Text, run.Kind);
        Assert.Equal(MdInlineStyle.Normal, run.Style);
        Assert.Equal(passage, run.Text);

        Assert.DoesNotContain(Inlines("$x$"), r => r.Kind == MdInlineKind.Math);
        Assert.DoesNotContain(Inlines("总计 $5 and $6"), r => r.Kind == MdInlineKind.Math);
    }

    [Fact]
    public void ParenDelimitedMathStaysInlineMath()
    {
        var runs = Inlines(@"公式 \(a+b\) 结束");
        Assert.Equal(["公式 ", "a+b", " 结束"], runs.Select(run => run.Text).ToArray());
        Assert.Equal(MdInlineKind.Math, runs[1].Kind);
    }
}
