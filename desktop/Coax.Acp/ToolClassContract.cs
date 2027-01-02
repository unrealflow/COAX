namespace Coax.Acp;

/// <summary>
/// 工具的语义类别（Grok 的 <c>VerbGroupKind</c> 在 ACP 侧的等价物）。
/// ACP 的 <c>tool_call.kind</c> 粒度更粗：grep 与 web_search 都是 <c>search</c>，
/// memory_search / search_tool / task 都是 <c>other</c>，web_search 也不是 <c>fetch</c>。
/// 因此先按 <c>_meta["x.ai/tool"].name</c> 的工具名分类，拿不到名字时再退回 kind。
/// </summary>
public enum ToolVerb
{
    Other,
    Read,
    Skill,
    List,
    Search,
    WebFetch,
    WebSearch,
    MemorySearch,
    IntegrationSearch,
    /// <summary>MCP 工具派发（<c>use_tool</c>）：Grok 的 <c>McpCall</c>，独立成行、不参与 run。</summary>
    McpCall,
    Execute,
    Edit,
    Subagent,
}

/// <summary>
/// 工具名 → 语义类别：折叠规则、动词组桶与批分组都从这里取同一份判定。
/// 工具名是 Grok 的 wire name（如 <c>grep</c> / <c>web_search</c>），可能带命名空间前缀。
/// </summary>
public static class ToolClassContract
{
    public static ToolVerb Classify(string? name, string? kind)
    {
        var raw = (name ?? "").Trim().ToLowerInvariant();
        if (raw.Length > 0)
        {
            // 直接以服务限定名到达的 COAX MCP 工具（不经 use_tool 派发）也归入 McpCall 独立行。
            if (raw.StartsWith("chatacp-", StringComparison.Ordinal)
                && raw.Contains("__", StringComparison.Ordinal))
                return ToolVerb.McpCall;
            var shortName = raw[(raw.LastIndexOf(':') + 1)..];
            switch (shortName)
            {
                case "memory_search" or "memory_get" or "memory_list" or "memory_write":
                    return ToolVerb.MemorySearch;
                case "search_tool" or "search_tools":
                    return ToolVerb.IntegrationSearch;
                case "use_tool" or "call_tool" or "mcp_tool":
                    return ToolVerb.McpCall;
                case "web_search" or "x_search" or "xsearch":
                    return ToolVerb.WebSearch;
                case "web_fetch" or "webfetch":
                    return ToolVerb.WebFetch;
                case "skill":
                    return ToolVerb.Skill;
                case "list_dir" or "list_directory":
                    return ToolVerb.List;
                case "read_file" or "read":
                    return ToolVerb.Read;
                case "grep" or "glob" or "search":
                    return ToolVerb.Search;
                case "search_replace" or "apply_patch" or "edit" or "write" or "multi_edit":
                    return ToolVerb.Edit;
                case "run_terminal_command" or "execute" or "bash" or "shell" or "terminal" or "powershell":
                    return ToolVerb.Execute;
                case "subagent":
                    // 真实子代理行由 SubagentSpawned / Progress / Finished 通知建立
                    // （见 SubagentLifecycle）；同名工具调用仍归到同一动词桶。
                    return ToolVerb.Subagent;
            }
        }

        return (kind ?? "").Trim().ToLowerInvariant() switch
        {
            "read" => ToolVerb.Read,
            "list" => ToolVerb.List,
            "search" => ToolVerb.Search,
            "fetch" => ToolVerb.WebFetch,
            "execute" => ToolVerb.Execute,
            "edit" or "write" => ToolVerb.Edit,
            "use_tool" => ToolVerb.McpCall,
            "subagent" => ToolVerb.Subagent,
            _ => ToolVerb.Other,
        };
    }

    /// <summary>
    /// 渲染层 run 成员（Grok 默认密度 compact-all-grouped）：连续工具调用并进同一条 run。
    /// 读取 / 搜索 / 抓取 / 技能 / 子代理与命令（Run）都参与；Edit 与 MCP / other 各自成行，
    /// 同时断开 run（它们本身就是一行摘要，不再吞并邻居）。
    /// </summary>
    public static bool JoinsRun(ToolVerb verb) => verb is
        ToolVerb.Read or ToolVerb.Skill or ToolVerb.List or ToolVerb.Search or ToolVerb.WebFetch or
        ToolVerb.WebSearch or ToolVerb.MemorySearch or ToolVerb.IntegrationSearch or ToolVerb.Subagent or
        ToolVerb.Execute;

    /// <summary>
    /// 一行工具是否可展开（Grok 的 per-block <c>is_foldable</c>）：
    /// 普通 Search 无论空结果或失败都始终可折（<c>search.rs:521-525</c>）；
    /// SearchTool / MemorySearch 要求成功且有结果（<c>search_tool.rs:295</c> / <c>memory_search.rs:280</c>）；
    /// WebFetch 要求成功且有正文；WebSearch 失败时也可以展开错误原因；
    /// 其余工具只要有输入 / 输出 / 错误任一即可展开。
    /// </summary>
    public static bool IsFoldable(
        ToolVerb verb, bool failed, bool hasPreview, bool hasSections, bool hasImage, bool hasDiff) => verb switch
    {
        ToolVerb.Read or ToolVerb.Skill => hasPreview || hasImage,
        ToolVerb.List => !failed && hasPreview,
        ToolVerb.Search => true,
        ToolVerb.WebFetch => !failed && hasPreview,
        ToolVerb.WebSearch => hasPreview || failed,
        ToolVerb.MemorySearch or ToolVerb.IntegrationSearch => !failed && hasPreview,
        ToolVerb.Edit => hasDiff || failed,
        _ => hasSections || hasPreview || failed,
    };

    /// <summary>批族（nx 把可合并工具分成 view / exec 两族）。</summary>
    public static string? Family(ToolVerb verb) => verb switch
    {
        ToolVerb.Read or ToolVerb.Skill or ToolVerb.List or ToolVerb.Search or ToolVerb.WebFetch or
            ToolVerb.WebSearch or ToolVerb.MemorySearch or ToolVerb.IntegrationSearch or ToolVerb.Subagent
            => "view",
        ToolVerb.Execute => "exec",
        _ => null,
    };

    /// <summary>动词组 / 折叠状态机使用的稳定键。</summary>
    public static string Key(ToolVerb verb) => verb switch
    {
        ToolVerb.Read => "read",
        ToolVerb.Skill => "skill",
        ToolVerb.List => "list",
        ToolVerb.Search => "search",
        ToolVerb.WebFetch => "web_fetch",
        ToolVerb.WebSearch => "web_search",
        ToolVerb.MemorySearch => "memory_search",
        ToolVerb.IntegrationSearch => "integration_search",
        ToolVerb.McpCall => "mcp_call",
        ToolVerb.Execute => "execute",
        ToolVerb.Edit => "edit",
        ToolVerb.Subagent => "subagent",
        _ => "other",
    };

    /// <summary>
    /// MCP 工具行的显示名：Grok 的 <c>UseToolCallBlock::header_line</c> 把
    /// <c>server__action</c> 拆成两段，每段只按 <c>_</c> 分词并首字母大写
    /// （<c>chatacp-tools__view_image</c> → <c>Chatacp-tools View Image</c>）。
    /// 拿不到 `_meta` 里的被调工具名时，Grok 用 <c>tool_name ?? tool_call.title</c> 兜底
    /// （<c>tracker.rs:2205</c>），标题同样走一次切词；标题本身是限定名时才显示 Server Action。
    /// </summary>
    public static string McpTitle(string? toolName, string? fallback)
    {
        var raw = (toolName ?? "").Trim();
        if (raw.Length == 0) raw = (fallback ?? "").Trim();
        if (raw.Length == 0) return "MCP";
        var sep = raw.IndexOf("__", StringComparison.Ordinal);
        var server = sep > 0 ? Titleize(raw[..sep]) : "";
        var action = Titleize(sep > 0 ? raw[(sep + 2)..] : raw);
        if (action.Length == 0) return server.Length > 0 ? server : raw;
        return server.Length > 0 ? $"{server} {action}" : action;
    }

    private static string Titleize(string value) => string.Join(' ',
        value.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
}
