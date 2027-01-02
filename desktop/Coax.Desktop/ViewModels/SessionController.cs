using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.ViewModels;

/// <summary>磁盘历史回放结果：显式区分「没有档案」「已回填」「读尾失败」。</summary>
public enum TranscriptReplayStatus
{
    /// <summary>没有可读的 <c>updates.jsonl</c>：调用方走 agent 全量回放。</summary>
    NoArchive,

    /// <summary>已从磁盘回填会话流。</summary>
    Restored,

    /// <summary>读尾失败（未应用任何行）：调用方必须决定 agent 正文回放与分页边界。</summary>
    ReadFailed,
}

/// <summary>回放结果：<paramref name="Applied"/> 为从磁盘应用的事件条数。</summary>
public readonly record struct TranscriptReplayResult(TranscriptReplayStatus Status, int Applied)
{
    public static TranscriptReplayResult NoArchive => new(TranscriptReplayStatus.NoArchive, 0);
}

/// <summary>
/// 会话的控制层：创建 / 载入 / 发送三段编排，加上每个会话自己的更新入队与时间片排空、回放收尾、输入队列续跑。
/// <para>
/// 视图模型只负责「把一条更新渲染成行」和界面钩子；「什么时候起进程、按什么顺序 new / load、
/// 什么时候发送、何时让出 UI、何时收尾」都在这里，会话切换不影响这个归属。
/// 排空门闩与积压告警的状态也归控制器所有，不再散落在视图模型与运行时对象上。
/// </para>
/// </summary>
public sealed class SessionController
{
    private readonly IUiDispatcher _ui;
    private readonly UiWorkScheduler? _workScheduler;
    // B4-2：未显式注入时保持原行为，调用点读取当前静态调度器（宿主/测试替换 UiWorkScheduler.Ui 仍生效）。
    private UiWorkScheduler WorkScheduler => _workScheduler ?? UiWorkScheduler.Ui;
    /// <summary>
    /// 一次发送的附图合计上限（对齐 ChatACP <c>MAX_TOTAL_IMAGE_BYTES = 16 MiB</c>）：
    /// 超过时整条发送被拒，不能静默抽稀（用户以为图发出去了，实际少了）。
    /// </summary>
    public const long MaxTotalImageBytes = 16L * 1024 * 1024;

    private readonly ISessionControllerHost _host;
    // B4-2：组合接口一次转型取得五个窄接口引用，调用点按职责分组。
    private readonly ISessionUpdateSink _update;
    private readonly ISessionDiagnostics _diag;
    private readonly ISessionLeaderHost _leader;
    private readonly ISessionUiBridge _uiBridge;
    private readonly ISessionLifecycleHost _lifecycle;
    private readonly CancellationTokenSource _deferredCts = new();
    private int _disposed;
    private int _flushScheduled;
    private int _draining;
    private bool _backlogWarned;
    private long _lastFlushTick;
    private int _flushRetry;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>C-27：会话封口时取消延迟刷新 / 重试 / 等待，避免关闭后回调仍在投递。</summary>
    public void CancelPendingWork()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _deferredCts.Cancel(); } catch (ObjectDisposedException) { /* 按约定不释放 */ }
    }

    // 分配 / 耗时诊断（perf 探针读取）：仅 COAX_START_TRACE 或 DiagSamplingEnabledForTest 开启时采样，
    // 关闭时热路径只累加计数，不调用 GC.GetTotalAllocatedBytes / Stopwatch。
    // 分离「更新应用（JSON / 行对象）」与「流式落盘 + 渲染通知」两条通路的分配量。
    private static int _diagSamplingForTest;
    private static long _allocProbeCallsForTest;

    /// <summary>测试 / 探针：显式开启分配采样，并统计 GC.GetTotalAllocatedBytes 调用次数（C-11）。</summary>
    internal static bool DiagSamplingEnabledForTest
    {
        get => Volatile.Read(ref _diagSamplingForTest) != 0;
        set => Interlocked.Exchange(ref _diagSamplingForTest, value ? 1 : 0);
    }

    internal static long AllocProbeCallsForTest => Interlocked.Read(ref _allocProbeCallsForTest);

    private static bool DiagMetricsEnabled => StartTrace.Enabled || DiagSamplingEnabledForTest;

    /// <summary>分配采样入口：关闭时直接返回 0，不调用 GC.GetTotalAllocatedBytes。</summary>
    private static long SampleAllocatedBytes(bool enabled)
    {
        if (!enabled) return 0;
        Interlocked.Increment(ref _allocProbeCallsForTest);
        return GC.GetTotalAllocatedBytes(precise: false);
    }

    internal long DiagApplyAllocBytes;
    internal double DiagApplyMs;
    internal int DiagApplyCount;
    internal long DiagFlushAllocBytes;
    internal double DiagFlushMs;
    internal int DiagFlushCount;

    internal void ResetDiag()
    {
        DiagApplyAllocBytes = 0;
        DiagApplyMs = 0;
        DiagApplyCount = 0;
        DiagFlushAllocBytes = 0;
        DiagFlushMs = 0;
        DiagFlushCount = 0;
    }

    /// <summary>真实用户回合序号（宿主注入的通知不占号）。</summary>
    private int _userTurnSeq;

    /// <summary>最近一条已完成的真实用户回合（编排细调的立即命中路径）。</summary>
    private UserTurnRecord? _lastUserTurn;

    /// <summary>等待「序号更大的用户回合」的挂起请求（超时即移除）。</summary>
    private readonly object _userTurnGate = new();
    private readonly List<(int After, TaskCompletionSource<UserTurnRecord?> Tcs)> _userTurnWaiters = [];

    public SessionController(SessionRuntime runtime, ISessionControllerHost host, IUiDispatcher? ui = null,
        UiWorkScheduler? workScheduler = null)
    {
        _update = host;
        _diag = host;
        _leader = host;
        _uiBridge = host;
        _lifecycle = host;
        Runtime = runtime;
        _host = host;
        _ui = ui ?? UiDefaults.Ui;
        _workScheduler = workScheduler;
    }

    public SessionRuntime Runtime { get; }

    /// <summary>当前真实用户回合序号（编排细调的基线）。</summary>
    public int UserTurnSeq => Volatile.Read(ref _userTurnSeq);

    /// <summary>
    /// 等待序号大于 <paramref name="afterSeq"/> 的真实用户回合结束；超时返回 null。
    /// 最近一条已完成的回合会被立即返回，避免「回合比等待先完成」时丢采纳。
    /// </summary>
    public Task<UserTurnRecord?> WaitForUserTurnAsync(int afterSeq, int timeoutMs)
    {
        lock (_userTurnGate)
        {
            if (_lastUserTurn is { } last && last.Seq > afterSeq)
                return Task.FromResult<UserTurnRecord?>(last);
            var tcs = new TaskCompletionSource<UserTurnRecord?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiter = (afterSeq, tcs);
            _userTurnWaiters.Add(waiter);
            _ = Task.Delay(Math.Max(1_000, timeoutMs), _deferredCts.Token).ContinueWith(t =>
            {
                lock (_userTurnGate)
                {
                    if (_userTurnWaiters.Remove(waiter)) tcs.TrySetResult(null);
                }
            }, TaskScheduler.Default);
            return tcs.Task;
        }
    }

    private void NoteUserTurn(UserTurnRecord record)
    {
        List<(int After, TaskCompletionSource<UserTurnRecord?> Tcs)> ready;
        lock (_userTurnGate)
        {
            _lastUserTurn = record;
            ready = _userTurnWaiters.Where(w => record.Seq > w.After).ToList();
            foreach (var waiter in ready) _userTurnWaiters.Remove(waiter);
        }
        foreach (var waiter in ready) waiter.Tcs.TrySetResult(record);
    }

    // ───────────────────────────── 创建 ─────────────────────────────

    /// <summary>
    /// 新建一个会话运行时并激活它。<paramref name="loadSessionId"/> 非空时走 session/load：
    /// 历史会话以新会话项打开，重放行落在它自己的集合里，不覆盖当前会话流。
    /// <para>
    /// <paramref name="replacing"/> 是同一会话的恢复（回收后再激活）：沿用原 agent 预设与本地标签，
    /// 新连接成功后才把它换出列表；失败时新运行时撤掉，旧项与它的排队消息保持原样。
    /// 返回 false 表示没有起进程（进程额度已满 / 启动失败），调用方据此保持原状态。
    /// </para>
    /// </summary>
    /// <returns>建好的会话运行时；null 表示没有起进程（额度已满 / 启动失败）。</returns>
    /// <summary>主从工作区 Master 会话使用 master 身份（可调用 chatacp-master），其余会话仍是 primary。</summary>
    private static string McpRoleFor(SessionRuntime runtime) =>
        string.Equals(runtime.SlotRole, "master", StringComparison.Ordinal) ? "master" : "primary";

    public static async Task<SessionRuntime?> CreateAsync(ISessionControllerHost host, WorkspaceState workspace,
        string? loadSessionId, string? title = null, string? autoRunPrompt = null,
        SessionRuntime? replacing = null, AgentPreset? agentPreset = null,
        IReadOnlyDictionary<string, string>? extraEnv = null, Coax.Desktop.SessionControllerFactory? sessionControllers = null,
        string? boundDirectory = null, string? slotName = null, string? slotRole = null, bool activate = true,
        Action<SessionRuntime>? onSessionIdentitySet = null, bool replaceWithNewSession = false)
    {
        var freshReplacement = replaceWithNewSession && replacing is not null && loadSessionId is null;
        StartTrace.Mark($"session.create load={loadSessionId ?? "-"} auto={(string.IsNullOrEmpty(autoRunPrompt) ? "-" : "yes")} replacing={replacing?.LocalId ?? "-"} fresh={(freshReplacement ? 1 : 0)} ws={workspace.Cwd} bound={boundDirectory ?? "-"} slot={slotName ?? "-"}");
        var executionDir = !string.IsNullOrWhiteSpace(boundDirectory)
            ? boundDirectory!
            : freshReplacement
                ? workspace.Cwd
                : replacing?.ExecutionCwd is { Length: > 0 } inherited
                    ? inherited
                    : workspace.Cwd;
        // 预设与启动配置必须在任何 await 之前从发起方工作区取：等待进程额度期间用户可能切走工作区。
        // 后台工作区建会话时不能读页头当前值（那是另一个工作区的选择）。
        // 自动驾驶显式带 preset：与页头选择无关，也不回写页头。
        var preset = agentPreset
                     ?? (freshReplacement ? null : replacing?.AgentPreset)
                     ?? workspace.SelectedAgent
                     ?? host.CurrentAgentPreset;
        // 客户端级硬上限：所有驻留工作区的会话一起算，先回收空闲会话，仍无位置就不起进程。
        // 不在这里 ConfigureAwait(false)：紧接着要改会话列表与活动会话，必须留在 UI 线程。
        if (!await host.EnforceSessionCapAsync(needSlot: true))
        {
            if (replacing is not null) replacing.Rehydrating = false;
            host.OnSessionCapReached(showToast: true);
            return null;
        }
        // 进程额度与每会话内存预算一起占：字节预算满时和进程满额走同一条失败 / 回收路径。
        if (!ProcessBudget.Shared.TryAcquire(out var lease, SessionMemoryBudget.PerSessionReservedBytes))
        {
            if (replacing is not null) replacing.Rehydrating = false;
            host.OnSessionCapReached(showToast: false);
            return null;
        }

        host.RememberAgentPreset(workspace, preset);
        // 恢复沿用原启动配置（模型 / 强度 / 参数 / 环境 / 能力位）；新建会话（含原地替换的新对话）读当前界面。
        var profile = freshReplacement
            ? host.BuildLaunchProfile(workspace, preset)
            : replacing?.LaunchProfile?.WithLog(host.PostAgentLog)
              ?? host.BuildLaunchProfile(workspace, preset);
        if (extraEnv is { Count: > 0 }) profile = profile.WithExtraEnv(extraEnv);
        if (!string.Equals(profile.Cwd, executionDir, StringComparison.OrdinalIgnoreCase))
            profile = profile.WithCwd(executionDir);
        var runtime = new SessionRuntime
        {
            LocalId = replacing?.LocalId ?? host.NextSessionLocalId(workspace),
            Workspace = workspace,
            Session = new GrokSession(profile),
            AgentName = preset?.DisplayName ?? host.AgentText,
            Title = freshReplacement ? title ?? "" : title ?? replacing?.Title ?? "",
            AgentPreset = preset,
            LaunchProfile = profile,
            ProcessLease = lease,
            SlotRole = slotRole ?? replacing?.SlotRole ?? "",
            SlotName = slotName ?? replacing?.SlotName ?? "",
            BoundDirectory = executionDir,
            SuppressActivation = !activate || (!freshReplacement && replacing?.SuppressActivation == true),
        };
        // 载入路径先登记目标身份；新建会话等 session/new 返回后再落定。
        if (loadSessionId is { Length: > 0 } initialLoad)
        {
            runtime.SetSessionId(initialLoad);
            runtime.BeginLoad(initialLoad);
        }
        runtime.Controller = sessionControllers is null
            ? new SessionController(runtime, host)
            : sessionControllers.Create(runtime, host);
        var replaceIndex = -1;
        SystemRow? replayNotice = null;
        // C-20：try 覆盖注册 / 回放 / 启动 / 就绪全过程；任何一步失败都由同一清理函数收尾。
        try
        {
            // 恢复路径：旧项先离开列表（对象保留到新连接成功），失败时按原位放回。
            replaceIndex = replacing is null ? -1 : host.DetachReplacingRuntime(workspace, replacing);
            host.RegisterRuntime(workspace, runtime);
            // session/load 会把整段历史逐条推回来：回放期间挂起逐条滚动/轨迹重建，
            // 更新改走批量队列（见 Hook / FlushUpdates），收尾时一次补全。
            // 历史正文直接取 Grok 的 updates.jsonl：先按尾部窗口重建会话流，再让 agent 只恢复上下文。
            var replayResult = TranscriptReplayResult.NoArchive;
            if (loadSessionId is not null)
            {
                runtime.Transcript = GrokTranscriptLog.Open(loadSessionId, executionDir);
                if (runtime.Transcript is not null)
                    // agent 载入会把整段历史再推一遍：读尾失败时游标归 0，避免磁盘分页重复读尾部。
                    replayResult = await runtime.Controller.ReplayTranscriptAsync(loadSessionId, agentReplaysBody: true)
                        .ConfigureAwait(true);
            }
            var restored = replayResult.Applied;
            var replayReadFailed = replayResult.Status == TranscriptReplayStatus.ReadFailed;
            runtime.Replaying = loadSessionId is not null && restored == 0;
            runtime.ReplayLabel = restored > 0 ? "Resuming session history" : "Loading session history";
            if (restored > 0) runtime.SuppressReplay = true;
            // 回放期间会话流是空的，窗口看起来像「卡死」：先放一行可见提示，收尾时移除。
            // 本地历史已回填时不加提示（行已经在屏幕上）。
            replayNotice = loadSessionId is null || restored > 0
                ? null
                : replayReadFailed
                    ? new SystemRow("Grok 会话档案读取失败，本次由 agent 重放历史…")
                    : new SystemRow("正在载入历史会话…（重放历史消息）");
            host.OnSessionStarting(workspace, runtime, replayNotice);
            // 进度浮条从第一秒就开始走：条数为 0 时也给秒数，避免「屏幕上什么都没变」。
            if (loadSessionId is not null && restored == 0) host.BeginReplayBanner(workspace, runtime);

            // 归档器必须在 Hook 之前建好：Hook 里的报文分发按 `_wireLog` 是否就绪决定要不要同时落盘。
            host.EnsureWireLog();

            host.HookSession(runtime);
            // 回填的本地历史在 Hook 之后才进渲染窗口：整窗重建一次，不逐行走追加 / 未读路径。
            if (restored > 0) host.RebuildDisplayWindow(runtime);
            // C-21：SDK 调用内部自行 ConfigureAwait(false)；本方法续体必须留在 UI 线程（写绑定状态）。
            await runtime.Session!.StartAsync().ConfigureAwait(true);
            // 宿主不可用时界面必须可见：否则「进程隔离」被静默降级成同进程 stdio。
            // 共享 leader 也是进程外通道，不应误报成回退。
            var isolated = runtime.Session!.AgentIsolated;
            StartTrace.Mark($"agent.transport isolated={(isolated ? 1 : 0)} " +
                $"host={(runtime.Session!.HostTransportActive ? 1 : 0)} leader={(runtime.Session!.LeaderAttached ? 1 : 0)}");
            if (profile.HostTransport && !isolated)
                host.OnHostTransportFallback("ACP host unavailable; the agent fell back to in-process stdio (works, but isolation is reduced)");
            StartTrace.Mark("agent.started");
            // 载入入口的门槛是「有在跑的 agent」：进程起来后要立刻重算一次。
            host.QueueAgentAvailabilityRefresh();

            // 真正起 agent 才启动 MCP 宿主并分配端口；mcpServers 的 URL 必须在它之后才构造。
            await host.EnsureServicesAsync(workspace).ConfigureAwait(true);
            StartTrace.Mark("services.ready");

            // session/new 与 session/load 共用同一份 mcpServers：载入的会话也要带宿主 MCP 工具
            //（primary 按角色过滤；gate 见 McpToolSurface.FilterServers）。
            // 恢复时按原预设过滤，不跟随页头当前选择。
            var mcpServers = host.BuildSessionMcpServers(workspace, McpRoleFor(runtime), preset);
            host.SetMcpSessionSummary(workspace, mcpServers);
            if (loadSessionId is null)
            {
                await runtime.Session!.NewSessionAsync(mcpServers).ConfigureAwait(true);
                StartTrace.Mark($"session.new.returned id={runtime.Session!.SessionId}");
                // 新会话的正文由 Grok 自己落盘（updates.jsonl），COAX 侧不另存一份。
            }
            else
            {
                StartTrace.Mark("session.load.begin");
                await runtime.Session!.LoadSessionAsync(loadSessionId, mcpServers).ConfigureAwait(true);
                StartTrace.Mark("session.load.returned");
            }

            // load 与 new 都以返回的 id 为准：Grok 的 load 顶层为空，真值在 _meta.sessionId。
            runtime.SetSessionId(runtime.Session!.SessionId ?? "");
            // 主从工作区槽位绑定必须先于「ready」可见：否则就绪瞬间外部操作会读到未绑定的槽位。
            onSessionIdentitySet?.Invoke(runtime);
            // C-22：leader 共享后端先确认归属再继续；未取得属主时不向 leader 发 session/cancel，
            // 避免打断另一窗口正在驱动的同一会话（接管仲裁最多等待旧属主 3 s）。
            var claimed = await ClaimLeaderForLoadedSessionAsync(host, runtime).ConfigureAwait(true);
            // 载入已返回：之后按正式 sessionId 命中，载入中的临时键撤掉。
            runtime.FailLoad();
            var loadFallback = runtime.Session!.LastLoadFellBack ? runtime.Session!.LastLoadError : null;

            var version = runtime.Session!.InitializeResult?.AgentVersion ?? "?";
            await host.ApplySessionReadyAsync(workspace, runtime, loadSessionId, loadFallback, version, replayNotice)
                .ConfigureAwait(true);

            // 载入即接管：上一任属主遗留的回合会挡住新的 session/prompt（见 SettleLoadedTurnAsync）。
            if (loadSessionId is not null && loadFallback is null)
                await SettleLoadedTurnIfClaimedAsync(host, runtime, claimed).ConfigureAwait(true);

            await host.RefreshBillingAsync(runtime.Session).ConfigureAwait(true);
            // 不在每次建会话后全量重扫磁盘：历史面板打开 / 刷新键 / LiveSessionsChanged 才扫。
            await host.RefreshHistoryIfOpenAsync(workspace).ConfigureAwait(true);

            // 取证钩子：模拟「附件按钮选中了某个文件」，走同一条 @路径 插入路径。
            host.InsertAttachedPathIfRequested();

            if (!string.IsNullOrWhiteSpace(autoRunPrompt) && host.IsActive(runtime))
            {
                await runtime.Controller.SendAsync(autoRunPrompt!.Trim()).ConfigureAwait(true);
            }

            // 恢复成功才退役旧项：新连接已经可用，排队消息与续跑计数迁到新会话。
            // 原地新对话替换：旧会话是另一个会话，完整关闭释放进程与句柄，不迁移旧队列。
            if (replacing is not null)
            {
                if (freshReplacement)
                    await host.RetireReplacedForNewSessionAsync(workspace, replacing, runtime).ConfigureAwait(true);
                else
                    await host.RetireReplacedRuntimeAsync(workspace, replacing, runtime).ConfigureAwait(true);
            }
            return runtime;
        }
        catch (Exception ex)
        {
            await CleanupFailedRuntimeAsync(host, workspace, runtime, loadSessionId, replacing, replaceIndex,
                ex, replayNotice, freshReplacement).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// C-20：启动失败统一清理。顺序：解绑会话事件 → 关闭本次新建的会话（仅 session/new 成功时）→
    /// 封口并释放待应用队列 → 释放 leader 归属与进程额度 → 停 / 释放进程 → 从工作区摘掉并还原替换项。
    /// </summary>
    private static async Task CleanupFailedRuntimeAsync(ISessionControllerHost host, WorkspaceState workspace,
        SessionRuntime runtime, string? loadSessionId, SessionRuntime? replacing, int replaceIndex,
        Exception ex, SystemRow? replayNotice, bool freshReplacement = false)
    {
        try { host.UnhookSession(runtime); } catch (Exception) { /* 会话可能尚未挂接 */ }
        // 失败回滚边界（设计 2026-12-18 §8）：只关闭本次 session/new 成功新建的会话；
        // session/load 的目标会话可能属旧会话 / 另一窗口，绝不关闭。
        if (loadSessionId is null && !string.IsNullOrEmpty(runtime.SessionId))
            await CloseFailedNewSessionAsync(host, runtime).ConfigureAwait(false);
        runtime.ClosePendingUpdates();
        try { host.ReleaseLeaderSession(runtime); } catch (Exception) { /* best effort */ }
        runtime.ProcessLease?.Dispose();
        runtime.ProcessLease = null;
        try { await runtime.Session!.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
        try { await runtime.Session!.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        // C-15：载入途中已在 CreateAsync 打开档案；失败清理一并释放句柄与后台索引，不留给 GC。
        runtime.ResetTranscript();
        await host.DetachFailedRuntimeAsync(workspace, runtime).ConfigureAwait(false);
        host.OnSessionStartFailed(workspace, runtime, ex, replayNotice);
        if (replacing is not null)
        {
            if (freshReplacement)
                await host.RestoreReplacedForNewSessionFailedAsync(workspace, replacing, replaceIndex, ex)
                    .ConfigureAwait(false);
            else
                await host.RestoreReclaimedRuntimeAsync(workspace, replacing, replaceIndex, ex).ConfigureAwait(false);
        }
    }
    /// <summary>
    /// 启动失败回滚：仅当本次 session/new 已返回 sessionId 时向 leader 发 session/close，
    /// 从不抛出，不覆盖原始启动错误（设计 2026-12-18 §5.5）。
    /// </summary>
    private static async Task CloseFailedNewSessionAsync(ISessionControllerHost host, SessionRuntime runtime)
    {
        string outcome;
        try
        {
            outcome = runtime.Session is null
                ? "skipped"
                : await runtime.Session.CloseSessionAsync(GrokSession.LeaderCloseTimeoutMs).ConfigureAwait(false);
        }
        catch (Exception)
        {
            outcome = "error";
        }
        runtime.LeaderClosed = true;
        if (outcome == "skipped") return;
        StartTrace.Mark($"leader.close reason=startFail sid={runtime.SessionId} outcome={outcome}");
        host.PostAgentLog($"[leader-close] sid={runtime.SessionId} outcome={outcome} reason=startFail");
    }

    /// <summary>
    /// 从 Grok 的 <c>updates.jsonl</c> 尾部窗口重建会话流：与 live 回放共用
    /// <see cref="ISessionControllerHost.ApplyUpdate"/>，按 8 ms 时间片让出 UI。
    /// 返回结果显式区分「没有档案」「已回填」「读尾失败」，调用方据此决定 agent 回放策略。
    /// <paramref name="targetSessionId"/> 是本次回放代表的会话（显式传入；为 null 时取档案自己的 id）；
    /// 调用方已登记同一目标时沿用其身份，否则本次临时登记、结束统一复位。
    /// <paramref name="agentReplaysBody"/> 为 true 表示读尾失败后调用方会采信 agent 全量回放正文。
    /// </summary>
    public async Task<TranscriptReplayResult> ReplayTranscriptAsync(string? targetSessionId = null,
        bool agentReplaysBody = false)
    {
        if (Runtime.Transcript is not { } log) return TranscriptReplayResult.NoArchive;
        var target = string.IsNullOrEmpty(targetSessionId) ? log.SessionId : targetSessionId;
        // 档案与目标不是同一条会话：不能把别的历史铺进这条会话流。
        if (!string.IsNullOrEmpty(targetSessionId) && log.SessionId is { Length: > 0 } archiveSession
            && !string.Equals(archiveSession, targetSessionId, StringComparison.Ordinal))
        {
            _diag.PostAgentLog($"[session] 档案会话 {archiveSession} 与载入目标 {targetSessionId} 不一致，跳过回放");
            return TranscriptReplayResult.NoArchive;
        }
        // 运行时可能还挂着上一会话的 id（session/load 复用连接）：回放行会被按会话路由整批丢弃。
        // 调用方已登记身份（载入在飞 / 新建载入）时沿用；否则只为本次回放临时登记，收尾复位。
        var scoped = Runtime.LoadingSessionId.Length == 0 && !string.IsNullOrEmpty(target);
        if (scoped) Runtime.BeginLoad(target!);
        try
        {
            TranscriptSlice slice;
            // 先取长度再读尾；catch 里不得再碰 log.Length（档案 Open 后被删除 / 权限变化会让长度读取本身抛错）。
            var tailLength = 0L;
            try
            {
                tailLength = log.Length;
                slice = log.ReadTail(tailLength);
            }
            catch (Exception ex)
            {
                _diag.PostAgentLog($"[session] 读取 Grok 档案失败 {log.Path}：{ex.Message}");
                Runtime.TranscriptCursor = tailLength;
                Runtime.TranscriptPageEnd = tailLength;
                Runtime.OnTranscriptTailReadFailed(agentReplaysBody);
                return new TranscriptReplayResult(TranscriptReplayStatus.ReadFailed, 0);
            }

            if (slice.Failed)
            {
                // 尾部窗口连一条完整行都没拿到（回退扩读耗尽）：不能把扫描起点当成页首游标写回，
                // 否则会跳过其后的内容。先保留尾页位置作为磁盘重试点；
                // 若调用方随后采信 agent 全量回放，则把游标归 0，避免尾部事件被再读一遍。
                _diag.PostAgentLog($"[session] Grok 档案尾部读取失败（未应用任何行）：{log.Path} " +
                                   $"cursor={Runtime.TranscriptCursor} tail={slice.PageEnd}");
                Runtime.TranscriptCursor = slice.PageEnd;
                Runtime.TranscriptPageEnd = slice.PageEnd;
                Runtime.OnTranscriptTailReadFailed(agentReplaysBody);
                return new TranscriptReplayResult(TranscriptReplayStatus.ReadFailed, 0);
            }

            Runtime.Replaying = true;
            Runtime.ReplayCount = 0;
            // 游标先落到尾页起点：补齐 / 预算裁剪都从这里继续向前读。
            Runtime.TranscriptCursor = slice.StartOffset;
            Runtime.TranscriptPageEnd = slice.PageEnd;
            var sliceWatch = System.Diagnostics.Stopwatch.StartNew();
            var applied = 0;
            for (var i = 0; i < slice.Count; i++)
            {
                if (slice.ParseAt(i) is not { } update) continue;
                var firstNew = Runtime.Rows.Count;
                var sourceOffset = slice.OffsetOf(i);
                _update.ApplyUpdate(Runtime, update);
                // 这一条事件物化出的行都记下源偏移：预算裁头行时游标能推进到最早保留行。
                for (var r = firstNew; r < Runtime.Rows.Count; r++) Runtime.Rows[r].SourceOffset = sourceOffset;
                applied++;
                if (sliceWatch.Elapsed.TotalMilliseconds < UiWorkScheduler.SliceBudgetMs) continue;
                sliceWatch.Restart();
                FlushStreamingRows(Runtime);
                Runtime.EnforceRowBudget(force: true);
                await WorkScheduler.YieldBelowInputAsync().ConfigureAwait(true);
            }
            FlushStreamingRows(Runtime);
            Runtime.AssistantRow?.FinalizeStreaming();
            Runtime.EnforceRowBudget(force: true);
            // 尾部窗口可能只截到最近 1–2 个用户回合：从更早的页补齐到 3 个，
            // 保证「最近 3 个用户回合不折叠」在载入历史会话时同样成立（文档 §1 R3）。
            if (Runtime.Rows.OfType<UserRow>().Count() < SessionRuntime.HistoryProtectedTurns)
                _update.BackfillLoadedHistory(Runtime, SessionRuntime.HistoryProtectedTurns);
            Runtime.EnforceRowBudget(force: true);
            // session/load 稍后会把整段历史再推一遍：屏幕上这份来自磁盘，重放行丢弃。
            Runtime.SuppressReplay = true;
            StartTrace.Mark($"transcript.replay applied={applied} rows={Runtime.Rows.Count} " +
                            $"chars={Runtime.RowChars} start={slice.StartOffset} cursor={Runtime.TranscriptCursor} " +
                            $"heapMb={GC.GetTotalMemory(false) / 1048576} privMb={MemoryGuard.PrivateMb}");
            return new TranscriptReplayResult(TranscriptReplayStatus.Restored, applied);
        }
        finally
        {
            if (scoped) Runtime.FailLoad();
        }
    }

    // ───────────────────────────── 载入 ─────────────────────────────

    /// <summary>
    /// 在已启动的 ACP 连接上发 <c>session/load</c>：同一个 agent 进程换一条会话。
    /// 对齐 ChatACP <c>SessionController.loadSession</c>（复用当前 agent、先清空会话流再重放）；
    /// 一个连接同时只有一条「当前会话」，所以载入会替换该运行时原先的会话。
    /// <paramref name="replay"/> 为 false 时丢弃回放行，只装上下文（免重放续会）。
    /// </summary>
    public async Task LoadAsync(string sessionId, string title, bool replay)
    {
        var runtime = Runtime;
        if (runtime.Busy)
        {
            _lifecycle.OnLoadRejectedBusy();
            return;
        }

        // 同一条连接只保留一条当前会话：换会话前把会话流与回合状态清空（对齐 ChatACP 的 clearChat）。
        _lifecycle.PrepareLoadState(runtime);
        // 载入身份在入口显式登记：回放行同样经过视图模型的按会话路由，
        // 晚于回放再写会把整段历史当成旧会话的迟到更新丢掉。重复点同一条历史只切视图。
        runtime.BeginLoad(sessionId);
        // 历史正文的唯一来源是 Grok 的 updates.jsonl：按尾部窗口重建会话流。
        runtime.Transcript = GrokTranscriptLog.Open(sessionId, runtime.ExecutionCwd);
        var replayResult = runtime.Transcript is null
            ? TranscriptReplayResult.NoArchive
            // 读尾失败时按本次是否采信 agent 正文决定分页边界（见 OnTranscriptTailReadFailed）。
            : await runtime.Controller!.ReplayTranscriptAsync(sessionId, agentReplaysBody: replay).ConfigureAwait(true);
        var restored = replayResult.Applied;
        var replayReadFailed = replayResult.Status == TranscriptReplayStatus.ReadFailed;
        // 抑制标记按会话记：并行载入时另一条会话的收尾不会把它清掉。
        // 档案已重建会话流时，session/load 的重放行一律丢弃；没有档案时按 resume 语义决定。
        if (restored == 0) _lifecycle.SetReplaySuppression(runtime, suppress: !replay);
        // 回放期间挂起逐条滚动 / 轨迹重建；回放行先入队，收尾时一次排空。
        // 本地历史已回填时没有回放，直接按正常窗口显示。
        runtime.Replaying = replay || restored == 0;
        // 回放期不结算 auto-continue，回合缓冲不留上一回合的正文。
        runtime.TurnAssistant.Clear();
        runtime.TurnAssistantText = "";
        runtime.TurnFinalText = "";
        runtime.ReplayCount = 0;
        runtime.ReplayLabel = replay ? "Loading session history" : "Resuming session history";
        runtime.StatusPill = "Starting";
        runtime.StatusState = "running";
        runtime.StatusText = replay ? "Loading session history…" : "Resuming session history…";
        if (_leader.IsActive(runtime)) _lifecycle.ApplyRuntimeStatus(runtime);
        _lifecycle.UpdateReplayBanner();
        // 回放期会话流是空的，先给一行可见提示，收尾时移除；本地历史已回填时不加提示。
        var notice = restored > 0
            ? new SystemRow("已从 Grok 会话档案恢复最近消息，正在续接上下文…")
            : replayReadFailed
                ? new SystemRow(replay
                    ? "Grok 会话档案读取失败，本次由 agent 重放历史…"
                    : "Grok 会话档案读取失败，未能恢复最近消息（可点「显示更早」重试）")
                : new SystemRow(replay
                    ? "正在载入历史会话…（重放历史消息）"
                    : "正在续接历史会话…（装载上下文）");
        runtime.Rows.Add(notice);
        if (restored > 0) _update.RebuildDisplayWindow(runtime);
        StartTrace.Mark($"session.load.in-agent local={runtime.LocalId} target={sessionId} replay={(replay ? 1 : 0)}");

        try
        {
            // 归属工作区决定 MCP 服务器集合：runtime 未挂工作区时显式回退当前工作区并留日志，
            // 不把「静默塞进别人的作用域」藏在 ?? 里。
            var workspace = runtime.Workspace;
            if (workspace is null)
            {
                workspace = _lifecycle.Workspace;
                _diag.PostAgentLog($"[session] {runtime.LocalId} 缺工作区归属，session/load 的 MCP 服务器回退 {workspace.WorkspaceId}");
            }
            await runtime.Session!.LoadSessionAsync(sessionId,
                    _lifecycle.BuildSessionMcpServers(workspace, McpRoleFor(runtime), runtime.AgentPreset))
                .ConfigureAwait(false);
            await _lifecycle.ApplyLoadCompletedAsync(runtime, sessionId, title, replay, notice).ConfigureAwait(false);
            // C-22：先确认 leader 归属再决定是否打断遗留回合；未取得属主时不向 leader 发 session/cancel，
            // 避免打断另一窗口正在驱动的同一会话。
            var claimed = await ClaimLeaderForLoadedSessionAsync(_host, runtime, sessionId).ConfigureAwait(true);
            // 载入即接管：上一任属主遗留的回合会挡住新的 session/prompt（见 SettleLoadedTurnAsync）。
            if (!runtime.Session!.LastLoadFellBack && claimed)
                await SettleLoadedTurnAsync(_host, runtime).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 载入失败不会走 FinishReplay；撤掉本会话的收尾待办，别的会话不受影响。
            MemoryGuard.CancelFinishCollect(runtime.SessionKey);
            await _lifecycle.ApplyLoadFailedAsync(runtime, ex, notice).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// C-22：载入路径确认 leader 归属；非 leader 会话直接返回 true，未取得属主时记日志并返回 false。
    /// </summary>
    internal static async Task<bool> ClaimLeaderForLoadedSessionAsync(ISessionControllerHost host, SessionRuntime runtime,
        string? sessionId = null)
    {
        if (runtime.Session!.LeaderAddress is null) return true;
        var claimed = await Task.Run(() => host.ClaimLeaderSession(runtime)).ConfigureAwait(true);
        if (!claimed)
            host.PostAgentLog($"[session] {runtime.LocalId} 未取得 leader 会话归属（{sessionId ?? runtime.SessionId}），跳过载入后打断");
        return claimed;
    }

    /// <summary>C-22：只在取得 leader 归属时执行载入后打断（session/cancel）；未取得属主时不发 cancel。</summary>
    internal static async Task<bool> SettleLoadedTurnIfClaimedAsync(ISessionControllerHost host, SessionRuntime runtime, bool claimed)
    {
        if (!claimed) return false;
        await SettleLoadedTurnAsync(host, runtime).ConfigureAwait(true);
        return true;
    }

    /// <summary>
    /// 载入即接管：载入的会话若还留着上一任客户端的未结束回合，agent 会把随后到达的
    /// <c>session/prompt</c> 静默挂起，直到它收到 <c>session/cancel</c> 才放行
    /// （真机：载入历史会话后发送无任何反应，点「停止」后消息才发出并继续任务）。
    /// 那条回合的结果已经没有人接收，收尾时替上一任属主打断，用户的下一句话才能立即开工。
    /// </summary>
    private static async Task SettleLoadedTurnAsync(ISessionControllerHost host, SessionRuntime runtime)
    {
        try
        {
            await runtime.Session!.CancelAsync().ConfigureAwait(false);
            StartTrace.Mark($"session.load.settle local={runtime.LocalId} id={runtime.SessionId}");
        }
        catch (Exception ex)
        {
            // 收口失败不影响载入结果：用户仍可手动点停止，日志留下原因。
            host.PostAgentLog($"[session] {runtime.LocalId} 载入后打断遗留回合失败：{ex.Message}");
        }
    }

    // ───────────────────────────── 发送 ─────────────────────────────

    /// <summary>
    /// 向本会话发一条消息：忙碌时进本会话自己的输入队列，空闲时直接开一个回合。
    /// <paramref name="revisionEligible"/> 为 false 的是宿主自己注入的通知（编排汇总 / 返工要求），
    /// 不计入「真实用户回合」序号，编排细调不会把它误当成用户补充。
    /// </summary>
    public async Task<bool> SendAsync(string text, bool autoContinue = false, IReadOnlyList<ImageAttachment>? images = null,
        bool revisionEligible = true, bool reviewChain = false, bool alreadyQueued = false)
    {
        var result = await SendWithResultAsync(text, autoContinue, images, revisionEligible, reviewChain, alreadyQueued)
            .ConfigureAwait(false);
        return result is SendDispatchResult.Sent or SendDispatchResult.RejectedConsumed;
    }

    /// <summary>C-27：区分已开回合 / 已排队 / 已结算拒绝 / 未消费拒绝。</summary>
    public Task<SendDispatchResult> SendWithResultAsync(string text, bool autoContinue = false,
        IReadOnlyList<ImageAttachment>? images = null,
        bool revisionEligible = true, bool reviewChain = false, bool alreadyQueued = false,
        QueuedMessage? queuedMessage = null) =>
        SendCoreAsync(text, autoContinue, images, revisionEligible, reviewChain, alreadyQueued, queuedMessage);

    /// <summary>
    /// 返回值表示消息已被消费 / 处理（可出队），不保证开启回合：空消息与图片超预算已结算返回 true，
    /// 排队 / 占用 / 重连返回 false（<paramref name="alreadyQueued"/> 为真时不重复入队）。
    /// </summary>
    private async Task<SendDispatchResult> SendCoreAsync(string text, bool autoContinue, IReadOnlyList<ImageAttachment>? images,
        bool revisionEligible, bool reviewChain, bool alreadyQueued, QueuedMessage? queuedMessage)
    {
        images ??= [];
        // 空消息无事可做：视为已消费（返回 true），避免排空把队首留成死循环。
        if (text.Length == 0 && images.Count == 0) return SendDispatchResult.RejectedConsumed;
        var runtime = Runtime;
        // C-24：回收中的会话拒绝新消息（不入队、不占回合槽）。
        if (runtime.Reclaiming)
        {
            _diag.PostAgentLog($"[turn] {runtime.LocalId} 会话正在回收，拒绝发送");
            return SendDispatchResult.Rejected;
        }
        // 合计预算在构建 prompt 之前拦：base64 会把体积放大 4/3，闸门必须按原始字节算。
        if (images.Count > 0)
        {
            var total = images.Sum(i => i.Bytes);
            if (total > MaxTotalImageBytes)
            {
                _uiBridge.OnImagesRejected(runtime, text, images, total, MaxTotalImageBytes);
                // 图片超预算已由 OnImagesRejected 结算：视为已消费，排空据此出队丢弃，不保留队首死循环。
                return SendDispatchResult.RejectedConsumed;
            }
        }
        var session = runtime.Session!;
        // 重连窗口也算忙碌：消息进队列，等 LeaderReconnected 后再排空，
        // 不会把 prompt 打进退避 / session/load 期间的旧通道（ChatACP §5.6）。
        if ((runtime.Busy || session.IsRecovering) && !autoContinue)
        {
            if (!alreadyQueued)
                _uiBridge.OnMessageQueued(runtime, text, images, revisionEligible, reviewChain);
            return SendDispatchResult.Queued;
        }
        // 第一个 await 之前原子占用回合槽：并发连发 / 排空 / 宿主回合只有一个能进入。
        if (!runtime.TryBeginTurn(out var slotToken))
        {
            if (!autoContinue)
            {
                if (!alreadyQueued)
                    _uiBridge.OnMessageQueued(runtime, text, images, revisionEligible, reviewChain);
                return SendDispatchResult.Queued;
            }
            _diag.PostAgentLog($"[turn] {runtime.LocalId} 自动续跑被占用中的回合拒绝");
            return SendDispatchResult.Rejected;
        }

        var chainEnded = false;
        var queuedStarted = queuedMessage is null;
        try
        {
            while (true)
            {
                // 排队消息取得回合槽即视为开始执行：立即通知界面出队并隐藏 / 更新排队条，
                // 不等整轮 PromptAsync 结束。未取得槽（忙碌 / 重连 / 被拒）的路径不会到这里。
                if (!queuedStarted)
                {
                    queuedStarted = true;
                    var started = queuedMessage!;
                    try
                    {
                        if (_ui.CheckAccess())
                            _uiBridge.OnQueuedMessageStarted(runtime, started);
                        else
                            await _ui.InvokeAsync(() => _uiBridge.OnQueuedMessageStarted(runtime, started))
                                .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _diag.PostAgentLog($"[turn] {runtime.LocalId} 排队消息出队通知失败：{ex.Message}");
                    }
                }
                string? stopReason = null;
                var ok = false;
                var outcomeKind = TurnOutcomeKind.Completed;
                Exception? failure = null;
                var turnSeq = 0;
                // 用户发起的回合重置续跑计数；auto-continue 自身的续跑沿用计数（上限由配置 maxConsecutive 兜）。
                // 计数挂在会话上：后台会话续跑、切标签、切工作区都不影响别的会话。
                if (!autoContinue)
                {
                    runtime.AutoContinues = 0;
                    // 新的发送链从零开始；auto-continue 的续跑沿用链首的标记。
                    runtime.ReviewChainPending = false;
                }
                // 这一回合结束时是否驱动复核捕获：真实用户回合，或复核回路自己注入的返工回合。
                // auto-continue 回合本身不触发，但从可复核回合开始的链要在链尾结算。
                runtime.ReviewChainPending |= ReviewChainPolicy.CapturesReview(autoContinue, revisionEligible, reviewChain);
                // 真正开回合时才占号：忙碌排队的消息在排空时重新走这里。
                if (revisionEligible) turnSeq = Interlocked.Increment(ref _userTurnSeq);

                // 用户行回显先落，不被基线采集的 git 子进程阻塞；基线仍在 PromptAsync 之前拍下。
                // 调度器 / 回显异常只记日志，不绕过后续基线、Prompt 与回合槽清理。
                try
                {
                    if (_ui.CheckAccess())
                        _uiBridge.OnSendBegin(runtime, text, images, turnSeq, revisionEligible,
                            recordInput: revisionEligible);
                    else
                        await _ui.InvokeAsync(() => _uiBridge.OnSendBegin(runtime, text, images, turnSeq, revisionEligible,
                                recordInput: revisionEligible))
                            .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _diag.PostAgentLog($"[turn] {runtime.LocalId} 发送回显失败：{ex.Message}");
                }

                AutoContinueDecision decision = new(false, null, "auto-continue 未启用（界面开关关）");
                var baselineCaptureActive = !autoContinue;
                var baselineCancelled = false;
                try
                {
                    if (baselineCaptureActive)
                    {
                        // 需求 3（2026-12-07 口径）：真正开回合时先拍工作区基线，早于 agent 第一次写盘。
                        // 排队消息在出队、真正开回合时才走到这里，入队时一拍会把上一轮的在途改动带进基线。
                        await _uiBridge.CaptureTurnBaselineAsync(runtime, text, userTurn: revisionEligible).ConfigureAwait(true);
                        baselineCaptureActive = false;
                    }
                    // ACP content blocks：文本 + 每张图一个 {type:"image",mimeType,data}。
                    var blocks = new List<JsonObject>();
                    if (text.Length > 0) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                    foreach (var image in images) blocks.Add(image.ToBlock());
                    var result = runtime.PromptOverride is { } promptOverride
                        ? await promptOverride(blocks, CancellationToken.None).ConfigureAwait(false)
                        : await session.PromptAsync(blocks).ConfigureAwait(false);
                    _uiBridge.OnTurnCompleted(runtime, result);
                    stopReason = result.StopReason;
                    outcomeKind = TurnOutcome.Classify(result.StopReason);
                    ok = outcomeKind == TurnOutcomeKind.Completed;
                    // auto-continue 判定（plan §4.9）：fail-closed，未启用 / 超上限 / 未命中都不续跑。
                    // 文本取回合缓冲的权威快照：UI 线程一次性 ToString，避免在控制线程读 StringBuilder
                    // 与 UI 线程的 Append 竞争，也不受 TurnAssistantText 的 64 000 字符落盘阈值影响。
                    if (_uiBridge.AutoContinueEnabled)
                    {
                        var turnText = await _ui.InvokeAsync(() => runtime.TurnAssistant.ToString())
                            .ConfigureAwait(true);
                        decision = _uiBridge.DecideAutoContinue(runtime, result.StopReason, turnText);
                    }
                    else
                    {
                        decision = new AutoContinueDecision(false, null, "auto-continue 未启用（界面开关关）");
                    }
                    _uiBridge.LogAutoContinue(decision);
                }
                catch (OperationCanceledException) when (baselineCaptureActive)
                {
                    // 与 OnSendBegin 一致：基线取消（如窗口关闭）向上抛，不按回合失败结算，也不写回合结束事件。
                    baselineCancelled = true;
                    runtime.ReviewChainPending = false;
                    throw;
                }
                catch (Exception ex)
                {
                    baselineCaptureActive = false;
                    failure = ex;
                    outcomeKind = ex is OperationCanceledException ? TurnOutcomeKind.Cancelled : TurnOutcomeKind.Failed;
                    _uiBridge.OnTurnFailed(runtime, ex);
                    stopReason = ex.Message;
                }
                finally
                {
                    // 基线取消直接中断本条发送链：跳过回合结束事件（与 OnSendBegin 取消一致）。
                    if (!baselineCancelled)
                    {
                        // 传链级标记：中间续跑也可复核，真正的捕获只发生在链尾的 OnTurnIdle。
                        var chainContinues = decision.Continue && decision.Prompt is { Length: > 0 };
                        _uiBridge.OnTurnEnded(runtime, runtime.ReviewChainPending, turnSeq,
                            new TurnEndedInfo(outcomeKind, failure?.Message, null, Host: false, chainContinues));
                        await _lifecycle.RefreshBillingAsync(session).ConfigureAwait(false);
                        if (turnSeq > 0)
                        {
                            // 回合结束的助手交付在行上定稿；它与用户原话分开存，细调合并只采纳交付。
                            var agentText = runtime.AssistantRow?.Text is { Length: > 0 } liveText
                                            ? liveText
                                            : runtime.TurnFinalText.Length > 0
                                                ? runtime.TurnFinalText
                                                : runtime.TurnAssistantText.Length > 0
                                                    ? runtime.TurnAssistantText
                                                    : runtime.TurnAssistant.ToString();
                            NoteUserTurn(new UserTurnRecord(turnSeq, text, agentText, ok, stopReason));
                            // 成功真实用户回合：把主输出交给本工作区的 turn 作业（失败回合不触发）。
                            if (ok)
                            {
                                await _ui.InvokeAsync(() => _uiBridge.OnPrimaryTurnCompleted(runtime, agentText, turnSeq))
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                }

                if (decision.Continue && decision.Prompt is { Length: > 0 } prompt)
                {
                    runtime.AutoContinues++;
                    _uiBridge.LogAutoContinueAttempt(runtime.AutoContinues, prompt);
                    // 续跑显式投递给原会话：后台完成的任务继续跑完自己的一串续跑，切视图不改变归属。
                    // 续跑是宿主回合，不是用户补充：不占用户回合号，也不能被编排细调采纳；
                    // 链内不释放回合槽，由链尾统一释放后再 OnTurnIdle 排空。
                    text = prompt;
                    autoContinue = true;
                    images = [];
                    revisionEligible = false;
                    reviewChain = false;
                    continue;
                }

                // 链结束：先清链级标记，链尾释放槽后再让 OnTurnIdle 排空。
                runtime.ReviewChainPending = false;
                chainEnded = true;
                return SendDispatchResult.Sent;
            }
        }
        finally
        {
            if (!runtime.EndTurn(slotToken))
                _diag.PostAgentLog($"[turn] {runtime.LocalId} 回合槽已被外部释放或换代，跳过令牌释放");
            // 槽释放后按运行时 Busy 刷新界面忙碌态：链因异常提前退出（chainEnded=false）不触发
            // OnTurnIdle，也要收口 OnTurnEnded 在持槽期间读到的忙碌态。
            _uiBridge.OnTurnBusyChanged(runtime);
            if (chainEnded) _uiBridge.OnTurnIdle(runtime);
        }
    }

    // ───────────────────────────── 宿主回合 ─────────────────────────────

    /// <summary>
    /// 宿主发起的回合（编排规划 / 主任务）：默认不落用户气泡，只加一条来源提示行。
    /// <paramref name="promptVisible"/> 为 true 时，再经 <see cref="ISessionControllerHost.OnSendBegin"/>
    /// 落一条与手动发送同形的用户行，正文就是实际发给 agent 的提示词（TODO kickoff / 续跑）。
    /// 与普通发送共用忙碌检查与会话流状态，但不参与 auto-continue（编排回合不续跑）。
    /// 必须在 UI 线程调用；取消走 <see cref="GrokSession.CancelAsync"/>。
    /// </summary>
    public async Task<HostTurnResult> SendHostAsync(string label, string text, bool hideOutput = false,
        CancellationToken ct = default, bool promptVisible = false)
    {
        var runtime = Runtime;
        // C-24：回收中的会话不再接受宿主回合。
        if (runtime.Reclaiming)
            return new HostTurnResult(false, null, "会话正在回收", false);
        // leader 重连拥有连接期间，宿主回合先等它收敛（ChatACP ensureReady）。
        if (runtime.Session!.LeaderUnavailable || runtime.Session!.HostUnavailable)
            return new HostTurnResult(false, null, "连接恢复失败，会话不可用", false);
        // 与 SendAsync 共用同一回合槽：第一个 await 之前原子占用。
        if (!runtime.TryBeginTurn(out var slotToken))
            return new HostTurnResult(false, null, "PRIMARY_BUSY", false);
        var slotEnded = false;
        try
        {
            if (runtime.Session!.IsRecovering)
            {
                try { await runtime.Session!.WaitForReconnectAsync(ct).ConfigureAwait(true); }
                catch (OperationCanceledException) { return new HostTurnResult(false, null, "已取消", true); }
                if (!runtime.Session!.IsLeaderAttached || runtime.Session!.LeaderUnavailable)
                    return new HostTurnResult(false, null, "leader 重连失败，会话不可用", false);
            }

            runtime.SuppressAssistantOutput = hideOutput;
            runtime.Rows.Add(new SystemRow(label));
            if (promptVisible)
            {
                // 与手动发送同一个用户行入口；注入不写输入历史、不清草稿、不自动钉底。
                _uiBridge.OnSendBegin(runtime, text, [], 0, revisionEligible: false,
                    recordInput: false, pinBottom: false);
            }
            else
            {
                // 新宿主回合是分段边界：收尾上一段思考与正文（与原「正文定稿 / 思考清空」同口径）。
                _uiBridge.CloseSegment(runtime);
                runtime.ToolRows.Clear();
                runtime.TurnAssistantText = "";
                runtime.TurnFinalText = "";
                runtime.TurnAssistant.Clear();
                runtime.StatusPill = "Working";
                runtime.StatusText = "Working";
                runtime.StatusState = "running";
                if (_leader.IsActive(runtime)) _lifecycle.ApplyRuntimeStatus(runtime);
            }

            // 宿主回合同样拍基线：Undo 只回退本回合的写盘。
            await _uiBridge.CaptureTurnBaselineAsync(runtime, text, userTurn: false).ConfigureAwait(true);

            using var cancel = ct.Register(() => _ = runtime.Session!.CancelAsync());
            var kind = TurnOutcomeKind.Completed;
            string? error = null;
            string? reply = null;
            HostTurnResult result;
            try
            {
                var blocks = new List<JsonObject> { new() { ["type"] = "text", ["text"] = text } };
                var prompt = runtime.PromptOverride is { } promptOverride
                    ? await promptOverride(blocks, ct).ConfigureAwait(true)
                    : await runtime.Session!.PromptAsync(blocks).ConfigureAwait(true);
                reply = runtime.AssistantRow?.Text is { Length: > 0 } liveReply
                    ? liveReply
                    : runtime.TurnFinalText.Length > 0
                        ? runtime.TurnFinalText
                        : runtime.TurnAssistant.ToString();
                if (ct.IsCancellationRequested)
                {
                    kind = TurnOutcomeKind.Cancelled;
                    error = "已取消";
                    result = new HostTurnResult(false, reply, error, true);
                }
                else
                {
                    // 取消 / 报错的 stopReason 也是正常 RPC 返回：必须按终态结算，不能一律 Ok=true。
                    kind = TurnOutcome.Classify(prompt.StopReason);
                    switch (kind)
                    {
                        case TurnOutcomeKind.Completed:
                            result = new HostTurnResult(true, reply, null, false);
                            break;
                        case TurnOutcomeKind.Cancelled:
                            error = "已取消（" + (prompt.StopReason ?? "cancelled") + "）";
                            result = new HostTurnResult(false, reply, error, true);
                            break;
                        default:
                            error = prompt.StopReason ?? "error";
                            runtime.Rows.Add(new ErrorRow("回合失败：" + error));
                            runtime.StatusState = "error";
                            runtime.StatusPill = "Error";
                            runtime.StatusText = "Turn failed: " + error;
                            result = new HostTurnResult(false, reply, error, false);
                            break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                kind = TurnOutcomeKind.Cancelled;
                error = "已取消";
                result = new HostTurnResult(false, null, error, true);
            }
            catch (Exception ex)
            {
                kind = TurnOutcomeKind.Failed;
                error = ex.Message;
                runtime.Rows.Add(new ErrorRow(ex.Message));
                runtime.StatusState = "error";
                runtime.StatusPill = "Error";
                runtime.StatusText = "Turn failed: " + ex.Message;
                result = new HostTurnResult(false, null, error, false);
            }
            finally
            {
                runtime.SuppressAssistantOutput = false;
                if (!runtime.EndTurn(slotToken))
                    _diag.PostAgentLog($"[turn] {runtime.LocalId} 宿主回合槽已被外部释放或换代，跳过令牌释放");
                slotEnded = true;
                _uiBridge.OnTurnEnded(runtime, false, 0, new TurnEndedInfo(kind, error, reply, Host: true));
                await _lifecycle.RefreshBillingAsync(runtime.Session).ConfigureAwait(true);
                _uiBridge.OnTurnIdle(runtime);
            }
            return result;
        }
        finally
        {
            // 早期返回（取消失败 / 重连失败 / 准备阶段异常）也要释放回合槽；
            // 内层已释放 / 已检查过时不再重复调用（避免把幂等第二次释放误报为令牌失效），
            // 且不会清掉 OnTurnIdle 排空开启的新回合。
            if (!slotEnded)
            {
                if (!runtime.EndTurn(slotToken))
                    _diag.PostAgentLog($"[turn] {runtime.LocalId} 宿主回合槽已被外部释放或换代，跳过令牌释放");
                // 早期退出（重连 / 准备阶段异常）也要按已释放的槽刷新界面忙碌态。
                _uiBridge.OnTurnBusyChanged(runtime);
            }
        }
    }

    // ───────────────────────────── 更新与回放 ─────────────────────────────

    /// <summary>ACP 读线程调用：入队并按需排一次应用时间片。</summary>
    public void Enqueue(GrokUpdate update)
    {
        if (Runtime.PendingUpdatesClosed) return;
        Runtime.PendingUpdates.Enqueue(update);
        ScheduleFlush();
    }

    private void ScheduleFlush()
    {
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0) return;
        if (IsDisposed || Runtime.PendingUpdatesClosed)
        {
            Interlocked.Exchange(ref _flushScheduled, 0);
            return;
        }
        // 前台实时更新走「用户可见」档；回放与不可见会话都降到后台档，避免后台流与前台竞争。
        var tier = Runtime.Replaying || !_leader.IsActive(Runtime)
            ? UiWorkTier.Background
            : UiWorkTier.UserVisible;
        WorkScheduler.Post(tier,
            () =>
            {
                Flush();
                return true;
            },
            onError: ex => _diag.LogUpdateFlushError(Runtime, ex),
            source: "SessionController.flush",
            onDropped: OnFlushDropped);
    }

    /// <summary>
    /// C-26: when the background queue is at capacity and drops this flush item, reset the latch and
    /// re-arm via the delayed retry so pending updates cannot stall behind a permanently set latch.
    /// </summary>
    private void OnFlushDropped()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        if (IsDisposed || Runtime.PendingUpdatesClosed) return;
        if (!Runtime.PendingUpdates.IsEmpty) ScheduleFlushRetry();
    }

    /// <summary>
    /// 按时间片排空：每片最多 8 ms，超出就重新排队接力，不再按固定 200 条切（G1）。
    /// 门闩在 finally 释放：Apply / 刷新抛错时后续更新仍能排进来，不会静默停流。
    /// </summary>
    private void Flush()
    {
        var slice = System.Diagnostics.Stopwatch.StartNew();
        var now = Environment.TickCount64;
        var prevFlush = Interlocked.Exchange(ref _lastFlushTick, now);
        var since = prevFlush == 0 ? 0 : now - prevFlush;
        var applied = 0;
        var awaitingSpill = false;
        var metrics = DiagMetricsEnabled;
        try
        {
            while (slice.Elapsed.TotalMilliseconds < UiWorkScheduler.SliceBudgetMs)
            {
                // UI 排空入口：只取内存 / 后台预取批次，溢出读回与解析都在锁外与后台线程完成（C-18）。
                if (!Runtime.PendingUpdates.TryDequeueReady(out var update))
                {
                    awaitingSpill = !Runtime.PendingUpdates.IsEmpty;
                    break;
                }
                long alloc0 = 0;
                long apply0 = 0;
                if (metrics)
                {
                    alloc0 = SampleAllocatedBytes(metrics);
                    apply0 = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                _update.ApplyUpdate(Runtime, update);
                if (metrics)
                {
                    DiagApplyAllocBytes += SampleAllocatedBytes(metrics) - alloc0;
                    DiagApplyMs += (System.Diagnostics.Stopwatch.GetTimestamp() - apply0) * 1000.0 /
                                   System.Diagnostics.Stopwatch.Frequency;
                }
                DiagApplyCount++;
                applied++;
            }
            long flushAlloc0 = 0;
            long flush0 = 0;
            if (metrics)
            {
                flushAlloc0 = SampleAllocatedBytes(metrics);
                flush0 = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            FlushStreamingRowsThrottled();
            if (metrics)
            {
                DiagFlushAllocBytes += SampleAllocatedBytes(metrics) - flushAlloc0;
                DiagFlushMs += (System.Diagnostics.Stopwatch.GetTimestamp() - flush0) * 1000.0 /
                               System.Diagnostics.Stopwatch.Frequency;
            }
            DiagFlushCount++;
            // 大历史回放把行与正文一起推快：8 ms 一片里顺手把预算压回上限，
            // 后台优先级的 TrimToLimit 在回放期可能一直排不上队。
            Runtime.EnforceRowBudget();
            // 回收由 MemoryGuard.RelieveHeapPressure 在接近 CommitCompactMb 容量线时触发非阻塞 gen2
            // （5 秒节流，MemoryGuard.cs:422-440）；这里保留调用点。
            MemoryGuard.RelieveHeapPressure(Runtime.Replaying);
        }
        finally
        {
            if (StartTrace.Enabled && Runtime.Replaying)
            {
                StartTrace.Mark($"update.flush.slice n={applied} dur={slice.Elapsed.TotalMilliseconds:0.0}ms " +
                                $"since={since}ms q={Runtime.PendingUpdates.PendingCount} rows={Runtime.Rows.Count} " +
                                $"b={Runtime.PendingUpdates.Bytes} st={Runtime.PendingUpdates.Stalls}");
            }
            Interlocked.Exchange(ref _flushScheduled, 0);
            if (!Runtime.PendingUpdates.IsEmpty)
            {
                // 积压告警：超过阈值只记一次（含字节 / 年龄 / 溢出 / 背压次数），排空后重新武装。
                if (!_backlogWarned && Runtime.PendingUpdates.Age > TimeSpan.FromSeconds(3))
                {
                    _backlogWarned = true;
                    _diag.LogBacklog(Runtime);
                }
                if (awaitingSpill) ScheduleFlushRetry();
                else ScheduleFlush();
            }
            else
            {
                _backlogWarned = false;
            }
        }
    }

    /// <summary>溢出批次读回未就绪时的补片延迟（对齐 8 ms 时间片预算，避免 1 ms 空转）。</summary>
    internal const int FlushRetryDelayMs = 8;

    /// <summary>溢出批次由后台预取读回：UI 不忙等磁盘，短延迟后补一片排空。</summary>
    private void ScheduleFlushRetry()
    {
        if (Interlocked.CompareExchange(ref _flushRetry, 1, 0) != 0) return;
        if (IsDisposed || Runtime.PendingUpdatesClosed)
        {
            Interlocked.Exchange(ref _flushRetry, 0);
            return;
        }
        _ = Task.Delay(FlushRetryDelayMs, _deferredCts.Token).ContinueWith(t =>
        {
            Interlocked.Exchange(ref _flushRetry, 0);
            if (t.IsCanceled || IsDisposed || Runtime.PendingUpdatesClosed) return;
            if (!Runtime.PendingUpdates.IsEmpty) ScheduleFlush();
        }, TaskScheduler.Default);
    }
    /// <summary>
    /// 在 UI 线程上把队列排空（回放响应到达后、<see cref="FinishReplay"/> 之前调用）。
    /// 同样按 8 ms 时间片推进，满一片就投到 Input 以下让出（G1）；上万条回放不会一次占满 UI 线程。
    /// </summary>
    public async Task DrainAsync()
    {
        var slice = System.Diagnostics.Stopwatch.StartNew();
        var whole = System.Diagnostics.Stopwatch.StartNew();
        var applyWatch = new System.Diagnostics.Stopwatch();
        var flushWatch = new System.Diagnostics.Stopwatch();
        var applied = 0;
        var waitStart = Environment.TickCount64;
        while (true)
        {
            // UI 排空：溢出批次由后台预取读回；未就绪时让出 UI 等下一拍，不在这里同步读盘（C-18）。
            if (!Runtime.PendingUpdates.TryDequeueReady(out var update))
            {
                if (Runtime.PendingUpdates.IsEmpty) break;
                if (Environment.TickCount64 - waitStart > 15_000)
                {
                    _diag.PostAgentLog($"[session] {Runtime.LocalId} 回放排空等待溢出读回超时：{Runtime.PendingUpdates.Describe()}");
                    break;
                }
                await WorkScheduler.YieldBelowInputAsync().ConfigureAwait(true);
                continue;
            }
            waitStart = Environment.TickCount64;
            applyWatch.Start();
            _update.ApplyUpdate(Runtime, update);
            applyWatch.Stop();
            applied++;
            if (slice.Elapsed.TotalMilliseconds < UiWorkScheduler.SliceBudgetMs) continue;
            slice.Restart();
            flushWatch.Start();
            FlushStreamingRowsThrottled();
            Runtime.EnforceRowBudget();
            // 回放排空与 Flush 共用同一个触发点：非阻塞 gen2 仍由 MemoryGuard 按容量线与 5 秒节流决定。
            MemoryGuard.RelieveHeapPressure(replayCeiling: true);
            flushWatch.Stop();
            await WorkScheduler.YieldBelowInputAsync().ConfigureAwait(true);
        }
        FlushStreamingRows(Runtime);
        if (StartTrace.Enabled)
        {
            StartTrace.Mark($"replay.drain.timing n={applied} total={whole.ElapsedMilliseconds}ms " +
                            $"apply={applyWatch.ElapsedMilliseconds}ms flush={flushWatch.ElapsedMilliseconds}ms");
        }
    }
    /// <summary>
    /// 把流式行缓冲的文本按片写回（G4），但合并到 <see cref="StreamFlushMinMs"/> 一拍：
    /// 每 8 ms 写回一次会让该行的 CollectionChanged / 渲染通知按更新速率触发（多会话并发流式
    /// 实测场景总分配 465 MB / gen2 4 次，大头在每次文本变更后的面板布局重建，flush 调用本身约 27 KB / 次）；
    /// 30 Hz 与更快的节奏在观感上没有差别，尾部积压的最后一拍由 <see cref="FlushStreamingRows"/>
    /// 在回合 / 回放收尾补齐。
    /// </summary>
    private void FlushStreamingRowsThrottled()
    {
        var now = Environment.TickCount64;
        if (now - _lastStreamFlushTick >= StreamFlushMinMs)
        {
            _lastStreamFlushTick = now;
            FlushStreamingRows(Runtime);
            return;
        }
        if (_streamFlushPending) return;
        _streamFlushPending = true;
        var delay = (int)Math.Max(1, StreamFlushMinMs - (now - _lastStreamFlushTick));
        _ = Task.Delay(delay, _deferredCts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || IsDisposed || Runtime.PendingUpdatesClosed)
            {
                _streamFlushPending = false;
                return;
            }
            _ui.Post(() =>
            {
                if (IsDisposed || Runtime.PendingUpdatesClosed)
                {
                    _streamFlushPending = false;
                    return;
                }
                _streamFlushPending = false;
                _lastStreamFlushTick = Environment.TickCount64;
                FlushStreamingRows(Runtime);
            }, UiDispatchPriority.Background);
        }, TaskScheduler.Default);
    }

    /// <summary>流式文本落盘的最小间隔（约 30 Hz）；取证可用 <c>COAX_STREAM_FLUSH_MS</c> 覆盖。</summary>
    private static readonly int StreamFlushMinMs = ReadStreamFlushMs();

    private static int ReadStreamFlushMs()
    {
        var raw = Environment.GetEnvironmentVariable("COAX_STREAM_FLUSH_MS");
        return raw is not null && int.TryParse(raw, out var ms) ? Math.Clamp(ms, 1, 2000) : 33;
    }

    private long _lastStreamFlushTick;
    private volatile bool _streamFlushPending;

    internal bool StreamFlushPendingForTest => _streamFlushPending;
    internal bool FlushRetryPendingForTest => Volatile.Read(ref _flushRetry) != 0;
    internal bool FlushScheduledForTest => Volatile.Read(ref _flushScheduled) != 0;

    internal void FlushStreamingRowsThrottledForTest() => FlushStreamingRowsThrottled();

    internal void ScheduleFlushRetryForTest() => ScheduleFlushRetry();

    internal void ScheduleFlushForTest() => ScheduleFlush();

    /// <summary>把流式行缓冲的文本按片写回（G4）：分片进 StringBuilder，片尾只赋值一次。</summary>
    private static void FlushStreamingRows(SessionRuntime runtime)
    {
        (runtime.UserRow as IStreamingRow)?.FlushStreaming();
        (runtime.AssistantRow as IStreamingRow)?.FlushStreaming();
        (runtime.ThoughtRow as IStreamingRow)?.FlushStreaming();
        // 回合缓冲按片物化只覆盖正常大小的回合：校验 / 重放这类长回合里 ToString 是 O(长度) 拷贝，
        // 每个分片一次会变成 O(n²) 分配（3000 轮 × 8 KB 实测单次 9.6 MB，堆直接撞硬上限）。
        // 超大串留给回合末读 StringBuilder（SendAsync 的结算路径同样兜底）。
        if (runtime.TurnAssistant.Length is > 0 and <= TurnAssistantFlushChars)
        {
            // auto-continue 在回合末读这个字段，片尾写回即可（跨 await 读到的是已定稿的一串）。
            runtime.TurnAssistantText = runtime.TurnAssistant.ToString();
        }
    }

    /// <summary>按片物化回合文本的字符上限；超过就只在回合末结算时取一次。</summary>
    private const int TurnAssistantFlushChars = 64_000;

    /// <summary>
    /// 历史回放收尾：按「尾部 400 行 + 倒数第 3 个用户回合起」重算首屏窗口（ChatACP 的
    /// <c>tailWindowRecs</c>），并把没有 tool_call_update 的工具行标成「历史回放」。
    /// Grok 实测回放里 tool_call_update=0，不这步收尾工具行会一直转圈。
    /// </summary>
    public void FinishReplay()
    {
        // 回放结束：先解除逐条副作用抑制，再把整段回放一次性收尾。
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // 应用条数在重置前留证：会话文件里多少条更新，这里就该是多少条。
        StartTrace.Mark($"replay.finish.applied count={Runtime.ReplayCount} rows={Runtime.Rows.Count}");
        Runtime.Replaying = false;
        Runtime.ReplayCount = 0;
        // 哨兵：视图在重建时按首屏规则重算窗口起点（不在这里读 Rows，控制层不碰行内容）。
        Runtime.RowWindowStart = -1;
        Runtime.RowWindowPinned = false;
        foreach (var row in Runtime.ToolRows.Values)
        {
            if (row.IsRunning) row.Status = "History replay";
        }
        // 收尾的首轮布局会一次性创建整屏容器（真实会话实测 +50 MB）。UI 线程不做阻塞回收：
        // 只投递合并收尾，MemoryGuard 的 worker 等布局空闲 250 ms 后执行非压缩 gen2 + 终结器，
        // 再重新确认空闲 ≥1 s 才按空段 / 碎片决定压缩（2026-12-03 口径，见 docs/design/done/2026-12-03-memory.md）。
        MemoryGuard.RequestFinishCollect(Runtime.SessionKey);
        StartTrace.Mark($"replay.finish.request mb={MemoryGuard.PrivateMb}");
        StartTrace.Mark($"replay.finish.build.begin rows={Runtime.Rows.Count} shown={Runtime.DisplayRows.Count}");
        // 回放期间的正文预算按增量记账；收尾按实际内容重算一次并留取证行。
        Runtime.EnforceRowBudget(force: true);
        StartTrace.Mark($"replay.finish.budget rows={Runtime.Rows.Count} chars={Runtime.RowChars} " +
                        $"trimmed={Runtime.TrimmedRows}");
        // 回放最后一段思考没有后继事件可触发收尾：在这里套一次粘性结束态（Grok 的 load 后全部收起）。
        _update.FinishReplayThought(Runtime);
        _update.RebuildDisplayWindow(Runtime);
        StartTrace.Mark($"replay.finish.build.end {clock.Elapsed.TotalMilliseconds:0.0}ms");
        _update.AfterReplay(Runtime);
        // 首轮布局落地后再投一次：worker 会合并这两个请求，不重复回收。
        MemoryGuard.RequestFinishCollect(Runtime.SessionKey);
    }

    /// <summary>
    /// 排空该会话自己的输入队列：只发它排队的消息，切换视图不会把别的会话消息串过去。
    /// 一轮结束后继续排，直到队列空或该会话又进入忙碌（新消息由它自己的回合结束再次触发）。
    /// </summary>
    public async Task DrainQueueAsync()
    {
        // 单飞：同一会话同时只有一个排空循环；已有循环在跑时本次触发直接返回。
        if (Interlocked.CompareExchange(ref _draining, 1, 0) != 0) return;
        try
        {
            var runtime = Runtime;
            while (true)
            {
                // 队列绑定在输入栏上：读取 / 出队 / 刷新全部回到 UI 线程。
                var next = await _ui.InvokeAsync(() =>
                    !runtime.Busy && runtime.Queue.Count > 0 ? (QueuedMessage?)runtime.Queue[0] : null).ConfigureAwait(false);
                if (next is null) return;

                // 重连窗口里先等它收敛，再发排队的消息（LeaderReconnected 也会再触发一次排空）。
                if (runtime.Session!.IsRecovering)
                {
                    try { await runtime.Session!.WaitForReconnectAsync().ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        // 静默终止会让队列永远停在「排队中」：留一条可诊断记录并保留队列（审计 D-06）。
                        var queued = await _ui.InvokeAsync(() => runtime.Queue.Count).ConfigureAwait(false);
                        _diag.PostAgentLog($"[queue] {runtime.LocalId} 等待 leader 重连失败，{queued} 条排队消息保留：" + ex.Message);
                        return;
                    }
                    if (runtime.Session!.LeaderUnavailable)
                    {
                        var queued = await _ui.InvokeAsync(() => runtime.Queue.Count).ConfigureAwait(false);
                        _diag.PostAgentLog($"[queue] {runtime.LocalId} leader 重连失败，{queued} 条排队消息保留在队列里");
                        return;
                    }
                    continue;
                }

                bool started;
                try
                {
                    started = await _update.SendQueuedAsync(runtime, next).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // 发送异常：尚未开始的消息留在队首等待重试；已开始的消息已在取得回合槽时出队。
                    _diag.PostAgentLog($"[queue] {runtime.LocalId} 发送排队消息异常（未开始的消息保留在队首）：" + ex.Message);
                    return;
                }
                if (!started)
                {
                    // 忙碌 / 重连竞态：消息仍在队首（alreadyQueued 不重复入队），等下一次触发重试。
                    var pending = await _ui.InvokeAsync(() => runtime.Queue.Count).ConfigureAwait(false);
                    _diag.PostAgentLog(
                        $"[queue] {runtime.LocalId} 排空未开启回合（忙碌或重连），{pending} 条排队消息保留在队首");
                    return;
                }

                // 已开始执行的消息在取得回合槽时已由 OnQueuedMessageStarted 出队；这里兜底结算
                // 未开启回合即被消费的条目（空消息 / 图片超预算返回 true，避免队首死循环），
                // 期间队列被替换 / 清空时按引用安全移除。成功开始的消息此处找不到引用，不重复移除。
                await _ui.InvokeAsync(() =>
                {
                    bool removed;
                    if (runtime.Queue.Count > 0 && ReferenceEquals(runtime.Queue[0], next))
                    {
                        runtime.Queue.RemoveAt(0);
                        removed = true;
                    }
                    else
                    {
                        removed = runtime.Queue.Remove(next);
                    }
                    if (removed && _leader.IsActive(runtime)) _update.RefreshQueued();
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _draining, 0);
        }
    }
}

/// <summary>宿主回合结算：ok=false 时 Error 说明原因，Cancelled 表示用户取消。</summary>
public sealed record HostTurnResult(bool Ok, string? Text, string? Error, bool Cancelled);

/// <summary>
/// 回合终结信息（用户回合与宿主回合统一口径）：结局 / 错误 / 最后一条助手消息 / 是否宿主发起 /
/// 本段结束后是否还有 auto-continue 续跑（Worker 完成通知只在链尾那一段发）。
/// </summary>
public sealed record TurnEndedInfo(TurnOutcomeKind Kind, string? Error, string? LastAssistant, bool Host,
    bool ChainContinues = false);

/// <summary>
/// 一条真实用户回合的结算（编排细调采纳点）：序号 / 用户原话 / 助手交付 / 是否成功 / 终止原因。
/// 编排合并用的是 <see cref="AgentText"/>（ChatACP <c>turn.agentText</c>），<see cref="Text"/> 只做日志。
/// </summary>
public sealed record UserTurnRecord(int Seq, string Text, string AgentText, bool Ok, string? StopReason);

/// <summary>C-27：一次发送的实际派发结果。</summary>
public enum SendDispatchResult
{
    Sent,
    Queued,
    RejectedConsumed,
    Rejected,
}

/// <summary>
/// 控制器需要视图模型提供的渲染与界面钩子。B4-2：按职责收窄为五个内聚接口
/// （<see cref="ISessionUpdateSink"/> / <see cref="ISessionDiagnostics"/> / <see cref="ISessionLeaderHost"/> /
/// <see cref="ISessionUiBridge"/> / <see cref="ISessionLifecycleHost"/>）；本复合接口保持既有成员签名与
/// 继承关系，测试替身、Spike stub 与 <see cref="Coax.Desktop.Services.SessionHostAdapter"/> 继续实现它。
/// </summary>
public interface ISessionControllerHost : ISessionUpdateSink, ISessionDiagnostics, ISessionLeaderHost,
    ISessionUiBridge, ISessionLifecycleHost
{
}
