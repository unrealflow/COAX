using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workers;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// Hub（专属 Primary 会话）语义：
//   - 仅面板可建；每 workspace 至多 1 个，重复创建幂等返回；
//   - send 恒透传原始文本（不注入 duty 提示词）；
//   - 不参与 duty 池（ensure / listIdle / workflow agent 派发均不命中）；
//   - /tool 派生 token 升级 primary 语义在 ToolEndpoint 层（smoke e2e 覆盖）。
// ─────────────────────────────────────────────────────────────────────────────

public sealed class HubTests : IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    [Fact]
    public void Hub_Create_PanelOnly()
    {
        var item = _h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Default, null, false, null,
            "panel", role: "hub");
        Assert.Equal("hub", item.Role);
        Assert.True(item.CanWrite); // hub = primary 语义，恒可写

        // primary / worker 通道不可建 hub
        var ex = Assert.Throws<WorkerServerException>(() =>
            _h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Default, null, false, null,
                "mcp", role: "hub"));
        Assert.Equal(ErrorCodes.ForbiddenMode, ex.Code);
    }

    [Fact]
    public void Hub_Create_Idempotent_PerWorkspace()
    {
        var first = _h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Default, null, false, null,
            "panel", role: "hub");
        var second = _h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Default, null, false, null,
            "panel", role: "hub");
        Assert.Equal(first.WorkerId, second.WorkerId);
        Assert.StartsWith("hub_", first.WorkerId);
    }

    [Fact]
    public async Task Hub_Send_PassesTextThrough_NoDutyInject()
    {
        var hub = _h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Default, null, false, null,
            "panel", role: "hub");
        var worker = _h.CreateWorker("echo", WorkerDutyId.Designer); // 对照组

        await _h.Service.SendAsync(new WorkersToolArgs { WorkerId = hub.WorkerId, Text = "hello hub" },
            _h.Panel());
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(hub.WorkerId).Single().Busy, what: "hub idle");

        // hub：原始文本直达，无 duty 注入前缀
        var hubPrompt = _h.ManagerForWorker(hub.WorkerId).Prompts[0].Text;
        Assert.Equal("hello hub", hubPrompt);

        // 对照：duty worker 有注入前缀
        await _h.Service.SendAsync(new WorkersToolArgs { WorkerId = worker.WorkerId, Text = "hi" },
            _h.Panel());
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(worker.WorkerId).Single().Busy, what: "worker idle");
        var workerPrompt = _h.ManagerForWorker(worker.WorkerId).Prompts[0].Text;
        Assert.NotEqual("hi", workerPrompt);
        Assert.Contains("hi", workerPrompt);
    }

    [Fact]
    public void Hub_NotInDutyPool()
    {
        // 仅存在 hub（duty=designer 占位）→ designer 池为空
        var hub = _h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Default, null, false, null,
            "panel", role: "hub");
        Assert.Empty(_h.Service.ListIdleWorkers(TestHarness.WsId, WorkerDutyId.Designer));

        // ensure(designer) 不匹配 hub（primary 锁定 → PRIMARY_CREATE_LOCKED）
        var ex = Assert.Throws<WorkerServerException>(() => _h.Service.EnsureWorkerAsync(new WorkerService.EnsureOpts
        {
            WorkspaceId = TestHarness.WsId,
            Duty = WorkerDutyId.Designer,
            CallerRole = "primary",
        }).GetAwaiter().GetResult());
        Assert.Equal(ErrorCodes.PrimaryCreateLocked, ex.Code);
    }

    [Fact]
    public async Task Hub_WorkflowAgent_Skips()
    {
        _h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Default, null, false, null,
            "panel", role: "hub");
        var resp = await _h.Service.AgentAsync("wf-hub", "task", WorkerDutyId.Designer,
            null, null, null, null, "", CancellationToken.None);
        Assert.True(resp["skipped"]!.GetValue<bool>()); // hub 不可被 workflow 派发
    }

    [Fact]
    public async Task Hub_StateCarriesRole()
    {
        var hub = _h.Service.Create(TestHarness.WsId, "echo", WorkerDutyId.Default, null, false, null,
            "panel", role: "hub");
        var snap = _h.Service.BuildState(null);
        var entry = snap.Workers.Single(w => w.WorkerId == hub.WorkerId);
        Assert.Equal("hub", entry.Role);
        await Task.CompletedTask;
    }

    public void Dispose() => _h.Dispose();
}
