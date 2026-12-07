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
                    ? $"正在运行 {runningN} 个子任务，已完成 {done} 个"
                    : LabelOf(kind, count, runningN > 0));
                continue;
            }

            // WebSearch：有域名集合时按网站数计，没有时按调用次数（Grok 的 sources.len() / calls 回退）。
            var displayCount = kind == "web_search" && sources.TryGetValue(kind, out var hosts2) && hosts2.Count > 0
                ? hosts2.Count
                : counts[kind];
            parts.Add(LabelOf(kind, displayCount, anyRunning));
        }

        var label = string.Join("，", parts);
        return failed > 0 ? $"{label} · {failed} 个失败" : label;
    }

    public static string LabelOf(string kind, int count, bool running) => kind switch
    {
        "read" => running ? $"正在读取 {count} 个文件" : $"读取 {count} 个文件",
        "skill" => running ? $"正在读取 {count} 个技能" : $"读取 {count} 个技能",
        "search" => running ? $"正在搜索 {count} 个模式" : $"搜索 {count} 个模式",
        "list" => running ? $"正在列出 {count} 个目录" : $"列出 {count} 个目录",
        "web_search" => running ? $"正在搜索 {count} 个网站" : $"搜索 {count} 个网站",
        "web_fetch" => running ? $"正在抓取 {count} 个网站" : $"抓取 {count} 个网站",
        "memory_search" => running ? $"正在搜索 {count} 条记忆" : $"搜索 {count} 条记忆",
        "integration_search" => running ? $"正在搜索 {count} 个 MCP 工具" : $"搜索 {count} 个 MCP 工具",
        "mcp_call" => running ? $"正在调用 {count} 个 MCP 工具" : $"调用 {count} 个 MCP 工具",
        "execute" => running ? $"正在执行 {count} 条命令" : $"执行 {count} 条命令",
        "edit" => running ? $"正在修改 {count} 个文件" : $"修改 {count} 个文件",
        "subagent" => running ? $"正在运行 {count} 个子任务" : $"运行 {count} 个子任务",
        _ => running ? $"正在运行 {count} 个工具" : $"运行 {count} 个工具",
    };
}
