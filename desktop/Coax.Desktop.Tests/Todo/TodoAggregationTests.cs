using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>
/// TODO 面板的跨工作区聚合视图：来源标签与工作区清单一致、工作区 / 状态筛选可叠加、
/// 单工作区读取失败可见且不丢其它工作区、合并后顺序稳定。
/// </summary>
public sealed class TodoAggregationTests : IDisposable
{
    private readonly string _root;
    private readonly string _alphaPath;
    private readonly string _betaPath;
    private readonly string _gammaPath;
    private readonly TodoStore _alpha;
    private readonly TodoStore _beta;
    private readonly TodoStore _gamma;

    public TodoAggregationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-todo-aggregate-" + Guid.NewGuid().ToString("N")[..8]);
        _alphaPath = Directory.CreateDirectory(Path.Combine(_root, "alpha-ws")).FullName;
        _betaPath = Directory.CreateDirectory(Path.Combine(_root, "beta-ws")).FullName;
        _gammaPath = Directory.CreateDirectory(Path.Combine(_root, "gamma-ws")).FullName;
        _alpha = new TodoStore(_alphaPath);
        _beta = new TodoStore(_betaPath);
        _gamma = new TodoStore(_gammaPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root) &&
                _root.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // 临时目录残留不影响断言；系统清理会回收。
        }
    }

    private IReadOnlyList<TodoWorkspaceSource> Sources() =>
        new[] { _alpha, _beta, _gamma }
            .Select(store => new TodoWorkspaceSource(store.WorkspacePath,
                WorkspaceLauncher.DisplayName(store.WorkspacePath), store))
            .ToList();

    private TodoPageViewModel Page(string currentPath) =>
        new(_alpha, () => null, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler(),
            workspaces: Sources, currentWorkspace: () => currentPath);

    private static string Add(TodoStore store, string title, int order, TodoStatus status = TodoStatus.Pending)
    {
        Assert.True(store.AddTodo(title, title + " 原文", null, null, order, TodoOrigin.Manual,
            out var created, out var error), error);
        if (status != TodoStatus.Pending)
        {
            Assert.True(store.UpdateTodo(created!.Id, item => item.Status = status, out var editError), editError);
        }
        return created!.Id;
    }

    private static string[] Ids(IEnumerable<TodoRowViewModel> rows) => rows.Select(row => row.Id).ToArray();

    [Fact]
    public void AggregatesRowsFromEveryWorkspace_WithListLabels()
    {
        Add(_alpha, "alpha-1", 0);
        Add(_beta, "beta-1", 0);
        Add(_beta, "beta-2", 1, TodoStatus.Blocked);
        var page = Page(_alphaPath);

        var pending = page.Pending.Concat(page.NeedsYou).ToList();
        Assert.Equal(3, pending.Count);
        Assert.Equal(2, pending.Select(row => row.WorkspacePath).Distinct().Count());
        foreach (var row in pending)
        {
            Assert.False(string.IsNullOrWhiteSpace(row.WorkspaceLabel));
            Assert.NotEqual("Unknown", row.WorkspaceLabel);
            Assert.Equal(WorkspaceLauncher.DisplayName(row.WorkspacePath), row.WorkspaceLabel);
        }
        Assert.True(pending
            .Single(row => row.WorkspacePath == _alphaPath).IsCurrentWorkspace);
        Assert.False(pending
            .First(row => row.WorkspacePath == _betaPath).IsCurrentWorkspace);
        // 归属提示带完整路径，可悬停核对。
        Assert.Contains(_betaPath, page.Pending.First(row => row.WorkspacePath == _betaPath).WorkspaceTip);
        Assert.Contains("3 workspaces", page.StatsText);
        Assert.Equal(new[]
        {
            "All Workspaces", "Current Workspace Only", WorkspaceLauncher.DisplayName(_alphaPath),
            WorkspaceLauncher.DisplayName(_betaPath), WorkspaceLauncher.DisplayName(_gammaPath),
        }, page.WorkspaceFilters.ToArray());
        Assert.False(page.IsFiltered);
    }

    [Fact]
    public void WorkspaceFilter_AllCurrentAndSpecific()
    {
        Add(_alpha, "alpha-1", 0);
        Add(_beta, "beta-1", 0);
        Add(_gamma, "gamma-1", 0);
        var page = Page(_alphaPath);

        page.WorkspaceFilterIndex = 1;
        Assert.Equal(["alpha-1"], page.Pending.Select(row => row.Title).ToArray());
        Assert.True(page.IsFiltered);

        var betaIndex = page.WorkspaceFilters.IndexOf(WorkspaceLauncher.DisplayName(_betaPath));
        Assert.True(betaIndex >= 2);
        page.WorkspaceFilterIndex = betaIndex;
        Assert.Equal(["beta-1"], page.Pending.Select(row => row.Title).ToArray());

        page.WorkspaceFilterIndex = 0;
        Assert.Equal(3, page.Pending.Count);
    }

    [Fact]
    public void StatusFilter_StacksWithWorkspaceFilter()
    {
        Add(_alpha, "alpha-pending", 0);
        Add(_alpha, "alpha-running", 0, TodoStatus.Running);
        Add(_alpha, "alpha-done", 0, TodoStatus.Done);
        Add(_beta, "beta-blocked", 0, TodoStatus.Blocked);
        Add(_beta, "beta-review", 2, TodoStatus.Review);
        Add(_beta, "beta-pending", 1);
        var page = Page(_alphaPath);

        // 状态 3 = 待 Super 验证。
        page.StatusFilterIndex = 3;
        Assert.Equal(["beta-review"], page.Review.Select(row => row.Title).ToArray());
        Assert.Empty(page.NeedsYou);

        // 状态 4 = 需你处理；叠加工作区筛选后只剩 beta 的阻塞项。
        page.StatusFilterIndex = 4;
        Assert.Equal(["beta-blocked"], page.NeedsYou.Select(row => row.Title).ToArray());
        Assert.Empty(page.Pending);
        Assert.Empty(page.Running);

        var betaIndex = page.WorkspaceFilters.IndexOf(WorkspaceLauncher.DisplayName(_betaPath));
        page.WorkspaceFilterIndex = betaIndex;
        Assert.Equal(["beta-blocked"], page.NeedsYou.Select(row => row.Title).ToArray());

        // 工作区 = beta、状态 = 待做：只剩 beta 的待做项。
        page.StatusFilterIndex = 1;
        Assert.Equal(["beta-pending"], page.Pending.Select(row => row.Title).ToArray());

        // 工作区 = 当前、状态 = 进行中 / 已完成。
        page.WorkspaceFilterIndex = 1;
        page.StatusFilterIndex = 2;
        Assert.Equal(["alpha-running"], page.Running.Select(row => row.Title).ToArray());
        page.StatusFilterIndex = 5;
        Assert.Equal(["alpha-done"], page.Done.Select(row => row.Title).ToArray());

        // 筛到空：空态用「被筛掉」的文案，不是「队列为空」。
        page.StatusFilterIndex = 3;
        Assert.True(page.IsEmpty);
        Assert.True(page.IsFiltered);
        Assert.Equal("No matching TODOs", page.EmptyTitle);
    }

    [Fact]
    public void FailedWorkspace_IsVisibleAndOtherRowsSurvive()
    {
        Add(_alpha, "alpha-1", 0);
        Add(_beta, "beta-1", 0);
        var page = Page(_alphaPath);
        Assert.Empty(page.LoadErrorText);

        File.WriteAllText(_beta.QueuePath, "{ this is not a queue");
        page.RefreshCommand.Execute(null);

        Assert.True(page.HasLoadError);
        Assert.Contains(WorkspaceLauncher.DisplayName(_betaPath), page.LoadErrorText);
        // 失败工作区被隔离后条目为空，但其它工作区照常显示，且头牌可见。
        Assert.Equal(["alpha-1"], page.Pending.Select(row => row.Title).ToArray());
        Assert.Contains("failed to load", page.StatsText);
    }

    [Fact]
    public void Ordering_IsStableAcrossRefreshes()
    {
        if (File.Exists(_alpha.QueuePath)) File.Delete(_alpha.QueuePath);
        if (File.Exists(_beta.QueuePath)) File.Delete(_beta.QueuePath);
        var clock = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var alpha = new TodoStore(_alphaPath, now: () => clock);
        var beta = new TodoStore(_betaPath, now: () => clock);

        Add(beta, "beta-order2", 2);
        clock = clock.AddMinutes(1);
        Add(alpha, "alpha-order2", 2);
        clock = clock.AddMinutes(1);
        Add(beta, "beta-order0", 0);
        clock = clock.AddMinutes(1);
        Add(alpha, "alpha-order0", 0);
        clock = clock.AddMinutes(5);
        Add(alpha, "alpha-order0-newer", 0);

        var sources = new List<TodoWorkspaceSource>
        {
            new(alpha.WorkspacePath, WorkspaceLauncher.DisplayName(alpha.WorkspacePath), alpha),
            new(beta.WorkspacePath, WorkspaceLauncher.DisplayName(beta.WorkspacePath), beta),
        };
        var page = new TodoPageViewModel(alpha, () => null, ui: new SynchronousUiDispatcher(),
            scheduler: new ManualUiScheduler(), workspaces: () => sources,
            currentWorkspace: () => _alphaPath);

        var first = Ids(page.Pending);
        page.RefreshCommand.Execute(null);
        var second = Ids(page.Pending);
        Assert.Equal(first, second);

        // 工作区 label → 工作区内 order → 更新时间（新在前）。
        Assert.Equal(["alpha-order0-newer", "alpha-order0", "alpha-order2",
            "beta-order0", "beta-order2"], page.Pending.Select(row => row.Title).ToArray());
    }

    [Fact]
    public void SingleStoreMode_StillWorksWithoutProvider()
    {
        Add(_alpha, "alpha-1", 0);
        var page = new TodoPageViewModel(_alpha, () => null, ui: new SynchronousUiDispatcher(),
            scheduler: new ManualUiScheduler());
        Assert.Equal(["alpha-1"], page.Pending.Select(row => row.Title).ToArray());
        Assert.Equal(WorkspaceLauncher.DisplayName(_alphaPath), page.Pending[0].WorkspaceLabel);
        Assert.True(page.Pending[0].IsCurrentWorkspace);
        Assert.Equal(3, page.WorkspaceFilters.Count);
        page.WorkspaceFilterIndex = 2;
        Assert.Equal(["alpha-1"], page.Pending.Select(row => row.Title).ToArray());
    }
}
