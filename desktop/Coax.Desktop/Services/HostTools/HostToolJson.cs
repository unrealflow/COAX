using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>宿主桥 JSON 字段读取、清单载荷与原子写（U-06 自 HostToolBridge 拆出的静态辅助，行为等价）。</summary>
internal static class HostToolJson
{
    internal static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    internal static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    internal static JsonObject TerminalContext(JsonObject result, string field)
    {
        var reply = new JsonObject
        {
            ["tabId"] = result["tabId"]?.DeepClone(),
            ["title"] = result["title"]?.DeepClone(),
            ["cwd"] = result["cwd"]?.DeepClone(),
            ["running"] = result["running"]?.DeepClone(),
        };
        switch (field)
        {
            case "selection":
                reply["selection"] = result["selection"]?.DeepClone() ?? "";
                break;
            case "cwd":
                break;
            default:
                reply["historyEnabled"] = result["historyEnabled"]?.DeepClone() ?? false;
                reply["lastCommand"] = result["lastCommand"]?.DeepClone();
                reply["exitCode"] = result["exitCode"]?.DeepClone();
                reply["output"] = result["lastOutput"]?.DeepClone() ?? "";
                reply["outputTruncated"] = result["lastOutputTruncated"]?.DeepClone() ?? false;
                break;
        }
        return reply;
    }

    /// <summary>P2-2：结果可能不全时统一输出 truncated / truncatedReason / enumErrors。</summary>
    internal static void AddTruncation(JsonObject result, DirectoryWalker.WalkState state)
    {
        if (!state.Truncated && state.EnumErrors == 0) return;
        result["truncated"] = true;
        if (state.TruncatedReason is { } reason) result["truncatedReason"] = reason;
        if (state.EnumErrors > 0) result["enumErrors"] = state.EnumErrors;
    }

    /// <summary>宿主桥清单载荷（字段集合与 ChatACP host-bridge.json 契约一致）。</summary>
    internal static JsonObject BuildConfigPayload(string url, string token, int pid, long updatedAt) => new()
    {
        ["version"] = 1,
        ["url"] = url,
        ["token"] = token,
        ["pid"] = pid,
        ["updatedAt"] = updatedAt,
    };

    /// <summary>清单原子写（B1-1 / S-08）：复用 <see cref="AtomicFile"/>（临时文件 + fsync + 换名重试）。</summary>
    internal static void WriteConfigAtomic(string path, JsonObject payload) =>
        AtomicFile.WriteAllText(path, payload.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
        }));
}
