namespace Coax.Desktop.Services;

/// <summary>
/// B4-2：进程级 cron 调度的组合根宿主。持有唯一的调度计时器与共享作业表 / 墓碑 / 弱引用所有者，
/// 生命周期由 <c>AppServices</c> 注册并由关窗 / 退出路径统一关闭；按工作区构造的
/// <see cref="AutomationService"/> 只借用共享表，实例释放不再停掉进程级计时器。
/// </summary>
public sealed class AutomationCronHost : IAsyncDisposable, IDisposable
{
    private static AutomationCronHost? _current;

    /// <summary>进程内当前宿主；未经过组合根（测试 / 工具）时惰性创建默认实例。</summary>
    internal static AutomationCronHost Current =>
        Volatile.Read(ref _current) ?? Interlocked.CompareExchange(ref _current, new AutomationCronHost(), null) ?? _current!;

    /// <summary>
    /// 组合根解析宿主时登记为当前实例，供 <see cref="AutomationService"/> 静态门面转发；
    /// 替换前先停掉旧实例的计时器，避免旧宿主继续驱动共享表的调度。
    /// </summary>
    internal static void SetCurrent(AutomationCronHost host)
    {
        var previous = Interlocked.Exchange(ref _current, host);
        if (!ReferenceEquals(previous, host)) previous?.Stop();
    }

    internal readonly object Gate = new();
    internal readonly List<CronJob> Jobs = [];
    internal readonly List<CronSkipRecord> SkipLog = [];
    internal readonly List<WeakReference<AutomationService>> Owners = [];
    internal readonly HashSet<string> DeletedKeys = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>已涉及的工作区（打开过的实例 + 作业里出现过的路径），用于扫描各工作区的 .vscode/.wci/automation/jobs.json。</summary>
    internal readonly HashSet<string> KnownWorkspaces = new(StringComparer.OrdinalIgnoreCase);
    internal bool WorkspaceMigrationTried;
    internal Timer? Timer;
    internal bool Loaded;
    internal long Rev;
    private int _started;

    /// <summary>是否已启动进程级调度计时器（组合根停止后为 false）。</summary>
    public bool IsRunning => Volatile.Read(ref _started) == 1;

    /// <summary>启动进程级唯一调度（20 s 一次）；重复调用无副作用。</summary>
    public void Start()
    {
        lock (Gate)
        {
            AutomationService.EnsureCronLoadedLocked();
            Timer ??= new Timer(_ => AutomationService.Tick(), null,
                AutomationService.SchedulerIntervalMs, AutomationService.SchedulerIntervalMs);
            Volatile.Write(ref _started, 1);
        }
    }

    /// <summary>停止并释放计时器（幂等）；共享表保留到进程结束或测试复位。</summary>
    public void Stop()
    {
        lock (Gate)
        {
            Timer?.Dispose();
            Timer = null;
            Volatile.Write(ref _started, 0);
        }
    }

    /// <summary>测试复位：停计时器并清空共享表、墓碑与弱引用所有者。</summary>
    internal void ResetForTest()
    {
        lock (Gate)
        {
            Timer?.Dispose();
            Timer = null;
            Jobs.Clear();
            SkipLog.Clear();
            Owners.Clear();
            DeletedKeys.Clear();
            KnownWorkspaces.Clear();
            WorkspaceMigrationTried = false;
            Loaded = false;
            Rev = 0;
            Volatile.Write(ref _started, 0);
        }
    }

    public void Dispose() => Stop();

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}
