using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>
/// terminal/* 反向方法实现（agent.ts → bridge/terminal.ts 的 server 版收敛）：
/// terminal/create | output | wait_for_exit | kill | release。
/// 每个 terminal = 一次命令运行（cmd/pwsh shell 承载），输出进环形缓冲
/// （默认 500 行 / 256KiB，超出截断并置 truncated），exit code 上报。
/// </summary>
public sealed class TerminalManager : IDisposable
{
    public const int DefaultMaxLines = 500;
    public const int DefaultMaxChars = 256 * 1024;

    private sealed class ManagedTerminal
    {
        public required string Id { get; init; }
        public required string Command { get; init; }
        public required string[] Args { get; init; }
        public required string Cwd { get; init; }
        public Process? Process { get; set; }
        public readonly Queue<string> Lines = new();
        public int TotalChars;
        public bool Truncated;
        public bool Exited;
        public int? ExitCode;
        public string? ExitSignal;
        public readonly TaskCompletionSource<(int? Code, string? Signal)> ExitTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>输出泵已排空（EOF 或进程退出后管道关闭）；标记退出前等它，避免读到半截输出。</summary>
        public readonly TaskCompletionSource OutputDrained =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly object Lock = new();
    }

    private readonly int _maxLines;
    private readonly int _maxChars;
    private readonly object _lock = new();
    private readonly Dictionary<string, ManagedTerminal> _terminals = new();
    private long _nextId;
    private bool _disposed;

    public TerminalManager(int maxLines = DefaultMaxLines, int maxChars = DefaultMaxChars)
    {
        _maxLines = maxLines > 0 ? maxLines : DefaultMaxLines;
        _maxChars = maxChars > 0 ? maxChars : DefaultMaxChars;
    }

    /// <summary>terminal/create → {terminalId}。shell 解析：CHATACP_SHELL → pwsh → powershell → cmd。</summary>
    public JsonObject Create(JsonObject parameters)
    {
        var sessionId = parameters["sessionId"]?.GetValue<string>() ?? "";
        var command = parameters["command"]?.GetValue<string>() ?? "";
        if (command.Length == 0)
            throw new WorkerServerException(ErrorCodes.MissingParam, "terminal/create: command is required");
        var args = parameters["args"] as JsonArray ?? [];
        var argList = args.Where(a => a is not null).Select(a => a!.GetValue<string>()).ToList();
        var cwd = parameters["cwd"]?.GetValue<string>() ?? Environment.CurrentDirectory;
        var envNode = parameters["env"] as JsonObject;

        var terminalId = $"chatacp-terminal-{Interlocked.Increment(ref _nextId)}";
        var (shell, shellArgs) = ResolveShell();

        var psi = new ProcessStartInfo
        {
            FileName = shell,
            WorkingDirectory = Directory.Exists(cwd) ? cwd : Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in shellArgs) psi.ArgumentList.Add(a);
        // cmd 走 /d /s /c；pwsh/powershell 走 -NoLogo -NoProfile -Command。
        var commandText = BuildShellCommandText(command, argList, IsCmd(shell));
        if (IsCmd(shell)) { psi.ArgumentList.Add("/d"); psi.ArgumentList.Add("/s"); psi.ArgumentList.Add("/c"); }
        else { psi.ArgumentList.Add("-NoLogo"); psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-Command"); }
        psi.ArgumentList.Add(commandText);
        if (envNode is not null)
        {
            foreach (var kv in envNode)
            {
                if (kv.Key.Length == 0 || kv.Value is null) continue;
                psi.Environment[kv.Key] = kv.Value.GetValue<string>();
            }
        }

        Process? proc;
        try { proc = Process.Start(psi); }
        catch (Exception ex)
        {
            throw new WorkerServerException(ErrorCodes.Internal, $"terminal/create spawn failed: {ex.Message}");
        }
        if (proc is null)
            throw new WorkerServerException(ErrorCodes.Internal, "terminal/create spawn failed");

        var m = new ManagedTerminal
        {
            Id = terminalId,
            Command = command,
            Args = [.. argList],
            Cwd = cwd,
            Process = proc,
        };
        lock (_lock)
        {
            if (_disposed)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new ObjectDisposedException(nameof(TerminalManager));
            }
            _terminals[terminalId] = m;
        }

        _ = Task.Run(() => PumpOutputAsync(m));
        _ = Task.Run(() => PumpExitAsync(m));
        return new JsonObject { ["terminalId"] = terminalId };
    }

    /// <summary>terminal/output → {output, truncated, exited, exitCode}。</summary>
    public JsonObject Output(JsonObject parameters)
    {
        var m = RequireTerminal(parameters);
        lock (m.Lock)
        {
            return new JsonObject
            {
                ["output"] = string.Join("\n", m.Lines),
                ["truncated"] = m.Truncated,
                ["exited"] = m.Exited,
                ["exitCode"] = m.ExitCode is null ? null : JsonValue.Create(m.ExitCode.Value),
            };
        }
    }

    /// <summary>terminal/wait_for_exit → {exitCode, signal}；timeoutMs 到点未退出返回 {exitCode:null, signal:"timeout"}。</summary>
    public async Task<JsonObject> WaitForExitAsync(JsonObject parameters)
    {
        var m = RequireTerminal(parameters);
        var timeoutMs = parameters["timeoutMs"] is JsonValue tv && tv.TryGetValue<int>(out var t) ? t : 0;
        if (!m.Exited && timeoutMs > 0)
        {
            var done = await Task.WhenAny(m.ExitTcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (done != m.ExitTcs.Task)
                return new JsonObject { ["exitCode"] = null, ["signal"] = "timeout" };
        }
        var (code, signal) = await m.ExitTcs.Task.ConfigureAwait(false);
        return new JsonObject
        {
            ["exitCode"] = code is null ? null : JsonValue.Create(code.Value),
            ["signal"] = signal is null ? null : JsonValue.Create(signal),
        };
    }

    /// <summary>terminal/kill → {killed}。</summary>
    public JsonObject Kill(JsonObject parameters)
    {
        ManagedTerminal? m;
        var id = parameters["terminalId"]?.GetValue<string>() ?? "";
        lock (_lock) _terminals.TryGetValue(id, out m);
        if (m is null) return new JsonObject { ["killed"] = false };
        ForceKill(m);
        return new JsonObject { ["killed"] = true };
    }

    /// <summary>terminal/release → null（杀掉未退出的进程并移除句柄；ACP 响应 result=null）。</summary>
    public JsonObject? Release(JsonObject parameters)
    {
        ManagedTerminal? m;
        var id = parameters["terminalId"]?.GetValue<string>() ?? "";
        lock (_lock) _terminals.Remove(id, out m);
        if (m is not null)
        {
            if (!m.Exited) ForceKill(m);
            if (!m.Exited) MarkExited(m, m.ExitCode, "SIGKILL");
        }
        return null;
    }

    public void Dispose()
    {
        List<ManagedTerminal> all;
        lock (_lock)
        {
            _disposed = true;
            all = _terminals.Values.ToList();
            _terminals.Clear();
        }
        foreach (var m in all) ForceKill(m);
    }

    // ───────────────────────────── internals ─────────────────────────────

    private ManagedTerminal RequireTerminal(JsonObject parameters)
    {
        var id = parameters["terminalId"]?.GetValue<string>() ?? "";
        lock (_lock)
        {
            if (_terminals.TryGetValue(id, out var m)) return m;
        }
        throw new WorkerServerException(ErrorCodes.NotFound, $"unknown terminal: {id}");
    }

    private static bool IsCmd(string shell) =>
        shell.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) ||
        shell.Equals("cmd", StringComparison.OrdinalIgnoreCase);

    /// <summary>shell 解析（server 版收敛 VS Code New Terminal）：CHATACP_SHELL → pwsh → powershell → cmd。</summary>
    private static (string Shell, string[] Args) ResolveShell()
    {
        var shell = Environment.GetEnvironmentVariable("CHATACP_SHELL");
        if (!string.IsNullOrWhiteSpace(shell) && File.Exists(shell)) return (shell, []);
        var sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pwsh = Path.Combine(pf, "PowerShell", "7", "pwsh.exe");
        if (File.Exists(pwsh)) return (pwsh, []);
        var powershell = Path.Combine(sysDir, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(powershell)) return (powershell, []);
        var cmd = Path.Combine(sysDir, "cmd.exe");
        return (File.Exists(cmd) ? cmd : "cmd.exe", []);
    }

    /// <summary>
    /// command+args → 单串 shell 命令。必须按 shell 语义逐段转义：裸拼接会让含空格的
    /// 参数错位（git commit -m "hello world" → hello / world 两段），含 `;`/`|`/`&`
    /// 的参数升级为 shell 语法（agent 可经反向调用注入任意命令）。
    /// PowerShell：干净词保持裸词（否则 'git' 在 -Command 里只被回显不执行）；含特殊
    /// 字符的段用单引号字符串字面量（'' 转义内嵌引号），命令段被引号时加 &amp; 调用运算符。
    /// cmd：引号外的 ^ 逐字符转义（ArgumentList 会给整段再包一层引号，内嵌双引号包裹
    /// 方案会被 cmd /s 的去引号规则破坏）；%VAR% 展开为已知局限。
    /// </summary>
    internal static string BuildShellCommandText(string command, IReadOnlyList<string> args, bool isCmd)
    {
        var parts = new List<string>();
        if (isCmd)
        {
            parts.Add(CmdEscape(command));
            parts.AddRange(args.Where(a => a is not null).Select(CmdEscape));
        }
        else
        {
            var cmdSeg = PwshQuote(command);
            if (!ReferenceEquals(cmdSeg, command) && cmdSeg != command) cmdSeg = "& " + cmdSeg;
            parts.Add(cmdSeg);
            parts.AddRange(args.Where(a => a is not null).Select(PwshQuote));
        }
        return string.Join(" ", parts);
    }

    private static string PwshQuote(string s)
    {
        if (s.Length == 0) return "''";
        bool needQuote = s.Any(c => c is ' ' or '\t' or '\n' or '\r' or '"' or '\'' or '`' or '$'
            or ';' or '&' or '|' or '(' or ')' or '{' or '}' or '<' or '>' or ',');
        return needQuote ? "'" + s.Replace("'", "''") + "'" : s;
    }

    private static string CmdEscape(string s)
    {
        if (s.Length == 0) return "\"\"";
        var sb = new System.Text.StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            if (c is ' ' or '\t' or '&' or '|' or '<' or '>' or '(' or ')' or '^' or '"'
                or '!' or ',' or ';' or '=')
                sb.Append('^');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private async Task PumpOutputAsync(ManagedTerminal m)
    {
        try
        {
            var proc = m.Process;
            if (proc is null) return;
            var stdoutTask = PumpStreamAsync(proc.StandardOutput, m);
            var stderrTask = PumpStreamAsync(proc.StandardError, m);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        finally
        {
            m.OutputDrained.TrySetResult();
        }
    }

    private async Task PumpStreamAsync(StreamReader reader, ManagedTerminal m)
    {
        var buf = new char[4096];
        var lineBuf = new StringBuilder();
        while (true)
        {
            int n;
            try { n = await reader.ReadAsync(buf.AsMemory(0, buf.Length)).ConfigureAwait(false); }
            catch { break; }
            if (n <= 0) break;
            var chunk = new string(buf, 0, n);
            lock (m.Lock)
            {
                foreach (var c in chunk)
                {
                    if (c == '\n')
                    {
                        var line = lineBuf.ToString();
                        lineBuf.Clear();
                        if (line.EndsWith("\r")) line = line[..^1];
                        AppendLineLocked(m, line);
                    }
                    else lineBuf.Append(c);
                }
            }
        }
        if (lineBuf.Length > 0)
        {
            var last = lineBuf.ToString();
            lock (m.Lock) AppendLineLocked(m, last);
        }
    }

    private void AppendLineLocked(ManagedTerminal m, string line)
    {
        m.Lines.Enqueue(line);
        m.TotalChars += line.Length + 1;
        while (m.Lines.Count > _maxLines || m.TotalChars > _maxChars)
        {
            if (m.Lines.Count == 0) break;
            var dropped = m.Lines.Dequeue();
            m.TotalChars -= dropped.Length + 1;
            m.Truncated = true;
        }
    }

    private async Task PumpExitAsync(ManagedTerminal m)
    {
        var proc = m.Process;
        if (proc is null) return;
        int? code = null;
        try
        {
            proc.WaitForExit();
            code = proc.HasExited ? proc.ExitCode : null;
        }
        catch { /* killed / disposed */ }
        // 进程退出不等于输出已读完：管道里剩余的字节要等泵线程 EOF。
        // 先等排空再标记退出，terminal/output 才不会读到空结果；孙进程仍占着管道时最多等 2 s。
        try { await m.OutputDrained.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { /* 保持退出及时 */ }
        MarkExited(m, code, null);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void ForceKill(ManagedTerminal m)
    {
        var proc = m.Process;
        if (proc is null) return;
        try
        {
            if (OperatingSystem.IsWindows() && proc.Id > 0)
                AgentSpawnNative.RunCommand("taskkill", $"/PID {proc.Id} /T /F", 3000);
            else if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { /* already gone */ }
    }

    private void MarkExited(ManagedTerminal m, int? code, string? signal)
    {
        lock (m.Lock)
        {
            if (m.Exited) return;
            m.Exited = true;
            m.ExitCode = code;
            m.ExitSignal = signal;
        }
        m.ExitTcs.TrySetResult((code, signal));
    }

    // 供测试/诊断观察。
    internal int ActiveCount { get { lock (_lock) return _terminals.Count; } }
}
