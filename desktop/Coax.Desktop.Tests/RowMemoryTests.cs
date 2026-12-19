using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace Coax.Desktop.Tests;

/// <summary>
/// 单条消息的常驻托管字节工装（docs/design/done/2026-12-14-memory-growth-vs-dsh-todo.md §6）。
/// 每条样例行都用独立字符串实例构造，按批量平均抵消对象头与对齐误差；
/// 读数口径是 <see cref="GC.GetTotalMemory(bool)"/> 的存活增量，先热身一次触发惰性初始化 / JIT，
/// 再连测 3 次取中位数（完整回收前后差值），抵消后台线程在采样窗内的释放 / 分配抖动；
/// 未改线程局部分配量口径是因为它统计构造全过程分配（含瞬态缓冲），与既有存活上限不可比
/// （实测 tool JSON 109K 分配 1,433,896 B / 上限 2,215 B，user 2K 分配 5,272 B / 上限 4,950 B）。
/// ChangeEntry 用例同口径。全部用例与其它内存用例同集合串行执行（xunit.runner.json 关闭集合并行）。
/// 上限保持既有阈值不动。
/// </summary>
[Collection("hibernation-serial")]
public sealed class RowMemoryTests
{
    private readonly ITestOutputHelper _output;

    public RowMemoryTests(ITestOutputHelper output) => _output = output;

    private const int TwoK = 2_000;

    private static long BytesPerRow(Func<TranscriptRow> factory, int count = 64,
        bool? expectSpilled = null, Action<TranscriptRow>? inspect = null)
    {
        // 热身：先构造并释放一条样本，触发惰性初始化 / JIT 与静态缓存。
        var warmFiles = ToolOutputFiles();
        var warm = factory();
        warm?.Dispose();
        WaitForToolOutputCleanup(warmFiles);

        var samples = new List<long>(3);
        for (var sample = 0; sample < 3; sample++)
        {
            var rows = new TranscriptRow[count];
            var filesBefore = ToolOutputFiles();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var before = GC.GetTotalMemory(forceFullCollection: true);
            for (var i = 0; i < count; i++) rows[i] = factory();
            if (expectSpilled is { } expected)
                Assert.Equal(expected, Assert.IsType<ToolRow>(rows[0]).OutputSpilled);
            inspect?.Invoke(rows[0]);
            // 落盘写线程在排队时持有全文：等本次新建文件写完且写任务结束再读数，
            // 避免线程池调度慢时把待写字符串算进行成本（全量运行偶发越限的根因）。
            if (rows.Any(row => row is ToolRow { OutputSpilled: true }))
            {
                WaitForToolOutputWrites(filesBefore);
                WaitForToolOutputStoreWrites(rows);
            }
            var after = GC.GetTotalMemory(forceFullCollection: true);
            GC.KeepAlive(rows);
            // ToolRow 的落盘释放是后台任务：先等本用例新建的临时文件删完，避免下一样本混入写线程内存。
            foreach (var row in rows) row?.Dispose();
            WaitForToolOutputCleanup(filesBefore);
            samples.Add((after - before) / count);
        }
        samples.Sort();
        return samples[1];
    }

    /// <summary>存活增量口径的稳健读数：三次完整回收取中位数，抵消后台线程在采样窗内的内存波动。</summary>
    private static long MedianRetained(Func<object> create)
    {
        var samples = new List<long>(3);
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var before = GC.GetTotalMemory(forceFullCollection: true);
            var obj = create();
            var after = GC.GetTotalMemory(forceFullCollection: true);
            GC.KeepAlive(obj);
            samples.Add(after - before);
        }
        samples.Sort();
        return samples[1];
    }

    /// <summary>最多等 30 s，直到本批 ToolRow 的落盘写任务真正结束（写任务返回前仍持有全文）。</summary>
    private static void WaitForToolOutputStoreWrites(IEnumerable<TranscriptRow> rows)
    {
        var pending = rows.OfType<ToolRow>()
            .Select(row => row.FullOutputStoreForTest.PendingWriteForTest)
            .Where(task => task is { IsCompleted: false })
            .OfType<Task>()
            .ToArray();
        if (pending.Length == 0) return;
        // 全量运行下线程池 / 磁盘抖动可能让 64 路落盘超过 2 s：超时会让待写全文计入行成本（越限假红），
        // 这里等到写完为止；真卡死时以超时异常显式失败，不再悄悄用被污染的读数。
        if (!Task.WaitAll(pending, 30_000))
            throw new TimeoutException($"tool-output 写任务 30 s 未结束：{pending.Count(t => !t.IsCompleted)}/{pending.Length}");
    }

    /// <summary>最多等 2 s，直到本次新建的落盘文件大小连续稳定（写任务已结束）。</summary>
    private static void WaitForToolOutputWrites(HashSet<string> filesBefore)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        Dictionary<string, long>? previous = null;
        var stable = 0;
        while (DateTime.UtcNow < deadline)
        {
            var current = ToolOutputSizes(filesBefore);
            if (current.Count > 0 && previous is not null && SameSizes(previous, current))
                stable++;
            else
                stable = 0;
            if (stable >= 3) return;
            previous = current;
            System.Threading.Thread.Sleep(25);
        }
    }

    /// <summary>本进程工具落盘目录的文件名快照；只观察，不删除。</summary>
    private static HashSet<string> ToolOutputFiles()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "coax", "tool-output");
        if (!System.IO.Directory.Exists(dir)) return new HashSet<string>();
        return System.IO.Directory.EnumerateFiles(dir)
            .Select(System.IO.Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .ToHashSet();
    }

    /// <summary>本次新建文件的名字 → 字节数；已存在文件不参与稳定性判定。</summary>
    private static Dictionary<string, long> ToolOutputSizes(HashSet<string> filesBefore)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "coax", "tool-output");
        var sizes = new Dictionary<string, long>();
        if (!System.IO.Directory.Exists(dir)) return sizes;
        foreach (var path in System.IO.Directory.EnumerateFiles(dir))
        {
            var name = System.IO.Path.GetFileName(path);
            if (name is null || filesBefore.Contains(name)) continue;
            try { sizes[name] = new System.IO.FileInfo(path).Length; }
            catch (System.IO.IOException) { /* 另一进程刚删掉：忽略 */ }
        }
        return sizes;
    }

    private static bool SameSizes(Dictionary<string, long> left, Dictionary<string, long> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var size) && size == pair.Value);

    /// <summary>最多等 2 s，直到本用例新建的落盘文件全部由 store.Dispose 删除。</summary>
    private static void WaitForToolOutputCleanup(HashSet<string> filesBefore)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            if (!ToolOutputFiles().Any(name => !filesBefore.Contains(name))) return;
            System.Threading.Thread.Sleep(25);
        }
        var residual = ToolOutputFiles().Count(name => !filesBefore.Contains(name));
        Assert.True(residual <= 4,
            $"{residual} tool-output files still present 2 s after dispose");
    }

    private long Report(string name, Func<TranscriptRow> factory, long ceiling,
        bool? expectSpilled = null, Action<TranscriptRow>? inspect = null)
    {
        var bytes = BytesPerRow(factory, expectSpilled: expectSpilled, inspect: inspect);
        _output.WriteLine($"{name,-34} {bytes,8:N0} B");
        Assert.True(bytes > 0, $"{name} measured {bytes}");
        Assert.True(bytes <= ceiling, $"{name} = {bytes} B, ceiling {ceiling} B");
        return bytes;
    }

    private static string Text(int chars, char fill = 'x') => new(fill, chars);

    /// <summary>2,000 字符的两段正文：第一段以空行封口，第二段留在尾部。</summary>
    private static string DualSegment(int chars)
    {
        var half = chars / 2 - 1;
        // 单次分配直接写入两段正文：避免拼接临时字符串把测试工装自身的分配计入行成本。
        return string.Create(chars, half, static (span, cut) =>
        {
            span[..cut].Fill('a');
            span[cut] = '\n';
            span[cut + 1] = '\n';
            span[(cut + 2)..].Fill('b');
        });
    }

    [Fact]
    public void UserRow_TwoThousandChars()
    {
        // 文本 2,000 字符占 4,000 B；余量是行对象与折叠预览。
        Report("user 2K", () => new UserRow(Text(TwoK)), 4_950);
    }

    [Fact]
    public void ThoughtRow_TwoThousandChars_AfterDone()
    {
        Report("thought 2K done", () =>
        {
            var row = new ThoughtRow(Text(TwoK));
            row.MarkDone();
            return row;
        }, 4_620);
    }

    [Fact]
    public void AssistantRow_TwoThousandChars_SingleSegment()
    {
        Report("assistant 2K single", () =>
        {
            var row = new AssistantRow(Text(TwoK));
            row.FinalizeStreaming();
            return row;
        }, 4_620);
    }

    [Fact]
    public void AssistantRow_TwoThousandChars_DualSegment()
    {
        Report("assistant 2K dual", () =>
        {
            var row = new AssistantRow(DualSegment(TwoK));
            row.FinalizeStreaming();
            return row;
        }, 4_620);
    }

    private static ToolRow BuildTool(string full, int inlineChars, string? baseline)
    {
        _ = inlineChars;
        var row = new ToolRow("call", "read", "read", "src/app.cs");
        // 真实链路：全文进 ToolOutputStore，输出段按区间引用全文（M3）。
        row.SetFullOutput(full);
        row.BindOutputBody(full);
        row.Status = "completed";
        if (baseline is not null) row.ResultBaseline = baseline;
        // 走一遍绑定路径：预览文本在真实界面里会被读取。
        _ = row.PreviewText;
        _ = row.PreviewSource;
        return row;
    }

    [Fact]
    public void ToolRow_TwoThousandChars()
    {
        // 2 KB 正文 + 折叠预览（有界，PreviewText 需要）；M3 落地后实测 6.0 KB。
        Report("tool 2K", () => BuildTool(Text(TwoK), 64_000, null), 6_730);
    }

    [Fact]
    public void ToolRow_TwoThousandChars_WithBaseline()
    {
        Report("tool 2K + baseline", () => BuildTool(Text(TwoK), 64_000, Text(TwoK, 'r')), 11_220);
    }

    [Fact]
    public void ToolRow_SixtyFourKChars()
    {
        // 64K 仍低于 128K 默认阈值：留内存，实测 130 KB。
        Report("tool 64K", () => BuildTool(Text(64_000), 64_000, null), 145_600, expectSpilled: false);
    }

    [Fact]
    public void ToolRow_TwoHundredKChars()
    {
        // 默认 128K 阈值：200K 正文落盘，内存只留 ≤64K 内联段 + 32K 预览；实测约 208 KB。
        Report("tool 200K", () => BuildTool(Text(200_000), 64_000, null), 234_000, expectSpilled: true);
    }

    [Fact]
    public void ToolRow_DefaultThreshold_128K()
    {
        var limit = SessionMemoryBudget.ToolOutputMemoryChars;
        // 128K 留内存：实测约 264 KB（正文 256 KB + 64K 内联段）。
        Report("tool 128K", () => BuildTool(Text(limit), 64_000, null), 296_000, expectSpilled: false);

        // 128K+1 落盘：实测约 205 KB（内联段 + 预览）。
        Report("tool 128K+1", () => BuildTool(Text(limit + 1), 64_000, null), 230_000, expectSpilled: true);
    }

    /// <summary>M7：大 JSON 工具行只留正文区间与 IsJson 布尔，解析树随控件实现 / 释放。</summary>
    [Fact]
    public void ToolRow_LargeJson_KeepsSingleBodyCopy()
    {
        var json = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 10_000).Select(i => "{\"i\":" + i + "}")) + "]}";
        Assert.InRange(json.Length, 100_000, SessionRuntime.MaxToolBodyChars * 2);
        // 全文 ~109K 字符在 ToolOutputStore 里只有一份；JSON 判定是布尔且不写段缓存。
        // 先建一条样例触发惰性初始化，再测量 64 条；样例同样释放并等临时文件删除。
        var filesBefore = ToolOutputFiles();
        var probe = BuildTool(json, 64_000, null);
        try
        {
            Assert.False(probe.OutputSpilled);
            Assert.True(probe.OutputSection!.IsJson);
        }
        finally
        {
            probe.Dispose();
            WaitForToolOutputCleanup(filesBefore);
        }

        // 上限只容得下行对象，多一份 ≤64K 内联副本就会超。
        Report("tool JSON 109K", () => BuildTool(json, 64_000, null), 2_215);
    }

    [Fact]
    public void ToolRow_TwoHundredKChars_WithInlineAndBaseline()
    {
        // 全文落盘后仍保留 64K 内联段与 200K 读基线；实测约 602 KB。
        Report("tool 200K + inline + baseline",
            () => BuildTool(Text(200_000), 64_000, Text(200_000, 'r')), 675_000, expectSpilled: true);
    }

    [Fact]
    public void ReadBaseline_SharesOneInstanceBetweenRowAndTracker()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "coax-rowmem-" + Guid.NewGuid().ToString("n")[..8]);
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var tracker = new Coax.Desktop.Services.ChangeTracker(root,
                new ChatACP.WorkerServer.Core.Workers.FsSnapshotStore());
            var path = System.IO.Path.Combine(root, "big.cs");
            var baseline = Text(200_000, 'r');
            tracker.NoteRead(path, baseline);
            var filesBefore = ToolOutputFiles();
            var row = BuildTool(Text(200_000), 64_000, tracker.BaselineOf(path));
            try
            {
                Assert.Same(baseline, row.ResultBaseline);
                Assert.Same(baseline, tracker.BaselineOf(path));
            }
            finally
            {
                row.Dispose();
                WaitForToolOutputCleanup(filesBefore);
            }
        }
        finally
        {
            try { System.IO.Directory.Delete(root, true); } catch (Exception) { }
        }
    }

    /// <summary>编辑台账：200 KB 文件里的局部编辑只留写前文本 + 小块 patch。</summary>
    [Fact]
    public void ChangeEntry_TwoHundredKChars_LocalizedEdit()
    {
        var beforeLines = Enumerable.Range(0, 5_000)
            .Select(i => "row-" + i.ToString("D5") + new string('a', 32))
            .ToArray();
        var afterLines = (string[])beforeLines.Clone();
        for (var i = 2_490; i < 2_510; i++) afterLines[i] = "row-" + i.ToString("D5") + new string('b', 32);
        var before = string.Join('\n', beforeLines) + "\n";
        var after = string.Join('\n', afterLines) + "\n";
        Coax.Desktop.Services.ChangeEntry? entry = null;
        var bytes = MedianRetained(() => entry = new Coax.Desktop.Services.ChangeEntry("/tmp/big.cs", before, after));
        GC.KeepAlive(entry);
        Assert.NotNull(entry);
        _output.WriteLine($"change entry 200K edit {bytes,8:N0} B added={entry!.Added} removed={entry.Removed} hunks={entry.Hunks.Count}");
        // before 由条目持有；这里只计 hunk 行结构与新增行文本。
        Assert.True(bytes <= 8_120, $"change entry = {bytes} B");
        Assert.Equal(20, entry.Added);
        Assert.Equal(20, entry.Removed);
        Assert.Single(entry.Hunks);
        Assert.Equal(
            Coax.Desktop.Services.ChangeEntry.SplitLines(after),
            Coax.Desktop.Services.ChangeEntry.SplitLines(entry.After));
    }

    /// <summary>
    /// 最坏形态：200 KB 整文件重写。TextDiff 的 DP 上限会退化成整体替换，
    /// 新增行文本必须留存（After 按需重建），上限只按这一份 + 行结构记。
    /// </summary>
    [Fact]
    public void ChangeEntry_TwoHundredKChars_Rewrite()
    {
        var before = string.Join('\n', Enumerable.Range(0, 5_000).Select(i => "row-" + i.ToString("D5") + new string('a', 32))) + "\n";
        var after = string.Join('\n', Enumerable.Range(0, 5_000).Select(i => "row-" + i.ToString("D5") + new string('b', 32))) + "\n";
        Coax.Desktop.Services.ChangeEntry? entry = null;
        var bytes = MedianRetained(() => entry = new Coax.Desktop.Services.ChangeEntry("/tmp/big.cs", before, after));
        GC.KeepAlive(entry);
        Assert.NotNull(entry);
        _output.WriteLine($"change entry 200K rewrite {bytes,8:N0} B added={entry!.Added} removed={entry.Removed} hunks={entry.Hunks.Count}");
        Assert.True(bytes <= 1_653_300, $"change entry = {bytes} B");
        Assert.Equal(
            Coax.Desktop.Services.ChangeEntry.SplitLines(after),
            Coax.Desktop.Services.ChangeEntry.SplitLines(entry.After));
    }

    [Fact]
    public void EmptyToolRow_BaseBytes()
    {
        Report("tool empty", () => new ToolRow("call", "read", "read", "x"), 652);
    }
}



