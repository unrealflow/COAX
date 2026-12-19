using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>agent 侧 JSON-RPC error（response.error 形态，附 code/data）。</summary>
public sealed class AcpProtocolException : Exception
{
    public long? RpcCode { get; }
    public string? RpcData { get; }

    public AcpProtocolException(string message, long? code = null, string? data = null) : base(message)
    {
        RpcCode = code;
        RpcData = data;
    }
}

/// <summary>
/// 外部双工端（Grok leader 共享后端）：<see cref="AcpClient"/> 只负责 JSON-RPC 语义，
/// 读写交给调用方的管道；不 spawn 进程，也不进入 <c>taskkill</c> / Job Object 路径。
/// </summary>
public interface IAcpDuplex
{
    Task SendLineAsync(string line, CancellationToken ct = default);
    Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct);
    Task CloseAsync();

    /// <summary>对端进程 id（外部 host 转发时由它上报；leader 共享后端为 null）。</summary>
    int? Pid => null;

    /// <summary>对端进程退出码（host 在通道关闭前上报；未知为 null）。</summary>
    int? ExitCode => null;
}

/// <summary>
/// AcpClient 移植（src/acp-module/acp/client.ts）：spawn ACP agent + stdio 上
/// NDJSON JSON-RPC 2.0 交换。stderr 全速排空（防 Windows ~64KB 管道满死锁）；
/// pending 请求按 id 匹配；进程退出 → reject 全部 pending（`agent exited (code=N)`）。
/// 不做 LSP Content-Length 分帧（ACP 是一行一个 JSON）。
/// </summary>
public sealed class AcpClient : IAsyncDisposable
{
    public sealed class SpawnOptions
    {
        public required string Command { get; init; }
        public required IReadOnlyList<string> Args { get; init; }
        public required string Cwd { get; init; }
        /// <summary>叠加在 sanitize(process.env) 之上的 agent env。</summary>
        public IDictionary<string, string>? Env { get; init; }
        public string? SpawnMode { get; init; }
        public Action<string>? Log { get; init; }
    }

    private const int StderrTailMaxChars = 8 * 1024;

    private SpawnedAgent? _agent;
    private IAcpDuplex? _duplex;
    private CancellationTokenSource? _duplexCts;
    private StreamWriter? _stdin;
    private long _nextId = 1;
    private int _exitHandled;
    private volatile bool _exited;
    private int? _exitCode;

    private readonly object _pendingLock = new();
    private readonly Dictionary<string, PendingCall> _pending = new();
    private readonly StringBuilder _stderrTail = new();
    private Channel<WriteRequest>? _writeChannel;
    private CancellationTokenSource? _writeLoopCts;
    private Task? _writeLoopTask;
    private int _writeLoopCtsDisposed;
    private int _writeLoopLeakReported;

    internal int WriteLoopCtsDisposedForTest => Volatile.Read(ref _writeLoopCtsDisposed);
    private SemaphoreSlim? _reverseGate;
    private readonly object _reverseGateLock = new();
    private int _reverseInFlight;
    private int _reversePeakInFlight;
    private int _reverseWaiting;

    /// <summary>非交互反向请求（fs / terminal / 未知）的并发上限；权限 / elicitation 不占槽（C-12）。</summary>
    public int ReverseRequestConcurrency { get; set; } = 8;

    /// <summary>取证：当前在途 / 峰值 / 排队等待的反向请求数。</summary>
    public int ReverseInFlight => Volatile.Read(ref _reverseInFlight);
    public int ReversePeakInFlight => Volatile.Read(ref _reversePeakInFlight);
    public int ReverseWaiting => Volatile.Read(ref _reverseWaiting);

    private static readonly HashSet<string> InteractiveReverseMethods = new(StringComparer.Ordinal)
    {
        "request_permission",
        "session/request_permission",
        "elicitation/create",
        "session/elicitation",
    };

    private sealed class WriteRequest
    {
        public WriteRequest(string json) => Json = json;
        public string Json { get; }
        public TaskCompletionSource<bool> Done { get; } = new();
    }

    private sealed class PendingCall
    {
        public required string Method { get; init; }
        public required TaskCompletionSource<JsonObject> Tcs { get; init; }
        /// <summary>请求参数里的 sessionId（无该参数的方法为 null）：按会话取消时只匹配同会话 pending。</summary>
        public string? SessionId { get; init; }
        public CancellationTokenSource? TimeoutCts { get; set; }
        public CancellationTokenRegistration TimeoutReg { get; set; }
        public CancellationTokenRegistration ExternalReg { get; set; }
    }

    /// <summary>反向请求 handler（agent → client 的 JSON-RPC request）。</summary>
    public Func<string, JsonObject, Task<object?>>? RequestHandler { get; set; }
    /// <summary>通知 handler（agent → client 的 JSON-RPC notification）。</summary>
    public Action<string, JsonObject>? NotificationHandler { get; set; }
    /// <summary>报文抓取钩子（direction = in/out，raw = 单行 JSON）。诊断与阶段 0 对照基线用。</summary>
    public Action<string, string>? WireTap { get; set; }
    /// <summary>进程退出（exit code；EOF 与退出监视双路径，幂等）。</summary>
    public event Action<int?>? OnExited;
    public event Action<Exception>? OnProcessError;

    /// <summary>
    /// 双工流读循环结束（leader 的 acp 帧通道断开）。<see cref="HoldOnDuplexClose"/> 为 true 时
    /// 不再按进程退出收敛，由宿主决定重连还是放弃（ChatACP §5.6 的 leader reconnect 前提）。
    /// </summary>
    public event Action? DuplexClosed;

    /// <summary>双工流断开时保持 client 可观察（不写 exit 态），交给宿主重连。</summary>
    public bool HoldOnDuplexClose { get; set; }

    /// <summary>
    /// A handler returns this sentinel when another leader subscriber already answered the same
    /// interaction: the JSON-RPC response must be swallowed instead of sent twice.
    /// </summary>
    public static readonly object SkipReply = new();

    public bool IsAlive => !_exited && (_agent is not null || _duplex is not null);
    public int? Pid => _agent?.Pid ?? _duplex?.Pid;
    public long ProcessStartTime => _agent?.StartTime ?? 0;
    public int? ExitCode => _exitCode;
    /// <summary>通过 <see cref="AttachDuplex"/> 接管的共享后端时为 true（无本地进程）。</summary>
    public bool IsDuplexAttached => _duplex is not null;
    /// <summary>stderr 尾部（诊断用；全速排空不受此缓冲限制）。</summary>
    public string StderrTail { get { lock (_stderrTail) return _stderrTail.ToString(); } }

    /// <summary>spawn 进程（sanitize 继承 env → 叠加 agent env）。</summary>
    public Task StartAsync(SpawnOptions opts, CancellationToken ct = default)
    {
        if (_agent is not null && !_exited)
            throw new InvalidOperationException("AcpClient already started");
        var envDict = EnvSanitize.Sanitize(EnvSanitize.CollectProcessEnv());
        if (opts.Env is not null)
        {
            foreach (var kv in opts.Env) envDict[kv.Key] = kv.Value;
        }
        var spawned = AgentSpawn.Spawn(new AgentSpawnRequest
        {
            Command = opts.Command,
            Args = opts.Args,
            Cwd = opts.Cwd,
            Env = envDict,
            SpawnMode = opts.SpawnMode,
            Log = opts.Log,
        });
        _agent = spawned;
        _stdin = new StreamWriter(spawned.Stdin, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = false,
            NewLine = "\n",
        };
        ConfigureWritePipeline();
        _ = Task.Run(() => DrainStderrAsync(spawned), CancellationToken.None);
        _ = Task.Run(() => ReadStdoutAsync(spawned), CancellationToken.None);
        _ = Task.Run(async () =>
        {
            int? code = null;
            try { code = await spawned.WaitForExitAsync().ConfigureAwait(false); }
            catch { /* disposed */ }
            HandleProcessExit(code);
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 接管一条已存在的双工流（Grok leader 的 <c>acp</c> 帧通道）。
    /// 不 spawn 本地进程，因此不持有 PID、不进 taskkill；关闭只影响本连接。
    /// 读循环结束（对端关闭 / 协议错误）→ 与进程退出同样结算 pending。
    /// </summary>
    public void AttachDuplex(IAcpDuplex duplex)
    {
        if (_agent is not null && !_exited)
            throw new InvalidOperationException("AcpClient already started");
        if (_duplex is not null)
            throw new InvalidOperationException("AcpClient already attached");
        _duplex = duplex;
        _duplexCts = new CancellationTokenSource();
        ConfigureWritePipeline();
        var ct = _duplexCts.Token;
        _ = Task.Run(async () =>
        {
            try { await duplex.RunReadLoopAsync(HandleLine, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { try { OnProcessError?.Invoke(ex); } catch { } }
            if (HoldOnDuplexClose && !ct.IsCancellationRequested)
            {
                // Leader transport lost: fail in-flight calls but keep the client out of the
                // permanent exit state so the host can attach a new duplex (§5.6).
                RejectAllPending(new WorkerServerException(ErrorCodes.Internal, "leader channel closed"));
                try { DuplexClosed?.Invoke(); } catch { /* host handler must not break the loop */ }
                return;
            }
            // 外部 host 在关闭通道前会上报 agent 的退出码；leader 通道没有码，保持 null。
            HandleProcessExit(duplex.ExitCode);
        }, CancellationToken.None);
    }

    // ───────────────────────────── requests ─────────────────────────────

    /// <summary>
    /// 发送 JSON-RPC request。timeoutMs &lt;= 0 关闭超时（session/prompt 用——
    /// agent 可能合法思考很久）。外部 ct 取消时本地移除 pending 并拒绝。
    /// </summary>
    public Task<JsonObject> RequestAsync(string method, JsonObject? parameters,
        int timeoutMs = 60_000, CancellationToken ct = default)
    {
        if (!IsAlive)
            return Task.FromException<JsonObject>(new WorkerServerException(ErrorCodes.Internal, "agent not running"));
        var id = Interlocked.Increment(ref _nextId);
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters?.DeepClone() ?? new JsonObject(),
        };
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionId = parameters?["sessionId"] is JsonValue sessionIdNode &&
                        sessionIdNode.TryGetValue<string>(out var sessionIdText)
            ? sessionIdText
            : null;
        var pending = new PendingCall { Method = method, Tcs = tcs, SessionId = sessionId };

        // 先注册进 _pending 再挂超时/取消回调：若顺序颠倒，CancelAfter 在注册完成前
        // 触发时 removed=false → 不 TrySetException，请求照常发出且永无超时（CTS 泄漏）。
        lock (_pendingLock) _pending["n:" + id] = pending;

        if (timeoutMs > 0)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(timeoutMs);
            pending.TimeoutCts = cts;
            pending.TimeoutReg = cts.Token.Register(() =>
            {
                bool removed;
                lock (_pendingLock) removed = _pending.Remove("n:" + id);
                if (removed)
                    tcs.TrySetException(new TimeoutException(
                        $"request '{method}' timed out after {timeoutMs}ms"));
                SettlePending(pending);
            });
        }

        if (ct.CanBeCanceled)
        {
            pending.ExternalReg = ct.Register(() =>
            {
                bool removed;
                lock (_pendingLock) removed = _pending.Remove("n:" + id);
                if (removed)
                {
                    tcs.TrySetException(new WorkerServerException(ErrorCodes.Cancelled, $"request '{method}' cancelled"));
                    SettlePending(pending);
                }
            });
        }

        var key = "n:" + id;
        var writeTask = WriteAsync(request);
        if (writeTask.IsCompleted)
        {
            if (writeTask.IsFaulted || writeTask.IsCanceled) FailPendingWrite(pending, key, writeTask);
        }
        else
        {
            _ = writeTask.ContinueWith(t => FailPendingWrite(pending, key, t), CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        return tcs.Task;
    }

    /// <summary>发送 JSON-RPC notification（未运行时静默丢弃，与 TS 一致；C-12 入写队列，失败静默兜底）。</summary>
    public void Notify(string method, JsonObject? parameters)
    {
        if (!IsAlive) return;
        var write = WriteAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters?.DeepClone() ?? new JsonObject(),
        });
        if (write.IsFaulted) _ = write.Exception;
        else if (!write.IsCompleted)
        {
            _ = write.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void FailPendingWrite(PendingCall pending, string key, Task writeTask)
    {
        bool removed;
        lock (_pendingLock) removed = _pending.Remove(key);
        if (!removed) return;
        Exception error = writeTask.IsCanceled
            ? new OperationCanceledException($"write for '{pending.Method}' cancelled")
            : writeTask.Exception?.GetBaseException()
              ?? new WorkerServerException(ErrorCodes.Internal, $"write for '{pending.Method}' failed");
        pending.Tcs.TrySetException(error);
        SettlePending(pending);
    }

    /// <summary>强杀整树（Job terminate + taskkill /T /F；SpawnedAgent 内做 start-time 校验）。幂等。</summary>
    public void KillTree(Action<string>? log = null)
    {
        var agent = _agent;
        if (agent is null) return;
        agent.KillTree(log);
    }

    /// <summary>
    /// 拒绝所有 method 匹配的 pending（session/cancel 后强制解锁 session/prompt，
    /// client.ts cancelPendingByMethod 语义）。<paramref name="sessionId"/> 非空时只释放
    /// 请求参数里同 sessionId 的 pending；null 保持按 method 全量释放。
    /// </summary>
    public int CancelPendingByMethod(string method, Exception reason, string? sessionId = null)
    {
        var filterSession = !string.IsNullOrEmpty(sessionId);
        var toReject = new List<PendingCall>();
        lock (_pendingLock)
        {
            foreach (var key in _pending.Keys.ToList())
            {
                var pending = _pending[key];
                if (pending.Method != method) continue;
                if (filterSession && !string.Equals(pending.SessionId, sessionId, StringComparison.Ordinal)) continue;
                toReject.Add(pending);
                _pending.Remove(key);
            }
        }
        foreach (var p in toReject)
        {
            p.Tcs.TrySetException(reason);
            SettlePending(p);
        }
        return toReject.Count;
    }

    private void RejectAllPending(Exception reason)
    {
        List<PendingCall> toReject;
        lock (_pendingLock)
        {
            toReject = _pending.Values.ToList();
            _pending.Clear();
        }
        foreach (var p in toReject)
        {
            p.Tcs.TrySetException(reason);
            SettlePending(p);
        }
    }

    private static void SettlePending(PendingCall pending)
    {
        pending.TimeoutReg.Dispose();
        pending.ExternalReg.Dispose();
        pending.TimeoutCts?.Dispose();
        pending.TimeoutReg = default;
        pending.ExternalReg = default;
        pending.TimeoutCts = null;
    }

    // ───────────────────────────── IO loops ─────────────────────────────

    private async Task ReadStdoutAsync(SpawnedAgent agent)
    {
        // 按 UTF-8 字节切行、直接解析：真实会话里一条带图的 session/update 能到 20 MB 以上，
        // 先拼 StringBuilder 再 ToString 会在 LOH 上多出两三份同样大的副本，正好是回放收尾
        // 私有提交峰值里最难还的那段碎片（2026-12-03 实测 LOH 空洞 25–28 MB）。
        var byteBuf = new byte[8192];
        var lineBuf = new ArrayBufferWriter<byte>(64 * 1024);
        while (true)
        {
            int n;
            try { n = await agent.Stdout.ReadAsync(byteBuf.AsMemory(0, byteBuf.Length)).ConfigureAwait(false); }
            catch (Exception ex)
            {
                try { OnProcessError?.Invoke(ex); } catch { }
                break;
            }
            if (n <= 0) break;
            var start = 0;
            for (var i = 0; i < n; i++)
            {
                if (byteBuf[i] != (byte)'\n') continue;
                lineBuf.Write(byteBuf.AsSpan(start, i - start));
                EmitBufferedLine(lineBuf);
                start = i + 1;
            }
            if (start < n) lineBuf.Write(byteBuf.AsSpan(start, n - start));
        }
        // stdout EOF：优先等真实退出码（上限 1500ms，等 exit 监视器先赢），
        // 避免 reject 文案缺 code；管道被孙进程持有时兜底 reject。
        if (lineBuf.WrittenCount > 0) EmitBufferedLine(lineBuf);
        int? code = null;
        try
        {
            var exitTask = agent.WaitForExitAsync();
            var done = await Task.WhenAny(exitTask, Task.Delay(1500)).ConfigureAwait(false);
            if (done == exitTask) code = await exitTask.ConfigureAwait(false);
        }
        catch { /* disposed */ }
        HandleProcessExit(code ?? _exitCode);
    }

    /// <summary>stderr 全速排空（只保留尾部 ~8KiB 用于诊断）。</summary>
    private async Task DrainStderrAsync(SpawnedAgent agent)
    {
        using var reader = new StreamReader(agent.Stderr, new UTF8Encoding(false),
            detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        var charBuf = new char[4096];
        while (true)
        {
            int n;
            try { n = await reader.ReadAsync(charBuf.AsMemory(0, charBuf.Length)).ConfigureAwait(false); }
            catch { break; }
            if (n <= 0) break;
            lock (_stderrTail)
            {
                if (_stderrTail.Length + n > StderrTailMaxChars)
                {
                    var keep = StderrTailMaxChars - Math.Min(n, StderrTailMaxChars);
                    _stderrTail.Remove(0, Math.Max(0, _stderrTail.Length - keep));
                }
                _stderrTail.Append(charBuf, 0, n);
            }
            // else: 静默排空保管道流动。
        }
    }

    /// <summary>把切好的一行（不含换行）交给协议分发，并清空缓冲区。</summary>
    private void EmitBufferedLine(ArrayBufferWriter<byte> buf)
    {
        var span = buf.WrittenSpan;
        if (span.Length > 0 && span[^1] == (byte)'\r') span = span[..^1];
        if (span.Length > 0) HandleLine(span);
        buf.ResetWrittenCount();
    }

    private void HandleLine(string line)
    {
        try { WireTap?.Invoke("in", line); } catch { /* 抓取失败不影响协议 */ }
        JsonObject? msg;
        try { msg = JsonNode.Parse(line) as JsonObject; }
        catch { return; } // 非 JSON-RPC；当 agent 日志忽略。
        if (msg is not null) Dispatch(msg);
    }

    private void HandleLine(ReadOnlySpan<byte> utf8)
    {
        // 抓包才需要字符串；正常跑不额外复制这一份（大报文一份就是 20 MB+）。
        if (WireTap is { } tap)
        {
            try { tap("in", Encoding.UTF8.GetString(utf8)); } catch { /* 抓取失败不影响协议 */ }
        }
        JsonObject? msg;
        try { msg = JsonNode.Parse(utf8) as JsonObject; }
        catch { return; }
        if (msg is not null) Dispatch(msg);
    }

    private void Dispatch(JsonObject msg)
    {
        var idNode = msg["id"];
        var hasId = idNode is not null;
        var hasResult = msg.ContainsKey("result");
        var hasError = msg.ContainsKey("error");

        if (hasId && (hasResult || hasError))
        {
            var key = PendingKey(idNode!);
            PendingCall? pending;
            lock (_pendingLock)
            {
                if (_pending.TryGetValue(key, out pending)) _pending.Remove(key);
            }
            if (pending is null) return; // unknown id
            if (msg["error"] is JsonObject err)
            {
                var message = err["message"]?.GetValue<string>() ?? "error";
                var dataNode = err["data"];
                var data = dataNode is JsonValue jv && jv.TryGetValue<string>(out var ds) ? ds :
                           dataNode is not null && dataNode is not JsonValue ? dataNode.ToJsonString() : null;
                var detail = data is not null ? $" ({data})" : "";
                pending.Tcs.TrySetException(new AcpProtocolException(
                    $"{pending.Method}: {message}{detail}", err["code"] is JsonValue c && c.TryGetValue<long>(out var lc) ? lc : null, data));
                SettlePending(pending);
            }
            else
            {
                var result = msg["result"];
                pending.Tcs.TrySetResult(result as JsonObject ?? new JsonObject());
                SettlePending(pending);
            }
            return;
        }

        if (msg["method"] is JsonValue methodValue && methodValue.TryGetValue<string>(out var method))
        {
            var parameters = msg["params"] as JsonObject ?? new JsonObject();
            if (hasId && idNode is not null)
            {
                // agent → client 的 request；后台处理不阻塞读循环。C-12：非交互请求经有界闸门，
                // 权限 / elicitation 等交互请求不占槽，避免长等待饿死 fs / terminal 桥。
                var requestId = idNode.DeepClone();
                _ = Task.Run(() => DispatchServerRequestAsync(method, requestId, parameters));
            }
            else
            {
                try { NotificationHandler?.Invoke(method, parameters); }
                catch { /* handler 异常不影响读循环 */ }
            }
        }
    }

    private async Task DispatchServerRequestAsync(string method, JsonNode id, JsonObject parameters)
    {
        if (InteractiveReverseMethods.Contains(method))
        {
            await HandleServerRequestAsync(method, id, parameters).ConfigureAwait(false);
            return;
        }
        var gate = GetReverseGate();
        CancellationToken token;
        try { token = _duplexCts?.Token ?? CancellationToken.None; }
        catch (ObjectDisposedException) { token = CancellationToken.None; }
        Interlocked.Increment(ref _reverseWaiting);
        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            // 拆解时闸门已释放：在途派发直接放弃，不产生未观察任务异常。
            return;
        }
        finally
        {
            Interlocked.Decrement(ref _reverseWaiting);
        }
        var inFlight = Interlocked.Increment(ref _reverseInFlight);
        int seen;
        while (inFlight > (seen = Volatile.Read(ref _reversePeakInFlight)))
        {
            if (Interlocked.CompareExchange(ref _reversePeakInFlight, inFlight, seen) == seen) break;
        }
        try
        {
            await HandleServerRequestAsync(method, id, parameters).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _reverseInFlight);
            try { gate.Release(); } catch (ObjectDisposedException) { /* 拆解时闸门已释放 */ }
        }
    }

    private SemaphoreSlim GetReverseGate()
    {
        var gate = _reverseGate;
        if (gate is not null) return gate;
        lock (_reverseGateLock)
        {
            return _reverseGate ??= new SemaphoreSlim(Math.Max(1, ReverseRequestConcurrency),
                Math.Max(1, ReverseRequestConcurrency));
        }
    }

    private async Task HandleServerRequestAsync(string method, JsonNode id, JsonObject parameters)
    {
        JsonObject response;
        try
        {
            var handler = RequestHandler;
            var result = handler is not null ? await handler(method, parameters).ConfigureAwait(false) : null;
            if (ReferenceEquals(result, SkipReply))
            {
                // Resolved elsewhere (leader interaction_resolved): one interaction, one answer.
                return;
            }
            response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["result"] = result switch
                {
                    null => null,
                    JsonNode jn => jn.DeepClone(),
                    bool b => JsonValue.Create(b),
                    string s => JsonValue.Create(s),
                    _ => JsonValue.Create(result.ToString()),
                },
            };
        }
        catch (Exception ex)
        {
            // AcpProtocolException 自带 RPC 错误码与数据（例如未知反向方法 → -32601；
            // 写盘被 stale-write 守卫拒绝 → -32603 + data 里的业务错误码）。
            // 其它异常保持 -32603。
            var rpcCode = ex is AcpProtocolException proto ? proto.RpcCode ?? -32603 : -32603;
            var error = new JsonObject
            {
                ["code"] = rpcCode,
                ["message"] = ex.Message,
            };
            if (ex is AcpProtocolException withData && withData.RpcData is not null)
                error["data"] = withData.RpcData;
            response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["error"] = error,
            };
        }
        try { await WriteAsync(response).ConfigureAwait(false); } catch { /* 进程已死 */ }
    }

    private void HandleProcessExit(int? code)
    {
        if (Interlocked.Exchange(ref _exitHandled, 1) == 1) return;
        _exitCode = code;
        _exited = true;
        try { _writeChannel?.Writer.TryComplete(); } catch (Exception) { /* 已关闭 */ }
        try { _writeLoopCts?.Cancel(); } catch (Exception) { /* 已释放 */ }
        RejectAllPending(new WorkerServerException(ErrorCodes.Internal,
            $"agent exited (code={code?.ToString() ?? "null"})"));
        try { OnExited?.Invoke(_exitCode); } catch { /* 事件回调兜底 */ }
    }

    // ───────────────────────────── write / stop ─────────────────────────────

    private void ConfigureWritePipeline()
    {
        // 反向请求闸门统一由 GetReverseGate() 惰性创建，避免两条创建路径覆盖同一字段。
        var channel = Channel.CreateUnbounded<WriteRequest>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        var cts = new CancellationTokenSource();
        _writeChannel = channel;
        _writeLoopCts = cts;
        _writeLoopTask = Task.Run(() => WriteLoopAsync(channel.Reader, cts.Token), CancellationToken.None);
    }

    /// <summary>
    /// C-12：把 JSON 行投给单写者队列并返回「实际写出」的完成任务。写循环独立于调用线程，
    /// leader 分支 await duplex.SendLineAsync，stdin 分支由同一循环串行化写 + Flush。
    /// </summary>
    private Task WriteAsync(JsonObject msg, CancellationToken ct = default)
    {
        var channel = _writeChannel;
        if (_exited || channel is null)
            return Task.FromException(new WorkerServerException(ErrorCodes.Internal, "agent not running"));
        var json = msg.ToJsonString();
        try { WireTap?.Invoke("out", json); } catch { /* 抓取失败不影响协议 */ }
        var request = new WriteRequest(json);
        if (!channel.Writer.TryWrite(request))
            return Task.FromException(new WorkerServerException(ErrorCodes.Internal, "agent not running"));
        return ct.CanBeCanceled ? request.Done.Task.WaitAsync(ct) : request.Done.Task;
    }

    private async Task WriteLoopAsync(ChannelReader<WriteRequest> reader, CancellationToken ct)
    {
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var request))
                {
                    try
                    {
                        var duplex = _duplex;
                        if (duplex is not null)
                        {
                            // leader 帧写本身是异步闸门：写循环直接 await，不占调用线程也不持锁。
                            await duplex.SendLineAsync(request.Json, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            var writer = _stdin;
                            if (writer is null)
                                throw new WorkerServerException(ErrorCodes.Internal, "agent not running");
                            // stdin 分支保持同步写，由同一写循环串行化，顺序与入队一致。
                            writer.Write(request.Json);
                            writer.Write("\n");
                            writer.Flush();
                        }
                        request.Done.TrySetResult(true);
                    }
                    catch (Exception ex)
                    {
                        request.Done.TrySetException(ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 停止 / 断开：队列里剩下的写以 OperationCanceledException 结算，不悬挂。
        }
        finally
        {
            while (reader.TryRead(out var pending))
                pending.Done.TrySetException(new OperationCanceledException("write queue stopped"));
        }
    }

    /// <summary>停止写循环：先 Complete 通道并等待收尾（带超时），超时才取消令牌。</summary>
    private async Task StopWriteLoopAsync(int timeoutMs = 2000)
    {
        var channel = _writeChannel;
        var loop = _writeLoopTask;
        var cts = _writeLoopCts;
        if (channel is null) return;
        _writeChannel = null;
        _writeLoopTask = null;
        _writeLoopCts = null;
        channel.Writer.TryComplete();
        var loopCompleted = loop is null;
        if (loop is not null)
        {
            var done = await Task.WhenAny(loop, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (done != loop)
            {
                try { cts?.Cancel(); } catch (Exception) { /* 已释放 */ }
                await Task.WhenAny(loop, Task.Delay(500)).ConfigureAwait(false);
            }
            loopCompleted = loop.IsCompleted;
        }
        if (cts is not null)
        {
            if (loopCompleted)
            {
                try { cts.Dispose(); } catch (Exception) { /* 已释放 */ }
                Interlocked.Increment(ref _writeLoopCtsDisposed);
            }
            else if (Interlocked.Exchange(ref _writeLoopLeakReported, 1) == 0)
            {
                // 循环仍未退出：不 Dispose，避免与在途 WaitToReadAsync(ct) 竞争。
                System.Diagnostics.Trace.WriteLine("[acp] write loop did not exit after cancel; cts left undisposed");
            }
        }
    }

    /// <summary>
    /// 有意停止：stdin EOF → 宽限等待 → KillTree 兜底（client.ts stop 语义收敛）。
    /// </summary>
    public async Task StopAsync(int graceMs = 2000, Action<string>? log = null)
    {
        var duplex = _duplex;
        if (duplex is not null)
        {
            // C-12：先 Complete 写队列并等写循环收尾，再关通道，避免最后一条响应丢在队列里。
            await StopWriteLoopAsync().ConfigureAwait(false);
            _duplexCts?.Cancel();
            try { await duplex.CloseAsync().ConfigureAwait(false); }
            catch (Exception ex) { log?.Invoke($"[acp] duplex close error: {ex.Message}"); }
            HandleProcessExit(_exitCode);
            return;
        }
        await StopWriteLoopAsync().ConfigureAwait(false);
        var agent = _agent;
        if (agent is null || _exited) return;
        try
        {
            // 写循环已在上方收尾；stdin 的 Flush / Dispose 直接执行（无其他写者）。
            _stdin?.Flush();
            _stdin?.Dispose();
        }
        catch { /* already gone */ }
        _stdin = null;
        try
        {
            var exitTask = agent.WaitForExitAsync();
            var finished = await Task.WhenAny(exitTask, Task.Delay(graceMs)).ConfigureAwait(false);
            if (finished != exitTask)
            {
                log?.Invoke($"[acp] graceful stop timed out; killing pid {agent.Pid}");
                agent.KillTree(log);
                // taskkill /T /F 返回时进程树已经结束；这里是等待上限，不是固定等待。
                await Task.WhenAny(exitTask, Task.Delay(1500)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[acp] stop error: {ex.Message}");
        }
        HandleProcessExit(_exitCode);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _agent?.Dispose();
        _agent = null;
        _duplexCts?.Dispose();
        _duplexCts = null;
        _duplex = null;
        _reverseGate?.Dispose();
        _reverseGate = null;
    }

    // ───────────────────────────── pending key ─────────────────────────────

    private static string PendingKey(JsonNode id)
    {
        if (id is JsonValue v && v.TryGetValue<long>(out var l)) return "n:" + l;
        if (id is JsonValue v2 && v2.TryGetValue<string>(out var s)) return "s:" + s;
        return "s:" + id.ToJsonString();
    }
}
