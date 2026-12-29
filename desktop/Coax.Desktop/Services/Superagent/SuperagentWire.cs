using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super Agent 进程边界的消息编解码（stdio NDJSON，协议版本 <see cref="Protocol"/>）。
/// <para>
/// 桌面进程与 <c>Coax.SuperAgent</c> 都按源码编译本文件：线上格式只有这一处定义，
/// 两端不会各自漂移。编解码全部手写，不依赖反射式 <see cref="JsonSerializer"/>（AOT 下反射序列化被禁用）。
/// </para>
/// <para>
/// 边界选在 <see cref="IChatClient"/>：会话循环、工具执行、记忆与 TODO 监视都留在桌面进程，
/// 子进程只承担「模型请求 → 响应解析」这一段；模型 / 工具 / 流式分片 / 用量的语义与进程内实现一致。
/// </para>
/// </summary>
public static class SuperagentWire
{
    /// <summary>协议版本：桌面与子进程不一致时拒绝连接（明确报错，不静默降级）。</summary>
    /// <summary>
    /// 线上协议版本。2：新增 <c>agent.turn</c> / <c>agent.compact</c>（会话循环与工具面在子进程），
    /// <c>chat.stream</c> / <c>chat.complete</c> 保留给旧桌面。<c>Protocol = 1</c> 的子进程不提供会话循环：
    /// 桌面握手后检查 <c>capabilities</c>，缺 <c>agent.turn</c> 时明确报「子进程版本过旧」，不静默降级。
    /// </summary>
    public const int Protocol = 2;

    // ───────────────────────────── 模型 ─────────────────────────────

    public static JsonObject EncodeModel(SuperagentModel model) => new()
    {
        ["key"] = model.Key,
        ["display"] = model.DisplayName,
        ["modelId"] = model.ModelId,
        ["baseUrl"] = model.BaseUrl,
        ["apiKey"] = model.ApiKey,
        ["apiKeyEnv"] = model.ApiKeyEnv,
        ["contextWindow"] = model.ContextWindow,
        ["maxOutputTokens"] = model.MaxOutputTokens,
        ["efforts"] = Dict(model.ReasoningEfforts),
        ["headers"] = Dict(model.ExtraHeaders),
        ["source"] = model.Source,
    };

    public static SuperagentModel DecodeModel(JsonNode? node)
    {
        var json = node as JsonObject ?? throw new InvalidOperationException("wire: 缺少 model");
        return new SuperagentModel(
            Str(json, "key") ?? "",
            Str(json, "display") ?? "",
            Str(json, "modelId") ?? "",
            Str(json, "baseUrl") ?? "",
            Str(json, "apiKey"),
            Str(json, "apiKeyEnv"),
            Int(json, "contextWindow"),
            Int(json, "maxOutputTokens"),
            ReadDict(json["efforts"]),
            ReadDict(json["headers"]),
            Str(json, "source") ?? SuperagentModel.SourceGrok);
    }

    // ───────────────────────────── 消息 ─────────────────────────────

    public static JsonArray EncodeMessages(IEnumerable<ChatMessage> messages)
    {
        var array = new JsonArray();
        foreach (var message in messages)
        {
            var contents = new JsonArray();
            foreach (var content in message.Contents)
            {
                if (EncodeContent(content) is { } encoded) contents.Add(encoded);
            }
            array.Add((JsonNode)new JsonObject
            {
                ["role"] = message.Role.Value,
                ["author"] = message.AuthorName,
                ["messageId"] = message.MessageId,
                ["contents"] = contents,
            });
        }
        return array;
    }

    public static List<ChatMessage> DecodeMessages(JsonNode? node)
    {
        var list = new List<ChatMessage>();
        if (node is not JsonArray array) return list;
        foreach (var item in array)
        {
            if (item is not JsonObject json) continue;
            var contents = new List<AIContent>();
            if (json["contents"] is JsonArray encoded)
            {
                foreach (var content in encoded)
                {
                    if (DecodeContent(content) is { } decoded) contents.Add(decoded);
                }
            }
            var message = new ChatMessage(DecodeRole(Str(json, "role")), contents);
            if (Str(json, "author") is { Length: > 0 } author) message.AuthorName = author;
            if (Str(json, "messageId") is { Length: > 0 } messageId) message.MessageId = messageId;
            list.Add(message);
        }
        return list;
    }

    // ───────────────────────────── 选项 ─────────────────────────────

    public static JsonObject EncodeOptions(ChatOptions? options)
    {
        var json = new JsonObject();
        if (options is null) return json;
        if (options.Instructions is { Length: > 0 } instructions) json["instructions"] = instructions;
        if (options.Temperature is { } temperature) json["temperature"] = (double)temperature;
        if (options.TopP is { } topP) json["topP"] = (double)topP;
        if (options.TopK is { } topK) json["topK"] = topK;
        if (options.MaxOutputTokens is { } maxOutput) json["maxOutputTokens"] = maxOutput;
        if (options.StopSequences is { Count: > 0 } stops)
        {
            var array = new JsonArray();
            foreach (var stop in stops) array.Add((JsonNode?)JsonValue.Create(stop));
            json["stops"] = array;
        }
        if (options.AllowMultipleToolCalls is { } allowMultiple) json["allowMultiple"] = allowMultiple;
        if (options.Reasoning?.Effort is { } effort) json["effort"] = effort.ToString();
        json["toolMode"] = options.ToolMode switch
        {
            null => null,
            _ when ReferenceEquals(options.ToolMode, ChatToolMode.None) => "none",
            _ when ReferenceEquals(options.ToolMode, ChatToolMode.RequireAny) => "requireAny",
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } => "requireSpecific:" + name,
            _ => "auto",
        };
        if (options.Tools is { Count: > 0 } tools)
        {
            var array = new JsonArray();
            foreach (var tool in tools)
            {
                if (tool is not AIFunctionDeclaration function || string.IsNullOrWhiteSpace(function.Name)) continue;
                var entry = new JsonObject
                {
                    ["name"] = function.Name,
                    ["description"] = function.Description,
                    ["schema"] = SchemaNode(function.JsonSchema),
                };
                array.Add((JsonNode)entry);
            }
            json["tools"] = array;
        }
        return json;
    }

    public static ChatOptions? DecodeOptions(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        var options = new ChatOptions
        {
            Instructions = Str(json, "instructions"),
            Temperature = Float(json, "temperature"),
            TopP = Float(json, "topP"),
            TopK = Int(json, "topK"),
            MaxOutputTokens = Int(json, "maxOutputTokens"),
            AllowMultipleToolCalls = Bool(json, "allowMultiple"),
        };
        if (json["stops"] is JsonArray stops)
        {
            var list = new List<string>();
            foreach (var stop in stops)
            {
                if (stop is not null) list.Add(stop.GetValue<string>());
            }
            options.StopSequences = list;
        }
        if (Str(json, "effort") is { Length: > 0 } effort) options.Reasoning = new ReasoningOptions { Effort = DecodeEffort(effort) };
        var mode = Str(json, "toolMode");
        if (mode is not null)
        {
            options.ToolMode = mode switch
            {
                "none" => ChatToolMode.None,
                "requireAny" => ChatToolMode.RequireAny,
                _ when mode.StartsWith("requireSpecific:", StringComparison.Ordinal) =>
                    ChatToolMode.RequireSpecific(mode["requireSpecific:".Length..]),
                _ => ChatToolMode.Auto,
            };
        }
        if (json["tools"] is JsonArray tools)
        {
            var list = new List<AITool>();
            foreach (var tool in tools)
            {
                if (tool is not JsonObject entry) continue;
                var name = Str(entry, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var schema = entry["schema"] is { } schemaNode
                    ? JsonDocument.Parse(schemaNode.ToJsonString()).RootElement.Clone()
                    : default;
                list.Add(AIFunctionFactory.CreateDeclaration(name, Str(entry, "description"), schema));
            }
            options.Tools = list;
        }
        return options;
    }

    // ───────────────────────────── 响应分片 ─────────────────────────────

    public static JsonObject EncodeUpdate(ChatResponseUpdate update)
    {
        var contents = new JsonArray();
        foreach (var content in update.Contents)
        {
            if (EncodeContent(content) is { } encoded) contents.Add(encoded);
        }
        return new JsonObject
        {
            ["role"] = update.Role?.Value,
            ["messageId"] = update.MessageId,
            ["responseId"] = update.ResponseId,
            ["conversationId"] = update.ConversationId,
            ["modelId"] = update.ModelId,
            ["finish"] = update.FinishReason?.Value,
            ["createdAt"] = update.CreatedAt?.ToString("O"),
            ["contents"] = contents,
        };
    }

    public static ChatResponseUpdate DecodeUpdate(JsonNode? node)
    {
        var json = node as JsonObject ?? throw new InvalidOperationException("wire: 分片不是对象");
        var contents = new List<AIContent>();
        if (json["contents"] is JsonArray encoded)
        {
            foreach (var content in encoded)
            {
                if (DecodeContent(content) is { } decoded) contents.Add(decoded);
            }
        }
        var update = new ChatResponseUpdate(DecodeRole(Str(json, "role")), contents)
        {
            MessageId = Str(json, "messageId"),
            ResponseId = Str(json, "responseId"),
            ConversationId = Str(json, "conversationId"),
            ModelId = Str(json, "modelId"),
            FinishReason = DecodeFinish(Str(json, "finish")),
        };
        if (DateTimeOffset.TryParse(Str(json, "createdAt"), out var created)) update.CreatedAt = created;
        return update;
    }

    public static JsonObject EncodeResponse(ChatResponse response)
    {
        var messages = new JsonArray();
        foreach (var message in response.Messages)
        {
            var contents = new JsonArray();
            foreach (var content in message.Contents)
            {
                if (EncodeContent(content) is { } encoded) contents.Add(encoded);
            }
            messages.Add((JsonNode)new JsonObject
            {
                ["role"] = message.Role.Value,
                ["author"] = message.AuthorName,
                ["messageId"] = message.MessageId,
                ["contents"] = contents,
            });
        }
        var json = new JsonObject
        {
            ["messages"] = messages,
            ["finish"] = response.FinishReason?.Value,
            ["responseId"] = response.ResponseId,
            ["conversationId"] = response.ConversationId,
            ["modelId"] = response.ModelId,
            ["createdAt"] = response.CreatedAt?.ToString("O"),
        };
        if (response.Usage is { } usage) json["usage"] = EncodeUsage(usage);
        return json;
    }

    public static ChatResponse DecodeResponse(JsonNode? node)
    {
        var json = node as JsonObject ?? throw new InvalidOperationException("wire: 响应不是对象");
        var messages = new List<ChatMessage>();
        if (json["messages"] is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not JsonObject message) continue;
                var contents = new List<AIContent>();
                if (message["contents"] is JsonArray encoded)
                {
                    foreach (var content in encoded)
                    {
                        if (DecodeContent(content) is { } decoded) contents.Add(decoded);
                    }
                }
                var chat = new ChatMessage(DecodeRole(Str(message, "role")), contents);
                if (Str(message, "author") is { Length: > 0 } author) chat.AuthorName = author;
                if (Str(message, "messageId") is { Length: > 0 } messageId) chat.MessageId = messageId;
                messages.Add(chat);
            }
        }
        var response = new ChatResponse(messages)
        {
            FinishReason = DecodeFinish(Str(json, "finish")),
            ResponseId = Str(json, "responseId"),
            ConversationId = Str(json, "conversationId"),
            ModelId = Str(json, "modelId"),
            Usage = DecodeUsage(json["usage"]),
        };
        if (DateTimeOffset.TryParse(Str(json, "createdAt"), out var created)) response.CreatedAt = created;
        return response;
    }

    // ───────────────────────────── 身份 ─────────────────────────────

    public static JsonObject EncodeIdentity(SuperagentHeaderSnapshot snapshot) => new()
    {
        ["sessionId"] = snapshot.SessionId,
        ["groupId"] = snapshot.GroupId,
        ["agentId"] = snapshot.AgentId,
        ["turnIndex"] = snapshot.TurnIndex,
    };

    public static SuperagentHeaderSnapshot? DecodeIdentity(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        var session = Str(json, "sessionId");
        var group = Str(json, "groupId");
        var agent = Str(json, "agentId");
        if (session is null || group is null || agent is null) return null;
        return new SuperagentHeaderSnapshot(session, group, agent, Int(json, "turnIndex") ?? 1);
    }

    // ───────────────────────────── 内容块 ─────────────────────────────

    private static JsonNode? EncodeContent(AIContent content) => content switch
    {
        TextContent text => new JsonObject { ["k"] = "text", ["text"] = text.Text },
        TextReasoningContent thinking => new JsonObject { ["k"] = "thinking", ["text"] = thinking.Text },
        DataContent data when data.Data.Length > 0 => new JsonObject
        {
            ["k"] = "image",
            ["media"] = data.MediaType ?? "image/png",
            ["b64"] = Convert.ToBase64String(data.Data.Span),
        },
        UriContent uri => new JsonObject
        {
            ["k"] = "uri",
            ["uri"] = uri.Uri.ToString(),
            ["media"] = uri.MediaType,
        },
        FunctionCallContent call => new JsonObject
        {
            ["k"] = "call",
            ["id"] = call.CallId,
            ["name"] = call.Name,
            ["args"] = ArgumentsNode(call.Arguments),
        },
        FunctionResultContent result => new JsonObject
        {
            ["k"] = "result",
            ["id"] = result.CallId,
            ["ex"] = result.Exception?.Message,
            ["result"] = ResultNode(result.Result),
        },
        UsageContent usage => new JsonObject
        {
            ["k"] = "usage",
            ["usage"] = EncodeUsage(usage.Details),
        },
        _ => null,
    };

    private static AIContent? DecodeContent(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        switch (Str(json, "k"))
        {
            case "text":
                return new TextContent(Str(json, "text") ?? "");
            case "thinking":
                return new TextReasoningContent(Str(json, "text") ?? "");
            case "image":
            {
                var base64 = Str(json, "b64");
                if (string.IsNullOrEmpty(base64)) return null;
                return new DataContent(Convert.FromBase64String(base64), Str(json, "media") ?? "image/png");
            }
            case "uri":
                return Uri.TryCreate(Str(json, "uri"), UriKind.Absolute, out var uri)
                    ? new UriContent(uri, Str(json, "media") ?? "application/octet-stream")
                    : null;
            case "call":
            {
                var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (json["args"] is JsonObject args)
                {
                    foreach (var (name, value) in args)
                    {
                        if (value is null) continue;
                        arguments[name] = JsonDocument.Parse(value.ToJsonString()).RootElement.Clone();
                    }
                }
                return new FunctionCallContent(Str(json, "id") ?? "", Str(json, "name") ?? "", arguments);
            }
            case "result":
            {
                var content = new FunctionResultContent(Str(json, "id") ?? "", DecodeResult(json["result"]));
                if (Str(json, "ex") is { Length: > 0 } error) content.Exception = new InvalidOperationException(error);
                return content;
            }
            case "usage":
                return new UsageContent(DecodeUsage(json["usage"]) ?? new UsageDetails());
            default:
                return null;
        }
    }

    private static JsonNode? ResultNode(object? result) => result switch
    {
        null => null,
        string text => new JsonObject { ["k"] = "text", ["text"] = text },
        JsonNode node => new JsonObject { ["k"] = "json", ["json"] = node.DeepClone() },
        JsonElement element => new JsonObject { ["k"] = "json", ["json"] = JsonNode.Parse(element.GetRawText()) },
        DataContent data when data.Data.Length > 0 => new JsonObject
        {
            ["k"] = "image",
            ["media"] = data.MediaType ?? "image/png",
            ["b64"] = Convert.ToBase64String(data.Data.Span),
        },
        IEnumerable<AIContent> parts => PartsNode(parts),
        _ => new JsonObject { ["k"] = "text", ["text"] = result.ToString() ?? "" },
    };

    /// <summary>工具结果里的 AIContent 序列（read_file 的文本 + 图片）：只保留客户端会回写的两类。</summary>
    private static JsonObject PartsNode(IEnumerable<AIContent> parts)
    {
        var array = new JsonArray();
        foreach (var part in parts)
        {
            if (EncodeContent(part) is { } encoded) array.Add(encoded);
        }
        return new JsonObject { ["k"] = "parts", ["parts"] = array };
    }

    private static object? DecodeResult(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        switch (Str(json, "k"))
        {
            case "text":
                return Str(json, "text");
            case "json":
                return json["json"] is { } value
                    ? JsonDocument.Parse(value.ToJsonString()).RootElement.Clone()
                    : null;
            case "image":
            {
                var base64 = Str(json, "b64");
                if (string.IsNullOrEmpty(base64)) return null;
                return new DataContent(Convert.FromBase64String(base64), Str(json, "media") ?? "image/png");
            }
            case "parts":
            {
                var list = new List<AIContent>();
                if (json["parts"] is JsonArray array)
                {
                    foreach (var part in array)
                    {
                        if (DecodeContent(part) is { } content) list.Add(content);
                    }
                }
                return list;
            }
            default:
                return null;
        }
    }

    // ───────────────────────────── 用量 ─────────────────────────────

    private static JsonObject EncodeUsage(UsageDetails usage)
    {
        var json = new JsonObject
        {
            ["input"] = usage.InputTokenCount,
            ["output"] = usage.OutputTokenCount,
            ["total"] = usage.TotalTokenCount,
            ["reasoning"] = usage.ReasoningTokenCount,
            ["cached"] = usage.CachedInputTokenCount,
        };
        if (usage.AdditionalCounts is { Count: > 0 } additional)
        {
            var counts = new JsonObject();
            foreach (var (name, value) in additional) counts[name] = value;
            json["additional"] = counts;
        }
        return json;
    }

    private static UsageDetails? DecodeUsage(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        var usage = new UsageDetails
        {
            InputTokenCount = Long(json, "input"),
            OutputTokenCount = Long(json, "output"),
            TotalTokenCount = Long(json, "total"),
            ReasoningTokenCount = Long(json, "reasoning"),
            CachedInputTokenCount = Long(json, "cached"),
        };
        if (json["additional"] is JsonObject additional)
        {
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (name, value) in additional)
            {
                if (value is JsonValue count && count.TryGetValue<long>(out var tokens)) counts[name] = tokens;
            }
            if (counts.Count > 0) usage.AdditionalCounts = new AdditionalPropertiesDictionary<long>(counts);
        }
        return usage;
    }

    // ───────────────────────────── 标量 ─────────────────────────────

    private static JsonObject Dict(IReadOnlyDictionary<string, string> source)
    {
        var json = new JsonObject();
        foreach (var (key, value) in source) json[key] = value;
        return json;
    }

    private static Dictionary<string, string> ReadDict(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is not JsonObject json) return map;
        foreach (var (key, value) in json)
        {
            if (value is not null) map[key] = value.GetValue<string>();
        }
        return map;
    }

    private static JsonNode? SchemaNode(JsonElement schema) =>
        schema.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new JsonObject()
            : JsonNode.Parse(schema.GetRawText());

    private static JsonObject ArgumentsNode(IDictionary<string, object?>? arguments)
    {
        var node = new JsonObject();
        if (arguments is null) return node;
        foreach (var (name, value) in arguments)
        {
            if (ValueNode(value) is { } encoded) node[name] = encoded;
        }
        return node;
    }

    private static JsonNode? ValueNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => element.ValueKind == JsonValueKind.Undefined
            ? null
            : JsonNode.Parse(element.GetRawText()),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long big => JsonValue.Create(big),
        double real => JsonValue.Create(real),
        float single => JsonValue.Create((double)single),
        _ => JsonValue.Create(value.ToString()),
    };

    private static ChatRole DecodeRole(string? value) => value switch
    {
        "system" => ChatRole.System,
        "assistant" => ChatRole.Assistant,
        "tool" => ChatRole.Tool,
        _ => ChatRole.User,
    };

    private static ChatFinishReason? DecodeFinish(string? value) => value switch
    {
        null or "" => null,
        "stop" => ChatFinishReason.Stop,
        "length" => ChatFinishReason.Length,
        "toolCalls" => ChatFinishReason.ToolCalls,
        "contentFilter" => ChatFinishReason.ContentFilter,
        _ => new ChatFinishReason(value),
    };

    private static ReasoningEffort DecodeEffort(string value) =>
        Enum.TryParse<ReasoningEffort>(value, ignoreCase: true, out var effort) ? effort : ReasoningEffort.High;

    private static string? Str(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Int(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static long? Long(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static float? Float(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<double>(out var number) ? (float)number : null;

    private static bool? Bool(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
}


