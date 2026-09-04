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
}
