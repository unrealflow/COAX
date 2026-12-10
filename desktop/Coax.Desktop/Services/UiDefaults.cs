using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services;

/// <summary>
/// 进程级默认实现（组合根晚于 ViewModel 构造时的兜底注入点）。
/// ViewModel 只引用这里的接口属性，不引用 Avalonia 实现类型。
/// </summary>
public static class UiDefaults
{
    public static IUiDispatcher Ui { get; set; } = AvaloniaUiDispatcher.Shared;

    public static IUiScheduler Scheduler { get; set; } = AvaloniaUiScheduler.Shared;

    public static IClipboardService CopyPaste { get; set; } = AvaloniaClipboardService.Shared;

    public static IWindowService Shell { get; set; } = AvaloniaWindowService.Shared;
}
