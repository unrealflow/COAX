using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>AgentManager 构造参数（供测试/内部构建 mcpServers 用）。</summary>
public sealed class McpServersBuildArgs
{
    public required AgentEntry Entry { get; set; }
    public required string Cwd { get; set; }
    public required string McpDir { get; set; }
    public string? WorkersMcpScript { get; set; }
    public bool WorkersEnabled { get; set; }
    public string InjectMcpToWorkers { get; set; } = "readonly";
    public string? WorkersToolName { get; set; }
    public required string WorkerId { get; set; }
    public string? ServerBaseUrl { get; set; }
    public string? ServerSecret { get; set; }
    public string? BridgeUrl { get; set; }
    public string? BridgeToken { get; set; }
}

/// <summary>
/// ACP agent 进程管理器（agent.ts 的 server 版收敛，1 session : 1 进程）：
/// spawn 链（preStartScript → spawn → initialize）+ session/new（mcpServers 注入
/// 设计文档 §5.3）+ session/prompt（无墙钟超时）+ cancel 本地立即解锁 + 反向方法
/// （fs/terminal/permission/elicitation/session list-load，未知 method soft-ack）。
/// </summary>
public sealed class AgentManager : IAgentManager
{
    private readonly AgentEntry _entry;
    private readonly string _workerId;
    private readonly string _workspaceId;
    private readonly string _workspacePath;
    private readonly IWorkerEventSink _sink;
    private readonly AgentReverseHandlers _handlers;
    private readonly IAgentsConfig _config;
    private readonly string _workspaceBridgeUrl;
    private readonly string _workspaceBridgeToken;
    private readonly string? _mcpDir;
    private readonly string _serverBaseUrl;
    private readonly string? _serverSecret;
    private readonly string? _workersMcpScript;

    private readonly AcpClient _client = new();
    private readonly TerminalManager _terminal = new();
    private readonly object _lock = new();
    private readonly Dictionary<string, SessionModelInfo> _sessionInfos = new();

    private Task? _starting;
    private bool _ready;
    private bool _intentionalStop;
    private bool _fsReadCap = true;
    private bool _fsWriteCap = true;
    private string? _permissionPolicy;         // ask | allowAll
    private string? _activeSessionId;

    public AgentManager(AgentManagerOptions options)
    {
        _entry = options.Entry;
        _workerId = options.WorkerId;
        _workspaceId = options.WorkspaceId;
        _workspacePath = options.WorkspacePath;
        _sink = options.Sink;
        _handlers = options.Handlers;
        _config = options.Config;
        _workspaceBridgeUrl = options.WorkspaceBridgeUrl ?? "";
        _workspaceBridgeToken = options.WorkspaceBridgeToken ?? "";
        _mcpDir = options.McpDir;
        _serverBaseUrl = options.ServerBaseUrl ?? "";
        _serverSecret = options.ServerSecret;
        _workersMcpScript = options.WorkersMcpScript;

        _client.RequestHandler = (method, parameters) => HandleReverseRequestAsync(method, parameters);
        _client.NotificationHandler = HandleNotification;
        _client.OnExited += code =>
        {
            lock (_lock) { _ready = false; _starting = null; }
            if (_intentionalStop) return;
            SinkLog("warn", $"agent process exited code={code?.ToString() ?? "null"}");
            try { OnExited?.Invoke(code, false); } catch { /* 事件回调兜底 */ }
        };
    }

    // ─────────────────────────── IAgentManager ───────────────────────────

    public string AgentName => _entry.Name;
    public AgentEntry Entry => _entry;
    public AgentCapabilities Capabilities { get; private set; } = new();

    /// <summary>session/update 原始事件流。</summary>
    public event Action<AgentUpdateEvent>? OnUpdate;
    /// <summary>进程退出（intentional stop 不触发）。</summary>
    public event Action<int?, bool>? OnExited;

    public int? Pid => _client.Pid;
    public long ProcessStartTime => _client.ProcessStartTime;

    /// <summary>最近一次 session/prompt 响应 _meta 的 usage 解析（WorkerService 亦可用 _meta 自行解析）。</summary>
    public TurnUsage? LastPromptUsage { get; private set; }

    /// <summary>spawn + initialize（幂等；并发调用合并为一次启动）。</summary>
    public async Task EnsureReadyAsync(CancellationToken ct)
    {
        if (_ready && _client.IsAlive) return;
        Task starting;
        lock (_lock)
        {
            if (_ready && _client.IsAlive) return;
            if (_starting is not null) starting = _starting;
            else
            {
                var t = StartInternalAsync();
                _starting = t;
                _ = t.ContinueWith(
                    _ => { lock (_lock) _starting = null; },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                starting = t;
            }
        }
        await starting.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>session/new（mcpServers 由注入规则构造，设计文档 §5.3）。</summary>
    public async Task<string> NewSessionAsync(string cwd, CancellationToken ct)
    {
        await EnsureReadyAsync(ct).ConfigureAwait(false);
        var parameters = new JsonObject
        {
            ["cwd"] = cwd,
            ["mcpServers"] = BuildMcpServersArray(cwd),
        };
        var result = await _client.RequestAsync("session/new", parameters, 60_000, ct).ConfigureAwait(false);
        var sessionId = Str(result["sessionId"]);
        if (string.IsNullOrEmpty(sessionId))
            throw new WorkerServerException(ErrorCodes.Internal, "session/new returned no sessionId");

        var info = new SessionModelInfo();
        if (result["models"] is JsonObject models)
        {
            if (models["availableModels"] is JsonArray arr)
            {
                foreach (var m in arr)
                {
                    if (m is not JsonObject mo) continue;
                    info.Models.Add(new WorkerModelInfo
                    {
                        ModelId = Str(mo["modelId"]) ?? "",
                        Name = Str(mo["name"]),
                    });
                }
            }
            info.CurrentModelId = Str(models["currentModelId"]);
        }
        if (result["modes"] is JsonArray modesArr)
        {
            foreach (var m in modesArr)
                if (m is JsonObject mo && mo.DeepClone() is JsonObject cloned) info.Modes.Add(cloned);
        }
        if (result["configOptions"] is JsonArray coArr)
        {
            foreach (var c in coArr)
                if (c is JsonObject co && co.DeepClone() is JsonObject cloned) info.ConfigOptions.Add(cloned);
        }
        lock (_lock)
        {
            _sessionInfos[sessionId] = info;
            _activeSessionId = sessionId;
        }
        return sessionId;
    }

    /// <summary>session/prompt（无墙钟超时；update 经 OnUpdate 流出）。</summary>
    public async Task<JsonObject> PromptAsync(string sessionId, string text, CancellationToken ct, JsonArray? images = null)
    {
        await EnsureReadyAsync(ct).ConfigureAwait(false);
        var blocks = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        if (images is { Count: > 0 })
        {
            if (!Capabilities.PromptImage)
                throw new WorkerServerException(ErrorCodes.WriteForbidden,
                    $"agent {_entry.Name} does not support image input (capabilities.prompt.image=false)");
            foreach (var node in images)
            {
                if (node is not JsonObject img) continue;
                var data = (img["data"] ?? img["dataUrl"])?.GetValue<string>();
                var mime = img["mimeType"]?.GetValue<string>();
                if (string.IsNullOrEmpty(data)) continue;
                // 兼容 data URL：data:image/png;base64,xxx → 拆出 base64 与 mime。
                if (data.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
                {
                    var at = data.IndexOf(',');
                    if (mime is null && data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        var head = data[5..at];
                        var semi = head.IndexOf(';');
                        mime = semi >= 0 ? head[..semi] : head;
                    }
                    data = data[(at + 1)..];
                }
                if (string.IsNullOrEmpty(data) || string.IsNullOrEmpty(mime)) continue;
                blocks.AddNode((JsonNode)new JsonObject { ["type"] = "image", ["data"] = data, ["mimeType"] = mime });
            }
        }
        var parameters = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = blocks,
        };
        JsonObject result;
        try
        {
            result = await _client.RequestAsync("session/prompt", parameters, 0, ct).ConfigureAwait(false);
        }
        catch (WorkerServerException)
        {
            throw; // cancelled / agent exited：原样上抛
        }
        catch (AcpProtocolException ex)
        {
            throw new WorkerServerException(ErrorCodes.Internal, ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw new WorkerServerException(ErrorCodes.Cancelled, "session/prompt cancelled");
        }
        catch (TimeoutException ex)
        {
            throw new WorkerServerException(ErrorCodes.Internal, ex.Message);
        }
        LastPromptUsage = MetaParse.ParsePromptMeta(result["_meta"] as JsonObject);
        return result;
    }

    /// <summary>session/cancel 通知 + 本地立即 reject pending prompt（设计文档 §5.2）。</summary>
    public void Cancel(string sessionId)
    {
        _client.Notify("session/cancel", new JsonObject { ["sessionId"] = sessionId });
        _client.CancelPendingByMethod("session/prompt",
            new WorkerServerException(ErrorCodes.Cancelled, "session/prompt cancelled by session/cancel"));
    }

    public async Task<bool> SelectModelAsync(string sessionId, string modelId)
    {
        try
        {
            await _client.RequestAsync("session/set_model",
                new JsonObject { ["sessionId"] = sessionId, ["modelId"] = modelId }, 60_000).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            SinkLog("warn", $"session/set_model failed, falling back to configOption: {ex.Message}");
            var modelOpt = GetSessionInfo(sessionId).ConfigOptions
                .FirstOrDefault(co => Str(co["id"]) == "model");
            if (modelOpt is null) return false;
            return await SetConfigOptionAsync(sessionId, Str(modelOpt["id"]) ?? "model", modelId, null).ConfigureAwait(false);
        }
    }

    public async Task<bool> SetConfigOptionAsync(string sessionId, string configId, JsonNode value, string? category)
    {
        var parameters = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["configId"] = configId,
            ["value"] = value.DeepClone(),
        };
        if (category is not null) parameters["category"] = category;
        try
        {
            await _client.RequestAsync("session/set_config_option", parameters, 60_000).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            SinkLog("warn", $"session/set_config_option failed: {ex.Message}");
            return false;
        }
    }

    public SessionModelInfo GetSessionInfo(string sessionId)
    {
        lock (_lock)
        {
            return _sessionInfos.TryGetValue(sessionId, out var info) ? info : new SessionModelInfo();
        }
    }

    /// <summary>
    /// session/list（agent.ts listSessions 同构分派）：grok/dsh 直接读磁盘历史
    /// （session/list RPC 对 grok 是大小写敏感 cwd 精确匹配、对 dsh 是全量 zstd 解压，
    /// 均不可用），其他 agent 仅当能力位 SessionList 时走 ACP RPC（参数带 cwd）。
    /// </summary>
    public async Task<SessionListResult?> ListSessionsAsync(string sessionId, string? cursor)
    {
        var agentType = AgentType.DetectAgentType(_entry.Command);
        if (agentType == AgentTypes.Grok)
        {
            var disk = GrokSessionDisk.ListSessions(_workspacePath, cursor);
            SinkLog("info", $"grok disk history: {disk.Sessions.Count} session(s)");
            return FromGrokDisk(disk);
        }
        if (AgentName.Equals("dsh", StringComparison.OrdinalIgnoreCase))
        {
            var disk = DshSessionDisk.ListSessions(_workspacePath, cursor);
            SinkLog("info", $"dsh disk history: {disk.Sessions.Count} session(s)");
            return FromDshDisk(disk);
        }
        if (Capabilities.SessionList != true) return null;
        try
        {
            await EnsureReadyAsync(CancellationToken.None).ConfigureAwait(false);
            var parameters = new JsonObject { ["cwd"] = _workspacePath };
            if (cursor is not null) parameters["cursor"] = cursor;
            var result = await _client.RequestAsync("session/list", parameters, 60_000).ConfigureAwait(false);
            var parsed = new SessionListResult();
            if (result["sessions"] is JsonArray arr)
            {
                foreach (var e in arr)
                {
                    if (e is not JsonObject eo) continue;
                    var entry = new SessionListEntry
                    {
                        SessionId = Str(eo["sessionId"]) ?? "",
                        Title = Str(eo["title"]),
                    };
                    if (eo["updatedAt"] is JsonValue uv && uv.TryGetValue<long>(out var up)) entry.UpdatedAt = up;
                    if (eo.DeepClone() is JsonObject cloned) entry.Raw = cloned;
                    parsed.Entries.Add(entry);
                }
            }
            parsed.ActiveId = Str(result["activeId"]) ?? parsed.Entries.FirstOrDefault()?.SessionId;
            if (Str(result["nextCursor"]) is { } nc && nc.Length > 0)
            {
                parsed.NextCursor = nc;
                parsed.HasMore = true;
            }
            return parsed;
        }
        catch (Exception ex)
        {
            // 对齐 agent.ts listSessions：session/list 失败时静默降级为空列表
            SinkLog("warn", $"session/list failed, degraded to empty list: {ex.Message}");
            return new SessionListResult();
        }
    }

    private static SessionListResult FromGrokDisk(GrokSessionListResult disk)
    {
        var result = new SessionListResult();
        foreach (var s in disk.Sessions)
        {
            result.Entries.Add(new SessionListEntry
            {
                SessionId = s.SessionId,
                Title = s.Title,
                UpdatedAt = ParseIsoMs(s.UpdatedAt ?? s.CreatedAt),
                Raw = new JsonObject
                {
                    ["sessionId"] = s.SessionId,
                    ["cwd"] = s.Cwd,
                    ["title"] = s.Title,
                    ["createdAt"] = s.CreatedAt,
                    ["updatedAt"] = s.UpdatedAt,
                    ["modelId"] = s.ModelId,
                    ["numMessages"] = s.NumMessages,
                },
            });
        }
        result.ActiveId = disk.Sessions.FirstOrDefault()?.SessionId;
        result.NextCursor = disk.NextCursor;
        result.HasMore = disk.NextCursor is not null;
        return result;
    }

    private static SessionListResult FromDshDisk(DshSessionListResult disk)
    {
        var result = new SessionListResult();
        foreach (var s in disk.Sessions)
        {
            result.Entries.Add(new SessionListEntry
            {
                SessionId = s.SessionId,
                Title = s.Title,
                UpdatedAt = ParseIsoMs(s.UpdatedAt ?? s.CreatedAt),
                Raw = new JsonObject
                {
                    ["sessionId"] = s.SessionId,
                    ["cwd"] = s.Cwd,
                    ["title"] = s.Title,
                    ["createdAt"] = s.CreatedAt,
                    ["updatedAt"] = s.UpdatedAt,
                },
            });
        }
        result.ActiveId = disk.Sessions.FirstOrDefault()?.SessionId;
        result.NextCursor = disk.NextCursor;
        result.HasMore = disk.NextCursor is not null;
        return result;
    }

    private static long? ParseIsoMs(string? iso)
    {
        if (string.IsNullOrEmpty(iso)) return null;
        return DateTimeOffset.TryParse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUnixTimeMilliseconds()
            : null;
    }

    /// <summary>
    /// session/load 出站 RPC（能力位门控；重放历史以 OnUpdate 事件回流）。
    /// grok 用磁盘 summary.json 里的精确 cwd（正斜杠常 FS_NOT_FOUND）。
    /// </summary>
    public async Task<bool> LoadSessionAsync(string sessionId, string historySessionId, CancellationToken ct)
    {
        await EnsureReadyAsync(ct).ConfigureAwait(false);
        if (Capabilities.LoadSession != true) return false;
        var agentType = AgentType.DetectAgentType(_entry.Command);
        var loadCwd = agentType == AgentTypes.Grok
            ? GrokSessionDisk.ResolveLoadCwd(historySessionId, _workspacePath)
            : _workspacePath;
        var parameters = new JsonObject
        {
            ["sessionId"] = historySessionId,
            ["cwd"] = loadCwd,
            ["mcpServers"] = BuildMcpServersArray(_workspacePath),
        };
        try
        {
            await _client.RequestAsync("session/load", parameters, 60_000, ct).ConfigureAwait(false);
            lock (_lock) _activeSessionId = historySessionId;
            return true;
        }
        catch (Exception ex)
        {
            SinkLog("warn", $"session/load failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>强杀（Job terminate + taskkill /T /F + start-time 校验）。幂等。</summary>
    public void KillTree()
    {
        _client.KillTree(m => SinkLog("info", m));
    }

    /// <summary>intentional stop：terminal 清理 + stdin EOF → 宽限 → KillTree；不触发 OnExited。</summary>
    public async ValueTask DisposeAsync()
    {
        _intentionalStop = true;
        _terminal.Dispose();
        await _client.StopAsync(2000, m => SinkLog("info", m)).ConfigureAwait(false);
        _client.KillTree(m => SinkLog("info", m)); // job terminate 兜底（幂等）
        await _client.DisposeAsync().ConfigureAwait(false);
    }

    // ─────────────────────────── spawn chain ───────────────────────────

    private async Task StartInternalAsync()
    {
        var cwd = _workspacePath;
        _permissionPolicy = AgentType.ApprovalModeToPolicy(_entry.ApprovalMode) ?? "ask";
        SinkLog("info", $"approvalMode={_entry.ApprovalMode ?? "(unset)"} → permissionPolicy={_permissionPolicy}");

        // preStartScript：spawn 前同步执行（120s 超时、非零退出中止启动）。
        if (!string.IsNullOrWhiteSpace(_entry.PreStartScript))
            await RunPreStartScriptAsync(cwd).ConfigureAwait(false);

        var args = AgentType.BuildAgentArgs(_entry.Args);
        var spawnMode = string.Equals(_entry.SpawnMode, "bypass", StringComparison.OrdinalIgnoreCase)
            ? "bypass"
            : "raw";
        SinkLog("info", $"spawnMode={spawnMode} (agent={_entry.Name})");

        await _client.StartAsync(new AcpClient.SpawnOptions
        {
            Command = _entry.Command,
            Args = args,
            Cwd = cwd,
            Env = _entry.Env,
            SpawnMode = spawnMode,
            Log = m => SinkLog("info", m),
        }).ConfigureAwait(false);

        // ACP fs caps：entry.AcpFsBridge（protocolHelpers.resolveClientFsCapabilities 移植）。
        var mode = (_entry.AcpFsBridge ?? "auto").ToLowerInvariant().Replace("_", "");
        (_fsReadCap, _fsWriteCap) = mode switch
        {
            "never" => (false, false),
            "writeonly" => (false, true),
            "readonly" => (true, false),
            _ => (true, true), // auto / always / unknown
        };

        var init = await _client.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject
                {
                    ["readTextFile"] = _fsReadCap,
                    ["writeTextFile"] = _fsWriteCap,
                },
            },
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "chatacp-worker-server",
                ["version"] = "1.0",
            },
        }, 60_000).ConfigureAwait(false);

        Capabilities = ParseAgentCapabilities(init["agentCapabilities"] as JsonObject);
        _ready = true;
        SinkLog("info",
            $"initialized: pid={_client.Pid} loadSession={Capabilities.LoadSession} " +
            $"sessionList={Capabilities.SessionList} fs(read={_fsReadCap},write={_fsWriteCap})");
    }

    /// <summary>preStartScript：node 解释器（PATH node 优先）同步执行并等待退出。</summary>
    private async Task RunPreStartScriptAsync(string cwd)
    {
        var script = _entry.PreStartScript!;
        var resolved = Path.IsPathRooted(script) ? script : Path.GetFullPath(Path.Combine(cwd, script));
        if (!File.Exists(resolved))
            throw new WorkerServerException(ErrorCodes.Internal, $"pre-start script not found: {resolved}");

        // Full host env（不 sanitize——脚本是用户自有，不占 ACP stdio）+ agent env 叠加。
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in EnvSanitize.CollectProcessEnv())
            if (kv.Value is not null) env[kv.Key] = kv.Value!;
        foreach (var kv in _entry.Env) env[kv.Key] = kv.Value;

        var nodeExe = AgentSpawn.PickNodeRuntime(env) ?? "node";
        var preArgs = _entry.PreStartScriptArgs ?? [];
        SinkLog("info",
            $"pre-start script: {script}{(preArgs.Count > 0 ? " " + string.Join(' ', preArgs) : "")} (cwd={cwd})");

        const int PreStartTimeoutMs = 120_000;
        using var cts = new CancellationTokenSource(PreStartTimeoutMs);
        var psi = new ProcessStartInfo
        {
            FileName = nodeExe,
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(resolved);
        foreach (var pa in _entry.PreStartScriptArgs ?? []) psi.ArgumentList.Add(pa);
        foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        Process? proc;
        try { proc = Process.Start(psi); }
        catch (Exception ex)
        {
            throw new WorkerServerException(ErrorCodes.Internal, $"pre-start script failed to launch: {ex.Message}");
        }
        if (proc is null)
        {
            throw new WorkerServerException(ErrorCodes.Internal, "pre-start script failed to launch");
        }

        var outputTask = Task.Run(async () =>
        {
            var stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            var stderr = await proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
            return (stdout + stderr).Trim();
        });
        string output;
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            output = await outputTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new WorkerServerException(ErrorCodes.Internal,
                $"pre-start script timed out after {PreStartTimeoutMs}ms: {resolved}");
        }

        if (proc.ExitCode != 0)
        {
            throw new WorkerServerException(ErrorCodes.Internal,
                $"pre-start script exited with code {proc.ExitCode}: {Tail(output, 2000)}");
        }
        if (output.Length > 0) SinkLog("info", $"pre-start script output: {Tail(output, 2000)}");
    }

    // ─────────────────────── mcpServers（§5.3）───────────────────────

    private JsonArray BuildMcpServersArray(string cwd)
    {
        var workers = _config.Workers;
        var servers = BuildSessionMcpServers(new McpServersBuildArgs
        {
            Entry = _entry,
            Cwd = cwd,
            McpDir = _mcpDir ?? "",
            WorkersMcpScript = _workersMcpScript,
            WorkersEnabled = workers.Enabled,
            InjectMcpToWorkers = workers.InjectMcpToWorkers,
            WorkersToolName = workers.McpToolName,
            WorkerId = _workerId,
            ServerBaseUrl = _serverBaseUrl,
            ServerSecret = _serverSecret,
            BridgeUrl = _workspaceBridgeUrl,
            BridgeToken = _workspaceBridgeToken,
        });
        // BuildSessionMcpServers 每次返回全新实例，直接取用。
        return new JsonArray(servers.Select(s => (JsonNode?)s).ToArray());
    }

    /// <summary>构造 session/new mcpServers（mcpServers.ts 同构；public static 供单测）。</summary>
    public static List<JsonObject> BuildSessionMcpServers(McpServersBuildArgs a)
    {
        var outList = new List<JsonObject>();
        var entry = a.Entry;
        var haveBridge = !string.IsNullOrEmpty(a.BridgeUrl) && !string.IsNullOrEmpty(a.BridgeToken);
        var script = (string rel) => string.IsNullOrEmpty(a.McpDir) ? null
            : Path.Combine(a.McpDir, rel);
        var exists = (string? p) => !string.IsNullOrEmpty(p) && File.Exists(p);

        void AddIfAbsent(JsonObject spec)
        {
            var name = Str(spec["name"]) ?? "";
            if (outList.Any(s => Str(s["name"]) == name)) return;
            outList.Add(spec);
        }

        // workers MCP：per-worker 派生 token（HMACSHA256(secret, workerId) hex 小写）。
        var workersScript = a.WorkersMcpScript ?? script("workers-mcp.mjs");
        if (a.WorkersEnabled &&
            a.InjectMcpToWorkers != "false" &&
            entry.McpWorkers != false &&
            !string.IsNullOrEmpty(a.ServerBaseUrl) &&
            !string.IsNullOrEmpty(a.ServerSecret) &&
            exists(workersScript))
        {
            AddIfAbsent(Spec("chatacp-workers", "node", [workersScript!],
            [
                ("CHATACP_CWD", a.Cwd),
                ("CHATACP_WORKERS_URL", a.ServerBaseUrl!),
                ("CHATACP_WORKERS_TOKEN", WorkerToken.DeriveWorkerToken(a.ServerSecret!, a.WorkerId)),
                ("CHATACP_WORKERS_TOOL", a.WorkersToolName ?? "workers"),
                ("CHATACP_WORKERS_CALLER", "worker"),
                ("CHATACP_WORKERS_ID", a.WorkerId),
            ]));
        }

        // wci：entry.wci === true 且 bridge 在线。
        var wciWanted = entry.Wci == true;
        var wciScript = script("wci-mcp.mjs");
        if (wciWanted && haveBridge && exists(wciScript))
        {
            AddIfAbsent(Spec("chatacp-wci", "node", [wciScript!],
            [
                ("CHATACP_CWD", a.Cwd),
                ("CHATACP_WORKERS_URL", a.BridgeUrl!),
                ("CHATACP_WORKERS_TOKEN", a.BridgeToken!),
            ]));
        }

        // host_context：显式 mcpHostContext:true，或 WCI 开启自动带上；mcpHostContext:false 一票否决。
        var wantContext = entry.McpHostContext != false &&
                          (entry.McpHostContext == true || wciWanted);
        var contextScript = script("context-mcp.mjs");
        if (wantContext && haveBridge && exists(contextScript))
        {
            AddIfAbsent(Spec("chatacp-context", "node", [contextScript!],
            [
                ("CHATACP_CWD", a.Cwd),
                ("CHATACP_WORKERS_URL", a.BridgeUrl!),
                ("CHATACP_WORKERS_TOKEN", a.BridgeToken!),
                // worker 会话永远 caller=worker → context-mcp 本地答 unavailable（无 ask bridge 坐标）。
                ("CHATACP_ASK_CALLER", "worker"),
            ]));
        }

        // view_image：entry.mcpViewImage === true（无需 bridge——本地 OCR 可用）。
        var viewImageScript = script("view-image-mcp.mjs");
        if (entry.McpViewImage == true && exists(viewImageScript))
        {
            var env = new List<(string, string)> { ("CHATACP_CWD", a.Cwd) };
            if (haveBridge) env.Add(("CHATACP_WORKERS_URL", a.BridgeUrl!));
            if (haveBridge) env.Add(("CHATACP_WORKERS_TOKEN", a.BridgeToken!));
            AddIfAbsent(Spec("chatacp-view-image", "node", [viewImageScript!], env));
        }

        return outList;
    }

    private static JsonObject Spec(string name, string command, IReadOnlyList<string> args,
        IReadOnlyList<(string Key, string Value)> env)
    {
        var envArr = new JsonArray();
        foreach (var (key, value) in env)
        {
            if (string.IsNullOrEmpty(value)) continue;
            envArr.AddNode((JsonNode)new JsonObject { ["name"] = key, ["value"] = value });
        }
        var argsArr = new JsonArray();
        foreach (var arg in args) argsArr.AddNode(JsonValue.Create(arg));
        return new JsonObject
        {
            ["name"] = name,
            ["command"] = command,
            ["args"] = argsArr,
            ["env"] = envArr,
        };
    }

    // ─────────────────────── reverse methods（agent → server）───────────────────────

    private async Task<object?> HandleReverseRequestAsync(string method, JsonObject parameters)
    {
        switch (method)
        {
            case "fs/read_text_file":
                return await HandleReadTextFileAsync(parameters).ConfigureAwait(false);
            case "fs/write_text_file":
                return await HandleWriteTextFileAsync(parameters).ConfigureAwait(false);
            case "terminal/create":
                return _terminal.Create(parameters);
            case "terminal/output":
                return _terminal.Output(parameters);
            case "terminal/wait_for_exit":
                return await _terminal.WaitForExitAsync(parameters).ConfigureAwait(false);
            case "terminal/kill":
                return _terminal.Kill(parameters);
            case "terminal/release":
                return _terminal.Release(parameters);
            case "request_permission":
            case "session/request_permission": // some agents use session/ prefix
                return await HandlePermissionRequestAsync(parameters).ConfigureAwait(false);
            case "elicitation/create":
            case "session/elicitation":
                return await HandleElicitationCreateAsync(parameters).ConfigureAwait(false);
            case "session/list":
                return HandleReverseSessionList();
            case "session/load":
                return HandleReverseSessionLoad(parameters);
            default:
                // soft-ack unknown / vendor extensions（防 agent 卡死等回包）。
                SinkLog("warn", $"soft-ack unsupported reverse method: {method}");
                return new JsonObject();
        }
    }

    private Task<object?> HandleReadTextFileAsync(JsonObject parameters)
    {
        if (!_fsReadCap)
        {
            throw new WorkerServerException(ErrorCodes.ForbiddenMode,
                "ACP fs/read_text_file is disabled for this agent (acpFsBridge). " +
                "Use view_image (MCP) for images, or the agent local read tools for text.");
        }
        var path = Str(parameters["path"])
            ?? throw new WorkerServerException(ErrorCodes.MissingParam, "fs/read_text_file: path is required");
        return ReadTextFileCoreAsync(path);
    }

    private async Task<object?> ReadTextFileCoreAsync(string path)
    {
        // 无大小上限（与现版一致）；null = 文件不存在 → error 响应。
        var content = await _handlers.ReadTextFile(path).ConfigureAwait(false);
        if (content is null)
            throw new WorkerServerException(ErrorCodes.NotFound, $"file not found: {path}");
        return new JsonObject { ["content"] = content };
    }

    private async Task<object?> HandleWriteTextFileAsync(JsonObject parameters)
    {
        if (!_fsWriteCap)
        {
            throw new WorkerServerException(ErrorCodes.ForbiddenMode,
                "ACP fs/write_text_file is disabled for this agent (acpFsBridge).");
        }
        var path = Str(parameters["path"])
            ?? throw new WorkerServerException(ErrorCodes.MissingParam, "fs/write_text_file: path is required");
        var content = Str(parameters["content"]) ?? "";
        // 走写管线（duty 门闩 / stale-write / 回读校验）；拒绝异常原样抛 → error 响应。
        await _handlers.WriteTextFile(path, content).ConfigureAwait(false);
        return null;
    }

    private async Task<object?> HandlePermissionRequestAsync(JsonObject parameters)
    {
        var toolCall = parameters["toolCall"] as JsonObject;
        var tool = parameters["tool"] as JsonObject;
        var toolName =
            Str(toolCall?["title"]) ??
            Str(tool?["name"]) ??
            Str(toolCall?["kind"]) ??
            "unknown tool";
        var description = Str(parameters["description"]) ?? "";

        var rawOptions = parameters["options"] as JsonArray;
        if (rawOptions is null || rawOptions.Count == 0)
        {
            rawOptions =
            [
                new JsonObject { ["id"] = "allow", ["title"] = "批准" },
                new JsonObject { ["id"] = "deny", ["title"] = "拒绝" },
            ];
        }
        var optionIdFormat = rawOptions.Count > 0 && rawOptions[0]?["optionId"] is not null;
        SinkLog("info", $"permission request: tool={toolName} policy={_permissionPolicy} optionIdFormat={optionIdFormat}");

        if (_permissionPolicy == "allowAll")
            return BuildPermissionOutcome(rawOptions, allowAll: true, selectedOptionId: null);

        // pending 队列 + SSE 由 WorkerService（Handlers）实现；AgentManager 只转发。
        var options = rawOptions
            .OfType<JsonObject>()
            .Select(o => new PermissionOptionInfo
            {
                Id = optionIdFormat ? Str(o["optionId"]) ?? "" : Str(o["id"]) ?? "",
                Label = optionIdFormat ? Str(o["name"]) ?? Str(o["optionId"]) ?? "" : Str(o["title"]) ?? Str(o["id"]) ?? "",
            })
            .ToList();
        var selected = await _handlers.RequestPermission(toolName, description, options).ConfigureAwait(false);
        return BuildPermissionOutcome(rawOptions, allowAll: false, selectedOptionId: selected);
    }

    /// <summary>protocolHelpers.buildPermissionOutcome 移植（optionId / id-title 双形态）。public 供 WorkerService 复用。</summary>
    public static JsonObject BuildPermissionOutcome(JsonArray rawOptions, bool allowAll, string? selectedOptionId)
    {
        var options = rawOptions;
        if (options is null || options.Count == 0)
        {
            options =
            [
                new JsonObject { ["id"] = "allow", ["title"] = "Allow" },
                new JsonObject { ["id"] = "deny", ["title"] = "Deny" },
            ];
        }
        var optionIdFormat = options[0]?["optionId"] is not null;

        if (optionIdFormat)
        {
            if (allowAll)
            {
                var allowOpt = options.OfType<JsonObject>().FirstOrDefault(o =>
                    Str(o["kind"]) is "allow_once" or "allow_always") ?? options.OfType<JsonObject>().FirstOrDefault();
                return new JsonObject
                {
                    ["outcome"] = new JsonObject
                    {
                        ["outcome"] = "selected",
                        ["optionId"] = allowOpt?["optionId"]?.DeepClone() ?? "allow",
                    },
                };
            }
            var picked = options.OfType<JsonObject>().FirstOrDefault(o =>
                Str(o["optionId"]) == selectedOptionId || Str(o["name"]) == selectedOptionId);
            picked ??= options.OfType<JsonObject>().FirstOrDefault(o =>
                Regex.IsMatch(Str(o["kind"]) ?? Str(o["optionId"]) ?? "", "reject|deny", RegexOptions.IgnoreCase));
            return new JsonObject
            {
                ["outcome"] = new JsonObject
                {
                    ["outcome"] = "selected",
                    ["optionId"] = picked?["optionId"]?.DeepClone() ?? "reject_once",
                },
            };
        }

        // id / title style
        if (allowAll)
        {
            var allowOpt = options.OfType<JsonObject>().FirstOrDefault(o => Str(o["id"]) == "allow")
                           ?? options.OfType<JsonObject>().FirstOrDefault();
            return new JsonObject
            {
                ["outcome"] = new JsonObject
                {
                    ["id"] = allowOpt?["id"]?.DeepClone() ?? "allow",
                    ["title"] = allowOpt?["title"]?.DeepClone() ?? "Allow",
                },
            };
        }
        var chosen = options.OfType<JsonObject>().FirstOrDefault(o =>
            Str(o["id"]) == selectedOptionId || Str(o["title"]) == selectedOptionId);
        chosen ??= options.OfType<JsonObject>().LastOrDefault();
        return new JsonObject
        {
            ["outcome"] = new JsonObject
            {
                ["id"] = chosen?["id"]?.DeepClone() ?? "deny",
                ["title"] = chosen?["title"]?.DeepClone() ?? "Deny",
            },
        };
    }

    private async Task<object?> HandleElicitationCreateAsync(JsonObject parameters)
    {
        var request = ParseElicitationRequest(parameters);
        SinkLog("info", $"elicitation/create mode={request.Mode} message={(request.Message ?? "").SliceSafe(80)}");
        var result = await _handlers.Elicitation(request).ConfigureAwait(false);
        // handler 拒绝（null）→ decline，防 agent 挂死；URL 等待 elicitation/complete 由 handler 层决定。
        return result ?? new JsonObject { ["action"] = "decline" };
    }

    /// <summary>elicitationHandler.parseElicitationParams 移植（mode: form | url）。public 供 WorkerService 复用。</summary>
    public static ElicitationRequest ParseElicitationRequest(JsonObject parameters)
    {
        var message = Str(parameters["message"]) ?? "Additional input required";
        var modeRaw = (Str(parameters["mode"]) ?? "").ToLowerInvariant();
        var url = Str(parameters["url"]);

        if (modeRaw == "url" || !string.IsNullOrEmpty(url))
        {
            return new ElicitationRequest { Mode = "url", Message = message, Url = url ?? "" };
        }
        if (modeRaw == "form" || parameters["requestedSchema"] is not null)
        {
            var schema = parameters["requestedSchema"] as JsonObject;
            return new ElicitationRequest { Mode = "form", Message = message, Schema = schema?.DeepClone().AsObject() };
        }
        // 'other' 形态按 form（无 schema）交给 handler 决定。
        return new ElicitationRequest { Mode = "form", Message = message };
    }

    private object? HandleReverseSessionList()
    {
        if (Capabilities.SessionList != true) return null;
        var sessions = new JsonArray();
        string? active;
        lock (_lock) active = _activeSessionId;
        if (active is not null) sessions.AddNode((JsonNode)new JsonObject { ["sessionId"] = active });
        return new JsonObject { ["sessions"] = sessions };
    }

    private object? HandleReverseSessionLoad(JsonObject parameters)
    {
        if (Capabilities.LoadSession != true) return null;
        var requested = Str(parameters["sessionId"]);
        string? active;
        lock (_lock) active = _activeSessionId;
        if (requested is not null && requested == active) return new JsonObject { ["sessionId"] = active };
        return new JsonObject(); // soft-ack（server 版不做反向重开）
    }

    private void HandleNotification(string method, JsonObject parameters)
    {
        if (method == "session/update" || method == "_x.ai/session_notification")
        {
            var ev = new AgentUpdateEvent
            {
                SessionId = Str(parameters["sessionId"]) ?? "",
                Method = method,
                Params = parameters,
            };
            try { OnUpdate?.Invoke(ev); } catch { /* listener 异常兜底 */ }
        }
        // 其它通知（elicitation/complete / x.ai/*）由 WorkerService 层按需扩展。
    }

    // ─────────────────────────── capabilities / utils ───────────────────────────

    /// <summary>
    /// 解析 initialize 返回的 agentCapabilities（对齐 agent.ts 能力位语义）：
    /// loadSession 读顶层布尔 true（grok 形态）；sessionCapabilities.list/resume 键存在即支持
    /// （值不限布尔，空对象 {} 也算，对齐 hasOwnProperty）；logout 读 auth.logout 键存在性。
    /// </summary>
    internal static AgentCapabilities ParseAgentCapabilities(JsonObject? agentCaps)
    {
        var loadCaps = agentCaps?["loadCapabilities"] as JsonObject;
        var sessCaps = agentCaps?["sessionCapabilities"] as JsonObject;
        var authCaps = agentCaps?["auth"] as JsonObject;
        var promptCaps = agentCaps?["promptCapabilities"] as JsonObject;

        static bool? Flag(JsonObject? o, string key)
        {
            if (o?[key] is not JsonValue v) return null;
            if (v.TryGetValue<bool>(out var b)) return b;
            return null;
        }
        static bool? HasKey(JsonObject? o, string key)
        {
            return o is not null && o.ContainsKey(key) ? true : null;
        }

        return new AgentCapabilities
        {
            // 顶层 loadSession === true（grok）；loadCapabilities.loadSession（echo-agent）；
            // sessionCapabilities.load 键存在（向后兼容）。
            LoadSession = (Flag(agentCaps, "loadSession") ?? false)
                || (Flag(loadCaps, "loadSession") ?? false)
                || (HasKey(sessCaps, "load") ?? false),
            SessionList = HasKey(sessCaps, "list"),
            SessionResume = HasKey(sessCaps, "resume"),
            SessionLogout = HasKey(authCaps, "logout") ?? HasKey(sessCaps, "logout"),
            PromptImage = Flag(promptCaps, "image") ?? false,
            PromptAudio = Flag(promptCaps, "audio") ?? false,
            PromptEmbeddedContext = Flag(promptCaps, "embeddedContext") ?? false,
        };
    }

    private void SinkLog(string level, string message)
    {
        try { _sink.Log(level, $"[agent {AgentName}:{_workerId}] {message}"); }
        catch { /* sink 异常不影响 agent 流程 */ }
    }

    internal static string? Str(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        return v.TryGetValue<string>(out var s) ? s : null;
    }

    internal static string Tail(string text, int max)
    {
        if (text.Length <= max) return text;
        return text[^max..];
    }
}

public static class WorkerToken
{
    /// <summary>per-worker 派生 token：HMACSHA256(secret, workerId) hex 小写（设计文档 §5.3）。</summary>
    public static string DeriveWorkerToken(string secret, string workerId)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(workerId));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

internal static class StringSliceExtensions
{
    public static string SliceSafe(this string text, int max) =>
        text.Length <= max ? text : text[..max];
}
