using System.Diagnostics;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-3 C-05：待应用更新队列的阈值顺序（溢出先于背压）、短背压不写穿、增量合并、
/// 溢出批量 flush 读回一致性，以及从 Spike 迁入的 R6 回归（合并 / 顺序 / 度量 / 四类故障注入）。
/// </summary>
public sealed class PendingUpdateQueueTests
{
    private static GrokUpdate TextUpdate(string text) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = "s1",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "agent_message_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        },
        ["_meta"] = new JsonObject(),
    });

    private static GrokUpdate ToolUpdate(string title) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = "s1",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = "call-" + title,
            ["title"] = title,
            ["kind"] = "read",
            ["status"] = "pending",
            ["rawInput"] = new JsonObject { ["path"] = "a.txt" },
        },
        ["_meta"] = new JsonObject(),
    });

    private static void FillToSpill(PendingUpdateQueue queue)
    {
        var chunk = new string('x', 100_000);
        for (var i = 0; i < 80 && !queue.Spilling; i++)
        {
            queue.Enqueue(TextUpdate($"{i}:{chunk}"));
            if (!queue.Spilling) queue.Enqueue(ToolUpdate($"t{i}"));
        }
    }

    private static List<string> Drain(PendingUpdateQueue queue, out int synthesized)
    {
        var all = new List<string>();
        synthesized = 0;
        while (queue.TryDequeue(out var update))
        {
            if (update.Kind == GrokUpdateKind.ToolCall)
            {
                all.Add("[tool]");
                continue;
            }
            var text = update.Text ?? "";
            if (text.StartsWith("溢出回放：", StringComparison.Ordinal)) synthesized++;
            all.Add(text);
        }
        return all;
    }

    private static long FieldOf(string describe, string key)
    {
        var at = describe.IndexOf(key, StringComparison.Ordinal);
        Assert.True(at >= 0, $"describe missing {key}: {describe}");
        var start = at + key.Length;
        var end = start;
        while (end < describe.Length && char.IsDigit(describe[end])) end++;
        Assert.True(end > start, $"describe has no number for {key}: {describe}");
        return long.Parse(describe[start..end]);
    }

    [Fact]
    public void Spill_Starts_Before_Backpressure()
    {
        using var queue = new PendingUpdateQueue("b2b-before-bp");
        var chunk = new string('x', 100_000);
        var expected = new List<string>();
        var total = 0;
        for (var i = 0; i < 120 && !queue.Spilling; i++)
        {
            var text = $"{i}:{chunk}";
            queue.Enqueue(TextUpdate(text));
            expected.Add(text);
            total++;
            if (!queue.Spilling)
            {
                queue.Enqueue(ToolUpdate($"t{i}"));
                total++;
            }
        }

        Assert.True(queue.Spilling);
        Assert.Equal(0, queue.Stalls);
        Assert.True(queue.SpillBytes > 0);
        // 溢出发生时内存积压已落盘（远低于硬上限），不会先撞背压。
        Assert.True(queue.Bytes < PendingUpdateQueue.HardLimitBytes);
        Assert.True(queue.SpillBytes < PendingUpdateQueue.HardLimitBytes);

        // 继续入队到硬上限：单次 Enqueue 停顿不超过 BackpressureWait，排空后零丢失、顺序不变。
        while (queue.Bytes + queue.SpillBytes < PendingUpdateQueue.HardLimitBytes - 220_000)
        {
            queue.Enqueue(TextUpdate($"{total}:{chunk}"));
            expected.Add($"{total}:{chunk}");
            total++;
            queue.Enqueue(ToolUpdate($"t{total}"));
            total++;
            if (queue.Stalls > 0) break;
        }
        var sw = Stopwatch.StartNew();
        queue.Enqueue(TextUpdate($"final:{chunk}"));
        sw.Stop();
        expected.Add($"final:{chunk}");
        total++;
        Assert.True(sw.Elapsed.TotalMilliseconds <= PendingUpdateQueue.BackpressureWait.TotalMilliseconds + 50,
            $"elapsed={sw.Elapsed.TotalMilliseconds:0}ms wait={PendingUpdateQueue.BackpressureWait.TotalMilliseconds:0}ms");
        Assert.True(queue.Stalls >= 1);

        var drainedText = new List<string>();
        var drainedAll = 0;
        while (queue.TryDequeue(out var update))
        {
            drainedAll++;
            if (update.Kind == GrokUpdateKind.ToolCall) continue;
            drainedText.Add(update.Text ?? "");
        }
        Assert.Equal(total, drainedAll);
        Assert.Equal(expected, drainedText);
        Assert.Equal(0, queue.PendingCount);
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void Backpressure_Yields_Briefly_Without_Write_Through()
    {
        // 溢出可用：总量撞硬上限时短暂让出，事件继续追加到磁盘，不写穿内存。
        using (var queue = new PendingUpdateQueue("b2b-bp-ok"))
        {
            FillToSpill(queue);
            Assert.True(queue.Spilling);
            var chunk = new string('y', 100_000);
            while (queue.Bytes + queue.SpillBytes < PendingUpdateQueue.HardLimitBytes - 220_000)
            {
                queue.Enqueue(TextUpdate($"pre-{chunk}"));
                queue.Enqueue(ToolUpdate($"t{queue.PendingCount}"));
            }
            var beforeSpill = queue.Bytes + queue.SpillBytes;
            var sw = Stopwatch.StartNew();
            queue.Enqueue(TextUpdate($"over-{chunk}"));
            sw.Stop();
            Assert.True(sw.Elapsed.TotalMilliseconds <= PendingUpdateQueue.BackpressureWait.TotalMilliseconds + 50,
                $"elapsed={sw.Elapsed.TotalMilliseconds:0}ms");
            Assert.True(queue.Stalls >= 1);
            Assert.Null(queue.SpillError);
            Assert.True(queue.SpillBytes > 0);
            Assert.True(queue.Bytes + queue.SpillBytes > beforeSpill);
            Assert.True(queue.Bytes <= PendingUpdateQueue.HardLimitBytes,
                $"溢出可用时不应写穿内存：bytes={queue.Bytes}");
            Drain(queue, out _);
            Assert.True(queue.IsEmpty);
        }

        // 溢出不可用（写盘失败）：保持「事件不丢」契约，超时后才写穿内存并带 SpillError。
        using (var broken = new PendingUpdateQueue("b2b-bp-broken"))
        {
            FillToSpill(broken);
            broken.FailNextAppendForTest = true;
            broken.Enqueue(TextUpdate("broken-start"));
            Assert.NotNull(broken.SpillError);
            var chunk = new string('z', 100_000);
            while (broken.Bytes + broken.SpillBytes < PendingUpdateQueue.HardLimitBytes - 220_000)
            {
                broken.Enqueue(TextUpdate($"pre-{chunk}"));
                broken.Enqueue(ToolUpdate($"t{broken.PendingCount}"));
            }
            var totalBefore = broken.Bytes + broken.SpillBytes;
            var sw = Stopwatch.StartNew();
            broken.Enqueue(TextUpdate($"over-{chunk}"));
            sw.Stop();
            Assert.True(sw.Elapsed.TotalMilliseconds <= PendingUpdateQueue.BackpressureWait.TotalMilliseconds + 50,
                $"elapsed={sw.Elapsed.TotalMilliseconds:0}ms");
            Assert.True(broken.Stalls >= 1);
            Assert.NotNull(broken.SpillError);
            Assert.True(broken.Bytes + broken.SpillBytes > totalBefore, "溢出不可用时超时后写穿内存以保事件不丢");
            Drain(broken, out _);
            Assert.True(broken.IsEmpty);
        }
    }

    [Fact]
    public void Merge_Allocation_Is_Linear()
    {
        const int parts = 2000;
        const int size = 1024;
        var updates = Enumerable.Range(0, parts)
            .Select(_ => TextUpdate(new string('m', size)))
            .ToList();
        using var queue = new PendingUpdateQueue("b2b-merge");
        var before = GC.GetTotalAllocatedBytes(precise: true);
        foreach (var update in updates) queue.Enqueue(update);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.True(allocated < 64L * 1024 * 1024,
            $"2000×1KiB 合并分配 {allocated / 1024.0 / 1024.0:0.0}MB（O(n²) string.Concat 会远超 64MB）");
        Assert.Equal(1, queue.Count);
        Assert.True(queue.TryDequeue(out var merged));
        Assert.Equal(new string('m', parts * size), merged.Text);
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void Spill_Batch_Flush_Keeps_Readback_Consistent()
    {
        using var queue = new PendingUpdateQueue("b2b-spill-flush");
        var body = new string('s', 1300);
        var expectedTexts = new List<string>(2500);
        for (var i = 0; i < 2500; i++)
        {
            var text = $"{i}:{body}";
            queue.Enqueue(TextUpdate(text));
            expectedTexts.Add(text);
            queue.Enqueue(ToolUpdate($"t{i}"));
        }

        Assert.True(queue.Spilling);
        Assert.True(queue.WaitForSpillWriterForTest(), queue.DiagnoseForTest());
        var describe = queue.DiagnoseForTest();
        var spillLen = FieldOf(describe, "spillLen=");
        var diskLen = FieldOf(describe, "diskLen=");
        Assert.True(spillLen > 0, describe);
        Assert.True(diskLen > 0, describe);
        Assert.True(spillLen >= diskLen, $"逻辑长度应计入未 flush 的缓冲：{describe}");
        Assert.Equal(spillLen, queue.SpillBytes);

        var drainedTexts = new List<string>(expectedTexts.Count);
        var drainedAll = 0;
        while (queue.TryDequeue(out var update))
        {
            drainedAll++;
            if (update.Kind == GrokUpdateKind.ToolCall) continue;
            drainedTexts.Add(update.Text ?? "");
        }
        Assert.Equal(5000, drainedAll);
        Assert.Equal(expectedTexts, drainedTexts);
        Assert.Equal(0, queue.SpillParseErrors);
        Assert.True(queue.IsEmpty);
        Assert.Equal(0, queue.PendingCount);
        Assert.False(File.Exists(queue.SpillPathForTest));
    }

    [Fact]
    public void R6_Queue_Merge_Order_Metrics()
    {
        using var queue = new PendingUpdateQueue("b2b-r6-merge");
        queue.Enqueue(TextUpdate("a"));
        queue.Enqueue(TextUpdate("b"));
        queue.Enqueue(TextUpdate("c"));
        var countAfterText = queue.Count;
        var merged = queue.TryDequeue(out var item) ? item : null;
        var emptyAfter = queue.IsEmpty && queue.Bytes == 0;
        Assert.True(countAfterText == 1 && merged?.Text == "abc" && emptyAfter,
            $"count={countAfterText} text='{merged?.Text}' empty={emptyAfter}");

        queue.Enqueue(TextUpdate("x"));
        queue.Enqueue(ToolUpdate("read"));
        queue.Enqueue(TextUpdate("y"));
        var seen = new List<string>();
        while (queue.TryDequeue(out var next))
            seen.Add(next.Kind == GrokUpdateKind.ToolCall ? "[tool]" : next.Text ?? "");
        Assert.Equal(["x", "[tool]", "y"], seen);

        using var aged = new PendingUpdateQueue("b2b-r6-aged");
        aged.Enqueue(TextUpdate("wait"));
        Thread.Sleep(60);
        Assert.True(aged.Age.TotalMilliseconds >= 40, $"age={aged.Age.TotalMilliseconds:0}ms");
        Assert.True(aged.Bytes > 0);
    }

    [Fact]
    public void R6_Fault_Write_Keeps_Events()
    {
        using var queue = new PendingUpdateQueue("b2b-r6-fault-write");
        FillToSpill(queue);
        var before = queue.PendingCount;
        queue.FailNextAppendForTest = true;
        queue.Enqueue(TextUpdate("tail:after-write-failure"));
        var afterFail = queue.PendingCount;
        var error = queue.SpillError;
        var seen = Drain(queue, out var synthesized);
        Assert.True(error is not null && afterFail == before + 1 && seen.Count == afterFail
                    && seen[^1] == "tail:after-write-failure" && synthesized == 0,
            $"error='{error}' pending={before}->{afterFail} drained={seen.Count} last='{seen.LastOrDefault()}'");
    }

    [Fact]
    public void R6_Fault_Read_Retries()
    {
        using var queue = new PendingUpdateQueue("b2b-r6-fault-read");
        FillToSpill(queue);
        var pending = queue.PendingCount;
        queue.FailNextReadForTest = true;
        var first = queue.TryDequeue(out _);
        var keptFile = File.Exists(queue.SpillPathForTest);
        var readError = queue.SpillError;
        var drained = Drain(queue, out _);
        Assert.True(!first && keptFile && readError is not null && drained.Count == pending && queue.IsEmpty,
            $"first={first} kept={keptFile} error='{readError}' drained={drained.Count} pending={pending}");
    }

    [Fact]
    public void R6_Fault_Parse_Keeps_Raw()
    {
        using var queue = new PendingUpdateQueue("b2b-r6-fault-parse");
        FillToSpill(queue);
        var pending = queue.PendingCount;
        queue.InjectRawSpillLineForTest("{ this is not json");
        var drained = Drain(queue, out var synthesized);
        var rawKept = drained.Any(t => t.Contains("原文保留", StringComparison.Ordinal));
        Assert.True(queue.SpillParseErrors == 1 && rawKept && synthesized >= 1 && drained.Count == pending + 1,
            $"parseErrors={queue.SpillParseErrors} raw={rawKept} drained={drained.Count} pending={pending}");
    }

    [Fact]
    public void R6_Fault_Partial_Write()
    {
        using var queue = new PendingUpdateQueue("b2b-r6-fault-partial");
        FillToSpill(queue);
        var before = queue.PendingCount;
        queue.PartialNextAppendForTest = true;
        queue.Enqueue(TextUpdate("tail:after-partial"));
        var drained = Drain(queue, out _);
        Assert.True(drained.Count == before + 1 && drained[^1] == "tail:after-partial" && queue.IsEmpty,
            $"pending={before} drained={drained.Count} last='{drained.LastOrDefault()}' " +
            $"empty={queue.IsEmpty} error='{queue.SpillError}'");
    }
}