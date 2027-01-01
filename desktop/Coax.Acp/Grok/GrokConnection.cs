using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp.Leader;
using Coax.Acp.Remote;

namespace Coax.Acp;

/// <summary>
/// GrokSession 的连接 / 传输层（B4-3）：持有 AcpClient、leader 接入与重连、宿主进程恢复、
/// 回放静默窗与连接级事件。per-session 状态机见 <see cref="GrokSessionState"/>，
/// 公共门面见 <see cref="GrokSession"/>；命名空间沿用 <c>Coax.Acp</c>。
/// </summary>
internal sealed class GrokConnection
{
    private readonly GrokSession _owner;

    private volatile AcpClient _client = new();

    private LeaderDuplex? _leaderDuplex;

    private string? _leaderAddress;

    private bool _leaderAttached;

    private bool _leaderLost;

    private volatile bool _intentionalStop;

    private volatile bool _suppressReplayFrames;

    private bool _hostTransportActive;

    private bool _hostLost;

    private Task? _hostRecoverTask;

    private long _replaySettleUntil;

    private long _replaySettleCap;

    public GrokConnection(GrokSession owner)
    {
        _owner = owner;
    }


    internal AcpClient Client => _client;

    internal GrokLaunchProfile? LaunchProfile { get; set; }

    /// <summary>本次会话是否真的接入了 ACP 宿主进程（false = 回退同进程 stdio）。</summary>
    internal bool HostTransportActive => _hostTransportActive;

    /// <summary>接入共享 leader 时为管道地址；本地 stdio 会话为 null。</summary>
    internal string? LeaderAddress => _leaderAddress;

    /// <summary>当前是否由 leader 共享实例承载（断线走重连而非进程退出）。</summary>
    internal bool LeaderAttached => _leaderAttached;

    /// <summary>leader 重连后的 session/load 重放窗口：重放帧只做日志，不再触达 UI 与回合结算。</summary>
    internal bool IsReplayingFrames => _suppressReplayFrames;

    /// <summary>leader 通道当前是否可用（重连失败 / 已 detach 后为 false）。</summary>
    internal bool IsLeaderAttached => _leaderAttached;

    /// <summary>leader 模式曾接入、但重连预算耗尽或已被接管：新回合应直接失败。</summary>
    internal bool LeaderUnavailable => _leaderLost;

    /// <summary>宿主曾接上、但恢复预算耗尽：新回合应直接失败。</summary>
    internal bool HostUnavailable => _hostLost;

    /// <summary>当前是否处在 leader 退避重连窗口（含 session/load）。</summary>
    internal bool IsLeaderReconnecting
    {
        get
        {
            lock (_reconnectGate) return _reconnectTask is not null;
        }
    }

    /// <summary>当前是否处在宿主重启窗口。</summary>
    internal bool IsHostRecovering
    {
        get
        {
            lock (_reconnectGate) return _hostRecoverTask is not null;
        }
    }

    /// <summary>任一连接恢复（leader 重连 / 宿主重启）正在进行：新回合必须等它收敛。</summary>
    internal bool IsRecovering
    {
        get
        {
            lock (_reconnectGate) return _reconnectTask is not null || _hostRecoverTask is not null;
        }
    }

    /// <summary>
    /// 等当前重连收敛（成功或放弃）；没有重连在进行时立即返回。
    /// 对齐 ChatACP <c>ensureReady</c>：重连拥有连接期间，新回合必须等它结算。
    /// </summary>
    internal Task WaitForReconnectAsync(CancellationToken ct = default)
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

    // ───────────────────────────── 事件（连接级，由门面转发） ─────────────────────────────

    public event Action<int?>? ProcessExited;
    public event Action? LeaderReconnecting;
    public event Action? LeaderReconnected;
    public event Action? LeaderReconnectGaveUp;
    public event Action? HostReconnecting;
    public event Action? HostReconnected;
    public event Action? HostReconnectGaveUp;
    public event Action<string>? Log;

    private const int ReplaySettleMs = 2_000;

    private const int ReplaySettleMaxMs = 10_000;

    private static long ReplayNow => GrokSession.TickCountForTest?.Invoke() ?? Environment.TickCount64;

    private readonly object _reconnectGate = new();

    private Task? _reconnectTask;

    private CancellationTokenSource? _reconnectCts;

    private string? _resolvedExecutable;

    internal async Task StartAsync(CancellationToken ct = default)
    {
        _intentionalStop = false;
        await EnsureGrokExecutableAsync(ct).ConfigureAwait(false);
        WireClient(_client);
        if (_owner.Options.LeaderEnabled && await TryAttachLeaderAsync(ct).ConfigureAwait(false))
        {
            await InitializeAsync(ct).ConfigureAwait(false);
            return;
        }

        LaunchProfile = GrokLaunchProfile.Create(new GrokLaunchOptions
        {
            Cwd = _owner.Options.Cwd,
            ExecutablePath = ResolveLaunchExecutable(),
            Model = _owner.Options.Model,
            ReasoningEffort = _owner.Options.ReasoningEffort,
            AlwaysApprove = _owner.Options.AlwaysApprove,
            ExtraArgs = _owner.Options.ExtraArgs,
            CommandOverride = _owner.Options.CommandOverride,
            ArgsOverride = _owner.Options.ArgsOverride,
            MaxMcpOutputBytes = _owner.Options.MaxMcpOutputBytes,
            ExtraEnv = _owner.Options.ExtraEnv,
            Log = _owner.Options.Log,
        });

        Emit($"spawn {LaunchProfile.Command} {LaunchProfile.ArgsForLog()} (cwd={_owner.Options.Cwd})");

        // SSH 远端模式：agent 进程由远端主机拉起，stdio 经 SSH 端口转发回到本机。
        if (_owner.Options.Remote is { } remote)
        {
            Emit($"remote spawn {LaunchProfile.Command} {LaunchProfile.ArgsForLog()} (cwd={_owner.Options.Cwd})");
            var remoteDuplex = SshAgentDuplex.Open(remote, LaunchProfile.Command, LaunchProfile.Args,
                _owner.Options.Cwd, LaunchProfile.Env);
            _client.AttachDuplex(remoteDuplex);
            _hostTransportActive = true;
            _hostLost = false;
            await InitializeAsync(ct).ConfigureAwait(false);
            return;
        }

        // §4-7：agent 进程交给 Coax.AcpHost，本进程只持有命名管道。
        // 宿主缺失 / 启动失败时继续走同进程 stdio，保持旧行为。
        if (_owner.Options.HostTransport)
        {
            try
            {
                var duplex = await AcpHostTransport.ConnectAsync(LaunchProfile.Command, LaunchProfile.Args,
                    _owner.Options.Cwd, LaunchProfile.Env, ct).ConfigureAwait(false);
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
            Cwd = _owner.Options.Cwd,
            Env = new Dictionary<string, string>(LaunchProfile.Env),
            Log = _owner.Options.Log,
        }, ct).ConfigureAwait(false);

        await InitializeAsync(ct).ConfigureAwait(false);
    }

    private void WireClient(AcpClient client)
    {
        client.NotificationHandler = _owner.OnNotification;
        client.RequestHandler = _owner.HandleReverseRequestAsync;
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

    private async Task<bool> TryAttachLeaderAsync(CancellationToken ct)
    {
        if (_owner.Options.Remote is { } remote)
            return await TryAttachRemoteLeaderAsync(remote, ct).ConfigureAwait(false);
        try
        {
            // 私有 leader 模式：只走本进程 supervisor 拉起的私有端点，不探测 / 接入共享 leader。
            if (_owner.Options.LeaderSupervisor is { } supervisor)
                return await TryAttachPrivateLeaderAsync(supervisor, ct).ConfigureAwait(false);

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
                LeaderExecutable, env, _owner.Options.Cwd,
                async token =>
                {
                    foreach (var candidate in candidates)
                    {
                        if (await TryAttachEndpointAsync(candidate, token).ConfigureAwait(false) == true)
                            return true;
                    }
                    return false;
                },
                TimeSpan.FromMilliseconds(Math.Max(1_000, _owner.Options.LeaderStartTimeoutMs)),
                _owner.Options.Log, ct: ct).ConfigureAwait(false);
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

    private async Task EnsureGrokExecutableAsync(CancellationToken ct)
    {
        _resolvedExecutable = null;
        // 逐字命令行预设（kimi / codex 等）保持完全不触发 Grok CLI 解析与自动安装。
        if (!string.IsNullOrWhiteSpace(_owner.Options.CommandOverride)) return;

        var raw = _owner.Options.ExecutablePath;
        var configured = string.IsNullOrWhiteSpace(raw) ? null : raw!.Trim();
        var bareCommand = configured is not null && IsBareGrokCommand(configured);

        if (_owner.Options.Remote is { } remote)
        {
            // 已是远端 Profile 的绝对路径：直接使用，不安装。
            if (configured is not null && !bareCommand
                && string.Equals(configured, remote.Profile.GrokExecutable, StringComparison.OrdinalIgnoreCase))
            {
                _resolvedExecutable = remote.Profile.GrokExecutable;
                return;
            }

            // 空路径或裸命令 grok / grok.exe：使用远端 Profile；缺失时先在远端官方安装。
            if (configured is null || bareCommand)
            {
                if (string.IsNullOrWhiteSpace(remote.Profile.GrokExecutable))
                {
                    // SshRemote 侧是同步长超时调用：放到后台线程，避免阻塞 UI 线程。
                    await Task.Run(() => remote.EnsureGrokExecutable(_owner.Options.Log), ct).ConfigureAwait(false);
                }
                if (string.IsNullOrWhiteSpace(remote.Profile.GrokExecutable))
                    throw new SshRemoteException("远端未找到 grok 可执行文件（~/.grok/bin/grok.exe 与 PATH 均不存在）");
                _resolvedExecutable = remote.Profile.GrokExecutable;
                return;
            }

            // 其它显式路径（自定义 / mock 等）：保持原行为。
            _resolvedExecutable = raw;
            return;
        }

        // 本机：空路径、裸命令 grok / grok.exe、或 ~/.grok/bin 下失效的旧路径 → 解析，缺失则官方安装。
        if (configured is null || bareCommand || IsMissingGrokBinPath(configured))
        {
            if (GrokLocation.TryResolveExecutable() is { } found)
            {
                _resolvedExecutable = found;
                return;
            }
            _resolvedExecutable = await GrokLocation.EnsureExecutableAsync(_owner.Options.Log, ct).ConfigureAwait(false);
            return;
        }

        // 其它显式路径（Coax.MockAgent.exe / 自定义路径 / 显式不存在的路径）：保持原行为，不安装 grok。
        _resolvedExecutable = raw;
    }

    private static bool IsBareGrokCommand(string value) =>
        string.Equals(value, "grok", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "grok.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingGrokBinPath(string path)
    {
        if (File.Exists(path)) return false;
        string full;
        string binPrefix;
        try
        {
            full = Path.GetFullPath(path);
            var bin = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(GrokLocation.GrokHome, "bin")));
            binPrefix = bin + Path.DirectorySeparatorChar;
        }
        catch (Exception)
        {
            return false;
        }
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return full.StartsWith(binPrefix, comparison);
    }

    private string? ResolveLaunchExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_owner.Options.CommandOverride)) return null;
        if (!string.IsNullOrWhiteSpace(_resolvedExecutable)) return _resolvedExecutable;
        if (_owner.Options.Remote is { } remote) return RemoteLeaderExecutable(remote);
        return _owner.Options.ExecutablePath;
    }

    private string RemoteLeaderExecutable(SshRemote remote)
    {
        if (!string.IsNullOrWhiteSpace(_resolvedExecutable)) return _resolvedExecutable!;
        if (!string.IsNullOrWhiteSpace(_owner.Options.ExecutablePath)) return _owner.Options.ExecutablePath!;
        if (!string.IsNullOrWhiteSpace(remote.Profile.GrokExecutable)) return remote.Profile.GrokExecutable;
        throw new SshRemoteException("远端未找到 grok 可执行文件（~/.grok/bin/grok.exe 与 PATH 均不存在）");
    }

    private Dictionary<string, string> BuildRemoteLeaderEnv()
    {
        var env = GrokLaunchProfile.BuildAgentEnv(_owner.Options.MaxMcpOutputBytes, _owner.Options.ExtraEnv);
        foreach (var key in new[] { "GROK_WS_URL", "GROK_WS_ORIGIN", "GROK_SANDBOX" })
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(value)) env[key] = value;
        }
        return env;
    }

    private async Task<bool> TryAttachRemoteLeaderAsync(SshRemote remote, CancellationToken ct)
    {
        if (_owner.Options.CommandOverride is not null)
        {
            Emit("[leader] 逐字命令行预设不使用远端 leader，回退远端 stdio");
            return false;
        }
        var env = BuildRemoteLeaderEnv();
        if (GrokLeaderDiscovery.RequestedSandboxProfile(env) is not null)
        {
            Emit("[leader] 沙箱 profile 请求下不启用远端 leader，回退远端 stdio");
            return false;
        }
        try
        {
            var exe = RemoteLeaderExecutable(remote);
            await Task.Run(() => SshRemoteLeader.EnsureStarted(remote, exe, env, _owner.Options.Cwd, _owner.Options.Log),
                ct).ConfigureAwait(false);
            var leaderClient = await SshRemoteLeader.ConnectAsync(remote, BuildLeaderCapabilities(),
                _owner.Options.ClientName, _owner.Options.Log, ct).ConfigureAwait(false);
            var duplex = new LeaderDuplex(leaderClient);
            _leaderDuplex = duplex;
            _leaderAddress = "ssh:" + SshRemoteLeader.PipeName(remote);
            _leaderAttached = true;
            _leaderLost = false;
            _client.HoldOnDuplexClose = true;
            _client.AttachDuplex(duplex);
            Emit($"[leader] attached remote {_leaderAddress}");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Emit($"[leader] 远端 leader 接入失败，回退远端 stdio: {ex.Message}");
            _leaderDuplex = null;
            _leaderAddress = null;
            _leaderAttached = false;
            return false;
        }
    }

    /// <summary>
    /// 私有 leader 接入：显式 pipe / socket 优先（诊断 / 测试），否则确保 supervisor 拉起的私有 leader 就绪。
    /// 沙箱 profile 请求下不接 leader（回退 stdio）。
    /// </summary>
    private async Task<bool> TryAttachPrivateLeaderAsync(
        GrokPrivateLeaderSupervisor supervisor, CancellationToken ct)
    {
        var env = BuildLeaderEnv();
        if (GrokLeaderDiscovery.RequestedSandboxProfile(env) is not null)
        {
            Emit("[leader] 沙箱 profile 请求下不启用私有 leader，回退 stdio");
            return false;
        }
        var explicitCandidate = ExplicitLeaderCandidate(env);
        if (explicitCandidate is not null)
            return await TryAttachEndpointAsync(explicitCandidate, ct).ConfigureAwait(false) == true;

        var pipe = await supervisor.EnsureStartedAsync(new GrokPrivateLeaderStartOptions
        {
            Executable = LeaderExecutable,
            Env = env,
            Cwd = _owner.Options.Cwd,
            StartTimeoutMs = _owner.Options.LeaderStartTimeoutMs,
            Log = _owner.Options.Log,
        }, ct).ConfigureAwait(false);
        return await TryAttachEndpointAsync(
            new LeaderEndpointCandidate(pipe, "privateLeader"), ct).ConfigureAwait(false) == true;
    }

    /// <summary>显式管道 / 显式 socket：只这一个候选；都没配时返回 null（走私有 supervisor）。</summary>
    private LeaderEndpointCandidate? ExplicitLeaderCandidate(IReadOnlyDictionary<string, string> env)
    {
        if (!string.IsNullOrWhiteSpace(_owner.Options.LeaderPipe)
            || !string.IsNullOrWhiteSpace(_owner.Options.LeaderSocket))
        {
            return GrokLeaderEndpoint.LeaderEndpointCandidates(
                _owner.Options.LeaderPipe, _owner.Options.LeaderSocket,
                _owner.Options.LeaderDiscoveryHome,
                includeBoundPipes: false).FirstOrDefault();
        }
        return null;
    }

    private async Task<bool?> TryAttachEndpointAsync(LeaderEndpointCandidate? endpoint, CancellationToken ct)
    {
        if (endpoint is null) return null;
        try
        {
            var leaderClient = await GrokLeaderClient.ConnectAsync(
                endpoint.Address, BuildLeaderCapabilities(), _owner.Options.ClientName,
                connectTimeoutMs: _owner.Options.LeaderConnectTimeoutMs,
                log: _owner.Options.Log, ct: ct).ConfigureAwait(false);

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
        YoloMode: _owner.Options.AlwaysApprove,
        AutoMode: false,
        DefaultModel: _owner.Options.Model,
        ClientVersion: _owner.Options.ClientVersion,
        CodeNavEnabled: false,
        Terminal: _owner.Options.TerminalBridgeEnabled,
        FsRead: _owner.Options.FsReadEnabled,
        FsWrite: _owner.Options.FsWriteEnabled,
        StatusLine: true,
        UserMessageEcho: true);

    private string LeaderExecutable => !string.IsNullOrWhiteSpace(_resolvedExecutable)
        ? _resolvedExecutable!
        : string.IsNullOrWhiteSpace(_owner.Options.ExecutablePath)
            ? GrokLocation.ResolveExecutable()
            : _owner.Options.ExecutablePath!;

    private Dictionary<string, string> BuildLeaderEnv()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        }
        // leader 是机器级进程，但它同样读 GROK_MAX_MCP_OUTPUT_BYTES；拉起时补上与 stdio 同一份底板。
        foreach (var kv in GrokLaunchProfile.BuildAgentEnv(_owner.Options.MaxMcpOutputBytes, _owner.Options.ExtraEnv))
            env[kv.Key] = kv.Value;
        // 拉起 Grok 始终使用本机系统代理（与远端主机侧的注入口径一致）。
        ChatACP.WorkerServer.Core.Acp.EnvSanitize.ApplyMachineSystemProxy(env);
        return env;
    }

    private async Task<IReadOnlyList<LeaderEndpointCandidate>> DiscoverLeaderEndpointsAsync(CancellationToken ct)
    {
        if (_owner.Options.LeaderSupervisor is { } supervisor)
        {
            var env = BuildLeaderEnv();
            if (GrokLeaderDiscovery.RequestedSandboxProfile(env) is not null) return [];
            var explicitCandidate = ExplicitLeaderCandidate(env);
            if (explicitCandidate is not null) return [explicitCandidate];
            var pipe = await supervisor.EnsureStartedAsync(new GrokPrivateLeaderStartOptions
            {
                Executable = LeaderExecutable,
                Env = env,
                Cwd = _owner.Options.Cwd,
                StartTimeoutMs = _owner.Options.LeaderStartTimeoutMs,
                Log = _owner.Options.Log,
            }, ct).ConfigureAwait(false);
            return [new LeaderEndpointCandidate(pipe, "privateLeader")];
        }

        return await GrokLeaderDiscovery.DiscoverEndpointsAsync(
            LeaderExecutable, _owner.Options.LeaderPipe, _owner.Options.LeaderSocket, BuildLeaderEnv(),
            TimeSpan.FromMilliseconds(Math.Max(500, _owner.Options.LeaderConnectTimeoutMs)), ct,
            homeDir: _owner.Options.LeaderDiscoveryHome,
            includeBoundPipes: _owner.Options.LeaderDiscoveryIncludeBoundPipes,
            log: _owner.Options.Log).ConfigureAwait(false);
    }

    private bool CanAutoStartLeader(IReadOnlyDictionary<string, string>? env = null) =>
        _owner.Options.LeaderAutoStart && _owner.Options.CommandOverride is null
        && _owner.Options.LeaderSupervisor is null
        && GrokLeaderDiscovery.RequestedSandboxProfile(env ?? BuildLeaderEnv()) is null;

    private Task InitializeAsync(CancellationToken ct) => InitializeCoreAsync(_client, ct);

    private async Task InitializeCoreAsync(AcpClient client, CancellationToken ct)
    {
        var result = await client.RequestAsync(GrokProtocol.Initialize, BuildInitializeParams(),
            _owner.Options.InitializeTimeoutMs, ct).ConfigureAwait(false);

        var init = GrokInitializeResult.Parse(result);
        _owner.State.ApplyInitialize(init);
        Emit($"initialized: protocol={init.ProtocolVersion} agent={init.AgentVersion} " +
             $"fs_notify={Json.BoolOf(Json.Obj(init.AgentCapabilities["_meta"]) ?? new JsonObject(), "x.ai/fs_notify")} " +
             $"models={_owner.Models.Count}");
    }

    private Task ReconnectLeaderAsync()
    {
        lock (_reconnectGate)
        {
            return _reconnectTask ??= Task.Run(DoReconnectLeaderAsync);
        }
    }

    private Task RecoverHostAsync(int? exitCode)
    {
        lock (_reconnectGate)
        {
            return _hostRecoverTask ??= Task.Run(() => DoRecoverHostAsync(exitCode));
        }
    }

    private async Task DoRecoverHostAsync(int? exitCode)
    {
        var sessionId = _owner.SessionId;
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
                    var duplex = _owner.Options.Remote is not null
                        ? (IAcpDuplex)SshAgentDuplex.Open(_owner.Options.Remote, profile.Command, profile.Args,
                            _owner.Options.Cwd, profile.Env)
                        : GrokSession.HostConnectForTest is { } connectForTest
                            ? await connectForTest(profile, cts.Token).ConfigureAwait(false)
                            : await AcpHostTransport.ConnectAsync(profile.Command, profile.Args,
                                _owner.Options.Cwd, profile.Env, cts.Token).ConfigureAwait(false);

                    client = new AcpClient();
                    WireClient(client);
                    client.AttachDuplex(duplex);
                    await InitializeCoreAsync(client, cts.Token).ConfigureAwait(false);
                    await _owner.State.LoadSessionCoreAsync(client, sessionId, _owner.State.SessionMcpServers,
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
        var sessionId = _owner.SessionId;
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
                    ReconnectHit? hit;
                    if (_owner.Options.Remote is { } remote)
                    {
                        hit = await TryReconnectRemoteLeaderAsync(remote, sessionId, cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        var candidates = await DiscoverLeaderEndpointsAsync(cts.Token).ConfigureAwait(false);
                        hit = await TryConnectCandidatesAsync(candidates, sessionId, cts.Token)
                            .ConfigureAwait(false);
                        if (hit is null && !spawnTried && CanAutoStartLeader())
                        {
                            // 一个候选都接不上（含 leader 进程已消失、发现不到端点）：
                            // autoStart 下只拉起一次，并按 250ms 轮询同一组候选。
                            // ChatACP 的重连复用 attachLeaderTransport，autoStart 缺口会在这里暴露。
                            spawnTried = true;
                            Emit("[leader] reconnect: 没有可连接端点，按 autoStart 拉起并轮询");
                            var spawnBudget = TimeSpan.FromMilliseconds(Math.Max(1,
                                Math.Min(_owner.Options.LeaderStartTimeoutMs, deadline - Environment.TickCount64)));
                            hit = await GrokLeaderDiscovery.SpawnAndProbeAsync(
                                LeaderExecutable, BuildLeaderEnv(), _owner.Options.Cwd,
                                token => TryConnectCandidatesAsync(candidates, sessionId, token),
                                spawnBudget, _owner.Options.Log, ct: cts.Token).ConfigureAwait(false);
                        }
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

    private async Task<ReconnectHit?> TryReconnectRemoteLeaderAsync(SshRemote remote, string? sessionId, CancellationToken ct)
    {
        AcpClient? client = null;
        try
        {
            var exe = RemoteLeaderExecutable(remote);
            var env = BuildRemoteLeaderEnv();
            await Task.Run(() => SshRemoteLeader.EnsureStarted(remote, exe, env, _owner.Options.Cwd, _owner.Options.Log),
                ct).ConfigureAwait(false);
            var leaderClient = await SshRemoteLeader.ConnectAsync(remote, BuildLeaderCapabilities(),
                _owner.Options.ClientName, _owner.Options.Log, ct).ConfigureAwait(false);
            client = new AcpClient { HoldOnDuplexClose = true };
            WireClient(client);
            var duplex = new LeaderDuplex(leaderClient);
            client.AttachDuplex(duplex);
            await InitializeCoreAsync(client, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(sessionId)) throw new InvalidOperationException("no session id to replay");
            await _owner.State.LoadSessionCoreAsync(client, sessionId, null, allowFallback: false, ct).ConfigureAwait(false);
            return new ReconnectHit(client, duplex,
                new LeaderEndpointCandidate("ssh:" + SshRemoteLeader.PipeName(remote), "remoteLeader"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Emit($"[leader] remote reconnect failed: {ex.Message}");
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

    private async Task<ReconnectHit?> TryConnectCandidateAsync(
        LeaderEndpointCandidate endpoint, string? sessionId, CancellationToken ct)
    {
        AcpClient? client = null;
        try
        {
            var leaderClient = await GrokLeaderClient.ConnectAsync(
                endpoint.Address, BuildLeaderCapabilities(), _owner.Options.ClientName,
                connectTimeoutMs: _owner.Options.LeaderConnectTimeoutMs,
                log: _owner.Options.Log, ct: ct).ConfigureAwait(false);

            client = new AcpClient { HoldOnDuplexClose = true };
            WireClient(client);
            var duplex = new LeaderDuplex(leaderClient);
            client.AttachDuplex(duplex);
            await InitializeCoreAsync(client, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(sessionId))
                throw new InvalidOperationException("no session id to replay");
            await _owner.State.LoadSessionCoreAsync(client, sessionId, null, allowFallback: false, ct).ConfigureAwait(false);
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

    internal async Task DetachLeaderAsync(string reason)
    {
        _intentionalStop = true;
        try { _reconnectCts?.Cancel(); } catch { /* disposed */ }
        _owner.CancelInteractions();
        _leaderAttached = false;
        _leaderLost = true;
        _leaderAddress = null;
        _leaderDuplex = null;
        Emit("[leader] detached: " + reason);
        try { await _client.StopAsync(_owner.Options.StopGraceMs, _owner.Options.Log).ConfigureAwait(false); }
        catch (Exception) { /* channel may already be gone */ }
    }

    private JsonObject BuildInitializeParams() =>
        GrokSession.BuildInitializeParams(_owner.Options.FsReadEnabled, _owner.Options.FsWriteEnabled,
            _owner.Options.TerminalBridgeEnabled, _owner.Options.ClientName, _owner.Options.ClientVersion);

    internal bool ShouldSuppressReplayFrame()
    {
        if (_suppressReplayFrames) return true;
        var until = Volatile.Read(ref _replaySettleUntil);
        if (until == 0) return false;
        var now = ReplayNow;
        if (now >= until) return false;
        var cap = Volatile.Read(ref _replaySettleCap);
        return cap == 0 || now < cap;
    }

    internal void BeginReplaySettle()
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

    /// <summary>实时回合开始（PromptAsync）：清掉回放抑制标志与静默窗。</summary>
    internal void ClearReplaySettle()
    {
        _suppressReplayFrames = false;
        Volatile.Write(ref _replaySettleUntil, 0);
        Volatile.Write(ref _replaySettleCap, 0);
    }

    /// <summary>StopAsync 编排第 1 步：有意停止（leader 通道断开不再触发重连）。</summary>
    internal void BeginIntentionalStop() => _intentionalStop = true;

    /// <summary>取消进行中的重连 / 宿主恢复（不等待收敛）。</summary>
    internal void CancelReconnect()
    {
        try { _reconnectCts?.Cancel(); } catch (Exception) { /* disposed */ }
    }

    /// <summary>
    /// 停进程是整条连接语义：对全部已知会话发 session/cancel，再全量释放 pending，
    /// 避免只按焦点 SessionId 过滤而漏放同连接其他会话的在途 prompt。
    /// </summary>
    internal void CancelAllPending(IEnumerable<string> sessionIds, string? focusSessionId)
    {
        try
        {
            var targets = new HashSet<string>(sessionIds, StringComparer.Ordinal);
            if (focusSessionId is { Length: > 0 } focus) targets.Add(focus);
            foreach (var target in targets)
                _client.Notify(GrokProtocol.SessionCancel, new JsonObject { ["sessionId"] = target });
            _client.CancelPendingByMethod(GrokProtocol.SessionPrompt,
                new OperationCanceledException("session cancelled by user"));
        }
        catch (Exception) { /* 连接可能已断开 */ }
    }

    internal Task StopClientAsync(int graceMs) => _client.StopAsync(graceMs, _owner.Options.Log);

    internal ValueTask DisposeClientAsync() => _client.DisposeAsync();

    /// <summary>DisposeAsync 编排：取消并释放重连 CTS（只 Cancel 不 Dispose 会让注册回调滞留，审计 D-07）。</summary>
    internal void CancelAndDisposeReconnectCts()
    {
        var reconnectCts = _reconnectCts;
        _reconnectCts = null;
        try { reconnectCts?.Cancel(); } catch { /* disposed */ }
        // 会话销毁是最后一次机会：重连任务的 finally 可能永远等不到。
        try { reconnectCts?.Dispose(); } catch { /* disposed */ }
    }

    internal void Emit(string message)
    {
        Log?.Invoke(message);
        _owner.Options.Log?.Invoke(message);
    }

    internal void Safe(Action action, string name)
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
