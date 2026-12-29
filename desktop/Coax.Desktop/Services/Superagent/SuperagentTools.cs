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
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.AI;

using Coax.Desktop.Services.Todo;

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
/// <summary>能力与注册表共用的操作结果：<see cref="Error"/> 为 null 表示成功。</summary>
public sealed record SuperagentOutcome(JsonNode? Data, string? Error, string? Message)
{
    public static SuperagentOutcome Ok(JsonNode? data = null) => new(data, null, null);

    public static SuperagentOutcome Fail(string error, string message) => new(null, error, message);
}

/// <summary>
/// Super 能力对窗口的依赖（设计文档 §4.2）。所有成员在 UI 线程调用；能力实现负责经
/// <see cref="Ui"/> 封送。本接口只保留「非桌面不可」的能力：工作区视图、会话派发、
/// TODO / 自动化的写入与只读投影。
/// <para>
/// 能力以「命令 + 通用工具面」的形式经能力通道暴露（<see cref="SuperagentCapabilityServer"/>），
/// 桌面不再为每个工具写 AIFunction 包装，也不再持有 agent 循环。
/// </para>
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
/// 通用工具面（文件 / 检索 / 记忆 / 搜索）的桌面实现 + 命令核心。
/// <para>
/// 这些方法是能力的**实现**，由能力通道按 <c>tools/list</c> 声明直接调用；这里不再登记
/// MAF <c>AIFunction</c>，工具声明一律由服务端清单驱动。写操作（会话派发 / TODO / 自动化）
/// 复用命令注册表的同一份核心（<c>*CoreAsync</c>），两条路径不复制业务逻辑。
/// </para>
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
    private readonly WebSearch _webSearch = new();
    private readonly GrokMemoryStore _memory = new();
    private bool _autoTurn;

    /// <summary>search.apiKey 已配置：<c>web_search</c> 才进入工具清单。</summary>
    public bool SearchAvailable => WebSearch.IsConfigured();

    /// <summary>本回合是否为自动继续轮：能力通道据此决定审批门禁（自动轮不弹卡）。</summary>
    internal bool AutoTurn => _autoTurn;

    private readonly CoaxCommandRegistry? _registry;

    /// <summary>命令注册表只为单测适配层保留（生产由能力通道直接分发命令）。</summary>
    public SuperagentTools(ISuperagentToolHost host, CoaxCommandRegistry? registry = null)
    {
        _host = host;
        _registry = registry;
    }

    internal ISuperagentToolHost HostForTests => _host;

    internal CoaxCommandRegistry? RegistryForTests => _registry;

    /// <summary>新用户回合：重置「每轮最多 1 个 create_session」限额；自动继续轮拒绝需授权命令。</summary>
    public void BeginTurn(bool autoContinue = false)
    {
        _autoTurn = autoContinue;
        // 限额由窗口宿主统一计数：coax_do("session.create") 与工具走同一个数字。
        _host.SuperagentResetCreateLimit();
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

    // ───────────────────────────── 命令核心（与 coax_do 同一实现） ─────────────────────────────

    /// <summary>
    /// create_session 的唯一实现：工具面与 <c>coax_do("session.create")</c> 都走这里，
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
            // 只投影元数据：prompt / task / script 正文留给查询命令。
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

    private static string Ok(JsonObject data) =>
        new JsonObject { ["ok"] = true, ["data"] = data }.ToJsonString(ResultJson);

    private static string Fail(string code, string message) =>
        new JsonObject { ["ok"] = false, ["error"] = code, ["message"] = message }.ToJsonString(ResultJson);
}
