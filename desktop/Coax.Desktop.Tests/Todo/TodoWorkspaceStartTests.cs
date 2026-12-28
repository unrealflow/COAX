using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>
/// TODO 不依赖工作区激活：Start 用条目所属工作区的调度器，窗口侧按需建后台运行时。
/// </summary>
public sealed class TodoWorkspaceStartTests : IDisposable
{
    private readonly string _root;
    private readonly string _alphaPath;
    private readonly string _betaPath;
    private readonly TodoStore _alpha;
    private readonly TodoStore _beta;

    public TodoWorkspaceStartTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-todo-start-" + Guid.NewGuid().ToString("N")[..8]);
        _alphaPath = Directory.CreateDirectory(Path.Combine(_root, "alpha-ws")).FullName;
        _betaPath = Directory.CreateDirectory(Path.Combine(_root, "beta-ws")).FullName;
        _alpha = new TodoStore(_alphaPath);
        _beta = new TodoStore(_betaPath);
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
        new[] { _alpha, _beta }
            .Select(store => new TodoWorkspaceSource(store.WorkspacePath,
                WorkspaceLauncher.DisplayName(store.WorkspacePath), store))
            .ToList();

    [Fact]
    public async Task Start_From_Another_Workspace_Asks_That_Workspace_And_Does_Not_Require_Switching()
    {
        Assert.True(_beta.AddTodo("beta-start", "正文", null, null, 0, TodoOrigin.Manual,
            out var created, out var error), error);
        string? asked = null;
        var page = new TodoPageViewModel(_alpha, () => null,
            ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler(),
            workspaces: Sources, currentWorkspace: () => _alphaPath,
            autopilotFor: path =>
            {
                asked = path;
                return null;
            });

        var row = page.Pending.Single(candidate => candidate.Id == created!.Id);
        await page.StartTodoCommand.ExecuteAsync(row);

        Assert.Equal(_betaPath, asked, ignoreCase: true);
        Assert.DoesNotContain("switch", page.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Could not start the runtime", page.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TodoAutopilotForWorkspace_Builds_Background_Runtime_Without_Switching_View()
    {
        MainWindowViewModel? vm = null;
        WorkspaceRuntime? runtime = null;
        try
        {
            vm = new MainWindowViewModel(cwd: _alphaPath, ui: new SynchronousUiDispatcher(),
                scheduler: new ManualUiScheduler());
            var host = new WorkspaceHost();
            vm.Host = host;

            var autopilot = vm.TodoAutopilotForWorkspace(_betaPath);

            Assert.NotNull(autopilot);
            Assert.Equal(_alphaPath, vm.Cwd, ignoreCase: true);
            var beta = vm.ProbeWorkspaceAt(_betaPath);
            Assert.NotNull(beta);
            runtime = beta!.Runtime;
            Assert.NotNull(runtime);
            Assert.Same(autopilot, runtime!.Autopilot);
        }
        finally
        {
            if (runtime is not null)
            {
                try { await runtime.DisposeAsync(); } catch (Exception) { /* 退出期竞态 */ }
            }
            vm?.DetachSharedEvents();
        }
    }
}
