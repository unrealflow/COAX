using Avalonia.Threading;

namespace Coax.Desktop.Services.Ui;

/// <summary>Avalonia 生产实现：把语义档位映射到 <see cref="DispatcherPriority"/>。</summary>
public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    /// <summary>进程内默认实例（组合根注册它；未注入时的兼容回退）。</summary>
    public static AvaloniaUiDispatcher Shared { get; } = new();

    public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        Dispatcher.UIThread.Post(action, Map(priority));

    public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        Dispatcher.UIThread.InvokeAsync(action, Map(priority)).GetTask();

    public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        Dispatcher.UIThread.InvokeAsync(action, Map(priority));

    public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        Dispatcher.UIThread.InvokeAsync(action, Map(priority)).GetTask();

    public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        Dispatcher.UIThread.InvokeAsync(action, Map(priority));

    private static DispatcherPriority Map(UiDispatchPriority priority) => priority switch
    {
        UiDispatchPriority.Background => DispatcherPriority.Background,
        UiDispatchPriority.ContextIdle => DispatcherPriority.ContextIdle,
        UiDispatchPriority.Loaded => DispatcherPriority.Loaded,
        UiDispatchPriority.Send => DispatcherPriority.Send,
        _ => DispatcherPriority.Normal,
    };
}
