using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>WorkspaceRuntime 的依赖与配置（由 MainWindowViewModel 在构造时一次性给定）。</summary>
public sealed class WorkspaceRuntimeOptions
{
    public required string Cwd { get; init; }
    public required string WorkspaceId { get; init; }
    public required Func<GrokSession?> Session { get; init; }
    public required Action<Action> Post { get; init; }
    public required Action<string, string> Log { get; init; }
    public required Func<string, IReadOnlyList<JsonObject>?> McpServersForRole { get; init; }

    /// <summary>chatacp-master 工具实现（主从工作区 Master 会话用；未启用返回 MASTER_WORKER_DISABLED）。</summary>
    public Func<string, JsonObject, string, CancellationToken, Task<JsonObject>>? MasterWorker { get; init; }
    public required Func<JsonObject, CancellationToken, Task<JsonObject>> AskUser { get; init; }
    public required Func<JsonObject> AppSnapshot { get; init; }
    public required Func<JsonObject, Task<JsonObject>> ChangeSnapshot { get; init; }

    /// <summary>session_export：(caller, workerId, cwd, includeThoughts, ct) → 导出结果 JSON。</summary>
    public Func<string, string?, string?, bool, CancellationToken, Task<JsonObject>>? ExportSession { get; init; }

    /// <summary>F5：CLI 的 goto 落到窗口（在 UI 线程执行；headless 也不抢焦点）。</summary>
    public Action<string, string>? GoTo { get; init; }

    /// <summary>F5：file / terminal 命令族落到窗口（同样在 UI 线程，不抢焦点）。异步端口由窗口经 UI 调度器封送。</summary>
    public Action<string>? FileOpen { get; init; }
    public Func<string?, bool, Task<bool>>? FileDiff { get; init; }
    public Func<Task<bool>>? OpenChanged { get; init; }
    public Func<Task<IReadOnlyList<(string Id, string Title, bool Active)>>>? TerminalList { get; init; }
    public Action<string?>? TerminalSplit { get; init; }
    public Func<string?, string, Task<bool>>? TerminalSend { get; init; }
    public Func<string?, Task<(bool Running, long LastOutputTicks)>>? TerminalIdle { get; init; }

    public string? ExecutablePath { get; init; }
    public int MaxWorkers { get; init; }
    public bool WorkersEnabled { get; init; } = true;

    /// <summary>
    /// 本工作区的 worker 是否接机器级 leader 共享后端（默认开；mock agent / 逐字命令行预设除外）。
    /// 与 primary 会话用同一份判定，避免「会话接 leader、worker 各起一个 stdio」的双形态。
    /// </summary>
    public bool LeaderEnabled { get; init; } = true;
    public string? LeaderPipe { get; init; }
    public string? LeaderSocket { get; init; }
    public Coax.Acp.Leader.GrokPrivateLeaderSupervisor? LeaderSupervisor { get; init; }
    public Coax.Acp.Remote.SshRemote? Remote { get; init; }
    public bool AllowWorkerSpawn { get; init; }
    public string InjectMcpToWorkers { get; init; } = "readonly";
    public bool InjectMcpToPrimary { get; init; } = true;
    public bool PrimaryCreateLock { get; init; }

    /// <summary>A3：MCP 工具面由组合根的工厂构造（NativeAOT 显式注册；工厂为空时退回直接构造）。</summary>
    public Func<McpToolSurfaceOptions, Action<string>?, McpToolSurface>? SurfaceFactory { get; init; }

    /// <summary>dsh-cua 中转按需启动时向桌面取配置（关闭 / 未探测到时返回错误原因）。</summary>
    public Func<DshCuaConfigResult>? CuaConfig { get; init; }

    /// <summary>窗口级 agent 终端注册表（P1/P2）：两条终端路径都往它报事件。</summary>
    public AgentTerminals? Terminals { get; init; }

    /// <summary>
    /// 终端快照 / 历史的归属状态。读取委托必须闭包绑定这份状态：
    /// 后台工作区的 agent 不能读到前台工作区的终端（设计文档 §8.2）。
    /// </summary>
    public required WorkspaceState State { get; init; }

    /// <summary>agent 可读取当前终端（P3，默认开）。</summary>
    public bool TerminalSnapshotEnabled { get; init; } = true;

    /// <summary>宿主 MCP 目录 / 检索命中的路径（Quick Open 最近索引）。</summary>
    public Action<string>? PathSeen { get; init; }

    /// <summary>OSC 133 命令历史（P4，默认关）。</summary>
    public bool TerminalHistoryEnabled { get; init; }

    /// <summary>新终端页签是否注入 shell 集成（P4）。</summary>
    public bool ShellIntegration { get; init; }

    /// <summary>全局审批策略：命令类工具只取其中的 deny 结论（固定终止规则之后的一道扩展）。</summary>
    public ChatACP.WorkerServer.Core.Workers.ConfirmPolicy? ConfirmPolicy { get; init; }

    /// <summary>
    /// TODO 自动驾驶的宿主端口（窗口侧实现：建会话 / 发宿主回合 / 忙闲 / git / 通知）。
    /// 返回 null 表示该工作区不起调度器（探针与极简宿主）。
    /// </summary>
    public Func<ITodoAutopilotHost?>? TodoHost { get; init; }
}

/// <summary>
/// 单个工作区的服务容器（§5 P0-1）：一切按 <c>Cwd</c> 构造、随工作区走的重资源都在这里
/// （终端 PTY / worker 池 / workflow / 宿主工具桥 / MCP 宿主 / 记忆与变更台账）。
/// 文件树与文件查看器是视图层状态，自动化调度与 VPN 客户端是进程内对象，都不进这里。
/// 空工作区不建本对象：<see cref="MainWindowViewModel"/> 在首个 agent / 终端请求 / 打开 TODO 页时才构造它（§九 X1、§22.9）。
/// </summary>
public sealed class WorkspaceRuntime : IAsyncDisposable
{
    private readonly AgentTerminals? _terminals;
    private readonly Action<Action> _post;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _gitProbeTask;
    private bool _shutdownDisposed;
    private readonly TerminalAccessState _terminalAccess;
    private readonly Action<string, string> _log;
    private readonly object _remoteForwardGate = new();
    private Coax.Acp.Remote.SshReverseForward? _remoteBridgeForward;
    private Coax.Acp.Remote.SshReverseForward? _remoteMcpForward;
    private int _remoteBridgeLocalPort;
    private int _remoteMcpLocalPort;

    /// <summary>
    /// 该工作区的 change_snapshot 入口，与注入到 MCP 工具面的是同一个委托。
    /// 探针据此验证「后台工作区读/改不到当前工作区台账」。
    /// </summary>
    public Func<JsonObject, Task<JsonObject>> ChangeSnapshot { get; }

    public WorkspaceRuntime(WorkspaceRuntimeOptions options)
    {
        Cwd = options.Cwd;
        WorkspaceId = options.WorkspaceId;
        ChangeSnapshot = options.ChangeSnapshot;
        _terminals = options.Terminals;
        _post = options.Post;
        _terminalAccess = new TerminalAccessState
        {
            Snapshot = options.TerminalSnapshotEnabled,
            History = options.TerminalHistoryEnabled,
        };

        Terminal = new TerminalViewModel(Cwd, action => options.Post(action), options.ShellIntegration,
            log: message => options.Log(message, "terminal"));

        var log = options.Log;
        _log = log;
        Memory = new MemoryStore(Cwd);
        Changes = new ChangeTracker(Cwd, new ChatACP.WorkerServer.Core.Workers.FsSnapshotStore());
        // TODO 自动驾驶：存储挂在 WorkspaceState（无会话也能当持久面板用），调度器归运行时。
        Todo = options.State.TodoStore;
        if (options.TodoHost?.Invoke() is { } todoHost)
        {
            // 调度器与 enabled 解耦：页面打开 / 设置里开启后可直接 Start，不必重建运行时；
            // enabled=false 时循环只报 Disabled，不写盘。
            Autopilot = new TodoAutopilot(Cwd, Todo, UserActivityProbe.Shared, todoHost,
                null, null);
            if (TodoPolicy.Read().Enabled) Autopilot.Start();
        }
        var terminalState = options.State;
        var workspaceName = WorkspaceLabel(Cwd);
        Bridge = new HostToolBridge(options.Session, Cwd, message => log(message, "bridge"),
            options.Terminals, WorkspaceId, workspaceName,
            (tabId, maxLines, includeScrollback, ct) =>
                ReadTerminalAsync(options.Post, terminalState, tabId, maxLines, includeScrollback, ct),
            (tabId, maxCommands, ct) =>
                ReadTerminalHistoryAsync(options.Post, terminalState, tabId, maxCommands, ct),
            (tabId, ct) =>
                ReadTerminalContextAsync(options.Post, terminalState, tabId, ct),
            // TODO 上报走宿主工具桥的纯 HTTP 入口：没有 MCP 注入的 agent 也能 todo_complete / todo_block。
            Autopilot is null
                ? null
                : (name, args, ct) => Autopilot.McpAsync(name, args, "host-bridge", ct))
        {
            TerminalSnapshotEnabled = options.TerminalSnapshotEnabled,
            TerminalHistoryEnabled = options.TerminalHistoryEnabled,
            GoToTarget = options.GoTo,
            AppSnapshotFactory = options.AppSnapshot,
            FileOpenTarget = options.FileOpen,
            FileDiffTarget = options.FileDiff,
            OpenChangedTarget = options.OpenChanged,
            TerminalListFactory = options.TerminalList,
            TerminalSplitTarget = options.TerminalSplit,
            TerminalSendTarget = options.TerminalSend,
            TerminalIdleProbe = options.TerminalIdle,
            UiTarget = UiActionRouter.DispatchAsync,
            ConfirmPolicy = options.ConfirmPolicy,
        };
        Bridge.PathSeen = options.PathSeen;

        // 需求 3：每轮用户输入后的工作区快照（影子 Git，独立 GIT_DIR，不碰真实仓库）。
        TurnHistory = new TurnHistoryService(Cwd, message => log(message, "turn"));
        Changes.TurnHistory = TurnHistory;
        // 非 Git 工作区：台账只观察工具结果，Keep 收起条目，Undo 隐藏并说明原因。
        _gitProbeTask = Task.Run(async () =>
        {
            try
            {
                if (await TurnHistory.CheckGitWorkspaceAsync(_shutdown.Token).ConfigureAwait(false)) return;
                if (_shutdown.IsCancellationRequested) return;
                options.Post(() => Changes.MarkShadowUnavailable("Undo is not available outside Git workspaces"));
            }
            catch (OperationCanceledException)
            {
                // 关闭令牌取消：退出收尾不投递界面回调。
            }
            catch (Exception)
            {
                if (_shutdown.IsCancellationRequested) return;
                // 判定失败按不可用处理，避免撤销按钮在无快照时亮着。
                options.Post(() => Changes.MarkShadowUnavailable("回合快照不可用，暂不提供撤销"));
            }
        });

        Workers = new WorkerPool(new WorkerPoolOptions
        {
            Cwd = Cwd,
            WorkspaceId = WorkspaceId,
            WorkspaceName = workspaceName,
            TerminalSink = options.Terminals,
            ExecutablePath = options.ExecutablePath,
            // worker 也接 leader：agent 进程由 leader 承载，worker 只是它上面另一个 client。
            LeaderEnabled = options.LeaderEnabled,
            LeaderPipe = options.LeaderPipe,
            LeaderSocket = options.LeaderSocket,
            LeaderSupervisor = options.LeaderSupervisor,
            Remote = options.Remote,
            MaxWorkers = options.MaxWorkers,
            Enabled = options.WorkersEnabled,
            AllowWorkerSpawn = options.AllowWorkerSpawn,
            InjectMcpToWorkers = options.InjectMcpToWorkers,
            // worker 的自动批准由 WorkerPool 的 PermissionSelector 承担，不再隐式带 --always-approve（B1-A）。
            AlwaysApprove = false,
            McpServers = role => options.McpServersForRole(role) ?? [],
        }, message => log(message, "worker"));
        PrimaryCreateLock = options.PrimaryCreateLock;
        Workers.PrimaryCreateLock = PrimaryCreateLock;

        Workflows = new WorkflowRunner(Cwd, WorkspaceId, Workers, Bridge.DispatchAsync,
            message => log(message, "workflow"));
        ViewImage = new ViewImageService(Cwd, message => log(message, "view"));
        Browser = new BrowserCdp(Cwd, message => log(message, "browser"));
        Search = new WebSearch(message => log(message, "search"));
        var surfaceOptions = new McpToolSurfaceOptions
        {
            Cwd = Cwd,
            Memory = Memory,
            Workers = Workers,
            Workflows = Workflows,
            ViewImage = ViewImage,
            Browser = Browser,
            Search = Search,
            AskUser = options.AskUser,
            AppSnapshot = options.AppSnapshot,
            ChangeSnapshot = options.ChangeSnapshot,
            ExportSession = options.ExportSession,
            ReadTerminal = (tabId, maxLines, includeScrollback, ct) =>
                ReadTerminalAsync(options.Post, terminalState, tabId, maxLines, includeScrollback, ct),
            ReadTerminalHistory = (tabId, maxCommands, ct) =>
                ReadTerminalHistoryAsync(options.Post, terminalState, tabId, maxCommands, ct),
            ReadTerminalContext = (tabId, ct) =>
                ReadTerminalContextAsync(options.Post, terminalState, tabId, ct),
            TerminalAccess = _terminalAccess,
            InjectMcpToPrimary = options.InjectMcpToPrimary,
            AllowWorkerSpawn = options.AllowWorkerSpawn,
            Todo = Autopilot is null
                ? null
                : (name, args, caller, ct) => Autopilot.McpAsync(name, args, caller, ct),
            MasterWorker = options.MasterWorker,
        };
        Surface = options.SurfaceFactory is { } surfaceFactory
            ? surfaceFactory(surfaceOptions, message => log(message, "mcp"))
            : new McpToolSurface(surfaceOptions, message => log(message, "mcp"));

        Mcp = new McpBridge(Cwd, NewToken(),
            Surface.ToolsAsync, Surface.ContextAsync, Surface.WorkersAsync,
            Surface.TodoAsync, message => log(message, "mcp"), Surface.MasterAsync)
        {
            ToolFilter = Surface.ToolEnabled,
            CuaConfig = options.CuaConfig,
        };
        // 监听绑定放到首帧后（MainWindowViewModel.EnsureServicesStarted），避免占用窗口出现前的 UI 线程。
    }

    public string Cwd { get; }

    public string WorkspaceId { get; }

    public TerminalViewModel Terminal { get; }

    public MemoryStore Memory { get; }

    public ChangeTracker Changes { get; }

    public HostToolBridge Bridge { get; }

    /// <summary>回合快照（影子 Git：refs / index / objects 全在用户目录，不污染真实仓库）。</summary>
    public TurnHistoryService TurnHistory { get; }

    public WorkerPool Workers { get; }

    public WorkflowRunner Workflows { get; }

    public ViewImageService ViewImage { get; }

    public BrowserCdp Browser { get; }

    public WebSearch Search { get; }

    public McpToolSurface Surface { get; }

    public McpBridge Mcp { get; }

    /// <summary>本工作区的 TODO 持久化（与面板共用同一实例）。</summary>
    public TodoStore Todo { get; }

    /// <summary>TODO 自动驾驶调度器；宿主未提供时为 null（只当持久面板用）。</summary>
    public TodoAutopilot? Autopilot { get; }

    public bool PrimaryCreateLock { get; }

    /// <summary>设置页切换「agent 可读取当前终端」时立即作用于已启动的桥与 MCP 工具面（同口径）。</summary>
    public bool TerminalSnapshotEnabled
    {
        get => _terminalAccess.Snapshot;
        set
        {
            _terminalAccess.Snapshot = value;
            Bridge.TerminalSnapshotEnabled = value;
        }
    }

    /// <summary>P4 命令历史的运行时开关（注入行为在页签启动时生效，这里管工具面与宿主桥）。</summary>
    public bool TerminalHistoryEnabled
    {
        get => _terminalAccess.History;
        set
        {
            _terminalAccess.History = value;
            Bridge.TerminalHistoryEnabled = value;
        }
    }

    /// <summary>该工作区首个 agent 起来后启动两个 loopback 监听（宿主工具桥 + MCP）。</summary>
    public void StartDeferredServices()
    {
        Bridge.Start();
        Mcp.Start();
        TurnHistory.Start();
    }

    /// <summary>
    /// 该工作区没有 agent 时停掉两个 loopback 监听：端口与清单一起释放。
    /// 再起 agent 时 <see cref="StartDeferredServices"/> 会重新绑端口（两个服务都支持重启）。
    /// </summary>
    public async Task StopLoopbackServicesAsync()
    {
        DisposeRemoteForwards();
        try { await Bridge.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 已停止 */ }
        try { await Mcp.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 已停止 */ }
    }

    /// <summary>
    /// SSH 模式下从远端会话可达的 TODO 宿主桥地址：经 <c>ssh -R</c> 把远端 loopback 端口映射到本机桥。
    /// 非 SSH 模式、桥未监听或远端转发失败时返回 null（调用方退回不注入）。
    /// </summary>
    public string? EnsureRemoteBridgeUrl() => EnsureRemoteForward(bridge: true);

    /// <summary>SSH 模式下从远端会话可达的 MCP 端点基址（按需下发 chatacp-todo / 主从 chatacp-master）。</summary>
    public string? EnsureRemoteMcpUrl() => EnsureRemoteForward(bridge: false);

    private string? EnsureRemoteForward(bool bridge)
    {
        if (Coax.Acp.Remote.SshRemote.Current is not { IsConnected: true } ssh) return null;
        lock (_remoteForwardGate)
        {
            var localPort = bridge ? Bridge.Port : Mcp.Port;
            if (localPort <= 0) return null;
            var current = bridge ? _remoteBridgeForward : _remoteMcpForward;
            var currentPort = bridge ? _remoteBridgeLocalPort : _remoteMcpLocalPort;
            if (current is not null && currentPort == localPort && current.IsAlive) return current.Url;
            current?.Dispose();
            var opened = ssh.OpenReverseForward(localPort, message => _log(message, "ssh"));
            if (bridge)
            {
                _remoteBridgeForward = opened;
                _remoteBridgeLocalPort = localPort;
                Bridge.SetForwardHostPort(opened?.RemotePort ?? 0);
            }
            else
            {
                _remoteMcpForward = opened;
                _remoteMcpLocalPort = localPort;
                Mcp.SetForwardHostPort(opened?.RemotePort ?? 0);
            }
            return opened?.Url;
        }
    }

    private void DisposeRemoteForwards()
    {
        lock (_remoteForwardGate)
        {
            _remoteBridgeForward?.Dispose();
            _remoteBridgeForward = null;
            _remoteBridgeLocalPort = 0;
            _remoteMcpForward?.Dispose();
            _remoteMcpForward = null;
            _remoteMcpLocalPort = 0;
            Bridge.SetForwardHostPort(0);
            Mcp.SetForwardHostPort(0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // TODO 自动驾驶先收尾：取消在途回合、释放租约，再停会话宿主与其它服务。
        if (Autopilot is not null)
        {
            try { await Autopilot.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 退出期竞态 */ }
        }
        // 先掐掉所有等待中的快照读取：UI 线程随后会停，闭包可能永远不执行。
        try { _shutdown.Cancel(); } catch (Exception) { /* 已关停 */ }
        try { await _gitProbeTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception) { /* 已取消 / 失败 / 等待上限 */ }
        try { TurnHistory.Dispose(); } catch (Exception) { /* 退出期竞态 */ }
        // 工作区关闭只停该工作区的运行项：窗口级注册表与其它工作区的条目保留。
        try { _terminals?.StopWorkspace(WorkspaceId); } catch (Exception) { /* 退出期竞态 */ }
        try { Terminal.Shutdown(); } catch (Exception) { /* 退出期竞态 */ }
        DisposeRemoteForwards();
        try { await Mcp.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 退出期竞态 */ }
        try { await Workers.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { await Workflows.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { await Browser.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        try { await Bridge.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
        if (!_shutdownDisposed)
        {
            _shutdownDisposed = true;
            try { _shutdown.Dispose(); } catch (Exception) { /* 已释放 */ }
        }
    }

    internal Task GitProbeTaskForTest => _gitProbeTask;

    internal bool IsShutdownDisposedForTest => _shutdownDisposed;

    internal Task<JsonObject> ReadOnUiForTest(Action<Action> post, Func<JsonObject> read, CancellationToken ct) =>
        ReadOnUiAsync(post, read, ct);

    private static string NewToken() =>
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    /// <summary>工作区别名（条带里标注来源）：目录名，取不到时退回完整 cwd。</summary>
    public static string WorkspaceLabel(string cwd)
    {
        var trimmed = cwd.TrimEnd('\\', '/');
        if (trimmed.Length == 0) return cwd;
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    /// <summary>
    /// 快照读侧：封送到 UI 线程，闭包只认创建本运行时的工作区状态。
    /// 桥在后台 HTTP 线程调用，因此这里必须异步返回，不能阻塞等待 UI 线程。
    /// </summary>
    private Task<JsonObject> ReadTerminalAsync(Action<Action> post, WorkspaceState state,
        string? tabId, int maxLines, bool includeScrollback, CancellationToken ct) =>
        ReadOnUiAsync(post, () => TerminalSnapshots.Capture(state, tabId, maxLines, includeScrollback), ct);

    private Task<JsonObject> ReadTerminalHistoryAsync(Action<Action> post, WorkspaceState state,
        string? tabId, int maxCommands, CancellationToken ct) =>
        ReadOnUiAsync(post, () => TerminalSnapshots.History(state, tabId, maxCommands), ct);

    /// <summary>R8：选中 / 最近命令 / cwd 一次读取（同一份页签解析与开关）。</summary>
    private Task<JsonObject> ReadTerminalContextAsync(Action<Action> post, WorkspaceState state,
        string? tabId, CancellationToken ct) =>
        ReadOnUiAsync(post, () => TerminalSnapshots.Context(state, tabId), ct);

    /// <summary>
    /// 快照读侧：闭包封送到 UI 线程执行；调用方取消（HTTP 断开）或工作区关停时立刻结束等待，
    /// 不把一个永不执行的 UI 闭包留在 TCS 上。
    /// </summary>
    private Task<JsonObject> ReadOnUiAsync(Action<Action> post, Func<JsonObject> read, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<JsonObject>(ct);
        if (_shutdown.IsCancellationRequested)
            return Task.FromCanceled<JsonObject>(new CancellationToken(canceled: true));
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration byRequest = default;
        CancellationTokenRegistration byShutdown = default;
        void Release()
        {
            try { byRequest.Dispose(); } catch (Exception) { /* 幂等 */ }
            try { byShutdown.Dispose(); } catch (Exception) { /* 幂等 */ }
        }
        try
        {
            byRequest = ct.Register(static s => ((TaskCompletionSource<JsonObject>)s!).TrySetCanceled(), tcs);
            byShutdown = _shutdown.Token.Register(
                static s => ((TaskCompletionSource<JsonObject>)s!).TrySetCanceled(), tcs);
            post(() =>
            {
                try { tcs.TrySetResult(read()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
                finally { Release(); }
            });
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
            Release();
            return tcs.Task;
        }
        _ = tcs.Task.ContinueWith(_ => Release(),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return tcs.Task;
    }
}
