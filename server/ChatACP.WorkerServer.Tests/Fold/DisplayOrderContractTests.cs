using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>
/// 折叠态会话时序：工具与已完成思考同属一个折叠单位，组收起只留组头，
/// 展开后按 Seq 恢复「工具 → 思考 → 工具」的交错顺序。
/// </summary>
public sealed class DisplayOrderContractTests
{
    private static DisplayRowInput T(int seq) => new(seq, DisplayRowKind.Tool);

    private static DisplayRowInput Think(int seq) => new(seq, DisplayRowKind.Thought);

    private static (int Start, int End)[] Spans(IReadOnlyList<DisplayRowInput> rows) =>
        DisplayOrderContract.BuildRuns(rows).Select(r => (r.Start, r.End)).ToArray();

    [Fact]
    public void ThoughtJoinsAdjacentToolRun() =>
        Assert.Equal(new[] { (0, 3) },
            Spans(new[] { T(1), Think(2), T(3) }));

    [Fact]
    public void LeadingThoughtJoinsFollowingGroup() =>
        Assert.Equal(new[] { (0, 3) },
            Spans(new[] { Think(1), T(2), T(3) }));

    [Fact]
    public void TrailingThoughtJoinsPrecedingGroup() =>
        Assert.Equal(new[] { (0, 3) },
            Spans(new[] { T(1), T(2), Think(3) }));

    [Fact]
    public void ThoughtsBetweenEveryToolStayInOneGroup() =>
        Assert.Equal(new[] { (0, 5) },
            Spans(new[] { T(1), Think(2), T(3), Think(4), T(5) }));

    [Fact]
    public void ThoughtOnlySegmentIsNotAGroup() =>
        Assert.Empty(Spans(new[] { Think(1), Think(2) }));

    [Fact]
    public void BreakRowEndsRunAndThoughtJoinsNearestFollowingGroup() =>
        Assert.Equal(new[] { (0, 1), (2, 4) },
            Spans(new[]
            {
                T(1),
                new DisplayRowInput(2, DisplayRowKind.Break),
                Think(3),
                T(4),
            }));

    [Fact]
    public void BatchJoinsAdjacentToolsOnly() =>
        Assert.Equal(new[] { (0, 3), (4, 5) },
            Spans(new[]
            {
                new DisplayRowInput(1, DisplayRowKind.Batch),
                Think(2),
                T(3),
                new DisplayRowInput(4, DisplayRowKind.Truncation),
                T(5),
            }));

    [Fact]
    public void CollapsedGroupLeavesOnlyTheHeaderInPlace()
    {
        var rows = new[] { T(1), T(2), Think(3), T(4), Think(5), T(6) };
        Assert.Equal(new[] { 1 },
            DisplayOrderContract.VisibleOrder(rows, _ => false));
    }

    [Fact]
    public void SingleGroupExpandedRestoresMemberOrder()
    {
        var rows = new[] { T(1), T(2), Think(3), T(4), Think(5), T(6) };
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 },
            DisplayOrderContract.VisibleOrder(rows, _ => true));
    }

    [Fact]
    public void AllExpandedKeepsEverySequence()
    {
        var rows = new[] { T(1), T(2), Think(3), T(4), Think(5), T(6) };
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 },
            DisplayOrderContract.VisibleOrder(rows, _ => true));
    }

    [Fact]
    public void HeadersAndStandaloneThoughtsStayInChronologicalOrder()
    {
        // T1 → Think2 → T3 成组；正文断行；Think5 只有思考 → 独立行；T6 再成组。
        var rows = new[]
        {
            T(1), Think(2), T(3),
            new DisplayRowInput(4, DisplayRowKind.Break),
            Think(5), T(6),
        };
        Assert.Equal(new[] { 1, 4, 5 },
            DisplayOrderContract.VisibleOrder(rows, _ => false));
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 },
            DisplayOrderContract.VisibleOrder(rows, _ => true));
    }

    [Fact]
    public void VisibleOrderIsAscendingInEveryFoldState()
    {
        var rows = new[]
        {
            T(1), T(2), Think(3), T(4), Think(5), T(6), new DisplayRowInput(7, DisplayRowKind.Break),
            T(8), T(9), Think(10), T(11),
        };
        var states = new Func<DisplayRun, bool>[]
        {
            _ => false,
            _ => true,
            run => run.Start == 0,
            run => run.Start == 7,
        };
        foreach (var open in states)
            AssertInAscendingOrder(DisplayOrderContract.VisibleOrder(rows, open));
    }

    [Fact]
    public void SortIsStableForEqualSeq()
    {
        var ordered = DisplayOrderContract.Sort(new[]
        {
            new DisplayRowInput(2, DisplayRowKind.Tool),
            new DisplayRowInput(1, DisplayRowKind.Thought),
            new DisplayRowInput(2, DisplayRowKind.Break),
        });
        Assert.Equal(new[] { 1, 2, 2 }, ordered.Select(r => r.Seq));
        Assert.Equal(DisplayRowKind.Tool, ordered[1].Kind);
        Assert.Equal(DisplayRowKind.Break, ordered[2].Kind);
    }

    private static void AssertInAscendingOrder(IReadOnlyList<int> seqs)
    {
        for (var i = 1; i < seqs.Count; i++)
            Assert.True(seqs[i] > seqs[i - 1],
                $"seq[{i}]={seqs[i]} 不小于前一格 {seqs[i - 1]}（{string.Join(',', seqs)}）");
    }
}
