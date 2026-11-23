namespace Coax.Desktop.Services;

/// <summary>
/// 启动分段计时：设置 <c>COAX_START_TRACE=&lt;文件&gt;</c> 时把各阶段时间戳追加写入该文件，
/// 未设置时每次调用只是一次字段判空。用来回答「窗口出现前的 3.6 s 花在哪」，
/// 不再依赖外部探针轮询窗口句柄。格式：<c>相对毫秒\t本地时间\t阶段名\tt线程号</c>。
/// </summary>
public static class StartTrace
{
    private static readonly TraceSink Sink = new("COAX_START_TRACE");

    public static bool Enabled => Sink.Enabled;

    /// <summary>记录一个启动阶段；相对毫秒以进程启动为原点。</summary>
    public static void Mark(string stage) => Sink.Mark(stage);
}

/// <summary>
/// 退出分段计时：<c>COAX_EXIT_TRACE=&lt;文件&gt;</c>，与 <see cref="StartTrace"/> 同一格式。
/// 相对毫秒以第一次退出打点（点击关闭）为原点，用来核对「点击 → 窗口消失 → 进程退出」
/// 各阶段的实际耗时，而不是只看代码里的等待上限。
/// </summary>
public static class ExitTrace
{
    private static readonly TraceSink Sink = new("COAX_EXIT_TRACE");

    public static bool Enabled => Sink.Enabled;

    public static void Mark(string stage) => Sink.Mark(stage);
}

/// <summary>两个通道共用的落盘器：环境变量给出路径，追加写，失败静默。</summary>
internal sealed class TraceSink
{
    private static readonly object Gate = new();

    private readonly string? _path;
    private readonly long _origin;

    // 常开写入器：每次 Mark 都 new FileStream + AppendAllText + Close 会在被测路径上
    // 多花 0.5–2 ms，把「切换耗时」测成「打点耗时」。这里只推给操作系统缓冲，不 fsync。
    private StreamWriter? _writer;
    private bool _broken;

    public TraceSink(string variable)
    {
        _path = ReadPath(variable);
        // 每个通道各自从首次访问起算：退出通道的原点就是「点击关闭」那一刻。
        _origin = Environment.TickCount64;
    }

    public bool Enabled => _path is not null;

    public void Mark(string stage)
    {
        if (_path is null) return;
        var line = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{Environment.TickCount64 - _origin}\t{DateTime.Now:HH:mm:ss.fff}\t{stage}\tt{Environment.CurrentManagedThreadId}{Environment.NewLine}");
        lock (Gate)
        {
            if (_broken) return;
            try
            {
                _writer ??= new StreamWriter(
                    new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                    System.Text.Encoding.UTF8);
                _writer.Write(line);
                _writer.Flush();
            }
            catch
            {
                // 计时文件不可写不影响启动 / 退出；后续打点直接跳过。
                _broken = true;
            }
        }
    }

    private static string? ReadPath(string variable)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable(variable);
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }
}
