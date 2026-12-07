using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>
/// 截断组扫描：11 条以内不收组；12 / 30 条收组并只保留末尾 10 条；
/// 非成员（正文 / 展开行 / 批行）把 run 断开。
/// </summary>
public sealed class TruncationRunContractTests
{
    private static TruncationRunContract.Slot[] Slots(int members, int leadingBreaks = 0)
    {
        var slots = new TruncationRunContract.Slot[leadingBreaks + members];
        for (var i = 0; i < leadingBreaks; i++) slots[i] = TruncationRunContract.Slot.Break;
        for (var i = 0; i < members; i++) slots[leadingBreaks + i] = TruncationRunContract.Slot.Member;
        return slots;
    }

    [Fact]
    public void ElevenMembersStayFlat()
    {
        var slots = Slots(11);
        Assert.Empty(TruncationRunContract.FindRuns(slots));
        Assert.False(TruncationRunContract.Collapses(11));
    }

    [Fact]
    public void TwelveMembersCollapseAndHideTwo()
    {
        var runs = TruncationRunContract.FindRuns(Slots(12));
        Assert.Equal(new[] { (0, 12) }, runs);
        Assert.True(TruncationRunContract.Collapses(12));
        Assert.Equal(2, TruncationRunContract.HiddenCount(12));
    }

    [Fact]
    public void ThirtyMembersKeepLastTenVisible()
    {
        var runs = TruncationRunContract.FindRuns(Slots(30));
        Assert.Equal(new[] { (0, 30) }, runs);
        Assert.Equal(20, TruncationRunContract.HiddenCount(30));
        Assert.Equal(TruncationRunContract.VisibleLimit, 30 - TruncationRunContract.HiddenCount(30));
    }

    [Fact]
    public void BreakSplitsRunsAndOnlyLongRunCollapses()
    {
        var slots = new List<TruncationRunContract.Slot>();
        slots.AddRange(Slots(12));
        slots.Add(TruncationRunContract.Slot.Break);
        slots.AddRange(Slots(30));

        var runs = TruncationRunContract.FindRuns(slots);
        Assert.Equal(new[] { (0, 12), (13, 43) }, runs);
        Assert.Equal(2, TruncationRunContract.HiddenCount(12));
        Assert.Equal(20, TruncationRunContract.HiddenCount(30));
    }

    [Fact]
    public void LeadingBreakOffsetsRunStart()
    {
        var runs = TruncationRunContract.FindRuns(Slots(12, leadingBreaks: 3));
        Assert.Equal(new[] { (3, 15) }, runs);
    }

    [Fact]
    public void ShortTailAfterLongRunIsNotCollapsed()
    {
        var slots = new List<TruncationRunContract.Slot>();
        slots.AddRange(Slots(30));
        slots.Add(TruncationRunContract.Slot.Break);
        slots.AddRange(Slots(11));

        var runs = TruncationRunContract.FindRuns(slots);
        Assert.Equal(new[] { (0, 30) }, runs);
    }

    [Fact]
    public void ClaimedEntriesBreakTheRunAndAreNeverMembers()
    {
        // 动词组批行（Claimed）夹在两段成员之间：两段各自计数，批行不占名额。
        var slots = new List<TruncationRunContract.Slot>();
        slots.AddRange(Slots(12));
        slots.Add(TruncationRunContract.Slot.Claimed);
        slots.AddRange(Slots(12));

        var runs = TruncationRunContract.FindRuns(slots);
        Assert.Equal(new[] { (0, 12), (13, 25) }, runs);
        Assert.Equal(2, TruncationRunContract.HiddenCount(12));
    }
}
