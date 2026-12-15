using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>MarkdownSyntax：行内公式的 GitHub 收尾规则与块级 `$$` 封口判定。</summary>
public sealed class MarkdownSyntaxTests
{
    [Theory]
    [InlineData("价格 $5 and $6 不是公式", -1)]
    [InlineData("$ x$ 开符号后有空白", -1)]
    [InlineData("$x $ 收符号前有空白", -1)]
    [InlineData("$x$2 收符号后是数字", -1)]
    [InlineData("$x$", 2)]
    [InlineData("公式 $a+b$ 结束", 7)]
    [InlineData("$", -1)]
    [InlineData("$$", -1)]
    public void InlineMath_FollowsGitHubRules(string text, int expected)
    {
        var start = text.IndexOf('$');
        if (start < 0)
        {
            Assert.Equal(-1, expected);
            return;
        }
        Assert.Equal(expected, MarkdownSyntax.FindInlineMathEnd(text, start));
    }

    [Fact]
    public void PriceRanges_AreRejectedWhenClosingDollarPrecedesDigit()
    {
        // 价格 / 金额：收符号后紧跟数字时一律当正文（"$5 and $6"、"$5–$10"）。
        foreach (var text in new[] { "总计 $5 and $6", "预算 $5–$10 之间", "$5 and $6" })
        {
            var at = text.IndexOf('$');
            Assert.Equal(-1, MarkdownSyntax.FindInlineMathEnd(text, at));
        }
    }

    [Fact]
    public void UnclosedInlineDollarIsRejected()
    {
        const string text = "只有一个 $ 符号";
        Assert.Equal(-1, MarkdownSyntax.FindInlineMathEnd(text, text.IndexOf('$')));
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
