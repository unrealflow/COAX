using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using Coax.Desktop.Services.Contracts;
using ChatACP.WorkerServer.Core.Local;

namespace Coax.Desktop.Services;

/// <summary>
/// A1 独立 PTY 宿主：<c>Coax.Desktop.exe --pty-host</c> 起一条命名管道，
/// 会话（shell 进程 + 输出日志）归它持有；窗口进程只附着 / 分离与转发。
/// <para>
/// 与 <c>Coax.AcpHost</c> 不同，它<b>不</b>跟随父进程退出：关窗、重开窗口后再次附着，
/// shell 进程与分离期间的输出都还在。没有会话且长时间没有客户端时才自行结束。
/// </para>
/// </summary>
public static class PtyHostServer
{
    private static readonly Dictionary<string, Hosted> Sessions = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static int _connections;
    private static long _lastActivity = Environment.TickCount64;
    private static int _idleExitMs = 30 * 60 * 1000;
    private static CancellationTokenSource? _runCts;

    /// <summary>宿主模式入口（Program.Main 早期分支，不初始化 Avalonia）。</summary>
    public static int Run(string[] args)
    {
        var pipeName = PtyHostProtocol.PipeName;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length: pipeName = args[++i]; break;
                case "--idle-exit-min" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], out var minutes)) _idleExitMs = Math.Max(1, minutes) * 60 * 1000;
                    break;
            }
        }

        // 同一管道只允许一个宿主：后启动的（例如并发拉起）直接退出。
        using var mutex = new Mutex(initiallyOwned: true, @"Local\coax-pty-host-" + pipeName, out var createdNew);
        if (!createdNew) return 0;

        using var cts = new CancellationTokenSource();
        _runCts = cts;
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        _ = Task.Run(() => WatchIdleAsync(cts));
        try { AcceptLoopAsync(pipeName, cts.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        lock (Gate)
        {
            foreach (var hosted in Sessions.Values) hosted.Host.Stop();
            Sessions.Clear();
        }
        return 0;
    }

    private static async Task AcceptLoopAsync(string pipeName, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var server = LocalEndpointPolicy.CreateUserPipe(pipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances);
            try { await server.WaitForConnectionAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ServeAsync(server, ct), CancellationToken.None);
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await using (pipe)
            {
                var first = PtyHostClient.ReadLine(pipe);
                if (first is null) return;
                if (first.StartsWith(PtyFrame.Attach + " ", StringComparison.Ordinal))
                {
                    await ServeAttachmentAsync(pipe, first, ct).ConfigureAwait(false);
                    return;
                }
                ServeControl(pipe, first);
            }
        }
        catch (Exception) { /* 客户端断开 */ }
        finally
        {
            Interlocked.Decrement(ref _connections);
            _lastActivity = Environment.TickCount64;
        }
    }

    // ───────────────────────── 控制通道（短连接）─────────────────────────

    private static void ServeControl(Stream pipe, string request)
    {
        var space = request.IndexOf(' ');
        var verb = space < 0 ? request : request[..space];
        var rest = space < 0 ? "" : request[(space + 1)..];
        switch (verb)
        {
            case PtyControl.Ping:
                WriteLine(pipe, PtyFrame.Ok);
                break;
            case PtyControl.List:
            {
                List<Hosted> live;
                lock (Gate) live = Sessions.Values.Where(h => h.Host.IsRunning).ToList();
                foreach (var hosted in live)
                {
                    hosted.ReadInfo(out var title, out var cwd, out var parkedAt);
                    WriteLine(pipe, $"P {PtyHostProtocol.B64(hosted.Key)} {hosted.Host.ChildPid} " +
                                    $"{parkedAt.ToUnixTimeMilliseconds()} {PtyHostProtocol.B64(title)} " +
                                    $"{PtyHostProtocol.B64(cwd)}");
                }
                break;
            }
            case PtyControl.Kill:
            {
                var key = PtyHostProtocol.UnB64(rest.Trim());
                Hosted? hosted;
                lock (Gate)
                {
                    hosted = Sessions.Remove(key, out var removed) ? removed : null;
                }
                if (hosted is null)
                {
                    WriteLine(pipe, PtyFrame.Error + " not-found");
                    break;
                }
                hosted.Host.Stop();
                hosted.Fanout.Detach();
                WriteLine(pipe, "OK");
                break;
            }
            case PtyControl.KillAll:
            {
                List<Hosted> all;
                lock (Gate)
                {
                    all = Sessions.Values.ToList();
                    Sessions.Clear();
                }
                foreach (var hosted in all)
                {
                    hosted.Host.Stop();
                    hosted.Fanout.Detach();
                }
                WriteLine(pipe, "OK");
                break;
            }
            case PtyControl.Tail:
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 1) { WriteLine(pipe, "ERR args"); break; }
                var key = PtyHostProtocol.UnB64(parts[0]);
                var max = parts.Length > 1 && int.TryParse(parts[1], out var parsed) ? Math.Max(1, parsed) : 4096;
                string journal;
                lock (Gate) journal = Sessions.TryGetValue(key, out var hosted) ? hosted.Fanout.Journal : "";
                if (journal.Length > max) journal = journal[^max..];
                WriteLine(pipe, "T " + PtyHostProtocol.B64(journal));
                break;
            }
            default:
                WriteLine(pipe, PtyFrame.Error + " unknown " + verb);
                break;
        }
        // 应答统一以终止行结束：客户端按 "." 判断应答完整（只写一行内容再关流会被当成断流）。
        WriteLine(pipe, PtyFrame.End.ToString());
        // 显式清空（取证运行退出清理）：没有会话了就让宿主直接退出，
        // 不再拖到 30 分钟空闲超时，否则探针的 -Wait 会被子进程树卡住。
        // 放在终止行之后：先让客户端拿到完整应答，再收掉宿主。
        if (verb == PtyControl.KillAll)
        {
            try { _runCts?.Cancel(); } catch (ObjectDisposedException) { /* 正在退出 */ }
        }
    }

    // ───────────────────────── 附着通道（长连接）─────────────────────────

    private static async Task ServeAttachmentAsync(NamedPipeServerStream pipe, string request, CancellationToken ct)
    {
        // ATTACH <key> <title> <cwd> <options>
        var parts = request.Split(' ');
        if (parts.Length < 5)
        {
            WriteLine(pipe, PtyFrame.Error + " attach-args");
            return;
        }
        var key = PtyHostProtocol.UnB64(parts[1]);
        var title = PtyHostProtocol.UnB64(parts[2]);
        var cwd = PtyHostProtocol.UnB64(parts[3]);
        var options = PtyHostProtocol.DecodeOptions(PtyHostProtocol.UnB64(parts[4]));
        if (key.Length == 0)
        {
            WriteLine(pipe, PtyFrame.Error + " attach-key");
            return;
        }

        Hosted hosted;
        var reused = false;
        lock (Gate)
        {
            hosted = Sessions.TryGetValue(key, out var existing) ? existing : new Hosted(key);
            Sessions[key] = hosted;
            if (!hosted.Host.IsRunning)
            {
                try
                {
                    hosted.Host.StartForHost(options, hosted.Fanout.Push);
                }
                catch (Exception ex)
                {
                    WriteLine(pipe, PtyFrame.Error + " start " + ex.GetType().Name);
                    return;
                }
                hosted.Fanout.ResetJournal();
                hosted.Nonce = PtyHostProtocol.NonceOf(options) ?? "";
                reused = false;
            }
            else
            {
                // 分离期间窗口尺寸可能变了：附着时按当前网格对齐。
                if (options.Columns > 0 && options.Rows > 0) hosted.Host.Resize(options.Columns, options.Rows);
                reused = true;
            }
            hosted.Title = title;
            hosted.Cwd = cwd;
            hosted.ParkedAt = DateTimeOffset.Now;
        }

        // T-04：Fanout.Attach 返回已单点净化的回放文本，宿主不再二次净化。
        var (reader, replay) = hosted.Fanout.Attach(includeJournal: false);
        var writeGate = new object();
        var session = hosted.BeginAttachment(pipe, writeGate);
        WriteLine(pipe, PtyFrame.Ok + " " + hosted.Host.ChildPid, writeGate);
        WriteLine(pipe, reused ? PtyFrame.Reused + " 1" : PtyFrame.Reused + " 0", writeGate);
        WriteLine(pipe, PtyFrame.Nonce + " " + PtyHostProtocol.B64(hosted.Nonce), writeGate);
        WriteLine(pipe, $"{PtyFrame.Journal} {Encoding.UTF8.GetByteCount(replay)}", writeGate);
        Write(pipe, Encoding.UTF8.GetBytes(replay), writeGate);

        var outputTask = Task.Run(() => PumpToPipe(pipe, reader, writeGate, ct));
        try
        {
            ReadClientFrames(pipe, hosted, session, ct);
        }
        catch (Exception) { /* 客户端断开 / 被新附着顶掉 */ }
        finally
        {
            // 只有仍归本次附着时才收尾：被新客户端顶掉时不能把新读端一起摘了。
            var owned = hosted.IsCurrentAttachment(session);
            hosted.EndAttachment(session);
            if (owned)
            {
                hosted.Fanout.Detach();
                hosted.ParkedAt = DateTimeOffset.Now;
            }
        }
        // 客户端断开：输出任务随读端结束；进程与日志保留，等下一次附着。
        try { await outputTask.ConfigureAwait(false); }
        catch (Exception) { /* 管道已关 */ }
        _lastActivity = Environment.TickCount64;
    }

    private static void PumpToPipe(Stream pipe, Stream reader, object writeGate, CancellationToken ct)
    {
        // 独占一个线程做阻塞读：与客户端的读循环共用管道写锁，不能被 async 状态机串在一起。
        var buffer = new byte[8192];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = reader.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                if (!TryWrite(pipe, Encoding.UTF8.GetBytes($"D {n}\n"), writeGate)) break;
                if (!TryWrite(pipe, buffer.AsSpan(0, n), writeGate)) break;
            }
        }
        catch (Exception) { /* 客户端断开 / 取消 */ }
    }

    private static void ReadClientFrames(Stream pipe, Hosted hosted, long session, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && hosted.IsCurrentAttachment(session))
        {
            var line = PtyHostClient.ReadLine(pipe);
            if (line is null) return;
            if (line.Length == 0) continue;
            switch (line[0])
            {
                case 'I':
                {
                    var length = line.Length > 2 && int.TryParse(line.AsSpan(2), out var parsed) ? parsed : 0;
                    if (length <= 0) continue;
                    var payload = PtyHostClient.ReadExact(pipe, length);
                    if (payload is null) return;
                    _ = hosted.Host.SendAsync(Encoding.UTF8.GetString(payload));
                    break;
                }
                case 'R':
                {
                    var parts = line.Split(' ');
                    if (parts.Length >= 3 && int.TryParse(parts[1], out var cols) &&
                        int.TryParse(parts[2], out var rows)) hosted.Host.Resize(cols, rows);
                    break;
                }
                case 'K':
                    hosted.Host.Stop();
                    break;
            }
        }
    }

    // ───────────────────────── 空闲退出 ─────────────────────────

    private static async Task WatchIdleAsync(CancellationTokenSource cts)
    {
        while (!cts.IsCancellationRequested)
        {
            try { await Task.Delay(30_000, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            List<string> dead;
            lock (Gate)
            {
                // 已退出的会话留着没有价值：下次附着会按同一份启动参数起新 shell。
                dead = Sessions.Where(entry => !entry.Value.Host.IsRunning).Select(entry => entry.Key).ToList();
                foreach (var key in dead) Sessions.Remove(key);
            }
            var idle = Environment.TickCount64 - Interlocked.Read(ref _lastActivity);
            if (dead.Count == 0 && Sessions.Count == 0 && Volatile.Read(ref _connections) == 0 && idle > _idleExitMs)
            {
                cts.Cancel();
                return;
            }
        }
    }

    // ───────────────────────── 写管道 ─────────────────────────

    private static void WriteLine(Stream pipe, string line, object? gate = null)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        if (gate is null) TryWrite(pipe, bytes, new object());
        else TryWrite(pipe, bytes, gate);
    }

    private static bool TryWrite(Stream pipe, ReadOnlySpan<byte> bytes, object gate)
    {
        lock (gate)
        {
            try
            {
                pipe.Write(bytes);
                pipe.Flush();
                return true;
            }
            catch (Exception) { return false; }
        }
    }

    private static void Write(Stream pipe, ReadOnlySpan<byte> bytes, object gate) => TryWrite(pipe, bytes, gate);

    /// <summary>一条被宿主持有的会话：shell 进程、输出日志与当前附着者。</summary>
    private sealed class Hosted
    {
        private readonly object _attachGate = new();
        private long _attachmentId;
        private NamedPipeServerStream? _pipe;
        private object? _writeGate;
        private long _parkedAt = DateTimeOffset.Now.ToUnixTimeMilliseconds();

        public Hosted(string key)
        {
            Key = key;
            Host.Exited += code => BroadcastExit(code);
        }

        public string Key { get; }
        public TerminalHost Host { get; } = new();
        public PtyOutputFanout Fanout { get; } = new();
        public string Title { get; set; } = "";
        public string Cwd { get; set; } = "";
        public string Nonce { get; set; } = "";

        public DateTimeOffset ParkedAt
        {
            get { lock (_attachGate) return DateTimeOffset.FromUnixTimeMilliseconds(_parkedAt); }
            set { lock (_attachGate) _parkedAt = value.ToUnixTimeMilliseconds(); }
        }

        public void ReadInfo(out string title, out string cwd, out DateTimeOffset parkedAt)
        {
            lock (_attachGate)
            {
                title = Title;
                cwd = Cwd;
                parkedAt = DateTimeOffset.FromUnixTimeMilliseconds(_parkedAt);
            }
        }

        public long BeginAttachment(NamedPipeServerStream pipe, object writeGate)
        {
            NamedPipeServerStream? previous;
            long id;
            lock (_attachGate)
            {
                _attachmentId++;
                id = _attachmentId;
                previous = _pipe;
                _pipe = pipe;
                _writeGate = writeGate;
            }
            // 旧附着（另一个窗口 / 同页签双开）立刻断掉：它的读循环会醒，输出泵随之停。
            if (previous is not null && !ReferenceEquals(previous, pipe))
            {
                try { previous.Dispose(); } catch (Exception) { /* 已关 */ }
            }
            return id;
        }

        public bool IsCurrentAttachment(long session)
        {
            lock (_attachGate) return _attachmentId == session;
        }

        public void EndAttachment(long session)
        {
            lock (_attachGate)
            {
                if (_attachmentId != session) return;
                _pipe = null;
                _writeGate = null;
            }
        }

        /// <summary>shell 退出：把退出码发给当前附着者并关掉这条连接（下一次附着会起新进程）。</summary>
        private void BroadcastExit(int code)
        {
            NamedPipeServerStream? pipe;
            object? gate;
            lock (_attachGate)
            {
                pipe = _pipe;
                gate = _writeGate;
                _parkedAt = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            }
            if (pipe is null) return;
            if (gate is not null) TryWrite(pipe, Encoding.UTF8.GetBytes($"E {code}\n"), gate);
            try { pipe.Dispose(); } catch (Exception) { /* 已关 */ }
        }
    }
}
