using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>Fold state machine shared by row models: per-block cycles, sticky finish and finished modes.</summary>
public sealed class FoldContractTests
{
    [Theory]
    [InlineData(FoldMode.Collapsed, FoldMode.Preview)]
    [InlineData(FoldMode.Preview, FoldMode.Expanded)]
    [InlineData(FoldMode.Expanded, FoldMode.Collapsed)]
    public void SingleClickCyclesThroughThreeStates(FoldMode start, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.Next(start, hasPreview: true));

    [Fact]
    public void SingleClickSkipsPreviewWithoutBody() =>
        Assert.Equal(FoldMode.Expanded, FoldContract.Next(FoldMode.Collapsed, hasPreview: false));

    [Theory]
    [InlineData(FoldMode.Collapsed, FoldMode.Preview)]
    [InlineData(FoldMode.Preview, FoldMode.Collapsed)]
    [InlineData(FoldMode.Expanded, FoldMode.Collapsed)]
    public void ReadCyclesCollapsedAndPreviewOnly(FoldMode start, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.NextRead(start));

    [Theory]
    [InlineData(FoldMode.Collapsed, FoldMode.Expanded)]
    [InlineData(FoldMode.Preview, FoldMode.Collapsed)]
    [InlineData(FoldMode.Expanded, FoldMode.Collapsed)]
    public void ToolsCycleCollapsedAndExpanded(FoldMode start, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.NextTool(start));

    [Theory]
    [InlineData(FoldMode.Collapsed, true, FoldMode.Expanded)]
    [InlineData(FoldMode.Preview, true, FoldMode.Expanded)]
    [InlineData(FoldMode.Expanded, true, FoldMode.Preview)]
    [InlineData(FoldMode.Collapsed, false, FoldMode.Expanded)]
    [InlineData(FoldMode.Preview, false, FoldMode.Collapsed)]
    [InlineData(FoldMode.Expanded, false, FoldMode.Collapsed)]
    public void ThinkingCyclesDependOnRunningState(FoldMode start, bool running, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.NextThought(start, running));

    [Theory]
    [InlineData(FoldMode.Collapsed, true, FoldMode.Preview)]
    [InlineData(FoldMode.Preview, true, FoldMode.Expanded)]
    [InlineData(FoldMode.Expanded, true, FoldMode.Preview)]
    [InlineData(FoldMode.Collapsed, false, FoldMode.Expanded)]
    [InlineData(FoldMode.Preview, false, FoldMode.Collapsed)]
    [InlineData(FoldMode.Expanded, false, FoldMode.Collapsed)]
    public void OtherToolsKeepAPreviewStepWhileRunning(FoldMode start, bool running, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.NextOther(start, running));

    [Theory]
    [InlineData("execute", true, FoldMode.Collapsed)]
    [InlineData("other", true, FoldMode.Preview)]
    [InlineData("sent_message", true, FoldMode.Preview)]
    [InlineData("execute", false, FoldMode.Collapsed)]
    [InlineData("read", true, FoldMode.Collapsed)]
    [InlineData("other", false, FoldMode.Collapsed)]
    public void CollapseTargetFollowsRunningCollapseMode(string kind, bool running, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.CollapseTarget(kind, running));

    [Theory]
    [InlineData(true, FoldMode.Preview)]
    [InlineData(false, FoldMode.Collapsed)]
    public void ThoughtCollapseTargetKeepsRunningPreview(bool running, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.ThoughtCollapseTarget(running));

    [Theory]
    [InlineData("read", FoldMode.Expanded, false, FoldMode.Collapsed)]
    [InlineData("read", FoldMode.Collapsed, false, FoldMode.Collapsed)]
    [InlineData("edit", FoldMode.Expanded, true, FoldMode.Collapsed)]
    [InlineData("edit", FoldMode.Collapsed, true, FoldMode.Collapsed)]
    [InlineData("edit", FoldMode.Expanded, false, FoldMode.Expanded)]
    [InlineData("execute", FoldMode.Expanded, false, FoldMode.Expanded)]
    [InlineData("other", FoldMode.Preview, false, FoldMode.Preview)]
    public void ToolFinishUsesFinishedMode(string kind, FoldMode current, bool failed, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.AfterToolDone(kind, current, failed));

    [Fact]
    public void ThoughtDefaultsAndFinish()
    {
        Assert.Equal(FoldMode.Preview, FoldContract.ThoughtInitial(isRunning: true));
        Assert.Equal(FoldMode.Collapsed, FoldContract.ThoughtInitial(isRunning: false));
        Assert.Equal(FoldMode.Expanded,
            FoldContract.AfterThoughtDone(FoldMode.Expanded, FoldMode.Collapsed));
        Assert.Equal(FoldMode.Collapsed,
            FoldContract.AfterThoughtDone(FoldMode.Preview, FoldMode.Collapsed));
    }

    [Theory]
    [InlineData(FoldMode.Preview, FoldMode.Expanded, FoldMode.Expanded)]
    [InlineData(FoldMode.Preview, FoldMode.Collapsed, FoldMode.Collapsed)]
    [InlineData(FoldMode.Collapsed, FoldMode.Expanded, FoldMode.Expanded)]
    [InlineData(FoldMode.Expanded, FoldMode.Collapsed, FoldMode.Expanded)]
    public void ThoughtFinishUsesStickyModeUnlessAlreadyExpanded(
        FoldMode current, FoldMode sticky, FoldMode expected) =>
        Assert.Equal(expected, FoldContract.AfterThoughtDone(current, sticky));
}
