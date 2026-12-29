using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Coax.Desktop.Services;

/// <summary>
/// 内嵌终端宿主（ConPTY 版）：CreatePseudoConsole + PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE 启动无窗口
/// pwsh（回退 powershell.exe / cmd）。子进程以为自己连着真终端，光标定位/清屏/256 色 VT 全量可达；
/// 原始 VT 流从 conpty 输出管道泵出（DataReceived），输入原样写回 conpty 输入管道（SendAsync）。
/// VT 解析与网格渲染在 <see cref="ViewModels.TerminalViewModel"/>（Pseudoconsole API 顺序按微软官方样例：
/// CreatePipe 可继承 → SetHandleInformation 清父端继承位 → CreatePseudoConsole → 属性表挂 0x00020016 →
/// CreateProcessW EXTENDED_STARTUPINFO_PRESENT + bInheritHandles=false + 不挂 std handle）。
/// </summary>
public sealed class TerminalHost : IDisposable
{
    private readonly object _gate = new();
    // 每一代 conpty 资源单独成对象：重启会换成新对象，旧一代的退出结算只碰自己的句柄，
    // 不会把新一代的进程 / 控制台 / 输入流当成自己的关掉（多终端与重启同源）。
    private Session? _session;
    private int _generation;
    private bool _disposed;

    /// <summary>主窗口句柄（R2）：已知时新建的 conhost 直接 reparent 过去。</summary>
    private IntPtr _windowHandle;

    /// <summary>一段终端输出（原始 VT 流，未分行，由渲染层解析）。</summary>
    public event Action<string>? DataReceived;

    /// <summary>进程退出（退出码）。</summary>
    public event Action<int>? Exited;

    /// <summary>初始网格尺寸（Resize 可改）。</summary>
    public int Columns { get; private set; } = 120;
    public int RowsCount { get; private set; } = 30;

    public bool IsRunning
    {
        get { lock (_gate) return _session is { Alive: true }; }
    }

    public string ShellName { get; private set; } = "pwsh";

    /// <summary>子进程 pid（启动后有效；诊断/Stop 用）。</summary>
    public int ChildPid { get; private set; }

    private volatile string? _lastWriteError;

    /// <summary>最近一次输入写入的失败原因（诊断用，null=成功）。</summary>
    public string? LastWriteError
    {
        get => _lastWriteError;
        private set => _lastWriteError = value;
    }

    /// <summary>输入写队列条数上限（每块 ≤ <see cref="InputChunkBytes"/> 字节，合计 ≤ 1 MiB）。</summary>
    private const int InputQueueChunks = 256;

    /// <summary>输入按块入队的单块字节上限：超大粘贴不会以单块绕过队列上限。</summary>
    private const int InputChunkBytes = 4096;

    /// <summary>最近一次 ResizePseudoConsole 的 HRESULT（诊断用；0=S_OK，-1=尚未调用）。</summary>
    public int LastResizeHr { get; private set; } = -1;

    /// <summary>子进程退出码（未退出时为 -1）。控件模式用它填 <see cref="IPtyConnection.ExitCode"/> 语义。</summary>
    public int LastExitCode { get; private set; } = -1;

    /// <summary>
    /// 控件模式（P4）：把 conpty 输出读端直接交给终端的读循环。宿主此时不起泵线程，
    /// 否则两个读者会把同一字节流拆散（设计文档 §6.5 单一读者）。
    /// </summary>
    public Stream? OutputStream
    {
        get { lock (_gate) return _session is { Alive: true } s ? s.Output : null; }
    }

    /// <summary>控件模式：conpty 输入写端（终端控件把自己的输入写这里）。</summary>
    public Stream? InputStream
    {
        get { lock (_gate) return _session is { Alive: true } s ? s.InputWriter : null; }
    }

    // 四个增强入口的最近返回码（R2 真机证据）：-1 = 导出缺失 / 尚未调用。
    private static int _enhClear = -1;
    private static int _enhShow = -1;
    private static int _enhReparent = -1;
    private static int _enhRelease = -1;

    /// <summary>
    /// 原生 conhost 窗口模式（默认关）。自绘 VT 网格的终端不需要 conhost 窗口：
    /// 一旦把 conhost 窗口显示出来或挂进主窗口，它就成了真正的窗口，子进程用
    /// GetConsoleScreenBufferInfo 读到的是窗口矩形而不是 PTY 尺寸——主窗口停在屏外时
    /// 还会读到负坐标，grok 会按两万列布局、单帧涨到几十 MB，界面表现为「画面不出来」。
    /// 需要原生窗口那套能力时设 <c>COAX_TERM_NATIVE_WINDOW=1</c>。
    /// </summary>
    private static readonly bool NativeWindowMode =
        Environment.GetEnvironmentVariable("COAX_TERM_NATIVE_WINDOW") == "1";

    /// <summary>增强入口返回码一行文本：<c>clear=0 show=0 rep=0 rel=0</c>（0 = S_OK）。</summary>
    public string EnhanceResultText
    {
        get
        {
            lock (typeof(TerminalHost))
                return $"clear={_enhClear} show={_enhShow} rep={_enhReparent} rel={_enhRelease}";
        }
    }

    /// <summary>
    /// 启动终端。同一个宿主重复 Start 会抛异常（先 Stop/Dispose 再起），避免两代 conpty 抢同一份状态；
    /// 多实例靠各自 new 一个 <see cref="TerminalHost"/>。shellOverride 仅诊断用（如 cmd.exe）。
    /// <paramref name="initScript"/> 非空时以 <c>-EncodedCommand</c> 在交互会话启动时执行一次
    /// （P4 shell 集成：包装 prompt 写 OSC 133 标记），随后照常进入交互；cmd.exe 忽略该参数。
    /// </summary>
    public void Start(string cwd, string? shellOverride = null, string? initScript = null,
        string? shellArgs = null)
        => Start(TerminalStartOptions.FromLegacy(cwd, shellOverride, initScript, shellArgs));

    /// <summary>按显式启动选项起终端（R0）：shell / 参数 / env / cwd / 网格一次收口。</summary>
    public void Start(TerminalStartOptions options) => StartCore(options, pumpOutput: true);

    /// <summary>
    /// 控件模式启动（P4）：输出读端交给终端控件的读循环，这里不起泵线程。
    /// 由 <see cref="OutputStream"/> / <see cref="InputStream"/> 交出两端；Resize / Stop 语义不变。
    /// </summary>
    public void StartForControl(TerminalStartOptions options) => StartCore(options, pumpOutput: false);

    /// <summary>
    /// A1 独立宿主模式：宿主自己起泵线程独占读端，原始字节交给 <paramref name="rawSink"/>。
    /// 控件不直接读 conpty 流，避免分离 / 附着时两个读者抢同一条流。
    /// </summary>
    public void StartForHost(TerminalStartOptions options, Action<byte[], int> rawSink)
        => StartCore(options, pumpOutput: true, rawSink: rawSink);

    /// <summary>测试缝：启动流程各阶段后触发（"attr" / "process" / "session" / "reparent"），可抛异常验证统一回滚。</summary>
    internal static Action<string>? StartStageHookForTest;

    private void StartCore(TerminalStartOptions options, bool pumpOutput, Action<byte[], int>? rawSink = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is { Alive: true })
                throw new InvalidOperationException("终端已在运行：先 Stop/Dispose 再 Start");
        }

        var cwd = options.Cwd;
        var shellPath = options.ShellPath ?? ResolveShell();
        var isCmd = string.Equals(Path.GetFileNameWithoutExtension(shellPath), "cmd", StringComparison.OrdinalIgnoreCase);
        var args = isCmd
            ? options.ShellArgs ?? "/k"
            : options.ShellArgs ?? (string.IsNullOrEmpty(options.InitScript)
                ? (options.PreserveShellProfile ? "-NoLogo -NoExit" : "-NoLogo -NoProfile -NoExit")
                : (options.PreserveShellProfile ? "-NoLogo -NoExit" : "-NoLogo -NoProfile -NoExit") +
                  " -EncodedCommand " +
                  Convert.ToBase64String(Encoding.Unicode.GetBytes(options.InitScript)));
        if (options.Columns > 0) Columns = options.Columns;
        if (options.Rows > 0) RowsCount = options.Rows;
        var cmdLine = "\"" + shellPath + "\" " + args;
        var size = new ConPty.COORD((short)Columns, (short)RowsCount);
        Trace($"start cmd='{cmdLine}' cwd='{cwd}' size={Columns}x{RowsCount}");

        IntPtr inRead = IntPtr.Zero, inWrite = IntPtr.Zero, outRead = IntPtr.Zero, outWrite = IntPtr.Zero;
        IntPtr hpc = IntPtr.Zero, hProcess = IntPtr.Zero, hThread = IntPtr.Zero;
        FileStream? input = null, output = null;
        Session? session = null;
        try
        {
            // ―― 1) 管道（可继承，父端稍后清位）――
            var sa = new ConPty.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<ConPty.SECURITY_ATTRIBUTES>(), bInheritHandle = true };
            if (!ConPty.CreatePipe(out inRead, out inWrite, ref sa, 0))
                throw CreateFail("CreatePipe(in)");
            if (!ConPty.CreatePipe(out outRead, out outWrite, ref sa, 0))
                throw CreateFail("CreatePipe(out)");
            // 父端自用的两把端点清继承位（conhost 只拿对端）。
            ConPty.SetHandleInformation(inRead, ConPty.HANDLE_FLAG_INHERIT, 0);
            ConPty.SetHandleInformation(outWrite, ConPty.HANDLE_FLAG_INHERIT, 0);

            // ―― 2) 伪控制台 ――
            var ok = ConPtyApi.Create(size, inRead, outWrite, 0, out hpc) == 0;
            if (ok)
                Trace($"pipes in(r/w)={inRead}/{inWrite} out(r/w)={outRead}/{outWrite} hpc=0x{hpc.ToInt64():X}");
            // conhost 已占用对端，父端立刻关掉（避免句柄泄漏）。
            ConPty.CloseHandle(inRead); inRead = IntPtr.Zero;
            ConPty.CloseHandle(outWrite); outWrite = IntPtr.Zero;
            if (!ok) throw CreateFail("CreatePseudoConsole");

            // ―― 3) 属性表：一个槽挂 PSEUDOCONSOLE ――
            var attrSize = IntPtr.Zero;
            ConPty.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            var attrList = Marshal.AllocHGlobal((int)attrSize);
            try
            {
                if (!ConPty.InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
                    throw CreateFail("InitializeProcThreadAttributeList");
                if (!ConPty.UpdateProcThreadAttribute(attrList, 0, (IntPtr)ConPty.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                        hpc, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw CreateFail("UpdateProcThreadAttribute");
                StartStageHookForTest?.Invoke("attr");

                // ―― 4) env 块（继承父 env + TERM/COLORTERM）+ 进程（bInheritHandles=false，不挂 std handle）――
                var envPtr = BuildEnvironmentBlock(options.Env);
                try
                {
                    var siex = new ConPty.STARTUPINFOEX();
                    siex.StartupInfo.cb = Marshal.SizeOf<ConPty.STARTUPINFOEX>();
                    // 宿主自身 stdout 常被重定向（IDE/agent shell）。显式声明「std 句柄由伪控制台接管」，
                    // 否则子进程会沿用父控制台的句柄：提示符打到父终端，输入也读不到 PTY。
                    siex.StartupInfo.dwFlags = ConPty.STARTF_USESTDHANDLES;
                    siex.StartupInfo.hStdInput = IntPtr.Zero;
                    siex.StartupInfo.hStdOutput = IntPtr.Zero;
                    siex.StartupInfo.hStdError = IntPtr.Zero;
                    siex.lpAttributeList = attrList;
                    var flags = ConPty.EXTENDED_STARTUPINFO_PRESENT | ConPty.CREATE_UNICODE_ENVIRONMENT;
                    if (!ConPty.CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags,
                            envPtr, string.IsNullOrWhiteSpace(cwd) ? null : cwd, ref siex, out var pi))
                        throw CreateFail("CreateProcessW");
                    hProcess = pi.hProcess;
                    hThread = pi.hThread;
                    ChildPid = pi.dwProcessId;
                    Trace($"spawned pid={pi.dwProcessId} hProcess=0x{pi.hProcess.ToInt64():X}");
                    StartStageHookForTest?.Invoke("process");
                }
                finally
                {
                    Marshal.FreeHGlobal(envPtr);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(attrList);
            }
            if (hThread != IntPtr.Zero)
            {
                ConPty.CloseHandle(hThread); // 主线程句柄立即可关
                hThread = IntPtr.Zero;
            }

            // ―― 5) 父端 IO：输入写端 / 输出读端包成 FileStream（SafeFileHandle 持有并负责关闭）――
            // 管道来自 CreatePipe（同步句柄），FileStream 不能声明 isAsync:true
            // （会抛 ArgumentException: Handle does not support asynchronous operations）；
            // 异步写循环在池线程上跑阻塞写，不占 UI 线程也不持锁。
            var inputHandle = new SafeFileHandle(inWrite, ownsHandle: true);
            inWrite = IntPtr.Zero;
            try
            {
                input = new FileStream(inputHandle, FileAccess.Write, bufferSize: 4096, isAsync: false);
            }
            catch
            {
                inputHandle.Dispose();
                throw;
            }
            var outputHandle = new SafeFileHandle(outRead, ownsHandle: true);
            outRead = IntPtr.Zero;
            try
            {
                output = new FileStream(outputHandle, FileAccess.Read, bufferSize: 8192, isAsync: false);
            }
            catch
            {
                outputHandle.Dispose();
                throw;
            }

            session = new Session
            {
                Gen = Interlocked.Increment(ref _generation),
                Hpc = hpc,
                Process = hProcess,
                Input = input,
                Output = output,
            };
            hpc = IntPtr.Zero;
            hProcess = IntPtr.Zero;
            input = null;
            output = null;
            session.InputWriter = new InputQueueStream(this, session);
            StartStageHookForTest?.Invoke("session");
            lock (_gate)
            {
                _session = session;
                session.Alive = true;
            }
            StartStageHookForTest?.Invoke("reparent");
            if (NativeWindowMode && _windowHandle != IntPtr.Zero)
            {
                var hr = ConPtyApi.Reparent(session.Hpc, _windowHandle);
                lock (typeof(TerminalHost)) _enhReparent = hr;
            }

            ShellName = Path.GetFileNameWithoutExtension(shellPath);
            // 预执行门禁（第一层兜底）：PowerShell 会话在字节进 PTY 前先过文本规则；
            // AST 门禁由启动脚本注入（TerminalGuardScript），这里覆盖它来不及生效的写入。
            if (IsPowerShell(shellPath))
            {
                session.InputGuard = new TerminalInputGuard(
                    text => EnqueueInput(session, Encoding.UTF8.GetBytes(text)), Trace);
            }
            session.StartWriteLoop(WriteLoopAsync);
            // 控件模式不启泵：读循环属于终端控件，两处同时读会把字节流拆散。
            if (pumpOutput) _ = PumpOutputAsync(session, rawSink);
            _ = WatchExitAsync(session);
            Trace($"pump+watch started gen={session.Gen} pump={pumpOutput}");
        }
        catch
        {
            // 统一回滚：任一步失败（含属性表 / 进程创建 / FileStream 构造 / Reparent）都关闭已拿到的
            // 伪控制台、进程与管道句柄，避免启动失败累积泄漏。
            if (session is not null)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_session, session)) _session = null;
                    session.Alive = false;
                }
                session.CancelWrites();
                session.CloseHandles();
            }
            else
            {
                try { input?.Dispose(); } catch { /* 已关闭 */ }
                try { output?.Dispose(); } catch { /* 已关闭 */ }
                if (hpc != IntPtr.Zero)
                {
                    try { ConPtyApi.Close(hpc); } catch { /* 伪控制台未建成 / 已关闭 */ }
                }
                if (hProcess != IntPtr.Zero)
                {
                    try { ConPty.TerminateProcess(hProcess, 1); } catch { /* 进程已退出 */ }
                    ConPty.CloseHandle(hProcess);
                }
                if (inWrite != IntPtr.Zero) ConPty.CloseHandle(inWrite);
                if (outRead != IntPtr.Zero) ConPty.CloseHandle(outRead);
            }
            if (hThread != IntPtr.Zero) ConPty.CloseHandle(hThread);
            if (inRead != IntPtr.Zero) ConPty.CloseHandle(inRead);
            if (outWrite != IntPtr.Zero) ConPty.CloseHandle(outWrite);
            throw;
        }
    }
    private static InvalidOperationException CreateFail(string what)
    {
        var err = Marshal.GetLastWin32Error();
        return new InvalidOperationException($"{what} 失败（Win32Error {err}）");
    }

    // 诊断口：设 COAX_TERMHOST_TRACE=<文件路径> 时把管道/进程事件按行追加，用于排查「ConPTY 无输出」。
    private static readonly string? TracePath = Environment.GetEnvironmentVariable("COAX_TERMHOST_TRACE");

    private static void Trace(string message)
    {
        if (string.IsNullOrEmpty(TracePath)) return;
        try
        {
            lock (typeof(TerminalHost))
                File.AppendAllText(TracePath, $"{DateTime.Now:HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}");
        }
        catch { /* 诊断失败不影响终端 */ }
    }

    /// <summary>
    /// 写终端输入。进程未启动时忽略。文本按原样放入有界写队列后立即返回（不在调用线程做管道 I/O）；
    /// 队列满时丢最旧输入块并记 <see cref="LastWriteError"/>，保证调用方（含服务端读线程）不被阻塞。
    /// </summary>
    public Task SendAsync(string text)
    {
        Session? session;
        lock (_gate) session = _session is { Alive: true } s ? s : null;
        if (session is null || text.Length == 0) return Task.CompletedTask;
        try
        {
            WriteInput(session, Encoding.UTF8.GetBytes(text));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            LastWriteError = ex.GetType().Name + ": " + ex.Message;
        }
        return Task.CompletedTask;
    }

    /// <summary>所有输入写入的统一入口：先过预执行门禁，命中时只回写错误、不再转发原命令。</summary>
    private void WriteInput(Session session, byte[] bytes)
    {
        if (session.InputGuard is { } guard && !guard.TryAccept(bytes)) return;
        EnqueueInput(session, bytes);
    }

    private void EnqueueInput(Session session, byte[] bytes)
    {
        for (var offset = 0; offset < bytes.Length; offset += InputChunkBytes)
        {
            var len = Math.Min(InputChunkBytes, bytes.Length - offset);
            var chunk = offset == 0 && len == bytes.Length ? bytes : bytes.AsSpan(offset, len).ToArray();
            if (session.Writes.Writer.TryWrite(chunk)) continue;
            var queued = false;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (session.WriteCts.IsCancellationRequested) return;
                if (!session.Writes.Reader.TryRead(out var dropped))
                {
                    queued = session.Writes.Writer.TryWrite(chunk);
                    if (queued) break;
                    continue;
                }
                Interlocked.Add(ref session.InputDroppedBytes, dropped.Length);
                Interlocked.Increment(ref session.InputDroppedChunks);
                LastWriteError = $"输入队列已满：丢弃最旧 {dropped.Length} 字节";
                if (session.Writes.Writer.TryWrite(chunk)) { queued = true; break; }
            }
            if (!queued)
            {
                Interlocked.Add(ref session.InputDroppedBytes, chunk.Length);
                Interlocked.Increment(ref session.InputDroppedChunks);
                LastWriteError = $"输入队列已满：丢弃 {chunk.Length} 字节";
            }
        }
    }

    private async Task WriteLoopAsync(Session session)
    {
        var ct = session.WriteCts.Token;
        try
        {
            while (await session.Writes.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (session.Writes.Reader.TryRead(out var chunk))
                {
                    var input = session.Input;
                    if (input is null) return;
                    await input.WriteAsync(chunk, ct).ConfigureAwait(false);
                    await input.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { /* Stop / Dispose */ }
        catch (IOException ex) { LastWriteError = ex.GetType().Name + ": " + ex.Message; }
        catch (ObjectDisposedException ex) { LastWriteError = ex.GetType().Name + ": " + ex.Message; }
        catch (Exception ex) { LastWriteError = ex.GetType().Name + ": " + ex.Message; }
    }

    /// <summary>控件模式的输入写端：写入同一有界写队列（同步 Write 也只入队，不在调用线程碰管道）。</summary>
    private sealed class InputQueueStream : Stream
    {
        private readonly TerminalHost _host;
        private readonly Session _session;

        public InputQueueStream(TerminalHost host, Session session)
        {
            _host = host;
            _session = session;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0 || !_session.Alive) return;
            var copy = offset == 0 && count == buffer.Length ? buffer : buffer.AsSpan(offset, count).ToArray();
            _host.WriteInput(_session, copy);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!cancellationToken.IsCancellationRequested && buffer.Length > 0 && _session.Alive)
                _host.WriteInput(_session, buffer.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>调整伪控制台网格（后续输出按新尺寸回绘）。</summary>
    public void Resize(int columns, int rows)
    {
        if (columns <= 0 || rows <= 0 || columns > 500 || rows > 300) return;
        Columns = columns;
        RowsCount = rows;
        IntPtr hpc;
        int gen;
        lock (_gate)
        {
            if (_session is { Alive: true, Hpc: var h } s && h != IntPtr.Zero)
            {
                hpc = h;
                gen = s.Gen;
            }
            else
            {
                return;
            }
        }
        // 原生调用放在锁外：输入写循环 / Stop 不因 Resize 互相等待。
        var size = new ConPty.COORD((short)columns, (short)rows);
        var hr = ConPtyApi.Resize(hpc, size);
        LastResizeHr = hr;
        Trace($"resize gen={gen} {columns}x{rows} hr=0x{hr:X8}");
    }

    /// <summary>当前伪控制台句柄（诊断 / 自检用；0 = 未启动）。</summary>
    public IntPtr PseudoConsoleHandle => CurrentHpc();

    /// <summary>清 conhost 屏幕缓冲（R2 的 ConptyClearPseudoConsole）；不支持时静默跳过。</summary>
    public void ClearScreen()
    {
        var hpc = CurrentHpc();
        if (hpc == IntPtr.Zero) return;
        var hr = ConPtyApi.Clear(hpc);
        lock (typeof(TerminalHost)) _enhClear = hr;
    }

    /// <summary>按页签可见性显示 / 隐藏 conhost（R2）；系统后端与旧 dll 静默跳过。</summary>
    public void SetVisible(bool visible)
    {
        var hpc = CurrentHpc();
        if (hpc == IntPtr.Zero) return;
        // 自绘网格下只保证 conhost 窗口不出现：窗口一旦可见就会改写控制台的窗口矩形，
        // 子进程据此算出的行列数会和 PTY 尺寸对不上（见 NativeWindowMode）。
        var want = NativeWindowMode && visible;
        var hr = ConPtyApi.SetVisible(hpc, want);
        lock (typeof(TerminalHost)) _enhShow = hr;
    }

    /// <summary>记录主窗口句柄并 reparent conhost（R2）；窗口句柄变化时更新。</summary>
    public void AttachWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        _windowHandle = hwnd;
        if (!NativeWindowMode)
        {
            lock (typeof(TerminalHost)) _enhReparent = -1;
            return;
        }
        var hpc = CurrentHpc();
        if (hpc == IntPtr.Zero) return;
        var hr = ConPtyApi.Reparent(hpc, hwnd);
        lock (typeof(TerminalHost)) _enhReparent = hr;
    }

    /// <summary>释放 conhost 引用（跨窗口迁移 / 分离时用），正常关闭仍走 Close。</summary>
    public void Detach()
    {
        var hpc = CurrentHpc();
        if (hpc == IntPtr.Zero) return;
        var hr = ConPtyApi.Release(hpc);
        lock (typeof(TerminalHost)) _enhRelease = hr;
    }

    private IntPtr CurrentHpc()
    {
        lock (_gate)
            return _session is { Alive: true, Hpc: var hpc } && hpc != IntPtr.Zero ? hpc : IntPtr.Zero;
    }

    /// <summary>等待子进程退出（控件模式的 <c>IPtyConnection.WaitForExit</c>）。</summary>
    public bool WaitForExit(int milliseconds)
    {
        if (!IsRunning) return true;
        var deadline = Environment.TickCount64 + Math.Max(0, milliseconds);
        while (IsRunning)
        {
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(10);
        }
        return true;
    }

    public void Stop()
    {
        Session? session;
        lock (_gate)
        {
            session = _session;
            if (session is not null) session.Alive = false;
        }
        LastWriteError = null;
        if (session is null) return;
        session.CancelWrites();
        var h = session.Process;
        if (h != IntPtr.Zero)
        {
            try { ConPty.TerminateProcess(h, 1); } catch { /* 已退出 */ }
        }
    }

    /// <summary>shell 是否为 PowerShell（<c>pwsh</c> / Windows PowerShell）。空路径按本机探测结果判断。</summary>
    internal static bool IsPowerShell(string? shellPath)
    {
        var name = Path.GetFileNameWithoutExtension(shellPath ?? ResolveShell());
        return name.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("powershell", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResolveShell()
    {
        foreach (var candidate in new[] { "pwsh.exe", "powershell.exe", "cmd.exe" })
        {
            var found = FindOnPath(candidate);
            if (found is not null) return found;
        }
        return "cmd.exe";
    }

    private static string? FindOnPath(string fileName)
    {
        var pathExts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE").Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Directory.Exists(dir)) continue;
            var full = Path.Combine(dir, fileName);
            if (File.Exists(full)) return full;
            foreach (var ext in pathExts)
            {
                var withExt = Path.Combine(dir, fileName + ext.ToLowerInvariant());
                if (File.Exists(withExt)) return withExt;
            }
        }
        return null;
    }

    /// <summary>继承父 env + TERM/COLORTERM；返回双 NUL 结尾的 UTF-16 环境块指针（调用方负责 FreeHGlobal）。</summary>
    private static IntPtr BuildEnvironmentBlock(IReadOnlyDictionary<string, string>? extra = null)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            if (de.Key is string k && de.Value is string v) env[k] = v;
        }
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
                if (!string.IsNullOrWhiteSpace(key)) env[key] = value ?? "";
        }
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        // VS Code / Windows Terminal 同义：脚本据此判断自己跑在 Coax 的终端里。
        env["TERM_PROGRAM"] = "coax";

        var sb = new StringBuilder();
        foreach (var kv in env) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        sb.Append('\0');
        var chars = sb.ToString().ToCharArray();
        var ptr = Marshal.AllocHGlobal(chars.Length * 2);
        Marshal.Copy(chars, 0, ptr, chars.Length);
        return ptr;
    }

    /// <summary>取证：泵读循环的读次数 / 最近一次异常（A1 独立宿主）。</summary>
    public static long TotalPumpReads;
    public static string? LastPumpError;

    private async Task PumpOutputAsync(Session session, Action<byte[], int>? rawSink = null)
    {
        var stream = session.Output;
        if (stream is null) return;
        var buf = new byte[8192];
        // ConPTY 输出不保证是 UTF-8（cmd 在 chcp 936 下吐 GBK）：首段按字节判定，之后流式续接。
        var decoder = new TerminalTextDecoder();
        Trace($"pump enter gen={session.Gen} handle0x{stream.SafeFileHandle.DangerousGetHandle().ToInt64():X}");
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
                Trace($"pump read n={n}");
                if (n <= 0) break;
                TotalPumpReads++;
                if (rawSink is not null)
                {
                    // A1：原始字节交给独立宿主（解码与分发在 PtyOutputFanout）。
                    rawSink(buf[..n], n);
                    continue;
                }
                DumpRawBytes(buf.AsSpan(0, n));
                var text = DecodeChunk(decoder, buf.AsSpan(0, n));
                if (text.Length > 0)
                {
                    DumpRaw(text);
                    DataReceived?.Invoke(text);
                }
            }
        }
        catch (IOException ex) { Trace("pump IOException " + ex.Message); /* conhost 关闭 */ }
        catch (ObjectDisposedException) { Trace("pump disposed"); /* 已释放 */ }
        catch (Exception ex) { LastPumpError = ex.GetType().Name + ": " + ex.Message; Trace("pump " + ex.GetType().Name + ": " + ex.Message); throw; }
        Trace($"pump exit gen={session.Gen}");
    }

    /// <summary>
    /// 解码失败不能带走泵线程：一次异常会让终端此后永久无输出（管道写满后子进程还会卡在写调用里）。
    /// 失败时按 UTF-8 出替换字符，保持终端可用。
    /// </summary>
    private static string DecodeChunk(TerminalTextDecoder decoder, ReadOnlySpan<byte> bytes)
    {
        try
        {
            return decoder.Push(bytes);
        }
        catch (Exception ex)
        {
            Trace("pump decode " + ex.GetType().Name + ": " + ex.Message);
            return Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>诊断用：<c>COAX_DUMP_PTY</c> 指向文件时，把 PTY 原始输出逐段追加进去。</summary>
    private static readonly string? DumpPath = Environment.GetEnvironmentVariable("COAX_DUMP_PTY");
    private static readonly object DumpGate = new();

    private static void DumpRaw(string text)
    {
        if (string.IsNullOrEmpty(DumpPath)) return;
        try { lock (DumpGate) File.AppendAllText(DumpPath, text); }
        catch (Exception) { /* 取证辅助：写不了不拦终端 */ }
    }

    /// <summary>诊断用：<c>COAX_DUMP_PTY_RAW</c> 指向文件时，把 PTY 原始字节（解码前）逐段追加进去。</summary>
    private static readonly string? RawDumpPath = Environment.GetEnvironmentVariable("COAX_DUMP_PTY_RAW");

    private static void DumpRawBytes(ReadOnlySpan<byte> bytes)
    {
        if (string.IsNullOrEmpty(RawDumpPath)) return;
        try
        {
            lock (DumpGate)
                using (var fs = new FileStream(RawDumpPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    fs.Write(bytes);
        }
        catch (Exception) { /* 取证辅助：写不了不拦终端 */ }
    }

    private Task WatchExitAsync(Session session)
    {
        var h = session.Process;
        return Task.Run(() =>
        {
            if (h == IntPtr.Zero) return;
            ConPty.WaitForSingleObject(h, 0xFFFFFFFFu);
            var exit = 0;
            ConPty.GetExitCodeProcess(h, out exit);
            LastExitCode = exit;
            ConPty.CloseHandle(h);
            session.Process = IntPtr.Zero;
            bool current;
            lock (_gate)
            {
                // 只结算属于自己这一代的实例状态：重启后旧一代的退出不能把新一代标成「已退出」。
                current = ReferenceEquals(_session, session);
                if (current) session.Alive = false;
            }
            session.CloseHandles();
            if (current) Exited?.Invoke(exit);
            Trace($"watch exit gen={session.Gen} code={exit} current={current}");
        });
    }

    public void Dispose()
    {
        Session? session;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            session = _session;
            _session = null;
            if (session is not null) session.Alive = false;
        }
        LastWriteError = null;
        if (session is null) return;
        session.CancelWrites();
        var h = session.Process;
        if (h != IntPtr.Zero)
        {
            try { ConPty.TerminateProcess(h, 1); } catch { /* 已退出 */ }
        }
        session.CloseHandles();
    }

    /// <summary>
    /// 一代 conpty 资源（HPCON + 子进程 + 两端 FileStream）。重启会新建一份；旧一代的
    /// watcher / Dispose 只关自己这份，句柄关闭用 <see cref="CloseHandles"/> 做一次性幂等。
    /// </summary>
    private sealed class Session
    {
        public int Gen;
        public volatile bool Alive;
        public IntPtr Hpc;
        public IntPtr Process;
        public FileStream? Input;
        public FileStream? Output;
        public Stream? InputWriter;
        /// <summary>PowerShell 会话的预执行门禁（其它 shell 为 null）。</summary>
        public TerminalInputGuard? InputGuard;
        public readonly Channel<byte[]> Writes = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(InputQueueChunks)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        public readonly CancellationTokenSource WriteCts = new();
        public long InputDroppedBytes;
        public long InputDroppedChunks;
        private Task _writeLoop = Task.CompletedTask;
        private int _writeLoopStarted;
        private int _closed;

        public void StartWriteLoop(Func<Session, Task> loop)
        {
            if (Interlocked.Exchange(ref _writeLoopStarted, 1) != 0) return;
            _writeLoop = loop(this);
        }

        public void CancelWrites()
        {
            try { WriteCts.Cancel(); } catch { /* 已释放 */ }
            try { Writes.Writer.TryComplete(); } catch { /* 已释放 */ }
        }

        public void CloseHandles()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            CancelWrites();
            try { Input?.Dispose(); } catch { /* 已被退出结算关掉 */ }
            // 先关伪控制台：conhost 随之关掉输出写端，正在等数据的管道读才会返回。
            // 反序（先 Output.Dispose）会在读仍挂起时把调用线程（关页签的 UI 线程）一起卡住。
            var hpc = Hpc;
            Hpc = IntPtr.Zero;
            if (hpc != IntPtr.Zero)
            {
                try { ConPtyApi.Close(hpc); } catch { /* 进程退出时 conhost 已收 */ }
            }
            // 读端仍在泵线程里：释放放到线程池，UI 线程不为一次未完成的管道读等待。
            if (Output is { } output)
            {
                Output = null;
                _ = Task.Run(() =>
                {
                    try { output.Dispose(); } catch { /* 读循环已因句柄关闭退出 */ }
                });
            }
        }
    }
}

/// <summary>ConPTY / 进程启动所需 kernel32 P/Invoke（仅 TerminalHost 使用）。</summary>
internal static class ConPty
{
    public const int HANDLE_FLAG_INHERIT = 0x1;
    public const int STARTF_USESTDHANDLES = 0x00000100;
    public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    public const long PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;

    [StructLayout(LayoutKind.Sequential)]
    public struct COORD
    {
        public short X;
        public short Y;
        public COORD(short x, short y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetHandleInformation(IntPtr hObject, int dwMask, int dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr lpAttribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPrevValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcessW(string? lpApplicationName, string lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetExitCodeProcess(IntPtr hProcess, out int lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);
}
