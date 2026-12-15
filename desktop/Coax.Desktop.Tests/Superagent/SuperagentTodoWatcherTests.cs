using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>TODO 监视：NeedsYou 谓词、按 (workspace,todoId,status,updatedAt) 去重、Paused 不提示。</summary>
public sealed class SuperagentTodoWatcherTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _stateRoot;

    public SuperagentTodoWatcherTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _workspace = Path.Combine(Path.GetTempPath(), "coax-superagent-watch-" + id);
        _stateRoot = Path.Combine(Path.GetTempPath(), "coax-superagent-watch-state-" + id);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, true); } catch (Exception) { }
        try { Directory.Delete(_stateRoot, true); } catch (Exception) { }
    }

    [Fact]
    public void Blocked_And_Failed_Are_NeedsYou_And_Paused_Is_Not_Notified()
    {
        var store = new TodoStore(_workspace);
        Assert.True(store.AddTodo("修登录", "正文", null, null, 1, TodoOrigin.Manual, out var blocked, out _));
        Assert.True(store.Block(blocked!.Id, "超过回合上限", "autopilot"));
        Assert.True(store.AddTodo("待做", "正文", null, null, 2, TodoOrigin.Manual, out var paused, out _));
        Assert.True(store.Pause(paused!.Id, "人工暂停", "user"));

        var notices = new List<SuperagentTodoNotice>();
        var watcher = NewWatcher(store, notices);
        watcher.Start();

        var notice = Assert.Single(notices);
        Assert.Equal(blocked!.Id, notice.TodoId);
        Assert.Equal(TodoStatus.Blocked, notice.Status);
        Assert.Contains("修登录", notice.Message);
        Assert.Contains("超过回合上限", notice.Message);
        watcher.Dispose();
    }

    [Fact]
    public void Same_Status_Is_Deduplicated_But_Status_Change_Repeats()
    {
        var store = new TodoStore(_workspace);
        Assert.True(store.AddTodo("修登录", "正文", null, null, 1, TodoOrigin.Manual, out var item, out _));
        Assert.True(store.Block(item!.Id, "第一次阻塞", "autopilot"));

        var notices = new List<SuperagentTodoNotice>();
        var watcher = NewWatcher(store, notices);
        watcher.Start();
        Assert.Single(notices);

        // 同一状态再扫：动作用时间戳变化 → 去重键变化，按设计「状态变化后可再次提示」。
        Assert.True(store.Block(item.Id, "第二次阻塞", "autopilot"));
        watcher.Scan();
        Assert.Equal(2, notices.Count);

        // Failed 是新的状态：再提示一次。
        Assert.True(store.UpdateTodo(item.Id, i => i.Status = TodoStatus.Failed, out var updateError), updateError);
        watcher.Scan();
        Assert.Equal(3, notices.Count);
        Assert.Equal(TodoStatus.Failed, notices[^1].Status);
        watcher.Dispose();
    }

    [Fact]
    public void Dedup_Keys_Survive_A_New_Watcher_Instance()
    {
        var store = new TodoStore(_workspace);
        Assert.True(store.AddTodo("修登录", "正文", null, null, 1, TodoOrigin.Manual, out var item, out _));
        Assert.True(store.Block(item!.Id, "回合上限", "autopilot"));

        var first = new List<SuperagentTodoNotice>();
        var one = NewWatcher(store, first);
        one.Start();
        Assert.Single(first);
        one.Dispose();

        var second = new List<SuperagentTodoNotice>();
        var two = NewWatcher(store, second);
        two.Start();
        Assert.Empty(second);
        two.Dispose();
    }

    private SuperagentTodoWatcher NewWatcher(TodoStore store, List<SuperagentTodoNotice> notices)
    {
        var watcher = new SuperagentTodoWatcher(
            () => [new SuperagentTodoWatchTarget(_workspace, "ws", store, null)],
            new SuperagentStore(_stateRoot),
            new SynchronousUiDispatcher(),
            _ => { },
            schedule: (_, _) => new NoopScope());
        watcher.Noticed += notices.Add;
        return watcher;
    }

    private sealed class NoopScope : IDisposable
    {
        public void Dispose() { }
    }
}
