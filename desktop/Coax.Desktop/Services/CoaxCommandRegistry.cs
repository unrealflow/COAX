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
            new CoaxCommandDescriptor("session.create", "在目标工作区新建会话并发送首条 prompt", "session",
                [
                    new("workspace", "string", true, "工作区路径或显示名"),
                    new("prompt", "string", true, "首条用户消息"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) =>
            {
                var workspace = args["workspace"]!.GetValue<string>();
                var prompt = args["prompt"]!.GetValue<string>();
                if (string.IsNullOrWhiteSpace(prompt)) return CoaxCommandResult.Failure("PROMPT_REQUIRED");
                // 与工具面共用同一限额（§1 每轮最多 1 个会话）。
                var allowed = await host.Ui.InvokeAsync(() => host.SuperagentCanCreateSession).ConfigureAwait(false);
                if (!allowed) return CoaxCommandResult.Failure("LIMIT_CREATE_SESSION");
                var created = await host.Ui.InvokeAsync(
                    () => host.SuperagentCreateSessionAsync(workspace, prompt)).ConfigureAwait(false);
                if (created is null) return CoaxCommandResult.Failure("SESSION_CREATE_FAILED");
                return CoaxCommandResult.Success(new JsonObject
                {
                    ["sessionId"] = created.SessionId,
                    ["localId"] = created.LocalId,
                    ["title"] = created.Title,
                    ["workspace"] = created.Workspace,
                });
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
    }
}
