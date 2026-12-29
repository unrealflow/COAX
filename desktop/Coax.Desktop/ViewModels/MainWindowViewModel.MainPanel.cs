using System.Threading.Tasks;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 主面板路由（面板路由文档 §5.1 / §5.6）：<see cref="CurrentMainPanel"/> 是唯一事实来源，
/// <c>TodoPageOpen</c> / <c>AutomationPageOpen</c> 只是它的派生属性（命令层保持兼容）。
/// 互斥、不写盘、切工作区保持面板类型。
/// </summary>
public sealed partial class MainWindowViewModel
{
    private MainPanel _currentMainPanel = MainPanel.Conversation;

    /// <summary>当前主面板；重启回 Conversation，不进入布局落盘。</summary>
    public MainPanel CurrentMainPanel => _currentMainPanel;

    /// <summary>顶层页占据主区：右栏释放列宽、会话子树隐藏但常驻。</summary>
    public bool MainPanelActive => _currentMainPanel != MainPanel.Conversation;

    /// <summary>会话子树（页头 / 会话流 / 输入卡）是否可见。</summary>
    public bool IsConversationPanel => _currentMainPanel == MainPanel.Conversation;

    /// <summary>右栏外框可见性：顶层页打开时释放列宽，但用户的 DetailsOpen 偏好原样保留。</summary>
    public bool DetailsPanelVisible => DetailsOpen && !MainPanelActive;

    /// <summary>
    /// 主面板统一入口：TODO / 自动化 / 通知渠道互斥；Conversation 收口所有页面（停刷新计时器）。
    /// 打开页面同时收起浮层与右栏拾取器，避免浮层压在页面之上。
    /// </summary>
    public void ShowMainPanel(MainPanel panel)
    {
        switch (panel)
        {
            case MainPanel.Todo:
                EnsureTodoPage();
                _state.TodoPage?.Open();
                // 打开页面即启动调度循环（enabled=false 时循环只报 Disabled，不写盘）。
                if (_state.Runtime is { } runtime) _ = Task.Run(() => runtime.Autopilot?.Start());
                AutomationPage?.ClosePage();
                break;
            case MainPanel.Automation:
                EnsureAutomationPage();
                _state.TodoPage?.ClosePage();
                break;
            case MainPanel.Channels:
                EnsureNotificationChannelsPage();
                _state.TodoPage?.ClosePage();
                AutomationPage?.ClosePage();
                break;
            case MainPanel.Mail:
                EnsureMailPage();
                _state.TodoPage?.ClosePage();
                AutomationPage?.ClosePage();
                break;
            case MainPanel.Conversation:
                _state.TodoPage?.ClosePage();
                AutomationPage?.ClosePage();
                break;
        }

        if (_currentMainPanel != panel)
        {
            _currentMainPanel = panel;
            OnPropertyChanged(nameof(CurrentMainPanel));
            OnPropertyChanged(nameof(MainPanelActive));
            OnPropertyChanged(nameof(IsConversationPanel));
            OnPropertyChanged(nameof(DetailsPanelVisible));
            OnPropertyChanged(nameof(TodoPageOpen));
            OnPropertyChanged(nameof(AutomationPageOpen));
            OnPropertyChanged(nameof(ChannelsPageOpen));
            OnPropertyChanged(nameof(MailPageOpen));
            SyncNavEntries();
        }

        if (panel == MainPanel.Conversation) return;
        PaletteOpen = false;
        DetailsPickerOpen = false;
    }
}
