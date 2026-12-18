using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// chatacp-tools 的 search：DeepSeek Search API（POST {baseUrl}/v1/tools/search）。
/// 契约与 ChatACP 的 src/acp-module/bridge/search.ts 对齐：字段名（need_content / ori_question）、
/// query 上限 128、count 上限 50、错误文案与状态码提示。
/// 配置取 agents.json 顶层 search 块：baseUrl / apiKey / count / needContent / localization / timeoutMs。
/// </summary>
public sealed class WebSearch
{
    private const int MaxQueryChars = 128;
    private const int DefaultCount = 10;
    private const int DefaultTimeoutMs = 60_000;
    private const string DefaultBaseUrl = "https://api.deepseek.com";

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Action<string>? _log;

    public WebSearch(Action<string>? log = null) => _log = log;

    /// <summary>是否配置了 search.apiKey：未配置时不向模型广告 web_search。</summary>
    public static bool IsConfigured()
    {
        try { return Config.Read().ApiKey.Length > 0; }
        catch (Exception) { return false; }
    }

    public async Task<JsonObject> RunAsync(JsonObject args, CancellationToken ct)
    {
        var cfg = Config.Read();
        if (cfg.ApiKey.Length == 0)
        {
            return Error("search-config",
                "search: no API key configured. Set the top-level \"search\".apiKey in " +
                SharedConfig.AgentsReadOnly.FilePath + ".");
        }

        var query = (Json.StrOf(args, "query") ?? "").Trim();
        if (query.Length == 0) return Error("search-query", "search: query is required");
        if (Chars(query) > MaxQueryChars)
        {
            return Error("search-query", $"search: query must be at most {MaxQueryChars} characters");
        }

        var count = Json.IntOf(args, "count") is { } wanted && wanted >= 1
            ? Math.Min(wanted, 50)
            : cfg.Count;
        var needContent = Json.BoolOf(args, "needContent") ?? cfg.NeedContent;
        var oriQuestion = (Json.StrOf(args, "oriQuestion") ?? "").Trim();
        var localization = (Json.StrOf(args, "localization") ?? "").Trim();
        if (localization.Length == 0) localization = cfg.Localization;

        var body = new JsonObject
        {
            ["query"] = query,
            ["count"] = count,
            ["need_content"] = needContent,
        };
        if (oriQuestion.Length > 0) body["ori_question"] = oriQuestion;
        if (localization.Length > 0) body["localization"] = localization;

        var url = Endpoint(cfg.BaseUrl);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(cfg.TimeoutMs);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);
            using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var raw = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

            JsonNode? parsed = null;
            try { parsed = raw.Length == 0 ? null : JsonNode.Parse(raw); }
            catch (System.Text.Json.JsonException) { /* 非 JSON 错误体：下面按原文截断上报 */ }

            if (!response.IsSuccessStatusCode)
            {
                var message = parsed?["error"]?["message"]?.GetValue<string>() is { Length: > 0 } api
                    ? api
                    : Clip(raw.Trim(), 400);
                return Error("search-http",
                    $"search failed (HTTP {(int)response.StatusCode}{StatusHint(response.StatusCode)}): " +
                    (message.Length > 0 ? message : "request failed"));
            }

            if (parsed is not JsonObject obj)
            {
                return Error("search-response", $"search: unexpected response from {url}: {Clip(raw, 200)}");
            }

            var results = obj["results"] as JsonArray ?? [];
            _log?.Invoke($"search \"{Clip(query, 40)}\" -> {results.Count} results");
            return new JsonObject
            {
                ["query"] = query,
                ["count"] = results.Count,
                ["results"] = results.DeepClone(),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Error("search-timeout",
                $"search: request to {url} failed - timed out after {cfg.TimeoutMs}ms");
        }
        catch (Exception ex)
        {
            return Error("search-failed", $"search: request to {url} failed - {ex.Message}");
        }
    }

    /// <summary>baseUrl 可以是 https://api.deepseek.com、…/v1 或完整 …/tools/search。</summary>
    internal static string Endpoint(string baseUrl)
    {
        var basePart = baseUrl.Trim().TrimEnd('/');
        if (basePart.EndsWith("/tools/search", StringComparison.Ordinal)) return basePart;
        if (basePart.EndsWith("/v1", StringComparison.Ordinal)) return basePart + "/tools/search";
        return basePart + "/v1/tools/search";
    }

    private static int Chars(string value) => value.EnumerateRunes().Count();

    private static string Clip(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";

    private static string StatusHint(System.Net.HttpStatusCode status) => (int)status switch
    {
        401 => " (check the API key)",
        402 => " (account balance is insufficient)",
        429 => " (rate limited; retry later)",
        _ => "",
    };

    private static JsonObject Error(string code, string message) => new()
    {
        ["error"] = code,
        ["message"] = message,
    };

    private sealed record Config(
        string BaseUrl, string ApiKey, int Count, bool NeedContent, string Localization, int TimeoutMs)
    {
        public static Config Read()
        {
            var cfg = SharedConfig.AgentsReadOnly;
            var baseUrl = cfg.GetString("search", "baseUrl")?.Trim() is { Length: > 0 } b ? b : DefaultBaseUrl;
            var count = cfg.GetInt("search", "count") is { } c && c >= 1 ? Math.Min(c, 50) : DefaultCount;
            var timeout = cfg.GetInt("search", "timeoutMs") is { } t && t >= 1000 ? t : DefaultTimeoutMs;
            return new Config(
                baseUrl,
                cfg.GetString("search", "apiKey")?.Trim() ?? "",
                count,
                cfg.GetBool("search", "needContent") ?? false,
                cfg.GetString("search", "localization")?.Trim() ?? "",
                timeout);
        }
    }
}
