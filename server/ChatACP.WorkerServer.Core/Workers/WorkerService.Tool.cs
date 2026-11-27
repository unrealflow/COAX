using System.Diagnostics;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// /tool workers MCP 兼容面（§8.4，handleWorkersTool 1269-1376 + toolRunWorkflow
// 1659-1694 移植）与 workflow 引擎派发接缝（IWorkflowWorkerDispatch）。
// 永不信任 body 里的 caller 字段 — ToolCallerContext 由 HTTP 层注入。
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>workflow 引擎 run 接线请求（WorkflowRunToolRequest 同构）。</summary>
public sealed class WorkflowRunToolRequest
{
    public string? WorkflowId { get; set; }
    public string? WorkspaceId { get; set; }
    public string? ScriptFile { get; set; }
    public string? PresetId { get; set; }
    public string? Script { get; set; }
    public string? Name { get; set; }
    public string Input { get; set; } = "";
    public bool Wait { get; set; }
    public int TimeoutMs { get; set; }
    public bool NotifyPrimary { get; set; }
}

public partial class WorkerService
{
    /// <summary>P4 run_workflow 接线（index.ts 注入，无运行时循环依赖）。</summary>
    public void SetWorkflowRunner(Func<WorkflowRunToolRequest, Task<JsonObject?>>? runner) => _workflowRunner = runner;

    /// <summary>mode=wait + workflowId 接线。</summary>
    public void SetWorkflowWaitRunner(Func<string, int, Task<JsonObject?>>? runner) => _workflowWaitRunner = runner;

    /// <summary>mode=stop + workflowId 接线（返回 false = workflowId 不存在）。</summary>
    public void SetWorkflowStopRunner(Func<string, bool>? runner) => _workflowStopRunner = runner;

    // ───────────────────────────── /tool 入口 ─────────────────────────────

    public async Task<WorkersToolResult> HandleWorkersToolAsync(WorkersToolArgs args, ToolCallerContext caller)
    {
        var mode = (args.Mode ?? "").Trim();
        if (mode.Length == 0)
            return Fail(mode, ErrorCodes.MissingParam, "mode is required");
        if (!WorkersToolMode.IsKnown(mode))
            return Fail(mode, ErrorCodes.UnknownMode,
                $"Unknown mode. Valid: {string.Join(", ", WorkersToolMode.ReadOnly.Concat(WorkersToolMode.Mutation))}");

        var cfg = Cfg;
        if (!cfg.Enabled && mode != WorkersToolMode.List)
            return Fail(mode, ErrorCodes.ForbiddenMode, "workers.enabled is false in agents.json");
        if (!cfg.Enabled && mode == WorkersToolMode.List)
            return Ok(WorkersToolMode.List, new JsonObject { ["workers"] = new JsonArray(), ["enabled"] = false });

        var callerRole = caller.CallerRole == "worker" ? "worker" : "primary";
        // run_workflow 编排入口在面板/主侧：worker caller 一律拒绝。
        if (mode == WorkersToolMode.RunWorkflow && callerRole == "worker")
            return Fail(mode, ErrorCodes.ForbiddenMode, "run_workflow is primary-only");
        if (callerRole == "worker")
        {
            if (cfg.InjectMcpToWorkers == "false")
                return Fail(mode, ErrorCodes.ForbiddenMode, "workers MCP disabled for worker processes");
            // send is allowed for mutual orchestration even under readonly inject.
            if (cfg.InjectMcpToWorkers == "readonly" && mode is WorkersToolMode.Stop or WorkersToolMode.SetModel)
                return Fail(mode, ErrorCodes.ForbiddenMode, $"mode={mode} not allowed for worker callers (readonly)");
            if (mode is WorkersToolMode.Stop or WorkersToolMode.SetModel &&
                !cfg.WorkerMutations && cfg.InjectMcpToWorkers != "full")
                return Fail(mode, ErrorCodes.ForbiddenMode, "workerMutations is false");
        }

        try
        {
            switch (mode)
            {
                case WorkersToolMode.List:
                    return Ok(mode, BuildListData(args, caller, cfg));
                case WorkersToolMode.Wait:
                    return Ok(mode, await WaitAsync(args, caller).ConfigureAwait(false));
                case WorkersToolMode.Sessions:
                    return Ok(mode, BuildSessionsData(args, caller));
                case WorkersToolMode.Send:
                    return Ok(mode, await SendAsync(args, caller).ConfigureAwait(false));
                case WorkersToolMode.Stop:
                    return Ok(mode, await ToolStopAsync(args, caller).ConfigureAwait(false));
                case WorkersToolMode.SetModel:
                    return Ok(mode, await ToolSetModelAsync(args, caller).ConfigureAwait(false));
                case WorkersToolMode.RunWorkflow:
                    return Ok(mode, await ToolRunWorkflowAsync(args, caller).ConfigureAwait(false));
                default:
                    return Fail(mode, ErrorCodes.UnknownMode, "Unknown mode");
            }
        }
        catch (WorkerServerException err)
        {
            return Fail(mode, err.Code, err.Message);
        }
        catch (Exception err)
        {
            return Fail(mode, ErrorCodes.Internal, err.Message);
        }
    }

    private static WorkersToolResult Ok(string mode, object data) => new() { Ok = true, Mode = mode, Data = data };
    private static WorkersToolResult Fail(string mode, string code, string message) =>
        new() { Ok = false, Mode = mode, Error = new WorkersToolError { Code = code, Message = message } };

    /// <summary>mode=list 数据（agent 面 scoped；panel 跨区全量 + catalog opt-in）。</summary>
    private object BuildListData(WorkersToolArgs args, ToolCallerContext caller, WorkersConfigView cfg)
    {
        string? scope = null;
        if (caller.CallerChannel != "panel")
            scope = ResolveCallerWorkspace(args, caller);
        else if (!string.IsNullOrWhiteSpace(caller.WorkspaceId))
            scope = caller.WorkspaceId;
        var data = new JsonObject
        {
            ["workers"] = ListWorkers(scope).Select(w => (JsonNode)System.Text.Json.JsonSerializer.SerializeToNode(w, CoreWebJsonContext.Default.WorkerListItem)!).ToJsonArray(),
            ["enabled"] = cfg.Enabled,
            ["primaryCreateLocked"] = true,
        };
        if (args.IncludeCatalog == true)
        {
            data["availableAgents"] = GetAgentNames(null)
                .Select(n => (JsonNode)new JsonObject { ["name"] = n.Name, ["displayName"] = n.DisplayName, ["virtual"] = n.Virtual })
                .ToJsonArray();
            data["duties"] = WorkerDuty.ListDutyPresets()
                .Select(d => (JsonNode)System.Text.Json.JsonSerializer.SerializeToNode(d, CoreWebJsonContext.Default.WorkerDutyInfo)!).ToJsonArray();
            data["defaultDuty"] = WorkerDuty.DefaultDuty;
            // workflow 目录接线（WorkflowEngine 未注入时为空表）。
            var wfRunner = _workflowCatalogProvider;
            if (wfRunner is not null)
            {
                var (presets, workflows) = wfRunner();
                data["workflowPresets"] = presets;
                data["workflows"] = workflows;
            }
            else
            {
                data["workflowPresets"] = new JsonArray();
                data["workflows"] = new JsonArray();
            }
            data["hint"] =
                "Modes: list | wait | sessions | send | stop | set_model | run_workflow. " +
                "send targets must be idle (WORKER_BUSY if busy). " +
                "run_workflow is primary-only: workflowId > scriptFile > script > presetId + input; " +
                "MCP Primary defaults wait:false + notifyMode:primary (completion injects Primary); " +
                "HTTP defaults wait:true; after timedOut use mode=wait with workflowId once. " +
                "Spawn workers only from Workers panel. " +
                "Prefer send wait:true; after timedOut use mode=wait once. " +
                "status/messages/output/create removed (no poll / no tool create). " +
                "MCP primary send defaults to async notify (result via exportPath + metadata; " +
                "HTTP keeps blocking wait; includeMessages:true restores transcripts).";
        }
        return data;
    }

    /// <summary>list includeCatalog 的 workflow 目录接线（WorkflowEngine 注入）。</summary>
    private Func<(JsonArray Presets, JsonArray Workflows)>? _workflowCatalogProvider;

    public void SetWorkflowCatalogProvider(Func<(JsonArray Presets, JsonArray Workflows)>? provider) =>
        _workflowCatalogProvider = provider;

    private object BuildSessionsData(WorkersToolArgs args, ToolCallerContext caller)
    {
        var workspaceId = ResolveCallerWorkspace(args, caller);
        var slot = RequireScopedWorker(args.WorkerId, workspaceId);
        return new JsonObject
        {
            ["workerId"] = slot.WorkerId,
            ["sessions"] = SessionsOf(slot)
                .Select(s => (JsonNode)System.Text.Json.JsonSerializer.SerializeToNode(s, CoreWebJsonContext.Default.WorkerSessionInfo)!).ToJsonArray(),
        };
    }

    private async Task<object> ToolStopAsync(WorkersToolArgs args, ToolCallerContext caller)
    {
        var wid = (args.WorkflowId ?? "").Trim();
        if (wid.Length > 0)
        {
            var stopRunner = _workflowStopRunner
                             ?? throw Err(ErrorCodes.WorkflowValidation, "workflow stop runner unavailable (WorkflowService not wired)");
            // 未知 id → WORKFLOW_VALIDATION（与 worker 分支的 requireWorker 校验对称）。
            if (!stopRunner(wid))
                throw Err(ErrorCodes.WorkflowValidation, $"workflow not found: {wid}");
            return new JsonObject { ["workflowId"] = wid, ["stopped"] = true };
        }
        var workspaceId = ResolveCallerWorkspace(args, caller);
        var slot = RequireScopedWorker(args.WorkerId, workspaceId);
        // MCP 路径：stop 不清 lastUsed（面板删除才清，§6.9）。
        await StopCoreAsync(slot, args.Force == true, forgetLastUsed: false).ConfigureAwait(false);
        return new JsonObject { ["workerId"] = slot.WorkerId, ["stopped"] = true };
    }

    private async Task<object> ToolSetModelAsync(WorkersToolArgs args, ToolCallerContext caller)
    {
        var modelId = (args.ModelId ?? "").Trim();
        if (modelId.Length == 0) throw Err(ErrorCodes.MissingParam, "modelId is required for set_model");
        var workspaceId = ResolveCallerWorkspace(args, caller);
        var slot = RequireScopedWorker(args.WorkerId, workspaceId);
        var sess = ResolveSession(slot, args.LocalId, args.SessionId);
        if (!await TrySelectModelAsync(sess, modelId).ConfigureAwait(false))
            throw Err(ErrorCodes.SetModelFailed, $"set_model failed: {modelId}");
        slot.PreferredModelId = modelId;
        lock (_stateLock) slot.LastActiveAt = Now;
        PatchLastUsedSafe(slot.Duty, "", null, modelId);
        FireWorkerChanged(slot);
        var info = sess.Manager.GetSessionInfo(sess.SessionId ?? "");
        return new JsonObject
        {
            ["workerId"] = slot.WorkerId,
            ["localId"] = sess.LocalId,
            ["modelId"] = string.IsNullOrEmpty(info.CurrentModelId) ? modelId : info.CurrentModelId,
            ["availableModels"] = info.Models
                .Select(m => (JsonNode)new JsonObject { ["modelId"] = m.ModelId, ["name"] = m.Name }).ToJsonArray(),
        };
    }

    /// <summary>toolRunWorkflow 移植（MCP Primary 默认 wait:false + notify primary；HTTP 默认 wait:true）。</summary>
    private async Task<JsonObject> ToolRunWorkflowAsync(WorkersToolArgs args, ToolCallerContext caller)
    {
        var workspaceId = ResolveCallerWorkspace(args, caller);
        var isMcp = caller.CallerChannel == "mcp";
        var notifyMode = ResolveNotifyMode(args, isMcp ? WorkerNotifyMode.Primary : WorkerNotifyMode.None);
        if (notifyMode == WorkerNotifyMode.Next)
            throw Err(ErrorCodes.NotifyNextUnsupported,
                "workflow runs are engine-awaited (steps self-chain); notifyMode next is not supported");
        if (notifyMode != WorkerNotifyMode.None)
            GatesPrimaryNotify(workspaceId, caller);
        var wait = notifyMode == WorkerNotifyMode.Primary ? args.Wait == true : args.Wait != false;
        var runner = _workflowRunner
                     ?? throw Err(ErrorCodes.WorkflowValidation, "workflow runner unavailable (WorkflowService not wired)");
        var data = await runner(new WorkflowRunToolRequest
        {
            WorkflowId = args.WorkflowId,
            WorkspaceId = workspaceId,
            ScriptFile = args.ScriptFile,
            PresetId = args.PresetId,
            Script = args.Script,
            Name = args.Name,
            Input = args.Input ?? "",
            Wait = wait,
            TimeoutMs = ClampTimeoutMs(args.TimeoutMs, _opts),
            NotifyPrimary = notifyMode == WorkerNotifyMode.Primary,
        }).ConfigureAwait(false);
        return data ?? throw Err(ErrorCodes.WorkflowValidation, "workflow runner returned no data");
    }

    // ───────────────────────────── IWorkflowWorkerDispatch ─────────────────────────────

    /// <summary>workflow 引擎的 idle worker 目录（lease 判定用；hub 不参与 duty 池）。</summary>
    public IReadOnlyList<WorkerListItem> ListIdleWorkers(string workspaceId, string duty) =>
        PoolSlots(workspaceId)
            .Where(w => w.Role != WorkerSlot.RoleHub && w.Duty == WorkerDuty.ResolveDuty(duty) && !IsSlotBusy(w))
            .Select(ToListItem)
            .ToList();

    /// <summary>
    /// Workflow agent() 派发（零 spawn）：按 duty 找 idle worker（复用 ensureWorker
    /// 语义但 caller=workflow — 只复用，busy/缺失不建实体）→ 组合
    /// `[workflow:&lt;name&gt; · agent:&lt;seq&gt; &lt;duty&gt;]` 前缀 + duty inject
    /// + schema/日志路径 → send 等回合结束。tokens_used 恒 0（TS 版就是 stub）。
    /// 无 idle worker → skipped:true（引擎决定 skip 语义）。
    /// </summary>
    public async Task<JsonObject> AgentAsync(string workflowName, string prompt, string duty, string? label, string? phase,
        JsonObject? outputSchema, string? capabilityMode, string runLogPath, CancellationToken ct)
    {
        var startedAt = Environment.TickCount64;
        var dutyId = WorkerDuty.ResolveDuty(duty);
        // 作用域：label 前缀判 wf: 由引擎管理；池查找顺序 = 全部已注册 workspace。
        string? workspaceId = null;
        WorkerSlot targetSlot = null!;
        WorkerSession targetSess = null!;
        foreach (var ws in _registry.All())
        {
            var pool = PoolSlots(ws.WorkspaceId)
                .Where(s => s.Role != WorkerSlot.RoleHub && s.Duty == dutyId && !IsSlotBusy(s))
                .OrderByDescending(s => s.LastActiveAt)
                .ToList();
            if (pool.Count > 0)
            {
                workspaceId = ws.WorkspaceId;
                targetSlot = pool[0];
                targetSess = ResolveSession(targetSlot, null, null);
                break;
            }
        }
        if (workspaceId is null)
        {
            // 无匹配 idle worker（busy/缺失）→ skipped（WORKER_BUSY / PRIMARY_CREATE_LOCKED 语义收敛）
            var reason = PoolSlots(null).Any(s => s.Duty == dutyId)
                ? $"{ErrorCodes.WorkerBusy} (all workers for duty={dutyId} are busy)"
                : $"{ErrorCodes.PrimaryCreateLocked} (no existing worker for duty={dutyId}; workflow never spawns)";
            return WorkflowAgentResult("", success: false, output: null, cancelled: false,
                durationMs: Environment.TickCount64 - startedAt, exportPath: null, skipped: true, lastError: reason);
        }

        var seq = Interlocked.Increment(ref _workflowAgentSeq);
        // 组合 send 文本（workflowHost.ts 161-176 同形）。
        var sendText = $"[workflow:{workflowName} · agent:{seq} {dutyId}{(string.IsNullOrEmpty(label) ? "" : $" {label}")}]\n";
        sendText += WorkerDuty.BuildDutyInjectPrompt(dutyId) + "\n";
        if (!string.IsNullOrEmpty(capabilityMode))
        {
            sendText += $"capability_mode={capabilityMode}：";
            if (capabilityMode == "read-only") sendText += "不要写文件。\n";
        }
        sendText += prompt.Length > 12_000 ? prompt[..12_000] : prompt;
        if (outputSchema is not null)
        {
            sendText += "\n\n只输出符合以下 JSON Schema 的 JSON 对象：\n" + outputSchema.ToJsonString(JsonOpts);
        }
        if (!string.IsNullOrEmpty(runLogPath))
        {
            sendText += $"\n\n[workflow 日志] 当前 workflow 运行日志（含各步骤导出文件路径）：{runLogPath}";
        }

        // abort → cancelActive（Stop 时同步中断在途回合）
        CancellationTokenRegistration reg = default;
        try
        {
            reg = ct.Register(() =>
            {
                try { Cancel(targetSlot.WorkerId, targetSess.LocalId); }
                catch { /* ignore */ }
            });
        }
        catch
        {
            // ct may already be cancelled
        }

        ResetWrittenFilesBanner(targetSlot);
        var writesBefore = targetSlot.WrittenFiles.Count;
        string? caught = null;
        try
        {
            await EnqueueOrSendAsync(targetSlot, targetSess, sendText, "panel", wait: true, skipDutyCompose: true).ConfigureAwait(false);
            if (ct.IsCancellationRequested) caught = "cancelled";
        }
        catch (Exception err)
        {
            caught = err.Message;
        }
        finally
        {
            await reg.DisposeAsync().ConfigureAwait(false);
        }
        var lastError = caught ?? targetSess.LastError;
        var ok = lastError is null && !ct.IsCancellationRequested;
        string? assistantText;
        lock (_stateLock)
            assistantText = LatestTurnAssistantText(targetSess.Messages) ?? JoinAssistantText(targetSess.Messages);
        return WorkflowAgentResult(
            targetSlot.WorkerId,
            ok,
            assistantText,
            cancelled: !ok && ct.IsCancellationRequested,
            durationMs: Environment.TickCount64 - startedAt,
            exportPath: targetSess.LastExport?.Path,
            skipped: false,
            lastError);
    }

    private static JsonObject WorkflowAgentResult(string agentId, bool success, string? output, bool cancelled,
        long durationMs, string? exportPath, bool skipped, string? lastError) => new()
    {
        // snake_case：契约固定为 WorkflowAgentResult 输出 schema（测试与引擎都按此读取）。
        ["agent_id"] = agentId,
        ["success"] = success,
        ["output"] = output,
        ["cancelled"] = cancelled,
        ["tokens_used"] = 0L, // 恒 0（TS workflowHost stub，照实保留）
        ["duration_ms"] = durationMs,
        ["export_path"] = exportPath,
        ["skipped"] = skipped,
        ["last_error"] = lastError,
    };

    /// <summary>
    /// workflow 宿主工具（primary 身份）：fs 读类原生；write_file 走 developer 门闩
    /// 写管线（§7 收紧）；get_errors 经 bridge；run_terminal / git_diff_since 原生。
    /// workspaceId 可经 args["workspaceId"] 传入；缺省取第一个已注册 workspace。
    /// </summary>
    public async Task<JsonObject> HostToolAsync(string toolName, JsonObject args, CancellationToken ct)
    {
        var workspace = ResolveHostToolWorkspace(args);
        var wsPath = workspace.WorkspacePath;
        switch (toolName)
        {
            case "read_file":
            {
                var path = args["path"]?.GetValue<string>() ?? "";
                var content = WritePipeline.ReadTextFile(wsPath, path);
                return new JsonObject
                {
                    ["ok"] = content is not null,
                    ["exists"] = content is not null,
                    ["content"] = content,
                    ["path"] = path,
                };
            }
            case "list_dir":
            {
                var path = args["path"]?.GetValue<string>() ?? "";
                var abs = WritePipeline.ResolveAbsolute(string.IsNullOrEmpty(path) ? "." : path, wsPath);
                var entries = new JsonArray();
                if (Directory.Exists(abs))
                {
                    foreach (var dir in Directory.EnumerateDirectories(abs).Take(500))
                        entries.AddNode((JsonNode)new JsonObject { ["name"] = Path.GetFileName(dir), ["type"] = "dir" });
                    foreach (var file in Directory.EnumerateFiles(abs).Take(500))
                    {
                        long size = 0;
                        try { size = new FileInfo(file).Length; } catch { /* ignore */ }
                        entries.AddNode((JsonNode)new JsonObject { ["name"] = Path.GetFileName(file), ["type"] = "file", ["size"] = size });
                    }
                }
                return new JsonObject { ["ok"] = true, ["path"] = abs, ["entries"] = entries };
            }
            case "create_directory":
            {
                var path = args["path"]?.GetValue<string>() ?? "";
                var abs = WritePipeline.ResolveAbsolute(path, wsPath);
                if (!WorkerDuty.IsInsideWorkspace(abs, [wsPath]))
                    throw Err(ErrorCodes.CwdOutsideWorkspace, $"path outside workspace: {abs}");
                Directory.CreateDirectory(abs);
                return new JsonObject { ["ok"] = true, ["path"] = abs };
            }
            case "file_search":
            {
                var pattern = args["pattern"]?.GetValue<string>() ?? "*";
                var files = new JsonArray();
                try
                {
                    foreach (var f in Directory.EnumerateFiles(wsPath, pattern, SearchOption.AllDirectories).Take(200))
                        files.AddValue(f);
                }
                catch (Exception err)
                {
                    return new JsonObject { ["ok"] = false, ["error"] = err.Message, ["files"] = files };
                }
                return new JsonObject { ["ok"] = true, ["files"] = files };
            }
            case "grep_search":
            {
                var pattern = args["pattern"]?.GetValue<string>() ?? "";
                var matches = new JsonArray();
                if (pattern.Length > 0)
                {
                    System.Text.RegularExpressions.Regex? rx = null;
                    try { rx = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase); }
                    catch { rx = null; }
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(wsPath, "*", SearchOption.AllDirectories).Take(2000))
                        {
                            if (matches.Count >= 200) break;
                            string text;
                            try
                            {
                                var fi = new FileInfo(file);
                                if (fi.Length > 1_000_000) continue;
                                text = File.ReadAllText(file);
                            }
                            catch { continue; }
                            var lines = text.Split('\n');
                            for (var i = 0; i < lines.Length && matches.Count < 200; i++)
                            {
                                var hit = rx is not null
                                    ? rx.IsMatch(lines[i])
                                    : lines[i].Contains(pattern, StringComparison.OrdinalIgnoreCase);
                                if (!hit) continue;
                                matches.AddNode((JsonNode)new JsonObject
                                {
                                    ["path"] = file,
                                    ["line"] = i + 1,
                                    ["text"] = lines[i].Trim(),
                                });
                            }
                        }
                    }
                    catch (Exception err)
                    {
                        return new JsonObject { ["ok"] = false, ["error"] = err.Message, ["matches"] = matches };
                    }
                }
                return new JsonObject { ["ok"] = true, ["matches"] = matches };
            }
            case "write_file":
            {
                // 一律过写管线（developer duty 门闩 + 工作区边界 + stale-write + 回读校验）。
                var path = args["path"]?.GetValue<string>() ?? "";
                var content = args["content"]?.GetValue<string>() ?? "";
                var sess = MakePrimaryToolSession(workspace);
                var policy = _opts.DirtyFilePolicy ?? Cfg.DirtyFilePolicy;
                var abs = await WritePipeline.WriteAsync(new WritePipelineRequest
                {
                    WorkspaceId = workspace.WorkspaceId,
                    Duty = WorkerDutyId.Developer,
                    WorkspaceRoots = [wsPath],
                    Cwd = wsPath,
                    FilePath = path,
                    Content = content,
                    SnapshotStore = sess.SnapshotStore,
                    GuardEnabled = true,
                    PreserveEol = true,
                    DirtyFilePolicy = policy,
                    DirtyPathsQuery = DirtyPathsQueryFor(workspace.WorkspaceId, wsPath, policy),
                    ConfirmAsync = null, // workflow 宿主工具无面板 confirm 通道（面板收到 confirm 帧可另行处理）
                    HasConfirmClient = HasAnyClient(),
                    ConfirmTimeoutMs = _opts.ConfirmTimeoutMs,
                }).ConfigureAwait(false);
                return new JsonObject { ["ok"] = true, ["path"] = abs };
            }
            case "get_errors":
            {
                // v3：bridge 在线 → LSP 诊断；否则用配置的外部命令（getErrors.cmd）；未配置 → 空集。
                if (_bridge.IsOnline(workspace.WorkspaceId))
                {
                    var res = await _bridge.CallAsync(workspace.WorkspaceId, "get_errors", new JsonObject
                    {
                        ["uris"] = args["uris"]?.DeepClone() ?? new JsonArray(),
                    }).ConfigureAwait(false);
                    return res ?? new JsonObject { ["ok"] = true, ["errors"] = new JsonArray() };
                }
                if (!string.IsNullOrWhiteSpace(_opts.GetErrorsCmd))
                {
                    var res = await RunGetErrorsCmdAsync(_opts.GetErrorsCmd, wsPath, ct).ConfigureAwait(false);
                    return res;
                }
                return new JsonObject { ["ok"] = true, ["errors"] = new JsonArray() };
            }
            case "run_terminal":
            {
                var command = args["command"]?.GetValue<string>() ?? "";
                var shell = args["shell"]?.GetValue<string>() ?? "";
                var cwdArg = args["cwd"]?.GetValue<string>() ?? "";
                return await Task.Run(() => RunTerminal(command, shell, cwdArg, wsPath, ct), ct).ConfigureAwait(false);
            }
            case "git_diff_since":
            {
                var since = args["since"]?.GetValue<string>() ?? "";
                return await Task.Run(() => GitDiffSince(since, wsPath, ct), ct).ConfigureAwait(false);
            }
            default:
                throw Err(ErrorCodes.UnknownTool, $"unknown workflow host tool: {toolName}");
        }
    }

    /// <summary>
    /// 宿主工具 workspace 解析：args["workspaceId"] 优先；缺省取第一个已注册
    /// workspace（无注册 → NO_WORKSPACE）。
    /// </summary>
    private WorkspaceInfo ResolveHostToolWorkspace(JsonObject args)
    {
        var wsId = args["workspaceId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (!string.IsNullOrWhiteSpace(wsId))
        {
            var ws = _registry.Get(wsId) ?? throw Err(ErrorCodes.NoWorkspace, $"workspace not registered: {wsId}");
            return ws;
        }
        var all = _registry.All();
        if (all.Count == 0) throw Err(ErrorCodes.NoWorkspace, "no workspace registered");
        return all[0];
    }

    /// <summary>宿主工具用的会话级快照 store（primary 身份、无 duty 门闩 — 读类）。</summary>
    private WorkerSession MakePrimaryToolSession(WorkspaceInfo workspace)
    {
        // 不注册进池 — 仅承载 FsSnapshotStore 生命周期。
        return new WorkerSession { LocalId = "wf-host", Cwd = workspace.WorkspacePath };
    }

    /// <summary>v3 get_errors 外部命令（如 eslint/dotnet build）：运行并把 stdout 作为诊断文本。</summary>
    private static async Task<JsonObject> RunGetErrorsCmdAsync(string cmd, string wsPath, CancellationToken ct)
    {
        var result = new JsonObject { ["ok"] = true, ["errors"] = new JsonArray() };
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Directory.Exists(wsPath) ? wsPath : Directory.GetCurrentDirectory(),
            };
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/s");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(cmd);
            using var process = Process.Start(psi);
            if (process is null) return result;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                if (!process.WaitForExit(60_000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                    result["timed_out"] = true;
                }
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                result["cancelled"] = true;
            }
            var stdout = CapRing(stdoutTask.GetAwaiter().GetResult());
            var stderr = CapRing(stderrTask.GetAwaiter().GetResult());
            result["exit_code"] = process.HasExited ? process.ExitCode : -1;
            result["stdout"] = stdout;
            result["stderr"] = stderr;
            if (stdout.Length > 0) result["errors"] = new JsonArray(stdout);
        }
        catch (Exception err)
        {
            result["error"] = err.Message;
        }
        return result;
    }

    private static JsonObject RunTerminal(string command, string shell, string cwdArg, string wsPath, CancellationToken ct)    {
        var result = new JsonObject();
        if (string.IsNullOrWhiteSpace(command))
            throw Err(ErrorCodes.MissingParam, "command is required");
        var cwd = string.IsNullOrWhiteSpace(cwdArg) ? wsPath : WritePipeline.ResolveAbsolute(cwdArg, wsPath);
        var usePwsh = shell is "pwsh" or "powershell" || (shell.Length == 0 && FindPwsh() is not null);
        var stdout = new System.Text.StringBuilder();
        var stderr = new System.Text.StringBuilder();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = usePwsh ? (FindPwsh() ?? "powershell") : "cmd.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Directory.Exists(cwd) ? cwd : wsPath,
            };
            if (usePwsh) psi.ArgumentList.Add("-NoProfile");
            if (usePwsh) psi.ArgumentList.Add("-NonInteractive");
            if (usePwsh) psi.ArgumentList.Add("-Command");
            if (usePwsh) psi.ArgumentList.Add(command);
            else
            {
                psi.ArgumentList.Add("/d");
                psi.ArgumentList.Add("/s");
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add(command);
            }
            using var process = Process.Start(psi) ?? throw Err(ErrorCodes.Internal, "failed to start shell");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
            var outTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                if (!process.WaitForExit(120_000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                    result["timed_out"] = true;
                }
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                result["cancelled"] = true;
            }
            try { stdout.Append(outTask.GetAwaiter().GetResult()); } catch { /* ignore */ }
            try { stderr.Append(errTask.GetAwaiter().GetResult()); } catch { /* ignore */ }
            result["exit_code"] = process.HasExited ? process.ExitCode : -1;
        }
        catch (Exception err)
        {
            result["exit_code"] = -1;
            result["error"] = err.Message;
        }
        // 环形上限：500 行 / 256KiB
        result["stdout"] = CapRing(stdout.ToString());
        result["stderr"] = CapRing(stderr.ToString());
        return result;
    }

    private static string? FindPwsh()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "pwsh.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* ignore */ }
        }
        return null;
    }

    private static string CapRing(string text)
    {
        const int maxChars = 262144;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length > 500) lines = lines.TakeLast(500).ToArray();
        var joined = string.Join("\n", lines);
        return joined.Length > maxChars ? joined[^maxChars..] : joined;
    }

    private static JsonObject GitDiffSince(string since, string wsPath, CancellationToken ct)
    {
        var result = new JsonObject();
        Process? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Directory.Exists(wsPath) ? wsPath : Directory.GetCurrentDirectory(),
            };
            psi.ArgumentList.Add("diff");
            if (!string.IsNullOrWhiteSpace(since)) psi.ArgumentList.Add(since);
            process = Process.Start(psi) ?? throw Err(ErrorCodes.Internal, "failed to start git");
            var outTask = process.StandardOutput.ReadToEndAsync(ct);
            var errTask = process.StandardError.ReadToEndAsync(ct);
            if (!process.WaitForExit(60_000))
            {
                // 超时必须杀进程树：否则 git 进程泄漏，且对活进程读 ExitCode 会抛
                // InvalidOperationException。超大 diff 也一并截断，避免塞爆 Rhai 字符串。
                TryKillTree(process);
                result["exit_code"] = -1;
                result["error"] = "git diff timed out after 60000ms";
                result["diff"] = "";
                DrainQuietly(outTask, errTask);
                return result;
            }
            result["exit_code"] = process.ExitCode;
            result["diff"] = CapRing(outTask.GetAwaiter().GetResult());
            var errOut = errTask.GetAwaiter().GetResult();
            if (errOut.Length > 0) result["stderr"] = errOut;
        }
        catch (Exception err)
        {
            if (process is not null) TryKillTree(process);
            result["exit_code"] = -1;
            result["error"] = err.Message;
            result["diff"] = "";
        }
        return result;
    }

    private static void TryKillTree(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch { /* 已退出 / 已释放 */ }
    }

    /// <summary>观察读取任务（超时/取消路径），异常不外泄为 UnobservedTaskException。</summary>
    private static void DrainQuietly(Task<string> a, Task<string> b)
    {
        try { Task.WaitAll([a, b], 1000); }
        catch { /* 取消/中断的读取异常按设计忽略 */ }
    }
}

internal static class JsonArrayExtensions
{
    public static JsonArray ToJsonArray(this IEnumerable<JsonNode?> source)
    {
        var arr = new JsonArray();
        foreach (var n in source) arr.Add(n?.DeepClone());
        return arr;
    }
}
