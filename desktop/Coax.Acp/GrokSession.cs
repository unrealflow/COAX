using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp.Leader;

namespace Coax.Acp;

/// <summary>Result of <see cref="GrokSession.CompactAsync"/>: terminal unsupported vs transient failure.</summary>
public enum GrokCompactOutcome
{
    Compacted,
    Unsupported,
    Failed,
}

public sealed class GrokSessionOptions
{
    public required string Cwd { get; init; }
    public string? ExecutablePath { get; init; }
    public string? Model { get; init; }
    public string? ReasoningEffort { get; init; }

    /// <summary>
    /// 是否向 grok agent 传 <c>--always-approve</c>（B1-A：缺省 <c>false</c>）。
    /// 窗口会话由显式策略 <c>!ApprovalAskMode</c> 决定，未显式设置的会话不再隐式跳过权限请求。
    /// </summary>
    public bool AlwaysApprove { get; init; }

    public IReadOnlyList<string> ExtraArgs { get; init; } = [];

    /// <summary>逐字命令行（agent 预设）：非空时按原样 spawn，不再拼 grok 的开关组合。</summary>
    public string? CommandOverride { get; init; }

    /// <summary><see cref="CommandOverride"/> 生效时的完整参数表。</summary>
    public IReadOnlyList<string> ArgsOverride { get; init; } = [];

    public int MaxMcpOutputBytes { get; init; } = 10 * 1024 * 1024;
    public IReadOnlyDictionary<string, string> ExtraEnv { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<string> WorkspaceRoots { get; init; } = [];

    /// <summary>
    /// ACP 反向 fs 总开关。需求 2（2026-12-04）起 Grok 预设默认关闭：initialize 不声明
    /// readTextFile / writeTextFile，Grok 走自己的文件工具并回报结果；关闭时反向请求返回明确错误。
    /// </summary>
    public bool FsBridgeEnabled { get; init; } = true;

    /// <summary>反向 fs 的读 / 写能力位；默认跟随 <see cref="FsBridgeEnabled"/>（per-agent 可单开一侧）。</summary>
    public bool? FsBridgeRead { get; init; }

    public bool? FsBridgeWrite { get; init; }

    public bool FsReadEnabled => FsBridgeEnabled && (FsBridgeRead ?? true);

    public bool FsWriteEnabled => FsBridgeEnabled && (FsBridgeWrite ?? true);

    /// <summary>fs 写身份：hub（主会话）| worker（受 duty 门闩）。</summary>
    public string FsRole { get; init; } = "hub";

    /// <summary>fs 写职责（Role=worker 时生效）。</summary>
    public string FsDuty { get; init; } = "developer";

    public bool TerminalBridgeEnabled { get; init; } = true;

    /// <summary>反向终端桥显式 shell 策略：默认关闭，<c>shell=true</c> 被拒绝（按 argv 直接执行）。</summary>
    public bool TerminalAllowShell { get; init; }

    /// <summary>
    /// 反向终端桥显式允许的 env 扩展键（白名单之外，B1-A）：默认空，只允许
    /// <see cref="GrokTerminalPolicy"/> 白名单里的显示 / 本地化键。
    /// </summary>
    public IReadOnlySet<string>? TerminalEnvAllow { get; init; }

    /// <summary>窗口级 agent 终端注册表；null 时 ACP 终端不产生任何 UI 条目（旧行为）。</summary>
    public IAgentTerminalSink? TerminalSink { get; init; }

    /// <summary>终端条目归属的工作区（窗口级注册表按它做分组与跳转）。</summary>
    public string? TerminalWorkspaceId { get; init; }

    public string? TerminalWorkspaceName { get; init; }

    public bool WriteGuardEnabled { get; init; } = true;
    public bool PreserveEol { get; init; } = true;

    public int InitializeTimeoutMs { get; init; } = 60_000;
    public int NewSessionTimeoutMs { get; init; } = 120_000;

    /// <summary>
    /// <c>session/load</c> 的等待上限（毫秒，&lt;=0 不放超时）。回放耗时与历史长度成正比：
    /// 实测 80 MB / 1.6 万条的会话就要 ~50 s，24 万条级别的会话在这台机器上可以到分钟级。
    /// 用建会话的 120 s 去卡 load，慢机器 / 大会话会在回放中途被判超时，随即回退 <c>session/new</c>，
    /// 而回放更新还在继续到达 —— 用户看到的是「载入卡死」并且历史混进新会话。
    /// 所以 load 默认不设上限：agent 退出会让 pending 请求失败，关窗也会结束它。
    /// </summary>
    public int LoadSessionTimeoutMs { get; init; }
    /// <summary>
    /// stdin EOF 之后等 agent 自己退出的宽限（毫秒）。超时即强杀整树，所以这个值直接决定
    /// 关窗收尾的等待上限：800 ms 足够 agent 收尾一轮写盘，再慢的进程由 KillTree 兜底。
    /// </summary>
    public int StopGraceMs { get; init; } = 800;

    public string ClientName { get; init; } = "coax-desktop";
    public string ClientVersion { get; init; } = "0.1.0";

    /// <summary>
    /// agent 进程由 <c>Coax.AcpHost</c> 子进程持有，本进程只走命名管道（§4-7 进程边界）。
    /// 宿主不可用时回退同进程 stdio，不把进程隔离做成启动失败。
    /// </summary>
    public bool HostTransport { get; init; }

    /// <summary>
    /// 尝试接入已运行的 Grok leader（共享 agent 后端），失败回退 stdio。
    /// <para>
    /// 默认 <c>true</c>：与 ChatACP 对齐——<c>agents.json</c> 里 grok 预设是
    /// <c>serverMode: "leader"</c>，ChatACP 的 primary 与 worker 都走同一条 leader 通道
    /// （<c>agent.ts</c> 的 <c>wantLeader</c> 没有任何 worker 例外），COAX 不允许某条入口
    /// 静默退化成「再起一个 stdio 单实例」。需要独占进程的路径（mock agent、逐字命令行
    /// 预设 kimi/codex…、自检里指向 mock 可执行文件的会话）必须显式写 <c>false</c>。
    /// </para>
    /// 会话归属仲裁由桌面端负责；这里只负责发现端点与接管通道。
    /// </summary>
    public bool LeaderEnabled { get; init; } = true;

    /// <summary>显式 leader 管道（<c>\\.\pipe\grok-leader-…</c> 或裸名）；null → 自动发现。</summary>
    public string? LeaderPipe { get; init; }

    /// <summary>显式 leader socket 路径（<c>~/.grok/leader.sock</c>）；null → 默认路径推导。</summary>
    public string? LeaderSocket { get; init; }

    /// <summary>leader 连接与握手的总预算；超时按「没有 leader」回退 stdio。</summary>
    public int LeaderConnectTimeoutMs { get; init; } = 12_000;

    /// <summary>没有可接入 leader 时 detached 拉起 <c>grok agent leader</c>（ChatACP leaderAutoStart）。</summary>
    public bool LeaderAutoStart { get; init; } = true;

    /// <summary>拉起 leader 后等端点可达的总预算（ChatACP leaderStartTimeoutMs，默认 120s）。</summary>
    public int LeaderStartTimeoutMs { get; init; } = 120_000;

    /// <summary>发现用的 home 目录（诊断 / 自检隔离；null = 当前用户）。</summary>
    public string? LeaderDiscoveryHome { get; init; }

    /// <summary>是否把本机已绑定的 grok-leader 管道算进候选（诊断 / 自检可关）。</summary>
    public bool LeaderDiscoveryIncludeBoundPipes { get; init; } = true;

    public Action<string>? Log { get; init; }
    public TranscriptRecorder? Transcript { get; init; }

    /// <summary>
    /// 同一份启动配置换一条日志出口：会话被回收后按原配置恢复时复用（模型 / 强度 / 参数 / 环境 /
    /// 能力位都保持原样），只把日志接回当前的输出面。
    /// </summary>
    public GrokSessionOptions WithLog(Action<string>? log) => Clone(log, ExtraEnv);

    /// <summary>在原有 ExtraEnv 上合并额外环境变量（B1-3 / S-09：TODO 专用桥 URL 与凭据）。</summary>
    public GrokSessionOptions WithExtraEnv(IReadOnlyDictionary<string, string> extraEnv)
    {
        var merged = new Dictionary<string, string>(ExtraEnv, StringComparer.Ordinal);
        foreach (var kv in extraEnv) merged[kv.Key] = kv.Value;
        return Clone(Log, merged);
    }

    private GrokSessionOptions Clone(Action<string>? log, IReadOnlyDictionary<string, string> env) => new()
    {
        Cwd = Cwd,
        ExecutablePath = ExecutablePath,
        Model = Model,
        ReasoningEffort = ReasoningEffort,
        AlwaysApprove = AlwaysApprove,
        ExtraArgs = ExtraArgs,
        CommandOverride = CommandOverride,
        ArgsOverride = ArgsOverride,
        MaxMcpOutputBytes = MaxMcpOutputBytes,
        ExtraEnv = env,
        WorkspaceRoots = WorkspaceRoots,
        FsBridgeEnabled = FsBridgeEnabled,
        FsBridgeRead = FsBridgeRead,
        FsBridgeWrite = FsBridgeWrite,
        FsRole = FsRole,
        FsDuty = FsDuty,
        TerminalBridgeEnabled = TerminalBridgeEnabled,
        TerminalAllowShell = TerminalAllowShell,
        TerminalEnvAllow = TerminalEnvAllow,
        TerminalSink = TerminalSink,
        TerminalWorkspaceId = TerminalWorkspaceId,
        TerminalWorkspaceName = TerminalWorkspaceName,
        WriteGuardEnabled = WriteGuardEnabled,
        PreserveEol = PreserveEol,
        InitializeTimeoutMs = InitializeTimeoutMs,
        NewSessionTimeoutMs = NewSessionTimeoutMs,
        LoadSessionTimeoutMs = LoadSessionTimeoutMs,
        StopGraceMs = StopGraceMs,
        ClientName = ClientName,
        ClientVersion = ClientVersion,
        HostTransport = HostTransport,
        LeaderEnabled = LeaderEnabled,
        LeaderPipe = LeaderPipe,
        LeaderSocket = LeaderSocket,
        LeaderConnectTimeoutMs = LeaderConnectTimeoutMs,
        LeaderAutoStart = LeaderAutoStart,
        LeaderStartTimeoutMs = LeaderStartTimeoutMs,
        LeaderDiscoveryHome = LeaderDiscoveryHome,
        LeaderDiscoveryIncludeBoundPipes = LeaderDiscoveryIncludeBoundPipes,
        Log = log,
        Transcript = Transcript,
    };
}

/// <summary>
/// 单个 Grok ACP 会话：spawn <c>grok agent stdio</c>，跑 initialize / session/new /
/// session/prompt，处理 <c>session/update</c> 与 <c>_x.ai/*</c> 通知，并回答反向请求
/// （fs / terminal / permission / elicitation）。
/// 复用 Core 的 <see cref="AcpClient"/>（JSON-RPC over stdio、进程树终止止、stderr 排空）。
/// </summary>
public sealed class GrokSession : IAsyncDisposable
{
    private readonly GrokSessionOptions _options;
    private AcpClient _client = new();
    private readonly GrokFsBridge? _fs;
    private readonly GrokTerminalBridge? _terminal;
    private readonly TranscriptRecorder _transcript;
    private LeaderDuplex? _leaderDuplex;
    private string? _leaderAddress;
    private bool _leaderAttached;
    private bool _leaderLost;
    private volatile bool _intentionalStop;
    private volatile bool _suppressReplayFrames;

    // §4-7：agent 由外部宿主持有。宿主进程意外退出时界面进程仍在，
    // 按退避重启宿主并 session/load 回原会话；会话 id 与 MCP 声明要留到恢复时复用。
    private bool _hostTransportActive;
    private bool _hostLost;
    private Task? _hostRecoverTask;
    private IReadOnlyList<JsonObject>? _sessionMcpServers;

    /// <summary>
    /// 重连成功后回放尾帧的静默窗口（固定 2 s）：<c>session/load</c> 的响应先回来，
    /// 回放通知随后才到；只认「抑制标志」会让这段尾帧当成实时更新。新的 live 回合开始时清零。
    /// 实时帧不再顺延窗口；总上限 10 s 兜住恢复抖动。
    /// </summary>
    private long _replaySettleUntil;

    /// <summary>静默窗总上限的截止时刻：首次置位起算，窗口反复置位也不能越过。</summary>
    private long _replaySettleCap;

    private const int ReplaySettleMs = 2_000;
    private const int ReplaySettleMaxMs = 10_000;

    /// <summary>测试缝：回放静默窗时钟（生产为 null，使用 Environment.TickCount64）。</summary>
    internal static Func<long>? TickCountForTest;

    /// <summary>测试缝：宿主恢复连接钩子（生产为 null，走真实 <see cref="AcpHostTransport.ConnectAsync"/>）。</summary>
    internal static Func<GrokLaunchProfile, CancellationToken, Task<IAcpDuplex>>? HostConnectForTest;

    private static long ReplayNow => TickCountForTest?.Invoke() ?? Environment.TickCount64;
    private readonly object _reconnectGate = new();
    private Task? _reconnectTask;
    private CancellationTokenSource? _reconnectCts;

    private sealed class PendingInteraction(string? toolCallId)
    {
        public string? ToolCallId { get; } = toolCallId;
        public TaskCompletionSource<object?> Dismissed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<object?> Completion { get; set; } = Task.FromResult<object?>(null);
    }

    private readonly Dictionary<string, PendingInteraction> _pendingInteractions =
        new(StringComparer.Ordinal);
    private readonly object _interactionGate = new();
    private readonly CancellationTokenSource _sessionCts = new();

    public GrokSession(GrokSessionOptions options)
    {
        _options = options;
        _transcript = options.Transcript ?? new TranscriptRecorder();

        if (options.FsReadEnabled || options.FsWriteEnabled)
        {
            _fs = new GrokFsBridge(options.Cwd)
            {
                WorkspaceRoots = options.WorkspaceRoots,
                Role = options.FsRole,
                Duty = options.FsDuty,
                GuardEnabled = options.WriteGuardEnabled,
                PreserveEol = options.PreserveEol,
                Log = options.Log,
            };
            _fs.FileWritten += e => FileWritten?.Invoke(e);
        }

        if (options.TerminalBridgeEnabled)
        {
            _terminal = new GrokTerminalBridge
            {
                Cwd = options.Cwd,
                AllowShell = options.TerminalAllowShell,
                ExtraAllowedEnvKeys = options.TerminalEnvAllow,
                Log = options.Log,
                Sink = options.TerminalSink,
                WorkspaceId = options.TerminalWorkspaceId,
                WorkspaceName = options.TerminalWorkspaceName,
            };

        }
    }

    // ───────────────────────────── 状态 ─────────────────────────────

    public GrokInitializeResult? InitializeResult { get; private set; }

    public IReadOnlyList<GrokModelInfo> Models { get; private set; } = [];

    /// <summary>当前模型 id（initialize / session/new / set_model / 厂商 models 更新上报）。</summary>
    public string? CurrentModelId { get; private set; }

    /// <summary>会话模式（<c>session/new</c> 的 <c>modes</c>；nx 的 MODE 下拉数据源）。</summary>
    public IReadOnlyList<GrokSessionMode> Modes { get; private set; } = [];

    /// <summary>当前模式 id（<c>current_mode_update</c> 通知会改写）。</summary>
    public string? CurrentModeId { get; private set; }

    /// <summary>会话级配置项（<c>configOptions</c>：reasoning_effort 等的当前值）。</summary>
    public IReadOnlyList<GrokConfigOption> ConfigOptions { get; private set; } = [];

    public string? SessionId { get; private set; }

    private readonly List<string> _sessionIds = [];

    /// <summary>
    /// 本连接上已创建的会话 id（ACP 允许一条 stdio 连接承载多个会话）。
    /// 与 nx 的 worker 会话标签页同源：一个 worker 进程可以有多个会话，焦点在其中切换。
    /// </summary>
    public IReadOnlyList<string> SessionIds
    {
        get
        {
            lock (_sessionIds) return [.. _sessionIds];
        }
    }

    /// <summary>把焦点切到某个已创建的会话：后续 prompt / cancel / set_model 都打给它（nx 的 focusSession）。</summary>
    public bool ActivateSession(string sessionId)
    {
        lock (_sessionIds)
        {
            if (!_sessionIds.Contains(sessionId)) return false;
        }

        SessionId = sessionId;
        Emit($"session/focus -> {sessionId}");
        return true;
    }

    public string Cwd => _options.Cwd;

    /// <summary>
    /// <c>session/load</c> 成功后实际使用的 cwd（summary.json 里记的形态）；未载入 / 已回退
    /// <c>session/new</c> 时为 null。leader claim 必须按这个 cwd 建键，否则跨工作区载入同一
    /// 会话时两个窗口会各写一份 owner（2026-12-01 审计 D-04）。
    /// </summary>
    public string? LoadedCwd { get; private set; }

    public int? ProcessId => _client.Pid;

    /// <summary>接入共享 leader 时为管道地址；本地 stdio 会话为 null。</summary>
    public string? LeaderAddress => _leaderAddress;

    /// <summary>当前是否由 leader 共享实例承载（断线走重连而非进程退出）。</summary>
    public bool LeaderAttached => _leaderAttached;

    /// <summary>leader 重连后的 session/load 重放窗口：重放帧只做日志，不再触达 UI 与回合结算。</summary>
    public bool IsReplayingFrames => _suppressReplayFrames;

    public bool IsAlive => _client.IsAlive;

    public TranscriptRecorder Transcript => _transcript;

    public GrokFsBridge? FsBridge => _fs;

    public GrokTerminalBridge? TerminalBridge => _terminal;

    public string? StderrTail => _client.StderrTail;

    /// <summary>报文抓取钩子（透传到 AcpClient）：诊断与 Inspector（§4.13）共用。</summary>
    public Action<string, string>? WireTap
    {
        get => _client.WireTap;
        set => _client.WireTap = value;
    }

    public GrokLaunchProfile? LaunchProfile { get; private set; }

    // ───────────────────────────── 事件 ─────────────────────────────

    /// <summary>流式会话更新（文本块、思考块、工具行、计划、命令表、用量）。</summary>
    public event Action<GrokUpdate>? Update;

    /// <summary><c>_x.ai/session_notification</c>（回合生命周期、用量、模型切换）。</summary>
    public event Action<GrokSessionNotification>? SessionNotification;

    /// <summary>其它 <c>_x.ai/*</c> 通知原样透出（未识别的软处理，UI 与日志可选消费）。</summary>
    public event Action<string, JsonObject>? VendorNotification;

    /// <summary>模型列表变化（<c>_x.ai/models/update</c>）。</summary>
    public event Action<IReadOnlyList<GrokModelInfo>>? ModelsChanged;

    /// <summary>模式或会话配置项变化（<c>current_mode_update</c> / <c>config_option_update</c>）。</summary>
    public event Action? SessionConfigChanged;

    /// <summary>在线会话列表变化（<c>_x.ai/sessions/changed</c>）。</summary>
    public event Action<IReadOnlyList<GrokLiveSession>>? LiveSessionsChanged;

    /// <summary>权限请求（仅用于 UI 展示；自动决策由 <see cref="PermissionSelector"/> 负责）。</summary>
    public event Action<GrokPermissionRequest>? PermissionRequested;

    public event Action<GrokFileWriteEvent>? FileWritten;

    public event Action<int?>? ProcessExited;

    /// <summary>
    /// 交互已在别处解决（leader 的 <c>interaction_resolved</c>）：参数是该交互的 <c>toolCallId</c>。
    /// 本地卡片据此关闭；对应的 JSON-RPC 回包已被吞掉（不会二次应答）。
    /// </summary>
    public event Action<string?>? InteractionResolved;

    /// <summary>leader 断线，进入退避重连（重连期的新回合会在 <see cref="PromptAsync"/> 里等待）。</summary>
    public event Action? LeaderReconnecting;

    /// <summary>leader 断线后重连并完成 session/load 重放。</summary>
    public event Action? LeaderReconnected;

    /// <summary>leader 重连预算耗尽：会话按不可用结算（上层可提示 / 重启）。</summary>
    public event Action? LeaderReconnectGaveUp;

    /// <summary>agent 宿主进程退出，正在退避重启并 session/load（恢复期的新回合排队）。</summary>
    public event Action? HostReconnecting;

    /// <summary>宿主已重启并完成 initialize + session/load。</summary>
    public event Action? HostReconnected;

    /// <summary>宿主恢复预算耗尽：会话按不可用结算（同时会触发 <see cref="ProcessExited"/>）。</summary>
    public event Action? HostReconnectGaveUp;

    /// <summary>当前是否处在 leader 退避重连窗口（含 session/load）。</summary>
    public bool IsLeaderReconnecting
    {
        get
        {
            lock (_reconnectGate) return _reconnectTask is not null;
        }
    }

    /// <summary>当前是否处在宿主重启窗口。</summary>
    public bool IsHostRecovering
    {
        get
        {
            lock (_reconnectGate) return _hostRecoverTask is not null;
        }
    }

    /// <summary>任一连接恢复（leader 重连 / 宿主重启）正在进行：新回合必须等它收敛。</summary>
    public bool IsRecovering
    {
        get
        {
            lock (_reconnectGate) return _reconnectTask is not null || _hostRecoverTask is not null;
        }
    }

    /// <summary>leader 通道当前是否可用（重连失败 / 已 detach 后为 false）。</summary>
    public bool IsLeaderAttached => _leaderAttached;

    /// <summary>leader 模式曾接入、但重连预算耗尽或已被接管：新回合应直接失败。</summary>
    public bool LeaderUnavailable => _leaderLost;

    /// <summary>宿主曾接上、但恢复预算耗尽：新回合应直接失败。</summary>
    public bool HostUnavailable => _hostLost;

    /// <summary>
    /// 等当前重连收敛（成功或放弃）；没有重连在进行时立即返回。
    /// 对齐 ChatACP <c>ensureReady</c>：重连拥有连接期间，新回合必须等它结算。
    /// </summary>
    public Task WaitForReconnectAsync(CancellationToken ct = default)
    {
        Task? leader;
        Task? host;
        lock (_reconnectGate)
        {
            leader = _reconnectTask;
            host = _hostRecoverTask;
        }
        if (leader is null) return host is null ? Task.CompletedTask : host.WaitAsync(ct);
        if (host is null) return leader.WaitAsync(ct);
        return Task.WhenAll(leader, host).WaitAsync(ct);
    }

    public event Action<string>? Log;

    // ───────────────────────────── 可替换策略 ─────────────────────────────

    /// <summary>权限选择器：返回 optionId；null 视为拒绝。未接线时默认拒绝（返回 cancelled）。</summary>
    public Func<GrokPermissionRequest, Task<string?>>? PermissionSelector { get; set; }

    /// <summary>elicitation 应答；默认拒绝（桌面版后续接表单 UI）。</summary>
    public Func<JsonObject, Task<JsonObject>>? ElicitationHandler { get; set; }

    /// <summary>
    /// grok <c>_x.ai/exit_plan_mode</c>：返回 <c>{outcome: approved|cancelled|abandoned, feedback?}</c>。
    /// 未接线时回 <c>cancelled</c>，让工具拿到可反序列化的强类型结果（空对象会让工具失败）。
    /// </summary>
    public Func<JsonObject, Task<JsonObject>>? ExitPlanModeHandler { get; set; }

    /// <summary>
    /// 已识别的反向方法集合（用于诊断与测试断言）。
    /// 返回快照：写入发生在 ACP 读线程，UI/诊断线程会枚举它，直接暴露活动字典会抛
    /// <c>InvalidOperationException: Collection was modified</c>。
    /// </summary>
    public IReadOnlyDictionary<string, int> ReverseRequestCounts
    {
        get
        {
            lock (_reverseGate) return new Dictionary<string, int>(_reverseCounts, StringComparer.Ordinal);
        }
    }

    private readonly Dictionary<string, int> _reverseCounts = new(StringComparer.Ordinal);
    private readonly object _reverseGate = new();

    // ───────────────────────────── 生命周期 ─────────────────────────────

    public async Task StartAsync(CancellationToken ct = default)
    {
        _intentionalStop = false;
        WireClient(_client);
        if (_options.LeaderEnabled && await TryAttachLeaderAsync(ct).ConfigureAwait(false))
        {
            await InitializeAsync(ct).ConfigureAwait(false);
            return;
        }

        LaunchProfile = GrokLaunchProfile.Create(new GrokLaunchOptions
        {
            Cwd = _options.Cwd,
            ExecutablePath = _options.ExecutablePath,
            Model = _options.Model,
            ReasoningEffort = _options.ReasoningEffort,
            AlwaysApprove = _options.AlwaysApprove,
            ExtraArgs = _options.ExtraArgs,
            CommandOverride = _options.CommandOverride,
            ArgsOverride = _options.ArgsOverride,
            MaxMcpOutputBytes = _options.MaxMcpOutputBytes,
            ExtraEnv = _options.ExtraEnv,
            Log = _options.Log,
        });

        Emit($"spawn {LaunchProfile.Command} {LaunchProfile.ArgsForLog()} (cwd={_options.Cwd})");

        // §4-7：agent 进程交给 Coax.AcpHost，本进程只持有命名管道。
        // 宿主缺失 / 启动失败时继续走同进程 stdio，保持旧行为。
        if (_options.HostTransport)
        {
            try
            {
                var duplex = await AcpHostTransport.ConnectAsync(LaunchProfile.Command, LaunchProfile.Args,
                    _options.Cwd, LaunchProfile.Env, ct).ConfigureAwait(false);
                _client.AttachDuplex(duplex);
                _hostTransportActive = true;
                _hostLost = false;
                Emit($"host attached pid={duplex.Pid?.ToString() ?? "?"}");
                await InitializeAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (ex is AcpHostConnectException { IsDeterministic: true } hostError)
                    Emit($"[warn] host transport deterministic failure ({hostError.Kind}): {ex.Message}; fallback to in-process stdio");
                else
                    Emit($"[warn] host transport failed: {ex.Message}; fallback to in-process stdio");
            }
        }

        await _client.StartAsync(new AcpClient.SpawnOptions
        {
            Command = LaunchProfile.Command,
            Args = LaunchProfile.Args,
            Cwd = _options.Cwd,
            Env = new Dictionary<string, string>(LaunchProfile.Env),
            Log = _options.Log,
        }, ct).ConfigureAwait(false);

        await InitializeAsync(ct).ConfigureAwait(false);
    }

    /// <summary>本次会话是否真的接入了 ACP 宿主进程（false = 回退同进程 stdio）。</summary>
    public bool HostTransportActive => _hostTransportActive;

    /// <summary>
    /// agent 是否跑在本进程之外：宿主管道与共享 leader 守护进程都算。
    /// 只有两条外部通道都不可用、回退到同进程 stdio 时才是 false。
    /// </summary>
    public bool AgentIsolated => _hostTransportActive || _leaderAttached;

    /// <summary>
    /// 绑定一个 client 的通知 / 反向请求 / 退出事件。leader 通道断开时交给重连，
    /// stdio 通道仍按进程退出收敛（ChatACP §5.6 的两种传输语义）。
    /// </summary>
    private void WireClient(AcpClient client)
    {
        client.NotificationHandler = OnNotification;
        client.RequestHandler = HandleReverseRequestAsync;
        client.OnExited += code =>
        {
            if (!ReferenceEquals(client, _client)) return;
            Emit($"[acp] channel closed (code={code?.ToString() ?? "null"})");
            if (_leaderAttached && !_intentionalStop)
            {
                _ = ReconnectLeaderAsync();
                return;
            }
            if (_intentionalStop) return;
            // §4-7 崩溃恢复：宿主进程死掉时界面进程仍活着，重启宿主并 session/load 回原会话。
            // 同进程 stdio 没有可重启的边界，仍按进程退出收敛。
            if (_hostTransportActive)
            {
                _ = RecoverHostAsync(code);
                return;
            }
            ProcessExited?.Invoke(code);
        };
        client.DuplexClosed += () =>
        {
            if (!ReferenceEquals(client, _client)) return;
            Emit("[leader] duplex closed");
            if (!_intentionalStop) _ = ReconnectLeaderAsync();
        };
        client.OnProcessError += ex => Log?.Invoke($"[acp] process error: {ex.Message}");
    }

    /// <summary>
    /// leader 共享后端接入：发现端点 → register → 把 ACP 通道交给 AcpClient。
    /// 任何失败都只记录并返回 false，由调用方回落本地 stdio（leader 不可用不应升级成会话失败）。
    /// </summary>
    private async Task<bool> TryAttachLeaderAsync(CancellationToken ct)
    {
        try
        {
            // 先逐个尝试已有候选端点；全都连不上且开了 autoStart 时，detached 拉起并
            // 250ms 轮询同一组候选直到预算耗尽（ChatACP §5.4 step 5）。
            var env = BuildLeaderEnv();
            var candidates = await DiscoverLeaderEndpointsAsync(ct).ConfigureAwait(false);
            foreach (var candidate in candidates)
            {
                if (await TryAttachEndpointAsync(candidate, ct).ConfigureAwait(false) == true) return true;
            }
            if (!CanAutoStartLeader(env))
            {
                Emit("[leader] 没有可用 leader，回退 stdio");
                return false;
            }

            Emit("[leader] 没有可用 leader，按 autoStart detached 拉起并轮询端点");
            var attached = await GrokLeaderDiscovery.SpawnAndWaitAsync(
                LeaderExecutable, env, _options.Cwd,
                async token =>
                {
                    foreach (var candidate in candidates)
                    {
                        if (await TryAttachEndpointAsync(candidate, token).ConfigureAwait(false) == true)
                            return true;
                    }
                    return false;
                },
                TimeSpan.FromMilliseconds(Math.Max(1_000, _options.LeaderStartTimeoutMs)),
                _options.Log, ct: ct).ConfigureAwait(false);
            if (attached) return true;
            Emit("[leader] 拉起后仍没有可用 leader，回退 stdio");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Emit($"[leader] 接入失败，回退 stdio: {ex.Message}");
            _leaderDuplex = null;
            _leaderAddress = null;
            _leaderAttached = false;
            return false;
        }
    }

    /// <summary>连一个候选端点；null 表示没有候选，false 表示连接/注册失败。</summary>
    private async Task<bool?> TryAttachEndpointAsync(LeaderEndpointCandidate? endpoint, CancellationToken ct)
    {
        if (endpoint is null) return null;
        try
        {
            var leaderClient = await GrokLeaderClient.ConnectAsync(
                endpoint.Address, BuildLeaderCapabilities(), _options.ClientName,
                connectTimeoutMs: _options.LeaderConnectTimeoutMs,
                log: _options.Log, ct: ct).ConfigureAwait(false);

            var duplex = new LeaderDuplex(leaderClient);
            _leaderDuplex = duplex;
            _leaderAddress = endpoint.Address;
            _leaderAttached = true;
            _leaderLost = false;
            _client.HoldOnDuplexClose = true;
            _client.AttachDuplex(duplex);
            Emit($"[leader] attached {endpoint.Address} ({endpoint.Source})");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Emit($"[leader] 接入失败 ({endpoint.Address}): {ex.Message}");
            _leaderDuplex = null;
            _leaderAddress = null;
            _leaderAttached = false;
            return false;
        }
    }

    private LeaderCapabilities BuildLeaderCapabilities() => new(
        YoloMode: _options.AlwaysApprove,
        AutoMode: false,
        DefaultModel: _options.Model,
        ClientVersion: _options.ClientVersion,
        CodeNavEnabled: false,
        Terminal: _options.TerminalBridgeEnabled,
        FsRead: _options.FsReadEnabled,
        FsWrite: _options.FsWriteEnabled,
        StatusLine: true,
        UserMessageEcho: true);

    private string LeaderExecutable => string.IsNullOrWhiteSpace(_options.ExecutablePath)
        ? GrokLocation.ResolveExecutable()
        : _options.ExecutablePath!;

    private Dictionary<string, string> BuildLeaderEnv()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        }
        // leader 是机器级进程，但它同样读 GROK_MAX_MCP_OUTPUT_BYTES；拉起时补上与 stdio 同一份底板。
        foreach (var kv in GrokLaunchProfile.BuildAgentEnv(_options.MaxMcpOutputBytes, _options.ExtraEnv))
            env[kv.Key] = kv.Value;
        return env;
    }

    private Task<IReadOnlyList<LeaderEndpointCandidate>> DiscoverLeaderEndpointsAsync(CancellationToken ct) =>
        GrokLeaderDiscovery.DiscoverEndpointsAsync(
            LeaderExecutable, _options.LeaderPipe, _options.LeaderSocket, BuildLeaderEnv(),
            TimeSpan.FromMilliseconds(Math.Max(500, _options.LeaderConnectTimeoutMs)), ct,
            homeDir: _options.LeaderDiscoveryHome,
            includeBoundPipes: _options.LeaderDiscoveryIncludeBoundPipes,
            log: _options.Log);

    /// <summary>autoStart 拉起的前置条件：开关打开、没有显式命令覆盖、没有沙箱请求。</summary>
    private bool CanAutoStartLeader(IReadOnlyDictionary<string, string>? env = null) =>
        _options.LeaderAutoStart && _options.CommandOverride is null
        && GrokLeaderDiscovery.RequestedSandboxProfile(env ?? BuildLeaderEnv()) is null;

    private Task InitializeAsync(CancellationToken ct) => InitializeCoreAsync(_client, ct);

    private async Task InitializeCoreAsync(AcpClient client, CancellationToken ct)
    {
        var result = await client.RequestAsync(GrokProtocol.Initialize, BuildInitializeParams(),
            _options.InitializeTimeoutMs, ct).ConfigureAwait(false);

        InitializeResult = GrokInitializeResult.Parse(result);
        Models = InitializeResult.Models.AvailableModels;
        CurrentModelId = InitializeResult.Models.CurrentModelId ?? _options.Model;
        Emit($"initialized: protocol={InitializeResult.ProtocolVersion} agent={InitializeResult.AgentVersion} " +
             $"fs_notify={Json.BoolOf(Json.Obj(InitializeResult.AgentCapabilities["_meta"]) ?? new JsonObject(), "x.ai/fs_notify")} " +
             $"models={Models.Count}");
    }

    /// <summary>
    /// leader 断线重连（ChatACP §5.6 / §8.4）：250ms → 5s 退避、60s 预算，
    /// 成功路径必须依次完成 register、<c>initialize</c> 与 <c>session/load</c>；
    /// 永不回退 <c>session/new</c>（否则会把用户的会话换成空会话）。
    /// </summary>
    private Task ReconnectLeaderAsync()
    {
        lock (_reconnectGate)
        {
            return _reconnectTask ??= Task.Run(DoReconnectLeaderAsync);
        }
    }

    /// <summary>
    /// 宿主进程退出后的恢复（§4-7）：界面进程不受影响，按 250ms → 5s 退避重连/重启宿主，
    /// 成功后重新 <c>initialize</c> 并对原会话 <c>session/load</c>。
    /// 永不回退 <c>session/new</c>；会话 id 缺失或预算耗尽按不可用结算。
    /// </summary>
    private Task RecoverHostAsync(int? exitCode)
    {
        lock (_reconnectGate)
        {
            return _hostRecoverTask ??= Task.Run(() => DoRecoverHostAsync(exitCode));
        }
    }

    private async Task DoRecoverHostAsync(int? exitCode)
    {
        var sessionId = SessionId;
        var profile = LaunchProfile ?? throw new InvalidOperationException("launch profile missing");
        var delays = new[] { 250, 500, 1_000, 2_000, 5_000 };
        const int budgetMs = 60_000;
        var deadline = Environment.TickCount64 + budgetMs;
        var attempt = 0;
        var recovered = false;
        var cts = new CancellationTokenSource();
        _reconnectCts = cts;
        _suppressReplayFrames = true;
        Emit($"[host] recover start (session={sessionId ?? "(none)"} code={exitCode?.ToString() ?? "null"})");
        Safe(() => HostReconnecting?.Invoke(), "HostReconnecting");
        try
        {
            while (Environment.TickCount64 < deadline)
            {
                var delay = delays[Math.Min(attempt, delays.Length - 1)];
                attempt++;
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);

                AcpClient? client = null;
                try
                {
                    if (string.IsNullOrEmpty(sessionId)) break;
                    var duplex = HostConnectForTest is { } connectForTest
                        ? await connectForTest(profile, cts.Token).ConfigureAwait(false)
                        : await AcpHostTransport.ConnectAsync(profile.Command, profile.Args,
                            _options.Cwd, profile.Env, cts.Token).ConfigureAwait(false);

                    client = new AcpClient();
                    WireClient(client);
                    client.AttachDuplex(duplex);
                    await InitializeCoreAsync(client, cts.Token).ConfigureAwait(false);
                    await LoadSessionCoreAsync(client, sessionId, _sessionMcpServers,
                        allowFallback: false, cts.Token).ConfigureAwait(false);

                    var previous = _client;
                    // 先替换再收旧 client：旧通道的退出回到 WireClient 时引用不同，不会触发第二次恢复。
                    _client = client;
                    _hostTransportActive = true;
                    _hostLost = false;
                    client = null;
                    try { await previous.DisposeAsync().ConfigureAwait(false); } catch { /* 已死 */ }
                    recovered = true;
                    Emit($"[host] recover succeeded after {attempt} attempt(s) pid={duplex.Pid?.ToString() ?? "?"}");
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cts.IsCancellationRequested)
                {
                    Emit($"[host] recover attempt {attempt} failed: {ex.Message}");
                    if (client is not null)
                    {
                        try { await client.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
                    }
                    // 确定性宿主错误（路径缺失 / 启动失败 / 宿主显式拒绝）重试不会变好：提前结束，不空转 60 s。
                    if (ex is AcpHostConnectException { IsDeterministic: true } hostError)
                    {
                        Emit($"[host] recover aborted: deterministic host failure ({hostError.Kind})");
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            // 与 leader 重连对齐：先复位回放抑制标志，再由固定窗口接管 session/load 之后的回放尾帧；
            // 宿主恢复失败时也不得让标志常驻，否则该连接后续实时帧直到下次 prompt 都被吞掉。
            _suppressReplayFrames = false;
            if (recovered) BeginReplaySettle();
            _reconnectCts = null;
            try { cts.Dispose(); } catch (ObjectDisposedException) { /* 已释放 */ }
            // 有意停止（关会话 / 退出应用）不结算成「宿主恢复失败」。
            var stopping = _intentionalStop;
            if (!recovered && !stopping) _hostLost = true;
            lock (_reconnectGate) _hostRecoverTask = null;
            if (recovered)
            {
                if (HostReconnected is { } onReconnected) Safe(onReconnected, "HostReconnected");
            }
            else if (!stopping)
            {
                Emit("[host] recover gave up");
                if (HostReconnectGaveUp is { } onGaveUp) Safe(onGaveUp, "HostReconnectGaveUp");
                ProcessExited?.Invoke(exitCode);
            }
        }
    }

    private async Task DoReconnectLeaderAsync()
    {
        var sessionId = SessionId;
        var delays = new[] { 250, 500, 1_000, 2_000, 5_000 };
        const int budgetMs = 60_000;
        var started = Environment.TickCount64;
        var deadline = started + budgetMs;
        var attempt = 0;
        var recovered = false;
        var spawnTried = false;
        var cts = new CancellationTokenSource();
        _reconnectCts = cts;
        _suppressReplayFrames = true;
        Emit($"[leader] reconnect start (session={sessionId ?? "(none)"})");
        Safe(() => LeaderReconnecting?.Invoke(), "LeaderReconnecting");
        try
        {
            while (Environment.TickCount64 < deadline)
            {
                var delay = delays[Math.Min(attempt, delays.Length - 1)];
                attempt++;
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);

                try
                {
                    var candidates = await DiscoverLeaderEndpointsAsync(cts.Token).ConfigureAwait(false);
                    var hit = await TryConnectCandidatesAsync(candidates, sessionId, cts.Token)
                        .ConfigureAwait(false);
                    if (hit is null && !spawnTried && CanAutoStartLeader())
                    {
                        // 一个候选都接不上（含 leader 进程已消失、发现不到端点）：
                        // autoStart 下只拉起一次，并按 250ms 轮询同一组候选。
                        // ChatACP 的重连复用 attachLeaderTransport，autoStart 缺口会在这里暴露。
                        spawnTried = true;
                        Emit("[leader] reconnect: 没有可连接端点，按 autoStart 拉起并轮询");
                        var spawnBudget = TimeSpan.FromMilliseconds(Math.Max(1,
                            Math.Min(_options.LeaderStartTimeoutMs, deadline - Environment.TickCount64)));
                        hit = await GrokLeaderDiscovery.SpawnAndProbeAsync(
                            LeaderExecutable, BuildLeaderEnv(), _options.Cwd,
                            token => TryConnectCandidatesAsync(candidates, sessionId, token),
                            spawnBudget, _options.Log, ct: cts.Token).ConfigureAwait(false);
                    }
                    if (hit is null) throw new InvalidOperationException("no reachable leader endpoint");

                    var previous = _client;
                    _client = hit.Client;
                    _leaderDuplex = hit.Duplex;
                    _leaderAddress = hit.Endpoint.Address;
                    _leaderAttached = true;
                    _leaderLost = false;
                    _intentionalStop = true;
                    try { await previous.DisposeAsync().ConfigureAwait(false); } catch { /* already gone */ }
                    finally { _intentionalStop = false; }
                    recovered = true;
                    Emit($"[leader] reconnect succeeded after {attempt} attempt(s)");
                    // LeaderReconnected 在 finally 清掉 _reconnectTask 之后触发：
                    // 事件处理里排空队列时 IsLeaderReconnecting 必须已经是 false。
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cts.IsCancellationRequested)
                {
                    Emit($"[leader] reconnect attempt {attempt} failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _suppressReplayFrames = false;
            // 成功的重连还留着 session/load 之后的回放尾帧：静默窗口内继续按回放处理（D-03）。
            if (recovered) BeginReplaySettle();
            _reconnectCts = null;
            // 每次重连的 CTS 由本轮持有并释放：只 Cancel 不 Dispose 会让注册回调滞留（审计 D-07）。
            try { cts.Dispose(); } catch (ObjectDisposedException) { /* 已释放 */ }
            if (!recovered)
            {
                _leaderAttached = false;
                _leaderLost = true;
                _leaderAddress = null;
                _leaderDuplex = null;
                Emit("[leader] reconnect gave up");
            }
            // 先清任务再发事件：事件处理里读 IsLeaderReconnecting 必须看到稳定的终态。
            lock (_reconnectGate) _reconnectTask = null;
            if (recovered)
            {
                if (LeaderReconnected is { } onReconnected)
                    Safe(onReconnected, "LeaderReconnected");
            }
            else
            {
                if (LeaderReconnectGaveUp is { } onGaveUp) Safe(onGaveUp, "LeaderReconnectGaveUp");
                ProcessExited?.Invoke(null);
            }
        }
    }

    /// <summary>重连成功的一对连接与端点。</summary>
    private sealed record ReconnectHit(AcpClient Client, LeaderDuplex Duplex, LeaderEndpointCandidate Endpoint);

    private async Task<ReconnectHit?> TryConnectCandidatesAsync(
        IReadOnlyList<LeaderEndpointCandidate> candidates, string? sessionId, CancellationToken ct)
    {
        foreach (var endpoint in candidates)
        {
            var hit = await TryConnectCandidateAsync(endpoint, sessionId, ct).ConfigureAwait(false);
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>
    /// 试一个候选端点：register → <c>initialize</c> → <c>session/load</c>，成功返回可接管的连接。
    /// 失败只记录并返回 null，由调用方换下一个候选（ChatACP 的候选循环）。
    /// </summary>
    private async Task<ReconnectHit?> TryConnectCandidateAsync(
        LeaderEndpointCandidate endpoint, string? sessionId, CancellationToken ct)
    {
        AcpClient? client = null;
        try
        {
            var leaderClient = await GrokLeaderClient.ConnectAsync(
                endpoint.Address, BuildLeaderCapabilities(), _options.ClientName,
                connectTimeoutMs: _options.LeaderConnectTimeoutMs,
                log: _options.Log, ct: ct).ConfigureAwait(false);

            client = new AcpClient { HoldOnDuplexClose = true };
            WireClient(client);
            var duplex = new LeaderDuplex(leaderClient);
            client.AttachDuplex(duplex);
            await InitializeCoreAsync(client, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(sessionId))
                throw new InvalidOperationException("no session id to replay");
            await LoadSessionCoreAsync(client, sessionId, null, allowFallback: false, ct).ConfigureAwait(false);
            return new ReconnectHit(client, duplex, endpoint);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Emit($"[leader] reconnect candidate {endpoint.Address} ({endpoint.Source}) failed: {ex.Message}");
            if (client is not null)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            if (client is not null)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
            }
            throw;
        }
    }

    /// <summary>
    /// 别的窗口接管本会话：停止驱动这条 leader 连接（保留远端会话），不再自动重连。
    /// 上层随后释放 claim，把驱动权交给新窗口（ChatACP §7.4）。
    /// </summary>
    public async Task DetachLeaderAsync(string reason)
    {
        _intentionalStop = true;
        try { _reconnectCts?.Cancel(); } catch { /* disposed */ }
        CancelInteractions();
        _leaderAttached = false;
        _leaderLost = true;
        _leaderAddress = null;
        _leaderDuplex = null;
        Emit("[leader] detached: " + reason);
        try { await _client.StopAsync(_options.StopGraceMs, _options.Log).ConfigureAwait(false); }
        catch (Exception) { /* channel may already be gone */ }
    }

    private JsonObject BuildInitializeParams() =>
        BuildInitializeParams(_options.FsReadEnabled, _options.FsWriteEnabled,
            _options.TerminalBridgeEnabled, _options.ClientName, _options.ClientVersion);

    /// <summary>initialize 握手参数；临时控制连接（GrokLeaderControl）复用同一份能力位结构。</summary>
    public static JsonObject BuildInitializeParams(bool fsRead, bool fsWrite, bool terminal,
        string clientName, string clientVersion)
    {
        var caps = new JsonObject
        {
            // Grok 只有在读与写都为 true 时才启用 AcpSessionFs（否则走 LocalFs，Keep/Undo 拿不到数据）。
            ["fs"] = new JsonObject
            {
                ["readTextFile"] = fsRead,
                ["writeTextFile"] = fsWrite,
            },
            ["terminal"] = terminal,
            ["session"] = new JsonObject { ["configOptions"] = true },
            ["elicitation"] = new JsonObject { ["form"] = new JsonObject(), ["url"] = new JsonObject() },
        };

        return new JsonObject
        {
            ["protocolVersion"] = GrokProtocol.ProtocolVersion,
            ["clientCapabilities"] = caps,
            ["clientInfo"] = new JsonObject
            {
                ["name"] = clientName,
                ["version"] = clientVersion,
            },
        };
    }

    /// <summary>
    /// 调用 ACP <c>authenticate</c>（initialize 返回的 authMethods 之一）。
    /// 登出在 ACP 里没有对应方法，凭据由 agent 自己持有。
    /// </summary>
    public async Task<GrokAuthResult> AuthenticateAsync(string methodId, CancellationToken ct = default)
    {
        try
        {
            await _client.RequestAsync(GrokProtocol.Authenticate, new JsonObject { ["methodId"] = methodId },
                _options.NewSessionTimeoutMs, ct).ConfigureAwait(false);
            Emit($"authenticate({methodId}) -> ok");
            return new GrokAuthResult(true, null);
        }
        catch (Exception ex)
        {
            Emit($"authenticate({methodId}) -> failed: {ex.Message}");
            return new GrokAuthResult(false, ex.Message);
        }
    }

    public async Task<GrokSessionCreated> NewSessionAsync(
        IReadOnlyList<JsonObject>? mcpServers = null, CancellationToken ct = default)
    {
        // 新会话用启动 cwd：清掉上一次 session/load 记下的真实 cwd（claim 键随之回到启动 cwd）。
        LoadedCwd = null;
        var servers = new JsonArray();
        if (mcpServers is not null)
        {
            foreach (var s in mcpServers) servers.Add(s.DeepClone());
        }
        // 宿主崩溃恢复时用同一份 MCP 声明 session/load，载回来的会话仍带宿主 MCP。
        _sessionMcpServers = servers.OfType<JsonObject>().Select(s => (JsonObject)s.DeepClone()).ToArray();

        var result = await _client.RequestAsync(GrokProtocol.SessionNew, new JsonObject
        {
            ["cwd"] = _options.Cwd,
            ["mcpServers"] = servers,
            ["_meta"] = BuildMcpConfigMeta(servers),
        }, _options.NewSessionTimeoutMs, ct).ConfigureAwait(false);

        var created = GrokSessionCreated.Parse(result);
        SessionId = created.SessionId;
        if (_terminal is not null) _terminal.SessionId = SessionId;
        lock (_sessionIds)
        {
            if (created.SessionId.Length > 0 && !_sessionIds.Contains(created.SessionId))
            {
                _sessionIds.Add(created.SessionId);
            }
        }

        Models = created.Models.AvailableModels;
        CurrentModelId = created.Models.CurrentModelId ?? CurrentModelId;
        Modes = created.Modes.AvailableModes;
        CurrentModeId = created.Modes.CurrentModeId ?? CurrentModeId;
        if (created.ConfigOptions.Count > 0) ConfigOptions = created.ConfigOptions;
        // 证据口径：数量 + 实际下发的服务器名，便于核对「预设声明的 MCP 是否真的带上了」。
        var serverNames = string.Join(",", servers.Select(s =>
            s is JsonObject o && o["name"] is { } n &&
            n.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? n.GetValue<string>()
                : "?"));
        Emit($"session/new -> {created.SessionId} (models={Models.Count}, modes={Modes.Count}, " +
             $"mcpServers={servers.Count}[{serverNames}])");
        // 新会话的有效窗口先按模型元数据算；异步问一次 agent 的 session/info（可能带 override）。
        SetSessionContextWindow(null);
        _ = RefreshContextWindowAsync();
        await ApplyLeaderSessionOptionsAsync(ct).ConfigureAwait(false);
        return created;
    }

    /// <summary>上一次 session/load 失败后回退到了 session/new（上层据此提示「载入失败，已新建会话」）。</summary>
    public bool LastLoadFellBack { get; private set; }

    /// <summary>回退原因（RPC 失败原文 / 能力位声明）。</summary>
    public string? LastLoadError { get; private set; }

    /// <summary>
    /// 加载已有会话（Grok 声明 <c>loadSession=true</c>）。对齐 ChatACP 基线
    /// （<c>src/acp-module/acp/agent.ts:1911-2000</c>）：
    /// 1) 能力位显式 <c>loadSession=false</c> 时不发注定失败的 RPC；
    /// 2) <c>cwd</c> 用 summary.json 里记的形态（正斜杠会让 Grok 报 FS_NOT_FOUND）；
    /// 3) <c>mcpServers</c> 与 session/new 同一份，载入的会话仍带宿主 MCP；
    /// 4) Grok 常省略顶层 sessionId，真值在 <c>_meta.sessionId</c>（见 <see cref="GrokSessionCreated.Parse"/>）。
    /// 失败时回退 session/new，避免用户停在「启动失败」。
    /// </summary>
    public async Task<GrokSessionCreated> LoadSessionAsync(
        string sessionId,
        IReadOnlyList<JsonObject>? mcpServers = null,
        CancellationToken ct = default)
    {
        if (mcpServers is not null)
            _sessionMcpServers = mcpServers.Select(s => (JsonObject)s.DeepClone()).ToArray();
        var created = await LoadSessionCoreAsync(_client, sessionId, mcpServers, allowFallback: true, ct)
            .ConfigureAwait(false);
        await ApplyLeaderSessionOptionsAsync(ct).ConfigureAwait(false);
        return created;
    }

    private async Task<GrokSessionCreated> LoadSessionCoreAsync(AcpClient client, string sessionId,
        IReadOnlyList<JsonObject>? mcpServers, bool allowFallback, CancellationToken ct)
    {
        LastLoadFellBack = false;
        LastLoadError = null;

        // 只有 agent 显式声明 loadSession=false 才跳过；缺这个键按「未声明」处理、照常尝试，
        // 否则会把支持 loadSession 的 agent 误判成不支持（Grok 1.0.77 声明为 true）。
        if (InitializeResult is { } caps &&
            caps.AgentCapabilities.ContainsKey("loadSession") &&
            !caps.LoadSession)
        {
            if (!allowFallback)
                throw new InvalidOperationException("agent declared loadSession=false");
            LastLoadFellBack = true;
            LastLoadError = "agent 声明 loadSession=false";
            Emit("session/load 跳过：agent 声明 loadSession=false，改为 session/new");
            return await NewSessionAsync(mcpServers, ct).ConfigureAwait(false);
        }

        // Grok 只认 summary.json 里记下的 cwd 形态：正斜杠 / 未规范化路径会 FS_NOT_FOUND。
        // 查找会扫磁盘（首个会话时可能上千条 summary），放到线程池，避免卡住 UI 线程。
        var loadCwd = await Task.Run(() => GrokSessionDisk.ResolveLoadCwd(sessionId, _options.Cwd), ct)
            .ConfigureAwait(false);
        var servers = new JsonArray();
        if (mcpServers is not null)
        {
            // 与 session/new 同一份（DeepClone 避免 JsonNode 二主）。
            foreach (var s in mcpServers) servers.Add(s.DeepClone());
        }

        try
        {
            var result = await client.RequestAsync(GrokProtocol.SessionLoad, new JsonObject
            {
                ["sessionId"] = sessionId,
                ["cwd"] = loadCwd,
                ["mcpServers"] = servers,
                ["_meta"] = BuildMcpConfigMeta(servers),
            }, _options.LoadSessionTimeoutMs, ct).ConfigureAwait(false);

            var created = GrokSessionCreated.Parse(result);
            SessionId = string.IsNullOrEmpty(created.SessionId) ? sessionId : created.SessionId;
            if (_terminal is not null) _terminal.SessionId = SessionId;
            lock (_sessionIds)
            {
                if (!_sessionIds.Contains(SessionId)) _sessionIds.Add(SessionId);
            }

            Models = created.Models.AvailableModels;
            CurrentModelId = created.Models.CurrentModelId ?? CurrentModelId;
            Modes = created.Modes.AvailableModes;
            CurrentModeId = created.Modes.CurrentModeId ?? CurrentModeId;
            if (created.ConfigOptions.Count > 0) ConfigOptions = created.ConfigOptions;
            LoadedCwd = loadCwd;
            Emit($"session/load -> {SessionId} (cwd={loadCwd}, modes={Modes.Count}, mcpServers={servers.Count})");
            // 载回的会话有自己的有效窗口（可能带 override）：先按模型元数据，再异步问一次。
            SetSessionContextWindow(null);
            _ = RefreshContextWindowAsync();
            return created;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 会话已被删 / 版本不兼容 / cwd 形态不合：回退新会话，至少留下可用输入框。
            // leader 重连路径禁止回退（allowFallback=false）：换新会话会丢用户的会话身份。
            if (!allowFallback)
                throw new InvalidOperationException("session/load failed: " + ex.Message, ex);
            LastLoadFellBack = true;
            LastLoadError = ex.Message;
            Emit($"session/load 失败（{sessionId}）：{ex.Message}；回退 session/new");
            return await NewSessionAsync(mcpServers, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// leader 通道没有「进程启动参数」：stdio 用 <c>--reasoning-effort</c> 下发的强度，
    /// 这里在会话创建 / 载入后补一次 <c>set_config_option</c>。失败只记日志，不影响会话可用。
    /// </summary>
    private async Task ApplyLeaderSessionOptionsAsync(CancellationToken ct)
    {
        if (!_leaderAttached || string.IsNullOrWhiteSpace(_options.ReasoningEffort)) return;
        try
        {
            await SetConfigOptionAsync("reasoning_effort", _options.ReasoningEffort, ct)
                .ConfigureAwait(false);
            Emit($"[leader] reasoning_effort={_options.ReasoningEffort}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Emit($"[leader] reasoning_effort 应用失败：{ex.Message}");
        }
    }

    /// <summary>内置 loopback MCP 的握手预算：吸收窗口启动期宿主抖动（grok 默认 30 s）。</summary>
    public const int McpStartupTimeoutMs = 90_000;

    /// <summary>
    /// grok 从 <c>params._meta.mcpConfig.&lt;server&gt;.startupTimeoutMs</c> 读单条握手预算，
    /// 优先于 config.toml 与 30 s 默认值（对齐 ChatACP <c>BUILTIN_MCP_STARTUP_TIMEOUT_MS</c>）。
    /// </summary>
    private static JsonObject BuildMcpConfigMeta(JsonArray? servers)
    {
        var config = new JsonObject();
        if (servers is not null)
        {
            foreach (var node in servers)
            {
                if (node is not JsonObject server) continue;
                var name = Json.StrOf(server, "name");
                if (string.IsNullOrEmpty(name)) continue;
                config[name] = new JsonObject { ["startupTimeoutMs"] = McpStartupTimeoutMs };
            }
        }
        return new JsonObject { ["mcpConfig"] = config };
    }

    /// <summary>
    /// 重新下发当前会话的 MCP 列表（<c>x.ai/session/update_mcp_servers</c>）。
    /// 握手失败的端点由调用方筛出后重发；老壳回 -32601 时返回 false，不等同于会话失败。
    /// </summary>
    public async Task<bool> UpdateMcpServersAsync(
        IReadOnlyList<JsonObject> servers, int timeoutMs = 20_000, CancellationToken ct = default)
    {
        var sessionId = SessionId;
        if (string.IsNullOrEmpty(sessionId)) return false;
        var list = new JsonArray();
        foreach (var server in servers) list.Add(server.DeepClone());
        try
        {
            await _client.RequestAsync(GrokProtocol.Vendor.McpServersUpdateMethod, new JsonObject
            {
                ["sessionId"] = sessionId,
                ["mcpServers"] = list,
            }, timeoutMs, ct).ConfigureAwait(false);
            Emit($"x.ai/session/update_mcp_servers -> ok ({list.Count})");
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Emit($"x.ai/session/update_mcp_servers 失败：{ex.Message}");
            return false;
        }
    }

    public Task<GrokPromptResult> PromptAsync(string text, CancellationToken ct = default) =>
        PromptAsync([new JsonObject { ["type"] = "text", ["text"] = text }], ct);

    /// <summary>给指定会话发一条纯文本提示（多会话下由调用方点名，避免错投）。</summary>
    public Task<GrokPromptResult> PromptAsync(string? sessionId, string text, CancellationToken ct = default) =>
        PromptAsync(sessionId, [new JsonObject { ["type"] = "text", ["text"] = text }], ct);

    /// <summary>
    /// 发一轮提示。超时关闭（agent 可以合法地长时间工作），取消走 <see cref="CancelAsync"/>。
    /// </summary>
    public Task<GrokPromptResult> PromptAsync(IReadOnlyList<JsonObject> blocks, CancellationToken ct = default) =>
        PromptAsync(null, blocks, ct);

    /// <summary>
    /// 发一轮提示；<paramref name="sessionId"/> 为空时打给当前焦点会话。
    /// worker 多会话下由调用方显式指定，避免错投到别的会话。
    /// </summary>
    public async Task<GrokPromptResult> PromptAsync(string? sessionId, IReadOnlyList<JsonObject> blocks,
        CancellationToken ct = default)
    {
        // 重连拥有连接期间，新回合在这里等它收敛；放弃重连后明确失败，
        // 避免把 prompt 打进已经断开的旧通道（ChatACP ensureReady §5.6）。
        if (IsRecovering) await WaitForReconnectAsync(ct).ConfigureAwait(false);
        if (_leaderLost)
            throw new InvalidOperationException("leader 重连失败，回合未发送（会话不可用）");
        if (_hostLost)
            throw new InvalidOperationException("agent 宿主恢复失败，回合未发送（会话不可用）");

        // 真实的 live 回合是回放边界的终点：从这里起的帧一定是本回合的实时更新。
        _suppressReplayFrames = false;
        Volatile.Write(ref _replaySettleUntil, 0);
        Volatile.Write(ref _replaySettleCap, 0);

        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");

        var prompt = new JsonArray();
        foreach (var b in blocks) prompt.Add(b.DeepClone());

        _transcript.Add(TranscriptEntryKind.UserPrompt,
            string.Join("\n", blocks.Where(b => Json.StrOf(b, "type") == "text").Select(b => Json.StrOf(b, "text") ?? "")));

        var result = await _client.RequestAsync(GrokProtocol.SessionPrompt, new JsonObject
        {
            ["sessionId"] = target,
            ["prompt"] = prompt,
        }, timeoutMs: 0, ct).ConfigureAwait(false);

        var parsed = GrokPromptResult.Parse(result);
        _transcript.AddPromptResult(parsed);
        Emit($"prompt -> stopReason={parsed.StopReason} tokens={parsed.Usage?.TotalTokens?.ToString() ?? "?"}");
        // 回合结束问一次会话窗口：override（如 grok-4.7 的 500k）只在这个扩展里可见。
        _ = RefreshContextWindowAsync();
        return parsed;
    }

    /// <summary>
    /// 取消当前回合：发 <c>session/cancel</c> 通知，并强制解锁挂起的 <c>session/prompt</c>
    /// （应答即使后续到达也已被丢弃，与 ChatACP 的取消语义一致）。
    /// </summary>
    public Task CancelAsync() => CancelAsync(null);

    /// <summary>取消某个会话的当前回合；<paramref name="sessionId"/> 为空时取消焦点会话。</summary>
    public Task CancelAsync(string? sessionId)
    {
        var target = sessionId ?? SessionId;
        if (target is not null)
        {
            _client.Notify(GrokProtocol.SessionCancel, new JsonObject { ["sessionId"] = target });
        }
        var released = _client.CancelPendingByMethod(GrokProtocol.SessionPrompt,
            new OperationCanceledException("session cancelled by user"), target);
        // A cancelled turn must not leave stale permission / elicitation cards behind.
        CancelInteractions();
        Emit($"session/cancel (released {released} pending prompt)");
        return Task.CompletedTask;
    }

    public Task SetModelAsync(string modelId, CancellationToken ct = default) =>
        SetModelAsync(modelId, null, ct);

    public async Task SetModelAsync(string modelId, string? sessionId, CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        await _client.RequestAsync(GrokProtocol.SessionSetModel, new JsonObject
        {
            ["sessionId"] = target,
            ["modelId"] = modelId,
        }, 30_000, ct).ConfigureAwait(false);
        CurrentModelId = modelId;
        Emit($"session/set_model -> {modelId}");
        SetSessionContextWindow(null);
        _ = RefreshContextWindowAsync();
    }

    /// <summary>切会话模式（ACP <c>session/set_mode</c>）。</summary>
    public Task SetModeAsync(string modeId, CancellationToken ct = default) =>
        SetModeAsync(modeId, null, ct);

    public async Task SetModeAsync(string modeId, string? sessionId, CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        await _client.RequestAsync(GrokProtocol.SessionSetMode, new JsonObject
        {
            ["sessionId"] = target,
            ["modeId"] = modeId,
        }, 30_000, ct).ConfigureAwait(false);
        CurrentModeId = modeId;
        Emit($"session/set_mode -> {modeId}");
        Safe(() => SessionConfigChanged?.Invoke(), "SessionConfigChanged");
    }

    public Task<JsonObject> SetConfigOptionAsync(string configId, string value, CancellationToken ct = default) =>
        SetConfigOptionAsync(configId, value, null, ct);

    /// <summary>
    /// 改一个会话级选项。文档口径的载荷是 <c>{sessionId,configId,value:{value:"&lt;id&gt;"}}</c>
    /// （grok 的 <c>value</c> 是对象而非裸字符串，见 docs/user-guide 的 17-sessions 示例与
    /// 15-agent-mode 的取值形状表）；响应是完整更新后的 configOptions 列表。
    /// </summary>
    public async Task<JsonObject> SetConfigOptionAsync(string configId, string value, string? sessionId,
        CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        var result = await _client.RequestAsync(GrokProtocol.SessionSetConfigOption, new JsonObject
        {
            ["sessionId"] = target,
            ["configId"] = configId,
            ["value"] = new JsonObject { ["value"] = value },
        }, 30_000, ct).ConfigureAwait(false);
        Emit($"session/set_config_option {configId}={value}");
        // 响应是完整、更新后的 configOptions：先落盘再广播，下拉的选中值与服务端一致。
        var options = GrokConfigOption.ParseList(result["configOptions"]);
        if (options.Count > 0)
        {
            ConfigOptions = options;
            Safe(() => SessionConfigChanged?.Invoke(), "SessionConfigChanged");
        }
        // 模型选择走配置项时窗口同样可变；其余配置项不动分母（模型 id 由调用方维护）。
        if (configId.Contains("model", StringComparison.OrdinalIgnoreCase))
        {
            SetSessionContextWindow(null);
            _ = RefreshContextWindowAsync();
        }
        return result;
    }

    // ─────────────────────── 上下文窗口（x.ai/session/info） ───────────────────────

    /// <summary>agent 明确上报的会话窗口（含 override），按 sessionId 缓存；缺失表示未上报，回落模型元数据。</summary>
    private readonly Dictionary<string, int> _sessionContextWindows = new(StringComparer.Ordinal);
    private readonly object _contextGate = new();

    /// <summary>扩展方法不可用（非 grok / agent 未实现）：整场只试一次，别每回合刷错误日志。</summary>
    private volatile bool _sessionInfoUnavailable;

    private sealed class ContextWindowRefreshSlot(string sessionId, Task<int?> task)
    {
        public string SessionId { get; } = sessionId;
        public Task<int?> Task { get; } = task;
    }

    /// <summary>并发去重（按会话）：同一时刻同一会话只发一个 <c>x.ai/session/info</c>。</summary>
    private ContextWindowRefreshSlot? _contextWindowRefresh;

    /// <summary>窗口变化（含「从有到无」）：主输入栏 / worker 环的分母随之刷新。</summary>
    public event Action<int?>? ContextWindowChanged;

    /// <summary>
    /// 模型 catalog 里该模型声明的窗口（tokens）：<c>_meta.contextWindows</c> 的最大值，
    /// 其次 <c>_meta.totalContextTokens</c>（与 ChatACP <c>modelContextWindows</c> 同口径）。
    /// <c>modelId</c> 缺省用当前模型；模型不在 catalog 里返回 null。
    /// </summary>
    public int? ModelContextWindow(string? modelId = null)
    {
        var id = modelId ?? CurrentModelId;
        if (string.IsNullOrEmpty(id)) return null;
        var model = Models.FirstOrDefault(m => string.Equals(m.ModelId, id, StringComparison.Ordinal));
        if (model is null) return null;
        if (model.ContextWindows.Count > 0)
        {
            var max = model.ContextWindows.Max();
            if (max > 0) return max;
        }
        return model.TotalContextTokens is { } total && total > 0 ? total : null;
    }

    /// <summary>
    /// 本会话有效窗口：agent 报的 session 值（会反映 override）优先，其次模型元数据；
    /// 都没有返回 null —— 调用方再回落 <c>chatacp.contextWindow</c> 等价缺省（250000）。
    /// </summary>
    public int? ContextWindowTokens => ContextWindowTokensFor(SessionId);

    private int? ContextWindowTokensFor(string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            lock (_contextGate)
            {
                if (_sessionContextWindows.TryGetValue(sessionId, out var cached)) return cached;
            }
        }
        return ModelContextWindow();
    }

    /// <summary>写入当前焦点会话的 agent 上报窗口；非法值按「未上报」处理并广播。</summary>
    public void SetSessionContextWindow(int? tokens) => SetSessionContextWindow(SessionId, tokens);

    /// <summary>写入指定会话的 agent 上报窗口（按会话缓存，互不覆盖）。</summary>
    public void SetSessionContextWindow(string? sessionId, int? tokens)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        var next = tokens is { } n && n > 0 ? (int?)n : null;
        lock (_contextGate)
        {
            var had = _sessionContextWindows.TryGetValue(sessionId, out var previous);
            if (next is null)
            {
                if (!had) return;
                _sessionContextWindows.Remove(sessionId);
            }
            else
            {
                if (had && previous == next.Value) return;
                _sessionContextWindows[sessionId] = next.Value;
            }
        }
        Safe(() => ContextWindowChanged?.Invoke(ContextWindowTokensFor(sessionId)), "ContextWindowChanged");
    }

    /// <summary>
    /// 向 agent 读一次本会话有效窗口（Grok <c>x.ai/session/info</c>）。
    /// 尽力而为：agent 未实现该扩展 / 超时都只记日志并保持当前缓存；同会话并发调用共享同一个请求。
    /// </summary>
    public Task<int?> RefreshContextWindowAsync(int timeoutMs = 4_000, CancellationToken ct = default) =>
        RefreshContextWindowAsync(SessionId, timeoutMs, ct);

    /// <summary>按会话刷新上下文窗口（sessionId 为空时用当前焦点会话）。</summary>
    public Task<int?> RefreshContextWindowAsync(string? sessionId, int timeoutMs = 4_000, CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null || !_client.IsAlive || _sessionInfoUnavailable)
            return Task.FromResult(ContextWindowTokensFor(target));
        while (true)
        {
            var existing = Volatile.Read(ref _contextWindowRefresh);
            if (existing is not null && string.Equals(existing.SessionId, target, StringComparison.Ordinal))
                return existing.Task;
            var tcs = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slot = new ContextWindowRefreshSlot(target, tcs.Task);
            if (Interlocked.CompareExchange(ref _contextWindowRefresh, slot, existing) != existing) continue;
            _ = RunContextWindowRefreshAsync(slot, tcs, timeoutMs, ct);
            return slot.Task;
        }
    }

    private async Task RunContextWindowRefreshAsync(ContextWindowRefreshSlot slot, TaskCompletionSource<int?> tcs,
        int timeoutMs, CancellationToken ct)
    {
        try
        {
            var result = await RefreshContextWindowCoreAsync(slot.SessionId, timeoutMs, ct).ConfigureAwait(false);
            tcs.TrySetResult(result);
        }
        catch (OperationCanceledException oce)
        {
            tcs.TrySetCanceled(oce.CancellationToken);
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
        finally
        {
            // 只清自己那一代：较新的刷新已替换槽位时保留它。
            Interlocked.CompareExchange(ref _contextWindowRefresh, null, slot);
        }
    }

    private async Task<int?> RefreshContextWindowCoreAsync(string target, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var result = await _client.RequestAsync(GrokProtocol.Vendor.SessionInfo,
                new JsonObject { ["sessionId"] = target }, timeoutMs, ct).ConfigureAwait(false);
            // ACP 扩展响应可能把载荷包在 {result: …} 信封里（ChatACP unwrapExtResult 同理）。
            var payload = Json.Obj(result) ?? new JsonObject();
            if (payload["result"] is JsonObject wrapped) payload = wrapped;
            var context = Json.Obj(payload["context"]);
            var total = Json.IntOf(context, "total");
            var used = Json.IntOf(context, "used");
            SetSessionContextWindow(target, total);
            if (total is { } window && window > 0)
                Emit($"x.ai/session/info -> context.total={window:N0} used={used?.ToString("N0") ?? "?"}");
            return ContextWindowTokensFor(target);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 只有「agent 未实现该扩展」（非 grok / 老版本）才整场跳过：超时、通道重建这类瞬态
            // 失败必须保留重试，否则建会话时一次 4 s 超时就让分母整场停在缺省 250,000。
            var permanent = IsMethodNotFound(ex);
            if (permanent) _sessionInfoUnavailable = true;
            Emit($"x.ai/session/info unavailable: {ex.Message} (permanent={permanent})");
            return ContextWindowTokensFor(target);
        }
    }

    /// <summary>agent 明确表示没有该方法（JSON-RPC -32601 / method not found）。</summary>
    private static bool IsMethodNotFound(Exception ex) =>
        ex is AcpProtocolException { RpcCode: -32601 } ||
        ex.Message.Contains("method not found", StringComparison.OrdinalIgnoreCase);

    /// <summary>额度查询（<c>_x.ai/billing</c>，15s 超时）。</summary>
    public async Task<GrokBillingSnapshot> GetBillingAsync(CancellationToken ct = default)
    {
        var result = await _client.RequestAsync(GrokProtocol.Billing, new JsonObject(),
            GrokProtocol.BillingTimeoutMs, ct).ConfigureAwait(false);
        return new GrokBillingSnapshot(result);
    }

    /// <summary>
    /// 压缩协议：把本地有界摘要交给 agent，请求它压缩模型侧上下文。
    /// 这是 COAX 侧的 seam；agent 没有这个方法时返回 false，UI 只保留本地摘要态。
    /// 超时 8s：压缩失败不应拖住会话收尾。
    /// </summary>
    /// <summary>
    /// Compact protocol seam (C-27 P2): hand the bounded local summary to the agent.
    /// Unsupported covers a missing session / dead client / JSON-RPC -32601 (terminal, no retry);
    /// Failed covers timeouts and other transient errors (caller backs off and retries).
    /// </summary>
    public async Task<GrokCompactOutcome> CompactAsync(string? summary, CancellationToken ct = default)
    {
        var target = SessionId;
        if (target is null || !_client.IsAlive) return GrokCompactOutcome.Unsupported;
        try
        {
            await _client.RequestAsync(GrokProtocol.Vendor.SessionCompact, new JsonObject
            {
                ["sessionId"] = target,
                ["summary"] = summary ?? "",
            }, 8_000, ct).ConfigureAwait(false);
            Emit("x.ai/session/compact acknowledged");
            return GrokCompactOutcome.Compacted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var permanent = IsMethodNotFound(ex);
            Emit($"x.ai/session/compact unavailable: {ex.Message} (permanent={permanent})");
            return permanent ? GrokCompactOutcome.Unsupported : GrokCompactOutcome.Failed;
        }
    }

    /// <summary>leader 会话关闭（session/close）的超时上限（设计 2026-12-18 §0.6）。</summary>
    public const int LeaderCloseTimeoutMs = 1500;

    /// <summary>
    /// 向 leader 发送 <c>session/close</c>；仅 leader 通道有效，从不抛出，返回 outcome 字符串：
    /// <c>closed</c> / <c>notResident</c> / <c>superseded</c> / <c>error</c> / <c>timeout</c> / <c>skipped</c>。
    /// <para>磁盘历史保留，之后仍可按 <c>session/load</c> 恢复；被接管脱离或 leader 不可达时返回
    /// <c>skipped</c>，由调用方记录并继续释放归属与停连接。</para>
    /// </summary>
    public async Task<string> CloseSessionAsync(int timeoutMs = LeaderCloseTimeoutMs)
    {
        var sid = SessionId ?? "";
        if (_client is null || string.IsNullOrEmpty(sid)
            || (!_leaderAttached && _leaderAddress is null))
            return "skipped";
        // leader 重连退避中 / 连接已断：发不出去，按 skipped 处理。
        if (_leaderLost || !_client.IsAlive) return "skipped";

        var started = Environment.TickCount64;
        string outcome;
        string? error = null;
        try
        {
            var result = await _client.RequestAsync(GrokProtocol.SessionClose,
                new JsonObject { ["sessionId"] = sid }, Math.Max(1, timeoutMs)).ConfigureAwait(false);
            outcome = ParseCloseOutcome(result);
        }
        catch (TimeoutException)
        {
            outcome = "timeout";
        }
        catch (Exception ex)
        {
            outcome = "error";
            error = ex.Message;
        }
        var ms = Environment.TickCount64 - started;
        if (outcome is "timeout" or "error")
            Emit($"[leader-close] sid={sid} outcome={outcome} ms={ms}" +
                 (error is null ? "" : $" error={error}"));
        return outcome;
    }

    /// <summary>
    /// 解析 <c>session/close</c> 响应：读 <c>outcome</c>（缺失回退 <c>_meta["x.ai/closeOutcome"]</c>）；
    /// <c>success == false</c> 或两者都缺时记为 <c>error</c>。
    /// </summary>
    public static string ParseCloseOutcome(JsonObject? result)
    {
        if (result is null) return "error";
        if (Json.BoolOf(result, "success") == false) return "error";
        var outcome = Json.StrOf(result, "outcome");
        if (string.IsNullOrWhiteSpace(outcome))
            outcome = Json.StrOf(Json.Obj(result["_meta"]), "x.ai/closeOutcome");
        return string.IsNullOrWhiteSpace(outcome) ? "error" : outcome.Trim();
    }

    /// <summary>
    /// 停进程：先发 <c>session/cancel</c> 让在途回合自己收尾（解锁挂起的 prompt），
    /// 再关 stdin 并在 <see cref="GrokSessionOptions.StopGraceMs"/> 后强杀整树。
    /// </summary>
    public async Task StopAsync(int? graceMs = null)
    {
        // 有意停止：leader 通道断开不再触发重连。
        _intentionalStop = true;
        try { _reconnectCts?.Cancel(); } catch (Exception) { /* disposed */ }
        CancelInteractions();
        try
        {
            // 停进程是整条连接语义：对全部已知会话发 session/cancel，再全量释放 pending，
            // 避免只按焦点 SessionId 过滤而漏放同连接其他会话的在途 prompt。
            var targets = new HashSet<string>(SessionIds, StringComparer.Ordinal);
            if (SessionId is { Length: > 0 } focus) targets.Add(focus);
            foreach (var target in targets)
                _client.Notify(GrokProtocol.SessionCancel, new JsonObject { ["sessionId"] = target });
            _client.CancelPendingByMethod(GrokProtocol.SessionPrompt,
                new OperationCanceledException("session cancelled by user"));
        }
        catch (Exception) { /* 连接可能已断开 */ }
        await _client.StopAsync(graceMs ?? _options.StopGraceMs, _options.Log).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _intentionalStop = true;
        try { _sessionCts.Cancel(); } catch { /* disposed */ }
        var reconnectCts = _reconnectCts;
        _reconnectCts = null;
        try { reconnectCts?.Cancel(); } catch { /* disposed */ }
        // 会话销毁是最后一次机会：重连任务的 finally 可能永远等不到。
        try { reconnectCts?.Dispose(); } catch { /* disposed */ }
        CancelInteractions();
        try { await _client.DisposeAsync().ConfigureAwait(false); }
        catch { /* 进程已退出 */ }
        if (_terminal is not null) await _terminal.DisposeAsync().ConfigureAwait(false);
        try { _sessionCts.Dispose(); } catch { /* disposed */ }
        await _transcript.DisposeAsync().ConfigureAwait(false);
    }

    // ───────────────────────────── agent → 客户端 ─────────────────────────────

    /// <summary>回放帧判定：抑制标志，或重连成功后仍在固定静默窗口内（实时帧不顺延窗口）。</summary>
    private bool ShouldSuppressReplayFrame()
    {
        if (_suppressReplayFrames) return true;
        var until = Volatile.Read(ref _replaySettleUntil);
        if (until == 0) return false;
        var now = ReplayNow;
        if (now >= until) return false;
        var cap = Volatile.Read(ref _replaySettleCap);
        return cap == 0 || now < cap;
    }

    /// <summary>
    /// 恢复成功后设一次固定静默截止（2 s）；总上限 10 s 从首次置位起算。
    /// 同一上限内再次置位只把截止收窄到上限，避免恢复抖动无限延长抑制。
    /// </summary>
    private void BeginReplaySettle()
    {
        var now = ReplayNow;
        var cap = Volatile.Read(ref _replaySettleCap);
        if (cap == 0 || now >= cap)
        {
            cap = now + ReplaySettleMaxMs;
            Volatile.Write(ref _replaySettleCap, cap);
        }
        Volatile.Write(ref _replaySettleUntil, Math.Min(now + ReplaySettleMs, cap));
    }

    private void OnNotification(string method, JsonObject parameters)
    {
        switch (method)
        {
            case GrokProtocol.SessionUpdate:
            case GrokProtocol.XaiSessionUpdate:
            {
                var update = GrokUpdate.Parse(parameters);
                if (ShouldSuppressReplayFrame())
                {
                    // Reconnect replay: the window already holds this history. Feeding it back
                    // would duplicate rows and could re-trigger turn-level automation.
                    Emit($"[leader] replay frame skipped: {update.RawKind}");
                    return;
                }
                // Leader broadcast resolution: another subscriber answered this tool call.
                // Close the card locally and swallow the JSON-RPC reply (no second answer).
                if (update.RawKind == GrokProtocol.NotificationKind.InteractionResolved)
                {
                    var toolCallId = Json.StrOf(update.Payload, "tool_call_id")
                                     ?? Json.StrOf(update.Payload, "toolCallId");
                    DismissInteraction(toolCallId);
                    Emit($"[leader] interaction_resolved toolCallId={toolCallId ?? "(none)"}");
                    Safe(() => InteractionResolved?.Invoke(toolCallId), "InteractionResolved");
                    return;
                }
                _transcript.AddUpdate(update);
                TrackSessionConfig(update);
                Safe(() => Update?.Invoke(update), "Update");
                return;
            }

            case GrokProtocol.SessionNotification:
            {
                if (ShouldSuppressReplayFrame())
                {
                    Emit($"[leader] replay notification skipped: {method}");
                    return;
                }
                var note = GrokSessionNotification.Parse(parameters);
                Safe(() => SessionNotification?.Invoke(note), "SessionNotification");
                return;
            }

            case GrokProtocol.Vendor.ModelsUpdate:
            {
                var state = GrokModelState.Parse(parameters);
                if (state.AvailableModels.Count > 0) Models = state.AvailableModels;
                if (state.CurrentModelId is { Length: > 0 } current) CurrentModelId = current;
                Safe(() => ModelsChanged?.Invoke(Models), "ModelsChanged");
                return;
            }

            case GrokProtocol.Vendor.SessionsChanged:
            {
                var live = GrokLiveSession.ParseUpserted(parameters);
                Safe(() => LiveSessionsChanged?.Invoke(live), "LiveSessionsChanged");
                return;
            }

            default:
                // 未识别的 vendor 方法一律软处理（实测共 12 种 _x.ai/* 通知）。
                Safe(() => VendorNotification?.Invoke(method, parameters), "VendorNotification");
                return;
        }
    }

    /// <summary>
    /// 会话模式与配置项随通知漂移：<c>current_mode_update</c> 带新模式 id，
    /// <c>config_option_update</c> 带完整 configOptions（nx 的 `sessionConfig` 同源）。
    /// </summary>
    private void TrackSessionConfig(GrokUpdate update)
    {
        switch (update.Kind)
        {
            case GrokUpdateKind.CurrentModeUpdate:
            {
                var modeId = Json.StrOf(update.Payload, "currentModeId") ?? Json.StrOf(update.Payload, "modeId");
                if (modeId is { Length: > 0 } && !string.Equals(CurrentModeId, modeId, StringComparison.Ordinal))
                {
                    CurrentModeId = modeId;
                    Safe(() => SessionConfigChanged?.Invoke(), "SessionConfigChanged");
                }
                return;
            }

            case GrokUpdateKind.ConfigOptionUpdate:
            {
                var options = GrokConfigOption.ParseList(update.Payload["configOptions"]);
                if (options.Count == 0) return;
                ConfigOptions = options;
                Safe(() => SessionConfigChanged?.Invoke(), "SessionConfigChanged");
                return;
            }
        }
    }

    /// <summary>
    /// One interaction (permission / elicitation / exit plan), one answer. A re-delivered request
    /// for the same <c>toolCallId</c> joins the pending promise instead of stacking a second card
    /// (ChatACP §6.5). A resolution from another leader subscriber returns
    /// <see cref="AcpClient.SkipReply"/> so the JSON-RPC reply is swallowed.
    /// </summary>
    private Task<object?> RunInteractionAsync(string? toolCallId, Func<Task<object?>> respond)
    {
        lock (_interactionGate)
        {
            if (toolCallId is { Length: > 0 } &&
                _pendingInteractions.TryGetValue(toolCallId, out var existing))
            {
                Emit($"[leader] duplicate interaction joined: {toolCallId}");
                return existing.Completion;
            }

            var pending = new PendingInteraction(toolCallId);
            pending.Completion = AwaitInteractionAsync(pending, respond);
            if (toolCallId is { Length: > 0 }) _pendingInteractions[toolCallId] = pending;
            _ = pending.Completion.ContinueWith(_ =>
            {
                lock (_interactionGate)
                {
                    if (toolCallId is { Length: > 0 } &&
                        _pendingInteractions.TryGetValue(toolCallId, out var current) &&
                        ReferenceEquals(current, pending))
                    {
                        _pendingInteractions.Remove(toolCallId);
                    }
                }
            }, TaskScheduler.Default);
            return pending.Completion;
        }
    }

    private static async Task<object?> AwaitInteractionAsync(PendingInteraction pending, Func<Task<object?>> respond)
    {
        var answer = respond();
        var winner = await Task.WhenAny(answer, pending.Dismissed.Task).ConfigureAwait(false);
        return ReferenceEquals(winner, pending.Dismissed.Task)
            ? await pending.Dismissed.Task.ConfigureAwait(false)
            : await answer.ConfigureAwait(false);
    }

    /// <summary>Close one pending interaction locally; the ACP reply is already owed elsewhere.</summary>
    private void DismissInteraction(string? toolCallId)
    {
        PendingInteraction? pending = null;
        lock (_interactionGate)
        {
            if (toolCallId is { Length: > 0 } &&
                _pendingInteractions.TryGetValue(toolCallId, out var found))
            {
                _pendingInteractions.Remove(toolCallId);
                pending = found;
            }
        }
        pending?.Dismissed.TrySetResult(AcpClient.SkipReply);
    }

    /// <summary>
    /// Cancel every pending interaction (turn cancel / stop / detach): close the cards and
    /// swallow the replies, mirroring ChatACP <c>cancelAll</c>.
    /// </summary>
    public void CancelInteractions()
    {
        List<PendingInteraction> pending;
        lock (_interactionGate)
        {
            pending = _pendingInteractions.Values.ToList();
            _pendingInteractions.Clear();
        }
        foreach (var item in pending)
        {
            item.Dismissed.TrySetResult(AcpClient.SkipReply);
            var id = item.ToolCallId;
            Safe(() => InteractionResolved?.Invoke(id), "InteractionResolved");
        }
    }

    private static string? InteractionToolCallId(JsonObject parameters)
    {
        var inner = Json.Obj(parameters["params"]) ?? parameters;
        return Json.StrOf(inner, "toolCallId")
               ?? Json.StrOf(inner, "tool_call_id")
               ?? Json.StrOf(Json.Obj(parameters["_meta"]) ?? new JsonObject(), "toolCallId");
    }

    private async Task<object?> HandleReverseRequestAsync(string method, JsonObject p)
    {
        try
        {
            return await HandleReverseCoreAsync(method, p).ConfigureAwait(false);
        }
        catch (AcpException ex)
        {
            // 把 ACP 错误码透出给 agent（Core 按 RpcCode 生成 JSON-RPC error，data 带业务错误码）。
            throw new AcpProtocolException(ex.Message, ex.RpcCode, ex.Code);
        }
    }

    private async Task<object?> HandleReverseCoreAsync(string method, JsonObject p)
    {
        lock (_reverseGate)
        {
            _reverseCounts[method] = _reverseCounts.TryGetValue(method, out var n) ? n + 1 : 1;
        }

        switch (method)
        {
            case GrokProtocol.FsReadTextFile:
            case GrokProtocol.FsWriteTextFile:
                if (_fs is null)
                    throw new AcpException($"fs bridge disabled; cannot serve {method}");
                if (method == GrokProtocol.FsReadTextFile && !_options.FsReadEnabled)
                    throw new AcpException("fs read capability is disabled for this agent");
                if (method == GrokProtocol.FsWriteTextFile && !_options.FsWriteEnabled)
                    throw new AcpException("fs write capability is disabled for this agent");
                return await _fs.HandleAsync(method, p).ConfigureAwait(false);

            case GrokProtocol.TerminalCreate:
            case GrokProtocol.TerminalOutput:
            case GrokProtocol.TerminalWaitForExit:
            case GrokProtocol.TerminalKill:
            case GrokProtocol.TerminalRelease:
                if (_terminal is null)
                    throw new AcpException($"terminal bridge disabled; cannot serve {method}");
                return await _terminal.HandleAsync(method, p, _sessionCts.Token).ConfigureAwait(false);

            case GrokProtocol.SessionRequestPermission:
            {
                var request = GrokPermissionRequest.Parse(p);
                return await RunInteractionAsync(request.ToolCallId, async () =>
                {
                    Safe(() => PermissionRequested?.Invoke(request), "PermissionRequested");
                    var selector = PermissionSelector;
                    var optionId = selector is not null
                        ? await selector(request).ConfigureAwait(false)
                        : null;
                    return new JsonObject
                    {
                        ["outcome"] = optionId is null
                            ? new JsonObject { ["outcome"] = "cancelled" }
                            : new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId },
                    };
                }).ConfigureAwait(false);
            }

            case GrokProtocol.ElicitationCreate:
            {
                var toolCallId = InteractionToolCallId(p);
                return await RunInteractionAsync(toolCallId, async () =>
                {
                    var handler = ElicitationHandler;
                    if (handler is null) return new JsonObject { ["action"] = "decline" };
                    return await handler(p).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            case GrokProtocol.Vendor.ExitPlanMode:
            {
                var toolCallId = InteractionToolCallId(p);
                return await RunInteractionAsync(toolCallId, async () =>
                {
                    var handler = ExitPlanModeHandler;
                    if (handler is null) return new JsonObject { ["outcome"] = "cancelled" };
                    return await handler(p).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            default:
                if (GrokProtocol.IsVendorExtensionMethod(method))
                {
                    // 未实现的 x.ai/* / _x.ai/* 反向请求：软 ack 空结果，不打断 agent。
                    return new JsonObject();
                }
                throw new AcpException($"method not found: {method}", rpcCode: -32601);
        }
    }

    private void Emit(string message)
    {
        Log?.Invoke(message);
        _options.Log?.Invoke(message);
    }

    private void Safe(Action action, string name)
    {
        try { action(); }
        catch (Exception ex)
        {
            // Release 构建下 Debug.WriteLine 不可见：伴随日志通道留一条（审计 D-10）。
            System.Diagnostics.Debug.WriteLine($"[coax] handler {name} threw: {ex}");
            Emit($"[coax] handler {name} threw: {ex.Message}");
        }
    }
}
