using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// X-01：左栏折叠 rail 与展开侧栏共用的单一入口清单项。
/// 两态渲染同一组 <see cref="MainWindowViewModel.NavEntries"/> 实例：名称、图标、命令、
/// ToolTip、无障碍名与角标状态只在这里维护，避免两套手写按钮漂移。
/// </summary>
public sealed partial class NavEntry : ObservableObject
{
    /// <summary>稳定标识（测试与状态同步用）。</summary>
    public required string Id { get; init; }

    /// <summary>折叠 rail 里的 AutomationId（保留既有值，例如 ThemeButton / channelsRailBtn / superRailBtn）。</summary>
    public string RailAutomationId { get; init; } = "";

    /// <summary>展开侧栏行里的 AutomationId（保留既有值，例如 channelsNav / superEntryBtn）。</summary>
    public string RowAutomationId { get; init; } = "";

    public required string Name { get; init; }

    public required string Sub { get; init; }

    /// <summary><c>Themes/CoaxIcons.axaml</c> 的资源键，由 <c>IconKeyConverter</c> 解成 Geometry。</summary>
    public required string IconKey { get; init; }

    public required IRelayCommand Command { get; init; }

    public required string ToolTip { get; init; }

    public string A11yName { get; init; } = "";

    public bool IsAutomation { get; init; }

    public bool IsTodo { get; init; }

    public bool IsChannels { get; init; }

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _badgeVisible;
    [ObservableProperty] private string _badgeText = "";
}
