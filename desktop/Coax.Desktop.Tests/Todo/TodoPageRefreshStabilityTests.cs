using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>
/// TODO 页刷新不得破坏列表结构：调度器每拍 Raise 都会落到 MarkDirty → Refresh，
/// 若刷新走 Clear + Add，倒数归零那一下会比对视区闪一帧空白。
/// 这里固定「同一 id 复用同一行对象、连续刷新不产生 Reset」的契约。
/// </summary>
public sealed class TodoPageRefreshStabilityTests : IDisposable
{
    private readonly string _dir;
    private readonly TodoStore _store;

    public TodoPageRefreshStabilityTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "coax-todo-stability-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _store = new TodoStore(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir) &&
                _dir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                Directory.Delete(_dir, recursive: true);
        }
        catch (Exception)
        {
            // 临时目录被占用时交给系统清理。
        }
    }

    private TodoPageViewModel Page(ManualUiScheduler scheduler) =>
        new(_store, () => null, ui: new SynchronousUiDispatcher(), scheduler: scheduler);

    private string Add(string title, int order, TodoStatus status = TodoStatus.Pending)
    {
        Assert.True(_store.AddTodo(title, title + " 正文", null, null, order, TodoOrigin.Manual,
            out var created, out var error), error);
        if (status != TodoStatus.Pending)
            Assert.True(_store.UpdateTodo(created!.Id, item => item.Status = status, out var editError), editError);
        return created!.Id;
    }

    private static IEnumerable<TodoRowViewModel> Rows(TodoPageViewModel page) =>
        page.NeedsYou.Concat(page.Running).Concat(page.Pending).Concat(page.Done);

    private static List<NotifyCollectionChangedAction> Watch(TodoPageViewModel page)
    {
        var actions = new List<NotifyCollectionChangedAction>();
        var lists = new[] { page.NeedsYou, page.Running, page.Pending, page.Done };
        foreach (var list in lists)
            list.CollectionChanged += (_, e) => actions.Add(e.Action);
        return actions;
    }

    [Fact]
    public void RepeatedRefresh_ReusesRowInstances_AndNeverResetsCollections()
    {
        Add("needs-you", 0, TodoStatus.Blocked);
        Add("running", 0, TodoStatus.Running);
        Add("pending", 0);
        Add("done", 0, TodoStatus.Done);
        var page = Page(new ManualUiScheduler());
        var before = Rows(page).ToList();
        Assert.Equal(4, before.Count);

        var actions = Watch(page);
        page.RefreshCommand.Execute(null);
        page.RefreshCommand.Execute(null);

        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        Assert.Empty(actions);
        Assert.Equal(before, Rows(page));
    }

    [Fact]
    public void Refresh_AppliesItemChangesToTheExistingRow()
    {
        var id = Add("original", 0);
        var page = Page(new ManualUiScheduler());
        var row = Assert.Single(page.Pending);

        Assert.True(_store.UpdateTodo(id, item => item.Title = "renamed", out var error), error);
        var actions = Watch(page);
        page.RefreshCommand.Execute(null);

        Assert.Same(row, Assert.Single(page.Pending));
        Assert.Equal("renamed", row.Title);
        Assert.Empty(actions);
    }

    [Fact]
    public void Refresh_MovesTheSameRowWhenStatusChanges()
    {
        var id = Add("starts-pending", 0);
        var page = Page(new ManualUiScheduler());
        var row = Assert.Single(page.Pending);
        var actions = Watch(page);

        Assert.True(_store.UpdateTodo(id, item => item.Status = TodoStatus.Running, out var error), error);
        page.RefreshCommand.Execute(null);

        Assert.Empty(page.Pending);
        Assert.Same(row, Assert.Single(page.Running));
        Assert.Equal(TodoStatus.Running, row.Status);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
    }

    [Fact]
    public void DirtyTick_RefreshesInPlace_WithoutReset()
    {
        Add("first", 0);
        var scheduler = new ManualUiScheduler();
        var page = Page(scheduler);
        page.Open();
        try
        {
            var row = Assert.Single(page.Pending);
            var actions = Watch(page);

            // 调度器 Raise() → MarkDirty() 的同一跳：先 Post 被 1 s 节流挡下，再靠 500 ms 计时器兜底。
            Add("second", 1);
            page.MarkDirty();
            Thread.Sleep(1100);
            scheduler.Advance(TimeSpan.FromMilliseconds(500));

            Assert.Equal(["first", "second"], page.Pending.Select(r => r.Title).ToArray());
            Assert.Same(row, page.Pending[0]);
            Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        }
        finally
        {
            page.ReleaseResources();
        }
    }
}
