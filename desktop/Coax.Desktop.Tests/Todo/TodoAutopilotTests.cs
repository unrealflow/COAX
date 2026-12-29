using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>
/// 调度器判定（设计文档 §7.2 / §19）：空闲闸门、互斥让位、认领与会话、续跑、停机闸、脏工作区、D1 连续消费。
/// 用假时钟 / 假用户活动 / 假宿主机，不碰真 agent 与真 git。
/// </summary>
public sealed class TodoAutopilotTests : IDisposable
{
    private readonly string _dir;
    private readonly TodoStore _store;
    private readonly FakeProbe _probe = new();
    private readonly FakeHost _host = new();
    private readonly FakeClock _clock = new();
    private readonly TodoSettings _settings;

    public TodoAutopilotTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "coax-todo-auto-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _settings = TodoSettings.Default with
        {
            Enabled = true,
            IdleMinutes = 30,
            TickSeconds = 10,
            MaxTurnsPerTodo = 4,
            MaxVerificationFailures = 2,
            MaxTodosPerShift = 20,
            AllowDirtyStart = false,
            AllowHostRerunCommands = true,
        };
        _store = new TodoStore(_dir, () => _settings);
        _probe.Idle = TimeSpan.FromMinutes(45);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { /* 临时目录被占用 */ }
    }

    private TodoAutopilot NewAutopilot() =>
        new(_dir, _store, _probe, _host, () => _settings, _clock);

    private string AddItem(string title = "登录页 Safari 白屏", int order = 0)
    {
        _store.AddTodo(title, "正文", null, null, order, TodoOrigin.Manual, out var created, out var error);
        Assert.Null(error);
        return created!.Id;
    }

    [Fact]
    public void AppendCheckTool_Rejects_Command_Check_And_Accepts_FileCheck()
    {
        var id = AddItem();
        Assert.NotNull(_store.Claim(id, out _));
        var autopilot = NewAutopilot();

        var denied = autopilot.AppendCheckTool(id, new TodoCheck
        {
            Kind = TodoCheckKind.Command,
            Command = "echo pwned",
        });
        Assert.False(denied["ok"]!.GetValue<bool>());
        Assert.Equal("TODO_PERMISSION_REQUIRED", denied["error"]!.GetValue<string>());
        Assert.Empty(_store.Get(id)!.Checks);

        var allowed = autopilot.AppendCheckTool(id, new TodoCheck
        {
            Kind = TodoCheckKind.FileContains,
            Path = "a.txt",
            Pattern = "ok",
        });
        Assert.True(allowed["ok"]!.GetValue<bool>());
        Assert.Single(_store.Get(id)!.Checks);
    }

    [Fact]
    public async Task Idle_Below_Threshold_Does_Not_Start_Anything()
    {
        AddItem();
        _probe.Idle = TimeSpan.FromMinutes(5);
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        Assert.Equal(TodoAutopilotPhase.WaitingForIdle, autopilot.Snapshot().Phase);
        Assert.Empty(_host.Sessions);
        Assert.Equal(TodoStatus.Pending, _store.Load().Items[0].Status);
    }

    [Fact]
    public async Task Other_Execution_Body_Busy_Yields_Without_Claiming()
    {
        AddItem();
        _host.Busy = (true, "会话回合进行中");
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        Assert.Equal(TodoAutopilotPhase.WaitingForWorkspace, autopilot.Snapshot().Phase);
        Assert.Empty(_host.Sessions);
        Assert.Equal(TodoStatus.Pending, _store.Load().Items[0].Status);
    }

    [Fact]
    public async Task Takeover_Creates_Dedicated_Session_And_Sends_Kickoff()
    {
        var id = AddItem();
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        var session = Assert.Single(_host.Sessions);
        Assert.StartsWith("[TODO] ", session.Request.Title, StringComparison.Ordinal);
        Assert.NotEmpty(_host.Turns);
        Assert.All(_host.Turns, t => Assert.Equal(session.Created.LocalId, t.LocalId));
        Assert.Contains("todo_complete", _host.Turns[0].Prompt);
        var item = _store.Get(id)!;
        Assert.NotEqual(TodoStatus.Pending, item.Status);
        Assert.Equal(session.Created.LocalId, item.LocalSessionId);
        Assert.True(item.Attempts >= 1);
    }

    [Fact]
    public async Task Continue_Turns_Reuse_The_Same_Session_And_Respect_Max_Turns()
    {
        var id = AddItem();
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings with { MaxTurnsPerTodo = 2 });
        Assert.Single(_host.Sessions);
        Assert.Equal(2, _host.Turns.Count);
        Assert.All(_host.Turns, t => Assert.Equal(_host.Turns[0].LocalId, t.LocalId));
        var item = _store.Get(id)!;
        Assert.Equal(TodoStatus.Blocked, item.Status);
        Assert.Equal(2, item.Attempts);
    }

    [Fact]
    public async Task Primary_Busy_Turn_Is_A_Yield_Not_A_Failure()
    {
        var id = AddItem();
        _host.AlwaysBusy = true;
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        var item = _store.Get(id)!;
        Assert.Equal(0, item.Attempts);
        Assert.Equal(TodoStatus.Running, item.Status);
        Assert.Equal(TodoAutopilotPhase.WaitingForWorkspace, autopilot.Snapshot().Phase);
        Assert.Equal(0, item.VerificationFailures);
    }

    [Fact]
    public async Task Dirty_Workspace_Refuses_Without_Changing_Todo_State()
    {
        var id = AddItem();
        _host.Git = new TodoGitState(true, "head", "main", 2, " M a.cs");
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        var item = _store.Get(id)!;
        Assert.Equal(TodoStatus.Pending, item.Status);
        Assert.Equal(0, item.Attempts);
        Assert.Equal(TodoAutopilotPhase.WaitingForWorkspace, autopilot.Snapshot().Phase);
        Assert.Empty(_host.Sessions);
        Assert.Contains(_store.RecentEvents(20), e => e.Kind == "autopilot.refused");
    }

    [Fact]
    public async Task Dirty_Workspace_Allows_Takeover_When_Configured()
    {
        var id = AddItem();
        _host.Git = new TodoGitState(true, "head", "main", 2, " M a.cs");
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings with { AllowDirtyStart = true, MaxTurnsPerTodo = 1 });
        var item = _store.Get(id)!;
        Assert.True(item.DirtyAtStart);
        Assert.NotEmpty(_host.Sessions);
    }

    [Fact]
    public async Task Blocked_Item_Does_Not_Block_The_Queue_Head()
    {
        var blocked = AddItem("卡住的一项", 0);
        _store.Claim(blocked, out _);
        _store.Block(blocked, "需要人介入", "agent");
        var next = AddItem("可做的一项", 1);
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings with { MaxTurnsPerTodo = 1 });
        var session = Assert.Single(_host.Sessions);
        Assert.Contains("可做的一项", session.Request.Title);
        Assert.Equal(TodoStatus.Blocked, _store.Get(blocked)!.Status);
        Assert.NotEqual(TodoStatus.Pending, _store.Get(next)!.Status);
    }

    [Fact]
    public async Task Evidence_Rejection_Keeps_Item_Running_And_Blocks_After_Limit()
    {
        var id = AddItem();
        var autopilot = NewAutopilot();
        _host.OnTurn = async (localId, label, prompt) =>
        {
            var result = await autopilot.CompleteToolAsync(id, "done", null,
                [new TodoEvidence { Kind = TodoEvidenceKind.File, Path = "missing.txt" }], CancellationToken.None);
            Assert.False((bool)result["ok"]!);
        };
        await autopilot.TickOnceAsync(_settings with { MaxTurnsPerTodo = 4 });
        var item = _store.Get(id)!;
        Assert.Equal(TodoStatus.Blocked, item.Status);
        Assert.Contains("Evidence", item.BlockedReason ?? "");
        Assert.True(item.VerificationFailures >= 2);
    }

    [Fact]
    public async Task Verified_Completion_Starts_Next_Todo_In_A_New_Session()
    {
        var file = Path.Combine(_dir, "done.txt");
        var first = AddItem("第一项", 0);
        var second = AddItem("第二项", 1);
        var third = AddItem("第三项", 2);
        var autopilot = NewAutopilot();
        _host.OnTurn = async (localId, label, prompt) =>
        {
            var current = _store.CurrentRunning();
            if (current is null) return;
            var path = "done-" + current.Id + ".txt";
            await File.WriteAllTextAsync(Path.Combine(_dir, path), "ok");
            await autopilot.CompleteToolAsync(current.Id, "完成", "交接", [new TodoEvidence
            {
                Kind = TodoEvidenceKind.File,
                Path = path,
            }], CancellationToken.None);
        };
        await autopilot.TickOnceAsync(_settings);
        // 执行会话只能提交申请：三条都停在待验证，不会自报成 Done。
        Assert.Equal(TodoStatus.Review, _store.Get(first)!.Status);
        Assert.Equal(TodoStatus.Review, _store.Get(second)!.Status);
        Assert.Equal(TodoStatus.Review, _store.Get(third)!.Status);
        Assert.Equal(3, _host.Sessions.Count);
        Assert.Equal(3, _host.Sessions.Select(s => s.Created.LocalId).Distinct().Count());
        Assert.Equal(TodoAutopilotPhase.Idle, autopilot.Snapshot().Phase);

        // Super agent 逐条确认后才落 Done（证据复核重跑）。
        foreach (var id in new[] { first, second, third })
        {
            var outcome = await SuperagentTodoDetail.CompleteAsync(_store, _dir, id, "Super 确认",
                () => _settings, null, CancellationToken.None);
            Assert.Null(outcome.Error);
            Assert.Equal(TodoStatus.Done, _store.Get(id)!.Status);
        }
    }

    [Fact]
    public async Task Executor_Completion_Request_Stops_At_Review_Without_Super()
    {
        var id = AddItem();
        Assert.NotNull(_store.Claim(id, out _));
        var autopilot = NewAutopilot();
        File.WriteAllText(Path.Combine(_dir, "artifact.txt"), "ok");

        var result = await autopilot.CompleteToolAsync(id, "做完了", "交接给下一项",
            [new TodoEvidence { Kind = TodoEvidenceKind.File, Path = "artifact.txt" }], CancellationToken.None);

        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("review", result["status"]!.GetValue<string>());
        var item = _store.Get(id)!;
        Assert.Equal(TodoStatus.Review, item.Status);
        Assert.Equal(TodoReviewState.Requested, item.Review!.State);
        Assert.False(string.IsNullOrWhiteSpace(item.Review.RequestedBy));
        Assert.Equal("交接给下一项", item.Handoff);
        Assert.DoesNotContain(_store.RecentEventsFor(id, 40), e => e.Kind == "todo.completed");
        Assert.Contains(_store.RecentEventsFor(id, 40), e => e.Kind == "todo.review.requested");

        // 已在待验证：重复上报不再覆盖申请（不刷新证据 / 时间）。
        var requestedAt = item.Review.RequestedAt;
        var again = await autopilot.CompleteToolAsync(id, "又一遍", null, [], CancellationToken.None);
        Assert.True(again["ok"]!.GetValue<bool>());
        Assert.Equal(TodoStatus.Review, _store.Get(id)!.Status);
        Assert.Equal(requestedAt, _store.Get(id)!.Review!.RequestedAt);
        Assert.Equal(TodoReviewState.Requested, _store.Get(id)!.Review!.State);
    }

    [Fact]
    public async Task Super_Rejection_Returns_Review_Item_To_Pending_With_Reason_And_Blocks_At_Limit()
    {
        var id = AddItem();
        Assert.NotNull(_store.Claim(id, out _));
        var autopilot = NewAutopilot();
        var path = Path.Combine(_dir, "gone.txt");
        File.WriteAllText(path, "ok");
        var submitted = await autopilot.CompleteToolAsync(id, "完成", null,
            [new TodoEvidence { Kind = TodoEvidenceKind.File, Path = "gone.txt" }], CancellationToken.None);
        Assert.True(submitted["ok"]!.GetValue<bool>());
        Assert.Equal(TodoStatus.Review, _store.Get(id)!.Status);

        // 证据在验证前失效：Super 复核不通过，条目退回待处理并带上原因。
        File.Delete(path);
        var rejected = await SuperagentTodoDetail.CompleteAsync(_store, _dir, id, null,
            () => _settings with { MaxVerificationFailures = 5 }, null, CancellationToken.None);
        Assert.Equal("TODO_CHECK_FAILED", rejected.Error);
        var afterReject = _store.Get(id)!;
        Assert.Equal(TodoStatus.Pending, afterReject.Status);
        Assert.Equal(TodoReviewState.Rejected, afterReject.Review!.State);
        Assert.Equal("superagent", afterReject.Review.DecidedBy);
        Assert.Contains("gone.txt", afterReject.Review.Note ?? "");
        Assert.Equal(1, afterReject.VerificationFailures);

        // 再申请一次：提交时检查项通过，验证前文件被删 → Super 第二次失败达到上限，与既有口径一致转 Blocked。
        Assert.NotNull(_store.Claim(id, out _));
        File.WriteAllText(path, "ok");
        Assert.True(_store.AppendCheck(id, new TodoCheck
        {
            Kind = TodoCheckKind.FileContains,
            Path = "gone.txt",
            Pattern = "ok",
        }));
        Assert.True((await autopilot.CompleteToolAsync(id, "再试", null,
            [new TodoEvidence { Kind = TodoEvidenceKind.Note, Text = "note only" }],
            CancellationToken.None))["ok"]!.GetValue<bool>());
        Assert.Equal(TodoStatus.Review, _store.Get(id)!.Status);
        File.Delete(path);
        var blocked = await SuperagentTodoDetail.CompleteAsync(_store, _dir, id, null,
            () => _settings with { MaxVerificationFailures = 1 }, null, CancellationToken.None);
        Assert.Equal("TODO_CHECK_FAILED", blocked.Error);
        Assert.Equal(TodoStatus.Blocked, _store.Get(id)!.Status);
        Assert.Equal(2, _store.Get(id)!.VerificationFailures);
    }

    [Fact]
    public async Task Prompt_Without_BridgeCreditential_Is_McpOnly_And_Never_Reads_Bridge_Manifest()
    {
        AddItem();
        _host.Credential = null;
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        Assert.NotEmpty(_host.Turns);
        var prompt = _host.Turns[0].Prompt;

        Assert.DoesNotContain("host-bridge.json", prompt);
        Assert.DoesNotContain("host-bridge.coax.json", prompt);
        Assert.DoesNotContain("~/.chatacp/host-bridge", prompt);
        Assert.DoesNotContain("取 url", prompt);
        Assert.DoesNotContain("token 读", prompt);
        Assert.DoesNotContain("COAX_TODO_BRIDGE_TOKEN", prompt);
        Assert.DoesNotContain("TODO 专用通道", prompt);
        Assert.Contains("MCP 工具 todo_complete", prompt);
        Assert.Contains("本项无法完成", prompt);
        Assert.Contains("todo_block", prompt);

        foreach (var turn in _host.Turns)
        {
            Assert.DoesNotContain("host-bridge", turn.Prompt);
            Assert.DoesNotContain("COAX_TODO_BRIDGE", turn.Prompt);
            Assert.Contains("MCP 工具", turn.Prompt);
        }
    }

    [Fact]
    public async Task Prompt_With_BridgeCredential_Points_To_Env_Without_Leaking_Token()
    {
        AddItem();
        _host.Credential = new TodoBridgeCredential("http://127.0.0.1:45678", "todo-secret-token");
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        Assert.NotEmpty(_host.Turns);
        var prompt = _host.Turns[0].Prompt;

        Assert.DoesNotContain("host-bridge.json", prompt);
        Assert.DoesNotContain("http://127.0.0.1:45678", prompt);
        Assert.DoesNotContain("todo-secret-token", prompt);
        Assert.Contains("$env:COAX_TODO_BRIDGE_URL", prompt);
        Assert.Contains("$env:COAX_TODO_BRIDGE_TOKEN", prompt);
        Assert.Contains("MCP 工具 todo_complete", prompt);
        foreach (var turn in _host.Turns)
        {
            Assert.DoesNotContain("http://127.0.0.1:45678", turn.Prompt);
            Assert.DoesNotContain("todo-secret-token", turn.Prompt);
            Assert.Contains("TODO 专用", turn.Prompt);
        }
    }

    [Fact]
    public async Task Continuation_Reject_And_Recovery_Prompts_Never_Reference_Bridge_Manifest()
    {
        // 驳回 + 续跑提示来自同一项的多次 TickOnce。
        var id = AddItem();
        _host.Credential = new TodoBridgeCredential("http://127.0.0.1:45678", "secret-token");
        var autopilot = NewAutopilot();
        _host.OnTurn = async (localId, label, prompt) =>
        {
            if (_host.Turns.Count <= 2)
            {
                var result = await autopilot.CompleteToolAsync(id, "done", null,
                    [new TodoEvidence { Kind = TodoEvidenceKind.File, Path = "missing.txt" }], CancellationToken.None);
                Assert.False((bool)result["ok"]!);
            }
        };
        await autopilot.TickOnceAsync(_settings with { MaxTurnsPerTodo = 2, MaxVerificationFailures = 5 });
        Assert.NotEmpty(_host.Turns);
        Assert.Contains(_host.Turns, t => t.Prompt.Contains("宿主复核了你提交的证据"));
        foreach (var turn in _host.Turns)
        {
            Assert.DoesNotContain("host-bridge", turn.Prompt);
            Assert.DoesNotContain("secret-token", turn.Prompt);
            Assert.Contains("MCP 工具", turn.Prompt);
            Assert.Contains("TODO 专用", turn.Prompt);
        }

        // 恢复（recovery）提示同样不含清单读取。
        var dir2 = Path.Combine(Path.GetTempPath(), "coax-todo-recover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir2);
        try
        {
            var store2 = new TodoStore(dir2, () => _settings);
            store2.AddTodo("恢复项", "正文", null, null, 0, TodoOrigin.Manual, out var item2, out _);
            store2.Claim(item2!.Id, out _);
            store2.BindSession(item2.Id, "", "grok-old");
            store2.Pause(item2.Id, "crash", "system");
            var host2 = new FakeHost
            {
                Credential = new TodoBridgeCredential("http://127.0.0.1:45679", "recover-secret"),
            };
            var autopilot2 = new TodoAutopilot(dir2, store2, _probe, host2, () => _settings, _clock);
            await autopilot2.TickOnceAsync(_settings with { MaxTurnsPerTodo = 1 });
            Assert.NotEmpty(host2.Turns);
            foreach (var turn in host2.Turns)
            {
                Assert.DoesNotContain("host-bridge", turn.Prompt);
                Assert.DoesNotContain("recover-secret", turn.Prompt);
                Assert.Contains("MCP 工具", turn.Prompt);
                Assert.Contains("TODO 专用", turn.Prompt);
            }
        }
        finally
        {
            try { Directory.Delete(dir2, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public async Task Restart_Recovery_Continues_Paused_Item_With_Recovery_Prompt()
    {
        var id = AddItem();
        _store.Claim(id, out _);
        _store.BindSession(id, "", "grok-old-session");
        _store.Pause(id, "crash", "system");
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings with { MaxTurnsPerTodo = 1 });
        var session = Assert.Single(_host.Sessions);
        Assert.Equal("grok-old-session", session.Request.LoadSessionId);
        Assert.Contains("没有正常结束", _host.Turns[0].Prompt);
        Assert.NotEqual(TodoStatus.Paused, _store.Get(id)!.Status);
    }

    [Fact]
    public async Task Disabled_Autopilot_Does_Not_Touch_The_Queue()
    {
        AddItem();
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings with { Enabled = false });
        Assert.Equal(TodoAutopilotPhase.Disabled, autopilot.Snapshot().Phase);
        Assert.Empty(_host.Sessions);
        Assert.Equal(TodoStatus.Pending, _store.Load().Items[0].Status);
    }

    [Fact]
    public async Task Quota_Full_Yield_Does_Not_Pause_Or_Notify()
    {
        var id = AddItem();
        _host.DenySession = true;
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        Assert.Equal(TodoAutopilotPhase.WaitingForWorkspace, autopilot.Snapshot().Phase);
        Assert.Empty(_host.Turns);
        Assert.Empty(_host.Notifications);
        var item = _store.Get(id)!;
        Assert.NotEqual(TodoStatus.Paused, item.Status);
        Assert.Equal(TodoStatus.Running, item.Status);
    }

    [Fact]
    public async Task Turn_Without_Progress_Blocks_After_Two_Rounds_Without_Git()
    {
        var id = AddItem();
        // 假时钟必须晚于 Store 的事件时间戳，否则「回合前写入的事件」会被当成回合内进展。
        _clock.UtcNow = DateTimeOffset.UtcNow.AddMinutes(5);
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings with { MaxTurnsPerTodo = 4 });
        var item = _store.Get(id)!;
        Assert.Equal(TodoStatus.Blocked, item.Status);
        Assert.Contains("No progress", item.BlockedReason ?? "");
        Assert.Equal(2, _host.Turns.Count);
    }

    [Fact]
    public async Task Repeated_Session_Start_Failures_Block_The_Item()
    {
        var id = AddItem();
        _host.DenySession = true;
        var autopilot = NewAutopilot();
        // 每次跨过 1 分钟退避再跑一拍；连续 5 次起不来应停机并把原因交给人，避免队头无限重试。
        for (var i = 0; i < 5; i++)
        {
            await autopilot.TickOnceAsync(_settings);
            _clock.UtcNow += TimeSpan.FromMinutes(2);
        }
        var item = _store.Get(id)!;
        Assert.Equal(TodoStatus.Blocked, item.Status);
        Assert.Contains("Failed to start a session", item.BlockedReason ?? "");
        Assert.Single(_host.Notifications);
    }

    [Fact]
    public async Task Shift_Limit_Stops_After_Configured_Items()
    {
        AddItem("a", 0);
        AddItem("b", 1);
        AddItem("c", 2);
        var autopilot = NewAutopilot();
        _host.OnTurn = async (localId, label, prompt) =>
        {
            var current = _store.CurrentRunning();
            if (current is null) return;
            var path = "shift-" + current.Id + ".txt";
            await File.WriteAllTextAsync(Path.Combine(_dir, path), "ok");
            await autopilot.CompleteToolAsync(current.Id, "完成", null, [new TodoEvidence
            {
                Kind = TodoEvidenceKind.File,
                Path = path,
            }], CancellationToken.None);
        };
        await autopilot.TickOnceAsync(_settings with { MaxTodosPerShift = 2 });
        Assert.Equal(2, _host.Sessions.Count);
        Assert.Single(_store.Load().Items, i => i.Status == TodoStatus.Pending);
        Assert.Contains("limit", autopilot.Snapshot().Reason);
    }

    // ── B3-4（S-16）：租约 / 续租 / 关停等待 / 心跳节流 / git 快照 TTL ──

    [Fact]
    public async Task DisposeAsync_Does_Not_Release_Lease_When_Turn_Exceeds_ShutdownWait()
    {
        AddItem();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.SendTurn = async (_, _, _, _) =>
        {
            turnStarted.TrySetResult();
            await releaseTurn.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return new TodoTurnOutcome(true, false, null, null);
        };
        var autopilot = NewAutopilot();
        autopilot.ShutdownWaitMs = 150;
        autopilot.Start();
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(autopilot.InstanceId, _store.ReadLease()?.InstanceId);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await autopilot.DisposeAsync();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 100, $"dispose returned too early: {sw.ElapsedMilliseconds}ms");
        // 回合未收尾：不得提前释放租约（留给陈旧窗口过期）。
        Assert.Equal(autopilot.InstanceId, _store.ReadLease()?.InstanceId);

        releaseTurn.TrySetResult();
        await Task.Delay(50);
        _store.ReleaseLease(autopilot.InstanceId);
    }

    [Fact]
    public async Task DisposeAsync_Second_Call_Releases_Lease_After_Turn_Finishes()
    {
        AddItem();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.SendTurn = async (_, _, _, _) =>
        {
            turnStarted.TrySetResult();
            await releaseTurn.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return new TodoTurnOutcome(true, false, null, null);
        };
        var autopilot = NewAutopilot();
        autopilot.ShutdownWaitMs = 100;
        autopilot.Start();
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(autopilot.InstanceId, _store.ReadLease()?.InstanceId);

        await autopilot.DisposeAsync();
        Assert.Equal(autopilot.InstanceId, _store.ReadLease()?.InstanceId);
        await autopilot.DisposeAsync();
        Assert.Equal(autopilot.InstanceId, _store.ReadLease()?.InstanceId);

        releaseTurn.TrySetResult();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_store.ReadLease() is not null && DateTime.UtcNow < deadline)
        {
            await autopilot.DisposeAsync();
            await Task.Delay(20);
        }
        Assert.Null(_store.ReadLease());
    }

    [Fact]
    public async Task DisposeAsync_Waits_For_Turn_To_Finish_Then_Releases_Lease()
    {
        AddItem();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.SendTurn = async (_, _, _, ct) =>
        {
            turnStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new TodoTurnOutcome(false, true, "已中断", null);
            }
            finally
            {
                turnFinished.TrySetResult();
            }
            return new TodoTurnOutcome(true, false, null, null);
        };
        var autopilot = NewAutopilot();
        autopilot.ShutdownWaitMs = 5_000;
        autopilot.Start();
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(autopilot.InstanceId, _store.ReadLease()?.InstanceId);

        await autopilot.DisposeAsync();
        Assert.True(turnFinished.Task.IsCompleted);
        Assert.Null(_store.ReadLease());
    }

    [Fact]
    public async Task Turn_In_Flight_Renews_Lease_So_Another_Instance_Cannot_Take_Over()
    {
        var clock = new ManualClock();
        var store = new TodoStore(_dir, () => _settings, now: () => clock.UtcNow);
        store.AddTodo("长回合", "正文", null, null, 0, TodoOrigin.Manual, out _, out _);
        var other = new TodoStore(_dir, () => _settings, now: () => clock.UtcNow);

        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.SendTurn = async (_, _, _, ct) =>
        {
            turnStarted.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return new TodoTurnOutcome(false, true, "已中断", null); }
            return new TodoTurnOutcome(true, false, null, null);
        };
        var autopilot = new TodoAutopilot(_dir, store, _probe, _host, () => _settings, clock);
        autopilot.ShutdownWaitMs = 5_000;
        autopilot.Start();
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(autopilot.InstanceId, store.ReadLease()?.InstanceId);

        // 推进 40 秒（4 × TickSeconds=10s），每 10 秒回合在途续租一次；陈旧窗口是 30 秒。
        for (var i = 0; i < 4; i++)
        {
            await clock.AdvanceOneAsync();
            await WaitUntilAsync(() => store.ReadLease()?.HeartbeatAt == clock.UtcNow,
                "lease heartbeat should follow turn renewal");
        }
        Assert.Equal(clock.UtcNow, store.ReadLease()!.HeartbeatAt);
        Assert.False(other.TryAcquireLease("other-instance", TimeSpan.FromSeconds(30), out var holder, out _));
        Assert.Equal(autopilot.InstanceId, holder?.InstanceId);

        await autopilot.DisposeAsync();
        Assert.Null(store.ReadLease());
    }

    [Fact]
    public async Task Idle_With_No_Runnable_Item_Captures_No_Git_Snapshot()
    {
        var autopilot = NewAutopilot();
        await autopilot.TickOnceAsync(_settings);
        Assert.Equal(0, _host.GitCalls);
    }

    [Fact]
    public async Task Dirty_Gate_Git_Snapshot_Reuses_Ttl_Over_60_Seconds()
    {
        AddItem();
        _host.Git = new TodoGitState(true, "abc123", "main", 2, " M a.txt");
        _clock.UtcNow = DateTimeOffset.UtcNow.AddMinutes(5);
        var autopilot = NewAutopilot();
        for (var i = 0; i <= 6; i++)
        {
            await autopilot.TickOnceAsync(_settings with { AllowDirtyStart = false });
            _clock.UtcNow += TimeSpan.FromSeconds(10);
        }
        // t=0/20/40/60 各取一次（TTL 15s，相邻 tick 复用），少于每拍一次的 7 次。
        Assert.Equal(4, _host.GitCalls);
        Assert.Equal(TodoStatus.Pending, _store.Load().Items[0].Status);
    }

    [Fact]
    public async Task Tick_Heartbeat_Is_Throttled_In_Memory_Within_Five_Seconds()
    {
        _clock.UtcNow = DateTimeOffset.UtcNow.AddMinutes(5);
        var store = new TodoStore(_dir, () => _settings, now: () => _clock.UtcNow);
        var autopilot = new TodoAutopilot(_dir, store, _probe, _host, () => _settings, _clock);
        await autopilot.TickOnceAsync(_settings); // 首次心跳（租约刚建立）
        Assert.Equal(1, autopilot.LeaseHeartbeatCallsForTest);
        await autopilot.TickOnceAsync(_settings); // 同一时刻：state 未变且 <5s → 跳过
        Assert.Equal(1, autopilot.LeaseHeartbeatCallsForTest);
        _clock.UtcNow += TimeSpan.FromSeconds(2);
        await autopilot.TickOnceAsync(_settings);
        Assert.Equal(1, autopilot.LeaseHeartbeatCallsForTest);
        _clock.UtcNow += TimeSpan.FromSeconds(4); // 累计 6s
        await autopilot.TickOnceAsync(_settings);
        Assert.Equal(2, autopilot.LeaseHeartbeatCallsForTest);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException(what);
    }


    private sealed class FakeProbe : IUserActivityProbe
    {
        public TimeSpan Idle { get; set; } = TimeSpan.FromMinutes(45);

        public DateTimeOffset LastUserActivityUtc => DateTimeOffset.UtcNow - Idle;

        public bool IsScreenLocked => false;

        public void Touch() => Idle = TimeSpan.Zero;
    }

    private sealed class FakeClock : ITodoClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;

        public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            UtcNow += delay;
            return Task.CompletedTask;
        }
    }

    private sealed class ManualClock : ITodoClock
    {
        private readonly object _gate = new();
        private TaskCompletionSource? _pending;
        private TimeSpan _pendingDelay;

        public DateTimeOffset UtcNow { get; private set; } = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _pending = tcs;
                _pendingDelay = delay;
            }
            if (ct.CanBeCanceled)
            {
                ct.Register(() =>
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_pending, tcs)) _pending = null;
                    }
                    tcs.TrySetCanceled(ct);
                });
            }
            return tcs.Task;
        }

        public async Task AdvanceOneAsync()
        {
            TaskCompletionSource pending;
            TimeSpan delay;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                lock (_gate)
                {
                    if (_pending is not null)
                    {
                        pending = _pending;
                        delay = _pendingDelay;
                        _pending = null;
                        break;
                    }
                }
                if (DateTime.UtcNow > deadline) throw new TimeoutException("no pending clock delay");
                await Task.Delay(10);
            }
            UtcNow += delay;
            pending.TrySetResult();
            await Task.Yield();
        }
    }

    private sealed class FakeHost : ITodoAutopilotHost
    {
        public List<(TodoCreatedSession Created, TodoSessionRequest Request)> Sessions { get; } = [];

        public List<(string LocalId, string Label, string Prompt)> Turns { get; } = [];

        public (bool Busy, string Reason) Busy { get; set; } = (false, "");

        public bool AlwaysBusy { get; set; }

        public TodoGitState Git { get; set; } = new(false, "", "", 0, "");

        public int GitCalls { get; private set; }

        public Func<CancellationToken, Task<TodoGitState>>? CaptureGit { get; set; }

        public Func<string, string, string, CancellationToken, Task<TodoTurnOutcome>>? SendTurn { get; set; }

        public string? StoredSession { get; set; }

        /// <summary>模拟额度 / 内存不足：建会话返回 null。</summary>
        public bool DenySession { get; set; }

        public List<TodoNotification> Notifications { get; } = [];

        /// <summary>每个回合的副动作（例如代为调用 todo_complete）；null = 只记一笔。</summary>
        public Func<string, string, string, Task>? OnTurn { get; set; }

        public string WorkspaceLabel => "test";

        public string WorkspaceId => "ws-test";

        public Task<(bool Busy, string Reason)> WorkspaceBusy(string? exceptLocalSessionId) =>
            Task.FromResult(Busy);

        public Task<bool> IsSessionBusy(string localSessionId) => Task.FromResult(false);

        public Task<TodoCreatedSession?> CreateSessionAsync(TodoSessionRequest request, CancellationToken ct)
        {
            if (DenySession) return Task.FromResult<TodoCreatedSession?>(null);
            var created = new TodoCreatedSession("session-" + (Sessions.Count + 1), StoredSession);
            Sessions.Add((created, request));
            return Task.FromResult<TodoCreatedSession?>(created);
        }

        public async Task<TodoTurnOutcome> SendTurnAsync(string localSessionId, string label, string prompt,
            CancellationToken ct)
        {
            Turns.Add((localSessionId, label, prompt));
            if (AlwaysBusy) return new TodoTurnOutcome(false, false, "PRIMARY_BUSY", null) { Busy = true };
            if (SendTurn is not null) return await SendTurn(localSessionId, label, prompt, ct).ConfigureAwait(false);
            if (OnTurn is not null) await OnTurn(localSessionId, label, prompt);
            return new TodoTurnOutcome(true, false, null, null);
        }

        public Task CancelTurnAsync(string localSessionId) => Task.CompletedTask;

        public Task SetSessionModelAsync(string localSessionId, string model, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<TodoGitState> CaptureGitAsync(CancellationToken ct)
        {
            GitCalls++;
            return CaptureGit is not null ? CaptureGit(ct) : Task.FromResult(Git);
        }

        public TodoBridgeCredential? Credential { get; set; }

        public TodoBridgeCredential? BridgeCredential() => Credential;

        public void Notify(TodoNotification notification) => Notifications.Add(notification);

        public void Log(string message, string category)
        {
        }
    }
}
