using ChatACP.WorkerServer.Core;
using Xunit;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// 3) send：busy → WORKER_BUSY；WAIT_TIMEOUT 部分快照；panel 通道默认异步；
//    duty 注入 prompt；exportPath 优先（includeMessages 强制）。
public class WorkerSendTests : IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Send_RequiresText()
    {
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.SendAsync(new WorkersToolArgs { Mode = "send", Text = "  " }, _h.McpPrimary()));
        Assert.Equal(ErrorCodes.MissingParam, err.Code);
    }

    [Fact]
    public async Task Send_BusyWorker_RejectedWithWorkerBusy()
    {
        var w = _h.CreateWorker();
        var manager = _h.ManagerForWorker(w.WorkerId);
        manager.HangOnPrompt = true;

        // panel 通道默认 wait:false → 立即回执
        var ack = await _h.Service.SendAsync(new WorkersToolArgs { Mode = "send", WorkerId = w.WorkerId, Text = "turn one" }, _h.Panel());
        Assert.True(ack.Delivered);
        Assert.False(ack.TimedOut);
        await TestUtil.UntilAsync(() => _h.Service.Sessions(w.WorkerId).Single().Busy, what: "busy");

        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.SendAsync(new WorkersToolArgs { Mode = "send", WorkerId = w.WorkerId, Text = "turn two" }, _h.Panel()));
        Assert.Equal(ErrorCodes.WorkerBusy, err.Code);

        _h.Service.Cancel(w.WorkerId, null);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle after cancel");
        manager.HangOnPrompt = false;
    }

    [Fact]
    public async Task Send_WaitTrue_TimesOutWithPartialSnapshot()
    {
        var w = _h.CreateWorker();
        var manager = _h.ManagerForWorker(w.WorkerId);
        manager.HangOnPrompt = true;

        var data = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = w.WorkerId,
            Text = "long task",
            Wait = true,
            TimeoutMs = 100,
            NotifyMode = "none",
        }, _h.McpPrimary());

        Assert.True(data.TimedOut);
        Assert.False(data.Delivered);
        Assert.NotNull(data.Hint);
        Assert.Contains("mode=wait", data.Hint!);

        _h.Service.Cancel(w.WorkerId, null);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle after cancel");
        manager.HangOnPrompt = false;
    }

    [Fact]
    public async Task Send_PanelChannelDefaultsAsync_DutyInjectComposed()
    {
        var w = _h.CreateWorker();
        var data = await _h.Service.SendAsync(
            new WorkersToolArgs { Mode = "send", WorkerId = w.WorkerId, Text = "design me" }, _h.Panel());
        Assert.True(data.Delivered);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "turn done");

        var manager = _h.ManagerForWorker(w.WorkerId);
        var prompt = Assert.Single(manager.Prompts);
        Assert.StartsWith("[ChatACP Worker · Designer/设计师] designer:", prompt.Text);
        Assert.EndsWith("\n\n---\n\ndesign me", prompt.Text);
    }

    [Fact]
    public async Task Send_McpWaitTrue_WaitsAndPrefersExportPath()
    {
        var w = _h.CreateWorker();
        var data = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = w.WorkerId,
            Text = "result please",
            Wait = true,
            NotifyMode = "none",
        }, _h.McpPrimary());
        Assert.True(data.Delivered);
        Assert.False(data.TimedOut);
        // 完成回合已导出 → exportPath 为主通道，transcript 默认省略
        Assert.NotNull(data.ExportPath);
        Assert.True(File.Exists(data.ExportPath));
        Assert.Null(data.Messages);
        Assert.NotNull(data.ResultText);
        Assert.Contains("ok true", data.ResultText);
    }

    [Fact]
    public async Task Send_IncludeMessagesForcesTranscript()
    {
        var w = _h.CreateWorker();
        var data = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = w.WorkerId,
            Text = "with transcript",
            Wait = true,
            NotifyMode = "none",
            IncludeMessages = true,
        }, _h.McpPrimary());
        Assert.NotNull(data.Messages);
        Assert.NotNull(data.AssistantText);
        Assert.StartsWith("echo:", data.AssistantText!);
        // transcript 含 user 回合与 assistant 回复（thought 已被剥离）
        Assert.Contains(data.Messages!, m => m.Role == "user" && m.Text.EndsWith("with transcript"));
        Assert.DoesNotContain(data.Messages!, m => m.Kind == "thought");
    }

    [Fact]
    public async Task Send_WorkerCallerCanSendIdleOtherWorker()
    {
        var a = _h.CreateWorker("echo", WorkerDutyId.Designer);
        var b = _h.CreateWorker("echo2", WorkerDutyId.Reviewer);
        var data = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = a.WorkerId,
            Text = "peer dispatch",
        }, _h.WorkerCaller(b.WorkerId));
        Assert.True(data.Delivered);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(a.WorkerId).Single().Busy, what: "a idle");
    }

    [Fact]
    public async Task Send_WorkerCallerCannotReachOtherWorkspace()
    {
        _h.Registry.Register("ws-2", Path.Combine(_h.TempDir, "ws2"));
        var a = _h.CreateWorker("echo", WorkerDutyId.Designer, label: null); // ws-1
        var b = _h.Service.Create("ws-2", "echo2", WorkerDutyId.Reviewer, null, false, null, "panel");
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.SendAsync(new WorkersToolArgs
            {
                Mode = "send",
                WorkerId = b.WorkerId, // ws-2 的 worker，caller 是 ws-1 的 worker
                Text = "cross",
            }, _h.WorkerCaller(a.WorkerId)));
        Assert.Equal(ErrorCodes.WorkerNotFound, err.Code);
    }

    [Fact]
    public async Task Send_AutoAcquireByDuty_ReusesIdle()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Reviewer);
        var data = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            Duty = WorkerDutyId.Reviewer,
            Text = "review it",
            Wait = true,
            NotifyMode = "none",
        }, _h.McpPrimary());
        Assert.True(data.Reused);
        Assert.Equal(w.WorkerId, data.WorkerId);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle");
    }

    [Fact]
    public async Task Send_CancelActive_KeepsPendingNotifyAndPauses()
    {
        var w = _h.CreateWorker();
        var manager = _h.ManagerForWorker(w.WorkerId);
        manager.HangOnPrompt = true;
        // MCP primary 默认 notify primary（bridge 有 worker_notify 能力）→ 强制异步
        var ack = await _h.Service.SendAsync(
            new WorkersToolArgs { Mode = "send", WorkerId = w.WorkerId, Text = "will be cancelled" }, _h.McpPrimary());
        Assert.NotNull(ack.Hint); // NOTIFY_ASYNC_HINT
        await TestUtil.UntilAsync(() => _h.Service.Sessions(w.WorkerId).Single().NotifyPending == true, what: "notify pending");

        _h.Service.Cancel(w.WorkerId, null);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle after cancel");
        // Cancel 视为暂停：pendingPrimaryNotify 保留、不注入（v3 下 inbox 不应有新通知）
        Assert.True(_h.Service.Sessions(w.WorkerId).Single().NotifyPending);
        Assert.Equal(0, _h.Inbox.PendingCount(null));
        manager.HangOnPrompt = false;
    }

    [Fact]
    public async Task Send_PromptWithToolCallAndThought_RecordsMessages()
    {
        var w = _h.CreateWorker();
        var manager = _h.ManagerForWorker(w.WorkerId);
        manager.EmitThought = "thinking hard";
        manager.EmitToolCalls =
        [
            new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "tool-1",
                ["title"] = "Read",
                ["kind"] = "read",
                ["status"] = "completed",
                ["path"] = @"D:\x\file.cs",
            },
        ];
        var data = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = w.WorkerId,
            Text = "go",
            Wait = true,
            NotifyMode = "none",
        }, _h.McpPrimary());
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle");

        var state = _h.Service.BuildState(w.WorkerId);
        var entry = state.Workers.Single(x => x.WorkerId == w.WorkerId);
        var messages = entry.Messages!;
        Assert.Contains(messages, m => m.Kind == "thought" && m.Text == "thinking hard");
        var tool = messages.Single(m => m.Kind == "tool");
        Assert.Equal("tool-1", tool.Id); // tool_call id → id
        Assert.Equal("completed", tool.Status);
        Assert.Equal(@"D:\x\file.cs", tool.Path);
        Assert.Contains(messages, m => m.Kind == "message" && m.Text.StartsWith("echo:"));
        // usage 里程碑合并（_meta.totalTokens）
        Assert.Equal(1234, entry.Sessions!.Single().Usage!.TotalTokens);
        manager.EmitToolCalls = null;
        manager.EmitThought = null;
    }

    [Fact]
    public async Task Send_PlanUpdate_IsProgressOnly_NoApprovalPending()
    {
        var w = _h.CreateWorker();
        var manager = _h.ManagerForWorker(w.WorkerId);
        manager.EmitToolCalls =
        [
            new JsonObject
            {
                ["sessionUpdate"] = "plan",
                ["entries"] = new JsonArray(
                    new JsonObject { ["content"] = "step one", ["status"] = "pending" },
                    new JsonObject { ["content"] = "step two", ["status"] = "completed" }),
            },
        ];
        await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = w.WorkerId,
            Text = "go",
            Wait = true,
            NotifyMode = "none",
        }, _h.McpPrimary());
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle");

        var state = _h.Service.BuildState(w.WorkerId);
        var plan = state.Workers.Single(x => x.WorkerId == w.WorkerId).Messages!.Single(m => m.Kind == "plan");
        // plan 只做进度展示：文本有内容，但不挂 requested 审批、不发 plan/requested。
        Assert.Contains("step one", plan.Text);
        Assert.Contains("step two", plan.Text);
        Assert.Null(plan.Status);
        Assert.Empty(_h.Sink.PlanRequestedEvents);
        manager.EmitToolCalls = null;
    }

    [Fact]
    public async Task Send_TurnError_SetsLastErrorAndExport()
    {
        var w = _h.CreateWorker();
        var manager = _h.ManagerForWorker(w.WorkerId);
        manager.FailOnPrompt = "boom";
        var data = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = w.WorkerId,
            Text = "x",
            Wait = true,
            NotifyMode = "none",
        }, _h.McpPrimary());
        Assert.Contains("boom", data.ResultText);
        Assert.True(File.Exists(data.ExportPath)); // 失败回合也导出（status: error）
        var md = File.ReadAllText(data.ExportPath!);
        Assert.Contains("status: error", md);
        manager.FailOnPrompt = null;
    }

    [Fact]
    public async Task Send_WithImages_ForwardsImageBlocks()
    {
        var w = _h.CreateWorker();
        var images = new JsonArray(
            new JsonObject { ["data"] = "AAAA", ["mimeType"] = "image/png" },
            new JsonObject { ["dataUrl"] = "data:image/jpeg;base64,BBBB", ["mimeType"] = "image/jpeg" });

        var data = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send",
            WorkerId = w.WorkerId,
            Text = "look at this",
            Images = images,
        }, _h.Panel());
        Assert.True(data.Delivered);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle");

        var manager = _h.ManagerForWorker(w.WorkerId);
        var prompt = Assert.Single(manager.Prompts);
        Assert.EndsWith("\n\n---\n\nlook at this", prompt.Text);
        Assert.Equal(2, manager.PromptImageCount);
    }
}
