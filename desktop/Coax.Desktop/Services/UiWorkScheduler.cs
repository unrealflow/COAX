using System.Collections.Concurrent;
using System.Diagnostics;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services;

/// <summary>UI 线程工作的三档优先级（G2）：交互最先，可见内容次之，后台回放 / 解析最后。</summary>
public enum UiWorkTier
{
    /// <summary>交互相关（收尾、必须尽快完成的状态落位）。</summary>
    UserBlocking = 0,

    /// <summary>用户当前能看见的内容（实时流式更新、作品渲染）。</summary>
    UserVisible = 1,

    /// <summary>后台工作（历史回放、长文档解析），随时可被前两档抢占。</summary>
    Background = 2,
}

/// <summary>
/// UI 线程的时间片调度（G1 / G2）。
/// <para>
/// 每个时间片最多 <see cref="SliceBudgetMs"/>；时间片本身投到 <c>DispatcherPriority.Background</c>
/// （Avalonia 12 实测数值：<c>Normal = 8</c>、<c>Input = -1</c>、<c>Background = -2</c>），
/// 所以输入与渲染总能插到两片之间，而不是排在调度工作之后。队列按三档优先级取，低档不会跨片
/// 占用高档的时间。排队项可取消，取消后既不执行、也不占一片预算。
/// </para>
/// <para>
/// 公平性：严格优先级下低档可能长期等不到时间片，因此排队项带入队片号；
/// 最低档等满 <see cref="StarvationSlices"/> 片后，下一次取用优先放行它一项。
/// 单项异常不会卡住整条队列，也不会让调用方丢失完成通知（<c>onError</c> + 计数）。
/// </para>
/// <para>
/// 消费方约定：<c>step</c> 返回 <c>false</c> 表示「还有活，下一片继续」，调度器把该项放回队尾；
/// 返回 <c>true</c> 表示这一项结束。
/// </para>
/// <para>
/// PF3 长帧归因：设置 <see cref="SourceAttributionEnabled"/>（或环境变量
/// <c>COAX_UI_SOURCE_TRACE=1</c>）后，每个入队项可带来源标签；调度器按来源累计
/// 超预算步数与超 12 ms 片数，<see cref="TopSources"/> / <see cref="Describe"/> 可读出 Top N。
/// 默认关闭，关闭时只多一次静态布尔判断。
/// </para>
/// </summary>
public sealed class UiWorkScheduler
{
    private static readonly bool s_defaultSourceAttribution =
        Environment.GetEnvironmentVariable("COAX_UI_SOURCE_TRACE") == "1";

    /// <summary>进程级唯一实例：组合根可替换；测试可注入可控 <see cref="IUiDispatcher"/>。</summary>
    public static UiWorkScheduler Ui { get; internal set; } = new();

    /// <summary>单片的毫秒预算。8 ms 留出一帧内给渲染与输入的余量。</summary>
    public const int SliceBudgetMs = 8;

    /// <summary>低档排队项最多连续等待的片数；超过后插一次队（老化）。</summary>
    public const int StarvationSlices = 12;

    /// <summary>三档队列容量上限（C-26）：超出后丢弃最旧项，保证流式刷新仍能落位。</summary>
    public const int UserBlockingCapacity = 256;
    public const int UserVisibleCapacity = 1024;
    public const int BackgroundCapacity = 4096;

    /// <summary>周期性移除已取消排队项的片数间隔。</summary>
    public const int PurgeEverySlices = 32;

    private readonly IUiDispatcher _ui;

    public UiWorkScheduler(IUiDispatcher? ui = null)
    {
        _ui = ui ?? UiDefaults.Ui;
    }

    /// <summary>PF3：是否记录按来源的长帧归因。默认关闭，诊断面板 / <c>--shot</c> 开启。</summary>
    public bool SourceAttributionEnabled { get; set; } = s_defaultSourceAttribution;

    private readonly LinkedList<Work>[] _queues = [new(), new(), new()];
    private readonly ConcurrentQueue<InboundWork> _inbound = new();
    private int _inboundScheduled;
    private int _sliceCounter;
    private long _overflow;

    private int _pumpScheduled;
    private long _slices;
    private long _steps;
    private long _cancelled;
    private long _dropped;
    private long _budgetHits;
    private long _overSlice8;
    private long _overSlice12;
    private long _errors;
    private double _lastSliceMs;
    private double _maxSliceMs;

    // PF3 归因表：键是来源标签；只在 SourceAttributionEnabled 为真时写入。
    private readonly Dictionary<string, SourceCounters> _sources = new(StringComparer.Ordinal);
    private readonly List<string> _sliceSources = [];

    /// <summary>让出点：投到 Input 以下，输入事件因此可以插到后台工作之前。</summary>
    public Task YieldBelowInputAsync() =>
        _ui.InvokeAsync(static () => { }, UiDispatchPriority.Background);

    /// <summary>排队一项 UI 工作；非 UI 线程调用时先切到 UI 线程。</summary>
    /// <param name="onError">该项抛异常时的处理入口（日志 / 会话失败态）；为空时只计数。</param>
    /// <param name="source">PF3 归因标签（如 <c>SessionController.flush</c>）；仅归因开启时记录。</param>
    /// <param name="onDropped">
    /// 容量超限被丢弃时的通知入口（调用方据此复位门闩 / 记录诊断）；仅容量上限丢队首时触发。
    /// 不同生产者即使共用同一 <paramref name="source"/> 也不会互相合并或丢弃。
    /// </param>
    public void Post(
        UiWorkTier tier,
        Func<bool> step,
        CancellationToken ct = default,
        Action<Exception>? onError = null,
        string? source = null,
        Action? onDropped = null)
    {
        // 入队前已取消：直接丢弃。文本重建 / 回放收尾这类高频调用方每次都会取消上一代，
        // 排队等它们到出队再判死会白占队列与一片预算。
        if (ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        var now = Interlocked.Read(ref _slices);
        var work = new Work(step, ct, onError, now, source, now, onDropped);
        if (!_ui.CheckAccess())
        {
            _inbound.Enqueue(new InboundWork(tier, work));
            ScheduleInboundDrain();
            return;
        }
        Work? dropped;
        lock (_queues) dropped = EnqueueLocked((int)tier, work);
        EnsurePump();
        NotifyDropped(dropped);
    }

    private void ScheduleInboundDrain()
    {
        if (Interlocked.CompareExchange(ref _inboundScheduled, 1, 0) != 0) return;
        try
        {
            _ui.Post(DrainInbound, UiDispatchPriority.Background);
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _inboundScheduled, 0);
            throw;
        }
    }

    private void DrainInbound()
    {
        while (true)
        {
            var any = false;
            while (_inbound.TryDequeue(out var inbound))
            {
                var work = inbound.Work;
                if (work.Ct.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _dropped);
                    continue;
                }
                any = true;
                Work? dropped;
                lock (_queues) dropped = EnqueueLocked((int)inbound.Tier, work);
                NotifyDropped(dropped);
            }
            if (any) EnsurePump();
            Interlocked.Exchange(ref _inboundScheduled, 0);
            if (_inbound.IsEmpty) return;
            if (Interlocked.CompareExchange(ref _inboundScheduled, 1, 0) != 0) return;
        }
    }

    /// <summary>
    /// 定向回归入口：直接入队并同步推一片，绕过 <c>Dispatcher</c>（控制台场景没有 UI 线程）。
    /// 队列机制（优先级 / 老化 / 异常收口 / 门闩）与真实运行走同一份代码。
    /// </summary>
    internal void RunSliceForTest(params (UiWorkTier Tier, Func<bool> Step, Action<Exception>? OnError)[] items)
    {
        List<Work>? dropped = null;
        lock (_queues)
        {
            foreach (var item in items)
            {
                var d = EnqueueLocked((int)item.Tier,
                    new Work(item.Step, CancellationToken.None, item.OnError, _slices, null, _slices, null));
                if (d is { } work) (dropped ??= []).Add(work);
            }
        }
        if (dropped is not null) foreach (var work in dropped) NotifyDropped(work);
        PumpForTest();
    }

    /// <summary>带来源标签的回归入口：与生产路径共用归因记录。</summary>
    internal void RunSliceForTest(
        params (UiWorkTier Tier, Func<bool> Step, Action<Exception>? OnError, string? Source)[] items)
    {
        List<Work>? dropped = null;
        lock (_queues)
        {
            foreach (var item in items)
            {
                var d = EnqueueLocked((int)item.Tier,
                    new Work(item.Step, CancellationToken.None, item.OnError, _slices, item.Source, _slices, null));
                if (d is { } work) (dropped ??= []).Add(work);
            }
        }
        if (dropped is not null) foreach (var work in dropped) NotifyDropped(work);
        PumpForTest();
    }

    /// <summary>待办项数（回归断言用）。</summary>
    internal int PendingCountForTest
    {
        get
        {
            lock (_queues) return _queues[0].Count + _queues[1].Count + _queues[2].Count;
        }
    }

    /// <summary>同 <see cref="Pump"/>，但结束时不再投递下一片（控制台里没有 Dispatcher）。</summary>
    private void PumpForTest() => PumpSlicesForTest(4);

    /// <summary>测试缝：推指定片数（老化用例需要跨过 <see cref="StarvationSlices"/>）。</summary>
    internal void PumpSlicesForTest(int maxSlices)
    {
        // 返回 false 的项会被反复重排：回归路径限制片数，避免死循环。
        for (var i = 0; i < maxSlices && PendingCountForTest > 0; i++) PumpCore(requeue: false);
    }

    /// <summary>
    /// 各档待办数 / 最老等待片数与时间片统计。
    /// <c>budgetHits</c> 是到 8 ms 时仍有工作、由本片主动让出的次数；
    /// <c>over8</c> / <c>over12</c> 分别是片长超过 8 ms / 12 ms 的片数。
    /// 归因开启时追加 Top 3 来源。
    /// </summary>
    public string Describe()
    {
        lock (_queues)
        {
            var oldest = OldestAgeSlices();
            var text = $"blocking={_queues[0].Count} visible={_queues[1].Count} background={_queues[2].Count} " +
                       $"oldest={oldest} slices={_slices} steps={_steps} cancelled={_cancelled} dropped={_dropped} " +
                       $"overflow={_overflow} errors={_errors} " +
                       $"budgetHits={_budgetHits} over8={_overSlice8} over12={_overSlice12} " +
                       $"last={_lastSliceMs:0.0}ms max={_maxSliceMs:0.0}ms";
            if (!SourceAttributionEnabled) return text;
            var top = TopSources(3);
            if (top.Count == 0) return text + " attr=none";
            var parts = new List<string>(top.Count);
            foreach (var item in top)
                parts.Add($"{item.Source}:over12={item.Over12Slices},over8={item.OverBudgetSteps},max={item.MaxMs:0.0}ms");
            return text + " attr=" + string.Join(" ", parts);
        }
    }

    /// <summary>待办项数（三档合计）。探针 / 状态栏可直接读。</summary>
    public int PendingCount
    {
        get
        {
            lock (_queues) return _queues[0].Count + _queues[1].Count + _queues[2].Count;
        }
    }

    /// <summary>
    /// 时间片统计快照（取证 / 探针用）：<c>over12</c> 是吃掉一帧余量的片数，
    /// 优化前后对比这一项最有意义；<c>dropped</c> 是入队即取消、未占预算的项。
    /// </summary>
    public UiWorkStats Stats
    {
        get
        {
            lock (_queues)
            {
                return new UiWorkStats(_slices, _steps, _cancelled, _dropped, _errors,
                    _budgetHits, _overSlice8, _overSlice12, _lastSliceMs, _maxSliceMs, _overflow);
            }
        }
    }

    /// <summary>
    /// PF3：按来源汇总的长帧归因，按「超 12 ms 片数 → 超预算步数 → 总耗时」降序。
    /// 归因关闭时返回空表。
    /// </summary>
    public IReadOnlyList<UiSourceAttribution> TopSources(int limit = 5)
    {
        lock (_queues)
        {
            if (!SourceAttributionEnabled || _sources.Count == 0) return [];
            var list = new List<UiSourceAttribution>(_sources.Count);
            foreach (var pair in _sources)
            {
                var c = pair.Value;
                list.Add(new UiSourceAttribution(pair.Key, c.Steps, c.OverBudgetSteps, c.Over12Slices, c.TotalMs, c.MaxMs));
            }
            list.Sort(static (a, b) =>
            {
                var byOver12 = b.Over12Slices.CompareTo(a.Over12Slices);
                if (byOver12 != 0) return byOver12;
                var byOver8 = b.OverBudgetSteps.CompareTo(a.OverBudgetSteps);
                if (byOver8 != 0) return byOver8;
                return b.TotalMs.CompareTo(a.TotalMs);
            });
            if (limit > 0 && list.Count > limit) list.RemoveRange(limit, list.Count - limit);
            return list;
        }
    }

    private long OldestAgeSlices()
    {
        var oldest = 0L;
        foreach (var queue in _queues)
        {
            if (queue.Count == 0) continue;
            oldest = Math.Max(oldest, _slices - queue.First!.Value.EnqueuedSlice);
        }
        return oldest;
    }

    private void EnsurePump()
    {
        if (Interlocked.CompareExchange(ref _pumpScheduled, 1, 0) != 0) return;
        try
        {
            _ui.Post(Pump, UiDispatchPriority.Background);
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _pumpScheduled, 0);
            throw;
        }
    }

    private void Pump() => PumpCore(requeue: true);

    /// <summary>
    /// 跑一片：<paramref name="requeue"/> 是真实路径（结束时按需投递下一片）；
    /// 回归路径关掉它，控制台里没有 Dispatcher 可投。
    /// </summary>
    private void PumpCore(bool requeue)
    {
        var slice = Stopwatch.StartNew();
        var ran = 0;
        var attribution = SourceAttributionEnabled;
        if (attribution)
        {
            lock (_queues) _sliceSources.Clear();
        }
        try
        {
            while (true)
            {
                if (slice.Elapsed.TotalMilliseconds >= SliceBudgetMs)
                {
                    // 到预算时仍有工作：这是设计的让出点（budgetHits），不算超预算。
                    _budgetHits++;
                    break;
                }
                if (!TryDequeue(out var work, out var tier, out var aged)) break;
                if (work.Ct.IsCancellationRequested)
                {
                    _cancelled++;
                    continue;
                }
                ran++;
                bool done;
                var stepStarted = attribution ? Stopwatch.GetTimestamp() : 0;
                try
                {
                    done = work.Step();
                }
                catch (Exception ex)
                {
                    // 单项失败不能卡住整条队列；把异常交给该项自己的错误入口（日志 / 会话失败态）。
                    done = true;
                    _errors++;
                    try { work.OnError?.Invoke(ex); } catch (Exception) { /* 错误入口自身失败不递归 */ }
                }
                finally
                {
                    if (attribution) RecordStep(work.Source, stepStarted);
                }
                if (!done) NotifyDropped(Requeue(tier, work, aged)); // 队尾重排：同片内还能轮到，但不独占
            }
        }
        finally
        {
            // 门闩必须在任何退出路径上释放：否则后续更新永远排不进来（表现为静默停流）。
            _lastSliceMs = slice.Elapsed.TotalMilliseconds;
            if (ran > 0) _slices++;
            // 口径分三档，避免把「按预算让出」读成「没超预算」：
            // budgetHits = 到 8 ms 时队列还有活、由本片主动让出；
            // over8      = 片长实际超过 8 ms（含让出点本身与单片内不可中断的单步）；
            // over12     = 片长超过 12 ms，即一帧的余量已被吃掉，属于真实卡顿。
            if (_lastSliceMs > SliceBudgetMs) _overSlice8++;
            if (_lastSliceMs > SliceBudgetMs * 1.5) _overSlice12++;
            _maxSliceMs = Math.Max(_maxSliceMs, _lastSliceMs);
            if (attribution) FinishSliceAttribution();
            _sliceCounter++;
            if (_sliceCounter >= PurgeEverySlices)
            {
                _sliceCounter = 0;
                lock (_queues) PurgeCancelledLocked();
            }
            Interlocked.Exchange(ref _pumpScheduled, 0);
            if (requeue && HasPending) EnsurePump();
        }
    }

    /// <summary>PF3：记录一步的耗时；来源按 <c>COAX_UI_SOURCE_TRACE</c> 开关写表。</summary>
    private void RecordStep(string? source, long startedTimestamp)
    {
        var ms = Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;
        var key = string.IsNullOrEmpty(source) ? "(unlabelled)" : source!;
        lock (_queues)
        {
            var counters = _sources.TryGetValue(key, out var existing)
                ? existing
                : (_sources[key] = new SourceCounters());
            counters.Steps++;
            counters.TotalMs += ms;
            counters.MaxMs = Math.Max(counters.MaxMs, ms);
            if (ms >= SliceBudgetMs) counters.OverBudgetSteps++;
            if (!_sliceSources.Contains(key)) _sliceSources.Add(key);
        }
    }

    /// <summary>PF3：片长超过 12 ms 时，把本片参与过的来源各记一次（同片同源只记一次）。</summary>
    private void FinishSliceAttribution()
    {
        if (_lastSliceMs <= SliceBudgetMs * 1.5) return;
        lock (_queues)
        {
            foreach (var key in _sliceSources)
            {
                if (_sources.TryGetValue(key, out var counters)) counters.Over12Slices++;
            }
            _sliceSources.Clear();
        }
    }

    private bool HasPending
    {
        get
        {
            lock (_queues)
            {
                return _queues[0].Count + _queues[1].Count + _queues[2].Count > 0;
            }
        }
    }

    /// <summary>
    /// 按档位顺序取：高优先级档先于低档；但低档等满老化阈值时插一次队，
    /// 避免后台回放 / 长解析在持续实时流下永远得不到时间片。
    /// </summary>
    private bool TryDequeue(out Work work, out UiWorkTier tier, out bool aged)
    {
        lock (_queues)
        {
            for (var i = _queues.Length - 1; i > 0; i--)
            {
                if (_queues[i].Count == 0) continue;
                if (_slices - _queues[i].First!.Value.EnqueuedSlice < StarvationSlices) continue;
                work = DequeueHeadLocked(i);
                tier = (UiWorkTier)i;
                _steps++;
                aged = true;
                return true;
            }
            for (var i = 0; i < _queues.Length; i++)
            {
                if (_queues[i].Count == 0) continue;
                work = DequeueHeadLocked(i);
                tier = (UiWorkTier)i;
                _steps++;
                aged = false;
                return true;
            }
        }
        work = default;
        tier = UiWorkTier.Background;
        aged = false;
        return false;
    }

    private Work? Requeue(UiWorkTier tier, Work work, bool aged)
    {
        lock (_queues)
        {
            // 队尾重排保留原始入队片号（老化等待时间不能被重置）；
            // 经老化分支插队出队的项在这次执行后重新计时，避免长期低档任务每片都抢占高档。
            var next = aged
                ? work with { EnqueuedSlice = _slices, LastRunSlice = _slices }
                : work with { LastRunSlice = _slices };
            return EnqueueLocked((int)tier, next);
        }
    }

    private static int TierCapacity(int tierIndex) => tierIndex switch
    {
        0 => UserBlockingCapacity,
        1 => UserVisibleCapacity,
        _ => BackgroundCapacity,
    };

    /// <summary>容量满时丢队首（保留最新项），返回被丢弃项供锁外通知调用方。</summary>
    private Work? EnqueueLocked(int tierIndex, Work work)
    {
        var queue = _queues[tierIndex];
        Work? dropped = null;
        if (queue.Count >= TierCapacity(tierIndex) && queue.First is { } head)
        {
            queue.Remove(head);
            dropped = head.Value;
            _overflow++;
        }
        queue.AddLast(work);
        return dropped;
    }

    private static void NotifyDropped(Work? dropped)
    {
        if (dropped is not { } work) return;
        try { work.OnDropped?.Invoke(); }
        catch (Exception) { /* 丢弃通知自身失败不能影响调度 */ }
    }

    private Work DequeueHeadLocked(int tierIndex)
    {
        var node = _queues[tierIndex].First!;
        var work = node.Value;
        _queues[tierIndex].Remove(node);
        return work;
    }

    private void PurgeCancelledLocked()
    {
        for (var i = 0; i < _queues.Length; i++)
        {
            var node = _queues[i].First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Ct.IsCancellationRequested)
                {
                    _queues[i].Remove(node);
                    _cancelled++;
                }
                node = next;
            }
        }
    }

    private sealed class SourceCounters
    {
        public long Steps;
        public long OverBudgetSteps;
        public long Over12Slices;
        public double TotalMs;
        public double MaxMs;
    }

    private readonly record struct Work(
        Func<bool> Step,
        CancellationToken Ct,
        Action<Exception>? OnError,
        long EnqueuedSlice,
        string? Source,
        long LastRunSlice,
        Action? OnDropped);

    private readonly record struct InboundWork(UiWorkTier Tier, Work Work);
}

/// <summary>调度器的累计统计（<see cref="UiWorkScheduler.Stats"/>）。</summary>
public readonly record struct UiWorkStats(
    long Slices,
    long Steps,
    long Cancelled,
    long Dropped,
    long Errors,
    long BudgetHits,
    long OverSlice8,
    long OverSlice12,
    double LastSliceMs,
    double MaxSliceMs,
    long Overflow = 0)
{
    public override string ToString() =>
        $"slices={Slices} steps={Steps} dropped={Dropped} overflow={Overflow} cancelled={Cancelled} errors={Errors} " +
        $"budgetHits={BudgetHits} over8={OverSlice8} over12={OverSlice12} " +
        $"last={LastSliceMs:0.0}ms max={MaxSliceMs:0.0}ms";
}

/// <summary>PF3 的单来源归因：超预算步数 / 超 12 ms 片数 / 累计与峰值耗时。</summary>
public readonly record struct UiSourceAttribution(
    string Source,
    long Steps,
    long OverBudgetSteps,
    long Over12Slices,
    double TotalMs,
    double MaxMs);
