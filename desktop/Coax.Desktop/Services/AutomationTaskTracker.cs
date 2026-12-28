namespace Coax.Desktop.Services;

/// <summary>
/// C-27：fire-and-forget 回合作业跟踪。异常写日志并移除条目，退出收尾时有限等待不悬挂。
/// </summary>
internal sealed class AutomationTaskTracker
{
    private readonly object _gate = new();
    private readonly List<Task> _tasks = [];
    private readonly Action<Exception> _onFaulted;
    private readonly Action _onCanceled;
    private readonly TimeSpan _shutdownWait;

    public AutomationTaskTracker(Action<Exception> onFaulted, Action? onCanceled = null, TimeSpan? shutdownWait = null)
    {
        _onFaulted = onFaulted;
        _onCanceled = onCanceled ?? (() => { });
        _shutdownWait = shutdownWait ?? TimeSpan.FromSeconds(5);
    }

    public int Count
    {
        get
        {
            lock (_gate) return _tasks.Count;
        }
    }

    public void Track(Task task)
    {
        lock (_gate) _tasks.Add(task);
        _ = task.ContinueWith(t =>
        {
            // 先通知再摘除：观察 Count==0 的调用方要能看到已记录的异常（单测按这个次序断言）。
            if (t.IsFaulted)
            {
                var ex = t.Exception?.GetBaseException();
                if (ex is not null)
                {
                    try { _onFaulted(ex); }
                    catch (Exception) { /* 日志回调失败不影响跟踪 */ }
                }
            }
            else if (t.IsCanceled)
            {
                try { _onCanceled(); }
                catch (Exception) { /* 同上 */ }
            }
            lock (_gate) _tasks.Remove(t);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public async Task WaitForIdleAsync()
    {
        Task[] snapshot;
        lock (_gate) snapshot = [.. _tasks];
        if (snapshot.Length == 0) return;
        try
        {
            await Task.WhenAll(snapshot).WaitAsync(_shutdownWait).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 超时或失败都不阻塞退出；异常已由 Track 的续体记录。
        }
    }
}
