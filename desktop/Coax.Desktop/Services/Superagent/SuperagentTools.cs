using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>Super agent 可识别的驻留 / 已登记工作区（设计文档 §4.2 的 <c>list_workspaces</c>）。</summary>
public sealed record SuperagentWorkspaceInfo(string Path, string Label, bool Active, bool Busy, int SessionCount);

/// <summary>
/// 最近会话的只读元数据（不读正文）。<see cref="Busy"/> 表示该会话正在跑回合；
/// <see cref="Unread"/> 是 UI 层「自上次激活后新增且未查看」的行数（未打开的会话按 0 计）。
/// <see cref="Status"/>：running / unread / idle。
/// </summary>
public sealed record SuperagentRecentSessionInfo(string Id, string Title, DateTimeOffset UpdatedAt,
    bool Busy = false, int Unread = 0, string Status = "idle");

/// <summary>TODO 只读元数据（不返回正文）。</summary>
public sealed record SuperagentTodoInfo(string Id, string Title, string Status, DateTimeOffset UpdatedAt, string? BlockedReason);

/// <summary><c>create_session</c> 的结果；<see cref="TodoId"/> 非空表示已认领该 TODO 并由本会话执行。</summary>
public sealed record SuperagentCreatedSessionInfo(string SessionId, string LocalId, string Title, string Workspace,
    string? TodoId, bool Claimed);

/// <summary><c>create_session</c> 的落点：<see cref="ErrorCode"/> 为 null 表示会话已创建。</summary>
public sealed record SuperagentSessionDispatch(SuperagentCreatedSessionInfo? Created, string? ErrorCode, string? Message);

/// <summary><c>create_todo</c> 写入后的摘要（不返回正文）。</summary>
public sealed record SuperagentTodoCreatedInfo(string Id, string Title, string Status, int Order, bool BodyTruncated);

/// <summary><c>create_todo</c> 的落点结果；<see cref="ErrorCode"/> 为 null 表示已写入。</summary>
public sealed record SuperagentTodoWriteResult(SuperagentTodoCreatedInfo? Created, string? ErrorCode, string? Message);

/// <summary><c>create_automation</c> 的落点结果；<see cref="ErrorCode"/> 为 null 表示已写入。</summary>
public sealed record SuperagentAutomationWriteResult(CronJob? Job, string? ErrorCode, string? Message);

/// <summary>工具与注册表共用的操作结果：<see cref="Error"/> 为 null 表示成功。</summary>
public sealed record SuperagentOutcome(JsonNode? Data, string? Error, string? Message)
{
    public static SuperagentOutcome Ok(JsonNode? data = null) => new(data, null, null);

    public static SuperagentOutcome Fail(string error, string message) => new(null, error, message);
}

/// <summary>
/// Super 工具面（设计文档 §4.2）对窗口的依赖。所有成员在 UI 线程调用；
/// 工具实现负责经 <see cref="Ui"/> 封送。
/// </summary>
public interface ISuperagentToolHost
{
    IUiDispatcher Ui { get; }

    IReadOnlyList<SuperagentWorkspaceInfo> SuperagentListWorkspaces();

    /// <summary>把工作区引用（路径 / 显示名）解析成规范化路径；不存在返回 null。不切工作区。</summary>
    string? SuperagentResolveWorkspace(string workspace);

    /// <summary>确保目标工作区是当前视图并返回它的信息（<c>create_session</c> 前置）。</summary>
    Task<SuperagentWorkspaceInfo?> SuperagentEnterWorkspaceAsync(string workspace);

    /// <summary>本轮 create_session 限额是否仍可用（每轮最多 1 个；工具与 coax_do 共用同一计数器）。</summary>
    bool SuperagentCanCreateSession { get; }

    /// <summary>新回合开始：重置 create_session 限额。</summary>
    void SuperagentResetCreateLimit();

    /// <summary>
    /// 用户最新一条真实消息原文（自动继续轮不算）；没有则 null。
    /// <c>create_session</c> 的 task 复制护栏读它。
    /// </summary>
    string? SuperagentLatestUserText { get; }

    /// <summary>
    /// 新建会话并立刻发送 task。传 <paramref name="todoId"/> 时先认领该 TODO 并绑定执行者
    /// （认领失败返回 TODO_UNKNOWN_ID / WORKSPACE_MISMATCH / TODO_ALREADY_RUNNING / TODO_NOT_CLAIMABLE）。
    /// </summary>
    Task<SuperagentSessionDispatch> SuperagentCreateSessionAsync(string workspace, string task, string? todoId);

    Task<bool> SuperagentSendMessageAsync(string sessionId, string text);

    Task<bool> SuperagentStopTurnAsync(string sessionId);

    IReadOnlyList<SuperagentRecentSessionInfo> SuperagentListRecentSessions(string workspace, int limit);

    IReadOnlyList<SuperagentTodoInfo> SuperagentListTodos(string workspace, string status, int limit);

    /// <summary>写入该工作区 TODO（不切工作区）；参数已由工具层校验，上限 / 截断沿用 TodoPolicy。</summary>
    SuperagentTodoWriteResult SuperagentCreateTodo(string workspace, string title, string body,
        string? acceptance, IReadOnlyList<TodoCheck>? checks, int? order);

    /// <summary>全部工作区的自动化作业（只读 <see cref="AutomationService.AllJobs"/>）。</summary>
    IReadOnlyList<CronJob> SuperagentListAutomations();

    /// <summary>新增 / 更新自动化作业（复用 <see cref="AutomationService.UpsertJob"/>）。</summary>
    SuperagentAutomationWriteResult SuperagentCreateAutomation(string workspace, string id, string name,
        string prompt, string trigger, string cron, bool enabled, IReadOnlyList<string>? channels = null,
        CronJobAction? action = null);
}

/// <summary>
/// 首批 P0 工具（设计文档 §4.2 / 命令面 §1）：只读文件工具直接读工作区文件系统，
/// 写入 / 终端 / UI 操作一律走 <see cref="CoaxCommandRegistry"/> 的 <c>coax_do</c>。
/// <c>create_session</c> / <c>create_todo</c> / <c>create_automation</c> / <c>list_automations</c>
/// 的核心实现同时被注册表复用，两条路径不复制业务逻辑。
/// </summary>
public sealed class SuperagentTools
{
    public const int DefaultMaxBytes = 256 * 1024;
    public const int MaxReadBytes = 1024 * 1024;
    public const int DefaultGrepResults = SuperagentGrep.DefaultLimit;
    public const int MaxGrepResults = SuperagentGrep.MaxLimit;
    public const int MaxTodos = 50;
    public const int DefaultAutomationLimit = 100;
    public const int MaxAutomationRows = 500;

    private readonly ISuperagentToolHost _host;
    private readonly CoaxCommandRegistry _registry;
    private readonly WebSearch _webSearch = new();
    private bool _autoTurn;

    /// <summary>search.apiKey 已配置：<c>web_search</c> 才进入工具清单。</summary>
    public bool SearchAvailable => WebSearch.IsConfigured();

    public SuperagentTools(ISuperagentToolHost host, CoaxCommandRegistry registry)
    {
        _host = host;
        _registry = registry;
    }

    /// <summary>新用户回合：重置「每轮最多 1 个 create_session」限额；自动继续轮拒绝需授权命令。</summary>
    public void BeginTurn(bool autoContinue = false)
    {
        _autoTurn = autoContinue;
        // 限额由窗口宿主统一计数：coax_do("session.create") 与工具走同一个数字。
        _host.SuperagentResetCreateLimit();
    }

    /// <summary>交给 MAF 的工具清单。</summary>
    public IReadOnlyList<AITool> CreateTools()
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(ListWorkspacesAsync, "list_workspaces", "列出工作区（label/path/active/busy/sessionCount）。"),
            AIFunctionFactory.Create(ListRecentSessionsAsync, "list_recent_sessions", "列出某工作区最近会话的标题与更新时间（不读正文）。"),
            AIFunctionFactory.Create(ListTodosAsync, "list_todos", "列出 TODO 元数据；status=needs-you 表示 Blocked|Failed。"),
            AIFunctionFactory.Create(ListAutomationsAsync, "list_automations",
                "只读列出自动作业（id/name/cron/trigger/workspace/enabled/lastRun/nextRun），不返回 prompt/task/script 正文。"),
            AIFunctionFactory.Create(ReadFileAsync, "read_file", "读取工作区内文本文件（按工作区根解析，拒绝越界）。"),
            AIFunctionFactory.Create(ListDirAsync, "list_dir", "列出工作区内一层目录项。"),
            AIFunctionFactory.Create(GrepAsync, "grep",
                "在工作区内按正则搜索文件内容（ripgrep 驱动，遵守 .gitignore；返回工作区相对路径 / 行号 / 行文本）。"),
            AIFunctionFactory.Create(CreateSessionAsync, "create_session",
                "在目标工作区新建会话并立刻发送首条 task（真实用户回合）。task 必须由你整理成可执行任务说明" +
                "（目标 / 范围 / 验收 / 约束），可以引用用户原文但不得只做转发；与用户最新消息完全相同会被拒绝。" +
                "传 todoId 时先认领该 TODO（仅 Pending / Paused）并由本会话执行，完成后在会话内调 todo_complete；" +
                "不传则是普通派发。"),
            AIFunctionFactory.Create(SendMessageAsync, "send_message", "向已打开的会话追加一条用户消息并发送。"),
            AIFunctionFactory.Create(StopTurnAsync, "stop_turn", "停止会话正在进行的回合（等价 Chat 停止按钮）。"),
            AIFunctionFactory.Create(CreateTodoAsync, "create_todo",
                "新建一条工作区 TODO（origin=agent，默认 Pending，order 追加末尾）。title 与 body 至少一项；" +
                "checksJson 是 JSON 数组，元素 {kind:\"command\",command,expectExit?} 或 " +
                "{kind:\"fileContains\",path,pattern,expect?:\"present\"|\"absent\"}。"),
            AIFunctionFactory.Create(CreateAutomationAsync, "create_automation",
                "新建自动化作业（默认 enabled=true、channels=[] 即全部默认渠道）。scheduleKind=cron 时 cron 必填 " +
                "（5 段 cron，如 \"0 9 * * *\"）；scheduleKind=turn 表示 Primary 回合后触发。" +
                "workspace 可传 \"@super\"（Super 回合，仅 cron）或 \"@all\"（所有工作区的 Primary 回合，仅 turn）；" +
                "channels 指定飞书渠道名。" +
                "action=jobToggle 时创建「启停 Primary 作业」作业：targetJobId 指定 @all turn 作业，targetEnabled=true 到点打开、false 到点关闭。"),
            AIFunctionFactory.Create(CapabilitiesAsync, "coax_capabilities", "列出已登记的 Coax 命令与参数摘要。"),
            AIFunctionFactory.Create(DoAsync, "coax_do", "执行一条已登记的 Coax 命令，返回 {ok,data?,error?,permission?}。"),
        };
        if (SearchAvailable)
        {
            tools.Add(AIFunctionFactory.Create(WebSearchAsync, "web_search",
                "用 DeepSeek Search API 搜索外部网页；query 必填（≤128 字符），count ≤50，" +
                "needContent=true 时返回正文摘要（单条按 16 KB 截断）。"));
        }
        return tools;
    }

    // ───────────────────────────── 工作区 / 会话 / TODO ─────────────────────────────

    internal async Task<string> ListWorkspacesAsync(CancellationToken ct)
    {
        var rows = await _host.Ui.InvokeAsync(_host.SuperagentListWorkspaces).ConfigureAwait(false);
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
        return Ok(new JsonObject { ["workspaces"] = array });
    }

    internal async Task<string> ListRecentSessionsAsync(string workspace, int limit = 5, CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(_host, workspace).ConfigureAwait(false)) is not { } path)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var count = Math.Clamp(limit, 1, 20);
        var rows = await _host.Ui.InvokeAsync(
            () => _host.SuperagentListRecentSessions(path, count)).ConfigureAwait(false);
        var array = new JsonArray();
        foreach (var row in rows)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["id"] = row.Id,
                ["title"] = row.Title,
                ["updatedAt"] = row.UpdatedAt.ToString("O"),
                ["busy"] = row.Busy,
                ["unread"] = row.Unread,
                ["status"] = row.Status,
            });
        }
        return Ok(new JsonObject { ["workspace"] = path, ["sessions"] = array });
    }

    internal async Task<string> ListTodosAsync(string workspace, string status = "needs-you",
        int limit = 20, CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(_host, workspace).ConfigureAwait(false)) is not { } path)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var count = Math.Clamp(limit, 1, MaxTodos);
        var rows = await _host.Ui.InvokeAsync(
            () => _host.SuperagentListTodos(path, status, count)).ConfigureAwait(false);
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
        return Ok(new JsonObject { ["workspace"] = path, ["status"] = status, ["todos"] = array });
    }

    // ───────────────────────────── 只读文件 ─────────────────────────────

    internal async Task<string> ReadFileAsync(string workspace, string path,
        int maxBytes = DefaultMaxBytes, CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(_host, workspace).ConfigureAwait(false)) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!SuperagentPaths.TryResolve(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error ?? "路径无效");
        if (!File.Exists(full)) return Fail("FILE_NOT_FOUND", "文件不存在：" + path);

        var cap = Math.Clamp(maxBytes, 1, MaxReadBytes);
        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = (int)Math.Min(stream.Length, cap);
            var buffer = new byte[length];
            var read = 0;
            while (read < length)
            {
                var chunk = await stream.ReadAsync(buffer.AsMemory(read, length - read), ct).ConfigureAwait(false);
                if (chunk <= 0) break;
                read += chunk;
            }
            // UTF-16 文本（.rc / .reg 等）按 BOM 识别并按对应编码解码，避免被二进制探测误伤。
            Encoding encoding = Encoding.UTF8;
            var offset = 0;
            if (read >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
            {
                encoding = Encoding.Unicode;
                offset = 2;
            }
            else if (read >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
            {
                encoding = Encoding.BigEndianUnicode;
                offset = 2;
            }
            // 二进制探测：UTF-8 文本里不该出现 NUL；命中就不把乱码喂进模型上下文。
            else if (Array.IndexOf(buffer, (byte)0, 0, read) >= 0)
            {
                return Fail("BINARY_FILE", "二进制文件不读入模型上下文：" + path);
            }
            var text = encoding.GetString(buffer, offset, read - offset);
            return Ok(new JsonObject
            {
                ["path"] = Path.GetRelativePath(root, full).Replace('\\', '/'),
                ["bytes"] = read,
                ["truncated"] = stream.Length > read,
                ["text"] = text,
            });
        }
        catch (Exception ex)
        {
            return Fail("READ_FAILED", "读取失败：" + ex.Message);
        }
    }

    internal async Task<string> ListDirAsync(string workspace, string path = ".", CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(_host, workspace).ConfigureAwait(false)) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!SuperagentPaths.TryResolve(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error ?? "路径无效");
        if (!Directory.Exists(full)) return Fail("DIR_NOT_FOUND", "目录不存在：" + path);

        try
        {
            var entries = new JsonArray();
            foreach (var entry in Directory.EnumerateFileSystemEntries(full))
            {
                var info = new FileInfo(entry);
                var isDir = Directory.Exists(entry);
                entries.Add((JsonNode)new JsonObject
                {
                    ["name"] = Path.GetFileName(entry),
                    ["type"] = isDir ? "dir" : "file",
                    ["size"] = isDir ? null : info.Exists ? info.Length : 0,
                    ["updatedAt"] = info.Exists
                        ? new DateTimeOffset(info.LastWriteTimeUtc).ToString("O")
                        : null,
                });
                if (entries.Count >= 500) break;
            }
            return Ok(new JsonObject { ["path"] = path, ["entries"] = entries });
        }
        catch (Exception ex)
        {
            return Fail("LIST_FAILED", "列目录失败：" + ex.Message);
        }
    }

    /// <summary>内容检索：默认走 ripgrep（尊重 .gitignore），rg 缺失时按 COAX_GREP_ENGINE 报错或回退内置扫描器。</summary>
    internal async Task<string> GrepAsync(string workspace, string pattern,
        string? glob = null, int maxResults = DefaultGrepResults, CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(_host, workspace).ConfigureAwait(false)) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);

        var outcome = await SuperagentGrep.SearchAsync(root, pattern, glob, maxResults, ct).ConfigureAwait(false);
        if (outcome.ErrorCode is { } code) return Fail(code, outcome.ErrorMessage ?? code);

        var matches = new JsonArray();
        foreach (var hit in outcome.Hits)
        {
            matches.Add((JsonNode)new JsonObject
            {
                ["path"] = hit.Path,
                ["line"] = hit.Line,
                ["text"] = hit.Text,
            });
        }
        var data = new JsonObject
        {
            ["matches"] = matches,
            ["truncated"] = outcome.Truncated,
            ["engine"] = outcome.Engine,
        };
        if (!string.IsNullOrEmpty(outcome.Warning)) data["warning"] = outcome.Warning;
        return Ok(data);
    }

    // ───────────────────────────── 网络搜索（B0） ─────────────────────────────

    /// <summary>与 MCP <c>chatacp-tools/search</c> 同一实现：直接复用 <see cref="WebSearch.RunAsync"/>。</summary>
    internal async Task<string> WebSearchAsync(string query, int? count = null, bool? needContent = null,
        string? oriQuestion = null, string? localization = null, CancellationToken ct = default)
    {
        if (!SearchAvailable)
            return Fail("search-config", "未配置 search.apiKey：在 agents.json 顶层 search 块填写");
        var args = new JsonObject { ["query"] = query };
        if (count is { } wanted) args["count"] = wanted;
        if (needContent is { } wantContent) args["needContent"] = wantContent;
        if (!string.IsNullOrWhiteSpace(oriQuestion)) args["oriQuestion"] = oriQuestion;
        if (!string.IsNullOrWhiteSpace(localization)) args["localization"] = localization;
        var result = await _webSearch.RunAsync(args, ct).ConfigureAwait(false);
        if (result["error"] is JsonValue error && error.TryGetValue<string>(out var code))
            return Fail(code, result["message"]?.GetValue<string>() ?? code);
        if (result["results"] is JsonArray results)
        {
            // 单条正文按 16 KB 截断，避免一次搜索塞满上下文。
            foreach (var item in results)
            {
                if (item is not JsonObject row) continue;
                if (row["content"] is JsonValue content && content.TryGetValue<string>(out var body) &&
                    body.Length > 16 * 1024)
                    row["content"] = body[..(16 * 1024)] + "…";
            }
        }
        return Ok(result);
    }

    // ───────────────────────────── 会话 ─────────────────────────────

    internal async Task<string> CreateSessionAsync(string workspace, string task, string? todoId = null,
        CancellationToken ct = default) =>
        Render(await CreateSessionCoreAsync(_host, workspace, task, todoId, ct).ConfigureAwait(false));

    /// <summary>
    /// create_session 的唯一实现：工具与 <c>coax_do("session.create")</c> 都走这里，
    /// 复制护栏（TASK_COPY_REJECTED）与 TODO 认领不会在某条路径上漏掉。
    /// </summary>
    internal static async Task<SuperagentOutcome> CreateSessionCoreAsync(
        ISuperagentToolHost host, string workspace, string task, string? todoId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(task))
            return SuperagentOutcome.Fail("TASK_REQUIRED", "task 不能为空");
        var latest = await host.Ui.InvokeAsync(() => host.SuperagentLatestUserText).ConfigureAwait(false);
        if (SuperagentTaskText.IsCopyOf(task, latest))
            return SuperagentOutcome.Fail("TASK_COPY_REJECTED",
                "task 与用户最新消息完全相同：请整理成可执行任务说明（目标 / 范围 / 验收 / 约束），" +
                "可以引用用户原文，但不得只做转发");
        if (!await host.Ui.InvokeAsync(() => host.SuperagentCanCreateSession).ConfigureAwait(false))
            return SuperagentOutcome.Fail("LIMIT_CREATE_SESSION", "一轮最多创建 1 个会话；请等本轮结束或用户发新消息");
        if (await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false) is not { } path)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);

        var boundTodoId = string.IsNullOrWhiteSpace(todoId) ? null : todoId.Trim();
        var dispatch = await host.Ui.InvokeAsync(
            () => host.SuperagentCreateSessionAsync(path, task, boundTodoId)).ConfigureAwait(false);
        if (dispatch.Created is not { } created)
            return SuperagentOutcome.Fail(dispatch.ErrorCode ?? "SESSION_CREATE_FAILED",
                dispatch.Message ?? "会话未创建（额度已满或 agent 启动失败）");
        return SuperagentOutcome.Ok(new JsonObject
        {
            ["sessionId"] = created.SessionId,
            ["localId"] = created.LocalId,
            ["title"] = created.Title,
            ["workspace"] = created.Workspace,
            ["todoId"] = created.TodoId,
            ["claimed"] = created.Claimed,
        });
    }

    internal async Task<string> SendMessageAsync(string sessionId, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(text))
            return Fail("ARG_REQUIRED", "sessionId / text 不能为空");
        var ok = await _host.Ui.InvokeAsync(
            () => _host.SuperagentSendMessageAsync(sessionId, text)).ConfigureAwait(false);
        return ok ? Ok(new JsonObject { ["sessionId"] = sessionId, ["sent"] = true })
                  : Fail("SESSION_NOT_FOUND", "没有匹配该 id 的已打开会话");
    }

    internal async Task<string> StopTurnAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return Fail("ARG_REQUIRED", "sessionId 不能为空");
        var ok = await _host.Ui.InvokeAsync(
            () => _host.SuperagentStopTurnAsync(sessionId)).ConfigureAwait(false);
        return ok ? Ok(new JsonObject { ["sessionId"] = sessionId, ["cancelled"] = true })
                  : Fail("SESSION_NOT_FOUND", "没有匹配该 id 的已打开会话");
    }

    // ───────────────────────────── TODO / Automation（命令面 §1.2） ─────────────────────────────

    internal async Task<string> ListAutomationsAsync(string? workspace = null, bool? enabled = null,
        int limit = DefaultAutomationLimit, CancellationToken ct = default) =>
        Render(await ListAutomationsCoreAsync(_host, workspace, enabled, limit, ct).ConfigureAwait(false));

    internal static async Task<SuperagentOutcome> ListAutomationsCoreAsync(ISuperagentToolHost host,
        string? workspace, bool? enabled, int limit, CancellationToken ct = default)
    {
        string? path = null;
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            path = await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false);
            if (path is null)
                return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        }
        var jobs = await host.Ui.InvokeAsync(host.SuperagentListAutomations).ConfigureAwait(false);
        var filtered = jobs
            .Where(job => enabled is not { } want || job.Enabled == want)
            .Where(job => path is null || SameWorkspace(job.Workspace, path))
            .ToList();
        var cap = Math.Clamp(limit, 1, MaxAutomationRows);
        var rows = new JsonArray();
        foreach (var job in filtered.Take(cap))
        {
            // 只投影元数据：prompt / task / script 正文留给 P1 的查询命令。
            rows.Add((JsonNode)new JsonObject
            {
                ["id"] = job.Id,
                ["name"] = job.Name,
                ["cron"] = job.Cron,
                ["trigger"] = job.Trigger,
                ["workspace"] = job.Workspace,
                ["enabled"] = job.Enabled,
                ["lastRun"] = job.LastRun?.ToString("O"),
                ["nextRun"] = job.NextRun?.ToString("O"),
            });
        }
        return SuperagentOutcome.Ok(new JsonObject
        {
            ["automations"] = rows,
            ["truncated"] = filtered.Count > cap,
        });
    }

    internal async Task<string> CreateTodoAsync(string workspace, string? title = null, string? body = null,
        string? acceptance = null, string? checksJson = null, int? order = null, CancellationToken ct = default) =>
        Render(await CreateTodoCoreAsync(_host, workspace, title, body, acceptance, checksJson, order, ct)
            .ConfigureAwait(false));

    internal static async Task<SuperagentOutcome> CreateTodoCoreAsync(ISuperagentToolHost host,
        string workspace, string? title, string? body, string? acceptance, string? checksJson, int? order,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
            return SuperagentOutcome.Fail("TODO_BAD_ARGS", "title 与 body 至少一项非空");
        if (!SuperagentChecks.TryParse(checksJson, out var checks, out var checksError))
            return SuperagentOutcome.Fail("TODO_BAD_ARGS", checksError ?? "checksJson 无效");
        if (await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false) is not { } path)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var cleanTitle = title?.Trim() ?? "";
        var cleanBody = body ?? "";
        var access = string.IsNullOrWhiteSpace(acceptance) ? null : acceptance.Trim();
        var written = await host.Ui.InvokeAsync(
            () => host.SuperagentCreateTodo(path, cleanTitle, cleanBody, access, checks, order)).ConfigureAwait(false);
        if (written.Created is not { } created)
            return SuperagentOutcome.Fail(written.ErrorCode ?? "TODO_WRITE_FAILED", written.Message ?? "写入失败");
        return SuperagentOutcome.Ok(new JsonObject
        {
            ["id"] = created.Id,
            ["title"] = created.Title,
            ["status"] = created.Status,
            ["order"] = created.Order,
        });
    }

    // NativeAOT：AIFunctionFactory 用 AIJsonUtilities 的源生成上下文解析参数元数据，
    // 该上下文只有 IEnumerable<string>、没有 string[]；写成 string[] 会在 AOT 下抛 NoMetadataForType。
    internal async Task<string> CreateAutomationAsync(string workspace, string name, string prompt,
        string scheduleKind, string? cron = null, bool enabled = true, IEnumerable<string>? channels = null,
        string? action = null, string? targetJobId = null, bool? targetEnabled = null,
        CancellationToken ct = default) =>
        Render(await CreateAutomationCoreAsync(_host, workspace, name, prompt, scheduleKind, cron, enabled,
            channels?.ToList(), action, targetJobId, targetEnabled, ct).ConfigureAwait(false));

    internal static async Task<SuperagentOutcome> CreateAutomationCoreAsync(ISuperagentToolHost host,
        string workspace, string name, string prompt, string scheduleKind, string? cron, bool enabled,
        IReadOnlyList<string>? channels = null, string? action = null, string? targetJobId = null,
        bool? targetEnabled = null, CancellationToken ct = default)
    {
        var cleanName = name?.Trim() ?? "";
        if (cleanName.Length == 0)
            return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "name 不能为空");
        var cleanAction = string.IsNullOrWhiteSpace(action) ? "prompt" : action.Trim().ToLowerInvariant();
        if (cleanAction is not ("prompt" or "jobtoggle"))
            return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "action 只能是 prompt 或 jobToggle");
        var jobToggle = cleanAction == "jobtoggle";
        var kind = (scheduleKind ?? "").Trim().ToLowerInvariant();
        string schedule;
        switch (kind)
        {
            case "cron":
                schedule = cron?.Trim() ?? "";
                if (schedule.Length == 0)
                    return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "scheduleKind=cron 时 cron 必填");
                if (!CronExpression.TryParse(schedule, out _, out var cronError))
                    return SuperagentOutcome.Fail("AUTOMATION_BAD_CRON", cronError ?? "cron 表达式无效");
                break;
            case "turn":
                if (jobToggle)
                    return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "启停作业动作只支持定时触发");
                schedule = "";
                break;
            default:
                return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "scheduleKind 只能是 cron 或 turn");
        }

        if (jobToggle)
        {
            if (string.IsNullOrWhiteSpace(targetJobId))
                return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "action=jobToggle 时 targetJobId 必填");
            var target = host.SuperagentListAutomations().FirstOrDefault(j =>
                string.Equals(j.Id, targetJobId.Trim(), StringComparison.Ordinal)
                && j.IsTurn && AutomationService.IsAllWorkspacesTarget(j.Workspace));
            if (target is null)
                return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS",
                    "targetJobId 必须指向一个 @all 的 Primary 作业");
            var toggleId = AutomationId(cleanName);
            var toggleAction = new CronJobAction(CronJobAction.JobToggle, target.Id, targetEnabled ?? true);
            var writtenToggle = await host.Ui.InvokeAsync(
                () => host.SuperagentCreateAutomation(AutomationService.ControlTarget, toggleId, cleanName,
                    "启停 Primary 作业", "cron", schedule, enabled, null, toggleAction)).ConfigureAwait(false);
            if (writtenToggle.Job is not { } toggleJob)
                return SuperagentOutcome.Fail(writtenToggle.ErrorCode ?? "AUTOMATION_WRITE_FAILED",
                    writtenToggle.Message ?? "写入失败");
            return SuperagentOutcome.Ok(new JsonObject
            {
                ["id"] = toggleJob.Id,
                ["name"] = toggleJob.Name,
                ["cron"] = toggleJob.Cron,
                ["trigger"] = toggleJob.Trigger,
                ["workspace"] = toggleJob.Workspace,
                ["enabled"] = toggleJob.Enabled,
                ["action"] = "jobToggle",
                ["targetJobId"] = target.Id,
                ["targetEnabled"] = targetEnabled ?? true,
                ["nextRun"] = toggleJob.NextRun?.ToString("O"),
            });
        }

        var cleanPrompt = prompt?.Trim() ?? "";
        if (cleanPrompt.Length == 0)
            return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "prompt 不能为空");
        string path;
        if (AutomationService.IsAllWorkspacesTarget(workspace))
        {
            if (kind != "turn")
                return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "@all 只支持 Primary 回合触发");
            path = AutomationService.AllWorkspacesTarget;
        }
        else if (AutomationService.IsSuperTarget(workspace))
        {
            if (kind != "cron")
                return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "@super 只支持定时触发");
            path = AutomationService.SuperTarget;
        }
        else if (await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false) is { } resolved)
        {
            path = resolved;
        }
        else
        {
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        }

        // 渠道：去空白、去重（大小写不敏感）；空数组沿用「全部默认渠道」语义。
        var cleanChannels = channels?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var id = AutomationId(cleanName);
        var written = await host.Ui.InvokeAsync(
            () => host.SuperagentCreateAutomation(path, id, cleanName, cleanPrompt, kind, schedule, enabled,
                cleanChannels, null)).ConfigureAwait(false);
        if (written.Job is not { } job)
            return SuperagentOutcome.Fail(written.ErrorCode ?? "AUTOMATION_WRITE_FAILED", written.Message ?? "写入失败");
        return SuperagentOutcome.Ok(new JsonObject
        {
            ["id"] = job.Id,
            ["name"] = job.Name,
            ["cron"] = job.Cron,
            ["trigger"] = job.Trigger,
            ["workspace"] = job.Workspace,
            ["enabled"] = job.Enabled,
            ["action"] = "prompt",
            ["channels"] = job.Channels is { Count: > 0 }
                ? new JsonArray([.. job.Channels.Select(c => (JsonNode?)JsonValue.Create(c))])
                : new JsonArray(),
            ["nextRun"] = job.NextRun?.ToString("O"),
        });
    }

    /// <summary>
    /// 与 Automation 页同规则的 id：名称 slug（字母数字前 16 个，小写）+ 时间戳。
    /// 精确到毫秒，避免同名作业在同一秒内互相覆盖（命令面要求重复调用新增而不是覆盖）。
    /// </summary>
    internal static string AutomationId(string name)
    {
        var slug = new string(name.Where(char.IsLetterOrDigit).Take(16).ToArray()).ToLowerInvariant();
        if (slug.Length == 0) slug = "task";
        return $"{slug}-{DateTime.Now:yyyyMMddHHmmssfff}";
    }

    /// <summary>作业的工作区标注比较：空的（旧数据 / 全局）不参与按工作区过滤。</summary>
    private static bool SameWorkspace(string jobWorkspace, string path) =>
        !string.IsNullOrWhiteSpace(jobWorkspace) &&
        string.Equals(jobWorkspace.Trim().TrimEnd('\\', '/'), path.Trim().TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);

    // ───────────────────────────── 命令注册表 ─────────────────────────────

    internal Task<string> CapabilitiesAsync(string? domain = null, CancellationToken ct = default)
    {
        var array = new JsonArray();
        foreach (var descriptor in _registry.Describe(domain))
        {
            var paramArray = new JsonArray();
            foreach (var param in descriptor.Params)
            {
                paramArray.Add((JsonNode)new JsonObject
                {
                    ["name"] = param.Name,
                    ["kind"] = param.Kind,
                    ["required"] = param.Required,
                    ["description"] = param.Description,
                });
            }
            array.Add((JsonNode)new JsonObject
            {
                ["name"] = descriptor.Name,
                ["domain"] = descriptor.Domain,
                ["description"] = descriptor.Description,
                ["requiresApproval"] = descriptor.RequiresApproval,
                ["destructive"] = descriptor.Destructive,
                ["params"] = paramArray,
            });
        }
        return Task.FromResult(Ok(new JsonObject
        {
            ["commands"] = array,
            ["search"] = SearchAvailable ? "available" : "unavailable",
        }));
    }

    internal async Task<string> DoAsync(string name, System.Text.Json.JsonElement? parameters = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return Fail("ARG_REQUIRED", "name 不能为空");
        var args = parameters is { ValueKind: System.Text.Json.JsonValueKind.Object }
            ? JsonNode.Parse(parameters.Value.GetRawText()) as JsonObject
            : null;
        var result = await _registry.ExecuteAsync(name, args, approved: false, ct, autoContinue: _autoTurn)
            .ConfigureAwait(false);
        return result.ToJson().ToJsonString(ResultJson);
    }

    // ───────────────────────────── 公共 ─────────────────────────────

    internal static async Task<string?> ResolveWorkspaceAsync(ISuperagentToolHost host, string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        return await host.Ui.InvokeAsync(() => host.SuperagentResolveWorkspace(workspace)).ConfigureAwait(false);
    }

    /// <summary>
    /// 工具结果直接进模型上下文：中文按原字符输出，不转 <c>\uXXXX</c>。
    /// 默认 <see cref="JsonSerializer"/> 编码器会把每个非 ASCII 字符膨胀成 6 个字符，
    /// 读取中文文件时单个结果就能多出几万 token。
    /// </summary>
    private static readonly JsonSerializerOptions ResultJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string Render(SuperagentOutcome outcome) => outcome.Error is null
        ? Ok(outcome.Data as JsonObject ?? new JsonObject())
        : Fail(outcome.Error, outcome.Message ?? outcome.Error);

    private static string Ok(JsonObject data) =>
        new JsonObject { ["ok"] = true, ["data"] = data }.ToJsonString(ResultJson);

    private static string Fail(string code, string message) =>
        new JsonObject { ["ok"] = false, ["error"] = code, ["message"] = message }.ToJsonString(ResultJson);
}
