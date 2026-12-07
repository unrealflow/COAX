using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>
/// 工具调用的目标路径提取，口径照抄 ChatACP <c>extension.js</c> 的
/// <c>Lue</c> / <c>r_t</c> / <c>n_t</c> / <c>Que</c>：
/// <c>locations[0]</c>（字符串，或对象里的 <c>path|uri|filePath|file_path</c>）优先，
/// 取不到再看 <c>rawInput</c>（必要时先拆 <c>tool_input</c> / <c>arguments</c> 这层信封）。
/// nx 的 <c>tool-row--action</c>（整行点击开文件 / Diff）只在拿到路径时成立，
/// 拿不到就退回可展开的工具行。
/// </summary>
public static class ToolPath
{
    /// <summary>locations[0] 优先，其次 rawInput 的路径字段；都没有返回 null。</summary>
    public static string? Of(JsonObject? raw) =>
        raw is null ? null : FromLocations(raw["locations"]) ?? FromInput(raw["rawInput"] ?? raw["input"]);

    /// <summary>拆掉工具信封后的入参对象（没有时返回 null）。Grok 结果解析与路径提取共用。</summary>
    public static JsonObject? InputOf(JsonObject? raw)
    {
        if (raw is null) return null;
        return (raw["rawInput"] ?? raw["input"]) is JsonObject input ? Unwrap(input) : null;
    }

    private static string? FromLocations(JsonNode? node)
    {
        if (node is not JsonArray { Count: > 0 } list) return null;
        if (Str(list[0]) is { } text) return text;
        if (list[0] is JsonObject o)
        {
            foreach (var key in new[] { "path", "uri", "filePath", "file_path" })
            {
                if (Str(o[key]) is { } value) return value;
            }
        }
        return null;
    }

    private static string? FromInput(JsonNode? node)
    {
        if (node is not JsonObject raw) return null;
        var input = Unwrap(raw);
        foreach (var key in new[]
                 {
                     "path", "file_path", "filePath", "target_file", "target_directory",
                     "directory", "dir", "uri", "target", "cwd",
                 })
        {
            if (Str(input[key]) is { } value) return value;
        }
        return null;
    }

    /// <summary>
    /// 工具信封拆包（nx <c>Que</c>）：<c>tool_input</c>/<c>toolInput</c> 直接顶掉外壳；
    /// 只有 <c>variant|tool_name|toolName|name</c> 与 <c>arguments|args|input|parameters|params</c>
    /// 同时出现，才认定是信封并取内层。
    /// </summary>
    private static JsonObject Unwrap(JsonObject raw)
    {
        if (raw["tool_input"] is JsonObject snake) return snake;
        if (raw["toolInput"] is JsonObject camel) return camel;

        var hasEnvelopeKeys = raw["arguments"] is JsonObject
                              || raw["args"] is JsonObject
                              || raw["parameters"] is JsonObject
                              || raw["params"] is JsonObject
                              || raw["input"] is JsonObject;
        var looksLikeTool = Str(raw["variant"]) is not null
                            || Str(raw["tool_name"]) is not null
                            || Str(raw["toolName"]) is not null
                            || (Str(raw["name"]) is not null && hasEnvelopeKeys);
        if (!looksLikeTool || !hasEnvelopeKeys) return raw;

        foreach (var key in new[] { "arguments", "args", "input", "parameters", "params" })
        {
            if (raw[key] is JsonObject inner) return inner;
        }
        return raw;
    }

    private static string? Str(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return null;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
