using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services;

/// <summary>命令参数（显式登记；禁止反射推断）。</summary>
public sealed record CoaxCommandParam(string Name, string Kind, bool Required, string Description);

/// <summary>一条 Coax 命令的注册信息（设计文档 §3.7）。</summary>
public sealed record CoaxCommandDescriptor(
    string Name,
    string Description,
    string Domain,
    IReadOnlyList<CoaxCommandParam> Params,
    bool RequiresApproval,
    bool Destructive);

/// <summary>登记表统一返回：<c>{ok,data?,error?,permission?}</c>。</summary>
public sealed record CoaxCommandResult(bool Ok, JsonNode? Data, string? Error, string? Permission)
{
    public static CoaxCommandResult Success(JsonNode? data = null) => new(true, data, null, null);

    public static CoaxCommandResult Failure(string error) => new(false, null, error, null);

    public static CoaxCommandResult PermissionRequired(string permission) => new(false, null, null, permission);

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["ok"] = Ok };
        if (Data is not null) json["data"] = Data.DeepClone();
        if (Error is not null) json["error"] = Error;
        if (Permission is not null) json["permission"] = Permission;
        return json;
    }
}

/// <summary>
/// Super agent 操作 Coax 的唯一注册表（设计文档 §3.7 / §4.2）：显式条目、参数校验、
/// UI 线程执行、审计与 <c>requiresApproval</c> 判定。禁止反射与动态调用。
/// </summary>
public sealed class CoaxCommandRegistry
{
    private sealed record Entry(CoaxCommandDescriptor Descriptor, Func<JsonObject, CancellationToken, Task<CoaxCommandResult>> Handler);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly IUiDispatcher _ui;
    private readonly Action<string>? _audit;

    public CoaxCommandRegistry(IUiDispatcher ui, Action<string>? audit = null)
    {
        _ui = ui;
        _audit = audit;
    }

    /// <summary>登记一条命令；重名直接拒绝（防止两处实现漂移）。</summary>
    public void Register(CoaxCommandDescriptor descriptor, Func<JsonObject, CancellationToken, Task<CoaxCommandResult>> handler)
    {
        if (string.IsNullOrWhiteSpace(descriptor.Name))
            throw new ArgumentException("命令名不能为空", nameof(descriptor));
        if (!_entries.TryAdd(descriptor.Name, new Entry(descriptor, handler)))
            throw new InvalidOperationException("命令已登记：" + descriptor.Name);
    }

    public bool Contains(string name) => _entries.ContainsKey(name);

    public IReadOnlyList<CoaxCommandDescriptor> Describe(string? domain = null)
    {
        var entries = _entries.Values
            .Select(e => e.Descriptor)
            .Where(d => string.IsNullOrWhiteSpace(domain) || string.Equals(d.Domain, domain, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Domain, StringComparer.Ordinal)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .ToList();
        return entries;
    }

    /// <summary>
    /// 执行一条命令：参数校验 → 权限判定 → UI 线程执行 → 审计。
    /// <paramref name="approved"/> 为 true 表示本回合已经过用户授权（B6 接入权限卡）。
    /// </summary>
    public async Task<CoaxCommandResult> ExecuteAsync(string name, JsonObject? args, bool approved,
        CancellationToken ct = default, bool autoContinue = false)
    {
        if (!_entries.TryGetValue(name, out var entry))
            return CoaxCommandResult.Failure("UNKNOWN_COMMAND");

        if (Validate(entry.Descriptor, args) is { } validation)
            return CoaxCommandResult.Failure(validation);

        if (entry.Descriptor.RequiresApproval && !approved)
            return CoaxCommandResult.PermissionRequired(
                autoContinue ? "PERMISSION_REQUIRED_AUTO" : "PERMISSION_REQUIRED");

        var clock = Stopwatch.StartNew();
        CoaxCommandResult result;
        try
        {
            var payload = args?.DeepClone() as JsonObject ?? new JsonObject();
            result = await _ui.InvokeAsync(() => entry.Handler(payload, ct)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = CoaxCommandResult.Failure("EXEC_FAILED: " + ex.Message);
        }
        _audit?.Invoke($"coax.command name={entry.Descriptor.Name} " +
                       $"args={Summarize(args)} ok={result.Ok} ms={clock.ElapsedMilliseconds}");
        return result;
    }

    /// <summary>参数校验：必填存在、类型匹配、拒绝未登记参数（返回错误说明）。</summary>
    private static string? Validate(CoaxCommandDescriptor descriptor, JsonObject? args)
    {
        args ??= new JsonObject();
        foreach (var param in descriptor.Params)
        {
            var node = args[param.Name];
            if (node is null)
            {
                if (param.Required) return "MISSING_PARAM: " + param.Name;
                continue;
            }
            if (!MatchesKind(node, param.Kind)) return "INVALID_PARAM: " + param.Name + " (" + param.Kind + ")";
        }
        foreach (var pair in args)
        {
            if (descriptor.Params.Any(p => string.Equals(p.Name, pair.Key, StringComparison.Ordinal))) continue;
            return "UNKNOWN_PARAM: " + pair.Key;
        }
        return null;
    }

    private static bool MatchesKind(JsonNode node, string kind) => kind switch
    {
        "string" => node is JsonValue value && value.TryGetValue<string>(out _),
        "int" => node is JsonValue value && (value.TryGetValue<int>(out _) || value.TryGetValue<long>(out _)),
        "bool" => node is JsonValue value && value.TryGetValue<bool>(out _),
        "object" => node is JsonObject,
        "array" => node is JsonArray,
        _ => true,
    };

    private static readonly JsonSerializerOptions SummarizeOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string Summarize(JsonObject? args)
    {
        if (args is null || args.Count == 0) return "{}";
        var copy = new JsonObject();
        foreach (var pair in args)
        {
            var key = pair.Key;
            var secret = key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                         key.Contains("key", StringComparison.OrdinalIgnoreCase) ||
                         key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                         key.Contains("secret", StringComparison.OrdinalIgnoreCase);
            if (secret)
            {
                copy[key] = "<redacted>";
                continue;
            }
            var json = pair.Value?.ToJsonString(SummarizeOptions) ?? "null";
            copy[key] = json.Length <= 120 ? json : json[..120] + "…";
        }
        return copy.ToJsonString(SummarizeOptions);
    }

    // ───────────────────────────── 首批 P0 免费命令 ─────────────────────────────

    /// <summary>登记本批（P0）会话与 TODO 只读命令；handler 复用窗口的 Superagent 工具宿主。</summary>
    public static void RegisterSuperagentP0(CoaxCommandRegistry registry, ISuperagentToolHost host)
    {
        registry.Register(
            new CoaxCommandDescriptor("workspace.list", "列出工作区", "workspace",
                [], RequiresApproval: false, Destructive: false),
            async (_, ct) =>
            {
                var rows = await host.Ui.InvokeAsync(host.SuperagentListWorkspaces).ConfigureAwait(false);
                var array = new JsonArray();
                foreach (var row in rows)
                {
                    array.Add((JsonNode)new JsonObject
                    {
                        ["label"] = row.Label,
                        ["path"] = row.Path,
                        ["active"] = row.Active,
                        ["busy"] = row.Busy,
                        ["sessionCount"] = row.SessionCount,
                    });
                }
                return CoaxCommandResult.Success(new JsonObject { ["workspaces"] = array });
            });

        registry.Register(
            new CoaxCommandDescriptor("session.list", "列出某工作区的最近会话（只读元数据）", "session",
                [
                    new("workspace", "string", true, "工作区路径或显示名"),
                    new("limit", "int", false, "返回条数（1–20，默认 5）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) =>
            {
                var workspace = args["workspace"]!.GetValue<string>();
                var limit = args["limit"] is JsonValue value && value.TryGetValue<int>(out var n) ? n : 5;
                var path = await host.Ui.InvokeAsync(() => host.SuperagentResolveWorkspace(workspace)).ConfigureAwait(false);
                if (path is null) return CoaxCommandResult.Failure("WORKSPACE_NOT_FOUND");
                var rows = await host.Ui.InvokeAsync(
                    () => host.SuperagentListRecentSessions(path, Math.Clamp(limit, 1, 20))).ConfigureAwait(false);
                var array = new JsonArray();
                foreach (var row in rows)
                {
                    array.Add((JsonNode)new JsonObject
                    {
                        ["id"] = row.Id,
                        ["title"] = row.Title,
                        ["updatedAt"] = row.UpdatedAt.ToString("O"),
                    });
                }
                return CoaxCommandResult.Success(new JsonObject { ["workspace"] = path, ["sessions"] = array });
            });

        registry.Register(
            new CoaxCommandDescriptor("session.create", "在目标工作区新建会话并发送整理后的 task（真实用户回合）", "session",
                [
                    new("workspace", "string", true, "工作区路径或显示名"),
                    new("task", "string", true,
                        "由 Super 整理的可执行任务说明（目标 / 范围 / 验收 / 约束）；可引用用户原文但不得只做转发"),
                    new("todoId", "string", false,
                        "绑定该 TODO（仅 Pending / Paused）：认领后由本会话执行，完成后在会话内 todo_complete"),
                ], RequiresApproval: false, Destructive: false),
            async (args, ct) =>
            {
                var workspace = args["workspace"]!.GetValue<string>();
                var task = args["task"]!.GetValue<string>();
                var todoId = args["todoId"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
                // 与工具面共用同一实现：限额、TASK_COPY_REJECTED 与 TODO 认领都在核心里。
                return ToResult(await SuperagentTools.CreateSessionCoreAsync(host, workspace, task, todoId, ct)
                    .ConfigureAwait(false));
            });

        registry.Register(
            new CoaxCommandDescriptor("session.send", "向已打开的会话追加一条用户消息", "session",
                [
                    new("sessionId", "string", true, "ACP sessionId 或本地标签 id"),
                    new("text", "string", true, "消息正文"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) =>
            {
                var id = args["sessionId"]!.GetValue<string>();
                var text = args["text"]!.GetValue<string>();
                var ok = await host.Ui.InvokeAsync(() => host.SuperagentSendMessageAsync(id, text)).ConfigureAwait(false);
                return ok ? CoaxCommandResult.Success(new JsonObject { ["sessionId"] = id, ["sent"] = true })
                          : CoaxCommandResult.Failure("SESSION_NOT_FOUND");
            });

        registry.Register(
            new CoaxCommandDescriptor("session.stop", "停止会话正在进行的回合", "session",
                [new("sessionId", "string", true, "ACP sessionId 或本地标签 id")],
                RequiresApproval: false, Destructive: false),
            async (args, _) =>
            {
                var id = args["sessionId"]!.GetValue<string>();
                var ok = await host.Ui.InvokeAsync(() => host.SuperagentStopTurnAsync(id)).ConfigureAwait(false);
                return ok ? CoaxCommandResult.Success(new JsonObject { ["sessionId"] = id, ["cancelled"] = true })
                          : CoaxCommandResult.Failure("SESSION_NOT_FOUND");
            });

        registry.Register(
            new CoaxCommandDescriptor("todo.list", "列出 TODO 元数据（不返回正文）", "todo",
                [
                    new("workspace", "string", true, "工作区路径或显示名"),
                    new("status", "string", false, "needs-you / pending / running / done / all（默认 needs-you）"),
                    new("limit", "int", false, "返回条数（1–50，默认 20）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) =>
            {
                var workspace = args["workspace"]!.GetValue<string>();
                var status = args["status"] is JsonValue s && s.TryGetValue<string>(out var text) ? text : "needs-you";
                var limit = args["limit"] is JsonValue value && value.TryGetValue<int>(out var n) ? n : 20;
                var path = await host.Ui.InvokeAsync(() => host.SuperagentResolveWorkspace(workspace)).ConfigureAwait(false);
                if (path is null) return CoaxCommandResult.Failure("WORKSPACE_NOT_FOUND");
                var rows = await host.Ui.InvokeAsync(
                    () => host.SuperagentListTodos(path, status, Math.Clamp(limit, 1, SuperagentTools.MaxTodos)))
                    .ConfigureAwait(false);
                var array = new JsonArray();
                foreach (var row in rows)
                {
                    array.Add((JsonNode)new JsonObject
                    {
                        ["id"] = row.Id,
                        ["title"] = row.Title,
                        ["status"] = row.Status,
                        ["updatedAt"] = row.UpdatedAt.ToString("O"),
                        ["blockedReason"] = row.BlockedReason,
                    });
                }
                return CoaxCommandResult.Success(new JsonObject { ["workspace"] = path, ["todos"] = array });
            });

        registry.Register(
            new CoaxCommandDescriptor("todo.create", "新建一条工作区 TODO（origin=agent，默认 Pending）", "todo",
                [
                    new("workspace", "string", true, "工作区路径或显示名"),
                    new("title", "string", false, "标题（与 body 至少一项非空）"),
                    new("body", "string", false, "正文（与 title 至少一项非空）"),
                    new("acceptance", "string", false, "验收说明"),
                    new("checksJson", "string", false,
                        "JSON 数组：{kind:\"command\",command,expectExit?} 或 " +
                        "{kind:\"fileContains\",path,pattern,expect?:\"present\"|\"absent\"}"),
                    new("order", "int", false, "排序号（默认追加末尾）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, ct) =>
            {
                var workspace = args["workspace"]!.GetValue<string>();
                var title = args["title"] is JsonValue t && t.TryGetValue<string>(out var titleText) ? titleText : null;
                var body = args["body"] is JsonValue b && b.TryGetValue<string>(out var bodyText) ? bodyText : null;
                var acceptance = args["acceptance"] is JsonValue a && a.TryGetValue<string>(out var acceptanceText)
                    ? acceptanceText
                    : null;
                var checksJson = args["checksJson"] is JsonValue c && c.TryGetValue<string>(out var checksText)
                    ? checksText
                    : null;
                var order = args["order"] is JsonValue o && o.TryGetValue<int>(out var orderNumber) ? orderNumber : (int?)null;
                return ToResult(await SuperagentTools.CreateTodoCoreAsync(host, workspace, title, body, acceptance,
                    checksJson, order, ct).ConfigureAwait(false));
            });

        registry.Register(
            new CoaxCommandDescriptor("automation.list", "只读列出自动作业（不返回 prompt/task/script 正文）", "automation",
                [
                    new("workspace", "string", false, "按工作区过滤"),
                    new("enabled", "bool", false, "按启用状态过滤"),
                    new("limit", "int", false, "返回条数（默认 100，最多 500）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, ct) =>
            {
                var workspace = args["workspace"] is JsonValue w && w.TryGetValue<string>(out var value) ? value : null;
                var enabled = args["enabled"] is JsonValue e && e.TryGetValue<bool>(out var flag) ? flag : (bool?)null;
                var limit = args["limit"] is JsonValue l && l.TryGetValue<int>(out var count)
                    ? count
                    : SuperagentTools.DefaultAutomationLimit;
                return ToResult(await SuperagentTools.ListAutomationsCoreAsync(host, workspace, enabled, limit, ct)
                    .ConfigureAwait(false));
            });

        registry.Register(
            new CoaxCommandDescriptor("automation.create", "新建自动化作业（默认启用、channels=[]）", "automation",
                [
                    new("workspace", "string", true, "工作区路径或显示名"),
                    new("name", "string", true, "作业名称"),
                    new("prompt", "string", true, "触发时发送的提示词"),
                    new("scheduleKind", "string", true, "cron / turn"),
                    new("cron", "string", false, "5 段 cron（scheduleKind=cron 时必填）"),
                    new("enabled", "bool", false, "是否启用（默认 true）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, ct) =>
            {
                var workspace = args["workspace"]!.GetValue<string>();
                var name = args["name"]!.GetValue<string>();
                var prompt = args["prompt"]!.GetValue<string>();
                var kind = args["scheduleKind"]!.GetValue<string>();
                var cron = args["cron"] is JsonValue c && c.TryGetValue<string>(out var value) ? value : null;
                var enabled = args["enabled"] is JsonValue e && e.TryGetValue<bool>(out var flag) ? flag : true;
                return ToResult(await SuperagentTools.CreateAutomationCoreAsync(host, workspace, name, prompt, kind,
                    cron, enabled, ct).ConfigureAwait(false));
            });
    }

    /// <summary>工具面与注册表共用同一套核心：结构化结果只换外壳，不复制逻辑。</summary>
    private static CoaxCommandResult ToResult(SuperagentOutcome outcome) =>
        outcome.Error is null
            ? CoaxCommandResult.Success(outcome.Data)
            : CoaxCommandResult.Failure(outcome.Error);
}
