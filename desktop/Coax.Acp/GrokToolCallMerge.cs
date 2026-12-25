using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>
/// 同一条 tool_call 的多帧合并。ACP 把一次调用拆成首帧（带 <c>rawInput</c> 与工具名）与后续
/// <c>tool_call_update</c>（带人类标题、状态与 <c>content</c> 结果），任何只保留「最后一帧」的投影
/// 都会丢掉输入参数或结果正文。Worker 池与会话流投影共用这一份合并规则。
/// </summary>
public static class GrokToolCallMerge
{
    /// <summary>
    /// 字段取后到的非空值；<c>Raw</c> 按顶层键浅合并（后到的键覆盖），保证 <c>rawInput</c> 与
    /// <c>content</c> 同时留在同一个 <see cref="GrokToolCall"/> 上。
    /// </summary>
    public static GrokToolCall Combine(GrokToolCall previous, GrokToolCall next)
    {
        var raw = new JsonObject();
        foreach (var pair in previous.Raw) raw[pair.Key] = pair.Value?.DeepClone();
        foreach (var pair in next.Raw)
        {
            if (pair.Value is not null) raw[pair.Key] = pair.Value.DeepClone();
        }

        return new GrokToolCall(
            next.ToolCallId ?? previous.ToolCallId,
            next.Title ?? previous.Title,
            next.Kind ?? previous.Kind,
            next.Status ?? previous.Status,
            next.ToolName ?? previous.ToolName,
            next.InputJson ?? previous.InputJson,
            next.Path ?? previous.Path,
            raw);
    }
}
