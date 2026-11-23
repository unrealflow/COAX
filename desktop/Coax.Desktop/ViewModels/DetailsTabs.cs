using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 右栏页签的种类。编号与既有 <c>DetailsTab</c>（0 工作台 / 1 文件 / 2 终端 / 3 检查器）保持一致，
/// 布局清单与快捷键都直接沿用这组数字。
/// </summary>
public enum DetailsTabKind
{
    Workbench = 0,
    Files = 1,
    Terminal = 2,
    Inspector = 3,
}

/// <summary>
/// 一条终端页签：独立 PTY + 独立视图模型（终端是唯一可多实例的 kind，其余 kind 每工作区一份）。
/// </summary>
public sealed class TerminalTabRow
{
    public required string Id { get; init; }

    /// <summary>页签标题（终端 1 / 终端 2 …），终止进程后标题保留到页签关闭为止。</summary>
    public required string Title { get; init; }

    public required TerminalViewModel Terminal { get; init; }
}

/// <summary>
/// 右栏页签条上的一行。终端按 <see cref="TerminalId"/> 区分多条，其余 kind 用 kind 编号当键。
/// 页签集合就地合并（按 <see cref="Key"/>），因此标题与高亮是可变属性、走变更通知。
/// </summary>
public sealed partial class DetailsTabRow : ObservableObject
{
    public required DetailsTabKind Kind { get; init; }

    /// <summary>终端页签的实例 id；其余 kind 为空。</summary>
    public string TerminalId { get; init; } = "";

    /// <summary>终端页签的视图模型（内容宿主按它挂 TerminalPanel）；其余 kind 为 null。</summary>
    public TerminalViewModel? Terminal { get; init; }

    public bool IsTerminal => Kind == DetailsTabKind.Terminal;

    /// <summary>页签条上的稳定键：终端取实例 id，其余取 kind 编号。</summary>
    public string Key => IsTerminal ? TerminalId : ((int)Kind).ToString();

    [ObservableProperty]
    private string _title = "";

    [ObservableProperty]
    private bool _isActive;

    /// <summary>页签图标（取自应用资源 <c>Themes/CoaxIcons.axaml</c>）。</summary>
    [ObservableProperty]
    private Geometry? _icon;
}
