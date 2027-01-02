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
    public string BadgeText => PendingPermission ? "Pending" : Count.ToString();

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

    public string KindText => Kind == "dir" ? "Folder" : "File";

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// 斜杠命令浮层的一条 agent 命令（对齐 ChatACP Composer slash palette：显示 "/name" + 描述）。
/// 可选中：浮层里的 ↑/↓ 由 <see cref="MainWindowViewModel.SlashIndex"/> 回写 <see cref="IsSelected"/>。
/// </summary>
public sealed partial class SlashCommandHit(string name, string description) : ObservableObject
{
    public string Name { get; } = name;

    public string Description { get; } = description;

    public string DisplayName => "/" + Name;

    public bool HasDescription => Description.Length > 0;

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
    /// <summary>磁盘 <c>updated_at</c> 的 Unix ms：分批加载时按它把增量条目插到正确位置。</summary>
    public long UpdatedMs { get; init; }

    /// <summary>是否为当前已载入的会话（nx `.history-row.active` 的判定）。</summary>
    public bool IsActive { get; set; }

    /// <summary>是否置顶（R2：<c>&lt;workspace&gt;/.vscode/.wci/session-flags.json</c>）。</summary>
    public bool IsPinned { get; set; }

    /// <summary>是否已归档（<c>&lt;workspace&gt;/.vscode/.wci/session-flags.json</c>）。</summary>
    public bool IsArchived { get; set; }

    public string PinGlyph => IsPinned ? "★" : "☆";

    public string PinTip => IsPinned ? "Unpin" : "Pin";

    /// <summary>副标题：置顶标记 · 消息数 · 模型 · agent 预设 · 时间（ChatACP historyList 的同序摘要）。</summary>
    public string MetaText => string.Join(" · ", new[]
    {
        // 行内不再有置顶按钮，置顶状态（★）落在副标题里，不占标题宽度。
        IsPinned ? "★ Pinned" : "",
        Messages is { } count ? $"{count} msg" : "? msg",
        ModelId ?? "",
        AgentName ?? "",
        UpdatedAt,
    }.Where(part => !string.IsNullOrWhiteSpace(part)));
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

    /// <summary>进 prompt 的那份像素尺寸（0 = 未读到）。</summary>
    public int PixelWidth { get; init; }

    public int PixelHeight { get; init; }

    /// <summary>是否在发送前被缩过图（磁盘原文件不变）。</summary>
    public bool Scaled { get; init; }

    public string MetaText => $"{MimeType} · {Bytes / 1024.0:0.#} KB" +
        (Scaled && PixelWidth > 0 ? $" · {PixelWidth}×{PixelHeight}" : "") +
        (Scaled ? " (scaled)" : "");

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private UiImage? _thumb;

    /// <summary>待发送区的缩略图：后台按 320 宽解码，完成后通知绑定；失败时为 null。</summary>
    public UiImage? Thumb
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
            if (bitmap is not null) Thumb = UiImage.Wrap(bitmap);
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
        ? "(no command configured)"
        : Command + (string.IsNullOrWhiteSpace(ApprovalMode) ? "" : " · approval=" + ApprovalMode);
}

/// <summary>命令面板条目。可选中：面板里的 ↑/↓ 由 <see cref="MainWindowViewModel.PaletteIndex"/> 回写。</summary>
public sealed partial class CommandItem(string name, string description, string source, string? keys = null) : ObservableObject
{
    public string Name { get; } = name;

    public string Description { get; } = description;

    public string Source { get; } = source;

    /// <summary>X-04：命令的键位（来自单一快捷键表）；空串 = 该命令没有快捷键。</summary>
    public string Keys { get; } = keys ?? "";

    public bool HasKeys => Keys.Length > 0;

    public string Meta => Source == "agent" ? "agent" : "App";

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// 主视图模型：把 <see cref="GrokSession"/> 的流式事件投影为对齐 ChatACP 的行集合，
/// 并承载变更条 / 命令面板 / 会话历史 / inspector / 主题包 / 设置。
/// </summary>
public partial class MainWindowViewModel : ObservableObject, ISidebarHost, IDetailsTabsHost, IComposerHost, ISessionStreamHost, IInspectorHost, IWorkbenchHost
{
    private readonly IUiDispatcher _ui;
    private readonly UiWorkScheduler _workScheduler;
    private readonly AutomationTaskTracker _automationTasks;
    private readonly IUiScheduler _scheduler;
    private readonly IAttentionService _attention;
    private readonly IWindowService _window;
    // A3：领域工厂（组合根注入；VM 不直接 new 有状态领域服务）。
    private readonly WorkspaceServiceFactory _workspaceServices;
    private readonly OrchestratorServiceFactory _orchestratorFactory;
    private readonly McpToolSurfaceFactory _mcpSurfaces;
    private readonly WorkspaceRuntimeFactory _runtimeFactory;
    private readonly AutomationCronHost? _cronHost;
    private readonly SessionControllerFactory? _sessionControllers;

    /// <summary>会话编排宿主门面：SessionController 只依赖它，不直接持有本窗口 VM。</summary>
    public ISessionControllerHost SessionHost { get; }
    /// <summary>一条会话的主通道 id：带工作区与 LocalId，跨 Session / 跨工作区不混流。</summary>
    private static string PrimaryChannelFor(SessionRuntime runtime) =>
        InspectorViewModel.PrimaryChannelId + ":" + (runtime.Workspace?.WorkspaceId ?? "") + ":" + runtime.LocalId;

    /// <summary>
    /// 用户气泡最大宽度 = <c>min(列宽, max(618, 0.75 × 列宽))</c>：列宽 ≤ 618 铺满，更宽按 75% 封顶。
    /// 公式与用例在 <c>MainWindow.UserBubbleWidthFor</c>；列宽变化时由 <c>ApplyChatColumnWidths</c> 同步。
    /// 初值 = 920 列宽下的 690，避免首帧出现无上限的气泡。
    /// </summary>
    [ObservableProperty]
    private double _userBubbleMaxWidth = 690;

    private ChangeTracker _changes => Runtime.Changes;
    private GrokSession? _session;
    private WireLogRecorder? _wireLog;

    /// <summary>当前渲染目标（Apply 期间可能是后台会话）；会话流字段都转发到它。</summary>
    private SessionRuntime? RenderState => _activeSession;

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

    /// <summary>压缩事件配对：按会话隔离的标记队列与 15 s 同签名去重（重试不重复插卡）。</summary>
    private readonly Services.CompactionPairing _compactionPairing = new();

    /// <summary>本回合累积的助手文本（auto-continue 判定输入；跨 await 读，字符串赋值是原子操作）。</summary>
    private string _turnAssistantText
    {
        get => RenderState?.TurnAssistantText ?? "";
        set { if (RenderState is { } state) state.TurnAssistantText = value; }
    }

    private Dictionary<string, ToolRow> _toolRows => RenderState?.ToolRows ?? EmptyToolRows;
    private readonly SharedConfig _agentsConfig = SharedConfig.Agents;
    private readonly HibernationService _hibernation;
    private readonly Dictionary<string, string> _pendingHibernationDrafts = new(StringComparer.Ordinal);
    private readonly object _hibernationRestoresGate = new();
    private readonly Dictionary<string, Task<bool>> _hibernationRestores = new(StringComparer.Ordinal);
    private IUiTimer? _idleReclaimTimer;
    private IUiTimer? _rowStatsTimer;
    private readonly SharedConfig _autoContinueConfig = SharedConfig.AutoContinue;
    /// <summary>
    /// 工作区运行时（PTY / worker 池 / MCP / 宿主工具桥）。空工作区不建：
    /// 切过去只换视图与布局（§九 X1），首个 agent、首条终端请求或服务请求才走到 <see cref="BuildRuntime"/>。
    /// </summary>
    /// <summary>当前显示的工作区状态（服务 / 会话 / 右栏状态）。切工作区只换这一份引用。</summary>
    private WorkspaceState _state;

    /// <summary>窗口挂接的工作区状态（宿主收尾与诊断用）。</summary>
    public WorkspaceState State => _state;

    private WorkspaceRuntime Runtime => _state.Runtime ??= BuildRuntime(_state);

    /// <summary>取证 / 诊断入口：确保当前工作区运行时已建（宿主工具桥与终端快照委托都在里面）。</summary>
    public WorkspaceRuntime EnsureRuntimeForProbe() => Runtime;

    private long _uiAllocLast;
    private long _uiAllocTotal;

    /// <summary>
    /// M8：在 UI 线程汇总各工作区的行模型计数，写进 <see cref="RowModelStats"/> 缓存。
    /// 后台的每小时内存日志只读缓存，不枚举 ObservableCollection；这里只计数，不改容量策略。
    /// </summary>
    private void CaptureRowModelStats()
    {
        var sessions = 0;
        var rows = 0;
        var realized = 0;
        long chars = 0;
        long toolChars = 0;
        long ledgerBytes = 0;
        var toolRows = 0;
        var thoughtRows = 0;
        var batchRows = 0;
        var otherRows = 0;
        var backgroundSessions = 0;
        var backgroundRows = 0;
        var terms = 0;
        var termLines = 0;
        long pendingRows = 0;
        long pendingBytes = 0;
        long spillBytes = 0;
        var spilling = 0;
        long stalls = 0;
        long pendingAgeMs = 0;
        long diffChars = 0;
        long termChars = 0;
        long applied = 0;
        long enqueued = 0;
        long appliedBytes = 0;
        long textUpdates = 0;
        long toolUpdates = 0;
        long metaUpdates = 0;
        long compactUpdates = 0;
        // UI 线程累计分配：与进程总分配对照，拆开「流式应用 / 后端」与「布局渲染」的 churn。
        var uiAllocNow = GC.GetAllocatedBytesForCurrentThread();
        if (uiAllocNow >= _uiAllocLast) _uiAllocTotal += uiAllocNow - _uiAllocLast;
        _uiAllocLast = uiAllocNow;
        var seen = new HashSet<WorkspaceState>();
        if (Host is { } host)
            foreach (var state in host.Residents.Values)
                Accumulate(state, background: !ReferenceEquals(state, _state));
        Accumulate(_state, background: false);

        var uiAlloc = UiAllocStats.Read();
        RowModelStats.Update(new RowModelStats.Snapshot(
            sessions, rows, chars, toolChars, ledgerBytes, realized,
            toolRows, thoughtRows, batchRows, otherRows,
            backgroundSessions, backgroundRows, terms, termLines,
            pendingRows, pendingBytes, spillBytes, spilling, stalls, pendingAgeMs, diffChars, termChars,
            applied, enqueued,
            appliedBytes, textUpdates, toolUpdates, metaUpdates, compactUpdates,
            _uiAllocTotal,
            uiAlloc.MarkdownCount, uiAlloc.MarkdownBytes, uiAlloc.RealizeCount, uiAlloc.RealizeBytes));

        void Accumulate(WorkspaceState state, bool background)
        {
            if (!seen.Add(state)) return;
            foreach (var runtime in state.Sessions)
            {
                sessions++;
                rows += runtime.Rows.Count;
                chars += runtime.RowChars;
                toolChars += runtime.ToolOutputChars;
                realized += runtime.RealizedRenderRows;
                if (background)
                {
                    backgroundSessions++;
                    backgroundRows += runtime.Rows.Count;
                }
                var queue = runtime.PendingUpdates;
                pendingRows += queue.Count;
                pendingBytes += queue.Bytes;
                spillBytes += queue.SpillBytes;
                if (queue.Spilling) spilling = 1;
                stalls += queue.Stalls;
                applied += queue.AppliedCount;
                enqueued += queue.EnqueuedCount;
                appliedBytes += queue.AppliedBytes;
                textUpdates += queue.TextUpdates;
                toolUpdates += queue.ToolUpdates;
                metaUpdates += queue.MetaUpdates;
                compactUpdates += queue.CompactUpdates;
                pendingAgeMs = Math.Max(pendingAgeMs, (long)queue.Age.TotalMilliseconds);
                foreach (var row in runtime.Rows)
                {
                    switch (row)
                    {
                        case ToolBatchRow: batchRows++; break;
                        case ToolRow tool:
                            toolRows++;
                            if (tool.DiffSection?.Body is { } diffBody) diffChars += diffBody.Length;
                            break;
                        case ThoughtRow: thoughtRows++; break;
                        default: otherRows++; break;
                    }
                }
            }
            try
            {
                foreach (var tab in state.Terminals)
                {
                    terms++;
                    termLines += tab.Terminal.Lines.Count;
                    foreach (var line in tab.Terminal.Lines) termChars += line.Text.Length;
                }
            }
            catch { /* 终端正在拆除：计数跳过 */ }
            if (state.Runtime is { } built)
                foreach (var entry in built.Changes.Entries)
                    // 台账正文按 UTF-16 记账：字符数 × 2 字节（先宽化，超大条目不会溢出 int）。
                    ledgerBytes += (long)entry.EstimatedChars * sizeof(char);
        }
    }


    /// <summary>
    /// 窗口级 agent 终端注册表（设计文档 §4.2）：与页签无关，所有工作区与 worker 共享；
    /// 切工作区只换可见投影，不重建也不清空条目。实现见 <see cref="WorkbenchViewModel"/>。
    /// </summary>
    public AgentTerminals AgentTerminals => Workbench.AgentTerminals;

    /// <summary>「Agent 运行」页（与文件 / 检查器 / 工作台同级）的视图模型，投影见 <see cref="WorkbenchViewModel"/>。</summary>
    public AgentRunPageViewModel AgentRuns => Workbench.AgentRuns;


    // 运行时里的服务一律走属性转发：字段声明不会触发构建，读属性才会（由调用点决定是否有 agent）。
    private HostToolBridge _bridge => Runtime.Bridge;
    private MemoryStore _memory => Runtime.Memory;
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
    private string _authStatus = "(no authMethods received)";

    /// <summary>ACP 登录：调用 authenticate(methodId)。登出在协议里没有对应方法。</summary>
    [RelayCommand]
    private async Task AuthenticateAsync(AuthMethodRow? method)
    {
        if (method is null) return;
        if (_session is null)
        {
            AuthStatus = "Session not established; cannot sign in";
            return;
        }
        AuthStatus = $"Running authenticate({method.Id})…";
        var result = await _session.AuthenticateAsync(method.Id).ConfigureAwait(true);
        AuthStatus = result.Ok ? $"Authenticated via {method.Id}" : $"Authentication failed: {result.Error}";
        AddLog(AuthStatus, "agent");
    }

    public MainWindowViewModel(string? cwd = null, string? autoRunPrompt = null,
        IUiDispatcher? ui = null, IUiScheduler? scheduler = null, IAttentionService? attention = null,
        IWindowService? window = null,
        WorkspaceServiceFactory? workspaceServices = null,
        OrchestratorServiceFactory? orchestratorFactory = null,
        McpToolSurfaceFactory? mcpSurfaces = null,
        WorkspaceRuntimeFactory? runtimeFactory = null,
        HibernationService? hibernation = null,
        UiWorkScheduler? workScheduler = null,
        AutomationCronHost? cronHost = null,
        SessionControllerFactory? sessionControllers = null)
    {
        // 构造在 UI 线程上同步跑（切工作区的冷路径），耗时要用 QPC 量：TickCount64 只有 15.6 ms 一档。
        _ui = ui ?? UiDefaults.Ui;
        _workScheduler = workScheduler ?? UiWorkScheduler.Ui;
        _automationTasks = new AutomationTaskTracker(
            ex => Post(() => AddLog($"[automation] 回合作业异常：{ex.GetType().Name}: {ex.Message}", "automation")),
            () => Post(() => AddLog("[automation] 回合作业被取消", "automation")));
        _scheduler = scheduler ?? UiDefaults.Scheduler;
        _attention = attention ?? AttentionService.Shared;
        _window = window ?? UiDefaults.Shell;
        // A3：领域工厂从组合根注入；单测 / 探针直接构造时用同构的默认实现。
        _workspaceServices = workspaceServices ?? new WorkspaceServiceFactory();
        _orchestratorFactory = orchestratorFactory ?? new OrchestratorServiceFactory();
        _mcpSurfaces = mcpSurfaces ?? new McpToolSurfaceFactory();
        _runtimeFactory = runtimeFactory ?? new WorkspaceRuntimeFactory();
        _hibernation = hibernation ?? new HibernationService();
        _cronHost = cronHost;
        _sessionControllers = sessionControllers;
        SessionHost = new SessionHostAdapter(this);
        Details = new DetailsTabsViewModel(this);
        StatusBar = new StatusBarViewModel();
        _gitStatus = new GitStatusBarItem(() => Details.ShowPaneTab(SourceControlTabIndex));
        StatusBar.Register(_gitStatus);
        InitLeaderSessions();
        Composer = new ComposerViewModel(this);
        Stream = new SessionStreamViewModel(this);
        Inspector = new InspectorViewModel(this);

        // 子 VM 的属性变更转发到窗口：AXAML 的绑定仍挂在窗口 VM 的同名转发属性上。
        Details.PropertyChanged += (_, e) =>
        {
            OnPropertyChanged(e.PropertyName);
            // 右栏外框还要叠加「顶层页释放列宽」：DetailsOpen 变化时补一次派生属性。
            if (e.PropertyName is nameof(DetailsTabsViewModel.DetailsOpen))
                OnPropertyChanged(nameof(DetailsPanelVisible));
        };
        Stream.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);
        Inspector.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);

        Composer.PropertyChanged += (_, e) =>
        {
            OnPropertyChanged(e.PropertyName);
            if (e.PropertyName == nameof(CanSend)) SendCommand.NotifyCanExecuteChanged();
            if (e.PropertyName == nameof(ContextDonutPercent)) OnPropertyChanged(nameof(ContextDonutArc));
        };
        var ctorClock = Stopwatch.StartNew();
        // --cwd 指目录；不可用（被删 / 传了文件）时回退默认，恢复工作区也走这里。
        var startupCwd = WorkspaceLauncher.Normalize(cwd) ?? DefaultCwd();
        // 窗口级 VM 只建一份；工作区状态放在 WorkspaceState 里，切工作区只换这一份引用（§九 S4）。
        _state = CreateWorkspaceState(startupCwd);
        // D4：启动工作区是当前显示的那个，面板按活动状态构造。
        _state.IsActive = true;
        // 侧栏构造时就会按当前工作区刷新注意力收件箱（读 ISidebarHost.Cwd），
        // 必须等 _state 就位后再建，否则启动即空引用。
        Sidebar = new SidebarViewModel(this, _attention);
        Sidebar.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);
        // 工作台在状态就位后构造：Agent 运行页的首次快照会读活动会话。
        Workbench = new WorkbenchViewModel(this, _attention);
        Workbench.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);
        // 回放浮条的一秒一跳：状态恢复会读它，先建好。
        _replayTicker = _scheduler.Create(TimeSpan.FromSeconds(1), UpdateReplayBanner);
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
        Theme.PropertyChanged += OnThemePropertyChanged;
        LoadThemePacks();
        ApplyThemeByName(_agentsConfig.GetString("theme", "uiTheme"));
        StartTrace.Mark($"vm.theme.done {ctorClock.Elapsed.TotalMilliseconds:0.0}");
        LoadFonts();
        LoadLogLevel();
        LoadAutoContinue();
        // 计算机操作（复用 dsh 桌面版 cua-mcp）：默认关闭，读回后探测一次安装。
        LoadComputerUse();
        // agent 终端条带：注册表是窗口级单例，条目变化只刷新窗口级计数 / 摘要（订阅在 Workbench 里）。
        // 自动化任务数（左栏角标）随共享表变化；回调可能来自调度线程，统一回 UI。
        AutomationService.ChangedShared += OnAutomationSharedChanged;
        RefreshAutomationBadge();
        TerminalSnapshotEnabled = _agentsConfig.GetBool("terminal", "snapshot") ?? true;
        ShellIntegrationEnabled = _agentsConfig.GetBool("terminal", "history") ?? false;
        ShowThinking = _agentsConfig.GetBool("ui", "showThinking") ?? true;
        // 界面动效：COAX 自有开关，默认开启，不跟随系统；读回 ui.motion（缺省开）。
        MotionEnabled = _agentsConfig.GetBool("ui", "motion") ?? true;
        // worker_wait 立即返回开关（默认开启）：完成通知由宿主自动注入 Master，不靠 Master 空等。
        WorkerWaitImmediate = _agentsConfig.GetBool("masterWorker", "workerWaitImmediate") ?? true;
        // Super agent 审批自动同意（默认开：不再逐条弹审批卡；可在设置页关闭回到逐条询问）。
        AgentAutoApprove = _agentsConfig.GetBool("agent", "autoApprove") ?? true;

        // 默认页 = 文件游览器（资源管理器 + 文件查看器）：details 首个页签，
        // 工作台 / 终端 / 检查器都作为同类页签按需切换。
        DetailsOpen = true;
        DetailsTab = 1;

        NewSessionCommand = new AsyncRelayCommand(NewSessionInContextAsync);
        RestartCommand = new AsyncRelayCommand(RestartInContextAsync);
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        RefreshHistoryCommand = new AsyncRelayCommand(() => RefreshSessionsAsync());

        // 页头 AGENT 下拉的候选与初值。必须在 StartAsync 之前定好，
        // 否则首轮会按旧值启动、随后再被重启一次。
        InitAgents();

        // 启动时不恢复上次会话：每个工作区都以空态打开，agent 只在显式动作
        //（发送消息 / 双击工作区 / 会话动作）或命令行取证开关下才启动。
        // 默认不启动任何 agent：工作区默认是「空工作区」，双击工作区行或发出首条消息才起 agent。
        // `--autorun` 仍按命令行语义直接起一轮（无人值守取证脚本依赖这条）。
        if (!string.IsNullOrWhiteSpace(Program.MemReplaySession))
        {
            // 取证：空会话 + 按真实节奏重放档案（复现流式 churn 峰值），优先于 autorun / load-session。
            StartTrace.Mark("session.autostart.mem-replay");
            _ = StartPacedReplayAsync(Program.MemReplaySession!);
        }
        else if (!string.IsNullOrWhiteSpace(autoRunPrompt))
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
                        await _ui.InvokeAsync(() => _ = CreateSessionAsync(id));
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
                            targets = await _ui.InvokeAsync(() => _sessionRuntimes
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
                            var busy = await _ui.InvokeAsync(() =>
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
                            await _ui.InvokeAsync(() => _ = CreateSessionAsync(id));
                    }
                });
            }
        }
        // E1：空闲回收不只在「新建会话」时触发；后台驻留的会话也要按空闲阈值定期释放。
        _idleReclaimTimer = _scheduler.Create(TimeSpan.FromMinutes(1), () => _ = EnforceSessionCapAsync());
        _idleReclaimTimer.Start();
        // M8：每小时内存日志要读行模型计数；UI 线程按分钟刷新缓存，后台线程只读缓存。
        _rowStatsTimer = _scheduler.Create(TimeSpan.FromMinutes(1), CaptureRowModelStats);
        _rowStatsTimer.Start();
        CaptureRowModelStats();
        // 内存兜底：有回合进行时跳过；空闲且私有提交超过高水位时做一次带 LOH 压缩的 gen2 回收。
        MemoryGuard.Busy = () => _activeSession?.Busy == true || _superRuntime?.Busy == true || ReplayActive;
        // 自动化目标 @super：先装 cron 钩子与延迟队列，Super 忙时也能排队。
        StartSuperDispatchQueue();
        // 邮件规则 target=todo：窗口提供“写入工作区 TODO 队列”的落点。
        Coax.Desktop.Services.Mail.MailInboxHost.TodoDispatch = CreateMailTodoAsync;
        // Agent 全局会话默认不启动：首次点击 Agent 入口时才创建运行时并拉起独立进程。
        // TODO 监视 / 派发结果观察窗与 Super 的自动拉起解耦：关掉也照常提示。
        StartAgentMonitor();
        StartTrace.Mark($"vm.ctor.end {ctorClock.Elapsed.TotalMilliseconds:0.0}");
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

    /// <summary>中栏当前显示的会话的 agent 侧 sessionId（无会话 / 未就绪时为空）；L8 持久化用。</summary>
    public string? ActiveSessionId => ChatSurface?.SessionId is { Length: > 0 } id ? id : null;

    /// <summary>
    /// 中栏是否有会话。中栏页头据此在空态 40 与会话态 76 之间切换，
    /// 并决定 Chat / Trajectory 页签是否出现（dsh 的空会话页头同样只有一行标题）。
    /// </summary>
    public bool HasSession => ChatSurface is not null;

    /// <summary>中栏会话是否仍在回放历史（探针等待 session/load 收尾用）。</summary>
    public bool IsReplaying => ChatSurface?.Replaying == true;

    private static readonly ObservableCollection<TranscriptRow> EmptyRows = [];

    /// <summary>中栏会话的全量行（绑定的是分页视图 <see cref="DisplayRows"/>）；Super 表面接自己的运行时。</summary>
    public ObservableCollection<TranscriptRow> Rows => ChatSurface?.Rows ?? EmptyRows;

    /// <summary>写入目标的全量行：Apply 处理后台会话时不能落到当前视图的集合。</summary>
    private ObservableCollection<TranscriptRow> CurrentRows => RenderState?.Rows ?? EmptyRows;

    // ── SessionStream：分页窗口 / 折叠预算 / 未读与追底（实现见 SessionStreamViewModel，plan Phase 3 第 4 步） ──

    public SessionStreamViewModel Stream { get; }

    public int HiddenEarlierCount => Stream.HiddenEarlierCount;
    public bool HasEarlier => Stream.HasEarlier;
    public bool HasCompactionSummary => Stream.HasCompactionSummary;
    public string CompactionText => Stream.CompactionText;
    public string CompactionTip => Stream.CompactionTip;
    public string LoadEarlierText => Stream.LoadEarlierText;
    public string LoadEarlierTip => Stream.LoadEarlierTip;
    public bool IsTranscriptEmpty => Stream.IsTranscriptEmpty;

    public bool AtBottom { get => Stream.AtBottom; set => Stream.AtBottom = value; }
    public int UnreadCount { get => Stream.UnreadCount; set => Stream.UnreadCount = value; }
    public bool ShowJumpBottom => Stream.ShowJumpBottom;
    public bool HasUnread => Stream.HasUnread;
    public string JumpBottomText => Stream.JumpBottomText;

    public IAsyncRelayCommand LoadEarlierCommand => Stream.LoadEarlierCommand;
    public IRelayCommand ToggleAllThinkingCommand => Stream.ToggleAllThinkingCommand;

    public void ReportAtBottom(bool atBottom) => Stream.ReportAtBottom(atBottom);
    public void SetAllFolds(bool expand) => Stream.SetAllFolds(expand);
    public void NormalizeDisplayRuns() => Stream.NormalizeDisplayRuns();
    internal void NotifyEarlierChanged() => Stream.NotifyEarlierChanged();
    internal int RowsIndexOf(TranscriptRow row) => Stream.RowsIndexOf(row);

    internal void NoteStreamedText(TranscriptRow? row) => Stream.NoteStreamedText(row);
    private void OnRowsChanged(SessionRuntime runtime, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Stream.OnRowsChanged(runtime, e);

    public void RebuildDisplayWindow(SessionRuntime runtime) => Stream.RebuildDisplayWindow(runtime);
    public void FinishReplayThought(SessionRuntime runtime) => CloseSegmentCore(runtime);
    public void CloseSegment(SessionRuntime runtime) => CloseSegmentCore(runtime);
    public void BackfillLoadedHistory(SessionRuntime runtime, int desiredUserTurns) =>
        Stream.BackfillLoadedHistory(runtime, desiredUserTurns);

    internal (int Lo, int Hi) LastTruncationDirty => Stream.LastTruncationDirty;
    internal (int Lo, int Hi) LastTruncationSpan => Stream.LastTruncationSpan;

    // 归一 / 截断组的静态实现放在子 VM；窗口侧保留同名薄转发（既有调用点与探针不变）。
    private static void NormalizeDisplayRuns(IList<TranscriptRow> display, SessionRuntime? source = null) =>
        SessionStreamViewModel.NormalizeDisplayRuns(display, source);
    private static (int Start, int End) CollapseTruncation(IList<TranscriptRow> rows, int start, int end) =>
        SessionStreamViewModel.CollapseTruncation(rows, start, end);
    private static void CollapseTruncation(IList<TranscriptRow> display, bool fullScan = false) =>
        SessionStreamViewModel.CollapseTruncation(display, fullScan);
    private static void DissolveAllTruncations(IList<TranscriptRow> display) =>
        SessionStreamViewModel.DissolveAllTruncations(display);

    /// <summary>回放期刷新分片的间隔采样（StartTrace 打开的诊断用；控制层持有，不再在视图模型里）。</summary>

    /// <summary>
    /// 会话流的分页视图：只渲染 <see cref="SessionRuntime.RowWindowStart"/> 之后的尾部，
    /// 更早的内容由「显示更早」按 <see cref="SessionRuntime.HistoryRevealStep"/> 回退
    /// （对标 ChatACP 的 <c>tailWindowRecs</c>）。所有写入仍进 <see cref="Rows"/> 全量集合，
    /// 由集合事件同步到这里。
    /// </summary>
    public ObservableCollection<TranscriptRow> DisplayRows => Stream.DisplayRows;

    /// <summary>左栏「打开的会话」列表（按工作区各一份，随状态切换）。</summary>
    public ObservableCollection<SessionTabRow> SessionTabs => _state.SessionTabs;

    public bool HasSessionTabs => SessionTabs.Count > 0;

    /// <summary>toast 栈（nx `.toast-host{right:12;bottom:12;gap:6}`）。</summary>
    public ObservableCollection<ToastViewModel> Toasts { get; } = [];

    /// <summary>改动台账的可见集合；空工作区还没有运行时，先用一份空表占位。</summary>
    private static readonly ObservableCollection<ChangeEntry> NoChanges = [];

    public ObservableCollection<ChangeEntry> Changes => _state.Runtime?.Changes.Entries ?? NoChanges;

    public ObservableCollection<CommandItem> Commands { get; } = [];

    public BulkObservableCollection<CommandItem> PaletteHits { get; } = [];

    /// <summary>
    /// 命令面板的键盘选中项（-1 = 无）。ChatACP 的 slash palette 用 ↑/↓ 移动、Enter/Tab 执行，
    /// 打开时默认落在第一条。
    /// </summary>
    public int PaletteIndex { get; private set; } = -1;

    public BulkObservableCollection<SessionListItem> Sessions => _state.SessionList;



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

    /// <summary>布局清单需要重写（源代码管理的折叠 / 视图 / 排序变化）：窗口合并到本帧后落盘。</summary>
    public event Action? LayoutSaveRequested;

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
        _ui.Post(() =>
        {
            _hostSyncQueued = false;
            SyncWorkspaceSelection();
        }, UiDispatchPriority.Background);
    }


    // ── 左栏工作区树：实现与绑定都在 SidebarViewModel，这里只保留转发面（plan §2.3 第 1 步） ──
    public SidebarViewModel Sidebar { get; }

    public ObservableCollection<WorkspaceRow> Workspaces => Sidebar.Workspaces;

    // F3: sidebar reads the shared attention inbox; clicking the badge marks it read.
    public int AttentionCount => Sidebar.AttentionCount;
    public bool HasAttention => Sidebar.HasAttention;
    public string AttentionCountText => Sidebar.AttentionCountText;
    public string AttentionSummary => Sidebar.AttentionSummary;
    public IRelayCommand DismissAttentionCommand => Sidebar.DismissAttentionCommand;

    /// <summary>
    /// F5: the window installs these while it is hooked, so the CLI's goto lands on the
    /// UI thread without bringing the window forward.
    /// </summary>
    public Action<string, string>? CliGoToHandler { get; set; }

    public Func<Task<string?>>? WorkspacePicker
    {
        get => Sidebar.WorkspacePicker;
        set => Sidebar.WorkspacePicker = value;
    }

    public WorkspaceRow? RenamingWorkspace
    {
        get => Sidebar.RenamingWorkspace;
        set => Sidebar.RenamingWorkspace = value;
    }

    public string RenameWorkspaceName
    {
        get => Sidebar.RenameWorkspaceName;
        set => Sidebar.RenameWorkspaceName = value;
    }

    public bool HasRenamingWorkspace => Sidebar.HasRenamingWorkspace;

    public bool HasAnyAgents => Sidebar.HasAnyAgents;

    public IRelayCommand<WorkspaceRow?> OpenWorkspaceCommand => Sidebar.OpenWorkspaceCommand;
    public IRelayCommand<WorkspaceRow?> LaunchAgentCommand => Sidebar.LaunchAgentCommand;
    public IRelayCommand NextWorkspaceCommand => Sidebar.NextWorkspaceCommand;
    public IRelayCommand PreviousWorkspaceCommand => Sidebar.PreviousWorkspaceCommand;
    public IAsyncRelayCommand AddWorkspaceCommand => Sidebar.AddWorkspaceCommand;
    public IRelayCommand<WorkspaceRow?> RenameWorkspaceCommand => Sidebar.RenameWorkspaceCommand;
    public IRelayCommand CancelRenameWorkspaceCommand => Sidebar.CancelRenameWorkspaceCommand;
    public IRelayCommand ConfirmRenameWorkspaceCommand => Sidebar.ConfirmRenameWorkspaceCommand;
    public IRelayCommand<WorkspaceRow?> RemoveWorkspaceCommand => Sidebar.RemoveWorkspaceCommand;
    public IRelayCommand<WorkspaceRow?> ToggleMasterWorkerCommand => Sidebar.ToggleMasterWorkerCommand;
    public IRelayCommand RefreshWorkspacesCommand => Sidebar.RefreshWorkspacesCommand;

    private void LoadWorkspaces() => Sidebar.LoadWorkspaces();

    // ── Composer：输入 / 附件 / 模型 / 排队 / 上下文用量（实现见 ComposerViewModel，plan Phase 3 第 3 步） ──

    public ComposerViewModel Composer { get; }

    public string InputText { get => Composer.InputText; set => Composer.InputText = value; }
    public InputHistory InputHistory => Composer.InputHistory;
    public InputHistory WorkerInputHistory => Composer.WorkerInputHistory;
    /// <summary>
    /// 发送键可执行性：草稿非空；Super 表面回合进行中或模型未配置时禁用（不排队），停止键仍在。
    /// ACP 会话的排队语义不变。
    /// </summary>
    public bool CanSend => Composer.CanSend && !IsSuperBusy && !AgentInputBlocked;
    public string SendTip => Composer.SendTip;
    public bool HasDraft => Composer.HasDraft;

    public ObservableCollection<string> Models => Composer.Models;
    public ObservableCollection<string> ReasoningEfforts => Composer.ReasoningEfforts;
    public string EffortTip => Composer.EffortTip;
    public string? SelectedModel { get => Composer.SelectedModel; set => Composer.SelectedModel = value; }
    public bool HasReasoningEffort => Composer.HasReasoningEffort;
    public bool ComposerCompact { get => Composer.ComposerCompact; set => Composer.ComposerCompact = value; }
    public bool ComposerModelInline { get => Composer.ComposerModelInline; set => Composer.ComposerModelInline = value; }
    public bool ComposerEffortInline { get => Composer.ComposerEffortInline; set => Composer.ComposerEffortInline = value; }
    public bool ComposerConfigDrawerOpen { get => Composer.ComposerConfigDrawerOpen; set => Composer.ComposerConfigDrawerOpen = value; }
    public bool ShowModelLabel => Composer.ShowModelLabel;
    public bool ShowEffortLabel => Composer.ShowEffortLabel;
    public bool ComposerShowEffortGroup => Composer.ComposerShowEffortGroup;
    public bool ComposerFoldModel => Composer.ComposerFoldModel;
    public bool ComposerFoldEffort => Composer.ComposerFoldEffort;
    public bool HasComposerFoldedConfig => Composer.HasComposerFoldedConfig;
    public int ComposerFoldedConfigCount => Composer.ComposerFoldedConfigCount;
    public string? SelectedReasoningEffort { get => Composer.SelectedReasoningEffort; set => Composer.SelectedReasoningEffort = value; }
    public void SyncModelMeta() => Composer.SyncModelMeta();

    public Func<Task<string?>>? FilePicker { get => Composer.FilePicker; set => Composer.FilePicker = value; }
    public ObservableCollection<ImageAttachment> PendingImages => Composer.PendingImages;
    public bool HasPendingImages => Composer.HasPendingImages;
    /// <summary>输入文本里 @图片路径 的只读预览（与待发附件分开）。</summary>
    public ObservableCollection<ImageAttachment> PathPreviews => Composer.PathPreviews;
    public bool HasPathPreviews => Composer.HasPathPreviews;
    public string ImageCountText => Composer.ImageCountText;
    public IAsyncRelayCommand AttachCommand => Composer.AttachCommand;
    public IAsyncRelayCommand AttachImageCommand => Composer.AttachImageCommand;
    public IRelayCommand<ImageAttachment?> RemoveImageCommand => Composer.RemoveImageCommand;
    public void AddImageAttachment(string path) => Composer.AddImageAttachment(path);
    public Task AddImageAttachmentAsync(string path) => Composer.AddImageAttachmentAsync(path);

    public ObservableCollection<QueuedMessage> QueuedMessages { get => Composer.QueuedMessages; set => Composer.QueuedMessages = value; }
    public bool QueuedVisible => Composer.QueuedVisible;
    public string QueuedCountText => Composer.QueuedCountText;
    public void RefreshQueued() => Composer.RefreshQueued();
    public void RemoveQueued(QueuedMessage message) => Composer.RemoveQueued(message);

    public ObservableCollection<MentionHit> MentionHits => Composer.MentionHits;
    public int MentionIndex => Composer.MentionIndex;
    public bool MentionOpen { get => Composer.MentionOpen; set => Composer.MentionOpen = value; }
    public IRelayCommand<MentionHit?> ApplyMentionCommand => Composer.ApplyMentionCommand;
    public void MoveMentionSelection(int delta) => Composer.MoveMentionSelection(delta);
    public bool CommitMentionSelection() => Composer.CommitMentionSelection();
    public void CloseMention() => Composer.CloseMention();
    public string MentionPath(string path) => Composer.MentionPath(path);

    public ObservableCollection<SlashCommandHit> SlashHits => Composer.SlashHits;
    public int SlashIndex => Composer.SlashIndex;
    public bool SlashOpen { get => Composer.SlashOpen; set => Composer.SlashOpen = value; }
    public IRelayCommand<SlashCommandHit?> ApplySlashCommand => Composer.ApplySlashCommand;
    public void MoveSlashSelection(int delta) => Composer.MoveSlashSelection(delta);
    public bool CommitSlashSelection() => Composer.CommitSlashSelection();
    public void CloseSlash() => Composer.CloseSlash();

    public double ContextDonutPercent => Composer.ContextDonutPercent;
    public bool ContextDonutOk => Composer.ContextDonutOk;
    public bool ContextDonutWarn => Composer.ContextDonutWarn;
    public bool ContextDonutError => Composer.ContextDonutError;
    public string ContextDonutTitle => Composer.ContextDonutTitle;

    /// <summary>环上的进度弧：子 VM 只出口径数值，几何留在窗口侧（ViewModels 内不引 UI 框架）。</summary>
    public object? ContextDonutArc => UiShapes.DonutArc(Composer.ContextDonutPercent);

    private void SetTurnUsage(ContextUsage? usage) => Composer.SetTurnUsage(usage);

    /// <summary>推理强度标签（worker 下拉与主下拉共用同一口径）。</summary>
    private static string LabelOf(GrokReasoningEffort effort) =>
        string.IsNullOrWhiteSpace(effort.Label) ? effort.Id : effort.Label!;

    internal long ProbeTurnUsed => Composer.ProbeTurnUsed;
    internal int ProbeContextWindow => Composer.ProbeContextWindow;

    /// <summary>探针口：本会话的上下文分母（agent 上报值优先于模型元数据）。</summary>
    internal int ProbeContextWindowTokens => Composer.ProbeContextWindowTokens;

    /// <summary>探针口：当前活动会话（取证要直接读 <see cref="GrokSession"/> 的窗口字段）。</summary>
    internal SessionRuntime? ProbeActiveSession => _activeSession;
    internal void ProbeResetLiveUsage() => Composer.ProbeResetLiveUsage();
    internal void ProbeApplyPromptUsage(JsonObject raw) => Composer.ProbeApplyPromptUsage(raw);
    internal bool ProbeApplyLiveUsage(string node, long total, long nowMs) => Composer.ProbeApplyLiveUsage(node, total, nowMs);

    // ── F2：diff 行内评论（评论队列见 ComposerViewModel；批量发送复用 composer） ──

    public DiffAnnotationStore Annotations => Composer.Annotations;
    public IRelayCommand ComposeAnnotationsCommand => Composer.ComposeAnnotationsCommand;
    public IRelayCommand<DiffAnnotation?> RemoveAnnotationCommand => Composer.RemoveAnnotationCommand;

    /// <summary>按当前选中 diff 的行区间建一条评论（后续 gutter UI 与探针共用入口）。</summary>
    public DiffAnnotation? AddDiffAnnotation(int startLine, int endLine, string? text = null)
    {
        if (SelectedDiffFile is not { } entry) return null;
        return Composer.CaptureAnnotation(entry.Path, entry.DiffLines, startLine, endLine, text);
    }

    // F2 gutter selection: a plain click anchors one row, Shift+click extends the range.
    [ObservableProperty]
    private int _diffSelectionStart;

    [ObservableProperty]
    private int _diffSelectionEnd;

    public bool HasDiffSelection => SelectedDiffFile is not null &&
        DiffSelectionStart > 0 && DiffSelectionEnd >= DiffSelectionStart;

    public int DiffSelectionCount => HasDiffSelection ? DiffSelectionEnd - DiffSelectionStart + 1 : 0;

    public string DiffSelectionText => HasDiffSelection
        ? $"Comment on {DiffSelectionCount} lines"
        : "Comment on selected lines";

    partial void OnDiffSelectionStartChanged(int value) => NotifyDiffSelectionChanged();

    partial void OnDiffSelectionEndChanged(int value) => NotifyDiffSelectionChanged();

    private void NotifyDiffSelectionChanged()
    {
        OnPropertyChanged(nameof(HasDiffSelection));
        OnPropertyChanged(nameof(DiffSelectionCount));
        OnPropertyChanged(nameof(DiffSelectionText));
        CommentDiffSelectionCommand.NotifyCanExecuteChanged();
    }

    /// <summary>F2: select a diff row; Shift extends from the current anchor.</summary>
    public void SelectDiffLine(DiffLine? line, bool extend)
    {
        if (line is null || line.IsGap || line.DisplayIndex <= 0) return;
        if (SelectedDiffFile is not { } entry) return;
        if (!extend || DiffSelectionStart <= 0)
        {
            DiffSelectionStart = line.DisplayIndex;
            DiffSelectionEnd = line.DisplayIndex;
        }
        else if (line.DisplayIndex < DiffSelectionStart)
        {
            DiffSelectionEnd = DiffSelectionStart;
            DiffSelectionStart = line.DisplayIndex;
        }
        else
        {
            DiffSelectionEnd = line.DisplayIndex;
        }
        foreach (var row in entry.DiffLines)
            row.IsSelected = !row.IsGap &&
                row.DisplayIndex >= DiffSelectionStart && row.DisplayIndex <= DiffSelectionEnd;
        NotifyDiffSelectionChanged();
    }

    [RelayCommand]
    private void ClearDiffSelection()
    {
        if (SelectedDiffFile is { } entry)
            foreach (var row in entry.DiffLines) row.IsSelected = false;
        DiffSelectionStart = 0;
        DiffSelectionEnd = 0;
    }

    /// <summary>F2: comment the current range, or just this row when it is outside it.</summary>
    [RelayCommand]
    private void CommentDiffSelection()
    {
        if (!HasDiffSelection) return;
        AddDiffAnnotation(DiffSelectionStart, DiffSelectionEnd);
    }

    /// <summary>F2: the gutter "+" button; comments the selection when the row belongs to it.</summary>
    [RelayCommand]
    private void CommentDiffLine(DiffLine? line)
    {
        if (line is null || line.IsGap) return;
        if (HasDiffSelection && line.DisplayIndex >= DiffSelectionStart && line.DisplayIndex <= DiffSelectionEnd)
        {
            AddDiffAnnotation(DiffSelectionStart, DiffSelectionEnd);
            return;
        }
        SelectDiffLine(line, extend: false);
        AddDiffAnnotation(line.DisplayIndex, line.DisplayIndex);
    }

    /// <summary>F2：把评论队列一次发给 agent（跨文件合成一条，复用 composer 的草稿与发送链路）。</summary>
    [RelayCommand]
    private async Task SendAnnotationsAsync()
    {
        if (!Composer.ComposeAnnotationsForSend())
        {
            ShowToast("No inline comments to send");
            return;
        }
        await SendAsync().ConfigureAwait(true);
        // 发送成功会清空草稿；仍留着说明没发出去（agent 启动失败等），状态保持草稿。
        if (string.IsNullOrEmpty(InputText)) Composer.MarkAnnotationsSent();
    }

    // ── IComposerHost：输入 / 附件 / 模型 / 排队的窗口侧接线 ──

    string IComposerHost.Cwd => Cwd;
    bool IComposerHost.IsBusy => IsBusy;
    bool IComposerHost.IsApplyingState => _applyingState;
    SessionRuntime? IComposerHost.ActiveSession => ChatSurface;
    GrokSession? IComposerHost.Session => ChatSurface?.Session;
    ContextBudget.LiveUsageGate? IComposerHost.LiveUsageGate => ChatSurface?.LiveUsageGate;
    ObservableCollection<ImageAttachment> IComposerHost.IdleImages => _state.PendingImages;
    IReadOnlyList<SessionRuntime> IComposerHost.SessionRuntimes => _sessionRuntimes;
    bool IComposerHost.IsSuperSurface => IsSuperSurface;
    bool IComposerHost.SurfaceCommandsRunLocally => ChatSurface is { IsAgent: true };
    bool IComposerHost.TryExecuteSurfaceCommand(string name)
    {
        // ACP 表面返回 false：composer 仍把命令插进输入框，由 agent 自己解析。
        if (ChatSurface is not { IsAgent: true }) return false;
        _ = ExecuteSuperCommandAsync(name);
        return true;
    }
    string? IComposerHost.SuperModelName => _superRuntime?.ModelName;
    void IComposerHost.Post(Action action) => Post(action);
    void IComposerHost.PostLoaded(Action action) => _ui.Post(action, UiDispatchPriority.Loaded);
    void IComposerHost.ShowToast(string text) => ShowToast(text);
    void IComposerHost.AddLog(string text, string category) => AddLog(text, category);
    void IComposerHost.SetModelText(string value) => ModelText = value;
    void IComposerHost.ApplySuperModel(string displayName) => ApplySuperModel(displayName);
    void IComposerHost.NotifyCanSendChanged() => SendCommand.NotifyCanExecuteChanged();

    // ── ISessionStreamHost：会话流的窗口侧接线 ──

    IUiDispatcher ISessionStreamHost.Ui => _ui;
    SessionRuntime? ISessionStreamHost.ActiveSession => ChatSurface;
    bool ISessionStreamHost.ShowThinking => ShowThinking;
    bool ISessionStreamHost.ReplayActive => ReplayActive;
    void ISessionStreamHost.RequestNewTail() => RequestNewTail();
    void ISessionStreamHost.DropTrajectoryEntry(TranscriptRow row) => DropTrajectoryEntry(row);
    void ISessionStreamHost.AddLog(string text, string category) => AddLog(text, category);
    void ISessionStreamHost.ApplyTranscriptUpdate(GrokUpdate update, SessionRuntime target) => Apply(update, target);
    void ISessionStreamHost.NotifyHistoryRevealed() => HistoryRevealed?.Invoke();

    // ── IInspectorHost：检查器的窗口侧接线 ──

    IUiDispatcher IInspectorHost.Ui => _ui;
    IReadOnlyList<SessionRuntime> IInspectorHost.SessionRuntimes => _sessionRuntimes;
    SessionRuntime? IInspectorHost.ActiveSession => _activeSession;
    bool IInspectorHost.IsBusy => IsBusy;
    bool IInspectorHost.InspectorOpen => InspectorOpen;
    bool IInspectorHost.RuntimeBuilt => _state.Runtime is not null;
    string? IInspectorHost.WireLogPath => _wireLog?.Path;
    IReadOnlyList<WorkerListItem> IInspectorHost.ListWorkers() => Runtime.Workers.List();
    string IInspectorHost.ChannelIdFor(SessionRuntime runtime) => PrimaryChannelFor(runtime);
    void IInspectorHost.ShowToast(string text) => ShowToast(text);
    void IInspectorHost.CopyText(string text) => CopyRequested?.Invoke(text);

    void IComposerHost.OnComposerTextChanged(string value)
    {
        // 草稿按会话记：setter 每敲一次就同步到当前会话，切换标签 / 工作区时不丢也不串。
        if (!_applyingState && ChatSurface is { } draftOwner) draftOwner.DraftText = value;
    }

    // ── 终端：唯一可多实例的 kind（每条页签一份独立 PTY，集合与命令见 WorkbenchViewModel） ──
    /// <summary>页签条是否已经从布局清单恢复过（每个工作区只恢复一次，之后以用户操作为准）。</summary>
    private bool _paneStateApplied
    {
        get => _state.PaneStateApplied;
        set => _state.PaneStateApplied = value;
    }

    /// <summary>工作台（终端页签 / Agent 运行页）：实现见 <see cref="WorkbenchViewModel"/>。</summary>
    public WorkbenchViewModel Workbench { get; }

    /// <summary>打开的终端页签（按打开顺序）；关闭时先停掉该页签的 PTY 再移出。</summary>
    public IReadOnlyList<TerminalTabRow> Terminals => Workbench.Terminals;

    /// <summary>当前选中的终端页签 id；没有终端页签时为空。</summary>
    public string ActiveTerminalId => Workbench.ActiveTerminalId;

    public bool HasTerminalTab => Workbench.HasTerminalTab;

    /// <summary>A1：有可接回的已关闭终端（进程可能仍在）。</summary>
    public bool HasClosedTerminal => Workbench.HasClosedTerminal;

    public IRelayCommand ReopenClosedTerminalCommand => Workbench.ReopenClosedTerminalCommand;

    // ── F7 可恢复休眠（C-23：实例状态、全驻留工作区释放、收尾后采样与唤醒校验） ──

    /// <summary>是否处于休眠态（只影响状态展示；会话与终端进程都不销毁）。</summary>
    [ObservableProperty]
    private bool _hibernating;

    /// <summary>当前是否满足休眠候选（忙 / 空闲不足 / 内存不高都不算）。</summary>
    public HibernationCandidate HibernationCandidate =>
        _hibernation.Evaluate(IsBusy, _activeSession?.LastUsedAt ?? DateTimeOffset.MinValue);

    /// <summary>
    /// 手动休眠：记住活动会话与草稿，释放所有驻留工作区的会话流行（源文件不动），
    /// 等 MemoryGuard 收尾完成后再采样「释放后内存」；读数为收尾后专用字节。
    /// </summary>
    [RelayCommand]
    private async Task Hibernate()
    {
        if (Hibernating) return;
        if (!_ui.CheckAccess())
        {
            await _ui.InvokeAsync((Func<Task>)Hibernate).ConfigureAwait(true);
            return;
        }
        var runtimes = ResidentStates().SelectMany(state => state.Sessions).ToList();
        var outcome = await HibernateRuntimesAsync(_hibernation, _activeSession?.SessionId, InputText,
            runtimes, Stream.ForgetDisplaySnapshot, MemoryGuard.RequestFinishCollectAsync,
            finishTimeoutMs: 5_000, onReleased: () => Hibernating = true).ConfigureAwait(true);
        var note = outcome.FinishCollectCompleted ? "" : " (finish timed out; readings are pre-finish)";
        AddAction(
            $"Hibernated: private commit {outcome.Snapshot.PrivateMb} → {outcome.AfterMb} MB, released {outcome.ReleasedRows} transcript rows{note}",
            "automation",
            outcome.FinishCollectCompleted ? "Hibernated; wake to restore the transcript and draft" : "Hibernated (finish timed out)");
        ShowToast($"Hibernated ({outcome.Snapshot.PrivateMb} → {outcome.AfterMb} MB){note}; waking reloads the transcript");
    }

    internal sealed record HibernateOutcome(
        HibernationSnapshot Snapshot, int ReleasedRows, long AfterMb, bool FinishCollectCompleted);

    /// <summary>
    /// C-23：休眠核心（命令与单测共用）。在 UI 线程同步释放每个运行时的行，再等待收尾完成采样；
    /// 收尾超时保留收尾前读数并标记 <see cref="HibernateOutcome.FinishCollectCompleted"/> 为 false。
    /// </summary>
    internal static async Task<HibernateOutcome> HibernateRuntimesAsync(
        HibernationService service,
        string? activeSessionId,
        string draft,
        IReadOnlyList<SessionRuntime> runtimes,
        Action<SessionRuntime> forgetDisplaySnapshot,
        Func<int, Task<long>> finishCollectAsync,
        int finishTimeoutMs = 5_000,
        Action? onReleased = null)
    {
        var keys = runtimes.Select(runtime => runtime.SessionKey).Distinct(StringComparer.Ordinal).ToList();
        var snapshot = service.Enter(activeSessionId, draft, keys);
        var released = 0;
        foreach (var runtime in runtimes)
        {
            runtime.ReleaseTranscriptForHibernation();
            forgetDisplaySnapshot(runtime);
            if (runtime.HibernationReleased) released += runtime.HibernationReleasedRows;
        }
        onReleased?.Invoke();
        long afterMb;
        var completed = true;
        try
        {
            afterMb = await finishCollectAsync(finishTimeoutMs).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            completed = false;
            afterMb = MemoryGuard.PrivateMb;
            StartTrace.Mark($"hibernate.finish.timeout {ex.GetType().Name} {ex.Message}");
        }
        return new HibernateOutcome(snapshot, released, afterMb, completed);
    }

    /// <summary>唤醒：按休眠现场定位会话，成功重载后恢复会话流，并把草稿放回目标会话。</summary>
    [RelayCommand]
    private async Task WakeFromHibernation()
    {
        var outcome = await WakeHibernatedAsync(new HibernationWakeContext
        {
            Service = _hibernation,
            FindSession = FindResidentSessionById,
            RestoreSession = async runtime =>
            {
                if (!await EnsureHibernatedRestoredAsync(runtime).ConfigureAwait(true))
                    throw new InvalidOperationException("Transcript reload failed");
            },
            ActiveSession = () => _activeSession,
            CurrentInput = () => InputText,
            ApplyInput = draft => InputText = draft,
            StorePendingDraft = (runtime, draft) => _pendingHibernationDrafts[runtime.SessionKey] = draft,
            SetHibernating = value => Hibernating = value,
        }).ConfigureAwait(true);
        if (outcome.Succeeded)
        {
            AddAction("Woken: transcript reloaded from the source file", "automation", "Woken from hibernation");
            return;
        }
        if (!outcome.FoundTarget)
        {
            AddLog("Wake skipped: " + (outcome.Error ?? "No hibernation state found"), "automation");
            ShowToast("Wake skipped: the hibernated session was not found");
            return;
        }
        AddLog("Wake failed: " + (outcome.Error ?? "unknown error") + " (retry by waking again)", "automation");
        ShowToast("Wake failed; try waking again");
    }

    internal sealed record HibernationWakeOutcome(
        bool FoundTarget, bool Succeeded, HibernationSnapshot? Snapshot, string? Error);

    /// <summary>C-23：唤醒命令的可测试上下文（定位 / 重载 / 前台判定 / 草稿落点 / Hibernating 复位）。</summary>
    internal sealed class HibernationWakeContext
    {
        public required HibernationService Service { get; init; }
        public required Func<string?, SessionRuntime?> FindSession { get; init; }
        public required Func<SessionRuntime, Task> RestoreSession { get; init; }
        public required Func<SessionRuntime?> ActiveSession { get; init; }
        public required Func<string> CurrentInput { get; init; }
        public required Action<string> ApplyInput { get; init; }
        public required Action<SessionRuntime, string> StorePendingDraft { get; init; }
        public required Action<bool> SetHibernating { get; init; }
    }

    /// <summary>
    /// C-23：唤醒核心（命令与单测共用）。按快照 <see cref="HibernationSnapshot.ActiveSessionId"/> 定位并
    /// 校验目标；重载成功后才完成唤醒并路由草稿；重载异常保留快照与 HibernationReleased 供再次唤醒；
    /// <see cref="HibernationWakeContext.SetHibernating"/> 始终在 finally 复位。
    /// </summary>
    internal static async Task<HibernationWakeOutcome> WakeHibernatedAsync(HibernationWakeContext context)
    {
        var snapshot = context.Service.Wake();
        try
        {
            if (snapshot is null)
                return new HibernationWakeOutcome(false, false , null, "No hibernation state");
            if (string.IsNullOrEmpty(snapshot.ActiveSessionId))
            {
                context.Service.CompleteWake(snapshot.Generation);
                return new HibernationWakeOutcome(true, true, snapshot, null);
            }
            var target = context.FindSession(snapshot.ActiveSessionId);
            if (target is null)
            {
                context.Service.CompleteWake(snapshot.Generation);
                return new HibernationWakeOutcome(false, false, snapshot,
                    "Active session from the hibernation snapshot was not found: " + snapshot.ActiveSessionId);
            }
            await context.RestoreSession(target).ConfigureAwait(true);
            if (snapshot.Draft is { Length: > 0 } draft &&
                !HibernationDraftRouting.TryApplyToActive(draft, target, context.ActiveSession(),
                    context.CurrentInput(), context.ApplyInput))
            {
                context.StorePendingDraft(target, draft);
            }
            context.Service.CompleteWake(snapshot.Generation);
            return new HibernationWakeOutcome(true, true, snapshot, null);
        }
        catch (Exception ex)
        {
            return new HibernationWakeOutcome(true, false, snapshot, ex.Message);
        }
        finally
        {
            context.SetHibernating(false);
        }
    }

    /// <summary>
    /// C-23：把某个休眠释放的会话流从源文件重载回来（并发激活与唤醒共用一次重载任务）。
    /// 失败返回 false 并保留 HibernationReleased，供再次激活 / 唤醒重试。
    /// </summary>
    private Task<bool> EnsureHibernatedRestoredAsync(SessionRuntime runtime)
    {
        if (!runtime.HibernationReleased) return Task.FromResult(true);
        var key = runtime.SessionKey;
        TaskCompletionSource<bool> owned;
        lock (_hibernationRestoresGate)
        {
            if (_hibernationRestores.TryGetValue(key, out var inflight)) return inflight;
            owned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _hibernationRestores[key] = owned.Task;
        }
        _ = RunHibernationRestoreAsync(runtime, key, owned);
        return owned.Task;
    }

    private async Task RunHibernationRestoreAsync(SessionRuntime runtime, string key, TaskCompletionSource<bool> owned)
    {
        var ok = false;
        try
        {
            await runtime.EnsureTranscriptRestoredAsync(async () =>
            {
                if (!await Stream.LoadEarlierForAsync(runtime).ConfigureAwait(true))
                    throw new InvalidOperationException("Session archive returned no restorable rows");
            }).ConfigureAwait(true);
            ok = true;
            // 休眠释放清掉了尾追加回调：唤醒成功后重新挂回，后续裁剪 / 再释放照旧收口。
            ArmRuntimeStreamCallbacks(runtime);
        }
        catch (Exception ex)
        {
            AddLog($"Transcript reload failed ({runtime.TrajectoryTitle}): {ex.Message}", "agent");
        }
        finally
        {
            lock (_hibernationRestoresGate) _hibernationRestores.Remove(key);
            owned.TrySetResult(ok);
        }
    }

    public const int AgentRunsTabKindValue = DetailsTabsViewModel.AgentRunsTabIndex;

    /// <summary>打开某页签（页头按钮 / 快捷键 / 空态按钮）；实现见 DetailsTabsViewModel。</summary>
    public void ShowPaneTab(int index) => Details.ShowPaneTab(index);

    /// <summary>收掉某类页签并把焦点交给剩下的第一个。</summary>
    public void ClosePaneTabAt(int kind) => Details.ClosePaneTabAt(kind);

    /// <summary>收掉一个 kind 后把焦点交给剩下的第一个页签。</summary>
    public void FocusNextOpenTab(int closingKind) => Details.FocusNextOpenTab(closingKind);


    public void SyncWorkspaceSelection() => Sidebar.SyncWorkspaceSelection();

    // ── ISidebarHost：子 VM 的切换 / 目录选择 / 反馈都回到窗口 ──
    IReadOnlyCollection<string> ISidebarHost.ResidentWorkspaces =>
        (IReadOnlyCollection<string>?)_host?.Residents.Keys ?? Array.Empty<string>();

    IReadOnlyList<SessionTabRow>? ISidebarHost.ResidentAgents(string path) =>
        _host is not null && _host.Residents.TryGetValue(path, out var resident) ? resident.SessionTabs : null;

    void ISidebarHost.RequestOpenWorkspace(string path)
    {
        // 面板路由 §5.5：切工作区是导航动作，先回 Conversation；面板类型由调用方决定是否保持。
        ShowMainPanel(MainPanel.Conversation);
        WorkspaceOpenRequested?.Invoke(path);
    }

    void ISidebarHost.ShowConversationPanel() => ShowMainPanel(MainPanel.Conversation);

    void ISidebarHost.RequestLaunchAgent(string path)
    {
        ShowMainPanel(MainPanel.Conversation);
        AgentLaunchRequested?.Invoke(path);
    }

    Task<string?> ISidebarHost.PickWorkspaceAsync() => WorkspacePicker is { } picker
        ? picker()
        : Task.FromResult<string?>(null);

    void ISidebarHost.ReportProblem(string message) => ReportWorkspaceProblem(message);

    void ISidebarHost.OnWorkspaceRenamed()
    {
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(ShellTitle));
    }

    void ISidebarHost.OnMasterWorkerChanged(string path, bool enabled)
    {
        var label = WorkspaceLauncher.DisplayName(path);
        Post(() =>
        {
            var text = enabled
                ? $"Master-Worker workspace enabled: {label}"
                : $"Master-Worker mode off: {label}";
            AddLog(text, "masterworker");
            ShowToast(text);
            RefreshSessionTabs();
        });
    }

    /// <summary>工作区入口的可见反馈（路径不存在 / 建立失败）；宿主侧也调它。</summary>
    public void ReportWorkspaceProblem(string message) => AddAction(message, "workspace", message);

    string ISidebarHost.DefaultWorkspace => DefaultCwd();

    // ── IDetailsTabsHost：页签集合的终端实例与主区联动回到窗口 ──
    string IDetailsTabsHost.Cwd => Cwd;
    IReadOnlyList<TerminalTabRow> IDetailsTabsHost.TerminalTabs => Workbench.Terminals;
    string IDetailsTabsHost.ActiveTerminalId { get => Workbench.ActiveTerminalId; set => Workbench.SetActiveTerminal(value); }
    bool IDetailsTabsHost.PaneStateApplied { get => _paneStateApplied; set => _paneStateApplied = value; }
    bool IDetailsTabsHost.TerminalOpen { get => TerminalOpen; set => TerminalOpen = value; }
    int IDetailsTabsHost.AgentRunningCount => Workbench.AgentTerminalRunningCount;
    TerminalTabRow IDetailsTabsHost.CreateTerminalTab(string? title, TerminalProfileConfig? profile,
        IReadOnlyList<string>? restoreLines, string? tabId, string? tabColor, string? tabIcon) =>
        Workbench.CreateTerminalTab(title, profile, restoreLines, tabId, tabColor, tabIcon);
    void IDetailsTabsHost.EnsureTerminalStarted(TerminalTabRow row) => row.Terminal.EnsureStartedAsync();
    void IDetailsTabsHost.CloseTerminalTab(string? id) => Workbench.CloseTerminalTabCommand.Execute(id);
    void IDetailsTabsHost.ForceCloseTerminalTab(TerminalTabRow row) => Workbench.ForceCloseTerminalTab(row);
    void IDetailsTabsHost.CloseAllTerminalTabs() => Workbench.CloseAllTerminalTabs();
    void IDetailsTabsHost.RequestSourceControlRefresh() => _ = SourceControl.RefreshAsync();
    void IDetailsTabsHost.NotifyActiveTerminalChanged()
    {
        Workbench.NotifyActiveTerminalChanged();
        OnPropertyChanged(nameof(Terminal));
    }
    void IDetailsTabsHost.NotifyTerminalListsChanged()
    {
        Workbench.NotifyTerminalListsChanged();
        OnPropertyChanged(nameof(Terminal));
    }
    void IDetailsTabsHost.NotifyMainPanels() => NotifyMainPanels();
    void IDetailsTabsHost.ShowConversationPanel() => ShowMainPanel(MainPanel.Conversation);
    void IDetailsTabsHost.FlushTrajectoryIfDirty() => FlushTrajectoryIfDirty();

    /// <summary>起一个新 agent（新会话）。宿主在切到目标工作区之后调用。</summary>
    public void StartNewAgent() { StartTrace.Mark("session.start.new-agent"); _ = CreateSessionAsync(null); }

    /// <summary>点开某个 agent（会话）：同工作区直接换视图，别的工作区交给宿主切过去再激活。</summary>
    [RelayCommand]
    private void OpenAgent(SessionTabRow? agent)
    {
        if (agent is null) return;
        // 面板路由 §5.5：左栏会话入口先回 Conversation，再按原逻辑切视图。
        ShowMainPanel(MainPanel.Conversation);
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

    /// <summary>
    /// 手动切换一个会话的「已读 / 未读」（dsh 0.2.3-alpha.3「可在菜单或快捷键里标记已读 / 未读」）。
    /// 未读状态由运行时持有，行上的值每次刷新都从运行时重投影，所以只改行会被覆盖。
    /// </summary>
    [RelayCommand]
    private void ToggleSessionUnread(SessionTabRow? tab)
    {
        if (tab is null) return;
        var runtime = _sessionRuntimes.FirstOrDefault(r => r.LocalId == tab.LocalId);
        if (runtime is null) return;
        runtime.Unread = runtime.Unread > 0 ? 0 : 1;
        UpdateSessionTab(runtime);
        ShowToast(runtime.Unread > 0 ? "Marked unread" : "Marked read");
    }

    /// <summary>
    /// 停止某个工作区里所有运行中的 agent（折叠 rail 的工作区入口 / 展开态行的菜单）。
    /// 跨工作区的项交给宿主切过去再关，与 <see cref="CloseAgent"/> 同一条路径。
    /// </summary>
    [RelayCommand]
    private void StopWorkspaceAgents(WorkspaceRow? row)
    {
        if (row is null) return;
        var running = row.Agents.Where(a => a.IsBusy).ToList();
        if (running.Count == 0)
        {
            ShowToast("No running agent in this workspace");
            return;
        }
        foreach (var agent in running) CloseAgent(agent);
        ShowToast($"Stopped {running.Count} agents");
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

    // ── Inspector：报文检查器（实现见 InspectorViewModel，plan Phase 3 第 5 步） ──

    public InspectorViewModel Inspector { get; }

    public ObservableCollection<WireLine> WireLines => Inspector.WireLines;
    public ObservableCollection<InsChannelRow> InsChannels => Inspector.InsChannels;
    public ObservableCollection<InsKvRow> InsKv => Inspector.InsKv;
    public ObservableCollection<InsStepRow> InsSteps => Inspector.InsSteps;
    public ObservableCollection<LogRow> Diagnostics => Inspector.Diagnostics;

    /// <summary>可选主题包（进程级对象上的集合，切工作区不重建）。</summary>
    public ObservableCollection<string> ThemePacks => Theme.ThemePacks;

    /// <summary>主题包列表（带当前选中态，供菜单与设置页绑定）。</summary>
    public ObservableCollection<ThemePackOption> ThemePackOptions => Theme.ThemePackOptions;

    /// <summary>当前生效主题 id（内置 coax-dark / coax-light 或外部包 id）。</summary>
    public string ThemeId => Theme.ThemeId;

    public bool IsBuiltinDarkSelected => Theme.IsBuiltinDarkSelected;

    public bool IsBuiltinLightSelected => Theme.IsBuiltinLightSelected;

    /// <summary>页头 AGENT 下拉的候选：`~/.chatacp/agents.json` 的 `agents` 段（+ 本地覆盖项）。</summary>
    public ObservableCollection<AgentPreset> AgentOptions { get; } = [];

    /// <summary>
    /// 当前 diff 的扁平行快照（选区命令与注释锚点按它定位）。
    /// 增量同步进同一个集合：整份换 ItemsSource 会销毁并重建视口里的行容器，
    /// 比按行追加贵一个数量级（本机实测 5k 行 90ms vs 0.5ms）。同一条目缓存的列表直接跳过。
    /// </summary>
    public ObservableCollection<DiffLine> DiffLines { get; } = [];

    /// <summary>
    /// 并排 diff 视图的行序列（扁平列表，hunk 视图不用它）。
    /// 大列表整份换成新集合（一次属性变更）；小列表原地同步，保留行容器的复用。
    /// </summary>
    public ObservableCollection<DiffSplitRow> DiffSplitRows
    {
        get => _diffSplitRows;
        private set
        {
            if (ReferenceEquals(_diffSplitRows, value)) return;
            _diffSplitRows = value;
            OnPropertyChanged();
        }
    }

    private ObservableCollection<DiffSplitRow> _diffSplitRows = [];

    /// <summary>整篇文件视图的行序列（含未改动行，按需构建）；与 <see cref="DiffSplitRows"/> 互斥。</summary>
    public ObservableCollection<DiffSplitRow> DiffFullRows
    {
        get => _diffFullRows;
        private set
        {
            if (ReferenceEquals(_diffFullRows, value)) return;
            _diffFullRows = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDiffFullRows));
        }
    }

    private ObservableCollection<DiffSplitRow> _diffFullRows = [];

    /// <summary>已同步进集合的来源列表：同一条目切回来时内容完全一致，无需再次追加。</summary>
    internal IReadOnlyList<DiffLine>? DiffLinesSource { get; set; }

    internal IReadOnlyList<DiffSplitRow>? DiffSplitRowsSource { get; set; }

    internal IReadOnlyList<DiffSplitRow>? DiffFullRowsSource { get; set; }

    /// <summary>
    /// 整篇文件视图开关：默认整篇（含未改动行，打开 diff 就能看到文件全部代码），
    /// 点标题栏按钮切到「只看改动」按 hunk 审核。
    /// </summary>
    [ObservableProperty]
    private bool _diffFullFile = true;

    /// <summary>当前 diff 文件的着色语言键（TokenText 逐行走同一个分词器）。</summary>
    [ObservableProperty]
    private string _diffLanguage = "";

    /// <summary>整篇视图：左右两栏分别是修改前 / 修改后的完整正文（Markdown 也按原文并排）。</summary>
    public bool HasDiffFullRows => DiffFullFile && DiffFullRows.Count > 0;

    public bool HasDiffLanguage => DiffLanguage.Length > 0;

    /// <summary>标题栏切换钮文案：当前整篇就提示回到改动视图。</summary>
    public string DiffViewToggleText => DiffFullFile ? "Changes only" : "Full file";

    /// <summary>hunk 视图（含 hunk 卡或扁平改动行）在整篇文件模式下隐藏。</summary>
    public bool ShowDiffHunks => !DiffFullFile && HasDiffHunks;

    public bool ShowDiffSplitRows => !DiffFullFile && !HasDiffHunks;

    partial void OnDiffFullFileChanged(bool value)
    {
        OnPropertyChanged(nameof(DiffViewToggleText));
        if (SelectedDiffFile is { } entry) FillDiffView(entry);
        else
        {
            OnPropertyChanged(nameof(HasDiffFullRows));
            OnPropertyChanged(nameof(ShowDiffHunks));
            OnPropertyChanged(nameof(ShowDiffSplitRows));
        }
    }

    partial void OnDiffLanguageChanged(string value) => OnPropertyChanged(nameof(HasDiffLanguage));

    /// <summary>hunk 级视图：每块可单独接受 / 取消接受 / 还原（审核标记，不改 Git index）。</summary>
    public ObservableCollection<HunkRow> DiffHunks { get; } = [];

    public bool HasDiffHunks => DiffHunks.Count > 0;

    /// <summary>
    /// Diff 展示被截断时的说明（超大 diff 改用扁平虚拟化列表）；空串表示完整展示。
    /// </summary>
    [ObservableProperty]
    private string _diffDisplayNote = "";

    public bool HasDiffDisplayNote => DiffDisplayNote.Length > 0;

    partial void OnDiffDisplayNoteChanged(string value) => OnPropertyChanged(nameof(HasDiffDisplayNote));

    /// <summary>
    /// hunk 卡片视图的行数上限：卡内行列表不做虚拟化，超过后改用按行虚拟化的扁平列表。
    /// 200 行 ≈ 40ms 的首帧，且卡内行不虚拟化：切走时销毁整卡也要几十毫秒。
    /// </summary>
    private const int MaxDiffHunkLines = 200;

    /// <summary>探针读数：上次 <see cref="FillDiffView"/> 的 UI 线程耗时（不含 git / LCS）。</summary>
    internal double ProbeLastDiffFillMs { get; private set; }

    internal int ProbeLastDiffFillRows { get; private set; }

    /// <summary>探针读数：上次 <see cref="FillDiffView"/> 各阶段耗时（meta / lines / rows / notify / anchor）。</summary>
    internal string ProbeLastDiffPhases { get; private set; } = "";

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

    /// <summary>已构造的源代码管理面板（不触发懒加载）；布局保存只读已经存在的面板。</summary>
    internal SourceControlViewModel? SourceControlIfConstructed => _state.SourceControlIfConstructed;

    /// <summary>
    /// 恢复布局时把本工作区的源代码管理折叠 / 视图状态暂存到工作区状态，
    /// 等面板首次接线再灌进去（不为恢复布局提前把面板建出来）。
    /// </summary>
    internal ScmLayout? PendingScmLayout
    {
        set => _state.PendingScmLayout = value;
    }

    /// <summary>
    /// 当前终端页签的视图模型。终端是唯一可多实例的右栏 kind，每个页签一份独立 PTY；
    /// 未选中任何终端页签时回落到工作区自带的那个（详情见 <see cref="TerminalTabs"/>）。
    /// </summary>
    public TerminalViewModel Terminal => Workbench.ActiveTerminal ?? Runtime.Terminal;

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

    /// <summary>
    /// 右栏页签集合（plan §2.3）：状态、命令与刷新逻辑都在 <see cref="DetailsTabsViewModel"/>；
    /// 这里保留同名转发面，AXAML 绑定与探针读取不用改路径。
    /// </summary>
    public DetailsTabsViewModel Details { get; }

    public bool DetailsOpen { get => Details.DetailsOpen; set => Details.DetailsOpen = value; }

    public bool DetailsMaximized { get => Details.DetailsMaximized; set => Details.DetailsMaximized = value; }

    public int DetailsTab { get => Details.DetailsTab; set => Details.DetailsTab = value; }

    public bool DetailsPickerOpen { get => Details.DetailsPickerOpen; set => Details.DetailsPickerOpen = value; }

    public bool WorkbenchTabOpen { get => Details.WorkbenchTabOpen; set => Details.WorkbenchTabOpen = value; }

    public bool FilesTabOpen { get => Details.FilesTabOpen; set => Details.FilesTabOpen = value; }

    public bool InspectorTabOpen { get => Details.InspectorTabOpen; set => Details.InspectorTabOpen = value; }

    public bool SourceControlTabOpen { get => Details.SourceControlTabOpen; set => Details.SourceControlTabOpen = value; }

    public bool AgentRunsTabOpen { get => Details.AgentRunsTabOpen; set => Details.AgentRunsTabOpen = value; }

    public System.Collections.ObjectModel.ObservableCollection<DetailsTabRow> DetailsTabs => Details.DetailsTabs;

    // ── D1：主 / 副组分屏（拆出、并回、副组签条） ──
    public System.Collections.ObjectModel.ObservableCollection<DetailsTabRow> SecondaryTabs => Details.SecondaryTabs;

    public bool GroupSplit => Details.GroupSplit;

    public bool HasSecondaryTabs => Details.HasSecondaryTabs;

    public double GroupRatio => Details.GroupRatio;

    public bool ShowSecondaryFilesPanel => Details.ShowSecondaryFilesPanel;

    public bool ShowSecondaryTerminalPanel => Details.ShowSecondaryTerminalPanel;

    public bool ShowSecondaryAgentRunsPanel => Details.ShowSecondaryAgentRunsPanel;

    public bool ShowSecondarySourceControlPanel => Details.ShowSecondarySourceControlPanel;

    public IRelayCommand<string?> SplitDetailsTabCommand => Details.SplitDetailsTabCommand;

    public IRelayCommand MergeDetailsGroupsCommand => Details.MergeDetailsGroupsCommand;

    public IRelayCommand<string?> SelectSecondaryTabCommand => Details.SelectSecondaryTabCommand;

    public IRelayCommand<string?> CloseSecondaryTabCommand => Details.CloseSecondaryTabCommand;

    public bool ShowDetailsEmpty => Details.ShowDetailsEmpty;

    public bool ShowWorkbenchPanel => Details.ShowWorkbenchPanel;

    public bool ShowFilesPanel => Details.ShowFilesPanel;

    public bool ShowTerminalPanel => Details.ShowTerminalPanel;

    public bool ShowInspectorPanel => Details.ShowInspectorPanel;

    public bool ShowSourceControlPanel => Details.ShowSourceControlPanel;

    public bool ShowAgentRunsPanel => Details.ShowAgentRunsPanel;

    public bool ShowVpnPanel => Details.ShowVpnPanel;

    public bool HasAnyDetailsTab => Details.HasAnyDetailsTab;

    /// <summary>源代码管理页在 DetailsTab 序列里的下标（0 工作台 / 1 文件 / 2 终端 / 3 检查器 / 4 Agent 运行 / 5 源代码管理）。</summary>
    public const int SourceControlTabIndex = DetailsTabsViewModel.SourceControlTabIndex;

    /// <summary>agent 运行记录页的下标：枚举 <see cref="DetailsTabKind"/> 只声明到检查器，运行记录页复用同一个 int 空间。</summary>
    public const int AgentRunsTabIndex = DetailsTabsViewModel.AgentRunsTabIndex;

    public IRelayCommand ToggleDetailsCommand => Details.ToggleDetailsCommand;
    public IRelayCommand ToggleDetailsMaximizedCommand => Details.ToggleDetailsMaximizedCommand;
    public IRelayCommand<string?> OpenDetailsTabCommand => Details.OpenDetailsTabCommand;
    public IRelayCommand ToggleDetailsPickerCommand => Details.ToggleDetailsPickerCommand;
    public IRelayCommand<string?> SelectDetailsTabCommand => Details.SelectDetailsTabCommand;
    public IRelayCommand<string?> CloseDetailsTabCommand => Details.CloseDetailsTabCommand;
    public IRelayCommand<string?> CloseOtherDetailsTabsCommand => Details.CloseOtherDetailsTabsCommand;
    public IRelayCommand CloseAllDetailsTabsCommand => Details.CloseAllDetailsTabsCommand;

    public bool IsPaneTabOpen(int kind) => Details.IsPaneTabOpen(kind);

    public void SetPaneTabOpen(int kind, bool open) => Details.SetPaneTabOpen(kind, open);

    public void RefreshDetailsTabs() => Details.RefreshDetailsTabs();
    // ── 工作台（终端页签 / Agent 运行页）：实现见 WorkbenchViewModel，这里保留同名转发面 ──

    /// <summary>终端输出里的 path:line 链接（<c>path:line[:col]</c>）：宿主解析并打开。</summary>
    public event Action<string>? TerminalFileRefRequested;

    /// <summary>跨工作区跳转到某条运行记录（宿主负责先切工作区，再调 <see cref="FocusAgentTerminals"/>）。</summary>
    public event Action<string, string?>? AgentTerminalFocusRequested;

    /// <summary>条目输出抽屉刚展开：宿主据此把抽屉滚到底（逐条滚动条不在窗口 namescope 里）。</summary>
    public event Action<AgentTerminalEntry>? AgentTerminalDrawerOpened;

    public IReadOnlyList<TerminalProfileConfig> TerminalProfileChoices => Workbench.TerminalProfileChoices;

    public string DefaultTerminalProfileName => Workbench.DefaultTerminalProfileName;

    public string PendingCloseTerminalId
    {
        get => Workbench.PendingCloseTerminalId;
        set => Workbench.PendingCloseTerminalId = value;
    }

    public string PendingCloseTerminalText
    {
        get => Workbench.PendingCloseTerminalText;
        set => Workbench.PendingCloseTerminalText = value;
    }

    public bool HasPendingCloseTerminal => Workbench.HasPendingCloseTerminal;

    public IRelayCommand NewTerminalTabCommand => Workbench.NewTerminalTabCommand;
    public IRelayCommand NewTerminalTabWithProfileCommand => Workbench.NewTerminalTabWithProfileCommand;
    public IRelayCommand<string?> CloseTerminalTabCommand => Workbench.CloseTerminalTabCommand;
    public IRelayCommand ConfirmCloseTerminalCommand => Workbench.ConfirmCloseTerminalCommand;
    public IRelayCommand CancelCloseTerminalCommand => Workbench.CancelCloseTerminalCommand;

    public ObservableCollection<AgentTerminalEntry> AgentTerminalRuns => Workbench.AgentTerminalRuns;

    public int AgentTerminalRunningCount => Workbench.AgentTerminalRunningCount;

    public bool HasAgentTerminals => Workbench.HasAgentTerminals;

    public bool AgentTerminalsRunning => Workbench.AgentTerminalsRunning;

    public string AgentTerminalSummary => Workbench.AgentTerminalSummary;

    public IRelayCommand OpenAgentTerminalsCommand => Workbench.OpenAgentTerminalsCommand;
    public IRelayCommand<AgentTerminalEntry?> StopAgentTerminalCommand => Workbench.StopAgentTerminalCommand;
    public IRelayCommand<AgentTerminalEntry?> ToggleAgentTerminalOutputCommand => Workbench.ToggleAgentTerminalOutputCommand;
    public IRelayCommand ClearCompletedAgentTerminalsCommand => Workbench.ClearCompletedAgentTerminalsCommand;

    public void FocusAgentTerminals(string? entryId) => Workbench.FocusAgentTerminals(entryId);

    public void StopAgentRunPage() => Workbench.StopAgentRunPage();

    /// <summary>C-13：主题共享对象的变更转发（具名处理器，关窗时可按同一引用退订）。</summary>
    private void OnThemePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is { } name) OnPropertyChanged(name);
    }

    /// <summary>C-13：共享自动化表变更（具名处理器，关窗时可按同一引用退订）。</summary>
    private void OnAutomationSharedChanged()
    {
        // 共享表可能在调度线程变更：先回 UI 备好目标工作区状态，再刷新页面。
        if (_ui.CheckAccess()) SyncAutomationShared();
        else Post(SyncAutomationShared);
    }

    /// <summary>共享 cron 表变更后的 UI 收尾：补目标工作区状态 + 角标 / 页面刷新。</summary>
    private void SyncAutomationShared()
    {
        EnsureCronWorkspaceStates();
        RefreshAutomationBadge();
        RefreshAutomationTurnMarker();
        if (AutomationPage is { } page) page.RefreshCommand.Execute(null);
    }

    /// <summary>
    /// C-13：关窗收尾时退订静态事件并释放页面级的静态订阅，避免共享事件表留住整个窗口视图模型。
    /// </summary>
    public void DetachSharedEvents()
    {
        Theme.PropertyChanged -= OnThemePropertyChanged;
        AutomationService.ChangedShared -= OnAutomationSharedChanged;
        AutomationPage?.Dispose();
        QuickOpen?.Dispose();
    }

    public void CaptureTerminalRestore() => Workbench.CaptureTerminalRestore();

    public void RenameTerminalTab(string? id, string title) => Workbench.RenameTerminalTab(id, title);

    public void SetTerminalTabColor(string? id, string color) => Workbench.SetTerminalTabColor(id, color);

    public void SetTerminalTabIcon(string? id, string iconKey) => Workbench.SetTerminalTabIcon(id, iconKey);

    public void MoveTerminalTab(string? id, int targetIndex) => Workbench.MoveTerminalTab(id, targetIndex);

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

    /// <summary>构造期先摆出页签条；PTY 不在这里启动，等终端页签第一次可见时再 EnsureStarted。</summary>
    private void InitTerminalTabs() => Details.RefreshDetailsTabs();

    /// <summary>页签条整表刷新次数（探针用：拖动中缝的手势里不该出现整表替换）。</summary>
    internal static long DetailsTabRefreshes => DetailsTabsViewModel.DetailsTabRefreshes;

    // ── IWorkbenchHost：工作台的宿主回调落回窗口 ──
    IUiDispatcher IWorkbenchHost.Ui => _ui;
    IUiScheduler IWorkbenchHost.Scheduler => _scheduler;
    WorkspaceState IWorkbenchHost.State => _state;
    bool IWorkbenchHost.IsWindowActive => _window.IsActive;
    void IWorkbenchHost.RaiseAttentionWindowHint() =>
        _attention.FlashIfUnfocused(_window, FlashTaskbarEnabled && !Program.ShotQuiet);
    DetailsTabsViewModel IWorkbenchHost.Details => Details;
    string IWorkbenchHost.Cwd => Cwd;
    bool IWorkbenchHost.ShellIntegrationEnabled => ShellIntegrationEnabled;
    bool IWorkbenchHost.TerminalOpen { get => TerminalOpen; set => TerminalOpen = value; }
    bool IWorkbenchHost.IsBusy => IsBusy;
    SessionRuntime? IWorkbenchHost.ActiveSessionRuntime => _activeSession;
    string? IWorkbenchHost.ActiveSessionId => ActiveSessionId;
    string IWorkbenchHost.ActiveSessionTitle => ActiveSessionTitle;
    string? IWorkbenchHost.CwdOfWorkspace(string workspaceId) => Host?.Residents.Values
        .FirstOrDefault(s => string.Equals(s.WorkspaceId, workspaceId, StringComparison.Ordinal))?.Cwd;
    void IWorkbenchHost.RaiseTerminalFileRef(string reference) => TerminalFileRefRequested?.Invoke(reference);
    void IWorkbenchHost.RaiseAgentTerminalFocusRequested(string path, string? entryId) =>
        AgentTerminalFocusRequested?.Invoke(path, entryId);
    void IWorkbenchHost.RaiseAgentTerminalDrawerOpened(AgentTerminalEntry entry) =>
        AgentTerminalDrawerOpened?.Invoke(entry);
    void IWorkbenchHost.AppendToComposer(string text) => AppendToComposer(text);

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
            Workbench.CreateTerminalTab(terminalTitles is not null && i < terminalTitles.Count ? terminalTitles[i] : null,
                restoreLines: terminals > 0 ? TerminalRestoreStore.LoadFor(Cwd, id, i) : null,
                tabId: string.IsNullOrWhiteSpace(id) ? null : id,
                tabColor: terminalColors is not null && i < terminalColors.Count ? terminalColors[i] : null,
                tabIcon: terminalIcons is not null && i < terminalIcons.Count ? terminalIcons[i] : null);
        }
        // 多终端恢复：CreateTerminalTab 每次都把活动项改成刚建的那条，这里按布局里记的下标落回原位。
        if (terminals > 0)
        {
            var index = activeTerminal >= 0 && activeTerminal < Terminals.Count
                ? activeTerminal
                : Terminals.Count - 1;
            Workbench.ActiveTerminalId = Terminals[index].Id;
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
        IReadOnlyList<string>? terminalIcons = null, Services.PaneNode? paneTree = null)
    {
        ApplyPaneState(kinds, terminalTitles, activeTerminal, terminalIds, terminalColors, terminalIcons);
        Details.ApplyLayoutSelection(tab, open);
        // D1：主 / 副组分屏从 pane 树恢复（平铺 kinds 只兜底页签开合与终端集合）。
        if (paneTree is not null) Details.RestorePaneTree(paneTree);
    }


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
        for (var i = 0; i < Terminals.Count; i++) kinds.Add(2);
        if (InspectorTabOpen) kinds.Add(3);
        if (SourceControlTabOpen) kinds.Add(SourceControlTabIndex);
        if (AgentRunsTabOpen) kinds.Add(AgentRunsTabIndex);
        return kinds;
    }

    /// <summary>各终端页签的标题（顺序与 <see cref="Terminals"/> 一致），供布局清单落盘。</summary>
    public IReadOnlyList<string> TerminalTitlesSnapshot() =>
        Terminals.Select(t => string.IsNullOrEmpty(t.InitialTitle) ? t.Title : t.InitialTitle).ToList();

    /// <summary>各终端页签的稳定 id（顺序同上），文本恢复按它匹配。</summary>
    public IReadOnlyList<string> TerminalIdsSnapshot() => Terminals.Select(t => t.Id).ToList();

    /// <summary>各终端页签的颜色（空串 = 主题色），供布局清单落盘。</summary>
    public IReadOnlyList<string> TerminalColorsSnapshot() => Terminals.Select(t => t.Color).ToList();

    /// <summary>各终端页签的图标资源键（空串 = 默认图标）。</summary>
    public IReadOnlyList<string> TerminalIconsSnapshot() => Terminals.Select(t => t.IconKey).ToList();

    /// <summary>活动终端在 <see cref="Terminals"/> 里的下标；没有终端页签时返回 -1。</summary>
    public int ActiveTerminalIndex()
    {
        for (var i = 0; i < Terminals.Count; i++)
        {
            if (string.Equals(Terminals[i].Id, Workbench.ActiveTerminalId, StringComparison.Ordinal)) return i;
        }
        return Terminals.Count > 0 ? 0 : -1;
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
                "No Reviewer available: create a reviewer or designer+reviewer in the Workers panel; the goal will retry at the end of the next normal turn",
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
        TranscriptMarkdown.Append(sb, runtime?.Rows ?? Rows);
        return sb.ToString();
    }

    /// <summary>顶层自动化任务页是否占据主区（派生自主面板，窗口级）。</summary>
    public bool AutomationPageOpen => CurrentMainPanel == MainPanel.Automation;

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

    partial void OnSidePaneOpenChanged(bool value) => NotifyMainPanels();

    partial void OnTerminalOpenChanged(bool value) => NotifyMainPanels();

    private void NotifyMainPanels()
    {
        OnPropertyChanged(nameof(ShowDetailsEmpty));
        OnPropertyChanged(nameof(ShowWorkbenchPanel));
        OnPropertyChanged(nameof(ShowFilesPanel));
        OnPropertyChanged(nameof(ShowTerminalPanel));
        OnPropertyChanged(nameof(ShowInspectorPanel));
        OnPropertyChanged(nameof(ShowSourceControlPanel));
        OnPropertyChanged(nameof(ShowAgentRunsPanel));
        OnPropertyChanged(nameof(ShowVpnPanel));
        Workbench.RefreshAgentRunPage();
        SyncFilesPanelVisibility();
    }

    private bool _filesPanelVisible;

    /// <summary>
    /// 文件面板由隐藏变可见：补一次 Git 装饰。面板关着时 agent 写盘 / 外部 git 操作不会刷新徽章，
    /// 回到面板这一拍对齐一次（读取在后台线程，不卡切页）。
    /// </summary>
    private void SyncFilesPanelVisibility()
    {
        var visible = ShowFilesPanel;
        if (visible && !_filesPanelVisible && _state.FileTreeIfConstructed is { Loaded: true } tree)
            _ = tree.RefreshGitStatusAsync();
        _filesPanelVisible = visible;
    }

    /// <summary>收起 details 列（宽度归零、子树保持挂载）；再打开时回到上一个 tab。</summary>
    private void CloseMainPanels()
    {
        WorkbenchOpen = false;
        DetailsOpen = false;
    }

    [ObservableProperty]
    private ChangeEntry? _selectedDiffFile;

    /// <summary>从 Graph 打开的提交 diff；null 表示 Diff 左栏来自工作区（源代码管理 / 变更台账 / 现场 diff）。</summary>
    private CommitDiffSet? _commitDiffSet;

    /// <summary>Diff 标题前缀（历史提交时是「commit 短哈希 标题」；工作区来源为空）。</summary>
    private string _diffTitlePrefix = "";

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
        // 除「历史提交」自己的文件集之外的任何来源都结束提交上下文：标题前缀与 Files 页签入口
        // 都按来源重算，关弹窗 / 切工作区 / 点工作区文件都走这一处收口。
        if (!ReferenceEquals(files, _commitDiffSet?.Files))
        {
            _commitDiffSet = null;
            _diffTitlePrefix = "";
        }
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
    /// Graph 点提交：同一个 Diff 覆盖层，左侧文件列表换成本次提交的变更文件（先空着并提示加载中）。
    /// 标题前缀写「commit 短哈希 标题」，每条文件的标题都带它，避免被读成工作区未提交的改动。
    /// </summary>
    private void OpenCommitDiff(CommitDiffSet set)
    {
        _commitDiffSet = set;
        _diffTitlePrefix = "commit " + set.Title;
        SetDiffFiles(set.Files);
        SelectedDiffFile = null;
        DiffOpen = true;
        DiffTitle = _diffTitlePrefix;
        DiffDisplayNote = set.Loaded ? "" : "Loading commit changes…";
        NotifyDiffOpenInFilesState();
    }

    /// <summary>提交的文件列表已到：空提交 / merge 给空态说明，否则选中第一条（右侧按需生成 diff）。</summary>
    private void ApplyCommitDiffLoaded(CommitDiffSet set)
    {
        if (!ReferenceEquals(_commitDiffSet, set)) return;
        if (set.Files.Count == 0)
        {
            DiffDisplayNote = "This commit has no file changes (merge commit or empty commit).";
            DiffTitle = _diffTitlePrefix;
            NotifyDiffOpenInFilesState();
            return;
        }
        DiffDisplayNote = "";
        SelectedDiffFile = set.Files[0];
        NotifyDiffOpenInFilesState();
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
        static string KeyOf(ChangeEntry entry) =>
            (entry.IsStaged ? "staged:" : "unstaged:") + (entry.GitPath.Length > 0 ? entry.GitPath : entry.Path);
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

    public AsyncRelayCommand NewSessionCommand { get; }

    public AsyncRelayCommand RestartCommand { get; }

    public AsyncRelayCommand ExportCommand { get; }

    public AsyncRelayCommand RefreshHistoryCommand { get; }

    [ObservableProperty]
    private string _statusText = "No open session";

    /// <summary>
    /// 状态胶囊悬停：会话状态 + MCP 服务清单（nx `statusBarTooltip.ts` 的
    /// 「MCP 服务（N）」行）。状态词本身留在胶囊上，长清单只进 tooltip。
    /// </summary>
    public string StatusTip
    {
        get
        {
            var tip = _state.Runtime is not { Mcp.Running: true } runtime
                ? StatusText + Environment.NewLine + "MCP servers (0): not started"
                : StatusText + Environment.NewLine
                    + $"MCP servers ({runtime.Mcp.Endpoints.Count}): " + string.Join(", ",
                        runtime.Mcp.Endpoints.Select((_, i) => i switch
                        {
                            0 => "chatacp-tools",
                            1 => "chatacp-context",
                            2 => "chatacp-workers",
                            _ => "chatacp-todo",
                        }));
            // leader 共享实例的连接状态只在日志里看不到，补进悬停提示（审计 D-20）。
            if (_state.ActiveSession is { } leaderSession
                && leaderSession.Session?.LeaderAddress is { Length: > 0 } address)
                tip += Environment.NewLine + "Leader shared instance: " + address + LeaderOwnerText(leaderSession);
            return tip;
        }
    }

    /// <summary>
    /// leader 属主（审计 D-20）：属主窗口 id 不只留在日志里，状态悬停提示直接给出
    /// 「本窗口属主 / 属主窗口 X / 接管请求来自 X」。
    /// </summary>
    private string LeaderOwnerText(SessionRuntime runtime)
    {
        var store = runtime.LeaderClaims ?? runtime.Workspace?.LeaderClaims ?? _state.LeaderClaims;
        var sessionId = runtime.Session!.SessionId;
        var cwd = runtime.LeaderClaimCwd ?? runtime.Session!.LoadedCwd ?? runtime.Session!.Cwd;
        if (store is null || string.IsNullOrEmpty(sessionId)) return "";
        try
        {
            var claim = store.Read(sessionId, cwd);
            if (claim?.Takeover is { } takeover && takeover.ByWindowId != store.WindowId)
                return "; takeover requested by window " + takeover.ByWindowId;
            if (claim?.Owner is { } owner)
                return owner.WindowId == store.WindowId
                    ? "; owner: this window"
                    : $"; owner window {owner.WindowId} (this window only subscribes)";
            return "; owner not registered";
        }
        catch (Exception ex)
        {
            return "; failed to read owner: " + ex.Message;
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
    private string _statusPill = "Ready";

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

    /// <summary>主题包背景图（位图；无包时为 null）。</summary>
    public object? Wallpaper => Theme.Wallpaper;

    public double WallpaperOpacity => Theme.WallpaperOpacity;

    /// <summary>壁纸画刷：nx 的 `background-size:cover` + `background-position:focusX% focusY%`。</summary>
    public object? WallpaperBrush => Theme.WallpaperBrush;

    public double WallpaperWashOpacity => Theme.WallpaperWashOpacity;

    /// <summary>
    /// 工作台的独立资源字典（nx <c>theme.workersUiTheme</c>）：宿主把它挂到工作台面板的
    /// <c>Resources</c> 上，该子树里的 <c>Coax*</c> 令牌整体改从工作台主题包解析。
    /// </summary>
    public object? WorkersResources => Theme.WorkersResources;

    /// <summary>工作台主题包的背景图（与整窗壁纸各自独立）。</summary>
    public object? WorkersWallpaper => Theme.WorkersWallpaper;

    public object? WorkersWallpaperBrush => Theme.WorkersWallpaperBrush;

    public double WorkersWallpaperOpacity => Theme.WorkersWallpaperOpacity;

    public double WorkersWallpaperWashOpacity => Theme.WorkersWallpaperWashOpacity;

    /// <summary>
    /// 主区壁纸层下的不透明底：取主区主题包（workersUiTheme）的底色，把窗口级（侧栏主题包）
    /// 的底色挡住 —— 右侧所有页面共用这套底，与 nx 编辑器 webview 独立取 workersUiTheme 同构。
    /// </summary>
    public object? WorkersBgBrush => Theme.WorkersBgBrush;

    /// <summary>
    /// 主区洗色画刷：与 <c>CoaxWashBrush</c> 同一配方，但取主区主题包（workersUiTheme）的底色 ——
    /// 主区壁纸层在公共资源树之外，DynamicResource 拿不到工作台包的画刷，由主题对象直接构造。
    /// </summary>
    public object? WorkersWashBrush => Theme.WorkersWashBrush;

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
    public void UpdateChatWallpaperGeometry(double width, double height) => Theme.UpdateChatWallpaperGeometry(width, height);

    /// <summary>主区壁纸视口重算（右侧面板共用一张 workersUiTheme 背景图）。</summary>
    public void UpdateMainWallpaperGeometry(double width, double height) => Theme.UpdateMainWallpaperGeometry(width, height);

    [ObservableProperty]
    private string _usageText = "";

    /// <summary>
    /// 输入栏上下文用量 hover 面板是否展开。视图在鼠标进入环后延迟置 true，
    /// 移出立即置 false；浮层带按环的右缘定位（窄窗夹取 / 上方不够时翻到下方）。
    /// </summary>
    [ObservableProperty]
    private bool _contextPanelOpen;

    // ── Inspector 头 / 详情卡（实现见 InspectorViewModel） ──

    public string InsStateText { get => Inspector.InsStateText; set => Inspector.InsStateText = value; }
    public string InsStateKey { get => Inspector.InsStateKey; set => Inspector.InsStateKey = value; }
    public string InsCountsText { get => Inspector.InsCountsText; set => Inspector.InsCountsText = value; }
    public string InsRunName { get => Inspector.InsRunName; set => Inspector.InsRunName = value; }
    public string InsRunMeta { get => Inspector.InsRunMeta; set => Inspector.InsRunMeta = value; }
    public InsChannelRow? SelectedInsChannel { get => Inspector.SelectedInsChannel; set => Inspector.SelectedInsChannel = value; }
    public string InsFooterNote { get => Inspector.InsFooterNote; set => Inspector.InsFooterNote = value; }
    public bool HasInsTimelineMore { get => Inspector.HasInsTimelineMore; set => Inspector.HasInsTimelineMore = value; }
    public bool HasInsSelection => Inspector.HasInsSelection;
    public bool NoInsSelection => Inspector.NoInsSelection;
    public bool InsStateOk => Inspector.InsStateOk;
    public bool InsStateRunning => Inspector.InsStateRunning;
    public bool InsStateError => Inspector.InsStateError;
    public bool InsTimelineEmpty => Inspector.InsTimelineEmpty;
    public bool HasInsEvents => Inspector.HasInsEvents;
    public string InsArchiveText => Inspector.InsArchiveText;
    public IRelayCommand<InsChannelRow?> SelectInsChannelCommand => Inspector.SelectInsChannelCommand;
    public IRelayCommand RefreshInspectorCommand => Inspector.RefreshInspectorCommand;
    public IRelayCommand ClearInsChannelCommand => Inspector.ClearInsChannelCommand;
    public IRelayCommand CopyInsTimelineCommand => Inspector.CopyInsTimelineCommand;
    public IRelayCommand OpenInsArchiveCommand => Inspector.OpenInsArchiveCommand;

    /// <summary>用量条轨宽（由视图 SizeChanged 回读）：UI 框架无百分比宽度绑定。</summary>
    [ObservableProperty]
    private double _insUsageTrackWidth;

    /// <summary>额度未知时 nx 用 `.ins-usage-fill[data-pct=unknown]{width:100%;opacity:.35}`。</summary>
    [ObservableProperty]
    private bool _insUsageUnknown = true;

    [ObservableProperty]
    private string _quotaText = "Not connected";

    /// <summary>额度胶囊的悬停说明：胶囊只留「档位 · 已用 % · 重置倒计时」，
    /// 计费周期类型（周 / 月 / 日额度）这类细节放这里，避免页头出现第二枚长胶囊。</summary>
    [ObservableProperty]
    private string _quotaTooltip = "Subscription usage: read after the agent starts";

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
        ShowToast("Loaded into the input; edit and send");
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
        ShowToast("Copied to clipboard");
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
        ShowToast("Copied JSON");
    }

    /// <summary>工具输出全文浮层（「查看全文」）：内联段按字符上限渲染，完整正文在这里滚动查看。</summary>
    [ObservableProperty]
    private bool _toolOutputOpen;

    [ObservableProperty]
    private string _toolOutputTitle = "";

    [ObservableProperty]
    private string _toolOutputText = "";

    /// <summary>工具输出全文的分块投影（浮层按块虚拟化排版）；全文仍以 <see cref="ToolOutputText"/> 为准。</summary>
    private readonly BulkObservableCollection<TextChunk> _toolOutputChunks = new();

    public BulkObservableCollection<TextChunk> ToolOutputChunks => _toolOutputChunks;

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
        _toolOutputChunks.ReplaceAll(TextChunk.Split(text));
        ToolOutputOpen = true;
    }

    [RelayCommand]
    private void CopyToolOutput()
    {
        if (ToolOutputText.Length == 0) return;
        CopyRequested?.Invoke(ToolOutputText);
        ShowToast("Copied full output");
    }

    /// <summary>工具批组头的「复制本组摘要」（标签 + 成员标题与状态）。</summary>
    [RelayCommand]
    private void CopyToolBatch(ToolBatchRow? row)
    {
        if (row is null || row.Items.Count == 0) return;
        CopyRequested?.Invoke(row.CopyText);
        ShowToast("Copied group summary");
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

    /// <summary>回合快照 diff 的分块投影（浮层按块虚拟化排版）；全文仍以 <see cref="TurnHistoryDiff"/> 为准。</summary>
    private readonly BulkObservableCollection<TextChunk> _turnHistoryDiffChunks = new();

    public BulkObservableCollection<TextChunk> TurnHistoryDiffChunks => _turnHistoryDiffChunks;

    partial void OnTurnHistoryDiffChanged(string value)
    {
        OnPropertyChanged(nameof(HasTurnHistoryDiff));
        _turnHistoryDiffChunks.ReplaceAll(TextChunk.Split(value));
    }

    /// <summary>暂停记录：暂停后新回合不再进影子仓库，已有记录仍可查看 / 恢复。</summary>
    [ObservableProperty]
    private bool _turnHistoryPaused;

    public string TurnHistoryPauseText => TurnHistoryPaused ? "Resume recording" : "Pause recording";

    partial void OnTurnHistoryPausedChanged(bool value)
    {
        Runtime.TurnHistory.Paused = value;
        OnPropertyChanged(nameof(TurnHistoryPauseText));
    }

    partial void OnTurnHistoryOpenChanged(bool value) => NotifyOverlayState();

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
        SourceControl.Confirm("Clear all turn snapshots?",
            $"This deletes all turn snapshots in this workspace ({service.Root}) and cannot be undone.",
            async () =>
            {
                await service.ClearAsync().ConfigureAwait(false);
                Post(() =>
                {
                    TurnHistoryRows.Clear();
                    SelectedTurnHistory = null;
                    TurnHistoryDiff = "";
                    TurnHistoryOpen = false;
                    ShowToast("Cleared all turn snapshots");
                });
            });
    }

    /// <summary>空态建议（nx `.suggestion-chip`：点一下把文本填进输入框，由用户决定是否发送）。</summary>
    public IReadOnlyList<string> EmptySuggestions { get; } =
    [
        "Survey this repository and point out the most valuable change to make first",
        "Explain the recent changes and call out the risks",
        "Write and run a workflow script (requires an existing workflow setup in the workspace)",
    ];

    [RelayCommand]
    private void UseSuggestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        InputText = text;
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

    public string ToggleText => Editing ? "Done" : "Edit";

    public string Preview
    {
        get
        {
            var t = (Text ?? "").Replace("\r", " ").Replace("\n", " ");
            var tight = System.Text.RegularExpressions.Regex.Replace(t, "\\s+", " ").Trim();
            return GraphemeTruncation.Truncate(tight, 60, "...");
        }
    }

    public MainWindowViewModel? Owner { get; init; }

    [RelayCommand]
    private void ToggleEdit() => Editing = !Editing;

    [RelayCommand]
    private void Remove() => Owner?.RemoveQueued(this);
}
