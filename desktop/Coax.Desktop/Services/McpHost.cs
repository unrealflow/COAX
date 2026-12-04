using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// MCP 宿主（plan §4.6）：自实现 Streamable HTTP，四个端点
/// <c>/mcp/tools</c>、<c>/mcp/context</c>、<c>/mcp/wci</c>、<c>/mcp/workers</c>。
///
/// 协议面：JSON-RPC 2.0 单发与批量；方法 <c>initialize</c>、<c>notifications/initialized</c>、
/// <c>ping</c>、<c>tools/list</c>、<c>tools/call</c>。应答按 <c>Accept</c> 选择
/// <c>application/json</c> 或 <c>text/event-stream</c>（SSE 单事件），并在响应头回 <c>Mcp-Session-Id</c>。
/// 鉴权沿用宿主工具桥的 Bearer token（session/new 的 mcpServers.headers 携带）。
/// </summary>
public sealed class McpHost : IAsyncDisposable
{
    public const string ProtocolVersion = "2025-06-18";

    private readonly string _token;
    private readonly string _cwd;
    private readonly Func<string, JsonObject, CancellationToken, Task<JsonObject>> _tools;
    private readonly Func<string, JsonObject, CancellationToken, Task<JsonObject>> _context;
    private readonly Func<string, JsonObject, CancellationToken, Task<JsonObject>> _wci;
    private readonly Func<string, JsonObject, CancellationToken, Task<JsonObject>> _workers;
    private readonly Action<string>? _log;
    private CancellationTokenSource _cts = new();
    private HttpListener? _listener;
    private Task? _loop;
    private bool _exitHooked;

    public McpHost(
        string cwd,
        string token,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> tools,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> context,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> wci,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> workers,
        Action<string>? log = null)
    {
        _cwd = cwd;
        _token = token;
        _tools = tools;
        _context = context;
        _wci = wci;
        _workers = workers;
        _log = log;
    }

    public string Url { get; private set; } = "";

    /// <summary>tools/list 的可用性过滤（服务名, 工具名）=&gt; 是否广告；null = 全量。</summary>
    public Func<string, string, bool>? ToolFilter { get; set; }

    public bool Running => _listener?.IsListening == true;

    public IReadOnlyList<string> Endpoints { get; } = ["/mcp/tools", "/mcp/context", "/mcp/wci", "/mcp/workers"];

    /// <summary>端点清单（url / token / pid / endpoints），供外部探针与 CLI 发现本次进程的 MCP 服务。</summary>
    public static string ManifestPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp", "mcp.coax.json");

    public void Start()
    {
        if (Running) return;
        // 关掉最后一个 agent 会停监听；再次起 agent 时换一个新的取消源，循环才能重新跑。
        if (_cts.IsCancellationRequested)
        {
            _cts.Dispose();
            _cts = new CancellationTokenSource();
        }
        var port = FreePort();
        Url = $"http://127.0.0.1:{port}";
        _listener = new HttpListener();
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        WriteManifest();
        _log?.Invoke($"MCP 宿主 {Url}{string.Join("|", Endpoints)} 就绪");
        if (_exitHooked) return;
        _exitHooked = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { _listener?.Stop(); } catch (Exception) { /* 退出期竞态 */ }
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

    /// <summary>构造 session/new 的 mcpServers 数组（type=http + Bearer 头）。</summary>
    /// <param name="names">
    /// 只下发这些端点（顺序不变）；null = 全量。调用方按「该 agent 真会用」过滤：
    /// 关掉的 WCI 索引、关掉或不可派的 worker 池不再挂空端点，少几项 agent 侧 initialize 探活。
    /// </param>
    public IReadOnlyList<JsonObject> BuildMcpServers(IReadOnlyCollection<string>? names = null)
    {
        var list = new List<JsonObject>();
        for (var i = 0; i < Endpoints.Count; i++)
        {
            var name = i switch
            {
                0 => "chatacp-tools",
                1 => "chatacp-context",
                2 => "chatacp-wci",
                _ => "chatacp-workers",
            };
            if (names is not null && !names.Contains(name, StringComparer.Ordinal)) continue;
            list.Add(new JsonObject
            {
                ["type"] = "http",
                ["name"] = name,
                ["url"] = Url + Endpoints[i],
                ["headers"] = new JsonArray
                {
                    (JsonNode)new JsonObject { ["name"] = "Authorization", ["value"] = "Bearer " + _token },
                },
            });
        }
        return list;
    }

    public async Task StopAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _listener?.Stop(); } catch (Exception) { /* 已停止 */ }
        // http.sys 的前缀注册随 Close() 释放：只 Stop 会留下一个「能连上但不响应」的端口。
        try { _listener?.Close(); } catch (Exception) { /* 已释放 */ }
        _listener = null;
        RemoveManifestIfOurs();
        if (_loop is not null) await Task.WhenAny(_loop, Task.Delay(800)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    // ─────────────────────────── HTTP 循环 ───────────────────────────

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
                catch (Exception ex) { await ReplyJsonAsync(ctx, 500, Error(null, -32603, ex.Message)).ConfigureAwait(false); }
            }, CancellationToken.None);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
        if (path.Length == 0) path = "/";

        if (path is "/health" or "/")
        {
            await ReplyJsonAsync(ctx, 200, new JsonObject
            {
                ["ok"] = true,
                ["protocolVersion"] = ProtocolVersion,
                ["endpoints"] = new JsonArray([.. Endpoints.Select(e => (JsonNode?)e)]),
            }).ConfigureAwait(false);
            return;
        }

        var index = Endpoints.ToList().FindIndex(e => string.Equals(e, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            await ReplyJsonAsync(ctx, 404, new JsonObject { ["error"] = "unknown mcp endpoint: " + path }).ConfigureAwait(false);
            return;
        }

        if (!Authorized(ctx.Request))
        {
            await ReplyJsonAsync(ctx, 401, new JsonObject { ["error"] = "unauthorized" }).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        var payload = JsonNode.Parse(body);
        var handler = index switch { 0 => _tools, 1 => _context, 2 => _wci, _ => _workers };
        var serverName = new[] { "chatacp-tools", "chatacp-context", "chatacp-wci", "chatacp-workers" }[index];

        JsonNode? response = payload is JsonArray batch
            ? await HandleBatchAsync(batch, serverName, handler, ct).ConfigureAwait(false)
            : await HandleSingleAsync(payload as JsonObject, serverName, handler, ct).ConfigureAwait(false);

        // 通知单独发送（无 id）→ 202 无体，符合 Streamable HTTP 语义。
        if (response is null)
        {
            ctx.Response.StatusCode = 202;
            ctx.Response.Headers["Mcp-Session-Id"] = SessionId();
            ctx.Response.Close();
            return;
        }

        if (WantsSse(ctx.Request))
            await ReplySseAsync(ctx, response).ConfigureAwait(false);
        else
            await ReplyJsonAsync(ctx, 200, response).ConfigureAwait(false);
    }

    private async Task<JsonObject?> HandleSingleAsync(
        JsonObject? message, string serverName,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> handler, CancellationToken ct)
    {
        if (message is null) return Error(null, -32700, "parse error");
        return await DispatchAsync(message, serverName, handler, ct).ConfigureAwait(false);
    }

    private async Task<JsonArray> HandleBatchAsync(
        JsonArray batch, string serverName,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> handler, CancellationToken ct)
    {
        var results = new JsonArray();
        foreach (var item in batch)
        {
            if (item is not JsonObject message) continue;
            var r = await DispatchAsync(message, serverName, handler, ct).ConfigureAwait(false);
            if (r is not null) results.AddNode(r);
        }
        return results;
    }

    private async Task<JsonObject?> DispatchAsync(
        JsonObject message, string serverName,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> handler, CancellationToken ct)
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
                    var output = await handler(name, arguments, ct).ConfigureAwait(false);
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

    /// <summary>四个端点的工具清单（名字与 ChatACP 的四个 MCP server 对齐）。</summary>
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
            ("search", "用 DeepSeek Search API 搜公网并取结构化结果（title / url / snippet / summary，可选正文）。当前事实、新闻、文档、发布信息用 search；仓库内代码用 wci_search。", Schema(
                ("query", "string", "检索词，1–128 字符；支持 site: / -site: / -word / \"phrase\" / lang:zh,en / after: / before:", true),
                ("count", "number", "返回条数 1–50（默认 10）", false),
                ("needContent", "boolean", "为每条结果返回页面正文（默认 false）", false),
                ("oriQuestion", "string", "用户原始问题（1–128 字符），帮助引擎理解意图", false),
                ("localization", "string", "偏好本地化结果的 IP；留空 = 不指定", false))),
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
            ("host_context", "应用内上下文快照 / 记忆检索 / 记忆检查点。", Schema(
                ("action", "string", "snapshot（默认）| memory_search | memory_checkpoint", false),
                ("query", "string", "memory_search 的关键词", false),
                ("queries", "array", "memory_search 批量关键词（≤12）", false),
                ("summary", "string", "memory_checkpoint 的摘要", false),
                ("checkpoints", "array", "批量检查点 [{summary, next[], blocked[]}]", false),
                ("limit", "number", "memory_search 返回条数（默认 5）", false))),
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

        _ => Defs(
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

    private bool Authorized(HttpListenerRequest request)
    {
        var header = request.Headers["Authorization"];
        if (string.IsNullOrEmpty(header)) return false;
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               TokenGuard.Matches(header[prefix.Length..].Trim(), _token);
    }

    private static bool WantsSse(HttpListenerRequest request)
    {
        var accept = request.Headers["Accept"] ?? "";
        return accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) &&
               !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static string SessionId() => "coax-" + Environment.ProcessId;

    private static async Task ReplyJsonAsync(HttpListenerContext ctx, int status, JsonNode payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["Mcp-Session-Id"] = SessionId();
        ctx.Response.ContentLength64 = bytes.Length;
        try
        {
            await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception) { /* 客户端断开 */ }
        finally { ctx.Response.Close(); }
    }

    private static async Task ReplySseAsync(HttpListenerContext ctx, JsonNode payload)
    {
        var text = "event: message\ndata: " + payload.ToJsonString() + "\n\n";
        var bytes = Encoding.UTF8.GetBytes(text);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        ctx.Response.Headers["Mcp-Session-Id"] = SessionId();
        try
        {
            await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception) { /* 客户端断开 */ }
        finally { ctx.Response.Close(); }
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
