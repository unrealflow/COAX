using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>
/// 工具参数里的「使用描述」取值（ChatACP <c>descriptionFromTool</c> 的键序）：
/// 根上的 <c>description/desc/summary/purpose/rationale</c>，再钻一层 MCP 信封
/// （<c>tool_input</c> / <c>arguments</c> / <c>input</c> 等）。放在 ACP 层是因为
/// ACP 终端桥与桌面层都要按同一键序取值，不能让两边各写一套。
/// </summary>
public static class ToolDescription
{
    private static readonly string[] Keys =
        ["description", "desc", "summary", "purpose", "rationale"];

    private static readonly string[] EnvelopeKeys =
        ["tool_input", "toolInput", "arguments", "args", "parameters", "params", "input"];

    /// <summary>取使用描述；没有时返回 null（不清洗，调用方按显示口径处理空白）。</summary>
    public static string? Of(JsonObject? toolArgs)
    {
        if (toolArgs is null) return null;
        if (First(toolArgs) is { } direct) return direct;
        foreach (var key in EnvelopeKeys)
        {
            if (Json.Obj(toolArgs[key]) is { } inner && First(inner) is { } nested) return nested;
        }
        return null;
    }

    private static string? First(JsonObject args)
    {
        foreach (var key in Keys)
        {
            if (Json.StrOf(args, key) is { Length: > 0 } text) return text;
        }
        return null;
    }
}
