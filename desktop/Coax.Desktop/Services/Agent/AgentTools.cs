using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.AI;

using Coax.Desktop.Services.Todo;

namespace Coax.Desktop.Services.Agent;

/// <summary>Agent 可识别的驻留 / 已登记工作区（设计文档 §4.2 的 <c>list_workspaces</c>）。</summary>
public sealed record AgentWorkspaceInfo(string Path, string Label, bool Active, bool Busy, int SessionCount);

/// <summary>
/// 最近会话的只读元数据（不读正文）。<see cref="Busy"/> 表示该会话正在跑回合；
/// <see cref="Unread"/> 是 UI 层「自上次激活后新增且未查看」的行数（未打开的会话按 0 计）。
/// <see cref="Status"/>：running / unread / idle。
/// </summary>
public sealed record AgentRecentSessionInfo(string Id, string Title, DateTimeOffset UpdatedAt,
    bool Busy = false, int Unread = 0, string Status = "idle");

/// <summary>TODO 只读元数据（不返回正文）。</summary>
public sealed record AgentTodoInfo(string Id, string Title, string Status, DateTimeOffset UpdatedAt, string? BlockedReason);

/// <summary><c>create_session</c> 的结果；<see cref="TodoId"/> 非空表示已认领该 TODO 并由本会话执行。</summary>
public sealed record AgentCreatedSessionInfo(string SessionId, string LocalId, string Title, string Workspace,
    string? TodoId, bool Claimed);

/// <summary><c>create_session</c> 的落点：<see cref="ErrorCode"/> 为 null 表示会话已创建。</summary>
public sealed record AgentSessionDispatch(AgentCreatedSessionInfo? Created, string? ErrorCode, string? Message);

/// <summary><c>create_todo</c> 写入后的摘要（不返回正文）。</summary>
public sealed record AgentTodoCreatedInfo(string Id, string Title, string Status, int Order, bool BodyTruncated);

/// <summary><c>create_todo</c> 的落点结果；<see cref="ErrorCode"/> 为 null 表示已写入。</summary>
public sealed record AgentTodoWriteResult(AgentTodoCreatedInfo? Created, string? ErrorCode, string? Message);

/// <summary><c>create_automation</c> 的落点结果；<see cref="ErrorCode"/> 为 null 表示已写入。</summary>
public sealed record AgentAutomationWriteResult(CronJob? Job, string? ErrorCode, string? Message);
/// <summary>能力与注册表共用的操作结果：<see cref="Error"/> 为 null 表示成功。</summary>
public sealed record AgentOutcome(JsonNode? Data, string? Error, string? Message)
{
    public static AgentOutcome Ok(JsonNode? data = null) => new(data, null, null);

    public static AgentOutcome Fail(string error, string message) => new(null, error, message);
}

/// <summary>
/// Super 能力对窗口的依赖（设计文档 §4.2）。所有成员在 UI 线程调用；能力实现负责经
/// <see cref="Ui"/> 封送。本接口只保留「非桌面不可」的能力：工作区视图、会话派发、
/// TODO / 自动化的写入与只读投影。
/// <para>
/// 能力以「命令 + 通用工具面」的形式经能力通道暴露（<see cref="AgentCapabilityServer"/>），
/// 桌面不再为每个工具写 AIFunction 包装，也不再持有 agent 循环。
/// </para>
/// </summary>
public interface IAgentToolHost
{
    IUiDispatcher Ui { get; }

    IReadOnlyList<AgentWorkspaceInfo> AgentListWorkspaces();

    /// <summary>把工作区引用（路径 / 显示名）解析成规范化路径；不存在返回 null。不切工作区。</summary>
    string? AgentResolveWorkspace(string workspace);

    /// <summary>确保目标工作区是当前视图并返回它的信息（<c>create_session</c> 前置）。</summary>
    Task<AgentWorkspaceInfo?> AgentEnterWorkspaceAsync(string workspace);

    /// <summary>本轮 create_session 限额是否仍可用（每轮最多 1 个；工具与 coax_do 共用同一计数器）。</summary>
    bool AgentCanCreateSession { get; }

    /// <summary>新回合开始：重置 create_session 限额。</summary>
    void AgentResetCreateLimit();

    /// <summary>
    /// 用户最新一条真实消息原文（自动继续轮不算）；没有则 null。
    /// <c>create_session</c> 的 task 复制护栏读它。
    /// </summary>
    string? AgentLatestUserText { get; }

    /// <summary>
    /// 新建会话并立刻发送 task。传 <paramref name="todoId"/> 时先认领该 TODO 并绑定执行者
    /// （认领失败返回 TODO_UNKNOWN_ID / WORKSPACE_MISMATCH / TODO_ALREADY_RUNNING / TODO_NOT_CLAIMABLE）。
    /// </summary>
    Task<AgentSessionDispatch> AgentCreateSessionAsync(string workspace, string task, string? todoId);

    Task<bool> AgentSendMessageAsync(string sessionId, string text);

    Task<bool> AgentStopTurnAsync(string sessionId);

    IReadOnlyList<AgentRecentSessionInfo> AgentListRecentSessions(string workspace, int limit);

    IReadOnlyList<AgentTodoInfo> AgentListTodos(string workspace, string status, int limit);

    /// <summary>写入该工作区 TODO（不切工作区）；参数已由工具层校验，上限 / 截断沿用 TodoPolicy。</summary>
    AgentTodoWriteResult AgentCreateTodo(string workspace, string title, string body,
        string? acceptance, IReadOnlyList<TodoCheck>? checks, int? order);

    /// <summary>全部工作区的自动化作业（只读 <see cref="AutomationService.AllJobs"/>）。</summary>
    IReadOnlyList<CronJob> AgentListAutomations();

    /// <summary>新增 / 更新自动化作业（复用 <see cref="AutomationService.UpsertJob"/>）。</summary>
    AgentAutomationWriteResult AgentCreateAutomation(string workspace, string id, string name,
        string prompt, string trigger, string cron, bool enabled, IReadOnlyList<string>? channels = null,
        CronJobAction? action = null, AgentAutomationFields? fields = null);
}

/// <summary>
/// 通用工具面（文件 / 检索 / 记忆 / 搜索）的桌面实现 + 命令核心。
/// <para>
/// 这些方法是能力的**实现**，由能力通道按 <c>tools/list</c> 声明直接调用；这里不再登记
/// MAF <c>AIFunction</c>，工具声明一律由服务端清单驱动。写操作（会话派发 / TODO / 自动化）
/// 复用命令注册表的同一份核心（<c>*CoreAsync</c>），两条路径不复制业务逻辑。
/// </para>
/// </summary>
public sealed class AgentTools
{
    public const int DefaultMaxBytes = 256 * 1024;
    public const int MaxReadBytes = 1024 * 1024;
    public const int DefaultGrepResults = AgentGrep.DefaultLimit;
    public const int MaxGrepResults = AgentGrep.MaxLimit;
    public const int MaxTodos = 50;
    public const int DefaultAutomationLimit = 100;
    public const int MaxAutomationRows = 500;

    private readonly IAgentToolHost _host;
    private readonly WebSearch _webSearch = new();
    private readonly GrokMemoryStore _memory = new();
    private readonly IWorkspaceBackend? _backend;
    private bool _autoTurn;

    /// <summary>search.apiKey 已配置：<c>web_search</c> 才进入工具清单。</summary>
    public bool SearchAvailable => WebSearch.IsConfigured();

    /// <summary>本回合是否为自动继续轮：能力通道据此决定审批门禁（自动轮不弹卡）。</summary>
    internal bool AutoTurn => _autoTurn;

    private readonly CoaxCommandRegistry? _registry;

    /// <summary>工作区执行后端：未显式注入时按当前执行环境（本机 / SSH）每次取当前。</summary>
    private IWorkspaceBackend Backend => _backend ?? WorkspaceBackends.Current;

    public AgentTools(IAgentToolHost host, CoaxCommandRegistry? registry = null, IWorkspaceBackend? backend = null)
    {
        _host = host;
        _registry = registry;
        _backend = backend;
    }

    internal IAgentToolHost HostForTests => _host;

    internal CoaxCommandRegistry? RegistryForTests => _registry;

    /// <summary>新用户回合：重置「每轮最多 1 个 create_session」限额；自动继续轮拒绝需授权命令。</summary>
    public void BeginTurn(bool autoContinue = false)
    {
        _autoTurn = autoContinue;
        // 限额由窗口宿主统一计数：coax_do("session.create") 与工具走同一个数字。
        _host.AgentResetCreateLimit();
    }

    // ───────────────────────────── 只读文件 ─────────────────────────────

    internal async Task<object> ReadFileAsync(string workspace, string path,
        int maxBytes = DefaultMaxBytes, CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!AgentPaths.TryResolveReadable(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error ?? "路径无效");
        if (!Backend.TryStat(full, out var isDir, out var length, out _) || isDir)
            return Fail("FILE_NOT_FOUND", "文件不存在：" + path);

        if (ImageMimeOf(full) is { } imageMime)
            return await ReadImageAsync(root, full, imageMime, length, ct).ConfigureAwait(false);

        var cap = Math.Clamp(maxBytes, 1, MaxReadBytes);
        var readCap = Math.Min(length, cap);
        byte[]? buffer;
        try
        {
            buffer = await Task.Run(() => Backend.ReadBytes(full, readCap), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail("READ_FAILED", "读取失败：" + ex.Message);
        }
        if (buffer is null) return Fail("READ_FAILED", "读取失败：" + path);
        var read = buffer.Length;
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
            ["path"] = AgentPaths.DisplayPath(root, full),
            ["bytes"] = read,
            ["truncated"] = length > read,
            ["text"] = text,
        });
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
    private async Task<object> ReadImageAsync(string root, string full, string sourceMime, long size,
        CancellationToken ct)
    {
        if (size > ViewImageService.MaxImageBytes)
            return Fail("IMAGE_TOO_LARGE", $"图片超过上限（{size} bytes > {ViewImageService.MaxImageBytes}）：{full}");

        byte[]? raw;
        try
        {
            raw = await Task.Run(() => Backend.ReadBytes(full, ViewImageService.MaxImageBytes), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail("READ_FAILED", "读取失败：" + ex.Message);
        }
        if (raw is null) return Fail("READ_FAILED", "读取失败：" + full);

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

        var display = AgentPaths.DisplayPath(root, full);
        return new AIContent[]
        {
            new TextContent($"[图片] {display} · {mime} · {width}x{height} · {bytes.Length} bytes"),
            new DataContent(bytes, mime),
        };
    }

    internal async Task<string> ListDirAsync(string workspace, string path = ".", CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!AgentPaths.TryResolveReadable(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error ?? "路径无效");
        if (!Backend.TryStat(full, out var isDir, out _, out _) || !isDir)
            return Fail("DIR_NOT_FOUND", "目录不存在：" + path);

        try
        {
            var entries = new JsonArray();
            foreach (var entry in Backend.ListDirectory(full))
            {
                entries.Add((JsonNode)new JsonObject
                {
                    ["name"] = entry.Name,
                    ["type"] = entry.IsDir ? "dir" : "file",
                    ["size"] = entry.IsDir ? null : entry.Length,
                    ["updatedAt"] = entry.LastWriteUtcTicks > 0
                        ? new DateTimeOffset(new DateTime(entry.LastWriteUtcTicks, DateTimeKind.Utc)).ToString("O")
                        : null,
                });
                if (entries.Count >= 500) break;
            }
            return Ok(new JsonObject { ["path"] = AgentPaths.DisplayPath(root, full), ["entries"] = entries });
        }
        catch (Exception ex)
        {
            return Fail("LIST_FAILED", "列目录失败：" + ex.Message);
        }
    }

    /// <summary>内容检索：由工作区后端执行（本机走 ripgrep / 内置扫描；SSH 走远端 rg 或逐文件扫描）。</summary>
    internal async Task<string> GrepAsync(string workspace, string pattern,
        string? glob = null, int maxResults = DefaultGrepResults, CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);

        AgentGrepOutcome outcome;
        try
        {
            outcome = await Backend.GrepAsync(root, pattern, glob, maxResults, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail("GREP_FAILED", "搜索失败：" + ex.Message);
        }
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

    // ───────────────────────────── 图片 / 写入 / 命令 ─────────────────────────────

    /// <summary><c>view_image</c>：读任意路径图片（工作区相对或绝对），按图像内容返回。</summary>
    internal async Task<object> ViewImageAsync(string workspace, string path, CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!AgentPaths.TryResolveReadable(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error ?? "路径无效");
        var mime = ImageMimeOf(full);
        if (mime is null) return Fail("UNSUPPORTED_IMAGE", "不是支持的图片类型：" + path);
        if (!Backend.TryStat(full, out var isDir, out var length, out _) || isDir)
            return Fail("FILE_NOT_FOUND", "图片不存在：" + path);
        return await ReadImageAsync(root, full, mime, length, ct).ConfigureAwait(false);
    }

    internal async Task<object> WriteFileAsync(string workspace, string path, string content,
        CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!TryResolveWritable(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error);
        if (await AuthorizeToolAsync("write_file", "写入文件", path, destructive: false, ct).ConfigureAwait(false)
            is { } denied)
            return Fail(denied, "写入未获授权：" + path);
        try
        {
            await Task.Run(() => Backend.WriteBytes(full, Encoding.UTF8.GetBytes(content ?? "")), ct)
                .ConfigureAwait(false);
            InvalidateRemoteCaches();
        }
        catch (Exception ex)
        {
            return Fail("WRITE_FAILED", "写入失败：" + ex.Message);
        }
        return Ok(new JsonObject
        {
            ["path"] = AgentPaths.DisplayPath(root, full),
            ["bytes"] = Encoding.UTF8.GetByteCount(content ?? ""),
        });
    }

    internal async Task<object> ReplaceInFileAsync(string workspace, string path, string? oldString,
        string? newString, bool replaceAll, string? editsJson, CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!TryResolveWritable(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error);
        var edits = ParseEdits(oldString, newString, replaceAll, editsJson, out var editsError);
        if (edits is null) return Fail("ARG_REQUIRED", editsError ?? "缺少 old_string / new_string 或 edits");

        if (await AuthorizeToolAsync("replace_in_file", "替换文件内容", path, destructive: false, ct)
                .ConfigureAwait(false) is { } denied)
            return Fail(denied, "替换未获授权：" + path);

        try
        {
            if (!Backend.TryStat(full, out var isDir, out var size, out _) || isDir)
                return Fail("FILE_NOT_FOUND", "文件不存在：" + path);
            if (size > MaxReplaceBytes)
                return Fail("FILE_TOO_LARGE", $"文件超过替换上限（{size} bytes > {MaxReplaceBytes}）：" + path);
            var bytes = await Task.Run(() => Backend.ReadBytes(full, size), ct).ConfigureAwait(false);
            if (bytes is null) return Fail("READ_FAILED", "读取失败：" + path);
            var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var text = Encoding.UTF8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var total = 0;
            // 先在内存里完成全部替换；任一条匹配失败都不写盘。
            foreach (var edit in edits)
            {
                var oldText = NormalizeNewlines(edit.Old, newline);
                var newText = NormalizeNewlines(edit.New, newline);
                if (oldText.Length == 0) return Fail("ARG_REQUIRED", "old_string 不能为空");
                var count = CountOccurrences(text, oldText);
                if (count == 0) return Fail("NO_MATCH", "未找到要替换的文本：" + path);
                if (count > 1 && !edit.ReplaceAll)
                    return Fail("MULTIPLE_MATCH", "old_string 命中 " + count + " 处：" + path +
                                                   "（提供更多上下文，或设置 replace_all）");
                text = edit.ReplaceAll
                    ? text.Replace(oldText, newText, StringComparison.Ordinal)
                    : ReplaceFirst(text, oldText, newText);
                total += edit.ReplaceAll ? count : 1;
            }
            var body = Encoding.UTF8.GetBytes(text);
            if (hasBom)
            {
                var withBom = new byte[body.Length + 3];
                withBom[0] = 0xEF;
                withBom[1] = 0xBB;
                withBom[2] = 0xBF;
                Buffer.BlockCopy(body, 0, withBom, 3, body.Length);
                body = withBom;
            }
            await Task.Run(() => Backend.WriteBytes(full, body), ct).ConfigureAwait(false);
            InvalidateRemoteCaches();
            return Ok(new JsonObject
            {
                ["path"] = AgentPaths.DisplayPath(root, full),
                ["replacements"] = total,
                ["bytes"] = body.Length,
            });
        }
        catch (Exception ex)
        {
            return Fail("REPLACE_FAILED", "替换失败：" + ex.Message);
        }
    }

    internal async Task<object> DeleteFileOrDirAsync(string workspace, string path, CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!TryResolveWritable(root, path, out var full, out var error))
            return Fail("PATH_REJECTED", error);
        if (string.Equals(Path.TrimEndingDirectorySeparator(full), Path.TrimEndingDirectorySeparator(root),
                StringComparison.OrdinalIgnoreCase))
            return Fail("PATH_REJECTED", "不能删除工作区根目录");
        var backend = Backend;
        if (!backend.TryStat(full, out var isDir, out _, out _))
            return Fail("NOT_FOUND", "目标不存在：" + path);
        if (await AuthorizeToolAsync("delete_file_or_dir", "删除文件或目录", path, destructive: true, ct)
                .ConfigureAwait(false) is { } denied)
            return Fail(denied, "删除未获授权：" + path);
        try
        {
            await Task.Run(() => backend.Delete(full), ct).ConfigureAwait(false);
            InvalidateRemoteCaches();
        }
        catch (Exception ex)
        {
            return Fail("DELETE_FAILED", "删除失败：" + ex.Message);
        }
        return Ok(new JsonObject
        {
            ["path"] = AgentPaths.DisplayPath(root, full),
            ["type"] = isDir ? "dir" : "file",
        });
    }

    internal async Task<object> RenameFileOrDirAsync(string workspace, string oldPath, string newPath,
        CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!TryResolveWritable(root, oldPath, out var src, out var srcError))
            return Fail("PATH_REJECTED", srcError);
        if (!TryResolveWritable(root, newPath, out var dst, out var dstError))
            return Fail("PATH_REJECTED", dstError);
        if (string.Equals(Path.TrimEndingDirectorySeparator(src), Path.TrimEndingDirectorySeparator(root),
                StringComparison.OrdinalIgnoreCase))
            return Fail("PATH_REJECTED", "不能移动工作区根目录");
        var backend = Backend;
        if (!backend.TryStat(src, out _, out _, out _)) return Fail("NOT_FOUND", "源不存在：" + oldPath);
        if (backend.TryStat(dst, out _, out _, out _)) return Fail("ALREADY_EXISTS", "目标已存在：" + newPath);
        if (await AuthorizeToolAsync("rename_file_or_dir", "移动 / 重命名文件或目录",
                oldPath + " -> " + newPath, destructive: false, ct).ConfigureAwait(false) is { } denied)
            return Fail(denied, "重命名未获授权：" + oldPath);
        try
        {
            await Task.Run(() => backend.Move(src, dst), ct).ConfigureAwait(false);
            InvalidateRemoteCaches();
        }
        catch (Exception ex)
        {
            return Fail("RENAME_FAILED", "重命名失败：" + ex.Message);
        }
        return Ok(new JsonObject
        {
            ["from"] = AgentPaths.DisplayPath(root, src),
            ["to"] = AgentPaths.DisplayPath(root, dst),
        });
    }

    internal async Task<object> ApplyPatchAsync(string workspace, string input, CancellationToken ct = default)
    {
        if (await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (string.IsNullOrWhiteSpace(input)) return Fail("ARG_REQUIRED", "input 不能为空");
        if (await AuthorizeToolAsync("apply_patch", "应用补丁修改文件", SummarizePatch(input),
                destructive: false, ct).ConfigureAwait(false) is { } denied)
            return Fail(denied, "补丁未获授权");
        var result = await Task.Run(() => AgentPatch.Apply(Backend, root, input), ct).ConfigureAwait(false);
        if (!result.Ok) return Fail("PATCH_FAILED", result.Error ?? "补丁失败");
        InvalidateRemoteCaches();
        var changed = new JsonArray();
        foreach (var path in result.Changed) changed.Add((JsonNode)JsonValue.Create(path)!);
        return Ok(new JsonObject
        {
            ["applied"] = result.Applied,
            ["files"] = changed,
        });
    }

    internal async Task<object> ShellCommandAsync(string workspace, string command, string? workdir,
        int? timeoutMs, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command)) return Fail("ARG_REQUIRED", "command 不能为空");
        var resolvedWorkspace = await ResolveFileWorkspaceAsync(_host, workspace).ConfigureAwait(false);
        var root = resolvedWorkspace ?? "";
        var cwd = root;
        if (!string.IsNullOrWhiteSpace(workdir))
        {
            if (!AgentPaths.TryResolveReadable(root, workdir, out cwd, out var cwdError))
                return Fail("PATH_REJECTED", cwdError ?? "workdir 无效");
        }
        if (cwd.Length == 0) return Fail("WORKSPACE_NOT_FOUND", "缺少工作区与 workdir");
        // 与内置 shell_command 同口径：破坏性命令在任何模式下都先拒绝。
        if (Coax.AgentProtocol.DestructiveCommandPolicy.TryFindViolation(command, hostRules: true, out var reason))
            return Fail("COMMAND_REJECTED", "命令被安全策略拒绝：" + reason);
        var backend = Backend;
        if (!backend.TryStat(cwd, out var isDir, out _, out _) || !isDir)
            return Fail("DIR_NOT_FOUND", "工作目录不存在：" + workdir);
        if (await AuthorizeToolAsync("shell_command", "执行 shell 命令", command,
                destructive: false, ct).ConfigureAwait(false) is { } denied)
            return Fail(denied, "命令未获授权");
        WorkspaceShellResult result;
        try
        {
            result = await backend.ShellAsync(command, cwd, timeoutMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Fail("COMMAND_CANCELLED", "命令已取消");
        }
        catch (Exception ex)
        {
            return Fail("COMMAND_FAILED", "命令执行失败：" + ex.Message);
        }
        var (stdout, stdoutTruncated) = TruncateOutput(result.Stdout);
        var (stderr, stderrTruncated) = TruncateOutput(result.Stderr);
        if (result.TimedOut)
            return Fail("COMMAND_TIMEOUT", "命令超时：" + (timeoutMs is { } ms ? ms + " ms" : "无时限") +
                                           "\n" + FormatShellOutput(result.ExitCode, stdout, stderr, cwd));
        return Ok(new JsonObject
        {
            ["exitCode"] = result.ExitCode,
            ["stdout"] = stdout,
            ["stderr"] = stderr,
            ["workingDirectory"] = cwd,
            ["truncated"] = stdoutTruncated || stderrTruncated,
            ["output"] = FormatShellOutput(result.ExitCode, stdout, stderr, cwd),
        });
    }

    internal async Task<object> WebGetAsync(string url, int? timeoutSeconds, bool rawHtml, bool includeHttpStatus,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return Fail("ARG_INVALID", "url 必须是 http / https 绝对地址");
        var timeout = Math.Clamp(timeoutSeconds ?? 20, 1, 120);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            using var response = await WebGetHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!(mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                  mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                  mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
                  mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)))
                return Fail("WEBGET_UNSUPPORTED", "不支持的内容类型：" + mediaType);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (buffer.Length < MaxWebGetBytes)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, MaxWebGetBytes - buffer.Length)),
                    deadline.Token).ConfigureAwait(false);
                if (read <= 0) break;
                buffer.Write(chunk, 0, read);
            }
            var text = Encoding.UTF8.GetString(buffer.ToArray());
            var isHtml = mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                         mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
            if (isHtml && !rawHtml) text = SimplifyHtml(text);
            if (includeHttpStatus)
                text = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}\nContent-Type: {mediaType}\n\n{text}";
            return Ok(new JsonObject
            {
                ["url"] = uri.ToString(),
                ["status"] = (int)response.StatusCode,
                ["contentType"] = mediaType,
                ["truncated"] = buffer.Length >= MaxWebGetBytes,
                ["text"] = text.Trim(),
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail("WEBGET_TIMEOUT", $"请求超时（{timeout} s）");
        }
        catch (Exception ex)
        {
            return Fail("WEBGET_FAILED", "请求失败：" + ex.Message);
        }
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
    internal static async Task<AgentOutcome> CreateSessionCoreAsync(
        IAgentToolHost host, string workspace, string task, string? todoId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(task))
            return AgentOutcome.Fail("TASK_REQUIRED", "task 不能为空");
        var latest = await host.Ui.InvokeAsync(() => host.AgentLatestUserText).ConfigureAwait(false);
        if (AgentTaskText.IsCopyOf(task, latest))
            return AgentOutcome.Fail("TASK_COPY_REJECTED",
                "task 与用户最新消息完全相同：请整理成可执行任务说明（目标 / 范围 / 验收 / 约束），" +
                "可以引用用户原文，但不得只做转发");
        if (!await host.Ui.InvokeAsync(() => host.AgentCanCreateSession).ConfigureAwait(false))
            return AgentOutcome.Fail("LIMIT_CREATE_SESSION", "一轮最多创建 1 个会话；请等本轮结束或用户发新消息");
        if (await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false) is not { } path)
            return AgentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);

        var boundTodoId = string.IsNullOrWhiteSpace(todoId) ? null : todoId.Trim();
        var dispatch = await host.Ui.InvokeAsync(
            () => host.AgentCreateSessionAsync(path, task, boundTodoId)).ConfigureAwait(false);
        if (dispatch.Created is not { } created)
            return AgentOutcome.Fail(dispatch.ErrorCode ?? "SESSION_CREATE_FAILED",
                dispatch.Message ?? "会话未创建（额度已满或 agent 启动失败）");
        return AgentOutcome.Ok(new JsonObject
        {
            ["sessionId"] = created.SessionId,
            ["localId"] = created.LocalId,
            ["title"] = created.Title,
            ["workspace"] = created.Workspace,
            ["todoId"] = created.TodoId,
            ["claimed"] = created.Claimed,
        });
    }

    internal static async Task<AgentOutcome> CreateTodoCoreAsync(IAgentToolHost host,
        string workspace, string? title, string? body, string? acceptance, string? checksJson, int? order,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
            return AgentOutcome.Fail("TODO_BAD_ARGS", "title 与 body 至少一项非空");
        if (!AgentChecks.TryParse(checksJson, out var checks, out var checksError))
            return AgentOutcome.Fail("TODO_BAD_ARGS", checksError ?? "checksJson 无效");
        if (await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false) is not { } path)
            return AgentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var cleanTitle = title?.Trim() ?? "";
        var cleanBody = body ?? "";
        var access = string.IsNullOrWhiteSpace(acceptance) ? null : acceptance.Trim();
        var written = await host.Ui.InvokeAsync(
            () => host.AgentCreateTodo(path, cleanTitle, cleanBody, access, checks, order)).ConfigureAwait(false);
        if (written.Created is not { } created)
            return AgentOutcome.Fail(written.ErrorCode ?? "TODO_WRITE_FAILED", written.Message ?? "写入失败");
        return AgentOutcome.Ok(new JsonObject
        {
            ["id"] = created.Id,
            ["title"] = created.Title,
            ["status"] = created.Status,
            ["order"] = created.Order,
        });
    }

    internal static async Task<AgentOutcome> CreateAutomationCoreAsync(IAgentToolHost host,
        string workspace, string name, string prompt, string scheduleKind, string? cron, bool enabled,
        IReadOnlyList<string>? channels = null, string? action = null, string? targetJobId = null,
        bool? targetEnabled = null, AgentAutomationFields? fields = null, CancellationToken ct = default)
    {
        var cleanName = name?.Trim() ?? "";
        if (cleanName.Length == 0)
            return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "name 不能为空");
        var cleanAction = string.IsNullOrWhiteSpace(action) ? "prompt" : action.Trim().ToLowerInvariant();
        if (cleanAction is not ("prompt" or "jobtoggle"))
            return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "action 只能是 prompt 或 jobToggle");
        var jobToggle = cleanAction == "jobtoggle";
        var kind = (scheduleKind ?? "").Trim().ToLowerInvariant();
        string schedule;
        switch (kind)
        {
            case "cron":
                schedule = cron?.Trim() ?? "";
                if (schedule.Length == 0)
                    return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "scheduleKind=cron 时 cron 必填");
                if (!CronExpression.TryParse(schedule, out _, out var cronError))
                    return AgentOutcome.Fail("AUTOMATION_BAD_CRON", cronError ?? "cron 表达式无效");
                break;
            case "turn":
                if (jobToggle)
                    return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "启停作业动作只支持定时触发");
                schedule = "";
                break;
            default:
                return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "scheduleKind 只能是 cron 或 turn");
        }

        if (jobToggle)
        {
            if (string.IsNullOrWhiteSpace(targetJobId))
                return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "action=jobToggle 时 targetJobId 必填");
            var target = host.AgentListAutomations().FirstOrDefault(j =>
                string.Equals(j.Id, targetJobId.Trim(), StringComparison.Ordinal)
                && j.IsTurn && AutomationService.IsAllWorkspacesTarget(j.Workspace));
            if (target is null)
                return AgentOutcome.Fail("AUTOMATION_BAD_ARGS",
                    "targetJobId 必须指向一个 @all 的主作业");
            var toggleId = AutomationId(cleanName);
            var toggleAction = new CronJobAction(CronJobAction.JobToggle, target.Id, targetEnabled ?? true);
            var writtenToggle = await host.Ui.InvokeAsync(
                () => host.AgentCreateAutomation(AutomationService.ControlTarget, toggleId, cleanName,
                    "启停主作业", "cron", schedule, enabled, null, toggleAction)).ConfigureAwait(false);
            if (writtenToggle.Job is not { } toggleJob)
                return AgentOutcome.Fail(writtenToggle.ErrorCode ?? "AUTOMATION_WRITE_FAILED",
                    writtenToggle.Message ?? "写入失败");
            return AgentOutcome.Ok(new JsonObject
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
            return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "prompt 不能为空（脚本 / 任务作业可只填 script / task）");
        if (fields?.Input is { } input && input.Length > 0 &&
            !string.Equals(input, "none", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(input, "primaryOutput", StringComparison.OrdinalIgnoreCase))
            return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "input 只能是 none 或 primaryOutput");
        string path;
        if (AutomationService.IsAllWorkspacesTarget(workspace))
        {
            if (kind != "turn")
                return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "@all 只支持主回合触发");
            path = AutomationService.AllWorkspacesTarget;
        }
        else if (AutomationService.IsSuperTarget(workspace))
        {
            if (kind != "cron")
                return AgentOutcome.Fail("AUTOMATION_BAD_ARGS", "@super 只支持定时触发");
            if (taskText is not null || scriptText is not null || !string.IsNullOrWhiteSpace(fields?.Precheck) ||
                fields?.ReuseSession == true || fields?.RunAgent == true)
                return AgentOutcome.Fail("AUTOMATION_BAD_ARGS",
                    "Coordinator 目标只支持纯提示词定时作业：不支持 task / script / precheck / reuseSession / runAgent");
            path = AutomationService.SuperTarget;
        }
        else if (await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false) is { } resolved)
        {
            path = resolved;
        }
        else
        {
            return AgentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        }

        // 渠道：去空白、去重（大小写不敏感）；空数组 = 不推送，"*"/"@all" = 全部启用渠道。
        var cleanChannels = channels?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 跨工作区（@all）作业的脚本会随触发工作区解释，只接受绝对路径。
        if (AutomationService.ValidateCrossWorkspaceScript(path, scriptText) is { } scriptError)
            return AgentOutcome.Fail("AUTOMATION_BAD_SCRIPT_PATH", scriptError);

        var id = AutomationId(cleanName);
        var written = await host.Ui.InvokeAsync(
            () => host.AgentCreateAutomation(path, id, cleanName, cleanPrompt, kind, schedule, enabled,
                cleanChannels, null, fields)).ConfigureAwait(false);
        if (written.Job is not { } job)
            return AgentOutcome.Fail(written.ErrorCode ?? "AUTOMATION_WRITE_FAILED", written.Message ?? "写入失败");
        return AgentOutcome.Ok(new JsonObject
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

    internal static async Task<AgentOutcome> ListAutomationsCoreAsync(IAgentToolHost host,
        string? workspace, bool? enabled, int limit, CancellationToken ct = default)
    {
        string? path = null;
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            path = await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false);
            if (path is null)
                return AgentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        }
        var jobs = await host.Ui.InvokeAsync(host.AgentListAutomations).ConfigureAwait(false);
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
        return AgentOutcome.Ok(new JsonObject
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

    private sealed record TextEdit(string Old, string New, bool ReplaceAll);

    private const long MaxWebGetBytes = 1024 * 1024;
    private const long MaxReplaceBytes = 16 * 1024 * 1024;
    private const int MaxShellOutputChars = 30_000;
    private static readonly string[] ProtectedSegments = [".git"];

    private static readonly HttpClient WebGetHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>文件工具的工作区解析：显式传入按 label / 路径解析，省略时取当前激活工作区。</summary>
    private static async Task<string?> ResolveFileWorkspaceAsync(IAgentToolHost host, string workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace))
            return await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false);
        var rows = await host.Ui.InvokeAsync(host.AgentListWorkspaces).ConfigureAwait(false);
        return rows.FirstOrDefault(row => row.Active)?.Path;
    }

    /// <summary>写入类路径解析：相对路径基于工作区根，解析结果必须位于工作区内且不落在受保护目录。</summary>
    private static bool TryResolveWritable(string root, string? path, out string full, out string error)
    {
        full = "";
        error = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "路径不能为空";
            return false;
        }
        if (!AgentPaths.TryResolveReadable(root, path, out full, out var resolveError))
        {
            error = resolveError ?? "路径无效";
            return false;
        }
        if (!AgentPaths.IsInside(root, full))
        {
            error = "写入路径必须位于工作区内：" + path;
            return false;
        }
        var relative = Path.GetRelativePath(root, full);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (!ProtectedSegments.Contains(segment, StringComparer.OrdinalIgnoreCase)) continue;
            error = "禁止修改受保护目录：" + segment;
            return false;
        }
        return true;
    }

    /// <summary>写 / 命令类工具审批：复用命令注册表的审批卡，自动继续轮不弹卡。</summary>
    private async Task<string?> AuthorizeToolAsync(string tool, string description, string summary, bool destructive,
        CancellationToken ct)
    {
        if (_registry is null) return "PERMISSION_REQUIRED";
        var result = await _registry.RequestToolApprovalAsync(tool, description, Shorten(summary, 240),
            destructive, _autoTurn, ct).ConfigureAwait(false);
        return result.Ok ? null : (result.Permission ?? result.Error ?? "PERMISSION_DENIED");
    }

    private static List<TextEdit>? ParseEdits(string? oldString, string? newString, bool replaceAll,
        string? editsJson, out string? error)
    {
        error = null;
        var list = new List<TextEdit>();
        if (!string.IsNullOrEmpty(oldString))
        {
            if (newString is null)
            {
                error = "提供 old_string 时必须同时提供 new_string";
                return null;
            }
            list.Add(new TextEdit(oldString, newString, replaceAll));
        }
        if (!string.IsNullOrWhiteSpace(editsJson))
        {
            try
            {
                var node = JsonNode.Parse(editsJson);
                if (node is not JsonArray array)
                {
                    error = "edits 必须是 JSON 数组";
                    return null;
                }
                foreach (var item in array)
                {
                    if (item is not JsonObject obj)
                    {
                        error = "edits 元素必须是对象";
                        return null;
                    }
                    var oldText = obj["old_string"]?.GetValue<string>();
                    var newText = obj["new_string"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(oldText) || newText is null)
                    {
                        error = "edits 元素需要 old_string 与 new_string";
                        return null;
                    }
                    var all = obj["replace_all"] is JsonValue flag && flag.TryGetValue<bool>(out var b) && b;
                    list.Add(new TextEdit(oldText, newText, all));
                }
            }
            catch (Exception ex)
            {
                error = "edits 解析失败：" + ex.Message;
                return null;
            }
        }
        if (list.Count == 0)
        {
            error = "缺少 old_string / new_string 或 edits";
            return null;
        }
        return list;
    }

    private static string NormalizeNewlines(string text, string newline)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return newline == "\r\n" ? normalized.Replace("\n", "\r\n") : normalized;
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        var index = text.IndexOf(oldValue, StringComparison.Ordinal);
        return index < 0
            ? text
            : string.Concat(text.AsSpan(0, index), newValue, text.AsSpan(index + oldValue.Length));
    }

    private static string SummarizePatch(string input)
    {
        var files = new List<string>();
        foreach (var raw in input.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("*** Add File:", StringComparison.Ordinal) ||
                line.StartsWith("*** Delete File:", StringComparison.Ordinal) ||
                line.StartsWith("*** Update File:", StringComparison.Ordinal))
                files.Add(line.Trim());
            if (files.Count >= 6) break;
        }
        return files.Count == 0 ? "(patch)" : string.Join("; ", files);
    }

    private static (string Text, bool Truncated) TruncateOutput(string text)
    {
        if (text.Length <= MaxShellOutputChars) return (text, false);
        return (text[..MaxShellOutputChars] + "\n…(truncated)", true);
    }

    private static string FormatShellOutput(int exitCode, string stdout, string stderr, string workdir)
    {
        var builder = new StringBuilder();
        builder.Append("exit code: ").Append(exitCode).AppendLine();
        if (stdout.Length > 0) builder.AppendLine("stdout:").AppendLine(stdout);
        if (stderr.Length > 0) builder.AppendLine("stderr:").AppendLine(stderr);
        return builder.ToString().TrimEnd();
    }

    private static string SimplifyHtml(string html)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(html, "<(script|style)[^>]*>.*?</\\1>", " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.Singleline);
        text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static string Shorten(string text, int max)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }

    private void InvalidateRemoteCaches()
    {
        if (!Backend.IsRemote) return;
        RemoteFs.InvalidateStatCache();
        RemoteFs.InvalidateWalk();
    }

    internal static async Task<string?> ResolveWorkspaceAsync(IAgentToolHost host, string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        return await host.Ui.InvokeAsync(() => host.AgentResolveWorkspace(workspace)).ConfigureAwait(false);
    }

    /// <summary>记忆工具的工作区解析：显式传入按 label / 路径解析，省略时取当前激活工作区。</summary>
    internal static async Task<string?> ResolveMemoryWorkspaceAsync(IAgentToolHost host, string workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace))
            return await ResolveWorkspaceAsync(host, workspace).ConfigureAwait(false);
        var rows = await host.Ui.InvokeAsync(host.AgentListWorkspaces).ConfigureAwait(false);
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
