using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
    private readonly Action<string>? _log;
    private readonly SuperagentConversationContext? _context;
    private bool _disposed;

    /// <summary>对标 Grok Build 的客户端标识：桥的直通模式只转发会话 / agent 头，其余仅用于本地诊断。</summary>
    private static readonly string ClientVersion =
        typeof(AnthropicMessagesChatClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static readonly string ClientUserAgent =
        "coax-superagent/" + ClientVersion + " (" +
        (OperatingSystem.IsWindows() ? "windows" : "unix") + "; " +
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() + ")";

    // 每次模型调用的请求指纹：用于判断新回合的首个请求复用了多长的历史前缀。
    // 只保留上一条请求；Super 是单会话串行调用，不需要保存整段历史。
    private readonly object _fingerprintGate = new();
    private List<string>? _previousMessageHashes;
    private string? _previousToolsHash;
    private string? _previousSystemHash;
    private int _requestIndex;

    public AnthropicMessagesChatClient(SuperagentModel model, Action<string>? log = null,
        SuperagentConversationContext? context = null)
        : this(model, CreateHttp(), ownsHttp: true, log, context)
    {
    }

    /// <summary>注入外部 <see cref="HttpClient"/>：生命周期仍归调用方，<see cref="Dispose"/> 不会释放它。</summary>
    public AnthropicMessagesChatClient(SuperagentModel model, HttpClient httpClient, Action<string>? log = null,
        SuperagentConversationContext? context = null)
        : this(model, httpClient, ownsHttp: false, log, context)
    {
    }

    /// <summary>单元测试用：注入本地替身 handler。</summary>
    public AnthropicMessagesChatClient(SuperagentModel model, HttpMessageHandler handler, Action<string>? log = null,
        SuperagentConversationContext? context = null)
        : this(model, new HttpClient(handler, disposeHandler: false), ownsHttp: true, log, context)
    {
    }

    private AnthropicMessagesChatClient(SuperagentModel model, HttpClient httpClient, bool ownsHttp,
        Action<string>? log, SuperagentConversationContext? context)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttp = ownsHttp;
        _log = log;
        _context = context;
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
        var diagnostic = BeginRequest(body);
        var uri = BuildMessagesUrl(_model.BaseUrl);

        var clock = Stopwatch.StartNew();
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        ApplyHeaders(request);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        clock.Stop();

        if (!response.IsSuccessStatusCode)
        {
            CompleteRequest(diagnostic, null, clock.ElapsedMilliseconds, $"HTTP {(int)response.StatusCode}");
            // 状态码 + 脱敏后的截断正文；请求头里的 key 不进入异常。
            throw new InvalidOperationException(
                $"Anthropic Messages 请求失败：HTTP {(int)response.StatusCode}（{_model}）：{RedactBody(text)}");
        }

        var parsed = ParseResponse(text, clock.ElapsedMilliseconds);
        CompleteRequest(diagnostic, parsed.Usage, clock.ElapsedMilliseconds, null);
        return parsed;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var conversation = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var body = BuildRequestBody(conversation, options);
        // 真流式：请求 SSE，逐块把 reasoning / text / tool_use 交给 MAF，未收完前不阻塞首段显示。
        body["stream"] = true;
        var diagnostic = BeginRequest(body);
        var uri = BuildMessagesUrl(_model.BaseUrl);

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("accept", "text/event-stream");
        ApplyHeaders(request);

        var clock = Stopwatch.StartNew();
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errorText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            CompleteRequest(diagnostic, null, clock.ElapsedMilliseconds, $"HTTP {(int)response.StatusCode}");
            throw new InvalidOperationException(
                $"Anthropic Messages 请求失败：HTTP {(int)response.StatusCode}（{_model}）：{RedactBody(errorText)}");
        }

        // 网关忽略 stream=true 直接回整段 JSON：按非流式解析并作为一个 update 交出。
        // 内容仍然可见，不静默降级为空白。
        if (!IsEventStream(response))
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            clock.Stop();
            var fallback = ParseResponse(json, clock.ElapsedMilliseconds);
            CompleteRequest(diagnostic, fallback.Usage, clock.ElapsedMilliseconds, null);
            yield return ToUpdate(fallback);
            yield break;
        }

        string? messageId = null;
        ChatFinishReason? finishReason = null;
        long? inputTokens = null, cacheReadTokens = null, cacheCreationTokens = null, outputTokens = null;
        var toolBlocks = new Dictionary<int, PendingToolBlock>();
        var sawMessageStart = false;
        var stopped = false;

        ChatResponseUpdate NewUpdate(AIContent content, ChatFinishReason? finish = null) => new(
            ChatRole.Assistant, new[] { content })
        {
            ResponseId = messageId,
            MessageId = messageId,
            FinishReason = finish,
        };

        using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            string? data = null;
            while (!stopped)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null || line.Length == 0)
                {
                    if (data is not null)
                    {
                        var payload = data;
                        data = null;
                        if (payload.Trim() == "[DONE]")
                        {
                            if (line is null) break;
                            continue;
                        }
                        using var document = ParseEvent(payload);
                        var root = document.RootElement;
                        switch (GetString(root, "type"))
                        {
                            case "message_start":
                                sawMessageStart = true;
                                if (root.TryGetProperty("message", out var message) &&
                                    message.ValueKind == JsonValueKind.Object)
                                {
                                    messageId = GetString(message, "id") ?? messageId;
                                    if (message.TryGetProperty("usage", out var usage) &&
                                        usage.ValueKind == JsonValueKind.Object)
                                    {
                                        var fields = ReadUsage(usage);
                                        inputTokens = fields.Input ?? inputTokens;
                                        outputTokens = fields.Output ?? outputTokens;
                                        cacheReadTokens = fields.CacheRead ?? cacheReadTokens;
                                        cacheCreationTokens = fields.CacheCreation ?? cacheCreationTokens;
                                    }
                                }
                                break;

                            case "content_block_start":
                                if (root.TryGetProperty("content_block", out var block) &&
                                    block.ValueKind == JsonValueKind.Object)
                                {
                                    var index = GetInt(root, "index") ?? 0;
                                    switch (GetString(block, "type"))
                                    {
                                        case "thinking":
                                            if (GetString(block, "thinking") is { Length: > 0 } initialThinking)
                                                yield return NewUpdate(new TextReasoningContent(initialThinking));
                                            break;
                                        case "text":
                                            if (GetString(block, "text") is { Length: > 0 } initialText)
                                                yield return NewUpdate(new TextContent(initialText));
                                            break;
                                        case "tool_use":
                                            toolBlocks[index] = new PendingToolBlock(
                                                GetString(block, "id") ?? "", GetString(block, "name") ?? "");
                                            break;
                                    }
                                }
                                break;

                            case "content_block_delta":
                                if (root.TryGetProperty("delta", out var delta) &&
                                    delta.ValueKind == JsonValueKind.Object)
                                {
                                    var index = GetInt(root, "index") ?? 0;
                                    switch (GetString(delta, "type") ?? InferDeltaType(delta))
                                    {
                                        case "thinking_delta":
                                            // thinking 字段是 Anthropic 口径；text / reasoning 是网关兼容字段。
                                            var thinking = GetString(delta, "thinking")
                                                           ?? GetString(delta, "text")
                                                           ?? GetString(delta, "reasoning");
                                            if (!string.IsNullOrEmpty(thinking))
                                                yield return NewUpdate(new TextReasoningContent(thinking));
                                            break;
                                        case "text_delta":
                                            if (GetString(delta, "text") is { Length: > 0 } text)
                                                yield return NewUpdate(new TextContent(text));
                                            break;
                                        case "input_json_delta":
                                            if (toolBlocks.TryGetValue(index, out var pending))
                                                pending.Json.Append(GetString(delta, "partial_json") ?? "");
                                            break;
                                    }
                                }
                                break;

                            case "content_block_stop":
                                if (toolBlocks.Remove(GetInt(root, "index") ?? 0, out var completed))
                                    yield return NewUpdate(ParseToolCall(completed));
                                break;

                            case "message_delta":
                                if (root.TryGetProperty("delta", out var stopDelta) &&
                                    stopDelta.ValueKind == JsonValueKind.Object)
                                    finishReason = MapFinishReason(GetString(stopDelta, "stop_reason")) ?? finishReason;
                                if (root.TryGetProperty("usage", out var finalUsage) &&
                                    finalUsage.ValueKind == JsonValueKind.Object)
                                {
                                    // 网关常在 message_delta 才补齐输入 / 缓存：后到的非空值优先。
                                    var fields = ReadUsage(finalUsage);
                                    inputTokens = fields.Input ?? inputTokens;
                                    outputTokens = fields.Output ?? outputTokens;
                                    cacheReadTokens = fields.CacheRead ?? cacheReadTokens;
                                    cacheCreationTokens = fields.CacheCreation ?? cacheCreationTokens;
                                }
                                break;

                            case "ping":
                                break;

                            case "error":
                                throw CreateError(root);

                            case "message_stop":
                                stopped = true;
                                break;

                            case null when root.TryGetProperty("content", out _):
                                // 端点以 SSE 帧回整段 message JSON：按非流式映射，避免空白。
                                yield return ToUpdate(MapResponse(root, clock.ElapsedMilliseconds));
                                stopped = true;
                                break;
                        }
                    }

                    if (line is null) break;
                    continue;
                }

                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var payload = line.Length > 5 ? line[5..].TrimStart() : "";
                    data = data is null ? payload : data + "\n" + payload;
                }
            }
        }

        clock.Stop();

        if (!sawMessageStart && !stopped)
            throw new InvalidOperationException(
                "Anthropic Messages 流式响应未包含 message_start：端点在 stream=true 下没有返回 SSE。");

        UsageDetails? reportedUsage = null;
        if (inputTokens is not null || outputTokens is not null || cacheReadTokens is not null ||
            cacheCreationTokens is not null)
        {
            var input = inputTokens ?? 0;
            var output = outputTokens ?? 0;
            var details = new UsageDetails
            {
                InputTokenCount = inputTokens,
                OutputTokenCount = outputTokens,
                TotalTokenCount = inputTokens is null && outputTokens is null ? null : input + output,
                CachedInputTokenCount = cacheReadTokens,
            };
            details.AdditionalCounts ??= new AdditionalPropertiesDictionary<long>();
            if (cacheCreationTokens is { } creation)
                details.AdditionalCounts["cache_creation_input_tokens"] = creation;
            details.AdditionalCounts["api_duration_ms"] = clock.ElapsedMilliseconds;
            reportedUsage = details;
        }

        CompleteRequest(diagnostic, reportedUsage, clock.ElapsedMilliseconds, null);

        if (reportedUsage is not null)
            yield return NewUpdate(new UsageContent(reportedUsage), finishReason);
        else if (finishReason is not null)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [])
            {
                ResponseId = messageId,
                MessageId = messageId,
                FinishReason = finishReason,
            };
        }
    }

    private static ChatResponseUpdate ToUpdate(ChatResponse response)
    {
        var message = response.Messages.Count > 0
            ? response.Messages[0]
            : new ChatMessage(ChatRole.Assistant, string.Empty);
        return new ChatResponseUpdate(message.Role, message.Contents.ToList())
        {
            ResponseId = response.ResponseId,
            MessageId = message.MessageId,
            FinishReason = response.FinishReason,
        };
    }

    /// <summary>SSE 的 <c>data:</c> 帧；多行 data 在调用方按换行拼接后再解析。</summary>
    private static JsonDocument ParseEvent(string payload)
    {
        try
        {
            return JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Anthropic Messages 流事件不是合法 JSON：" + ex.Message, ex);
        }
    }

    /// <summary>网关可省略 <c>delta.type</c>：按出现的字段还原增量种类。</summary>
    private static string? InferDeltaType(JsonElement delta)
    {
        if (delta.TryGetProperty("thinking", out _)) return "thinking_delta";
        if (delta.TryGetProperty("partial_json", out _)) return "input_json_delta";
        if (delta.TryGetProperty("text", out _)) return "text_delta";
        return null;
    }

    /// <summary>tool_use 的 <c>input_json_delta.partial_json</c> 拼完后转成 MAF 的函数调用。</summary>
    private static FunctionCallContent ParseToolCall(PendingToolBlock pending)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        var json = pending.Json.ToString();
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("tool_use 参数不是 JSON 对象。");
                foreach (var property in root.EnumerateObject())
                    arguments[property.Name] = property.Value.Clone();
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"Anthropic Messages 工具调用参数不是合法 JSON（{pending.Name}）：{ex.Message}", ex);
            }
        }
        return new FunctionCallContent(pending.CallId, pending.Name, arguments);
    }

    private static bool IsEventStream(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        // application/json 说明端点没有按 SSE 应答；其余（text/event-stream、缺失、text/plain）都按 SSE 读。
        return mediaType is null || !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class PendingToolBlock(string callId, string name)
    {
        public string CallId { get; } = callId;
        public string Name { get; } = name;
        public StringBuilder Json { get; } = new();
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
            // Grok Build 的 messages 客户端同时发 Bearer；桥的直通模式忽略它，但保持请求形状一致。
            request.Headers.Remove("Authorization");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _model.ApiKey);
        }

        request.Headers.Remove("anthropic-version");
        request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);

        // 对标 Grok Build 的会话头：桥的 claude-code 直通模式把 x-grok-session-id / agent-id
        // 映射到上游的会话 / agent 标识。Super 没有这些头时，上游只能落到默认会话。
        if (_context is not { } context) return;
        var header = context.Snapshot();
        request.Headers.TryAddWithoutValidation("x-grok-session-id", header.SessionId);
        request.Headers.TryAddWithoutValidation("x-grok-conv-id", header.SessionId);
        request.Headers.TryAddWithoutValidation("x-grok-conv-group-id", header.GroupId);
        request.Headers.TryAddWithoutValidation("x-grok-agent-id", header.AgentId);
        request.Headers.TryAddWithoutValidation("x-grok-turn-idx",
            header.TurnIndex.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("x-grok-req-id", Guid.NewGuid().ToString());
        request.Headers.TryAddWithoutValidation("x-grok-model-override", _model.ModelId);
        request.Headers.TryAddWithoutValidation("x-grok-client-identifier", "coax-superagent");
        request.Headers.TryAddWithoutValidation("x-grok-client-mode", "desktop");
        request.Headers.TryAddWithoutValidation("x-grok-client-version", ClientVersion);
        request.Headers.TryAddWithoutValidation("User-Agent", ClientUserAgent);
    }

    private JsonObject BuildRequestBody(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        if (options?.ResponseFormat is ChatResponseFormat format && format is not ChatResponseFormatText)
            throw new NotSupportedException(
                "Anthropic Messages 适配器不支持结构化 ResponseFormat；需要结构化输出请用工具模式（tool_choice）。");

        // 请求级 max_tokens 优先；其次模型配置的 max_completion_tokens；最后 8192。
        var maxTokens = options?.MaxOutputTokens is int declared && declared > 0
            ? declared
            : _model.MaxOutputTokens ?? DefaultMaxTokens;
        var body = new JsonObject
        {
            ["model"] = options?.ModelId is { Length: > 0 } modelId ? modelId : _model.ModelId,
            ["max_tokens"] = maxTokens,
        };

        // 采样参数与 thinking 是同一个决策：thinking enabled 时服务端拒绝 temperature / top_p / top_k，
        // 所以先定 reasoning，再决定是否写采样参数。
        ApplyThinkingOrSampling(body, options, maxTokens);
        AppendStopSequences(body, options);

        if (BuildSystem(options, messages) is { } system)
        {
            // system 放在数组块里才能挂 cache_control：tools + system 构成请求最前面的稳定前缀。
            // 用 JsonArray(JsonNode[]) 构造：集合初始化器会命中 JsonArray.Add<T>(T)，该重载带
            // RequiresUnreferencedCode / RequiresDynamicCode，AOT 发布（IL2026 / IL3050）会直接失败。
            body["system"] = new JsonArray(new JsonNode[]
            {
                (JsonNode)new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = system,
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                },
            });
        }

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
        MarkCacheBreakpoint(turns);

        // ToolMode.None 时整段省略 tools / tool_choice，避免服务端把工具再暴露给模型。
        if (options?.ToolMode is not NoneChatToolMode)
        {
            var tools = BuildTools(options);
            if (tools.Count > 0)
            {
                body["tools"] = tools;
                // auto 是 Messages 协议的默认值：省略即可，避免兼容端点拒绝显式的 tool_choice。
                if (BuildToolChoice(options?.ToolMode, options?.AllowMultipleToolCalls) is { } toolChoice)
                    body["tool_choice"] = toolChoice;
            }
        }

        return body;
    }

    private static void AppendStopSequences(JsonObject body, ChatOptions? options)
    {
        if (options?.StopSequences is not { Count: > 0 } stops) return;
        var array = new JsonArray();
        foreach (var stop in stops)
        {
            if (!string.IsNullOrEmpty(stop)) array.Add((JsonNode)JsonValue.Create(stop));
        }
        if (array.Count > 0) body["stop_sequences"] = array;
    }

    /// <summary>
    /// <see cref="ReasoningOptions.Effort"/> 与采样参数二选一写进请求体。
    /// <para>
    /// thinking enabled 时 Anthropic 拒绝 <c>temperature</c> / <c>top_p</c> / <c>top_k</c>，
    /// 因此启用 reasoning 就整段省略采样参数；<c>stop_sequences</c> 不受影响，另行追加。
    /// </para>
    /// <para>
    /// Effort 映射：low=2048 / medium=8192 / high=16384；None 明确关闭；
    /// ExtraHigh 的 budget 没有公认档位，不猜、不发，调用方要更高预算请走 provider 专属字段。
    /// <c>budget_tokens</c> 必须小于 <c>max_tokens</c>：超出时下调到 <c>max_tokens - 1</c>，
    /// 预留空间不足（max_tokens ≤ 1）时给出可读错误，绝不下发非法请求。
    /// </para>
    /// </summary>
    private static void ApplyThinkingOrSampling(JsonObject body, ChatOptions? options, int maxTokens)
    {
        var effort = options?.Reasoning?.Effort;
        int? requestedBudget = effort switch
        {
            ReasoningEffort.Low => 2048,
            ReasoningEffort.Medium => 8192,
            ReasoningEffort.High => 16384,
            _ => null,
        };

        if (requestedBudget is { } budget)
        {
            if (maxTokens <= 1)
                throw new InvalidOperationException(
                    $"thinking 需要 max_tokens 至少为 2（当前 {maxTokens}），budget_tokens 无法小于 max_tokens。");

            body["thinking"] = new JsonObject
            {
                ["type"] = "enabled",
                ["budget_tokens"] = Math.Min(budget, maxTokens - 1),
            };
            return;
        }

        if (effort == ReasoningEffort.None)
            body["thinking"] = new JsonObject { ["type"] = "disabled" };

        if (options is null) return;
        if (options.Temperature is { } temperature) body["temperature"] = (double)temperature;
        if (options.TopP is { } topP) body["top_p"] = (double)topP;
        if (options.TopK is { } topK) body["top_k"] = topK;
    }

    /// <summary>
    /// Anthropic Messages 的 prompt cache 以 content block 为断点：在最后一块打 ephemeral，
    /// 下一次调用（回合内工具循环 / 下一回合）可以复用整段前缀。
    /// Grok Build 的 messages 后端同样在 system 与最后一条用户文本上打断点。
    /// </summary>
    private static void MarkCacheBreakpoint(JsonArray turns)
    {
        if (turns.Count == 0 || turns[^1] is not JsonObject lastTurn) return;
        if (lastTurn["content"] is not JsonArray blocks || blocks.Count == 0) return;
        if (blocks[^1] is not JsonObject lastBlock) return;
        lastBlock["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
    }

    // ───────────────────────────── 缓存诊断 ─────────────────────────────

    /// <summary>
    /// 一次请求的结构快照：消息 / 工具 / system 的指纹，以及相对上一条请求的公共前缀。
    /// 新回合首调如果只与上一条请求共享很短的前缀，通常意味着历史被重写、工具集变化或恢复后的
    /// 序列化形态不同；配合 usage 的 cached 字段就能区分「前缀断裂」与「上游缓存过期」。
    /// </summary>
    private sealed record RequestDiagnostic(
        int Index,
        int MessageCount,
        int BlockCount,
        int ToolCount,
        int SystemChars,
        bool ToolsChanged,
        bool SystemChanged,
        int CommonMessages,
        bool HasSystemBreakpoint,
        int BreakpointMessage,
        int BreakpointBlock);

    private RequestDiagnostic BeginRequest(JsonObject body)
    {
        var index = Interlocked.Increment(ref _requestIndex);
        var messages = body["messages"] as JsonArray;
        var hashes = new List<string>(messages?.Count ?? 0);
        var blockCount = 0;
        var breakpointMessage = -1;
        var breakpointBlock = -1;
        if (messages is not null)
        {
            for (var m = 0; m < messages.Count; m++)
            {
                var message = messages[m];
                hashes.Add(HashWithoutMarkers(message));
                if (message is not JsonObject obj || obj["content"] is not JsonArray blocks) continue;
                blockCount += blocks.Count;
                for (var b = 0; b < blocks.Count; b++)
                {
                    if (blocks[b] is JsonObject block && block["cache_control"] is not null)
                    {
                        breakpointMessage = m;
                        breakpointBlock = b;
                    }
                }
            }
        }

        var tools = body["tools"] as JsonArray;
        var toolsHash = tools is null ? null : HashWithoutMarkers(tools);
        var systemHash = body["system"] is null ? null : HashWithoutMarkers(body["system"]);
        var hasSystemBreakpoint = body["system"] is JsonArray systemBlocks && systemBlocks.Any(block =>
            block is JsonObject obj && obj["cache_control"] is not null);

        int commonMessages;
        bool toolsChanged;
        bool systemChanged;
        lock (_fingerprintGate)
        {
            toolsChanged = _previousToolsHash is not null && toolsHash is not null &&
                           !string.Equals(_previousToolsHash, toolsHash, StringComparison.Ordinal);
            systemChanged = _previousSystemHash is not null && systemHash is not null &&
                            !string.Equals(_previousSystemHash, systemHash, StringComparison.Ordinal);
            commonMessages = -1;
            if (_previousMessageHashes is { } previous)
            {
                commonMessages = 0;
                var max = Math.Min(previous.Count, hashes.Count);
                while (commonMessages < max &&
                       string.Equals(previous[commonMessages], hashes[commonMessages], StringComparison.Ordinal))
                    commonMessages++;
            }
            _previousMessageHashes = hashes;
            _previousToolsHash = toolsHash;
            _previousSystemHash = systemHash;
        }

        return new RequestDiagnostic(index, hashes.Count, blockCount, tools?.Count ?? 0,
            CountSystemChars(body), toolsChanged, systemChanged, commonMessages,
            hasSystemBreakpoint, breakpointMessage, breakpointBlock);
    }

    private void CompleteRequest(RequestDiagnostic request, UsageDetails? usage, long elapsedMs, string? error)
    {
        var input = usage?.InputTokenCount;
        var cached = usage?.CachedInputTokenCount;
        long? creation = usage?.AdditionalCounts is { } counts &&
                         counts.TryGetValue("cache_creation_input_tokens", out var created)
            ? created
            : null;
        long? prompt = input is null && cached is null && creation is null
            ? null
            : (input ?? 0) + (cached ?? 0) + (creation ?? 0);
        var hit = prompt is > 0 && cached is not null
            ? ((double)cached.Value / prompt.Value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : "–";

        var breakpoint = request.HasSystemBreakpoint ? "system" : "";
        if (request.BreakpointMessage >= 0)
            breakpoint += (breakpoint.Length > 0 ? "+" : "") +
                          $"msg#{request.BreakpointMessage}/块#{request.BreakpointBlock}";
        if (breakpoint.Length == 0) breakpoint = "无";

        var prefix = request.CommonMessages < 0
            ? "首条请求"
            : $"{request.CommonMessages}/{request.MessageCount}" +
              (request.CommonMessages < request.MessageCount ? $" 分歧=msg#{request.CommonMessages}" : " 分歧=无");

        var line = $"Super agent 模型调用 #{request.Index}：messages={request.MessageCount} " +
                   $"blocks={request.BlockCount} tools={request.ToolCount}" +
                   (request.ToolsChanged ? "(变化)" : "") +
                   $" system={request.SystemChars}字" + (request.SystemChanged ? "(变化)" : "") +
                   $" 断点={breakpoint} 公共前缀={prefix}";
        if (prompt is null)
            line += " | 用量未上报";
        else
            line += $" | prompt={prompt} cached={cached ?? 0} creation={creation ?? 0} 命中={hit}";
        line += $" 用时={elapsedMs}ms";
        if (!string.IsNullOrEmpty(error)) line += $" 失败={error}";

        _log?.Invoke(line);
        SuperagentCacheTrace.Write(line);
    }

    /// <summary>system 文本长度（字符）：用于区分「system 变长」和「工具集变化」。</summary>
    private static int CountSystemChars(JsonObject body)
    {
        if (body["system"] is not JsonArray blocks) return 0;
        var count = 0;
        foreach (var block in blocks)
        {
            if (block is JsonObject obj && obj["text"] is JsonValue value &&
                value.TryGetValue<string>(out var text))
                count += text.Length;
        }
        return count;
    }

    /// <summary>
    /// 指纹排除 <c>cache_control</c>：断点位置每轮都会移动，它是缓存指令而不是内容，
    /// 参与哈希会把正常的前缀复用误报成「分歧」。
    /// </summary>
    private static string HashWithoutMarkers(JsonNode? node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteNode(writer, node);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()))[..8].ToLowerInvariant();
    }

    private static void WriteNode(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var (key, value) in obj)
                {
                    if (string.Equals(key, "cache_control", StringComparison.Ordinal)) continue;
                    writer.WritePropertyName(key);
                    WriteNode(writer, value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array) WriteNode(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValue value:
                if (value.TryGetValue<string>(out var text)) writer.WriteStringValue(text);
                else if (value.TryGetValue<bool>(out var flag)) writer.WriteBooleanValue(flag);
                else if (value.GetValueKind() == JsonValueKind.Number) writer.WriteRawValue(value.ToJsonString());
                else writer.WriteNullValue();
                break;
        }
    }

    /// <summary>
    /// 只有强制模式或并行限制需要下发 <c>tool_choice</c>；<c>auto</c> 是协议默认值，省略以兼容拒绝该字段的端点。
    /// </summary>
    private static JsonObject? BuildToolChoice(ChatToolMode? mode, bool? allowMultipleToolCalls)
    {
        JsonObject? choice = mode switch
        {
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } => new JsonObject
            {
                ["type"] = "tool",
                ["name"] = name,
            },
            RequiredChatToolMode => new JsonObject { ["type"] = "any" },
            _ => null,
        };
        if (allowMultipleToolCalls != false) return choice;
        // disable_parallel_tool_use 只能挂在 tool_choice 里；auto 模式下借此承载并行限制。
        choice ??= new JsonObject { ["type"] = "auto" };
        choice["disable_parallel_tool_use"] = true;
        return choice;
    }

    private static string? BuildSystem(ChatOptions? options, IReadOnlyList<ChatMessage> messages)
    {
        var parts = new List<string>();
        if (options?.Instructions is { } instructions && !string.IsNullOrWhiteSpace(instructions))
            parts.Add(instructions.Trim());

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
                {
                    var block = new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = result.CallId,
                        ["content"] = ResultText(result.Result),
                    };
                    if (result.Exception is not null) block["is_error"] = true;
                    blocks.Add((JsonNode)block);
                    break;
                }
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

    /// <summary>
    /// 把函数实参转成 JSON：JSON 类型深拷贝后直传；字符串 / 数字 / 布尔按标量；其它 <see cref="IEnumerable"/>
    /// 转数组；剩余未知类型退化为字符串（工具参数来自模型，宁可让服务端看到文本也不要抛）。
    /// </summary>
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
        IEnumerable sequence => ToJsonArray(sequence),
        _ => JsonValue.Create(value.ToString()),
    };

    private static JsonArray ToJsonArray(IEnumerable sequence)
    {
        var array = new JsonArray();
        foreach (var item in sequence) array.Add(ToJsonNode(item));
        return array;
    }

    private static string ResultText(object? result) => result switch
    {
        null => "",
        string text => text,
        JsonNode node => node.ToJsonString(),
        // MAF 把函数返回的 string 包成 JsonElement(String)。GetRawText 会带引号并二次转义，
        // 模型看到的是 "\"{\\\"ok\\\":true...\""，既费 token 又难读。
        JsonElement element => element.ValueKind switch
        {
            JsonValueKind.Undefined => "",
            JsonValueKind.String => element.GetString() ?? "",
            _ => element.GetRawText(),
        },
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

    private ChatResponse ParseResponse(string text, long elapsedMs)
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
            // 某些网关/代理会以 HTTP 200 返回错误信封，不能当正常回合读。
            if (IsErrorPayload(root)) throw CreateError(root);
            return MapResponse(root, elapsedMs);
        }
    }

    private static ChatResponse MapResponse(JsonElement root, long elapsedMs)
    {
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
            var fields = ReadUsage(usageJson);
            usage = new UsageDetails
            {
                InputTokenCount = fields.Input,
                OutputTokenCount = fields.Output,
                TotalTokenCount = fields.Input is not null || fields.Output is not null
                    ? (fields.Input ?? 0) + (fields.Output ?? 0)
                    : null,
                CachedInputTokenCount = fields.CacheRead,
            };
            if (fields.CacheCreation is { } cacheCreation)
            {
                usage.AdditionalCounts ??= new AdditionalPropertiesDictionary<long>();
                usage.AdditionalCounts["cache_creation_input_tokens"] = cacheCreation;
            }
            // 输入栏 hover 面板的「API 耗时」：真实请求往返（非估算）。
            usage.AdditionalCounts ??= new AdditionalPropertiesDictionary<long>();
            usage.AdditionalCounts["api_duration_ms"] = elapsedMs;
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

    private static bool IsErrorPayload(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (GetString(root, "type") == "error") return true;
        return root.TryGetProperty("error", out var error) &&
               (error.ValueKind is JsonValueKind.Object or JsonValueKind.String);
    }

    private InvalidOperationException CreateError(JsonElement root)
    {
        var parts = new List<string>();
        if (root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.Object)
            {
                AppendDetail(parts, GetString(error, "type"));
                AppendDetail(parts, GetString(error, "message"));
            }
            else if (error.ValueKind == JsonValueKind.String)
            {
                AppendDetail(parts, error.GetString());
            }
        }
        if (parts.Count == 0)
        {
            AppendDetail(parts, GetString(root, "type"));
            AppendDetail(parts, GetString(root, "message"));
        }

        var detail = parts.Count == 0 ? "未知错误载荷" : string.Join(": ", parts);
        return new InvalidOperationException(Redact("Anthropic Messages 返回错误载荷：" + detail));
    }

    private static void AppendDetail(List<string> parts, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) parts.Add(value.Trim());
    }

    /// <summary>错误正文先脱敏再截断：响应体回显 api key / 认证头时不能带进异常。</summary>
    private string RedactBody(string text)
    {
        var redacted = Redact(text);
        return redacted.Length <= MaxErrorBodyChars ? redacted : redacted[..MaxErrorBodyChars] + "…";
    }

    private string Redact(string text)
    {
        foreach (var secret in KnownSecrets()) text = text.Replace(secret, "<redacted>", StringComparison.Ordinal);
        return text;
    }

    private IEnumerable<string> KnownSecrets()
    {
        var secrets = new List<string>();
        if (!string.IsNullOrWhiteSpace(_model.ApiKey)) secrets.Add(_model.ApiKey);
        foreach (var (name, value) in _model.ExtraHeaders)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (string.Equals(name, "x-api-key", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "authorization", StringComparison.OrdinalIgnoreCase))
                secrets.Add(value);
        }
        return secrets.Distinct(StringComparer.Ordinal).OrderByDescending(secret => secret.Length);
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

    /// <summary>
    /// usage 字段族：Anthropic 原生 snake_case、网关 camelCase 与 OpenAI 兼容别名都走这里。
    /// 缺字段返回 <see langword="null"/>（未上报），显式 0 原样保留。
    /// </summary>
    private static UsageFields ReadUsage(JsonElement usage) => new(
        LongAny(usage, "input_tokens", "inputTokens", "prompt_tokens", "promptTokens"),
        LongAny(usage, "output_tokens", "outputTokens", "completion_tokens", "completionTokens"),
        LongAny(usage, "cache_read_input_tokens", "cacheReadInputTokens", "cache_read_tokens", "cacheReadTokens")
            ?? NestedLong(usage, "prompt_tokens_details", "cached_tokens")
            ?? NestedLong(usage, "input_tokens_details", "cached_tokens"),
        LongAny(usage, "cache_creation_input_tokens", "cacheCreationInputTokens",
            "cache_creation_tokens", "cacheCreationTokens"));

    private static long? LongAny(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (GetLong(element, name) is { } value) return value;
        }
        return null;
    }

    private static long? NestedLong(JsonElement element, string parent, string name)
        => element.TryGetProperty(parent, out var nested) && nested.ValueKind == JsonValueKind.Object
            ? GetLong(nested, name)
            : null;

    private readonly record struct UsageFields(long? Input, long? Output, long? CacheRead, long? CacheCreation);

    private static int? GetInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static Uri? TryCreateUri(string baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? uri : null;
}
