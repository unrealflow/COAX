using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// X-01：左栏单一入口清单（rail 与展开侧栏共用同一 <see cref="NavEntries"/> 实例）；
/// X-07：左栏工作区 / 会话树过滤；X-08：上下文用量面板的固定态、关闭与复制入口。
/// </summary>
public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<NavEntry>? _navEntries;
    private NavEntry? _navAutomation;
    private NavEntry? _navTodo;
    private NavEntry? _navChannels;
    private NavEntry? _navMail;
    private NavEntry? _navSuper;

    public IReadOnlyList<NavEntry> NavEntries
    {
        get
        {
            EnsureNavEntries();
            return _navEntries!;
        }
    }

    private void EnsureNavEntries()
    {
        if (_navEntries is not null) return;
        _navAutomation = new NavEntry
        {
            Id = "automation",
            RailAutomationId = "automationRailBtn",
            RowAutomationId = "automationNavBtn",
            Name = "Automation",
            IconKey = "IconZap",
            Command = ToggleAutomationPageCommand,
            ToolTip = "Automation: run agent jobs on a cron schedule",
            A11yName = "Automation",
            IsAutomation = true,
        };
        _navTodo = new NavEntry
        {
            Id = "todo",
            RailAutomationId = "todoRailBtn",
            RowAutomationId = "todoNav",
            Name = "TODO queue",
            IconKey = "IconListChecks",
            Command = ToggleTodoPageCommand,
            ToolTip = "TODO queue and autopilot",
            A11yName = "TODO queue and autopilot",
            IsTodo = true,
        };
        _navChannels = new NavEntry
        {
            Id = "channels",
            RailAutomationId = "channelsRailBtn",
            RowAutomationId = "channelsNav",
            Name = "Notifications",
            IconKey = "IconBell",
            Command = ToggleChannelsPageCommand,
            ToolTip = "Notifications: Feishu switches, channel management and per-channel tests",
            A11yName = "Notifications",
            IsChannels = true,
        };
        _navSuper = new NavEntry
        {
            Id = "super",
            RailAutomationId = "superRailBtn",
            RowAutomationId = "superEntryBtn",
            Name = "Super agent",
            IconKey = "IconSparkles",
            Command = ActivateSuperAgentCommand,
            ToolTip = "Super agent: global session (create sessions, follow up on TODOs, operate Coax)",
            A11yName = "Super agent",
        };
        _navMail = new NavEntry
        {
            Id = "mail",
            RailAutomationId = "mailRailBtn",
            RowAutomationId = "mailNav",
            Name = "Mailbox",
            IconKey = "IconMail",
            Command = ToggleMailPageCommand,
            ToolTip = "Mailbox: IMAP inbox, rule engine and agent dispatch",
            A11yName = "Mailbox",
        };
        _navEntries = [_navAutomation, _navTodo, _navChannels, _navMail, _navSuper];
        SyncNavEntriesCore();
    }

    /// <summary>把页面 / 未读 / 角标状态映射回清单项（两态渲染共享同一状态）。</summary>
    internal void SyncNavEntries()
    {
        if (_navEntries is null) return;
        SyncNavEntriesCore();
    }

    private void SyncNavEntriesCore()
    {
        if (_navAutomation is { } automation)
        {
            automation.IsActive = AutomationPageOpen;
            automation.BadgeVisible = HasAutomationBadge;
            automation.BadgeText = AutomationTaskCountText;
        }
        if (_navTodo is { } todo) todo.IsActive = TodoPageOpen;
        if (_navChannels is { } channels) channels.IsActive = ChannelsPageOpen;
        if (_navMail is { } mail) mail.IsActive = MailPageOpen;
        if (_navSuper is { } super)
        {
            super.IsActive = IsSuperSurface;
            super.BadgeVisible = HasSuperagentUnread;
            super.BadgeText = "New";
        }
    }

    partial void OnAutomationTaskCountChanged(int value) => SyncNavEntries();

    // ── X-07：左栏工作区与会话树过滤（不新增页面；匹配口径与设置过滤同为子串） ──

    [ObservableProperty] private string _sidebarFilter = "";

    partial void OnSidebarFilterChanged(string value) => Sidebar.ApplyFilter(value);
}
