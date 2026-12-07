namespace Coax.Acp;

/// <summary>
/// 长串截断组的扫描契约（Grok 的 truncation run）：连续可折叠行超过
/// <see cref="VisibleLimit"/> + 1 条时，末尾 <see cref="VisibleLimit"/> 条留在组外可见，
/// 其余收进组头；组头在 run 起点，代表被隐藏段。
/// <para>
/// 纯槽位逻辑，不与桌面行模型耦合：宿主把每行映射成 <see cref="Slot"/> 后调用，
/// 单测覆盖 12 / 30 条与断点边界。
/// </para>
/// </summary>
public static class TruncationRunContract
{
    /// <summary>组外保留的最新条数（Grok 的 <c>VisibleLimit</c>）。</summary>
    public const int VisibleLimit = 10;

    public enum Slot
    {
        /// <summary>可参与截断的折叠条目（未 claim 的工具 / 思考）。</summary>
        Member,

        /// <summary>
        /// 已被上一级折叠 claim 的条目（动词组批行 / 被吞并的思考成员）：
        /// 不参与截断，同时切断截断 run（Grok groups.rs 的 claimed 掩码）。
        /// </summary>
        Claimed,

        /// <summary>其它行：结束 run。</summary>
        Break,
    }

    /// <summary>run 长度是否达到收组阈值（超过 11 条）。</summary>
    public static bool Collapses(int runLength) => runLength > VisibleLimit + 1;

    /// <summary>收进组头的条数：run 长度减去组外保留的 10 条。</summary>
    public static int HiddenCount(int runLength) => Math.Max(0, runLength - VisibleLimit);

    /// <summary>
    /// 找出所有连续成员区间 <c>[Start, End)</c>，只返回达到收组阈值的 run。
    /// claim 过的条目与非成员（正文 / 展开行）都把 run 断开。
    /// </summary>
    public static IReadOnlyList<(int Start, int End)> FindRuns(IReadOnlyList<Slot> slots)
    {
        var runs = new List<(int Start, int End)>();
        var i = 0;
        while (i < slots.Count)
        {
            if (slots[i] != Slot.Member)
            {
                i++;
                continue;
            }

            var start = i;
            while (i < slots.Count && slots[i] == Slot.Member) i++;
            if (Collapses(i - start)) runs.Add((start, i));
        }
        return runs;
    }
}
