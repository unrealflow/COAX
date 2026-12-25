using System;
using System.Collections.Generic;
using System.IO;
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
/// B2-C2：C-24 回收单飞 / Reclaiming 门禁 / 回收顺序与 UI 线程写状态与 C-24/C-25 残留验收；
/// C-25 进程内唯一会话键（MemoryGuard / 复核回路 / 复核消息 id）。
/// </summary>
public sealed class B2c2ReclaimTests : IDisposable
{
    private readonly string _root;
    private readonly List<SessionControllerHarness> _harnesses = [];

    public B2c2ReclaimTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-b2c2-reclaim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var harness in _harnesses)
        {
            try { harness.Session.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
        }
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    private SessionControllerHarness NewHarness(string localId = "session-1")
    {
        var harness = new SessionControllerHarness(_root, localId);
        _harnesses.Add(harness);
        return harness;
    }

    private static WorkspaceState NewState(string id) => new()
    {
        Cwd = Path.GetTempPath(),
        WorkspaceId = id,
        Automation = null!,
        Vpn = null!,
    };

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
    public async Task EnforceSessionCap_Concurrent_Calls_Reclaim_Victim_Once()
    {
        var gate = new SemaphoreSlim(1, 1);
        var state = NewState("ws-cap");
        var victim = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-1", Session = null! };
        state.Sessions.Add(victim);
        var reclaims = 0;
        var alive = 1;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Func<int> liveCount = () => Volatile.Read(ref alive);
        Func<bool> hasHeadroom = () => true;
        Func<IEnumerable<(WorkspaceState State, SessionRuntime Runtime)>> liveSessions = () =>
        {
            if (Volatile.Read(ref alive) <= 0)
                return Array.Empty<(WorkspaceState State, SessionRuntime Runtime)>();
            return new[] { (state, victim) };
        };
        Func<WorkspaceState, SessionRuntime, bool> isProtected = (_, _) => false;
        async Task<bool> Reclaim(WorkspaceState _, SessionRuntime runtime)
        {
            Interlocked.Increment(ref reclaims);
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            Assert.True(runtime.TryBeginReclaim());
            Volatile.Write(ref alive, 0);
            runtime.CompleteReclaim();
            return true;
        }

        var first = MainWindowViewModel.EnforceSessionCapCoreAsync(
            gate, cap: 1, TimeSpan.FromMinutes(30), needSlot: true, reservedBytes: 0,
            liveCount, hasHeadroom, liveSessions, isProtected, Reclaim);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = MainWindowViewModel.EnforceSessionCapCoreAsync(
            gate, cap: 1, TimeSpan.FromMinutes(30), needSlot: true, reservedBytes: 0,
            liveCount, hasHeadroom, liveSessions, isProtected, Reclaim);
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref reclaims));

        release.SetResult();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, Volatile.Read(ref reclaims));
        Assert.True(victim.Reclaimed);
        Assert.False(victim.Reclaiming);
    }

    [Fact]
    public async Task EnforceSessionCap_Failed_Reclaim_Stops_After_One_Attempt_And_Releases_Gate()
    {
        var gate = new SemaphoreSlim(1, 1);
        var state = NewState("ws-cap-fail");
        var victim = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-1", Session = null! };
        state.Sessions.Add(victim);
        var attempts = 0;
        Func<int> liveCount = () => 1;
        Func<bool> hasHeadroom = () => true;
        Func<IEnumerable<(WorkspaceState State, SessionRuntime Runtime)>> liveSessions = () =>
            new[] { (state, victim) };
        Func<WorkspaceState, SessionRuntime, bool> isProtected = (_, _) => false;
        Task<bool> Reclaim(WorkspaceState _, SessionRuntime runtime)
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(false);
        }

        var finished = await MainWindowViewModel.EnforceSessionCapCoreAsync(
            gate, cap: 1, TimeSpan.FromMinutes(30), needSlot: true, reservedBytes: 0,
            liveCount, hasHeadroom, liveSessions, isProtected, Reclaim).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(finished);
        Assert.Equal(1, Volatile.Read(ref attempts));
        Assert.True(gate.Wait(0));
        gate.Release();
    }

    [Fact]
    public async Task EnforceSessionCap_Finalized_Failure_Does_Not_Attempt_Next_Candidate()
    {
        // P2-3：拆解后失败已收口为 Reclaimed 时，ReclaimAsync 返回 true（ok || victim.Reclaimed），
        // 不能再打 session.reclaim.skip 去尝试下一个候选。
        var gate = new SemaphoreSlim(1, 1);
        var state = NewState("ws-cap-finalized");
        var victim = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-1", Session = null! };
        var backup = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-2", Session = null! };
        state.Sessions.Add(victim);
        state.Sessions.Add(backup);
        var attempts = new List<string>();
        Func<int> liveCount = () => (victim.Reclaimed ? 0 : 1) + (backup.Reclaimed ? 0 : 1);
        Func<bool> hasHeadroom = () => true;
        Func<IEnumerable<(WorkspaceState State, SessionRuntime Runtime)>> liveSessions = () =>
            liveCount() > 0
                ? new[] { (state, victim), (state, backup) }
                : Array.Empty<(WorkspaceState State, SessionRuntime Runtime)>();
        Func<WorkspaceState, SessionRuntime, bool> isProtected = (_, _) => false;
        Task<bool> Reclaim(WorkspaceState _, SessionRuntime runtime)
        {
            attempts.Add(runtime.LocalId);
            Assert.True(runtime.TryBeginReclaim());
            // 模拟「拆解后失败但 FinalizeFailedReclaim 已完成收口」：ok=false 但 Reclaimed=true。
            runtime.CompleteReclaim();
            return Task.FromResult(MainWindowViewModel.IsReclaimComplete(false, runtime));
        }

        var finished = await MainWindowViewModel.EnforceSessionCapCoreAsync(
            gate, cap: 2, TimeSpan.FromMinutes(30), needSlot: true, reservedBytes: 0,
            liveCount, hasHeadroom, liveSessions, isProtected, Reclaim).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(finished);
        Assert.Equal(["session-1"], attempts);
        Assert.True(victim.Reclaimed);
        Assert.False(backup.Reclaimed);
        Assert.True(gate.Wait(0));
        gate.Release();
    }

    [Fact]
    public async Task Reclaim_Failure_Before_Teardown_Rolls_Back_To_Live()
    {
        var ui = new RecordingUiDispatcher();
        var state = NewState("ws-reclaim-fail-live");
        var victim = new SessionRuntime(ui) { LocalId = "reclaim-fail-live", Session = null! };
        victim.Rows.Add(new AssistantRow("保留行"));

        var ok = await MainWindowViewModel.ReclaimRuntimeAsync(
            victim, state, ui,
            _ => throw new InvalidOperationException("leader close failed"),
            _ => { },
            _ => { });

        Assert.False(ok);
        Assert.False(victim.Reclaiming);
        Assert.False(victim.Reclaimed);
        Assert.NotEqual("Reclaimed", victim.StatusPill);
        Assert.Single(victim.Rows);
    }

    [Fact]
    public async Task Reclaim_Failure_After_Teardown_Completes_As_Reclaimed()
    {
        var ui = new FailingUiDispatcher(alwaysFail: false);
        var state = NewState("ws-reclaim-fail-done");
        var victim = new SessionRuntime(ui) { LocalId = "reclaim-fail-done", Session = null! };
        victim.Rows.Add(new AssistantRow("行"));

        var ok = await MainWindowViewModel.ReclaimRuntimeAsync(
            victim, state, ui,
            _ => Task.CompletedTask,
            _ => { },
            _ => { });

        Assert.False(ok);
        Assert.True(victim.Reclaimed);
        Assert.False(victim.Reclaiming);
        Assert.Equal("Reclaimed", victim.StatusPill);
        Assert.True(victim.PendingUpdatesClosed);
        Assert.Empty(victim.Rows);
    }

    [Fact]
    public async Task Reclaim_Failure_After_Teardown_With_Dead_Ui_Still_Completes()
    {
        var ui = new FailingUiDispatcher(alwaysFail: true);
        var state = NewState("ws-reclaim-fail-dead-ui");
        var victim = new SessionRuntime(ui) { LocalId = "reclaim-fail-dead-ui", Session = null! };
        victim.Rows.Add(new AssistantRow("行"));

        var ok = await MainWindowViewModel.ReclaimRuntimeAsync(
            victim, state, ui,
            _ => Task.CompletedTask,
            _ => { },
            _ => { });

        Assert.False(ok);
        Assert.True(victim.Reclaimed);
        Assert.False(victim.Reclaiming);
        Assert.Equal("Reclaimed", victim.StatusPill);
        Assert.True(victim.PendingUpdatesClosed);
        Assert.Empty(victim.Rows);
    }

    [Fact]
    public async Task Reclaim_Cancels_InFlight_Turn_Before_Stopping()
    {
        var ui = new RecordingUiDispatcher();
        var state = NewState("ws-reclaim-order");
        var victim = new SessionRuntime(ui) { LocalId = "busy-1", Session = null! };
        victim.Busy = true;
        var events = new List<string>();
        var ok = await MainWindowViewModel.ReclaimRuntimeAsync(
            victim, state, ui,
            _ => { events.Add("closeLeader"); return Task.CompletedTask; },
            _ => events.Add("releaseLeader"),
            _ => events.Add("forgetDisplay"),
            _ => { events.Add("cancel"); return Task.CompletedTask; });

        Assert.True(ok);
        Assert.Equal(new[] { "cancel", "closeLeader", "releaseLeader", "forgetDisplay" }, events);
        Assert.True(victim.Reclaimed);
        Assert.False(victim.Reclaiming);
    }

    [Fact]
    public async Task Reclaim_When_Already_Reclaiming_Returns_False_Without_Callbacks()
    {
        var ui = new RecordingUiDispatcher();
        var state = NewState("ws-reclaim-dup");
        var victim = new SessionRuntime(ui) { LocalId = "reclaiming-1", Session = null! };
        Assert.True(victim.TryBeginReclaim());
        var called = 0;
        var ok = await MainWindowViewModel.ReclaimRuntimeAsync(
            victim, state, ui,
            _ => { called++; return Task.CompletedTask; },
            _ => called++,
            _ => called++,
            _ => { called++; return Task.CompletedTask; });

        Assert.False(ok);
        Assert.Equal(0, called);
        Assert.True(victim.Reclaiming);
        Assert.False(victim.Reclaimed);
        victim.CancelReclaim();
        Assert.False(victim.Reclaiming);
    }

    [Fact]
    public async Task Reclaim_Clears_Queue_And_Rows()
    {
        var ui = new RecordingUiDispatcher();
        var state = NewState("ws-reclaim-queue");
        var victim = new SessionRuntime(ui) { LocalId = "reclaim-queue", Session = null! };
        victim.Rows.Add(new UserRow("问题"));
        victim.Rows.Add(new AssistantRow("回答"));
        victim.DisplayRows.Add(victim.Rows[0]);
        victim.DisplayRows.Add(victim.Rows[1]);
        victim.PendingUpdates.Enqueue(GrokUpdate.Parse(new JsonObject
        {
            ["sessionId"] = "sid-reclaim",
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "积压" },
            },
            ["_meta"] = new JsonObject(),
        }));
        Assert.False(victim.PendingUpdates.IsEmpty);
        var agentsBefore = ProcessBudget.Shared.Agents;
        var acquired = ProcessBudget.Shared.TryAcquire(out var lease, reservedBytes: 0);
        Assert.True(acquired);
        victim.ProcessLease = lease;
        var forgotten = 0;

        var ok = await MainWindowViewModel.ReclaimRuntimeAsync(
            victim, state, ui,
            _ => Task.CompletedTask,
            _ => { },
            _ => forgotten++);

        Assert.True(ok);
        Assert.True(victim.PendingUpdatesClosed);
        Assert.True(victim.PendingUpdates.IsEmpty);
        Assert.Empty(victim.Rows);
        Assert.Empty(victim.DisplayRows);
        Assert.Null(victim.ProcessLease);
        Assert.Equal(agentsBefore, ProcessBudget.Shared.Agents);
        Assert.Equal(1, forgotten);
        Assert.True(victim.Reclaimed);
        Assert.False(victim.Reclaiming);
        Assert.Equal("Reclaimed", victim.StatusPill);
        Assert.Equal("idle", victim.StatusState);
    }

    [Fact]
    public async Task Reclaim_State_Writes_Go_Through_Ui_Dispatcher()
    {
        var ui = new ControlledUiDispatcher();
        var state = NewState("ws-reclaim-ui");
        var victim = new SessionRuntime(ui) { LocalId = "reclaim-ui", Session = null! };
        victim.Rows.Add(new AssistantRow("行"));
        var forgetOnUi = false;
        var task = MainWindowViewModel.ReclaimRuntimeAsync(
            victim, state, ui,
            _ => Task.CompletedTask,
            _ => { },
            _ => forgetOnUi = ui.CheckAccess());

        await WaitUntilAsync(() => ui.PendingActions == 1, "第一条 UI 动作入队");
        // 动作执行前行仍保留：释放写入必须在 UI 动作内发生。
        Assert.NotEmpty(victim.Rows);
        await ui.RunNextAsync();
        Assert.Empty(victim.Rows);
        Assert.True(forgetOnUi);

        await WaitUntilAsync(() => ui.PendingActions == 1, "第二条 UI 动作入队");
        Assert.NotEqual("Reclaimed", victim.StatusPill);
        Assert.False(victim.Reclaimed);
        await ui.RunNextAsync();
        Assert.Equal("Reclaimed", victim.StatusPill);
        Assert.True(victim.Reclaimed);
        Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Send_During_Reclaiming_Is_Rejected_Not_Queued()
    {
        var harness = NewHarness();
        harness.State.IsActive = true;
        Assert.True(harness.Runtime.TryBeginReclaim());

        var ok = await harness.Controller.SendAsync("回收期间发送");
        Assert.False(ok);
        Assert.Equal(0, harness.State.QueuedCount);
        Assert.Empty(harness.Runtime.Queue);
        Assert.False(harness.Runtime.Busy);
        Assert.Empty(harness.State.SendBeginTexts);
        Assert.Contains(harness.State.Logs, line => line.Contains("会话正在回收", StringComparison.Ordinal));

        var host = await harness.Controller.SendHostAsync("host", "回收期间宿主回合");
        Assert.False(host.Ok);
        Assert.Equal("会话正在回收", host.Error);
        Assert.Equal(0, harness.State.QueuedCount);
        Assert.Empty(harness.State.SendBeginTexts);
    }

    [Fact]
    public void Activate_During_Reclaiming_Does_Not_Rehydrate()
    {
        var runtime = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-1", Session = null! };
        Assert.True(MainWindowViewModel.CanActivateSession(runtime));
        Assert.False(MainWindowViewModel.CanRehydrateSession(runtime));

        Assert.True(runtime.TryBeginReclaim());
        Assert.True(runtime.Reclaiming);
        Assert.False(MainWindowViewModel.CanActivateSession(runtime));
        Assert.False(MainWindowViewModel.CanRehydrateSession(runtime));

        runtime.CompleteReclaim();
        Assert.False(runtime.Reclaiming);
        Assert.True(runtime.Reclaimed);
        Assert.True(MainWindowViewModel.CanActivateSession(runtime));
        Assert.True(MainWindowViewModel.CanRehydrateSession(runtime));

        runtime.Rehydrating = true;
        Assert.False(MainWindowViewModel.CanRehydrateSession(runtime));
    }

    [Fact]
    public void MemoryGuard_Session_Keys_Are_Isolated_Across_Workspaces()
    {
        var wsA = NewState("ws-memory-a");
        var wsB = NewState("ws-memory-b");
        var rtA = new SessionRuntime(new RecordingUiDispatcher())
        {
            LocalId = "session-1",
            Session = null!,
            Workspace = wsA,
        };
        var rtB = new SessionRuntime(new RecordingUiDispatcher())
        {
            LocalId = "session-1",
            Session = null!,
            Workspace = wsB,
        };
        Assert.Equal("session-1", rtA.LocalId);
        Assert.Equal("session-1", rtB.LocalId);
        Assert.NotEqual(rtA.SessionKey, rtB.SessionKey);
        Assert.DoesNotContain(':', rtA.SessionKey);
        Assert.DoesNotContain(':', rtB.SessionKey);

        var before = MemoryGuard.PendingSessionCount;
        try
        {
            MemoryGuard.RequestFinishCollect(rtA.SessionKey);
            Assert.Equal(before + 1, MemoryGuard.PendingSessionCount);
            MemoryGuard.CancelFinishCollect(rtB.SessionKey);
            Assert.Equal(before + 1, MemoryGuard.PendingSessionCount);
            MemoryGuard.RequestFinishCollect(rtB.SessionKey);
            Assert.Equal(before + 2, MemoryGuard.PendingSessionCount);
            MemoryGuard.CancelFinishCollect(rtA.SessionKey);
            Assert.Equal(before + 1, MemoryGuard.PendingSessionCount);
            MemoryGuard.CancelFinishCollect(rtB.SessionKey);
            Assert.Equal(before, MemoryGuard.PendingSessionCount);
        }
        finally
        {
            MemoryGuard.CancelFinishCollect(rtA.SessionKey);
            MemoryGuard.CancelFinishCollect(rtB.SessionKey);
        }
    }

    [Fact]
    public void Review_Abort_Hits_Only_Target_Session_With_Same_LocalId()
    {
        var workers = new WorkerPool(new WorkerPoolOptions { Cwd = _root, Enabled = true });
        var log = new List<string>();
        var service = new ReviewLoopService(workers.ToReviewOps(), action => action(),
            (message, _) => log.Add(message), _root, _root, () => null);
        var owner = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-1", Session = null! };
        var other = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-1", Session = null! };
        Assert.Equal("session-1", owner.LocalId);
        Assert.NotEqual(owner.SessionKey, other.SessionKey);
        var target = new ReviewTarget(owner.SessionKey, 3,
            () => new ReviewSnapshot("(transcript)", "目标"),
            () => "目标",
            _ => Task.CompletedTask,
            LegacyKey: owner.LocalId);
        Assert.True(service.Arm(target));
        Assert.True(service.Active);
        Assert.True(service.WantsTurnEnd(owner.SessionKey, 4));
        Assert.False(service.WantsTurnEnd(other.SessionKey, 4));

        service.AbortIfSession(other.SessionKey, "无关会话");
        Assert.True(service.Active);
        Assert.False(service.ClearGoalIfSession(other.SessionKey, "无关会话"));
        Assert.True(service.Active);

        Assert.True(service.ClearGoalIfSession(owner.SessionKey, "目标关闭"));
        Assert.False(service.Active);
        service.Stop("done");
    }

    [Fact]
    public void ReviewMessageIds_SessionOf_RoundTrips_New_Key()
    {
        var owner = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-1", Session = null! };
        var other = new SessionRuntime(new RecordingUiDispatcher()) { LocalId = "session-1", Session = null! };
        Assert.NotEqual(owner.SessionKey, other.SessionKey);
        Assert.DoesNotContain(':', owner.SessionKey);

        Assert.Equal(owner.SessionKey, ReviewMessageIds.SessionOf(ReviewMessageIds.ForUser(owner.SessionKey, 7)));
        Assert.Equal(owner.SessionKey, ReviewMessageIds.SessionOf(ReviewMessageIds.ForHost(owner.SessionKey, 3)));
        Assert.Equal(other.SessionKey, ReviewMessageIds.SessionOf(ReviewMessageIds.ForUser(other.SessionKey, 7)));
        Assert.Null(ReviewMessageIds.SessionOf("u:legacy:session-1:7"));
        Assert.Null(ReviewMessageIds.SessionOf("u::7"));
    }

    private sealed class SessionControllerHarness
    {
        public SessionControllerHarness(string root, string localId)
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

    /// <summary>故障注入 UI 调度器：InvokeAsync(Action) 首次（或始终）失败，模拟窗口关闭后调度器不可用。</summary>
    private sealed class FailingUiDispatcher : IUiDispatcher
    {
        private readonly bool _alwaysFail;
        private int _invocations;

        public FailingUiDispatcher(bool alwaysFail) => _alwaysFail = alwaysFail;

        public bool CheckAccess() => true;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) => action();

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            if (_alwaysFail || Interlocked.Increment(ref _invocations) == 1)
                return Task.FromException(new InvalidOperationException("ui closed"));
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

    /// <summary>受控 UI 调度器：InvokeAsync(Action) 排队，由测试逐条执行并检查写入时机。</summary>
    private sealed class ControlledUiDispatcher : IUiDispatcher
    {
        private readonly object _gate = new();
        private readonly Queue<(Action Action, TaskCompletionSource Tcs)> _actions = new();
        private readonly AsyncLocal<bool> _inUi = new();

        public int PendingActions
        {
            get { lock (_gate) return _actions.Count; }
        }

        public bool CheckAccess() => _inUi.Value;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            lock (_gate)
                _actions.Enqueue((action, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        }

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _actions.Enqueue((action, tcs));
            return tcs.Task;
        }

        public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            var previous = _inUi.Value;
            _inUi.Value = true;
            try { return action(); }
            finally { _inUi.Value = previous; }
        }

        public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            Task.FromResult(action());

        public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            action();

        public async Task RunNextAsync()
        {
            (Action Action, TaskCompletionSource Tcs) item;
            lock (_gate)
            {
                if (_actions.Count == 0) throw new InvalidOperationException("没有等待的 UI 动作");
                item = _actions.Dequeue();
            }
            await Task.Yield();
            var previous = _inUi.Value;
            _inUi.Value = true;
            try { item.Action(); }
            finally
            {
                _inUi.Value = previous;
                item.Tcs.TrySetResult();
            }
        }
    }
}
