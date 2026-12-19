using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChatACP.WorkerServer.Core.Local;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// 宿主工具桥（plan §4.3 / §11-2）：loopback HTTP + Bearer token，
/// 契约对齐 ChatACP 的 <c>~/.chatacp/host-bridge.json</c>（<c>version / url / token / pid / updatedAt</c>），
/// 路由为 <c>POST /call</c>，body <c>{name, arguments}</c>。
///
/// 文件类只保留目录 / 检索与空诊断；文件读写由 agent 自带的工具完成（Grok 走 <c>read_file</c> /
/// <c>write</c> 并在 <c>tool_call_update</c> 回报结果），宿主桥不再提供 <c>read_file</c> / <c>write_file</c>。
/// 终端工具复用 <see cref="GrokTerminalBridge"/>；<c>get_errors</c> 按决策 §11-2 不挂 LSP，
/// 返回空诊断集并在返回体标注。<c>todo_complete</c> / <c>todo_block</c> 转发给本工作区的
/// <c>TodoAutopilot</c>（与 MCP <c>chatacp-todo</c> 同一实现），没有 MCP 注入的会话也能走这条 HTTP 入口。
/// </summary>
public sealed class HostToolBridge : IAsyncDisposable
{
    private const int DefaultTimeoutMs = 120_000;

    private static readonly string[] FileTools =
        ["list_dir", "create_directory", "file_search", "grep_search", "get_errors",
         "file_open", "file_diff", "file_open_changed"];

    private static readonly string[] TerminalTools =
        ["run_terminal", "terminal_create", "terminal_wait_for_exit", "terminal_output",
         "kill_terminal", "release_terminal", "terminal_snapshot", "terminal_history",
         "terminal_selection", "terminal_last_command", "terminal_cwd", "terminal_list",
         "terminal_split", "terminal_send"];

    /// <summary>F5：脚本面（worktree / tab / automations / artifacts / goto / snapshot / click / ui）。</summary>
    private static readonly string[] ScriptTools =
        ["worktree", "tab", "automations", "artifacts", "goto", "snapshot", "click", "ui"];

    /// <summary>
    /// TODO 上报（纯 HTTP 入口）：与 MCP <c>chatacp-todo</c> 共用 <c>TodoAutopilot.McpAsync</c>，
    /// 因此没有 MCP 注入的会话也能走 <c>POST /call</c> 完成 / 阻塞条目。
    /// </summary>
    private static readonly string[] TodoTools = ["todo_complete", "todo_block", "todo_note"];

    /// <summary>宿主工具对 agent 单次返回的输出上限（run_terminal stdout+stderr 合计）。</summary>
    private const int RunTerminalOutputLimitBytes = 1024 * 1024;

    private readonly Func<GrokSession?> _session;
    private readonly string _cwd;
    private readonly Action<string>? _log;
    private readonly AgentTerminals? _terminals;
    private readonly string? _workspaceId;
    private readonly string? _workspaceName;
    private readonly Func<string?, int, bool, CancellationToken, Task<JsonObject>>? _readTerminal;
    private readonly Func<string?, int, CancellationToken, Task<JsonObject>>? _readTerminalHistory;
    private readonly Func<string?, CancellationToken, Task<JsonObject>>? _readTerminalContext;
    private readonly Func<string, JsonObject, CancellationToken, Task<JsonObject>>? _todo;
    private CancellationTokenSource _cts = new();
    private HttpListener? _listener;
    private Task? _loop;
    private bool _exitHooked;
    private int _port;

    public HostToolBridge(Func<GrokSession?> session, string cwd, Action<string>? log = null,
        AgentTerminals? terminals = null,
        string? workspaceId = null,
        string? workspaceName = null,
        Func<string?, int, bool, CancellationToken, Task<JsonObject>>? readTerminal = null,
        Func<string?, int, CancellationToken, Task<JsonObject>>? readTerminalHistory = null,
        Func<string?, CancellationToken, Task<JsonObject>>? readTerminalContext = null,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>>? todo = null)
    {
        _session = session;
        _cwd = cwd;
        _log = log;
        _terminals = terminals;
        _workspaceId = workspaceId;
        _workspaceName = workspaceName;
        _readTerminal = readTerminal;
        _readTerminalHistory = readTerminalHistory;
        _readTerminalContext = readTerminalContext;
        _todo = todo;
    }

    /// <summary>F5: window-side targets for the script surface (UI thread, no focus stealing).</summary>
    public Action<string, string>? GoToTarget { get; init; }
    public Func<JsonObject>? AppSnapshotFactory { get; init; }

    /// <summary>
    /// UI 远程操作面（ui.tree / ui.click / ui.type / ui.key / ui.scroll / ui.drag）。
    /// 窗口实例由 MainWindow 在构造时注册到 UiActionRouter；这里只转发。
    /// </summary>
    public Func<JsonObject, CancellationToken, Task<JsonObject>>? UiTarget { get; init; }

    /// <summary>F5：file 命令族落到窗口（打开查看器 / 切到 diff / 列出变更）。异步：窗口侧经 UI 调度器封送。</summary>
    public Action<string>? FileOpenTarget { get; init; }
    public Func<string?, bool, Task<bool>>? FileDiffTarget { get; init; }
    public Func<Task<bool>>? OpenChangedTarget { get; init; }

    /// <summary>F5：terminal 命令族（页签集合与拆组都在窗口侧）。异步：窗口侧经 UI 调度器封送。</summary>
    public Func<Task<IReadOnlyList<(string Id, string Title, bool Active)>>>? TerminalListFactory { get; init; }
    public Action<string?>? TerminalSplitTarget { get; init; }

    /// <summary>F5：<c>terminal send</c> — 向指定（缺省活动）终端页签写入原文。</summary>
    public Func<string?, string, Task<bool>>? TerminalSendTarget { get; init; }

    /// <summary>F5：<c>terminal wait --for tui-idle</c> — 读取页签的运行态与最近输出时刻。</summary>
    public Func<string?, Task<(bool Running, long LastOutputTicks)>>? TerminalIdleProbe { get; init; }

    /// <summary>
    /// agent 可读取当前终端（P3，默认开）。关闭后 <c>terminal_snapshot</c> 不再出现在
    /// <see cref="EffectiveToolNames"/> 里，<c>/call</c> 分发拒绝该工具；<c>/health</c> 与 <c>/</c>
    /// 只回 <c>{"ok":true}</c>（B1-1 / S-07），不受此开关影响。
    /// </summary>
    public bool TerminalSnapshotEnabled { get; set; } = true;

    /// <summary>OSC 133 命令历史（P4，默认关）。关闭时不注入 shell 集成、不广告也不接受工具。</summary>
    public bool TerminalHistoryEnabled { get; set; }


    /// <summary>与 ChatACP 扩展共用的清单路径。</summary>
    public static string SharedConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp", "host-bridge.json");

    /// <summary>共用路径被别的存活进程占用时退到这里的专用清单。</summary>
    public static string PrivateConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp", "host-bridge.coax.json");

    /// <summary>本次实际写入的清单路径（可能是共用路径，也可能是专用路径）。</summary>
    public string ConfigPath { get; private set; } = SharedConfigPath;

    /// <summary>测试用：覆盖清单写入路径，避免单元测试触碰用户目录。</summary>
    internal string? ConfigPathOverride { get; init; }

    public string Url { get; private set; } = "";

    public string Token { get; private set; } = "";

    /// <summary>
    /// TODO 专用短时凭据（B1-3 / S-09）：进程内随机 32 字节 hex，不进清单、不入提示词；
    /// 经会话环境变量传给 TODO 会话，只允许 <see cref="TodoTools"/>（越权回 403）。
    /// </summary>
    internal string TodoToken { get; } =
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public bool Running => _listener?.IsListening == true;

    /// <summary>工具名清单（白名单全集，供自检与设置事实表复用）。</summary>
    public static IReadOnlyList<string> ToolNames => [.. FileTools, .. TerminalTools, .. ScriptTools, .. TodoTools];

    /// <summary>本次实例实际广告 / 接受的工具：受「agent 可读取当前终端」与 P4 开关约束。</summary>
    public IReadOnlyList<string> EffectiveToolNames
    {
        get
        {
            if (TerminalSnapshotEnabled && TerminalHistoryEnabled && _todo is not null) return ToolNames;
            var names = new List<string>(ToolNames.Count);
            foreach (var name in ToolNames)
            {
                if (name is "todo_complete" or "todo_block" or "todo_note" && _todo is null) continue;
                if (name == "terminal_snapshot" && !TerminalSnapshotEnabled) continue;
                if (name == "terminal_history" && !TerminalHistoryEnabled) continue;
                // R8 上下文三件套跟随「agent 读终端」开关；最近命令还需命令历史。
                if (name is "terminal_selection" or "terminal_cwd" && !TerminalSnapshotEnabled) continue;
                if (name == "terminal_last_command" && (!TerminalSnapshotEnabled || !TerminalHistoryEnabled)) continue;
                names.Add(name);
            }
            return names;
        }
    }


    public void Start()
    {
        if (Running) return;
        // 关掉最后一个 agent 会停监听；再次起 agent 时换一个新的取消源，循环才能重新跑。
        if (_cts.IsCancellationRequested)
        {
            _cts.Dispose();
            _cts = new CancellationTokenSource();
        }
        Token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var port = FreePort();
        _port = port;
        Url = $"http://127.0.0.1:{port}";
        _listener = new HttpListener();
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        WriteConfig();
        // 进程退出时清掉清单：agent 不应拿到已失效的端口。
        if (!_exitHooked)
        {
            _exitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveConfigIfOurs();
        }
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log?.Invoke($"宿主工具桥 {Url}（{EffectiveToolNames.Count} 个工具，token 已写入 {ConfigPath}）");
    }

    /// <summary>进程退出或重启时清掉清单文件，避免 agent 拿到过期端口。</summary>
    public async Task StopAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _listener?.Stop(); } catch { /* 已停止 */ }
        // Stop() 只停循环，http.sys 的前缀注册要 Close() 才释放；
        // 只 Stop 的话端口还会接受连接然后挂住（TCP 通、无响应），读作「服务没停」。
        try { _listener?.Close(); } catch { /* 已释放 */ }
        _listener = null;
        RemoveConfigIfOurs();
        if (_loop is not null) await Task.WhenAny(_loop, Task.Delay(1000)).ConfigureAwait(false);
    }

    private void RemoveConfigIfOurs()
    {
        try
        {
            if (File.Exists(ConfigPath) && ReadPid(ConfigPath) == Environment.ProcessId) File.Delete(ConfigPath);
        }
        catch (IOException) { /* 删不掉就留着，pid 校验会兜住 */ }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    // ─────────────────────────── HTTP ───────────────────────────

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is HttpListener l && l.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await l.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) { return; }

            _ = Task.Run(async () =>
            {
                try { await HandleAsync(ctx, ct).ConfigureAwait(false); }
                catch (Exception ex) { await ReplyAsync(ctx, 500, new JsonObject { ["error"] = ex.Message }).ConfigureAwait(false); }
            }, CancellationToken.None);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        // 回环 HTTP 前端统一校验 Host / Origin（B1-1 / S-07）；Origin 缺失放行。
        if (!LocalEndpointPolicy.HeadersAllowed(
                ctx.Request.Headers["Host"], ctx.Request.Headers["Origin"], _port))
        {
            await ReplyAsync(ctx, 403, new JsonObject { ["error"] = "forbidden" }).ConfigureAwait(false);
            return;
        }

        var path = ctx.Request.Url?.AbsolutePath ?? "/";
        if (path is "/health" or "/")
        {
            // 最小存活应答：只回 ok:true（外部契约要求 200 + ok:true，不加鉴权）。
            await ReplyAsync(ctx, 200, LocalEndpointPolicy.HealthPayload()).ConfigureAwait(false);
            return;
        }

        if (path != "/call" || !string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync(ctx, 404, new JsonObject { ["error"] = "not found" }).ConfigureAwait(false);
            return;
        }

        if (!Authorized(ctx.Request, out var todoOnly))
        {
            await ReplyAsync(ctx, 401, new JsonObject { ["error"] = "unauthorized" }).ConfigureAwait(false);
            return;
        }

        if (ctx.Request.ContentLength64 > LocalEndpointPolicy.DefaultMaxBodyBytes)
        {
            await ReplyAsync(ctx, 413, new JsonObject { ["error"] = "payload-too-large" }).ConfigureAwait(false);
            return;
        }
        var (body, tooLarge) = await ReadBodyAsync(ctx.Request, ct).ConfigureAwait(false);
        if (tooLarge)
        {
            await ReplyAsync(ctx, 413, new JsonObject { ["error"] = "payload-too-large" }).ConfigureAwait(false);
            return;
        }
        var node = JsonNode.Parse(body ?? "") as JsonObject;
        var name = node?["name"]?.GetValue<string>() ?? "";
        var arguments = node?["arguments"] as JsonObject ?? [];
        if (name.Length == 0)
        {
            await ReplyAsync(ctx, 400, new JsonObject { ["error"] = "missing name" }).ConfigureAwait(false);
            return;
        }
        // B1-3 / S-09：TODO 专用凭据只允许三个 todo 工具，越权 403。
        if (todoOnly && Array.IndexOf(TodoTools, name) < 0)
        {
            await ReplyAsync(ctx, 403, new JsonObject { ["error"] = "forbidden" }).ConfigureAwait(false);
            return;
        }

        try
        {
            var result = await DispatchAsync(name, arguments, ct).ConfigureAwait(false);
            _log?.Invoke($"[bridge] {name} ok");
            await ReplyAsync(ctx, 200, result).ConfigureAwait(false);
        }
        catch (AcpException ex)
        {
            _log?.Invoke($"[bridge] {name} 失败：{ex.Code ?? "error"} {ex.Message}");
            await ReplyAsync(ctx, 200, new JsonObject
            {
                ["error"] = ex.Message,
                ["code"] = ex.Code,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[bridge] {name} 异常：{ex.Message}");
            await ReplyAsync(ctx, 200, new JsonObject { ["error"] = ex.Message }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 鉴权（B1-3 / S-09）：通用 token 放行全部工具；TODO 专用 token 只放行三个 todo 工具。
    /// </summary>
    internal bool Authorized(HttpListenerRequest request, out bool todoOnly)
    {
        todoOnly = false;
        var header = request.Headers["Authorization"];
        if (string.IsNullOrEmpty(header)) return false;
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var provided = header[prefix.Length..].Trim();
        if (TokenGuard.Matches(provided, Token)) return true;
        if (TodoToken.Length > 0 && TokenGuard.Matches(provided, TodoToken))
        {
            todoOnly = true;
            return true;
        }
        return false;
    }

    /// <summary>工具名是否允许 TODO 专用凭据调用（越权拒绝，B1-3 / S-09）。</summary>
    internal static bool TodoTokenAllows(string name, bool todoOnly) =>
        !todoOnly || Array.IndexOf(TodoTools, name) >= 0;

    /// <summary>有界读取请求体（B1-5 / S-13）：超过 1 MiB 字符返回 <c>(null, true)</c>。</summary>
    private static async Task<(string? Body, bool TooLarge)> ReadBodyAsync(HttpListenerRequest request,
        CancellationToken ct)
    {
        var (text, exceeded) = await LocalEndpointPolicy.ReadBoundedTextAsync(
            request.InputStream, LocalEndpointPolicy.DefaultMaxBodyChars, ct).ConfigureAwait(false);
        return exceeded ? (null, true) : (text, false);
    }

    private static async Task ReplyAsync(HttpListenerContext ctx, int status, JsonObject payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        try
        {
            await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception) { /* 客户端提前断开 */ }
        finally { ctx.Response.Close(); }
    }

    // ─────────────────────────── 工具分发 ───────────────────────────

    /// <summary>白名单分发；未知工具直接拒绝（对齐「越权工具被拒」的验收项）。</summary>
    public async Task<JsonObject> DispatchAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        if (!EffectiveToolNames.Contains(name, StringComparer.Ordinal))
            throw new AcpException($"tool not in host bridge whitelist: {name}", "TOOL_NOT_ALLOWED", -32601);

        return name switch
        {
            "list_dir" => ListDir(arguments),
            "create_directory" => CreateDirectory(arguments),
            "file_search" => FileSearch(arguments),
            "grep_search" => GrepSearch(arguments),
            "get_errors" => GetErrors(),
            "file_open" => FileOpen(arguments),
            "file_diff" => await FileDiff(arguments).ConfigureAwait(false),
            "file_open_changed" => await FileOpenChanged(arguments).ConfigureAwait(false),
            "terminal_list" => await TerminalList().ConfigureAwait(false),
            "terminal_split" => TerminalSplit(arguments),
            "terminal_send" => await TerminalSend(arguments).ConfigureAwait(false),
            "terminal_wait_for_exit" => await TerminalWaitAsync(arguments, ct).ConfigureAwait(false),
            "run_terminal" => await RunTerminalAsync(arguments, ct).ConfigureAwait(false),
            "terminal_snapshot" => await TerminalSnapshotAsync(arguments, ct).ConfigureAwait(false),
            "terminal_history" => await TerminalHistoryAsync(arguments, ct).ConfigureAwait(false),
            "terminal_selection" => await TerminalContextAsync(arguments, "selection", ct).ConfigureAwait(false),
            "terminal_last_command" => await TerminalContextAsync(arguments, "lastCommand", ct).ConfigureAwait(false),
            "terminal_cwd" => await TerminalContextAsync(arguments, "cwd", ct).ConfigureAwait(false),
            "worktree" => Worktree(arguments),
            "tab" => Tab(arguments),
            "automations" => Automations(arguments),
            "artifacts" => Artifacts(arguments),
            "goto" => GoTo(arguments),
            "snapshot" => Snapshot(),
            "click" => await ClickCompatAsync(arguments, ct).ConfigureAwait(false),
            "ui" => await UiAsync(arguments, ct).ConfigureAwait(false),
            "todo_complete" or "todo_block" or "todo_note" => await TodoAsync(name, arguments, ct).ConfigureAwait(false),
            _ => await TerminalAsync(name, arguments, ct).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// TODO 上报：转发给本工作区的 <c>TodoAutopilot</c>。与 MCP <c>chatacp-todo</c> 同一方法，
    /// 证据复核、进行中校验与落盘语义完全一致。
    /// </summary>
    private Task<JsonObject> TodoAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        var todo = _todo ?? throw new AcpException("todo: 工作区未装配 TODO 调度器", "UNAVAILABLE");
        return todo(name, arguments, ct);
    }

    /// <summary>宿主工具检索 / 列目录命中的路径（Quick Open 的「最近」索引）。</summary>
    public Action<string>? PathSeen { get; set; }

    private JsonObject ListDir(JsonObject a)
    {
        var abs = Resolve(Str(a, "path") ?? ".");
        if (!Directory.Exists(abs)) throw new AcpException($"cannot list {abs}: no such directory", "NOT_FOUND");
        var entries = new JsonArray();
        foreach (var dir in Directory.EnumerateDirectories(abs).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            entries.AddNode((JsonNode)new JsonObject { ["name"] = Path.GetFileName(dir), ["path"] = dir, ["type"] = "directory" });
        foreach (var file in Directory.EnumerateFiles(abs).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            entries.AddNode((JsonNode)new JsonObject
            {
                ["name"] = Path.GetFileName(file),
                ["path"] = file,
                ["type"] = "file",
                ["size"] = new FileInfo(file).Length,
            });
        return new JsonObject { ["path"] = abs, ["entries"] = entries };
    }

    private JsonObject CreateDirectory(JsonObject a)
    {
        var abs = Resolve(Str(a, "path") ?? throw new AcpException("create_directory: missing path", "BAD_ARGUMENT"));
        Directory.CreateDirectory(abs);
        _log?.Invoke($"[bridge] create_directory {abs}");
        return new JsonObject { ["ok"] = true, ["path"] = abs };
    }

    /// <summary>
    /// 文件名搜索：按 <c>name</c>（glob）过滤，<c>path</c> 限定根。
    /// 自研扫描器（不依赖 ripgrep / Node），跳过 .git / bin / obj / node_modules。
    /// </summary>
    private JsonObject FileSearch(JsonObject a)
    {
        var pattern = Str(a, "query") ?? Str(a, "pattern") ?? "*";
        var root = Resolve(Str(a, "path") ?? ".");
        var realRoot = RealWorkspaceRoot();
        var max = Int(a, "maxResults") ?? 200;
        var hits = new JsonArray();
        var state = new WalkState();
        foreach (var file in Walk(root, realRoot, state))
        {
            var name = Path.GetFileName(file);
            if (!GlobMatch(pattern, name)) continue;
            hits.AddValue(file);
            PathSeen?.Invoke(file);
            if (hits.Count >= max) break;
        }
        var result = new JsonObject { ["pattern"] = pattern, ["root"] = root, ["matches"] = hits };
        AddTruncation(result, state);
        return result;
    }

    /// <summary>内容搜索：正则或字面量，返回 <c>path / line / text</c> 三元组。</summary>
    private JsonObject GrepSearch(JsonObject a)
    {
        var needle = Str(a, "query") ?? Str(a, "pattern")
            ?? throw new AcpException("grep_search: missing query", "BAD_ARGUMENT");
        var root = Resolve(Str(a, "path") ?? ".");
        var realRoot = RealWorkspaceRoot();
        var max = Int(a, "maxResults") ?? 200;
        var caseSensitive = a["caseSensitive"]?.GetValue<bool>() ?? false;
        var include = Str(a, "include");
        Regex regex;
        try
        {
            regex = new Regex(needle, RegexOptions.Compiled |
                (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase), RegexMatchTimeout);
        }
        catch (ArgumentException)
        {
            regex = new Regex(Regex.Escape(needle), RegexOptions.Compiled |
                (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase), RegexMatchTimeout);
        }

        var matches = new JsonArray();
        var state = new WalkState();
        foreach (var file in Walk(root, realRoot, state))
        {
            if (include is { Length: > 0 } && !GlobMatch(include, Path.GetFileName(file))) continue;
            string[] lines;
            try { lines = File.ReadAllLines(file); }
            catch (Exception) { continue; }
            try
            {
                for (var i = 0; i < lines.Length; i++)
                {
                    if (!regex.IsMatch(lines[i])) continue;
                    matches.AddNode((JsonNode)new JsonObject { ["path"] = file, ["line"] = i + 1, ["text"] = lines[i].Trim() });
                    PathSeen?.Invoke(file);
                    if (matches.Count >= max) break;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // P2-3：正则超时按错误返回（TIMEOUT），不再静默跳过让 agent 误判「无匹配」。
                throw new AcpException($"grep_search: regex timeout on {Path.GetFileName(file)}", "TIMEOUT");
            }
            if (matches.Count >= max) break;
        }
        var result = new JsonObject { ["query"] = needle, ["root"] = root, ["matches"] = matches };
        AddTruncation(result, state);
        return result;
    }

    /// <summary>决策 §11-2：不挂 LSP —— 保留工具面，返回空诊断集并标注不可用。</summary>
    private JsonObject GetErrors() => new()
    {
        ["diagnostics"] = new JsonArray(),
        ["count"] = 0,
        ["note"] = "诊断不可用：Coax 未挂 LSP（决策 §11-2），get_errors 保留工具面并返回空集。",
    };

    /// <summary>F5 <c>file open</c>：在右栏查看器打开一个文件（相对 <c>cwd</c>）。</summary>
    private JsonObject FileOpen(JsonObject a)
    {
        var path = Str(a, "path") ?? Str(a, "file")
            ?? throw new AcpException("file_open: missing path", "BAD_ARGUMENT");
        // B1-2 / S-05：路径先进工作区策略再交窗口（窗口侧按同一工作区根解析）。
        _ = Resolve(path);
        if (FileOpenTarget is null) throw new AcpException("file_open: window not attached", "UNAVAILABLE");
        FileOpenTarget(path);
        return new JsonObject { ["ok"] = true, ["path"] = path };
    }

    /// <summary>F5 <c>file diff [--staged] [path]</c>：切到源代码管理的 Diff。</summary>
    private async Task<JsonObject> FileDiff(JsonObject a)
    {
        var path = Str(a, "path") ?? Str(a, "file");
        if (path is not null) _ = Resolve(path);
        var staged = a["staged"]?.GetValue<bool>() ?? false;
        if (FileDiffTarget is null) throw new AcpException("file_diff: window not attached", "UNAVAILABLE");
        var ok = await FileDiffTarget(path, staged).ConfigureAwait(false);
        return new JsonObject { ["ok"] = ok, ["path"] = path, ["staged"] = staged };
    }

    /// <summary>F5 <c>file open-changed</c>：打开源代码管理的变更列表。</summary>
    private async Task<JsonObject> FileOpenChanged(JsonObject a)
    {
        _ = a;
        if (OpenChangedTarget is null)
            throw new AcpException("file_open_changed: window not attached", "UNAVAILABLE");
        return new JsonObject { ["ok"] = await OpenChangedTarget().ConfigureAwait(false) };
    }

    /// <summary>F5 <c>terminal list</c>：当前工作区的终端页签（id / 标题 / 是否活动）。</summary>
    private async Task<JsonObject> TerminalList()
    {
        if (TerminalListFactory is null)
            throw new AcpException("terminal_list: window not attached", "UNAVAILABLE");
        var rows = new JsonArray();
        foreach (var (id, title, active) in await TerminalListFactory().ConfigureAwait(false))
            rows.AddNode((JsonNode)new JsonObject { ["id"] = id, ["title"] = title, ["active"] = active });
        return new JsonObject { ["terminals"] = rows };
    }

    /// <summary>F5 <c>terminal split</c>：把一条终端页签拆到右栏副组。</summary>
    private JsonObject TerminalSplit(JsonObject a)
    {
        var id = Str(a, "id") ?? Str(a, "terminalId") ?? Str(a, "terminal_id");
        if (TerminalSplitTarget is null)
            throw new AcpException("terminal_split: window not attached", "UNAVAILABLE");
        TerminalSplitTarget(id);
        return new JsonObject { ["ok"] = true, ["id"] = id };
    }

    /// <summary>F5 <c>terminal send</c>：把原文写入终端页签（缺省活动页签；不聚焦窗口）。</summary>
    private async Task<JsonObject> TerminalSend(JsonObject a)
    {
        var id = Str(a, "terminalId") ?? Str(a, "terminal_id") ?? Str(a, "id");
        var text = Str(a, "text") ?? Str(a, "input") ?? Str(a, "data");
        if (text is null) throw new AcpException("terminal_send: missing text", "INVALID_ARGUMENT");
        if (TerminalSendTarget is null)
            throw new AcpException("terminal_send: window not attached", "UNAVAILABLE");
        var ok = await TerminalSendTarget(id, text).ConfigureAwait(false);
        if (!ok) throw new AcpException("terminal_send: terminal not found: " + (id ?? "<active>"), "NOT_FOUND");
        return new JsonObject { ["ok"] = true, ["terminalId"] = id, ["chars"] = text.Length };
    }

    /// <summary>
    /// F5 <c>terminal wait --for tui-idle</c>：轮询页签运行态与最近输出时刻，连续
    /// <c>quietMs</c>（默认 500）无输出即返回；超时（默认 30 s）抛 <c>TIMEOUT</c>。
    /// 普通 <c>terminal wait</c> 仍转发 agent 的 <c>terminal/wait_for_exit</c>。
    /// </summary>
    private async Task<JsonObject> TerminalWaitAsync(JsonObject a, CancellationToken ct)
    {
        var mode = Str(a, "for") ?? Str(a, "mode");
        if (mode is not ("tui-idle" or "idle"))
            return await TerminalAsync("terminal_wait_for_exit", a, ct).ConfigureAwait(false);
        if (TerminalIdleProbe is null)
            throw new AcpException("terminal_wait_for_idle: window not attached", "UNAVAILABLE");
        var id = Str(a, "terminalId") ?? Str(a, "terminal_id") ?? Str(a, "id");
        var timeoutMs = Int(a, "timeoutMs") ?? 30_000;
        var quietMs = Int(a, "quietMs") ?? 500;
        var started = Environment.TickCount64;
        while (Environment.TickCount64 - started <= timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var (running, lastOutput) = await TerminalIdleProbe(id).ConfigureAwait(false);
            var quietFor = lastOutput <= 0 ? long.MaxValue : Environment.TickCount64 - lastOutput;
            if (!running || quietFor >= quietMs)
                return new JsonObject
                {
                    ["ok"] = true,
                    ["terminalId"] = id,
                    ["running"] = running,
                    ["quietForMs"] = lastOutput <= 0 ? -1 : quietFor,
                    ["waitedMs"] = Environment.TickCount64 - started,
                };
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new AcpException($"terminal_wait_for_idle: timed out after {timeoutMs} ms", "TIMEOUT");
    }

    // ─────────────────────── F5 脚本面 ───────────────────────

    /// <summary>工作区注册表：ps / current / create / set / rm（只动注册表，不删目录）。</summary>
    private JsonObject Worktree(JsonObject a)
    {
        var action = Str(a, "action") ?? "ps";
        switch (action)
        {
            case "ps":
            {
                var rows = new JsonArray();
                foreach (var entry in WorkspaceLauncher.List())
                    rows.AddNode((JsonNode)new JsonObject
                    {
                        ["path"] = entry.Path,
                        ["name"] = WorkspaceLauncher.DisplayName(entry.Path),
                        ["current"] = string.Equals(entry.Path, _cwd, StringComparison.OrdinalIgnoreCase),
                    });
                return new JsonObject { ["action"] = "ps", ["current"] = _cwd, ["worktrees"] = rows };
            }
            case "current":
                return new JsonObject
                {
                    ["action"] = "current",
                    ["path"] = _cwd,
                    ["name"] = _workspaceName ?? WorkspaceLauncher.DisplayName(_cwd),
                    ["workspaceId"] = _workspaceId,
                };
            case "create":
            case "set":
            {
                var path = Str(a, "path") ?? throw new AcpException($"worktree {action}: missing path", "BAD_ARGUMENT");
                var normalized = WorkspaceLauncher.Normalize(path);
                if (normalized is null || !Directory.Exists(normalized))
                    throw new AcpException($"worktree {action}: no such directory {path}", "NOT_FOUND");
                WorkspaceLauncher.Remember(normalized, Str(a, "name"));
                return new JsonObject { ["action"] = action, ["path"] = normalized, ["ok"] = true };
            }
            case "rm":
            {
                var path = Str(a, "path") ?? throw new AcpException("worktree rm: missing path", "BAD_ARGUMENT");
                WorkspaceLauncher.Forget(path);
                return new JsonObject { ["action"] = "rm", ["path"] = path, ["ok"] = true };
            }
            default:
                throw new AcpException($"worktree: unknown action {action}", "BAD_ARGUMENT");
        }
    }

    /// <summary>终端 profile：list 返回探测结果，set 写回默认 profile。</summary>
    private JsonObject Tab(JsonObject a)
    {
        var action = Str(a, "action") ?? "profile";
        if (action == "list")
            return new JsonObject { ["action"] = "list", ["profiles"] = ProfilesJson() };
        if (action != "profile")
            throw new AcpException($"tab: unknown action {action}", "BAD_ARGUMENT");
        if (Str(a, "id") is { Length: > 0 } id)
        {
            if (ProfileCatalog.Find(id) is null)
                throw new AcpException($"tab profile: unknown profile {id}", "NOT_FOUND");
            if (!TerminalSettings.Apply(TerminalSettings.FontFamily, TerminalSettings.FontSize,
                    TerminalSettings.LineHeight, TerminalSettings.MinContrast, TerminalSettings.CloseConfirm,
                    defaultProfileId: id))
                throw new AcpException($"tab profile: 配置未写盘（coax-terminal.json）", "WRITE_FAILED");
        }
        return new JsonObject
        {
            ["action"] = "profile",
            ["default"] = ProfileCatalog.Default?.Id ?? "",
            ["profiles"] = ProfilesJson(),
        };
    }

    private static JsonArray ProfilesJson()
    {
        var profiles = new JsonArray();
        foreach (var profile in ProfileCatalog.All)
            profiles.AddNode((JsonNode)new JsonObject
            {
                ["id"] = profile.Id,
                ["name"] = profile.DisplayName,
                ["source"] = profile.Source,
                ["default"] = profile.IsDefault,
            });
        return profiles;
    }

    /// <summary>cron 作业与跳过记录（共享存储，只读）。</summary>
    private JsonObject Automations(JsonObject a)
    {
        var action = Str(a, "action") ?? "list";
        if (action == "skips")
        {
            var skips = new JsonArray();
            foreach (var skip in AutomationService.RecentSkips)
                skips.AddNode((JsonNode)new JsonObject
                {
                    ["jobId"] = skip.JobId,
                    ["workspace"] = skip.Workspace,
                    ["reason"] = skip.Reason,
                    ["at"] = skip.At.ToString("O"),
                });
            return new JsonObject { ["action"] = "skips", ["skips"] = skips };
        }
        if (action != "list")
            throw new AcpException($"automations: unknown action {action}", "BAD_ARGUMENT");
        var jobs = new JsonArray();
        foreach (var job in AutomationService.AllJobs)
            jobs.AddNode((JsonNode)new JsonObject
            {
                ["id"] = job.Id,
                ["cron"] = job.Cron,
                ["prompt"] = job.Prompt,
                ["enabled"] = job.Enabled,
                ["workspace"] = job.Workspace,
                ["name"] = job.Name,
                ["nextRun"] = job.NextRun?.ToString("O"),
                ["lastRun"] = job.LastRun?.ToString("O"),
            });
        return new JsonObject { ["action"] = "list", ["jobs"] = jobs };
    }

    /// <summary>构建产物清单：默认 <c>&lt;cwd&gt;/artifacts</c>，按修改时间倒序（有界 Top-K，不物化全量）。</summary>
    private JsonObject Artifacts(JsonObject a)
    {
        var root = Resolve(Str(a, "path") ?? "artifacts");
        if (!Directory.Exists(root)) throw new AcpException($"artifacts: no such directory {root}", "NOT_FOUND");
        var realRoot = RealWorkspaceRoot();
        var max = Math.Clamp(Int(a, "maxResults") ?? 200, 1, 2000);
        var top = new PriorityQueue<ArtifactItem, long>(max + 1);
        var state = new WalkState();
        foreach (var file in Walk(root, realRoot, state, skipKnownDirs: false))
        {
            ArtifactItem item;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists) continue;
                item = new ArtifactItem(file, info.Length, info.LastWriteTimeUtc);
            }
            catch (Exception)
            {
                // 单条 FileInfo 失败（权限 / 并发删除 / 路径过长）跳过
                continue;
            }
            if (top.Count < max)
            {
                top.Enqueue(item, item.Modified.Ticks);
            }
            else if (top.TryPeek(out _, out var oldest) && item.Modified.Ticks > oldest)
            {
                top.Dequeue();
                top.Enqueue(item, item.Modified.Ticks);
            }
        }

        var ordered = new List<ArtifactItem>(top.Count);
        while (top.TryDequeue(out var item, out _)) ordered.Add(item);
        ordered.Sort(static (x, y) =>
        {
            var byTime = y.Modified.CompareTo(x.Modified);
            return byTime != 0 ? byTime : string.CompareOrdinal(x.Path, y.Path);
        });

        var files = new JsonArray();
        foreach (var item in ordered)
        {
            files.AddNode((JsonNode)new JsonObject
            {
                ["path"] = Path.GetRelativePath(root, item.Path),
                ["size"] = item.Size,
                ["modified"] = item.Modified.ToString("O"),
            });
        }
        var result = new JsonObject { ["root"] = root, ["count"] = files.Count, ["files"] = files };
        AddTruncation(result, state);
        return result;
    }

    private sealed record ArtifactItem(string Path, long Size, DateTime Modified);

    /// <summary>切到会话 / 文件（窗口在 UI 线程执行，不抢焦点）。</summary>
    private JsonObject GoTo(JsonObject a)
    {
        var kind = Str(a, "kind") ?? "session";
        var id = Str(a, "id") ?? Str(a, "target")
            ?? throw new AcpException("goto: missing id", "BAD_ARGUMENT");
        // B1-A 复审 P1-2：goto 打开文件与 file_open 走同一窗口入口，先过工作区路径策略。
        if (kind == "file") _ = Resolve(id);
        if (GoToTarget is null) throw new AcpException("goto: window not attached", "UNAVAILABLE");
        GoToTarget(kind, id);
        return new JsonObject { ["ok"] = true, ["queued"] = true, ["kind"] = kind, ["id"] = id };
    }

    /// <summary>应用快照（与 MCP host_context 同一份）。</summary>
    private JsonObject Snapshot() =>
        AppSnapshotFactory?.Invoke() ?? throw new AcpException("snapshot: unavailable", "UNAVAILABLE");

    /// <summary>UI 动作转发：窗口注册在 UiActionRouter，桥只做白名单与错误映射。</summary>
    private Task<JsonObject> UiAsync(JsonObject a, CancellationToken ct)
    {
        var target = UiTarget
            ?? throw new AcpException("ui: window not attached", "UNAVAILABLE");
        return target(a, ct);
    }

    /// <summary>
    /// 兼容别名：旧 <c>click</c> 形状保持 <c>{ok,target}</c>，实现走 <c>ui.click</c>。
    /// 找不到 / 歧义映射为 <c>ok:false</c>；其余错误原样抛出。
    /// </summary>
    private async Task<JsonObject> ClickCompatAsync(JsonObject a, CancellationToken ct)
    {
        var target = Str(a, "target") ?? Str(a, "control") ?? Str(a, "name")
            ?? throw new AcpException("click: missing target", "BAD_ARGUMENT");
        if (UiTarget is null) throw new AcpException("click: window not attached", "UNAVAILABLE");

        try
        {
            var result = await UiTarget(new JsonObject
            {
                ["action"] = "ui.click",
                ["target"] = target,
                ["observe"] = "none",
            }, ct).ConfigureAwait(false);
            return new JsonObject
            {
                ["ok"] = true,
                ["target"] = result["target"]?.GetValue<string>() ?? target,
            };
        }
        catch (AcpException ex) when (ex.Code is "TARGET_NOT_FOUND" or "AMBIGUOUS_TARGET")
        {
            return new JsonObject { ["ok"] = false, ["target"] = target };
        }
    }

    /// <summary>
    /// 执行一条 shell 命令（设计文档 §5.1）：输出按字符块流式读取（保留原始换行与无换行尾行），
    /// 同时把原文追加到窗口级注册表；stdout+stderr 合计保存上限 1 MB，超限继续排空管道但不再保留，
    /// 返回 JSON 只新增可选的 <c>killed</c> / <c>truncated</c> 字段。
    /// 停止有三条独立来源：用户点「停止」（killed）、超时（timedOut）、HTTP 请求取消（killed）。
    /// </summary>
    private async Task<JsonObject> RunTerminalAsync(JsonObject a, CancellationToken ct)
    {
        var command = Str(a, "command") ?? throw new AcpException("run_terminal: missing command", "BAD_ARGUMENT");
        var cwd = Resolve(Str(a, "cwd") ?? ".", requireExists: true);
        var timeout = Int(a, "timeoutMs") ?? DefaultTimeoutMs;

        var handle = _terminals?.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = command,
            Cwd = cwd,
            WorkspaceId = _workspaceId,
            WorkspaceName = _workspaceName,
            // 条目名优先用这条命令的使用描述（ChatACP execute 标签口径）。
            Description = TerminalEntryNaming.DescriptionOf(a),
        });

        using var userStop = new CancellationTokenSource();
        var userStopped = 0;
        handle?.SetStop(() =>
        {
            Interlocked.Exchange(ref userStopped, 1);
            try { userStop.Cancel(); return true; }
            catch (ObjectDisposedException) { return true; /* 已收尾：进程已退出 */ }
        });

        var psi = new ProcessStartInfo
        {
            // 与 ACP 终端桥同一个 shell（Windows=cmd.exe），两条终端路径行为一致。
            FileName = OperatingSystem.IsWindows()
                ? Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe"
                : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? "/d /s /c " + command : "-c " + command,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            handle?.Complete(null, AgentTerminalOutcome.Failed);
            _log?.Invoke($"[bridge] run_terminal 启动失败：{ex.Message} ({command})");
            throw new AcpException("run_terminal 启动失败：" + ex.Message, "START_FAILED");
        }

        var budget = new TerminalOutputBudget(RunTerminalOutputLimitBytes);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outTask = PumpAsync(process.StandardOutput, stdout, handle, budget);
        var errTask = PumpAsync(process.StandardError, stderr, handle, budget);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, userStop.Token);
        if (timeout > 0) timeoutCts.CancelAfter(timeout);

        var canceled = false;
        var killConfirmed = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
            try { process.Kill(true); }
            catch (InvalidOperationException) { /* 已退出：下面按 HasExited 判定 */ }
            catch (Exception ex) { _log?.Invoke($"[bridge] run_terminal 终止失败：{ex.Message}"); }
            // Kill 只表示信号已下发：等真实退出（上限 5 s），再收管道 EOF，最后一行输出不丢。
            try
            {
                using var exitWait = new CancellationTokenSource(5000);
                await process.WaitForExitAsync(exitWait.Token).ConfigureAwait(false);
            }
            catch (Exception) { /* 超时：进程仍活着，下面按「停止失败」收尾 */ }
            try { killConfirmed = process.HasExited; } catch (Exception) { killConfirmed = false; }
        }

        // 管道读循环在进程退出后自然 EOF；极端情况下（句柄未关）限时等待，不把工具调用挂死。
        await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(5000)).ConfigureAwait(false);

        var killedByUser = Volatile.Read(ref userStopped) == 1;
        var canceledByRequest = canceled && !killedByUser && ct.IsCancellationRequested;
        var timedOut = canceled && !killedByUser && !canceledByRequest;
        var stopRequested = killedByUser || canceledByRequest;
        // 「已中止」必须建立在进程真的退出之上：杀不动时如实报失败，不谎报 killed。
        var stopConfirmed = stopRequested && killConfirmed;
        var stopFailed = stopRequested && !killConfirmed;
        int? exitCode = null;
        try { if (process.HasExited) exitCode = process.ExitCode; } catch (Exception) { exitCode = null; }

        var outcome = stopFailed
            ? AgentTerminalOutcome.Failed
            : stopConfirmed
                ? AgentTerminalOutcome.Killed
                : timedOut
                    ? AgentTerminalOutcome.TimedOut
                    : AgentTerminalOutcome.Exited;
        // 中止且已确认退出没有真实退出码：与工具返回的 exitCode=-1 对齐，条带不显示「-」。
        var reportedExit = exitCode ?? (stopConfirmed ? -1 : null);
        handle?.Complete(reportedExit, outcome);

        _log?.Invoke($"[bridge] run_terminal exit={exitCode?.ToString() ?? "-"} killed={stopConfirmed} " +
                     $"stopFailed={stopFailed} timedOut={timedOut} truncated={budget.Truncated} ({command})");
        var result = new JsonObject
        {
            ["command"] = command,
            ["cwd"] = cwd,
            ["exitCode"] = exitCode ?? -1,
            ["timedOut"] = timedOut,
            ["stdout"] = stdout.ToString(),
            ["stderr"] = stderr.ToString(),
        };
        if (stopConfirmed) result["killed"] = true;
        if (stopFailed)
        {
            result["killed"] = false;
            result["killFailed"] = true;
        }
        if (budget.Truncated) result["truncated"] = true;
        return result;
    }

    /// <summary>
    /// 逐块读取一路输出：原文回给 agent（受合计上限约束）并追加到注册表（注册表另有 64 KB 保尾）。
    /// 达到上限后仍继续读，保证子进程不会因管道写满而卡死。
    /// </summary>
    private static async Task PumpAsync(StreamReader reader, StringBuilder sink,
        IAgentTerminalHandle? handle, TerminalOutputBudget budget)
    {
        var buffer = new char[8192];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false)) > 0)
            {
                var chunk = new string(buffer, 0, n);
                handle?.Append(chunk);
                var take = budget.Take(chunk, out var kept);
                if (take > 0) sink.Append(kept, 0, take);
            }
        }
        catch (Exception) { /* 进程被杀时的管道中止 */ }
    }

    /// <summary>宿主工具对 agent 的单次返回上限（stdout+stderr 合计，按 UTF-8 字节计）。</summary>
    private sealed class TerminalOutputBudget(int limitBytes)
    {
        private readonly object _gate = new();
        private int _remaining = Math.Max(0, limitBytes);

        public bool Truncated { get; private set; }

        /// <summary>返回可保留的字符数，<paramref name="kept"/> 为按 UTF-8 字节边界截好的前缀。</summary>
        public int Take(string chunk, out string kept)
        {
            kept = chunk;
            lock (_gate)
            {
                if (_remaining <= 0)
                {
                    if (chunk.Length > 0) Truncated = true;
                    kept = "";
                    return 0;
                }
                var bytes = Encoding.UTF8.GetByteCount(chunk);
                if (bytes <= _remaining)
                {
                    _remaining -= bytes;
                    return chunk.Length;
                }
                var chars = Utf8PrefixChars(chunk, _remaining);
                if (chars < chunk.Length) Truncated = true;
                kept = chunk[..chars];
                _remaining = 0;
                return chars;
            }
        }

        private static int Utf8PrefixChars(string text, int maxBytes)
        {
            var used = 0;
            var i = 0;
            while (i < text.Length)
            {
                var step = i + 1 < text.Length && char.IsSurrogatePair(text[i], text[i + 1]) ? 2 : 1;
                var size = Encoding.UTF8.GetByteCount(text.AsSpan(i, step));
                if (used + size > maxBytes) break;
                used += size;
                i += step;
            }
            return i;
        }
    }

    /// <summary>
    /// <c>terminal_snapshot</c>（设计文档 §8.1）：读当前 / 指定用户终端页签的文本快照。
    /// 读取委托由工作区运行时提供（闭包绑定该工作区的 Terminal 集合，并封送到 UI 线程）；
    /// 桥本身不引用任何 UI 类型。
    /// </summary>
    private async Task<JsonObject> TerminalSnapshotAsync(JsonObject a, CancellationToken ct)
    {
        var read = _readTerminal
            ?? throw new AcpException("会话未就绪：终端快照不可用", "SESSION_NOT_READY");
        var tabId = Str(a, "tabId");
        var maxLines = Int(a, "maxLines") ?? 200;
        maxLines = Math.Clamp(maxLines, 1, 2000);
        var includeScrollback = a["includeScrollback"]?.GetValue<bool>() ?? true;
        var result = await read(tabId, maxLines, includeScrollback, ct).ConfigureAwait(false);
        if (result["error"] is not null) throw new AcpException(
            result["error"]!.GetValue<string>(), result["code"]?.GetValue<string>() ?? "NO_TERMINAL");
        return result;
    }

    /// <summary><c>terminal_history</c>（P4）：结构化命令历史；开关关闭时白名单已拒绝。</summary>
    private async Task<JsonObject> TerminalHistoryAsync(JsonObject a, CancellationToken ct)
    {
        var read = _readTerminalHistory
            ?? throw new AcpException("终端历史不可用（shell 集成未启用）", "TOOL_NOT_ALLOWED");
        var tabId = Str(a, "tabId");
        var max = Math.Clamp(Int(a, "maxCommands") ?? 50, 1, 200);
        return await read(tabId, max, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// R8 上下文三件套：<c>terminal_selection</c> / <c>terminal_last_command</c> / <c>terminal_cwd</c>。
    /// 共用一次 UI 线程读取，按 <paramref name="field"/> 只回一项，避免把整段输出塞进上下文。
    /// </summary>
    private async Task<JsonObject> TerminalContextAsync(JsonObject a, string field, CancellationToken ct)
    {
        var read = _readTerminalContext
            ?? throw new AcpException("会话未就绪：终端上下文不可用", "SESSION_NOT_READY");
        var result = await read(Str(a, "tabId"), ct).ConfigureAwait(false);
        if (result["error"] is not null) throw new AcpException(
            result["error"]!.GetValue<string>(), result["code"]?.GetValue<string>() ?? "NO_TERMINAL");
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

    /// <summary>
    /// <c>terminal_*</c> 六件套直接复用 ACP 的终端桥（同一批终端 id 空间），
    /// 方法名按白名单映射到 ACP 方法（create/wait_for_exit/output/kill/release）。
    /// </summary>
    private async Task<JsonObject> TerminalAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        var terminal = _session()?.TerminalBridge
            ?? throw new AcpException("会话未就绪：终端桥不可用", "SESSION_NOT_READY");
        var method = name switch
        {
            "terminal_create" => "terminal/create",
            "terminal_wait_for_exit" => "terminal/wait_for_exit",
            "terminal_output" => "terminal/output",
            "kill_terminal" => "terminal/kill",
            "release_terminal" => "terminal/release",
            _ => throw new AcpException($"unknown terminal tool: {name}", "TOOL_NOT_ALLOWED", -32601),
        };
        var args = arguments.DeepClone() as JsonObject ?? [];
        if (method == "terminal/create" && Str(args, "cwd") is null) args["cwd"] = _cwd;
        return await terminal.HandleAsync(method, args, ct).ConfigureAwait(false);
    }

    // ─────────────────────────── 小工具 ───────────────────────────

    /// <summary>
    /// 工作区路径策略（B1-2 / S-05）：列目录 / 检索 / 建目录 / artifacts / run_terminal cwd 共用；
    /// 绝对与相对路径都解析后校验落在工作区内，并逐段解析 junction / 符号链接防逃逸。
    /// 任何拒绝原因（越界 / 不存在 / 无效 / 无法解析 / 符号链接逃逸）统一抛
    /// <c>PATH_OUTSIDE_WORKSPACE</c>，具体原因在消息的 <c>path rejected: …</c> 后（B1-A 复审 P2-4）。
    /// </summary>
    private string Resolve(string path, bool requireExists = false)
    {
        if (!WorkspacePolicy.TryResolveInWorkspace(_cwd, path, allowAbsolute: true, requireExists,
                out var full, out var error))
            throw new AcpException($"path rejected: {error}", "PATH_OUTSIDE_WORKSPACE");
        return full;
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static readonly string[] SkipDirs = [".git", "bin", "obj", "node_modules", ".vs", "dist"];

    /// <summary>正则匹配超时（B1-5 / S-13）：病态模式超时即报错（AcpException TIMEOUT），避免挂死请求。</summary>
    internal static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromSeconds(2);

    /// <summary>单次遍历的全局条目预算（B1-5 / S-13）；超限停止并令调用方标注 <c>truncated</c>。</summary>
    internal const int WalkMaxEntries = 200_000;

    /// <summary>测试钩子：覆盖遍历条目预算（缩小后验证 truncated 路径）。</summary>
    internal static int? WalkMaxEntriesForTest { get; set; }

    /// <summary>测试钩子：返回 true 时在枚举该目录时注入异常（验证 enumErrors / truncated，P2-2）。</summary>
    internal static Func<string, bool, bool>? ForceEnumErrorForTest { get; set; }

    private sealed class WalkState
    {
        public int Entries;
        public bool Truncated;
        public string? TruncatedReason;
        public int EnumErrors;

        public void MarkTruncated(string reason)
        {
            Truncated = true;
            TruncatedReason ??= reason;
        }
    }

    /// <summary>P2-2：结果可能不全时统一输出 truncated / truncatedReason / enumErrors。</summary>
    private static void AddTruncation(JsonObject result, WalkState state)
    {
        if (!state.Truncated && state.EnumErrors == 0) return;
        result["truncated"] = true;
        if (state.TruncatedReason is { } reason) result["truncatedReason"] = reason;
        if (state.EnumErrors > 0) result["enumErrors"] = state.EnumErrors;
    }

    private string RealWorkspaceRoot() =>
        WorkspacePolicy.RealRoot(_cwd)
        ?? throw new AcpException("path rejected: 工作区路径无法解析", "PATH_OUTSIDE_WORKSPACE");

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception) { return true; }
    }

    /// <summary>
    /// 递归枚举工作区内文件（B1-A 复审 P1-3）：不跟随内嵌 junction / 符号链接，目录与文件
    /// 都经 <see cref="WorkspacePolicy.IsEntryInside"/> 校验真实路径；无权限或属性读取失败按跳过处理。
    /// B1-5 / S-13：逐目录隔离枚举期异常（无权限 / 超长路径 / IO），并有全局条目预算。
    /// </summary>
    private IEnumerable<string> Walk(string root, string realRoot, WalkState state, int depth = 0,
        bool skipKnownDirs = true)
    {
        if (state.Truncated) yield break;
        if (depth > 12)
        {
            // P2-2：深度上限截断也要让调用方可见。
            state.MarkTruncated("depth");
            yield break;
        }
        if (!Directory.Exists(root)) yield break;
        var files = SafeEnumerate(root, dirsOnly: false, state);
        foreach (var f in files)
        {
            if (IsReparsePoint(f) || !WorkspacePolicy.IsEntryInside(_cwd, realRoot, f)) continue;
            yield return f;
        }
        if (state.Truncated) yield break;

        var dirs = SafeEnumerate(root, dirsOnly: true, state);
        foreach (var d in dirs)
        {
            if (skipKnownDirs && SkipDirs.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) continue;
            if (IsReparsePoint(d) || !WorkspacePolicy.IsEntryInside(_cwd, realRoot, d)) continue;
            foreach (var f in Walk(d, realRoot, state, depth + 1, skipKnownDirs)) yield return f;
            if (state.Truncated) yield break;
        }
    }

    /// <summary>逐项推进枚举并在枚举期异常时结束该目录（保留已得项），同时扣减全局条目预算。</summary>
    private static List<string> SafeEnumerate(string dir, bool dirsOnly, WalkState state)
    {
        var result = new List<string>();
        IEnumerator<string>? enumerator = null;
        try
        {
            if (ForceEnumErrorForTest is { } hook && hook(dir, dirsOnly))
                throw new IOException("injected enumeration failure");
            enumerator = dirsOnly
                ? Directory.EnumerateDirectories(dir).GetEnumerator()
                : Directory.EnumerateFiles(dir).GetEnumerator();
            while (true)
            {
                try
                {
                    if (!enumerator.MoveNext()) break;
                }
                catch (Exception)
                {
                    // 枚举期异常（无权限 / 路径过长 / IO）：保留已得条目并结束该目录；结果可能不全。
                    state.EnumErrors++;
                    state.MarkTruncated("enum");
                    break;
                }
                result.Add(enumerator.Current);
                if (++state.Entries >= (WalkMaxEntriesForTest ?? WalkMaxEntries))
                {
                    state.MarkTruncated("entries");
                    break;
                }
            }
        }
        catch (Exception)
        {
            // 构造枚举器失败（目录刚被删除 / 无权限）：该目录视为空，结果可能不全。
            state.EnumErrors++;
            state.MarkTruncated("enum");
        }
        finally
        {
            enumerator?.Dispose();
        }
        return result;
    }

    /// <summary>极简 glob：支持 <c>*</c> / <c>?</c>，大小写不敏感；带超时（B1-5 / S-13），超时抛 <c>TIMEOUT</c>（P2-3）。</summary>
    internal static bool GlobMatch(string pattern, string name)
    {
        if (pattern is "*" or "") return true;
        var regex = "^" + EscapeGlob(pattern) + "$";
        try
        {
            return Regex.IsMatch(name, regex, RegexOptions.IgnoreCase, RegexMatchTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new AcpException("glob: pattern match timeout", "TIMEOUT");
        }
    }

    private static string EscapeGlob(string pattern) =>
        Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".");

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private void WriteConfig()
    {
        if (ConfigPathOverride is { Length: > 0 } overridePath)
        {
            ConfigPath = overridePath;
            var overridePayload = BuildConfigPayload(Url, Token, Environment.ProcessId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            WriteConfigAtomic(ConfigPath, overridePayload);
            return;
        }
        // 共用清单可能属于另一个存活的宿主（如 VS Code 的 ChatACP 扩展）：
        // 那种情况下不抢占共用文件，改写专用清单。
        var holder = ReadPid(SharedConfigPath);
        ConfigPath = holder is int pid && pid != Environment.ProcessId && IsAlive(pid)
            ? PrivateConfigPath
            : SharedConfigPath;

        var payload = BuildConfigPayload(Url, Token, Environment.ProcessId,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        WriteConfigAtomic(ConfigPath, payload);
    }

    /// <summary>宿主桥清单载荷（字段集合与 ChatACP host-bridge.json 契约一致）。</summary>
    internal static JsonObject BuildConfigPayload(string url, string token, int pid, long updatedAt) => new()
    {
        ["version"] = 1,
        ["url"] = url,
        ["token"] = token,
        ["pid"] = pid,
        ["updatedAt"] = updatedAt,
    };

    /// <summary>清单原子写（B1-1 / S-08）：复用 <see cref="AtomicFile"/>（临时文件 + fsync + 换名重试）。</summary>
    internal static void WriteConfigAtomic(string path, JsonObject payload) =>
        AtomicFile.WriteAllText(path, payload.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
        }));

    private static bool IsAlive(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (Exception) { return false; }
    }

    private static int? ReadPid(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            return node?["pid"]?.GetValue<int>();
        }
        catch (Exception) { return null; }
    }
}
