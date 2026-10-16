using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>mihomo 外部控制器（externalController）HTTP 客户端。</summary>
public sealed class MihomoApi
{
    private const string DefaultTestUrl = "http://www.gstatic.com/generate_204";

    /// <summary>控制器本机回环调用：共享单例 + 8s 超时，避免每次操作新建连接池。</summary>
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        // 控制器默认在本机，直连不经系统代理：与 ChatACP（Node fetch 不认系统代理）行为一致，
        // 也避免系统代理指向已停端口的代理时把本机调用一起带偏。
        var handler = new HttpClientHandler { UseProxy = false, Proxy = null };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }

    private readonly string? _secret;
    private readonly Action<string>? _log;

    public MihomoApi(string baseUrl, string? secret = null, Action<string>? log = null)
    {
        BaseUrl = Normalize(baseUrl);
        _secret = string.IsNullOrWhiteSpace(secret) ? null : secret.Trim();
        _log = log;
    }

    /// <summary>补全 scheme 后的控制器根地址（无尾斜杠）。</summary>
    public string BaseUrl { get; }

    /// <summary>GET /version。</summary>
    public Task<JsonObject?> GetVersionAsync(CancellationToken ct = default) => GetJsonAsync("/version", ct);

    /// <summary>GET /proxies（返回 <c>proxies</c> 映射原样）。</summary>
    public Task<JsonObject?> GetProxiesAsync(CancellationToken ct = default) => GetJsonAsync("/proxies", ct);

    /// <summary>GET /configs。</summary>
    public Task<JsonObject?> GetConfigsAsync(CancellationToken ct = default) => GetJsonAsync("/configs", ct);

    /// <summary>PUT /proxies/{group} 选中节点；2xx 视为成功。</summary>
    public async Task<bool> SelectProxyAsync(string group, string proxy, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(group) || string.IsNullOrWhiteSpace(proxy)) return false;
        var body = new JsonObject { ["name"] = proxy };
        return await PutAsync($"/proxies/{Uri.EscapeDataString(group)}", body, ct).ConfigureAwait(false);
    }

    /// <summary>PATCH /configs（端口 / 模式 / 允许局域网等热改）。</summary>
    public Task<bool> PatchConfigsAsync(JsonObject patch, CancellationToken ct = default)
    {
        if (patch is null) return Task.FromResult(false);
        return PatchAsync("/configs", patch, ct);
    }

    /// <summary>GET /proxies/{proxy}/delay；失败返回 null（超时 / 不可达 / 非 2xx）。</summary>
    public async Task<int?> GetProxyDelayAsync(string proxy, string? testUrl = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return null;
        var url = string.IsNullOrWhiteSpace(testUrl) ? DefaultTestUrl : testUrl.Trim();
        var path = $"/proxies/{Uri.EscapeDataString(proxy)}/delay?timeout=5000&url={Uri.EscapeDataString(url)}";
        var doc = await GetJsonAsync(path, ct).ConfigureAwait(false);
        if (doc?["delay"] is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)d;
        }
        return null;
    }

    /// <summary>把 <c>host:port</c> / <c>http://host:port</c> 统一成带 scheme 的根地址。</summary>
    private static string Normalize(string baseUrl)
    {
        var text = (baseUrl ?? "").Trim();
        if (text.Length == 0) text = "127.0.0.1:9090";
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            text = "http://" + text;
        return text.TrimEnd('/');
    }

    private async Task<JsonObject?> GetJsonAsync(string path, CancellationToken ct)
    {
        try
        {
            using var req = NewRequest(HttpMethod.Get, path);
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                Log($"GET {path} → {(int)res.StatusCode}");
                return null;
            }
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception ex)
        {
            Log($"GET {path} 失败：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    private async Task<bool> PutAsync(string path, JsonObject body, CancellationToken ct) =>
        await SendJsonAsync(HttpMethod.Put, path, body, ct).ConfigureAwait(false);

    private async Task<bool> PatchAsync(string path, JsonObject body, CancellationToken ct) =>
        await SendJsonAsync(new HttpMethod("PATCH"), path, body, ct).ConfigureAwait(false);

    private async Task<bool> SendJsonAsync(HttpMethod method, string path, JsonObject body, CancellationToken ct)
    {
        try
        {
            using var req = NewRequest(method, path);
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                Log($"{method.Method} {path} → {(int)res.StatusCode}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"{method.Method} {path} 失败：{ex.GetType().Name} {ex.Message}");
            return false;
        }
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, BaseUrl + path);
        // secret 走请求头而不是共享 HttpClient 的默认头：多实例可带不同 secret
        if (_secret is not null)
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _secret);
        return req;
    }

    private void Log(string line)
    {
        try { _log?.Invoke(line); } catch { /* 订阅方（UI）异常不影响 API 调用 */ }
    }
}
