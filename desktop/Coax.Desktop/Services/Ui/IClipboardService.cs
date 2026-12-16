using System.Threading.Tasks;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// 剪贴板边界（plan §2.4）：VM 只表达「复制这段文本」，不拿 <c>TopLevel</c>。
/// </summary>
public interface IClipboardService
{
    Task SetTextAsync(string text);

    /// <summary>
    /// 写剪贴板并报告结果：窗口未挂载 / 剪贴板被其它进程占用而重试耗尽时返回 false，
    /// 调用方据此给出可见反馈（复制族菜单不得静默失败）。
    /// </summary>
    Task<bool> TrySetTextAsync(string text);

    Task<string?> GetTextAsync();
}
