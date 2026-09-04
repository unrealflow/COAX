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
}
