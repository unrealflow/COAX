using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>工具 run 合并区间：只收组成员；透明条目不计数；不可分组工具与正文断开。</summary>
public sealed class ToolRunContractTests
{
    [Fact]
    public void SingleMemberFoldsToHeader() =>
        Assert.Equal(new[] { (0, 1) },
            ToolRunContract.MergeSpans(new[] { ToolRunSlot.Member }));

    [Fact]
    public void AdjacentMembersMerge() =>
        Assert.Equal(new[] { (0, 2) },
            ToolRunContract.MergeSpans(
                new[] { ToolRunSlot.Member, ToolRunSlot.Member }));

    [Fact]
    public void TransparentEntryInsideRunKeepsSpanAndDoesNotCount() =>
        Assert.Equal(new[] { (0, 3) },
            ToolRunContract.MergeSpans(
                new[] { ToolRunSlot.Member, ToolRunSlot.Transparent, ToolRunSlot.Member }));

    [Fact]
    public void TransparentEntryCannotAnchorRun() =>
        Assert.Equal(new[] { (1, 3) },
            ToolRunContract.MergeSpans(
                new[] { ToolRunSlot.Transparent, ToolRunSlot.Member, ToolRunSlot.Member }));

    [Fact]
    public void TrailingTransparentStaysOutsideRun() =>
        Assert.Equal(new[] { (0, 1) },
            ToolRunContract.MergeSpans(
                new[] { ToolRunSlot.Member, ToolRunSlot.Transparent }));

    [Fact]
    public void BreakSplitsRuns()
    {
        var spans = ToolRunContract.MergeSpans(new[]
        {
            ToolRunSlot.Member,
            ToolRunSlot.Break,
            ToolRunSlot.Member, ToolRunSlot.Member,
        });
        Assert.Equal(new[] { (0, 1), (2, 4) }, spans);
    }

    [Fact]
    public void NoMembersMeansNoSpans()
    {
        var spans = ToolRunContract.MergeSpans(
            new[] { ToolRunSlot.Transparent, ToolRunSlot.Break, ToolRunSlot.Transparent });
        Assert.Empty(spans);
    }
}
