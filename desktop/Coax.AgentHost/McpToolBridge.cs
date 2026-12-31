using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;

namespace Coax.AgentHost;

internal sealed class McpToolBridge : IDisposable
{
    private const string ProtocolVersion = "2025-06-18";
    private static long _nextId;

    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string _url;
    private readonly string _token;
    private readonly Dictionary<string, string> _originalByRegistered = new(StringComparer.Ordinal);

    private McpToolBridge(string url, string token)
    {
        _url = url;
        _token = token;
    }

    public string ServerName { get; private set; } = "capability";

    public static async Task<McpToolBridge?> ConnectAsync(string? url, string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var bridge = new McpToolBridge(url, token ?? "");
        try
        {
            var reply = await bridge.SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = ++_nextId,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "coax-agent-host", ["version"] = "1.0.0" },
                },
            }, ct).ConfigureAwait(false);
            bridge.ServerName = (string?)reply?["result"]?["serverInfo"]?["name"] ?? "capability";
            await bridge.NotifyAsync("notifications/initialized", ct).ConfigureAwait(false);
            return bridge;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"coax-agent-host: 能力通道连接失败（{url}）：{ex.Message}");
            bridge.Dispose();
            return null;
        }
    }

    public async Task<IReadOnlyList<AgentToolDefinition>> ListToolsAsync(CancellationToken ct)
    {
        var reply = await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ++_nextId,
            ["method"] = "tools/list",
            ["params"] = new JsonObject(),
        }, ct).ConfigureAwait(false);
        var tools = new List<AgentToolDefinition>();
        if (reply?["result"]?["tools"] is not JsonArray declarations)
        {
            Console.Error.WriteLine($"coax-agent-host: 能力通道：0 个工具（{_url}）");
            return tools;
        }

        _originalByRegistered.Clear();
        var usedNames = new HashSet<string>(
            AgentBuiltInToolFactory.BuiltInToolNames.Where(static name => !string.Equals(name, "request_user_input", StringComparison.Ordinal)),
            StringComparer.Ordinal);
        foreach (var item in declarations)
        {
            if (item is not JsonObject declaration) continue;
            var name = (string?)declaration["name"];
            if (string.IsNullOrWhiteSpace(name)) continue;
            var schema = declaration["inputSchema"] as JsonObject ?? new JsonObject { ["type"] = "object" };
            var registered = AgentToolBridge.GetRegisteredToolName(name, usedNames);
            _originalByRegistered[registered] = name;
            using var document = JsonDocument.Parse(schema.ToJsonString());
            var spec = new AgentToolSpec(registered, (string?)declaration["description"] ?? "", document.RootElement.Clone());
            tools.Add(new AgentToolDefinition(spec, CallAsync));
        }
        Console.Error.WriteLine($"coax-agent-host: 能力通道：{tools.Count} 个工具（{_url}）");
        return tools;
    }

    private async Task<AgentToolResult> CallAsync(AgentToolInvocation invocation, CancellationToken ct)
    {
        var name = _originalByRegistered.TryGetValue(invocation.ToolName, out var original) ? original : invocation.ToolName;
        var arguments = ToArguments(invocation.Arguments);
        var reply = await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ++_nextId,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
        }, ct).ConfigureAwait(false);

        if (reply?["error"] is JsonObject error)
        {
            var message = $"能力通道错误（{name}）：{(string?)error["message"]}";
            return new AgentToolResult(false, [new AgentToolResultItem.Text(message)], message);
        }

        var result = reply?["result"] as JsonObject;
        if (result is null) return new AgentToolResult(true, [new AgentToolResultItem.Text("")]);

        var text = new StringBuilder();
        var parts = new List<AgentToolResultItem>();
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
                            parts.Add(new AgentToolResultItem.Text(chunk));
                        }
                        break;
                    case "image":
                        var data = (string?)block["data"];
                        if (string.IsNullOrWhiteSpace(data)) break;
                        try
                        {
                            _ = Convert.FromBase64String(data);
                            parts.Add(new AgentToolResultItem.Image(data, (string?)block["mimeType"] ?? "image/png"));
                        }
                        catch (FormatException)
                        {
                        }
                        break;
                }
            }
        }

        if ((bool?)result["isError"] == true)
        {
            var message = text.Length > 0 ? text.ToString() : $"工具失败：{name}";
            return new AgentToolResult(false, parts.Count > 0 ? parts : [new AgentToolResultItem.Text(message)], message);
        }

        if (parts.Count == 0) return new AgentToolResult(true, [new AgentToolResultItem.Text(text.ToString())]);
        return new AgentToolResult(true, parts);
    }

    private static JsonObject ToArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return new JsonObject();
        return JsonNode.Parse(arguments.GetRawText()) as JsonObject ?? new JsonObject();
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
