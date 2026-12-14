using System;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>四个 MCP 端点背后的工具实现（plan §4.6）。</summary>
public sealed class McpToolSurfaceOptions
{
    public required string Cwd { get; init; }

    public required WciIndex Wci { get; init; }

    /// <summary>已退役的 <c>store.json</c>（只读）：<c>host_context</c> 仅回报其路径与退役标记。</summary>
    public required MemoryStore Memory { get; init; }

    public required WorkerPool Workers { get; init; }

    public required WorkflowRunner Workflows { get; init; }

    /// <summary>view_image（原生解码 + OCR）。</summary>
    public ViewImageService? ViewImage { get; init; }

    /// <summary>browser（Edge/Chrome + CDP）。</summary>
    public BrowserCdp? Browser { get; init; }

    /// <summary>ask_user：接到主界面的提问表单（复用 ElicitationCardRow + TaskCompletionSource）。</summary>
    public Func<JsonObject, CancellationToken, Task<JsonObject>>? AskUser { get; init; }

    /// <summary>host_context 的应用内状态段（工作区地图 / 打开项 / 会话状态由 VM 提供）。</summary>
    public Func<JsonObject>? AppSnapshot { get; init; }

    /// <summary>Keep/Undo 快照联动：action = list | keep | undo（all 可选）。</summary>
    public Func<JsonObject, Task<JsonObject>>? ChangeSnapshot { get; init; }

    /// <summary>session_export：(caller, workerId, cwd, includeThoughts) → 导出结果 JSON。</summary>
    public Func<string, string?, string?, bool, CancellationToken, Task<JsonObject>>? ExportSession { get; init; }

    /// <summary>search：DeepSeek Search API（agents.json 顶层 search 块）。</summary>
    public WebSearch? Search { get; init; }

    /// <summary>terminal_snapshot：读用户终端页签的文本快照（与宿主工具桥同一条读取链路）。</summary>
    public Func<string?, int, bool, CancellationToken, Task<JsonObject>>? ReadTerminal { get; init; }

    /// <summary>terminal_history：结构化命令历史（OSC 133）。</summary>
    public Func<string?, int, CancellationToken, Task<JsonObject>>? ReadTerminalHistory { get; init; }

    /// <summary>terminal_selection / terminal_last_command / terminal_cwd 的共用读取。</summary>
    public Func<string?, CancellationToken, Task<JsonObject>>? ReadTerminalContext { get; init; }

    /// <summary>agents.json 的「agent 可读取当前终端」开关（P3，默认开）。</summary>
    public bool TerminalSnapshotEnabled { get; init; } = true;

    /// <summary>OSC 133 命令历史开关（P4，默认关）。</summary>
    public bool TerminalHistoryEnabled { get; init; }

    /// <summary>agents.json workers.injectMcpToPrimary。</summary>
    public bool InjectMcpToPrimary { get; init; } = true;

    /// <summary>agents.json workers.allowWorkerSpawn（worker 身份可否再派 worker）。</summary>
    public bool AllowWorkerSpawn { get; init; }

    /// <summary>
    /// chatacp-todo 的工具实现（由 <see cref="Todo.TodoAutopilot"/> 提供）。
    /// 工作区还没起运行时为 null：端点照常初始化、tools/list 为空，不会广告一堆空工具。
    /// </summary>
    public Func<string, JsonObject, string, CancellationToken, Task<JsonObject>>? Todo { get; init; }
}

/// <summary>
/// MCP 工具面：把 <see cref="McpBridge"/> 的五个端点分发到具体实现。
/// <list type="bullet">
/// <item><c>chatacp-tools</c>：<c>view_image</c>、<c>browser</c>、<c>change_snapshot</c>（Keep/Undo 联动）。</item>
/// <item><c>chatacp-context</c>：<c>host_context</c>（应用内快照）、<c>ask_user</c>。</item>
/// <item><c>chatacp-wci</c>：<c>wci_search</c>、<c>wci_extract</c>、<c>wci_related</c>（会话不再注入，仅 HTTP 手动入口保留）。</item>
/// <item><c>chatacp-workers</c>：<c>workers</c>（list / send / wait / sessions / stop / set_model / run_workflow）。</item>
/// <item><c>chatacp-todo</c>：<c>todo_list</c>、<c>todo_get</c>、<c>todo_note</c>、<c>todo_complete</c>、
/// <c>todo_block</c>、<c>todo_append_check</c>（TODO 自动驾驶，只下发 primary）。</item>
/// </list>
/// 角色门控：worker 身份的调用方只允许 workers 的只读三 mode（list / wait / sessions），除非配置放开。
/// </summary>
public sealed class McpToolSurface
{
    private readonly McpToolSurfaceOptions _options;
    private readonly Action<string>? _log;

    public McpToolSurface(McpToolSurfaceOptions options, Action<string>? log = null)
    {
        _options = options;
        _log = log;
    }

    public string Cwd => _options.Cwd;

    public Task<JsonObject> ToolsAsync(string name, JsonObject args, string caller, CancellationToken ct) =>
        AuditedAsync("chatacp-tools", name, args, caller, () => ToolsCoreAsync(name, args, caller, ct));

    private Task<JsonObject> ToolsCoreAsync(string name, JsonObject args, string caller, CancellationToken ct) => name switch
    {
        "view_image" => ViewImageAsync(args, ct),
        "browser" => BrowserAsync(args, ct),
        "change_snapshot" => ChangeSnapshotAsync(args),
        "search" => SearchAsync(args, ct),
        "memory_search" => MemorySearchAsync(args),
        "session_export" => SessionExportAsync(args, caller, ct),
        "terminal_snapshot" => TerminalSnapshotAsync(args, ct),
        "terminal_history" => TerminalHistoryAsync(args, ct),
        "terminal_selection" => TerminalContextAsync(args, "selection", ct),
        "terminal_last_command" => TerminalContextAsync(args, "lastCommand", ct),
        "terminal_cwd" => TerminalContextAsync(args, "cwd", ct),
        _ => Task.FromResult(Error("unknown-tool", "chatacp-tools 无此工具：" + name)),
    };

    /// <summary>
    /// tools/list 的可用性过滤：终端类工具跟随 agents.json 的开关装配状态，
    /// 没装配 search 时不广告。分发侧同样按这里拒绝，清单与调用口径一致。
    /// </summary>
    public bool ToolEnabled(string serverName, string toolName) => toolName switch
    {
        "search" => _options.Search is not null,
        "terminal_snapshot" => _options.TerminalSnapshotEnabled && _options.ReadTerminal is not null,
        "terminal_history" => _options.TerminalHistoryEnabled && _options.ReadTerminalHistory is not null,
        "terminal_selection" or "terminal_last_command" or "terminal_cwd" =>
            _options.ReadTerminalContext is not null,
        "todo_list" or "todo_get" or "todo_note" or "todo_complete" or "todo_block" or "todo_append_check" =>
            _options.Todo is not null,
        _ => true,
    };

    public Task<JsonObject> ContextAsync(string name, JsonObject args, string caller, CancellationToken ct) =>
        AuditedAsync("chatacp-context", name, args, caller, () => ContextCoreAsync(name, args, ct));

    private async Task<JsonObject> ContextCoreAsync(string name, JsonObject args, CancellationToken ct) => name switch
    {
        "host_context" => await HostContextAsync(args).ConfigureAwait(false),
        "ask_user" => await AskUserAsync(args, ct).ConfigureAwait(false),
        _ => Error("unknown-tool", "chatacp-context 无此工具：" + name),
    };

    public Task<JsonObject> WciAsync(string name, JsonObject args, string caller, CancellationToken ct) =>
        AuditedAsync("chatacp-wci", name, args, caller, () => WciCoreAsync(name, args, ct));

    private async Task<JsonObject> WciCoreAsync(string name, JsonObject args, CancellationToken ct)
    {
        switch (name)
        {
            case "wci_search":
                return WciSearch(args);
            case "wci_extract":
                return await WciExtractAsync(args, ct).ConfigureAwait(false);
            case "wci_related":
                return WciRelated(args);
            default:
                return Error("unknown-tool", "chatacp-wci 无此工具：" + name);
        }
    }

    public Task<JsonObject> WorkersAsync(string name, JsonObject args, string caller, CancellationToken ct) =>
        AuditedAsync("chatacp-workers", name, args, caller, () => WorkersCoreAsync(name, args, caller, ct));

    // ───────────────────────── chatacp-todo ─────────────────────────

    public Task<JsonObject> TodoAsync(string name, JsonObject args, string caller, CancellationToken ct) =>
        AuditedAsync("chatacp-todo", name, args, caller, () => TodoCoreAsync(name, args, caller, ct));

    private Task<JsonObject> TodoCoreAsync(string name, JsonObject args, string caller, CancellationToken ct)
    {
        if (_options.Todo is null)
            return Task.FromResult(Error("TODO_DISABLED", "该工作区没有 TODO 工具面（运行时未建立）"));
        // §22.1：worker 身份只读（list / get）；写工具在 McpPolicy 已拒，这里再加一道，防止放开
        // allowWorkerSpawn 后 worker 顺手改队列。
        if (string.Equals(caller, McpPolicy.WorkerCaller, StringComparison.Ordinal)
            && name is not ("todo_list" or "todo_get"))
            return Task.FromResult(Error("TODO_READONLY", "worker 身份只能读 TODO 队列"));
        return _options.Todo(name, args, caller, ct);
    }

    private async Task<JsonObject> WorkersCoreAsync(string name, JsonObject args, string caller, CancellationToken ct)
    {
        if (name != "workers") return Error("unknown-tool", "chatacp-workers 无此工具：" + name);
        var action = Json.StrOf(args, "action") ?? WorkersToolMode.List;
        if (!WorkersToolMode.IsKnown(action))
            return Error("WORKERS_BAD_MODE", "未知 action：" + action);

        // 角色门控：worker 调用方默认只读（对齐 agents.json workers.injectMcpToWorkers=readonly）。
        // 身份以桥层鉴权后的 token 为准，args.callerRole 只作为 primary 侧的自述补充。
        var callerRole = string.Equals(caller, McpPolicy.WorkerCaller, StringComparison.Ordinal)
            ? McpPolicy.WorkerCaller
            : Json.StrOf(args, "callerRole") ?? McpPolicy.PrimaryCaller;
        if (callerRole == "worker" && WorkersToolMode.Mutation.Contains(action) && !_options.AllowWorkerSpawn)
            return Error("WORKERS_READONLY", "worker 身份只允许 list / wait / sessions（allowWorkerSpawn=false）");

        if (!_options.Workers.Enabled) return Error("WORKERS_DISABLED", "workers.enabled=false");

        switch (action)
        {
            case WorkersToolMode.List:
                return ListWorkers(args);
            case WorkersToolMode.Sessions:
            {
                var id = Json.StrOf(args, "id");
                if (string.IsNullOrEmpty(id)) return Error("WORKERS_BAD_ARGS", "sessions 需要 id");
                try
                {
                    var sessions = _options.Workers.Sessions(id);
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["workerId"] = id,
                        ["sessions"] = new JsonArray([.. sessions.Select(s => (JsonNode?)new JsonObject
                        {
                            ["localId"] = s.LocalId,
                            ["sessionId"] = s.SessionId,
                            ["title"] = s.Title,
                            ["status"] = s.Status,
                            ["busy"] = s.Busy,
                            ["notifyMode"] = s.NotifyMode,
                        })]),
                    };
                }
                catch (Exception ex)
                {
                    return Error("WORKERS_UNKNOWN_ID", ex.Message);
                }
            }
            case WorkersToolMode.Send:
                return await SendAsync(args, callerRole, ct).ConfigureAwait(false);
            case WorkersToolMode.Wait:
                return await WaitAsync(args, ct).ConfigureAwait(false);
            case WorkersToolMode.Stop:
            {
                var id = Json.StrOf(args, "id");
                if (string.IsNullOrEmpty(id)) return Error("WORKERS_BAD_ARGS", "stop 需要 id");
                _options.Workers.Stop(id, Json.BoolOf(args, "force") ?? true);
                return new JsonObject { ["ok"] = true, ["workerId"] = id, ["stopped"] = true };
            }
            case WorkersToolMode.SetModel:
            {
                var id = Json.StrOf(args, "id");
                var model = Json.StrOf(args, "model");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(model))
                    return Error("WORKERS_BAD_ARGS", "set_model 需要 id 与 model");
                _options.Workers.SetModel(id, model!);
                return new JsonObject { ["ok"] = true, ["workerId"] = id, ["modelId"] = model };
            }
            case WorkersToolMode.RunWorkflow:
            {
                var workflow = Json.StrOf(args, "workflow") ?? Json.StrOf(args, "scriptFile") ?? Json.StrOf(args, "workflowId");
                var input = Json.StrOf(args, "input");
                var notify = Json.BoolOf(args, "notifyPrimaryOnComplete") ?? false;
                // wait:true 时等终态（超时按引擎语义返回运行态 + timedOut）；缺省与 ChatACP 一致为按下即返回。
                var result = await _options.Workflows.RunAsync(
                    workflow, input, notify, Json.BoolOf(args, "wait"), Json.IntOf(args, "timeoutMs"), ct).ConfigureAwait(false);
                return result;
            }
            default:
                return Error("WORKERS_BAD_MODE", "未实现的 action：" + action);
        }
    }

    // ───────────────────────── chatacp-tools ─────────────────────────

    private async Task<JsonObject> ViewImageAsync(JsonObject args, CancellationToken ct)
    {
        if (_options.ViewImage is null) return Error("view-image-unavailable", "view_image 服务未装配");
        try
        {
            return await _options.ViewImage.RunAsync(args, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Error("view-image-failed", ex.Message);
        }
    }

    private async Task<JsonObject> BrowserAsync(JsonObject args, CancellationToken ct)
    {
        if (_options.Browser is null) return Error("browser-unavailable", "browser 服务未装配");
        try
        {
            return await _options.Browser.RunAsync(args, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Error("browser-failed", ex.Message);
        }
    }

    private async Task<JsonObject> ChangeSnapshotAsync(JsonObject args)
    {
        if (_options.ChangeSnapshot is null) return Error("change-snapshot-unavailable", "Keep/Undo 台账未装配");
        try
        {
            return await _options.ChangeSnapshot(args).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Error("change-snapshot-failed", ex.Message);
        }
    }

    private async Task<JsonObject> SearchAsync(JsonObject args, CancellationToken ct)
    {
        if (_options.Search is null) return Error("search-unavailable", "search 未装配");
        try
        {
            return await _options.Search.RunAsync(args, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Error("search-failed", ex.Message);
        }
    }

    /// <summary>memory_search：记忆目录字面检索（对齐 ChatACP 的参数与错误口径）。</summary>
    private Task<JsonObject> MemorySearchAsync(JsonObject args)
    {
        var query = Json.StrOf(args, "query") ?? "";
        if (query.Trim().Length == 0)
            return Task.FromResult(Error("MEMORY_SEARCH_BAD_ARGS", "memory_search 需要非空 query"));
        if (query.Length > 256)
            return Task.FromResult(Error("MEMORY_SEARCH_BAD_ARGS", "query 最长 256 字符"));

        var cwd = Json.StrOf(args, "cwd");
        if (string.IsNullOrWhiteSpace(cwd)) cwd = null;
        if (cwd is not null && !Path.IsPathRooted(cwd)) cwd = Path.Combine(_options.Cwd, cwd);
        var limit = Math.Clamp(Json.IntOf(args, "limit") ?? 50, 1, 200);
        var result = MemorySearch.Search(cwd ?? _options.Cwd, query,
            Json.BoolOf(args, "caseSensitive") ?? false, limit);
        return Task.FromResult(new JsonObject
        {
            ["ok"] = true,
            ["status"] = result.Status,
            ["query"] = result.Query,
            ["matches"] = new JsonArray([.. result.Matches.Select(m => (JsonNode?)new JsonObject
            {
                ["file"] = m.File,
                ["line"] = m.Line,
                ["column"] = m.Column,
                ["text"] = m.Text,
            })]),
            ["filesScanned"] = result.FilesScanned,
            ["filesMatched"] = result.FilesMatched,
            ["truncated"] = result.Truncated,
            ["fallback"] = result.Fallback,
        });
    }

    /// <summary>session_export：导出调用方自己的会话（primary 当前会话 / worker 焦点会话）。</summary>
    private async Task<JsonObject> SessionExportAsync(JsonObject args, string caller, CancellationToken ct)
    {
        if (_options.ExportSession is null) return Error("session-export-unavailable", "session_export 服务未装配");
        try
        {
            return await _options.ExportSession(caller, Json.StrOf(args, "workerId"),
                Json.StrOf(args, "cwd"), Json.BoolOf(args, "includeThoughts") ?? true, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Error("session-export-failed", ex.Message);
        }
    }

    /// <summary>terminal_snapshot：字段与默认值跟宿主工具桥一致（tabId / maxLines 1..2000 / includeScrollback）。</summary>
    private async Task<JsonObject> TerminalSnapshotAsync(JsonObject args, CancellationToken ct)
    {
        if (!_options.TerminalSnapshotEnabled || _options.ReadTerminal is null)
            return Error("tool-not-allowed", "terminal_snapshot 已在设置里关闭");
        var maxLines = Math.Clamp(Json.IntOf(args, "maxLines") ?? 200, 1, 2000);
        var includeScrollback = Json.BoolOf(args, "includeScrollback") ?? true;
        try
        {
            var result = await _options.ReadTerminal(
                Json.StrOf(args, "tabId"), maxLines, includeScrollback, ct).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            return Error("terminal-snapshot-failed", ex.Message);
        }
    }

    private async Task<JsonObject> TerminalHistoryAsync(JsonObject args, CancellationToken ct)
    {
        if (!_options.TerminalHistoryEnabled || _options.ReadTerminalHistory is null)
            return Error("tool-not-allowed", "terminal_history 不可用（shell 集成未启用）");
        var max = Math.Clamp(Json.IntOf(args, "maxCommands") ?? 50, 1, 200);
        try
        {
            return await _options.ReadTerminalHistory(Json.StrOf(args, "tabId"), max, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Error("terminal-history-failed", ex.Message);
        }
    }

    /// <summary>
    /// terminal_selection / terminal_last_command / terminal_cwd：一次读取，只回一项
    /// （与宿主工具桥 <c>TerminalContextAsync</c> 同口径），避免整段输出塞进上下文。
    /// </summary>
    private async Task<JsonObject> TerminalContextAsync(JsonObject args, string field, CancellationToken ct)
    {
        if (_options.ReadTerminalContext is null)
            return Error("tool-not-allowed", "终端上下文不可用");
        try
        {
            var result = await _options.ReadTerminalContext(Json.StrOf(args, "tabId"), ct).ConfigureAwait(false);
            if (result["error"] is not null) return result;
            var reply = new JsonObject
            {
                ["tabId"] = result["tabId"]?.DeepClone(),
                ["title"] = result["title"]?.DeepClone(),
                ["cwd"] = result["cwd"]?.DeepClone(),
                ["running"] = result["running"]?.DeepClone(),
            };
            switch (field)
            {
                case "selection":
                    reply["selection"] = result["selection"]?.DeepClone() ?? "";
                    break;
                case "cwd":
                    break;
                default:
                    reply["historyEnabled"] = result["historyEnabled"]?.DeepClone() ?? false;
                    reply["lastCommand"] = result["lastCommand"]?.DeepClone();
                    reply["exitCode"] = result["exitCode"]?.DeepClone();
                    reply["output"] = result["lastOutput"]?.DeepClone() ?? "";
                    reply["outputTruncated"] = result["lastOutputTruncated"]?.DeepClone() ?? false;
                    break;
            }
            return reply;
        }
        catch (Exception ex)
        {
            return Error("terminal-context-failed", ex.Message);
        }
    }

    // ──────────────────────── chatacp-context ────────────────────────

    private async Task<JsonObject> HostContextAsync(JsonObject args)
    {
        var action = Json.StrOf(args, "action") ?? "snapshot";
        switch (action)
        {
            case "snapshot":
            {
                var result = new JsonObject
                {
                    ["ok"] = true,
                    ["kind"] = "coax-desktop",
                    ["cwd"] = _options.Cwd,
                    ["workspace"] = new JsonObject
                    {
                        ["root"] = _options.Wci.Root,
                        ["files"] = _options.Wci.FileCount,
                        ["segments"] = _options.Wci.SegmentCount,
                    },
                    // 决策 §11-2：不挂 LSP，Problems 段恒为空集并显式标注。
                    ["problems"] = new JsonArray(),
                    ["problemsNote"] = "不挂 LSP（§11-2 决策）：无语言服务器诊断来源，Problems 段恒为空集",
                    // store.json 决策/检查点已退役（2026-12-08）：记忆检索走 memory_search 工具。
                    ["memory"] = new JsonObject
                    {
                        ["dir"] = Path.Combine(_options.Cwd, MemorySearch.MemoryDirRel),
                        ["store"] = _options.Memory.Path0,
                        ["storeRetired"] = true,
                        ["note"] = "store.json 已退役；记忆目录检索请用工具 memory_search",
                    },
                };
                if (_options.AppSnapshot is not null)
                {
                    try { result["app"] = _options.AppSnapshot(); }
                    catch (Exception ex) { result["appError"] = ex.Message; }
                }
                return result;
            }
            default:
                return Error("HOST_CONTEXT_BAD_ACTION", "未知 action：" + action);
        }
    }

    private async Task<JsonObject> AskUserAsync(JsonObject args, CancellationToken ct)
    {
        if (_options.AskUser is null) return Error("ask-user-unavailable", "ask_user 未接到界面");
        if (Json.Arr(args["questions"]) is not { Count: > 0 } questions)
            return Error("ASK_USER_BAD_ARGS", "questions 不能为空");
        try
        {
            var result = await _options.AskUser(args, ct).ConfigureAwait(false);
            result["tool"] = "ask_user";
            return result;
        }
        catch (Exception ex)
        {
            return Error("ask-user-failed", ex.Message);
        }
    }

    // ────────────────────────── chatacp-wci ──────────────────────────

    private JsonObject WciSearch(JsonObject args)
    {
        var mode = (Json.StrOf(args, "mode") ?? "discover").ToLowerInvariant();
        switch (mode)
        {
            case "outline":
            {
                var paths = PathsOf(args);
                if (paths.Count == 0) return Error("WCI_BAD_ARGS", "outline 需要 path 或 paths");
                return _options.Wci.Outline([.. paths], Json.IntOf(args, "maxPerFile") ?? 40);
            }
            case "symbols":
            {
                var query = Json.StrOf(args, "query");
                if (string.IsNullOrWhiteSpace(query)) return Error("WCI_BAD_ARGS", "symbols 需要 query");
                return _options.Wci.Symbols(query, Json.IntOf(args, "limit") ?? 20);
            }
            case "keywords":
            {
                var path = Json.StrOf(args, "path");
                if (string.IsNullOrWhiteSpace(path)) return Error("WCI_BAD_ARGS", "keywords 需要 path");
                return _options.Wci.Keywords(path, Json.IntOf(args, "limit") ?? 30);
            }
            case "stats":
                return _options.Wci.Stats();
            case "flush":
                return _options.Wci.Flush();
            case "seedindex":
                return _options.Wci.SeedIndex();
            case "clearcache":
                return _options.Wci.ClearCache();
            case "discover":
                break;
            default:
                return Error("WCI_BAD_MODE",
                    "未知 mode：" + mode + "（discover | outline | symbols | keywords | stats | flush | seedIndex | clearCache）");
        }

        var queries = new List<string>();
        if (Json.StrOf(args, "query") is { Length: > 0 } q) queries.Add(q);
        if (Json.Arr(args["queries"]) is { } arr)
        {
            foreach (var item in arr.Take(12))
            {
                if (Json.Str(item) is { Length: > 0 } s) queries.Add(s);
            }
        }
        if (queries.Count == 0) return Error("WCI_BAD_ARGS", "discover 需要 query 或 queries");

        var limit = Json.IntOf(args, "limit") ?? 8;
        if (queries.Count == 1) return _options.Wci.Discover(queries[0], limit);
        var batch = new JsonObject { ["status"] = "ok", ["batch"] = true };
        var items = new JsonArray();
        foreach (var query in queries)
        {
            items.AddNode((JsonNode)new JsonObject { ["query"] = query, ["result"] = _options.Wci.Discover(query, limit) });
        }
        batch["items"] = items;
        return batch;
    }

    private async Task<JsonObject> WciExtractAsync(JsonObject args, CancellationToken ct)
    {
        var ids = new List<string>();
        if (Json.StrOf(args, "segmentId") is { Length: > 0 } id) ids.Add(id);
        if (Json.Arr(args["segmentIds"]) is { } arr)
        {
            foreach (var item in arr.Take(12))
            {
                if (Json.Str(item) is { Length: > 0 } s) ids.Add(s);
            }
        }
        if (ids.Count == 0) return Error("WCI_BAD_ARGS", "extract 需要 segmentId 或 segmentIds");
        var result = _options.Wci.Extract([.. ids], Json.IntOf(args, "maxChars") ?? 12_000);
        if (Json.BoolOf(args, "summarize") != true) return result;

        // 摘要走 wci.llm（直连 HTTP），失败按条回传 error，不影响已提取的正文。
        var summaries = new JsonArray();
        foreach (var segmentId in ids.Take(3))
        {
            summaries.AddNode(await _options.Wci.SummarizeAsync(segmentId, ct).ConfigureAwait(false));
        }
        result["summaries"] = summaries;
        return result;
    }

    private JsonObject WciRelated(JsonObject args)
    {
        var paths = PathsOf(args);
        if (paths.Count == 0) return Error("WCI_BAD_ARGS", "related 需要 path 或 paths");
        var depth = Math.Clamp(Json.IntOf(args, "depth") ?? 1, 1, 3);
        return _options.Wci.Related([.. paths], depth, Json.IntOf(args, "limit") ?? 20);
    }

    // ─────────────────────── chatacp-workers ───────────────────────

    private JsonObject ListWorkers(JsonObject args)
    {
        var workers = new JsonArray();
        foreach (var item in _options.Workers.List())
        {
            workers.AddNode((JsonNode)new JsonObject
            {
                ["workerId"] = item.WorkerId,
                ["label"] = item.Label,
                ["duty"] = item.Duty,
                ["canWrite"] = item.CanWrite,
                ["status"] = item.Status,
                ["busy"] = item.Busy,
                ["modelId"] = item.ModelId,
                ["pid"] = item.Pid,
                ["sessions"] = item.SessionCount,
            });
        }
        var duties = new JsonArray();
        foreach (var duty in WorkerPool.Duties)
        {
            duties.AddNode((JsonNode)new JsonObject
            {
                ["id"] = duty.Id,
                ["label"] = duty.Label,
                ["labelZh"] = duty.LabelZh,
                ["canWrite"] = duty.CanWrite,
                ["summary"] = duty.Summary,
            });
        }
        var workflows = new JsonArray();
        if (Json.BoolOf(args, "includeCatalog") == true)
        {
            foreach (var wf in _options.Workflows.List())
            {
                workflows.AddNode((JsonNode)new JsonObject
                {
                    ["workflowId"] = wf.WorkflowId,
                    ["name"] = wf.Name,
                    ["storage"] = wf.Storage,
                    ["runStatus"] = wf.RunStatus,
                    ["lastError"] = wf.LastError,
                });
            }
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["workspaceId"] = _options.Workers.WorkspaceId,
            ["maxWorkersNote"] = "0 表示不限",
            ["workers"] = workers,
            ["duties"] = duties,
            ["workflows"] = workflows,
            ["spectators"] = _options.Workers.Spectators().Count,
        };
    }

    private async Task<JsonObject> SendAsync(JsonObject args, string callerRole, CancellationToken ct)
    {
        var id = Json.StrOf(args, "id");
        var prompt = Json.StrOf(args, "prompt");
        if (string.IsNullOrWhiteSpace(prompt)) return Error("WORKERS_BAD_ARGS", "send 需要 prompt");

        var duty = Json.StrOf(args, "duty") ?? WorkerDutyId.Designer;
        var notifyMode = Json.StrOf(args, "notifyMode") ?? WorkerNotifyMode.Primary;

        try
        {
            if (string.IsNullOrEmpty(id))
            {
                // 无 id：按 duty 复用或新建（对齐 workers 工具的 send 语义）。
                var worker = await _options.Workers.CreateAsync(duty, Json.StrOf(args, "label"),
                    Json.StrOf(args, "model"), Json.BoolOf(args, "forceNew") ?? false, ct).ConfigureAwait(false);
                id = worker.WorkerId;
            }

            var wait = Json.BoolOf(args, "wait") ?? false;
            if (wait)
            {
                var sendTask = _options.Workers.SendAsync(id!, prompt!, notifyMode, ct);
                var result = await sendTask.ConfigureAwait(false);
                result["callerRole"] = callerRole;
                return result;
            }

            // 非阻塞：后台跑，完成通知走 NotifyInbox（对齐 MCP 的异步 send + wait 轮询）。
            _ = Task.Run(async () =>
            {
                try { await _options.Workers.SendAsync(id!, prompt!, notifyMode, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { _log?.Invoke($"[{id}] 后台 send 失败：{ex.Message}"); }
            }, CancellationToken.None);
            return new JsonObject
            {
                ["ok"] = true,
                ["workerId"] = id,
                ["duty"] = duty,
                ["delivered"] = true,
                ["queued"] = true,
                ["hint"] = "回合在后台进行；用 action=wait（带 id 或空 id 长轮询通知）拿结果，或读 .wci/host/worker-notifications.jsonl",
            };
        }
        catch (Exception ex)
        {
            return Error("WORKERS_SEND_FAILED", ex.Message);
        }
    }

    private async Task<JsonObject> WaitAsync(JsonObject args, CancellationToken ct)
    {
        var timeout = Math.Clamp(Json.IntOf(args, "timeoutMs") ?? 60_000, 0, 600_000);
        var id = Json.StrOf(args, "id");
        try
        {
            return string.IsNullOrEmpty(id)
                ? await _options.Workers.WaitAnyAsync(timeout, ct).ConfigureAwait(false)
                : await _options.Workers.WaitAsync(id!, timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Error("WORKERS_UNKNOWN_ID", ex.Message);
        }
    }

    // ─────────────────────── session/new 装配 ───────────────────────

    /// <summary>按角色产出 mcpServers（primary 全量；worker 默认无 workers 端点）。chatacp-wci 已退役。</summary>
    public IReadOnlyList<JsonObject> FilterServers(IReadOnlyList<JsonObject> all, string role)
    {
        var wanted = WantedServers(role, _options.InjectMcpToPrimary);

        var list = new List<JsonObject>();
        foreach (var server in all)
        {
            var name = Json.StrOf(server, "name") ?? "";
            if (wanted.Contains(name, StringComparer.Ordinal)) list.Add((JsonObject)server.DeepClone());
        }
        return list;
    }

    /// <summary>会话实际下发的内置端点名集合。</summary>
    public static IReadOnlyList<string> WantedServers(string role, bool injectMcpToPrimary) => role switch
    {
        "worker-readonly" or "worker" => new[] { "chatacp-tools", "chatacp-context" },
        _ => injectMcpToPrimary
            ? new[] { "chatacp-tools", "chatacp-context", "chatacp-workers", "chatacp-todo" }
            : new[] { "chatacp-tools", "chatacp-context" },
    };

    // ─────────────────────── 审计与 capability ───────────────────────

    /// <summary>写能力 + 审计的统一入口：未授权来源明确失败，所有结果落审计行。</summary>
    private async Task<JsonObject> AuditedAsync(string server, string tool, JsonObject args,
        string caller, Func<Task<JsonObject>> run)
    {
        var started = Environment.TickCount64;
        if (!McpPolicy.CanWrite(caller, _options.AllowWorkerSpawn) &&
            McpPolicy.RequiresWrite(server, tool, args))
        {
            var denied = Error("MCP_FORBIDDEN", $"调用来源 {caller} 没有写能力：{server}/{tool}");
            Audit(server, tool, args, caller, "denied", "write-capability", started);
            return denied;
        }

        try
        {
            var result = await run().ConfigureAwait(false);
            var error = Json.StrOf(result, "error");
            Audit(server, tool, args, caller, error is null ? "ok" : "error", error, started);
            return result;
        }
        catch (Exception ex)
        {
            Audit(server, tool, args, caller, "exception", ex.GetType().Name, started);
            throw;
        }
    }

    private void Audit(string server, string tool, JsonObject args, string caller,
        string outcome, string? reason, long started)
    {
        var (keys, chars) = McpAuditEntry.Summarize(args);
        var entry = new McpAuditEntry(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), caller, server, tool,
            outcome, reason, keys, chars, Environment.TickCount64 - started);
        McpAuditLog.Append(_options.Cwd, entry, _log);
        AuditRecorded?.Invoke(entry);
    }

    /// <summary>审计回调（诊断面板 / 探针订阅）；落盘由 <see cref="McpAuditLog"/> 负责。</summary>
    public event Action<McpAuditEntry>? AuditRecorded;

    // ─────────────────────────── 小工具 ────────────────────────────────────

    private static IReadOnlyList<string> PathsOf(JsonObject args)
    {
        var paths = new List<string>();
        if (Json.StrOf(args, "path") is { Length: > 0 } p) paths.Add(p);
        if (Json.Arr(args["paths"]) is { } arr)
        {
            foreach (var item in arr.Take(12))
            {
                if (Json.Str(item) is { Length: > 0 } s) paths.Add(s);
            }
        }
        return paths;
    }

    private static List<string> StringList(JsonNode? node)
    {
        var list = new List<string>();
        if (Json.Arr(node) is { } arr)
        {
            foreach (var item in arr)
            {
                if (Json.Str(item) is { Length: > 0 } s) list.Add(s);
            }
        }
        else if (Json.Str(node) is { Length: > 0 } single)
        {
            list.Add(single);
        }
        return list;
    }

    private static string SessionIdOf(JsonObject args) => Json.StrOf(args, "sessionId") ?? "primary";

    private static JsonObject Error(string code, string message) => new()
    {
        ["error"] = code,
        ["message"] = message,
    };
}
