using System.Diagnostics;

namespace Coax.Desktop.Services;

/// <summary>
/// U-04：UI 事件处理器里 <c>async void</c> 的异常收口：所有异常就地观察并记录，
/// 不让它从同步上下文逃逸成进程级未处理异常。
/// </summary>
public static class UiEventHandler
{
    /// <summary>测试观察缝：异常已记录后回调一次（仅测试订阅）。</summary>
    internal static Action<string, Exception>? ObserverForTest { get; set; }

    /// <summary>发起一次事件处理（给事件系统返回 void）；异常由 <see cref="RunAsync"/> 捕获并记录。</summary>
    public static void Fire(Func<Task> action, string scope)
    {
        _ = RunAsync(action, scope);
    }

    /// <summary>执行事件处理并隔离异常；测试可直接 await 验证异常被捕获与记录。</summary>
    internal static async Task RunAsync(Func<Task> action, string scope)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Report(scope, ex);
        }
    }

    /// <summary>记录一次被隔离的事件异常：写诊断追踪并通知测试观察者。</summary>
    public static void Report(string scope, Exception ex)
    {
        Trace.WriteLine($"[ui-event] {scope}: {ex.GetType().Name}: {ex.Message}");
        ObserverForTest?.Invoke(scope, ex);
    }
}
