namespace Coax.Desktop.ViewModels;

/// <summary>
/// 右栏底部状态栏的窗口级接线：持有聚合 VM 与 Git 按钮，并在工作区切换 / 窗口激活 /
/// 回合结束 / 源代码管理刷新时触发重扫。按钮通过 <see cref="IStatusBarItem"/> 注册。
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>右栏底部状态栏（独立于页签集合，右键菜单按按钮显隐）。</summary>
    public StatusBarViewModel StatusBar { get; }

    private readonly GitStatusBarItem _gitStatus;

    /// <summary>重扫当前工作区的 Git 状态（后台线程；并发请求合并）。</summary>
    public void RefreshStatusBarGit() => _ = _gitStatus.RefreshAsync();
}
