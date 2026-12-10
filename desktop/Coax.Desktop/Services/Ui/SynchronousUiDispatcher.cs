namespace Coax.Desktop.Services.Ui;

/// <summary>测试实现：同步执行，<see cref="CheckAccess"/> 恒为真，不依赖 UI 线程。</summary>
public sealed class SynchronousUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => true;

    public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) => action();

    public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        action();
        return Task.CompletedTask;
    }

    public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal) => action();

    public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        Task.FromResult(action());

    public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        action();
}
