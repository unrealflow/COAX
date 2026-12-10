using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class GraphemeTruncationTests
{
    [Theory]
    [InlineData("hello", 5)]
    [InlineData("中文", 4)]
    [InlineData("e\u0301", 1)]
    [InlineData("👨‍👩‍👧‍👦", 2)]
    public void DisplayWidthCountsColumns(string text, int expected) =>
        Assert.Equal(expected, GraphemeTruncation.DisplayWidth(text));

    [Fact]
    public void ReturnsTextWhenItFits()
    {
        Assert.Equal("中文", GraphemeTruncation.Truncate("中文", 4));
        Assert.Equal("hello", GraphemeTruncation.Truncate("hello", 5));
    }

    [Fact]
    public void CjkUsesTwoColumns()
    {
        Assert.Equal("中文…", GraphemeTruncation.Truncate("中文测试", 5));
    }

    [Fact]
    public void DoesNotSplitGraphemeCluster()
    {
        const string family = "👨‍👩‍👧‍👦";
        var truncated = GraphemeTruncation.Truncate(family + family, 3);
        Assert.Equal(family + "…", truncated);
        Assert.Equal(3, GraphemeTruncation.DisplayWidth(truncated));
    }

    [Fact]
    public void KeepsCombiningMarkWithBase()
    {
        const string text = "e\u0301e\u0301e\u0301";
        var truncated = GraphemeTruncation.Truncate(text, 2);
        Assert.Equal("e\u0301…", truncated);
    }

    [Fact]
    public void EllipsisLargerThanBudgetYieldsEllipsisOnly()
    {
        Assert.Equal("…", GraphemeTruncation.Truncate("中文", 1, "…"));
    }

    [Fact]
    public void EmptyAndNullInput()
    {
        Assert.Equal(string.Empty, GraphemeTruncation.Truncate(null, 10));
        Assert.Equal(string.Empty, GraphemeTruncation.Truncate("", 10));
        Assert.Equal(0, GraphemeTruncation.DisplayWidth(null));
    }

    [Fact]
    public void TakeReturnsWholeGraphemeClusters()
    {
        // 👨‍👩‍👧‍👦 是 ZWJ 连接的单个字素簇，按 UTF-16 下标切会劈开代理对。
        const string family = "👨‍👩‍👧‍👦";
        Assert.Equal(family, GraphemeTruncation.Take(family + "abc", 1));
        Assert.Equal("ab", GraphemeTruncation.Take("abc", 2));
        Assert.Equal("中", GraphemeTruncation.Take("中文", 1));
        Assert.Equal("abc", GraphemeTruncation.Take("abc", 10));
    }

    [Fact]
    public void TakeHandlesEmptyAndNonPositiveCount()
    {
        Assert.Equal(string.Empty, GraphemeTruncation.Take(null, 3));
        Assert.Equal(string.Empty, GraphemeTruncation.Take("abc", 0));
        Assert.Equal(string.Empty, GraphemeTruncation.Take("abc", -1));
    }

    [Fact]
    public void SkinToneModifierStaysWithBaseAndCostsNoExtraColumn()
    {
        Assert.Equal(2, GraphemeTruncation.DisplayWidth("👍🏽"));
        Assert.Equal("👍🏽", GraphemeTruncation.Take("👍🏽x", 1));
    }

    [Fact]
    public void LineBreaksFoldIntoSpacesBeforeWidthBudget()
    {
        // 换行折成空格后参与宽度预算：预算 4 = 3 列正文 + 省略号。
        Assert.Equal("a b…", GraphemeTruncation.Truncate("a\nbcd", 4));
    }
}
