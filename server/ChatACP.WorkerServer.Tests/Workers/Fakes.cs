using ChatACP.WorkerServer.Core;
using Xunit;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Bridge;
using ChatACP.WorkerServer.Core.Config;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// 测试假实现：FakeAgentManager（行为可脚本化）/ FakeAgentManagerFactory /
// FakeRegistry / FakeSink / FakeBridge + 共享 harness。
// 测试不依赖真 agent 进程，也不依赖 Acp 命名空间。
// ─────────────────────────────────────────────────────────────────────────────

public sealed class FakeAgentManager : IAgentManager
{
    private int _sessionCounter;
    private TaskCompletionSource<bool>? _hangingPrompt;
    private readonly object _lock = new();

    public AgentManagerOptions Options { get; }
    public List<(string SessionId, string Text)> Prompts { get; } = [];
    public List<string> Models { get; } = [];
    /// <summary>PromptAsync 收到的 image block 总数（B3 附件测试用）。</summary>
    public int PromptImageCount { get; private set; }
    public bool KillTreeCalled { get; private set; }
    public bool Disposed { get; private set; }

    /// <summary>PromptAsync 挂起直到 Cancel/取消（WAIT_TIMEOUT 测试用）。</summary>
    public bool HangOnPrompt { get; set; }
    /// <summary>PromptAsync 抛错（chainAborted / lastError 测试用）。</summary>
    public string? FailOnPrompt { get; set; }
    /// <summary>PromptAsync 期间调用反向权限请求并等待结果。</summary>
    public bool RequestPermissionOnPrompt { get; set; }
    /// <summary>PromptAsync 期间发出的 tool_call 事件（消息记录测试用）。</summary>
    public List<JsonObject>? EmitToolCalls { get; set; }
    /// <summary>PromptAsync 期间发出的 thought chunk。</summary>
    public string? EmitThought { get; set; }
    /// <summary>PromptAsync 期间发出的 available_commands_update（斜杠命令捕获测试用）。</summary>
    public List<AgentCommandInfo>? EmitCommands { get; set; }
    /// <summary>回复文本前缀（默认 echo）。</summary>
    public string ReplyPrefix { get; set; } = "echo:";

    public FakeAgentManager(AgentManagerOptions options)
    {
        Options = options;
    }

    public string AgentName => Options.Entry.Name;
    public AgentEntry Entry => Options.Entry;
    public int? Pid { get; } = 4242;
    public long ProcessStartTime { get; } = 123456;
    public AgentCapabilities Capabilities { get; } = new();

    public event Action<AgentUpdateEvent>? OnUpdate;
    public event Action<int?, bool>? OnExited;

    public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<string> NewSessionAsync(string cwd, CancellationToken ct)
    {
        Interlocked.Increment(ref _sessionCounter);
        return Task.FromResult($"sess-{_sessionCounter}");
    }

    public async Task<JsonObject> PromptAsync(string sessionId, string text, CancellationToken ct, JsonArray? images = null)
    {
        lock (_lock) Prompts.Add((sessionId, text));
        if (images is { Count: > 0 }) lock (_lock) PromptImageCount += images.Count;
        if (RequestPermissionOnPrompt)
        {
            var selected = await Options.Handlers.RequestPermission(
                "fs/write_text_file", "worker wants to write",
                [new PermissionOptionInfo { Id = "allow-once", Label = "Allow" },
                 new PermissionOptionInfo { Id = "reject", Label = "Reject" }]).ConfigureAwait(false);
            if (selected is null)
                throw new WorkerServerException(ErrorCodes.Cancelled, "permission rejected");
        }
        if (EmitThought is { } thought)
        {
            OnUpdate?.Invoke(new AgentUpdateEvent
            {
                SessionId = sessionId,
                Method = "session/update",
                Params = new JsonObject
                {
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_thought_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = thought },
                    },
                },
            });
        }
        if (EmitCommands is not null)
        {
            OnUpdate?.Invoke(new AgentUpdateEvent
            {
                SessionId = sessionId,
                Method = "session/update",
                Params = new JsonObject
                {
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "available_commands_update",
                        ["availableCommands"] = new JsonArray(EmitCommands
                            .Select(c => (JsonNode)new JsonObject
                            {
                                ["name"] = c.Name,
                                ["description"] = c.Description,
                            })
                            .ToArray()),
                    },
                },
            });
        }
        if (EmitToolCalls is not null)
        {
            foreach (var tc in EmitToolCalls)
            {
                OnUpdate?.Invoke(new AgentUpdateEvent
                {
                    SessionId = sessionId,
                    Method = "session/update",
                    Params = new JsonObject { ["update"] = tc.DeepClone() },
                });
            }
        }
        if (HangOnPrompt)
        {
            var hanging = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _hangingPrompt = hanging;
            // 真实契约：取消 = 本地立即 reject pending prompt（WorkerServerException CANCELLED）。
            using (ct.Register(() =>
                hanging.TrySetException(new WorkerServerException(ErrorCodes.Cancelled, "cancelled by user"))))
            {
                await hanging.Task.ConfigureAwait(false);
            }
        }
        if (FailOnPrompt is not null)
            throw new WorkerServerException(ErrorCodes.Internal, FailOnPrompt);
        var reply = $"{ReplyPrefix} {text[^Math.Min(40, text.Length)..]}".Trim();
        OnUpdate?.Invoke(new AgentUpdateEvent
        {
            SessionId = sessionId,
            Method = "session/update",
            Params = new JsonObject
            {
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = reply },
                },
            },
        });
        return new JsonObject { ["_meta"] = new JsonObject { ["totalTokens"] = 1234L } };
    }

    public void Cancel(string sessionId)
    {
        lock (_lock)
        {
            // 本地立即 reject pending prompt（设计文档 §5.2）
            _hangingPrompt?.TrySetException(new WorkerServerException(ErrorCodes.Cancelled, "cancelled by user"));
            _hangingPrompt = null;
        }
    }

    public Task<bool> SelectModelAsync(string sessionId, string modelId)
    {
        if (FailOnPrompt == "fail-select") return Task.FromResult(false);
        lock (_lock) Models.Add(modelId);
        return Task.FromResult(true);
    }

    public Task<bool> SetConfigOptionAsync(string sessionId, string configId, JsonNode value, string? category)
        => Task.FromResult(true);

    public SessionModelInfo GetSessionInfo(string sessionId) => new()
    {
        Models = [new WorkerModelInfo { ModelId = "model-a", Name = "Model A" }, new WorkerModelInfo { ModelId = "model-b" }],
        CurrentModelId = Models.Count > 0 ? Models[^1] : null,
    };

    public Task<SessionListResult?> ListSessionsAsync(string sessionId, string? cursor)
        => Task.FromResult<SessionListResult?>(new SessionListResult());

    public Task<bool> LoadSessionAsync(string sessionId, string historySessionId, CancellationToken ct)
        => Task.FromResult(historySessionId != "missing");

    public void KillTree() => KillTreeCalled = true;

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        lock (_lock)
        {
            _hangingPrompt?.TrySetException(new WorkerServerException(ErrorCodes.Cancelled, "session stopped"));
            _hangingPrompt = null;
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>测试辅助：模拟进程崩溃（reject pending + worker/changed error）。</summary>
    public void Crash(int? exitCode = 1)
    {
        _hangingPrompt?.TrySetException(new WorkerServerException(ErrorCodes.Internal, "agent crashed"));
        _hangingPrompt = null;
        OnExited?.Invoke(exitCode, false);
    }
}

public sealed class FakeAgentManagerFactory : IAgentManagerFactory
{
    public List<AgentManagerOptions> Created { get; } = [];
    public List<FakeAgentManager> Managers { get; } = [];

    public IAgentManager Create(AgentManagerOptions options)
    {
        lock (Created) Created.Add(options);
        var manager = new FakeAgentManager(options);
        lock (Managers) Managers.Add(manager);
        return manager;
    }

    public FakeAgentManager? LastManager
    {
        get { lock (Managers) return Managers.Count > 0 ? Managers[^1] : null; }
    }
}

public sealed class FakeRegistry : IWorkspaceRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, WorkspaceInfo> _workspaces = new(StringComparer.Ordinal);

    public event Action<IReadOnlyList<WorkspaceInfo>>? OnChanged;

    public void Register(string workspaceId, string path)
    {
        lock (_lock)
        {
            _workspaces[workspaceId] = new WorkspaceInfo
            {
                WorkspaceId = workspaceId,
                WorkspacePath = path,
                Name = path,
                Online = true,
                RegisteredAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                LastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Capabilities = ["host_context", "worker_notify", "dirty_paths", "get_errors", "resolve_agent"],
                ContextWindow = 200000,
            };
        }
        OnChanged?.Invoke(All());
    }

    public void Unregister(string workspaceId)
    {
        lock (_lock) _workspaces.Remove(workspaceId);
        OnChanged?.Invoke(All());
    }

    public WorkspaceInfo? Get(string workspaceId)
    {
        lock (_lock) return _workspaces.TryGetValue(workspaceId, out var ws) ? ws : null;
    }

    public WorkspaceInfo? GetByPath(string workspacePath)
    {
        lock (_lock) return _workspaces.Values.FirstOrDefault(w => w.WorkspacePath == workspacePath);
    }

    public IReadOnlyList<WorkspaceInfo> All()
    {
        lock (_lock) return [.. _workspaces.Values];
    }

    public void UpdateOnline(string workspaceId, bool online)
    {
        WorkspaceInfo? updated = null;
        lock (_lock)
        {
            if (_workspaces.TryGetValue(workspaceId, out var ws))
            {
                ws.Online = online;
                updated = ws;
            }
        }
        if (updated is not null) OnChanged?.Invoke(All());
    }
}

public sealed class FakeSink : IWorkerEventSink
{
    public List<WorkerListItem> WorkerChangedEvents { get; } = [];
    public List<(string WorkspaceId, string WorkerId)> WorkerRemovedEvents { get; } = [];
    public List<(string WorkspaceId, string WorkerId)> WorkerFocusEvents { get; } = [];
    public List<(string WorkerId, WorkerMessageRecord Record)> ChunkEvents { get; } = [];
    public List<(string WorkerId, int Count, long Revision)> MessageEvents { get; } = [];
    public List<PendingPermissionInfo> PermissionRequestedEvents { get; } = [];
    public List<PendingConfirmInfo> ConfirmRequestedEvents { get; } = [];
    public List<PendingPlanInfo> PlanRequestedEvents { get; } = [];
    public List<string> Logs { get; } = [];

    public void WorkspaceChanged(IReadOnlyList<WorkspaceInfo> workspaces) { }
    public void WorkerChanged(string workspaceId, WorkerListItem worker) => WorkerChangedEvents.Add(worker);
    public void WorkerRemoved(string workspaceId, string workerId) => WorkerRemovedEvents.Add((workspaceId, workerId));
    public void WorkerFocus(string workspaceId, string workerId) => WorkerFocusEvents.Add((workspaceId, workerId));
    public void WorkerChunk(string workspaceId, string workerId, string localId, WorkerMessageRecord record, long revision)
        => ChunkEvents.Add((workerId, record));
    public void WorkerMessages(string workspaceId, string workerId, string localId, List<WorkerMessageRecord> messages, bool truncated, long revision)
        => MessageEvents.Add((workerId, messages.Count, revision));
    public void WorkerStatus(string workspaceId, string workerId, string? localId, string status, bool? busy) { }
    public void WorkerMetrics(string workspaceId, string workerId, int pid, double cpuPercent, long memBytes, double uptimeSec) { }
    public void PermissionRequested(string workspaceId, PendingPermissionInfo info) => PermissionRequestedEvents.Add(info);
    public void PermissionResolved(string workspaceId, string requestId) { }
    public void ConfirmRequested(string workspaceId, PendingConfirmInfo info) => ConfirmRequestedEvents.Add(info);
    public void ConfirmResolved(string workspaceId, string requestId) { }
    public void ElicitationRequested(string workspaceId, PendingElicitationInfo info) { }
    public void ElicitationResolved(string workspaceId, string requestId) { }
    public void PlanRequested(string workspaceId, PendingPlanInfo info) => PlanRequestedEvents.Add(info);
    public void PlanResolved(string workspaceId, string requestId) { }
    public void WorkflowChanged(string workspaceId, IReadOnlyList<WorkflowListItem> workflows) { }
    public void WorkflowScript(string workflowId, string script, WorkflowDiagnostics? diagnostics, string? metaName, string? metaDescription, string? filePath, string? storage) { }
    public void WorkflowState(string workspaceId, string workflowId, WorkflowRun run, string? lastError, string? reportPath) { }
    public void WorkflowFocus(string workspaceId, string workflowId) { }
    public void WorkflowDiagnostics(string workspaceId, string workflowId, WorkflowDiagnostics diag) { }
    public void WorkflowExported(string workspaceId, string workflowId, string path) { }
    public void SpectatorsChanged(IReadOnlyList<SubagentSpectatorUi> spectators) { }
    public void AgentsChanged(string? workspaceId, IReadOnlyList<AgentNameEntry> names) { }
    public void Log(string level, string message) => Logs.Add($"[{level}] {message}");
}

public sealed class FakeBridge : IHostBridgeClient
{
    public List<(string WorkspaceId, string Tool, JsonObject Args)> Calls { get; } = [];
    public bool Online { get; set; } = true;
    public HashSet<string> Capabilities { get; } = ["worker_notify", "dirty_paths", "get_errors", "resolve_agent"];
    /// <summary>tool → 响应工厂（resolve_agent 用）。</summary>
    public Dictionary<string, Func<JsonObject, JsonObject?>> Responders { get; } = [];
    /// <summary>tool → 固定响应。</summary>
    public Dictionary<string, JsonObject> FixedResponses { get; } = [];

    public async Task<JsonObject?> CallAsync(string workspaceId, string toolName, JsonObject arguments, TimeSpan? timeout = null)
    {
        lock (Calls) Calls.Add((workspaceId, toolName, arguments));
        await Task.Yield();
        if (FixedResponses.TryGetValue(toolName, out var fixedRes)) return fixedRes.DeepClone().AsObject();
        if (Responders.TryGetValue(toolName, out var responder)) return responder(arguments);
        return new JsonObject { ["ok"] = true };
    }

    public bool IsOnline(string workspaceId) => Online;

    public bool HasCapability(string workspaceId, string capability) => Capabilities.Contains(capability);

    /// <summary>等待 worker_notify 文本出现（异步链路轮询）。</summary>
    public async Task<IReadOnlyList<string>> WaitForNotifyTextsAsync(int count, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            List<string> texts;
            lock (Calls)
            {
                texts = Calls.Where(c => c.Tool == "worker_notify")
                    .Select(c => c.Args["text"]?.GetValue<string>() ?? "")
                    .ToList();
            }
            if (texts.Count >= count) return texts;
            await Task.Delay(25);
        }
        lock (Calls)
        {
            return Calls.Where(c => c.Tool == "worker_notify")
                .Select(c => c.Args["text"]?.GetValue<string>() ?? "")
                .ToList();
        }
    }
}

/// <summary>共享 harness：临时 agents.json + temp workspace + WorkerService 组装。</summary>
public sealed class TestHarness : IDisposable
{
    public string TempDir { get; }
    public string WorkspacePath { get; }
    public string ConfigPath { get; }
    public AgentsConfig Config { get; }
    public FakeRegistry Registry { get; } = new();
    public FakeBridge Bridge { get; } = new();
    public FakeSink Sink { get; } = new();
    public FakeAgentManagerFactory Factory { get; } = new();
    public WorkerService Service { get; }
    public NotifyInbox Inbox { get; } = new();
    public const string WsId = "ws-1";

    public TestHarness(string agentsJson, WorkerServiceOptions? opts = null, bool attachInbox = true)
    {
        TempDir = Path.Combine(Path.GetTempPath(), "chatacp-ws-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempDir);
        WorkspacePath = Path.Combine(TempDir, "workspace");
        Directory.CreateDirectory(WorkspacePath);
        ConfigPath = Path.Combine(TempDir, "agents.json");
        File.WriteAllText(ConfigPath, agentsJson);
        Config = new AgentsConfig(ConfigPath);
        Registry.Register(WsId, WorkspacePath);
        var options = opts ?? DefaultOptions();
        if (attachInbox && options.NotifyInbox is null) options.NotifyInbox = Inbox;
        Service = new WorkerService(Factory, Config, Bridge, Registry, Sink, options);
    }

    public static WorkerServiceOptions DefaultOptions() => new()
    {
        ServerBaseUrl = "http://127.0.0.1:59999",
        ServerToken = "srv-token",
        ServerSecret = "secret",
        WaitMinMs = 50, // 测试加速（产线恒 5000）
        ConfirmTimeoutMs = 500,
        PermissionTimeoutMs = 3000,
    };

    /// <summary>v3：等待 NotifyInbox 出现 N 条完成通知并返回其注入文本（Poll 即 ack）。</summary>
    public async Task<IReadOnlyList<string>> WaitForNotifyTextsAsync(int count, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var texts = new List<string>();
        while (DateTime.UtcNow < deadline)
        {
            var notices = Inbox.Poll(null);
            texts.AddRange(notices.Select(n => n.Text));
            if (texts.Count >= count) return texts;
            await Task.Delay(20);
        }
        Assert.True(texts.Count >= count, $"expected {count} notify texts, got {texts.Count} within {timeoutMs}ms");
        return texts;
    }

    public const string BaseAgentsJson = """
        {
          "defaultAgent": "echo",
          "agents": {
            "echo": { "command": "node", "args": ["echo.mjs"] },
            "echo2": { "command": "node", "args": ["echo2.mjs"] }
          },
          "wci": { "llm": { "apiKey": "sk-test-DO-NOT-LOSE", "baseUrl": "http://127.0.0.1:9" } },
          "theme": { "uiTheme": "nova" },
          "workers": { "enabled": true, "maxWorkers": 0, "dirtyFilePolicy": "confirm" }
        }
        """;

    public FakeAgentManager ManagerForWorker(string workerId)
    {
        lock (Factory.Managers)
        {
            return Factory.Managers.First(m => m.Options.WorkerId == workerId);
        }
    }

    public ToolCallerContext McpPrimary() => new()
    {
        CallerRole = "primary",
        CallerChannel = "mcp",
        WorkspaceId = WsId,
    };

    public ToolCallerContext Panel() => new()
    {
        CallerRole = "primary",
        CallerChannel = "panel",
        WorkspaceId = WsId,
    };

    public ToolCallerContext WorkerCaller(string workerId) => new()
    {
        CallerRole = "worker",
        CallerChannel = "mcp",
        CallerWorkerId = workerId,
        WorkspaceId = null,
    };

    /// <summary>面板创建一个 worker（写 lastUsed）。</summary>
    public WorkerListItem CreateWorker(string agentName = "echo", string duty = WorkerDutyId.Designer, string? label = null, string? modelId = null)
        => Service.Create(WsId, agentName, duty, label, forceNew: false, modelId: modelId, callerChannel: "panel");

    public void Dispose()
    {
        Config.Dispose();
        try { Directory.Delete(TempDir, recursive: true); } catch { /* ignore */ }
    }
}

public static class TestUtil
{
    public static async Task UntilAsync(Func<bool> predicate, int timeoutMs = 10_000, string? what = null)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        Assert.True(predicate(), $"condition not met within {timeoutMs}ms: {what ?? "(unspecified)"}");
    }
}
