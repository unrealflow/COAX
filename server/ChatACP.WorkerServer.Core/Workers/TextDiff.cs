namespace ChatACP.WorkerServer.Core.Workers;

/// <summary>
/// 行级文本 diff（open_diff / ChangesBar 内联渲染用，A3）。
/// 简化 unified diff：前缀/后缀剥离 + LCS DP（行数乘积超限时退化为整体替换），
/// 输出 added/removed 计数与 hunk（每行 type: ctx|add|del）。
/// </summary>
public static class TextDiff
{
    public sealed record Line(string Type, string Text);

    public sealed class Result
    {
        public int Added { get; set; }
        public int Removed { get; set; }
        public List<List<Line>> Hunks { get; } = [];
    }

    private const int Ctx = 3;          // hunk 上下文行数
    private const long MaxDpCells = 4_000_000; // 行数乘积上限（防大文件爆内存）

    public static Result Compute(string? oldText, string? newText)
    {
        var res = new Result();
        var a = SplitLines(oldText ?? "");
        var b = SplitLines(newText ?? "");

        // 前缀 / 后缀剥离（常见整文件编辑的首尾不变区）。
        int pre = 0;
        while (pre < a.Count && pre < b.Count && a[pre] == b[pre]) pre++;
        int suf = 0;
        while (suf < a.Count - pre && suf < b.Count - pre && a[a.Count - 1 - suf] == b[b.Count - 1 - suf]) suf++;
        int aMid = a.Count - pre - suf;
        int bMid = b.Count - pre - suf;

        var ops = new List<Line>();
        for (var i = 0; i < pre; i++) ops.Add(new Line("ctx", a[i]));
        AppendMiddle(a, pre, aMid, b, pre, bMid, ops);
        for (var i = 0; i < suf; i++) ops.Add(new Line("ctx", a[a.Count - suf + i]));

        res.Added = ops.Count(l => l.Type == "add");
        res.Removed = ops.Count(l => l.Type == "del");
        res.Hunks.AddRange(GroupHunks(ops));
        return res;
    }

    private static List<string> SplitLines(string text)
    {
        var list = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                list.Add(text[start..i].TrimEnd('\r'));
                start = i + 1;
            }
        }
        if (start < text.Length || text.Length == 0) list.Add(text[start..]);
        return list;
    }

    private static void AppendMiddle(
        List<string> a, int aStart, int aLen, List<string> b, int bStart, int bLen, List<Line> ops)
    {
        if (aLen == 0 && bLen == 0) return;
        // 全新增 / 全删除（无共同内容）。
        if (aLen == 0)
        {
            for (var i = 0; i < bLen; i++) ops.Add(new Line("add", b[bStart + i]));
            return;
        }
        if (bLen == 0)
        {
            for (var i = 0; i < aLen; i++) ops.Add(new Line("del", a[aStart + i]));
            return;
        }
        // DP 超限 → 整体替换（保序：先删后增）。
        if ((long)aLen * bLen > MaxDpCells)
        {
            for (var i = 0; i < aLen; i++) ops.Add(new Line("del", a[aStart + i]));
            for (var i = 0; i < bLen; i++) ops.Add(new Line("add", b[bStart + i]));
            return;
        }

        // LCS DP（逐行比较）。
        var n = aLen + 1;
        var m = bLen + 1;
        var dp = new int[n * m];
        for (var i = aLen - 1; i >= 0; i--)
        {
            for (var j = bLen - 1; j >= 0; j--)
            {
                dp[i * m + j] = a[aStart + i] == b[bStart + j]
                    ? dp[(i + 1) * m + j + 1] + 1
                    : Math.Max(dp[(i + 1) * m + j], dp[i * m + j + 1]);
            }
        }
        var opsTail = new List<Line>();
        var (x, y) = (0, 0);
        while (x < aLen && y < bLen)
        {
            if (a[aStart + x] == b[bStart + y])
            {
                opsTail.Add(new Line("ctx", a[aStart + x]));
                x++;
                y++;
            }
            else if (dp[(x + 1) * m + y] >= dp[x * m + y + 1])
            {
                opsTail.Add(new Line("del", a[aStart + x]));
                x++;
            }
            else
            {
                opsTail.Add(new Line("add", b[bStart + y]));
                y++;
            }
        }
        while (x < aLen) { opsTail.Add(new Line("del", a[aStart + x])); x++; }
        while (y < bLen) { opsTail.Add(new Line("add", b[bStart + y])); y++; }
        ops.AddRange(opsTail);
    }

    /// <summary>操作序列 → hunks（unified 风格：变更块 + 前后 ctx 行，间隔 &lt; 2×Ctx 合并）。</summary>
    private static List<List<Line>> GroupHunks(List<Line> ops)
    {
        var n = ops.Count;
        // 1) 提取变更块：非 ctx 行的连续区段（含各自前后 Ctx 行上下文）。
        var blocks = new List<(int Start, int End)>();
        var i = 0;
        while (i < n)
        {
            if (ops[i].Type == "ctx") { i++; continue; }
            var start = Math.Max(0, i - Ctx);
            var j = i;
            while (j < n && ops[j].Type != "ctx") j++; // 变更段结束（j = 段后首个 ctx 或 n）
            var end = Math.Min(n - 1, j + Ctx - 1);
            blocks.Add((start, end));
            i = j;
        }
        if (blocks.Count == 0) return [];
        // 2) 间距 <= 2×Ctx 的相邻块合并为一个 hunk。
        var merged = new List<(int Start, int End)> { blocks[0] };
        for (var k = 1; k < blocks.Count; k++)
        {
            var last = merged[^1];
            if (blocks[k].Start - last.End <= 2 * Ctx + 1)
                merged[^1] = (last.Start, blocks[k].End);
            else
                merged.Add(blocks[k]);
        }
        // 3) 切片成行。
        var hunks = new List<List<Line>>();
        foreach (var (start, end) in merged)
        {
            var hunk = new List<Line>(end - start + 1);
            for (var idx = start; idx <= end; idx++) hunk.Add(ops[idx]);
            hunks.Add(hunk);
        }
        return hunks;
    }
}
