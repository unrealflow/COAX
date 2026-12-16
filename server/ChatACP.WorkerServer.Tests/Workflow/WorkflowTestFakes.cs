// WorkflowTestFakes.cs — xunit fakes for the Workflow engine tests:
// FakeDispatch (echo / scripted agent responses), FakeConfig, FakeRegistry,
// FakeSink. No real agent processes involved.

using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workflow;

namespace ChatACP.WorkerServer.Tests.Workflow;

internal sealed class FakeConfig : IAgentsConfig
{
    public JsonObject? WorkflowLast { get; set; }
    public JsonObject? Theme { get; set; }
    public WorkersConfigView Workers { get; set; } = new();
    public Dictionary<string, AgentEntry> Agents { get; } = new(StringComparer.Ordinal);
    public int PatchWorkflowLastCalls;

    public AgentEntry? GetAgent(string name) => Agents.GetValueOrDefault(name);

    public List<AgentNameEntry> GetAgentNames() =>
        Agents.Keys.Select(n => new AgentNameEntry { Name = n }).ToList();

    public void PatchLastUsed(string duty, string agentName, string? label, string? modelId)
    {
        PatchLastUsedCalls.Add((duty, agentName, label, modelId));
    }

    public List<(string Duty, string AgentName, string? Label, string? ModelId)> PatchLastUsedCalls { get; } = [];

    public void RemoveLastUsed(string duty) { }

    public void PatchWorkflowLast(JsonObject patch)
    {
        PatchWorkflowLastCalls++;
        WorkflowLast = patch;
    }

    public JsonObject? GetWorkflowLast() => WorkflowLast;

    public JsonObject? GetTheme() => Theme;

    // 测试夹具不触发配置变更：显式空访问器，避免「永不引发」的 field-like 事件告警。
    public event Action? OnChanged { add { } remove { } }
}

internal sealed class FakeRegistry : IWorkspaceRegistry
{
    public Dictionary<string, WorkspaceInfo> Workspaces { get; } = new(StringComparer.Ordinal);

    public FakeRegistry Add(string id, string path)
    {
        Workspaces[id] = new WorkspaceInfo
        {
            WorkspaceId = id,
            WorkspacePath = path,
            Name = id,
            Online = true,
        };
        return this;
    }

    public WorkspaceInfo? Get(string workspaceId) => Workspaces.GetValueOrDefault(workspaceId);

    public WorkspaceInfo? GetByPath(string workspacePath) =>
        Workspaces.Values.FirstOrDefault(w =>
            string.Equals(w.WorkspacePath, workspacePath, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<WorkspaceInfo> All() => Workspaces.Values.ToList();

    public void UpdateOnline(string workspaceId, bool online)
    {
        if (Workspaces.GetValueOrDefault(workspaceId) is { } ws) ws.Online = online;
    }

    // 测试夹具不触发注册表变更：显式空访问器，避免「永不引发」的 field-like 事件告警。
    public event Action<IReadOnlyList<WorkspaceInfo>>? OnChanged { add { } remove { } }
}

internal sealed class FakeSink : IWorkerEventSink
{
    public List<WorkflowRun> StateEvents { get; } = [];
    public List<(string WorkspaceId, List<WorkflowListItem> Workflows)> ChangeEvents { get; } = [];
    public List<(string WorkspaceId, string WorkflowId)> FocusEvents { get; } = [];
    public List<(string WorkspaceId, string WorkflowId, WorkflowDiagnostics Diag)> DiagEvents { get; } = [];
    public List<(string WorkspaceId, string WorkflowId, string Path)> ExportEvents { get; } = [];
    public List<string> Logs { get; } = [];

    public void WorkflowState(string workspaceId, string workflowId, WorkflowRun run, string? lastError, string? reportPath)
        => StateEvents.Add(run);

    public void WorkflowChanged(string workspaceId, IReadOnlyList<WorkflowListItem> workflows)
        => ChangeEvents.Add((workspaceId, workflows.ToList()));

    public void WorkflowFocus(string workspaceId, string workflowId)
        => FocusEvents.Add((workspaceId, workflowId));

    public void WorkflowDiagnostics(string workspaceId, string workflowId, WorkflowDiagnostics diag)
        => DiagEvents.Add((workspaceId, workflowId, diag));

    public void WorkflowExported(string workspaceId, string workflowId, string path)
        => ExportEvents.Add((workspaceId, workflowId, path));

    public void WorkflowScript(string workflowId, string script, WorkflowDiagnostics? diagnostics,
        string? metaName, string? metaDescription, string? filePath, string? storage) { }

    public void WorkspaceChanged(IReadOnlyList<WorkspaceInfo> workspaces) { }
    public void WorkerChanged(string workspaceId, WorkerListItem worker) { }
    public void WorkerRemoved(string workspaceId, string workerId) { }
    public void WorkerFocus(string workspaceId, string workerId) { }
    public void WorkerChunk(string workspaceId, string workerId, string localId, WorkerMessageRecord record, long revision) { }
    public void WorkerMessages(string workspaceId, string workerId, string localId, List<WorkerMessageRecord> messages, bool truncated, long revision) { }
    public void WorkerStatus(string workspaceId, string workerId, string? localId, string status, bool? busy) { }
    public void WorkerMetrics(string workspaceId, string workerId, int pid, double cpuPercent, long memBytes, double uptimeSec) { }
    public void PermissionRequested(string workspaceId, PendingPermissionInfo info) { }
    public void PermissionResolved(string workspaceId, string requestId) { }
    public void ConfirmRequested(string workspaceId, PendingConfirmInfo info) { }
    public void ConfirmResolved(string workspaceId, string requestId) { }
    public void ElicitationRequested(string workspaceId, PendingElicitationInfo info) { }
    public void ElicitationResolved(string workspaceId, string requestId) { }
    public void PlanRequested(string workspaceId, PendingPlanInfo info) { }
    public void PlanResolved(string workspaceId, string requestId) { }
    public void SpectatorsChanged(IReadOnlyList<SubagentSpectatorUi> spectators) { }
    public void AgentsChanged(string? workspaceId, IReadOnlyList<AgentNameEntry> names) { }
    public void Log(string level, string message) => Logs.Add($"{level}: {message}");
}

/// <summary>
/// Echo / scripted dispatch。默认 assistantText = "echo:&lt;prompt&gt;"；可按 duty
/// 或第 N 次调用注入自定义响应。AgentAsync 内部 Task.Delay 让并发（parallel）真实重叠。
/// </summary>
internal sealed class FakeDispatch : IWorkflowWorkerDispatch, IWorkflowPrimaryNotify
{
    private Func<string, string, string, JsonObject> _responder;
    private int _inFlight;

    public List<string> Prompts { get; } = [];
    public List<string> Duties { get; } = [];
    public List<string?> Labels { get; } = [];
    public List<string> RunLogPaths { get; } = [];
    public List<string> NotifyTexts { get; } = [];
    public List<WorkerListItem> IdleWorkers { get; } = [];
    public List<(string Tool, JsonObject Args)> ToolCalls { get; } = [];
    public int DelayMs { get; set; } = 15;
    /// <summary>门闩：非空时 agent 调用在返回前 await 它，用来把「运行中」窗口钉住（固定 Delay 在 CI 负载下会提前结束）。</summary>
    public Task? RespondGate { get; set; }
    public int MaxInFlight { get; private set; }
    public Func<string, JsonObject, HostToolShape>? ToolResponder { get; set; }

    public sealed record HostToolShape(bool Ok, JsonNode? Value, string? Code, string? Message);

    public FakeDispatch()
    {
        _responder = (workflowName, prompt, duty) => new JsonObject
        {
            ["ok"] = true,
            ["agentId"] = $"w-{duty}",
            ["assistantText"] = $"echo:{prompt}",
        };
    }

    public void SetResponder(Func<string, string, string, JsonObject> responder) => _responder = responder;

    public async Task<JsonObject> AgentAsync(string workflowName, string prompt, string duty, string? label,
        string? phase, JsonObject? outputSchema, string? capabilityMode, string runLogPath, CancellationToken ct)
    {
        Prompts.Add(prompt);
        Duties.Add(duty);
        Labels.Add(label);
        if (runLogPath.Length > 0) RunLogPaths.Add(runLogPath);
        var n = Interlocked.Increment(ref _inFlight);
        if (n > MaxInFlight) MaxInFlight = n;
        try
        {
            if (DelayMs > 0) await Task.Delay(DelayMs, ct);
            if (RespondGate is { } gate) await gate.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            return _responder(workflowName, prompt, duty);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    public async Task<JsonObject> HostToolAsync(string toolName, JsonObject args, CancellationToken ct)
    {
        ToolCalls.Add((toolName, (JsonObject)JsonNode.Parse(args.ToJsonString())!));
        if (DelayMs > 0) await Task.Delay(DelayMs, ct);
        if (ToolResponder is not null)
        {
            var r = ToolResponder(toolName, args);
            return r.Ok
                ? new JsonObject { ["ok"] = true, ["value"] = r.Value }
                : new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = r.Code, ["message"] = r.Message } };
        }
        return new JsonObject { ["ok"] = true, ["value"] = "tool-ok" };
    }

    public IReadOnlyList<WorkerListItem> ListIdleWorkers(string workspaceId, string duty) =>
        IdleWorkers.Where(w => w.Duty == duty).ToList();

    public void NotifyPrimary(string workspaceId, string text) => NotifyTexts.Add(text);

    public static WorkerListItem Worker(string id, string duty) => new()
    {
        WorkerId = id,
        WorkspaceId = "ws",
        Duty = duty,
        Status = "idle",
    };
}
