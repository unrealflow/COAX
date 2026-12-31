using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Todo;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 工作区 TODO 自动驾驶的窗口侧接线：宿主机（建会话 / 发宿主回合 / 忙闲闸门 / git / 通知）
/// 与顶层 TODO 页的开关。调度器在后台线程，所有会话操作经 <c>IUiDispatcher</c> 封送到界面线程。
/// </summary>
public sealed class TodoWorkspaceHost : ITodoAutopilotHost
{
    private readonly MainWindowViewModel _owner;
    private readonly WorkspaceState _state;

    internal TodoWorkspaceHost(MainWindowViewModel owner, WorkspaceState state)
    {
        _owner = owner;
        _state = state;
    }

    public string WorkspaceLabel => WorkspaceRuntime.WorkspaceLabel(_state.Cwd);

    public string WorkspaceId => _state.WorkspaceId;

    public Task<(bool Busy, string Reason)> WorkspaceBusy(string? exceptLocalSessionId) =>
        _owner.OwnerWorkspaceBusy(_state, exceptLocalSessionId);

    public Task<bool> IsSessionBusy(string localSessionId) => _owner.OwnerSessionBusy(_state, localSessionId);

    public Task<TodoCreatedSession?> CreateSessionAsync(TodoSessionRequest request, CancellationToken ct) =>
        _owner.OwnerCreateTodoSessionAsync(_state, request, ct);

    public Task<TodoTurnOutcome> SendTurnAsync(string localSessionId, string label, string prompt,
        CancellationToken ct) => _owner.OwnerSendTodoTurnAsync(_state, localSessionId, label, prompt, ct);

    public Task CancelTurnAsync(string localSessionId) =>
        _owner.OwnerCancelTodoTurnAsync(_state, localSessionId);

    public Task SetSessionModelAsync(string localSessionId, string model, CancellationToken ct) =>
        _owner.OwnerSetTodoModelAsync(_state, localSessionId, model, ct);

    public Task<TodoGitState> CaptureGitAsync(CancellationToken ct) =>
        _owner.OwnerCaptureGitAsync(_state, ct);

    /// <summary>TODO 专用宿主桥凭据（B1-3 / S-09）：只从已启动的宿主桥读取，不在此处启动服务。</summary>
    public TodoBridgeCredential? BridgeCredential()
    {
        var bridge = _state.Runtime?.Bridge;
        if (bridge is not { Running: true } || string.IsNullOrEmpty(bridge.Url) || bridge.TodoToken.Length == 0)
            return null;
        // SSH 模式：远端会话访问不到本机 127.0.0.1，改用 ssh -R 反向转发后的远端可达地址。
        var url = Coax.Acp.Remote.SshRemote.IsActive
            ? _state.Runtime?.EnsureRemoteBridgeUrl()
            : bridge.Url;
        if (string.IsNullOrEmpty(url)) return null;
        return new TodoBridgeCredential(url!, bridge.TodoToken);
    }

    public Task<CoaxCommandResult> ApproveExecutionAsync(string action, string description, string argsSummary,
        CancellationToken ct) => _owner.OwnerApproveTodoExecutionAsync(action, description, argsSummary, ct);

    public void Notify(TodoNotification notification) => _owner.OwnerNotifyTodo(_state, notification);

    public void Log(string message, string category) => _owner.OwnerLog(message, category);
}

public sealed partial class MainWindowViewModel
{
    // ── TODO 页（工作区级顶层页） ──

    /// <summary>TODO 页的视图模型：按工作区懒建，切工作区按目标工作区重建投影。</summary>
    public TodoPageViewModel? TodoPage => _state.TodoPage;

    /// <summary>TODO 页是否占据主区：派生自主面板（窗口级，不再按工作区写盘）。</summary>
    public bool TodoPageOpen => CurrentMainPanel == MainPanel.Todo;

    /// <summary>聚合视图的队列缓存：已驻留工作区复用它的 <c>state.TodoStore</c>，其余按需建一份。</summary>
    private readonly Dictionary<string, TodoStore> _todoStores = new(StringComparer.OrdinalIgnoreCase);

    private TodoStore TodoStoreForWorkspace(string path)
    {
        if (string.Equals(path, _state.Cwd, StringComparison.OrdinalIgnoreCase)) return _state.TodoStore;
        if (Host is { } host && host.Residents.TryGetValue(path, out var resident)) return resident.TodoStore;
        if (_todoStores.TryGetValue(path, out var cached)) return cached;
        var store = new TodoStore(path, log: message => AddLog(message, "todo"));
        _todoStores[path] = store;
        return store;
    }

    /// <summary>
    /// TODO 面板的全系统工作区来源。行集与 <c>list_workspaces</c> 相同（工作区清单 + 驻留 + 当前），
    /// label 同源 <c>WorkspaceLauncher.DisplayName</c>，每次刷新重读，改名即时生效。
    /// </summary>
    internal IReadOnlyList<TodoWorkspaceSource> TodoWorkspaceSources()
    {
        var rows = Workspaces;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<TodoWorkspaceSource>(rows.Count + 1);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Path) || !seen.Add(row.Path)) continue;
            list.Add(new TodoWorkspaceSource(row.Path, WorkspaceLauncher.DisplayName(row.Path),
                TodoStoreForWorkspace(row.Path)));
        }
        var current = _state.Cwd;
        if (current.Length > 0 && seen.Add(current))
            list.Add(new TodoWorkspaceSource(current, WorkspaceLauncher.DisplayName(current), _state.TodoStore));
        return list;
    }

    /// <summary>
    /// 按工作区取承载 TODO 调度器的运行时。未驻留的工作区在这里按需建状态与后台运行时，
    /// 因此 Start 不要求先切到该工作区；建不起来时返回 null（页面提示运行时不可用）。
    /// </summary>
    internal TodoAutopilot? TodoAutopilotForWorkspace(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return EnsureWorkspaceRuntime(path)?.Autopilot;
    }

    /// <summary>按需建当前工作区的 TODO 页视图模型；首次打开页面才有实例。</summary>
    private void EnsureTodoPage()
    {
        // 打开页面就要有调度器：空工作区在首个 agent / 终端之前没有运行时，这里按需建一份（§22.9）。
        if (_state.Runtime is null)
        {
            try { _state.Runtime = BuildRuntime(_state); }
            catch (Exception ex) { AddLog("TODO 页启动工作区运行时失败：" + ex.Message, "todo"); }
        }
        if (_state.TodoPage is null)
        {
            _state.TodoPage = new TodoPageViewModel(_state.TodoStore,
                () => _state.Runtime?.Autopilot,
                id => Post(() => CliActivateSession(id)),
                CloseTodoPage, _ui, _scheduler,
                TodoWorkspaceSources, () => _state.Cwd, TodoAutopilotForWorkspace);
        }
        OnPropertyChanged(nameof(TodoPage));
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void OpenTodoPage() => ShowMainPanel(MainPanel.Todo);

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CloseTodoPage()
    {
        // 页面自己的关闭回调：当前主面板是 TODO 就回 Conversation，否则只停它的刷新计时器。
        if (CurrentMainPanel == MainPanel.Todo) ShowMainPanel(MainPanel.Conversation);
        else _state.TodoPage?.ClosePage();
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ToggleTodoPage() =>
        ShowMainPanel(CurrentMainPanel == MainPanel.Todo ? MainPanel.Conversation : MainPanel.Todo);

    /// <summary>建该工作区的 TODO 宿主机（运行时构造时取一次）。</summary>
    internal ITodoAutopilotHost? CreateTodoHost(WorkspaceState state) => new TodoWorkspaceHost(this, state);

    // ── 宿主端口实现 ──

    /// <summary>六个忙口径（§6.1）：会话 / worker / 细调等待 / workflow / 编排 / 复核。</summary>
    internal Task<(bool Busy, string Reason)> OwnerWorkspaceBusy(WorkspaceState state, string? exceptLocalSessionId) =>
        _ui.InvokeAsync(() =>
        {
            if (state.Sessions.Any(s => s.Busy && !string.Equals(s.LocalId, exceptLocalSessionId,
                    StringComparison.Ordinal)))
                return (true, "Session turn in progress");
            var runtime = state.Runtime;
            if (runtime is not null)
            {
                if (runtime.Workers.List().Any(w => w.Busy)) return (true, "Worker turn in progress");
                if (runtime.Workers.AnyWorkflowWait()) return (true, "Worker waiting on a follow-up");
                if (runtime.Workflows.AnyRunning()) return (true, "Workflow running");
            }
            if (state.Orchestrator?.Active == true || state.OrchestratorPlanning is not null)
                return (true, "Orchestration in progress");
            if (state.ReviewLoop is { Active: true } loop
                && loop.Snapshot().Phase is ReviewLoopPhase.Capturing or ReviewLoopPhase.Waiting)
                return (true, "Review loop in progress");
            return (false, "");
        });

    internal Task<bool> OwnerSessionBusy(WorkspaceState state, string localSessionId) =>
        _ui.InvokeAsync(() => state.Sessions
            .FirstOrDefault(s => string.Equals(s.LocalId, localSessionId, StringComparison.Ordinal))?.Busy == true);

    internal void OwnerLog(string message, string category) => AddLog(message, category);

    /// <summary>
    /// TODO 验证命令的执行点授权：默认 autoApprove 直接放行；询问模式走与 Super 同一张审批卡
    /// （Super 运行时未起时没有审批面，返回 PERMISSION_REQUIRED，不静默执行）。
    /// </summary>
    internal Task<CoaxCommandResult> OwnerApproveTodoExecutionAsync(string action, string description,
        string argsSummary, CancellationToken ct)
    {
        if (AgentAutoApprove) return Task.FromResult(CoaxCommandResult.Success());
        if (_superRegistry is { } registry)
            return registry.RequestExecutionApprovalAsync(action, description, argsSummary, ct);
        return Task.FromResult(CoaxCommandResult.PermissionGate("PERMISSION_REQUIRED",
            "Deferred execution requires approval and no approval surface is available."));
    }

    internal async Task<TodoCreatedSession?> OwnerCreateTodoSessionAsync(WorkspaceState workspace,
        TodoSessionRequest request, CancellationToken ct)
    {
        return await _ui.InvokeAsync(async () =>
        {
            // §22.3：自动驾驶不替用户回收会话。额度满 / 内存预留不足直接让位，由调度器退避。
            if (LiveAgentCount() >= SessionCap) return null;
            if (!ProcessBudget.Shared.HasHeadroom(Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes))
                return null;
            AgentPreset? preset = null;
            if (!string.IsNullOrWhiteSpace(request.AgentPreset))
            {
                try
                {
                    preset = AgentCatalog.Load(out _).FirstOrDefault(p =>
                        string.Equals(p.Id, request.AgentPreset, StringComparison.OrdinalIgnoreCase));
                }
                catch (Exception) { /* 配置坏了：按默认预设起，不挡自动驾驶 */ }
            }
            // B1-3 / S-09：先启动宿主桥，把 TODO 专用 URL / token 经会话环境变量注入（不落盘、不入提示词）。
            EnsureServicesStarted(workspace);
            Dictionary<string, string>? extraEnv = null;
            if (workspace.Runtime?.Bridge is { Running: true } bridge &&
                !string.IsNullOrEmpty(bridge.Url) && bridge.TodoToken.Length > 0)
            {
                var bridgeUrl = Coax.Acp.Remote.SshRemote.IsActive
                    ? workspace.Runtime!.EnsureRemoteBridgeUrl()
                    : bridge.Url;
                if (!string.IsNullOrEmpty(bridgeUrl))
                {
                    extraEnv = new Dictionary<string, string>
                    {
                        ["COAX_TODO_BRIDGE_URL"] = bridgeUrl!,
                        ["COAX_TODO_BRIDGE_TOKEN"] = bridge.TodoToken,
                    };
                }
            }
            var runtime = await SessionController.CreateAsync(SessionHost, workspace, request.LoadSessionId,
                request.Title, null, null, preset, extraEnv, _sessionControllers);
            if (runtime is null) return null;
            if (!string.IsNullOrWhiteSpace(request.Model) && !ct.IsCancellationRequested)
            {
                try { await runtime.Session!.SetModelAsync(request.Model!, ct); }
                catch (Exception ex) { AddLog($"TODO 会话设置模型失败：{ex.Message}", "todo"); }
            }
            return new TodoCreatedSession(runtime.LocalId,
                runtime.Session!.SessionId is { Length: > 0 } id ? id : null);
        });
    }

    internal Task<TodoTurnOutcome> OwnerSendTodoTurnAsync(WorkspaceState workspace, string localSessionId,
        string label, string prompt, CancellationToken ct) => _ui.InvokeAsync(async () =>
    {
        // 会话集合必须取发起方工作区：后台工作区的调度器不能查「当前」工作区的会话表。
        var runtime = workspace.Sessions.FirstOrDefault(s =>
            string.Equals(s.LocalId, localSessionId, StringComparison.Ordinal));
        if (runtime is null) return TodoTurnOutcome.Fail("Session closed");
        // 提示词要像手动发送一样出现在会话流：promptVisible 让宿主回合复用 OnSendBegin 落用户行。
        var result = await runtime.Controller!.SendHostAsync(label, prompt, hideOutput: false, ct,
            promptVisible: true);
        if (result.Ok) return new TodoTurnOutcome(true, false, null, result.Text);
        if (string.Equals(result.Error, "PRIMARY_BUSY", StringComparison.Ordinal))
            return new TodoTurnOutcome(false, false, result.Error, null) { Busy = true };
        return new TodoTurnOutcome(false, result.Cancelled, result.Error, result.Text);
    });

    internal Task OwnerCancelTodoTurnAsync(WorkspaceState workspace, string localSessionId) => _ui.InvokeAsync(async () =>
    {
        var runtime = workspace.Sessions.FirstOrDefault(s =>
            string.Equals(s.LocalId, localSessionId, StringComparison.Ordinal));
        if (runtime is not null) await runtime.Session!.CancelAsync();
    });

    internal Task OwnerSetTodoModelAsync(WorkspaceState workspace, string localSessionId, string model,
        CancellationToken ct) =>
        _ui.InvokeAsync(async () =>
        {
            var runtime = workspace.Sessions.FirstOrDefault(s =>
                string.Equals(s.LocalId, localSessionId, StringComparison.Ordinal));
            if (runtime is not null) await runtime.Session!.SetModelAsync(model, ct);
        });

    internal async Task<TodoGitState> OwnerCaptureGitAsync(WorkspaceState state, CancellationToken ct)
    {
        var snapshot = await state.Automation.CaptureGitSnapshotAsync(ct);
        return new TodoGitState(snapshot.Available, snapshot.Head ?? "", snapshot.Branch ?? "",
            snapshot.ChangedFiles, snapshot.Porcelain ?? "");
    }

    internal void OwnerNotifyTodo(WorkspaceState state, TodoNotification notification)
    {
        var source = "todo:" + (notification.TodoId ?? "autopilot");
        _attention.Raise(new AttentionEntry(state.Cwd, source,
            notification.Attention ? AttentionKind.Error : AttentionKind.Done,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (!notification.Attention) return;
        var title = notification.Title;
        var detail = notification.Detail;
        Post(() =>
        {
            ShowToast(title);
            AddLog($"{title}：{detail}", "todo");
        });
    }

    private int SessionCap => Math.Max(1, _agentsConfig.GetInt("sessions", "maxSessions")
        ?? _agentsConfig.GetInt("workers", "maxAgentProcesses") ?? 6);
}
