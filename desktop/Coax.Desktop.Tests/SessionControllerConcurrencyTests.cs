using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// C-16 / C-17：回合槽原子占用、排空单飞与失败保留队首、队列 / 绑定写入回 UI 线程、
/// 自动继续链内持槽与链尾排空、取消 / 外部释放槽。
/// </summary>
public sealed class SessionControllerConcurrencyTests : IDisposable
{
    private readonly string _root;
    private readonly List<Harness> _harnesses = [];

    public SessionControllerConcurrencyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-controller-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var harness in _harnesses)
        {
            try { harness.Session.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
        }
        try { System.IO.Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    private Harness NewHarness(string localId = "s1")
    {
        var harness = new Harness(_root, localId);
        _harnesses.Add(harness);
        return harness;
    }

    private static GrokPromptResult PromptDone(string? stopReason = "end_turn") =>
        new(stopReason, "sid", null, null, null, null, new JsonObject());

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("等待超时：" + what);
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Concurrent_SendAsync_Only_One_Enters_Prompt_And_Rest_Queue()
    {
        var h = NewHarness();
        var gate = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Runtime.PromptOverride = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return gate.Task;
        };

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 20)
            .Select(i => Task.Run(async () =>
            {
                await barrier.Task;
                await h.Controller.SendAsync("m" + i);
            }))
            .ToArray();
        barrier.SetResult();

        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => h.State.QueuedCount == 19, "其余 19 条入队");

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(19, h.State.QueuedCount);
        Assert.Equal(19, h.State.QueueCount(h.Runtime));

        gate.SetResult(PromptDone());
        await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.False(h.Runtime.Busy);
        Assert.Equal(1, h.State.TurnIdleCount);
        Assert.Equal(19, h.State.QueueCount(h.Runtime));
    }

    [Fact]
    public async Task Concurrent_DrainQueue_SingleFlight_Sends_Head_Once()
    {
        var h = NewHarness();
        h.State.IsActive = true;
        h.Runtime.Queue.Add(new QueuedMessage("q1"));
        h.Runtime.Queue.Add(new QueuedMessage("q2"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<string>();
        var active = 0;
        var maxActive = 0;
        h.State.SendQueuedHandler = async (_, message) =>
        {
            lock (sent)
            {
                sent.Add(message.Text);
                active++;
                maxActive = Math.Max(maxActive, active);
            }
            try
            {
                await gate.Task;
            }
            finally
            {
                lock (sent) active--;
            }
            return true;
        };

        var first = h.Controller.DrainQueueAsync();
        await WaitUntilAsync(() => h.State.SendQueuedCalls == 1, "首次发送进入");
        var second = h.Controller.DrainQueueAsync();
        Assert.True(second.IsCompleted);

        gate.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(1, maxActive);
        Assert.Equal(new[] { "q1", "q2" }, sent);
        Assert.Equal(2, h.State.SendQueuedCalls);
        Assert.Equal(0, h.State.QueueCount(h.Runtime));
        Assert.Equal(2, h.State.RefreshQueuedCount);
        Assert.All(h.State.RefreshQueuedOnUi, onUi => Assert.True(onUi));
    }

    [Fact]
    public async Task DrainQueue_Failure_Keeps_Head_Logs_And_Can_Retry()
    {
        var h = NewHarness();
        h.Runtime.Queue.Add(new QueuedMessage("q1"));
        h.Runtime.Queue.Add(new QueuedMessage("q2"));
        var attempt = 0;
        var sent = new List<string>();
        h.State.SendQueuedHandler = (_, message) =>
        {
            if (Interlocked.Increment(ref attempt) == 1)
                return Task.FromException<bool>(new InvalidOperationException("boom"));
            sent.Add(message.Text);
            return Task.FromResult(true);
        };

        await h.Controller.DrainQueueAsync();

        Assert.Equal(1, attempt);
        Assert.Equal(2, h.State.QueueCount(h.Runtime));
        Assert.Equal("q1", h.Runtime.Queue[0].Text);
        Assert.Equal("q2", h.Runtime.Queue[1].Text);
        Assert.Contains(h.State.Logs, line => line.Contains("[queue]", StringComparison.Ordinal) &&
                                             line.Contains("boom", StringComparison.Ordinal));

        await h.Controller.DrainQueueAsync();
        Assert.Equal(new[] { "q1", "q2" }, sent);
        Assert.Equal(0, h.State.QueueCount(h.Runtime));
    }

    [Fact]
    public async Task DrainQueue_TwoMessages_Second_OnSendBegin_And_Binding_Writes_Run_On_UiThread()
    {
        var h = NewHarness();
        h.State.IsActive = true;
        h.Runtime.Queue.Add(new QueuedMessage("q1"));
        h.Runtime.Queue.Add(new QueuedMessage("q2"));
        h.Runtime.PromptOverride = (_, _) => Task.FromResult(PromptDone());
        h.State.SendQueuedHandler = (runtime, message) =>
            h.Controller.SendAsync(message.Text, images: message.Images,
                revisionEligible: message.RevisionEligible, reviewChain: message.ReviewChain);

        await h.Controller.DrainQueueAsync();

        Assert.Equal(new[] { "q1", "q2" }, h.State.SendBeginTexts);
        Assert.Equal(2, h.State.SendBeginOnUi.Count);
        Assert.All(h.State.SendBeginOnUi, onUi => Assert.True(onUi));
        Assert.Equal(2, h.State.PrimaryCompletedCount);
        Assert.All(h.State.PrimaryCompletedOnUi, onUi => Assert.True(onUi));
        Assert.Equal(0, h.State.QueueCount(h.Runtime));
        Assert.True(h.Ui.InvokeCount > 0);
    }

    [Fact]
    public async Task SendHostAsync_Shares_Turn_Slot_With_SendAsync()
    {
        var h = NewHarness();
        var firstGate = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostGate = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Runtime.PromptOverride = (_, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                started.TrySetResult();
                return firstGate.Task;
            }
            if (n == 2)
            {
                hostStarted.TrySetResult();
                return hostGate.Task;
            }
            return Task.FromResult(PromptDone());
        };

        var userTask = h.Controller.SendAsync("user turn");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var busy = await h.Controller.SendHostAsync("host", "host turn");
        Assert.False(busy.Ok);
        Assert.Equal("PRIMARY_BUSY", busy.Error);
        Assert.Equal(1, Volatile.Read(ref calls));

        firstGate.SetResult(PromptDone());
        await userTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(h.Runtime.Busy);

        var hostTask = h.Controller.SendHostAsync("host", "host turn");
        await hostStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // 宿主回合占用槽期间，用户发送进入队列。
        var queued = h.Controller.SendAsync("queued during host");
        Assert.True(queued.IsCompleted);
        Assert.Equal(1, h.State.QueuedCount);
        Assert.Equal("queued during host", h.State.QueuedTexts[0]);

        hostGate.SetResult(PromptDone());
        var result = await hostTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(result.Ok, result.Error);
        Assert.False(h.Runtime.Busy);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task AutoContinue_Chain_Holds_Slot_Until_End_Then_Drains()
    {
        var h = NewHarness();
        h.State.AutoContinueEnabled = true;
        var decisions = 0;
        var busyAtDecision = new List<bool>();
        var events = new List<string>();
        h.State.DecideAutoContinueHandler = (runtime, _, _) =>
        {
            lock (events) events.Add("decide");
            busyAtDecision.Add(runtime.Busy);
            decisions++;
            if (decisions == 1)
            {
                // 链内发送应进入队列（槽仍被续跑链持有）。
                var late = runtime.Controller!.SendAsync("late");
                Assert.True(late.IsCompleted);
                return new AutoContinueDecision(true, "continue prompt", "test");
            }
            return new AutoContinueDecision(false, null, "done");
        };
        h.State.OnTurnIdleAction = runtime =>
        {
            lock (events) events.Add("idle");
            h.State.LastIdleDrainTask = runtime.Controller!.DrainQueueAsync();
        };
        h.Runtime.PromptOverride = (blocks, _) =>
        {
            var text = blocks.FirstOrDefault()?["text"]?.GetValue<string>() ?? "";
            lock (events) events.Add("prompt:" + text);
            return Task.FromResult(PromptDone());
        };

        await h.Controller.SendAsync("start");
        if (h.State.LastIdleDrainTask is { } drain)
            await drain.WaitAsync(TimeSpan.FromSeconds(3));

        // 链内两回合 + 排空后的 "late" 回合都应在持有槽时决策。
        Assert.Equal(3, busyAtDecision.Count);
        Assert.All(busyAtDecision, busy => Assert.True(busy));
        Assert.Equal(1, h.State.QueuedCount);
        Assert.Equal("late", h.State.QueuedTexts[0]);
        Assert.Equal(new[] { "start", "continue prompt", "late" }, h.State.SendBeginTexts);
        Assert.Contains("prompt:late", events);
        Assert.True(events.IndexOf("idle") < events.IndexOf("prompt:late"));
        Assert.False(h.Runtime.Busy);
        Assert.Equal(0, h.State.QueueCount(h.Runtime));
    }

    [Fact]
    public async Task AutoContinue_Decision_Uses_Full_Turn_Buffer()
    {
        var h = NewHarness();
        h.State.AutoContinueEnabled = true;
        string? seen = null;
        h.State.DecideAutoContinueHandler = (_, _, text) =>
        {
            seen = text;
            return new AutoContinueDecision(false, null, "done");
        };
        h.Runtime.PromptOverride = (_, _) =>
        {
            // 长回合：TurnAssistant 持有全文，TurnAssistantText 只是 ≤64 000 字符的落盘近似值。
            h.Runtime.TurnAssistant.Append(new string('x', 70_000));
            h.Runtime.TurnAssistant.Append("serialization error: unknown variant network_error");
            return Task.FromResult(PromptDone());
        };

        await h.Controller.SendAsync("long");

        Assert.NotNull(seen);
        Assert.Equal(70_000 + "serialization error: unknown variant network_error".Length, seen!.Length);
        Assert.EndsWith("network_error", seen);
    }

    [Fact]
    public async Task External_Busy_Release_Frees_Turn_Slot()
    {
        var h = NewHarness();
        var gate1 = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Runtime.PromptOverride = (_, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                firstStarted.TrySetResult();
                return gate1.Task;
            }
            secondStarted.TrySetResult();
            return gate2.Task;
        };

        var first = h.Controller.SendAsync("first");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(h.Runtime.Busy);

        // 进程退出 / 重连放弃等外部写点直接释放槽（同一状态）。
        h.Runtime.Busy = false;
        var second = h.Controller.SendAsync("second");
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, Volatile.Read(ref calls));

        gate1.SetResult(PromptDone());
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        // 旧回合释放令牌已失效：不得清掉后继回合占用的槽。
        Assert.True(h.Runtime.Busy);

        gate2.SetResult(PromptDone());
        await second.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(h.Runtime.Busy);
    }

    [Fact]
    public async Task External_Busy_SameValue_And_Surface_Capture_Do_Not_Invalidate_Turn_Slot()
    {
        var h = NewHarness();
        var gate = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Runtime.PromptOverride = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return gate.Task;
        };

        var turn = h.Controller.SendAsync("first");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(h.Runtime.Busy);

        // 切表面快照回写（Busy=false）与同值 Busy=true 均不得让在途回合令牌失效。
        SuperSurfaceRouting.Capture(h.Runtime, new SurfaceSnapshot(
            "草稿", true, "工作中", "工作中", "running", "", false, "会话", null));
        h.Runtime.Busy = true;
        Assert.True(h.Runtime.Busy);

        gate.SetResult(PromptDone());
        Assert.True(await turn.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(h.Runtime.Busy);

        // 槽已正常释放：下一条消息立即进入新回合，不被永久卡在队列里。
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runtime.PromptOverride = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            secondStarted.TrySetResult();
            return Task.FromResult(PromptDone());
        };
        var second = h.Controller.SendAsync("second");
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.False(h.Runtime.Busy);
    }

    [Fact]
    public async Task SendHostAsync_Drain_After_Turn_End_Keeps_New_Turn_Slot()
    {
        var h = NewHarness();
        h.State.IsActive = true;
        h.Runtime.Queue.Add(new QueuedMessage("queued after host"));
        var newTurnGate = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Runtime.PromptOverride = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult(PromptDone());
            newTurnStarted.TrySetResult();
            return newTurnGate.Task;
        };
        // 宿主回合结束时 OnTurnIdle 触发排空；排空把排队消息开成新回合并停在 PromptOverride 上。
        h.State.OnTurnIdleAction = runtime =>
        {
            h.State.LastIdleDrainTask = runtime.Controller!.DrainQueueAsync();
        };
        h.State.SendQueuedHandler = (_, message) =>
            h.Controller.SendAsync(message.Text, images: message.Images,
                revisionEligible: message.RevisionEligible, reviewChain: message.ReviewChain, alreadyQueued: true);

        var result = await h.Controller.SendHostAsync("host", "host turn");
        await newTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, Volatile.Read(ref calls));
        // SendHostAsync 外层 finally 不得清掉排空开启的新回合回合槽。
        Assert.True(h.Runtime.Busy);

        newTurnGate.SetResult(PromptDone());
        await WaitUntilAsync(() => !h.Runtime.Busy && h.State.QueueCount(h.Runtime) == 0, "新回合收尾并出队");
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Cancelled_Prompt_Releases_Slot_And_Triggers_OnTurnFailed()
    {
        var h = NewHarness();
        var calls = 0;
        h.Runtime.PromptOverride = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return Task.FromException<GrokPromptResult>(new OperationCanceledException("canceled"));
            return Task.FromResult(PromptDone());
        };

        await h.Controller.SendAsync("cancel me");

        Assert.False(h.Runtime.Busy);
        Assert.Equal(1, h.State.TurnFailedCount);
        var ended = Assert.Single(h.State.TurnEndedInfos);
        Assert.Equal(TurnOutcomeKind.Cancelled, ended.Kind);
        Assert.Equal(1, h.State.TurnIdleCount);

        await h.Controller.SendAsync("again");
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.False(h.Runtime.Busy);
    }

    [Fact]
    public async Task Chain_Exception_Escape_Releases_Slot_And_Refreshes_Busy_State()
    {
        var h = NewHarness();
        h.State.ThrowOnRefreshBilling = true;
        var calls = 0;
        h.Runtime.PromptOverride = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(PromptDone());
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Controller.SendAsync("boom"));

        // 链在收尾异常提前退出（chainEnded=false）：槽已释放，并通知宿主按 Busy 收口忙碌态。
        Assert.False(h.Runtime.Busy);
        Assert.Equal(0, h.State.TurnIdleCount);
        Assert.NotEmpty(h.State.BusyRefreshObserved);
        Assert.False(h.State.BusyRefreshObserved[^1]);

        // 槽已释放，下一条消息能立即开新回合。
        h.State.ThrowOnRefreshBilling = false;
        await h.Controller.SendAsync("again");
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.False(h.Runtime.Busy);
    }

    [Fact]
    public async Task SendWithResult_Distinguishes_Sent_Queued_Rejected_And_Consumed()
    {
        var h = NewHarness("send-result");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runtime.PromptOverride = async (_, _) =>
        {
            started.TrySetResult();
            return await gate.Task.ConfigureAwait(false);
        };

        var sentTask = h.Controller.SendWithResultAsync("first");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(h.Runtime.Busy);

        Assert.Equal(SendDispatchResult.Queued, await h.Controller.SendWithResultAsync("busy"));
        Assert.Equal(SendDispatchResult.Rejected,
            await h.Controller.SendWithResultAsync("auto", autoContinue: true));
        Assert.Equal(SendDispatchResult.RejectedConsumed, await h.Controller.SendWithResultAsync(""));

        gate.SetResult(PromptDone());
        Assert.Equal(SendDispatchResult.Sent, await sentTask.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Send_Result_ImageBudget_RejectsConsumed_And_Bool_Compatibility()
    {
        var h = NewHarness("send-img");
        h.Runtime.PromptOverride = (_, _) => Task.FromResult(PromptDone());
        var half = (int)(SessionController.MaxTotalImageBytes / 2);
        var images = new List<ImageAttachment>
        {
            new("a.png", "image/png", "", half + 1),
            new("b.png", "image/png", "", half + 1),
        };

        Assert.Equal(SendDispatchResult.RejectedConsumed,
            await h.Controller.SendWithResultAsync("imgs", images: images));
        Assert.Equal(1, h.State.RejectedImages);
        Assert.Empty(h.State.SendBeginTexts);
        Assert.True(await h.Controller.SendAsync("imgs", images: images));
        Assert.True(await h.Controller.SendAsync(""));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<GrokPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runtime.PromptOverride = async (_, _) =>
        {
            started.TrySetResult();
            return await gate.Task.ConfigureAwait(false);
        };
        var first = h.Controller.SendAsync("run");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(await h.Controller.SendAsync("again", alreadyQueued: true));
        Assert.Equal(0, h.State.QueuedCount);
        gate.SetResult(PromptDone());
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task SendCoreAsync_Echo_Baseline_Prompt_Order()
    {
        var h = NewHarness();
        h.Runtime.PromptOverride = (_, _) =>
        {
            h.State.RecordCall("prompt");
            return Task.FromResult(PromptDone());
        };

        Assert.True(await h.Controller.SendAsync("hello").WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(new[] { "send-begin", "baseline", "prompt" }, h.State.CallOrder);
        Assert.False(h.Runtime.Busy);
    }

    [Fact]
    public async Task SendCoreAsync_OnSendBegin_Throws_Logs_And_Continues_Baseline_And_Prompt()
    {
        var h = NewHarness();
        h.State.ThrowOnSendBegin = true;
        h.Runtime.PromptOverride = (_, _) =>
        {
            h.State.RecordCall("prompt");
            return Task.FromResult(PromptDone());
        };

        Assert.True(await h.Controller.SendAsync("hello").WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(new[] { "send-begin", "baseline", "prompt" }, h.State.CallOrder);
        Assert.Contains(h.State.Logs, line => line.Contains("发送回显失败", StringComparison.Ordinal) &&
                                              line.Contains("echo boom", StringComparison.Ordinal));
        Assert.Equal(1, h.State.TurnIdleCount);
        Assert.False(h.Runtime.Busy);
    }

    [Fact]
    public async Task SendCoreAsync_Baseline_Throws_Fails_Turn_And_Idles()
    {
        var h = NewHarness();
        h.State.ThrowOnCaptureBaseline = true;
        var prompted = false;
        h.Runtime.PromptOverride = (_, _) =>
        {
            prompted = true;
            return Task.FromResult(PromptDone());
        };

        Assert.True(await h.Controller.SendAsync("hello").WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.False(prompted);
        Assert.Equal(1, h.State.TurnFailedCount);
        Assert.Equal(1, h.State.TurnIdleCount);
        Assert.Equal(new[] { "send-begin", "baseline" }, h.State.CallOrder);
        Assert.Contains(h.State.TurnEndedInfos, info => info.Kind == TurnOutcomeKind.Failed);
        Assert.False(h.Runtime.Busy);
    }

    [Fact]
    public async Task SendCoreAsync_OnSendBegin_Cancel_Rethrows_And_Releases_Slot()
    {
        var h = NewHarness();
        h.State.CancelOnSendBegin = true;

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => h.Controller.SendAsync("hello").WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(new[] { "send-begin" }, h.State.CallOrder);
        Assert.False(h.Runtime.Busy);
    }

    [Fact]
    public async Task SendCoreAsync_Baseline_Cancel_Rethrows_And_Releases_Slot()
    {
        var h = NewHarness();
        h.State.CancelOnCaptureBaseline = true;
        var prompted = false;
        h.Runtime.PromptOverride = (_, _) =>
        {
            prompted = true;
            return Task.FromResult(PromptDone());
        };

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => h.Controller.SendAsync("hello").WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.False(prompted);
        Assert.Equal(new[] { "send-begin", "baseline" }, h.State.CallOrder);
        Assert.Equal(0, h.State.TurnFailedCount);
        Assert.Empty(h.State.TurnEndedInfos);
        Assert.False(h.Runtime.ReviewChainPending);
        Assert.False(h.Runtime.Busy);
    }

    // ───────────────────────────── 测试夹具 ─────────────────────────────

    private sealed class Harness
    {
        public Harness(string root, string localId)
        {
            State = new RecordingHostState { Ui = Ui, Dispatcher = Ui };
            var proxy = DispatchProxy.Create<ISessionControllerHost, RecordingHostProxy>();
            Host = (RecordingHostProxy)(object)proxy;
            Host.State = State;
            Session = new GrokSession(new GrokSessionOptions
            {
                Cwd = root,
                LeaderEnabled = false,
                FsBridgeEnabled = false,
                TerminalBridgeEnabled = false,
            });
            Runtime = new SessionRuntime(Ui)
            {
                LocalId = localId,
                Session = Session,
            };
            Controller = new SessionController(Runtime, proxy, Ui);
            Runtime.Controller = Controller;
            State.Controller = Controller;
            State.Runtime = Runtime;
        }

        public RecordingUiDispatcher Ui { get; } = new();
        public RecordingHostState State { get; }
        public RecordingHostProxy Host { get; }
        public GrokSession Session { get; }
        public SessionRuntime Runtime { get; }
        public SessionController Controller { get; }
    }
}

/// <summary>模拟单 UI 线程：所有 Invoke / Post 串行执行，执行期间 <see cref="CheckAccess"/> 为真。</summary>
public sealed class RecordingUiDispatcher : IUiDispatcher
{
    private readonly object _gate = new();
    private readonly AsyncLocal<bool> _inUi = new();
    private int _invokeCount;

    public int InvokeCount => Volatile.Read(ref _invokeCount);

    public bool CheckAccess() => _inUi.Value;

    public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) => RunOnUi(action);

    private void RunOnUi(Action action)
    {
        var previous = _inUi.Value;
        lock (_gate)
        {
            _inUi.Value = true;
            Interlocked.Increment(ref _invokeCount);
            try { action(); }
            finally { _inUi.Value = previous; }
        }
    }

    public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        RunOnUi(action);
        return Task.CompletedTask;
    }

    public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        Task task;
        var previous = _inUi.Value;
        lock (_gate)
        {
            _inUi.Value = true;
            Interlocked.Increment(ref _invokeCount);
            try { task = action(); }
            finally { _inUi.Value = previous; }
        }
        return task;
    }

    public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        T result;
        var previous = _inUi.Value;
        lock (_gate)
        {
            _inUi.Value = true;
            Interlocked.Increment(ref _invokeCount);
            try { result = action(); }
            finally { _inUi.Value = previous; }
        }
        return Task.FromResult(result);
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        Task<T> task;
        var previous = _inUi.Value;
        lock (_gate)
        {
            _inUi.Value = true;
            Interlocked.Increment(ref _invokeCount);
            try { task = action(); }
            finally { _inUi.Value = previous; }
        }
        return task;
    }
}

/// <summary>控制器宿主代理的共享状态（DispatchProxy 实例方法被代理后只留这个状态对象）。</summary>
public sealed class RecordingHostState
{
    private readonly object _gate = new();

    public IUiDispatcher Ui { get; set; } = new RecordingUiDispatcher();
    public RecordingUiDispatcher? Dispatcher { get; set; }
    public SessionController? Controller { get; set; }
    public SessionRuntime? Runtime { get; set; }

    public bool AutoContinueEnabled { get; set; }
    public bool IsActive { get; set; }
    public int QueuedCount { get; private set; }
    public List<string> QueuedTexts { get; } = [];
    public List<string> SendBeginTexts { get; } = [];
    public List<bool> SendBeginOnUi { get; } = [];
    public int PrimaryCompletedCount { get; private set; }
    public List<bool> PrimaryCompletedOnUi { get; } = [];
    public int TurnFailedCount { get; private set; }
    public List<TurnEndedInfo> TurnEndedInfos { get; } = [];
    public int TurnIdleCount { get; private set; }
    public int SendQueuedCalls { get; private set; }
    public int RejectedImages { get; private set; }
    public int RefreshQueuedCount { get; private set; }
    public List<bool> RefreshQueuedOnUi { get; } = [];
    public List<bool> BusyRefreshObserved { get; } = [];
    public List<string> Logs { get; } = [];

    public bool ThrowOnRefreshBilling { get; set; }
    public bool ThrowOnSendBegin { get; set; }
    public bool ThrowOnCaptureBaseline { get; set; }
    public bool CancelOnCaptureBaseline { get; set; }
    public bool CancelOnSendBegin { get; set; }
    public List<string> CallOrder { get; } = [];

    public Func<SessionRuntime, string?, string?, AutoContinueDecision>? DecideAutoContinueHandler { get; set; }
    public Action<SessionRuntime>? OnTurnIdleAction { get; set; }
    public Func<SessionRuntime, QueuedMessage, Task<bool>>? SendQueuedHandler { get; set; }
    public Task? LastIdleDrainTask { get; set; }

    public void AddLog(string line)
    {
        lock (_gate) Logs.Add(line);
    }

    public void RecordCall(string name)
    {
        lock (_gate) CallOrder.Add(name);
    }

    public void RecordQueued(string text)
    {
        lock (_gate)
        {
            QueuedCount++;
            QueuedTexts.Add(text);
        }
    }

    public void RecordSendBegin(string text, bool onUi)
    {
        lock (_gate)
        {
            SendBeginTexts.Add(text);
            SendBeginOnUi.Add(onUi);
        }
    }

    public void RecordPrimaryCompleted(bool onUi)
    {
        lock (_gate)
        {
            PrimaryCompletedCount++;
            PrimaryCompletedOnUi.Add(onUi);
        }
    }

    public void RecordTurnFailed()
    {
        lock (_gate) TurnFailedCount++;
    }

    public void RecordTurnEnded(TurnEndedInfo info)
    {
        lock (_gate) TurnEndedInfos.Add(info);
    }

    public void RecordTurnIdle()
    {
        lock (_gate) TurnIdleCount++;
    }

    public void RecordBusyRefresh(bool busy)
    {
        lock (_gate) BusyRefreshObserved.Add(busy);
    }

    public void RecordSendQueued()
    {
        lock (_gate) SendQueuedCalls++;
    }

    public void RecordImagesRejected()
    {
        lock (_gate) RejectedImages++;
    }

    public void RecordRefreshQueued(bool onUi)
    {
        lock (_gate)
        {
            RefreshQueuedCount++;
            RefreshQueuedOnUi.Add(onUi);
        }
    }

    public int QueueCount(SessionRuntime runtime)
    {
        var count = 0;
        Ui.Post(() => count = runtime.Queue.Count);
        return count;
    }
}

/// <summary>把控制器发送 / 排空路径触达的成员转发到 <see cref="RecordingHostState"/>。</summary>
public class RecordingHostProxy : DispatchProxy
{
    public RecordingHostState State { get; set; } = new();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod?.Name;
        var state = State;
        switch (name)
        {
            case "get_AutoContinueEnabled":
                return state.AutoContinueEnabled;
            case "get_IsActive":
                return state.IsActive;
            case "IsActive":
                return state.IsActive;
            case "get_AgentText":
                return "";
            case "get_Workspace":
            case "get_CurrentAgentPreset":
                return null;
            case "CaptureTurnBaselineAsync":
                state.RecordCall("baseline");
                if (state.ThrowOnCaptureBaseline)
                    return Task.FromException(new InvalidOperationException("baseline boom"));
                if (state.CancelOnCaptureBaseline)
                    return Task.FromException(new OperationCanceledException("baseline cancel"));
                return Task.CompletedTask;
            case "ApplySessionReadyAsync":
            case "DetachFailedRuntimeAsync":
            case "RestoreReclaimedRuntimeAsync":
            case "RetireReplacedRuntimeAsync":
            case "RefreshHistoryIfOpenAsync":
            case "ApplyLoadCompletedAsync":
            case "ApplyLoadFailedAsync":
            case "EnsureServicesAsync":
            case "EnforceSessionCapAsync":
                if (targetMethod?.ReturnType == typeof(Task<bool>)) return Task.FromResult(false);
                return Task.CompletedTask;
            case "OnSendBegin":
                state.RecordCall("send-begin");
                if (args is { Length: >= 2 } && args[1] is string sendText)
                    state.RecordSendBegin(sendText, state.Ui.CheckAccess());
                if (state.CancelOnSendBegin) throw new OperationCanceledException("echo cancel");
                if (state.ThrowOnSendBegin) throw new InvalidOperationException("echo boom");
                return null;
            case "OnMessageQueued":
                if (args is { Length: >= 2 } && args[0] is SessionRuntime queuedRuntime &&
                    args[1] is string queuedText)
                {
                    state.RecordQueued(queuedText);
                    var eligible = args.Length > 3 && args[3] is bool rev && rev;
                    var review = args.Length > 4 && args[4] is bool rc && rc;
                    var images = args.Length > 2 && args[2] is IReadOnlyList<ImageAttachment> imgs
                        ? imgs
                        : [];
                    state.Ui.Post(() => queuedRuntime.Queue.Add(new QueuedMessage(queuedText)
                    {
                        Images = images,
                        RevisionEligible = eligible,
                        ReviewChain = review,
                    }));
                }
                return null;
            case "OnImagesRejected":
                state.RecordImagesRejected();
                return null;
            case "OnTurnCompleted":
                if (args is { Length: >= 1 } && args[0] is SessionRuntime completedRuntime)
                {
                    state.Ui.Post(() => completedRuntime.AssistantRow ??= new AssistantRow("reply"));
                }
                return null;
            case "DecideAutoContinue":
                if (args is { Length: >= 3 } && args[0] is SessionRuntime decisionRuntime)
                {
                    var handler = state.DecideAutoContinueHandler;
                    return handler is null
                        ? new AutoContinueDecision(false, null, "off")
                        : handler(decisionRuntime, args[1] as string, args[2] as string ?? "");
                }
                return new AutoContinueDecision(false, null, "off");
            case "LogAutoContinue":
            case "LogAutoContinueAttempt":
                return null;
            case "OnTurnFailed":
                state.RecordTurnFailed();
                return null;
            case "OnTurnEnded":
                if (args is { Length: >= 4 } && args[3] is TurnEndedInfo info)
                    state.RecordTurnEnded(info);
                return null;
            case "RefreshBillingAsync":
                return state.ThrowOnRefreshBilling
                    ? Task.FromException(new InvalidOperationException("billing boom"))
                    : Task.CompletedTask;
            case "OnTurnIdle":
                state.RecordTurnIdle();
                if (args is { Length: >= 1 } && args[0] is SessionRuntime idleRuntime)
                    state.OnTurnIdleAction?.Invoke(idleRuntime);
                return null;
            case "OnTurnBusyChanged":
                if (args is { Length: >= 1 } && args[0] is SessionRuntime busyRuntime)
                    state.RecordBusyRefresh(busyRuntime.Busy);
                return null;
            case "OnPrimaryTurnCompleted":
                state.RecordPrimaryCompleted(state.Ui.CheckAccess());
                return null;
            case "PostAgentLog":
                if (args is { Length: >= 1 } && args[0] is string logLine)
                    state.AddLog(logLine);
                return null;
            case "SendQueuedAsync":
                if (args is { Length: >= 2 } && args[0] is SessionRuntime sendRuntime &&
                    args[1] is QueuedMessage message)
                {
                    state.RecordSendQueued();
                    var handler = state.SendQueuedHandler;
                    if (handler is not null) return handler(sendRuntime, message);
                    return state.Controller is { } controller
                        ? controller.SendAsync(message.Text, images: message.Images,
                            revisionEligible: message.RevisionEligible, reviewChain: message.ReviewChain,
                            alreadyQueued: true)
                        : Task.FromResult(true);
                }
                return Task.FromResult(true);
            case "RefreshQueued":
                state.RecordRefreshQueued(state.Ui.CheckAccess());
                return null;
            case "Get":
                return null;
        }
        var returnType = targetMethod?.ReturnType;
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType == typeof(void)) return null;
        if (returnType == typeof(bool)) return false;
        if (returnType == typeof(int)) return 0;
        if (returnType == typeof(long)) return 0L;
        if (returnType == typeof(string)) return "";
        if (returnType is { IsGenericType: true } && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = returnType.GetGenericArguments()[0];
            var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner);
            return fromResult.Invoke(null, [inner.IsValueType ? Activator.CreateInstance(inner) : null]);
        }
        return returnType is not null && returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}
