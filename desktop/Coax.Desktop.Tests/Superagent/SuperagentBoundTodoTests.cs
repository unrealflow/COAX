using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 设计文档 §3.3.1：<c>create_session(workspace, task, todoId?)</c> 的认领、绑定、回滚与回合结束回收。
/// 认领 / 回收与窗口共用 <see cref="SuperagentBoundTodoLifecycle"/>；工具面错误码走核心的透传。
/// </summary>
public sealed class SuperagentBoundTodoTests : IDisposable
{
    private readonly string _root;
    private readonly string _otherRoot;
    private readonly FakeSuperagentToolHost _host;
    private readonly SuperagentTools _tools;

    public SuperagentBoundTodoTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "coax-bound-todo-" + id);
        _otherRoot = Path.Combine(Path.GetTempPath(), "coax-bound-todo-other-" + id);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_otherRoot);
        _host = new FakeSuperagentToolHost(_root);
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, _host);
        _tools = new SuperagentTools(_host, registry);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
        try { Directory.Delete(_otherRoot, true); } catch (Exception) { }
    }

    [Fact]
    public void Claim_Transitions_To_Running_And_Counts_An_Attempt()
    {
        var store = new TodoStore(_root);
        var todo = AddTodo(store, "认领测试");

        var claim = SuperagentBoundTodoLifecycle.Claim(store, todo.Id);

        Assert.True(claim.Ok);
        Assert.Null(claim.ErrorCode);
        var claimed = store.Get(todo.Id)!;
        Assert.Equal(TodoStatus.Running, claimed.Status);
        Assert.Equal(1, claimed.Attempts);
        Assert.Equal(1, claim.Item!.Attempts);
    }

    [Fact]
    public void Claim_Reports_Unknown_AlreadyRunning_NotClaimable_And_WorkspaceMismatch()
    {
        var store = new TodoStore(_root);

        var unknown = SuperagentBoundTodoLifecycle.Claim(store, "todo-nope");
        Assert.Equal("TODO_UNKNOWN_ID", unknown.ErrorCode);

        // 另一个工作区里存在的 id：目标队列没有，但能认出来是跨工作区。
        var other = new TodoStore(_otherRoot);
        var foreign = AddTodo(other, "别的工区");
        var mismatch = SuperagentBoundTodoLifecycle.Claim(store, foreign.Id, [other]);
        Assert.Equal("WORKSPACE_MISMATCH", mismatch.ErrorCode);

        var running = AddTodo(store, "已认领");
        Assert.True(SuperagentBoundTodoLifecycle.Claim(store, running.Id).Ok);
        var again = SuperagentBoundTodoLifecycle.Claim(store, running.Id);
        Assert.Equal("TODO_ALREADY_RUNNING", again.ErrorCode);

        var done = AddTodo(store, "已完成");
        Assert.True(store.Claim(done.Id, out _) is not null);
        Assert.True(store.Complete(done.Id, [], null, "测试", weakEvidence: true));
        var terminal = SuperagentBoundTodoLifecycle.Claim(store, done.Id);
        Assert.Equal("TODO_NOT_CLAIMABLE", terminal.ErrorCode);
    }

    [Fact]
    public void Rollback_Pauses_A_Claimed_Item_Without_Leaving_It_Running()
    {
        var store = new TodoStore(_root);
        var todo = AddTodo(store, "建会话失败");

        Assert.True(SuperagentBoundTodoLifecycle.Claim(store, todo.Id).Ok);
        Assert.True(SuperagentBoundTodoLifecycle.Rollback(store, todo.Id));

        var after = store.Get(todo.Id)!;
        Assert.Equal(TodoStatus.Paused, after.Status);
        Assert.Equal(SuperagentBoundTodoLifecycle.CreateFailedReason, after.BlockedReason);
    }

    [Fact]
    public void Reclaim_Pauses_A_Running_Item_And_Writes_The_Ended_Event()
    {
        var store = new TodoStore(_root);
        var todo = AddTodo(store, "回合结束未提交");
        Assert.True(SuperagentBoundTodoLifecycle.Claim(store, todo.Id).Ok);

        var result = SuperagentBoundTodoLifecycle.Reclaim(store, todo.Id, maxTurnsPerTodo: 6);

        Assert.NotNull(result);
        Assert.Equal(SuperagentBoundTodoEnd.Paused, result!.End);
        Assert.Equal(TodoStatus.Running, result.StatusBefore);
        Assert.Equal(TodoStatus.Paused, result.StatusAfter);
        Assert.Null(result.Error);
        var after = store.Get(todo.Id)!;
        Assert.Equal(TodoStatus.Paused, after.Status);
        Assert.Equal(SuperagentBoundTodoLifecycle.EndedWithoutDoneReason, after.BlockedReason);
        var events = store.RecentEvents(50).Where(e =>
            e.Kind == SuperagentBoundTodoLifecycle.EndedEventKind &&
            string.Equals(e.TodoId, todo.Id, StringComparison.Ordinal)).ToList();
        Assert.Single(events);
        Assert.Equal("superagent", events[0].Actor);
    }

    [Fact]
    public void Reclaim_Blocks_When_Attempts_Reach_The_Turn_Limit()
    {
        var store = new TodoStore(_root);
        var todo = AddTodo(store, "回合上限");
        Assert.True(SuperagentBoundTodoLifecycle.Claim(store, todo.Id).Ok);

        var result = SuperagentBoundTodoLifecycle.Reclaim(store, todo.Id, maxTurnsPerTodo: 1);

        Assert.Equal(SuperagentBoundTodoEnd.Blocked, result!.End);
        var after = store.Get(todo.Id)!;
        Assert.Equal(TodoStatus.Blocked, after.Status);
        Assert.Equal(SuperagentBoundTodoLifecycle.TurnLimitReason, after.BlockedReason);
    }

    [Fact]
    public void Reclaim_Only_Detaches_When_The_Item_Is_Already_Done()
    {
        var store = new TodoStore(_root);
        var todo = AddTodo(store, "已提交完成");
        Assert.True(SuperagentBoundTodoLifecycle.Claim(store, todo.Id).Ok);
        Assert.True(store.Complete(todo.Id, [], null, "交付", weakEvidence: true));

        var result = SuperagentBoundTodoLifecycle.Reclaim(store, todo.Id, maxTurnsPerTodo: 6);

        Assert.Equal(SuperagentBoundTodoEnd.Completed, result!.End);
        Assert.Equal(TodoStatus.Done, store.Get(todo.Id)!.Status);
        Assert.DoesNotContain(store.RecentEvents(50),
            e => e.Kind == SuperagentBoundTodoLifecycle.EndedEventKind &&
                 string.Equals(e.TodoId, todo.Id, StringComparison.Ordinal));
        Assert.Null(SuperagentBoundTodoLifecycle.Reclaim(store, null, 6));
    }

    [Fact]
    public async Task Core_Forwards_TodoId_And_Propagates_Claim_Errors()
    {
        _host.SuperagentResetCreateLimit();

        var bound = await SuperagentTools.CreateSessionCoreAsync(_host, "ws", "整理后的任务说明", "todo-x");
        Assert.Null(bound.Error);
        Assert.Equal("todo-x", bound.Data!["todoId"]!.GetValue<string>());
        Assert.True(bound.Data!["claimed"]!.GetValue<bool>());
        Assert.Equal("todo-x", _host.LastTodoId);
        Assert.Equal(1, _host.CreateCalls);

        _host.SuperagentResetCreateLimit();
        _host.DispatchOverride = new SuperagentSessionDispatch(null, "TODO_ALREADY_RUNNING", "已在执行中");
        var rejected = await SuperagentTools.CreateSessionCoreAsync(_host, "ws", "另一条任务说明", "todo-y");
        Assert.Equal("TODO_ALREADY_RUNNING", rejected.Error);
        Assert.Equal(1, _host.CreateCalls);

        // 不传 todoId 的旧路径：普通派发，claimed=false、todoId=null。
        _host.DispatchOverride = null;
        _host.SuperagentResetCreateLimit();
        var plain = await SuperagentTools.CreateSessionCoreAsync(_host, "ws", "普通派发任务说明");
        Assert.Null(plain.Error);
        Assert.False(plain.Data!["claimed"]!.GetValue<bool>());
        Assert.Null(plain.Data!["todoId"]);
        Assert.Null(_host.LastTodoId);
        Assert.Equal(2, _host.CreateCalls);
    }

    [Fact]
    public void Reconcile_After_Dispatch_Pauses_An_Unfinished_Item_And_Clears_The_Binding()
    {
        var store = new TodoStore(_root);
        var todo = AddTodo(store, "派发返回未完成");
        Assert.True(SuperagentBoundTodoLifecycle.Claim(store, todo.Id).Ok);
        var runtime = BoundRuntime(todo.Id);

        var result = SuperagentBoundTodoLifecycle.Reconcile(runtime, store, maxTurnsPerTodo: 6);

        Assert.NotNull(result);
        Assert.Equal(SuperagentBoundTodoEnd.Paused, result!.End);
        Assert.Null(runtime.BoundTodoId);
        Assert.Equal(TodoStatus.Paused, store.Get(todo.Id)!.Status);
        // 幂等：绑定清空后第二次（回合结束回调）不再回收。
        Assert.Null(SuperagentBoundTodoLifecycle.Reconcile(runtime, store, maxTurnsPerTodo: 6));
    }

    [Fact]
    public void Reconcile_Keeps_A_First_Turn_Completed_Item_Done()
    {
        var store = new TodoStore(_root);
        var todo = AddTodo(store, "首回合完成");
        Assert.True(SuperagentBoundTodoLifecycle.Claim(store, todo.Id).Ok);
        Assert.True(store.Complete(todo.Id, [], null, "首回合交付", weakEvidence: true));
        var runtime = BoundRuntime(todo.Id);

        var result = SuperagentBoundTodoLifecycle.Reconcile(runtime, store, maxTurnsPerTodo: 6);

        Assert.Equal(SuperagentBoundTodoEnd.Completed, result!.End);
        Assert.Equal(TodoStatus.Done, store.Get(todo.Id)!.Status);
        Assert.Null(runtime.BoundTodoId);
        Assert.DoesNotContain(store.RecentEventsFor(todo.Id, 20), e => e.Kind == "todo.paused");
    }

    [Fact]
    public void Reconcile_Blocks_When_The_Dispatch_Turn_Reaches_The_Limit()
    {
        var store = new TodoStore(_root);
        var todo = AddTodo(store, "派发即到上限");
        Assert.True(SuperagentBoundTodoLifecycle.Claim(store, todo.Id).Ok);
        var runtime = BoundRuntime(todo.Id);

        var result = SuperagentBoundTodoLifecycle.Reconcile(runtime, store, maxTurnsPerTodo: 1);

        Assert.Equal(SuperagentBoundTodoEnd.Blocked, result!.End);
        Assert.Equal(TodoStatus.Blocked, store.Get(todo.Id)!.Status);
        Assert.Null(runtime.BoundTodoId);
    }

    private static SessionRuntime BoundRuntime(string todoId) =>
        new SessionRuntime { LocalId = "probe-local", BoundTodoId = todoId };

    private static TodoItem AddTodo(TodoStore store, string title)
    {
        Assert.True(store.AddTodo(title, "正文", null, null, 1, TodoOrigin.Manual, out var created, out var error));
        Assert.Null(error);
        return created!;
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
}
