using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>一次 MCP 调用（含 <c>use_tool</c> 派发）的展示描述：拆信封后的入参、标题与摘要。</summary>
public sealed record McpCallDisplay(
    string ServerName,
    string ToolName,
    string BaseTitle,
    string ArgumentSummary,
    string ArgumentsJson,
    string RawInputJson,
    bool HasArguments,
    string? ActionArgument);

/// <summary>
/// COAX 注入 MCP 工具（<c>chatacp-master/todo/context/tools/workers</c>）的展示契约：
/// 标题拆成「服务 · 动作」，入参去 <c>variant/tool_name/tool_input</c> 信封，结果摘要从载荷提取，
/// 原始 JSON 留给详情的 raw 视图与复制入口。纯字符串 / JSON 逻辑，主会话、Worker、子代理共用。
/// </summary>
public static class McpToolPresentation
{
    /// <summary>结果摘要只解析这个预算内的 JSON；更大正文（如 view_image 的 data URI）走轻量摘要。</summary>
    private const int SummaryParseMaxChars = 256 * 1024;

    private static readonly string[] KnownServers =
    [
        "chatacp-master", "chatacp-todo", "chatacp-context", "chatacp-tools", "chatacp-workers",
    ];

    /// <summary>解析一条工具调用；不是可识别的 MCP 调用（如缺 tool_name 的中间帧）返回 null。</summary>
    public static McpCallDisplay? TryDescribeCall(GrokToolCall call)
    {
        var rawInput = Json.Obj(call.Raw["rawInput"] ?? call.Raw["input"]);
        if (rawInput is null) return null;

        var toolName = Json.StrOf(rawInput, "tool_name") ?? Json.StrOf(rawInput, "toolName");
        if (string.IsNullOrWhiteSpace(toolName))
        {
            var callName = (call.ToolName ?? call.Title ?? "").Trim();
            var shortCall = ShortName(callName);
            if (shortCall is "use_tool" or "call_tool" or "mcp_tool") return null;
            Split(callName, out var directServer, out _);
            if (!IsKnownServer(directServer)) return null;
            toolName = callName;
        }

        Split(toolName, out var server, out var tool);
        if (tool.Length == 0 && server.Length == 0) return null;
        var args = ToolPath.InputOf(call.Raw) ?? new JsonObject();
        var harness = IsKnownServer(server);
        var baseTitle = harness
            ? $"{ServerLabel(server)} · {ActionLabel(tool)}"
            : ToolClassContract.McpTitle(toolName, call.Title);
        return new McpCallDisplay(
            server,
            tool,
            baseTitle,
            ArgumentSummary(server, tool, args),
            args.ToDisplayJson(),
            rawInput.ToDisplayJson(),
            args.Count > 0,
            Json.StrOf(args, "action"));
    }

    /// <summary>仅按结果里的服务名 / 工具名补标题（结果帧本身不带 rawInput / 工具名时用于兜底）。</summary>
    public static string? BaseTitleFor(string? server, string? tool)
    {
        if (string.IsNullOrWhiteSpace(tool)) return null;
        var serverName = (server ?? "").Trim();
        var toolName = tool.Trim();
        return IsKnownServer(serverName)
            ? $"{ServerLabel(serverName)} · {ActionLabel(toolName)}"
            : ToolClassContract.McpTitle(toolName, null);
    }

    /// <summary>结果载荷里的一行摘要：失败优先错误码，成功按常见字段 / 列表规模概括。</summary>
    public static string? DescribeResult(string? server, string? tool, string? payload, bool failed)
    {
        if (string.IsNullOrWhiteSpace(payload)) return failed ? "failed" : "no output";
        if (payload.Length > SummaryParseMaxChars)
        {
            if (tool == "view_image") return "image ready";
            return failed ? "failed" : "done";
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(payload);
        }
        catch (JsonException)
        {
            node = null;
        }

        if (node is not JsonObject obj)
        {
            if (node is JsonArray array) return array.Count == 1 ? "1 item" : $"{array.Count} items";
            if (node is JsonValue value && Json.Str(value) is { Length: > 0 } scalar)
                return Compact(scalar, 48);
            return PlainSummary(payload);
        }

        var error = Json.StrOf(obj, "error");
        if (!string.IsNullOrWhiteSpace(error)) return Compact(error, 48);

        if (Json.BoolOf(obj, "ok") == false)
        {
            if (Json.BoolOf(obj, "timeout") == true)
                return tool == "worker_wait" ? "no notification" : "timed out";
            var message = Json.StrOf(obj, "message");
            if (!string.IsNullOrWhiteSpace(message)) return Compact(message, 48);
            return failed ? "failed" : "not ok";
        }

        var specific = ToolSpecificSummary(tool, obj);
        if (!string.IsNullOrEmpty(specific)) return specific;

        if (Json.StrOf(obj, "summary") is { Length: > 0 } summary) return Compact(summary, 48);
        if (Json.StrOf(obj, "message") is { Length: > 0 } msg) return Compact(msg, 48);
        if (Json.StrOf(obj, "status") is { Length: > 0 } status) return Compact(status, 24);
        if (Json.StrOf(obj, "state") is { Length: > 0 } state) return Compact(state, 24);
        if (Json.IntOf(obj, "count") is { } count) return count == 1 ? "1 item" : $"{count} items";
        if (Json.BoolOf(obj, "ok") == true) return failed ? "failed" : "done";
        return failed ? "failed" : "done";
    }

    private static string? ToolSpecificSummary(string? tool, JsonObject obj)
    {
        switch (tool)
        {
            case "worker_list":
            {
                var count = Json.IntOf(obj, "count") ?? Json.Arr(obj["workers"])?.Count;
                if (count is null) return "listed";
                return count == 1 ? "1 worker" : $"{count.Value} workers";
            }
            case "worker_create":
            {
                var parts = JoinParts(Json.StrOf(obj, "worker"), Json.StrOf(obj, "state"));
                return parts.Length > 0 ? parts : "created";
            }
            case "worker_send":
            {
                if (Json.BoolOf(obj, "timedOut") == true) return "timed out";
                if (Json.BoolOf(obj, "queued") == true) return "queued";
                var reply = Json.StrOf(obj, "summary");
                return string.IsNullOrWhiteSpace(reply) ? "sent" : JoinParts("sent", Compact(reply, 36));
            }
            case "worker_wait":
            {
                var worker = Json.StrOf(obj, "worker");
                if (!string.IsNullOrWhiteSpace(worker))
                    return JoinParts(worker, Json.StrOf(obj, "status") ?? "completed");
                return "notification";
            }
            case "worker_cancel": return "cancelled";
            case "worker_delete": return "deleted";
            case "todo_list":
            {
                var total = Json.IntOf(obj, "total") ?? Json.Arr(obj["items"])?.Count ?? 0;
                var baseText = total == 0 ? "0 items" : total == 1 ? "1 item" : $"{total} items";
                var stats = Json.Obj(obj["stats"]);
                var extra = "";
                if (stats is not null)
                {
                    foreach (var key in new[] { "running", "pending", "review", "blocked", "failed", "done", "paused", "cancelled" })
                    {
                        var value = Json.IntOf(stats, key) ?? 0;
                        if (value <= 0) continue;
                        extra = $" · {value} {key}";
                        break;
                    }
                }
                return baseText + extra;
            }
            case "todo_get":
            {
                var item = Json.Obj(obj["item"]);
                var status = item is null ? null : Json.StrOf(item, "status");
                return string.IsNullOrWhiteSpace(status) ? "found" : Compact(status, 24);
            }
            case "todo_complete":
            {
                if (Json.BoolOf(obj, "alreadyDone") == true) return "already done";
                if (Json.Arr(obj["checks"]) is { Count: > 0 } checks)
                {
                    var passed = 0;
                    foreach (var node in checks)
                        if (Json.BoolOf(Json.Obj(node), "ok") == true) passed++;
                    if (passed == checks.Count)
                        return checks.Count == 1 ? "1 check passed" : $"{checks.Count} checks passed";
                    var failed = checks.Count - passed;
                    return failed == 1 ? "1 check failed" : $"{failed} checks failed";
                }
                if (Json.BoolOf(obj, "awaitingVerification") == true ||
                    Json.StrOf(obj, "status") == "review")
                    return "awaiting review";
                return "completed";
            }
            case "todo_note":
                return Json.StrOf(obj, "createdTodoId") is { Length: > 0 } created
                    ? $"noted · created {created}"
                    : "noted";
            case "todo_block": return "blocked";
            case "todo_append_check": return "check added";
            case "host_context":
            {
                var root = Json.StrOf(Json.Obj(obj["workspace"]), "root") ?? Json.StrOf(obj, "cwd");
                return string.IsNullOrWhiteSpace(root) ? "snapshot" : PathTail(root);
            }
            case "ask_user": return "answered";
            case "view_image": return "image ready";
            case "browser":
            {
                if (Json.StrOf(obj, "title") is { Length: > 0 } title) return Compact(title, 36);
                if (Json.StrOf(obj, "url") is { Length: > 0 } url) return Compact(url, 36);
                return "done";
            }
            case "search":
            {
                if (Json.Arr(obj["results"]) is { } results) return CountText(results.Count, "result");
                if (Json.Arr(obj["items"]) is { } items) return CountText(items.Count, "result");
                return null;
            }
            case "memory_search":
                return Json.Arr(obj["matches"]) is { } matches
                    ? CountText(matches.Count, "match", "matches")
                    : null;
            case "session_export":
            {
                var path = Json.StrOf(obj, "path") ?? Json.StrOf(obj, "file");
                return string.IsNullOrWhiteSpace(path) ? "exported" : JoinParts("exported", PathTail(path));
            }
            case "workers":
            {
                if (Json.Arr(obj["workers"]) is { } workers) return CountText(workers.Count, "worker");
                var id = Json.StrOf(obj, "workerId") ?? Json.StrOf(obj, "id");
                if (Json.BoolOf(obj, "stopped") == true) return JoinParts(id, "stopped");
                if (Json.StrOf(obj, "modelId") is { Length: > 0 } model) return JoinParts(id, "model", model);
                if (Json.BoolOf(obj, "queued") == true) return "queued";
                if (Json.BoolOf(obj, "delivered") == true) return JoinParts(id, "sent");
                return null;
            }
            case "change_snapshot":
                if (Json.Arr(obj["changes"]) is { } changes) return CountText(changes.Count, "change");
                if (Json.Arr(obj["entries"]) is { } entries) return CountText(entries.Count, "entry");
                return null;
            default:
                return null;
        }
    }

    private static string ArgumentSummary(string server, string tool, JsonObject args)
    {
        if (args.Count == 0) return "";
        switch (tool)
        {
            case "worker_create":
            {
                var title = Json.StrOf(args, "title");
                if (!string.IsNullOrWhiteSpace(title)) return Compact(title, 32);
                return QuoteShort(Json.StrOf(args, "prompt"), 32);
            }
            case "worker_send":
            {
                var target = Json.StrOf(args, "worker") ?? Json.StrOf(args, "sessionId");
                return string.IsNullOrWhiteSpace(target) ? "" : Compact(target, 28);
            }
            case "worker_wait":
            case "worker_cancel":
            case "worker_delete":
                return Compact(Json.StrOf(args, "worker"), 28);
            case "todo_list":
            {
                var parts = new List<string>(2);
                if (Json.StrOf(args, "status") is { Length: > 0 } status) parts.Add(status);
                if (Json.IntOf(args, "offset") is int offset && offset > 0) parts.Add($"offset {offset}");
                return string.Join(" · ", parts);
            }
            case "todo_get":
            case "todo_note":
            case "todo_complete":
            case "todo_block":
            case "todo_append_check":
                return Compact(Json.StrOf(args, "id"), 28);
            case "host_context":
            {
                var action = Json.StrOf(args, "action");
                return !string.IsNullOrWhiteSpace(action) &&
                       !string.Equals(action, "snapshot", StringComparison.OrdinalIgnoreCase)
                    ? Compact(action, 24)
                    : "";
            }
            case "ask_user":
                return Json.Arr(args["questions"]) is { Count: > 0 } questions
                    ? CountText(questions.Count, "question")
                    : "";
            case "view_image":
                return PathTail(Json.StrOf(args, "path"));
            case "browser":
            {
                var action = Json.StrOf(args, "action");
                var target = Json.StrOf(args, "url") ?? Json.StrOf(args, "path");
                return JoinParts(action, string.IsNullOrWhiteSpace(target) ? null : Compact(target, 32));
            }
            case "search":
            case "memory_search":
                return QuoteShort(Json.StrOf(args, "query"), 36);
            case "session_export":
                return Compact(Json.StrOf(args, "workerId"), 24);
            case "change_snapshot":
                return JoinParts(Json.StrOf(args, "action"), PathTail(Json.StrOf(args, "path")));
            case "workers":
            {
                var action = Json.StrOf(args, "action");
                var target = Json.StrOf(args, "id") ?? Json.StrOf(args, "workerId") ?? Json.StrOf(args, "workflow");
                if (!string.IsNullOrWhiteSpace(action) && !string.IsNullOrWhiteSpace(target))
                    return $"{action} → {Compact(target, 24)}";
                return Compact(action ?? target, 32);
            }
            case "terminal_snapshot":
            case "terminal_history":
            case "terminal_selection":
            case "terminal_last_command":
            case "terminal_cwd":
                return Compact(Json.StrOf(args, "tabId"), 24);
            default:
            {
                var preferred = new[]
                {
                    "path", "file_path", "url", "query", "id", "name", "title", "worker", "action", "command",
                };
                foreach (var key in preferred)
                {
                    if (Json.StrOf(args, key) is { Length: > 0 } value) return Compact(value, 32);
                }
                return "";
            }
        }
    }

    private static string ServerLabel(string server) => server switch
    {
        "chatacp-master" => "Master",
        "chatacp-todo" => "Todo",
        "chatacp-context" => "Context",
        "chatacp-tools" => "Tools",
        "chatacp-workers" => "Workers",
        _ => Titleize(server),
    };

    private static string ActionLabel(string tool) => tool switch
    {
        "worker_list" => "List workers",
        "worker_create" => "Create worker",
        "worker_send" => "Send to worker",
        "worker_wait" => "Wait for worker",
        "worker_cancel" => "Cancel worker",
        "worker_delete" => "Delete worker",
        "todo_list" => "List todos",
        "todo_get" => "Get todo",
        "todo_note" => "Add note",
        "todo_complete" => "Complete todo",
        "todo_block" => "Block todo",
        "todo_append_check" => "Add check",
        "host_context" => "Host context",
        "ask_user" => "Ask user",
        "view_image" => "View image",
        "browser" => "Browser",
        "change_snapshot" => "Change snapshot",
        "search" => "Search",
        "memory_search" => "Memory search",
        "session_export" => "Export session",
        "terminal_snapshot" => "Terminal snapshot",
        "terminal_history" => "Terminal history",
        "terminal_selection" => "Terminal selection",
        "terminal_last_command" => "Last command",
        "terminal_cwd" => "Terminal cwd",
        "workers" => "Worker pool",
        _ => Titleize(tool),
    };

    private static bool IsKnownServer(string server) =>
        server.Length > 0 && KnownServers.Contains(server, StringComparer.OrdinalIgnoreCase);

    private static void Split(string toolName, out string server, out string tool)
    {
        var raw = toolName.Trim();
        var sep = raw.IndexOf("__", StringComparison.Ordinal);
        if (sep <= 0)
        {
            server = "";
            tool = raw;
            return;
        }
        server = raw[..sep];
        tool = raw[(sep + 2)..];
    }

    private static string ShortName(string name)
    {
        var raw = name.Trim().ToLowerInvariant();
        var colon = raw.LastIndexOf(':');
        return colon >= 0 ? raw[(colon + 1)..] : raw;
    }

    private static string Titleize(string value) => string.Join(' ',
        value.Replace('-', '_').Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    private static string PathTail(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.Trim().TrimEnd('/', '\\');
        var sep = trimmed.LastIndexOfAny(['/', '\\']);
        return Compact(sep >= 0 ? trimmed[(sep + 1)..] : trimmed, 32);
    }

    private static string JoinParts(params string?[] parts)
    {
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(part.Trim());
        }
        return sb.ToString();
    }

    private static string CountText(int count, string noun, string? plural = null) =>
        count == 1 ? $"1 {noun}" : $"{count} {plural ?? noun + "s"}";

    private static string QuoteShort(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var normalized = Compact(text, max);
        return $"\"{normalized}\"";
    }

    private static string Compact(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, max + 1));
        var space = false;
        foreach (var c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
            {
                sb.Append(' ');
                space = false;
            }
            if (sb.Length >= max)
            {
                return string.Concat(sb.ToString().TrimEnd(), "…");
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string PlainSummary(string payload)
    {
        foreach (var line in payload.Split('\n'))
        {
            var text = Compact(line.TrimEnd('\r'), 48);
            if (text.Length > 0) return text;
        }
        return "";
    }
}
