using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-6 C-18 / C-19：UI 排空路径不同步读盘、无溢出不开 FileStream、溢出读写并发保序、
/// Dispose 唤醒背压等待者、ClearAndClose 封口删文件、SessionRuntime 结束封口队列。
/// </summary>
public sealed class B2cPendingQueueTests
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

    private static void FillNearHardLimit(PendingUpdateQueue queue, string chunk)
    {
        while (queue.Bytes + queue.SpillBytes < PendingUpdateQueue.HardLimitBytes - 220_000)
        {
            queue.Enqueue(TextUpdate($"pre-{chunk}"));
            queue.Enqueue(ToolUpdate($"t{queue.PendingCount}"));
        }
    }

    [Fact]
    public void Ui_Dequeue_Does_Not_Open_FileStream_Without_Spill()
    {
        using var queue = new PendingUpdateQueue("b2c-no-spill");
        for (var i = 0; i < 50; i++)
        {
            queue.Enqueue(TextUpdate($"t{i}"));
            queue.Enqueue(ToolUpdate($"call{i}"));
        }
        var drained = 0;
        while (queue.TryDequeueReady(out _)) drained++;
        Assert.Equal(100, drained);
        Assert.True(queue.IsEmpty);
        Assert.Equal(0, queue.SpillFileOpenCountForTest);
        Assert.Equal(0, queue.SyncSpillReadCountForTest);
        Assert.Equal(0, queue.BackgroundSpillReadCountForTest);
        Assert.False(File.Exists(queue.SpillPathForTest));
    }

    [Fact]
    public async Task Ui_Dequeue_Never_Sync_Reads_Spill_And_Background_Prefetch_Drains_In_Order()
    {
        using var queue = new PendingUpdateQueue("b2c-ui-drain");
        FillToSpill(queue);
        Assert.True(queue.Spilling);
        Assert.True(queue.WaitForSpillWriterForTest(), queue.DiagnoseForTest());
        var pending = queue.PendingCount;
        Assert.True(pending > 0);

        var textIndexes = new List<int>();
        var drained = 0;
        var deadline = Environment.TickCount64 + 15_000;
        while (Environment.TickCount64 < deadline)
        {
            while (queue.TryDequeueReady(out var update))
            {
                drained++;
                if (update.Kind == GrokUpdateKind.ToolCall) continue;
                var text = update.Text ?? "";
                var colon = text.IndexOf(':');
                textIndexes.Add(colon > 0 && int.TryParse(text[..colon], out var n) ? n : -1);
            }
            if (queue.IsEmpty && drained >= pending) break;
            await Task.Delay(2);
        }

        Assert.Equal(pending, drained);
        Assert.True(queue.IsEmpty, queue.DiagnoseForTest());
        Assert.Equal(0, queue.SyncSpillReadCountForTest);
        Assert.True(queue.BackgroundSpillReadCountForTest > 0, queue.DiagnoseForTest());
        Assert.True(queue.SpillFileOpenCountForTest > 0);
        Assert.Equal(Enumerable.Range(0, textIndexes.Count), textIndexes);
        Assert.False(File.Exists(queue.SpillPathForTest));
    }

    [Fact]
    public void Dispose_Unblocks_Backpressure_Waiter_Immediately()
    {
        var queue = new PendingUpdateQueue("b2c-dispose-wake");
        try
        {
            FillToSpill(queue);
            var chunk = new string('y', 100_000);
            FillNearHardLimit(queue, chunk);
            var started = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                started.Set();
                // 这里会撞硬上限进入背压等待（最长 250 ms）；Dispose 必须把它立即唤醒。
                queue.Enqueue(TextUpdate($"over-{chunk}"));
            }) { IsBackground = true };
            thread.Start();
            Assert.True(started.Wait(2000));
            Thread.Sleep(60);
            var sw = Stopwatch.StartNew();
            queue.Dispose();
            Assert.True(thread.Join(3000), "阻塞中的 Enqueue 未被 Dispose 唤醒");
            sw.Stop();
            Assert.True(sw.Elapsed.TotalMilliseconds < 1500, $"wake elapsed={sw.Elapsed.TotalMilliseconds:0}ms");
            Assert.Equal(0, queue.Stalls);
            Assert.False(queue.TryDequeue(out _));
            Assert.Equal(0, queue.PendingCount);
            queue.Enqueue(TextUpdate("after-dispose"));
            Assert.False(queue.TryDequeueReady(out _));
        }
        finally
        {
            queue.Dispose();
        }
    }

    [Fact]
    public void ClearAndClose_Deletes_Spill_And_Drops_Later_Operations()
    {
        var queue = new PendingUpdateQueue("b2c-clear-close");
        FillToSpill(queue);
        Assert.True(queue.WaitForSpillWriterForTest(), queue.DiagnoseForTest());
        var spillPath = queue.SpillPathForTest;
        Assert.True(File.Exists(spillPath));

        queue.ClearAndClose();
        Assert.False(File.Exists(spillPath));
        Assert.True(queue.IsEmpty);
        Assert.Equal(0, queue.PendingCount);
        queue.Enqueue(TextUpdate("ignored"));
        Assert.False(queue.TryDequeue(out _));
        Assert.False(queue.TryDequeueReady(out _));
        Assert.True(queue.IsEmpty);
        Assert.Equal(0, queue.PendingCount);
        queue.Dispose();
    }

    [Fact]
    public void SessionRuntime_ClosePendingUpdates_Drops_Enqueue_And_Dequeue_Returns_False()
    {
        var runtime = new SessionRuntime { LocalId = "b2c-runtime" };
        runtime.PendingUpdates.Enqueue(TextUpdate("first"));
        runtime.ClosePendingUpdates();
        Assert.True(runtime.PendingUpdatesClosed);
        runtime.PendingUpdates.Enqueue(TextUpdate("ignored"));
        Assert.False(runtime.PendingUpdates.TryDequeue(out _));
        Assert.False(runtime.PendingUpdates.TryDequeueReady(out _));
        Assert.True(runtime.PendingUpdates.IsEmpty);
        Assert.Equal(0, runtime.PendingUpdates.PendingCount);
    }

    [Fact]
    public async Task Concurrent_Write_And_Ui_Read_Preserve_Order()
    {
        using var queue = new PendingUpdateQueue("b2c-concurrent");
        const int pairs = 120;
        var chunk = new string('z', 100_000);
        var producer = Task.Run(() =>
        {
            for (var i = 0; i < pairs; i++)
            {
                queue.Enqueue(TextUpdate($"{i}:{chunk}"));
                queue.Enqueue(ToolUpdate($"c{i}"));
            }
        });

        var textIndexes = new List<int>();
        var tools = 0;
        var deadline = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < deadline)
        {
            while (queue.TryDequeueReady(out var update))
            {
                if (update.Kind == GrokUpdateKind.ToolCall) { tools++; continue; }
                var text = update.Text ?? "";
                var colon = text.IndexOf(':');
                textIndexes.Add(colon > 0 && int.TryParse(text[..colon], out var n) ? n : -1);
            }
            if (producer.IsCompleted && queue.IsEmpty && textIndexes.Count >= pairs) break;
            await Task.Delay(2);
        }
        await producer.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(pairs, textIndexes.Count);
        Assert.Equal(pairs, tools);
        Assert.Equal(Enumerable.Range(0, pairs), textIndexes);
        Assert.True(queue.IsEmpty, queue.DiagnoseForTest());
        Assert.Equal(0, queue.SyncSpillReadCountForTest);
    }

    [Fact]
    public void ClearAndClose_Closes_And_Deletes_Spill_Outside_Gate()
    {
        using var queue = new PendingUpdateQueue("b2c-close-outside-gate");
        FillToSpill(queue);
        Assert.True(queue.WaitForSpillWriterForTest(), queue.DiagnoseForTest());
        var spillPath = queue.SpillPathForTest;
        Assert.True(File.Exists(spillPath));
        var probes = 0;
        var gateHeld = false;
        queue.SpillCloseIoProbeForTest = () =>
        {
            probes++;
            gateHeld |= queue.GateEnteredForTest;
        };
        queue.ClearAndClose();
        queue.SpillCloseIoProbeForTest = null;
        Assert.Equal(1, probes);
        Assert.False(gateHeld, "ClearAndClose 的溢出文件关闭 / 删除仍在 _gate 内执行");
        Assert.False(File.Exists(spillPath));
    }

    [Fact]
    public void Clear_Runs_Spill_Close_Outside_Gate_And_Queue_Remains_Usable()
    {
        using var queue = new PendingUpdateQueue("b2c-clear-outside-gate");
        FillToSpill(queue);
        Assert.True(queue.WaitForSpillWriterForTest(), queue.DiagnoseForTest());
        var spillPath = queue.SpillPathForTest;
        Assert.True(File.Exists(spillPath));
        var probes = 0;
        var gateHeld = false;
        queue.SpillCloseIoProbeForTest = () =>
        {
            probes++;
            gateHeld |= queue.GateEnteredForTest;
        };
        queue.Clear();
        queue.SpillCloseIoProbeForTest = null;
        Assert.Equal(1, probes);
        Assert.False(gateHeld, "Clear 的溢出文件关闭 / 删除仍在 _gate 内执行");
        Assert.False(File.Exists(spillPath));
        Assert.True(queue.IsEmpty);
        queue.Enqueue(TextUpdate("after-clear"));
        Assert.True(queue.TryDequeue(out var update));
        Assert.Equal("after-clear", update.Text);
    }
}
