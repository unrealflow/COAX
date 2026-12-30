using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Messages;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ───────────────────────────── 覆盖层与快捷键 ─────────────────────────────

    [RelayCommand]
    private void OpenPalette()
    {
        PaletteQuery = "";
        RefreshPaletteHits();
        PaletteOpen = true;
    }

    [RelayCommand]
    private void TogglePalette()
    {
        if (PaletteOpen) PaletteOpen = false;
        else OpenPalette();
    }

    [RelayCommand(CanExecute = nameof(CanOpenHistory))]
    private void ToggleHistory()
    {
        // Super 表面：Session history 只对应 Super 自己的归档对话，不打开 ~/.grok/sessions 的工作区历史。
        if (SuperSurfaceRouting.RoutesHistoryToSuper(_superSurfaceActive))
        {
            if (HistoryOpen) HistoryOpen = false;
            ToggleSuperHistory();
            return;
        }
        // 没有在跑的 agent 时，历史条目一个也载入不了：入口直接不可用，
        // 不让面板打开成「里面全是灰的」。
        SuperHistoryOpen = false;
        if (!HistoryOpen && HistoryWorkerId is null && !HasLiveAgent)
        {
            ShowToast("Start the agent before opening session history");
            return;
        }
        HistoryOpen = !HistoryOpen;
        if (HistoryOpen)
        {
            HistoryWorkerId = null;
            _ = RefreshSessionsAsync();
        }
    }

    /// <summary>
    /// 会话历史入口能否点：关着的时候要求本工作区有活的 agent（或正在看某个 worker 的历史 /
    /// 正停在 Super 表面——Super 的历史来自自己的归档，不依赖工作区 agent）；
    /// 已经打开时始终允许，保证还能把它关掉。
    /// </summary>
    private bool CanOpenHistory() =>
        HistoryOpen || SuperHistoryOpen || HistoryWorkerId is not null || HasLiveAgent || _superSurfaceActive;

    /// <summary>C4：打开选中 worker 的磁盘会话历史（只列该 worker 的 sessionId）。</summary>
    [RelayCommand]
    private void OpenWorkerHistory()
    {
        if (SelectedWorker is null) return;
        HistoryWorkerId = SelectedWorker.Id;
        HistoryOpen = true;
        _ = RefreshSessionsAsync();
    }

    [RelayCommand]
    private void ToggleInspector()
    {
        if (DetailsOpen && DetailsTab == 3 && InspectorTabOpen)
        {
            DetailsOpen = false;
            return;
        }
        ShowPaneTab(3);
        InspectorOpen = true;
    }

    /// <summary>只关检查器页签；右栏与其它页签保持不动（VS Code 的页签关闭语义）。</summary>
    [RelayCommand]
    private void CloseInspector()
    {
        ClosePaneTabAt(3);
        InspectorOpen = false;
    }

    /// <summary>showLog 对位：打开检查器并切到应用日志通道。</summary>
    private void ShowLog()
    {
        if (!(DetailsOpen && DetailsTab == 3)) ShowPaneTab(3);
        InspectorOpen = true;
        RefreshInspectorCommand.Execute(null);
        SelectInsChannelCommand.Execute(InsChannels.FirstOrDefault(row => row.Id == InspectorViewModel.AppChannelId));
    }

    /// <summary>命令面板的「日志级别」：按 error→warn→info→debug→trace 循环，写回 agents.json。</summary>
    private void CycleLogLevel()
    {
        var index = Array.IndexOf(LogLevelOrder, _logLevel);
        var next = LogLevelOrder[(index + 1 + LogLevelOrder.Length) % LogLevelOrder.Length];
        LogLevel = next;
        ShowToast("Log level: " + next);
        if (SettingsOpen && DiagnosticsExpanded) RefreshSettingsFacts();
    }

    /// <summary>显示 / 隐藏思考块（Grok 的 show_thinking_blocks）；隐藏只重建渲染窗口，数据仍保留。</summary>
    [RelayCommand]
    private void ToggleThinkingVisibility()
    {
        ShowThinking = !ShowThinking;
        _agentsConfig.Set(JsonValue.Create(ShowThinking), "ui", "showThinking");
        if (!_agentsConfig.Save())
            AddLog($"Thinking visibility setting not saved: {_agentsConfig.SaveFailureText}", "setting");
        foreach (var runtime in _sessionRuntimes.ToList())
        {
            if (runtime.Replaying) continue;
            Stream.RebuildDisplay(runtime);
        }
        ShowToast(ShowThinking ? "Thinking shown" : "Thinking hidden");
    }

    /// <summary>X-06：Esc 先取消三页里待确认的删除（返回是否取消了任一条）。</summary>
    internal static bool CancelPendingPageDeletes(
        TodoPageViewModel? todo, AutomationPageViewModel? automation, NotificationChannelsPageViewModel? channels)
    {
        if (todo is { HasPendingDeleteTodo: true })
        {
            todo.CancelDeleteTodoCommand.Execute(null);
            return true;
        }
        if (automation is { HasPendingDeleteTask: true })
        {
            automation.CancelDeleteCommand.Execute(null);
            return true;
        }
        if (channels is { HasPendingDeleteChannel: true })
        {
            channels.CancelDeleteCommand.Execute(null);
            return true;
        }
        return false;
    }

    [RelayCommand]
    private void ToggleSettings() => SettingsOpen = !SettingsOpen;

    [RelayCommand]
    private void CloseOverlays()
    {
        PaletteOpen = false;
        HistoryOpen = false;
        SuperHistoryOpen = false;
        HistoryWorkerId = null;
        ShortcutsOpen = false;
        InspectorOpen = false;
        SettingsOpen = false;
        DiffOpen = false;
        AgentConfigOpen = false;
        ThemeMenuOpen = false;
        IsCreateWorkerOpen = false;
        IsWorkerMenuOpen = false;
        _leaderSessions?.ClosePanel();
        ToolOutputOpen = false;
        TurnHistoryOpen = false;
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        var surface = ChatSurface;
        if (surface is null) return;
        if (SuperSurfaceRouting.RoutesStopToSuper(surface))
        {
            // Super 的回合取消源由 SuperagentSession 持有；取消后它自己落一条系统提示并收尾。
            _superSession?.Cancel();
            return;
        }
        if (surface.Session is not { } session) return;
        await session.CancelAsync().ConfigureAwait(false);
        Post(() =>
        {
            StatusPill = "Ready";
            StatusText = "Current turn cancelled";
            StatusState = "ready";
        });
    }

    private void RefreshPaletteHits()
    {
        var query = (PaletteQuery ?? "").Trim().TrimStart('/');
        // 查询在每次按键上变：整表一次 Reset，逐项 Clear/Add 会让列表为每一行走一遍容器生命周期。
        // 模糊匹配（dsh 0.2.3-alpha.1「输入 cpt 可找到 /compact」）：名字按权重排序，说明命中折价排在后面。
        // 查询为空时保持注册顺序；同分时 LINQ 的稳定排序让注册顺序不被扰动。
        var scored = new List<(CommandItem Item, int Score)>();
        foreach (var item in AllCommands())
        {
            var score = query.Length == 0 ? 1 : FuzzyMatcher.Score(item.Name, query);
            if (query.Length > 0)
            {
                var described = FuzzyMatcher.Score(item.Description, query);
                if (described > 0) score = Math.Max(score, Math.Max(1, described - 150));
            }
            if (score > 0) scored.Add((item, score));
        }
        PaletteHits.ReplaceAll(scored.OrderByDescending(row => row.Score).Select(row => row.Item).ToList());
        // 面板打开 / 查询变化后默认选中第一条：ChatACP 的 palette 让 Enter 直接执行高亮项。
        SelectPaletteRow(PaletteHits.Count > 0 ? 0 : -1);
    }

    /// <summary>
    /// 命令面板 ↑/↓（ChatACP Composer.tsx:236-250）：在命中项之间循环移动高亮。
    /// 由窗口的键处理器调用，命中为空时不动。
    /// </summary>
    public void MovePaletteSelection(int delta)
    {
        if (PaletteHits.Count == 0) return;
        var next = PaletteIndex < 0 ? 0 : PaletteIndex + delta;
        next %= PaletteHits.Count;
        if (next < 0) next += PaletteHits.Count;
        SelectPaletteRow(next);
    }

    /// <summary>Enter / Tab 执行当前高亮项；没有高亮项时返回 false，让按键继续走「发送」。</summary>
    public bool CommitPaletteSelection()
    {
        if (PaletteIndex < 0 || PaletteIndex >= PaletteHits.Count) return false;
        UseCommand(PaletteHits[PaletteIndex]);
        return true;
    }

    /// <summary>Esc / 点遮罩收起命令面板，并清掉高亮态。</summary>
    public void ClosePalette()
    {
        PaletteOpen = false;
        SelectPaletteRow(-1);
    }

    private void SelectPaletteRow(int index)
    {
        PaletteIndex = index;
        for (var i = 0; i < PaletteHits.Count; i++) PaletteHits[i].IsSelected = i == index;
    }

    private IEnumerable<CommandItem> AllCommands()
    {
        yield return new CommandItem("New session", "Clears the transcript and starts this session over", "app",
            ShortcutTable.KeysFor(ShortcutCommand.NewSession));
        yield return new CommandItem("Restart agent", "Kills the agent process and performs a new handshake", "app",
            ShortcutTable.KeysFor(ShortcutCommand.RestartAgent));
        yield return new CommandItem("Session history", "Browse sessions from ~/.grok/sessions", "app",
            ShortcutTable.KeysFor(ShortcutCommand.SessionHistory));
        yield return new CommandItem("Copy session ID", "Copies the current ACP session id to the clipboard", "app");
        yield return new CommandItem("Archive all sessions", "Archives every loaded session in this workspace (hidden from history)", "app");
        yield return new CommandItem(ShowArchivedSessions ? "Hide archived sessions" : "Show archived sessions",
            "Whether the history list includes archived sessions", "app");
        // 工作区切换：按名称 / 路径模糊匹配（dsh 0.2.3-alpha.1「新建会话时可按名称或目录路径搜索工作区」）。
        foreach (var workspace in Workspaces)
        {
            yield return new CommandItem(
                "Switch to workspace: " + workspace.DisplayName,
                workspace.Path,
                "workspace");
        }
        yield return new CommandItem("Export Markdown", "Exports the current transcript as Markdown", "app");
        yield return new CommandItem("Message inspector", "Inspect JSON-RPC traffic in both directions", "app",
            ShortcutTable.KeysFor(ShortcutCommand.Inspector));
        yield return new CommandItem("Output log", "Inspector app channel: UI, MCP and bridge logs", "app");
        yield return new CommandItem("Log level", "Cycle the runtime log filter: error / warn / info / debug / trace", "app");
        yield return new CommandItem("Settings", "Approval mode / theme pack / write guard / auto-continue", "app",
            ShortcutTable.KeysFor(ShortcutCommand.Settings));
        yield return new CommandItem(ShowThinking ? "Hide thinking" : "Show thinking",
            "Shows or hides every thinking block in the transcript (Grok show_thinking_blocks)", "app",
            ShortcutTable.KeysFor(ShortcutCommand.ToggleThinking));
        yield return new CommandItem(
            ComputerUseEnabled ? "Disable computer use" : "Enable computer use",
            "Lets the agent control this desktop through the cua-mcp bundled with dsh desktop (reuses the installed stack)", "app");
        yield return new CommandItem("Re-detect computer use",
            ComputerUseDetail, "app");
        yield return new CommandItem("Cancel turn", "Sends session/cancel", "app");
        foreach (var c in Commands) yield return c;
    }

    private void RunAppCommand(string name)
    {
        switch (name)
        {
            case "New session":
                // Super 表面按当前上下文开 Super 对话；工作区表面保持原「重启当前会话」语义。
                if (_superSurfaceActive) _ = StartSuperagentConversationAsync();
                else _ = RestartAsync(null);
                break;
            case "Restart agent": _ = RestartAsync(null); break;
            case "Session history": ToggleHistory(); break;
            case "Copy session ID": CopySessionId(null); break;
            case "Archive all sessions": ArchiveAllSessions(); break;
            case "Show archived sessions": ShowArchivedSessions = true; break;
            case "Hide archived sessions": ShowArchivedSessions = false; break;
            case "Export Markdown": _ = ExportAsync(); break;
            case "Message inspector": ToggleInspector(); break;
            case "Output log": ShowLog(); break;
            case "Log level": CycleLogLevel(); break;
            case "Settings": ToggleSettings(); break;
            case "Show thinking":
            case "Hide thinking": ToggleThinkingVisibility(); break;
            case "Cancel turn": _ = CancelAsync(); break;
            case "Enable computer use":
            case "Disable computer use": ToggleComputerUse(); break;
            case "Re-detect computer use": RefreshComputerUse(); break;
            default:
                // 工作区切换项按前缀识别：候选由 <see cref="AllCommands"/> 按当前工作区列表生成，
                // 名称里的工作区显示名就是唯一键（同名工作区由路径尾段区分，见 WorkspaceRow）。
                if (name.StartsWith("Switch to workspace: ", StringComparison.Ordinal)
                    && Workspaces.FirstOrDefault(w => name == "Switch to workspace: " + w.DisplayName) is { } target)
                {
                    OpenWorkspaceCommand.Execute(target);
                }
                break;
        }
    }

    // ═══════════ 工作台：Workers / Workflow / Spectator（plan §4.6–§4.8、§4.15）═══════════

    public ObservableCollection<WorkerRow> Workers { get; } = [];

    public ObservableCollection<WorkflowRow> Workflows { get; } = [];

    public ObservableCollection<SpectatorRow> Spectators { get; } = [];

    /// <summary>工作台「旁观」选中项（条目 id：<c>spec_</c> + 子代理行 id）。</summary>
    [ObservableProperty]
    private string? _selectedSpectatorId;

    public SpectatorRow? SelectedSpectator => SelectedSpectatorId is { Length: > 0 } id
        ? Spectators.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal))
        : null;

    public bool SpectatorHeadVisible => SelectedSpectator is not null;

    public string SpectatorHeadLabel => SelectedSpectator?.Label ?? "";

    public string SpectatorHeadMeta => SelectedSpectator is { } spectator
        ? $"{spectator.StatusText} · {spectator.Messages.Count} messages · read-only"
        : "";

    public bool HasSpectators => Spectators.Count > 0;

    public string SpectatorSectionCount => Spectators.Count > 0 ? Spectators.Count.ToString() : "";

    public string SpectatorEmptyText => "No spectate sessions yet (they appear when the primary session dispatches a subagent)";

    /// <summary>已移除的旁观条目（工具行 id → 移除时的 revision；有新增内容会重新出现）。</summary>
    private readonly Dictionary<string, int> _dismissedSpectators = new(StringComparer.Ordinal);

    private bool _spectatorRefreshPending;
    private long _spectatorRefreshDueAt;

    partial void OnSelectedSpectatorIdChanged(string? value)
    {
        foreach (var row in Spectators)
        {
            row.IsSelected = value is { Length: > 0 } && string.Equals(row.Id, value, StringComparison.Ordinal);
        }
        OnPropertyChanged(nameof(SelectedSpectator));
        OnPropertyChanged(nameof(SpectatorHeadVisible));
        OnPropertyChanged(nameof(SpectatorHeadLabel));
        OnPropertyChanged(nameof(SpectatorHeadMeta));
        OnPropertyChanged(nameof(WorkerComposerVisible));
        OnPropertyChanged(nameof(WorkerTranscriptEmptyText));
        OnPropertyChanged(nameof(WorkerEmptyBody));
        RefreshWorkerTranscript();
    }

    /// <summary>切到某个旁观会话（工作台左栏点击 / 主会话子代理行点击共用）。</summary>
    [RelayCommand]
    private void SelectSpectator(SpectatorRow? row)
    {
        if (row is null) return;
        WorkflowMainMode = false;
        // 先离开 worker 视图（会重置会话流），再切到旁观条目，避免多走一次 worker 分支的重建。
        if (SelectedWorker is not null) SelectedWorker = null;
        SelectedSpectatorId = row.Id;
    }

    /// <summary>把条目从「旁观」列表里移除；子代理再有新内容（revision 前进）时重新出现。</summary>
    [RelayCommand]
    private void DismissSpectator(SpectatorRow? row)
    {
        if (row is null) return;
        var entry = _activeSession?.SubagentSpectators.Values.FirstOrDefault(s =>
            string.Equals(s.ToolLineId, row.ToolLineId, StringComparison.Ordinal));
        if (entry is null) return;
        _dismissedSpectators[entry.ToolLineId] = entry.Model.Revision;
        if (string.Equals(SelectedSpectatorId, row.Id, StringComparison.Ordinal)) SelectedSpectatorId = null;
        RefreshWorkers();
    }

    /// <summary>duty 药丸（Core 的四固定职责；文案取 nx `nk` 短表、提示取 `WorkerDutyInfo.Summary`）。</summary>
    public ObservableCollection<DutyPillRow> DutyOptions { get; } =
        [.. ChatACP.WorkerServer.Core.Workers.WorkerDuty.ListDutyPresets().Select(d => new DutyPillRow(d))];

    // 过滤前的总数：`.nav-empty` 要区分「本来就没有」与「搜索没命中」（nx：无活动工作流 / 无匹配）。
    private int _workerTotal;

    private int _workflowTotal;

    [ObservableProperty]
    private bool _workbenchOpen;

    [ObservableProperty]
    private string _workerDuty = "designer";

    [ObservableProperty]
    private string _workerLabel = "";

    /// <summary>「新建 Worker」弹层（nx `Gs`：贴按钮下方 6px、右侧对齐、min-width 280）的开合。</summary>
    [ObservableProperty]
    private bool _isCreateWorkerOpen;

    /// <summary>弹层里的「强制新建（忽略复用）」（nx `.check-row`）。</summary>
    [ObservableProperty]
    private bool _createForceNew;

    /// <summary>C1 <c>setPrimaryCreateLock</c>：锁上后 primary 不能再新建 worker（设置里可解）。</summary>
    [ObservableProperty]
    private bool _primaryCreateLock;

    public string PrimaryCreateLockText => SettingsText.PrimaryCreateLock(PrimaryCreateLock);

    partial void OnPrimaryCreateLockChanged(bool value)
    {
        // 运行时可能是按需建的（空工作区还没有）：没有运行时就不必往下传，建的时候会带上这个值。
        if (_state.Runtime is { } runtime) runtime.Workers.PrimaryCreateLock = value;
        OnPropertyChanged(nameof(PrimaryCreateLockText));
    }

    /// <summary>
    /// 应用创建锁；<paramref name="persist"/> 为 true 时写回 <c>agents.json</c> 的
    /// <c>workers.primaryCreateLock</c>（取证脚本用 false，保持用户配置不变）。
    /// </summary>
    public void ApplyPrimaryCreateLock(bool locked, bool persist = true)
    {
        PrimaryCreateLock = locked;
        if (!persist) return;
        _agentsConfig.Set(locked, "workers", "primaryCreateLock");
        if (!_agentsConfig.Save())
            AddLog($"Primary create lock not saved: {_agentsConfig.SaveFailureText}", "worker");
    }

    [RelayCommand]
    private void TogglePrimaryCreateLock()
    {
        ApplyPrimaryCreateLock(!PrimaryCreateLock);
        AddAction(PrimaryCreateLockText, "worker", PrimaryCreateLockText);
    }

    [ObservableProperty]
    private string _workerPrompt = "";

    [ObservableProperty]
    private WorkerRow? _selectedWorker;

    [ObservableProperty]
    private WorkflowRow? _selectedWorkflow;

    [ObservableProperty]
    private string _workflowInput = "";

    [ObservableProperty]
    private string _workflowStatusText = "Not running";

    [ObservableProperty]
    private string _automationText = "Not started";

    public string McpEndpointText => _state.Runtime is { Mcp.Running: true } runtime
        ? string.Join("  ", runtime.Mcp.Endpoints.Select(e => runtime.Mcp.Url + e))
        : "Not started";

    /// <summary>页头那颗 MCP 状态丸的文案；完整端点清单留在 <see cref="McpEndpointText"/> 里作 ToolTip。</summary>
    public string McpSummaryText => _state.Runtime is { Mcp.Running: true } runtime
        ? $"MCP {runtime.Mcp.Endpoints.Count} endpoints ready"
        : "MCP not started";

    private VpnPanelViewModel? _vpnPanel;

    /// <summary>VPN 页签的面板（进程级服务，窗口级单例）。</summary>
    public VpnPanelViewModel VpnPanel => _vpnPanel ??= new VpnPanelViewModel(_state.Vpn, _ui);

    /// <summary>自动化页「提醒 / 验证 / 快照」抽屉的面板（plan §4.9）。</summary>
    public AutomationPanelViewModel AutomationPanel => _state.AutomationPanel;

    /// <summary>空工作区没有运行时：状态一律读作「未启动」，不为了画这颗珠子去建运行时。</summary>
    public string BridgeEndpointText => _state.Runtime is { Bridge.Running: true } runtime ? runtime.Bridge.Url : "Not started";

    /// <summary>左导航品牌行的状态珠（nx `.brand-dot`）：MCP 桥在跑才亮。</summary>
    public bool McpRunning => _state.Runtime is { Mcp.Running: true };

    /// <summary>nx `.status-dot-btn` 的 title：状态 + 忙碌数 + 刷新提示，端点清单续行。</summary>
    public string McpRefreshTip
    {
        get
        {
            var busy = _state.Runtime is null ? 0 : _workers.List().Count(w => w.Busy);
            return (McpRunning ? "Enabled" : "Not started")
                + (busy > 0 ? $" · {busy} busy" : "")
                + " · click to refresh" + Environment.NewLine + McpEndpointText;
        }
    }

    public string WorkerSummaryText => $"{Workers.Count} workers · {Spectators.Count} spectating";

    /// <summary>左导航的节头计数（nx `.section-count`：仅在有内容时显示）。</summary>
    public string WorkerSectionCount => Workers.Count > 0 ? Workers.Count.ToString() : "";

    public string WorkflowSectionCount => Workflows.Count > 0 ? Workflows.Count.ToString() : "";

    /// <summary>`.nav-empty`：worker 列表为空时的提示行（nx 原文）。</summary>
    public bool HasWorkers => Workers.Count > 0;

    /// <summary>`.nav-empty` 的正文：列表本来就空，与「搜索没命中」是两种处境，分开写
    /// （nx：搜索没命中且库里有东西才写「无匹配」）。</summary>
    public string WorkerEmptyText => WorkerFilter.Trim().Length > 0 && _workerTotal > 0
        ? "No matches"
        : "No workers yet (the primary session creates or reuses one when it dispatches)";

    public bool HasWorkflows => Workflows.Count > 0;

    public string WorkflowEmptyText => WorkerFilter.Trim().Length > 0 && _workflowTotal > 0
        ? "No matches"
        : "No active workflow";

    /// <summary>worker 空态的正文：没选 worker 时是 `.empty-state--workers > .empty-hint` 原文，
    /// 选中但没消息时是 `.worker-empty > .empty-body`（nx 原文）。</summary>
    public string WorkerEmptyBody => SelectedWorker is not null
        ? $"Chat directly with {SelectedWorker.Label}; it executes and reports back"
        : SelectedSpectator is not null
            ? "Read-only spectate: the subagent's input, thinking, tools and output in arrival order; no writes or approvals"
            : "Left list · create a worker or open a workflow script";

    /// <summary>worker 空态的建议 chip（nx `sk`：填进输入框，由用户决定是否发送）。</summary>
    public IReadOnlyList<string> WorkerEmptySuggestions { get; } =
    [
        "Summarize progress in this session",
        "Continue the previous task",
        "List the blockers and the input you need",
    ];

    [RelayCommand]
    private void UseWorkerSuggestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        WorkerPrompt = text;
    }

    /// <summary>选中 worker 才渲染头部（nx 未选中会话时不渲染 `.worker-head`）。</summary>
    public bool WorkerHeadVisible => SelectedWorker is not null;

    /// <summary>worker composer 的 MODEL 下拉（nx `Mh`）：选项来自该 worker 会话上报的模型。</summary>
    public ObservableCollection<string> WorkerModelOptions { get; } = [];

    [ObservableProperty]
    private string? _selectedWorkerModel;

    /// <summary>重建时会改 SelectedItem，用它挡住回写（否则会把默认值当成用户切换）。</summary>
    private bool _syncingWorkerModel;

    public bool HasWorkerModels => WorkerModelOptions.Count > 0;

    partial void OnSelectedWorkerModelChanged(string? value)
    {
        if (_syncingWorkerModel || SelectedWorker is null || string.IsNullOrWhiteSpace(value)) return;
        // 下拉里放的是模型名（与主会话的 `headerSelect` 同一口径），发 ACP 前换回 modelId。
        var target = _workers.Models(SelectedWorker.Id).FirstOrDefault(m =>
            string.Equals(m.Name, value, StringComparison.Ordinal) ||
            string.Equals(m.ModelId, value, StringComparison.Ordinal));
        if (target is null) return;
        if (string.Equals(_workers.ActiveSessionModelId(SelectedWorker.Id), target.ModelId, StringComparison.Ordinal)) return;
        _workers.SetModel(SelectedWorker.Id, target.ModelId);
        AddAction($"worker {SelectedWorker.Id} model set to {target.ModelId}", "bridge", $"worker model set to {target.ModelId}");
        RefreshWorkers();
    }

    /// <summary>MODE 下拉（nx `Mh`）：会话上报的模式；nx 的 `modeMinChoices` 默认 2，少于此不显示。</summary>
    public ObservableCollection<string> WorkerModeOptions { get; } = [];

    [ObservableProperty]
    private string? _selectedWorkerMode;

    [ObservableProperty]
    private bool _hasWorkerModes;

    private bool _syncingWorkerMode;

    /// <summary>THINKING 下拉（nx `Mh` 的 config 组）：模型不声明支持推理强度时整组隐藏。</summary>
    public ObservableCollection<string> WorkerEffortOptions { get; } = [];

    [ObservableProperty]
    private string? _selectedWorkerEffort;

    [ObservableProperty]
    private bool _hasWorkerEffort;

    private bool _syncingWorkerEffort;

    // ── worker 工具条在窄卡里的折叠（nx `Mh` 的 `config-more-btn` 语义）──────────────
    // nx 的 `.toolbar-pickers{overflow:hidden}` 会把放不下的组裁掉，被裁的是半个下拉；
    // 它给出的正式出路是 `.config-more-btn` + `.config-drawer`：把尾部的 config 组折进浮层。
    // 右栏的 worker 输入卡实测只有 228 宽，三组下拉连微标签都排不下一行，所以这里按
    // 实测自然宽逐级退让：全带标签 → 去标签 → 折 THINKING → 折 MODEL，谁都不许被裁。

    /// <summary>卡宽放不下微标签时整组隐藏标签（nx `@media(max-width:480px)` 的 `.mode-label{display:none}`）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkerShowModeLabel))]
    [NotifyPropertyChangedFor(nameof(WorkerShowModelLabel))]
    [NotifyPropertyChangedFor(nameof(WorkerShowEffortLabel))]
    private bool _workerToolbarCompact;

    /// <summary>MODEL 组是否直接排在这一排；false 时它只在「更多」浮层里出现。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkerModelGroupVisible))]
    [NotifyPropertyChangedFor(nameof(WorkerFoldModel))]
    [NotifyPropertyChangedFor(nameof(WorkerShowModelLabel))]
    [NotifyPropertyChangedFor(nameof(HasWorkerFoldedConfig))]
    [NotifyPropertyChangedFor(nameof(WorkerFoldedConfigCount))]
    private bool _workerModelInline = true;

    /// <summary>THINKING 组是否直接排在这一排；false 时它只在「更多」浮层里出现。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkerEffortGroupVisible))]
    [NotifyPropertyChangedFor(nameof(WorkerFoldEffort))]
    [NotifyPropertyChangedFor(nameof(WorkerShowEffortLabel))]
    [NotifyPropertyChangedFor(nameof(HasWorkerFoldedConfig))]
    [NotifyPropertyChangedFor(nameof(WorkerFoldedConfigCount))]
    private bool _workerEffortInline = true;

    public bool WorkerShowModeLabel => !WorkerToolbarCompact;

    public bool WorkerShowModelLabel => !WorkerToolbarCompact && WorkerModelInline;

    public bool WorkerShowEffortLabel => !WorkerToolbarCompact && WorkerEffortInline;

    public bool WorkerModelGroupVisible => HasWorkerModels && WorkerModelInline;

    public bool WorkerEffortGroupVisible => HasWorkerEffort && WorkerEffortInline;

    public bool WorkerFoldModel => HasWorkerModels && !WorkerModelInline;

    public bool WorkerFoldEffort => HasWorkerEffort && !WorkerEffortInline;

    /// <summary>有组被折进浮层时，工具条上出一枚「更多配置」按钮。</summary>
    public bool HasWorkerFoldedConfig => WorkerFoldModel || WorkerFoldEffort;

    /// <summary>浮层按钮上的计数（nx `.config-more-count`）。</summary>
    public int WorkerFoldedConfigCount => (WorkerFoldModel ? 1 : 0) + (WorkerFoldEffort ? 1 : 0);

    /// <summary>卡片内的「更多配置」抽屉是否展开（nx `.config-drawer`，不是系统弹出层）。</summary>
    [ObservableProperty]
    private bool _workerConfigDrawerOpen;

    /// <summary>`rw-badge` 的文案（nx `.rw-badge.can-write|.read-only`：可写 / 只读）。</summary>
    public string WorkerWriteBadgeText => SelectedWorker?.WriteText ?? "Read-only";

    public bool WorkerCanWrite => SelectedWorker?.CanWrite ?? false;

    /// <summary>该 worker 的焦点会话是否在跑回合（决定这排是「停止」还是「发送」）。</summary>
    public bool SelectedWorkerBusy => SelectedWorker?.Busy ?? false;

    /// <summary>发送键可用性（nx `send-btn` 的 disabled 判定：草稿非空）。</summary>
    public bool CanSendWorker => SelectedWorker is not null &&
        (!string.IsNullOrWhiteSpace(WorkerPrompt) || WorkerPendingImages.Count > 0);

    partial void OnWorkerPromptChanged(string value) => OnPropertyChanged(nameof(CanSendWorker));

    partial void OnSelectedWorkerModeChanged(string? value)
    {
        if (_syncingWorkerMode || SelectedWorker is null || string.IsNullOrWhiteSpace(value)) return;
        var target = _workers.Modes(SelectedWorker.Id).FirstOrDefault(m =>
            string.Equals(m.Name ?? m.ModeId, value, StringComparison.Ordinal) ||
            string.Equals(m.ModeId, value, StringComparison.Ordinal));
        if (target is null) return;
        if (string.Equals(_workers.ActiveSessionModeId(SelectedWorker.Id), target.ModeId, StringComparison.Ordinal)) return;
        _workers.SetMode(SelectedWorker.Id, target.ModeId);
        AddAction($"worker {SelectedWorker.Id} mode set to {target.ModeId}", "bridge", $"worker mode set to {value}");
        RefreshWorkers();
    }

    partial void OnSelectedWorkerEffortChanged(string? value)
    {
        if (_syncingWorkerEffort || SelectedWorker is null || string.IsNullOrWhiteSpace(value)) return;
        var effort = (WorkerModelInfo()?.Efforts ?? (IReadOnlyList<GrokReasoningEffort>)[])
            .FirstOrDefault(e => string.Equals(LabelOf(e), value, StringComparison.Ordinal) ||
                                 string.Equals(e.Id, value, StringComparison.Ordinal));
        var id = effort?.Id ?? value;
        if (string.Equals(WorkerEffortId(), id, StringComparison.Ordinal)) return;
        _workers.SetConfigOption(SelectedWorker.Id, "reasoning_effort", id);
        AddAction($"worker {SelectedWorker.Id} reasoning effort set to {value}", "bridge", $"worker reasoning effort set to {value}");
        RefreshWorkers();
    }

    /// <summary>选中 worker 的焦点会话当前模型信息（MODEL 选中项与 THINKING 取值域都看它）。</summary>
    private GrokModelInfo? WorkerModelInfo()
    {
        var selected = SelectedWorker;
        if (selected is null) return null;
        var models = _workers.Models(selected.Id);
        if (models.Count == 0) return null;
        var id = _workers.ActiveSessionModelId(selected.Id);
        return models.FirstOrDefault(m => string.Equals(m.ModelId, id, StringComparison.Ordinal)) ?? models[0];
    }

    /// <summary>会话 configOptions 里 reasoning_effort 的当前值；没上报时退回模型自带强度。</summary>
    private string? WorkerEffortId()
    {
        var selected = SelectedWorker;
        if (selected is null) return null;
        var option = _workers.ConfigOptions(selected.Id)
            .FirstOrDefault(o => string.Equals(o.Id, "reasoning_effort", StringComparison.Ordinal));
        if (option?.CurrentValue is { Length: > 0 } current) return current;
        var info = WorkerModelInfo();
        return info?.ReasoningEffort ?? info?.Efforts.FirstOrDefault(e => e.IsDefault)?.Id;
    }

    /// <summary>worker 头的 agent-select（nx `.ch-select.agent-select`）：换 agent 要重起进程，故选中项变化走异步重建。</summary>
    [ObservableProperty]
    private AgentPreset? _selectedWorkerAgent;

    private bool _syncingWorkerAgent;

    /// <summary>NOTIFY 下拉（nx 头部 `.ch-select.notify-select`）：Primary / Next / 关闭。</summary>
    public ObservableCollection<WorkerNotifyOption> WorkerNotifyOptions { get; } = [];

    [ObservableProperty]
    private WorkerNotifyOption? _selectedWorkerNotify;

    private bool _syncingWorkerNotify;

    /// <summary>worker 头 ⋮ 菜单（nx `.ch-menu`）的开关。</summary>
    [ObservableProperty]
    private bool _isWorkerMenuOpen;

    partial void OnSelectedWorkerAgentChanged(AgentPreset? value)
    {
        if (_syncingWorkerAgent || SelectedWorker is null || value is null) return;
        if (string.Equals(_workers.AgentId(SelectedWorker.Id), value.Id, StringComparison.Ordinal)) return;
        _ = SwitchWorkerAgentAsync(SelectedWorker.Id, value);
    }

    /// <summary>nx `switchAgent`：换 agent 要重起进程，旧会话作废，故之后整表重建。</summary>
    private async Task SwitchWorkerAgentAsync(string workerId, AgentPreset agent)
    {
        try
        {
            await _workers.SwitchAgentAsync(workerId, agent).ConfigureAwait(false);
            Post(() => AddAction($"worker {workerId} switched to agent {agent.DisplayName}", "bridge",
                $"worker {workerId} agent switched to {agent.DisplayName}"));
        }
        catch (Exception ex)
        {
            Post(() => AddAction($"worker {workerId} agent switch failed: {ex.Message}", "bridge", "Agent switch failed"));
        }
        Post(RefreshWorkers);
    }

    partial void OnSelectedWorkerNotifyChanged(WorkerNotifyOption? value)
    {
        if (_syncingWorkerNotify || SelectedWorker is null || value is null) return;
        var workerId = SelectedWorker.Id;
        if (!_workers.SetNotifyMode(workerId, value.Value))
        {
            // nx 把 Next 置灰；这里选择被拒后回读真实值，并把原因写进操作记录。
            AddAction($"worker {workerId} does not support Next chained notifications (designer+reviewer always notify the primary session)",
                "bridge", "This duty always notifies the primary session");
            RefreshWorkerHeadMeta();
            return;
        }
        AddAction($"worker {workerId} notification mode = {value.Label}", "bridge", $"Notification mode set to {value.Label}");
        RefreshWorkers();
    }

    [RelayCommand]
    private void ToggleWorkerMenu() => IsWorkerMenuOpen = !IsWorkerMenuOpen;

    [RelayCommand]
    private void CloseWorkerMenu() => IsWorkerMenuOpen = false;

    /// <summary>nx ⋮ 菜单第 1 项：会话历史（复用主面板的历史弹层）。</summary>
    [RelayCommand]
    private void WorkerHistory()
    {
        IsWorkerMenuOpen = false;
        ToggleHistory();
    }

    /// <summary>nx ⋮ 菜单第 2 项：导出 Markdown（导出选中 worker 的焦点会话）。</summary>
    [RelayCommand]
    private Task WorkerExport() => ExportWorkerSessionAsync();

    /// <summary>nx ⋮ 菜单第 5 项：复制当前会话（`[role/kind] text` 逐行）。</summary>
    [RelayCommand]
    private void WorkerCopy()
    {
        IsWorkerMenuOpen = false;
        var worker = SelectedWorker;
        if (worker is null) return;
        var text = string.Join(Environment.NewLine, _workers.Messages(worker.Id).Select(m =>
            $"[{m.Role}{(string.IsNullOrEmpty(m.Kind) ? "" : "/" + m.Kind)}] {m.Text}"));
        if (text.Length == 0)
        {
            AddAction("This worker has no session content to copy", "bridge", "Nothing to copy");
            return;
        }
        CopyRequested?.Invoke(text);
        AddAction($"worker {worker.Id} session copied to clipboard", "bridge", "Session copied to clipboard");
    }

    /// <summary>nx ⋮ 菜单末项（danger）：停止并删除这个 worker。</summary>
    [RelayCommand]
    private async Task WorkerDeleteAsync()
    {
        IsWorkerMenuOpen = false;
        var worker = SelectedWorker;
        if (worker is null) return;
        await _workers.RemoveAsync(worker.Id).ConfigureAwait(false);
        Post(() =>
        {
            AddAction($"worker {worker.Id} stopped and deleted", "bridge", $"worker {worker.Id} deleted");
            RefreshWorkers();
        });
    }

    /// <summary>
    /// 重建 worker 头的 `.ch-select`（nx `.ch-row1`：agent-select 与 notify-select）。
    /// agent 候选 = <c>agents.json</c> 预设（与页头 AGENT 下拉同一份）；notify 三态由 duty 决定 Next 是否可选。
    /// </summary>
    private void RefreshWorkerHeadMeta()
    {
        var selected = SelectedWorker;
        _syncingWorkerAgent = true;
        _syncingWorkerNotify = true;
        try
        {
            var agentId = selected is null ? null : _workers.AgentId(selected.Id);
            SelectedWorkerAgent = agentId is { Length: > 0 }
                ? AgentOptions.FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.Ordinal))
                : null;

            var mode = selected is null ? WorkerNotifyMode.Primary : _workers.NotifyModeOf(selected.Id);
            WorkerNotifyOptions.Clear();
            foreach (var option in NotifyOptions(selected?.IsMergedDuty ?? false))
            {
                WorkerNotifyOptions.Add(option);
            }
            SelectedWorkerNotify = WorkerNotifyOptions.FirstOrDefault(o => o.Value == mode)
                ?? WorkerNotifyOptions.FirstOrDefault();
        }
        finally
        {
            _syncingWorkerAgent = false;
            _syncingWorkerNotify = false;
        }
    }

    /// <summary>nx notify-select 的三项；merged duty 下 Next 置灰。</summary>
    private static IEnumerable<WorkerNotifyOption> NotifyOptions(bool mergedDuty)
    {
        yield return new WorkerNotifyOption(WorkerNotifyMode.Primary, "Primary session", true);
        yield return new WorkerNotifyOption(WorkerNotifyMode.Next, "Next", !mergedDuty);
        yield return new WorkerNotifyOption(WorkerNotifyMode.None, "Off", true);
    }

    /// <summary>导出选中 worker 的焦点会话（nx ⋮ 菜单的「导出 Markdown」）。</summary>
    private async Task ExportWorkerSessionAsync()
    {
        IsWorkerMenuOpen = false;
        var worker = SelectedWorker;
        if (worker is null) return;

        // 导出落到当前工作区的 .vscode/exports，不再写 ~/.chatacp/exports。
        var dir = Path.Combine(Cwd, ".vscode", "exports");
        Directory.CreateDirectory(dir);
        var slug = new string(worker.Label
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray()).Trim('_');
        if (slug.Length == 0) slug = worker.Id;
        var path = Path.Combine(dir, $"{slug}-export-session_-{DateTime.Now:yyyyMMdd-HHmmss}.md");

        var sb = new StringBuilder();
        sb.Append("# Coax session export\n\n");
        sb.Append("- agent: ").Append(worker.AgentName).Append('\n');
        sb.Append("- title: ").Append(worker.Label).Append('\n');
        sb.Append("- exportedAt: ").Append(DateTimeOffset.UtcNow.ToString("O")).Append('\n');
        sb.Append("- worker: ").Append(worker.Id).Append(" (").Append(worker.Duty).Append(")\n");
        sb.Append("- cwd: ").Append(worker.Cwd).Append("\n\n");
        TranscriptMarkdown.Append(sb, WorkerTranscript);

        await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
        Post(() => AddAction("Exported " + path, "export", "Exported " + Path.GetFileName(path)));
    }

    partial void OnWorkbenchOpenChanged(bool value)
    {
        NotifyOverlayState();
        NotifyMainPanels();
    }

    /// <summary>
    /// 右栏 worker 视图的会话流（nx `.worker-view > .transcript-wrap > .transcript`）。
    /// 数据来自 <see cref="Services.WorkerPool.Messages"/>，只呈现焦点会话的记录。
    /// </summary>
    public ObservableCollection<TranscriptRow> WorkerTranscript { get; } = [];

    /// <summary>
    /// Worker 面板的思考粘性档：与主会话同一语义，Ctrl+E 或思考结束时写这里，
    /// 之后到达的已结束思考按这一档收起 / 展开。
    /// </summary>
    public FoldMode WorkerThinkingFoldMode { get; set; } = FoldMode.Collapsed;

    public bool HasWorkerTranscript => WorkerTranscript.Count > 0;

    /// <summary>空态文案（nx `.empty-state` 的 worker 变体）。</summary>
    public string WorkerTranscriptEmptyText => SelectedWorker is not null
        ? "Start a conversation"
        : SelectedSpectator is not null
            ? "The subagent has no output yet"
            : "Select or create a worker";

    /// <summary>只读旁观时收起 worker composer：子代理不接受面板输入。</summary>
    public bool WorkerComposerVisible => SelectedWorker is not null;

    /// <summary>当前 transcript 属于哪个 worker 的哪个会话，用于判断要不要整体重建。</summary>
    private string _workerTranscriptOwner = "";

    private string _workerTranscriptLocalId = "";

    private readonly Dictionary<string, TranscriptRow> _workerTranscriptRows = new(StringComparer.Ordinal);

    /// <summary>工具行上一次投影用的合并帧：同一帧重复刷新时不再重解析结果、重绑输出正文。</summary>
    private readonly Dictionary<string, GrokToolCall> _workerToolShapeCalls = new(StringComparer.Ordinal);

    /// <summary>
    /// 同步右栏会话流：换 worker / 换焦点会话 / 换旁观条目时整体重建，否则按记录 id 增量更新
    /// （保住工具行的展开态与滚动位置，对齐 nx 的流式追加）。
    /// </summary>
    private void RefreshWorkerTranscript()
    {
        var selected = SelectedWorker;
        if (selected is null)
        {
            if (SelectedSpectator is not null) RefreshSpectatorTranscript();
            else ResetWorkerTranscript();
            return;
        }

        var localId = _workers.ActiveSessionLocalId(selected.Id) ?? "";
        SyncTranscript(_workers.Messages(selected.Id, localId), selected.Id, localId, selected.Cwd ?? Cwd,
            messageId => _workers.ToolCallOf(selected.Id, messageId));
    }

    /// <summary>旁观条目的会话流：同一份只读消息列表按 id 增量映射成行（与 worker 会话流共用模板）。</summary>
    private void RefreshSpectatorTranscript()
    {
        if (SelectedSpectator is not { } spectator)
        {
            ResetWorkerTranscript();
            return;
        }
        SyncTranscript(spectator.Messages, spectator.Id, "", Cwd, messageId =>
            _workers.SpectatorToolCallOf(spectator.Id, messageId)
            ?? PrimarySpectatorToolCall(spectator.ToolLineId, messageId));
    }

    /// <summary>主会话子代理的合并工具帧（旁观会话流与 worker / 主面板共用同一套工具行投影）。</summary>
    private GrokToolCall? PrimarySpectatorToolCall(string toolLineId, string messageId) =>
        _activeSession?.SubagentSpectators.Values
            .FirstOrDefault(s => string.Equals(s.ToolLineId, toolLineId, StringComparison.Ordinal))
            ?.ToolCallOf(messageId);

    private void SyncTranscript(
        IReadOnlyList<ChatACP.WorkerServer.Core.WorkerMessageRecord> messages,
        string owner,
        string localId,
        string cwd,
        Func<string, GrokToolCall?>? toolCallOf = null)
    {
        if (_workerTranscriptOwner != owner || _workerTranscriptLocalId != localId)
        {
            _workerTranscriptOwner = owner;
            _workerTranscriptLocalId = localId;
            _workerTranscriptRows.Clear();
            _workerToolShapeCalls.Clear();
            WorkerTranscript.Clear();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            seen.Add(message.Id);
            var call = toolCallOf?.Invoke(message.Id);
            if (_workerTranscriptRows.TryGetValue(message.Id, out var existing))
            {
                UpdateWorkerRow(existing, message, cwd, call);
                continue;
            }
            var row = ToTranscriptRow(message, cwd, call);
            _workerTranscriptRows[message.Id] = row;
            WorkerTranscript.Add(row);
        }

        // 记录被清掉（通道清空 / 回合回滚 / 旁观条目刷新）时同步删行。
        if (_workerTranscriptRows.Count != seen.Count)
        {
            foreach (var stale in _workerTranscriptRows.Keys.Where(id => !seen.Contains(id)).ToList())
            {
                if (_workerTranscriptRows.Remove(stale, out var row)) WorkerTranscript.Remove(row);
            }
        }
        NotifyWorkerTranscript();
    }

    private void ResetWorkerTranscript()
    {
        _workerTranscriptOwner = "";
        _workerTranscriptLocalId = "";
        _workerTranscriptRows.Clear();
        _workerToolShapeCalls.Clear();
        WorkerTranscript.Clear();
        NotifyWorkerTranscript();
    }

    private void NotifyWorkerTranscript()
    {
        OnPropertyChanged(nameof(HasWorkerTranscript));
        OnPropertyChanged(nameof(WorkerTranscriptEmptyText));
    }

    /// <summary>
    /// 把 worker 的 transcript 记录映射成会话流行（与主会话共用行模板与工具行投影）。
    /// <paramref name="call"/> 是 WorkerPool 保留的合并工具帧；缺失时按记录字段兜底。
    /// </summary>
    private TranscriptRow ToTranscriptRow(
        ChatACP.WorkerServer.Core.WorkerMessageRecord m, string cwd, GrokToolCall? call = null) => m.Kind switch
    {
        // 用户消息带图：走主会话同一行模板（UserRow.Images 缩略图）。
        "message" => m.Role == "user"
            ? new UserRow(m.Text, WorkerEchoImages(m.Images))
            : new AssistantRow(m.Text),
        "thought" => TranscriptProjection.CreateThoughtRow(m.Text, m.Status, WorkerThinkingFoldMode),
        "tool" => ToToolRow(m, cwd, call),
        "plan" => new PlanRow(WorkerPlanEntries(m)),
        "error" => new ErrorRow(m.Text),
        _ => new SystemRow(m.Text),
    };

    /// <summary>
    /// worker / 旁观的工具行：有合并帧时与主 Chat 完全同一条投影（气泡名、输入段、结果段、图片段、
    /// 读取行区间），没有时按消息记录兜底（早期记录 / 外部通道写入）。
    /// </summary>
    private ToolRow ToToolRow(
        ChatACP.WorkerServer.Core.WorkerMessageRecord m, string cwd, GrokToolCall? call)
    {
        if (call is not { } raw) return ToToolRowFromRecord(m, cwd);

        var row = TranscriptProjection.CreateToolRow(raw, m.Id);
        TranscriptProjection.ApplyToolCall(row, raw, isUpdate: true, allowTitleFromUpdate: true, null);
        HookToolRow(row, cwd);
        ShapeWorkerTool(row, raw, cwd);
        return row;
    }

    /// <summary>结果段（Diff / Output / 图片 / 行区间）按主面板同一投影落到工具行。</summary>
    private void ShapeWorkerTool(ToolRow row, GrokToolCall call, string cwd)
    {
        // 合并帧只在工具更新时换实例：同一帧重复刷新（列表 / 用量触发）跳过重投影。
        if (_workerToolShapeCalls.TryGetValue(row.CallId, out var applied) && ReferenceEquals(applied, call)) return;
        _workerToolShapeCalls[row.CallId] = call;

        var result = GrokToolResult.Parse(call);
        var absolute = "";
        var toolPath = result.Path is { Length: > 0 } fromResult ? fromResult : row.Path;
        if (toolPath.Length > 0)
        {
            try { absolute = ResolveToolPath(toolPath, cwd); }
            catch (Exception) { absolute = toolPath; }
        }
        TranscriptProjection.ApplyResult(row, result, isUpdate: true, absolute);
    }

    /// <summary>没有合并工具帧时的兜底映射：只用记录上的标题 / 类型 / 状态与详情段。</summary>
    private ToolRow ToToolRowFromRecord(ChatACP.WorkerServer.Core.WorkerMessageRecord m, string cwd)
    {
        var row = new ToolRow(m.Id, m.Label ?? m.ToolKind ?? "", m.ToolKind ?? "other", m.Label ?? m.Text)
        {
            Status = m.Status is { Length: > 0 } ? m.Status : "in_progress",
            Path = m.Path ?? "",
        };
        HookToolRow(row, cwd);
        SyncToolSections(row, m);
        return row;
    }

    /// <summary>
    /// 把记录上的输入/输出写进工具行的展开区（与主会话 <c>UpsertTool</c> 的「输入 / 输出」同一形状）。
    /// 同一段已存在时原地换正文：重复构造会重新解析 JSON、重跑图片探针，也会让容器重建。
    /// </summary>
    private static void SyncToolSections(ToolRow row, ChatACP.WorkerServer.Core.WorkerMessageRecord m)
    {
        if (m.DetailSections is { Count: > 0 } sections)
        {
            foreach (var section in sections)
            {
                if (section.Body is not { Length: > 0 } body) continue;
                var kind = section.Kind ?? "detail";
                if (row.FindSection(kind) is { } existing) existing.UpdateBody(body);
                else row.Sections.Add(new ToolSection(section.Label ?? "Details", kind, body));
            }
            return;
        }

        if (m.Detail is { Length: > 0 } detail)
        {
            if (row.FindSection("input") is { } existing) existing.UpdateBody(detail);
            else row.Sections.Add(new ToolSection("Input", "input", detail));
        }
    }

    private static bool IsOpenStatus(string? status) => status is null or "" or "in_progress" or "pending";

    private static List<PlanEntryViewModel> WorkerPlanEntries(ChatACP.WorkerServer.Core.WorkerMessageRecord m)
    {
        if (m.PlanEntries is { Count: > 0 } entries)
        {
            return [.. entries.Select(e => new PlanEntryViewModel(e.Content, e.Status, e.Priority))];
        }
        return [.. m.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => new PlanEntryViewModel(line.Trim(), "pending", "medium"))];
    }

    /// <summary>流式追加的更新：同一行原地改文本/状态，不重建行集合。</summary>
    private void UpdateWorkerRow(
        TranscriptRow row, ChatACP.WorkerServer.Core.WorkerMessageRecord m, string cwd, GrokToolCall? call)
    {
        switch (row)
        {
            case AssistantRow assistant:
                assistant.Text = m.Text;
                break;
            case ThoughtRow thought:
                // Worker 记录也带 Status：结束态必须回写运行态与结束档，否则表头恒为「思考中」，
                // Ctrl+E 的粘性档也不会作用到回放记录。
                TranscriptProjection.ApplyThoughtUpdate(thought, m.Text, m.Status, WorkerThinkingFoldMode);
                break;
            case ToolRow tool when call is { } raw:
                TranscriptProjection.ApplyToolCall(tool, raw, isUpdate: true, allowTitleFromUpdate: true, null);
                ShapeWorkerTool(tool, raw, cwd);
                break;
            case ToolRow tool:
                if (m.Label is { Length: > 0 }) tool.Title = m.Label;
                if (m.ToolKind is { Length: > 0 }) tool.KindTag = m.ToolKind;
                if (m.Status is { Length: > 0 }) tool.Status = m.Status;
                SyncToolSections(tool, m);
                break;
            case PlanRow plan when m.PlanEntries is { Count: > 0 }:
                plan.Entries.Clear();
                foreach (var entry in WorkerPlanEntries(m)) plan.Entries.Add(entry);
                break;
        }
    }

    /// <summary>选中 worker 的会话标签（nx `.session-tabs`：每个 ACP 会话一枚标签）。</summary>
    public ObservableCollection<WorkerSessionTabRow> WorkerSessionTabs { get; } = [];

    public bool HasWorkerSessionTabs => WorkerSessionTabs.Count > 0;

    public string SelectedWorkerAvatar => SelectedWorker?.Label.Length > 0
        ? Services.GraphemeTruncation.Take(SelectedWorker.Label, 1).ToUpperInvariant()
        : "?";

    public string SelectedWorkerLabel => SelectedWorker?.Label ?? "";

    public string SelectedWorkerDutyBadge => SelectedWorker?.DutyBadgeText ?? "";

    public bool SelectedWorkerIsDesigner => SelectedWorker?.IsDesigner ?? false;

    public bool SelectedWorkerIsDeveloper => SelectedWorker?.IsDeveloper ?? false;

    public bool SelectedWorkerIsReviewer => SelectedWorker?.IsReviewer ?? false;

    public bool SelectedWorkerIsAuto => SelectedWorker?.IsAuto ?? false;

    public string SelectedWorkerSessionText
    {
        get
        {
            var active = WorkerSessionTabs.FirstOrDefault(t => t.IsActive);
            var sessions = WorkerSessionTabs.Count;
            return sessions == 0
                ? ""
                : $"{sessions} sessions · focus {(active is null ? "none" : active.Label)}";
        }
    }

    /// <summary>重建选中 worker 的会话标签（数据来自 WorkerPool 的 slot.Sessions）。</summary>
    private void RefreshWorkerSessionTabs()
    {
        var selected = SelectedWorker;
        var activeLocalId = selected is null ? null : _workers.ActiveSessionLocalId(selected.Id);
        var rows = new List<WorkerSessionTabRow>();
        if (selected is not null)
        {
            foreach (var info in _workers.Sessions(selected.Id))
            {
                rows.Add(new WorkerSessionTabRow(
                    info.LocalId,
                    info.Title,
                    info.Status,
                    info.Busy,
                    info.PendingPermission,
                    info.LocalId == activeLocalId));
            }
        }

        WorkerSessionTabs.Clear();
        foreach (var row in rows) WorkerSessionTabs.Add(row);
        OnPropertyChanged(nameof(HasWorkerSessionTabs));
        OnPropertyChanged(nameof(SelectedWorkerSessionText));
        RefreshWorkerHeadMeta();
        RefreshWorkerComposerMeta();
    }

    /// <summary>
    /// 重建 worker composer 工具栏的三个下拉（nx `Mh`：MODE / MODEL / THINKING）——
    /// 候选分别来自该 worker 会话上报的 modes / models / configOptions。
    /// </summary>
    private void RefreshWorkerComposerMeta()
    {
        var selected = SelectedWorker;
        _syncingWorkerModel = true;
        _syncingWorkerMode = true;
        _syncingWorkerEffort = true;
        try
        {
            WorkerModelOptions.Clear();
            WorkerModeOptions.Clear();
            WorkerEffortOptions.Clear();

            IReadOnlyList<GrokModelInfo> models = selected is null
                ? Array.Empty<GrokModelInfo>()
                : _workers.Models(selected.Id);
            foreach (var model in models)
            {
                var label = model.Name ?? model.ModelId;
                if (!WorkerModelOptions.Contains(label)) WorkerModelOptions.Add(label);
            }
            // 会话没上报候选（早期会话 / 未连接）时至少显示当前模型的 id。
            var current = _workers.ActiveSessionModelId(selected?.Id);
            var currentLabel = current is { Length: > 0 }
                ? models.FirstOrDefault(m => m.ModelId == current)?.Name ?? current
                : null;
            SelectedWorkerModel = currentLabel;
            if (currentLabel is { Length: > 0 } && !WorkerModelOptions.Contains(currentLabel))
            {
                WorkerModelOptions.Insert(0, currentLabel);
            }

            IReadOnlyList<GrokSessionMode> modes = selected is null
                ? Array.Empty<GrokSessionMode>()
                : _workers.Modes(selected.Id);
            foreach (var mode in modes)
            {
                var label = mode.Name ?? mode.ModeId;
                if (!WorkerModeOptions.Contains(label)) WorkerModeOptions.Add(label);
            }
            var modeId = _workers.ActiveSessionModeId(selected?.Id);
            var activeMode = modes.FirstOrDefault(m => string.Equals(m.ModeId, modeId, StringComparison.Ordinal));
            SelectedWorkerMode = activeMode is null ? null : activeMode.Name ?? activeMode.ModeId;
            HasWorkerModes = modes.Count >= 2;

            var info = WorkerModelInfo();
            var efforts = info?.Efforts ?? (IReadOnlyList<GrokReasoningEffort>)[];
            foreach (var effort in efforts)
            {
                if (string.IsNullOrWhiteSpace(effort.Id)) continue;
                var label = LabelOf(effort);
                if (!WorkerEffortOptions.Contains(label)) WorkerEffortOptions.Add(label);
            }
            var effortId = WorkerEffortId();
            var activeEffort = efforts.FirstOrDefault(e => string.Equals(e.Id, effortId, StringComparison.Ordinal));
            SelectedWorkerEffort = activeEffort is null ? null : LabelOf(activeEffort);
            HasWorkerEffort = info?.SupportsReasoningEffort == true && WorkerEffortOptions.Count > 0;
        }
        finally
        {
            _syncingWorkerModel = false;
            _syncingWorkerMode = false;
            _syncingWorkerEffort = false;
        }
        OnPropertyChanged(nameof(HasWorkerModels));
        OnPropertyChanged(nameof(WorkerModelGroupVisible));
        OnPropertyChanged(nameof(WorkerFoldModel));
        OnPropertyChanged(nameof(WorkerEffortGroupVisible));
        OnPropertyChanged(nameof(WorkerFoldEffort));
        OnPropertyChanged(nameof(HasWorkerFoldedConfig));
        OnPropertyChanged(nameof(WorkerFoldedConfigCount));
        OnPropertyChanged(nameof(WorkerWriteBadgeText));
        OnPropertyChanged(nameof(WorkerCanWrite));
        OnPropertyChanged(nameof(SelectedWorkerBusy));
        OnPropertyChanged(nameof(CanSendWorker));
        SetWorkerTurnTokens(selected is null ? 0 : _workers.ActiveSessionUsage(selected.Id)?.TotalTokens ?? 0);
        // 模型可能刚换过：分母（模型窗口）随之刷新，环的百分比与标题一起重算。
        OnPropertyChanged(nameof(WorkerDonutPercent));
        OnPropertyChanged(nameof(WorkerDonutOk));
        OnPropertyChanged(nameof(WorkerDonutWarn));
        OnPropertyChanged(nameof(WorkerDonutError));
        OnPropertyChanged(nameof(WorkerDonutTitle));
    }

    /// <summary>切换 worker 焦点会话（nx 的 focusSession）。</summary>
    [RelayCommand]
    private void FocusWorkerSession(WorkerSessionTabRow? tab)
    {
        if (tab is null || SelectedWorker is null) return;
        if (!_workers.FocusSession(SelectedWorker.Id, tab.LocalId)) return;
        AddLog($"worker {SelectedWorker.Id} focused session set to {tab.LocalId}", "bridge");
        RefreshWorkerSessionTabs();
        RefreshWorkerTranscript();
    }

    /// <summary>在同一个 worker 进程上再开一个 ACP 会话（⋮ 菜单的「新建 worker 会话」/ addSession）。</summary>
    [RelayCommand]
    private async Task NewWorkerProcessTabAsync()
    {
        if (SelectedWorker is null) return;
        try
        {
            var created = await _workers.AddSessionAsync(SelectedWorker.Id).ConfigureAwait(false);
            Post(() =>
            {
                AddLog(created is null
                    ? "Failed to create a worker session"
                    : $"worker {SelectedWorker?.Id} created worker session {created.LocalId} session={created.SessionId}", "bridge");
                RefreshWorkerSessionTabs();
                RefreshWorkerTranscript();
            });
        }
        catch (Exception ex)
        {
            Post(() => AddLog("Failed to create a worker session: " + ex.Message, "error"));
        }
    }

    /// <summary>⋮ 菜单的「清空当前对话」：清空焦点会话的消息列表，进程与标签都保留。</summary>
    [RelayCommand]
    private async Task NewWorkerDialogAsync()
    {
        if (SelectedWorker is null) return;
        var id = SelectedWorker.Id;
        try
        {
            var info = await _workers.ResetSessionAsync(id).ConfigureAwait(false);
            Post(() =>
            {
                AddLog(info is null ? "Failed to clear the current chat" : $"worker {id} cleared the current chat session={info.SessionId}", "bridge");
                RefreshWorkerSessionTabs();
                RefreshWorkerTranscript();
            });
        }
        catch (Exception ex)
        {
            Post(() => AddLog("Failed to clear the current chat: " + ex.Message, "error"));
        }
    }

    partial void OnSelectedWorkerChanged(WorkerRow? value)
    {
        // 选中 worker 即离开旁观视图（两者共用主区）。
        if (value is not null && SelectedSpectatorId is not null) SelectedSpectatorId = null;
        RefreshWorkerSessionTabs();
        RefreshWorkerTranscript();
        OnPropertyChanged(nameof(SelectedWorkerAvatar));
        OnPropertyChanged(nameof(SelectedWorkerLabel));
        OnPropertyChanged(nameof(SelectedWorkerDutyBadge));
        OnPropertyChanged(nameof(SelectedWorkerIsDesigner));
        OnPropertyChanged(nameof(SelectedWorkerIsDeveloper));
        OnPropertyChanged(nameof(SelectedWorkerIsReviewer));
        OnPropertyChanged(nameof(SelectedWorkerIsAuto));
        OnPropertyChanged(nameof(WorkerHeadVisible));
        StopWorkerCommand.NotifyCanExecuteChanged();
        // 附图只属于原 worker：切走时清掉，A 的图不能跟着发给 B。
        if (WorkerPendingImages.Count > 0)
        {
            WorkerPendingImages.Clear();
            NotifyWorkerImages();
        }
        foreach (var row in Workers) row.IsSelected = ReferenceEquals(row, value);
    }

    partial void OnSelectedWorkflowChanged(WorkflowRow? value)
    {
        RunWorkflowCommand.NotifyCanExecuteChanged();
        StopWorkflowCommand.NotifyCanExecuteChanged();
        WaitWorkflowCommand.NotifyCanExecuteChanged();
        foreach (var row in Workflows) row.IsSelected = ReferenceEquals(row, value);
        RefreshWorkflowRun();
        if (value is null) return;
        // 选中即把脚本内容读出来，便于面板直接看/改（对齐 ChatACP 的 workflow 编辑器）。
        WorkflowScriptText = ScriptTextOf(value);
        WorkflowStatusText = value.MetaText;
    }

    /// <summary>
    /// 取 workflow 的脚本正文。引擎槽已建立时直接命中脚本缓存（键 = 引擎 workflowId）；
    /// 否则在线程池里按脚本名打开库脚本（见 <see cref="ScheduleScriptLoad"/>）。
    /// 内置 default-chain 先用内置常量填上，槽建立后会被真实文本覆盖。
    /// </summary>
    private string ScriptTextOf(WorkflowRow row)
    {
        if (!string.IsNullOrEmpty(row.EngineId)
            && _workflows.ScriptText(row.EngineId!) is { Length: > 0 } cached)
        {
            return cached;
        }
        ScheduleScriptLoad(row);
        return row.Name == DefaultScripts.BuiltinDefaultChainId ? DefaultScripts.DefaultChainScript : "";
    }

    private void ScheduleScriptLoad(WorkflowRow target)
    {
        if (_scriptLoadPending) return;
        _scriptLoadPending = true;
        // 引擎的 Select 只认引擎 workflowId 或不含冒号的脚本名（`WorkflowEngine.Select` 的
        // 容错分支要求 `!workflowId.Contains(':')`），所以库内脚本按 stem 打开。
        var stem = target.Name;
        _ = Task.Run(() =>
        {
            var script = "";
            var engineId = "";
            try
            {
                // Select 的返回值同时给出脚本正文与引擎 workflowId，不必绕 sink 的脚本缓存。
                var selected = _workflows.Select(stem);
                script = selected.Script ?? "";
                engineId = selected.WorkflowId ?? "";
            }
            catch (Exception ex)
            {
                Post(() => AddLog($"workflow {stem} script load failed: {ex.Message}", "workflow"));
            }
            finally
            {
                Post(() =>
                {
                    _scriptLoadPending = false;
                    if (engineId.Length > 0)
                    {
                        foreach (var row in Workflows)
                        {
                            if (row.Name == stem) row.EngineId = engineId;
                        }
                    }
                    if (script.Length > 0 && SelectedWorkflow?.Name == stem) WorkflowScriptText = script;
                    RefreshWorkflowRun();
                    // 门闩期间用户又切了别的脚本，这里补一次加载。
                    if (SelectedWorkflow is { } now && now.Name != stem) ScheduleScriptLoad(now);
                });
            }
        });
    }

    [ObservableProperty]
    private string _workflowScriptText = "";

    /// <summary>库操作目标名：新建 / 另存为 / 重命名都用这一格（空则回退选中脚本文本）。</summary>
    [ObservableProperty]
    private string _workflowNameInput = "";

    /// <summary>库操作目标存储：workspace / global。</summary>
    [ObservableProperty]
    private string _workflowStorageInput = "workspace";

    /// <summary>导入脚本的源路径（不弹对话框时的直填口，便于取证与无 GUI 环境）。</summary>
    [ObservableProperty]
    private string _workflowPathInput = "";

    /// <summary>库内脚本槽的延迟读取是否在途（避免 RefreshWorkflows 反复触发引擎编辑槽切换）。</summary>
    private bool _scriptLoadPending;

    [RelayCommand]
    private void ToggleWorkbench()
    {
        if (DetailsOpen && DetailsTab == 0 && WorkbenchTabOpen)
        {
            DetailsOpen = false;
            return;
        }
        ShowPaneTab(0);
        WorkbenchOpen = true;
        RefreshWorkers();
        RefreshWorkflows();
    }

    /// <summary>
    /// 页头 Automation 键 / 左栏入口：打开顶层「自动化任务」页（跨工作区列表 + 新建抽屉）。
    /// 右侧工作台里的旧自动化面板仍保留，作为底层调度工具。
    /// </summary>
    [RelayCommand]
    private void OpenAutomation() => ShowMainPanel(MainPanel.Automation);

    /// <summary>按需建自动化页视图模型并刷新列表；跨工作区，切工作区只刷新不重建。</summary>
    private void EnsureAutomationPage()
    {
        if (AutomationPage is null)
        {
            AutomationPage = new AutomationPageViewModel(
                () =>
                {
                    // 只返回真实工作区；@all / @super 由自动化页按触发方式追加，避免两者出现在同一触发方式下。
                    return Workspaces
                        .Select(w => new AutomationWorkspaceOption(w.Path, w.DisplayName)).ToList();
                },
                () => Cwd,
                CloseAutomationPage,
                ShowToast,
                _ui,
                _scheduler,
                () => _state.AutomationPanel,
                OpenChannelsPage);
        }
        AutomationService.ReloadFromDisk();
        AutomationPage.RefreshCommand.Execute(null);
        RefreshAutomationBadge();
        OnPropertyChanged(nameof(AutomationPage));
    }

    [RelayCommand]
    private void CloseAutomationPage()
    {
        // 页面自己的关闭回调：当前主面板是自动化就回 Conversation，否则只停它的刷新计时器。
        if (CurrentMainPanel == MainPanel.Automation) ShowMainPanel(MainPanel.Conversation);
        else AutomationPage?.ClosePage();
    }

    [RelayCommand]
    private void ToggleAutomationPage() =>
        ShowMainPanel(CurrentMainPanel == MainPanel.Automation ? MainPanel.Conversation : MainPanel.Automation);

    private void RefreshAutomationBadge()
    {
        try { AutomationTaskCount = AutomationService.AllJobs.Count(j => j.Enabled); }
        catch (Exception) { AutomationTaskCount = 0; }
    }

    /// <summary>Ctrl+P：打开快速打开面板（首次创建视图模型）。</summary>
    [RelayCommand]
    private void OpenQuickOpen()
    {
        QuickOpen ??= new QuickOpenViewModel(() => Cwd, OpenFileFromQuickOpen, _ui, _scheduler);
        QuickOpen.Open();
    }

    [RelayCommand]
    private void CloseQuickOpen() => QuickOpen?.Close();

    /// <summary>快速打开选中文件：走与文件树 / 工具行相同的查看器 + 页签落位，并记入最近。</summary>
    private void OpenFileFromQuickOpen(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        QuickOpenService.Touch(Cwd, path);
        FileViewer.Open(path);
        OpenFilesTab();
        DetailsOpen = true;
    }

    [RelayCommand]
    private async Task CreateWorkerAsync()
    {
        if (PrimaryCreateLock)
        {
            AddLog("Worker creation rejected: primary create is locked (setPrimaryCreateLock)", "worker");
            AddAction("Primary create is locked; unlock it before creating a worker", "worker", "Primary create locked");
            return;
        }
        try
        {
            // worker 也是 agent：注入的宿主 MCP 工具要求本工作区服务已绑端口。
            EnsureServicesStarted();
            var item = await _workers.CreateAsync(WorkerDuty, string.IsNullOrWhiteSpace(WorkerLabel) ? null : WorkerLabel,
                null, CreateForceNew);
            // nx 的弹层在创建后清掉标签与「强制新建」，职责与 Agent 留着。
            WorkerLabel = "";
            CreateForceNew = false;
            AddAction($"worker {item.WorkerId} ({item.Duty}) created", "bridge", $"worker {item.WorkerId} created");
            RefreshWorkers();
            SelectedWorker = Workers.FirstOrDefault(w => w.Id == item.WorkerId);
        }
        catch (Exception ex)
        {
            AddLog("Failed to create worker: " + ex.Message, "bridge");
        }
    }

    // ── worker 面板附图（对齐 ChatACP d91a12a：面板粘贴 / 附加图片 → ACP image 块） ──

    /// <summary>
    /// 待发给当前 worker 的图片。
    /// <para>
    /// 只属于这张响应卡：切 worker 时清空（A 的图不能跟着发给 B），发送后清空。
    /// 图片走 ACP <c>image</c> 块直传；回显侧只保留缩略图（全量 base64 只进 prompt）。
    /// </para>
    /// </summary>
    public ObservableCollection<ImageAttachment> WorkerPendingImages { get; } = [];

    public bool HasWorkerPendingImages => WorkerPendingImages.Count > 0;

    /// <summary>附加图片（面板按钮 / 拖入 / 粘贴共用）。</summary>
    [RelayCommand]
    private async Task AttachWorkerImageAsync()
    {
        if (FilePicker is null)
        {
            ShowToast("No file picker available in this environment");
            return;
        }
        try
        {
            var path = await FilePicker().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(path)) AddWorkerImage(path!);
        }
        catch (Exception ex)
        {
            ShowToast("Failed to choose an image: " + ex.Message);
        }
    }

    /// <summary>
    /// 把一张图片加进 worker 草稿。复用主输入栏的读盘 / 缩图 / 上限逻辑
    /// （<see cref="ComposerViewModel.AddImageAttachmentAsync"/> 的同一套规则），只是落到另一个队列。
    /// </summary>
    internal void AddWorkerImage(string path)
    {
        try
        {
            var attachment = Composer.BuildImageAttachment(path);
            if (attachment is null) return;
            if (WorkerPendingImages.Count >= ComposerViewModel.MaxImagesPerMessage)
            {
                AddLog($"Up to {ComposerViewModel.MaxImagesPerMessage} images", "attach");
                return;
            }
            WorkerPendingImages.Add(attachment);
            attachment.BeginLoadThumb();
            NotifyWorkerImages();
        }
        catch (Exception ex)
        {
            AddLog("Failed to attach image: " + ex.Message, "attach");
        }
    }

    /// <summary>拖入 / 粘贴的文件里挑出图片附加（其余仍按 @路径 走主输入栏那条路）。</summary>
    internal int AddWorkerImages(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var path in paths)
        {
            if (!AgentContentPolicy.IsImageExtension(path)) continue;
            var before = WorkerPendingImages.Count;
            AddWorkerImage(path);
            if (WorkerPendingImages.Count > before) added++;
        }
        return added;
    }

    [RelayCommand]
    private void RemoveWorkerImage(ImageAttachment? image)
    {
        if (image is null) return;
        WorkerPendingImages.Remove(image);
        NotifyWorkerImages();
    }

    private void NotifyWorkerImages()
    {
        OnPropertyChanged(nameof(HasWorkerPendingImages));
        OnPropertyChanged(nameof(CanSendWorker));
    }

    /// <summary>
    /// 发送前把待发图片转成 worker 侧的载荷：<c>Data</c>（base64）只给 prompt 用，
    /// <c>DataUrl</c> 记本机路径——回显行据此解码缩略图，不用把全量字节留在 transcript 里。
    /// </summary>
    private IReadOnlyList<WorkerMessageImage> WorkerImagePayload()
    {
        var list = new List<WorkerMessageImage>(WorkerPendingImages.Count);
        foreach (var image in WorkerPendingImages)
        {
            var dataUrl = "";
            try { dataUrl = new Uri(image.FilePath).AbsoluteUri; }
            catch (Exception) { dataUrl = ""; }
            list.Add(new WorkerMessageImage
            {
                MimeType = image.MimeType,
                Data = image.Base64,
                DataUrl = dataUrl.Length > 0 ? dataUrl : null,
            });
        }
        return list;
    }

    /// <summary>worker 回显：记录里的缩略图位（mime + dataUrl）→ 行上的 <see cref="ImageAttachment"/>。</summary>
    private static IReadOnlyList<ImageAttachment> WorkerEchoImages(
        IReadOnlyList<ChatACP.WorkerServer.Core.WorkerMessageImage>? images)
    {
        if (images is not { Count: > 0 }) return [];
        var echo = new List<ImageAttachment>(images.Count);
        foreach (var image in images)
        {
            var path = LocalPathOf(image.DataUrl);
            if (path.Length == 0) continue;
            // base64 留空：回显只需要缩略图与文件名，全量字节由 agent 侧持有。
            var attachment = new ImageAttachment(path, image.MimeType ?? "image/png", "", 0);
            attachment.BeginLoadThumb();
            echo.Add(attachment);
        }
        return echo;
    }

    /// <summary><c>file:///D:/x/y.png</c> → 本地路径；普通绝对路径原样返回。</summary>
    private static string LocalPathOf(string? dataUrl)
    {
        if (string.IsNullOrWhiteSpace(dataUrl)) return "";
        if (dataUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try { return new Uri(dataUrl).LocalPath; }
            catch (Exception) { return ""; }
        }
        return dataUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? "" : dataUrl;
    }
    [RelayCommand]
    private async Task SendWorkerAsync()
    {
        if (SelectedWorker is null) return;
        // 纯图片消息合法（对齐 ChatACP：文本可以为空，只要有图）。
        if (string.IsNullOrWhiteSpace(WorkerPrompt) && WorkerPendingImages.Count == 0) return;
        var id = SelectedWorker.Id;
        var prompt = WorkerPrompt;
        var images = WorkerImagePayload();
        WorkerPrompt = "";
        if (images.Count > 0)
        {
            WorkerPendingImages.Clear();
            NotifyWorkerImages();
        }
        // 响应卡的历史独立于主 Chat：↑ 只在这张卡里翻它自己的回合。
        if (prompt.Length > 0) WorkerInputHistory.Remember(prompt);
        try
        {
            _ = Task.Run(async () =>
            {
                var result = await _workers.SendAsync(id, prompt, WorkerNotifyMode.Primary, default,
                    workflowTurn: false, images: images).ConfigureAwait(false);
                var ok = result["ok"] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
                var queued = result["queued"] is JsonValue qv && qv.TryGetValue<bool>(out var qf) && qf;
                Post(() => AddLog(queued
                    ? $"worker {id} is busy with a workflow step; this message joins that step's next turn"
                    : ok
                        ? $"worker {id} turn completed"
                        : $"worker {id} turn failed: " + (Json.StrOf(result, "message") ?? "unknown"), "bridge"));
            });
            AddAction(images.Count > 0
                    ? $"Delivered to worker {id} ({images.Count} images; completion arrives as a notification, visible in the panel/log)"
                    : $"Delivered to worker {id} (completion arrives as a notification, visible in the panel/log)",
                "bridge", $"Delivered to worker {id}");
        }
        catch (Exception ex)
        {
            AddAction("Send failed: " + ex.Message, "bridge", "Send failed: " + Truncate(ex.Message, 40));
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorker))]
    private async Task StopWorkerAsync()
    {
        if (SelectedWorker is null) return;
        var id = SelectedWorker.Id;
        await _workers.StopAsync(id, true).ConfigureAwait(true);
        AddAction($"worker {id} stopped", "bridge", $"worker {id} stopped");
        RefreshWorkers();
    }

    private bool HasSelectedWorker() => SelectedWorker is not null;

    /// <summary>左导航搜索框的判定：大小写不敏感的子串匹配，任一字段命中即算命中。</summary>
    private static bool FilterHit(string filter, params string?[] fields)
    {
        foreach (var field in fields)
        {
            if (!string.IsNullOrEmpty(field) && field.Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>左导航搜索框（nx `.search-row`）：同一个词同时过滤 worker 与 workflow 两个列表。</summary>
    [ObservableProperty]
    private string _workerFilter = "";

    partial void OnWorkerFilterChanged(string value)
    {
        RefreshWorkers();
        RefreshWorkflows();
    }

    /// <summary>左导航收起态（nx `.workers-app.is-nav-collapsed`）：收起后只剩 56px 窄轨。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkbenchNavRailShown))]
    private bool _workbenchNavCollapsed;

    /// <summary>
    /// 右栏窄时工作台导航自动收成 rail：details &lt; 640 时检查器只剩不到 200 宽，头部与输入卡都被剪。
    /// 与用户的收起偏好分开存，窗口变宽后自动还原。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkbenchNavRailShown))]
    private bool _workbenchNavAutoCollapsed;

    /// <summary>实际显示的形态：手动收起或自动收起任一成立就只画 56px 窄轨。</summary>
    public bool WorkbenchNavRailShown => WorkbenchNavCollapsed || WorkbenchNavAutoCollapsed;

    [RelayCommand]
    private void ToggleWorkbenchNav() => WorkbenchNavCollapsed = !WorkbenchNavCollapsed;

    /// <summary>
    /// 右栏主视图模式（nx 的 <c>setMainMode("editor")</c>）：选 worker 显示它的会话流，
    /// 选 workflow 显示脚本编辑器；两者不再上下堆叠。
    /// </summary>
    [ObservableProperty]
    private bool _workflowMainMode;

    public bool WorkerViewVisible => !WorkflowMainMode;

    partial void OnWorkflowMainModeChanged(bool value) => OnPropertyChanged(nameof(WorkerViewVisible));

    [RelayCommand]
    private void SelectWorker(WorkerRow? row)
    {
        WorkflowMainMode = false;
        SelectedWorker = row;
    }

    [RelayCommand]
    private void SelectWorkflow(WorkflowRow? row)
    {
        WorkflowMainMode = true;
        SelectedWorkflow = row;
    }

    /// <summary>VPN 状态一行（决策 §11-10 的 vpn 块 + mihomo 进程状态，由 <see cref="VpnService"/> 提供）。</summary>
    public string VpnStatusText => _vpn.StatusText;

    /// <summary>
    /// workflow 运行态视图（nx `.wf-status-chip` / `.wf-phase-pill` / `.wf-step-badge` /
    /// `.wf-log` / `.wf-result-box`）：直接读 <see cref="WorkflowRunner.Run"/> 的克隆，
    /// 因此面板显示的是引擎真实状态，不做本地推断。
    /// </summary>
    public ObservableCollection<WorkflowStepRow> WorkflowSteps { get; } = [];

    public ObservableCollection<WorkflowEventRow> WorkflowEvents { get; } = [];

    [ObservableProperty]
    private bool _hasWorkflowRun;

    [ObservableProperty]
    private bool _hasWorkflowSteps;

    [ObservableProperty]
    private bool _hasWorkflowEvents;

    [ObservableProperty]
    private bool _hasWorkflowResult;

    [ObservableProperty]
    private bool _hasPhase;

    [ObservableProperty]
    private bool _isRunRunning;

    [ObservableProperty]
    private bool _isRunPaused;

    [ObservableProperty]
    private bool _isRunDone;

    [ObservableProperty]
    private bool _isRunError;

    [ObservableProperty]
    private string _runStatusText = "";

    [ObservableProperty]
    private string _phaseText = "";

    [ObservableProperty]
    private string _workflowResultText = "";

    /// <summary>暂停时按钮变「恢复」（nx `.wf-run-btn.is-resume` 的文案侧）。</summary>
    public string RunButtonText => IsRunPaused ? "Resume" : "Run";

    partial void OnIsRunPausedChanged(bool value) => OnPropertyChanged(nameof(RunButtonText));

    /// <summary>编辑器左侧行号槽（`.wf-gutter`）。</summary>
    public string ScriptGutterText
    {
        get
        {
            var lines = WorkflowScriptText.Length == 0 ? 1 : WorkflowScriptText.Split('\n').Length;
            var sb = new StringBuilder();
            for (var i = 1; i <= lines; i++)
            {
                if (i > 1) sb.Append('\n');
                sb.Append(i);
            }
            return sb.ToString();
        }
    }

    partial void OnWorkflowScriptTextChanged(string value) => OnPropertyChanged(nameof(ScriptGutterText));

    private void RefreshWorkflowRun()
    {
        WorkflowSteps.Clear();
        WorkflowEvents.Clear();
        var engineId = SelectedWorkflow?.EngineId;
        var run = string.IsNullOrEmpty(engineId) ? null : _workflows.Run(engineId!);
        HasWorkflowRun = run is not null;
        if (run is null)
        {
            RunStatusText = "";
            PhaseText = "";
            WorkflowResultText = "";
            HasPhase = false;
            HasWorkflowSteps = false;
            HasWorkflowEvents = false;
            HasWorkflowResult = false;
            IsRunRunning = false;
            IsRunPaused = false;
            IsRunDone = false;
            IsRunError = false;
            return;
        }

        var status = run.Status ?? "";
        RunStatusText = status switch
        {
            "running" => "Running",
            "paused" => "Paused",
            "done" => "Completed",
            "error" => "Failed",
            "stopped" => "Stopped",
            "" => "Unknown",
            _ => status,
        };
        IsRunRunning = status == "running";
        IsRunPaused = status == "paused";
        IsRunDone = status == "done";
        IsRunError = status == "error";

        PhaseText = run.CurrentPhase ?? "";
        HasPhase = PhaseText.Length > 0;

        foreach (var step in run.Steps) WorkflowSteps.Add(new WorkflowStepRow(step.Id, step.Duty, step.Status));
        HasWorkflowSteps = WorkflowSteps.Count > 0;

        foreach (var record in run.Events.TakeLast(200)) WorkflowEvents.Add(new WorkflowEventRow(FormatWorkflowEvent(record)));
        HasWorkflowEvents = WorkflowEvents.Count > 0;

        WorkflowResultText = run.Result switch
        {
            null => "",
            string s => Truncate(s, 600),
            _ => Truncate(run.Result.ToString() ?? "", 600),
        };
        HasWorkflowResult = WorkflowResultText.Length > 0;
    }

    private static string FormatWorkflowEvent(ChatACP.WorkerServer.Core.WorkflowEventRecord record)
    {
        var stamp = record.At > 0
            ? (record.At > 1_000_000_000_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(record.At)
                : DateTimeOffset.FromUnixTimeSeconds(record.At)).ToLocalTime().ToString("HH:mm:ss")
            : "";
        var kind = string.IsNullOrEmpty(record.Kind) ? "" : record.Kind + " ";
        return (stamp.Length > 0 ? stamp + " " : "") + kind + record.Message;
    }

    /// <summary>duty 药丸的选中态跟随 <see cref="WorkerDuty"/>（`.duty-pill.selected`）。</summary>
    private void RefreshDutyPills()
    {
        foreach (var pill in DutyOptions) pill.IsSelected = pill.Id == WorkerDuty;
    }

    partial void OnWorkerDutyChanged(string value)
    {
        RefreshDutyPills();
        OnPropertyChanged(nameof(DutyHintText));
    }

    [RelayCommand]
    private void PickDuty(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id)) WorkerDuty = id;
    }

    /// <summary>弹层里 duty 药丸下方那行 `.field-hint`（nx：`summary` + 复用说明）。</summary>
    public string DutyHintText => DutyOptions.FirstOrDefault(p => p.IsSelected)?.Hint ?? "";

    [RelayCommand]
    private void ToggleCreateWorker() => IsCreateWorkerOpen = !IsCreateWorkerOpen;

    [RelayCommand]
    private void CloseCreateWorker() => IsCreateWorkerOpen = false;

    /// <summary>弹层的「创建」（nx `.btn-create`）：先收弹层，再走 <see cref="CreateWorkerAsync"/> 同一条路径。</summary>
    [RelayCommand]
    private async Task ConfirmCreateWorkerAsync()
    {
        IsCreateWorkerOpen = false;
        await CreateWorkerAsync();
    }

    [RelayCommand]
    private void RefreshWorkers()
    {
        RefreshDutyPills();
        // 进程总览由 ProcessBudget 自己计数：primary 与所有工作区的 worker 都按租约统计。
        var selectedId = SelectedWorker?.Id;
        var all = _workers.List().ToList();
        _workerTotal = all.Count;
        var filter = WorkerFilter.Trim();
        Workers.Clear();
        foreach (var item in all)
        {
            if (filter.Length > 0 &&
                !FilterHit(filter, item.WorkerId, item.Label, item.Duty, item.Status, item.ModelId, item.Pid?.ToString()))
            {
                continue;
            }
            Workers.Add(new WorkerRow(item));
        }
        if (selectedId is not null) SelectedWorker = Workers.FirstOrDefault(w => w.Id == selectedId);

        RebuildSpectators();
        OnPropertyChanged(nameof(WorkerSummaryText));
        OnPropertyChanged(nameof(WorkerSectionCount));
        OnPropertyChanged(nameof(HasWorkers));
        OnPropertyChanged(nameof(WorkerEmptyText));
        OnPropertyChanged(nameof(McpRunning));
        OnPropertyChanged(nameof(McpRefreshTip));
        // reviewer 载体出现 / 回收后，Active 目标的「无载体」提示要跟着变（目标本身不建服务）。
        if (_state.ReviewLoop is { Goal: { Status: ReviewGoalStatus.Active } } reviewLoop)
            ProjectReviewGoal(_state, reviewLoop.Snapshot());
        RefreshWorkerSessionTabs();
        RefreshWorkerTranscript();
        RebuildSnapshot();
    }

    /// <summary>
    /// 重建「旁观」列表：worker 槽位的旁观条目 + 主会话子代理的时间线会话（C1）。
    /// 条目 id 稳定（<c>spec_</c> + 工具行 id），选中态按 id 还原；只读、不计入 worker 上限。
    /// </summary>
    private void RebuildSpectators()
    {
        var selectedId = SelectedSpectatorId;
        var rows = new List<SpectatorRow>();
        foreach (var spectator in _workers.Spectators()) rows.Add(new SpectatorRow(spectator));
        foreach (var spectator in PrimarySpectatorSnapshots()) rows.Add(new SpectatorRow(spectator, canDismiss: true));
        Spectators.Clear();
        foreach (var row in rows)
        {
            row.IsSelected = selectedId is { Length: > 0 } && string.Equals(row.Id, selectedId, StringComparison.Ordinal);
            Spectators.Add(row);
        }
        if (selectedId is { Length: > 0 } && SelectedSpectator is null) SelectedSpectatorId = null;
        OnPropertyChanged(nameof(HasSpectators));
        OnPropertyChanged(nameof(SpectatorSectionCount));
        OnPropertyChanged(nameof(SelectedSpectator));
        OnPropertyChanged(nameof(SpectatorHeadLabel));
        OnPropertyChanged(nameof(SpectatorHeadMeta));
        OnPropertyChanged(nameof(SpectatorHeadVisible));
    }

    /// <summary>主会话（当前工作区）里子代理的旁观快照；与 worker 槽位旁观合并在同一个列表里。</summary>
    private IEnumerable<SubagentSpectatorUi> PrimarySpectatorSnapshots()
    {
        if (_activeSession is not { } session) yield break;
        foreach (var entry in session.SubagentSpectators.Values)
        {
            // 手动移除过的条目在内容变化（revision 前进）后重新出现，与 ChatACP 的 upsert 同口径。
            if (_dismissedSpectators.TryGetValue(entry.ToolLineId, out var dismissedAt)
                && dismissedAt == entry.Model.Revision)
            {
                continue;
            }
            yield return entry.Snapshot();
        }
    }

    /// <summary>
    /// 子代理时间线变化 → 合并成 ≤100 ms 一次的工作台刷新（子会话的流按分片到达）。
    /// 只刷新当前工作区的视图；后台工作区切回来时由 RefreshWorkers 重建。
    /// </summary>
    private void ScheduleSpectatorRefresh(SessionRuntime runtime)
    {
        if (!ReferenceEquals(runtime, _activeSession)) return;
        if (_spectatorRefreshPending) return;
        _spectatorRefreshPending = true;
        var now = Environment.TickCount64;
        var wait = _spectatorRefreshDueAt - now;
        _spectatorRefreshDueAt = now + 100;
        if (wait <= 0)
        {
            Post(() =>
            {
                _spectatorRefreshPending = false;
                RefreshWorkers();
            });
            return;
        }
        _ = Task.Delay((int)wait).ContinueWith(_ => Post(() =>
        {
            _spectatorRefreshPending = false;
            RefreshWorkers();
        }), TaskScheduler.Default);
    }

    /// <summary>主会话流里点子代理行：打开工作台并切到它的旁观会话（ChatACP <c>openSubagent</c> 同一路径）。</summary>
    internal void OpenWorkbenchSpectator(ToolRow row)
    {
        var id = "spec_" + row.CallId;
        if (!Spectators.Any(s => string.Equals(s.Id, id, StringComparison.Ordinal))) RefreshWorkers();
        var target = Spectators.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        if (target is null) return;
        // 工作台是懒加载页：四个开关一起置，模板才会展开。
        DetailsOpen = true;
        DetailsPickerOpen = false;
        DetailsTab = 0;
        WorkbenchTabOpen = true;
        SelectSpectator(target);
    }

}
