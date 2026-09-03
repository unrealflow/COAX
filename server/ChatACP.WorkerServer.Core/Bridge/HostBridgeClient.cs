using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Bridge;

// ─────────────────────────────────────────────────────────────────────────────
// 插件 bridge 反向调用（设计文档 §10）：POST <bridgeUrl>/call，Bearer bridgeToken，
// body {name, arguments}。失败/离线返回 null（调用方按 §10 表降级）。
// 内部维护 per-workspace online 缓存 + 失败计数；15s 心跳由 registry 做，
// 本类额外暴露 MarkOnline 供心跳/注册回写。
// ─────────────────────────────────────────────────────────────────────────────

public sealed class HostBridgeClient : IHostBridgeClient
{
    private readonly IWorkspaceRegistry _registry;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly object _lock = new();
    private readonly Dictionary<string, (string Url, string Token)> _endpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _online = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _capabilities = new(StringComparer.Ordinal);

    public HostBridgeClient(IWorkspaceRegistry registry, HttpClient? http = null)
    {
        _registry = registry;
        if (http is null)
        {
            _http = new HttpClient(new SocketsHttpHandler
            {
                // loopback 专用：连接复用 + 不跟随非本机代理
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
            _ownsHttp = true;
        }
        else
        {
            _http = http;
            _ownsHttp = false;
        }
    }

    /// <summary>注册/更新 workspace bridge 端点（插件 register 时同步调用）。</summary>
    public void Register(string workspaceId, WorkspaceRegistration registration)
    {
        lock (_lock)
        {
            _endpoints[workspaceId] = (registration.BridgeUrl.TrimEnd('/'), registration.BridgeToken ?? "");
            _capabilities[workspaceId] = registration.Capabilities is { Count: > 0 };
            _online[workspaceId] = true;
            _failures[workspaceId] = 0;
        }
    }

    public void Unregister(string workspaceId)
    {
        lock (_lock)
        {
            _endpoints.Remove(workspaceId);
            _online.Remove(workspaceId);
            _failures.Remove(workspaceId);
            _capabilities.Remove(workspaceId);
        }
    }

    /// <summary>registry 心跳（15s）回写在线状态。</summary>
    public void MarkOnline(string workspaceId, bool online)
    {
        lock (_lock)
        {
            _online[workspaceId] = online;
            if (online) _failures[workspaceId] = 0;
        }
    }

    /// <summary>
    /// workspace bridge 端点读取（AgentManagerOptions 注入 wci/host_context/view_image
    /// MCP env 用）。返回 false = 未注册。
    /// </summary>
    public bool TryGetEndpoint(string workspaceId, out string url, out string token)
    {
        lock (_lock)
        {
            if (_endpoints.TryGetValue(workspaceId, out var ep))
            {
                url = ep.Url;
                token = ep.Token;
                return true;
            }
        }
        url = "";
        token = "";
        return false;
    }

    public bool IsOnline(string workspaceId)
    {
        lock (_lock)
        {
            // 无 bridge 端点（v3 独立模式）→ 离线：dirty/get_errors/resolve_agent 等走本地降级。
            if (!_endpoints.ContainsKey(workspaceId)) return false;
            if (_online.TryGetValue(workspaceId, out var cached)) return cached;
        }
        var ws = _registry.Get(workspaceId);
        return ws?.Online ?? false;
    }

    public bool HasCapability(string workspaceId, string capability)
    {
        lock (_lock)
        {
            // 无 bridge 端点 → 无能力上报（v3 独立模式）。
            if (!_endpoints.ContainsKey(workspaceId)) return false;
            if (_capabilities.TryGetValue(workspaceId, out var declared) && !declared)
                return false; // 注册时未声明 capabilities 列表 → 能力未上报
        }
        var ws = _registry.Get(workspaceId);
        return ws?.Capabilities.Contains(capability) == true;
    }

    public async Task<JsonObject?> CallAsync(string workspaceId, string toolName, JsonObject arguments, TimeSpan? timeout = null)
    {
        string url;
        string token;
        lock (_lock)
        {
            if (!_endpoints.TryGetValue(workspaceId, out var ep))
            {
                MarkOffline(workspaceId);
                return null;
            }
            (url, token) = ep;
            if (!IsOnline(workspaceId)) return null;
        }
        if (url.Length == 0)
        {
            MarkOffline(workspaceId);
            return null;
        }
        try
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(20));
            using var req = new HttpRequestMessage(HttpMethod.Post, url + "/call");
            if (token.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(
                new JsonObject
                {
                    ["name"] = toolName,
                    ["arguments"] = arguments.DeepClone(),
                }.ToJsonString(),
                Encoding.UTF8,
                "application/json");
            using var res = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                MarkOffline(workspaceId);
                return null;
            }
            var body = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(body) as JsonObject;
            if (node is null)
            {
                MarkOffline(workspaceId);
                return null;
            }
            MarkOnline(workspaceId, true);
            return node;
        }
        catch
        {
            // 失败计数：连续失败即视为离线（成功后清零）。心跳可重新拉回 online。
            lock (_lock)
            {
                var n = (_failures.TryGetValue(workspaceId, out var f) ? f : 0) + 1;
                _failures[workspaceId] = n;
                _online[workspaceId] = false;
            }
            return null;
        }
    }

    private void MarkOffline(string workspaceId)
    {
        lock (_lock) _online[workspaceId] = false;
    }
}
