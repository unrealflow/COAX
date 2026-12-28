using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using Coax.Desktop.Services.Contracts;

namespace Coax.Desktop.Services;

/// <summary>
/// A1 终端宿主的客户端：宿主不在时拉起 <c>Coax.Desktop.exe --pty-host</c>，
/// 每条附着开一条命名管道连接（输出逐帧回来，输入 / 尺寸走同一条连接的反向帧）。
/// </summary>
public sealed class PtyHostClient
{
    public static PtyHostClient Shared { get; } = new();

    private readonly object _spawnGate = new();

    /// <summary>宿主可用（必要时拉起）。</summary>
    public bool EnsureStarted(int timeoutMs = 8000)
    {
        if (Ping(300)) return true;
        lock (_spawnGate)
        {
            if (Ping(300)) return true;
            if (!TrySpawn()) return false;
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (Ping(250)) return true;
                Thread.Sleep(120);
            }
        }
        return Ping(400);
    }

    private static bool TrySpawn()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, "Coax.Desktop.exe");
            if (!File.Exists(candidate)) return false;
            exe = candidate;
        }
        try
        {
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            info.ArgumentList.Add(PtyHostProtocol.HostSwitch);
            info.ArgumentList.Add("--pipe");
            info.ArgumentList.Add(PtyHostProtocol.PipeName);
            Process.Start(info);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static bool Ping(int timeoutMs)
    {
        var reply = Control(PtyControl.Ping + "\n", timeoutMs);
        return reply is not null && reply.StartsWith("OK", StringComparison.Ordinal);
    }

    /// <summary>附着：返回一条带日志回放与实时帧的会话；宿主不在时抛 <see cref="IOException"/>。</summary>
    public RemotePtySession Attach(string key, string title, string cwd, TerminalStartOptions options)
        => RemotePtySession.Connect(key, title, cwd, options);

    /// <summary>仍存活的会话（分离中的终端可接回）。</summary>
    public IReadOnlyList<ParkedTerminalInfo> List(int timeoutMs = 1500)
    {
        var reply = Control(PtyControl.List + "\n", timeoutMs);
        var result = new List<ParkedTerminalInfo>();
        if (reply is null) return result;
        foreach (var line in reply.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("P ", StringComparison.Ordinal)) continue;
            var parts = line.Split(' ');
            if (parts.Length < 6) continue;
            if (!int.TryParse(parts[2], out var pid)) continue;
            if (!long.TryParse(parts[3], out var parkedAt)) continue;
            result.Add(new ParkedTerminalInfo(PtyHostProtocol.UnB64(parts[1]), PtyHostProtocol.UnB64(parts[4]),
                PtyHostProtocol.UnB64(parts[5]), pid, DateTimeOffset.FromUnixTimeMilliseconds(parkedAt)));
        }
        return result;
    }

    /// <summary>会话日志尾部（诊断 / 取证）。</summary>
    public string Tail(string key, int maxChars, int timeoutMs = 2000)
    {
        var reply = Control($"{PtyControl.Tail} {PtyHostProtocol.B64(key)} {maxChars}\n", timeoutMs);
        if (reply is null) return "";
        foreach (var line in reply.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.StartsWith("T ", StringComparison.Ordinal))
                return PtyHostProtocol.UnB64(line[2..]);
        return "";
    }

    public bool Kill(string key, int timeoutMs = 2000)
    {
        var reply = Control($"{PtyControl.Kill} {PtyHostProtocol.B64(key)}\n", timeoutMs);
        return reply is not null && reply.StartsWith("OK", StringComparison.Ordinal);
    }

    public void KillAll(int timeoutMs = 4000) => Control(PtyControl.KillAll + "\n", timeoutMs);

    /// <summary>单行最大字符数（控制应答 / 附着握手行）：防止对端不发换行把内存撑爆（T-05）。</summary>
    internal const int MaxLineChars = 64 * 1024;

    /// <summary>单帧载荷上限（日志回放帧 / 输入帧）：错帧声明的超大长度直接判故障，不分配缓冲。</summary>
    internal const int MaxFrameBytes = 8 * 1024 * 1024;

    /// <summary>读路径超时（T-05）：宿主半开 / 响应不完整时在超时内判故障（5 秒）。</summary>
    internal const int DefaultReadTimeoutMs = 5000;

    private static long _hostFaults;
    private static int _hostFaultDiagLogged;

    /// <summary>取证：读路径超时 / 超限 / IO 异常次数（进程级累计）。</summary>
    public static long HostFaultsForTest => Interlocked.Read(ref _hostFaults);

    private static void RecordHostFault(string reason)
    {
        Interlocked.Increment(ref _hostFaults);
        if (Interlocked.Exchange(ref _hostFaultDiagLogged, 1) == 0)
            StartTrace.Mark("pty.host.fault reason=" + reason);
    }

    /// <summary>一次短连接控制命令；返回全部应答行（不含结尾的 "." 终止行）。</summary>
    private static string? Control(string request, int timeoutMs)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PtyHostProtocol.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous);
            pipe.Connect(Math.Max(100, timeoutMs));
            var bytes = Encoding.UTF8.GetBytes(request);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            return ReadControlReply(pipe, timeoutMs);
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// 读控制应答直到 "." 终止行。超时 / 超长返回 null（T-05）；对端不写终止行直接关流时，
    /// 已读到的内容按完整应答返回（旧构建的宿主以断流结束应答，不能因此判成握手失败）。
    /// </summary>
    internal static string? ReadControlReply(Stream pipe, int timeoutMs)
    {
        var sb = new StringBuilder();
        while (true)
        {
            var line = ReadLineBounded(pipe, MaxLineChars, timeoutMs, out var eof);
            if (line is null) return eof && sb.Length > 0 ? sb.ToString() : null;
            if (line == ".") return sb.ToString();
            sb.Append(line).Append('\n');
        }
    }

    /// <summary>无超时的行读取（宿主 / 帧读线程用）；仍受 <see cref="MaxLineChars"/> 上限约束。</summary>
    internal static string? ReadLine(Stream stream) => ReadLine(stream, MaxLineChars);

    internal static string? ReadLine(Stream stream, int maxChars)
    {
        var sb = new StringBuilder(64);
        while (true)
        {
            var value = stream.ReadByte();
            if (value < 0) return sb.Length == 0 ? null : sb.ToString();
            if (value == '\n') return sb.ToString();
            if (value == '\r') continue;
            if (sb.Length >= maxChars) return null;
            sb.Append((char)value);
        }
    }

    /// <summary>带超时与单行上限的行读取（客户端控制命令 / 附着握手用，T-05）。</summary>
    internal static string? ReadLineBounded(Stream stream, int maxChars, int timeoutMs) =>
        ReadLineBounded(stream, maxChars, timeoutMs, out _);

    internal static string? ReadLineBounded(Stream stream, int maxChars, int timeoutMs, out bool eof)
    {
        eof = false;
        var sb = new StringBuilder(64);
        var one = new byte[1];
        while (true)
        {
            var n = ReadWithTimeout(stream, one, 0, 1, timeoutMs, out var fault);
            if (n < 0)
            {
                RecordHostFault(fault ?? "read-fault");
                return null;
            }
            if (n == 0)
            {
                eof = true;
                return sb.Length == 0 ? null : sb.ToString();
            }
            var value = one[0];
            if (value == '\n') return sb.ToString();
            if (value == '\r') continue;
            if (sb.Length >= maxChars)
            {
                RecordHostFault("line-too-long");
                return null;
            }
            sb.Append((char)value);
        }
    }

    /// <summary>读满指定字节（帧载荷）；不到长度 / 超时 / 超限就返回 null（连接已断或判故障）。</summary>
    internal static byte[]? ReadExact(Stream stream, int length) => ReadExact(stream, length, DefaultReadTimeoutMs);

    internal static byte[]? ReadExact(Stream stream, int length, int timeoutMs)
    {
        if (length < 0 || length > MaxFrameBytes)
        {
            RecordHostFault("frame-too-large len=" + length);
            return null;
        }
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var n = ReadWithTimeout(stream, buffer, offset, length - offset, timeoutMs, out var fault);
            if (n < 0)
            {
                RecordHostFault(fault ?? "read-fault");
                return null;
            }
            if (n == 0) return null;
            offset += n;
        }
        return buffer;
    }

    /// <summary>带超时的单次异步读：成功返回读到的字节数（0 = EOF），失败返回 -1 并给出原因。</summary>
    private static int ReadWithTimeout(Stream stream, byte[] buffer, int offset, int count, int timeoutMs,
        out string? fault)
    {
        fault = null;
        using var cts = new CancellationTokenSource();
        Task<int> task;
        try { task = stream.ReadAsync(buffer, offset, count, cts.Token); }
        catch (Exception ex) { fault = "read-" + ex.GetType().Name; return -1; }
        if (timeoutMs > 0 && !((IAsyncResult)task).AsyncWaitHandle.WaitOne(timeoutMs))
        {
            try { cts.Cancel(); } catch (Exception) { /* 读已结束 */ }
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            fault = "read-timeout";
            return -1;
        }
        if (task.IsFaulted)
        {
            fault = "read-" + (task.Exception?.GetBaseException().GetType().Name ?? "fault");
            return -1;
        }
        if (task.IsCanceled)
        {
            fault = "read-canceled";
            return -1;
        }
        try { return task.Result; }
        catch (Exception ex) { fault = "read-" + ex.GetType().Name; return -1; }
    }
}

/// <summary>
/// A1：独立宿主里的一条会话。读端把宿主帧还原成原始 PTY 字节流（终端控件的读循环直接读它），
/// 写端把输入包成帧；日志在连接建立时先整段回放。
/// </summary>
public sealed class RemotePtySession : IPtySession, IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly FrameReaderStream _reader;
    private readonly FrameWriterStream _writer;
    private readonly ManualResetEventSlim _exit = new(false);
    private readonly object _stateGate = new();
    private int _pid;
    private int _exitCode = -1;
    private bool _closed;
    private bool _disposing;
    private int _columns;
    private int _rows;

    private RemotePtySession(NamedPipeClientStream pipe, int pid, bool reused, string journal, string? nonce,
        int columns, int rows)
    {
        _pipe = pipe;
        _pid = pid;
        Reused = reused;
        Journal = journal;
        Nonce = nonce;
        _columns = columns;
        _rows = rows;
        _reader = new FrameReaderStream(pipe, this);
        _writer = new FrameWriterStream(pipe);
    }

    public bool Reused { get; }

    /// <summary>分离期间积压的输出（已剔除查询序列），附着后先喂给文本源。</summary>
    public string Journal { get; }

    /// <summary>会话第一次启动时的 shell 集成 nonce；重挂接沿用它，OSC 133 标记才认得出。</summary>
    public string? Nonce { get; }

    public bool IsRunning
    {
        get { lock (_stateGate) return !_closed; }
    }

    public int ChildPid => _pid;

    public int ExitCode
    {
        get { lock (_stateGate) return _exitCode; }
    }

    public int Columns => _columns;
    public int Rows => _rows;
    public Stream WriterStream => _writer;
    public Stream ReaderStream => _reader;
    public string Diagnostics =>
        $"remote pid={_pid} alive={IsRunning} exit={ExitCode} size={_columns}x{_rows} pipe='{_pipe.GetType().Name}'";

    public event Action<int>? Exited;

    internal static RemotePtySession Connect(string key, string title, string cwd, TerminalStartOptions options)
    {
        var pipe = new NamedPipeClientStream(".", PtyHostProtocol.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous);
        try
        {
            pipe.Connect(3000);
            var attach = string.Join(' ',
                "ATTACH", PtyHostProtocol.B64(key), PtyHostProtocol.B64(title), PtyHostProtocol.B64(cwd),
                PtyHostProtocol.B64(PtyHostProtocol.EncodeOptions(options)));
            var bytes = Encoding.UTF8.GetBytes(attach + "\n");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();

            // T-05：附着握手每一步都带超时；超时 / 超限 / 断流按管道故障抛出，由会话表回退进程内宿主。
            const int timeout = PtyHostClient.DefaultReadTimeoutMs;
            var header = PtyHostClient.ReadLineBounded(pipe, PtyHostClient.MaxLineChars, timeout);
            if (header is null || !header.StartsWith("OK ", StringComparison.Ordinal))
                throw new IOException("pty host attach failed: " + (header ?? "no response"));
            if (!int.TryParse(header.AsSpan(3), out var pid)) throw new IOException("pty host attach: " + header);

            var reused = PtyHostClient.ReadLineBounded(pipe, PtyHostClient.MaxLineChars, timeout)
                ?.StartsWith(PtyFrame.Reused + " 1", StringComparison.Ordinal) == true;
            var nonceLine = PtyHostClient.ReadLineBounded(pipe, PtyHostClient.MaxLineChars, timeout);
            var nonce = nonceLine is { Length: > 5 } && nonceLine.StartsWith(PtyFrame.Nonce + " ", StringComparison.Ordinal)
                ? PtyHostProtocol.UnB64(nonceLine[6..])
                : null;
            var journalLine = PtyHostClient.ReadLineBounded(pipe, PtyHostClient.MaxLineChars, timeout);
            if (journalLine is null || !journalLine.StartsWith(PtyFrame.Journal + " ", StringComparison.Ordinal))
                throw new IOException("pty host attach: " + (journalLine ?? "no journal"));
            var length = int.TryParse(journalLine.AsSpan(2), out var parsed) ? parsed : 0;
            var journal = length > 0 ? PtyHostClient.ReadExact(pipe, length, timeout) : [];
            if (journal is null) throw new IOException("pty host attach: journal truncated");

            return new RemotePtySession(pipe, pid, reused, Encoding.UTF8.GetString(journal), nonce,
                Math.Max(0, options.Columns), Math.Max(0, options.Rows));
        }
        catch
        {
            try { pipe.Dispose(); } catch (Exception) { /* 已断开 */ }
            throw;
        }
    }

    public void Resize(int columns, int rows)
    {
        if (columns <= 0 || rows <= 0) return;
        _columns = columns;
        _rows = rows;
        _writer.SendControl($"R {columns} {rows}\n");
    }

    public bool WaitForExit(int milliseconds) => _exit.Wait(Math.Max(0, milliseconds));

    public void Stop()
    {
        try { _writer.SendControl("K\n"); }
        catch (Exception) { /* 连接已断 */ }
    }

    internal void MarkExited(int code)
    {
        lock (_stateGate)
        {
            if (_closed) return;
            _closed = true;
            _exitCode = code;
        }
        _exit.Set();
        if (_disposing) return;
        try { Exited?.Invoke(code); }
        catch (Exception) { /* 订阅方异常不拦读循环 */ }
    }

    /// <summary>分离 / 关闭页签：只断开连接，宿主继续持有进程与日志。</summary>
    public void Dispose()
    {
        _disposing = true;
        try { _pipe.Dispose(); } catch (Exception) { /* 已断 */ }
        MarkExited(-1);
    }

    /// <summary>宿主 → 客户端的帧流：<c>D &lt;len&gt;</c> 载荷、<c>E &lt;code&gt;</c> 退出，读到 EOF 即结束。</summary>
    private sealed class FrameReaderStream : Stream
    {
        private readonly Stream _pipe;
        private readonly RemotePtySession _owner;
        private byte[]? _pending;
        private int _pendingOffset;

        public FrameReaderStream(Stream pipe, RemotePtySession owner)
        {
            _pipe = pipe;
            _owner = owner;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<int>(cancellationToken);
            try { return new ValueTask<int>(ReadCore(buffer.Span)); }
            catch (Exception ex) { return ValueTask.FromException<int>(ex); }
        }

        private int ReadCore(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            while (true)
            {
                if (_pending is { } pending)
                {
                    if (_pendingOffset >= pending.Length)
                    {
                        _pending = null;
                        _pendingOffset = 0;
                        continue;
                    }
                    var n = Math.Min(buffer.Length, pending.Length - _pendingOffset);
                    pending.AsSpan(_pendingOffset, n).CopyTo(buffer);
                    _pendingOffset += n;
                    return n;
                }
                var line = PtyHostClient.ReadLine(_pipe);
                if (line is null)
                {
                    _owner.MarkExited(_owner.ExitCode);
                    return 0;
                }
                if (line.Length < 2) continue;
                switch (line[0])
                {
                    case PtyFrame.DataChar:
                    {
                        var length = int.TryParse(line.AsSpan(2), out var parsed) ? parsed : 0;
                        if (length <= 0) continue;
                        var payload = PtyHostClient.ReadExact(_pipe, length);
                        if (payload is null)
                        {
                            _owner.MarkExited(_owner.ExitCode);
                            return 0;
                        }
                        _pending = payload;
                        _pendingOffset = 0;
                        continue;
                    }
                    case PtyFrame.ExitChar:
                    {
                        var code = int.TryParse(line.AsSpan(2), out var parsed) ? parsed : 0;
                        _owner.MarkExited(code);
                        continue;
                    }
                }
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>客户端 → 宿主的帧：输入 <c>I &lt;len&gt;</c>，控制行 <c>R</c> / <c>K</c>。</summary>
    private sealed class FrameWriterStream : Stream
    {
        private readonly Stream _pipe;
        private readonly object _gate = new();

        public FrameWriterStream(Stream pipe) => _pipe = pipe;

        public void SendControl(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            lock (_gate)
            {
                try
                {
                    _pipe.Write(bytes, 0, bytes.Length);
                    _pipe.Flush();
                }
                catch (Exception) { /* 连接已断 */ }
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => WriteCore(buffer.AsSpan(offset, count));

        private void WriteCore(ReadOnlySpan<byte> payload)
        {
            if (payload.Length == 0) return;
            var header = Encoding.UTF8.GetBytes($"{PtyFrame.Input} {payload.Length}\n");
            lock (_gate)
            {
                try
                {
                    _pipe.Write(header, 0, header.Length);
                    _pipe.Write(payload);
                    _pipe.Flush();
                }
                catch (Exception) { /* 连接已断 */ }
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (!cancellationToken.IsCancellationRequested) WriteCore(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
