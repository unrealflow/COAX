using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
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

    /// <summary>源代码管理（git 变更列表 → Diff）。编号 5：4 留给 Agent 运行页。</summary>
    SourceControl = 5,

    /// <summary>VPN / mihomo 面板（进程级单例，窗口级页签）。</summary>
    Vpn = 6,
}

/// <summary>
/// 一条终端页签：独立 PTY + 独立视图模型（终端是唯一可多实例的 kind，其余 kind 每工作区一份）。
/// </summary>
public sealed partial class TerminalTabRow : ObservableObject
{
    public required string Id { get; init; }

    /// <summary>
    /// 创建时的名字（「终端 N」或存档标题）。布局清单只存它——shell 的临时标题不落盘。
    /// 用户重命名后这里改成新名字，并置 <see cref="UserTitled"/>，shell 标题不再覆盖。
    /// </summary>
    public string InitialTitle { get; set; } = "";

    /// <summary>用户显式改过名：OSC 0/2 / 前景命令不再重写页签文字（R1）。</summary>
    public bool UserTitled { get; set; }

    /// <summary>页签颜色（#RRGGBB；空 = 主题色）。随布局清单落盘（R1）。</summary>
    public string Color { get; set; } = "";

    /// <summary>页签图标资源键（如 <c>IconTerminal</c>；空 = 默认终端图标）。随布局清单落盘。</summary>
    public string IconKey { get; set; } = "";

    /// <summary>
    /// 页签标题。初始为「终端 N」；shell 经 OSC 0/2 改窗口标题或前景命令变化时刷新（VS Code 同义）。
    /// </summary>
    [ObservableProperty]
    private string _title = "";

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

    /// <summary>页签图标资源键（如 <c>IconTerminal</c>；空 = 默认）。</summary>
    [ObservableProperty]
    private string _iconKey = "";

    /// <summary>终端页签的自定义颜色（null = 主题色）；模板画成左侧细条。</summary>
    [ObservableProperty]
    private UiBrush? _accent;
}
