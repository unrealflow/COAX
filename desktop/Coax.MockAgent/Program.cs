using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.MockAgent;

/// <summary>
/// 模拟 ACP agent（零额度）：把一条完整回合的全部会话面演出来——流式文本与思考、
/// 工具行（读/写/终端/删除）、计划、命令表、权限卡、提问表单、反向 fs 与 terminal
/// 调用、vendor 通知与 <c>_x.ai/billing</c>。
///
/// 用途：UI 开发与回归不消耗真实 token。启动参数与 grok 一致（<c>agent … stdio</c>），
/// 多余参数一律忽略，因此桌面端只需把可执行文件换成它即可。
///
/// 提示词关键字：<c>cancel</c> 长跑直到取消、<c>error</c> 工具失败、<c>slow</c> 放慢节奏。
/// </summary>
internal static class Program
{
    private const string FirstSessionId = "01a1mock-0000-7000-8000-000000000001";

    /// <summary>本连接已创建的会话 id（ACP 允许一条 stdio 连接承载多会话）。</summary>
    private static readonly List<string> SessionIds = [];

    /// <summary>标注通知 / 反向请求用的当前会话 id：session/new、session/load 或收到 prompt 时刷新。</summary>
    private static string SessionId = FirstSessionId;
    private const string NotesFile = "mock-notes.md";

    private static readonly object Gate = new();
    private static readonly Dictionary<long, TaskCompletionSource<JsonNode?>> Waiting = new();

    private static StreamWriter _out = null!;
    private static long _nextId = 9000;
    private static string _cwd = ".";
    private static string _model = "grok-4.7";

    /// <summary>最近一次 <c>authenticate</c> 的 methodId（登录链路演练）。</summary>
    public static string AuthMethodId { get; private set; } = "";
    private static string _effort = "high";
    private static string _mode = "default";
    private static CancellationTokenSource? _turnCts;
    private static int _turns;

    public static int Main(string[] args) => MainAsync(args).GetAwaiter().GetResult();

    private static async Task<int> MainAsync(string[] args)
    {
        _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        Log($"mock agent started pid={Environment.ProcessId} argv=[{string.Join(' ', args)}]");

        while (true)
        {
            string? line;
            try { line = await input.ReadLineAsync().ConfigureAwait(false); }
            catch (Exception ex) { Log("stdin read failed: " + ex.Message); break; }
            if (line is null) break;
            if (line.Trim().Length == 0) continue;

            JsonObject? msg;
            try { msg = JsonNode.Parse(line) as JsonObject; }
            catch (Exception ex) { Log("bad json line: " + ex.Message); continue; }
            if (msg is null) continue;

            try { Dispatch(msg); }
            catch (Exception ex) { Log("dispatch failed: " + ex); }
        }

        Log("stdin closed; exiting");
        // 取证夹具：exe 旁放 mock-stubborn-ms.txt（内容为毫秒），EOF 后先拖这么久再退出。
        // 用来复现真实 agent 在流式回合里对 stdin EOF 反应慢，验证关窗的「宽限 → 强杀」兜底。
        if (TryStubbornDelay(out var stubbornMs))
        {
            Log($"mock stubborn {stubbornMs}ms after eof");
            await Task.Delay(stubbornMs).ConfigureAwait(false);
        }
        return 0;
    }

    private static bool TryStubbornDelay(out int ms)
    {
        ms = 0;
        try
        {
            var marker = Path.Combine(AppContext.BaseDirectory, "mock-stubborn-ms.txt");
            return File.Exists(marker) && int.TryParse(File.ReadAllText(marker).Trim(), out ms) && ms > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void Dispatch(JsonObject msg)
    {
        var method = Str(msg, "method");
        var id = msg["id"];

        if (method is null)
        {
            // 反向请求的应答。
            if (id is not null && long.TryParse(id.ToString(), out var rid))
            {
                TaskCompletionSource<JsonNode?>? tcs;
                lock (Gate) { Waiting.Remove(rid, out tcs); }
                tcs?.TrySetResult(msg["result"]);
            }
            return;
        }

        var p = msg["params"] as JsonObject ?? new JsonObject();
        if (id is null)
        {
            OnNotification(method, p);
            return;
        }

        // 请求处理放后台：读循环必须继续，否则反向请求的应答进不来（会死锁）。
        _ = Task.Run(() => OnRequestAsync(id, method, p));
    }

    private static void OnNotification(string method, JsonObject p)
    {
        switch (method)
        {
            case "session/cancel":
                Log("session/cancel -> 中断当前回合");
                _turnCts?.Cancel();
                break;
            default:
                Log("notification " + method);
                break;
        }
    }

    private static async Task OnRequestAsync(JsonNode id, string method, JsonObject p)
    {
        try
        {
            switch (method)
            {
                case "initialize":
                    Reply(id, InitializeResult());
                    return;

                case "authenticate":
                    // 登录演练：记下 methodId 并成功返回（AuthMethodId 供测试断言）。
                    AuthMethodId = Str(p, "methodId") ?? "";
                    Reply(id, new JsonObject());
                    return;

                case "session/new":
                    if (Str(p, "cwd") is { Length: > 0 } cwd) _cwd = cwd;
                    Reply(id, SessionResult());
                    _ = PostSessionSetupAsync();
                    return;

                case "session/load":
                    if (Str(p, "cwd") is { Length: > 0 } loadCwd) _cwd = loadCwd;
                    // 挂回磁盘会话：返回请求里的 sessionId（真实 agent 同构），
                    // 桌面端据此把历史会话 id 关联到 worker 的已知集合。
                    SessionResult(Str(p, "sessionId"));
                    // 真实 agent 在 load 期间把整段历史逐条推回来；这里给五条，让重放路径可断言。
                    await ReplayHistoryAsync().ConfigureAwait(false);
                    Reply(id, SessionResult(Str(p, "sessionId")));
                    _ = PostSessionSetupAsync();
                    return;

                case "session/list":
                    Reply(id, new JsonObject { ["sessions"] = new JsonArray() });
                    return;

                case "session/set_model":
                    Reply(id, new JsonObject());
                    if (Str(p, "modelId") is { Length: > 0 } m) _model = m;
                    await NotifyModelChangedAsync(_model).ConfigureAwait(false);
                    return;

                case "session/set_mode":
                    Reply(id, new JsonObject());
                    if (Str(p, "modeId") is { Length: > 0 } mode) _mode = mode;
                    await NotifyModeChangedAsync(_mode).ConfigureAwait(false);
                    return;

                case "session/set_config_option":
                    {
                        // 文档口径：`value` 是对象 `{value:"<id>"}`（同时兼容裸字符串）。
                        var optionId = Str(p, "configId") ?? "";
                        var optionValue = OptionValue(p["value"]);
                        if (optionValue.Length > 0)
                        {
                            if (optionId == "model") _model = optionValue;
                            else if (optionId == "reasoning_effort") _effort = optionValue;
                        }
                        Reply(id, ConfigOptionsResult());
                        await NotifyConfigOptionUpdatedAsync().ConfigureAwait(false);
                        return;
                    }

                case "_x.ai/billing":
                    Reply(id, BillingResult());
                    return;

                case "_x.ai/session/info":
                    // 取证开关：模拟 agent 不支持该扩展，桌面端的分母应回落到模型元数据。
                    // 只在直接 stdio 驱动 mock 时生效——桌面端拉起 agent 走 GrokLaunchProfile 的
                    // env 白名单，探针验证兜底请用不支持该扩展的旧 mock 二进制（-AgentPath）。
                    if (Environment.GetEnvironmentVariable("COAX_MOCK_NO_SESSION_INFO") == "1")
                    {
                        ReplyError(id, -32601, "method not found: " + method);
                        return;
                    }
                    // 上下文窗口分母（Grok 扩展）：真实 agent 把有效窗口包在 {result:{context:{total,used}}}。
                    // 635,000 = 模型元数据里 grok-4.7-build-fast 的 512,000 之外再抬一档，
                    // 桌面端应优先采信这里的 total 而不是模型元数据。
                    Reply(id, new JsonObject
                    {
                        ["result"] = new JsonObject
                        {
                            ["context"] = new JsonObject
                            {
                                ["total"] = SessionContextWindowTokens,
                                ["used"] = 12_345,
                            },
                        },
                    });
                    return;

                case "_x.ai/session/update_mcp_servers":
                    Reply(id, new JsonObject { ["result"] = new JsonObject { ["ok"] = true } });
                    return;

                case "session/prompt":
                    await RunPromptAsync(id, p).ConfigureAwait(false);
                    return;

                default:
                    ReplyError(id, -32601, "method not found: " + method);
                    return;
            }
        }
        catch (Exception ex)
        {
            Log($"{method} failed: {ex}");
            ReplyError(id, -32603, ex.Message);
        }
    }

    // ───────────────────────────── 握手与静态面 ─────────────────────────────

    private static JsonObject InitializeResult() => new()
    {
        ["protocolVersion"] = 1,
        ["agentCapabilities"] = new JsonObject
        {
            ["loadSession"] = true,
            ["promptCapabilities"] = new JsonObject
            {
                ["image"] = true,
                ["audio"] = false,
                ["embeddedContext"] = true,
            },
            ["mcpCapabilities"] = new JsonObject { ["http"] = true, ["sse"] = false },
            ["sessionCapabilities"] = new JsonObject
            {
                ["configOptions"] = new JsonObject(),
                ["modes"] = new JsonObject(),
            },
            ["_meta"] = new JsonObject { ["x.ai/fs_notify"] = true },
        },
        ["authMethods"] = new JsonArray
        {
            (JsonNode)new JsonObject
            {
                ["id"] = "mock-login",
                ["name"] = "Mock 登录",
                ["description"] = "零额度登录演练：authenticate 直接返回成功",
            },
        },
        ["_meta"] = new JsonObject
        {
            ["agentVersion"] = "mock-1.0.0",
            ["currentWorkingDirectory"] = _cwd,
            ["modelState"] = ModelState(),
        },
    };

    private static JsonObject SessionResult(string? loadedSessionId = null)
    {
        // 每个 agent 进程的 id 必须互不相同：桌面端的会话池按 sessionId 去重，
        // 多条连接各返回同一个常量会把「两个会话」判成同一条。pid 打前缀，进程内再按计数递增。
        // session/load 直接沿用磁盘上的 sessionId。
        var pid = Environment.ProcessId.ToString("x4");
        var id = loadedSessionId is { Length: > 0 } loaded
            ? loaded
            : "01a1mock-" + pid + "-7000-8000-" + SessionIds.Count.ToString("x12");
        if (!SessionIds.Contains(id)) SessionIds.Add(id);
        SessionId = id;
        return new JsonObject
        {
            ["sessionId"] = id,
            ["models"] = ModelState(),
            ["modes"] = ModesResult(),
            ["configOptions"] = ConfigOptions(),
        };
    }

    /// <summary><c>session/new</c> 的 <c>modes</c>：nx `Mh` 的 MODE 下拉数据源（≥2 才显示）。</summary>
    private static JsonObject ModesResult() => new()
    {
        ["availableModes"] = new JsonArray
        {
            (JsonNode)Mode("default", "Default"),
            (JsonNode)Mode("plan", "Plan"),
            (JsonNode)Mode("auto", "Auto"),
        },
        ["currentModeId"] = _mode,
    };

    private static JsonObject Mode(string id, string name) => new() { ["id"] = id, ["name"] = name };

    /// <summary>本会话上报的上下文窗口（<c>_x.ai/session/info</c> 的 context.total）。</summary>
    private const int SessionContextWindowTokens = 635_000;

    private static JsonObject ModelState() => new()
    {
        ["currentModelId"] = _model,
        ["availableModels"] = new JsonArray
        {
            (JsonNode)Model("grok-4.7", "Grok 4.7", "默认高强度推理模型", 2_000_000),
            (JsonNode)Model("grok-4.7-build-fast", "Grok 4.7 Build Fast", "低延迟构建档", 512_000),
            (JsonNode)Model("grok-4.6", "Grok 4.6", "上一代通用档", 256_000),
        },
    };

    private static JsonObject Model(string id, string name, string description, int contextTokens) => new()
    {
        ["modelId"] = id,
        ["name"] = name,
        ["description"] = description,
        ["_meta"] = new JsonObject
        {
            ["totalContextTokens"] = contextTokens,
            ["agentType"] = "grok_build",
            ["supportsReasoningEffort"] = true,
            ["reasoningEffort"] = "high",
            // 取值域按 grok 文档的 `reasoning_effort` 字符串 id
            // （minimal / low / medium / high / xhigh，见 docs/user-guide 的 15-agent-mode）。
            ["reasoningEfforts"] = new JsonArray
            {
                (JsonNode)new JsonObject { ["id"] = "minimal", ["label"] = "Minimal" },
                (JsonNode)new JsonObject { ["id"] = "low", ["label"] = "Low" },
                (JsonNode)new JsonObject { ["id"] = "medium", ["label"] = "Medium" },
                (JsonNode)new JsonObject { ["id"] = "high", ["label"] = "High", ["default"] = true },
                (JsonNode)new JsonObject { ["id"] = "xhigh", ["label"] = "xHigh" },
            },
            ["contextWindows"] = new JsonArray(128_000, contextTokens),
        },
    };

    /// <summary><c>_x.ai/billing</c> 的实测形状（额度百分比 + 周期 + 档位）。</summary>
    private static JsonObject BillingResult()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-3).ToString("o");
        var end = DateTimeOffset.UtcNow.AddDays(4).ToString("o");
        return new JsonObject
        {
            ["config"] = new JsonObject
            {
                ["creditUsagePercent"] = 9.0,
                ["currentPeriod"] = new JsonObject
                {
                    ["type"] = "USAGE_PERIOD_TYPE_WEEKLY",
                    ["start"] = start,
                    ["end"] = end,
                },
                ["onDemandCap"] = new JsonObject { ["val"] = 0 },
                ["onDemandUsed"] = new JsonObject { ["val"] = 0 },
                ["prepaidBalance"] = new JsonObject { ["val"] = 0 },
                ["isUnifiedBillingUser"] = true,
                ["billingPeriodStart"] = start,
                ["billingPeriodEnd"] = end,
            },
            ["subscription_tier"] = "SuperGrok",
        };
    }

    private static async Task PostSessionSetupAsync()
    {
        await NotifyAsync("_x.ai/session/setup", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["cwd"] = _cwd,
            ["modelId"] = _model,
        }).ConfigureAwait(false);
        await NotifyAsync("_x.ai/models/update", ModelState()).ConfigureAwait(false);
        await NotifyAsync("_x.ai/sessions/changed", new JsonObject
        {
            ["upserted"] = new JsonArray
            {
                (JsonNode)new JsonObject
                {
                    ["sessionId"] = SessionId,
                    ["title"] = "模拟会话 · UI 对标",
                    ["cwd"] = _cwd,
                    ["modelId"] = _model,
                    ["activity"] = "idle",
                    ["resident"] = true,
                    ["lastChangeUnixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                },
            },
        }).ConfigureAwait(false);
    }

    private static Task NotifyModelChangedAsync(string modelId) =>
        NotifyAsync("_x.ai/session_notification", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["update"] = new JsonObject { ["sessionUpdate"] = "model_changed", ["model_id"] = modelId },
        });

    private static Task NotifyModeChangedAsync(string modeId) =>
        NotifyAsync("session/update", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "current_mode_update",
                ["currentModeId"] = modeId,
            },
        });

    /// <summary><c>session/set_config_option</c> 的 value：对象 <c>{value:"id"}</c> 或裸字符串。</summary>
    private static string OptionValue(JsonNode? value) => value switch
    {
        JsonObject o => Str(o, "value") ?? "",
        JsonValue v => v.TryGetValue<string>(out var s) ? s : "",
        _ => "",
    };

    /// <summary>文档口径：响应是完整、更新后的 configOptions 列表。</summary>
    private static JsonObject ConfigOptionsResult() => new() { ["configOptions"] = ConfigOptions() };

    private static JsonArray ConfigOptions() => new()
    {
        (JsonNode)new JsonObject
        {
            ["id"] = "model",
            ["name"] = "Model",
            ["category"] = "model",
            ["type"] = "select",
            ["currentValue"] = _model,
            ["options"] = new JsonArray("grok-4.7", "grok-4.7-build-fast", "grok-4.6"),
        },
        (JsonNode)new JsonObject
        {
            ["id"] = "reasoning_effort",
            ["name"] = "Reasoning effort",
            ["category"] = "thought_level",
            ["type"] = "select",
            ["currentValue"] = _effort,
            ["options"] = new JsonArray("minimal", "low", "medium", "high", "xhigh"),
        },
    };

    /// <summary>文档口径：`config_option_update` 把完整选项列表镜像给每个订阅端。</summary>
    private static Task NotifyConfigOptionUpdatedAsync() =>
        NotifyAsync("session/update", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "config_option_update",
                ["configOptions"] = ConfigOptions(),
            },
        });

    // ───────────────────────────── 回合剧本 ─────────────────────────────

    private static async Task RunPromptAsync(JsonNode id, JsonObject p)
    {
        var text = string.Join("\n", (p["prompt"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Where(b => Str(b, "type") == "text")
            .Select(b => Str(b, "text") ?? ""));

        // 回合归属的会话：多会话 connection 下由 prompt 的 sessionId 决定通知标注。
        if (Str(p, "sessionId") is { Length: > 0 } promptSession && promptSession != SessionId)
        {
            SessionId = promptSession;
        }

        // [mock-commands]：在结算前先推一次 available_commands_update，供 slash 命令探针秒收命令表。
        if (text.Contains("[mock-commands]", StringComparison.OrdinalIgnoreCase))
        {
            await CommandsAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // 探针延迟：[mock-delay:800] 在结算前等待指定毫秒，用来稳定构造「忙碌中再排队」场景。
        if (MockDelayDirective(text) is { } delayMs && delayMs > 0)
            await Task.Delay(delayMs, CancellationToken.None).ConfigureAwait(false);

        // 终态回归：[mock-stop:end_turn|cancelled|error|fail] 直接按该 stopReason 结算，
        // 不跑工具剧本。WorkerPool / SessionController 的终态结算用它逐档验证。
        if (MockStopDirective(text) is { } forcedStop)
        {
            var forcedId = Guid.NewGuid().ToString();
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "turn_completed",
                    ["prompt_id"] = forcedId,
                    ["stop_reason"] = forcedStop,
                },
            }).ConfigureAwait(false);
            Reply(id, PromptResult(forcedId, forcedStop, 1));
            return;
        }

        var promptId = Guid.NewGuid().ToString();
        _turnCts = new CancellationTokenSource();
        var ct = _turnCts.Token;
        _turns++;

        var slow = text.Contains("slow", StringComparison.OrdinalIgnoreCase);
        var fail = text.Contains("error", StringComparison.OrdinalIgnoreCase);
        var hang = text.Contains("cancel", StringComparison.OrdinalIgnoreCase);
        var unit = slow ? 320 : 70;
        var totalTokens = 24_000 + _turns * 41;
        var started = DateTimeOffset.UtcNow;

        try
        {
            // 实时回显回归：[mock-echo] 模拟 grok leader 在 advertise x.ai/userMessageEcho 后
            // 把本端 prompt 以 user_message_chunk 推回来；客户端必须丢弃它，不能出现两个用户气泡。
            if (text.Contains("[mock-echo]", StringComparison.OrdinalIgnoreCase))
            {
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "user_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                    ["_meta"] = new JsonObject { ["hideFromScrollback"] = false },
                }, 0, ct).ConfigureAwait(false);
            }

            await CommandsAsync(ct).ConfigureAwait(false);

            // [mock-mcp]：只跑 COAX 注入 MCP 工具与普通工具对照的紧凑展示场景，供工具条目取证使用。
            if (text.Contains("[mock-mcp]", StringComparison.OrdinalIgnoreCase))
            {
                await RunMcpToolsSceneAsync(Math.Min(unit, 20), ct).ConfigureAwait(false);
                foreach (var chunk in Chunk("MCP 工具条目展示回合结束。", 8))
                {
                    await UpdateAsync(new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
                    }, Math.Min(unit, 20), ct).ConfigureAwait(false);
                }
                await UsageAsync(totalTokens, ct).ConfigureAwait(false);
                await FinishMcpSceneTurnAsync(id, text, promptId, totalTokens, started, ct).ConfigureAwait(false);
                return;
            }

            // 思考流：长推理样本（多段 + 长物理行），会话流的尾部 3 个视觉行与软换行要以它为准。
            var thought = "用户要的是" + (text.Length > 60 ? text[..60] + "…" : text) +
                          "。先看工作目录里有什么，把要改的文件读出来，再决定改动点。" +
                          "这一段故意写得长一些：Grok 的思考块在收起到尾部预览时按视觉行取最后三行，" +
                          "长物理行会先按控件宽度软换行再计数，所以这里每一段都超过一行宽。" +
                          "第二步核对写入通道：反向 fs 的 read_text_file 与 write_text_file 是否都走同一套守卫，" +
                          "写回时要保留 EOL 与 BOM，stale-write 失败要能看见原因。" +
                          "第三步把终端与权限卡串起来：terminal/create → wait_for_exit → output → release，" +
                          "权限卡在自动批准档位下只留审计行。" +
                          "最后回头看会话流的折叠态：思考、工具、批行各自停在哪个状态，双击表头是否只走一次切换。";
            // 尾部带上真实 Markdown 结构：尾部预览必须走 Markdown 控件的实际排版，
            // 粗体 / 行内代码 / 列表都要能在尾部窗口里看见。
            thought += "\n\n**尾部结论**：思考预览按真实排版取行，行内 `read_text_file` 与 `write_text_file` 不再按单字符宽度估算。\n" +
                       "1. 比例字体折行由文本布局决定\n" +
                       "2. 尾部窗口只保留最后三个正文行\n" +
                       "最后一行作为尾部锚点：**markdown tail anchor** 与 `tail-code`。";
            // 长思考：超过 16K 折叠切片预算，尾部带列表 + 围栏，用来验证宿主侧只整形尾部切片。
            var longThought = new StringBuilder("\n\n## 折叠预览长样本\n\n");
            for (var i = 0; i < 38; i++)
                longThought.Append(i + 1).Append(". 长段 ").Append(i + 1).Append("：")
                    .Append(new string((char)('a' + i % 26), 620)).Append('\n');
            longThought.Append("\n```text\n");
            for (var i = 0; i < 30; i++)
                longThought.Append("tail-code-").Append(i.ToString("00")).Append(" = ")
                    .Append(new string('z', 40)).Append('\n');
            longThought.Append("```\n\n**长思考尾部锚点**：thought-tail-anchor-long。");
            thought += longThought.ToString();
            foreach (var chunk in Chunk(thought, 6))
            {
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "agent_thought_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
                }, unit, ct).ConfigureAwait(false);
            }

            await UpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["title"] = "模拟回合 · " + FirstLine(text),
            }, unit, ct).ConfigureAwait(false);

            // 计划（ChatACP 右上角 Plan 气泡的数据源）
            await UpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "plan",
                ["entries"] = new JsonArray
                {
                    (JsonNode)PlanEntry("读取 mock-notes.md", "completed", "high"),
                    (JsonNode)PlanEntry("写回补充说明", "in_progress", "high"),
                    (JsonNode)PlanEntry("跑一次终端验证", "pending", "medium"),
                    (JsonNode)PlanEntry("汇总改动与风险", "pending", "low"),
                },
            }, unit, ct).ConfigureAwait(false);

            // 本轮上下文用量的滚动上报：nx ContextDonut 读的就是 `usage_update` 的 totalTokens。
            await UsageAsync(totalTokens / 3, ct).ConfigureAwait(false);

            // 正文先于工具：会话流里应出现「思考 → 正文 → 工具」的分段。
            foreach (var chunk in Chunk("先读现有笔记，确认写入通道与守卫状态。", 8))
            {
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
                }, unit, ct).ConfigureAwait(false);
            }

            // 1) 读文件（反向 fs）
            await ToolAsync("call_read_1", "read_file", "read", "Read", true,
                new JsonObject { ["target_file"] = NotesFile }, unit, ct).ConfigureAwait(false);
            var read = await ReverseAsync("fs/read_text_file", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["path"] = Absolute(NotesFile),
            }, ct).ConfigureAwait(false);
            var existing = read is not null ? Str(read, "content") : ReadLocal(NotesFile);
            await ToolDoneAsync("call_read_1", "read", "read_file",
                existing is null ? "读取 " + NotesFile + "（文件不存在，按新建处理）"
                                 : $"读取 {NotesFile}（{existing.Length} 字符）",
                existing is null ? "文件不存在" : existing, "completed", unit, ct).ConfigureAwait(false);

            // 2) 写文件（反向 fs → 变更条 + Keep/Undo）
            // mock-notes.md 会跨多轮累积；截到固定长度，避免取证文件无限增长把会话流撑成几十万像素。
            var seed = existing is { Length: > 0 } ? existing : "# mock-notes\n";
            if (seed.Length > 1200) seed = seed[..1200];
            var next = seed.TrimEnd() + "\n\n" +
                       "## 模拟 agent 追加（" + DateTimeOffset.Now.ToString("HH:mm:ss") + "）\n" +
                       "- 写入通道：fs/write_text_file 反向桥\n" +
                       "- 写守卫：stale-write + EOL/BOM 保真\n";
            await ToolAsync("call_write_2", "write_file", "edit", "Write", false,
                new JsonObject { ["file_path"] = NotesFile, ["variant"] = "WriteFile" }, unit, ct).ConfigureAwait(false);
            var written = await ReverseAsync("fs/write_text_file", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["path"] = Absolute(NotesFile),
                ["content"] = next,
            }, ct).ConfigureAwait(false);
            // 反向 fs 关闭时（Grok 预设默认），真实 agent 用自己的文件工具直接写盘；mock 同样回落。
            var writeOk = written is not null || WriteLocal(NotesFile, next);
            await ToolDoneAsync("call_write_2", "edit", "write_file",
                writeOk ? $"写入 {NotesFile}（{next.Length} 字符）" : "写入失败：" + NotesFile,
                writeOk ? next : "反向写请求失败", writeOk ? "completed" : "failed", unit, ct)
                .ConfigureAwait(false);

            // 2b) 工具批（nx `.tool-row--batch`）：连发三个 read，让会话流里出现「查看 3 个文件」批。
            var batchReads = new[]
            {
                "docs/design/2026-10-14-nx-to-coax-ui-map.md",
                "desktop/Coax.Desktop/ViewModels/Rows.cs",
                "desktop/Coax.Desktop/Views/MainWindow.axaml",
            };
            for (var i = 0; i < batchReads.Length; i++)
            {
                var batchId = "call_read_batch_" + (i + 1);
                await ToolAsync(batchId, "read_file", "read", "Read", false,
                    new JsonObject { ["target_file"] = batchReads[i] }, unit, ct).ConfigureAwait(false);
                // 第三条给多行正文：read 的 Truncated 预览按 5 头 + 3 尾 + 省略号呈现，
                // 预览卡要有超过 9 个视觉行的样本才能看出 MaxLines 真的在裁剪。
                var batchBody = i == 0
                    ? "public sealed partial class TranscriptRow\n{\n    public bool IsSelected { get; set; }\n\n" +
                      "    public virtual int EstimatedChars => 0;\n\n" +
                      "    public void SetFoldMode(FoldMode mode) => FoldMode = mode;\n\n" +
                      "    // 这是一行刻意写得很长的注释：预览按控件列宽软换行后计数，" +
                      "超过四十八列的部分要折到下一视觉行，最后三行才进尾部预览。\n" +
                      "    public FoldMode NextFoldMode(bool running) =>\n" +
                      "        FoldContract.NextTool(FoldMode, running);\n\n" +
                      "    public string Role => \"tool\";\n" +
                      "    public string KindTag => \"read\";\n" +
                      "    public string PreviewText => FoldPreview.Tail(Body, 3);\n" +
                      "    public bool IsFailed { get; private set; }\n" +
                      "    public bool IsRunning { get; private set; }\n" +
                      "    public bool IsCompleted => !IsFailed && !IsRunning;\n" +
                      "    public string Title => Name;\n" +
                      "    public string Name { get; }\n" +
                      "    public string Body { get; }\n}\n"
                    : "模拟批读取";
                await ToolDoneAsync(batchId, "read", "read_file",
                    $"读取 {batchReads[i]}（批内第 {i + 1} 条）", batchBody, "completed", unit, ct)
                    .ConfigureAwait(false);
            }

            // 3) 终端（反向 terminal）
            await ToolAsync("call_term_3", "run_terminal", "execute", "Run", false,
                new JsonObject { ["command"] = "echo COAX-MOCK-TERMINAL-OK" }, unit, ct).ConfigureAwait(false);
            var termOut = await RunTerminalAsync(ct).ConfigureAwait(false);
            await ToolDoneAsync("call_term_3", "execute", "run_terminal",
                "终端输出 " + Truncate(termOut.Replace('\n', ' ').Trim(), 60),
                termOut, "completed", unit, ct).ConfigureAwait(false);

            // 3b) 宿主工具 terminal_snapshot（P3）：走 ~/.chatacp/host-bridge*.json 的 loopback
            // 契约（与真实 agent 同一条通道）。终端页签未开时返回结构化错误，工具行仍可见。
            await ToolAsync("call_snap_3b", "terminal_snapshot", "read", "Snapshot", true,
                new JsonObject { ["maxLines"] = 80 }, unit, ct).ConfigureAwait(false);
            var snapshotJson = await HostToolAsync("terminal_snapshot",
                new JsonObject { ["maxLines"] = 80 }, ct).ConfigureAwait(false);
            await ToolDoneAsync("call_snap_3b", "read", "terminal_snapshot",
                snapshotJson is null ? "宿主工具桥不可用（未起 agent 时属预期）" : "终端快照",
                snapshotJson?.ToJsonString() ?? "{\"error\":\"host bridge unavailable\"}",
                snapshotJson is null ? "failed" : "completed", unit, ct).ConfigureAwait(false);


            // 4) 权限卡（默认自动批准，UI 仍留审计行）
            // 工具之后再补一句：这一条必须另起气泡，不能续写进工具前的那条正文。
            foreach (var chunk in Chunk("终端回显正常，接着处理权限与批量命令。", 8))
            {
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
                }, unit, ct).ConfigureAwait(false);
            }
            var permitted = await PermissionAsync(ct).ConfigureAwait(false);
            await ToolAsync("call_delete_4", "delete_file", "delete", "Delete", false,
                new JsonObject { ["target_file"] = "mock-obsolete.log" }, unit, ct).ConfigureAwait(false);
            await ToolDoneAsync("call_delete_4", "delete", "delete_file",
                permitted ? "已删除 mock-obsolete.log（用户已批准）" : "用户拒绝，跳过删除",
                permitted ? "removed mock-obsolete.log" : "permission denied",
                permitted ? "completed" : "failed", unit, ct).ConfigureAwait(false);

            // 4b) 第二个工具批：两条 execute，驱动「执行 2 条命令」批。
            for (var i = 1; i <= 2; i++)
            {
                var batchId = "call_exec_batch_" + i;
                await ToolAsync(batchId, "run_terminal", "execute", "Run", false,
                    new JsonObject { ["command"] = $"echo COAX-BATCH-{i}" }, unit, ct).ConfigureAwait(false);
                await ToolDoneAsync(batchId, "execute", "run_terminal",
                    $"终端输出 COAX-BATCH-{i}", "COAX-BATCH-" + i, "completed", unit, ct).ConfigureAwait(false);
            }

            // 4c) JSON 结果（V2.10）：输出是一段完整 JSON 时，详情按 YAML 形状树渲染，
            // 键 / 字符串 / 数字 / true / null 各走 token 色，右上角只有一枚复制图标。
            var statusJson = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    (JsonNode)new JsonObject
                    {
                        ["name"] = "chatacp-context", ["tools"] = 4, ["running"] = true,
                    },
                },
                ["workspace"] = new JsonObject
                {
                    ["path"] = "D:\\SDK\\COAX", ["dirty"] = false, ["pending"] = 0,
                },
                ["lastError"] = null,
                ["protocol"] = "2025-06-18",
            }.ToJsonString();
            await ToolAsync("call_json_5", "mcp__chatacp__status", "other", "Status", true,
                new JsonObject { ["target_file"] = "mcp/status.json" }, unit, ct).ConfigureAwait(false);
            await ToolDoneAsync("call_json_5", "other", "mcp__chatacp__status",
                "MCP 状态", statusJson, "completed", unit, ct).ConfigureAwait(false);

            // 4d) Web / 记忆工具：ACP 的 kind 粒度更粗（web_search 也是 search、memory_search 是 other），
            // 客户端必须按工具名分桶：WebSearch 按引用域名去重，WebFetch 仍按调用次数。
            await ToolAsync("call_web_search_6a", "web_search", "search", "Web Search", true,
                new JsonObject { ["query"] = "coax 折叠 对标" }, unit, ct).ConfigureAwait(false);
            await ToolDoneAsync("call_web_search_6a", "search", "web_search",
                "Web search: \"coax 折叠 对标\"",
                "1. Grok fold blocks — https://a.example.com/fold\n" +
                "2. Scrollback notes — https://b.example.com/notes\n" +
                "3. More fold blocks — https://a.example.com/fold/more",
                "completed", unit, ct).ConfigureAwait(false);
            await ToolAsync("call_web_fetch_6b", "web_fetch", "fetch", "Fetch", true,
                new JsonObject { ["url"] = "https://docs.example.com/scrollback" }, unit, ct)
                .ConfigureAwait(false);
            await ToolDoneAsync("call_web_fetch_6b", "fetch", "web_fetch",
                "Fetch: https://docs.example.com/scrollback",
                "Scrollback folding\n==================\nread: head 5 + tail 3\n" +
                "execute: head 2 + tail 3\nother tools: head 3\nusers: 3 visual lines",
                "completed", unit, ct).ConfigureAwait(false);
            // 4d-1) 子代理 lifecycle：走真实的 _x.ai/session_notification（spawned → progress →
            // finished），让桌面端按通知建行 / 推进 / 落终态；一个完成、一个保持运行，
            // 组头应同时出现运行中与已完成两种态。
            var subA = "sub_parity_a";
            var subB = "sub_parity_b";
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_spawned",
                    ["subagent_id"] = subA,
                    ["attempt_id"] = "att-a1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-a",
                    ["subagent_type"] = "explore",
                    ["description"] = "核对折叠预览的视觉行预算",
                    ["agentAddress"] = "agent://mock/child-a",
                },
                // 通知序号：Grok 的 _meta.eventId（"{sessionId}-{counter}"）。
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-101" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_progress",
                    ["subagent_id"] = subA,
                    ["attempt_id"] = "att-a1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-a",
                    ["duration_ms"] = 18_400,
                    ["turn_count"] = 1,
                    ["tool_call_count"] = 3,
                    ["tokens_used"] = 6_200,
                    ["context_window_tokens"] = 200_000,
                    ["context_usage_pct"] = 3,
                    ["tools_used"] = new JsonArray { (JsonNode?)JsonValue.Create("read_file"), (JsonNode?)JsonValue.Create("grep"), (JsonNode?)JsonValue.Create("read_file") },
                    ["error_count"] = 0,
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-102" },
            }).ConfigureAwait(false);
            // 4d-1b) 子代理的子会话流（child_session_id 通道）：只应进子代理卡片，不进主会话流。
            await ChildUpdateAsync("mock-child-a", new JsonObject
            {
                ["sessionUpdate"] = "user_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "核对折叠预览的视觉行预算" },
            }).ConfigureAwait(false);
            await ChildUpdateAsync("mock-child-a", new JsonObject
            {
                ["sessionUpdate"] = "agent_thought_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "CHILD-A-THOUGHT 先读 FoldPreviewContract。" },
            }).ConfigureAwait(false);
            await ChildUpdateAsync("mock-child-a", new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "child-a-read-1",
                ["title"] = "read_file",
                ["kind"] = "read",
                ["status"] = "in_progress",
                ["rawInput"] = new JsonObject { ["target_file"] = "desktop/Coax.Acp/FoldPreviewContract.cs" },
            }).ConfigureAwait(false);
            await ChildUpdateAsync("mock-child-a", new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update",
                ["toolCallId"] = "child-a-read-1",
                ["status"] = "completed",
                ["rawInput"] = new JsonObject { ["target_file"] = "desktop/Coax.Acp/FoldPreviewContract.cs" },
            }).ConfigureAwait(false);
            await ChildUpdateAsync("mock-child-a", new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "CHILD-A-OUTPUT 预览行预算与折叠态一致。" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_spawned",
                    ["subagent_id"] = subB,
                    ["attempt_id"] = "att-b1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-b",
                    ["subagent_type"] = "general-purpose",
                    ["description"] = "核对 sticky prompt 与 Markdown H4–H6",
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-104" },
            }).ConfigureAwait(false);
            // 子会话帧要在 spawn 之后到（spawn 登记 child id，卡片才建得起来）。
            await ChildUpdateAsync("mock-child-b", new JsonObject
            {
                ["sessionUpdate"] = "agent_thought_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "CHILD-B-THOUGHT 只看 sticky prompt。" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_progress",
                    ["subagent_id"] = subB,
                    ["attempt_id"] = "att-b1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-b",
                    ["duration_ms"] = 9_100,
                    ["turn_count"] = 1,
                    ["tool_call_count"] = 2,
                    ["tokens_used"] = 3_400,
                    ["context_window_tokens"] = 200_000,
                    ["context_usage_pct"] = 2,
                    ["tools_used"] = new JsonArray { (JsonNode?)JsonValue.Create("read_file") },
                    ["error_count"] = 0,
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-105" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_finished",
                    ["subagent_id"] = subA,
                    ["attempt_id"] = "att-a1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-a",
                    ["status"] = "completed",
                    ["tool_calls"] = 6,
                    ["turns"] = 2,
                    ["duration_ms"] = 42_300,
                    ["tokens_used"] = 9_500,
                    ["output"] = "read 5+3、execute 2+3、思考尾 3 已核对。",
                    ["will_wake"] = false,
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-103" },
            }).ConfigureAwait(false);

            // 4d-2) attempt 生命周期：完成先于 spawn 到达（暂存，spawn 补齐后直接落终态），
            // 随后同一子代理开第二个 attempt；再补一条旧 attempt 的迟到完成，不得覆盖新 attempt 的运行态。
            var subC = "sub_parity_c";
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_finished",
                    ["subagent_id"] = subC,
                    ["attempt_id"] = "att-c1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-c",
                    ["status"] = "completed",
                    ["tool_calls"] = 2,
                    ["turns"] = 1,
                    ["duration_ms"] = 8_600,
                    ["tokens_used"] = 2_100,
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-106" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_spawned",
                    ["subagent_id"] = subC,
                    ["attempt_id"] = "att-c1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-c",
                    ["subagent_type"] = "explore",
                    ["description"] = "迟到完成先暂存、spawn 补齐后落终态",
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-107" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_spawned",
                    ["subagent_id"] = subC,
                    ["attempt_id"] = "att-c2",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-c",
                    ["subagent_type"] = "explore",
                    ["description"] = "重试的第二个 attempt，不应被旧完成覆盖",
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-108" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_finished",
                    ["subagent_id"] = subC,
                    ["attempt_id"] = "att-c1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-c",
                    ["status"] = "failed",
                    ["duration_ms"] = 8_700,
                    ["error"] = "stale replay",
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-109" },
            }).ConfigureAwait(false);

            // 4d-3) 旧 attempt 仍在运行时被新 attempt 接管：旧行按 Grok 的 ApplyNewAttempt → finish_running
            // 收尾（status=superseded，不再计入运行数），旧 attempt 的迟到完成只记账，新 attempt 继续运行。
            var subD = "sub_parity_d";
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_spawned",
                    ["subagent_id"] = subD,
                    ["attempt_id"] = "att-d1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-d",
                    ["subagent_type"] = "explore",
                    ["description"] = "旧 attempt 仍在运行时被接管",
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-110" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_progress",
                    ["subagent_id"] = subD,
                    ["attempt_id"] = "att-d1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-d",
                    ["duration_ms"] = 1_200,
                    ["turn_count"] = 1,
                    ["tool_call_count"] = 1,
                    ["tokens_used"] = 600,
                    ["tools_used"] = new JsonArray { (JsonNode?)JsonValue.Create("read_file") },
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-111" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_spawned",
                    ["subagent_id"] = subD,
                    ["attempt_id"] = "att-d2",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-d",
                    ["subagent_type"] = "explore",
                    ["description"] = "接管后的新 attempt，继续运行",
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-112" },
            }).ConfigureAwait(false);
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "subagent_finished",
                    ["subagent_id"] = subD,
                    ["attempt_id"] = "att-d1",
                    ["parent_session_id"] = SessionId,
                    ["child_session_id"] = "mock-child-d",
                    ["status"] = "failed",
                    ["duration_ms"] = 1_300,
                    ["error"] = "stale replay",
                },
                ["_meta"] = new JsonObject { ["eventId"] = $"{SessionId}-113" },
            }).ConfigureAwait(false);
            await ToolAsync("call_memory_6c", "memory_search", "other", "Memory Search", true,
                new JsonObject { ["query"] = "coax 折叠" }, unit, ct).ConfigureAwait(false);
            await ToolDoneAsync("call_memory_6c", "other", "memory_search",
                "Memory search: \"coax 折叠\"",
                "1. memory/coax.md:10-25  (score: 0.72, global)\n" +
                "2. memory/avalonia.md:3-9  (score: 0.41, workspace)",
                "completed", unit, ct).ConfigureAwait(false);

            // 4e) 长串截断组：12 条 / 30 条连续 Other 工具，走生产 AppendDisplayRow →
            // CollapseTruncation 的扫描路径（不经过探针人工组装）。正文把两段 run 断开。
            for (var i = 0; i < 12; i++)
            {
                var probeId = "call_probe_12_" + i;
                await ToolAsync(probeId, "probe_tick", "other", "Tick", true,
                    new JsonObject { ["i"] = i }, 0, ct).ConfigureAwait(false);
                await ToolDoneAsync(probeId, "other", "probe_tick", "Tick " + i, "tick " + i, "completed", 0, ct)
                    .ConfigureAwait(false);
            }
            foreach (var chunk in Chunk("截断组断点。", 8))
            {
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
                }, unit, ct).ConfigureAwait(false);
            }
            for (var i = 0; i < 30; i++)
            {
                var probeId = "call_probe_30_" + i;
                await ToolAsync(probeId, "probe_tick", "other", "Tick", true,
                    new JsonObject { ["i"] = i }, 0, ct).ConfigureAwait(false);
                await ToolDoneAsync(probeId, "other", "probe_tick", "Tick " + i, "tick " + i, "completed", 0, ct)
                    .ConfigureAwait(false);
            }
            foreach (var chunk in Chunk("截断组样本结束。", 8))
            {
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
                }, unit, ct).ConfigureAwait(false);
            }
            // 4e-2) 大输出（约 78 KB）：超过 64 000 字符的内联上限，「查看全文」入口与浮层才可见。
            var bigBody = string.Join('\n',
                Enumerable.Range(0, 3_000).Select(i => $"line-{i:0000} " + new string('x', 20)));
            await ToolAsync("call_big_output", "run_terminal_command", "execute", "Run", true,
                new JsonObject { ["command"] = "mock large output" }, 0, ct).ConfigureAwait(false);
            await ToolDoneAsync("call_big_output", "execute", "run_terminal_command",
                "Run: mock large output", bigBody, "completed", 0, ct).ConfigureAwait(false);

            // 4e-3) 折叠时序样本：T1 → 思考A → 思考B → T2 → 思考C → T3。
            // 期望折叠态只显示一个组头；展开后组内条目按 Seq 恢复
            // 「T1 → Think(A+B) → T2 → Think(C) → T3」，相邻思考 A/B 合并为一条。
            for (var i = 1; i <= 3; i++)
            {
                var orderId = "call_order_" + i;
                await ToolAsync(orderId, "read_file", "read", "Read", true,
                    new JsonObject { ["target_file"] = NotesFile }, 0, ct).ConfigureAwait(false);
                await ToolDoneAsync(orderId, "read", "read_file", "时序样本 T" + i,
                    "时序样本输出 T" + i, "completed", 0, ct).ConfigureAwait(false);

                // 两段思考之间没有工具：数据层必须把它们合成一条 ThoughtRow。
                var orderThought = i switch
                {
                    1 => "折叠时序样本：第一段思考。折叠时序样本：第二段思考。",
                    2 => "折叠时序样本：第三段思考。",
                    _ => null,
                };
                if (orderThought is null) continue;
                foreach (var chunk in Chunk(orderThought, 6))
                {
                    await UpdateAsync(new JsonObject
                    {
                        ["sessionUpdate"] = "agent_thought_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
                    }, unit, ct).ConfigureAwait(false);
                }
            }

            await ToolAsync("call_probe_tail", "probe_tail", "other", "Tail", true,
                new JsonObject(), 0, ct).ConfigureAwait(false);
            await ToolDoneAsync("call_probe_tail", "other", "probe_tail", "Tail", "tail", "completed", 0, ct)
                .ConfigureAwait(false);

            await UsageAsync(totalTokens * 2 / 3, ct).ConfigureAwait(false);

            // 5) 提问：默认走 elicitation 表单；ask-user 探针改为投递两次原生提问（两种 wire 形态）。
            var askProbe = ReadIntEnv("GROK_MOCK_ASK_USER") ?? ReadIntEnv("COAX_MOCK_ASK_USER") ?? 0;
            var answer = askProbe == 1
                ? await AskUserQuestionsAsync(ct).ConfigureAwait(false)
                : await ElicitAsync(ct).ConfigureAwait(false);

            // 6) 助手正文（流式 markdown）
            var body = BuildAnswer(next, termOut, answer, fail);
            foreach (var chunk in Chunk(body, 8))
            {
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
                }, unit, ct).ConfigureAwait(false);
            }

            await UsageAsync(totalTokens, ct).ConfigureAwait(false);

            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "response_completed",
                    ["usage"] = new JsonObject
                    {
                        ["input_tokens"] = totalTokens - 120,
                        ["output_tokens"] = 118,
                        ["reasoning_tokens"] = 34,
                    },
                },
            }).ConfigureAwait(false);

            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "turn_completed",
                    ["prompt_id"] = promptId,
                    ["stop_reason"] = "end_turn",
                    ["elapsed_ms"] = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
                    ["usage"] = new JsonObject
                    {
                        ["inputTokens"] = totalTokens - 120,
                        ["outputTokens"] = 118,
                        ["totalTokens"] = totalTokens,
                        ["cachedReadTokens"] = 0,
                        ["reasoningTokens"] = 34,
                        ["modelCalls"] = 1,
                        ["numTurns"] = 1,
                    },
                },
            }).ConfigureAwait(false);

            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "session_summary_generated",
                    ["session_summary"] = FirstLine(text),
                },
            }).ConfigureAwait(false);

            await NotifyAsync("_x.ai/session/prompt_complete", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["promptId"] = promptId,
            }).ConfigureAwait(false);

            Reply(id, PromptResult(promptId, "end_turn", totalTokens));
        }
        catch (OperationCanceledException)
        {
            await NotifyAsync("_x.ai/session_notification", new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = new JsonObject { ["sessionUpdate"] = "turn_completed", ["stop_reason"] = "cancelled" },
            }).ConfigureAwait(false);
            Reply(id, PromptResult(promptId, "cancelled", totalTokens));
        }
        catch (Exception ex)
        {
            Log("turn failed: " + ex);
            ReplyError(id, -32603, ex.Message);
        }
        finally
        {
            _turnCts = null;
        }
    }

    /// <summary>从 prompt 文本里提取 <c>[mock-stop:xxx]</c>；未知档位按原文返回，便于测试发现拼错。</summary>
    private static string? MockStopDirective(string text)
    {
        const string marker = "[mock-stop:";
        var at = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var end = text.IndexOf(']', at + marker.Length);
        if (end < 0) return null;
        var value = text[(at + marker.Length)..end].Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>从 prompt 文本里提取 <c>[mock-delay:800]</c>（毫秒）；缺省或非法返回 null。</summary>
    private static int? MockDelayDirective(string text)
    {
        const string marker = "[mock-delay:";
        var at = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var end = text.IndexOf(']', at + marker.Length);
        if (end < 0) return null;
        return int.TryParse(text[(at + marker.Length)..end].Trim(), out var ms) && ms >= 0 ? ms : null;
    }

    private static JsonObject PromptResult(string promptId, string stopReason, int totalTokens) => new()
    {
        ["stopReason"] = stopReason,
        ["_meta"] = new JsonObject
        {
            ["sessionId"] = SessionId,
            ["requestId"] = Guid.NewGuid().ToString(),
            ["promptId"] = promptId,
            ["modelId"] = _model,
            ["usage"] = new JsonObject
            {
                ["inputTokens"] = totalTokens - 120,
                ["outputTokens"] = 118,
                ["totalTokens"] = totalTokens,
                ["reasoningTokens"] = 34,
                ["modelCalls"] = 1,
                ["numTurns"] = 1,
            },
        },
    };

    private static JsonObject PlanEntry(string content, string status, string priority) => new()
    {
        ["content"] = content,
        ["status"] = status,
        ["priority"] = priority,
    };

    private static async Task CommandsAsync(CancellationToken ct)
    {
        string[][] commands =
        [
            ["compact", "压缩会话历史以节省上下文窗口"],
            ["always-approve", "切换自动批准（跳过全部权限确认）"],
            ["flush", "立刻把会话记忆落盘"],
            ["dream", "整理记忆笔记"],
            ["memory", "浏览与管理记忆"],
            ["context", "查看上下文占用与会话统计"],
            ["session-info", "查看会话详情"],
            ["model", "切换模型"],
            ["usage", "查看用量与额度"],
            ["export", "导出会话为 Markdown"],
            ["rules", "查看当前生效的规则"],
            ["skills", "列出可用 skill"],
            ["mcp", "查看 MCP 服务状态"],
            ["agents", "查看 agent 配置"],
            ["diff", "查看本轮文件改动"],
            ["keep", "保留本轮改动"],
            ["undo", "撤销本轮改动"],
            ["help", "列出全部命令"],
        ];

        var arr = new JsonArray();
        foreach (var c in commands)
        {
            arr.Add((JsonNode)new JsonObject { ["name"] = c[0], ["description"] = c[1], ["input"] = null });
        }

        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "available_commands_update",
            ["availableCommands"] = arr,
        }, 0, ct).ConfigureAwait(false);
    }

    /// <summary>[mock-mcp] 展示夹具：真实 use_tool 信封 + MCP rawOutput（含完成帧不带 title/rawInput）。</summary>
    private static async Task RunMcpToolsSceneAsync(int unit, CancellationToken ct)
    {
        foreach (var chunk in Chunk("核对 COAX 注入的 MCP 工具条目展示。", 8))
        {
            await UpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk },
            }, unit, ct).ConfigureAwait(false);
        }

        await McpToolAsync("call_mcp_master_list", "chatacp-master", "worker_list", new JsonObject(),
            """
            {"ok":true,"workspace":"COAX","count":2,"workers":[{"name":"master","role":"master","directory":".","sessionLocalId":"session-1","sessionId":"01a2d40d-2d2e-73e2-a148-afdd6f2d897a","title":"调整亮色主题对比度与可读性","state":"running","busy":true,"queueDepth":0,"lastSummary":"","lastError":""},{"name":"dev0","role":"worker","directory":".vscode/.wci/worktrees/dev0","sessionLocalId":"session-2","sessionId":"01a2d40d-2d2e-73e2-a148-afdd6f2d898b","title":"亮色主题参考调研","state":"listening","busy":false,"queueDepth":0,"lastSummary":"调研完成","lastError":""}]}
            """, failed: false, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_master_send", "chatacp-master", "worker_send",
            new JsonObject
            {
                ["worker"] = "dev0",
                ["message"] = "请检查亮色主题对比度并回报阻塞项",
                ["wait"] = true,
            },
            """
            {"ok":true,"worker":"dev0","delivered":true,"queued":false,"timedOut":false,"state":"listening","summary":"亮色对比度已核对：3 处已修复","lastError":""}
            """, failed: false, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_master_send_err", "chatacp-master", "worker_send",
            new JsonObject
            {
                ["worker"] = "dev9",
                ["message"] = "补发验收结果",
            },
            """
            {"ok":false,"error":"WORKER_NOT_FOUND","message":"没有这个 Worker：dev9"}
            """, failed: true, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_master_wait", "chatacp-master", "worker_wait",
            new JsonObject { ["worker"] = "dev0" },
            """{"ok":false,"timeout":true,"immediate":true}""",
            failed: false, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_todo_list", "chatacp-todo", "todo_list", new JsonObject(),
            """
            {"ok":true,"stats":{"pending":1,"running":0,"paused":0,"review":0,"done":1,"blocked":0,"failed":0,"cancelled":0},"total":2,"nextOffset":null,"items":[{"id":"todo-f8c7e425","title":"优化工具条目输入输出展示","status":"pending","order":1,"attempts":0,"origin":"agent","acceptance":"保留原始 JSON 查看能力","hasChecks":true},{"id":"todo-4825de17","title":"核对亮色主题对比度","status":"done","order":2,"attempts":1,"origin":"manual","acceptance":null,"hasChecks":false}]}
            """, failed: false, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_todo_err", "chatacp-todo", "todo_complete",
            new JsonObject
            {
                ["id"] = "todo-4825de17",
                ["summary"] = "已完成",
                ["evidence"] = new JsonArray { (JsonNode)new JsonObject { ["kind"] = "command", ["command"] = "pwsh -File build.ps1 -Dev -Fast", ["expectExit"] = 0 } },
            },
            """
            {"ok":false,"error":"PERMISSION_REQUIRED","message":"Deferred command execution requires approval and no approval surface is available."}
            """, failed: true, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_context", "chatacp-context", "host_context",
            new JsonObject { ["action"] = "snapshot" },
            """
            {"ok":true,"kind":"coax-desktop","cwd":"D:\\SDK\\COAX","workspace":{"root":"D:\\SDK\\COAX"},"problems":[],"problemsNote":"不挂 LSP：Problems 段恒为空集","memory":{"dir":".vscode/.wci/memory","store":".vscode/.wci/memory/store.json","storeRetired":true,"note":"store.json 已退役；记忆目录检索请用工具 memory_search"}}
            """, failed: false, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_tools_search", "chatacp-tools", "search",
            new JsonObject { ["query"] = "COAX light theme contrast", ["count"] = 2 },
            """
            {"ok":true,"query":"COAX light theme contrast","results":[{"title":"Light theme audit","url":"https://example.com/light-audit","snippet":"Contrast ratios and surface tokens for the COAX desktop theme."},{"title":"ChatACP styling notes","url":"https://example.com/chatacp-styles","snippet":"Tool detail sections and JSON cards."}]}
            """, failed: false, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_tools_memory_empty", "chatacp-tools", "memory_search",
            new JsonObject { ["query"] = "nonexistent-term" },
            """
            {"ok":true,"status":"ok","query":"nonexistent-term","matches":[],"filesScanned":12,"filesMatched":0,"truncated":false,"fallback":false}
            """, failed: false, unit, ct).ConfigureAwait(false);

        var longData = new string('A', 70_000);
        await McpToolAsync("call_mcp_tools_view_image", "chatacp-tools", "view_image",
            new JsonObject { ["path"] = "docs/design/light.png", ["mode"] = "raw" },
            "{\"ok\":true,\"mode\":\"raw\",\"path\":\"docs/design/light.png\",\"dataUri\":\"data:image/png;base64," + longData + "\"}",
            failed: false, unit, ct).ConfigureAwait(false);

        await McpToolAsync("call_mcp_workers_send", "chatacp-workers", "workers",
            new JsonObject
            {
                ["action"] = "send",
                ["id"] = "dev0",
                ["prompt"] = "检查亮色对比度",
            },
            """
            {"ok":true,"workerId":"dev0","duty":"developer","delivered":true,"queued":true,"hint":"回合在后台进行；用 action=wait 或读 .vscode/.wci/host/worker-notifications.jsonl 拿结果"}
            """, failed: false, unit, ct).ConfigureAwait(false);

        // 普通工具对照：一条 read（成批）与一条带 diff 的 write（不参与 MCP 展示改造）。
        await ToolAsync("call_mcp_plain_read", "read_file", "read", "Read", true,
            new JsonObject { ["target_file"] = "desktop/Coax.Desktop/ViewModels/Rows.cs" }, unit, ct).ConfigureAwait(false);
        await ToolDoneAsync("call_mcp_plain_read", "read", "read_file",
            "Read `desktop/Coax.Desktop/ViewModels/Rows.cs`",
            "public sealed partial class ToolRow\n{\n    public string CallId { get; }\n    public string Title { get; set; }\n}\n",
            "completed", unit, ct).ConfigureAwait(false);

        await ToolAsync("call_mcp_plain_edit", "write_file", "edit", "Write", false,
            new JsonObject { ["file_path"] = "mock-mcp-notes.md", ["variant"] = "WriteFile" }, unit, ct).ConfigureAwait(false);
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = "call_mcp_plain_edit",
            ["kind"] = "edit",
            ["title"] = "Write `mock-mcp-notes.md`",
            ["locations"] = new JsonArray { (JsonNode)new JsonObject { ["path"] = "mock-mcp-notes.md" } },
            ["status"] = "completed",
            ["content"] = new JsonArray
            {
                (JsonNode)new JsonObject
                {
                    ["type"] = "diff",
                    ["path"] = "mock-mcp-notes.md",
                    ["oldText"] = "旧行\n",
                    ["newText"] = "新行\n",
                },
            },
            ["_meta"] = new JsonObject { ["x.ai/tool"] = ToolMeta("write_file", "edit", "Write", false) },
        }, unit, ct).ConfigureAwait(false);
    }

    /// <summary>按真实 wire 形状发一次 use_tool MCP 调用：首帧带 tool_input，完成帧只有 rawOutput。</summary>
    private static async Task McpToolAsync(string callId, string server, string tool, JsonObject args,
        string outputJson, bool failed, int unit, CancellationToken ct)
    {
        var fullName = server + "__" + tool;
        var meta = new JsonObject { ["x.ai/tool"] = ToolMeta("use_tool", "use_tool", "Use Tool", false) };
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = callId,
            ["title"] = "use_tool",
            ["rawInput"] = new JsonObject
            {
                ["tool_input"] = args.DeepClone(),
                ["tool_name"] = fullName,
            },
            ["_meta"] = meta.DeepClone(),
        }, unit, ct).ConfigureAwait(false);
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = callId,
            ["kind"] = "other",
            ["title"] = fullName,
            ["locations"] = new JsonArray(),
            ["rawInput"] = new JsonObject
            {
                ["variant"] = "UseTool",
                ["tool_name"] = fullName,
                ["tool_input"] = args.DeepClone(),
            },
            ["_meta"] = meta.DeepClone(),
        }, unit, ct).ConfigureAwait(false);
        var rawOutput = new JsonObject
        {
            ["type"] = "MCP",
            ["tool_name"] = tool,
            ["server_name"] = server,
            ["output"] = new JsonObject { [failed ? "Error" : "OkayOutput"] = outputJson },
        };
        if (failed) rawOutput["is_error"] = true;
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = callId,
            ["status"] = failed ? "failed" : "completed",
            ["rawOutput"] = rawOutput,
        }, unit, ct).ConfigureAwait(false);
    }

    private static async Task FinishMcpSceneTurnAsync(JsonNode id, string text, string promptId,
        int totalTokens, DateTimeOffset started, CancellationToken ct)
    {
        await NotifyAsync("_x.ai/session_notification", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "response_completed",
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = totalTokens - 120,
                    ["output_tokens"] = 118,
                    ["reasoning_tokens"] = 34,
                },
            },
        }).ConfigureAwait(false);
        await NotifyAsync("_x.ai/session_notification", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "turn_completed",
                ["prompt_id"] = promptId,
                ["stop_reason"] = "end_turn",
                ["elapsed_ms"] = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
                ["usage"] = new JsonObject
                {
                    ["inputTokens"] = totalTokens - 120,
                    ["outputTokens"] = 118,
                    ["totalTokens"] = totalTokens,
                    ["cachedReadTokens"] = 0,
                    ["reasoningTokens"] = 34,
                    ["modelCalls"] = 1,
                    ["numTurns"] = 1,
                },
            },
        }).ConfigureAwait(false);
        await NotifyAsync("_x.ai/session_notification", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "session_summary_generated",
                ["session_summary"] = FirstLine(text),
            },
        }).ConfigureAwait(false);
        await NotifyAsync("_x.ai/session/prompt_complete", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["promptId"] = promptId,
        }).ConfigureAwait(false);
        Reply(id, PromptResult(promptId, "end_turn", totalTokens));
    }

    private static async Task ToolAsync(string callId, string name, string kind, string label, bool readOnly,
        JsonObject input, int unit, CancellationToken ct)
    {
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = callId,
            ["title"] = name,
            ["rawInput"] = input.DeepClone(),
            ["_meta"] = new JsonObject { ["x.ai/tool"] = ToolMeta(name, kind, label, readOnly) },
        }, unit, ct).ConfigureAwait(false);

        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = callId,
            ["kind"] = kind,
            ["title"] = label + " `" + (Str(input, "target_file") ?? Str(input, "file_path") ?? "") + "`",
            ["status"] = "in_progress",
            ["rawInput"] = input.DeepClone(),
            ["_meta"] = new JsonObject { ["x.ai/tool"] = ToolMeta(name, kind, label, readOnly) },
        }, unit, ct).ConfigureAwait(false);
    }

    private static async Task ToolDoneAsync(string callId, string kind, string name, string title,
        string output, string status, int unit, CancellationToken ct)
    {
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = callId,
            ["kind"] = kind,
            ["title"] = title,
            ["status"] = status,
            ["content"] = new JsonArray
            {
                (JsonNode)new JsonObject { ["type"] = "text", ["text"] = output },
            },
            ["_meta"] = new JsonObject { ["x.ai/tool"] = ToolMeta(name, kind, name, false) },
        }, unit, ct).ConfigureAwait(false);
    }

    private static JsonObject ToolMeta(string name, string kind, string label, bool readOnly) => new()
    {
        ["version"] = 1,
        ["name"] = name,
        ["kind"] = kind,
        ["namespace"] = "grok_build",
        ["label"] = label,
        ["read_only"] = readOnly,
    };

    private static async Task<string> RunTerminalAsync(CancellationToken ct)
    {
        var created = await ReverseAsync("terminal/create", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["command"] = "echo COAX-MOCK-TERMINAL-OK",
            ["env"] = new JsonArray
            {
                (JsonNode)new JsonObject { ["name"] = "GROK_SESSION_ID", ["value"] = SessionId },
                (JsonNode)new JsonObject { ["name"] = "CI", ["value"] = "true" },
            },
        }, ct).ConfigureAwait(false);

        var terminalId = created is null ? null : Str(created, "terminalId");
        if (terminalId is null) return "(终端创建失败)";

        await ReverseAsync("terminal/wait_for_exit", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["terminalId"] = terminalId,
        }, ct).ConfigureAwait(false);

        var output = await ReverseAsync("terminal/output", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["terminalId"] = terminalId,
        }, ct).ConfigureAwait(false);

        await ReverseAsync("terminal/release", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["terminalId"] = terminalId,
        }, ct).ConfigureAwait(false);

        return output is null ? "(无输出)" : Str(output, "output") ?? "(无输出)";
    }

    /// <summary>
    /// 调宿主工具桥（<c>POST /call</c>，Bearer token）。配置优先取环境变量
    /// <c>COAX_HOST_BRIDGE</c>，否则按 <c>host-bridge.coax.json</c> → <c>host-bridge.json</c> 找。
    /// 桥没起（空工作区 / 未建运行时）时返回 null，模拟 agent 不因此失败。
    /// </summary>
    private static async Task<JsonObject?> HostToolAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        try
        {
            var configPath = Environment.GetEnvironmentVariable("COAX_HOST_BRIDGE");
            if (string.IsNullOrEmpty(configPath))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (var candidate in new[]
                {
                    Path.Combine(home, ".chatacp", "host-bridge.coax.json"),
                    Path.Combine(home, ".chatacp", "host-bridge.json"),
                })
                {
                    if (File.Exists(candidate)) { configPath = candidate; break; }
                }
            }
            if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath)) return null;
            var config = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            var url = config?["url"]?.GetValue<string>();
            var token = config?["token"]?.GetValue<string>();
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token)) return null;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            using var request = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/call");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(
                new JsonObject { ["name"] = name, ["arguments"] = arguments }.ToJsonString(),
                Encoding.UTF8, "application/json");
            var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<bool> PermissionAsync(CancellationToken ct)
    {
        var result = await ReverseAsync("session/request_permission", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["toolCall"] = new JsonObject
            {
                ["toolCallId"] = "call_delete_4",
                ["title"] = "删除过期的 mock-obsolete.log",
                ["kind"] = "delete",
                ["status"] = "pending",
            },
            ["options"] = new JsonArray
            {
                (JsonNode)new JsonObject { ["optionId"] = "allow_once", ["name"] = "本次允许", ["kind"] = "allow_once" },
                (JsonNode)new JsonObject { ["optionId"] = "allow_always", ["name"] = "始终允许", ["kind"] = "allow_always" },
                (JsonNode)new JsonObject { ["optionId"] = "reject_once", ["name"] = "拒绝", ["kind"] = "reject_once" },
            },
        }, ct).ConfigureAwait(false);

        var outcome = result?["outcome"];
        var kind = outcome is null ? null : Str(outcome, "outcome");
        return kind == "selected";
    }

    /// <summary>
    /// 原生 <c>ask_user_question</c> 取证（<c>GROK_MOCK_ASK_USER=1</c>）：网关包裹
    /// <c>_x.ai/ask_user_question</c> 与平铺 <c>x.ai/ask_user_question</c> 各投递一次，
    /// 把回包 outcome / 答案写进正文供探针断言（<c>ask_wrapped=accepted/UI</c> 形）。
    /// </summary>
    private static async Task<string> AskUserQuestionsAsync(CancellationToken ct)
    {
        var wrapped = await AskUserOnceAsync("_x.ai/ask_user_question", "wrapped", "Which scope?", ct)
            .ConfigureAwait(false);
        var flat = await AskUserOnceAsync("x.ai/ask_user_question", "flat", "Which scope (flat)?", ct)
            .ConfigureAwait(false);
        return wrapped + "; " + flat;
    }

    private static async Task<string> AskUserOnceAsync(string method, string tag, string question, CancellationToken ct)
    {
        var inner = new JsonObject
        {
            ["sessionId"] = SessionId,
            ["toolCallId"] = "call_ask_" + tag,
            ["mode"] = "default",
            ["questions"] = new JsonArray(
                new JsonObject
                {
                    ["question"] = question,
                    ["multiSelect"] = false,
                    ["options"] = new JsonArray(
                        new JsonObject { ["label"] = "UI", ["description"] = "render only", ["preview"] = "preview-ui" },
                        new JsonObject { ["label"] = "Core", ["description"] = "session + bridge" }),
                }),
        };
        // 真实 grok 走网关包裹（顶层方法带 `_`，真实方法名与参数嵌在 params 里）。
        var request = method.StartsWith('_')
            ? new JsonObject { ["method"] = "x.ai/ask_user_question", ["params"] = inner }
            : inner;
        var result = await ReverseAsync(method, request, ct).ConfigureAwait(false);
        var outcome = result is null ? "(null)" : Str(result, "outcome") ?? "(missing outcome)";
        var label = result?["answers"] is JsonObject answers
                    && answers[question] is JsonArray list
                    && list.Count > 0
                    && list[0] is JsonValue value
                    && value.TryGetValue<string>(out var text)
            ? text
            : "";
        return $"ask_{tag}={outcome}/{label}";
    }

    private static async Task<string> ElicitAsync(CancellationToken ct)
    {
        var result = await ReverseAsync("elicitation/create", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["message"] = "补充说明要写进 mock-notes.md，请确认两处：",
            ["mode"] = "form",
            ["requestedSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["detail"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["title"] = "写进笔记的要点",
                        ["description"] = "任意文本，会作为一行追加",
                    },
                    ["scope"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["title"] = "适用范围",
                        ["oneOf"] = new JsonArray
                        {
                            (JsonNode)new JsonObject { ["const"] = "ui", ["title"] = "仅界面", ["description"] = "只改渲染层" },
                            (JsonNode)new JsonObject { ["const"] = "core", ["title"] = "含内核", ["description"] = "会话与桥一起改" },
                            (JsonNode)new JsonObject { ["const"] = "all", ["title"] = "全量", ["description"] = "含打包与验收" },
                        },
                    },
                },
                ["required"] = new JsonArray("detail"),
            },
        }, ct).ConfigureAwait(false);

        var action = result is null ? "cancel" : Str(result, "action") ?? "cancel";
        if (action != "accept") return "（提问未作答：" + action + "）";
        var content = result?["content"] as JsonObject;
        var detail = content is null ? "" : Str(content, "detail") ?? "";
        var scope = content is null ? "" : Str(content, "scope") ?? "";
        return $"要点「{detail}」，范围 {scope}";
    }

    private static string BuildAnswer(string written, string terminal, string answer, bool fail)
    {
        var sb = new StringBuilder();
        sb.Append("**模拟回合完成。** 本轮把会话面逐项走了一遍：\n\n");
        sb.Append("1. 反向读 `fs/read_text_file` → 工具行 `read_file`\n");
        sb.Append("2. 反向写 `fs/write_text_file` → 变更条出现一条待 Keep/Undo 的记录\n");
        sb.Append("3. 反向终端 `terminal/create` → `wait_for_exit` → `output` → `release`\n");
        sb.Append("4. `session/request_permission` → 权限卡（自动批准档位下记录结果）\n");
        sb.Append("5. `elicitation/create` → 提问表单，答案：" + answer + "\n\n");
        sb.Append("终端回显：\n\n```text\n").Append(terminal.Trim()).Append("\n```\n\n");
        sb.Append("写入 `").Append(NotesFile).Append("` 的内容：\n\n```markdown\n");
        sb.Append(Truncate(written, 320)).Append("\n```\n");
        // 已知语言的围栏用于取证气泡内的 token 配色（关键字 / 字符串 / 注释 / 数字各取一个）。
        sb.Append("\n重试握手（TypeScript）：\n\n```ts\n");
        sb.Append("// 会话重连：最多 3 次，间隔递增\nexport const retryDelays = [200, 400, 800];\n");
        sb.Append("function replay(id: string): Promise<void> { return connect(id, retryDelays.length); }\n```\n");
        if (fail)
        {
            sb.Append("\n> 本回合按关键字 `error` 触发失败分支：终端工具返回码非 0，已标红。\n");
        }
        sb.Append("\n未验证项：真实 grok 的字段漂移需在最终阶段跑一次真机对照。");
        return sb.ToString();
    }

    // ───────────────────────────── 传输原语 ─────────────────────────────

    private static void Send(JsonObject message)
    {
        lock (Gate)
        {
            _out.Write(message.ToJsonString());
            _out.Write('\n');
            _out.Flush();
        }
    }

    private static void Reply(JsonNode id, JsonObject result) => Send(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id.DeepClone(),
        ["result"] = result,
    });

    private static void ReplyError(JsonNode id, int code, string message) => Send(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    });

    private static Task NotifyAsync(string method, JsonObject p)
    {
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p });
        return Task.CompletedTask;
    }

    /// <summary>
    /// 一轮的累计 token 上报。形状对齐别的 `session/update`：<c>{sessionUpdate:"usage_update",totalTokens}</c>。
    /// </summary>
    private static Task UsageAsync(int total, CancellationToken ct) =>
        UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "usage_update",
            ["totalTokens"] = total,
            ["inputTokens"] = Math.Max(0, total - 120),
            ["outputTokens"] = 118,
        }, 0, ct);

    /// <summary>
    /// session/load 的历史回放：一条提问、一条思考、三段正文。
    /// 真实 agent 会按原顺序把历史 update 推回来，桌面端的回放 / 收尾 / 行数断言都依赖这条路径。
    /// </summary>
    private static async Task ReplayHistoryAsync()
    {
        var ct = CancellationToken.None;
        // V2.5 取证：COAX_MOCK_HISTORY=N（或会话 id 以 000000000225 结尾）时回放 N 轮长历史，
        // 用来验证首屏分页窗口与「加载更早」的翻倍行为。ACP agent 的环境是服务端裁剪过的，
        // 所以探针同时支持按会话 id 触发。
        // ACP 拉起 agent 时按白名单过滤宿主 env（EnvSanitize），COAX_ 前缀不继承；
        // GROK_ 前缀会透传，所以同一开关同时认 GROK_ 别名，长历史 soak 才能从宿主进程传进来。
        var longTurns = ReadIntEnv("COAX_MOCK_HISTORY") ?? ReadIntEnv("GROK_MOCK_HISTORY") ?? 0;
        if (longTurns <= 0 && SessionId.EndsWith("000000000225", StringComparison.Ordinal)) longTurns = 3000;
        if (longTurns > 0)
        {
            // 大历史字节压测：每轮回答补 COAX_MOCK_HISTORY_CHARS 个字符，
            // 覆盖「行数没到上限、正文总量先超」的裁剪路径。
            var padChars = Math.Clamp(
                ReadIntEnv("COAX_MOCK_HISTORY_CHARS") ?? ReadIntEnv("GROK_MOCK_HISTORY_CHARS") ?? 0,
                0, 200_000);
            // 诊断开关：每条 update 之间停一会儿，便于对正在回放的实例做堆取样 / gcdump。
            var delayMs = Math.Clamp(
                ReadIntEnv("COAX_MOCK_HISTORY_DELAY_MS") ?? ReadIntEnv("GROK_MOCK_HISTORY_DELAY_MS") ?? 0,
                0, 200);
            var padding = padChars > 0 ? new string('x', padChars) : "";
            for (var t = 0; t < longTurns; t++)
            {
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "user_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"历史长会话：第 {t + 1} 轮提问" },
                }, delayMs, ct).ConfigureAwait(false);
                await UpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"历史长会话第 {t + 1} 轮回答。" + padding },
                }, delayMs, ct).ConfigureAwait(false);
            }
            return;
        }
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "历史回放：上一轮的提问" },
        }, 0, ct).ConfigureAwait(false);
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "agent_thought_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "历史回放：先看一眼上下文。" },
        }, 20, ct).ConfigureAwait(false);
        for (var i = 1; i <= 3; i++)
        {
            await UpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"历史回放第 {i} 段。" },
            }, 20, ct).ConfigureAwait(false);
        }
        // 回放的最后一段是思考：FinishReplay 的收尾要把它套成粘性结束态（Grok 的 load 后全部收起）。
        // 没有这条尾巴，回放收尾的 FinishReplayThought 永远走不到。
        await UpdateAsync(new JsonObject
        {
            ["sessionUpdate"] = "agent_thought_chunk",
            ["content"] = new JsonObject
            {
                ["type"] = "text",
                ["text"] = "历史回放：最后一段思考，回放结束时应当按粘性态收起。",
            },
        }, 20, ct).ConfigureAwait(false);
    }

    private static async Task UpdateAsync(JsonObject update, int delayMs, CancellationToken ct)
    {
        if (delayMs > 0) await Task.Delay(delayMs, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = SessionId,
                ["update"] = update,
                ["_meta"] = new JsonObject
                {
                    ["totalTokens"] = 24_000 + _turns * 41,
                    ["updateType"] = Str(update, "sessionUpdate") ?? "",
                    ["promptId"] = "",
                },
            },
        });
    }

    /// <summary>
    /// 子代理子会话的 session/update：<c>sessionId</c> 是 child_session_id（不是父会话）。
    /// 桌面端只应把它路由进子代理卡片（C1），主会话流与档案都不得出现这些正文。
    /// </summary>
    private static Task ChildUpdateAsync(string childSessionId, JsonObject update)
    {
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = childSessionId,
                ["update"] = update,
                ["_meta"] = new JsonObject { ["updateType"] = Str(update, "sessionUpdate") ?? "" },
            },
        });
        return Task.CompletedTask;
    }

    private static async Task<JsonNode?> ReverseAsync(string method, JsonObject p, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id;
        lock (Gate) { id = ++_nextId; Waiting[id] = tcs; }

        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p });

        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        var timeout = Task.Delay(TimeSpan.FromSeconds(60), ct);
        var done = await Task.WhenAny(tcs.Task, timeout).ConfigureAwait(false);
        if (done != tcs.Task)
        {
            lock (Gate) { Waiting.Remove(id); }
            Log($"reverse timeout: {method}");
            return null;
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    // ───────────────────────────── 小工具 ─────────────────────────────

    private static IEnumerable<string> Chunk(string text, int parts)
    {
        if (text.Length == 0) yield break;
        var size = Math.Max(1, (int)Math.Ceiling(text.Length / (double)Math.Max(1, parts)));
        for (var i = 0; i < text.Length; i += size)
        {
            yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }

    private static string Absolute(string relative) =>
        Path.IsPathRooted(relative) ? relative : Path.GetFullPath(Path.Combine(_cwd, relative));

    /// <summary>反向 fs 关闭时的本地落盘：真实 agent 走自己的文件工具，mock 用这段保持同构。</summary>
    private static bool WriteLocal(string relative, string content)
    {
        try
        {
            File.WriteAllText(Absolute(relative), content);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ReadLocal(string relative)
    {
        try
        {
            var path = Absolute(relative);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length == 0 ? "(空提示)" : Truncate(line, 48);
    }

    /// <summary>读整数环境变量；缺失或非法返回 null（长历史压测开关用）。</summary>
    private static int? ReadIntEnv(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : null;

    private static string? Str(JsonNode? node, string key)
    {
        if (node is JsonObject o && o[key] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    private static void Log(string message)
    {
        try { Console.Error.WriteLine("[mock] " + message); }
        catch { /* stderr 已关闭 */ }
    }
}
