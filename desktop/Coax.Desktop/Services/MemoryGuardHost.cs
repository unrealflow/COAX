namespace Coax.Desktop.Services;

/// <summary>
/// U-05：组合根托管的进程级 <see cref="MemoryGuard"/> worker 生命周期。
/// 当前作为独立宿主注册在 <see cref="AppServices"/>；B4-2 把进程级服务统一收口时可直接接管。
/// </summary>
public sealed class MemoryGuardHost : IAsyncDisposable, IDisposable
{
    private int _started;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        MemoryGuard.Start();
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _started, 0) == 0) return;
        MemoryGuard.Stop();
    }

    public void Dispose() => Stop();

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}
