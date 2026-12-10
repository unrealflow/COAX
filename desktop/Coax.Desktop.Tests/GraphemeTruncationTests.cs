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
}
