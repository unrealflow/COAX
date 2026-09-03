using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core;

/// <summary>
/// ACP _meta usage 解析（usageStats.ts parsePromptMeta 同构；camel/snake 双形态）。
/// 与 AgentManager 实现共用（freeze 契约的一部分）。
/// </summary>
public static class MetaParse
{
    public static TurnUsage? ParsePromptMeta(JsonObject? meta)
    {
        if (meta is null || meta.Count == 0) return null;
        long? Get(params string[] keys)
        {
            foreach (var k in keys)
            {
                if (meta.TryGetPropertyValue(k, out var v) && v is JsonValue jv)
                {
                    if (jv.TryGetValue<long>(out var l)) return l;
                    if (jv.TryGetValue<double>(out var d)) return (long)d;
                }
            }
            return null;
        }
        var total = Get("totalTokens", "total_tokens");
        var input = Get("inputTokens", "input_tokens");
        var output = Get("outputTokens", "output_tokens");
        var cacheRead = Get("cacheReadTokens", "cache_read_tokens", "cachedReadTokens", "cached_read_tokens");
        var cacheWrite = Get("cacheWriteTokens", "cache_write_tokens", "cachedWriteTokens", "cached_write_tokens");
        if (total is null && input is null && output is null && cacheRead is null && cacheWrite is null) return null;
        return new TurnUsage
        {
            TotalTokens = total,
            InputTokens = input,
            OutputTokens = output,
            CacheReadTokens = cacheRead,
            CacheWriteTokens = cacheWrite,
        };
    }
}
