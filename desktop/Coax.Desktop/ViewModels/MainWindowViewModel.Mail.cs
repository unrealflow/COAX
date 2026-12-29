using Coax.Desktop.Services;
using Coax.Desktop.Services.Mail;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 邮箱并列面板的窗口接线：与 TODO / 自动化 / 通知渠道同级，都走 <see cref="ShowMainPanel"/>。
/// 收信与派发在独立的 Coax.MailService 进程里，面板只经 MCP 工具读写。
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// 邮件规则 <c>target=todo</c> 的落点：写入目标工作区 TODO 队列，由自动驾驶按自己的空闲门禁认领。
    /// 不在这里强制启动，避免抢用户正在用的工作区。
    /// </summary>
    private async Task<MailTodoDispatchResult> CreateMailTodoAsync(MailTodoRequest request, CancellationToken ct)
    {
        try
        {
            return await _ui.InvokeAsync(() => CreateMailTodoOnUi(request), UiDispatchPriority.Background)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return MailTodoDispatchResult.Fail("cancelled");
        }
        catch (Exception ex)
        {
            return MailTodoDispatchResult.Fail(ex.GetType().Name + ": " + ex.Message);
        }
    }

    private MailTodoDispatchResult CreateMailTodoOnUi(MailTodoRequest request)
    {
        if (WorkspaceLauncher.Normalize(request.Workspace) is not { } path)
        {
            AddLog($"邮件规则 {request.RuleName} 无法创建 TODO：工作区不存在（{request.Workspace}）", "mail");
            return MailTodoDispatchResult.Drop("workspace not found: " + request.Workspace);
        }
        if (WorkspaceStateFor(path, create: true) is not { } state)
        {
            AddLog($"邮件规则 {request.RuleName} 无法创建 TODO：工作区状态不可用（{path}）", "mail");
            return MailTodoDispatchResult.Drop("workspace state unavailable: " + path);
        }

        // 有运行时才有自动驾驶；非驻留工作区也要建一次，否则 TODO 只会停在队列里。
        _ = EnsureWorkspaceRuntime(state);

        var store = state.TodoStore;
        var id = MailTodoPlanner.Id(request.AccountId, request.MessageId, request.RuleId);
        if (store.Get(id) is not null) return MailTodoDispatchResult.Created(id);

        var snapshot = store.Load();
        if (snapshot.LoadError is not null)
            return MailTodoDispatchResult.Fail("TODO queue unreadable: " + snapshot.LoadError);
        var order = snapshot.Items
            .Where(item => item.Status == TodoStatus.Pending)
            .Select(item => item.Order)
            .DefaultIfEmpty(0)
            .Max() + 1;

        var title = MailTodoPlanner.Title(request.Subject, request.RuleName);
        if (!store.AddTodo(title, request.Prompt, null, null, order, TodoOrigin.Agent,
                out var created, out var error, id) || created is null)
            return MailTodoDispatchResult.Fail(error ?? "TODO write failed");

        AddLog($"邮件规则 {request.RuleName} 创建 TODO {created.ShortId}（{path}）", "mail");
        return MailTodoDispatchResult.Created(created.Id);
    }

    /// <summary>邮箱页是否占据主区（派生自主面板）。</summary>
    public bool MailPageOpen => CurrentMainPanel == MainPanel.Mail;

    /// <summary>邮箱页视图模型；首次打开才创建。</summary>
    [ObservableProperty]
    private MailPageViewModel? _mailPage;

    private void EnsureMailPage()
    {
        if (MailPage is null)
        {
            MailPage = new MailPageViewModel(CloseMailPage, ShowToast,
                action => _ui.Post(action));
        }
        else
        {
            MailPage.RefreshCommand.Execute(null);
        }
        OnPropertyChanged(nameof(MailPage));
    }

    [RelayCommand]
    private void OpenMailPage() => ShowMainPanel(MainPanel.Mail);

    [RelayCommand]
    private void CloseMailPage()
    {
        if (CurrentMainPanel == MainPanel.Mail) ShowMainPanel(MainPanel.Conversation);
    }

    [RelayCommand]
    private void ToggleMailPage() =>
        ShowMainPanel(CurrentMainPanel == MainPanel.Mail ? MainPanel.Conversation : MainPanel.Mail);
}
