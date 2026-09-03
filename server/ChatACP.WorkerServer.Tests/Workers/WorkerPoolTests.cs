using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workers;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Workers;

// 2) ensureWorker 复用策略 5 条 + DEVELOPER_LIMIT + maxWorkers LRU 回收
//    （经 internal EnsureWorkerAsync 驱动，caller=primary/panel）。
public class WorkerPoolTests : IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Reuse_IdleSameDuty_PreferSameAgent()
    {
        var a = _h.CreateWorker("echo", WorkerDutyId.Designer);
        var b = _h.CreateWorker("echo2", WorkerDutyId.Designer);

        var r1 = await _h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
        {
            WorkspaceId = TestHarness.WsId,
            Duty = WorkerDutyId.Designer,
            AgentName = "echo2",
            CallerRole = "primary",
        });
        Assert.True(r1.Reused);
        Assert.Equal(b.WorkerId, r1.Slot.WorkerId);

        var r2 = await _h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
        {
            WorkspaceId = TestHarness.WsId,
            Duty = WorkerDutyId.Designer,
            CallerRole = "worker", // 不指定 agentName → 仍复用 idle
        });
        Assert.True(r2.Reused);
        Assert.Equal(2, _h.Factory.Created.Count); // 零 spawn
    }

    [Fact]
    public async Task Reuse_AllBusy_ThrowsWorkerBusy()
    {
        _h.CreateWorker("echo", WorkerDutyId.Designer);
        var workerId = _h.Service.BuildState(null).Workers.Single(w => w.Duty == WorkerDutyId.Designer).WorkerId;
        var manager = _h.ManagerForWorker(workerId);
        manager.HangOnPrompt = true;
        var send = _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = workerId,
            Text = "task one",
            Wait = false,
            NotifyMode = "none",
        }, _h.Panel());
        await TestUtil.UntilAsync(() => _h.Service.Sessions(workerId).Single().Busy, what: "session busy");

        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
            {
                WorkspaceId = TestHarness.WsId,
                Duty = WorkerDutyId.Designer,
                CallerRole = "primary",
            }));
        Assert.Equal(ErrorCodes.WorkerBusy, err.Code);

        _h.Service.Cancel(workerId, null);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(workerId).Single().Busy, what: "session idle after cancel");
        manager.HangOnPrompt = false;
    }

    [Fact]
    public async Task PrimaryLocked_NoMatch_ThrowsPrimaryCreateLocked()
    {
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
            {
                WorkspaceId = TestHarness.WsId,
                Duty = WorkerDutyId.Reviewer,
                CallerRole = "primary",
            }));
        Assert.Equal(ErrorCodes.PrimaryCreateLocked, err.Code);
        Assert.Contains("no existing worker for duty=reviewer", err.Message);
    }

    [Fact]
    public async Task Panel_NoAgentName_ThrowsMissingParam()
    {
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
            {
                WorkspaceId = TestHarness.WsId,
                Duty = WorkerDutyId.Reviewer,
                CallerRole = "panel",
            }));
        Assert.Equal(ErrorCodes.MissingParam, err.Code);
    }

    [Fact]
    public async Task DeveloperLimit_GlobalAcrossPools()
    {
        _h.CreateWorker("echo", WorkerDutyId.Developer);
        // 现有 developer 处于 idle → 直接复用（不触顶）；forceNew 才会走到上限校验
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
            {
                WorkspaceId = TestHarness.WsId,
                Duty = WorkerDutyId.Developer,
                AgentName = "echo2",
                ForceNew = true,
                CallerRole = "panel",
            }));
        Assert.Equal(ErrorCodes.DeveloperLimit, err.Code);
    }

    [Fact]
    public async Task MaxWorkers_CapRecyclesLruIdleOtherDuty()
    {
        var json = TestHarness.BaseAgentsJson.Replace("\"maxWorkers\": 0", "\"maxWorkers\": 1");
        using var h = new TestHarness(json);
        var designer = h.CreateWorker("echo", WorkerDutyId.Designer);

        var result = await h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
        {
            WorkspaceId = TestHarness.WsId,
            Duty = WorkerDutyId.Reviewer,
            AgentName = "echo",
            CallerRole = "panel",
        });
        Assert.False(result.Reused);
        Assert.True(result.Recycled);
        Assert.Equal(WorkerDutyId.Reviewer, result.Slot.Duty);
        // 旧 designer 已被回收
        var workers = h.Service.BuildState(null).Workers;
        Assert.Single(workers);
        Assert.Equal(WorkerDutyId.Reviewer, workers[0].Duty);
    }

    [Fact]
    public async Task MaxWorkers_CapAllBusy_ThrowsAllBusy()
    {
        var json = TestHarness.BaseAgentsJson.Replace("\"maxWorkers\": 0", "\"maxWorkers\": 1");
        using var h = new TestHarness(json);
        var designer = h.CreateWorker("echo", WorkerDutyId.Designer);
        var manager = h.ManagerForWorker(designer.WorkerId);
        manager.HangOnPrompt = true;
        await h.Service.SendAsync(new WorkersToolArgs { Mode = "send", WorkerId = designer.WorkerId, Text = "x", Wait = false, NotifyMode = "none" }, h.Panel());
        await TestUtil.UntilAsync(() => h.Service.Sessions(designer.WorkerId).Single().Busy, what: "busy");

        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
            {
                WorkspaceId = TestHarness.WsId,
                Duty = WorkerDutyId.Reviewer,
                AgentName = "echo",
                CallerRole = "panel",
            }));
        Assert.Equal(ErrorCodes.AllBusy, err.Code);

        h.Service.Cancel(designer.WorkerId, null);
    }

    [Fact]
    public async Task Create_AtCap_ThrowsMaxWorkers()
    {
        var json = TestHarness.BaseAgentsJson.Replace("\"maxWorkers\": 0", "\"maxWorkers\": 1");
        using var h = new TestHarness(json);
        h.CreateWorker("echo", WorkerDutyId.Designer);
        var err = Assert.Throws<WorkerServerException>(() =>
            h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Reviewer, null, false, null, "panel"));
        Assert.Equal(ErrorCodes.MaxWorkers, err.Code);
    }

    [Fact]
    public async Task Create_UnknownAgent_ThrowsUnknownAgent()
    {
        var err = Assert.Throws<WorkerServerException>(() =>
            _h.Service.Create(TestHarness.WsId, "no-such-agent", WorkerDutyId.Designer, null, false, null, "panel"));
        Assert.Equal(ErrorCodes.UnknownAgent, err.Code);
    }

    [Fact]
    public async Task Create_PanelWritesLastUsed_McpDoesNot()
    {
        _h.CreateWorker("echo", WorkerDutyId.Designer); // panel → 写
        var lastUsed = _h.Config.GetLastUsed();
        Assert.NotNull(lastUsed);
        Assert.Equal("echo", lastUsed!["designer"]?["agentName"]?.GetValue<string>());

        // ensureWorker panel path also writes lastUsed
        await _h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
        {
            WorkspaceId = TestHarness.WsId,
            Duty = WorkerDutyId.Reviewer,
            AgentName = "echo2",
            CallerRole = "panel",
        });
        Assert.Equal("echo2", _h.Config.GetLastUsed()!["reviewer"]?["agentName"]?.GetValue<string>());
    }
}
