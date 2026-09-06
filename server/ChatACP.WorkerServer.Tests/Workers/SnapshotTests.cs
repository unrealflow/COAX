using ChatACP.WorkerServer.Core;
using Xunit;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// 8) snapshot：messagesRevision 单调、tail 200 窗口（当前回合完整保护）、BuildState
//    Pending / messagesOmitted / lastUsed restore 幂等。
public class SnapshotTests : IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    public void Dispose() => _h.Dispose();

    [Fact]
    public void UiMessages_Limit_KeepsCurrentTurnWhole()
    {
        var all = new List<WorkerMessageRecord>();
        for (var i = 0; i < 300; i++)
        {
            all.Add(new WorkerMessageRecord { Id = $"m{i}", Role = i % 50 == 0 ? "user" : "assistant", Text = $"m{i}" });
        }
        var (limited, truncated) = UiMessages.Limit(all, UiMessages.MaxUiSessionMessages);
        Assert.True(truncated);
        Assert.True(limited.Count <= UiMessages.MaxUiSessionMessages);
        // 当前回合（最后一个 user 及之后）完整保留
        var lastUserId = all.Last(m => m.Role == "user").Id;
        var lastUserIdx = limited.FindIndex(m => m.Id == lastUserId);
        Assert.True(lastUserIdx >= 0);
        Assert.Equal(all.Count - all.FindIndex(m => m.Id == lastUserId), limited.Count - lastUserIdx);
        Assert.Equal($"m{all.Count - 1}", limited[^1].Id);
    }

    [Fact]
    public void UiMessages_Limit_NoUserBoundary()
    {
        var all = Enumerable.Range(0, 250)
            .Select(i => new WorkerMessageRecord { Id = $"t{i}", Role = "assistant", Text = "x" })
            .ToList();
        var (limited, truncated) = UiMessages.Limit(all, 200);
        Assert.True(truncated);
        Assert.Equal(200, limited.Count);
        Assert.Equal("t249", limited[^1].Id);
    }

    [Fact]
    public void UiMessages_Limit_SmallCollectionUntouched()
    {
        var all = new List<WorkerMessageRecord> { new() { Id = "a", Role = "user", Text = "a" } };
        var (limited, truncated) = UiMessages.Limit(all, 200);
        Assert.False(truncated);
        Assert.Single(limited);
    }

    [Fact]
    public async Task BuildState_MessagesRevisionMonotonic_AndSelectionProjection()
    {
        var w1 = _h.CreateWorker("echo", WorkerDutyId.Designer);
        var w2 = _h.CreateWorker("echo2", WorkerDutyId.Reviewer);

        await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send", WorkerId = w1.WorkerId, Text = "turn 1", Wait = true, NotifyMode = "none",
        }, _h.McpPrimary());
        var rev1 = _h.Service.BuildState(w1.WorkerId).Workers.Single(x => x.WorkerId == w1.WorkerId).MessagesRevision!.Value;

        await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send", WorkerId = w1.WorkerId, Text = "turn 2", Wait = true, NotifyMode = "none",
        }, _h.McpPrimary());
        var state = _h.Service.BuildState(w1.WorkerId);
        var entry1 = state.Workers.Single(x => x.WorkerId == w1.WorkerId);
        var entry2 = state.Workers.Single(x => x.WorkerId == w2.WorkerId);
        Assert.True(entry1.MessagesRevision! > rev1, "messagesRevision must be monotonic");
        // 选中者带 messages；未选中者省略（messagesOmitted:true）
        Assert.NotNull(entry1.Messages);
        Assert.Null(entry2.Messages);
        Assert.True(entry2.MessagesOmitted);
        // 两回合都可见（tail 窗口）
        Assert.Contains(entry1.Messages!, m => m.Role == "user" && m.Text.Contains("turn 1"));
        Assert.Contains(entry1.Messages!, m => m.Role == "user" && m.Text.Contains("turn 2"));
    }

    [Fact]
    public async Task BuildState_SurfacesAvailableCommands_FromUpdate()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Designer);
        var manager = _h.ManagerForWorker(w.WorkerId);
        manager.EmitCommands =
        [
            new AgentCommandInfo { Name = "compact", Description = "压缩上下文" },
            new AgentCommandInfo { Name = "review" },
        ];

        await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send", WorkerId = w.WorkerId, Text = "announce commands", Wait = true, NotifyMode = "none",
        }, _h.McpPrimary());

        var entry = _h.Service.BuildState(w.WorkerId).Workers.Single(x => x.WorkerId == w.WorkerId);
        Assert.NotNull(entry.AvailableCommands);
        Assert.Equal(2, entry.AvailableCommands!.Count);
        Assert.Equal("compact", entry.AvailableCommands[0].Name);
        Assert.Equal("压缩上下文", entry.AvailableCommands[0].Description);
        Assert.Null(entry.AvailableCommands[1].Description);
    }

    [Fact]
    public void BuildState_ContainsWorkspacesConfigDutiesAndPending()
    {
        var state = _h.Service.BuildState(null);
        Assert.Single(state.Workspaces);
        Assert.Equal(TestHarness.WsId, state.Workspaces[0].WorkspaceId);
        Assert.True(state.Config.Enabled);
        Assert.Equal(4, state.Duties.Count);
        Assert.Equal(WorkerDutyId.Designer, state.DefaultDuty);
        Assert.True(state.PrimaryCreateLocked);
        Assert.True(state.UiPumpEnabled);
        Assert.Empty(state.Spectators); // server 版 spectator 恒空
        Assert.Contains(state.AgentNames, n => n.Name == "echo");
        Assert.NotNull(state.Pending);
        Assert.Equal(200000, state.ContextWindow);
    }

    [Fact]
    public async Task BuildState_PendingPermissionSurfaces_AndRespondUnblocksTurn()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Designer);
        _h.ManagerForWorker(w.WorkerId).RequestPermissionOnPrompt = true;
        _h.Service.SetSelection("conn-1", w.WorkerId); // 面板连接（首个连接补发 pending）

        var ack = await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send", WorkerId = w.WorkerId, Text = "needs approval", Wait = false, NotifyMode = "none",
        }, _h.Panel());
        Assert.True(ack.Delivered);

        PendingPermissionInfo? info = null;
        await TestUtil.UntilAsync(() =>
        {
            info = _h.Sink.PermissionRequestedEvents.FirstOrDefault();
            return info is not null;
        }, what: "permission requested event");

        var state = _h.Service.BuildState(w.WorkerId);
        var pending = Assert.Single(state.Pending.Permissions);
        Assert.Equal("fs/write_text_file", pending.ToolName);
        Assert.Equal(w.WorkerId, pending.WorkerId);
        Assert.Equal(2, pending.Options.Count);
        Assert.True(_h.Service.Sessions(w.WorkerId).Single().PendingPermission);
        Assert.True(state.Workers.Single(x => x.WorkerId == w.WorkerId).PendingPermission);
        Assert.Equal(1, state.PendingPermissionCount);

        // respond → turn 继续 → 完成
        Assert.True(_h.Service.PermissionRespond(pending.RequestId, "allow-once"));
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle after approve");
        Assert.Contains(_h.ManagerForWorker(w.WorkerId).Prompts, p => p.Text.Contains("needs approval"));
    }

    [Fact]
    public void Permission_AllowAllPolicy_AutoApprovesWithoutPending()
    {
        var json = TestHarness.BaseAgentsJson.Replace(
            "\"echo\": { \"command\": \"node\", \"args\": [\"echo.mjs\"] }",
            "\"echo\": { \"command\": \"node\", \"args\": [\"echo.mjs\"], \"approvalMode\": \"auto\" }");
        using var h = new TestHarness(json);
        var w = h.CreateWorker("echo", WorkerDutyId.Designer);
        h.ManagerForWorker(w.WorkerId).RequestPermissionOnPrompt = true;

        var data = h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send", WorkerId = w.WorkerId, Text = "auto approved", Wait = true, NotifyMode = "none",
        }, h.McpPrimary()).GetAwaiter().GetResult();

        Assert.True(data.Delivered);
        Assert.Empty(h.Sink.PermissionRequestedEvents); // allowAll → 直接首个 allow 选项
    }

    [Fact]
    public async Task RestoreLastUsed_OncePerWorkspace_OnlyWhenPoolEmpty()
    {
        using var h = NewRestoreHarness();
        h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", "echo:designer", null);

        // 首次 BuildState → 触发 restore（fire-and-forget）→ designer worker 被拉起
        _ = h.Service.BuildState(null);
        await TestUtil.UntilAsync(() => h.Service.BuildState(null).Workers.Count == 1, what: "restored worker appears");
        var restored = h.Service.BuildState(null).Workers[0];
        Assert.Equal(WorkerDutyId.Designer, restored.Duty);
        Assert.Equal("echo", restored.AgentName);
        Assert.Equal("echo:designer", restored.Label);

        // 同一 workspace 生命周期内只 restore 一次（池非空后不再拉起）
        h.Service.Stop(restored.WorkerId, force: false);
        await TestUtil.UntilAsync(() => h.Service.BuildState(null).Workers.Count == 0, what: "pool empty after stop");
        await Task.Delay(300);
        Assert.Empty(h.Service.BuildState(null).Workers);
    }

    [Fact]
    public async Task RestoreLastUsed_DoesNotSpawnOnLaterWorkspaceRegister()
    {
        using var h = NewRestoreHarness();
        h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", "echo:designer", null);
        _ = h.Service.BuildState(null);
        await TestUtil.UntilAsync(() => h.Service.BuildState(null).Workers.Count == 1, what: "initial restore");

        var extraPath = Path.Combine(h.TempDir, "ws2");
        Directory.CreateDirectory(extraPath);
        h.Registry.Register("ws-2", extraPath);
        _ = h.Service.BuildState(null);
        await Task.Delay(400);
        Assert.DoesNotContain(h.Service.BuildState(null).Workers, w => w.WorkspaceId == "ws-2");
    }

    [Fact]
    public async Task RestoreLastUsed_OffByDefault()
    {
        _h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", "echo:designer", null);
        _ = _h.Service.BuildState(null);
        await Task.Delay(400);
        Assert.Empty(_h.Service.BuildState(null).Workers);
    }

    private static TestHarness NewRestoreHarness()
    {
        var json = TestHarness.BaseAgentsJson.Replace(
            "\"dirtyFilePolicy\": \"confirm\"",
            "\"dirtyFilePolicy\": \"confirm\", \"restoreLastUsedOnOpen\": true");
        return new TestHarness(json);
    }

    [Fact]
    public void SetSelection_FirstConnectionFlushesPending()
    {
        var w = _h.CreateWorker();
        // 直接塞一个 pending（模拟面板未连接时挂起的请求）
        var h = _h;
        var manager = h.ManagerForWorker(w.WorkerId);
        manager.RequestPermissionOnPrompt = true;
        _ = h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send", WorkerId = w.WorkerId, Text = "x", Wait = false, NotifyMode = "none",
        }, h.Panel());
        // 无连接 → 无事件，请求挂起
        TestUtil.UntilAsync(() => h.Service.BuildState(null).Pending.Permissions.Count == 1, what: "pending registered").GetAwaiter().GetResult();
        Assert.Empty(h.Sink.PermissionRequestedEvents);

        h.Service.SetSelection("conn-A", w.WorkerId); // 首个面板连接 → 补发
        Assert.Single(h.Sink.PermissionRequestedEvents);
        // 二次 SetSelection 不重复补发
        h.Service.SetSelection("conn-A", w.WorkerId);
        Assert.Single(h.Sink.PermissionRequestedEvents);

        h.Service.PermissionRespond(h.Service.BuildState(null).Pending.Permissions[0].RequestId, "allow-once");
        TestUtil.UntilAsync(() => !h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle").GetAwaiter().GetResult();
    }

    [Fact]
    public async Task GetSelection_RoundTrips()
    {
        var w = _h.CreateWorker();
        _h.Service.SetSelection("conn-1", w.WorkerId);
        Assert.Equal(w.WorkerId, _h.Service.GetSelection("conn-1"));
        _h.Service.SetSelection("conn-1", null);
        Assert.Null(_h.Service.GetSelection("conn-1"));
        Assert.Null(_h.Service.GetSelection("unknown-conn"));
        await Task.CompletedTask;
    }
}
