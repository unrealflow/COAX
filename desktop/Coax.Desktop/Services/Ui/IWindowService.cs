namespace Coax.Desktop.Services.Ui;

/// <summary>
/// 窗口边界（plan §2.4）：任务栏提示 / 激活 / 前台判定。
/// VM 与服务只表达意图，具体窗口由宿主在创建时登记。
/// </summary>
public interface IWindowService
{
    /// <summary>窗口是否在前台（含最小化的隐藏态判断由实现负责）。</summary>
    bool IsActive { get; }

    /// <summary>请求任务栏闪烁；非 Windows 或窗口未登记时空操作。</summary>
    void FlashTaskbar();

    /// <summary>把窗口带回前台。</summary>
    void Activate();

    /// <summary>原生窗口句柄；未登记为 0。</summary>
    nint Handle { get; }

    /// <summary>已请求的任务栏闪烁次数（探针断言用）。</summary>
    int FlashCount { get; }
}
