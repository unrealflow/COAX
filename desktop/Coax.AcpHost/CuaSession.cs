using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;

namespace Coax.AcpHost;

/// <summary>
/// dsh-cua 的 HTTP 中转（MCP Streamable HTTP → dsh stdio）。
/// <para>
/// 目的：dsh-cua 不再由 agent / Grok leader 以 stdio 方式常驻拉起，而是由 ACP 宿主在
/// <c>tools/call</c> 真正到来时才启动，并持有子进程生命周期：
/// </para>
/// <list type="bullet">
/// <item><c>initialize</c> / <c>tools/list</c> 用缓存应答，不在会话建立时启动 dsh-cua；</item>
/// <item><c>tools/call</c> 才向桌面进程要当前工作区配置（launcher / args / cwd / env）并按需启动；</item>
/// <item>子进程被 dsh 更新器直接结束后不会自动回拉，下一次 <c>tools/call</c> 检测到进程已死再重新启动。</item>
/// </list>
/// </summary>
internal static class CuaSession
{
    public const string Path = "/mcp/cua";

    private const string ProtocolVersion = "2025-06-18";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan ConfigTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(12);

    private static readonly SemaphoreSlim CallGate = new(1, 1);
    private static readonly object StateLock = new();
    private static Child? _child;
    private static int _nextId = 100;

    // 与实机 dsh 0.3.0-rc.3 的 initialize 应答逐字一致（探针 2026-12-18 抓取）。
    private const string InitializeJson = """
        {"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":false}},"serverInfo":{"name":"dsh_cua","version":"0.3.0-rc.3"},"instructions":"DeepSeek Harness Computer Use: observe and operate desktop applications on this machine. Start every conversation by calling cua_get_api_reference: it returns the complete cua API reference, and programs written without it guess the API wrong. Then call cua_run_code with a TypeScript program that uses the global cua object; program state persists across calls on this connection. A call may ask the user for application or pointer consent before it proceeds. Call cua_reset to discard program state."}
        """;

    // 与实机 dsh 0.3.0-rc.3 的 tools/list 应答逐字一致：会话建立时缓存应答，避免为列工具拉起进程。
    private const string ToolsListJson = """
        {
          "tools": [
            {
              "name": "cua_get_api_reference",
              "title": "Computer use API reference",
              "description": "Return the complete `cua` API reference that every cua_run_code program must follow: methods, signatures, and operating rules. Call it before the first cua_run_code program of a conversation, and again whenever the reference is no longer in your context or a program fails on an unknown `cua` method. It only reads: nothing on the desktop or in the program environment changes.",
              "inputSchema": {
                "type": "object",
                "properties": {}
              },
              "annotations": {
                "readOnlyHint": true,
                "destructiveHint": false,
                "idempotentHint": true,
                "openWorldHint": false
              }
            },
            {
              "name": "cua_run_code",
              "title": "Computer use program",
              "description": "Run a TypeScript program to observe and operate desktop applications. The global cua object is ready to use; retain application and window objects across calls. Call other session tools directly outside cua_run_code. Use inspect(...values) to display selected text and images. The program contains TypeScript REPL statements; only erasable syntax is accepted, with no enum or namespaces. Type annotations are advisory. Top-level declarations and await are supported; top-level return is not supported. Use inspect(...values) to display output. Do not use console. Use the raw form of a template literal only for short text whose backslashes must stay exactly as written, such as a regular expression; write other text, in particular file contents and commands, as ordinary strings. Write file contents as an array of quoted strings, one line each, joined with newlines; never as one template literal. The program runs in strict mode: assigning an undeclared name throws, so use globalThis for intentional globals; eval and new Function are unavailable. Variables, functions, and imported modules remain in memory for this Agent across calls. Each call runs one program in its own top-level scope. Its top-level let, const, var, class, and function declarations, and the names it received from earlier programs, are copied into the top-level scope of later programs: later programs receive copies of these variables, not references to them, so an object they hold is still shared. In one program, either use a copied name or declare it again; do not declare a name and also use its copied value. Assigning to a copied name, even one declared with const, changes only this program's copy, which later programs receive. Do not declare var inside blocks; a block-level var changes which value later programs copy. Functions and still-running code from earlier programs keep the values they captured, and assignments they make later are not copied; keep shared mutable state in objects. If a program fails before a declaration of an existing name finishes, later programs keep that name's earlier value. Use await import(...) for modules; require and module are unavailable. Relative import specifiers resolve from the working directory of this environment's first program, while process.cwd() and relative file paths follow each program's working directory. Direct filesystem access follows the environment's launch-time sandbox policy; process.env starts empty. Timeout and cancellation results say whether retained variables were preserved or cleared. Restart, sandbox changes, or process failure clears them. Recreate missing variables and resources; conversation history does not restore state. Earlier mutations and tool effects are not rolled back. Approved sandbox escalations use a fresh environment and discard its variables afterward. Await tools and cleanup before the program ends; unfinished tools reject. After completion, timeout, or cancellation, new tool calls are rejected and captured output is discarded; background work may still change state. Await child-process completion before the program ends; raw output belongs to the active evaluation. Each program starts in the Session's current directory. Running programs keep their initial directory. A sandbox escalation approves this complete program for one execution only. Nested tools retain their own policies and approvals. Request wider access only after evidence of a denial. Earlier effects may already have completed: inspect them before explicitly retrying. Programs are never replayed automatically.",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "code": {
                    "type": "string",
                    "description": "The TypeScript program to execute, following this tool's execution instructions."
                  },
                  "description": {
                    "type": "string",
                    "description": "Clear, concise description of what this program does in active voice, 5-10 words (shown in the UI). Examples: \"Count TODO markers across packages\"; \"Read failing test and its fixture\"; \"Rename config key in every cordis.yml\"."
                  },
                  "timeoutMs": {
                    "type": "number",
                    "description": "Positive elapsed-time budget in milliseconds, including nested tool and approval waits. Default 120000; capped at 600000. Zero does not disable the deadline."
                  }
                },
                "required": [
                  "code",
                  "description"
                ]
              },
              "annotations": {
                "readOnlyHint": false,
                "destructiveHint": true,
                "idempotentHint": false,
                "openWorldHint": true
              }
            },
            {
              "name": "cua_reset",
              "title": "Reset computer use program state",
              "description": "Discard the program environment of this connection: every variable, import, and application or window object held by earlier cua_run_code calls. A running cua_run_code program is cancelled. Application access grants and the desktop applications themselves are unaffected; the next cua_run_code call starts a fresh environment. Use it when the environment has become unusable or its retained state must not carry into the next task.",
              "inputSchema": {
                "type": "object",
                "properties": {}
              },
              "annotations": {
                "readOnlyHint": false,
                "destructiveHint": false,
                "idempotentHint": true,
                "openWorldHint": false
              }
            }
          ]
        }
        """;

    /// <summary>处理一条 JSON-RPC 消息；通知返回 null。</summary>
    public static async Task<JsonNode?> HandleMessageAsync(JsonObject message, string pipeName, string token,
        CancellationToken ct)
    {
        var method = (string?)message["method"] ?? "";
        var id = message["id"]?.DeepClone();
        var hasId = message.ContainsKey("id");

        switch (method)
        {
            case "initialize":
                return Result(id, JsonNode.Parse(InitializeJson)!.AsObject());

            case "notifications/initialized":
            case "notifications/cancelled":
                return null;

            case "ping":
                return Result(id, new JsonObject());

            case "tools/list":
                return Result(id, JsonNode.Parse(ToolsListJson)!.AsObject());

            case "tools/call":
                if (!hasId) return null;
                return await HandleToolsCallAsync(message, id, pipeName, token, ct).ConfigureAwait(false);

            case "resources/list":
                return Result(id, new JsonObject { ["resources"] = new JsonArray() });

            case "prompts/list":
                return Result(id, new JsonObject { ["prompts"] = new JsonArray() });

            default:
                if (!hasId) return null;
                return Error(id, -32601, "method not found: " + method);
        }
    }

    /// <summary>ACP 宿主退出前收掉 dsh-cua 子进程（强制退出由 JobObject kill-on-close 兜底）。</summary>
    public static void Shutdown()
    {
        Child? child;
        lock (StateLock)
        {
            child = _child;
            _child = null;
        }
        child?.KillAndDispose("acp host shutting down");
    }

    private static async Task<JsonObject> HandleToolsCallAsync(JsonObject message, JsonNode? id,
        string pipeName, string token, CancellationToken ct)
    {
        await CallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (config, error) = await FetchConfigAsync(pipeName, token, ct).ConfigureAwait(false);
            if (config is null)
            {
                // 桌面侧关闭了计算机操作 / 没探测到安装：把已有子进程收掉，避免白占安装目录。
                DropCurrentChild(error ?? "dsh-cua 不可用");
                return ToolError(id, error ?? "dsh-cua 不可用");
            }

            Child child;
            try
            {
                child = await EnsureChildAsync(config, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[cua] start failed: " + ex.Message);
                return ToolError(id, "dsh-cua 启动失败：" + ex.Message);
            }

            var requestId = Interlocked.Increment(ref _nextId);
            var outgoing = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = requestId,
                ["method"] = "tools/call",
            };
            if (message["params"] is { } parms) outgoing["params"] = parms.DeepClone();

            JsonObject? response;
            try
            {
                response = await child.RequestAsync(outgoing, requestId, CallTimeout, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                KillChild(child, "call failed: " + ex.Message);
                return ToolError(id, ex.Message);
            }

            if (response is null) return ToolError(id, "dsh-cua 无响应");
            if (response["error"] is { } err)
            {
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = err.DeepClone(),
                };
            }
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = response["result"]?.DeepClone() ?? new JsonObject(),
            };
        }
        finally
        {
            CallGate.Release();
        }
    }

    private static async Task<Child> EnsureChildAsync(CuaConfig config, CancellationToken ct)
    {
        var signature = config.Signature();
        Child? existing;
        lock (StateLock) existing = _child;
        if (existing is { IsAlive: true } && string.Equals(existing.Signature, signature, StringComparison.Ordinal))
            return existing;
        if (existing is not null) KillChild(existing, "dsh-cua 配置变更或进程已退出");

        var env = EnvSanitize.SanitizeProcessEnv();
        foreach (var kv in config.Env) env[kv.Key] = kv.Value;
        var agent = AgentSpawn.Spawn(new AgentSpawnRequest
        {
            Command = config.Launcher,
            Args = config.Args,
            Cwd = config.Cwd,
            Env = env,
            Log = line => Console.Error.WriteLine("[cua] " + line),
        });

        var child = new Child(agent, signature);
        lock (StateLock) _child = child;
        try
        {
            var init = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "coax-acp-host",
                        ["version"] = "1.0.0",
                    },
                },
            };
            var reply = await child.RequestAsync(init, 1, InitializeTimeout, ct).ConfigureAwait(false);
            if (reply?["error"] is { } error)
                throw new InvalidOperationException("initialize error: " + error.ToJsonString());
            if (reply?["result"] is null)
                throw new InvalidOperationException("initialize returned no result");
            child.Notify(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
            Console.Error.WriteLine($"[cua] started pid={agent.Pid}");
            return child;
        }
        catch (Exception)
        {
            KillChild(child, "initialize failed");
            throw;
        }
    }

    private static void KillChild(Child child, string reason)
    {
        lock (StateLock)
        {
            if (ReferenceEquals(_child, child)) _child = null;
        }
        child.KillAndDispose(reason);
    }

    private static void DropCurrentChild(string reason)
    {
        Child? child;
        lock (StateLock)
        {
            child = _child;
            _child = null;
        }
        child?.KillAndDispose(reason);
    }

    private static async Task<(CuaConfig? Config, string? Error)> FetchConfigAsync(string pipeName,
        string token, CancellationToken ct)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(2000, ct).ConfigureAwait(false);
            using var reader = new StreamReader(client, Utf8NoBom,
                detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
            using var writer = new StreamWriter(client, Utf8NoBom, bufferSize: 64 * 1024, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
            await writer.WriteLineAsync(new JsonObject { ["coax"] = "cua.config", ["token"] = token }
                .ToJsonString()).ConfigureAwait(false);
            var line = await reader.ReadLineAsync(ct).AsTask().WaitAsync(ConfigTimeout, ct).ConfigureAwait(false);
            if (line is null) return (null, "cua config unavailable");
            var reply = JsonNode.Parse(line) as JsonObject;
            if ((bool?)reply?["ok"] != true)
                return (null, (string?)reply?["error"] ?? "cua config unavailable");
            var config = CuaConfig.Parse(reply["config"] as JsonObject);
            return config is null ? (null, "cua config invalid") : (config, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, "cua config failed: " + ex.Message);
        }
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

    private static JsonObject ToolError(JsonNode? id, string message) => Result(id, new JsonObject
    {
        ["content"] = new JsonArray
        {
            (JsonNode)new JsonObject { ["type"] = "text", ["text"] = message },
        },
        ["isError"] = true,
    });

    private sealed record CuaConfig(
        string Launcher, IReadOnlyList<string> Args, string Cwd, IReadOnlyDictionary<string, string> Env)
    {
        public static CuaConfig? Parse(JsonObject? node)
        {
            if (node is null) return null;
            var launcher = (string?)node["launcher"];
            if (string.IsNullOrWhiteSpace(launcher)) return null;
            var cwd = (string?)node["cwd"];
            if (string.IsNullOrWhiteSpace(cwd)) return null;
            var args = new List<string>();
            if (node["args"] is JsonArray array)
                foreach (var arg in array) args.Add((string?)arg ?? "");
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (node["env"] is JsonObject envNode)
                foreach (var kv in envNode)
                    if ((string?)kv.Value is { } value) env[kv.Key] = value;
            return new CuaConfig(launcher, args, cwd, env);
        }

        public string Signature()
        {
            var sb = new StringBuilder();
            sb.Append(Launcher).Append('\n').Append(Cwd).Append('\n');
            foreach (var arg in Args) sb.Append(arg).Append('\n');
            sb.Append('\n');
            foreach (var kv in Env.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            return sb.ToString();
        }
    }

    private sealed class Child
    {
        private readonly SpawnedAgent _agent;
        private readonly StreamWriter _stdin;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
        private readonly object _writeLock = new();
        private int _dead;
        private int _disposed;

        public Child(SpawnedAgent agent, string signature)
        {
            _agent = agent;
            Signature = signature;
            _stdin = new StreamWriter(agent.Stdin, Utf8NoBom) { AutoFlush = true, NewLine = "\n" };
            var stdout = agent.Stdout;
            _ = Task.Run(() => ReadLoopAsync(stdout));
            _ = Task.Run(() => DrainStderrAsync(agent.Stderr));
            _ = Task.Run(async () =>
            {
                int? code = null;
                try { code = await agent.WaitForExitAsync().ConfigureAwait(false); }
                catch (Exception) { /* 退出竞态 */ }
                MarkDead("dsh-cua 进程已退出" + (code is null ? "" : $"（退出码 {code}）") +
                         "；下次调用会重新启动");
                DisposeHandles();
            });
        }

        public string Signature { get; }

        public bool IsAlive => Volatile.Read(ref _dead) == 0;

        public async Task<JsonObject> RequestAsync(JsonObject message, int id, TimeSpan timeout,
            CancellationToken ct)
        {
            if (!IsAlive) throw new InvalidOperationException("dsh-cua 进程未运行");
            var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            try
            {
                Notify(message);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);
                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"dsh-cua 响应超时（{timeout.TotalSeconds:0}s）");
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        public void Notify(JsonObject message)
        {
            var line = message.ToJsonString();
            lock (_writeLock)
            {
                _stdin.WriteLine(line);
            }
        }

        public void KillAndDispose(string reason)
        {
            MarkDead(reason);
            try { _agent.KillTree(line => Console.Error.WriteLine("[cua] " + line)); }
            catch (Exception ex) { Console.Error.WriteLine("[cua] kill failed: " + ex.Message); }
            try { _stdin.Dispose(); } catch (Exception) { /* 已关 */ }
        }

        private async Task ReadLoopAsync(Stream stdout)
        {
            try
            {
                using var reader = new StreamReader(stdout, Utf8NoBom,
                    detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024);
                while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                {
                    if (line.Length == 0) continue;
                    JsonObject? message;
                    try { message = JsonNode.Parse(line) as JsonObject; }
                    catch (Exception) { continue; }
                    if (message is null) continue;
                    if (message["id"] is JsonValue idValue && idValue.TryGetValue<int>(out var id) &&
                        _pending.TryRemove(id, out var tcs))
                    {
                        tcs.TrySetResult(message);
                    }
                }
            }
            catch (Exception)
            {
                // 进程退出或句柄释放：由退出看门狗 / MarkDead 统一收尾。
            }
            finally
            {
                MarkDead("dsh-cua 进程已退出；下次调用会重新启动");
            }
        }

        private static async Task DrainStderrAsync(Stream stderr)
        {
            try
            {
                using var reader = new StreamReader(stderr, Utf8NoBom,
                    detectEncodingFromByteOrderMarks: false);
                while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                    Console.Error.WriteLine("[cua:err] " + line);
            }
            catch (Exception) { /* 进程退出 */ }
        }

        private void MarkDead(string reason)
        {
            if (Interlocked.Exchange(ref _dead, 1) != 0) return;
            foreach (var kv in _pending)
                if (_pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(new InvalidOperationException(reason));
        }

        private void DisposeHandles()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _stdin.Dispose(); } catch (Exception) { /* 已关 */ }
            try { _agent.Dispose(); } catch (Exception) { /* 已释放 */ }
        }
    }
}
