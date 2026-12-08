namespace Coax.Acp;

/// <summary>会话流行在折叠归一里的角色。</summary>
public enum DisplayRowKind
{
    /// <summary>可并入相邻动词组的折叠工具。</summary>
    Tool,

    /// <summary>
    /// 已完成的思考：与工具同属一个折叠单位（组内条目），组收起时只由组头代表。
    /// 运行中的思考由调用方映射成 <see cref="Break"/>，保留实时预览行。
    /// </summary>
    Thought,

    /// <summary>已经成组的收起态组头：可以继续并进相邻成员。</summary>
    Batch,

    /// <summary>截断组头：已经被上一级折叠 claim，切断 run。</summary>
    Truncation,

    /// <summary>其它行：正文 / 用户消息 / edit / MCP / 展开行，切断 run。</summary>
    Break,
}

/// <summary>排序输入：会话内到达序号 + 折叠角色。</summary>
public readonly record struct DisplayRowInput(int Seq, DisplayRowKind Kind);

/// <summary>可合并的连续工具区间；下标指向按序号排好的输入列表。</summary>
public readonly record struct DisplayRun(int Start, int End)
{
    public int Count => End - Start;
}

/// <summary>
/// 折叠归一的时序契约：显示顺序只由到达序号决定，折叠只改变可见性。
/// <para>
/// 一个折叠单位是「同族工具 run + 其间已完成的思考」：连续的工具 / 既有组头 /
/// 已完成思考组成一个区间，区间内至少有一个工具或组头才成组；正文、用户消息、
/// edit / MCP / 展开行都是断行。组头占该组最早条目（含前置思考）的位置，
/// 组内条目按到达序号排列，展开后恢复「工具 → 思考 → 工具」的交错顺序。
/// </para>
/// <para>纯槽位逻辑，不依赖 Avalonia，单测覆盖折叠 / 单组展开 / 全展开三态。</para>
/// </summary>
public static class DisplayOrderContract
{
    /// <summary>按到达序号稳定排序；同序号保持输入顺序。</summary>
    public static List<DisplayRowInput> Sort(IEnumerable<DisplayRowInput> rows) =>
        rows.OrderBy(r => r.Seq).ToList();

    /// <summary>
    /// 找出可合并的连续折叠区间：工具 / 既有收起组头 / 已完成思考都参与，
    /// 任何其它角色都结束当前 run；只有思考、没有工具的区间不成组（思考保持独立行）。
    /// </summary>
    public static IReadOnlyList<DisplayRun> BuildRuns(IReadOnlyList<DisplayRowInput> rows)
    {
        var runs = new List<DisplayRun>();
        var i = 0;
        while (i < rows.Count)
        {
            if (!IsFoldMember(rows[i].Kind))
            {
                i++;
                continue;
            }

            var start = i;
            var hasMember = false;
            while (i < rows.Count && IsFoldMember(rows[i].Kind))
            {
                if (rows[i].Kind is DisplayRowKind.Tool or DisplayRowKind.Batch) hasMember = true;
                i++;
            }
            if (hasMember) runs.Add(new DisplayRun(start, i));
        }
        return runs;
    }

    /// <summary>
    /// 按展开态展开可见行的到达序号：组收起时只留组头（组内工具与思考都由组头代表），
    /// 展开时组内条目按序号紧跟组头；其它行原序输出。
    /// 供单测与探针对照「可见行序 == Seq 升序」。
    /// </summary>
    public static IReadOnlyList<int> VisibleOrder(
        IReadOnlyList<DisplayRowInput> rows, Func<DisplayRun, bool> isGroupOpen)
    {
        var ordered = Sort(rows);
        var runs = BuildRuns(ordered);
        var starts = new Dictionary<int, DisplayRun>(runs.Count);
        foreach (var run in runs) starts[run.Start] = run;
        var member = new bool[ordered.Count];
        foreach (var run in runs)
            for (var i = run.Start + 1; i < run.End; i++) member[i] = true;

        var visible = new List<int>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            if (starts.TryGetValue(i, out var run))
            {
                visible.Add(ordered[i].Seq);
                if (!isGroupOpen(run)) continue;
                for (var j = run.Start + 1; j < run.End; j++) visible.Add(ordered[j].Seq);
            }
            else if (!member[i])
            {
                visible.Add(ordered[i].Seq);
            }
        }
        return visible;
    }

    private static bool IsFoldMember(DisplayRowKind kind) =>
        kind is DisplayRowKind.Tool or DisplayRowKind.Batch or DisplayRowKind.Thought;
}
