using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ChatACP.WorkerServer.Core.Acp;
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

    public string MetaText => $"{UpdatedAt} · {Messages?.ToString() ?? "?"} 条消息" +
                              (string.IsNullOrWhiteSpace(ModelId) ? "" : " · " + ModelId);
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

    public MainWindowViewModel(string? cwd = null, string? autoRunPrompt = null)
    {
        Cwd = string.IsNullOrWhiteSpace(cwd) ? DefaultCwd() : cwd!;
        _changes = new ChangeTracker(Cwd, new ChatACP.WorkerServer.Core.Workers.FsSnapshotStore());
        _changes.Resolved += (_, note) => Post(() => AddLog(note, "churn"));

        // 宿主工具桥：agent 侧工具（文件 7 + 终端 6）经 loopback HTTP + token 回到本进程，
        // 与 ACP 反向桥共用同一 FsBridge/TerminalBridge，写路径因此共用同一套守卫与快照。
        _bridge = new HostToolBridge(() => _session, Cwd, message => Post(() => AddLog(message, "bridge")));
        _bridge.Start();

        // MCP 宿主（plan §4.6）：四个端点 /mcp/tools|context|wci|workers，
        // 与宿主工具桥并列，作为 agent 侧（含 worker）的工具面。
        _memory = new MemoryStore(Cwd);
        _wci = new WciIndex(Cwd, message => Post(() => AddLog(message, "wci")));
        _workers = new WorkerPool(new WorkerPoolOptions
        {
            Cwd = Cwd,
            ExecutablePath = Program.AgentPath ?? (Program.UseMockAgent ? Program.ResolveMockAgent() : null),
            MaxWorkers = _agentsConfig.GetInt("workers", "maxWorkers") ?? 0,
            Enabled = _agentsConfig.GetBool("workers", "enabled") ?? true,
            AllowWorkerSpawn = _agentsConfig.GetBool("workers", "allowWorkerSpawn") ?? false,
            InjectMcpToWorkers = _agentsConfig.GetString("workers", "injectMcpToWorkers") ?? "readonly",
            McpServers = role => _surface.FilterServers(_mcp.BuildMcpServers(), role),
        }, message => Post(() => AddLog(message, "worker")));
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
        LoadAutoContinue();
        AutomationPanel.RefreshAutoContinue();

        NewSessionCommand = new AsyncRelayCommand(() => RestartAsync(null));
        RestartCommand = new AsyncRelayCommand(() => RestartAsync(null));
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        RefreshHistoryCommand = new AsyncRelayCommand(() => RefreshSessionsAsync());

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

    public ObservableCollection<DiffLine> DiffLines { get; } = [];

    public ObservableCollection<ToolSection> SettingsFacts { get; } = [];

    public AsyncRelayCommand NewSessionCommand { get; }

    public AsyncRelayCommand RestartCommand { get; }

    public AsyncRelayCommand ExportCommand { get; }

    public AsyncRelayCommand RefreshHistoryCommand { get; }

    [ObservableProperty]
    private string _inputText = "";

    [ObservableProperty]
    private string _statusText = "启动中";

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

    public bool CanSend => !IsBusy;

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

    // ───────────────────────── 模型（composer 工具条的下拉） ─────────────────────────

    [ObservableProperty]
    private string? _selectedModel;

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
                ShowToast($"模型已切换为 {model.Name}");
            });
        }
        catch (Exception ex)
        {
            Post(() => ShowToast("模型切换失败：" + ex.Message));
        }
    }

    public string ChangeTitle => Changes.Count == 0
        ? "无待审改动"
        : $"{Changes.Count(e => e.IsPending)} 个文件待审（共 {Changes.Count}）";

    public bool HasChanges => Changes.Count > 0;

    public bool HasPlan => PlanEntries.Count > 0;

    /// <summary>是否任一覆盖层打开（遮罩可见性）。</summary>
    public bool AnyOverlayOpen => PaletteOpen || HistoryOpen || InspectorOpen || SettingsOpen || DiffOpen;

    public double QuotaBarWidth => Math.Clamp(QuotaPercent / 100.0 * 140.0, 0, 140);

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
    private double _imageWeight = 0.35;

    [ObservableProperty]
    private string _reverseRequestText = "";

    /// <summary>视图订阅：请求滚动到底部。</summary>
    public event Action? ScrollRequested;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
    }

    partial void OnPaletteQueryChanged(string value) => RefreshPaletteHits();

    partial void OnPaletteOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnHistoryOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnInspectorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(AnyOverlayOpen));
        if (value) RefreshInsChannels();
    }

    partial void OnSettingsOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnDiffOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    partial void OnQuotaPercentChanged(double value)
    {
        OnPropertyChanged(nameof(QuotaBarWidth));
        OnPropertyChanged(nameof(InsUsageFillWidth));
    }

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
    }

    // ───────────────────────────── 生命周期 ─────────────────────────────

    private async Task StartAsync(string? autoRunPrompt)
    {
        try
        {
            Post(() =>
            {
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
            // session/new 带上四个 HTTP MCP 端点（primary 全量；gate 见 McpToolSurface.FilterServers）。
            var mcpServers = _surface.FilterServers(_mcp.BuildMcpServers(), "primary");
            await session.NewSessionAsync(mcpServers).ConfigureAwait(false);

            var version = session.InitializeResult?.AgentVersion ?? "?";
            Post(() =>
            {
                AgentText = Path.GetFileNameWithoutExtension(session.LaunchProfile?.Command ?? "agent").ToUpperInvariant();
                ModelText = session.Models.FirstOrDefault()?.Name ?? "?";
        SelectedModel = ModelText;
                SessionText = session.SessionId ?? "";
                foreach (var m in session.Models)
                {
                    var name = m.Name ?? m.ModelId;
                    if (!Models.Contains(name)) Models.Add(name);
                }
                StatusText = $"就绪 · agent {version} · {session.Models.Count} 个模型 · pid {session.ProcessId}";
                StatusState = "ready";
                AddSystem($"会话 {session.SessionId} 已建立（{Cwd}）");
            });

            await RefreshBillingAsync(session).ConfigureAwait(false);
            await RefreshSessionsAsync().ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(autoRunPrompt))
            {
                await SendTextAsync(autoRunPrompt!.Trim()).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                StatusText = "启动失败：" + ex.Message;
                StatusState = "error";
                Rows.Add(new ErrorRow(ex.ToString()));
            });
        }
    }

    private GrokSessionOptions BuildProfile()
    {
        var executable = Program.AgentPath;
        if (executable is null && Program.UseMockAgent) executable = Program.ResolveMockAgent();

        return new GrokSessionOptions
        {
            Cwd = Cwd,
            ExecutablePath = executable,
            // 设置里切回确认模式时必须同步去掉 --always-approve（附录 B-5）。
            AlwaysApprove = !ApprovalAskMode,
            WriteGuardEnabled = WriteGuardEnabled,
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
            AddSystem("已重启会话");
        });
        await StartAsync(prompt).ConfigureAwait(false);
    }

    // ───────────────────────────── 发送与更新 ─────────────────────────────

    [RelayCommand(CanExecute = nameof(CanSend))]
    private Task SendAsync() => SendTextAsync(InputText?.Trim() ?? "");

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
    /// </summary>
    private async Task SendTextAsync(string text, bool autoContinue = false)
    {
        if (text.Length == 0 || IsBusy) return;
        var session = _session;
        if (session is null) return;
        // 用户发起的回合重置续跑计数；auto-continue 自身的续跑沿用计数（上限由配置 maxConsecutive 兜）。
        if (!autoContinue) _autoContinueCount = 0;

        PaletteOpen = false;
        Post(() =>
        {
            InputText = "";
            IsBusy = true;
            StatusText = "工作中…";
            StatusState = "running";
            Rows.Add(new UserRow(text));
            _assistantRow = null;
            _toolRows.Clear();
            _turnAssistantText = "";
        });
        ScrollRequested?.Invoke();

        AutoContinueDecision decision = new(false, null, "auto-continue 未启用（界面开关关）");
        try
        {
            var result = await session.PromptAsync(text).ConfigureAwait(false);
            Post(() =>
            {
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
                if (Json.Long(update.Payload["totalTokens"]) is { } tokens) UsageText = $"{tokens} tokens";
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
                if (note.Usage?.TotalTokens is { } total) UsageText = $"{total:N0} tokens（本回合）";
                break;
            case "model_changed":
                if (Json.StrOf(note.Payload["update"] as JsonObject ?? note.Payload, "model_id") is { } id)
                {
                    ModelText = _session?.Models.FirstOrDefault(m => m.ModelId == id)?.Name ?? id;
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
            _toolRows[id] = row;
            Rows.Add(row);
        }

        if (call.ToolName is { Length: > 0 } toolName && row.Name == row.Title) { /* 名称已就绪 */ }
        if (call.Status is { Length: > 0 } status) row.Status = status;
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

        ScrollRequested?.Invoke();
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
        if (Rows.LastOrDefault(r => r is PlanRow) is { } existing) Rows.Remove(existing);
        Rows.Add(new PlanRow(list));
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

    private void ShowPermissionCard(GrokPermissionRequest request)
    {
        var title = Json.StrOf(request.ToolCall, "title") ?? "工具调用";
        // 路径提示：工具 _meta 的 input.path（实测字段），缺失时留空。
        var metaObject = Json.Obj(request.ToolCall["_meta"])?["x.ai/tool"] as JsonObject;
        var path = metaObject?["input"] is JsonObject input ? Json.StrOf(input, "path") : null;

        var options = request.Options.Select(o =>
            new PermissionOptionViewModel(o.OptionId, o.Name ?? o.OptionId, o.Kind ?? ""));

        var auto = ApprovalAskMode ? null : AutoOptionId(request);
        var autoChosen = auto is null ? null : request.Options.FirstOrDefault(o => o.OptionId == auto);
        var row = new PermissionCardRow(
            title,
            ApprovalAskMode ? "该工具请求权限确认。" : "已按自动批准档位处理（设置中可切回确认模式）。",
            path, options, ResolvePermissionCard);
        // 自动档位下直接落定为已决，卡片只作审计记录，不再显示可点选项。
        if (auto is not null)
        {
            row.IsResolved = true;
            row.ResolvedText = "已自动允许：" + (autoChosen?.Name ?? auto);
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
        if (!ApprovalAskMode) return AutoOptionId(request);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var title = Json.StrOf(request.ToolCall, "title") ?? "工具调用";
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
        DiffTitle = $"{entry.FileName}  ({entry.Folder})   +{entry.Added} -{entry.Removed}";
        DiffLines.Clear();
        foreach (var line in entry.DiffLines) DiffLines.Add(line);
        DiffOpen = true;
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
                QuotaText = $"{tier} · 已用 {percent:0.#}% · {PeriodName(type)}{endText}";
            });
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                QuotaText = "额度读取失败：" + ex.Message;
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

    private Task RefreshSessionsAsync()
    {
        return Task.Run(() =>
        {
            List<SessionListItem> items;
            try
            {
                var result = GrokSessionDisk.ListSessions(Cwd, null);
                items = result.Sessions.Select(s => new SessionListItem(
                    s.SessionId,
                    string.IsNullOrWhiteSpace(s.Title) ? "(未命名会话)" : s.Title!,
                    Short(s.UpdatedAt ?? s.CreatedAt),
                    s.NumMessages,
                    s.ModelId)).ToList();
            }
            catch
            {
                items = [];
            }

            Post(() =>
            {
                var active = _session?.SessionId;
                Sessions.Clear();
                foreach (var item in items)
                {
                    item.IsActive = active is not null && string.Equals(item.SessionId, active, StringComparison.Ordinal);
                    Sessions.Add(item);
                }
            });
        });
    }

    private static string Short(string? iso)
    {
        if (iso is null || !DateTimeOffset.TryParse(iso, out var when)) return iso ?? "-";
        return when.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    [RelayCommand]
    private async Task LoadSessionAsync(SessionListItem? item)
    {
        if (item is null || _session is null) return;
        HistoryOpen = false;
        try
        {
            await _session.LoadSessionAsync(item.SessionId).ConfigureAwait(false);
            Post(() =>
            {
                Rows.Clear();
                SessionText = item.SessionId;
                AddSystem($"已加载会话 {item.SessionId}（{item.Title}）");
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

        foreach (var row in Rows)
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

        await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
        Post(() => AddLog("已导出 " + path, "export"));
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

        CoaxPalette palette;
        try { palette = pack is null ? CoaxPalette.Fallback : ThemePackService.Load(pack); }
        catch { palette = CoaxPalette.Fallback; }
        Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current is { } app) palette.Apply(app);
            ThemeTitle = palette.Title;
            ThemeSubtitle = palette.SubtitleText;
            WallpaperPath = palette.ImagePath;
            Wallpaper = LoadBitmap(palette.ImagePath);
            var weight = _agentsConfig.GetInt("theme", "imageWeight");
            WallpaperOpacity = weight is null ? 0.35 : Math.Clamp(weight.Value / 100.0, 0.05, 0.9);
            AddLog(pack is null ? "主题包：默认外观（未选包）" : $"主题包：{palette.Name}" +
                  (palette.ImagePath is null ? "（无背景图）" : "（含背景图）"), "theme");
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

    // ───────────────────────────── 设置 ─────────────────────────────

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
        AddLog($"auto-continue {(enabled ? "开" : "关")}（已写回 {_autoContinueConfig.FilePath}）", "setting");
    }

    [RelayCommand]
    private void ApplyWallpaper()
    {
        _agentsConfig.Set(JsonValue.Create((int)Math.Round(ImageWeight * 100)), "theme", "imageWeight");
        _agentsConfig.Save();
        WallpaperOpacity = Math.Clamp(ImageWeight, 0.05, 0.9);
        AddLog($"背景图权重 {ImageWeight:0.00}（已写回 agents.json）", "setting");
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
        if (HistoryOpen) _ = RefreshSessionsAsync();
    }

    [RelayCommand]
    private void ToggleInspector() => InspectorOpen = !InspectorOpen;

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
        InspectorOpen = false;
        SettingsOpen = false;
        DiffOpen = false;
        ThemeMenuOpen = false;
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (_session is null) return;
        await _session.CancelAsync().ConfigureAwait(false);
        Post(() =>
        {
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

    /// <summary>duty 下拉（Core 的四固定职责）。</summary>
    public ObservableCollection<DutyPillRow> DutyOptions { get; } =
        [.. ChatACP.WorkerServer.Core.Workers.WorkerDuty.ListDutyPresets().Select(d => new DutyPillRow(d.Id))];

    [ObservableProperty]
    private bool _workbenchOpen;

    [ObservableProperty]
    private int _workbenchTab;

    [ObservableProperty]
    private string _workerDuty = "designer";

    [ObservableProperty]
    private string _workerLabel = "";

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

    /// <summary>工作台 VPN 页签的面板（plan §4.10）。</summary>
    public VpnPanelViewModel VpnPanel { get; }

    /// <summary>工作台自动化页签的面板（plan §4.9）。</summary>
    public AutomationPanelViewModel AutomationPanel { get; }

    public string BridgeEndpointText => _bridge.Running ? _bridge.Url : "未启动";

    public string WorkerSummaryText => $"{Workers.Count} 个 worker · 旁观 {Spectators.Count}";

    /// <summary>左导航的节头计数（nx `.section-count`：仅在有内容时显示）。</summary>
    public string WorkerSectionCount => Workers.Count > 0 ? Workers.Count.ToString() : "";

    public string WorkflowSectionCount => Workflows.Count > 0 ? Workflows.Count.ToString() : "";

    /// <summary>`.nav-empty`：worker 列表为空时的提示行（nx 原文）。</summary>
    public bool HasWorkers => Workers.Count > 0;

    /// <summary>选中 worker 才渲染头部（nx 未选中会话时不渲染 `.worker-head`）。</summary>
    public bool WorkerHeadVisible => SelectedWorker is not null;

    /// <summary>worker 头的模型选择器（nx `.ch-select`）：选项来自该 worker 会话上报的模型。</summary>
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
        AddLog($"worker {SelectedWorker.Id} 模型切到 {target.ModelId}", "bridge");
        RefreshWorkers();
    }

    partial void OnWorkbenchOpenChanged(bool value) => OnPropertyChanged(nameof(AnyOverlayOpen));

    /// <summary>
    /// 右栏 worker 视图的会话流（nx `.worker-view > .transcript-wrap > .transcript`）。
    /// 数据来自 <see cref="Services.WorkerPool.Messages"/>，只呈现焦点会话的记录。
    /// </summary>
    public ObservableCollection<TranscriptRow> WorkerTranscript { get; } = [];

    public bool HasWorkerTranscript => WorkerTranscript.Count > 0;

    /// <summary>空态文案（nx `.empty-state` 的 worker 变体）。</summary>
    public string WorkerTranscriptEmptyText => SelectedWorker is null
        ? "从左侧选一个 worker"
        : "这个会话还没有消息";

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
            var row = ToTranscriptRow(message);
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
    private static TranscriptRow ToTranscriptRow(ChatACP.WorkerServer.Core.WorkerMessageRecord m) => m.Kind switch
    {
        "message" => m.Role == "user" ? new UserRow(m.Text) : new AssistantRow(m.Text),
        "thought" => new ThoughtRow(m.Text) { IsRunning = IsOpenStatus(m.Status) },
        "tool" => new ToolRow(m.Id, m.Label ?? m.ToolKind ?? "", m.ToolKind ?? "other", m.Label ?? m.Text)
        {
            Status = m.Status is { Length: > 0 } ? m.Status : "completed",
        },
        "plan" => new PlanRow(WorkerPlanEntries(m)),
        "error" => new ErrorRow(m.Text),
        _ => new SystemRow(m.Text),
    };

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
        RefreshWorkerModelOptions();
    }

    /// <summary>重建模型下拉：候选 = worker 会话上报的模型，选中 = 该 worker 当前模型。</summary>
    private void RefreshWorkerModelOptions()
    {
        _syncingWorkerModel = true;
        try
        {
            WorkerModelOptions.Clear();
            var selected = SelectedWorker;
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
        }
        finally
        {
            _syncingWorkerModel = false;
        }
        OnPropertyChanged(nameof(HasWorkerModels));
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

    /// <summary>在同一个 worker 进程上再开一个 ACP 会话（nx 的 addSession）。</summary>
    [RelayCommand]
    private async Task NewWorkerSessionAsync()
    {
        if (SelectedWorker is null) return;
        try
        {
            var created = await _workers.AddSessionAsync(SelectedWorker.Id).ConfigureAwait(false);
            Post(() =>
            {
                AddLog(created is null
                    ? "新会话创建失败"
                    : $"worker {SelectedWorker?.Id} 新会话 {created.LocalId} session={created.SessionId}", "bridge");
                RefreshWorkerSessionTabs();
                RefreshWorkerTranscript();
            });
        }
        catch (Exception ex)
        {
            Post(() => AddLog("新会话失败：" + ex.Message, "vendor"));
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

    /// <summary>库内脚本槽的延迟读取是否在途（避免 RefreshWorkflows 反复触发引擎编辑槽切换）。</summary>
    private bool _scriptLoadPending;

    [RelayCommand]
    private void ToggleWorkbench()
    {
        WorkbenchOpen = !WorkbenchOpen;
        if (WorkbenchOpen)
        {
            RefreshWorkers();
            RefreshWorkflows();
        }
    }

    [RelayCommand]
    private async Task CreateWorkerAsync()
    {
        try
        {
            var item = await _workers.CreateAsync(WorkerDuty, string.IsNullOrWhiteSpace(WorkerLabel) ? null : WorkerLabel);
            AddLog($"worker {item.WorkerId}（{item.Duty}）已创建", "bridge");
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
            AddLog($"已投递到 worker {id}（完成走通知，面板/日志可见）", "bridge");
        }
        catch (Exception ex)
        {
            AddLog("发送失败：" + ex.Message, "bridge");
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorker))]
    private async Task WaitWorkerAsync()
    {
        if (SelectedWorker is null) return;
        var id = SelectedWorker.Id;
        var result = await _workers.WaitAsync(id, 30_000);
        var busy = result["busy"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        AddLog($"worker {id} 状态={Json.StrOf(result, "status")} busy={busy}", "bridge");
        RefreshWorkers();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorker))]
    private void StopWorker()
    {
        if (SelectedWorker is null) return;
        _workers.Stop(SelectedWorker.Id, true);
        AddLog($"worker {SelectedWorker.Id} 已停止", "bridge");
        RefreshWorkers();
    }

    private bool HasSelectedWorker() => SelectedWorker is not null;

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

    partial void OnWorkerDutyChanged(string value) => RefreshDutyPills();

    [RelayCommand]
    private void PickDuty(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id)) WorkerDuty = id;
    }

    [RelayCommand]
    private void RefreshWorkers()
    {
        RefreshDutyPills();
        var selectedId = SelectedWorker?.Id;
        Workers.Clear();
        foreach (var item in _workers.List())
        {
            Workers.Add(new WorkerRow(item.WorkerId, item.Label, item.Duty, item.Status,
                item.CanWrite ? "可写（developer）" : "只读", item.Pid?.ToString() ?? "-",
                item.ModelId ?? "默认", item.Busy, item.PendingPermission));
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
        Workflows.Clear();
        foreach (var entry in _workflows.Catalog())
        {
            engines.TryGetValue(entry.ScriptFile, out var engineId);
            var run = engineId is null ? null : _workflows.Run(engineId);
            Workflows.Add(new WorkflowRow(entry.ScriptFile, entry.Stem, entry.Storage ?? "global",
                run?.Status ?? "idle", run?.LastError ?? "",
                run?.ReportPath ?? "") { EngineId = engineId });
        }
        if (selectedId is not null) SelectedWorkflow = Workflows.FirstOrDefault(w => w.Id == selectedId);
        if (SelectedWorkflow is null && Workflows.Count > 0) SelectedWorkflow = Workflows[0];
        else RefreshWorkflowRun();
        AutomationText = DescribeAutomation();
        OnPropertyChanged(nameof(WorkflowSectionCount));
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
        AddLog($"workflow {id} {WorkflowStatusText}", "workflow");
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
        AddLog($"workflow {SelectedWorkflow.Id} 已停止", "workflow");
        RefreshWorkflows();
    }

    private bool HasSelectedWorkflow() => SelectedWorkflow is not null;

    [RelayCommand]
    private void SaveWorkflowScript()
    {
        if (SelectedWorkflow is null) return;
        var result = _workflows.UpdateScript(SelectedWorkflow.Id, WorkflowScriptText);
        var diag = result.Diagnostics;
        AddLog(diag is null
            ? $"workflow {SelectedWorkflow.Id} 脚本已保存"
            : $"workflow {SelectedWorkflow.Id} 脚本已保存 · 校验={(diag.Ok ? "通过" : "失败：" + diag.Error)}", "workflow");
        RefreshWorkflows();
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
        AddLog($"cron 到点：{job.Id} → {Truncate(job.Prompt, 80)}", "automation");
        // 到点提示词走正常发送路径（回合结束由既有流程收尾）。
        if (string.IsNullOrWhiteSpace(InputText)) InputText = job.Prompt;
    }

    /// <summary>worker 回合完成：通知注入回 primary（对齐 ChatACP 的 notify 注入语义）。</summary>
    private void OnWorkerCompleted(ChatACP.WorkerServer.Core.Workers.WorkerCompletionNotice notice)
    {
        var summary = notice.Ok ? "完成" : "失败";
        AddLog($"worker {notice.WorkerId}（{notice.Duty}）{summary}" +
               (notice.WrittenFiles.Count > 0 ? $" · 写入 {notice.WrittenFiles.Count} 文件" : ""), "worker");
        if (!string.IsNullOrWhiteSpace(notice.AssistantText))
        {
            Rows.Add(new LogRow(Truncate(notice.AssistantText, 1200), "worker"));
            ScrollRequested?.Invoke();
        }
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
        // wire / spawn / vendor / 变更 / 权限属诊断信息，进 inspector；会话、主题、导出这类留会话流。
        if (category is "wire" or "agent" or "vendor" or "churn" or "write" or "update" or "permission")
        {
            Diagnostics.Insert(0, new LogRow(text, category));
            while (Diagnostics.Count > WireLineLimit) Diagnostics.RemoveAt(Diagnostics.Count - 1);
            // 诊断日志是 Inspector 的另一路事件源（nx 侧只有一条 `.ins-timeline` 时间线）。
            AppendInsEvent(new WireLine(InsAppChannelId, NowClock(), category, "", text)
            {
                IsError = category is "vendor" or "permission",
            });
        }
        else
        {
            Rows.Add(new LogRow(text, category));
            ScrollRequested?.Invoke();
        }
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

    private static Bitmap? LoadBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try { return new Bitmap(path); }
        catch { return null; }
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
