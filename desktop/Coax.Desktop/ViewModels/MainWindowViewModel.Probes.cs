#if COAX_PROBE
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Messages;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Agent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ─────────────── 2026-11-18 r22 backlog 取证入口（仅 --shot 探针） ───────────────

    internal IReadOnlyList<string> ProbeSessions() => _sessionRuntimes.Select(r =>
        $"{r.LocalId} id='{r.SessionId}' pid={(r.Session!.ProcessId?.ToString() ?? "-")} " +
        $"busy={r.Busy} rows={r.Rows.Count} " +
        $"unread={r.Unread} reclaimed={r.Reclaimed} state='{r.StatusState}' title='{r.TrajectoryTitle}'").ToList();

    internal int ProbeLiveAgentCount => _sessionRuntimes.Count(r => !r.Reclaimed);

    /// <summary>R4：客户端级进程额度（跨工作区 primary + worker 观测值）。</summary>
    internal string ProbeProcessBudget => ProcessBudget.Shared.Describe();

    /// <summary>R4：全部驻留工作区里的未回收会话（额度口径）。</summary>
    internal IReadOnlyList<string> ProbeLiveSessions() =>
        LiveSessions().Select(x => $"{Path.GetFileName(x.State.Cwd)}:{x.Runtime.LocalId}").ToList();

    internal Task ProbeNewSessionAsync() => CreateSessionAsync(null);

    internal Task<SendDispatchResult> ProbeSendAsync(string text) => SendTextWithResultAsync(text);

    internal Task ProbeReclaimIdleAsync() => EnforceSessionCapAsync(TimeSpan.Zero);

    internal Task ProbeCapAsync() => EnforceSessionCapAsync();

    internal bool ProbeActivate(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return false;
        ActivateSession(runtime);
        return true;
    }

    /// <summary>探针：把一条工作区会话登记进派发观察窗（与 Super <c>create_session</c> 后的登记同一处）。</summary>
    internal bool ProbeTrackDispatchedSession(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return false;
        TrackDispatchedSession(_state, runtime, runtime.TrajectoryTitle);
        return true;
    }

    /// <summary>探针：结束一个助手回合，为它开一个观察窗（真实回合结束时走同一处）。</summary>
    internal void ProbeNoteDispatchedTurnEnded(string localId, DispatchedTurnStatus status, string lastAssistant)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return;
        _dispatchTracker?.NoteTurnEnded(_state.Cwd, runtime.LocalId, runtime.SessionId,
            runtime.TrajectoryTitle, status, lastAssistant);
    }

    /// <summary>探针：换一个秒级短窗口观察窗；<paramref name="seconds"/> &lt;= 0 恢复默认 5 分钟。</summary>
    internal void ProbeDispatchTtl(int seconds) =>
        AttachDispatchTracker(seconds > 0 ? TimeSpan.FromSeconds(seconds) : null);

    /// <summary>探针：某会话绑定的 TODO（<c>create_session(todoId)</c> 之后）；未绑定返回空串。</summary>
    internal string ProbeBoundTodoOf(string cwd, string localId) =>
        ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.BoundTodoId ?? "";

    /// <summary>探针：确保某工作区的运行时已建（TODO 调度器挂在运行时上）。</summary>
    internal WorkspaceRuntime? ProbeRuntimeOf(string cwd) =>
        ProbeWorkspaceAt(cwd) is { } state ? state.Runtime ?? BuildRuntime(state) : null;

    /// <summary>探针：某工作区自己的 TODO 页实例标识与打开状态（切工作区后按所属 state 重绑）。</summary>
    internal (string Id, bool Open)? ProbeTodoPageOf(string cwd) =>
        ProbeWorkspaceAt(cwd)?.TodoPage is { } page ? (page.GetHashCode().ToString("X8"), page.IsOpen) : null;


    /// <summary>
    /// 探针：停掉某个驻留工作区的调度器并释放 TODO 写锁（临时工作区删目录前调用；
    /// 自动驾驶的心跳会短暂持有 <c>autopilot.lease.lock</c>）。
    /// </summary>
    internal async Task ProbeReleaseWorkspaceAsync(string path)
    {
        var normalized = WorkspaceLauncher.Normalize(path);
        if (normalized is null) return;
        IEnumerable<WorkspaceState> states = Host is { } host ? host.Residents.Values : [_state];
        foreach (var state in states)
        {
            if (!string.Equals(WorkspaceLauncher.Normalize(state.Cwd), normalized,
                    StringComparison.OrdinalIgnoreCase))
                continue;
            if (state.Runtime?.Autopilot is { } autopilot)
            {
                try { await autopilot.DisposeAsync().ConfigureAwait(true); }
                catch (Exception) { /* 退出期竞态 */ }
            }
        }
    }

    /// <summary>探针：离开 Super 表面并投影回当前工作区会话（Live 档收尾用，不建会话）。</summary>
    internal void ProbeLeaveSuperSurface()
    {
        if (!_superSurfaceActive) return;
        DeactivateSuperSurface();
        SuperSurfaceRouting.EnterComposer(Composer, _activeSession);
        RestoreSessionSurface();
        SessionViewChanged?.Invoke(_activeSession);
    }

    /// <summary>
    /// 探针：模拟工作区活动会话的一次实时 usage 更新（走生产 <c>Apply</c> 路由）。
    /// 用于核对「中栏显示 Super 时，后台会话不得改写输入栏的用量环」。
    /// </summary>
    internal bool ProbeApplyWorkspaceLiveUsage(long totalTokens)
    {
        if (_activeSession is not { } target) return false;
        target.LiveUsageGate.ResetForTurn();
        Apply(GrokUpdate.Parse(new JsonObject
        {
            ["sessionId"] = target.SessionId,
            ["update"] = new JsonObject { ["sessionUpdate"] = "tool_call" },
            ["_meta"] = new JsonObject { ["totalTokens"] = totalTokens },
        }), target);
        return true;
    }

    /// <summary>探针：模拟工作区活动会话上报新的上下文窗口（走生产 ApplySessionContextWindow）。</summary>
    internal bool ProbeApplyWorkspaceContextWindow(int tokens)
    {
        if (_activeSession is not { } target) return false;
        ApplySessionContextWindow(target, tokens);
        return true;
    }

    /// <summary>探针：真实组合根装配出的 Agent 工具名（命令面 §1.2 的三件套是否真的挂上）。</summary>
    internal IReadOnlyList<string> ProbeAgentToolNames =>
                _superTools is { } tools && _superCapability is { } capability
            ? capability.BuildTools().Select(entry => entry.Name).Where(name => name.Length > 0).ToList()
: [];

    /// <summary>
    /// 探针：走能力通道的 JSON-RPC 分发（Bearer 鉴权 → tools/list → tools/call），不触网。
    /// 通用通道的核心契约在这里：工具由服务端声明，调用按名字分发到命令注册表。
    /// </summary>
    internal async Task<(bool Ok, string Detail)> ProbeAgentChannelAsync()
    {
        if (_superCapability is not { } capability) return (false, "capability=null");
        var (listStatus, listBody) = await capability.HandleForProbeAsync(capability.Token,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""").ConfigureAwait(false);
        var listTools = (JsonNode.Parse(listBody ?? "null") as JsonObject)?["result"]?["tools"] as JsonArray;
        var hasCoaxDo = listTools?.Any(tool =>
            string.Equals((string?)tool?["name"], "coax_do", StringComparison.Ordinal)) == true;
        var (callStatus, callBody) = await capability.HandleForProbeAsync(capability.Token,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"coax_capabilities","arguments":{}}}""")
            .ConfigureAwait(false);
        var result = (JsonNode.Parse(callBody ?? "null") as JsonObject)?["result"] as JsonObject;
        var output = JsonNode.Parse((string?)result?["content"]?[0]?["text"] ?? "null") as JsonObject;
        var callOk = result?["isError"] is JsonValue flag && !flag.GetValue<bool>() &&
                     output?["ok"] is JsonValue ok && ok.GetValue<bool>();
        return (listStatus == 200 && hasCoaxDo && callStatus == 200 && callOk,
            $"list={listStatus} tools={listTools?.Count ?? 0} coax_do={hasCoaxDo} call={callStatus} ok={callOk}");
    }

    /// <summary>探针：Agent 会话登记的命令面（名称 + 参数名），用于核对 session.create 的 task 参数。</summary>
    internal IReadOnlyList<(string Name, IReadOnlyList<string> Params)> ProbeAgentCommands =>
        _superRegistry is { } registry
            ? registry.Describe()
                .Select(d => (d.Name, (IReadOnlyList<string>)d.Params.Select(p => p.Name).ToList()))
                .ToList()
            : [];

    /// <summary>
    /// 探针：按真实注册表执行一条命令（从后台线程调用，经 IUiDispatcher 封送回 UI）。
    /// 默认 <paramref name="requestApproval"/>=false：非交互断言直接拿门禁结果，不挂起等卡；
    /// 审批卡场景显式传 true，走生产的「弹卡 → 等裁决」链路。
    /// </summary>
    internal Task<CoaxCommandResult> ProbeAgentDoAsync(string name,
        System.Text.Json.Nodes.JsonObject? args = null, bool requestApproval = false,
        bool autoContinue = false, CancellationToken ct = default) =>
        _superRegistry is { } registry
            ? registry.ExecuteAsync(name, args, approved: false, ct, autoContinue, requestApproval)
            : Task.FromResult(CoaxCommandResult.Failure("AGENT_DISABLED"));

    /// <summary>探针：接收 coax.command 审计行（由窗口审计回调镜像）。</summary>
    internal Action<string>? ProbeAuditSink;

    internal void ProbeEnsureSuperRuntime() => EnsureSuperRuntime();

    internal void ProbeSetAgentAutoApprove(bool value) => AgentAutoApprove = value;

    internal int ProbeAgentPermissionCardCount =>
        _superRuntime?.Rows.OfType<PermissionCardRow>().Count() ?? 0;

    internal IReadOnlyList<string> ProbeAgentSystemRows =>
        _superRuntime?.Rows.OfType<SystemRow>().Select(row => row.Text).ToList() ?? [];

    internal IReadOnlyList<string> ProbeAgentCommandCardDetails =>
        _pendingCommandApprovals.Keys
            .Select(row => $"{row.Title}|{row.Description}|{row.PathText}")
            .ToList();

    /// <summary>探针：解析一张挂起的命令审批卡（approve=true 批准，否则拒绝）。</summary>
    internal bool ProbeResolveCommandCard(bool approve)
    {
        var row = _pendingCommandApprovals.Keys.FirstOrDefault();
        if (row is null) return false;
        ResolveCommandApproval(row, approve ? CommandApproveOption : CommandRejectOption);
        return true;
    }

    internal TimeSpan ProbeSetApprovalTimeout(TimeSpan timeout)
    {
        var previous = _superRegistry?.ApprovalTimeout ?? TimeSpan.Zero;
        if (_superRegistry is not null) _superRegistry.ApprovalTimeout = timeout;
        return previous;
    }

    internal IReadOnlyList<CoaxCommandDescriptor> ProbeAgentDescriptors =>
        _superRegistry?.Describe() ?? [];

    internal bool ProbeAgentHasPredicate(string name) => _superRegistry?.HasApprovalPredicate(name) ?? false;

    internal CoaxCommandRegistry? ProbeAgentRegistry => _superRegistry;

    /// <summary>探针：收口仍未决的命令审批卡（取证失败时不让待决调用挂在 10 分钟截止时间上）。</summary>
    internal void ProbeAgentCancelApprovals()
    {
        CancelPendingCommandApprovals("Cancelled — command not executed");
        CancelPendingAgentPermissions("Cancelled — request not executed");
    }

    /// <summary>探针：Agent 运行时与压缩读数。</summary>
    internal SessionRuntime? ProbeAgentRuntime => _superSession?.Runtime;

    internal int ProbeAgentTurnCount => _superSession?.TurnCountForProbe ?? 0;

    /// <summary>
    /// 探针：按生产用量采集路径喂一个「工具循环」（N 次调用、同一 prompt），
    /// 用来核对环的分子取最后一次 prompt 而不是累加和。
    /// </summary>
    internal void ProbeAgentFeedToolLoop(int calls, long prompt, long output) =>
        _superSession?.ProbeFeedToolLoop(calls, prompt, output);

    internal (int Calls, long Input, long LastPrompt, long? Context) ProbeAgentUsage =>
        _superSession?.ProbeUsageSnapshot ?? default;

    internal int ProbeAgentStoredCompactions => _superStore?.LoadSnapshot().Compactions.Count ?? 0;

    internal IReadOnlyList<string> ProbeSessionList() => Sessions.Select(s =>
        $"{s.SessionId} title='{s.Title}' pinned={_pinnedSessions.Contains(s.SessionId)}").ToList();

    internal Task ProbeRefreshSessionsAsync() => RefreshSessionsAsync();

    internal Task ProbeOpenSessionByIdAsync(string sessionId) => OpenSessionByIdAsync(sessionId);

    internal string ProbeAgentsHash => SharedConfig.ComputeAgentsHashFromDisk();

    internal int ProbeSettingsRevision => SharedConfig.Revision;

    internal Task ProbeWaitReadyAsync(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        return Task.Run(async () =>
        {
            while (Environment.TickCount64 < deadline)
            {
                var done = false;
                await _ui.InvokeAsync(() =>
                    done = _activeSession is { Replaying: false } r &&
                           r.StatusState is "ready" or "error");
                if (done) return;
                await Task.Delay(100);
            }
        });
    }

    /// <summary>W5：每个驻留工作区的运行时边界（cwd / 索引根 / 变更台账 / 工作区库）。</summary>
    internal IReadOnlyList<string> ProbeWorkspaceScopes()
    {
        var list = new List<string>();
        if (_host is null) return ["host=<null>"];
        foreach (var (path, state) in _host.Residents)
        {
            var rt = state.Runtime;
            if (rt is null) { list.Add($"{path} runtime=<null>"); continue; }
            var paths = rt.Changes.Entries.Select(e => e.Path).ToList();
            var underRoot = paths.Count(p => p.StartsWith(path, StringComparison.OrdinalIgnoreCase));
            list.Add($"{path} runtime={rt.WorkspaceId} changes={paths.Count}/{underRoot} " +
                     $"workers='{rt.Workers.WorkspaceId}' wf='{rt.Workflows.WorkspaceId}@{rt.Workflows.Cwd}' " +
                     $"sessions={state.Sessions.Count}");
        }
        return list;
    }

    internal void ProbeSeedChange(string path) =>
        SeedChangeForEvidence(new GrokFileWriteEvent(path, "# 旧\n", "# 新\n", DateTimeOffset.UtcNow));

    /// <summary>在指定工作区后台建一条会话（不切当前视图）：验证建会话不读窗口级上下文。</summary>
    internal Task<bool> ProbeCreateSessionInAsync(string cwd) =>
        ProbeWorkspaceAt(cwd) is { } state
            ? CreateSessionAsync(null, workspace: state)
            : Task.FromResult(false);

    internal IReadOnlyList<string> ProbeSessionIdsIn(string cwd) =>
        ProbeWorkspaceAt(cwd)?.Sessions
            .Select(r => $"{r.LocalId}:{r.SessionId}:{r.StatusState}")
            .ToList() ?? [];

    /// <summary>等某工作区里指定会话进入就绪 / 错误态（后台会话不走窗口的 _activeSession）。</summary>
    internal Task ProbeWaitSessionReadyInAsync(string cwd, string localId, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        return Task.Run(async () =>
        {
            while (Environment.TickCount64 < deadline)
            {
                var done = false;
                await _ui.InvokeAsync(() =>
                {
                    var runtime = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId);
                    done = runtime is { Replaying: false } && runtime.StatusState is "ready" or "error";
                });
                if (done) return;
                await Task.Delay(100);
            }
        });
    }

    /// <summary>在某工作区的台账里种一条待审改动。</summary>
    internal void ProbeSeedChangeIn(string cwd, string path)
    {
        if (ProbeWorkspaceAt(cwd)?.Runtime?.Changes is { } tracker)
            tracker.Record(new GrokFileWriteEvent(path, "# 旧\n", "# 新\n", DateTimeOffset.UtcNow));
    }

    /// <summary>走该工作区装配的 change_snapshot 委托（与 MCP 工具面同一实例）。</summary>
    internal async Task<string> ProbeChangeSnapshotInAsync(string cwd, string action, string? path = null)
    {
        if (ProbeWorkspaceAt(cwd)?.Runtime is not { } runtime) return "runtime=<null>";
        var args = new JsonObject { ["action"] = action };
        if (path is not null) args["path"] = path;
        return (await runtime.ChangeSnapshot(args).ConfigureAwait(true)).ToJsonString();
    }

    /// <summary>该工作区的置顶集合（探针：标记按工作区分开）。</summary>
    internal string ProbePinsIn(string cwd) =>
        ProbeWorkspaceAt(cwd) is { } state ? string.Join(",", state.PinnedSessions.Order()) : "<no-ws>";

    internal void ProbePinIn(string cwd, string sessionId)
    {
        if (ProbeWorkspaceAt(cwd) is { } state) state.PinnedSessions.Add(sessionId);
    }

    /// <summary>该工作区的历史页缓存条数 / 回包代次。</summary>
    internal string ProbeSessionPageIn(string cwd) =>
        ProbeWorkspaceAt(cwd) is { } state
            ? $"items={state.SessionPage.Count} seq={state.SessionPageSeq} loading={state.SessionsLoading}"
            : "<no-ws>";

    internal int ProbePageSeqIn(string cwd) => ProbeWorkspaceAt(cwd)?.SessionPageSeq ?? -1;

    internal bool ProbePageLoadingIn(string cwd) => ProbeWorkspaceAt(cwd)?.SessionsLoading == true;

    /// <summary>该工作区某条会话是否已记录本回合用量（后台回合成败的可读证据）。</summary>
    internal string ProbeUsageIn(string cwd, string localId) =>
        ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.TurnUsage is null
            ? "null" : "set";

    /// <summary>直接给某工作区的会话投一张权限卡（不走 agent）：验证卡片落在属主会话流。</summary>
    internal int ProbePermissionCardIn(string cwd, string localId)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return -1;
        var before = runtime.Rows.OfType<PermissionCardRow>().Count();
        var request = new GrokPermissionRequest(
            runtime.SessionId,
            "iso-perm-" + localId,
            new JsonObject { ["title"] = "ISO-PERMISSION" },
            [
                new GrokPermissionOption("allow", "允许", "allow_once"),
                new GrokPermissionOption("reject", "拒绝", "reject_once"),
            ],
            new JsonObject());
        ShowPermissionCard(runtime, request);
        return runtime.Rows.OfType<PermissionCardRow>().Count() - before;
    }

    /// <summary>给某工作区的会话投一张 elicitation 卡并立刻撤销：验证卡片落在属主会话流。</summary>
    internal string ProbeElicitationCardIn(string cwd, string localId)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return "no-runtime";
        var toolCallId = "iso-elic-" + localId;
        _ = RequestElicitationAsync(runtime, new JsonObject
        {
            ["message"] = "ISO-ELICITATION",
            ["mode"] = "form",
            ["toolCallId"] = toolCallId,
        });
        var hasCard = runtime.Rows.LastOrDefault() is ElicitationCardRow;
        DismissInteractionCard(runtime, toolCallId);
        return hasCard ? "card" : "none";
    }

    /// <summary>某工作区某条会话流里的交互卡（权限 / 表单）条数。</summary>
    internal int ProbeCardsIn(string cwd, string localId) =>
        ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?
            .Rows.Count(r => r is PermissionCardRow or ElicitationCardRow) ?? -1;

    /// <summary>检查器通道 id 列表（每条会话一条 primary:ws:local）。</summary>
    internal IReadOnlyList<string> ProbeInsChannelIds()
    {
        Inspector.RefreshChannels();
        return InsChannels.Select(c => c.Id).ToList();
    }

    /// <summary>检查器报文桶数（取证：回收后应与通道列表一致，不随历史会话累积）。</summary>
    internal int ProbeInsBufferCount => Inspector.BufferCount;

    /// <summary>页头探针（保留实例标识；胶囊已随盾牌移除）。</summary>
    internal string ProbeReviewGoal() =>
        ReviewLoop.Snapshot().Goal is { } goal
            ? $"{goal.Status}:{goal.MessageId ?? "-"}:{goal.Reason ?? "-"}"
            : "<none>";

    /// <summary>复核回路服务实例标识：按工作区各一份，不随切换复用。</summary>
    internal int ProbeReviewLoopId => ReviewLoop.GetHashCode();

    /// <summary>取证探针入口：直接驱动回路状态机（无头截图用）。</summary>
    internal ReviewLoopService ProbeReviewLoop => ReviewLoop;

    /// <summary>该工作区某条会话的推理强度字段（恢复路径读它）。</summary>
    internal string ProbeEffortIn(string cwd, string localId)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId);
        return runtime?.EffortId ?? "<none>";
    }

    /// <summary>该工作区某条会话的用量标量（后台回合应只写它自己）。</summary>
    internal long ProbeTurnUsedIn(string cwd, string localId)
    {
        var runtime = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId);
        return ContextBudget.TurnUsed(runtime?.TurnUsage) ?? 0;
    }

    /// <summary>等后台会话的回合结束（Busy 落下）。</summary>
    internal Task ProbeWaitTurnIdleInAsync(string cwd, string localId, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        return Task.Run(async () =>
        {
            while (Environment.TickCount64 < deadline)
            {
                var idle = false;
                await _ui.InvokeAsync(() =>
                    idle = ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.Busy == false);
                if (idle) return;
                await Task.Delay(100);
            }
        });
    }

    internal string ProbeActiveLocalId => _activeSession?.LocalId ?? "";

    /// <summary>E1：第一个已回收的会话（按本地 id）。</summary>
    internal string ProbeFirstReclaimed =>
        _sessionRuntimes.FirstOrDefault(r => r.Reclaimed)?.LocalId ?? "";

    /// <summary>会话的 ACP 会话 id（回收 / 复原前后比对用）。</summary>
    internal string ProbeSessionIdOf(string localId) =>
        _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId)?.SessionId ?? "";

    internal IReadOnlyList<string> ProbeTabIds => SessionTabs.Select(t => t.LocalId).ToList();

    internal int ProbeRowCount(string localId) =>
        _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId)?.Rows.Count ?? -1;

    /// <summary>探针：Super 全局会话里是否存在包含该文本的系统行（重载 / 失败提示的可见证据）。</summary>
    internal bool ProbeSuperHasSystemRow(string text) =>
        _superRuntime is { } runtime &&
        runtime.Rows.OfType<SystemRow>().Any(row => row.Text.Contains(text, StringComparison.Ordinal));

    /// <summary>探针：Super 会话的 user / assistant 行数（重载前后不变即历史未丢）。</summary>
    internal (int User, int Assistant) ProbeSuperHistoryCounts() =>
        _superRuntime is { } runtime
            ? (runtime.Rows.OfType<UserRow>().Count(), runtime.Rows.OfType<AssistantRow>().Count())
            : (0, 0);

    /// <summary>perf 探针：该会话「更新应用 / 流式落盘」两条通路的分配量与耗时（自上次 Reset）。</summary>
    internal string ProbeFlushDiagText(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return "none";
        var c = runtime.Controller!;
        var metrics = SessionController.DiagSamplingEnabledForTest || Coax.Desktop.Services.StartTrace.Enabled;
        return $"apply={c.DiagApplyCount}/{c.DiagApplyAllocBytes / 1048576.0:0.0}MB/{c.DiagApplyMs:0}ms " +
               $"flush={c.DiagFlushCount}/{c.DiagFlushAllocBytes / 1048576.0:0.0}MB/{c.DiagFlushMs:0}ms " +
               $"metrics={(metrics ? "on" : "off")} allocProbes={SessionController.AllocProbeCallsForTest}";
    }

    internal void ResetFlushDiagFor(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        runtime?.Controller!.ResetDiag();
    }

    /// <summary>V2.5：分页窗口状态（总行数 / 可见行数 / 是否还有更早 / 窗口起点）。</summary>
    internal string ProbeWindowState() =>
        $"rows={Rows.Count} shown={DisplayRows.Count} earlier={HasEarlier} hidden={HiddenEarlierCount} " +
        $"sourceHidden={(_activeSession?.Transcript is { } src ? src.LinesBefore(_activeSession?.TranscriptCursor ?? 0) : 0)} " +
        $"floor={_activeSession?.FoldFloor ?? -1} protected={_activeSession?.ProtectedStart ?? -1} " +
        $"realized={_activeSession?.RealizedRenderRows ?? -1} chars={_activeSession?.RowChars ?? 0} " +
        $"revealed={_activeSession?.RevealedRows ?? 0} " +
        $"transcriptCursor={_activeSession?.TranscriptCursor ?? -1} transcriptEarlier={_activeSession?.HasTranscriptEarlier ?? false} " +
        $"label='{LoadEarlierText}' start={_activeSession?.RowWindowStart ?? -1} " +
        $"first={(DisplayRows.Count > 0 ? RowsIndexOf(DisplayRows[0]) : -1)}";

    /// <summary>G4：当前会话因行上限被丢弃的行数（取证用）。</summary>
    internal int ProbeTrimmedRows => _activeSession?.TrimmedRows ?? -1;

    /// <summary>§5 流式压力探针：当前会话的积压字节、队列年龄、行数与背压次数。</summary>
    internal (long Bytes, double AgeMs, int Rows, int Shown, long Stalls) ProbeStreamNumbers()
    {
        var rt = _activeSession;
        if (rt is null) return (0, 0, 0, 0, 0);
        return (rt.PendingUpdates.Bytes, rt.PendingUpdates.Age.TotalMilliseconds,
            rt.Rows.Count, rt.DisplayRows.Count, rt.PendingUpdates.Stalls);
    }

    /// <summary>V4.1：灌入 worker 转录行（真实数据来自 worker 报文），并刷新空态可见性。</summary>
    internal void ProbeSeedWorkerTranscript(int rows)
    {
        WorkerTranscript.Clear();
        for (var i = 0; i < rows; i++)
            WorkerTranscript.Add(new AssistantRow($"worker 转录第 {i} 行：贴底对照。"));
        OnPropertyChanged(nameof(HasWorkerTranscript));
    }

    /// <summary>
    /// 工具行渲染探针：造一条大输出工具行（默认 read 语义，首 5 + 省略 + 尾 3），
    /// 返回预览的行数与省略标记形态。正文按 60 列分行，避免依赖窗口宽度。
    /// </summary>
    internal string ProbeSeedToolRow(string name, string kind, int lines)
    {
        var rt = _activeSession;
        if (rt is null) return "no-active";
        var sb = new StringBuilder(Math.Max(0, lines) * 61);
        for (var i = 0; i < lines; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append("line ").Append(i.ToString("D6")).Append(' ')
              .Append(new string((char)('a' + i % 26), 50));
        }
        var text = sb.ToString();
        var row = new ToolRow("probe-tool-" + Guid.NewGuid().ToString("N")[..8],
            name, kind, $"{name} probe {lines} lines");
        row.Status = "completed";
        row.FoldMode = FoldMode.Preview;
        row.SetFullOutput(text);
        row.Sections.Add(new ToolSection("输出", "output", text[..Math.Min(text.Length, 64_000)]));
        row.RefreshPreview();
        rt.Rows.Add(row);
        var preview = row.PreviewText;
        var previewLines = preview.Length == 0 ? 0 : preview.Split('\n').Length;
        var hasEllipsis = preview.Contains('…');
        var hasCount = preview.Contains("lines");
        return $"rows={rt.Rows.Count} chars={text.Length} previewLines={previewLines} " +
               $"ellipsis={hasEllipsis} counted={hasCount} previewChars={preview.Length}";
    }

    /// <summary>
    /// Phase 6 图片预览：-Live 下磁盘历史不会回放，直接给当前会话灌一段长转录，
    /// 再追加附图用户行，保证「长会话 + 图片预览」在同一次目视里可判定。
    /// </summary>
    internal string ProbeSeedLongTranscript(int pairs)
    {
        var rt = _activeSession;
        if (rt is null) return "no-active";
        for (var i = 1; i <= pairs; i++)
        {
            rt.Rows.Add(new UserRow($"长会话样本 #{i}：继续推进这一轮排查。"));
            rt.Rows.Add(new AssistantRow($"样本回答 #{i}：已完成第 {i} 轮，记录保留在会话流里。"));
        }
        return $"rows={rt.Rows.Count} pairs={pairs}";
    }

    /// <summary>
    /// PF2 / Phase 6 图片预览：在当前（长）会话里追加一条带真实附图的用户行，
    /// 缩略图后台解码，用于目视回归与截图。返回行数与缩略图就绪状态。
    /// </summary>
    internal string ProbeSeedUserImageRow(string path, string text)
    {
        var rt = _activeSession;
        if (rt is null) return "no-active";
        var attachment = new ImageAttachment(path, "image/png", "", new FileInfo(path).Length).ForEcho();
        rt.Rows.Add(new UserRow(text, [attachment]));
        return $"rows={rt.Rows.Count} file={Path.GetFileName(path)} bytes={attachment.Bytes}";
    }

    /// <summary>最后一条附图用户行的缩略图是否已解码（长会话图片预览取证用）。</summary>
    internal string ProbeUserImageThumbState()
    {
        var rt = _activeSession;
        if (rt is null) return "no-active";
        for (var i = rt.Rows.Count - 1; i >= 0; i--)
        {
            if (rt.Rows[i] is not UserRow { HasImages: true } row) continue;
            var image = row.Images[0];
            return $"rows={rt.Rows.Count} thumb={(image.Thumb is null ? "pending" : "ready")} " +
                   $"mime={image.MimeType} label={image.Label}";
        }
        return "no-image-row";
    }

    /// <summary>V4.1：造一个「忙碌」worker 页签，观察转录是否压住忙碌三点。</summary>
    internal void ProbeSeedBusyWorkerTab() =>
        WorkerSessionTabs.Insert(0, new WorkerSessionTabRow("probe-worker", "probe-worker", "running", true, false, true));

    internal int ProbeUnread(string localId) =>
        _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId)?.Unread ?? -1;

    /// <summary>
    /// S8：把当前会话写成一份 summary.json（真实 agent 会自己写；mock agent 不落盘）。
    /// 落点服从 <see cref="GrokSessionDisk.HomeOverride"/>，只在隔离目录里动手。
    /// </summary>
    internal string ProbeSaveActiveSummary(string title = "r22-restore")
    {
        var id = _activeSession?.SessionId;
        if (string.IsNullOrEmpty(id)) return "no-active";
        var body = new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = id, ["cwd"] = Cwd },
            ["session_summary"] = title,
            ["created_at"] = DateTimeOffset.UtcNow.ToString("o"),
            ["updated_at"] = DateTimeOffset.UtcNow.ToString("o"),
            ["current_model_id"] = "grok-4.7",
            ["num_chat_messages"] = 9,
        };
        foreach (var dir in GrokSessionDisk.EncodeGrokSessionCwdCandidates(Cwd))
        {
            var target = Path.Combine(GrokSessionDisk.GetGrokSessionsRoot(), dir, id);
            try
            {
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "summary.json"), body.ToJsonString());
                return target;
            }
            catch
            {
                // 换下一个目录名候选。
            }
        }
        return "unreachable";
    }

    /// <summary>S5 取证：直接写一条历史摘要（真实 agent 的 summary.json 同构）。</summary>
    internal string ProbeSeedSummary(string id, string title, int minutesAgo, int messages = 12)
    {
        var stamp = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToString("o");
        var body = new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = id, ["cwd"] = Cwd },
            ["session_summary"] = title,
            ["created_at"] = stamp,
            ["updated_at"] = stamp,
            ["current_model_id"] = "grok-4.7",
            ["num_chat_messages"] = messages,
        };
        foreach (var dir in GrokSessionDisk.EncodeGrokSessionCwdCandidates(Cwd))
        {
            var target = Path.Combine(GrokSessionDisk.GetGrokSessionsRoot(), dir, id);
            try
            {
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "summary.json"), body.ToJsonString());
                return id;
            }
            catch
            {
                // 换下一个目录名候选。
            }
        }
        return "unreachable";
    }

    /// <summary>S2 / S4：页签数与列表条数的快照（探针断言用）。</summary>
    internal string ProbeSessionCounts() =>
        $"runtimes={_sessionRuntimes.Count} tabs={SessionTabs.Count} listed={Sessions.Count} " +
        $"live={_sessionRuntimes.Count(r => !r.Reclaimed)}";

    /// <summary>S5：置顶 / 取消置顶（走同一条命令路径，含持久化与重排）。</summary>
    internal string ProbeTogglePin(string sessionId)
    {
        var item = Sessions.FirstOrDefault(s => s.SessionId == sessionId);
        if (item is null) return "missing";
        TogglePinSession(item);
        return $"pinned={item.IsPinned} first={Sessions.FirstOrDefault()?.SessionId}";
    }

    /// <summary>S5：重命名（写 summary.json），返回磁盘上的标题。</summary>
    internal string ProbeRename(string sessionId, string title)
    {
        var item = Sessions.FirstOrDefault(s => s.SessionId == sessionId);
        if (item is null) return "missing";
        RequestRenameSession(item);
        RenameSessionTitle = title;
        ConfirmRenameSession();
        var disk = GrokSessionDisk.ListSessions(Cwd, null).Sessions
            .FirstOrDefault(s => s.SessionId == sessionId);
        return $"title='{disk?.Title}' pending={HasPendingDeleteSession}";
    }

    /// <summary>S6：删除会话（两步确认的第二拍），附带磁盘目录是否还在。</summary>
    internal async Task<string> ProbeDeleteAsync(string sessionId)
    {
        var item = Sessions.FirstOrDefault(s => s.SessionId == sessionId);
        if (item is null) return "missing";
        var dir = ProbeSessionDir(sessionId);
        var dirBefore = Directory.Exists(dir);
        RequestDeleteSession(item);
        var confirmText = PendingDeleteText;
        await ConfirmDeleteSessionAsync().ConfigureAwait(true);
        return $"confirmLen={confirmText.Length} dir={dirBefore}->{Directory.Exists(dir)}";
    }

    /// <summary>磁盘上该会话的目录（不依赖产品内部结构，按公开的编码规则拼）。</summary>
    internal string ProbeSessionDir(string sessionId)
    {
        var root = GrokSessionDisk.GetGrokSessionsRoot();
        foreach (var dir in GrokSessionDisk.EncodeGrokSessionCwdCandidates(Cwd))
        {
            var candidate = Path.Combine(root, dir, sessionId);
            if (Directory.Exists(candidate)) return candidate;
        }
        return Path.Combine(root, "(not-found)", sessionId);
    }

    /// <summary>S6：按本地 id 关掉会话页签（右键「关闭」的同一条路径）。</summary>
    internal bool ProbeCloseSession(string localId)
    {
        var tab = SessionTabs.FirstOrDefault(t => t.LocalId == localId);
        if (tab is null) return false;
        _ = CloseSessionTabAsync(tab);
        return true;
    }

    /// <summary>S1 / E1：某会话的 agent 进程是否还活着。</summary>
    internal bool ProbePidAlive(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null || runtime.Session!.ProcessId is not > 0) return false;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(runtime.Session!.ProcessId!.Value);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>S3：整段会话流的正文字符总数（后台回合继续产出时它单调增长）。</summary>
    internal int ProbeTextTotal(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return -1;
        var total = 0;
        foreach (var row in runtime.Rows)
        {
            total += row switch
            {
                AssistantRow a => a.Text?.Length ?? 0,
                ThoughtRow th => th.Text?.Length ?? 0,
                _ => 0,
            };
        }
        return total;
    }

    /// <summary>S3：会话流里最后一条朗读正文的字符数（后台继续产出时它在增长）。</summary>
    internal int ProbeStreamLength(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return -1;
        for (var i = runtime.Rows.Count - 1; i >= 0; i--)
        {
            switch (runtime.Rows[i])
            {
                case AssistantRow a: return a.Text?.Length ?? 0;
                case ThoughtRow th: return th.Text?.Length ?? 0;
            }
        }
        return 0;
    }

    /// <summary>S3：某会话当前的末行摘要（切走 / 切回比对连续性）。</summary>
    internal string ProbeLastRow(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null || runtime.Rows.Count == 0) return "<empty>";
        var last = runtime.Rows[^1];
        return $"{runtime.Rows.Count}|{last.GetType().Name}|streaming={last is IStreamingRow}";
    }

    /// <summary>S3：会话头部的状态行（「正在载入历史会话」占位不该留在流里）。</summary>
    internal bool ProbeHasReplayNotice(string localId) =>
        _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId)?.Rows
            .OfType<SystemRow>().Any(r => r.Text.Contains("正在载入历史会话")) ?? false;

    /// <summary>S2：页头 / 侧栏显示的会话数与当前 id。</summary>
    internal string ProbeActiveSessionInfo() =>
        $"active={_activeSession?.LocalId} id='{_activeSession?.SessionId}' " +
        $"count={_sessionRuntimes.Count} live={_sessionRuntimes.Count(r => !r.Reclaimed)} " +
        $"tabs={string.Join(",", SessionTabs.Select(t => t.LocalId))} sessionText='{SessionText}'";

    internal IReadOnlyList<string> ProbeWorkspaces() => Workspaces.Select(w =>
        $"{w.DisplayName} path='{w.Path}' current={w.IsCurrent} missing={w.IsMissing} " +
        $"agents={w.Agents.Count} running={w.RunningCount}").ToList();

}
#endif
