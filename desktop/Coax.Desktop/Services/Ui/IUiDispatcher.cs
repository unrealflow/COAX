namespace Coax.Desktop.Services.Ui;

/// <summary>调度优先级：只暴露语义档位，VM 不引用 Avalonia 的 <c>DispatcherPriority</c>。</summary>
public enum UiDispatchPriority
{
    /// <summary>普通（布局 / 绑定的默认档）。</summary>
    Normal = 0,

    /// <summary>输入优先于后台工作；后台回放 / 长解析用这一档。</summary>
    Background = 1,

    /// <summary>空闲才跑：目录扫描这类可无限延后的工作。</summary>
    ContextIdle = 2,

    /// <summary>布局与首帧绑定完成之后（Avalonia 的 Loaded 档）。</summary>
    Loaded = 3,

    /// <summary>立即发送：用于必须同步落位的收尾（Avalonia 的 Send 档）。</summary>
    Send = 4,
}

/// <summary>
/// UI 线程调度边界（M1）：ViewModel 只依赖本接口，不直接引用 <c>Avalonia.Threading.Dispatcher</c>。
/// 生产实现包 Avalonia，测试实现同步执行，从而让 VM 可以在无 UI 进程内构造与断言。
/// </summary>
public interface IUiDispatcher
{
    /// <summary>当前线程是否就是 UI 线程。</summary>
    bool CheckAccess();

    /// <summary>投递一项工作；已在 UI 线程时仍按队列语义排队（与 Avalonia Post 一致）。</summary>
    void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal);

    /// <summary>在 UI 线程执行并等待完成。</summary>
    Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal);

    /// <summary>在 UI 线程执行异步工作并等待完成。</summary>
    Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal);

    /// <summary>在 UI 线程求值并等待结果。</summary>
    Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal);

    /// <summary>在 UI 线程执行异步求值并等待结果。</summary>
    Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal);
}
