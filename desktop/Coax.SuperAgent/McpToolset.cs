using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Coax.SuperAgent;

/// <summary>
/// 通用能力通道客户端（MCP <c>2025-06-18</c>，HTTP + Bearer）：
/// 工具清单来自服务端 <c>tools/list</c>，调用走 <c>tools/call</c>。
/// <para>
/// 子进程不认识任何具体能力：新增一项工具只需要在能力提供方（桌面命令注册表 / 独立 MCP 服务）
/// 注册一次，这里无需改动，也不需要桌面改工具包装。
/// </para>
/// </summary>
internal sealed class McpToolset : IDisposable
{
    private const string ProtocolVersion = "2025-06-18";
    private static long _nextId;

    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string _url;
    private readonly string _token;
    private readonly Action<string>? _log;

    private McpToolset(string url, string token, Action<string>? log)
    {
        _url = url;
        _token = token;
        _log = log;
    }

    public string ServerName { get; private set; } = "capability";

    /// <summary>连接并完成 initialize 握手；失败返回 null（调用方据此明确报「能力通道不可用」）。</summary>
    public static async Task<McpToolset?> ConnectAsync(string? url, string? token, Action<string>? log,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var toolset = new McpToolset(url, token ?? "", log);
        try
        {
            var reply = await toolset.SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = ++_nextId,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "coax-superagent", ["version"] = "1.0.0" },
                },
            }, ct).ConfigureAwait(false);
            toolset.ServerName = (string?)reply?["result"]?["serverInfo"]?["name"] ?? "capability";
            await toolset.NotifyAsync("notifications/initialized", ct).ConfigureAwait(false);
            return toolset;
        }
        catch (Exception ex)
        {
            log?.Invoke($"能力通道连接失败（{url}）：{ex.Message}");
            toolset.Dispose();
            return null;
        }
    }

    /// <summary>服务端声明的工具清单（原样返回 <c>inputSchema</c>，不做二次推断）。</summary>
    public async Task<IReadOnlyList<AITool>> ListToolsAsync(CancellationToken ct)
    {
        var reply = await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ++_nextId,
            ["method"] = "tools/list",
            ["params"] = new JsonObject(),
        }, ct).ConfigureAwait(false);
        var tools = new List<AITool>();
        if (reply?["result"]?["tools"] is not JsonArray declarations) return tools;
        foreach (var item in declarations)
        {
            if (item is not JsonObject declaration) continue;
            var name = (string?)declaration["name"];
            if (string.IsNullOrWhiteSpace(name)) continue;
            var schema = declaration["inputSchema"] as JsonObject ?? new JsonObject { ["type"] = "object" };
            tools.Add(new McpFunction(this, name, (string?)declaration["description"] ?? "", schema));
        }
        _log?.Invoke($"能力通道：{tools.Count} 个工具（{_url}）");
        return tools;
    }

    /// <summary>调用一次工具：文本块拼接返回；图片块转成 <see cref="DataContent"/> 供模型直接看图。</summary>
    public async Task<object?> CallAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        var reply = await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ++_nextId,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
        }, ct).ConfigureAwait(false);

        if (reply?["error"] is JsonObject error)
            throw new InvalidOperationException($"能力通道错误（{name}）：{(string?)error["message"]}");
        var result = reply?["result"] as JsonObject;
        if (result is null) return "";
        var text = new StringBuilder();
        var parts = new List<AIContent>();
        if (result["content"] is JsonArray content)
        {
            foreach (var item in content)
            {
                if (item is not JsonObject block) continue;
                switch ((string?)block["type"])
                {
                    case "text":
                        var chunk = (string?)block["text"] ?? "";
                        if (chunk.Length > 0)
                        {
                            text.Append(chunk);
                            parts.Add(new TextContent(chunk));
                        }
                        break;
                    case "image":
                        var data = (string?)block["data"];
                        if (string.IsNullOrWhiteSpace(data)) break;
                        try
                        {
                            parts.Add(new DataContent(Convert.FromBase64String(data),
                                (string?)block["mimeType"] ?? "image/png"));
                        }
                        catch (FormatException)
                        {
                            // 坏帧不当成工具失败：文本块照常回给模型。
                        }
                        break;
                }
            }
        }
        if ((bool?)result["isError"] == true)
            throw new InvalidOperationException(text.Length > 0 ? text.ToString() : $"工具失败：{name}");
        if (parts.Count == 0) return text.ToString();
        if (parts.Count == 1 && parts[0] is TextContent only) return only.Text ?? "";
        return parts;
    }

    private async Task<JsonObject?> SendAsync(JsonObject frame, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = new StringContent(frame.ToJsonString(), new UTF8Encoding(false), "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (_token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"能力通道 HTTP {(int)response.StatusCode}：{Trim(body)}");
        if (body.TrimStart().StartsWith("event:", StringComparison.Ordinal))
            body = ExtractSseData(body);
        return JsonNode.Parse(body) as JsonObject;
    }

    private async Task NotifyAsync(string method, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = new StringContent(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = new JsonObject(),
            }.ToJsonString(), new UTF8Encoding(false), "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (_token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var _ = await _http.SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>服务端按 Accept 协商才回 SSE；这里取最后一条 data 行作为应答。</summary>
    private static string ExtractSseData(string body)
    {
        var last = "";
        foreach (var line in body.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith("data:", StringComparison.Ordinal)) last = trimmed[5..].Trim();
        }
        return last.Length > 0 ? last : "{}";
    }

    private static string Trim(string text) => text.Length <= 300 ? text : text[..300] + "…";

    public void Dispose() => _http.Dispose();
}

/// <summary>把一条服务端声明的工具变成可调用的 <see cref="AIFunction"/>：schema 原样使用，不做参数推断。</summary>
internal sealed class McpFunction : AIFunction
{
    private readonly McpToolset _toolset;
    private readonly JsonElement _schema;

    public McpFunction(McpToolset toolset, string name, string description, JsonObject schema)
    {
        _toolset = toolset;
        Name = name;
        Description = description;
        // NativeAOT：schema 直接按 JSON 文本解析，走反射序列化会触发 IL2026/IL3050。
        using var document = JsonDocument.Parse(schema.ToJsonString());
        _schema = document.RootElement.Clone();
    }

    public override string Name { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema => _schema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject();
        foreach (var (key, value) in arguments)
        {
            if (JsonBridge.ToNode(value) is { } node) payload[key] = node;
        }
        return await _toolset.CallAsync(Name, payload, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>NativeAOT 安全的参数转 JSON：模型侧参数只会是基元 / JsonElement / 字符串集合。</summary>
internal static class JsonBridge
{
    public static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null
            : JsonNode.Parse(element.GetRawText()),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        decimal number => JsonValue.Create(number),
        IEnumerable<string> items => new JsonArray(items.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()),
        _ => JsonValue.Create(value.ToString()),
    };
}