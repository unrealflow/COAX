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
}
