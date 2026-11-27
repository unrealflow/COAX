using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Acp;

/// <summary>
/// ACP 反向终端桥（meta <c>terminal/create|output|wait_for_exit|kill|release</c>）。
/// 实测 Grok 的终端调用都是命令式（执行命令、取输出、取退出码），不需要 ConPTY。
/// 输出保留头部直到上限（超限后只置 truncated 并继续排空），退出码在进程结束后固定，
/// <c>release</c> 之后该 id 失效。
/// </summary>
public sealed class GrokTerminalBridge : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Terminal> _terminals = new(StringComparer.Ordinal);
    private int _nextId;

    public string Cwd { get; init; } = Directory.GetCurrentDirectory();

    public int DefaultOutputLimitBytes { get; init; } = 1_000_000;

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
                return Output(Require(p, out _));

            case GrokProtocol.TerminalWaitForExit:
            {
                var term = Require(p, out var timeoutParam);
                var timeout = timeoutParam ?? 60_000;
                await term.WaitAsync(timeout, ct).ConfigureAwait(false);
                return term.ExitStatusJson();
            }

            case GrokProtocol.TerminalKill:
            {
                var term = Require(p, out _);
                var killed = term.Kill();
                return new JsonObject { ["killed"] = killed };
            }

            case GrokProtocol.TerminalRelease:
            {
                var term = Require(p, out _);
                term.Dispose();
                _terminals.TryRemove(term.Id, out _);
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

        var cwd = Json.StrOf(p, "cwd");
        if (string.IsNullOrWhiteSpace(cwd)) cwd = Cwd;
        var limit = Json.IntOf(p, "outputByteLimit") ?? DefaultOutputLimitBytes;
        var useShell = Json.BoolOf(p, "shell") ?? true;

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Json.Obj(p["env"]) is { } envObj)
        {
            foreach (var kv in envObj)
            {
                var v = Json.Str(kv.Value);
                if (v is not null) env[kv.Key] = v;
            }
        }

        var id = "term-" + Interlocked.Increment(ref _nextId);
        var term = new Terminal(id, command, args, cwd!, env, useShell, limit, Log);
        _terminals[id] = term;
        // 注册表先于进程启动拿到条目：首块输出不会漏进 UI；启动失败要收尾成 Failed，
        // 否则条带里会留下永久「运行中」。
        var handle = Sink?.Begin(new AgentTerminalStartInfo
        {
            Origin = "terminal_create",
            Command = BuildDisplayCommand(command, args),
            Cwd = cwd!,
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

    private JsonObject Output(Terminal term)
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

    private Terminal Require(JsonObject p, out int? timeoutMs)
    {
        timeoutMs = Json.IntOf(p, "timeoutMs");
        var id = Json.StrOf(p, "terminalId") ?? throw new AcpException("terminal request: missing terminalId");
        if (!_terminals.TryGetValue(id, out var term))
            throw new AcpException($"unknown terminal: {id}");
        return term;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var term in _terminals.Values)
        {
            term.Dispose();
        }
        _terminals.Clear();
        await Task.CompletedTask;
    }

    private sealed class Terminal : IDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _buffer = new();
        private readonly object _gate = new();
        private readonly int _limit;
        private readonly TaskCompletionSource<int?> _exited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<string>? _log;
        private bool _truncated;
        private volatile bool _killed;
        private int? _exitCode;
        private bool _disposed;
        private IAgentTerminalHandle? _handle;

        public Terminal(string id, string command, IReadOnlyList<string> args, string cwd,
            Dictionary<string, string> env, bool useShell, int limit, Action<string>? log)
        {
            Id = id;
            _limit = Math.Max(1024, limit);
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
                    psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                    psi.Arguments = "/d /s /c " + line;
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

        /// <summary>接上窗口级注册表句柄（必须在 <see cref="Start"/> 之前调用）。</summary>
        public void AttachHandle(IAgentTerminalHandle handle) => _handle = handle;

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

        public void Start()
        {
            _process.OutputDataReceived += (_, e) => Append(e.Data);
            _process.ErrorDataReceived += (_, e) => Append(e.Data);
            _process.Exited += (_, _) =>
            {
                try { _exitCode = _process.ExitCode; } catch { _exitCode = null; }
                // OutputDataReceived 的最后一块可能晚于 Exited：无参 WaitForExit() 会等异步输出
                // 事件处理完再返回，保证 Complete 之后不再有 Append（注册表会丢弃过期输出）。
                try { _process.WaitForExit(); } catch (Exception) { /* 已被 Dispose / 句柄已关 */ }
                // 先落终态、再放 wait_for_exit：调用方拿到退出码时注册表已经收完全部输出，
                // 紧接着读 OutputTail 不会漏掉最后一批合批中的尾行。
                _handle?.Complete(_exitCode,
                    _killed ? AgentTerminalOutcome.Killed : AgentTerminalOutcome.Exited);
                _exited.TrySetResult(_exitCode);
            };
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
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
            var wait = _exited.Task;
            if (timeoutMs <= 0)
            {
                await wait.WaitAsync(ct).ConfigureAwait(false);
                return;
            }
            var finished = await Task.WhenAny(wait, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
            if (finished != wait)
            {
                // 超时不抛错：agent 侧按 exitStatus 缺失判定仍在运行。
                ct.ThrowIfCancellationRequested();
            }
        }

        public bool Kill()
        {
            if (_exited.Task.IsCompleted) return false;
            try
            {
                // 先声明「这条是我杀的」再下发 kill：进程可能在 Kill 返回前就触发 Exited，
                // 那时 Exited 读到的 _killed 必须已经是 true，否则注册表会标成正常退出。
                _killed = true;
                _process.Kill(entireProcessTree: true);
                return true;
            }
            catch (Exception ex)
            {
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
                if (!_exited.Task.IsCompleted) Kill();
            }
            catch { /* 已退出 */ }
            try { _process.Dispose(); } catch { /* 已释放 */ }
        }
    }
}
