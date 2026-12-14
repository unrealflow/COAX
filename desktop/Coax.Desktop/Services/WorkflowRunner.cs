using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Config;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;

namespace Coax.Desktop.Services;

/// <summary>单工作区注册表（桌面版只有一个工作区，替代 server 的 WorkspaceRegistry）。</summary>
public sealed class CoaxWorkspaceRegistry : IWorkspaceRegistry
{
    private readonly WorkspaceInfo _info;

    public CoaxWorkspaceRegistry(string workspaceId, string path)
    {
        _info = new WorkspaceInfo
        {
            WorkspaceId = workspaceId,
            WorkspacePath = path,
            Name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name ? name : path,
            Online = true,
            RegisteredAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            LastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ContextWindow = null,
            PluginPid = Environment.ProcessId,
        };
    }

    public event Action<IReadOnlyList<WorkspaceInfo>>? OnChanged;

    public WorkspaceInfo? Get(string workspaceId) =>
        string.Equals(workspaceId, _info.WorkspaceId, StringComparison.Ordinal) ? _info : null;

    public WorkspaceInfo? GetByPath(string workspacePath) =>
        string.Equals(Path.GetFullPath(workspacePath), Path.GetFullPath(_info.WorkspacePath), StringComparison.OrdinalIgnoreCase)
            ? _info
            : null;

    public IReadOnlyList<WorkspaceInfo> All() => [_info];

    public void UpdateOnline(string workspaceId, bool online)
    {
        if (!string.Equals(workspaceId, _info.WorkspaceId, StringComparison.Ordinal)) return;
        _info.Online = online;
        _info.LastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        OnChanged?.Invoke(All());
    }
}

/// <summary>workflow 引擎事件汇聚：保留面板需要的最新状态，其余只记日志。</summary>
public sealed class WorkflowEventSink : IWorkerEventSink
{
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, WorkflowRun> _runs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _scripts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WorkflowDiagnostics> _diag = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private List<WorkflowListItem> _workflows = [];
    private List<SubagentSpectatorUi> _spectators = [];
    private List<AgentNameEntry> _agents = [];

    public WorkflowEventSink(Action<string>? log = null) => _log = log;

    /// <summary>任一帧到达（面板刷新用）。</summary>
    public event Action? Changed;

    public IReadOnlyList<WorkflowListItem> Workflows
    {
        get { lock (_gate) return [.. _workflows]; }
    }

    public IReadOnlyList<SubagentSpectatorUi> Spectators
    {
        get { lock (_gate) return _spectators.Select(CloneSpectator).ToList(); }
    }

    public IReadOnlyList<AgentNameEntry> Agents
    {
        get { lock (_gate) return [.. _agents]; }
    }

    public WorkflowRun? Run(string workflowId) =>
        _runs.TryGetValue(workflowId, out var run) ? CloneRun(run) : null;

    /// <summary>只读：是否有 workflow 正在写盘（paused 是等恢复，不算忙）。</summary>
    public bool AnyRunning() => _runs.Values.Any(run => run.Status == "running");

    public string? Script(string workflowId) =>
        _scripts.TryGetValue(workflowId, out var script) ? script : null;

    public WorkflowDiagnostics? Diagnostics(string workflowId) =>
        _diag.TryGetValue(workflowId, out var diag) ? diag : null;

    public void WorkspaceChanged(IReadOnlyList<WorkspaceInfo> workspaces) => Fire();

    public void WorkerChanged(string workspaceId, WorkerListItem worker) => Fire();

    public void WorkerRemoved(string workspaceId, string workerId) => Fire();

    public void WorkerFocus(string workspaceId, string workerId) { }

    public void WorkerChunk(string workspaceId, string workerId, string localId, WorkerMessageRecord record, long revision) => Fire();

    public void WorkerMessages(string workspaceId, string workerId, string localId, List<WorkerMessageRecord> messages, bool truncated, long revision) => Fire();

    public void WorkerStatus(string workspaceId, string workerId, string? localId, string status, bool? busy) => Fire();

    public void WorkerMetrics(string workspaceId, string workerId, int pid, double cpuPercent, long memBytes, double uptimeSec) { }

    public void PermissionRequested(string workspaceId, PendingPermissionInfo info) => _log?.Invoke("workflow 权限请求：" + info.ToolName);

    public void PermissionResolved(string workspaceId, string requestId) { }

    public void ConfirmRequested(string workspaceId, PendingConfirmInfo info) => _log?.Invoke("workflow 脏文件确认：" + info.Path);

    public void ConfirmResolved(string workspaceId, string requestId) { }

    public void ElicitationRequested(string workspaceId, PendingElicitationInfo info) => _log?.Invoke("workflow 提问：" + (info.Message ?? ""));

    public void ElicitationResolved(string workspaceId, string requestId) { }

    public void PlanRequested(string workspaceId, PendingPlanInfo info) { }

    public void PlanResolved(string workspaceId, string requestId) { }

    public void WorkflowChanged(string workspaceId, IReadOnlyList<WorkflowListItem> workflows)
    {
        lock (_gate) _workflows = [.. workflows];
        Fire();
    }

    public void WorkflowScript(string workflowId, string script, WorkflowDiagnostics? diagnostics,
        string? metaName, string? metaDescription, string? filePath, string? storage)
    {
        _scripts[workflowId] = script;
        if (diagnostics is not null) _diag[workflowId] = diagnostics;
        Fire();
    }

    public void WorkflowState(string workspaceId, string workflowId, WorkflowRun run, string? lastError, string? reportPath)
    {
        if (lastError is not null) run.LastError ??= lastError;
        if (reportPath is not null) run.ReportPath ??= reportPath;
        _runs[workflowId] = run;
        Fire();
    }

    public void WorkflowFocus(string workspaceId, string workflowId) { }

    public void WorkflowDiagnostics(string workspaceId, string workflowId, WorkflowDiagnostics diag)
    {
        _diag[workflowId] = diag;
        Fire();
    }

    public void WorkflowExported(string workspaceId, string workflowId, string path) =>
        _log?.Invoke($"workflow 导出：{path}");

    public void SpectatorsChanged(IReadOnlyList<SubagentSpectatorUi> spectators)
    {
        lock (_gate) _spectators = [.. spectators];
        Fire();
    }

    public void AgentsChanged(string? workspaceId, IReadOnlyList<AgentNameEntry> names)
    {
        lock (_gate) _agents = [.. names];
        Fire();
    }

    public void Log(string level, string message)
    {
        if (level is "error" or "warn") _log?.Invoke($"workflow {level}: {message}");
    }

    private void Fire()
    {
        try { Changed?.Invoke(); } catch (Exception) { /* UI 已关闭 */ }
    }

    private static WorkflowRun CloneRun(WorkflowRun run) => new()
    {
        RunId = run.RunId,
        WorkflowId = run.WorkflowId,
        Name = run.Name,
        Status = run.Status,
        Steps = [.. run.Steps.Select(s => new WorkflowStepRun
        {
            Id = s.Id,
            Duty = s.Duty,
            Status = s.Status,
            SkippedReason = s.SkippedReason,
            ExportPath = s.ExportPath,
            LastError = s.LastError,
        })],
        Events = [.. run.Events.Select(e => new WorkflowEventRecord { At = e.At, Kind = e.Kind, Message = e.Message })],
        CurrentPhase = run.CurrentPhase,
        ReportPath = run.ReportPath,
        LastError = run.LastError,
        Result = run.Result,
        Pause = run.Pause is null ? null : new WorkflowPauseInfo { Kind = run.Pause.Kind, Message = run.Pause.Message },
    };

    private static SubagentSpectatorUi CloneSpectator(SubagentSpectatorUi s) => new()
    {
        Id = s.Id,
        Label = s.Label,
        Status = s.Status,
        StartedAt = s.StartedAt,
        ToolLineId = s.ToolLineId,
        ToolCallId = s.ToolCallId,
        Messages = [.. s.Messages],
        MessagesTruncated = s.MessagesTruncated,
    };
}

/// <summary>
/// workflow 运行器（plan §4.7）：直接复用 Core 的纯 C# Rhai 引擎 <see cref="WorkflowEngine"/>，
/// 派发接缝回到 <see cref="WorkerPool"/>（agent 步）与宿主工具桥（host 工具步）。
/// 脚本存储、DAG、预算、暂停/恢复、运行报告与 ChatACP 同规格。
/// </summary>
public sealed class WorkflowRunner : IAsyncDisposable
{
    /// <summary>该工作区库根（W5：workflow.workspaceLib 必须指向本工作区目录）。</summary>
    public string Cwd { get; }

    private readonly WorkerPool _pool;
    private readonly AgentsConfig _config;
    private readonly CoaxWorkspaceRegistry _registry;
    private readonly WorkflowEventSink _sink;
    private readonly WorkflowEngine _engine;
    private readonly Action<string>? _log;

    public WorkflowRunner(
        string cwd, string workspaceId, WorkerPool pool,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> hostTool,
        Action<string>? log = null)
    {
        _pool = pool;
        _log = log;
        _config = new AgentsConfig();
        Cwd = cwd;
        _registry = new CoaxWorkspaceRegistry(workspaceId, cwd);
        _sink = new WorkflowEventSink(log);
        _sink.Changed += () => Changed?.Invoke();
        _engine = new WorkflowEngine(new Dispatch(pool, hostTool), _config, _registry, _sink);
    }

    /// <summary>workflow 状态变化（面板刷新）。</summary>
    public event Action? Changed;

    public IReadOnlyList<WorkflowListItem> List() => _engine.List(_registry.All()[0].WorkspaceId);

    public List<WorkflowScriptCatalogEntry> Catalog() => _engine.Catalog(_registry.All()[0].WorkspaceId);

    public WorkflowScriptResult Select(string? workflowId) => _engine.Select(_registry.All()[0].WorkspaceId, workflowId);

    public WorkflowScriptResult UpdateScript(string workflowId, string script) => _engine.UpdateScript(workflowId, script);

    public WorkflowScriptResult Create(string label, string storage = "auto") =>
        _engine.Create(_registry.All()[0].WorkspaceId, label, storage);

    public WorkflowScriptResult Import(string path) =>
        _engine.Import(_registry.All()[0].WorkspaceId, path);

    public WorkflowDiagnostics Validate(string workflowId, bool deep = true) => _engine.Validate(workflowId, deep);

    public string Export(string workflowId) => _engine.Export(_registry.All()[0].WorkspaceId, workflowId);

    /// <summary>库内新建（label 作为 stem，storage=workspace/global/auto）。</summary>
    public WorkflowScriptResult CreateIn(string label, string storage) =>
        _engine.Create(_registry.All()[0].WorkspaceId, label, storage);

    /// <summary>另存为新脚本（复制当前编辑槽内容到新 stem）。</summary>
    public WorkflowScriptResult SaveAs(string workflowId, string name) => _engine.SaveAs(workflowId, name);

    /// <summary>重命名脚本文件（stem 变更，扩展名保持 .rhai）。</summary>
    public WorkflowScriptResult Rename(string workflowId, string currentStem, string newStem) =>
        _engine.Rename(workflowId, currentStem, newStem);

    /// <summary>在 workspace / global 两个库根之间移动脚本。</summary>
    public WorkflowScriptResult MoveTo(string workflowId, string storage) => _engine.MoveTo(workflowId, storage);

    /// <summary>删除库内脚本（内置槽受引擎保护，会抛 WorkerServerException）。</summary>
    public void Delete(string workflowId) => _engine.Delete(_registry.All()[0].WorkspaceId, workflowId);

    /// <summary>在资源管理器里选中脚本文件（返回路径与是否调用成功）。</summary>
    public (string Path, bool Shown) Reveal(string workflowId) => _engine.ShowInExplorer(workflowId);

    public void Stop(string workflowId) => _engine.Stop(workflowId);

    public WorkflowRun? Run(string workflowId) => _sink.Run(workflowId);

    /// <summary>只读：是否有 workflow 正在写盘（含编排派发的次要任务）。</summary>
    public bool AnyRunning() => _sink.AnyRunning();

    public string? ScriptText(string workflowId) => _sink.Script(workflowId);

    public WorkflowDiagnostics? Diagnostics(string workflowId) => _sink.Diagnostics(workflowId);

    /// <summary>workflow 侧的子代理旁观（与 WorkerPool 的观察镜像合并展示）。</summary>
    public IReadOnlyList<SubagentSpectatorUi> Spectators() => _sink.Spectators;

    public IReadOnlyList<AgentNameEntry> AgentNames() => _sink.Agents;

    public string WorkspaceId => _registry.All()[0].WorkspaceId;

    /// <summary>按脚本名 / preset / workflowId 运行（MCP <c>workers</c> 的 <c>run_workflow</c> 与面板共用）。</summary>
    public async Task<JsonObject> RunAsync(string? workflow, string? input, bool notifyPrimary,
        bool? wait = null, int? timeoutMs = null, CancellationToken ct = default)
    {
        var ws = _registry.All()[0].WorkspaceId;
        try
        {
            var args = new WorkersToolArgs
            {
                Mode = WorkersToolMode.RunWorkflow,
                Input = input,
                NotifyPrimaryOnComplete = notifyPrimary,
                Wait = wait,
                TimeoutMs = timeoutMs,
            };
            // workflow 参数按 ChatACP 的优先级落位：库内 id/名字 → workflowId；磁盘脚本 → scriptFile；其余当 preset。
            var target = workflow?.Trim();
            if (!string.IsNullOrEmpty(target))
            {
                if (target.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase) ||
                    _engine.List(ws).Any(w => string.Equals(w.WorkflowId, target, StringComparison.OrdinalIgnoreCase) ||
                                              string.Equals(w.Name, target, StringComparison.OrdinalIgnoreCase)))
                {
                    args.WorkflowId = target;
                }
                else if (File.Exists(target))
                {
                    args.ScriptFile = target;
                }
                else
                {
                    args.PresetId = target;
                }
            }
            var caller = new ToolCallerContext
            {
                CallerRole = "primary",
                CallerChannel = "mcp",
                WorkspaceId = ws,
            };
            var run = await _engine.RunByPresetOrIdAsync(ws, args, caller, ct).ConfigureAwait(false);
            return Describe(run);
        }
        catch (Exception ex)
        {
            _log?.Invoke("workflow 运行失败：" + ex.Message);
            return new JsonObject { ["error"] = "WORKFLOW_RUN_FAILED", ["message"] = ex.Message };
        }
    }

    /// <summary>
    /// 运行一段宿主生成的脚本（编排的次要任务通道）：建一个独立槽位、写入脚本、按本次超时运行。
    /// <paramref name="runTimeoutMs"/> 为 0 表示本次 run 不限时；返回与 <see cref="RunAsync"/> 同形的运行快照。
    /// <paramref name="onProgress"/> 非空时每 400ms 回传一次运行中的快照（编排面板按 worker 终态刷新）。
    /// </summary>
    public async Task<JsonObject> RunScriptAsync(string script, string name, int runTimeoutMs, CancellationToken ct = default,
        Action<JsonObject>? onProgress = null)
    {
        string? workflowId = null;
        try
        {
            var created = Create(name);
            if (string.IsNullOrEmpty(created.WorkflowId))
                return new JsonObject { ["error"] = "WORKFLOW_CREATE_FAILED", ["message"] = "workflow 槽位创建失败" };
            workflowId = created.WorkflowId;
            var updated = UpdateScript(workflowId, script);
            if (updated.Diagnostics is { Ok: false } diag)
            {
                return new JsonObject
                {
                    ["error"] = "WORKFLOW_VALIDATION",
                    ["message"] = diag.Error ?? "脚本校验失败",
                    ["workflowId"] = workflowId,
                };
            }
            var runTask = _engine.RunAsync(WorkspaceId, workflowId, "", notifyPrimary: false,
                runTimeoutMs: runTimeoutMs, ct: ct);
            if (onProgress is not null)
                await PumpProgressAsync(workflowId, runTask, onProgress, ct).ConfigureAwait(false);
            var run = await runTask.ConfigureAwait(false);
            var snapshot = Describe(run);
            if (onProgress is not null)
            {
                try { onProgress(snapshot); }
                catch (Exception ex) { _log?.Invoke("编排进度回调异常：" + ex.Message); }
            }
            return snapshot;
        }
        catch (Exception ex)
        {
            _log?.Invoke("编排 workflow 运行失败：" + ex.Message);
            return new JsonObject { ["error"] = "WORKFLOW_RUN_FAILED", ["message"] = ex.Message };
        }
        finally
        {
            // The orchestrator slot is per run: success / validation failure / cancel all remove it.
            if (!string.IsNullOrEmpty(workflowId))
            {
                try { Delete(workflowId); }
                catch (Exception ex) { _log?.Invoke("编排 workflow 槽位清理失败：" + ex.Message); }
            }
        }
    }

    /// <summary>运行期间按 400ms 回传快照：编排面板要让 worker 终态尽早落到步骤行。</summary>
    private async Task PumpProgressAsync(string workflowId, Task runTask, Action<JsonObject> onProgress,
        CancellationToken ct)
    {
        try
        {
            while (!runTask.IsCompleted)
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
                if (runTask.IsCompleted) break;
                var run = _sink.Run(workflowId);
                if (run is null) continue;
                try { onProgress(Describe(run)); }
                catch (Exception ex) { _log?.Invoke("编排进度回调异常：" + ex.Message); }
            }
        }
        catch (OperationCanceledException)
        {
            // run 自己按取消收尾；这里只结束轮询。
        }
    }

    public async Task<JsonObject> WaitAsync(string workflowId, int timeoutMs, CancellationToken ct = default)
    {
        try
        {
            var run = await _engine.WaitAsync(workflowId, timeoutMs, ct).ConfigureAwait(false);
            return Describe(run);
        }
        catch (Exception ex)
        {
            return new JsonObject { ["error"] = "WORKFLOW_WAIT_FAILED", ["message"] = ex.Message };
        }
    }

    private static JsonObject Describe(WorkflowRun run) => new()
    {
        ["workflowId"] = run.WorkflowId,
        ["runId"] = run.RunId,
        ["name"] = run.Name,
        ["status"] = run.Status,
        ["reportPath"] = run.ReportPath,
        ["lastError"] = run.LastError,
        ["phase"] = run.CurrentPhase,
        ["steps"] = new JsonArray([.. run.Steps.Select(s => (JsonNode?)new JsonObject
        {
            ["id"] = s.Id,
            ["label"] = s.Label,
            ["duty"] = s.Duty,
            ["status"] = s.Status,
            ["skippedReason"] = s.SkippedReason,
            ["lastError"] = s.LastError,
        })]),
    };

    public async ValueTask DisposeAsync()
    {
        try { _engine.Dispose(); } catch (Exception) { /* 退出期竞态 */ }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>引擎 → worker 池 / 宿主工具桥的派发实现（零 spawn 语义：复用池内 idle worker）。</summary>
    private sealed class Dispatch(WorkerPool pool,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>> hostTool) : IWorkflowWorkerDispatch
    {
        public async Task<JsonObject> AgentAsync(string workflowName, string prompt, string duty, string? label,
            string? phase, JsonObject? outputSchema, string? capabilityMode, string runLogPath, CancellationToken ct)
        {
            if (!pool.Enabled) return new JsonObject { ["skipped"] = true, ["reason"] = "WORKERS_DISABLED" };
            duty = WorkerDuty.ResolveDuty(duty);
            if (capabilityMode is "readonly" && WorkerDuty.CanWrite(duty))
            {
                // 脚本声明只读时，可写职责降级为 reviewer，避免 workflow 里意外写盘。
                duty = WorkerDutyId.Reviewer;
            }

            // 角色 → 具体职责：合并职责 designer+reviewer 在场时服务 designer / reviewer 请求。
            duty = pool.ResolveDutyForRole(duty);

            var worker = await pool.CreateAsync(duty, label, null, false, ct).ConfigureAwait(false);
            var snapshot = pool.Snapshot(worker.WorkerId);
            if (snapshot is null || snapshot.Status == WorkerSlotStatus.Error)
            {
                return new JsonObject
                {
                    ["ok"] = false,
                    ["workerId"] = worker.WorkerId,
                    ["duty"] = duty,
                    ["lastError"] = snapshot?.LastError ?? "worker 不可用",
                };
            }

            // workflowTurn：这一步在等回合时，面板输入算细调（取消在途回合、作为同一步的下一回合接续）。
            var sent = await pool.SendAsync(worker.WorkerId, prompt, WorkerNotifyMode.None, ct,
                workflowTurn: true).ConfigureAwait(false);
            var ok = sent["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            return new JsonObject
            {
                ["ok"] = ok,
                ["success"] = ok,
                ["workerId"] = worker.WorkerId,
                ["agentId"] = worker.WorkerId,
                ["duty"] = duty,
                ["phase"] = phase,
                ["output"] = sent["assistantText"]?.DeepClone(),
                ["assistantText"] = sent["assistantText"]?.DeepClone(),
                ["writtenFiles"] = sent["writtenFiles"]?.DeepClone(),
                ["lastError"] = sent["message"]?.DeepClone(),
            };
        }

        public Task<JsonObject> HostToolAsync(string toolName, JsonObject args, CancellationToken ct) =>
            hostTool(toolName, args, ct);

        public IReadOnlyList<WorkerListItem> ListIdleWorkers(string workspaceId, string duty) =>
            pool.List().Where(w => w.Duty == duty && !w.Busy && w.Status == WorkerSlotStatus.Idle).ToList();
    }
}
