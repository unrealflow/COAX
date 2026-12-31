using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp.Remote;

namespace Coax.Acp;

/// <summary>
/// ACP 反向终端桥（meta <c>terminal/create|output|wait_for_exit|kill|release</c>）。
/// 实测 Grok 的终端调用都是命令式（执行命令、取输出、取退出码），不需要 ConPTY。
/// 输出保留头部直到上限（超限后只置 truncated 并继续排空），退出码在进程结束后固定，
/// <c>release</c> 之后保留最后一帧快照（TTL 内迟到轮询仍拿到结果，F-TRM-2）。
/// </summary>
public sealed class GrokTerminalBridge : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ITerminal> _terminals = new(StringComparer.Ordinal);
    /// <summary>
    /// release 之后的收敛快照（ChatACP <c>F-TRM-2</c>）：agent 迟到的 output / wait_for_exit
    /// 拿到最后一帧而不是「unknown terminal」。按 TTL 与条数上限回收。
    /// </summary>
    private readonly ConcurrentDictionary<string, ReleasedTerminal> _released = new(StringComparer.Ordinal);
    private int _nextId;
    private Timer? _sweep;

    public string Cwd { get; init; } = Directory.GetCurrentDirectory();

    /// <summary>显式 shell 策略：默认关闭，终端的 <c>shell=true</c> 一律拒绝（按 argv 直接执行命令）。</summary>
    public bool AllowShell { get; init; }

    /// <summary>
    /// 会话显式允许的 env 扩展键（白名单之外）；null / 空时只允许
    /// <see cref="GrokTerminalPolicy.AllowedEnvKeys"/> 里的显示与本地化键。
    /// </summary>
    public IReadOnlySet<string>? ExtraAllowedEnvKeys { get; init; }

    public int DefaultOutputLimitBytes { get; init; } = 1_000_000;

    /// <summary>
    /// 同时存活的终端上限（对齐 ChatACP 终端池的全局档位 6）：超过时拒绝新建并说明原因，
    /// 比无限累积进程句柄与输出缓冲更可控。
    /// </summary>
    public int MaxLiveTerminals { get; init; } = 6;

    /// <summary>
    /// 单次 <c>terminal/wait_for_exit</c> 在客户端的硬上限：Agent 传 0（等到退出）、缺省或超大值时
    /// 也只等这么久，到点返回“未退出”把控制权交回 Agent。只限制回包时长，不杀进程。
    /// </summary>
    public int MaxWaitMs { get; init; } = 10 * 60 * 1000;

    /// <summary>已退出但未 release 的终端在该时长后被清扫释放（ChatACP idle TTL 30 min）。</summary>
    public int IdleTerminalTtlMs { get; init; } = 30 * 60 * 1000;

    /// <summary>清扫间隔（ChatACP 5 min sweep）。</summary>
    public int SweepIntervalMs { get; init; } = 5 * 60 * 1000;

    /// <summary>release 快照保留时长：覆盖 agent 的迟到轮询即可。</summary>
    public int ReleasedTtlMs { get; init; } = 5 * 60 * 1000;

    /// <summary>release 快照条数上限（先丢最早的）。</summary>
    public int MaxReleasedTerminals { get; init; } = 64;

    public Action<string>? Log { get; init; }

    /// <summary>窗口级终端注册表（可选；null 时行为与改造前一致）。</summary>
    public IAgentTerminalSink? Sink { get; init; }

    public string? WorkspaceId { get; init; }

    public string? WorkspaceName { get; init; }

    /// <summary>会话 id（<c>session/new</c> 之后才可知，由 <see cref="GrokSession"/> 回填）。</summary>
    public string? SessionId { get; set; }

    public async Task<JsonObject> HandleAsync(string method, JsonObject p, CancellationToken ct)
    {
        switch (method)
        {
            case GrokProtocol.TerminalCreate:
                return Create(p);

            case GrokProtocol.TerminalOutput:
            {
                var id = Json.StrOf(p, "terminalId") ?? throw new AcpException("terminal/output: missing terminalId");
                if (_terminals.TryGetValue(id, out var live)) return Output(live);
                if (TryReleased(id, out var released))
                    return (JsonObject)released.Output.DeepClone();
                throw new AcpException($"unknown terminal: {id}");
            }

            case GrokProtocol.TerminalWaitForExit:
            {
                var timeout = Json.IntOf(p, "timeoutMs") ?? 60_000;
                var id = Json.StrOf(p, "terminalId")
                         ?? throw new AcpException("terminal/wait_for_exit: missing terminalId");
                if (_terminals.TryGetValue(id, out var term))
                {
                    await term.WaitAsync(timeout, ct).ConfigureAwait(false);
                    return term.ExitStatusJson();
                }
                if (TryReleased(id, out var released))
                    return released.ExitStatus is null
                        ? new JsonObject()
                        : (JsonObject)released.ExitStatus.DeepClone();
                throw new AcpException($"unknown terminal: {id}");
            }

            case GrokProtocol.TerminalKill:
            {
                var id = Json.StrOf(p, "terminalId") ?? throw new AcpException("terminal/kill: missing terminalId");
                if (!_terminals.TryGetValue(id, out var term))
                {
                    // 已 release 的终端进程早已结束：kill 是幂等 no-op，不报错。
                    if (TryReleased(id, out _)) return new JsonObject { ["killed"] = false };
                    throw new AcpException($"unknown terminal: {id}");
                }
                var killed = term.Kill();
                return new JsonObject { ["killed"] = killed };
            }

            case GrokProtocol.TerminalRelease:
            {
                var id = Json.StrOf(p, "terminalId") ?? throw new AcpException("terminal/release: missing terminalId");
                if (!_terminals.TryRemove(id, out var term))
                {
                    // 重复 release：幂等。
                    if (TryReleased(id, out _)) return new JsonObject();
                    throw new AcpException($"unknown terminal: {id}");
                }
                RememberReleased(term);
                return new JsonObject();
            }

            default:
                throw new AcpException($"unknown terminal method: {method}", rpcCode: -32601);
        }
    }

    private JsonObject Create(JsonObject p)
    {
        var command = Json.StrOf(p, "command") ?? throw new AcpException("terminal/create: missing command");
        var args = new List<string>();
        if (Json.Arr(p["args"]) is { } arr)
        {
            foreach (var item in arr)
            {
                var s = Json.Str(item);
                if (s is not null) args.Add(s);
            }
        }

        var requestedCwd = Json.StrOf(p, "cwd");
        if (!GrokTerminalPolicy.TryResolveCwd(Cwd, requestedCwd, out var cwd, out var cwdError))
            throw new AcpException("terminal/create 拒绝：" + cwdError);
        var limit = Json.IntOf(p, "outputByteLimit") ?? DefaultOutputLimitBytes;
        if (!GrokTerminalPolicy.TryResolveUseShell(Json.BoolOf(p, "shell"), AllowShell, out var useShell,
                out var shellError))
            throw new AcpException("terminal/create 拒绝：" + shellError);

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Json.Obj(p["env"]) is { } envObj)
        {
            foreach (var kv in envObj)
            {
                if (!GrokTerminalPolicy.IsAllowedEnvKey(kv.Key, ExtraAllowedEnvKeys))
                    throw new AcpException("terminal/create 拒绝：不允许覆盖环境变量 " + kv.Key, "ENV_NOT_ALLOWED");
                var v = Json.Str(kv.Value);
                if (v is not null) env[kv.Key] = v;
            }
        }

        var id = "term-" + Interlocked.Increment(ref _nextId);
        // 资源闸门：先按上限拒绝，避免无限累积进程与缓冲（ChatACP 终端池的全局上限）。
        if (_terminals.Count >= Math.Max(1, MaxLiveTerminals))
        {
            // 有已退出但未释放的，先给它们一次回收机会，再判上限。
            TrimIdle();
            if (_terminals.Count >= Math.Max(1, MaxLiveTerminals))
            {
                Log?.Invoke($"[terminal] create 拒绝：存活终端已达上限 {MaxLiveTerminals}");
                throw new AcpException(
                    $"terminal/create 拒绝：同时存活的终端已达上限 {MaxLiveTerminals}（等待已有命令结束或 release）");
            }
        }
        EnsureSweep();
        ITerminal term = SshRemote.Current is { IsConnected: true } remote
            ? new RemoteTerminal(id, command, args, cwd, env, useShell, limit, Log, MaxWaitMs, remote)
            : new Terminal(id, command, args, cwd, env, useShell, limit, Log, MaxWaitMs);
        _terminals[id] = term;
        // 注册表先于进程启动拿到条目：首块输出不会漏进 UI；启动失败要收尾成 Failed，
        // 否则条带里会留下永久「运行中」。
        var handle = Sink?.Begin(new AgentTerminalStartInfo
        {
            Origin = "terminal_create",
            Command = BuildDisplayCommand(command, args),
            Cwd = cwd,
            AcpTerminalId = id,
            SessionId = SessionId,
            WorkspaceId = WorkspaceId,
            WorkspaceName = WorkspaceName,
            // terminal/create 的参数里可能带使用描述：与 execute 标签同一条取值键序。
            Description = ToolDescription.Of(p),
        });
        if (handle is not null)
        {
            term.AttachHandle(handle);
            // Kill() 的返回值现在直达注册表：杀不动时用户看到「停止失败」而不是「已中止」。
            handle.SetStop(() => term.Kill());
        }
        try
        {
            term.Start();
        }
        catch (Exception ex)
        {
            _terminals.TryRemove(id, out _);
            term.Dispose();
            handle?.Complete(null, AgentTerminalOutcome.Failed);
            Log?.Invoke($"[terminal] create {id} failed: {ex.Message}");
            throw new AcpException("terminal/create 启动失败：" + ex.Message);
        }
        Log?.Invoke($"[terminal] create {id}: {command} {string.Join(' ', args)} (cwd={cwd})");
        return new JsonObject { ["terminalId"] = id };
    }

    private static string BuildDisplayCommand(string command, IReadOnlyList<string> args) =>
        args.Count == 0 ? command : command + " " + string.Join(' ', args);

    private JsonObject Output(ITerminal term)
    {
        var (text, truncated, exited) = term.Snapshot();
        var o = new JsonObject
        {
            ["output"] = text,
            ["truncated"] = truncated,
            ["exited"] = exited,
        };
        if (exited) o["exitStatus"] = term.ExitStatusJson();
        return o;
    }

    /// <summary>release 后保留最后一帧（输出 / 退出码），迟到轮询仍能收敛（F-TRM-2）。</summary>
    private void RememberReleased(ITerminal term)
    {
        try
        {
            var (text, truncated, exited) = term.Snapshot();
            var output = new JsonObject
            {
                ["output"] = text,
                ["truncated"] = truncated,
                ["exited"] = exited,
            };
            JsonObject? status = null;
            if (exited)
            {
                status = term.ExitStatusJson();
                output["exitStatus"] = status.DeepClone();
            }
            _released[term.Id] = new ReleasedTerminal(output, status, Environment.TickCount64);
            TrimReleased();
        }
        catch (Exception ex)
        {
            Log?.Invoke("[terminal] release 快照失败：" + ex.Message);
        }
        finally
        {
            term.Dispose();
        }
    }

    private bool TryReleased(string id, out ReleasedTerminal released)
    {
        if (_released.TryGetValue(id, out released!) &&
            Environment.TickCount64 - released.At <= ReleasedTtlMs)
            return true;
        _released.TryRemove(id, out _);
        released = null!;
        return false;
    }

    private void TrimReleased()
    {
        var now = Environment.TickCount64;
        foreach (var pair in _released)
        {
            if (now - pair.Value.At > ReleasedTtlMs) _released.TryRemove(pair.Key, out _);
        }
        while (_released.Count > Math.Max(1, MaxReleasedTerminals))
        {
            var oldest = _released.OrderBy(p => p.Value.At).FirstOrDefault();
            if (oldest.Key is null) break;
            _released.TryRemove(oldest.Key, out _);
        }
    }

    private sealed record ReleasedTerminal(JsonObject Output, JsonObject? ExitStatus, long At);

    /// <summary>
    /// 回收已退出且超过 TTL 的终端（ChatACP 的 idle sweep）：agent 忘记 release 时
    /// 进程句柄与输出缓冲不会一直留到会话关闭。返回回收条数，供日志 / 取证断言。
    /// </summary>
    public int TrimIdle(bool forceExited = false)
    {
        var removed = 0;
        var now = Environment.TickCount64;
        foreach (var pair in _terminals)
        {
            var term = pair.Value;
            if (!term.HasExited) continue;
            var idleMs = now - term.FinishedAtTick;
            if (!forceExited && idleMs < IdleTerminalTtlMs) continue;
            if (!_terminals.TryRemove(pair.Key, out var gone)) continue;
            gone.Dispose();
            removed++;
        }
        if (removed > 0) Log?.Invoke($"[terminal] 已回收 {removed} 个闲置终端");
        TrimReleased();
        return removed;
    }

    private void EnsureSweep()
    {
        if (_sweep is not null) return;
        var period = Math.Max(5_000, SweepIntervalMs);
        _sweep = new Timer(_ =>
        {
            try { TrimIdle(); }
            catch (Exception ex) { Log?.Invoke("[terminal] 清扫失败：" + ex.Message); }
        }, null, period, period);
    }

    public async ValueTask DisposeAsync()
    {
        try { _sweep?.Dispose(); } catch (Exception) { /* 已释放 */ }
        _sweep = null;
        foreach (var term in _terminals.Values)
        {
            term.Dispose();
        }
        _terminals.Clear();
        _released.Clear();
        await Task.CompletedTask;
    }

    private interface ITerminal : IDisposable
    {
        string Id { get; }
        long FinishedAtTick { get; }
        bool HasExited { get; }
        void AttachHandle(IAgentTerminalHandle handle);
        void Start();
        (string Text, bool Truncated, bool Exited) Snapshot();
        JsonObject ExitStatusJson();
        Task WaitAsync(int timeoutMs, CancellationToken ct);
        bool Kill();
    }

    private sealed class Terminal : ITerminal
    {
        private readonly Process _process;
        private readonly StringBuilder _buffer = new();
        private readonly object _gate = new();
        private readonly int _limit;
        private readonly int _maxWaitMs;
        private readonly TaskCompletionSource<int?> _exited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<string>? _log;
        private bool _truncated;
        private volatile bool _killed;
        private int? _exitCode;
        private int _settled;
        private ProcessJob? _job;
        private bool _disposed;
        private IAgentTerminalHandle? _handle;

        public Terminal(string id, string command, IReadOnlyList<string> args, string cwd,
            Dictionary<string, string> env, bool useShell, int limit, Action<string>? log, int maxWaitMs)
        {
            Id = id;
            _limit = Math.Max(1024, limit);
            _maxWaitMs = Math.Max(1000, maxWaitMs);
            _log = log;

            var psi = new ProcessStartInfo
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            if (useShell)
            {
                var line = BuildCommandLine(command, args);
                if (OperatingSystem.IsWindows())
                {
                    // Grok CLI sends the full shell command line in `command` (no args) and expects
                    // PowerShell on Windows. Use pwsh → Windows PowerShell → cmd fallback.
                    var (shellPath, isPowerShell) = ResolveWindowsShell();
                    if (isPowerShell)
                    {
                        psi.FileName = shellPath;
                        psi.ArgumentList.Add("-NoProfile");
                        psi.ArgumentList.Add("-NonInteractive");
                        psi.ArgumentList.Add("-Command");
                        psi.ArgumentList.Add(line +
                            "\r\nif (-not $?) { if ($LASTEXITCODE) { exit $LASTEXITCODE } else { exit 1 } }");
                    }
                    else
                    {
                        psi.FileName = shellPath;
                        psi.Arguments = "/d /s /c " + line;
                    }
                }
                else
                {
                    psi.FileName = "/bin/sh";
                    psi.Arguments = "-c " + line;
                }
            }
            else
            {
                psi.FileName = command;
                psi.Arguments = BuildCommandLine("", args).Trim();
            }

            foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        }

        public string Id { get; }

        /// <summary>进程退出时的 <see cref="Environment.TickCount64"/>（未退出为 0）；TTL 清扫用。</summary>
        public long FinishedAtTick { get; private set; }

        public bool HasExited => _exited.Task.IsCompleted;

        /// <summary>接上窗口级注册表句柄（必须在 <see cref="Start"/> 之前调用）。</summary>
        public void AttachHandle(IAgentTerminalHandle handle) => _handle = handle;

        private static (string Path, bool IsPowerShell) ResolveWindowsShell()
        {
            var programFiles = Environment.GetEnvironmentVariable("ProgramFiles")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            foreach (var candidate in new[]
                     {
                         Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe"),
                         Path.Combine(programFiles, "PowerShell", "7-preview", "pwsh.exe"),
                         string.IsNullOrEmpty(programFilesX86)
                             ? ""
                             : Path.Combine(programFilesX86, "PowerShell", "7", "pwsh.exe"),
                         FindOnPath("pwsh.exe") ?? "",
                     })
            {
                if (candidate.Length > 0 && File.Exists(candidate)) return (candidate, true);
            }
            var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
            var windowsPowerShell = Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(windowsPowerShell)) return (windowsPowerShell, true);
            return (Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe", false);
        }

        private static string? FindOnPath(string exe)
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(path)) return null;
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), exe);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (Exception)
                {
                    // 忽略非法 PATH 项
                }
            }
            return null;
        }

        private static string BuildCommandLine(string command, IReadOnlyList<string> args)
        {
            var sb = new StringBuilder();
            if (command.Length > 0) sb.Append(command);
            foreach (var a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(Quote(a));
            }
            return sb.ToString();

            static string Quote(string s) =>
                s.Length > 0 && !s.Any(char.IsWhiteSpace) && !s.Contains('"') ? s : "\"" + s.Replace("\"", "\\\"") + "\"";
        }

        /// <summary>退出后等尾部输出的上限：管道被孙进程继承时 EOF 永不到来，不能无限等。</summary>
        private const int OutputDrainMs = 2000;

        public void Start()
        {
            _process.OutputDataReceived += (_, e) => Append(e.Data);
            _process.ErrorDataReceived += (_, e) => Append(e.Data);
            _process.Exited += (_, _) => Settle();
            _process.Start();
            // 命令进程与它此后派生的子孙绑进一个作业：Stop 时连脱离父链的 daemon 一起终止。
            // 不设 kill-on-close：关句柄只解除分组，命令正常退出后仍活着的 daemon 留给后续命令复用。
            _job = ProcessJob.TryCreate();
            _job?.Assign(_process);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        /// <summary>
        /// 落终态：进程已退出时调用一次。无参 <c>WaitForExit()</c> 会等 stdout/stderr 管道 EOF；
        /// 孙进程继承句柄后 EOF 可能永不到来，收尾（以及 Agent 的 wait_for_exit）就会永久挂住，
        /// 所以只等有限时间，尾行按已到达部分收。
        /// </summary>
        private void Settle()
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0) return;
            try { _exitCode = _process.ExitCode; } catch (Exception) { _exitCode = null; }
            try { _process.WaitForExit(OutputDrainMs); } catch (Exception) { /* 已被 Dispose / 句柄已关 */ }
            // 先落终态、再放 wait_for_exit：调用方拿到退出码时注册表已经收完全部输出，
            // 紧接着读 OutputTail 不会漏掉最后一批合批中的尾行。
            _handle?.Complete(_exitCode,
                _killed ? AgentTerminalOutcome.Killed : AgentTerminalOutcome.Exited);
            FinishedAtTick = Environment.TickCount64;
            _exited.TrySetResult(_exitCode);
        }

        /// <summary>根进程已退出但收尾还没落地时补结算：等待方 / 停止方不必依赖 Exited 回调线程。</summary>
        private void SettleIfExited()
        {
            if (Volatile.Read(ref _settled) != 0) return;
            bool exited;
            try { exited = _process.HasExited; } catch (Exception) { exited = false; }
            if (exited) Settle();
        }

        private void Append(string? line)
        {
            if (line is null) return;
            // 注册表条目保原文按行累积（UI 侧另做 64 KB 保尾与 ANSI 清洗）。
            _handle?.Append(line + "\n");
            lock (_gate)
            {
                if (_buffer.Length >= _limit)
                {
                    _truncated = true;
                    return;
                }
                _buffer.Append(line).Append('\n');
                if (_buffer.Length > _limit)
                {
                    _buffer.Length = _limit;
                    _truncated = true;
                }
            }
        }

        public (string Text, bool Truncated, bool Exited) Snapshot()
        {
            lock (_gate)
            {
                var exited = _exited.Task.IsCompleted;
                return (_buffer.ToString(), _truncated, exited);
            }
        }

        // 未退出时 exitCode 为 null（wait_for_exit 超时的语义），不谎报 0。
        // killed 只在确实由 `terminal/kill`（含用户停止）终止时为 true：agent 据此区分
        // 「命令自己失败」和「被中止」，缺这个字段 UI 标了已中止 agent 也不知道。
        public JsonObject ExitStatusJson()
        {
            var o = new JsonObject
            {
                ["exitCode"] = _exitCode,
                ["signal"] = null,
            };
            if (_killed && _exited.Task.IsCompleted) o["killed"] = true;
            return o;
        }

        public async Task WaitAsync(int timeoutMs, CancellationToken ct)
        {
            // 到点必须回包：Agent 传 0（等到退出）或超大值时也按 MaxWaitMs 截断，
            // 控制权留在 Agent 手里，命令继续跑（转后台，不杀）。
            var budget = timeoutMs <= 0 ? _maxWaitMs : Math.Min(timeoutMs, _maxWaitMs);
            var wait = _exited.Task;
            var finished = await Task.WhenAny(wait, Task.Delay(budget, ct)).ConfigureAwait(false);
            if (finished == wait) return;
            // 超时不抛错：agent 侧按 exitStatus 缺失判定仍在运行。
            ct.ThrowIfCancellationRequested();
            // 到点时进程其实已经退出（只是 Exited 回调被管道占着还没结算）：当场补结算，
            // 本次就回退出码，而不是让 Agent 再多等一轮。
            SettleIfExited();
        }

        public bool Kill()
        {
            if (_disposed) return false;
            return KillCore();
        }

        /// <summary>真正执行停止：Dispose 先置 <c>_disposed</c> 再调这里，所以不能复用带守卫的入口。</summary>
        private bool KillCore()
        {
            if (_exited.Task.IsCompleted) return false;
            // 先声明「这条是我杀的」再下发 kill：进程可能在 Kill 返回前就触发 Exited，
            // 那时 Exited 读到的 _killed 必须已经是 true，否则注册表会标成正常退出。
            _killed = true;
            // 作业按进程创建继承：daemon 脱离父链后树杀找不到，靠作业一并带走。
            var jobKilled = _job?.Terminate() ?? false;
            try
            {
                _process.Kill(entireProcessTree: true);
                return true;
            }
            catch (InvalidOperationException)
            {
                // 根进程已退出：树杀不可能，作业对象已经尽力带走遗留子孙。
                if (jobKilled) { SettleIfExited(); return true; }
                _killed = false;
                return false;
            }
            catch (Exception ex)
            {
                if (jobKilled) { SettleIfExited(); return true; }
                _killed = false;
                _log?.Invoke($"[terminal] kill {Id} failed: {ex.Message}");
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                // 这里必须走 KillCore：入口的 _disposed 守卫会拦住释放时的最后一次终止。
                if (!_exited.Task.IsCompleted) KillCore();
            }
            catch { /* 已退出 */ }
            // 作业没有 kill-on-close：关句柄只解除分组，正常退出后仍活着的 daemon 不会被带走。
            try { _job?.Dispose(); } catch (Exception) { /* 已释放 */ }
            _job = null;
            try { _process.Dispose(); } catch { /* 已释放 */ }
        }
    }

    /// <summary>
    /// SSH 远端终端：命令由远端主机拉起，输出按轮询拉回本地，其余语义（输出上限 / 截断 / 退出码 /
    /// 作业树终止 / 注册表句柄）与本地 <see cref="Terminal"/> 保持一致。
    /// </summary>
    private sealed class RemoteTerminal : ITerminal
    {
        private readonly SshRemote _remote;
        private readonly string _exe;
        private readonly IReadOnlyList<string> _args;
        private string _remoteId = "";
        private readonly Dictionary<string, string> _env;
        private readonly string _cwd;
        private readonly StringBuilder _buffer = new();
        private readonly object _gate = new();
        private readonly int _limit;
        private readonly int _maxWaitMs;
        private readonly TaskCompletionSource<int?> _exited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<string>? _log;
        private readonly CancellationTokenSource _pollCancel = new();
        private bool _truncated;
        private volatile bool _killed;
        private int? _exitCode;
        private int _settled;
        private bool _disposed;
        private int _offset;
        private IAgentTerminalHandle? _handle;

        public RemoteTerminal(string id, string command, IReadOnlyList<string> args, string cwd,
            Dictionary<string, string> env, bool useShell, int limit, Action<string>? log, int maxWaitMs,
            SshRemote remote)
        {
            Id = id;
            _remote = remote;
            _limit = Math.Max(1024, limit);
            _maxWaitMs = Math.Max(1000, maxWaitMs);
            _log = log;
            _env = env;
            _cwd = cwd;
            if (useShell)
            {
                var line = BuildCommandLine(command, args);
                var shell = remote.Profile.ShellExe;
                if (shell.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase))
                {
                    _exe = shell;
                    _args = ["/d", "/s", "/c", line];
                }
                else
                {
                    _exe = shell;
                    _args = ["-NoProfile", "-NonInteractive", "-Command",
                        line + "\r\nif (-not $?) { if ($LASTEXITCODE) { exit $LASTEXITCODE } else { exit 1 } }"];
                }
            }
            else
            {
                _exe = command;
                _args = args;
            }
        }

        public string Id { get; }

        public long FinishedAtTick { get; private set; }

        public bool HasExited => _exited.Task.IsCompleted;

        public void AttachHandle(IAgentTerminalHandle handle) => _handle = handle;

        public void Start()
        {
            _remoteId = _remote.TermStart(_exe, _args, _cwd, _env);
            _ = Task.Run(PollLoop);
        }

        private static string BuildCommandLine(string command, IReadOnlyList<string> args)
        {
            var sb = new StringBuilder();
            if (command.Length > 0) sb.Append(command);
            foreach (var a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(Quote(a));
            }
            return sb.ToString();

            static string Quote(string s) =>
                s.Length > 0 && !s.Any(char.IsWhiteSpace) && !s.Contains('"') ? s : "\"" + s.Replace("\"", "\\\"") + "\"";
        }

        private async Task PollLoop()
        {
            try
            {
                while (!_pollCancel.IsCancellationRequested)
                {
                    SshTermReadResult r;
                    try
                    {
                        r = _remote.TermRead(_remoteId, _offset);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[terminal] remote read {Id} failed: {ex.Message}");
                        await Task.Delay(120, _pollCancel.Token).ConfigureAwait(false);
                        continue;
                    }
                    _offset = r.Offset;
                    if (r.Chunk.Length > 0) AppendChunk(r.Chunk);
                    if (r.Truncated)
                    {
                        lock (_gate) _truncated = true;
                    }
                    if (r.Exited)
                    {
                        Settle(r.ExitCode);
                        return;
                    }
                    await Task.Delay(35, _pollCancel.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 主动释放 / 取消轮询
            }
        }

        private void AppendChunk(string chunk)
        {
            _handle?.Append(chunk);
            lock (_gate)
            {
                if (_buffer.Length >= _limit)
                {
                    _truncated = true;
                    return;
                }
                _buffer.Append(chunk);
                if (_buffer.Length > _limit)
                {
                    _buffer.Length = _limit;
                    _truncated = true;
                }
            }
        }

        private void Settle(int? code)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0) return;
            _exitCode = code;
            _handle?.Complete(_exitCode, _killed ? AgentTerminalOutcome.Killed : AgentTerminalOutcome.Exited);
            FinishedAtTick = Environment.TickCount64;
            _exited.TrySetResult(_exitCode);
        }

        public (string Text, bool Truncated, bool Exited) Snapshot()
        {
            lock (_gate) return (_buffer.ToString(), _truncated, _exited.Task.IsCompleted);
        }

        public JsonObject ExitStatusJson()
        {
            var o = new JsonObject
            {
                ["exitCode"] = _exitCode,
                ["signal"] = null,
            };
            if (_killed && _exited.Task.IsCompleted) o["killed"] = true;
            return o;
        }

        public async Task WaitAsync(int timeoutMs, CancellationToken ct)
        {
            var budget = timeoutMs <= 0 ? _maxWaitMs : Math.Min(timeoutMs, _maxWaitMs);
            var finished = await Task.WhenAny(_exited.Task, Task.Delay(budget, ct)).ConfigureAwait(false);
            if (finished == _exited.Task) return;
            ct.ThrowIfCancellationRequested();
            // 超时返回；若远端刚退出但轮询尚未拉到，下一轮 wait_for_exit 会拿到退出码。
        }

        public bool Kill()
        {
            if (_disposed || _exited.Task.IsCompleted) return false;
            _killed = true;
            try
            {
                _remote.TermKill(_remoteId);
                return true;
            }
            catch (Exception ex)
            {
                _killed = false;
                _log?.Invoke($"[terminal] remote kill {Id} failed: {ex.Message}");
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _pollCancel.Cancel(); } catch { /* 已释放 */ }
            if (!_exited.Task.IsCompleted)
            {
                try { _remote.TermKill(_remoteId); } catch { /* 已退出 */ }
            }
            _remote.TermFree(_remoteId);
            try { _pollCancel.Dispose(); } catch { /* 已释放 */ }
        }
    }
}
