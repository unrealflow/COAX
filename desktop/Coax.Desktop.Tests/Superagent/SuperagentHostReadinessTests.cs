using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 未进过 Super 页（预热没跑）时直接发送：会话必须在回合前拉起独立进程，
/// 而不是把「还没启动」误报成「子进程不支持 agent.turn（协议 ?）」。
/// </summary>
[Collection("SuperagentHostProcess")]
public sealed class SuperagentHostReadinessTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _storeRoot;

    public SuperagentHostReadinessTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _workspace = Path.Combine(Path.GetTempPath(), "coax-superagent-host-ws-" + id);
        _storeRoot = Path.Combine(Path.GetTempPath(), "coax-superagent-host-store-" + id);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        SuperagentHostProcess.ResolveExePathOverride = null;
        try { Directory.Delete(_workspace, true); } catch (Exception) { }
        try { Directory.Delete(_storeRoot, true); } catch (Exception) { }
    }

    [Fact]
    public async Task Turn_Ensures_Host_When_Not_Prewarmed()
    {
        var (runtime, session, calls) = CreateSession(() => Task.FromResult(new SuperagentHostInfo(
            "1.0.0", "test-build", 2, ["chat.complete", "chat.stream"], 4242, "fake")));

        Assert.False(runtime.Busy);
        Assert.True(await session.SendAsync("你好"));

        Assert.Equal(1, calls.Value);
        // 能力不足时按真实协议号报错，不再出现「协议 ?」。
        Assert.Contains(runtime.Rows, row => row is SystemRow system &&
            system.Text.Contains("未提供 agent.turn（协议 2）"));
    }

    [Fact]
    public async Task Turn_Reports_Real_Start_Failure()
    {
        var (runtime, session, calls) = CreateSession(() => throw new SuperagentHostException(
            SuperagentHostFailureKind.HandshakeFailed, "子进程握手超时（15000 ms）"));

        Assert.True(await session.SendAsync("你好"));

        Assert.Equal(1, calls.Value);
        Assert.Contains(runtime.Rows, row => row is SystemRow system &&
            system.Text.Contains("HandshakeFailed") && system.Text.Contains("握手超时"));
    }

    private (SessionRuntime Runtime, SuperagentSession Session, Counter Calls) CreateSession(
        Func<Task<SuperagentHostInfo>> ensureHost)
    {
        // 单测环境没有发布产物：让「二进制可定位」判定通过，真实启动由注入的 ensureHost 取代。
        SuperagentHostProcess.ResolveExePathOverride = () => "fake\\Coax.SuperAgent.exe";
        var calls = new Counter();
        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var model = new SuperagentModel("key-host", "注入模型", "model-host", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model], ensureHost: _ =>
            {
                calls.Value++;
                return ensureHost();
            });
        return (runtime, session, calls);
    }

    private sealed class Counter
    {
        public int Value;
    }
}
