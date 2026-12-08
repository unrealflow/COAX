using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Services;

/// <summary>
/// 客户端级额度：进程数与会话内存字节必须同时有界（2026-12-08 内存对照 §4-5）。
/// 每个用例用独立实例，避免共享 <see cref="ProcessBudget.Shared"/> 的静态计数互相污染。
/// </summary>
public sealed class ProcessBudgetTests
{
    [Fact]
    public void ByteReservationBlocksNewLeaseWhenBudgetIsFull()
    {
        var budget = new ProcessBudget { Limit = 10, ByteLimit = 100 };
        Assert.True(budget.TryAcquire(out var first, reservedBytes: 60));
        Assert.Equal(60, budget.ReservedBytes);

        // 60 + 60 > 100：字节不够时失败，且不占进程计数、不增加预留。
        Assert.False(budget.TryAcquire(out var second, reservedBytes: 60));
        Assert.Null(second);
        Assert.Equal(1, budget.Agents);
        Assert.Equal(60, budget.ReservedBytes);

        first!.Dispose();
        Assert.Equal(0, budget.Agents);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void ZeroReservationKeepsProcessOnlyBehaviour()
    {
        var budget = new ProcessBudget { Limit = 2 };
        Assert.True(budget.TryAcquire(out var first));
        Assert.True(budget.TryAcquire(out var second));
        Assert.False(budget.TryAcquire(out var third));
        Assert.Equal(2, budget.Agents);
        Assert.Equal(0, budget.ReservedBytes);

        first!.Dispose();
        second!.Dispose();
    }

    [Fact]
    public void ProcessLimitStillAppliesWhenBytesFit()
    {
        var budget = new ProcessBudget { Limit = 1, ByteLimit = 1000 };
        Assert.True(budget.TryAcquire(out var first, reservedBytes: 10));
        Assert.False(budget.TryAcquire(out var second, reservedBytes: 10));
        Assert.Equal(10, budget.ReservedBytes);
        first!.Dispose();
    }

    [Fact]
    public void HasHeadroomTracksReservationsWithoutMutating()
    {
        var budget = new ProcessBudget { ByteLimit = 100 };
        Assert.True(budget.HasHeadroom(100));

        Assert.True(budget.TryAcquire(out var lease, reservedBytes: 70));
        Assert.False(budget.HasHeadroom(40));
        Assert.True(budget.HasHeadroom(30));
        Assert.Equal(70, budget.ReservedBytes);

        lease!.Dispose();
        Assert.True(budget.HasHeadroom(100));
    }

    [Fact]
    public void UnlimitedByteBudgetAlwaysHasHeadroom()
    {
        var budget = new ProcessBudget { ByteLimit = 0 };
        Assert.True(budget.TryAcquire(out var lease, reservedBytes: 1_000_000));
        Assert.True(budget.HasHeadroom(long.MaxValue / 2));
        lease!.Dispose();
    }

    [Fact]
    public void WorkerLeaseTakesTheSmallerPoolAndGlobalLimit()
    {
        var budget = new ProcessBudget { WorkerLimit = 1 };
        Assert.True(budget.TryAcquireWorker(poolLimit: 4, out var first));
        Assert.False(budget.TryAcquireWorker(poolLimit: 4, out var second));
        Assert.Null(second);
        Assert.Equal(1, budget.Workers);

        first!.Dispose();
        Assert.Equal(0, budget.Workers);
    }

    [Fact]
    public void DescribeReportsBytesAndCounts()
    {
        var budget = new ProcessBudget { Limit = 4, WorkerLimit = 2, ByteLimit = 64 * 1024 * 1024 };
        Assert.True(budget.TryAcquire(out var lease, reservedBytes: 32 * 1024 * 1024));
        var text = budget.Describe();
        Assert.Contains("agents=1/4", text);
        Assert.Contains("bytes=32/64MiB", text);
        lease!.Dispose();
    }

    [Fact]
    public void SessionReservationFitsTheDefaultProcessBudget()
    {
        // 6 个会话 × 32 MiB = 192 MiB，低于默认 256 MiB：缺省配置下字节额度不会先于进程额度打满。
        var budget = new ProcessBudget();
        Assert.Equal(SessionMemoryBudget.ProcessReservedBytes, budget.ByteLimit);
        Assert.True(SessionMemoryBudget.PerSessionReservedBytes * 6 <= budget.ByteLimit);
    }

    [Fact]
    public void ReportedUsageReleasesAndReclaimsByteHeadroom()
    {
        var budget = new ProcessBudget { ByteLimit = 1000 };
        Assert.True(budget.TryAcquire(out var lease, reservedBytes: 400));
        Assert.False(budget.HasHeadroom(700));

        // 实际占用下降：预留跟着降，额度让给新会话。
        lease!.ReportBytes(100);
        Assert.Equal(100, lease.ReservedBytes);
        Assert.Equal(100, budget.ReservedBytes);
        Assert.True(budget.HasHeadroom(900));

        // 实际上报会返回租约授予值：放不下时返回旧预留，调用方据此继续降级。
        var granted = lease.ReportBytes(600);
        Assert.Equal(600, granted);
        Assert.Equal(600, lease.ReservedBytes);
        Assert.Equal(600, budget.ReservedBytes);

        // 放不下时截断：返回当前授予值（小于上报值），不突破客户端硬上限。
        Assert.Equal(600, lease.ReportBytes(5_000));
        Assert.Equal(600, lease.ReservedBytes);
        Assert.Equal(600, budget.ReservedBytes);
        Assert.Equal(1, budget.ByteRejects);

        // 每会话上限同样通过返回值暴露：超出部分不会静默扩大预留。
        lease.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(0, budget.Agents);

        var big = new ProcessBudget { ByteLimit = SessionMemoryBudget.PerSessionReservedBytes * 2 };
        Assert.True(big.TryAcquire(out var clamped, reservedBytes: 0));
        Assert.Equal(SessionMemoryBudget.PerSessionReservedBytes,
            clamped!.ReportBytes(SessionMemoryBudget.PerSessionReservedBytes * 2));
        Assert.Equal(SessionMemoryBudget.PerSessionReservedBytes, clamped.ReservedBytes);
        clamped.Dispose();
        Assert.Equal(0, big.ReservedBytes);
    }

    [Fact]
    public void WorkerLeaseReservesBytesAndRefusesWhenBudgetIsFull()
    {
        // 默认 WorkerReservedBytes 大于字节上限：拒绝起 worker，且不占进程计数。
        var tight = new ProcessBudget { ByteLimit = 1024, WorkerLimit = 4 };
        Assert.False(tight.TryAcquireWorker(poolLimit: 4, out var refused));
        Assert.Null(refused);
        Assert.Equal(0, tight.Workers);
        Assert.Equal(0, tight.ReservedBytes);

        var budget = new ProcessBudget { ByteLimit = SessionMemoryBudget.WorkerReservedBytes + 1 };
        Assert.True(budget.TryAcquireWorker(poolLimit: 4, out var first));
        Assert.Equal(SessionMemoryBudget.WorkerReservedBytes, budget.ReservedBytes);
        Assert.False(budget.TryAcquireWorker(poolLimit: 4, out var second));
        Assert.Null(second);
        first!.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(0, budget.Workers);
    }
}