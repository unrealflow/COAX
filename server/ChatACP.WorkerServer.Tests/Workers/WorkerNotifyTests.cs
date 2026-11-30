using ChatACP.WorkerServer.Core;
using Xunit;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// 4) notify：resolveNotifyMode 冲突/非法值；gates 三错；wf: 前缀门；
//    designer+reviewer next 拒绝；Next 链 ok 推进 + 失败 chainAborted。
public class WorkerNotifyTests : IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    public void Dispose() => _h.Dispose();

    // ─── resolveNotifyMode ───

    [Fact]
    public void ResolveNotifyMode_LegacyBoolAlias()
    {
        var argsTrue = new WorkersToolArgs { NotifyPrimaryOnComplete = true };
        Assert.Equal(WorkerNotifyMode.Primary, WorkerService.ResolveNotifyMode(argsTrue, WorkerNotifyMode.None));
        var argsFalse = new WorkersToolArgs { NotifyPrimaryOnComplete = false };
        Assert.Equal(WorkerNotifyMode.None, WorkerService.ResolveNotifyMode(argsFalse, WorkerNotifyMode.Primary));
        var argsNone = new WorkersToolArgs();
        Assert.Equal(WorkerNotifyMode.Next, WorkerService.ResolveNotifyMode(argsNone, WorkerNotifyMode.Next));
    }

    [Fact]
    public void ResolveNotifyMode_ConflictAndInvalid()
    {
        var conflict = new WorkersToolArgs { NotifyMode = "next", NotifyPrimaryOnComplete = true };
        var err = Assert.Throws<WorkerServerException>(() => WorkerService.ResolveNotifyMode(conflict, WorkerNotifyMode.None));
        Assert.Equal(ErrorCodes.NotifyModeConflict, err.Code);

        var consistent = new WorkersToolArgs { NotifyMode = "primary", NotifyPrimaryOnComplete = true };
        Assert.Equal(WorkerNotifyMode.Primary, WorkerService.ResolveNotifyMode(consistent, WorkerNotifyMode.None));

        var invalid = new WorkersToolArgs { NotifyMode = "bogus" };
        var err2 = Assert.Throws<WorkerServerException>(() => WorkerService.ResolveNotifyMode(invalid, WorkerNotifyMode.None));
        Assert.Equal(ErrorCodes.InvalidNotifyMode, err2.Code);
    }

    // ─── gates 三错 ───

    [Fact]
    public async Task Gates_HttpCaller_NotifyMcpOnly()
    {
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.SendAsync(new WorkersToolArgs
            {
                Mode = "send", Duty = WorkerDutyId.Designer, Text = "x", NotifyMode = "primary",
            }, new ToolCallerContext { CallerRole = "primary", CallerChannel = "http", WorkspaceId = TestHarness.WsId }));
        Assert.Equal(ErrorCodes.NotifyMcpOnly, err.Code);
    }

    [Fact]
    public async Task Gates_WorkerCaller_NotifyPrimaryOnly()
    {
        var a = _h.CreateWorker("echo", WorkerDutyId.Designer);
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.SendAsync(new WorkersToolArgs
            {
                Mode = "send", WorkerId = a.WorkerId, Text = "x", NotifyMode = "primary",
            }, _h.WorkerCaller(a.WorkerId)));
        Assert.Equal(ErrorCodes.NotifyPrimaryOnly, err.Code);
    }

    // v3：NOTIFY_NO_PRIMARY = 未配置 NotifyInbox（不再依赖 bridge capability/在线）。
    [Fact]
    public async Task Gates_NoNotifyInbox_NotifyNoPrimary()
    {
        using var noInbox = new TestHarness(TestHarness.BaseAgentsJson, attachInbox: false);
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            noInbox.Service.SendAsync(new WorkersToolArgs
            {
                Mode = "send", Duty = WorkerDutyId.Designer, Text = "x", NotifyMode = "primary",
            }, noInbox.McpPrimary()));
        Assert.Equal(ErrorCodes.NotifyNoPrimary, err.Code);
    }

    [Fact]
    public async Task Gates_NoNotifyInbox_WorkflowNotifyNoPrimary()
    {
        using var noInbox = new TestHarness(TestHarness.BaseAgentsJson, attachInbox: false);
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            noInbox.Service.SendAsync(new WorkersToolArgs
            {
                Mode = "send", Duty = WorkerDutyId.Designer, Text = "x", NotifyMode = "primary",
            }, noInbox.McpPrimary()));
        Assert.Equal(ErrorCodes.NotifyNoPrimary, err.Code);
    }

    // ─── wf: 前缀 / merged duty ───

    [Fact]
    public void SetNotify_WorkflowLabelPrefix_Rejected()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Designer, label: "wf:step-1");
        var err = Assert.Throws<WorkerServerException>(() => _h.Service.SetNotify(w.WorkerId, null, "primary"));
        Assert.Equal(ErrorCodes.NotifyWorkflowNode, err.Code);
        // none 允许（引擎语义）
        _h.Service.SetNotify(w.WorkerId, null, "none");
    }

    [Fact]
    public void SetNotify_InvalidMode_Throws()
    {
        var w = _h.CreateWorker();
        var err = Assert.Throws<WorkerServerException>(() => _h.Service.SetNotify(w.WorkerId, null, "sometimes"));
        Assert.Equal(ErrorCodes.InvalidNotifyMode, err.Code);
    }

    [Fact]
    public void SetNotify_MergedDutyNext_Rejected()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.DesignerReviewer);
        var err = Assert.Throws<WorkerServerException>(() => _h.Service.SetNotify(w.WorkerId, null, "next"));
        Assert.Equal(ErrorCodes.NotifyNextUnsupported, err.Code);
    }

    [Fact]
    public void SetNotify_StickyToggle()
    {
        var w = _h.CreateWorker();
        _h.Service.SetNotify(w.WorkerId, null, "next");
        var sess = _h.Service.Sessions(w.WorkerId).Single();
        Assert.Equal(WorkerNotifyMode.Next, sess.NotifyMode);
        Assert.True(sess.NotifyEnabled);
        // none 清 sticky
        _h.Service.SetNotify(w.WorkerId, null, "none");
        Assert.Equal(WorkerNotifyMode.None, _h.Service.Sessions(w.WorkerId).Single().NotifyMode);
    }

    [Fact]
    public async Task Send_MergedDutyNext_RejectedBeforeDispatch()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.DesignerReviewer);
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.SendAsync(new WorkersToolArgs
            {
                Mode = "send", WorkerId = w.WorkerId, Text = "x", NotifyMode = "next",
            }, _h.McpPrimary()));
        Assert.Equal(ErrorCodes.NotifyNextUnsupported, err.Code);
        Assert.Empty(_h.ManagerForWorker(w.WorkerId).Prompts);
    }

    // ─── Next 链 ───

    [Fact]
    public async Task NextChain_OkAdvances_ThenFallsBackAtMissingReviewer()
    {
        var designer = _h.CreateWorker("echo", WorkerDutyId.Designer);
        var developer = _h.CreateWorker("echo2", WorkerDutyId.Developer);

        var ack = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = designer.WorkerId,
            Text = "design the thing",
            NotifyMode = "next",
        }, _h.McpPrimary());
        Assert.NotNull(ack.Hint); // 异步 + 完成注入

        // designer 完成 → [worker_chain] 链派发给 developer（worker prompt，非 worker_notify）；
        // developer 完成 → reviewer 缺失 → 回退注入 [worker_complete] + nextHop/nextHopError
        var devManager = _h.ManagerForWorker(developer.WorkerId);
        await TestUtil.UntilAsync(() => devManager.Prompts.Count > 0, what: "chain dispatched to developer");
        var chainPrompt = devManager.Prompts[0].Text;
        Assert.StartsWith("[ChatACP Worker · Developer/开发者]", chainPrompt);
        Assert.Contains("[worker_chain]", chainPrompt);
        Assert.Contains($"chainFrom: designer ({designer.WorkerId})", chainPrompt);
        Assert.Contains("exportPath:", chainPrompt); // designer 已导出 → 主通道为路径
        // 链尾回退：注入 [worker_complete] + nextHop + nextHopError（v3 入队 NotifyInbox）
        var texts = await _h.WaitForNotifyTextsAsync(1);
        Assert.StartsWith("[worker_complete]", texts[0]);
        Assert.Contains("chain: designer→developer", texts[0]);
        Assert.Contains("nextHop: reviewer", texts[0]);
        Assert.Contains("nextHopError: PRIMARY_CREATE_LOCKED", texts[0]);
    }

    [Fact]
    public async Task NextChain_UpstreamFailure_InjectsChainAborted()
    {
        var designer = _h.CreateWorker("echo", WorkerDutyId.Designer);
        _h.ManagerForWorker(designer.WorkerId).FailOnPrompt = "boom";

        await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = designer.WorkerId,
            Text = "will fail",
            NotifyMode = "next",
        }, _h.McpPrimary());

        var texts = await _h.WaitForNotifyTextsAsync(1);
        Assert.StartsWith("[worker_complete]", texts[0]);
        Assert.Contains("chainAborted: true", texts[0]);
        Assert.Contains("status: error", texts[0]);
        Assert.Contains("lastError: boom", texts[0]);
        // 不派发下一跳（bridge worker_notify 不再被调用——v3 走 inbox）
        Assert.DoesNotContain(_h.Bridge.Calls, c => c.Tool == "worker_notify");
    }

    [Fact]
    public async Task PrimaryNotify_DefaultMcpPrimarySend_AsyncWithExport()
    {
        var designer = _h.CreateWorker("echo", WorkerDutyId.Designer);
        // MCP primary + bridge 有 worker_notify 能力 → 默认 primary notify（异步）
        var ack = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = designer.WorkerId,
            Text = "hello primary",
        }, _h.McpPrimary());
        Assert.True(ack.Delivered);
        Assert.NotNull(ack.Hint);

        var texts = await _h.WaitForNotifyTextsAsync(1);
        var text = texts[0];
        Assert.StartsWith("[worker_complete]", text);
        Assert.Contains($"workerId: {designer.WorkerId}", text);
        Assert.Contains("duty: designer", text);
        Assert.Contains("agentName: echo", text);
        Assert.Contains("status: idle", text);
        Assert.Contains("ok: true", text);
        Assert.Contains("exportPath:", text);
        Assert.Contains("Read the export file for the full transcript", text);
        Assert.EndsWith("Continue the next step based on this worker result (read the export file if you need details).", text.TrimEnd());
    }

    [Fact]
    public async Task Wait_NotifyOnBusyWorker_RegistersIdempotentCallback()
    {
        var w = _h.CreateWorker();
        var manager = _h.ManagerForWorker(w.WorkerId);
        manager.HangOnPrompt = true;
        await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send", WorkerId = w.WorkerId, Text = "x", Wait = false, NotifyMode = "none",
        }, _h.Panel());
        await TestUtil.UntilAsync(() => _h.Service.Sessions(w.WorkerId).Single().Busy, what: "busy");

        var result = await _h.Service.WaitAsync(new WorkersToolArgs
        {
            Mode = "wait", WorkerId = w.WorkerId, NotifyMode = "primary",
        }, _h.McpPrimary());
        var notifyData = Assert.IsType<WorkerWaitNotifyData>(result);
        Assert.True(notifyData.NotifyRegistered);
        Assert.Null(notifyData.AlreadyRegistered);
        Assert.Equal(WorkerNotifyMode.Primary, notifyData.NotifyMode);

        // 幂等注册：alreadyRegistered:true 且报告已武装的 mode
        var again = Assert.IsType<WorkerWaitNotifyData>(await _h.Service.WaitAsync(new WorkersToolArgs
        {
            Mode = "wait", WorkerId = w.WorkerId, NotifyMode = "primary",
        }, _h.McpPrimary()));
        Assert.True(again.AlreadyRegistered);

        _h.Service.Cancel(w.WorkerId, null);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle");
        manager.HangOnPrompt = false;
    }

    [Fact]
    public async Task Wait_NotifyOnIdleWorker_ReturnsRegisteredFalse()
    {
        var w = _h.CreateWorker();
        var result = await _h.Service.WaitAsync(new WorkersToolArgs
        {
            Mode = "wait", WorkerId = w.WorkerId, NotifyMode = "primary",
        }, _h.McpPrimary());
        var data = Assert.IsType<WorkerWaitData>(result);
        Assert.True(data.NotifyPrimaryOnComplete);
        Assert.False(data.NotifyRegistered);
        Assert.True(data.Waited);
    }
}
