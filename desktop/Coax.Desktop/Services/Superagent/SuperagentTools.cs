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
        CronJobAction? action = null, SuperagentAutomationFields? fields = null);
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
    private readonly GrokMemoryStore _memory = new();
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
            AIFunctionFactory.Create(ListTodosAsync, "list_todos",
                "列出 TODO 元数据；status=needs-you 表示 Blocked|Failed，status=review 表示待 Super 验证。"),
            AIFunctionFactory.Create(TodoGetAsync, "todo_get",
                "读取单条 TODO 的正文 / 验收 / 检查项 / 证据 / 交接 / 最近事件（正文按策略上限截断）。"),
            AIFunctionFactory.Create(ListAutomationsAsync, "list_automations",
                "只读列出自动作业（id/name/cron/trigger/workspace/enabled/lastRun/nextRun），不返回 prompt/task/script 正文。"),
            AIFunctionFactory.Create(AutomationGetAsync, "automation_get",
                "读取一条作业的完整字段（prompt / task / script / input / precheck / channels / action 等）。" +
                "id 必填；workspace 只用于同 id 消歧。"),
            AIFunctionFactory.Create(AutomationLogsAsync, "automation_logs",
                "读取作业最近的跳过 / 失败原因（precheck 非零、错过宽限等）与最近一次执行日志尾部。"),
            AIFunctionFactory.Create(ConfigReadAsync, "config_read",
                "读取宿主配置：target=cron.json / coax-channels.jsonc / mail / mail-rules（白名单）。凭据与 webhook 已脱敏。"),
            AIFunctionFactory.Create(MailStatusAsync, "mail_status",
                "邮箱服务状态：账户 / 规则 / 队列计数（独立进程 Coax.MailService）。"),
            AIFunctionFactory.Create(MailAccountsAsync, "mail_accounts_list",
                "账户列表；password / token 恒为掩码，只给 hasPassword / hasToken。"),
            AIFunctionFactory.Create(MailAccountUpsertAsync, "mail_account_upsert",
                "新增 / 更新邮箱账户；password / token 省略或留空表示保持原值。account 是 JSON 对象（id 必填）。"),
            AIFunctionFactory.Create(MailListAsync, "mail_list",
                "列出邮箱文件夹最近 N 封的头部（uid / 时间 / 发件人 / 主题 / 附件），不改轮询游标。"),
            AIFunctionFactory.Create(MailReadAsync, "mail_read",
                "按 UID 读一封：正文文本（截断）+ 附件元数据 + 隔离快照路径。"),
            AIFunctionFactory.Create(MailRulesAsync, "mail_rules_list", "邮件规则全字段列表。"),
            AIFunctionFactory.Create(MailRuleValidateAsync, "mail_rule_validate",
                "只校验不落盘的邮件规则（正则 / 目标 / 限流）。"),
            AIFunctionFactory.Create(MailRuleUpsertAsync, "mail_rule_upsert",
                "新增 / 按 id 更新邮件规则（order 升序求值，stopOnFirst 默认 true）。"),
            AIFunctionFactory.Create(MailRuleDeleteAsync, "mail_rule_delete",
                "按 id 删除邮件规则（需用户批准）。"),
            AIFunctionFactory.Create(MailQueueAsync, "mail_queue_list", "待人工批准的邮件派发队列。"),
            AIFunctionFactory.Create(MailTestAsync, "mail_test",
                "连接测试：CONNECT + AUTH + EXAMINE，不取邮件。"),
            AIFunctionFactory.Create(MailSendAsync, "mail_send", "用账户 SMTP 发一封纯文本邮件（需用户批准）。"),
            AIFunctionFactory.Create(MailLogAsync, "mail_log", "收信日志尾部。"),
            AIFunctionFactory.Create(ReadFileAsync, "read_file",
                "读取文件：文本返回正文（按 maxBytes 截断）；图片返回图像内容（长边缩到 1568，可直接查看）。" +
                "相对路径按工作区根解析，绝对路径（工作区内或外）都可读。"),
            AIFunctionFactory.Create(ListDirAsync, "list_dir",
                "列出目录的一层目录项；相对路径按工作区根解析，也可传绝对路径。"),
            AIFunctionFactory.Create(GrepAsync, "grep",
                "在工作区内按正则搜索文件内容（ripgrep 驱动，遵守 .gitignore；返回工作区相对路径 / 行号 / 行文本）。"),
            AIFunctionFactory.Create(MemoryListAsync, "memory_list",
                "列出指定工作区的 Grok 跨会话记忆（memory-v2）：global / workspace 两个作用域的 MEMORY.md 索引、" +
                "topics 与 observations/_inbox 文件。workspace 省略时用当前工作区。"),
            AIFunctionFactory.Create(MemoryGetAsync, "memory_get",
                "按路径读取一条 Grok 记忆（如 topics/构建.md、global/MEMORY.md），返回带行号的正文；" +
                "from 为 1 基起始行，lines 限制行数。先用 memory_search 或 memory_list 找到路径。"),
            AIFunctionFactory.Create(MemorySearchAsync, "memory_search",
                "在 Grok memory-v2 里做字面检索（大小写不敏感），返回 global / workspace 的 topics / inbox 命中" +
                "（scope、文件、行号、行文本）。记忆是历史上下文，采信前要与当前仓库和会话证据核对。"),
            AIFunctionFactory.Create(CreateSessionAsync, "create_session",
                "在目标工作区新建会话并立刻发送首条 task（真实用户回合）。task 必须由你整理成可执行任务说明" +
                "（目标 / 范围 / 验收 / 约束），可以引用用户原文但不得只做转发；与用户最新消息完全相同会被拒绝。" +
                "task 必须保留用户要求的完整交付与范围，不得降级为最小切片或 MVP。" +
                "传 todoId 时先认领该 TODO（仅 Pending / Paused）并由本会话执行，完成后在会话内调 todo_complete " +
                "提交完成申请（由你验证后才算 Done）；" +
                "不传则是普通派发。"),
            AIFunctionFactory.Create(SendMessageAsync, "send_message", "向已打开的会话追加一条用户消息并发送。"),
            AIFunctionFactory.Create(StopTurnAsync, "stop_turn", "停止会话正在进行的回合（等价 Chat 停止按钮）。"),
            AIFunctionFactory.Create(CreateTodoAsync, "create_todo",
                "新建一条工作区 TODO（origin=agent，默认 Pending，order 追加末尾）。title 与 body 至少一项；" +
                "title / body / acceptance 必须保留用户要求的完整交付与范围，不得改写成最小切片、MVP 或分期缩水版。" +
                "checksJson 是 JSON 数组，元素 {kind:\"command\",command,expectExit?} 或 " +
                "{kind:\"fileContains\",path,pattern,expect?:\"present\"|\"absent\"}。"),
            AIFunctionFactory.Create(CreateAutomationAsync, "create_automation",
                "新建自动化作业（默认 enabled=true、channels=[] 即不推送；传 \"*\" / \"@all\" 表示全部启用渠道）。scheduleKind=cron 时 cron 必填 " +
                "（5 段 cron，如 \"0 9 * * *\"）；scheduleKind=turn 表示主回合后触发。" +
                "workspace 可传 \"@super\"（Super 回合，仅 cron）或 \"@all\"（所有工作区的主回合，仅 turn）；" +
                "channels 指定飞书渠道名；script 是脚本路径（@all 作业必须是绝对路径），input=none/primaryOutput，" +
                "task 与 script 至少一项即可省掉 prompt。" +
                "action=jobToggle 时创建「启停主作业」作业：targetJobId 指定 @all turn 作业，targetEnabled=true 到点打开、false 到点关闭。"),
            AIFunctionFactory.Create(CapabilitiesAsync, "coax_capabilities", "列出已登记的 Coax 命令与参数摘要。"),
            AIFunctionFactory.Create(DoAsync, "coax_do",
                "执行一条已登记的 Coax 命令，返回 {ok,data?,error?,permission?}。" +
                "需要授权的命令在会话流弹出授权卡并挂起等待用户决定：批准后本次调用继续执行并返回结果；" +
                "拒绝返回 PERMISSION_DENIED（不要重试、不要换写法绕过）；超时 PERMISSION_TIMEOUT；" +
                "回合被停止 PERMISSION_CANCELLED。自动继续轮不弹卡，返回 PERMISSION_REQUIRED_AUTO。"),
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

    internal async Task<object> ReadFileAsync(string workspace, string path,
        int maxBytes = DefaultMaxBytes, CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(_host, workspace).ConfigureAwait(false)) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!SuperagentPaths.TryResolveReadable(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error ?? "路径无效");
        if (!File.Exists(full)) return Fail("FILE_NOT_FOUND", "文件不存在：" + path);

        if (ImageMimeOf(full) is { } imageMime)
            return await ReadImageAsync(root, full, imageMime, ct).ConfigureAwait(false);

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
                ["path"] = SuperagentPaths.DisplayPath(root, full),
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

    /// <summary>图片读取结果上限：缩放 / 转码后仍超过它就报错，避免超大图塞进上下文与 session.json。</summary>
    private const int MaxImageResultBytes = 4 * 1024 * 1024;

    private static string? ImageMimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => null,
    };

    /// <summary>图片按 <see cref="ImageSendPolicy"/> 缩放 / 转码后作为图像内容返回，文本元数据随图一起进工具结果。</summary>
    private async Task<object> ReadImageAsync(string root, string full, string sourceMime, CancellationToken ct)
    {
        var size = new FileInfo(full).Length;
        if (size > ViewImageService.MaxImageBytes)
            return Fail("IMAGE_TOO_LARGE", $"图片超过上限（{size} bytes > {ViewImageService.MaxImageBytes}）：{full}");

        byte[] raw;
        try
        {
            raw = await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail("READ_FAILED", "读取失败：" + ex.Message);
        }

        using var decoded = SkiaSharp.SKBitmap.Decode(raw);
        if (decoded is null) return Fail("IMAGE_DECODE_FAILED", "无法解码为图片：" + full);

        var bytes = raw;
        var mime = sourceMime;
        var width = decoded.Width;
        var height = decoded.Height;
        var plan = ImageSendPolicy.For(width, height, raw.LongLength);
        if (plan.Scale)
        {
            var shaped = ImageSendPolicy.Apply(raw, "", width, height, plan);
            if (shaped.Scaled)
            {
                bytes = shaped.Bytes;
                mime = "image/jpeg";
                width = shaped.Width;
                height = shaped.Height;
            }
        }
        if (bytes.Length > MaxImageResultBytes)
            return Fail("IMAGE_TOO_LARGE", $"图片缩放后仍超过上限（{bytes.Length} bytes）：{full}");

        var display = SuperagentPaths.DisplayPath(root, full);
        return new AIContent[]
        {
            new TextContent($"[图片] {display} · {mime} · {width}x{height} · {bytes.Length} bytes"),
            new DataContent(bytes, mime),
        };
    }

    internal async Task<string> ListDirAsync(string workspace, string path = ".", CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(_host, workspace).ConfigureAwait(false)) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!SuperagentPaths.TryResolveReadable(root, path, out var full, out var error))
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
            return Ok(new JsonObject { ["path"] = SuperagentPaths.DisplayPath(root, full), ["entries"] = entries });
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

    // ───────────────────────────── Grok 记忆（memory-v2，只读） ─────────────────────────────

    internal async Task<string> MemoryListAsync(string workspace = "", string scope = "all",
        CancellationToken ct = default)
    {
        if (await ResolveMemoryWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } path)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);

        var snapshots = _memory.List(path, scope);
        var scopes = new JsonArray();
        foreach (var snapshot in snapshots)
        {
            var topics = new JsonArray();
            foreach (var file in snapshot.Topics)
            {
                topics.Add((JsonNode)new JsonObject
                {
                    ["path"] = file.Path,
                    ["bytes"] = file.Bytes,
                    ["updatedAt"] = file.UpdatedAt == default ? null : file.UpdatedAt.ToString("O"),
                });
            }
            var observations = new JsonArray();
            foreach (var file in snapshot.Observations)
            {
                observations.Add((JsonNode)new JsonObject
                {
                    ["path"] = file.Path,
                    ["bytes"] = file.Bytes,
                    ["updatedAt"] = file.UpdatedAt == default ? null : file.UpdatedAt.ToString("O"),
                });
            }
            scopes.Add((JsonNode)new JsonObject
            {
                ["scope"] = snapshot.Scope,
                ["directory"] = snapshot.Directory,
                ["exists"] = snapshot.Exists,
                ["index"] = snapshot.Index,
                ["indexTruncated"] = snapshot.IndexTruncated,
                ["topics"] = topics,
                ["observations"] = observations,
                ["truncated"] = snapshot.Truncated,
            });
        }
        return Ok(new JsonObject
        {
            ["workspace"] = path,
            ["root"] = _memory.Root,
            ["scopes"] = scopes,
        });
    }

    internal async Task<string> MemoryGetAsync(string path, string workspace = "", int? from = null,
        int? lines = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return Fail("ARG_REQUIRED", "path 不能为空");
        if (await ResolveMemoryWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } resolved)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);

        var file = _memory.Read(resolved, path, out var error, from, lines);
        if (file is null) return Fail("MEMORY_FILE_NOT_FOUND", error ?? "记忆文件不存在：" + path);
        return Ok(new JsonObject
        {
            ["workspace"] = resolved,
            ["scope"] = file.Scope,
            ["path"] = file.Path,
            ["totalLines"] = file.TotalLines,
            ["from"] = file.FromLine,
            ["lines"] = file.ReturnedLines,
            ["truncated"] = file.Truncated,
            ["content"] = file.Content,
        });
    }

    internal async Task<string> MemorySearchAsync(string query, string workspace = "", string scope = "all",
        int? limit = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Fail("ARG_REQUIRED", "query 不能为空");
        if (await ResolveMemoryWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } resolved)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);

        var outcome = _memory.Search(resolved, query, scope, limit);
        var matches = new JsonArray();
        foreach (var match in outcome.Matches)
        {
            matches.Add((JsonNode)new JsonObject
            {
                ["scope"] = match.Scope,
                ["path"] = match.Path,
                ["line"] = match.Line,
                ["text"] = match.Text,
            });
        }
        var data = new JsonObject
        {
            ["workspace"] = resolved,
            ["query"] = query,
            ["status"] = outcome.Status,
            ["matches"] = matches,
            ["filesScanned"] = outcome.FilesScanned,
            ["truncated"] = outcome.Truncated,
        };
        if (!string.IsNullOrEmpty(outcome.Note)) data["note"] = outcome.Note;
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

    // 查询类工具复用命令面（automation.get / automation.logs / config.read / todo.get），
    // 参数校验与宿主实现只有一份，工具面与 coax_do 的行为保持一致。
    // 宿主 TODO 的 fileContains 按字面量匹配（TodoEvidenceVerifier.Matches），固定字符串 automation\.get 保留在此。

    internal Task<string> AutomationGetAsync(string id, string? workspace = null,
        CancellationToken ct = default) =>
        CommandAsync("automation.get", CommandArgs(("id", id), ("workspace", workspace)), ct);

    internal Task<string> AutomationLogsAsync(string id, string? workspace = null, int limit = 20,
        CancellationToken ct = default) =>
        CommandAsync("automation.logs",
            CommandArgs(("id", id), ("workspace", workspace), ("limit", limit)), ct);

    internal Task<string> ConfigReadAsync(string target, CancellationToken ct = default) =>
        CommandAsync("config.read", CommandArgs(("target", target)), ct);

    internal Task<string> TodoGetAsync(string workspace, string id, CancellationToken ct = default) =>
        CommandAsync("todo.get", CommandArgs(("workspace", workspace), ("id", id)), ct);

    /// <summary>执行已登记命令并原样返回 <c>{ok,data?,error?}</c>；空值参数不落键。</summary>
    private async Task<string> CommandAsync(string name, JsonObject? args, CancellationToken ct)
    {
        var result = await _registry.ExecuteAsync(name, args, approved: false, ct, autoContinue: _autoTurn)
            .ConfigureAwait(false);
        return result.ToJson().ToJsonString(ResultJson);
    }

    private static JsonObject CommandArgs(params (string Name, object? Value)[] entries)
    {
        var args = new JsonObject();
        foreach (var (name, value) in entries)
        {
            switch (value)
            {
                case null: break;
                case string text when string.IsNullOrWhiteSpace(text): break;
                case string text: args[name] = text; break;
                case bool flag: args[name] = flag; break;
                case int number: args[name] = number; break;
                default: args[name] = value.ToString(); break;
            }
        }
        return args;
    }

    internal Task<string> CreateTodoAsync(string workspace, string? title = null, string? body = null,
        string? acceptance = null, string? checksJson = null, int? order = null, CancellationToken ct = default) =>
        // 与 coax_do("todo.create") 走同一门禁：checksJson 含命令检查项需用户授权。
        CommandAsync("todo.create",
            CommandArgs(("workspace", workspace), ("title", title), ("body", body), ("acceptance", acceptance),
                ("checksJson", checksJson), ("order", order)), ct);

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
        string? script = null, string? task = null, string? input = null, string? precheck = null,
        CancellationToken ct = default)
    {
        // 与 coax_do("automation.create") 走同一门禁：script / precheck / task 需用户授权。
        var args = new JsonObject
        {
            ["workspace"] = workspace,
            ["name"] = name,
            ["prompt"] = prompt ?? "",
            ["scheduleKind"] = scheduleKind,
            ["enabled"] = enabled,
        };
        if (cron is not null) args["cron"] = cron;
        if (channels is not null)
            args["channels"] = new JsonArray(channels.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
        if (action is not null) args["action"] = action;
        if (targetJobId is not null) args["targetJobId"] = targetJobId;
        if (targetEnabled is not null) args["targetEnabled"] = targetEnabled.Value;
        if (script is not null) args["script"] = script;
        if (task is not null) args["task"] = task;
        if (input is not null) args["input"] = input;
        if (precheck is not null) args["precheck"] = precheck;
        return await CommandAsync("automation.create", args, ct).ConfigureAwait(false);
    }

    internal static async Task<SuperagentOutcome> CreateAutomationCoreAsync(ISuperagentToolHost host,
        string workspace, string name, string prompt, string scheduleKind, string? cron, bool enabled,
        IReadOnlyList<string>? channels = null, string? action = null, string? targetJobId = null,
        bool? targetEnabled = null, SuperagentAutomationFields? fields = null, CancellationToken ct = default)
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
                    "targetJobId 必须指向一个 @all 的主作业");
            var toggleId = AutomationId(cleanName);
            var toggleAction = new CronJobAction(CronJobAction.JobToggle, target.Id, targetEnabled ?? true);
            var writtenToggle = await host.Ui.InvokeAsync(
                () => host.SuperagentCreateAutomation(AutomationService.ControlTarget, toggleId, cleanName,
                    "启停主作业", "cron", schedule, enabled, null, toggleAction)).ConfigureAwait(false);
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
        var taskText = string.IsNullOrWhiteSpace(fields?.Task) ? null : fields!.Task!.Trim();
        var scriptText = string.IsNullOrWhiteSpace(fields?.Script) ? null : fields!.Script!.Trim();
        if (cleanPrompt.Length == 0 && taskText is null && scriptText is null)
            return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "prompt 不能为空（脚本 / 任务作业可只填 script / task）");
        if (fields?.Input is { } input && input.Length > 0 &&
            !string.Equals(input, "none", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(input, "primaryOutput", StringComparison.OrdinalIgnoreCase))
            return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "input 只能是 none 或 primaryOutput");
        string path;
        if (AutomationService.IsAllWorkspacesTarget(workspace))
        {
            if (kind != "turn")
                return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "@all 只支持主回合触发");
            path = AutomationService.AllWorkspacesTarget;
        }
        else if (AutomationService.IsSuperTarget(workspace))
        {
            if (kind != "cron")
                return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "@super 只支持定时触发");
            if (taskText is not null || scriptText is not null || !string.IsNullOrWhiteSpace(fields?.Precheck) ||
                fields?.ReuseSession == true || fields?.RunAgent == true)
                return SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS",
                    "Super 目标只支持纯提示词定时作业：不支持 task / script / precheck / reuseSession / runAgent");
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

        // 渠道：去空白、去重（大小写不敏感）；空数组 = 不推送，"*"/"@all" = 全部启用渠道。
        var cleanChannels = channels?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 跨工作区（@all）作业的脚本会随触发工作区解释，只接受绝对路径。
        if (AutomationService.ValidateCrossWorkspaceScript(path, scriptText) is { } scriptError)
            return SuperagentOutcome.Fail("AUTOMATION_BAD_SCRIPT_PATH", scriptError);

        var id = AutomationId(cleanName);
        var written = await host.Ui.InvokeAsync(
            () => host.SuperagentCreateAutomation(path, id, cleanName, cleanPrompt, kind, schedule, enabled,
                cleanChannels, null, fields)).ConfigureAwait(false);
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
            ["precheck"] = job.Precheck,
            ["task"] = job.Task,
            ["script"] = job.Script,
            ["input"] = job.Input,
            ["reuseSession"] = job.ReuseSession,
            ["missedRunGraceMinutes"] = job.MissedRunGraceMinutes,
            ["runAgent"] = job.RunAgent,
            ["agentPrompt"] = job.AgentPrompt,
            ["agentTimeoutMs"] = job.AgentTimeoutMs,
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
                ["requiresApproval"] = descriptor.RequiresApproval || descriptor.Destructive,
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

    // ───────────────────────────── 邮箱（独立进程 Coax.MailService） ─────────────────────────────

    internal Task<string> MailStatusAsync(CancellationToken ct = default) =>
        RunMailAsync("mail.status", new JsonObject(), ct);

    internal Task<string> MailAccountsAsync(CancellationToken ct = default) =>
        RunMailAsync("mail.accounts", new JsonObject(), ct);

    internal Task<string> MailAccountUpsertAsync(System.Text.Json.JsonElement account,
        CancellationToken ct = default) =>
        RunMailAsync("mail.account.upsert",
            new JsonObject { ["account"] = JsonNode.Parse(account.GetRawText()) }, ct);

    internal Task<string> MailTestAsync(string account, CancellationToken ct = default) =>
        RunMailAsync("mail.test", new JsonObject { ["account"] = account }, ct);

    internal Task<string> MailListAsync(string account, string? folder = null, int limit = 20,
        int? beforeUid = null, CancellationToken ct = default)
    {
        var args = new JsonObject { ["account"] = account, ["limit"] = Math.Clamp(limit, 1, 50) };
        if (!string.IsNullOrWhiteSpace(folder)) args["folder"] = folder;
        if (beforeUid is { } before) args["beforeUid"] = before;
        return RunMailAsync("mail.list", args, ct);
    }

    internal Task<string> MailReadAsync(string account, int uid, string? folder = null, int maxChars = 8000,
        CancellationToken ct = default)
    {
        var args = new JsonObject
        {
            ["account"] = account,
            ["uid"] = uid,
            ["maxChars"] = Math.Clamp(maxChars, 500, 20_000),
        };
        if (!string.IsNullOrWhiteSpace(folder)) args["folder"] = folder;
        return RunMailAsync("mail.read", args, ct);
    }

    internal Task<string> MailSendAsync(string account, string to, string subject, string text,
        CancellationToken ct = default) =>
        RunMailAsync("mail.send", new JsonObject
        {
            ["account"] = account,
            ["to"] = to,
            ["subject"] = subject,
            ["text"] = text,
        }, ct);

    internal Task<string> MailRulesAsync(CancellationToken ct = default) =>
        RunMailAsync("mail.rules", new JsonObject(), ct);

    internal Task<string> MailRuleValidateAsync(System.Text.Json.JsonElement rule, CancellationToken ct = default) =>
        RunMailAsync("mail.rule.validate", new JsonObject { ["rule"] = JsonNode.Parse(rule.GetRawText()) }, ct);

    internal Task<string> MailRuleUpsertAsync(System.Text.Json.JsonElement rule, CancellationToken ct = default) =>
        RunMailAsync("mail.rule.upsert", new JsonObject { ["rule"] = JsonNode.Parse(rule.GetRawText()) }, ct);

    internal Task<string> MailRuleDeleteAsync(string id, CancellationToken ct = default) =>
        RunMailAsync("mail.rule.delete", new JsonObject { ["id"] = id }, ct);

    internal Task<string> MailQueueAsync(int limit = 20, CancellationToken ct = default) =>
        RunMailAsync("mail.queue", new JsonObject { ["limit"] = Math.Clamp(limit, 1, 50) }, ct);

    internal Task<string> MailLogAsync(int limit = 50, CancellationToken ct = default) =>
        RunMailAsync("mail.log", new JsonObject { ["limit"] = Math.Clamp(limit, 1, 200) }, ct);

    private async Task<string> RunMailAsync(string command, JsonObject args, CancellationToken ct)
    {
        var result = await _registry.ExecuteAsync(command, args, approved: false, ct, autoContinue: _autoTurn)
            .ConfigureAwait(false);
        return result.ToJson().ToJsonString(ResultJson);
    }

    // ───────────────────────────── 公共 ─────────────────────────────

    internal static async Task<string?> ResolveWorkspaceAsync(ISuperagentToolHost host, string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        return await host.Ui.InvokeAsync(() => host.SuperagentResolveWorkspace(workspace)).ConfigureAwait(false);
    }

    /// <summary>记忆工具的工作区解析：显式传入按 label / 路径解析，省略时取当前激活工作区。</summary>
    internal static async Task<string?> ResolveMemoryWorkspaceAsync(ISuperagentToolHost host, string workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace))
            return await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false);
        var rows = await host.Ui.InvokeAsync(host.SuperagentListWorkspaces).ConfigureAwait(false);
        return rows.FirstOrDefault(row => row.Active)?.Path;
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
