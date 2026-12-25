using System;
using System.IO;
using System.Linq;
using Coax.Desktop.Services.Todo;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>
/// <see cref="TodoStore"/> 的持久化契约（设计文档 §4 / §19 第 1 条）：
/// 跨实例存活、损坏隔离、容量上限、崩溃迁移、租约互斥。
/// </summary>
public sealed class TodoStoreTests : IDisposable
{
    private readonly string _dir;

    public TodoStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "coax-todo-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { /* 临时目录被占用 */ }
    }

    private TodoStore NewStore(TodoSettings? settings = null, Func<DateTimeOffset>? now = null) =>
        new(_dir, () => settings ?? TodoSettings.Default, log: null, now);

    [Fact]
    public void Queue_Survives_A_New_Store_Instance()
    {
        var first = NewStore();
        first.AddTodo("登录页 Safari 白屏", "正文", "有 checks", null, 1, TodoOrigin.Manual, out var created,
            out var error);
        Assert.Null(error);
        Assert.NotNull(created);

        var second = NewStore();
        var snapshot = second.Load();
        Assert.Null(snapshot.LoadError);
        var item = Assert.Single(snapshot.Items);
        Assert.Equal("登录页 Safari 白屏", item.Title);
        Assert.Equal(TodoStatus.Pending, item.Status);
        Assert.Equal(1, item.Order);
    }

    [Fact]
    public void Corrupt_Queue_Is_Quarantined_And_Not_Silently_Rebuilt()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".wci", "todo"));
        File.WriteAllText(Path.Combine(_dir, ".wci", "todo", "queue.json"), "{ not json");
        var store = NewStore();
        var snapshot = store.Load();
        Assert.NotNull(snapshot.LoadError);
        Assert.Empty(snapshot.Items);
        // 隔离后的文件必须还在磁盘上（带时间戳后缀），不是被覆盖成空队列。
        var dir = Path.Combine(_dir, ".wci", "todo");
        Assert.Contains(Directory.EnumerateFiles(dir), f => f.Contains(".corrupt-", StringComparison.Ordinal));
        // 隔离后写操作必须失败，而不是把损坏文件覆盖掉。
        store.AddTodo("x", "y", null, null, 0, TodoOrigin.Manual, out _, out var error);
        Assert.NotNull(error);
    }

    [Fact]
    public void Pending_Capacity_Is_Enforced()
    {
        var settings = TodoSettings.Default with { MaxPendingItems = 2 };
        var store = NewStore(settings);
        for (var i = 0; i < 2; i++)
        {
            Assert.True(store.AddTodo("t" + i, "b", null, null, i, TodoOrigin.Manual, out _, out var addError), addError);
        }
        store.AddTodo("overflow", "b", null, null, 9, TodoOrigin.Manual, out _, out var error);
        Assert.Contains("Pending item limit reached", error);
    }

    [Fact]
    public void Running_Item_Becomes_Paused_On_Load_And_Migrates_Once()
    {
        var first = NewStore();
        first.AddTodo("t", "b", null, null, 0, TodoOrigin.Manual, out var created, out _);
        Assert.NotNull(first.Claim(created!.Id, out _));

        var second = NewStore();
        var snapshot = second.LoadAndMigrate();
        var item = Assert.Single(snapshot.Items);
        Assert.Equal(TodoStatus.Paused, item.Status);
        Assert.Contains(second.RecentEvents(10), e => e.Kind == "todo.paused");
        Assert.Equal(TodoStatus.Paused, second.Load().Items[0].Status);
    }

    [Fact]
    public void Attempts_Count_Turns_Not_Claims()
    {
        var store = NewStore();
        store.AddTodo("t", "b", null, null, 0, TodoOrigin.Manual, out var created, out _);
        var claimed = store.Claim(created!.Id, out _);
        Assert.NotNull(claimed);
        Assert.Equal(0, store.Get(created!.Id)!.Attempts);
        Assert.Equal(1, store.BeginTurn(created.Id));
        Assert.Equal(2, store.BeginTurn(created.Id));
        Assert.True(store.RevertTurn(created.Id));
        Assert.Equal(1, store.Get(created.Id)!.Attempts);
    }

    [Fact]
    public void Weak_Evidence_And_Handoff_Round_Trip_Through_Json()
    {
        var store = NewStore();
        store.AddTodo("t", "b", null, null, 0, TodoOrigin.Manual, out var created, out _);
        store.Claim(created!.Id, out _);
        Assert.True(store.Complete(created.Id, [], "交接说明", "done", weakEvidence: true));
        var reloaded = NewStore().Load().Items.Single();
        Assert.True(reloaded.WeakEvidence);
        Assert.Equal("交接说明", reloaded.Handoff);
        Assert.Equal(TodoStatus.Done, reloaded.Status);
    }

    [Fact]
    public void Lease_Only_One_Instance_At_A_Time()
    {
        var first = NewStore();
        var second = NewStore();
        Assert.True(first.TryAcquireLease("a", TimeSpan.FromSeconds(30), out _, out _));
        Assert.False(second.TryAcquireLease("b", TimeSpan.FromSeconds(30), out var holder, out _));
        Assert.Equal("a", holder?.InstanceId);
        first.ReleaseLease("a");
        Assert.True(second.TryAcquireLease("b", TimeSpan.FromSeconds(30), out _, out _));
        // 心跳过期后另一个实例可以抢占。
        var stale = NewStore(now: () => DateTimeOffset.UtcNow.AddMinutes(10));
        Assert.True(stale.TryAcquireLease("c", TimeSpan.FromSeconds(1), out _, out _));
        Assert.Equal("c", stale.ReadLease()?.InstanceId);
    }

    [Fact]
    public void Events_Record_Actor_And_Kind()
    {
        var store = NewStore();
        store.AddTodo("t", "b", null, null, 0, TodoOrigin.Manual, out var created, out _);
        store.Claim(created!.Id, out _);
        store.Block(created.Id, "卡住", "agent");
        var events = store.RecentEventsFor(created.Id, 20);
        Assert.Contains(events, e => e.Kind == "todo.created" && e.Actor == "user");
        Assert.Contains(events, e => e.Kind == "todo.claimed" && e.Actor == "autopilot");
        Assert.Contains(events, e => e.Kind == "todo.blocked" && e.Actor == "agent");
        Assert.Equal(TodoStatus.Blocked, store.Get(created.Id)!.Status);
    }

    [Fact]
    public void Requeue_Puts_Blocked_Item_Back_Without_Losing_Body()
    {
        var store = NewStore();
        store.AddTodo("标题", "正文", "验收", null, 3, TodoOrigin.Manual, out var created, out _);
        store.Claim(created!.Id, out _);
        store.Block(created.Id, "卡住", "agent");
        Assert.True(store.Requeue(created.Id, out var error), error);
        var item = store.Get(created.Id)!;
        Assert.Equal(TodoStatus.Pending, item.Status);
        Assert.Equal("正文", item.Body);
        Assert.Equal(3, item.Order);
        Assert.Null(item.BlockedReason);
    }

    /// <summary>
    /// 删除对状态不设限：已完成（Done）条目同样能删，事件落 <c>todo.deleted</c>。
    /// 固定契约，防止将来给 <see cref="TodoStore.DeleteTodo"/> 加状态限制时静默破坏用户 / Super agent 清理历史。
    /// </summary>
    [Fact]
    public void Delete_Removes_Done_Item_And_Logs_Event()
    {
        var store = NewStore();
        Assert.True(store.AddTodo("已完成的项", "正文", null, null, 0, TodoOrigin.Manual, out var created,
            out var addError), addError);
        var id = created!.Id;
        Assert.True(store.UpdateTodo(id, item => item.Status = TodoStatus.Done, out var editError), editError);

        Assert.True(store.DeleteTodo(id, out var deleteError), deleteError);
        Assert.Null(deleteError);
        Assert.Null(NewStore().Get(id));
        var events = store.RecentEventsFor(id, 20);
        Assert.Contains(events, e => e.Kind == "todo.deleted" && e.Actor == "user");
    }
}
