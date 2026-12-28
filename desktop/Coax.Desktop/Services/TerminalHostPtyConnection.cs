using Porta.Pty;

namespace Coax.Desktop.Services;

/// <summary>
/// 把 Coax 的终端会话适配成终端控件要的 <see cref="IPtyConnection"/>：
/// 控件只拿两端流与 Resize / Kill；进程生命周期（本进程或独立宿主）由 <see cref="IPtySession"/> 管。
/// 读端由 <see cref="TerminalSessionRegistry"/> 的分发流提供（宿主泵线程是唯一原始读者）。
/// </summary>
public sealed class TerminalHostPtyConnection : IPtyConnection
{
    private readonly IPtySession _session;
    private readonly Stream _reader;
    private EventHandler<PtyExitedEventArgs>? _exited;
    private int _lastExitCode = -1;

    public TerminalHostPtyConnection(IPtySession session, Stream reader, string replayText = "")
    {
        _session = session;
        _reader = reader;
        ReplayText = replayText;
        _lastExitCode = session.ExitCode;
        session.Exited += OnSessionExited;
    }

    /// <summary>A1：分离期间积压的输出，附着后先写进终端缓冲再读实时流。</summary>
    public string ReplayText { get; }

    /// <summary>读端（宿主泵线程分发出来的输出）。</summary>
    public Stream ReaderStream => _reader;

    /// <summary>这条连接背后的会话（VM 记下来做写入 / 结束 / 分离）。</summary>
    public IPtySession Session => _session;

    /// <summary>写端（conpty 输入）。</summary>
    public Stream WriterStream => _session.WriterStream;

    public int Pid => _session.ChildPid;

    public int ExitCode => _lastExitCode >= 0 ? _lastExitCode : _session.ExitCode;

    /// <summary>Windows ConPTY 没有信号退出码；这里按 0 报，调用方以 <see cref="ExitCode"/> 为准。</summary>
    public int ExitSignal => 0;

    public bool HasExited => !_session.IsRunning;

    /// <summary>
    /// 读端是同步流（进程内 FileStream / 命名管道），不支持带取消的读；
    /// 控件会把读循环放到线程池（设计文档 §6.5）。
    /// </summary>
    public bool SupportsCancellableRead => false;

    public event EventHandler<PtyExitedEventArgs>? ProcessExited
    {
        add => _exited += value;
        remove => _exited -= value;
    }

    public void Resize(int cols, int rows) => _session.Resize(cols, rows);

    public void Kill() => _session.Stop();

    /// <summary>先给正常退出留一点时间，超时再杀进程树；返回的任务在等待 / 终止完成后才结束（T-05）。</summary>
    public Task KillAsync(bool entireProcessTree, TimeSpan? grace)
    {
        var wait = (int)Math.Clamp((grace ?? TimeSpan.FromMilliseconds(200)).TotalMilliseconds, 0, 5000);
        return Task.Run(() =>
        {
            if (!_session.WaitForExit(wait)) _session.Stop();
        });
    }

    public bool WaitForExit(int milliseconds) => _session.WaitForExit(milliseconds);

    private static readonly System.Reflection.ConstructorInfo? ExitedArgsCtor =
        typeof(PtyExitedEventArgs).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null, types: new[] { typeof(int) }, modifiers: null);
    private static Func<int, PtyExitedEventArgs?>? _exitedArgsFactoryForTest;
    private static int _exitedCtorDiagLogged;
    private static long _exitedCtorMissingEvents;
    private static long _exitedCtorDiagLogs;

    /// <summary>测试：注入退出事件参数工厂（返回 null 模拟构造器缺失，T-05）。</summary>
    internal static Func<int, PtyExitedEventArgs?>? ExitedArgsFactoryForTest
    {
        get => _exitedArgsFactoryForTest;
        set => _exitedArgsFactoryForTest = value;
    }

    /// <summary>取证：拿不到退出事件参数（反射构造器不可用）的会话退出次数与一次性诊断条数。</summary>
    internal static long ExitedCtorMissingEvents => Interlocked.Read(ref _exitedCtorMissingEvents);
    internal static long ExitedCtorDiagLogs => Interlocked.Read(ref _exitedCtorDiagLogs);

    internal static void ResetExitedCtorDiagForTest()
    {
        _exitedArgsFactoryForTest = null;
        Interlocked.Exchange(ref _exitedCtorDiagLogged, 0);
        Interlocked.Exchange(ref _exitedCtorMissingEvents, 0);
        Interlocked.Exchange(ref _exitedCtorDiagLogs, 0);
    }

    private static PtyExitedEventArgs? CreateExitedArgs(int code) =>
        _exitedArgsFactoryForTest is { } factory
            ? factory(code)
            : ExitedArgsCtor?.Invoke(new object[] { code }) as PtyExitedEventArgs;

    private void OnSessionExited(int code)
    {
        _lastExitCode = code;
        // Porta.Pty 2.2.4 把 PtyExitedEventArgs 的构造器设为 internal（只有它自己的 PtyConnection 能建），
        // 这里按「一个 int 退出码」的构造器反射一次并缓存；拿不到时仍更新 ExitCode，并只记一次诊断。
        var args = CreateExitedArgs(code);
        if (args is not null)
        {
            _exited?.Invoke(this, args);
            return;
        }
        Interlocked.Increment(ref _exitedCtorMissingEvents);
        if (Interlocked.Exchange(ref _exitedCtorDiagLogged, 1) == 0)
        {
            Interlocked.Increment(ref _exitedCtorDiagLogs);
            StartTrace.Mark("pty.exit-args-ctor-missing");
        }
    }

    /// <summary>只解绑事件：会话与进程归会话表，不在这里释放。</summary>
    public void Dispose()
    {
        _session.Exited -= OnSessionExited;
        _exited = null;
    }
}
