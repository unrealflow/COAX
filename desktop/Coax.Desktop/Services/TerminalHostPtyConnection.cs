using Porta.Pty;

namespace Coax.Desktop.Services;

/// <summary>
/// 把 Coax 自己的 ConPTY（<see cref="TerminalHost"/>）适配成终端控件要的 <see cref="IPtyConnection"/>：
/// 控件只拿两端流与 Resize / Kill，进程生命周期、conpty 句柄与退出结算仍归 <see cref="TerminalHost"/>。
/// 创建前宿主必须已用 <see cref="TerminalHost.StartForControl"/> 启动（不启泵，单一读者）。
/// </summary>
public sealed class TerminalHostPtyConnection : IPtyConnection
{
    private readonly TerminalHost _host;
    private EventHandler<PtyExitedEventArgs>? _exited;
    private int _lastExitCode = -1;

    public TerminalHostPtyConnection(TerminalHost host)
    {
        _host = host;
        _lastExitCode = host.LastExitCode;
        host.Exited += OnHostExited;
    }

    /// <summary>读端（conpty 输出）。宿主未在运行（已退出 / 已释放）时为 <see cref="Stream.Null"/>。</summary>
    public Stream ReaderStream => _host.OutputStream ?? Stream.Null;

    /// <summary>写端（conpty 输入）。</summary>
    public Stream WriterStream => _host.InputStream ?? Stream.Null;

    public int Pid => _host.ChildPid;

    public int ExitCode => _lastExitCode >= 0 ? _lastExitCode : _host.LastExitCode;

    /// <summary>Windows ConPTY 没有信号退出码；这里按 0 报，调用方以 <see cref="ExitCode"/> 为准。</summary>
    public int ExitSignal => 0;

    public bool HasExited => !_host.IsRunning;

    /// <summary>
    /// 当前 ConPTY 读端是同步构造的 <see cref="FileStream"/>，不支持带取消的读；
    /// 控件会把读循环放到线程池（设计文档 §6.5）。
    /// </summary>
    public bool SupportsCancellableRead => false;

    public event EventHandler<PtyExitedEventArgs>? ProcessExited
    {
        add => _exited += value;
        remove => _exited -= value;
    }

    public void Resize(int cols, int rows) => _host.Resize(cols, rows);

    public void Kill() => _host.Stop();

    /// <summary>先给正常退出留一点时间，超时再杀进程树。</summary>
    public Task KillAsync(bool entireProcessTree, TimeSpan? grace)
    {
        var wait = (int)Math.Clamp((grace ?? TimeSpan.FromMilliseconds(200)).TotalMilliseconds, 0, 5000);
        _ = Task.Run(() =>
        {
            if (!_host.WaitForExit(wait)) _host.Stop();
        });
        return Task.CompletedTask;
    }

    public bool WaitForExit(int milliseconds) => _host.WaitForExit(milliseconds);

    private void OnHostExited(int code)
    {
        _lastExitCode = code;
        // Porta.Pty 把 PtyExitedEventArgs 的构造器设为 internal（只有它自己的 PtyConnection 能建），
        // 这里按「一个 int 退出码」的构造器反射一次并缓存；拿不到就只更新 ExitCode。
        var args = ExitedArgsCtor?.Invoke(new object[] { code }) as PtyExitedEventArgs;
        if (args is not null) _exited?.Invoke(this, args);
    }

    private static readonly System.Reflection.ConstructorInfo? ExitedArgsCtor =
        typeof(PtyExitedEventArgs).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null, types: new[] { typeof(int) }, modifiers: null);

    /// <summary>只解绑事件：conpty 句柄归 <see cref="TerminalHost"/>，不在这里释放。</summary>
    public void Dispose()
    {
        _host.Exited -= OnHostExited;
        _exited = null;
    }
}
