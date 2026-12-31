using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Coax.Desktop.Services;

/// <summary>
/// 进程级内存收口（2026-12-03 专用工作集口径，见 docs/design/done/2026-12-03-memory.md）。
///
/// <para>计量：每 250 ms 采一次 pwsp（<c>PROCESS_MEMORY_COUNTERS_EX2</c>）、private、WS、总缺页、
/// 系统可用内存、<c>committedGap</c>、<c>frag</c>、<c>allocDelta</c> / <c>allocRate</c> 与 GC 暂停。
/// 旧系统取不到 <c>PrivateWorkingSetSize</c> 时记 <c>pwsp=NA</c>，不把 <c>WorkingSet64</c>
/// 混进 pwsp 口径。</para>
///
/// <para>调度：UI 路径只调用 <see cref="RequestFinishCollect"/> 投递合并请求，立即返回；
/// 后台 worker 等 UI 空闲 250 ms 后做非压缩 gen2 + 终结器等待，再重新确认空闲 ≥1 s 才按
/// <c>committedGap</c> / <c>frag</c> 决定压缩。回合中的后台 gen2 由 <c>allocRate</c> 与
/// 保留增长触发；分配持续增长时用两个 5 s 窗口的净增长斜率复核，托管提交同步增长才回收，
/// 托管稳定而私有提交上涨记为原生增长并跳过 GC。回收后空段未下降按 2 的幂退避。</para>
///
/// <para>手动换页整段删除（2026-12-12 用户规则）：不再向系统归还工作集页；
/// 最小化只保留日志字段。工作集 / pwsp 退居观测口径，验收只认专用字节。</para>
/// </summary>
public static class MemoryGuard
{
    private const long Mb = MemoryPolicy.Mb;

    /// <summary>U-05：阈值与调度常量统一由 <see cref="MemoryPolicy"/> 提供（单一来源，可写覆盖只用于测试）。</summary>
    private static long GapCompactBytes => MemoryPolicy.GapCompactBytes;
    private static long FragCompactBytes => MemoryPolicy.FragCompactBytes;
    private static long LohCompactBytes => MemoryPolicy.LohCompactBytes;
    private static int CompactPauseBudgetMs => MemoryPolicy.CompactPauseBudgetMs;
    private static long CommitCompactMb => MemoryPolicy.CommitCompactMb;
    private static long BusyCompactPrivateMb => MemoryPolicy.BusyCompactMb;

    /// <summary>停顿超预算后的额外退避指数（与 no-gain 退避叠加，上限 2）。</summary>
    private static int _compactPauseBackoff;

    /// <summary>上一次回放大批量应用时的非阻塞 gen2 时间戳（5 s 节流）。</summary>
    private static long _lastReliefTicks = Environment.TickCount64;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(
        IntPtr process, ref PROCESS_MEMORY_COUNTERS_EX2 counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    /// <summary>x64 上 96 字节：cb + PageFaultCount + 11 个 UIntPtr。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
        public UIntPtr PrivateWorkingSetSize;
        public UIntPtr SharedCommitUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr VirtualQuery(
        IntPtr address, out MEMORY_BASIC_INFORMATION info, UIntPtr length);

    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    /// <summary>
    /// 小时日志用：≥16 MB 私有提交区段的「个数/合计/前四段…（最多 32 段）」摘要（MB）。
    /// 含托管 LOH（2026-12-16 实测：256 MB byte[] → 1/256），不能单独当原生归因。
    /// U-05：高成本诊断，仅 <see cref="DiagnosticsEnabled"/>（<c>COAX_MEM_DIAG=1</c>）开启时执行；
    /// 单次最多 20 万次 <c>VirtualQuery</c>，关闭时直接返回 <c>off</c>。
    /// </summary>
    public static string BigPrivateRegionsSummary()
    {
        if (!DiagnosticsEnabled) return "off";
        var sizes = LargePrivateRegionsMb();
        long total = 0;
        foreach (var size in sizes) total += size;
        // 每小时一条，最多列 32 段，防病态进程把日志撑长。
        var listed = sizes.Count > 32 ? sizes.GetRange(0, 32) : sizes;
        return sizes.Count == 0
            ? "0/0 -"
            : $"{sizes.Count}/{total} {string.Join(',', listed)}";
    }

    /// <summary>
    /// 诊断专用（U-05 复核：当前无生产调用点，仅保留给显式排查）；<see cref="StartTrace.Enabled"/> 开启时返回拆分读数。
    /// 把当前占用拆成托管提交、≥16 MB 私有提交区段与其余部分。
    /// 大区段包含托管 LOH（实测 256 MB <c>byte[]</c> 计为 1 段 / 256 MB），原生总量仍用 <c>priv − comm</c> 估计。
    /// </summary>
    public static string Attribution()
    {
        if (!StartTrace.Enabled) return "";
        long comm = 0, heap = 0, frag = 0;
        try
        {
            var info = GC.GetGCMemoryInfo();
            comm = info.TotalCommittedBytes / Mb;
            heap = info.HeapSizeBytes / Mb;
            frag = info.FragmentedBytes / Mb;
        }
        catch { }
        var sizes = LargePrivateRegionsMb();
        long total = 0;
        foreach (var size in sizes) total += size;
        var top = sizes.Count == 0 ? "-" : string.Join(",", sizes.Take(4));
        return $"mb={PrivateMb} comm={comm} heap={heap} frag={frag} " +
               $"big={sizes.Count}/{total} {top}";
    }

    private static List<long> LargePrivateRegionsMb()
    {
        var sizes = new List<long>();
        if (!DiagnosticsEnabled || !OperatingSystem.IsWindows()) return sizes;
        Interlocked.Increment(ref _bigRegionScans);
        try
        {
            var infoSize = (UIntPtr)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
            var address = IntPtr.Zero;
            for (var i = 0; i < 200_000; i++)
            {
                if (VirtualQuery(address, out var mbi, infoSize) == UIntPtr.Zero) break;
                var size = (long)mbi.RegionSize;
                if (size <= 0) break;
                if (mbi.State == MemCommit && mbi.Type == MemPrivate && size >= 16 * Mb)
                    sizes.Add(size / Mb);
                var next = (long)mbi.BaseAddress + size;
                if (next <= (long)address) break;
                address = (IntPtr)next;
            }
        }
        catch { }
        sizes.Sort((a, b) => b.CompareTo(a));
        return sizes;
    }

    internal readonly record struct Snapshot(
        long PrivateMb,
        long WsMb,
        long PwspMb,
        long CommittedBytes,
        long HeapBytes,
        long FragBytes,
        long GapBytes,
        long AllocBytes,
        long Faults,
        long AvailMb,
        long PrivatePeakMb = 0,
        long WsPeakMb = 0,
        int Threads = 0,
        int Handles = 0,
        double CpuSeconds = 0,
        int Gc0 = 0,
        int Gc1 = 0,
        int Gc2 = 0,
        long IntervalPrivPeakMb = 0,
        long LiveBytes = 0,
        double GcPauseMs = 0,
        long CompactCount = 0,
        long CompactGainMb = 0,
        long CompactPauseMs = 0,
        long CompactAgeSec = 0,
        long Layouts = 0);

    private static int _started;
    private static int _collecting;

    private static readonly object WorkerGate = new();
    private static Thread? _workerThread;
    private static CancellationTokenSource? _workerCts;
    private static long _workerTicks;

    private static readonly bool DiagnosticsDefaultEnabled =
        string.Equals(Environment.GetEnvironmentVariable("COAX_MEM_DIAG"), "1", StringComparison.Ordinal);

    /// <summary>
    /// U-05：高成本诊断开关（环境变量 <c>COAX_MEM_DIAG=1</c>，默认关闭）。
    /// 关闭时 <see cref="BigPrivateRegionsSummary"/> / <see cref="Attribution"/> 不执行逐区域 VirtualQuery。
    /// </summary>
    public static bool DiagnosticsEnabled { get; internal set; } = DiagnosticsDefaultEnabled;

    private static long _bigRegionScans;

    private static long _pendingGen;
    private static long _handledGen;

    /// <summary>会话级收尾待办：会话键 → 代次；取消 / 失败只清本会话的条目。</summary>
    private static readonly object PendingLock = new();
    private static readonly object SlopeLock = new();
    private static readonly Dictionary<string, long> PendingSessions = new(StringComparer.Ordinal);
    private static long _sessionGen;

    /// <summary>C-23：等待收尾完成的通知（代次 → TCS）；完成分支一次性兑现。</summary>
    private static readonly object FinishWaitersLock = new();
    private static readonly List<(long Gen, TaskCompletionSource<long> Tcs)> FinishWaiters = [];

    private static long _lastInputTicks;
    private static long _lastLayoutTicks;
    private static long _layoutCount;
    private static long _lastFinishTicks;
    private static long _lastMaintenanceTicks;
    private static long _lastCompactTicks;
    private static int _compactNoGain;
    private static int _maintenanceNoGain;

    /// <summary>
    /// 专用提交底座（MB）：压缩后 5 s 仍保留的水平。提交超线触发改为「底座 + 余量」，
    /// 压完立刻回弹的压缩不再被当成收益、也不会按固定硬上限每 30–45 s 重复整堆 gen2。
    /// </summary>
    private static long _commitBaseMb;
    private static int _commitEvalPending;
    private static long _commitEvalAt;
    private static long _commitEvalPreMb;

    /// <summary>提交触发相对底座留出的余量：小于它说明专用提交没有真的增长。</summary>
    private const long CommitBaseSlackMb = 10;

    /// <summary>压缩后 5 s 仍保留的专用提交降幅达到这个量才算真实收益。</summary>
    private const long CommitKeptGainMb = 4;

    private static readonly long[] _slopeTicks = new long[MemoryPolicy.SlopeRingSize];
    private static readonly long[] _slopePrivate = new long[MemoryPolicy.SlopeRingSize];
    private static readonly long[] _slopeCommitted = new long[MemoryPolicy.SlopeRingSize];
    private static int _slopeIndex;
    private static int _slopeCount;
    private static long _lastSlopeTicks;
    private static long _lastNativeLogTicks;

    private static long _maintGapBefore;
    private static long _maintEvalAt;
    private static int _maintEvalPending;
    private static int _compactWanted;

    private static long _heapAfterCollect;
    private static long _lastAllocBytes;
    private static long _lastSampleTicks;
    private static long _allocRateX100;
    private static long _retainedBytes;

    /// <summary>最小化状态，只进日志；不再触发任何换页动作。</summary>
    private static int _windowMinimized;

    private static long _pwspMb = -1;
    private static long _privateMb;
    private static long _workingSetMb;
    private static volatile bool _sampledOnce;
    /// <summary>EX2 缓存刷新版本号：仅在 <see cref="RefreshProcessCounters"/> 读取成功时递增，供测试核对读数来源。</summary>
    private static long _sampleVersion;
    private static long _faults;
    private static long _availMb;
    /// <summary>进程启动以来的专用提交 / 工作集峰值（EX2 的 PeakPagefileUsage / PeakWorkingSetSize）。</summary>
    private static long _privatePeakMb;
    private static long _wsPeakMb;
    /// <summary>两条小时记录之间的专用提交最大值；<see cref="TakeIntervalPrivateMaxMb"/> 读取即清零。</summary>
    private static long _privIntervalMaxMb;
    private static long _compactCount;
    private static long _lastCompactGainMb;
    private static long _lastCompactPauseMs;
    private static long _lastCompactAtTicks;
    private static long _lastTickLogTicks;

    /// <summary>
    /// 忙时标记（当前活动会话的回合进行中，或回放中）。活动期默认不换页，阻塞压缩也让路；
    /// 后台会话的回合不在这个信号里。
    /// </summary>
    public static Func<bool>? Busy { get; set; }

    /// <summary>专用字节（MB）。未启动 worker 时先惰性采样一次，避免读到未初始化的 0。</summary>
    public static long PrivateMb
    {
        get
        {
            if (!_sampledOnce) Sample();
            return Volatile.Read(ref _privateMb);
        }
    }

    /// <summary>专用工作集（MB）；取不到时返回 -1，调用方按 <c>pwsp=NA</c> 处理。</summary>
    public static long PwspMb => Volatile.Read(ref _pwspMb);

    /// <summary>进程累计总缺页（硬 + 软），只作旁证。</summary>
    public static long PageFaultsTotal => Volatile.Read(ref _faults);

    /// <summary>系统可用物理内存（MB）。</summary>
    public static long AvailableMb => Volatile.Read(ref _availMb);

    /// <summary>工作集（MB）。未启动 worker 时先惰性采样一次，与专用字节同一次 EX2 调用。</summary>
    public static long WorkingSetMb
    {
        get
        {
            if (!_sampledOnce) Sample();
            return Volatile.Read(ref _workingSetMb);
        }
    }

    /// <summary>启动巡检：先采一次样，再由单个后台 worker 每 250 ms 计量与调度。重复启动幂等。</summary>
    public static void Start()
    {
        lock (WorkerGate)
        {
            if (_started == 1) return;
            _started = 1;
            var now = Environment.TickCount64;
            _lastInputTicks = now;
            _lastLayoutTicks = now;
            _lastSampleTicks = now;
            _lastTickLogTicks = now;
            try { _lastAllocBytes = GC.GetTotalAllocatedBytes(precise: false); }
            catch { _lastAllocBytes = 0; }
            try { _heapAfterCollect = GC.GetGCMemoryInfo().HeapSizeBytes; }
            catch { _heapAfterCollect = 0; }
            Sample();
            StartTrace.Mark($"memory.guard.start pwsp={(PwspMb < 0 ? "NA" : PwspMb.ToString())} " +
                            $"tick={MemoryPolicy.TickMs}ms");
            if (PwspMb < 0) StartTrace.Mark("memory.pwsp.na");
            var cts = new CancellationTokenSource();
            _workerCts = cts;
            var thread = new Thread(() => WorkerLoop(cts.Token))
            {
                IsBackground = true,
                Name = "coax-memory-guard",
                Priority = ThreadPriority.BelowNormal,
            };
            _workerThread = thread;
            thread.Start();
        }
    }

    /// <summary>U-05：停止后台 worker 并做 2 s 有界等待；重复调用幂等，停止后可再次 <see cref="Start"/>。</summary>
    public static void Stop()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        lock (WorkerGate)
        {
            if (_started == 0) return;
            _started = 0;
            cts = _workerCts;
            _workerCts = null;
            thread = _workerThread;
            _workerThread = null;
        }
        try { cts?.Cancel(); } catch { }
        var joined = thread is null || thread == Thread.CurrentThread;
        if (!joined)
        {
            try { joined = thread!.Join(2000); } catch { joined = false; }
        }
        // 线程未在预算内退出时不释放 CTS：退出中的 WaitOne 仍持有它。
        if (joined) { try { cts?.Dispose(); } catch { } }
    }

    /// <summary>最近一次键鼠输入；压缩要求一段安静窗口。</summary>
    public static void NoteActivity()
    {
        Volatile.Write(ref _lastInputTicks, Environment.TickCount64);
    }

    /// <summary>UI 布局收尾；用于判断「当前已空闲多久」。</summary>
    public static void NoteLayout()
    {
        Volatile.Write(ref _lastLayoutTicks, Environment.TickCount64);
        Interlocked.Increment(ref _layoutCount);
    }

    /// <summary>窗口最小化只记日志字段；不再触发换页。</summary>
    public static void SetWindowMinimized(bool minimized)
    {
        Volatile.Write(ref _windowMinimized, minimized ? 1 : 0);
    }

    /// <summary>外部触发（首帧后、切会话后）：投递一次合并收尾，不阻塞调用线程。</summary>
    public static void TrimIfHigh() => RequestFinishCollect();

    /// <summary>
    /// 图片解码完成后调用。计量由 250 ms worker 统一采集，这里不重复读计数器，
    /// 避免每张图都触发一次 psapi 调用。
    /// </summary>
    public static void Poll()
    {
    }

    /// <summary>
    /// 大批量应用更新（历史回放 / 积压排空）时每片调用：离容量线还远时什么都不做；
    /// 接近容量线时投递一次**非阻塞** gen2，只回收垃圾、不做压缩，因此不占 UI 线程。
    /// 没有这一跳时，一个 146 行的页会在 5 s 内把专用提交推高约 90 MB，直到下一次真正空闲
    /// 才由收尾回收（2026-12-16 影子 A/B：`privPeak` 515 MB）。5 s 节流避免每片都投递。
    /// </summary>
    public static void RelieveHeapPressure(bool replayCeiling = false)
    {
        var gate = CommitCompactMb - (replayCeiling ? 20 : 80);
        if (PrivateMb < gate) return;
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastReliefTicks) < 5_000) return;
        if (!TryEnterGate()) return;
        try
        {
            Volatile.Write(ref _lastReliefTicks, now);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            StartTrace.Mark($"memory.gc.relief mb={PrivateMb} ceiling={replayCeiling}");
        }
        finally
        {
            Volatile.Write(ref _collecting, 0);
        }
    }

    /// <summary>
    /// 显式收口：<c>force</c> 投递合并收尾；手动换页已删除（2026-12-12 用户规则）。
    /// 收尾在后台执行，调用线程立即返回。
    /// </summary>
    public static void Trim(bool force = false)
    {
        if (force) RequestFinishCollect();
    }

    /// <summary>投递一次合并收尾（回放完成、大释放、切会话）。</summary>
    public static void RequestFinishCollect()
    {
        Interlocked.Increment(ref _pendingGen);
    }

    /// <summary>
    /// C-23：投递一次合并收尾并等待 worker 完成这一代（返回收尾后刷新读出的专用字节 MB）。
    /// 超时抛出 <see cref="TimeoutException"/>，由调用方决定使用收尾前读数并记录。
    /// </summary>
    public static async Task<long> RequestFinishCollectAsync(int timeoutMs)
    {
        var gen = Interlocked.Increment(ref _pendingGen);
        var waiter = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (FinishWaitersLock) FinishWaiters.Add((gen, waiter));
        try
        {
            return await waiter.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs)))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            lock (FinishWaitersLock) FinishWaiters.RemoveAll(entry => ReferenceEquals(entry.Tcs, waiter));
            throw;
        }
    }

    private static void CompleteFinishWaiters(long handled, long privateMb)
    {
        List<TaskCompletionSource<long>>? ready = null;
        lock (FinishWaitersLock)
        {
            for (var i = FinishWaiters.Count - 1; i >= 0; i--)
            {
                if (FinishWaiters[i].Gen > handled) continue;
                (ready ??= []).Add(FinishWaiters[i].Tcs);
                FinishWaiters.RemoveAt(i);
            }
        }
        if (ready is null) return;
        foreach (var tcs in ready) tcs.TrySetResult(privateMb);
    }

    /// <summary>会话级收尾：请求带会话键，取消 / 失败只清本会话的待办。</summary>
    public static void RequestFinishCollect(string sessionKey)
    {
        if (string.IsNullOrEmpty(sessionKey))
        {
            RequestFinishCollect();
            return;
        }
        lock (PendingLock) PendingSessions[sessionKey] = ++_sessionGen;
    }

    /// <summary>取证：当前挂着收尾待办的会话数。</summary>
    public static int PendingSessionCount
    {
        get { lock (PendingLock) return PendingSessions.Count; }
    }

    /// <summary>取消某会话尚未处理的收尾请求（载入失败 / 取消时调用）。</summary>
    public static void CancelFinishCollect(string sessionKey)
    {
        if (string.IsNullOrEmpty(sessionKey)) return;
        lock (PendingLock) PendingSessions.Remove(sessionKey);
    }

    private static KeyValuePair<string, long>[] TakeSessionPending()
    {
        lock (PendingLock) return PendingSessions.ToArray();
    }

    private static void ClearSessionPending(KeyValuePair<string, long>[] snapshot)
    {
        lock (PendingLock)
        {
            foreach (var pair in snapshot)
            {
                if (PendingSessions.TryGetValue(pair.Key, out var gen) && gen == pair.Value)
                    PendingSessions.Remove(pair.Key);
            }
        }
    }

    private static void WorkerLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (token.WaitHandle.WaitOne(MemoryPolicy.TickMs)) break;
            Interlocked.Increment(ref _workerTicks);
            try { Sample(); } catch { /* 计量失败不影响收口 */ }
            try { MemoryLog.Tick(); } catch { }
            try { LogTick(); } catch { }
            try { ServicePending(); } catch { }
            try { MaybeCompactWhenIdle(); } catch { }
            try { MaybeMaintenanceCollect(); } catch { }
        }
    }

    private static bool IdleFor(int milliseconds) =>
        Environment.TickCount64 - Math.Max(
            Volatile.Read(ref _lastInputTicks), Volatile.Read(ref _lastLayoutTicks)) >= milliseconds;

    /// <summary>
    /// 压缩前的 UI 空闲门槛：平时等 1 s，避免压缩打断回合；专用字节越过硬上限时只等一帧的
    /// 250 ms，让压缩落进流式批次之间的空隙。2026-12-16 实测：批次内布局间隔 25–125 ms，
    /// 1 s 门槛把压缩一直推到回合结束（`priv` 489 → 505 MB 之后才压），峰值因此多出 ~15 MB。
    /// </summary>
    private static int CompactIdleGateMs(Snapshot snapshot) =>
        snapshot.PrivateMb >= CommitCompactMb ? MemoryPolicy.IdleStartMs : MemoryPolicy.IdleCompactMs;

    private static bool TryEnterGate() =>
        Interlocked.CompareExchange(ref _collecting, 1, 0) == 0;

    /// <param name="refreshCounters">
    /// GC / WaitHeapSettled 之后必须为 true：EX2 缓存只由 <see cref="Sample"/> 与
    /// <see cref="RefreshProcessCounters"/> 更新，不刷新就仍读回收前的专用字节 / 工作集。
    /// </param>
    private static Snapshot ReadSnapshot(bool refreshCounters = false) =>
        ReadSnapshotCore(refreshCounters, out _);

    /// <summary>同 <see cref="ReadSnapshot"/>，并回传本次 EX2 刷新是否成功（失败时读数为旧值）。</summary>
    private static Snapshot ReadSnapshotCore(bool refreshCounters, out bool refreshed)
    {
        refreshed = refreshCounters && RefreshProcessCounters();
        long committed = 0, heap = 0, frag = 0;
        try
        {
            var info = GC.GetGCMemoryInfo();
            committed = info.TotalCommittedBytes;
            heap = info.HeapSizeBytes;
            frag = info.FragmentedBytes;
        }
        catch { }
        long alloc = 0;
        try { alloc = GC.GetTotalAllocatedBytes(precise: false); } catch { }
        return new Snapshot(
            PrivateMb, WorkingSetMb, Volatile.Read(ref _pwspMb),
            committed, heap, frag, Math.Max(0, committed - heap),
            alloc, Volatile.Read(ref _faults), Volatile.Read(ref _availMb),
            Volatile.Read(ref _privatePeakMb), Volatile.Read(ref _wsPeakMb));
    }

    /// <summary>取证：每小时内存记录（<see cref="MemoryLog"/>）读一次当前读数。</summary>
    internal static Snapshot ReadSnapshotForLog()
    {
        var snapshot = ReadSnapshot();
        var threads = 0;
        var handles = 0;
        double cpuSeconds = 0;
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            threads = process.Threads.Count;
            handles = process.HandleCount;
            cpuSeconds = process.TotalProcessorTime.TotalSeconds;
        }
        catch { /* 进程查询失败不影响记录 */ }
        return snapshot with
        {
            Threads = threads,
            Handles = handles,
            CpuSeconds = cpuSeconds,
            Gc0 = GC.CollectionCount(0),
            Gc1 = GC.CollectionCount(1),
            Gc2 = GC.CollectionCount(2),
            IntervalPrivPeakMb = TakeIntervalPrivateMaxMb(),
            LiveBytes = ReadLiveBytes(),
            GcPauseMs = ReadGcPauseMs(),
            CompactCount = Volatile.Read(ref _compactCount),
            CompactGainMb = Volatile.Read(ref _lastCompactGainMb),
            CompactPauseMs = Volatile.Read(ref _lastCompactPauseMs),
            CompactAgeSec = _lastCompactAtTicks == 0
                ? -1
                : Math.Max(0, (Environment.TickCount64 - _lastCompactAtTicks) / 1000),
            Layouts = Interlocked.Read(ref _layoutCount),
        };
    }

    /// <summary>进程启动以来专用提交的区间峰值；读取即清零（每小时日志用）。</summary>
    internal static long TakeIntervalPrivateMaxMb() => Interlocked.Exchange(ref _privIntervalMaxMb, 0);

    private static long ReadLiveBytes()
    {
        try { return GC.GetTotalMemory(false); } catch { return 0; }
    }

    private static double ReadGcPauseMs()
    {
        try { return GC.GetTotalPauseDuration().TotalMilliseconds; } catch { return 0; }
    }

    /// <summary>
    /// 只刷新 EX2 缓存读数（专用字节 / 工作集 / 专用工作集 / 缺页）。返回 EX2 是否读取成功；
    /// 仅在成功时递增采样版本号，失败时读数保持旧值、版本号不动。
    /// GC / WaitHeapSettled 之后必须显式调用一次，否则 <see cref="ReadSnapshot"/> 仍返回回收前的缓存值。
    /// </summary>
    private static bool RefreshProcessCounters()
    {
        if (!OperatingSystem.IsWindows()) return RefreshProcessCountersUnix();
        var counters = new PROCESS_MEMORY_COUNTERS_EX2
        {
            cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>(),
        };
        var ok = GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.cb);
        if (ok && counters.PrivateWorkingSetSize != UIntPtr.Zero)
        {
            Volatile.Write(ref _pwspMb, (long)counters.PrivateWorkingSetSize / Mb);
        }
        else
        {
            Volatile.Write(ref _pwspMb, -1);
        }
        if (ok)
        {
            var privateMb = (long)counters.PrivateUsage / Mb;
            Volatile.Write(ref _faults, counters.PageFaultCount);
            Volatile.Write(ref _privateMb, privateMb);
            Volatile.Write(ref _workingSetMb, (long)counters.WorkingSetSize / Mb);
            Volatile.Write(ref _privatePeakMb, (long)counters.PeakPagefileUsage / Mb);
            Volatile.Write(ref _wsPeakMb, (long)counters.PeakWorkingSetSize / Mb);
            if (privateMb > Volatile.Read(ref _privIntervalMaxMb))
                Volatile.Write(ref _privIntervalMaxMb, privateMb);
            _sampledOnce = true;
            Interlocked.Increment(ref _sampleVersion);
        }
        return ok;
    }

    /// <summary>
    /// 非 Windows 平台的进程计数（Linux / macOS）：使用 BCL 的 Process 读数，
    /// 专用字节 / 工作集 / 峰值走同一快照字段，避免调用 Win32 入口导致启动崩溃。
    /// </summary>
    private static bool RefreshProcessCountersUnix()
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            proc.Refresh();
            var privateMb = proc.PrivateMemorySize64 / Mb;
            Volatile.Write(ref _privateMb, privateMb);
            Volatile.Write(ref _workingSetMb, proc.WorkingSet64 / Mb);
            Volatile.Write(ref _wsPeakMb, proc.PeakWorkingSet64 / Mb);
            Volatile.Write(ref _privatePeakMb, privateMb);
            Volatile.Write(ref _pwspMb, -1);
            Volatile.Write(ref _faults, 0);
            if (privateMb > Volatile.Read(ref _privIntervalMaxMb))
                Volatile.Write(ref _privIntervalMaxMb, privateMb);
            _sampledOnce = true;
            Interlocked.Increment(ref _sampleVersion);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void Sample()
    {
        var now = Environment.TickCount64;
        RefreshProcessCounters();

        if (OperatingSystem.IsWindows())
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem))
                Volatile.Write(ref _availMb, (long)(mem.ullAvailPhys / Mb));
        }
        else
        {
            try
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (!line.StartsWith("MemAvailable:", StringComparison.Ordinal)) continue;
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && long.TryParse(parts[1], out var kb))
                        Volatile.Write(ref _availMb, kb / 1024);
                    break;
                }
            }
            catch { }
        }

        try
        {
            var alloc = GC.GetTotalAllocatedBytes(precise: false);
            var dt = now - Interlocked.Exchange(ref _lastSampleTicks, now);
            var previous = Interlocked.Exchange(ref _lastAllocBytes, alloc);
            if (dt > 0 && previous > 0 && alloc >= previous)
            {
                var rate = (alloc - previous) / (dt / 1000.0) / Mb;
                Volatile.Write(ref _allocRateX100, (long)(rate * 100));
            }
            var heap = GC.GetGCMemoryInfo().HeapSizeBytes;
            var after = Volatile.Read(ref _heapAfterCollect);
            Volatile.Write(ref _retainedBytes, after > 0 ? Math.Max(0, heap - after) : 0);
        }
        catch { }

        lock (SlopeLock)
        {
            if (now - Volatile.Read(ref _lastSlopeTicks) >= MemoryPolicy.SlopePointMs)
            {
                Volatile.Write(ref _lastSlopeTicks, now);
                var i = Volatile.Read(ref _slopeIndex);
                _slopeTicks[i] = now;
                _slopePrivate[i] = Volatile.Read(ref _privateMb);
                try { _slopeCommitted[i] = GC.GetGCMemoryInfo().TotalCommittedBytes / Mb; }
                catch { _slopeCommitted[i] = 0; }
                Volatile.Write(ref _slopeIndex, (i + 1) % MemoryPolicy.SlopeRingSize);
                if (Volatile.Read(ref _slopeCount) < MemoryPolicy.SlopeRingSize)
                    Volatile.Write(ref _slopeCount, Volatile.Read(ref _slopeCount) + 1);
            }
        }

        if (Volatile.Read(ref _maintEvalPending) == 1 && now >= _maintEvalAt)
        {
            var gap = ReadGapBytes();
            var gain = _maintGapBefore - gap;
            if (gain < 2 * Mb) _maintenanceNoGain = Math.Min(3, _maintenanceNoGain + 1);
            else _maintenanceNoGain = 0;
            Volatile.Write(ref _maintEvalPending, 0);
            StartTrace.Mark($"memory.gc.maint.eval gapGain={gain / Mb} noGain={_maintenanceNoGain}");
        }

        // 压缩收益要等回弹后才能判定：压缩结束 5 s 仍低于压缩前 ≥4 MB 才算压住了；
        // 立刻回弹的压缩只记录底座，不把瞬时降幅当作下次压缩的依据。
        if (Volatile.Read(ref _commitEvalPending) == 1 && now >= _commitEvalAt)
        {
            var currentMb = Volatile.Read(ref _privateMb);
            var keptMb = _commitEvalPreMb - currentMb;
            if (keptMb >= CommitKeptGainMb)
            {
                Volatile.Write(ref _commitBaseMb, currentMb);
            }
            else
            {
                var previous = Volatile.Read(ref _commitBaseMb);
                Volatile.Write(ref _commitBaseMb, Math.Max(previous, _commitEvalPreMb));
            }
            Volatile.Write(ref _commitEvalPending, 0);
            StartTrace.Mark(
                $"memory.commit.base base={Volatile.Read(ref _commitBaseMb)} kept={keptMb} " +
                $"from={_commitEvalPreMb} now={currentMb}");
        }
    }

    private static string GcStat()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            var gens = info.GenerationInfo;
            var g2f = gens.Length > 2 ? gens[2].FragmentationAfterBytes / Mb : 0;
            var lohSize = gens.Length > 3 ? gens[3].SizeAfterBytes / Mb : 0;
            var lohF = gens.Length > 3 ? gens[3].FragmentationAfterBytes / Mb : 0;
            return $"{info.TotalCommittedBytes / Mb}/{info.HeapSizeBytes / Mb}/{info.FragmentedBytes / Mb} " +
                   $"g2f={g2f} loh={lohSize}/{lohF}";
        }
        catch
        {
            return "?";
        }
    }

    private static void LogTick()
    {
        if (!StartTrace.Enabled) return;
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastTickLogTicks) < 1000) return;
        Volatile.Write(ref _lastTickLogTicks, now);
        var pwsp = PwspMb;
        var rate = Volatile.Read(ref _allocRateX100) / 100.0;
        var split = UiAllocStats.Read();
        StartTrace.Mark(
            $"memory.tick pwsp={(pwsp < 0 ? "NA" : pwsp.ToString())} ws={WorkingSetMb} mb={PrivateMb} " +
            $"comm={CommittedMb()} " +
            $"gap={Math.Max(0, ReadGapBytes() / Mb)} frag={ReadFragBytes() / Mb} " +
            $"alloc={ReadAllocMb()} rate={rate:0.0} ret={Volatile.Read(ref _retainedBytes) / Mb} " +
            $"avail={AvailableMb} faults={PageFaultsTotal} gc={GcStat()} " +
            $"gcms={SafePauseMs()} busy={(Busy?.Invoke() == true ? 1 : 0)} " +
            $"min={(Volatile.Read(ref _windowMinimized) == 1 ? 1 : 0)} " +
            $"idle={Environment.TickCount64 - Math.Max(Volatile.Read(ref _lastInputTicks), Volatile.Read(ref _lastLayoutTicks))} " +
            $"md={split.MarkdownBytes / Mb} mdN={split.MarkdownCount} measure={split.MeasureBytes / Mb} " +
            $"render={split.RenderBytes / Mb} realize={split.RealizeBytes / Mb} realizeN={split.RealizeCount}");
    }

    /// <summary>GC 已提交总量（MB），与 <c>mb=</c> 同一观察口径。</summary>
    private static long CommittedMb()
    {
        try { return GC.GetGCMemoryInfo().TotalCommittedBytes / Mb; }
        catch { return 0; }
    }

    private static long ReadGapBytes()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            return Math.Max(0, info.TotalCommittedBytes - info.HeapSizeBytes);
        }
        catch { return 0; }
    }

    private static long ReadFragBytes()
    {
        try { return GC.GetGCMemoryInfo().FragmentedBytes; }
        catch { return 0; }
    }

    private static long ReadAllocMb()
    {
        try { return GC.GetTotalAllocatedBytes(precise: false) / Mb; }
        catch { return 0; }
    }

    private static double SafePauseMs()
    {
        try { return GC.GetTotalPauseDuration().TotalMilliseconds; }
        catch { return 0; }
    }

    /// <summary>后台 GC 未完成时 HeapSizeBytes 会继续下降；连续稳定采样或到预算再读。</summary>
    private static void WaitHeapSettled(int budgetMs)
    {
        try
        {
            var started = Environment.TickCount64;
            var last = GC.GetGCMemoryInfo().HeapSizeBytes;
            var stable = 0;
            while (Environment.TickCount64 - started < budgetMs)
            {
                Thread.Sleep(5);
                var now = GC.GetGCMemoryInfo().HeapSizeBytes;
                if (now < last)
                {
                    stable = 0;
                    last = now;
                    continue;
                }
                // 首轮就相等不算稳定：连续 3 次不降才认为后台回收已落地。
                if (++stable >= 3) return;
                last = now;
            }
        }
        catch { }
    }

    /// <summary>合并收尾：非压缩 gen2 + 终结器；压缩前重新确认空闲 ≥1 s。</summary>
    private static void ServicePending()
    {
        var sessionPending = TakeSessionPending();
        var gen = Volatile.Read(ref _pendingGen);
        if (gen == Volatile.Read(ref _handledGen) && sessionPending.Length == 0) return;
        if (!IdleFor(MemoryPolicy.IdleStartMs)) return;
        // 收尾请求可能连续投两次（FinishReplay 前后各一次）：1 s 内合并，避免连着做两次整堆回收。
        if (Environment.TickCount64 - Volatile.Read(ref _lastFinishTicks) < 1000) return;
        if (!TryEnterGate()) return;
        try
        {
            // 抢闸之后重新确认：排队期间可能又来了输入 / 布局。
            if (!IdleFor(MemoryPolicy.IdleStartMs)) return;
            var handled = Volatile.Read(ref _pendingGen);
            var before = ReadSnapshot();
            var pauseBefore = SafePauseMs();
            var gc2Before = GC.CollectionCount(2);
            var clock = Stopwatch.StartNew();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            var bgMs = clock.ElapsedMilliseconds;
            GC.WaitForPendingFinalizers();
            // 非阻塞回收可能还在后台：等堆停止收缩再读，否则 after 仍是回收前读数。
            WaitHeapSettled(120);
            var after = ReadSnapshot(refreshCounters: true);
            Volatile.Write(ref _heapAfterCollect, after.HeapBytes);
            Volatile.Write(ref _lastFinishTicks, Environment.TickCount64);
            StartTrace.Mark(
                $"memory.gc.finish claim={before.PrivateMb}->{after.PrivateMb} " +
                $"gap={before.GapBytes / Mb}->{after.GapBytes / Mb} " +
                $"frag={before.FragBytes / Mb}->{after.FragBytes / Mb} " +
                $"heap={before.HeapBytes / Mb}->{after.HeapBytes / Mb} ms={clock.ElapsedMilliseconds} bg={bgMs} " +
                $"pause={SafePauseMs() - pauseBefore:0} gcc2={GC.CollectionCount(2) - gc2Before} " +
                $"sessions={(sessionPending.Length == 0 ? "-" : string.Join(',', sessionPending.Select(p => p.Key)))}");
            Volatile.Write(ref _handledGen, handled);
            ClearSessionPending(sessionPending);
            CompleteFinishWaiters(handled, after.PrivateMb);

            var overThreshold = OverCompactThreshold(after);
            if (!overThreshold)
            {
                Volatile.Write(ref _compactWanted, 0);
                return;
            }
            MarkCompactWanted();
            // 收尾这一刻 UI 还忙、或压缩仍在冷却期：先记下，等真正空闲再执行。
            if (!IdleFor(MemoryPolicy.IdleCompactMs)) return;
            // 回合 / 回放进行中不做阻塞压缩：agent 思考空档也满足 IdleFor，但用户正在看流。
            // 待办保留在 _compactWanted，回合结束后由 MaybeCompactWhenIdle 补做；
            // 私有提交超过 BusyCompactPrivateMb 时仍兜底一次，避免长回合里永不压缩。
            if (Busy?.Invoke() == true && DeferringCompaction()) return;
            if (!CompactDue(after)) return;
            Compact(after);
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"memory.gc.finish.fail {ex.GetType().Name} {ex.Message} sessions={sessionPending.Length}");
        }
        finally
        {
            Volatile.Write(ref _collecting, 0);
        }
    }

    /// <summary>
    /// 回合中 / 回放中的分配压力：allocRate + 保留增长，或多窗口净增长且托管提交同步上涨时，
    /// 做一次非压缩 gen2。私有提交上涨而托管提交稳定时记为原生增长，不反复回收。
    /// </summary>
    private static void MaybeMaintenanceCollect()
    {
        var rate = Volatile.Read(ref _allocRateX100) / 100.0;
        var retained = Volatile.Read(ref _retainedBytes);
        var allocPressure = rate >= MemoryPolicy.AllocRateTriggerMbPerSec &&
                           retained >= MemoryPolicy.RetainedGrowthTriggerBytes;
        var sustained = TryNetGrowth(out var managedShare, out var privateGain, out var committedGain);
        if (!allocPressure)
        {
            if (!sustained) return;
            if (managedShare < MemoryPolicy.NativeManagedShare)
            {
                LogNativeGrowth(privateGain, committedGain, rate);
                return;
            }
        }
        var now = Environment.TickCount64;
        // 尾焰期不回收：必须真正空闲 ≥5 s，避免回合结束时连做 gen2。
        if (!IdleFor(MemoryPolicy.IdleMaintenanceMs)) return;
        // 收尾刚做过整堆回收时不追一次维护回收（禁止连续 gen2）。
        if (now - Volatile.Read(ref _lastFinishTicks) < MemoryPolicy.IdleMaintenanceMs) return;
        var interval = MemoryPolicy.MaintenanceInterval.TotalMilliseconds * (1 << Math.Min(3, _maintenanceNoGain));
        if (now - Volatile.Read(ref _lastMaintenanceTicks) < interval) return;
        if (!TryEnterGate()) return;
        try
        {
            var before = ReadSnapshot();
            var pauseBefore = SafePauseMs();
            var clock = Stopwatch.StartNew();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            WaitHeapSettled(120);
            var after = ReadSnapshot(refreshCounters: true);
            Volatile.Write(ref _heapAfterCollect, after.HeapBytes);
            Volatile.Write(ref _lastMaintenanceTicks, now);
            if (CompactDue(after)) MarkCompactWanted();
            // 非压缩回收后空段是否下降要等后台回收落地：留到 1 s 后的 Sample 里判定。
            _maintGapBefore = before.GapBytes;
            _maintEvalAt = now + 1000;
            Volatile.Write(ref _maintEvalPending, 1);
            StartTrace.Mark(
                $"memory.gc.maint claim={before.PrivateMb}->{after.PrivateMb} " +
                $"gap={before.GapBytes / Mb}->{after.GapBytes / Mb} " +
                $"heap={before.HeapBytes / Mb}->{after.HeapBytes / Mb} " +
                $"ret={retained / Mb} rate={rate:0.0} share={managedShare:0.00} " +
                $"ms={clock.ElapsedMilliseconds} pause={SafePauseMs() - pauseBefore:0} " +
                $"noGain={_maintenanceNoGain}");
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"memory.gc.maint.fail {ex.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref _collecting, 0);
        }
    }

    /// <summary>两个连续 5 s 窗口的私有提交净增长；同时给出托管提交涨幅占比。</summary>
    private static bool TryNetGrowth(out double managedShare, out long privateGain, out long committedGain)
    {
        managedShare = 0;
        privateGain = 0;
        committedGain = 0;
        lock (SlopeLock)
        {
            if (Volatile.Read(ref _slopeCount) < MemoryPolicy.SlopeRingSize) return false;
            var index = Volatile.Read(ref _slopeIndex);
            var last = (index - 1 + MemoryPolicy.SlopeRingSize) % MemoryPolicy.SlopeRingSize;
            var mid = (index - 6 + MemoryPolicy.SlopeRingSize) % MemoryPolicy.SlopeRingSize;
            var first = (index - 11 + MemoryPolicy.SlopeRingSize) % MemoryPolicy.SlopeRingSize;
            var recentSec = (_slopeTicks[last] - _slopeTicks[mid]) / 1000.0;
            var prevSec = (_slopeTicks[mid] - _slopeTicks[first]) / 1000.0;
            if (recentSec <= 0 || prevSec <= 0) return false;
            var recent = (_slopePrivate[last] - _slopePrivate[mid]) / recentSec;
            var prev = (_slopePrivate[mid] - _slopePrivate[first]) / prevSec;
            privateGain = _slopePrivate[last] - _slopePrivate[first];
            committedGain = _slopeCommitted[last] - _slopeCommitted[first];
            managedShare = privateGain > 0 ? (double)committedGain / privateGain : 0;
            return recent >= MemoryPolicy.NetGrowthMbPerSec && prev >= MemoryPolicy.NetGrowthMbPerSec * 0.5;
        }
    }

    private static void LogNativeGrowth(long privateGain, long committedGain, double rate)
    {
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastNativeLogTicks) < 30_000) return;
        Volatile.Write(ref _lastNativeLogTicks, now);
        StartTrace.Mark(
            $"memory.native.growth private=+{privateGain} committed=+{committedGain} " +
            $"mb={PrivateMb} ws={WorkingSetMb} pwsp={(PwspMb < 0 ? "NA" : PwspMb.ToString())} rate={rate:0.0}");
    }

    /// <summary>收尾时 UI 还忙、没来得及压缩的空段 / 碎片：等真正空闲 ≥1 s 再补一次。</summary>
    private static void MaybeCompactWhenIdle()
    {
        // Commit overage is its own trigger: idle sessions can hold >440 MB with gap/frag clear
        // and no turn-finish event to set the pending flag.
        if (Volatile.Read(ref _compactWanted) == 0 && PrivateMb >= CommitTriggerMb())
            MarkCompactWanted();
        if (Volatile.Read(ref _compactWanted) == 0) return;
        var snapshot = ReadSnapshot();
        // 与 ServicePending / CompactDue 同一超线口径：commit 超线也保留待办。
        var overThreshold = OverCompactThreshold(snapshot);
        if (!overThreshold)
        {
            Volatile.Write(ref _compactWanted, 0);
            return;
        }
        // 冷却期内保留标记：等退避到点再压，压缩前不换页。
        if (!CompactDue(snapshot)) return;
        if (!IdleFor(CompactIdleGateMs(snapshot))) return;
        // 回合 / 回放进行中不阻塞 UI 线程：标记留到回合结束后再处理；
        // 私有提交超过 BusyCompactPrivateMb 后照常补做。
        if (Busy?.Invoke() == true && DeferringCompaction()) return;
        if (!TryEnterGate()) return;
        try
        {
            if (!IdleFor(CompactIdleGateMs(snapshot))) return;
            var current = ReadSnapshot();
            if (!CompactDue(current))
            {
                Volatile.Write(ref _compactWanted, 0);
                return;
            }
            Volatile.Write(ref _compactWanted, 0);
            Compact(current);
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"memory.gc.compact.fail {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _collecting, 0);
        }
    }

    /// <summary>压缩回收的唯一超线口径：空段 / 碎片 / 专用字节任一超线即可，三条路径共用。</summary>
    private static bool OverCompactThreshold(Snapshot snapshot) =>
        snapshot.GapBytes >= GapCompactBytes ||
        snapshot.FragBytes >= FragCompactBytes ||
        snapshot.PrivateMb >= CommitTriggerMb();

    /// <summary>
    /// 专用提交触发线：硬上限与「压缩后底座 + 余量」取大。
    /// 空闲态专用提交稳定在硬上限之上时，整堆 gen2 压不下去、几秒内又回弹；
    /// 没有这个余量，每次压缩都会因瞬时降幅被记为有收益，间隔退回 30 s 后无限重复。
    /// </summary>
    private static long CommitTriggerMb()
    {
        var baseline = Volatile.Read(ref _commitBaseMb);
        return baseline > 0
            ? Math.Max(CommitCompactMb, baseline + CommitBaseSlackMb)
            : CommitCompactMb;
    }

    private static bool CompactDue(Snapshot snapshot)
    {
        if (!OverCompactThreshold(snapshot)) return false;
        var interval = CompactIntervalMs(_compactNoGain, _compactPauseBackoff);
        return Environment.TickCount64 - Volatile.Read(ref _lastCompactTicks) >= interval;
    }

    /// <summary>压缩冷却间隔：基础 30 s，按 no-gain / 超预算停顿的档位翻倍。</summary>
    private static long CompactIntervalMs(int noGain, int pauseBackoff) =>
        (long)(MemoryPolicy.CompactIntervalMs *
               (1 << Math.Min(6, Math.Min(4, noGain) + Math.Min(2, pauseBackoff))));

    /// <summary>
    /// 单测：执行一次与 <see cref="ServicePending"/> 相同的收尾 GC，返回回收前读数、GC 后刷新读数、
    /// 两侧采样版本号，以及本次 EX2 刷新是否成功。版本号递增即证明 after 来自 GC 后的新采样。
    /// </summary>
    internal static (Snapshot Before, Snapshot After, long BeforeVersion, long AfterVersion, bool Refreshed)
        CollectOnceForTest(int waitBudgetMs = 120)
    {
        // 与 ServicePending 同一闸门；单测独占集合，等闸门而不是静默跳过。
        var deadline = Environment.TickCount64 + 10_000;
        while (!TryEnterGate())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("memory guard gate busy");
            Thread.Sleep(1);
        }
        try
        {
            var before = ReadSnapshot();
            var beforeVersion = Volatile.Read(ref _sampleVersion);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            GC.WaitForPendingFinalizers();
            WaitHeapSettled(waitBudgetMs);
            var after = ReadSnapshotCore(refreshCounters: true, out var refreshed);
            var afterVersion = Volatile.Read(ref _sampleVersion);
            return (before, after, beforeVersion, afterVersion, refreshed);
        }
        finally
        {
            Volatile.Write(ref _collecting, 0);
        }
    }

    /// <summary>单测：验证 commit 超线可独立触发压缩（gap=frag=0）与冷却期行为。</summary>
    internal static bool CompactDueForTest(long privateMb, long gapMb, long fragMb) =>
        CompactDue(new Snapshot(privateMb, 0, -1, 0, 0, fragMb * Mb, gapMb * Mb, 0, 0, 0));

    internal static void ResetCompactCooldownForTest() =>
        Volatile.Write(ref _lastCompactTicks, 0);

    internal static void MarkCompactCooldownForTest() =>
        Volatile.Write(ref _lastCompactTicks, Environment.TickCount64);

    /// <summary>单测：忽略空闲门槛执行一次收尾，验证完成回调（不启动后台 worker）。</summary>
    internal static void ServicePendingForTest()
    {
        Volatile.Write(ref _lastInputTicks, 0);
        Volatile.Write(ref _lastLayoutTicks, 0);
        Volatile.Write(ref _lastFinishTicks, 0);
        ServicePending();
    }

    internal static long CommitCompactMbForTest => CommitCompactMb;

    /// <summary>单测：提交触发线（MB），已含压缩后底座的余量。</summary>
    internal static long CommitTriggerMbForTest => CommitTriggerMb();

    /// <summary>单测：设置压缩后底座（模拟一次压缩留下的专用提交水平）。</summary>
    internal static void SetCommitBaseMbForTest(long mb) => Volatile.Write(ref _commitBaseMb, mb);

    internal static long BusyCompactPrivateMbForTest => BusyCompactPrivateMb;

    /// <summary>单测入口：回合中是否让路只取决于当前私有提交与兜底阈值。</summary>
    internal static bool DeferringCompactionForTest(long privateMb) => privateMb < BusyCompactPrivateMb;

    internal static long GapCompactBytesForTest => GapCompactBytes;

    internal static long CompactIntervalMsForTest(int noGain, int pauseBackoff) =>
        CompactIntervalMs(noGain, pauseBackoff);

    /// <summary>单测入口：压缩前的 UI 空闲门槛（硬上限内侧一等 250 ms）。</summary>
    internal static int CompactIdleGateMsForTest(long privateMb) =>
        CompactIdleGateMs(new Snapshot(privateMb, 0, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0));

    internal static long FragCompactBytesForTest => FragCompactBytes;

    /// <summary>代价守卫（U-05）：<see cref="LargePrivateRegionsMb"/> 实际执行扫描的次数。</summary>
    internal static long BigRegionsScansForTest => Volatile.Read(ref _bigRegionScans);

    /// <summary>单测：后台 worker 已完成的 tick 数（Stop 后不再增长）。</summary>
    internal static long WorkerTicksForTest => Volatile.Read(ref _workerTicks);

    /// <summary>单测：worker 当前是否存活。</summary>
    internal static bool WorkerRunningForTest
    {
        get
        {
            lock (WorkerGate) return _started == 1 && _workerThread is { IsAlive: true };
        }
    }

    /// <summary>U-05：集中复位静态测试状态（由 <see cref="MemoryPolicy.ResetForTest"/> 调用）。</summary>
    internal static void ResetStateForTest()
    {
        _compactPauseBackoff = 0;
        _compactNoGain = 0;
        Volatile.Write(ref _commitBaseMb, 0);
        Volatile.Write(ref _commitEvalPending, 0);
        Volatile.Write(ref _lastReliefTicks, Environment.TickCount64);
        Volatile.Write(ref _lastCompactTicks, 0);
        Volatile.Write(ref _bigRegionScans, 0);
        DiagnosticsEnabled = DiagnosticsDefaultEnabled;
    }

    /// <summary>标记压缩待办：回合结束后由 <see cref="MaybeCompactWhenIdle"/> 补做。</summary>
    private static void MarkCompactWanted() => Volatile.Write(ref _compactWanted, 1);

    /// <summary>
    /// 回合 / 回放进行中是否继续让路：私有提交还没到 <see cref="BusyCompactPrivateMb"/> 就让路，
    /// 超过则允许打断。这样正常回合中途不会因时间到点而停顿，内存真涨起来时仍有兜底。
    /// </summary>
    private static bool DeferringCompaction() => PrivateMb < BusyCompactPrivateMb;

    /// <summary>
    /// 压缩回收的收集模式：只有搬 LOH 时才用 <c>Aggressive</c>；
    /// <c>Aggressive</c> 与 <c>compacting:false</c> 组合会被运行时拒绝，整段压缩等于空转。
    /// </summary>
    internal static GCCollectionMode CompactMode(bool lohCompaction) =>
        lohCompaction ? GCCollectionMode.Aggressive : GCCollectionMode.Forced;

    /// <summary>
    /// 压缩停顿的退避档位：停顿超预算就加一档，预算内直接复位。
    /// 2026-12-16 实测：常见停顿 130–143 ms 落在预算 150 之内，进不了「预算一半」区间，
    /// 于是一次 172 ms 的超预算之后间隔永久停在 60 s（22:14:14 → 22:15:23 间隔 69 s），
    /// 流式批次在这 60 s 里把私有提交从 411 MB 推到 512 MB 才等到下一次压缩。
    /// </summary>
    internal static int NextPauseBackoff(int current, double pauseMs, int budgetMs) =>
        pauseMs > budgetMs ? Math.Min(2, current + 1) : 0;

    /// <summary>压缩 gen2：碎片到线才做 LOH 搬移，否则用非压缩 gen2；只在空闲 ≥1 s 后执行。</summary>
    private static void Compact(Snapshot before)
    {
        var now = Environment.TickCount64;
        _lastCompactTicks = now;
        var pauseBefore = SafePauseMs();
        var gc2Before = GC.CollectionCount(2);
        var clock = Stopwatch.StartNew();
        var loh = before.FragBytes >= LohCompactBytes;
        GCSettings.LargeObjectHeapCompactionMode =
            loh ? GCLargeObjectHeapCompactionMode.CompactOnce : GCLargeObjectHeapCompactionMode.Default;
        // Aggressive 只允许与 compacting:true 搭配：`Aggressive` + `compacting:false` 会抛
        // Argument_AggressiveGCRequiresCompacting（2026-12-16 实测 660 s 回放里 7 次压缩因此整段失败，
        // 压缩被拖到批次末尾，`privPeak` 512 → 517）。不搬 LOH 时用 Forced 做整堆回收。
        GC.Collect(GC.MaxGeneration, CompactMode(loh), blocking: true, compacting: loh);
        GC.WaitForPendingFinalizers();
        var after = ReadSnapshot(refreshCounters: true);
        Volatile.Write(ref _heapAfterCollect, after.HeapBytes);
        var gapGain = (before.GapBytes + before.FragBytes) - (after.GapBytes + after.FragBytes);
        var privateGain = (before.PrivateMb - after.PrivateMb) * Mb;
        var gain = Math.Max(gapGain, privateGain);
        // Commit-only triggers usually reclaim native pages; if neither gap/frag nor private drops,
        // the next blocking gen2 would only add pauses. Back off (30 s × 2ⁿ, max 8 min).
        if (gain < MemoryPolicy.CompactGainBytes) _compactNoGain = Math.Min(4, _compactNoGain + 1);
        else _compactNoGain = 0;
        Volatile.Write(ref _compactWanted, 0);
        var reason = gain < MemoryPolicy.CompactGainBytes ? "no-gain" : "gain";
        var pauseMs = SafePauseMs() - pauseBefore;
        _compactPauseBackoff = NextPauseBackoff(_compactPauseBackoff, pauseMs, CompactPauseBudgetMs);
        Interlocked.Increment(ref _compactCount);
        Volatile.Write(ref _lastCompactGainMb, gain / Mb);
        Volatile.Write(ref _lastCompactPauseMs, (long)pauseMs);
        _lastCompactAtTicks = now;
        // 收益判定留到 5 s 后（回弹后再看）：Sample 里写 memory.commit.base。
        _commitEvalPreMb = before.PrivateMb;
        _commitEvalAt = now + 5_000;
        Volatile.Write(ref _commitEvalPending, 1);
        StartTrace.Mark(
            $"memory.gc.compact claim={before.PrivateMb}->{after.PrivateMb} " +
            $"gap={before.GapBytes / Mb}->{after.GapBytes / Mb} " +
            $"frag={before.FragBytes / Mb}->{after.FragBytes / Mb} " +
            $"priv={privateGain / Mb} gain={gain / Mb} {reason} loh={(loh ? 1 : 0)} " +
            $"base={CommitTriggerMb()} " +
            $"backoff={_compactNoGain}+{_compactPauseBackoff} " +
            $"ms={clock.ElapsedMilliseconds} pause={pauseMs:0} " +
            $"gcc2={GC.CollectionCount(2) - gc2Before} gc={GcStat()}");
    }

}
