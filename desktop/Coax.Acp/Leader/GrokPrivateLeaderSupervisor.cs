using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;

namespace Coax.Acp.Leader;

/// <summary>私有 leader 的启动参数（由首个需要 leader 的会话提供）。</summary>
public sealed class GrokPrivateLeaderStartOptions
{
    public required string Executable { get; init; }
    public required IReadOnlyDictionary<string, string> Env { get; init; }
    public string? Cwd { get; init; }
    public int StartTimeoutMs { get; init; } = 30_000;
    public Action<string>? Log { get; init; }
}

/// <summary>
/// COAX 进程私有的 <c>grok agent leader</c> 子进程：按需拉起，由 JobObject（kill-on-close）绑定到本进程，
/// COAX 被强杀时 leader 及其子进程一并退出；正常退出由 <see cref="Shutdown"/> 收尾。
/// <para>
/// 端点按本进程 PID 隔离（<c>%LOCALAPPDATA%\Coax\leader\leader-&lt;pid&gt;.sock</c>），
/// 不再探测或接入本机其它客户端（ChatACP / TUI）的共享 leader。
/// </para>
/// </summary>
public sealed class GrokPrivateLeaderSupervisor
{
    public static GrokPrivateLeaderSupervisor Shared { get; } = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly object _logLock = new();

    private SpawnedAgent? _agent;
    private bool _ready;
    private bool _shutdown;
    private Action<string>? _log;
    private long _spawnedAt;
    private string? _logPath;

    private GrokPrivateLeaderSupervisor()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
        SocketPath = Path.Combine(local, "Coax", "leader", $"leader-{Environment.ProcessId}.sock");
        PipeAddress = OperatingSystem.IsWindows()
            ? GrokLeaderEndpoint.LeaderPipePath(SocketPath)
            : SocketPath;
    }

    /// <summary>私有 leader 的 socket 路径（Windows 下经路径哈希映射为命名管道）。</summary>
    public string SocketPath { get; }

    /// <summary>私有 leader 的命名管道地址（或 POSIX socket 路径）。</summary>
    public string PipeAddress { get; }

    /// <summary>私有 leader 进程 pid；未启动时为 null。</summary>
    public int? Pid
    {
        get
        {
            lock (_stateLock) return _agent?.Pid;
        }
    }

    /// <summary>已就绪且进程仍存活。</summary>
    public bool IsReady
    {
        get
        {
            lock (_stateLock)
                return _ready && _agent is not null && AgentSpawn.IsProcessAlive(_agent.Pid, _agent.StartTime);
        }
    }

    /// <summary>供控制连接 / 面板使用：仅在私有 leader 已就绪且存活时返回端点，不触发拉起。</summary>
    public string? TryGetRunningPipeAddress() => IsReady ? PipeAddress : null;

    /// <summary>
    /// 单飞（single-flight）确保私有 leader 就绪：已有存活实例直接复用；进程已退出则重拉。
    /// 返回可直接连接的 PipeAddress。
    /// </summary>
    public async Task<string> EnsureStartedAsync(GrokPrivateLeaderStartOptions options, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SpawnedAgent? agent;
            lock (_stateLock)
            {
                if (_shutdown)
                    throw new InvalidOperationException("私有 leader 已随 COAX 退出");
                if (options.Log is not null) _log = options.Log;
                agent = _agent;
            }

            if (agent is not null && !AgentSpawn.IsProcessAlive(agent.Pid, agent.StartTime))
            {
                // 上一任 leader 已退出：清理后重拉。
                Emit($"[private-leader] previous pid={agent.Pid} exited; restarting");
                lock (_stateLock)
                {
                    if (ReferenceEquals(_agent, agent)) _agent = null;
                    _ready = false;
                }
                try { agent.Dispose(); } catch (Exception) { /* 已退出 */ }
                agent = null;
            }

            if (agent is null)
            {
                lock (_stateLock)
                {
                    if (_shutdown) throw new InvalidOperationException("私有 leader 已随 COAX 退出");
                }
                agent = Spawn(options);
                lock (_stateLock)
                {
                    if (_shutdown)
                    {
                        // 退出竞态：spawn 期间收到关闭请求，立刻收掉这一个。
                        try { agent.KillTree(); } catch (Exception) { /* best effort */ }
                        try { agent.Dispose(); } catch (Exception) { /* best effort */ }
                        throw new InvalidOperationException("私有 leader 已随 COAX 退出");
                    }
                    _agent = agent;
                    _ready = false;
                    _spawnedAt = Environment.TickCount64;
                }
                Emit($"[private-leader] spawned pid={agent.Pid} socket={SocketPath} pipe={PipeAddress} " +
                     $"job={(agent.JobHandle != IntPtr.Zero && !agent.AssignFailed ? "yes" : "no")} log={_logPath}");
            }

            if (IsReady) return PipeAddress;

            var budget = Math.Max(1_000, options.StartTimeoutMs);
            var deadline = _spawnedAt + budget;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!AgentSpawn.IsProcessAlive(agent.Pid, agent.StartTime))
                {
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_agent, agent)) _agent = null;
                        _ready = false;
                    }
                    try { agent.Dispose(); } catch (Exception) { /* 已退出 */ }
                    throw new InvalidOperationException(
                        $"私有 leader 启动后退出（pid={agent.Pid}，日志：{_logPath ?? "(unknown)"}）");
                }
                if (IsPipePresent())
                {
                    lock (_stateLock) _ready = true;
                    Emit($"[private-leader] ready pid={agent.Pid} pipe={PipeAddress}");
                    return PipeAddress;
                }
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException(
                        $"私有 leader 在 {budget}ms 内未就绪（pid={agent.Pid}，pipe={PipeAddress}，日志：{_logPath ?? "(unknown)"}）");
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>同步收尾（关窗 / 进程退出）：终止私有 leader 整棵进程树并释放 job 句柄。幂等。</summary>
    public void Shutdown()
    {
        SpawnedAgent? agent;
        lock (_stateLock)
        {
            _shutdown = true;
            agent = _agent;
            _agent = null;
            _ready = false;
        }
        if (agent is null) return;
        Emit("[private-leader] shutdown");
        try { agent.KillTree(); } catch (Exception) { /* 已退出 */ }
        try { agent.Dispose(); } catch (Exception) { /* 已释放 */ }
    }

    private SpawnedAgent Spawn(GrokPrivateLeaderStartOptions options)
    {
        var dir = Path.GetDirectoryName(SocketPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } local
                ? local
                : Path.GetTempPath(), "Coax", "logs");
        Directory.CreateDirectory(logDir);
        _logPath = Path.Combine(logDir, "leader.log");

        var args = BuildArgs(options.Env);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in options.Env) env[kv.Key] = kv.Value;

        var agent = AgentSpawn.Spawn(new AgentSpawnRequest
        {
            Command = options.Executable,
            Args = args,
            Cwd = string.IsNullOrWhiteSpace(options.Cwd) ? Path.GetTempPath() : options.Cwd!,
            Env = env,
            Log = Emit,
        });
        StartDrain(agent.Stdout, _logPath!);
        StartDrain(agent.Stderr, _logPath!);
        return agent;
    }

    private static IReadOnlyList<string> BuildArgs(IReadOnlyDictionary<string, string> env)
    {
        var args = new List<string>
        {
            "agent", "leader", "--no-exit-on-disconnect", "--relay-on-demand", "--no-auto-update",
            "--leader-socket", Shared.SocketPath,
        };
        if (env.TryGetValue("GROK_WS_URL", out var wsUrl) && wsUrl.Length > 0)
        {
            args.Add("--grok-ws-url");
            args.Add(wsUrl);
        }
        if (env.TryGetValue("GROK_WS_ORIGIN", out var origin) && origin.Length > 0)
        {
            args.Add("--grok-ws-origin");
            args.Add(origin);
        }
        return args;
    }

    private bool IsPipePresent()
    {
        if (!OperatingSystem.IsWindows())
            return File.Exists(SocketPath);
        var name = Path.GetFileName(PipeAddress);
        foreach (var pipe in GrokLeaderEndpoint.ListLeaderPipes())
        {
            if (string.Equals(pipe, name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void StartDrain(Stream stream, string logPath)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    try { File.AppendAllText(logPath, line + Environment.NewLine); }
                    catch (Exception) { /* 日志写失败不能拖垮 leader */ }
                }
            }
            catch (Exception) { /* 子进程退出 / 管道关闭 */ }
        });
    }

    private void Emit(string message)
    {
        Action<string>? log;
        lock (_stateLock) log = _log;
        try { log?.Invoke(message); } catch (Exception) { /* 日志回调失败不影响进程管理 */ }
    }
}
