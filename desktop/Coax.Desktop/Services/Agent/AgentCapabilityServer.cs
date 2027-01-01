using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Coax.Desktop.Services.Agent;

/// <summary>
/// Agent 的通用能力通道：本机 loopback 上的 MCP 服务端（JSON-RPC 2.0 + Bearer，协议 <c>2025-06-18</c>）。
/// <para>
/// 工具清单由两处驱动：命令注册表（<see cref="CoaxCommandRegistry.Describe"/>）与通用工具面
/// （文件 / 检索 / 记忆 / 搜索）。新增一项能力只要在提供方注册一次，<c>tools/list</c> 自动带上，
/// 桌面不需要为它写工具包装，也不需要改会话循环。
/// </para>
/// <para>
/// 审批语义不变：命令一律经 <see cref="CoaxCommandRegistry.ExecuteAsync"/>，需要授权的调用在 Super
/// 会话流弹卡并挂起等待用户决定，拒绝返回 <c>PERMISSION_DENIED</c>，自动继续轮不弹卡。
/// </para>
/// </summary>
public sealed class AgentCapabilityServer : IAsyncDisposable
{
    /// <summary>与 MCP 桥同一协议版本：客户端按 Streamable HTTP 语义协商，这里只回 JSON。</summary>
    public const string ProtocolVersion = "2025-06-18";

    /// <summary>端点路径：与 MCP 桥的四个端点并列，便于同一套客户端发现。</summary>
    public const string Path = "/mcp/agent";

    private static readonly JsonSerializerOptions Wire = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly CoaxCommandRegistry _registry;
    private readonly AgentTools _tools;
    private readonly Action<string>? _log;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    private AgentCapabilityServer(CoaxCommandRegistry registry, AgentTools tools, Action<string>? log,
        TcpListener listener, string url, string token)
    {
        _registry = registry;
        _tools = tools;
        _log = log;
        _listener = listener;
        Url = url;
        Token = token;
    }

    /// <summary>能力通道地址（带路径）：子进程按 URL + Bearer 直接调用。</summary>
    public string Url { get; }

    /// <summary>每次启动重新生成的 Bearer token：只经 stdin 交给本窗口拉起的子进程。</summary>
    public string Token { get; }

    public static AgentCapabilityServer Start(CoaxCommandRegistry registry, AgentTools tools,
        Action<string>? log = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var server = new AgentCapabilityServer(registry, tools, log,
            listener, $"http://127.0.0.1:{port}{Path}", token);
        server._loop = Task.Run(() => server.AcceptLoopAsync(server._cts.Token));
        log?.Invoke($"Coordinator 能力通道已启动：{server.Url} tools={server.BuildTools().Count}");
        return server;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var (method, path, headers, body) = await ReadRequestAsync(stream, ct).ConfigureAwait(false);
                var (status, payload) = await HandleAsync(method, path, headers, body, ct).ConfigureAwait(false);
                var bytes = Encoding.UTF8.GetBytes(payload ?? "");
                var head = new StringBuilder()
                    .Append("HTTP/1.1 ").Append(status).Append(' ').Append(status == 200 ? "OK" : "Error").Append("\r\n")
                    .Append("Content-Type: application/json\r\n")
                    .Append("Content-Length: ").Append(bytes.Length).Append("\r\n")
                    .Append("Connection: close\r\n\r\n").ToString();
                var headBytes = Encoding.ASCII.GetBytes(head);
                await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
                if (bytes.Length > 0) await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
                // 客户端提前断开：不影响后续请求。
            }
        }
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, string Body)>
        ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read <= 0) break;
            buffer.Write(chunk, 0, read);
            headerEnd = IndexOfHeaderEnd(buffer.GetBuffer(), (int)buffer.Length);
        }
        var raw = buffer.ToArray();
        var text = Encoding.UTF8.GetString(raw, 0, headerEnd < 0 ? raw.Length : headerEnd);
        var lines = text.Split("\r\n");
        var requestLine = lines.Length > 0 ? lines[0].Split(' ') : [];
        var method = requestLine.Length > 0 ? requestLine[0] : "POST";
        var path = requestLine.Length > 1 ? requestLine[1] : "";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }
        var length = headers.TryGetValue("Content-Length", out var rawLength) &&
                     int.TryParse(rawLength, out var parsed) ? parsed : 0;
        var bodyStart = headerEnd < 0 ? raw.Length : headerEnd + 4;
        var available = raw.Length - bodyStart;
        var body = new MemoryStream();
        if (available > 0) body.Write(raw, bodyStart, Math.Min(available, length));
        while (body.Length < length)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read <= 0) break;
            body.Write(chunk, 0, read);
        }
        return (method, path, headers, Encoding.UTF8.GetString(body.ToArray()));
    }

    private static int IndexOfHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 3; i < length; i++)
        {
            if (buffer[i] == (byte)'\n' && buffer[i - 1] == (byte)'\r' &&
                buffer[i - 2] == (byte)'\n' && buffer[i - 3] == (byte)'\r')
                return i - 3;
        }
        return -1;
    }

    /// <summary>探针入口：不走网络，直接验证请求分发与应答形态。</summary>
    internal Task<(int Status, string? Body)> HandleForProbeAsync(string token, string body) =>
        HandleAsync("POST", Path, new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer " + token,
        }, body, CancellationToken.None);

    private async Task<(int Status, string? Payload)> HandleAsync(string method, string path,
        Dictionary<string, string> headers, string body, CancellationToken ct)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return (405, new JsonObject { ["error"] = "method not allowed" }.ToJsonString());
        if (!string.Equals(path.Split('?')[0], Path, StringComparison.OrdinalIgnoreCase))
            return (404, new JsonObject { ["error"] = "unknown mcp endpoint: " + path }.ToJsonString());
        if (!Authorized(headers)) return (401, new JsonObject { ["error"] = "unauthorized" }.ToJsonString());

        JsonNode? payload;
        try { payload = JsonNode.Parse(body); }
        catch (JsonException) { return (200, Error(null, -32700, "parse error").ToJsonString()); }
        if (payload is JsonArray batch)
        {
            var results = new JsonArray();
            foreach (var item in batch)
            {
                if (item is not JsonObject message) continue;
                if (await DispatchAsync(message, ct).ConfigureAwait(false) is { } reply) results.Add((JsonNode)reply.DeepClone());
            }
            return (200, results.ToJsonString(Wire));
        }
        var response = await DispatchAsync(payload as JsonObject ?? [], ct).ConfigureAwait(false);
        return response is null ? (202, null) : (200, response.ToJsonString(Wire));
    }

    private bool Authorized(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Authorization", out var raw)) return false;
        const string prefix = "Bearer ";
        if (!raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var provided = Encoding.UTF8.GetBytes(raw[prefix.Length..].Trim());
        var expected = Encoding.UTF8.GetBytes(Token);
        return provided.Length == expected.Length && CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    private async Task<JsonObject?> DispatchAsync(JsonObject message, CancellationToken ct)
    {
        var method = (string?)message["method"] ?? "";
        var id = message["id"]?.DeepClone();
        var parms = message["params"] as JsonObject ?? [];
        switch (method)
        {
            case "initialize":
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = (string?)parms["protocolVersion"] is { Length: > 0 } requested
                        ? requested
                        : ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
                    ["serverInfo"] = new JsonObject { ["name"] = "coax-agent", ["version"] = "coax-1.0.0" },
                    ["instructions"] = "Coax 桌面能力通道：工具清单来自命令注册表与通用工具面。",
                });
            case "notifications/initialized":
            case "notifications/cancelled":
                return null;
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
            {
                var tools = new JsonArray();
                foreach (var tool in BuildTools())
                {
                    tools.Add((JsonNode)new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["inputSchema"] = tool.Schema.DeepClone(),
                    });
                }
                return Result(id, new JsonObject { ["tools"] = tools });
            }
            case "tools/call":
            {
                var name = (string?)parms["name"] ?? "";
                var arguments = parms["arguments"] as JsonObject ?? [];
                var entry = BuildTools().FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));
                if (entry is null)
                    return ToolResult(id, new JsonObject { ["ok"] = false, ["error"] = "UNKNOWN_TOOL",
                        ["message"] = "没有这个工具：" + name }, isError: true);
                try
                {
                    var output = await entry.Handler(arguments, ct).ConfigureAwait(false);
                    return ToolResult(id, output, isError: output["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var flag) && !flag);
                }
                catch (Exception ex)
                {
                    return ToolResult(id, new JsonObject
                    {
                        ["ok"] = false,
                        ["error"] = ex.GetType().Name,
                        ["message"] = ex.Message,
                    }, isError: true);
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

    private static JsonObject ToolResult(JsonNode? id, JsonObject output, bool isError)
    {
        var content = new JsonArray
        {
            (JsonNode)new JsonObject { ["type"] = "text", ["text"] = output.ToJsonString(Wire) },
        };
        if (output["dataUri"] is JsonValue uriValue && uriValue.TryGetValue<string>(out var uri) &&
            uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = uri.IndexOf(',');
            if (comma > 5)
            {
                var mime = uri[5..comma].Split(';')[0];
                content.Add((JsonNode)new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = uri[(comma + 1)..],
                    ["mimeType"] = mime,
                });
            }
        }
        return Result(id, new JsonObject
        {
            ["content"] = content,
            ["isError"] = isError,
            ["structuredContent"] = output.DeepClone(),
        });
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

    // ───────────────────────────── 工具清单 ─────────────────────────────

    internal sealed record ToolEntry(string Name, string Description, JsonObject Schema,
        Func<JsonObject, CancellationToken, Task<JsonObject>> Handler);

    /// <summary>
    /// 工具清单：命令别名（13 条与历史工具名一致）+ 命令面（coax_do / coax_capabilities）+
    /// 通用工具面（文件 / 检索 / 记忆 / 搜索）。每次 <c>tools/list</c> 重新取，注册表新增命令即刻可见。
    /// </summary>
    internal List<ToolEntry> BuildTools()
    {
        var tools = new List<ToolEntry>();

        // 历史工具名 → 命令名：参数一一对应，别名只是名字，语义仍由注册表唯一实现。
        foreach (var (alias, command, description) in Aliases)
        {
            var descriptor = _registry.Describe().FirstOrDefault(d => d.Name == command);
            if (descriptor is null) continue;
            tools.Add(new ToolEntry(alias, description ?? descriptor.Description, SchemaOf(descriptor),
                (args, ct) => ExecAsync(command, args, ct)));
        }

        tools.Add(new ToolEntry("coax_capabilities", "列出已登记的 Coax 命令与参数摘要。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["domain"] = new JsonObject { ["type"] = "string", ["description"] = "只列某个域（可省略）" },
                },
            },
            async (args, ct) => await CapabilitiesAsync(args, ct).ConfigureAwait(false)));

        var names = new JsonArray([.. _registry.Describe().Select(d => (JsonNode?)JsonValue.Create(d.Name))]);
        tools.Add(new ToolEntry("coax_do",
            "执行一条已登记的 Coax 命令，返回 {ok,data?,error?,permission?}。" +
            "入口审批只给立即生效的高风险动作（删除 / 外部发送 / 立即执行脚本）：会话流弹出授权卡并挂起等用户决定；" +
            "批准后本次调用继续执行并返回结果；拒绝返回 PERMISSION_DENIED（不要重试、不要换写法绕过）；" +
            "超时 PERMISSION_TIMEOUT；回合被停止 PERMISSION_CANCELLED。" +
            "TODO 创建 / 编辑等文档级写入不弹卡；延后执行代码（TODO 完成验证的命令检查、命令类作业 run/enable）" +
            "在真正执行时走执行点授权（reason=execution_gate）。自动继续轮不弹卡，返回 PERMISSION_REQUIRED_AUTO 并附可行动 message。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "命令名（见 enum / coax_capabilities）",
                        ["enum"] = names,
                    },
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "命令参数对象；未登记参数会被拒绝",
                    },
                },
                ["required"] = new JsonArray { (JsonNode)JsonValue.Create("name")! },
            },
            async (args, ct) =>
            {
                var command = (string?)args["name"];
                if (string.IsNullOrWhiteSpace(command))
                    return Fail("ARG_REQUIRED", "name 不能为空");
                return await ExecAsync(command!, args["parameters"] as JsonObject ?? [], ct).ConfigureAwait(false);
            }));

        tools.AddRange(BuildFileTools());
        return tools;
    }

    /// <summary>命令别名：名字与历史工具面一致（提示词与 AGENT.md 的引用保持不变），参数留给注册表校验。</summary>
    private static readonly (string Alias, string Command, string? Description)[] Aliases =
    [
        ("list_workspaces", "workspace.list", null),
        ("list_recent_sessions", "session.list", null),
        ("list_todos", "todo.list",
            "列出 TODO 元数据；status=needs-you 表示 Blocked|Failed，status=review 表示待 Coordinator 验证。"),
        ("todo_get", "todo.get", null),
        ("list_automations", "automation.list",
            "只读列出自动作业（id/name/cron/trigger/workspace/enabled/lastRun/nextRun），不返回 prompt/task/script 正文。"),
        ("automation_get", "automation.get",
            "读取一条作业的完整字段（prompt / task / script / input / precheck / channels / action 等）。"),
        ("automation_logs", "automation.logs", "读取作业最近的跳过 / 失败原因与最近一次执行日志尾部。"),
        ("config_read", "config.read",
            "读取宿主配置：target=cron.json / coax-channels.jsonc / mail / mail-rules（白名单）。凭据与 webhook 已脱敏。"),
        ("create_session", "session.create",
            "在目标工作区新建会话并立刻发送首条 task（真实用户回合）。task 必须由你整理成可执行任务说明" +
            "（目标 / 范围 / 验收 / 约束），可以引用用户原文但不得只做转发；与用户最新消息完全相同会被拒绝。" +
            "传 todoId 时先认领该 TODO（仅 Pending / Paused）并由本会话执行，完成后在会话内调 todo_complete " +
            "提交完成申请（由你验证后才算 Done）；不传则是普通派发。"),
        ("send_message", "session.send", "向已打开的会话追加一条用户消息并发送。"),
        ("stop_turn", "session.stop", "停止会话正在进行的回合（等价 Chat 停止按钮）。"),
        ("create_todo", "todo.create",
            "新建一条工作区 TODO（origin=agent，默认 Pending，order 追加末尾）。title 与 body 至少一项；" +
            "title / body / acceptance 必须保留用户要求的完整交付与范围，不得改写成最小切片、MVP 或分期缩水版。" +
            "checksJson 是 JSON 数组，元素 {kind:\"command\",command,expectExit?} 或 " +
            "{kind:\"fileContains\",path,pattern,expect?:\"present\"|\"absent\"}。"),
        ("create_automation", "automation.create",
            "新建自动化作业（默认 enabled=true、channels=[] 即不推送；传 \"*\" / \"@all\" 表示全部启用渠道）。" +
            "scheduleKind=cron 时 cron 必填（5 段 cron，如 \"0 9 * * *\"）；scheduleKind=turn 表示主回合后触发。" +
            "workspace 可传 \"@super\"（Coordinator 回合，仅 cron）或 \"@all\"（所有工作区的主回合，仅 turn）；" +
            "channels 指定飞书渠道名；action=jobToggle 时创建「启停主作业」作业。"),
    ];

    /// <summary>命令参数 → JSON Schema：类型来自登记表的 kind（显式登记，禁止反射推断）。</summary>
    private static JsonObject SchemaOf(CoaxCommandDescriptor descriptor)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var param in descriptor.Params)
        {
            var property = new JsonObject { ["description"] = param.Description };
            switch (param.Kind)
            {
                case "int" or "number":
                    property["type"] = "number";
                    break;
                case "bool" or "boolean":
                    property["type"] = "boolean";
                    break;
                case "array":
                    property["type"] = "array";
                    property["items"] = new JsonObject { ["type"] = "object" };
                    break;
                case "object":
                    property["type"] = "object";
                    break;
                default:
                    property["type"] = "string";
                    break;
            }
            properties[param.Name] = property;
            if (param.Required) required.Add((JsonNode)JsonValue.Create(param.Name)!);
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Count > 0) schema["required"] = required;
        return schema;
    }

    private async Task<JsonObject> ExecAsync(string name, JsonObject? args, CancellationToken ct)
    {
        var result = await _registry.ExecuteAsync(name, args, approved: false, ct, autoContinue: _tools.AutoTurn)
            .ConfigureAwait(false);
        return result.ToJson();
    }

    private async Task<JsonObject> CapabilitiesAsync(JsonObject args, CancellationToken ct)
    {
        var domain = (string?)args["domain"];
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
                ["requiresApproval"] = CommandApprovalPolicy.RequiresEntryCard(descriptor),
                ["approvalAtExecution"] = CommandApprovalPolicy.MayRequireExecutionApproval(descriptor.Name),
                ["destructive"] = descriptor.Destructive,
                ["params"] = paramArray,
            });
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["data"] = new JsonObject
            {
                ["commands"] = array,
                ["search"] = _tools.SearchAvailable ? "available" : "unavailable",
            },
        };
    }

    /// <summary>
    /// 通用工具面：文件 / 检索 / 记忆 / 搜索。schema 与实现对得上，新增一项这类能力只需在这里加一条声明
    /// （能力实现仍在 <see cref="AgentTools"/> 里），会话循环与子进程不改。
    /// </summary>
    private List<ToolEntry> BuildFileTools()
    {
        static JsonObject Obj(params (string Name, JsonObject Schema)[] properties)
        {
            var props = new JsonObject();
            foreach (var (name, schema) in properties) props[name] = schema;
            return new JsonObject { ["type"] = "object", ["properties"] = props };
        }

        static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };
        static JsonObject Num(string description) => new() { ["type"] = "number", ["description"] = description };
        static JsonObject Flag(string description) => new() { ["type"] = "boolean", ["description"] = description };
        static JsonObject EditArray() => new()
        {
            ["type"] = "array",
            ["description"] = "多条替换（[{old_string, new_string, replace_all?}]）；与 old_string/new_string 二选一。",
            ["items"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["old_string"] = Str("要替换的原文"),
                    ["new_string"] = Str("替换后的文本"),
                    ["replace_all"] = Flag("是否替换全部命中（默认 false，要求唯一命中）"),
                },
                ["required"] = new JsonArray
                {
                    (JsonNode)JsonValue.Create("old_string")!, (JsonNode)JsonValue.Create("new_string")!,
                },
            },
        };
        static string? EditsJson(JsonObject args) =>
            args["edits"] is JsonArray array ? array.ToJsonString() : Text(args, "edits");

        var tools = new List<ToolEntry>
        {
            new("read_file",
                "读取文件：文本返回正文（按 maxBytes 截断）；图片返回图像内容（可直接查看）。" +
                "相对路径按工作区根解析，绝对路径（工作区内或外）都可读。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")), ("path", Str("文件路径")),
                    ("maxBytes", Num("文本读取上限（默认 256 KB，最多 1 MB）"))),
                async (args, ct) => await AdaptAsync(_tools.ReadFileAsync(
                    Text(args, "workspace") ?? "", Text(args, "path") ?? "", Number(args, "maxBytes") ?? AgentTools.DefaultMaxBytes,
                    ct)).ConfigureAwait(false)),
            new("view_image",
                "读取任意路径的图片（工作区相对或绝对），直接返回图像内容，看图判断不要凭文件名猜内容。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")), ("path", Str("图片路径"))),
                async (args, ct) => await AdaptAsync(_tools.ViewImageAsync(
                    Text(args, "workspace") ?? "", Text(args, "path") ?? "", ct)).ConfigureAwait(false)),
            new("list_dir",
                "列出目录的一层目录项；相对路径按工作区根解析，也可传绝对路径。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")), ("path", Str("目录路径（默认 .）"))),
                async (args, ct) => Json(await _tools.ListDirAsync(
                    Text(args, "workspace") ?? "", Text(args, "path") ?? ".", ct).ConfigureAwait(false))),
            new("grep",
                "在工作区内按正则搜索文件内容（返回工作区相对路径 / 行号 / 行文本）。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")), ("pattern", Str("正则表达式")),
                    ("glob", Str("文件 glob 过滤（可省略）")),
                    ("maxResults", Num("结果条数上限（默认 200，最多 1000）"))),
                async (args, ct) => Json(await _tools.GrepAsync(
                    Text(args, "workspace") ?? "", Text(args, "pattern") ?? "", Text(args, "glob"),
                    Number(args, "maxResults") ?? AgentTools.DefaultGrepResults, ct).ConfigureAwait(false))),
            new("write_file",
                "写入整个文件（新建或覆盖，UTF-8）；路径相对工作区根且必须位于工作区内。需要用户批准。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")),
                    ("path", Str("文件路径（相对工作区根）")), ("content", Str("完整文件内容"))),
                async (args, ct) => await AdaptAsync(_tools.WriteFileAsync(
                    Text(args, "workspace") ?? "", Text(args, "path") ?? "", Text(args, "content") ?? "",
                    ct)).ConfigureAwait(false)),
            new("replace_in_file",
                "按原文替换文件内容（默认要求唯一命中；replace_all=true 替换全部）。" +
                "old_string/new_string 与 edits 二选一；路径必须位于工作区内。需要用户批准。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")),
                    ("path", Str("文件路径（相对工作区根）")),
                    ("old_string", Str("要替换的原文")), ("new_string", Str("替换后的文本")),
                    ("replace_all", Flag("是否替换全部命中")), ("edits", EditArray())),
                async (args, ct) => await AdaptAsync(_tools.ReplaceInFileAsync(
                    Text(args, "workspace") ?? "", Text(args, "path") ?? "",
                    Text(args, "old_string"), Text(args, "new_string"), Bool(args, "replace_all") ?? false,
                    EditsJson(args), ct)).ConfigureAwait(false)),
            new("delete_file_or_dir",
                "删除文件或目录（递归）；路径必须位于工作区内，不能删除工作区根。需要用户批准。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")),
                    ("path", Str("文件或目录路径（相对工作区根）"))),
                async (args, ct) => await AdaptAsync(_tools.DeleteFileOrDirAsync(
                    Text(args, "workspace") ?? "", Text(args, "path") ?? "", ct)).ConfigureAwait(false)),
            new("rename_file_or_dir",
                "移动 / 重命名文件或目录；源与目标都必须位于工作区内，目标不能已存在。需要用户批准。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")),
                    ("old_path", Str("现有路径（相对工作区根）")),
                    ("new_path", Str("新路径（相对工作区根）"))),
                async (args, ct) => await AdaptAsync(_tools.RenameFileOrDirAsync(
                    Text(args, "workspace") ?? "", Text(args, "old_path") ?? "", Text(args, "new_path") ?? "",
                    ct)).ConfigureAwait(false)),
            new("apply_patch",
                "应用 Codex/OpenAI 补丁（*** Begin Patch / Add File / Delete File / Update File / Move to / @@ hunks）。" +
                "所有路径必须位于工作区内；任一段失败则不改文件。需要用户批准。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")), ("input", Str("补丁全文"))),
                async (args, ct) => await AdaptAsync(_tools.ApplyPatchAsync(
                    Text(args, "workspace") ?? "", Text(args, "input") ?? "", ct)).ConfigureAwait(false)),
            new("shell_command",
                "在工作区内执行 shell 命令（本机模式用本机 shell，SSH 模式在远端主机执行）；" +
                "破坏性命令先被安全策略拒绝；需要用户批准。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")),
                    ("command", Str("要执行的命令或脚本")),
                    ("workdir", Str("工作目录（相对工作区根，可省略）")),
                    ("timeoutMs", Num("超时毫秒（可省略）"))),
                async (args, ct) => await AdaptAsync(_tools.ShellCommandAsync(
                    Text(args, "workspace") ?? "", Text(args, "command") ?? "", Text(args, "workdir"),
                    Number(args, "timeoutMs"), ct)).ConfigureAwait(false)),
            new("webget",
                "抓取 http/https 页面文本（默认简化 HTML 为纯文本；上限 1 MB；超时默认 20 秒）。",
                Obj(("url", Str("http / https 绝对地址")),
                    ("timeoutSeconds", Num("超时秒数（1–120，可省略）")),
                    ("rawHtml", Flag("true 返回原始 HTML 标记")),
                    ("includeHttpStatus", Flag("true 在正文前加 HTTP 状态行与内容类型"))),
                async (args, ct) => await AdaptAsync(_tools.WebGetAsync(
                    Text(args, "url") ?? "", Number(args, "timeoutSeconds"), Bool(args, "rawHtml") ?? false,
                    Bool(args, "includeHttpStatus") ?? false, ct)).ConfigureAwait(false)),
            new("memory_list",
                "列出指定工作区的 Grok 跨会话记忆（memory-v2）：global / workspace 两个作用域的 MEMORY.md 索引、" +
                "topics 与 observations/_inbox 文件。workspace 省略时用当前工作区。",
                Obj(("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")),
                    ("scope", Str("all（默认）| global | workspace"))),
                async (args, ct) => Json(await _tools.MemoryListAsync(
                    Text(args, "workspace") ?? "", Text(args, "scope") ?? "all", ct).ConfigureAwait(false))),
            new("memory_get",
                "按路径读取一条 Grok 记忆（如 topics/构建.md、global/MEMORY.md），返回带行号的正文；" +
                "from 为 1 基起始行，lines 限制行数。先用 memory_search 或 memory_list 找到路径。",
                Obj(("path", Str("记忆文件相对路径")), ("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")),
                    ("from", Num("起始行（1 基）")), ("lines", Num("返回行数上限"))),
                async (args, ct) => Json(await _tools.MemoryGetAsync(
                    Text(args, "path") ?? "", Text(args, "workspace") ?? "", Number(args, "from"),
                    Number(args, "lines"), ct).ConfigureAwait(false))),
            new("memory_search",
                "在 Grok memory-v2 里做字面检索（大小写不敏感），返回 global / workspace 的 topics / inbox 命中" +
                "（scope、文件、行号、行文本）。记忆是历史上下文，采信前要与当前仓库和会话证据核对。",
                Obj(("query", Str("要查找的字面文本")), ("workspace", Str("工作区路径或显示名（省略 = 当前工作区）")),
                    ("scope", Str("all（默认）| global | workspace")), ("limit", Num("返回条数上限"))),
                async (args, ct) => Json(await _tools.MemorySearchAsync(
                    Text(args, "query") ?? "", Text(args, "workspace") ?? "", Text(args, "scope") ?? "all",
                    Number(args, "limit"), ct).ConfigureAwait(false))),
        };
        if (_tools.SearchAvailable)
        {
            tools.Add(new ToolEntry("web_search",
                "用 DeepSeek Search API 搜索外部网页；query 必填（≤128 字符），count ≤50，" +
                "needContent=true 时返回正文摘要（单条按 16 KB 截断）。",
                Obj(("query", Str("检索词")), ("count", Num("返回条数 1–50（默认 10）")),
                    ("needContent", Flag("返回页面正文")), ("oriQuestion", Str("用户原始问题")),
                    ("localization", Str("本地化偏好 IP"))),
                async (args, ct) => Json(await _tools.WebSearchAsync(
                    Text(args, "query") ?? "", Number(args, "count"), Bool(args, "needContent"),
                    Text(args, "oriQuestion"), Text(args, "localization"), ct).ConfigureAwait(false))));
        }
        return tools;
    }

    /// <summary>文件工具返回 JSON 字符串；图片结果（<see cref="AIContent"/> 集合）转成带 dataUri 的 JSON。</summary>
    private static async Task<JsonObject> AdaptAsync(object result)
    {
        // 调用点直接传入 Task<object>（未 await）：这里统一解包，兼容返回对象为文本或图片。
        if (result is Task<object> pending) result = await pending.ConfigureAwait(false);
        if (result is string json) return await Task.FromResult(Json(json)).ConfigureAwait(false);
        if (result is IEnumerable<Microsoft.Extensions.AI.AIContent> contents)
        {
            string? text = null;
            string? dataUri = null;
            foreach (var content in contents)
            {
                switch (content)
                {
                    case Microsoft.Extensions.AI.TextContent caption:
                        text = caption.Text;
                        break;
                    case Microsoft.Extensions.AI.DataContent data when data.HasTopLevelMediaType("image"):
                        dataUri = $"data:{data.MediaType ?? "image/png"};base64,{Convert.ToBase64String(data.Data.Span)}";
                        break;
                }
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["data"] = new JsonObject { ["text"] = text },
                ["dataUri"] = dataUri,
            };
        }
        return await Task.FromResult(Fail("UNEXPECTED_RESULT", "工具返回了无法识别的结果")).ConfigureAwait(false);
    }

    private static JsonObject Json(string json) =>
        JsonNode.Parse(json) as JsonObject ?? Fail("BAD_RESULT", "工具返回的不是 JSON 对象");

    private static string? Text(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Number(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static bool? Bool(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static JsonObject Fail(string code, string message) =>
        new() { ["ok"] = false, ["error"] = code, ["message"] = message };

    public async ValueTask DisposeAsync()
    {
        try { await _cts.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { /* 已释放 */ }
        try { _listener.Stop(); }
        catch (Exception) { /* 已停止 */ }
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (Exception) { /* 取消 */ }
        }
        _cts.Dispose();
    }
}
