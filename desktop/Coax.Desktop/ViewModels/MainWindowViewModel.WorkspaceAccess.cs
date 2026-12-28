using System;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 后台工作区访问：按路径取驻留状态与运行时（必要时建立），全程不切当前视图、不抢前台。
/// 供 TODO 自动驾驶、Super agent 工作流 / 会话与自动化目标工作区共用。
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>
    /// 按 cwd 取工作区状态；<paramref name="create"/> 时对可用目录建驻留状态（只建状态，不建运行时）。
    /// 目录不存在返回 null。
    /// </summary>
    internal WorkspaceState? WorkspaceStateFor(string? path, bool create)
    {
        var normalized = WorkspaceLauncher.Normalize(path);
        if (normalized is null) return null;
        if (string.Equals(normalized, _state.Cwd, StringComparison.OrdinalIgnoreCase)) return _state;
        if (Host is not { } host) return null;
        if (host.Residents.TryGetValue(normalized, out var resident)) return resident;
        if (!create) return null;
        try
        {
            return host.Ensure(normalized);
        }
        catch (Exception ex)
        {
            AddLog($"打开工作区失败（{normalized}）：{ex.Message}", "workspace");
            return null;
        }
    }

    /// <summary>取该工作区的运行时；没有就在这里建一份（后台建，不切视图）。失败返回 null 并记日志。</summary>
    internal WorkspaceRuntime? EnsureWorkspaceRuntime(WorkspaceState state)
    {
        if (state.Runtime is { } runtime) return runtime;
        try
        {
            return state.Runtime = BuildRuntime(state);
        }
        catch (Exception ex)
        {
            AddLog($"启动工作区运行时失败（{WorkspaceLauncher.DisplayName(state.Cwd)}）：{ex.Message}",
                "workspace");
            return null;
        }
    }

    /// <summary>按 cwd 取（必要时建立）工作区运行时；不切当前视图。</summary>
    internal WorkspaceRuntime? EnsureWorkspaceRuntime(string? path) =>
        WorkspaceStateFor(path, create: true) is { } state ? EnsureWorkspaceRuntime(state) : null;
}
