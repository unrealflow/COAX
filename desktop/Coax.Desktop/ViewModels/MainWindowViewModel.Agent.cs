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
using Coax.Acp.Leader;
using Coax.Desktop.Messages;
using Coax.Desktop.Services;
using Coax.Desktop.Services.MasterWorker;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ───────────────────── agent（页头的下拉） ─────────────────────

    /// <summary>`--mock` / `--agent-path` 合成项的 id：把「跑什么」钉在单个可执行文件上。</summary>
    private const string LocalAgentId = "__local";

    /// <summary>
    /// 页头 AGENT 下拉是否有候选。nx 的 `select#agentSelect` 只在
    /// `agents.length===0 &amp;&amp; presets.length===0` 时 disabled（没有可选项才禁用，
    /// 与是否在跑回合无关），这里照同一条判据。
    /// </summary>
    public bool HasAgents => AgentOptions.Count > 0;

    [ObservableProperty]
    private AgentPreset? _selectedAgent;

    /// <summary>装载候选期间的抑制位：构造期设初值不该触发一次重启。</summary>
    private bool _agentInit;

    /// <summary>
    /// 当前会话所用的 agent 预设（空工作区为待启动时的选中项）。视图重新绑定下拉时，
    /// SelectedAgent 会被同一项再选一次 —— 那不是用户切换，不能重启会话。
    /// </summary>
    private AgentPreset? _sessionAgent;

    /// <summary>
    /// 切换 agent 客户端即整会话重启：不同 agent 的参数面、模型集与能力声明都不同，
    /// 沿用旧会话只会留下半截状态（与 ChatACP 侧 select 同一处理）。
    /// 回合进行中下拉是禁用的（对齐 nx `select#agentSelect` 的 disabled），这里不必再判 IsBusy。
    /// </summary>
    partial void OnSelectedAgentChanged(AgentPreset? value)
    {
        if (_agentInit || value is null) return;
        AgentText = value.DisplayName;
        // 切工作区 / 重建面板会让 ComboBox 把当前项重新选一遍：与在跑的会话同一个 agent，
        // 只同步显示文本，不重启（否则点一次工作区或会话就多出一个新会话）。
        if (ReferenceEquals(value, _sessionAgent) ||
            (value.Id is { Length: > 0 } id &&
             string.Equals(id, _sessionAgent?.Id, StringComparison.Ordinal)))
        {
            return;
        }
        _sessionAgent = value;
        AddLog($"切换 agent → {value.DisplayName}（{value.Command}）", "agent");
        ShowToast($"Agent switched to {value.DisplayName}; restarting the session");
        _ = RestartAsync(null);
    }

    /// <summary>
    /// 建页头 AGENT 下拉的候选与初值：候选来自与 ChatACP 同一份 `agents.json`，
    /// 初值按 `--agent &lt;id&gt;` → 本地覆盖 → `defaultAgent` → 首项的顺序定。
    /// `--mock` / `--agent-path` 把启动目标钉在单个可执行文件上（零额度回归与替身运行的入口），
    /// 它命中时作为列表首项，字段显示的仍是真正在跑的那个可执行文件。
    /// </summary>
    private void InitAgents()
    {
        var presets = AgentCatalog.Load(out var defaultId);

        // 本地覆盖项（--agent-path / --mock）：命令即完整 exe 路径，参数面仍按 grok 系拼。
        var localPath = Program.AgentPath;
        if (localPath is null && Program.UseMockAgent) localPath = Program.ResolveMockAgent();
        var local = localPath is null
            ? null
            : new AgentPreset(LocalAgentId, Path.GetFileNameWithoutExtension(localPath), localPath,
                [], new Dictionary<string, string>(), []);

        var active = presets.FirstOrDefault(p => string.Equals(p.Id, Program.AgentId, StringComparison.Ordinal))
                     ?? local
                     ?? presets.FirstOrDefault(p => string.Equals(p.Id, defaultId, StringComparison.Ordinal))
                     ?? presets.FirstOrDefault();

        _agentInit = true;
        AgentOptions.Clear();
        if (local is not null && ReferenceEquals(active, local)) AgentOptions.Add(local);
        foreach (var p in presets) AgentOptions.Add(p);
        SelectedAgent = active;
        _sessionAgent = active;
        AgentText = active?.DisplayName ?? "No agent preset";
        _agentInit = false;
        OnPropertyChanged(nameof(HasAgents));

        if (active is null)
        {
            AddLog($"未读到 agent 预设（{_agentsConfig.FilePath}）：页头 AGENT 下拉为空", "agent");
        }
    }

    /// <summary>
    /// 把页头 AGENT 下拉同步到某条会话实际使用的预设。切换会话时只改显示，不触发重启；
    /// 预设不在候选表里时只更新文字与 <c>_sessionAgent</c>，避免 ComboBox 选中一个不存在的项。
    /// </summary>
    private void SyncSessionAgent(SessionRuntime runtime)
    {
        if (runtime.AgentPreset is not { } preset) return;
        var option = AgentOptions.FirstOrDefault(a =>
            ReferenceEquals(a, preset) || string.Equals(a.Id, preset.Id, StringComparison.Ordinal));
        _agentInit = true;
        try
        {
            if (option is not null) SelectedAgent = option;
        }
        finally
        {
            _agentInit = false;
        }
        _sessionAgent = option ?? preset;
        if (option is not null || ReferenceEquals(SelectedAgent, preset))
            AgentText = (_sessionAgent ?? preset).DisplayName;
        else if (!string.Equals(AgentText, preset.DisplayName, StringComparison.Ordinal))
            AgentText = preset.DisplayName;
    }

    public string ChangeTitle => Changes.Count == 0
        ? "No pending changes"
        : $"{Changes.Count(e => e.IsPending)} files pending review ({Changes.Count} total)";

    public bool HasChanges => Changes.Count > 0;

    /// <summary>Goal/Plan 胶囊是否出现：有计划条目、有真实复核目标，或有编排状态（空 transcript 也能打开面板）。</summary>
    public bool HasPlan => PlanEntries.Count > 0 || HasGoal || HasOrchestratorPanel;

    /// <summary>Goal / Plan 浮层的计划分区与分隔线是否出现。</summary>
    public bool HasPlanEntries => PlanEntries.Count > 0;

    /// <summary>编排状态的唯一快照（Goal/Plan 面板的「编排状态」分区；不再是会话流行）。</summary>
    public OrchestratorPanelViewModel? OrchestratorPanel => _state.OrchestratorCard;

    public bool HasOrchestratorPanel => OrchestratorPanel is not null;

    /// <summary>折叠胶囊上的编排进度段（完成数 / 总数）。</summary>
    public string OrchestratorPillText => OrchestratorPanel?.PillText ?? "";

    /// <summary>面板 / 胶囊的派生属性一起刷新（快照替换、规划期状态、工作区切换都走这里）。</summary>
    private void NotifyOrchestratorPanel()
    {
        OnPropertyChanged(nameof(OrchestratorPanel));
        OnPropertyChanged(nameof(HasOrchestratorPanel));
        OnPropertyChanged(nameof(OrchestratorPillText));
        OnPropertyChanged(nameof(HasPlan));
        // 浮层标题按「Goal / Plan / 编排」三项的组合拼：编排卡出现或消失时已打开的浮层也要换标题。
        OnPropertyChanged(nameof(GoalPanelTitle));
    }

    /// <summary>
    /// 当前工作区的复核回路快照：Goal 浮层与胶囊的数据源。工作区自己的服务写自己那份，
    /// 切工作区直接读它恢复投影，不按需建服务。
    /// </summary>
    private ReviewLoopState? ReviewLoopSnapshot => _state.ReviewLoopSnapshot;

    /// <summary>真实复核目标（用户消息或编排助手目标）；null = 未设置。</summary>
    public ReviewGoal? ReviewGoal => ReviewLoopSnapshot?.Goal;

    public bool HasGoal => ReviewGoal is not null;

    /// <summary>
    /// 目标正文（验收基准）。胶囊与浮层 Goal 行都显示它；此前按「计划首条」推导，
    /// 用户气泡上设了 Goal 浮层也看不到（V3.8 修正）。
    /// </summary>
    public string GoalText => ReviewGoal?.Text ?? "";

    public ReviewGoalStatus GoalStatus => ReviewGoal?.Status ?? ReviewGoalStatus.None;

    public bool GoalStateActive => GoalStatus == ReviewGoalStatus.Active;

    public bool GoalStatePaused => GoalStatus == ReviewGoalStatus.Paused;

    public bool GoalStateDone => GoalStatus == ReviewGoalStatus.Done;

    public bool GoalStateCancelled => GoalStatus == ReviewGoalStatus.Cancelled;

    /// <summary>状态丸文案（对齐 ChatACP goalStateLabel）。</summary>
    public string GoalStateLabel => ReviewGoalText.StateLabel(GoalStatus);

    /// <summary>编排（助手）建立的目标带「助手」徽标；用户气泡上的目标不显示来源。</summary>
    public bool ShowGoalOrigin => ReviewGoal is { MessageId: null };

    public string GoalOriginLabel => "Assistant";

    /// <summary>浮层标题（对齐 ChatACP title）：Goal 与 Plan 都在时并列，只有其一时只写那一项。</summary>
    public string GoalPanelTitle => HasGoal
        ? HasPlanEntries || HasOrchestratorPanel ? "Current Goal / Plan" : "Current Goal"
        : HasPlanEntries ? "Current Plan / TODO" : HasOrchestratorPanel ? "Orchestration" : "Goal / Plan";

    /// <summary>浮层 Goal 行的提示：paused 与 active 无载体时说明原因与下一步。</summary>
    public string GoalPanelHint => ReviewLoopSnapshot is { } snapshot
        ? GoalHintFor(snapshot) ?? ""
        : "";

    public bool ShowGoalPanelHint => GoalPanelHint.Length > 0;

    public string GoalPanelTip => ReviewGoalText.Tip(GoalStatus);

    /// <summary>未设置目标且没有计划时的空态说明。</summary>
    public bool ShowGoalEmpty => !HasGoal && !HasPlanEntries;

    /// <summary>浮层 Goal 行点击：按 ChatACP 的四态点击矩阵切换目标（与气泡 Goal 键同一入口）。</summary>
    [RelayCommand]
    private void ToggleDisplayedGoal()
    {
        if (ReviewGoal is not { } goal) return;
        ReviewLoop.SetGoal(goal.MessageId, goal.Text);
    }

    /// <summary>Goal/Plan 胶囊与浮层的派生属性一起刷新（回路快照、计划条目、工作区切换都走这里）。</summary>
    private void NotifyGoalChanged()
    {
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(HasPlanEntries));
        OnPropertyChanged(nameof(ReviewGoal));
        OnPropertyChanged(nameof(HasGoal));
        OnPropertyChanged(nameof(GoalText));
        OnPropertyChanged(nameof(GoalStatus));
        OnPropertyChanged(nameof(GoalStateActive));
        OnPropertyChanged(nameof(GoalStatePaused));
        OnPropertyChanged(nameof(GoalStateDone));
        OnPropertyChanged(nameof(GoalStateCancelled));
        OnPropertyChanged(nameof(GoalStateLabel));
        OnPropertyChanged(nameof(ShowGoalOrigin));
        OnPropertyChanged(nameof(GoalOriginLabel));
        OnPropertyChanged(nameof(GoalPanelTitle));
        OnPropertyChanged(nameof(GoalPanelHint));
        OnPropertyChanged(nameof(ShowGoalPanelHint));
        OnPropertyChanged(nameof(GoalPanelTip));
        OnPropertyChanged(nameof(ShowGoalEmpty));
    }

    /// <summary>Goal / Plan 浮层是否展开（点胶囊切换）。</summary>
    [ObservableProperty]
    private bool _goalOpen;

    /// <summary>
    /// 取证探针入口（<c>COAX_PROBE_ORC=1</c>）：把一份编排快照挂到 Goal/Plan 面板并展开浮层，
    /// 用来在真实宿主里核对 DataTemplate 与步骤行几何。产品路径不调用。
    /// </summary>
    internal void ShowOrchestratorPanelForProbe(OrchestratorPanelViewModel card)
    {
        _state.OrchestratorCard = card;
        NotifyOrchestratorPanel();
        GoalOpen = true;
    }

    /// <summary>
    /// 取证探针入口：把快照投给任意工作区的卡（后台推送路径）。
    /// 用来断言「后台工作区的卡也会应用新快照」，产品路径不调用。
    /// </summary>
    internal void ProbeApplyOrchestratorState(WorkspaceState state, OrchestratorRunState snapshot)
        => ApplyOrchestratorState(state, snapshot);

    /// <summary>
    /// 取证探针入口：造一个只带编排卡的工作区，服务实例复用当前工作区（探针不碰它们），
    /// 用来覆盖 F-ORC-12 的后台推送路径。产品路径不调用。
    /// </summary>
    internal WorkspaceState ProbeCreateBackgroundWorkspace(string id, OrchestratorPanelViewModel card) => new()
    {
        Cwd = _state.Cwd,
        WorkspaceId = id,
        Automation = _state.Automation,
        Vpn = _state.Vpn,
        FileTree = _state.FileTree,
        FileViewer = _state.FileViewer,
        SourceControl = _state.SourceControl,
        VpnPanel = _state.VpnPanel,
        AutomationPanel = _state.AutomationPanel,
        OrchestratorCard = card,
    };

    /// <summary>取证探针入口：确保指定工作区的运行时（复核回路按它自己的 worker 池建）。</summary>
    internal WorkspaceRuntime ProbeEnsureRuntime(WorkspaceState state)
        => state.Runtime ?? BuildRuntime(state);

    /// <summary>取证探针入口：按指定工作区建复核回路（断言不串用当前工作区的 worker 池）。</summary>
    internal ReviewLoopService ProbeCreateReviewLoop(WorkspaceState state) => CreateReviewLoop(state);

    /// <summary>取证探针入口：当前工作区的 worker 池（用于断言两边的实例不同）。</summary>
    internal WorkerPool ProbeCurrentWorkers => _workers;

    partial void OnPlanEntriesChanged(ObservableCollection<PlanEntryViewModel> value) => NotifyGoalChanged();

    /// <summary>V3.7：Goal 行点击即开关；会话流里的同序计划条目一起切换（气泡同步灰化）。</summary>
    [RelayCommand]
    private void ToggleGoalEntry(PlanEntryViewModel? entry)
    {
        if (entry is null) return;
        entry.ToggleCancelled();
        var index = PlanEntries.IndexOf(entry);
        if (index >= 0 && CurrentRows.LastOrDefault(r => r is PlanRow) is PlanRow plan &&
            index < plan.Entries.Count && !ReferenceEquals(plan.Entries[index], entry))
        {
            plan.Entries[index].ToggleCancelled();
        }
        NotifyGoalChanged();
    }

    /// <summary>是否任一模态浮层打开（遮罩可见性）。details 页签是常驻面板，不算模态层。</summary>
    public bool AnyOverlayOpen =>
        PaletteOpen || HistoryOpen || SettingsOpen || DiffOpen || AgentConfigOpen || ShortcutsOpen || ThemeMenuOpen
        || ToolOutputOpen || TurnHistoryOpen;

    /// <summary>
    /// 覆盖层宿主是否接收指针输入：模态浮层与两枚非模态锚定弹层（新建 Worker / worker 头 ⋮）都算。
    /// 弹层挂在 OverlayHost 里，宿主 IsHitTestVisible=false 时子元素可见但点不到；
    /// 遮罩仍只看 <see cref="AnyOverlayOpen"/>，弹层打开不压暗主界面。
    /// </summary>
    public bool OverlayHostInteractive => AnyOverlayOpen || IsCreateWorkerOpen || IsWorkerMenuOpen || LeaderPanelOpen;

    private void NotifyOverlayState()
    {
        OnPropertyChanged(nameof(AnyOverlayOpen));
        OnPropertyChanged(nameof(OverlayHostInteractive));
    }

    /// <summary>状态胶囊档位开关（nx `.status-pill[data-state]`）：running / error，其余按就绪渲染。</summary>
    public bool StatusRunning => StatusState == "running";

    public bool StatusError => StatusState == "error";

    partial void OnStatusStateChanged(string value)
    {
        OnPropertyChanged(nameof(StatusRunning));
        OnPropertyChanged(nameof(StatusError));
    }

    private long _workerTurnTokens;

    /// <summary>
    /// 工作台输入栏那颗 ContextDonut（nx `WorkersApp.tsx` 的 `.toolbar-right`）：这个 worker
    /// 焦点会话本回合已用上下文占其模型窗口的百分比，口径与主输入栏完全一致。
    /// </summary>
    public double WorkerDonutPercent
    {
        get
        {
            if (_workerTurnTokens <= 0) return 0;
            return ContextBudget.Percent(_workerTurnTokens, WorkerContextWindowTokens());
        }
    }

    public bool WorkerDonutOk => WorkerDonutPercent is > 0 and <= 70;

    public bool WorkerDonutWarn => WorkerDonutPercent is > 70 and <= 90;

    public bool WorkerDonutError => WorkerDonutPercent > 90;

    public string WorkerDonutTitle => _workerTurnTokens <= 0
        ? "Context usage: no usage yet this turn for this worker session"
        : $"Context: {_workerTurnTokens:N0} / {WorkerContextWindowTokens():N0} tokens this turn ({WorkerDonutPercent:0}%)";

    public object? WorkerDonutArc => UiShapes.DonutArc(WorkerDonutPercent);

    /// <summary>
    /// worker 焦点会话的分母：优先该 worker 当前模型在 catalog 里声明的窗口
    /// （<c>_meta.contextWindows</c> 最大值 / <c>totalContextTokens</c>），否则回落缺省 250000。
    /// 与主会话同一口径（<see cref="ContextBudget.ResolveWindow"/>）。
    /// </summary>
    private int WorkerContextWindowTokens()
    {
        var info = WorkerModelInfo();
        return ContextBudget.ResolveWindow(null, ContextBudget.ModelWindow(info?.ContextWindows, info?.TotalContextTokens));
    }

    /// <summary>worker 焦点会话的用量变化时刷新环（值相同不重复通知）。</summary>
    private void SetWorkerTurnTokens(long tokens)
    {
        if (_workerTurnTokens == tokens) return;
        _workerTurnTokens = tokens;
        OnPropertyChanged(nameof(WorkerDonutPercent));
        OnPropertyChanged(nameof(WorkerDonutOk));
        OnPropertyChanged(nameof(WorkerDonutWarn));
        OnPropertyChanged(nameof(WorkerDonutError));
        OnPropertyChanged(nameof(WorkerDonutTitle));
        OnPropertyChanged(nameof(WorkerDonutArc));
    }

    /// <summary>用量条填充宽：未知额度 = 满轨 + 35% 不透明度（nx `[data-pct=unknown]`）。</summary>
    public double InsUsageFillWidth => InsUsageTrackWidth <= 1
        ? 0
        : InsUsageUnknown
            ? InsUsageTrackWidth
            : Math.Clamp(InsUsageTrackWidth * QuotaPercent / 100.0, 0, InsUsageTrackWidth);

    [ObservableProperty]
    private bool _paletteOpen;

    [ObservableProperty]
    private string _paletteQuery = "";

    [ObservableProperty]
    private bool _historyOpen;

    [ObservableProperty]
    private bool _inspectorOpen;

    [ObservableProperty]
    private bool _settingsOpen;

    [ObservableProperty]
    private bool _diffOpen;

    [ObservableProperty]
    private string _diffTitle = "";

    [ObservableProperty]
    private bool _themeMenuOpen;

    [ObservableProperty]
    private bool _approvalAskMode;

    [ObservableProperty]
    private bool _autoContinueEnabled;

    [ObservableProperty]
    private bool _writeGuardEnabled = true;

    [ObservableProperty]
    private string _reverseRequestText = "";

    /// <summary>视图订阅：请求滚动到底部。</summary>
    /// <summary>用户主动跳到底（点浮标 / 发送消息后）：视图执行一次追帧滚动。</summary>
    public event Action? ScrollRequested;

    /// <summary>
    /// 活动会话视图已换（切标签或切工作区）：宿主据此清掉上一条会话的文本选区，并按目标会话的
    /// AtBottom / ScrollOffset 恢复会话流滚动位置。参数是换上的那条会话（空工作区为 null）。
    /// </summary>
    public event Action<SessionRuntime?>? SessionViewChanged;

    /// <summary>当前活动会话的运行时（宿主恢复滚动位置 / 探针用）。</summary>
    internal SessionRuntime? ActiveSessionRuntime => _activeSession;

    /// <summary>当前工作区是否已经建过运行时（探针：切进空工作区不应顺手把运行时建起来）。</summary>
    internal bool ProbeRuntimeBuilt => _state.Runtime is not null;

    /// <summary>当前工作区 id（宿主判定一条 agent 终端记录是否属于眼前这块工作区）。</summary>
    internal string WorkspaceId => _workspaceId;

    /// <summary>流式追加后的「跟到底」请求：只在用户仍停在底部时生效（ChatACP 的 following 态）。</summary>
    public event Action? FollowRequested;

    /// <summary>
    /// 新尾行（新气泡 / 工具卡 / 计划卡）到达：视图按 12 帧门槛追底。
    /// 与 <see cref="FollowRequested"/>（流式分片，2 帧）分开，因为虚拟化面板新行的高度
    /// 比触发信号晚几帧才进 <c>Extent</c>（ChatACP <c>TAIL_FOLLOW_CHASE_FRAMES</c>）。
    /// </summary>
    public event Action? NewTailRequested;

    private int _followQueued;
    private int _tailQueued;

    /// <summary>
    /// 流式追加 / 工具更新的跟随请求：同一拍内的多次合并成一次。
    /// 每个分片都直接抛事件会让宿主为每一片排一次滚动回调（含布局），流式输出时这是主要的 UI 线程开销。
    /// </summary>
    private void RequestFollow(SessionRuntime? runtime = null)
    {
        var target = runtime ?? _activeSession;
        if (!IsTargetActive(target) || IsTargetReplaying(target)) return;
        if (Interlocked.Exchange(ref _followQueued, 1) != 0) return;
        _ui.Post(() =>
        {
            Volatile.Write(ref _followQueued, 0);
            if (!IsTargetActive(target) || IsTargetReplaying(target)) return;
            FollowRequested?.Invoke();
        }, UiDispatchPriority.Background);
    }

    /// <summary>新尾行请求：与流式请求同拍合并，但走 12 帧收敛（见 <see cref="NewTailRequested"/>）。</summary>
    private void RequestNewTail(SessionRuntime? runtime = null)
    {
        var target = runtime ?? _activeSession;
        if (!IsTargetActive(target) || IsTargetReplaying(target)) return;
        if (Interlocked.Exchange(ref _tailQueued, 1) != 0) return;
        _ui.Post(() =>
        {
            Volatile.Write(ref _tailQueued, 0);
            if (!IsTargetActive(target) || IsTargetReplaying(target)) return;
            NewTailRequested?.Invoke();
        }, UiDispatchPriority.Background);
    }

    /// <summary>C2 反馈：视图订阅后把焦点交回 composer 输入框。</summary>
    public event Action? ComposerFocusRequested;

    /// <summary>
    /// 焦点交回 composer 并把光标落在指定位置（null = 末尾）。
    /// 「添加到对话 / 拖会话到输入框」插入引用后必须停在新插入段之后，不能像
    /// <see cref="ComposerFocusRequested"/> 那样无条件跳到末尾。
    /// </summary>
    public event Action<int?>? ComposerFocusWithCaretRequested;

    /// <summary>把焦点与光标一起交给输入卡（插入引用后的落点）。</summary>
    public void FocusComposerAt(int? caret)
    {
        if (caret is { } index) Composer.CaretIndex = index;
        if (ComposerFocusWithCaretRequested is { } focus) focus(caret);
        else ComposerFocusRequested?.Invoke();
    }

    /// <summary>
    /// 后台会话需要用户注意（回合完成 / 失败 / 进程退出）。宿主在窗口失焦时闪任务栏；
    /// 由 <c>agents.json</c> 的 <c>ui.flashTaskbar</c>（缺省 true）控制开关。
    /// </summary>
    public event Action<SessionRuntime, string>? SessionAttention;

    /// <summary>是否允许任务栏闪烁（S7）。</summary>
    public bool FlashTaskbarEnabled => _agentsConfig.GetBool("ui", "flashTaskbar") ?? true;

    private void NotifyAttention(SessionRuntime runtime, string kind)
    {
        var mapped = kind switch
        {
            "error" => AttentionKind.Error,
            "permission" => AttentionKind.Permission,
            "worker" => AttentionKind.Worker,
            _ => AttentionKind.Done,
        };
        // F3: "on screen is read". An active session in a focused window clears its entry
        // through the same Raise path; background sessions stay in the inbox.
        var onScreen = ReferenceEquals(runtime, _activeSession) && _window.IsActive;
        _attention.Raise(new AttentionEntry(runtime.Workspace?.Cwd ?? "", runtime.LocalId, mapped,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), onScreen));
        UiMessages.AttentionChanged(runtime.Workspace?.Cwd ?? "", runtime.LocalId, mapped);
        Sidebar.RefreshAttention();
        SessionAttention?.Invoke(runtime, kind);
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(SendTip));
        SendCommand.NotifyCanExecuteChanged();
        Composer.RefreshSlashCommands();
    }

    partial void OnPaletteQueryChanged(string value) => RefreshPaletteHits();

    partial void OnPaletteOpenChanged(bool value)
    {
        if (!value) SelectPaletteRow(-1);
        NotifyOverlayState();
    }

    partial void OnHistoryOpenChanged(bool value)
    {
        // 面板收起就不再解析更早的历史：下一次打开由 RefreshSessionsAsync 重新发起（内容缓存热）。
        if (!value) CancelSessionStream(_state);
        ToggleHistoryCommand.NotifyCanExecuteChanged();
        NotifyOverlayState();
    }

    partial void OnShortcutsOpenChanged(bool value) => NotifyOverlayState();

    partial void OnInspectorOpenChanged(bool value)
    {
        NotifyOverlayState();
        NotifyMainPanels();
        if (value) Inspector.RefreshChannels();
    }

    partial void OnSettingsOpenChanged(bool value)
    {
        NotifyOverlayState();
        if (!value)
        {
            DiagnosticsExpanded = false;
            ResetDiagnosticsGate();
            return;
        }
        // 开关状态只读一次：点击「切换」不重复读盘；诊断事实表延后到诊断节首次展开时构建。
        SettingsFilter = "";
        RunDocsExpanded = false;
        DiagnosticsExpanded = false;
        ResetDiagnosticsGate();
        RefreshTerminalDirty();
        LoadAutoContinue();
    }

    partial void OnDiffOpenChanged(bool value)
    {
        NotifyOverlayState();
        // 同一条目重复打开时 SelectedDiffFile 不变，不会发选中变更：覆盖层每次露出都重算
        // 「Open in Files」的可用性，避免文件在此期间被删掉后按钮仍是旧态。
        if (value && SelectedDiffFile is not null) NotifyDiffOpenInFilesState();
        // 关掉覆盖层就把历史提交的文件集收掉：下次打开从当前工作区来源重建，不留上一个提交的行。
        if (!value && _commitDiffSet is not null)
        {
            SetDiffFiles(null);
            _commitDiffSet = null;
            _diffTitlePrefix = "";
        }
    }

    // OverlayHost.IsHitTestVisible 绑在 OverlayHostInteractive 上：漏通知时弹层可见但整层
    // 不接收指针输入（主题菜单、新建 Worker 弹层都踩过），所以每个浮层开关都要回发一次。
    partial void OnThemeMenuOpenChanged(bool value) => NotifyOverlayState();

    partial void OnIsCreateWorkerOpenChanged(bool value) => NotifyOverlayState();

    partial void OnIsWorkerMenuOpenChanged(bool value) => NotifyOverlayState();

    partial void OnQuotaPercentChanged(double value) => OnPropertyChanged(nameof(InsUsageFillWidth));

    partial void OnInsUsageTrackWidthChanged(double value) => OnPropertyChanged(nameof(InsUsageFillWidth));

    partial void OnInsUsageUnknownChanged(bool value) => OnPropertyChanged(nameof(InsUsageFillWidth));

    /// <summary>取证专用：登记一条写盘事件并选中（等价一次真实 fs/write 后的 Diff 面板状态）。</summary>
    public void SeedChangeForEvidence(Coax.Acp.GrokFileWriteEvent evt)
    {
        var entry = _changes.Record(evt);
        SelectedDiffFile = entry;
    }

    /// <summary>
    /// 取证：按「台账里没有 Before」的工具行语义打开现场 diff，返回可断言的现场状态。
    /// 期望 open=True、before=null、removed=0、lines&gt;0（空基线 diff 全部是新增）。
    /// </summary>
    internal string ProbeOpenUntrackedDiff(string path, string? baseline = null)
    {
        OpenAdhocDiff(path, baseline);
        var entry = SelectedDiffFile;
        return $"open={DiffOpen} path={entry?.Path ?? "-"} before={(entry?.BeforeText is null ? "null" : "set")} " +
               $"added={entry?.Added ?? -1} removed={entry?.Removed ?? -1} lines={DiffLines.Count} " +
               $"hunks={DiffHunks.Count} hunkActions={DiffHunkActionsEnabled} title='{DiffTitle}'";
    }

    // ───────────────────────────── 生命周期 ─────────────────────────────

    /// <summary>
    /// 启动时的唯一建会话入口：<paramref name="loadSessionId"/> 只由 <c>--load-session</c> 取证开关给出。
    /// 普通启动不传它，因此不会自动恢复上次会话。
    /// </summary>
    private Task<bool> StartAsync(string? autoRunPrompt, string? loadSessionId = null)
        => CreateSessionAsync(loadSessionId, null, autoRunPrompt);

    /// <summary>
    /// 取证：<c>--mem-soak-turns n</c> 在首轮返回后继续发 n-1 轮。发一轮会等整轮交付结束，
    /// 因此这里是串行长会话，不会把多个 prompt 同时打进同一条连接。
    /// </summary>
    private async Task StartAutoRunAsync(string prompt)
    {
        if (!await StartAsync(prompt)) return;
        for (var i = 1; i < Program.MemSoakTurns; i++)
        {
            // 串行：等上一轮收尾再发下一条。并发 prompt 会被运行时的忙态保护丢掉，
            // 长会话 soak 就退化成单轮。
            await Task.Delay(500);
            var waited = 0;
            while (IsBusy && waited < 600)
            {
                await Task.Delay(250);
                waited++;
            }
            if (IsBusy)
            {
                StartTrace.Mark($"soak.turn.skip {i}");
                break;
            }
            await SendTextAsync($"{prompt} · soak {i}");
        }
    }

    /// <summary>取证：给第二条会话投递收尾待办后立刻撤掉，验证它不影响第一条的收尾。</summary>
    private async Task CancelSecondFinishAsync()
    {
        await Task.Delay(1200);
        var runtime = _state.Sessions.LastOrDefault();
        if (runtime is null) return;
        MemoryGuard.RequestFinishCollect(runtime.SessionKey);
        var pending = MemoryGuard.PendingSessionCount;
        MemoryGuard.CancelFinishCollect(runtime.SessionKey);
        StartTrace.Mark($"memory.probe.cancel key={runtime.SessionKey} pending={pending}->{MemoryGuard.PendingSessionCount}");
    }

    /// <summary>
    /// 建会话的编排在控制层（<see cref="SessionController.CreateAsync"/>）：额度、启动、new / load、回放收尾。
    /// 视图模型只提供界面钩子；启动、取证与恢复路径都从这里进。
    /// </summary>
    /// <summary>取证：关掉上一轮重放创建的页签与 agent 进程（不动首轮主会话）。</summary>
    private async Task CloseReloadedTabsAsync(IReadOnlyList<string> ids)
    {
        List<SessionTabRow> stale = [];
        await _ui.InvokeAsync(() =>
        {
            foreach (var runtime in _sessionRuntimes.ToList())
            {
                var id = runtime.SessionId.Length > 0 ? runtime.SessionId : runtime.LoadingSessionId;
                if (!ids.Contains(id)) continue;
                var tab = SessionTabs.FirstOrDefault(t => t.LocalId == runtime.LocalId);
                if (tab is not null) stale.Add(tab);
            }
        });
        foreach (var tab in stale) await CloseSessionTabAsync(tab).ConfigureAwait(false);
        StartTrace.Mark($"session.autostart.reload.close stale={stale.Count}");
    }

    private async Task<bool> CreateSessionAsync(string? loadSessionId, string? title = null,
        string? autoRunPrompt = null, SessionRuntime? replacing = null, WorkspaceState? workspace = null,
        AgentPreset? agentPreset = null)
    {
        return await CreateSessionRuntimeAsync(loadSessionId, title, autoRunPrompt, replacing, workspace,
            agentPreset, explicitSlot: null, activate: true).ConfigureAwait(true) is not null;
    }

    /// <summary>
    /// 建会话并返回运行时（主从工作区 Worker 创建需要拿到新会话对象）。主从工作区下：
    /// 新会话按 master → 最小空闲 devN 分配槽位；历史载入按会话 id 找原槽位；
    /// 槽位目录不存在时只创建空目录（不执行 git worktree add）。
    /// </summary>
    private async Task<SessionRuntime?> CreateSessionRuntimeAsync(string? loadSessionId, string? title = null,
        string? autoRunPrompt = null, SessionRuntime? replacing = null, WorkspaceState? workspace = null,
        AgentPreset? agentPreset = null, MasterWorkerSlot? explicitSlot = null, bool activate = true,
        bool workerLinksPrepared = false, bool replaceWithNewSession = false)
    {
        // Registering a session mutates bound UI state; marshal background callers to the UI thread first.
        if (!_ui.CheckAccess())
        {
            return await _ui.InvokeAsync(() => CreateSessionRuntimeAsync(loadSessionId, title, autoRunPrompt,
                replacing, workspace, agentPreset, explicitSlot, activate, workerLinksPrepared,
                replaceWithNewSession)).ConfigureAwait(false);
        }
        var targetWorkspace = workspace ?? _state;
        var root = MasterWorkerStore.NormalizeRoot(targetWorkspace.Cwd);
        var freshReplacement = replaceWithNewSession && replacing is not null && loadSessionId is null;
        var slot = explicitSlot;
        var reservedByUs = false;
        if (slot is null)
        {
            slot = ResolveMasterWorkerSlotForSession(targetWorkspace, loadSessionId, replacing, out reservedByUs);
        }

        // 新建 / 原地替换 Worker 会话前按 .vscode/.wci/worktree-links.json 检查并刷新槽位目录链接，失败不继续创建；
        // 既有 Worker 槽位（历史重开 / 恢复）复用同一套策略刷新，缺配置 / SSH 时跳过以保持已有 Worker 可用。
        var isWorkerSlot = slot is { Role: "worker" } && slot.Name.Length > 0;
        var isNewWorkerSession = isWorkerSlot && string.IsNullOrEmpty(loadSessionId) && replacing is null;
        var isFreshWorkerReplacement = freshReplacement && isWorkerSlot;
        if (isWorkerSlot && !workerLinksPrepared)
        {
            if (isNewWorkerSession || isFreshWorkerReplacement)
            {
                var links = WorktreeLinks.EnsureWorkerSlot(root, slot!);
                if (!links.Ok)
                {
                    // 原地替换失败时原槽位仍属于旧 Worker，不得释放原槽位绑定。
                    if (reservedByUs && !isFreshWorkerReplacement)
                        MasterWorkerStore.ReleaseUnboundSlot(root, slot!.Name);
                    AddLog(isFreshWorkerReplacement
                        ? $"[masterworker] 原地新建 Worker 会话失败：{links.Message}"
                        : $"[masterworker] 新建 Worker 会话失败：{links.Message}", "masterworker");
                    ShowToast(links.Message);
                    return null;
                }
            }
            else
            {
                var refreshed = WorktreeLinks.RefreshExistingWorkerSlot(root, slot!);
                if (!refreshed.Ok)
                    AddLog($"[masterworker] 刷新已有 Worker 槽位 {slot!.Name} 失败：{refreshed.Message}", "masterworker");
            }
        }

        string? boundDirectory = null;
        if (slot is not null)
        {
            MasterWorkerStore.EnsureSlotDirectory(root, slot);
            boundDirectory = MasterWorkerStore.AbsoluteDirectory(root, slot);
        }
        // 原地新对话沿用原槽位；若新会话在绑定之后才失败，按快照回滚槽位绑定，不丢原会话槽位。
        var oldSlotSnapshot = freshReplacement && slot is not null && slot.Name.Length > 0
            ? MasterWorkerStore.FindSlotByName(root, slot.Name)
            : null;
        var slotBoundByNew = false;
        var runtime = await SessionController.CreateAsync(SessionHost, targetWorkspace, loadSessionId, title, autoRunPrompt,
            replacing, agentPreset, sessionControllers: _sessionControllers,
            boundDirectory: boundDirectory, slotName: slot?.Name, slotRole: slot?.Role,
            activate: activate,
            onSessionIdentitySet: slot is null
                ? null
                : r =>
                {
                    MasterWorkerStore.BindSlotSession(root, slot.Name, r.LocalId, r.SessionId);
                    if (freshReplacement) slotBoundByNew = true;
                },
            replaceWithNewSession: replaceWithNewSession)
            .ConfigureAwait(true);
        if (runtime is not null) return runtime;
        if (freshReplacement && slotBoundByNew && oldSlotSnapshot is not null)
            MasterWorkerStore.RestoreSlotSnapshot(root, oldSlotSnapshot);
        if (slot is not null && reservedByUs && !freshReplacement)
            MasterWorkerStore.ReleaseUnboundSlot(root, slot.Name);
        return null;
    }

    /// <summary>恢复失败：把旧会话项放回原来的位置，保留它的排队消息、会话流与标签。</summary>
    private void RestoreReclaimedRuntime(WorkspaceState workspace, SessionRuntime old, int index, Exception error)
    {
        old.Rehydrating = false;
        if (!workspace.Sessions.Contains(old))
        {
            workspace.Sessions.Insert(Math.Clamp(index, 0, workspace.Sessions.Count), old);
        }
        old.StatusState = "error";
        old.StatusPill = "Error";
        old.StatusText = "Restore failed (local session entry and queued messages kept): " + error.Message;
        // 视图回到旧项：会话流仍在它自己的集合里，用户看到的是失败原因而不是空白页。
        workspace.ActiveSession = old;
        if (ReferenceEquals(workspace, _state))
        {
            _session = old.Session;
            Post(() =>
            {
                OnPropertyChanged(nameof(Rows));
                OnPropertyChanged(nameof(DisplayRows));
                OnPropertyChanged(nameof(HasSession));
                ApplyRuntimeStatus(old);
                RefreshSessionTabs();
                AddLog($"会话恢复失败，保留原项 {old.TrajectoryTitle}：{error.Message}", "agent");
                ShowToast("Session restore failed; local state kept");
            });
        }
    }

    /// <summary>恢复成功：旧进程收尾、排队消息与续跑计数迁入新会话。</summary>
    public async Task RetireReplacedRuntimeAsync(WorkspaceState workspace, SessionRuntime old, SessionRuntime fresh)
    {
        // 队列与计数是 UI 状态：迁移统一在 UI 线程做，避免与排空 / 回合结束交叉。
        await _ui.InvokeAsync(() =>
        {
            foreach (var message in old.Queue.ToList())
            {
                old.Queue.Remove(message);
                fresh.Queue.Add(message);
            }
            fresh.AutoContinues = old.AutoContinues;
            old.Rehydrating = false;
        });
        UnhookSession(old);
        old.ClosePendingUpdates();
        await RetireReplacedRuntimeCoreAsync(old).ConfigureAwait(false);
        Post(() =>
        {
            if (!ReferenceEquals(workspace, _state)) return;
            RefreshQueued();
            RefreshSessionTabs();
            AddLog($"会话已恢复（原 agent 配置）：{fresh.TrajectoryTitle}", "agent");
        });
    }

    /// <summary>
    /// 原地新对话替换成功：旧会话是另一条会话，完整关闭（session/close、释放租约与进程、清理句柄 / 行集合），
    /// 不把旧队列与续跑计数带进新对话；槽位绑定已由新会话接续，不在这里释放槽位。
    /// </summary>
    public async Task RetireReplacedForNewSessionAsync(WorkspaceState workspace, SessionRuntime old,
        SessionRuntime fresh)
    {
        await _ui.InvokeAsync(() =>
        {
            old.Queue.Clear();
            old.AutoContinues = 0;
            old.Rehydrating = false;
        });
        await TeardownSessionRuntimeAsync(old, workspace, "replaceNew", "SESSION_REPLACED").ConfigureAwait(false);
        Post(() =>
        {
            if (!ReferenceEquals(workspace, _state)) return;
            RefreshQueued();
            RefreshSessionTabs();
            AddLog($"已原地新建会话（原会话 {old.SessionId} 已关闭）", "agent");
        });
    }

    /// <summary>原地新对话替换失败：原会话按原位恢复，保持原来的会话流 / 队列 / 可用状态。</summary>
    public Task RestoreReplacedForNewSessionFailedAsync(WorkspaceState workspace, SessionRuntime old,
        int index, Exception error) =>
        _ui.InvokeAsync(() =>
        {
            old.Rehydrating = false;
            if (!workspace.Sessions.Contains(old))
            {
                workspace.Sessions.Insert(Math.Clamp(index, 0, workspace.Sessions.Count), old);
            }
            workspace.ActiveSession = old;
            if (ReferenceEquals(workspace, _state))
            {
                _session = old.Session;
                _dismissedSpectators.Clear();
                SelectedSpectatorId = null;
                ProjectSessionSurface(old);
                SessionViewChanged?.Invoke(old);
                RefreshSessionTabs();
                AddLog($"原地新建会话失败，保留原会话 {old.SessionId}：{error.Message}", "agent");
                ShowToast("New session failed; kept the current session");
            }
            else
            {
                RefreshSessionTabsFor(workspace);
                AgentsChanged?.Invoke();
            }
        });

    /// <summary>
    /// C-15：恢复成功、旧 runtime 被新连接替换后的收尾：释放进程额度、停 / 释放旧连接、摘行，
    /// 并释放休眠 / 回收期为重新激活保留的档案句柄与后台索引（旧 runtime 随恢复成功被丢弃）。
    /// </summary>
    internal static async Task RetireReplacedRuntimeCoreAsync(SessionRuntime old)
    {
        old.ProcessLease?.Dispose();
        old.ProcessLease = null;
        // 恢复成功：同一 sessionId 由新连接接管，旧连接只停不 close leader 会话（设计 2026-12-18 §0.4）。
        try { await old.Session!.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
        try { await old.Session!.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        await old.DetachRowsAndResetTranscriptAsync().ConfigureAwait(false);
    }

    private readonly SemaphoreSlim _sessionCapGate = new(1, 1);

    /// <summary>
    /// E1：会话进程上限与空闲回收。额度是客户端级的：所有驻留工作区的会话一起计数，
    /// 超过 <c>sessions.maxSessions</c>（缺省 6）或空闲超过 <c>sessions.idleMinutes</c>（缺省 30 分钟）
    /// 的会话按最近使用顺序释放（窗口当前会话除外）。会话项保留（<see cref="SessionRuntime.Reclaimed"/>），
    /// 再激活走 <c>session/load</c>。
    /// <para>C-24：调用经 <see cref="_sessionCapGate"/> 单飞，候选在转为 Reclaiming 后不再重复回收。</para>
    /// <para>需要腾位置但已无可回收会话时返回 false：这是硬上限，调用方据此拒绝起进程。</para>
    /// <param name="idleOverride"/> 只给取证用（把空闲阈值压到 0）。
    /// </summary>
    private async Task<bool> EnforceSessionCapAsync(TimeSpan? idleOverride = null, bool needSlot = false)
    {
        var cap = Math.Max(1, _agentsConfig.GetInt("sessions", "maxSessions")
            ?? _agentsConfig.GetInt("workers", "maxAgentProcesses") ?? 6);
        ProcessBudget.Shared.Limit = cap;
        // worker 侧同一条流程：全客户端的 worker 进程一起算 workers.maxWorkers（0 = 不限）。
        ProcessBudget.Shared.WorkerLimit = Math.Max(0, _agentsConfig.GetInt("workers", "maxWorkers") ?? 0);
        var idle = idleOverride ??
                   TimeSpan.FromMinutes(Math.Max(1, _agentsConfig.GetInt("sessions", "idleMinutes") ?? 30));
        // 新建会话会预占每会话内存预算：字节不足时也要先回收，不能只数进程。
        var reservedBytes = needSlot ? SessionMemoryBudget.PerSessionReservedBytes : 0;
        return await EnforceSessionCapCoreAsync(_sessionCapGate, cap, idle, needSlot, reservedBytes,
            LiveAgentCount,
            () => ProcessBudget.Shared.HasHeadroom(reservedBytes),
            LiveSessions,
            // 窗口当前显示的会话不回收：其余工作区 / 后台会话都可以让位。
            (state, runtime) => ReferenceEquals(state, _state) && ReferenceEquals(runtime, _activeSession),
            ReclaimAsync).ConfigureAwait(true);
    }

    internal static async Task<bool> EnforceSessionCapCoreAsync(
        SemaphoreSlim gate,
        int cap,
        TimeSpan idle,
        bool needSlot,
        long reservedBytes,
        Func<int> liveCount,
        Func<bool> hasHeadroom,
        Func<IEnumerable<(WorkspaceState State, SessionRuntime Runtime)>> liveSessions,
        Func<WorkspaceState, SessionRuntime, bool> isProtected,
        Func<WorkspaceState, SessionRuntime, Task<bool>> reclaim)
    {
        await gate.WaitAsync().ConfigureAwait(true);
        try
        {
            // C-24：本轮已尝试过的受害者不再重试：回收失败回滚时不能空转占住单飞门闩。
            var attempted = new HashSet<SessionRuntime>();
            while (true)
            {
                var live = liveCount();
                // 新建会话前要腾出一个位置（live == cap 就得回收）；周期巡检只在真正超额时动手，
                // 否则驻留会话会被每分钟一次的空转回收掉。
                var bytePressure = reservedBytes > 0 && !hasHeadroom();
                var overCap = (needSlot ? live >= cap : live > cap) || bytePressure;
                var idleCutoff = DateTimeOffset.UtcNow - idle;
                var candidates = liveSessions()
                    .Where(x => !x.Runtime.Busy && !x.Runtime.Rehydrating && !x.Runtime.Reclaiming
                                && !attempted.Contains(x.Runtime)
                                && !isProtected(x.State, x.Runtime))
                    .OrderBy(x => x.Runtime.LastUsedAt)
                    .ToList();
                var victim = overCap
                    ? candidates.FirstOrDefault()
                    : candidates.FirstOrDefault(x => x.Runtime.LastUsedAt < idleCutoff);
                if (victim.Runtime is null)
                {
                    // 空位够了就放行；要位置却没有可回收对象（含回收失败者）就是满额。
                    return (!needSlot || live < cap) && hasHeadroom();
                }
                attempted.Add(victim.Runtime);
                var reclaimed = await reclaim(victim.State, victim.Runtime).ConfigureAwait(true);
                if (!reclaimed)
                    StartTrace.Mark($"session.reclaim.skip local={victim.Runtime.LocalId} key={victim.Runtime.SessionKey}");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>驻留工作区列表：多工作区宿主里的全部驻留项，宿主未接时回退当前工作区。</summary>
    private List<WorkspaceState> ResidentStates()
    {
        var states = _host?.Residents.Values.ToList() ?? [];
        if (!states.Contains(_state)) states.Add(_state);
        return states;
    }

    /// <summary>按 ACP sessionId 在驻留工作区里定位会话（休眠唤醒校验现场）。</summary>
    private SessionRuntime? FindResidentSessionById(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        foreach (var state in ResidentStates())
        {
            foreach (var runtime in state.Sessions)
            {
                if (string.Equals(runtime.SessionId, sessionId, StringComparison.Ordinal)) return runtime;
            }
        }
        return null;
    }

    /// <summary>所有驻留工作区里的未回收会话（客户端级额度的统计口径）。</summary>
    private IEnumerable<(WorkspaceState State, SessionRuntime Runtime)> LiveSessions()
    {
        foreach (var state in ResidentStates())
        {
            foreach (var runtime in state.Sessions)
            {
                if (!runtime.Reclaimed) yield return (state, runtime);
            }
        }
    }

    private int LiveAgentCount() => LiveSessions().Count();

    /// <summary>回收一个会话进程：保留会话项，释放进程额度，标签与日志同步更新。</summary>
    private async Task<bool> ReclaimAsync(WorkspaceState state, SessionRuntime victim)
    {
        var ok = await ReclaimRuntimeAsync(victim, state, _ui,
            rt => CloseLeaderSessionIfOwnedAsync(rt, "reclaim"),
            ReleaseLeaderSession,
            Stream.ForgetDisplaySnapshot).ConfigureAwait(false);
        if (!ok && !victim.Reclaimed) return false;
        var label = victim.TrajectoryTitle;
        Post(() =>
        {
            if (ReferenceEquals(state, _state))
            {
                RefreshSessionTabs();
            }
            else
            {
                // 后台工作区的标签集合也要刷：它不在屏幕上，但切换回来时要看到「已回收」。
                RefreshSessionTabsFor(state);
                Host?.NotifyChanged();
            }
            AddLog(ok
                ? $"会话已回收（进程上限 / 空闲）：{label}"
                : $"会话回收失败但已收口为已回收：{label}", "agent");
        });
        return IsReclaimComplete(ok, victim);
    }

    /// <summary>P2-3：拆解后失败但已收口为 Reclaimed 也算回收成功，避免误记 session.reclaim.skip。</summary>
    internal static bool IsReclaimComplete(bool ok, SessionRuntime victim) => ok || victim.Reclaimed;

    /// <summary>
    /// C-24：回收一个会话运行时的有序收口（命令 / 空闲回收共用，单测直接走这条路径）。
    /// 原子占位 Reclaiming → 取消在途回合（2 s 上限）→ 中止复核回路 → leader 关闭 / 释放 →
    /// 停进程 → 封口释放待应用队列 → UI 线程释放行与显示窗口 → 释放租约 → UI 线程写状态并完成回收。
    /// </summary>
    internal static async Task<bool> ReclaimRuntimeAsync(
        SessionRuntime victim,
        WorkspaceState state,
        IUiDispatcher ui,
        Func<SessionRuntime, Task> closeLeaderAsync,
        Action<SessionRuntime> releaseLeader,
        Action<SessionRuntime> forgetDisplaySnapshot,
        Func<SessionRuntime, Task>? cancelInFlight = null)
    {
        if (!victim.TryBeginReclaim()) return false;
        var tornDown = false;
        try
        {
            // 有在途回合先取消（2 s 上限），不再无条件清 Busy：回合槽由发送链收尾释放。
            if (victim.Busy || victim.Session?.IsRecovering == true)
            {
                if (cancelInFlight is not null)
                    await cancelInFlight(victim).ConfigureAwait(false);
                else
                    await CancelInFlightForReclaimAsync(victim.Session).ConfigureAwait(false);
            }
            // 回路绑的就是这条运行时：先中止，免得返工入口往已经停掉的进程里注入。
            state.ReviewLoop?.AbortIfSession(victim.SessionKey, "会话已回收，复核回路中止");
            // 不再使用该会话：先让 leader 卸载 resident actor，再释放归属（设计 2026-12-18 §5.3）。
            await closeLeaderAsync(victim).ConfigureAwait(false);
            releaseLeader(victim);
            // C-24：从停进程起进入不可逆拆解；此后任何失败都不能回滚到 Live（P1-2）。
            tornDown = true;
            if (victim.Session is { } session)
            {
                try { await session.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
                try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
            }
            victim.ClosePendingUpdates();
            await ui.InvokeAsync(() =>
            {
                victim.ReleaseTranscriptForReclaim();
                forgetDisplaySnapshot(victim);
            }).ConfigureAwait(false);
            victim.ProcessLease?.Dispose();
            victim.ProcessLease = null;
            await ui.InvokeAsync(() =>
            {
                victim.StatusPill = "Reclaimed";
                victim.StatusText = "Idle reclaim: restored on activation via session/load";
                victim.StatusState = "idle";
                victim.CompleteReclaim();
            }).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"session.reclaim.fail local={victim.LocalId} {ex.GetType().Name} {ex.Message}");
            if (tornDown)
            {
                await FinalizeFailedReclaimAsync(victim, ui, forgetDisplaySnapshot).ConfigureAwait(false);
                return false;
            }
            victim.CancelReclaim();
            return false;
        }
    }

    /// <summary>
    /// C-24：已进入不可逆拆解（进程已停 / 队列已封口）后回收失败：不能回滚到 Live，
    /// 尽力补完收口并在 UI 线程完成 Reclaimed；UI 调度器不可用时直接收口状态。
    /// </summary>
    private static async Task FinalizeFailedReclaimAsync(
        SessionRuntime victim, IUiDispatcher ui, Action<SessionRuntime> forgetDisplaySnapshot)
    {
        try { victim.ClosePendingUpdates(); } catch (Exception) { /* 已封口 */ }
        try { victim.ProcessLease?.Dispose(); } catch (Exception) { /* 幂等 */ }
        victim.ProcessLease = null;
        try
        {
            await ui.InvokeAsync(() =>
            {
                try { victim.ReleaseTranscriptForReclaim(); } catch (Exception) { /* 已释放 */ }
                try { forgetDisplaySnapshot(victim); } catch (Exception) { /* 显示快照可丢 */ }
                victim.StatusPill = "Reclaimed";
                victim.StatusText = "Reclaim error: marked reclaimed; restored on activation via session/load";
                victim.StatusState = "idle";
                victim.CompleteReclaim();
            }).ConfigureAwait(false);
            return;
        }
        catch (Exception)
        {
            // UI 调度器不可用（窗口已关闭）：直接收口，避免运行时停在 Reclaiming。
        }
        try { victim.ReleaseTranscriptForReclaim(); } catch (Exception) { /* 已释放 */ }
        victim.StatusPill = "Reclaimed";
        victim.StatusText = "Reclaim error: marked reclaimed; restored on activation via session/load";
        victim.StatusState = "idle";
        victim.CompleteReclaim();
    }

    private static async Task CancelInFlightForReclaimAsync(GrokSession? session)
    {
        if (session is null) return;
        try
        {
            await session.CancelAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 超时 / 已断开：继续停进程；回合槽由发送链收尾释放。
        }
    }

    /// <summary>C-24：回收进行中不允许激活 / 重载；会话回收完成后才允许按 session/load 恢复。</summary>
    internal static bool CanActivateSession(SessionRuntime runtime) => !runtime.Reclaiming;

    internal static bool CanRehydrateSession(SessionRuntime runtime) =>
        !runtime.Rehydrating && runtime.Reclaimed && !runtime.Reclaiming;

    /// <summary>E1：激活一个已回收的会话 → 以同一 sessionId、原 agent 配置重新起 agent 并 session/load。</summary>
    private async Task RehydrateSessionAsync(SessionRuntime runtime)
    {
        if (!CanRehydrateSession(runtime)) return;
        runtime.Rehydrating = true;
        StartTrace.Mark($"session.rehydrate.begin {runtime.LocalId} id={runtime.SessionId}");
        var loadId = runtime.SessionId;
        if (string.IsNullOrEmpty(loadId))
        {
            // 没有 ACP 会话 id 就没有可靠恢复路径：保持本地项，明确提示而不是悄悄新建一个空会话。
            runtime.Rehydrating = false;
            runtime.StatusPill = "Reclaimed";
            runtime.StatusText = "Cannot restore automatically: the session has no loadable sessionId (local state kept)";
            runtime.StatusState = "error";
            StartTrace.Mark($"session.rehydrate.skip {runtime.LocalId} no-id");
            Post(() =>
            {
                RefreshSessionTabs();
                AddLog($"会话 {runtime.TrajectoryTitle} 无法自动恢复（缺少 sessionId），本地状态已保留", "agent");
                ShowToast("This session has no loadable sessionId; the local entry was kept");
            });
            return;
        }
        // 恢复路径走 session/load：失败回滚不关闭目标会话（设计 2026-12-18 §5.5）。
        await CreateSessionAsync(loadId, runtime.Title, replacing: runtime,
            workspace: runtime.Workspace ?? _state).ConfigureAwait(true);
        StartTrace.Mark($"session.rehydrate.end {runtime.LocalId}");
    }

    /// <summary>会话标签的本地 id：取该工作区现有最大后缀 + 1（会话会被关闭，不能按 Count 推算）。</summary>
    public string NextSessionLocalId(WorkspaceState workspace)
    {
        var max = 0;
        foreach (var runtime in workspace.Sessions)
        {
            var dash = runtime.LocalId.LastIndexOf('-');
            if (dash >= 0 && int.TryParse(runtime.LocalId[(dash + 1)..], out var n) && n > max) max = n;
        }
        return "session-" + (max + 1);
    }

    /// <summary>把会话流的尾追加 / 未读清理回调挂到运行时（注册与休眠唤醒共用）。</summary>
    private void ArmRuntimeStreamCallbacks(SessionRuntime runtime)
    {
        runtime.FlushPendingRowAppends = Stream.FlushPendingAppends;
        runtime.DiscardPendingRowAppends = () => Stream.DiscardPendingAppends(runtime);
        runtime.ForgetUnreadPending = () => Stream.ForgetUnreadPendingFor(runtime);
        runtime.ForgetUnreadPendingRow = Stream.ForgetUnreadPendingRow;
    }

    /// <summary>把一个新运行时接进它自己的工作区：订阅行集合；只有当前工作区才切视图。</summary>
    public void RegisterRuntime(WorkspaceState workspace, SessionRuntime runtime)
    {
        runtime.Workspace = workspace;
        ArmRuntimeStreamCallbacks(runtime);
        if (runtime.RowsChangedHandler is null)
        {
            System.Collections.Specialized.NotifyCollectionChangedEventHandler handler =
                (_, e) => OnRowsChanged(runtime, e);
            runtime.RowsChangedHandler = handler;
            runtime.Rows.CollectionChanged += handler;
        }
        if (!workspace.Sessions.Contains(runtime)) workspace.Sessions.Add(runtime);
        if (runtime.SuppressActivation)
        {
            // 主从工作区 Worker：后台建会话，不抢走当前视图（仍然进入会话列表与左栏树）。
            workspace.ActiveSession ??= runtime;
            if (ReferenceEquals(workspace, _state)) RefreshSessionTabs();
            else AgentsChanged?.Invoke();
        }
        else if (ReferenceEquals(workspace, _state))
        {
            ActivateSession(runtime);
            RefreshSessionTabs();
        }
        else
        {
            // 后台工作区里新建的会话成为该工作区的活动会话（切回来时直接显示它），不改当前视图。
            workspace.ActiveSession ??= runtime;
            AgentsChanged?.Invoke();
        }
    }

    /// <summary>把运行时从工作区列表与订阅上摘掉（失败清理 / 会话关闭）：退订行集合并收口活动会话指向。</summary>
    public void UnregisterRuntime(WorkspaceState workspace, SessionRuntime runtime)
    {
        // 摘除运行时前先丢弃属于它的合并尾追加，避免延迟 flush 写入已释放对象。
        Stream.DiscardPendingAppends(runtime);
        Stream.ForgetUnreadPendingFor(runtime);
        if (runtime.RowsChangedHandler is { } handler)
        {
            runtime.Rows.CollectionChanged -= handler;
            runtime.RowsChangedHandler = null;
        }
        runtime.DetachRows();
        if (ReferenceEquals(workspace.ActiveSession, runtime))
            workspace.ActiveSession = workspace.Sessions.FirstOrDefault(r => !ReferenceEquals(r, runtime));
        workspace.Sessions.Remove(runtime);
    }

    /// <summary>leader 归属表解析优先级：运行时自身绑定 → 运行时所属工作区 → 活动工作区。</summary>
    internal static Services.LeaderSessionClaimStore? ResolveLeaderClaimStore(SessionRuntime runtime, WorkspaceState active) =>
        runtime.LeaderClaims ?? runtime.Workspace?.LeaderClaims ?? active.LeaderClaims;

    /// <summary>
    /// leader 会话归属：把当前窗口写为属主。另一个活窗口持有同一会话时先请求接管，
    /// 等旧属主释放（上限 3 s），再落定自己的 owner（对齐 ChatACP §7.3）。
    /// 非 leader 会话直接跳过。
    /// </summary>
    public bool ClaimLeaderSession(SessionRuntime runtime)
    {
        var sessionId = runtime.Session!.SessionId;
        // C-22：按运行时所属工作区取归属表，跨工作区交接时不落到活动工作区的 store。
        var store = ResolveLeaderClaimStore(runtime, _state);
        if (store is null || runtime.Session!.LeaderAddress is null || string.IsNullOrEmpty(sessionId)) return true;
        // 标记本窗口已为该运行时发起归属登记：claim 尚未落盘时的关闭竞态据此允许关闭（§4.1）。
        runtime.LeaderClaimed = true;
        runtime.LeaderDetached = false;
        // session/load 后真实 cwd 可能与启动 cwd 不同（跨工作区交接）：claim 键必须跟它走，
        // 否则两个窗口各写一份 owner、同时驱动同一 leader 会话（审计 D-04）。
        var cwd = runtime.Session!.LoadedCwd ?? runtime.Session!.Cwd;
        var previousCwd = runtime.LeaderClaimCwd;
        if (!string.IsNullOrEmpty(previousCwd) && !string.Equals(previousCwd, cwd, StringComparison.Ordinal))
        {
            // 迁移键：先释放旧键上的 owner，再按新键走一遍仲裁。
            try { store.Release(sessionId, previousCwd); }
            catch (Exception ex) { AddLog($"leader 会话归属迁移失败（{sessionId}）：{ex.Message}", "agent"); }
            runtime.LeaderClaimCwd = null;
        }
        runtime.LeaderClaimCwd = cwd;
        try
        {
            LeaderSessionTakeover? mine = null;
            var claim = store.Read(sessionId, cwd);
            if (store.IsOwnedByOther(claim))
            {
                var owner = claim!.Owner!;
                AddLog($"leader 会话 {sessionId} 由 {owner.WindowId} 占用，请求接管", "agent");
                mine = store.RequestTakeover(sessionId, cwd).Takeover!;
                var deadline = Environment.TickCount64 + 3_000;
                var lost = false;
                while (Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(100);
                    var current = store.Read(sessionId, cwd);
                    // 并发接管：requestedAt 晚者胜；输家立刻退让，赢家沿用原时间戳继续等。
                    var other = current?.Takeover;
                    if (other is not null && other.ByWindowId != store.WindowId)
                    {
                        if (LeaderSessionClaimStore.CompareTakeovers(other, mine) > 0)
                        {
                            lost = true;
                            break;
                        }
                        store.RequestTakeover(sessionId, cwd, mine.RequestedAt);
                    }
                    if (!store.IsOwnedByOther(current)) break;
                }

                if (lost)
                {
                    store.ClearTakeoverIfMine(sessionId, cwd);
                    AddLog($"leader 会话 {sessionId} 的接管由另一个窗口赢得，本窗口不写 owner", "agent");
                    runtime.LeaderClaims = store;
                    StartLeaderClaimWatch(runtime, sessionId, cwd);
                    return false;
                }

                var afterWait = store.Read(sessionId, cwd);
                if (store.IsOwnedByOther(afterWait))
                {
                    // 旧属主没在等待窗口内释放：不能抢写 owner，否则两个窗口会同时驱动同一会话。
                    var staleOwner = afterWait!.Owner!.WindowId;
                    store.ClearTakeoverIfMine(sessionId, cwd);
                    AddLog($"leader 会话 {sessionId} 的旧属主 {staleOwner} 未在 3 s 内释放，" +
                           "本窗口只订阅、不写 owner", "agent");
                    // 用户可感状态：胶囊显示「已被接管」，悬停提示给出属主窗口（审计 D-20）。
                    Post(() =>
                    {
                        runtime.StatusPill = "Taken over";
                        runtime.StatusText = $"Session driven by window {staleOwner} (this window only subscribes)";
                        runtime.StatusState = "ready";
                        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
                    });
                    runtime.LeaderClaims = store;
                    StartLeaderClaimWatch(runtime, sessionId, cwd);
                    OnPropertyChanged(nameof(StatusTip));
                    return false;
                }
            }

            // 写入 owner 前再确认一次时间戳竞态（最后读与写之间可能落进更晚的 takeover）。
            var beforeClaim = store.Read(sessionId, cwd)?.Takeover;
            if (mine is not null && beforeClaim is not null &&
                beforeClaim.ByWindowId != store.WindowId &&
                LeaderSessionClaimStore.CompareTakeovers(beforeClaim, mine) > 0)
            {
                store.ClearTakeoverIfMine(sessionId, cwd);
                AddLog($"leader 会话 {sessionId} 的接管被更晚的请求抢走，本窗口不写 owner", "agent");
                runtime.LeaderClaims = store;
                StartLeaderClaimWatch(runtime, sessionId, cwd);
                return false;
            }

            store.ClaimOwner(sessionId, cwd);
            // 写后复核：后写的窗口才是属主；被覆盖时立刻退出驱动。
            var settled = store.Read(sessionId, cwd);
            if (settled?.Owner is not null && settled.Owner.WindowId != store.WindowId)
            {
                store.ClearTakeoverIfMine(sessionId, cwd);
                AddLog($"leader 会话 {sessionId} 的 owner 被 {settled.Owner.WindowId} 覆盖，本窗口不驱动", "agent");
                runtime.LeaderClaims = store;
                StartLeaderClaimWatch(runtime, sessionId, cwd);
                return false;
            }

            runtime.LeaderClaims = store;
            StartLeaderClaimWatch(runtime, sessionId, cwd);
            OnPropertyChanged(nameof(StatusTip));
            return true;
        }
        catch (Exception ex)
        {
            AddLog($"leader 会话归属写入失败（{sessionId}）：{ex.Message}", "agent");
            return false;
        }
    }
    /// <summary>监听 claim：别的窗口请求接管或已经写成 owner 时，本窗口释放并停止驱动。</summary>
    private void StartLeaderClaimWatch(SessionRuntime runtime, string sessionId, string cwd)
    {
        var store = runtime.LeaderClaims ?? runtime.Workspace?.LeaderClaims ?? _state.LeaderClaims;
        if (store is null) return;
        runtime.LeaderClaimWatch?.Dispose();
        runtime.LeaderClaimWatch = store.Watch(sessionId, cwd,
            claim => OnLeaderClaimChanged(runtime, sessionId, cwd, claim));
    }

    private void OnLeaderClaimChanged(SessionRuntime runtime, string sessionId, string cwd,
        LeaderSessionClaim? claim)
    {
        var store = runtime.LeaderClaims;
        if (store is null || claim is null) return;
        if (store.IsTakeoverByOther(claim))
        {
            _ = ReleaseAfterTakeoverAsync(runtime, sessionId, cwd, claim.Takeover!.ByWindowId);
            return;
        }
        if (store.IsOwnedByOther(claim) && claim.ReleasedAt is null)
        {
            _ = ReleaseAfterTakeoverAsync(runtime, sessionId, cwd, claim.Owner!.WindowId);
        }
    }

    /// <summary>旧属主响应：停止驱动本窗口的 leader 连接、释放 claim，把视图留在历史态。</summary>
    private async Task ReleaseAfterTakeoverAsync(SessionRuntime runtime, string sessionId, string cwd,
        string byWindowId)
    {
        var store = runtime.LeaderClaims;
        if (store is null) return;
        // 被接管路径只脱离驱动、释放归属，永不向 leader 发 session/close（设计 2026-12-18 §0.4）。
        runtime.LeaderDetached = true;
        runtime.LeaderClaimed = false;
        runtime.LeaderClaims = null;
        runtime.LeaderClaimWatch?.Dispose();
        runtime.LeaderClaimWatch = null;
        Post(() =>
        {
            runtime.Rows.Add(new SystemRow($"leader 会话 {sessionId} 已被窗口 {byWindowId} 接管，本窗口停止驱动"));
            runtime.Busy = false;
            DisarmWakeHold(runtime);
            runtime.StatusPill = "Taken over";
            runtime.StatusText = "Session driven by another window";
            runtime.StatusState = "ready";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            RefreshSessionTabs();
        });
        try
        {
            await runtime.Session!.DetachLeaderAsync("takeover by " + byWindowId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Post(() => AddLog("脱离 leader 连接失败：" + ex.Message, "agent"));
        }
        try { store.Release(sessionId, cwd); } catch (Exception) { /* best effort */ }
    }

    /// <summary>关闭 / 换连接时释放 leader 归属；非属主窗口不会覆盖别人的 claim。</summary>
    public void ReleaseLeaderSession(SessionRuntime runtime)
    {
        runtime.LeaderClaimWatch?.Dispose();
        runtime.LeaderClaimWatch = null;
        var sessionId = runtime.Session!.SessionId;
        var store = runtime.LeaderClaims ?? runtime.Workspace?.LeaderClaims ?? _state.LeaderClaims;
        runtime.LeaderClaims = null;
        runtime.LeaderClaimed = false;
        if (store is null || runtime.Session!.LeaderAddress is null || string.IsNullOrEmpty(sessionId)) return;
        // 按登记时的键释放（载入后的真实 cwd 可能与启动 cwd 不同）。
        var claimCwd = runtime.LeaderClaimCwd ?? runtime.Session!.LoadedCwd ?? runtime.Session!.Cwd;
        runtime.LeaderClaimCwd = null;
        try { store.Release(sessionId, claimCwd); }
        catch (Exception ex) { AddLog($"leader 会话归属释放失败（{sessionId}）：{ex.Message}", "agent"); }
        OnPropertyChanged(nameof(StatusTip));
    }

    /// <summary>
    /// 本窗口不再使用某个 leader 会话时，让 leader 卸载 resident actor 并回收会话级子进程
    /// （设计 2026-12-18 §5.2）：以 claim 文件判定属主，仅本窗口属主 / 无主 / 已释放 / 属主已死且无外来活
    /// takeover 才发 session/close；随后调用方照常释放归属并停连接。幂等，从不抛出。
    /// </summary>
    private async Task<bool> CloseLeaderSessionIfOwnedAsync(SessionRuntime runtime, string reason)
    {
        if (runtime.LeaderClosed) return true;
        if (runtime.LeaderDetached) return false;
        var session = runtime.Session;
        var sid = runtime.SessionId.Length > 0 ? runtime.SessionId : session?.SessionId ?? "";
        if (session is null || string.IsNullOrEmpty(sid) || session.LeaderAddress is null) return false;
        var store = runtime.LeaderClaims ?? runtime.Workspace?.LeaderClaims ?? _state.LeaderClaims;
        var cwd = runtime.LeaderClaimCwd ?? session.LoadedCwd ?? session.Cwd;
        if (store is not null)
        {
            var claim = store.Read(sid, cwd);
            var allowed = claim is null ? runtime.LeaderClaimed : store.CanClose(sid, cwd);
            if (!allowed)
            {
                AddLog($"[leader-close] sid={sid} skipped=not-owned reason={reason}", "agent");
                StartTrace.Mark($"leader.close reason={reason} sid={sid} outcome=notOwned");
                return false;
            }
        }
        var started = Environment.TickCount64;
        string outcome;
        try { outcome = await session.CloseSessionAsync(GrokSession.LeaderCloseTimeoutMs).ConfigureAwait(false); }
        catch (Exception) { outcome = "error"; }
        runtime.LeaderClosed = true;
        var ms = Environment.TickCount64 - started;
        AddLog($"[leader-close] sid={sid} outcome={outcome} ms={ms} reason={reason}", "agent");
        StartTrace.Mark($"leader.close reason={reason} sid={sid} outcome={outcome}");
        return true;
    }

    /// <summary>删除无主常驻会话：经临时控制连接向 leader 发 session/close（设计 2026-12-18 §5.4）。</summary>
    private async Task<string> CloseLeaderSessionRemotelyAsync(string sessionId, string cwd, string reason)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return "skipped";
        var store = _state.LeaderClaims;
        if (store is null || !store.CanClose(sessionId, cwd)) return "skipped-not-owned";
        if (!Program.UseLeader || Program.UseMockAgent) return "skipped";
        var started = Environment.TickCount64;
        var outcome = await GrokLeaderControl.CloseRemoteAsync(sessionId, BuildLeaderControlOptions(),
            GrokSession.LeaderCloseTimeoutMs).ConfigureAwait(false);
        var ms = Environment.TickCount64 - started;
        AddLog($"[leader-close] sid={sessionId} outcome={outcome} ms={ms} reason={reason}", "session");
        StartTrace.Mark($"leader.close reason={reason} sid={sessionId} outcome={outcome}");
        return outcome;
    }

    /// <summary>
    /// 控制连接 / 面板使用的 leader 选项：leader 开启时只面向 COAX 私有 leader（已就绪时带端点，
    /// 未就绪时 PrivateOnly + 空端点 → 控制调用按「未启动」返回，不探测共享 leader）。
    /// </summary>
    private static GrokLeaderControlOptions BuildLeaderControlOptions() => new()
    {
        ExecutablePath = Program.AgentPath,
        LeaderPipe = Program.LeaderPipe,
        LeaderSocket = Program.LeaderSocket,
        PrivateOnly = !Program.UseMockAgent && Program.UseLeader,
        PrivateEndpoint = !Program.UseMockAgent && Program.UseLeader
            ? GrokPrivateLeaderSupervisor.Shared.TryGetRunningPipeAddress()
            : null,
    };

    /// <summary>关闭一个运行时的连接与归属（不碰页签 / 选中态）：先让 leader 关闭会话，再释放归属并停连接。</summary>
    private async Task TeardownSessionRuntimeAsync(SessionRuntime runtime, WorkspaceState owner,
        string closeReason, string abortReason)
    {
        // 会话关闭后它的运行时不再存在，绑定在它上面的复核回路必须一起停（按会话属主工作区）。
        owner.ReviewLoop?.AbortIfSession(runtime.SessionKey, abortReason);
        // C-19 / C-20：先解绑会话事件，再走 leader 关闭 / 释放、停进程、封口释放队列、退订行集合。
        UnhookSession(runtime);
        // 关闭顺序：先 session/close（1500 ms 上限），再释放归属，再停连接（设计 2026-12-18 §5.2）。
        await CloseLeaderSessionIfOwnedAsync(runtime, closeReason).ConfigureAwait(false);
        ReleaseLeaderSession(runtime);
        runtime.ProcessLease?.Dispose();
        runtime.ProcessLease = null;
        try { await runtime.Session!.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
        try { await runtime.Session!.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        // 未应用的更新与它的溢出文件一起收尾（进程停了不会再有人消费）。
        runtime.ClosePendingUpdates();
        try
        {
            await _ui.InvokeAsync(() =>
            {
                UnregisterRuntime(owner, runtime);
                // 历史只有 Grok 源文件一份：丢掉游标即可，没有会话内副本要清理。
                runtime.ResetTranscript();
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 调度器不可用（窗口已关闭）：不跨线程改会话集合；关窗路径不再调用 UnregisterRuntime，
            // 只做线程安全的收尾并吞掉异常。
            try
            {
                Stream.DiscardPendingAppends(runtime);
                Stream.ForgetUnreadPendingFor(runtime);
                runtime.DetachRows();
                runtime.ResetTranscript();
            }
            catch (Exception)
            {
                // 收尾尽力而为，不把异常抛回关闭链。
            }
        }
    }
    /// <summary>删除历史会话前关闭本窗口里打开的运行时（跨工作区按自有集合移除）。</summary>
    private async Task CloseSessionRuntimeForDeleteAsync(SessionRuntime runtime)
    {
        var owner = runtime.Workspace ?? _state;
        if (ReferenceEquals(owner, _state))
        {
            var tab = SessionTabs.FirstOrDefault(t => t.LocalId == runtime.LocalId)
                      ?? new SessionTabRow(runtime.LocalId, runtime.TrajectoryTitle);
            await CloseSessionTabAsync(tab).ConfigureAwait(true);
            return;
        }
        // UnregisterRuntime 由 TeardownSessionRuntimeAsync 在 UI 线程统一调用，这里不重复。
        await TeardownSessionRuntimeAsync(runtime, owner, "delete", "SESSION_DELETED").ConfigureAwait(false);
        await StopServicesIfIdleAsync(owner).ConfigureAwait(false);
        try
        {
            await _ui.InvokeAsync(() =>
            {
                RefreshSessionTabsFor(owner);
                Host?.NotifyChanged();
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 调度器不可用（窗口已关闭）：不跨线程改页签集合，只做线程安全的收尾并吞掉异常。
            try
            {
                runtime.DetachRows();
                runtime.ResetTranscript();
            }
            catch (Exception)
            {
                // 收尾尽力而为，不把异常抛回删除链。
            }
        }
    }

    /// <summary>
    /// 离场会话收下草稿、滚动与页头状态；切会话与切 Super 表面共用同一口径。
    /// 调用时输入栏必须仍显示该会话（<see cref="ChatSurface"/> 指向它）。
    /// </summary>
    private void CaptureLeavingState(SessionRuntime runtime)
    {
        SuperSurfaceRouting.Capture(runtime, new SurfaceSnapshot(
            InputText, AtBottom, StatusPill, StatusText, StatusState,
            UsageText, IsBusy, ActiveSessionTitle, Composer.TurnUsage));
        // id 以 ACP 连接返回的为准；页头文本可能已被 agent 推来的标题替换。
        if (runtime.Session?.SessionId is { Length: > 0 } sessionId) runtime.SetSessionId(sessionId);
    }

    /// <summary>
    /// 切到某个会话：只换视图，连接与会话流留在原处继续收流。
    /// 页签（<see cref="ActivateSessionTab"/>）、左栏（<see cref="ActivateAgent"/>）、历史、CLI goto 与
    /// 从 Super 表面点回会话都汇到这一处；换输入栏统一走 <see cref="ProjectSessionSurface"/>。
    /// </summary>
    public void ActivateSession(SessionRuntime runtime)
    {
        if (!_sessionRuntimes.Contains(runtime)) return;
        if (!CanActivateSession(runtime)) return;
        if (runtime.Reclaimed)
        {
            _ = RehydrateSessionAsync(runtime);
            return;
        }
        if (runtime.HibernationReleased) _ = EnsureHibernatedRestoredAsync(runtime);
        StartTrace.Mark($"session.activate {runtime.LocalId} title={runtime.TrajectoryTitle}");
        // 点任何工作区会话都离开 Super 表面；Super 的草稿 / 滚动在换输入栏之前收下。
        var wasSuper = _superSurfaceActive;
        // 切换 _activeSession 前先把旧活动会话合并的尾追加落完。
        Stream.FlushPendingAppends();
        DeactivateSuperSurface();
        if (ReferenceEquals(runtime, _activeSession))
        {
            if (wasSuper)
            {
                // 从 Super 表面点回当前工作区会话：与普通切会话同一条投影。草稿 / 待发图片 / 队列 /
                // 输入历史都换成这条会话自己的，Super 的半句话不会留在它的输入框里。
                ProjectSessionSurface(runtime);
                SessionViewChanged?.Invoke(runtime);
            }
            RefreshSessionTabs();
            return;
        }
        // 真正切走旧会话时才清它的未读待补计条目；重复激活当前会话不能清掉刚登记的流式行。
        if (_activeSession is { } previous) Stream.ForgetUnreadPendingFor(previous);

        if (_activeSession is { } old && !wasSuper)
        {
            // 从 Super 表面切来时 ACP 那份草稿 / 状态在切走那一刻已经写过，不能拿 Super 的输入覆盖它。
            CaptureLeavingState(old);
            // 后台会话只留最近一段：切回来仍能接着往上翻，旧画面不再占着整份正文与工具输出。
            old.TrimInactive();
        }
        else if (_activeSession is { } inactive)
        {
            inactive.TrimInactive();
        }

        _activeSession = runtime;
        // 旁观条目属于会话：换会话时上一份「已移除」记录与选中项一并作废。
        _dismissedSpectators.Clear();
        SelectedSpectatorId = null;
        if (_state.Runtime is not null) RebuildSpectators();
        UiMessages.SessionActivated(runtime.Workspace?.Cwd ?? _state.Cwd, runtime.LocalId, runtime.Session!.SessionId);
        ProjectSessionSurface(runtime);
        RefreshSessionTabs();
        SessionViewChanged?.Invoke(runtime);
    }

    /// <summary>
    /// 把一个工作区会话投影到中栏 / 输入栏 / 页头：普通切会话与从 Super 点回同一会话共用这一份收口。
    /// 输入栏必须经 <see cref="SuperSurfaceRouting.EnterComposer"/> 换面，否则 Super 的草稿会留在
    /// 工作区会话的输入框里、回车发错目标，并在下次切走时覆盖该会话自己的草稿。
    /// </summary>
    private void ProjectSessionSurface(SessionRuntime runtime)
    {
        Stream.ForgetUnreadPendingExcept(runtime);
        _session = runtime.Session;
        // C-23：唤醒时目标不在前台，草稿挂起到切回目标再补写（其它会话不被覆盖）。
        HibernationDraftRouting.ApplyPending(runtime, _pendingHibernationDrafts);
        // 草稿 / 待发图片 / 浮层都按会话换：输入框恢复这条会话自己的内容，A 的半句话不会发到 B。
        SuperSurfaceRouting.EnterComposer(Composer, runtime);
        PaletteOpen = false;
        if (GoalOpen) GoalOpen = false;
        OnPropertyChanged(nameof(HasSession));
        // 目标会话的用量重新投影；没有记录时回到 0，实时门控也从这一刻重新起算。
        Composer.ResetLiveUsageGate();
        SetTurnUsage(runtime.TurnUsage);
        // 分母也跟着会话走：A 的模型窗口不能拿来当 B 的分母。
        Composer.SetContextWindow(runtime.ContextWindowTokens ?? runtime.Session!.ContextWindowTokens);
        // 输入队列按会话分开：切会话时输入框下的排队条换成目标会话自己的队列。
        Composer.AdoptQueue(runtime.Queue);
        runtime.LastUsedAt = DateTimeOffset.UtcNow;
        PlanEntries = runtime.PlanEntries;
        PlanSummary = runtime.PlanSummary;
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(DisplayRows));
        OnPropertyChanged(nameof(IsTranscriptEmpty));
        NotifyEarlierChanged();
        NotifyGoalChanged();
        NotifyOrchestratorPanel();
        SessionText = string.IsNullOrEmpty(runtime.SessionId) ? runtime.LocalId : runtime.SessionId;
        ActiveSessionTitle = runtime.Title;
        ApplyRuntimeStatus(runtime);

        Composer.ReplaceModels(runtime.Session is { } session ? session.Models : [], runtime);
        ProjectCommands(runtime.Commands);
        SyncSessionAgent(runtime);
        Composer.CloseSlash();

        RefreshTrajectory();
        runtime.Unread = 0;
        UnreadCount = 0;
        AtBottom = runtime.AtBottom;
        // 切到 / 切离一个正在回放的会话：浮条跟着当前会话走。
        UpdateReplayBanner();
        RefreshAutomationTurnMarker();
    }

    /// <summary>
    /// agent 上报的会话窗口变化：记在会话上（切回来仍是准的），当前会话立即换分母。
    /// agent 不支持该扩展时 <paramref name="tokens"/> 为 null，分母回落缺省 250000。
    /// </summary>
    private void ApplySessionContextWindow(SessionRuntime runtime, int? tokens)
    {
        runtime.ContextWindowTokens = tokens is { } n && n > 0 ? (int?)n : null;
        if (!ProjectsToComposer(runtime)) return;
        Composer.SetContextWindow(runtime.ContextWindowTokens);
    }

    /// <summary>
    /// 没有活动会话时的页头状态：冷启动（空工作区，未起过 agent）与关闭最后一个会话共用这一份文案，
    /// 避免页头长期停在「启动中」、额度胶囊长期停在「额度读取中…」。
    /// </summary>
    private void SetIdleStatus()
    {
        StatusPill = "Ready";
        StatusText = "No open session";
        StatusState = "ready";
        QuotaText = "Not connected";
        QuotaTooltip = "Subscription usage: read after the agent starts";
    }

    /// <summary>把运行时的状态档映射到页头（只对中栏当前表面调用）。</summary>
    public void ApplyRuntimeStatus(SessionRuntime runtime)
    {
        if (!ReferenceEquals(runtime, ChatSurface)) return;
        StatusPill = runtime.StatusPill;
        StatusText = runtime.StatusText;
        StatusState = runtime.StatusState;
        UsageText = runtime.UsageText;
        IsBusy = runtime.Busy;
        Workbench.RefreshAgentRunPage();
    }

    /// <summary>
    /// 左栏「打开的会话」标签：标题 / 运行态 / 未读。行序是本地 id 的字母序
    /// （`session-2` 在 `session-10` 前），点击会话只换视图，列表位置不动。
    /// </summary>
    private void RefreshSessionTabs()
    {
        RefreshSessionTabsFor(_state);
        RefreshAgentAvailability();
        OnPropertyChanged(nameof(HasSessionTabs));
        // 多工作区同屏：agent 列表一变，宿主刷新左栏的「工作区 → agent」树。
        Host?.NotifyChanged();
    }

    /// <summary>重建某个工作区的会话标签行；后台工作区的变化写它自己那份集合。</summary>
    /// <summary>
    /// 就地刷新标签行：同一 LocalId 复用原行对象，只更新显示字段。
    /// 旧实现每次清空重填，标签条整体重建，左栏 agent 列表也跟着换一批对象，
    /// 会话切换与忙碌态更新都要白付一次整表布局。
    /// </summary>
    private void RefreshSessionTabsFor(WorkspaceState state)
    {
        var tabs = state.SessionTabs;
        var existing = new Dictionary<string, SessionTabRow>(tabs.Count, StringComparer.Ordinal);
        foreach (var row in tabs) existing[row.LocalId] = row;

        var ordered = state.Sessions
            .OrderBy(r => r.LocalId, SessionLocalIdComparer.Instance)
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            var runtime = ordered[i];
            if (!existing.TryGetValue(runtime.LocalId, out var row))
            {
                row = new SessionTabRow(runtime.LocalId, runtime.TrajectoryTitle);
                existing[runtime.LocalId] = row;
                tabs.Insert(Math.Min(i, tabs.Count), row);
            }
            var at = tabs.IndexOf(row);
            if (at != i) tabs.Move(at, i);

            row.WorkspacePath = state.Cwd;
            row.Title = runtime.TrajectoryTitle;
            row.IsActive = ReferenceEquals(runtime, state.ActiveSession);
            row.IsBusy = runtime.Busy;
            row.Unread = runtime.Unread;
            row.Status = runtime.Reclaimed
                ? "Reclaimed"
                : runtime.Busy
                    ? "Running"
                    : runtime.StatusState == "error"
                        ? "Error"
                        : runtime.SlotRole == "worker" ? "Listening" : "Idle";
            row.SlotBadge = runtime.SlotRole switch
            {
                "master" => "Master",
                "worker" => runtime.SlotName,
                _ => "",
            };
            row.Tip = runtime.SessionId.Length > 0
                ? $"{runtime.LocalId} · {runtime.SessionId}"
                : runtime.LocalId;
            ApplyDispatchReportState(row, state.Cwd, runtime.LocalId);
        }

        // 已关闭的会话语义行从尾部删（前面已按新顺序排好）。
        for (var i = tabs.Count - 1; i >= ordered.Count; i--) tabs.RemoveAt(i);
    }

    /// <summary>只刷新一条会话标签（后台流式更新时不重建整个列表）。</summary>
    private void UpdateSessionTab(SessionRuntime runtime)
    {
        if (!_state.Sessions.Contains(runtime))
        {
            // 后台工作区的会话：本地 id 在各工作区会重名，按 id 查会命中当前工作区的行。
            var owner = _host?.Residents.Values.FirstOrDefault(s => s.Sessions.Contains(runtime));
            if (owner is not null) RefreshSessionTabsFor(owner);
            return;
        }
        var row = SessionTabs.FirstOrDefault(t => t.LocalId == runtime.LocalId);
        if (row is null)
        {
            RefreshSessionTabs();
            return;
        }
        row.Title = runtime.TrajectoryTitle;
        row.IsActive = ReferenceEquals(runtime, _activeSession);
        row.IsBusy = runtime.Busy;
        row.Unread = runtime.Unread;
        row.SlotBadge = runtime.SlotRole switch
        {
            "master" => "Master",
            "worker" => runtime.SlotName,
            _ => "",
        };
        row.Status = runtime.Reclaimed
            ? "Reclaimed"
            : runtime.Busy
                ? "Running"
                : runtime.StatusState == "error"
                    ? "Error"
                    : runtime.SlotRole == "worker" ? "Listening" : "Idle";
        ApplyDispatchReportState(row, runtime.Workspace?.Cwd ?? _state.Cwd, runtime.LocalId);
    }

    /// <summary>左栏点会话标签：切视图（后台会话继续收流）；别的工作区的标签交给宿主切过去。</summary>
    [RelayCommand]
    private void ActivateSessionTab(SessionTabRow? tab)
    {
        if (tab is null) return;
        // 面板路由 §5.5：页签是导航动作，先回 Conversation。
        ShowMainPanel(MainPanel.Conversation);
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == tab.LocalId);
        if (runtime is not null)
        {
            ActivateSession(runtime);
            return;
        }
        // 左栏树是跨工作区的：点别的工作区的 agent 时当前工作区里当然找不到它，
        // 交给宿主先切工作区再按 LocalId 激活（与 OpenAgent 同一条路径），不能静默无反应。
        if (!string.IsNullOrEmpty(tab.WorkspacePath)
            && !string.Equals(tab.WorkspacePath, Cwd, StringComparison.OrdinalIgnoreCase))
        {
            StartTrace.Mark($"agent.open.cross {tab.LocalId} ws={tab.WorkspacePath}");
            AgentOpenRequested?.Invoke(tab.WorkspacePath, tab.LocalId);
        }
    }

    /// <summary>关闭一个会话：终止它的 ACP 进程并释放运行时；活动会话关闭后选邻居。</summary>
    [RelayCommand]
    private async Task CloseSessionTabAsync(SessionTabRow? tab)
    {
        if (tab is null) return;
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == tab.LocalId);
        if (runtime is null)
        {
            // 同上：别的工作区的标签关闭走宿主（切过去再按 LocalId 关），
            // 否则跨工作区标签的 × 点了没有任何效果。
            if (!string.IsNullOrEmpty(tab.WorkspacePath)
                && !string.Equals(tab.WorkspacePath, Cwd, StringComparison.OrdinalIgnoreCase))
            {
                AgentCloseRequested?.Invoke(tab.WorkspacePath, tab.LocalId);
            }
            return;
        }

        var index = _sessionRuntimes.IndexOf(runtime);
        _sessionRuntimes.Remove(runtime);
        // 会话关闭后它的运行时不再存在，绑定在它上面的复核回路必须一起停（按会话属主工作区）。
        var owner = runtime.Workspace ?? _state;
        if (runtime.SlotRole.Length > 0)
            MasterWorkerStore.ReleaseSession(MasterWorkerStore.NormalizeRoot(owner.Cwd), runtime.LocalId, runtime.SessionId);
        await TeardownSessionRuntimeAsync(runtime, owner, "closeTab", "SESSION_CLOSED").ConfigureAwait(false);
        await StopServicesIfIdleAsync(owner).ConfigureAwait(true);

        Post(() =>
        {
            if (ReferenceEquals(runtime, _activeSession))
            {
                var next = _sessionRuntimes.Count == 0
                    ? null
                    : _sessionRuntimes[Math.Clamp(index, 0, _sessionRuntimes.Count - 1)];
                if (next is not null)
                {
                    _activeSession = null;
                    ActivateSession(next);
                }
                else
                {
                    _activeSession = null;
                    _session = null;
                    OnPropertyChanged(nameof(Rows));
                    OnPropertyChanged(nameof(DisplayRows));
                    OnPropertyChanged(nameof(HasSession));
                    SessionText = "";
                    ActiveSessionTitle = "";
                    SetIdleStatus();
                    RefreshAutomationTurnMarker();
                }
            }
            RefreshSessionTabs();
            AddAction("Closed session " + runtime.TrajectoryTitle, "agent", "Session closed");
        });
    }

    /// <summary>
    /// session/new 的 MCP 列表：内置端点按角色过滤后在前，预设 <c>mcpServers</c> 追加在后，
    /// 同名（忽略大小写）以内置为准，避免 agent 侧出现两个同名服务器。
    /// </summary>
    /// <param name="workspace">发起建会话的工作区：MCP 开关取它的运行时。</param>
    /// <param name="role">primary | worker-readonly | worker-full。</param>
    /// <param name="agent">按哪个预设过滤（恢复已回收会话时传原预设，不读页头当前选择）。</param>
    public IReadOnlyList<JsonObject> BuildSessionMcpServers(WorkspaceState workspace, string role,
        AgentPreset? agent = null)
    {
        agent ??= workspace.SelectedAgent;
        var services = workspace.Runtime ??= BuildRuntime(workspace);
        if (Coax.Acp.Remote.SshRemote.IsActive)
        {
            // SSH 远端会话访问不到本机 127.0.0.1：经 ssh -R 反向转发暴露 chatacp-todo（TODO 派发会话
            // 必须能调 todo_complete），主从工作区 Master 会话再额外暴露 chatacp-master；
            // 其余本机 MCP 端点仍不下发。
            var remoteBase = services.EnsureRemoteMcpUrl();
            if (remoteBase is null) return [];
            var remoteNames = new List<string> { "chatacp-todo" };
            if (role == "master" && MasterWorkerStore.IsEnabled(workspace.Cwd))
                remoteNames.Add("chatacp-master");
            return services.Surface.FilterServers(
                    services.Mcp.BuildMcpServers(remoteNames, role, remoteBase), role)
                .Where(server => AllowedForAgent(Json.StrOf(server, "name"), agent))
                .ToList();
        }
        var servers = services.Surface.FilterServers(
                services.Mcp.BuildMcpServers(WantedMcpNames(workspace, role), role), role)
            .Where(server => AllowedForAgent(Json.StrOf(server, "name"), agent))
            .ToList();
        var preset = agent?.McpServers;
        var merged = new List<JsonObject>(servers);
        var names = new HashSet<string>(
            servers.Select(s => Json.StrOf(s, "name") ?? "").Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        if (preset is not null)
        {
            foreach (var server in preset)
            {
                var name = Json.StrOf(server, "name") ?? "";
                if (name.Length > 0 && !names.Add(name)) continue;
                merged.Add(server.DeepClone().AsObject());
            }
        }
        // 计算机操作（dsh 桌面版 cua-mcp）：只给 primary / master 挂，worker 不操作整机桌面。
        if (role is "primary" or "master") AppendComputerUseServer(merged, services.Mcp);
        return merged;
    }

    /// <summary>
    /// 本次会话真正要下发的内置端点：关掉的索引 / 关掉或不可派的 worker 池不再挂空端点。
    /// agent 与 role 的过滤仍由 <see cref="McpToolSurface.FilterServers"/> 与 per-agent 白名单负责。
    /// </summary>
    private IReadOnlyList<string> WantedMcpNames(WorkspaceState workspace, string role = "primary")
    {
        var names = new List<string> { "chatacp-tools", "chatacp-context" };
        var workersEnabled = _agentsConfig.GetBool("workers", "enabled") ?? true;
        var injectToPrimary = _agentsConfig.GetBool("workers", "injectMcpToPrimary") ?? true;
        var allowSpawn = _agentsConfig.GetBool("workers", "allowWorkerSpawn") ?? false;
        if (workersEnabled && (injectToPrimary || allowSpawn)) names.Add("chatacp-workers");
        // TODO 自动驾驶工具面只下发 primary（worker 身份按写工具拒绝）。
        names.Add("chatacp-todo");
        // 主从工作区工具面只下发 Master 会话，且工作区必须处于主从模式。
        if (role == "master" && MasterWorkerStore.IsEnabled(workspace.Cwd))
            names.Add("chatacp-master");
        return names;
    }

    /// <summary>
    /// per-agent 的内置 MCP 白名单：<c>mcpTools</c> 管 chatacp-tools，<c>mcpWorkers</c> 管 chatacp-workers；
    /// 未写（null）时沿用全局注入规则。
    /// </summary>
    private static bool AllowedForAgent(string? name, AgentPreset? agent)
    {
        if (agent is null || string.IsNullOrEmpty(name)) return true;
        return name switch
        {
            "chatacp-tools" => agent.McpTools ?? true,
            "chatacp-workers" => agent.McpWorkers ?? true,
            _ => true,
        };
    }

    private GrokSessionOptions BuildProfile(WorkspaceState workspace, AgentPreset? agentOverride = null)
    {
        // 本地覆盖项：`--agent-path` 替换 grok 可执行文件，`--mock` 换成 Coax.MockAgent
        // （零额度回归）；两者都沿用 grok 系的参数面。
        var executable = Program.AgentPath;
        if (executable is null && Program.UseMockAgent) executable = Program.ResolveMockAgent();
        var remote = Coax.Acp.Remote.SshRemote.Current is { IsConnected: true } ssh ? ssh : null;

        // 页头选中的预设：grok 系走 grok 的参数面（含决策 §11-6 的 --no-leader 与模型/强度开关），
        // 其余按 agents.json 的原样命令行启动（`kimi acp`、`codex-acp`、`agy_acp_server.exe`）。
        // 恢复旧会话时由调用方传入原预设，不跟随当前下拉。
        var preset = agentOverride ?? workspace.SelectedAgent;
        var verbatim = preset is not null
            && !string.Equals(preset.Id, LocalAgentId, StringComparison.Ordinal)
            && !string.Equals(preset.Id, "grok", StringComparison.Ordinal);
        if (!verbatim && executable is null) executable = preset?.Command;
        if (executable is null && remote is not null) executable = remote.Profile.GrokExecutable;

        // 需求 2（2026-12-04）：Grok 系改用自带文件工具并由 tool_call_update 回报结果，
        // 默认不再声明 / 服务 ACP 反向 fs；agents.json 显式写 acpFsBridge 时仍按预设能力位（对照实验）。
        var fs = preset?.FsBridge is { Length: > 0 }
            ? preset.FsBridgeCaps
            : verbatim ? (Read: true, Write: true) : (Read: false, Write: false);
        // 发起方工作区的强度 / cwd：等待进程额度期间用户切走，也不会拿另一个工作区的选择起进程。
        var effortId = ReferenceEquals(workspace, _state)
            ? Composer.EffortId
            : workspace.ActiveSession?.EffortId ?? workspace.EffortId;

        return new GrokSessionOptions
        {
            Cwd = workspace.Cwd,
            ExecutablePath = verbatim ? null : executable,
            CommandOverride = verbatim ? preset!.Command : null,
            ArgsOverride = verbatim ? preset!.Args : [],
            // 预设自带的 env（Agy 的 Gemini 端点等）；grok 的那份由 grok 分支自己设。
            ExtraEnv = verbatim ? preset!.Env : new Dictionary<string, string>(),
            // per-agent 的 acpFsBridge：never / readOnly / writeOnly / always 直接落到能力位。
            FsBridgeEnabled = fs is not (false, false),
            FsBridgeRead = fs.Read,
            FsBridgeWrite = fs.Write,
            // 设置里切回确认模式时必须同步去掉 --always-approve（附录 B-5）。
            AlwaysApprove = !ApprovalAskMode,
            WriteGuardEnabled = WriteGuardEnabled,
            // 重启后沿用用户在 composer 里选的强度（会话级选项本身不跨进程保留）。
            ReasoningEffort = effortId,
            TerminalSink = AgentTerminals,
            TerminalWorkspaceId = workspace.WorkspaceId,
            TerminalWorkspaceName = WorkspaceRuntime.WorkspaceLabel(workspace.Cwd),
            // 私有 leader 只对 grok 系生效；verbatim 预设（kimi/codex）不认这条通道。
            LeaderEnabled = !verbatim && !Program.UseMockAgent && Program.UseLeader,
            LeaderPipe = remote is null ? Program.LeaderPipe : null,
            LeaderSocket = remote is null ? Program.LeaderSocket : null,
            // SSH 远端模式：leader / stdio 都在远端主机，经 SshRemote 接入。
            Remote = remote,
            LeaderSupervisor = remote is null && !verbatim && !Program.UseMockAgent && Program.UseLeader
                ? Coax.Acp.Leader.GrokPrivateLeaderSupervisor.Shared
                : null,
            // §4-7：agent 进程由 Coax.AcpHost 持有；宿主缺失时 GrokSession 自己回退 stdio。
            HostTransport = remote is null && AcpHostTransport.Available,
            Log = message => Post(() => AddLog(message, "agent")),
        };
    }

    private void Hook(SessionRuntime runtime)
    {
        var session = runtime.Session!;
        var unhooks = runtime.SessionUnhooks ??= [];

        // 更新先入队再按批应用：历史回放一次推上万条，逐条 Post 会占满 Normal 优先级的
        // UI 线程队列，输入与渲染都排不上（载入期间整个窗口像卡死）。
        Action<GrokUpdate> onUpdate = update => runtime.Controller!.Enqueue(update);
        session.Update += onUpdate;
        unhooks.Add(() => session.Update -= onUpdate);

        Action<GrokSessionNotification> onNotification = note => Post(() => ApplyNotification(note, runtime));
        session.SessionNotification += onNotification;
        unhooks.Add(() => session.SessionNotification -= onNotification);

        // 子代理子会话的流（C1）：只进子代理卡片。走 Post 与通知同一队列，保证 spawn 先于子流落地。
        Action<string, GrokUpdate> onChildUpdate = (childSessionId, update) =>
            Post(() => ApplyChildUpdate(runtime, childSessionId, update));
        session.ChildSessionUpdate += onChildUpdate;
        unhooks.Add(() => session.ChildSessionUpdate -= onChildUpdate);

        // 分母随 agent 上报的窗口走（模型元数据 / _x.ai/session/info 的 override）。
        Action<int?> onContextWindow = tokens => Post(() => ApplySessionContextWindow(runtime, tokens));
        session.ContextWindowChanged += onContextWindow;
        unhooks.Add(() => session.ContextWindowChanged -= onContextWindow);
        ApplySessionContextWindow(runtime, session.ContextWindowTokens);

        Action<string, JsonObject> onVendor = (method, payload) =>
            Post(() =>
            {
                // ChatACP 把 prompt_complete 与 turn_completed 同义：wake 回合的另一种终态。
                if (method == GrokProtocol.Vendor.PromptComplete)
                {
                    ReleaseWakeTurn(runtime,
                        Json.StrOf(payload, "promptId") ?? Json.StrOf(payload, "prompt_id"),
                        Json.StrOf(payload, "stop_reason") ?? Json.StrOf(payload, "stopReason"));
                }
                AddLog($"{method} {Summarize(payload)}", "vendor");
            });
        session.VendorNotification += onVendor;
        unhooks.Add(() => session.VendorNotification -= onVendor);

        Action<IReadOnlyList<GrokModelInfo>> onModels = models => Post(() =>
        {
            // 分母按「上报值 ?? 模型元数据」重投影（含后台会话的缓存）：agent 不答
            // session/info 时，模型目录一变就得靠这一层把环从缺省 250,000 拉回模型窗口。
            ApplySessionContextWindow(runtime, session.ContextWindowTokens);
            if (!ProjectsToComposer(runtime)) return;
            Composer.ReplaceModels(models, runtime);
        });
        session.ModelsChanged += onModels;
        unhooks.Add(() => session.ModelsChanged -= onModels);

        Action onConfig = () => Post(() =>
        {
            if (!ReferenceEquals(runtime, _activeSession)) return;
            // 推理强度取值域与当前值随 config_option_update 漂移（其它端改动 / 切换后落定）。
            Composer.SyncModelMeta();
        });
        session.SessionConfigChanged += onConfig;
        unhooks.Add(() => session.SessionConfigChanged -= onConfig);

        Action<IReadOnlyList<GrokLiveSession>> onLive = live => _ = RefreshSessionsAsync(runtime.Workspace);
        session.LiveSessionsChanged += onLive;
        unhooks.Add(() => session.LiveSessionsChanged -= onLive);

        Action<GrokFileWriteEvent> onFileWritten = written => Post(() =>
        {
            // 写盘台账归会话所属工作区：后台会话的写盘不能记进当前工作区的待审列表。
            var state = runtime.Workspace ?? _state;
            if (state.Runtime?.Changes is not { } tracker) return;
            var entry = tracker.Record(written);
            if (ReferenceEquals(state, _state))
            {
                OnPropertyChanged(nameof(HasChanges));
                OnPropertyChanged(nameof(ChangeTitle));
            }
            AddLog($"写盘 {entry.FileName} (+{entry.Added} -{entry.Removed})", "write");
        });
        session.FileWritten += onFileWritten;
        unhooks.Add(() => session.FileWritten -= onFileWritten);

        Action<GrokPermissionRequest> onPermission = request => Post(() =>
        {
            // 前台会话照旧直接出卡；后台会话把卡写进它自己的会话流并记未读。
            // 跨工作区的会话不在当前会话列表里，ActivateSession 无法切过去，绝不能把审批落到当前 Rows。
            if (ReferenceEquals(runtime.Workspace, _state) && !ReferenceEquals(runtime, _activeSession))
                ActivateSession(runtime);
            ShowPermissionCard(runtime, request);
        });
        session.PermissionRequested += onPermission;
        unhooks.Add(() => session.PermissionRequested -= onPermission);

        Action<int?> onProcessExited = code => Post(() =>
        {
            runtime.Busy = false;
            DisarmWakeHold(runtime);
            // E1：空闲 / 超额回收是我们自己停的进程，不能把它记成错误状态。
            if (runtime.Reclaimed)
            {
                RefreshSessionTabs();
                return;
            }
            runtime.StatusPill = "Error";
            runtime.StatusText = $"Agent process exited (code={code?.ToString() ?? "null"})";
            runtime.StatusState = "error";
            if (ReferenceEquals(runtime, _activeSession))
            {
                StatusPill = runtime.StatusPill;
                StatusText = runtime.StatusText;
                StatusState = runtime.StatusState;
                IsBusy = false;
            }
            RefreshSessionTabs();
            NotifyAttention(runtime, "error");
        });
        session.ProcessExited += onProcessExited;
        unhooks.Add(() => session.ProcessExited -= onProcessExited);

        session.PermissionSelector = request => RequestPermissionAsync(runtime, request);
        session.ElicitationHandler = parameters => RequestElicitationAsync(runtime, parameters);
        session.AskUserQuestionHandler = parameters => RequestAskUserQuestionAsync(runtime, parameters);
        session.ExitPlanModeHandler = parameters => RequestExitPlanModeAsync(runtime, parameters);
        unhooks.Add(() =>
        {
            session.PermissionSelector = null;
            session.ElicitationHandler = null;
            session.AskUserQuestionHandler = null;
            session.ExitPlanModeHandler = null;
        });

        Action<string?> onInteractionResolved = toolCallId =>
            Post(() => DismissInteractionCard(runtime, toolCallId));
        session.InteractionResolved += onInteractionResolved;
        unhooks.Add(() => session.InteractionResolved -= onInteractionResolved);

        Action onLeaderReconnecting = () => Post(() =>
        {
            AddLog($"leader 会话 {runtime.Session!.SessionId} 连接断开，正在重连（新消息排队）", "agent");
            runtime.StatusPill = "Reconnecting";
            runtime.StatusText = "Leader connection lost; reconnecting";
            runtime.StatusState = "running";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        });
        session.LeaderReconnecting += onLeaderReconnecting;
        unhooks.Add(() => session.LeaderReconnecting -= onLeaderReconnecting);

        Action onLeaderReconnected = () => Post(() =>
        {
            AddLog($"leader 会话 {runtime.Session!.SessionId} 已重连并重放（{runtime.Session!.LeaderAddress}）", "agent");
            runtime.StatusPill = "Ready";
            runtime.StatusText = "Leader connection restored";
            runtime.StatusState = "ready";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            // 重连期排队的新消息在这里补发（SendAsync 把重连当忙碌）。
            DrainQueueObserved(runtime);
        });
        session.LeaderReconnected += onLeaderReconnected;
        unhooks.Add(() => session.LeaderReconnected -= onLeaderReconnected);

        Action onLeaderReconnectGaveUp = () => Post(() =>
        {
            AddLog($"leader 会话 {runtime.Session!.SessionId} 重连预算耗尽，会话不可用", "error");
            runtime.Busy = false;
            DisarmWakeHold(runtime);
            runtime.StatusPill = "Error";
            runtime.StatusText = "Leader reconnect failed";
            runtime.StatusState = "error";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            RefreshSessionTabs();
        });
        session.LeaderReconnectGaveUp += onLeaderReconnectGaveUp;
        unhooks.Add(() => session.LeaderReconnectGaveUp -= onLeaderReconnectGaveUp);

        // §4-7：agent 宿主进程退出只影响子进程，界面进程按退避重启宿主并回载会话。
        Action onHostReconnecting = () => Post(() =>
        {
            AddLog($"会话 {runtime.Session!.SessionId} 的 agent 宿主已退出，正在重启并回载（新消息排队）", "agent");
            runtime.StatusPill = "Recovering";
            runtime.StatusText = "Agent host exited; recovering";
            runtime.StatusState = "running";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        });
        session.HostReconnecting += onHostReconnecting;
        unhooks.Add(() => session.HostReconnecting -= onHostReconnecting);

        Action onHostReconnected = () => Post(() =>
        {
            AddLog($"会话 {runtime.Session!.SessionId} 的 agent 宿主已恢复", "agent");
            runtime.StatusPill = "Ready";
            runtime.StatusText = "Agent host recovered";
            runtime.StatusState = "ready";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            DrainQueueObserved(runtime);
        });
        session.HostReconnected += onHostReconnected;
        unhooks.Add(() => session.HostReconnected -= onHostReconnected);

        Action onHostReconnectGaveUp = () => Post(() =>
        {
            AddLog($"会话 {runtime.Session!.SessionId} 的 agent 宿主恢复预算耗尽，会话不可用", "error");
            runtime.Busy = false;
            DisarmWakeHold(runtime);
            runtime.StatusPill = "Error";
            runtime.StatusText = "Agent host recovery failed";
            runtime.StatusState = "error";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            RefreshSessionTabs();
        });
        session.HostReconnectGaveUp += onHostReconnectGaveUp;
        unhooks.Add(() => session.HostReconnectGaveUp -= onHostReconnectGaveUp);

        // 报文抓取一处分发：该会话自己的通道 + 归档文件（§4.13 与双跑对照基线）。
        // 通道按 LocalId 分开：并行会话的报文不再混进同一个「主会话」时间线。
        var channel = PrimaryChannelFor(runtime);
        Action<string, string> tap = (direction, raw) =>
        {
            // 后台工作区的主会话通道不在 Inspector 列表里：只归档，不攒内存。
            if (runtime.Workspace is { } owner && !ReferenceEquals(owner, _state)) return;
            OnWire(channel, direction, raw);
        };
        if (_wireLog is { } wireLog)
        {
            Action<string, string> archive = wireLog.Record;
            tap += (direction, raw) => archive(direction, raw);
        }
        session.WireTap = tap;
        unhooks.Add(() => session.WireTap = null);
    }

    public void UnhookSession(SessionRuntime runtime)
    {
        if (runtime.SessionUnhooks is { } unhooks)
        {
            foreach (var unhook in unhooks)
            {
                try { unhook(); } catch (Exception) { /* 会话可能已释放 */ }
            }
            unhooks.Clear();
        }
        if (runtime.Session is { } session) session.WireTap = null;
    }
    private void OnWire(string channel, string direction, string raw)
    {
        string method;
        try { method = (JsonNode.Parse(raw) as JsonObject)?["method"]?.GetValue<string>() ?? ""; }
        catch { method = ""; }
        if (method.Length == 0)
        {
            method = direction == "out" ? "result/error" : "notification";
        }
        // 含 error 的报文按 nx 的 error 行着色；其余入站报文是「阶段」行（`.ins-event-row[data-kind=phase]`）。
        var error = raw.Contains("\"error\"", StringComparison.Ordinal);
        var line = new WireLine(channel, NowClock(), direction == "out" ? "→" : "←", method,
            Truncate(raw, 400))
        {
            IsError = error,
            IsPhase = !error && direction != "out",
        };
        Post(() =>
        {
            Inspector.Append(line);
            ReverseRequestText = _session is null
                ? ""
                : string.Join("  ", _session.ReverseRequestCounts.Select(kv => $"{kv.Key}×{kv.Value}"));
        });
    }

    private static string NowClock() => DateTimeOffset.Now.ToString("HH:mm:ss");

    private async Task RestartAsync(string? prompt)
    {
        // Restart mutates session collections and composer projections; enter and stay on the UI thread.
        if (!_ui.CheckAccess())
        {
            await _ui.InvokeAsync((Func<Task>)(() => RestartAsync(prompt))).ConfigureAwait(false);
            return;
        }
        // 重启只作用于发起方工作区的当前会话：await 期间切走也不把清理 / 新会话落错地方。
        // Super 运行时是窗口级全局会话，不随工作区会话重启释放；关窗由 StopAgentMonitor 收尾。
        var workspace = _state;
        var old = workspace.ActiveSession;
        if (old is not null)
        {
            // 切换 agent：只有目标确实属于旧会话时才撤投影；别的会话的目标不能被顺手清掉。
            if (workspace.ReviewLoop?.ClearGoalIfSession(old.SessionKey, "AGENT_RESTART") == true)
                ClearGoalProjection(workspace);
            // 统一收口：先丢弃合并尾追加、解绑会话与行集合回调、清理行内存，再切换活动会话。
            Stream.DiscardPendingAppends(old);
            UnhookSession(old);
            old.ClosePendingUpdates();
            if (ReferenceEquals(workspace.ActiveSession, old)) workspace.ActiveSession = null;
            UnregisterRuntime(workspace, old);
            old.ReleaseRowsForDispose();
            old.ResetTranscript();
            // 旧运行时移出列表即不再使用：先让 leader 关闭，再释放归属与停连接（设计 2026-12-18 §5.3）。
            await CloseLeaderSessionIfOwnedAsync(old, "restart").ConfigureAwait(true);
            ReleaseLeaderSession(old);
            old.ProcessLease?.Dispose();
            old.ProcessLease = null;
            try { await old.Session!.StopAsync().ConfigureAwait(true); }
            catch { /* 进程可能已退出 */ }
            try { await old.Session!.DisposeAsync().ConfigureAwait(true); }
            catch { /* 同上 */ }
        }
        Post(() =>
        {
            // 台账清理归发起方工作区；界面刷新只在它仍是当前视图时做。
            workspace.Runtime?.Changes.Entries.Clear();
            if (!ReferenceEquals(workspace, _state)) return;
            OnPropertyChanged(nameof(Rows));
            OnPropertyChanged(nameof(DisplayRows));
            _toolRows.Clear();
            _assistantRow = null;
            _thoughtRow = null;
            _userRow = null;
            PlanEntries = [];
            PlanSummary = "";
            AddAction("Session restarted", "agent", "Session restarted");
            RefreshSessionTabs();
        });
        StartTrace.Mark("session.restart");
        await CreateSessionAsync(null, null, prompt, workspace: workspace).ConfigureAwait(true);
    }

}
