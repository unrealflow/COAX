using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// MCP 桥（plan §4.6 / §4-10）：HTTP 监听与每请求调度已经移到 <c>Coax.AcpHost</c>，
/// 本类只在桌面进程里跑命名管道服务，把宿主转发来的 JSON-RPC 请求分发到工具面。
/// 五个端点 <c>/mcp/tools</c>、<c>/mcp/context</c>、<c>/mcp/wci</c>、<c>/mcp/workers</c>、
/// <c>/mcp/todo</c> 各自独立。
///
/// 协议面：JSON-RPC 2.0 单发与批量；方法 <c>initialize</c>、<c>notifications/initialized</c>、
/// <c>ping</c>、<c>tools/list</c>、<c>tools/call</c>。SSE 与鉴权仍在桌面侧按同一口径决定，
/// 宿主只负责 HTTP 编解码与并发调度。
/// </summary>
public sealed class McpBridge : IAsyncDisposable
{
    public const string ProtocolVersion = "2025-06-18";

    private readonly string _token;
    private readonly string _cwd;
    private readonly Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> _tools;
    private readonly Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> _context;
    private readonly Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> _wci;
    private readonly Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> _workers;
    private readonly Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> _todo;
    private readonly Action<string>? _log;
    private CancellationTokenSource _cts = new();
    private NamedPipeServerStream? _pipeServer;
    private Process? _relay;
    private string _pipeName = "";
    private bool _running;
    private Task? _loop;
    private bool _exitHooked;

    public McpBridge(
        string cwd,
        string token,
        Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> tools,
        Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> context,
        Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> wci,
        Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> workers,
        Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> todo,
        Action<string>? log = null)
    {
        _cwd = cwd;
        _token = token;
        _tools = tools;
        _context = context;
        _wci = wci;
        _workers = workers;
        _todo = todo;
        _log = log;
    }

    public string Url { get; private set; } = "";

    /// <summary>tools/list 的可用性过滤（服务名, 工具名）=&gt; 是否广告；null = 全量。</summary>
    public Func<string, string, bool>? ToolFilter { get; set; }

    public bool Running => _running;

    public IReadOnlyList<string> Endpoints { get; } =
        ["/mcp/tools", "/mcp/context", "/mcp/wci", "/mcp/workers", "/mcp/todo"];

    /// <summary>
    /// HTTP 监听是否可用（由 <c>Coax.AcpHost</c> 子进程承载）。宿主缺失或已退出时为 false：
    /// 此时端点连不上，不能再把 URL 注入给 agent。
    /// </summary>
    public bool HttpListening
    {
        get
        {
            try { return _running && _relay is { HasExited: false }; }
            catch (Exception) { return false; }
        }
    }

    /// <summary>端点清单（url / token / pid / listenerPid / endpoints），供外部探针与 CLI 发现 MCP 服务。</summary>
    public static string ManifestPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp", "mcp.coax.json");

    public void Start()
    {
        if (_running) return;
        // 关掉最后一个 agent 会停监听；再次起 agent 时换一个新的取消源，循环才能重新跑。
        if (_cts.IsCancellationRequested)
        {
            _cts.Dispose();
            _cts = new CancellationTokenSource();
        }
        var port = FreePort();
        Url = $"http://127.0.0.1:{port}";
        _pipeName = "coax-mcp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
        _relay = AcpHostTransport.StartMcpRelay(port, _pipeName, _token,
            line => _log?.Invoke(line));
        _running = true;
        _loop = Task.Run(() => PipeLoopAsync(_cts.Token));
        WriteManifest();
        _log?.Invoke(_relay is null
            ? $"MCP 桥 {Url} 无宿主：HTTP 监听不可用（管道 {_pipeName}）"
            : $"MCP 桥 {Url} 监听进程={_relay.Id} 管道={_pipeName}{string.Join("|", Endpoints)}");
        if (_exitHooked) return;
        _exitHooked = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { _pipeServer?.Dispose(); } catch (Exception) { /* 退出期竞态 */ }
            try { if (_relay is { HasExited: false }) _relay.Kill(entireProcessTree: true); }
            catch (Exception) { /* 已退出 */ }
            RemoveManifestIfOurs();
        };
    }

    private void WriteManifest()
    {
        try
        {
            var dir = Path.GetDirectoryName(ManifestPath)!;
            Directory.CreateDirectory(dir);
            var payload = new JsonObject
            {
                ["version"] = 1,
                ["url"] = Url,
                ["token"] = _token,
                ["pid"] = Environment.ProcessId,
                ["listenerPid"] = _relay is { HasExited: false } relay ? relay.Id : null,
                ["listening"] = HttpListening,
                ["pipe"] = _pipeName,
                ["endpoints"] = new JsonArray([.. Endpoints.Select(e => (JsonNode?)(Url + e))]),
                ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            File.WriteAllText(ManifestPath, payload.ToJsonString());
        }
        catch (Exception ex)
        {
            _log?.Invoke("MCP 清单写入失败：" + ex.Message);
        }
    }

    private void RemoveManifestIfOurs()
    {
        try
        {
            if (!File.Exists(ManifestPath)) return;
            var node = JsonNode.Parse(File.ReadAllText(ManifestPath));
            var pid = node is JsonObject o ? Json.IntOf(o, "pid") : null;
            if (pid == Environment.ProcessId) File.Delete(ManifestPath);
        }
        catch (Exception) { /* 删不掉就留着，pid 校验会兜住 */ }
    }

    /// <summary>角色 token：primary 用主 token，worker 用派生 token（不可反推主 token）。</summary>
    public string TokenFor(string caller) =>
        caller.StartsWith(McpPolicy.WorkerCaller, StringComparison.Ordinal)
            ? WorkerToken(_token)
            : _token;

    private static string WorkerToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token + ":worker")));

    /// <summary>Bearer 头 → 调用来源；未知 token 返回 null（调用方回 401）。</summary>
    private string? CallerOf(string? header)
    {
        if (string.IsNullOrEmpty(header)) return null;
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var token = header[prefix.Length..].Trim();
        if (TokenGuard.Matches(token, _token)) return McpPolicy.PrimaryCaller;
        if (TokenGuard.Matches(token, WorkerToken(_token))) return McpPolicy.WorkerCaller;
        return null;
    }

    /// <summary>构造 session/new 的 mcpServers 数组（type=http + Bearer 头）。</summary>
    /// <param name="names">
    /// 只下发这些端点（顺序不变）；null = 全量。调用方按「该 agent 真会用」过滤：
    /// 关掉的 WCI 索引、关掉或不可派的 worker 池不再挂空端点，少几项 agent 侧 initialize 探活。
    /// </param>
    /// <param name="caller">agent 身份（primary / worker）：决定 Bearer 与工具面写能力。</param>
    public IReadOnlyList<JsonObject> BuildMcpServers(IReadOnlyCollection<string>? names = null,
        string caller = McpPolicy.PrimaryCaller)
    {
        // 宿主缺失 / 已退出时端点没有 HTTP 监听：注入只会让 agent 反复握手失败。
        if (!HttpListening)
        {
            _log?.Invoke("MCP 端点未下发：HTTP 监听不可用（Coax.AcpHost 缺失或已退出）");
            return [];
        }
        return BuildServerEntries(names, caller);
    }

    /// <summary>
    /// 构造端点条目，不做监听门禁：调用方需自行确认 HTTP 可用（测试 / 探针校验 Bearer
    /// 与端点过滤时无需启动 AcpHost）。
    /// </summary>
    internal IReadOnlyList<JsonObject> BuildServerEntries(
        IReadOnlyCollection<string>? names, string caller)
    {
        var bearer = TokenFor(caller);
        var list = new List<JsonObject>();
        for (var i = 0; i < Endpoints.Count; i++)
        {
            var name = i switch
            {
                0 => "chatacp-tools",
                1 => "chatacp-context",
                2 => "chatacp-wci",
                3 => "chatacp-workers",
                _ => "chatacp-todo",
            };
            if (names is not null && !names.Contains(name, StringComparer.Ordinal)) continue;
            list.Add(new JsonObject
            {
                ["type"] = "http",
                ["name"] = name,
                ["url"] = Url + Endpoints[i],
                ["headers"] = new JsonArray
                {
                    (JsonNode)new JsonObject { ["name"] = "Authorization", ["value"] = "Bearer " + bearer },
                },
            });
        }
        return list;
    }

    public async Task StopAsync()
    {
        if (!_running) return;
        _running = false;
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _pipeServer?.Dispose(); } catch (Exception) { /* 已释放 */ }
        _pipeServer = null;
        try { if (_relay is { HasExited: false }) _relay.Kill(entireProcessTree: true); }
        catch (Exception) { /* 已退出 */ }
        try { _relay?.Dispose(); } catch (Exception) { /* 已释放 */ }
        _relay = null;
        RemoveManifestIfOurs();
        if (_loop is not null) await Task.WhenAny(_loop, Task.Delay(800)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    // ─────────────────────────── 命名管道循环 ───────────────────────────

    private async Task PipeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            _pipeServer = server;
            try { await server.WaitForConnectionAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { server.Dispose(); return; }
            catch (Exception) { server.Dispose(); return; }

            _ = Task.Run(() => ServePipeAsync(server, ct), CancellationToken.None);
        }
    }

    private async Task ServePipeAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        try
        {
            await using (server)
            {
                using var reader = new StreamReader(server, new UTF8Encoding(false),
                    detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false),
                    bufferSize: 64 * 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) return;
                var request = JsonNode.Parse(line) as JsonObject;
                var path = (string?)request?["path"] ?? "/";
                var auth = (string?)request?["auth"];
                var accept = (string?)request?["accept"] ?? "";
                var body = (string?)request?["body"] ?? "";

                var (status, payload, sse) = await HandleRequestAsync(path, auth, accept, body, ct)
                    .ConfigureAwait(false);
                var reply = new JsonObject { ["coax"] = "mcp.result", ["status"] = status, ["sse"] = sse };
                if (payload is not null) reply["body"] = payload.ToJsonString();
                await writer.WriteLineAsync(reply.ToJsonString()).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke("MCP 管道请求失败：" + ex.Message);
        }
    }

    /// <summary>桌面侧处理一条已鉴权的 MCP 请求；HTTP 编解码与并发调度在宿主进程。</summary>
    private async Task<(int Status, JsonNode? Payload, bool Sse)> HandleRequestAsync(
        string path, string? auth, string accept, string body, CancellationToken ct)
    {
        var index = Endpoints.ToList().FindIndex(e => string.Equals(e, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return (404, new JsonObject { ["error"] = "unknown mcp endpoint: " + path }, false);
        var caller = CallerOf(auth);
        if (caller is null)
            return (401, new JsonObject { ["error"] = "unauthorized" }, false);

        var payload = JsonNode.Parse(body);
        var handler = index switch { 0 => _tools, 1 => _context, 2 => _wci, 3 => _workers, _ => _todo };
        var serverName = new[]
        {
            "chatacp-tools", "chatacp-context", "chatacp-wci", "chatacp-workers", "chatacp-todo",
        }[index];

        JsonNode? response = payload is JsonArray batch
            ? await HandleBatchAsync(batch, serverName, handler, caller, ct).ConfigureAwait(false)
            : await HandleSingleAsync(payload as JsonObject, serverName, handler, caller, ct).ConfigureAwait(false);

        // 通知单独发送（无 id）→ 202 无体，符合 Streamable HTTP 语义。
        if (response is null) return (202, null, false);
        return (200, response, WantsSse(accept));
    }

    /// <summary>探针入口：不走 HTTP，直接验证请求分发与应答形态。</summary>
    internal async Task<(int Status, string? Body)> HandleForProbeAsync(string path, string token, string body)
    {
        var (status, payload, _) = await HandleRequestAsync(path, "Bearer " + token,
            "application/json", body, CancellationToken.None).ConfigureAwait(false);
        return (status, payload?.ToJsonString());
    }

    private async Task<JsonObject?> HandleSingleAsync(
        JsonObject? message, string serverName,
        Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> handler,
        string caller, CancellationToken ct)
    {
        if (message is null) return Error(null, -32700, "parse error");
        return await DispatchAsync(message, serverName, handler, caller, ct).ConfigureAwait(false);
    }

    private async Task<JsonArray> HandleBatchAsync(
        JsonArray batch, string serverName,
        Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> handler,
        string caller, CancellationToken ct)
    {
        var results = new JsonArray();
        foreach (var item in batch)
        {
            if (item is not JsonObject message) continue;
            var r = await DispatchAsync(message, serverName, handler, caller, ct).ConfigureAwait(false);
            if (r is not null) results.AddNode(r);
        }
        return results;
    }

    private async Task<JsonObject?> DispatchAsync(
        JsonObject message, string serverName,
        Func<string, JsonObject, string, CancellationToken, Task<JsonObject>> handler,
        string caller, CancellationToken ct)
    {
        var method = message["method"]?.GetValue<string>() ?? "";
        var id = message["id"]?.DeepClone();
        var parms = message["params"] as JsonObject ?? [];

        switch (method)
        {
            case "initialize":
            {
                var requested = parms["protocolVersion"]?.GetValue<string>();
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = requested is { Length: > 0 } ? requested : ProtocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = serverName,
                        ["version"] = "coax-1.0.0",
                    },
                    ["instructions"] = $"Coax 桌面版 MCP 端点（{serverName}），工作目录 {_cwd}。",
                });
            }

            case "notifications/initialized":
            case "notifications/cancelled":
                return null; // 通知：不产生应答

            case "ping":
                return Result(id, new JsonObject());

            case "tools/list":
            {
                var defs = ToolDefinitions(serverName);
                if (ToolFilter is { } filter)
                {
                    // 未装配 / 设置里关掉的工具不广告：清单与分发同一口径（Surface.ToolEnabled）。
                    for (var i = defs.Count - 1; i >= 0; i--)
                    {
                        var name = defs[i]?["name"]?.GetValue<string>() ?? "";
                        if (!filter(serverName, name)) defs.RemoveAt(i);
                    }
                }
                return Result(id, new JsonObject { ["tools"] = defs });
            }

            case "tools/call":
            {
                var name = parms["name"]?.GetValue<string>() ?? "";
                var arguments = parms["arguments"] as JsonObject ?? [];
                try
                {
                    var output = await handler(name, arguments, caller, ct).ConfigureAwait(false);
                    var content = new JsonArray
                    {
                        (JsonNode)new JsonObject { ["type"] = "text", ["text"] = output.ToJsonString() },
                    };
                    // V3.6：view_image 一类工具的结果带 dataUri；按 MCP 语义补一个 image 内容块，
                    // 客户端因此能直接渲染图片，而不是解析整段 JSON。
                    if (ImageBlockOf(output) is { } image) content.AddNode(image);
                    return Result(id, new JsonObject
                    {
                        ["content"] = content,
                        ["isError"] = output["error"] is not null,
                        ["structuredContent"] = output,
                    });
                }
                catch (Exception ex)
                {
                    // 工具异常按 MCP 语义包成 isError 结果，而不是 JSON-RPC 错误。
                    return Result(id, new JsonObject
                    {
                        ["content"] = new JsonArray
                        {
                            (JsonNode)new JsonObject { ["type"] = "text", ["text"] = ex.Message },
                        },
                        ["isError"] = true,
                    });
                }
            }

            case "resources/list":
                return Result(id, new JsonObject { ["resources"] = new JsonArray() });

            case "prompts/list":
                return Result(id, new JsonObject { ["prompts"] = new JsonArray() });

            default:
                return Error(id, -32601, "method not found: " + method);
        }
    }

    /// <summary>五个端点的工具清单（名字与 ChatACP 的四个 MCP server 对齐，另加 todo 自动驾驶）。</summary>
    public static JsonArray ToolDefinitions(string serverName) => serverName switch
    {
        "chatacp-tools" => Defs(
            ("view_image", "读取本地图片或 PDF（raw 回像素；ocr 本地取字；llm 走视觉端点）。", Schema(
                ("path", "string", "图片 / PDF 绝对或工作区相对路径", true),
                ("mode", "string", "raw（默认，回像素）| ocr（本地 OCR，PDF 逐页）| llm（视觉端点）", false),
                ("lang", "string", "OCR 语言：ch（默认）| en", false),
                ("prompt", "string", "llm 模式的提问（缺省：描述图片并逐字给出文字）", false),
                ("maxEdge", "number", "raw 模式缩放长边（默认 2000）", false))),
            ("browser", "启动浏览器并通过 CDP 做导航/截图/取文本。", Schema(
                ("action", "string", "launch | navigate | screenshot | text | close", true),
                ("url", "string", "navigate 的目标地址", false),
                ("path", "string", "screenshot 的输出文件", false))),
            ("change_snapshot", "Keep/Undo 变更台账：查看待审改动，或显式保留/撤销。", Schema(
                ("action", "string", "list（默认）| keep | undo", false),
                ("path", "string", "目标文件（缺省且 all=false 时不做任何改动）", false),
                ("all", "boolean", "true = 对全部待审改动生效", false))),
            ("search", "用 DeepSeek Search API 搜公网并取结构化结果（title / url / snippet / summary，可选正文）。当前事实、新闻、文档、发布信息用 search；仓库内代码用 memory_search 或终端 grep。", Schema(
                ("query", "string", "检索词，1–128 字符；支持 site: / -site: / -word / \"phrase\" / lang:zh,en / after: / before:", true),
                ("count", "number", "返回条数 1–50（默认 10）", false),
                ("needContent", "boolean", "为每条结果返回页面正文（默认 false）", false),
                ("oriQuestion", "string", "用户原始问题（1–128 字符），帮助引擎理解意图", false),
                ("localization", "string", "偏好本地化结果的 IP；留空 = 不指定", false))),
            ("memory_search", "记忆目录 .vscode/.wci/memory 的字面子串检索：返回每次出现的 {file,line,column,text}；不是语义搜索，也不是正则。", Schema(
                ("query", "string", "要查找的字面文本（1–256，默认不区分大小写）", true),
                ("caseSensitive", "boolean", "区分大小写（默认 false）", false),
                ("limit", "number", "最多返回条数 1–200（默认 50）", false),
                ("cwd", "string", "工作区目录；缺省 = 当前会话工作区", false))),
            ("session_export", "把调用方自己的会话导出成 Markdown，写到 <工作区>/sessions-export/session-export-<时间戳>.md。", Schema(
                ("includeThoughts", "boolean", "包含思考过程（默认 true）", false),
                ("workerId", "string", "worker 身份可指定导出哪只 worker 的焦点会话", false),
                ("cwd", "string", "工作区目录；缺省 = 当前会话工作区", false))),
            ("terminal_snapshot", "读取用户终端页签的文本快照（视口 + 可选滚动缓冲），用于查看用户在终端里的输入与输出。", Schema(
                ("tabId", "string", "终端页签 id；缺省 = 当前活动页签", false),
                ("maxLines", "number", "最多返回行数 1–2000（默认 200）", false),
                ("includeScrollback", "boolean", "包含滚动缓冲（默认 true）", false))),
            ("terminal_history", "读取用户终端的结构化命令历史（OSC 133，需 shell 集成）。", Schema(
                ("tabId", "string", "终端页签 id；缺省 = 当前活动页签", false),
                ("maxCommands", "number", "最多条数 1–200（默认 50）", false))),
            ("terminal_selection", "读取用户终端里当前选中的文本。", Schema(
                ("tabId", "string", "终端页签 id；缺省 = 当前活动页签", false))),
            ("terminal_last_command", "读取用户终端最近一条命令及其输出与退出码（需 shell 集成）。", Schema(
                ("tabId", "string", "终端页签 id；缺省 = 当前活动页签", false))),
            ("terminal_cwd", "读取用户终端页签的当前工作目录与运行状态。", Schema(
                ("tabId", "string", "终端页签 id；缺省 = 当前活动页签", false)))),

        "chatacp-context" => Defs(
            ("host_context", "应用内上下文快照（当前工作区 / 文件 / 问题 / 会话状态）。", Schema(
                ("action", "string", "snapshot（默认）", false),
                ("cwd", "string", "工作区目录；缺省 = 当前会话工作区", false))),
            ("ask_user", "向用户发起结构化提问并等待回答。", Schema(
                ("questions", "array",
                 "题目数组 [{key, question, type: select|multiselect|text|number|boolean, options[{value,label,description}], required, default}]",
                 true)))),

        "chatacp-wci" => Defs(
            ("wci_search", "工作区索引检索：discover（找候选文件）/ outline（列可提取作用域）/ symbols（符号命中）/ keywords（文件词频）/ stats（索引统计）/ flush（增量重扫并落盘）/ seedIndex（强制读落盘缓存）/ clearCache（删缓存，下次查询重建）。", Schema(
                ("mode", "string", "discover（默认）| outline | symbols | keywords | stats | flush | seedIndex | clearCache", true),
                ("query", "string", "discover / symbols 的关键词", false),
                ("queries", "array", "discover 批量关键词（≤12）", false),
                ("path", "string", "outline / keywords 的文件", false),
                ("paths", "array", "outline 的批量文件", false),
                ("maxPerFile", "number", "outline 每文件段数（默认 40）", false),
                ("limit", "number", "条数上限", false))),
            ("wci_extract", "按 segmentId 提取完整作用域（活盘哈希校验）；summarize=true 时附摘要（wci.llm 直连 HTTP）。", Schema(
                ("segmentId", "string", "outline 返回的 id", false),
                ("segmentIds", "array", "批量 id（≤12）", false),
                ("maxChars", "number", "单条上限（默认 12000）", false),
                ("summarize", "boolean", "为提取的作用域生成摘要（需 wci.llm 配置）", false))),
            ("wci_related", "邻居推荐：静态 import/using 通道 + 历史共读图（cooccurrence）。", Schema(
                ("path", "string", "种子文件", false),
                ("paths", "array", "批量种子", false),
                ("depth", "number", "跳数（默认 1，最大 3）", false),
                ("limit", "number", "条数上限（默认 20）", false)))),

        "chatacp-workers" => Defs(
            ("workers", "worker 池：list / send / wait / sessions / stop / set_model / run_workflow。", Schema(
                ("action", "string", "list | send | wait | sessions | stop | set_model | run_workflow", true),
                ("id", "string", "worker id（send/wait/stop/set_model）", false),
                ("prompt", "string", "send 的提示文本", false),
                ("model", "string", "set_model 的模型 id", false),
                ("duty", "string", "send 时的角色：designer | developer | reviewer", false),
                ("workflow", "string", "run_workflow 的脚本路径、preset 或 workflowId", false),
                ("input", "string", "run_workflow 的 input", false),
                ("wait", "boolean", "run_workflow：等终态（默认 false，按下即返回运行态）", false),
                ("notifyPrimaryOnComplete", "boolean", "run_workflow 完成时通知 primary", false),
                ("timeoutMs", "number", "wait / run_workflow 的超时", false)))),

        "chatacp-todo" => Defs(
            ("todo_list", "本工作区 TODO 队列摘要（按状态 / 顺序分页）。只读。", Schema(
                ("status", "string", "pending | running | paused | done | blocked | failed | cancelled", false),
                ("limit", "number", "条数上限 1–100（默认 20）", false),
                ("offset", "number", "跳过条数（默认 0）", false))),
            ("todo_get", "读单项详情：原文 / 验收条件 / 机器检查项 / 证据 / 交接 / 最近事件。只读。", Schema(
                ("id", "string", "TODO id（todo-xxxxxxxx）", true))),
            ("todo_note", "追加一条进展 / 决策（写事件），可附带 addAsTodo 建议新条目。仅当前进行中的项。", Schema(
                ("id", "string", "TODO id", true),
                ("text", "string", "进展或决策正文", true),
                ("addAsTodo", "boolean", "另建一条 agent 建议条目（人可在面板里删除）", false))),
            ("todo_complete", "自报完成；宿主会真的执行检查项 / 复核证据，未通过不计完成。仅当前进行中的项。", Schema(
                ("id", "string", "TODO id", true),
                ("summary", "string", "一句话总结", false),
                ("handoff", "string", "交给下一项的交接说明", false),
                ("evidence", "array",
                 "[{kind: file|command|grep|note, path?, contains?, minBytes?, command?, expectExit?, pattern?, paths?, text?}]",
                 true))),
            ("todo_block", "自报阻塞：写清卡在哪、需要人做什么。仅当前进行中的项。", Schema(
                ("id", "string", "TODO id", true),
                ("reason", "string", "阻塞原因", true),
                ("need", "string", "需要人做什么", false))),
            ("todo_append_check", "建议一条机器可核对的检查项（只会让完成更难）。仅当前进行中的项。", Schema(
                ("id", "string", "TODO id", true),
                ("check", "object", "{kind: command|fileContains, command?, expectExit?, path?, pattern?, expect?}", true)))),

        _ => new JsonArray(),
    };

    private static JsonArray Defs(params (string Name, string Description, JsonObject Schema)[] items)
    {
        var array = new JsonArray();
        foreach (var (name, description, schema) in items)
        {
            array.AddNode((JsonNode)new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = schema,
            });
        }
        return array;
    }

    private static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] props)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, type, description, isRequired) in props)
        {
            var prop = new JsonObject { ["description"] = description };
            switch (type)
            {
                case "array":
                    prop["type"] = "array";
                    prop["items"] = new JsonObject { ["type"] = "object" };
                    break;
                case "number":
                    prop["type"] = "number";
                    break;
                case "boolean":
                    prop["type"] = "boolean";
                    break;
                default:
                    prop["type"] = "string";
                    break;
            }
            properties[name] = prop;
            if (isRequired) required.AddValue(name);
        }
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
        };
        if (required.Count > 0) schema["required"] = required;
        return schema;
    }

    /// <summary>把输出里的 data URI 拆成 MCP <c>image</c> 内容块（mimeType + 纯 base64）。</summary>
    private static JsonObject? ImageBlockOf(JsonObject output)
    {
        if (Json.StrOf(output, "dataUri") is not { Length: > 7 } uri) return null;
        if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
        var comma = uri.IndexOf(',');
        if (comma <= 5 || comma == uri.Length - 1) return null;
        var mime = uri[5..comma].Split(';')[0];
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
        return new JsonObject
        {
            ["type"] = "image",
            ["data"] = uri[(comma + 1)..],
            ["mimeType"] = mime,
        };
    }

    private static JsonObject Result(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private static bool WantsSse(string accept) =>
        accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) &&
        !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
