using System.Diagnostics.Tracing;

namespace Coax.Spike;

/// <summary>
/// 进程生命周期的托管分配事件取证：启用 .NET 运行时提供者的 GC 关键字，
/// 读取 <c>GCAllocationTick_V*</c>（每次累计分配跨过约 100 KB 阈值上报一次，
/// <c>AllocationAmount(64)</c> 是触发该次 tick 的分配量）。
/// 相位快照用于把「读页 + 解析」区间与测试夹具构造 / 巨行正文物化分开。
/// </summary>
internal sealed class AllocationMonitor : EventListener
{
    private static readonly Guid DotnetRuntimeProvider = new("e13c0d23-ccbc-4e12-931b-d9cc2eee27e4");

    private long _lifeMax;
    private long _lifeEvents;
    private long _phaseMax;
    private long _phaseEvents;
    /// <summary>相位起点（event 时间戳口径）。运行时的分配 tick 会异步投递，晚到的旧事件按时间戳剔除。</summary>
    private long _phaseStartTicks;

    public readonly record struct Snapshot(long MaxBytes, long Events);

    /// <summary>进程生命周期内的最大单次分配事件（旁证，含测试夹具）。</summary>
    public Snapshot Lifetime => new(Interlocked.Read(ref _lifeMax), Interlocked.Read(ref _lifeEvents));

    /// <summary>上一次 <see cref="ResetPhase"/> 之后的最大单次分配事件。</summary>
    public Snapshot Phase => new(Interlocked.Read(ref _phaseMax), Interlocked.Read(ref _phaseEvents));

    public void ResetPhase()
    {
        Interlocked.Exchange(ref _phaseStartTicks, DateTime.UtcNow.Ticks);
        Interlocked.Exchange(ref _phaseMax, 0);
        Interlocked.Exchange(ref _phaseEvents, 0);
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Guid == DotnetRuntimeProvider || source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1); // GC 关键字
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName is not { } name || !name.StartsWith("GCAllocationTick", StringComparison.Ordinal)) return;
        if (e.PayloadNames is not { } names || e.Payload is not { } payload) return;

        var amount = 0L;
        for (var i = 0; i < names.Count && i < payload.Count; i++)
        {
            if (names[i] is not ("AllocationAmount" or "AllocationAmount64")) continue;
            var value = payload[i] switch
            {
                long l => l,
                ulong ul => ul > long.MaxValue ? long.MaxValue : (long)ul,
                int n => n,
                uint u => u,
                _ => 0L,
            };
            if (value > amount) amount = value;
        }
        if (amount <= 0) return;

        Bump(ref _lifeMax, amount);
        Interlocked.Increment(ref _lifeEvents);
        // 异步投递的旧事件（相位开始前写入）不计入本相位。
        if (e.TimeStamp.Ticks < Interlocked.Read(ref _phaseStartTicks)) return;
        Bump(ref _phaseMax, amount);
        Interlocked.Increment(ref _phaseEvents);
    }

    private static void Bump(ref long target, long value)
    {
        var seen = Interlocked.Read(ref target);
        while (value > seen)
        {
            var prior = Interlocked.CompareExchange(ref target, value, seen);
            if (prior == seen) break;
            seen = prior;
        }
    }
}
