using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;

namespace Coax.Desktop.Services.Todo;

/// <summary>调度器阶段（设计文档 §7.3）。</summary>
public enum TodoAutopilotPhase
{
    Disabled,
    WaitingForIdle,
    WaitingForWorkspace,
    Running,
    FinishingThenYield,
    Paused,
    Idle,
    FollowOtherInstance,
}

public sealed record TodoAutopilotSnapshot(
    TodoAutopilotPhase Phase,
    string Reason,
    string? CurrentTodoId,
    int CurrentAttempt,
    DateTimeOffset? NextCheckAtUtc,
    double IdleSeconds,
    string? LastError,
    string InstanceId,
    int ShiftCompleted,
    int ShiftLimit);

/// <summary>创建专用会话的请求（宿主负责落到与手动新建完全相同的路径）。</summary>
public sealed record TodoSessionRequest(string Title, string? LoadSessionId, string? AgentPreset, string? Model);

/// <summary>宿主返回的会话身份：LocalId 用于回合寻址，GrokSessionId 用于跨重启恢复。</summary>
public sealed record TodoCreatedSession(string LocalId, string? GrokSessionId);

/// <summary>TODO 专用宿主桥凭据（B1-3 / S-09）：URL 与进程内 todo token，仅注入 TODO 会话环境变量。</summary>
public sealed record TodoBridgeCredential(string Url, string Token);

public sealed record TodoTurnOutcome(bool Ok, bool Cancelled, string? Error, string? Text)
{
    /// <summary>会话自身在跑别的回合（SendHostAsync 返回 PRIMARY_BUSY）：按让位处理，不算失败。</summary>
    public bool Busy { get; init; }

    public static TodoTurnOutcome Fail(string error) => new(false, false, error, null);
}

public sealed record TodoGitState(bool Available, string Head, string Branch, int ChangedFiles, string Porcelain);

public sealed record TodoNotification(string Title, string Detail, bool Attention, string? TodoId);

/// <summary>
/// 调度器的宿主端口：会话创建 / 回合发送 / 忙闲闸门 / Git 快照 / 通知。
/// 调度逻辑只依赖这一组方法，单测用假实现即可覆盖全部判定。
/// </summary>
public interface ITodoAutopilotHost
{
    string WorkspaceLabel { get; }
    string WorkspaceId { get; }

    /// <summary>工作区是否有别的执行体在跑（会话回合 / worker / 工作流 / 编排 / 复核）。</summary>
    Task<(bool Busy, string Reason)> WorkspaceBusy(string? exceptLocalSessionId);

    /// <summary>指定会话自己是否有在途回合。</summary>
    Task<bool> IsSessionBusy(string localSessionId);

    Task<TodoCreatedSession?> CreateSessionAsync(TodoSessionRequest request, CancellationToken ct);

    Task<TodoTurnOutcome> SendTurnAsync(string localSessionId, string label, string prompt, CancellationToken ct);

    Task CancelTurnAsync(string localSessionId);

    Task SetSessionModelAsync(string localSessionId, string model, CancellationToken ct);

    Task<TodoGitState> CaptureGitAsync(CancellationToken ct);

    /// <summary>
    /// TODO 专用宿主桥凭据（B1-3 / S-09）：桥已启动时返回 URL 与 todo token；不可用时返回 null，
    /// 提示词退回「只用 MCP 工具」。默认 null 便于测试替身只覆写需要的端口。
    /// </summary>
    TodoBridgeCredential? BridgeCredential() => null;

    void Notify(TodoNotification notification);

    void Log(string message, string category);
}

/// <summary>可注入时钟：调度器里不直接调静态时间，「30 分钟」的断言才能自动化。</summary>
public interface ITodoClock
{
    DateTimeOffset UtcNow { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
}

public sealed class TodoClock : ITodoClock
{
    public static TodoClock Shared { get; } = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
}

/// <summary>
/// 工作区 TODO 自动驾驶（设计文档 §7）：一条串行调度循环，认领 → 建专用会话 → 发 Kickoff →
/// 等回合结束 → agent 通过宿主工具桥的 HTTP 入口自报 → 宿主复核 → 续跑或下一项。
/// </summary>
public sealed class TodoAutopilot : IAsyncDisposable
{
    private const int MaxLoopIterationsPerTick = 12;
    private const int MaxSessionStartFailures = 5;
    private static readonly TimeSpan SessionRetryBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LeaseHeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GitSnapshotTtl = TimeSpan.FromSeconds(15);

    private readonly string _cwd;
    private readonly TodoStore _store;
    private readonly IUserActivityProbe _probe;
    private readonly ITodoAutopilotHost _host;
    private readonly ITodoClock _clock;
    private readonly Func<TodoSettings> _settings;
    private readonly TodoEvidenceVerifier _verifier;
    private readonly string _instanceId = "autopilot-" + Guid.NewGuid().ToString("N")[..10];
    private readonly Dictionary<string, DateTimeOffset> _retryAfter = new(StringComparer.Ordinal);
    private string? _sessionFailTodoId;
    private int _sessionFailStreak;

    private readonly object _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _loop;
    private bool _leaseOwned;
    private bool _shutdownTimedOut;
    private bool _shutdownDisposed;
    private DateTimeOffset? _lastHeartbeatAt;
    private string? _lastHeartbeatState;
    private TodoGitState? _lastGit;
    private DateTimeOffset _lastGitAt;
    private bool _lastGitStale;
    private bool _disposed;
    private int _leaseHeartbeatCalls;

    /// <summary>测试 / 诊断：DisposeAsync 等待在途回合收尾的上限（默认 15 秒）。</summary>
    internal int ShutdownWaitMs { get; set; } = 15_000;

    /// <summary>测试 / 诊断：实际调用 <see cref="TodoStore.HeartbeatLease"/> 的次数（内存节流后）。</summary>
    internal int LeaseHeartbeatCallsForTest => Volatile.Read(ref _leaseHeartbeatCalls);

    private TodoAutopilotPhase _phase = TodoAutopilotPhase.Disabled;
    private string _reason = "Not started";
    private string? _lastError;
    private DateTimeOffset? _nextCheckAt;
    private double _idleSeconds;
    private string? _activeTodoId;
    private int _activeAttempt;

    private CancellationTokenSource? _turnCts;
    private bool _pauseByUser;
    private bool _interruptRequested;
    private bool _yieldAfterCurrent;
    private bool _manualTakeover;
    /// <summary>用户点「启动」指定的条目：优先于队列顺序；自动驾驶关闭时只跑这一条。</summary>
    private string? _manualStartTodoId;
    private bool _shiftExhausted;
    private int _shiftCompleted;
    private DateTimeOffset? _shiftStartedAt;

    private int _noProgressStreak;
    private string? _pendingRejection;

    /// <summary>快照变化（面板重绘 / 探针读取）。在调度线程触发，订阅方自行封送 UI。</summary>
    public event Action? Changed;

    public TodoAutopilot(string cwd, TodoStore store, IUserActivityProbe probe, ITodoAutopilotHost host,
        Func<TodoSettings>? settings = null, ITodoClock? clock = null)
    {
        _cwd = cwd;
        _store = store;
        _probe = probe;
        _host = host;
        _clock = clock ?? TodoClock.Shared;
        _settings = settings ?? TodoPolicy.Read;
        _verifier = new TodoEvidenceVerifier(cwd, _settings, message => _host.Log(message, "todo"));
    }

    public string InstanceId => _instanceId;

    // ───────────────────────────── 生命周期 ─────────────────────────────

    /// <summary>首次打开面板或 enabled=true 时启动；重复调用无副作用。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null || _disposed) return;
            _loop = Task.Run(() => LoopAsync(_shutdown.Token), CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            if (_shutdownTimedOut) TryFinishTimedOutShutdown();
            return;
        }
        _disposed = true;
        try { _shutdown.Cancel(); } catch (Exception) { /* 已关停 */ }
        var loop = _loop;
        var timedOut = false;
        if (loop is not null)
        {
            try
            {
                var done = await Task.WhenAny(loop, Task.Delay(ShutdownWaitMs)).ConfigureAwait(false);
                timedOut = done != loop;
                if (!timedOut) await loop.ConfigureAwait(false);
            }
            catch (Exception) { /* 退出期竞态 */ }
        }
        if (timedOut)
        {
            // 回合仍在执行 / 写盘：不提前释放租约，让陈旧窗口自然过期，避免另一实例并发接管。
            // CTS 仍被在途回合持有，这里不 Dispose；二次调用时若循环已收尾再补释放。
            _shutdownTimedOut = true;
            StartTrace.Mark($"todo.autopilot.shutdown-timeout wait={ShutdownWaitMs}ms");
            _host.Log("[todo] 关停等待超时，租约保留至陈旧窗口过期", "todo");
            return;
        }
        CompleteShutdown();
    }

    private void TryFinishTimedOutShutdown()
    {
        if (_loop is { IsCompleted: true })
        {
            _shutdownTimedOut = false;
            CompleteShutdown();
        }
        else
        {
            StartTrace.Mark("todo.autopilot.shutdown-still-running");
        }
    }

    private void CompleteShutdown()
    {
        if (_leaseOwned)
        {
            _leaseOwned = false;
            _store.ReleaseLease(_instanceId);
        }
        if (_shutdownDisposed) return;
        _shutdownDisposed = true;
        try { _shutdown.Dispose(); } catch (Exception) { /* 已释放 */ }
    }

    /// <summary>手动命令：忽略 idle 条件认领下一项（仍遵守互斥与回合上限）。</summary>
    public void TakeoverNow()
    {
        lock (_gate)
        {
            _manualTakeover = true;
            _manualStartTodoId = null;
            _pauseByUser = false;
            _reason = "Take-over requested";
        }
        Start();
        Raise();
    }

    /// <summary>
    /// 手动启动指定条目：跳过空闲阈值与队列顺序，优先执行这一条；自动驾驶关闭时只跑这一条，
    /// 结束后回到关闭状态。仍遵守工作区互斥、脏工作区闸门与回合上限。
    /// </summary>
    /// <returns>请求被拒绝时的提示；已受理返回 null。</returns>
    public async Task<string?> StartTodoAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "缺少 TODO id";
        TodoItem? item = null;
        string? error = null;
        // 队列读 / 回队写都在后台线程：页面命令从 UI 线程发起，不能在这里等文件锁。
        await Task.Run(() =>
        {
            try { item = _store.Get(id); }
            catch (Exception ex) { error = "读取队列失败：" + ex.Message; return; }
            if (item is null) { error = "条目不存在"; return; }
            if (item.Status is TodoStatus.Blocked or TodoStatus.Failed or TodoStatus.Cancelled
                or TodoStatus.Review)
            {
                // 直接启动需处理的条目 / 待验证条目：先回队列，再按指定条目认领。
                if (!_store.Requeue(id, out var requeueError))
                {
                    error = requeueError ?? "重新入队失败";
                    return;
                }
                item = _store.Get(id);
            }
        }).ConfigureAwait(true);
        if (error is not null) return error;
        if (item is null) return "条目不存在";
        if (item.Status == TodoStatus.Running) return "This item is running";
        if (item.Status == TodoStatus.Done) return "This item is done; click Retry before starting";
        lock (_gate)
        {
            _manualStartTodoId = id;
            _manualTakeover = true;
            _pauseByUser = false;
            _interruptRequested = false;
            _reason = "Start requested · " + item.ShortId;
        }
        Start();
        Raise();
        return null;
    }

    public void Pause()
    {
        lock (_gate)
        {
            _pauseByUser = true;
            _interruptRequested = false;
            _manualStartTodoId = null;
            _phase = TodoAutopilotPhase.Paused;
            _reason = "Paused (manual)";
        }
        Raise();
    }

    /// <summary>立即中断在途回合（与暂停的区别是取消当前回合）。</summary>
    public void Interrupt()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _pauseByUser = true;
            _interruptRequested = true;
            _manualStartTodoId = null;
            _phase = TodoAutopilotPhase.Paused;
            _reason = "Paused (manual interrupt)";
            cts = _turnCts;
        }
        try { cts?.Cancel(); } catch (Exception) { /* 已取消 */ }
        Raise();
    }

    public void Resume()
    {
        lock (_gate)
        {
            _pauseByUser = false;
            _interruptRequested = false;
            _manualTakeover = true;
            _manualStartTodoId = null;
            _phase = TodoAutopilotPhase.WaitingForIdle;
            _reason = "Resumed; waiting for the next take-over";
        }
        Start();
        Raise();
    }

    public TodoAutopilotSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new TodoAutopilotSnapshot(_phase, _reason, _activeTodoId, _activeAttempt, _nextCheckAt,
                _idleSeconds, _lastError, _instanceId, _shiftCompleted, _settings().MaxTodosPerShift);
        }
    }

    /// <summary>不启动循环，按给定配置跑一拍（单测与桌面探针用）。</summary>
    internal Task TickOnceAsync(TodoSettings settings, CancellationToken ct = default) =>
        TickAsync(settings, ct);

    // ───────────────────────────── 主循环 ─────────────────────────────

    private async Task LoopAsync(CancellationToken ct)
    {
        var migrated = false;
        while (!ct.IsCancellationRequested)
        {
            var settings = _settings();
            // enabled=false 时连迁移都不做：崩溃遗留的 Running 不在关闭状态被改写成磁盘。
            if (settings.Enabled && !migrated)
            {
                _store.LoadAndMigrate();
                migrated = true;
                SettleReviewItems();
            }
            var delay = TimeSpan.FromSeconds(settings.TickSeconds);
            try
            {
                await TickAsync(settings, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                lock (_gate) _lastError = ex.GetType().Name + ": " + ex.Message;
                _host.Log("[todo] 调度异常：" + ex.Message, "todo");
            }
            lock (_gate) _nextCheckAt = _clock.UtcNow + delay;
            Raise();
            try { await _clock.DelayAsync(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// 临时收口（2026-12-30）：Super 验证关闭时，把启动前已停在 Review 的条目按已提交证据直接落 Done。
    /// 恢复 <see cref="RequireSuperVerification"/> 后不再执行，Review 条目继续等 Super。
    /// </summary>
    private void SettleReviewItems()
    {
        if (RequireSuperVerification) return;
        var snapshot = _store.Load();
        if (snapshot.LoadError is not null)
        {
            _host.Log("[todo] 待验证条目收口跳过：" + snapshot.LoadError, "todo");
            return;
        }
        var pending = snapshot.Items.Where(i => i.Status == TodoStatus.Review).ToList();
        if (pending.Count == 0) return;
        var done = 0;
        foreach (var item in pending)
        {
            if (!_store.Complete(item.Id, item.Evidence, item.Handoff, item.Review?.Summary, item.WeakEvidence,
                    "autopilot", "Super verification disabled (temporary)"))
            {
                _host.Log($"[todo] {item.ShortId} 待验证条目收口失败（队列写入被拒）", "todo");
                continue;
            }
            done++;
        }
        if (done == 0) return;
        _host.Log($"[todo] {done} 个待验证条目直接落 Done（Super 验证已临时关闭）", "todo");
        Raise();
    }

    private async Task TickAsync(TodoSettings settings, CancellationToken ct)
    {
        string? requestedId;
        lock (_gate) requestedId = _manualStartTodoId;
        // 自动驾驶关闭时，用户点「启动」的那一次仍然执行：只跑指定条目，结束后回到关闭状态。
        var oneShotStart = !settings.Enabled && requestedId is { Length: > 0 };
        // 关掉时零写盘、零租约：不因「默认关闭」而每 10 秒摸一次工作区。
        if (!settings.Enabled && !oneShotStart)
        {
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.Disabled;
                _reason = "Autopilot is off (agents.json todoAutopilot.enabled=false)";
                _idleSeconds = _probe.Idle.TotalSeconds;
            }
            // 一次性启动后又被暂停 / 关掉：租约要交还，避免挡住别的实例。
            if (_leaseOwned)
            {
                _store.ReleaseLease(_instanceId);
                _leaseOwned = false;
            }
            return;
        }

        if (_pauseByUser)
        {
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.Paused;
                _reason = _interruptRequested ? "Paused (manual interrupt)" : "Paused (manual)";
                _idleSeconds = _probe.Idle.TotalSeconds;
            }
            return;
        }

        if (!EnsureLease(settings)) return;
        HeartbeatLease("running");
        for (var iteration = 0; iteration < MaxLoopIterationsPerTick && !ct.IsCancellationRequested; iteration++)
        {
            var idle = _probe.Idle;
            lock (_gate) _idleSeconds = idle.TotalSeconds;

            var running = _store.CurrentRunning();
            if (running is not null)
            {
                // 关闭状态下的一次性启动不接续别的在途条目：等它结束，指定条目仍在队列里等。
                if (oneShotStart && !string.Equals(running.Id, requestedId, StringComparison.Ordinal))
                {
                    lock (_gate)
                    {
                        _phase = TodoAutopilotPhase.WaitingForWorkspace;
                        _reason = "Waiting for the running item to finish · " + running.ShortId;
                    }
                    return;
                }
                await ContinueRunningAsync(running, settings, idle, ct).ConfigureAwait(false);
                var after = _store.Get(running.Id);
                if (after?.Status == TodoStatus.Running && !_pauseByUser) continue;
                if (oneShotStart)
                {
                    FinishOneShot("Single-item run finished (autopilot off)");
                }
                return;
            }

            lock (_gate) requestedId = _manualStartTodoId;
            if (oneShotStart && requestedId is null)
            {
                FinishOneShot("Single-item run finished (autopilot off)");
                return;
            }

            lock (_gate)
            {
                _activeTodoId = null;
                _activeAttempt = 0;
                _yieldAfterCurrent = false;
            }

            // 用户回来过：新一轮接管重新计数（shift 上限只在连续无人值守时累积）。
            if (idle < TimeSpan.FromMinutes(settings.IdleMinutes))
            {
                lock (_gate)
                {
                    // 指定条目的启动请求要跨过这一步：刚点按钮时 idle 一定低于阈值。
                    if (_manualStartTodoId is null) _manualTakeover = false;
                    _shiftExhausted = false;
                    _shiftCompleted = 0;
                    _shiftStartedAt = null;
                }
            }

            var manual = _manualTakeover;
            if (!manual && idle < TimeSpan.FromMinutes(settings.IdleMinutes))
            {
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.WaitingForIdle;
                    var remaining = TimeSpan.FromMinutes(settings.IdleMinutes) - idle;
                    _reason = $"Waiting to take over · {(int)Math.Ceiling(remaining.TotalMinutes)} min left";
                }
                return;
            }
            if (!manual && TodoPolicy.InQuietHours(settings.QuietHours, _clock.UtcNow))
            {
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.WaitingForIdle;
                    _reason = $"Quiet hours ({settings.QuietHours}); not taking over";
                }
                return;
            }
            if (!manual && _probe.IsScreenLocked && !settings.AllowWhenLocked)
            {
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.WaitingForIdle;
                    _reason = "Screen locked (allowWhenLocked=false)";
                }
                return;
            }
            if (!manual && (_shiftExhausted || _shiftCompleted >= settings.MaxTodosPerShift))
            {
                lock (_gate)
                {
                    _shiftExhausted = true;
                    _phase = TodoAutopilotPhase.WaitingForIdle;
                    _reason = $"Completed {_shiftCompleted} items this shift (limit {settings.MaxTodosPerShift}); waiting for the user to return";
                }
                return;
            }

            var (busy, busyReason) = await _host.WorkspaceBusy(null).ConfigureAwait(false);
            if (busy)
            {
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.WaitingForWorkspace;
                    _reason = "Yielding · waiting for the workspace to be idle (" + busyReason + ")";
                }
                return;
            }

            TodoItem? next = null;
            lock (_gate) requestedId = _manualStartTodoId;
            if (requestedId is { Length: > 0 })
            {
                next = _store.Get(requestedId);
                if (next is null || next.Status is not (TodoStatus.Pending or TodoStatus.Paused))
                {
                    // 请求已失效（被完成 / 删除 / 改状态）：清掉，避免每拍重试。
                    lock (_gate)
                    {
                        if (string.Equals(_manualStartTodoId, requestedId, StringComparison.Ordinal))
                        {
                            _manualStartTodoId = null;
                            _manualTakeover = false;
                        }
                    }
                    next = null;
                    if (oneShotStart)
                    {
                        FinishOneShot("Start request expired (the item was handled or no longer exists)");
                        return;
                    }
                }
            }
            next ??= _store.NextRunnable();
            if (next is null)
            {
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.Idle;
                    _reason = "Queue is empty";
                }
                return;
            }
            if (InBackoff(next.Id))
            {
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.WaitingForWorkspace;
                    _reason = $"Waiting to retry · {next.ShortId} (cooldown after a failed start)";
                }
                return;
            }

            // 脏工作区闸门：不改任何状态，只记录拒绝事件并让位。
            var gate = await CheckDirtyAsync(settings, ct).ConfigureAwait(false);
            if (gate.Blocked)
            {
                _store.AppendEvent("autopilot.refused", next.Id, "autopilot", gate.Reason);
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.WaitingForWorkspace;
                    _reason = "Yielding · " + gate.Reason;
                }
                return;
            }

            var claimed = _store.Claim(next.Id, out var claimError);
            if (claimed is null)
            {
                lock (_gate)
                {
                    _lastError = claimError ?? "Claim failed";
                    if (string.Equals(_manualStartTodoId, next.Id, StringComparison.Ordinal))
                    {
                        _manualStartTodoId = null;
                        _manualTakeover = false;
                    }
                }
                if (oneShotStart) return;
                continue;
            }
            var wasPaused = next.Status == TodoStatus.Paused;
            if (gate.Dirty)
                _store.UpdateTodo(claimed.Id, item => item.DirtyAtStart = true, out _);
            _store.AppendEvent("autopilot.takeover", claimed.Id, "autopilot",
                $"idle={idle.TotalSeconds:0}s manual={manual} paused={wasPaused}");
            lock (_gate)
            {
                _manualTakeover = false;
                if (string.Equals(_manualStartTodoId, claimed.Id, StringComparison.Ordinal))
                    _manualStartTodoId = null;
                _activeTodoId = claimed.Id;
                _activeAttempt = claimed.Attempts;
                _yieldAfterCurrent = false;
                _shiftStartedAt ??= _clock.UtcNow;
            }

            var started = await RunTicketAsync(claimed, settings, dirtyAtStart: gate.Dirty, resumed: wasPaused,
                recovery: wasPaused, ct).ConfigureAwait(false);
            if (!started) return;
            var now = _store.Get(claimed.Id);
            if (now?.Status == TodoStatus.Running && !_pauseByUser) continue;
            if (now?.Status is TodoStatus.Paused) return;
        }
    }

    /// <summary>关闭状态下的一次性启动收尾：回落关闭态，并交还调度租约。</summary>
    private void FinishOneShot(string reason)
    {
        lock (_gate)
        {
            _phase = TodoAutopilotPhase.Disabled;
            _reason = reason;
        }
        if (!_leaseOwned) return;
        _store.ReleaseLease(_instanceId);
        _leaseOwned = false;
    }

    private void HeartbeatLease(string state, bool force = false)
    {
        var now = _clock.UtcNow;
        lock (_gate)
        {
            if (!force && _lastHeartbeatAt is { } at &&
                string.Equals(_lastHeartbeatState, state, StringComparison.Ordinal) &&
                now - at < LeaseHeartbeatInterval)
                return;
            _lastHeartbeatAt = now;
            _lastHeartbeatState = state;
        }
        Interlocked.Increment(ref _leaseHeartbeatCalls);
        _store.HeartbeatLease(_instanceId, state);
    }

    private bool EnsureLease(TodoSettings settings)
    {
        if (_leaseOwned) return true;
        var stale = TimeSpan.FromSeconds(settings.TickSeconds * 3);
        if (_store.TryAcquireLease(_instanceId, stale, out var holder, out var leaseError))
        {
            _leaseOwned = true;
            return true;
        }
        lock (_gate)
        {
            _phase = TodoAutopilotPhase.FollowOtherInstance;
            _reason = holder is null
                ? $"Lease acquisition failed: {leaseError ?? "unknown"}"
                : $"Another instance is scheduling (pid {holder.Pid})";
        }
        return false;
    }

    private bool InBackoff(string id)
    {
        lock (_gate)
        {
            if (!_retryAfter.TryGetValue(id, out var at)) return false;
            if (_clock.UtcNow < at) return true;
            _retryAfter.Remove(id);
            return false;
        }
    }

    private async Task ContinueRunningAsync(TodoItem item, TodoSettings settings, TimeSpan idle,
        CancellationToken ct)
    {
        lock (_gate)
        {
            _activeTodoId = item.Id;
            _activeAttempt = item.Attempts;
            // 人回来了：本项继续跑完，但不再认领新项。
            if (idle < TimeSpan.FromMinutes(settings.IdleMinutes)) _yieldAfterCurrent = true;
        }

        // 会话启动失败后的冷却：这条路径也必须认退避，否则已认领的条目会每拍重试并堵住队头。
        if (InBackoff(item.Id))
        {
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.WaitingForWorkspace;
                _reason = "Waiting to retry · " + item.ShortId + " (session start cooldown)";
            }
            return;
        }

        var (busy, busyReason) = await _host.WorkspaceBusy(item.LocalSessionId).ConfigureAwait(false);
        if (busy)
        {
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.WaitingForWorkspace;
                _reason = "Yielding · waiting for the workspace to be idle (" + busyReason + ")";
            }
            return;
        }

        if (item.Attempts >= settings.MaxTurnsPerTodo)
        {
            _store.Block(item.Id, "Turn limit exceeded " + settings.MaxTurnsPerTodo, "autopilot");
            _host.Notify(new TodoNotification("TODO blocked",
                item.ShortId + " " + item.EffectiveTitle + ": turn limit exceeded", true, item.Id));
            CompleteShiftStep(_store.Get(item.Id) ?? item);
            return;
        }

        // 崩溃恢复的 Paused 条目要先转回 Running：agent 的 todo_complete 只对进行中的条目生效。
        var recovery = item.Status == TodoStatus.Paused;
        if (recovery)
        {
            var claimed = _store.Claim(item.Id, out var error);
            if (claimed is null)
            {
                lock (_gate) _lastError = error ?? "Reclaim failed";
                return;
            }
            item = claimed;
        }

        await RunTicketAsync(item, settings, dirtyAtStart: item.DirtyAtStart, resumed: true, recovery, ct)
            .ConfigureAwait(false);
    }

    private async Task<(bool Ok, TodoGitState? State, string? Error)> CaptureGitSnapshotAsync(bool forceRefresh,
        CancellationToken ct)
    {
        if (!forceRefresh)
        {
            lock (_gate)
            {
                if (_lastGit is not null && !_lastGitStale && _clock.UtcNow - _lastGitAt < GitSnapshotTtl)
                    return (true, _lastGit, null);
            }
        }
        try
        {
            var git = await _host.CaptureGitAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                _lastGit = git;
                _lastGitAt = _clock.UtcNow;
                _lastGitStale = false;
            }
            return (true, git, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 快照失败保留上次并标 stale，TTL 内不再复用过期数据。
            lock (_gate)
            {
                if (_lastGit is not null) _lastGitStale = true;
            }
            return (false, null, "git snapshot failed: " + ex.Message);
        }
    }

    private async Task<TodoDirtyGate> CheckDirtyAsync(TodoSettings settings, CancellationToken ct)
    {
        var (ok, fresh, error) = await CaptureGitSnapshotAsync(forceRefresh: false, ct).ConfigureAwait(false);
        TodoGitState? git = fresh;
        string? note = null;
        if (!ok)
        {
            lock (_gate)
            {
                if (_lastGit is { } stale) git = stale;
            }
            if (git is null) return new TodoDirtyGate(false, false, error);
            note = "git snapshot failed (reusing the last snapshot)";
        }
        if (!git!.Available) return new TodoDirtyGate(false, false, note);
        if (git.ChangedFiles <= 0) return new TodoDirtyGate(false, false, note);
        return settings.AllowDirtyStart
            ? new TodoDirtyGate(false, true, note)
            : new TodoDirtyGate(true, true,
                (note is null ? "" : note + "；") + $"The workspace has {git.ChangedFiles} uncommitted changes; commit or stash them first");
    }

    private sealed record TodoDirtyGate(bool Blocked, bool Dirty, string? Reason);

    // ───────────────────────────── 单条执行 ─────────────────────────────

    /// <summary>返回 true 表示本回合真的发过；false 表示会话没起来（等下一拍）。</summary>
    private async Task<bool> RunTicketAsync(TodoItem item, TodoSettings settings, bool dirtyAtStart, bool resumed,
        bool recovery, CancellationToken ct)
    {
        string? localId = item.LocalSessionId;
        string? grokId = item.SessionId ?? _store.StoredSessionId(item.Id);
        if (string.IsNullOrEmpty(localId))
        {
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.Running;
                _reason = $"Taken over · {item.ShortId} {item.EffectiveTitle}";
            }
            Raise();
            var request = new TodoSessionRequest("[TODO] " + item.EffectiveTitle,
                resumed ? grokId : null, settings.AgentPreset, settings.SessionModel);
            TodoCreatedSession? created;
            try { created = await _host.CreateSessionAsync(request, ct).ConfigureAwait(false); }
            catch (Exception ex)
            {
                var reason = "Failed to create the session: " + ex.Message;
                _host.Log("[todo] " + reason, "todo");
                if (BlockAfterSessionFailures(item, reason)) return false;
                Backoff(item.Id);
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.WaitingForWorkspace;
                    _reason = "Yielding · " + reason;
                }
                Raise();
                return false;
            }
            if (created is null)
            {
                // 额度 / 内存是瞬时资源条件（§22.3）：让位 + 退避；连续多次起不来才停机交给人。
                if (BlockAfterSessionFailures(item, "Session budget exhausted or start failed")) return false;
                Backoff(item.Id);
                lock (_gate)
                {
                    _phase = TodoAutopilotPhase.WaitingForWorkspace;
                    _reason = "Yielding · process budget full or session start failed";
                }
                Raise();
                return false;
            }
            ResetSessionStartFailures();
            localId = created.LocalId;
            grokId = created.GrokSessionId ?? grokId;
            if (!_store.BindSession(item.Id, localId, grokId))
                _host.Log("[todo] 会话绑定落盘失败（队列写入被拒），下轮可能重复建会话", "todo");
            if (!string.IsNullOrWhiteSpace(settings.SessionModel))
            {
                try { await _host.SetSessionModelAsync(localId, settings.SessionModel!, ct).ConfigureAwait(false); }
                catch (Exception ex) { _host.Log("[todo] 设置模型失败：" + ex.Message, "todo"); }
            }
            item = _store.Get(item.Id) ?? item;
        }

        var priorAttempts = item.Attempts;
        var continuing = resumed || priorAttempts > 0;
        if (priorAttempts >= settings.MaxTurnsPerTodo)
        {
            Stop(item, "Turn limit exceeded " + settings.MaxTurnsPerTodo);
            return false;
        }
        if (await _host.IsSessionBusy(localId!).ConfigureAwait(false))
        {
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.WaitingForWorkspace;
                _reason = "Yielding · this session is still in its previous turn";
            }
            return false;
        }
        var attempt = _store.BeginTurn(item.Id);
        if (attempt == 0)
        {
            // 写盘失败（锁超时 / 队列被隔离）：本轮不发回合，退避后再试，避免绕过回合上限闸门。
            Backoff(item.Id);
            _host.Log("[todo] 记录回合开始失败（队列写入被拒），本回合不发", "todo");
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.WaitingForWorkspace;
                _reason = "Yielding · failed to write the TODO queue";
            }
            Raise();
            return false;
        }
        item = _store.Get(item.Id) ?? item;
        var prompt = BuildPrompt(item, settings, continuing, recovery, dirtyAtStart);
        var label = $"[TODO] {item.ShortId} · turn {Math.Max(attempt, 1)}/{settings.MaxTurnsPerTodo}";
        lock (_gate)
        {
            _phase = _yieldAfterCurrent && continuing ? TodoAutopilotPhase.FinishingThenYield : TodoAutopilotPhase.Running;
            _reason = $"Running · {item.ShortId} {item.EffectiveTitle}";
            _activeTodoId = item.Id;
            _activeAttempt = Math.Max(attempt, 1);
        }
        Raise();

        var failuresBefore = item.VerificationFailures;
        var turnStarted = _clock.UtcNow;
        var fingerprintBefore = await FingerprintAsync(ct, forceRefresh: false).ConfigureAwait(false);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate) _turnCts = cts;
        Task<TodoTurnOutcome>? turnTask = null;
        Task? renewalTask = null;
        TodoTurnOutcome outcome;
        try
        {
            turnTask = _host.SendTurnAsync(localId!, label, prompt, cts.Token);
            // 回合在途时每 TickSeconds 续租一次，避免长回合超过陈旧窗口被另一实例抢占。
            renewalTask = RenewLeaseDuringTurnAsync(settings, turnTask, cts.Token);
            outcome = await turnTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            outcome = new TodoTurnOutcome(false, true, "Interrupted", null);
        }
        catch (Exception ex)
        {
            outcome = TodoTurnOutcome.Fail(ex.Message);
        }
        finally
        {
            lock (_gate) _turnCts = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* 已释放 */ }
            if (renewalTask is not null)
            {
                try { await renewalTask.ConfigureAwait(false); }
                catch (Exception) { /* 续租任务退出 */ }
            }
            cts.Dispose();
        }
        if (!_store.NoteTurnEnded(item.Id))
            _host.Log("[todo] 回合结束时间落盘失败（队列写入被拒）", "todo");
        var after = _store.Get(item.Id);
        if (after is null) return true;

        if (_interruptRequested)
        {
            if (after.Status == TodoStatus.Running) _store.Pause(after.Id, "Manual interrupt", "user");
            lock (_gate)
            {
                _interruptRequested = false;
                _phase = TodoAutopilotPhase.Paused;
                _reason = "Paused (manual interrupt)";
            }
            Raise();
            return true;
        }
        if (_pauseByUser)
        {
            if (after.Status == TodoStatus.Running) _store.Pause(after.Id, "Manual pause", "user");
            return true;
        }

        if (outcome.Busy)
        {
            // 自身会话在跑别的回合：撤销这次回合计数，按让位等下一拍重试。
            _store.RevertTurn(after.Id);
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.WaitingForWorkspace;
                _reason = "Yielding · this session is still in its previous turn";
            }
            return true;
        }

        if (!outcome.Ok && !outcome.Cancelled && after.Status == TodoStatus.Running
            && string.Equals(outcome.Error, "Session closed", StringComparison.Ordinal))
        {
            // 自动会话被用户关掉（或崩溃恢复后本地句柄已失效）：清 LocalId 转 Paused，
            // 下一拍按 SessionId 续原会话（失败则新建 + Recovery 提示），不把死句柄当在途回合。
            _store.UpdateTodo(after.Id, item =>
            {
                item.LocalSessionId = null;
                item.Status = TodoStatus.Paused;
                item.BlockedReason = "The autopilot session closed; it will resume at the next take-over";
            }, out _);
            lock (_gate)
            {
                _phase = TodoAutopilotPhase.WaitingForWorkspace;
                _reason = "The autopilot session closed; waiting for the next tick";
            }
            return true;
        }

        // Review = 执行会话已交完成申请：本项不再续跑，等 Super agent 验证（无 Super 时停在这里）。
        if (after.Status is TodoStatus.Done or TodoStatus.Review or TodoStatus.Blocked or TodoStatus.Failed
            or TodoStatus.Cancelled)
        {
            _noProgressStreak = 0;
            _pendingRejection = null;
            CompleteShiftStep(after);
            return true;
        }

        // 未到终态：先判断本回合证据是否被驳回（给续跑提示用），再走三道停机闸。
        if (after.VerificationFailures > failuresBefore)
        {
            _pendingRejection = _store.RecentEventsFor(after.Id, 20)
                .Where(e => e.Kind == "todo.evidence.rejected")
                .Select(e => e.Data)
                .FirstOrDefault(d => d is { Length: > 0 }) ?? "Evidence check failed";
        }

        if (after.Attempts >= settings.MaxTurnsPerTodo)
        {
            Stop(after, "Turn limit exceeded " + settings.MaxTurnsPerTodo);
            return true;
        }
        if (after.VerificationFailures >= settings.MaxVerificationFailures)
        {
            Stop(after, "Evidence verification failed " + after.VerificationFailures + " times in a row");
            return true;
        }

        var progressed = await ProgressedAsync(after, turnStarted, fingerprintBefore, ct).ConfigureAwait(false);
        if (!progressed)
        {
            _noProgressStreak++;
            if (_noProgressStreak >= 2)
            {
                Stop(after, "No progress for two turns (workspace fingerprint unchanged and no new file evidence)");
                return true;
            }
        }
        else
        {
            _noProgressStreak = 0;
        }

        if (outcome.Cancelled)
        {
            _store.Pause(after.Id, "Turn cancelled: " + (outcome.Error ?? "cancelled"), "system");
            return true;
        }

        lock (_gate)
        {
            _phase = _yieldAfterCurrent ? TodoAutopilotPhase.FinishingThenYield : TodoAutopilotPhase.Running;
            _reason = "Running · " + after.ShortId + "; waiting for the next turn";
        }
        Raise();
        return true;
    }

    private void Backoff(string todoId)
    {
        lock (_gate) _retryAfter[todoId] = _clock.UtcNow + SessionRetryBackoff;
    }

    private int NoteSessionStartFailure(string todoId)
    {
        lock (_gate)
        {
            if (string.Equals(_sessionFailTodoId, todoId, StringComparison.Ordinal))
            {
                _sessionFailStreak++;
            }
            else
            {
                _sessionFailTodoId = todoId;
                _sessionFailStreak = 1;
            }
            return _sessionFailStreak;
        }
    }

    private void ResetSessionStartFailures()
    {
        lock (_gate)
        {
            _sessionFailTodoId = null;
            _sessionFailStreak = 0;
        }
    }

    /// <summary>
    /// 会话连续启动失败到上限就把条目停成 Blocked 并只通知一次，返回 true 表示已停机。
    /// 否则条目会一直 Running、堵住队头，且页面误显示为「进行中」。
    /// </summary>
    private bool BlockAfterSessionFailures(TodoItem item, string reason)
    {
        var streak = NoteSessionStartFailure(item.Id);
        if (streak < MaxSessionStartFailures) return false;
        // 建会话在途时条目可能已被用户取消 / 被 agent 阻塞 / 删除：先复核状态，别覆盖别人的结论。
        var current = _store.Get(item.Id);
        if (current is null ||
            current.Status is not (TodoStatus.Running or TodoStatus.Pending or TodoStatus.Paused))
        {
            ResetSessionStartFailures();
            return false;
        }
        if (!_store.Block(item.Id, $"Failed to start a session {streak} times in a row: {reason}", "autopilot"))
        {
            ResetSessionStartFailures();
            return false;
        }
        _host.Notify(new TodoNotification("TODO blocked",
            $"{item.ShortId} {item.EffectiveTitle}: failed to start a session {streak} times in a row ({reason})", true, item.Id));
        lock (_gate)
        {
            _activeTodoId = null;
            _activeAttempt = 0;
            _sessionFailTodoId = null;
            _sessionFailStreak = 0;
            // 跨条目状态一起清，避免下个项目带上上一项的驳回文案 / 无进展计数。
            _noProgressStreak = 0;
            _pendingRejection = null;
            _phase = TodoAutopilotPhase.WaitingForWorkspace;
            _reason = $"Session start kept failing; {item.ShortId} is blocked";
        }
        Raise();
        return true;
    }

    private void Stop(TodoItem item, string reason)
    {
        _store.Block(item.Id, reason, "autopilot");
        var after = _store.Get(item.Id) ?? item;
        _host.Notify(new TodoNotification("TODO blocked", after.ShortId + " " + after.EffectiveTitle + ": " + reason,
            true, after.Id));
        CompleteShiftStep(after);
    }

    private void CompleteShiftStep(TodoItem item)
    {
        lock (_gate)
        {
            _shiftCompleted++;
            _activeTodoId = null;
            _activeAttempt = 0;
            _yieldAfterCurrent = false;
            _noProgressStreak = 0;
            _pendingRejection = null;
            _phase = TodoAutopilotPhase.Running;
            _reason = "Item finished; moving to the next";
        }
        Raise();
    }

    // ───────────────────────────── 进度与指纹 ─────────────────────────────

    private async Task RenewLeaseDuringTurnAsync(TodoSettings settings, Task turnTask, CancellationToken turnToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, settings.TickSeconds));
        while (!turnToken.IsCancellationRequested && !turnTask.IsCompleted)
        {
            try
            {
                var delayTask = _clock.DelayAsync(interval, turnToken);
                if (delayTask.IsCompleted) await Task.Yield();
                else await delayTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            if (turnToken.IsCancellationRequested || turnTask.IsCompleted) break;
            Interlocked.Increment(ref _leaseHeartbeatCalls);
            _store.HeartbeatLease(_instanceId, "turn");
            lock (_gate)
            {
                _lastHeartbeatAt = _clock.UtcNow;
                _lastHeartbeatState = "turn";
            }
        }
    }

    private async Task<string?> FingerprintAsync(CancellationToken ct, bool forceRefresh = true)
    {
        try
        {
            var (ok, git, _) = await CaptureGitSnapshotAsync(forceRefresh, ct).ConfigureAwait(false);
            if (ok && git is { Available: true }) return git.Head + "|" + (git.Porcelain ?? "");
        }
        catch (Exception) { /* 非 git / 取快照失败：退回文件指纹 */ }
        return FileFingerprint();
    }

    /// <summary>
    /// 非 git 工作区的进展指纹：工作区文件的最新 mtime，跳过状态目录与构建产物。
    /// 早先只扫 `.wci/todo`，会把调度器自己的写盘算成进展，第三道停机闸永不触发。
    /// 遍历被截断或读盘失败时返回 null（未知），调用方按「有进展」处理，避免误判阻塞。
    /// </summary>
    private string? FileFingerprint()
    {
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".wci", ".git", "bin", "obj", "node_modules", ".vs", "artifacts",
        };
        try
        {
            var latest = DateTime.MinValue;
            var pending = new Stack<string>();
            pending.Push(_cwd);
            var visited = 0;
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                IEnumerable<string> entries;
                try { entries = System.IO.Directory.EnumerateFileSystemEntries(dir); }
                catch (Exception) { continue; }
                foreach (var entry in entries)
                {
                    if (++visited > 20_000) return null;
                    var name = System.IO.Path.GetFileName(entry);
                    if (skip.Contains(name)) continue;
                    if (System.IO.Directory.Exists(entry)) { pending.Push(entry); continue; }
                    var mtime = System.IO.File.GetLastWriteTimeUtc(entry);
                    if (mtime > latest) latest = mtime;
                }
            }
            return "nongit|" + latest.Ticks;
        }
        catch (Exception) { return null; }
    }

    /// <summary>本回合是否有进展：git 指纹变了，或本回合之后出现了新的文件证据 / note 事件。</summary>
    private async Task<bool> ProgressedAsync(TodoItem item, DateTimeOffset turnStarted, string? fingerprintBefore,
        CancellationToken ct)
    {
        var after = await FingerprintAsync(ct, forceRefresh: true).ConfigureAwait(false);
        // 指纹不完整（非 git 大工作区截断 / 读盘失败）：按有进展处理，不能据此停机。
        if (fingerprintBefore is null || after is null) return true;
        if (!string.Equals(fingerprintBefore, after, StringComparison.Ordinal)) return true;
        var fileTouched = item.Evidence.Any(e => e.Kind == TodoEvidenceKind.File && e.Path is { Length: > 0 }
            && FileIsFresh(e.Path!, turnStarted));
        if (fileTouched) return true;
        return _store.RecentEventsFor(item.Id, 40).Any(e =>
            e.Kind is "todo.note" or "todo.updated" && e.At >= turnStarted);
    }

    private bool FileIsFresh(string path, DateTimeOffset since)
    {
        try
        {
            var full = System.IO.Path.IsPathRooted(path)
                ? path
                : System.IO.Path.GetFullPath(System.IO.Path.Combine(_cwd, path));
            return System.IO.File.Exists(full)
                   && System.IO.File.GetLastWriteTimeUtc(full) >= since.UtcDateTime;
        }
        catch (Exception) { return false; }
    }

    // ───────────────────────────── Prompt ─────────────────────────────

    private string BuildPrompt(TodoItem item, TodoSettings settings, bool continuing, bool recovery,
        bool dirtyAtStart)
    {
        var total = settings.MaxTurnsPerTodo;
        var bridgeCredential = _host.BridgeCredential();
        var completionHint = (bridgeCredential is null
            ? "调用 MCP 工具 todo_complete（来自 chatacp-todo）提交完成申请；MCP 工具不可用时本项无法完成，请改用 todo_block 说明原因"
            : "优先 MCP 工具 chatacp-todo，其次首回合说明的 TODO 专用通道")
            + (RequireSuperVerification
                ? "；提交的是完成申请，由 Super agent 验证后才算完成"
                : "；宿主复核通过即直接标记完成");
        if (!continuing)
        {
            var completeChannel = bridgeCredential is null
                ? """
                  调用已注入的 MCP 工具 todo_complete（来自 chatacp-todo）；MCP 工具不可用时本项无法完成，请改用 todo_block 说明原因。参数（照抄下面这份，替换内容）：
                  """
                : """
                  优先使用已注入的 MCP 工具 todo_complete（来自 chatacp-todo）；若 MCP 工具不可用，走宿主工具桥的 TODO 专用 HTTP 通道：
                  URL 读环境变量 $env:COAX_TODO_BRIDGE_URL，token 读 $env:COAX_TODO_BRIDGE_TOKEN，
                  POST "$env:COAX_TODO_BRIDGE_URL/call"，Header "Authorization: Bearer $env:COAX_TODO_BRIDGE_TOKEN"，body（照抄下面这份，替换内容）：
                  """;
            var checks = item.Checks.Count == 0
                ? "未提供；请提交可被宿主复核的证据"
                : string.Join("\n", item.Checks.Select(c => c.Kind == TodoCheckKind.Command
                    ? $"- command（宿主会真的执行）：{c.Command} → 期望退出码 {c.ExpectExit ?? 0}"
                    : $"- fileContains：{c.Path} 需{(c.Expect == TodoExpectation.Absent ? "不含" : "包含")} {c.Pattern}"));
            var handoff = string.IsNullOrWhiteSpace(item.Handoff)
                ? "这是第一项（或没有交接说明）"
                : item.Handoff!;
            var dirty = dirtyAtStart
                ? "\n注意：本项开始前工作区已有未提交改动，diff 可能混入他人的工作。\n"
                : "";
            // 提示词里给一份可直接照抄的请求体；避免在原始插值字符串里堆字面量大括号。
            var completeBody = new JsonObject
            {
                ["name"] = "todo_complete",
                ["arguments"] = new JsonObject
                {
                    ["id"] = item.Id,
                    ["summary"] = "一句话总结",
                    ["evidence"] = new JsonArray(
                        (JsonNode)new JsonObject { ["kind"] = "file", ["path"] = "相对工作区路径" }),
                },
            }.ToJsonString();
            return $"""
你在执行本工作区 TODO 队列中的一项（本项最多 {total} 回合）。工作区：{_host.WorkspaceLabel}
{dirty}
【本项任务】
标题：{item.EffectiveTitle}
原文：
{item.Body}

【验收条件】
{item.Acceptance ?? "未提供，按原文判断"}

【机器可核对的检查项】（宿主会真的执行，请让它们通过）
{checks}

【上一项交接】
{handoff}

【流水线规则 —— 必须遵守】
1. 只做这一项，不要顺手改其它 TODO 的东西。
2. 完成后调用 todo_complete 提交完成申请（id={item.Id}）。{completeChannel}
   {completeBody}
   {(RequireSuperVerification
       ? "这项申请不会直接标记 Done：宿主先复核证据，通过后条目进入「待 Super 验证」，只有 Super agent 确认后才算完成。"
       : "宿主会先复核证据，通过后本项直接标记 Done（当前已临时关闭 Super 验证）。")}
   evidence 要能被宿主复核：
   - 文件类：kind=file + path（相对工作区路径），path 必须真实存在，且在本项开始后被改动；
   - 命令类：kind=command + command + expectExit，命令必须真的能跑通（宿主会重新执行一次）。
   {(RequireSuperVerification
       ? "返回 \"ok\":true 表示完成申请已受理（状态为待验证）"
       : "返回 \"ok\":true 表示本项已标记完成")}；返回 "ok":false 表示申请被驳回，按 message 修正后重新提交。
   没有证据的申请会被驳回并计入一次校验失败；不要重复提交同一份证据。
3. 做不了就调 todo_block（优先 MCP 工具；否则同一 TODO 上报通道，name=todo_block，arguments 含 id / reason / need），
   写清卡在哪、需要人做什么；不要硬试第 {Math.Max(0, total - item.Attempts)} 遍。
4. 不要问「要不要继续」——宿主会自动续跑你。
5. 发现的新问题用 todo_note（优先 MCP 工具；否则同一通道，name=todo_note，arguments 含 id / text）记下来，不要现在就修。
""";
        }

        if (recovery)
        {
            var evidence = item.Evidence.Count == 0
                ? "（无）"
                : string.Join("; ", item.Evidence.Select(e => e.Kind + ":" + (e.Path ?? e.Command ?? e.Text)));
            return $"""
本项 TODO 在上一轮进程退出时没有正常结束（状态已从 Running 转为 Paused）。现在继续，仍是同一个会话。
第 {item.Attempts}/{total} 回合。

先做现状核对，禁止重复已完成的外部动作：
1. git status / git diff：看已经改了哪些文件；
2. 读相关文件，确认说到哪一步；
3. 只补没做完的部分。

【上一轮证据】{evidence}
【上一轮交接】{item.Handoff ?? "（无）"}

完成后调用 todo_complete 提交完成申请（id={item.Id}；{completionHint}）；做不了就 todo_block 并说明原因。
""";
        }

        var reject = _pendingRejection;
        _pendingRejection = null;
        if (!string.IsNullOrEmpty(reject))
        {
            return $"""
宿主复核了你提交的证据，未通过：

{reject}

这次不计为完成（累计校验失败 {item.VerificationFailures}/{settings.MaxVerificationFailures}）。请修正后重新提交 todo_complete 完成申请（id={item.Id}；{completionHint}），
或者 todo_block 说明为什么做不完。仍是本项第 {item.Attempts}/{total} 回合，不要从头重来。
""";
        }

        return $"""
继续本项 TODO（第 {item.Attempts}/{total} 回合）。标题：{item.EffectiveTitle}（id={item.Id}）

上次回合结束时没有收到 todo_complete 完成申请或 todo_block。请接着做，不要从头重来（{completionHint}）：
先看一眼当前工作区状态（git status / 相关文件），再决定下一步。

提醒：本项剩下的回合数是 {Math.Max(0, total - item.Attempts + 1)}。如果判断做不完，请立刻 todo_block 并说明原因。
""";
    }

    // ───────────────────────────── MCP 工具面 ─────────────────────────────

    /// <summary>todo_list：按状态 / 顺序返回队列摘要。</summary>
    public JsonObject ListTool(string? status, int limit, int offset)
    {
        var snapshot = _store.Load();
        if (snapshot.LoadError is not null) return Error("TODO_STORE_UNAVAILABLE", snapshot.LoadError);
        IEnumerable<TodoItem> items = snapshot.Items
            .OrderBy(i => i.Status is TodoStatus.Done ? 1 : 0)
            .ThenBy(i => i.Order).ThenBy(i => i.CreatedAt);
        if (!string.IsNullOrWhiteSpace(status))
        {
            var wanted = TodoStore.ParseStatus(status);
            items = items.Where(i => i.Status == wanted);
        }
        var list = items.ToList();
        var page = list.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 100)).ToList();
        return new JsonObject
        {
            ["ok"] = true,
            ["stats"] = new JsonObject
            {
                ["pending"] = snapshot.Stats.Pending,
                ["running"] = snapshot.Stats.Running,
                ["paused"] = snapshot.Stats.Paused,
                ["review"] = snapshot.Stats.Review,
                ["done"] = snapshot.Stats.Done,
                ["blocked"] = snapshot.Stats.Blocked,
                ["failed"] = snapshot.Stats.Failed,
                ["cancelled"] = snapshot.Stats.Cancelled,
            },
            ["total"] = list.Count,
            ["nextOffset"] = offset + page.Count < list.Count ? offset + page.Count : null,
            ["items"] = new JsonArray([.. page.Select(i => (JsonNode?)new JsonObject
            {
                ["id"] = i.Id,
                ["title"] = i.EffectiveTitle,
                ["status"] = i.Status.ToString().ToLowerInvariant(),
                ["order"] = i.Order,
                ["attempts"] = i.Attempts,
                ["origin"] = i.Origin == TodoOrigin.Agent ? "agent" : "manual",
                ["acceptance"] = i.Acceptance is { Length: > 0 } a ? Truncate(a, 120) : null,
                ["hasChecks"] = i.Checks.Count > 0,
            })]),
        };
    }

    /// <summary>todo_get：单项详情（含正文、验收、检查项、证据与交接）。</summary>
    public JsonObject GetTool(string id)
    {
        var item = _store.Get(id);
        if (item is null) return Error("TODO_UNKNOWN_ID", "没有这个 id：" + id);
        return new JsonObject
        {
            ["ok"] = true,
            ["item"] = TodoStore.ToJson(item),
            ["events"] = new JsonArray([.. _store.RecentEventsFor(id, 40).Select(e => (JsonNode?)new JsonObject
            {
                ["ts"] = e.At.ToString("O"),
                ["kind"] = e.Kind,
                ["actor"] = e.Actor,
                ["data"] = e.Data,
            })]),
        };
    }

    /// <summary>todo_note：追加进展；addAsTodo=true 时另建一条 agent 建议项（人可在面板里关闭）。</summary>
    public JsonObject NoteTool(string id, string text, bool addAsTodo)
    {
        if (string.IsNullOrWhiteSpace(text)) return Error("TODO_BAD_ARGS", "text 不能为空");
        if (ActiveIdMismatch(id) is { } gate) return gate;
        var item = _store.Get(id);
        if (item is null) return Error("TODO_UNKNOWN_ID", "没有这个 id：" + id);
        _store.AppendEvent("todo.note", id, "agent", Truncate(text, 2_000));
        string? created = null;
        string? addError = null;
        if (addAsTodo)
        {
            var first = text.Split('\n', 2)[0].Trim();
            if (_store.AddTodo(first, text, null, null, item.Order, TodoOrigin.Agent, out var added, out addError))
                created = added?.Id;
        }
        Raise();
        return new JsonObject
        {
            ["ok"] = true, ["id"] = id, ["noted"] = true,
            ["createdTodoId"] = created, ["addAsTodoError"] = addError,
        };
    }

    /// <summary>
    /// 临时开关（2026-12-30）：false = 撤销「完成申请必须等 Super agent 验证」的门禁，
    /// todo_complete 还原成 Super 验证引入前的完成路径，宿主复核通过直接落 Done。
    /// 恢复门禁时改回 true，Review 验证链路保留。
    /// </summary>
    internal static readonly bool RequireSuperVerification = false;

    /// <summary>
    /// todo_complete：执行会话在这里提交「完成申请」。宿主先执行检查项 / 复核证据，
    /// 通过后条目只转 <see cref="TodoStatus.Review"/>（待 Super 验证），不会直接落 Done；
    /// 未通过按既有口径累计校验失败。除 Pending / Cancelled 外都接受上报（含 Paused / Blocked / Failed）。
    /// 当前 <see cref="RequireSuperVerification"/> = false（临时）：复核通过直接落 Done，见方法内分支。
    /// </summary>
    public async Task<JsonObject> CompleteToolAsync(string id, string? summary, string? handoff,
        IReadOnlyList<TodoEvidence> evidence, CancellationToken ct)
    {
        var item = _store.Get(id);
        if (item is null) return Error("TODO_UNKNOWN_ID", "没有这个 id：" + id);
        var settings = _settings();
        if (item.Status == TodoStatus.Done)
            return new JsonObject { ["ok"] = true, ["alreadyDone"] = true, ["id"] = id };
        if (RequireSuperVerification && item.Status == TodoStatus.Review)
            return new JsonObject
            {
                ["ok"] = true,
                ["id"] = id,
                ["status"] = "review",
                ["awaitingVerification"] = true,
                ["message"] = "完成申请已提交，等待 Super agent 验证；不要重复提交",
            };
        // 状态闸门是黑名单：Pending（还没认领）与 Cancelled（用户撤销）之外都接受，
        // 包括 Paused / Blocked / Failed——它们的活可能已经做完，只是没走完上报。
        // 也因此不再要求「当前进行中的就是这一条」：证据复核仍会拦住没真做完的项。
        if (item.Status is TodoStatus.Pending or TodoStatus.Cancelled)
            return Error("TODO_NOT_ACTIVE",
                $"该条目状态（{item.Status}）不接受自报完成：待做项要先认领，已取消的项已作废");

        var verification = await _verifier.VerifyAsync(item, evidence, ct).ConfigureAwait(false);
        if (!verification.Passed)
        {
            var failures = _store.NoteVerificationFailure(id, verification.Failures);
            if (failures == 0)
            {
                // 计数没落盘：不能当作「已驳回」，否则证据失败闸门永远不会触发。
                _host.Log("[todo] 证据失败计数落盘失败（队列写入被拒）", "todo");
                return Error("TODO_WRITE_FAILED", "证据计数落盘失败（队列可能被隔离或锁超时），请稍后重试");
            }
            var detail = verification.Failures.Count == 0 ? "Evidence checks failed" : string.Join("\n", verification.Failures);
            if (failures >= settings.MaxVerificationFailures)
            {
                _store.Block(id, "Evidence verification failed " + failures + " times in a row", "autopilot");
                _host.Notify(new TodoNotification("TODO evidence check failed",
                    $"{item.ShortId} {item.EffectiveTitle}: {detail}", true, id));
                Raise();
            }
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "TODO_EVIDENCE_REJECTED",
                ["message"] = "宿主复核未通过，不计为完成申请",
                ["failures"] = new JsonArray([.. verification.Failures.Select(f => (JsonNode?)f)]),
                ["verificationFailures"] = failures,
                ["maxVerificationFailures"] = settings.MaxVerificationFailures,
            };
        }

        var checks = new JsonArray([.. verification.Checks.Select(c => (JsonNode?)new JsonObject
        {
            ["kind"] = c.Kind,
            ["target"] = c.Target,
            ["ok"] = c.Ok,
            ["strong"] = c.Strong,
            ["detail"] = c.Detail,
        })]);

        // 临时撤销（2026-12-30）：还原 Super 验证引入前（a984aee 之前）的完成路径，复核通过即落 Done。
        if (!RequireSuperVerification)
        {
            if (!_store.Complete(id, evidence, handoff, summary, verification.WeakEvidence))
                return Error("TODO_WRITE_FAILED", "完成状态落盘失败（队列可能被隔离或锁超时）");
            _store.AppendEvent("todo.completed", id, "agent",
                (verification.WeakEvidence ? "weakEvidence " : "") + (summary ?? ""));
            _host.Log($"[todo] {item.ShortId} 完成（weak={verification.WeakEvidence}）", "todo");
            Raise();
            return new JsonObject
            {
                ["ok"] = true,
                ["id"] = id,
                ["weakEvidence"] = verification.WeakEvidence,
                ["checks"] = checks,
            };
        }

        // 申请不等于完成：落 Review，由 Super agent 的 todo.complete 验证后才转 Done。
        if (!_store.RequestReview(id, evidence, handoff, summary, verification.WeakEvidence, "agent"))
            return Error("TODO_WRITE_FAILED", "完成申请落盘失败（队列可能被隔离或锁超时）");
        _host.Log($"[todo] {item.ShortId} 提交完成申请，等待 Super 验证（weak={verification.WeakEvidence}）", "todo");
        Raise();
        return new JsonObject
        {
            ["ok"] = true,
            ["id"] = id,
            ["status"] = "review",
            ["awaitingVerification"] = true,
            ["weakEvidence"] = verification.WeakEvidence,
            ["message"] = "完成申请已受理；Super agent 验证通过后才算 Done",
            ["checks"] = checks,
        };
    }

    /// <summary>todo_block：自报阻塞，停止自动输入。</summary>
    public JsonObject BlockTool(string id, string reason, string? need)
    {
        if (ActiveIdMismatch(id) is { } gate) return gate;
        var item = _store.Get(id);
        if (item is null) return Error("TODO_UNKNOWN_ID", "没有这个 id：" + id);
        if (string.IsNullOrWhiteSpace(reason)) return Error("TODO_BAD_ARGS", "reason 不能为空");
        if (item.Status == TodoStatus.Done)
            return Error("TODO_ALREADY_DONE", "该条目已完成");
        if (item.Status == TodoStatus.Review)
            return Error("TODO_AWAITING_VERIFICATION",
                "该条目已提交完成申请，等待 Super agent 验证；如需重做请让用户先点重试");
        var detail = string.IsNullOrWhiteSpace(need) ? reason : reason + "; needs a human: " + need;
        if (!_store.Block(id, detail, "agent")) return Error("TODO_WRITE_FAILED", "阻塞状态落盘失败");
        _host.Notify(new TodoNotification("TODO needs you", item.ShortId + " " + item.EffectiveTitle + ": " + detail,
            true, id));
        Raise();
        return new JsonObject { ["ok"] = true, ["id"] = id, ["blocked"] = true };
    }

    /// <summary>todo_append_check：agent 建议一条机器检查项。只会让完成更难（fail-closed）。</summary>
    public JsonObject AppendCheckTool(string id, TodoCheck check)
    {
        if (ActiveIdMismatch(id) is { } gate) return gate;
        // 命令类检查项由宿主 TaskRunner 执行，MCP 无人值守面拿不到用户授权：拒绝追加，仅允许文件类检查。
        if (check.Kind == TodoCheckKind.Command)
            return Error("TODO_PERMISSION_REQUIRED",
                "命令类检查项需要用户授权：todo_append_check 只接受 fileContains 检查项");
        if (_store.Get(id) is null) return Error("TODO_UNKNOWN_ID", "没有这个 id：" + id);
        if (!_store.AppendCheck(id, check)) return Error("TODO_WRITE_FAILED", "检查项落盘失败");
        Raise();
        return new JsonObject { ["ok"] = true, ["id"] = id, ["checks"] = check.Kind.ToString().ToLowerInvariant() };
    }

    // ───────────────────────────── MCP 分发 ─────────────────────────────

    /// <summary>
    /// <c>chatacp-todo</c> 端点的统一入口（由 <c>McpToolSurface</c> 转发）：解析参数并调用上面的工具实现。
    /// 写工具默认只对「当前进行中的条目」生效（§22.1 单 token 模型下的兜底）；
    /// <c>todo_complete</c> 例外，除 Pending / Cancelled 外都接受（见 <see cref="CompleteToolAsync"/>）。
    /// </summary>
    public Task<JsonObject> McpAsync(string name, JsonObject args, string caller, CancellationToken ct)
    {
        switch (name)
        {
            case "todo_list":
                return Task.FromResult(ListTool(Json.StrOf(args, "status"),
                    Json.IntOf(args, "limit") ?? 20, Json.IntOf(args, "offset") ?? 0));

            case "todo_get":
            {
                var id = Json.StrOf(args, "id");
                if (string.IsNullOrEmpty(id)) return Task.FromResult(Error("TODO_BAD_ARGS", "todo_get 需要 id"));
                return Task.FromResult(GetTool(id!));
            }

            case "todo_note":
            {
                var id = Json.StrOf(args, "id");
                if (string.IsNullOrEmpty(id)) return Task.FromResult(Error("TODO_BAD_ARGS", "todo_note 需要 id"));
                return Task.FromResult(NoteTool(id!, Json.StrOf(args, "text") ?? "",
                    Json.BoolOf(args, "addAsTodo") ?? false));
            }

            case "todo_complete":
            {
                var id = Json.StrOf(args, "id");
                if (string.IsNullOrEmpty(id)) return Task.FromResult(Error("TODO_BAD_ARGS", "todo_complete 需要 id"));
                var evidence = ParseEvidence(args["evidence"]);
                return CompleteToolAsync(id!, Json.StrOf(args, "summary"), Json.StrOf(args, "handoff"), evidence, ct);
            }

            case "todo_block":
            {
                var id = Json.StrOf(args, "id");
                if (string.IsNullOrEmpty(id)) return Task.FromResult(Error("TODO_BAD_ARGS", "todo_block 需要 id"));
                return Task.FromResult(BlockTool(id!, Json.StrOf(args, "reason") ?? "", Json.StrOf(args, "need")));
            }

            case "todo_append_check":
            {
                var id = Json.StrOf(args, "id");
                if (string.IsNullOrEmpty(id)) return Task.FromResult(Error("TODO_BAD_ARGS", "todo_append_check 需要 id"));
                if (args["check"] is not JsonObject node)
                    return Task.FromResult(Error("TODO_BAD_ARGS", "todo_append_check 需要 check 对象"));
                return Task.FromResult(AppendCheckTool(id!, ParseCheck(node)));
            }

            default:
                return Task.FromResult(Error("unknown-tool", "chatacp-todo 无此工具：" + name));
        }
    }

    /// <summary>写工具的统一前置：只允许操作当前进行中的条目。</summary>
    private JsonObject? ActiveIdMismatch(string id)
    {
        var current = _store.CurrentRunning();
        if (current is null)
            return Error("TODO_NOT_ACTIVE", "当前没有进行中的 TODO");
        if (!string.Equals(current.Id, id, StringComparison.Ordinal))
            return Error("TODO_NOT_ACTIVE", $"只有当前进行中的项（{current.ShortId}）接受写操作");
        return null;
    }

    private static IReadOnlyList<TodoEvidence> ParseEvidence(JsonNode? node)
    {
        var list = new List<TodoEvidence>();
        if (node is not JsonArray array) return list;
        foreach (var entry in array)
        {
            if (entry is not JsonObject o) continue;
            list.Add(new TodoEvidence
            {
                Kind = ParseEvidenceKind(Json.StrOf(o, "kind")),
                Path = Json.StrOf(o, "path"),
                Line = Json.IntOf(o, "line"),
                ExpectChangedSinceStart = Json.BoolOf(o, "expectChangedSinceStart") ?? true,
                Contains = Json.StrOf(o, "contains"),
                MinBytes = Json.IntOf(o, "minBytes"),
                Command = Json.StrOf(o, "command"),
                ExpectExit = Json.IntOf(o, "expectExit"),
                TimeoutMs = Json.IntOf(o, "timeoutMs"),
                Pattern = Json.StrOf(o, "pattern"),
                Paths = [.. (o["paths"] as JsonArray ?? []).Select(p => p?.GetValue<string>())
                    .Where(p => !string.IsNullOrEmpty(p)).Select(p => p!)],
                Expect = string.Equals(Json.StrOf(o, "expect"), "absent", StringComparison.OrdinalIgnoreCase)
                    ? TodoExpectation.Absent
                    : TodoExpectation.Present,
                Text = Json.StrOf(o, "text"),
            });
        }
        return list;
    }

    private static TodoEvidenceKind ParseEvidenceKind(string? kind) => kind switch
    {
        "file" => TodoEvidenceKind.File,
        "command" => TodoEvidenceKind.Command,
        "grep" => TodoEvidenceKind.Grep,
        _ => TodoEvidenceKind.Note,
    };

    private static TodoCheck ParseCheck(JsonObject o) => new()
    {
        Kind = string.Equals(Json.StrOf(o, "kind"), "fileContains", StringComparison.OrdinalIgnoreCase)
            ? TodoCheckKind.FileContains
            : TodoCheckKind.Command,
        Command = Json.StrOf(o, "command"),
        ExpectExit = Json.IntOf(o, "expectExit"),
        Path = Json.StrOf(o, "path"),
        Pattern = Json.StrOf(o, "pattern"),
        Expect = string.Equals(Json.StrOf(o, "expect"), "absent", StringComparison.OrdinalIgnoreCase)
            ? TodoExpectation.Absent
            : TodoExpectation.Present,
    };

    private void Raise() => Changed?.Invoke();

    /// <summary>队列被页面 / Super agent 命令等外部路径修改后，通知订阅方（页面 / 监视器）刷新。</summary>
    public void NotifyExternalChange() => Raise();

    private static JsonObject Error(string code, string message) => new()
    {
        ["ok"] = false,
        ["error"] = code,
        ["message"] = message,
    };

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
