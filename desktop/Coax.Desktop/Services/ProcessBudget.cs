namespace Coax.Desktop.Services;

/// <summary>
/// 客户端级 agent 进程额度：所有驻留工作区的 primary 会话与所有 Worker 共用一份计数与上限。
/// <para>
/// 契约：每个启动入口先调用 <see cref="TryAcquire"/> / <see cref="TryAcquireWorker"/> 拿租约；
/// 拿不到就不起进程（调用方应先尝试回收空闲会话）。会话回收 / 关闭 / 启动失败时 Dispose 租约，
/// 计数只减一次。<see cref="Limit"/> 镜像 <c>sessions.maxSessions</c>，
/// <see cref="WorkerLimit"/> 镜像 <c>workers.maxWorkers</c>（0 = 不限），两者都是客户端总量，
/// 不再按工作区各算一份。
/// </para>
/// </summary>
public sealed class ProcessBudget
{
    public static ProcessBudget Shared { get; } = new();

    private int _agents;
    private int _workers;
    private int _limit = 6;
    private int _workerLimit;

    /// <summary>镜像 sessions.maxSessions（缺省 6）；构造会话前由宿主写入。</summary>
    public int Limit
    {
        get => Volatile.Read(ref _limit);
        set => Volatile.Write(ref _limit, Math.Max(1, value));
    }

    /// <summary>镜像 workers.maxWorkers（0 = 不限）；全客户端的 worker 进程一起算。</summary>
    public int WorkerLimit
    {
        get => Volatile.Read(ref _workerLimit);
        set => Volatile.Write(ref _workerLimit, Math.Max(0, value));
    }

    public int Agents => Volatile.Read(ref _agents);

    public int Workers => Volatile.Read(ref _workers);

    /// <summary>总量快照（诊断 / 设置页）。</summary>
    public string Describe() =>
        $"agents={Agents}/{Limit} workers={Workers}" + (WorkerLimit > 0 ? $"/{WorkerLimit}" : "");

    /// <summary>尝试占用一个 primary 进程额度；满额返回 false 且不改变计数。</summary>
    public bool TryAcquire(out Lease? lease)
    {
        lease = Acquire(ref _agents, Limit, worker: false);
        return lease is not null;
    }

    /// <summary>
    /// 尝试占用一个 worker 进程额度：同时受池级 maxWorkers（0 = 不限）与客户端级
    /// <see cref="WorkerLimit"/>（0 = 不限）约束，取两者较小的那个。
    /// </summary>
    public bool TryAcquireWorker(int poolLimit, out Lease? lease)
    {
        var global = WorkerLimit;
        var cap = global <= 0 ? poolLimit : poolLimit <= 0 ? global : Math.Min(global, poolLimit);
        lease = Acquire(ref _workers, cap, worker: true);
        return lease is not null;
    }

    private Lease? Acquire(ref int counter, int cap, bool worker)
    {
        while (true)
        {
            var current = Volatile.Read(ref counter);
            if (cap > 0 && current >= cap) return null;
            if (Interlocked.CompareExchange(ref counter, current + 1, current) == current)
                return new Lease(this, worker);
        }
    }

    private void Release(bool worker)
    {
        if (worker) Interlocked.Decrement(ref _workers);
        else Interlocked.Decrement(ref _agents);
    }

    /// <summary>一次额度占用；Dispose 幂等。</summary>
    public sealed class Lease : IDisposable
    {
        private ProcessBudget? _owner;
        private readonly bool _worker;

        internal Lease(ProcessBudget owner, bool worker)
        {
            _owner = owner;
            _worker = worker;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release(_worker);
        }
    }
}
