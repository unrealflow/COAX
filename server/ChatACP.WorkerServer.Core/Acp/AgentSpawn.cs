using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>spawn 入参（client.ts SpawnOptions 同构）。</summary>
public sealed class AgentSpawnRequest
{
    public required string Command { get; init; }
    public required IReadOnlyList<string> Args { get; init; }
    public required string Cwd { get; init; }
    /// <summary>已 sanitize + 叠加 agent env 的最终环境。</summary>
    public required IDictionary<string, string> Env { get; init; }
    /// <summary>raw | bypass（缺省 raw）。</summary>
    public string? SpawnMode { get; init; }
    /// <summary>诊断回调（spawn 决策日志）。</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>spawn 产物：管道 + pid/startTime + JobObject 句柄。</summary>
public sealed class SpawnedAgent : IDisposable
{
    public int Pid { get; }
    /// <summary>进程创建时间（FILETIME：1601-01-01 起 100ns），PID 复用校验用。</summary>
    public long StartTime { get; }
    /// <summary>父进程写端（agent stdin）。</summary>
    public Stream Stdin { get; }
    /// <summary>父进程读端（agent stdout）。</summary>
    public Stream Stdout { get; }
    /// <summary>父进程读端（agent stderr）。</summary>
    public Stream Stderr { get; }
    /// <summary>原生进程句柄（等待/退出码用；Dispose 时关闭）。</summary>
    public IntPtr ProcessHandle { get; }
    /// <summary>JobObject 句柄；Assign 失败时为 0。</summary>
    public IntPtr JobHandle { get; }
    /// <summary>AssignProcessToJobObject 失败（目标已属其它 job）→ kill-on-close 不保证，强杀走 taskkill 兜底。</summary>
    public bool AssignFailed { get; }

    internal SpawnedAgent(int pid, long startTime, Stream stdin, Stream stdout, Stream stderr,
        IntPtr processHandle, IntPtr jobHandle, bool assignFailed)
    {
        Pid = pid; StartTime = startTime; Stdin = stdin; Stdout = stdout; Stderr = stderr;
        ProcessHandle = processHandle; JobHandle = jobHandle; AssignFailed = assignFailed;
    }

    /// <summary>阻塞等退出并返回 exit code（在 Task 上跑）。</summary>
    public Task<int?> WaitForExitAsync(CancellationToken ct = default)
    {
        var handle = ProcessHandle;
        if (handle == IntPtr.Zero) return Task.FromResult<int?>(null);
        return Task.Run(() =>
        {
            AgentSpawnNative.WaitForSingleObject(handle, AgentSpawnNative.INFINITE);
            ct.ThrowIfCancellationRequested();
            return AgentSpawnNative.GetProcessExitCode(handle);
        }, ct);
    }

    /// <summary>
    /// 强杀整树：start-time 校验 → Job terminate + `taskkill /PID n /T /F` 兜底。
    /// PID 复用（start time 不匹配）时不动手。幂等。
    /// </summary>
    public void KillTree(Action<string>? log = null) =>
        AgentSpawn.KillTree(Pid, StartTime, JobHandle, log);

    public void Dispose()
    {
        foreach (var s in new[] { Stdin, Stdout, Stderr }) { try { s.Dispose(); } catch { } }
        if (JobHandle != IntPtr.Zero) AgentSpawnNative.CloseHandle(JobHandle);
        if (ProcessHandle != IntPtr.Zero) AgentSpawnNative.CloseHandle(ProcessHandle);
    }
}

/// <summary>
/// spawn 语义移植（client.ts start + 设计文档 §5.1）：
/// - per-agent spawnMode：raw（默认）/ bypass；
/// - raw：.exe / 绝对路径直 CreateProcess，否则 `cmd.exe /d /s /c`；
/// - bypass：解析 .cmd shim 用 node/bun 直跑 JS entry；
/// - Windows：CreateProcess(CREATE_SUSPENDED) → JobObject(kill-on-close) →
///   AssignProcessToJobObject → ResumeThread（suspend-first 消除孙进程竞态）；
/// - POSIX：managed Process（Kill(entireProcessTree) 兜底，孤儿风险文档化）。
/// </summary>
public static class AgentSpawn
{
    // ───────────────────────────── public API ─────────────────────────────

    public static SpawnedAgent Spawn(AgentSpawnRequest req)
    {
        if (OperatingSystem.IsWindows()) return SpawnWindows(req);
        return SpawnPosix(req);
    }

    /// <summary>(pid, processStartTime) 校验式强杀（供 KillTree / 外部兜底）。</summary>
    public static void KillTree(int pid, long processStartTime, Action<string>? log = null)
    {
        if (OperatingSystem.IsWindows())
        {
            long creation = AgentSpawnNative.QueryCreationTime(pid);
            if (creation == 0) { log?.Invoke($"[spawn] kill: pid {pid} already gone"); return; }
            if (processStartTime != 0 && creation != processStartTime)
            {
                // PID 复用防护：start time 不匹配 → 绝不误杀。
                log?.Invoke($"[spawn] kill: pid {pid} start-time mismatch (pid reused?) — skip");
                return;
            }
            var (_, ok, err) = AgentSpawnNative.RunCommand("taskkill", $"/PID {pid} /T /F", 5000);
            log?.Invoke(ok
                ? $"[spawn] taskkill /PID {pid} /T /F ok"
                : $"[spawn] taskkill /PID {pid} /T /F failed: {err}");
            return;
        }
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[spawn] posix kill {pid} failed: {ex.Message}");
        }
    }

    internal static void KillTree(int pid, long processStartTime, IntPtr jobHandle, Action<string>? log = null)
    {
        if (OperatingSystem.IsWindows())
        {
            long creation = AgentSpawnNative.QueryCreationTime(pid);
            if (creation == 0) { log?.Invoke($"[spawn] kill: pid {pid} already gone"); return; }
            if (processStartTime != 0 && creation != processStartTime)
            {
                log?.Invoke($"[spawn] kill: pid {pid} start-time mismatch (pid reused?) — skip");
                return;
            }
            if (jobHandle != IntPtr.Zero)
            {
                var ok = AgentSpawnNative.TerminateJobObject(jobHandle, 1);
                log?.Invoke(ok
                    ? $"[spawn] job {pid} terminated"
                    : $"[spawn] TerminateJobObject failed for {pid}: {new Win32Exception().Message}");
            }
            var (_, ok2, err2) = AgentSpawnNative.RunCommand("taskkill", $"/PID {pid} /T /F", 5000);
            if (!ok2) log?.Invoke($"[spawn] taskkill /PID {pid} /T /F failed: {err2}");
            return;
        }
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[spawn] posix kill {pid} failed: {ex.Message}");
        }
    }

    /// <summary>(pid, startTime) 是否仍指向同一**运行中**进程。
    /// 不依赖 SYNCHRONIZE（本机策略可能拒绝该权限，err 5）：
    /// creation-time 匹配 + GetExitCodeProcess==STILL_ACTIVE 判活；
    /// 被 terminate 的"僵尸"（句柄未关）exit code 已落定 → 视为已死。</summary>
    public static bool IsProcessAlive(int pid, long processStartTime)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
            catch { return false; }
        }
        var h = AgentSpawnNative.OpenQueryHandle(pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (!AgentSpawnNative.TryGetCreationTime(h, out var creation)) return false;
            if (processStartTime != 0 && creation != processStartTime) return false;
            var exitCode = AgentSpawnNative.GetProcessExitCode(h);
            return exitCode is null || exitCode == (int)AgentSpawnNative.STILL_ACTIVE;
        }
        finally { AgentSpawnNative.CloseHandle(h); }
    }

    // ─────────────────────────── Windows spawn ───────────────────────────

    private static SpawnedAgent SpawnWindows(AgentSpawnRequest req)
    {
        var log = req.Log;
        var env = new Dictionary<string, string>(req.Env, StringComparer.Ordinal);

        // Resolve the shim to an absolute path (client.ts: short names via PATH).
        string? resolvedAbs = null;
        if (!Path.IsPathRooted(req.Command) && !req.Command.Contains('/') && !req.Command.Contains('\\'))
        {
            resolvedAbs = WhichCmd(req.Command, env);
            if (resolvedAbs is not null) log?.Invoke($"[spawn] resolved '{req.Command}' -> {resolvedAbs}");
            else log?.Invoke($"[spawn] could not resolve '{req.Command}' on PATH");
        }

        // bypass — parse .cmd shims, run the JS entry with the matching runtime.
        if (string.Equals(req.SpawnMode, "bypass", StringComparison.OrdinalIgnoreCase) &&
            resolvedAbs is not null && resolvedAbs.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            var shim = ParseNpmCmdShim(resolvedAbs);
            if (shim is { } shimValue)
            {
                if (shimValue.Runtime == "bun")
                {
                    var bunExe = ResolveBunExe(env);
                    if (bunExe is not null)
                    {
                        log?.Invoke($"[spawn] bypassing .cmd shim -> {bunExe} {shimValue.Entry} (bun shim)");
                        var bunArgs = new List<string> { shimValue.Entry };
                        bunArgs.AddRange(req.Args);
                        return StartWin32Process(bunExe, bunArgs, req, env);
                    }
                    log?.Invoke("[spawn] bun shim detected but no bun.exe found; falling back to raw spawn");
                }
                else
                {
                    var node = PickNodeRuntime(env);
                    if (node is not null)
                    {
                        log?.Invoke($"[spawn] bypassing .cmd shim -> {node} {shimValue.Entry}");
                        var nodeArgs = new List<string> { shimValue.Entry };
                        nodeArgs.AddRange(req.Args);
                        return StartWin32Process(node, nodeArgs, req, env);
                    }
                    log?.Invoke("[spawn] no node runtime found for bypass; falling back to raw spawn");
                }
            }
        }

        // raw (default; also the bypass fallback).
        var file = resolvedAbs ?? req.Command;
        var isDirectExe =
            file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            (Path.IsPathRooted(file) &&
             !file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) &&
             !file.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        if (isDirectExe)
        {
            log?.Invoke($"[spawn] spawn.exe {file} {string.Join(' ', req.Args)} (cwd={req.Cwd})");
            return StartWin32Process(file, req.Args, req, env);
        }

        var innerCmdLine = QuoteCmd(file) +
                           (req.Args.Count > 0 ? " " + string.Join(" ", req.Args.Select(QuoteArg)) : "");
        log?.Invoke($"[spawn] cmd.exe /d /s /c {innerCmdLine} (cwd={req.Cwd})");
        return StartWin32ProcessCmd(innerCmdLine, req, env);
    }

    /// <summary>直 CreateProcess（node spawn(file,args) 语义：libuv 引用规则）。</summary>
    private static SpawnedAgent StartWin32Process(
        string file, IReadOnlyList<string> args, AgentSpawnRequest req, IDictionary<string, string> env)
    {
        var commandLine = UvQuote(file);
        foreach (var a in args) commandLine += " " + UvQuote(a);
        return CreateSuspendedProcess(file, commandLine, req, env);
    }

    /// <summary>`cmd.exe /d /s /c <cmdLine>`（node spawn('cmd.exe',[...]) 语义）。</summary>
    private static SpawnedAgent StartWin32ProcessCmd(
        string innerCmdLine, AgentSpawnRequest req, IDictionary<string, string> env)
    {
        var comspec = env.TryGetValue("COMSPEC", out var cs) && !string.IsNullOrWhiteSpace(cs)
            ? cs
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var commandLine = UvQuote(comspec) + " /d /s /c " + UvQuote(innerCmdLine);
        return CreateSuspendedProcess(comspec, commandLine, req, env);
    }

    private static SpawnedAgent CreateSuspendedProcess(
        string applicationName, string commandLine, AgentSpawnRequest req, IDictionary<string, string> envBlock)
    {
        var log = req.Log;
        // 三路匿名管道：stdin（父写）/ stdout、stderr（父读）。父端句柄去继承，
        // 子端句柄 inheritable 并经 STARTF_USESTDHANDLES 传入。
        var stdinServer = new System.IO.Pipes.AnonymousPipeServerStream(
            System.IO.Pipes.PipeDirection.Out, System.IO.HandleInheritability.Inheritable);
        var stdoutServer = new System.IO.Pipes.AnonymousPipeServerStream(
            System.IO.Pipes.PipeDirection.In, System.IO.HandleInheritability.Inheritable);
        var stderrServer = new System.IO.Pipes.AnonymousPipeServerStream(
            System.IO.Pipes.PipeDirection.In, System.IO.HandleInheritability.Inheritable);

        // 父端句柄不可被子进程继承（防止管道 EOF 依赖孙进程存活）。
        AgentSpawnNative.ClearInherit(stdinServer.SafePipeHandle);
        AgentSpawnNative.ClearInherit(stdoutServer.SafePipeHandle);
        AgentSpawnNative.ClearInherit(stderrServer.SafePipeHandle);

        var si = new AgentSpawnNative.STARTUPINFOW
        {
            cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf<AgentSpawnNative.STARTUPINFOW>(),
            dwFlags = AgentSpawnNative.STARTF_USESTDHANDLES | AgentSpawnNative.STARTF_USESHOWWINDOW,
            wShowWindow = 0 /* SW_HIDE */,
            hStdInput = stdinServer.ClientSafePipeHandle!.DangerousGetHandle(),
            hStdOutput = stdoutServer.ClientSafePipeHandle!.DangerousGetHandle(),
            hStdError = stderrServer.ClientSafePipeHandle!.DangerousGetHandle(),
        };
        var envBytes = BuildEnvironmentBlock(envBlock);
        var envPtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(envBytes.Length);
        AgentSpawnNative.PROCESS_INFORMATION pi = default;
        try
        {
            System.Runtime.InteropServices.Marshal.Copy(envBytes, 0, envPtr, envBytes.Length);
            var ok = AgentSpawnNative.CreateProcessW(
                applicationName,
                commandLine,
                IntPtr.Zero, IntPtr.Zero,
                bInheritHandles: true,
                dwCreationFlags: AgentSpawnNative.CREATE_SUSPENDED | AgentSpawnNative.CREATE_NO_WINDOW |
                                 AgentSpawnNative.CREATE_UNICODE_ENVIRONMENT,
                lpEnvironment: envPtr,
                lpCurrentDirectory: string.IsNullOrWhiteSpace(req.Cwd) ? null : req.Cwd,
                ref si, out pi);
            if (!ok)
            {
                var winErr = new Win32Exception();
                stdinServer.Dispose();
                stdoutServer.Dispose();
                stderrServer.Dispose();
                throw new WorkerServerException(ErrorCodes.Internal,
                    $"spawn failed for '{applicationName}': {winErr.Message} (code {winErr.NativeErrorCode})");
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(envPtr);
        }

        try
        {
            var pid = (int)pi.dwProcessId;
            long startTime = AgentSpawnNative.GetProcessCreationTime(pi.hProcess);
            if (startTime == 0) startTime = AgentSpawnNative.GetProcessCreationTimeByPid(pid);

            // JobObject：kill-on-close（server 死则 agent 全灭）。Assign 失败
            // （目标已属其它 job → ACCESS_DENIED）记 warn 并回退 taskkill 兜底。
            IntPtr job = AgentSpawnNative.CreateKillOnCloseJob();
            bool assignFailed = false;
            if (job != IntPtr.Zero)
            {
                if (!AgentSpawnNative.AssignProcessToJobObject(job, pi.hProcess))
                {
                    assignFailed = true;
                    var winErr = new Win32Exception();
                    log?.Invoke($"[spawn] AssignProcessToJobObject failed for pid {pid}: {winErr.Message} " +
                                "(kill-on-close unavailable; taskkill fallback armed)");
                }
            }
            else
            {
                assignFailed = true;
                log?.Invoke("[spawn] CreateJobObject failed; taskkill fallback armed");
            }

            // 子进程已入 job，恢复运行。
            _ = AgentSpawnNative.ResumeThread(pi.hThread);
            AgentSpawnNative.CloseHandle(pi.hThread);
            log?.Invoke($"[spawn] started pid={pid} startTime={startTime} job={(job != IntPtr.Zero ? "yes" : "no")}");

            // 父进程侧的 client 端拷贝关掉（子进程持自己的继承副本）。
            stdinServer.DisposeLocalCopyOfClientHandle();
            stdoutServer.DisposeLocalCopyOfClientHandle();
            stderrServer.DisposeLocalCopyOfClientHandle();

            return new SpawnedAgent(pid, startTime,
                stdinServer, stdoutServer, stderrServer,
                pi.hProcess, job, assignFailed);
        }
        catch
        {
            AgentSpawnNative.TerminateProcess(pi.hProcess, 1);
            AgentSpawnNative.CloseHandle(pi.hThread);
            AgentSpawnNative.CloseHandle(pi.hProcess);
            stdinServer.Dispose();
            stdoutServer.Dispose();
            stderrServer.Dispose();
            throw;
        }
    }

    private static byte[] BuildEnvironmentBlock(IDictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var kv in env.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value ?? "").Append('\0');
        }
        sb.Append('\0');
        return Encoding.Unicode.GetBytes(sb.ToString());
    }

    // ─────────────────────────── POSIX spawn ───────────────────────────

    private static SpawnedAgent SpawnPosix(AgentSpawnRequest req)
    {
        var psi = new ProcessStartInfo
        {
            FileName = req.Command,
            WorkingDirectory = string.IsNullOrWhiteSpace(req.Cwd) ? null : req.Cwd,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in req.Args) psi.ArgumentList.Add(a);
        foreach (var kv in req.Env) psi.Environment[kv.Key] = kv.Value;

        var proc = Process.Start(psi)
            ?? throw new WorkerServerException(ErrorCodes.Internal, $"spawn failed for '{req.Command}'");
        return new SpawnedAgent(proc.Id, proc.StartTime.ToFileTime(),
            proc.StandardInput.BaseStream, proc.StandardOutput.BaseStream, proc.StandardError.BaseStream,
            IntPtr.Zero, IntPtr.Zero, assignFailed: true);
    }

    // ─────────────────────── shim / runtime resolution ───────────────────────

    internal static string QuoteCmd(string p) => Regex.IsMatch(p, @"\s") ? $"\"{p}\"" : p;

    internal static string QuoteArg(string a) =>
        Regex.IsMatch(a, @"[\s""]") ? $"\"{a.Replace("\"", "\\\"")}\"" : a;

    /// <summary>libuv 引用规则（node spawn 非verbatim 参数引用），复刻 child_process 行为。</summary>
    internal static string UvQuote(string arg)
    {
        var needsQuotes = arg.Length == 0 || arg.AsSpan().IndexOfAny(' ', '\t', '"') >= 0;
        if (!needsQuotes) return arg;
        var sb = new StringBuilder(arg.Length + 8);
        sb.Append('"');
        foreach (var ch in arg)
        {
            if (ch == '"') sb.Append('\\');
            sb.Append(ch);
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// PATH 查找（client.ts whichCmd）：.cmd → .bat → .exe → PATHEXT；
    /// 找不到回退 `where`（优先 .cmd/.bat）。
    /// </summary>
    internal static string? WhichCmd(string name, IDictionary<string, string> env)
    {
        var pathEnv =
            env.TryGetValue("PATH", out var p1) ? p1 :
            env.TryGetValue("Path", out var p2) ? p2 :
            env.TryGetValue("path", out var p3) ? p3 : "";
        var pathExt = env.TryGetValue("PATHEXT", out var pe) && pe.Length > 0
            ? pe.Split(';')
            : [".CMD", ".BAT", ".EXE"];
        var ordered = new List<string> { ".CMD", ".BAT", ".EXE" };
        foreach (var ext in pathExt)
        {
            var upper = ext.ToUpperInvariant();
            if (upper is not (".CMD" or ".BAT" or ".EXE") && ext.Length > 0) ordered.Add(ext);
        }
        foreach (var dir in pathEnv.Split(';'))
        {
            if (dir.Length == 0) continue;
            foreach (var ext in ordered)
            {
                var candidate = Path.Combine(dir, name + ext);
                try { if (File.Exists(candidate)) return candidate; }
                catch { /* ignore */ }
            }
        }
        // Fallback: ask the OS via `where`.
        var (exitCode, ok, _) = AgentSpawnNative.RunCommand("where", name, 5000);
        if (ok && exitCode == 0)
        {
            // re-run capturing stdout
            var stdout = AgentSpawnNative.RunCommandCaptureStdout("where", name, 5000);
            if (stdout is not null)
            {
                var lines = stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
                var preferred = lines.FirstOrDefault(l => Regex.IsMatch(l, @"\.(cmd|bat)$", RegexOptions.IgnoreCase));
                if (preferred is not null) return preferred.Trim();
                if (lines.Length > 0) return lines[0].Trim();
            }
        }
        return null;
    }

    /// <summary>
    /// 解析 npm 风格 .cmd shim（client.ts parseNpmCmdShim）：
    /// `"%_prog%"  "%dp0%\node_modules\pkg\entry" %*` → (runtime, entry)。
    /// </summary>
    internal static (string Runtime, string Entry)? ParseNpmCmdShim(string cmdPath)
    {
        string body;
        try { body = File.ReadAllText(cmdPath); }
        catch { return null; }
        var dp0 = (Path.GetDirectoryName(cmdPath) ?? ".") + Path.DirectorySeparatorChar;
        var m = Regex.Match(body, "\"%_prog%\"\\s+\"([^\"]+)\"\\s+%\\*");
        if (!m.Success) return null;
        var entry = Regex.Replace(m.Groups[1].Value, "%dp0%\\\\?", dp0, RegexOptions.IgnoreCase)
                         .Replace('/', Path.DirectorySeparatorChar);
        if (!Path.IsPathRooted(entry)) entry = Path.GetFullPath(Path.Combine(dp0, entry));
        if (!File.Exists(entry)) return null;
        return (DetectShimRuntime(body, entry), entry);
    }

    /// <summary>判定 shim 目标运行时（client.ts detectShimRuntime）：_prog → bun.exe/node.exe → shebang/@bun。</summary>
    internal static string DetectShimRuntime(string body, string? entry)
    {
        var progMatch = Regex.Match(body, "SET\\s+\"_prog=([^\"]+)\"");
        var prog = progMatch.Success
            ? Regex.Replace(Path.GetFileName(progMatch.Groups[1].Value).ToLowerInvariant(), @"\.exe$", "")
            : "";
        if (prog == "node") return "node";
        if (prog is "bun" or "bunx") return "bun";
        if (Regex.IsMatch(body, @"\bbun\.exe\b", RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(body, @"\bnode\.exe\b", RegexOptions.IgnoreCase)) return "bun";
        if (Regex.IsMatch(body, @"\bnode\.exe\b", RegexOptions.IgnoreCase)) return "node";
        if (entry is not null)
        {
            try
            {
                using var sr = new StreamReader(entry, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
                var buf = new char[1024];
                var head = new string(buf, 0, sr.Read(buf, 0, buf.Length));
                if (head.Contains("@bun") || Regex.IsMatch(head.Split('\n')[0] ?? "", @"#!.*\bbun\b")) return "bun";
            }
            catch { /* ignore */ }
        }
        return "node";
    }

    /// <summary>bun.exe 定位（client.ts resolveBunExe）：PATH → %USERPROFILE%\.bun\bin\bun.exe。</summary>
    internal static string? ResolveBunExe(IDictionary<string, string> env)
    {
        var onPath = WhichCmd("bun", env);
        if (onPath is not null && onPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return onPath;
        var home = env.TryGetValue("USERPROFILE", out var up) ? up :
                   env.TryGetValue("HOME", out var h) ? h : null;
        if (home is not null)
        {
            var candidate = Path.Combine(home, ".bun", "bin", "bun.exe");
            try { if (File.Exists(candidate)) return candidate; }
            catch { /* ignore */ }
        }
        return null;
    }

    /// <summary>
    /// node 运行时定位（client.ts pickNodeRuntime）：PATH node → 当前进程同级
    /// node.exe。server 进程是 dotnet（非 Electron），无 ELECTRON_RUN_AS_NODE 兜底；
    /// 找不到返回 null（调用方回退 raw spawn）。
    /// </summary>
    internal static string? PickNodeRuntime(IDictionary<string, string> env)
    {
        var realNode = WhichCmd("node", env);
        if (realNode is not null && Regex.IsMatch(realNode, @"node(\.exe)?$", RegexOptions.IgnoreCase))
            return realNode;
        var self = Environment.ProcessPath;
        if (self is not null)
        {
            var execDir = Path.GetDirectoryName(self);
            if (execDir is not null)
            {
                foreach (var candidate in new[] { Path.Combine(execDir, "node.exe"), Path.Combine(execDir, "node") })
                {
                    try { if (File.Exists(candidate)) return candidate; }
                    catch { /* ignore */ }
                }
            }
        }
        return null;
    }
}

// ───────────────────────────── Win32 interop ─────────────────────────────

internal static class AgentSpawnNative
{
    public const uint CREATE_SUSPENDED = 0x00000004;
    public const uint CREATE_NO_WINDOW = 0x08000000;
    public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    public const uint STARTF_USESTDHANDLES = 0x00000100;
    public const uint STARTF_USESHOWWINDOW = 0x00000001;
    public const uint INFINITE = 0xFFFFFFFF;
    public const uint WAIT_OBJECT_0 = 0x00000000;
    public const uint STILL_ACTIVE = 259;
    // PROCESS_QUERY_LIMITED_INFORMATION —— GetProcessTimes / GetExitCodeProcess 都够用；
    // 不申请 SYNCHRONIZE（部分环境策略对 OpenProcess 拒绝该权限）。
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFOW
    {
        public uint cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessW(
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, int dwMask, int dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob, int jobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, int cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess,
        out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    public static void ClearInherit(Microsoft.Win32.SafeHandles.SafePipeHandle handle)
    {
        const int HANDLE_FLAG_INHERIT = 0x1;
        _ = SetHandleInformation(handle.DangerousGetHandle(), HANDLE_FLAG_INHERIT, 0);
    }

    public static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info,
                System.Runtime.InteropServices.Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }
        return job;
    }

    public static long GetProcessCreationTime(IntPtr hProcess)
    {
        if (!GetProcessTimes(hProcess, out var creation, out _, out _, out _)) return 0;
        return creation;
    }

    public static long QueryCreationTime(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return 0;
        try
        {
            if (!GetProcessTimes(h, out var creation, out _, out _, out _)) return 0;
            return creation;
        }
        finally { CloseHandle(h); }
    }

    public static IntPtr OpenQueryHandle(int pid) =>
        OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);

    public static bool TryGetCreationTime(IntPtr hProcess, out long creation) =>
        GetProcessTimes(hProcess, out creation, out _, out _, out _);

    public static long GetProcessCreationTimeByPid(int pid) => QueryCreationTime(pid);

    public static int? GetProcessExitCode(IntPtr hProcess)
    {
        if (!GetExitCodeProcess(hProcess, out var code)) return null;
        return (int)code;
    }

    /// <summary>静默跑一条命令（taskkill/where），返回 (exitCode, ok, stderr)。</summary>
    public static (int ExitCode, bool Ok, string Error) RunCommand(string file, string arguments, int timeoutMs)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = file,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (proc is null) return (-1, false, "spawn returned null");
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(); } catch { }
                return (-1, false, "timeout");
            }
            _ = proc.StandardOutput.ReadToEnd();
            var err = proc.StandardError.ReadToEnd();
            return (proc.ExitCode, proc.ExitCode == 0, err.Trim());
        }
        catch (Exception ex)
        {
            return (-1, false, ex.Message);
        }
    }

    public static string? RunCommandCaptureStdout(string file, string arguments, int timeoutMs)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = file,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (proc is null) return null;
            if (!proc.WaitForExit(timeoutMs)) { try { proc.Kill(); } catch { } return null; }
            return proc.StandardOutput.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }
}
