using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Superagent;

/// <summary>回合里的一张图（内存字节）：只存在于请求 / 事件构造路径。</summary>
public sealed record SuperagentBlob(byte[] Data, string MimeType, int Width, int Height);

/// <summary>历史回合里的一次工具调用（压缩输入与摘要需要工具名与输出）。</summary>
public sealed record SuperagentContextTool(string Name, string Output);

/// <summary>
/// 交给子进程的一段历史回合：桌面只负责把它从归档投影出来，模型上下文的拼装、
/// 摘要边界与增量判定都在子进程里完成。
/// </summary>
public sealed record SuperagentContextTurn(
    string Prompt,
    string Reply,
    IReadOnlyList<SuperagentBlob> Images,
    IReadOnlyList<SuperagentContextTool> Tools);

/// <summary>
/// <c>agent.turn</c> 请求体（协议 2）：会话循环在 <c>Coax.SuperAgent</c> 里跑，
/// 桌面只提供「会话历史 + 本轮输入 + 能力通道坐标」，不再组装 MAF agent / 工具。
/// </summary>
public sealed record SuperagentTurnRequest(
    string TurnId,
    SuperagentModel Model,
    string? ModelKey,
    SuperagentHeaderSnapshot? Identity,
    bool ConversationReset,
    string System,
    string? Summary,
    IReadOnlyList<SuperagentContextTurn> Turns,
    string? Environment,
    string Prompt,
    IReadOnlyList<SuperagentBlob> Images,
    string? AgentSessionJson,
    string? EffortId,
    int? MaxOutputTokens,
    string? CapabilityUrl,
    string? CapabilityToken);

/// <summary><c>agent.compact</c> 请求体：待压缩回合与预算；摘要调用同样在子进程里完成。</summary>
public sealed record SuperagentCompactRequest(
    SuperagentModel Model,
    string? ModelKey,
    SuperagentHeaderSnapshot? Identity,
    IReadOnlyList<SuperagentContextTurn> Turns,
    string? PreviousSummary,
    int KeepTurns,
    int Budget,
    bool Manual);

/// <summary>
/// 一次模型调用的用量（一个用户回合里可能多次：工具循环会连续请求）。
/// 只上报原始计数；成本 / 上下文口径与会话累计的投影留在桌面（显示层）。
/// </summary>
public sealed record SuperagentCallUsage(
    string Model,
    long Input,
    long Output,
    long Prompt,
    long? Cached,
    long? CacheCreation,
    long ApiMs);

/// <summary>
/// 会话循环的线上格式（协议 2）。两端同源编译，字段名只在 encode / decode 一对里出现，
/// 新增字段一律带默认值，旧端读到缺字段按默认处理。
/// </summary>
public static class SuperagentTurnWire
{
    public static JsonObject EncodeRequest(SuperagentTurnRequest request)
    {
        var json = new JsonObject
        {
            ["turn"] = request.TurnId,
            ["model"] = SuperagentWire.EncodeModel(request.Model),
            ["modelKey"] = request.ModelKey,
            ["reset"] = request.ConversationReset,
            ["system"] = request.System,
            ["summary"] = request.Summary,
            ["environment"] = request.Environment,
            ["prompt"] = request.Prompt,
            ["agentSession"] = request.AgentSessionJson,
            ["effort"] = request.EffortId,
            ["maxOutputTokens"] = request.MaxOutputTokens,
            ["capabilityUrl"] = request.CapabilityUrl,
            ["capabilityToken"] = request.CapabilityToken,
            ["turns"] = EncodeTurns(request.Turns),
            ["images"] = EncodeBlobs(request.Images),
        };
        if (request.Identity is { } identity) json["identity"] = SuperagentWire.EncodeIdentity(identity);
        return json;
    }

    public static SuperagentTurnRequest DecodeRequest(JsonObject json) => new(
        Str(json, "turn") ?? "",
        SuperagentWire.DecodeModel(json["model"]),
        Str(json, "modelKey"),
        json["identity"] is { } identity ? SuperagentWire.DecodeIdentity(identity) : null,
        Bool(json, "reset"),
        Str(json, "system") ?? "",
        Str(json, "summary"),
        DecodeTurns(json["turns"]),
        Str(json, "environment"),
        Str(json, "prompt") ?? "",
        DecodeBlobs(json["images"]),
        Str(json, "agentSession"),
        Str(json, "effort"),
        Int(json, "maxOutputTokens"),
        Str(json, "capabilityUrl"),
        Str(json, "capabilityToken"));

    public static JsonObject EncodeCompact(SuperagentCompactRequest request)
    {
        var json = new JsonObject
        {
            ["model"] = SuperagentWire.EncodeModel(request.Model),
            ["modelKey"] = request.ModelKey,
            ["previousSummary"] = request.PreviousSummary,
            ["keepTurns"] = request.KeepTurns,
            ["budget"] = request.Budget,
            ["manual"] = request.Manual,
            ["turns"] = EncodeTurns(request.Turns),
        };
        if (request.Identity is { } identity) json["identity"] = SuperagentWire.EncodeIdentity(identity);
        return json;
    }

    public static SuperagentCompactRequest DecodeCompact(JsonObject json) => new(
        SuperagentWire.DecodeModel(json["model"]),
        Str(json, "modelKey"),
        json["identity"] is { } identity ? SuperagentWire.DecodeIdentity(identity) : null,
        DecodeTurns(json["turns"]),
        Str(json, "previousSummary"),
        Int(json, "keepTurns") ?? 2,
        Int(json, "budget") ?? 4096,
        Bool(json, "manual"));

    public static JsonObject EncodeUsage(SuperagentCallUsage usage) => new()
    {
        ["model"] = usage.Model,
        ["input"] = usage.Input,
        ["output"] = usage.Output,
        ["prompt"] = usage.Prompt,
        ["cached"] = usage.Cached,
        ["cacheCreation"] = usage.CacheCreation,
        ["apiMs"] = usage.ApiMs,
    };

    public static SuperagentCallUsage? DecodeUsage(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        return new SuperagentCallUsage(
            Str(json, "model") ?? "Super agent",
            Long(json, "input"),
            Long(json, "output"),
            Long(json, "prompt"),
            LongOf(json, "cached"),
            LongOf(json, "cacheCreation"),
            Long(json, "apiMs"));
    }

    /// <summary>一段文本 / 思考的分片（<c>ev:"delta"</c> 的负载）。</summary>
    public static JsonObject EncodeDelta(string turn, string kind, string text) => new()
    {
        ["turn"] = turn,
        ["kind"] = kind,
        ["text"] = text,
    };

    /// <summary>工具调用的输入快照（卡在会话流的工具行上）。</summary>
    public static JsonObject EncodeToolCall(string turn, string callId, string name, JsonObject? arguments)
    {
        var json = new JsonObject
        {
            ["turn"] = turn,
            ["call"] = callId,
            ["name"] = name,
        };
        if (arguments is not null) json["args"] = arguments.DeepClone();
        return json;
    }

    /// <summary>回合结束：正文 / 工具 / 分段 / 会话状态一次交回，桌面只做投影与落盘。</summary>
    public static JsonObject EncodeTurnEnd(string turn, bool ok, bool cancelled, string? failure,
        string reply, IReadOnlyList<SuperagentContextTool> tools, JsonArray segments,
        string? agentSessionJson, string status)
    {
        var json = new JsonObject
        {
            ["turn"] = turn,
            ["ok"] = ok,
            ["cancelled"] = cancelled,
            ["reply"] = reply,
            ["status"] = status,
            ["segments"] = segments,
        };
        if (failure is { } text) json["failure"] = text;
        if (agentSessionJson is { } session) json["agentSession"] = session;
        var toolArray = new JsonArray();
        foreach (var tool in tools)
        {
            toolArray.Add((JsonNode)new JsonObject { ["name"] = tool.Name, ["output"] = tool.Output });
        }
        json["tools"] = toolArray;
        return json;
    }

    public static JsonArray EncodeTurns(IReadOnlyList<SuperagentContextTurn> turns)
    {
        var array = new JsonArray();
        foreach (var turn in turns)
        {
            var tools = new JsonArray();
            foreach (var tool in turn.Tools)
            {
                tools.Add((JsonNode)new JsonObject { ["name"] = tool.Name, ["output"] = tool.Output });
            }
            array.Add((JsonNode)new JsonObject
            {
                ["prompt"] = turn.Prompt,
                ["reply"] = turn.Reply,
                ["images"] = EncodeBlobs(turn.Images),
                ["tools"] = tools,
            });
        }
        return array;
    }

    public static IReadOnlyList<SuperagentContextTurn> DecodeTurns(JsonNode? node)
    {
        var list = new List<SuperagentContextTurn>();
        if (node is not JsonArray array) return list;
        foreach (var item in array)
        {
            if (item is not JsonObject json) continue;
            var tools = new List<SuperagentContextTool>();
            if (json["tools"] is JsonArray entries)
            {
                foreach (var entry in entries)
                {
                    if (entry is not JsonObject tool) continue;
                    tools.Add(new SuperagentContextTool(Str(tool, "name") ?? "tool", Str(tool, "output") ?? ""));
                }
            }
            list.Add(new SuperagentContextTurn(
                Str(json, "prompt") ?? "",
                Str(json, "reply") ?? "",
                DecodeBlobs(json["images"]),
                tools));
        }
        return list;
    }

    public static JsonArray EncodeBlobs(IReadOnlyList<SuperagentBlob>? blobs)
    {
        var array = new JsonArray();
        if (blobs is not { Count: > 0 }) return array;
        foreach (var blob in blobs)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["mime"] = blob.MimeType,
                ["width"] = blob.Width,
                ["height"] = blob.Height,
                ["data"] = Convert.ToBase64String(blob.Data),
            });
        }
        return array;
    }

    public static IReadOnlyList<SuperagentBlob> DecodeBlobs(JsonNode? node)
    {
        var list = new List<SuperagentBlob>();
        if (node is not JsonArray array) return list;
        foreach (var item in array)
        {
            if (item is not JsonObject json) continue;
            var raw = Str(json, "data");
            if (raw is not { Length: > 0 }) continue;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(raw); }
            catch (FormatException) { continue; }
            list.Add(new SuperagentBlob(bytes, Str(json, "mime") ?? "image/png",
                (int)Long(json, "width"), (int)Long(json, "height")));
        }
        return list;
    }

    private static string? Str(JsonObject json, string key) =>
        json[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool Bool(JsonObject json, string key) =>
        json[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static long Long(JsonObject json, string key) =>
        json[key] is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;

    private static long? LongOf(JsonObject json, string key) =>
        json[key] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static int? Int(JsonObject json, string key) =>
        json[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    /// <summary>事件帧的公共外壳（<c>ev</c> 已由调用方写入）。</summary>
    public static JsonObject Frame(string id, string ev, JsonObject payload)
    {
        var frame = new JsonObject
        {
            ["id"] = id,
            ["ev"] = ev,
        };
        foreach (var (key, node) in payload)
        {
            if (key is "id" or "ev") continue;
            frame[key] = node?.DeepClone();
        }
        return frame;
    }

    /// <summary>分段类型：与桌面落盘 schema 同一取值域（thought / assistant / tool）。</summary>
    public static string SegmentKind(string kind) => kind;

    internal static JsonNode? Clone(JsonNode? node) => node?.DeepClone();
}
