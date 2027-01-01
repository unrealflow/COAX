using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp.Remote;

namespace Coax.Acp.Leader;

/// <summary>临时 leader 控制连接参数（发现、register 与 initialize 沿用会话启动路径的同一套候选）。</summary>
public sealed class GrokLeaderControlOptions
{
    public string? ExecutablePath { get; init; }
    public string? LeaderPipe { get; init; }
    public string? LeaderSocket { get; init; }
    public IReadOnlyDictionary<string, string>? Env { get; init; }
    public string? HomeDir { get; init; }
    public bool IncludeBoundPipes { get; init; } = true;
    /// <summary>
    /// 私有 leader 模式：只连 <see cref="PrivateEndpoint"/>（COAX supervisor 拉起的私有 leader）
    /// 或显式 <see cref="LeaderPipe"/> / <see cref="LeaderSocket"/>，不探测 / 接入本机共享 leader。
    /// </summary>
    public bool PrivateOnly { get; init; }
    /// <summary>私有 leader 端点（管道地址或 socket 路径）；null 表示没有可用的私有 leader。</summary>
    public string? PrivateEndpoint { get; init; }
    public int ConnectTimeoutMs { get; init; } = 12_000;
    public string ClientName { get; init; } = "coax-desktop";
    public string ClientVersion { get; init; } = "0.1.0";
    public Action<string>? Log { get; init; }
}

/// <summary><c>_x.ai/sessions/list</c> 的单条在册会话（wire 字段对齐 leader live 表）。</summary>
public sealed record GrokLeaderSession(
    string SessionId,
    string? Title,
    string? Cwd,
    string? ModelId,
    string? ReasoningEffort,
    string? Activity,
    bool Resident,
    string? LastTurnSummary,
    long? LastChangeUnixMs)
{
    /// <summary>解析 <c>_x.ai/sessions/list</c> 的 result；兼容 <c>{result:{sessions}}</c> 与直接 <c>{sessions}</c>。</summary>
    public static IReadOnlyList<GrokLeaderSession> ParseList(JsonObject? result)
    {
        var list = new List<GrokLeaderSession>();
        if (result is null) return list;
        JsonObject? payload = Json.Obj(result["result"]) ?? result;
        if (Json.Arr(payload["sessions"]) is not { } arr) return list;
        foreach (var item in arr)
        {
            if (item is not JsonObject o) continue;
            var id = Json.StrOf(o, "sessionId");
            if (string.IsNullOrEmpty(id)) continue;
            list.Add(new GrokLeaderSession(
                id!,
                Json.StrOf(o, "title"),
                Json.StrOf(o, "cwd"),
                Json.StrOf(o, "modelId"),
                Json.StrOf(o, "reasoningEffort"),
                Json.StrOf(o, "activity"),
                Json.BoolOf(o, "resident") ?? false,
                Json.StrOf(o, "lastTurnSummary"),
                Json.Long(o["lastChangeUnixMs"])));
        }
        return list;
    }
}

/// <summary>
/// 无活跃会话时的临时 leader 控制连接：发现端点 → register → initialize → 控制调用 → disconnect。
/// 只用于删除历史会话、查看 / 关闭在册会话等没有存活连接可复用的场景（设计 2026-12-18 §5.4）。
/// </summary>
public static class GrokLeaderControl
{
    public static async Task<string> CloseRemoteAsync(string sessionId,
        GrokLeaderControlOptions? options = null, int timeoutMs = GrokSession.LeaderCloseTimeoutMs,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return "skipped";
        options ??= new GrokLeaderControlOptions();
        var log = options.Log;
        var deadline = Environment.TickCount64 + Math.Max(200, timeoutMs);
        await using var conn = await OpenAsync(options, deadline, ct).ConfigureAwait(false);
        if (conn.Client is null) return conn.Status;
        try
        {
            var closeLeft = (int)(deadline - Environment.TickCount64);
            if (closeLeft <= 0) return "timeout";
            var result = await conn.Client.RequestAsync(GrokProtocol.SessionClose,
                new JsonObject { ["sessionId"] = sessionId }, closeLeft, ct).ConfigureAwait(false);
            return GrokSession.ParseCloseOutcome(result);
        }
        catch (TimeoutException)
        {
            return "timeout";
        }
        catch (OperationCanceledException)
        {
            return "timeout";
        }
        catch (Exception ex)
        {
            log?.Invoke($"[leader-control] close {sessionId} failed: {ex.Message}");
            return "error";
        }
    }

    /// <summary>
    /// 读取 leader 在册会话（<c>_x.ai/sessions/list</c>）。leader 不可达 / 超时 / 失败返回 null；
    /// 空列表用空集合表示，调用方据此区分「无会话」与「读不到」。
    /// </summary>
    public static async Task<IReadOnlyList<GrokLeaderSession>?> ListSessionsAsync(
        GrokLeaderControlOptions? options = null, int timeoutMs = GrokSession.LeaderListTimeoutMs,
        CancellationToken ct = default)
    {
        options ??= new GrokLeaderControlOptions();
        var log = options.Log;
        var deadline = Environment.TickCount64 + Math.Max(200, timeoutMs);
        await using var conn = await OpenAsync(options, deadline, ct).ConfigureAwait(false);
        if (conn.Client is null) return null;
        try
        {
            var left = (int)(deadline - Environment.TickCount64);
            if (left <= 0) return null;
            var result = await conn.Client.RequestAsync(GrokProtocol.Vendor.SessionsList,
                new JsonObject(), left, ct).ConfigureAwait(false);
            return GrokLeaderSession.ParseList(result);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[leader-control] list sessions failed: {ex.Message}");
            return null;
        }
    }

    private sealed class ControlConnection : IAsyncDisposable
    {
        public AcpClient? Client { get; init; }
        public GrokLeaderClient? Leader { get; init; }
        public string Status { get; init; } = "ok";

        public async ValueTask DisposeAsync()
        {
            if (Client is not null)
            {
                try { await Client.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { /* 连接可能已断开 */ }
            }
            else if (Leader is not null)
            {
                try { await Leader.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { /* 连接可能已断开 */ }
            }
        }
    }

    private static async Task<ControlConnection> OpenAsync(GrokLeaderControlOptions options, long deadline,
        CancellationToken ct)
    {
        var log = options.Log;
        GrokLeaderClient? leader = null;
        AcpClient? client = null;
        try
        {
            if (SshRemote.Current is { IsConnected: true } remote)
            {
                if (string.IsNullOrWhiteSpace(options.ExecutablePath)
                    && string.IsNullOrWhiteSpace(remote.Profile.GrokExecutable))
                {
                    // 远端缺 grok：与远端会话启动保持一致，先在后台触发官方安装再尝试连接。
                    await Task.Run(() => remote.EnsureGrokExecutable(log), ct).ConfigureAwait(false);
                }
                leader = await SshRemoteLeader.ConnectAsync(remote, BuildCapabilities(options),
                    options.ClientName, log, ct).ConfigureAwait(false);
            }
            else
            {
                var executable = string.IsNullOrWhiteSpace(options.ExecutablePath)
                    ? await GrokLocation.EnsureExecutableAsync(log, ct).ConfigureAwait(false)
                    : options.ExecutablePath!;
                var env = BuildEnv(options.Env);
                var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
                IReadOnlyList<LeaderEndpointCandidate> candidates;
                if (options.PrivateOnly)
                {
                    // 私有模式：控制连接只面向 COAX 自己的私有 leader（或显式 pipe / socket），
                    // 不探测 / 接入本机共享 leader（也不跑 grok leader list / 管道枚举）。
                    var selected = new List<LeaderEndpointCandidate>();
                    var explicitPipe = (options.LeaderPipe ?? "").Trim();
                    if (explicitPipe.Length > 0)
                    {
                        // 显式管道：只这一个候选（不追加默认 socket / 枚举）。
                        var candidatesExplicit = GrokLeaderEndpoint.LeaderEndpointCandidates(
                            explicitPipe, null, options.HomeDir, includeBoundPipes: false);
                        if (candidatesExplicit.Count > 0) selected.Add(candidatesExplicit[0]);
                    }
                    var explicitSocket = (options.LeaderSocket ?? "").Trim();
                    if (explicitSocket.Length > 0)
                    {
                        var resolved = GrokLeaderEndpoint.ExpandHome(explicitSocket, options.HomeDir);
                        var address = OperatingSystem.IsWindows()
                            ? GrokLeaderEndpoint.LeaderPipePath(resolved)
                            : resolved;
                        if (!selected.Any(c => c.Address == address))
                            selected.Add(new LeaderEndpointCandidate(address, "leaderSocket"));
                    }
                    if (options.PrivateEndpoint is { Length: > 0 } privateEndpoint)
                    {
                        var address = OperatingSystem.IsWindows()
                                      && !privateEndpoint.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase)
                                      && !privateEndpoint.StartsWith("//./pipe/", StringComparison.OrdinalIgnoreCase)
                            ? GrokLeaderEndpoint.LeaderPipePath(privateEndpoint)
                            : privateEndpoint;
                        if (!selected.Any(c => c.Address == address))
                            selected.Add(new LeaderEndpointCandidate(address, "privateLeader"));
                    }
                    candidates = selected;
                }
                else
                {
                    candidates = await GrokLeaderDiscovery.DiscoverEndpointsAsync(
                        executable, options.LeaderPipe, options.LeaderSocket, env,
                        TimeSpan.FromMilliseconds(Math.Max(200, Math.Min(options.ConnectTimeoutMs, remaining))),
                        ct, homeDir: options.HomeDir, includeBoundPipes: options.IncludeBoundPipes, log: log)
                        .ConfigureAwait(false);
                }
                foreach (var candidate in candidates)
                {
                    var left = (int)(deadline - Environment.TickCount64);
                    if (left <= 0) break;
                    try
                    {
                        leader = await GrokLeaderClient.ConnectAsync(candidate.Address,
                            BuildCapabilities(options), options.ClientName,
                            connectTimeoutMs: Math.Max(1, Math.Min(options.ConnectTimeoutMs, left)),
                            registerTimeoutMs: Math.Max(1, left), readyTimeoutMs: 0,
                            log: log, ct: ct).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        log?.Invoke($"[leader-control] connect {candidate.Address} failed: {ex.Message}");
                        leader = null;
                    }
                }
            }
            if (leader is null) return new ControlConnection { Status = "skipped" };

            client = new AcpClient { HoldOnDuplexClose = true };
            client.AttachDuplex(new LeaderDuplex(leader));
            var initLeft = (int)(deadline - Environment.TickCount64);
            if (initLeft <= 0)
                return new ControlConnection { Leader = leader, Client = client, Status = "timeout" };
            await client.RequestAsync(GrokProtocol.Initialize,
                GrokSession.BuildInitializeParams(false, false, false,
                    options.ClientName, options.ClientVersion), initLeft, ct).ConfigureAwait(false);
            return new ControlConnection { Client = client, Leader = leader };
        }
        catch (TimeoutException)
        {
            return new ControlConnection { Leader = leader, Client = client, Status = "timeout" };
        }
        catch (OperationCanceledException)
        {
            return new ControlConnection { Leader = leader, Client = client, Status = "timeout" };
        }
        catch (Exception ex)
        {
            log?.Invoke($"[leader-control] open failed: {ex.Message}");
            return new ControlConnection { Leader = leader, Client = client, Status = "error" };
        }
    }

    private static LeaderCapabilities BuildCapabilities(GrokLeaderControlOptions options) => new(
        YoloMode: false,
        AutoMode: false,
        DefaultModel: null,
        ClientVersion: options.ClientVersion,
        CodeNavEnabled: false,
        Terminal: false,
        FsRead: false,
        FsWrite: false,
        StatusLine: false,
        UserMessageEcho: false);

    private static Dictionary<string, string> BuildEnv(IReadOnlyDictionary<string, string>? extra)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        }
        if (extra is not null)
        {
            foreach (var kv in extra) env[kv.Key] = kv.Value;
        }
        return env;
    }
}
