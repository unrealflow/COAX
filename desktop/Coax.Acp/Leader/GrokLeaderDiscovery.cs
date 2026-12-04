using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Coax.Acp.Leader;

/// <summary><c>grok leader list --json</c> 的一条。</summary>
public sealed record LeaderListEntry(
    int? Pid, string? SocketPath, string? Classification, string? WsUrlSuffix);

/// <summary>register 上报的客户端能力（leader 在 session/new / load 时写进 _meta）。</summary>
public sealed record LeaderCapabilities(
    bool YoloMode,
    bool AutoMode,
    string? DefaultModel,
    string? ClientVersion,
    bool CodeNavEnabled,
    bool Terminal,
    bool FsRead,
    bool FsWrite,
    bool StatusLine,
    bool UserMessageEcho);

/// <summary>
/// Grok leader 发现、能力映射与 detached 拉起（ChatACP <c>leaderDiscovery.ts</c> 的等价实现）。
/// <para>
/// 能力位必须如实上报 <c>terminal / fs_read / fs_write</c>：leader 会把它们注入每个
/// <c>session/new</c> 的 <c>_meta</c>，agent 优先读 _meta；上报 false 会废掉 Keep/Undo 与终端桥。
/// </para>
/// </summary>
public static class GrokLeaderDiscovery
{
    public static string LeaderLogPath(string? homeDir = null) =>
        Path.Combine(homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".grok", "leader.log");

    /// <summary>classification 是 Rust 枚举的 Debug 输出；"Unreachable" 也含 "reachable"，必须整词比较。</summary>
    public static bool IsReachableLeaderEntry(LeaderListEntry entry) =>
        string.Equals(entry.Classification?.Trim(), "Reachable", StringComparison.OrdinalIgnoreCase);

    /// <summary>解析 <c>grok leader list --json</c>：数组 / <c>{leaders:[…]}</c> / NDJSON 三种形态。</summary>
    public static IReadOnlyList<LeaderListEntry> ParseLeaderList(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return [];

        static List<LeaderListEntry> Normalize(JsonNode? node)
        {
            var list = node switch
            {
                JsonArray array => array,
                JsonObject obj when obj["leaders"] is JsonArray leaders => leaders,
                JsonObject obj => new JsonArray(obj.DeepClone()),
                _ => null,
            };
            var output = new List<LeaderListEntry>();
            if (list is null) return output;
            foreach (var item in list.OfType<JsonObject>())
            {
                output.Add(new LeaderListEntry(
                    item["pid"] is JsonValue pid && pid.TryGetValue<int>(out var p) ? p : null,
                    item["socketPath"] is JsonValue sp && sp.TryGetValue<string>(out var s) ? s : null,
                    item["classification"] is JsonValue c && c.TryGetValue<string>(out var cs) ? cs : null,
                    item["wsUrlSuffix"] is JsonValue w && w.TryGetValue<string>(out var ws) ? ws : null));
            }
            return output;
        }

        try
        {
            return Normalize(JsonNode.Parse(text));
        }
        catch (Exception)
        {
            var output = new List<LeaderListEntry>();
            foreach (var line in text.Split('\n'))
            {
                var t = line.Trim();
                if (!t.StartsWith('{') && !t.StartsWith('[')) continue;
                try { output.AddRange(Normalize(JsonNode.Parse(t))); }
                catch (Exception) { /* 单行损坏不影响其它行 */ }
            }
            return output;
        }
    }

    /// <summary>自动拉起 leader 的参数：常驻（关窗不退）+ 按需中继。</summary>
    public static IReadOnlyList<string> LeaderSpawnArgs(IReadOnlyDictionary<string, string>? env = null)
    {
        var args = new List<string> { "agent", "leader", "--no-exit-on-disconnect", "--relay-on-demand" };
        if (env is not null)
        {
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
        }
        return args;
    }

    /// <summary>沙箱 profile 请求（GROK_SANDBOX），off/none 归一成 null。</summary>
    public static string? RequestedSandboxProfile(IReadOnlyDictionary<string, string> env)
    {
        if (!env.TryGetValue("GROK_SANDBOX", out var raw)) return null;
        var name = (raw ?? "").Trim();
        if (name.Length == 0) return null;
        return name.Equals("off", StringComparison.OrdinalIgnoreCase)
               || name.Equals("none", StringComparison.OrdinalIgnoreCase)
            ? null
            : name;
    }

    /// <summary>
    /// <c>[sandbox] profile</c> 的最小 TOML 读取：grok 的解析优先级是
    /// requirement &gt; --sandbox &gt; GROK_SANDBOX &gt; config，config 里的限制同样要关掉 leader。
    /// </summary>
    public static string? SandboxProfileFromConfig(string? toml)
    {
        var table = "";
        foreach (var rawLine in (toml ?? "").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith('['))
            {
                table = line.StartsWith("[[") ? "" : line.Trim('[', ']').Trim();
                continue;
            }
            if (table != "sandbox") continue;
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            if (line[..idx].Trim() != "profile") continue;
            var value = line[(idx + 1)..].Trim().Trim('"', '\'');
            if (value.Length == 0) return null;
            return value.Equals("off", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? null
                : value;
        }
        return null;
    }

    /// <summary>detached 拉起的 leader：pid + 日志路径（<c>~/.grok/leader.log</c>）。</summary>
    public sealed record LeaderSpawnInfo(int? Pid, string LogPath);

    /// <summary>
    /// detached 拉起 <c>grok agent leader --no-exit-on-disconnect --relay-on-demand</c>。
    /// 子进程不挂给 AcpClient 的存活表、也不会随宿主退出被 kill（§5.4 / §5.5）；
    /// stdout / stderr 追加到 <c>~/.grok/leader.log</c>，与 ChatACP 的 errFd 重定向等价。
    /// </summary>
    public static LeaderSpawnInfo SpawnLeaderAsync(
        string executable, IReadOnlyDictionary<string, string> env, string? cwd,
        Action<string>? log = null)
    {
        var logPath = LeaderLogPath();
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!string.IsNullOrWhiteSpace(cwd)) psi.WorkingDirectory = cwd;
        foreach (var arg in LeaderSpawnArgs(env)) psi.ArgumentList.Add(arg);
        foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        var process = Process.Start(psi)
                      ?? throw new InvalidOperationException("leader spawn returned null");
        var gate = new object();
        void Append(string line)
        {
            try
            {
                lock (gate) File.AppendAllText(logPath, line + Environment.NewLine);
            }
            catch (Exception) { /* 日志写失败不能拖垮 leader */ }
        }
        _ = Task.Run(async () =>
        {
            try { while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line) Append(line); }
            catch (Exception) { /* 子进程退出 / 管道关闭 */ }
        });
        _ = Task.Run(async () =>
        {
            try { while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line) Append(line); }
            catch (Exception) { /* 同上 */ }
        });
        log?.Invoke($"[leader] spawn requested pid={process.Id} log={logPath}");
        return new LeaderSpawnInfo(process.Id, logPath);
    }

    /// <summary>
    /// 拉起后按 250ms 轮询「发现 + 连接」，直到预算耗尽（ChatACP §5.4 step 5）。
    /// <paramref name="probe"/> 负责一次真实的发现 + 接入；成功返回 true。
    /// </summary>
    public static async Task<bool> SpawnAndWaitAsync(
        string executable, IReadOnlyDictionary<string, string> env, string? cwd,
        Func<CancellationToken, Task<bool>> probe, TimeSpan budget,
        Action<string>? log = null, Func<int, CancellationToken, Task>? delay = null,
        Func<LeaderSpawnInfo>? spawn = null, CancellationToken ct = default)
    {
        LeaderSpawnInfo spawned;
        try
        {
            spawned = (spawn ?? (() => SpawnLeaderAsync(executable, env, cwd, log)))();
        }
        catch (Exception ex)
        {
            log?.Invoke($"[leader] spawn failed: {ex.Message}");
            return false;
        }

        var delayFn = delay ?? ((ms, token) => Task.Delay(ms, token));
        var deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
        {
            await delayFn(250, ct).ConfigureAwait(false);
            if (await probe(ct).ConfigureAwait(false)) return true;
        }
        if (!ct.IsCancellationRequested)
            log?.Invoke($"[leader] spawn timeout after {budget.TotalMilliseconds:0}ms; see {spawned.LogPath}");
        return false;
    }

    /// <summary>
    /// 与 <see cref="SpawnAndWaitAsync"/> 相同的拉起 + 250ms 轮询，但返回第一次成功的接入结果。
    /// 用于「候选端点一个都接不上」的兜底：发现不到端点与连接被拒走同一条路径，
    /// 避免 leader 进程已经消失时永远不拉起（ChatACP reconnect 复用 autoStart 分支）。
    /// </summary>
    public static async Task<T?> SpawnAndProbeAsync<T>(
        string executable, IReadOnlyDictionary<string, string> env, string? cwd,
        Func<CancellationToken, Task<T?>> probe, TimeSpan budget,
        Action<string>? log = null, Func<LeaderSpawnInfo>? spawn = null,
        Func<int, CancellationToken, Task>? delay = null, CancellationToken ct = default)
        where T : class
    {
        T? hit = null;
        await SpawnAndWaitAsync(executable, env, cwd,
            async token => (hit = await probe(token).ConfigureAwait(false)) is not null,
            budget, log, delay, spawn, ct).ConfigureAwait(false);
        return hit;
    }

    /// <summary>
    /// leader 端点候选，按尝试顺序：显式 pipe / socket → 默认 socket → 唯一已绑定管道 →
    /// <see cref="WsSuffixAddress"/> → <c>grok leader list</c> 报告的端点。
    /// 显式配置永远排在最前，列表结果只作兜底追加（ChatACP 先试本地候选，再问 CLI）。
    /// 沙箱请求下返回空（不接 leader）。
    /// </summary>
    public static async Task<IReadOnlyList<LeaderEndpointCandidate>> DiscoverEndpointsAsync(
        string executable, string? leaderPipe, string? leaderSocket,
        IReadOnlyDictionary<string, string> env, TimeSpan timeout, CancellationToken ct = default,
        Func<CancellationToken, Task<IReadOnlyList<LeaderListEntry>>>? listOverride = null,
        string? homeDir = null, bool includeBoundPipes = true, Action<string>? log = null)
    {
        if (RequestedSandboxProfile(env) is not null) return [];

        var candidates = new List<LeaderEndpointCandidate>(
            GrokLeaderEndpoint.LeaderEndpointCandidates(
                leaderPipe, leaderSocket, homeDir,
                pipes: includeBoundPipes ? GrokLeaderEndpoint.ListLeaderPipes(log: log) : [],
                includeBoundPipes: includeBoundPipes));

        // 非生产实例：grok 按 WS URL 清洗后的后缀绑 leader-<suffix>.sock，
        // 它同样是发现候选（ChatACP leaderDiscovery §5.4）。
        var wsAddress = WsSuffixAddress(env);
        if (wsAddress is not null && !candidates.Any(c => c.Address == wsAddress))
            candidates.Add(new LeaderEndpointCandidate(wsAddress, "wsSuffix"));

        var listed = listOverride is null
            ? await ListAsync(executable, timeout, ct).ConfigureAwait(false)
            : await listOverride(ct).ConfigureAwait(false);
        var reachable = listed.Where(IsReachableLeaderEntry).ToArray();
        // ChatACP 只在「唯一可达项且带 socketPath」时补一个列表候选，且排在本地候选之后：
        // 显式 --leader-pipe / --leader-socket 不能被列表结果绕过。
        if (reachable.Length == 1 && reachable[0].SocketPath is { Length: > 0 } socketPath)
        {
            var socket = GrokLeaderEndpoint.ExpandHome(socketPath);
            var address = OperatingSystem.IsWindows()
                ? GrokLeaderEndpoint.LeaderPipePath(socket)
                : socket;
            if (!candidates.Any(c => c.Address == address))
                candidates.Add(new LeaderEndpointCandidate(address, "leaderList"));
        }
        return candidates;
    }

    /// <summary>
    /// 非生产实例的 WS 后缀端点：<c>~/.grok/leader-&lt;suffix&gt;.sock</c> 推导出的管道 / socket。
    /// 没有 <c>GROK_WS_URL</c> 或清洗后为空时返回 null。
    /// </summary>
    public static string? WsSuffixAddress(IReadOnlyDictionary<string, string> env, string? homeDir = null)
    {
        if (!env.TryGetValue("GROK_WS_URL", out var wsUrl) || string.IsNullOrWhiteSpace(wsUrl))
            return null;
        var socket = GrokLeaderEndpoint.SuffixedLeaderSocketPath(wsUrl, homeDir);
        return OperatingSystem.IsWindows() ? GrokLeaderEndpoint.LeaderPipePath(socket) : socket;
    }

    /// <summary>首个候选（单端点调用方）；沙箱或没有候选时返回 null。</summary>
    public static async Task<LeaderEndpointCandidate?> DiscoverAsync(
        string executable, string? leaderPipe, string? leaderSocket,
        IReadOnlyDictionary<string, string> env, TimeSpan timeout, CancellationToken ct = default) =>
        (await DiscoverEndpointsAsync(executable, leaderPipe, leaderSocket, env, timeout, ct)
            .ConfigureAwait(false)).FirstOrDefault();

    /// <summary>执行 <c>grok leader list --json</c>；命令不存在 / 超时都按「没有 leader」处理。</summary>
    public static async Task<IReadOnlyList<LeaderListEntry>> ListAsync(
        string executable, TimeSpan timeout, CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "leader", "list", "--json" }) psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process is null) return [];
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            var stdout = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            try { await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
                return [];
            }
            return ParseLeaderList(await stdout.ConfigureAwait(false));
        }
        catch (Exception)
        {
            return [];
        }
    }
}
