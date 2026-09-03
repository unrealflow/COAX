using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Config;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// WorkerService — 会话 spawn / ensureWorker 复用策略 / send / wait / runPrompt /
// cancel / stop / auto-continue（workerService.ts 857-993, 1732-1950, 1974-2345,
// 2676-3100, 3553-3666, 3975-4021 移植）。
// ─────────────────────────────────────────────────────────────────────────────

public sealed partial class WorkerService
{
    // ───────────────────────────── 会话 spawn ─────────────────────────────

    private async Task<WorkerSession> SpawnSessionAsync(WorkerSlot slot, string localId, string cwd, string? preferredModelId)
    {
        var entry = await ResolveAgentEntryAsync(slot.AgentName, slot.WorkspaceId).ConfigureAwait(false)
                    ?? throw Err(ErrorCodes.UnknownAgent, $"unknown agent: {slot.AgentName}");
        if (string.IsNullOrEmpty(entry.Command))
            throw Err(ErrorCodes.Internal, $"no command for agent {slot.AgentName}");

        var sess = new WorkerSession { LocalId = localId, Cwd = cwd };
        var (bridgeUrl, bridgeToken) = WorkspaceEndpoint(slot.WorkspaceId);
        var options = new AgentManagerOptions
        {
            Entry = entry,
            WorkerId = slot.WorkerId,
            WorkspaceId = slot.WorkspaceId,
            WorkspacePath = slot.WorkspacePath,
            Sink = _sink,
            Handlers = BuildReverseHandlers(slot, sess, entry),
            Config = _config,
            Bridge = _bridge,
            WorkspaceBridgeUrl = bridgeUrl,
            WorkspaceBridgeToken = bridgeToken,
            McpDir = _opts.McpDir,
            ServerBaseUrl = _opts.ServerBaseUrl,
            ServerToken = DerivedWorkerToken(slot.WorkerId),
            ServerSecret = _opts.ServerSecret,
            WorkersMcpScript = _opts.WorkersMcpScript,
        };
        var manager = _agents.Create(options);
        sess.Manager = manager;
        manager.OnUpdate += ev => HandleUpdate(slot, sess, ev);
        manager.OnExited += (exitCode, intentional) => HandleAgentExited(slot, sess, exitCode, intentional);

        try
        {
            await manager.EnsureReadyAsync(CancellationToken.None).ConfigureAwait(false);
            sess.SessionId = await manager.NewSessionAsync(cwd, CancellationToken.None).ConfigureAwait(false);

            var wantModel = preferredModelId?.Trim() ?? slot.PreferredModelId;
            if (!string.IsNullOrEmpty(wantModel))
            {
                try
                {
                    await manager.SelectModelAsync(sess.SessionId, wantModel).ConfigureAwait(false);
                }
                catch (Exception err)
                {
                    // Keep session; Primary can mode=set_model or use default model.
                    _sink.Log("warn", $"[workers] selectModel({wantModel}) failed: {err.Message}");
                }
            }

            lock (_stateLock)
            {
                sess.Status = WorkerSlotStatus.Idle;
                slot.Status = WorkerSlotStatus.Idle;
            }
            return sess;
        }
        catch
        {
            // ensureReady/selectModel failure must not leak agent process
            try { await manager.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
            throw;
        }
    }

    private AgentReverseHandlers BuildReverseHandlers(WorkerSlot slot, WorkerSession sess, AgentEntry entry)
    {
        return new AgentReverseHandlers
        {
            ReadTextFile = path =>
            {
                var content = WritePipeline.ReadTextFile(sess.Cwd, path);
                if (content is null) return Task.FromResult<string?>(null);
                // 播种快照：读路径全文入基线（guardWrite 对比；存 slice 前全文）。
                try { sess.SnapshotStore.Set(WritePipeline.ResolveAbsolute(path, sess.Cwd), content); }
                catch { /* ignore */ }
                return Task.FromResult<string?>(content);
            },
            WriteTextFile = (path, content) => WorkerWriteFileAsync(slot, sess, path, content),
            RequestPermission = (toolName, description, opts) =>
                HandleRequestPermissionAsync(slot, sess, entry, toolName, description, opts),
            Elicitation = req => HandleElicitationAsync(slot, sess, entry, req),
        };
    }

    private async Task WorkerWriteFileAsync(WorkerSlot slot, WorkerSession sess, string filePath, string content)
    {
        var cfg = Cfg;
        var policy = _opts.DirtyFilePolicy ?? cfg.DirtyFilePolicy;
        await WritePipeline.WriteAsync(new WritePipelineRequest
        {
            WorkspaceId = slot.WorkspaceId,
            Duty = slot.Duty,
            Role = slot.Role,
            WorkspaceRoots = [slot.WorkspacePath],
            Cwd = sess.Cwd,
            FilePath = filePath,
            Content = content,
            SnapshotStore = sess.SnapshotStore,
            GuardEnabled = true,
            PreserveEol = true,
            DirtyFilePolicy = policy,
            DirtyPathsQuery = DirtyPathsQueryFor(slot.WorkspaceId, slot.WorkspacePath, policy),
            ConfirmAsync = abs => ConfirmDirtyWriteAsync(slot, sess, abs),
            HasConfirmClient = HasAnyClient(),
            ConfirmTimeoutMs = _opts.ConfirmTimeoutMs,
            OnWritten = abs => RecordWorkerWrite(slot, sess, abs),
            // 首次写入才记原始基线（后续写入保留最早的 pre-write 内容）。
            OnBeforeWrite = (abs, lastProvided, current) =>
            {
                lock (_stateLock)
                {
                    if (!sess.FileOrigins.ContainsKey(abs))
                        sess.FileOrigins[abs] = lastProvided ?? current;
                }
            },
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// v3 dirtyFilePolicy dirty 查询来源：bridge 在线 → 插件 EditTracker；否则
    /// policy=git → git status 探测（独立模式默认）；否则 null（无脏文件）。
    /// </summary>
    private Func<JsonObject, Task<JsonObject?>>? DirtyPathsQueryFor(string workspaceId, string workspacePath, string policy)
    {
        if (_bridge.IsOnline(workspaceId))
            return paths => _bridge.CallAsync(workspaceId, "dirty_paths", paths);
        if (policy == "git")
            return _ => GitDirtyPathsAsync(workspacePath);
        return null;
    }

    /// <summary>git status --porcelain 探测工作区未提交修改（相对路径，'/' 化 + 小写）。</summary>
    private static async Task<JsonObject?> GitDirtyPathsAsync(string workspacePath)
    {
        var dirty = new JsonArray();
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Directory.Exists(workspacePath) ? workspacePath : Directory.GetCurrentDirectory(),
            };
            psi.ArgumentList.Add("status");
            psi.ArgumentList.Add("--porcelain");
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) return new JsonObject { ["dirty"] = dirty };
            var stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0) return new JsonObject { ["dirty"] = dirty };
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (trimmed.Length <= 3) continue; // 跳过 XY 状态列
                var rel = trimmed[3..].Trim().Replace('\\', '/');
                if (rel.Length > 0) dirty.Add(rel);
            }
        }
        catch
        {
            // git 不可用 → 视为无脏文件
        }
        return new JsonObject { ["dirty"] = dirty };
    }

    // ───────────────────────────── ensureWorker（复用策略五条）─────────────────────────────

    internal sealed record EnsureOpts
    {
        public required string WorkspaceId { get; init; }
        public string? AgentName { get; init; }
        public string? Duty { get; init; }
        public string? Label { get; init; }
        public string? Cwd { get; init; }
        public string? ModelId { get; init; }
        public bool ForceNew { get; init; }
        /// <summary>primary/worker MCP: reuse only (never spawn). panel: may create.</summary>
        public string CallerRole { get; init; } = "primary";
        public string? ExcludeWorkerId { get; init; }
    }

    internal sealed record EnsureResult
    {
        public required WorkerSlot Slot { get; init; }
        public required WorkerSession Session { get; init; }
        public bool Reused { get; init; }
        public bool Recycled { get; init; }
    }

    /// <summary>
    /// Reuse policy (workerService.ts ensureWorker 857-993 移植，workspace 池内匹配):
    /// 1) Prefer idle worker with same duty (same agentName preferred)
    /// 2) Same duty exists but all busy → WORKER_BUSY (never queue onto busy)
    /// 3) Primary / worker MCP: no match → PRIMARY_CREATE_LOCKED (panel only may create)
    /// 4) Panel: create if under maxWorkers (0 = unlimited)
    /// 5) At max: recycle LRU idle non-matching duty, then create
    /// </summary>
    internal async Task<EnsureResult> EnsureWorkerAsync(EnsureOpts opts)
    {
        var duty = WorkerDuty.ResolveDuty(opts.Duty);
        var agentName = (opts.AgentName ?? "").Trim();
        var modelId = opts.ModelId?.Trim();
        var excludeId = (opts.ExcludeWorkerId ?? "").Trim();
        var primaryLocked = opts.CallerRole is "primary" or "worker";
        var pool = Pool(opts.WorkspaceId, create: true);

        if (!opts.ForceNew)
        {
            List<WorkerSlot> matches;
            lock (_stateLock)
            {
                matches = pool.Values
                    .Where(s => s.Duty == duty && s.WorkerId != excludeId && s.Role != WorkerSlot.RoleHub)
                    .ToList();
            }
            var idleMatches = matches.Where(s => !IsSlotBusy(s)).ToList();
            if (idleMatches.Count > 0)
            {
                double Score(WorkerSlot s) =>
                    (agentName.Length > 0 && s.AgentName == agentName ? 10 : 0) + s.LastActiveAt / 1e15;
                idleMatches.Sort((a, b) => Score(b).CompareTo(Score(a)));
                var pick = idleMatches[0];
                var sess = ResolveSession(pick, null, null);
                if (modelId is { Length: > 0 })
                {
                    var current = CurrentModelId(sess) ?? pick.PreferredModelId;
                    if (modelId != current)
                    {
                        try
                        {
                            await TrySelectModelAsync(sess, modelId).ConfigureAwait(false);
                            pick.PreferredModelId = modelId;
                        }
                        catch (Exception err)
                        {
                            _sink.Log("warn", $"[workers] ensureWorker selectModel failed: {err.Message}");
                        }
                    }
                }
                lock (_stateLock) pick.LastActiveAt = Now;
                FireWorkerChanged(pick);
                return new EnsureResult { Slot = pick, Session = sess, Reused = true };
            }
            if (matches.Count > 0)
            {
                // Same duty exists but every candidate is busy — do not queue / do not spawn duplicate.
                throw Err(ErrorCodes.WorkerBusy,
                    $"All workers for duty={duty} are busy. Wait until idle or pick another workerId.");
            }
        }

        // Need a new slot — Primary/worker MCP cannot create.
        if (primaryLocked)
        {
            throw Err(ErrorCodes.PrimaryCreateLocked,
                opts.ForceNew
                    ? $"Primary cannot create or forceNew workers. Reuse an existing worker (duty={duty}) via workerId, or create one from the Workers panel."
                    : $"Primary cannot create workers: no existing worker for duty={duty}" +
                      (excludeId.Length > 0 ? $" (self {excludeId} excluded)" : "") +
                      ". Create a worker from the Workers panel first, then call with workerId or matching duty to reuse.");
        }

        // Panel path: create under optional cap (LRU recycle)
        var cfg = Cfg;
        var recycled = false;
        List<WorkerSlot> poolSnapshot;
        lock (_stateLock) poolSnapshot = [.. pool.Values];
        if (cfg.MaxWorkers > 0 && poolSnapshot.Count >= cfg.MaxWorkers)
        {
            var idleOthers = poolSnapshot
                .Where(s => s.Duty != duty && !IsSlotBusy(s))
                .OrderBy(s => s.LastActiveAt)
                .ToList();
            if (idleOthers.Count == 0)
                throw Err(ErrorCodes.AllBusy,
                    $"maxWorkers ({cfg.MaxWorkers}) reached and no idle worker to recycle for duty={duty}. " +
                    "Wait for a free slot or stop a worker.");
            await StopCoreAsync(idleOthers[0], force: true, forgetLastUsed: false).ConfigureAwait(false);
            recycled = true;
        }

        if (agentName.Length == 0)
            throw Err(ErrorCodes.MissingParam,
                "agentName is required to create a new worker. Call mode=list for availableAgents.");

        var created = await CreateSlotAsync(opts.WorkspaceId, agentName, duty, opts.Label, modelId, opts.CallerRole).ConfigureAwait(false);
        return new EnsureResult { Slot = created.Slot, Session = created.Session, Reused = false, Recycled = recycled };
    }

    private string? CurrentModelId(WorkerSession sess)
    {
        try { return sess.Manager.GetSessionInfo(sess.SessionId ?? "")?.CurrentModelId; }
        catch { return null; }
    }

    private async Task<bool> TrySelectModelAsync(WorkerSession sess, string modelId)
    {
        try
        {
            return await sess.Manager.SelectModelAsync(sess.SessionId ?? "", modelId).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>createWorker 移植（面板/ensureWorker 共用；callerRole=panel 才写 lastUsed）。</summary>
    private async Task<(WorkerSlot Slot, WorkerSession Session)> CreateSlotAsync(
        string workspaceId, string agentName, string duty, string? label, string? modelId, string callerRole)
    {
        var ws = RequireWorkspace(workspaceId);
        var pool = Pool(workspaceId, create: true);
        lock (_stateLock)
        {
            var cfg = Cfg;
            if (cfg.MaxWorkers > 0 && pool.Count >= cfg.MaxWorkers)
                throw Err(ErrorCodes.MaxWorkers, $"maxWorkers ({cfg.MaxWorkers}) reached");
            if (cfg.MaxAgentProcesses > 0 && TotalProcessCount() >= cfg.MaxAgentProcesses)
                throw Err(ErrorCodes.MaxProcesses, $"maxAgentProcesses ({cfg.MaxAgentProcesses}) reached");
        }
        if (duty == WorkerDutyId.Developer && DeveloperWorkerCount() >= 1)
            throw Err(ErrorCodes.DeveloperLimit,
                "Only one developer worker is allowed at a time. Stop the existing developer worker first.");
        await RequireAgentKnownAsync(agentName, workspaceId).ConfigureAwait(false);

        var slot = new WorkerSlot
        {
            WorkerId = NewId("w"),
            Label = (label ?? $"{agentName}:{duty}").Trim(),
            AgentName = agentName,
            Duty = duty,
            PreferredModelId = modelId?.Trim(),
            Cwd = ws.WorkspacePath,
            Status = WorkerSlotStatus.Starting,
            CreatedAt = Now,
            LastActiveAt = Now,
            WorkspaceId = workspaceId,
            WorkspacePath = ws.WorkspacePath,
        };
        var localId = NewId("s");
        slot.ActiveLocalId = localId;
        lock (_stateLock)
        {
            pool[slot.WorkerId] = slot;
            _workerWorkspace[slot.WorkerId] = workspaceId;
        }
        FireWorkerChanged(slot);
        try
        {
            var sess = await SpawnSessionAsync(slot, localId, ws.WorkspacePath, slot.PreferredModelId).ConfigureAwait(false);
            lock (_stateLock)
            {
                slot.Sessions[sess.LocalId] = sess;
                slot.ActiveLocalId = sess.LocalId;
                slot.Status = WorkerSlotStatus.Idle;
            }
            FireWorkerChanged(slot);
            if (callerRole == "panel")
                PatchLastUsedSafe(duty, agentName, slot.Label, slot.PreferredModelId);
            return (slot, sess);
        }
        catch (Exception err)
        {
            lock (_stateLock)
            {
                slot.Status = WorkerSlotStatus.Error;
                slot.LastError = err.Message;
                pool.Remove(slot.WorkerId);
                _workerWorkspace.Remove(slot.WorkerId);
            }
            _sink.WorkerRemoved(workspaceId, slot.WorkerId);
            throw;
        }
    }

    // ───────────────────────────── session 解析 ─────────────────────────────

    private WorkerSession ResolveSession(WorkerSlot slot, string? localId, string? sessionId)
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(localId) && slot.Sessions.TryGetValue(localId.Trim(), out var byLocal))
                return byLocal;
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                foreach (var sess in slot.Sessions.Values)
                    if (sess.SessionId == sessionId) return sess;
            }
            if (!string.IsNullOrEmpty(slot.ActiveLocalId) && slot.Sessions.TryGetValue(slot.ActiveLocalId, out var active))
                return active;
            var first = slot.Sessions.Values.FirstOrDefault();
            if (first is not null) return first;
        }
        throw Err(ErrorCodes.SessionNotFound, "no session on worker");
    }

    private WorkerSession RequireSession(WorkerSlot slot, string? localId, string? sessionId) =>
        ResolveSession(slot, localId, sessionId);

    // ───────────────────────────── send ─────────────────────────────

    /// <summary>
    /// toolSend 移植：仅 idle（worker+session 双检查 WORKER_BUSY）；MCP 通道 wait 默认
    /// true、面板通道（callerChannel=panel）默认 false；notify≠none 强制异步；
    /// 超时 → WAIT_TIMEOUT 部分快照（timedOut:true + hint，非 throw）。
    /// </summary>
    public async Task<WorkerSendData> SendAsync(WorkersToolArgs args, ToolCallerContext caller)
    {
        var text = (args.Text ?? "").Trim();
        if (text.Length == 0) throw Err(ErrorCodes.MissingParam, "text is required");

        var workspaceId = ResolveCallerWorkspace(args, caller);
        var isMcpPrimary = caller.CallerChannel == "mcp" && caller.CallerRole == "primary";
        var notifyMode = ResolveNotifyMode(args,
            isMcpPrimary && HasPrimaryHandler(workspaceId) ? WorkerNotifyMode.Primary : WorkerNotifyMode.None);
        if (notifyMode != WorkerNotifyMode.None)
            GatesPrimaryNotify(workspaceId, caller);

        // 消息来源语义（workerTypes.ts）：panel = 面板 UI；primary = MCP/Primary 编排。
        var source = caller.CallerChannel switch
        {
            "panel" => "panel",
            "mcp" => caller.CallerRole == "primary" ? "primary" : "panel",
            _ => "primary",
        };
        // MCP 通道 wait 默认 true；面板通道（callerChannel=panel）默认 false（§6.3）。
        var wait = notifyMode != WorkerNotifyMode.None
            ? false
            : args.Wait.HasValue ? args.Wait.Value : caller.CallerChannel != "panel";
        var timeoutMs = ClampTimeoutMs(args.TimeoutMs, _opts);

        WorkerSlot slot;
        bool? reused = null;
        if (!string.IsNullOrWhiteSpace(args.WorkerId))
        {
            slot = RequireScopedWorker(args.WorkerId, workspaceId);
            if (IsSlotBusy(slot))
                throw Err(ErrorCodes.WorkerBusy,
                    $"worker {slot.WorkerId} is busy; send only to idle workers (no queue)");
        }
        else
        {
            var ensured = await EnsureWorkerAsync(new EnsureOpts
            {
                WorkspaceId = workspaceId,
                AgentName = args.AgentName?.Trim(),
                Duty = args.Duty,
                ModelId = args.ModelId?.Trim(),
                Label = args.Label?.Trim(),
                CallerRole = caller.CallerRole == "worker" ? "worker" : "primary",
                ExcludeWorkerId = caller.CallerWorkerId?.Trim(),
            }).ConfigureAwait(false);
            slot = ensured.Slot;
            reused = ensured.Reused;
            if (IsSlotBusy(slot))
                throw Err(ErrorCodes.WorkerBusy,
                    $"worker {slot.WorkerId} is busy; send only to idle workers (no queue)");
        }
        var sess = ResolveSession(slot, args.LocalId, args.SessionId);
        if (notifyMode == WorkerNotifyMode.Next && slot.Duty == WorkerDutyId.DesignerReviewer)
            throw Err(ErrorCodes.NotifyNextUnsupported,
                "Merged duty (designer+reviewer) always notifies Primary; notifyMode next is not supported");
        bool sessionBusy;
        lock (_stateLock) sessionBusy = sess.Busy;
        if (sessionBusy)
            throw Err(ErrorCodes.WorkerBusy,
                $"session {sess.LocalId} is busy; send only to idle workers (no queue)");

        _sink.WorkerFocus(slot.WorkspaceId, slot.WorkerId);

        // New user input resets the banner before the turn baseline is captured.
        ResetWrittenFilesBanner(slot);
        int writesBefore;
        int msgCountBefore;
        lock (_stateLock)
        {
            writesBefore = slot.WrittenFiles.Count;
            msgCountBefore = sess.Messages.Count;
        }

        // Panel sticky notify + cancel-pause retarget（sendFromUi 语义）。
        if (notifyMode == WorkerNotifyMode.None && caller.CallerChannel == "panel")
        {
            lock (_stateLock)
            {
                if (sess.NotifyMode != WorkerNotifyMode.None && HasPrimaryHandler(workspaceId))
                {
                    if (sess.PendingPrimaryNotify is { } pending)
                    {
                        if (!sess.Busy)
                        {
                            // Idle-after-cancel only: retarget deferred notify to this follow-up.
                            pending.MsgCountBefore = sess.Messages.Count;
                            pending.WritesBefore = slot.WrittenFiles.Count;
                        }
                    }
                    else
                    {
                        ArmPrimaryNotify(slot, sess, sess.NotifyMode);
                    }
                }
            }
        }

        if (notifyMode != WorkerNotifyMode.None)
        {
            lock (_stateLock)
            {
                sess.NotifyMode = notifyMode;
                ArmPrimaryNotify(slot, sess, notifyMode);
            }
        }

        if (!wait)
        {
            try
            {
                var run = EnqueueOrSendAsync(slot, sess, text, source, wait: false, images: args.Images);
                _ = run.ContinueWith(
                    t => _sink.Log("warn", $"[workers] background send failed: {t.Exception?.GetBaseException().Message}"),
                    TaskContinuationOptions.OnlyOnFaulted);
                var data = new WorkerSendData
                {
                    WorkerId = slot.WorkerId,
                    LocalId = sess.LocalId,
                    SessionId = sess.SessionId,
                    Reused = reused == true,
                    Delivered = true,
                    Queued = false,
                    TimedOut = false,
                };
                if (notifyMode != WorkerNotifyMode.None)
                {
                    data.Hint = NotifyAsyncHint;
                }
                return data;
            }
            catch
            {
                // Never leave a dangling registration when delivery failed.
                lock (_stateLock) sess.PendingPrimaryNotify = null;
                throw;
            }
        }

        var runTask = EnqueueOrSendAsync(slot, sess, text, source, wait: true, images: args.Images);
        var done = await Task.WhenAny(runTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (done != runTask)
        {
            _ = runTask.ContinueWith(
                t => _sink.Log("warn", $"[workers] send wait abandoned: {t.Exception?.GetBaseException().Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
            // WAIT_TIMEOUT 部分快照：token-lean — 只回最新一条完整 assistant 消息
            // （本回合窗口内，绝不带旧回合的回复）。
            List<WorkerMessageRecord> turnMessages;
            lock (_stateLock)
                turnMessages = NewestAssistantMessage(ForToolTranscript(sess.Messages.Skip(msgCountBefore).ToList(), args.IncludeThoughts));
            var dataTimeout = new WorkerSendData
            {
                WorkerId = slot.WorkerId,
                LocalId = sess.LocalId,
                SessionId = sess.SessionId,
                Reused = reused == true,
                Delivered = false,
                Queued = sess.Busy,
                TimedOut = true,
                AssistantText = JoinAssistantText(turnMessages),
                Messages = turnMessages,
                WrittenFiles = slot.WrittenFiles.Skip(writesBefore).ToList(),
                Hint = TimeoutHintFor(caller),
            };
            dataTimeout.ResultText = BuildWorkerResultText(slot, sess, "send-wait");
            return dataTimeout;
        }
        await runTask.ConfigureAwait(false);
        var exportPath = sess.LastExport?.Path;
        var exportAvailable = exportPath is not null;
        var includeMessages = exportAvailable ? args.IncludeMessages == true : args.IncludeMessages != false;
        List<WorkerMessageRecord> turn;
        lock (_stateLock)
        {
            turn = includeMessages
                ? ForToolTranscript(sess.Messages.Skip(msgCountBefore).ToList(), args.IncludeThoughts)
                : [];
        }
        var result = new WorkerSendData
        {
            WorkerId = slot.WorkerId,
            LocalId = sess.LocalId,
            SessionId = sess.SessionId,
            Reused = reused == true,
            Delivered = true,
            Queued = false,
            TimedOut = false,
            ExportPath = exportPath,
            ResultText = BuildWorkerResultText(slot, sess, "send-wait"),
            WrittenFiles = slot.WrittenFiles.Skip(writesBefore).ToList(),
        };
        if (includeMessages)
        {
            result.Messages = turn;
            result.AssistantText = JoinAssistantText(turn);
        }
        return result;
    }

    private string TimeoutHintFor(ToolCallerContext caller) =>
        caller.CallerChannel == "mcp" && caller.CallerRole == "primary"
            ? WaitAfterTimeoutMcpPrimaryHint
            : WaitAfterTimeoutHint;

    /// <summary>
    /// Deliver a prompt only when the session is idle. Busy → WORKER_BUSY.
    /// wait=false → fire-and-forget（runPrompt 自吞错误入 lastError 并在 finally
    /// fire pending notify）。
    /// </summary>
    private async Task EnqueueOrSendAsync(WorkerSlot slot, WorkerSession sess, string text, string source, bool wait, bool skipDutyCompose = false, JsonArray? images = null)
    {
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy)
            throw Err(ErrorCodes.WorkerBusy,
                $"worker {slot.WorkerId} session is busy; send only to idle workers (no queue)");
        var run = RunPromptAsync(slot, sess, text, source, skipDutyCompose, images: images);
        if (!wait)
        {
            _ = run.ContinueWith(
                t => _sink.Log("warn", $"[workers] background send failed: {t.Exception?.GetBaseException().Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
            return;
        }
        await run.ConfigureAwait(false);
    }

    // ───────────────────────────── runPrompt ─────────────────────────────

    private async Task RunPromptAsync(WorkerSlot slot, WorkerSession sess, string text, string source, bool skipDutyCompose, bool autoContinue = false, JsonArray? images = null)
    {
        // Workflow steps / hub 会话已含（或不需要）duty inject；hub 恒透传原始文本。
        var composed = (skipDutyCompose || slot.Role == WorkerSlot.RoleHub)
            ? text
            : WorkerDuty.ComposeWorkerSendText(slot.Duty, text);
        int gen;
        lock (_stateLock)
        {
            if (!autoContinue) sess.AutoContinues = 0;
            sess.Busy = true;
            sess.Generation += 1;
            sess.TurnGeneration = sess.Generation;
            gen = sess.Generation;
            sess.StreamMessageId = null;
            sess.StreamThoughtId = null;
            sess.Status = WorkerSlotStatus.Running;
            slot.Status = WorkerSlotStatus.Running;
            slot.LastActiveAt = Now;
            sess.Messages.Add(new WorkerMessageRecord
            {
                Id = NewId("m"),
                Role = "user",
                Text = composed,
                Source = source,
            });
            sess.MessagesRevision++;
            sess.LastError = null;
            slot.LastError = null;
            // P0-2：标题取首条用户消息（截断 ≤48 字符），作为本地会话历史展示。
            if (string.IsNullOrWhiteSpace(sess.Title))
            {
                var t = composed.ReplaceLineEndings(" ").Trim();
                sess.Title = t.Length > 48 ? t[..48] + "…" : t;
            }
        }
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);
        _sink.WorkerStatus(slot.WorkspaceId, slot.WorkerId, sess.LocalId, WorkerSlotStatus.Running, true);

        sess.CancelSource?.Dispose();
        sess.CancelSource = new CancellationTokenSource();
        var token = sess.CancelSource.Token;
        var autoContinueArmed = false;

        try
        {
            var res = await sess.Manager.PromptAsync(sess.SessionId ?? "", composed, token, images).ConfigureAwait(false);
            if (sess.Generation == gen)
            {
                var usage = MetaParse.ParsePromptMeta(ExtractMeta(res));
                if (usage is not null)
                    lock (_stateLock) sess.Usage = usage;
            }
        }
        catch (Exception err)
        {
            if (sess.Generation == gen)
            {
                var msg = err.Message;
                var cancelled = (err as WorkerServerException)?.Code == ErrorCodes.Cancelled ||
                                System.Text.RegularExpressions.Regex.IsMatch(msg, "cancel", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!cancelled)
                {
                    lock (_stateLock)
                    {
                        sess.LastError = msg;
                        slot.LastError = msg;
                        sess.Messages.Add(new WorkerMessageRecord
                        {
                            Id = NewId("e"),
                            Role = "system",
                            Text = msg,
                            Kind = "error",
                            Source = "system",
                        });
                        sess.MessagesRevision++;
                    }
                    PushSessionMessages(slot, sess);
                    autoContinueArmed = ArmWorkerAutoContinue(slot, sess, msg, gen);
                }
            }
        }
        finally
        {
            if (sess.Generation == gen)
            {
                string? lastError;
                lock (_stateLock)
                {
                    sess.Busy = false;
                    sess.Status = sess.LastError is not null ? WorkerSlotStatus.Error : WorkerSlotStatus.Idle;
                    var anyBusy = slot.Sessions.Values.Any(s => s.Busy);
                    slot.Status = anyBusy ? WorkerSlotStatus.Running
                        : sess.LastError is not null ? WorkerSlotStatus.Error
                        : WorkerSlotStatus.Idle;
                    lastError = sess.LastError;
                }
                FireWorkerChanged(slot);
                // Every completed turn writes a compact session export (best-effort,
                // BEFORE the completion notify so the injected message can reference it).
                ExportCompactSession(slot, sess);
                // Auto-continued turn skips its notify: the continued turn reports once.
                if (!autoContinueArmed)
                {
                    await FireCompletionNotifyAsync(slot, sess, lastError is null, lastError, sess.LastExport?.Path).ConfigureAwait(false);
                }
                // Success clears the streak — MUST run before FlushQueue.
                lock (_stateLock)
                {
                    if (sess.LastError is null) sess.AutoContinues = 0;
                }
                await FlushQueueAsync(slot, sess).ConfigureAwait(false);
            }
            // If cancelled (generation bumped), Cancel owns queue/busy cleanup.
        }
    }

    private static JsonObject? ExtractMeta(JsonObject promptResult)
    {
        if (promptResult.TryGetPropertyValue("_meta", out var meta) && meta is JsonObject mo) return mo;
        if (promptResult.TryGetPropertyValue("meta", out var meta2) && meta2 is JsonObject mo2) return mo2;
        return promptResult;
    }

    private async Task FlushQueueAsync(WorkerSlot slot, WorkerSession sess)
    {
        QueuedPrompt? next;
        bool busy;
        lock (_stateLock)
        {
            busy = sess.Busy;
            next = !busy && sess.Queue.Count > 0 ? DequeueLocked(sess) : null;
        }
        if (next is null) return;
        try
        {
            await RunPromptAsync(slot, sess, next.Text, next.Source, false, next.AutoContinue).ConfigureAwait(false);
            next.Tcs.TrySetResult(true);
        }
        catch (Exception err)
        {
            next.Tcs.TrySetException(err);
        }
    }

    private static QueuedPrompt? DequeueLocked(WorkerSession sess)
    {
        if (sess.Queue.Count == 0) return null;
        var next = sess.Queue[0];
        sess.Queue.RemoveAt(0);
        return next;
    }

    /// <summary>
    /// On a matched recoverable ACP error, enqueue a continue prompt so the
    /// post-turn FlushQueue drains it as the next turn. Returns true when armed.
    /// Config: ~/.chatacp/auto-continue.json（fail-closed）。
    /// </summary>
    private bool ArmWorkerAutoContinue(WorkerSlot slot, WorkerSession sess, string errorMessage, int gen)
    {
        if (sess.Generation != gen) return false;
        var cfg = AutoContinueConfig.Load();
        if (cfg is null) return false;
        var hit = AutoContinueConfig.Match(errorMessage, cfg.Patterns);
        if (hit is null) return false;
        lock (_stateLock)
        {
            var done = sess.AutoContinues;
            if (done >= cfg.MaxConsecutive) return false;
            sess.AutoContinues = done + 1;
            sess.Queue.Add(new QueuedPrompt
            {
                Text = cfg.Prompt,
                Source = "panel",
                AutoContinue = true,
            });
        }
        return true;
    }

    // ───────────────────────────── cancel / stop ─────────────────────────────

    /// <summary>
    /// Cancel the in-flight ACP turn and leave the worker idle（视为暂停）。
    /// Does **not** fire primary/next completion notify（pendingPrimaryNotify 保留，
    /// 下一回合补 fire）。Rejects queued waiters immediately.
    /// </summary>
    public void Cancel(string workerId, string? localId)
    {
        var slot = FindWorker(workerId) ?? throw Err(ErrorCodes.WorkerNotFound, $"worker not found: {workerId}");
        var sess = ResolveSession(slot, localId, null);
        List<QueuedPrompt> pending;
        lock (_stateLock)
        {
            sess.Generation += 1;
            sess.CancelSource?.Cancel();
            pending = new List<QueuedPrompt>(sess.Queue);
            sess.Queue.Clear();
            sess.Busy = false;
            sess.Status = WorkerSlotStatus.Idle;
            sess.LastError = null;
            slot.LastError = null;
            var anyBusy = slot.Sessions.Values.Any(s => s.Busy);
            slot.Status = anyBusy ? WorkerSlotStatus.Running : WorkerSlotStatus.Idle;
            sess.Messages.Add(new WorkerMessageRecord
            {
                Id = NewId("sys"),
                Role = "system",
                Text = "[paused] 已取消当前回合，可继续输入以修正工作路径",
                Source = "system",
            });
            sess.MessagesRevision++;
        }
        foreach (var q in pending)
            q.Tcs.TrySetException(Err(ErrorCodes.Cancelled, "cancelled by user"));
        FireWorkerChanged(slot);
        PushSessionMessages(slot, sess);
        // Pause, do not notify: pendingPrimaryNotify stays armed so a panel
        // follow-up can correct the path and then fire as originally registered.
    }

    /// <summary>Stop every session and remove the worker slot from the pool（面板路径：清 lastUsed）。</summary>
    public void Stop(string workerId, bool force)
    {
        var slot = FindWorker(workerId);
        if (slot is null) return;
        _ = StopCoreAsync(slot, force, forgetLastUsed: true);
    }

    private async Task StopCoreAsync(WorkerSlot slot, bool force, bool forgetLastUsed)
    {
        Dictionary<string, WorkerSession> sessions;
        lock (_stateLock)
        {
            var pool = Pool(slot.WorkspaceId);
            pool.Remove(slot.WorkerId);
            _workerWorkspace.Remove(slot.WorkerId);
            sessions = new Dictionary<string, WorkerSession>(slot.Sessions);
            slot.Sessions.Clear();
        }
        _sink.WorkerRemoved(slot.WorkspaceId, slot.WorkerId);
        if (forgetLastUsed && PoolSlots(slot.WorkspaceId).Count(w => w.Duty == slot.Duty) == 0)
        {
            try { _config.RemoveLastUsed(slot.Duty); }
            catch (Exception err) { _sink.Log("warn", $"[workers] forgetLastUsedDuty failed: {err.Message}"); }
        }
        foreach (var sess in sessions.Values)
        {
            try { await DisposeSessionRuntimeAsync(sess, slot).ConfigureAwait(false); }
            catch (Exception err) { _sink.Log("warn", $"[workers] disposeSessionRuntime: {err.Message}"); }
        }
        if (force)
        {
            foreach (var sess in sessions.Values)
            {
                try { sess.Manager.KillTree(); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>Tear down one session runtime (cancel + dispose process). Never throws.</summary>
    private async Task DisposeSessionRuntimeAsync(WorkerSession sess, WorkerSlot slot)
    {
        // Worker torn down mid-turn: fire the registered completion notify (ok:false).
        FireCompletionNotifyBackground(slot, sess, ok: false, lastError: sess.LastError, exportPath: null);
        lock (_stateLock)
        {
            sess.Generation += 1;
            sess.Busy = false;
        }
        try { sess.CancelSource?.Cancel(); } catch { /* ignore */ }
        List<QueuedPrompt> pending;
        lock (_stateLock)
        {
            pending = new List<QueuedPrompt>(sess.Queue);
            sess.Queue.Clear();
        }
        foreach (var q in pending)
            q.Tcs.TrySetException(Err(ErrorCodes.Cancelled, "session stopped"));
        try
        {
            await sess.Manager.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception err)
        {
            _sink.Log("warn", $"[workers] session dispose failed: {err.Message}");
        }
    }

    private void HandleAgentExited(WorkerSlot slot, WorkerSession sess, int? exitCode, bool intentional)
    {
        lock (_stateLock)
        {
            sess.Generation += 1;
            sess.Busy = false;
            sess.Status = WorkerSlotStatus.Error;
            sess.LastError = $"agent exited (code={exitCode?.ToString() ?? "unknown"})";
            slot.Status = WorkerSlotStatus.Error;
            slot.LastError = sess.LastError;
        }
        FireWorkerChanged(slot);
        _sink.Log("warn", $"[workers] agent exited worker={slot.WorkerId} code={exitCode}");
    }

    // ───────────────────────────── writtenFiles 记账 ─────────────────────────────

    private void ResetWrittenFilesBanner(WorkerSlot slot)
    {
        lock (_stateLock)
        {
            if (slot.WrittenFiles.Count == 0) return;
            slot.WrittenFiles.Clear();
        }
        FireWorkerChanged(slot);
    }

    private void RecordWorkerWrite(WorkerSlot slot, WorkerSession sess, string absPath)
    {
        WorkerMessageRecord record;
        lock (_stateLock)
        {
            var key = FsSnapshotStore.NormalizePathKey(absPath);
            var existingIdx = slot.WrittenFiles.FindIndex(w => FsSnapshotStore.NormalizePathKey(w.Path) == key);
            if (existingIdx >= 0) slot.WrittenFiles.RemoveAt(existingIdx);
            slot.WrittenFiles.Add(new WorkerWriteRecord { Path = absPath, At = Now, LocalId = sess.LocalId });
            while (slot.WrittenFiles.Count > MaxWrittenFiles)
                slot.WrittenFiles.RemoveAt(0);
            record = new WorkerMessageRecord
            {
                Id = NewId("w"),
                Role = "system",
                Text = "",
                Kind = "tool",
                Label = Path.GetFileName(absPath),
                Status = "completed",
                Detail = absPath,
                Source = "system",
            };
            sess.Messages.Add(record);
            sess.MessagesRevision++;
        }
        FireWorkerChanged(slot);
        _sink.WorkerChunk(slot.WorkspaceId, slot.WorkerId, sess.LocalId, record, sess.MessagesRevision);
    }

    private void FireWorkerChanged(WorkerSlot slot) => _sink.WorkerChanged(slot.WorkspaceId, ToListItem(slot));

    private void PushSessionMessages(WorkerSlot slot, WorkerSession sess)
    {
        List<WorkerMessageRecord> snapshot;
        bool truncated;
        long revision;
        lock (_stateLock)
        {
            (snapshot, truncated) = UiMessages.Limit(sess.Messages.ToList(), UiMessages.MaxUiSessionMessages);
            revision = sess.MessagesRevision;
        }
        _sink.WorkerMessages(slot.WorkspaceId, slot.WorkerId, sess.LocalId, snapshot, truncated, revision);
    }
}

/// <summary>agents.json workers.lastUsed 读取接缝（AgentsConfig 实现；集成方若替换实现需同时实现）。</summary>
public interface IAgentsConfigLastUsed
{
    JsonObject? GetLastUsed();
}
