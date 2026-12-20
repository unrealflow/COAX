using Coax.Desktop.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-05：MemoryGuard worker 的 Start / Stop 生命周期与组合根托管。</summary>
[Collection("hibernation-serial")]
public sealed class MemoryGuardStopTests
{
    [Fact]
    public void Stop_Stops_Worker_And_No_Longer_Ticks()
    {
        MemoryGuard.Stop();
        try
        {
            MemoryGuard.Start();
            Assert.True(SpinWait.SpinUntil(() => MemoryGuard.WorkerTicksForTest >= 1, 3000),
                "worker should tick within the 250 ms period");
            Assert.True(MemoryGuard.WorkerRunningForTest);

            MemoryGuard.Stop();

            Assert.False(MemoryGuard.WorkerRunningForTest);
            var ticks = MemoryGuard.WorkerTicksForTest;
            Thread.Sleep(700);
            Assert.Equal(ticks, MemoryGuard.WorkerTicksForTest);
        }
        finally
        {
            MemoryGuard.Stop();
        }
    }

    [Fact]
    public void Start_Stop_Are_Idempotent_And_Restartable()
    {
        MemoryGuard.Stop();
        try
        {
            var before = MemoryGuard.WorkerTicksForTest;
            MemoryGuard.Start();
            MemoryGuard.Start();
            Assert.True(MemoryGuard.WorkerRunningForTest);
            Assert.True(SpinWait.SpinUntil(() => MemoryGuard.WorkerTicksForTest > before, 3000));

            MemoryGuard.Stop();
            MemoryGuard.Stop();
            Assert.False(MemoryGuard.WorkerRunningForTest);

            before = MemoryGuard.WorkerTicksForTest;
            MemoryGuard.Start();
            Assert.True(MemoryGuard.WorkerRunningForTest);
            Assert.True(SpinWait.SpinUntil(() => MemoryGuard.WorkerTicksForTest > before, 3000));
        }
        finally
        {
            MemoryGuard.Stop();
        }
    }

    [Fact]
    public async Task Host_Is_Registered_In_AppServices_And_Stops_Worker()
    {
        using var services = AppServices.Build();
        var host = services.GetRequiredService<MemoryGuardHost>();
        MemoryGuard.Stop();
        try
        {
            host.Start();
            host.Start();
            Assert.True(MemoryGuard.WorkerRunningForTest);
            host.Stop();
            host.Stop();
            Assert.False(MemoryGuard.WorkerRunningForTest);
            host.Start();
            Assert.True(MemoryGuard.WorkerRunningForTest);
        }
        finally
        {
            await host.DisposeAsync();
        }
        Assert.False(MemoryGuard.WorkerRunningForTest);
    }
}
