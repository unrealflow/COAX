namespace Coax.Acp;

/// <summary>
/// 动词组 / 截断组的摘要词表（Grok 的 <c>BucketAccumulator</c>）：按工具动词分桶、首现顺序、
/// 运行中现在时，失败数追加在末尾。WebSearch 按引用域名去重（没有来源时退回调用次数），
/// WebFetch 仍按调用次数，MemorySearch / IntegrationSearch 各占一桶。
/// 纯数据输入，桌面行模型与单测共用；Subagent 的混合态（运行中 + 已完成）也在这里判定。
/// </summary>
public static class ToolLabelContract
{
    /// <summary>一个组成员的最小输入：动词、运行态、失败态与 WebSearch 的引用域名。</summary>
    public readonly record struct Item(
        ToolVerb Verb,
        bool Running,
        bool Failed,
        IReadOnlyCollection<string>? Sources = null);

    public static string Compose(IReadOnlyList<Item> items)
    {
        var order = new List<string>(4);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var sources = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var runningCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var anyRunning = false;
        var failed = 0;
        foreach (var item in items)
        {
            var kind = ToolClassContract.Key(item.Verb);
            if (!counts.TryGetValue(kind, out var count))
            {
                order.Add(kind);
                count = 0;
            }
            counts[kind] = count + 1;
            if (item.Running)
            {
                anyRunning = true;
                runningCounts[kind] = runningCounts.GetValueOrDefault(kind) + 1;
            }
            // Grok 的 sources 只吸收成功 WebSearch 的 citations（verb_group.rs:284-291）。
            if (item.Failed)
            {
                failed++;
                continue;
            }
            if (item.Verb != ToolVerb.WebSearch || item.Sources is not { Count: > 0 } hosts) continue;
            if (!sources.TryGetValue(kind, out var bucket))
            {
                bucket = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                sources[kind] = bucket;
            }
            bucket.UnionWith(hosts);
        }
        if (order.Count == 0) return "";

        var parts = new List<string>(order.Count);
        foreach (var kind in order)
        {
            if (kind == "subagent")
            {
                var count = counts[kind];
                var runningN = runningCounts.GetValueOrDefault(kind);
                var done = Math.Max(0, count - runningN);
                parts.Add(runningN > 0 && done > 0
                    ? $"Running {Counted(runningN, "subagent", "subagents")}, {done} completed"
                    : LabelOf(kind, count, runningN > 0));
                continue;
            }

            // WebSearch：有域名集合时按网站数计，没有时按调用次数（Grok 的 sources.len() / calls 回退）。
            var displayCount = kind == "web_search" && sources.TryGetValue(kind, out var hosts2) && hosts2.Count > 0
                ? hosts2.Count
                : counts[kind];
            parts.Add(LabelOf(kind, displayCount, anyRunning));
        }

        // 首项保持句首大写，后续分桶把动词首字母降为小写：Running 2 commands, reading 1 file。
        for (var i = 1; i < parts.Count; i++)
        {
            if (parts[i].Length > 0)
                parts[i] = char.ToLowerInvariant(parts[i][0]) + parts[i][1..];
        }
        var label = string.Join(", ", parts);
        return failed > 0 ? $"{label} · {failed} failed" : label;
    }

    public static string LabelOf(string kind, int count, bool running) => kind switch
    {
        "read" => Format(running, count, "Reading", "Read", "file", "files"),
        "skill" => Format(running, count, "Reading", "Read", "skill", "skills"),
        "search" => Format(running, count, "Searching", "Searched", "pattern", "patterns"),
        "list" => Format(running, count, "Listing", "Listed", "directory", "directories"),
        "web_search" => Format(running, count, "Searching", "Searched", "site", "sites"),
        "web_fetch" => Format(running, count, "Fetching", "Fetched", "site", "sites"),
        "memory_search" => Format(running, count, "Searching", "Searched", "memory", "memories"),
        "integration_search" => Format(running, count, "Searching", "Searched", "MCP tool", "MCP tools"),
        "mcp_call" => Format(running, count, "Calling", "Called", "MCP tool", "MCP tools"),
        "execute" => Format(running, count, "Running", "Ran", "command", "commands"),
        "edit" => Format(running, count, "Editing", "Edited", "file", "files"),
        "subagent" => Format(running, count, "Running", "Ran", "subagent", "subagents"),
        _ => Format(running, count, "Running", "Ran", "tool", "tools"),
    };

    private static string Format(bool running, int count, string present, string past, string one, string many) =>
        $"{(running ? present : past)} {Counted(count, one, many)}";

    private static string Counted(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";
}
