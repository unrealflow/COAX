using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>JsonNode 读取小工具（协议字段大小写与类型都按实测宽容处理）。</summary>
public static class Json
{
    /// <summary>
    /// 显示层序列化选项：不把中文 / 非 ASCII 转成 <c>\uXXXX</c>。
    /// 只用于日志、详情与诊断文本；落盘与协议参数仍用默认编码。
    /// </summary>
    public static readonly JsonSerializerOptions Display = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string? Str(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    public static long? Long(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return l;
            // 进程内构造的 JsonObject 常用 int 装箱；JsonValue.GetValue<long> 不会替它加宽。
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (long)d;
            if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var parsed)) return parsed;
        }
        return null;
    }

    public static int? Int(JsonNode? node)
    {
        var l = Long(node);
        return l is null ? null : (int)l.Value;
    }

    public static bool? Bool(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    public static JsonObject? Obj(JsonNode? node) => node as JsonObject;

    public static JsonArray? Arr(JsonNode? node) => node as JsonArray;

    public static string? StrOf(JsonObject? o, string key) => o is null ? null : Str(o[key]);

    /// <summary>显示层序列化：不把非 ASCII 转义成 <c>\uXXXX</c>（不改落盘与协议参数）。</summary>
    public static string ToDisplayJson(this JsonNode? node) =>
        node is null ? "null" : node.ToJsonString(Display);

    public static int? IntOf(JsonObject? o, string key) => o is null ? null : Int(o[key]);

    public static long? LongOf(JsonObject? o, string key) => o is null ? null : Long(o[key]);

    public static bool? BoolOf(JsonObject? o, string key) => o is null ? null : Bool(o[key]);
}

public sealed record GrokReasoningEffort(string Id, string? Label, string? Description, bool IsDefault);

public sealed record GrokModelInfo(
    string ModelId,
    string? Name,
    string? Description,
    int? TotalContextTokens,
    string? AgentType,
    bool SupportsReasoningEffort,
    string? ReasoningEffort,
    IReadOnlyList<GrokReasoningEffort> Efforts,
    IReadOnlyList<int> ContextWindows)
{
    public static GrokModelInfo Parse(JsonObject o)
    {
        var meta = Json.Obj(o["_meta"]) ?? new JsonObject();

        var efforts = new List<GrokReasoningEffort>();
        if (Json.Arr(meta["reasoningEfforts"]) is { } arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject e) continue;
                efforts.Add(new GrokReasoningEffort(
                    Json.StrOf(e, "id") ?? Json.StrOf(e, "value") ?? "",
                    Json.StrOf(e, "label"),
                    Json.StrOf(e, "description"),
                    Json.BoolOf(e, "default") ?? false));
            }
        }

        var windows = new List<int>();
        if (Json.Arr(meta["contextWindows"]) is { } cw)
        {
            foreach (var item in cw)
            {
                if (Json.Int(item) is { } n) windows.Add(n);
            }
        }

        return new GrokModelInfo(
            Json.StrOf(o, "modelId") ?? "",
            Json.StrOf(o, "name"),
            Json.StrOf(o, "description"),
            Json.IntOf(meta, "totalContextTokens"),
            Json.StrOf(meta, "agentType"),
            Json.BoolOf(meta, "supportsReasoningEffort") ?? false,
            Json.StrOf(meta, "reasoningEffort"),
            efforts,
            windows);
    }

    public static IReadOnlyList<GrokModelInfo> ParseList(JsonNode? node)
    {
        var list = new List<GrokModelInfo>();
        if (Json.Arr(node) is not { } arr) return list;
        foreach (var item in arr)
        {
            if (item is JsonObject o) list.Add(Parse(o));
        }
        return list;
    }
}

public sealed record GrokAuthMethod(string Id, string? Name, string? Description);

/// <summary>ACP <c>authenticate</c> 的结果；<see cref="Ok"/> 为 false 时带错误文本。</summary>
public sealed record GrokAuthResult(bool Ok, string? Error);

public sealed record GrokModelState(string? CurrentModelId, IReadOnlyList<GrokModelInfo> AvailableModels,
    JsonObject Raw)
{
    public static GrokModelState Parse(JsonNode? node)
    {
        var o = Json.Obj(node) ?? new JsonObject();
        return new GrokModelState(
            Json.StrOf(o, "currentModelId"),
            GrokModelInfo.ParseList(o["availableModels"]),
            o);
    }
}

/// <summary>ACP <c>session/new</c> 上报的会话模式（nx `Mh` 的 MODE 下拉数据源）。</summary>
public sealed record GrokSessionMode(string ModeId, string? Name, string? Description);

public sealed record GrokModeState(IReadOnlyList<GrokSessionMode> AvailableModes, string? CurrentModeId)
{
    public static readonly GrokModeState Empty = new([], null);

    public static GrokModeState Parse(JsonNode? node)
    {
        var o = Json.Obj(node);
        if (o is null) return Empty;
        var modes = new List<GrokSessionMode>();
        if (Json.Arr(o["availableModes"]) is { } arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject m) continue;
                var id = Json.StrOf(m, "id") ?? Json.StrOf(m, "modeId") ?? "";
                if (id.Length == 0) continue;
                modes.Add(new GrokSessionMode(id, Json.StrOf(m, "name"), Json.StrOf(m, "description")));
            }
        }
        return new GrokModeState(modes, Json.StrOf(o, "currentModeId"));
    }
}

/// <summary>会话级配置项的一个取值（<c>options[]</c> 可以是对象，也可以是裸字符串）。</summary>
public sealed record GrokConfigOptionValue(string Value, string? Name);

/// <summary>
/// ACP 的会话配置项（nx `Mh` 的 config 下拉数据源）：<c>session/new</c> 的
/// <c>configOptions</c>、<c>session/update:config_option_update</c> 与
/// <c>session/set_config_option</c> 的响应都是这个形状。
/// </summary>
public sealed record GrokConfigOption(
    string Id,
    string? Name,
    string? Category,
    string? Type,
    string? CurrentValue,
    IReadOnlyList<GrokConfigOptionValue> Options)
{
    public static IReadOnlyList<GrokConfigOption> ParseList(JsonNode? node)
    {
        var list = new List<GrokConfigOption>();
        if (Json.Arr(node) is not { } arr) return list;
        foreach (var item in arr)
        {
            if (item is not JsonObject o) continue;
            var values = new List<GrokConfigOptionValue>();
            if (Json.Arr(o["options"]) is { } opts)
            {
                foreach (var opt in opts)
                {
                    if (opt is JsonObject vo)
                    {
                        var value = Json.StrOf(vo, "value") ?? Json.StrOf(vo, "id") ?? "";
                        if (value.Length > 0) values.Add(new GrokConfigOptionValue(value, Json.StrOf(vo, "name")));
                    }
                    else if (Json.Str(opt) is { Length: > 0 } bare)
                    {
                        values.Add(new GrokConfigOptionValue(bare, null));
                    }
                }
            }
            list.Add(new GrokConfigOption(
                Json.StrOf(o, "id") ?? "",
                Json.StrOf(o, "name"),
                Json.StrOf(o, "category"),
                Json.StrOf(o, "type"),
                Json.StrOf(o, "currentValue"),
                values));
        }
        return list;
    }
}

public sealed record GrokInitializeResult(
    int ProtocolVersion,
    JsonObject AgentCapabilities,
    IReadOnlyList<GrokAuthMethod> AuthMethods,
    JsonObject Meta,
    string? AgentVersion,
    string? CurrentWorkingDirectory,
    bool LoadSession,
    bool McpHttp,
    bool McpSse,
    IReadOnlyList<string> SessionCapabilities,
    GrokModelState Models)
{
    public static GrokInitializeResult Parse(JsonObject result)
    {
        var caps = Json.Obj(result["agentCapabilities"]) ?? new JsonObject();
        var meta = Json.Obj(result["_meta"]) ?? new JsonObject();
        var mcpCaps = Json.Obj(caps["mcpCapabilities"]) ?? new JsonObject();
        var modelState = Json.Obj(meta["modelState"]);

        var auth = new List<GrokAuthMethod>();
        if (Json.Arr(result["authMethods"]) is { } authArr)
        {
            foreach (var item in authArr)
            {
                if (item is not JsonObject a) continue;
                auth.Add(new GrokAuthMethod(
                    Json.StrOf(a, "id") ?? "",
                    Json.StrOf(a, "name"),
                    Json.StrOf(a, "description")));
            }
        }

        var sessionCaps = new List<string>();
        if (Json.Obj(caps["sessionCapabilities"]) is { } sc)
        {
            foreach (var kv in sc)
            {
                if (kv.Value is not null) sessionCaps.Add(kv.Key);
            }
        }

        return new GrokInitializeResult(
            Json.IntOf(result, "protocolVersion") ?? 0,
            caps,
            auth,
            meta,
            Json.StrOf(meta, "agentVersion"),
            Json.StrOf(meta, "currentWorkingDirectory"),
            Json.BoolOf(caps, "loadSession") ?? false,
            Json.BoolOf(mcpCaps, "http") ?? false,
            Json.BoolOf(mcpCaps, "sse") ?? false,
            sessionCaps,
            GrokModelState.Parse(modelState));
    }
}

public sealed record GrokSessionCreated(
    string SessionId,
    GrokModelState Models,
    GrokModeState Modes,
    IReadOnlyList<GrokConfigOption> ConfigOptions,
    JsonObject Raw)
{
    public static GrokSessionCreated Parse(JsonObject result)
    {
        // Grok 的 session/load 常省略顶层 sessionId：真值在 _meta.sessionId
        // 或 _meta["x.ai/sessionDetail"].sessionId，三处依次取第一个非空。
        var id = Json.StrOf(result, "sessionId");
        if (string.IsNullOrEmpty(id) && Json.Obj(result["_meta"]) is { } meta)
        {
            id = Json.StrOf(meta, "sessionId");
            if (string.IsNullOrEmpty(id) && Json.Obj(meta["x.ai/sessionDetail"]) is { } detail)
                id = Json.StrOf(detail, "sessionId");
        }
        return new GrokSessionCreated(
            id ?? "",
            GrokModelState.Parse(result["models"]),
            GrokModeState.Parse(result["modes"]),
            GrokConfigOption.ParseList(result["configOptions"]),
            result);
    }
}

public sealed record GrokUsage(
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    long? CachedReadTokens,
    long? ReasoningTokens,
    int? ModelCalls,
    int? NumTurns)
{
    public static GrokUsage? Parse(JsonNode? node)
    {
        if (Json.Obj(node) is not { } o) return null;
        return new GrokUsage(
            Json.IntOf(o, "inputTokens") is var i1 ? i1 : Json.IntOf(o, "input_tokens"),
            Json.IntOf(o, "outputTokens") is var o1 ? o1 : Json.IntOf(o, "output_tokens"),
            Json.IntOf(o, "totalTokens"),
            Json.IntOf(o, "cachedReadTokens") is var c1 ? c1 : Json.IntOf(o, "cache_read_input_tokens"),
            Json.IntOf(o, "reasoningTokens") is var r1 ? r1 : Json.IntOf(o, "reasoning_tokens"),
            Json.IntOf(o, "modelCalls"),
            Json.IntOf(o, "numTurns"));
    }
}

public sealed record GrokPromptResult(
    string? StopReason,
    string? SessionId,
    string? RequestId,
    string? PromptId,
    string? ModelId,
    GrokUsage? Usage,
    JsonObject Raw)
{
    public static GrokPromptResult Parse(JsonObject result)
    {
        var meta = Json.Obj(result["_meta"]) ?? new JsonObject();
        return new GrokPromptResult(
            Json.StrOf(result, "stopReason"),
            Json.StrOf(meta, "sessionId"),
            Json.StrOf(meta, "requestId"),
            Json.StrOf(meta, "promptId"),
            Json.StrOf(meta, "modelId"),
            GrokUsage.Parse(meta["usage"]),
            result);
    }
}

public sealed record GrokPermissionOption(string OptionId, string? Name, string? Kind);

public sealed record GrokPermissionRequest(
    string? SessionId,
    string? ToolCallId,
    JsonObject ToolCall,
    IReadOnlyList<GrokPermissionOption> Options,
    JsonObject Raw)
{
    public static GrokPermissionRequest Parse(JsonObject p)
    {
        var options = new List<GrokPermissionOption>();
        if (Json.Arr(p["options"]) is { } arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject o) continue;
                options.Add(new GrokPermissionOption(
                    Json.StrOf(o, "optionId") ?? "",
                    Json.StrOf(o, "name"),
                    Json.StrOf(o, "kind")));
            }
        }
        var toolCall = Json.Obj(p["toolCall"]) ?? new JsonObject();
        return new GrokPermissionRequest(
            Json.StrOf(p, "sessionId"),
            Json.StrOf(toolCall, "toolCallId") ?? Json.StrOf(p, "toolCallId"),
            toolCall,
            options,
            p);
    }
}

/// <summary><c>_x.ai/billing</c> 的快照（额度、周期、档位）。</summary>
public sealed record GrokBillingSnapshot(JsonObject Raw)
{
    public string? Tier => Json.StrOf(Raw, "tier") ?? Json.StrOf(Raw, "plan");
    public long? UsedPercent => Json.IntOf(Raw, "usedPercent") ?? Json.IntOf(Raw, "used_percent");
}
