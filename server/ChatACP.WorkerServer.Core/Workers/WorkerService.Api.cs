using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Config;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// IWorkerService 剩余成员：快照/订阅、wait、notify 设置、模型/agent 切换、session
// 生命周期、导出、权限/confirm/elicitation pending 与 respond、restore。
// （workerService.ts 777-812 / 1176-1238 / 1476-1645 / 2412-2560 / 2616-2664 /
// 3668-3923 / 4023-4089 移植）
// ─────────────────────────────────────────────────────────────────────────────

public partial class WorkerService
{
    // ───────────────────────────── caller 作用域 ─────────────────────────────

    /// <summary>解析 caller 作用域 workspace（§2.3）：primary 必须带 X-ChatACP-Workspace；
    /// worker 以其归属 workspace 为准；panel/http 可显式带（跨区唯一合法通道）。</summary>
    private string ResolveCallerWorkspace(WorkersToolArgs args, ToolCallerContext caller)
    {
        if (caller.CallerRole == "worker")
        {
            if (!string.IsNullOrWhiteSpace(caller.CallerWorkerId))
            {
                var slot = FindWorker(caller.CallerWorkerId);
                if (slot is not null) return slot.WorkspaceId;
                throw Err(ErrorCodes.WorkerNotFound, $"worker not found: {caller.CallerWorkerId}");
            }
            throw Err(ErrorCodes.Unauthorized, "worker caller requires X-ChatACP-Worker-Id");
        }
        if (!string.IsNullOrWhiteSpace(caller.WorkspaceId)) return caller.WorkspaceId!;
        if (caller.CallerChannel == "panel")
        {
            // 面板带 workerId 时按 worker 归属工作区解析（panel 可见全部工作区）；
            // 未带则优先在线工作区（单工作区常态）
            if (!string.IsNullOrWhiteSpace(args.WorkerId))
            {
                var byWorker = FindWorker(args.WorkerId);
                if (byWorker is not null) return byWorker.WorkspaceId;
                throw Err(ErrorCodes.WorkerNotFound, $"worker not found: {args.WorkerId}");
            }
            var all = _registry.All();
            if (all.Count > 0) return (all.FirstOrDefault(w => w.Online) ?? all[0]).WorkspaceId;
            throw Err(ErrorCodes.NoWorkspace, "no workspace registered");
        }
        throw Err(ErrorCodes.MissingParam, "X-ChatACP-Workspace header is required for primary callers");
    }

    /// <summary>requireWorker + workspace 作用域校验（跨池 → WORKER_NOT_FOUND）。</summary>
    private WorkerSlot RequireScopedWorker(string? workerId, string? scopeWorkspaceId)
    {
        if (string.IsNullOrWhiteSpace(workerId))
            throw Err(ErrorCodes.MissingParam, "workerId is required");
        var slot = FindWorker(workerId);
        if (slot is null || (scopeWorkspaceId is not null && slot.WorkspaceId != scopeWorkspaceId))
            throw Err(ErrorCodes.WorkerNotFound, $"worker not found: {workerId}");
        return slot;
    }

    // ───────────────────────────── 订阅 / 快照 ─────────────────────────────

    public void SetSelection(string connectionId, string? workerId)
    {
        bool isNew;
        lock (_stateLock)
        {
            isNew = !_selections.ContainsKey(connectionId);
            _selections[connectionId] = string.IsNullOrWhiteSpace(workerId) ? null : workerId.Trim();
        }
        if (isNew)
        {
            // 首个面板连接补发全部 pending（flushPendingPermissionsToUi 语义 §6.16）
            FlushPendingInteractions();
        }
    }

    public string? GetSelection(string connectionId)
    {
        lock (_stateLock)
        {
            return _selections.TryGetValue(connectionId, out var v) ? v : null;
        }
    }

    public WorkerUiSnapshot BuildState(string? selectedWorkerId)
    {
        lock (_stateLock) _stateSeq++;
        var cfg = Cfg;
        var workspaces = _registry.All().ToList();
        var workerEntries = new List<WorkerUiEntry>();
        lock (_stateLock)
        {
            foreach (var pool in _pools.Values)
            {
                foreach (var s in pool.Values)
                {
                    var baseItem = ToListItem(s);
                    var entry = new WorkerUiEntry
                    {
                        WorkerId = baseItem.WorkerId,
                        WorkspaceId = baseItem.WorkspaceId,
                        Label = baseItem.Label,
                        AgentName = baseItem.AgentName,
                        Duty = baseItem.Duty,
                        Role = baseItem.Role,
                        CanWrite = baseItem.CanWrite,
                        Status = baseItem.Status,
                        Busy = baseItem.Busy,
                        PendingPermission = baseItem.PendingPermission,
                        LastActiveAt = baseItem.LastActiveAt,
                        SessionCount = baseItem.SessionCount,
                        ActiveLocalId = baseItem.ActiveLocalId,
                        ActiveSessionId = baseItem.ActiveSessionId,
                        Cwd = baseItem.Cwd,
                        ModelId = baseItem.ModelId,
                        AvailableModels = baseItem.AvailableModels,
                        WrittenFiles = baseItem.WrittenFiles,
                        NotifyMode = baseItem.NotifyMode,
                        NotifyEnabled = baseItem.NotifyEnabled,
                        NotifyPending = baseItem.NotifyPending,
                        Pid = baseItem.Pid,
                        ProcessStartTime = baseItem.ProcessStartTime,
                        LastError = s.LastError,
                        Sessions = s.Sessions.Values.Select(ToSessionInfoLocked).ToList(),
                    };
                    WorkerSession? active =
                        s.ActiveLocalId is not null && s.Sessions.TryGetValue(s.ActiveLocalId, out var a) ? a : null;
                    if (active is not null)
                    {
                        entry.MessagesRevision = active.MessagesRevision;
                        var isActive = selectedWorkerId is null || selectedWorkerId == s.WorkerId;
                        if (isActive)
                        {
                            var (messages, truncated) =
                                UiMessages.Limit(active.Messages.ToList(), UiMessages.MaxUiSessionMessages);
                            entry.Messages = messages;
                            entry.MessagesTruncated = truncated ? true : null;
                        }
                        else
                        {
                            entry.MessagesOmitted = true;
                        }
                    }
                    workerEntries.Add(entry);
                }
            }
        }
        var agentNames = GetAgentNames(null);
        var snapshot = new WorkerUiSnapshot
        {
            ServerVersion = _opts.ServerVersion,
            StateSeq = _stateSeq,
            Workspaces = workspaces,
            Workers = workerEntries,
            Spectators = [], // server 版 spectator 恒空（§6.13）
            UiPumpEnabled = true,
            PrimaryCreateLocked = true,
            Config = new WorkerUiConfig
            {
                MaxWorkers = cfg.MaxWorkers,
                MaxAgentProcesses = cfg.MaxAgentProcesses,
                Enabled = cfg.Enabled,
            },
            AgentNames = agentNames,
            ContextWindow = workspaces.Count > 0 ? workspaces[0].ContextWindow : null,
            Duties = WorkerDuty.ListDutyPresets(),
            DefaultDuty = WorkerDuty.DefaultDuty,
            PendingPermissionCount = workerEntries.Count(w => w.PendingPermission),
            Pending = new PendingInteractions
            {
                Permissions = PendingPermissionInfos(),
                Confirms = PendingConfirmInfos(),
                Elicitations = PendingElicitationInfos(),
                Plans = PendingPlanInfos(),
            },
        };
        MaybeRestoreLastUsed(workspaces);
        return snapshot;
    }

    public List<AgentNameEntry> GetAgentNames(string? workspaceId)
    {
        var list = _config.GetAgentNames();
        // 合并 registry 上报的虚拟 agent（同名时扩展 displayName 优先）
        var byName = list.ToDictionary(n => n.Name, n => n, StringComparer.Ordinal);
        foreach (var ws in _registry.All())
        {
            foreach (var va in ws.VirtualAgents)
                byName[va.Name] = new AgentNameEntry
                {
                    Name = va.Name,
                    DisplayName = va.DisplayName ?? va.Name,
                    Virtual = true,
                };
        }
        return [.. byName.Values];
    }

    // ───────────────────────────── mode=wait ─────────────────────────────

    /// <summary>
    /// toolWait 移植：阻塞至 idle；busy+notify（MCP primary 显式）→ 注册回调立即
    /// 返回 WorkerWaitNotifyData（幂等 alreadyRegistered）；workflowId → 等待引擎。
    /// </summary>
    public async Task<object> WaitAsync(WorkersToolArgs args, ToolCallerContext caller)
    {
        var wid = (args.WorkflowId ?? "").Trim();
        if (wid.Length > 0)
        {
            var runner = _workflowWaitRunner
                         ?? throw Err(ErrorCodes.WorkflowValidation, "workflow wait runner unavailable (WorkflowService not wired)");
            var data = await runner(wid, ClampTimeoutMs(args.TimeoutMs, _opts)).ConfigureAwait(false)
                       ?? throw Err(ErrorCodes.WorkflowValidation, $"workflow not found: {wid}");
            return data;
        }
        var workspaceId = ResolveCallerWorkspace(args, caller);
        var slot = RequireScopedWorker(args.WorkerId, workspaceId);
        var sess = ResolveSession(slot, args.LocalId, args.SessionId);

        // mode=wait never defaults to notify (explicit flag/mode only).
        var notifyMode = ResolveNotifyMode(args, WorkerNotifyMode.None);
        if (notifyMode != WorkerNotifyMode.None)
        {
            GatesPrimaryNotify(workspaceId, caller);
            if (notifyMode == WorkerNotifyMode.Next && slot.Duty == WorkerDutyId.DesignerReviewer)
                throw Err(ErrorCodes.NotifyNextUnsupported,
                    "Merged duty (designer+reviewer) always notifies Primary; notifyMode next is not supported");
            bool busy;
            PendingPrimaryNotify? pending;
            lock (_stateLock)
            {
                busy = sess.Busy;
                pending = sess.PendingPrimaryNotify;
            }
            if (!busy)
            {
                // Idle: nothing for a completion callback to attach to — return the
                // normal wait snapshot marked notifyRegistered:false.
                var idleResult = BuildWaitResult(slot, sess, args, timedOut: false);
                idleResult.NotifyPrimaryOnComplete = true;
                idleResult.NotifyRegistered = false;
                return idleResult;
            }
            var already = pending is not null;
            // Idempotent ack must report the mode that is ACTUALLY armed.
            var armedMode = pending?.Mode ?? notifyMode;
            if (!already)
            {
                lock (_stateLock) ArmPrimaryNotify(slot, sess, notifyMode);
            }
            return new WorkerWaitNotifyData
            {
                WorkerId = slot.WorkerId,
                LocalId = sess.LocalId,
                Waited = false,
                NotifyPrimaryOnComplete = true,
                NotifyRegistered = true,
                NotifyMode = armedMode,
                AlreadyRegistered = already ? true : null,
                Hint = NotifyAsyncHint,
            };
        }

        var timedOut = await WaitSessionIdleAsync(sess, ClampTimeoutMs(args.TimeoutMs, _opts)).ConfigureAwait(false);
        return BuildWaitResult(slot, sess, args, timedOut);
    }

    private async Task<bool> WaitSessionIdleAsync(WorkerSession sess, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            bool busy;
            lock (_stateLock) busy = sess.Busy;
            if (!busy) return false;
            if (DateTime.UtcNow >= deadline) return true;
            var remaining = (long)(deadline - DateTime.UtcNow).TotalMilliseconds;
            var delay = (int)Math.Min(50, Math.Max(1, remaining));
            try { await Task.Delay(delay).ConfigureAwait(false); }
            catch (OperationCanceledException) { return true; }
        }
    }

    /// <summary>mode=wait snapshot（buildWaitResult 1546-1618 移植）。</summary>
    private WorkerWaitData BuildWaitResult(WorkerSlot slot, WorkerSession sess, WorkersToolArgs args, bool timedOut)
    {
        var modelId = CurrentModelId(sess) ?? slot.PreferredModelId;
        var info = sess.Manager.GetSessionInfo(sess.SessionId ?? "");
        // Completed turn → export exists → exportPath is the primary channel.
        string? exportPath;
        string? lastError;
        List<WorkerWriteRecord> writtenFiles;
        lock (_stateLock)
        {
            exportPath = timedOut ? null : sess.LastExport?.Path;
            lastError = sess.LastError ?? slot.LastError;
            writtenFiles = slot.WrittenFiles.TakeLast(MaxWrittenFiles).ToList();
        }
        var exportAvailable = exportPath is not null;
        var includeMessages = exportAvailable ? args.IncludeMessages == true : args.IncludeMessages != false;
        var limit = args.Limit is > 0 ? args.Limit.Value : 0;
        List<WorkerMessageRecord> transcript;
        lock (_stateLock)
        {
            var all = sess.Messages.ToList();
            transcript = ForToolTranscript(limit > 0 ? UiMessages.Limit(all, limit).Messages : all, args.IncludeThoughts);
        }
        // Timeout: return only the newest complete assistant message of THIS turn.
        var newestOnTimeout = timedOut ? NewestAssistantMessage(LatestTurnMessages(transcript)) : null;
        var messages = includeMessages
            ? newestOnTimeout is { Count: > 0 } ? newestOnTimeout : transcript
            : null;
        var assistantText = includeMessages
            ? newestOnTimeout is { Count: > 0 } ? JoinAssistantText(newestOnTimeout) : LatestTurnAssistantText(transcript)
            : null;
        var sessions = SessionsOf(slot);
        return new WorkerWaitData
        {
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            SessionId = sess.SessionId,
            Label = slot.Label,
            AgentName = slot.AgentName,
            Duty = slot.Duty,
            CanWrite = WorkerDuty.GetPreset(slot.Duty).CanWrite,
            ModelId = modelId,
            AvailableModels = info.Models,
            Status = sess.Status,
            Busy = sess.Busy,
            Waited = true,
            TimedOut = timedOut ? true : null,
            LastError = lastError,
            ExportPath = exportPath,
            ResultText = BuildWorkerResultText(slot, sess, "wait"),
            AssistantText = assistantText,
            Messages = messages,
            MessageCount = sess.Messages.Count,
            WrittenFiles = writtenFiles,
            Sessions = sessions,
            PendingPermission = sessions.Any(s => s.PendingPermission),
            QueueDepth = 0,
            Cwd = slot.Cwd,
            Hint = timedOut ? TimeoutHintFor(new ToolCallerContext { CallerChannel = args.CallerChannel ?? "http", CallerRole = args.CallerRole ?? "primary" }) : null,
        };
    }

    // ───────────────────────────── notify 设置（sticky）─────────────────────────────

    /// <summary>
    /// Panel notify toggle — mode-based（setSessionNotifyMode 2616-2664 移植）。
    /// 'none' clears sticky and **drops** a registered completion callback without
    /// firing; 'primary'/'next' set sticky + re-arm onto a busy turn. Runtime-only.
    /// </summary>
    public WorkerSessionInfo[] SetNotify(string workerId, string? localId, string mode)
    {
        if (!WorkerNotifyMode.IsValid(mode))
            throw Err(ErrorCodes.InvalidNotifyMode, $"invalid notifyMode: {mode}");
        var slot = RequireScopedWorker(workerId, null);
        // WF2: workflow 节点 worker 的 notify 由引擎自己 await（强制 none）。
        if (mode != WorkerNotifyMode.None && (slot.Label ?? "").StartsWith("wf:", StringComparison.Ordinal))
            throw Err(ErrorCodes.NotifyWorkflowNode,
                "workflow 节点 worker 的完成通知由引擎管理（强制 none）；不允许 primary/next");
        var sess = ResolveSession(slot, localId, null);
        if (mode == WorkerNotifyMode.Next && slot.Duty == WorkerDutyId.DesignerReviewer)
            throw Err(ErrorCodes.NotifyNextUnsupported,
                "Merged duty (designer+reviewer) always notifies Primary; notifyMode next is not supported");
        lock (_stateLock)
        {
            if (mode != WorkerNotifyMode.None)
            {
                sess.NotifyMode = mode;
                if (sess.Busy && sess.PendingPrimaryNotify is null && HasPrimaryHandler(slot.WorkspaceId))
                    ArmPrimaryNotify(slot, sess, mode);
            }
            else
            {
                sess.NotifyMode = WorkerNotifyMode.None;
                if (sess.PendingPrimaryNotify is not null)
                    sess.PendingPrimaryNotify = null; // dropped (not fired)
            }
        }
        FireWorkerChanged(slot);
        return SessionsOf(slot).ToArray();
    }

    // ───────────────────────────── model / config / agent ─────────────────────────────

    public void SetModel(string workerId, string modelId)
    {
        var id = (modelId ?? "").Trim();
        if (id.Length == 0) throw Err(ErrorCodes.MissingParam, "modelId is required for set_model");
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        if (!TrySelectModelAsync(sess, id).GetAwaiter().GetResult())
            throw Err(ErrorCodes.SetModelFailed, $"set_model failed: {id}");
        slot.PreferredModelId = id;
        lock (_stateLock) slot.LastActiveAt = Now;
        // Q4a: keep the duty's last-used model in sync（agentName/label 不动）。
        PatchLastUsedSafe(slot.Duty, "", null, id);
        FireWorkerChanged(slot);
    }

    public void SetLabel(string workerId, string label)
    {
        var newLabel = (label ?? "").Trim();
        if (newLabel.Length == 0) throw Err(ErrorCodes.MissingParam, "label is required for set_label");
        if (newLabel.Length > 60) throw Err(ErrorCodes.InvalidParam, $"label too long ({newLabel.Length} > 60)");
        var slot = RequireScopedWorker(workerId, null);
        lock (_stateLock)
        {
            slot.Label = newLabel;
            slot.LastActiveAt = Now;
        }
        // Q4a: keep the duty's last-used label in sync（agentName/modelId 不动）。
        PatchLastUsedSafe(slot.Duty, "", newLabel, null);
        FireWorkerChanged(slot);
    }

    public void SetConfigOption(string workerId, string configId, JsonNode value, string? category)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        if (!sess.Manager.SetConfigOptionAsync(sess.SessionId ?? "", configId, value, category).GetAwaiter().GetResult())
            throw Err(ErrorCodes.SetModelFailed, $"set_config_option failed: {configId}");
        lock (_stateLock) slot.LastActiveAt = Now;
        FireWorkerChanged(slot);
    }

    public void SwitchAgent(string workerId, string agentName)
    {
        var slot = RequireScopedWorker(workerId, null);
        var newName = (agentName ?? "").Trim();
        if (newName.Length == 0) throw Err(ErrorCodes.MissingParam, "agentName is required");
        if (newName == slot.AgentName) return;
        RequireAgentKnownAsync(newName, slot.WorkspaceId).GetAwaiter().GetResult();
        if (IsSlotBusy(slot))
            throw Err(ErrorCodes.SwitchWhileBusy, "Cannot switch agent while worker is busy");

        var oldAgent = slot.AgentName;
        var oldLabel = slot.Label;
        Dictionary<string, WorkerSession> sessions;
        lock (_stateLock)
        {
            sessions = new Dictionary<string, WorkerSession>(slot.Sessions);
            slot.Sessions.Clear();
            slot.ActiveLocalId = null;
        }
        foreach (var sess in sessions.Values)
        {
            try { DisposeSessionRuntimeAsync(sess, slot).GetAwaiter().GetResult(); }
            catch (Exception err) { _sink.Log("warn", $"[workers] switchAgent disposeSession: {err.Message}"); }
        }
        lock (_stateLock)
        {
            slot.AgentName = newName;
            if (oldLabel == $"{oldAgent}:{slot.Duty}")
                slot.Label = $"{newName}:{slot.Duty}";
            slot.PreferredModelId = null;
            slot.Status = WorkerSlotStatus.Starting;
            slot.LastError = null;
        }
        FireWorkerChanged(slot);
        var localId = NewId("s");
        try
        {
            var sess = SpawnSessionAsync(slot, localId, slot.Cwd ?? "", null).GetAwaiter().GetResult();
            lock (_stateLock)
            {
                slot.Sessions[sess.LocalId] = sess;
                slot.ActiveLocalId = sess.LocalId;
                slot.Status = WorkerSlotStatus.Idle;
            }
            // Q4a: keep the duty's last-used record in sync (agentName only).
            PatchLastUsedSafe(slot.Duty, newName, null, null);
            FireWorkerChanged(slot);
        }
        catch (Exception err)
        {
            lock (_stateLock)
            {
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = err.Message;
            }
            FireWorkerChanged(slot);
            throw;
        }
    }

    // ───────────────────────────── sessions 生命周期 ─────────────────────────────

    public WorkerSessionInfo[] Sessions(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        return SessionsOf(slot).ToArray();
    }

    public SessionListResult ListSessions(string workerId, string? cursor)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        return sess.Manager.ListSessionsAsync(sess.SessionId ?? "", cursor).GetAwaiter().GetResult()
            ?? new SessionListResult();
    }

    public async Task LoadSessionAsync(string workerId, string sessionId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.Busy, "Worker is busy — stop the turn first");
        var sid = (sessionId ?? "").Trim();
        if (sid.Length == 0) throw Err(ErrorCodes.MissingParam, "sessionId is required");

        // 快照当前 tab 状态：若 agent 无法恢复该会话且本地兜底聚焦其他 tab，
        // 原 tab 的消息/队列/错误需原样回滚（避免切回时看到空会话）。
        List<WorkerMessageRecord> savedMessages;
        long savedRevision;
        List<QueuedPrompt> savedQueue;
        string? savedLastError;
        bool savedPendingPermission;
        lock (_stateLock)
        {
            savedMessages = [.. sess.Messages];
            savedRevision = sess.MessagesRevision;
            savedQueue = [.. sess.Queue];
            savedLastError = sess.LastError;
            savedPendingPermission = sess.PendingPermission;
        }

        lock (_stateLock)
        {
            sess.Generation += 1;
            sess.TurnGeneration = sess.Generation;
            sess.Replaying = true;
            sess.Messages.Clear();
            sess.MessagesRevision = 0;
            sess.Queue.Clear();
            sess.LastError = null;
            sess.PendingPermission = false;
            sess.Busy = true;
            sess.Status = WorkerSlotStatus.Starting;
            slot.Status = WorkerSlotStatus.Starting;
        }
        FireWorkerChanged(slot);
        try
        {
            var okLoad = await sess.Manager.LoadSessionAsync(sess.SessionId ?? "", sid, CancellationToken.None).ConfigureAwait(false);
            if (!okLoad) throw Err(ErrorCodes.SessionNotFound, $"session not found: {sid}");
            lock (_stateLock)
            {
                sess.Replaying = false;
                sess.Busy = false;
                sess.Status = WorkerSlotStatus.Idle;
                slot.Status = WorkerSlotStatus.Idle;
                slot.LastActiveAt = Now;
            }
        }
        catch (Exception err)
        {
            lock (_stateLock)
            {
                // P1-1 闭环：加载失败也恢复快照，避免点开不可加载的历史条目
                // 把当前活动 tab 的消息/队列/错误清空成"空会话"。
                RestoreSessionSnapshot(sess, savedMessages, savedRevision, savedQueue, savedLastError, savedPendingPermission);
                sess.Status = WorkerSlotStatus.Error;
                sess.LastError = err.Message;
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = err.Message;
            }
            FireWorkerChanged(slot);
            throw;
        }
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);
    }

    /// <summary>把会话状态回滚到 LoadSessionAsync 预置 Starting/Busy/清空之前的快照。</summary>
    private static void RestoreSessionSnapshot(
        WorkerSession sess,
        List<WorkerMessageRecord> savedMessages, long savedRevision, List<QueuedPrompt> savedQueue,
        string? savedLastError, bool savedPendingPermission)
    {
        sess.Replaying = false;
        sess.Busy = false;
        sess.Status = WorkerSlotStatus.Idle;
        sess.Messages.Clear();
        sess.Messages.AddRange(savedMessages);
        sess.MessagesRevision = savedRevision;
        sess.Queue.Clear();
        sess.Queue.AddRange(savedQueue);
        sess.LastError = savedLastError;
        sess.PendingPermission = savedPendingPermission;
    }

    /// <summary>Open a fresh ACP session on the worker（同进程新会话；notify 重置 none）。</summary>
    public void NewSession(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, null, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.Busy, "Worker is busy — stop the turn first");
        _ = Task.Run(async () =>
        {
            try
            {
                var newSessionId = await sess.Manager.NewSessionAsync(sess.Cwd, CancellationToken.None).ConfigureAwait(false);
                lock (_stateLock)
                {
                    sess.Generation += 1;
                    sess.Messages.Clear();
                    sess.MessagesRevision = 0;
                    sess.Queue.Clear();
                    sess.LastError = null;
                    sess.NotifyMode = WorkerNotifyMode.None; // fresh conversation resets sticky
                    sess.SessionId = newSessionId;
                    sess.Status = WorkerSlotStatus.Idle;
                    slot.Status = WorkerSlotStatus.Idle;
                    slot.LastActiveAt = Now;
                    slot.WrittenFiles.Clear();
                }
                FireWorkerChanged(slot);
                PushSessionMessages(slot, sess);
            }
            catch (Exception err)
            {
                lock (_stateLock)
                {
                    sess.LastError = err.Message;
                    sess.Status = WorkerSlotStatus.Error;
                    slot.Status = WorkerSlotStatus.Error;
                }
                FireWorkerChanged(slot);
            }
        });
    }

    /// <summary>Add a session tab（新进程）。</summary>
    public void AddSession(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var cfg = Cfg;
        if (cfg.MaxAgentProcesses > 0 && TotalProcessCount() >= cfg.MaxAgentProcesses)
            throw Err(ErrorCodes.MaxProcesses, $"maxAgentProcesses ({cfg.MaxAgentProcesses}) reached");
        var localId = NewId("s");
        var cwd = slot.Cwd ?? slot.WorkspacePath;
        _ = Task.Run(async () =>
        {
            try
            {
                var sess = await SpawnSessionAsync(slot, localId, cwd, slot.PreferredModelId).ConfigureAwait(false);
                lock (_stateLock)
                {
                    slot.Sessions[sess.LocalId] = sess;
                    slot.ActiveLocalId = sess.LocalId;
                    slot.Status = WorkerSlotStatus.Idle;
                    slot.LastActiveAt = Now;
                }
                FireWorkerChanged(slot);
            }
            catch (Exception err)
            {
                _sink.Log("warn", $"[workers] addSession failed: {err.Message}");
                lock (_stateLock)
                {
                    slot.Status = WorkerSlotStatus.Error;
                    slot.LastError = err.Message;
                }
                FireWorkerChanged(slot);
            }
        });
    }

    public void FocusSession(string workerId, string localId)
    {
        var slot = RequireScopedWorker(workerId, null);
        lock (_stateLock)
        {
            if (!slot.Sessions.ContainsKey(localId)) return;
            slot.ActiveLocalId = localId;
        }
        FireWorkerChanged(slot);
    }

    /// <summary>
    /// workers.sessions.close：关闭一个会话 Tab 并释放其 agent 进程。
    /// 最后一个 Tab 拒绝关闭（至少保留一个会话；前端 toast 提示）。
    /// 关闭当前 Tab 时，选中右邻（否则左邻）作为新活动会话。
    /// </summary>
    public void CloseSession(string workerId, string localId)
    {
        var slot = RequireScopedWorker(workerId, null);
        WorkerSession? sess = null;
        lock (_stateLock)
        {
            if (!slot.Sessions.TryGetValue(localId, out sess)) return;
            if (slot.Sessions.Count <= 1)
                throw Err(ErrorCodes.InvalidParam, "至少保留一个会话，无法关闭最后一个 Tab");
            var keys = slot.Sessions.Keys.ToList();
            var idx = keys.IndexOf(localId);
            slot.Sessions.Remove(localId);
            if (slot.ActiveLocalId == localId)
            {
                string? next = null;
                if (idx >= 0 && idx + 1 < keys.Count) next = keys[idx + 1];
                else if (idx > 0) next = keys[idx - 1];
                else next = slot.Sessions.Keys.FirstOrDefault();
                // keys still holds removed id — prefer remaining
                if (next == localId || next is null || !slot.Sessions.ContainsKey(next))
                    next = slot.Sessions.Keys.FirstOrDefault();
                slot.ActiveLocalId = next;
            }
            slot.LastActiveAt = Now;
        }
        if (sess is not null)
        {
            try { DisposeSessionRuntimeAsync(sess, slot).GetAwaiter().GetResult(); }
            catch (Exception err) { _sink.Log("warn", $"[workers] closeSession dispose: {err.Message}"); }
        }
        FireWorkerChanged(slot);
    }

    /// <summary>Export a session markdown to &lt;workspace&gt;/sessions-export/（注入 work_dir frontmatter）。</summary>
    public string ExportSession(string workerId, string filename, string markdown)
    {
        var slot = RequireScopedWorker(workerId, null);
        if (string.IsNullOrWhiteSpace(filename))
            throw Err(ErrorCodes.MissingParam, "filename is required");
        var safeName = Path.GetFileName(filename.Replace('\\', '/'));
        var dir = Path.Combine(slot.WorkspacePath, "sessions-export");
        Directory.CreateDirectory(dir);
        var body = markdown ?? "";
        if (!body.StartsWith("---", StringComparison.Ordinal))
        {
            body = $"---\nwork_dir: {slot.WorkspacePath}\n---\n\n" + body;
        }
        var path = Path.Combine(dir, safeName);
        File.WriteAllText(path, body);
        return path;
    }

    // ───────────────────────────── restore lastUsed ─────────────────────────────

    /// <summary>
    /// restoreLastUsedOnOpen：server 生命周期内每个 workspace 首次 BuildState 且
    /// 该池无存活 slot 时执行一次（幂等；多标签不重复拉起）。异步 fire-and-forget。
    /// </summary>
    private void MaybeRestoreLastUsed(IReadOnlyList<WorkspaceInfo> workspaces)
    {
        foreach (var w in workspaces)
        {
            var workspaceId = w.WorkspaceId;
            List<WorkerSlot> poolSnapshot;
            bool alreadyMarked;
            lock (_stateLock)
            {
                alreadyMarked = !_restoredWorkspaces.Add(workspaceId); // Add 返回 false = 已标记
            }
            if (alreadyMarked) continue;
            poolSnapshot = PoolSlots(workspaceId);
            if (poolSnapshot.Count > 0) continue; // 池非空 → 不拉起（仍只试一次）
            if (!Cfg.RestoreLastUsedOnOpen) continue;
            _ = Task.Run(async () =>
            {
                try
                {
                    await RestoreLastUsedWorkersAsync(workspaceId).ConfigureAwait(false);
                }
                catch (Exception err)
                {
                    _sink.Log("warn", $"[workers] restoreLastUsedWorkers failed: {err.Message}");
                }
            });
        }
    }

    private async Task RestoreLastUsedWorkersAsync(string workspaceId)
    {
        var lastUsed = (_config as IAgentsConfigLastUsed)?.GetLastUsed();
        if (lastUsed is null) return;
        foreach (var (duty, node) in lastUsed)
        {
            if (node is not JsonObject rec) continue;
            var agentName = ExtractUpdateString(rec, "agentName");
            if (string.IsNullOrWhiteSpace(agentName)) continue;
            try
            {
                await EnsureWorkerAsync(new EnsureOpts
                {
                    WorkspaceId = workspaceId,
                    AgentName = agentName,
                    Duty = duty,
                    Label = ExtractUpdateString(rec, "label"),
                    ModelId = ExtractUpdateString(rec, "modelId"),
                    CallerRole = "panel",
                }).ConfigureAwait(false);
            }
            catch (Exception err)
            {
                _sink.Log("warn", $"[workers] restoreLastUsedWorkers duty={duty} failed: {err.Message}");
            }
        }
    }

    // ───────────────────────────── pending 交互 ─────────────────────────────

    private List<PendingPermissionInfo> PendingPermissionInfos()
    {
        lock (_stateLock) return _pendingPermissions.Values.Select(p => p.Info).ToList();
    }

    private List<PendingConfirmInfo> PendingConfirmInfos()
    {
        lock (_stateLock) return _pendingConfirms.Values.Select(p => p.Info).ToList();
    }

    private List<PendingElicitationInfo> PendingElicitationInfos()
    {
        lock (_stateLock) return _pendingElicitations.Values.Select(p => p.Info).ToList();
    }

    private List<PendingPlanInfo> PendingPlanInfos()
    {
        lock (_stateLock) return _pendingPlans.Values.Select(p => p.Info).ToList();
    }

    /// <summary>首个面板连接补发全部 pending（权限 / confirm / elicitation / plan）。</summary>
    private void FlushPendingInteractions()
    {
        List<PendingPermissionEntry> permissions;
        List<PendingConfirmEntry> confirms;
        List<PendingElicitationEntry> elicitations;
        List<PendingPlanEntry> plans;
        lock (_stateLock)
        {
            permissions = [.. _pendingPermissions.Values];
            confirms = [.. _pendingConfirms.Values];
            elicitations = [.. _pendingElicitations.Values];
            plans = [.. _pendingPlans.Values];
        }
        foreach (var p in permissions)
        {
            p.Notified = true;
            _sink.PermissionRequested(p.Info.WorkspaceId, p.Info);
        }
        foreach (var c in confirms) _sink.ConfirmRequested(c.Info.WorkspaceId, c.Info);
        foreach (var e in elicitations) _sink.ElicitationRequested(e.Info.WorkspaceId, e.Info);
        foreach (var pl in plans) _sink.PlanRequested(pl.Info.WorkspaceId, pl.Info);
    }

    /// <summary>allowAll 策略（auto/yolo/dontAsk）→ 直接返回首个 allow 选项。</summary>
    private static bool IsAllowAllPolicy(string? approvalMode) =>
        (approvalMode ?? "").Trim().ToLowerInvariant() is "auto" or "yolo" or "dontask";

    /// <summary>
    /// AgentReverseHandlers.RequestPermission 实现：allowAll → 首个选项；否则
    /// pending 队列 + sink.PermissionRequested + 等 permissions.respond（
    /// permissionTimeoutMs 0 = 不超时）。
    /// </summary>
    private async Task<string?> HandleRequestPermissionAsync(
        WorkerSlot slot, WorkerSession sess, AgentEntry entry, string toolName, string description,
        List<PermissionOptionInfo> options)
    {
        var cfg = Cfg;
        var approvalMode = entry.ApprovalMode ?? cfg.DefaultApprovalMode;
        if (IsAllowAllPolicy(approvalMode) ||
            (string.IsNullOrWhiteSpace(entry.ApprovalMode) && cfg.DefaultApprovalMode is "auto" or "yolo"))
        {
            return options.FirstOrDefault()?.Id;
        }
        var requestId = NewId("perm");
        var info = new PendingPermissionInfo
        {
            WorkspaceId = slot.WorkspaceId,
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            RequestId = requestId,
            ToolName = toolName,
            Description = description,
            Options = options,
        };
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingPermissionEntry
        {
            Info = info,
            RespondAsync = selected =>
            {
                tcs.TrySetResult(selected);
                return Task.CompletedTask;
            },
        };
        lock (_stateLock)
        {
            sess.PendingPermission = true;
            _pendingPermissions[requestId] = pending;
        }
        FireWorkerChanged(slot);
        try
        {
            if (HasAnyClient())
            {
                pending.Notified = true;
                _sink.PermissionRequested(slot.WorkspaceId, info);
            }
            // else: hang in pending queue — flushed on first panel connection.
            Task timeoutTask = _opts.PermissionTimeoutMs > 0
                ? Task.Delay(_opts.PermissionTimeoutMs)
                : Task.Delay(Timeout.InfiniteTimeSpan);
            var finished = await Task.WhenAny(tcs.Task, timeoutTask).ConfigureAwait(false);
            var selected = finished == tcs.Task ? await tcs.Task.ConfigureAwait(false) : null;
            return selected;
        }
        finally
        {
            lock (_stateLock)
            {
                _pendingPermissions.Remove(requestId);
                sess.PendingPermission = false;
            }
            FireWorkerChanged(slot);
            _sink.PermissionResolved(slot.WorkspaceId, requestId);
        }
    }

    /// <summary>permissions.respond（HTTP API 层调用）。</summary>
    public bool PermissionRespond(string requestId, string? optionId)
    {
        PendingPermissionEntry? pending;
        lock (_stateLock) _pendingPermissions.TryGetValue(requestId, out pending);
        if (pending is null) return false;
        _ = pending.RespondAsync(optionId);
        return true;
    }

    /// <summary>
    /// dirty-file confirm（写管线 §6.7）：pending 队列 + sink.ConfirmRequested +
    /// 等 confirms.respond。返回 Task&lt;bool&gt; 由 WritePipeline await。
    /// </summary>
    private async Task<bool> ConfirmDirtyWriteAsync(WorkerSlot slot, WorkerSession sess, string absPath)
    {
        var requestId = NewId("cfm");
        var info = new PendingConfirmInfo
        {
            WorkspaceId = slot.WorkspaceId,
            WorkerId = slot.WorkerId,
            RequestId = requestId,
            Kind = "dirty-file",
            Path = absPath,
        };
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock) _pendingConfirms[requestId] = new PendingConfirmEntry { Info = info, Tcs = tcs };
        try
        {
            if (HasAnyClient())
                _sink.ConfirmRequested(slot.WorkspaceId, info);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(_opts.ConfirmTimeoutMs)).ConfigureAwait(false);
            return finished == tcs.Task && tcs.Task.Result;
        }
        finally
        {
            lock (_stateLock) _pendingConfirms.Remove(requestId);
            _sink.ConfirmResolved(slot.WorkspaceId, requestId);
        }
    }

    /// <summary>confirms.respond（HTTP API 层调用）。</summary>
    public bool ConfirmRespond(string requestId, bool approved)
    {
        PendingConfirmEntry? pending;
        lock (_stateLock) _pendingConfirms.TryGetValue(requestId, out pending);
        if (pending is null) return false;
        pending.Tcs.TrySetResult(approved);
        return true;
    }

    /// <summary>
    /// plan.respond（§A2 审批闭环）：approve / reject / edit。只更新 plan 消息状态
    /// 并 resolve pending；edit 的反馈文本由前端经 workers.send 发给 agent 继续，
    /// 避免在消息流里重复记录。无 pending（已处理 / 无面板 deny）→ false。
    /// </summary>
    public bool PlanRespond(string requestId, string action, string? text)
    {
        PendingPlanEntry? pending;
        lock (_stateLock) _pendingPlans.TryGetValue(requestId, out pending);
        if (pending is null) return false;
        var info = pending.Info;
        WorkerSession? sess = null;
        lock (_stateLock)
        {
            var slot = FindWorker(info.WorkerId);
            if (slot is not null && slot.Sessions.TryGetValue(info.LocalId, out var s)) sess = s;
        }
        var norm = (action ?? "").Trim().ToLowerInvariant() switch
        {
            "approve" => "approved",
            "reject" => "rejected",
            "edit" => "edited",
            _ => "approved",
        };
        WorkerMessageRecord? planMsg = null;
        if (sess is not null)
        {
            lock (_stateLock)
            {
                planMsg = sess.Messages.FirstOrDefault(m => m.Kind == "plan" && m.Id == "plan");
                if (planMsg is not null) planMsg.Status = norm;
                if (planMsg is not null) BumpMessagesRevision(sess);
            }
            if (planMsg is not null)
            {
                _sink.WorkerChunk(info.WorkspaceId, info.WorkerId, info.LocalId, planMsg, sess.MessagesRevision);
            }
        }
        lock (_stateLock) _pendingPlans.Remove(requestId);
        _sink.PlanResolved(info.WorkspaceId, requestId);
        return true;
    }

    /// <summary>
    /// AgentReverseHandlers.Elicitation 实现：allowAll + form → 按 schema 默认值
    /// accept；无面板连接 → decline（agent.ts 1922-1936 语义）。
    /// </summary>
    private async Task<JsonObject?> HandleElicitationAsync(WorkerSlot slot, WorkerSession sess, AgentEntry entry, ElicitationRequest req)
    {
        if (req.Mode == "form" && IsAllowAllPolicy(entry.ApprovalMode))
        {
            // accept with schema defaults
            var defaults = new JsonObject();
            if (req.Schema?["properties"] is JsonObject props)
            {
                foreach (var (key, node) in props)
                {
                    if (node is JsonObject prop && prop["default"] is not null)
                        defaults[key] = prop["default"]!.DeepClone();
                }
            }
            return new JsonObject { ["action"] = "accept", ["values"] = defaults };
        }
        if (!HasAnyClient()) return null; // decline
        var requestId = NewId("eli");
        var info = new PendingElicitationInfo
        {
            WorkspaceId = slot.WorkspaceId,
            RequestId = requestId,
            Mode = req.Mode,
            Message = req.Message,
            Schema = req.Schema,
            Url = req.Url,
        };
        var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock) _pendingElicitations[requestId] = new PendingElicitationEntry { Info = info, Tcs = tcs };
        try
        {
            _sink.ElicitationRequested(slot.WorkspaceId, info);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(120_000)).ConfigureAwait(false);
            return finished == tcs.Task ? await tcs.Task.ConfigureAwait(false) : null;
        }
        finally
        {
            lock (_stateLock) _pendingElicitations.Remove(requestId);
            _sink.ElicitationResolved(slot.WorkspaceId, requestId);
        }
    }

    /// <summary>elicitation.respond（HTTP API 层调用）。</summary>
    public bool ElicitationRespond(string requestId, JsonObject? values)
    {
        PendingElicitationEntry? pending;
        lock (_stateLock) _pendingElicitations.TryGetValue(requestId, out pending);
        if (pending is null) return false;
        pending.Tcs.TrySetResult(values);
        return true;
    }

    // ───────────────────────────── 改动审阅 / 还原（A3）─────────────────────────────

    /// <summary>
    /// open_diff：磁盘当前 vs session FileOrigins 基线（agent 改动前）的行级 diff。
    /// 无基线（agent 未写过该文件）→ hasBaseline:false；磁盘不存在 → exists:false。
    /// </summary>
    public JsonObject OpenDiff(string? workerId, string workspaceId, string path)
    {
        var slot = FindWorker(workerId);
        var sess = slot is not null && slot.Sessions.TryGetValue(slot.ActiveLocalId ?? "", out var s)
            ? s
            : null;
        if (sess is null)
            throw Err(ErrorCodes.WorkerNotFound, $"no active session for worker: {workerId}");
        var abs = WritePipeline.ResolveAbsolute(path, sess.Cwd);
        string? baseline;
        lock (_stateLock) sess.FileOrigins.TryGetValue(abs, out baseline);
        var current = DiskText.ReadOrNull(abs);
        if (baseline is null)
            return new JsonObject
            {
                ["path"] = abs,
                ["exists"] = current is not null,
                ["hasBaseline"] = false,
            };
        var diff = TextDiff.Compute(baseline, current);
        var hunks = new JsonArray();
        foreach (var hunk in diff.Hunks)
        {
            var lines = new JsonArray();
            foreach (var ln in hunk)
                lines.Add(new JsonObject { ["type"] = ln.Type, ["text"] = ln.Text });
            hunks.Add(new JsonObject { ["lines"] = lines });
        }
        return new JsonObject
        {
            ["path"] = abs,
            ["exists"] = current is not null,
            ["hasBaseline"] = true,
            ["added"] = diff.Added,
            ["removed"] = diff.Removed,
            ["hunks"] = hunks,
        };
    }

    /// <summary>
    /// workers.revert_file：把 session FileOrigins 基线写回磁盘（新增文件 → 删除）。
    /// 成功后同步 SnapshotStore 基线（防 stale-write 误拒后续 agent 写）。
    /// </summary>
    public JsonObject RevertFile(string workerId, string path)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = slot.Sessions.TryGetValue(slot.ActiveLocalId ?? "", out var s) ? s : null;
        if (sess is null)
            throw Err(ErrorCodes.WorkerNotFound, $"no active session for worker: {workerId}");
        var abs = WritePipeline.ResolveAbsolute(path, sess.Cwd);
        string? baseline;
        lock (_stateLock) sess.FileOrigins.TryGetValue(abs, out baseline);
        if (baseline is null)
            throw Err(ErrorCodes.NotFound, $"no baseline recorded for: {abs} (agent never wrote it)");
        if (baseline.Length == 0 && !File.Exists(abs))
            throw Err(ErrorCodes.NotFound, $"file does not exist: {abs}");
        if (baseline.Length == 0)
        {
            File.Delete(abs);
        }
        else
        {
            var dir = Path.GetDirectoryName(abs);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(abs, baseline, new System.Text.UTF8Encoding(false));
        }
        lock (_stateLock)
        {
            sess.SnapshotStore.Set(abs, baseline);
            sess.FileOrigins.Remove(abs);
            var key = FsSnapshotStore.NormalizePathKey(abs);
            slot.WrittenFiles.RemoveAll(w => FsSnapshotStore.NormalizePathKey(w.Path) == key);
        }
        FireWorkerChanged(slot);
        return new JsonObject { ["path"] = abs, ["reverted"] = true };
    }

    /// <summary>workers.dismiss_writes：Keep All — 仅清 banner，文件保留磁盘改动。</summary>
    public JsonObject DismissWrites(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        ResetWrittenFilesBanner(slot);
        return new JsonObject { ["dismissed"] = true };
    }

    /// <summary>
    /// workers.revert_all：Undo All — 逐文件还原到基线；成功项移出 banner，失败项保留并回报。
    /// </summary>
    public JsonObject RevertAll(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        List<string> paths;
        lock (_stateLock) paths = slot.WrittenFiles.Select(w => w.Path).ToList();
        var reverted = new JsonArray();
        var errors = new JsonArray();
        foreach (var path in paths)
        {
            try
            {
                RevertFile(workerId, path);
                reverted.Add(path);
            }
            catch (Exception err)
            {
                errors.Add(new JsonObject { ["path"] = path, ["error"] = err.Message });
            }
        }
        return new JsonObject
        {
            ["reverted"] = reverted,
            ["errors"] = errors,
            ["ok"] = errors.Count == 0,
        };
    }

    /// <summary>
    /// workers.load_earlier（B8）：长会话截断后向前翻页。返回 beforeId 之前的
    /// 消息（逆序最新在前，limit 默认 200），并给出是否还有更早。
    /// </summary>
    public JsonObject LoadEarlier(string workerId, string? beforeId, int limit)
    {
        var slot = FindWorker(workerId);
        var sess = slot is not null && slot.Sessions.TryGetValue(slot.ActiveLocalId ?? "", out var s)
            ? s
            : null;
        if (sess is null)
            throw Err(ErrorCodes.WorkerNotFound, $"no active session for worker: {workerId}");
        List<WorkerMessageRecord> all;
        lock (_stateLock) all = sess.Messages.ToList();
        var cap = Math.Clamp(limit, 1, 500);
        var idx = all.Count;
        if (!string.IsNullOrEmpty(beforeId))
        {
            var found = all.FindIndex(m => m.Id == beforeId);
            if (found >= 0) idx = found;
        }
        var earlier = all.Take(idx).TakeLast(cap).ToList();
        var more = idx - earlier.Count > 0;
        return new JsonObject
        {
            ["workerId"] = workerId,
            ["localId"] = sess.LocalId,
            ["messages"] = JsonSerializer.SerializeToNode(earlier, JsonOpts) ?? new JsonArray(),
            ["more"] = more,
            ["revision"] = sess.MessagesRevision,
        };
    }

    // ───────────────────────────── 消息操作（B1/B2） ─────────────────────────────

    /// <summary>B2：rewind —— 截断目标 user 消息及其后全部内容，以编辑文本重放。
    /// 空闲会话限定；skipDutyCompose=true（编辑文本即最终形态，不重复注入 duty）。</summary>
    public async Task<WorkerSendData> RewindAsync(string workerId, string? localId, string messageId, string text)
    {
        var body = (text ?? "").Trim();
        if (body.Length == 0) throw Err(ErrorCodes.MissingParam, "text is required");
        if (string.IsNullOrWhiteSpace(messageId)) throw Err(ErrorCodes.MissingParam, "messageId is required");

        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, localId, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.WorkerBusy, $"worker {slot.WorkerId} session is busy; rewind only when idle");

        _sink.WorkerFocus(slot.WorkspaceId, slot.WorkerId);
        lock (_stateLock)
        {
            var idx = sess.Messages.FindIndex(m => m.Id == messageId);
            if (idx < 0) throw Err(ErrorCodes.NotFound, $"message not found: {messageId}");
            if (sess.Messages[idx].Role != "user")
                throw Err(ErrorCodes.BadJson, "only user messages can be replayed");
            sess.Messages.RemoveRange(idx, sess.Messages.Count - idx);
            sess.MessagesRevision++;
            sess.LastError = null;
            slot.LastError = null;
        }
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);

        var run = EnqueueOrSendAsync(slot, sess, body, "panel", wait: false, skipDutyCompose: true);
        _ = run.ContinueWith(
            t => _sink.Log("warn", $"[workers] rewind send failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
        return new WorkerSendData
        {
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            SessionId = sess.SessionId,
            Delivered = true,
            Queued = false,
            TimedOut = false,
        };
    }

    /// <summary>B1：从 transcript 删除单条消息（空闲会话限定）。</summary>
    public void DeleteMessage(string workerId, string? localId, string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) throw Err(ErrorCodes.MissingParam, "messageId is required");
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, localId, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.WorkerBusy, $"worker {slot.WorkerId} session is busy; delete only when idle");
        lock (_stateLock)
        {
            var idx = sess.Messages.FindIndex(m => m.Id == messageId);
            if (idx < 0) throw Err(ErrorCodes.NotFound, $"message not found: {messageId}");
            sess.Messages.RemoveAt(idx);
            sess.MessagesRevision++;
        }
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);
    }

    /// <summary>B1：Fork —— 新建会话并把当前 transcript（到 messageId 为止，含）复制为新会话历史。
    /// agent 侧为全新 ACP session（无法克隆其内部上下文），UI 保留完整历史。notify 重置 none。</summary>
    public void ForkSession(string workerId, string? localId, string? messageId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, localId, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.Busy, "Worker is busy — stop the turn first");
        _ = Task.Run(async () =>
        {
            try
            {
                var newSessionId = await sess.Manager.NewSessionAsync(sess.Cwd, CancellationToken.None).ConfigureAwait(false);
                lock (_stateLock)
                {
                    var end = sess.Messages.Count;
                    if (!string.IsNullOrWhiteSpace(messageId))
                    {
                        var idx = sess.Messages.FindIndex(m => m.Id == messageId);
                        if (idx >= 0) end = idx + 1;
                    }
                    var copy = new List<WorkerMessageRecord>(end);
                    for (var i = 0; i < end && i < sess.Messages.Count; i++)
                    {
                        var m = sess.Messages[i];
                        copy.Add(new WorkerMessageRecord
                        {
                            Id = m.Id,
                            Role = m.Role,
                            Text = m.Text,
                            Kind = m.Kind,
                            Label = m.Label,
                            ToolKind = m.ToolKind,
                            Status = m.Status,
                            Detail = m.Detail,
                            DetailSections = m.DetailSections is null
                                ? null
                                : m.DetailSections.Select(s => new WorkerMessageDetailSection
                                {
                                    Kind = s.Kind,
                                    Label = s.Label,
                                    Body = s.Body,
                                }).ToList(),
                            Path = m.Path,
                            Variant = m.Variant,
                            Source = m.Source,
                        });
                    }
                    sess.Generation += 1;
                    sess.Messages.Clear();
                    sess.Messages.AddRange(copy);
                    sess.MessagesRevision++;
                    sess.Queue.Clear();
                    sess.LastError = null;
                    sess.NotifyMode = WorkerNotifyMode.None;
                    sess.SessionId = newSessionId;
                    sess.Status = WorkerSlotStatus.Idle;
                    slot.Status = WorkerSlotStatus.Idle;
                    slot.LastActiveAt = Now;
                    slot.WrittenFiles.Clear();
                }
                FireWorkerChanged(slot);
                PushSessionMessages(slot, sess);
            }
            catch (Exception err)
            {
                lock (_stateLock)
                {
                    sess.LastError = err.Message;
                    sess.Status = WorkerSlotStatus.Error;
                    slot.Status = WorkerSlotStatus.Error;
                }
                FireWorkerChanged(slot);
            }
        });
    }
}
