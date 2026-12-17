using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// Port of the official bridge's Anthropic -> OpenAI chat -> Kuaishou body path
/// (Old/official_anthropic.py + Old/official_body.py). The fake upstream only ever sees this
/// translated body, so fields the bridge drops cannot influence the simulated cache prefix.
/// </summary>
internal static class FakeAnthropicBridge
{
    internal sealed class BridgeException(string message) : Exception(message);

    private static readonly JsonSerializerOptions CanonicalJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonObject Translate(JsonElement body)
        => NormalizeChat(ToOpenAi(body));

    /// <summary>
    /// 缓存前缀按真实 prompt 的拼装顺序：tools -> system -> messages -> 生成参数。
    /// <c>cache_control</c> 是缓存指令而非内容，剔除后再比对。
    /// </summary>
    public static string Canonicalize(JsonObject upstream)
    {
        var builder = new StringBuilder();
        if (upstream["tools"] is JsonArray tools)
        {
            foreach (var tool in tools)
            {
                if (tool is not null)
                    builder.Append('\u0001').Append(tool.ToJsonString(CanonicalJson));
            }
        }
        if (upstream["messages"] is JsonArray messages)
        {
            foreach (var raw in messages)
            {
                if (raw is not JsonObject message) continue;
                builder.Append('\u0002').Append(GetString(message, "role"));
                builder.Append('\u0003').Append(CanonicalNode(message["content"]));
            }
        }
        foreach (var key in new[] { "thinking", "temperature", "max_tokens", "top_p", "stop" })
        {
            if (upstream[key] is { } value)
                builder.Append('\u0004').Append(value.ToJsonString(CanonicalJson));
        }
        return builder.ToString();
    }

    private static string CanonicalNode(JsonNode? node)
    {
        if (node is null) return "";
        var copy = node.DeepClone();
        StripDirectives(copy);
        return copy.ToJsonString(CanonicalJson);
    }

    private static void StripDirectives(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove("cache_control");
            foreach (var pair in obj.ToArray()) StripDirectives(pair.Value);
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array) StripDirectives(item);
        }
    }

    private static JsonObject ToOpenAi(JsonElement body)
    {
        if (!body.TryGetProperty("messages", out var rawMessages) ||
            rawMessages.ValueKind != JsonValueKind.Array)
            throw new BridgeException("messages is required");
        if (!TryInt(body, "max_tokens", out var cap) || cap <= 0)
            throw new BridgeException("max_tokens must be a positive integer");

        var messages = new JsonArray();

        if (body.TryGetProperty("system", out var system) &&
            system.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            var entry = new JsonObject
            {
                ["role"] = "system",
                ["content"] = TextFromContent(system),
            };
            if (FirstCacheControl(system) is { } marker) entry["cache_control"] = marker.DeepClone();
            messages.Add(entry);
        }

        foreach (var raw in rawMessages.EnumerateArray())
        {
            if (raw.ValueKind != JsonValueKind.Object) continue;
            switch (GetString(raw, "role"))
            {
                case "user":
                    AppendUser(messages, raw);
                    break;
                case "assistant":
                    AppendAssistant(messages, raw);
                    break;
                case "tool":
                    messages.Add(ToolEntry(raw));
                    break;
                default:
                    throw new BridgeException("unsupported Anthropic message role: " + GetString(raw, "role"));
            }
        }

        var openAi = new JsonObject
        {
            ["model"] = body.TryGetProperty("model", out var model) ? NodeOf(model) : null,
            ["messages"] = messages,
            ["max_tokens"] = cap,
        };

        foreach (var key in new[] { "temperature", "top_p", "top_k" })
        {
            if (body.TryGetProperty(key, out var value) && IsNumber(value))
                openAi[key] = NodeOf(value);
        }
        if (body.TryGetProperty("stop_sequences", out var stops) &&
            stops.ValueKind == JsonValueKind.Array && stops.GetArrayLength() > 0)
            openAi["stop"] = NodeOf(stops);

        if (body.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.Object)
        {
            var kind = (GetString(thinking, "type") ?? "").Trim().ToLowerInvariant();
            switch (kind)
            {
                case "disabled" or "none" or "off" or "false" or "0":
                    openAi["thinking"] = new JsonObject { ["type"] = "disabled" };
                    break;
                case "adaptive":
                    openAi["thinking"] = new JsonObject { ["type"] = "adaptive" };
                    break;
                case "enabled":
                    TryInt(thinking, "budget_tokens", out var budget);
                    if (budget <= 0) throw new BridgeException("enabled thinking requires a positive budget_tokens");
                    if (budget >= cap) throw new BridgeException("thinking budget_tokens must be less than max_tokens");
                    openAi["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget };
                    break;
                default:
                    throw new BridgeException("unsupported thinking type: " + kind);
            }
        }

        if (body.TryGetProperty("output_config", out var outputConfig) &&
            outputConfig.ValueKind == JsonValueKind.Object)
        {
            if (outputConfig.TryGetProperty("format", out var format) &&
                format.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                throw new BridgeException("structured output_config.format is not supported by this chat profile");
            if (outputConfig.TryGetProperty("effort", out var effort) &&
                effort.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                openAi["reasoning_effort"] = NodeOf(effort);
        }
        if (body.TryGetProperty("response_format", out var responseFormat))
            openAi["response_format"] = NodeOf(responseFormat);

        if (body.TryGetProperty("tools", out var rawTools) &&
            rawTools.ValueKind == JsonValueKind.Array && rawTools.GetArrayLength() > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in rawTools.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object) continue;
                var name = GetString(tool, "name");
                if (string.IsNullOrEmpty(name)) continue;
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = name,
                        ["description"] = tool.TryGetProperty("description", out var description)
                            ? NodeOf(description)
                            : null,
                        ["parameters"] = tool.TryGetProperty("input_schema", out var schema)
                            ? NodeOf(schema)
                            : null,
                    },
                });
            }
            if (tools.Count > 0) openAi["tools"] = tools;
        }

        if (body.TryGetProperty("tool_choice", out var choice))
        {
            if (choice.ValueKind == JsonValueKind.String)
            {
                var value = choice.GetString();
                openAi["tool_choice"] = value switch
                {
                    "any" => "required",
                    "auto" or "none" or "required" => value,
                    _ => throw new BridgeException("unsupported tool_choice"),
                };
            }
            else if (choice.ValueKind == JsonValueKind.Object)
            {
                var kind = GetString(choice, "type");
                if (kind == "any") openAi["tool_choice"] = "required";
                else if (kind == "tool" && GetString(choice, "name") is { Length: > 0 } toolName)
                    openAi["tool_choice"] = new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = toolName },
                    };
                else if (kind is "auto" or "none") openAi["tool_choice"] = kind;
                else throw new BridgeException("unsupported tool_choice");
            }
            else if (choice.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                throw new BridgeException("unsupported tool_choice");
            }
        }
        if (openAi["tool_choice"] is JsonValue forced &&
            forced.TryGetValue<string>(out var forcedValue) &&
            forcedValue is not ("auto" or "none"))
            throw new BridgeException("forced tool_choice is not supported by this chat profile");
        if (openAi["tool_choice"] is JsonObject forcedObject &&
            GetString(forcedObject, "type") is not ("auto" or "none"))
            throw new BridgeException("forced tool_choice is not supported by this chat profile");
        if (openAi["response_format"] is JsonObject structured &&
            !(structured.Count == 1 && GetString(structured, "type") == "text"))
            throw new BridgeException("structured response_format is not supported by this chat profile");

        return openAi;
    }

    private static void AppendUser(JsonArray output, JsonElement raw)
    {
        var parts = new JsonArray();

        void Flush()
        {
            if (parts.Count == 0) return;
            var entry = new JsonObject { ["role"] = "user", ["content"] = parts.DeepClone() };
            if (FirstCacheControl(parts) is { } marker) entry["cache_control"] = marker.DeepClone();
            output.Add(entry);
            parts.Clear();
        }

        if (!raw.TryGetProperty("content", out var content))
        {
            output.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "" }),
            });
            return;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            parts.Add(new JsonObject { ["type"] = "text", ["text"] = content.GetString() ?? "" });
            Flush();
            return;
        }
        if (content.ValueKind != JsonValueKind.Array)
        {
            Flush();
            return;
        }

        var blocks = 0;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            blocks++;
            switch (GetString(block, "type"))
            {
                case "tool_result":
                    Flush();
                    var toolId = GetString(block, "tool_use_id");
                    if (string.IsNullOrEmpty(toolId))
                        throw new BridgeException("tool_result requires tool_use_id");
                    var entry = new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = toolId,
                        ["content"] = UserParts(block.TryGetProperty("content", out var result) ? result : default),
                    };
                    if (block.TryGetProperty("is_error", out var isError))
                    {
                        if (isError.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new BridgeException("tool_result is_error must be boolean");
                        entry["is_error"] = isError.GetBoolean();
                    }
                    if (block.TryGetProperty("cache_control", out var cache) && cache.ValueKind == JsonValueKind.Object)
                        entry["cache_control"] = NodeOf(cache);
                    output.Add(entry);
                    break;
                case "text" or "image":
                    var partKind = GetString(block, "type");
                    var part = partKind == "text"
                        ? new JsonObject { ["type"] = "text", ["text"] = GetString(block, "text") ?? "" }
                        : new JsonObject
                        {
                            ["type"] = "image",
                            ["image"] = ImageUrl(block.TryGetProperty("source", out var source) ? source : default),
                        };
                    if (block.TryGetProperty("cache_control", out var partCache) &&
                        partCache.ValueKind == JsonValueKind.Object)
                        part["cache_control"] = JsonNode.Parse(partCache.GetRawText());
                    parts.Add(part);
                    break;
            }
        }
        Flush();
        if (blocks == 0)
            output.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "" }),
            });
    }

    private static void AppendAssistant(JsonArray output, JsonElement raw)
    {
        var texts = new JsonArray();
        var tools = new JsonArray();
        if (raw.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Object) continue;
                    switch (GetString(block, "type"))
                    {
                        case "text":
                            texts.Add(new JsonObject { ["type"] = "text", ["text"] = GetString(block, "text") ?? "" });
                            break;
                        case "thinking" or "redacted_thinking":
                            texts.Add(new JsonObject
                            {
                                ["type"] = "reasoning",
                                ["reasoning"] = GetString(block, "thinking") ?? "",
                            });
                            break;
                        case "tool_use":
                            var input = block.TryGetProperty("input", out var value) ? value : default;
                            tools.Add(new JsonObject
                            {
                                ["id"] = GetString(block, "id") ?? "",
                                ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = GetString(block, "name") ?? "",
                                    ["arguments"] = input.ValueKind == JsonValueKind.String
                                        ? input.GetString()
                                        : input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                                            ? "null"
                                            : input.GetRawText(),
                                },
                            });
                            break;
                    }
                }
            }
            else if (content.ValueKind == JsonValueKind.String)
            {
                texts.Add(new JsonObject { ["type"] = "text", ["text"] = content.GetString() ?? "" });
            }
        }

        var message = new JsonObject { ["role"] = "assistant", ["content"] = texts };
        if (tools.Count > 0) message["tool_calls"] = tools;
        output.Add(message);
    }

    private static JsonObject ToolEntry(JsonElement raw) => new()
    {
        ["role"] = "tool",
        ["tool_call_id"] = GetString(raw, "tool_use_id") ?? "",
        ["content"] = raw.TryGetProperty("content", out var content) ? UserParts(content) : new JsonArray(),
    };

    private static JsonObject NormalizeChat(JsonObject openAi)
    {
        var messages = openAi["messages"] as JsonArray ?? new JsonArray();
        var internalMessages = ToInternal(messages);
        InjectCancelledTools(internalMessages);

        var output = new JsonObject
        {
            ["stream"] = true,
            ["model"] = openAi["model"]?.DeepClone(),
            ["messages"] = ToKuaishou(internalMessages),
            ["mode"] = "agent",
            ["sessionId"] = "cli-default-session-id",
            ["chatId"] = "cli-default-chat-id",
            ["round"] = 0,
        };

        if (openAi["tools"] is JsonArray tools)
        {
            var converted = ToKuaishouTools(tools);
            if (converted is not null) output["tools"] = converted;
        }
        if (openAi["tool_choice"] is JsonValue choice && choice.TryGetValue<string>(out var choiceText) &&
            choiceText == "none")
            output.Remove("tools");

        output["thinking"] = openAi["thinking"] is JsonObject thinking
            ? thinking.DeepClone()
            : new JsonObject { ["type"] = "enabled", ["budget_tokens"] = 10000 };

        if (openAi["temperature"] is JsonValue temperature && IsNumber(temperature))
            output["temperature"] = temperature.DeepClone();
        else
            output["temperature"] = 1;

        if (openAi["max_tokens"] is JsonValue maxTokens) output["max_tokens"] = maxTokens.DeepClone();
        if (openAi["top_p"] is JsonValue topP && IsNumber(topP)) output["top_p"] = topP.DeepClone();
        if (openAi["stop"] is JsonArray stop && stop.Count > 0) output["stop"] = stop.DeepClone();
        return output;
    }

    private static JsonArray ToInternal(JsonArray messages)
    {
        var output = new JsonArray();
        foreach (var raw in messages)
        {
            if (raw is not JsonObject message) continue;
            var role = GetString(message, "role");
            JsonObject entry;
            switch (role)
            {
                case "system" or "developer":
                    entry = new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = TextParts(message["content"]),
                    };
                    break;
                case "user":
                    entry = new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = TextParts(message["content"]),
                    };
                    break;
                case "assistant":
                    var content = TextParts(message["content"]);
                    if (message["tool_calls"] is JsonArray calls)
                    {
                        foreach (var call in calls)
                        {
                            if (call is not JsonObject callObject) continue;
                            var function = callObject["function"] as JsonObject;
                            content.Add(new JsonObject
                            {
                                ["type"] = "tool",
                                ["toolId"] = GetString(callObject, "id") ?? "",
                                ["name"] = function is null ? "" : GetString(function, "name") ?? "",
                                ["arguments"] = function?["arguments"]?.DeepClone(),
                            });
                        }
                    }
                    if (message["reasoning_content"] is JsonValue reasoning &&
                        reasoning.TryGetValue<string>(out var reasoningText) &&
                        !string.IsNullOrEmpty(reasoningText))
                        content.Add(new JsonObject { ["type"] = "reasoning", ["reasoning"] = reasoningText });
                    entry = new JsonObject { ["role"] = "assistant", ["content"] = content };
                    break;
                case "tool" or "function":
                    var toolContent = TextParts(message["content"]);
                    if (message["is_error"] is JsonValue isError &&
                        isError.TryGetValue<bool>(out var failed) && failed)
                        toolContent.Insert(0, new JsonObject { ["type"] = "text", ["text"] = "[Tool error] " });
                    entry = new JsonObject
                    {
                        ["role"] = "tool",
                        ["toolId"] = GetString(message, "tool_call_id") ?? GetString(message, "toolId") ?? "",
                        ["content"] = toolContent,
                    };
                    break;
                default:
                    throw new BridgeException("unsupported message role: " + role);
            }
            var marker = CacheMarker(message);
            if (marker is not null) entry["cache_control"] = marker.DeepClone();
            output.Add(entry);
        }
        return output;
    }

    private static void InjectCancelledTools(JsonArray messages)
    {
        var answered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message is JsonObject { } obj && GetString(obj, "role") == "tool")
                answered.Add(GetString(obj, "toolId") ?? "");
        }

        var rebuilt = new List<JsonNode?>();
        foreach (var message in messages.ToArray())
        {
            rebuilt.Add(message?.DeepClone());
            if (message is not JsonObject assistant || GetString(assistant, "role") != "assistant") continue;
            if (assistant["content"] is not JsonArray content) continue;
            foreach (var part in content)
            {
                if (part is not JsonObject { } block || GetString(block, "type") != "tool") continue;
                var toolId = GetString(block, "toolId");
                if (string.IsNullOrEmpty(toolId) || answered.Contains(toolId)) continue;
                rebuilt.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["toolId"] = toolId,
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = "Tool call was cancelled",
                    }),
                });
            }
        }
        messages.Clear();
        foreach (var message in rebuilt) messages.Add(message);
    }

    private static JsonArray ToKuaishou(JsonArray messages)
    {
        var output = new JsonArray();
        foreach (var raw in messages)
        {
            if (raw is not JsonObject message) continue;
            switch (GetString(message, "role"))
            {
                case "system":
                    var system = new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = string.Concat(
                            (message["content"] as JsonArray ?? [])
                            .OfType<JsonObject>()
                            .Select(part => GetString(part, "text") ?? "")),
                    };
                    if (message["cache_control"] is JsonObject systemCache)
                        system["cache_control"] = systemCache.DeepClone();
                    output.Add(system);
                    break;
                case "user":
                    var userContent = new JsonArray();
                    foreach (var part in (message["content"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        userContent.Add(GetString(part, "type") == "image"
                            ? new JsonObject
                            {
                                ["type"] = "image",
                                ["source"] = new JsonObject
                                {
                                    ["type"] = "url",
                                    ["url"] = GetString(part, "image") ?? "",
                                },
                            }
                            : new JsonObject { ["type"] = "text", ["text"] = GetString(part, "text") ?? "" });
                    }
                    output.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["name"] = null,
                        ["content"] = userContent,
                        ["tool_calls"] = new JsonArray(),
                        ["files"] = null,
                        ["tool_call_id"] = null,
                        ["cache_control"] = message["cache_control"]?.DeepClone(),
                    });
                    break;
                case "assistant":
                    var text = new JsonArray();
                    var calls = new JsonArray();
                    JsonNode? assistantCache = null;
                    string? reasoning = null;
                    foreach (var part in (message["content"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        switch (GetString(part, "type"))
                        {
                            case "tool":
                                calls.Add(new JsonObject
                                {
                                    ["id"] = GetString(part, "toolId"),
                                    ["type"] = "function",
                                    ["function"] = new JsonObject
                                    {
                                        ["name"] = GetString(part, "name"),
                                        ["arguments"] = part["arguments"]?.DeepClone(),
                                    },
                                });
                                break;
                            case "reasoning":
                                reasoning = GetString(part, "reasoning");
                                break;
                            default:
                                text.Add(new JsonObject { ["type"] = "text", ["text"] = GetString(part, "text") ?? "" });
                                break;
                        }
                    }
                    var assistant = new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = text,
                        ["tool_calls"] = calls,
                    };
                    if (assistantCache is not null) assistant["cache_control"] = assistantCache;
                    if (!string.IsNullOrEmpty(reasoning)) assistant["reasoning_content"] = reasoning;
                    output.Add(assistant);
                    break;
                case "tool":
                    var toolText = new JsonArray();
                    foreach (var part in (message["content"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        if (GetString(part, "type") == "image") continue;
                        toolText.Add(new JsonObject { ["type"] = "text", ["text"] = GetString(part, "text") ?? "" });
                    }
                    if (toolText.Count == 0)
                        toolText.Add(new JsonObject { ["type"] = "text", ["text"] = "[Tool returned empty result]" });
                    var tool = new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = GetString(message, "toolId"),
                        ["content"] = toolText,
                    };
                    if (message["cache_control"] is JsonObject toolCache)
                        tool["cache_control"] = toolCache.DeepClone();
                    output.Add(tool);
                    break;
            }
        }
        return output;
    }

    private static JsonArray? ToKuaishouTools(JsonArray tools)
    {
        var output = new JsonArray();
        foreach (var raw in tools)
        {
            if (raw is not JsonObject tool) continue;
            var function = tool["function"] as JsonObject;
            if (function is null && GetString(tool, "type") is null or "function" or "custom")
                function = tool;
            var name = function is null ? null : GetString(function, "name");
            if (string.IsNullOrEmpty(name)) continue;
            output.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["description"] = function!["description"]?.DeepClone(),
                    ["parameters"] = function["parameters"]?.DeepClone() ?? function["input_schema"]?.DeepClone(),
                },
            });
        }
        return output.Count > 0 ? output : null;
    }

    private static JsonArray TextParts(JsonNode? content)
    {
        if (content is JsonValue value && value.TryGetValue<string>(out var text))
            return [new JsonObject { ["type"] = "text", ["text"] = text }];
        var parts = new JsonArray();
        if (content is not JsonArray array) return parts;
        foreach (var item in array.OfType<JsonObject>())
        {
            var kind = GetString(item, "type") ?? "text";
            if (kind is "image" or "image_url")
            {
                var url = kind == "image"
                    ? GetString(item, "image") ?? ""
                    : item["image_url"] is JsonObject imageUrl
                        ? GetString(imageUrl, "url") ?? ""
                        : item["image_url"] is JsonValue imageValue && imageValue.TryGetValue<string>(out var direct)
                            ? direct
                            : "";
                parts.Add(new JsonObject { ["type"] = "image", ["image"] = url });
            }
            else if (kind == "reasoning")
            {
                parts.Add(item.DeepClone());
            }
            else
            {
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = GetString(item, "text") ?? "" });
            }
        }
        return parts;
    }

    private static JsonArray UserParts(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return [new JsonObject { ["type"] = "text", ["text"] = content.GetString() ?? "" }];
        var parts = new JsonArray();
        if (content.ValueKind != JsonValueKind.Array) return parts;
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            switch (GetString(item, "type"))
            {
                case "text":
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = GetString(item, "text") ?? "" });
                    break;
                case "image":
                    var source = item.TryGetProperty("source", out var sourceNode) ? sourceNode : default;
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["image"] = ImageUrl(source),
                    });
                    break;
            }
        }
        return parts;
    }

    private static string ImageUrl(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object) return "";
        if (GetString(source, "type") == "base64")
        {
            var media = GetString(source, "media_type");
            var data = GetString(source, "data");
            if (!string.IsNullOrEmpty(media) && !string.IsNullOrEmpty(data))
                return $"data:{media};base64,{data}";
        }
        return GetString(source, "url") ?? "";
    }

    private static string TextFromContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array) return content.ToString();
        return string.Concat(content.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object && GetString(item, "type") == "text")
            .Select(item => GetString(item, "text") ?? ""));
    }

    private static JsonNode? FirstCacheControl(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("cache_control", out var marker) &&
                marker.ValueKind == JsonValueKind.Object)
                return JsonNode.Parse(marker.GetRawText());
        }
        return null;
    }

    private static JsonNode? FirstCacheControl(JsonArray content)
    {
        foreach (var item in content.OfType<JsonObject>())
        {
            if (item["cache_control"] is JsonObject marker) return marker.DeepClone();
        }
        return null;
    }

    private static JsonNode? CacheMarker(JsonObject message)
    {
        if (message["cache_control"] is JsonObject marker) return marker;
        if (message["content"] is JsonArray content)
        {
            foreach (var item in content.OfType<JsonObject>())
            {
                if (item["cache_control"] is JsonObject blockMarker) return blockMarker;
            }
        }
        return null;
    }

    private static string? GetString(JsonNode? node, string name)
        => node is JsonObject obj && obj[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonNode? NodeOf(JsonElement element) => JsonNode.Parse(element.GetRawText());

    private static bool TryInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out var node) &&
               node.ValueKind == JsonValueKind.Number &&
               node.TryGetInt32(out value);
    }

    private static bool IsNumber(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number;

    private static bool IsNumber(JsonNode value) =>
        value is JsonValue json && json.GetValueKind() == JsonValueKind.Number;
}
