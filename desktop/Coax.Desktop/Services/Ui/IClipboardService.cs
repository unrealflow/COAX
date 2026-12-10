using System.Threading.Tasks;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// 剪贴板边界（plan §2.4）：VM 只表达「复制这段文本」，不拿 <c>TopLevel</c>。
/// </summary>
public interface IClipboardService
{
    Task SetTextAsync(string text);

    Task<string?> GetTextAsync();
}
