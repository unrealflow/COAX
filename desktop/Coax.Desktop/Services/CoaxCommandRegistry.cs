using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Agent;
using Coax.Desktop.Services.Todo;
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

/// <summary>一条待用户裁决的命令审批请求（卡片展示用；参数已是脱敏摘要）。</summary>
/// <param name="Name">命令名（例如 <c>todo.create</c>）。</param>
/// <param name="Description">命令登记描述（一句话说明它做什么）。</param>
/// <param name="Reason">为什么需要授权：<c>requires_approval</c> / <c>destructive</c> / <c>argument_requires_approval</c>。</param>
/// <param name="Destructive">登记表标记的破坏性（卡片单独标出）。</param>
/// <param name="ArgsSummary"><see cref="CoaxCommandRegistry.Summarize"/> 的脱敏摘要，单值截断 120 字符。</param>
public sealed record CommandApprovalRequest(string Name, string Description, string Reason, bool Destructive,
    string ArgsSummary, string? OnApprove = null);

/// <summary>用户在审批卡上的裁决，以及等待通道的终止方式。</summary>
public enum CommandApprovalDecision
{
    /// <summary>用户点批准：本次调用以已授权身份继续执行。</summary>
    Approved,

    /// <summary>用户点拒绝：不执行，返回 <c>PERMISSION_DENIED</c>。</summary>
    Denied,

    /// <summary>超过 <see cref="CoaxCommandRegistry.ApprovalTimeout"/> 未决策：不执行，返回 <c>PERMISSION_TIMEOUT</c>。</summary>
    Timeout,

    /// <summary>回合被停止 / 卡片被关闭：不执行，返回 <c>PERMISSION_CANCELLED</c>。</summary>
    Cancelled,

    /// <summary>没有可展示审批卡的表面（窗口未装 Super 运行时）：按拒绝处理。</summary>
    Unavailable,
}

/// <summary>登记表统一返回：<c>{ok,data?,error?,message?,permission?}</c>。</summary>
public sealed record CoaxCommandResult(bool Ok, JsonNode? Data, string? Error, string? Permission,
    string? Message = null)
{
    public static CoaxCommandResult Success(JsonNode? data = null) => new(true, data, null, null);

    public static CoaxCommandResult Failure(string error, string? message = null) =>
        new(false, null, error, null, message);

    /// <summary>权限门禁结果：<c>permission</c> 区分 REQUIRED(_AUTO) / DENIED / TIMEOUT / CANCELLED。</summary>
    public static CoaxCommandResult PermissionGate(string permission, string? message = null) =>
        new(false, null, null, permission, message);

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["ok"] = Ok };
        if (Data is not null) json["data"] = Data.DeepClone();
        if (Error is not null) json["error"] = Error;
        if (Message is not null) json["message"] = Message;
        if (Permission is not null) json["permission"] = Permission;
        return json;
    }
}

/// <summary>
/// Agent 操作 Coax 的唯一注册表（设计文档 §3.7 / §4.2）：显式条目、参数校验、
/// UI 线程执行、审计与 <c>requiresApproval</c> 判定。禁止反射与动态调用。
/// </summary>
public sealed class CoaxCommandRegistry
{
    private sealed record Entry(CoaxCommandDescriptor Descriptor,
        Func<JsonObject, CancellationToken, Task<CoaxCommandResult>> Handler,
        Func<JsonObject, bool>? ApprovalPredicate = null);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly IUiDispatcher _ui;
    private readonly Action<string>? _audit;

    public CoaxCommandRegistry(IUiDispatcher ui, Action<string>? audit = null)
    {
        _ui = ui;
        _audit = audit;
    }

    /// <summary>
    /// 审批表面：需要授权的命令交给它弹卡并等待用户裁决；返回 null 表示本注册表没有可展示卡片的界面
    /// （单元测试 / 后台探针），此时按 fail-closed 直接返回 <c>PERMISSION_REQUIRED</c>。
    /// 生产装配点见 <c>MainWindowViewModel.EnsureSuperRuntime</c>（卡片落在 Super 会话流）。
    /// </summary>
    public Func<CommandApprovalRequest, CancellationToken, Task<CommandApprovalDecision>>? ApprovalHandler { get; set; }

    /// <summary>等待用户在卡上决策的上限（到点不执行并返回 <c>PERMISSION_TIMEOUT</c>）。</summary>
    public TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>当前 handler 是否运行在自动继续轮（R4 执行点门禁读它）。</summary>
    private volatile bool _handlerAutoContinue;

    /// <summary>自动轮 / 执行点门禁需要让会话流可见的可读提示（由窗口接到 Super 行集合）。</summary>
    public Action<string>? StreamNotice { get; set; }

    /// <summary>当前 handler 是否运行在自动继续轮。</summary>
    public bool IsAutoContinueHandler => _handlerAutoContinue;

    /// <summary>登记一条命令；重名直接拒绝（防止两处实现漂移）。</summary>
    /// <param name="approvalPredicate">可选的运行时审批谓词（在 UI 线程求值）：返回 true 表示本次参数需要用户授权。</param>
    public void Register(CoaxCommandDescriptor descriptor, Func<JsonObject, CancellationToken, Task<CoaxCommandResult>> handler,
        Func<JsonObject, bool>? approvalPredicate = null)
    {
        if (string.IsNullOrWhiteSpace(descriptor.Name))
            throw new ArgumentException("命令名不能为空", nameof(descriptor));
        if (!_entries.TryAdd(descriptor.Name, new Entry(descriptor, handler, approvalPredicate)))
            throw new InvalidOperationException("命令已登记：" + descriptor.Name);
    }

    public bool Contains(string name) => _entries.ContainsKey(name);

    public bool HasApprovalPredicate(string name) =>
        _entries.TryGetValue(name, out var entry) && entry.ApprovalPredicate is not null;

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
    /// 执行一条命令：参数校验 → 权限判定 → 用户授权（挂起等卡）→ UI 线程执行 → 审计。
    /// </summary>
    /// <param name="approved">true 表示本次调用已经过用户授权（授权后直接放行，用于重新执行 / 测试）。</param>
    /// <param name="autoContinue">自动继续轮：需要授权时一律不弹卡，返回 <c>PERMISSION_REQUIRED_AUTO</c>。</param>
    /// <param name="requestApproval">
    /// false 表示调用方明确不走审批卡（探针的非交互断言、单测）；需要授权时直接返回
    /// <c>PERMISSION_REQUIRED</c>。生产工具面与窗口注册表都保持 true。
    /// </param>
    public async Task<CoaxCommandResult> ExecuteAsync(string name, JsonObject? args, bool approved,
        CancellationToken ct = default, bool autoContinue = false, bool requestApproval = true)
    {
        if (!_entries.TryGetValue(name, out var entry))
            return CoaxCommandResult.Failure("UNKNOWN_COMMAND");

        if (Validate(entry.Descriptor, args) is { } validation)
            return CoaxCommandResult.Failure(validation);

        var payload = args?.DeepClone() as JsonObject ?? new JsonObject();

        // 门禁：入口卡只给立即生效的高风险动作（R3 / R4 立即执行）；自动化命令类参数走运行时谓词。
        var approvalReason = CommandApprovalPolicy.EntryReason(entry.Descriptor);
        if (approvalReason is null && entry.ApprovalPredicate is not null && !approved)
        {
            var predicate = entry.ApprovalPredicate;
            bool needsApproval;
            try
            {
                needsApproval = await _ui.InvokeAsync(() => predicate(payload)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 谓词查询目标失败时按需要授权处理（fail-closed）。
                needsApproval = true;
            }
            if (needsApproval)
                approvalReason = "argument_requires_approval";
        }

        var approvedByUser = false;
        if (approvalReason is not null && !approved)
        {
            var summary = Summarize(args);
            if (autoContinue)
            {
                // 自动轮不能自己批准自己：不弹卡、不询问，给专用错误码 + 可读消息与会话流提示。
                Audit(entry.Descriptor.Name, summary,
                    $"ok=False denied=true decision=auto reason={approvalReason} approved=False auto=True");
                var message = $"Auto-continue turn cannot approve {entry.Descriptor.Name}; it was not executed. " +
                              "Ask the user to run it interactively.";
                NotifyStream(message);
                return CoaxCommandResult.PermissionGate("PERMISSION_REQUIRED_AUTO", message);
            }
            if (!requestApproval || ApprovalHandler is not { } ask)
            {
                Audit(entry.Descriptor.Name, summary,
                    $"ok=False denied=true decision=denied reason={approvalReason} approved=False auto=False");
                return CoaxCommandResult.PermissionGate("PERMISSION_REQUIRED",
                    entry.Descriptor.Name + " requires approval and was not executed.");
            }

            var request = new CommandApprovalRequest(entry.Descriptor.Name, entry.Descriptor.Description,
                approvalReason, entry.Descriptor.Destructive, summary, entry.Descriptor.Description);
            var decision = await AskAsync(ask, request, ct).ConfigureAwait(false);
            if (decision != CommandApprovalDecision.Approved)
            {
                var code = decision switch
                {
                    CommandApprovalDecision.Timeout => "PERMISSION_TIMEOUT",
                    CommandApprovalDecision.Cancelled => "PERMISSION_CANCELLED",
                    _ => "PERMISSION_DENIED",
                };
                var terminal = code["PERMISSION_".Length..].ToLowerInvariant();
                Audit(entry.Descriptor.Name, summary,
                    $"ok=False denied=true decision={terminal} reason={approvalReason} " +
                    $"approved=False auto=False");
                return CoaxCommandResult.PermissionGate(code);
            }
            approvedByUser = true;
            approved = true;
        }

        var clock = Stopwatch.StartNew();
        CoaxCommandResult result;
        _handlerAutoContinue = autoContinue;
        try
        {
            result = await _ui.InvokeAsync(() => entry.Handler(payload, ct)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = CoaxCommandResult.Failure("EXEC_FAILED: " + ex.Message);
        }
        finally
        {
            _handlerAutoContinue = false;
        }
        Audit(entry.Descriptor.Name, Summarize(args),
            $"ok={result.Ok} approved={approved} auto={autoContinue} " +
            (approvedByUser ? "decision=approved " : "") +
            (approvalReason is null ? "" : $"reason={approvalReason} ") +
            $"ms={clock.ElapsedMilliseconds}");
        return result;
    }

    /// <summary>
    /// R4 执行点授权：延后执行的代码（TODO 验证命令等）在真正运行前走同一张卡、同一套超时 / 取消 /
    /// 自动轮语义与审计（reason=execution_gate），而不是在写入配置的时刻卡。
    /// </summary>
    public async Task<CoaxCommandResult> RequestExecutionApprovalAsync(string name, string description,
        string argsSummary, CancellationToken ct = default)
    {
        var summary = string.IsNullOrEmpty(argsSummary) ? "{}" : argsSummary;
        const string reason = CommandApprovalPolicy.ExecutionReason;
        if (_handlerAutoContinue)
        {
            Audit(name, summary,
                $"ok=False denied=true decision=auto reason={reason} approved=False auto=True");
            var message = $"Auto-continue turn cannot approve deferred execution ({description}); it was not executed. " +
                          "Ask the user to run it interactively.";
            NotifyStream(message);
            return CoaxCommandResult.PermissionGate("PERMISSION_REQUIRED_AUTO", message);
        }
        if (ApprovalHandler is not { } ask)
        {
            Audit(name, summary,
                $"ok=False denied=true decision=denied reason={reason} approved=False auto=False");
            return CoaxCommandResult.PermissionGate("PERMISSION_REQUIRED",
                "Deferred execution requires approval and no approval surface is available.");
        }
        var request = new CommandApprovalRequest(name, description, reason, false, summary, description);
        var decision = await AskAsync(ask, request, ct).ConfigureAwait(false);
        if (decision != CommandApprovalDecision.Approved)
        {
            var code = decision switch
            {
                CommandApprovalDecision.Timeout => "PERMISSION_TIMEOUT",
                CommandApprovalDecision.Cancelled => "PERMISSION_CANCELLED",
                _ => "PERMISSION_DENIED",
            };
            var terminal = code["PERMISSION_".Length..].ToLowerInvariant();
            Audit(name, summary,
                $"ok=False denied=true decision={terminal} reason={reason} approved=False auto=False");
            return CoaxCommandResult.PermissionGate(code, "Deferred execution was not approved; nothing was run.");
        }
        Audit(name, summary, $"ok=True approved=True decision=approved reason={reason} ms=0");
        return CoaxCommandResult.Success();
    }

    /// <summary>把门禁提示送进会话流（可选）；实现异常不影响门禁结论。</summary>
    private void NotifyStream(string message)
    {
        try { StreamNotice?.Invoke(message); }
        catch (Exception) { /* 提示失败不改变门禁 */ }
    }

    /// <summary>
    /// 对不经过命令注册表登记的工具调用（Super 的文件写 / shell_command 等）做同一套审批门禁：
    /// 卡片落在 Super 会话流，等待、超时、取消与审计口径与 <see cref="ExecuteAsync"/> 一致。
    /// </summary>
    public async Task<CoaxCommandResult> RequestToolApprovalAsync(string name, string description, string argsSummary,
        bool destructive, bool autoContinue, CancellationToken ct = default)
    {
        var summary = string.IsNullOrEmpty(argsSummary) ? "{}" : argsSummary;
        const string reason = "tool_call";
        if (autoContinue)
        {
            Audit(name, summary, $"ok=False denied=true decision=auto reason={reason} approved=False auto=True");
            return CoaxCommandResult.PermissionGate("PERMISSION_REQUIRED_AUTO");
        }
        if (ApprovalHandler is not { } ask)
        {
            Audit(name, summary, $"ok=False denied=true decision=denied reason={reason} approved=False auto=False");
            return CoaxCommandResult.PermissionGate("PERMISSION_REQUIRED");
        }
        var request = new CommandApprovalRequest(name, description, reason, destructive, summary);
        var decision = await AskAsync(ask, request, ct).ConfigureAwait(false);
        if (decision != CommandApprovalDecision.Approved)
        {
            var code = decision switch
            {
                CommandApprovalDecision.Timeout => "PERMISSION_TIMEOUT",
                CommandApprovalDecision.Cancelled => "PERMISSION_CANCELLED",
                _ => "PERMISSION_DENIED",
            };
            var terminal = code["PERMISSION_".Length..].ToLowerInvariant();
            Audit(name, summary,
                $"ok=False denied=true decision={terminal} reason={reason} approved=False auto=False");
            return CoaxCommandResult.PermissionGate(code);
        }
        Audit(name, summary, "ok=True approved=True decision=approved");
        return CoaxCommandResult.Success();
    }

    /// <summary>
    /// 等待用户在卡上裁决：超时与回合取消都通过链接令牌终止等待，命令不执行。
    /// 截止时间到点而回合本身仍在跑时归为超时（卡已被 <see cref="ApprovalHandler"/> 收口为不可点）。
    /// </summary>
    private async Task<CommandApprovalDecision> AskAsync(
        Func<CommandApprovalRequest, CancellationToken, Task<CommandApprovalDecision>> ask,
        CommandApprovalRequest request, CancellationToken ct)
    {
        // 两个来源分开记：回合取消走 ct，截止时间走 expiry，裁决时才能给出可区分的码。
        using var expiry = new CancellationTokenSource(ApprovalTimeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        CommandApprovalDecision decision;
        try
        {
            decision = await ask(request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            decision = CommandApprovalDecision.Cancelled;
        }
        catch (Exception)
        {
            // 审批表面异常按拒绝处理（fail-closed），不把异常抛给模型侧工具调用。
            decision = CommandApprovalDecision.Unavailable;
        }
        if (decision == CommandApprovalDecision.Cancelled && !ct.IsCancellationRequested &&
            expiry.IsCancellationRequested)
            decision = CommandApprovalDecision.Timeout;
        return decision;
    }

    private void Audit(string name, string summary, string tail) =>
        _audit?.Invoke($"coax.command name={name} args={summary} {tail}");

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
            // 摘要里的值一律按字符串落：字符串不再二次编码（卡片上能直接读），
            // 对象 / 数组取其 JSON 文本，单值截断 120 字符。
            var raw = pair.Value switch
            {
                JsonValue value when value.TryGetValue<string>(out var text) => text,
                JsonValue value => value.ToJsonString(SummarizeOptions),
                null => "null",
                var node => node.ToJsonString(SummarizeOptions),
            };
            copy[key] = raw.Length <= 120 ? raw : raw[..120] + "…";
        }
        return copy.ToJsonString(SummarizeOptions);
    }

    // ───────────────────────────── 首批 P0 免费命令 ─────────────────────────────

    /// <summary>登记本批（P0）会话与 TODO 只读命令；handler 复用窗口的 Agent 工具宿主。</summary>
    public static void RegisterAgentP0(CoaxCommandRegistry registry, IAgentToolHost host)
    {
        registry.Register(
            new CoaxCommandDescriptor("workspace.list", "列出工作区", "workspace",
                [], RequiresApproval: false, Destructive: false),
            async (_, ct) =>
            {
                var rows = await host.Ui.InvokeAsync(host.AgentListWorkspaces).ConfigureAwait(false);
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
                var path = await host.Ui.InvokeAsync(() => host.AgentResolveWorkspace(workspace)).ConfigureAwait(false);
                if (path is null) return CoaxCommandResult.Failure("WORKSPACE_NOT_FOUND");
                var rows = await host.Ui.InvokeAsync(
                    () => host.AgentListRecentSessions(path, Math.Clamp(limit, 1, 20))).ConfigureAwait(false);
                var array = new JsonArray();
                foreach (var row in rows)
                {
                    array.Add((JsonNode)new JsonObject
                    {
                        ["id"] = row.Id,
                        ["title"] = row.Title,
                        ["updatedAt"] = row.UpdatedAt.ToString("O"),
                        // 运行时状态是 Super 判断「继续 / 新开」的依据，别名 list_recent_sessions 与命令面共用。
                        ["busy"] = row.Busy,
                        ["unread"] = row.Unread,
                        ["status"] = row.Status,
                    });
                }
                return CoaxCommandResult.Success(new JsonObject { ["workspace"] = path, ["sessions"] = array });
            });

        registry.Register(
            new CoaxCommandDescriptor("session.create", "在目标工作区新建会话并发送整理后的 task（真实用户回合）", "session",
                [
                    new("workspace", "string", true, "工作区路径或显示名"),
                    new("task", "string", true,
                        "由 Coordinator 整理的可执行任务说明（目标 / 范围 / 验收 / 约束）；可引用用户原文但不得只做转发"),
                    new("todoId", "string", false,
                        "绑定该 TODO（仅 Pending / Paused）：认领后由本会话执行，完成后在会话内 todo_complete 提交完成申请，由 Coordinator 验证后才算完成"),
                ], RequiresApproval: false, Destructive: false),
            async (args, ct) =>
            {
                var workspace = args["workspace"]!.GetValue<string>();
                var task = args["task"]!.GetValue<string>();
                var todoId = args["todoId"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
                // 与工具面共用同一实现：限额、TASK_COPY_REJECTED 与 TODO 认领都在核心里。
                return ToResult(await AgentTools.CreateSessionCoreAsync(host, workspace, task, todoId, ct)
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
                var ok = await host.Ui.InvokeAsync(() => host.AgentSendMessageAsync(id, text)).ConfigureAwait(false);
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
                var ok = await host.Ui.InvokeAsync(() => host.AgentStopTurnAsync(id)).ConfigureAwait(false);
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
                var path = await host.Ui.InvokeAsync(() => host.AgentResolveWorkspace(workspace)).ConfigureAwait(false);
                if (path is null) return CoaxCommandResult.Failure("WORKSPACE_NOT_FOUND");
                var rows = await host.Ui.InvokeAsync(
                    () => host.AgentListTodos(path, status, Math.Clamp(limit, 1, AgentTools.MaxTodos)))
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
                return ToResult(await AgentTools.CreateTodoCoreAsync(host, workspace, title, body, acceptance,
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
                    : AgentTools.DefaultAutomationLimit;
                return ToResult(await AgentTools.ListAutomationsCoreAsync(host, workspace, enabled, limit, ct)
                    .ConfigureAwait(false));
            });

        registry.Register(
            new CoaxCommandDescriptor("automation.create", "新建自动化作业（默认启用、channels=[]）", "automation",
                [
                    new("workspace", "string", true, "工作区路径或显示名；@super（仅 cron）/ @all（仅 Primary turn）"),
                    new("name", "string", true, "作业名称"),
                    new("prompt", "string", false, "触发时发送的提示词（脚本 / 任务作业可为空）"),
                    new("scheduleKind", "string", true, "cron / turn"),
                    new("cron", "string", false, "5 段 cron（scheduleKind=cron 时必填）"),
                    new("enabled", "bool", false, "是否启用（默认 true）"),
                    new("channels", "array", false, "飞书渠道名数组（空 = 不推送；* / @all = 全部启用渠道）"),
                    new("action", "string", false, "prompt / jobToggle（默认 prompt）"),
                    new("targetJobId", "string", false, "action=jobToggle 时的目标 @all turn 作业 id"),
                    new("targetEnabled", "bool", false, "action=jobToggle 时 true 打开 / false 关闭"),
                    new("precheck", "string", false, "前置检查命令（非零退出时本次不投递）"),
                    new("task", "string", false, "任务提示（与 script 二选一）"),
                    new("script", "string", false, "脚本路径"),
                    new("input", "string", false, "脚本输入：none / primaryOutput（默认 none）"),
                    new("reuseSession", "bool", false, "提醒直接续到当前会话"),
                    new("missedRunGraceMinutes", "int", false, "错点宽限分钟（0 = 直接跳过）"),
                    new("runAgent", "bool", false, "脚本跑完后交给 agent 分析"),
                    new("agentPrompt", "string", false, "agent 段提示词模板"),
                    new("agentTimeoutMs", "int", false, "agent 段超时毫秒"),
                ], RequiresApproval: false, Destructive: false),
            async (args, ct) =>
            {
                var workspace = args["workspace"]!.GetValue<string>();
                var name = args["name"]!.GetValue<string>();
                var prompt = Text(args, "prompt") ?? "";
                var kind = args["scheduleKind"]!.GetValue<string>();
                var cron = args["cron"] is JsonValue c && c.TryGetValue<string>(out var value) ? value : null;
                var enabled = args["enabled"] is JsonValue e && e.TryGetValue<bool>(out var flag) ? flag : true;
                var channels = Channels(args);
                return ToResult(await AgentTools.CreateAutomationCoreAsync(host, workspace, name, prompt, kind,
                    cron, enabled, channels, Text(args, "action"), Text(args, "targetJobId"),
                    Bool(args, "targetEnabled"), AutomationFields(args), ct).ConfigureAwait(false));
            }, args => AutomationCreateNeedsApproval(host, args));
    }

    // ───────────────────────────── P1：免费命令面（B2） ─────────────────────────────

    /// <summary>
    /// 登记 B2 的 P1 免费命令：会话、Automation、工作流、TODO 写操作与聊天动作。
    /// 参数校验由注册表前缀完成，handler 只负责目标存在性与 UI 线程封送。
    /// </summary>
    public static void RegisterAgentP1(CoaxCommandRegistry registry, IAgentCommandHost host)
    {
        registry.Register(
            new CoaxCommandDescriptor("context.compact", "压缩 Coordinator 上下文（与自动压缩同一策略）", "context",
                [], RequiresApproval: false, Destructive: false),
            async (_, ct) => ToResult(await host.CompactContextAsync(ct).ConfigureAwait(false)));

        // ── 会话 ──
        registry.Register(
            new CoaxCommandDescriptor("session.activate", "切换到已打开会话；未打开时从历史载入", "session",
                [
                    new("workspace", "string", true, "工作区路径或显示名"),
                    new("sessionId", "string", true, "ACP sessionId 或本地标签 id"),
                    new("replay", "bool", false, "未打开时是否回放历史（默认 false = 续会）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.SessionActivateAsync(
                Text(args, "workspace")!, Text(args, "sessionId")!, Bool(args, "replay") ?? false)
                .ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("session.close", "关闭会话（终止 ACP 进程并释放运行时）", "session",
                [
                    new("sessionId", "string", true, "ACP sessionId 或本地标签 id"),
                    new("workspace", "string", false, "工作区（跨工作区关闭时）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.SessionCloseAsync(
                Text(args, "workspace"), Text(args, "sessionId")!).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("session.rename", "重命名磁盘会话标题", "session",
                [
                    new("workspace", "string", true, "会话所属工作区"),
                    new("sessionId", "string", true, "ACP sessionId"),
                    new("title", "string", true, "新标题"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.SessionRenameAsync(
                Text(args, "workspace")!, Text(args, "sessionId")!, Text(args, "title")!).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("session.pin", "置顶 / 取消置顶会话（省略 pinned 则切换）", "session",
                [
                    new("sessionId", "string", true, "ACP sessionId"),
                    new("workspace", "string", false, "会话所属工作区（默认当前）"),
                    new("pinned", "bool", false, "true 置顶 / false 取消；省略则切换"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.SessionSetPinnedAsync(
                Text(args, "workspace"), Text(args, "sessionId")!, Bool(args, "pinned")).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("session.delete", "删除磁盘会话目录（不可恢复）", "session",
                [
                    new("workspace", "string", true, "会话所属工作区"),
                    new("sessionId", "string", true, "ACP sessionId"),
                ], RequiresApproval: true, Destructive: true),
            async (args, _) => ToResult(await host.SessionDeleteAsync(
                Text(args, "workspace")!, Text(args, "sessionId")!).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("session.restore", "从磁盘恢复历史会话（回放或续会）", "session",
                [
                    new("workspace", "string", true, "会话所属工作区"),
                    new("sessionId", "string", true, "ACP sessionId"),
                    new("replay", "bool", false, "true 回放历史（默认），false 免重放续会"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.SessionRestoreAsync(
                Text(args, "workspace")!, Text(args, "sessionId")!, Bool(args, "replay") ?? true)
                .ConfigureAwait(false)));

        // ── Automation ──
        // 宿主 TODO 的 fileContains 按字面量匹配（TodoEvidenceVerifier.Matches）：固定字符串 automation\.get 保留在此。
        registry.Register(
            new CoaxCommandDescriptor("automation.get", "读取单条作业的完整字段（含 prompt / task / script 正文）", "automation",
                [
                    new("id", "string", true, "作业 id"),
                    new("workspace", "string", false, "按工作区消歧（默认全部中查找）"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.AutomationGet(
                Text(args, "id")!, Text(args, "workspace")))));

        registry.Register(
            new CoaxCommandDescriptor("automation.logs",
                "读取单条作业最近的跳过 / 失败原因（precheck 非零、错过宽限等）与最近一次执行日志尾部",
                "automation",
                [
                    new("id", "string", true, "作业 id"),
                    new("workspace", "string", false, "按工作区消歧（默认全部中查找）"),
                    new("limit", "int", false, "最多返回的跳过记录数（默认 20，上限 200）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.AutomationLogsAsync(
                Text(args, "id")!, Text(args, "workspace"), Int(args, "limit") ?? 20).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("config.read",
                "读取宿主配置：仅 ~/.chatacp 下 cron.json / coax-channels.jsonc / coax-mail.jsonc / coax-mail-rules.jsonc；凭据与 webhook 脱敏",
                "config",
                [new("target", "string", true, "cron.json / coax-channels.jsonc / mail / mail-rules")],
                RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.ConfigRead(Text(args, "target")!))));

        registry.Register(
            new CoaxCommandDescriptor("automation.edit",
                "编辑自动化作业（省略字段保持原值）。注意：workspace 只用于定位作业；" +
                "改目标工作区用 target（@super 仅 cron，@all 仅 Primary turn，或已登记工作区路径），不传保持原目标",
                "automation",
                [
                    new("id", "string", true, "作业 id"),
                    new("workspace", "string", false, "定位作业的工作区（默认全部中查找；不是改目标）"),
                    new("target", "string", false, "改目标工作区：@super / @all / 已登记工作区路径或显示名"),
                    new("name", "string", false, "名称"),
                    new("prompt", "string", false, "提示词（传空串清除；存在 task / script 时可为空）"),
                    new("cron", "string", false, "5 段 cron"),
                    new("scheduleKind", "string", false, "cron / turn"),
                    new("enabled", "bool", false, "启用状态"),
                    new("channels", "array", false, "飞书渠道名数组（传 [] 清空 = 不推送；省略保持原值）"),
                    new("precheck", "string", false, "前置检查命令（传空串清除）"),
                    new("task", "string", false, "任务提示（传空串清除）"),
                    new("script", "string", false, "脚本路径（传空串清除）"),
                    new("input", "string", false, "脚本输入：none / primaryOutput（传空串清除）"),
                    new("reuseSession", "bool", false, "提醒直接续到当前会话"),
                    new("missedRunGraceMinutes", "int", false, "错点宽限分钟（0 = 直接跳过）"),
                    new("runAgent", "bool", false, "脚本跑完后交给 agent 分析"),
                    new("agentPrompt", "string", false, "agent 段提示词模板（传空串清除）"),
                    new("agentTimeoutMs", "int", false, "agent 段超时毫秒（<=0 清除）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.AutomationEditAsync(new AgentAutomationEdit(
                Text(args, "id")!, Text(args, "workspace"), Text(args, "name"), Text(args, "prompt"),
                Text(args, "cron"), Text(args, "scheduleKind"), Bool(args, "enabled"),
                Target: Text(args, "target"), Channels: Channels(args),
                Precheck: Text(args, "precheck"), Task: Text(args, "task"), Script: Text(args, "script"),
                Input: Text(args, "input"), ReuseSession: Bool(args, "reuseSession"),
                MissedRunGraceMinutes: Int(args, "missedRunGraceMinutes"), RunAgent: Bool(args, "runAgent"),
                AgentPrompt: Text(args, "agentPrompt"), AgentTimeoutMs: Int(args, "agentTimeoutMs")))
                .ConfigureAwait(false)), args => AutomationEditNeedsApproval(host, args));

        registry.Register(
            new CoaxCommandDescriptor("automation.delete", "删除自动化作业", "automation",
                [
                    new("id", "string", true, "作业 id"),
                    new("workspace", "string", false, "作业所属工作区"),
                ], RequiresApproval: true, Destructive: true),
            async (args, _) => ToResult(await host.AutomationDeleteAsync(
                Text(args, "id")!, Text(args, "workspace")).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("automation.enable", "启停自动化作业", "automation",
                [
                    new("id", "string", true, "作业 id"),
                    new("workspace", "string", false, "作业所属工作区"),
                    new("enabled", "bool", true, "true 启用 / false 停用"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.AutomationSetEnabledAsync(
                Text(args, "id")!, Text(args, "workspace"), Bool(args, "enabled")!.Value).ConfigureAwait(false)),
            args => Bool(args, "enabled") == true && AutomationJobNeedsApproval(host, args));

        registry.Register(
            new CoaxCommandDescriptor("automation.run", "立即触发一次自动化作业（不改下次计划）", "automation",
                [
                    new("id", "string", true, "作业 id"),
                    new("workspace", "string", false, "作业所属工作区"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.AutomationRunAsync(
                Text(args, "id")!, Text(args, "workspace")).ConfigureAwait(false)),
            args => AutomationJobNeedsApproval(host, args));

        registry.Register(
            new CoaxCommandDescriptor("automation.validate", "校验自动化作业字段（不落盘）", "automation",
                [
                    new("id", "string", false, "已有作业 id（省略则校验传入字段）"),
                    new("workspace", "string", false, "作业所属工作区"),
                    new("name", "string", false, "名称"),
                    new("prompt", "string", false, "提示词"),
                    new("cron", "string", false, "5 段 cron"),
                    new("scheduleKind", "string", false, "cron / turn"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.AutomationValidateAsync(
                Text(args, "id"), Text(args, "workspace"), Text(args, "name"), Text(args, "prompt"),
                Text(args, "cron"), Text(args, "scheduleKind")).ConfigureAwait(false)));

        // ── 通知渠道（飞书） ──
        registry.Register(
            new CoaxCommandDescriptor("notification.channels.list", "列出飞书渠道（名称 / 类型 / 端点摘要）", "notification",
                [], RequiresApproval: false, Destructive: false),
            (_, _) => Task.FromResult(ToResult(host.NotificationChannelsList())));

        registry.Register(
            new CoaxCommandDescriptor("notification.channels.upsert", "新增 / 更新飞书渠道（省略字段保持原值）", "notification",
                [
                    new("name", "string", true, "渠道名（键）"),
                    new("domain", "string", false, "feishu / lark"),
                    new("webhook", "string", false, "Webhook 地址"),
                    new("signSecret", "string", false, "Webhook 签名密钥"),
                    new("chatId", "string", false, "群 chatId"),
                    new("appId", "string", false, "OpenAPI appId"),
                    new("appSecret", "string", false, "OpenAPI appSecret"),
                    new("enabled", "bool", false, "启用状态"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.NotificationChannelUpsert(
                Text(args, "name")!, Text(args, "domain"), Text(args, "webhook"), Text(args, "signSecret"),
                Text(args, "chatId"), Text(args, "appId"), Text(args, "appSecret"), Bool(args, "enabled")))));

        registry.Register(
            new CoaxCommandDescriptor("notification.channels.delete", "删除飞书渠道", "notification",
                [new("name", "string", true, "渠道名")], RequiresApproval: true, Destructive: true),
            (args, _) => Task.FromResult(ToResult(host.NotificationChannelDelete(Text(args, "name")!))));

        registry.Register(
            new CoaxCommandDescriptor("notification.channels.test", "向指定飞书渠道发测试卡片", "notification",
                [new("name", "string", true, "渠道名")], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.NotificationChannelTestAsync(Text(args, "name")!)
                .ConfigureAwait(false)));

        // ── 工作流 ──
        registry.Register(
            new CoaxCommandDescriptor("workflow.list", "列出脚本库（名称 / 存储 / 状态）", "workflow",
                [
                    new("workspace", "string", false, "工作区（默认当前）"),
                    new("storage", "string", false, "global / workspace"),
                    new("filter", "string", false, "名称或路径过滤"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.WorkflowList(
                Text(args, "workspace"), Text(args, "storage"), Text(args, "filter")))));

        registry.Register(
            new CoaxCommandDescriptor("workflow.run", "运行脚本", "workflow",
                [
                    new("name", "string", true, "脚本名（Stem）"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                    new("input", "string", false, "输入正文"),
                ], RequiresApproval: true, Destructive: false),
            async (args, _) => ToResult(await host.WorkflowRunAsync(
                Text(args, "workspace"), Text(args, "name")!, Text(args, "input")).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("workflow.wait", "等待工作流结束", "workflow",
                [
                    new("name", "string", true, "脚本名"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                    new("timeoutMs", "int", false, "超时毫秒（默认 30000）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.WorkflowWaitAsync(
                Text(args, "workspace"), Text(args, "name")!, Int(args, "timeoutMs") ?? 30_000)
                .ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("workflow.stop", "请求停止工作流", "workflow",
                [
                    new("name", "string", true, "脚本名"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.WorkflowStop(
                Text(args, "workspace"), Text(args, "name")!))));

        registry.Register(
            new CoaxCommandDescriptor("workflow.create", "新建脚本", "workflow",
                [
                    new("name", "string", true, "脚本名"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                    new("storage", "string", false, "global / workspace / auto"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.WorkflowCreate(
                Text(args, "workspace"), Text(args, "name")!, Text(args, "storage")))));

        registry.Register(
            new CoaxCommandDescriptor("workflow.import", "从 .rhai 文件导入脚本（文件须在已注册工作区内）", "workflow",
                [
                    new("path", "string", true, "脚本文件绝对路径（须在该工作区内）"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.WorkflowImport(
                Text(args, "workspace"), Text(args, "path")!))));

        registry.Register(
            new CoaxCommandDescriptor("workflow.export", "导出脚本到文件", "workflow",
                [
                    new("name", "string", true, "脚本名"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.WorkflowExport(
                Text(args, "workspace"), Text(args, "name")!))));

        registry.Register(
            new CoaxCommandDescriptor("workflow.rename", "重命名脚本", "workflow",
                [
                    new("name", "string", true, "当前脚本名"),
                    new("newName", "string", true, "新脚本名"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.WorkflowRename(
                Text(args, "workspace"), Text(args, "name")!, Text(args, "newName")!))));

        registry.Register(
            new CoaxCommandDescriptor("workflow.delete", "删除脚本", "workflow",
                [
                    new("name", "string", true, "脚本名"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                ], RequiresApproval: true, Destructive: true),
            (args, _) => Task.FromResult(ToResult(host.WorkflowDelete(
                Text(args, "workspace"), Text(args, "name")!))));

        registry.Register(
            new CoaxCommandDescriptor("workflow.validate", "校验脚本（语法 / 元数据 / 工具名）", "workflow",
                [
                    new("name", "string", true, "脚本名"),
                    new("workspace", "string", false, "工作区（默认当前）"),
                    new("deep", "bool", false, "深度校验（默认 true）"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.WorkflowValidate(
                Text(args, "workspace"), Text(args, "name")!, Bool(args, "deep") ?? true))));

        // ── TODO ──
        registry.Register(
            new CoaxCommandDescriptor("todo.get", "读取单条 TODO 详情（正文 / 验收 / 检查项 / 证据 / 交接 / 最近事件）", "todo",
                [
                    new("workspace", "string", true, "工作区"),
                    new("id", "string", true, "TODO id"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoGet(
                Text(args, "workspace")!, Text(args, "id")!))));

        registry.Register(
            new CoaxCommandDescriptor("todo.complete",
                "确认 TODO 完成（Coordinator 专用）：对待验证（review）条目按机器检查项优先、" +
                "否则复核执行会话提交的证据，通过才置 Done 并记录验证者；无检查项且无申请返回 TODO_NO_EVIDENCE，" +
                "检查失败返回 TODO_CHECK_FAILED（退回待处理或按上限阻塞）",
                "todo",
                [
                    new("workspace", "string", true, "工作区"),
                    new("id", "string", true, "TODO id"),
                    new("summary", "string", false, "完成说明（写入事件与摘要）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, ct) => ToResult(await host.TodoCompleteAsync(
                Text(args, "workspace")!, Text(args, "id")!, Text(args, "summary"), ct).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("todo.edit", "编辑 TODO（省略字段保持原值）", "todo",
                [
                    new("workspace", "string", true, "工作区"),
                    new("id", "string", true, "TODO id"),
                    new("title", "string", false, "标题"),
                    new("body", "string", false, "正文"),
                    new("acceptance", "string", false, "验收说明"),
                    new("checksJson", "string", false, "检查项 JSON 数组"),
                    new("order", "int", false, "排序号"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoEdit(
                Text(args, "workspace")!, Text(args, "id")!, Text(args, "title"), Text(args, "body"),
                Text(args, "acceptance"), Text(args, "checksJson"), Int(args, "order")))));

        registry.Register(
            new CoaxCommandDescriptor("todo.delete", "删除 TODO（任意状态，含已完成 / 待做 / 阻塞）", "todo",
                [new("workspace", "string", true, "工作区"), new("id", "string", true, "TODO id")],
                RequiresApproval: true, Destructive: true),
            (args, _) => Task.FromResult(ToResult(host.TodoDelete(
                Text(args, "workspace")!, Text(args, "id")!))));

        registry.Register(
            new CoaxCommandDescriptor("todo.pause", "暂停 TODO", "todo",
                [
                    new("workspace", "string", true, "工作区"),
                    new("id", "string", true, "TODO id"),
                    new("reason", "string", false, "暂停原因"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoPause(
                Text(args, "workspace")!, Text(args, "id")!, Text(args, "reason")))));

        registry.Register(
            new CoaxCommandDescriptor("todo.resume", "恢复 TODO 到 Pending（暂停 / 阻塞 / 失败）", "todo",
                [new("workspace", "string", true, "工作区"), new("id", "string", true, "TODO id")],
                RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoResume(
                Text(args, "workspace")!, Text(args, "id")!))));

        registry.Register(
            new CoaxCommandDescriptor("todo.retry", "重试 TODO（与恢复同义）", "todo",
                [new("workspace", "string", true, "工作区"), new("id", "string", true, "TODO id")],
                RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoResume(
                Text(args, "workspace")!, Text(args, "id")!))));

        registry.Register(
            new CoaxCommandDescriptor("todo.cancel", "取消 TODO", "todo",
                [new("workspace", "string", true, "工作区"), new("id", "string", true, "TODO id")],
                RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoCancel(
                Text(args, "workspace")!, Text(args, "id")!))));

        registry.Register(
            new CoaxCommandDescriptor("todo.move", "上移 / 下移 TODO 排序", "todo",
                [
                    new("workspace", "string", true, "工作区"),
                    new("id", "string", true, "TODO id"),
                    new("direction", "string", true, "up / down"),
                    new("steps", "int", false, "移动格数（默认 1）"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoMove(
                Text(args, "workspace")!, Text(args, "id")!, Text(args, "direction")!, Int(args, "steps") ?? 1))));

        registry.Register(
            new CoaxCommandDescriptor("todo.open", "打开 TODO 页面", "todo",
                [new("workspace", "string", false, "工作区（默认当前）")],
                RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoOpen(Text(args, "workspace")))));

        // ── 聊天 ──
        registry.Register(
            new CoaxCommandDescriptor("chat.edit", "把最近一条用户 / 助手消息放回输入框（或返回正文）", "chat",
                [
                    new("target", "string", false, "user / assistant（默认 user）"),
                    new("text", "string", false, "替换后的正文；省略只读取"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.ChatEdit(Text(args, "text"), Text(args, "target")))));

        registry.Register(
            new CoaxCommandDescriptor("chat.replay", "原样重发当前会话最近一条用户消息", "chat",
                [], RequiresApproval: false, Destructive: false),
            async (_, _) => ToResult(await host.ChatReplayAsync().ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("chat.copy", "复制当前会话最近一条消息 / 工具输出到剪贴板并返回正文", "chat",
                [new("target", "string", false, "user / assistant / tool（默认 assistant）")],
                RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.ChatCopyAsync(Text(args, "target")).ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("chat.keep", "保留当前会话全部未应用的变更", "chat",
                [], RequiresApproval: false, Destructive: false),
            async (_, _) => ToResult(await host.ChatKeepAsync().ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("chat.undo", "撤销当前会话全部未应用的变更", "chat",
                [], RequiresApproval: false, Destructive: false),
            async (_, _) => ToResult(await host.ChatUndoAsync().ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("chat.diff", "打开变更 diff（省略 file 取第一条未决）", "chat",
                [new("file", "string", false, "文件路径")],
                RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.ChatDiff(Text(args, "file")))));

        registry.Register(
            new CoaxCommandDescriptor("chat.accept-hunk", "把变更的 hunk 标为已接受（省略 index 处理该文件全部 hunk）", "chat",
                [
                    new("file", "string", false, "文件路径（默认第一条未决变更）"),
                    new("index", "int", false, "hunk 序号（从 0 开始）"),
                ], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.ChatAcceptHunk(Text(args, "file"), Int(args, "index")))));

        registry.Register(
            new CoaxCommandDescriptor("chat.reject-hunk", "拒绝（撤回）变更的 hunk（省略 index 处理该文件全部 hunk）", "chat",
                [
                    new("file", "string", false, "文件路径（默认第一条未决变更）"),
                    new("index", "int", false, "hunk 序号（从 0 开始）"),
                ], RequiresApproval: true, Destructive: true),
            async (args, _) => ToResult(await host.ChatRejectHunkAsync(Text(args, "file"), Int(args, "index"))
                .ConfigureAwait(false)));

        registry.Register(
            new CoaxCommandDescriptor("chat.clear-selection", "清空会话流文本选区", "chat",
                [], RequiresApproval: false, Destructive: false),
            (_, _) => Task.FromResult(ToResult(host.ChatClearSelection())));

        registry.Register(
            new CoaxCommandDescriptor("todo.autopilot", "开启 / 关闭 TODO 自动驾驶（写 agents.json todoAutopilot.enabled）", "todo",
                [new("enabled", "bool", true, "是否开启")], RequiresApproval: false, Destructive: false),
            (args, _) => Task.FromResult(ToResult(host.TodoSetAutopilot(Bool(args, "enabled") ?? false))));

        registry.Register(
            new CoaxCommandDescriptor("automation.refresh", "刷新自动化页数据（跨工作区作业列表）", "automation",
                [], RequiresApproval: false, Destructive: false),
            (_, _) => Task.FromResult(ToResult(host.AutomationRefresh())));

        registry.Register(
            new CoaxCommandDescriptor("session.search", "跨工作区按标题 / 会话 id 搜索会话（只读摘要）", "session",
                [
                    new("query", "string", true, "搜索词（至少 2 个字符）"),
                    new("workspace", "string", false, "只搜该工作区（默认全部已登记工作区）"),
                    new("limit", "int", false, "最多返回条数（默认 10，上限 50）"),
                ], RequiresApproval: false, Destructive: false),
            async (args, _) => ToResult(await host.SessionSearchAsync(
                Text(args, "query") ?? "", Text(args, "workspace"), Int(args, "limit") ?? 10).ConfigureAwait(false)));
    }

    private static string? Text(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool? Bool(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static int? Int(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    /// <summary>automation.create / edit 携带命令类字段（script / precheck / task）时需要用户授权。</summary>
    private static bool AutomationCommandFieldsNeedApproval(JsonObject args) =>
        !string.IsNullOrWhiteSpace(Text(args, "script")) ||
        !string.IsNullOrWhiteSpace(Text(args, "precheck")) ||
        !string.IsNullOrWhiteSpace(Text(args, "task"));



    /// <summary>automation.create 携带命令类字段，或 action=jobToggle 目标作业是命令类时需授权。</summary>
    private static bool AutomationCreateNeedsApproval(IAgentToolHost host, JsonObject args)
    {
        if (AutomationCommandFieldsNeedApproval(args)) return true;
        if (!string.Equals(Text(args, "action")?.Trim(), "jobToggle", StringComparison.OrdinalIgnoreCase))
            return false;
        var targetId = Text(args, "targetJobId")?.Trim();
        if (string.IsNullOrWhiteSpace(targetId)) return false;
        var target = host.AgentListAutomations()
            .FirstOrDefault(job => string.Equals(job.Id, targetId, StringComparison.Ordinal));
        // 目标作业不在时 handler 自己会返回错误，不把查询失败升级成审批卡（R5）。
        return target is not null && CronJobNeedsApproval(target);
    }

    /// <summary>automation.edit 写入命令类字段，或目标作业本身是命令类（改 enabled / target / cron 等）时需授权。</summary>
    private static bool AutomationEditNeedsApproval(IAgentCommandHost host, JsonObject args) =>
        AutomationCommandFieldsNeedApproval(args) || AutomationJobNeedsApproval(host, args);

    /// <summary>automation.run / enable / edit 命中的作业是命令类（script / precheck / task 任一非空）时需要用户授权。</summary>
    private static bool AutomationJobNeedsApproval(IAgentCommandHost host, JsonObject args)
    {
        var id = Text(args, "id");
        if (string.IsNullOrWhiteSpace(id)) return false;
        var outcome = host.AutomationGet(id, Text(args, "workspace"));
        // 目标作业不在时 handler 会返回 AUTOMATION_NOT_FOUND，不把查询失败升级成审批卡（R5）。
        if (outcome.Error is not null || outcome.Data is not JsonObject data) return false;
        return NonEmptyString(data["script"]) || NonEmptyString(data["precheck"]) || NonEmptyString(data["task"]);
    }

    private static bool CronJobNeedsApproval(CronJob job) =>
        !string.IsNullOrWhiteSpace(job.Script) ||
        !string.IsNullOrWhiteSpace(job.Precheck) ||
        !string.IsNullOrWhiteSpace(job.Task);

    private static bool NonEmptyString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text);

    /// <summary>channels 参数：未传返回 null（保持原值），空数组返回空列表（清空 = 不推送）。</summary>
    private static IReadOnlyList<string>? Channels(JsonObject args) =>
        args["channels"] is JsonArray array
            ? array.Select(node => node?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!).ToList()
            : null;

    /// <summary>automation.create / edit 共用的可选字段；全未传时返回 null。</summary>
    private static AgentAutomationFields? AutomationFields(JsonObject args)
    {
        var fields = new AgentAutomationFields(
            Precheck: Text(args, "precheck"),
            Task: Text(args, "task"),
            Script: Text(args, "script"),
            Input: Text(args, "input"),
            ReuseSession: Bool(args, "reuseSession"),
            MissedRunGraceMinutes: Int(args, "missedRunGraceMinutes"),
            RunAgent: Bool(args, "runAgent"),
            AgentPrompt: Text(args, "agentPrompt"),
            AgentTimeoutMs: Int(args, "agentTimeoutMs"));
        return fields == new AgentAutomationFields() ? null : fields;
    }

    /// <summary>工具面与注册表共用同一套核心：结构化结果只换外壳，不复制逻辑。失败时保留明细 data 与可读原因。</summary>
    private static CoaxCommandResult ToResult(AgentOutcome outcome)
    {
        if (outcome.Error is "PERMISSION_REQUIRED" or "PERMISSION_REQUIRED_AUTO" or "PERMISSION_DENIED"
            or "PERMISSION_TIMEOUT" or "PERMISSION_CANCELLED")
            return CoaxCommandResult.PermissionGate(outcome.Error, outcome.Message);
        return outcome.Error is null
            ? CoaxCommandResult.Success(outcome.Data)
            : outcome.Data is null
                ? CoaxCommandResult.Failure(outcome.Error, outcome.Message)
                : new CoaxCommandResult(false, outcome.Data, outcome.Error, null, outcome.Message);
    }
}
