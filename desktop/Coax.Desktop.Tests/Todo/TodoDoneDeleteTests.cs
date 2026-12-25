using System;
using System.IO;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>
/// 「已完成」分区的删除入口（X-06）：<see cref="TodoPageViewModel.RequestDeleteTodoCommand"/> 先挂确认条（不写盘），
/// <see cref="TodoPageViewModel.ConfirmDeleteTodoCommand"/> 确认后删除；删完后计数回退、最后一删后
/// <see cref="TodoPageViewModel.HasDone"/> 变 false（整块隐藏）。取消 / 刷新会清掉待确认状态且保留数据。
/// </summary>
public sealed class TodoDoneDeleteTests : IDisposable
{
    private readonly string _root;
    private readonly TodoStore _store;

    public TodoDoneDeleteTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-todo-done-delete-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _store = new TodoStore(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root) && _root.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // 临时目录残留不影响断言；系统清理会回收。
        }
    }

    private TodoPageViewModel Page() => new(_store, () => null,
        ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());

    private string AddDone(string title, int order)
    {
        Assert.True(_store.AddTodo(title, title + " 原文", null, null, order, TodoOrigin.Manual,
            out var created, out var error), error);
        Assert.True(_store.UpdateTodo(created!.Id, item => item.Status = TodoStatus.Done, out var editError),
            editError);
        return created.Id;
    }

    [Fact]
    public async System.Threading.Tasks.Task DeleteDoneRow_DropsCount_And_HidesSectionWhenEmpty()
    {
        AddDone("已完成一", 0);
        AddDone("已完成二", 1);
        var page = Page();
        Assert.Equal("Done (2)", page.DoneHeader);
        Assert.True(page.HasDone);

        // 第一步：只挂确认条，数据不动。
        var first = page.Done[0];
        page.RequestDeleteTodoCommand.Execute(first);
        Assert.True(page.HasPendingDeleteTodo);
        Assert.Contains("已完成一", page.PendingDeleteTodoText);
        Assert.Contains("cannot be undone", page.PendingDeleteTodoText);
        Assert.NotNull(_store.Get(first.Id));
        Assert.Equal("Done (2)", page.DoneHeader);

        // 取消：清掉确认条，数据仍在。
        page.CancelDeleteTodoCommand.Execute(null);
        Assert.False(page.HasPendingDeleteTodo);
        Assert.Equal(2, _store.Load().Items.Count);
        Assert.Equal("Done (2)", page.DoneHeader);

        // 第二步：确认后删除。
        page.RequestDeleteTodoCommand.Execute(first);
        await page.ConfirmDeleteTodoCommand.ExecuteAsync(null);

        var remaining = Assert.Single(page.Done);
        Assert.Equal("已完成二", remaining.Title); // 顺序 order 0 在前，删的是「已完成一」。
        Assert.Equal("Done (1)", page.DoneHeader);
        Assert.True(page.HasDone);
        Assert.False(page.HasPendingDeleteTodo);
        Assert.NotNull(_store.Get(remaining.Id));

        page.RequestDeleteTodoCommand.Execute(page.Done[0]);
        await page.ConfirmDeleteTodoCommand.ExecuteAsync(null);

        Assert.Empty(page.Done);
        Assert.False(page.HasDone);
        Assert.Equal("Done (0)", page.DoneHeader);
        Assert.Empty(_store.Load().Items);
    }

    [Fact]
    public void Refresh_And_WindowEsc_Clear_PendingDelete_Without_Deleting()
    {
        AddDone("保留一", 0);
        var page = Page();
        var row = page.Done[0];

        page.RequestDeleteTodoCommand.Execute(row);
        Assert.True(page.HasPendingDeleteTodo);
        // 窗口 Esc 分支与刷新共用同一取消路径：数据保留、待确认状态清空。
        Assert.True(MainWindowViewModel.CancelPendingPageDeletes(page, null, null));
        Assert.False(page.HasPendingDeleteTodo);
        Assert.NotNull(_store.Get(row.Id));
        Assert.False(MainWindowViewModel.CancelPendingPageDeletes(page, null, null));

        page.RequestDeleteTodoCommand.Execute(page.Done[0]);
        page.RefreshCommand.Execute(null);
        Assert.False(page.HasPendingDeleteTodo);
        Assert.NotNull(_store.Get(row.Id));
        Assert.Equal("Done (1)", page.DoneHeader);
    }
}
