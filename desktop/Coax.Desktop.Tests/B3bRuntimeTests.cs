using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>B3-B（C-27 / C-28）：延迟工作取消、压缩退避重试、额度校验、任务跟踪与工作区收尾。</summary>
public sealed class B3bRuntimeTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception) { /* 测试清理 */ }
        }
    }

    private string NewDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException(what);
    }

    private static SessionController NewController(IUiDispatcher ui, SessionRuntime runtime)
    {
        var proxy = DispatchProxy.Create<ISessionControllerHost, RecordingHostProxy>();
        var host = (RecordingHostProxy)(object)proxy;
        host.State = new RecordingHostState { Ui = ui };
        var controller = new SessionController(runtime, proxy, ui);
        runtime.Controller = controller;
        return controller;
    }

    [Fact]
    public async Task Deferred_Stream_Flush_Is_Cancelled_After_Close()
    {
        var ui = new QueueUiDispatcher();
        var runtime = new SessionRuntime(ui) { LocalId = "defer-flush", Session = null! };
        var controller = NewController(ui, runtime);

        controller.FlushStreamingRowsThrottledForTest();
        controller.FlushStreamingRowsThrottledForTest();
        Assert.True(controller.StreamFlushPendingForTest);

        runtime.ClosePendingUpdates();
        await WaitUntilAsync(() => !controller.StreamFlushPendingForTest, "stream flush latch reset");

        Assert.Equal(0, ui.PostCount);
    }

    [Fact]
    public async Task ScheduleFlushRetry_Cancel_Resets_Latch()
    {
        var ui = new QueueUiDispatcher();
        var runtime = new SessionRuntime(ui) { LocalId = "defer-retry", Session = null! };
        var controller = NewController(ui, runtime);

        controller.ScheduleFlushRetryForTest();
        Assert.True(controller.FlushRetryPendingForTest);

        runtime.ClosePendingUpdates();
        await WaitUntilAsync(() => !controller.FlushRetryPendingForTest, "flush retry latch reset");

        Assert.Equal(0, ui.PostCount);
    }

    [Fact]
    public async Task WaitForUserTurn_Completes_Null_After_Close()
    {
        var ui = new QueueUiDispatcher();
        var runtime = new SessionRuntime(ui) { LocalId = "defer-wait", Session = null! };
        var controller = NewController(ui, runtime);

        var wait = controller.WaitForUserTurnAsync(0, 60_000);
        runtime.ClosePendingUpdates();

        var result = await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(result);
    }

    [Fact]
    public async Task Compaction_Advances_LastTurns_Only_After_Success()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "compact-ok",
            Session = null!,
        };
        var calls = 0;
        runtime.CompactOverrideForTest = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(GrokCompactOutcome.Compacted);
        };

        runtime.SetCompactionStateForTest(turns: 2, summary: "compacted");
        runtime.RequestAgentCompactionForTest();
        await WaitUntilAsync(() => runtime.LastCompactionTurnsForTest == 2, "compaction success advances turns");
        Assert.Equal(1, calls);
        Assert.Equal(0, runtime.CompactionFailuresForTest);

        // 同一份摘要不重复发送。
        runtime.SetCompactionStateForTest(turns: 2, summary: "compacted");
        runtime.RequestAgentCompactionForTest();
        await Task.Delay(40);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Compaction_Failure_Backs_Off_And_Logs()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "compact-fail",
            Session = null!,
        };
        var attempts = 0;
        runtime.CompactOverrideForTest = (_, _) =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(GrokCompactOutcome.Failed);
        };

        runtime.SetCompactionStateForTest(turns: 4, summary: "summary");
        runtime.RequestAgentCompactionForTest();
        await WaitUntilAsync(() => runtime.CompactionFailuresForTest == 1, "first compaction failure");
        Assert.Equal(0, runtime.LastCompactionTurnsForTest);
        Assert.InRange(runtime.CompactionRetryAtForTest - Environment.TickCount64, 0, 31_000);
        Assert.Contains("compaction.retry", runtime.LastCompactionTraceForTest, StringComparison.Ordinal);
        Assert.Contains("fails=1", runtime.LastCompactionTraceForTest, StringComparison.Ordinal);

        // 退避窗口内再次触发不发请求。
        runtime.SetCompactionStateForTest(turns: 4, summary: "summary");
        runtime.RequestAgentCompactionForTest();
        await Task.Delay(40);
        Assert.Equal(1, attempts);

        // 清除退避后再次失败：退避增长到 60 秒。
        runtime.SetCompactionStateForTest(turns: 4, summary: "summary");
        runtime.ClearCompactionRetryForTest();
        var beforeSecond = Environment.TickCount64;
        runtime.RequestAgentCompactionForTest();
        await WaitUntilAsync(() => runtime.CompactionFailuresForTest == 2, "second compaction failure");
        Assert.InRange(runtime.CompactionRetryAtForTest - beforeSecond, 55_000, 65_000);
        Assert.Contains("next=60000ms", runtime.LastCompactionTraceForTest, StringComparison.Ordinal);

        // 成功后清零失败计数与退避。
        runtime.CompactOverrideForTest = (_, _) => Task.FromResult(GrokCompactOutcome.Compacted);
        runtime.SetCompactionStateForTest(turns: 4, summary: "summary");
        runtime.ClearCompactionRetryForTest();
        runtime.RequestAgentCompactionForTest();
        await WaitUntilAsync(() => runtime.LastCompactionTurnsForTest == 4, "compaction success");
        Assert.Equal(0, runtime.CompactionFailuresForTest);
        Assert.Equal(0, runtime.CompactionRetryAtForTest);
    }

    [Fact]
    public async Task Compaction_Unsupported_Is_Terminal_And_Does_Not_Retry()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "compact-unsupported",
            Session = null!,
        };
        var calls = 0;
        runtime.CompactOverrideForTest = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(GrokCompactOutcome.Unsupported);
        };

        runtime.SetCompactionStateForTest(turns: 3, summary: "summary");
        runtime.RequestAgentCompactionForTest();
        await WaitUntilAsync(() => runtime.CompactionUnsupportedForTest, "unsupported marks terminal");
        Assert.Equal(0, runtime.CompactionFailuresForTest);
        Assert.Equal(0, runtime.CompactionRetryAtForTest);
        Assert.Contains("compaction.unsupported", runtime.LastCompactionTraceForTest, StringComparison.Ordinal);

        // 新轮数也不再重试：终态对整个会话生效。
        runtime.SetCompactionStateForTest(turns: 5, summary: "summary-2");
        runtime.RequestAgentCompactionForTest();
        await Task.Delay(40);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Dropped_Flush_Resets_Scheduled_Latch_And_Allows_Reschedule()
    {
        var ui = new QueueUiDispatcher();
        var runtime = new SessionRuntime(ui) { LocalId = "flush-drop", Session = null! };
        var controller = NewController(ui, runtime);
        var previous = UiWorkScheduler.Ui;
        try
        {
            UiWorkScheduler.Ui = new UiWorkScheduler(new QueueUiDispatcher());
            for (var i = 0; i < UiWorkScheduler.BackgroundCapacity; i++)
                UiWorkScheduler.Ui.Post(UiWorkTier.Background, () => true);
            controller.ScheduleFlushForTest();
            Assert.True(controller.FlushScheduledForTest);

            // 队列满载后继续入队，flush 项作为队首被容量上限丢弃；门闩必须由 onDropped 复位。
            for (var i = 0; i < UiWorkScheduler.BackgroundCapacity; i++)
                UiWorkScheduler.Ui.Post(UiWorkTier.Background, () => true);
            Assert.False(controller.FlushScheduledForTest);

            // 复位后下一次排期必须能重新进入，不再永久卡在门闩上。
            controller.ScheduleFlushForTest();
            Assert.True(controller.FlushScheduledForTest);
        }
        finally
        {
            runtime.ClosePendingUpdates();
            UiWorkScheduler.Ui = previous;
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Billing_Refresh_Of_Stale_Session_Does_Not_Overwrite_Quota()
    {
        var options = new GrokSessionOptions
        {
            Cwd = Path.GetTempPath(),
            LeaderEnabled = false,
            FsBridgeEnabled = false,
            TerminalBridgeEnabled = false,
        };
        var sessionA = new GrokSession(options);
        var sessionB = new GrokSession(options);
        try
        {
            var runtimeA = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "bill-a",
                Session = sessionA,
            };
            var runtimeB = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "bill-b",
                Session = sessionB,
            };

            Assert.True(MainWindowViewModel.ShouldApplyBilling(runtimeA, sessionA));
            Assert.False(MainWindowViewModel.ShouldApplyBilling(runtimeA, sessionB));
            Assert.True(MainWindowViewModel.ShouldApplyBilling(runtimeB, sessionB));
            Assert.False(MainWindowViewModel.ShouldApplyBilling(null, sessionA));
        }
        finally
        {
            try { await sessionA.DisposeAsync(); } catch (Exception) { /* 测试清理 */ }
            try { await sessionB.DisposeAsync(); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public async Task Automation_Turn_Task_Fault_Is_Logged_And_Observed()
    {
        Exception? logged = null;
        var tracker = new AutomationTaskTracker(ex => logged = ex, shutdownWait: TimeSpan.FromMilliseconds(60));

        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.Track(faulted.Task);
        Assert.Equal(1, tracker.Count);
        faulted.SetException(new InvalidOperationException("boom"));
        await WaitUntilAsync(() => tracker.Count == 0, "tracker removes faulted task");
        Assert.IsType<InvalidOperationException>(logged);
        await tracker.WaitForIdleAsync();

        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.Track(hanging.Task);
        var sw = Stopwatch.StartNew();
        await tracker.WaitForIdleAsync();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1500, $"wait took {sw.ElapsedMilliseconds}ms");
        hanging.SetResult();
        await WaitUntilAsync(() => tracker.Count == 0, "tracker removes completed task");
    }

    private WorkspaceRuntime NewWorkspaceRuntime(string cwd, Action<Action>? post = null)
    {
        var state = new WorkspaceState
        {
            Cwd = cwd,
            WorkspaceId = "ws-b3b",
            Automation = new AutomationService(cwd),
            Vpn = new VpnService(cwd),
        };
        return new WorkspaceRuntime(new WorkspaceRuntimeOptions
        {
            Cwd = cwd,
            WorkspaceId = "ws-b3b",
            Session = () => null,
            Post = post ?? (_ => { }),
            Log = (_, _) => { },
            McpServersForRole = _ => null,
            AskUser = (_, _) => Task.FromResult(new JsonObject()),
            AppSnapshot = () => new JsonObject(),
            ChangeSnapshot = _ => Task.FromResult(new JsonObject()),
            State = state,
            WorkersEnabled = false,
            TerminalSnapshotEnabled = false,
        });
    }

    [Fact]
    public async Task Ctor_Git_Probe_Task_Ends_After_DisposeAsync()
    {
        var cwd = NewDir("coax-b3b-ws");
        var posts = 0;
        var runtime = NewWorkspaceRuntime(cwd, action =>
        {
            Interlocked.Increment(ref posts);
            action();
        });

        await runtime.DisposeAsync();
        Assert.True(runtime.GitProbeTaskForTest.IsCompleted);
        Assert.True(runtime.IsShutdownDisposedForTest);
        var after = Volatile.Read(ref posts);
        await Task.Delay(60);
        Assert.Equal(after, Volatile.Read(ref posts));
    }

    [Fact]
    public async Task ReadOnUiAsync_Post_Throws_Returns_Faulted_Not_Hanging()
    {
        var cwd = NewDir("coax-b3b-ws");
        var runtime = NewWorkspaceRuntime(cwd);
        try
        {
            var task = runtime.ReadOnUiForTest(
                _ => throw new InvalidOperationException("post boom"),
                () => new JsonObject(),
                CancellationToken.None);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => task.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("post boom", ex.Message);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReadOnUiAsync_Cancelled_Request_Settles_As_Canceled()
    {
        var cwd = NewDir("coax-b3b-ws");
        var runtime = NewWorkspaceRuntime(cwd);
        try
        {
            using var cts = new CancellationTokenSource();
            var task = runtime.ReadOnUiForTest(_ => { }, () => new JsonObject(), cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => task.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_Disposes_Shutdown_Cts_And_Is_Idempotent()
    {
        for (var i = 0; i < 3; i++)
        {
            var cwd = NewDir("coax-b3b-ws");
            var runtime = NewWorkspaceRuntime(cwd);
            await runtime.DisposeAsync();
            Assert.True(runtime.IsShutdownDisposedForTest);
            await runtime.DisposeAsync();
            Assert.True(runtime.IsShutdownDisposedForTest);
        }
    }

    private sealed class QueueUiDispatcher : IUiDispatcher
    {
        private int _postCount;

        public int PostCount => Volatile.Read(ref _postCount);

        public bool CheckAccess() => true;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            Interlocked.Increment(ref _postCount);

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            action();

        public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            Task.FromResult(action());

        public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            action();
    }
}
