using System.IO;

namespace Coax.Desktop.Services;

/// <summary>
/// A1：一条终端 PTY 会话（宿主可能在独立进程里）。页签只持有它做输入 / 尺寸 / 退出结算，
/// 生命周期（进程保留、输出日志）归会话宿主。<see cref="IDisposable.Dispose"/> = 分离，不杀进程。
/// </summary>
public interface IPtySession : IDisposable
{
    bool IsRunning { get; }
    int ChildPid { get; }
    int ExitCode { get; }
    int Columns { get; }
    int Rows { get; }

    /// <summary>写入 PTY 输入（回车由调用方带上 "\r"）。</summary>
    Stream WriterStream { get; }

    /// <summary>控件读端（本 VM 独占的一条输出流）。</summary>
    Stream ReaderStream { get; }

    /// <summary>诊断一行：宿主 / 管道 / 会话状态。</summary>
    string Diagnostics { get; }

    event Action<int>? Exited;

    void Resize(int columns, int rows);
    bool WaitForExit(int milliseconds);

    /// <summary>结束子进程（Ctrl+Shift+K / 显式关闭终端）。</summary>
    void Stop();
}

/// <summary>A1：进程内会话（COAX_PTY_LOCAL=1 或独立宿主起不来时的回退）。</summary>
public sealed class LocalPtySession : IPtySession
{
    private readonly TerminalHost _host;

    public LocalPtySession(TerminalHost host)
    {
        _host = host;
        _host.Exited += code => Exited?.Invoke(code);
    }

    public bool IsRunning => _host.IsRunning;
    public int ChildPid => _host.ChildPid;
    public int ExitCode => _host.LastExitCode;
    public int Columns => _host.Columns;
    public int Rows => _host.RowsCount;
    public Stream WriterStream => _host.InputStream ?? Stream.Null;
    public Stream ReaderStream => _host.OutputStream ?? Stream.Null;
    public string Diagnostics =>
        $"local pid={_host.ChildPid} alive={_host.IsRunning} writeErr='{_host.LastWriteError}'";

    public event Action<int>? Exited;

    public void Resize(int columns, int rows) => _host.Resize(columns, rows);
    public bool WaitForExit(int milliseconds) => _host.WaitForExit(milliseconds);
    public void Stop() => _host.Stop();

    /// <summary>进程内会话：分离由会话表处理，这里不碰宿主。</summary>
    public void Dispose() { }
}
