using Coax.Desktop.Services.Mail;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 邮箱并列面板的窗口接线：与 TODO / 自动化 / 通知渠道同级，都走 <see cref="ShowMainPanel"/>。
/// 收信与派发在进程级 <see cref="MailInboxHost"/> 里，面板只读快照并编辑账户 / 规则。
/// </summary>
public sealed partial class MainWindowViewModel
{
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
                action => _ui.Post(action), MailInboxHost.Service);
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
