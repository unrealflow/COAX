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
/// <para>
/// 2026-12-08：会话租约同时预占每会话内存预算（<see cref="ByteLimit"/> 默认来自
/// <see cref="Coax.Acp.SessionMemoryBudget.ProcessReservedBytes"/>）。进程数有界之外，
/// 字节也有界；预算满时新会话拿不到租约，和进程满额走同一条回收路径。
/// </para>
/// </summary>
public sealed class ProcessBudget
{
    public static ProcessBudget Shared { get; } = new();

    private int _agents;
    private int _workers;
    private int _limit = 6;
    private int _workerLimit;
    private long _reservedBytes;
    private long _byteLimit = Coax.Acp.SessionMemoryBudget.ProcessReservedBytes;
    private long _byteRejects;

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

    /// <summary>客户端级会话内存租约上限（字节，0 = 不限）。</summary>
    public long ByteLimit
    {
        get => Interlocked.Read(ref _byteLimit);
        set => Interlocked.Exchange(ref _byteLimit, Math.Max(0, value));
    }

    public long ReservedBytes => Interlocked.Read(ref _reservedBytes);

    /// <summary>预算满时被拒绝的字节上调次数（诊断：大于 0 说明实际用量顶到了客户端上限）。</summary>
    public long ByteRejects => Interlocked.Read(ref _byteRejects);

    /// <summary>按当前租约判断是否还能预占指定字节（0 字节或上限为 0 时总为 true）。</summary>
    public bool HasHeadroom(long bytes)
    {
        if (bytes <= 0) return true;
        var limit = ByteLimit;
        return limit <= 0 || Interlocked.Read(ref _reservedBytes) + bytes <= limit;
    }

    public int Agents => Volatile.Read(ref _agents);

    public int Workers => Volatile.Read(ref _workers);

    /// <summary>总量快照（诊断 / 设置页）。</summary>
    public string Describe() =>
        $"agents={Agents}/{Limit} workers={Workers}" + (WorkerLimit > 0 ? $"/{WorkerLimit}" : "") +
        $" bytes={ReservedBytes / (1024 * 1024)}/{ByteLimit / (1024 * 1024)}MiB" +
        (ByteRejects > 0 ? $" rejects={ByteRejects}" : "");

    /// <summary>尝试占用一个 primary 进程额度，并预占会话内存租约；任一不满足则失败且不改变计数。</summary>
    public bool TryAcquire(out Lease? lease, long reservedBytes = 0)
    {
        if (!TryReserveBytes(reservedBytes))
        {
            lease = null;
            return false;
        }
        lease = Acquire(ref _agents, Limit, worker: false, reservedBytes);
        if (lease is not null) return true;
        ReleaseBytes(reservedBytes);
        return false;
    }

    /// <summary>
    /// 尝试占用一个 worker 进程额度：同时受池级 maxWorkers（0 = 不限）与客户端级
    /// <see cref="WorkerLimit"/>（0 = 不限）约束，取两者较小的那个。
    /// Worker 是独立进程，客户端看不到它的实际堆：按 <see cref="Coax.Acp.SessionMemoryBudget.WorkerReservedBytes"/>
    /// 预占一份字节上限，额度不足时和 primary 一样拒绝起进程。
    /// </summary>
    public bool TryAcquireWorker(int poolLimit, out Lease? lease,
        long reservedBytes = Coax.Acp.SessionMemoryBudget.WorkerReservedBytes)
    {
        if (!TryReserveBytes(reservedBytes))
        {
            lease = null;
            return false;
        }
        var global = WorkerLimit;
        var cap = global <= 0 ? poolLimit : poolLimit <= 0 ? global : Math.Min(global, poolLimit);
        lease = Acquire(ref _workers, cap, worker: true, reservedBytes);
        if (lease is not null) return true;
        ReleaseBytes(reservedBytes);
        return false;
    }

    private bool TryReserveBytes(long bytes)
    {
        if (bytes <= 0) return true;
        while (true)
        {
            var current = Interlocked.Read(ref _reservedBytes);
            var limit = ByteLimit;
            if (limit > 0 && current + bytes > limit) return false;
            if (Interlocked.CompareExchange(ref _reservedBytes, current + bytes, current) == current)
                return true;
        }
    }

    private void ReleaseBytes(long bytes)
    {
        if (bytes > 0) Interlocked.Add(ref _reservedBytes, -bytes);
    }

    /// <summary>
    /// 租约按会话上报的实际用量调整预留：占用下降时把字节还给客户端额度，
    /// 上调时按可用空间截断，任何时刻 <see cref="ReservedBytes"/> 都不越过 <see cref="ByteLimit"/>。
    /// 返回本次实际授予的预留（截断时小于 target），调用方据此继续降级。
    /// </summary>
    private long Resize(Lease lease, long target)
    {
        lock (lease.Sync)
        {
            // Dispose 与上报可能并发：释放后的租约不再约束会话，也不再接受上调。
            if (Volatile.Read(ref lease.Owner) is null) return long.MaxValue;
            var current = lease.Reserved;
            if (current == target) return current;
            if (target > current)
            {
                var delta = target - current;
                if (!TryReserveBytes(delta))
                {
                    Interlocked.Increment(ref _byteRejects);
                    return current;
                }
                lease.Reserved = target;
                return target;
            }
            lease.Reserved = target;
            ReleaseBytes(current - target);
            return target;
        }
    }

    private Lease? Acquire(ref int counter, int cap, bool worker, long reservedBytes)
    {
        while (true)
        {
            var current = Volatile.Read(ref counter);
            if (cap > 0 && current >= cap) return null;
            if (Interlocked.CompareExchange(ref counter, current + 1, current) == current)
                return new Lease(this, worker, reservedBytes);
        }
    }

    private void Release(bool worker, long reservedBytes)
    {
        if (worker) Interlocked.Decrement(ref _workers);
        else Interlocked.Decrement(ref _agents);
        ReleaseBytes(reservedBytes);
    }

    /// <summary>一次额度占用；Dispose 幂等。</summary>
    public sealed class Lease : IDisposable
    {
        /// <summary>Resize 与 Dispose 的同步根：释放后不再接受字节上调。</summary>
        internal readonly object Sync = new();
        internal ProcessBudget? Owner;
        private readonly bool _worker;
        /// <summary>本租约当前预留的字节；<see cref="ReportBytes"/> 在客户端额度内调整它。</summary>
        internal long Reserved;

        internal Lease(ProcessBudget owner, bool worker, long reservedBytes)
        {
            Owner = owner;
            _worker = worker;
            Reserved = reservedBytes;
        }

        /// <summary>本次租约当前预占的内存字节（诊断）。</summary>
        public long ReservedBytes => Interlocked.Read(ref Reserved);

        /// <summary>
        /// 上报本会话的实际占用（字节）。租约的预留随用量调整：占用下降时让出客户端额度，
        /// 上调按可用空间截断（截断次数见 <see cref="ProcessBudget.ByteRejects"/>）。
        /// 上限截到 <see cref="Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes"/>，
        /// 「每会话上限 × 会话数」仍给出客户端硬上界。返回实际授予的预留值：
        /// 小于上报值时，调用方应把该会话继续降级（裁行 / 落盘）直到估算占用落回授予值。
        /// </summary>
        public long ReportBytes(long bytes)
        {
            var target = Math.Clamp(bytes, 0, Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes);
            var owner = Volatile.Read(ref Owner);
            // 已释放的租约不再约束会话（会话正在关闭）；返回 MaxValue 让调用方不要因此清空行。
            return owner is null ? long.MaxValue : owner.Resize(this, target);
        }

        public void Dispose()
        {
            ProcessBudget? owner;
            long reserved;
            lock (Sync)
            {
                owner = Interlocked.Exchange(ref Owner, null);
                reserved = Interlocked.Exchange(ref Reserved, 0);
            }
            owner?.Release(_worker, reserved);
        }
    }
}
