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
    private NavEntry? _navPalette;
    private NavEntry? _navTheme;
    private NavEntry? _navSettings;
    private NavEntry? _navAutomation;
    private NavEntry? _navTodo;
    private NavEntry? _navChannels;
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
        _navPalette = new NavEntry
        {
            Id = "palette",
            RailAutomationId = "paletteRailBtn",
            RowAutomationId = "paletteNav",
            Name = "命令面板",
            Sub = "搜索页面、命令与工作区",
            IconKey = "IconCommand",
            Command = TogglePaletteCommand,
            ToolTip = "命令面板 (Ctrl+K)",
            A11yName = "命令面板",
        };
        _navTheme = new NavEntry
        {
            Id = "theme",
            RailAutomationId = "ThemeButton",
            RowAutomationId = "themeNav",
            Name = "主题包",
            Sub = "配色与背景图",
            IconKey = "IconPalette",
            Command = ToggleThemeMenuCommand,
            ToolTip = "主题包：切换配色与背景图",
            A11yName = "主题包",
        };
        _navSettings = new NavEntry
        {
            Id = "settings",
            RailAutomationId = "settingsRailBtn",
            RowAutomationId = "settingsNav",
            Name = "设置",
            Sub = "批准、主题、终端与诊断",
            IconKey = "IconSettings",
            Command = ToggleSettingsCommand,
            ToolTip = "设置 (Ctrl+,)",
            A11yName = "设置",
        };
        _navAutomation = new NavEntry
        {
            Id = "automation",
            RailAutomationId = "automationRailBtn",
            RowAutomationId = "automationNavBtn",
            Name = "自动化任务",
            Sub = "定时 · 计划 · 运行记录",
            IconKey = "IconZap",
            Command = ToggleAutomationPageCommand,
            ToolTip = "自动化任务：按 cron 计划让 agent 执行",
            A11yName = "自动化任务",
            IsAutomation = true,
        };
        _navTodo = new NavEntry
        {
            Id = "todo",
            RailAutomationId = "todoRailBtn",
            RowAutomationId = "todoNav",
            Name = "TODO 队列",
            Sub = "队列 · 自动驾驶 · 证据复核",
            IconKey = "IconListChecks",
            Command = ToggleTodoPageCommand,
            ToolTip = "TODO 队列与自动驾驶",
            A11yName = "TODO 队列与自动驾驶",
            IsTodo = true,
        };
        _navChannels = new NavEntry
        {
            Id = "channels",
            RailAutomationId = "channelsRailBtn",
            RowAutomationId = "channelsNav",
            Name = "通知渠道",
            Sub = "飞书 · 渠道管理 · 测试",
            IconKey = "IconBell",
            Command = ToggleChannelsPageCommand,
            ToolTip = "通知渠道：飞书开关、渠道管理与逐渠道测试",
            A11yName = "通知渠道",
            IsChannels = true,
        };
        _navSuper = new NavEntry
        {
            Id = "super",
            RailAutomationId = "superRailBtn",
            RowAutomationId = "superEntryBtn",
            Name = "Super agent",
            Sub = "全局会话 · 建会话与跟进",
            IconKey = "IconSparkles",
            Command = ActivateSuperAgentCommand,
            ToolTip = "Super agent：全局会话（建会话、跟进 TODO、操作 Coax）",
            A11yName = "Super agent",
        };
        _navEntries = [_navPalette, _navTheme, _navSettings, _navAutomation, _navTodo, _navChannels, _navSuper];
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
        if (_navSuper is { } super)
        {
            super.IsActive = IsSuperSurface;
            super.BadgeVisible = HasSuperagentUnread;
            super.BadgeText = "新";
        }
    }

    partial void OnAutomationTaskCountChanged(int value) => SyncNavEntries();

    // ── X-07：左栏工作区与会话树过滤（不新增页面；匹配口径与设置过滤同为子串） ──

    [ObservableProperty] private string _sidebarFilter = "";

    partial void OnSidebarFilterChanged(string value) => Sidebar.ApplyFilter(value);

    partial void OnContextPanelOpenChanged(bool value)
    {
        if (!value) ContextPanelPinned = false;
    }

    // ── X-08：上下文用量面板固定 / 关闭 / 复制 ──

    [ObservableProperty] private bool _contextPanelPinned;

    [RelayCommand]
    private void ToggleContextPanel()
    {
        if (ContextPanelPinned)
        {
            CloseContextPanel();
            return;
        }
        ContextPanelPinned = true;
        ContextPanelOpen = true;
    }

    [RelayCommand]
    private void CloseContextPanel()
    {
        ContextPanelPinned = false;
        ContextPanelOpen = false;
    }

    [RelayCommand]
    private void CopyContextUsage()
    {
        var text = Composer.ContextPanel.BuildCopyText();
        if (!string.IsNullOrEmpty(text)) CopyRequested?.Invoke(text);
    }
}
