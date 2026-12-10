using System.Runtime.InteropServices;
using System.Text;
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

    /// <summary>最近一次输入写入的失败原因（诊断用，null=成功）。</summary>
    public string? LastWriteError { get; private set; }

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
        get { lock (_gate) return _session is { Alive: true } s ? s.Input : null; }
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

        // ―― 1) 管道（可继承，父端稍后清位）――
        var sa = new ConPty.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<ConPty.SECURITY_ATTRIBUTES>(), bInheritHandle = true };
        if (!ConPty.CreatePipe(out var inRead, out var inWrite, ref sa, 0))
            throw CreateFail("CreatePipe(in)");
        if (!ConPty.CreatePipe(out var outRead, out var outWrite, ref sa, 0))
        {
            ConPty.CloseHandle(inRead); ConPty.CloseHandle(inWrite);
            throw CreateFail("CreatePipe(out)");
        }
        // 父端自用的两把端点清继承位（conhost 只拿对端）。
        ConPty.SetHandleInformation(inRead, ConPty.HANDLE_FLAG_INHERIT, 0);
        ConPty.SetHandleInformation(outWrite, ConPty.HANDLE_FLAG_INHERIT, 0);

        // ―― 2) 伪控制台 ――
        var hpc = IntPtr.Zero;
        var ok = ConPtyApi.Create(size, inRead, outWrite, 0, out hpc) == 0;
        // conhost 已占用对端，父端立刻关掉（避免句柄泄漏）。
        ConPty.CloseHandle(inRead);
        ConPty.CloseHandle(outWrite);
        if (!ok)
        {
            ConPty.CloseHandle(inWrite); ConPty.CloseHandle(outRead);
            throw CreateFail("CreatePseudoConsole");
        }
        var hProcess = IntPtr.Zero;
        Trace($"pipes in(r/w)={inRead}/{inWrite} out(r/w)={outRead}/{outWrite} hpc=0x{hpc.ToInt64():X}");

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
                ChildPid = pi.dwProcessId;
                ConPty.CloseHandle(pi.hThread); // 主线程句柄立即可关
                Trace($"spawned pid={pi.dwProcessId} hProcess=0x{pi.hProcess.ToInt64():X}");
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

        // ―― 5) 父端 IO：输入写端 / 输出读端包成 FileStream（SafeFileHandle 持有并负责关闭）――
        var session = new Session
        {
            Gen = Interlocked.Increment(ref _generation),
            Hpc = hpc,
            Process = hProcess,
            Input = new FileStream(new SafeFileHandle(inWrite, ownsHandle: true), FileAccess.Write, bufferSize: 4096, isAsync: false),
            Output = new FileStream(new SafeFileHandle(outRead, ownsHandle: true), FileAccess.Read, bufferSize: 8192, isAsync: false),
        };
        lock (_gate)
        {
            _session = session;
            session.Alive = true;
        }
        if (NativeWindowMode && _windowHandle != IntPtr.Zero)
        {
            var hr = ConPtyApi.Reparent(hpc, _windowHandle);
            lock (typeof(TerminalHost)) _enhReparent = hr;
        }

        ShellName = Path.GetFileNameWithoutExtension(shellPath);
        // 控件模式不启泵：读循环属于终端控件，两处同时读会把字节流拆散。
        if (pumpOutput) _ = PumpOutputAsync(session, rawSink);
        _ = WatchExitAsync(session);
        Trace($"pump+watch started gen={session.Gen} pump={pumpOutput}");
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

    /// <summary>写终端输入。进程未启动时忽略。文本按原样写入（回车由调用方带上 "\r"）。</summary>
    public Task SendAsync(string text)
    {
        lock (_gate)
        {
            var input = _session?.Input;
            if (input is null) return Task.CompletedTask;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
                LastWriteError = null;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                LastWriteError = ex.GetType().Name + ": " + ex.Message;
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>调整伪控制台网格（后续输出按新尺寸回绘）。</summary>
    public void Resize(int columns, int rows)
    {
        if (columns <= 0 || rows <= 0 || columns > 500 || rows > 300) return;
        Columns = columns;
        RowsCount = rows;
        lock (_gate)
        {
            if (_session is { Hpc: var hpc } && hpc != IntPtr.Zero)
            {
                var size = new ConPty.COORD((short)columns, (short)rows);
                var hr = ConPtyApi.Resize(hpc, size);
                LastResizeHr = hr;
                Trace($"resize gen={_session?.Gen} {columns}x{rows} hr=0x{hr:X8}");
            }
        }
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
        var h = session?.Process ?? IntPtr.Zero;
        if (h != IntPtr.Zero)
        {
            try { ConPty.TerminateProcess(h, 1); } catch { /* 已退出 */ }
        }
    }

    private static string ResolveShell()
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
        if (session is null) return;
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
        public bool Alive;
        public IntPtr Hpc;
        public IntPtr Process;
        public FileStream? Input;
        public FileStream? Output;
        private int _closed;

        public void CloseHandles()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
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
