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
using Coax.Desktop.Services.Superagent;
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

    internal Task ProbeSendAsync(string text) => SendTextAsync(text);

    internal Task ProbeReclaimIdleAsync() => EnforceSessionCapAsync(TimeSpan.Zero);

    internal Task ProbeCapAsync() => EnforceSessionCapAsync();

    internal bool ProbeActivate(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        if (runtime is null) return false;
        ActivateSession(runtime);
        return true;
    }

    /// <summary>F5: CLI goto — resolve a session by local or ACP id.</summary>
    internal bool CliActivateSession(string id)
    {
        // 面板路由 §5.5：TODO「会话」/ 回报链接与 CLI goto 都是导航动作，先回 Conversation。
        ShowMainPanel(MainPanel.Conversation);
        var runtime = _sessionRuntimes.FirstOrDefault(r =>
            string.Equals(r.LocalId, id, StringComparison.Ordinal) ||
            string.Equals(r.SessionId, id, StringComparison.Ordinal));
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

    /// <summary>探针：真实组合根装配出的 Super 工具名（命令面 §1.2 的三件套是否真的挂上）。</summary>
    internal IReadOnlyList<string> ProbeSuperagentToolNames =>
        _superTools is { } tools
            ? tools.CreateTools()
                .Where(t => t is Microsoft.Extensions.AI.AIFunction)
                .Select(t => ((Microsoft.Extensions.AI.AIFunction)t).Name)
                .Where(name => name.Length > 0)
                .ToList()
            : [];

    /// <summary>探针：Super 会话登记的命令面（名称 + 参数名），用于核对 session.create 的 task 参数。</summary>
    internal IReadOnlyList<(string Name, IReadOnlyList<string> Params)> ProbeSuperagentCommands =>
        _superRegistry is { } registry
            ? registry.Describe()
                .Select(d => (d.Name, (IReadOnlyList<string>)d.Params.Select(p => p.Name).ToList()))
                .ToList()
            : [];

    /// <summary>探针：按真实注册表执行一条命令（从后台线程调用，经 IUiDispatcher 封送回 UI）。</summary>
    internal Task<CoaxCommandResult> ProbeSuperagentDoAsync(string name, System.Text.Json.Nodes.JsonObject? args = null) =>
        _superRegistry is { } registry
            ? registry.ExecuteAsync(name, args, approved: false)
            : Task.FromResult(CoaxCommandResult.Failure("SUPERAGENT_DISABLED"));

    /// <summary>探针：Super 运行时与压缩读数（SA10）。</summary>
    internal SessionRuntime? ProbeSuperagentRuntime => _superSession?.Runtime;

    internal int ProbeSuperagentTurnCount => _superSession?.TurnCountForProbe ?? 0;

    /// <summary>
    /// 探针：按生产用量采集路径喂一个「工具循环」（N 次调用、同一 prompt），
    /// 用来核对环的分子取最后一次 prompt 而不是累加和。
    /// </summary>
    internal void ProbeSuperagentFeedToolLoop(int calls, long prompt, long output) =>
        _superSession?.ProbeFeedToolLoop(calls, prompt, output);

    internal (int Calls, long Input, long LastPrompt, long? Context) ProbeSuperagentUsage =>
        _superSession?.ProbeUsageSnapshot ?? default;

    internal int ProbeSuperagentStoredCompactions => _superStore?.LoadSnapshot().Compactions.Count ?? 0;

    internal Task<SuperagentOutcome> ProbeSuperagentCompactAsync(CancellationToken ct = default) =>
        _superSession is { } session
            ? session.CompactContextAsync(ct)
            : Task.FromResult(SuperagentOutcome.Fail("SUPERAGENT_DISABLED", "Super agent 未启用"));

    /// <summary>F5: CLI goto — open a file in the viewer (workspace-relative paths allowed).</summary>
    internal bool CliOpenFile(string path)
    {
        var full = Path.IsPathRooted(path) ? path : Path.Combine(_state.Cwd, path);
        if (!File.Exists(full)) return false;
        FileViewer.Open(full);
        return true;
    }

    /// <summary>F5: <c>file open-changed</c> — reveal the source-control change list.</summary>
    internal bool CliOpenChanged()
    {
        Details.ShowPaneTab(DetailsTabsViewModel.SourceControlTabIndex);
        return true;
    }

    /// <summary>
    /// F5: <c>file diff [--staged] [path]</c> — open the diff pane for a changed file.
    /// Without <paramref name="path"/> the first change (staged or any) is selected.
    /// </summary>
    internal bool CliShowDiff(string? path, bool staged)
    {
        // 数据源取源代码管理的 git 变更集：只有它带 index/worktree 两列，能区分暂存区。
        // agent 台账没有暂存语义，指定 path 时也要走同一份列表。
        var files = SourceControl.Changes;
        ChangeEntry? target = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var full = Path.IsPathRooted(path) ? path : Path.Combine(_state.Cwd, path);
            var relative = path.Replace('\\', '/');
            target = files.FirstOrDefault(e =>
                string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.GitPath, relative, StringComparison.OrdinalIgnoreCase));
            // 指定 path 时 --staged 仍然是过滤条件：该文件没有暂存改动就不打开。
            if (target is not null && staged && !IsStaged(target)) target = null;
        }
        else
        {
            target = staged ? files.FirstOrDefault(IsStaged) : files.FirstOrDefault();
        }
        if (target is null) return false;
        Details.ShowPaneTab(DetailsTabsViewModel.SourceControlTabIndex);
        OpenSourceControlDiff(target);
        // 选中条目不会自动取内容：按 --staged 语义显式加载（已加载的工作树 diff 对暂存请求要重取）。
        _ = staged ? SourceControl.EnsureStagedDiffAsync(target) : SourceControl.EnsureDiffAsync(target);
        return true;
    }

    /// <summary>git porcelain 的 index 列（XY 的第一位）非空且不是未跟踪。</summary>
    private static bool IsStaged(ChangeEntry entry) =>
        entry.GitCode.Length > 0 && entry.GitCode[0] != ' ' && entry.GitCode[0] != '?';

    /// <summary>F5 / PF2: open the diff pane for a prepared entry (probe feeds a synthetic 5k-line diff).</summary>
    internal bool CliShowDiffEntry(ChangeEntry? entry)
    {
        if (entry is null) return false;
        Details.ShowPaneTab(DetailsTabsViewModel.SourceControlTabIndex);
        ShowDiff(entry);
        return true;
    }

    /// <summary>F5: <c>terminal list</c> — tab id / title / active flag for the current workspace.</summary>
    internal IReadOnlyList<(string Id, string Title, bool Active)> CliTerminalList()
    {
        var active = Workbench.ActiveTerminalId;
        return Workbench.Terminals.Select(t => (t.Id, t.Title, string.Equals(t.Id, active, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>F5: <c>terminal split</c> — move a terminal tab into the secondary pane group.</summary>
    internal void CliSplitTerminal(string? id)
    {
        var key = string.IsNullOrWhiteSpace(id) ? Workbench.ActiveTerminalId : id;
        if (string.IsNullOrWhiteSpace(key)) return;
        SplitDetailsTabCommand.Execute(key);
    }

    /// <summary>F5: <c>terminal send</c> — write text into a terminal tab (besides the active one by default).</summary>
    internal bool CliSendTerminal(string? id, string text) => Workbench.SendToTerminal(id, text);

    /// <summary>F5: <c>terminal wait --for tui-idle</c> — run state and latest output tick of a tab.</summary>
    internal (bool Running, long LastOutputTicks) CliTerminalIdleState(string? id) =>
        Workbench.TerminalIdleState(id);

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

    /// <summary>按 cwd 取驻留工作区（探针用）；未驻留返回 null。</summary>
    internal WorkspaceState? ProbeWorkspaceAt(string cwd)
    {
        var full = WorkspaceLauncher.Normalize(cwd);
        return full is not null && _host?.Residents.TryGetValue(full, out var state) == true ? state : null;
    }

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

    /// <summary>给后台工作区的会话发一轮（不切视图）：验证回合产物 / 用量不落到当前会话。</summary>
    internal async Task ProbeSendInAsync(string cwd, string localId, string text)
    {
        if (ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.Controller is { } controller)
            await controller.SendAsync(text).ConfigureAwait(false);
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

    /// <summary>视图每帧布局收尾回报的已实现渲染行数（虚拟化面板 CacheLength=0，只有视口内的行带布局树）。</summary>
    internal void NoteRealizedTranscriptRows(int realized)
    {
        if (_activeSession is { } runtime) runtime.RealizedRenderRows = Math.Max(0, realized);
    }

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
    /// <summary>
    /// 建一个工作区的状态与轻量服务（文件树 / 文件查看器 / 自动化与 VPN 面板）。
    /// 运行时不在这里建：首个 agent、终端或服务请求才走 <see cref="BuildRuntime"/>（§九 X1）。
    /// </summary>
    /// <summary>本进程的 leader 属主标识：同一进程内所有工作区共用一份身份。</summary>
    private static readonly string LeaderWindowId = LeaderSessionClaimStore.MakeWindowId();

    /// <summary>
    /// 首次用到文件树时接线（幂等）。只订阅文件树自己的事件；
    /// 跨面板回调在事件真正触发时才取另一个面板，避免「点开文件树就把查看器也建出来」。
    /// </summary>
    private void WireFileTree(WorkspaceState state)
    {
        if (state.FileTreeWired) return;
        state.FileTreeWired = true;
        // 「添加到对话」：把路径插进输入卡光标处并聚焦，不自动发送（dsh 0.2.3-alpha.1）。
        state.FileTree.AddToChatRequested += file => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            Composer.InsertAtCaret(Composer.MentionPath(file).TrimEnd());
            FocusComposerAt(Composer.CaretIndex);
            AddAction("已加入对话：" + Path.GetFileName(file), "chat", "已插入文件引用");
        });
        // 右键「复制路径 / 复制相对路径」：原实现只发事件、全仓没有订阅方，
        // 菜单点了没有任何效果（真 bug）。这里落到进程级剪贴板实现上，
        // 带重试与失败提示：剪贴板被其它进程占用时不能静默。
        state.FileTree.RequestClipboardText += text => Post(() => _ = CopyFileTreeTextAsync(text));
        // 文件树的打开事件只对当前工作区起效：后台工作区的树不在屏幕上。
        state.FileTree.FileOpened += file => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            // 树点击与工具行共用同一个打开入口：视图层负责把页签切换合并成一次重排。
            if (FileOpenRequested is { } openInView)
            {
                openInView(file);
                return;
            }
            FileViewer.Open(file);
            OpenFilesTab();
        });
    }

    /// <summary>
    /// 文件树的复制族（绝对路径 / 相对路径）：带重试地写剪贴板；失败弹 toast，
    /// 不再出现「菜单点了、剪贴板没变」的静默状态。
    /// </summary>
    private async Task CopyFileTreeTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var copied = await UiDefaults.CopyPaste.TrySetTextAsync(text).ConfigureAwait(true);
        if (copied)
        {
            AddAction("已复制：" + text, "files", "已复制路径");
            return;
        }
        AddAction("复制路径失败：" + text, "files", "");
        ShowToast("复制路径失败：剪贴板被其它程序占用或不可用，请重试");
    }

    /// <summary>首次用到查看器时接线（幂等）。</summary>
    private void WireFileViewer(WorkspaceState state)
    {
        if (state.FileViewerWired) return;
        state.FileViewerWired = true;
        // 「最近打开」对文件树 / 工具行 / Ctrl+P 一视同仁：查看器每打开一个文件就记一次。
        state.FileViewer.Opened += path => QuickOpenService.Touch(state.Cwd, path);
        // 页签切换即定位文件树（VS Code autoReveal）：文件面板可见时强制定位；面板隐藏时只在已加载后定位。
        state.FileViewer.TabActivated += path => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            if (state.FileTree.Loaded || ShowFilesPanel) state.FileTree.RevealAndSelect(path);
        });
        // 「添加到对话」：查看器页签 / 工具条的同一入口，插到输入卡光标处并聚焦，不自动发送。
        state.FileViewer.AddToChatRequested += path => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            Composer.InsertAtCaret(Composer.MentionPath(path).TrimEnd());
            FocusComposerAt(Composer.CaretIndex);
            AddAction("已加入对话：" + Path.GetFileName(path), "chat", "已插入文件引用");
        });
        // 「在文件树中定位」：展开文件面板并选中目标，即使树从未加载也执行。
        state.FileViewer.RevealInTreeRequested += path => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            OpenFilesTab();
            state.FileTree.RevealAndSelect(path);
        });
    }

    /// <summary>首次用到源代码管理时接线（幂等）。</summary>
    private void WireSourceControl(WorkspaceState state)
    {
        if (state.SourceControlWired) return;
        state.SourceControlWired = true;
        // 源代码管理：点行开 Diff（左侧文件列表切到本页的 git 变更集）；右键 / 外部入口开文件。
        state.SourceControl.DiffRequested += entry => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            OpenSourceControlDiff(entry);
        });
        // 回合快照：列表 / diff / 恢复都走工作区的影子 Git 服务。
        state.SourceControl.TurnHistoryRequested += () => Post(() =>
        {            if (!ReferenceEquals(state, _state)) return;
            OpenTurnHistoryCommand.Execute(null);
        });
        // git 写操作（提交 / 暂存 / 丢弃 / 切分支 / 贮藏）改的是同一棵工作树：
        // 文件面板若已构造就刷新一次装饰，提交后徽章自动消失，不必再手点刷新。
        // 用 FileTreeIfConstructed 是为了不把还没打开过的文件面板顺手建出来。
        state.SourceControl.WorktreeChanged += () => Post(() =>
        {
            if (state.FileTreeIfConstructed is { Loaded: true } tree) tree.RefreshGitStatusAsync();
        });
        // diff 是点开后才在后台生成的：生成完再刷新一次正在展示的 Diff 面板。
        state.SourceControl.DiffUpdated += entry => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            if (ReferenceEquals(SelectedDiffFile, entry)) FillDiffView(entry);
        });
        // 刷新重建了 ChangeEntry 列表：选中项按 GitPath 接到新条目，别让行高亮和覆盖层停在旧对象上。
        state.SourceControl.ChangesRebuilt += _ => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            RemapSourceControlSelection(state.SourceControl);
        });
        state.SourceControl.FileRequested += entry => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            if (FileOpenRequested is { } openInView)
            {
                openInView(entry.Path);
                return;
            }
            FileViewer.Open(entry.Path);
            OpenFilesTab();
        });
        // F1：AI 起草提交说明走现有 ACP 会话——把请求放进该工作区的输入框，不另开 agent。
        state.SourceControl.AiDraftRequested += prompt => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            InputText = prompt;
            ComposerFocusRequested?.Invoke();
            ShowToast("提交说明请求已填入输入框：发送后由 agent 起草");
        });
    }

    private WorkspaceState CreateWorkspaceState(string path)
    {
        var automation = _workspaceServices.CreateAutomation(path, message => AddLog(message, "automation"));
        // 手动「直接运行」turn 作业：从该工作区已激活且最近回合完成的会话取最后一条回答。
        automation.TurnRunNowInputProvider = workspace => _ui.CheckAccess()
            ? Task.FromResult(LastCompletedTurnForAutomationOnUi(workspace))
            : _ui.InvokeAsync(() => LastCompletedTurnForAutomationOnUi(workspace));
        var vpn = VpnService.Shared(path, message => AddLog(message, "vpn"));
        // 面板的「填入输入框」回调要按工作区判定是不是当前视图；state 还没构造完，用托管变量承接。
        WorkspaceState? panelOwner = null;
        var state = new WorkspaceState
        {
            Cwd = path,
            WorkspaceId = WorkspaceIdOf(path),
            Automation = automation,
            Vpn = vpn,
            LeaderClaims = new LeaderSessionClaimStore(LeaderWindowId),
            Ui = _ui,
        };
        panelOwner = state;
        // 文件树 / 查看器 / 源代码管理 / VPN / 自动化五个面板都按首次访问构造：
        // 启动路径不再为每个工作区建全部视图模型与事件订阅；自动化面板的窗口回调在首次访问时再接。
        state.AutomationPanelFactory = () => new AutomationPanelViewModel(automation, path,
            () => AutoContinueEnabled, value => SetAutoContinueEnabled(value),
            prompt => Post(() =>
            {
                // 「填入输入框」是用户显式动作：这里覆盖草稿是预期行为。
                if (panelOwner is null || !ReferenceEquals(panelOwner, _state)) return;
                InputText = prompt;
                ComposerFocusRequested?.Invoke();
            }));
        // 文件树 / 查看器 / 源代码管理三个面板的事件在首次用到时各自接线
        //（见 WireFileTree / WireFileViewer / WireSourceControl）：
        // 不打开文件面板的工作区不建这三份视图模型，启动路径少一段构造与订阅。
        // cron 到点：逐条记进本工作区的提醒列表；当前工作区顺手处理（输入框为空才填），
        // 后台工作区只入列，切回来时逐条展示。
        // cron 的 agent 段（runAgent）：日志路径交给本工作区会话，最终回答进飞书卡片。
        WireCronAgent(state);
        // turn 校验失败：日志路径回传发起作业的原会话，修完一轮再复检。
        WireTurnFix(state);
        state.Automation.JobFired += job => Post(() =>
        {
            state.AutomationPanel.AddReminder(job);
            if (ReferenceEquals(state, _state)) OnCronFired(job);
        });
        // 自动化运行事件写进会话流（对齐 ChatACP validationEvent）：回调可能来自后台线程，统一回 UI。
        automation.EventRaised += evt => Post(() => ApplyAutomationEvent(state, evt));
        // 置顶按工作区装载：切过去按它自己的标记重排历史列表。
        LoadPins(state);
        return state;
    }

    /// <summary>
    /// 切工作区：把当前字段写回旧状态，再取目标工作区的字段与镜像。
    /// 窗口的 <c>DataContext</c> 与可视化树都不动（§九 S4），只发属性变更通知。
    /// </summary>
    public void AttachWorkspace(WorkspaceState state)
    {
        if (ReferenceEquals(state, _state)) return;
        // 旧工作区的 SCM 提示浮层（分支枚举 / 提交说明）不跟着切换：收起并按代次号丢弃在途枚举。
        if (_state is { } leaving && leaving.SourceControl.PromptOpen)
            leaving.SourceControl.PromptCancelCommand.Execute(null);
        // 切走的工作区里的会话也按后台口径收口：多工作区驻留时不让每条会话都带满量会话流。
        if (_state is { } leavingWorkspace)
        {
            // TODO 页的轮询计时器只服务可见页面：页面保持打开，但切走时先停旧工作区这份。
            if (CurrentMainPanel == MainPanel.Todo) leavingWorkspace.TodoPage?.ClosePage();
            foreach (var session in leavingWorkspace.Sessions) session.TrimInactive();
            // D4：切走的工作区面板冻结后台刷新（git 扫描 / 服务事件），切回来补一次。
            leavingWorkspace.RegisterWindowPanels(Details, Workbench, AgentRuns);
            leavingWorkspace.SetPanelsFrozen(true);
            leavingWorkspace.IsActive = false;
            leavingWorkspace.LastActiveUtc = DateTime.UtcNow;
            // PF1: a workspace that stayed off screen releases its heavy panels and rebuilds on return.
            var cutoff = DateTime.UtcNow.AddMinutes(-WorkspaceState.HeavyPanelIdleMinutes);
            foreach (var idle in LiveSessions().Select(pair => pair.State)
                         .Distinct()
                         .Where(state => !ReferenceEquals(state, leavingWorkspace) &&
                                         !state.IsActive && state.LastActiveUtc < cutoff)
                         .ToList())
                idle.ReleaseHeavyPanels();
        }
        SaveWorkspaceState();
        _state = state;
        state.IsActive = true;
        state.LastActiveUtc = DateTime.UtcNow;
        state.RegisterWindowPanels(Details, Workbench, AgentRuns);
        state.SetPanelsFrozen(false);
        ApplyWorkspaceState();
        // 主面板是窗口级选择：切工作区保持页面，内容按新工作区重绑（TODO）/ 刷新（自动化）。
        if (CurrentMainPanel == MainPanel.Todo)
        {
            // 深闲释放（PF1）会把页面实例也收掉：新工作区没有实例时走按需创建路径。
            if (state.TodoPage is null) OpenTodoPageCommand.Execute(null);
            else state.TodoPage.Open();
        }
        else if (CurrentMainPanel == MainPanel.Automation)
        {
            AutomationPage?.RefreshCommand.Execute(null);
        }
        UiMessages.WorkspaceChanged(_state.Cwd);
        // 后台工作区的 cron 提醒已经逐条记进它的面板列表；切回来时按列表补放：
        // 每一条都落在「自动化 → cron 提醒」里可见，输入框仅在为空时取最后一条，草稿不动。
        var delivery = CronReminderDelivery.Build(_state.AutomationPanel.Reminders, InputText);
        foreach (var reminder in delivery.Delivered)
        {
            reminder.Delivered = true;
            Post(() => AddAction($"cron 提醒 {reminder.Title} → {Truncate(reminder.Prompt, 80)}",
                "automation", $"cron {reminder.JobId} 提醒"));
        }
        if (delivery.Fill is { } fill)
        {
            fill.Applied = true;
            InputText = fill.Prompt;
        }
        else if (delivery.PreservedCount > 0)
            Post(() => ShowToast($"该工作区有 {delivery.PreservedCount} 条 cron 提醒，草稿已保留"));
        // 切工作区会带走一批行与图片；在后台线程收一次，不卡当前切换。
        _ = Task.Run(MemoryGuard.TrimIfHigh);
    }

    /// <summary>把当前的右栏 / 草稿 / 会话画面状态写回 <see cref="_state"/>。</summary>
    private void SaveWorkspaceState()
    {
        if (_state is null) return;
        var s = _state;
        s.Runtime = _state.Runtime;
        s.ReviewLoop = _state.ReviewLoop;
        Details.SaveTo(s);
        s.SidePaneOpen = SidePaneOpen;
        s.SidePaneTab = SidePaneTab;
        s.TerminalOpen = TerminalOpen;
        s.WorkbenchNavCollapsed = WorkbenchNavCollapsed;
        // Super 表面显示时输入栏 / 滚动 / 未读属于 Super 运行时，不能写进工作区状态；
        // 工作区会话那份草稿在切进 Super 时已收进它自己的运行时，这里按它落盘。
        if (!_superSurfaceActive) Composer.SaveTo(s);
        else if (_activeSession is { } background)
        {
            s.InputText = background.DraftText;
            s.UnreadCount = background.Unread;
            s.AtBottom = background.AtBottom;
        }
        // 草稿与滚动位置按会话各记一份：切回来时恢复的是这条会话自己的，不会把 A 的草稿带进 B。
        if (!_superSurfaceActive && _activeSession is { } activeDraft)
        {
            activeDraft.DraftText = InputText;
            activeDraft.AtBottom = AtBottom;
        }
        s.SelectedAgent = SelectedAgent;
        s.SessionAgent = _sessionAgent;
        s.SessionFilter = SessionFilter;
        s.HasMoreSessions = HasMoreSessions;
        s.SessionLoadError = SessionLoadError;
        s.ReplayActive = ReplayActive;
        s.ReplayText = ReplayText;
        s.WorkflowScriptText = WorkflowScriptText;
        s.WorkflowNameInput = WorkflowNameInput;
        s.WorkflowStorageInput = WorkflowStorageInput;
        s.WorkflowPathInput = WorkflowPathInput;
        s.WorkflowInput = WorkflowInput;
        s.WorkflowStatusText = WorkflowStatusText;
        s.WorkerFilter = WorkerFilter;
        s.SelectedWorker = SelectedWorker;
        s.SelectedWorkflow = SelectedWorkflow;
        s.WorkflowMainMode = WorkflowMainMode;
        s.CreateForceNew = CreateForceNew;
        s.WorkerPrompt = WorkerPrompt;
        if (!_superSurfaceActive)
        {
            s.UnreadCount = UnreadCount;
            s.AtBottom = AtBottom;
        }
        s.ShowTrajectoryView = ShowTrajectoryView;

    }

    /// <summary>
    /// 启动后空闲时把状态投影空跑一遍：首刀切换不再付 JIT 与首次绑定求值的钱。
    /// 投影本身幂等（值都来自当前 <see cref="_state"/>），副作用由 `RestoringState` 兜住。
    /// </summary>
    public void PrewarmStateProjection()
    {
        var clock = Stopwatch.StartNew();
        ApplyWorkspaceState();
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.prewarm {clock.Elapsed.TotalMilliseconds:0.0}");
    }

    /// <summary>把 <see cref="_state"/> 的值装进字段并发出绑定通知；随后按活动会话补一次镜像。</summary>
#pragma warning disable MVVMTK0034 // 恢复状态必须直写后备字段：走属性 setter 会触发对 agent 的写操作
    private void ApplyWorkspaceState()
    {
        var s = _state;
        var stateClock = Stopwatch.StartNew();
        // 切工作区离开 Super 表面：必须赶在 Composer.RestoreFrom 覆盖输入栏之前收下 Super 的草稿 / 滚动。
        DeactivateSuperSurface();
        RestoringState = true;
        // 恢复期间抑制下拉的程序化赋值：不能因为换工作区给 agent 发一次 set_config_option。
        _applyingState = true;
        try
        {
            Details.RestoreFrom(s);
            Composer.RestoreFrom(s);
            _sidePaneOpen = s.SidePaneOpen;
            _terminalOpen = s.TerminalOpen;
            _workbenchNavCollapsed = s.WorkbenchNavCollapsed;
            _sidePaneTab = s.SidePaneTab;


            _sessionAgent = s.SessionAgent;
            _selectedAgent = s.SelectedAgent;



            _sessionFilter = s.SessionFilter;
            _hasMoreSessions = s.HasMoreSessions;
            _sessionLoadError = s.SessionLoadError;
            _replayActive = s.ReplayActive;
            _replayText = s.ReplayText;
            _workflowScriptText = s.WorkflowScriptText;
            _workflowNameInput = s.WorkflowNameInput;
            _workflowStorageInput = s.WorkflowStorageInput;
            _workflowPathInput = s.WorkflowPathInput;
            _workflowInput = s.WorkflowInput;
            _workflowStatusText = s.WorkflowStatusText;
            _workerFilter = s.WorkerFilter;
            _selectedWorker = s.SelectedWorker;
            _selectedWorkflow = s.SelectedWorkflow;
            _workflowMainMode = s.WorkflowMainMode;
            _createForceNew = s.CreateForceNew;
            _workerPrompt = s.WorkerPrompt;
            Stream.RestoreFrom(s);
            _showTrajectoryView = s.ShowTrajectoryView;

        }
        finally { _applyingState = false; }
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.scalars {stateClock.Elapsed.TotalMilliseconds:0.0}");

        OnPropertyChanged(nameof(DetailsOpen));
        // 外框可见性 = DetailsOpen && !MainPanelActive：切工作区是直接写字段再补通知，这里一并补。
        OnPropertyChanged(nameof(DetailsPanelVisible));
        OnPropertyChanged(nameof(DetailsMaximized));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0a {stateClock.Elapsed.TotalMilliseconds:0.0}");
        OnPropertyChanged(nameof(DetailsTab));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0b {stateClock.Elapsed.TotalMilliseconds:0.0}");
        OnPropertyChanged(nameof(WorkbenchTabOpen));
        OnPropertyChanged(nameof(FilesTabOpen));
        OnPropertyChanged(nameof(InspectorTabOpen));
        OnPropertyChanged(nameof(SourceControlTabOpen));
        OnPropertyChanged(nameof(AgentRunsTabOpen));
        OnPropertyChanged(nameof(SidePaneOpen));
        OnPropertyChanged(nameof(SidePaneTab));
        OnPropertyChanged(nameof(TerminalOpen));
        OnPropertyChanged(nameof(WorkbenchNavCollapsed));
        // 切工作区时这一组是直接写字段再补通知，派生属性要跟着补一次（否则窄轨态停在上一份布局）。
        OnPropertyChanged(nameof(WorkbenchNavRailShown));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0 {stateClock.Elapsed.TotalMilliseconds:0.0}");

        OnPropertyChanged(nameof(SelectedAgent));
        OnPropertyChanged(nameof(AgentText));
        // TODO 页按工作区：切换后内容与开关都要按目标工作区重投影。
        OnPropertyChanged(nameof(TodoPage));
        OnPropertyChanged(nameof(TodoPageOpen));

        OnPropertyChanged(nameof(SessionFilter));
        OnPropertyChanged(nameof(HasMoreSessions));
        OnPropertyChanged(nameof(SessionLoadError));
        OnPropertyChanged(nameof(ReplayActive));
        OnPropertyChanged(nameof(ReplayText));
        OnPropertyChanged(nameof(WorkflowScriptText));
        OnPropertyChanged(nameof(ScriptGutterText));
        OnPropertyChanged(nameof(WorkflowNameInput));
        OnPropertyChanged(nameof(WorkflowStorageInput));
        OnPropertyChanged(nameof(WorkflowPathInput));
        OnPropertyChanged(nameof(WorkflowInput));
        OnPropertyChanged(nameof(WorkflowStatusText));
        OnPropertyChanged(nameof(WorkerFilter));
        OnPropertyChanged(nameof(SelectedWorker));
        OnPropertyChanged(nameof(SelectedWorkflow));
        OnPropertyChanged(nameof(WorkflowMainMode));
        OnPropertyChanged(nameof(WorkerViewVisible));
        OnPropertyChanged(nameof(CreateForceNew));
        OnPropertyChanged(nameof(WorkerPrompt));
        OnPropertyChanged(nameof(CanSendWorker));
        OnPropertyChanged(nameof(UnreadCount));
        OnPropertyChanged(nameof(AtBottom));
        OnPropertyChanged(nameof(ShowTrajectoryView));
        OnPropertyChanged(nameof(ShowChatView));
        NotifyMainPanels();
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g1 {stateClock.Elapsed.TotalMilliseconds:0.0}");

        OnPropertyChanged(nameof(Cwd));
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(FileTree));
        OnPropertyChanged(nameof(FileViewer));
        // 源代码管理页每个工作区一份：不通知的话右栏的 ContentControl 还挂在旧工作区的 VM 上，
        // 列表、Git 菜单与行点击都会落在后台工作区（点击开 Diff 的回调按当前工作区判定后丢弃）。
        OnPropertyChanged(nameof(SourceControl));
        OnPropertyChanged(nameof(VpnPanel));
        OnPropertyChanged(nameof(AutomationPanel));
        OnPropertyChanged(nameof(Changes));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(Terminals));
        OnPropertyChanged(nameof(ActiveTerminalId));
        OnPropertyChanged(nameof(HasTerminalTab));
        OnPropertyChanged(nameof(SessionTabs));
        OnPropertyChanged(nameof(HasSessionTabs));
        OnPropertyChanged(nameof(Sessions));
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(DisplayRows));
        OnPropertyChanged(nameof(HasSession));
        OnPropertyChanged(nameof(IsTranscriptEmpty));
        NotifyEarlierChanged();
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(ShellTitle));
        OnPropertyChanged(nameof(BridgeEndpointText));
        OnPropertyChanged(nameof(McpRunning));
        OnPropertyChanged(nameof(McpEndpointText));
        OnPropertyChanged(nameof(McpSummaryText));
        OnPropertyChanged(nameof(StatusTip));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g2 {stateClock.Elapsed.TotalMilliseconds:0.0}");
        RefreshDetailsTabs();
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.tabs {stateClock.Elapsed.TotalMilliseconds:0.0}");
        RestoreSessionSurface();
        // 编排状态归工作区：按该工作区服务的最新快照重投影（后台期间的推送可能没落到卡上）。
        ProjectOrchestratorCard(s);
        // 历史列表按工作区恢复：分页缓存与置顶都挂在状态上，切回来直接重投影（无扫描）。
        ApplySessionFilter();
        RestoringState = false;
        // Diff 左栏回到 agent 台账（切工作区后旧的 git 变更集不再属于当前视图）。
        SetDiffFiles(null);
        // 覆盖层里选中的那条属于上一个工作区：收起并清空，等在新工作区里重新点开，
        // 避免画面停在别的仓库的 diff 上。
        if (DiffOpen) DiffOpen = false;
        if (SelectedDiffFile is not null) SelectedDiffFile = null;
        // 命令面板 / @ 提及 / Goal 浮层 / 会话历史都属于切换前的工作区：收起，避免旧查询或旧条目
        // 在新工作区里继续显示；输入历史也按工作区清空，↑ 不会取到另一块仓库的回合。
        PaletteOpen = false;
        if (MentionOpen) MentionOpen = false;
        if (GoalOpen) GoalOpen = false;
        if (HistoryOpen) HistoryOpen = false;
        HistoryWorkerId = null;
        RenamingSession = null;
        PendingDeleteSession = null;
        InputHistory.Reset();
        WorkerInputHistory.Reset();
        // 活动会话换了一条：宿主据此清选区、按目标会话恢复会话流滚动位置。
        SessionViewChanged?.Invoke(_activeSession);
        // worker 池 / workflow 目录 / 检查器通道都是按工作区建的运行时，窗口级列表要在切过来之后
        // 按本工作区的运行时重建；排到本帧之后，切换关键路径上不加目录扫描。
        QueueWorkspaceRuntimeProjection();
        // 停在该工作区的源代码管理页时补一次扫描。
        if (ShowSourceControlPanel) _ = SourceControl.RefreshAsync();
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.surface {stateClock.Elapsed.TotalMilliseconds:0.0}");
    }
#pragma warning restore MVVMTK0034

    /// <summary>切工作区后把页头 / 输入卡 / 会话流的镜像指回该工作区自己的活动会话。</summary>
    private void RestoreSessionSurface()
    {
        _session = _activeSession?.Session;
        var runtime = _activeSession;
        if (runtime is not null)
        {
            var pendingApplied = HibernationDraftRouting.ApplyPending(runtime, _pendingHibernationDrafts);
            if (pendingApplied && InputText.Length == 0) InputText = runtime.DraftText;
            if (runtime.HibernationReleased) _ = EnsureHibernatedRestoredAsync(runtime);
        }
        if (runtime is null)
        {
            SetIdleStatus();
            SetTurnUsage(null);
            SessionText = "";
            ActiveSessionTitle = "";
            Composer.ClearQueue();
            PlanEntries = [];
            PlanSummary = "";
            Composer.ClearModels();
            ModelText = "";
            RefreshSessionTabs();
            RefreshTrajectory();
            UpdateReplayBanner();
            return;
        }
        // 工作区切换不经过 ActivateSession：圆环和实时门控在这里按目标会话补一次投影。
        Composer.ResetLiveUsageGate();
        SetTurnUsage(runtime.TurnUsage);
        Composer.AdoptQueue(runtime.Queue);
        PlanEntries = runtime.PlanEntries;
        PlanSummary = runtime.PlanSummary;
        SessionText = string.IsNullOrEmpty(runtime.SessionId) ? runtime.LocalId : runtime.SessionId;
        ActiveSessionTitle = runtime.Title;
        ApplyRuntimeStatus(runtime);
        Composer.ReplaceModels(runtime.Session is { } session ? session.Models : [], runtime);
        // 控件的选区在 ItemsSource Reset 的那一拍被清掉，同一拍再推值会被吞掉（实测切工作区后
        // VM 已是目标模型、ComboBox 仍 index=-1）；排到布局之后清空再落位一次才被接受。
        Composer.ScheduleReplayModelSelection(runtime);
        ProjectCommands(runtime.Commands);
        SyncSessionAgent(runtime);
        AtBottom = runtime.AtBottom;
        RefreshSessionTabs();
        RefreshTrajectory();
        UpdateReplayBanner();
        // 编排状态归工作区：切工作区时胶囊 / 面板按目标工作区的快照重投影。
        NotifyOrchestratorPanel();
    }

    /// <summary>
    /// 建该工作区的运行时（终端 PTY / worker 池 / workflow / 宿主工具桥 / MCP / 记忆与变更台账）。
    /// 只有真的起 agent、开终端、打开 TODO 页或发服务请求时才走到这里；空工作区切过去只换视图与布局（§九 X1）。
    /// </summary>
    private WorkspaceRuntime BuildRuntime(WorkspaceState state)
    {
        var clock = Stopwatch.StartNew();
        // 运行时归工作区：闭包必须捕获这份状态，后台工作区的服务不能读「当前」工作区的会话。
        var runtime = _runtimeFactory.Create(new WorkspaceRuntimeOptions
        {
            Cwd = state.Cwd,
            WorkspaceId = state.WorkspaceId,
            Session = () => state.ActiveSession?.Session,
            Post = Post,
            Log = AddLog,
            McpServersForRole = role => BuildSessionMcpServers(state, role),
            AskUser = (args, ct) => AskUserFromMcpAsync(state, args, ct),
            AppSnapshot = () => BuildAppSnapshot(state),
            // 快照读 / Keep / Undo 都落在这份状态自己的台账上，后台工作区动不到当前工作区的改动。
            ChangeSnapshot = args => ChangeSnapshotFromMcpAsync(state, args),
            ExportSession = (caller, workerId, cwd, includeThoughts, ct) =>
                ExportSessionFromMcpAsync(state, caller, workerId, cwd, includeThoughts, ct),
            ExecutablePath = Program.AgentPath ?? (Program.UseMockAgent ? Program.ResolveMockAgent() : null),
            // worker 与 primary 会话同一条 leader 通道（对齐 ChatACP）：mock agent 不接，
            // 因为 leader 背后是真 grok；--no-leader / --leader-pipe / --leader-socket 一起生效。
            LeaderEnabled = !Program.UseMockAgent && Program.UseLeader,
            LeaderPipe = Program.LeaderPipe,
            LeaderSocket = Program.LeaderSocket,
            MaxWorkers = _agentsConfig.GetInt("workers", "maxWorkers") ?? 0,
            WorkersEnabled = _agentsConfig.GetBool("workers", "enabled") ?? true,
            AllowWorkerSpawn = _agentsConfig.GetBool("workers", "allowWorkerSpawn") ?? false,
            InjectMcpToWorkers = _agentsConfig.GetString("workers", "injectMcpToWorkers") ?? "readonly",
            InjectMcpToPrimary = _agentsConfig.GetBool("workers", "injectMcpToPrimary") ?? true,
            PrimaryCreateLock = PrimaryCreateLock,
            Terminals = AgentTerminals,
            State = state,
            TerminalSnapshotEnabled = TerminalSnapshotEnabled,
            TerminalHistoryEnabled = ShellIntegrationEnabled,
            ShellIntegration = ShellIntegrationEnabled,
            // 宿主 MCP 的目录 / 检索命中路径也进 Quick Open。
            PathSeen = path => QuickOpenService.Touch(state.Cwd, path),
            // A3：MCP 工具面经组合根的工厂构造。
            SurfaceFactory = (options, log) => _mcpSurfaces.Create(options, log),
            // dsh-cua HTTP 中转按需启动：AcpHost 走管道实时取当前工作区的配置快照。
            CuaConfig = () => ResolveCuaRelayConfig(state.Cwd),
            // F5：CLI 的 goto / click 投到 UI 线程；headless 桌面可用，不抢焦点。
            GoTo = (kind, id) => Post(() =>
            {
                if (kind is "file") CliOpenFile(id);
                else CliActivateSession(id);
            }),
            // F5：file / terminal 命令族。同样封送到 UI 线程，headless 下不抢焦点。
            FileOpen = path => Post(() => CliOpenFile(path)),
            FileDiff = (path, staged) => _ui.InvokeAsync(() => CliShowDiff(path, staged)),
            OpenChanged = () => _ui.InvokeAsync(CliOpenChanged),
            TerminalList = () => _ui.InvokeAsync(CliTerminalList),
            TerminalSplit = id => Post(() => CliSplitTerminal(id)),
            TerminalSend = (id, text) => _ui.InvokeAsync(() => CliSendTerminal(id, text)),
            // tui-idle：桥线程按 100 ms 轮询，这里只读运行态与最近输出时刻。
            TerminalIdle = id => _ui.InvokeAsync(() => CliTerminalIdleState(id)),
            // TODO 自动驾驶：调度器需要的会话 / 忙闲 / git 端口都由窗口侧实现。
            TodoHost = () => CreateTodoHost(state),
        });
        state.Runtime = runtime;
        // F8：MCP 工具面的审计结果汇入检查器的「MCP 审计」通道（展示层，落盘由 McpAuditLog 负责）。
        runtime.Surface.AuditRecorded += entry =>
        {
            if (ReferenceEquals(state, _state)) Post(() => Inspector.NoteAudit(entry));
        };
        // 源代码管理页同时列出 Git 表达不了的台账条目（工作区外 / 非 Git 工作区）。
        state.SourceControl.AttachChanges(runtime.Changes);
        StartTrace.Mark($"vm.runtime.built {clock.Elapsed.TotalMilliseconds:0.0}");
        // 改动台账的集合从占位空表换成运行时那份；不通知的话右栏会一直显示空列表。
        if (ReferenceEquals(state, _state))
        {
            OnPropertyChanged(nameof(Changes));
            OnPropertyChanged(nameof(HasChanges));
        }
        if (StartTrace.Enabled && Environment.GetEnvironmentVariable("COAX_LAZY_TRACE") is { Length: > 0 })
        {
            var frames = Environment.StackTrace.Split('\n')
                .Where(line => line.Contains("Coax.Desktop", StringComparison.Ordinal))
                .Take(8).Select(line => line.Trim());
            StartTrace.Mark("vm.runtime.built.stack " + string.Join(" <- ", frames));
        }

        // E3：保留改动要写决策记忆，ChangeTracker 与 MCP 的 host_context 共用同一份 MemoryStore。
        runtime.Changes.Resolved += (_, note) => Post(() => AddLog(note, "churn"));
        // 界面刷新只对该工作区是当前视图时执行：后台工作区的变化由切回去时的镜像补上。
        runtime.Workers.Changed += _ =>
        {
            if (ReferenceEquals(state, _state)) Post(RefreshWorkers);
        };
        // worker 通道：报文进 Inspector，状态变化轻量刷新通道行（AppendInsEvent 里做时间线）。
        // 只收当前工作区的 worker：后台工作区的通道行不在列表里，攒报文只会占内存。
        runtime.Workers.Wire += (id, direction, raw) =>
        {
            if (ReferenceEquals(state, _state)) OnWire(InspectorViewModel.WorkerPrefix + id, direction, raw);
        };
        runtime.Workers.Changed += _ =>
        {
        if (ReferenceEquals(state, _state)) Post(Inspector.RefreshChannelsLight);
        };
        runtime.Workers.Completed += notice =>
        {
            if (ReferenceEquals(state, _state)) Post(() => OnWorkerCompleted(notice));
        };
        runtime.Workflows.Changed += () =>
        {
            if (ReferenceEquals(state, _state)) Post(RefreshWorkflows);
        };

        // 空工作区阶段跳过 worker / workflow 预热（那时还没有运行时）；建好后补一次列表。
        if (state.DeferredStartupDone && ReferenceEquals(state, _state))
        {
            Post(() =>
            {
                RefreshWorkers();
                RefreshWorkflows();
            });
        }
        return runtime;
    }

    /// <summary>
    /// 复核回路（§4.2-2）：送审 → reviewer 出 JSON 裁决 → FAIL 把意见文件注回主会话再进入下一轮。
    /// 送审需要 worker 池，所以按需建（空工作区连页头按钮都不放行）。
    /// 目标工厂在点击时被调用一次：之后的捕获与返工都绑定那个会话。
    /// </summary>
    private ReviewLoopService CreateReviewLoop(WorkspaceState workspace)
    {
        // 回路归创建它的工作区（编排 FAIL 可能来自后台工作区）：worker 池、cwd、目标工厂
        // 与状态投影都必须取这份 state 自己的运行时，不能读「当前」工作区。
        var workers = (workspace.Runtime ?? BuildRuntime(workspace)).Workers;
        // worker 池收成数据接缝：服务只依赖 List / Create / Send / Remove，服务级测试用脚本化替身。
        var ops = workers.ToReviewOps();
        var loop = new ReviewLoopService(
            ops,
            action => Post(action),
            (message, channel) => Post(() => AddLog(message, channel)),
            workspace.Cwd,
            SharedConfig.Home,
            () => workspace.ActiveSession is { } runtime ? CreateReviewTarget(runtime) : null);
        loop.Changed += state =>
        {
            // 目标四态与宿主快照同一帧更新：后台工作区写它自己的 SnapshotCache，不能统一写 _state。
            void Apply()
            {
                ProjectReviewGoal(workspace, state);
                UpdateReviewLoopSnapshot(workspace, state);
            }
            if (_ui.CheckAccess()) Apply();
            else Post(Apply);
        };
        return loop;
    }

    /// <summary>把会话固定成复核目标：快照在会话自己的 UI 线程生成，返工显式投递给它。</summary>
    private ReviewTarget CreateReviewTarget(SessionRuntime runtime) => new(
        runtime.SessionKey,
        runtime.TurnSeq,
        () => new ReviewSnapshot(BuildTranscriptMarkdown(runtime), LastUserText(runtime)),
        () => LastUserText(runtime),
        // 复核返工是宿主回合（ChatACP PromptKind=review_loop）：可见消息，不占用户回合号、
        // 不被编排细调采纳，但它必须驱动下一次捕获（FAIL → 返工 → 再送审）。
        text => SendTextAsync(text, target: runtime, revisionEligible: false, reviewChain: true),
        // C-25 过渡期双匹配：已武装目标同时登记工作区局部键，避免切换期间归属悬空。
        LegacyKey: runtime.LocalId);

    /// <summary>最后一条真实用户原话；宿主注入 / 复核返工 / 恢复通知不算（对齐 hostPromptLedger）。</summary>
    private static string? LastUserText(SessionRuntime runtime) =>
        runtime.Rows.OfType<UserRow>().LastOrDefault(r => r.Source == UserRowSource.User && r.HasText)?.Text;

    /// <summary>
    /// 会话回合结束：真实用户回合与复核回路自己注入的返工回合才让回路捕获；
    /// 普通宿主注入与 auto-continue 都不触发（规格 §3.4）。
    /// 后台工作区 / 后台会话完成后照样触发，不依赖当前视图选中了谁。
    /// 每次结束推进会话自己的回合序号，复核回路按「武装时序号之后的那一回合」判定归属。
    /// </summary>
    private void OnSessionTurnEnd(SessionRuntime runtime)
    {
        var turn = ++runtime.TurnSeq;
        if (!runtime.LastTurnReview) return;
        var owner = _host?.Residents.Values.FirstOrDefault(s => s.Sessions.Contains(runtime)) ?? _state;
        if (owner.ReviewLoop is not { } loop || !loop.WantsTurnEnd(runtime.SessionKey, turn)) return;
        var snapshot = new ReviewSnapshot(BuildTranscriptMarkdown(runtime), LastUserText(runtime));
        loop.OnTurnEnd(runtime.SessionKey, turn, snapshot);
    }

    /// <summary>
    /// 首帧之后的启动预热：cron 调度、worker / workflow 列表、文件树根、自动续跑状态。
    /// 这些都不参与首帧布局，放到 Background 优先级可把窗口出现时间提前。
    /// </summary>
    public void StartDeferredStartup()
    {
        if (_deferredStartupDone) return;
        _deferredStartupDone = true;
        StartTrace.Mark("startup.deferred.begin");
        try
        {
            // loopback 服务（宿主工具桥 + MCP）只在真正起 agent 时才绑端口（EnsureServicesStarted）：
            // 空工作区只需要界面，切过去不该顺手起两个监听。运行时也是按需建的，没建就跳过列表预热。
            _automation.StartScheduler();
            if (_state.Runtime is not null)
            {
                RefreshWorkers();
                RefreshWorkflows();
            }
            // 文件树 / 自动化面板按首次可见构造：启动时面板本来就可见才铺根目录，
            // 否则等用户第一次打开（ShowFilesPane → EnsureFileTreeLoaded）。
            if (ShowFilesPanel) EnsureFileTreeLoaded();
        }
        catch (Exception ex)
        {
            AddLog("启动预热失败：" + ex.Message, "startup");
        }
        StartTrace.Mark("startup.deferred.end");
    }

    /// <summary>
    /// 启动指定工作区的 loopback 服务（宿主工具桥 / MCP / VPN 调度）。幂等。
    /// 由首个 agent 或 workflow / worker 调用触发；没有 agent 的工作区一直不启动。
    /// </summary>
    private void EnsureServicesStarted(WorkspaceState workspace)
    {
        // C-21：状态机单飞（0→1）；失败复位到 0 并记录错误，后续调用可重试。
        if (!workspace.TryBeginServicesStart()) return;
        StartTrace.Mark("services.start.begin");
        try
        {
            (workspace.Runtime ??= BuildRuntime(workspace)).StartDeferredServices();
            // VPN 客户端挂在 VM 上（不随运行时建），自动连接同样等首个 agent。
            workspace.Vpn.StartDeferred();
            workspace.CompleteServicesStart();
        }
        catch (Exception ex)
        {
            workspace.FailServicesStart(ex);
            AddLog("服务启动失败：" + ex.Message, "startup");
        }
        StartTrace.Mark("services.start.end");
    }

    private void EnsureServicesStarted() => EnsureServicesStarted(_state);

    /// <summary>
    /// 该工作区最后一个 agent 关闭后停掉两个 loopback 监听（端口 + 清单一起释放）。
    /// 再起 agent 时 <see cref="EnsureServicesStarted(WorkspaceState)"/> 会重新绑端口。
    /// </summary>
    private async Task StopServicesIfIdleAsync(WorkspaceState workspace)
    {
        if (!workspace.ServicesStarted || workspace.Sessions.Count > 0) return;
        workspace.ResetServicesStart();
        StartTrace.Mark("services.stop.begin");
        try
        {
            if (workspace.Runtime is { } runtime) await runtime.StopLoopbackServicesAsync().ConfigureAwait(true);
        }
        catch (Exception ex) { AddLog("服务停止失败：" + ex.Message, "startup"); }
        StartTrace.Mark("services.stop.end");
    }

    /// <summary>首帧后的服务就绪门槛：会话创建要等 MCP 端口分配完成才能构造 mcpServers。</summary>
    private bool _deferredStartupDone
    {
        get => _state.DeferredStartupDone;
        set => _state.DeferredStartupDone = value;
    }

}
