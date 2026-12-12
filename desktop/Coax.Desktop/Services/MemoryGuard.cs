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
/// <para>换页只作辅助：最小化、长时间失焦、大释放后的空闲窗口才执行，带 20 MB 迟滞后重新武装；
/// 活动期默认不换页。紧急档默认关闭，由 <c>COAX_MEM_EMERGENCY_PAGE=1</c> 打开。</para>
/// </summary>
public static class MemoryGuard
{
    private const int TickMs = 250;
    private const long Mb = 1024 * 1024;

    /// <summary>非压缩 gen2 的分配压力线（MB/s）。</summary>
    private const double AllocRateTriggerMbPerSec = 6;

    /// <summary>回收后保留增长达到这个量才认为分配压力在堆积。</summary>
    private const long RetainedGrowthTriggerBytes = 8 * Mb;

    /// <summary>已提交但不在堆里的空段到这个量就允许压缩回收。</summary>
    private const long GapCompactBytes = 8 * Mb;

    /// <summary>堆内碎片到这个量就允许压缩回收。</summary>
    private const long FragCompactBytes = 12 * Mb;

    /// <summary>压缩回收至少要还回这个量才算有收益。</summary>
    private const long CompactGainBytes = 2 * Mb;

    /// <summary>非压缩收尾前的 UI 空闲门槛。</summary>
    private const int IdleStartMs = 250;

    /// <summary>压缩回收前的 UI 空闲门槛（重新检查，不沿用 worker 启动时的状态）。</summary>
    private const int IdleCompactMs = 1000;

    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(3);

    /// <summary>多窗口净增长：1 s 一个点，5 s 一个窗口，连续两个窗口都超过线才判持续增长。</summary>
    private const int SlopePointMs = 1000;
    private const int SlopeRingSize = 12;
    private const double NetGrowthMbPerSec = 1.5;

    /// <summary>原生增长分流：托管提交涨幅占私有提交涨幅低于这个比例，判为原生增长。</summary>
    private const double NativeManagedShare = 0.25;
    private static readonly TimeSpan CompactInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 回合 / 回放期间让路的压力上限：私有提交到这个量就允许打断回合做一次压缩。
    /// 只按时间兜底会在正常回合中途制造停顿，按驻留量兜底则平时一直让路、只在真正吃内存时打断。
    /// 取证可覆盖阈值（mock 峰值低于 1024 MB），默认值不变。
    /// </summary>
    private static readonly long BusyCompactPrivateMb =
        Math.Clamp(ReadEnvInt("COAX_MEM_BUSY_COMPACT_MB", 1024), 64, 16 * 1024);

    /// <summary>
    /// 回合 / 回放期间允许换页的私有提交高水位：长回合驻留涨到这条线就受控换一次页，
    /// 把收尾一次性 release 后的回填压力摊到活动期；低于它不打扰正在看的流。
    /// 取证可覆盖阈值（mock 峰值低于 900 MB），默认值不变。
    /// </summary>
    private static readonly long BusyPageHighWaterMb =
        Math.Clamp(ReadEnvInt("COAX_MEM_BUSY_PAGE_MB", 900), 100, 16 * 1024);

    private static readonly TimeSpan PageMinInterval = TimeSpan.FromSeconds(20);
    private const long PageMinGainMb = 20;
    private const int UnfocusedPageDelayMs = 6000;
    private const int PageRequestLifeMs = 10_000;

    /// <summary>可选紧急档：pwsp 连续超过这个值才换一次页（默认关闭）。</summary>
    private const long EmergencyPwspMb = 450;
    private const int EmergencyHoldMs = 30_000;

    /// <summary>取证可覆盖紧急档阈值 / 持续时长，量恢复代价；默认值不变。</summary>
    private static readonly long EmergencyPwspLimit =
        Math.Clamp(ReadEnvInt("COAX_MEM_EMERGENCY_PWSP", (int)EmergencyPwspMb), 100, 2000);
    private static readonly int EmergencyHoldLimit =
        Math.Clamp(ReadEnvInt("COAX_MEM_EMERGENCY_HOLD_MS", EmergencyHoldMs), 1_000, 120_000);

    private static int ReadEnvInt(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var value) ? value : fallback;
    }

    private static readonly bool EmergencyPage =
        Environment.GetEnvironmentVariable("COAX_MEM_EMERGENCY_PAGE") == "1";

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetProcessHeap();

    /// <summary>合并进程堆的空闲块：Skia / WARP 的 malloc 释放后页仍留在堆段里。</summary>
    [DllImport("kernel32.dll")]
    private static extern UIntPtr HeapCompact(IntPtr heap, uint flags);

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
    /// 取证：把当前占用拆成托管提交、窗口级软渲染帧缓冲（≥16 MB 的私有提交区段）与其他原生。
    /// GC 区段为 4 MB，不会落进大区段桶。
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
        long AvailMb);

    private static int _started;
    private static int _collecting;

    private static long _pendingGen;
    private static long _handledGen;

    /// <summary>会话级收尾待办：会话键 → 代次；取消 / 失败只清本会话的条目。</summary>
    private static readonly object PendingLock = new();
    private static readonly Dictionary<string, long> PendingSessions = new(StringComparer.Ordinal);
    private static long _sessionGen;

    private static long _lastInputTicks;
    private static long _lastLayoutTicks;
    private static long _lastFinishTicks;
    private static long _lastMaintenanceTicks;
    private static long _lastCompactTicks;
    private static int _compactNoGain;
    private static int _maintenanceNoGain;

    private static readonly long[] _slopeTicks = new long[SlopeRingSize];
    private static readonly long[] _slopePrivate = new long[SlopeRingSize];
    private static readonly long[] _slopeCommitted = new long[SlopeRingSize];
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

    private static long _pageRequestTicks;
    private static long _lastPageTicks;
    private static long _pageBaselinePwsp;
    private static int _windowMinimized;
    private static int _focused = 1;
    private static long _focusLostTicks;
    private static long _overEmergencySince;
    private static long _pageRecoverAt;
    private static long _recoverInputMs = -1;
    private static long _recoverLayoutMs = -1;
    private static long _recoverFrameMs = -1;
    private static long _scrollLoggedFor = -1;

    private static long _pwspMb = -1;
    private static long _faults;
    private static long _availMb;
    private static long _lastTickLogTicks;

    /// <summary>
    /// 忙时标记（当前活动会话的回合进行中，或回放中）。活动期默认不换页，阻塞压缩也让路；
    /// 后台会话的回合不在这个信号里。
    /// </summary>
    public static Func<bool>? Busy { get; set; }

    public static long PrivateMb
    {
        get
        {
            try { return Process.GetCurrentProcess().PrivateMemorySize64 / Mb; }
            catch { return 0; }
        }
    }

    /// <summary>专用工作集（MB）；取不到时返回 -1，调用方按 <c>pwsp=NA</c> 处理。</summary>
    public static long PwspMb => Volatile.Read(ref _pwspMb);

    /// <summary>进程累计总缺页（硬 + 软），只作旁证。</summary>
    public static long PageFaultsTotal => Volatile.Read(ref _faults);

    /// <summary>最近一次换页的 TickCount（0 = 还没换过）；会话流据此把回填摊到几帧。</summary>
    public static long PageRecoverAtTicks => Volatile.Read(ref _pageRecoverAt);

    /// <summary>系统可用物理内存（MB）。</summary>
    public static long AvailableMb => Volatile.Read(ref _availMb);

    public static long WorkingSetMb
    {
        get
        {
            try { return Process.GetCurrentProcess().WorkingSet64 / Mb; }
            catch { return 0; }
        }
    }

    /// <summary>启动巡检：先采一次样，再由单个后台 worker 每 250 ms 计量与调度。</summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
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
                        $"tick={TickMs}ms emergency={(EmergencyPage ? 1 : 0)}");
        if (PwspMb < 0) StartTrace.Mark("memory.pwsp.na gates=off");
        new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "coax-memory-guard",
            Priority = ThreadPriority.BelowNormal,
        }.Start();
    }

    /// <summary>最近一次键鼠输入；换页与压缩都要求一段安静窗口。</summary>
    public static void NoteActivity()
    {
        Volatile.Write(ref _lastInputTicks, Environment.TickCount64);
        NoteRecovery("input");
    }

    /// <summary>UI 布局收尾；用于判断「当前已空闲多久」。</summary>
    public static void NoteLayout()
    {
        Volatile.Write(ref _lastLayoutTicks, Environment.TickCount64);
        NoteRecovery("layout");
    }

    /// <summary>换页后的首个渲染拍（Render 优先级的回调）；与输入、布局一起收口。</summary>
    public static void NotePaint() => NoteRecovery("frame");

    /// <summary>换页后的首次用户滚动（上翻）；每次换页只记第一拍。</summary>
    public static void NoteScroll()
    {
        var at = Volatile.Read(ref _lastPageTicks);
        if (at == 0) return;
        var logged = Volatile.Read(ref _scrollLoggedFor);
        if (logged == at) return;
        if (Interlocked.CompareExchange(ref _scrollLoggedFor, at, logged) != logged) return;
        var ms = Environment.TickCount64 - at;
        StartTrace.Mark($"memory.page.recover first=scroll ms={ms} " +
                        $"pwsp={(PwspMb < 0 ? "NA" : PwspMb.ToString())} ws={WorkingSetMb} {Attribution()}");
    }

    /// <summary>换页后的首次输入 / 布局 / 渲染拍：每种只记第一拍，三样都到就收口。</summary>
    private static void NoteRecovery(string kind)
    {
        var at = Volatile.Read(ref _pageRecoverAt);
        if (at == 0) return;
        var ms = Environment.TickCount64 - at;
        var current = kind switch
        {
            "input" => Interlocked.CompareExchange(ref _recoverInputMs, ms, -1),
            "layout" => Interlocked.CompareExchange(ref _recoverLayoutMs, ms, -1),
            "frame" => Interlocked.CompareExchange(ref _recoverFrameMs, ms, -1),
            _ => -1,
        };
        if (current != -1) return;
        StartTrace.Mark($"memory.page.recover first={kind} ms={ms} " +
                        $"pwsp={(PwspMb < 0 ? "NA" : PwspMb.ToString())} ws={WorkingSetMb} {Attribution()}");
        if (Interlocked.Read(ref _recoverInputMs) >= 0 &&
            Interlocked.Read(ref _recoverLayoutMs) >= 0 &&
            Interlocked.Read(ref _recoverFrameMs) >= 0)
            Volatile.Write(ref _pageRecoverAt, 0);
    }

    /// <summary>取证：一次换页完成后通知（恢复延迟探针用来主动触发首次滚动）。</summary>
    public static event Action? PageTrimmed;

    /// <summary>窗口最小化：立即允许一次换页，活动期规则让位。</summary>
    public static void SetWindowMinimized(bool minimized)
    {
        Volatile.Write(ref _windowMinimized, minimized ? 1 : 0);
        if (minimized) RequestPage();
    }

    /// <summary>窗口激活状态；失焦 6 s 后允许换页。</summary>
    public static void NoteFocus(bool focused)
    {
        Volatile.Write(ref _focused, focused ? 1 : 0);
        Volatile.Write(ref _focusLostTicks, focused ? 0 : Environment.TickCount64);
    }

    /// <summary>外部触发（首帧后、切会话后）：投递一次合并收尾与换页，不阻塞调用线程。</summary>
    public static void TrimIfHigh()
    {
        RequestFinishCollect();
        RequestPage();
    }

    /// <summary>
    /// 图片解码完成后调用。计量由 250 ms worker 统一采集，这里不重复读计数器，
    /// 避免每张图都触发一次 psapi 调用。
    /// </summary>
    public static void Poll()
    {
    }

    /// <summary>
    /// 大批量应用更新（历史回放 / 积压排空）时每片调用。回收触发统一由 worker 的
    /// <c>allocRate</c> / 保留增长决定；这里保留调用点，不再每次投递整堆收尾——
    /// 否则流式输出每出现一次 250 ms 停顿就会插一次整堆回收。
    /// </summary>
    public static void RelieveHeapPressure(bool replayCeiling = false)
    {
    }

    /// <summary>
    /// 显式收口：<c>force</c> 投递合并收尾并请求换页；否则只请求换页。
    /// 两个动作都在后台执行，调用线程立即返回。
    /// </summary>
    public static void Trim(bool force = false)
    {
        if (force) RequestFinishCollect();
        RequestPage();
    }

    /// <summary>
    /// F7 取证：同步把工作集页还给系统并立即回采读数。休眠与单测都走这一条，
    /// 从而能断言「释放会话流后工作集下降」。只在显式收口路径调用。
    /// </summary>
    public static void TrimWorkingSetNow(string reason = "explicit") => TrimWorkingSet(reason);

    /// <summary>投递一次合并收尾（回放完成、大释放、切会话）。</summary>
    public static void RequestFinishCollect()
    {
        Interlocked.Increment(ref _pendingGen);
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

    private static void RequestPage()
    {
        Volatile.Write(ref _pageRequestTicks, Environment.TickCount64);
        StartTrace.Mark($"memory.page.request pwsp={(PwspMb < 0 ? "NA" : PwspMb.ToString())} {Attribution()}");
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            Thread.Sleep(TickMs);
            try { Sample(); } catch { /* 计量失败不影响收口 */ }
            try { MemoryLog.Tick(); } catch { }
            try { LogTick(); } catch { }
            try { ServicePending(); } catch { }
            try { MaybeCompactWhenIdle(); } catch { }
            try { MaybeMaintenanceCollect(); } catch { }
            try { MaybePage(); } catch { }
            try { MaybeEmergencyPage(); } catch { }
        }
    }

    private static bool IdleFor(int milliseconds) =>
        Environment.TickCount64 - Math.Max(
            Volatile.Read(ref _lastInputTicks), Volatile.Read(ref _lastLayoutTicks)) >= milliseconds;

    private static bool TryEnterGate() =>
        Interlocked.CompareExchange(ref _collecting, 1, 0) == 0;

    private static Snapshot ReadSnapshot()
    {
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
            alloc, Volatile.Read(ref _faults), Volatile.Read(ref _availMb));
    }

    /// <summary>取证：每小时内存记录（<see cref="MemoryLog"/>）读一次当前读数。</summary>
    internal static Snapshot ReadSnapshotForLog() => ReadSnapshot();

    private static void Sample()
    {
        var now = Environment.TickCount64;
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
        if (ok) Volatile.Write(ref _faults, counters.PageFaultCount);

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
            Volatile.Write(ref _availMb, (long)(mem.ullAvailPhys / Mb));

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

        if (now - Volatile.Read(ref _lastSlopeTicks) >= SlopePointMs)
        {
            Volatile.Write(ref _lastSlopeTicks, now);
            var i = Volatile.Read(ref _slopeIndex);
            _slopeTicks[i] = now;
            _slopePrivate[i] = PrivateMb;
            try { _slopeCommitted[i] = GC.GetGCMemoryInfo().TotalCommittedBytes / Mb; }
            catch { _slopeCommitted[i] = 0; }
            Volatile.Write(ref _slopeIndex, (i + 1) % SlopeRingSize);
            if (Volatile.Read(ref _slopeCount) < SlopeRingSize)
                Volatile.Write(ref _slopeCount, Volatile.Read(ref _slopeCount) + 1);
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
        StartTrace.Mark(
            $"memory.tick pwsp={(pwsp < 0 ? "NA" : pwsp.ToString())} ws={WorkingSetMb} mb={PrivateMb} " +
            $"gap={Math.Max(0, ReadGapBytes() / Mb)} frag={ReadFragBytes() / Mb} " +
            $"alloc={ReadAllocMb()} rate={rate:0.0} ret={Volatile.Read(ref _retainedBytes) / Mb} " +
            $"avail={AvailableMb} faults={PageFaultsTotal} gc={GcStat()} " +
            $"gcms={SafePauseMs()} busy={(Busy?.Invoke() == true ? 1 : 0)} " +
            $"min={(Volatile.Read(ref _windowMinimized) == 1 ? 1 : 0)} " +
            $"idle={Environment.TickCount64 - Math.Max(Volatile.Read(ref _lastInputTicks), Volatile.Read(ref _lastLayoutTicks))}");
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

    /// <summary>合并收尾：非压缩 gen2 + 终结器；压缩前重新确认空闲 ≥1 s。</summary>
    private static void ServicePending()
    {
        var sessionPending = TakeSessionPending();
        var gen = Volatile.Read(ref _pendingGen);
        if (gen == Volatile.Read(ref _handledGen) && sessionPending.Length == 0) return;
        if (!IdleFor(IdleStartMs)) return;
        // 收尾请求可能连续投两次（FinishReplay 前后各一次）：1 s 内合并，避免连着做两次整堆回收。
        if (Environment.TickCount64 - Volatile.Read(ref _lastFinishTicks) < 1000) return;
        if (!TryEnterGate()) return;
        try
        {
            // 抢闸之后重新确认：排队期间可能又来了输入 / 布局。
            if (!IdleFor(IdleStartMs)) return;
            var handled = Volatile.Read(ref _pendingGen);
            var before = ReadSnapshot();
            var pauseBefore = SafePauseMs();
            var gc2Before = GC.CollectionCount(2);
            var clock = Stopwatch.StartNew();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            var bgMs = clock.ElapsedMilliseconds;
            GC.WaitForPendingFinalizers();
            var after = ReadSnapshot();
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

            var overThreshold = after.GapBytes >= GapCompactBytes || after.FragBytes >= FragCompactBytes;
            if (!overThreshold)
            {
                Volatile.Write(ref _compactWanted, 0);
                return;
            }
            MarkCompactWanted();
            // 收尾这一刻 UI 还忙、或压缩仍在冷却期：先记下，等真正空闲再执行。
            if (!IdleFor(IdleCompactMs)) return;
            // 回合 / 回放进行中不做阻塞压缩：agent 思考空档也满足 IdleFor，但用户正在看流。
            // 待办保留在 _compactWanted，回合结束后由 MaybeCompactWhenIdle 补做；
            // 私有提交超过 BusyCompactPrivateMb 时仍兜底一次，避免长回合里永不压缩。
            if (Busy?.Invoke() == true && DeferringCompaction()) return;
            if (!CompactDue(after)) return;
            Compact(after);
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"memory.gc.finish.fail {ex.GetType().Name} sessions={sessionPending.Length}");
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
        var allocPressure = rate >= AllocRateTriggerMbPerSec && retained >= RetainedGrowthTriggerBytes;
        var sustained = TryNetGrowth(out var managedShare, out var privateGain, out var committedGain);
        if (!allocPressure)
        {
            if (!sustained) return;
            if (managedShare < NativeManagedShare)
            {
                LogNativeGrowth(privateGain, committedGain, rate);
                return;
            }
        }
        var now = Environment.TickCount64;
        // 3 / 6 / 12 / 24 s 四档：回放只有 8–9 s，首档仍要能赶上排空期。
        var interval = MaintenanceInterval.TotalMilliseconds * (1 << Math.Min(3, _maintenanceNoGain));
        if (now - Volatile.Read(ref _lastMaintenanceTicks) < interval) return;
        if (!TryEnterGate()) return;
        try
        {
            var before = ReadSnapshot();
            var pauseBefore = SafePauseMs();
            var clock = Stopwatch.StartNew();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            GC.WaitForPendingFinalizers();
            var after = ReadSnapshot();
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
        if (Volatile.Read(ref _slopeCount) < SlopeRingSize) return false;
        var index = Volatile.Read(ref _slopeIndex);
        var last = (index - 1 + SlopeRingSize) % SlopeRingSize;
        var mid = (index - 6 + SlopeRingSize) % SlopeRingSize;
        var first = (index - 11 + SlopeRingSize) % SlopeRingSize;
        var recentSec = (_slopeTicks[last] - _slopeTicks[mid]) / 1000.0;
        var prevSec = (_slopeTicks[mid] - _slopeTicks[first]) / 1000.0;
        if (recentSec <= 0 || prevSec <= 0) return false;
        var recent = (_slopePrivate[last] - _slopePrivate[mid]) / recentSec;
        var prev = (_slopePrivate[mid] - _slopePrivate[first]) / prevSec;
        privateGain = _slopePrivate[last] - _slopePrivate[first];
        committedGain = _slopeCommitted[last] - _slopeCommitted[first];
        managedShare = privateGain > 0 ? (double)committedGain / privateGain : 0;
        return recent >= NetGrowthMbPerSec && prev >= NetGrowthMbPerSec * 0.5;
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
        if (Volatile.Read(ref _compactWanted) == 0) return;
        var snapshot = ReadSnapshot();
        var overThreshold = snapshot.GapBytes >= GapCompactBytes || snapshot.FragBytes >= FragCompactBytes;
        if (!overThreshold)
        {
            Volatile.Write(ref _compactWanted, 0);
            return;
        }
        // 冷却期内保留标记：等退避到点再压，压缩前不换页。
        if (!CompactDue(snapshot)) return;
        if (!IdleFor(IdleCompactMs)) return;
        // 回合 / 回放进行中不阻塞 UI 线程：标记留到回合结束后再处理；
        // 私有提交超过 BusyCompactPrivateMb 后照常补做。
        if (Busy?.Invoke() == true && DeferringCompaction()) return;
        if (!TryEnterGate()) return;
        try
        {
            if (!IdleFor(IdleCompactMs)) return;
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
            StartTrace.Mark($"memory.gc.compact.fail {ex.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref _collecting, 0);
        }
    }

    private static bool CompactDue(Snapshot snapshot)
    {
        if (snapshot.GapBytes < GapCompactBytes && snapshot.FragBytes < FragCompactBytes) return false;
        var interval = CompactInterval.TotalMilliseconds * (1 << Math.Min(4, _compactNoGain));
        return Environment.TickCount64 - Volatile.Read(ref _lastCompactTicks) >= interval;
    }

    /// <summary>标记压缩待办：回合结束后由 <see cref="MaybeCompactWhenIdle"/> 补做。</summary>
    private static void MarkCompactWanted() => Volatile.Write(ref _compactWanted, 1);

    /// <summary>
    /// 回合 / 回放进行中是否继续让路：私有提交还没到 <see cref="BusyCompactPrivateMb"/> 就让路，
    /// 超过则允许打断。这样正常回合中途不会因时间到点而停顿，内存真涨起来时仍有兜底。
    /// </summary>
    private static bool DeferringCompaction() => PrivateMb < BusyCompactPrivateMb;

    /// <summary>压缩 gen2：搬移期会让托管线程暂停，只在空闲 ≥1 s 后执行，并记录暂停与收益。</summary>
    private static void Compact(Snapshot before)
    {
        var now = Environment.TickCount64;
        _lastCompactTicks = now;
        var pauseBefore = SafePauseMs();
        var gc2Before = GC.CollectionCount(2);
        var clock = Stopwatch.StartNew();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        var after = ReadSnapshot();
        Volatile.Write(ref _heapAfterCollect, after.HeapBytes);
        var gain = (before.GapBytes + before.FragBytes) - (after.GapBytes + after.FragBytes);
        if (gain < CompactGainBytes) _compactNoGain = Math.Min(4, _compactNoGain + 1);
        else _compactNoGain = 0;
        Volatile.Write(ref _compactWanted, 0);
        var reason = gain < CompactGainBytes ? "no-gain" : "gain";
        StartTrace.Mark(
            $"memory.gc.compact claim={before.PrivateMb}->{after.PrivateMb} " +
            $"gap={before.GapBytes / Mb}->{after.GapBytes / Mb} " +
            $"frag={before.FragBytes / Mb}->{after.FragBytes / Mb} " +
            $"gain={gain / Mb} {reason} backoff={_compactNoGain} " +
            $"ms={clock.ElapsedMilliseconds} pause={SafePauseMs() - pauseBefore:0} " +
            $"gcc2={GC.CollectionCount(2) - gc2Before} gc={GcStat()}");
    }

    /// <summary>换页：只在这三个窗口执行。活动期默认不换页。</summary>
    private static void MaybePage()
    {
        // 先压缩、后换页：压缩搬移会回填工作集，先换页等于白换。
        // 压缩被回合挡住、或在冷却期时照常换页：给它「马上要做」的情况让路。
        if (Volatile.Read(ref _compactWanted) != 0 && !DeferringCompaction() && IdleFor(IdleCompactMs))
            return;
        var now = Environment.TickCount64;
        var busy = Busy?.Invoke() == true;
        var requested = now - Volatile.Read(ref _pageRequestTicks) < PageRequestLifeMs;
        var minimized = Volatile.Read(ref _windowMinimized) == 1;
        // 活动期默认不换页；但回合驻留越过高水位时受控换一次，避免收尾后一次性回填。
        if (!minimized && busy)
        {
            if (PrivateMb < BusyPageHighWaterMb) return;
            if (now - Volatile.Read(ref _lastPageTicks) < PageMinInterval.TotalMilliseconds) return;
            TrimWorkingSet("busy-highwater");
            return;
        }
        var unfocused = Volatile.Read(ref _focused) == 0 &&
                        now - Volatile.Read(ref _focusLostTicks) >= UnfocusedPageDelayMs;
        if (!requested && !minimized && !unfocused) return;
        if (now - Volatile.Read(ref _lastPageTicks) < PageMinInterval.TotalMilliseconds) return;
        if (!minimized && !IdleFor(500)) return;

        var pwsp = PwspMb;
        var baseline = Volatile.Read(ref _pageBaselinePwsp);
        if (!minimized && pwsp >= 0 && baseline > 0 && pwsp - baseline < PageMinGainMb) return;
        TrimWorkingSet(minimized ? "minimized" : unfocused ? "unfocused" : "release");
    }

    /// <summary>紧急档（默认关闭）：pwsp 连续 30 s 超过 450 MB 才换一次，恢复延迟单独记录。</summary>
    private static void MaybeEmergencyPage()
    {
        if (!EmergencyPage) return;
        var pwsp = PwspMb;
        if (pwsp < EmergencyPwspLimit)
        {
            Volatile.Write(ref _overEmergencySince, 0);
            return;
        }
        var now = Environment.TickCount64;
        var since = Volatile.Read(ref _overEmergencySince);
        if (since == 0)
        {
            Volatile.Write(ref _overEmergencySince, now);
            return;
        }
        if (now - since < EmergencyHoldLimit) return;
        if (now - Volatile.Read(ref _lastPageTicks) < PageMinInterval.TotalMilliseconds) return;
        TrimWorkingSet("emergency");
    }

    private static void TrimWorkingSet(string reason)
    {
        var pwspBefore = PwspMb;
        var wsBefore = WorkingSetMb;
        var faultsBefore = PageFaultsTotal;
        try
        {
            SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"memory.page.fail {reason} {ex.GetType().Name}");
            return;
        }
        Sample();
        var pwspAfter = PwspMb;
        Volatile.Write(ref _pageBaselinePwsp, pwspAfter >= 0 ? pwspAfter : WorkingSetMb);
        Volatile.Write(ref _lastPageTicks, Environment.TickCount64);
        Volatile.Write(ref _pageRequestTicks, 0);
        Volatile.Write(ref _overEmergencySince, 0);
        Interlocked.Exchange(ref _recoverInputMs, -1);
        Interlocked.Exchange(ref _recoverLayoutMs, -1);
        Interlocked.Exchange(ref _recoverFrameMs, -1);
        Volatile.Write(ref _pageRecoverAt, Environment.TickCount64);
        StartTrace.Mark(
            $"memory.page reason={reason} pwsp={(pwspBefore < 0 ? "NA" : pwspBefore.ToString())}->" +
            $"{(pwspAfter < 0 ? "NA" : pwspAfter.ToString())} ws={wsBefore}->{WorkingSetMb} " +
            $"faults=+{PageFaultsTotal - faultsBefore} avail={AvailableMb} {Attribution()}");
        PageTrimmed?.Invoke();
    }
}
