namespace Coax.Acp;

/// <summary>会话流行在工具 run 扫描里的角色（Grok 的 <c>RunStep</c>）。</summary>
public enum ToolRunSlot
{
    /// <summary>可参与动词组的折叠工具：计入成员数，可做 run 起点。</summary>
    Member,

    /// <summary>透明条目：用户展开的工具、思考。保留自己的行，不计数也不切断 run。</summary>
    Transparent,

    /// <summary>其它行：结束 run。</summary>
    Break,
}

/// <summary>
/// 连续工具 run 的合并区间，对标 Grok 的 verb run：
/// 起点必须是组成员；中间可夹透明条目；正文、用户消息、错误和不可分组的工具（edit / MCP 等）断开。
/// </summary>
public static class ToolRunContract
{
    /// <summary>
    /// 返回可折叠的 <c>[Start, End)</c> 区间。组成员 ≥ 1 即折叠（单工具也成组头）；
    /// 末尾的透明条目留在区间外，Run 结束后再单独渲染。
    /// </summary>
    public static IReadOnlyList<(int Start, int End)> MergeSpans(IReadOnlyList<ToolRunSlot> slots)
    {
        var spans = new List<(int Start, int End)>();
        var i = 0;
        while (i < slots.Count)
        {
            if (slots[i] != ToolRunSlot.Member)
            {
                i++;
                continue;
            }

            var members = 0;
            var end = i;
            var j = i;
            while (j < slots.Count && slots[j] != ToolRunSlot.Break)
            {
                if (slots[j] == ToolRunSlot.Member)
                {
                    members++;
                    end = j + 1;
                }
                j++;
            }

            if (members > 0) spans.Add((i, end));
            i = end;
        }
        return spans;
    }
}
