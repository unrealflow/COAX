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
}
