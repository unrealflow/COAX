using System;
using System.IO;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>
/// 「已完成」分区的删除入口（2026-12-17）：<see cref="TodoPageViewModel.DeleteTodoCommand"/>
/// 对 Done 行生效，删完后计数回退、最后一删后 <see cref="TodoPageViewModel.HasDone"/> 变 false（整块隐藏）。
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
        Assert.Equal("已完成 (2)", page.DoneHeader);
        Assert.True(page.HasDone);

        await page.DeleteTodoCommand.ExecuteAsync(page.Done[0]);

        var remaining = Assert.Single(page.Done);
        Assert.Equal("已完成二", remaining.Title); // 顺序 order 0 在前，删的是「已完成一」。
        Assert.Equal("已完成 (1)", page.DoneHeader);
        Assert.True(page.HasDone);
        Assert.NotNull(_store.Get(remaining.Id));

        await page.DeleteTodoCommand.ExecuteAsync(page.Done[0]);

        Assert.Empty(page.Done);
        Assert.False(page.HasDone);
        Assert.Equal("已完成 (0)", page.DoneHeader);
        Assert.Empty(_store.Load().Items);
    }
}
