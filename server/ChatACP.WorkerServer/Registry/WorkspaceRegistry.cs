using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ChatACP.WorkerServer.Core;

namespace ChatACP.WorkerServer;

/// <summary>
/// 工作区注册表（IWorkspaceRegistry）：workspaceId = "ws_" + SHA256(小写归一路径) 前 8 hex，
/// 跨插件重启稳定。注册不等于在线——online 由心跳回写。
/// </summary>
public sealed class WorkspaceRegistry : IWorkspaceRegistry
{
    private readonly ConcurrentDictionary<string, WorkspaceInfo> _workspaces = new();

    public static string ComputeId(string workspacePath)
    {
        var norm = workspacePath.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
        return "ws_" + Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    public WorkspaceInfo Register(WorkspaceRegistration reg)
    {
        var id = ComputeId(reg.WorkspacePath);
        var info = new WorkspaceInfo
        {
            WorkspaceId = id,
            WorkspacePath = reg.WorkspacePath,
            Name = string.IsNullOrWhiteSpace(reg.Name) ? Path.GetFileName(reg.WorkspacePath.TrimEnd('\\', '/')) : reg.Name!,
            Online = true,
            RegisteredAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            LastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Capabilities = reg.Capabilities ?? [],
            ContextWindow = reg.ContextWindow,
            PluginPid = reg.PluginPid,
            VirtualAgents = reg.VirtualAgents ?? [],
        };
        var added = _workspaces.AddOrUpdate(id, info, (_, old) =>
        {
            // 重注册（插件重启/窗口 reload）：保留 RegisteredAt，刷新其余
            info.RegisteredAt = old.RegisteredAt;
            return info;
        });
        OnChanged?.Invoke(All());
        return added;
    }

    public bool Unregister(string workspaceId)
    {
        var removed = _workspaces.TryRemove(workspaceId, out _);
        if (removed) OnChanged?.Invoke(All());
        return removed;
    }

    public WorkspaceInfo? Get(string workspaceId) =>
        _workspaces.TryGetValue(workspaceId, out var w) ? w : null;

    public WorkspaceInfo? GetByPath(string workspacePath) => Get(ComputeId(workspacePath));

    public IReadOnlyList<WorkspaceInfo> All() => _workspaces.Values.OrderBy(w => w.Name).ToList();

    public void UpdateOnline(string workspaceId, bool online)
    {
        if (!_workspaces.TryGetValue(workspaceId, out var w)) return;
        var changed = w.Online != online;
        w.Online = online;
        w.LastHeartbeat = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (changed) OnChanged?.Invoke(All());
    }

    public event Action<IReadOnlyList<WorkspaceInfo>>? OnChanged;
}
