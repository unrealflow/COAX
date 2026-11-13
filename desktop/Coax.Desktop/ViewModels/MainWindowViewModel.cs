using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Inspector 时间线的一行：WireTap 透出的 NDJSON，或一条诊断日志。
/// nx `.ins-event-row` = 时间（mono 11px）+ 徽标（`.ins-event-badge`）+ 正文（`.ins-event-msg`），
/// 所以这里保留 <see cref="Time"/> / <see cref="Badge"/> / <see cref="Msg"/> 三段。
/// </summary>
public sealed record WireLine(string Channel, string Time, string Badge, string Method, string Msg)
{
    /// <summary>出站报文（徽标文本是箭头，nx 侧没有对应的 data-kind）。</summary>
    public bool IsOut => Badge == "→";

    /// <summary>错误行：徽标与正文按 err 着色（nx `.ins-event-row[data-kind=error]`）。</summary>
    public bool IsError { get; init; }

    /// <summary>阶段行：徽标按 running 着色（nx `.ins-event-row[data-kind=phase]`）。</summary>
    public bool IsPhase { get; init; }

    /// <summary>时间线正文：方法名 + 摘要（诊断行没有方法名，只有正文）。</summary>
    public string Text => Method.Length == 0 ? Msg : Method + "  " + Msg;
}

/// <summary>
/// Inspector 左导航的一个报文通道（nx `.ins-nav-item`：标题 + 副标题 + 计数徽标 + 状态点）。
/// 每个通道对应一路 WireTap 源：主会话 / 各 worker / 应用诊断日志。
/// </summary>
public sealed partial class InsChannelRow(string id, string title, string kind) : ObservableObject
{
    public string Id { get; } = id;

    public string Title { get; } = title;

    /// <summary>通道类别：session / worker / app（详情卡 `.ins-kv-val` 里显示）。</summary>
    public string Kind { get; } = kind;

    [ObservableProperty]
    private string _sub = "";

    /// <summary>状态点键：starting / running / perm / err / done（对齐 nx `.ins-status-dot`）。</summary>
    [ObservableProperty]
    private string _dotKey = "done";

    [ObservableProperty]
    private int _count;

    [ObservableProperty]
    private bool _pendingPermission;

    [ObservableProperty]
    private bool _isSelected;

    public bool DotStarting => DotKey == "starting";

    public bool DotRunning => DotKey == "running";

    /// <summary>nx 没有 `perm` 状态点，待批准按 warn 的 `.status-paused` 变体着色。</summary>
    public bool DotPerm => DotKey == "perm";

    public bool DotErr => DotKey == "err";

    public bool DotDone => DotKey == "done";

    /// <summary>计数徽标文本；待批准时改显「待批准」（nx `.ins-badge.badge-perm`）。</summary>
    public string BadgeText => PendingPermission ? "待批准" : Count.ToString();

    partial void OnDotKeyChanged(string value)
    {
        OnPropertyChanged(nameof(DotStarting));
        OnPropertyChanged(nameof(DotRunning));
        OnPropertyChanged(nameof(DotPerm));
        OnPropertyChanged(nameof(DotErr));
        OnPropertyChanged(nameof(DotDone));
    }

    partial void OnCountChanged(int value) => OnPropertyChanged(nameof(BadgeText));

    partial void OnPendingPermissionChanged(bool value) => OnPropertyChanged(nameof(BadgeText));
}

/// <summary>@ 文件提及的一条候选（Kind: "file" / "dir"，Path 为相对工作区根）。</summary>
public sealed record MentionHit(string Kind, string Path)
{
    public string KindText => Kind == "dir" ? "目录" : "文件";
}

/// <summary>Inspector 详情卡里的一行键值（nx `.ins-kv` / `.ins-kv-key` / `.ins-kv-val`）。</summary>
public sealed record InsKvRow(string Key, string Value);

/// <summary>Inspector 的步骤胶囊（nx `.ins-step-pill`：状态点 + 方法族 + 计数）。</summary>
public sealed record InsStepRow(string Label, string DotKey, int Count)
{
    public string CountText => "×" + Count;

    public bool DotRunning => DotKey == "running";

    public bool DotErr => DotKey == "err";

    public bool DotWaiting => DotKey == "waiting";
}

/// <summary>会话历史条目（读 <c>~/.grok/sessions</c> 磁盘摘要，与 ChatACP 同源）。</summary>
public sealed record SessionListItem(string SessionId, string Title, string UpdatedAt, int? Messages, string? ModelId)
{
    /// <summary>是否为当前已载入的会话（nx `.history-row.active` 的判定）。</summary>
    public bool IsActive { get; set; }

    /// <summary>是否置顶（R2：<c>~/.chatacp/pinned-sessions.json</c>，按 cwd 分桶）。</summary>
    public bool IsPinned { get; set; }

    public string PinGlyph => IsPinned ? "★" : "☆";

    public string PinTip => IsPinned ? "取消置顶" : "置顶";

    public string MetaText => $"{UpdatedAt} · {Messages?.ToString() ?? "?"} 条消息" +
                              (string.IsNullOrWhiteSpace(ModelId) ? "" : " · " + ModelId);
}

/// <summary>
/// 待发送的图片附件：ACP prompt content block 的 <c>{type:"image",mimeType,data}</c>，
/// data 为原始字节的 base64（不写盘、不做二次压缩）。
/// </summary>
public sealed record ImageAttachment(string FilePath, string MimeType, string Base64, long Bytes)
{
    public string Label => System.IO.Path.GetFileName(FilePath);

    public string MetaText => $"{MimeType} · {Bytes / 1024.0:0.#} KB";

    /// <summary>待发送区的缩略图；解码失败时为 null（条目仍保留文本信息）。</summary>
    public Avalonia.Media.Imaging.Bitmap? Thumb { get; } = LoadThumb(FilePath);

    private static Avalonia.Media.Imaging.Bitmap? LoadThumb(string path)
    {
        try
        {
            return new Avalonia.Media.Imaging.Bitmap(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>ACP / MCP 图片块（GrokSession.PromptAsync 直接接收）。</summary>
    public System.Text.Json.Nodes.JsonObject ToBlock() => new()
    {
        ["type"] = "image",
        ["mimeType"] = MimeType,
        ["data"] = Base64,
    };
}

/// <summary>C13 trajectory 一行：工具调用时间线（时刻 / 标题 / 类别 / 状态 / 目标）。</summary>
public sealed record TrajectoryRow(string Time, string Title, string Kind, string Status, string Path)
{
    public string MetaText => $"{Time} · {Kind} · {Status}" + (Path.Length == 0 ? "" : " · " + Path);
}

/// <summary>agents.json 里的一条 agent 预设（配置编辑器列表项 + 需要回填的字段快照）。</summary>
public sealed record AgentConfigRow(
    string Id,
    string Command,
    string Args,
    string Env,
    string ApprovalMode,
    string DefaultModel,
    string SpawnMode,
    string McpServers)
{
    public string MetaText => string.IsNullOrWhiteSpace(Command)
        ? "（未配置 command）"
        : Command + (string.IsNullOrWhiteSpace(ApprovalMode) ? "" : " · approval=" + ApprovalMode);
}

/// <summary>命令面板条目。</summary>
public sealed record CommandItem(string Name, string Description, string Source)
{
    public string Meta => Source == "agent" ? "agent" : "应用";
}

/// <summary>
/// 主视图模型：把 <see cref="GrokSession"/> 的流式事件投影为对齐 ChatACP 的行集合，
/// 并承载变更条 / 命令面板 / 会话历史 / inspector / 主题包 / 设置。
/// </summary>
public partial class MainWindowViewModel : ObservableObject
{
    private const int WireLineLimit = 400;

    /// <summary>Inspector 通道 id：主会话 / worker（前缀 + workerId）/ 应用诊断日志。</summary>
    private const string InsPrimaryChannelId = "primary";

    private const string InsWorkerPrefix = "worker:";

    private const string InsAppChannelId = "app";

    private readonly ChangeTracker _changes;
    private GrokSession? _session;
    private WireLogRecorder? _wireLog;
    private TranscriptRecorder? _recorder;
    private AssistantRow? _assistantRow;

    /// <summary>本回合累积的助手文本（auto-continue 判定输入；跨 await 读，字符串赋值是原子操作）。</summary>
    private string _turnAssistantText = "";

    /// <summary>本轮已连续 auto-continue 的次数（用户发起的回合会重置）。</summary>
    private int _autoContinueCount;
    private readonly Dictionary<string, ToolRow> _toolRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<string?>> _pendingPermissions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<JsonObject>> _pendingElicitations = new(StringComparer.Ordinal);
    private readonly SharedConfig _agentsConfig = SharedConfig.Agents;
    private readonly SharedConfig _autoContinueConfig = SharedConfig.AutoContinue;
    private readonly HostToolBridge _bridge;
    private readonly MemoryStore _memory;
    private readonly WciIndex _wci;
    private readonly WorkerPool _workers;
    private readonly WorkflowRunner _workflows;
    private readonly McpToolSurface _surface;
    private readonly McpHost _mcp;
    private readonly ViewImageService _viewImage;
    private readonly BrowserCdp _browser;
    private readonly AutomationService _automation;
    private readonly VpnService _vpn;
    private readonly ConfirmPolicy _confirmPolicy;

    /// <summary>最近一次 session/new 实际下发的 MCP 服务器名（取证与诊断用）。</summary>
    public string McpSessionSummary { get; private set; } = "";

    /// <summary>当前审批策略摘要（取证 / 设置页展示）。</summary>
    public string ConfirmPolicySummary =>
        $"default={_confirmPolicy.Default.ToString().ToLowerInvariant()} rules={_confirmPolicy.RuleCount}";

    /// <summary>initialize 返回的登录方式（A19）；空表示该 agent 不要求鉴权。</summary>
    public ObservableCollection<AuthMethodRow> AuthMethods { get; } = [];

    [ObservableProperty]
    private string _authStatus = "（未收到 authMethods）";

    /// <summary>ACP 登录：调用 authenticate(methodId)。登出在协议里没有对应方法。</summary>
    [RelayCommand]
    private async Task AuthenticateAsync(AuthMethodRow? method)
    {
        if (method is null) return;
        if (_session is null)
        {
            AuthStatus = "会话尚未建立，无法登录";
            return;
        }
        AuthStatus = $"authenticate({method.Id}) 执行中…";
        var result = await _session.AuthenticateAsync(method.Id).ConfigureAwait(true);
        AuthStatus = result.Ok ? $"已通过 {method.Id} 鉴权" : $"鉴权失败：{result.Error}";
        AddLog(AuthStatus, "agent");
    }

    public MainWindowViewModel(string? cwd = null, string? autoRunPrompt = null)
    {
        Cwd = string.IsNullOrWhiteSpace(cwd) ? DefaultCwd() : cwd!;
        LoadPins();
        // ChatACP 的全局审批策略：confirmPolicy = 默认档，confirmPatterns = 规则表。
        _confirmPolicy = ConfirmPolicy.Parse(
            _agentsConfig.GetString("confirmPolicy"), _agentsConfig.Root["confirmPatterns"]);
        FileTree = new FileTreeViewModel(Cwd);
        FileViewer = new FileViewerViewModel(Cwd);
        Terminal = new TerminalViewModel(Cwd, action => Post(action));
        FileTree.FileOpened += path => Post(() =>
        {
            FileViewer.Open(path);
            SidePaneTab = 1;
            SidePaneOpen = true;
        });
        // git status 已在 FileTreeViewModel 内部走后台线程（RefreshGitStatusAsync），
        // 这里不再在 UI 线程重复同步读一遍。
        // E3：保留改动要写决策记忆，ChangeTracker 与 MCP 的 host_context 共用同一份 MemoryStore。
        _memory = new MemoryStore(Cwd);
        _changes = new ChangeTracker(Cwd, new ChatACP.WorkerServer.Core.Workers.FsSnapshotStore(), _memory);
        _changes.Resolved += (_, note) => Post(() => AddLog(note, "churn"));

        // 宿主工具桥：agent 侧工具（文件 7 + 终端 6）经 loopback HTTP + token 回到本进程，
        // 与 ACP 反向桥共用同一 FsBridge/TerminalBridge，写路径因此共用同一套守卫与快照。
        _bridge = new HostToolBridge(() => _session, Cwd, message => Post(() => AddLog(message, "bridge")));
        _bridge.Start();

        // MCP 宿主（plan §4.6）：四个端点 /mcp/tools|context|wci|workers，
        // 与宿主工具桥并列，作为 agent 侧（含 worker）的工具面。
        _wci = new WciIndex(Cwd, message => Post(() => AddLog(message, "wci")));
        _workers = new WorkerPool(new WorkerPoolOptions
        {
            Cwd = Cwd,
            ExecutablePath = Program.AgentPath ?? (Program.UseMockAgent ? Program.ResolveMockAgent() : null),
            MaxWorkers = _agentsConfig.GetInt("workers", "maxWorkers") ?? 0,
            Enabled = _agentsConfig.GetBool("workers", "enabled") ?? true,
            AllowWorkerSpawn = _agentsConfig.GetBool("workers", "allowWorkerSpawn") ?? false,
            InjectMcpToWorkers = _agentsConfig.GetString("workers", "injectMcpToWorkers") ?? "readonly",
            McpServers = role => BuildSessionMcpServers(role),
        }, message => Post(() => AddLog(message, "worker")));
        // C1 setPrimaryCreateLock：来自 agents.json workers.primaryCreateLock（缺失=不锁）。
        _primaryCreateLock = _agentsConfig.GetBool("workers", "primaryCreateLock") ?? false;
        _workers.PrimaryCreateLock = _primaryCreateLock;
        _workflows = new WorkflowRunner(Cwd, "coax-primary", _workers, _bridge.DispatchAsync,
            message => Post(() => AddLog(message, "workflow")));
        _viewImage = new ViewImageService(Cwd, message => Post(() => AddLog(message, "view")));
        _browser = new BrowserCdp(Cwd, message => Post(() => AddLog(message, "browser")));
        _surface = new McpToolSurface(new McpToolSurfaceOptions
        {
            Cwd = Cwd,
            Wci = _wci,
            Memory = _memory,
            Workers = _workers,
            Workflows = _workflows,
            ViewImage = _viewImage,
            Browser = _browser,
            AskUser = AskUserFromMcpAsync,
            AppSnapshot = BuildAppSnapshot,
            ChangeSnapshot = ChangeSnapshotFromMcpAsync,
            InjectMcpToPrimary = _agentsConfig.GetBool("workers", "injectMcpToPrimary") ?? true,
            AllowWorkerSpawn = _agentsConfig.GetBool("workers", "allowWorkerSpawn") ?? false,
        }, message => Post(() => AddLog(message, "mcp")));
        _mcp = new McpHost(Cwd, NewMcpToken(),
            _surface.ToolsAsync, _surface.ContextAsync, _surface.WciAsync, _surface.WorkersAsync,
            message => Post(() => AddLog(message, "mcp")));
        _mcp.Start();

        // intelligence / 自动化（plan §4.9）：cron 调度到点触发，其余能力按需调用。
        _automation = new AutomationService(Cwd, message => Post(() => AddLog(message, "automation")));
        _automation.JobFired += job => Post(() => OnCronFired(job));
        _automation.StartScheduler();

        // VPN / mihomo（plan §4.10）：VpnService 只读共用配置，面板负责启动/停止/选节点。
        _vpn = new VpnService(Cwd, message => Post(() => AddLog(message, "vpn")));
        VpnPanel = new VpnPanelViewModel(_vpn);
        AutomationPanel = new AutomationPanelViewModel(_automation, Cwd,
            () => AutoContinueEnabled, value => SetAutoContinueEnabled(value));

        _workers.Changed += _ => Post(RefreshWorkers);
        // worker 通道：报文进 Inspector，状态变化轻量刷新通道行（AppendInsEvent 里做时间线）。
        _workers.Wire += (id, direction, raw) => OnWire(InsWorkerPrefix + id, direction, raw);
        _workers.Changed += _ => Post(RefreshInsChannelsLight);
        _workers.Completed += notice => Post(() => OnWorkerCompleted(notice));
        _workflows.Changed += () => Post(RefreshWorkflows);

        RefreshWorkers();
        RefreshWorkflows();

        ApplyThemeByName(_agentsConfig.GetString("theme", "uiTheme"));
        LoadFonts();
        LoadAutoContinue();

        // 默认页 = 文件游览器（资源管理器 + 文件查看器）：主区四选一中文件面板默认打开，
        // worker 工作台只在用户点击页签 / rail 时才出现。
        SidePaneOpen = true;
        FileTree.LoadRoots();
        AutomationPanel.RefreshAutoContinue();

        NewSessionCommand = new AsyncRelayCommand(() => RestartAsync(null));
        RestartCommand = new AsyncRelayCommand(() => RestartAsync(null));
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        RefreshHistoryCommand = new AsyncRelayCommand(() => RefreshSessionsAsync());

        // 页头 AGENT 下拉的候选与初值。必须在 StartAsync 之前定好，
        // 否则首轮会按旧值启动、随后再被重启一次。
        InitAgents();

        Rows.CollectionChanged += OnRowsChanged;
        _ = StartAsync(autoRunPrompt);
    }

    // ───────────────────────────── 基础状态 ─────────────────────────────

    public string Cwd { get; }

    public ObservableCollection<TranscriptRow> Rows { get; } = [];

    /// <summary>
    /// 会话流的分页视图：只保留最近 <see cref="_rowWindow"/> 行，更早的内容由「加载更早」逐步放量
    /// （对标 nx `.load-earlier`）。所有写入仍进 <see cref="Rows"/> 全量集合，由集合事件同步到这里。
    /// </summary>
    public ObservableCollection<TranscriptRow> DisplayRows { get; } = [];

    /// <summary>toast 栈（nx `.toast-host{right:12;bottom:12;gap:6}`）。</summary>
    public ObservableCollection<ToastViewModel> Toasts { get; } = [];

    public ObservableCollection<ChangeEntry> Changes => _changes.Entries;

    public ObservableCollection<CommandItem> Commands { get; } = [];

    public ObservableCollection<CommandItem> PaletteHits { get; } = [];

    public ObservableCollection<SessionListItem> Sessions { get; } = [];

    /// <summary>Inspector 时间线：当前选中通道的报文（最新在上）。</summary>
    public ObservableCollection<WireLine> WireLines { get; } = [];

    /// <summary>Inspector 左导航的报文通道（nx `.ins-nav-item`）。</summary>
    public ObservableCollection<InsChannelRow> InsChannels { get; } = [];

    /// <summary>Inspector 详情卡的键值行（nx `.ins-kv`）。</summary>
    public ObservableCollection<InsKvRow> InsKv { get; } = [];

    /// <summary>Inspector 的步骤胶囊：按 ACP 方法族计数（nx `.ins-step-pill`）。</summary>
    public ObservableCollection<InsStepRow> InsSteps { get; } = [];

    /// <summary>每个通道的报文全量（时间线只显示当前选中通道；nx `.ins-timeline`）。</summary>
    private readonly Dictionary<string, List<WireLine>> _insByChannel = new(StringComparer.Ordinal);

    /// <summary>进程/报文/厂商通知等诊断日志：只在 inspector 里呈现，避免污染会话流。</summary>
    public ObservableCollection<LogRow> Diagnostics { get; } = [];

    public ObservableCollection<string> ThemePacks { get; } = [];

    public ObservableCollection<string> Models { get; } = [];

    /// <summary>页头 AGENT 下拉的候选：`~/.chatacp/agents.json` 的 `agents` 段（+ 本地覆盖项）。</summary>
    public ObservableCollection<AgentPreset> AgentOptions { get; } = [];

    /// <summary>
    /// 当前模型的推理强度可选项（显示用标签，对应 ACP <c>reasoning_effort</c> 的字符串 id）。
    /// 模型不声明 <c>supportsReasoningEffort</c> 时为空，composer 上整组控件隐藏。
    /// </summary>
    public ObservableCollection<string> ReasoningEfforts { get; } = [];

    public ObservableCollection<DiffLine> DiffLines { get; } = [];

    /// <summary>hunk 级视图：每块可单独 Stage/Unstage/Revert。</summary>
    public ObservableCollection<HunkRow> DiffHunks { get; } = [];

    public bool HasDiffHunks => DiffHunks.Count > 0;

    public ObservableCollection<ToolSection> SettingsFacts { get; } = [];

    // ── 三栏布局：左导航 rail · 右侧 SidePane（资源管理器 + 文件查看器）· 底部终端 ──
    public FileTreeViewModel FileTree { get; }

    public FileViewerViewModel FileViewer { get; }

    public TerminalViewModel Terminal { get; }

    [ObservableProperty]
    private bool _sidePaneOpen;

    [ObservableProperty]
    private int _sidePaneTab;

    [ObservableProperty]
    private bool _terminalOpen;

    /// <summary>
    /// 主区是「四选一」的面板区：工作台是常驻 home（其余三个都关着时它就显示），
    /// 文件 / 终端 / 检查器一旦打开就顶掉它。改造前这四者是可叠加的整屏覆盖层，
    /// 现在是主区里互斥的面板，页头的页签条与各面板的 IsVisible 都吃这四个谓词。
    /// </summary>
    public bool ShowWorkbenchPanel => !SidePaneOpen && !TerminalOpen && !InspectorOpen;

    public bool ShowFilesPanel => SidePaneOpen;

    public bool ShowTerminalPanel => TerminalOpen;

    public bool ShowInspectorPanel => InspectorOpen;

    /// <summary>
    /// nx 的「送审」键（Composer `#review-loop`）是否可用：宿主侧 Primary ↔ Reviewer 复核回路有载体
    /// 才放行（nx `disabled={!reviewLoop?.hasCarrier}`，design 2026-09-18-review-loop-extension-native
    /// §9.4「不能暗示一个做不到的复核」）。Coax 还没有这套回路，所以恒为 false —— 键按 nx 的禁用态
    /// 呈现，不假装能送审。
    /// </summary>
    public bool ReviewLoopAvailable => false;

    /// <summary>工作台页签里「自动化」那一个的下标（`TabControl#WorkbenchTabs` 的第 5 个 TabItem）。</summary>
    private const int AutomationTabIndex = 4;

    /// <summary>主区正停在工作台的「自动化」页签（页头 Automation 键的 isActive）。</summary>
    public bool ShowAutomationTab => ShowWorkbenchPanel && WorkbenchTab == AutomationTabIndex;

    partial void OnSidePaneOpenChanged(bool value) => NotifyMainPanels();

    partial void OnTerminalOpenChanged(bool value) => NotifyMainPanels();

    private void NotifyMainPanels()
    {
        OnPropertyChanged(nameof(ShowWorkbenchPanel));
        OnPropertyChanged(nameof(ShowFilesPanel));
        OnPropertyChanged(nameof(ShowTerminalPanel));
        OnPropertyChanged(nameof(ShowInspectorPanel));
        OnPropertyChanged(nameof(ShowAutomationTab));
    }

    /// <summary>收起另三个主区面板：打开某一个之前调，保证「四选一」。</summary>
    private void CloseMainPanels()
    {
        WorkbenchOpen = false;
        SidePaneOpen = false;
        TerminalOpen = false;
        InspectorOpen = false;
    }

    [ObservableProperty]
    private ChangeEntry? _selectedDiffFile;

    /// <summary>Diff 面板的变更文件列表（与变更条同源，审核完即移出）。</summary>
    public ObservableCollection<ChangeEntry> DiffFiles => Changes;

    /// <summary>@ 文件提及候选。</summary>
    public ObservableCollection<MentionHit> MentionHits { get; } = [];

    [ObservableProperty]
    private bool _mentionOpen;

    public AsyncRelayCommand NewSessionCommand { get; }

    public AsyncRelayCommand RestartCommand { get; }

    public AsyncRelayCommand ExportCommand { get; }

    public AsyncRelayCommand RefreshHistoryCommand { get; }

    [ObservableProperty]
    private string _inputText = "";

    [ObservableProperty]
    private string _statusText = "启动中";

    /// <summary>
    /// 胶囊可见文案，对应 nx `Chrome.tsx` 的 `pillText`：只给状态词（就绪 / 工作中 / 错误 /
    /// 启动中），版本 / 模型数 / pid / 结束原因这类细节进 `StatusText` 的悬停提示（nx 的
    /// `pillTitle` 同理）。胶囊挨着 568px 会话栏的右缘、后缀还要让位给五颗动作键，
    /// 只有短文案在任何窗口宽度下都不会被省略号截断。
    /// </summary>
    [ObservableProperty]
    private string _statusPill = "启动中";

    /// <summary>状态药丸状态：ready / running / error。</summary>
    [ObservableProperty]
    private string _statusState = "ready";

    [ObservableProperty]
    private string _agentText = "GROK";

    [ObservableProperty]
    private string _modelText = "";

    [ObservableProperty]
    private string _themeTitle = "Coax";

    [ObservableProperty]
    private string _themeSubtitle = "Grok Build 桌面版";

    [ObservableProperty]
    private string? _wallpaperPath;

    /// <summary>主题包背景图（Avalonia 位图；无包时为 null）。</summary>
    [ObservableProperty]
    private Bitmap? _wallpaper;

    [ObservableProperty]
    private double _wallpaperOpacity = 0.35;

    /// <summary>壁纸画刷：nx 的 `background-size:cover` + `background-position:focusX% focusY%`。</summary>
    [ObservableProperty]
    private ImageBrush? _wallpaperBrush;

    private Size _wallpaperViewport;
    private double _wallpaperFocusX = 0.62;
    private double _wallpaperFocusY = 0.45;

    /// <summary>
    /// 工作台的独立资源字典（nx <c>theme.workersUiTheme</c>）：宿主把它挂到工作台面板的
    /// <c>Resources</c> 上，该子树里的 <c>Coax*</c> 令牌整体改从工作台主题包解析。
    /// </summary>
    [ObservableProperty]
    private IResourceDictionary? _workersResources;

    /// <summary>工作台主题包的背景图（与整窗壁纸各自独立）。</summary>
    [ObservableProperty]
    private Bitmap? _workersWallpaper;

    [ObservableProperty]
    private ImageBrush? _workersWallpaperBrush;

    [ObservableProperty]
    private double _workersWallpaperOpacity;

    [ObservableProperty]
    private double _workersWallpaperWashOpacity;

    /// <summary>
    /// 主区壁纸层下的不透明底：取主区主题包（workersUiTheme）的底色，把窗口级（侧栏主题包）
    /// 的底色挡住 —— 右侧所有页面共用这套底，与 nx 编辑器 webview 独立取 workersUiTheme 同构。
    /// </summary>
    [ObservableProperty]
    private IBrush? _workersBgBrush;

    /// <summary>
    /// 主区洗色画刷：与 <c>CoaxWashBrush</c> 同一配方，但取主区主题包（workersUiTheme）的底色 ——
    /// 主区壁纸层在公共资源树之外，DynamicResource 拿不到工作台包的画刷，由 VM 直接构造。
    /// </summary>
    [ObservableProperty]
    private IBrush? _workersWashBrush;

    private Size _workersViewport;
    private double _workersFocusX = 0.62;
    private double _workersFocusY = 0.45;

    /// <summary>
    /// 复刻 nx 的壁纸摆位。Avalonia 没有 background-position，等价做法是先算出「覆盖视口时
    /// 真正可见的那块源图矩形」（宽高比与视口一致），交给 <see cref="ImageBrush.SourceRect"/>，
    /// 再用 Fill 拉满视口；可见矩形左上角的溢出分配比例即 CSS 的 focusX/focusY。
    /// 视口变化（窗口缩放）要重算，故由宿主在 SizeChanged 里回调。
    /// </summary>
    public void UpdateChatWallpaperGeometry(Size viewport)
    {
        if (viewport.Width > 0 && viewport.Height > 0) _wallpaperViewport = viewport;
        WallpaperBrush = CoverBrush(Wallpaper, _wallpaperViewport, _wallpaperFocusX, _wallpaperFocusY);
    }

    /// <summary>
    /// 主区（编辑器区）壁纸的视口：右侧所有面板（文件 / 终端 / 检查器 / 工作台）共用一张
    /// <c>theme.workersUiTheme</c> 背景图，cover 摆位对齐主区矩形 —— 对标 ChatACP 原版里
    /// 编辑器 webview 独立挂壁纸、侧栏 webview 独立挂壁纸的规则。
    /// </summary>
    public void UpdateMainWallpaperGeometry(Size viewport)
    {
        if (viewport.Width > 0 && viewport.Height > 0) _workersViewport = viewport;
        WorkersWallpaperBrush = CoverBrush(WorkersWallpaper, _workersViewport, _workersFocusX, _workersFocusY);
    }

    /// <summary>
    /// 与 <c>CoaxWashBrush</c> 同一配方（apply.ts::backgroundLayerCss 的 body::before 洗色），
    /// 供主区壁纸层取工作台主题包的底色。
    /// </summary>
    private static LinearGradientBrush WashGradient(Avalonia.Media.Color bg)
    {
        Avalonia.Media.Color WithAlpha(double a) =>
            Avalonia.Media.Color.FromArgb((byte)Math.Round(255 * Math.Clamp(a, 0, 1)), bg.R, bg.G, bg.B);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(WithAlpha(0.45), 0),
                new GradientStop(WithAlpha(0.12), 0.45),
                new GradientStop(WithAlpha(0.0), 1),
            },
        };
    }

    private static ImageBrush? CoverBrush(Bitmap? bitmap, Size viewport, double focusX, double focusY)
    {
        if (bitmap is null || viewport.Width <= 0 || viewport.Height <= 0) return null;
        double iw = bitmap.PixelSize.Width, ih = bitmap.PixelSize.Height;
        if (iw <= 0 || ih <= 0) return null;

        var scale = Math.Max(viewport.Width / iw, viewport.Height / ih);
        var sw = Math.Clamp(viewport.Width / (iw * scale), 0.0001, 1);
        var sh = Math.Clamp(viewport.Height / (ih * scale), 0.0001, 1);
        var sx = Math.Clamp(focusX * (1 - sw), 0, 1 - sw);
        var sy = Math.Clamp(focusY * (1 - sh), 0, 1 - sh);

        return new ImageBrush(bitmap)
        {
            Stretch = Stretch.Fill,
            SourceRect = new RelativeRect(sx, sy, sw, sh, RelativeUnit.Relative),
            DestinationRect = new RelativeRect(0, 0, 1, 1, RelativeUnit.Relative),
        };
    }

    [ObservableProperty]
    private string _usageText = "";

    /// <summary>Inspector 头部状态胶囊的文案与状态键（nx `.ins-pill[data-state]`）。</summary>
    [ObservableProperty]
    private string _insStateText = "未连接";

    [ObservableProperty]
    private string _insStateKey = "idle";

    /// <summary>Inspector 头部计数文本（nx `.ins-counts`）。</summary>
    [ObservableProperty]
    private string _insCountsText = "";

    /// <summary>详情卡的运行标题 / 元信息（nx `.ins-run-name` / `.ins-run-meta`）。</summary>
    [ObservableProperty]
    private string _insRunName = "";

    [ObservableProperty]
    private string _insRunMeta = "";

    /// <summary>选中的通道（nx `.ins-nav-item[data-selected]`）。</summary>
    [ObservableProperty]
    private InsChannelRow? _selectedInsChannel;

    /// <summary>底部反馈（nx `.ins-footer-note`）。</summary>
    [ObservableProperty]
    private string _insFooterNote = "";

    /// <summary>用量条轨宽（由视图 SizeChanged 回读）：Avalonia 无百分比宽度绑定。</summary>
    [ObservableProperty]
    private double _insUsageTrackWidth;

    /// <summary>额度未知时 nx 用 `.ins-usage-fill[data-pct=unknown]{width:100%;opacity:.35}`。</summary>
    [ObservableProperty]
    private bool _insUsageUnknown = true;

    /// <summary>时间线是否被条数上限截断（nx `.ins-timeline-more`）。</summary>
    [ObservableProperty]
    private bool _hasInsTimelineMore;

    [ObservableProperty]
    private string _quotaText = "额度读取中…";

    /// <summary>额度胶囊的悬停说明：胶囊只留「档位 · 已用 % · 重置倒计时」，
    /// 计费周期类型（周 / 月 / 日额度）这类细节放这里，避免页头出现第二枚长胶囊。</summary>
    [ObservableProperty]
    private string _quotaTooltip = "订阅额度：读取中…";

    [ObservableProperty]
    private double _quotaPercent;

    [ObservableProperty]
    private string _sessionText = "";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _planSummary = "";

    [ObservableProperty]
    private ObservableCollection<PlanEntryViewModel> _planEntries = [];

    /// <summary>nx `disabled={!draft.trim() &amp;&amp; images.length === 0}`：空输入时发送键压暗。</summary>
    public bool CanSend => !string.IsNullOrWhiteSpace(InputText) || PendingImages.Count > 0;

    /// <summary>发送键提示：busy 时语义变为「排队」（dsh 排队消息 / ChatACP dequeueSend 行为）。</summary>
    public string SendTip => IsBusy ? "排队（当前回合结束后自动发送）" : "发送（Ctrl+Enter）";

    /// <summary>草稿是否非空（nx `:has(.composer-input:not(:placeholder-shown))`）：发送键据此描 accent 环。</summary>
    public bool HasDraft => !string.IsNullOrWhiteSpace(InputText);

    // ───────────────────────── 会话流分页 / 滚动 / 复制 / toast ─────────────────────────

    /// <summary>首屏保留的行数；每点一次「加载更早」翻一倍（nx 的 `.load-earlier` 语义）。</summary>
    private const int RowsPageSize = 60;

    private int _rowWindow = RowsPageSize;

    /// <summary>是否还有更早的行未显示。</summary>
    public bool HasEarlier => Rows.Count > 0 && DisplayRows.Count > 0 && CoverageEnd < Rows.Count;

    /// <summary>渲染窗口在 <see cref="Rows"/> 里覆盖到的末尾下标（批行取批内最后一行的下标）。</summary>
    private int CoverageEnd
    {
        get
        {
            if (DisplayRows.Count == 0) return 0;
            var last = DisplayRows[^1];
            var underlying = last is ToolBatchRow batch && batch.Items.Count > 0 ? batch.Items[^1] : last;
            var index = Rows.IndexOf(underlying);
            // 兜底：找不到来源行时按「已覆盖全部」处理，避免出现点不动的「加载更早」。
            return index < 0 ? Rows.Count : index + 1;
        }
    }

    /// <summary>会话流是否为空（显示 nx `.empty-state`）。</summary>
    public bool IsTranscriptEmpty => DisplayRows.Count == 0;

    /// <summary>会话流是否已滚到底（由视图的 ScrollChanged 回读）。</summary>
    [ObservableProperty]
    private bool _atBottom = true;

    /// <summary>离开底部后新增的行数（nx `.jump-bottom.has-unread` 的计数）。</summary>
    [ObservableProperty]
    private int _unreadCount;

    public bool ShowJumpBottom => !AtBottom || UnreadCount > 0;

    /// <summary>是否有未读（`!UnreadCount` 在 Avalonia 绑定里对 int 无效，故单列一个 bool）。</summary>
    public bool HasUnread => UnreadCount > 0;

    /// <summary>未读按钮上的文案（无未读时只显示箭头，与 nx 的纯图标态一致）。</summary>
    public string JumpBottomText => UnreadCount > 0 ? $"{UnreadCount} 条新消息" : "";

    public void ReportAtBottom(bool atBottom) => AtBottom = atBottom;

    partial void OnAtBottomChanged(bool value)
    {
        if (value) UnreadCount = 0;
        OnPropertyChanged(nameof(ShowJumpBottom));
    }

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(ShowJumpBottom));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(JumpBottomText));
    }

    /// <summary>
    /// 把全量 <see cref="Rows"/> 的增量同步进 <see cref="DisplayRows"/>。
    /// 写入可能来自 ACP 读线程（<c>AddSystem</c>/<c>AddLog</c> 里有直接调用），
    /// 所以这里先回到 UI 线程再动 ObservableCollection，避免跨线程枚举/变更崩溃。
    /// </summary>
    private void OnRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            var args = e;
            Dispatcher.UIThread.Post(() => OnRowsChanged(sender, args));
            return;
        }

        switch (e.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Add
                when e.NewItems is { } added:
                foreach (var item in added.OfType<TranscriptRow>()) AppendDisplayRow(item);
                while (DisplayRows.Count > _rowWindow) DisplayRows.RemoveAt(0);
                if (!AtBottom) UnreadCount += added.Count;
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove
                when e.OldItems is { } removed:
                foreach (var item in removed.OfType<TranscriptRow>()) RemoveDisplayRow(item);
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset:
                DisplayRows.Clear();
                _rowWindow = RowsPageSize;
                UnreadCount = 0;
                break;
        }

        OnPropertyChanged(nameof(HasEarlier));
        OnPropertyChanged(nameof(IsTranscriptEmpty));
    }

    /// <summary>
    /// 追加一行到渲染窗口。连续同类工具行按 nx 的批规则合并成一行
    /// （`.tool-row--batch`：read|list|search|fetch 一批、execute 一批，单行不成批）。
    /// </summary>
    private void AppendDisplayRow(TranscriptRow row)
    {
        if (row is ToolRow tool && ToolBatchRow.FamilyOf(tool.KindTag) is { } family && DisplayRows.Count > 0)
        {
            switch (DisplayRows[^1])
            {
                case ToolBatchRow batch when batch.Family == family:
                    batch.Add(tool);
                    return;
                case ToolRow previous when ToolBatchRow.FamilyOf(previous.KindTag) == family:
                {
                    var merged = new ToolBatchRow(family);
                    merged.Add(previous);
                    merged.Add(tool);
                    DisplayRows[DisplayRows.Count - 1] = merged;
                    return;
                }
            }
        }

        DisplayRows.Add(row);
    }

    /// <summary>行被移出全集时，同步从渲染窗口移除（批行里的成员要从批里摘掉）。</summary>
    private void RemoveDisplayRow(TranscriptRow row)
    {
        if (DisplayRows.Remove(row)) return;
        foreach (var batch in DisplayRows.OfType<ToolBatchRow>().ToList())
        {
            if (batch.Remove(row) && batch.Items.Count == 0) DisplayRows.Remove(batch);
        }
    }

    /// <summary>把一段行按 nx 的分批规则折叠成渲染行（供「加载更早」补历史时复用）。</summary>
    private static List<TranscriptRow> GroupToolRows(IReadOnlyList<TranscriptRow> slice)
    {
        var groups = new List<TranscriptRow>();
        for (var i = 0; i < slice.Count; i++)
        {
            var row = slice[i];
            if (row is ToolRow tool && ToolBatchRow.FamilyOf(tool.KindTag) is { } family)
            {
                var last = groups.Count > 0 ? groups[^1] : null;
                if (last is ToolBatchRow open && open.Family == family)
                {
                    open.Add(tool);
                    continue;
                }

                if (last is ToolRow previous && ToolBatchRow.FamilyOf(previous.KindTag) == family)
                {
                    var merged = new ToolBatchRow(family);
                    merged.Add(previous);
                    merged.Add(tool);
                    groups[^1] = merged;
                    continue;
                }
            }

            groups.Add(row);
        }

        return groups;
    }

    /// <summary>批行在 <see cref="Rows"/> 里的首个来源下标（批取批内第一条，单行取自身）。</summary>
    private int RowsIndexOf(TranscriptRow row)
    {
        if (row is ToolBatchRow batch && batch.Items.Count > 0) return Rows.IndexOf(batch.Items[0]);
        return Rows.IndexOf(row);
    }

    [RelayCommand]
    private void LoadEarlier()
    {
        if (!HasEarlier) return;
        _rowWindow += RowsPageSize;
        var first = RowsIndexOf(DisplayRows[0]);
        if (first <= 0)
        {
            OnPropertyChanged(nameof(HasEarlier));
            return;
        }

        var take = Math.Min(RowsPageSize, first);
        var groups = GroupToolRows(Rows.Skip(first - take).Take(take).ToList());
        for (var i = groups.Count - 1; i >= 0; i--) DisplayRows.Insert(0, groups[i]);

        // 窗口头部正好切在一个同类工具组中间时，把散行并回紧随其后的批。
        if (DisplayRows.Count >= 2
            && DisplayRows[0] is ToolRow head
            && DisplayRows[1] is ToolBatchRow next
            && ToolBatchRow.FamilyOf(head.KindTag) is { } headFamily
            && headFamily == next.Family)
        {
            next.Insert(0, head);
            DisplayRows.RemoveAt(0);
        }

        OnPropertyChanged(nameof(HasEarlier));
        OnPropertyChanged(nameof(IsTranscriptEmpty));
    }

    [RelayCommand]
    private void JumpToBottom()
    {
        AtBottom = true;
        ScrollRequested?.Invoke();
    }

    /// <summary>剪贴板写不了 UI 线程之外的调用，交给视图执行。</summary>
    public event Action<string>? CopyRequested;

    /// <summary>C5：把这条用户消息放回输入框，改完再发（编辑重放）。</summary>
    [RelayCommand]
    private void EditMessage(TranscriptRow? row)
    {
        if (row is not UserRow user) return;
        InputText = user.Text;
        ComposerFocusRequested?.Invoke();
        ShowToast("已载入到输入框，编辑后发送");
    }

    /// <summary>C5：原样重发这条用户消息（追加一轮，不改动已有历史）。</summary>
    [RelayCommand]
    private void ReplayMessage(TranscriptRow? row)
    {
        if (row is not UserRow user || string.IsNullOrWhiteSpace(user.Text)) return;
        _ = SendTextAsync(user.Text);
    }

    [RelayCommand]
    private void CopyMessage(TranscriptRow? row)
    {
        var text = row switch
        {
            UserRow u => u.Text,
            AssistantRow a => a.Text,
            _ => null,
        };
        if (string.IsNullOrEmpty(text)) return;

        CopyRequested?.Invoke(text);
        if (row is not null)
        {
            row.Copied = true;
            _ = Task.Delay(1200).ContinueWith(_ => Post(() => row.Copied = false));
        }
        ShowToast("已复制到剪贴板");
    }

    public void ShowToast(string text) => Post(() =>
    {
        var toast = new ToastViewModel(text);
        Toasts.Add(toast);
        _ = Task.Delay(TimeSpan.FromSeconds(3.2)).ContinueWith(_ => Post(() => Toasts.Remove(toast)));
    });

    /// <summary>空态建议（nx `.suggestion-chip`：点一下把文本填进输入框，由用户决定是否发送）。</summary>
    public IReadOnlyList<string> EmptySuggestions { get; } =
    [
        "读一遍当前仓库，列出这次要改的文件",
        "写一个 Rhai workflow 脚本并跑一遍",
        "解释刚才的改动，指出其中的风险",
    ];

    [RelayCommand]
    private void UseSuggestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        InputText = text;
    }

    // ───────────────────────── 模型（composer 工具条的下拉） ─────────────────────────

    [ObservableProperty]
    private string? _selectedModel;

    /// <summary>当前模型是否声明了推理强度取值域（决定 composer 上 REASONING EFFORT 那组是否显示）。</summary>
    [ObservableProperty]
    private bool _hasReasoningEffort;

    /// <summary>选中的推理强度标签；实际发给 agent 的是它对应的字符串 id。</summary>
    [ObservableProperty]
    private string? _selectedReasoningEffort;

    /// <summary>当前生效的推理强度 id（会话级，重启时经 <c>--reasoning-effort</c> 复用）。</summary>
    private string? _effortId;

    /// <summary>抑制下拉的程序化赋值（同步取值域时不应触发一次 set_config_option）。</summary>
    private bool _effortSync;

    partial void OnSelectedReasoningEffortChanged(string? value) => _ = ApplyReasoningEffortAsync(value);

    partial void OnSelectedModelChanged(string? value) => _ = ApplyModelAsync(value);

    private async Task ApplyModelAsync(string? name)
    {
        if (_session is null || _session.SessionId is null || string.IsNullOrWhiteSpace(name)) return;
        var model = _session.Models.FirstOrDefault(m =>
            string.Equals(m.Name, name, StringComparison.Ordinal) ||
            string.Equals(m.ModelId, name, StringComparison.Ordinal));
        if (model is null || string.Equals(ModelText, model.Name, StringComparison.Ordinal)) return;

        try
        {
            await _session.SetModelAsync(model.ModelId).ConfigureAwait(false);
            Post(() =>
            {
                ModelText = model.Name;
                SyncModelMeta();
                ShowToast($"模型已切换为 {model.Name}");
            });
        }
        catch (Exception ex)
        {
            Post(() => ShowToast("模型切换失败：" + ex.Message));
        }
    }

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
    /// 切换 agent 客户端即整会话重启：不同 agent 的参数面、模型集与能力声明都不同，
    /// 沿用旧会话只会留下半截状态（与 ChatACP 侧 select 同一处理）。
    /// 回合进行中下拉是禁用的（对齐 nx `select#agentSelect` 的 disabled），这里不必再判 IsBusy。
    /// </summary>
    partial void OnSelectedAgentChanged(AgentPreset? value)
    {
        if (_agentInit || value is null) return;
        AgentText = value.DisplayName;
        AddLog($"切换 agent → {value.DisplayName}（{value.Command}）", "agent");
        ShowToast($"agent 已切换为 {value.DisplayName}，正在重启会话");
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
        AgentText = active?.DisplayName ?? "无 agent 预设";
        _agentInit = false;
        OnPropertyChanged(nameof(HasAgents));

        if (active is null)
        {
            AddLog($"未读到 agent 预设（{_agentsConfig.FilePath}）：页头 AGENT 下拉为空", "agent");
        }
    }

    // ── 模型元信息与推理强度（composer 工具条的 MODEL / REASONING EFFORT）──

    /// <summary>
    /// 保证模型下拉有选中值。重建 ItemsSource（<c>Models.Clear()</c>）会把 SelectedItem 清空，
    /// 而 SelectedItem 是双向绑定，会把这个 null 回写成 <see cref="SelectedModel"/>；
    /// 因此填充完列表后必须按会话当前模型重新落一次。
    /// </summary>
    private void EnsureModelSelected()
    {
        if (Models.Count == 0) return;
        var id = _session?.CurrentModelId;
        var wanted =
            _session?.Models.FirstOrDefault(m => string.Equals(m.ModelId, id, StringComparison.Ordinal))?.Name
            ?? _session?.Models.FirstOrDefault(m => ModelText.Length > 0 && string.Equals(m.Name, ModelText, StringComparison.Ordinal))?.Name
            ?? Models.FirstOrDefault(name => ModelText.Length > 0 && string.Equals(name, ModelText, StringComparison.Ordinal))
            ?? Models[0];
        if (wanted.Length == 0 || string.Equals(SelectedModel, wanted, StringComparison.Ordinal)) return;
        SelectedModel = wanted;
    }

    /// <summary>当前模型的信息（<c>_meta</c> 里的上下文窗口与推理强度取值域）。</summary>
    private GrokModelInfo? CurrentModelInfo()
    {
        var models = _session?.Models;
        if (models is null || models.Count == 0) return null;
        var id = _session!.CurrentModelId;
        return models.FirstOrDefault(m => string.Equals(m.ModelId, id, StringComparison.Ordinal)) ?? models[0];
    }

    private static IReadOnlyList<GrokReasoningEffort> EffortsOf(GrokModelInfo? info) =>
        info?.Efforts ?? (IReadOnlyList<GrokReasoningEffort>)[];

    private static string LabelOf(GrokReasoningEffort effort) =>
        string.IsNullOrWhiteSpace(effort.Label) ? effort.Id : effort.Label!;

    /// <summary>
    /// 把当前模型的推理强度取值域同步到 composer 下拉。模型不声明
    /// <c>supportsReasoningEffort</c> 时整组隐藏（与 grok 文档「不支持的模型上丢弃该选项」一致）。
    /// </summary>
    private void SyncModelMeta()
    {
        var info = CurrentModelInfo();
        var efforts = EffortsOf(info);
        ReasoningEfforts.Clear();
        foreach (var e in efforts)
        {
            if (string.IsNullOrWhiteSpace(e.Id)) continue;
            var label = LabelOf(e);
            if (!ReasoningEfforts.Contains(label)) ReasoningEfforts.Add(label);
        }
        HasReasoningEffort = info?.SupportsReasoningEffort == true && ReasoningEfforts.Count > 0;
        _effortId ??= info?.ReasoningEffort
            ?? efforts.FirstOrDefault(e => e.IsDefault)?.Id
            ?? efforts.FirstOrDefault()?.Id;
        var current = efforts.FirstOrDefault(e => string.Equals(e.Id, _effortId, StringComparison.Ordinal));
        _effortSync = true;
        SelectedReasoningEffort = current is null ? null : LabelOf(current);
        _effortSync = false;
        OnPropertyChanged(nameof(ContextDonutPercent));
        OnPropertyChanged(nameof(ContextDonutTitle));
        OnPropertyChanged(nameof(ContextDonutArc));
    }

    /// <summary>会话级推理强度：文档口径 <c>session/set_config_option{configId:"reasoning_effort"}</c>。</summary>
    private async Task ApplyReasoningEffortAsync(string? label)
    {
        if (_effortSync || _session is null || string.IsNullOrWhiteSpace(label)) return;
        var efforts = EffortsOf(CurrentModelInfo());
        var effort = efforts.FirstOrDefault(e =>
            string.Equals(LabelOf(e), label, StringComparison.Ordinal) ||
            string.Equals(e.Id, label, StringComparison.Ordinal));
        if (effort is null || string.Equals(_effortId, effort.Id, StringComparison.Ordinal)) return;
        try
        {
            await _session.SetConfigOptionAsync("reasoning_effort", effort.Id).ConfigureAwait(false);
            _effortId = effort.Id;
            Post(() => ShowToast($"推理强度已切换为 {label}"));
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                ShowToast("推理强度切换失败：" + ex.Message);
                SyncModelMeta();
            });
        }
    }

    // ── 附件（nx `.attach-btn`：把文件以 @路径 插进输入）──

    /// <summary>取文件的回调，由 View 用 <c>IStorageProvider</c> 注入。</summary>
    public Func<Task<string?>>? FilePicker { get; set; }

    [RelayCommand]
    private async Task AttachAsync()
    {
        if (FilePicker is null)
        {
            ShowToast("当前环境没有文件选择器");
            return;
        }
        try
        {
            var path = await FilePicker().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(path)) InsertMention(path!);
        }
        catch (Exception ex)
        {
            ShowToast("选择附件失败：" + ex.Message);
        }
    }

    // ── 图片直传（nx `images[]`：走 ACP content block，不落盘）──

    private const int MaxImages = 8;
    private const long MaxImageBytes = 10 * 1024 * 1024;

    /// <summary>待发送图片（发送成功后清空）。</summary>
    public ObservableCollection<ImageAttachment> PendingImages { get; } = [];

    public bool HasPendingImages => PendingImages.Count > 0;

    public string ImageCountText => PendingImages.Count == 0 ? "" : $"{PendingImages.Count} 张图片";

    /// <summary>命令行/取证口：直接把图片加进待发送队列。</summary>
    public void AddImageAttachment(string path)
    {
        try
        {
            var mime = ImageMimeOf(path);
            if (mime is null) { AddLog($"不支持的图片格式：{path}", "attach"); return; }
            var info = new FileInfo(path);
            if (!info.Exists) { AddLog($"图片不存在：{path}", "attach"); return; }
            if (info.Length > MaxImageBytes) { AddLog($"图片超过 10 MB，未附加：{path}", "attach"); return; }
            if (PendingImages.Count >= MaxImages) { AddLog($"最多 {MaxImages} 张图片", "attach"); return; }
            var bytes = File.ReadAllBytes(path);
            PendingImages.Add(new ImageAttachment(path, mime, Convert.ToBase64String(bytes), bytes.LongLength));
            OnPropertyChanged(nameof(HasPendingImages));
            OnPropertyChanged(nameof(ImageCountText));
            OnPropertyChanged(nameof(CanSend));
            SendCommand.NotifyCanExecuteChanged();
        }
        catch (Exception ex)
        {
            AddLog("附加图片失败：" + ex.Message, "attach");
        }
    }

    private static string? ImageMimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => null,
    };

    [RelayCommand]
    private async Task AttachImageAsync()
    {
        if (FilePicker is null)
        {
            ShowToast("当前环境没有文件选择器");
            return;
        }
        try
        {
            var path = await FilePicker().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(path)) AddImageAttachment(path!);
        }
        catch (Exception ex)
        {
            ShowToast("选择图片失败：" + ex.Message);
        }
    }

    [RelayCommand]
    private void RemoveImage(ImageAttachment? image)
    {
        if (image is null) return;
        PendingImages.Remove(image);
        OnPropertyChanged(nameof(HasPendingImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
    }

    private void ClearPendingImages()
    {
        if (PendingImages.Count == 0) return;
        PendingImages.Clear();
        OnPropertyChanged(nameof(HasPendingImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 以 <c>@相对路径</c> 插入输入。附件按钮与 <c>--attach</c> 取证钩子共用这一段，
    /// 结果形态与 @ 提及浮层选中一致。
    /// </summary>
    private void InsertMention(string path)
    {
        var rel = Path.GetRelativePath(Cwd, path).Replace('\\', '/');
        var head = InputText ?? "";
        if (head.Length > 0 && !char.IsWhiteSpace(head[^1])) head += " ";
        InputText = head + "@" + rel + " ";
        MentionOpen = false;
        _mentionSeq++; // 使在途查询过期
    }

    /// <summary>
    /// 把任意本地路径格式化成插入用的 <c>@相对路径</c> 记号（不含空白处理）。
    /// 粘贴文件/位图与附件按钮共用同一套路径口径；工作目录外的路径退回绝对路径。
    /// </summary>
    public string MentionPath(string path)
    {
        var rel = Path.GetRelativePath(Cwd, path).Replace('\\', '/');
        return rel.StartsWith("..", StringComparison.Ordinal) ? "@" + path.Replace('\\', '/') + " " : "@" + rel + " ";
    }

    public string ChangeTitle => Changes.Count == 0
        ? "无待审改动"
        : $"{Changes.Count(e => e.IsPending)} 个文件待审（共 {Changes.Count}）";

    public bool HasChanges => Changes.Count > 0;

    public bool HasPlan => PlanEntries.Count > 0;

    /// <summary>是否任一覆盖层打开（遮罩可见性）。</summary>
    public bool AnyOverlayOpen =>
        PaletteOpen || HistoryOpen || InspectorOpen || SettingsOpen || DiffOpen || AgentConfigOpen || ShortcutsOpen;

    /// <summary>状态胶囊档位开关（nx `.status-pill[data-state]`）：running / error，其余按就绪渲染。</summary>
    public bool StatusRunning => StatusState == "running";

    public bool StatusError => StatusState == "error";

    partial void OnStatusStateChanged(string value)
    {
        OnPropertyChanged(nameof(StatusRunning));
        OnPropertyChanged(nameof(StatusError));
    }

    /// <summary>
    /// nx ContextDonut：本回合已用上下文占模型窗口的百分比
    /// （<c>pct = used &gt; 0 ? clamp(round(used / max * 100), 0, 100) : 0</c>，<c>max</c> 缺省 250000）。
    /// 无用量时返回 0，环上不画弧。
    /// </summary>
    public double ContextDonutPercent
    {
        get
        {
            if (_turnTokens <= 0) return 0;
            return Math.Clamp(Math.Round(_turnTokens * 100.0 / ContextWindowTokens()), 0, 100);
        }
    }

    public bool ContextDonutOk => ContextDonutPercent is > 0 and <= 70;

    public bool ContextDonutWarn => ContextDonutPercent is > 70 and <= 90;

    public bool ContextDonutError => ContextDonutPercent > 90;

    public string ContextDonutTitle => _turnTokens <= 0
        ? "上下文用量：本回合尚未产生用量"
        : $"上下文：本回合 {_turnTokens:N0} / {ContextWindowTokens():N0} tokens（{ContextDonutPercent:0}%）";

    /// <summary>
    /// nx ContextDonut 的进度弧：把 <c>&lt;circle r=6&gt;</c> 的 <c>strokeDasharray</c> +
    /// <c>rotate(-90 8 8)</c> 等价成一条从 12 点起顺时针扫 <c>pct*3.6</c> 度的弧。
    /// </summary>
    public Geometry? ContextDonutArc => DonutArc(ContextDonutPercent);

    /// <summary>
    /// 环上的进度弧：把 <c>&lt;circle r=6&gt;</c> 的 <c>strokeDasharray</c> + <c>rotate(-90 8 8)</c>
    /// 等价成一条从 12 点起顺时针扫 <c>pct*3.6</c> 度的弧。主输入栏与工作台两侧共用。
    /// </summary>
    private static Geometry? DonutArc(double pct)
    {
        if (pct <= 0) return null;
        var sweep = Math.Min(pct, 100) * 3.6;
        if (sweep >= 359.99) sweep = 359.99;
        const double r = 6, c = 8;
        var a0 = -Math.PI / 2;
        var a1 = a0 + sweep * Math.PI / 180.0;
        var x0 = c + r * Math.Cos(a0);
        var y0 = c + r * Math.Sin(a0);
        var x1 = c + r * Math.Cos(a1);
        var y1 = c + r * Math.Sin(a1);
        var large = sweep > 180 ? 1 : 0;
        var data = FormattableString.Invariant(
            $"M {x0:0.###},{y0:0.###} A {r},{r} 0 {large} 1 {x1:0.###},{y1:0.###}");
        return Geometry.Parse(data);
    }

    private long _turnTokens;

    /// <summary>本回合 token 用量变化时刷新环的几何与分档（值相同则不重复通知）。</summary>
    private void SetTurnTokens(long tokens)
    {
        if (_turnTokens == tokens) return;
        _turnTokens = tokens;
        OnPropertyChanged(nameof(ContextDonutPercent));
        OnPropertyChanged(nameof(ContextDonutOk));
        OnPropertyChanged(nameof(ContextDonutWarn));
        OnPropertyChanged(nameof(ContextDonutError));
        OnPropertyChanged(nameof(ContextDonutTitle));
        OnPropertyChanged(nameof(ContextDonutArc));
    }

    /// <summary>当前模型的上下文窗口：优先 <c>_meta.contextWindows</c> 的最大值，退回 <c>totalContextTokens</c>。</summary>
    private int ContextWindowTokens()
    {
        var info = CurrentModelInfo();
        if (info is { ContextWindows.Count: > 0 }) return info.ContextWindows.Max();
        if (info?.TotalContextTokens is { } total and > 0) return total;
        return 250_000;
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
            return Math.Clamp(Math.Round(_workerTurnTokens * 100.0 / WorkerContextWindowTokens()), 0, 100);
        }
    }

    public bool WorkerDonutOk => WorkerDonutPercent is > 0 and <= 70;

    public bool WorkerDonutWarn => WorkerDonutPercent is > 70 and <= 90;

    public bool WorkerDonutError => WorkerDonutPercent > 90;

    public string WorkerDonutTitle => _workerTurnTokens <= 0
        ? "上下文用量：这个 worker 会话本回合尚未产生用量"
        : $"上下文：本回合 {_workerTurnTokens:N0} / {WorkerContextWindowTokens():N0} tokens（{WorkerDonutPercent:0}%）";

    public Geometry? WorkerDonutArc => DonutArc(WorkerDonutPercent);

    /// <summary>worker 焦点会话当前模型的上下文窗口（口径同主会话：contextWindows 最大值 → totalContextTokens → 250000）。</summary>
    private int WorkerContextWindowTokens()
    {
        var info = WorkerModelInfo();
        if (info is { ContextWindows.Count: > 0 }) return info.ContextWindows.Max();
        if (info?.TotalContextTokens is { } total and > 0) return total;
        return 250_000;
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

    /// <summary>是否有选中通道（`.ins-runview` 与 `.ins-empty` 的切换开关）。</summary>
    public bool HasInsSelection => SelectedInsChannel is not null;

    public bool NoInsSelection => SelectedInsChannel is null;

    public bool InsStateOk => InsStateKey == "ok";

    public bool InsStateRunning => InsStateKey == "running";

    public bool InsStateError => InsStateKey == "error";

    /// <summary>选中通道没有报文（nx `.ins-timeline-empty`）。</summary>
    public bool InsTimelineEmpty => WireLines.Count == 0;

    public bool HasInsEvents => WireLines.Count > 0;

    /// <summary>用量条填充宽：未知额度 = 满轨 + 35% 不透明度（nx `[data-pct=unknown]`）。</summary>
    public double InsUsageFillWidth => InsUsageTrackWidth <= 1
        ? 0
        : InsUsageUnknown
            ? InsUsageTrackWidth
            : Math.Clamp(InsUsageTrackWidth * QuotaPercent / 100.0, 0, InsUsageTrackWidth);

    /// <summary>报文归档路径（nx `.ins-footer-filetext`）。</summary>
    public string InsArchiveText => _wireLog?.Path ?? "未启用（未设 --wire-log 目录）";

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
    private double _imageWeight = 0.75;

    /// <summary>nx `theme.chromeBlur`：chrome 面的 backdrop 模糊半径（px，0 关闭）。</summary>
    [ObservableProperty]
    private double _chromeBlur = 16;

    /// <summary>
    /// 壁纸上方的洗色层强度：ChatACP 的 <c>opacity: calc(image-weight * 0.55)</c>。
    /// 没有背景图时置 0（经典外观不加任何额外图层）。
    /// </summary>
    [ObservableProperty]
    private double _wallpaperWashOpacity;

    [ObservableProperty]
    private string _reverseRequestText = "";

    /// <summary>回合进行中提交的消息进队列，回合结束自动逐条发送（对标 dsh 排队消息 Edit/Remove、ChatACP dequeueSend）。</summary>
    public ObservableCollection<QueuedMessage> QueuedMessages { get; } = [];

    [ObservableProperty]
    private bool _queuedVisible;

    [ObservableProperty]
    private string _queuedCountText = "";

    private void RefreshQueued()
    {
        QueuedVisible = QueuedMessages.Count > 0;
        QueuedCountText = $"排队中（回合结束后自动逐条发送）· {QueuedMessages.Count} 条";
    }

    public void RemoveQueued(QueuedMessage message)
    {
        if (QueuedMessages.Remove(message)) RefreshQueued();
    }

    /// <summary>视图订阅：请求滚动到底部。</summary>
    public event Action? ScrollRequested;

    /// <summary>C2 反馈：视图订阅后把焦点交回 composer 输入框。</summary>
    public event Action? ComposerFocusRequested;

    // ── C2 计划审批（PlanRow.Owner 入口，四态见 PlanRow.ReviewState） ──

    /// <summary>批准计划：回发确认指令；busy 时由 SendTextAsync 的 C10 排队支路自动入队。</summary>
    public void ApprovePlan(PlanRow plan)
    {
        if (plan.ReviewState != PlanRow.ReviewPending) return;
        plan.ReviewState = "approved";
        _ = SendTextAsync("计划已批准，请按此计划执行");
        ScrollRequested?.Invoke();
    }

    /// <summary>反馈计划：预填「计划反馈：」，agent 留在计划模式继续改方案。</summary>
    public void FeedbackPlan(PlanRow plan)
    {
        if (plan.ReviewState != PlanRow.ReviewPending) return;
        plan.ReviewState = "feedback";
        InputText = "计划反馈：";
        ScrollRequested?.Invoke();
        ComposerFocusRequested?.Invoke();
    }

    /// <summary>取消审批：只收起审批条，不发送任何内容。</summary>
    public void CancelPlanReview(PlanRow plan)
    {
        if (plan.ReviewState != PlanRow.ReviewPending) return;
        plan.ReviewState = "cancelled";
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(SendTip));
        SendCommand.NotifyCanExecuteChanged();
    }

    partial void OnPaletteQueryChanged(string value) => RefreshPaletteHits();

    partial void OnPaletteOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnHistoryOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnShortcutsOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnInspectorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(AnyOverlayOpen));
        NotifyMainPanels();
        if (value) RefreshInsChannels();
    }

    partial void OnSettingsOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnDiffOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnQuotaPercentChanged(double value) => OnPropertyChanged(nameof(InsUsageFillWidth));

    partial void OnSelectedInsChannelChanged(InsChannelRow? value) => RebuildInsDetail();

    partial void OnInsUsageTrackWidthChanged(double value) => OnPropertyChanged(nameof(InsUsageFillWidth));

    partial void OnInsUsageUnknownChanged(bool value) => OnPropertyChanged(nameof(InsUsageFillWidth));

    partial void OnInsStateKeyChanged(string value)
    {
        OnPropertyChanged(nameof(InsStateOk));
        OnPropertyChanged(nameof(InsStateRunning));
        OnPropertyChanged(nameof(InsStateError));
    }

    partial void OnInputTextChanged(string value)
    {
        // 输入以 “/” 开头时自动展开命令面板（对齐 ChatACP 的 slash palette）。
        if (value.StartsWith('/') && !PaletteOpen) OpenPalette();
        else if (value.Length == 0 && PaletteOpen && PaletteHits.Count == 0) PaletteOpen = false;
        // nx 的 send 键随草稿是否为空切换 disabled / 描边。
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(HasDraft));
        SendCommand.NotifyCanExecuteChanged();
        RefreshMentions(value);
    }

    // ── @ 文件提及（对标 ZCode composer 的 @文件/技能提及）──
    private int _mentionSeq;

    private void RefreshMentions(string value)
    {
        var token = LastMentionToken(value);
        if (token is null)
        {
            if (MentionOpen) MentionOpen = false;
            return;
        }
        var seq = ++_mentionSeq;
        var q = token;
        _ = Task.Run(() =>
        {
            var hits = SearchMentions(q, 60);
            Post(() =>
            {
                if (seq != _mentionSeq) return; // 输入已继续，丢弃过期结果
                MentionHits.Clear();
                foreach (var hit in hits) MentionHits.Add(hit);
                MentionOpen = MentionHits.Count > 0;
            });
        });
    }

    /// <summary>取输入尾部的 @ 提及 token（@ 前须为行首或空白）；无则 null。</summary>
    private static string? LastMentionToken(string value)
    {
        for (var i = value.Length - 1; i >= 0; i--)
        {
            if (value[i] == '@')
            {
                if (i == 0 || char.IsWhiteSpace(value[i - 1])) return value[(i + 1)..];
            }
            if (char.IsWhiteSpace(value[i])) return null;
        }
        return null;
    }

    private List<MentionHit> SearchMentions(string q, int limit)
    {
        // A13：与 ChatACP 的 fileSuggestQuery 对齐——先按「文件名前缀 > 文件名包含 > 目录包含」
        // 打分，再退化到子序列（保持字符顺序、允许间隔），最后按分数/长度排序取前 N。
        var candidates = new List<(int Score, string Rel, bool IsDir)>();
        try
        {
            void WalkDir(string dir, int depth)
            {
                if (candidates.Count >= 400 || depth > 4) return;
                IEnumerable<string> entries;
                try { entries = Directory.GetFileSystemEntries(dir); }
                catch (Exception) { return; }
                foreach (var e in entries)
                {
                    if (candidates.Count >= 400) return;
                    var name = Path.GetFileName(e);
                    if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules" or "artifacts" or "sessions-export" or "TestSpace" or ".tmp")
                        continue;
                    var isDir = Directory.Exists(e);
                    var rel = Path.GetRelativePath(Cwd, e).Replace('\\', '/');
                    var score = FuzzyScore(rel, q);
                    if (score > 0) candidates.Add((score, rel, isDir));
                    if (isDir) WalkDir(e, depth + 1);
                }
            }
            WalkDir(Cwd, 0);
        }
        catch (Exception) { /* 无权限目录等静默 */ }

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Rel.Length)
            .ThenBy(c => c.Rel, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(c => new MentionHit(c.IsDir ? "dir" : "file", c.Rel))
            .ToList();
    }

    /// <summary>@ 提及的匹配分：0 = 不匹配；分数越高越靠前。</summary>
    private static int FuzzyScore(string path, string query)
    {
        if (query.Length == 0) return 1;
        var name = Path.GetFileName(path);
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1000 - name.Length;
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 800 - name.Length;
        var slash = path.LastIndexOf('/');
        if (slash > 0 && path[..slash].Contains(query, StringComparison.OrdinalIgnoreCase)) return 600 - path.Length;

        var inName = SubsequenceStart(name, query);
        if (inName >= 0) return 400 - inName * 2 - name.Length / 4;
        var inPath = SubsequenceStart(path, query);
        if (inPath >= 0) return 200 - inPath * 2 - path.Length / 4;
        return 0;
    }

    /// <summary>子序列匹配：返回首个命中字符下标，全部按顺序命中才返回；否则 -1。</summary>
    private static int SubsequenceStart(string text, string query)
    {
        var start = -1;
        var ti = 0;
        for (var qi = 0; qi < query.Length; qi++)
        {
            var found = -1;
            for (; ti < text.Length; ti++)
            {
                if (char.ToUpperInvariant(text[ti]) != char.ToUpperInvariant(query[qi])) continue;
                found = ti;
                break;
            }
            if (found < 0) return -1;
            if (start < 0) start = found;
            ti++;
        }
        return start;
    }

    [RelayCommand]
    private void ApplyMention(MentionHit? hit)
    {
        if (hit is null) return;
        var at = InputText.LastIndexOf('@');
        if (at < 0) return;
        var end = at + 1;
        while (end < InputText.Length && !char.IsWhiteSpace(InputText[end])) end++;
        InputText = InputText[..at] + "@" + hit.Path + " ";
        MentionOpen = false;
        _mentionSeq++; // 使在途查询过期
    }

    /// <summary>取证专用：登记一条写盘事件并选中（等价一次真实 fs/write 后的 Diff 面板状态）。</summary>
    public void SeedChangeForEvidence(Coax.Acp.GrokFileWriteEvent evt)
    {
        var entry = _changes.Record(evt);
        SelectedDiffFile = entry;
    }

    // ───────────────────────────── 生命周期 ─────────────────────────────

    private async Task StartAsync(string? autoRunPrompt)
    {
        try
        {
            Post(() =>
            {
                StatusPill = "启动中";
                StatusText = "启动 agent…";
                StatusState = "running";
            });

            var profile = BuildProfile();
            var session = new GrokSession(profile);
            _recorder = session.Transcript;
            _session = session;

            // 归档器必须在 Hook 之前建好：Hook 里的报文分发按 `_wireLog` 是否就绪决定要不要同时落盘。
            // 原来是先 Hook 再建归档、随后整段覆盖 WireTap，结果设了 --wire-log 就没有 inspector 报文。
            if (!string.IsNullOrWhiteSpace(Program.WireLogDirectory))
            {
                _wireLog = new WireLogRecorder(WireLogRecorder.DefaultPath(Program.WireLogDirectory!, "ui"));
                Post(() => AddLog("报文归档 " + _wireLog.Path, "wire"));
            }

            Hook(session);

            await session.StartAsync().ConfigureAwait(false);
            // session/new 带上四个 HTTP MCP 端点（primary 全量；gate 见 McpToolSurface.FilterServers），
            // 再并入 agents.json 预设自己声明的服务器（同名以内置为准）。
            var mcpServers = BuildSessionMcpServers("primary");
            McpSessionSummary = string.Join(",", mcpServers.Select(s => Json.StrOf(s, "name") ?? "?")) +
                                $" (builtin+preset={mcpServers.Count})";
            await session.NewSessionAsync(mcpServers).ConfigureAwait(false);

            var version = session.InitializeResult?.AgentVersion ?? "?";
            Post(() =>
            {
                // AgentText 由页头 AGENT 下拉的选中项给出（InitAgents 定），这里不再按 exe 名覆盖。
                ModelText = session.Models.FirstOrDefault()?.Name ?? "?";
                SessionText = session.SessionId ?? "";
                foreach (var m in session.Models)
                {
                    var name = m.Name ?? m.ModelId;
                    if (!Models.Contains(name)) Models.Add(name);
                }
                // SelectedItem 必须落在已填充的 ItemsSource 里，否则 ComboBox 选不中（表现为占位文案）。
                SyncModelMeta();
                EnsureModelSelected();
                AuthMethods.Clear();
                foreach (var m in session.InitializeResult?.AuthMethods ?? [])
                    AuthMethods.Add(new AuthMethodRow(m.Id, m.Name, m.Description));
                AuthStatus = AuthMethods.Count == 0
                    ? "该 agent 未声明 authMethods（无需登录）"
                    : "选择一种方式登录（ACP authenticate）";
                StatusPill = "就绪";
                StatusText = $"就绪 · agent {version} · {session.Models.Count} 个模型 · pid {session.ProcessId}";
                StatusState = "ready";
                AddLog($"会话 {session.SessionId} 已建立（{Cwd}）", "agent");
            });

            await RefreshBillingAsync(session).ConfigureAwait(false);
            await RefreshSessionsAsync().ConfigureAwait(false);

            // 取证钩子：模拟「附件按钮选中了某个文件」，走同一条 @路径 插入路径。
            if (Program.AttachPath is { Length: > 0 } attachPath)
            {
                Post(() => InsertMention(attachPath));
            }

            if (!string.IsNullOrWhiteSpace(autoRunPrompt))
            {
                await SendTextAsync(autoRunPrompt!.Trim()).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                StatusPill = "错误";
                StatusText = "启动失败：" + ex.Message;
                StatusState = "error";
                Rows.Add(new ErrorRow(ex.ToString()));
            });
        }
    }

    /// <summary>
    /// session/new 的 MCP 列表：内置端点按角色过滤后在前，预设 <c>mcpServers</c> 追加在后，
    /// 同名（忽略大小写）以内置为准，避免 agent 侧出现两个同名服务器。
    /// </summary>
    private IReadOnlyList<JsonObject> BuildSessionMcpServers(string role)
    {
        var servers = _surface.FilterServers(_mcp.BuildMcpServers(), role);
        var preset = SelectedAgent?.McpServers;
        if (preset is null || preset.Count == 0) return servers;

        var merged = new List<JsonObject>(servers);
        var names = new HashSet<string>(
            servers.Select(s => Json.StrOf(s, "name") ?? "").Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        foreach (var server in preset)
        {
            var name = Json.StrOf(server, "name") ?? "";
            if (name.Length > 0 && !names.Add(name)) continue;
            merged.Add(server.DeepClone().AsObject());
        }
        return merged;
    }

    private GrokSessionOptions BuildProfile()
    {
        // 本地覆盖项：`--agent-path` 替换 grok 可执行文件，`--mock` 换成 Coax.MockAgent
        // （零额度回归）；两者都沿用 grok 系的参数面。
        var executable = Program.AgentPath;
        if (executable is null && Program.UseMockAgent) executable = Program.ResolveMockAgent();

        // 页头选中的预设：grok 系走 grok 的参数面（含决策 §11-6 的 --no-leader 与模型/强度开关），
        // 其余按 agents.json 的原样命令行启动（`kimi acp`、`codex-acp`、`agy_acp_server.exe`）。
        var preset = SelectedAgent;
        var verbatim = preset is not null
            && !string.Equals(preset.Id, LocalAgentId, StringComparison.Ordinal)
            && !string.Equals(preset.Id, "grok", StringComparison.Ordinal);
        if (!verbatim && executable is null) executable = preset?.Command;

        return new GrokSessionOptions
        {
            Cwd = Cwd,
            ExecutablePath = verbatim ? null : executable,
            CommandOverride = verbatim ? preset!.Command : null,
            ArgsOverride = verbatim ? preset!.Args : [],
            // 预设自带的 env（Agy 的 Gemini 端点等）；grok 的那份由 grok 分支自己设。
            ExtraEnv = verbatim ? preset!.Env : new Dictionary<string, string>(),
            // 设置里切回确认模式时必须同步去掉 --always-approve（附录 B-5）。
            AlwaysApprove = !ApprovalAskMode,
            WriteGuardEnabled = WriteGuardEnabled,
            // 重启后沿用用户在 composer 里选的强度（会话级选项本身不跨进程保留）。
            ReasoningEffort = _effortId,
            Log = message => Post(() => AddLog(message, "agent")),
        };
    }

    private void Hook(GrokSession session)
    {
        session.Update += update => Post(() => Apply(update));
        session.SessionNotification += note => Post(() => ApplyNotification(note));
        session.VendorNotification += (method, payload) => Post(() => AddLog($"{method} {Summarize(payload)}", "vendor"));
        session.ModelsChanged += models => Post(() =>
        {
            Models.Clear();
            foreach (var m in models)
            {
                var name = m.Name ?? m.ModelId;
                if (!Models.Contains(name)) Models.Add(name);
            }
            SyncModelMeta();
            EnsureModelSelected();
        });
        session.LiveSessionsChanged += live => _ = RefreshSessionsAsync();
        session.FileWritten += written => Post(() =>
        {
            var entry = _changes.Record(written);
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(ChangeTitle));
            AddLog($"写盘 {entry.FileName} (+{entry.Added} -{entry.Removed})", "write");
        });
        session.PermissionRequested += request => Post(() => ShowPermissionCard(request));
        session.ProcessExited += code => Post(() =>
        {
            StatusPill = "错误";
            StatusText = $"agent 进程已退出 (code={code?.ToString() ?? "null"})";
            StatusState = "error";
            IsBusy = false;
        });

        session.PermissionSelector = RequestPermissionAsync;
        session.ElicitationHandler = RequestElicitationAsync;

        // 报文抓取一处分发：主会话通道 + 归档文件（§4.13 与双跑对照基线）。
        Action<string, string> tap = (direction, raw) => OnWire(InsPrimaryChannelId, direction, raw);
        if (_wireLog is { } wireLog)
        {
            Action<string, string> archive = wireLog.Record;
            tap += (direction, raw) => archive(direction, raw);
        }
        session.WireTap = tap;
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
            raw.Length > 400 ? raw[..400] + "…" : raw)
        {
            IsError = error,
            IsPhase = !error && direction != "out",
        };
        Post(() =>
        {
            AppendInsEvent(line);
            ReverseRequestText = _session is null
                ? ""
                : string.Join("  ", _session.ReverseRequestCounts.Select(kv => $"{kv.Key}×{kv.Value}"));
        });
    }

    private static string NowClock() => DateTimeOffset.Now.ToString("HH:mm:ss");

    /// <summary>把一条事件写进它的通道；该通道正被选中时，时间线同步插到最前面。</summary>
    private void AppendInsEvent(WireLine line)
    {
        if (!_insByChannel.TryGetValue(line.Channel, out var list))
        {
            list = [];
            _insByChannel[line.Channel] = list;
        }
        list.Insert(0, line);
        while (list.Count > WireLineLimit) list.RemoveAt(list.Count - 1);

        if (InsChannels.FirstOrDefault(c => c.Id == line.Channel) is { } channel) channel.Count = list.Count;
        if (SelectedInsChannel?.Id == line.Channel)
        {
            WireLines.Insert(0, line);
            while (WireLines.Count > WireLineLimit) WireLines.RemoveAt(WireLines.Count - 1);
            HasInsTimelineMore = WireLines.Count >= WireLineLimit;
            OnPropertyChanged(nameof(InsTimelineEmpty));
            OnPropertyChanged(nameof(HasInsEvents));
            RefreshInsSteps();
        }
        RefreshInsHeader();
    }

    private async Task RestartAsync(string? prompt)
    {
        var old = _session;
        if (old is not null)
        {
            try { await old.StopAsync().ConfigureAwait(false); }
            catch { /* 进程可能已退出 */ }
            try { await old.DisposeAsync().ConfigureAwait(false); }
            catch { /* 同上 */ }
        }
        Post(() =>
        {
            Rows.Clear();
            _toolRows.Clear();
            _assistantRow = null;
            Changes.Clear();
            AddAction("已重启会话", "agent", "已重启会话");
        });
        await StartAsync(prompt).ConfigureAwait(false);
    }

    // ───────────────────────────── 发送与更新 ─────────────────────────────

    [RelayCommand(CanExecute = nameof(CanSend))]
    private Task SendAsync()
    {
        var images = PendingImages.ToList();
        var text = InputText?.Trim() ?? "";
        if (images.Count > 0) ClearPendingImages();
        return SendTextAsync(text, images: images);
    }

    [RelayCommand]
    private void UseCommand(CommandItem? item)
    {
        if (item is null) return;
        PaletteOpen = false;
        if (item.Source == "agent")
        {
            InputText = "/" + item.Name + " ";
            return;
        }
        RunAppCommand(item.Name);
    }

    /// <summary>
    /// 发送一轮。文本由调用方传入，不从刚在 UI 线程写入的绑定属性回读（存在竞态）。
    /// 回合进行中（busy）则进队列，本轮结束后逐条自动发送（C10 busy 队列）。
    /// </summary>
    private async Task SendTextAsync(string text, bool autoContinue = false,
        IReadOnlyList<ImageAttachment>? images = null)
    {
        images ??= [];
        if (text.Length == 0 && images.Count == 0) return;
        if (IsBusy && !autoContinue)
        {
            Post(() =>
            {
                QueuedMessages.Add(new QueuedMessage(text) { Owner = this, Images = images });
                RefreshQueued();
                InputText = "";
                AddLog($"消息已排队（当前回合结束后自动发送）：{Truncate(text, 40)}", "chat");
            });
            ScrollRequested?.Invoke();
            return;
        }
        var session = _session;
        if (session is null) return;
        // 用户发起的回合重置续跑计数；auto-continue 自身的续跑沿用计数（上限由配置 maxConsecutive 兜）。
        if (!autoContinue) _autoContinueCount = 0;

        PaletteOpen = false;
        Post(() =>
        {
            InputText = "";
            IsBusy = true;
            StatusPill = "工作中";
            StatusText = "工作中";
            StatusState = "running";
            var shown = text.Length > 0 ? text : "（图片）";
            if (images.Count > 0) shown += $" ［{images.Count} 张图片］";
            Rows.Add(new UserRow(shown));
            _assistantRow = null;
            _toolRows.Clear();
            _turnAssistantText = "";
        });
        ScrollRequested?.Invoke();

        AutoContinueDecision decision = new(false, null, "auto-continue 未启用（界面开关关）");
        try
        {
            // ACP content blocks：文本 + 每张图一个 {type:"image",mimeType,data}。
            var blocks = new List<System.Text.Json.Nodes.JsonObject>();
            if (text.Length > 0) blocks.Add(new System.Text.Json.Nodes.JsonObject { ["type"] = "text", ["text"] = text });
            foreach (var image in images) blocks.Add(image.ToBlock());
            var result = await session.PromptAsync(blocks).ConfigureAwait(false);
            Post(() =>
            {
                StatusPill = "就绪";
                StatusText = $"回合结束 ({result.StopReason}) · {result.Usage?.TotalTokens ?? 0} tokens";
                StatusState = "ready";
                if (_assistantRow is null) AddSystem("(本回合无文本输出)");
            });
            // auto-continue 判定（plan §4.9）：fail-closed，未启用 / 超上限 / 未命中都不续跑。
            decision = AutoContinueEnabled
                ? _automation.EvaluateAutoContinue(_turnAssistantText, result.StopReason, _autoContinueCount)
                : new AutoContinueDecision(false, null, "auto-continue 未启用（界面开关关）");
            Post(() => AddLog("auto-continue：" + decision.Reason, "automation"));
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                Rows.Add(new ErrorRow(ex.Message));
                StatusState = "error";
                StatusPill = "错误";
                StatusText = "回合失败：" + ex.Message;
            });
        }
        finally
        {
            Post(() => IsBusy = false);
            await RefreshBillingAsync(session).ConfigureAwait(false);
        }

        if (decision.Continue && decision.Prompt is { Length: > 0 } prompt)
        {
            _autoContinueCount++;
            Post(() => AddLog($"auto-continue 第 {_autoContinueCount} 次续跑：{Truncate(prompt, 60)}", "automation"));
            await SendTextAsync(prompt, autoContinue: true).ConfigureAwait(false);
        }
        else
        {
            // 无续跑才排空队列（排空发生在 finally 的 IsBusy=false 之后；IsBusy 保护防止与续跑并发）。
            Post(() => _ = DrainQueueAsync());
        }
    }

    /// <summary>在 UI 线程排空排队消息：逐条按原发送路径发送（Post FIFO 串行，IsBusy 防并发）。</summary>
    private async Task DrainQueueAsync()
    {
        if (IsBusy || QueuedMessages.Count == 0) return;
        var next = QueuedMessages[0];
        QueuedMessages.RemoveAt(0);
        RefreshQueued();
        await SendTextAsync(next.Text, images: next.Images).ConfigureAwait(false);
    }

    private void Apply(GrokUpdate update)
    {
        switch (update.Kind)
        {
            case GrokUpdateKind.AgentMessageChunk:
                AppendAssistant(update.Text ?? "");
                break;

            case GrokUpdateKind.AgentThoughtChunk:
                AppendThought(update.Text ?? "");
                break;

            case GrokUpdateKind.ToolCall:
                UpsertTool(update, isUpdate: false);
                break;

            case GrokUpdateKind.ToolCallUpdate:
                UpsertTool(update, isUpdate: true);
                break;

            case GrokUpdateKind.Plan:
                ApplyPlan(update.Payload);
                break;

            case GrokUpdateKind.AvailableCommandsUpdate:
                ApplyCommands(update.Commands);
                break;

            case GrokUpdateKind.UsageUpdate:
                if (Json.Long(update.Payload["totalTokens"]) is { } tokens)
                {
                    UsageText = $"{tokens} tokens";
                    SetTurnTokens(tokens);
                }
                break;

            case GrokUpdateKind.SessionInfoUpdate:
                // 标题变化只在状态栏体现，不进会话流（与 ChatACP 一致：不刷屏）。
                if (Json.StrOf(update.Payload, "title") is { Length: > 0 } title)
                {
                    SessionText = title;
                }
                break;

            default:
                if (update.RawKind.Length > 0) AddLog(update.RawKind, "update");
                break;
        }
    }

    private void ApplyNotification(GrokSessionNotification note)
    {
        switch (note.Kind)
        {
            case GrokProtocol.NotificationKind.TurnCompleted:
                if (note.Usage?.TotalTokens is { } total)
                {
                    UsageText = $"{total:N0} tokens（本回合）";
                    SetTurnTokens(total);
                }
                break;
            case "model_changed":
                if (Json.StrOf(note.Payload["update"] as JsonObject ?? note.Payload, "model_id") is { } id)
                {
                    ModelText = _session?.Models.FirstOrDefault(m => m.ModelId == id)?.Name ?? id;
                    SyncModelMeta();
                }
                break;
        }
    }

    private void AppendAssistant(string chunk)
    {
        if (chunk.Length == 0 || _assistantRow is null && chunk.Trim().Length == 0) return;
        _turnAssistantText += chunk;
        if (_assistantRow is null)
        {
            _assistantRow = new AssistantRow(chunk);
            Rows.Add(_assistantRow);
        }
        else
        {
            _assistantRow.Text += chunk;
        }
        ScrollRequested?.Invoke();
    }

    private void AppendThought(string chunk)
    {
        if (chunk.Length == 0) return;
        var last = Rows.Count > 0 ? Rows[^1] as ThoughtRow : null;
        if (last is { IsRunning: true })
        {
            last.Text += chunk;
        }
        else
        {
            if (last is not null) last.IsRunning = false;
            Rows.Add(new ThoughtRow(chunk));
        }
        ScrollRequested?.Invoke();
    }

    private void UpsertTool(GrokUpdate update, bool isUpdate)
    {
        var call = update.ToolCall;
        if (call is null) return;
        var id = call.ToolCallId ?? Guid.NewGuid().ToString();

        if (!_toolRows.TryGetValue(id, out var row))
        {
            var name = call.ToolName ?? call.Title ?? "tool";
            row = new ToolRow(id, name, call.Kind ?? "other", call.Title ?? name);
            row.Sections.Add(new ToolSection("输入", "input", call.InputJson ?? "{}"));
            HookToolRow(row, Cwd);
            _toolRows[id] = row;
            Rows.Add(row);
        }

        if (call.ToolName is { Length: > 0 } toolName && row.Name == row.Title) { /* 名称已就绪 */ }
        if (call.Status is { Length: > 0 } status) row.Status = status;
        if (call.Path is { Length: > 0 } path) row.Path = path;
        if (call.Kind is { Length: > 0 } kind) row.KindTag = kind;
        if (call.Title is { Length: > 0 } title && isUpdate) row.Title = title;

        if (isUpdate)
        {
            var output = TextOf(update.Payload["content"]);
            if (output.Length > 0 && row.Sections.All(s => s.Kind != "output"))
            {
                row.Sections.Add(new ToolSection("输出", "output", output));
            }
            else if (output.Length > 0)
            {
                var index = row.Sections.ToList().FindIndex(s => s.Kind == "output");
                row.Sections[index] = new ToolSection("输出", "output", output);
            }
            if (Json.StrOf(update.Payload, "status") == "completed") row.IsExpanded = false;
        }

        RefreshTrajectory();
        ScrollRequested?.Invoke();
    }

    // ── C13：工具调用轨迹（按会话流顺序列出每次工具调用的时刻/类别/状态/目标）──

    public ObservableCollection<TrajectoryRow> Trajectory { get; } = [];

    public bool HasTrajectory => Trajectory.Count > 0;

    public string TrajectoryCountText => $"{Trajectory.Count} 次工具调用";

    public void RefreshTrajectory()
    {
        Trajectory.Clear();
        foreach (var tool in Rows.OfType<ToolRow>())
        {
            Trajectory.Add(new TrajectoryRow(
                tool.StartedAt.ToString("HH:mm:ss"),
                tool.Title,
                tool.KindTag,
                tool.Status,
                tool.Path));
        }
        OnPropertyChanged(nameof(HasTrajectory));
        OnPropertyChanged(nameof(TrajectoryCountText));
    }

    private void ApplyPlan(JsonObject payload)
    {
        if (payload["entries"] is not JsonArray entries) return;
        var list = new List<PlanEntryViewModel>();
        foreach (var item in entries.OfType<JsonObject>())
        {
            list.Add(new PlanEntryViewModel(
                Json.StrOf(item, "content") ?? "",
                Json.StrOf(item, "status") ?? "pending",
                Json.StrOf(item, "priority") ?? "medium"));
        }
        PlanEntries = new ObservableCollection<PlanEntryViewModel>(list);
        PlanSummary = $"计划 {list.Count(e => e.IsDone)}/{list.Count}";
        OnPropertyChanged(nameof(HasPlan));

        // 会话流里也留一份清单：ChatACP 同时有 .plan-row 与右上角悬浮胶囊两种呈现。
        // C2：旧 plan 行若还在待审批，标为过期（cindy expired 语义）；新行挂 Owner 出审批条。
        if (Rows.LastOrDefault(r => r is PlanRow) is { } existing)
        {
            if (((PlanRow)existing).ReviewState == PlanRow.ReviewPending) ((PlanRow)existing).ReviewState = "expired";
            Rows.Remove(existing);
        }
        Rows.Add(new PlanRow(list) { Owner = this });
    }

    private void ApplyCommands(IReadOnlyList<JsonObject> commands)
    {
        Commands.Clear();
        foreach (var c in commands)
        {
            var name = Json.StrOf(c, "name");
            if (string.IsNullOrEmpty(name)) continue;
            Commands.Add(new CommandItem(name!, Json.StrOf(c, "description") ?? "", "agent"));
        }
        RefreshPaletteHits();
    }

    // ───────────────────────────── 权限与提问 ─────────────────────────────

    /// <summary>自动批准档位下代替用户做出的选择（allow_once 优先）。</summary>
    private static string? AutoOptionId(GrokPermissionRequest request) =>
        request.Options.FirstOrDefault(o =>
            string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase))?.OptionId
        ?? request.Options.FirstOrDefault()?.OptionId;

    /// <summary>自动拒绝时选 reject 选项；没有拒绝项则返回 null（按取消处理）。</summary>
    private static string? RejectOptionId(GrokPermissionRequest request) =>
        request.Options.FirstOrDefault(o =>
            (o.Kind ?? "").StartsWith("reject", StringComparison.OrdinalIgnoreCase))?.OptionId;

    /// <summary>策略匹配的候选：工具标题、工具类别、_meta 里的目标路径。</summary>
    private static (string Title, string? Kind, string? Path) PermissionCandidates(GrokPermissionRequest request)
    {
        var title = Json.StrOf(request.ToolCall, "title") ?? "工具调用";
        var kind = Json.StrOf(request.ToolCall, "kind");
        var metaObject = Json.Obj(request.ToolCall["_meta"])?["x.ai/tool"] as JsonObject;
        var path = metaObject?["input"] is JsonObject input ? Json.StrOf(input, "path") : null;
        return (title, kind, path);
    }

    /// <summary>对外的策略判定入口（设置页与取证共用同一份匹配逻辑）。</summary>
    public (string Verdict, string Reason) ExplainPermission(string title, string? kind, string? path)
    {
        var (verdict, reason) = _confirmPolicy.Explain(title, kind, path);
        return (verdict.ToString().ToLowerInvariant(), reason);
    }

    private void ShowPermissionCard(GrokPermissionRequest request)
    {
        var (title, kind, path) = PermissionCandidates(request);
        var (verdict, reason) = _confirmPolicy.Explain(title, kind, path);
        var forcedAsk = reason.StartsWith("ask:", StringComparison.Ordinal);

        var options = request.Options.Select(o =>
            new PermissionOptionViewModel(o.OptionId, o.Name ?? o.OptionId, o.Kind ?? ""));

        string? auto = verdict switch
        {
            ConfirmVerdict.Deny => RejectOptionId(request),
            ConfirmVerdict.Allow => AutoOptionId(request),
            _ when forcedAsk => null,
            _ => ApprovalAskMode ? null : AutoOptionId(request),
        };
        var autoChosen = auto is null ? null : request.Options.FirstOrDefault(o => o.OptionId == auto);
        var detail = verdict switch
        {
            ConfirmVerdict.Deny => $"审批策略命中 {reason}，已自动拒绝。",
            ConfirmVerdict.Allow => $"审批策略命中 {reason}，已自动允许。",
            _ when forcedAsk => $"审批策略要求确认（{reason}）。",
            _ => ApprovalAskMode ? "该工具请求权限确认。" : "已按自动批准档位处理（设置中可切回确认模式）。",
        };
        var row = new PermissionCardRow(title, detail, path, options, ResolvePermissionCard);
        // 自动档位下直接落定为已决，卡片只作审计记录，不再显示可点选项。
        if (auto is not null)
        {
            row.IsResolved = true;
            row.ResolvedText = (verdict == ConfirmVerdict.Deny ? "已自动拒绝：" : "已自动允许：") +
                               (autoChosen?.Name ?? auto);
        }

        Rows.Add(row);
    }

    private void ResolvePermissionCard(PermissionCardRow row, string? optionId)
    {
        row.IsResolved = true;
        var chosen = row.Options.FirstOrDefault(o => o.OptionId == optionId);
        row.ResolvedText = chosen is null
            ? "已取消"
            : (chosen.IsReject ? "已拒绝" : "已允许") + "：" + chosen.Name;
        if (_pendingPermissions.TryGetValue(row.Title, out var tcs))
        {
            _pendingPermissions.Remove(row.Title);
            tcs.TrySetResult(optionId);
        }
    }

    private async Task<string?> RequestPermissionAsync(GrokPermissionRequest request)
    {
        var (title, kind, path) = PermissionCandidates(request);
        var (verdict, reason) = _confirmPolicy.Explain(title, kind, path);

        if (verdict == ConfirmVerdict.Deny)
        {
            Post(() => AddLog($"权限自动拒绝：{title}（{reason}）", "permission"));
            return RejectOptionId(request);
        }

        if (verdict == ConfirmVerdict.Allow)
        {
            Post(() => AddLog($"权限自动允许：{title}（{reason}）", "permission"));
            return AutoOptionId(request);
        }

        // ask 规则命中时即使处在自动批准档位也要等用户；未命中任何规则才沿用档位。
        if (!ApprovalAskMode && !reason.StartsWith("ask:", StringComparison.Ordinal)) return AutoOptionId(request);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingPermissions) _pendingPermissions[title] = tcs;
        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task<JsonObject> RequestElicitationAsync(JsonObject parameters)
    {
        var fields = ParseElicitationFields(parameters);
        var message = Json.StrOf(parameters, "message") ?? "需要补充输入";
        var mode = Json.StrOf(parameters, "mode") ?? "form";

        if (Program.AutoElicitSeconds > 0)
        {
            // 取证钩子：自动化轮里让表单可见若干秒后自动提交，避免回合永久挂起。
            var delay = TimeSpan.FromSeconds(Program.AutoElicitSeconds);
            var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                var row = new ElicitationCardRow(message, mode, fields, (r, action, answers) =>
                {
                    r.IsResolved = true;
                    r.ResolvedText = action == "accept" ? "已提交（自动）" : "已" + action;
                    pending.TrySetResult(action == "accept"
                        ? new JsonObject { ["action"] = "accept", ["content"] = ToJson(answers) }
                        : new JsonObject { ["action"] = action });
                });
                Rows.Add(row);
                ScrollRequested?.Invoke();
                _ = Task.Delay(delay).ContinueWith(_ => Post(() => row.SubmitCommand.Execute(null)));
            });
            return await pending.Task.ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            var row = new ElicitationCardRow(message, mode, fields, (r, action, answers) =>
            {
                r.IsResolved = true;
                r.ResolvedText = action == "accept" ? "已提交" : action == "decline" ? "已拒绝" : "已取消";
                tcs.TrySetResult(action == "accept"
                    ? new JsonObject { ["action"] = "accept", ["content"] = ToJson(answers) }
                    : new JsonObject { ["action"] = action });
            });
            Rows.Add(row);
            ScrollRequested?.Invoke();
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    private static List<ElicitationFieldViewModel> ParseElicitationFields(JsonObject parameters)
    {
        var fields = new List<ElicitationFieldViewModel>();
        var schema = Json.Obj(parameters["requestedSchema"]);
        var props = Json.Obj(schema?["properties"]);
        if (props is null) return fields;

        var required = new List<string>();
        if (schema?["required"] is JsonArray req)
        {
            foreach (var item in req)
            {
                if (Json.Str(item) is { } name) required.Add(name);
            }
        }

        foreach (var kv in props)
        {
            if (kv.Value is not JsonObject prop) continue;
            var choices = new List<ElicitationOptionViewModel>();
            if (prop["oneOf"] is JsonArray oneOf)
            {
                foreach (var o in oneOf.OfType<JsonObject>())
                {
                    var value = Json.StrOf(o, "const") ?? Json.StrOf(o, "value") ?? "";
                    choices.Add(new ElicitationOptionViewModel(value,
                        Json.StrOf(o, "title") ?? value,
                        Json.StrOf(o, "description") ?? ""));
                }
            }
            else if (prop["enum"] is JsonArray en)
            {
                foreach (var v in en)
                {
                    if (Json.Str(v) is { } s) choices.Add(new ElicitationOptionViewModel(s, s, ""));
                }
            }

            object? initial = null;
            if (prop["default"] is JsonValue dv)
            {
                if (dv.TryGetValue<bool>(out var b)) initial = b;
                else if (dv.TryGetValue<string>(out var s)) initial = s;
            }

            fields.Add(new ElicitationFieldViewModel(
                kv.Key,
                Json.StrOf(prop, "title") ?? kv.Key,
                Json.StrOf(prop, "description"),
                Json.StrOf(prop, "type") ?? "string",
                required.Contains(kv.Key),
                choices,
                initial));
        }
        return fields;
    }

    private static JsonObject ToJson(IReadOnlyDictionary<string, object?> answers)
    {
        var o = new JsonObject();
        foreach (var kv in answers)
        {
            o[kv.Key] = kv.Value switch
            {
                null => null,
                bool b => JsonValue.Create(b),
                string s => JsonValue.Create(s),
                int i => JsonValue.Create(i),
                _ => JsonValue.Create(kv.Value.ToString()),
            };
        }
        return o;
    }

    // ───────────────────────────── 变更条动作 ─────────────────────────────

    [RelayCommand]
    private async Task KeepAllAsync()
    {
        await _changes.KeepAllAsync().ConfigureAwait(false);
        Post(() =>
        {
            _changes.PruneResolved();
            OnPropertyChanged(nameof(ChangeTitle));
            OnPropertyChanged(nameof(HasChanges));
        });
    }

    [RelayCommand]
    private async Task UndoAllAsync()
    {
        await _changes.UndoAllAsync().ConfigureAwait(false);
        Post(() =>
        {
            _changes.PruneResolved();
            OnPropertyChanged(nameof(ChangeTitle));
            OnPropertyChanged(nameof(HasChanges));
        });
    }

    [RelayCommand]
    private async Task KeepChangeAsync(ChangeEntry? entry)
    {
        if (entry is null) return;
        await _changes.KeepAsync(entry).ConfigureAwait(false);
        Post(() =>
        {
            _changes.PruneResolved();
            OnPropertyChanged(nameof(ChangeTitle));
            OnPropertyChanged(nameof(HasChanges));
        });
    }

    [RelayCommand]
    private async Task UndoChangeAsync(ChangeEntry? entry)
    {
        if (entry is null) return;
        await _changes.UndoAsync(entry).ConfigureAwait(false);
        Post(() =>
        {
            _changes.PruneResolved();
            OnPropertyChanged(nameof(ChangeTitle));
            OnPropertyChanged(nameof(HasChanges));
        });
    }

    [RelayCommand]
    private void ShowDiff(ChangeEntry? entry)
    {
        if (entry is null) return;
        SelectedDiffFile = entry;
        DiffOpen = true;
    }

    /// <summary>让工具行的路径动作落到宿主上（nx 的 openFile / openDiff 的回调注册）。</summary>
    private void HookToolRow(ToolRow row, string basePath) =>
        row.Activated += r => OpenToolPath(r, basePath);

    /// <summary>
    /// nx 的 <c>tool-row--action</c> 点击：读类工具开文件（<c>openFile</c>），
    /// 其余开 Diff（<c>openDiff</c>）。本机 Diff 面板按变更台账取行，台账里没有该文件时
    /// 退化成打开文件视图（ChatACP 的 openDiff 由扩展宿主现场算 diff，桌面端没有这条通道）。
    /// </summary>
    private void OpenToolPath(ToolRow row, string basePath)
    {
        if (row.Path.Length == 0) return;
        var path = ResolveToolPath(row.Path, basePath);
        var tracked = DiffFiles.FirstOrDefault(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));

        if (row.KindTag != "read" && tracked is not null)
        {
            ShowDiff(tracked);
            return;
        }

        FileViewer.Open(path);
        SidePaneTab = 1;
        SidePaneOpen = true;
    }

    /// <summary>把工具路径变成绝对路径：<c>file://</c> 形式的 locations 先取 LocalPath，其余相对 basePath 解析。</summary>
    private static string ResolveToolPath(string path, string basePath)
    {
        var raw = path.Trim();
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile) raw = uri.LocalPath;
        var full = Path.IsPathRooted(raw) ? raw : Path.Combine(basePath, raw);
        try
        {
            return Path.GetFullPath(full);
        }
        catch (Exception)
        {
            return full;
        }
    }

    [RelayCommand]
    private void SelectDiffFile(ChangeEntry? entry)
    {
        if (entry is null) return;
        SelectedDiffFile = entry;
        DiffOpen = true;
    }

    /// <summary>开/关右侧 SidePane（rail 按钮 + Ctrl+B）。</summary>
    [RelayCommand]
    private void ToggleSidePane()
    {
        var open = !SidePaneOpen;
        if (open) CloseMainPanels();
        SidePaneOpen = open;
        if (open) FileTree.LoadRoots();
    }

    /// <summary>C16：Ctrl+Shift+F 打开文件面板并聚焦筛选框（宿主侧负责真正 set focus）。</summary>
    public event Action? FileTreeSearchFocusRequested;

    [RelayCommand]
    private void FocusFileTreeSearch()
    {
        if (!SidePaneOpen)
        {
            CloseMainPanels();
            SidePaneOpen = true;
        }
        FileTree.LoadRoots();
        FileTreeSearchFocusRequested?.Invoke();
    }

    /// <summary>开/关底部终端面板（rail 按钮 + Ctrl+`）；打开时首启 pwsh。</summary>
    [RelayCommand]
    private void ToggleTerminal()
    {
        var open = !TerminalOpen;
        if (open) CloseMainPanels();
        TerminalOpen = open;
        if (open) Terminal.EnsureStarted();
    }

    partial void OnSelectedDiffFileChanged(ChangeEntry? value)
    {
        foreach (var c in Changes) c.IsSelected = ReferenceEquals(c, value);
        if (value is null)
        {
            DiffTitle = "";
            DiffLines.Clear();
            DiffHunks.Clear();
            OnPropertyChanged(nameof(HasDiffHunks));
            return;
        }
        DiffTitle = $"{value.FileName}  ({value.Folder})   +{value.Added} -{value.Removed}";
        DiffLines.Clear();
        foreach (var line in value.DiffLines) DiffLines.Add(line);
        DiffHunks.Clear();
        foreach (var hunk in value.Hunks) DiffHunks.Add(hunk);
        OnPropertyChanged(nameof(HasDiffHunks));
    }

    [RelayCommand]
    private void StageDiffHunk(HunkRow? hunk)
    {
        if (hunk is null) return;
        hunk.IsStaged = true;
    }

    [RelayCommand]
    private void UnstageDiffHunk(HunkRow? hunk)
    {
        if (hunk is null) return;
        hunk.IsStaged = false;
    }

    [RelayCommand]
    private async Task RevertDiffHunkAsync(HunkRow? hunk)
    {
        if (hunk is null || SelectedDiffFile is not { } entry) return;
        var fresh = await _changes.RevertHunkAsync(entry, hunk);
        if (fresh is not null && !ReferenceEquals(fresh, entry)) SelectedDiffFile = fresh;
        OnPropertyChanged(nameof(ChangeTitle));
        OnPropertyChanged(nameof(HasChanges));
    }

    // ───────────────────────────── 额度 ─────────────────────────────

    private async Task RefreshBillingAsync(GrokSession session)
    {
        try
        {
            var snap = await session.GetBillingAsync().ConfigureAwait(false);
            Post(() =>
            {
                var config = Json.Obj(snap.Raw["config"]) ?? snap.Raw;
                var percent = Json.Long(config["creditUsagePercent"]) ?? snap.UsedPercent ?? 0;
                var tier = Json.StrOf(snap.Raw, "subscription_tier") ?? snap.Tier ?? "未知档位";
                var period = Json.Obj(config["currentPeriod"]);
                var type = Json.StrOf(period, "type") ?? "";
                var end = Json.StrOf(period, "end");
                var endText = "";
                if (end is not null && DateTimeOffset.TryParse(end, out var when))
                {
                    endText = " · " + (when - DateTimeOffset.UtcNow).TotalDays.ToString("0.0") + " 天后重置";
                }
                QuotaPercent = percent;
                InsUsageUnknown = percent <= 0;
                QuotaText = $"{tier} · 已用 {percent:0.#}%{endText}";
                QuotaTooltip = $"{tier} · {PeriodName(type)}已用 {percent:0.#}%{endText}";
            });
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                QuotaText = "额度读取失败：" + ex.Message;
                QuotaTooltip = QuotaText;
                InsUsageUnknown = true;
            });
        }
    }

    private static string PeriodName(string type) => type switch
    {
        "USAGE_PERIOD_TYPE_WEEKLY" => "周额度",
        "USAGE_PERIOD_TYPE_MONTHLY" => "月额度",
        "USAGE_PERIOD_TYPE_DAILY" => "日额度",
        _ => type.Length > 0 ? type : "额度",
    };

    // ───────────────────────────── 会话历史 ─────────────────────────────

    /// <summary>会话历史过滤词（标题 / sessionId 子串，大小写不敏感）。</summary>
    [ObservableProperty]
    private string _sessionFilter = "";

    /// <summary>磁盘上还有下一页（100 条/页，游标来自 <see cref="GrokSessionListResult.NextCursor"/>）。</summary>
    [ObservableProperty]
    private bool _hasMoreSessions;

    private string? _sessionCursor;
    private bool _sessionsLoading;

    /// <summary>置顶会话 id（R2）；持久化到 <c>~/.chatacp/pinned-sessions.json</c>。</summary>
    private readonly HashSet<string> _pinnedSessions = new(StringComparer.Ordinal);

    private string PinsPath => Path.Combine(SharedConfig.Home, "pinned-sessions.json");

    private void LoadPins()
    {
        _pinnedSessions.Clear();
        try
        {
            if (!File.Exists(PinsPath)) return;
            if (JsonNode.Parse(File.ReadAllText(PinsPath)) is not JsonObject root) return;
            if (root[Cwd] is JsonArray list)
                foreach (var node in list)
                    if (node is JsonValue v && v.TryGetValue<string>(out var id)) _pinnedSessions.Add(id);
        }
        catch (Exception)
        {
            // 坏文件按「没有置顶」处理，不影响历史加载。
        }
    }

    private void SavePins()
    {
        try
        {
            var root = File.Exists(PinsPath) && JsonNode.Parse(File.ReadAllText(PinsPath)) is JsonObject existing
                ? existing
                : new JsonObject();
            var list = new JsonArray();
            foreach (var id in _pinnedSessions) list.Add(id);
            root[Cwd] = list;
            Directory.CreateDirectory(SharedConfig.Home);
            File.WriteAllText(PinsPath, root.ToJsonString());
        }
        catch (Exception ex)
        {
            AddLog("保存置顶失败：" + ex.Message, "session");
        }
    }

    /// <summary>重命名中的条目与其草稿标题（R2）；null 表示没有打开重命名条。</summary>
    [ObservableProperty]
    private SessionListItem? _renamingSession;

    [ObservableProperty]
    private string _renameSessionTitle = "";

    public bool HasRenamingSession => RenamingSession is not null;

    partial void OnRenamingSessionChanged(SessionListItem? value) =>
        OnPropertyChanged(nameof(HasRenamingSession));

    /// <summary>快捷键一览浮层（Ctrl+/）。</summary>
    [ObservableProperty]
    private bool _shortcutsOpen;

    /// <summary>C4：非 null 时会话历史只显示该 worker 创建的磁盘会话。</summary>
    [ObservableProperty]
    private string? _historyWorkerId;

    public bool IsWorkerHistory => HistoryWorkerId is not null;

    public string HistoryTitle => HistoryWorkerId is null
        ? "会话历史（~/.grok/sessions）"
        : $"worker 会话历史（{SelectedWorker?.Label ?? HistoryWorkerId}）";

    public string HistoryScopeText => HistoryWorkerId is null
        ? ""
        : $"范围：{HistoryWorkerId} 的会话（{WorkerSessionIds(HistoryWorkerId).Count} 个已知）；点条目挂回该 worker。";

    partial void OnHistoryWorkerIdChanged(string? value)
    {
        OnPropertyChanged(nameof(IsWorkerHistory));
        OnPropertyChanged(nameof(HistoryTitle));
        OnPropertyChanged(nameof(HistoryScopeText));
    }

    private HashSet<string> WorkerSessionIds(string workerId) =>
        _workers.Sessions(workerId)
            .Select(s => s.SessionId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.Ordinal);

    private string? HistoryActiveSessionId()
    {
        if (HistoryWorkerId is not { } workerId) return _session?.SessionId;
        var activeLocal = WorkerSessionTabs.FirstOrDefault(t => t.IsActive)?.LocalId;
        return _workers.Sessions(workerId)
            .FirstOrDefault(s => activeLocal is not null && s.LocalId == activeLocal)?.SessionId;
    }

    public string SessionCountText => Sessions.Count == 0
        ? "0 个会话"
        : $"{Sessions.Count} 个会话" + (HasMoreSessions ? "（可加载更多）" : "");

    partial void OnSessionFilterChanged(string value) => ApplySessionFilter();

    partial void OnHasMoreSessionsChanged(bool value) => OnPropertyChanged(nameof(SessionCountText));

    /// <summary>待确认删除的会话（两步删除：先选中，再点确认，避免误删磁盘历史）。</summary>
    [ObservableProperty]
    private SessionListItem? _pendingDeleteSession;

    public bool HasPendingDeleteSession => PendingDeleteSession is not null;

    public string PendingDeleteText => PendingDeleteSession is null
        ? ""
        : $"确认删除《{PendingDeleteSession.Title}》？磁盘目录会一并移除，不可恢复。";

    partial void OnPendingDeleteSessionChanged(SessionListItem? value)
    {
        OnPropertyChanged(nameof(HasPendingDeleteSession));
        OnPropertyChanged(nameof(PendingDeleteText));
    }

    /// <summary>当前页的完整列表（过滤前），过滤只影响 <see cref="Sessions"/> 的可见项。</summary>
    private readonly List<SessionListItem> _sessionPage = [];

    private Task RefreshSessionsAsync()
    {
        return LoadSessionPageAsync(cursor: null, append: false);
    }

    private Task LoadSessionPageAsync(string? cursor, bool append)
    {
        if (_sessionsLoading) return Task.CompletedTask;
        _sessionsLoading = true;
        var scopeIds = HistoryWorkerId is { } workerId ? WorkerSessionIds(workerId) : null;
        var pinned = new HashSet<string>(_pinnedSessions, StringComparer.Ordinal);
        return Task.Run(() =>
        {
            List<SessionListItem> items = [];
            string? next = null;
            try
            {
                var result = GrokSessionDisk.ListSessions(Cwd, cursor);
                next = result.NextCursor;
                items = result.Sessions
                    .Where(s => scopeIds is null || scopeIds.Contains(s.SessionId))
                    .Select(s => new SessionListItem(
                        s.SessionId,
                        string.IsNullOrWhiteSpace(s.Title) ? "(未命名会话)" : s.Title!,
                        Short(s.UpdatedAt ?? s.CreatedAt),
                        s.NumMessages,
                        s.ModelId) { IsPinned = pinned.Contains(s.SessionId) })
                    .OrderByDescending(i => i.IsPinned)
                    .ToList();
            }
            catch
            {
                // 磁盘不可读时保留旧页，仅结束加载态。
            }

            Post(() =>
            {
                _sessionsLoading = false;
                if (!append) _sessionPage.Clear();
                _sessionPage.AddRange(items);
                _sessionCursor = next;
                HasMoreSessions = next is not null;
                ApplySessionFilter();
            });
        });
    }

    [RelayCommand]
    private Task LoadMoreSessionsAsync() =>
        HasMoreSessions ? LoadSessionPageAsync(_sessionCursor, append: true) : Task.CompletedTask;

    private void ApplySessionFilter()
    {
        var needle = (SessionFilter ?? "").Trim();
        var active = HistoryActiveSessionId();
        var scopeIds = HistoryWorkerId is { } workerId ? WorkerSessionIds(workerId) : null;
        Sessions.Clear();
        foreach (var item in _sessionPage.OrderByDescending(i => i.IsPinned))
        {
            if (scopeIds is not null && !scopeIds.Contains(item.SessionId)) continue;
            item.IsPinned = _pinnedSessions.Contains(item.SessionId);
            if (needle.Length > 0
                && item.Title.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0
                && item.SessionId.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }
            item.IsActive = active is not null && string.Equals(item.SessionId, active, StringComparison.Ordinal);
            Sessions.Add(item);
        }
        OnPropertyChanged(nameof(SessionCountText));
    }

    /// <summary>第一步：把条目挂到确认条上（不落盘）。</summary>
    [RelayCommand]
    private void RequestDeleteSession(SessionListItem? item)
    {
        PendingDeleteSession = item;
    }

    [RelayCommand]
    private void CancelDeleteSession() => PendingDeleteSession = null;

    /// <summary>R2：置顶 / 取消置顶（持久化后重排列表）。</summary>
    [RelayCommand]
    private void TogglePinSession(SessionListItem? item)
    {
        if (item is null) return;
        if (!_pinnedSessions.Add(item.SessionId)) _pinnedSessions.Remove(item.SessionId);
        item.IsPinned = _pinnedSessions.Contains(item.SessionId);
        SavePins();
        ApplySessionFilter();
        AddAction(item.IsPinned ? $"已置顶《{item.Title}》" : $"已取消置顶《{item.Title}》", "session", "");
    }

    /// <summary>R2：把会话标题的编辑条挂到条目上（保存时才写磁盘）。</summary>
    [RelayCommand]
    private void RequestRenameSession(SessionListItem? item)
    {
        if (item is null) return;
        RenamingSession = item;
        RenameSessionTitle = item.Title;
    }

    [RelayCommand]
    private void CancelRenameSession()
    {
        RenamingSession = null;
        RenameSessionTitle = "";
    }

    [RelayCommand]
    private void ConfirmRenameSession()
    {
        var item = RenamingSession;
        var title = RenameSessionTitle.Trim();
        if (item is null || title.Length == 0) return;
        var ok = GrokSessionDisk.RenameSession(item.SessionId, title, Cwd);
        RenamingSession = null;
        AddLog(ok ? $"已重命名会话 {item.SessionId} → {title}" : $"重命名失败（未找到）: {item.SessionId}", "session");
        if (ok) AddAction($"会话已重命名为《{title}》", "session", "会话标题已更新");
        _ = RefreshSessionsAsync();
    }

    /// <summary>R2 / C16：快捷键一览（Ctrl+/ 打开，Esc 关闭）。</summary>
    [RelayCommand]
    private void ToggleShortcuts() => ShortcutsOpen = !ShortcutsOpen;

    public IReadOnlyList<ShortcutRow> ShortcutList { get; } =
    [
        new("Ctrl+Enter", "发送消息"),
        new("Ctrl+K", "命令面板"),
        new("Ctrl+H", "会话历史"),
        new("Ctrl+N", "新建会话"),
        new("Ctrl+B", "文件侧栏"),
        new("Ctrl+W", "工作台面板"),
        new("Ctrl+I", "Inspector 报文检查器"),
        new("Ctrl+`", "终端面板"),
        new("Ctrl+,", "设置"),
        new("Ctrl+/", "快捷键一览"),
        new("Ctrl+F", "文件内查找（文件查看器）"),
        new("Ctrl+Shift+F", "文件树搜索"),
        new("Esc", "关闭浮层 / 侧栏 / 终端"),
    ];

    /// <summary>第二步：真正删除磁盘会话目录，并刷新列表。</summary>
    [RelayCommand]
    private void ConfirmDeleteSession()
    {
        var item = PendingDeleteSession;
        if (item is null) return;
        var ok = GrokSessionDisk.DeleteSession(item.SessionId, Cwd);
        PendingDeleteSession = null;
        AddLog(ok ? $"已删除会话 {item.SessionId}" : $"删除会话失败（未找到）: {item.SessionId}", "session");
        if (ok) AddAction($"已删除会话 {item.Title}", "session", "会话已从磁盘移除");
        _ = RefreshSessionsAsync();
    }

    private static string Short(string? iso)
    {
        if (iso is null || !DateTimeOffset.TryParse(iso, out var when)) return iso ?? "-";
        return when.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    [RelayCommand]
    private async Task LoadSessionAsync(SessionListItem? item)
    {
        if (item is null) return;

        // C4：worker 作用域下把磁盘会话挂回该 worker 的进程（session/load → 新标签页）。
        if (HistoryWorkerId is { } workerId)
        {
            HistoryOpen = false;
            try
            {
                var info = await _workers.LoadSessionAsync(workerId, item.SessionId).ConfigureAwait(false);
                Post(() =>
                {
                    RefreshWorkerSessionTabs();
                    AddAction($"worker {workerId} 已载入会话 {item.Title}", "worker",
                        $"worker 会话已载入：{item.Title}");
                    if (info is not null) SelectedWorker = Workers.FirstOrDefault(w => w.Id == workerId);
                });
            }
            catch (Exception ex)
            {
                Post(() => AddLog($"worker 载入会话失败：{ex.Message}", "worker"));
            }
            return;
        }

        if (_session is null) return;
        HistoryOpen = false;
        try
        {
            await _session.LoadSessionAsync(item.SessionId).ConfigureAwait(false);
            Post(() =>
            {
                Rows.Clear();
                SessionText = item.SessionId;
                AddSystem($"已加载会话 {item.SessionId}（{item.Title}）");
                StatusPill = "就绪";
                StatusText = "已加载历史会话 · " + item.SessionId;
                ShowToast($"已载入会话：{item.Title}");
            });
        }
        catch (Exception ex)
        {
            Post(() => Rows.Add(new ErrorRow("加载会话失败：" + ex.Message)));
        }
    }

    // ───────────────────────────── 导出 ─────────────────────────────

    private async Task ExportAsync()
    {
        var dir = Path.Combine(SharedConfig.Home, "exports");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"coax-{DateTime.Now:yyyyMMdd-HHmmss}.md");

        var sb = new StringBuilder();
        sb.Append("# Coax 会话导出\n\n");
        sb.Append("- 工作目录: `").Append(Cwd).Append("`\n");
        sb.Append("- 会话: `").Append(SessionText).Append("`\n");
        sb.Append("- 模型: ").Append(ModelText).Append("\n");
        sb.Append("- 导出时间: ").Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz")).Append("\n\n---\n\n");

        AppendTranscriptMarkdown(sb, Rows);

        await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
        Post(() => AddAction("已导出 " + path, "export", "已导出 " + Path.GetFileName(path)));
    }

    /// <summary>会话流行 → Markdown（主会话导出与 worker 导出共用一套渲染）。</summary>
    private static void AppendTranscriptMarkdown(StringBuilder sb, IEnumerable<TranscriptRow> rows)
    {
        foreach (var row in rows)
        {
            switch (row)
            {
                case UserRow u:
                    sb.Append("## 你\n\n").Append(u.Text).Append("\n\n");
                    break;
                case AssistantRow a:
                    sb.Append("## Grok\n\n").Append(a.Text).Append("\n\n");
                    break;
                case ThoughtRow t:
                    sb.Append("<details><summary>思考</summary>\n\n").Append(t.Text).Append("\n\n</details>\n\n");
                    break;
                case ToolRow tool:
                    sb.Append("### 工具 · ").Append(tool.KindTag).Append(" · ").Append(tool.Title)
                      .Append(" [").Append(tool.Status).Append("]\n\n");
                    foreach (var section in tool.Sections)
                    {
                        sb.Append("**").Append(section.Label).Append("**\n\n```text\n")
                          .Append(section.Body).Append("\n```\n\n");
                    }
                    break;
                case LogRow l:
                    sb.Append("- `").Append(l.Category).Append("` ").Append(l.Text).Append('\n');
                    break;
                case SystemRow s:
                    sb.Append("> ").Append(s.Text).Append("\n\n");
                    break;
                case ErrorRow e:
                    sb.Append("> 错误：").Append(e.Text).Append("\n\n");
                    break;
            }
        }
    }

    // ───────────────────────────── 主题包 ─────────────────────────────

    private void LoadThemePacks()
    {
        ThemePacks.Clear();
        foreach (var pack in ThemePackService.List()) ThemePacks.Add(pack.Name);
    }

    public void ApplyThemeByName(string? name)
    {
        LoadThemePacks();
        var packs = ThemePackService.List();
        ThemePack? pack = null;
        if (!string.IsNullOrWhiteSpace(name))
        {
            pack = packs.FirstOrDefault(p => string.Equals(p.Id, name, StringComparison.OrdinalIgnoreCase))
                   ?? packs.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        // ChatACP 的 imageWeight 是 0–1 小数（themePrefs.ts 缺省 0.75）：它同时决定
        // 壁纸透明度与「包色 ⇄ 经典色」的插值比例（apply.ts::packClassicMixCss）。
        var weight = Math.Clamp(_agentsConfig.GetDouble("theme", "imageWeight") ?? 0.75, 0, 1);

        // nx `themePrefs.ts` 缺省 chromeOpacity .55 / chromeBlurPx 16（blur 取整、夹到 0–40）。
        var chromeOpacity = Math.Clamp(_agentsConfig.GetDouble("theme", "chromeOpacity") ?? 0.55, 0, 1);
        var chromeBlur = (int)Math.Round(Math.Clamp(_agentsConfig.GetDouble("theme", "chromeBlur") ?? 16, 0, 40));

        // 宿主（VSCode）主题令牌：nx 的 `--nx-*` 全部取自宿主主题，主题包只在其上叠一层 tint。
        // 读不到（没装 VSCode / 主题不可解析）时退回内置经典色板。
        var host = VSCodeThemeService.Detect();
        var classic = host is null ? CoaxPalette.Fallback : CoaxPalette.FromHost(host);

        CoaxPalette palette;
        try { palette = pack is null ? classic : ThemePackService.Load(pack, weight, chromeOpacity, chromeBlur, classic); }
        catch { palette = classic; }

        // nx `theme.workersUiTheme`：Workers webview 用另一个主题包（颜色与背景图都与侧栏独立），
        // 未配置时回退 `theme.uiTheme`（apply.ts 侧同样回退）。
        var workersName = _agentsConfig.GetString("theme", "workersUiTheme");
        if (string.IsNullOrWhiteSpace(workersName)) workersName = pack?.Id;
        ThemePack? workersPack = null;
        if (!string.IsNullOrWhiteSpace(workersName))
        {
            workersPack = packs.FirstOrDefault(p => string.Equals(p.Id, workersName, StringComparison.OrdinalIgnoreCase))
                          ?? packs.FirstOrDefault(p => string.Equals(p.Name, workersName, StringComparison.OrdinalIgnoreCase));
        }

        CoaxPalette workersPalette;
        try { workersPalette = workersPack is null ? palette : ThemePackService.Load(workersPack, weight, chromeOpacity, chromeBlur, classic); }
        catch { workersPalette = palette; }

        Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current is { } app) palette.Apply(app);
            // 工作台子树整体改用工作台主题包：宿主把它挂到工作台面板的 Resources 上。
            var workersRes = new ResourceDictionary();
            workersPalette.Apply(workersRes);
            WorkersResources = workersRes;
            ThemeTitle = palette.Title;
            ThemeSubtitle = palette.SubtitleText;
            WallpaperPath = palette.ImagePath;
            _wallpaperFocusX = palette.WallpaperFocusX;
            _wallpaperFocusY = palette.WallpaperFocusY;
            Wallpaper = LoadBitmap(palette.ImagePath);
            UpdateChatWallpaperGeometry(_wallpaperViewport);
            ImageWeight = weight;
            ChromeBlur = chromeBlur;
            WallpaperOpacity = palette.ImagePath is null ? 0.0 : weight;
            WallpaperWashOpacity = palette.ImagePath is null ? 0.0 : weight * 0.55;
            WorkersWallpaper = LoadBitmap(workersPalette.ImagePath);
            _workersFocusX = workersPalette.WallpaperFocusX;
            _workersFocusY = workersPalette.WallpaperFocusY;
            WorkersWallpaperOpacity = workersPalette.ImagePath is null ? 0.0 : weight;
            WorkersWallpaperWashOpacity = workersPalette.ImagePath is null ? 0.0 : weight * 0.55;
            UpdateMainWallpaperGeometry(_workersViewport);
            WorkersWashBrush = WashGradient(workersPalette.Background);
            WorkersBgBrush = new Avalonia.Media.SolidColorBrush(workersPalette.Background);
            var themeLog = pack is null
                ? "主题包：默认外观（未选包）"
                : $"主题包：{palette.Name}（权重 {weight:0.00}，chrome {chromeOpacity:0.00}/{chromeBlur}px）";
            if (pack is not null)
                themeLog += classic.HostSource is null
                ? "，宿主主题：未检测到（用内置经典色）"
                : $"（宿主 {classic.Name}：{classic.HostSource}）";
            themeLog += palette.ImagePath is null
                    ? "，无背景图"
                    : $"，含背景图，壁纸焦点 {palette.WallpaperFocusX:0.00}/{palette.WallpaperFocusY:0.00}";
            themeLog += workersPack is null
                    ? "，工作台跟随侧栏主题包"
                    : $"，工作台包 {workersPalette.Name}（workersUiTheme）";
            AddAction(themeLog, "theme", "主题包已应用");
        });
    }

    /// <summary>切换主题包并写回 <c>agents.json</c> 的 <c>theme.uiTheme</c>（决策 §11-8）。</summary>
    [RelayCommand]
    private void PickTheme(string? name)
    {
        ThemeMenuOpen = false;
        if (string.IsNullOrWhiteSpace(name)) return;
        var pack = ThemePackService.List()
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(p.Id, name, StringComparison.OrdinalIgnoreCase));
        if (pack is null) return;
        _agentsConfig.Set(JsonValue.Create(pack.Id), "theme", "uiTheme");
        _agentsConfig.Save();
        ApplyThemeByName(pack.Id);
    }

    [RelayCommand]
    private void ToggleThemeMenu() => ThemeMenuOpen = !ThemeMenuOpen;

    // ───────────────────────── agent 配置编辑器（agents.json）─────────────────────────

    public ObservableCollection<AgentConfigRow> AgentConfigs { get; } = [];

    [ObservableProperty]
    private bool _agentConfigOpen;

    partial void OnAgentConfigOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    [ObservableProperty]
    private AgentConfigRow? _selectedAgentConfig;

    partial void OnSelectedAgentConfigChanged(AgentConfigRow? value)
    {
        if (value is null) return;
        AcAgentId = value.Id;
        AcCommand = value.Command;
        AcArgs = value.Args;
        AcEnv = value.Env;
        AcApprovalMode = value.ApprovalMode;
        AcDefaultModel = value.DefaultModel;
        AcSpawnMode = value.SpawnMode;
        AcMcpServers = value.McpServers;
    }

    [ObservableProperty] private string _acAgentId = "";
    [ObservableProperty] private string _acCommand = "";
    [ObservableProperty] private string _acArgs = "";
    [ObservableProperty] private string _acEnv = "";
    [ObservableProperty] private string _acApprovalMode = "";
    [ObservableProperty] private string _acDefaultModel = "";
    [ObservableProperty] private string _acSpawnMode = "";
    [ObservableProperty] private string _acMcpServers = "";
    [ObservableProperty] private string _agentConfigStatus = "";

    /// <summary>批准档位候选（空 = 不写该键，沿用 agent 默认）。</summary>
    public ObservableCollection<string> ApprovalModeOptions { get; } =
        ["", "ask", "auto", "yolo", "dontAsk", "never"];

    public ObservableCollection<string> SpawnModeOptions { get; } = ["", "raw", "bypass"];

    [RelayCommand]
    private void ToggleAgentConfig()
    {
        AgentConfigOpen = !AgentConfigOpen;
        if (AgentConfigOpen) LoadAgentConfigs();
    }

    private void LoadAgentConfigs()
    {
        AgentConfigs.Clear();
        if (_agentsConfig.Root["agents"] is JsonObject agents)
        {
            foreach (var (id, node) in agents)
            {
                if (node is not JsonObject o) continue;
                AgentConfigs.Add(new AgentConfigRow(
                    id,
                    Str(o, "command"),
                    JoinArgs(o["args"] as JsonArray),
                    JoinEnv(o["env"] as JsonObject),
                    Str(o, "approvalMode"),
                    Str(o, "defaultModel"),
                    Str(o, "spawnMode"),
                    JoinArgs(o["mcpServers"] as JsonArray)));
            }
        }
        SelectedAgentConfig = AgentConfigs.FirstOrDefault();
        AgentConfigStatus = AgentConfigs.Count == 0
            ? $"agents.json 里没有预设：{_agentsConfig.FilePath}"
            : $"{AgentConfigs.Count} 条预设 · {_agentsConfig.FilePath}";

        static string Str(JsonObject o, string key) =>
            o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

        static string JoinArgs(JsonArray? arr) => arr is null
            ? ""
            : string.Join("\n", arr.OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0));

        static string JoinEnv(JsonObject? obj) => obj is null
            ? ""
            : string.Join("\n", obj.Select(kv =>
                kv.Value is JsonValue v && v.TryGetValue<string>(out var s) ? $"{kv.Key}={s}" : kv.Key));
    }

    [RelayCommand]
    private void SelectAgentConfig(AgentConfigRow? row) => SelectedAgentConfig = row;

    [RelayCommand]
    private void NewAgentConfig()
    {
        SelectedAgentConfig = null;
        AcAgentId = "";
        AcCommand = "";
        AcArgs = "";
        AcEnv = "";
        AcApprovalMode = "";
        AcDefaultModel = "";
        AcSpawnMode = "";
        AcMcpServers = "";
        AgentConfigStatus = "填写 id 与 command 后点「保存」";
    }

    [RelayCommand]
    private void SaveAgentConfig()
    {
        var id = AcAgentId.Trim();
        if (id.Length == 0) { AgentConfigStatus = "id 不能为空"; return; }
        if (AcCommand.Trim().Length == 0) { AgentConfigStatus = "command 不能为空"; return; }

        if (_agentsConfig.Root["agents"] is not JsonObject agents)
        {
            agents = new JsonObject();
            _agentsConfig.Root["agents"] = agents;
        }
        // 保留该 agent 的未知键（例如插件注入的自定义字段），只覆盖编辑器管理的键。
        var entry = agents[id] as JsonObject ?? new JsonObject();
        entry["command"] = AcCommand.Trim();
        entry["args"] = Lines(AcArgs);
        var env = new JsonObject();
        foreach (var (key, value) in ParseEnv(AcEnv)) env[key] = value;
        entry["env"] = env;
        SetOrRemove(entry, "approvalMode", AcApprovalMode);
        SetOrRemove(entry, "defaultModel", AcDefaultModel);
        SetOrRemove(entry, "spawnMode", AcSpawnMode);
        entry["mcpServers"] = Lines(AcMcpServers);
        agents[id] = entry;

        _agentsConfig.Save();
        AgentConfigStatus = $"已保存 agents.{id}（{_agentsConfig.FilePath}）";
        AddAction($"agent 配置已保存：{id}", "setting", "agents.json 已写回");
        InitAgents();
        LoadAgentConfigs();

        static JsonArray Lines(string text) => new(
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

        static void SetOrRemove(JsonObject entry, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) entry.Remove(key);
            else entry[key] = value.Trim();
        }
    }

    private static IEnumerable<(string Key, string Value)> ParseEnv(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;
            yield return (trimmed[..eq].Trim(), trimmed[(eq + 1)..].Trim());
        }
    }

    /// <summary>重新读取 agents.json：预设列表与默认 agent 立即刷新（设置页 + 取证共用）。</summary>
    [RelayCommand]
    private void ReloadAgents()
    {
        InitAgents();
        LoadAgentConfigs();
        AddLog($"已重新读取 agent 预设（{_agentsConfig.FilePath}）", "agent");
    }

    [RelayCommand]
    private void DeleteAgentConfig()
    {
        var id = AcAgentId.Trim();
        if (id.Length == 0) { AgentConfigStatus = "请先选中要删除的 agent"; return; }
        if (_agentsConfig.Root["agents"] is not JsonObject agents || agents[id] is null)
        {
            AgentConfigStatus = $"agents.json 里没有 {id}";
            return;
        }
        agents.Remove(id);
        _agentsConfig.Save();
        AgentConfigStatus = $"已删除 agents.{id}";
        AddAction($"agent 配置已删除：{id}", "setting", "agents.json 已写回");
        InitAgents();
        LoadAgentConfigs();
    }

    // ───────────────────────────── 设置 ─────────────────────────────

    // ── 字体设置（~/.chatacp/agents.json 的 ui 段）：全局字体 + 各区域字号 ──
    // 资源键由 CoaxControls.axaml 的样式 DynamicResource 引用，ApplyFonts 改键即全局生效。
    public ObservableCollection<string> FontOptions { get; } = new()
    {
        "Inter,Segoe UI,system-ui,sans-serif",
        "Segoe UI",
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "Cascadia Code,Segoe UI,sans-serif",
    };

    [ObservableProperty]
    private string _uiFont = "Inter,Segoe UI,system-ui,sans-serif";

    [ObservableProperty]
    private double _chatFontSize = 13;

    [ObservableProperty]
    private double _inputFontSize = 13;

    [ObservableProperty]
    private double _chromeFontSize = 12;

    [ObservableProperty]
    private double _monoFontSize = 12;

    partial void OnUiFontChanged(string value) => ApplyFonts();
    partial void OnChatFontSizeChanged(double value) => ApplyFonts();
    partial void OnInputFontSizeChanged(double value) => ApplyFonts();
    partial void OnChromeFontSizeChanged(double value) => ApplyFonts();
    partial void OnMonoFontSizeChanged(double value) => ApplyFonts();

    /// <summary>启动时读回字体设置（缺省与 XAML 内的默认值一致）。</summary>
    private void LoadFonts()
    {
        UiFont = _agentsConfig.GetString("ui", "fontFamily") ?? FontOptions[0];
        ChatFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "chatFontSize") ?? 13, 9, 28);
        InputFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "inputFontSize") ?? 13, 9, 28);
        ChromeFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "chromeFontSize") ?? 12, 9, 28);
        MonoFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "monoFontSize") ?? 12, 9, 28);
    }

    /// <summary>把字体设置写进 Application.Resources（DynamicResource 引用即时生效）。</summary>
    public void ApplyFonts()
    {
        if (Application.Current is not { } app) return;
        var res = app.Resources;
        res["CoaxFontUi"] = new Avalonia.Media.FontFamily(UiFont);
        res["CoaxFsChat"] = ChatFontSize;
        res["CoaxFsInput"] = InputFontSize;
        res["CoaxFsChrome"] = ChromeFontSize;
        res["CoaxFsMono"] = MonoFontSize;
    }

    [RelayCommand]
    private void ApplyFontsWithSave()
    {
        ApplyFonts();
        _agentsConfig.Set(JsonValue.Create(UiFont), "ui", "fontFamily");
        _agentsConfig.Set(JsonValue.Create(ChatFontSize), "ui", "chatFontSize");
        _agentsConfig.Set(JsonValue.Create(InputFontSize), "ui", "inputFontSize");
        _agentsConfig.Set(JsonValue.Create(ChromeFontSize), "ui", "chromeFontSize");
        _agentsConfig.Set(JsonValue.Create(MonoFontSize), "ui", "monoFontSize");
        _agentsConfig.Save();
        AddAction("字体已应用并写回 agents.json（ui 段）", "setting", "字体设置已保存");
    }

    private void LoadAutoContinue()
    {
        AutoContinueEnabled = _autoContinueConfig.GetBool("enabled") ?? false;
        SettingsFacts.Clear();
        SettingsFacts.Add(new ToolSection("批准档位", "setting",
            ApprovalAskMode ? "每次询问" : "自动批准（--always-approve）"));
        SettingsFacts.Add(new ToolSection("写守卫", "setting", WriteGuardEnabled ? "开启（stale-write 拒绝）" : "关闭"));
        SettingsFacts.Add(new ToolSection("EOL/BOM", "setting", "保真（复用 Core WritePipeline）"));
        SettingsFacts.Add(new ToolSection("配置共用", "setting", _agentsConfig.FilePath));
        SettingsFacts.Add(new ToolSection("auto-continue", "setting",
            $"{(_autoContinueConfig.GetBool("enabled") ?? false ? "开" : "关")} · maxConsecutive=" +
            $"{_autoContinueConfig.GetInt("maxConsecutive")?.ToString() ?? "-"} · prompt=" +
            $"{_autoContinueConfig.GetString("prompt") ?? "-"}"));
        var vpnEnabled = _agentsConfig.GetBool("vpn", "enabled");
        SettingsFacts.Add(new ToolSection("VPN（vpn.enabled）", "setting", vpnEnabled is null ? "未配置" : vpnEnabled.Value ? "开" : "关"));
        var maxWorkers = _agentsConfig.GetInt("workers", "maxWorkers");
        SettingsFacts.Add(new ToolSection("workers.maxWorkers", "setting", maxWorkers?.ToString() ?? "未配置"));
        var inject = _agentsConfig.GetBool("workers", "injectMcpToPrimary");
        SettingsFacts.Add(new ToolSection("workers.injectMcpToPrimary", "setting", inject?.ToString() ?? "未配置"));
        SettingsFacts.Add(new ToolSection("wci.llm", "setting",
            _agentsConfig.GetString("wci", "llm", "modelId") is { } model
                ? $"modelId={model}（apiKey 不外显）"
                : "未配置"));
        SettingsFacts.Add(new ToolSection("主题包目录", "setting", ThemePackService.PacksRoot));
        SettingsFacts.Add(new ToolSection("主题包数量", "setting", ThemePackService.List().Count.ToString()));
        SettingsFacts.Add(new ToolSection("宿主工具桥", "setting",
            _bridge.Running ? $"{_bridge.Url}（{HostToolBridge.ToolNames.Count} 个工具）" : "未启动"));
        SettingsFacts.Add(new ToolSection("桥契约清单", "setting", _bridge.ConfigPath));
        SettingsFacts.Add(new ToolSection("桥工具白名单", "setting", string.Join(" / ", HostToolBridge.ToolNames)));
    }

    [RelayCommand]
    private void ToggleApprovalMode()
    {
        ApprovalAskMode = !ApprovalAskMode;
        LoadAutoContinue();
        _ = RestartAsync(null);
    }

    [RelayCommand]
    private void ToggleWriteGuard()
    {
        WriteGuardEnabled = !WriteGuardEnabled;
        LoadAutoContinue();
        _ = RestartAsync(null);
    }

    [RelayCommand]
    private void ToggleAutoContinue() => SetAutoContinueEnabled(!AutoContinueEnabled);

    /// <summary>auto-continue 开关的唯一写入口（设置面板与自动化面板共用，写回共用配置）。</summary>
    private void SetAutoContinueEnabled(bool enabled)
    {
        AutoContinueEnabled = enabled;
        _autoContinueConfig.Set(JsonValue.Create(enabled), "enabled");
        _autoContinueConfig.Save();
        LoadAutoContinue();
        AutomationPanel.RefreshAutoContinue();
        AddAction($"auto-continue {(enabled ? "开" : "关")}（已写回 {_autoContinueConfig.FilePath}）", "setting",
            $"auto-continue 已{(enabled ? "开" : "关")}");
    }

    [RelayCommand]
    private void ApplyWallpaper()
    {
        _agentsConfig.Set(JsonValue.Create(Math.Clamp(ImageWeight, 0, 1)), "theme", "imageWeight");
        _agentsConfig.Save();
        AddAction($"背景图权重 {ImageWeight:0.00}（已写回 agents.json）", "setting", $"背景图权重 {ImageWeight:0.00}");
        // 权重同时决定配色插值，因此写回后重新应用一次主题。
        ApplyThemeByName(_agentsConfig.GetString("theme", "uiTheme"));
    }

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

    [RelayCommand]
    private void ToggleHistory()
    {
        HistoryOpen = !HistoryOpen;
        if (HistoryOpen)
        {
            HistoryWorkerId = null;
            _ = RefreshSessionsAsync();
        }
    }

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
        var open = !InspectorOpen;
        if (open) CloseMainPanels();
        InspectorOpen = open;
    }

    [RelayCommand]
    private void ToggleSettings()
    {
        SettingsOpen = !SettingsOpen;
        if (SettingsOpen) LoadAutoContinue();
    }

    [RelayCommand]
    private void CloseOverlays()
    {
        PaletteOpen = false;
        HistoryOpen = false;
        HistoryWorkerId = null;
        ShortcutsOpen = false;
        InspectorOpen = false;
        SettingsOpen = false;
        DiffOpen = false;
        AgentConfigOpen = false;
        ThemeMenuOpen = false;
        IsWorkerMenuOpen = false;
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (_session is null) return;
        await _session.CancelAsync().ConfigureAwait(false);
        Post(() =>
        {
            StatusPill = "就绪";
            StatusText = "已取消当前回合";
            StatusState = "ready";
        });
    }

    private void RefreshPaletteHits()
    {
        var query = (PaletteQuery ?? "").Trim().TrimStart('/');
        PaletteHits.Clear();
        foreach (var item in AllCommands())
        {
            if (query.Length == 0
                || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                PaletteHits.Add(item);
            }
        }
    }

    private IEnumerable<CommandItem> AllCommands()
    {
        yield return new CommandItem("新会话", "清空会话流并重开会话", "app");
        yield return new CommandItem("重启 agent", "杀掉当前 agent 进程并重新握手", "app");
        yield return new CommandItem("会话历史", "读取 ~/.grok/sessions 的历史会话", "app");
        yield return new CommandItem("导出 Markdown", "把当前会话流导出为 Markdown", "app");
        yield return new CommandItem("报文检查器", "查看上下行 JSON-RPC 报文", "app");
        yield return new CommandItem("设置", "批准档位 / 主题包 / 写守卫 / auto-continue", "app");
        yield return new CommandItem("取消回合", "发送 session/cancel", "app");
        foreach (var c in Commands) yield return c;
    }

    private void RunAppCommand(string name)
    {
        switch (name)
        {
            case "新会话": _ = RestartAsync(null); break;
            case "重启 agent": _ = RestartAsync(null); break;
            case "会话历史": ToggleHistory(); break;
            case "导出 Markdown": _ = ExportAsync(); break;
            case "报文检查器": ToggleInspector(); break;
            case "设置": ToggleSettings(); break;
            case "取消回合": _ = CancelAsync(); break;
        }
    }

    // ═══════════ 工作台：Workers / Workflow / WCI / Spectator（plan §4.6–§4.8、§4.15）═══════════

    public ObservableCollection<WorkerRow> Workers { get; } = [];

    public ObservableCollection<WorkflowRow> Workflows { get; } = [];

    public ObservableCollection<SpectatorRow> Spectators { get; } = [];

    public ObservableCollection<WciHitRow> WciHits { get; } = [];

    /// <summary>duty 药丸（Core 的四固定职责；文案取 nx `nk` 短表、提示取 `WorkerDutyInfo.Summary`）。</summary>
    public ObservableCollection<DutyPillRow> DutyOptions { get; } =
        [.. ChatACP.WorkerServer.Core.Workers.WorkerDuty.ListDutyPresets().Select(d => new DutyPillRow(d))];

    // 过滤前的总数：`.nav-empty` 要区分「本来就没有」与「搜索没命中」（nx：无活动工作流 / 无匹配）。
    private int _workerTotal;

    private int _workflowTotal;

    [ObservableProperty]
    private bool _workbenchOpen;

    [ObservableProperty]
    private int _workbenchTab;

    partial void OnWorkbenchTabChanged(int value) => OnPropertyChanged(nameof(ShowAutomationTab));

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

    public string PrimaryCreateLockText => PrimaryCreateLock ? "primary 创建已锁定" : "primary 可创建 worker";

    partial void OnPrimaryCreateLockChanged(bool value)
    {
        if (_workers is not null) _workers.PrimaryCreateLock = value;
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
        try { _agentsConfig.Save(); } catch (Exception) { /* 只读配置目录时保持内存态 */ }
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
    private string _workflowStatusText = "未运行";

    [ObservableProperty]
    private string _wciQuery = "";

    [ObservableProperty]
    private string _wciStatusText = "输入关键词后搜索（discover）";

    [ObservableProperty]
    private string _wciExtractText = "";

    [ObservableProperty]
    private string _automationText = "未启动";

    public string McpEndpointText => _mcp.Running
        ? string.Join("  ", _mcp.Endpoints.Select(e => _mcp.Url + e))
        : "未启动";

    /// <summary>页头那颗 MCP 状态丸的文案；完整端点清单留在 <see cref="McpEndpointText"/> 里作 ToolTip。</summary>
    public string McpSummaryText => _mcp.Running ? $"MCP {_mcp.Endpoints.Count} 路已就绪" : "MCP 未启动";

    /// <summary>工作台 VPN 页签的面板（plan §4.10）。</summary>
    public VpnPanelViewModel VpnPanel { get; }

    /// <summary>工作台自动化页签的面板（plan §4.9）。</summary>
    public AutomationPanelViewModel AutomationPanel { get; }

    public string BridgeEndpointText => _bridge.Running ? _bridge.Url : "未启动";

    /// <summary>左导航品牌行的状态珠（nx `.brand-dot`）：MCP 桥在跑才亮。</summary>
    public bool McpRunning => _mcp.Running;

    /// <summary>nx `.status-dot-btn` 的 title：状态 + 忙碌数 + 刷新提示，端点清单续行。</summary>
    public string McpRefreshTip
    {
        get
        {
            var busy = _workers.List().Count(w => w.Busy);
            return (McpRunning ? "已启用" : "未启动")
                + (busy > 0 ? $" · {busy} 忙碌" : "")
                + " · 点击刷新" + Environment.NewLine + McpEndpointText;
        }
    }

    public string WorkerSummaryText => $"{Workers.Count} 个 worker · 旁观 {Spectators.Count}";

    /// <summary>左导航的节头计数（nx `.section-count`：仅在有内容时显示）。</summary>
    public string WorkerSectionCount => Workers.Count > 0 ? Workers.Count.ToString() : "";

    public string WorkflowSectionCount => Workflows.Count > 0 ? Workflows.Count.ToString() : "";

    /// <summary>`.nav-empty`：worker 列表为空时的提示行（nx 原文）。</summary>
    public bool HasWorkers => Workers.Count > 0;

    /// <summary>`.nav-empty` 的正文：列表本来就空，与「搜索没命中」是两种处境，分开写
    /// （nx：搜索没命中且库里有东西才写「无匹配」）。</summary>
    public string WorkerEmptyText => WorkerFilter.Trim().Length > 0 && _workerTotal > 0
        ? "无匹配"
        : "暂无 Worker（Primary create/send 会自动创建或复用）";

    public bool HasWorkflows => Workflows.Count > 0;

    public string WorkflowEmptyText => WorkerFilter.Trim().Length > 0 && _workflowTotal > 0
        ? "无匹配"
        : "无活动工作流";

    /// <summary>worker 空态的正文：没选 worker 时是 `.empty-state--workers > .empty-hint` 原文，
    /// 选中但没消息时是 `.worker-empty > .empty-body`（nx 原文）。</summary>
    public string WorkerEmptyBody => SelectedWorker is null
        ? "左侧列表 · 新建 worker / 打开 workflow 脚本"
        : $"与「{SelectedWorker.Label}」直接对话，由它执行并汇报";

    /// <summary>worker 空态的建议 chip（nx `sk`：填进输入框，由用户决定是否发送）。</summary>
    public IReadOnlyList<string> WorkerEmptySuggestions { get; } =
    [
        "总结当前会话的进度",
        "继续完成上次的任务",
        "列出你遇到的问题与需要的输入",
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
        AddAction($"worker {SelectedWorker.Id} 模型切到 {target.ModelId}", "bridge", $"worker 模型已切到 {target.ModelId}");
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

    /// <summary>`rw-badge` 的文案（nx `.rw-badge.can-write|.read-only`：可写 / 只读）。</summary>
    public string WorkerWriteBadgeText => SelectedWorker?.WriteText ?? "只读";

    public bool WorkerCanWrite => SelectedWorker?.CanWrite ?? false;

    /// <summary>该 worker 的焦点会话是否在跑回合（决定这排是「停止」还是「发送」）。</summary>
    public bool SelectedWorkerBusy => SelectedWorker?.Busy ?? false;

    /// <summary>发送键可用性（nx `send-btn` 的 disabled 判定：草稿非空）。</summary>
    public bool CanSendWorker => SelectedWorker is not null && !string.IsNullOrWhiteSpace(WorkerPrompt);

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
        AddAction($"worker {SelectedWorker.Id} 模式切到 {target.ModeId}", "bridge", $"worker 模式已切到 {value}");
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
        AddAction($"worker {SelectedWorker.Id} 推理强度切到 {value}", "bridge", $"worker 推理强度已切到 {value}");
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
            Post(() => AddAction($"worker {workerId} 已切到 agent {agent.DisplayName}", "bridge",
                $"worker {workerId} agent 已切到 {agent.DisplayName}"));
        }
        catch (Exception ex)
        {
            Post(() => AddAction($"worker {workerId} 换 agent 失败：{ex.Message}", "bridge", "换 agent 失败"));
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
            AddAction($"worker {workerId} 不支持 Next 链式通知（designer+reviewer 固定 Primary）",
                "bridge", "该职责固定 Primary 通知");
            RefreshWorkerHeadMeta();
            return;
        }
        AddAction($"worker {workerId} 通知模式 = {value.Label}", "bridge", $"通知模式已设为 {value.Label}");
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
            AddAction("这个 worker 还没有可复制的会话内容", "bridge", "没有可复制的内容");
            return;
        }
        CopyRequested?.Invoke(text);
        AddAction($"worker {worker.Id} 会话已复制到剪贴板", "bridge", "会话已复制到剪贴板");
    }

    /// <summary>nx ⋮ 菜单末项（danger）：停止并删除这个 worker。</summary>
    [RelayCommand]
    private async Task WorkerDeleteAsync()
    {
        IsWorkerMenuOpen = false;
        var worker = SelectedWorker;
        if (worker is null) return;
        await Task.Run(() => _workers.Remove(worker.Id)).ConfigureAwait(false);
        Post(() =>
        {
            AddAction($"worker {worker.Id} 已停止并删除", "bridge", $"worker {worker.Id} 已删除");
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
        yield return new WorkerNotifyOption(WorkerNotifyMode.Primary, "Primary", true);
        yield return new WorkerNotifyOption(WorkerNotifyMode.Next, "Next", !mergedDuty);
        yield return new WorkerNotifyOption(WorkerNotifyMode.None, "关闭", true);
    }

    /// <summary>导出选中 worker 的焦点会话（nx ⋮ 菜单的「导出 Markdown」）。</summary>
    private async Task ExportWorkerSessionAsync()
    {
        IsWorkerMenuOpen = false;
        var worker = SelectedWorker;
        if (worker is null) return;

        var dir = Path.Combine(SharedConfig.Home, "exports");
        Directory.CreateDirectory(dir);
        var slug = new string(worker.Label
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray()).Trim('_');
        if (slug.Length == 0) slug = worker.Id;
        var path = Path.Combine(dir, $"{slug}-export-session_-{DateTime.Now:yyyyMMdd-HHmmss}.md");

        var sb = new StringBuilder();
        sb.Append("# Coax worker 会话导出\n\n");
        sb.Append("- worker: `").Append(worker.Id).Append("`（").Append(worker.Label).Append("）\n");
        sb.Append("- 职责: ").Append(worker.Duty).Append('\n');
        sb.Append("- agent: ").Append(worker.AgentName).Append('\n');
        sb.Append("- 工作目录: `").Append(worker.Cwd).Append("`\n");
        sb.Append("- 导出时间: ").Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz")).Append("\n\n---\n\n");
        AppendTranscriptMarkdown(sb, WorkerTranscript);

        await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
        Post(() => AddAction("已导出 " + path, "export", "已导出 " + Path.GetFileName(path)));
    }

    partial void OnWorkbenchOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(AnyOverlayOpen));
        NotifyMainPanels();
    }

    /// <summary>
    /// 右栏 worker 视图的会话流（nx `.worker-view > .transcript-wrap > .transcript`）。
    /// 数据来自 <see cref="Services.WorkerPool.Messages"/>，只呈现焦点会话的记录。
    /// </summary>
    public ObservableCollection<TranscriptRow> WorkerTranscript { get; } = [];

    public bool HasWorkerTranscript => WorkerTranscript.Count > 0;

    /// <summary>空态文案（nx `.empty-state` 的 worker 变体）。</summary>
    public string WorkerTranscriptEmptyText => SelectedWorker is null
        ? "选择或创建一个 Worker"
        : "开始对话";

    /// <summary>当前 transcript 属于哪个 worker 的哪个会话，用于判断要不要整体重建。</summary>
    private string _workerTranscriptOwner = "";

    private string _workerTranscriptLocalId = "";

    private readonly Dictionary<string, TranscriptRow> _workerTranscriptRows = new(StringComparer.Ordinal);

    /// <summary>
    /// 同步右栏 worker 会话流：换 worker / 换焦点会话时整体重建，否则按记录 id 增量更新
    /// （保住工具行的展开态与滚动位置，对齐 nx 的流式追加）。
    /// </summary>
    private void RefreshWorkerTranscript()
    {
        var selected = SelectedWorker;
        if (selected is null)
        {
            ResetWorkerTranscript();
            return;
        }

        var localId = _workers.ActiveSessionLocalId(selected.Id) ?? "";
        var messages = _workers.Messages(selected.Id, localId);
        if (_workerTranscriptOwner != selected.Id || _workerTranscriptLocalId != localId)
        {
            _workerTranscriptOwner = selected.Id;
            _workerTranscriptLocalId = localId;
            _workerTranscriptRows.Clear();
            WorkerTranscript.Clear();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            seen.Add(message.Id);
            if (_workerTranscriptRows.TryGetValue(message.Id, out var existing))
            {
                UpdateWorkerRow(existing, message);
                continue;
            }
            var row = ToTranscriptRow(message, selected.Cwd ?? Cwd);
            _workerTranscriptRows[message.Id] = row;
            WorkerTranscript.Add(row);
        }

        // 记录被清掉（通道清空 / 回合回滚）时同步删行。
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
        WorkerTranscript.Clear();
        NotifyWorkerTranscript();
    }

    private void NotifyWorkerTranscript()
    {
        OnPropertyChanged(nameof(HasWorkerTranscript));
        OnPropertyChanged(nameof(WorkerTranscriptEmptyText));
    }

    /// <summary>把 worker 的 transcript 记录映射成会话流行（与主会话共用行模板）。</summary>
    private TranscriptRow ToTranscriptRow(ChatACP.WorkerServer.Core.WorkerMessageRecord m, string cwd) => m.Kind switch
    {
        "message" => m.Role == "user" ? new UserRow(m.Text) : new AssistantRow(m.Text),
        "thought" => new ThoughtRow(m.Text) { IsRunning = IsOpenStatus(m.Status) },
        "tool" => ToToolRow(m, cwd),
        "plan" => new PlanRow(WorkerPlanEntries(m)),
        "error" => new ErrorRow(m.Text),
        _ => new SystemRow(m.Text),
    };

    /// <summary>
    /// worker 工具行。ACP 的 tool_call 首帧不带 status（那时工具还在跑），兜底用 `in_progress`
    /// （nx 的 loader 分支），不预设成已完成；标题按记录原文，tool_call_update 到达后原地换成
    /// 人类可读标题。
    /// </summary>
    private ToolRow ToToolRow(ChatACP.WorkerServer.Core.WorkerMessageRecord m, string cwd)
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
    /// <see cref="ToolSection"/> 的字段是只读的，正文变化时整条替换。
    /// </summary>
    private static void SyncToolSections(ToolRow row, ChatACP.WorkerServer.Core.WorkerMessageRecord m)
    {
        var wanted = new List<ToolSection>();
        if (m.DetailSections is { Count: > 0 } sections)
        {
            foreach (var section in sections)
            {
                if (section.Body is { Length: > 0 } body)
                {
                    wanted.Add(new ToolSection(section.Label ?? "详情", section.Kind ?? "detail", body));
                }
            }
        }
        else if (m.Detail is { Length: > 0 } detail)
        {
            wanted.Add(new ToolSection("输入", "input", detail));
        }

        foreach (var section in wanted)
        {
            var index = row.Sections.ToList().FindIndex(s => s.Kind == section.Kind);
            if (index < 0) row.Sections.Add(section);
            else if (row.Sections[index].Body != section.Body) row.Sections[index] = section;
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
    private static void UpdateWorkerRow(TranscriptRow row, ChatACP.WorkerServer.Core.WorkerMessageRecord m)
    {
        switch (row)
        {
            case AssistantRow assistant:
                assistant.Text = m.Text;
                break;
            case ThoughtRow thought:
                thought.Text = m.Text;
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
        ? SelectedWorker.Label[..1].ToUpperInvariant()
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
                : $"{sessions} 个会话 · 焦点 {(active is null ? "无" : active.Label)}";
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
        OnPropertyChanged(nameof(WorkerWriteBadgeText));
        OnPropertyChanged(nameof(WorkerCanWrite));
        OnPropertyChanged(nameof(SelectedWorkerBusy));
        OnPropertyChanged(nameof(CanSendWorker));
        SetWorkerTurnTokens(selected is null ? 0 : _workers.ActiveSessionUsage(selected.Id)?.TotalTokens ?? 0);
    }

    /// <summary>切换 worker 焦点会话（nx 的 focusSession）。</summary>
    [RelayCommand]
    private void FocusWorkerSession(WorkerSessionTabRow? tab)
    {
        if (tab is null || SelectedWorker is null) return;
        if (!_workers.FocusSession(SelectedWorker.Id, tab.LocalId)) return;
        AddLog($"worker {SelectedWorker.Id} 焦点会话切到 {tab.LocalId}", "bridge");
        RefreshWorkerSessionTabs();
        RefreshWorkerTranscript();
    }

    /// <summary>在同一个 worker 进程上再开一个 ACP 会话（nx ⋮ 菜单的「新进程 Tab」/ addSession）。</summary>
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
                    ? "新进程 Tab 创建失败"
                    : $"worker {SelectedWorker?.Id} 新进程标签 {created.LocalId} session={created.SessionId}", "bridge");
                RefreshWorkerSessionTabs();
                RefreshWorkerTranscript();
            });
        }
        catch (Exception ex)
        {
            Post(() => AddLog("新进程 Tab 失败：" + ex.Message, "vendor"));
        }
    }

    /// <summary>nx ⋮ 菜单的「新建对话」：清空焦点会话的消息列表，进程与标签都保留。</summary>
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
                AddLog(info is null ? "新建对话失败" : $"worker {id} 新对话 session={info.SessionId}", "bridge");
                RefreshWorkerSessionTabs();
                RefreshWorkerTranscript();
            });
        }
        catch (Exception ex)
        {
            Post(() => AddLog("新建对话失败：" + ex.Message, "vendor"));
        }
    }

    partial void OnSelectedWorkerChanged(WorkerRow? value)
    {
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
                Post(() => AddLog($"workflow {stem} 脚本读取失败：{ex.Message}", "workflow"));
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
        // 工作台是主区的 home：点它等于「收起其余三个面板，回到 home」。
        // 再点一次时 `WorkbenchOpen` 归 false，主区仍然显示工作台（ShowWorkbenchPanel 成立），
        // 所以这里不把它当成可关闭的面板。
        var wasOpen = WorkbenchOpen;
        CloseMainPanels();
        WorkbenchOpen = !wasOpen;
        if (WorkbenchOpen)
        {
            RefreshWorkers();
            RefreshWorkflows();
        }
    }

    /// <summary>
    /// 页头的 Automation 键：nx 侧它打开会话级 `.validation-panel`（Automation · 验证）；
    /// Coax 的同一块功能面是工作台里的「自动化」页签，所以这里把主区切过去（已经停在那一页就保持）。
    /// </summary>
    [RelayCommand]
    private void OpenAutomation()
    {
        CloseMainPanels();
        WorkbenchOpen = true;
        WorkbenchTab = AutomationTabIndex;
    }

    [RelayCommand]
    private async Task CreateWorkerAsync()
    {
        if (PrimaryCreateLock)
        {
            AddLog("创建 worker 被拒绝：primary 创建已锁定（setPrimaryCreateLock）", "worker");
            AddAction("primary 创建已锁定，先解锁再新建 worker", "worker", "primary 创建已锁定");
            return;
        }
        try
        {
            var item = await _workers.CreateAsync(WorkerDuty, string.IsNullOrWhiteSpace(WorkerLabel) ? null : WorkerLabel,
                null, CreateForceNew);
            // nx 的弹层在创建后清掉标签与「强制新建」，职责与 Agent 留着。
            WorkerLabel = "";
            CreateForceNew = false;
            AddAction($"worker {item.WorkerId}（{item.Duty}）已创建", "bridge", $"worker {item.WorkerId} 已创建");
            RefreshWorkers();
            SelectedWorker = Workers.FirstOrDefault(w => w.Id == item.WorkerId);
        }
        catch (Exception ex)
        {
            AddLog("创建 worker 失败：" + ex.Message, "bridge");
        }
    }

    [RelayCommand]
    private async Task SendWorkerAsync()
    {
        if (SelectedWorker is null || string.IsNullOrWhiteSpace(WorkerPrompt)) return;
        var id = SelectedWorker.Id;
        var prompt = WorkerPrompt;
        WorkerPrompt = "";
        try
        {
            _ = Task.Run(async () =>
            {
                var result = await _workers.SendAsync(id, prompt).ConfigureAwait(false);
                var ok = result["ok"] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
                Post(() => AddLog(ok
                    ? $"worker {id} 回合完成"
                    : $"worker {id} 回合失败：" + (Json.StrOf(result, "message") ?? "未知"), "bridge"));
            });
            AddAction($"已投递到 worker {id}（完成走通知，面板/日志可见）", "bridge", $"已投递到 worker {id}");
        }
        catch (Exception ex)
        {
            AddAction("发送失败：" + ex.Message, "bridge", "发送失败：" + Truncate(ex.Message, 40));
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorker))]
    private void StopWorker()
    {
        if (SelectedWorker is null) return;
        _workers.Stop(SelectedWorker.Id, true);
        AddAction($"worker {SelectedWorker.Id} 已停止", "bridge", $"worker {SelectedWorker.Id} 已停止");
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
    private bool _workbenchNavCollapsed;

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
    public string RunButtonText => IsRunPaused ? "恢复" : "运行";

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
            "running" => "运行中",
            "paused" => "已暂停",
            "done" => "已完成",
            "error" => "失败",
            "stopped" => "已停止",
            "" => "未知",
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

        Spectators.Clear();
        foreach (var spectator in _workers.Spectators())
        {
            Spectators.Add(new SpectatorRow(spectator.Id, spectator.Label, spectator.Status, spectator.ToolLineId,
                [.. spectator.Messages.TakeLast(12).Select(m => $"[{m.Kind}] {Truncate(m.Text, 160)}")]));
        }
        OnPropertyChanged(nameof(WorkerSummaryText));
        OnPropertyChanged(nameof(WorkerSectionCount));
        OnPropertyChanged(nameof(HasWorkers));
        OnPropertyChanged(nameof(WorkerEmptyText));
        OnPropertyChanged(nameof(McpRunning));
        OnPropertyChanged(nameof(McpRefreshTip));
        RefreshWorkerSessionTabs();
        RefreshWorkerTranscript();
        RebuildSnapshot();
    }

    // ───────────────────── Inspector（nx `#ins-root` / `.ins-*`） ────────────────────

    /// <summary>重建 Inspector 左导航的通道列表（打开面板 / 手动刷新时调用）。</summary>
    private void RefreshInsChannels()
    {
        var selectedId = SelectedInsChannel?.Id;
        InsChannels.Clear();
        InsChannels.Add(MakeInsChannel(InsPrimaryChannelId, "主会话", "session", PrimaryInsSub(),
            IsBusy ? "running" : "done", false));
        foreach (var worker in _workers.List())
        {
            InsChannels.Add(MakeInsChannel(InsWorkerPrefix + worker.WorkerId, worker.Label, "worker",
                WorkerInsSub(worker), WorkerInsDotKey(worker), worker.PendingPermission));
        }
        InsChannels.Add(MakeInsChannel(InsAppChannelId, "运行日志", "app",
            "进程 / 主题 / 厂商通知", "done", false));

        // 不自动选中（nx 侧没点条目时 `.ins-main` 显示 `.ins-empty`）。
        SelectedInsChannel = InsChannels.FirstOrDefault(c => c.Id == selectedId);
        foreach (var channel in InsChannels) channel.IsSelected = channel.Id == SelectedInsChannel?.Id;
        RefreshInsHeader();
    }

    /// <summary>
    /// 轻量刷新：只改副标题 / 状态点，并补上新出现的 worker。
    /// `WorkerPool.Changed` 每次流式分片都会触发（Apply 末尾），所以这里不重建通道列表与时间线。
    /// </summary>
    private void RefreshInsChannelsLight()
    {
        if (!InspectorOpen) return;
        var workers = _workers.List();
        foreach (var worker in workers)
        {
            var id = InsWorkerPrefix + worker.WorkerId;
            var row = InsChannels.FirstOrDefault(c => c.Id == id);
            if (row is null)
            {
                row = MakeInsChannel(id, worker.Label, "worker", WorkerInsSub(worker), WorkerInsDotKey(worker),
                    worker.PendingPermission);
                // 固定顺序：主会话 → worker… → 运行日志。
                InsChannels.Insert(Math.Max(1, InsChannels.Count - 1), row);
            }
            row.Sub = WorkerInsSub(worker);
            row.DotKey = WorkerInsDotKey(worker);
            row.PendingPermission = worker.PendingPermission;
        }
        var alive = workers.Select(w => InsWorkerPrefix + w.WorkerId).ToHashSet(StringComparer.Ordinal);
        for (var i = InsChannels.Count - 1; i >= 0; i--)
        {
            if (!InsChannels[i].Id.StartsWith(InsWorkerPrefix, StringComparison.Ordinal)) continue;
            if (alive.Contains(InsChannels[i].Id)) continue;
            if (SelectedInsChannel == InsChannels[i])
            {
                SelectedInsChannel = InsChannels.FirstOrDefault(c => c.Id == InsPrimaryChannelId);
            }
            InsChannels.RemoveAt(i);
        }
        RefreshInsHeader();
    }

    private InsChannelRow MakeInsChannel(string id, string title, string kind, string sub, string dotKey, bool perm)
        => new(id, title, kind)
        {
            Sub = sub,
            DotKey = dotKey,
            PendingPermission = perm,
            Count = _insByChannel.TryGetValue(id, out var list) ? list.Count : 0,
            IsSelected = id == SelectedInsChannel?.Id,
        };

    private string PrimaryInsSub() => _session is null
        ? "agent 未启动"
        : (IsBusy ? "回合进行中 · " : "就绪 · ") + SessionInsText();

    private string SessionInsText() => _session?.SessionId is { Length: > 0 } id ? Truncate(id, 26) : "无会话";

    private static string WorkerInsSub(ChatACP.WorkerServer.Core.WorkerListItem worker)
    {
        var text = worker.Duty + " · " + worker.Status;
        if (worker.Busy) text += " · 忙";
        if (!worker.CanWrite) text += " · 只读";
        return text;
    }

    private static string WorkerInsDotKey(ChatACP.WorkerServer.Core.WorkerListItem worker) =>
        worker.PendingPermission ? "perm"
        : worker.Status == "error" ? "err"
        : worker.Busy || worker.Status == "running" ? "running"
        : worker.Status == "starting" ? "starting"
        : "done";

    /// <summary>头部状态胶囊与计数（nx `.ins-pill` / `.ins-counts`）。</summary>
    private void RefreshInsHeader()
    {
        var total = _insByChannel.Values.Sum(v => v.Count);
        if (InsChannels.FirstOrDefault(c => c.Id == InsPrimaryChannelId) is { } primary)
        {
            primary.Sub = PrimaryInsSub();
            primary.DotKey = IsBusy ? "running" : "done";
        }
        var hasError = InsChannels.Any(c => c.DotKey == "err");
        var busy = InsChannels.Any(c => c.DotKey is "running" or "starting");
        InsStateKey = hasError ? "error" : busy ? "running" : "ok";
        InsStateText = hasError ? "有错误" : busy ? "运行中" : "就绪";
        InsCountsText = $"{InsChannels.Count} 通道 · {total} 条报文";
        OnPropertyChanged(nameof(InsArchiveText));
    }

    /// <summary>选中通道后的详情（nx `.ins-runview`：run-header / card / usage / steps / timeline）。</summary>
    private void RebuildInsDetail()
    {
        var channel = SelectedInsChannel;
        WireLines.Clear();
        InsKv.Clear();
        InsSteps.Clear();
        InsFooterNote = "";
        HasInsTimelineMore = false;
        OnPropertyChanged(nameof(HasInsSelection));
        OnPropertyChanged(nameof(NoInsSelection));
        if (channel is null)
        {
            InsRunName = "";
            InsRunMeta = "";
            NotifyInsTimeline();
            return;
        }

        var list = _insByChannel.TryGetValue(channel.Id, out var cached) ? cached : [];
        foreach (var line in list.Take(WireLineLimit)) WireLines.Add(line);
        HasInsTimelineMore = list.Count >= WireLineLimit;

        var up = list.Count(l => l.IsOut);
        var err = list.Count(l => l.IsError);
        InsRunName = channel.Title;
        InsRunMeta = channel.Kind switch
        {
            "session" => "ACP 主会话 · " + PrimaryInsSub(),
            "worker" => "worker · " + channel.Sub,
            _ => "应用诊断 · " + channel.Sub,
        };
        InsKv.Add(new InsKvRow("通道", channel.Kind));
        InsKv.Add(new InsKvRow("报文", $"{list.Count} 条（上行 {up} · 下行 {list.Count - up}）"));
        InsKv.Add(new InsKvRow("错误", err.ToString()));
        if (channel.Kind != "app") InsKv.Add(new InsKvRow("会话", SessionInsText()));
        InsKv.Add(new InsKvRow("归档", InsArchiveText));
        RefreshInsSteps();
        RefreshInsHeader();
        NotifyInsTimeline();
    }

    private void NotifyInsTimeline()
    {
        OnPropertyChanged(nameof(InsTimelineEmpty));
        OnPropertyChanged(nameof(HasInsEvents));
    }

    /// <summary>步骤胶囊：按 ACP 方法族分组计数，含错误的组按 err 着色。</summary>
    private void RefreshInsSteps()
    {
        InsSteps.Clear();
        if (SelectedInsChannel is not { } channel) return;
        if (!_insByChannel.TryGetValue(channel.Id, out var list) || list.Count == 0) return;
        foreach (var group in list.GroupBy(l => l.IsError ? "错误" : MethodFamily(l.Method))
                                  .OrderByDescending(g => g.Count())
                                  .Take(8))
        {
            var dot = group.Any(l => l.IsError) ? "err" : group.Any(l => l.IsPhase) ? "running" : "done";
            InsSteps.Add(new InsStepRow(group.Key, dot, group.Count()));
        }
    }

    private static string MethodFamily(string method) => method switch
    {
        "" => "诊断",
        "result/error" => "应答",
        "notification" => "通知",
        _ => method,
    };

    [RelayCommand]
    private void SelectInsChannel(InsChannelRow? row)
    {
        if (row is null) return;
        foreach (var channel in InsChannels) channel.IsSelected = ReferenceEquals(channel, row);
        SelectedInsChannel = row;
    }

    [RelayCommand]
    private void RefreshInspector()
    {
        RefreshInsChannels();
        InsFooterNote = $"已刷新：{InsChannels.Count} 个通道 · {_insByChannel.Values.Sum(v => v.Count)} 条报文";
    }

    [RelayCommand]
    private void ClearInsChannel()
    {
        if (SelectedInsChannel is not { } channel) return;
        if (_insByChannel.TryGetValue(channel.Id, out var list)) list.Clear();
        channel.Count = 0;
        RebuildInsDetail();
        InsFooterNote = "已清空该通道的报文";
    }

    [RelayCommand]
    private void CopyInsTimeline()
    {
        if (SelectedInsChannel is not { } channel) return;
        var list = _insByChannel.TryGetValue(channel.Id, out var cached) ? cached : [];
        if (list.Count == 0)
        {
            InsFooterNote = "该通道还没有报文";
            return;
        }
        CopyRequested?.Invoke(string.Join(Environment.NewLine,
            list.Select(l => $"{l.Time}\t{l.Badge}\t{l.Method}\t{l.Msg}")));
        ShowToast("报文已复制到剪贴板");
        InsFooterNote = $"已复制 {list.Count} 条报文";
    }

    [RelayCommand]
    private void OpenInsArchive()
    {
        if (_wireLog?.Path is not { Length: > 0 } path)
        {
            InsFooterNote = "未启用归档（启动时未设 --wire-log 目录）";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            InsFooterNote = "已交给系统默认程序打开归档";
        }
        catch (Exception ex)
        {
            InsFooterNote = "打开归档失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void RefreshWorkflows()
    {
        var selectedId = SelectedWorkflow?.Id;
        // 引擎的 List() 是「单活动项 0～1 条」语义（WorkflowEngine.List 注释：当前编辑器 active），
        // 拿它当列表源头永远是空。库内全部脚本走 Catalog()（扫描 global / workspace 两个根目录）。
        var engines = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var known in Workflows) engines[known.Id] = known.EngineId;
        var catalog = _workflows.Catalog().ToList();
        _workflowTotal = catalog.Count;
        var filter = WorkerFilter.Trim();
        Workflows.Clear();
        foreach (var entry in catalog)
        {
            if (filter.Length > 0 && !FilterHit(filter, entry.Stem, entry.ScriptFile, entry.Storage)) continue;
            engines.TryGetValue(entry.ScriptFile, out var engineId);
            var run = engineId is null ? null : _workflows.Run(engineId);
            Workflows.Add(new WorkflowRow(entry.ScriptFile, entry.Stem, entry.Storage ?? "global",
                run?.Status ?? "idle", run?.LastError ?? "",
                run?.ReportPath ?? "") { EngineId = engineId });
        }
        if (selectedId is not null) SelectedWorkflow = Workflows.FirstOrDefault(w => w.Id == selectedId);
        // 左导航已经列出全部脚本，右栏默认停在 worker 会话（与参考一致）：不再自动选中第一条，
        // 点某条 workflow 才切到脚本编辑器（`SelectWorkflow` 会置 WorkflowMainMode）。
        if (SelectedWorkflow is not null) RefreshWorkflowRun();
        AutomationText = DescribeAutomation();
        OnPropertyChanged(nameof(WorkflowSectionCount));
        OnPropertyChanged(nameof(HasWorkflows));
        OnPropertyChanged(nameof(WorkflowEmptyText));
        RebuildSnapshot();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorkflow))]
    private async Task RunWorkflowAsync()
    {
        if (SelectedWorkflow is null) return;
        WorkflowStatusText = "运行中…";
        // 还没建过活动槽（用户没点过脚本）时先 Select：run_workflow 按 workflowId 命中库内脚本，
        // 脚本文件引用（`storage:stem`）会落到 preset 分支而找不到。
        var engineId = SelectedWorkflow.EngineId;
        if (string.IsNullOrEmpty(engineId))
        {
            try
            {
                engineId = _workflows.Select(SelectedWorkflow.Name).WorkflowId;
            }
            catch (Exception ex)
            {
                WorkflowStatusText = "选中失败：" + ex.Message;
                AddLog($"workflow {SelectedWorkflow.Id} 选中失败：{ex.Message}", "workflow");
                return;
            }
            foreach (var row in Workflows)
            {
                if (row.Id == SelectedWorkflow.Id) row.EngineId = engineId;
            }
        }
        var id = string.IsNullOrEmpty(engineId) ? SelectedWorkflow.Id : engineId!;
        WorkflowStatusText = "运行中…";
        var result = await _workflows.RunAsync(id, string.IsNullOrWhiteSpace(WorkflowInput) ? null : WorkflowInput, false);
        WorkflowStatusText = result["error"] is not null
            ? "失败：" + (Json.StrOf(result, "message") ?? "未知")
            : $"状态={Json.StrOf(result, "status")} · 报告={Json.StrOf(result, "reportPath") ?? "-"}";
        AddAction($"workflow {id} {WorkflowStatusText}", "workflow", $"workflow {id} 已运行");
        RefreshWorkflows();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorkflow))]
    private async Task WaitWorkflowAsync()
    {
        if (SelectedWorkflow is null) return;
        var result = await _workflows.WaitAsync(SelectedWorkflow.Id, 30_000);
        WorkflowStatusText = $"状态={Json.StrOf(result, "status")}";
        RefreshWorkflows();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorkflow))]
    private void StopWorkflow()
    {
        if (SelectedWorkflow is null) return;
        _workflows.Stop(SelectedWorkflow.Id);
        WorkflowStatusText = "已请求停止";
        AddAction($"workflow {SelectedWorkflow.Id} 已停止", "workflow", "workflow 已请求停止");
        RefreshWorkflows();
    }

    private bool HasSelectedWorkflow() => SelectedWorkflow is not null;

    [RelayCommand]
    private void SaveWorkflowScript()
    {
        if (SelectedWorkflow is null) return;
        var result = _workflows.UpdateScript(SelectedWorkflow.Id, WorkflowScriptText);
        var diag = result.Diagnostics;
        var saveText = diag is null
            ? $"workflow {SelectedWorkflow.Id} 脚本已保存"
            : $"workflow {SelectedWorkflow.Id} 脚本已保存 · 校验={(diag.Ok ? "通过" : "失败：" + diag.Error)}";
        AddAction(saveText, "workflow",
            diag is null ? "脚本已保存" : diag.Ok ? "脚本已保存 · 校验通过" : "脚本已保存 · 校验失败");
        RefreshWorkflows();
    }

    /// <summary>取（必要时建立）选中脚本的引擎槽 id：库动词都以引擎 workflowId 为入参。</summary>
    private string? EnsureWorkflowEngineId()
    {
        var row = SelectedWorkflow;
        if (row is null) return null;
        if (!string.IsNullOrEmpty(row.EngineId)) return row.EngineId;
        try
        {
            var selected = _workflows.Select(row.Name);
            row.EngineId = selected.WorkflowId;
            return selected.WorkflowId;
        }
        catch (Exception ex)
        {
            WorkflowStatusText = "选中失败：" + ex.Message;
            return null;
        }
    }

    private string WorkflowNameOrSelection() =>
        WorkflowNameInput.Trim().Length > 0 ? WorkflowNameInput.Trim() : SelectedWorkflow?.Name ?? "";

    [RelayCommand]
    private void CreateWorkflow()
    {
        var name = WorkflowNameOrSelection();
        if (name.Length == 0) { WorkflowStatusText = "请先填脚本名"; return; }
        try
        {
            var result = _workflows.CreateIn(name, WorkflowStorageInput);
            WorkflowStatusText = $"已新建 {name}（{result.Storage ?? WorkflowStorageInput}）";
            AddAction($"workflow 新建 {name}", "workflow", "脚本已创建");
            RefreshWorkflows();
            SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == name) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "新建失败：" + ex.Message; }
    }

    [RelayCommand]
    private async Task ImportWorkflowAsync()
    {
        var path = WorkflowPathInput.Trim();
        if (path.Length == 0 && FilePicker is not null) path = await FilePicker() ?? "";
        if (path.Length == 0) { WorkflowStatusText = "请先选择 .rhai 文件"; return; }
        try
        {
            var result = _workflows.Import(path);
            WorkflowStatusText = $"已导入 {path}";
            AddAction($"workflow 导入 {path}", "workflow", "脚本已导入库");
            RefreshWorkflows();
            if (result.MetaName is { Length: > 0 } stem)
                SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == stem) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "导入失败：" + ex.Message; }
    }

    [RelayCommand]
    private void ExportWorkflow()
    {
        var id = EnsureWorkflowEngineId();
        if (id is null) return;
        try
        {
            var path = _workflows.Export(id);
            WorkflowStatusText = "已导出：" + path;
            AddLog($"workflow {SelectedWorkflow?.Name} 导出：{path}", "workflow");
        }
        catch (Exception ex) { WorkflowStatusText = "导出失败：" + ex.Message; }
    }

    [RelayCommand]
    private void SaveAsWorkflow()
    {
        var id = EnsureWorkflowEngineId();
        if (id is null) return;
        var name = WorkflowNameOrSelection();
        if (name.Length == 0) { WorkflowStatusText = "请先填新脚本名"; return; }
        try
        {
            var result = _workflows.SaveAs(id, name);
            WorkflowStatusText = $"已另存为 {name}";
            AddAction($"workflow 另存为 {name}", "workflow", "脚本副本已建立");
            RefreshWorkflows();
            if (result.MetaName is { Length: > 0 } stem)
                SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == stem) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "另存为失败：" + ex.Message; }
    }

    [RelayCommand]
    private void RenameWorkflow()
    {
        var row = SelectedWorkflow;
        var id = EnsureWorkflowEngineId();
        if (row is null || id is null) return;
        var newName = WorkflowNameInput.Trim();
        if (newName.Length == 0) { WorkflowStatusText = "请先填新脚本名"; return; }
        try
        {
            _workflows.Rename(id, row.Name, newName);
            WorkflowStatusText = $"已重命名 {row.Name} → {newName}";
            AddAction($"workflow 重命名 {row.Name} → {newName}", "workflow", "脚本已重命名");
            RefreshWorkflows();
            SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == newName) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "重命名失败：" + ex.Message; }
    }

    /// <summary>在 workspace 与 global 两库之间移动（storage 值直接来自下拉）。</summary>
    [RelayCommand]
    private void MoveWorkflow()
    {
        var row = SelectedWorkflow;
        var id = EnsureWorkflowEngineId();
        if (row is null || id is null) return;
        var target = WorkflowStorageInput;
        if (string.Equals(row.Storage, target, StringComparison.OrdinalIgnoreCase))
        {
            WorkflowStatusText = $"脚本已在 {target}";
            return;
        }
        try
        {
            _workflows.MoveTo(id, target);
            WorkflowStatusText = $"已移动到 {target}";
            AddAction($"workflow {row.Name} 移动到 {target}", "workflow", "脚本已移动");
            RefreshWorkflows();
            SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == row.Name) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "移动失败：" + ex.Message; }
    }

    [RelayCommand]
    private void RevealWorkflow()
    {
        var id = EnsureWorkflowEngineId();
        if (id is null) return;
        try
        {
            var (path, shown) = _workflows.Reveal(id);
            WorkflowStatusText = shown ? "已在资源管理器中定位：" + path : "脚本路径：" + path;
        }
        catch (Exception ex) { WorkflowStatusText = "定位失败：" + ex.Message; }
    }

    [RelayCommand]
    private void DeleteWorkflow()
    {
        var row = SelectedWorkflow;
        var id = EnsureWorkflowEngineId();
        if (row is null || id is null) return;
        try
        {
            _workflows.Delete(id);
            WorkflowStatusText = $"已删除 {row.Name}";
            AddAction($"workflow 删除 {row.Name}", "workflow", "脚本已从库移除");
            SelectedWorkflow = null;
            RefreshWorkflows();
        }
        catch (Exception ex) { WorkflowStatusText = "删除失败：" + ex.Message; }
    }

    [RelayCommand]
    private void ValidateWorkflow()
    {
        if (SelectedWorkflow is null) return;
        var diag = _workflows.Validate(SelectedWorkflow.Id);
        AddLog($"workflow {SelectedWorkflow.Id} 校验={(diag.Ok ? "通过" : "失败：" + diag.Error)}", "workflow");
    }

    [RelayCommand]
    private void WciSearch()
    {
        if (string.IsNullOrWhiteSpace(WciQuery)) return;
        var result = _wci.Discover(WciQuery, 10);
        WciHits.Clear();
        if (Json.Arr(result["items"]) is { } items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                var symbols = Json.Arr(item["symbols"]) is { } arr
                    ? string.Join(", ", arr.Take(5).Select(s => Json.Str(s) ?? "").Where(s => s.Length > 0))
                    : "";
                WciHits.Add(new WciHitRow(Json.StrOf(item, "path") ?? "", Json.IntOf(item, "score") ?? 0, symbols));
            }
        }
        WciStatusText = $"{WciHits.Count} 个命中 · 索引 {_wci.FileCount} 文件 / {_wci.SegmentCount} 作用域";
    }

    [RelayCommand]
    private void WciOutline()
    {
        var paths = WciHits.Count > 0
            ? WciHits.Take(6).Select(h => h.Path).ToArray()
            : (string.IsNullOrWhiteSpace(WciQuery) ? [] : [WciQuery]);
        if (paths.Length == 0) return;
        var result = _wci.Outline(paths, 20);
        WciExtractText = result.ToJsonString();
        WciStatusText = "outline → 右侧 JSON（segmentId 可直接用于 wci_extract）";
    }

    /// <summary>WCI symbols 视图：按符号名命中索引里的作用域。</summary>
    [RelayCommand]
    private void WciSymbols()
    {
        if (string.IsNullOrWhiteSpace(WciQuery)) return;
        var result = _wci.Symbols(WciQuery, 30);
        WciExtractText = result.ToJsonString();
        WciStatusText = $"symbols({WciQuery}) → {Json.Arr(result["items"])?.Count ?? 0} 个作用域";
    }

    /// <summary>WCI keywords 视图：对首个命中文件做标识符词频。</summary>
    [RelayCommand]
    private void WciKeywords()
    {
        var path = WciHits.FirstOrDefault()?.Path ?? WciQuery;
        if (string.IsNullOrWhiteSpace(path)) return;
        var result = _wci.Keywords(path, 30);
        WciExtractText = result.ToJsonString();
        WciStatusText = $"keywords({path}) → {Json.Arr(result["items"])?.Count ?? 0} 个关键词";
    }

    /// <summary>WCI stats：索引规模、落盘路径、共读图规模、摘要 LLM 配置。</summary>
    [RelayCommand]
    private void WciStats()
    {
        var result = _wci.Stats();
        WciExtractText = result.ToJsonString();
        WciStatusText = $"stats：{Json.IntOf(result, "files") ?? 0} 文件 / {Json.IntOf(result, "segments") ?? 0} 作用域 · " +
                        $"缓存={(Json.BoolOf(result, "loadedFromCache") == true ? "是" : "否")}";
    }

    /// <summary>WCI flush：只重扫 size/mtime 变化的文件并原子落盘。</summary>
    [RelayCommand]
    private void WciFlush()
    {
        var result = _wci.Flush();
        WciExtractText = result.ToJsonString();
        WciStatusText = $"flush：扫描 {Json.IntOf(result, "scanned") ?? 0} · 刷新 {Json.IntOf(result, "refreshed") ?? 0} · " +
                        $"移除 {Json.IntOf(result, "removed") ?? 0} · 落盘={(Json.BoolOf(result, "storeWritten") == true ? "成功" : "失败")}";
    }

    /// <summary>WCI related：静态邻居 + 历史共读图。</summary>
    [RelayCommand]
    private void WciRelated()
    {
        var paths = WciHits.Count > 0
            ? WciHits.Take(3).Select(h => h.Path).ToArray()
            : (string.IsNullOrWhiteSpace(WciQuery) ? [] : [WciQuery]);
        if (paths.Length == 0) return;
        var result = _wci.Related(paths, 1, 20);
        WciExtractText = result.ToJsonString();
        WciStatusText = $"related({paths[0]}) → {Json.Arr(result["items"])?.Count ?? 0} 条邻居";
    }

    private string DescribeAutomation()
    {
        var jobs = _automation.Jobs;
        var git = _agentsConfig.GetBool("workers", "enabled");
        return $"cron 作业 {jobs.Count} 个（{jobs.Count(j => j.Enabled)} 启用） · " +
               $"auto-continue={(AutoContinueEnabled ? "开" : "关")} · workers={(git == false ? "关" : "开")}";
    }

    private void OnCronFired(CronJob job)
    {
        AddAction($"cron 到点：{job.Id} → {Truncate(job.Prompt, 80)}", "automation", $"cron {job.Id} 到点");
        // 到点提示词走正常发送路径（回合结束由既有流程收尾）。
        if (string.IsNullOrWhiteSpace(InputText)) InputText = job.Prompt;
    }

    /// <summary>worker 回合完成：通知注入回 primary（对齐 ChatACP 的 notify 注入语义）。</summary>
    private void OnWorkerCompleted(ChatACP.WorkerServer.Core.Workers.WorkerCompletionNotice notice)
    {
        var summary = notice.Ok ? "完成" : "失败";
        AddAction($"worker {notice.WorkerId}（{notice.Duty}）{summary}" +
                  (notice.WrittenFiles.Count > 0 ? $" · 写入 {notice.WrittenFiles.Count} 文件" : "") +
                  (string.IsNullOrWhiteSpace(notice.AssistantText) ? "" : "\n" + Truncate(notice.AssistantText, 1200)),
            "worker", $"worker {notice.WorkerId}（{notice.Duty}）{summary}");
        RefreshWorkers();

        // 注入回 primary：仅在配置显式开启且主会话空闲时发一轮（默认关，避免意外消耗额度）。
        if ((_agentsConfig.GetBool("workers", "notifyInjectPrimary") ?? false) && !IsBusy && _session is not null)
        {
            _ = Task.Run(() => SendTextAsync(notice.Text));
        }
    }

    // ─────────────── MCP 侧的三个回调（host_context 快照 / ask_user / Keep-Undo）───────────────

    private readonly object _snapGate = new();
    private JsonObject? _snapCache;

    /// <summary>host_context 的应用内快照：只在 UI 线程构建缓存，MCP 线程只读克隆（避免跨线程访问集合）。</summary>
    private void RebuildSnapshot()
    {
        var snap = new JsonObject
        {
            ["app"] = "Coax.Desktop",
            ["pid"] = Environment.ProcessId,
            ["cwd"] = Cwd,
            ["agent"] = AgentText,
            ["sessionId"] = _session?.SessionId,
            ["busy"] = IsBusy,
            ["status"] = StatusText,
            ["models"] = new JsonArray([.. Models.Select(m => (JsonNode?)m)]),
            ["quota"] = QuotaPercent,
            ["changes"] = new JsonObject
            {
                ["pending"] = _changes.PendingCount,
                ["entries"] = new JsonArray([.. Changes.Select(c => (JsonNode?)new JsonObject
                {
                    ["path"] = c.Path,
                    ["delta"] = c.DeltaText,
                    ["status"] = c.Status.ToString(),
                })]),
            },
            ["workers"] = new JsonObject
            {
                ["count"] = Workers.Count,
                ["busy"] = Workers.Count(w => w.Busy),
                ["spectators"] = Spectators.Count,
                ["items"] = new JsonArray([.. Workers.Select(w => (JsonNode?)new JsonObject
                {
                    ["workerId"] = w.Id,
                    ["duty"] = w.Duty,
                    ["status"] = w.Status,
                    ["busy"] = w.Busy,
                })]),
            },
            ["workflows"] = new JsonArray([.. Workflows.Select(w => (JsonNode?)new JsonObject
            {
                ["workflowId"] = w.Id,
                ["name"] = w.Name,
                ["runStatus"] = w.RunStatus,
            })]),
            ["overlays"] = new JsonObject
            {
                ["palette"] = PaletteOpen,
                ["history"] = HistoryOpen,
                ["inspector"] = InspectorOpen,
                ["settings"] = SettingsOpen,
                ["workbench"] = WorkbenchOpen,
            },
            ["mcp"] = new JsonObject
            {
                ["running"] = _mcp.Running,
                ["endpoints"] = new JsonArray([.. _mcp.Endpoints.Select(e => (JsonNode?)(_mcp.Url + e))]),
            },
            ["bridge"] = new JsonObject
            {
                ["running"] = _bridge.Running,
                ["url"] = _bridge.Url,
                ["tools"] = HostToolBridge.ToolNames.Count,
            },
            ["automation"] = new JsonObject
            {
                ["cron"] = _automation.Jobs.Count,
                ["enabled"] = _automation.Jobs.Count(j => j.Enabled),
                ["autoContinue"] = AutoContinueEnabled,
                ["tasks"] = _automation.Tasks.List().Count,
                ["cronPath"] = AutomationPanel.CronPath,
                ["tasksPath"] = AutomationPanel.TasksPath,
            },
            ["vpn"] = new JsonObject
            {
                ["enabled"] = _vpn.Enabled,
                ["running"] = _vpn.Running,
                ["pid"] = _vpn.Status.Pid,
                ["mixedPort"] = _vpn.MixedPort,
                ["externalController"] = _vpn.ExternalController,
                ["statusText"] = _vpn.StatusText,
            },
        };
        lock (_snapGate) _snapCache = snap;
    }

    private JsonObject BuildAppSnapshot()
    {
        lock (_snapGate) return (JsonObject)(_snapCache ?? new JsonObject()).DeepClone();
    }

    /// <summary>ask_user：把 MCP 的 questions 转成 elicitation 形态，复用界面上的提问卡片。</summary>
    private async Task<JsonObject> AskUserFromMcpAsync(JsonObject args, CancellationToken ct)
    {
        var questions = Json.Arr(args["questions"]) ?? [];
        var props = new JsonObject();
        var required = new JsonArray();
        var lines = new List<string>();
        foreach (var item in questions.OfType<JsonObject>())
        {
            var key = Json.StrOf(item, "key") ?? ("q" + (props.Count + 1));
            var type = Json.StrOf(item, "type") ?? "text";
            var prop = new JsonObject
            {
                ["title"] = Json.StrOf(item, "question") ?? key,
                ["description"] = Json.StrOf(item, "description"),
                ["type"] = type switch
                {
                    "select" or "multiselect" => "string",
                    "number" => "number",
                    "boolean" => "boolean",
                    _ => "string",
                },
            };
            if (Json.Arr(item["options"]) is { } options)
            {
                var oneOf = new JsonArray();
                foreach (var option in options.OfType<JsonObject>())
                {
                    oneOf.Add(new JsonObject
                    {
                        ["const"] = Json.StrOf(option, "value") ?? Json.StrOf(option, "label") ?? "",
                        ["title"] = Json.StrOf(option, "label") ?? Json.StrOf(option, "value") ?? "",
                        ["description"] = Json.StrOf(option, "description") ?? "",
                    });
                }
                prop["oneOf"] = oneOf;
            }
            if (item["default"] is { } def) prop["default"] = def.DeepClone();
            props[key] = prop;
            if (Json.BoolOf(item, "required") == true) required.Add(key);
            lines.Add($"{Json.StrOf(item, "question")}{(Json.BoolOf(item, "required") == true ? "（必填）" : "")}");
        }

        var parameters = new JsonObject
        {
            ["mode"] = "form",
            ["message"] = lines.Count > 0 ? string.Join("；", lines) : "agent 需要你的输入",
            ["requestedSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
                ["required"] = required,
            },
        };

        var response = await RequestElicitationAsync(parameters).ConfigureAwait(false);
        var action = Json.StrOf(response, "action") ?? "decline";
        var result = new JsonObject { ["ok"] = true, ["action"] = action };
        if (action == "accept" && response["content"] is { } content) result["answers"] = content.DeepClone();
        return result;
    }

    /// <summary>Keep/Undo 快照的 MCP 侧联动：agent 可查待审改动并显式保留/撤销。</summary>
    private async Task<JsonObject> ChangeSnapshotFromMcpAsync(JsonObject args)
    {
        var action = Json.StrOf(args, "action") ?? "list";
        var all = Json.BoolOf(args, "all") ?? false;
        var path = Json.StrOf(args, "path");
        var pending = Changes.Where(c => c.IsPending).ToList();

        switch (action)
        {
            case "list":
                return new JsonObject
                {
                    ["ok"] = true,
                    ["pending"] = pending.Count,
                    ["entries"] = new JsonArray([.. pending.Select(c => (JsonNode?)new JsonObject
                    {
                        ["path"] = c.Path,
                        ["badge"] = c.Badge,
                        ["delta"] = c.DeltaText,
                        ["isNew"] = c.IsNew,
                    })]),
                };
            case "keep":
            case "undo":
            {
                var targets = all
                    ? pending
                    : (path is null
                        ? []
                        : Changes.Where(c => c.IsPending &&
                              string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)).ToList());
                if (targets.Count == 0)
                    return new JsonObject { ["ok"] = false, ["error"] = "NO_PENDING_CHANGE", ["message"] = "没有匹配的待审改动" };

                foreach (var entry in targets)
                {
                    if (action == "keep") await _changes.KeepAsync(entry).ConfigureAwait(false);
                    else await _changes.UndoAsync(entry).ConfigureAwait(false);
                }
                Post(() =>
                {
                    OnPropertyChanged(nameof(HasChanges));
                    OnPropertyChanged(nameof(ChangeTitle));
                    RebuildSnapshot();
                });
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = action,
                    ["count"] = targets.Count,
                    ["remaining"] = _changes.PendingCount,
                };
            }
            default:
                return new JsonObject { ["ok"] = false, ["error"] = "BAD_ACTION", ["message"] = "action 只支持 list / keep / undo" };
        }
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    /// <summary>退出收尾：停 MCP 宿主（并清掉端点清单）/ worker 池 / workflow 引擎 / 浏览器 / 自动化 / VPN / 桥。</summary>
    public async Task ShutdownAsync()
    {
        try
        {
            Terminal.Shutdown();
        }
        catch (Exception) { /* 退出期竞态 */ }
        try { await _mcp.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 退出期竞态 */ }
        try { await _workers.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { await _workflows.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { await _browser.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { await _automation.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { await _vpn.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { await _bridge.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
    }

    private static string NewMcpToken() =>
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    // ───────────────────────────── 内部工具 ─────────────────────────────

    private void AddSystem(string text) => Rows.Add(new SystemRow(text));

    private void AddLog(string text, string category)
    {
        if (text.Length == 0) return;
        // 会话流只放 ACP 内容（nx transcript 只渲染消息 / 思考 / 工具 / 计划 / 卡片）；
        // 进程、桥、VPN、主题、工人工会话这类宿主日志统一进 Inspector「运行日志」通道。
        Diagnostics.Insert(0, new LogRow(text, category));
        while (Diagnostics.Count > WireLineLimit) Diagnostics.RemoveAt(Diagnostics.Count - 1);
        // 诊断日志是 Inspector 的另一路事件源（nx 侧只有一条 `.ins-timeline` 时间线）。
        AppendInsEvent(new WireLine(InsAppChannelId, NowClock(), category, "", text)
        {
            IsError = category is "vendor" or "permission",
        });
    }

    /// <summary>用户动作的可见反馈：Inspector 留痕 + 短 toast（nx `.toast-item` 槽位）。</summary>
    private void AddAction(string text, string category, string toast)
    {
        AddLog(text, category);
        if (toast.Length > 0) ShowToast(toast);
    }

    /// <summary>外观/取证类日志（视图层调用），写进会话流的 "ui" 分类。</summary>
    public void NoteUi(string message) => AddLog(message, "ui");

    private static string TextOf(JsonNode? node)
    {
        if (node is not JsonArray arr) return "";
        var parts = new List<string>();
        foreach (var item in arr.OfType<JsonObject>())
        {
            if (Json.StrOf(item, "text") is { Length: > 0 } text) parts.Add(text);
        }
        return string.Join("\n", parts);
    }

    private static string Summarize(JsonObject payload)
    {
        var json = payload.ToJsonString();
        return json.Length > 160 ? json[..160] + "…" : json;
    }

    /// <summary>
    /// 读背景图。nx 的 `backdrop-filter` 只模糊页头/输入壳**自己的背板**，页面壁纸本身是清晰的；
    /// 早前版本把整张图预缩到 160px 宽当「全局柔化」，等于把页面壁纸也糊掉了
    /// （参考侧栏透出的壁纸有明确纹理，1/9 宽放大后只剩色块）。这里按窗口量级解码，
    /// 摆位交给 <see cref="UpdateWallpaperGeometry"/>。
    /// </summary>
    private static Bitmap? LoadBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, 1440);
        }
        catch
        {
            try { return new Bitmap(path); }
            catch { return null; }
        }
    }

    private static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private static string DefaultCwd()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, "TestSpace");
            if (Directory.Exists(candidate) && Directory.Exists(Path.Combine(dir, "server")))
                return candidate;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }
        return Directory.GetCurrentDirectory();
    }
}


/// <summary>排队中的一条消息：busy 时提交，回合结束自动发送；可编辑文本、可撤销（对标 dsh queue Edit/Remove）。</summary>
public sealed partial class QueuedMessage : ObservableObject
{
    public QueuedMessage(string text)
    {
        _text = text;
        CreatedAt = DateTime.Now.ToString("HH:mm:ss");
    }

    [ObservableProperty]
    private string _text;

    /// <summary>排队时一并保留的图片附件（空输入 + 图片也可入队）。</summary>
    public IReadOnlyList<ImageAttachment> Images { get; init; } = [];

    [ObservableProperty]
    private bool _editing;

    partial void OnEditingChanged(bool value) => OnPropertyChanged(nameof(ToggleText));

    public string CreatedAt { get; }

    public string ToggleText => Editing ? "完成" : "编辑";

    public string Preview
    {
        get
        {
            var t = (Text ?? "").Replace("\r", " ").Replace("\n", " ");
            var tight = System.Text.RegularExpressions.Regex.Replace(t, "\\s+", " ").Trim();
            return tight.Length > 60 ? tight[..57] + "..." : tight;
        }
    }

    public MainWindowViewModel? Owner { get; init; }

    [RelayCommand]
    private void ToggleEdit() => Editing = !Editing;

    [RelayCommand]
    private void Remove() => Owner?.RemoveQueued(this);
}
