namespace Coax.Desktop.Services;

/// <summary>
/// U-05：进程级内存收口阈值与调度常量的单一来源。
/// <para>键与默认值全部取自原 <see cref="MemoryGuard"/> 静态字段，语义不变；环境变量在类型初始化时
/// 读取一次，测试可经可写属性覆盖并由 <see cref="ResetForTest"/> 集中复位。</para>
/// <para>与 <c>Coax.Acp.SessionMemoryBudget</c>（每会话行 / 字符 / 字节预算）分域，不合并。</para>
/// </summary>
public static class MemoryPolicy
{
    public const int TickMs = 250;
    public const long Mb = 1024 * 1024;

    /// <summary>非压缩 gen2 的分配压力线（MB/s）。</summary>
    public const double AllocRateTriggerMbPerSec = 8;

    /// <summary>回收后保留增长达到这个量才认为分配压力在堆积。</summary>
    public const long RetainedGrowthTriggerBytes = 8 * Mb;

    /// <summary>压缩回收至少要还回这个量才算有收益。</summary>
    public const long CompactGainBytes = 2 * Mb;

    /// <summary>非压缩收尾前的 UI 空闲门槛。</summary>
    public const int IdleStartMs = 250;

    /// <summary>压缩回收前的 UI 空闲门槛（重新检查，不沿用 worker 启动时的状态）。</summary>
    public const int IdleCompactMs = 1000;

    public static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(10);

    /// <summary>维护回收前的 UI 空闲门槛：回合尾焰期不追加 gen2。</summary>
    public const int IdleMaintenanceMs = 5000;

    /// <summary>多窗口净增长：1 s 一个点，5 s 一个窗口，连续两个窗口都超过线才判持续增长。</summary>
    public const int SlopePointMs = 1000;
    public const int SlopeRingSize = 12;
    public const double NetGrowthMbPerSec = 1.5;

    /// <summary>原生增长分流：托管提交涨幅占私有提交涨幅低于这个比例，判为原生增长。</summary>
    public const double NativeManagedShare = 0.25;

    private static readonly long DefaultGapCompactMb =
        Math.Clamp(ReadEnvInt("COAX_MEM_GAP_COMPACT_MB", 4), 1, 256);

    private static readonly long DefaultFragCompactMb =
        Math.Clamp(ReadEnvInt("COAX_MEM_FRAG_COMPACT_MB", 6), 1, 256);

    private static readonly long DefaultLohCompactMb =
        Math.Clamp(ReadEnvInt("COAX_MEM_LOH_COMPACT_MB", 12), 4, 256);

    private static readonly int DefaultCompactPauseBudgetMs =
        Math.Clamp(ReadEnvInt("COAX_MEM_COMPACT_PAUSE_BUDGET_MS", 150), 50, 1000);

    private static readonly long DefaultCommitCompactMb =
        Math.Clamp(ReadEnvInt("COAX_MEM_COMMIT_COMPACT_MB", 440), 128, 16384);

    private static readonly long DefaultBusyCompactMb =
        Math.Clamp(ReadEnvInt("COAX_MEM_BUSY_COMPACT_MB", 430), 64, 16384);

    private static readonly long DefaultCompactIntervalMs =
        Math.Clamp(ReadEnvInt("COAX_MEM_COMPACT_INTERVAL_MS", 30_000), 5_000, 600_000);

    // -1 表示未覆盖，读取时回落到环境变量 / 默认值；覆盖只用于测试。
    private static long _gapCompactMb = -1;
    private static long _fragCompactMb = -1;
    private static long _lohCompactMb = -1;
    private static int _compactPauseBudgetMs = -1;
    private static long _commitCompactMb = -1;
    private static long _busyCompactMb = -1;
    private static long _compactIntervalMs = -1;

    /// <summary>已提交但不在堆里的空段到这个量就允许压缩回收。</summary>
    public static long GapCompactMb
    {
        get { var v = Volatile.Read(ref _gapCompactMb); return v < 0 ? DefaultGapCompactMb : v; }
        internal set => Volatile.Write(ref _gapCompactMb, value);
    }

    /// <summary>堆内碎片到这个量就允许压缩回收。</summary>
    public static long FragCompactMb
    {
        get { var v = Volatile.Read(ref _fragCompactMb); return v < 0 ? DefaultFragCompactMb : v; }
        internal set => Volatile.Write(ref _fragCompactMb, value);
    }

    /// <summary>只有碎片到这个量才做 LOH 搬移；低于它用非压缩 gen2，减少搬移停顿。</summary>
    public static long LohCompactMb
    {
        get { var v = Volatile.Read(ref _lohCompactMb); return v < 0 ? DefaultLohCompactMb : v; }
        internal set => Volatile.Write(ref _lohCompactMb, value);
    }

    /// <summary>单次压缩停顿预算；超过后拉长下次压缩间隔。</summary>
    public static int CompactPauseBudgetMs
    {
        get { var v = Volatile.Read(ref _compactPauseBudgetMs); return v < 0 ? DefaultCompactPauseBudgetMs : v; }
        internal set => Volatile.Write(ref _compactPauseBudgetMs, value);
    }

    /// <summary>专用字节硬上限：超过后即使 gap/frag 未到线也允许压缩。</summary>
    public static long CommitCompactMb
    {
        get { var v = Volatile.Read(ref _commitCompactMb); return v < 0 ? DefaultCommitCompactMb : v; }
        internal set => Volatile.Write(ref _commitCompactMb, value);
    }

    /// <summary>回合 / 回放期间让路的压力上限：私有提交到这个量就允许打断回合做一次压缩。</summary>
    public static long BusyCompactMb
    {
        get { var v = Volatile.Read(ref _busyCompactMb); return v < 0 ? DefaultBusyCompactMb : v; }
        internal set => Volatile.Write(ref _busyCompactMb, value);
    }

    /// <summary>压缩回收的基础冷却间隔（毫秒），按 no-gain / 超预算停顿的档位翻倍。</summary>
    public static long CompactIntervalMs
    {
        get { var v = Volatile.Read(ref _compactIntervalMs); return v < 0 ? DefaultCompactIntervalMs : v; }
        internal set => Volatile.Write(ref _compactIntervalMs, value);
    }

    public static long GapCompactBytes => GapCompactMb * Mb;
    public static long FragCompactBytes => FragCompactMb * Mb;
    public static long LohCompactBytes => LohCompactMb * Mb;

    /// <summary>集中复位：阈值覆盖回到环境变量 / 默认值，并复位 <see cref="MemoryGuard"/> 的静态测试状态。</summary>
    public static void ResetForTest()
    {
        Volatile.Write(ref _gapCompactMb, -1);
        Volatile.Write(ref _fragCompactMb, -1);
        Volatile.Write(ref _lohCompactMb, -1);
        Volatile.Write(ref _compactPauseBudgetMs, -1);
        Volatile.Write(ref _commitCompactMb, -1);
        Volatile.Write(ref _busyCompactMb, -1);
        Volatile.Write(ref _compactIntervalMs, -1);
        MemoryGuard.ResetStateForTest();
    }

    private static int ReadEnvInt(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var value) ? value : fallback;
    }
}
