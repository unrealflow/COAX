using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp.Leader;
using Coax.Acp.Remote;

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

    /// <summary>
    /// COAX 进程私有的 leader supervisor：非空时 leader 连接只走它拉起的私有端点和进程，
    /// 不再探测 / 接入共享 leader。桌面端见 <see cref="GrokPrivateLeaderSupervisor.Shared"/>。
    /// </summary>
    public GrokPrivateLeaderSupervisor? LeaderSupervisor { get; init; }

    /// <summary>
    /// SSH 远端模式：非空时会话的 leader / stdio / 反向桥全部作用在远端主机（见 <see cref="SshRemote"/>）。
    /// null = 本机会话。
    /// </summary>
    public SshRemote? Remote { get; init; }

    /// <summary>
    /// 一条连接上同时承载多个需要收流的会话（worker 标签页）：session/update 按 sessionId
    /// 落到各自会话，不因不是当前焦点会话而丢弃。主会话保持 false：只收当前 / 正在加载的
    /// 会话，子代理等外部会话的流不会混进主会话。
    /// </summary>
    public bool MultiSession { get; init; }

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

    /// <summary>主从工作区：会话绑定槽位目录时替换执行 cwd，其余启动配置原样保留。</summary>
    public GrokSessionOptions WithCwd(string cwd) => Clone(Log, ExtraEnv, cwd);

    private GrokSessionOptions Clone(Action<string>? log, IReadOnlyDictionary<string, string> env,
        string? cwd = null) => new()
    {
        Cwd = string.IsNullOrWhiteSpace(cwd) ? Cwd : cwd,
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
        LeaderSupervisor = LeaderSupervisor,
        Remote = Remote,
        MultiSession = MultiSession,
        Log = log,
        Transcript = Transcript,
    };
}

/// <summary>
/// 单个 Grok ACP 会话门面（B4-3 拆分后）：保留全部公共 API、事件与 StartAsync / StopAsync /
/// DisposeAsync 编排；连接 / 传输（AcpClient、leader 接入与重连、宿主恢复、回放静默窗）
/// 委托给 <see cref="GrokConnection"/>，per-session 状态机（会话 id、上下文窗口、交互卡片、
/// 取消域、权限 / elicitation）委托给 <see cref="GrokSessionState"/>。
/// 复用 Core 的 <see cref="AcpClient"/>（JSON-RPC over stdio、进程树终止止、stderr 排空）。
/// </summary>
public sealed class GrokSession : IAsyncDisposable
{
    private readonly GrokSessionOptions _options;
    private readonly GrokFsBridge? _fs;
    private readonly GrokTerminalBridge? _terminal;
    private readonly TranscriptRecorder _transcript;
    private readonly GrokSessionState _state;
    private readonly GrokConnection _connection;

    /// <summary>测试缝：回放静默窗时钟（生产为 null，使用 Environment.TickCount64）。</summary>
    internal static Func<long>? TickCountForTest;

    /// <summary>测试缝：宿主恢复连接钩子（生产为 null，走真实 <see cref="AcpHostTransport.ConnectAsync"/>）。</summary>
    internal static Func<GrokLaunchProfile, CancellationToken, Task<IAcpDuplex>>? HostConnectForTest;

    public GrokSession(GrokSessionOptions options)
    {
        _options = options;
        _transcript = options.Transcript ?? new TranscriptRecorder();
        _state = new GrokSessionState(this);
        _connection = new GrokConnection(this);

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

    internal GrokSessionOptions Options => _options;
    internal GrokSessionState State => _state;
    internal GrokConnection Connection => _connection;

    // ───────────────────────────── 状态 ─────────────────────────────

    public GrokInitializeResult? InitializeResult => _state.InitializeResult;

    public IReadOnlyList<GrokModelInfo> Models => _state.Models;

    /// <summary>当前模型 id（initialize / session/new / set_model / 厂商 models 更新上报）。</summary>
    public string? CurrentModelId => _state.CurrentModelId;

    /// <summary>会话模式（<c>session/new</c> 的 <c>modes</c>；nx 的 MODE 下拉数据源）。</summary>
    public IReadOnlyList<GrokSessionMode> Modes => _state.Modes;

    /// <summary>当前模式 id（<c>current_mode_update</c> 通知会改写）。</summary>
    public string? CurrentModeId => _state.CurrentModeId;

    /// <summary>会话级配置项（<c>configOptions</c>：reasoning_effort 等的当前值）。</summary>
    public IReadOnlyList<GrokConfigOption> ConfigOptions => _state.ConfigOptions;

    /// <summary>指定会话的模式 id：多会话连接的 worker 面板按各自会话读取（无快照退回连接级值）。</summary>
    public string? ModeIdForSession(string? sessionId) => _state.ModeIdForSession(sessionId);

    /// <summary>指定会话的配置项：多会话连接各存一份（无快照退回连接级值）。</summary>
    public IReadOnlyList<GrokConfigOption> ConfigOptionsForSession(string? sessionId) =>
        _state.ConfigOptionsForSession(sessionId);

    public string? SessionId
    {
        get => _state.SessionId;
        private set => _state.SessionId = value;
    }

    /// <summary>
    /// 本连接上已创建的会话 id（ACP 允许一条 stdio 连接承载多个会话）。
    /// 与 nx 的 worker 会话标签页同源：一个 worker 进程可以有多个会话，焦点在其中切换。
    /// </summary>
    public IReadOnlyList<string> SessionIds => _state.SessionIds;

    /// <summary>
    /// 子代理（子会话）的流式更新：按 child session id 交给子代理卡片（C1）。
    /// 这些帧不进父会话档案、不进主会话 <see cref="Update"/>，也不参与会话级配置跟踪。
    /// </summary>
    public event Action<string, GrokUpdate>? ChildSessionUpdate;

    /// <summary>把焦点切到某个已创建的会话：后续 prompt / cancel / set_model 都打给它（nx 的 focusSession）。</summary>
    public bool ActivateSession(string sessionId) => _state.ActivateSession(sessionId);

    public string Cwd => _options.Cwd;

    /// <summary>
    /// <c>session/load</c> 成功后实际使用的 cwd（summary.json 里记的形态）；未载入 / 已回退
    /// <c>session/new</c> 时为 null。leader claim 必须按这个 cwd 建键，否则跨工作区载入同一
    /// 会话时两个窗口会各写一份 owner（2026-12-01 审计 D-04）。
    /// </summary>
    public string? LoadedCwd => _state.LoadedCwd;

    public int? ProcessId => _connection.Client.Pid;

    /// <summary>接入共享 leader 时为管道地址；本地 stdio 会话为 null。</summary>
    public string? LeaderAddress => _connection.LeaderAddress;

    /// <summary>当前是否由 leader 共享实例承载（断线走重连而非进程退出）。</summary>
    public bool LeaderAttached => _connection.LeaderAttached;

    /// <summary>leader 重连后的 session/load 重放窗口：重放帧只做日志，不再触达 UI 与回合结算。</summary>
    public bool IsReplayingFrames => _connection.IsReplayingFrames;

    public bool IsAlive => _connection.Client.IsAlive;

    public TranscriptRecorder Transcript => _transcript;

    public GrokFsBridge? FsBridge => _fs;

    public GrokTerminalBridge? TerminalBridge => _terminal;

    public string? StderrTail => _connection.Client.StderrTail;

    /// <summary>报文抓取钩子（透传到 AcpClient）：诊断与 Inspector（§4.13）共用。</summary>
    public Action<string, string>? WireTap
    {
        get => _connection.Client.WireTap;
        set => _connection.Client.WireTap = value;
    }

    public GrokLaunchProfile? LaunchProfile
    {
        get => _connection.LaunchProfile;
        private set => _connection.LaunchProfile = value;
    }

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

    public event Action<int?>? ProcessExited
    {
        add { _connection.ProcessExited += value; }
        remove { _connection.ProcessExited -= value; }
    }

    /// <summary>
    /// 交互已在别处解决（leader 的 <c>interaction_resolved</c>）：参数是该交互的 <c>toolCallId</c>。
    /// 本地卡片据此关闭；对应的 JSON-RPC 回包已被吞掉（不会二次应答）。
    /// </summary>
    public event Action<string?>? InteractionResolved;

    /// <summary>leader 断线，进入退避重连（重连期的新回合会在 <see cref="PromptAsync"/> 里等待）。</summary>
    public event Action? LeaderReconnecting
    {
        add { _connection.LeaderReconnecting += value; }
        remove { _connection.LeaderReconnecting -= value; }
    }

    /// <summary>leader 断线后重连并完成 session/load 重放。</summary>
    public event Action? LeaderReconnected
    {
        add { _connection.LeaderReconnected += value; }
        remove { _connection.LeaderReconnected -= value; }
    }

    /// <summary>leader 重连预算耗尽：会话按不可用结算（上层可提示 / 重启）。</summary>
    public event Action? LeaderReconnectGaveUp
    {
        add { _connection.LeaderReconnectGaveUp += value; }
        remove { _connection.LeaderReconnectGaveUp -= value; }
    }

    /// <summary>agent 宿主进程退出，正在退避重启并 session/load（恢复期的新回合排队）。</summary>
    public event Action? HostReconnecting
    {
        add { _connection.HostReconnecting += value; }
        remove { _connection.HostReconnecting -= value; }
    }

    /// <summary>宿主已重启并完成 initialize + session/load。</summary>
    public event Action? HostReconnected
    {
        add { _connection.HostReconnected += value; }
        remove { _connection.HostReconnected -= value; }
    }

    /// <summary>宿主恢复预算耗尽：会话按不可用结算（同时会触发 <see cref="ProcessExited"/>）。</summary>
    public event Action? HostReconnectGaveUp
    {
        add { _connection.HostReconnectGaveUp += value; }
        remove { _connection.HostReconnectGaveUp -= value; }
    }

    /// <summary>当前是否处在 leader 退避重连窗口（含 session/load）。</summary>
    public bool IsLeaderReconnecting => _connection.IsLeaderReconnecting;

    /// <summary>当前是否处在宿主重启窗口。</summary>
    public bool IsHostRecovering => _connection.IsHostRecovering;

    /// <summary>任一连接恢复（leader 重连 / 宿主重启）正在进行：新回合必须等它收敛。</summary>
    public bool IsRecovering => _connection.IsRecovering;

    /// <summary>leader 通道当前是否可用（重连失败 / 已 detach 后为 false）。</summary>
    public bool IsLeaderAttached => _connection.IsLeaderAttached;

    /// <summary>leader 模式曾接入、但重连预算耗尽或已被接管：新回合应直接失败。</summary>
    public bool LeaderUnavailable => _connection.LeaderUnavailable;

    /// <summary>宿主曾接上、但恢复预算耗尽：新回合应直接失败。</summary>
    public bool HostUnavailable => _connection.HostUnavailable;

    /// <summary>
    /// 等当前重连收敛（成功或放弃）；没有重连在进行时立即返回。
    /// 对齐 ChatACP <c>ensureReady</c>：重连拥有连接期间，新回合必须等它结算。
    /// </summary>
    public Task WaitForReconnectAsync(CancellationToken ct = default) => _connection.WaitForReconnectAsync(ct);

    public event Action<string>? Log
    {
        add { _connection.Log += value; }
        remove { _connection.Log -= value; }
    }

    // ───────────────────────────── 可替换策略 ─────────────────────────────

    /// <summary>权限选择器：返回 optionId；null 视为拒绝。未接线时默认拒绝（返回 cancelled）。</summary>
    public Func<GrokPermissionRequest, Task<string?>>? PermissionSelector
    {
        get => _state.PermissionSelector;
        set => _state.PermissionSelector = value;
    }

    /// <summary>elicitation 应答；默认拒绝（桌面版后续接表单 UI）。</summary>
    public Func<JsonObject, Task<JsonObject>>? ElicitationHandler
    {
        get => _state.ElicitationHandler;
        set => _state.ElicitationHandler = value;
    }

    /// <summary>
    /// grok <c>_x.ai/exit_plan_mode</c>：返回 <c>{outcome: approved|cancelled|abandoned, feedback?}</c>。
    /// 未接线时回 <c>cancelled</c>，让工具拿到可反序列化的强类型结果（空对象会让工具失败）。
    /// </summary>
    public Func<JsonObject, Task<JsonObject>>? ExitPlanModeHandler
    {
        get => _state.ExitPlanModeHandler;
        set => _state.ExitPlanModeHandler = value;
    }

    /// <summary>
    /// grok 原生 <c>ask_user_question</c>：返回 <c>{outcome: accepted|cancelled|skip_interview, …}</c>。
    /// 未接线时回 <c>cancelled</c>（空对象会被 grok 判成缺 <c>outcome</c>，工具直接失败）。
    /// </summary>
    public Func<JsonObject, Task<JsonObject>>? AskUserQuestionHandler
    {
        get => _state.AskUserQuestionHandler;
        set => _state.AskUserQuestionHandler = value;
    }

    /// <summary>
    /// 已识别的反向方法集合（用于诊断与测试断言）。
    /// 返回快照：写入发生在 ACP 读线程，UI/诊断线程会枚举它，直接暴露活动字典会抛
    /// <c>InvalidOperationException: Collection was modified</c>。
    /// </summary>
    public IReadOnlyDictionary<string, int> ReverseRequestCounts => _state.ReverseRequestCounts;

    // ───────────────────────────── 生命周期 ─────────────────────────────

    public Task StartAsync(CancellationToken ct = default) => _connection.StartAsync(ct);

    /// <summary>本次会话是否真的接入了 ACP 宿主进程（false = 回退同进程 stdio）。</summary>
    public bool HostTransportActive => _connection.HostTransportActive;

    /// <summary>
    /// agent 是否跑在本进程之外：宿主管道与共享 leader 守护进程都算。
    /// 只有两条外部通道都不可用、回退到同进程 stdio 时才是 false。
    /// </summary>
    public bool AgentIsolated => _connection.HostTransportActive || _connection.LeaderAttached;

    /// <summary>
    /// 别的窗口接管本会话：停止驱动这条 leader 连接（保留远端会话），不再自动重连。
    /// 上层随后释放 claim，把驱动权交给新窗口（ChatACP §7.4）。
    /// </summary>
    public Task DetachLeaderAsync(string reason) => _connection.DetachLeaderAsync(reason);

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
    public Task<GrokAuthResult> AuthenticateAsync(string methodId, CancellationToken ct = default) =>
        _state.AuthenticateAsync(methodId, ct);

    public Task<GrokSessionCreated> NewSessionAsync(
        IReadOnlyList<JsonObject>? mcpServers = null, CancellationToken ct = default) =>
        _state.NewSessionAsync(mcpServers, ct);

    /// <summary>上一次 session/load 失败后回退到了 session/new（上层据此提示「载入失败，已新建会话」）。</summary>
    public bool LastLoadFellBack => _state.LastLoadFellBack;

    /// <summary>回退原因（RPC 失败原文 / 能力位声明）。</summary>
    public string? LastLoadError => _state.LastLoadError;

    /// <summary>
    /// 加载已有会话（Grok 声明 <c>loadSession=true</c>）。对齐 ChatACP 基线
    /// （<c>src/acp-module/acp/agent.ts:1911-2000</c>）：
    /// 1) 能力位显式 <c>loadSession=false</c> 时不发注定失败的 RPC；
    /// 2) <c>cwd</c> 用 summary.json 里记的形态（正斜杠会让 Grok 报 FS_NOT_FOUND）；
    /// 3) <c>mcpServers</c> 与 session/new 同一份，载入的会话仍带宿主 MCP；
    /// 4) Grok 常省略顶层 sessionId，真值在 <c>_meta.sessionId</c>（见 <see cref="GrokSessionCreated.Parse"/>）。
    /// 失败时回退 session/new，避免用户停在「启动失败」。
    /// </summary>
    public Task<GrokSessionCreated> LoadSessionAsync(
        string sessionId,
        IReadOnlyList<JsonObject>? mcpServers = null,
        CancellationToken ct = default) =>
        _state.LoadSessionAsync(sessionId, mcpServers, ct);

    /// <summary>内置 loopback MCP 的握手预算：吸收窗口启动期宿主抖动（grok 默认 30 s）。</summary>
    public const int McpStartupTimeoutMs = 90_000;

    /// <summary>
    /// 重新下发当前会话的 MCP 列表（<c>_x.ai/session/update_mcp_servers</c>）。
    /// 握手失败的端点由调用方筛出后重发；老壳回 -32601 时返回 false，不等同于会话失败。
    /// </summary>
    public Task<bool> UpdateMcpServersAsync(
        IReadOnlyList<JsonObject> servers, int timeoutMs = 20_000, CancellationToken ct = default) =>
        _state.UpdateMcpServersAsync(servers, timeoutMs, ct);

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
    public Task<GrokPromptResult> PromptAsync(string? sessionId, IReadOnlyList<JsonObject> blocks,
        CancellationToken ct = default) =>
        _state.PromptAsync(sessionId, blocks, ct);

    /// <summary>
    /// 取消当前回合：发 <c>session/cancel</c> 通知，并强制解锁挂起的 <c>session/prompt</c>
    /// （应答即使后续到达也已被丢弃，与 ChatACP 的取消语义一致）。
    /// </summary>
    public Task CancelAsync() => CancelAsync(null);

    /// <summary>取消某个会话的当前回合；<paramref name="sessionId"/> 为空时取消焦点会话。</summary>
    public Task CancelAsync(string? sessionId) => _state.CancelAsync(sessionId);

    public Task SetModelAsync(string modelId, CancellationToken ct = default) =>
        SetModelAsync(modelId, null, ct);

    public Task SetModelAsync(string modelId, string? sessionId, CancellationToken ct = default) =>
        _state.SetModelAsync(modelId, sessionId, ct);

    /// <summary>切会话模式（ACP <c>session/set_mode</c>）。</summary>
    public Task SetModeAsync(string modeId, CancellationToken ct = default) =>
        SetModeAsync(modeId, null, ct);

    public Task SetModeAsync(string modeId, string? sessionId, CancellationToken ct = default) =>
        _state.SetModeAsync(modeId, sessionId, ct);

    public Task<JsonObject> SetConfigOptionAsync(string configId, string value, CancellationToken ct = default) =>
        SetConfigOptionAsync(configId, value, null, ct);

    /// <summary>
    /// 改一个会话级选项。文档口径的载荷是 <c>{sessionId,configId,value:{value:"&lt;id&gt;"}}</c>
    /// （grok 的 <c>value</c> 是对象而非裸字符串，见 docs/user-guide 的 17-sessions 示例与
    /// 15-agent-mode 的取值形状表）；响应是完整更新后的 configOptions 列表。
    /// </summary>
    public Task<JsonObject> SetConfigOptionAsync(string configId, string value, string? sessionId,
        CancellationToken ct = default) =>
        _state.SetConfigOptionAsync(configId, value, sessionId, ct);

    // ─────────────────────── 上下文窗口（_x.ai/session/info） ───────────────────────

    /// <summary>窗口变化（含「从有到无」）：主输入栏 / worker 环的分母随之刷新。</summary>
    public event Action<int?>? ContextWindowChanged;

    /// <summary>
    /// 模型 catalog 里该模型声明的窗口（tokens）：<c>_meta.contextWindows</c> 的最大值，
    /// 其次 <c>_meta.totalContextTokens</c>（与 ChatACP <c>modelContextWindows</c> 同口径）。
    /// <c>modelId</c> 缺省用当前模型；模型不在 catalog 里返回 null。
    /// </summary>
    public int? ModelContextWindow(string? modelId = null) => _state.ModelContextWindow(modelId);

    /// <summary>
    /// 本会话有效窗口：agent 报的 session 值（会反映 override）优先，其次模型元数据；
    /// 都没有返回 null —— 调用方再回落 <c>chatacp.contextWindow</c> 等价缺省（250000）。
    /// </summary>
    public int? ContextWindowTokens => _state.ContextWindowTokens;

    /// <summary>写入当前焦点会话的 agent 上报窗口；非法值按「未上报」处理并广播。</summary>
    public void SetSessionContextWindow(int? tokens) => _state.SetSessionContextWindow(tokens);

    /// <summary>写入指定会话的 agent 上报窗口（按会话缓存，互不覆盖）。</summary>
    public void SetSessionContextWindow(string? sessionId, int? tokens) =>
        _state.SetSessionContextWindow(sessionId, tokens);

    /// <summary>
    /// 向 agent 读一次本会话有效窗口（Grok <c>_x.ai/session/info</c>）。
    /// 尽力而为：agent 未实现该扩展 / 超时都只记日志并保持当前缓存；同会话并发调用共享同一个请求。
    /// </summary>
    public Task<int?> RefreshContextWindowAsync(int timeoutMs = 4_000, CancellationToken ct = default) =>
        _state.RefreshContextWindowAsync(timeoutMs, ct);

    /// <summary>按会话刷新上下文窗口（sessionId 为空时用当前焦点会话）。</summary>
    public Task<int?> RefreshContextWindowAsync(string? sessionId, int timeoutMs = 4_000, CancellationToken ct = default) =>
        _state.RefreshContextWindowAsync(sessionId, timeoutMs, ct);

    /// <summary>额度查询（<c>_x.ai/billing</c>，15s 超时）。</summary>
    public Task<GrokBillingSnapshot> GetBillingAsync(CancellationToken ct = default) => _state.GetBillingAsync(ct);

    /// <summary>
    /// 压缩协议（C-27 P2）：把本地有界摘要交给 agent，请求它压缩模型侧上下文。
    /// <see cref="GrokCompactOutcome.Unsupported"/> 表示终态不重试（会话未就绪 / client 已断 /
    /// JSON-RPC -32601 method not found）；<see cref="GrokCompactOutcome.Failed"/> 表示超时、取消或
    /// 其他瞬态错误，调用方按退避重试；<see cref="GrokCompactOutcome.Compacted"/> 表示 agent 已确认。
    /// 超时 8s：压缩失败不应拖住会话收尾。
    /// </summary>
    public Task<GrokCompactOutcome> CompactAsync(string? summary, CancellationToken ct = default) =>
        _state.CompactAsync(summary, ct);

    /// <summary>leader 会话关闭（session/close）的超时上限（设计 2026-12-18 §0.6）。</summary>
    public const int LeaderCloseTimeoutMs = 1500;

    /// <summary>leader 在册会话列表（_x.ai/sessions/list）的超时上限。</summary>
    public const int LeaderListTimeoutMs = 3000;

    /// <summary>
    /// 向 leader 发送 <c>session/close</c>；仅 leader 通道有效，从不抛出，返回 outcome 字符串：
    /// <c>closed</c> / <c>notResident</c> / <c>superseded</c> / <c>error</c> / <c>timeout</c> / <c>skipped</c>。
    /// <para>磁盘历史保留，之后仍可按 <c>session/load</c> 恢复；被接管脱离或 leader 不可达时返回
    /// <c>skipped</c>，由调用方记录并继续释放归属与停连接。</para>
    /// </summary>
    public Task<string> CloseSessionAsync(int timeoutMs = LeaderCloseTimeoutMs) =>
        _state.CloseSessionAsync(timeoutMs);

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
        _connection.BeginIntentionalStop();
        _connection.CancelReconnect();
        _state.CancelInteractions();
        // 停进程是整条连接语义：对全部已知会话发 session/cancel，再全量释放 pending，
        // 避免只按焦点 SessionId 过滤而漏放同连接其他会话的在途 prompt。
        _connection.CancelAllPending(_state.SessionIds, _state.SessionId);
        await _connection.StopClientAsync(graceMs ?? _options.StopGraceMs).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _connection.BeginIntentionalStop();
        _state.CancelSessionToken();
        _connection.CancelAndDisposeReconnectCts();
        _state.CancelInteractions();
        try { await _connection.DisposeClientAsync().ConfigureAwait(false); }
        catch { /* 进程已退出 */ }
        if (_terminal is not null) await _terminal.DisposeAsync().ConfigureAwait(false);
        _state.DisposeSessionToken();
        await _transcript.DisposeAsync().ConfigureAwait(false);
    }

    // ───────────────────────────── agent → 客户端 ─────────────────────────────

    internal void OnNotification(string method, JsonObject parameters)
    {
        switch (method)
        {
            case GrokProtocol.SessionUpdate:
            case GrokProtocol.XaiSessionUpdate:
            {
                var update = GrokUpdate.Parse(parameters);
                if (_connection.ShouldSuppressReplayFrame())
                {
                    // Reconnect replay: the window already holds this history. Feeding it back
                    // would duplicate rows and could re-trigger turn-level automation.
                    Emit($"[leader] replay frame skipped: {update.RawKind}");
                    return;
                }
                // Leader broadcast resolution: another subscriber answered this tool call.
                // Close the card locally and swallow the JSON-RPC reply (no second answer).
                // 先于会话过滤：权限请求不走按会话过滤，子代理的审批卡可能挂在本会话上，
                // 而解决帧带的是子会话 id；按 toolCallId 关卡片对未知 id 是无操作。
                if (update.RawKind == GrokProtocol.NotificationKind.InteractionResolved)
                {
                    var toolCallId = Json.StrOf(update.Payload, "tool_call_id")
                                     ?? Json.StrOf(update.Payload, "toolCallId");
                    _state.DismissInteraction(toolCallId);
                    Emit($"[leader] interaction_resolved toolCallId={toolCallId ?? "(none)"}");
                    Safe(() => InteractionResolved?.Invoke(toolCallId), "InteractionResolved");
                    return;
                }
                // 子代理的子会话流：只进子代理卡片（C1），不写父档案、不触发主会话 Update。
                if (update.SessionId is { Length: > 0 } childSessionId
                    && _state.KnowsChildSession(childSessionId))
                {
                    if (update.RawKind is GrokProtocol.UpdateKind.UserMessageChunk
                        or GrokProtocol.UpdateKind.AgentThoughtChunk
                        or GrokProtocol.UpdateKind.AgentMessageChunk
                        or GrokProtocol.UpdateKind.ToolCall
                        or GrokProtocol.UpdateKind.ToolCallUpdate)
                    {
                        Safe(() => ChildSessionUpdate?.Invoke(childSessionId, update), "ChildSessionUpdate");
                    }
                    return;
                }
                if (IsForeignSession(update.SessionId))
                {
                    NoteForeignSession(update.SessionId, update.RawKind);
                    return;
                }
                _transcript.AddUpdate(update);
                _state.TrackSessionConfig(update);
                Safe(() => Update?.Invoke(update), "Update");
                return;
            }

            case GrokProtocol.SessionNotification:
            {
                if (_connection.ShouldSuppressReplayFrame())
                {
                    Emit($"[leader] replay notification skipped: {method}");
                    return;
                }
                var note = GrokSessionNotification.Parse(parameters);
                // 先登记 child session id：其后子会话的流按它路由进卡片（C1）。登记先于会话过滤，
                // 子通道上的同一份生命周期也能补上映射（与 ChatACP 的 childId 回退同口径）。
                if (note.Subagent is { } subagent)
                {
                    _state.RememberChildSession(subagent.ChildSessionId is { Length: > 0 } childId
                        ? childId
                        : subagent.SubagentId);
                }
                if (IsForeignSession(note.SessionId))
                {
                    NoteForeignSession(note.SessionId, note.Kind);
                    return;
                }
                // live 压缩通知走 `_x.ai/session_notification`（协议文档：auto-compact），
                // 与档案里的 `_x.ai/session/update` 共用下游更新链路，避免被通知分支静默忽略。
                if (GrokUpdate.ParseCompactionNotification(parameters) is { } compaction)
                {
                    _transcript.AddUpdate(compaction);
                    _state.TrackSessionConfig(compaction);
                    Safe(() => Update?.Invoke(compaction), "Update");
                    return;
                }
                Safe(() => SessionNotification?.Invoke(note), "SessionNotification");
                return;
            }

            case GrokProtocol.Vendor.ModelsUpdate:
            {
                var state = GrokModelState.Parse(parameters);
                if (state.AvailableModels.Count > 0) _state.Models = state.AvailableModels;
                if (state.CurrentModelId is { Length: > 0 } current) _state.CurrentModelId = current;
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
    /// 报文是否属于当前会话之外的会话（子代理 / 其它连接上的会话）。
    /// 判定走 <see cref="SessionRouting"/> 的单一规则；多会话连接（worker）额外放行本连接登记过的会话。
    /// </summary>
    private bool IsForeignSession(string? sessionId)
    {
        // 多会话连接：本连接登记过的会话一律放行（hash 查找，避免逐帧复制已知集合）。
        if (_options.MultiSession && sessionId is { Length: > 0 } && _state.KnowsSession(sessionId)) return false;
        var state = new SessionRouteState(_state.SessionId, _state.LoadingSessionId, _state.SessionId);
        return !SessionRouting.Accepts(sessionId, state, allowWhenUnbound: false);
    }

    private readonly object _foreignLogGate = new();
    private readonly HashSet<string> _foreignSessionsLogged = new(StringComparer.Ordinal);
    private int _foreignSessionDrops;

    /// <summary>被按 sessionId 丢弃的外部会话报文数（观测 / 测试用）。</summary>
    internal int ForeignSessionDrops => Volatile.Read(ref _foreignSessionDrops);

    private void NoteForeignSession(string? sessionId, string kind)
    {
        Interlocked.Increment(ref _foreignSessionDrops);
        var sid = sessionId ?? "";
        bool first;
        lock (_foreignLogGate)
        {
            first = _foreignSessionsLogged.Count < 16 && _foreignSessionsLogged.Add(sid);
        }
        if (first) Emit($"[route] foreign session frame dropped: sid={sid} kind={kind}");
    }

    /// <summary>
    /// Cancel every pending interaction (turn cancel / stop / detach): close the cards and
    /// swallow the replies, mirroring ChatACP <c>cancelAll</c>.
    /// </summary>
    public void CancelInteractions() => _state.CancelInteractions();

    internal Task<object?> HandleReverseRequestAsync(string method, JsonObject p) =>
        _state.HandleReverseRequestAsync(method, p);

    internal void Emit(string message) => _connection.Emit(message);

    internal void Safe(Action action, string name) => _connection.Safe(action, name);

    internal void ClearReplaySettle() => _connection.ClearReplaySettle();

    internal void RaiseSessionConfigChanged() =>
        Safe(() => SessionConfigChanged?.Invoke(), "SessionConfigChanged");

    internal void RaiseContextWindowChanged(int? tokens) =>
        Safe(() => ContextWindowChanged?.Invoke(tokens), "ContextWindowChanged");

    internal void RaisePermissionRequested(GrokPermissionRequest request) =>
        Safe(() => PermissionRequested?.Invoke(request), "PermissionRequested");

    internal void RaiseInteractionResolved(string? toolCallId) =>
        Safe(() => InteractionResolved?.Invoke(toolCallId), "InteractionResolved");
}
