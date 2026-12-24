using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>spawn 工具帧里要落进旁观时间线的部分。</summary>
public sealed record SubagentSpawnRequest(string ToolCallId, string Prompt, string Description);

/// <summary>
/// 子代理 spawn 的工具帧识别（对齐 ChatACP <c>isSubagentToolCall</c>）：
/// <c>spawn_subagent</c> / <c>Task</c> 这类调用只渲染子代理链接行，不再生成普通工具行；
/// 它的 <c>rawInput.prompt</c> 是历史回放里旁观时间线的唯一输入来源。
/// </summary>
public static class SubagentSpawnFrame
{
    private static readonly string[] SpawnNames = ["spawn_subagent", "task"];

    private static readonly string[] PollerNames =
    [
        "get_command_or_subagent_output", "get_task_output", "task_output",
        "taskoutput", "get_results", "await_task", "wait_task", "monitor",
    ];

    /// <summary>这条工具帧是不是 spawn（不是它的输出轮询 / 读取一类的伴随工具）。</summary>
    public static bool IsSpawn(GrokToolCall? call)
    {
        if (call is null) return false;
        var raw = RawInputOf(call);
        var names = new List<string>(4);
        AddName(names, call.ToolName);
        AddName(names, call.Title);
        AddName(names, Json.StrOf(raw, "name"));
        AddName(names, Json.StrOf(raw, "toolName"));
        if (names.Count == 0) return false;

        var bases = new List<string>(names.Count);
        foreach (var name in names) bases.Add(BaseName(name));
        if (bases.Exists(baseName => Matches(PollerNames, baseName))) return false;
        if (bases.Exists(baseName => Matches(SpawnNames, baseName))) return true;
        // "spawn_subagent · foo" / "Task: explore" 这类带后缀的写法。
        if (bases.Exists(baseName =>
                baseName.StartsWith("spawn_subagent", StringComparison.OrdinalIgnoreCase)
                || baseName.StartsWith("task", StringComparison.OrdinalIgnoreCase)))
            return true;
        // 只靠 rawInput.subagent_type 标识 spawn 的 agent。
        return Json.StrOf(raw, "subagent_type") is { Length: > 0 }
               || Json.StrOf(raw, "subagentType") is { Length: > 0 };
    }

    /// <summary>取 spawn 帧的 prompt / description；不是 spawn 帧时返回 false。</summary>
    public static bool TryGetRequest(GrokToolCall? call, out SubagentSpawnRequest request)
    {
        if (!IsSpawn(call))
        {
            request = Empty;
            return false;
        }

        var spawn = call!;
        var raw = RawInputOf(spawn);
        var prompt = FirstOf(raw, "prompt", "task", "goal", "objective");
        var description = FirstOf(raw, "description", "goal", "task", "objective");
        if (description.Length == 0)
        {
            // 描述缺省时退回标题（标题本身是 spawn 工具名 / ID 时不复用）。
            var title = (spawn.Title ?? "").Trim();
            if (title.Length > 0 && !Matches(SpawnNames, BaseName(title))
                && !title.StartsWith("spawn_subagent", StringComparison.OrdinalIgnoreCase))
                description = title;
        }
        request = new SubagentSpawnRequest(spawn.ToolCallId ?? "", prompt, description);
        return true;
    }

    private static readonly SubagentSpawnRequest Empty = new("", "", "");

    /// <summary>"Task: explore" / "spawn_subagent · foo" → 首段名字。</summary>
    private static string BaseName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "";
        var index = trimmed.IndexOfAny([' ', '\t', ':', '·', '|', '—', '–', '-']);
        return index < 0 ? trimmed : trimmed[..index].Trim();
    }

    private static bool Matches(string[] names, string candidate) =>
        Array.Exists(names, name => string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase));

    private static void AddName(List<string> names, string? name)
    {
        if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
    }

    private static JsonObject? RawInputOf(GrokToolCall call)
    {
        var node = call.Raw["rawInput"] ?? call.Raw["input"];
        if (node is JsonObject obj) return obj;
        if (Json.Str(node) is not { Length: > 0 } json) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static string FirstOf(JsonObject? raw, params string[] keys)
    {
        if (raw is null) return "";
        foreach (var key in keys)
        {
            if (Json.StrOf(raw, key) is { Length: > 0 } value) return value.Trim();
        }
        return "";
    }
}
