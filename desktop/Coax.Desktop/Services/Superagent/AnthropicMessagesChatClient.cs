using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Anthropic Messages 协议（<c>POST {base}/v1/messages</c>）的 <see cref="IChatClient"/> 适配器。
/// <para>
/// 不依赖 <c>Microsoft.Agents.AI.Anthropic</c>：该包在 Coax 的 AOT 口径
/// （<c>TrimMode=full</c> + <c>JsonSerializerIsReflectionEnabledByDefault=false</c>）下带 IL2104/IL3053，
/// 且运行期反射序列化直接被禁用。这里只用 <c>JsonNode</c> / <c>JsonDocument</c> 手工读写请求与响应。
/// </para>
/// <para>异常语义：传输层异常（<see cref="HttpRequestException"/>、取消）原样抛出；协议 / JSON 错误抛 <see cref="InvalidOperationException"/>。</para>
/// </summary>
public sealed class AnthropicMessagesChatClient : IChatClient, IDisposable
{
    internal const string AnthropicVersion = "2023-06-01";
    private const int DefaultMaxTokens = 8192;
    private const int MaxErrorBodyChars = 512;

    private readonly SuperagentModel _model;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ChatClientMetadata _metadata;
    private bool _disposed;

    public AnthropicMessagesChatClient(SuperagentModel model)
        : this(model, CreateHttp(), ownsHttp: true)
    {
    }

    /// <summary>注入外部 <see cref="HttpClient"/>：生命周期仍归调用方，<see cref="Dispose"/> 不会释放它。</summary>
    public AnthropicMessagesChatClient(SuperagentModel model, HttpClient httpClient)
        : this(model, httpClient, ownsHttp: false)
    {
    }

    /// <summary>单元测试用：注入本地替身 handler。</summary>
    public AnthropicMessagesChatClient(SuperagentModel model, HttpMessageHandler handler)
        : this(model, new HttpClient(handler, disposeHandler: false), ownsHttp: true)
    {
    }

    private AnthropicMessagesChatClient(SuperagentModel model, HttpClient httpClient, bool ownsHttp)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttp = ownsHttp;
        _metadata = new ChatClientMetadata("anthropic", TryCreateUri(model.BaseUrl), model.ModelId);
    }

    /// <summary>请求地址：base 已以 <c>/v1</c> 结尾时只补 <c>/messages</c>，避免 <c>/v1/v1</c>。</summary>
    internal static string BuildMessagesUrl(string baseUrl)
    {
        var normalized = SuperagentModelCatalog.NormalizeBaseUrl(baseUrl);
        if (normalized.Length == 0)
            throw new InvalidOperationException("模型的 base URL 无效。");
        return normalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? normalized + "/messages"
            : normalized + "/v1/messages";
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var conversation = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var body = BuildRequestBody(conversation, options);
        var uri = BuildMessagesUrl(_model.BaseUrl);

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        ApplyHeaders(request);

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // 只带状态码、模型显示名与截断正文；请求头里的 key 不进入异常。
            var detail = text.Length <= MaxErrorBodyChars ? text : text[..MaxErrorBodyChars] + "…";
            throw new InvalidOperationException(
                $"Anthropic Messages 请求失败：HTTP {(int)response.StatusCode}（{_model}）：{detail}");
        }

        return ParseResponse(text);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // TODO(Super-agent 第 1 批)：接 Anthropic SSE（message_start / content_block_start / content_block_delta /
        // message_delta），逐块产出 update。当前先把非流式结果折成一个 update，MAF 的 RunStreamingAsync 已可消费。
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        var message = response.Messages.Count > 0
            ? response.Messages[0]
            : new ChatMessage(ChatRole.Assistant, string.Empty);
        yield return new ChatResponseUpdate(message.Role, message.Contents.ToList())
        {
            ResponseId = response.ResponseId,
            MessageId = message.MessageId,
            FinishReason = response.FinishReason,
        };
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null) return null;
        if (serviceType == typeof(IChatClient) || serviceType == typeof(AnthropicMessagesChatClient)) return this;
        if (serviceType == typeof(HttpClient)) return _http;
        if (serviceType == typeof(ChatClientMetadata)) return _metadata;
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttp) _http.Dispose();
    }

    private static HttpClient CreateHttp() => new() { Timeout = TimeSpan.FromMinutes(10) };

    private void ApplyHeaders(HttpRequestMessage request)
    {
        foreach (var (name, value) in _model.ExtraHeaders)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value)) continue;
            // StringContent 已带 content-type，重复添加会让服务端拿到两个值。
            if (string.Equals(name, "content-type", StringComparison.OrdinalIgnoreCase)) continue;
            request.Headers.TryAddWithoutValidation(name, value);
        }

        // Grok 的 extra_headers 里常带 x-api-key：作为兜底，解析出的 api_key 优先。
        if (!string.IsNullOrWhiteSpace(_model.ApiKey))
        {
            request.Headers.Remove("x-api-key");
            request.Headers.TryAddWithoutValidation("x-api-key", _model.ApiKey);
        }

        request.Headers.Remove("anthropic-version");
        request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
    }

    private JsonObject BuildRequestBody(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var maxTokens = options?.MaxOutputTokens is int declared && declared > 0 ? declared : DefaultMaxTokens;
        var body = new JsonObject
        {
            ["model"] = options?.ModelId is { Length: > 0 } modelId ? modelId : _model.ModelId,
            ["max_tokens"] = maxTokens,
        };

        if (BuildSystem(options, messages) is { } system) body["system"] = system;

        var turns = new JsonArray();
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System) continue;
            var blocks = BuildContentBlocks(message);
            if (blocks.Count == 0) continue;
            turns.Add((JsonNode)new JsonObject
            {
                ["role"] = message.Role == ChatRole.Assistant ? "assistant" : "user",
                ["content"] = blocks,
            });
        }
        body["messages"] = turns;

        var tools = BuildTools(options);
        if (tools.Count > 0)
        {
            body["tools"] = tools;
            body["tool_choice"] = new JsonObject { ["type"] = "auto" };
        }

        return body;
    }

    private static string? BuildSystem(ChatOptions? options, IReadOnlyList<ChatMessage> messages)
    {
        if (options?.Instructions is { } instructions && !string.IsNullOrWhiteSpace(instructions))
            return instructions.Trim();

        var parts = new List<string>();
        foreach (var message in messages)
        {
            if (message.Role != ChatRole.System) continue;
            foreach (var content in message.Contents)
            {
                if (content is TextContent text && !string.IsNullOrWhiteSpace(text.Text)) parts.Add(text.Text);
            }
        }
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    private static JsonArray BuildContentBlocks(ChatMessage message)
    {
        var blocks = new JsonArray();
        var assistant = message.Role == ChatRole.Assistant;
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    blocks.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text.Text });
                    break;
                case FunctionCallContent call when assistant:
                    blocks.Add((JsonNode)new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = call.CallId,
                        ["name"] = call.Name,
                        ["input"] = ArgumentsNode(call.Arguments),
                    });
                    break;
                case FunctionResultContent result when !assistant:
                    blocks.Add((JsonNode)new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = result.CallId,
                        ["content"] = ResultText(result.Result),
                    });
                    break;
                // TextReasoningContent / UsageContent / 其它：回写不需要（thinking 的 signature 也没有保留）。
            }
        }
        return blocks;
    }

    private static JsonObject ArgumentsNode(IDictionary<string, object?>? arguments)
    {
        var node = new JsonObject();
        if (arguments is null) return node;
        foreach (var (name, value) in arguments)
        {
            var json = ToJsonNode(value);
            if (json is not null) node[name] = json;
        }
        return node;
    }

    private static JsonNode? ToJsonNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => element.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse(element.GetRawText()),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        float number => JsonValue.Create(number),
        decimal number => JsonValue.Create(number),
        _ => JsonValue.Create(value.ToString()),
    };

    private static string ResultText(object? result) => result switch
    {
        null => "",
        string text => text,
        JsonNode node => node.ToJsonString(),
        JsonElement element => element.ValueKind is JsonValueKind.Undefined ? "" : element.GetRawText(),
        Exception failure => "error: " + failure.Message,
        _ => result.ToString() ?? "",
    };

    private static JsonArray BuildTools(ChatOptions? options)
    {
        var tools = new JsonArray();
        if (options?.Tools is not { } declared) return tools;

        foreach (var tool in declared)
        {
            if (tool is not AIFunction function || string.IsNullOrWhiteSpace(function.Name)) continue;
            var schema = function.JsonSchema;
            var inputSchema = schema.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new JsonObject()
                : JsonNode.Parse(schema.GetRawText());
            var entry = new JsonObject
            {
                ["name"] = function.Name,
                ["input_schema"] = inputSchema,
            };
            if (!string.IsNullOrWhiteSpace(function.Description)) entry["description"] = function.Description;
            tools.Add((JsonNode)entry);
        }
        return tools;
    }

    private static ChatResponse ParseResponse(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Anthropic Messages 响应不是合法 JSON：" + ex.Message, ex);
        }

        using (document)
        {
            var root = document.RootElement;
            var contents = new List<AIContent>();

            if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    switch (GetString(block, "type"))
                    {
                        case "text":
                            contents.Add(new TextContent(GetString(block, "text") ?? ""));
                            break;
                        case "thinking":
                            // Microsoft.Extensions.AI 11.0.1 起提供 TextReasoningContent（AOT 下可正常类型判定）。
                            contents.Add(new TextReasoningContent(GetString(block, "thinking") ?? ""));
                            break;
                        case "tool_use":
                            contents.Add(ParseToolUse(block));
                            break;
                        // redacted_thinking / server_tool_use 等：本轮忽略。
                    }
                }
            }

            UsageDetails? usage = null;
            if (root.TryGetProperty("usage", out var usageJson) && usageJson.ValueKind == JsonValueKind.Object)
            {
                var input = GetLong(usageJson, "input_tokens");
                var output = GetLong(usageJson, "output_tokens");
                usage = new UsageDetails
                {
                    InputTokenCount = input,
                    OutputTokenCount = output,
                    TotalTokenCount = input is not null || output is not null ? (input ?? 0) + (output ?? 0) : null,
                    CachedInputTokenCount = GetLong(usageJson, "cache_read_input_tokens"),
                };
                contents.Add(new UsageContent(usage));
            }

            var message = new ChatMessage(ChatRole.Assistant, contents);
            var response = new ChatResponse(message)
            {
                ResponseId = GetString(root, "id"),
                FinishReason = MapFinishReason(GetString(root, "stop_reason")),
            };
            response.Usage = usage;
            return response;
        }
    }

    private static FunctionCallContent ParseToolUse(JsonElement block)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in input.EnumerateObject()) arguments[property.Name] = property.Value.Clone();
        }
        return new FunctionCallContent(GetString(block, "id") ?? "", GetString(block, "name") ?? "", arguments);
    }

    private static ChatFinishReason? MapFinishReason(string? reason) => reason switch
    {
        "end_turn" => ChatFinishReason.Stop,
        "stop_sequence" => ChatFinishReason.Stop,
        "max_tokens" => ChatFinishReason.Length,
        "tool_use" => ChatFinishReason.ToolCalls,
        "refusal" => ChatFinishReason.ContentFilter,
        _ => null,
    };

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? GetLong(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;

    private static Uri? TryCreateUri(string baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? uri : null;
}
