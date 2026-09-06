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
    /// restoreLastUsedOnOpen：仅在首次 BuildState 时，对当时已登记且池为空的工作区
    /// 各 restore 一次。之后面板新连接/注册的工作区只标记、不默认拉起 worker。
    /// </summary>
    private void MaybeRestoreLastUsed(IReadOnlyList<WorkspaceInfo> workspaces)
    {
        bool firstPass;
        lock (_stateLock)
        {
            firstPass = !_initialRestorePassDone;
            _initialRestorePassDone = true;
            if (!firstPass)
            {
                foreach (var w in workspaces)
                    _restoredWorkspaces.Add(w.WorkspaceId);
                return;
            }
        }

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
}
