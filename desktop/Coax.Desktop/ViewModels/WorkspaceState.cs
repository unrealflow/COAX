using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 规划期的可取消句柄：卡片先出现，<see cref="OrchestratorService"/> 在计划通过校验后才启动。
/// </summary>
public sealed class OrchestratorPlanning
{
    public CancellationTokenSource Cts { get; } = new();
    public int RunId { get; init; }
}

/// <summary>
/// 一个工作区的状态与服务容器（§九「Workspace services」）。
/// 它不是 VM：没有会话流的绑定面，也不参与 <c>DataContext</c> 换绑。
/// 切工作区时窗口 VM 把当前字段写回这里、再把目标工作区的字段取出来
/// （见 <c>MainWindowViewModel.AttachWorkspace</c>），窗口的绑定对象始终是同一份。
/// 所有权：窗口持有布局、当前选择与提示的投影；本类持有工作区服务、会话集合与工作区草稿；
/// 执行状态（连接、回合、队列）归 <see cref="SessionRuntime"/>。恢复走字段直写，
/// 不经过属性 setter，因此不会隐式向 agent 发命令；投递这类应用层决策放在
/// <see cref="Services.CronReminderDelivery"/>，窗口只负责落实。
/// </summary>
public sealed class WorkspaceState
{
    public required string Cwd { get; init; }
    public required string WorkspaceId { get; init; }

    /// <summary>UI 调度边界：由组合根注入，面板 VM 构造时透传。</summary>
    public IUiDispatcher Ui { get; init; } = UiDefaults.Ui;

    // ── 工作区级服务（按需建运行时） ──
    public WorkspaceRuntime? Runtime;
    public ReviewLoopService? ReviewLoop;
    public Services.Orchestrator.OrchestratorService? Orchestrator;
    public OrchestratorPanelViewModel? OrchestratorCard;
    /// <summary>复核派发的取消句柄（用户细调打断复核时用；只由编排复核路径读写）。</summary>
    public CancellationTokenSource? OrchestratorReviewCts;
    /// <summary>编排启动时绑定的会话：规划 / 主任务 / 复核 / Goal 都投递给它，切标签不改变归属。</summary>
    public SessionRuntime? OrchestratorSession;
    /// <summary>
    /// 规划期状态：卡片在 <c>OrchestratorService.Start</c> 之前就可见，Stop / 普通发送必须能取消
    /// 在途的规划回合。CTS 取消会顺带 <c>session/cancel</c>；RunId 用来废弃迟到的旧规划结果。
    /// </summary>
    public OrchestratorPlanning? OrchestratorPlanning;
    /// <summary>编排 run 代次：每次启动 / 取消自增，旧代次的回包不得再启动服务。</summary>
    public int OrchestratorRunSeq;
    /// <summary>leader 会话归属仲裁（同 home 多进程时唯一权威放在磁盘上）。</summary>
    public LeaderSessionClaimStore? LeaderClaims;
    public required AutomationService Automation { get; init; }
    public required VpnService Vpn { get; init; }

    // 三个面板视图模型首次访问才建（构造本身不读盘，但事件订阅与绑定只在用到时建立）。
    // 探针 / 后台工作区可以用 init 共享已有实例。
    private FileTreeViewModel? _fileTree;
    private FileViewerViewModel? _fileViewer;
    private SourceControlViewModel? _sourceControl;

    public FileTreeViewModel FileTree
    {
        get
        {
            if (_fileTree is null)
            {
                Services.StartTrace.Mark("panel.create:filetree");
                _fileTree = new FileTreeViewModel(Cwd);
                _fileTree.IsFrozen = !IsActive;
            }
            return _fileTree;
        }
        init => _fileTree = value;
    }

    /// <summary>
    /// 已构造的文件树（不触发懒加载）。跨面板刷新（git 写操作 / 文件面板重新可见）只刷已经存在的树，
    /// 不会因为一次后台回调把面板建出来。
    /// </summary>
    internal FileTreeViewModel? FileTreeIfConstructed => _fileTree;

    public FileViewerViewModel FileViewer
    {
        get
        {
            if (_fileViewer is null)
            {
                Services.StartTrace.Mark("panel.create:fileviewer");
                _fileViewer = new FileViewerViewModel(Cwd, Ui);
            }
            return _fileViewer;
        }
        init => _fileViewer = value;
    }

    public SourceControlViewModel SourceControl
    {
        get
        {
            if (_sourceControl is null)
            {
                Services.StartTrace.Mark("panel.create:sourcecontrol");
                _sourceControl = new SourceControlViewModel(Cwd);
                _sourceControl.IsFrozen = !IsActive;
            }
            return _sourceControl;
        }
        init => _sourceControl = value;
    }

    /// <summary>三个面板的事件各自接线一次（首次用到该面板时）。</summary>
    internal bool FileTreeWired;
    internal bool FileViewerWired;
    internal bool SourceControlWired;

    /// <summary>
    /// 布局清单里本工作区的源代码管理折叠 / 视图状态：面板懒加载，恢复时先放这里，
    /// 首次接线再灌进 VM（不为了恢复布局把面板提前建出来）。
    /// </summary>
    internal ScmLayout? PendingScmLayout;

    /// <summary>已构造的源代码管理面板（不触发懒加载）；布局保存只在它存在时读状态。</summary>
    internal SourceControlViewModel? SourceControlIfConstructed => _sourceControl;

    // VPN / 自动化面板同样按首次访问构造：启动路径只建服务，不建面板视图模型。
    // 探针 / 后台工作区可以用 init 共享已有实例。
    private VpnPanelViewModel? _vpnPanel;
    private AutomationPanelViewModel? _automationPanel;

    public VpnPanelViewModel VpnPanel
    {
        get
        {
            if (_vpnPanel is null)
            {
                Services.StartTrace.Mark("panel.create:vpn");
                _vpnPanel = new VpnPanelViewModel(Vpn, Ui);
            }
            return _vpnPanel;
        }
        init => _vpnPanel = value;
    }

    /// <summary>自动化的构造需要窗口侧的「自动续跑 / 填入输入框」回调；由主视图模型注入工厂。</summary>
    public Func<AutomationPanelViewModel>? AutomationPanelFactory { get; set; }

    /// <summary>D4：该工作区是否是窗口当前显示的那个。切走的面板冻结后台刷新。</summary>
    internal bool IsActive;

    // ── TODO 工作区队列 ──
    private Services.Todo.TodoStore? _todoStore;

    /// <summary>
    /// TODO 持久化（<c>.vscode/.wci/todo/</c>）：与运行时里的调度器共用同一实例，
    /// 懒加载使「没有会话也能当持久面板用」。构造不读盘，首次 Load 才读。
    /// </summary>
    public Services.Todo.TodoStore TodoStore => _todoStore ??= new Services.Todo.TodoStore(Cwd);

    /// <summary>TODO 顶层页的视图模型；首次打开才建（工作区级内容，页面开合是窗口级主面板）。</summary>
    public TodoPageViewModel? TodoPage;

    /// <summary>PF1: idle minutes before an off-screen workspace releases its panels.</summary>
    internal const int HeavyPanelIdleMinutes = 10;

    /// <summary>PF1: last time this workspace was on screen; drives heavy-panel release.</summary>
    internal DateTime LastActiveUtc { get; set; } = DateTime.UtcNow;

    /// <summary>PF1: how many lazily-built panels currently hold resources.</summary>
    public int ConstructedPanelCount =>
        ( _fileTree is null ? 0 : 1) + (_fileViewer is null ? 0 : 1) +
        (_sourceControl is null ? 0 : 1) + (_vpnPanel is null ? 0 : 1) +
        (_automationPanel is null ? 0 : 1) + (TodoPage is null ? 0 : 1);

    public IReadOnlyList<string> ConstructedPanels()
    {
        var names = new List<string>(6);
        if (_fileTree is not null) names.Add("filetree");
        if (_fileViewer is not null) names.Add("fileviewer");
        if (_sourceControl is not null) names.Add("sourcecontrol");
        if (_vpnPanel is not null) names.Add("vpn");
        if (_automationPanel is not null) names.Add("automation");
        if (TodoPage is not null) names.Add("todo");
        return names;
    }

    /// <summary>D4：只冻结已构造的面板；未构造的等首次访问时按当时的活动性决定。</summary>
    internal void SetPanelsFrozen(bool frozen)
    {
        var panels = new IPaneFreezable?[]
        {
            _fileTree, _fileViewer, _sourceControl, _vpnPanel, _automationPanel, TodoPage,
        };
        foreach (var panel in panels)
            if (panel is not null) panel.IsFrozen = frozen;
        // 窗口级面板（页签集合 / 工作台 / Agent 运行页）随工作区一起冻结：它们在切走后
        // 只承载上一个工作区的残留状态，解冻时由各自的 IsFrozen setter 补一次投影。
        foreach (var panel in _windowPanels) panel.IsFrozen = frozen;
    }

    private readonly List<IPaneFreezable> _windowPanels = [];

    /// <summary>D4：窗口拥有的面板在首次切换时挂到这里，纳入同一冻结集合。</summary>
    internal void RegisterWindowPanels(params IPaneFreezable[] panels)
    {
        foreach (var panel in panels)
            if (!_windowPanels.Contains(panel)) _windowPanels.Add(panel);
    }

    /// <summary>D4 probe: "name=frozen|live" for every constructed panel.</summary>
    internal IReadOnlyList<string> FreezeStates()
    {
        var list = new List<string>(6);
        if (_fileTree is not null) list.Add("filetree=" + (_fileTree.IsFrozen ? "frozen" : "live"));
        if (_fileViewer is not null) list.Add("fileviewer=" + (_fileViewer.IsFrozen ? "frozen" : "live"));
        if (_sourceControl is not null) list.Add("sourcecontrol=" + (_sourceControl.IsFrozen ? "frozen" : "live"));
        if (_vpnPanel is not null) list.Add("vpn=" + (_vpnPanel.IsFrozen ? "frozen" : "live"));
        if (_automationPanel is not null) list.Add("automation=" + (_automationPanel.IsFrozen ? "frozen" : "live"));
        if (TodoPage is not null) list.Add("todo=" + (TodoPage.IsFrozen ? "frozen" : "live"));
        return list;
    }

    /// <summary>
    /// PF1: release lazily-built panels of a workspace that stayed off screen for
    /// <see cref="HeavyPanelIdleMinutes"/>. The getters rebuild them on next access.
    /// </summary>
    internal int ReleaseHeavyPanels()
    {
        if (IsActive) return 0;
        var released = 0;        if (_fileTree is { } fileTree)
        {
            fileTree.ReleaseResources();
            _fileTree = null;
            FileTreeWired = false;
            released++;
        }
        if (_fileViewer is { } viewer)
        {
            viewer.ReleaseResources();
            _fileViewer = null;
            FileViewerWired = false;
            released++;
        }
        if (_sourceControl is { } scm)
        {
            scm.ReleaseResources();
            _sourceControl = null;
            SourceControlWired = false;
            released++;
        }
        if (_vpnPanel is { } vpn)
        {
            vpn.ReleaseResources();
            _vpnPanel = null;
            released++;
        }
        if (_automationPanel is { } automation)
        {
            automation.ReleaseResources();
            _automationPanel = null;
            released++;
        }
        if (TodoPage is { } todoPage)
        {
            todoPage.ReleaseResources();
            TodoPage = null;
            released++;
        }
        OrchestratorCard = null;
        PanelsReleasedCount += released;
        if (released > 0)
            Services.StartTrace.Mark($"panel.release cwd={Cwd} count={released}");
        return released;
    }

    /// <summary>PF1 probe: how many heavyweight panels this workspace dropped while idle.</summary>
    internal int PanelsReleasedCount { get; private set; }

    public AutomationPanelViewModel AutomationPanel
    {
        get
        {
            if (_automationPanel is null)
            {
                Services.StartTrace.Mark("panel.create:automation");
                _automationPanel = AutomationPanelFactory?.Invoke()
                    ?? new AutomationPanelViewModel(Automation, Cwd);
                _automationPanel.IsFrozen = !IsActive;
            }
            return _automationPanel;
        }
        init => _automationPanel = value;
    }

    // ── 会话 ──
    public List<SessionRuntime> Sessions = [];
    public readonly ObservableCollection<SessionTabRow> SessionTabs = [];
    public SessionRuntime? ActiveSession;
    // 服务启动状态机（C-21）：0 未启动 / 1 启动中 / 2 已启动；失败复位到 0 可重试。
    private readonly object _servicesGate = new();
    private int _servicesState;
    private TaskCompletionSource? _servicesReady;
    private Exception? _servicesError;

    /// <summary>服务已启动完成。</summary>
    public bool ServicesStarted
    {
        get { lock (_servicesGate) return _servicesState == 2; }
    }

    /// <summary>服务正在启动（锁内单飞）。</summary>
    public bool ServicesStarting
    {
        get { lock (_servicesGate) return _servicesState == 1; }
    }

    /// <summary>尝试抢占启动权：只有当前未启动时成功。</summary>
    public bool TryBeginServicesStart()
    {
        lock (_servicesGate)
        {
            if (_servicesState != 0) return false;
            _servicesState = 1;
            _servicesError = null;
            _servicesReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    /// <summary>启动完成：置已启动并唤醒等待者。</summary>
    public void CompleteServicesStart()
    {
        lock (_servicesGate)
        {
            _servicesState = 2;
            _servicesError = null;
            _servicesReady?.TrySetResult();
        }
    }

    /// <summary>启动失败：复位到未启动（下次可重试），等待者收到失败原因。</summary>
    public void FailServicesStart(Exception error)
    {
        lock (_servicesGate)
        {
            _servicesState = 0;
            _servicesError = error;
            _servicesReady?.TrySetException(error);
            _servicesReady = null;
        }
    }

    /// <summary>停止 / 空闲回收：复位到未启动，下次重新绑端口。</summary>
    public void ResetServicesStart()
    {
        lock (_servicesGate)
        {
            _servicesState = 0;
            _servicesError = null;
            _servicesReady = null;
        }
    }

    /// <summary>等待服务就绪；启动失败时抛出原因（调用方可重试）。</summary>
    public async Task WaitServicesReadyAsync()
    {
        while (true)
        {
            Task? waiter = null;
            lock (_servicesGate)
            {
                if (_servicesState == 2) return;
                if (_servicesState == 0 && _servicesReady is null)
                {
                    if (_servicesError is { } error) throw new InvalidOperationException("服务启动失败：" + error.Message, error);
                    throw new InvalidOperationException("服务尚未启动");
                }
                waiter = _servicesReady?.Task;
            }
            if (waiter is null) return;
            await waiter.ConfigureAwait(false);
        }
    }
    public bool DeferredStartupDone;

    // ── 终端 ──
    public List<TerminalTabRow> Terminals = [];
    public string ActiveTerminalId = "";
    public int TerminalSeq;

    // ── 右栏 / 工作区布局 ──
    public bool DetailsOpen = true;
    public bool DetailsMaximized;
    public int DetailsTab = 1;
    public bool WorkbenchTabOpen = true;
    public bool FilesTabOpen = true;
    public bool InspectorTabOpen;
    /// <summary>源代码管理页签是否在条上（单例页面）。</summary>
    public bool SourceControlTabOpen;
    /// <summary>agent 运行记录页是否在页签条上（单例页面，与文件 / 检查器 / 工作台同级）。</summary>
    public bool AgentRunsTabOpen;
    /// <summary>VPN 页签是否在条上（窗口级单例页面）。</summary>
    public bool VpnTabOpen;
    public bool SidePaneOpen;
    public int SidePaneTab;
    public bool TerminalOpen;
    public bool PaneStateApplied;
    public bool WorkbenchNavCollapsed;

    /// <summary>D1：右栏 pane 树（主组 / 副组分屏）。缺省时按页签开合投影单 leaf。</summary>
    public Services.PaneNode? PaneTree;

    // ── 输入卡与会话选择 ──
    public string InputText = "";
    /// <summary>没有活动会话时的待发图片（有会话时用 <see cref="SessionRuntime.PendingImages"/>）。</summary>
    public readonly ObservableCollection<ImageAttachment> PendingImages = [];
    public string? SelectedModel;
    public string? SelectedReasoningEffort;
    public string? EffortId;
    public AgentPreset? SelectedAgent;
    public AgentPreset? SessionAgent;
    public bool ComposerCompact;
    public bool MentionOpen;
    public int MentionSeq;

    // ── 历史列表（右栏页签之外的浮层） ──
    public readonly BulkObservableCollection<SessionListItem> SessionList = [];
    public string SessionFilter = "";
    public bool HasMoreSessions;
    public string? SessionCursor;
    public bool SessionsLoading;
    public string? SessionLoadError;
    public readonly List<SessionListItem> SessionPage = [];
    /// <summary>历史列表回包的代次：慢回包只写自己这一代，不会覆盖后发起的刷新。</summary>
    public int SessionPageSeq;
    /// <summary>在飞的分批读取：重新刷新 / 关闭面板时取消，旧批不再回填。</summary>
    public CancellationTokenSource? SessionStreamCts;
    /// <summary>后台是否还有更早的批没读（<see cref="HasMoreSessions"/> 的来源）。</summary>
    public bool SessionStreamDone = true;
    /// <summary>下一批读取起点：已发出的 summary.json 文件序号（Load More 从这里续读）。</summary>
    public int SessionStreamFileOffset;
    /// <summary>已揭示条数（UI 线程写、后台线程读：补齐首屏 N 页后后台收手）。</summary>
    public int SessionRevealed;
    /// <summary>分批加载的进度提示（空 = 不在加载）。</summary>
    public string SessionLoadProgress = "";
    /// <summary>本工作区的置顶会话 id：持久化按 Cwd 分桶，切工作区不会把 A 的标记写到 B。</summary>
    public readonly HashSet<string> PinnedSessions = new(StringComparer.Ordinal);

    /// <summary>
    /// 本工作区已归档的会话 id（<c>&lt;workspace&gt;/.vscode/.wci/session-flags.json</c>）。
    /// 归档只影响历史列表可见性，不删磁盘会话、不动 ACP。
    /// </summary>
    public readonly HashSet<string> ArchivedSessions = new(StringComparer.Ordinal);

    // ── 回放 ──
    // 免重放续会的抑制标记挂在 SessionRuntime 上：它属于单条会话的载入过程，
    // 不该随工作区存档搬动（并行载入时会互相清除）。
    public bool ReplayActive;
    public string ReplayText = "";

    // ── 工作台 / 工作流 / 检查器草稿 ──
    public string WorkflowScriptText = "";
    public string WorkflowNameInput = "";
    public string WorkflowStorageInput = "workspace";
    public string WorkflowPathInput = "";
    public string WorkflowInput = "";
    public string WorkflowStatusText = "Not running";
    public string WorkerFilter = "";
    public WorkerRow? SelectedWorker;
    public WorkflowRow? SelectedWorkflow;
    public bool WorkflowMainMode;
    public bool CreateForceNew;
    public string WorkerPrompt = "";

    // ── 可见镜像（切回来时先用存下的值，随后按活动会话刷新） ──
    public int UnreadCount;
    public bool AtBottom = true;
    public bool ShowTrajectoryView;
    public long TurnTokens;

    // ── host_context 的应用内快照（每工作区一份） ──
    public readonly object SnapshotGate = new();
    public JsonObject? SnapshotCache;

    /// <summary>上一次投影成 Goal 的会话行：状态变化时只改这一行与新的目标行。</summary>
    public UserRow? GoalRow;

    /// <summary>
    /// 复核回路最近一次推送的快照（工作区自己的服务写自己这份）：Goal 浮层与胶囊的数据源。
    /// 切工作区时直接读它恢复投影，不按需建服务。
    /// </summary>
    public ReviewLoopState? ReviewLoopSnapshot;
}
