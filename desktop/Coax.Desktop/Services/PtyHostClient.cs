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
            var sb = new StringBuilder();
            while (true)
            {
                var line = ReadLine(pipe);
                if (line is null) return sb.Length == 0 ? null : sb.ToString();
                if (line == ".") return sb.ToString();
                sb.Append(line).Append('\n');
            }
        }
        catch (Exception) { return null; }
    }

    internal static string? ReadLine(Stream stream)
    {
        var sb = new StringBuilder(64);
        while (true)
        {
            var value = stream.ReadByte();
            if (value < 0) return sb.Length == 0 ? null : sb.ToString();
            if (value == '\n') return sb.ToString();
            if (value != '\r') sb.Append((char)value);
        }
    }

    /// <summary>读满指定字节（帧载荷）；不到长度就返回 null（连接已断）。</summary>
    internal static byte[]? ReadExact(Stream stream, int length)
    {
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var n = stream.Read(buffer, offset, length - offset);
            if (n <= 0) return null;
            offset += n;
        }
        return buffer;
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
        pipe.Connect(3000);
        var attach = string.Join(' ',
            "ATTACH", PtyHostProtocol.B64(key), PtyHostProtocol.B64(title), PtyHostProtocol.B64(cwd),
            PtyHostProtocol.B64(PtyHostProtocol.EncodeOptions(options)));
        var bytes = Encoding.UTF8.GetBytes(attach + "\n");
        pipe.Write(bytes, 0, bytes.Length);
        pipe.Flush();

        var header = PtyHostClient.ReadLine(pipe);
        if (header is null || !header.StartsWith("OK ", StringComparison.Ordinal))
            throw new IOException("pty host attach failed: " + (header ?? "no response"));
        if (!int.TryParse(header.AsSpan(3), out var pid)) throw new IOException("pty host attach: " + header);

        var reused = PtyHostClient.ReadLine(pipe)?.StartsWith(PtyFrame.Reused + " 1", StringComparison.Ordinal) == true;
        var nonceLine = PtyHostClient.ReadLine(pipe);
        var nonce = nonceLine is { Length: > 5 } && nonceLine.StartsWith(PtyFrame.Nonce + " ", StringComparison.Ordinal)
            ? PtyHostProtocol.UnB64(nonceLine[6..])
            : null;
        var journalLine = PtyHostClient.ReadLine(pipe);
        if (journalLine is null || !journalLine.StartsWith(PtyFrame.Journal + " ", StringComparison.Ordinal))
            throw new IOException("pty host attach: " + (journalLine ?? "no journal"));
        var length = int.TryParse(journalLine.AsSpan(2), out var parsed) ? parsed : 0;
        var journal = length > 0 ? PtyHostClient.ReadExact(pipe, length) : [];
        if (journal is null) throw new IOException("pty host attach: journal truncated");

        return new RemotePtySession(pipe, pid, reused, Encoding.UTF8.GetString(journal), nonce,
            Math.Max(0, options.Columns), Math.Max(0, options.Rows));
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
