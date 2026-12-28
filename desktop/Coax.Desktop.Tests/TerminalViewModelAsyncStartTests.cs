using System.Collections.Concurrent;
using System.Diagnostics;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 新建终端不阻塞 UI 线程：控件模式的启动（拉宿主 / 附着 PTY）必须在后台完成，
/// 主线程只翻「Starting…」状态，连接就绪后经 <see cref="TerminalViewModel.ControlConnectionReady"/> 交给面板。
/// </summary>
public class TerminalViewModelAsyncStartTests
{
    private static TerminalViewModel Create(BlockingRegistry registry, Action<Action> post, string sessionId = "term-1")
        => new("C:\\", post, shellIntegration: false, sessionId: sessionId, sessions: registry);

    [Fact]
    public void EnsureStartedAsync_DoesNotBlockCaller()
    {
        using var registry = new BlockingRegistry();
        var queue = new ConcurrentQueue<Action>();
        var vm = Create(registry, queue.Enqueue);
        var ready = 0;
        vm.ControlConnectionReady += () => Interlocked.Increment(ref ready);

        var clock = Stopwatch.StartNew();
        vm.EnsureStartedAsync();
        var callerMs = clock.Elapsed.TotalMilliseconds;

        Assert.True(callerMs < 200, $"EnsureStartedAsync 阻塞了 {callerMs:0} ms");
        Assert.True(vm.ControlStartPending);
        Assert.False(vm.Running);
        Assert.Equal("Starting terminal…", vm.StatusText);
        Assert.Equal(0, Volatile.Read(ref ready));
        Assert.Null(vm.TryTakeControlConnection());

        registry.Release();
        DrainUntilDone(vm, queue);

        Assert.Equal(1, Volatile.Read(ref ready));
        Assert.True(vm.Running);
        var connection = vm.TryTakeControlConnection();
        Assert.NotNull(connection);
        Assert.Same(registry.Session, connection!.Session);
        Assert.Null(vm.TryTakeControlConnection());
        Assert.True(vm.ControlStartMs >= 0);
    }

    [Fact]
    public void EnsureStartedAsync_WhilePending_AttachesOnce()
    {
        using var registry = new BlockingRegistry();
        var queue = new ConcurrentQueue<Action>();
        var vm = Create(registry, queue.Enqueue);

        vm.EnsureStartedAsync();
        // 后台任务先真的进到 Attach，再发第二次请求：否则量到的可能只是「任务还没排上」。
        Assert.True(SpinWait.SpinUntil(() => registry.AttachCount == 1, 5000));
        var secondClock = Stopwatch.StartNew();
        vm.EnsureStartedAsync(shellOverride: "pwsh.exe");
        Assert.True(secondClock.ElapsedMilliseconds < 200, "在途时的第二次请求不应阻塞调用方");
        Assert.Equal(1, registry.AttachCount);

        registry.Release();
        DrainUntilDone(vm, queue);

        Assert.Equal(1, registry.AttachCount);
        Assert.True(vm.Running);
    }

    [Fact]
    public void EnsureStarted_SyncPathStillAttaches()
    {
        using var registry = new BlockingRegistry { Immediate = true };
        var queue = new ConcurrentQueue<Action>();
        var vm = Create(registry, queue.Enqueue);

        vm.EnsureStarted();

        Assert.True(vm.Running);
        Assert.Equal(1, registry.AttachCount);
        var connection = vm.TryTakeControlConnection();
        Assert.NotNull(connection);
        Assert.Same(registry.Session, connection!.Session);
    }

    [Fact]
    public void Shutdown_WhilePending_DiscardsLateResult()
    {
        using var registry = new BlockingRegistry();
        var queue = new ConcurrentQueue<Action>();
        var vm = Create(registry, queue.Enqueue);
        var ready = 0;
        vm.ControlConnectionReady += () => Interlocked.Increment(ref ready);

        vm.EnsureStartedAsync();
        vm.Shutdown();
        registry.Release();
        DrainUntilDone(vm, queue);

        Assert.Equal(0, Volatile.Read(ref ready));
        Assert.False(vm.Running);
        Assert.Null(vm.TryTakeControlConnection());
    }

    /// <summary>把后台完成任务排进 UI 队列的回调逐个执行，直到启动落地（或超时失败）。</summary>
    private static void DrainUntilDone(TerminalViewModel vm, ConcurrentQueue<Action> queue)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 5000)
        {
            if (queue.TryDequeue(out var action))
            {
                action();
                if (!vm.ControlStartPending) return;
                continue;
            }
            if (!vm.ControlStartPending) return;
            Thread.Sleep(5);
        }
        Assert.Fail("5 s 内后台启动没有落地");
    }

    /// <summary>附着挂起直到 <see cref="Release"/>：模拟真实宿主握手（起进程 + ConPTY + 日志回放）。</summary>
    private sealed class BlockingRegistry : ITerminalSessionRegistry, IDisposable
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private int _attachCount;

        public bool Immediate { get; init; }
        public FakeSession Session { get; } = new();
        public int AttachCount => Volatile.Read(ref _attachCount);

        public void Release() => _gate.Set();

        public TerminalSessionLease Attach(string key, string title, string cwd, TerminalStartOptions options)
        {
            Interlocked.Increment(ref _attachCount);
            if (!Immediate && !_gate.Wait(10_000)) throw new TimeoutException("attach gate not released");
            return new TerminalSessionLease(Session, Stream.Null, "", key, false, null);
        }

        public void Park(string key) { }
        public bool Kill(string key) => true;
        public void KillAll() { }
        public IReadOnlyList<ParkedTerminalInfo> Parked => [];
        public string JournalOf(string key) => "";

        public void Dispose() => _gate.Set();
    }

    private sealed class FakeSession : IPtySession
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsRunning { get; private set; } = true;
        public int ChildPid => 4242;
        public int ExitCode { get; private set; } = -1;
        public int Columns => 80;
        public int Rows => 24;
        public Stream WriterStream => Stream.Null;
        public Stream ReaderStream => Stream.Null;
        public string Diagnostics => "fake";

        public event Action<int>? Exited;

        public void Resize(int columns, int rows) { }

        public bool WaitForExit(int milliseconds) => _exit.Task.Wait(milliseconds);

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            ExitCode = 143;
            _exit.TrySetResult();
            Exited?.Invoke(143);
        }

        public void Dispose() { }
    }
}
