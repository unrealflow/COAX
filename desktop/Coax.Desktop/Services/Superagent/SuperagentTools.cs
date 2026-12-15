using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>Super agent 可识别的驻留 / 已登记工作区（设计文档 §4.2 的 <c>list_workspaces</c>）。</summary>
public sealed record SuperagentWorkspaceInfo(string Path, string Label, bool Active, bool Busy, int SessionCount);

/// <summary>最近会话的只读元数据（不读正文）。</summary>
public sealed record SuperagentRecentSessionInfo(string Id, string Title, DateTimeOffset UpdatedAt);

/// <summary>TODO 只读元数据（不返回正文）。</summary>
public sealed record SuperagentTodoInfo(string Id, string Title, string Status, DateTimeOffset UpdatedAt, string? BlockedReason);

/// <summary><c>create_session</c> 的结果。</summary>
public sealed record SuperagentCreatedSessionInfo(string SessionId, string LocalId, string Title, string Workspace);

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

    Task<SuperagentCreatedSessionInfo?> SuperagentCreateSessionAsync(string workspace, string prompt);

    Task<bool> SuperagentSendMessageAsync(string sessionId, string text);

    Task<bool> SuperagentStopTurnAsync(string sessionId);

    IReadOnlyList<SuperagentRecentSessionInfo> SuperagentListRecentSessions(string workspace, int limit);

    IReadOnlyList<SuperagentTodoInfo> SuperagentListTodos(string workspace, string status, int limit);
}

/// <summary>
/// 首批 11 个 P0 工具（设计文档 §4.2 / 命令面 §1）。只读文件工具直接读工作区文件系统，
/// 写入 / 终端 / UI 操作一律走 <see cref="CoaxCommandRegistry"/> 的 <c>coax_do</c>。
/// </summary>
public sealed class SuperagentTools
{
    public const int DefaultMaxBytes = 256 * 1024;
    public const int MaxReadBytes = 1024 * 1024;
    public const int DefaultGrepResults = 50;
    public const int MaxGrepResults = 200;
    public const int MaxTodos = 50;

    private static readonly string[] SkippedDirectories = [".git", "bin", "obj", "node_modules", ".vs", "artifacts"];

    private readonly ISuperagentToolHost _host;
    private readonly CoaxCommandRegistry _registry;
    private bool _autoTurn;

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
    public IReadOnlyList<AITool> CreateTools() =>
    [
        AIFunctionFactory.Create(ListWorkspacesAsync, "list_workspaces", "列出工作区（label/path/active/busy/sessionCount）。"),
        AIFunctionFactory.Create(ListRecentSessionsAsync, "list_recent_sessions", "列出某工作区最近会话的标题与更新时间（不读正文）。"),
        AIFunctionFactory.Create(ListTodosAsync, "list_todos", "列出 TODO 元数据；status=needs-you 表示 Blocked|Failed。"),
        AIFunctionFactory.Create(ReadFileAsync, "read_file", "读取工作区内文本文件（按工作区根解析，拒绝越界）。"),
        AIFunctionFactory.Create(ListDirAsync, "list_dir", "列出工作区内一层目录项。"),
        AIFunctionFactory.Create(GrepAsync, "grep", "在工作区内按正则搜索文件内容。"),
        AIFunctionFactory.Create(CreateSessionAsync, "create_session", "在目标工作区新建会话并立刻发送首条 prompt（真实用户回合）。"),
        AIFunctionFactory.Create(SendMessageAsync, "send_message", "向已打开的会话追加一条用户消息并发送。"),
        AIFunctionFactory.Create(StopTurnAsync, "stop_turn", "停止会话正在进行的回合（等价 Chat 停止按钮）。"),
        AIFunctionFactory.Create(CapabilitiesAsync, "coax_capabilities", "列出已登记的 Coax 命令与参数摘要。"),
        AIFunctionFactory.Create(DoAsync, "coax_do", "执行一条已登记的 Coax 命令，返回 {ok,data?,error?,permission?}。"),
    ];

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
        if ((await ResolveWorkspaceAsync(workspace).ConfigureAwait(false)) is not { } path)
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
            });
        }
        return Ok(new JsonObject { ["workspace"] = path, ["sessions"] = array });
    }

    internal async Task<string> ListTodosAsync(string workspace, string status = "needs-you",
        int limit = 20, CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(workspace).ConfigureAwait(false)) is not { } path)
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
        if ((await ResolveWorkspaceAsync(workspace).ConfigureAwait(false)) is not { } root)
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
        if ((await ResolveWorkspaceAsync(workspace).ConfigureAwait(false)) is not { } root)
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

    internal async Task<string> GrepAsync(string workspace, string pattern,
        string? glob = null, int maxResults = DefaultGrepResults, CancellationToken ct = default)
    {
        if ((await ResolveWorkspaceAsync(workspace).ConfigureAwait(false)) is not { } root)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        Regex regex;
        try { regex = new Regex(pattern, RegexOptions.Compiled, TimeSpan.FromMilliseconds(250)); }
        catch (Exception ex) { return Fail("PATTERN_INVALID", "正则无效：" + ex.Message); }

        var limit = Math.Clamp(maxResults, 1, MaxGrepResults);
        var hits = new JsonArray();
        try
        {
            foreach (var file in EnumerateFiles(root, glob))
            {
                if (hits.Count >= limit) break;
                if (ct.IsCancellationRequested) break;
                FileInfo info;
                try { info = new FileInfo(file); } catch (Exception) { continue; }
                if (!info.Exists || info.Length > 8 * 1024 * 1024) continue;
                string text;
                try { text = File.ReadAllText(file, Encoding.UTF8); } catch (Exception) { continue; }
                var lines = text.Split('\n');
                for (var i = 0; i < lines.Length && hits.Count < limit; i++)
                {
                    if (!regex.IsMatch(lines[i])) continue;
                    hits.Add((JsonNode)new JsonObject
                    {
                        ["path"] = Path.GetRelativePath(root, file).Replace('\\', '/'),
                        ["line"] = i + 1,
                        ["text"] = lines[i].Length <= 400 ? lines[i] : lines[i][..400] + "…",
                    });
                }
            }
            return Ok(new JsonObject { ["matches"] = hits, ["truncated"] = hits.Count >= limit });
        }
        catch (Exception ex)
        {
            return Fail("GREP_FAILED", "搜索失败：" + ex.Message);
        }
    }

    private static IEnumerable<string> EnumerateFiles(string root, string? glob)
    {
        // 根的真实路径只解析一次；每个目录项再按真实路径校验（§4.2 符号链接边界）。
        var realRoot = SuperagentPaths.RealRoot(root);
        if (realRoot is null) yield break;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception) { continue; }
            foreach (var entry in entries)
            {
                if (!SuperagentPaths.IsEntryInside(root, realRoot, entry)) continue;
                if (Directory.Exists(entry))
                {
                    var name = Path.GetFileName(entry);
                    if (SkippedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    stack.Push(entry);
                    continue;
                }
                if (!string.IsNullOrEmpty(glob) &&
                    !FileSystemName.MatchesSimpleExpression(glob, Path.GetFileName(entry), ignoreCase: true))
                    continue;
                yield return entry;
            }
        }
    }

    // ───────────────────────────── 会话 ─────────────────────────────

    internal async Task<string> CreateSessionAsync(string workspace, string prompt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return Fail("PROMPT_REQUIRED", "prompt 不能为空");
        if (!_host.SuperagentCanCreateSession)
            return Fail("LIMIT_CREATE_SESSION", "一轮最多创建 1 个会话；请等本轮结束或用户发新消息");
        if ((await ResolveWorkspaceAsync(workspace).ConfigureAwait(false)) is null)
            return Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);

        var created = await _host.Ui.InvokeAsync(
            () => _host.SuperagentCreateSessionAsync(workspace, prompt)).ConfigureAwait(false);
        if (created is null)
            return Fail("SESSION_CREATE_FAILED", "会话未创建（额度已满或 agent 启动失败）");
        return Ok(new JsonObject
        {
            ["sessionId"] = created.SessionId,
            ["localId"] = created.LocalId,
            ["title"] = created.Title,
            ["workspace"] = created.Workspace,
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
        return Task.FromResult(Ok(new JsonObject { ["commands"] = array }));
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
        return result.ToJson().ToJsonString();
    }

    // ───────────────────────────── 公共 ─────────────────────────────

    private async Task<string?> ResolveWorkspaceAsync(string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        return await _host.Ui.InvokeAsync(() => _host.SuperagentResolveWorkspace(workspace)).ConfigureAwait(false);
    }

    private static string Ok(JsonObject data) =>
        new JsonObject { ["ok"] = true, ["data"] = data }.ToJsonString();

    private static string Fail(string code, string message) =>
        new JsonObject { ["ok"] = false, ["error"] = code, ["message"] = message }.ToJsonString();
}
