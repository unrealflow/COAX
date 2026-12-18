using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>自动继续链：最多 3 轮，用户亲自发消息清零（设计文档 §3.6）。</summary>
public sealed class SuperagentAutoContinueTests
{
    [Fact]
    public void Stops_After_Three_Rounds()
    {
        var chain = new SuperagentAutoContinue();
        Assert.Equal(1, chain.TryBegin());
        Assert.Equal(2, chain.TryBegin());
        Assert.Equal(3, chain.TryBegin());
        Assert.Equal(0, chain.TryBegin());
        Assert.False(chain.CanRun);
        Assert.Equal(3, chain.Rounds);
    }

    [Fact]
    public void User_Message_Resets_The_Chain()
    {
        var chain = new SuperagentAutoContinue();
        chain.TryBegin();
        chain.TryBegin();
        chain.OnUserMessage();
        Assert.Equal(0, chain.Rounds);
        Assert.Equal(1, chain.TryBegin());
    }

    [Fact]
    public void Rollback_Only_Returns_The_Matching_Round()
    {
        var chain = new SuperagentAutoContinue();
        var round = chain.TryBegin();
        Assert.Equal(1, round);
        chain.Rollback(round);
        Assert.Equal(0, chain.Rounds);
        Assert.True(chain.CanRun);

        chain.TryBegin();
        chain.TryBegin();
        chain.Rollback(1); // 过期代次：不回退
        Assert.Equal(2, chain.Rounds);
    }

    [Fact]
    public void Reset_Is_Idempotent()
    {
        var chain = new SuperagentAutoContinue();
        chain.Reset();
        Assert.True(chain.CanRun);
        Assert.Equal(0, chain.Rounds);
    }

    [Fact]
    public async Task Concurrent_TryBegin_Stops_At_MaxRounds()
    {
        var chain = new SuperagentAutoContinue();
        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() =>
            {
                gate.Wait();
                return chain.TryBegin();
            }))
            .ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);
        var rounds = results.Where(round => round > 0).OrderBy(round => round).ToArray();
        Assert.Equal([1, 2, 3], rounds);
        Assert.Equal(3, chain.Rounds);
        Assert.False(chain.CanRun);
    }

    [Fact]
    public async Task Concurrent_OnUserMessage_And_TryBegin_Keeps_Count_In_Range()
    {
        var chain = new SuperagentAutoContinue();
        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() =>
            {
                gate.Wait();
                for (var index = 0; index < 200; index++)
                {
                    chain.TryBegin();
                    chain.OnUserMessage();
                    chain.Rollback(chain.Rounds);
                }
            }))
            .ToArray();
        gate.Set();
        await Task.WhenAll(tasks);
        Assert.InRange(chain.Rounds, 0, SuperagentAutoContinue.MaxRounds);
    }
}
