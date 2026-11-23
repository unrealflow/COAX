using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>
/// 多工作区宿主（§5.7.1）：按规范化 cwd 缓存每个工作区的 <see cref="WorkspaceState"/>
/// （文件树、终端、会话、服务与右栏状态）。窗口的视图模型只有一份，切工作区只换当前状态；
/// 旧工作区的会话 / 终端 / 后台回合继续运行；只有关窗才统一 <see cref="ShutdownAllAsync"/>。
/// </summary>
public sealed class WorkspaceHost
{
    private readonly Dictionary<string, WorkspaceState> _byPath =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前显示的工作区状态；切工作区只改这个引用。</summary>
    public WorkspaceState? Active { get; private set; }

    /// <summary>建状态的回调（由窗口视图模型提供：服务要接日志与全局开关）。</summary>
    public Func<string, WorkspaceState>? StateFactory { get; set; }

    /// <summary>
    /// 某个驻留工作区的 agent 列表发生变化。左栏的「工作区 → agent」树
    /// 由视图模型从这个事件重建，因此切工作区不会重建控件树，也不会重起会话。
    /// </summary>
    public event Action? Changed;

    /// <summary>已驻留的工作区（关窗收尾与诊断用）。</summary>
    public IReadOnlyDictionary<string, WorkspaceState> Residents => _byPath;

    /// <summary>取或建某工作区的状态；已经驻留的原样返回，不销毁。</summary>
    public WorkspaceState Ensure(string path)
    {
        var full = WorkspaceLauncher.Normalize(path)
            ?? throw new ArgumentException("不是可用目录：" + path, nameof(path));
        if (!_byPath.TryGetValue(full, out var state))
        {
            state = StateFactory?.Invoke(full)
                ?? throw new InvalidOperationException("WorkspaceHost 没有状态工厂");
            _byPath[full] = state;
            Changed?.Invoke();
        }
        return state;
    }

    /// <summary>把某个工作区标为当前视图（窗口挂接状态之后同步）。</summary>
    public void SetActive(WorkspaceState state)
    {
        _byPath[state.Cwd] = state;
        Active = state;
    }

    /// <summary>会话列表变化：左栏树刷新（由视图模型在会话标签变化时调用）。</summary>
    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>
    /// 退出收尾：并行释放驻留工作区的会话进程、终端与工作区级服务。
    /// 各工作区互不共享状态，串行 await 只会把每份等待相加（多工作区时是主要慢因）。
    /// VPN 是进程级共享实例，同样并行停，最后统一等齐。
    /// </summary>
    public async Task ShutdownAllAsync(Func<WorkspaceState, Task> stopState)
    {
        ExitTrace.Mark("shutdown.begin");
        var residents = _byPath.Values.ToList();
        _byPath.Clear();
        Active = null;
        ExitTrace.Mark($"shutdown.workspaces n={residents.Count}");

        var vpn = StopAsync(VpnService.DisposeSharedAsync);
        var workspaces = residents.Select(stopState).ToArray();
        await Task.WhenAll(workspaces).ConfigureAwait(false);
        ExitTrace.Mark("shutdown.workspaces.done");
        await vpn.ConfigureAwait(false);
        ExitTrace.Mark("shutdown.vpn.done");
    }

    private static async Task StopAsync(Func<ValueTask> stop)
    {
        try { await stop().ConfigureAwait(false); }
        catch (Exception) { /* 退出期竞态：单项失败不影响其它项 */ }
    }
}
