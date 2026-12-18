using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;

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
    public int ConnectTimeoutMs { get; init; } = 12_000;
    public string ClientName { get; init; } = "coax-desktop";
    public string ClientVersion { get; init; } = "0.1.0";
    public Action<string>? Log { get; init; }
}

/// <summary>
/// 无活跃会话时的临时 leader 控制连接：发现端点 → register → initialize → session/close → disconnect。
/// 只用于删除历史会话等没有存活连接可复用的场景（设计 2026-12-18 §5.4）。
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
        AcpClient? client = null;
        GrokLeaderClient? leader = null;
        try
        {
            var executable = string.IsNullOrWhiteSpace(options.ExecutablePath)
                ? GrokLocation.ResolveExecutable()
                : options.ExecutablePath!;
            var env = BuildEnv(options.Env);
            var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
            var candidates = await GrokLeaderDiscovery.DiscoverEndpointsAsync(
                executable, options.LeaderPipe, options.LeaderSocket, env,
                TimeSpan.FromMilliseconds(Math.Max(200, Math.Min(options.ConnectTimeoutMs, remaining))),
                ct, homeDir: options.HomeDir, includeBoundPipes: options.IncludeBoundPipes, log: log)
                .ConfigureAwait(false);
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
            if (leader is null) return "skipped";

            client = new AcpClient { HoldOnDuplexClose = true };
            client.AttachDuplex(new LeaderDuplex(leader));
            var initLeft = (int)(deadline - Environment.TickCount64);
            if (initLeft <= 0) return "timeout";
            await client.RequestAsync(GrokProtocol.Initialize,
                GrokSession.BuildInitializeParams(false, false, false,
                    options.ClientName, options.ClientVersion), initLeft, ct).ConfigureAwait(false);
            var closeLeft = (int)(deadline - Environment.TickCount64);
            if (closeLeft <= 0) return "timeout";
            var result = await client.RequestAsync(GrokProtocol.SessionClose,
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
        finally
        {
            if (client is not null)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { /* 连接可能已断开 */ }
            }
            else if (leader is not null)
            {
                try { await leader.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { /* 连接可能已断开 */ }
            }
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
