using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>MarkdownSyntax：行内 `\(…\)` 公式的收尾定位与块级 `$$` 封口判定。</summary>
public sealed class MarkdownSyntaxTests
{
    [Theory]
    [InlineData(@"\(a+b\)", 5)]
    [InlineData(@"\(a\)\+\(b\)", 3)]
    [InlineData(@"\(a\)", 3)]
    [InlineData(@"\(a\\)\)", 6)]
    [InlineData(@"\(a+b", -1)]
    [InlineData(@"ab", -1)]
    public void InlineParenMath_FindsUnescapedClosingParen(string text, int expected)
    {
        Assert.Equal(expected, MarkdownSyntax.FindInlineParenMathEnd(text, 2, text.Length));
    }

    [Fact]
    public void MathFence_FindsClosingLineOrReportsUnclosed()
    {
        string[] closed = ["$$", "a + b", "$$"];
        Assert.Equal(2, MarkdownSyntax.FindMathFenceClose(closed, 1, closed.Length));

        string[] tail = ["$$", "a + b", "c $$"];
        Assert.Equal(2, MarkdownSyntax.FindMathFenceClose(tail, 1, tail.Length));

        string[] unclosed = ["$$", "a + b", "正文", "更多正文"];
        Assert.Equal(-1, MarkdownSyntax.FindMathFenceClose(unclosed, 1, unclosed.Length));
    }

    [Fact]
    public void MathFence_RespectsChunkBound()
    {
        string[] lines = ["$$", "a", "$$"];
        // 分块边界把封口行留在下一片：本片查不到，调用方据此延后判定。
        Assert.Equal(-1, MarkdownSyntax.FindMathFenceClose(lines, 1, 2));
        Assert.Equal(2, MarkdownSyntax.FindMathFenceClose(lines, 1, lines.Length));
    }

    [Fact]
    public void ClosingLineTail_StripsTrailingFence()
    {
        Assert.Equal("c", MarkdownSyntax.ClosingLineTail("c $$"));
        Assert.Equal("", MarkdownSyntax.ClosingLineTail("$$"));
        Assert.Equal("no fence", MarkdownSyntax.ClosingLineTail("no fence"));
    }
}
