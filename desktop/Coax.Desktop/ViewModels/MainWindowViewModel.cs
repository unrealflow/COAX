using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Orchestrator;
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

/// <summary>
/// @ 文件提及的一条候选（Kind: "file" / "dir"，Path 为相对工作区根）。
/// 可选中：浮层里的 ↑/↓ 由 <see cref="MainWindowViewModel.MentionIndex"/> 回写 <see cref="IsSelected"/>。
/// </summary>
public sealed partial class MentionHit(string kind, string path) : ObservableObject
{
    public string Kind { get; } = kind;

    public string Path { get; } = path;

    public string KindText => Kind == "dir" ? "目录" : "文件";

    [ObservableProperty]
    private bool _isSelected;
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

/// <summary>跨工作区搜索命中：来自其它工作区的磁盘会话摘要；点选后先切工作区再载入。</summary>
public sealed record CrossWorkspaceHit(
    string WorkspacePath, string WorkspaceName, string SessionId, string Title, string UpdatedAt)
{
    public string MetaText => $"{WorkspaceName} · {UpdatedAt}";

    public string Tip => $"{WorkspacePath}\n{SessionId}";
}

/// <summary>会话历史条目（读 <c>~/.grok/sessions</c> 磁盘摘要，与 ChatACP 同源）。</summary>
public sealed record SessionListItem(string SessionId, string Title, string UpdatedAt, int? Messages, string? ModelId, string? AgentName = null)
{
    /// <summary>是否为当前已载入的会话（nx `.history-row.active` 的判定）。</summary>
    public bool IsActive { get; set; }

    /// <summary>是否置顶（R2：<c>~/.chatacp/pinned-sessions.json</c>，按 cwd 分桶）。</summary>
    public bool IsPinned { get; set; }

    public string PinGlyph => IsPinned ? "★" : "☆";

    public string PinTip => IsPinned ? "取消置顶" : "置顶";

    /// <summary>副标题：消息数 · 模型 · agent 预设 · 时间（ChatACP historyList 的同序摘要）。</summary>
    public string MetaText => string.Join(" · ", new[]
    {
        Messages is { } count ? $"{count} 条" : "? 条",
        ModelId ?? "",
        AgentName ?? "",
        UpdatedAt,
    }.Where(part => !string.IsNullOrWhiteSpace(part)));
}

/// <summary>
/// 左栏「工作区 → agent」树的一行。行下列的是该工作区**当前启动的 agent**（每个 agent 一条会话），
/// 默认空；双击工作区行才起新 agent，具体历史会话由用户自己从「会话历史」里点开（见 §5.7.1）。
/// </summary>
public sealed partial class WorkspaceRow : ObservableObject
{
    public WorkspaceRow(string path, string displayName, bool isCurrent)
    {
        Path = path;
        PathTail = TailOf(path);
        RailGlyph = string.IsNullOrWhiteSpace(displayName)
            ? "?"
            : char.ToUpperInvariant(displayName.Trim()[0]).ToString();
        _displayName = displayName;
        _isCurrent = isCurrent;
    }

    public string Path { get; }

    /// <summary>左栏副标题里的路径尾段（一级目录名）：同名工作区靠它区分。</summary>
    public string PathTail { get; }

    /// <summary>折叠成 56px rail 时的单字符图标（工作区名首字）。</summary>
    public string RailGlyph { get; }

    [ObservableProperty]
    private string _displayName;

    [ObservableProperty]
    private bool _isCurrent;

    /// <summary>目录已被移走 / 删除：条目保留并标灰，只影响提示文案。</summary>
    [ObservableProperty]
    private bool _isMissing;

    /// <summary>该工作区当前启动的 agent（由宿主就地刷新，行的滚动位置与手势状态保持不动）。</summary>
    public ObservableCollection<SessionTabRow> Agents { get; } = [];

    public bool HasAgents => Agents.Count > 0;

    /// <summary>该工作区有 agent 正在跑（左栏行尾的绿点）。</summary>
    public bool HasRunning => Agents.Any(a => a.IsBusy);

    public int RunningCount => Agents.Count(a => a.IsBusy);

    public string AgentCountText => Agents.Count == 0 ? "双击启动 agent" : $"{Agents.Count} 个 agent";

    /// <summary>副标题：路径尾段 + agent 数 + 运行中标记；空的非当前工作区也要把「双击启动」写出来。</summary>
    public string MetaText => IsMissing
        ? "目录不存在 · " + Path
        : $"{PathTail} · {AgentCountText}" +
          (RunningCount > 0 ? $" · {RunningCount} 运行中" : "") +
          (IsCurrent ? " · 当前工作区" : "");

    public string Tip => IsCurrent ? "当前工作区 · " + Path : Path;

    /// <summary>就地替换 agent 列表：行本身不重建，左栏的滚动位置与双击状态都留在原处。</summary>
    public void SetAgents(IEnumerable<SessionTabRow> agents)
    {
        // 会话行已就地复用：集合与顺序都没变的刷新直接返回，免得清空/回填触发
        // 一整套集合事件与左栏重排（忙碌态 / 未读变化会反复走到这里）。
        if (agents is IReadOnlyList<SessionTabRow> next && next.Count == Agents.Count)
        {
            var same = true;
            for (var i = 0; i < next.Count; i++)
            {
                if (ReferenceEquals(next[i], Agents[i])) continue;
                same = false;
                break;
            }
            if (same) return;
        }
        foreach (var previous in Agents) previous.PropertyChanged -= OnAgentPropertyChanged;
        Agents.Clear();
        foreach (var agent in agents)
        {
            agent.PropertyChanged += OnAgentPropertyChanged;
            Agents.Add(agent);
        }
        OnPropertyChanged(nameof(HasAgents));
        OnPropertyChanged(nameof(HasRunning));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(AgentCountText));
        OnPropertyChanged(nameof(MetaText));
    }

    private void OnAgentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SessionTabRow.IsBusy) or nameof(SessionTabRow.Unread))) return;
        OnPropertyChanged(nameof(HasRunning));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(AgentCountText));
        OnPropertyChanged(nameof(MetaText));
    }

    private static string TailOf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var name = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    partial void OnIsCurrentChanged(bool value)
    {
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(Tip));
    }

    partial void OnIsMissingChanged(bool value) => OnPropertyChanged(nameof(MetaText));
}

/// <summary>
/// 待发送的图片附件：ACP prompt content block 的 <c>{type:"image",mimeType,data}</c>，
/// data 为原始字节的 base64（不写盘、不做二次压缩）。
/// </summary>
public sealed class ImageAttachment : System.ComponentModel.INotifyPropertyChanged
{
    public ImageAttachment(string filePath, string mimeType, string base64, long bytes)
    {
        FilePath = filePath;
        MimeType = mimeType;
        Base64 = base64;
        Bytes = bytes;
    }

    public string FilePath { get; }
    public string MimeType { get; }
    public string Base64 { get; }
    public long Bytes { get; }

    public string Label => System.IO.Path.GetFileName(FilePath);

    public string MetaText => $"{MimeType} · {Bytes / 1024.0:0.#} KB";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private Avalonia.Media.Imaging.Bitmap? _thumb;

    /// <summary>待发送区的缩略图：后台按 320 宽解码，完成后通知绑定；失败时为 null。</summary>
    public Avalonia.Media.Imaging.Bitmap? Thumb
    {
        get => _thumb;
        private set
        {
            _thumb = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Thumb)));
        }
    }

    /// <summary>开始后台解码（构造期不再同步解码整图）。</summary>
    public void BeginLoadThumb() => _ = LoadThumbAsync();

    private async Task LoadThumbAsync()
    {
        try
        {
            var bitmap = await ImageDecoder.DecodeToWidthAsync(FilePath, 320).ConfigureAwait(true);
            if (bitmap is not null) Thumb = bitmap;
        }
        catch (Exception)
        {
            // 解码失败：条目仍保留文本信息。
        }
    }

    /// <summary>
    /// 回显副本：丢掉 base64（只给 prompt 用），保留路径 / MIME / 字节数，缩略图另行解码。
    /// </summary>
    public ImageAttachment ForEcho()
    {
        var copy = new ImageAttachment(FilePath, MimeType, "", Bytes);
        copy.BeginLoadThumb();
        return copy;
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

/// <summary>命令面板条目。可选中：面板里的 ↑/↓ 由 <see cref="MainWindowViewModel.PaletteIndex"/> 回写。</summary>
public sealed partial class CommandItem(string name, string description, string source) : ObservableObject
{
    public string Name { get; } = name;

    public string Description { get; } = description;

    public string Source { get; } = source;

    public string Meta => Source == "agent" ? "agent" : "应用";

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// 主视图模型：把 <see cref="GrokSession"/> 的流式事件投影为对齐 ChatACP 的行集合，
/// 并承载变更条 / 命令面板 / 会话历史 / inspector / 主题包 / 设置。
/// </summary>
public partial class MainWindowViewModel : ObservableObject, ISessionControllerHost
{
    private const int WireLineLimit = 400;

    /// <summary>Inspector 通道 id：主会话 / worker（前缀 + workerId）/ 应用诊断日志。</summary>
    private const string InsPrimaryChannelId = "primary";

    /// <summary>一条会话的主通道 id：带工作区与 LocalId，跨 Session / 跨工作区不混流。</summary>
    private static string PrimaryChannelFor(SessionRuntime runtime) =>
        InsPrimaryChannelId + ":" + (runtime.Workspace?.WorkspaceId ?? "") + ":" + runtime.LocalId;

    private const string InsWorkerPrefix = "worker:";

    private const string InsAppChannelId = "app";

    private ChangeTracker _changes => Runtime.Changes;
    private GrokSession? _session;
    private WireLogRecorder? _wireLog;

    /// <summary>当前渲染目标（Apply 期间可能是后台会话）；会话流字段都转发到它。</summary>
    private SessionRuntime? RenderState => _renderTarget ?? _activeSession;

    private static readonly Dictionary<string, ToolRow> EmptyToolRows = new(StringComparer.Ordinal);

    private AssistantRow? _assistantRow
    {
        get => RenderState?.AssistantRow;
        set { if (RenderState is { } state) state.AssistantRow = value; }
    }

    /// <summary>正在追加的思考行；碰到正文 / 工具调用就断开，下一次思考另起一行。</summary>
    private ThoughtRow? _thoughtRow
    {
        get => RenderState?.ThoughtRow;
        set { if (RenderState is { } state) state.ThoughtRow = value; }
    }

    /// <summary>历史重放里的用户消息分片：连续的分片并到同一行（碰到其它 kind 断开）。</summary>
    private UserRow? _userRow
    {
        get => RenderState?.UserRow;
        set { if (RenderState is { } state) state.UserRow = value; }
    }

    /// <summary>本回合累积的助手文本（auto-continue 判定输入；跨 await 读，字符串赋值是原子操作）。</summary>
    private string _turnAssistantText
    {
        get => RenderState?.TurnAssistantText ?? "";
        set { if (RenderState is { } state) state.TurnAssistantText = value; }
    }

    private Dictionary<string, ToolRow> _toolRows => RenderState?.ToolRows ?? EmptyToolRows;
    private readonly SharedConfig _agentsConfig = SharedConfig.Agents;
    private DispatcherTimer? _idleReclaimTimer;
    private readonly SharedConfig _autoContinueConfig = SharedConfig.AutoContinue;
    /// <summary>
    /// 工作区运行时（PTY / WCI / worker 池 / MCP / 宿主工具桥）。空工作区不建：
    /// 切过去只换视图与布局（§九 X1），首个 agent、首条终端请求或服务请求才走到 <see cref="BuildRuntime"/>。
    /// </summary>
    /// <summary>当前显示的工作区状态（服务 / 会话 / 右栏状态）。切工作区只换这一份引用。</summary>
    private WorkspaceState _state;

    /// <summary>窗口挂接的工作区状态（宿主收尾与诊断用）。</summary>
    public WorkspaceState State => _state;

    private WorkspaceRuntime Runtime => _state.Runtime ??= BuildRuntime(_state);

    /// <summary>取证 / 诊断入口：确保当前工作区运行时已建（宿主工具桥与终端快照委托都在里面）。</summary>
    public WorkspaceRuntime EnsureRuntimeForProbe() => Runtime;


    /// <summary>
    /// 窗口级 agent 终端注册表（设计文档 §4.2）：与页签无关，所有工作区与 worker 共享；
    /// 切工作区只换可见投影，不重建也不清空条目。
    /// </summary>
    public AgentTerminals AgentTerminals { get; } = new(action => Post(action));

    /// <summary>
    /// 「Agent 运行」页（与文件 / 检查器 / 工作台同级）的视图模型。数据全部由本类投影：
    /// 条目来自 <see cref="AgentTerminals"/>，页头来自当前会话；行对象由页面按 id 原地更新。
    /// </summary>
    public AgentRunPageViewModel AgentRuns { get; } = new();

    private readonly AgentRunSourceAdapter _agentRunSource;
    private readonly AgentRunActionsAdapter _agentRunActions;
    private DispatcherTimer? _agentRunTicker;

    /// <summary>注册表 + 会话头 → 页面快照。只读投影，不改注册表。</summary>
    private sealed class AgentRunSourceAdapter : IAgentRunSource
    {
        private readonly MainWindowViewModel _owner;

        public AgentRunSourceAdapter(MainWindowViewModel owner) => _owner = owner;

        public AgentRunSessionSnapshot? Snapshot => _owner.BuildAgentRunSnapshot();

        public event EventHandler? Changed;

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>页面上的按钮落到注册表：停止 / 展开输出 / 清除已完成。</summary>
    private sealed class AgentRunActionsAdapter : IAgentRunActions
    {
        private readonly MainWindowViewModel _owner;

        public AgentRunActionsAdapter(MainWindowViewModel owner) => _owner = owner;

        public void StopTurn(string turnId) => _owner.AgentTerminals.Stop(turnId);

        public void ToggleTurnOutput(string turnId) => _owner.ToggleAgentRunOutput(turnId);

        public void ClearCompletedTurns() => _owner.AgentTerminals.ClearCompleted();
    }


    // 运行时里的服务一律走属性转发：字段声明不会触发构建，读属性才会（由调用点决定是否有 agent）。
    private HostToolBridge _bridge => Runtime.Bridge;
    private MemoryStore _memory => Runtime.Memory;
    private WciIndex _wci => Runtime.Wci;
    private WorkerPool _workers => Runtime.Workers;
    private WorkflowRunner _workflows => Runtime.Workflows;
    private McpToolSurface _surface => Runtime.Surface;
    private McpBridge _mcp => Runtime.Mcp;
    private ViewImageService _viewImage => Runtime.ViewImage;
    private BrowserCdp _browser => Runtime.Browser;

    /// <summary>复核回路：送给 reviewer 的那条链需要 worker 池，因此按需建（见 <see cref="CreateReviewLoop"/>）。</summary>
    private ReviewLoopService ReviewLoop => _state.ReviewLoop ??= CreateReviewLoop(_state);

    private AutomationService _automation => _state.Automation;
    private VpnService _vpn => _state.Vpn;
    private string _workspaceId => _state.WorkspaceId;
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
        // 构造在 UI 线程上同步跑（切工作区的冷路径），耗时要用 QPC 量：TickCount64 只有 15.6 ms 一档。
        var ctorClock = Stopwatch.StartNew();
        // --cwd 指目录；不可用（被删 / 传了文件）时回退默认，恢复工作区也走这里。
        var startupCwd = WorkspaceLauncher.Normalize(cwd) ?? DefaultCwd();
        // 窗口级 VM 只建一份；工作区状态放在 WorkspaceState 里，切工作区只换这一份引用（§九 S4）。
        _state = CreateWorkspaceState(startupCwd);
        // 回放浮条的一秒一跳：状态恢复会读它，先建好。
        _replayTicker = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => UpdateReplayBanner());
        _replayTicker.Stop();
        ApplyWorkspaceState();
        LoadWorkspaces();
        // ChatACP 的全局审批策略：confirmPolicy = 默认档，confirmPatterns = 规则表。
        _confirmPolicy = ConfirmPolicy.Parse(
            _agentsConfig.GetString("confirmPolicy"), _agentsConfig.Root["confirmPatterns"]);

        // 锁与自动续跑这类开关是设置页的可见状态，开工时就按配置落位（运行时等有 agent 再建）。
        PrimaryCreateLock = _agentsConfig.GetBool("workers", "primaryCreateLock") ?? false;
        InitTerminalTabs();

        // worker / workflow 列表与 cron 调度不挡首帧：StartDeferredStartup 在窗口打开后统一刷新。
        // 运行时的订阅放在 <see cref="BuildRuntime"/>：没有 agent 的工作区一直不建，列表也就是空的。

        StartTrace.Mark("vm.wiring.done");
        // 主题是进程级对象：它变化时要转成这个 VM 的绑定通知（XAML 绑的是 VM 上的转发属性）。
        Theme.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is { } name) OnPropertyChanged(name);
        };
        ApplyThemeByName(_agentsConfig.GetString("theme", "uiTheme"));
        StartTrace.Mark($"vm.theme.done {ctorClock.Elapsed.TotalMilliseconds:0.0}");
        LoadFonts();
        LoadLogLevel();
        LoadAutoContinue();
        // agent 终端条带：注册表是窗口级单例，条目变化只刷新窗口级计数 / 摘要。
        AgentTerminals.Changed += OnAgentTerminalsChanged;
        // 自动化任务数（左栏角标）随共享表变化；回调可能来自调度线程，统一回 UI。
        AutomationService.ChangedShared += () => Post(() =>
        {
            RefreshAutomationBadge();
            if (AutomationPage is { } page) page.RefreshCommand.Execute(null);
        });
        RefreshAutomationBadge();
        // 独立「Agent 运行」页：注册表与会话头经适配器进页，后台线程的变更回到 UI 线程再投影。
        _agentRunSource = new AgentRunSourceAdapter(this);
        _agentRunActions = new AgentRunActionsAdapter(this);
        AgentRuns.Attach(_agentRunSource, _agentRunActions, action => Dispatcher.UIThread.Post(action));
        TerminalSnapshotEnabled = _agentsConfig.GetBool("terminal", "snapshot") ?? true;
        ShellIntegrationEnabled = _agentsConfig.GetBool("terminal", "history") ?? false;
        ShowThinking = _agentsConfig.GetBool("ui", "showThinking") ?? true;

        // 默认页 = 文件游览器（资源管理器 + 文件查看器）：details 首个页签，
        // 工作台 / 终端 / 检查器都作为同类页签按需切换。
        DetailsOpen = true;
        DetailsTab = 1;

        NewSessionCommand = new AsyncRelayCommand(() => CreateSessionAsync(null));
        RestartCommand = new AsyncRelayCommand(() => RestartAsync(null));
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        RefreshHistoryCommand = new AsyncRelayCommand(() => RefreshSessionsAsync());

        // 页头 AGENT 下拉的候选与初值。必须在 StartAsync 之前定好，
        // 否则首轮会按旧值启动、随后再被重启一次。
        InitAgents();

        // 启动时不恢复上次会话：每个工作区都以空态打开，agent 只在显式动作
        //（发送消息 / 双击工作区 / 会话动作）或命令行取证开关下才启动。
        // 默认不启动任何 agent：工作区默认是「空工作区」，双击工作区行或发出首条消息才起 agent。
        // `--autorun` 仍按命令行语义直接起一轮（无人值守取证脚本依赖这条）。
        if (!string.IsNullOrWhiteSpace(autoRunPrompt))
        {
            StartTrace.Mark("session.autostart.autorun");
            _ = StartAutoRunAsync(autoRunPrompt);
        }
        else if (!string.IsNullOrWhiteSpace(Program.LoadSessionId))
        {
            StartTrace.Mark("session.autostart.load-session");
            // 取证开关：启动即按指定历史会话 session/load，复现「点历史条目载入」的耗时与卡顿。
            _ = StartAsync(null, Program.LoadSessionId);
            // 取证：并发载入后续会话（逗号分隔可给多条），验证各自回放的收尾代次互不影响
            // （一条失败只撤自己的待办）。
            if (!string.IsNullOrWhiteSpace(Program.MemSoakSecondSession))
            {
                var others = Program.MemSoakSecondSession!.Split(',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                StartTrace.Mark($"session.autostart.second {string.Join(",", others)}");
                _ = Task.Run(async () =>
                {
                    foreach (var id in others)
                    {
                        await Task.Delay(300).ConfigureAwait(false);
                        await Dispatcher.UIThread.InvokeAsync(() => _ = CreateSessionAsync(id));
                    }
                    if (Program.MemSoakCancelSecond) await CancelSecondFinishAsync().ConfigureAwait(false);
                    // 取证（COAX_MEM_SOAK_CONCURRENT_PROMPTS）：只对 mock 发并发 prompt，
                    // 避免真实额度与真实会话副作用。
                    var promptCount = int.TryParse(
                        Environment.GetEnvironmentVariable("COAX_MEM_SOAK_CONCURRENT_PROMPTS"),
                        out var pc) ? pc : 0;
                    if (promptCount > 0 && Program.UseMockAgent)
                    {
                        var ids = new List<string>();
                        if (!string.IsNullOrWhiteSpace(Program.LoadSessionId)) ids.Add(Program.LoadSessionId!);
                        ids.AddRange(others);
                        var targets = new List<string>();
                        for (var wait = 0; wait < 120 && targets.Count < promptCount; wait++)
                        {
                            await Task.Delay(250).ConfigureAwait(false);
                            targets = await Dispatcher.UIThread.InvokeAsync(() => _sessionRuntimes
                                .Where(r => !r.Busy &&
                                    (ids.Contains(r.SessionId) ||
                                     (r.LoadingSessionId.Length > 0 && ids.Contains(r.LoadingSessionId))))
                                .Select(r => r.LocalId).Distinct().Take(promptCount).ToList());
                        }
                        StartTrace.Mark($"memory.probe.prompts count={targets.Count}");
                        var started = Environment.TickCount64;
                        await Task.WhenAll(targets.Select(id =>
                            ProbeSendInAsync(Cwd, id, "并发探针：只回一行"))).ConfigureAwait(false);
                        for (var wait = 0; wait < 240; wait++)
                        {
                            await Task.Delay(250).ConfigureAwait(false);
                            var busy = await Dispatcher.UIThread.InvokeAsync(() =>
                                _sessionRuntimes.Any(r => targets.Contains(r.LocalId) && r.Busy));
                            if (!busy) break;
                        }
                        StartTrace.Mark(
                            $"memory.probe.prompts.done ms={Environment.TickCount64 - started} " +
                            $"targets={targets.Count}");
                    }
                    // 取证（COAX_MEM_SOAK_RELOAD_SEC）：按秒重放这些会话，做分钟级并发长压。
                    // 每轮先关上一轮的页签与 agent 进程，量的是同一场景重复后的净增长。
                    var reload = int.TryParse(
                        Environment.GetEnvironmentVariable("COAX_MEM_SOAK_RELOAD_SEC"), out var rs) ? rs : 0;
                    while (reload > 0)
                    {
                        await Task.Delay(reload * 1000).ConfigureAwait(false);
                        await CloseReloadedTabsAsync(others).ConfigureAwait(false);
                        StartTrace.Mark($"session.autostart.reload {string.Join(",", others)}");
                        foreach (var id in others)
                            await Dispatcher.UIThread.InvokeAsync(() => _ = CreateSessionAsync(id));
                    }
                });
            }
        }
        // E1：空闲回收不只在「新建会话」时触发；后台驻留的会话也要按空闲阈值定期释放。
        _idleReclaimTimer = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background,
            (_, _) => _ = EnforceSessionCapAsync());
        _idleReclaimTimer.Start();
        // 内存兜底：有回合进行时跳过；空闲且私有提交超过高水位时做一次带 LOH 压缩的 gen2 回收。
        MemoryGuard.Busy = () => _activeSession?.Busy == true || ReplayActive;
        MemoryGuard.Start();
        StartTrace.Mark($"vm.ctor.end {ctorClock.Elapsed.TotalMilliseconds:0.0}");
    }

    // ─────────────── 2026-11-18 r22 backlog 取证入口（仅 --shot 探针） ───────────────

    internal IReadOnlyList<string> ProbeSessions() => _sessionRuntimes.Select(r =>
        $"{r.LocalId} id='{r.SessionId}' pid={(r.Session.ProcessId?.ToString() ?? "-")} " +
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

    internal IReadOnlyList<string> ProbeSessionList() => Sessions.Select(s =>
        $"{s.SessionId} title='{s.Title}' pinned={_pinnedSessions.Contains(s.SessionId)}").ToList();

    internal Task ProbeRefreshSessionsAsync() => RefreshSessionsAsync();

    internal Task ProbeOpenSessionByIdAsync(string sessionId) => OpenSessionByIdAsync(sessionId);

    internal string ProbeAgentsHash => SharedConfig.AgentsHash;

    internal int ProbeSettingsRevision => SharedConfig.Revision;

    internal Task ProbeWaitReadyAsync(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        return Task.Run(async () =>
        {
            while (Environment.TickCount64 < deadline)
            {
                var done = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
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
            list.Add($"{path} runtime={rt.WorkspaceId} wci='{rt.Wci.Root}' changes={paths.Count}/{underRoot} " +
                     $"workers='{rt.Workers.WorkspaceId}' wf='{rt.Workflows.WorkspaceId}@{rt.Workflows.Cwd}' " +
                     $"sessions={state.Sessions.Count}");
        }
        return list;
    }

    internal void ProbeSeedChange(string path) =>
        SeedChangeForEvidence(new GrokFileWriteEvent(path, "# 旧\n", "# 新\n", DateTimeOffset.UtcNow));

    /// <summary>按 cwd 取驻留工作区（探针用）；未驻留返回 null。</summary>
    private WorkspaceState? ProbeWorkspaceAt(string cwd)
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
                await Dispatcher.UIThread.InvokeAsync(() =>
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
        RefreshInsChannels();
        return InsChannels.Select(c => c.Id).ToList();
    }

    /// <summary>检查器报文桶数（取证：回收后应与通道列表一致，不随历史会话累积）。</summary>
    internal int ProbeInsBufferCount => _insByChannel.Count;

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
    internal Task ProbeSendInAsync(string cwd, string localId, string text) =>
        ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.Controller.SendAsync(text)
        ?? Task.CompletedTask;

    /// <summary>等后台会话的回合结束（Busy 落下）。</summary>
    internal Task ProbeWaitTurnIdleInAsync(string cwd, string localId, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        return Task.Run(async () =>
        {
            while (Environment.TickCount64 < deadline)
            {
                var idle = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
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
        var c = runtime.Controller;
        return $"apply={c.DiagApplyCount}/{c.DiagApplyAllocBytes / 1048576.0:0.0}MB/{c.DiagApplyMs:0}ms " +
               $"flush={c.DiagFlushCount}/{c.DiagFlushAllocBytes / 1048576.0:0.0}MB/{c.DiagFlushMs:0}ms";
    }

    internal void ResetFlushDiagFor(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == localId);
        runtime?.Controller.ResetDiag();
    }

    /// <summary>V2.5：分页窗口状态（总行数 / 可见行数 / 是否还有更早 / 窗口起点）。</summary>
    internal string ProbeWindowState() =>
        $"rows={Rows.Count} shown={DisplayRows.Count} earlier={HasEarlier} hidden={HiddenEarlierCount} " +
        $"archived={_activeSession?.ArchivedRemaining ?? 0} " +
        $"floor={_activeSession?.FoldFloor ?? -1} protected={_activeSession?.ProtectedStart ?? -1} " +
        $"realized={_activeSession?.RealizedRenderRows ?? -1} chars={_activeSession?.RowChars ?? 0} " +
        $"archivedChars={_activeSession?.ArchivedChars ?? 0} revealed={_activeSession?.RevealedRows ?? 0} " +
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
    internal string ProbeDelete(string sessionId)
    {
        var item = Sessions.FirstOrDefault(s => s.SessionId == sessionId);
        if (item is null) return "missing";
        var dir = ProbeSessionDir(sessionId);
        var dirBefore = Directory.Exists(dir);
        RequestDeleteSession(item);
        var confirmText = PendingDeleteText;
        ConfirmDeleteSession();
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
        if (runtime is null || runtime.Session.ProcessId is not > 0) return false;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(runtime.Session.ProcessId!.Value);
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
        {
            if (!ReferenceEquals(state, _state)) return;
            OpenTurnHistoryCommand.Execute(null);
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
    }

    private WorkspaceState CreateWorkspaceState(string path)
    {
        var automation = new AutomationService(path, message => AddLog(message, "automation"));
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
        state.Automation.JobFired += job => Post(() =>
        {
            state.AutomationPanel.AddReminder(job);
            if (ReferenceEquals(state, _state)) OnCronFired(job);
        });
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
            foreach (var session in leavingWorkspace.Sessions) session.TrimInactive();
        }
        SaveWorkspaceState();
        _state = state;
        ApplyWorkspaceState();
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
        s.DetailsOpen = DetailsOpen;
        s.DetailsMaximized = DetailsMaximized;
        s.DetailsTab = DetailsTab;
        s.WorkbenchTabOpen = WorkbenchTabOpen;
        s.FilesTabOpen = FilesTabOpen;
        s.InspectorTabOpen = InspectorTabOpen;
        s.SourceControlTabOpen = SourceControlTabOpen;
        s.AgentRunsTabOpen = AgentRunsTabOpen;
        s.WorkbenchTab = WorkbenchTab;
        s.SidePaneOpen = SidePaneOpen;
        s.SidePaneTab = SidePaneTab;
        s.TerminalOpen = TerminalOpen;
        s.WorkbenchNavCollapsed = WorkbenchNavCollapsed;
        s.InputText = InputText;
        // 草稿与滚动位置按会话各记一份：切回来时恢复的是这条会话自己的，不会把 A 的草稿带进 B。
        if (_activeSession is { } activeDraft)
        {
            activeDraft.DraftText = InputText;
            activeDraft.AtBottom = AtBottom;
        }
        s.SelectedModel = SelectedModel;
        s.SelectedReasoningEffort = SelectedReasoningEffort;
        s.SelectedAgent = SelectedAgent;
        s.SessionAgent = _sessionAgent;
        s.ComposerCompact = ComposerCompact;
        s.MentionOpen = MentionOpen;
        s.MentionSeq = _mentionSeq;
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
        s.WciQuery = WciQuery;
        s.WciStatusText = WciStatusText;
        s.WciExtractText = WciExtractText;
        s.WorkerFilter = WorkerFilter;
        s.SelectedWorker = SelectedWorker;
        s.SelectedWorkflow = SelectedWorkflow;
        s.WorkflowMainMode = WorkflowMainMode;
        s.CreateForceNew = CreateForceNew;
        s.WorkerPrompt = WorkerPrompt;
        s.UnreadCount = UnreadCount;
        s.AtBottom = AtBottom;
        s.ShowTrajectoryView = ShowTrajectoryView;
        s.TurnTokens = _turnTokens;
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
        RestoringState = true;
        // 恢复期间抑制下拉的程序化赋值：不能因为换工作区给 agent 发一次 set_config_option。
        _applyingState = true;
        try
        {
            _detailsOpen = s.DetailsOpen;
            _detailsMaximized = s.DetailsMaximized;
            _workbenchTabOpen = s.WorkbenchTabOpen;
            _filesTabOpen = s.FilesTabOpen;
            _inspectorTabOpen = s.InspectorTabOpen;
            _sourceControlTabOpen = s.SourceControlTabOpen;
            _agentRunsTabOpen = s.AgentRunsTabOpen;
            _sidePaneOpen = s.SidePaneOpen;
            _terminalOpen = s.TerminalOpen;
            _workbenchNavCollapsed = s.WorkbenchNavCollapsed;
            _workbenchTab = s.WorkbenchTab;
            _sidePaneTab = s.SidePaneTab;
            // 页签恢复不能触发「设页签即放回条上」的副作用：条上的集合由布局清单决定。
            _suppressTabAutoOpen = true;
            try { _detailsTab = s.DetailsTab; }
            finally { _suppressTabAutoOpen = false; }
            _inputText = s.ActiveSession?.DraftText ?? s.InputText;
            _selectedModel = s.SelectedModel;
            _selectedReasoningEffort = s.SelectedReasoningEffort;
            _effortId = s.ActiveSession?.EffortId ?? s.EffortId;
            _sessionAgent = s.SessionAgent;
            _selectedAgent = s.SelectedAgent;
            _composerCompact = s.ComposerCompact;
            _mentionOpen = false;
            _mentionSeq = s.MentionSeq;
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
            _wciQuery = s.WciQuery;
            _wciStatusText = s.WciStatusText;
            _wciExtractText = s.WciExtractText;
            _workerFilter = s.WorkerFilter;
            _selectedWorker = s.SelectedWorker;
            _selectedWorkflow = s.SelectedWorkflow;
            _workflowMainMode = s.WorkflowMainMode;
            _createForceNew = s.CreateForceNew;
            _workerPrompt = s.WorkerPrompt;
            _unreadCount = s.UnreadCount;
            _atBottom = s.AtBottom;
            _showTrajectoryView = s.ShowTrajectoryView;
            _turnTokens = s.TurnTokens;
        }
        finally { _applyingState = false; }
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.scalars {stateClock.Elapsed.TotalMilliseconds:0.0}");

        OnPropertyChanged(nameof(DetailsOpen));
        OnPropertyChanged(nameof(DetailsMaximized));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0a {stateClock.Elapsed.TotalMilliseconds:0.0}");
        OnPropertyChanged(nameof(DetailsTab));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0b {stateClock.Elapsed.TotalMilliseconds:0.0}");
        OnPropertyChanged(nameof(WorkbenchTabOpen));
        OnPropertyChanged(nameof(FilesTabOpen));
        OnPropertyChanged(nameof(InspectorTabOpen));
        OnPropertyChanged(nameof(SourceControlTabOpen));
        OnPropertyChanged(nameof(AgentRunsTabOpen));
        OnPropertyChanged(nameof(WorkbenchTab));
        OnPropertyChanged(nameof(SidePaneOpen));
        OnPropertyChanged(nameof(SidePaneTab));
        OnPropertyChanged(nameof(TerminalOpen));
        OnPropertyChanged(nameof(WorkbenchNavCollapsed));
        // 切工作区时这一组是直接写字段再补通知，派生属性要跟着补一次（否则窄轨态停在上一份布局）。
        OnPropertyChanged(nameof(WorkbenchNavRailShown));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0 {stateClock.Elapsed.TotalMilliseconds:0.0}");
        OnPropertyChanged(nameof(InputText));
        OnPropertyChanged(nameof(PendingImages));
        OnPropertyChanged(nameof(HasPendingImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedModel));
        OnPropertyChanged(nameof(SelectedReasoningEffort));
        OnPropertyChanged(nameof(SelectedAgent));
        OnPropertyChanged(nameof(AgentText));
        OnPropertyChanged(nameof(ComposerCompact));
        OnPropertyChanged(nameof(MentionOpen));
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
        OnPropertyChanged(nameof(WciQuery));
        OnPropertyChanged(nameof(WciStatusText));
        OnPropertyChanged(nameof(WciExtractText));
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
        NotifyGoalChanged();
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
        // WCI 命中与查询词同属一块工作区：切回来恢复本工作区的列表，别让上一块仓库的文件名
        // 留在这块工作区的面板上（输入框已经是本工作区的词）。
        WciHits.Clear();
        foreach (var hit in s.WciHits) WciHits.Add(hit);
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
        if (runtime is null)
        {
            SetIdleStatus();
            SetTurnUsage(null);
            SessionText = "";
            ActiveSessionTitle = "";
            QueuedMessages = [];
            PlanEntries = [];
            PlanSummary = "";
            Models.Clear();
            ModelText = "";
            RefreshSessionTabs();
            RefreshTrajectory();
            UpdateReplayBanner();
            return;
        }
        // 工作区切换不经过 ActivateSession：圆环和实时门控在这里按目标会话补一次投影。
        _liveUsageGate.ResetForTurn();
        SetTurnUsage(runtime.TurnUsage);
        QueuedMessages = runtime.Queue;
        RefreshQueued();
        PlanEntries = runtime.PlanEntries;
        PlanSummary = runtime.PlanSummary;
        SessionText = string.IsNullOrEmpty(runtime.SessionId) ? runtime.LocalId : runtime.SessionId;
        ActiveSessionTitle = runtime.Title;
        ApplyRuntimeStatus(runtime);
        Models.Clear();
        foreach (var m in runtime.Session.Models)
        {
            var name = m.Name ?? m.ModelId;
            if (!Models.Contains(name)) Models.Add(name);
        }
        if (runtime.ModelName.Length > 0) ModelText = runtime.ModelName;
        _effortId = runtime.EffortId;
        SyncModelMeta();
        // Models.Clear() 会把 ComboBox 的 SelectedItem 双向回写成 null；必须在重填后按目标会话
        // 的当前模型重新落一次，否则切工作区后 MODEL 停在占位文案「模型」。
        EnsureModelSelected();
        // 控件的选区在 ItemsSource Reset 的那一拍被清掉，同一拍再推值会被吞掉（实测切工作区后
        // VM 已是目标模型、ComboBox 仍 index=-1）；排到布局之后清空再落位一次才被接受。
        var restored = runtime;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(restored, _activeSession)) ReplayModelSelection();
        }, DispatcherPriority.Loaded);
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
    /// 建该工作区的运行时（终端 PTY / WCI / worker 池 / workflow / 宿主工具桥 / MCP / 记忆与变更台账）。
    /// 只有真的起 agent、开终端或发服务请求时才走到这里；空工作区切过去只换视图与布局（§九 X1）。
    /// </summary>
    private WorkspaceRuntime BuildRuntime(WorkspaceState state)
    {
        var clock = Stopwatch.StartNew();
        // 运行时归工作区：闭包必须捕获这份状态，后台工作区的服务不能读「当前」工作区的会话。
        var runtime = new WorkspaceRuntime(new WorkspaceRuntimeOptions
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
        });
        state.Runtime = runtime;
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
            if (ReferenceEquals(state, _state)) OnWire(InsWorkerPrefix + id, direction, raw);
        };
        runtime.Workers.Changed += _ =>
        {
            if (ReferenceEquals(state, _state)) Post(RefreshInsChannelsLight);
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
            if (Dispatcher.UIThread.CheckAccess()) Apply();
            else Post(Apply);
        };
        return loop;
    }

    /// <summary>把会话固定成复核目标：快照在会话自己的 UI 线程生成，返工显式投递给它。</summary>
    private ReviewTarget CreateReviewTarget(SessionRuntime runtime) => new(
        runtime.LocalId,
        runtime.TurnSeq,
        () => new ReviewSnapshot(BuildTranscriptMarkdown(runtime), LastUserText(runtime)),
        () => LastUserText(runtime),
        // 复核返工是宿主回合（ChatACP PromptKind=review_loop）：可见消息，不占用户回合号、
        // 不被编排细调采纳，但它必须驱动下一次捕获（FAIL → 返工 → 再送审）。
        text => SendTextAsync(text, target: runtime, revisionEligible: false, reviewChain: true));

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
        if (owner.ReviewLoop is not { } loop || !loop.WantsTurnEnd(runtime.LocalId, turn)) return;
        var snapshot = new ReviewSnapshot(BuildTranscriptMarkdown(runtime), LastUserText(runtime));
        loop.OnTurnEnd(runtime.LocalId, turn, snapshot);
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
        if (workspace.ServicesStarted) return;
        workspace.ServicesStarted = true;
        StartTrace.Mark("services.start.begin");
        try
        {
            (workspace.Runtime ??= BuildRuntime(workspace)).StartDeferredServices();
            // VPN 客户端挂在 VM 上（不随运行时建），自动连接同样等首个 agent。
            workspace.Vpn.StartDeferred();
        }
        catch (Exception ex)
        {
            AddLog("服务启动失败：" + ex.Message, "startup");
        }
        workspace.ServicesReady.TrySetResult();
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
        workspace.ServicesStarted = false;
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

    // ───────────────────────────── 基础状态 ─────────────────────────────

    /// <summary>当前工作区目录（规范化的绝对路径）。切工作区只改这份状态的引用。</summary>
    public string Cwd => _state.Cwd;

    /// <summary>
    /// 当前工作区的显示名（注册表自定义名优先，否则末级目录名）。
    /// 多个工作区末级名相同时补一级父目录，标题档里仍能区分。
    /// </summary>
    public string WorkspaceName
    {
        get
        {
            var name = WorkspaceLauncher.DisplayName(Cwd);
            var folder = Path.GetFileName(Cwd.TrimEnd(Path.DirectorySeparatorChar));
            var duplicates = WorkspaceLauncher.List().Count(entry =>
                string.Equals(Path.GetFileName(entry.Path.TrimEnd(Path.DirectorySeparatorChar)), folder,
                    StringComparison.OrdinalIgnoreCase));
            if (duplicates < 2) return name;
            var parent = Path.GetFileName(Path.GetDirectoryName(Cwd.TrimEnd(Path.DirectorySeparatorChar)));
            return string.IsNullOrEmpty(parent) ? name : parent + "/" + name;
        }
    }

    /// <summary>今日会话标题：由 session/load 或 SessionInfoUpdate 回填。</summary>
    [ObservableProperty]
    private string _activeSessionTitle = "";

    /// <summary>标题档 / 窗口标题：「&lt;工作区&gt; · &lt;会话标题&gt;」，无会话时只给工作区。</summary>
    public string ShellTitle => string.IsNullOrWhiteSpace(ActiveSessionTitle)
        ? WorkspaceName
        : WorkspaceName + " · " + ActiveSessionTitle;

    partial void OnActiveSessionTitleChanged(string value) => OnPropertyChanged(nameof(ShellTitle));

    /// <summary>打开的会话（每个会话一条独立 ACP 连接）；ActiveSession 只切视图。</summary>
    private List<SessionRuntime> _sessionRuntimes => _state.Sessions;

    /// <summary>
    /// 会话标签的固定顺序：本地 id 的字面序（`session-2` 在 `session-10` 前）。
    /// 不按最近使用 / 用户点击重排 —— 点会话只换视图，列表位置不动。
    /// </summary>
    private sealed class SessionLocalIdComparer : IComparer<string>
    {
        public static readonly SessionLocalIdComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            var (prefixX, numberX) = Split(x);
            var (prefixY, numberY) = Split(y);
            var byPrefix = StringComparer.OrdinalIgnoreCase.Compare(prefixX, prefixY);
            if (byPrefix != 0) return byPrefix;
            if (numberX is { } nx && numberY is { } ny)
            {
                var byNumber = nx.CompareTo(ny);
                if (byNumber != 0) return byNumber;
            }
            else if (numberX is not null) return -1;
            else if (numberY is not null) return 1;
            return StringComparer.OrdinalIgnoreCase.Compare(x, y);
        }

        private static (string Prefix, int? Number) Split(string? localId)
        {
            var id = localId ?? "";
            var dash = id.LastIndexOf('-');
            return dash >= 0 && int.TryParse(id[(dash + 1)..], out var number)
                ? (id[..dash], number)
                : (id, null);
        }
    }

    private SessionRuntime? _activeSession
    {
        get => _state.ActiveSession;
        set => _state.ActiveSession = value;
    }

    /// <summary>当前活动会话的 agent 侧 sessionId（无会话 / 未就绪时为空）；L8 持久化用。</summary>
    public string? ActiveSessionId => _activeSession?.SessionId is { Length: > 0 } id ? id : null;

    /// <summary>
    /// 是否有活动会话。中栏页头据此在空态 40 与会话态 76 之间切换，
    /// 并决定 Chat / Trajectory 页签是否出现（dsh 的空会话页头同样只有一行标题）。
    /// </summary>
    public bool HasSession => _activeSession is not null;

    /// <summary>当前会话是否仍在回放历史（探针等待 session/load 收尾用）。</summary>
    public bool IsReplaying => _activeSession?.Replaying == true;

    /// <summary>Apply 期间指向被更新的会话：后台会话的流写进自己的集合。</summary>
    private SessionRuntime? _renderTarget;

    private static readonly ObservableCollection<TranscriptRow> EmptyRows = [];
    private static readonly ObservableCollection<TranscriptRow> EmptyDisplayRows = [];

    /// <summary>上一次归一后的顶层行签名：折叠点击只重扫签名变化的相邻截断 run。</summary>
    private SessionRuntime? _displaySnapshotRuntime;
    private readonly List<TranscriptRow> _displaySnapshotRows = [];
    private readonly List<int> _displaySnapshotSignatures = [];

    /// <summary>探针读数：本次归一算出的变化区间与实际重扫区间（含相邻 run 扩展）。</summary>
    internal (int Lo, int Hi) LastTruncationDirty { get; private set; }
    internal (int Lo, int Hi) LastTruncationSpan { get; private set; }

    /// <summary>当前会话的全量行（绑定的是分页视图 <see cref="DisplayRows"/>）。</summary>
    public ObservableCollection<TranscriptRow> Rows => _activeSession?.Rows ?? EmptyRows;

    /// <summary>写入目标的全量行：Apply 处理后台会话时不能落到当前视图的集合。</summary>
    private ObservableCollection<TranscriptRow> CurrentRows => RenderState?.Rows ?? EmptyRows;

    /// <summary>回放期刷新分片的间隔采样（StartTrace 打开的诊断用；控制层持有，不再在视图模型里）。</summary>

    /// <summary>
    /// 会话流的分页视图：只渲染 <see cref="SessionRuntime.RowWindowStart"/> 之后的尾部，
    /// 更早的内容由「显示更早」按 <see cref="SessionRuntime.HistoryRevealStep"/> 回退
    /// （对标 ChatACP 的 <c>tailWindowRecs</c>）。所有写入仍进 <see cref="Rows"/> 全量集合，
    /// 由集合事件同步到这里。
    /// </summary>
    public ObservableCollection<TranscriptRow> DisplayRows => _activeSession?.DisplayRows ?? EmptyDisplayRows;

    /// <summary>左栏「打开的会话」列表（按工作区各一份，随状态切换）。</summary>
    public ObservableCollection<SessionTabRow> SessionTabs => _state.SessionTabs;

    public bool HasSessionTabs => SessionTabs.Count > 0;

    /// <summary>toast 栈（nx `.toast-host{right:12;bottom:12;gap:6}`）。</summary>
    public ObservableCollection<ToastViewModel> Toasts { get; } = [];

    /// <summary>改动台账的可见集合；空工作区还没有运行时，先用一份空表占位。</summary>
    private static readonly ObservableCollection<ChangeEntry> NoChanges = [];

    public ObservableCollection<ChangeEntry> Changes => _state.Runtime?.Changes.Entries ?? NoChanges;

    public ObservableCollection<CommandItem> Commands { get; } = [];

    public ObservableCollection<CommandItem> PaletteHits { get; } = [];

    /// <summary>
    /// 命令面板的键盘选中项（-1 = 无）。ChatACP 的 slash palette 用 ↑/↓ 移动、Enter/Tab 执行，
    /// 打开时默认落在第一条。
    /// </summary>
    public int PaletteIndex { get; private set; } = -1;

    public ObservableCollection<SessionListItem> Sessions => _state.SessionList;

    /// <summary>
    /// 左栏「工作区 → agent」树：最近使用 + 当前目录 + 已驻留工作区，每行挂该工作区当前启动的 agent。
    /// </summary>
    public ObservableCollection<WorkspaceRow> Workspaces { get; } = [];

    /// <summary>工作区切换请求：宿主把整个窗口切到该目录的运行时（进程内，不开新进程）。</summary>
    public event Action<string>? WorkspaceOpenRequested;

    /// <summary>双击工作区行：在该工作区起一个新 agent（宿主先切过去，再调 <see cref="StartNewAgent"/>）。</summary>
    public event Action<string>? AgentLaunchRequested;

    /// <summary>点开别的工作区的 agent：宿主先切工作区，再按 LocalId 激活。</summary>
    public event Action<string, string>? AgentOpenRequested;

    /// <summary>关闭别的工作区的 agent：宿主先切工作区，再按 LocalId 关闭。</summary>
    public event Action<string, string>? AgentCloseRequested;

    /// <summary>本工作区的 agent 列表变了：宿主据此刷新左栏树（多工作区同屏）。</summary>
    public event Action? AgentsChanged;

    private WorkspaceHost? _host;

    /// <summary>宿主的多工作区注册表；设置后左栏树会把所有驻留工作区的 agent 一起列出来。</summary>
    public WorkspaceHost? Host
    {
        get => _host;
        set
        {
            if (ReferenceEquals(_host, value)) return;
            if (_host is not null) _host.Changed -= OnHostChanged;
            _host = value;
            if (_host is not null)
            {
                _host.StateFactory = CreateWorkspaceState;
                _host.Changed += OnHostChanged;
            }
            LoadWorkspaces();
        }
    }

    private bool _hostSyncQueued;

    /// <summary>
    /// 会话标签变化会走到这里（<c>RefreshSessionTabs</c>）。左栏「工作区 → agent」树与切换帧无关，
    /// 推进到本帧渲染之后再刷；连续变化只排一次。刷新只重算当前标记与各行 agent 列表，
    /// 不回读 <c>coax-workspaces.json</c>（集合真变了时 SyncWorkspaceSelection 自己退回完整刷新）。
    /// </summary>
    private void OnHostChanged()
    {
        if (_hostSyncQueued) return;
        _hostSyncQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _hostSyncQueued = false;
            SyncWorkspaceSelection();
        }, DispatcherPriority.Background);
    }

    /// <summary>宿主侧目录选择器（左栏「添加工作区」用）。</summary>
    public Func<Task<string?>>? WorkspacePicker { get; set; }

    /// <summary>正在重命名的工作区（左栏内联卡片）；null 表示卡片关闭。</summary>
    [ObservableProperty]
    private WorkspaceRow? _renamingWorkspace;

    [ObservableProperty]
    private string _renameWorkspaceName = "";

    public bool HasRenamingWorkspace => RenamingWorkspace is not null;

    partial void OnRenamingWorkspaceChanged(WorkspaceRow? value) =>
        OnPropertyChanged(nameof(HasRenamingWorkspace));

    [RelayCommand]
    private void OpenWorkspace(WorkspaceRow? row)
    {
        if (row is null) return;
        // 目录被删 / 盘符不在：给可见反馈，不再静默返回。
        if (row.IsMissing)
        {
            ReportWorkspaceProblem($"工作区目录不存在：{row.Path}");
            return;
        }
        if (row.IsCurrent) return;
        StartTrace.Mark($"workspace.open {row.Path}");
        WorkspaceLauncher.Remember(row.Path);
        WorkspaceOpenRequested?.Invoke(row.Path);
    }

    /// <summary>工作区入口的可见反馈（路径不存在 / 建立失败）；宿主侧也调它。</summary>
    public void ReportWorkspaceProblem(string message) => AddAction(message, "workspace", message);

    /// <summary>Ctrl+Shift+] / Ctrl+Shift+[：按最近使用顺序在未缺失的工作区之间循环。</summary>
    [RelayCommand]
    private void NextWorkspace() => CycleWorkspace(1);

    [RelayCommand]
    private void PreviousWorkspace() => CycleWorkspace(-1);

    private void CycleWorkspace(int delta)
    {
        var rows = Workspaces.Where(w => !w.IsMissing).ToList();
        if (rows.Count < 2) return;
        var index = rows.FindIndex(w => w.IsCurrent);
        if (index < 0) index = 0;
        OpenWorkspace(rows[(index + delta + rows.Count) % rows.Count]);
    }

    [RelayCommand]
    private async Task AddWorkspaceAsync()
    {
        if (WorkspacePicker is null) return;
        var path = await WorkspacePicker().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path)) return;
        WorkspaceLauncher.Remember(path);
        WorkspaceOpenRequested?.Invoke(path);
    }

    [RelayCommand]
    private void RenameWorkspace(WorkspaceRow? row)
    {
        if (row is null) return;
        RenameWorkspaceName = row.DisplayName;
        RenamingWorkspace = row;
    }

    [RelayCommand]
    private void CancelRenameWorkspace()
    {
        RenamingWorkspace = null;
        RenameWorkspaceName = "";
    }

    [RelayCommand]
    private void ConfirmRenameWorkspace()
    {
        if (RenamingWorkspace is not { } row) return;
        WorkspaceLauncher.Rename(row.Path, RenameWorkspaceName);
        RenamingWorkspace = null;
        RenameWorkspaceName = "";
        LoadWorkspaces();
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(ShellTitle));
    }

    /// <summary>只删注册项、不动磁盘目录；移除当前工作区时先切到邻居。</summary>
    [RelayCommand]
    private void RemoveWorkspace(WorkspaceRow? row)
    {
        if (row is null) return;
        var fallback = Workspaces.FirstOrDefault(w => !w.IsMissing && w.Path != row.Path);
        WorkspaceLauncher.Forget(row.Path);
        if (row.IsCurrent)
        {
            WorkspaceOpenRequested?.Invoke(fallback?.Path ?? DefaultCwd());
        }
        LoadWorkspaces();
    }

    [RelayCommand]
    private void RefreshWorkspaces() => LoadWorkspaces();

    /// <summary>
    /// 宿主切回某个驻留工作区时调用：只刷新「当前工作区」标记与各行的 agent 列表。
    /// 切换是热路径，这里不回读 <c>coax-workspaces.json</c>；集合真变了（外部改文件、
    /// 新驻留工作区不在表里）才退回完整刷新。
    /// </summary>
    public void SyncWorkspaceSelection()
    {
        var current = WorkspaceLauncher.Normalize(Cwd);
        if (Host is not null)
        {
            foreach (var path in Host.Residents.Keys)
            {
                if (!Workspaces.Any(row => string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    LoadWorkspaces();
                    return;
                }
            }
        }
        foreach (var row in Workspaces)
        {
            row.IsCurrent = current is not null &&
                            string.Equals(row.Path, current, StringComparison.OrdinalIgnoreCase);
            if (Host is not null && Host.Residents.TryGetValue(row.Path, out var resident))
                row.SetAgents(resident.SessionTabs);
        }
        OnPropertyChanged(nameof(HasAnyAgents));
    }

    private void LoadWorkspaces()
    {
        var current = WorkspaceLauncher.Normalize(Cwd);
        var paths = new List<string>();
        if (current is not null) paths.Add(current);
        paths.AddRange(WorkspaceLauncher.List().Select(entry => entry.Path));
        // 已驻留但不在「最近工作区」里的目录也要出现，否则切过去以后列表会丢掉它。
        if (Host is not null) paths.AddRange(Host.Residents.Keys);

        // 行序只按显示名字母序（同名回退到路径）：打开 / 切换工作区、点击会话都不挪动任何一行。
        var present = paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(WorkspaceLauncher.DisplayName, WorkspaceLauncher.NameComparer)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 就地合并（不清空集合）：agent 每次增删 / 状态变化都会走到这里，整棵树重建会丢
        // 左栏的滚动位置，也会让双击的第二次按下落到新控件上。这里只更新现有行的标记、
        // agent 列表与行位次，行对象本身留在原处。
        for (var i = Workspaces.Count - 1; i >= 0; i--)
        {
            if (!present.Contains(Workspaces[i].Path, StringComparer.OrdinalIgnoreCase))
                Workspaces.RemoveAt(i);
        }
        for (var i = 0; i < present.Count; i++)
        {
            var path = present[i];
            var row = Workspaces.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                row = new WorkspaceRow(path, WorkspaceLauncher.DisplayName(path), false);
                Workspaces.Insert(Math.Min(i, Workspaces.Count), row);
            }
            var at = Workspaces.IndexOf(row);
            if (at != i) Workspaces.Move(at, i);
            row.DisplayName = WorkspaceLauncher.DisplayName(path);
            row.IsMissing = !Directory.Exists(path);
            row.IsCurrent = string.Equals(path, current, StringComparison.OrdinalIgnoreCase);
            // 驻留工作区把它的会话标签原样搬过来；未驻留（还没切过去）的工作区是空行，
            // 双击才起 agent。
            if (Host is not null && Host.Residents.TryGetValue(path, out var resident))
                row.SetAgents(resident.SessionTabs);
            else
                row.SetAgents(Array.Empty<SessionTabRow>());
        }
        OnPropertyChanged(nameof(HasAnyAgents));
    }


    /// <summary>树里是否有任何工作区起了 agent（空态提示用）。</summary>
    public bool HasAnyAgents => Workspaces.Any(w => w.HasAgents);

    /// <summary>双击工作区行：在该工作区起一个新 agent；宿主负责先切过去。</summary>
    [RelayCommand]
    private void LaunchAgent(WorkspaceRow? row)
    {
        if (row is null) return;
        if (row.IsMissing)
        {
            ReportWorkspaceProblem($"工作区目录不存在：{row.Path}");
            return;
        }
        WorkspaceLauncher.Remember(row.Path);
        StartTrace.Mark($"agent.launch {row.Path}");
        AgentLaunchRequested?.Invoke(row.Path);
    }

    /// <summary>起一个新 agent（新会话）。宿主在切到目标工作区之后调用。</summary>
    public void StartNewAgent() { StartTrace.Mark("session.start.new-agent"); _ = CreateSessionAsync(null); }

    /// <summary>点开某个 agent（会话）：同工作区直接换视图，别的工作区交给宿主切过去再激活。</summary>
    [RelayCommand]
    private void OpenAgent(SessionTabRow? agent)
    {
        if (agent is null) return;
        StartTrace.Mark($"agent.open {agent.LocalId} ws={agent.WorkspacePath}");
        if (string.IsNullOrEmpty(agent.WorkspacePath)
            || string.Equals(agent.WorkspacePath, Cwd, StringComparison.OrdinalIgnoreCase))
        {
            ActivateAgent(agent.LocalId);
            return;
        }
        AgentOpenRequested?.Invoke(agent.WorkspacePath, agent.LocalId);
    }

    /// <summary>关闭某个 agent：同工作区直接关；别的工作区的交给宿主切过去再关。</summary>
    [RelayCommand]
    private void CloseAgent(SessionTabRow? agent)
    {
        if (agent is null) return;
        if (string.IsNullOrEmpty(agent.WorkspacePath)
            || string.Equals(agent.WorkspacePath, Cwd, StringComparison.OrdinalIgnoreCase))
        {
            _ = CloseAgentAsync(agent.LocalId);
            return;
        }
        AgentCloseRequested?.Invoke(agent.WorkspacePath, agent.LocalId);
    }

    /// <summary>按 LocalId 激活 agent（宿主跨工作区打开时用）。</summary>
    public void ActivateAgent(string localId)
    {
        var runtime = _sessionRuntimes.FirstOrDefault(r =>
            string.Equals(r.LocalId, localId, StringComparison.Ordinal));
        if (runtime is not null) ActivateSession(runtime);
    }

    /// <summary>按 LocalId 关闭 agent（宿主跨工作区关闭时用）。</summary>
    public Task CloseAgentAsync(string localId)
    {
        var row = SessionTabs.FirstOrDefault(t => string.Equals(t.LocalId, localId, StringComparison.Ordinal));
        return row is null ? Task.CompletedTask : CloseSessionTabAsync(row);
    }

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

    /// <summary>可选主题包（进程级对象上的集合，切工作区不重建）。</summary>
    public ObservableCollection<string> ThemePacks => Theme.ThemePacks;

    public ObservableCollection<string> Models { get; } = [];

    /// <summary>页头 AGENT 下拉的候选：`~/.chatacp/agents.json` 的 `agents` 段（+ 本地覆盖项）。</summary>
    public ObservableCollection<AgentPreset> AgentOptions { get; } = [];

    /// <summary>
    /// 当前模型的推理强度可选项（显示用标签，对应 ACP <c>reasoning_effort</c> 的字符串 id）。
    /// 模型不声明 <c>supportsReasoningEffort</c> 时为空，composer 上整组控件隐藏。
    /// </summary>
    public ObservableCollection<string> ReasoningEfforts { get; } = [];

    public ObservableCollection<DiffLine> DiffLines { get; } = [];

    /// <summary>hunk 级视图：每块可单独接受 / 取消接受 / 还原（审核标记，不改 Git index）。</summary>
    public ObservableCollection<HunkRow> DiffHunks { get; } = [];

    public bool HasDiffHunks => DiffHunks.Count > 0;

    /// <summary>
    /// Diff 展示被截断时的说明（超大 diff 只渲染前 N 行：不虚拟化的行控件会在几万行时把 UI 线程卡死）。
    /// 空串表示完整展示。
    /// </summary>
    [ObservableProperty]
    private string _diffDisplayNote = "";

    public bool HasDiffDisplayNote => DiffDisplayNote.Length > 0;

    partial void OnDiffDisplayNoteChanged(string value) => OnPropertyChanged(nameof(HasDiffDisplayNote));

    /// <summary>Diff 面板单次渲染的行数上限（hunk 视图按整行累计）。</summary>
    private const int MaxDiffDisplayLines = 3000;

    public ObservableCollection<ToolSection> SettingsFacts { get; } = [];

    // ── 三栏布局：左导航 rail · 右侧 SidePane（资源管理器 + 文件查看器）· 底部终端 ──
    public FileTreeViewModel FileTree
    {
        get { WireFileTree(_state); return _state.FileTree; }
    }

    public FileViewerViewModel FileViewer
    {
        get { WireFileViewer(_state); return _state.FileViewer; }
    }

    /// <summary>源代码管理页（git 变更列表）；每个工作区一份，根目录随工作区走。</summary>
    public SourceControlViewModel SourceControl
    {
        get { WireSourceControl(_state); return _state.SourceControl; }
    }

    /// <summary>
    /// 当前终端页签的视图模型。终端是唯一可多实例的右栏 kind，每个页签一份独立 PTY；
    /// 未选中任何终端页签时回落到工作区自带的那个（详情见 <see cref="TerminalTabs"/>）。
    /// </summary>
    public TerminalViewModel Terminal =>
        _terminals.FirstOrDefault(t => t.Id == _activeTerminalId)?.Terminal ?? Runtime.Terminal;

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
    /// <summary>左侧栏是否收起为 56 图标 rail（由宿主同步列宽）。</summary>
    [ObservableProperty]
    private bool _sidebarCollapsed;

    /// <summary>
    /// 实际生效的折叠态（宿主在 <c>ApplyLayoutColumns</c> 里写）：窄窗自动收起时
    /// <see cref="SidebarCollapsed"/> 仍是用户的展开偏好，rail 与内容区的切换要跟这一位走。
    /// </summary>
    [ObservableProperty]
    private bool _sidebarRailShown;

    [RelayCommand]
    private void ToggleSidebar() => SidebarCollapsed = !SidebarCollapsed;

    /// <summary>收起 / 展开 details 列（Ctrl+Alt+B）；展开时回到上一个页签。</summary>
    [RelayCommand]
    private void ToggleDetails() => DetailsOpen = !DetailsOpen;

    /// <summary>
    /// 右侧 details 是一组可切换的页签（工作台 / 文件 / 终端 / 检查器）：切 tab 只换可见面板，
    /// 其余面板保持挂载（终端 PTY、文件页签、检查器时间线都不重建）。关闭 details 时宽度归零、
    /// 子树仍留在树上，再打开时恢复到上一个 tab。
    /// </summary>
    [ObservableProperty]
    private bool _detailsOpen;

    /// <summary>右栏最大化：临时占满主区，center 收成 0 宽（右栏页签条仍可点回）。</summary>
    [ObservableProperty]
    private bool _detailsMaximized;

    [RelayCommand]
    private void ToggleDetailsMaximized()
    {
        if (!DetailsOpen) return;
        DetailsMaximized = !DetailsMaximized;
    }

    /// <summary>details 的活动页签：0 工作台 / 1 文件 / 2 终端 / 3 检查器。</summary>
    [ObservableProperty]
    private int _detailsTab = 1;

    /// <summary>
    /// 「新建页签」入口页：与页签全关时的空态是同一份按钮组。
    /// 打开时压住所有面板（页签条保持原样），选一个面板后自动收起。
    /// </summary>
    [ObservableProperty]
    private bool _detailsPickerOpen;

    public bool ShowDetailsEmpty => !HasAnyDetailsTab || DetailsPickerOpen;

    public bool ShowWorkbenchPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == 0 && WorkbenchTabOpen;

    public bool ShowFilesPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == 1 && FilesTabOpen;

    public bool ShowTerminalPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == 2 && HasTerminalTab;

    public bool ShowInspectorPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == 3 && InspectorTabOpen;

    public bool ShowSourceControlPanel =>
        DetailsOpen && !DetailsPickerOpen && DetailsTab == SourceControlTabIndex && SourceControlTabOpen;

    public bool ShowAgentRunsPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == AgentRunsTabIndex && AgentRunsTabOpen;

    /// <summary>
    /// 源代码管理页在 DetailsTab 序列里的下标（0 工作台 / 1 文件 / 2 终端 / 3 检查器 / 4 Agent 运行 / 5 源代码管理）。
    /// 枚举 <see cref="DetailsTabKind"/> 的 SourceControl 取同一个编号。
    /// </summary>
    public const int SourceControlTabIndex = 5;

    /// <summary>
    /// agent 运行记录页在 DetailsTab 序列里的下标（0 工作台 / 1 文件 / 2 终端 / 3 检查器）。
    /// 枚举 <see cref="DetailsTabKind"/> 只声明到检查器；运行记录页复用同一个 int 空间，落盘仍是普通 int。
    /// </summary>
    public const int AgentRunsTabIndex = 4;

    private static readonly DetailsTabKind AgentRunsTabKind = (DetailsTabKind)AgentRunsTabIndex;

    // 单例 kind 的「页签还在条上」：关闭只收页签，面板实例与状态保持挂载（见 §2.5）。
    [ObservableProperty]
    private bool _workbenchTabOpen = true;
    [ObservableProperty]
    private bool _filesTabOpen = true;

    [ObservableProperty]
    private bool _inspectorTabOpen;

    /// <summary>源代码管理页是否在条上（与文件 / 检查器同级的单例页面）；从 + 入口或页头 chip 打开。</summary>
    [ObservableProperty]
    private bool _sourceControlTabOpen;

    /// <summary>
    /// agent 运行记录页是否在条上：与文件 / 检查器 / 工作台同级的单例页面。
    /// 默认不占条位，从页头 chip、入口页或面板菜单打开，× 收起后仍可再次打开。
    /// </summary>
    [ObservableProperty]
    private bool _agentRunsTabOpen;

    partial void OnWorkbenchTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnFilesTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnInspectorTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnSourceControlTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnAgentRunsTabOpenChanged(bool value) => RefreshDetailsTabs();

    // ── 终端：唯一可多实例的 kind（每条页签一份独立 PTY） ──
    private List<TerminalTabRow> _terminals => _state.Terminals;
    private string _activeTerminalId
    {
        get => _state.ActiveTerminalId;
        set => _state.ActiveTerminalId = value;
    }
    private int _terminalSeq
    {
        get => _state.TerminalSeq;
        set => _state.TerminalSeq = value;
    }
    /// <summary>页签条是否已经从布局清单恢复过（每个工作区只恢复一次，之后以用户操作为准）。</summary>
    private bool _paneStateApplied
    {
        get => _state.PaneStateApplied;
        set => _state.PaneStateApplied = value;
    }

    /// <summary>打开的终端页签（按打开顺序）；关闭时先停掉该页签的 PTY 再移出。</summary>
    public IReadOnlyList<TerminalTabRow> Terminals => _terminals;

    /// <summary>当前选中的终端页签 id；没有终端页签时为空。</summary>
    public string ActiveTerminalId => _activeTerminalId;

    public bool HasTerminalTab => _terminals.Count > 0;

    /// <summary>
    /// details 页签条的数据源（顺序：工作台 → 文件 → 终端 × N → 检查器）。集合就地增删、
    /// 页签对象可观察，切换只改 <see cref="DetailsTabRow.IsActive"/>，页签条不整条重建。
    /// </summary>
    public ObservableCollection<DetailsTabRow> DetailsTabs
    {
        get => _detailsTabs;
        private set => SetProperty(ref _detailsTabs, value);
    }
    private ObservableCollection<DetailsTabRow> _detailsTabs = [];

    /// <summary>右栏里还有任何页签（空态按钮组的反面）。</summary>
    public bool HasAnyDetailsTab =>
        WorkbenchTabOpen || FilesTabOpen || HasTerminalTab || InspectorTabOpen
        || SourceControlTabOpen || AgentRunsTabOpen;

    /// <summary>页签条上的 kind（0..3）当前是否在条上；终端按「有没有终端页签」判定。</summary>
    public bool IsPaneTabOpen(int kind) => kind switch
    {
        0 => WorkbenchTabOpen,
        1 => FilesTabOpen,
        2 => HasTerminalTab,
        3 => InspectorTabOpen,
        4 => AgentRunsTabOpen,
        SourceControlTabIndex => SourceControlTabOpen,
        _ => false,
    };

    private void SetPaneTabOpen(int kind, bool open)
    {
        switch (kind)
        {
            case 0: WorkbenchTabOpen = open; break;
            case 1: FilesTabOpen = open; break;
            case 3: InspectorTabOpen = open; break;
            case 4: AgentRunsTabOpen = open; break;
            case SourceControlTabIndex: SourceControlTabOpen = open; break;
            case 2:
                // 终端没有单一开关：收起这个 kind 等于关掉本工作区的全部终端页签。
                if (!open) CloseAllTerminalTabs();
                break;
            default: return;
        }
        RefreshDetailsTabs();
        NotifyMainPanels();
    }

    /// <summary>新建一条终端页签并聚焦（终端是唯一可多实例的 kind）。</summary>
    [RelayCommand]
    private void NewTerminalTab()
    {
        var row = CreateTerminalTab();
        DetailsPickerOpen = false;
        DetailsTab = 2;
        DetailsOpen = true;
        TerminalOpen = true;
        row.Terminal.EnsureStarted();
    }

    /// <summary>按 profile 新建终端（页签条菜单 / 空态入口 / 右键菜单共用）。</summary>
    [RelayCommand]
    private void NewTerminalTabWithProfile(string? profileId)
    {
        var row = CreateTerminalTab(null, ProfileCatalog.Find(profileId));
        DetailsPickerOpen = false;
        DetailsTab = 2;
        DetailsOpen = true;
        TerminalOpen = true;
        row.Terminal.EnsureStarted();
    }

    /// <summary>可选 profile（探测 + coax-terminal.json 配置）。首次访问才探测本机 shell。</summary>
    public IReadOnlyList<TerminalProfileConfig> TerminalProfileChoices => ProfileCatalog.All;

    public string DefaultTerminalProfileName => ProfileCatalog.Default?.Name ?? "默认";

    private TerminalTabRow CreateTerminalTab(string? title = null, TerminalProfileConfig? profile = null,
        IReadOnlyList<string>? restoreLines = null, string? tabId = null, string? tabColor = null,
        string? tabIcon = null)
    {
        _terminalSeq++;
        var name = string.IsNullOrWhiteSpace(title) ? "终端 " + _terminalSeq : title.Trim();
        var picked = profile ?? ProfileCatalog.Default;
        var id = string.IsNullOrWhiteSpace(tabId) ? "term-" + _terminalSeq : tabId.Trim();
        // 存档 id 形如 term-N：序号继续往后取，避免新页签撞上恢复出来的 id。
        if (id.StartsWith("term-", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan(5), out var storedSeq) && storedSeq > _terminalSeq) _terminalSeq = storedSeq;
        // 新页签按现有终端的字符网格起 PTY：右侧栏宽度相同，OpenConsole 的 --width/--height
        // 与面板一致，不必等第一次排版后再 resize。
        var gridHint = Terminal?.ControlGridHint;
        var row = new TerminalTabRow
        {
            Id = id,
            // 标题按布局清单恢复，编号不再从 1 重数；没有存档时仍用「终端 N」。
            Title = name,
            InitialTitle = name,
            Color = tabColor ?? "",
            IconKey = tabIcon ?? "",
            Terminal = new TerminalViewModel(Cwd, action => Post(action), ShellIntegrationEnabled, picked)
            {
                ControlGridHint = gridHint,
            },
        };
        // 文本恢复（R6）：按页签位置回填上一次的滚动区文本，PTY 仍等可见时再起。
        if (restoreLines is { Count: > 0 }) row.Terminal.RestoreOutput(restoreLines);
        _terminals.Add(row);
        _activeTerminalId = row.Id;
        // 页签标题跟 shell 走：OSC 0/2 的窗口标题 / 前景命令 / cwd 变化 → 页签文字（VS Code 同义）。
        row.Terminal.TitleInputChanged += () => Post(() => RefreshTerminalTabTitle(row));
        // 终端输出里的 path:line 链接：交给宿主打开到文件查看器（与正文文件引用同一条链）。
        row.Terminal.FileReferenceRequested += reference => Post(() => TerminalFileRefRequested?.Invoke(reference));
        // 失败命令 Quick Fix（R3/R8.3）：命令 + 输出作为上下文进会话输入框，由用户决定发送。
        row.Terminal.QuickFixRequested += context => Post(() => AppendToComposer(context));
        OnPropertyChanged(nameof(Terminals));
        OnPropertyChanged(nameof(ActiveTerminalId));
        OnPropertyChanged(nameof(Terminal));
        RefreshDetailsTabs();
        return row;
    }

    /// <summary>终端行内文件链接（<c>path:line[:col]</c>）：宿主解析并打开。</summary>
    public event Action<string>? TerminalFileRefRequested;

    /// <summary>
    /// 把终端 Quick Fix 的上下文追加到会话输入框（保留已有草稿；空草稿时不加分隔）。
    /// 只改草稿不改会话内容：送到 agent 之前仍由用户确认。
    /// </summary>
    public void AppendToComposer(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var head = InputText ?? "";
        InputText = head.Length == 0 ? text : head.TrimEnd() + "\n\n" + text;
    }

    /// <summary>
    /// 终端页签标题：优先 shell 的窗口标题（OSC 0/2），其次前景命令，再次工作目录名；
    /// 只在文字真的变了才重建页签条（标题随提示符刷新时不该每拍重排一次条）。
    /// </summary>
    private void RefreshTerminalTabTitle(TerminalTabRow row)
    {
        if (row.UserTitled) return;
        var title = row.Terminal.ScreenTitle;
        if (string.IsNullOrWhiteSpace(title)) title = row.Terminal.ForegroundCommand;
        if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileName(row.Terminal.WorkingDirectory);
        if (string.IsNullOrWhiteSpace(title)) return;
        title = title.Trim();
        // shell 常把可执行文件全路径当标题：页签只留文件名（pwsh、node …），与 VS Code 的观感一致。
        if (title.Contains('\\') || title.Contains('/')) title = Path.GetFileName(title);
        if (title.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) title = title[..^4];
        if (string.IsNullOrWhiteSpace(title)) return;
        if (title.Length > 40) title = title[..39] + "…";
        if (string.Equals(row.Title, title, StringComparison.Ordinal)) return;
        row.Title = title;
        RefreshDetailsTabs();
    }

    /// <summary>关闭一条终端页签：结束该 PTY；关的是当前页签时切到剩下的页签。</summary>
    [RelayCommand]
    private void CloseTerminalTab(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        var row = _terminals.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        // 注入 shell 集成时按 §9.3-11 用 ShellState == Running 判断：命令结束回到提示符就不再确认。
        // 没有注入的页签 ShellState 不会变化，退回「终端进程还活着」这一层判断，确认不被关掉。
        var busy = row.Terminal.ShellBusy;
        if (TerminalSettings.CloseConfirm &&
            (busy || (row.Terminal.Running && !row.Terminal.ShellIntegrationOn)))
        {
            PendingCloseTerminalId = row.Id;
            PendingCloseTerminalText = busy
                ? $"「{row.Title}」有命令正在运行，关闭会结束该终端进程（pid {row.Terminal.ChildPid}）。"
                : $"「{row.Title}」仍在运行，关闭会结束该终端进程（pid {row.Terminal.ChildPid}）。";
            return;
        }
        ForceCloseTerminalTab(row);
    }

    [ObservableProperty]
    private string _pendingCloseTerminalId = "";

    [ObservableProperty]
    private string _pendingCloseTerminalText = "";

    public bool HasPendingCloseTerminal => PendingCloseTerminalId.Length > 0;

    partial void OnPendingCloseTerminalIdChanged(string value) =>
        OnPropertyChanged(nameof(HasPendingCloseTerminal));

    /// <summary>确认关闭：按待确认 id 真关。</summary>
    [RelayCommand]
    private void ConfirmCloseTerminal()
    {
        var id = PendingCloseTerminalId;
        PendingCloseTerminalId = "";
        PendingCloseTerminalText = "";
        if (id.Length == 0) return;
        var row = _terminals.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is not null) ForceCloseTerminalTab(row);
    }

    [RelayCommand]
    private void CancelCloseTerminal()
    {
        PendingCloseTerminalId = "";
        PendingCloseTerminalText = "";
    }

    /// <summary>重命名终端页签（R1）：写 InitialTitle 并标记用户改名，shell 标题不再覆盖。</summary>
    public void RenameTerminalTab(string? id, string title)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(title)) return;
        var row = _terminals.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        var name = title.Trim();
        if (name.Length > 40) name = name[..39] + "…";
        row.InitialTitle = name;
        row.UserTitled = true;
        row.Title = name;
        RefreshDetailsTabs();
    }

    /// <summary>页签颜色（R1）：<c>#RRGGBB</c>；空串恢复主题色。</summary>
    public void SetTerminalTabColor(string? id, string color)
    {
        if (string.IsNullOrEmpty(id)) return;
        var row = _terminals.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        var value = color.Trim();
        row.Color = value.Length == 7 && value[0] == '#' && value[1..].All(Uri.IsHexDigit) ? value : "";
        RefreshDetailsTabs();
    }

    /// <summary>页签图标（R1）：资源键形如 <c>IconTerminal</c>；空串恢复默认终端图标。</summary>
    public void SetTerminalTabIcon(string? id, string iconKey)
    {
        if (string.IsNullOrEmpty(id)) return;
        var row = _terminals.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        var value = iconKey.Trim();
        row.IconKey = value.StartsWith("Icon", StringComparison.Ordinal) && value.Length <= 32 ? value : "";
        RefreshDetailsTabs();
    }

    /// <summary>页签色（null = 用主题色）。只接受 <c>#RRGGBB</c>。</summary>
    private static IBrush? ParseAccent(string color)
    {
        if (color.Length != 7 || color[0] != '#' || !color[1..].All(Uri.IsHexDigit)) return null;
        return new SolidColorBrush(Avalonia.Media.Color.Parse(color));
    }

    /// <summary>拖拽排序（R1）：把终端页签移动到目标下标（只动终端这一组，其余 kind 的位置不变）。</summary>
    public void MoveTerminalTab(string? id, int targetIndex)
    {
        if (string.IsNullOrEmpty(id)) return;
        var row = _terminals.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        var from = _terminals.IndexOf(row);
        var to = Math.Clamp(targetIndex, 0, _terminals.Count - 1);
        if (from == to) return;
        _terminals.RemoveAt(from);
        _terminals.Insert(to, row);
        OnPropertyChanged(nameof(Terminals));
        RefreshDetailsTabs();
    }

    private void ForceCloseTerminalTab(TerminalTabRow row)
    {
        var index = _terminals.IndexOf(row);
        _terminals.Remove(row);
        row.Terminal.Shutdown();
        if (string.Equals(_activeTerminalId, row.Id, StringComparison.Ordinal))
        {
            // 关掉活动页签后接住原位：优先右边一条，没有就左边一条（条上顺序与视觉一致）。
            var next = _terminals.Count == 0
                ? null
                : _terminals[Math.Clamp(index, 0, _terminals.Count - 1)];
            _activeTerminalId = next?.Id ?? "";
        }
        OnPropertyChanged(nameof(Terminals));
        OnPropertyChanged(nameof(ActiveTerminalId));
        OnPropertyChanged(nameof(Terminal));
        if (DetailsTab == 2)
        {
            if (_terminals.FirstOrDefault(t => string.Equals(t.Id, _activeTerminalId, StringComparison.Ordinal))
                is { } next) next.Terminal.EnsureStarted();
            else FocusNextOpenTab(2);
        }
        RefreshDetailsTabs();
    }

    private void CloseAllTerminalTabs()
    {
        if (_terminals.Count == 0) return;
        foreach (var row in _terminals) row.Terminal.Shutdown();
        _terminals.Clear();
        _activeTerminalId = "";
        OnPropertyChanged(nameof(Terminals));
        OnPropertyChanged(nameof(ActiveTerminalId));
        OnPropertyChanged(nameof(Terminal));
    }

    /// <summary>
    /// 存档终端文本（R6）：退出 / 切走工作区时调用。按页签位置记最后 200 行，
    /// 下次启动由 <see cref="CreateTerminalTab"/> 回填到滚动区。
    /// </summary>
    public void CaptureTerminalRestore()
    {
        var tabs = new List<(string?, string, IReadOnlyList<string>)>(_terminals.Count);
        foreach (var row in _terminals)
            tabs.Add((row.Id, row.InitialTitle, row.Terminal.SnapshotText(TerminalRestoreStore.MaxLines)));
        TerminalRestoreStore.Save(Cwd, tabs);
    }

    // ── agent 终端条带（P1/P2：宿主 run_terminal + ACP terminal_* 的统一投影） ──

    /// <summary>跨工作区跳转到某条运行记录（宿主负责先切工作区，再调 <see cref="FocusAgentTerminals"/>）。</summary>
    public event Action<string, string?>? AgentTerminalFocusRequested;

    /// <summary>条目输出抽屉刚展开：宿主据此把抽屉滚到底（逐条滚动条不在窗口 namescope 里）。</summary>
    public event Action<AgentTerminalEntry>? AgentTerminalDrawerOpened;

    public ObservableCollection<AgentTerminalEntry> AgentTerminalRuns => AgentTerminals.Entries;

    public int AgentTerminalRunningCount => AgentTerminals.RunningCount;

    public bool HasAgentTerminals => AgentTerminals.Count > 0;

    /// <summary>页头 chip 的可见性（只在有运行项时出现）。</summary>
    public bool AgentTerminalsRunning => AgentTerminalRunningCount > 0;

    /// <summary>收起态的摘要：运行数 + 最近一条命令；无运行项时退化成记录数。</summary>
    public string AgentTerminalSummary
    {
        get
        {
            var running = AgentTerminalRunningCount;
            var latest = AgentTerminals.Entries.FirstOrDefault();
            if (running > 0)
                return latest is null
                    ? $"{running} 个 agent 命令运行中"
                    : $"{running} 个 agent 命令运行中 · 最近 {latest.EntryName}";
            return $"agent 运行记录（{AgentTerminals.Count}）";
        }
    }

    private void OnAgentTerminalsChanged()
    {
        OnPropertyChanged(nameof(AgentTerminalRunningCount));
        OnPropertyChanged(nameof(HasAgentTerminals));
        OnPropertyChanged(nameof(AgentTerminalsRunning));
        OnPropertyChanged(nameof(AgentTerminalSummary));
        // 页签条上的运行点只写一次布尔值：逐行输出不触发页签集合重建。
        var busy = AgentTerminalRunningCount > 0;
        foreach (var row in DetailsTabs)
        {
            if (row.Kind != AgentRunsTabKind) continue;
            if (row.IsBusy != busy) row.IsBusy = busy;
            break;
        }
        UpdateAgentRunTicker();
        RefreshAgentRunPage();
    }

    /// <summary>页头 chip：定位最近一条运行记录（后台工作区先切过去）。</summary>
    [RelayCommand]
    private void OpenAgentTerminals()
    {
        var entry = AgentTerminals.Entries.FirstOrDefault(e => e.IsRunning)
                    ?? AgentTerminals.Entries.FirstOrDefault();
        if (entry?.WorkspaceId is { Length: > 0 } workspaceId &&
            !string.Equals(workspaceId, _workspaceId, StringComparison.Ordinal))
        {
            var path = Host?.Residents.Values
                .FirstOrDefault(s => string.Equals(s.WorkspaceId, workspaceId, StringComparison.Ordinal))?.Cwd;
            if (path is not null)
            {
                AgentTerminalFocusRequested?.Invoke(path, entry.Id);
                return;
            }
        }
        FocusAgentTerminals(entry?.Id);
    }

    /// <summary>
    /// 切到右栏的 agent 运行记录页；<paramref name="entryId"/> 非空时同时展开该条输出。
    /// 页面是单例，用户终端仍留在各自的终端页签里，两者互不占用。
    /// </summary>
    public void FocusAgentTerminals(string? entryId)
    {
        AgentTerminalEntry? target = null;
        if (entryId is not null)
        {
            target = AgentTerminals.Entries.FirstOrDefault(e =>
                string.Equals(e.Id, entryId, StringComparison.Ordinal));
            if (target is not null) target.IsExpanded = true;
        }
        DetailsPickerOpen = false;
        DetailsOpen = true;
        AgentRunsTabOpen = true;
        DetailsTab = AgentRunsTabIndex;
        // 这一页只承载 agent 记录；用户终端页签不受影响，也不因为跳转被打开。
        RefreshDetailsTabs();
        OnPropertyChanged(nameof(AgentTerminalSummary));
        // 抽屉在页面模板里：等页面真的切过去再让宿主滚到底（宿主内部用 Background 档找滚动条）。
        if (target is not null) AgentTerminalDrawerOpened?.Invoke(target);
    }

    /// <summary>当前会话 + 注册表 → 页面快照；条目顺序与注册表一致（新到旧）。</summary>
    private AgentRunSessionSnapshot BuildAgentRunSnapshot()
    {
        var runtime = _activeSession;
        var entries = AgentTerminals.Entries;
        var turns = new List<AgentRunTurnSnapshot>(entries.Count);
        foreach (var entry in entries)
        {
            turns.Add(new AgentRunTurnSnapshot
            {
                Id = entry.Id,
                Title = entry.EntryName,
                Detail = entry.Command,
                OriginLabel = entry.OriginLabel,
                WorkspaceLabel = entry.WorkspaceLabel,
                State = entry.State switch
                {
                    AgentTerminalState.Running => AgentRunTurnState.Running,
                    AgentTerminalState.Killed => AgentRunTurnState.Aborted,
                    AgentTerminalState.TimedOut => AgentRunTurnState.TimedOut,
                    AgentTerminalState.Exited => entry.IsOk ? AgentRunTurnState.Ok : AgentRunTurnState.Failed,
                    _ => AgentRunTurnState.Failed,
                },
                ExitCode = entry.ExitCode,
                StopRequested = entry.StopRequested,
                StartedAt = entry.StartedAt,
                Elapsed = entry.Elapsed,
                OutputTail = entry.OutputTail,
                // 抽屉文本交给页面按 OutputTail 现算并按引用缓存：每秒投影 200 条时不重复洗 ANSI。
                DrawerText = null,
                OutputBytes = entry.OutputBytes,
                IsExpanded = entry.IsExpanded,
                CanStop = entry.CanStop,
            });
        }

        return new AgentRunSessionSnapshot
        {
            SessionId = runtime?.SessionId ?? ActiveSessionId ?? "",
            Title = runtime?.Title ?? ActiveSessionTitle,
            AgentName = runtime?.AgentName ?? "",
            ModelName = runtime?.ModelName ?? "",
            StatusText = runtime?.StatusText ?? "",
            StatusState = runtime?.StatusState ?? "ready",
            TurnSeq = runtime?.TurnSeq ?? 0,
            Busy = runtime?.Busy ?? IsBusy,
            AutoContinues = runtime is { AutoContinues: > 0 },
            UsageText = runtime?.UsageText ?? "",
            Turns = turns,
        };
    }

    /// <summary>页面上的「展开输出」：切条目抽屉后重新投影（行按 id 复用，集合不动）。</summary>
    private void ToggleAgentRunOutput(string turnId)
    {
        var entry = AgentTerminals.Entries.FirstOrDefault(e =>
            string.Equals(e.Id, turnId, StringComparison.Ordinal));
        if (entry is null) return;
        ToggleAgentTerminalOutput(entry);
    }

    /// <summary>页面不可见时不投影：条目最多 200 条，隐藏页刷新纯属浪费。</summary>
    private void RefreshAgentRunPage()
    {
        if (!ShowAgentRunsPanel) return;
        _agentRunSource.Raise();
    }

    /// <summary>有运行中的命令时每秒投影一次，让「进行中 12s」这类文案走动。</summary>
    private void UpdateAgentRunTicker()
    {
        var needed = AgentTerminalRunningCount > 0;
        if (needed == (_agentRunTicker is not null)) return;
        if (needed)
        {
            _agentRunTicker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _agentRunTicker.Tick += (_, _) => RefreshAgentRunPage();
            _agentRunTicker.Start();
        }
        else
        {
            _agentRunTicker?.Stop();
            _agentRunTicker = null;
        }
    }

    /// <summary>窗口关闭：停掉「Agent 运行」页的每秒投影。</summary>
    public void StopAgentRunPage()
    {
        if (_agentRunTicker is null) return;
        _agentRunTicker.Stop();
        _agentRunTicker = null;
    }

    [RelayCommand]
    private void StopAgentTerminal(AgentTerminalEntry? entry)
    {
        if (entry is null) return;
        AgentTerminals.Stop(entry.Id);
    }

    [RelayCommand]
    private void ToggleAgentTerminalOutput(AgentTerminalEntry? entry)
    {
        if (entry is null) return;
        entry.IsExpanded = !entry.IsExpanded;
        if (entry.IsExpanded) AgentTerminalDrawerOpened?.Invoke(entry);
        RefreshAgentRunPage();
    }

    [RelayCommand]
    private void ClearCompletedAgentTerminals() => AgentTerminals.ClearCompleted();

    /// <summary>点页签条：key 是单例 kind 的编号，或终端页签的实例 id。</summary>
    [RelayCommand]
    private void SelectDetailsTab(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        DetailsPickerOpen = false;
        // 单例 kind 的编号到源代码管理为止（5）；终端实例 id 是字符串，落到下面的终端分支。
        if (int.TryParse(key, out var kind) && kind is >= 0 and <= SourceControlTabIndex)
        {
            ShowPaneTab(kind);
            return;
        }
        var row = _terminals.FirstOrDefault(t => string.Equals(t.Id, key, StringComparison.Ordinal));
        if (row is null) return;
        _activeTerminalId = row.Id;
        OnPropertyChanged(nameof(ActiveTerminalId));
        OnPropertyChanged(nameof(Terminal));
        // 已经停在终端 kind 时 DetailsTab 不会变，高亮由这里手动刷新。
        DetailsTab = 2;
        DetailsOpen = true;
        TerminalOpen = true;
        row.Terminal.EnsureStarted();
        RefreshDetailsTabs();
    }

    /// <summary>页签条上的关闭键：单例 kind 收起该页签，终端页签结束该 PTY。</summary>
    [RelayCommand]
    private void CloseDetailsTab(string? key) => CloseDetailsTabCore(key, force: false);

    /// <summary>批量关闭不再逐条确认：用户已经在菜单里选了「关闭其他 / 全部」。</summary>
    private void CloseDetailsTabCore(string? key, bool force)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (int.TryParse(key, out var kind) && kind is >= 0 and <= SourceControlTabIndex)
        {
            if (kind == 2)
            {
                CloseAllTerminalTabs();
                FocusNextOpenTab(2);
                RefreshDetailsTabs();
                return;
            }
            ClosePaneTabAt(kind);
            return;
        }
        if (force)
        {
            var row = _terminals.FirstOrDefault(t => string.Equals(t.Id, key, StringComparison.Ordinal));
            if (row is not null) ForceCloseTerminalTab(row);
            return;
        }
        CloseTerminalTab(key);
    }

    /// <summary>右键「关闭其他页签」：保留当前页签，其余按单例 kind / 终端实例逐个关闭。</summary>
    [RelayCommand]
    private void CloseOtherDetailsTabs(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        foreach (var row in DetailsTabs.ToList())
        {
            if (string.Equals(row.Key, key, StringComparison.Ordinal)) continue;
            CloseDetailsTabCore(row.Key, force: true);
        }
        SelectDetailsTab(key);
    }

    /// <summary>右键「全部关闭」：页签全收起（终端实例结束 PTY），右栏留在空态入口。</summary>
    [RelayCommand]
    private void CloseAllDetailsTabs()
    {
        foreach (var row in DetailsTabs.ToList()) CloseDetailsTabCore(row.Key, force: true);
    }

    private void ClosePaneTabAt(int kind)
    {
        if (kind is < 0 or > SourceControlTabIndex) return;
        SetPaneTabOpen(kind, false);
        FocusNextOpenTab(kind);
        RefreshDetailsTabs();
    }

    /// <summary>
    /// 收掉某类页签后，把焦点交给剩下的第一个。一个都不剩时右栏保持打开：空态给四个
    /// 打开入口（§2.5），而不是把整列收掉、让用户再去找右栏开关。
    /// </summary>
    private void FocusNextOpenTab(int closingKind)
    {
        if (DetailsTab != closingKind) return;
        // 编号空间到源代码管理为止：收掉一个页签后要能落到它上面。
        var next = Enumerable.Range(0, SourceControlTabIndex + 1).FirstOrDefault(IsPaneTabOpen, -1);
        if (next >= 0) DetailsTab = next;
    }

    /// <summary>打开某页签（页头按钮 / 快捷键 / 空态按钮）：顺手把它放回页签条。</summary>
    private void ShowPaneTab(int index)
    {
        DetailsPickerOpen = false;
        if (index == 2 && !HasTerminalTab) CreateTerminalTab();
        if (index == AgentRunsTabIndex) AgentRunsTabOpen = true;
        SetPaneTabOpen(index, true);
        DetailsTab = index;
        DetailsOpen = true;
        // 每次切到源代码管理都重扫一次：git 状态随时被终端 / 外部工具改动。
        if (index == SourceControlTabIndex) _ = SourceControl.RefreshAsync();
        if (index == 2)
        {
            TerminalOpen = true;
            Terminal.EnsureStarted();
        }
    }

    /// <summary>空态按钮组：按 kind 打开页签（0 工作台 / 1 文件 / 2 终端 / 3 检查器 / 5 源代码管理）。</summary>
    [RelayCommand]
    private void OpenDetailsTab(string? kind)
    {
        if (!int.TryParse(kind, out var value) || value is < 0 or > SourceControlTabIndex) return;
        ShowPaneTab(value);
    }

    /// <summary>
    /// 页签条上的「+ ▾」：打开与「页签全关」相同的那块入口页（工作台 / 文件 / 检查器 /
    /// Agent 运行 / 新建终端）。再点一次收起并回到当前页签，选任一入口后也会自动收起。
    /// </summary>
    [RelayCommand]
    private void ToggleDetailsPicker()
    {
        DetailsPickerOpen = !DetailsPickerOpen;
        DetailsOpen = true;
        NotifyMainPanels();
    }

    partial void OnDetailsPickerOpenChanged(bool value)
    {
        RefreshDetailsTabs();
        NotifyMainPanels();
    }

    /// <summary>刷新页签条：就地合并集合、更新标题与高亮，并通知所有由它派生的可见性。</summary>
    private void RefreshDetailsTabs()
    {
        DetailsTabRefreshes++;
        var desired = new List<DetailsTabRow>();
        if (WorkbenchTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.Workbench, "工作台", "IconLayers"));
        if (FilesTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.Files, "文件", "IconFolderTree"));
        if (SourceControlTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.SourceControl, "源代码管理", "IconGitBranch"));
        foreach (var t in _terminals)
        {
            desired.Add(new DetailsTabRow
            {
                Kind = DetailsTabKind.Terminal,
                TerminalId = t.Id,
                Terminal = t.Terminal,
                Title = t.Title,
                Icon = ResolveIcon(string.IsNullOrEmpty(t.IconKey) ? "IconTerminal" : t.IconKey),
                Accent = ParseAccent(t.Color),
            });
        }
        if (InspectorTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.Inspector, "检查器", "IconActivity"));
        if (AgentRunsTabOpen)
        {
            desired.Add(new DetailsTabRow
            {
                Kind = AgentRunsTabKind,
                Title = "Agent 运行",
                Icon = ResolveIcon("IconZap"),
                IsBusy = AgentTerminalRunningCount > 0,
            });
        }

        foreach (var row in desired) row.IsActive = IsDetailsTabActive(row);

        // 页签条整表替换（单次 Reset），不逐条 Remove / Insert / Move：多次集合变更会在
        // ItemsControl 容器生成器处理通知期间再次改动集合（右栏宽度归零再展开时实测
        // 撞出过 Collection was modified）。键序不变（只是切高亮）时保留原实例就地更新，
        // 免得每次点页签都重建页签按钮。
        var sameKeys = desired.Count == DetailsTabs.Count;
        for (var i = 0; sameKeys && i < desired.Count; i++)
            sameKeys = string.Equals(desired[i].Key, DetailsTabs[i].Key, StringComparison.Ordinal);
        if (sameKeys)
        {
            for (var i = 0; i < desired.Count; i++)
            {
                DetailsTabs[i].Title = desired[i].Title;
                DetailsTabs[i].Icon = desired[i].Icon;
                DetailsTabs[i].Accent = desired[i].Accent;
                DetailsTabs[i].IsActive = desired[i].IsActive;
                // 「Agent 运行」的运行中圆点跟着整表刷新一起走：漏掉它时后台会话在跑、
                // 切回来页签仍是静止态，看不出还有任务在推进。
                if (DetailsTabs[i].IsBusy != desired[i].IsBusy)
                    DetailsTabs[i].IsBusy = desired[i].IsBusy;
            }
        }
        else
        {
            DetailsTabs = new ObservableCollection<DetailsTabRow>(desired);
        }

        NormalizeDetailsSelection(desired);
        OnPropertyChanged(nameof(HasAnyDetailsTab));
        OnPropertyChanged(nameof(ShowDetailsEmpty));
        OnPropertyChanged(nameof(HasTerminalTab));
        OnPropertyChanged(nameof(ActiveTerminalId));
        NotifyMainPanels();
    }

    /// <summary>
    /// 结构变化（关掉活动页签 / 终端被关 / 从 + 入口新开）后按 key 恢复选中：
    /// 当前 kind 还在就保留；不在了落到序列里最近的一个，避免右栏空白但仍显示为选中。
    /// </summary>
    private void NormalizeDetailsSelection(List<DetailsTabRow> desired)
    {
        if (desired.Count == 0) return;
        bool Has(int kind) => desired.Any(r => (int)r.Kind == kind);
        if (DetailsTab == 2 && HasTerminalTab && Has(2)) return;
        if (DetailsTab is not 2 and >= 0 and <= SourceControlTabIndex && Has(DetailsTab)) return;

        var fallback = desired[0];
        var targetKind = (int)fallback.Kind;
        if (targetKind == 2 && fallback.TerminalId is { Length: > 0 } id)
        {
            _activeTerminalId = id;
            OnPropertyChanged(nameof(Terminal));
        }
        DetailsTab = targetKind;
    }

    private bool IsDetailsTabActive(DetailsTabRow row)
    {
        if (DetailsPickerOpen) return false;
        if (row.Kind == AgentRunsTabKind) return DetailsTab == AgentRunsTabIndex;
        return row.Kind switch
        {
            DetailsTabKind.Workbench => DetailsTab == 0,
            DetailsTabKind.Files => DetailsTab == 1,
            DetailsTabKind.Inspector => DetailsTab == 3,
            DetailsTabKind.SourceControl => DetailsTab == SourceControlTabIndex,
            _ => DetailsTab == 2 && string.Equals(row.TerminalId, _activeTerminalId, StringComparison.Ordinal),
        };
    }

    private static DetailsTabRow MakeDetailsTab(DetailsTabKind kind, string title, string iconKey) => new()
    {
        Kind = kind,
        Title = title,
        Icon = ResolveIcon(iconKey),
    };

    /// <summary>页签图标取自应用资源（Themes/CoaxIcons.axaml）；没有 Application 时返回 null。</summary>
    private static Geometry? ResolveIcon(string key) =>
        Application.Current is { } app && app.Resources.TryGetResource(key, null, out var value)
            ? value as Geometry
            : null;

    /// <summary>构造期先摆出页签条；PTY 不在这里启动，等终端页签第一次可见时再 EnsureStarted。</summary>
    private void InitTerminalTabs() => RefreshDetailsTabs();

    /// <summary>页签条整表刷新次数（探针用：拖动中缝的手势里不该出现整表替换）。</summary>
    internal static long DetailsTabRefreshes;

    /// <summary>
    /// 从布局清单恢复页签条（宿主在切换到某工作区的第一次恢复时调用；之后用户怎么改都不再覆盖）。
    /// 缺字段（旧布局文件）保留「工作台 + 文件」的默认条，显式空列表恢复成空态；终端页签只恢复
    /// 条数与顺序，PTY 仍然等页签第一次可见时才起。
    /// </summary>
    public void ApplyPaneState(IReadOnlyList<int>? kinds, IReadOnlyList<string>? terminalTitles = null,
        int activeTerminal = -1, IReadOnlyList<string>? terminalIds = null,
        IReadOnlyList<string>? terminalColors = null, IReadOnlyList<string>? terminalIcons = null)
    {
        if (_paneStateApplied) return;
        _paneStateApplied = true;
        if (kinds is null) return;
        WorkbenchTabOpen = kinds.Contains(0);
        FilesTabOpen = kinds.Contains(1);
        InspectorTabOpen = kinds.Contains(3);
        SourceControlTabOpen = kinds.Contains(SourceControlTabIndex);
        AgentRunsTabOpen = kinds.Contains(AgentRunsTabIndex);
        var terminals = kinds.Count(k => k == 2);
        for (var i = 0; i < terminals; i++)
        {
            var id = terminalIds is not null && i < terminalIds.Count ? terminalIds[i] : null;
            CreateTerminalTab(terminalTitles is not null && i < terminalTitles.Count ? terminalTitles[i] : null,
                restoreLines: terminals > 0 ? TerminalRestoreStore.LoadFor(Cwd, id, i) : null,
                tabId: string.IsNullOrWhiteSpace(id) ? null : id,
                tabColor: terminalColors is not null && i < terminalColors.Count ? terminalColors[i] : null,
                tabIcon: terminalIcons is not null && i < terminalIcons.Count ? terminalIcons[i] : null);
        }
        // 多终端恢复：CreateTerminalTab 每次都把活动项改成刚建的那条，这里按布局里记的下标落回原位。
        if (terminals > 0)
        {
            var index = activeTerminal >= 0 && activeTerminal < _terminals.Count
                ? activeTerminal
                : _terminals.Count - 1;
            _activeTerminalId = _terminals[index].Id;
            OnPropertyChanged(nameof(ActiveTerminalId));
            OnPropertyChanged(nameof(Terminal));
        }
        RefreshDetailsTabs();
    }

    /// <summary>
    /// 按布局清单一次性恢复右栏：页签集合与活动页签一起落位。单独设 <see cref="DetailsTab"/>
    /// 会把该 kind 又放回页签条，显式空列表就恢复不出空态。
    /// </summary>
    public void ApplyPaneLayoutState(IReadOnlyList<int>? kinds, int tab, bool open,
        IReadOnlyList<string>? terminalTitles = null, int activeTerminal = -1,
        IReadOnlyList<string>? terminalIds = null, IReadOnlyList<string>? terminalColors = null,
        IReadOnlyList<string>? terminalIcons = null)
    {
        ApplyPaneState(kinds, terminalTitles, activeTerminal, terminalIds, terminalColors, terminalIcons);
        DetailsPickerOpen = false;
        _suppressTabAutoOpen = true;
        try
        {
            var target = Math.Clamp(tab, 0, SourceControlTabIndex);
            // 旧布局文件没有页签集合：目标 kind 不在条上就退到条上的第一个，
            // 否则面板全隐藏、空态又被「有条」挡住，右栏会读作一块空白。
            if (!IsPaneTabOpen(target))
            {
                var first = Enumerable.Range(0, SourceControlTabIndex + 1).FirstOrDefault(IsPaneTabOpen, -1);
                if (first >= 0) target = first;
            }
            DetailsTab = target;
        }
        finally
        {
            _suppressTabAutoOpen = false;
        }
        DetailsOpen = open;
        RefreshDetailsTabs();
    }

    /// <summary>布局恢复期间抑制「设 DetailsTab 即打开该页签」的副作用。</summary>
    private bool _suppressTabAutoOpen;

    /// <summary>切工作区恢复状态期间为 true：程序化赋值不触发对 agent 的写操作。</summary>
    private bool _applyingState;

    /// <summary>
    /// 正在把某个工作区的状态装进字段（<see cref="ApplyWorkspaceState"/> 全程）。
    /// 视图据此把「通知 → 重排列」推迟到装完后一次做完。
    /// </summary>
    public bool RestoringState { get; private set; }

    /// <summary>页签条状态（条上顺序，终端按条数重复 2）；宿主写回布局清单。</summary>
    public IReadOnlyList<int> PaneStateSnapshot()
    {
        var kinds = new List<int>();
        if (WorkbenchTabOpen) kinds.Add(0);
        if (FilesTabOpen) kinds.Add(1);
        for (var i = 0; i < _terminals.Count; i++) kinds.Add(2);
        if (InspectorTabOpen) kinds.Add(3);
        if (SourceControlTabOpen) kinds.Add(SourceControlTabIndex);
        if (AgentRunsTabOpen) kinds.Add(AgentRunsTabIndex);
        return kinds;
    }

    /// <summary>各终端页签的标题（顺序与 <see cref="Terminals"/> 一致），供布局清单落盘。</summary>
    public IReadOnlyList<string> TerminalTitlesSnapshot() =>
        _terminals.Select(t => string.IsNullOrEmpty(t.InitialTitle) ? t.Title : t.InitialTitle).ToList();

    /// <summary>各终端页签的稳定 id（顺序同上），文本恢复按它匹配。</summary>
    public IReadOnlyList<string> TerminalIdsSnapshot() => _terminals.Select(t => t.Id).ToList();

    /// <summary>各终端页签的颜色（空串 = 主题色），供布局清单落盘。</summary>
    public IReadOnlyList<string> TerminalColorsSnapshot() => _terminals.Select(t => t.Color).ToList();

    /// <summary>各终端页签的图标资源键（空串 = 默认图标）。</summary>
    public IReadOnlyList<string> TerminalIconsSnapshot() => _terminals.Select(t => t.IconKey).ToList();

    /// <summary>活动终端在 <see cref="Terminals"/> 里的下标；没有终端页签时返回 -1。</summary>
    public int ActiveTerminalIndex()
    {
        for (var i = 0; i < _terminals.Count; i++)
        {
            if (string.Equals(_terminals[i].Id, _activeTerminalId, StringComparison.Ordinal)) return i;
        }
        return _terminals.Count > 0 ? 0 : -1;
    }

    /// <summary>
    /// 用户气泡上的 Goal 开关（对齐 ChatACP <c>chat.reviewLoopGoal(messageId, text)</c>）：
    /// 按点击矩阵设置 / 取消 / 恢复目标，并把 <see cref="ReviewLoopService.Goal"/> 解析成会话。
    /// </summary>
    [RelayCommand]
    private void ToggleMessageGoal(UserRow? row)
    {
        if (row is not { CanBeGoal: true, MessageId: { Length: > 0 } id }) return;
        ReviewLoop.SetGoal(id, row.Text);
    }

    /// <summary>
    /// 把回路的四态投影到行上：只改「当前目标行」与「上一目标行」。
    /// 目标跟随所属会话，后台工作区的回合结束也会更新它自己的行。
    /// </summary>
    private void ProjectReviewGoal(WorkspaceState workspace, ReviewLoopState snapshot)
    {
        workspace.ReviewLoopSnapshot = snapshot;
        var goal = snapshot.Goal;
        var next = goal is { MessageId: { Length: > 0 } id } ? FindGoalRow(workspace, id) : null;
        var previous = workspace.GoalRow;
        if (previous is not null && !ReferenceEquals(previous, next))
            previous.ApplyGoal(ReviewGoalStatus.None, null);
        workspace.GoalRow = next;
        if (next is not null && goal is not null)
            next.ApplyGoal(goal.Status, GoalHintFor(snapshot));
        if (ReferenceEquals(workspace, _state)) NotifyGoalChanged();
    }

    /// <summary>撤回行级 Goal 投影：只清回路会让旧气泡继续常亮（重启 / 载入历史时用）。</summary>
    private static void ClearGoalProjection(WorkspaceState workspace)
    {
        workspace.GoalRow?.ApplyGoal(ReviewGoalStatus.None, null);
        workspace.GoalRow = null;
    }

    private static UserRow? FindGoalRow(WorkspaceState workspace, string messageId)
    {
        foreach (var session in workspace.Sessions)
        {
            foreach (var row in session.Rows)
            {
                if (row is UserRow { MessageId: { } id } user
                    && string.Equals(id, messageId, StringComparison.Ordinal))
                {
                    return user;
                }
            }
        }
        return null;
    }

    /// <summary>气泡下方的目标提示：只在 paused 与「active 但无载体」两种情况下出现。</summary>
    private static string? GoalHintFor(ReviewLoopState snapshot)
    {
        if (snapshot.Goal is not { } goal) return null;
        return goal.Status switch
        {
            ReviewGoalStatus.Active when !snapshot.HasCarrier =>
                "无可用 Reviewer：先在 Workers 面板创建 reviewer 或 designer+reviewer，目标会在下次正常回合结束时重试",
            ReviewGoalStatus.Paused => ReviewGoalText.PausedHint(goal.Reason),
            _ => null,
        };
    }

    /// <summary>
    /// 某个会话流的 Markdown（复核回路的待审对象与导出共用同一套版面）。
    /// 显式接收会话：后台复核拿的是目标会话的行，不读窗口当前选中的那份。
    /// </summary>
    public string BuildTranscriptMarkdown(SessionRuntime? runtime = null)
    {
        var sb = new StringBuilder();
        sb.Append("# Coax session\n\n");
        AppendTranscriptMarkdown(sb, runtime?.Rows ?? Rows);
        return sb.ToString();
    }

    /// <summary>工作台页签里「自动化」那一个的下标（`TabControl#WorkbenchTabs` 的第 5 个 TabItem）。</summary>
    private const int AutomationTabIndex = 4;

    /// <summary>顶层自动化任务页是否覆盖主区（左栏保留）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAutomationTab))]
    private bool _automationPageOpen;

    /// <summary>
    /// 自动化页的视图模型。首次打开才创建：页面的列表 / 抽屉 / 样式不进入空闲堆。
    /// ContentControl 绑它，null 时模板不实例化。
    /// </summary>
    [ObservableProperty]
    private AutomationPageViewModel? _automationPage;

    /// <summary>左栏入口的角标：已开启的自动化任务数（跨工作区）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAutomationBadge))]
    [NotifyPropertyChangedFor(nameof(AutomationTaskCountText))]
    private int _automationTaskCount;

    public bool HasAutomationBadge => AutomationTaskCount > 0;

    public string AutomationTaskCountText => AutomationTaskCount > 99 ? "99+" : AutomationTaskCount.ToString();

    /// <summary>Ctrl+P 快速打开（首次按快捷键才创建，空闲时不占控件）。</summary>
    [ObservableProperty]
    private QuickOpenViewModel? _quickOpen;

    /// <summary>
    /// 快速打开层是否可见。直接绑 <c>QuickOpen.IsOpen</c> 时 <see cref="QuickOpen"/> 为 null，
    /// 绑定取不到路径值就停在 <c>IsVisible</c> 的默认 true —— 那层全窗遮罩会从启动起吞掉所有指针。
    /// </summary>
    public bool QuickOpenOpen => QuickOpen?.IsOpen == true;

    partial void OnQuickOpenChanged(QuickOpenViewModel? oldValue, QuickOpenViewModel? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnQuickOpenStateChanged;
        if (newValue is not null) newValue.PropertyChanged += OnQuickOpenStateChanged;
        OnPropertyChanged(nameof(QuickOpenOpen));
    }

    private void OnQuickOpenStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(QuickOpenViewModel.IsOpen)) OnPropertyChanged(nameof(QuickOpenOpen));
    }

    /// <summary>主区正停在工作台的「自动化」页签，或顶层自动化页打开（页头 Automation 键的 isActive）。</summary>
    public bool ShowAutomationTab => AutomationPageOpen || (ShowWorkbenchPanel && WorkbenchTab == AutomationTabIndex);

    partial void OnSidePaneOpenChanged(bool value) => NotifyMainPanels();

    partial void OnTerminalOpenChanged(bool value) => NotifyMainPanels();

    partial void OnDetailsOpenChanged(bool value)
    {
        if (!value)
        {
            DetailsMaximized = false;
            // 右栏收起后下次打开回到上次的页签，不停在入口页。
            DetailsPickerOpen = false;
        }
        NotifyMainPanels();
        // 重新打开右栏即可能重新露出「轨迹」页签：补一次隐藏期间记账的重建。
        FlushTrajectoryIfDirty();
    }

    partial void OnDetailsTabChanged(int value)
    {
        // 切到某页签即把它放回页签条：× / 快捷键收起的页签，用页头按钮还能叫回来。
        // 按布局恢复时跳过（ApplyPaneLayoutState）：显式空页签列表要留在空态。
        if (!_suppressTabAutoOpen && value is >= 0 and <= SourceControlTabIndex)
        {
            // 布局恢复可能直接停在终端页签：没有终端页签时补一条（PTY 在页签可见时才启动）。
            if (value == 2 && !HasTerminalTab) CreateTerminalTab();
            if (value == AgentRunsTabIndex) AgentRunsTabOpen = true;
            if (value == SourceControlTabIndex) _ = SourceControl.RefreshAsync();
            SetPaneTabOpen(value, true);
            DetailsPickerOpen = false;
        }
        RefreshDetailsTabs();
        NotifyMainPanels();
        // 右栏切到工作台时「轨迹」页签可能重新可见：把隐藏期间记账的那次重建补上。
        FlushTrajectoryIfDirty();
    }

    private void NotifyMainPanels()
    {
        OnPropertyChanged(nameof(ShowDetailsEmpty));
        OnPropertyChanged(nameof(ShowWorkbenchPanel));
        OnPropertyChanged(nameof(ShowFilesPanel));
        OnPropertyChanged(nameof(ShowTerminalPanel));
        OnPropertyChanged(nameof(ShowInspectorPanel));
        OnPropertyChanged(nameof(ShowSourceControlPanel));
        OnPropertyChanged(nameof(ShowAgentRunsPanel));
        RefreshAgentRunPage();
        OnPropertyChanged(nameof(ShowAutomationTab));
    }

    /// <summary>收起 details 列（宽度归零、子树保持挂载）；再打开时回到上一个 tab。</summary>
    private void CloseMainPanels()
    {
        WorkbenchOpen = false;
        DetailsOpen = false;
    }

    [ObservableProperty]
    private ChangeEntry? _selectedDiffFile;

    /// <summary>
    /// Diff 面板左栏的数据源：默认跟 agent 的变更台账；从源代码管理打开时换成该页的 git 变更集。
    /// 两个列表同型（<see cref="ChangeEntry"/>），右侧渲染与 hunk 视图因此完全复用。
    /// </summary>
    public ObservableCollection<ChangeEntry> DiffFiles => _diffFilesOverride ?? Changes;

    /// <summary>hunk 的接受 / 还原只对 agent 台账成立（git 变更集没有可写的基线）。</summary>
    public bool DiffHunkActionsEnabled => _diffFilesOverride is null;

    /// <summary>切换 Diff 左栏数据源；null 回到 agent 变更台账。</summary>
    private void SetDiffFiles(ObservableCollection<ChangeEntry>? files)
    {
        if (ReferenceEquals(_diffFilesOverride, files)) return;
        foreach (var entry in DiffFiles) entry.IsSelected = false;
        _diffFilesOverride = files;
        OnPropertyChanged(nameof(DiffFiles));
        OnPropertyChanged(nameof(DiffHunkActionsEnabled));
    }

    /// <summary>源代码管理行点击：Diff 面板用该页的变更集，并选中这一条。</summary>
    private void OpenSourceControlDiff(ChangeEntry entry)
    {
        SetDiffFiles(SourceControl.Changes);
        SelectedDiffFile = entry;
        DiffOpen = true;
    }

    /// <summary>
    /// 刷新重建列表后把选中项按路径接到新条目（扫描每次都新建 <see cref="ChangeEntry"/>）。
    /// 条目已不存在（被暂存 / 丢弃）时收起覆盖层，避免画面停在上一版的 diff 上。
    /// </summary>
    private void RemapSourceControlSelection(SourceControlViewModel scm)
    {
        if (!ReferenceEquals(_diffFilesOverride, scm.Changes)) return;
        if (SelectedDiffFile is not { } selected) return;
        // git 条目按仓库相对路径匹配；台账补进来的条目没有 GitPath，按绝对路径匹配。
        static string KeyOf(ChangeEntry entry) => entry.GitPath.Length > 0 ? entry.GitPath : entry.Path;
        var key = KeyOf(selected);
        var fresh = scm.Changes.FirstOrDefault(c =>
            string.Equals(KeyOf(c), key, StringComparison.OrdinalIgnoreCase));
        if (fresh is null)
        {
            SelectedDiffFile = null;
            DiffOpen = false;
            return;
        }
        if (ReferenceEquals(fresh, selected)) return;
        SelectedDiffFile = fresh;
        // 新条目还没有 diff 内容：重新按需生成，完成时经 DiffUpdated 回填。
        if (!fresh.DiffReady) _ = scm.EnsureDiffAsync(fresh);
    }

    /// <summary>@ 文件提及候选。</summary>
    public ObservableCollection<MentionHit> MentionHits { get; } = [];

    /// <summary>@ 提及浮层的键盘选中项（-1 = 无）。</summary>
    public int MentionIndex { get; private set; } = -1;

    [ObservableProperty]
    private bool _mentionOpen;

    public AsyncRelayCommand NewSessionCommand { get; }

    public AsyncRelayCommand RestartCommand { get; }

    public AsyncRelayCommand ExportCommand { get; }

    public AsyncRelayCommand RefreshHistoryCommand { get; }

    [ObservableProperty]
    private string _inputText = "";
    [ObservableProperty]
    private string _statusText = "没有打开的会话";

    /// <summary>
    /// composer 的 ↑/↓ 历史回合输入（ChatACP <c>Composer.tsx</c> C17 语义）：
    /// 发送被接受（含忙碌 FIFO 入队）时入栈，切会话退出浏览态。
    /// 工作台响应卡（Worker composer）用独立的一份，两张输入卡的回合不互相串。
    /// </summary>
    public InputHistory InputHistory { get; } = new();

    /// <summary>Worker 响应卡的历史：与主 Chat 分开，避免 ↑ 取到另一张卡的回合。</summary>
    public InputHistory WorkerInputHistory { get; } = new();

    /// <summary>
    /// 状态胶囊悬停：会话状态 + MCP 服务清单（nx `statusBarTooltip.ts` 的
    /// 「MCP 服务（N）」行）。状态词本身留在胶囊上，长清单只进 tooltip。
    /// </summary>
    public string StatusTip
    {
        get
        {
            var tip = _state.Runtime is not { Mcp.Running: true } runtime
                ? StatusText + Environment.NewLine + "MCP 服务（0）：未启动"
                : StatusText + Environment.NewLine
                    + $"MCP 服务（{runtime.Mcp.Endpoints.Count}）：" + string.Join("、",
                        runtime.Mcp.Endpoints.Select((_, i) => i switch
                        {
                            0 => "chatacp-tools",
                            1 => "chatacp-context",
                            2 => "chatacp-wci",
                            3 => "chatacp-workers",
                            _ => "mcp",
                        }));
            // leader 共享实例的连接状态只在日志里看不到，补进悬停提示（审计 D-20）。
            if (_state.ActiveSession is { } leaderSession
                && leaderSession.Session.LeaderAddress is { Length: > 0 } address)
                tip += Environment.NewLine + "leader 共享实例：" + address + LeaderOwnerText(leaderSession);
            return tip;
        }
    }

    /// <summary>
    /// leader 属主（审计 D-20）：属主窗口 id 不只留在日志里，状态悬停提示直接给出
    /// 「本窗口属主 / 属主窗口 X / 接管请求来自 X」。
    /// </summary>
    private string LeaderOwnerText(SessionRuntime runtime)
    {
        var store = runtime.LeaderClaims ?? _state.LeaderClaims;
        var sessionId = runtime.Session.SessionId;
        var cwd = runtime.LeaderClaimCwd ?? runtime.Session.LoadedCwd ?? runtime.Session.Cwd;
        if (store is null || string.IsNullOrEmpty(sessionId)) return "";
        try
        {
            var claim = store.Read(sessionId, cwd);
            if (claim?.Takeover is { } takeover && takeover.ByWindowId != store.WindowId)
                return "，接管请求来自窗口 " + takeover.ByWindowId;
            if (claim?.Owner is { } owner)
                return owner.WindowId == store.WindowId
                    ? "，属主：本窗口"
                    : $"，属主窗口 {owner.WindowId}（本窗口只订阅）";
            return "，尚未登记属主";
        }
        catch (Exception ex)
        {
            return "，属主读取失败：" + ex.Message;
        }
    }

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(StatusTip));

    /// <summary>
    /// 胶囊可见文案，对应 nx `Chrome.tsx` 的 `pillText`：只给状态词（就绪 / 工作中 / 错误 /
    /// 启动中），版本 / 模型数 / pid / 结束原因这类细节进 `StatusText` 的悬停提示（nx 的
    /// `pillTitle` 同理）。胶囊挨着 568px 会话栏的右缘、后缀还要让位给五颗动作键，
    /// 只有短文案在任何窗口宽度下都不会被省略号截断。
    /// </summary>
    [ObservableProperty]
    private string _statusPill = "就绪";

    /// <summary>状态药丸状态：ready / running / error。</summary>
    [ObservableProperty]
    private string _statusState = "ready";

    [ObservableProperty]
    private string _agentText = "GROK";

    [ObservableProperty]
    private string _modelText = "";

    // ── 主题：全进程一份（ShellTheme），VM 上只留绑定转发 ──
    // 窗口级外观属于进程，不属于某个工作区：切工作区 / 切 agent 只换这些转发的读取者，
    // 主题对象本身不重建、不重解析、不重解码（§九 X3）。

    public ShellTheme Theme { get; } = ShellTheme.Shared;

    public string ThemeTitle => Theme.ThemeTitle;

    public string ThemeSubtitle => Theme.ThemeSubtitle;

    public string? WallpaperPath => Theme.WallpaperPath;

    /// <summary>主题包背景图（Avalonia 位图；无包时为 null）。</summary>
    public Bitmap? Wallpaper => Theme.Wallpaper;

    public double WallpaperOpacity => Theme.WallpaperOpacity;

    /// <summary>壁纸画刷：nx 的 `background-size:cover` + `background-position:focusX% focusY%`。</summary>
    public ImageBrush? WallpaperBrush => Theme.WallpaperBrush;

    public double WallpaperWashOpacity => Theme.WallpaperWashOpacity;

    /// <summary>
    /// 工作台的独立资源字典（nx <c>theme.workersUiTheme</c>）：宿主把它挂到工作台面板的
    /// <c>Resources</c> 上，该子树里的 <c>Coax*</c> 令牌整体改从工作台主题包解析。
    /// </summary>
    public IResourceDictionary? WorkersResources => Theme.WorkersResources;

    /// <summary>工作台主题包的背景图（与整窗壁纸各自独立）。</summary>
    public Bitmap? WorkersWallpaper => Theme.WorkersWallpaper;

    public ImageBrush? WorkersWallpaperBrush => Theme.WorkersWallpaperBrush;

    public double WorkersWallpaperOpacity => Theme.WorkersWallpaperOpacity;

    public double WorkersWallpaperWashOpacity => Theme.WorkersWallpaperWashOpacity;

    /// <summary>
    /// 主区壁纸层下的不透明底：取主区主题包（workersUiTheme）的底色，把窗口级（侧栏主题包）
    /// 的底色挡住 —— 右侧所有页面共用这套底，与 nx 编辑器 webview 独立取 workersUiTheme 同构。
    /// </summary>
    public IBrush? WorkersBgBrush => Theme.WorkersBgBrush;

    /// <summary>
    /// 主区洗色画刷：与 <c>CoaxWashBrush</c> 同一配方，但取主区主题包（workersUiTheme）的底色 ——
    /// 主区壁纸层在公共资源树之外，DynamicResource 拿不到工作台包的画刷，由主题对象直接构造。
    /// </summary>
    public IBrush? WorkersWashBrush => Theme.WorkersWashBrush;

    public double ImageWeight
    {
        get => Theme.ImageWeight;
        set => Theme.ImageWeight = value;
    }

    public double ChromeBlur
    {
        get => Theme.ChromeBlur;
        set => Theme.ChromeBlur = value;
    }

    /// <summary>壁纸摆位重算（窗口缩放 / 右栏尺寸变化时由视图回调）。</summary>
    public void UpdateChatWallpaperGeometry(Size viewport) => Theme.UpdateChatWallpaperGeometry(viewport);

    /// <summary>主区壁纸视口重算（右侧面板共用一张 workersUiTheme 背景图）。</summary>
    public void UpdateMainWallpaperGeometry(Size viewport) => Theme.UpdateMainWallpaperGeometry(viewport);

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
    private string _quotaText = "未连接";

    /// <summary>额度胶囊的悬停说明：胶囊只留「档位 · 已用 % · 重置倒计时」，
    /// 计费周期类型（周 / 月 / 日额度）这类细节放这里，避免页头出现第二枚长胶囊。</summary>
    [ObservableProperty]
    private string _quotaTooltip = "订阅额度：agent 启动后读取";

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
    public string SendTip => IsBusy ? "排队（当前回合结束后自动发送）" : "发送（Enter；Shift+Enter 换行）";

    /// <summary>草稿是否非空（nx `:has(.composer-input:not(:placeholder-shown))`）：发送键据此描 accent 环。</summary>
    public bool HasDraft => !string.IsNullOrWhiteSpace(InputText);

    // ───────────────────────── 会话流分页 / 滚动 / 复制 / toast ─────────────────────────

    /// <summary>
    /// 首屏窗口的行数：对齐 ChatACP 的 400 条；<c>COAX_AB_ROW_WINDOW</c> 可覆盖（4–400）
    /// 用于内存 A/B，未设置时 400。
    /// </summary>
    private static readonly int HistoryKeep = ReadHistoryKeep();

    private static int ReadHistoryKeep()
    {
        var raw = Environment.GetEnvironmentVariable("COAX_AB_ROW_WINDOW");
        return int.TryParse(raw, out var n) && n is >= 4 and <= SessionRuntime.HistoryWindowKeep
            ? n
            : SessionRuntime.HistoryWindowKeep;
    }

    /// <summary>窗口头之前未显示的行数（对齐 ChatACP 的 <c>hiddenCount</c>）。</summary>
    public int HiddenEarlierCount
    {
        get
        {
            var runtime = _activeSession;
            if (runtime is null) return 0;
            if (runtime.Rows.Count == 0) return runtime.ArchivedRemaining;
            return Math.Clamp(runtime.RowWindowStart, 0, runtime.Rows.Count) + runtime.ArchivedRemaining;
        }
    }

    /// <summary>
    /// 是否还有更早的行未显示：窗口起点在 0 之后、会话内档案还有行，或 Grok 的
    /// <c>updates.jsonl</c> 游标之前还有更早的事件。
    /// </summary>
    public bool HasEarlier => HiddenEarlierCount > 0 || _activeSession?.HasTranscriptEarlier == true;

    /// <summary>第三态摘要：被行预算裁掉的历史留下的有界摘要（轮数 / 工具计数 / 早期请求）。</summary>
    public bool HasCompactionSummary => _activeSession is { CompactionSummary.Length: > 0 };

    public string CompactionText => _activeSession?.CompactionSummary ?? "";

    public string CompactionTip => HasEarlier
        ? "被折叠的历史仍可回看：点下方「显示更早」从磁盘档案分页读回。"
        : "被折叠的历史仍保留在磁盘档案里。";

    /// <summary>「显示更早」按钮文案：给出本次步长与未显示总数（ChatACP 的 Header 文案）。</summary>
    public string LoadEarlierText
    {
        get
        {
            var hidden = HiddenEarlierCount;
            if (hidden <= 0) return "显示更早的消息";
            var step = Math.Min(SessionRuntime.HistoryRevealStep, hidden);
            return hidden > step
                ? $"显示更早的 {step} 条（共 {hidden} 条未显示）"
                : $"显示更早的 {step} 条";
        }
    }

    public string LoadEarlierTip
    {
        get
        {
            var hidden = HiddenEarlierCount;
            return hidden > 0 ? $"还有 {hidden} 条更早的消息未显示" : "更早的历史从 Grok 会话档案分页读取";
        }
    }

    /// <summary>窗口状态变化后刷新按钮的文案与可见性（窗口起点无缓存，通知只让绑定重读）。</summary>
    private void NotifyEarlierChanged()
    {
        OnPropertyChanged(nameof(HasEarlier));
        OnPropertyChanged(nameof(HiddenEarlierCount));
        OnPropertyChanged(nameof(LoadEarlierText));
        OnPropertyChanged(nameof(LoadEarlierTip));
        OnPropertyChanged(nameof(HasCompactionSummary));
        OnPropertyChanged(nameof(CompactionText));
        OnPropertyChanged(nameof(CompactionTip));
    }

    /// <summary>
    /// 首屏窗口起点：保留尾部 <see cref="HistoryKeep"/> 行，并保证倒数第
    /// <see cref="SessionRuntime.HistoryProtectedTurns"/> 个用户行及其之后整段不被裁掉
    /// （ChatACP <c>tailWindowRecs</c> 的 anchor 规则：取 anchor 与尾部预算里更靠前的一个）。
    /// </summary>
    private static int ComputeWindowStart(SessionRuntime runtime)
    {
        var rows = runtime.Rows;
        var len = rows.Count;
        var budget = Math.Max(0, HistoryKeep);
        if (len <= budget) return 0;

        // 不足 3 个用户回合时取最早的那个：首回合超过 400 行也不折（方案 §4.6 的有意差异）。
        var anchor = -1;
        var seen = 0;
        for (var i = len - 1; i >= 0 && seen < SessionRuntime.HistoryProtectedTurns; i--)
        {
            if (rows[i] is not UserRow) continue;
            seen++;
            anchor = i;
        }

        var keepFrom = anchor >= 0 ? Math.Min(anchor, len - budget) : len - budget;
        return Math.Max(0, keepFrom);
    }


    /// <summary>会话流是否为空（显示 nx `.empty-state`）。</summary>
    public bool IsTranscriptEmpty => DisplayRows.Count == 0 && !ReplayActive;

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

    public void ReportAtBottom(bool atBottom)
    {
        // 底部状态按会话记：切回来时贴底还是恢复浏览位置由它决定。
        if (_activeSession is { } runtime) runtime.AtBottom = atBottom;
        AtBottom = atBottom;
    }

    /// <summary>正在流式增长的那一行。离开底部后每条新行只计一次未读，
    /// 后续分片继续往同一行追加时不再重复计数（ChatACP 按「条消息」计）。</summary>
    private TranscriptRow? _unreadStreamRow;

    private void NoteStreamedText(TranscriptRow? row)
    {
        if (row is null || AtBottom) return;
        if (ReferenceEquals(_unreadStreamRow, row)) return;
        _unreadStreamRow = row;
        UnreadCount++;
    }

    partial void OnAtBottomChanged(bool value)
    {
        if (value)
        {
            UnreadCount = 0;
            _unreadStreamRow = null;
        }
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
    private void OnRowsChanged(SessionRuntime runtime, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            var args = e;
            Dispatcher.UIThread.Post(() => OnRowsChanged(runtime, args));
            return;
        }

        var display = runtime.DisplayRows;
        var active = ReferenceEquals(runtime, _activeSession);

        // 「显示更早」整页插回 + 重建窗口：逐行 Add 的追加 / 未读 / 追底路径全部让开。
        if (runtime.SuppressRowEvents) return;

        // 到达序号在进入全量集合时分配：折叠归一以此为准，窗口重建沿用原序号。
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add
            && e.NewItems is { } seqAdded)
        {
            foreach (var item in seqAdded.OfType<TranscriptRow>())
                if (item.Seq == 0) item.Seq = runtime.NextRowSeq();
        }

        // 回放期冻结渲染窗口：逐条 Add 会逐条触发布局与渲染，这是首屏回放的主要耗时。
        // 收尾由 FinishReplay 的 RebuildDisplayWindow 一次重建（行数据照常进 Rows）。
        if (runtime.Replaying
            && e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
        {
            return;
        }

        switch (e.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Add
                when e.NewItems is { } added:
                foreach (var item in added.OfType<TranscriptRow>()) AppendDisplayRow(runtime, item);
                // 窗口头冻结（ChatACP 的 2026-09-08 方案）：流式新增不重算窗口，只在用户输入时按
                // 「尾部 400 行 + 倒数第 3 个用户回合起」重算；窗口起点稳定，行 key 不平移。
                var userInput = added.OfType<UserRow>().Any();
                if (userInput)
                {
                    var start = ComputeWindowStart(runtime);
                    // 用户显式展开的历史不回收（体验优先）：只允许继续前移，不把起点改大。
                    // 默认窗口头（未展开）按 ChatACP 语义随新回合重算，允许变大以收住可见行数。
                    if (runtime.RowWindowPinned && runtime.RowWindowStart >= 0)
                        start = Math.Min(start, runtime.RowWindowStart);
                    // 数据层只裁到折叠底：起点本来就会随裁剪左移，不需要先把窗口压回 0。
                    if (start != runtime.RowWindowStart)
                    {
                        runtime.RowWindowStart = start;
                        RebuildDisplay(runtime);
                    }
                }
                // 新尾行：按 ChatACP 的 12 帧门槛追底（流式分片走 FollowRequested 的 2 帧路径）。
                if (active) RequestNewTail();
                if (active && !AtBottom)
                {
                    UnreadCount += added.Count;
                    _unreadStreamRow = added.OfType<TranscriptRow>().LastOrDefault();
                }
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove
                when e.OldItems is { } removed:
                foreach (var item in removed.OfType<TranscriptRow>())
                {
                    RemoveDisplayRow(runtime, item);
                    // 行被上限裁掉时同步摘掉轨迹条目：轨迹快照不该把已释放的工具行（含段正文）留住。
                    if (active) DropTrajectoryEntry(item);
                }
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset:
                DisposeDisplayRows(display);
                display.Clear();
                runtime.RowWindowStart = 0;
                runtime.RowWindowPinned = false;
                if (active) UnreadCount = 0;
                break;
        }

        RefreshDisplaySnapshot(runtime);
        if (!active) return;
        NotifyEarlierChanged();
        OnPropertyChanged(nameof(IsTranscriptEmpty));
    }

    /// <summary>
    /// 追加一行到渲染窗口。连续同族工具行按 nx 的批规则合并成一行
    /// （read|list|search|fetch 一批、execute 一批）；
    /// 折叠单位是「工具 run + 其间已完成的思考」，组收起只留组头，
    /// 连续可折叠行超过 10 条时再收进一个通用截断组（Grok 的 truncation run）。
    /// </summary>
    private void AppendDisplayRow(SessionRuntime runtime, TranscriptRow row)
    {
        if (row.IsAbsorbed) return;
        if (!ShowThinking && row is ThoughtRow) return;
        AddDisplayRowCore(runtime.DisplayRows, row);
        NormalizeDisplayRuns(runtime.DisplayRows, runtime);
        CollapseTruncation(runtime.DisplayRows);
    }

    /// <summary>批行至少还有一个收起态成员，才能继续做 verb run 的组头。</summary>
    private static bool IsMemberBatch(ToolBatchRow batch) =>
        batch.Items.Count > 0
        && batch.Items.All(i => ToolBatchRow.IsRunMember(i))
        && batch.Items.Any(i => i.FoldMode == FoldMode.Collapsed);

    private static void AddDisplayRowCore(IList<TranscriptRow> display, TranscriptRow row) =>
        display.Add(row);

    /// <summary>
    /// 重整渲染窗口：把相邻的工具 / 已完成思考并入同一个组头。
    /// 组头固定在该组最早条目（含前置思考）的位置；组内条目按到达序号排序，
    /// 展开后恢复「工具 → 思考 → 工具」的交错顺序。正文 / edit / MCP / 展开行是断行。
    /// </summary>
    private static void NormalizeDisplayRuns(IList<TranscriptRow> display, SessionRuntime? source = null)
    {
        // 收起态组头里有工具被展开（Ctrl+E / 单条展开）：先还原成按序号排列的独立行，
        // 展开内容留在原时序位置；工具重新收起后由下面的扫描重新成组。
        DissolvePartiallyExpandedBatches(display);
        // 兜住回放 / 旧窗口里的两行思考；合并同步落到全量数据源，重建窗口后不会再吸收一次。
        MergeAdjacentThoughts(display, source);

        var rows = new DisplayRowInput[display.Count];
        for (var i = 0; i < display.Count; i++)
            rows[i] = new DisplayRowInput(display[i].Seq, DisplayKindOf(display[i]));

        // 从后往前合并：区间内的成员行被移除，前面的下标不受影响。
        var runs = DisplayOrderContract.BuildRuns(rows);
        for (var r = runs.Count - 1; r >= 0; r--)
            MergeToolEntries(display, runs[r].Start, runs[r].End);
    }

    /// <summary>
    /// 收起态组头里有工具被展开时解散该组：工具与思考按到达序号插回组头的位置，
    /// 展开内容在原时序位置显示；全部工具重新收起后由归一扫描重新成组。
    /// 思考自己的 FoldMode 只控制正文，不影响它留在组内。
    /// </summary>
    private static void DissolvePartiallyExpandedBatches(IList<TranscriptRow> display)
    {
        for (var i = 0; i < display.Count; i++)
        {
            if (display[i] is not ToolBatchRow { IsOpen: false } batch) continue;
            if (batch.Items.All(item => item.FoldMode == FoldMode.Collapsed)) continue;

            var entries = batch.TakeEntries().OrderBy(item => item.Seq).ToList();
            display.RemoveAt(i);
            batch.Dispose();
            var at = i;
            foreach (var entry in entries) display.Insert(at++, entry);
            i = at - 1;
        }
    }

    /// <summary>
    /// 相邻两行思考合并成一条（两条工具调用之间最多一条思考）。
    /// 合并同时落到全量数据源：被吸收的一行从 <see cref="SessionRuntime.Rows"/> 摘掉，
    /// 否则「归一 → 全量重建 → 再归一」会把同一段正文再拼一次（A+B → A+B+B）。
    /// </summary>
    private static void MergeAdjacentThoughts(IList<TranscriptRow> display, SessionRuntime? source)
    {
        for (var i = display.Count - 1; i > 0; i--)
        {
            if (display[i] is not ThoughtRow right || display[i - 1] is not ThoughtRow left) continue;
            left.Absorb(right);
            display.RemoveAt(i);
            source?.DropAbsorbedThought(right, left);
        }
    }

    /// <summary>归一扫描里的行角色：工具 / 既有收起组头 / 已完成思考参与合并，其余都是断行。</summary>
    private static DisplayRowKind DisplayKindOf(TranscriptRow row) => row switch
    {
        ToolRow tool when ToolBatchRow.IsRunMember(tool) && tool.FoldMode == FoldMode.Collapsed
            => DisplayRowKind.Tool,
        // 展开的组头不再参与合并：用户刚点开它，下一拍把它并进相邻 run 会让整行消失 /
        // 行序重排，表现为点击后会话流跳动。
        ToolBatchRow batch when !batch.IsOpen && IsMemberBatch(batch) => DisplayRowKind.Batch,
        // 运行中的思考保留实时预览行；结束后（Collapsed / Preview / Expanded）随组折叠。
        ThoughtRow { IsRunning: false } => DisplayRowKind.Thought,
        ThoughtRow => DisplayRowKind.Break,
        TruncationRow => DisplayRowKind.Truncation,
        _ => DisplayRowKind.Break,
    };

    /// <summary>
    /// 把 <c>[start, end)</c> 里的工具与思考收进同一个组头；组头放在该组最早条目的位置。
    /// 组内条目按到达序号排序（工具 + 思考交错），展开后由模板按这份顺序输出。
    /// </summary>
    private static void MergeToolEntries(IList<TranscriptRow> display, int start, int end)
    {
        var entries = new List<TranscriptRow>(Math.Max(0, end - start));
        ToolBatchRow? host = null;
        var hostCreated = false;
        for (var i = start; i < end; i++)
        {
            switch (display[i])
            {
                case ToolBatchRow { IsOpen: false } batch:
                    if (host is null)
                    {
                        // 宿主保留自己的条目：判定集合未变时直接复用，不搬移。
                        host = batch;
                        entries.AddRange(batch.Entries);
                    }
                    else
                    {
                        entries.AddRange(batch.TakeEntries());
                    }
                    break;
                case ToolRow { FoldMode: FoldMode.Collapsed } tool when ToolBatchRow.IsRunMember(tool):
                    if (host is null)
                    {
                        host = new ToolBatchRow(ToolBatchRow.FamilyOf(tool)!);
                        hostCreated = true;
                    }
                    entries.Add(tool);
                    break;
                case ThoughtRow { IsRunning: false } thought:
                    entries.Add(thought);
                    break;
                default:
                    // 归一扫描已把其它角色当断行；这里保底放弃这段合并，不搬移任何行。
                    return;
            }
        }
        if (host is null) return;

        entries.Sort((a, b) => a.Seq.CompareTo(b.Seq));

        // 已经是一段完整的组头：条目集合不变就只调顺序，不 RemoveAt / Insert，容器不重建。
        var sameEntries = !hostCreated && SameEntrySet(host, entries);
        if (sameEntries && end - start == 1)
        {
            ReorderEntries(host, entries);
            return;
        }

        // 段内除宿主外的行离开窗口；宿主留在原位，自然落到段起点（最早条目）。
        for (var i = end - 1; i >= start; i--)
        {
            if (!hostCreated && ReferenceEquals(display[i], host)) continue;
            var row = display[i];
            display.RemoveAt(i);
            if (row is ToolBatchRow batch && !ReferenceEquals(batch, host)) batch.Dispose();
        }
        if (hostCreated) display.Insert(start, host);
        if (sameEntries)
        {
            ReorderEntries(host, entries);
            return;
        }
        var firstTool = entries.OfType<ToolRow>().FirstOrDefault();
        bool? initialOpen = hostCreated && firstTool is not null ? firstTool.GroupOpen : null;
        host.SetEntries(entries, initialOpen);
    }

    /// <summary>组内条目集合（按引用）是否与目标一致：顺序不同交给 Move 调序。</summary>
    private static bool SameEntrySet(ToolBatchRow host, List<TranscriptRow> entries)
    {
        if (host.Entries.Count != entries.Count) return false;
        for (var i = 0; i < entries.Count; i++)
            if (!host.Entries.Contains(entries[i])) return false;
        return true;
    }

    /// <summary>集合不变时的顺序调整：ObservableCollection.Move 保住容器，不整组重建。</summary>
    private static void ReorderEntries(ToolBatchRow host, List<TranscriptRow> entries)
    {
        for (var target = 0; target < entries.Count; target++)
        {
            var current = host.Entries.IndexOf(entries[target]);
            if (current != target) host.Entries.Move(current, target);
        }
        var tools = entries.OfType<ToolRow>().ToList();
        for (var target = 0; target < tools.Count; target++)
        {
            var current = host.Items.IndexOf(tools[target]);
            if (current != target) host.Items.Move(current, target);
        }
    }

    /// <summary>
    /// 截断组（Grok 的 truncation run）：连续收起态工具 / 折叠思考超过 11 条时，
    /// 组头放在 run 起点（「N more」），隐藏紧随其后的条目；最新的 10 条留在组外原位。
    /// </summary>
    private static void CollapseTruncation(IList<TranscriptRow> rows, bool fullScan = false)
    {
        if (fullScan)
        {
            DissolveAllTruncations(rows);
            var slots = new TruncationRunContract.Slot[rows.Count];
            for (var i = 0; i < rows.Count; i++)
                slots[i] = TruncationSlot(rows[i]);
            // 从后往前收组：前面的下标不受已插入组头影响。
            var runs = TruncationRunContract.FindRuns(slots);
            for (var r = runs.Count - 1; r >= 0; r--)
                CollapseRun(rows, runs[r].Start, runs[r].End);
            return;
        }

        // 尾段可能已有截断组：先还原，再按最新行数重建（保留展开态）。
        var wasOpen = false;
        while (DissolveTailTruncation(rows, out var open)) wasOpen |= open;

        var tailStart = rows.Count;
        while (tailStart > 0 && IsTruncationMember(rows[tailStart - 1])) tailStart--;
        CollapseRun(rows, tailStart, rows.Count, wasOpen);
    }

    /// <summary>
    /// 只重扫 <c>[start, end)</c> 及其相邻的完整截断 run：已有组与周边成员仍一致时原样保留
    /// （组对象引用不变，容器不重建）；只拆开 / 重建受影响的组。
    /// fullScan 留给批量折叠（E / Ctrl+E）与历史重建。
    /// </summary>
    private static (int Start, int End) CollapseTruncation(IList<TranscriptRow> rows, int start, int end)
    {
        if (rows.Count == 0) return (0, 0);
        start = Math.Clamp(start, 0, rows.Count);
        end = Math.Clamp(end, start, rows.Count);
        if (start == end) return (start, end);

        // 扩到完整 run 边界：相邻成员 / 既有截断组都算同一段。
        while (start > 0 && IsTruncationEdge(rows[start - 1])) start--;
        while (end < rows.Count && IsTruncationEdge(rows[end])) end++;

        for (var i = start; i < end; i++)
        {
            if (rows[i] is not TruncationRow group) continue;
            if (TruncationGroupIsCurrent(rows, i, group)) continue;
            var items = group.Items.ToList();
            rows.RemoveAt(i);
            group.Detach();
            var at = i;
            foreach (var item in items) rows.Insert(at++, item);
            end += items.Count - 1;
        }

        if (end <= start) return (start, end);
        var slots = new TruncationRunContract.Slot[end - start];
        for (var i = start; i < end; i++) slots[i - start] = TruncationSlot(rows[i]);
        var runs = TruncationRunContract.FindRuns(slots);
        // 从后往前收组：前面的下标不受已插入组头影响。
        for (var r = runs.Count - 1; r >= 0; r--)
            CollapseRun(rows, start + runs[r].Start, start + runs[r].End);
        return (start, end);
    }

    private static bool IsTruncationEdge(TranscriptRow row) =>
        row is TruncationRow || IsTruncationMember(row);

    /// <summary>组头是否仍与它所在的成员 run 一致：位置、参与者数、组外可见尾行都按引用核对。</summary>
    private static bool TruncationGroupIsCurrent(IList<TranscriptRow> rows, int index, TruncationRow group)
    {
        var items = group.Items;
        var run = items.Count;
        if (!TruncationRunContract.Collapses(run)) return false;
        if (group.Participants != run) return false;
        if (index > 0 && IsTruncationMember(rows[index - 1])) return false;

        var hidden = TruncationRunContract.HiddenCount(run);
        var visible = run - hidden;
        if (index + visible >= rows.Count) return false;
        for (var k = 0; k < visible; k++)
            if (!ReferenceEquals(rows[index + 1 + k], items[hidden + k])) return false;
        var after = index + 1 + visible;
        return after >= rows.Count || !IsTruncationMember(rows[after]);
    }

    private static bool DissolveTailTruncation(IList<TranscriptRow> rows, out bool wasOpen)
    {
        wasOpen = false;
        var i = rows.Count - 1;
        while (i >= 0 && IsTruncationMember(rows[i])) i--;
        if (i < 0 || rows[i] is not TruncationRow group) return false;

        wasOpen = group.IsOpen;
        rows.RemoveAt(i);
        var at = i;
        foreach (var item in group.Items.ToList()) rows.Insert(at++, item);
        group.Detach();
        return true;
    }

    private static void DissolveAllTruncations(IList<TranscriptRow> rows)
    {
        for (var i = 0; i < rows.Count;)
        {
            if (rows[i] is not TruncationRow group) { i++; continue; }
            rows.RemoveAt(i);
            var at = i;
            foreach (var item in group.Items.ToList()) rows.Insert(at++, item);
            group.Detach();
        }
    }

    private static void CollapseRun(IList<TranscriptRow> rows, int start, int end, bool open = false)
    {
        var run = end - start;
        if (!TruncationRunContract.Collapses(run)) return;

        var hidden = TruncationRunContract.HiddenCount(run);
        var participants = new List<TranscriptRow>(run);
        for (var i = 0; i < run; i++) participants.Add(rows[start + i]);
        // 组头占据被隐藏区间的最早位置（到达序号取首条参与者）：折叠只藏行，不改行序。
        var group = new TruncationRow { Participants = run, IsOpen = open, Seq = rows[start].Seq };
        group.SetRunItems(participants);
        for (var i = 0; i < hidden; i++) group.Add(rows[start + i]);
        for (var i = 0; i < hidden; i++) rows.RemoveAt(start);
        rows.Insert(start, group);
        // 组起点带展开键（用户此前展开过这一组）：重建后保持展开（Grok 的 expanded_groups）。
        if (!group.IsOpen && group.Items.Count > 0 && group.Items[0].GroupOpen) group.IsOpen = true;
    }

    /// <summary>
    /// 截断扫描里的角色（Grok groups.rs 的 claimed 掩码）：动词组批行已经 claim 组内工具与思考，
    /// 既不入组也切断 run；窗口里剩下的折叠工具 / 独立思考参与截断。
    /// </summary>
    private static TruncationRunContract.Slot TruncationSlot(TranscriptRow row) => row switch
    {
        ToolBatchRow => TruncationRunContract.Slot.Claimed,
        ToolRow { FoldMode: FoldMode.Collapsed } => TruncationRunContract.Slot.Member,
        ThoughtRow { FoldMode: FoldMode.Collapsed } => TruncationRunContract.Slot.Member,
        _ => TruncationRunContract.Slot.Break,
    };

    private static bool IsTruncationMember(TranscriptRow row) =>
        TruncationSlot(row) == TruncationRunContract.Slot.Member;

    /// <summary>行被移出全集时，同步从渲染窗口移除（批行里的成员要从批里摘掉）。</summary>
    private static void RemoveDisplayRow(SessionRuntime runtime, TranscriptRow row)
    {
        var display = runtime.DisplayRows;
        var at = display.IndexOf(row);
        if (at >= 0)
        {
            display.RemoveAt(at);
            CollapseTruncation(display, Math.Max(0, at - 1), Math.Min(display.Count, at + 1));
            return;
        }

        foreach (var batch in display.OfType<ToolBatchRow>().ToList())
        {
            if (!batch.Entries.Contains(row)) continue;
            batch.Remove(row);
            // 组头还有工具：批行仍是 Claimed 边界，截断归属不变。
            if (batch.Items.Count > 0) return;
            // 工具都走光了：把组里剩下的思考还原成独立行，不能让它们随组头一起消失。
            var leftovers = batch.TakeEntries().OrderBy(item => item.Seq).ToList();
            var batchAt = display.IndexOf(batch);
            if (batchAt < 0) return;
            display.RemoveAt(batchAt);
            // 空批离开窗口：解除它对成员的订阅，旧批不再跟着工具行回调重算。
            batch.Dispose();
            foreach (var leftover in leftovers) display.Insert(batchAt++, leftover);
            CollapseTruncation(display, Math.Max(0, batchAt - leftovers.Count - 1),
                Math.Min(display.Count, batchAt + 1));
            return;
        }

        foreach (var group in display.OfType<TruncationRow>().ToList())
        {
            if (!group.Items.Contains(row)) continue;
            group.Remove(row);
            var groupAt = display.IndexOf(group);
            if (groupAt < 0) return;
            // 参与数变了：范围校验决定保留组头还是就地拆开重收。
            CollapseTruncation(display, groupAt, groupAt + 1);
            return;
        }
    }

    /// <summary>清空渲染窗口前统一释放批行：Reset / 重建直接丢集合，漏掉 Dispose 会留下事件订阅。</summary>
    private static void DisposeDisplayRows(IEnumerable<TranscriptRow> rows)
    {
        foreach (var row in rows)
        {
            // Reset / 重建是永久丢弃：批行要连成员工具行的图片一起释放（审计 D-14）。
            switch (row)
            {
                case ToolBatchRow batch: batch.Discard(); break;
                case TruncationRow truncation:
                    foreach (var item in truncation.Items) item.Dispose();
                    truncation.Detach();
                    break;
                case ThoughtRow thought: thought.Dispose(); break;
                case ToolRow tool: tool.Dispose(); break;
            }
        }
    }

    /// <summary>把一段行按 nx 的分批规则折叠成渲染行（供「加载更早」补历史时复用）。</summary>
    private List<TranscriptRow> GroupToolRows(IReadOnlyList<TranscriptRow> slice, SessionRuntime runtime)
    {
        var groups = new List<TranscriptRow>();
        foreach (var row in slice)
        {
            if (row.IsAbsorbed) continue;
            if (!ShowThinking && row is ThoughtRow) continue;
            AddDisplayRowCore(groups, row);
        }
        NormalizeDisplayRuns(groups, runtime);
        // 从平铺行整体重建时，整个窗口的每个长 run 都要重扫；只折尾段会让早期长工具串全部展开。
        CollapseTruncation(groups, fullScan: true);
        return groups;
    }

    /// <summary>批行在 <see cref="Rows"/> 里的首个来源下标（批取批内第一条，单行取自身）。</summary>
    private int RowsIndexOf(TranscriptRow row)
    {
        if (row is ToolBatchRow batch && batch.Entries.Count > 0) return Rows.IndexOf(batch.Entries[0]);
        return Rows.IndexOf(row);
    }

    /// <summary>回放收尾：最后一段思考没有后继事件，按会话粘性态收尾后再重建窗口。</summary>
    void ISessionControllerHost.FinishReplayThought(SessionRuntime runtime) => CloseThought(runtime);

    /// <summary>按当前窗口起点重建渲染窗口（回放收尾时重算首屏窗口，折叠 / 字号变化时沿用起点）。</summary>
    void ISessionControllerHost.RebuildDisplayWindow(SessionRuntime runtime) => RebuildDisplay(runtime);

    /// <summary>
    /// 载入历史时尾部窗口不足 3 个用户回合：从 <see cref="SessionRuntime.TranscriptCursor"/> 之前
    /// 继续读页并插回头部，直到锚点足够或补满 4 页（每页最多 400 行，避免一次读上百 MB）。
    /// 补回的行属于载入基线，不计入「显示更早」的复活预算。
    /// </summary>
    void ISessionControllerHost.BackfillLoadedHistory(SessionRuntime runtime, int desiredUserTurns)
    {
        if (desiredUserTurns <= 0) return;
        for (var pass = 0; pass < 4 && runtime.TranscriptCursor > 0; pass++)
        {
            var users = 0;
            foreach (var row in runtime.Rows)
                if (row is UserRow) users++;
            if (users >= desiredUserTurns) break;
            var page = RevealTranscriptPage(runtime, SessionRuntime.HistoryRevealStep, reserveAsRevealed: false);
            if (page.Count == 0) break;
            runtime.SuppressRowEvents = true;
            try
            {
                for (var i = page.Count - 1; i >= 0; i--) runtime.Rows.Insert(0, page[i]);
            }
            finally
            {
                runtime.SuppressRowEvents = false;
            }
        }
    }

    /// <summary>
    /// 重建渲染窗口。旧批行只解除订阅，保留成员工具行与思考行——
    /// 切换「显示思考」不应顺带丢掉缩略图。
    /// </summary>
    private void RebuildDisplay(SessionRuntime runtime)
    {
        var start = runtime.RowWindowStart;
        if (start < 0)
        {
            start = ComputeWindowStart(runtime);
            runtime.RowWindowStart = start;
        }
        start = Math.Clamp(start, 0, runtime.Rows.Count);
        runtime.RowWindowStart = start;
        var take = runtime.Rows.Count - start;
        var slice = runtime.Rows.Skip(start).Take(take).ToList();
        var groups = GroupToolRows(slice, runtime);
        // 取证：重建窗口这一拍的首屏正文量决定原生渲染峰值（长会话回放的关键口径）。
        if (StartTrace.Enabled)
        {
            long chars = 0;
            var max = 0;
            var maxKind = "";
            foreach (var row in slice)
            {
                var c = row.EstimatedChars;
                chars += c;
                if (c <= max) continue;
                max = c;
                maxKind = row.GetType().Name;
            }
            StartTrace.Mark($"replay.window start={start} rows={take} groups={groups.Count} chars={chars} " +
                            $"max={max} maxKind={maxKind}");
        }
        foreach (var row in runtime.DisplayRows)
        {
            switch (row)
            {
                case ToolBatchRow batch: batch.Dispose(); break;
                case TruncationRow truncation:
                    foreach (var item in truncation.Items)
                        (item as ToolBatchRow)?.Dispose();
                    break;
            }
        }
        runtime.DisplayRows.Clear();
        foreach (var row in groups) runtime.DisplayRows.Add(row);
        RefreshDisplaySnapshot(runtime);
        if (ReferenceEquals(runtime, _activeSession))
        {
            NotifyEarlierChanged();
            OnPropertyChanged(nameof(IsTranscriptEmpty));
        }
    }
    [RelayCommand]
    private async Task LoadEarlierAsync()
    {
        if (_activeSession is not { } runtime || runtime.Replaying) return;
        var display = runtime.DisplayRows;
        var start = runtime.RowWindowStart;
        if (display.Count == 0 && runtime.ArchivedRemaining == 0 && !runtime.HasTranscriptEarlier) return;

        if (start <= 0)
        {
            // 数据层已到顶（更早的行被行数 / 正文预算裁掉了）：从磁盘档案异步读回一页。
            // 读盘期间可能切走会话 / 回放重开：回来后按运行时是否仍是当前会话重新判定。
            var page = await runtime.RevealArchivedAsync(SessionRuntime.HistoryRevealStep).ConfigureAwait(true);
            if (page.Count == 0)
            {
                // 会话内档案翻完：从 Grok 的 updates.jsonl 按游标继续向前读一页。
                page = RevealTranscriptPage(runtime, SessionRuntime.HistoryRevealStep);
            }
            if (page.Count == 0) return;
            if (!ReferenceEquals(runtime, _activeSession))
            {
                // 会话已切走：档案页按原位置归还（TakeTailAsync 已经把它从段文件里扣掉），
                // 切回来还能继续翻；Grok 档案页没有缓存副本，直接丢弃。
                if (page[0].RestoredFromTranscript is true) runtime.DiscardArchived(page);
                else runtime.ReturnArchived(page);
                return;
            }
            if (runtime.Replaying)
            {
                // 回放重开：行集合清空时档案已一并清掉，这一页属于已废弃的旧历史。
                runtime.DiscardArchived(page);
                return;
            }
            // 复活的是比现有行更早的历史：档案页取负数区间，重建窗口后仍按到达顺序排在最前；
            // Grok 档案页在读取时已经分好负数序号。
            if (page[0].RestoredFromTranscript is not true)
            {
                var headSeq = runtime.TakeHeadSeq(page.Count);
                for (var i = 0; i < page.Count; i++) page[i].Seq = headSeq + i;
            }
            runtime.SuppressRowEvents = true;
            try
            {
                for (var i = page.Count - 1; i >= 0; i--) runtime.Rows.Insert(0, page[i]);
            }
            finally
            {
                runtime.SuppressRowEvents = false;
            }
            runtime.RowWindowStart = 0;
            // 用户点「显示更早」翻出的历史同样钉住窗口头：下一条输入不能把它重新折回
            // （R4；按 ChatACP 语义默认窗口会在下一条输入时重算，这里是有意差异）。
            runtime.RowWindowPinned = true;
            RebuildDisplay(runtime);
            NotifyEarlierChanged();
            OnPropertyChanged(nameof(IsTranscriptEmpty));
            HistoryRevealed?.Invoke();
            return;
        }

        // ChatACP 的 showEarlier：把冻结的窗口头按固定步长前移（clamp 0），不按倍数翻。
        var from = Math.Max(0, start - SessionRuntime.HistoryRevealStep);
        if (from >= start) return;

        // 只补窗口头到当前窗口起点之间还没进过渲染窗口的行；起点之后已经显示的部分不重复插入。
        var first = RowsIndexOf(display[0]);
        var upTo = first < 0 ? start : Math.Min(first, start);
        var inserted = upTo > from;
        if (inserted)
        {
            var groups = GroupToolRows(runtime.Rows.Skip(from).Take(upTo - from).ToList(), runtime);
            for (var i = groups.Count - 1; i >= 0; i--) display.Insert(0, groups[i]);
        }
        runtime.RowWindowStart = from;
        runtime.RowWindowPinned = true;

        // 窗口头部可能把同一 run 切在两段：补历史后统一重整，跨窗口边界也合并成一个组头；
        // 历史里可能还有未折叠的长 run，整窗重扫一次截断组（只扫尾段会漏掉它们）。
        NormalizeDisplayRuns(display, runtime);
        CollapseTruncation(display, fullScan: true);

        RefreshDisplaySnapshot(runtime);
        NotifyEarlierChanged();
        OnPropertyChanged(nameof(IsTranscriptEmpty));
        if (inserted) HistoryRevealed?.Invoke();
    }

    /// <summary>
    /// 「显示更早」翻到会话内档案之前：从 Grok 的 <c>updates.jsonl</c> 按游标向前读一页，
    /// 在临时运行时里重建这一页的行（复用同一条 Apply 渲染路径），只把最后一段插回会话流。
    /// 档案是唯一历史来源，COAX 不落盘自己的副本。
    /// </summary>
    private List<TranscriptRow> RevealTranscriptPage(SessionRuntime runtime, int keep, bool reserveAsRevealed = true)
    {
        if (runtime.Transcript is not { } log || runtime.TranscriptCursor <= 0) return [];
        TranscriptSlice slice;
        try
        {
            slice = log.ReadBefore(runtime.TranscriptCursor);
        }
        catch (Exception ex)
        {
            AddLog($"读取 Grok 会话档案失败：{ex.Message}", "agent");
            return [];
        }
        if (slice.Count == 0)
        {
            runtime.TranscriptCursor = 0;
            NotifyEarlierChanged();
            return [];
        }

        // 临时运行时承接这一页的渲染：不占进程额度、不动当前会话流；行对象随后搬到真实集合。
        var scratch = new SessionRuntime
        {
            LocalId = runtime.LocalId + ":transcript",
            Session = runtime.Session,
            Workspace = runtime.Workspace,
            Replaying = true,
        };
        var rowCounts = new int[slice.Count];
        for (var i = 0; i < slice.Count; i++)
        {
            if (slice.ParseAt(i) is { } update) Apply(update, scratch);
            rowCounts[i] = scratch.Rows.Count;
        }
        scratch.AssistantRow?.FinalizeStreaming();
        var total = scratch.Rows.Count;
        if (total == 0)
        {
            runtime.TranscriptCursor = slice.StartOffset;
            NotifyEarlierChanged();
            return [];
        }

        // 这一页取离当前窗口最近的 keep 行：更早的半页留给下一次翻页。
        var take = Math.Min(keep, total);
        var firstKept = total - take;
        // 第一行被保留的事件：下一页从这个事件之前继续读。
        var cut = slice.Count - 1;
        for (var i = 0; i < rowCounts.Length; i++)
        {
            if (rowCounts[i] > firstKept)
            {
                cut = i;
                break;
            }
        }

        var rows = new List<TranscriptRow>(take);
        for (var i = 0; i < firstKept; i++) scratch.Rows[i].Dispose();
        for (var i = firstKept; i < total; i++)
        {
            var row = scratch.Rows[i];
            if (row is AssistantRow assistant) assistant.FinalizeStreaming();
            // 历史页没有后续状态更新：运行中的工具 / 思考按「历史回放」收尾，不留在转圈态。
            if (row is ToolRow tool && tool.IsRunning) tool.Status = "历史回放";
            if (row is ThoughtRow thought && thought.IsRunning) thought.MarkDone();
            row.RestoredFromTranscript = true;
            row.RevealedFromArchive = false;
            rows.Add(row);
        }
        runtime.TranscriptCursor = slice.OffsetOf(cut);

        var headSeq = runtime.TakeHeadSeq(rows.Count);
        for (var i = 0; i < rows.Count; i++) rows[i].Seq = headSeq + i;
        if (reserveAsRevealed) runtime.ReserveRevealed(rows);
        return rows;
    }

    [RelayCommand]
    private void JumpToBottom()
    {
        AtBottom = true;
        ScrollRequested?.Invoke();
    }

    /// <summary>剪贴板写不了 UI 线程之外的调用，交给视图执行。</summary>
    public event Action<string>? CopyRequested;

    /// <summary>
    /// 「显示更早」真的插入了更早的行：视图据此重建虚拟化面板的估计并把视口钉回窗口顶部。
    /// 面板的行高估计取自「已实现行的均值」，翻页瞬间均值仍来自旧视口里的长正文行，
    /// 不重置会让 extent 虚高十几万像素（实测 91 行报 184574）。
    /// </summary>
    public event Action? HistoryRevealed;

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
        // 到点先标「正在消失」让视图播淡出，淡出结束再从集合移除：此前是到点直接删，
        // 观感上是整块凭空消失。动效关闭时视图不播过渡，这多出的 180 ms 只是保留期。
        _ = Task.Delay(TimeSpan.FromSeconds(3.2)).ContinueWith(_ => Post(() =>
        {
            toast.IsLeaving = true;
            _ = Task.Delay(TimeSpan.FromMilliseconds(180)).ContinueWith(_ => Post(() =>
            {
                if (Toasts.Contains(toast)) Toasts.Remove(toast);
            }));
        }));
    });

    /// <summary>工具详情的 JSON 卡（V2.10）：单图标复制原始 JSON，不做格式化。</summary>
    [RelayCommand]
    private void CopyToolSection(ToolSection? section)
    {
        if (section is null || !section.IsJson) return;
        CopyRequested?.Invoke(section.Body);
        ShowToast("已复制 JSON");
    }

    /// <summary>工具输出全文浮层（「查看全文」）：内联段按字符上限渲染，完整正文在这里滚动查看。</summary>
    [ObservableProperty]
    private bool _toolOutputOpen;

    [ObservableProperty]
    private string _toolOutputTitle = "";

    [ObservableProperty]
    private string _toolOutputText = "";

    partial void OnToolOutputOpenChanged(bool value) => NotifyOverlayState();

    [RelayCommand]
    private async Task ShowToolOutputAsync(ToolRow? row)
    {
        if (row is null) return;
        // 完整正文（大输出按需从临时文件回填），内联前缀只是展示裁剪；读盘不占 UI 线程。
        var text = await row.ReadFullOutputAsync();
        if (text.Length == 0) text = row.OutputSection?.Body ?? "";
        if (text.Length == 0) return;
        ToolOutputTitle = row.Title;
        ToolOutputText = text;
        ToolOutputOpen = true;
    }

    [RelayCommand]
    private void CopyToolOutput()
    {
        if (ToolOutputText.Length == 0) return;
        CopyRequested?.Invoke(ToolOutputText);
        ShowToast("已复制完整输出");
    }

    /// <summary>工具批组头的「复制本组摘要」（标签 + 成员标题与状态）。</summary>
    [RelayCommand]
    private void CopyToolBatch(ToolBatchRow? row)
    {
        if (row is null || row.Items.Count == 0) return;
        CopyRequested?.Invoke(row.CopyText);
        ShowToast("已复制本组摘要");
    }

    // ── 回合快照（需求 3：影子 Git 的 refs/turns，保留 3 天）──

    [ObservableProperty]
    private bool _turnHistoryOpen;

    [ObservableProperty]
    private TurnHistoryRow? _selectedTurnHistory;

    [ObservableProperty]
    private string _turnHistoryDiff = "";

    public ObservableCollection<TurnHistoryRow> TurnHistoryRows { get; } = [];

    public bool HasTurnHistoryDiff => TurnHistoryDiff.Length > 0;

    /// <summary>暂停记录：暂停后新回合不再进影子仓库，已有记录仍可查看 / 恢复。</summary>
    [ObservableProperty]
    private bool _turnHistoryPaused;

    public string TurnHistoryPauseText => TurnHistoryPaused ? "继续记录" : "暂停记录";

    partial void OnTurnHistoryPausedChanged(bool value)
    {
        Runtime.TurnHistory.Paused = value;
        OnPropertyChanged(nameof(TurnHistoryPauseText));
    }

    partial void OnTurnHistoryOpenChanged(bool value) => NotifyOverlayState();

    partial void OnTurnHistoryDiffChanged(string value) => OnPropertyChanged(nameof(HasTurnHistoryDiff));

    private bool _turnHistoryBusy;

    [RelayCommand]
    private async Task OpenTurnHistory()
    {
        if (_turnHistoryBusy) return;
        _turnHistoryBusy = true;
        try
        {
            TurnHistoryRows.Clear();
            Post(() => TurnHistoryPaused = Runtime.TurnHistory.Paused);
            var records = await Runtime.TurnHistory.ListAsync().ConfigureAwait(false);
            Post(() =>
            {
                foreach (var record in records) TurnHistoryRows.Add(new TurnHistoryRow(record));
                TurnHistoryOpen = true;
            });
            if (records.Count > 0) await SelectTurnHistoryCoreAsync(0).ConfigureAwait(false);
            else Post(() => TurnHistoryDiff = "");
        }
        finally
        {
            _turnHistoryBusy = false;
        }
    }

    [RelayCommand]
    private Task SelectTurnHistory(TurnHistoryRow? row) => SelectTurnHistoryCoreAsync(row);

    private async Task SelectTurnHistoryCoreAsync(TurnHistoryRow? row)
    {
        Post(() =>
        {
            foreach (var item in TurnHistoryRows) item.IsSelected = ReferenceEquals(item, row);
            SelectedTurnHistory = row;
        });
        if (row is null)
        {
            Post(() => TurnHistoryDiff = "");
            return;
        }
        var index = TurnHistoryRows.IndexOf(row);
        // 每轮的 diff 固定为「发送时 base → 回合结束 end」；旧记录没有 base 时才退回下一条。
        var from = row.BaseCommit;
        if (from.Length == 0 && index >= 0 && index + 1 < TurnHistoryRows.Count)
            from = TurnHistoryRows[index + 1].Commit;
        var diff = await Runtime.TurnHistory.DiffAsync(from, row.Commit).ConfigureAwait(false);
        Post(() => TurnHistoryDiff = diff);
    }

    private async Task SelectTurnHistoryCoreAsync(int index)
    {
        if (index < 0 || index >= TurnHistoryRows.Count) return;
        await SelectTurnHistoryCoreAsync(TurnHistoryRows[index]).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task RestoreTurnHistory()
    {
        if (SelectedTurnHistory is not { } row) return;
        var (ok, message) = await Runtime.TurnHistory.RestoreAsync(row.Commit).ConfigureAwait(false);
        Post(() => ShowToast(message));
        if (!ok) return;
        // 恢复后磁盘与最近一次快照对齐：刷新 SCM 列表，再重新载入回合列表。
        _ = SourceControl.RefreshAsync();
        await OpenTurnHistory().ConfigureAwait(false);
    }

    /// <summary>暂停 / 继续回合快照记录。</summary>
    [RelayCommand]
    private void ToggleTurnHistoryPause() => TurnHistoryPaused = !TurnHistoryPaused;

    /// <summary>立即清除全部回合记录（影子 Git 里的 refs/turns，破坏性操作先确认）。</summary>
    [RelayCommand]
    private void ClearTurnHistory()
    {
        var service = Runtime.TurnHistory;
        SourceControl.Confirm("清除全部回合记录？",
            $"会删除本工作区的全部回合快照（{service.Root}），操作不可恢复。",
            async () =>
            {
                await service.ClearAsync().ConfigureAwait(false);
                Post(() =>
                {
                    TurnHistoryRows.Clear();
                    SelectedTurnHistory = null;
                    TurnHistoryDiff = "";
                    TurnHistoryOpen = false;
                    ShowToast("已清除全部回合记录");
                });
            });
    }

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
    [NotifyPropertyChangedFor(nameof(ShowEffortLabel))]
    [NotifyPropertyChangedFor(nameof(ComposerShowEffortGroup))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldEffort))]
    [NotifyPropertyChangedFor(nameof(HasComposerFoldedConfig))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldedConfigCount))]
    private bool _hasReasoningEffort;

    /// <summary>
    /// 中栏窄到放不下两个微标签时收起标签，只留下拉（dsh 的工具条本来就只有下拉）。
    /// 由 MainWindow 按输入卡实际宽度设置；默认 false，宽栏保持 MODEL / REASONING EFFORT 文案。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowModelLabel))]
    [NotifyPropertyChangedFor(nameof(ShowEffortLabel))]
    [NotifyPropertyChangedFor(nameof(ComposerShowEffortGroup))]
    private bool _composerCompact;

    // ── 主输入卡的选择器退让（与 worker 卡同一套 `.config-more-btn` / `.config-drawer` 语义）──
    // 中栏 436 宽时两个下拉连微标签都排不下一行：先收标签，再把尾部的组折进卡片内的「更多」抽屉，
    // 不让 ComboBox 被压成只剩一个箭头。

    /// <summary>MODEL 组是否直接排在工具条上；false 时它只在「更多」抽屉里出现。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowModelLabel))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldModel))]
    [NotifyPropertyChangedFor(nameof(HasComposerFoldedConfig))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldedConfigCount))]
    private bool _composerModelInline = true;

    /// <summary>REASONING EFFORT 组是否直接排在工具条上；false 时它只在「更多」抽屉里出现。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEffortLabel))]
    [NotifyPropertyChangedFor(nameof(ComposerShowEffortGroup))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldEffort))]
    [NotifyPropertyChangedFor(nameof(HasComposerFoldedConfig))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldedConfigCount))]
    private bool _composerEffortInline = true;

    /// <summary>卡片内的「更多配置」抽屉是否展开（nx `.config-drawer`，不是系统弹出层）。</summary>
    [ObservableProperty]
    private bool _composerConfigDrawerOpen;

    /// <summary>窄中栏下隐藏 MODEL 标签（下拉本身仍在）。</summary>
    public bool ShowModelLabel => !ComposerCompact && ComposerModelInline;

    /// <summary>窄中栏下隐藏 REASONING EFFORT 标签：模型没给取值域时整组都不显示。</summary>
    public bool ShowEffortLabel => HasReasoningEffort && ComposerEffortInline && !ComposerCompact;

    public bool ComposerShowEffortGroup => HasReasoningEffort && ComposerEffortInline;

    public bool ComposerFoldModel => !ComposerModelInline;

    public bool ComposerFoldEffort => HasReasoningEffort && !ComposerEffortInline;

    /// <summary>有组被折进抽屉时，工具条上出一枚「更多配置」按钮。</summary>
    public bool HasComposerFoldedConfig => ComposerFoldModel || ComposerFoldEffort;

    /// <summary>抽屉按钮上的计数（nx `.config-more-count`）。</summary>
    public int ComposerFoldedConfigCount => (ComposerFoldModel ? 1 : 0) + (ComposerFoldEffort ? 1 : 0);

    /// <summary>选中的推理强度标签；实际发给 agent 的是它对应的字符串 id。</summary>
    [ObservableProperty]
    private string? _selectedReasoningEffort;

    /// <summary>当前生效的推理强度 id（会话级，重启时经 <c>--reasoning-effort</c> 复用）。</summary>
    private string? _effortId;

    /// <summary>抑制下拉的程序化赋值（同步取值域时不应触发一次 set_config_option）。</summary>
    private bool _effortSync;

    /// <summary>重放模型选中（清空再落位）期间，不应把中间的 null 当成用户切换模型。</summary>
    private bool _replayingModelSelection;

    partial void OnSelectedReasoningEffortChanged(string? value)
    {
        if (_applyingState) return;
        _ = ApplyReasoningEffortAsync(value);
    }

    partial void OnSelectedModelChanged(string? value)
    {
        if (_applyingState || _replayingModelSelection) return;
        _ = ApplyModelAsync(value);
    }

    private async Task ApplyModelAsync(string? name)
    {
        // 回包写回发起时那条会话：await 期间切走，不能把 A 的模型写进 B 的页头。
        var runtime = _activeSession;
        if (runtime is null || runtime.Session.SessionId is null || string.IsNullOrWhiteSpace(name)) return;
        var session = runtime.Session;
        var model = session.Models.FirstOrDefault(m =>
            string.Equals(m.Name, name, StringComparison.Ordinal) ||
            string.Equals(m.ModelId, name, StringComparison.Ordinal));
        if (model is null) return;
        var modelName = model.Name ?? model.ModelId;
        if (string.Equals(runtime.ModelName, modelName, StringComparison.Ordinal)) return;

        try
        {
            await session.SetModelAsync(model.ModelId).ConfigureAwait(false);
            runtime.ModelName = modelName;
            Post(() =>
            {
                if (!ReferenceEquals(runtime, _activeSession)) return;
                ModelText = modelName;
                SyncModelMeta();
                ShowToast($"模型已切换为 {modelName}");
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
        _sessionAgent = active;
        AgentText = active?.DisplayName ?? "无 agent 预设";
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

    // ── 模型元信息与推理强度（composer 工具条的 MODEL / REASONING EFFORT）──

    /// <summary>
    /// 保证模型下拉有选中值。重建 ItemsSource（<c>Models.Clear()</c>）会把 SelectedItem 清空，
    /// 而 SelectedItem 是双向绑定，会把这个 null 回写成 <see cref="SelectedModel"/>；
    /// 因此填充完列表后必须按会话当前模型重新落一次。
    /// </summary>
    private void EnsureModelSelected()
    {
        var wanted = ResolveModelSelection();
        if (wanted.Length == 0 || string.Equals(SelectedModel, wanted, StringComparison.Ordinal)) return;
        SelectedModel = wanted;
    }

    /// <summary>按当前会话的模型 id / 文案从 <see cref="Models"/> 里取应选中的名字；取不到用第一项。</summary>
    private string ResolveModelSelection()
    {
        if (Models.Count == 0) return "";
        var id = _session?.CurrentModelId;
        return
            _session?.Models.FirstOrDefault(m => string.Equals(m.ModelId, id, StringComparison.Ordinal))?.Name
            ?? _session?.Models.FirstOrDefault(m => ModelText.Length > 0 && string.Equals(m.Name, ModelText, StringComparison.Ordinal))?.Name
            ?? Models.FirstOrDefault(name => ModelText.Length > 0 && string.Equals(name, ModelText, StringComparison.Ordinal))
            ?? Models[0];
    }

    /// <summary>
    /// 重放一次下拉选中：先置空再落回目标模型。ItemsSource 重建后控件的选区要经过一次清空
    /// 才会接受同一个值（实测只补一次 PropertyChanged 会被丢弃，控件停在 index=-1）。
    /// </summary>
    private void ReplayModelSelection()
    {
        var wanted = ResolveModelSelection();
        if (wanted.Length == 0) return;
        _replayingModelSelection = true;
        try
        {
            SelectedModel = null;
            SelectedModel = wanted;
        }
        finally
        {
            _replayingModelSelection = false;
        }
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
        var runtime = _activeSession;
        if (_effortSync || runtime is null || string.IsNullOrWhiteSpace(label)) return;
        var session = runtime.Session;
        var efforts = EffortsOf(CurrentModelInfo());
        var effort = efforts.FirstOrDefault(e =>
            string.Equals(LabelOf(e), label, StringComparison.Ordinal) ||
            string.Equals(e.Id, label, StringComparison.Ordinal));
        if (effort is null || string.Equals(runtime.EffortId, effort.Id, StringComparison.Ordinal)) return;
        try
        {
            await session.SetConfigOptionAsync("reasoning_effort", effort.Id).ConfigureAwait(false);
            // 强度先落会话：恢复路径读 runtime.EffortId，不依赖窗口当前字段。
            runtime.EffortId = effort.Id;
            Post(() =>
            {
                if (!ReferenceEquals(runtime, _activeSession)) return;
                _effortId = effort.Id;
                ShowToast($"推理强度已切换为 {label}");
            });
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                ShowToast("推理强度切换失败：" + ex.Message);
                if (ReferenceEquals(runtime, _activeSession)) SyncModelMeta();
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

    /// <summary>
    /// 待发送图片（发送成功后清空）。按会话各存一份：切换会话 / 工作区时连同草稿一起换，
    /// 图片不会跟着视图跨到另一条会话上。
    /// </summary>
    public ObservableCollection<ImageAttachment> PendingImages =>
        _activeSession?.PendingImages ?? _state.PendingImages;

    public bool HasPendingImages => PendingImages.Count > 0;

    public string ImageCountText => PendingImages.Count == 0 ? "" : $"{PendingImages.Count} 张图片";

    /// <summary>命令行/取证口：直接把图片加进待发送队列（不等读盘完成，队列在后台线程补齐）。</summary>
    public void AddImageAttachment(string path) => _ = AddImageAttachmentAsync(path);

    /// <summary>
    /// 附加图片。读盘与 Base64 都放到线程池：10 MB 的上限意味着最坏一次要在 UI 线程上
    /// 读完 10 MB 再生成 13.3 MB 的字符串，两者叠加能顶掉好几帧（图片附加是主输入路径）。
    /// 校验仍在 UI 线程做（队列计数与提示文案），只有字节与编码下沉。
    /// </summary>
    public async Task AddImageAttachmentAsync(string path)
    {
        // 取盘前先钉住目标集合：读盘期间用户可能切了会话，图片应落在发起附加的那条会话草稿上。
        var target = PendingImages;
        try
        {
            var mime = ImageMimeOf(path);
            if (mime is null) { AddLog($"不支持的图片格式：{path}", "attach"); return; }
            var info = new FileInfo(path);
            if (!info.Exists) { AddLog($"图片不存在：{path}", "attach"); return; }
            if (info.Length > MaxImageBytes) { AddLog($"图片超过 10 MB，未附加：{path}", "attach"); return; }
            if (target.Count >= MaxImages) { AddLog($"最多 {MaxImages} 张图片", "attach"); return; }
            var (bytes, base64) = await Task.Run(() =>
            {
                var raw = File.ReadAllBytes(path);
                return (raw, Convert.ToBase64String(raw));
            }).ConfigureAwait(true);
            // 并发边界：多个附加请求都能在 await 前通过上面的计数检查，回到 UI 线程后
            // 必须按目标队列再判一次，否则并发附加（连续粘贴/拖入 9 张）会突破上限。
            if (target.Count >= MaxImages) { AddLog($"最多 {MaxImages} 张图片", "attach"); return; }
            var attachment = new ImageAttachment(path, mime, base64, bytes.LongLength);
            target.Add(attachment);
            attachment.BeginLoadThumb();
            if (!ReferenceEquals(target, PendingImages)) return;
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
            if (!string.IsNullOrWhiteSpace(path)) await AddImageAttachmentAsync(path!).ConfigureAwait(true);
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

    public string GoalOriginLabel => "助手";

    /// <summary>浮层标题（对齐 ChatACP title）：Goal 与 Plan 都在时并列，只有其一时只写那一项。</summary>
    public string GoalPanelTitle => HasGoal
        ? HasPlanEntries || HasOrchestratorPanel ? "当前 Goal / Plan" : "当前 Goal"
        : HasPlanEntries ? "当前 Plan / TODO" : HasOrchestratorPanel ? "任务编排" : "Goal / Plan";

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
    public bool OverlayHostInteractive => AnyOverlayOpen || IsCreateWorkerOpen || IsWorkerMenuOpen;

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

    /// <summary>
    /// nx ContextDonut：本回合已用上下文占模型窗口的百分比
    /// （<c>pct = used &gt; 0 ? clamp(round(used / max * 100), 0, 100) : 0</c>，<c>max</c> 缺省 250000）。
    /// 无用量时返回 0，环上不画弧。
    /// </summary>
    public double ContextDonutPercent
    {
        get
        {
            if (ContextBudget.TurnUsed(_turnUsage) is not { } used || used <= 0) return 0;
            return ContextBudget.Percent(used, ContextWindowTokens());
        }
    }

    public bool ContextDonutOk => ContextDonutPercent is > 0 and <= 70;

    public bool ContextDonutWarn => ContextDonutPercent is > 70 and <= 90;

    public bool ContextDonutError => ContextDonutPercent > 90;

    public string ContextDonutTitle => ContextBudget.Title(_turnUsage, ContextWindowTokens());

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

    /// <summary>本回合权威用量（prompt 结果 _meta；实时值经 MergeLive 合并）。null 表示还没有用量。</summary>
    private ContextUsage? _turnUsage;

    /// <summary>ChatACP maybeUpdateLiveUsage 的节流门：节点白名单 → 1500 ms → 值去重。没有会话时兜底。</summary>
    private readonly ContextBudget.LiveUsageGate _defaultLiveUsageGate = new();

    /// <summary>节流门按会话各一份：后台回合的实时值不推进当前会话的去重基线与圆环。</summary>
    private ContextBudget.LiveUsageGate _liveUsageGate =>
        (_renderTarget ?? _activeSession)?.LiveUsageGate ?? _defaultLiveUsageGate;

    private long _turnTokens;

    /// <summary>本回合用量变化时刷新环的几何与分档。标题与弧共用同一份 ContextUsage，不在 UI 侧二次折算。</summary>
    private void SetTurnUsage(ContextUsage? usage)
    {
        _turnUsage = usage;
        // WorkspaceState 按标量落盘（切工作区 / 重启恢复仍只存一个数）。
        _turnTokens = ContextBudget.TurnUsed(usage) ?? 0;
        OnPropertyChanged(nameof(ContextDonutPercent));
        OnPropertyChanged(nameof(ContextDonutOk));
        OnPropertyChanged(nameof(ContextDonutWarn));
        OnPropertyChanged(nameof(ContextDonutError));
        OnPropertyChanged(nameof(ContextDonutTitle));
        OnPropertyChanged(nameof(ContextDonutArc));
    }

    // ── 取证（COAX_PROBE_CTX）：只暴露读数与最小注入面，不改生产路径 ──
    internal long ProbeTurnUsed => ContextBudget.TurnUsed(_turnUsage) ?? 0;

    internal int ProbeContextWindow => ContextWindowTokens();

    internal void ProbeResetLiveUsage() => _liveUsageGate.ResetForTurn();

    internal void ProbeApplyPromptUsage(JsonObject raw) =>
        SetTurnUsage(ContextBudget.FromPromptResult(raw));

    internal bool ProbeApplyLiveUsage(string node, long total, long nowMs)
    {
        if (!_liveUsageGate.TryAccept(node, total, nowMs)) return false;
        SetTurnUsage(ContextBudget.MergeLive(_turnUsage, total));
        return true;
    }
    /// <summary>只拿到标量时的兼容入口（工作区恢复 / 旧调用点）：包成只含 TurnUsed 的用量。</summary>
    private void SetTurnTokens(long tokens) => SetTurnUsage(
        tokens > 0 ? new ContextUsage(null, null, null, tokens, null, null, null) : null);

    /// <summary>
    /// 分母与 ChatACP <c>chatacp.contextWindow</c> 对齐：缺省 250000，非正数回落 250000。
    /// Coax 目前没有这个配置项，传 null 即与 ChatACP 未配置时同值。
    /// </summary>
    private static int ContextWindowTokens() => ContextBudget.ResolveWindow(null);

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
        ? "上下文用量：这个 worker 会话本回合尚未产生用量"
        : $"上下文：本回合 {_workerTurnTokens:N0} / {WorkerContextWindowTokens():N0} tokens（{WorkerDonutPercent:0}%）";

    public Geometry? WorkerDonutArc => DonutArc(WorkerDonutPercent);

    /// <summary>worker 焦点会话的分母：与主会话同一口径（ChatACP <c>chatacp.contextWindow</c> 缺省值）。</summary>
    private static int WorkerContextWindowTokens() => ContextBudget.ResolveWindow(null);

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
    private string _reverseRequestText = "";

    /// <summary>回合进行中提交的消息进队列，回合结束自动逐条发送（对标 dsh 排队消息 Edit/Remove、ChatACP dequeueSend）。</summary>
    /// <summary>当前会话的排队消息（每会话一份，切会话时换成目标会话的队列）。</summary>
    [ObservableProperty]
    private ObservableCollection<QueuedMessage> _queuedMessages = [];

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
        if (QueuedMessages.Remove(message))
        {
            RefreshQueued();
            return;
        }
        // 排队条只显示当前会话的队列；其它会话的条目也从自己的队列里删掉（防御绑定串台）。
        foreach (var runtime in _sessionRuntimes)
        {
            if (runtime.Queue.Remove(message) && ReferenceEquals(runtime, _activeSession)) RefreshQueued();
        }
    }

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
    private void RequestFollow()
    {
        if (!TargetIsActive || TargetReplaying) return;
        if (Interlocked.Exchange(ref _followQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _followQueued, 0);
            if (!TargetIsActive || TargetReplaying) return;
            FollowRequested?.Invoke();
        }, DispatcherPriority.Background);
    }

    /// <summary>新尾行请求：与流式请求同拍合并，但走 12 帧收敛（见 <see cref="NewTailRequested"/>）。</summary>
    private void RequestNewTail()
    {
        if (!TargetIsActive || TargetReplaying) return;
        if (Interlocked.Exchange(ref _tailQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _tailQueued, 0);
            if (!TargetIsActive || TargetReplaying) return;
            NewTailRequested?.Invoke();
        }, DispatcherPriority.Background);
    }

    /// <summary>C2 反馈：视图订阅后把焦点交回 composer 输入框。</summary>
    public event Action? ComposerFocusRequested;

    /// <summary>
    /// 后台会话需要用户注意（回合完成 / 失败 / 进程退出）。宿主在窗口失焦时闪任务栏；
    /// 由 <c>agents.json</c> 的 <c>ui.flashTaskbar</c>（缺省 true）控制开关。
    /// </summary>
    public event Action<SessionRuntime, string>? SessionAttention;

    /// <summary>是否允许任务栏闪烁（S7）。</summary>
    public bool FlashTaskbarEnabled => _agentsConfig.GetBool("ui", "flashTaskbar") ?? true;

    private void NotifyAttention(SessionRuntime runtime, string kind)
    {
        if (ReferenceEquals(runtime, _activeSession)) return;
        SessionAttention?.Invoke(runtime, kind);
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(SendTip));
        SendCommand.NotifyCanExecuteChanged();
    }

    partial void OnPaletteQueryChanged(string value) => RefreshPaletteHits();

    partial void OnPaletteOpenChanged(bool value)
    {
        if (!value) SelectPaletteRow(-1);
        NotifyOverlayState();
    }

    partial void OnHistoryOpenChanged(bool value)
    {
        ToggleHistoryCommand.NotifyCanExecuteChanged();
        NotifyOverlayState();
    }

    partial void OnShortcutsOpenChanged(bool value) => NotifyOverlayState();

    partial void OnInspectorOpenChanged(bool value)
    {
        NotifyOverlayState();
        NotifyMainPanels();
        if (value) RefreshInsChannels();
    }

    partial void OnSettingsOpenChanged(bool value)
    {
        NotifyOverlayState();
        if (!value) return;
        // 开关状态与只读事实表只在打开时取一次：点击「切换」不重复读盘 / 重建列表。
        LoadAutoContinue();
        RefreshSettingsFacts();
    }

    partial void OnDiffOpenChanged(bool value) => NotifyOverlayState();

    // OverlayHost.IsHitTestVisible 绑在 OverlayHostInteractive 上：漏通知时弹层可见但整层
    // 不接收指针输入（主题菜单、新建 Worker 弹层都踩过），所以每个浮层开关都要回发一次。
    partial void OnThemeMenuOpenChanged(bool value) => NotifyOverlayState();

    partial void OnIsCreateWorkerOpenChanged(bool value) => NotifyOverlayState();

    partial void OnIsWorkerMenuOpenChanged(bool value) => NotifyOverlayState();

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

    /// <summary>
    /// 从面板选中 slash 命令后回填 “/name ” 时抑制自动展开：刚收起的面板不该被回填文本立刻重开，
    /// 否则再按一次 Enter 会执行列表首项。
    /// </summary>
    private bool _suppressPaletteAutoOpen;

    partial void OnInputTextChanged(string value)
    {
        // 草稿按会话记：setter 每敲一次就同步到当前会话，切换标签 / 工作区时不丢也不串。
        if (!_applyingState && _activeSession is { } draftOwner) draftOwner.DraftText = value;
        // 输入以 “/” 开头时自动展开命令面板（对齐 ChatACP 的 slash palette）。
        if (!_suppressPaletteAutoOpen && value.StartsWith('/') && !PaletteOpen) OpenPalette();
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
            SelectMentionRow(-1);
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
                SelectMentionRow(MentionHits.Count > 0 ? 0 : -1);
            });
        });
    }

    /// <summary>@ 提及浮层 ↑/↓：在候选之间循环移动高亮（ChatACP suggest 优先级）。</summary>
    public void MoveMentionSelection(int delta)
    {
        if (MentionHits.Count == 0) return;
        var next = MentionIndex < 0 ? 0 : MentionIndex + delta;
        next %= MentionHits.Count;
        if (next < 0) next += MentionHits.Count;
        SelectMentionRow(next);
    }

    /// <summary>Enter / Tab 采用当前高亮的提及；没有候选时返回 false。</summary>
    public bool CommitMentionSelection()
    {
        if (MentionIndex < 0 || MentionIndex >= MentionHits.Count) return false;
        ApplyMention(MentionHits[MentionIndex]);
        return true;
    }

    /// <summary>Esc 收起提及浮层；在途查询作废。</summary>
    public void CloseMention()
    {
        MentionOpen = false;
        _mentionSeq++;
        SelectMentionRow(-1);
    }

    private void SelectMentionRow(int index)
    {
        MentionIndex = index;
        for (var i = 0; i < MentionHits.Count; i++) MentionHits[i].IsSelected = i == index;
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
        // 只替换 @token 这一段：token 后面还有正文时（例如 “@foo 再看这里”）保留原样。
        InputText = InputText[..at] + "@" + hit.Path + " " + InputText[end..];
        MentionOpen = false;
        _mentionSeq++; // 使在途查询过期
        SelectMentionRow(-1);
    }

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
        MemoryGuard.RequestFinishCollect(runtime.LocalId);
        var pending = MemoryGuard.PendingSessionCount;
        MemoryGuard.CancelFinishCollect(runtime.LocalId);
        StartTrace.Mark($"memory.probe.cancel key={runtime.LocalId} pending={pending}->{MemoryGuard.PendingSessionCount}");
    }

    /// <summary>
    /// 建会话的编排在控制层（<see cref="SessionController.CreateAsync"/>）：额度、启动、new / load、回放收尾。
    /// 视图模型只提供界面钩子；启动、取证与恢复路径都从这里进。
    /// </summary>
    /// <summary>取证：关掉上一轮重放创建的页签与 agent 进程（不动首轮主会话）。</summary>
    private async Task CloseReloadedTabsAsync(IReadOnlyList<string> ids)
    {
        List<SessionTabRow> stale = [];
        await Dispatcher.UIThread.InvokeAsync(() =>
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

    private Task<bool> CreateSessionAsync(string? loadSessionId, string? title = null,
        string? autoRunPrompt = null, SessionRuntime? replacing = null, WorkspaceState? workspace = null)
        => SessionController.CreateAsync(this, workspace ?? _state, loadSessionId, title, autoRunPrompt, replacing);

    /// <summary>恢复失败：把旧会话项放回原来的位置，保留它的排队消息、会话流与标签。</summary>
    private void RestoreReclaimedRuntime(WorkspaceState workspace, SessionRuntime old, int index, Exception error)
    {
        old.Rehydrating = false;
        if (!workspace.Sessions.Contains(old))
        {
            workspace.Sessions.Insert(Math.Clamp(index, 0, workspace.Sessions.Count), old);
        }
        old.StatusState = "error";
        old.StatusPill = "错误";
        old.StatusText = "恢复失败（本地会话项与排队消息已保留）：" + error.Message;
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
                ShowToast("会话恢复失败，本地状态已保留");
            });
        }
    }

    /// <summary>恢复成功：旧进程收尾、排队消息与续跑计数迁入新会话。</summary>
    private async Task RetireReplacedRuntimeAsync(WorkspaceState workspace, SessionRuntime old, SessionRuntime fresh)
    {
        // 队列与计数是 UI 状态：迁移统一在 UI 线程做，避免与排空 / 回合结束交叉。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var message in old.Queue.ToList())
            {
                old.Queue.Remove(message);
                fresh.Queue.Add(message);
            }
            fresh.AutoContinues = old.AutoContinues;
            old.Rehydrating = false;
        });
        old.ProcessLease?.Dispose();
        old.ProcessLease = null;
        try { await old.Session.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
        try { await old.Session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        Post(() =>
        {
            if (!ReferenceEquals(workspace, _state)) return;
            RefreshQueued();
            RefreshSessionTabs();
            AddLog($"会话已恢复（原 agent 配置）：{fresh.TrajectoryTitle}", "agent");
        });
    }

    /// <summary>
    /// E1：会话进程上限与空闲回收。额度是客户端级的：所有驻留工作区的会话一起计数，
    /// 超过 <c>sessions.maxSessions</c>（缺省 6）或空闲超过 <c>sessions.idleMinutes</c>（缺省 30 分钟）
    /// 的会话按最近使用顺序释放（窗口当前会话除外）。会话项保留（<see cref="SessionRuntime.Reclaimed"/>），
    /// 再激活走 <c>session/load</c>。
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
        while (true)
        {
            var live = LiveAgentCount();
            // 新建会话前要腾出一个位置（live == cap 就得回收）；周期巡检只在真正超额时动手，
            // 否则驻留会话会被每分钟一次的空转回收掉。
            var bytePressure = reservedBytes > 0 && !ProcessBudget.Shared.HasHeadroom(reservedBytes);
            var overCap = (needSlot ? live >= cap : live > cap) || bytePressure;
            var idleCutoff = DateTimeOffset.UtcNow - idle;
            var candidates = LiveSessions()
                .Where(x => !x.Runtime.Busy && !x.Runtime.Rehydrating
                            // 窗口当前显示的会话不回收：其余工作区 / 后台会话都可以让位。
                            && !(ReferenceEquals(x.State, _state) && ReferenceEquals(x.Runtime, _activeSession)))
                .OrderBy(x => x.Runtime.LastUsedAt)
                .ToList();
            var victim = overCap
                ? candidates.FirstOrDefault()
                : candidates.FirstOrDefault(x => x.Runtime.LastUsedAt < idleCutoff);
            if (victim.Runtime is null)
            {
                // 空位够了就放行；要位置却没有可回收对象就是满额。
                return (!needSlot || live < cap) && ProcessBudget.Shared.HasHeadroom(reservedBytes);
            }
            await ReclaimAsync(victim.State, victim.Runtime);
        }
    }

    /// <summary>所有驻留工作区里的未回收会话（客户端级额度的统计口径）。</summary>
    private IEnumerable<(WorkspaceState State, SessionRuntime Runtime)> LiveSessions()
    {
        var states = _host?.Residents.Values.ToList() ?? [];
        if (!states.Contains(_state)) states.Add(_state);
        foreach (var state in states)
        {
            foreach (var runtime in state.Sessions)
            {
                if (!runtime.Reclaimed) yield return (state, runtime);
            }
        }
    }

    private int LiveAgentCount() => LiveSessions().Count();

    /// <summary>回收一个会话进程：保留会话项，释放进程额度，标签与日志同步更新。</summary>
    private async Task ReclaimAsync(WorkspaceState state, SessionRuntime victim)
    {
        victim.Reclaimed = true;
        victim.Busy = false;
        victim.StatusPill = "已回收";
        victim.StatusText = "空闲回收：激活时按 session/load 恢复";
        victim.StatusState = "idle";
        // 回路绑的就是这条运行时：先中止，免得返工入口往已经停掉的进程里注入。
        state.ReviewLoop?.AbortIfSession(victim.LocalId, "会话已回收，复核回路中止");
        ReleaseLeaderSession(victim);
        victim.ProcessLease?.Dispose();
        victim.ProcessLease = null;
        try { await victim.Session.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
        try { await victim.Session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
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
            AddLog($"会话已回收（进程上限 / 空闲）：{label}", "agent");
        });
    }

    /// <summary>E1：激活一个已回收的会话 → 以同一 sessionId、原 agent 配置重新起 agent 并 session/load。</summary>
    private async Task RehydrateSessionAsync(SessionRuntime runtime)
    {
        if (runtime.Rehydrating || !runtime.Reclaimed) return;
        runtime.Rehydrating = true;
        StartTrace.Mark($"session.rehydrate.begin {runtime.LocalId} id={runtime.SessionId}");
        var loadId = runtime.SessionId;
        if (string.IsNullOrEmpty(loadId))
        {
            // 没有 ACP 会话 id 就没有可靠恢复路径：保持本地项，明确提示而不是悄悄新建一个空会话。
            runtime.Rehydrating = false;
            runtime.StatusPill = "已回收";
            runtime.StatusText = "无法自动恢复：会话没有可载入的 sessionId（本地状态已保留）";
            runtime.StatusState = "error";
            StartTrace.Mark($"session.rehydrate.skip {runtime.LocalId} no-id");
            Post(() =>
            {
                RefreshSessionTabs();
                AddLog($"会话 {runtime.TrajectoryTitle} 无法自动恢复（缺少 sessionId），本地状态已保留", "agent");
                ShowToast("该会话缺少可载入的 sessionId，已保留本地项");
            });
            return;
        }
        await CreateSessionAsync(loadId, runtime.Title, replacing: runtime,
            workspace: runtime.Workspace ?? _state).ConfigureAwait(true);
        StartTrace.Mark($"session.rehydrate.end {runtime.LocalId}");
    }

    /// <summary>会话标签的本地 id：取该工作区现有最大后缀 + 1（会话会被关闭，不能按 Count 推算）。</summary>
    private static string NextSessionLocalId(WorkspaceState workspace)
    {
        var max = 0;
        foreach (var runtime in workspace.Sessions)
        {
            var dash = runtime.LocalId.LastIndexOf('-');
            if (dash >= 0 && int.TryParse(runtime.LocalId[(dash + 1)..], out var n) && n > max) max = n;
        }
        return "session-" + (max + 1);
    }

    /// <summary>把一个新运行时接进它自己的工作区：订阅行集合；只有当前工作区才切视图。</summary>
    private void RegisterRuntime(WorkspaceState workspace, SessionRuntime runtime)
    {
        runtime.Workspace = workspace;
        runtime.Rows.CollectionChanged += (_, e) => OnRowsChanged(runtime, e);
        if (!workspace.Sessions.Contains(runtime)) workspace.Sessions.Add(runtime);
        if (ReferenceEquals(workspace, _state))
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

    /// <summary>
    /// leader 会话归属：把当前窗口写为属主。另一个活窗口持有同一会话时先请求接管，
    /// 等旧属主释放（上限 3 s），再落定自己的 owner（对齐 ChatACP §7.3）。
    /// 非 leader 会话直接跳过。
    /// </summary>
    public void ClaimLeaderSession(SessionRuntime runtime)
    {
        var sessionId = runtime.Session.SessionId;
        var store = _state.LeaderClaims;
        if (store is null || runtime.Session.LeaderAddress is null || string.IsNullOrEmpty(sessionId)) return;
        // session/load 后真实 cwd 可能与启动 cwd 不同（跨工作区交接）：claim 键必须跟它走，
        // 否则两个窗口各写一份 owner、同时驱动同一 leader 会话（审计 D-04）。
        var cwd = runtime.Session.LoadedCwd ?? runtime.Session.Cwd;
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
                    return;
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
                        runtime.StatusPill = "已被接管";
                        runtime.StatusText = $"会话由窗口 {staleOwner} 驱动（本窗口只订阅）";
                        runtime.StatusState = "ready";
                        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
                    });
                    runtime.LeaderClaims = store;
                    StartLeaderClaimWatch(runtime, sessionId, cwd);
                    OnPropertyChanged(nameof(StatusTip));
                    return;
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
                return;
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
                return;
            }

            runtime.LeaderClaims = store;
            StartLeaderClaimWatch(runtime, sessionId, cwd);
            OnPropertyChanged(nameof(StatusTip));
        }
        catch (Exception ex)
        {
            AddLog($"leader 会话归属写入失败（{sessionId}）：{ex.Message}", "agent");
        }
    }

    /// <summary>监听 claim：别的窗口请求接管或已经写成 owner 时，本窗口释放并停止驱动。</summary>
    private void StartLeaderClaimWatch(SessionRuntime runtime, string sessionId, string cwd)
    {
        var store = runtime.LeaderClaims ?? _state.LeaderClaims;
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
        runtime.LeaderClaims = null;
        runtime.LeaderClaimWatch?.Dispose();
        runtime.LeaderClaimWatch = null;
        Post(() =>
        {
            runtime.Rows.Add(new SystemRow($"leader 会话 {sessionId} 已被窗口 {byWindowId} 接管，本窗口停止驱动"));
            runtime.Busy = false;
            runtime.StatusPill = "已被接管";
            runtime.StatusText = "会话由另一个窗口驱动";
            runtime.StatusState = "ready";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            RefreshSessionTabs();
        });
        try
        {
            await runtime.Session.DetachLeaderAsync("takeover by " + byWindowId).ConfigureAwait(false);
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
        var sessionId = runtime.Session.SessionId;
        var store = runtime.LeaderClaims ?? _state.LeaderClaims;
        runtime.LeaderClaims = null;
        if (store is null || runtime.Session.LeaderAddress is null || string.IsNullOrEmpty(sessionId)) return;
        // 按登记时的键释放（载入后的真实 cwd 可能与启动 cwd 不同）。
        var claimCwd = runtime.LeaderClaimCwd ?? runtime.Session.LoadedCwd ?? runtime.Session.Cwd;
        runtime.LeaderClaimCwd = null;
        try { store.Release(sessionId, claimCwd); }
        catch (Exception ex) { AddLog($"leader 会话归属释放失败（{sessionId}）：{ex.Message}", "agent"); }
        OnPropertyChanged(nameof(StatusTip));
    }


    /// <summary>切到某个会话：只换视图，连接与会话流留在原处继续收流。</summary>
    public void ActivateSession(SessionRuntime runtime)
    {
        if (!_sessionRuntimes.Contains(runtime)) return;
        if (runtime.Reclaimed)
        {
            _ = RehydrateSessionAsync(runtime);
            return;
        }
        StartTrace.Mark($"session.activate {runtime.LocalId} title={runtime.TrajectoryTitle}");
        if (ReferenceEquals(runtime, _activeSession))
        {
            RefreshSessionTabs();
            return;
        }

        if (_activeSession is { } old)
        {
            old.DraftText = InputText;
            old.AtBottom = AtBottom;
            old.StatusPill = StatusPill;
            old.StatusText = StatusText;
            old.StatusState = StatusState;
            old.UsageText = UsageText;
            old.Busy = IsBusy;
            old.Title = ActiveSessionTitle;
            // id 以 ACP 连接返回的为准；页头文本可能已被 agent 推来的标题替换。
            if (old.Session.SessionId is { Length: > 0 } oldSessionId) old.SessionId = oldSessionId;
            // 圆环随会话走：切走前把当前用量留在原会话上。
            old.TurnUsage = _turnUsage;
            // 后台会话只留最近一段：切回来仍能接着往上翻，旧画面不再占着整份正文与工具输出。
            old.TrimInactive();
        }

        _activeSession = runtime;
        _session = runtime.Session;
        // 草稿 / 待发图片 / 浮层都按会话换：输入框恢复这条会话自己的内容，A 的半句话不会发到 B。
        InputText = runtime.DraftText;
        PaletteOpen = false;
        if (MentionOpen) MentionOpen = false;
        if (GoalOpen) GoalOpen = false;
        OnPropertyChanged(nameof(PendingImages));
        OnPropertyChanged(nameof(HasPendingImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
        // 输入历史按窗口一条：换会话时退出浏览态，草稿不跨会话带过去。
        InputHistory.Reset();
        OnPropertyChanged(nameof(HasSession));
        // 目标会话的用量重新投影；没有记录时回到 0，实时门控也从这一刻重新起算。
        _liveUsageGate.ResetForTurn();
        SetTurnUsage(runtime.TurnUsage);
        // 输入队列按会话分开：切会话时输入框下的排队条换成目标会话自己的队列。
        QueuedMessages = runtime.Queue;
        RefreshQueued();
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

        Models.Clear();
        foreach (var m in runtime.Session.Models)
        {
            var name = m.Name ?? m.ModelId;
            if (!Models.Contains(name)) Models.Add(name);
        }
        if (runtime.ModelName.Length > 0) ModelText = runtime.ModelName;
        _effortId = runtime.EffortId;
        SyncModelMeta();
        EnsureModelSelected();
        ProjectCommands(runtime.Commands);
        SyncSessionAgent(runtime);

        RefreshTrajectory();
        runtime.Unread = 0;
        UnreadCount = 0;
        AtBottom = runtime.AtBottom;
        RefreshSessionTabs();
        // 切到 / 切离一个正在回放的会话：浮条跟着当前会话走。
        UpdateReplayBanner();
        SessionViewChanged?.Invoke(runtime);
    }

    /// <summary>
    /// 没有活动会话时的页头状态：冷启动（空工作区，未起过 agent）与关闭最后一个会话共用这一份文案，
    /// 避免页头长期停在「启动中」、额度胶囊长期停在「额度读取中…」。
    /// </summary>
    private void SetIdleStatus()
    {
        StatusPill = "就绪";
        StatusText = "没有打开的会话";
        StatusState = "ready";
        QuotaText = "未连接";
        QuotaTooltip = "订阅额度：agent 启动后读取";
    }

    /// <summary>把运行时的状态档映射到页头（只对当前会话调用）。</summary>
    private void ApplyRuntimeStatus(SessionRuntime runtime)
    {
        if (!ReferenceEquals(runtime, _activeSession)) return;
        StatusPill = runtime.StatusPill;
        StatusText = runtime.StatusText;
        StatusState = runtime.StatusState;
        UsageText = runtime.UsageText;
        IsBusy = runtime.Busy;
        RefreshAgentRunPage();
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
    private static void RefreshSessionTabsFor(WorkspaceState state)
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
                ? "已回收"
                : runtime.Busy ? "运行中" : runtime.StatusState == "error" ? "错误" : "空闲";
            row.Tip = runtime.SessionId.Length > 0
                ? $"{runtime.LocalId} · {runtime.SessionId}"
                : runtime.LocalId;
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
        row.Status = runtime.Busy ? "运行中" : runtime.StatusState == "error" ? "错误" : "空闲";
    }

    /// <summary>左栏点会话标签：切视图（后台会话继续收流）；别的工作区的标签交给宿主切过去。</summary>
    [RelayCommand]
    private void ActivateSessionTab(SessionTabRow? tab)
    {
        if (tab is null) return;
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
        owner.ReviewLoop?.AbortIfSession(runtime.LocalId, "SESSION_CLOSED");
        ReleaseLeaderSession(runtime);
        runtime.ProcessLease?.Dispose();
        runtime.ProcessLease = null;
        try { await runtime.Session.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
        try { await runtime.Session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        // 未应用的更新与它的溢出文件一起收尾（进程停了不会再有人消费）。
        runtime.ClearPendingUpdates();
        // 磁盘档案随会话关闭一起删掉：段文件在临时目录，不清理会随会话数累积。
        runtime.DisposeArchive();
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
                }
            }
            RefreshSessionTabs();
            AddAction("已关闭会话 " + runtime.TrajectoryTitle, "agent", "已关闭会话");
        });
    }

    /// <summary>
    /// session/new 的 MCP 列表：内置端点按角色过滤后在前，预设 <c>mcpServers</c> 追加在后，
    /// 同名（忽略大小写）以内置为准，避免 agent 侧出现两个同名服务器。
    /// </summary>
    /// <param name="workspace">发起建会话的工作区：MCP / WCI 开关取它的运行时。</param>
    /// <param name="role">primary | worker-readonly | worker-full。</param>
    /// <param name="agent">按哪个预设过滤（恢复已回收会话时传原预设，不读页头当前选择）。</param>
    private IReadOnlyList<JsonObject> BuildSessionMcpServers(WorkspaceState workspace, string role,
        AgentPreset? agent = null)
    {
        agent ??= workspace.SelectedAgent;
        var services = workspace.Runtime ??= BuildRuntime(workspace);
        var servers = services.Surface.FilterServers(services.Mcp.BuildMcpServers(WantedMcpNames(workspace)), role)
            .Where(server => AllowedForAgent(Json.StrOf(server, "name"), agent))
            .ToList();
        var preset = agent?.McpServers;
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

    /// <summary>
    /// 本次会话真正要下发的内置端点：关掉的索引 / 关掉或不可派的 worker 池不再挂空端点。
    /// agent 与 role 的过滤仍由 <see cref="McpToolSurface.FilterServers"/> 与 per-agent 白名单负责。
    /// </summary>
    private IReadOnlyList<string> WantedMcpNames(WorkspaceState workspace)
    {
        var names = new List<string> { "chatacp-tools", "chatacp-context" };
        if (workspace.Runtime?.Wci.Config.Enabled ?? true) names.Add("chatacp-wci");
        var workersEnabled = _agentsConfig.GetBool("workers", "enabled") ?? true;
        var injectToPrimary = _agentsConfig.GetBool("workers", "injectMcpToPrimary") ?? true;
        var allowSpawn = _agentsConfig.GetBool("workers", "allowWorkerSpawn") ?? false;
        if (workersEnabled && (injectToPrimary || allowSpawn)) names.Add("chatacp-workers");
        return names;
    }

    /// <summary>
    /// per-agent 的内置 MCP 白名单：<c>mcpTools</c> 管 chatacp-tools，<c>wci</c> 管 chatacp-wci，
    /// <c>mcpWorkers</c> 管 chatacp-workers；未写（null）时沿用全局注入规则。
    /// </summary>
    private static bool AllowedForAgent(string? name, AgentPreset? agent)
    {
        if (agent is null || string.IsNullOrEmpty(name)) return true;
        return name switch
        {
            "chatacp-tools" => agent.McpTools ?? true,
            "chatacp-wci" => agent.Wci ?? true,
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

        // 页头选中的预设：grok 系走 grok 的参数面（含决策 §11-6 的 --no-leader 与模型/强度开关），
        // 其余按 agents.json 的原样命令行启动（`kimi acp`、`codex-acp`、`agy_acp_server.exe`）。
        // 恢复旧会话时由调用方传入原预设，不跟随当前下拉。
        var preset = agentOverride ?? workspace.SelectedAgent;
        var verbatim = preset is not null
            && !string.Equals(preset.Id, LocalAgentId, StringComparison.Ordinal)
            && !string.Equals(preset.Id, "grok", StringComparison.Ordinal);
        if (!verbatim && executable is null) executable = preset?.Command;

        // 需求 2（2026-12-04）：Grok 系改用自带文件工具并由 tool_call_update 回报结果，
        // 默认不再声明 / 服务 ACP 反向 fs；agents.json 显式写 acpFsBridge 时仍按预设能力位（对照实验）。
        var fs = preset?.FsBridge is { Length: > 0 }
            ? preset.FsBridgeCaps
            : verbatim ? (Read: true, Write: true) : (Read: false, Write: false);
        // 发起方工作区的强度 / cwd：等待进程额度期间用户切走，也不会拿另一个工作区的选择起进程。
        var effortId = ReferenceEquals(workspace, _state)
            ? _effortId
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
            // leader 共享后端只对 grok 系生效；verbatim 预设（kimi/codex）不认这条通道。
            LeaderEnabled = !verbatim && !Program.UseMockAgent && Program.UseLeader,
            LeaderPipe = Program.LeaderPipe,
            LeaderSocket = Program.LeaderSocket,
            // §4-7：agent 进程由 Coax.AcpHost 持有；宿主缺失时 GrokSession 自己回退 stdio。
            HostTransport = AcpHostTransport.Available,
            Log = message => Post(() => AddLog(message, "agent")),
        };
    }

    private void Hook(SessionRuntime runtime)
    {
        var session = runtime.Session;
        // 更新先入队再按批应用：历史回放一次推上万条，逐条 Post 会占满 Normal 优先级的
        // Dispatcher 队列，输入与渲染都排不上（载入期间整个窗口像卡死）。
        session.Update += update => runtime.Controller.Enqueue(update);
        session.SessionNotification += note => Post(() => ApplyNotification(note, runtime));
        session.VendorNotification += (method, payload) => Post(() => AddLog($"{method} {Summarize(payload)}", "vendor"));
        session.ModelsChanged += models => Post(() =>
        {
            if (!ReferenceEquals(runtime, _activeSession)) return;
            Models.Clear();
            foreach (var m in models)
            {
                var name = m.Name ?? m.ModelId;
                if (!Models.Contains(name)) Models.Add(name);
            }
            SyncModelMeta();
            EnsureModelSelected();
        });
        session.LiveSessionsChanged += live => _ = RefreshSessionsAsync(runtime.Workspace);
        session.FileWritten += written => Post(() =>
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
        session.PermissionRequested += request => Post(() =>
        {
            // 前台会话照旧直接出卡；后台会话把卡写进它自己的会话流并记未读。
            // 跨工作区的会话不在当前会话列表里，ActivateSession 无法切过去，绝不能把审批落到当前 Rows。
            if (ReferenceEquals(runtime.Workspace, _state) && !ReferenceEquals(runtime, _activeSession))
                ActivateSession(runtime);
            ShowPermissionCard(runtime, request);
        });
        session.ProcessExited += code => Post(() =>
        {
            runtime.Busy = false;
            // E1：空闲 / 超额回收是我们自己停的进程，不能把它记成错误状态。
            if (runtime.Reclaimed)
            {
                RefreshSessionTabs();
                return;
            }
            runtime.StatusPill = "错误";
            runtime.StatusText = $"agent 进程已退出 (code={code?.ToString() ?? "null"})";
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

        session.PermissionSelector = request => RequestPermissionAsync(runtime, request);
        session.ElicitationHandler = parameters => RequestElicitationAsync(runtime, parameters);
        session.ExitPlanModeHandler = parameters => RequestExitPlanModeAsync(runtime, parameters);
        session.InteractionResolved += toolCallId =>
            Post(() => DismissInteractionCard(runtime, toolCallId));
        session.LeaderReconnecting += () => Post(() =>
        {
            AddLog($"leader 会话 {runtime.Session.SessionId} 连接断开，正在重连（新消息排队）", "agent");
            runtime.StatusPill = "重连中";
            runtime.StatusText = "leader 连接断开，正在重连";
            runtime.StatusState = "running";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        });
        session.LeaderReconnected += () => Post(() =>
        {
            AddLog($"leader 会话 {runtime.Session.SessionId} 已重连并重放（{runtime.Session.LeaderAddress}）", "agent");
            runtime.StatusPill = "就绪";
            runtime.StatusText = "leader 连接已恢复";
            runtime.StatusState = "ready";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            // 重连期排队的新消息在这里补发（SendAsync 把重连当忙碌）。
            _ = runtime.Controller.DrainQueueAsync();
        });
        session.LeaderReconnectGaveUp += () => Post(() =>
        {
            AddLog($"leader 会话 {runtime.Session.SessionId} 重连预算耗尽，会话不可用", "error");
            runtime.Busy = false;
            runtime.StatusPill = "错误";
            runtime.StatusText = "leader 重连失败";
            runtime.StatusState = "error";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            RefreshSessionTabs();
        });
        // §4-7：agent 宿主进程退出只影响子进程，界面进程按退避重启宿主并回载会话。
        session.HostReconnecting += () => Post(() =>
        {
            AddLog($"会话 {runtime.Session.SessionId} 的 agent 宿主已退出，正在重启并回载（新消息排队）", "agent");
            runtime.StatusPill = "恢复中";
            runtime.StatusText = "agent 宿主已退出，正在恢复";
            runtime.StatusState = "running";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        });
        session.HostReconnected += () => Post(() =>
        {
            AddLog($"会话 {runtime.Session.SessionId} 的 agent 宿主已恢复", "agent");
            runtime.StatusPill = "就绪";
            runtime.StatusText = "agent 宿主已恢复";
            runtime.StatusState = "ready";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            _ = runtime.Controller.DrainQueueAsync();
        });
        session.HostReconnectGaveUp += () => Post(() =>
        {
            AddLog($"会话 {runtime.Session.SessionId} 的 agent 宿主恢复预算耗尽，会话不可用", "error");
            runtime.Busy = false;
            runtime.StatusPill = "错误";
            runtime.StatusText = "agent 宿主恢复失败";
            runtime.StatusState = "error";
            if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
            RefreshSessionTabs();
        });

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
        // 重启只作用于发起方工作区的当前会话：await 期间切走也不把清理 / 新会话落错地方。
        var workspace = _state;
        var old = workspace.ActiveSession;
        if (old is not null)
        {
            // 切换 agent：只有目标确实属于旧会话时才撤投影；别的会话的目标不能被顺手清掉。
            if (workspace.ReviewLoop?.ClearGoalIfSession(old.LocalId, "AGENT_RESTART") == true)
                ClearGoalProjection(workspace);
            workspace.Sessions.Remove(old);
            if (ReferenceEquals(workspace.ActiveSession, old)) workspace.ActiveSession = null;
            ReleaseLeaderSession(old);
            try { await old.Session.StopAsync().ConfigureAwait(false); }
            catch { /* 进程可能已退出 */ }
            try { await old.Session.DisposeAsync().ConfigureAwait(false); }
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
            AddAction("已重启会话", "agent", "已重启会话");
            RefreshSessionTabs();
        });
        StartTrace.Mark("session.restart");
        await CreateSessionAsync(null, null, prompt, workspace: workspace).ConfigureAwait(false);
    }

    // ───────────────────────────── 发送与更新 ─────────────────────────────

    // 允许并发：回合进行中按回车 / 点发送走会话自己的输入队列（SendTip 的「排队」文案），
    // 不因 AsyncRelayCommand.IsRunning 把第二次发送挡在门外。
    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    private async Task SendAsync()
    {
        var images = PendingImages.ToList();
        var text = InputText?.Trim() ?? "";
        // 编排运行 / 复核期间的用户发送是细调（取消在途通道回合、采纳下一用户回合），
        // 规划期仍按接管处理（D9）。判定必须在发送前做：这条消息随后照常发出。
        HandleOrchestrationSend(text);
        // 钉住发送目标：自动建会话要等 agent 起来，期间用户可能切到别的工作区 / 会话，
        // 消息必须落在发起发送的那条会话上，而不是解析到切换后的 _activeSession。
        var ownerState = _state;
        var origin = _activeSession;
        if (images.Count > 0) ClearPendingImages();
        // 空工作区（默认不启动 agent）：首条消息就地起一个 agent，再把这一轮发出去。
        // 顺序与 dsh 的 blank session 一致——先建会话（session/new），再送 prompt。
        if (origin is null)
        {
            StartTrace.Mark("session.send.autocreate");
            await CreateSessionAsync(null, workspace: ownerState).ConfigureAwait(true);
            origin = ownerState.ActiveSession;
            if (origin is null)
            {
                ShowToast("agent 启动失败，消息未发送");
                return;
            }
        }
        await SendTextAsync(text, images: images, target: origin).ConfigureAwait(true);
    }

    [RelayCommand]
    private void UseCommand(CommandItem? item)
    {
        if (item is null) return;
        PaletteOpen = false;
        SelectPaletteRow(-1);
        if (item.Source == "agent")
        {
            _suppressPaletteAutoOpen = true;
            try { InputText = "/" + item.Name + " "; }
            finally { _suppressPaletteAutoOpen = false; }
            return;
        }
        RunAppCommand(item.Name);
    }

    /// <summary>
    /// 发送入口：目标会话在调用时解析（显式 target 或当前会话），回合编排归 <see cref="SessionController.SendAsync"/>。
    /// </summary>
    private Task SendTextAsync(string text, bool autoContinue = false,
        IReadOnlyList<ImageAttachment>? images = null, SessionRuntime? target = null,
        bool revisionEligible = true, bool reviewChain = false)
    {
        var runtime = target ?? _activeSession;
        if (runtime is not null && ReferenceEquals(runtime, _activeSession))
            _liveUsageGate.ResetForTurn(); // 新一轮：清空实时值去重基线与 1500 ms 起点
        return runtime is null
            ? Task.CompletedTask
            : runtime.Controller.SendAsync(text, autoContinue, images, revisionEligible, reviewChain);
    }

    // ───────────────────────────── 任务编排（Ctrl+Shift+Enter） ─────────────────────────────

    /// <summary>编排计划步骤上限的兜底值（真实值取 <c>workers.orchestrator.maxSteps</c>，默认 8，clamp 1–32）。</summary>
    private const int OrchestratorMaxSteps = OrchestratorPolicy.DefaultMaxSteps;

    /// <summary>
    /// 编排入口：策略与 designer 可用性检查 → 规划回合 → 校验 / 一次修正 →
    /// 编译两条通道并启动。规划回合隐藏正文（计划 JSON 只通过卡片与 plan.json 体现）。
    /// </summary>
    [RelayCommand]
    private async Task OrchestrateAsync()
    {
        var origin = InputText?.Trim() ?? "";
        if (origin.Length == 0)
        {
            ShowToast("先输入要编排的任务");
            return;
        }
        // workers.orchestrator 策略（ChatACP getOrchestratorConfig）：每次编排重读，
        // 显式 enabled=false 直接转普通发送并说明原因，不静默什么都不做。
        var policy = OrchestratorPolicy.Read(_agentsConfig);
        if (!policy.Enabled)
        {
            ShowToast("任务编排未启用（workers.orchestrator.enabled=false），已转普通发送");
            AddLog("编排未启用（workers.orchestrator.enabled=false），转普通发送", "orchestrator");
            await SendTextAsync(origin).ConfigureAwait(true);
            return;
        }
        // 编排固定发起方工作区：建会话与后续状态更新都不跟随 await 期间的工作区切换。
        var orchestrationWorkspace = _state;
        if (orchestrationWorkspace.ActiveSession is null)
        {
            await CreateSessionAsync(null, workspace: orchestrationWorkspace).ConfigureAwait(true);
            if (orchestrationWorkspace.ActiveSession is null)
            {
                ShowToast("agent 启动失败，编排未开始");
                return;
            }
        }
        var session = orchestrationWorkspace.ActiveSession;
        if (session.Busy)
        {
            ShowToast("当前会话正在运行，编排需要空闲会话");
            return;
        }

        var state = _state;
        // 编排启动清除任何原有 Goal（设计 D7）；绑定本次编排的会话。
        state.OrchestratorSession = session;
        ClearOrchestratorGoal(state);

        // 规划期也属于这次 run：卡片已可见，Stop / 普通发送必须能取消在途的规划回合。
        CancelOrchestratorPlanning(state, "被新的编排取代");
        var runId = ++state.OrchestratorRunSeq;
        var planning = new OrchestratorPlanning { RunId = runId };
        state.OrchestratorPlanning = planning;
        var planCt = planning.Cts.Token;
        void FinishPlanning()
        {
            if (ReferenceEquals(state.OrchestratorPlanning, planning))
                state.OrchestratorPlanning = null;
            planning.Cts.Dispose();
        }
        bool PlanningCancelled() =>
            planCt.IsCancellationRequested || !ReferenceEquals(state.OrchestratorPlanning, planning)
            || state.OrchestratorRunSeq != runId;

        var roles = Runtime.Workers.RoleAvailability();
        var available = roles.Where(kv => kv.Value).Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);

        if (!available.Contains(OrchestratorRoles.Designer))
        {
            // Simple fallback：没有 designer → 以用户原话开 Goal，再普通发送原话。
            AddLog("编排：没有可见的 designer，转普通发送（Simple fallback）", "orchestrator");
            FinishPlanning();
            SetOrchestratorGoal(state, origin);
            InputText = origin;
            await SendTextAsync(origin).ConfigureAwait(true);
            return;
        }

        // Stop 旧编排并换新面板快照：同一工作区只保留一份活动状态（不再是会话流里的气泡）。
        state.Orchestrator?.Stop("被新的编排取代");
        // 停止键绑定到卡片所属工作区：切到别的工作区后，面板上的停止键仍停在原编排（审计 D-12）。
        var card = new OrchestratorPanelViewModel { StopRequested = () => StopOrchestration(state) };
        card.Apply("编排 · 规划中", "正在生成计划…", "planning", "", null);
        state.OrchestratorCard = card;
        InputText = "";
        NotifyOrchestratorPanel();

        // 会话摘录：规划器与次要任务据此接续本会话已进行的工作（触发原话另行逐字传递）。
        var sessionContext = BuildOrchestratorSessionContext(state);
        var orchestrator = state.Orchestrator ??= CreateOrchestrator(state);
        var storeExcerpt = BuildOrchestratorStoreExcerpt(state, origin, policy.MaxStoreChars);
        var planPrompt = OrchestratorPlanner.BuildPlanningPrompt(origin, available, policy.MaxSteps,
            storeExcerpt, sessionContext);
        var userContent = OrchestratorPlanner.BuildUserContent(origin, available, policy.MaxSteps,
            storeExcerpt, sessionContext);
        string? plannedText = null;
        var llmPlanned = false;
        try
        {
            plannedText = await OrchestratorPlanner.CompleteAsync(
                OrchestratorPlanner.SystemPrompt, userContent, _agentsConfig, planCt,
                message => Post(() => AddLog(message, "orchestrator")),
                policy.PlanTimeoutMs, policy.RequestTimeoutMs).ConfigureAwait(true);
            llmPlanned = true;
            AddLog("编排：独立规划器返回计划", "orchestrator");
        }
        catch (OperationCanceledException)
        {
            FinishPlanning();
            return;
        }
        catch (Exception ex)
        {
            AddLog("编排独立规划器不可用，回退 Primary 规划回合：" + ex.Message, "orchestrator");
        }

        if (!llmPlanned)
        {
            var reply = await session.Controller
                .SendHostAsync("[orchestrator · 规划] 正在生成计划…", planPrompt, hideOutput: true, planCt)
                .ConfigureAwait(true);
            if (PlanningCancelled())
            {
                FinishPlanning();
                return;
            }
            if (!reply.Ok)
            {
                FinishPlanning();
                RejectOrchestration(card, "规划回合失败：" + (reply.Error ?? "未知错误"), origin);
                return;
            }
            plannedText = reply.Text ?? "";
        }

        var node = OrchestratorPlanner.ExtractPlanJson(plannedText ?? "");
        var options = new OrchestratorPlanOptions(policy.MaxSteps, available);
        var validation = node is null
            ? OrchestratorPlanCompiler.Fail([new OrchestratorPlanIssue("PLAN_NOT_OBJECT", "$", null,
                "规划器回复里没有可解析的计划 JSON")])
            : OrchestratorPlanCompiler.ParseAndValidate(node, options);

        if (!validation.Ok)
        {
            // 一次修正：把结构化诊断回灌规划器，只修涉及内容。
            var repairPrompt = OrchestratorPlanner.BuildValidationRepairPrompt(validation.Issues, available,
                policy.MaxSteps);
            string? repairedText = null;
            if (llmPlanned)
            {
                try
                {
                    repairedText = await OrchestratorPlanner.CompleteAsync(
                        OrchestratorPlanner.SystemPrompt, repairPrompt, _agentsConfig, planCt,
                        message => Post(() => AddLog(message, "orchestrator")),
                        policy.PlanTimeoutMs, policy.RequestTimeoutMs).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    FinishPlanning();
                    return;
                }
                catch (Exception ex)
                {
                    AddLog("编排规划修正请求失败：" + ex.Message, "orchestrator");
                }
            }
            else
            {
                var repaired = await session.Controller
                    .SendHostAsync("[orchestrator · 规划修正] 计划未通过校验，正在修正…", repairPrompt,
                        hideOutput: true, planCt)
                    .ConfigureAwait(true);
                if (PlanningCancelled())
                {
                    FinishPlanning();
                    return;
                }
                repairedText = repaired.Ok ? repaired.Text : null;
            }
            node = repairedText is null ? null : OrchestratorPlanner.ExtractPlanJson(repairedText);
            validation = node is null
                ? OrchestratorPlanCompiler.Fail([new OrchestratorPlanIssue("PLAN_NOT_OBJECT", "$", null,
                    "修正后仍未返回可解析的计划 JSON")])
                : OrchestratorPlanCompiler.ParseAndValidate(node, options);
        }

        if (!validation.Ok || validation.Plan is null)
        {
            FinishPlanning();
            RejectOrchestration(card, validation.Error ?? "计划校验失败", origin);
            return;
        }

        var plan = validation.Plan;
        if (plan.Simple)
        {
            // 单步可完成：转普通发送；没有 designer 的 fallback 用原话开 Goal，这里 plan 有 designer。
            FinishPlanning();
            state.OrchestratorCard = null;
            NotifyOrchestratorPanel();
            AddLog("编排：规划判定为单步任务，转普通发送", "orchestrator");
            InputText = origin;
            await SendTextAsync(origin).ConfigureAwait(true);
            return;
        }

        if (PlanningCancelled())
        {
            FinishPlanning();
            return;
        }

        FinishPlanning();
        card.Apply("编排 · 启动", "计划已通过校验，正在启动主任务与次要任务", "running", plan.Goal, null);
        NotifyOrchestratorPanel();
        orchestrator.Start(plan, origin, sessionContext);
        StartTrace.Mark("orchestrator.start");
    }

    /// <summary>
    /// 普通发送与编排的关系（2026-11-26）：规划期仍按接管取消；运行 / 复核期是<b>细调</b>——
    /// 取消在途通道回合、记下用户补充并采纳下一回合，验收目标不变。
    /// </summary>
    private void HandleOrchestrationSend(string text)
    {
        var state = _state;
        if (state.OrchestratorPlanning is not null)
        {
            CancelOrchestratorPlanning(state, "用户接管：普通发送");
            return;
        }
        if (state.Orchestrator is { Active: true } orchestrator)
        {
            if (orchestrator.OnUserSend(text))
            {
                AddLog("编排已采纳本条用户补充（验收目标不变）", "orchestrator");
                return;
            }
            orchestrator.Stop("用户接管：普通发送");
            // 只停编排自己的 Goal：用户消息上的目标是独立的验收基准，普通发送不接管它。
            if (state.ReviewLoop is { Goal: { MessageId: null } } loop) loop.Stop("TAKEN_OVER");
            AddLog("编排已被新的用户发送接管", "orchestrator");
            return;
        }
        // 终态编排（已完成 / 已失败）不再影响发送；Goal 回路按自己的武装状态独立运行。
    }

    /// <summary>停止当前工作区的编排（卡片上的停止键）：规划期与运行期都覆盖。</summary>
    public void StopOrchestration() => StopOrchestration(_state);

    /// <summary>停止指定工作区的编排：切到别的工作区后，旧工作区的面板停止键仍指向自己的 run。</summary>
    private void StopOrchestration(WorkspaceState state)
    {
        // 只停编排 Goal；用户消息 Goal 仍按它自己的开关运行。
        if (state.ReviewLoop is { Goal: { MessageId: null } } loop) loop.Stop("STOPPED");
        if (state.OrchestratorPlanning is not null)
        {
            CancelOrchestratorPlanning(state, "用户取消");
            return;
        }
        var orchestrator = state.Orchestrator;
        if (orchestrator is not { Active: true }) return;
        orchestrator.Stop("用户取消");
        AddLog("编排已取消", "orchestrator");
    }

    /// <summary>
    /// 取消规划期：CTS 触发 <c>session/cancel</c>，run 代次前进使迟到的规划结果作废，
    /// 卡片同步落到 cancelled（否则用户会看到一张永远「规划中」的卡）。
    /// </summary>
    private void CancelOrchestratorPlanning(WorkspaceState state, string reason)
    {
        if (state.OrchestratorPlanning is not { } planning) return;
        state.OrchestratorPlanning = null;
        state.OrchestratorRunSeq++;
        try { planning.Cts.Cancel(); } catch (Exception) { /* already disposed */ }
        state.OrchestratorCard?.Apply("编排 · 已取消", reason, "cancelled", "", null);
        NotifyOrchestratorPanel();
        AddLog("编排规划已取消：" + reason, "orchestrator");
        ScrollRequested?.Invoke();
    }

    private void RejectOrchestration(OrchestratorPanelViewModel card, string error, string origin)
    {
        card.Apply("编排 · 计划被拒", error, "rejected", "", null);
        NotifyOrchestratorPanel();
        AddLog("编排计划被拒：" + error, "orchestrator");
        // 恢复 Composer 原文：计划没执行，用户可以直接改需求重试。
        InputText = origin;
        ScrollRequested?.Invoke();
    }

    private OrchestratorService CreateOrchestrator(WorkspaceState state)
    {
        var service = new OrchestratorService(new OrchestratorPorts
        {
            RunPrimaryAsync = (text, ct) => RunOrchestratorPrimaryAsync(state, text, ct),
            RunWorkflowAsync = (script, name, timeout, ct, progress) =>
                RunOrchestratorWorkflowAsync(state, script, name, timeout, ct, progress),
            RunReviewAsync = (material, ct) => RunOrchestratorReviewAsync(state, material, ct),
            InjectPrimaryAsync = text => InjectOrchestratorRepairAsync(state, text),
            NotifyPrimaryAsync = text => SendToOrchestratorSessionAsync(state, text),
            SetGoal = goal => SetOrchestratorGoal(state, goal),
            ClearGoal = () => ClearOrchestratorGoal(state),
            CancelPrimaryAsync = () => CancelOrchestratorPrimaryAsync(state),
            CancelReviewAsync = () => CancelOrchestratorReviewAsync(state),
            CurrentUserTurnSeq = () => state.OrchestratorSession?.Controller.UserTurnSeq ?? 0,
            WaitForUserTurnAsync = (afterSeq, timeoutMs) => WaitForOrchestratorUserTurnAsync(state, afterSeq, timeoutMs),
            GoalAllowed = () => OrchestratorPolicy.Read(_agentsConfig).GoalFromPlan,
            KeepPlans = () => OrchestratorPolicy.Read(_agentsConfig).KeepPlans,
            Post = Post,
            Log = (message, channel) => Post(() => AddLog(message, channel)),
        }, state.Cwd);
        service.Changed += snapshot => Post(() => ApplyOrchestratorState(state, snapshot));
        return service;
    }

    /// <summary>用户细调：取消主会话在途回合（下一个普通用户回合会接续）。</summary>
    private Task CancelOrchestratorPrimaryAsync(WorkspaceState state)
    {
        var session = state.OrchestratorSession;
        if (session is null) return Task.CompletedTask;
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try { await session.Session.CancelAsync().ConfigureAwait(true); }
            catch (Exception ex) { AddLog("编排细调取消主任务失败：" + ex.Message, "orchestrator"); }
        });
    }

    /// <summary>用户细调：取消在途复核派发；复核回来后按新回合重建材料再复核。</summary>
    private Task CancelOrchestratorReviewAsync(WorkspaceState state)
    {
        try { state.OrchestratorReviewCts?.Cancel(); }
        catch (Exception) { /* 已释放 */ }
        return Task.CompletedTask;
    }

    /// <summary>等待一条真实用户回合结束（编排细调的采纳点）。</summary>
    private async Task<OrchestratorUserTurn?> WaitForOrchestratorUserTurnAsync(
        WorkspaceState state, int afterSeq, int timeoutMs)
    {
        var session = state.OrchestratorSession;
        if (session is null) return null;
        var record = await session.Controller.WaitForUserTurnAsync(afterSeq, timeoutMs).ConfigureAwait(false);
        // 合并进主任务结果的是这一回合的助手交付（ChatACP `text: s.agentText`）；
        // 用户原话只作为诊断字段随行，不能当成交付写进复核材料。
        return record is null
            ? null
            : new OrchestratorUserTurn(record.Seq, record.AgentText, record.Ok, record.StopReason, record.Text);
    }

    private async Task<OrchestratorPrimaryOutcome> RunOrchestratorPrimaryAsync(WorkspaceState state,
        string text, CancellationToken ct)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var session = state.OrchestratorSession;
            if (session is null) return new OrchestratorPrimaryOutcome(false, null, "NO_SESSION", false);
            if (session.Busy) return new OrchestratorPrimaryOutcome(false, null, "PRIMARY_BUSY", false);
            var turn = await session.Controller
                .SendHostAsync("[orchestrator · 主任务] Primary 正在执行…", text, hideOutput: false, ct)
                .ConfigureAwait(true);
            if (turn.Cancelled) return new OrchestratorPrimaryOutcome(false, turn.Text, "已取消", true);
            if (!turn.Ok) return new OrchestratorPrimaryOutcome(false, turn.Text, turn.Error, false);
            // 只写文件、不回文本的回合不算失败。
            return new OrchestratorPrimaryOutcome(true, turn.Text, null, false);
        });
    }

    private async Task<OrchestratorWorkflowOutcome> RunOrchestratorWorkflowAsync(WorkspaceState state,
        string script, string name, int runTimeoutMs, CancellationToken ct, Action<JsonObject>? progress)
    {
        var runtime = state.Runtime;
        if (runtime is null)
            return new OrchestratorWorkflowOutcome(false, "error", null, "工作区运行时未启动");
        var run = await runtime.Workflows.RunScriptAsync(script, name, runTimeoutMs, ct, progress)
            .ConfigureAwait(false);
        if (run["error"] is not null)
            return new OrchestratorWorkflowOutcome(false, "error", null,
                run["message"]?.GetValue<string>() ?? "workflow 启动失败");
        return OrchestratorWorkflowOutcome.FromRun(run);
    }

    private async Task<OrchestratorReviewOutcome> RunOrchestratorReviewAsync(WorkspaceState state,
        string materialPath, CancellationToken ct)
    {
        var runtime = state.Runtime;
        if (runtime is null) return new OrchestratorReviewOutcome(false, null, "工作区运行时未启动");
        if (!runtime.Workers.Enabled) return new OrchestratorReviewOutcome(false, null, "workers 未启用");
        if (!runtime.Workers.RoleAvailable(OrchestratorRoles.Reviewer))
            return new OrchestratorReviewOutcome(false, null, "没有可用的 reviewer worker");
        string? workerId = null;
        var leased = false;
        // 用户细调要能打断复核回合：本次派发自己的 CTS（linked，Stop 仍然有效）。
        var reviewCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        state.OrchestratorReviewCts = reviewCts;
        var token = reviewCts.Token;
        try
        {
            var prompt = $$"""
                编排复核门（只读，不改文件）：
                工作区：{{state.Cwd}}　复核材料：{{materialPath}}
                请先读复核材料，再逐条核对主任务与次要任务的真实产物（可读文件、跑只读命令）。

                要求：
                1. 以材料里的「用户原话」与「验收目标」为验收基准拆成可判定条目；
                2. 逐条自行验证，met=true 须附证据（文件:行 或 命令+输出），无证据视为未达成；
                3. designer 方案仅参考，不因实现路线不同就判 FAIL；
                4. PASS 仅当 requirementCheck 非空、全部 met=true 且有证据、p0 与 p1 为空；否则 FAIL；
                5. requirementCheck 每项必须同时含 item / met / evidence 三个键；met 是布尔值；
                6. p0 / p1 / p2 用字符串数组（一条意见一个字符串），不要塞对象。

                回复末尾另起一行，只输出：
                {"verdict":"PASS"|"FAIL","summary":"一句话结论","requirementCheck":[{"item":"…","source":"user|plan:<path>","met":true,"evidence":"…"}],"p0":[],"p1":[],"p2":[]}
                """;
            // 合并 duty（designer+reviewer）也服务 reviewer；CreateAsync 默认复用空闲槽位。
            var duty = runtime.Workers.ResolveDutyForRole(WorkerDutyId.Reviewer);
            var before = runtime.Workers.List().Select(w => w.WorkerId).ToHashSet(StringComparer.Ordinal);
            var worker = await runtime.Workers.CreateAsync(duty, "编排复核 reviewer", ct: token)
                .ConfigureAwait(false);
            workerId = worker.WorkerId;
            leased = !before.Contains(workerId);

            var sent = await runtime.Workers
                .SendAsync(workerId, prompt, WorkerNotifyMode.None, token).ConfigureAwait(false);
            if (sent["ok"]?.GetValue<bool>() != true)
                return new OrchestratorReviewOutcome(false, null,
                    sent["error"]?.GetValue<string>() ?? "reviewer 回合失败");
            var reply = sent["assistantText"]?.GetValue<string>() ?? "";
            if (ReviewLoopService.ParseVerdict(reply) is null)
            {
                // 同一个 reviewer 会话上显式重发一次「只输出 JSON」。
                var retryPrompt = $$"""
                    上一次回包没有可解析的复核结论。请只输出一个 JSON 对象（不要解释、不要代码围栏）：
                    {"verdict":"PASS"|"FAIL","summary":"…","requirementCheck":[{"item":"…","met":true,"evidence":"…"}],"p0":[],"p1":[],"p2":[]}
                    复核材料：{{materialPath}}
                    """;
                var retry = await runtime.Workers
                    .SendAsync(workerId, retryPrompt, WorkerNotifyMode.None, token).ConfigureAwait(false);
                if (retry["ok"]?.GetValue<bool>() == true)
                    reply = retry["assistantText"]?.GetValue<string>() ?? reply;
            }
            return new OrchestratorReviewOutcome(true, reply, null);
        }
        catch (OperationCanceledException)
        {
            return new OrchestratorReviewOutcome(false, null, "复核已取消", true);
        }
        catch (Exception ex)
        {
            return new OrchestratorReviewOutcome(false, null, ex.Message);
        }
        finally
        {
            if (ReferenceEquals(state.OrchestratorReviewCts, reviewCts)) state.OrchestratorReviewCts = null;
            reviewCts.Dispose();
            // Lease release: only the slot this gate created is removed.
            if (leased && workerId is not null)
            {
                try { runtime.Workers.Remove(workerId); }
                catch (Exception ex) { AddLog("编排 reviewer 释放失败：" + ex.Message, "orchestrator"); }
            }
        }
    }

    /// <summary>
    /// 复核 FAIL 的修复回合：真的向编排绑定的会话发起一轮宿主回合（ChatACP sendSummary，
    /// PromptKind=orchestrator；回合结束后复核回路自动再送审）。主会话忙碌时进它自己的队列，
    /// 出队后仍按「不计入用户回合」的宿主语义发送。可见气泡，但不占用户回合号。
    /// </summary>
    private Task InjectOrchestratorRepairAsync(WorkspaceState state, string text)
        => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var session = state.OrchestratorSession;
            if (session is null)
            {
                AddLog("编排修复回合无法注入：没有绑定会话", "orchestrator");
                return;
            }
            // 修复回合必须驱动下一次捕获：否则 FAIL → 返工 → 再送审的回路停在这里。
            await SendTextAsync(text, target: session, revisionEligible: false, reviewChain: true).ConfigureAwait(true);
        });

    /// <summary>把宿主消息投递给编排绑定的会话；忙碌时走该会话自己的输入队列。</summary>
    private Task SendToOrchestratorSessionAsync(WorkspaceState state, string text)
        => Dispatcher.UIThread.InvokeAsync(() =>
        {
            // 编排完成通知不是用户消息，也不再向 agent 发一个真实回合：ChatACP 的编排显式
            // notifyPrimary:false，状态经面板表达（审计 D-16）。这里只留一条系统行 + 日志。
            AddLog(text, "orchestrator");
            state.OrchestratorSession?.Rows.Add(new SystemRow(text));
        }).GetTask();

    /// <summary>
    /// 复核 FAIL 的修复 Goal：写 Goal 面板并武装复核回路（修复回合结束自动再送审）。
    /// 返回是否真的武装成功——FAIL 的 detail 必须写实际结果，不能写配置承诺。
    /// </summary>
    private bool SetOrchestratorGoal(WorkspaceState state, string goal)
    {
        var armed = false;
        void Body()
        {
            var session = state.OrchestratorSession;
            if (session is null) return;
            // Goal 与 Plan 分区共存（对齐 ChatACP setAssistantGoal）：保留 agent 的计划步骤，
            // 只有清单为空时才把 Goal 当首条（Simple fallback）。审计 D-13。
            if (session.PlanEntries.Count == 0)
                session.PlanEntries.Add(new PlanEntryViewModel(goal, "in_progress", "high"));
            session.PlanSummary = "编排 Goal · 按复核意见修复";
            if (ReferenceEquals(state, _state) && ReferenceEquals(session, _activeSession))
            {
                PlanEntries = session.PlanEntries;
                PlanSummary = session.PlanSummary;
                OnPropertyChanged(nameof(GoalText));
            }

            // F-ORC-9：Goal 不只改 UI——武装复核回路，修复回合结束时自动再送审；
            // 后续 FAIL 由回路自己写意见并投递返工要求。
            // 回执取 Arm 的实际结果（对齐 ChatACP setAssistantGoal 的 boolean）：
            // 用 HasCarrier 代替会把「回路已武装但暂无 reviewer」误报成「Goal 未开启」。
            var loop = state.ReviewLoop ??= CreateReviewLoop(state);
            var target = CreateReviewTarget(session);
            // 已有用户消息 Goal 时保留用户原话作为验收基准，计划 Goal 只更新胶囊 / 计划条目。
            armed = loop.Arm(target, goal, keepUserGoal: loop.Goal is { MessageId: not null });
            if (armed && !loop.HasCarrier())
                AddLog("编排：Goal 已开启，但当前没有 reviewer 载体；修复回合结束后无法自动再送审", "orchestrator");
            NotifyOrchestratorPanel();
        }
        if (Dispatcher.UIThread.CheckAccess()) Body();
        else Dispatcher.UIThread.InvokeAsync(Body).GetAwaiter().GetResult();
        return armed;
    }

    /// <summary>编排启动时清除旧 Goal（设计 D7）：不动会话流，只清计划条目与摘要。</summary>
    private void ClearOrchestratorGoal(WorkspaceState state)
    {
        var session = state.OrchestratorSession ?? state.ActiveSession;
        // 计划 Goal 清除不动用户消息 Goal：用户原话的验收基准只由气泡开关控制。
        if (state.ReviewLoop is { Goal: { MessageId: null } } loop) loop.ClearGoal("ORCHESTRATOR_CLEARED");
        NotifyOrchestratorPanel();
        if (session is null) return;
        session.PlanEntries.Clear();
        session.PlanSummary = "";
        if (ReferenceEquals(state, _state) && ReferenceEquals(session, _activeSession))
        {
            PlanEntries = session.PlanEntries;
            PlanSummary = "";
            // PlanEntries 是同一实例时清空不会触发 OnPlanEntriesChanged（Count 派生属性不刷新），
            // 这里显式补一次，否则浮层标题与计划分区停在清空前的状态。审计 round-01 Issue 3。
            NotifyGoalChanged();
        }
    }

    /// <summary>
    /// 编排状态快照落到所属工作区的 Goal/Plan 面板（最新一份覆盖上一份，不产生会话流行）。
    /// 后台工作区的推送也必须落到它自己的卡上：不能按「当前工作区」过滤（F-ORC-12）。
    /// </summary>
    private void ApplyOrchestratorState(WorkspaceState state, OrchestratorRunState snapshot)
    {
        var card = state.OrchestratorCard;
        if (card is null) return;
        card.Apply(snapshot);
        if (ReferenceEquals(state, _state)) NotifyOrchestratorPanel();
    }

    /// <summary>
    /// 切工作区时按该工作区服务的最新快照补投影：后台推送可能早于卡片创建，
    /// 或卡片被规划期占位替换；运行中的快照与同计划的终态快照都重新落一次。
    /// </summary>
    private void ProjectOrchestratorCard(WorkspaceState state)
    {
        if (state.OrchestratorCard is { } card && state.Orchestrator?.State is { } snapshot
            && (snapshot.Active
                || string.Equals(card.PlanId, snapshot.PlanId, StringComparison.Ordinal)))
        {
            card.Apply(snapshot);
        }
        if (ReferenceEquals(state, _state)) NotifyOrchestratorPanel();
    }

    /// <summary>
    /// 规划注入的会话摘录（对齐 ChatACP sessionContext）：取本会话最近 200 行的
    /// 用户 / 助手 / 工具 / 计划 / 错误，按 6000 字符预算从新往旧拼。
    /// </summary>
    private static string BuildOrchestratorSessionContext(WorkspaceState state)
    {
        var session = state.OrchestratorSession ?? state.ActiveSession;
        if (session is null) return "";
        var records = new List<SessionDigestRecord>();
        var start = Math.Max(0, session.Rows.Count - 200);
        for (var i = start; i < session.Rows.Count; i++)
        {
            switch (session.Rows[i])
            {
                case UserRow user:
                    records.Add(new SessionDigestRecord("user", user.Text));
                    break;
                case AssistantRow assistant:
                    records.Add(new SessionDigestRecord("assistant", assistant.Text));
                    break;
                case ToolRow tool:
                    records.Add(new SessionDigestRecord("tool", tool.Title,
                        Label: tool.Name, Path: tool.Path, Status: tool.StatusText));
                    break;
                case PlanRow plan:
                    records.Add(new SessionDigestRecord("plan",
                        string.Join("；", plan.Entries.Select(e => e.Content))));
                    break;
                case ErrorRow error:
                    records.Add(new SessionDigestRecord("error", error.Text));
                    break;
            }
        }
        return OrchestratorSessionDigest.Build(records);
    }

    /// <summary>规划注入的仓库摘录：按用户原话检索记忆，上限取 <c>workers.orchestrator.maxStoreChars</c>。</summary>
    private string BuildOrchestratorStoreExcerpt(WorkspaceState state, string origin, int budget)
    {
        try
        {
            if (state.Runtime is not { } runtime) return "";
            var hits = runtime.Memory.Search(origin, 6);
            if (hits.Count == 0) return "";
            var text = string.Join("\n", hits.Select(h => "- " + h.Summary));
            return text.Length <= budget ? text : text[..budget] + "\n…（摘录截断）";
        }
        catch (Exception ex)
        {
            // 记忆检索失败不该表现成「没有相关记忆」（审计 D-10）。
            AddLog("编排：会话记忆检索失败，已跳过摘录：" + ex.Message, "orchestrator");
            return "";
        }
    }

    /// <summary>控制层的渲染钩子：把一条更新应用到它自己的会话。</summary>
    void ISessionControllerHost.ApplyUpdate(SessionRuntime runtime, GrokUpdate update) => Apply(update, runtime);

    /// <summary>控制层的界面钩子：回放收尾后的轨迹重算、滚动与空态刷新（仅活动会话）。</summary>
    void ISessionControllerHost.AfterReplay(SessionRuntime runtime)
    {
        if (!ReferenceEquals(runtime, _activeSession)) return;
        // 工具行状态刚被改写，轨迹面板要跟着重算。
        RefreshTrajectory();
        NotifyEarlierChanged();
        OnPropertyChanged(nameof(IsTranscriptEmpty));
        // 回放期间没有逐条滚动：这里一次性落到最新一行。
        ScrollRequested?.Invoke();
    }

    void ISessionControllerHost.RefreshQueued() => RefreshQueued();

    async Task ISessionControllerHost.SendQueuedAsync(SessionRuntime runtime, QueuedMessage message) =>
        await SendTextAsync(message.Text, images: message.Images, target: runtime,
            revisionEligible: message.RevisionEligible, reviewChain: message.ReviewChain).ConfigureAwait(false);

    /// <summary>排空异常的错误入口：记录会话与类型，门闩由控制器的 finally 释放。</summary>
    void ISessionControllerHost.LogUpdateFlushError(SessionRuntime runtime, Exception ex)
    {
        var heap = GC.GetGCMemoryInfo().HeapSizeBytes / (1024 * 1024);
        var live = GC.GetTotalMemory(false) / (1024 * 1024);
        var frame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "";
        StartTrace.Mark($"update.flush.error {runtime.LocalId} {ex.GetType().Name} " +
                        $"heap={heap} live={live} frame='{frame}'");
        AddLog($"会话更新应用失败（{runtime.LocalId}）：{ex.GetType().Name}: {ex.Message}", "error");
    }

    void ISessionControllerHost.LogBacklog(SessionRuntime runtime) =>
        AddLog($"会话积压过深（{runtime.LocalId}）：{runtime.PendingUpdates.Describe()}", "error");

    bool ISessionControllerHost.IsActive(SessionRuntime runtime) => ReferenceEquals(runtime, _activeSession);

    // ── 控制层的创建钩子：建会话的编排在 SessionController.CreateAsync，这里只做界面动作 ──

    WorkspaceState ISessionControllerHost.Workspace => _state;

    AgentPreset? ISessionControllerHost.CurrentAgentPreset => SelectedAgent;

    string ISessionControllerHost.AgentText => AgentText;

    void ISessionControllerHost.PostAgentLog(string message) => Post(() => AddLog(message, "agent"));

    void ISessionControllerHost.OnHostTransportFallback(string reason) => Post(() =>
    {
        StartTrace.Mark($"agent.host.fallback reason='{reason}'");
        AddLog(reason, "agent");
        ShowToast(reason);
    });

    void ISessionControllerHost.OnSessionCapReached(bool showToast) => Post(() =>
    {
        AddLog($"进程额度已满（{ProcessBudget.Shared.Describe()}），未启动新会话", "agent");
        if (showToast) ShowToast("会话进程额度已满，请先关闭或等待空闲会话");
    });

    Task<bool> ISessionControllerHost.EnforceSessionCapAsync(bool needSlot) => EnforceSessionCapAsync(needSlot: needSlot);

    GrokSessionOptions ISessionControllerHost.BuildLaunchProfile(WorkspaceState workspace, AgentPreset? preset) =>
        BuildProfile(workspace, preset);

    string ISessionControllerHost.NextSessionLocalId(WorkspaceState workspace) => NextSessionLocalId(workspace);

    void ISessionControllerHost.RememberAgentPreset(WorkspaceState workspace, AgentPreset? preset)
    {
        workspace.SessionAgent = preset;
        if (ReferenceEquals(workspace, _state)) _sessionAgent = preset;
    }

    int ISessionControllerHost.DetachReplacingRuntime(WorkspaceState workspace, SessionRuntime replacing)
    {
        var replaceIndex = workspace.Sessions.IndexOf(replacing);
        if (replaceIndex >= 0) workspace.Sessions.RemoveAt(replaceIndex);
        if (ReferenceEquals(workspace.ActiveSession, replacing))
        {
            workspace.ActiveSession = null;
            if (ReferenceEquals(workspace, _state)) _session = null;
        }
        return replaceIndex;
    }

    void ISessionControllerHost.RegisterRuntime(WorkspaceState workspace, SessionRuntime runtime)
        => RegisterRuntime(workspace, runtime);

    void ISessionControllerHost.OnSessionStarting(WorkspaceState workspace, SessionRuntime runtime,
        SystemRow? replayNotice) => Post(() =>
    {
        runtime.StatusPill = "启动中";
        runtime.StatusText = runtime.LoadingSessionId.Length == 0 ? "启动 agent…" : "装载历史会话…";
        runtime.StatusState = "running";
        if (replayNotice is not null) runtime.Rows.Add(replayNotice);
        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        if (!ReferenceEquals(workspace, _state)) AgentsChanged?.Invoke();
    });

    void ISessionControllerHost.BeginReplayBanner(WorkspaceState workspace, SessionRuntime runtime)
    {
        // 进度浮条属于当前视图：后台工作区的载入进度留在它自己的状态行，不覆盖前台的浮条。
        if (!ReferenceEquals(workspace, _state)) return;
        ReplayActive = true;
        ReplayText = $"{runtime.ReplayLabel}… 0s";
        _replayTicker.Start();
    }

    void ISessionControllerHost.EnsureWireLog()
    {
        if (string.IsNullOrWhiteSpace(Program.WireLogDirectory)) return;
        _wireLog ??= new WireLogRecorder(WireLogRecorder.DefaultPath(Program.WireLogDirectory!, "ui"));
        Post(() => AddLog("报文归档 " + _wireLog.Path, "wire"));
    }

    void ISessionControllerHost.HookSession(SessionRuntime runtime) => Hook(runtime);

    void ISessionControllerHost.QueueAgentAvailabilityRefresh() => Post(RefreshAgentAvailability);

    Task ISessionControllerHost.EnsureServicesAsync(WorkspaceState workspace)
    {
        EnsureServicesStarted(workspace);
        return workspace.ServicesReady.Task;
    }

    IReadOnlyList<JsonObject> ISessionControllerHost.BuildSessionMcpServers(WorkspaceState workspace,
        string role, AgentPreset? preset) => BuildSessionMcpServers(workspace, role, preset);

    void ISessionControllerHost.SetMcpSessionSummary(WorkspaceState workspace, IReadOnlyList<JsonObject> servers)
    {
        // 摘要属于页头/诊断，只对当前工作区可见；后台工作区的建会话不覆盖前台摘要。
        if (!ReferenceEquals(workspace, _state)) return;
        McpSessionSummary = string.Join(",", servers.Select(s => Json.StrOf(s, "name") ?? "?")) +
                            $" (builtin+preset={servers.Count})";
    }

    /// <summary>会话就绪：模型 / 状态 / 回放排空与收尾 / 页头，全部在 UI 线程完成。</summary>
    async Task ISessionControllerHost.ApplySessionReadyAsync(WorkspaceState workspace, SessionRuntime runtime,
        string? loadSessionId, string? loadFallback, string version, SystemRow? replayNotice)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            runtime.ModelName = runtime.Session.Models.FirstOrDefault()?.Name ?? "?";
            // 强度写回会话自己的字段：回收恢复按 LaunchProfile / EffortId 重建，不跟随页头当前值。
            runtime.EffortId ??= runtime.LaunchProfile?.ReasoningEffort;
            runtime.StatusPill = "就绪";
            runtime.StatusState = "ready";
            var backend = runtime.Session.LeaderAddress is null
                ? $"pid {runtime.Session.ProcessId}"
                : "共享 leader";
            runtime.StatusText = loadFallback is null
                ? $"就绪 · agent {version} · {runtime.Session.Models.Count} 个模型 · {backend}"
                : $"就绪（历史载入失败，已新建会话：{loadFallback}） · agent {version} · {backend}";
            // 回放的 session/update 在 load 响应之前就已全部到达读线程（这里在 UI 线程），
            // 先一次排空再收尾：既让 FinishReplay 看到完整行集，也不让队列里的更新晚于收尾应用。
            StartTrace.Mark($"replay.drain.begin pending={runtime.PendingUpdates.PendingCount} " +
                            $"bytes={runtime.PendingBytes} age={runtime.PendingAge.TotalMilliseconds:0}ms " +
                            $"queue={runtime.PendingUpdates.Describe()}");
            await runtime.Controller.DrainAsync();
            StartTrace.Mark($"replay.drain.end rows={runtime.Rows.Count} {UiWorkScheduler.Ui.Describe()} " +
                            $"bytes={runtime.PendingBytes} queue={runtime.PendingUpdates.Describe()}");
            // 磁盘档案已经重建了会话流：agent 重放行到这里为止一律丢弃，随后按正常流继续。
            runtime.SuppressReplay = false;
            // 先撤掉「正在载入」提示：回放收尾要把会话流按窗口重建，不能把提示留在里面。
            if (replayNotice is not null) runtime.Rows.Remove(replayNotice);
            if (loadFallback is not null) runtime.Replaying = false;
            if (loadFallback is not null)
            {
                runtime.Rows.Add(new SystemRow(
                    $"历史会话 {loadSessionId} 载入失败（{loadFallback}），已改为新建会话。"));
                AddLog($"session/load 回退 session/new：{loadFallback}", "agent");
                // 失败可见化：主区错误行之外再弹一次 toast（只对当前会话提示，后台工作区的失败不串到前台）。
                if (ReferenceEquals(runtime, _activeSession)) ShowToast("历史会话载入失败，已改为新会话");
            }
            else if (loadSessionId is not null)
            {
                runtime.Controller.FinishReplay();
                StartTrace.Mark("replay.finished");
            }
            if (loadSessionId is not null && ReferenceEquals(workspace, _state)) UpdateReplayBanner();
            if (ReferenceEquals(runtime, _activeSession))
            {
                // AgentText 由页头 AGENT 下拉的选中项给出（InitAgents 定），这里不再按 exe 名覆盖。
                ModelText = runtime.ModelName;
                SessionText = runtime.SessionId;
                ActiveSessionTitle = runtime.Title;
                foreach (var m in runtime.Session.Models)
                {
                    var name = m.Name ?? m.ModelId;
                    if (!Models.Contains(name)) Models.Add(name);
                }
                // SelectedItem 必须落在已填充的 ItemsSource 里，否则 ComboBox 选不中（表现为占位文案）。
                SyncModelMeta();
                EnsureModelSelected();
                AuthMethods.Clear();
                foreach (var m in runtime.Session.InitializeResult?.AuthMethods ?? [])
                    AuthMethods.Add(new AuthMethodRow(m.Id, m.Name, m.Description));
                AuthStatus = AuthMethods.Count == 0
                    ? "该 agent 未声明 authMethods（无需登录）"
                    : "选择一种方式登录（ACP authenticate）";
                ApplyRuntimeStatus(runtime);
            }
            RefreshSessionTabs();
            AddLog($"会话 {runtime.SessionId} 已建立（{workspace.Cwd}）", "agent");
        });
    }

    Task ISessionControllerHost.DetachFailedRuntimeAsync(WorkspaceState workspace, SessionRuntime runtime) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ReferenceEquals(workspace.ActiveSession, runtime))
            {
                workspace.ActiveSession = null;
                if (ReferenceEquals(workspace, _state)) _session = null;
            }
            workspace.Sessions.Remove(runtime);
            if (ReferenceEquals(workspace, _state)) RefreshSessionTabs();
            else AgentsChanged?.Invoke();
        }).GetTask();

    Task ISessionControllerHost.RestoreReclaimedRuntimeAsync(WorkspaceState workspace, SessionRuntime old,
        int index, Exception error) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            RestoreReclaimedRuntime(workspace, old, index, error);
            if (ReferenceEquals(workspace, _state)) RefreshSessionTabs();
            else AgentsChanged?.Invoke();
        }).GetTask();

    void ISessionControllerHost.OnSessionStartFailed(WorkspaceState workspace, SessionRuntime runtime,
        Exception ex, SystemRow? replayNotice) => Post(() =>
    {
        // 启动失败：解除回放态并丢弃尚未应用的更新，避免状态栏一直停在「装载历史会话…」。
        runtime.LoadingSessionId = "";
        runtime.Replaying = false;
        runtime.ClearPendingUpdates();
        if (replayNotice is not null) runtime.Rows.Remove(replayNotice);
        runtime.StatusPill = "错误";
        runtime.StatusText = "启动失败：" + ex.Message;
        runtime.StatusState = "error";
        runtime.Rows.Add(new ErrorRow(ex.ToString()));
        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        if (ReferenceEquals(workspace, _state)) RefreshSessionTabs();
        else AgentsChanged?.Invoke();
    });

    Task ISessionControllerHost.RetireReplacedRuntimeAsync(WorkspaceState workspace, SessionRuntime old,
        SessionRuntime fresh) => RetireReplacedRuntimeAsync(workspace, old, fresh);

    Task ISessionControllerHost.RefreshBillingAsync(GrokSession session) => RefreshBillingAsync(session);

    async Task ISessionControllerHost.RefreshHistoryIfOpenAsync(WorkspaceState workspace)
    {
        // 历史面板只有当前工作区有视图；后台工作区的回包写完它自己的分页缓存即可，不刷新前台列表。
        if (ReferenceEquals(workspace, _state) && HistoryOpen)
            await RefreshSessionsAsync(workspace).ConfigureAwait(false);
    }

    void ISessionControllerHost.InsertAttachedPathIfRequested()
    {
        // 取证钩子：模拟「附件按钮选中了某个文件」，走同一条 @路径 插入路径。
        if (Program.AttachPath is { Length: > 0 } attachPath) Post(() => InsertMention(attachPath));
    }

    // ── 控制层的发送钩子：回合编排在 SessionController.SendAsync ──

    void ISessionControllerHost.OnMessageQueued(SessionRuntime runtime, string text,
        IReadOnlyList<ImageAttachment> images, bool revisionEligible, bool reviewChain) => Post(() =>
    {
        // 进该会话自己的队列：后台会话完成时排空的是它自己的消息。
        runtime.Queue.Add(new QueuedMessage(text)
        {
            Owner = this,
            Images = images,
            RevisionEligible = revisionEligible,
            ReviewChain = reviewChain,
        });
        // 排队即「发送被接受」：ChatACP 在按键那一刻就把这一条记进历史，
        // 排队期间按 ↑ 必须能取到刚发的回合（不能等出队时才记）。
        InputHistory.Remember(text);
        // 视图侧只动拥有这条队列的会话：后台会话的排队不能清掉当前会话的草稿，
        // 也不能把当前会话的会话流拽到底。
        if (ReferenceEquals(runtime, _activeSession))
        {
            runtime.DraftText = "";
            RefreshQueued();
            InputText = "";
            ScrollRequested?.Invoke();
        }
        AddLog($"消息已排队（当前回合结束后自动发送）：{Truncate(text, 40)}", "chat");
    });

    /// <summary>
    /// 附图合计超预算：整条发送被拒（ChatACP assertImagesWithinBudget + restoreComposer）。
    /// 图片原样放回该会话草稿，用户删几张再发；文字草稿未被清空就不动。
    /// </summary>
    void ISessionControllerHost.OnImagesRejected(SessionRuntime runtime, string text,
        IReadOnlyList<ImageAttachment> images, long totalBytes, long limitBytes) => Post(() =>
    {
        foreach (var image in images)
        {
            if (!runtime.PendingImages.Contains(image)) runtime.PendingImages.Add(image);
        }
        var detail = $"附图合计 {totalBytes / (1024.0 * 1024.0):0.0} MiB 超过上限 " +
                     $"{limitBytes / (1024.0 * 1024.0):0} MiB，本次未发送（图片已放回草稿）";
        if (ReferenceEquals(runtime, _activeSession))
        {
            OnPropertyChanged(nameof(HasPendingImages));
            OnPropertyChanged(nameof(ImageCountText));
            if (string.IsNullOrEmpty(InputText) && text.Length > 0) InputText = text;
        }
        AddLog(detail, "attach");
        ShowToast(detail);
    });

    void ISessionControllerHost.OnSendBegin(SessionRuntime runtime, string text,
        IReadOnlyList<ImageAttachment> images, int userTurnSeq, bool revisionEligible)
    {
        // 只有真实用户回合能设复核目标：宿主注入 / 续跑落成 h{n}，不进「用户原话」回退。
        // id 带会话标识：用户回合计号按会话自增，只用 u{seq} 会让不同会话的 u1 撞车。
        var isUserTurn = revisionEligible && userTurnSeq > 0;
        var messageId = isUserTurn
            ? ReviewMessageIds.ForUser(runtime.LocalId, userTurnSeq)
            : ReviewMessageIds.ForHost(runtime.LocalId, ++runtime.HostMessageSeq);
        var source = isUserTurn ? UserRowSource.User : UserRowSource.Host;
        // 只有活动会话的发送才收起当前浮层：后台会话（队列续跑 / 另一工作区）发出去的消息
        // 不该关掉用户正在看的命令面板。
        if (ReferenceEquals(runtime, _activeSession)) PaletteOpen = false;
        runtime.Busy = true;
        runtime.TurnStamp++;
        runtime.LastPrompt = text;
        Post(() =>
        {
            InputHistory.Remember(text);
            // 草稿按会话清：这条会话的文字已经发出去了，别的会话的草稿不动。
            runtime.DraftText = "";
            runtime.StatusPill = "工作中";
            runtime.StatusText = "工作中";
            runtime.StatusState = "running";
            var active = ReferenceEquals(runtime, _activeSession);
            if (active) InputText = "";
            if (active) ApplyRuntimeStatus(runtime);
            var shown = text;
            runtime.AssistantRow?.FinalizeStreaming();
            // 回显只留名称 / MIME / 字节数与缩略图：完整 base64 已经进了本次 ACP prompt，
            // 再跟着会话行常驻会按「行数 × 单图上限」长期占内存（ChatACP 同样只留 slim 回显）。
            runtime.Rows.Add(new UserRow(shown, EchoImages(images), messageId, source));
            runtime.AssistantRow = null;
            runtime.ThoughtRow = null;
            runtime.ToolRows.Clear();
            runtime.TurnAssistantText = "";
            runtime.TurnAssistant.Clear();
            RefreshSessionTabs();
            // 发送即重新钉底（ChatACP 在发送时把 following 重新拉起来），上一次浏览位置不再保留。
            // 只对当前会话生效：后台会话的发送不改变用户正在浏览的位置。
            runtime.AtBottom = true;
            if (ReferenceEquals(runtime, _activeSession))
            {
                AtBottom = true;
                ScrollRequested?.Invoke();
            }
        });
    }

    /// <summary>
    /// 真正开回合时先拍基线（早于 agent 写盘）。失败只写日志；回合结束回退到上一轮快照。
    /// 排队消息在出队后调用，基线不含入队前的在途改动。
    /// </summary>
    async Task ISessionControllerHost.CaptureTurnBaselineAsync(SessionRuntime runtime, string text, bool userTurn)
    {
        var service = runtime.Workspace?.Runtime?.TurnHistory;
        if (service is null) return;
        // 宿主回合用 h 前缀：面板与日志能区分，不占真实用户回合的 turnId。
        var prefix = userTurn ? runtime.LocalId : "h" + runtime.LocalId;
        var turnId = $"{prefix}-{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}";
        runtime.TurnBaseline = null;
        TurnBaseline baseline;
        try
        {
            baseline = await service.CaptureBaselineAsync(text, turnId, runtime.ModelName).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Post(() => AddLog($"回合基线失败：{ex.Message}", "turn"));
            return;
        }
        runtime.TurnBaseline = baseline;
        if (!baseline.Recorded)
        {
            if (baseline.Note is { Length: > 0 } note && note is not ("回合快照已暂停" or "非 Git 工作区"))
                Post(() => AddLog($"回合基线跳过：{note}", "turn"));
            return;
        }
        Post(() => AddLog($"回合基线 {baseline.BaseRef}（{turnId}）", "turn"));
    }

    /// <summary>回显用附件副本：不带 base64，缩略图各自后台解码；prompt 仍用原对象。</summary>
    private static IReadOnlyList<ImageAttachment> EchoImages(IReadOnlyList<ImageAttachment> images)
    {
        if (images.Count == 0) return images;
        var slim = new List<ImageAttachment>(images.Count);
        foreach (var image in images) slim.Add(image.ForEcho());
        return slim;
    }

    void ISessionControllerHost.OnTurnCompleted(SessionRuntime runtime, GrokPromptResult result) => Post(() =>
    {
        runtime.Busy = false;
        runtime.StatusPill = "就绪";
        runtime.StatusText = $"回合结束 ({result.StopReason}) · {result.Usage?.TotalTokens ?? 0} tokens";
        runtime.StatusState = "ready";
        // 回合结束的权威值：prompt 结果对象根上的 _meta（ChatACP parsePromptMeta）。
        var usage = ContextBudget.FromPromptResult(result.Raw);
        // 权威值先落到会话上：后台会话结束时也要留着，切回来才能复算。
        runtime.TurnUsage = usage;
        runtime.LiveUsageGate.ObserveFinal(ContextBudget.TurnUsed(usage), Environment.TickCount64);
        if (ReferenceEquals(runtime, _activeSession)) SetTurnUsage(usage);
        if (runtime.AssistantRow is null)
            runtime.Rows.Add(new SystemRow("(本回合无文本输出)"));
        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        RefreshSessionTabs();
        NotifyAttention(runtime, "done");
    });

    bool ISessionControllerHost.AutoContinueEnabled => AutoContinueEnabled;

    AutoContinueDecision ISessionControllerHost.DecideAutoContinue(SessionRuntime runtime, string? stopReason)
        => _automation.EvaluateAutoContinue(runtime.TurnAssistantText, stopReason, runtime.AutoContinues);

    void ISessionControllerHost.LogAutoContinue(AutoContinueDecision decision) =>
        Post(() => AddLog("auto-continue：" + decision.Reason, "automation"));

    void ISessionControllerHost.OnTurnFailed(SessionRuntime runtime, Exception ex) => Post(() =>
    {
        CloseThought(runtime);
        runtime.Rows.Add(new ErrorRow(ex.Message));
        runtime.StatusState = "error";
        runtime.StatusPill = "错误";
        runtime.StatusText = "回合失败：" + ex.Message;
        runtime.Busy = false;
        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        RefreshSessionTabs();
        NotifyAttention(runtime, "error");
    });

    void ISessionControllerHost.OnTurnEnded(SessionRuntime runtime, bool reviewChain, int userTurnSeq) => Post(() =>
    {
        // 复核捕获只认用户回合与回路自己的返工回合；auto-continue / 普通宿主注入结束不触发。
        runtime.LastTurnReview = reviewChain;
        // 回合结束：Grok 的 finish_turn 先收尾思考（含空块之外的计时 / 折叠态）。
        CloseThought(runtime);
        // 回合结束：尾部未封口正文并入气泡（同一容器定稿，V2.7）。
        runtime.AssistantRow?.FinalizeStreaming();
        // 正文在行创建后还会增长（定稿合并 / 工具输出），收尾时按实际内容重算一次预算。
        runtime.EnforceRowBudget();
        StartTrace.Mark($"memory.turn rows={runtime.Rows.Count} tools={runtime.ToolRows.Count} " +
                        $"chars={runtime.RowChars} trimmed={runtime.TrimmedRows}");
        if (ReferenceEquals(runtime, _activeSession)) IsBusy = false;
        // 回合快照的 end 在 OnTurnIdle 拍：auto-continue 的中间段不单独成轮。
    });

    /// <summary>
    /// 回合链收尾时固定提示、turnId 与代次：快照后台排队时即使下一回合已经开始，
    /// 也不会把新回合的改动记到上一轮（服务在扫描前再核对一次代次）。
    /// </summary>
    private void ScheduleSnapshot(SessionRuntime runtime)
    {
        var prompt = runtime.LastPrompt;
        runtime.LastPrompt = "";
        var baseline = runtime.TurnBaseline;
        runtime.TurnBaseline = null;
        var turnId = baseline?.TurnId is { Length: > 0 } id
            ? id
            : $"{runtime.LocalId}-{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}";
        var stamp = runtime.TurnStamp;
        _ = SnapshotTurnAsync(runtime, prompt, turnId, stamp, baseline);
    }

    /// <summary>回合完成后的工作区快照：以发送时的 base 为起点，end 单独成提交或指向 base。</summary>
    private async Task SnapshotTurnAsync(SessionRuntime runtime, string prompt, string turnId, int stamp,
        TurnBaseline? baseline)
    {
        var service = runtime.Workspace?.Runtime?.TurnHistory;
        if (service is null) return;
        var changes = runtime.Workspace?.Runtime?.Changes;
        var result = await service.EndTurnAsync(prompt, turnId, runtime.ModelName, baseline,
            () => runtime.TurnStamp == stamp).ConfigureAwait(false);
        if (result.BaselineFallback)
            Post(() => AddLog($"回合基线不可用，回退上一轮快照（{turnId}）", "turn"));
        if (!result.Recorded)
        {
            // 暂停 / 非 Git / 无改动属于正常跳过，只在意外失败时写日志。
            if (result.Note is { Length: > 0 } note
                && note is not ("本轮无改动" or "回合快照已暂停" or "非 Git 工作区" or "下一回合已开始"))
                Post(() => AddLog($"回合快照跳过：{note}", "turn"));
            if (result.Note == "非 Git 工作区" && changes is not null)
                Post(() => changes.MarkShadowUnavailable("非 Git 工作区不提供撤销"));
            return;
        }

        // 回合快照落账：终端命令等不经工具结果的改动也进入 Keep / Undo 链。
        // 基线缺失时 prev 为空：没有可归属的写前状态，不落账（否则首轮会把整库算成新增）。
        var list = changes is null || result.PrevCommit.Length == 0
            ? (IReadOnlyList<TurnChange>)[]
            : await service.ChangesAsync(result.PrevCommit, result.Commit).ConfigureAwait(false);
        var cwd = runtime.Workspace?.Cwd ?? "";
        Post(() =>
        {
            if (changes is not null && cwd.Length > 0)
            {
                foreach (var change in list)
                {
                    var absolute = Path.Combine(cwd, change.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    changes.RecordTurnSnapshot(absolute, turnId, result.PrevCommit, result.Commit,
                        change.ExistedBefore, change.ExistedBefore ? change.Before : null, change.After);
                }
                if (ReferenceEquals(runtime, _activeSession))
                {
                    OnPropertyChanged(nameof(HasChanges));
                    OnPropertyChanged(nameof(ChangeTitle));
                }
            }
            AddLog($"回合快照 {result.Ref}（{turnId}，{list.Count} 个文件）", "turn");
        });
    }

    void ISessionControllerHost.OnTurnIdle(SessionRuntime runtime)
    {
        // 回合链真正结束（没有续跑）：以发送时的 base 拍 end，再把本轮差异落账。
        ScheduleSnapshot(runtime);
        // 主会话自己的一轮交付结束：复核回路若在等这个会话的交付，这里触发捕获
        //（回路自身的回合也会进这里；只有绑定的会话才会被捕获）。
        Post(() => OnSessionTurnEnd(runtime));
        Post(() => runtime.EnforceRowBudget());
        // 回合收尾的最后一帧常把 WS 顶到 400+：这里立刻换页 + 压缩回收，
        // 别等 15 s 后的巡检；两者同一路径，避免「先换页、后回收」把页又顶回去。
        // 走线程池，别让换页/回收的同步段占住 UI 线程。
        _ = Task.Run(MemoryGuard.TrimIfHigh);
        // 无续跑才排空队列（排空发生在 finally 的 IsBusy=false 之后；IsBusy 保护防止与续跑并发）。
        Post(() => _ = runtime.Controller.DrainQueueAsync());
    }

    void ISessionControllerHost.LogAutoContinueAttempt(int count, string prompt) =>
        Post(() => AddLog($"auto-continue 第 {count} 次续跑：{Truncate(prompt, 60)}", "automation"));

    // ── 控制层的载入钩子：换会话编排在 SessionController.LoadAsync ──

    void ISessionControllerHost.OnLoadRejectedBusy() =>
        ShowToast("当前会话正在运行，先停止再载入历史会话");

    void ISessionControllerHost.PrepareLoadState(SessionRuntime runtime)
    {
        // 载入历史前清掉这条会话的复核目标：旧目标不能作用到新载入的会话。
        var owner = _host?.Residents.Values.FirstOrDefault(s => s.Sessions.Contains(runtime)) ?? _state;
        if (owner.ReviewLoop?.ClearGoalIfSession(runtime.LocalId, "SESSION_LOAD") == true)
            ClearGoalProjection(owner);
        // 同一条连接只保留一条当前会话：换会话前把会话流与回合状态清空（对齐 ChatACP 的 clearChat）。
        runtime.Rows.Clear();
        runtime.ToolRows.Clear();
        runtime.PlanEntries.Clear();
        runtime.PlanSummary = "";
        runtime.AssistantRow = null;
        runtime.ThoughtRow = null;
        runtime.UserRow = null;
        runtime.TurnAssistantText = "";
        runtime.TurnAssistant.Clear();
        runtime.RowWindowStart = 0;
        runtime.RowWindowPinned = false;
        runtime.Unread = 0;
        // 排队消息属于被换掉的那条会话，不能投进新载入的会话；丢弃要留下可见记录（审计 D-02）。
        var dropped = runtime.Queue.Count;
        runtime.Queue.Clear();
        if (dropped > 0)
        {
            Post(() =>
            {
                AddLog($"载入历史会话：{dropped} 条未发出的排队消息已丢弃", "agent");
                ShowToast($"已载入历史会话，{dropped} 条排队消息未发出");
            });
        }
    }

    void ISessionControllerHost.SetReplaySuppression(SessionRuntime runtime, bool suppress) =>
        runtime.SuppressReplay = suppress;

    void ISessionControllerHost.UpdateReplayBanner() => UpdateReplayBanner();

    void ISessionControllerHost.ApplyRuntimeStatus(SessionRuntime runtime) => ApplyRuntimeStatus(runtime);

    /// <summary>载入成功：先排空回放队列再解除抑制，状态 / 标题 / 提示按结果收尾。</summary>
    async Task ISessionControllerHost.ApplyLoadCompletedAsync(SessionRuntime runtime, string sessionId,
        string title, bool replay, SystemRow notice)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // 先排空队列再解除抑制：更新是批量排空的，若在 await 之后立刻清标志，
            // 还没应用的旧回放行会在之后漏进会话流。
            await runtime.Controller.DrainAsync();
            runtime.SuppressReplay = false;
            runtime.Rows.Remove(notice);
            runtime.LoadingSessionId = "";
            runtime.ReplayCount = 0;
            runtime.Replaying = false;
            // 以返回 id 为准（Grok 的 load 顶层为空，真值在 _meta.sessionId）。
            runtime.SessionId = runtime.Session.SessionId ?? sessionId;
            // 跨工作区交接只带 sessionId，标题由回放里的 SessionInfoUpdate 给。
            if (!string.IsNullOrWhiteSpace(title)) runtime.Title = title;
            runtime.Unread = 0;
            runtime.LastUsedAt = DateTimeOffset.UtcNow;
            StartTrace.Mark($"session.load.in-agent.done local={runtime.LocalId} id={runtime.SessionId} {UiWorkScheduler.Ui.Describe()}");

            var fallback = runtime.Session.LastLoadFellBack ? runtime.Session.LastLoadError : null;
            if (fallback is not null)
            {
                // agent 不支持 / 会话不存在：GrokSession 已回退 session/new，这条运行时现在是一条新会话。
                runtime.Rows.Add(new SystemRow(
                    $"历史会话 {sessionId} 载入失败（{fallback}），agent 已改为新建会话。"));
                runtime.StatusPill = "就绪";
                runtime.StatusState = "ready";
                runtime.StatusText = $"就绪（历史载入失败，已新建会话：{fallback}） · {runtime.SessionId}";
                AddLog($"session/load 回退 session/new：{fallback}", "agent");
                if (ReferenceEquals(runtime, _activeSession))
                {
                    SessionText = runtime.SessionId;
                    ActiveSessionTitle = runtime.Title;
                    ApplyRuntimeStatus(runtime);
                    ShowToast("历史会话载入失败，已改为新会话");
                }
            }
            else
            {
                // 载入后的真实 cwd 已知：按它重写一次 claim（跨工作区交接也能对齐属主键，审计 D-04）。
                _ = Task.Run(() => ClaimLeaderSession(runtime));
                if (replay) runtime.Controller.FinishReplay();
                else runtime.Rows.Add(new SystemRow("已续接历史会话，上下文已装载，未重放历史消息。"));
                runtime.StatusPill = "就绪";
                runtime.StatusState = "ready";
                runtime.StatusText = (replay ? "已载入历史会话" : "已续接历史会话（未重放）") + " · " + runtime.SessionId;
                if (ReferenceEquals(runtime, _activeSession))
                {
                    SessionText = runtime.SessionId;
                    ActiveSessionTitle = runtime.Title;
                    ApplyRuntimeStatus(runtime);
                    var label = runtime.Title.Length > 0 ? runtime.Title : runtime.SessionId;
                    ShowToast(replay ? $"已载入会话：{label}" : $"已续接会话：{label}");
                }
            }
            UpdateReplayBanner();
            RefreshSessionTabs();
        });
    }

    /// <summary>载入失败：先把已到的回放应用掉，再恢复状态并给出错误行。</summary>
    async Task ISessionControllerHost.ApplyLoadFailedAsync(SessionRuntime runtime, Exception ex, SystemRow notice)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await runtime.Controller.DrainAsync();
            runtime.SuppressReplay = false;
            runtime.Replaying = false;
            runtime.ReplayCount = 0;
            runtime.LoadingSessionId = "";
            runtime.Rows.Remove(notice);
            UpdateReplayBanner();
            runtime.Rows.Add(new ErrorRow("载入历史会话失败：" + ex.Message));
            if (ReferenceEquals(runtime, _activeSession))
            {
                runtime.StatusPill = "错误";
                runtime.StatusState = "error";
                runtime.StatusText = "载入失败：" + ex.Message;
                ApplyRuntimeStatus(runtime);
            }
            RefreshSessionTabs();
        });
    }


    /// <summary>路由一条 ACP 更新：<paramref name="target"/> 非当前会话时只累积它自己的流与未读。</summary>
    private void Apply(GrokUpdate update, SessionRuntime? target = null)
    {
        var previous = _renderTarget;
        _renderTarget = target;
        try
        {
            var before = target?.Rows.Count ?? 0;
            ApplyCore(update);
            if (target is not null && target.Replaying)
            {
                target.ReplayCount++;
                // 状态栏给出可见进度：回放 1 万多条时，「装载历史会话…」长时间不动会被当成卡死。
                if (target.ReplayCount % 250 == 0)
                {
                    target.StatusText = $"装载历史会话… 已回放 {target.ReplayCount} 条";
                    if (ReferenceEquals(target, _activeSession))
                    {
                        ApplyRuntimeStatus(target);
                        UpdateReplayBanner();
                    }
                }
            }
            if (target is not null && !ReferenceEquals(target, _activeSession))
            {
                var added = target.Rows.Count - before;
                if (added > 0 && update.Kind is GrokUpdateKind.UserMessageChunk
                    or GrokUpdateKind.AgentMessageChunk or GrokUpdateKind.AgentThoughtChunk
                    or GrokUpdateKind.ToolCall)
                {
                    target.Unread += added;
                }
                UpdateSessionTab(target);
            }
        }
        finally
        {
            _renderTarget = previous;
        }
    }

    private void ApplyCore(GrokUpdate update)
    {
        // 「免重放续会」：session/load 的回放行直接丢弃，只保留 agent 侧上下文。
        // 标记挂在这条会话上：并行载入的另一条会话收尾时不会把本会话的抑制状态清掉。
        if ((_renderTarget ?? _activeSession) is { SuppressReplay: true }
            && update.Kind is GrokUpdateKind.UserMessageChunk
                or GrokUpdateKind.AgentMessageChunk or GrokUpdateKind.AgentThoughtChunk
                or GrokUpdateKind.ToolCall or GrokUpdateKind.ToolCallUpdate or GrokUpdateKind.Plan)
        {
            return;
        }

        // ChatACP maybeUpdateLiveUsage：回合中的实时值只认白名单节点的 params._meta.totalTokens，
        // 值变化 + ≥1500 ms 才推一次；回合结束由 OnTurnCompleted 用 prompt 结果的 _meta 覆盖。
        if (ContextBudget.LiveTotalOf(update.Meta) is { } liveTotal
            && _liveUsageGate.TryAccept(update.RawKind, liveTotal, Environment.TickCount64))
        {
            // 后台会话的实时用量写回它自己的 TurnUsage；只有当前会话才更新圆环与窗口字段。
            var target = _renderTarget ?? _activeSession;
            var baseline = ReferenceEquals(target, _activeSession) ? _turnUsage : target?.TurnUsage;
            var merged = ContextBudget.MergeLive(baseline, liveTotal);
            if (target is not null) target.TurnUsage = merged;
            if (ReferenceEquals(target, _activeSession)) SetTurnUsage(merged);
        }

        switch (update.Kind)
        {
            case GrokUpdateKind.UserMessageChunk:
                // leader 按 x.ai/userMessageEcho 把本端发出的 prompt 实时回显回来，
                // 而发送入口（OnSendBegin）已经落过一行；回放之外丢掉这份回显，避免两个「你」气泡。
                // agent 注入的 prompt（update._meta.hideFromScrollback）仍照常显示，但不是用户原话：
                // 标 Injected 后不可设为 Goal，也不进 LastUserText 回退。
                if (IsOwnPromptEcho(update)) break;
                AppendUser(update.Text ?? "",
                    IsInjectedUserBlock(update) ? UserRowSource.Injected : UserRowSource.User);
                break;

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
                if (TargetIsActive) ApplyCommands(update.Commands);
                break;

            case GrokUpdateKind.UsageUpdate:
                if (Json.Long(update.Payload["totalTokens"]) is { } tokens)
                {
                    if (RenderState is { } usageState) usageState.UsageText = $"{tokens} tokens";
                    if (TargetIsActive)
                    {
                        // usage_update 只更新状态栏文案；环的分子按 ChatACP 只取 prompt 结果与白名单节点的 _meta。
                        UsageText = $"{tokens} tokens";
                    }
                }
                break;

            case GrokUpdateKind.SessionInfoUpdate:
                // 标题变化只在状态栏体现，不进会话流（与 ChatACP 一致：不刷屏）。
                if (Json.StrOf(update.Payload, "title") is { Length: > 0 } title)
                {
                    if (RenderState is { } titleState) titleState.Title = title;
                    if (TargetIsActive)
                    {
                        // 标题只进标题栏。SessionText 是 ACP 会话 id：切走时按它回写运行时，
                        // 把标题写进去会让会话 id 变成一句话（恢复 / 去重都跟着错）。
                        ActiveSessionTitle = title;
                        RefreshSessionTabs();
                    }
                }
                break;

            default:
                if (update.RawKind.Length > 0) AddLog(update.RawKind, "update");
                break;
        }
    }

    private void ApplyNotification(GrokSessionNotification note, SessionRuntime? target = null)
    {
        var previous = _renderTarget;
        _renderTarget = target;
        try
        {
            ApplyNotificationCore(note, target);
        }
        finally
        {
            _renderTarget = previous;
        }
    }

    private void ApplyNotificationCore(GrokSessionNotification note, SessionRuntime? target = null)
    {
        var state = target ?? _activeSession;
        var active = target is null || ReferenceEquals(state, _activeSession);
        if (note.Subagent is { } subagent)
        {
            ApplySubagent(subagent, state);
            return;
        }
        switch (note.Kind)
        {
            case GrokProtocol.NotificationKind.TurnCompleted:
                if (note.Usage?.TotalTokens is { } total)
                {
                    if (state is not null) state.UsageText = $"{total:N0} tokens（本回合）";
                    if (active)
                    {
                        // turn_completed 的 usage 只做终态文案（ChatACP 同样不把它喂给环）。
                        UsageText = state?.UsageText ?? $"{total:N0} tokens（本回合）";
                    }
                }
                break;
            case "model_changed":
                if (Json.StrOf(note.Payload["update"] as JsonObject ?? note.Payload, "model_id") is { } id)
                {
                    var name = state?.Session.Models.FirstOrDefault(m => m.ModelId == id)?.Name ?? id;
                    if (state is not null) state.ModelName = name;
                    if (active)
                    {
                        ModelText = name;
                        SyncModelMeta();
                    }
                }
                break;
        }
    }

    /// <summary>
    /// 子代理生命周期：按 <c>(subagent_id, attempt_id)</c> 与通知序号归并（<see cref="SubagentAttemptTracker"/>），
    /// spawn 建行，progress 推进活动词，finished 落终态；完成先到会等 spawn 补齐，
    /// 旧 attempt 的完成不会覆盖新 attempt。
    /// 行按 <c>subagent:&lt;id&gt;[#attempt]</c> 记进会话自己的 <see cref="SessionRuntime.ToolRows"/>，
    /// 与工具行共用动词组（混合运行 / 完成态由 <see cref="ToolLabelContract"/> 汇总）。
    /// </summary>
    private void ApplySubagent(SubagentEvent evt, SessionRuntime? state)
    {
        if (evt.SubagentId.Length == 0 || state is null) return;

        var decision = state.SubagentTracker.Reduce(evt);
        switch (decision.Effect)
        {
            case SubagentLifecycleEffect.Apply:
            case SubagentLifecycleEffect.ApplyNewAttempt:
                // 新 attempt 接管：旧运行行按 Grok 的 ApplyNewAttempt → finish_running 收尾。
                RetireSubagentRow(state, evt.SubagentId, decision.RetiredAttempt);
                ApplySubagentFrame(decision.Event!, state);
                break;
            case SubagentLifecycleEffect.ApplyWithPendingFinish:
                RetireSubagentRow(state, evt.SubagentId, decision.RetiredAttempt);
                ApplySubagentFrame(decision.Event!, state);
                if (decision.PendingFinish is { } finish) ApplySubagentFrame(finish, state);
                break;
            default:
                return;
        }

        if (state.Replaying) return;
        NormalizeDisplayRuns(state.DisplayRows, state);
        if (ReferenceEquals(state, _activeSession))
        {
            RefreshTrajectory();
            RequestFollow();
        }
    }

    /// <summary>
    /// 新 attempt 接管后，旧 attempt 的行不再运行（Grok <c>finish_running(retired_started_entry_id)</c>）：
    /// 行保留开始时的描述与活动词，只停掉运行动画与批头的运行计数。
    /// 已是终态的行不回退。
    /// </summary>
    private static void RetireSubagentRow(SessionRuntime state, string subagentId, string? retiredAttempt)
    {
        if (retiredAttempt is not { } attempt) return;
        var id = attempt.Length > 0
            ? $"subagent:{subagentId}#{attempt}"
            : $"subagent:{subagentId}";
        if (!state.ToolRows.TryGetValue(id, out var row) || !row.IsRunning) return;
        row.Status = "superseded";
    }

    /// <summary>一条已通过归并的子代理事件落到行上（attempt 不同的 spawn 建新行，旧行保持原有终态）。</summary>
    private void ApplySubagentFrame(SubagentEvent evt, SessionRuntime state)
    {
        var id = evt.AttemptId is { Length: > 0 } attempt
            ? $"subagent:{evt.SubagentId}#{attempt}"
            : $"subagent:{evt.SubagentId}";
        if (!state.ToolRows.TryGetValue(id, out var row))
        {
            // 没有 spawn 的 progress / finished 不会走到这里：归并层已把无主事件挡掉或缓存。
            if (evt.Kind != SubagentEventKind.Spawned) return;
            row = new ToolRow(id, "subagent", "subagent",
                SubagentLifecycle.RunningTitle(evt.Description, evt.Activity));
            row.SubagentId = evt.SubagentId;
            row.SubagentDescription = evt.Description;
            row.SubagentType = evt.SubagentType;
            state.ToolRows[id] = row;
            CurrentRows.Add(row);
        }
        else
        {
            row.SubagentId = evt.SubagentId;
            if (evt.Description is { Length: > 0 } description) row.SubagentDescription = description;
            if (evt.SubagentType is { Length: > 0 } type) row.SubagentType = type;
        }

        switch (evt.Kind)
        {
            case SubagentEventKind.Spawned:
            case SubagentEventKind.Progress:
                row.Status = "in_progress";
                row.Title = SubagentLifecycle.RunningTitle(row.SubagentDescription, evt.Activity);
                break;
            case SubagentEventKind.Finished:
                row.Status = evt.Status is { Length: > 0 } status ? status : "completed";
                row.Title = SubagentLifecycle.FinishedTitle(
                    evt.Status, evt.DurationMs, row.SubagentDescription, evt.Error);
                break;
        }
    }

    private void AppendUser(string chunk, UserRowSource source = UserRowSource.User)
    {
        if (chunk.Length == 0) return;
        var rows = CurrentRows;
        // 新一条用户消息：上一条流式段到此结束，后续正文另起气泡（与 ChatACP 的分段一致）。
        FinalizeAssistantTail();
        CloseThought();
        _assistantRow = null;
        // 只续写同一来源的气泡：宿主注入块不能接在真实用户原话后面，反之亦然。
        if (_userRow is not null && rows.Count > 0 && ReferenceEquals(rows[^1], _userRow)
            && _userRow.Source == source)
        {
            _userRow.AppendStreaming(chunk);
        }
        else
        {
            _userRow = new UserRow(chunk, source: source);
            rows.Add(_userRow);
        }
        NoteStreamedText(_userRow);
        RequestFollow();
    }

    private void AppendAssistant(string chunk)
    {
        if (chunk.Length == 0 || _assistantRow is null && !HasVisibleText(chunk)) return;
        var rows = CurrentRows;
        // 回合缓冲只服务 live 回合的 auto-continue 结算。回放期的正文已在行里，
        // 再整段累加会让每个分片都把全部历史拷一遍（3000 轮实测单次 9.6 MB 死字符串）。
        if (RenderState is { Replaying: false } state) state.TurnAssistant.Append(chunk);
        // 宿主隐藏回合（编排规划）：正文只用于结算，不铺进会话流。
        if (RenderState?.SuppressAssistantOutput == true) return;
        // 正文开始即结束思考段；上一条正文若已被工具行隔开，也不再续写。
        CloseThought();
        if (_assistantRow is null || rows.Count == 0 || !ReferenceEquals(rows[^1], _assistantRow))
        {
            _assistantRow = new AssistantRow(chunk);
            rows.Add(_assistantRow);
        }
        else
        {
            _assistantRow.AppendStreaming(chunk);
        }
        NoteStreamedText(_assistantRow);
        RequestFollow();
    }

    private void AppendThought(string chunk)
    {
        if (chunk.Length == 0) return;
        // 宿主隐藏回合（编排规划）：思考也不进会话流。
        if (RenderState?.SuppressAssistantOutput == true) return;
        FinalizeAssistantTail();
        var rows = CurrentRows;
        // 思考开始即结束正文段：思考→正文→思考 会形成多个气泡，而不是全并进首条。
        _assistantRow = null;
        // 两条工具调用之间最多一条思考：上一行已经是思考时一律续写。
        // 上一段思考可能已被回合边界 MarkDone，这里仍并入同一行，不再新起一条连续思考。
        if (rows.Count > 0 && rows[^1] is ThoughtRow previous)
        {
            var wasDone = !previous.IsRunning;
            previous.AppendStreaming(chunk);
            // 跨段续写：已结束的行重新进入运行态，表头回到「思考中」，正文回到尾部预览。
            if (wasDone) previous.Resume();
            // 运行中的思考按时间片落盘（G4）；重新接上的行没有后续 flush，这里立即写入。
            if (wasDone) previous.FlushStreaming();
            _thoughtRow = previous;
            // 已入组的思考要当拍从收起组头里释放成独立断行，否则实时预览被组头盖住，
            // 要等下一次工具状态变化才露出。仅重跑归一不够：归一不检查组内思考的运行态。
            if (wasDone) _thoughtRow = RevealRunningThought(previous);
        }
        else
        {
            CloseThought();
            // 回放不补造时长：历史行没有起止台账（V2.3）。
            _thoughtRow = new ThoughtRow(chunk, timed: !TargetReplaying);
            rows.Add(_thoughtRow);
        }
        NoteStreamedText(_thoughtRow);
        RequestFollow();
    }

    /// <summary>
    /// 运行中的思考不能留在收起组头里：从组内条目按到达序号释放成独立断行，
    /// 前后工具各自重新成组，实时预览回到会话流原位。
    /// 截断组会二次包住组头，先整体还原；返回释放后承载正文的行（归一可能把相邻思考并入更早一行）。
    /// </summary>
    private ThoughtRow RevealRunningThought(ThoughtRow thought)
    {
        if (RenderState is not { } runtime) return thought;
        // 回放期渲染窗口冻结：释放留到 FinishReplay 的整窗重建（那时思考仍按运行态作断行）。
        if (runtime.Replaying) return thought;
        var display = runtime.DisplayRows;
        if (!display.Any(row => HoldsThought(row, thought))) return thought;

        DissolveAllTruncations(display);
        for (var i = 0; i < display.Count; i++)
        {
            if (display[i] is not ToolBatchRow batch || !batch.Entries.Contains(thought)) continue;
            var entries = batch.TakeEntries();
            display.RemoveAt(i);
            batch.Dispose();
            var at = i;
            foreach (var entry in entries.OrderBy(item => item.Seq)) display.Insert(at++, entry);
            break;
        }
        NormalizeDisplayRuns(display, runtime);
        var revealed = runtime.ThoughtRow ?? thought;
        var revealAt = display.IndexOf(revealed);
        if (revealAt >= 0)
            CollapseTruncation(display, Math.Max(0, revealAt - 1), Math.Min(display.Count, revealAt + 2));
        else
            CollapseTruncation(display, 0, display.Count);
        return revealed;
    }

    /// <summary>行是否只是包着这条思考的壳（动词组条目 / 截断组嵌套）。</summary>
    private static bool HoldsThought(TranscriptRow row, ThoughtRow thought) => row switch
    {
        ToolBatchRow batch => batch.Entries.Contains(thought),
        TruncationRow truncation => truncation.Items.Any(item => HoldsThought(item, thought)),
        _ => false,
    };

    /// <summary>分片里是否有非空白字符（避免每片都 Trim 出临时串）。</summary>
    private static bool HasVisibleText(string chunk)
    {
        foreach (var c in chunk)
            if (!char.IsWhiteSpace(c)) return true;
        return false;
    }

    /// <summary>结束当前思考段（思考正文留在原行，后续 thought 分片另起一行）。</summary>
    private void CloseThought()
    {
        if (RenderState is { } runtime) CloseThought(runtime);
        else _thoughtRow = null;
    }

    /// <summary>
    /// 关闭指定会话的思考段：结束态取会话粘性 `ThinkingFoldMode`（Grok 的 thinking_display_mode），
    /// 完成的思考随相邻工具组折叠；回放期渲染窗口冻结，归一留到 FinishReplay 重建。
    /// </summary>
    private static void CloseThought(SessionRuntime runtime)
    {
        if (runtime.ThoughtRow is not { } thought) return;
        thought.FlushStreaming(); // 收尾读 Text 前先落盘缓冲（G4）
        // Grok tracker.finish_thinking：没有实际 token 的思考块直接移除，
        // 避免留下「思考 0s」的空行；空行还会占渲染窗口与截断组名额。
        if (!HasVisibleText(thought.Text))
        {
            runtime.Rows.Remove(thought);
            runtime.ThoughtRow = null;
            return;
        }
        thought.MarkDone(runtime.ThinkingFoldMode);
        runtime.ThoughtRow = null;
        if (!runtime.Replaying) NormalizeDisplayRuns(runtime.DisplayRows, runtime);
    }

    /// <summary>
    /// 正文段收尾：尾部未封口文本并入正文（同一个气泡容器里一次性定稿，V2.7）。
    /// 在「正文 → 思考 / 工具 / 用户消息 / 回合结束」这些边界调用。
    /// </summary>
    private void FinalizeAssistantTail()
    {
        if (_assistantRow is not { } row) return;
        row.FlushStreaming(); // 收尾读 Text 前先落盘缓冲（G4）
        row.FinalizeStreaming();
        _assistantRow = null;
    }

    /// <summary>Apply 的目标就是当前视图（决定是否触发滚动 / 全局状态）。</summary>
    private bool TargetIsActive => _renderTarget is null || ReferenceEquals(_renderTarget, _activeSession);

    /// <summary>terminal / execute 类工具：气泡名走 ChatACP execute 分支的命名口径。</summary>
    private static bool IsTerminalTool(GrokToolCall call)
    {
        var kind = call.Kind ?? "";
        var tool = call.ToolName ?? "";
        return kind.Contains("execute", StringComparison.OrdinalIgnoreCase)
               || kind.Contains("terminal", StringComparison.OrdinalIgnoreCase)
               || kind.Contains("shell", StringComparison.OrdinalIgnoreCase)
               || tool.Contains("terminal", StringComparison.OrdinalIgnoreCase)
               || tool.Contains("run_terminal", StringComparison.OrdinalIgnoreCase)
               || tool.Contains("shell", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>工具入参（rawInput / input）；没有对象时返回 null。</summary>
    private static JsonObject? ToolArgsOf(GrokToolCall call) =>
        Json.Obj(call.Raw["rawInput"]) ?? Json.Obj(call.Raw["input"]);

    private static string? ToolCommandOf(GrokToolCall call)
    {
        if (ToolArgsOf(call) is not { } args) return call.Title;
        return Json.StrOf(args, "command") ?? Json.StrOf(args, "cmd")
            ?? Json.StrOf(args, "script") ?? call.Title;
    }

    private static string? ToolDescriptionOf(GrokToolCall call, GrokUpdate update) =>
        TerminalEntryNaming.DescriptionOfTool(ToolArgsOf(call), update.Meta);

    /// <summary>历史回放期间：滚动与轨迹重建都留到 <c>FinishReplay</c> 收尾，避免逐条 O(n²)。</summary>
    private bool TargetReplaying => (_renderTarget ?? _activeSession)?.Replaying == true;

    /// <summary>
    /// 本端 prompt 的实时回显（grok leader 在 advertise userMessageEcho 后逐条推送）：
    /// 非回放、本回合在飞、且不带 hideFromScrollback 的 user 分片都是客户端自己已经画过的内容。
    /// </summary>
    private bool IsOwnPromptEcho(GrokUpdate update)
    {
        if (TargetReplaying) return false;
        if ((_renderTarget ?? _activeSession) is not { Busy: true }) return false;
        return HiddenFromScrollback(update) != true;
    }

    /// <summary>agent 注入的用户块（hideFromScrollback）：照常显示，但不是用户原话。</summary>
    private static bool IsInjectedUserBlock(GrokUpdate update) => HiddenFromScrollback(update) == true;

    private static bool? HiddenFromScrollback(GrokUpdate update)
    {
        var updateMeta = Json.Obj(update.Payload["_meta"]);
        return Json.BoolOf(updateMeta, "hideFromScrollback")
               ?? Json.BoolOf(update.Meta, "hideFromScrollback");
    }

    private void UpsertTool(GrokUpdate update, bool isUpdate)
    {
        var call = update.ToolCall;
        if (call is null) return;
        var id = call.ToolCallId ?? Guid.NewGuid().ToString();

        // 工具调用打断流式段：正文与思考都到此收束，工具行之后的分片另起气泡
        // （ChatACP 在 tool_call / tool_call_update 上都把两个 stream id 置空）。
        // 例外：对已有工具行的 patch 更新不切段（V2.1，ChatACP `e441936`）。
        var isPatch = isUpdate && _toolRows.ContainsKey(id);
        if (!isPatch)
        {
            FinalizeAssistantTail();
            _assistantRow = null;
            CloseThought();
        }
        else
        {
            // 取证（V2.1）：patch 更新确实没有再切段。
            Coax.Desktop.Services.StartTrace.Mark($"tool.patch noclose id={id} kind={call.Kind}");
        }

        if (!_toolRows.TryGetValue(id, out var row))
        {
            var name = call.ToolName ?? call.Title ?? "tool";
            // MCP 派发（use_tool）按 Grok `UseToolCallBlock::header_line` 显示 `Server Action`；
            // terminal / execute 类工具按 ChatACP execute 分支生成（有使用描述用 `Run: 说明`）。
            var bubbleTitle = ToolClassContract.Classify(call.ToolName, call.Kind) == ToolVerb.McpCall
                ? ToolClassContract.McpTitle(McpToolNameOf(call), call.Title)
                : IsTerminalTool(call)
                    ? TerminalEntryNaming.EntryNameOf(ToolCommandOf(call), ToolDescriptionOf(call, update), call.Title, "Run")
                    : call.Title ?? name;
            row = new ToolRow(id, name, call.Kind ?? "other", bubbleTitle);
            row.Sections.Add(new ToolSection("输入", "input", CapToolBody(call.InputJson ?? "{}")));
            HookToolRow(row, Cwd);
            _toolRows[id] = row;
            CurrentRows.Add(row);
        }

        if (call.ToolName is { Length: > 0 } toolName && row.Name == row.Title) { /* 名称已就绪 */ }
        var statusChanged = call.Status is { Length: > 0 } incomingStatus && row.Status != incomingStatus;
        if (call.Status is { Length: > 0 } status) row.Status = status;
        if (call.Kind is { Length: > 0 } kind) row.KindTag = kind;
        // 回放期的 result 更新不覆盖 tool_call 已确定的标题（ChatACP `055b949`）。
        // MCP 行例外：tool_call_update 只带 wire 名（`server__action`），标题始终按 Server Action 重算。
        if (row.Verb == ToolVerb.McpCall)
        {
            if (McpToolNameOf(call) is { Length: > 0 } mcpName)
                row.Title = ToolClassContract.McpTitle(mcpName, call.Title);
        }
        else if (call.Title is { Length: > 0 } title && isUpdate && !TargetReplaying) row.Title = title;
        // terminal 类工具始终按「使用描述」重算气泡名：回包可能晚到并带来 description。
        if (IsTerminalTool(call))
            row.Title = TerminalEntryNaming.EntryNameOf(ToolCommandOf(call), ToolDescriptionOf(call, update), call.Title, "Run");

        // 运行页与气泡共用同一条命令的条目：描述只在 _meta 里时回填给注册表，两处名字保持同一口径。
        if (IsTerminalTool(call)
            && ToolDescriptionOf(call, update) is { } toolDescription
            && ToolCommandOf(call) is { } toolCommand)
        {
            AgentTerminals.DescribeRunning(toolCommand, toolDescription);
        }

        // 需求 2：结果统一解析（diff → rawOutput → content text → rawInput），
        // 同时喂路径、输出段、Diff 段、最近读取基线与写盘台账。
        var result = GrokToolResult.Parse(call);
        if (call.Path is { Length: > 0 } path) row.Path = path;
        ApplyGrokToolResult(row, result, isUpdate);

        // 完成 / 失败会改写折叠态（read 收起）：独立出来的成员要重新并回相邻动词组。
        if (statusChanged && (row.IsCompleted || row.IsFailed) &&
            RenderState is { Replaying: false } foldState)
            NormalizeDisplayRuns(foldState.DisplayRows, foldState);

        // 图片产物（view_image / 截图工具）：路径是本地图片时在详情里出一段缩略图（V3.6）。
        if (row.ImageSection is null
            && row.Path is { Length: > 0 } imagePath
            && ToolSection.LooksLikeImage(imagePath))
        {
            row.ImageSection = new ToolSection("图片", "image", "", imagePath);
            row.Sections.Add(row.ImageSection);
        }

        // 回放期间不逐条重建轨迹：RefreshTrajectory 每次都遍历全部行，1 万多次工具更新
        // 乘上不断增长的行数就是 O(n²)，正是载入时 UI 卡死的来源。收尾时统一重建一次。
        if (TargetIsActive && !TargetReplaying)
        {
            RefreshTrajectory();
            RequestFollow();
        }
    }

    /// <summary>
    /// MCP 派发的被调工具名（`chatacp-tools__view_image`）：<c>use_tool</c> 的
    /// <c>rawInput.tool_name</c>。派发调用本身的 <c>title</c> 只有 <c>use_tool</c>，没有信息量。
    /// </summary>
    private static string? McpToolNameOf(GrokToolCall call)
    {
        var rawInput = Json.Obj(call.Raw["rawInput"]) ?? Json.Obj(call.Raw["input"]);
        return Json.StrOf(rawInput, "tool_name") ?? Json.StrOf(rawInput, "toolName");
    }

    // ── C13：工具调用轨迹（按会话流顺序列出每次工具调用的时刻/类别/状态/目标）──

    /// <summary>
    /// 需求 2：把 Grok 工具结果接到会话流与台账。
    /// 路径进 Quick Open，diff 进「修改」段，正文进输出段（完整正文留在 <see cref="ToolRow.ReadFullOutput"/>），
    /// read 结果播种最近读取基线，write / edit 完成后记一条 observed 台账。
    /// </summary>
    private void ApplyGrokToolResult(ToolRow row, GrokToolResult result, bool isUpdate)
    {
        var changes = ChangeTrackerForRenderTarget;
        // 历史回放只重建展示：不把旧会话的读 / 写回灌到当前工作区的索引与台账。
        var replay = TargetReplaying;
        var absolute = "";
        // 最终 tool_call_update 常只带 content、没有 rawInput：路径沿用这条工具行在建行时记下的。
        var toolPath = result.Path is { Length: > 0 } fromResult ? fromResult : row.Path;
        if (toolPath.Length > 0)
        {
            try { absolute = ResolveToolPath(toolPath, Cwd); }
            catch (Exception) { absolute = toolPath; }
            if (row.Path.Length == 0) row.Path = absolute;
            if (!replay && result.Operation is GrokToolOperation.Read or GrokToolOperation.Edit
                or GrokToolOperation.Write or GrokToolOperation.List or GrokToolOperation.Search)
            {
                try { QuickOpenService.Touch(Cwd, absolute); } catch (Exception) { /* 索引失败不影响工具行 */ }
            }
        }

        // 检索 / 列目录的命中列表：把结果里出现的文件路径也喂给 Quick Open（结果侧已限 200 条）。
        if (!replay && result.Locations.Count > 0)
        {
            foreach (var hit in result.Locations.Take(200))
            {
                string full;
                try { full = ResolveToolPath(hit, Cwd); }
                catch (Exception) { continue; }
                try { QuickOpenService.Touch(Cwd, full); } catch (Exception) { /* 索引失败不影响工具行 */ }
            }
        }

        if (result.Diffs.Count > 0)
        {
            var body = DiffBodyOf(result.Diffs);
            if (row.DiffSection is { } existing) existing.UpdateBody(body);
            else
            {
                row.DiffSection = new ToolSection("修改", "diff", body);
                row.Sections.Add(row.DiffSection);
            }
        }

        if (result.Text.Length > 0 && isUpdate)
        {
            // 完整正文原样保留（大输出由行内落临时文件），内联段只裁显示；
            // 「查看全文 / 复制全文」从完整正文取，和这里的内联前缀不是同一份。
            row.SetFullOutput(result.Text);
            var inline = CapToolBody(result.Text);
            // 原地改正文：整段替换会重建详情容器（滚动位置归零）并重复解析 JSON。
            if (row.OutputSection is { } section) section.UpdateBody(inline);
            else
            {
                row.OutputSection = new ToolSection("输出", "output", inline);
                row.Sections.Add(row.OutputSection);
            }
            // WebSearch：引用网站按域名计入动词组（Grok verb_group.rs 的 sources）。
            if (!row.IsFailed && row.CollectsWebSources)
            {
                foreach (var host in WebSources.Extract(result.Text)) row.Sources.Add(host);
            }
        }
        row.RefreshPreview();

        if (absolute.Length == 0) return;

        if (result.Operation == GrokToolOperation.Read)
        {
            // raw_output 是没带行号前缀的原文，最适合当写前基线；只有带行号的 content 时剥掉前缀。
            // 范围读取（start>1 或带 end/limit）只拿到局部正文，不能当整文件基线，否则
            // 后续 Edit 的整文件撤销会把文件截成这一段。
            var slice = result.StartLine is > 1 || result.EndLine is not null;
            var baseline = result.RawOutput is { Length: > 0 } raw
                ? raw
                : StripReadLineNumbers(result.Text);
            if (!slice && !replay && baseline.Length > 0) changes.NoteRead(absolute, baseline);
            row.ResultBaseline = !slice && baseline.Length > 0 ? baseline : null;
            row.StartLine = result.StartLine;
            row.EndLine = result.EndLine;
            return;
        }

        if (!replay && result.Operation is GrokToolOperation.Write or GrokToolOperation.Edit
            && (row.IsCompleted || row.IsFailed))
        {
            RecordToolWrite(changes, row, result, absolute);
        }
    }

    /// <summary>工具结果所属工作区的台账：后台会话的结果进它自己的工作区，不串到前台。</summary>
    private ChangeTracker ChangeTrackerForRenderTarget =>
        (_renderTarget ?? _activeSession)?.Workspace?.Runtime?.Changes ?? _changes;

    /// <summary>与台账同源的回合快照：写前整文基线取本轮发送时的 base。</summary>
    private TurnHistoryService TurnHistoryForRenderTarget =>
        (_renderTarget ?? _activeSession)?.Workspace?.Runtime?.TurnHistory ?? Runtime.TurnHistory;

    /// <summary>本轮发送时拍的 base 提交；没有基线时为空（服务回退到最近一次提交）。</summary>
    private string TurnBaseForRenderTarget =>
        (_renderTarget ?? _activeSession)?.TurnBaseline?.BaseCommit ?? "";

    /// <summary>工具结果的写盘台账：优先用最近读取 / 上一条目基线，其次是 rawInput 与磁盘回读。</summary>
    private void RecordToolWrite(ChangeTracker changes, ToolRow row, GrokToolResult result, string absolute)
    {
        var before = changes.BaselineOf(absolute) ?? row.ResultBaseline;
        if (before is null && IsInsideWorkspace(changes, absolute))
        {
            // 写前整文由本轮的 base 快照提供；git 读取放后台，回来后回 UI 线程记账。
            _ = RecordToolWriteFromSnapshotAsync(changes, row, result, absolute, TurnBaseForRenderTarget);
            return;
        }
        FinishToolWrite(changes, row, result, absolute, before);
    }

    private async Task RecordToolWriteFromSnapshotAsync(ChangeTracker changes, ToolRow row, GrokToolResult result,
        string absolute, string commit)
    {
        string? before = null;
        try
        {
            before = await TurnHistoryForRenderTarget.BaselineOfFileAsync(absolute, commit).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 快照不可用（非 Git 工作区 / 文件被跳过）时按「无基线」记账。
        }
        Post(() => FinishToolWrite(changes, row, result, absolute, before));
    }

    private void FinishToolWrite(ChangeTracker changes, ToolRow row, GrokToolResult result, string absolute,
        string? before)
    {
        // 右栏优先读磁盘：Grok 直接写盘，结果里的 content / diff 只是意图，
        // 实际编码、换行与后处理以磁盘为准；读不到时才退回计算结果与结果正文。
        var computed = result.Operation == GrokToolOperation.Edit && before is { } baseline
            ? ApplyDiffs(baseline, result.Diffs)
            : null;
        var after = TryReadText(absolute) ?? computed ?? result.After;
        if (after is null) return;

        var inside = IsInsideWorkspace(changes, absolute);
        var source = result.Operation == GrokToolOperation.Edit ? "grok edit" : "grok write";
        if (!inside) source += "（工作区外）";
        var entry = changes.RecordObserved(absolute, before, after, source, outsideWorkspace: !inside);
        row.ResultBaseline = before;
        row.ResultSource = entry.SourceNote.Length > 0 ? entry.SourceNote : source;
        if (TargetIsActive)
        {
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(ChangeTitle));
        }
        AddLog($"工具写盘 {entry.FileName} (+{entry.Added} -{entry.Removed})", "write");
    }

    private static bool IsInsideWorkspace(ChangeTracker changes, string absolute)
    {
        try
        {
            var root = changes.Cwd.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(absolute).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>把 hunk 级 oldText/newText 逐块应用回整文件基线；有一块对不上就放弃。</summary>
    private static string? ApplyDiffs(string baseline, IReadOnlyList<GrokToolDiff> diffs)
    {
        if (diffs.Count == 0 || baseline.Length > MaxObservedToolBytes) return null;
        var text = baseline;
        foreach (var diff in diffs)
        {
            if (diff.Before is not { Length: > 0 } before || diff.After is not { } after) return null;
            var index = text.IndexOf(before, StringComparison.Ordinal);
            if (index < 0) return null;
            text = string.Concat(text.AsSpan(0, index), after, text.AsSpan(index + before.Length));
        }
        return text;
    }

    /// <summary>Diff 段正文：每块先给旧行（-）再给新行（+）；大块只保留前半并标注。</summary>
    private static string DiffBodyOf(IReadOnlyList<GrokToolDiff> diffs)
    {
        const int cap = 200_000;
        var sb = new System.Text.StringBuilder();
        foreach (var diff in diffs)
        {
            if (sb.Length >= cap) break;
            if (diffs.Count > 1 && diff.Path.Length > 0) sb.Append("--- ").AppendLine(diff.Path);
            AppendDiffLines(sb, diff.Before, '-', cap);
            AppendDiffLines(sb, diff.After, '+', cap);
        }
        if (sb.Length >= cap) sb.Append("\n…（修改正文超过 200000 字符，完整内容请在文件页查看）");
        return sb.ToString().TrimEnd();
    }

    private static void AppendDiffLines(System.Text.StringBuilder sb, string? text, char sign, int cap)
    {
        if (string.IsNullOrEmpty(text) || sb.Length >= cap) return;
        var start = 0;
        while (start <= text.Length && sb.Length < cap)
        {
            var end = text.IndexOf('\n', start);
            var line = (end < 0 ? text[start..] : text[start..end]).TrimEnd('\r');
            sb.Append(sign).Append(line).Append('\n');
            if (end < 0) break;
            start = end + 1;
        }
    }

    /// <summary>读取工具 content 的行号前缀（<c>12→text</c>），得到原始正文。</summary>
    private static string StripReadLineNumbers(string text)
    {
        if (text.Length == 0) return text;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var arrow = lines[i].IndexOf('→');
            if (arrow <= 0) continue;
            var digits = true;
            for (var j = 0; j < arrow; j++)
            {
                if (char.IsDigit(lines[i][j])) continue;
                digits = false;
                break;
            }
            if (digits) lines[i] = lines[i][(arrow + 1)..];
        }
        return string.Join('\n', lines);
    }

    private static string? TryReadText(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length <= MaxObservedToolBytes ? File.ReadAllText(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>工具观测路径的读盘 / diff 上限：再大只保留条目与查看入口。</summary>
    private const long MaxObservedToolBytes = 8L * 1024 * 1024;

    /// <summary>工具正文超限截断：单行上限之外再给工具输入 / 输出一个可见的字符上限。</summary>
    private static string CapToolBody(string text) =>
        text.Length <= SessionRuntime.MaxToolBodyChars
            ? text
            : text[..SessionRuntime.MaxToolBodyChars] + "\n\n…（内联仅显示前 64000 字符，点「查看全文」看完整输出）";

    public ObservableCollection<TrajectoryRow> Trajectory { get; } = [];

    /// <summary>
    /// 中栏页头第二个页签：工具调用时间线（dsh 会话头的 Chat / Trajectory）。页面本身复用
    /// <see cref="Trajectory"/> 的投影，不另建一份数据。
    /// </summary>
    [ObservableProperty]
    private bool _showTrajectoryView;

    public bool ShowChatView => !ShowTrajectoryView;

    partial void OnShowTrajectoryViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowChatView));
        // 打开时补一次重建：隐藏期间的更新只记账（_trajectoryDirty），列表停在旧快照上。
        if (value) FlushTrajectoryIfDirty();
    }

    [RelayCommand]
    private void ShowChatTab() => ShowTrajectoryView = false;

    [RelayCommand]
    private void ShowTrajectoryTab() => ShowTrajectoryView = true;


    public bool HasTrajectory => Trajectory.Count > 0;

    public string TrajectoryCountText => $"{Trajectory.Count} 次工具调用";

    /// <summary>轨迹列表当前是否有人看：中栏 Trajectory 页签，或右栏工作台里的那枚「轨迹」页签。</summary>
    private bool TrajectoryOnScreen => ShowTrajectoryView || ShowWorkbenchPanel;

    /// <summary>视图不可见期间来过工具更新：切回轨迹时补一次重建，避免看到旧快照。</summary>
    private bool _trajectoryDirty;

    /// <summary>上次投影进 <see cref="Trajectory"/> 的工具行（与集合逐项对齐，用于增量对比）。</summary>
    private readonly List<ToolRow> _trajectoryTools = [];

    /// <summary>
    /// 轨迹增量刷新：按行序对比上次的快照，只改变化的条目、只追加新条目。
    /// 之前每次都 Clear + 全量 Add，工具输出一分片就整表重建一次，长回合里这是可见的卡顿来源。
    /// </summary>
    public void RefreshTrajectory(bool force = false)
    {
        // 看不见的轨迹不值得每来一条工具更新就清表重填：回放外的大会话里这就是 O(n²) 的来源。
        if (!force && !TrajectoryOnScreen)
        {
            _trajectoryDirty = true;
            // 隐藏期间不保留对工具行的引用（工具段正文可能很大，行随时会被上限裁掉）：
            // 下次显示时整表重建一次。
            if (_trajectoryTools.Count > 0)
            {
                _trajectoryTools.Clear();
                Trajectory.Clear();
            }
            return;
        }
        _trajectoryDirty = false;

        if (StartTrace.Enabled) StartTrace.Mark($"traj.begin rows={Rows.Count} have={Trajectory.Count}");
        var index = 0;
        foreach (var row in Rows)
        {
            if (row is not ToolRow tool) continue;
            if (index < _trajectoryTools.Count && index < Trajectory.Count
                && ReferenceEquals(_trajectoryTools[index], tool))
            {
                var existing = Trajectory[index];
                if (existing.Title != tool.Title || existing.Kind != tool.KindTag
                    || existing.Status != tool.Status || existing.Path != tool.Path)
                {
                    Trajectory[index] = ProjectTrajectory(tool);
                }
            }
            else if (index >= _trajectoryTools.Count)
            {
                Trajectory.Add(ProjectTrajectory(tool));
                _trajectoryTools.Add(tool);
            }
            else
            {
                // 窗口头被裁掉 / 换了会话：从这里起整段重投影（只发生一次）。
                RebuildTrajectoryFrom(index);
                break;
            }

            index++;
        }

        if (_trajectoryTools.Count > index)
        {
            _trajectoryTools.RemoveRange(index, _trajectoryTools.Count - index);
            while (Trajectory.Count > index) Trajectory.RemoveAt(Trajectory.Count - 1);
        }

        OnPropertyChanged(nameof(HasTrajectory));
        OnPropertyChanged(nameof(TrajectoryCountText));
        if (StartTrace.Enabled) StartTrace.Mark($"traj.end n={Trajectory.Count}");
    }

    private static TrajectoryRow ProjectTrajectory(ToolRow tool) => new(
        tool.StartedAt.ToString("HH:mm:ss"),
        tool.Title,
        tool.KindTag,
        tool.Status,
        tool.Path);

    /// <summary>关卡（行被上限裁掉）时同步摘掉轨迹里的对应条目，快照不再持有已释放的工具行。</summary>
    private void DropTrajectoryEntry(TranscriptRow row)
    {
        if (row is not ToolRow tool) return;
        // 上限裁剪总是删最旧的行：命中的通常是轨迹快照的第一条，省掉一次全表查找。
        var index = _trajectoryTools.Count > 0 && ReferenceEquals(_trajectoryTools[0], tool)
            ? 0
            : _trajectoryTools.IndexOf(tool);
        if (index < 0) return;
        _trajectoryTools.RemoveAt(index);
        if (index < Trajectory.Count) Trajectory.RemoveAt(index);
        OnPropertyChanged(nameof(HasTrajectory));
        OnPropertyChanged(nameof(TrajectoryCountText));
    }

    /// <summary>从第 <paramref name="index"/> 条工具行起重投影尾巴（会话切换 / 头部被裁时用）。</summary>
    private void RebuildTrajectoryFrom(int index)
    {
        _trajectoryTools.RemoveRange(index, _trajectoryTools.Count - index);
        while (Trajectory.Count > index) Trajectory.RemoveAt(Trajectory.Count - 1);
        var at = 0;
        foreach (var row in Rows)
        {
            if (row is not ToolRow tool) continue;
            if (at++ < index) continue;
            Trajectory.Add(ProjectTrajectory(tool));
            _trajectoryTools.Add(tool);
        }
    }

    /// <summary>轨迹重新可见时补一次强制重建；隐藏期间没来过更新、或现在还看不见，都先不动。</summary>
    private void FlushTrajectoryIfDirty()
    {
        if (_trajectoryDirty && TrajectoryOnScreen) RefreshTrajectory(force: true);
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
        var state = RenderState;
        if (state is null) return;
        // 会话流里也留一份清单：ChatACP 同时有 .plan-row 与右上角悬浮胶囊两种呈现。
        // agent 连发 planUpdate 时原地刷新同一行（V3.8，ChatACP `1171876`）：位置与高度都不抖。
        // 胶囊与计划行共用同一批条目对象，Goal 行的 cancelled 切换因此直接反映到气泡（V3.7）。
        PlanRow target;
        if (CurrentRows.LastOrDefault(r => r is PlanRow) is PlanRow existing)
        {
            existing.Update(list);
            target = existing;
        }
        else
        {
            target = new PlanRow(list);
            CurrentRows.Add(target);
        }

        state.PlanEntries = target.Entries;
        state.PlanSummary = $"计划 {target.DoneCount}/{target.TotalCount}";
        if (TargetIsActive)
        {
            PlanEntries = state.PlanEntries;
            PlanSummary = state.PlanSummary;
            NotifyGoalChanged();
        }
    }

    /// <summary>
    /// agent 推来的可用命令表：先落到「这次更新所属的会话」自己的清单，再决定要不要投影到窗口级
    /// <see cref="Commands"/>。并行会话各自推表时互不覆盖，切回来时看到的是自己那份。
    /// </summary>
    private void ApplyCommands(IReadOnlyList<JsonObject> commands)
    {
        var parsed = new List<CommandItem>();
        foreach (var c in commands)
        {
            var name = Json.StrOf(c, "name");
            if (string.IsNullOrEmpty(name)) continue;
            parsed.Add(new CommandItem(name!, Json.StrOf(c, "description") ?? "", "agent"));
        }
        if (RenderState is { } owner)
        {
            owner.Commands.Clear();
            owner.Commands.AddRange(parsed);
            if (!TargetIsActive) return;
        }
        ProjectCommands(parsed);
    }

    /// <summary>把某条会话存下的命令表投影到窗口级 palette（切会话 / 切工作区时调用）。</summary>
    private void ProjectCommands(IReadOnlyList<CommandItem> commands)
    {
        Commands.Clear();
        foreach (var c in commands) Commands.Add(c);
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

    private void ShowPermissionCard(SessionRuntime runtime, GrokPermissionRequest request)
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
        // 卡片固定落在发起请求的那条会话流里：后台会话 / 后台工作区的审批不会写进当前 Rows。
        var row = new PermissionCardRow(title, detail, path, options,
            (r, optionId) => ResolvePermissionCard(runtime, r, optionId));
        // 自动档位下直接落定为已决，卡片只作审计记录，不再显示可点选项。
        if (auto is not null)
        {
            row.IsResolved = true;
            row.ResolvedText = (verdict == ConfirmVerdict.Deny ? "已自动拒绝：" : "已自动允许：") +
                               (autoChosen?.Name ?? auto);
        }

        runtime.Rows.Add(row);
        // 自动交互内容交给普通新尾行链路（OnRowsChanged → RequestNewTail）：跟随态追底，
        // 浏览态只累计未读，不改变阅读位置。
        if (!ReferenceEquals(runtime, _activeSession)) runtime.Unread++;
    }

    private void ResolvePermissionCard(SessionRuntime runtime, PermissionCardRow row, string? optionId)
    {
        row.IsResolved = true;
        var chosen = row.Options.FirstOrDefault(o => o.OptionId == optionId);
        row.ResolvedText = chosen is null
            ? "已取消"
            : (chosen.IsReject ? "已拒绝" : "已允许") + "：" + chosen.Name;
        if (runtime.PendingPermissions.TryGetValue(row.Title, out var tcs))
        {
            runtime.PendingPermissions.TryRemove(row.Title, out _);
            tcs.TrySetResult(optionId);
        }
    }

    /// <summary>
    /// leader 的 <c>interaction_resolved</c> / cancelAll：关闭本地卡片并让挂起的选择以取消结算。
    /// 会话层已经把这次交互的 JSON-RPC 回包吞掉，这里不能再发第二次应答。
    /// </summary>
    private void DismissInteractionCard(SessionRuntime runtime, string? toolCallId)
    {
        if (!string.IsNullOrEmpty(toolCallId) &&
            runtime.PendingInteractionCards.Remove(toolCallId, out var dismiss))
        {
            try { dismiss(); }
            catch (Exception ex) { AddLog("关闭交互卡失败：" + ex.Message, "agent"); }
        }
        else
        {
            foreach (var key in runtime.PendingInteractionCards.Keys.ToArray())
            {
                if (runtime.PendingInteractionCards.Remove(key, out var cancel))
                {
                    try { cancel(); } catch (Exception) { /* 已结算 */ }
                }
            }
        }

        foreach (var row in runtime.Rows.OfType<PermissionCardRow>().Where(r => !r.IsResolved).ToArray())
        {
            row.IsResolved = true;
            row.ResolvedText = "已在其他窗口处理";
        }
        foreach (var row in runtime.Rows.OfType<ElicitationCardRow>().Where(r => !r.IsResolved).ToArray())
        {
            row.IsResolved = true;
            row.ResolvedText = "已在其他窗口处理";
        }
    }

    private async Task<string?> RequestPermissionAsync(SessionRuntime runtime, GrokPermissionRequest request)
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
        runtime.PendingPermissions[title] = tcs;
        var toolCallId = request.ToolCallId;
        if (toolCallId is { Length: > 0 })
        {
            runtime.PendingInteractionCards[toolCallId] = () => tcs.TrySetResult(null);
        }
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            if (toolCallId is { Length: > 0 })
                runtime.PendingInteractionCards.Remove(toolCallId);
            runtime.PendingPermissions.TryRemove(title, out _);
        }
    }

    private async Task<JsonObject> RequestElicitationAsync(SessionRuntime runtime, JsonObject parameters)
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
                // 表单写进发起请求的会话流；后台会话的 elicitation 不落到当前 Rows。
                runtime.Rows.Add(row);
                // 同 ShowPermissionCard：自动表单只走新尾行链路，浏览态不拽底。
                if (!ReferenceEquals(runtime, _activeSession)) runtime.Unread++;
                _ = Task.Delay(delay).ContinueWith(_ => Post(() => row.SubmitCommand.Execute(null)));
            });
            return await pending.Task.ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCallId = Json.StrOf(parameters, "toolCallId") ?? Json.StrOf(parameters, "tool_call_id")
            ?? Json.StrOf(Json.Obj(parameters["params"]) ?? new JsonObject(), "toolCallId");
        if (toolCallId is { Length: > 0 })
        {
            runtime.PendingInteractionCards[toolCallId] =
                () => tcs.TrySetResult(new JsonObject { ["action"] = "cancel" });
        }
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
            runtime.Rows.Add(row);
            // 同 ShowPermissionCard：自动表单只走新尾行链路，浏览态不拽底。
            if (!ReferenceEquals(runtime, _activeSession)) runtime.Unread++;
        });
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            if (toolCallId is { Length: > 0 })
                runtime.PendingInteractionCards.Remove(toolCallId);
        }
    }

    /// <summary>审批卡里展示的计划摘要上限（对齐 ChatACP <c>PLAN_EXCERPT_CHARS</c>）。</summary>
    private const int ExitPlanExcerptChars = 1_500;

    /// <summary>
    /// grok <c>_x.ai/exit_plan_mode</c>：把计划摘要渲染成审批卡，回
    /// <c>{outcome: approved|cancelled|abandoned, feedback?}</c>。
    /// 线上有两种形状：平铺参数，或再包一层 <c>{method, params}</c>（网关形状）。
    /// </summary>
    private async Task<JsonObject> RequestExitPlanModeAsync(SessionRuntime runtime, JsonObject parameters)
    {
        var inner = Json.Obj(parameters["params"]) ?? parameters;
        var plan = Json.StrOf(inner, "planContent") ?? Json.StrOf(inner, "plan_content") ?? "";
        var excerpt = plan.Length > ExitPlanExcerptChars
            ? plan[..ExitPlanExcerptChars] + "\n…"
            : plan;
        var message = plan.Length > 0
            ? "Grok 请求退出计划模式。\n\n" + excerpt
            : "Grok 请求退出计划模式（未附带计划内容）。";

        // 审批卡进当前可见会话：后台会话请求时先切过去（与权限卡同一语义）。
        await ActivateForInteractionAsync(runtime).ConfigureAwait(true);

        var request = new JsonObject
        {
            ["message"] = message,
            ["mode"] = "form",
            ["requestedSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["decision"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["title"] = "计划审批",
                        ["description"] = "批准后继续执行；取消并填写意见会作为反馈送回模型。",
                        ["oneOf"] = new JsonArray(
                            new JsonObject { ["const"] = "approved", ["title"] = "批准计划" },
                            new JsonObject { ["const"] = "cancelled", ["title"] = "不批准" }),
                    },
                },
            },
        };

        var result = await RequestElicitationAsync(runtime, request).ConfigureAwait(true);
        var action = Json.StrOf(result, "action") ?? "cancel";
        if (action is "decline" or "cancel") return new JsonObject { ["outcome"] = "abandoned" };
        var content = Json.Obj(result["content"]) ?? new JsonObject();
        var decision = (Json.StrOf(content, "decision") ?? "").Trim();
        if (decision == "approved") return new JsonObject { ["outcome"] = "approved" };
        if (decision.Length == 0 || decision == "cancelled") return new JsonObject { ["outcome"] = "cancelled" };
        // 自定义自由文本 = 不批准并附反馈。
        return new JsonObject { ["outcome"] = "cancelled", ["feedback"] = decision };
    }

    /// <summary>把请求方会话切到前台；已在 UI 线程时直接执行。</summary>
    private Task ActivateForInteractionAsync(SessionRuntime runtime)
    {
        if (ReferenceEquals(runtime, _activeSession)) return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { if (!ReferenceEquals(runtime, _activeSession)) ActivateSession(runtime); }
            finally { tcs.TrySetResult(); }
        });
        return tcs.Task;
    }

    private static List<ElicitationFieldViewModel> ParseElicitationFields(JsonObject parameters)    {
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
            var fieldType = Json.StrOf(prop, "type") ?? "string";
            // JSON Schema 的 array + items.enum 就是多选；items.oneOf 同理（V3.3）。
            JsonObject choiceHost = prop;
            if (fieldType == "array" && prop["items"] is JsonObject items)
            {
                choiceHost = items;
                fieldType = "multiselect";
            }

            var choices = new List<ElicitationOptionViewModel>();
            if (choiceHost["oneOf"] is JsonArray oneOf)
            {
                foreach (var o in oneOf.OfType<JsonObject>())
                {
                    var value = Json.StrOf(o, "const") ?? Json.StrOf(o, "value") ?? "";
                    choices.Add(new ElicitationOptionViewModel(value,
                        Json.StrOf(o, "title") ?? value,
                        Json.StrOf(o, "description") ?? ""));
                }
            }
            else if (choiceHost["enum"] is JsonArray en)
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
                fieldType,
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
                long l => JsonValue.Create(l),
                double d => JsonValue.Create(d),
                // 多选按数组回传（V3.3）。
                IReadOnlyList<string> many => new JsonArray([.. many.Select(v => (JsonNode?)JsonValue.Create(v))]),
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
        SetDiffFiles(null);
        SelectedDiffFile = entry;
        DiffOpen = true;
    }

    /// <summary>让工具行的路径动作落到宿主上（nx 的 openFile / openDiff 的回调注册）。</summary>
    private void HookToolRow(ToolRow row, string basePath)
    {
        row.Activated += r => OpenToolPath(r, basePath);
        // agent 读 / 写 / 改过的文件进 Ctrl+P 的「最近」：读类按 basePath 解析，写入同样。
        if (row.Path.Length > 0 && row.KindTag is "read" or "edit" or "write" or "list")
        {
            try { QuickOpenService.Touch(basePath, ResolveToolPath(row.Path, basePath)); }
            catch (Exception) { /* 路径解析失败不影响会话流 */ }
        }
    }

    /// <summary>
    /// nx 的 <c>tool-row--action</c> 点击：读类工具开文件（<c>openFile</c>），
    /// 其余开 Diff（<c>openDiff</c>）。左栏按 ChatACP <c>resolveDiffBefore</c> 的三档取：
    /// 主会话台账的 Before → worker 槽位记的写前副本 → 空基线。
    /// </summary>
    private void OpenToolPath(ToolRow row, string basePath)
    {
        if (row.Path.Length == 0) return;
        var path = ResolveToolPath(row.Path, basePath);
        if (row.KindTag == "read")
        {
            // read 工具带 rawInput.line / limit：打开后滚动并高亮目标行范围（需求 1 的行号落位）。
            if (row.StartLine is > 0) FileViewer.OpenAt(path, row.StartLine, row.EndLine);
            else FileViewer.Open(path);
            OpenFilesTab();
            return;
        }

        var tracked = Changes.FirstOrDefault(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
        if (tracked is not null)
        {
            ShowDiff(tracked);
            return;
        }
        // 来源优先级：工具结果里的写前基线 → 台账最近读取 → worker 槽位的写前副本 → 空基线。
        var baseline = row.ResultBaseline ?? ChangeTrackerForRenderTarget.BaselineOf(path);
        var source = row.ResultSource;
        if (baseline is null && _workers.GetWriteBaseline(path) is { } worker)
        {
            baseline = worker.Before;
            source = "worker 写前副本";
        }
        OpenAdhocDiff(path, baseline, source);
    }

    /// <summary>Diff 左栏的单文件数据源（台账里没有 Before 的现场 diff）。</summary>
    private ObservableCollection<ChangeEntry>? _adhocDiffFiles;

    /// <summary>
    /// 台账 / worker 基线都没有该文件时仍然打开 Before ↔ Current：左栏用空基线
    /// （ChatACP <c>resolveDiffBefore</c> 的 empty 档），右侧是磁盘当前内容。
    /// 空基线的 diff 只有「新增」，hunk 还原因此不成立（保持禁用）。
    /// </summary>
    private void OpenAdhocDiff(string path, string? baseline = null, string source = "")
    {
        try
        {
            if (!File.Exists(path))
            {
                FileViewer.Open(path);
                OpenFilesTab();
                return;
            }
            var info = new FileInfo(path);
            if (info.Length > MaxAdhocDiffBytes)
            {
                ShowToast($"文件过大（{info.Length / (1024.0 * 1024.0):0.0} MiB），已改为打开文件视图");
                FileViewer.Open(path);
                OpenFilesTab();
                return;
            }
            var after = File.ReadAllText(path);
            // resolveDiffBefore：与当前内容相同的基线不是「更早版本」，按空基线处理。
            var before = baseline is null || baseline.Length > MaxAdhocDiffBytes ||
                         string.Equals(baseline, after, StringComparison.Ordinal)
                ? null
                : baseline;
            var entry = new ChangeEntry(path, before, after) { Source = source };
            _adhocDiffFiles ??= [];
            _adhocDiffFiles.Clear();
            _adhocDiffFiles.Add(entry);
            SetDiffFiles(_adhocDiffFiles);
            SelectedDiffFile = entry;
            DiffOpen = true;
        }
        catch (Exception ex)
        {
            AddLog($"打开 diff 失败（{path}）：{ex.Message}", "diff");
            FileViewer.Open(path);
            OpenFilesTab();
        }
    }

    /// <summary>现场 diff 的读盘上限：再大就不值得在面板里展开（改为文件视图并提示）。</summary>
    private const long MaxAdhocDiffBytes = 4L * 1024 * 1024;

    /// <summary>宿主在外部入口（文件树点击）打开文件后调用：把文件页签纳入页签条并展开侧栏。</summary>
    public void ShowFilesPane() => OpenFilesTab();

    /// <summary>切到 details 的文件页签（保持其它页签挂载）。</summary>
    private void OpenFilesTab()
    {
        ShowPaneTab(1);
        SidePaneOpen = true;
        EnsureFileTreeLoaded();
    }

    /// <summary>
    /// 文件树只在第一次可见时铺一层根目录：之后每次开文件都重扫根目录会白付一次目录枚举
    /// （大仓库里是上百次 stat）。用户显式刷新仍走 <c>FileTree.RefreshCommand</c>。
    /// </summary>
    private void EnsureFileTreeLoaded()
    {
        if (!FileTree.Loaded) FileTree.LoadRoots();
        if (FileViewer.ActiveTab is { } active) FileTree.RevealAndSelect(active.Path);
    }

    /// <summary>
    /// 把工具路径变成绝对路径：<c>file://</c> 形式的 locations 先取 LocalPath；带行号后缀（<c>:12</c> /
    /// <c>#L10</c>）的引用先交给 <see cref="FileRefParser"/> 取路径，其余相对 basePath 解析。
    /// </summary>
    private static string ResolveToolPath(string path, string basePath)
    {
        var raw = path.Trim();
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile) raw = uri.LocalPath;
        if (FileRefParser.TryParse(raw, out var reference) && reference.Path.Length > 0) raw = reference.Path;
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

    /// <summary>Diff 左栏的数据源覆盖（源代码管理打开时为该页的 git 变更集，null = agent 台账）。</summary>
    private ObservableCollection<ChangeEntry>? _diffFilesOverride;

    /// <summary>开/关 details 的文件页签（侧栏按钮 + Ctrl+Shift+E）。</summary>
    [RelayCommand]
    private void ToggleSidePane()
    {
        if (DetailsOpen && DetailsTab == 1 && FilesTabOpen)
        {
            DetailsOpen = false;
            return;
        }
        ShowPaneTab(1);
        SidePaneOpen = true;
        EnsureFileTreeLoaded();
    }

    /// <summary>C16：Ctrl+Shift+F 打开文件页签并聚焦筛选框（宿主侧负责真正 set focus）。</summary>
    public event Action? FileTreeSearchFocusRequested;

    /// <summary>
    /// 文件树点击的打开请求：宿主接过去走合并落位（<c>OpenFileIn</c>），
    /// 让树点击与工具行路径共用同一条打开链；没有订阅方时回到直接打开。
    /// </summary>
    public event Action<string>? FileOpenRequested;

    [RelayCommand]
    private void FocusFileTreeSearch()
    {
        ShowPaneTab(1);
        SidePaneOpen = true;
        EnsureFileTreeLoaded();
        FileTreeSearchFocusRequested?.Invoke();
    }

    /// <summary>开/关 details 的终端页签（Ctrl+`）：打开时聚焦当前终端页签，没有就新建一条。</summary>
    [RelayCommand]
    private void ToggleTerminal()
    {
        if (DetailsOpen && DetailsTab == 2 && HasTerminalTab)
        {
            DetailsOpen = false;
            return;
        }
        ShowPaneTab(2);
    }

    partial void OnSelectedDiffFileChanged(ChangeEntry? value)
    {
        foreach (var c in DiffFiles) c.IsSelected = ReferenceEquals(c, value);
        if (value is null)
        {
            DiffTitle = "";
            DiffLines.Clear();
            DiffHunks.Clear();
            DiffDisplayNote = "";
            OnPropertyChanged(nameof(HasDiffHunks));
            return;
        }
        FillDiffView(value);
    }

    /// <summary>
    /// 把一条变更的 diff 填进覆盖层。超过 <see cref="MaxDiffDisplayLines"/> 行时退回扁平列表并截断：
    /// 嵌套 ItemsControl 不虚拟化，几万行 TextBlock 会把窗口卡住（大 lockfile 打开 diff 即可复现）。
    /// hunk 视图因此只对中等大小的 diff 开放，hunk 操作按钮的语义不受影响。
    /// </summary>
    private void FillDiffView(ChangeEntry value)
    {
        DiffTitle = $"{value.FileName}  ({value.Folder})   +{value.Added} -{value.Removed}";
        DiffLines.Clear();
        DiffHunks.Clear();

        if (!value.DiffReady)
        {
            DiffDisplayNote = value.Note ?? "正在生成 diff…";
            OnPropertyChanged(nameof(HasDiffHunks));
            return;
        }

        var hunkLines = value.Hunks.Sum(h => h.Lines.Count);
        if (hunkLines <= MaxDiffDisplayLines)
        {
            foreach (var hunk in value.Hunks) DiffHunks.Add(hunk);
            foreach (var line in value.DiffLines) DiffLines.Add(line);
            DiffDisplayNote = "";
        }
        else
        {
            var shown = 0;
            foreach (var line in value.DiffLines)
            {
                if (shown++ >= MaxDiffDisplayLines) break;
                DiffLines.Add(line);
            }
            DiffDisplayNote = $"diff 较大：仅显示前 {MaxDiffDisplayLines} 行（共 {value.DiffLines.Count} 行）";
        }
        OnPropertyChanged(nameof(HasDiffHunks));
    }

    [RelayCommand]
    private void AcceptDiffHunk(HunkRow? hunk)
    {
        if (hunk is null) return;
        hunk.IsAccepted = true;
    }

    [RelayCommand]
    private void UnacceptDiffHunk(HunkRow? hunk)
    {
        if (hunk is null) return;
        hunk.IsAccepted = false;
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

    /// <summary>历史列表读取失败的原因（空表示正常）；面板据此在列表上方给出可读提示。</summary>
    [ObservableProperty]
    private string? _sessionLoadError;

    public bool HasSessionLoadError => !string.IsNullOrEmpty(SessionLoadError);

    partial void OnSessionLoadErrorChanged(string? value) =>
        OnPropertyChanged(nameof(HasSessionLoadError));

    /// <summary>当前工作区的置顶会话 id（R2）；持久化到 <c>~/.chatacp/pinned-sessions.json</c> 的 Cwd 分桶。</summary>
    private HashSet<string> _pinnedSessions => _state.PinnedSessions;

    private string PinsPath => Path.Combine(SharedConfig.Home, "pinned-sessions.json");

    /// <summary>按工作区加载置顶：每块工作区一份内存集合，切过去不会沿用上一块的标记。</summary>
    private static void LoadPins(WorkspaceState state)
    {
        state.PinnedSessions.Clear();
        try
        {
            var path = Path.Combine(SharedConfig.Home, "pinned-sessions.json");
            if (!File.Exists(path)) return;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return;
            if (root[state.Cwd] is JsonArray list)
                foreach (var node in list)
                    if (node is JsonValue v && v.TryGetValue<string>(out var id)) state.PinnedSessions.Add(id);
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
            foreach (var id in _state.PinnedSessions) list.AddValue(id);
            root[_state.Cwd] = list;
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
        LoadSessionCommand.NotifyCanExecuteChanged();
        ResumeSessionCommand.NotifyCanExecuteChanged();
        ToggleHistoryCommand.NotifyCanExecuteChanged();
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

    partial void OnSessionFilterChanged(string value)
    {
        ApplySessionFilter();
        if (SearchAllWorkspaces) QueueCrossWorkspaceSearch();
    }

    // ── 跨工作区搜索（P2）：会话历史浮层里可选，扫其它已注册工作区的磁盘摘要 ──

    /// <summary>是否同时搜索其它工作区（只读磁盘摘要，不启动它们的运行时）。</summary>
    [ObservableProperty]
    private bool _searchAllWorkspaces;

    public ObservableCollection<CrossWorkspaceHit> CrossWorkspaceHits { get; } = [];

    public bool HasCrossWorkspaceHits => CrossWorkspaceHits.Count > 0;

    /// <summary>跨工作区打开会话：宿主先切工作区，再按 sessionId 载入。</summary>
    public event Action<string, string>? CrossWorkspaceSessionRequested;

    private CancellationTokenSource? _crossSearchCts;

    partial void OnSearchAllWorkspacesChanged(bool value) => QueueCrossWorkspaceSearch();

    [RelayCommand]
    private void OpenCrossWorkspaceHit(CrossWorkspaceHit? hit)
    {
        if (hit is null) return;
        HistoryOpen = false;
        CrossWorkspaceSessionRequested?.Invoke(hit.WorkspacePath, hit.SessionId);
    }

    /// <summary>按 sessionId 打开一条历史会话（跨工作区搜索的交接入口）。</summary>
    public Task OpenSessionByIdAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return Task.CompletedTask;
        // 同一会话已经打开（或正在载入）时只切视图：再建一个运行时等于同一条历史重放多遍。
        if (RuntimeWithSession(sessionId) is { } existing)
        {
            ActivateSession(existing);
            return Task.CompletedTask;
        }
        // 本工作区已有活着的 agent 时复用连接：同一个进程 session/load，不额外起进程。
        // 只有切换到「空工作区」再打开历史时才需要新建运行时来承载 session/load。
        if (_activeSession is { } live && live.Session.IsAlive)
        {
            return LoadIntoAgentAsync(live, sessionId, null, replay: true);
        }

        if (!_loadingSessions.Add(sessionId)) return Task.CompletedTask;
        return OpenLoadedAsync(sessionId);

        async Task OpenLoadedAsync(string id)
        {
            try
            {
                await CreateSessionAsync(id, null).ConfigureAwait(false);
            }
            finally
            {
                _loadingSessions.Remove(id);
            }
        }
    }

    private async void QueueCrossWorkspaceSearch()
    {
        _crossSearchCts?.Cancel();
        var needle = (SessionFilter ?? "").Trim();
        if (!SearchAllWorkspaces || needle.Length < 2)
        {
            CrossWorkspaceHits.Clear();
            OnPropertyChanged(nameof(HasCrossWorkspaceHits));
            return;
        }

        var cts = new CancellationTokenSource();
        _crossSearchCts = cts;
        var own = Cwd;
        var workspaces = WorkspaceLauncher.List()
            .Where(w => Directory.Exists(w.Path))
            .Where(w => !string.Equals(w.Path, own, StringComparison.OrdinalIgnoreCase))
            .Take(8)
            .Select(w => (w.Path, Name: WorkspaceLauncher.DisplayName(w.Path)))
            .ToArray();
        if (workspaces.Length == 0)
        {
            CrossWorkspaceHits.Clear();
            OnPropertyChanged(nameof(HasCrossWorkspaceHits));
            return;
        }

        List<CrossWorkspaceHit> hits;
        try
        {
            hits = await Task.Run(() => SearchAcrossWorkspaces(workspaces, needle, cts.Token), cts.Token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }
        if (cts.IsCancellationRequested) return;
        CrossWorkspaceHits.Clear();
        foreach (var hit in hits) CrossWorkspaceHits.Add(hit);
        OnPropertyChanged(nameof(HasCrossWorkspaceHits));
    }

    private static List<CrossWorkspaceHit> SearchAcrossWorkspaces(
        (string Path, string Name)[] workspaces, string needle, CancellationToken ct)
    {
        var hits = new List<CrossWorkspaceHit>();
        foreach (var (path, name) in workspaces)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // 每个工作区只看第一页（100 条），避免为搜索把整盘摘要扫一遍。
                foreach (var s in GrokSessionDisk.ListSessions(path, null).Sessions)
                {
                    var title = string.IsNullOrWhiteSpace(s.Title) ? "(未命名会话)" : s.Title!;
                    if (title.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0 &&
                        s.SessionId.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }
                    hits.Add(new CrossWorkspaceHit(path, name, s.SessionId, title,
                        Short(s.UpdatedAt ?? s.CreatedAt)));
                    if (hits.Count >= 30) return hits;
                }
            }
            catch
            {
                // 单个工作区读不了（权限 / 目录被删）不影响其它工作区。
            }
        }
        return hits;
    }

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

    private Task RefreshSessionsAsync(WorkspaceState? workspace = null)
    {
        return LoadSessionPageAsync(workspace ?? _state, cursor: null, append: false);
    }

    /// <summary>
    /// 读一页历史。分页缓存、游标与加载态都挂在发起方工作区上，回包只写它自己；
    /// 慢回包按代次丢弃，后发起的刷新不会被旧结果覆盖。
    /// </summary>
    private Task LoadSessionPageAsync(WorkspaceState workspace, string? cursor, bool append)
    {
        if (workspace.SessionsLoading) return Task.CompletedTask;
        workspace.SessionsLoading = true;
        var seq = ++workspace.SessionPageSeq;
        var scopeIds = HistoryWorkerId is { } workerId ? WorkerSessionIds(workerId) : null;
        var pinned = new HashSet<string>(workspace.PinnedSessions, StringComparer.Ordinal);
        var agentName = workspace.SelectedAgent?.DisplayName;
        var cwd = workspace.Cwd;
        return Task.Run(() =>
        {
            List<SessionListItem> items = [];
            string? next = null;
            string? error = null;
            try
            {
                var result = GrokSessionDisk.ListSessions(cwd, cursor);
                next = result.NextCursor;
                items = result.Sessions
                    .Where(s => scopeIds is null || scopeIds.Contains(s.SessionId))
                    .Select(s => new SessionListItem(
                        s.SessionId,
                        string.IsNullOrWhiteSpace(s.Title) ? "(未命名会话)" : s.Title!,
                        Short(s.UpdatedAt ?? s.CreatedAt),
                        s.NumMessages,
                        s.ModelId,
                        agentName) { IsPinned = pinned.Contains(s.SessionId) })
                    .OrderByDescending(i => i.IsPinned)
                    .ToList();
            }
            catch (Exception ex)
            {
                // 磁盘不可读 / 目录被删：保留旧页，把原因暴露到面板上方而不是静默空列表。
                error = ex.Message;
            }

            Post(() =>
            {
                try
                {
                    // 工作区已发起更新的一代：旧回包只结束它自己的加载态，不动缓存与可见列表。
                    if (seq != workspace.SessionPageSeq) return;
                    if (error is null)
                    {
                        if (!append) workspace.SessionPage.Clear();
                        workspace.SessionPage.AddRange(items);
                        workspace.SessionCursor = next;
                        workspace.HasMoreSessions = next is not null;
                    }
                    workspace.SessionLoadError = error;
                    if (!ReferenceEquals(workspace, _state)) return;
                    // 不在当前工作区：缓存已更新，切过去时 ApplyWorkspaceState 会重投影可见列表。
                    HasMoreSessions = workspace.HasMoreSessions;
                    SessionLoadError = error;
                    ApplySessionFilter();
                }
                finally
                {
                    // 无论读取成败都要结束加载态，否则列表会永远停在「加载中」。
                    workspace.SessionsLoading = false;
                }
            });
        });
    }
    [RelayCommand]
    private Task LoadMoreSessionsAsync() =>
        _state.HasMoreSessions ? LoadSessionPageAsync(_state, _state.SessionCursor, append: true) : Task.CompletedTask;

    /// <summary>会话历史默认过滤的阈值，与 ChatACP <c>historyList.tsx</c> 的 <c>numMessages &gt;= 5</c> 同源。</summary>
    private const int MinHistoryMessages = 5;

    private void ApplySessionFilter()
    {
        var needle = (SessionFilter ?? "").Trim();
        var active = HistoryActiveSessionId();
        var scopeIds = HistoryWorkerId is { } workerId ? WorkerSessionIds(workerId) : null;
        var page = _state.SessionPage;
        var pinned = _state.PinnedSessions;
        Sessions.Clear();
        foreach (var item in page.OrderByDescending(i => i.IsPinned))
        {
            if (scopeIds is not null && !scopeIds.Contains(item.SessionId)) continue;
            // ChatACP 的默认过滤：磁盘没记消息数（null）视为可见，显式少于 5 条的会话不进列表。
            if (item.Messages is int messages && messages < MinHistoryMessages) continue;
            item.IsPinned = pinned.Contains(item.SessionId);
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
        new("Enter", "发送消息（Shift+Enter 换行）"),
        new("Ctrl+K", "命令面板"),
        new("Ctrl+P", "快速打开文件（最近 / agent 读写优先）"),
        new("Ctrl+H", "会话历史"),
        new("Ctrl+N", "新建会话"),
        new("Ctrl+B", "折叠 / 展开左侧栏"),
        new("Ctrl+Shift+E", "文件面板（资源管理器 + 查看器）"),
        new("E / Shift+E", "折叠当前行 / 全部折叠"),
        new("l / h", "展开 / 收起当前行"),
        new("Ctrl+E", "展开 / 收起全部思考（会话级粘性）"),
        new("Ctrl+Shift+H", "显示 / 隐藏思考过程"),
        new("r", "助手正文原始 Markdown"),
        new("Ctrl+1..9", "切换打开的会话"),
        new("Ctrl+Shift+[ / ]", "切换工作区"),
        new("Ctrl+Alt+B", "折叠 / 展开右侧栏"),
        new("Ctrl+W", "工作台面板"),
        new("Ctrl+I", "Inspector 报文检查器"),
        new("Ctrl+`", "终端面板"),
        new("Ctrl+,", "设置"),
        new("Ctrl+/", "快捷键一览"),
        new("Ctrl+F", "文件内查找（文件查看器）"),
        new("Ctrl+Shift+F", "文件树搜索"),
        new("Esc", "关闭浮层 / 右侧栏当前页签"),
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

    [RelayCommand(CanExecute = nameof(CanLoadSession))]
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

        if (RuntimeWithSession(item.SessionId) is { } existing)
        {
            HistoryOpen = false;
            ActivateSession(existing);
            return;
        }

        // session/load 只能发给已建立的连接：本工作区没有在跑的 agent 就载不进来。入口此时是灰的
        //（CanOpenHistory / CanLoadSession）；这里再兜一次，覆盖快捷键 / 代码调用。
        var runtime = _activeSession;
        if (runtime is null || !runtime.Session.IsAlive)
        {
            HistoryOpen = false;
            ShowToast("当前工作区没有运行中的 agent，无法载入会话");
            return;
        }

        HistoryOpen = false;
        // 复用当前 agent 连接：在同一个进程上发 session/load 换掉这条连接的当前会话，
        // 不再为一条历史新起 agent（旧实现走 CreateSessionAsync，每点一次都多一个进程）。
        // 载入在飞时 LoadingSessionId 会让 RuntimeWithSession 命中，重复点击只切视图。
        await LoadIntoAgentAsync(runtime, item.SessionId, item.Title, replay: true).ConfigureAwait(false);
    }

    /// <summary>正在载入（session/load 在飞）的会话 id，防止同一历史条目被重复点开。</summary>
    private readonly HashSet<string> _loadingSessions = new(StringComparer.Ordinal);

    /// <summary>
    /// 回放进度浮条：session/load 期间整段历史由 agent 逐条推回，会话流几十秒是空的，
    /// 一条不会变的「正在载入」提示会被当成卡死。浮条每秒刷新条数与秒数，让「还在动」可见。
    /// </summary>
    [ObservableProperty]
    private bool _replayActive;

    // 回放期渲染窗口冻结、会话流是空的：空态要跟着回放开关收起，避免「开始对话」叠在进度浮条上。
    partial void OnReplayActiveChanged(bool value) => OnPropertyChanged(nameof(IsTranscriptEmpty));

    [ObservableProperty]
    private string _replayText = "";

    private readonly DispatcherTimer _replayTicker;

    /// <summary>回放浮条：有回放会话时每秒重算；条数为 0 也走秒数，避免「看着像卡死」。</summary>
    private void UpdateReplayBanner()
    {
        var target = _activeSession;
        if (target is null || !target.Replaying)
        {
            ReplayActive = false;
            _replayTicker.Stop();
            return;
        }

        var seconds = Math.Max(0, (int)(DateTimeOffset.UtcNow - target.ReplayStartedAt).TotalSeconds);
        var count = target.ReplayCount > 0 ? $"已接收 {target.ReplayCount:N0} 条 · " : "";
        ReplayActive = true;
        ReplayText = $"{target.ReplayLabel}… {count}{seconds}s";
        if (!_replayTicker.IsEnabled) _replayTicker.Start();
    }

    /// <summary>按 ACP sessionId 找已打开的会话（历史列表去重用）。</summary>
    /// <summary>按 agent 侧 sessionId 找运行时；`session/load` 在飞的会话靠 <see cref="SessionRuntime.LoadingSessionId"/> 命中。</summary>
    private SessionRuntime? RuntimeWithSession(string sessionId)
        => string.IsNullOrEmpty(sessionId)
            ? null
            : _sessionRuntimes.FirstOrDefault(r =>
                string.Equals(r.SessionId, sessionId, StringComparison.Ordinal) ||
                string.Equals(r.LoadingSessionId, sessionId, StringComparison.Ordinal));

    /// <summary>
    /// 免重放续会：与 <see cref="LoadSessionAsync"/> 同样装上下文，但丢掉回放行，续会后会话流为空。
    /// 对齐 ChatACP 历史列表的 resume 行内动作。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanLoadSession))]
    private async Task ResumeSessionAsync(SessionListItem? item)
    {
        if (item is null) return;
        // worker 作用域的续会仍走 worker 标签页（其历史本就不进主会话流）。
        if (HistoryWorkerId is not null)
        {
            await LoadSessionAsync(item).ConfigureAwait(false);
            return;
        }
        // 与载入同一条门槛：session/load 只能发给已建立的连接。
        if (_activeSession is not { } runtime || !runtime.Session.IsAlive)
        {
            HistoryOpen = false;
            ShowToast("当前工作区没有运行中的 agent，无法续接会话");
            return;
        }
        HistoryOpen = false;
        await LoadIntoAgentAsync(runtime, item.SessionId, item.Title, replay: false).ConfigureAwait(false);
    }

    /// <summary>当前工作区是否有在跑的 agent：主会话的 session/load 只作用于已建立的连接。</summary>
    [ObservableProperty]
    private bool _hasLiveAgent;

    /// <summary>历史条目的「载入」能否点：worker 作用域挂回 worker 进程，主会话要求本工作区有 agent。</summary>
    private bool CanLoadSession() => HistoryWorkerId is not null || HasLiveAgent;

    /// <summary>按 agent 进程存活性刷新载入入口（建会话 / 进程退出 / 关会话都要过一遍）。</summary>
    private void RefreshAgentAvailability()
    {
        var live = _sessionRuntimes.Any(r => r.Session.IsAlive);
        if (live == HasLiveAgent) return;
        HasLiveAgent = live;
        LoadSessionCommand.NotifyCanExecuteChanged();
        ResumeSessionCommand.NotifyCanExecuteChanged();
        ToggleHistoryCommand.NotifyCanExecuteChanged();
        if (!live && HistoryWorkerId is null) HistoryOpen = false;
    }

    /// <summary>在已启动的连接上换会话：清空会话流与重放收尾编排归 <see cref="SessionController.LoadAsync"/>。</summary>
    private Task LoadIntoAgentAsync(SessionRuntime runtime, string sessionId, string? title, bool replay)
        => runtime.Controller.LoadAsync(sessionId, title ?? "", replay);
    // ───────────────────────────── 导出 ─────────────────────────────

    private async Task ExportAsync()
    {
        // 导出落到当前工作区的 .vscode/exports，不再写 ~/.chatacp/exports。
        var dir = Path.Combine(Cwd, ".vscode", "exports");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"coax-{DateTime.Now:yyyyMMdd-HHmmss}.md");

        var sb = new StringBuilder();
        // 头部字段与 ChatACP buildSessionExportMarkdown 同构（agent / session_id / title / exportedAt）；
        // 会话流部分由 AppendTranscriptMarkdown 冻结成同一套标记。
        sb.Append("# Coax session export\n\n");
        sb.Append("- agent: ").Append(AgentText).Append('\n');
        if (SessionText.Length > 0) sb.Append("- session_id: ").Append(SessionText).Append('\n');
        if (ActiveSessionTitle.Length > 0) sb.Append("- title: ").Append(ActiveSessionTitle).Append('\n');
        sb.Append("- exportedAt: ").Append(DateTimeOffset.UtcNow.ToString("O")).Append("\n\n");

        AppendTranscriptMarkdown(sb, Rows);

        await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
        Post(() => AddAction("已导出 " + path, "export", "已导出 " + Path.GetFileName(path)));
    }

    /// <summary>
    /// 会话流 → Markdown，版面冻结成与 ChatACP <c>shared/sessionExportMarkdown.ts</c> 相同的形状：
    /// <c>## 👤 user</c> / <c>## 🤖 assistant</c> / <c>&gt; 💭 thought:</c> / <c>- 🔧 [status]</c> /
    /// <c>### 📋 plan</c> / <c>&gt; ⚠️ error:</c>。工具行只留标签与状态（与基准 golden 一致）。
    /// </summary>
    private static void AppendTranscriptMarkdown(StringBuilder sb, IEnumerable<TranscriptRow> rows)
    {
        foreach (var row in rows)
        {
            switch (row)
            {
                case UserRow u:
                    sb.Append("## 👤 user\n\n").Append(u.Text).Append("\n\n");
                    break;
                case AssistantRow a:
                    sb.Append("## 🤖 assistant\n\n").Append(a.Text).Append("\n\n");
                    break;
                case ThoughtRow t:
                    var first = t.Text.Length == 0 ? "" : t.Text.Split('\n')[0];
                    sb.Append("> 💭 thought: ").Append(first).Append("\n\n");
                    break;
                case ToolRow tool:
                    sb.Append("- 🔧 [").Append(StatusSlug(tool.Status)).Append("] ")
                      .Append(ToolLabel(tool)).Append('\n');
                    break;
                case PlanRow plan:
                    sb.Append("\n### 📋 plan\n\n");
                    foreach (var entry in plan.Entries)
                    {
                        sb.Append("- [").Append(entry.IsDone ? 'x' : ' ').Append("] ")
                          .Append(entry.Content).Append('\n');
                    }
                    sb.Append('\n');
                    break;
                case ErrorRow e:
                    sb.Append("> ⚠️ error: ").Append(e.Text).Append("\n\n");
                    break;
                case SystemRow s:
                    sb.Append("> ⚠️ error: ").Append(s.Text).Append("\n\n");
                    break;
            }
        }
    }

    /// <summary>工具状态归一成基准的短词（ok / run / error / pending）。</summary>
    private static string StatusSlug(string? status) => status?.ToLowerInvariant() switch
    {
        "completed" or "complete" or "success" or "ok" => "ok",
        "failed" or "error" => "error",
        "pending" or "waiting" => "pending",
        _ => "run",
    };

    /// <summary>工具行标签：标题里已经带路径时不重复拼（对齐 ChatACP 的 <c>Edit src/x.ts</c>）。</summary>
    private static string ToolLabel(ToolRow tool)
    {
        if (string.IsNullOrWhiteSpace(tool.Path)) return tool.Title;
        return tool.Title.Contains(tool.Path, StringComparison.Ordinal)
            ? tool.Title
            : tool.Title + " " + tool.Path;
    }


    // ───────────────────────────── 主题包 ─────────────────────────────
    // 主题解析 / 壁纸解码都在 ShellTheme（进程级一份）；这里只保留配置写回与命令。

    private void LoadThemePacks() => Theme.ReloadPacks();

    /// <summary>应用主题：全进程一份，切工作区命中已应用状态时什么都不做（§九 X3）。</summary>
    public void ApplyThemeByName(string? name, bool force = false, bool announce = false) =>
        Theme.Apply(name, force, announce ? message => AddAction(message, "theme", "主题包已应用") : null);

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
        // 用户明确选包：同名也要重读一次（磁盘上的包可能刚被替换）。
        ApplyThemeByName(pack.Id, force: true, announce: true);
    }

    [RelayCommand]
    private void ToggleThemeMenu() => ThemeMenuOpen = !ThemeMenuOpen;

    /// <summary>宿主侧文件选择器：主题包 zip。</summary>
    public Func<Task<string?>>? ThemeZipPicker { get; set; }

    /// <summary>宿主侧目录选择器：未打包的主题包目录。</summary>
    public Func<Task<string?>>? ThemeFolderPicker { get; set; }

    [RelayCommand]
    private Task ImportThemePackAsync() => ImportThemeAsync(zip: true);

    [RelayCommand]
    private Task ImportThemeFolderAsync() => ImportThemeAsync(zip: false);

    private async Task ImportThemeAsync(bool zip)
    {
        var picker = zip ? ThemeZipPicker : ThemeFolderPicker;
        if (picker is null) return;
        try
        {
            var path = await picker().ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(path)) return;
            var pack = ThemePackService.Import(path);
            LoadThemePacks();
            ApplyThemeByName(pack.Id, force: true, announce: true);
            AddAction("已导入主题包：" + pack.Name, "theme", "主题包已导入：" + pack.Name);
        }
        catch (Exception ex)
        {
            AddLog("导入主题包失败：" + ex.Message, "theme");
            AddAction("导入主题包失败", "theme", "导入失败：" + ex.Message);
        }
    }

    // ───────────────────────── agent 配置编辑器（agents.json）─────────────────────────

    public ObservableCollection<AgentConfigRow> AgentConfigs { get; } = [];

    [ObservableProperty]
    private bool _agentConfigOpen;

    partial void OnAgentConfigOpenChanged(bool value) => NotifyOverlayState();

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
        OnPropertyChanged(nameof(AgentConfigSummary));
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
    /// <summary>默认全局字体：霞鹜文楷（本机族名 LXGW WenKai），缺字回退 Cascadia Mono。</summary>
    private const string DefaultUiFont = CoaxFonts.DefaultUiFont;

    /// <summary>旧默认值；旧配置里存的是它时按「未选过」处理，跟随新默认。</summary>
    private const string LegacyDefaultUiFont = CoaxFonts.LegacyDefaultUiFont;

    public ObservableCollection<string> FontOptions { get; } = new()
    {
        DefaultUiFont,
        "LXGW WenKai",
        "Cascadia Mono",
        "Segoe UI",
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "Cascadia Code,Segoe UI,sans-serif",
    };

    [ObservableProperty]
    private string _uiFont = DefaultUiFont;

    [ObservableProperty]
    private double _chatFontSize = 13;

    [ObservableProperty]
    private double _inputFontSize = 13;

    [ObservableProperty]
    private double _chromeFontSize = 12;

    [ObservableProperty]
    private double _monoFontSize = 12;

    /// <summary>思考正文（spine 思考行的展开体）字号，独立于会话正文。</summary>
    [ObservableProperty]
    private double _thoughtFontSize = 12;

    partial void OnUiFontChanged(string value) => QueueApplyFonts();
    partial void OnChatFontSizeChanged(double value) => QueueApplyFonts();
    partial void OnInputFontSizeChanged(double value) => QueueApplyFonts();
    partial void OnChromeFontSizeChanged(double value) => QueueApplyFonts();
    partial void OnMonoFontSizeChanged(double value) => QueueApplyFonts();
    partial void OnThoughtFontSizeChanged(double value) => QueueApplyFonts();

    private bool _applyFontsQueued;

    /// <summary>
    /// 主题 / 字号档位一次会连写六个属性（字体族 + 五个字号）。每个回调都直接 ApplyFonts
    /// 会把同一份约 20 条应用级资源写六遍，每次写入都通知所有 DynamicResource 消费者重新解析。
    /// 这里合并到下一拍只应用一次；用户感知仍是同一帧生效。
    /// </summary>
    private void QueueApplyFonts()
    {
        if (_applyFontsQueued) return;
        _applyFontsQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _applyFontsQueued = false;
            ApplyFonts();
        }, DispatcherPriority.Background);
    }

    // ───────────────────────────── 日志级别（对齐 chatacp.logLevel） ─────────────────────────────

    /// <summary>级别从低到高；配置的级别之外的行不再进运行日志（报文通道不在此过滤）。</summary>
    public static readonly string[] LogLevelOrder = ["error", "warn", "info", "debug", "trace"];

    private string _logLevel = "info";

    /// <summary>运行日志过滤级别；写回 agents.json 的 <c>log.level</c>。</summary>
    public string LogLevel
    {
        get => _logLevel;
        set
        {
            var normalized = LogLevelOrder.Contains(value) ? value : "info";
            if (_logLevel == normalized) return;
            _logLevel = normalized;
            OnPropertyChanged();
            _agentsConfig.Set(JsonValue.Create(normalized), "log", "level");
            try { _agentsConfig.Save(); } catch (Exception) { /* 只读配置目录时保持内存态 */ }
        }
    }

    private void LoadLogLevel()
    {
        var level = _agentsConfig.GetString("log", "level") ?? _agentsConfig.GetString("logLevel");
        if (!string.IsNullOrWhiteSpace(level) && LogLevelOrder.Contains(level.ToLowerInvariant()))
            _logLevel = level.ToLowerInvariant();
    }

    /// <summary>类别 → 级别：报文/更新是 trace，视图类 debug，权限与 vendor 告警是 warn。</summary>
    private static string LevelOfCategory(string category) => category switch
    {
        "wire" or "update" or "traffic" => "trace",
        "ui" or "view" or "shot" or "layout" => "debug",
        "vendor" or "permission" or "error" => "warn",
        _ => "info",
    };

    private bool LogVisible(string category)
        => Array.IndexOf(LogLevelOrder, LevelOfCategory(category)) <= Array.IndexOf(LogLevelOrder, _logLevel);

    /// <summary>启动时读回字体设置（缺省与 XAML 内的默认值一致）。</summary>
    private void LoadFonts()
    {
        var configuredFont = _agentsConfig.GetString("ui", "fontFamily");
        // 旧版本把默认值一并写回了配置；这一档按「没选过」处理，否则新默认对老配置不生效。
        UiFont = string.IsNullOrWhiteSpace(configuredFont) || configuredFont == LegacyDefaultUiFont
            ? DefaultUiFont
            : configuredFont;
        ChatFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "chatFontSize") ?? 13, 9, 28);
        InputFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "inputFontSize") ?? 13, 9, 28);
        ChromeFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "chromeFontSize") ?? 12, 9, 28);
        MonoFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "monoFontSize") ?? 12, 9, 28);
        ThoughtFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "thoughtFontSize") ?? 12, 9, 28);
        // 属性值与默认相同时不会触发 OnChanged，这里补一次：系统文字缩放（G6）必须在首帧生效。
        ApplyFonts();
    }

    /// <summary>把字体设置写进 Application.Resources（DynamicResource 引用即时生效）。</summary>
    public void ApplyFonts()
    {
        if (Application.Current is not { } app) return;
        CoaxFonts.Apply(app, new CoaxFonts.Spec(UiFont, ChatFontSize, InputFontSize,
            ChromeFontSize, MonoFontSize, ThoughtFontSize));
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
        _agentsConfig.Set(JsonValue.Create(ThoughtFontSize), "ui", "thoughtFontSize");
        _agentsConfig.Save();
        AddAction("字体已应用并写回 agents.json（ui 段）", "setting", "字体设置已保存");
    }

    // ── 终端外观 / 行为（R2/R5）：coax-terminal.json，与 agents.json 解耦 ──

    [ObservableProperty]
    private string _terminalFontFamily = TerminalSettings.FontFamily;

    /// <summary>0 = 跟随「代码与终端」字号（CoaxFsMono）。</summary>
    [ObservableProperty]
    private double _terminalFontSize = TerminalSettings.FontSize;

    [ObservableProperty]
    private double _terminalLineHeight = TerminalSettings.LineHeight;

    [ObservableProperty]
    private bool _terminalMinContrast = TerminalSettings.MinContrast;

    [ObservableProperty]
    private bool _terminalCloseConfirm = TerminalSettings.CloseConfirm;

    [ObservableProperty]
    private bool _terminalIgnoreBracketedPaste = TerminalSettings.IgnoreBracketedPasteMode;

    [ObservableProperty]
    private bool _terminalPasteWarning = TerminalSettings.PasteWarning;

    [ObservableProperty]
    private double _terminalBellDuration = TerminalSettings.BellDuration;

    [ObservableProperty]
    private string _terminalRightClickBehavior = TerminalSettings.RightClickBehavior;

    [ObservableProperty]
    private string _terminalCursorStyle = TerminalSettings.CursorStyle;

    [ObservableProperty]
    private bool _terminalCursorBlink = TerminalSettings.CursorBlink;

    // 设置页「可见即生效」（§6.6）：改控件上的值就推给终端面板，点「应用」才写回文件。
    partial void OnTerminalFontFamilyChanged(string value) => PreviewTerminalSettings();
    partial void OnTerminalFontSizeChanged(double value) => PreviewTerminalSettings();
    partial void OnTerminalLineHeightChanged(double value) => PreviewTerminalSettings();
    partial void OnTerminalMinContrastChanged(bool value) => PreviewTerminalSettings();
    partial void OnTerminalCloseConfirmChanged(bool value) => PreviewTerminalSettings();
    partial void OnTerminalIgnoreBracketedPasteChanged(bool value) => PreviewTerminalSettings();
    partial void OnTerminalPasteWarningChanged(bool value) => PreviewTerminalSettings();
    partial void OnTerminalBellDurationChanged(double value) => PreviewTerminalSettings();
    partial void OnTerminalRightClickBehaviorChanged(string value) => PreviewTerminalSettings();
    partial void OnTerminalCursorStyleChanged(string value) => PreviewTerminalSettings();
    partial void OnTerminalCursorBlinkChanged(bool value) => PreviewTerminalSettings();

    private void PreviewTerminalSettings() =>
        TerminalSettings.Preview(TerminalFontFamily, TerminalFontSize, TerminalLineHeight,
            TerminalMinContrast, TerminalCloseConfirm, TerminalIgnoreBracketedPaste,
            TerminalPasteWarning, TerminalBellDuration, TerminalRightClickBehavior,
            TerminalCursorStyle, TerminalCursorBlink);

    public IReadOnlyList<string> CursorStyleOptions { get; } =
        ["auto", "block", "block-outline", "underline", "underline-outline", "bar", "bar-outline"];

    public IReadOnlyList<string> RightClickOptions { get; } = ["default", "copyPaste", "paste", "selectWord", "nothing"];

    /// <summary>当前工作区信任状态（R5）；受限模式下不执行工作区来源的启动脚本。</summary>
    public string TerminalWorkspaceTrustText => TerminalSettings.IsWorkspaceTrusted(Cwd)
        ? "工作区已信任"
        : "工作区受限（不执行工作区来源脚本）";

    public string TerminalSettingsSummary => TerminalSettings.Summary;

    public string TerminalProfileSummary =>
        $"{ProfileCatalog.All.Count} 个 profile（默认 {ProfileCatalog.Default?.Name ?? "默认"}）";

    [RelayCommand]
    private void ApplyTerminalAppearance()
    {
        TerminalSettings.Apply(TerminalFontFamily, TerminalFontSize, TerminalLineHeight,
            TerminalMinContrast, TerminalCloseConfirm, TerminalSettings.DefaultProfileId,
            TerminalIgnoreBracketedPaste, TerminalPasteWarning, TerminalBellDuration,
            TerminalRightClickBehavior, TerminalCursorStyle, TerminalCursorBlink,
            // 宽度表三项已从界面移除（§11-4）：控件没有对应 API，写回时保留配置文件里的现值。
            TerminalSettings.AmbiguousIsWide, TerminalSettings.UnicodeVersion,
            TerminalSettings.RescaleOverlappingGlyphs);
        OnPropertyChanged(nameof(TerminalSettingsSummary));
        OnPropertyChanged(nameof(TerminalProfileSummary));
        OnPropertyChanged(nameof(DefaultTerminalProfileName));
        AddAction("终端设置已写回 coax-terminal.json（外观 / 行为 / 光标）", "setting",
            "终端设置已保存");
    }

    /// <summary>信任当前工作区（R5）：写入 trustedWorkspaces 后，受限模式放开工作区脚本。</summary>
    [RelayCommand]
    private void TrustCurrentWorkspace()
    {
        TerminalSettings.TrustWorkspace(Cwd);
        OnPropertyChanged(nameof(TerminalWorkspaceTrustText));
        AddAction("已信任当前工作区", "setting", "工作区已信任");
    }

    /// <summary>profile 列表变化后刷新设置页摘要（探测在首次访问时执行）。</summary>
    public void RefreshTerminalProfiles()
    {
        OnPropertyChanged(nameof(TerminalProfileSummary));
        OnPropertyChanged(nameof(DefaultTerminalProfileName));
        OnPropertyChanged(nameof(TerminalProfileChoices));
    }

    /// <summary>设置页顶部开关行的「当前值」文案：状态在按钮旁边直接可读，不必滚到事实表。</summary>
    public string ApprovalModeText => ApprovalAskMode ? "每次询问" : "自动批准（--always-approve）";

    public string WriteGuardText => WriteGuardEnabled ? "开启（stale-write 拒绝）" : "关闭";

    /// <summary>界面动效（G5）：跟随系统「显示动画」；关掉后过渡落终态，装饰循环动效不再启动。</summary>
    [ObservableProperty]
    private bool _motionEnabled = MotionPolicy.Enabled;

    public string MotionText => MotionPolicy.SystemAllows
        ? (MotionEnabled ? "开（跟随系统）" : "关")
        : "关（系统已关闭动画）";

    /// <summary>给窗口的 noMotion 类：样式层据此取消过渡。</summary>
    public bool MotionOff => !MotionEnabled;

    partial void OnMotionEnabledChanged(bool value)
    {
        MotionPolicy.UserOverride = value;
        OnPropertyChanged(nameof(MotionText));
        OnPropertyChanged(nameof(MotionOff));
    }

    [RelayCommand]
    private void ToggleMotion() => MotionEnabled = !MotionEnabled;

    public string AutoContinueText
    {
        get
        {
            if (!AutoContinueEnabled) return "关";
            var max = _autoContinueConfig.GetInt("maxConsecutive");
            var prompt = _autoContinueConfig.GetString("prompt");
            return $"开 · maxConsecutive={max?.ToString() ?? "-"} · prompt={prompt ?? "-"}";
        }
    }

    public string ImageWeightText => Theme.ImageWeightText;

    public string AgentConfigSummary =>
        AgentConfigs.Count == 0 ? "未配置自定义 agent" : $"{AgentConfigs.Count} 个自定义 agent";

    partial void OnApprovalAskModeChanged(bool value) => OnPropertyChanged(nameof(ApprovalModeText));

    partial void OnWriteGuardEnabledChanged(bool value) => OnPropertyChanged(nameof(WriteGuardText));

    partial void OnAutoContinueEnabledChanged(bool value) => OnPropertyChanged(nameof(AutoContinueText));

    /// <summary>
    /// 读 auto-continue 的开关状态（内存里的配置对象，不碰磁盘）。
    /// 开关行自己显示当前值，所以点击「切换」只需要更新文本，不必重建整张事实表。
    /// </summary>
    private void LoadAutoContinue()
    {
        AutoContinueEnabled = _autoContinueConfig.GetBool("enabled") ?? false;
    }

    /// <summary>
    /// 设置页的只读事实表。构建包含读取 agents.json、扫描主题包目录（逐个解析 theme.json）与
    /// 桥清单，属于打开面板的一次性工作；点击「切换」不重建（2026-11-19 反馈里的卡顿来源）。
    /// </summary>
    private void RefreshSettingsFacts()
    {
        SettingsFacts.Clear();
        // 批准档位 / 写守卫 / auto-continue / primary 创建锁的当前值由设置页顶部的
        // 开关行直接显示（ApprovalModeText 等），这里不再重复列一遍。
        SettingsFacts.Add(new ToolSection("EOL/BOM", "setting", "保真（复用 Core WritePipeline）"));
        SettingsFacts.Add(new ToolSection("配置共用", "setting", _agentsConfig.FilePath));
        var vpnEnabled = _agentsConfig.GetBool("vpn", "enabled");
        SettingsFacts.Add(new ToolSection("VPN（vpn.enabled）", "setting", vpnEnabled is null ? "未配置" : vpnEnabled.Value ? "开" : "关"));
        var maxWorkers = _agentsConfig.GetInt("workers", "maxWorkers");
        SettingsFacts.Add(new ToolSection("workers.maxWorkers", "setting", maxWorkers?.ToString() ?? "未配置"));
        SettingsFacts.Add(new ToolSection("会话进程（客户端级）", "setting", ProcessBudget.Shared.Describe()));
        var inject = _agentsConfig.GetBool("workers", "injectMcpToPrimary");
        SettingsFacts.Add(new ToolSection("workers.injectMcpToPrimary", "setting", inject?.ToString() ?? "未配置"));
        SettingsFacts.Add(new ToolSection("wci.llm", "setting",
            _agentsConfig.GetString("wci", "llm", "modelId") is { } model
                ? $"modelId={model}（apiKey 不外显）"
                : "未配置"));
        SettingsFacts.Add(new ToolSection("主题包目录", "setting", ThemePackService.PacksRoot));
        SettingsFacts.Add(new ToolSection("主题包数量", "setting", ThemePackService.List().Count.ToString()));
        // 桥可能还没起（空工作区没 agent）：报「未启动」与默认清单路径，不为了设置页一行文案去建运行时。
        var bridge = _state.Runtime?.Bridge;
        SettingsFacts.Add(new ToolSection("宿主工具桥", "setting",
            bridge is { Running: true }
                ? $"{bridge.Url}（{bridge.EffectiveToolNames.Count} 个工具）"
                : "未启动"));
        SettingsFacts.Add(new ToolSection("桥契约清单", "setting", bridge?.ConfigPath ?? HostToolBridge.SharedConfigPath));
        SettingsFacts.Add(new ToolSection("桥工具白名单", "setting", string.Join(" / ",
            bridge?.EffectiveToolNames ?? HostToolBridge.ToolNames)));
        SettingsFacts.Add(new ToolSection("agent 终端条目", "setting",
            $"{AgentTerminals.Count} 条（运行 {AgentTerminalRunningCount}）"));

        SettingsFacts.Add(new ToolSection("日志级别（log.level）", "setting",
            $"{_logLevel}（命令面板可切换）"));
        // 宿主专用键：VS Code 扩展会消费，桌面端不读取；显式标出来，避免被当成漏读。
        SettingsFacts.Add(new ToolSection("宿主专用键", "setting",
            "logTraffic / debugAgent / detachedSpawn / inspector.refreshMs / statusBar.showBilling（桌面端不适用）"));
    }

    [RelayCommand]
    private void ToggleApprovalMode()
    {
        ApprovalAskMode = !ApprovalAskMode;
        LoadAutoContinue();
        RestartLiveAgent();
    }

    [RelayCommand]
    private void ToggleWriteGuard()
    {
        WriteGuardEnabled = !WriteGuardEnabled;
        LoadAutoContinue();
        RestartLiveAgent();
    }

    /// <summary>
    /// 写回配置后重启当前会话；空工作区没有 agent 可重启，不该因为点一个开关就拉起进程。
    /// </summary>
    private void RestartLiveAgent()
    {
        if (_activeSession is { Session.IsAlive: true }) _ = RestartAsync(null);
    }

    [RelayCommand]
    private void ToggleAutoContinue() => SetAutoContinueEnabled(!AutoContinueEnabled);

    // ───────────────────────────── agent 终端可见性（设计文档 §8 / §9） ─────────────────────────────

    /// <summary>agent 可读取当前终端（P3，默认开）。关闭后宿主桥不广告也不接受 terminal_snapshot。</summary>
    [ObservableProperty]
    private bool _terminalSnapshotEnabled = true;

    /// <summary>OSC 133 shell 集成与 terminal_history（P4，默认关；新终端页签生效）。</summary>
    [ObservableProperty]
    private bool _shellIntegrationEnabled;

    /// <summary>会话流是否显示思考块（Grok 的 show_thinking_blocks；默认开，Ctrl+Shift+H 切换）。</summary>
    [ObservableProperty]
    private bool _showThinking = true;

    public string TerminalSnapshotText => TerminalSnapshotEnabled
        ? "开启（agent 可读取当前终端）"
        : "关闭（terminal_snapshot 不可用）";

    public string ShellIntegrationText => ShellIntegrationEnabled
        ? "开启（OSC 133 命令历史，新页签生效）"
        : "关闭";

    partial void OnTerminalSnapshotEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(TerminalSnapshotText));
        ApplyTerminalSettings();
    }

    partial void OnShellIntegrationEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShellIntegrationText));
        ApplyTerminalSettings();
    }

    [RelayCommand]
    private void ToggleTerminalSnapshot()
    {
        TerminalSnapshotEnabled = !TerminalSnapshotEnabled;
        _agentsConfig.Set(JsonValue.Create(TerminalSnapshotEnabled), "terminal", "snapshot");
        _agentsConfig.Save();
        AddAction($"agent 可读取当前终端：{TerminalSnapshotText}（已写回 agents.json）", "setting",
            $"terminal.snapshot={TerminalSnapshotEnabled}");
    }

    [RelayCommand]
    private void ToggleShellIntegration()
    {
        ShellIntegrationEnabled = !ShellIntegrationEnabled;
        _agentsConfig.Set(JsonValue.Create(ShellIntegrationEnabled), "terminal", "history");
        _agentsConfig.Save();
        AddAction($"OSC 133 命令历史：{ShellIntegrationText}（已写回 agents.json）", "setting",
            $"terminal.history={ShellIntegrationEnabled}");
    }

    /// <summary>设置变化同步到所有驻留工作区的宿主桥（/health、白名单与分发必须同一口径）。</summary>
    private void ApplyTerminalSettings()
    {
        if (_state.Runtime is { } current) ApplyTerminalSettings(current);
        if (Host is null) return;
        foreach (var state in Host.Residents.Values)
            if (state.Runtime is { } runtime && !ReferenceEquals(runtime, _state.Runtime))
                ApplyTerminalSettings(runtime);
    }

    private void ApplyTerminalSettings(WorkspaceRuntime runtime)
    {
        runtime.TerminalSnapshotEnabled = TerminalSnapshotEnabled;
        runtime.TerminalHistoryEnabled = ShellIntegrationEnabled;
    }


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
        ApplyThemeByName(_agentsConfig.GetString("theme", "uiTheme"), announce: true);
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

    [RelayCommand(CanExecute = nameof(CanOpenHistory))]
    private void ToggleHistory()
    {
        // 没有在跑的 agent 时，历史条目一个也载入不了：入口直接不可用，
        // 不让面板打开成「里面全是灰的」。
        if (!HistoryOpen && HistoryWorkerId is null && !HasLiveAgent)
        {
            ShowToast("先启动 agent 再打开会话历史");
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
    /// 会话历史入口能否点：关着的时候要求本工作区有活的 agent（或正在看某个 worker 的历史）；
    /// 已经打开时始终允许，保证还能把它关掉。
    /// </summary>
    private bool CanOpenHistory() => HistoryOpen || HistoryWorkerId is not null || HasLiveAgent;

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
        RefreshInspector();
        SelectInsChannel(InsChannels.FirstOrDefault(row => row.Id == InsAppChannelId));
    }

    /// <summary>命令面板的「日志级别」：按 error→warn→info→debug→trace 循环，写回 agents.json。</summary>
    private void CycleLogLevel()
    {
        var index = Array.IndexOf(LogLevelOrder, _logLevel);
        var next = LogLevelOrder[(index + 1 + LogLevelOrder.Length) % LogLevelOrder.Length];
        LogLevel = next;
        ShowToast("日志级别：" + next);
        if (SettingsOpen) RefreshSettingsFacts();
    }

    /// <summary>
    /// Ctrl+E：只切思考块（Grok 的 ExpandAllThinking）。会话级粘性态同时改写，
    /// 之后结束的思考沿用该态；展开时一并展开截断组与动词组，收起时全部清空。
    /// </summary>
    [RelayCommand]
    private void ToggleAllThinking()
    {
        if (_activeSession is not { } runtime) return;
        var thinking = runtime.Rows.OfType<ThoughtRow>().ToList();

        // Grok 只在「存在 Collapsed 思考」时展开；否则一律收起（含没有思考的会话）。
        var expand = thinking.Any(t => t.FoldMode == FoldMode.Collapsed);
        var target = expand ? FoldMode.Expanded : FoldMode.Collapsed;
        runtime.ThinkingFoldMode = target;
        foreach (var thought in thinking) thought.SetFoldMode(target);
        if (expand)
        {
            // Grok 只展开截断组；普通动词组保持用户原来的展开态。
            foreach (var truncation in runtime.DisplayRows.OfType<TruncationRow>()) truncation.IsOpen = true;
        }
        else
        {
            // Grok 收起时清空 expanded_groups：截断组与动词组的展开键一起失效。
            foreach (var row in runtime.Rows) row.GroupOpen = false;
            foreach (var batch in runtime.DisplayRows.OfType<ToolBatchRow>()) batch.IsOpen = false;
            foreach (var truncation in runtime.DisplayRows.OfType<TruncationRow>()) truncation.IsOpen = false;
            NormalizeDisplayRuns(runtime.DisplayRows, runtime);
            // 收起后所有行都可能变成截断成员：整窗重扫，早期长 run 也要重新成组。
            CollapseTruncation(runtime.DisplayRows, fullScan: true);
        }
        RefreshDisplaySnapshot(runtime);
    }

    /// <summary>Shift+E：Grok 的 ToggleExpandAll（所有可折叠行一起展开 / 收起）。</summary>
    public void SetAllFolds(bool expand)
    {
        if (_activeSession is not { Replaying: false } runtime) return;
        var mode = expand ? FoldMode.Expanded : FoldMode.Collapsed;
        // Grok 的 expand_all / collapse_all 都清 expanded_groups：整会话切换后组从折叠态重新开始。
        foreach (var row in runtime.Rows) row.GroupOpen = false;
        foreach (var thought in runtime.Rows.OfType<ThoughtRow>()) thought.SetFoldMode(mode);
        foreach (var tool in runtime.Rows.OfType<ToolRow>()) tool.SetFoldMode(mode);
        // user.rs 的长提示同样参与 expand_all / collapse_all（只动可折叠的提示）。
        foreach (var user in runtime.Rows.OfType<UserRow>())
            if (user.CanFold) user.IsExpanded = expand;
        // 原地整理：展开后组成员都是 Expanded，verb run / truncation 自然不再成组。
        // 不清空 DisplayRows 重建：Reset 会让 ScrollViewer 的 extent 归零，阅读位置跳到顶部。
        NormalizeDisplayRuns(runtime.DisplayRows, runtime);
        CollapseTruncation(runtime.DisplayRows, fullScan: true);
        RefreshDisplaySnapshot(runtime);
    }

    /// <summary>折叠状态变化后重整会话流：工具与已完成思考归并到同一条组头。</summary>
    public void NormalizeDisplayRuns()
    {
        if (_activeSession is not { Replaying: false } runtime) return;
        var display = runtime.DisplayRows;
        NormalizeDisplayRuns(display, runtime);
        // 截断组只重扫本次变化行所在的 run：与点击无关的组保持对象引用，容器不重建。
        var (lo, hi) = DiffDisplaySnapshot(runtime);
        LastTruncationDirty = (lo, hi);
        LastTruncationSpan = hi > lo ? CollapseTruncation(display, lo, hi) : (0, 0);
        RefreshDisplaySnapshot(runtime);
    }

    /// <summary>记下顶层行与其折叠签名；下一次归一用它定位变化区间。</summary>
    private void RefreshDisplaySnapshot(SessionRuntime runtime)
    {
        if (!ReferenceEquals(runtime, _activeSession)) return;
        _displaySnapshotRuntime = runtime;
        _displaySnapshotRows.Clear();
        _displaySnapshotSignatures.Clear();
        foreach (var row in runtime.DisplayRows)
        {
            _displaySnapshotRows.Add(row);
            _displaySnapshotSignatures.Add(DisplayRowSignature(row));
        }
    }

    /// <summary>变化区间（新窗口坐标）：前后缀按对象引用对齐，中间差异与同位置签名变化都算脏。</summary>
    private (int Lo, int Hi) DiffDisplaySnapshot(SessionRuntime runtime)
    {
        var now = runtime.DisplayRows;
        if (!ReferenceEquals(_displaySnapshotRuntime, runtime)) return (0, now.Count);
        var old = _displaySnapshotRows;
        var n = Math.Min(old.Count, now.Count);
        var prefix = 0;
        while (prefix < n && ReferenceEquals(old[prefix], now[prefix])) prefix++;
        var suffix = 0;
        while (suffix < n - prefix &&
               ReferenceEquals(old[old.Count - 1 - suffix], now[now.Count - 1 - suffix])) suffix++;

        var lo = prefix;
        var hi = now.Count - suffix;
        if (hi < lo) hi = lo;
        if (hi == lo && (old.Count != now.Count || prefix < n)) hi = Math.Min(now.Count, lo + 1);

        for (var i = 0; i < prefix; i++)
        {
            if (_displaySnapshotSignatures[i] == DisplayRowSignature(now[i])) continue;
            lo = Math.Min(lo, i);
            hi = Math.Max(hi, i + 1);
        }
        for (var i = 0; i < suffix; i++)
        {
            var oi = old.Count - 1 - i;
            var ni = now.Count - 1 - i;
            if (_displaySnapshotSignatures[oi] == DisplayRowSignature(now[ni])) continue;
            lo = Math.Min(lo, ni);
            hi = Math.Max(hi, ni + 1);
        }
        return (lo, hi);
    }

    /// <summary>顶层行签名：只含影响截断归属的状态（折叠态 / 组成员 / run 长度），不含组头开合。</summary>
    private static int DisplayRowSignature(TranscriptRow row) => row switch
    {
        ToolRow tool => HashCode.Combine(11, tool.Seq, (int)tool.FoldMode),
        ThoughtRow thought => HashCode.Combine(12, thought.Seq, (int)thought.FoldMode, thought.IsRunning),
        ToolBatchRow batch => BatchSignature(batch),
        TruncationRow group => HashCode.Combine(14, group.Seq, group.Participants, group.Items.Count),
        _ => HashCode.Combine(15, row.Seq),
    };

    private static int BatchSignature(ToolBatchRow batch)
    {
        var hash = new HashCode();
        hash.Add(13);
        hash.Add(batch.Seq);
        hash.Add(batch.Entries.Count);
        foreach (var entry in batch.Entries)
        {
            hash.Add(entry.GetHashCode());
            hash.Add(entry switch
            {
                ToolRow tool => (int)tool.FoldMode,
                ThoughtRow thought => (int)thought.FoldMode | (thought.IsRunning ? 8 : 0),
                _ => 0,
            });
        }
        return hash.ToHashCode();
    }

    /// <summary>显示 / 隐藏思考块（Grok 的 show_thinking_blocks）；隐藏只重建渲染窗口，数据仍保留。</summary>
    [RelayCommand]
    private void ToggleThinkingVisibility()
    {
        ShowThinking = !ShowThinking;
        _agentsConfig.Set(JsonValue.Create(ShowThinking), "ui", "showThinking");
        _agentsConfig.Save();
        foreach (var runtime in _sessionRuntimes.ToList())
        {
            if (runtime.Replaying) continue;
            RebuildDisplay(runtime);
        }
        ShowToast(ShowThinking ? "已显示思考过程" : "已隐藏思考过程");
    }

    [RelayCommand]
    private void ToggleSettings() => SettingsOpen = !SettingsOpen;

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
        IsCreateWorkerOpen = false;
        IsWorkerMenuOpen = false;
        ToolOutputOpen = false;
        TurnHistoryOpen = false;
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
        yield return new CommandItem("新会话", "清空会话流并重开会话", "app");
        yield return new CommandItem("重启 agent", "杀掉当前 agent 进程并重新握手", "app");
        yield return new CommandItem("会话历史", "读取 ~/.grok/sessions 的历史会话", "app");
        yield return new CommandItem("导出 Markdown", "把当前会话流导出为 Markdown", "app");
        yield return new CommandItem("报文检查器", "查看上下行 JSON-RPC 报文", "app");
        yield return new CommandItem("输出日志", "检查器的 app 通道：界面 / MCP / 桥的日志", "app");
        yield return new CommandItem("日志级别", "切换运行日志过滤：error / warn / info / debug / trace", "app");
        yield return new CommandItem("设置", "批准档位 / 主题包 / 写守卫 / auto-continue", "app");
        yield return new CommandItem(ShowThinking ? "隐藏思考过程" : "显示思考过程",
            "会话流里的思考块整体显示 / 隐藏（Grok 的 show_thinking_blocks）", "app");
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
            case "输出日志": ShowLog(); break;
            case "日志级别": CycleLogLevel(); break;
            case "设置": ToggleSettings(); break;
            case "显示思考过程":
            case "隐藏思考过程": ToggleThinkingVisibility(); break;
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

    partial void OnWorkbenchTabChanged(int value)
    {
        OnPropertyChanged(nameof(ShowAutomationTab));
        // 工作台内部切页签也可能切到「轨迹」：把隐藏期间记账的那次重建补上。
        FlushTrajectoryIfDirty();
    }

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

    public string McpEndpointText => _state.Runtime is { Mcp.Running: true } runtime
        ? string.Join("  ", runtime.Mcp.Endpoints.Select(e => runtime.Mcp.Url + e))
        : "未启动";

    /// <summary>页头那颗 MCP 状态丸的文案；完整端点清单留在 <see cref="McpEndpointText"/> 里作 ToolTip。</summary>
    public string McpSummaryText => _state.Runtime is { Mcp.Running: true } runtime
        ? $"MCP {runtime.Mcp.Endpoints.Count} 路已就绪"
        : "MCP 未启动";

    /// <summary>工作台 VPN 页签的面板（plan §4.10）。</summary>
    public VpnPanelViewModel VpnPanel => _state.VpnPanel;

    /// <summary>工作台自动化页签的面板（plan §4.9）。</summary>
    public AutomationPanelViewModel AutomationPanel => _state.AutomationPanel;

    /// <summary>空工作区没有运行时：状态一律读作「未启动」，不为了画这颗珠子去建运行时。</summary>
    public string BridgeEndpointText => _state.Runtime is { Bridge.Running: true } runtime ? runtime.Bridge.Url : "未启动";

    /// <summary>左导航品牌行的状态珠（nx `.brand-dot`）：MCP 桥在跑才亮。</summary>
    public bool McpRunning => _state.Runtime is { Mcp.Running: true };

    /// <summary>nx `.status-dot-btn` 的 title：状态 + 忙碌数 + 刷新提示，端点清单续行。</summary>
    public string McpRefreshTip
    {
        get
        {
            var busy = _state.Runtime is null ? 0 : _workers.List().Count(w => w.Busy);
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
        AppendTranscriptMarkdown(sb, WorkerTranscript);

        await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
        Post(() => AddAction("已导出 " + path, "export", "已导出 " + Path.GetFileName(path)));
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
        "thought" => WorkerThought(m),
        "tool" => ToToolRow(m, cwd),
        "plan" => new PlanRow(WorkerPlanEntries(m)),
        "error" => new ErrorRow(m.Text),
        _ => new SystemRow(m.Text),
    };

    /// <summary>回放的思考按运行态落默认折叠档：运行中预览尾部，已结束收起（Grok 的 default_display_mode）。</summary>
    private static ThoughtRow WorkerThought(ChatACP.WorkerServer.Core.WorkerMessageRecord m)
    {
        var running = IsOpenStatus(m.Status);
        return new ThoughtRow(m.Text) { IsRunning = running, FoldMode = FoldContract.ThoughtInitial(running) };
    }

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
                else row.Sections.Add(new ToolSection(section.Label ?? "详情", kind, body));
            }
            return;
        }

        if (m.Detail is { Length: > 0 } detail)
        {
            if (row.FindSection("input") is { } existing) existing.UpdateBody(detail);
            else row.Sections.Add(new ToolSection("输入", "input", detail));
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
    private void OpenAutomation()
    {
        if (AutomationPage is null)
        {
            AutomationPage = new AutomationPageViewModel(
                () => Workspaces.Select(w => new AutomationWorkspaceOption(w.Path, w.DisplayName)).ToList(),
                () => Cwd,
                CloseAutomationPage,
                ShowToast);
        }
        AutomationPage.RefreshCommand.Execute(null);
        AutomationPageOpen = true;
        // 顶层页覆盖主区：先把浮层与右栏拾取器收起，避免遮罩压住页面。
        PaletteOpen = false;
        DetailsPickerOpen = false;
        RefreshAutomationBadge();
    }

    [RelayCommand]
    private void CloseAutomationPage() => AutomationPageOpen = false;

    [RelayCommand]
    private void ToggleAutomationPage()
    {
        if (AutomationPageOpen) CloseAutomationPage();
        else OpenAutomation();
    }

    private void RefreshAutomationBadge()
    {
        try { AutomationTaskCount = AutomationService.AllJobs.Count(j => j.Enabled); }
        catch (Exception) { AutomationTaskCount = 0; }
    }

    /// <summary>Ctrl+P：打开快速打开面板（首次创建视图模型）。</summary>
    [RelayCommand]
    private void OpenQuickOpen()
    {
        QuickOpen ??= new QuickOpenViewModel(() => Cwd, OpenFileFromQuickOpen);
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
            AddLog("创建 worker 被拒绝：primary 创建已锁定（setPrimaryCreateLock）", "worker");
            AddAction("primary 创建已锁定，先解锁再新建 worker", "worker", "primary 创建已锁定");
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
        // 响应卡的历史独立于主 Chat：↑ 只在这张卡里翻它自己的回合。
        WorkerInputHistory.Remember(prompt);
        try
        {
            _ = Task.Run(async () =>
            {
                var result = await _workers.SendAsync(id, prompt).ConfigureAwait(false);
                var ok = result["ok"] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
                var queued = result["queued"] is JsonValue qv && qv.TryGetValue<bool>(out var qf) && qf;
                Post(() => AddLog(queued
                    ? $"worker {id} 正被 workflow 步骤占用：本条已并入该步骤的下一回合"
                    : ok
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
        // reviewer 载体出现 / 回收后，Active 目标的「无载体」提示要跟着变（目标本身不建服务）。
        if (_state.ReviewLoop is { Goal: { Status: ReviewGoalStatus.Active } } reviewLoop)
            ProjectReviewGoal(_state, reviewLoop.Snapshot());
        RefreshWorkerSessionTabs();
        RefreshWorkerTranscript();
        RebuildSnapshot();
    }

    // ───────────────────── Inspector（nx `#ins-root` / `.ins-*`） ────────────────────

    private bool _runtimeProjectionQueued;

    /// <summary>
    /// 切到某块工作区后按它的运行时重建窗口级投影（worker 池 / workflow 目录 / 检查器通道）。
    /// 这些集合挂在窗口上，数据源却是按工作区建的运行时；离开期间另一块工作区的列表占着它们，
    /// 而离开期间的变化都被 <c>ReferenceEquals(state, _state)</c> 挡掉了，切回来必须补一次。
    /// 排到本帧之后：workflow 目录要扫 global / workspace 两个根，不能加在切换关键路径上。
    /// </summary>
    private void QueueWorkspaceRuntimeProjection()
    {
        if (_runtimeProjectionQueued) return;
        _runtimeProjectionQueued = true;
        var state = _state;
        Dispatcher.UIThread.Post(() =>
        {
            _runtimeProjectionQueued = false;
            // 期间又切走了：由后一次负责，按当前状态重建会把别的运行时投到这块工作区上。
            if (!ReferenceEquals(state, _state)) return;
            if (_state.Runtime is null)
            {
                // 空工作区还没建运行时：收起上一块工作区的列表，不留可点的旧条目。
                ClearWorkspaceRuntimeProjection();
                return;
            }
            RefreshWorkers();
            RefreshInsChannels();
            // workflow 目录要扫 global / workspace 两个根：再退一档到空闲，连 Background 的回调
            //（切工作区的 idle 标记也在这一档）都不占。
            Dispatcher.UIThread.Post(RefreshWorkflows, DispatcherPriority.ContextIdle);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 空工作区（运行时未建）的投影空态。这里不碰 <c>_workers</c> / <c>_workflows</c> / <c>_mcp</c>：
    /// 那几条属性是懒建运行时的入口，切进空工作区不该顺手起监听。
    /// </summary>
    private void ClearWorkspaceRuntimeProjection()
    {
        _workerTotal = 0;
        _workflowTotal = 0;
        Workers.Clear();
        Workflows.Clear();
        Spectators.Clear();
        InsChannels.Clear();
        // 空工作区没有通道行可点：上一块工作区的报文桶一并丢掉（归档文件仍在盘上）。
        _insByChannel.Clear();
        WciHits.Clear();
        // 选中项置空会顺带清掉会话标签 / 转录 / 编排下拉（它们在选中项为空时提前返回）。
        SelectedWorker = null;
        SelectedWorkflow = null;
        OnPropertyChanged(nameof(WorkerSummaryText));
        OnPropertyChanged(nameof(WorkerSectionCount));
        OnPropertyChanged(nameof(HasWorkers));
        OnPropertyChanged(nameof(WorkerEmptyText));
        OnPropertyChanged(nameof(WorkflowSectionCount));
        OnPropertyChanged(nameof(HasWorkflows));
        OnPropertyChanged(nameof(WorkflowEmptyText));
        RefreshInsHeader();
    }

    /// <summary>重建 Inspector 左导航的通道列表（打开面板 / 手动刷新时调用）。</summary>
    private void RefreshInsChannels()
    {
        var selectedId = SelectedInsChannel?.Id;
        InsChannels.Clear();
        // 每条会话一条主通道：并行会话（含别的页签里跑着的）各自有独立时间线。
        foreach (var runtime in _sessionRuntimes)
        {
            InsChannels.Add(MakeInsChannel(PrimaryChannelFor(runtime),
                "主会话 · " + Truncate(runtime.TrajectoryTitle, 18), "session", PrimaryInsSub(runtime),
                runtime.Busy ? "running" : "done", false));
        }
        if (_sessionRuntimes.Count == 0)
        {
            InsChannels.Add(MakeInsChannel(InsPrimaryChannelId, "主会话", "session", "agent 未启动", "done", false));
        }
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
        PruneInsChannelBuffers();
        RefreshInsHeader();
    }

    /// <summary>
    /// 通道列表重建后丢掉已不可达的报文桶（会话 / worker 回收、切工作区后旧通道）。
    /// 时间线的数据源只剩当前列表里的通道，桶数不会随历史 worker 数增长。
    /// </summary>
    private void PruneInsChannelBuffers()
    {
        if (_insByChannel.Count == 0) return;
        var alive = InsChannels.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _insByChannel.Keys.Where(k => !alive.Contains(k)).ToList())
            _insByChannel.Remove(id);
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
                SelectedInsChannel = InsChannels.FirstOrDefault(c => c.Kind == "session");
            }
            _insByChannel.Remove(InsChannels[i].Id);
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

    private string PrimaryInsSub(SessionRuntime? runtime = null)
    {
        runtime ??= _activeSession;
        if (runtime is null) return "agent 未启动";
        var id = runtime.SessionId is { Length: > 0 } value ? Truncate(value, 26) : "无会话";
        return (runtime.Busy ? "回合进行中 · " : "就绪 · ") + id;
    }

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
        if (InsChannels.FirstOrDefault(c => c.Kind == "session") is { } primary)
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
            "session" => "ACP 主会话 · " + channel.Sub,
            "worker" => "worker · " + channel.Sub,
            _ => "应用诊断 · " + channel.Sub,
        };
        InsKv.Add(new InsKvRow("通道", channel.Kind));
        InsKv.Add(new InsKvRow("报文", $"{list.Count} 条（上行 {up} · 下行 {list.Count - up}）"));
        InsKv.Add(new InsKvRow("错误", err.ToString()));
        if (channel.Kind != "app") InsKv.Add(new InsKvRow("会话", channel.Kind == "session" ? channel.Sub : SessionInsText()));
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
        // workflow 会拉起 agent：先确保宿主工具桥 / MCP 已在本工作区绑好端口。
        EnsureServicesStarted();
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
        _state.WciHits.Clear();
        if (Json.Arr(result["items"]) is { } items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                var symbols = Json.Arr(item["symbols"]) is { } arr
                    ? string.Join(", ", arr.Take(5).Select(s => Json.Str(s) ?? "").Where(s => s.Length > 0))
                    : "";
                var hit = new WciHitRow(Json.StrOf(item, "path") ?? "", Json.IntOf(item, "score") ?? 0, symbols);
                WciHits.Add(hit);
                // 命中跟着工作区存：切走再切回来恢复的是本工作区的列表。
                _state.WciHits.Add(hit);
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

    /// <summary>WCI clearCache：删掉落盘索引与共读图，内存索引在下次查询时重建。</summary>
    [RelayCommand]
    private void WciClearCache()
    {
        var result = _wci.ClearCache();
        WciExtractText = result.ToJsonString();
        var count = Json.Arr(result["removed"])?.Count ?? 0;
        WciStatusText = $"clearCache：删除 {count} 个索引文件；下次查询重建";
    }

    /// <summary>WCI seedIndex：强制重新读取落盘索引（元数据未变则零扫描复用）。</summary>
    [RelayCommand]
    private void WciSeedIndex()
    {
        var result = _wci.SeedIndex();
        WciExtractText = result.ToJsonString();
        WciStatusText = $"seedIndex：{(Json.BoolOf(result, "seeded") == true ? "命中落盘缓存" : "需要重建")} · " +
                        $"{Json.IntOf(result, "files") ?? 0} 文件 / {Json.IntOf(result, "segments") ?? 0} 作用域";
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
        // 提醒语义：输入框为空时填入提示词并标记该条已处理；已有草稿时保留草稿，
        // 提醒本身留在「自动化 → cron 提醒」列表里逐条可见。
        var row = _state.AutomationPanel.Reminders.LastOrDefault(r => r.JobId == job.Id && !r.Applied);
        if (string.IsNullOrWhiteSpace(InputText))
        {
            InputText = job.Prompt;
            if (row is not null) row.Applied = true;
        }
        else
        {
            ShowToast($"cron 到点：{job.Id}（草稿已保留，提醒已记入自动化面板）");
        }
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
            // 宿主通知不是用户补充：可见消息照常入流，但不占用户回合号、不被编排细调采纳。
            _ = Task.Run(() => SendTextAsync(notice.Text, revisionEligible: false));
        }
    }

    // ─────────────── MCP 侧的三个回调（host_context 快照 / ask_user / Keep-Undo）───────────────

    /// <summary>host_context 的应用内快照：只在 UI 线程构建缓存，MCP 线程只读克隆（避免跨线程访问集合）。</summary>
    private void RebuildSnapshot()
    {
        // 复核目标：读工作区自己的回路（不在这里按需建服务）。
        var loop = _state.ReviewLoop?.Snapshot();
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
            ["reviewLoop"] = ReviewLoopJson(loop),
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
        // 快照按工作区各存一份：后台工作区的 agent 读到的 Cwd / 会话 / 台账属于它自己。
        var state = _state;
        lock (state.SnapshotGate) state.SnapshotCache = snap;
    }

    /// <summary>host_context 的 reviewLoop 段：界面四态与 goal 共用同一份视图。</summary>
    private static JsonObject ReviewLoopJson(ReviewLoopState? loop) => new()
    {
        ["hasCarrier"] = loop?.HasCarrier ?? false,
        ["active"] = loop?.Active ?? false,
        ["phase"] = (loop?.Phase ?? ReviewLoopPhase.Idle).ToString().ToLowerInvariant(),
        ["round"] = loop?.Round ?? 0,
        ["goal"] = loop?.Goal is { } goal
            ? new JsonObject
            {
                ["messageId"] = goal.MessageId,
                ["text"] = goal.Text,
                ["status"] = goal.Status.ToString().ToLowerInvariant(),
                ["reason"] = goal.Reason,
            }
            : null,
    };

    /// <summary>目标四态变化时同步刷新所属工作区的 host_context 缓存（后台工作区写自己那份）。</summary>
    private static void UpdateReviewLoopSnapshot(WorkspaceState workspace, ReviewLoopState loop)
    {
        var section = ReviewLoopJson(loop);
        lock (workspace.SnapshotGate)
        {
            if (workspace.SnapshotCache is not JsonObject snap)
            {
                snap = new JsonObject
                {
                    ["app"] = "Coax.Desktop",
                    ["cwd"] = workspace.Cwd,
                    ["pending"] = true,
                };
                workspace.SnapshotCache = snap;
            }
            snap["reviewLoop"] = section;
        }
    }

    private static JsonObject BuildAppSnapshot(WorkspaceState state)
    {
        lock (state.SnapshotGate)
        {
            return state.SnapshotCache is { } cached
                ? (JsonObject)cached.DeepClone()
                : new JsonObject { ["app"] = "Coax.Desktop", ["cwd"] = state.Cwd, ["pending"] = true };
        }
    }

    /// <summary>ask_user：把 MCP 的 questions 转成 elicitation 形态，复用界面上的提问卡片。</summary>
    private async Task<JsonObject> AskUserFromMcpAsync(WorkspaceState state, JsonObject args, CancellationToken ct)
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
                    "select" => "string",
                    "multiselect" => "multiselect",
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
                    oneOf.AddNode((JsonNode)new JsonObject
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
            if (Json.BoolOf(item, "required") == true) required.AddValue(key);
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

        // 提问卡落到发起这次 MCP 调用的工作区会话上；没有会话时明确拒绝，不借用前台的卡片。
        if (state.ActiveSession is not { } target)
            return new JsonObject { ["ok"] = false, ["error"] = "NO_SESSION", ["message"] = "该工作区没有活动会话" };
        var response = await RequestElicitationAsync(target, parameters).ConfigureAwait(false);
        var action = Json.StrOf(response, "action") ?? "decline";
        var result = new JsonObject { ["ok"] = true, ["action"] = action };
        if (action == "accept" && response["content"] is { } content) result["answers"] = content.DeepClone();
        return result;
    }

    /// <summary>Keep/Undo 快照的 MCP 侧联动：agent 可查待审改动并显式保留/撤销。</summary>
    private async Task<JsonObject> ChangeSnapshotFromMcpAsync(WorkspaceState state, JsonObject args)
    {
        // 台账属于发起请求的那个工作区：后台工作区的 agent 读不到、也改不了当前工作区正在审的改动。
        if (state.Runtime?.Changes is not { } tracker)
            return new JsonObject { ["ok"] = false, ["error"] = "NO_RUNTIME", ["message"] = "该工作区还没有运行中的改动台账" };
        var action = Json.StrOf(args, "action") ?? "list";
        var all = Json.BoolOf(args, "all") ?? false;
        var path = Json.StrOf(args, "path");
        var pending = tracker.Entries.Where(c => c.IsPending).ToList();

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
                        : tracker.Entries.Where(c => c.IsPending &&
                              string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)).ToList());
                if (targets.Count == 0)
                    return new JsonObject { ["ok"] = false, ["error"] = "NO_PENDING_CHANGE", ["message"] = "没有匹配的待审改动" };

                foreach (var entry in targets)
                {
                    if (action == "keep") await tracker.KeepAsync(entry).ConfigureAwait(false);
                    else await tracker.UndoAsync(entry).ConfigureAwait(false);
                }
                Post(() =>
                {
                    if (!ReferenceEquals(state, _state)) return;
                    OnPropertyChanged(nameof(HasChanges));
                    OnPropertyChanged(nameof(ChangeTitle));
                    RebuildSnapshot();
                });
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = action,
                    ["count"] = targets.Count,
                    ["remaining"] = tracker.PendingCount,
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

    /// <summary>
    /// 退出收尾：停该工作区的终端 PTY / 会话进程 / 运行时服务 / 自动化调度。
    /// 只按传入的状态收尾（窗口收尾时每个驻留工作区各来一次），不读「当前」字段。
    /// </summary>
    public async Task ShutdownWorkspaceAsync(WorkspaceState state)
    {
        ExitTrace.Mark($"ws.shutdown.begin {state.Cwd}");
        _idleReclaimTimer?.Stop();
        // 该工作区的 agent 命令先请求停止（窗口级注册表保留条目；别的工作区不受影响）。
        AgentTerminals.StopWorkspace(state.WorkspaceId);

        // 每个终端页签各持一个 PTY：同步终止是毫秒级，先统一停掉。
        foreach (var row in state.Terminals.ToList()) row.Terminal.Shutdown();
        state.Terminals.Clear();
        state.ActiveTerminalId = "";

        // 工作区级服务与各个会话彼此独立：并行停，总时长取决于最慢的一项，而不是累加。
        var sessions = state.Sessions.ToList();
        // 复核回路绑在当前会话上：工作区收尾时一并中止，免得返工入口往已停的进程里注入。
        foreach (var runtime in sessions)
            state.ReviewLoop?.AbortIfSession(runtime.LocalId, "工作区已关闭，复核回路中止");
        state.Sessions.Clear();
        state.ActiveSession = null;
        var sessionStops = sessions.Select(StopSessionAsync).ToArray();
        var runtimeStop = StopRuntimeAsync(state.Runtime);
        // 自动化调度挂在状态上（不随运行时建），收尾也要停：定时器比工作区活得久会重复触发 cron。
        var automationStop = StopAsync(state.Automation.DisposeAsync);
        await Task.WhenAll(sessionStops.Append(runtimeStop).Append(automationStop)).ConfigureAwait(false);
        state.Runtime = null;
        ExitTrace.Mark($"ws.shutdown.done {state.Cwd}");
    }

    private static async Task StopAsync(Func<ValueTask> stop)
    {
        try { await stop().ConfigureAwait(false); }
        catch (Exception) { /* 退出期竞态 */ }
    }

    /// <summary>先发 <c>session/cancel</c> 解锁在途回合，再停进程（stdin EOF → 收紧后的宽限 → 强杀兜底）。</summary>
    private async Task StopSessionAsync(SessionRuntime runtime)
    {
        ReleaseLeaderSession(runtime);
        try { runtime.ProcessLease?.Dispose(); } catch (Exception) { /* 已释放 */ }
        runtime.ProcessLease = null;
        try { runtime.DisposeArchive(); } catch (Exception) { /* 段文件在临时目录 */ }
        try { await runtime.Session.CancelAsync().ConfigureAwait(false); } catch (Exception) { /* 连接可能已断 */ }
        try { await runtime.Session.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
        try { await runtime.Session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
    }

    private static async Task StopRuntimeAsync(WorkspaceRuntime? runtime)
    {
        if (runtime is null) return;
        try { await runtime.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 退出期竞态 */ }
    }

    private static string NewMcpToken() =>
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    // ───────────────────────────── 内部工具 ─────────────────────────────

    private void AddSystem(string text) => Rows.Add(new SystemRow(text));

    private void AddLog(string text, string category)
    {
        if (text.Length == 0) return;
        // 后台服务（MCP / worker / 宿主桥）也会直接调日志；Diagnostics 与检查器通道只在 UI 线程改，
        // 否则与 GroupBy 枚举并发时可能读到 List 插入途中的空槽（实测 NullReferenceException）。
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AddLog(text, category));
            return;
        }
        // agent / 工具输出可能带 ANSI 控制序列：应用日志与检查器都是纯文本，先剥掉再入列。
        text = AnsiText.Strip(text);
        if (text.Length == 0) return;
        // 运行日志受 log.level 过滤（对齐 chatacp.logLevel）；报文通道由 WireTap 单独写入，不受影响。
        if (!LogVisible(category)) return;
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

    /// <summary>
    /// 工具 content 的可见文本：直接复用 <see cref="GrokToolResult.TextOf"/>，
    /// 覆盖嵌套 <c>content.content.text</c>、单块与块数组；<c>diff</c> 块由工具行的「修改」段承载。
    /// </summary>
    private static string TextOf(JsonNode? node) => GrokToolResult.TextOf(node);

    private static string Summarize(JsonObject payload)
    {
        var json = payload.ToJsonString();
        return json.Length > 160 ? json[..160] + "…" : json;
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

    /// <summary>工作区运行时 id：同一目录稳定复现，不同工作区的 worker / workflow 库互不串。</summary>
    private static string WorkspaceIdOf(string path)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(path.ToLowerInvariant());
        var hash = System.Security.Cryptography.SHA1.HashData(bytes);
        return "ws-" + Convert.ToHexString(hash)[..10].ToLowerInvariant();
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

    /// <summary>
    /// 排队时是否计入「真实用户回合」（auto-continue / 宿主通知为 false）：
    /// 出队重发必须沿用入队时的判定，否则续跑会被编排细调当成用户补充采纳。
    /// </summary>
    public bool RevisionEligible { get; init; } = true;

    /// <summary>排队时是否为复核回路自己注入的返工回合（驱动下一次捕获）。</summary>
    public bool ReviewChain { get; init; }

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
