using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Bridge;

namespace ChatACP.WorkerServer;

/// <summary>
/// 工作区心跳（15s）：GET {bridgeUrl}/health 带 bridgeToken（插件 bridge 的 /health 在鉴权后，
/// workerMcpBridge.ts:88-109）→ registry.UpdateOnline。不注销，只标 offline。
/// </summary>
public sealed class WorkspaceHeartbeat : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private readonly WorkspaceRegistry _registry;
    private readonly HostBridgeClient _bridge;
    private readonly IWorkerEventSink _sink;
    private readonly PeriodicTimer _timer;
    private readonly Task _loop;

    public WorkspaceHeartbeat(WorkspaceRegistry registry, HostBridgeClient bridge, IWorkerEventSink sink)
    {
        _registry = registry;
        _bridge = bridge;
        _sink = sink;
        _timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        _loop = Task.Run(async () =>
        {
            while (await _timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                try { await PingAllAsync().ConfigureAwait(false); }
                catch (Exception ex) { _sink.Log("warn", $"heartbeat loop error: {ex.Message}"); }
            }
        });
    }

    public async Task PingAllAsync()
    {
        foreach (var ws in _registry.All())
        {
            var online = await PingAsync(ws).ConfigureAwait(false);
            _registry.UpdateOnline(ws.WorkspaceId, online);
            _bridge.MarkOnline(ws.WorkspaceId, online);
        }
    }

    private async Task<bool> PingAsync(WorkspaceInfo ws)
    {
        if (!_bridge.TryGetEndpoint(ws.WorkspaceId, out var url, out var token)) return false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{url.TrimEnd('/')}/health");
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
            using var res = await Http.SendAsync(req).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        try { _loop.Wait(500); } catch { /* shutdown */ }
    }
}
