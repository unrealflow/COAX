using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Acp.Leader;

/// <summary>
/// leader 帧编解码：4 字节大端长度 + UTF-8 JSON。
/// 半包、粘包与一次多帧都按增量解码处理；超长长度在分配正文字节前就拒绝。
/// </summary>
public sealed class LeaderFrameDecoder(int maxMessageSize = GrokLeaderEndpoint.MaxMessageSize)
{
    private byte[] _buffer = [];
    private int _count;

    /// <summary>等待后续字节的残帧字节数（诊断 / 测试用）。</summary>
    public int PendingBytes => _count;

    public IReadOnlyList<string> Push(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length > 0)
        {
            if (_count + chunk.Length > _buffer.Length)
            {
                var next = new byte[Math.Max(_buffer.Length * 2, _count + chunk.Length)];
                Buffer.BlockCopy(_buffer, 0, next, 0, _count);
                _buffer = next;
            }
            chunk.CopyTo(_buffer.AsSpan(_count));
            _count += chunk.Length;
        }

        var frames = new List<string>();
        var offset = 0;
        while (_count - offset >= 4)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(_buffer.AsSpan(offset, 4));
            if (length > (uint)maxMessageSize)
                throw new InvalidOperationException($"leader 帧长度 {length} 超过上限 {maxMessageSize}");
            if (_count - offset - 4 < (int)length) break;
            frames.Add(Encoding.UTF8.GetString(_buffer, offset + 4, (int)length));
            offset += 4 + (int)length;
        }
        if (offset > 0)
        {
            Buffer.BlockCopy(_buffer, offset, _buffer, 0, _count - offset);
            _count -= offset;
        }
        return frames;
    }

    public static byte[] EncodeFrame(string text)
    {
        var body = Encoding.UTF8.GetBytes(text ?? "");
        if (body.Length > GrokLeaderEndpoint.MaxMessageSize)
            throw new InvalidOperationException($"leader 帧 {body.Length} 字节超过上限");
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }
}

/// <summary><c>registered</c> 回包。</summary>
public sealed record LeaderRegistration(
    int ClientId, bool Ready, int ProtocolVersion, bool ProtocolVersionAssumed,
    string? BinaryVersion);

/// <summary>
/// Grok leader IPC 客户端（ChatACP <c>leaderTransport.ts</c> 的 C# 等价实现）。
/// <para>
/// 一条连接对应一个会话：连接命名管道 → <c>register</c> → 等 <c>registered</c> /
/// <c>leader_ready</c> → 把 <c>acp</c> 帧的 payload 作为 NDJSON 行交给上层。
/// transport 不拥有 leader 进程：<see cref="DisposeAsync"/> 只关闭本连接。
/// </para>
/// </summary>
public sealed class GrokLeaderClient : IAsyncDisposable
{
    private readonly Stream _pipe;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _lifecycle = new();
    private readonly LeaderFrameDecoder _decoder = new();
    private readonly TaskCompletionSource<LeaderRegistration> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _readLoop;
    private volatile bool _closed;
    private int _registerSettled;
    /// <summary>诊断日志（审计 D-10：发送 / 心跳失败不能静默消失）。</summary>
    private Action<string>? _log;

    private GrokLeaderClient(Stream pipe, string address)
    {
        _pipe = pipe;
        Address = address;
    }

    public string Address { get; }

    public LeaderRegistration? Registration { get; private set; }

    /// <summary>收到一条 <c>acp</c> 帧：payload 是完整 JSON-RPC 消息（已去尾部换行）。</summary>
    public event Action<string>? AcpLine;

    /// <summary>leader 宣告下线（升级 / 重启）：上层应重连并 <c>session/load</c>。</summary>
    public event Action<string>? ShuttingDown;

    /// <summary>连接关闭（只触发一次）。</summary>
    public event Action<string>? Closed;

    public event Action<string>? ProtocolError;

    public bool IsReady => _ready.Task.IsCompletedSuccessfully && !_closed;

    /// <summary>
    /// 连接并完成 register 握手。超时 / 协议不符都抛 <see cref="LeaderException"/>；
    /// 调用方据此回退 stdio，不把 leader 失败升级成会话失败。
    /// </summary>
    public static async Task<GrokLeaderClient> ConnectAsync(
        string pipePath, LeaderCapabilities capabilities, string clientType = "coax",
        int connectTimeoutMs = GrokLeaderEndpoint.ConnectTimeoutMs,
        int registerTimeoutMs = GrokLeaderEndpoint.RegistrationResponseTimeoutMs,
        int readyTimeoutMs = GrokLeaderEndpoint.DefaultReadyTimeoutMs,
        Action<string>? log = null, CancellationToken ct = default)
    {
        var (server, name) = SplitPipePath(pipePath);
        var pipe = new NamedPipeClientStream(server, name, PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Impersonation);
        try
        {
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(connectTimeoutMs);
                await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new LeaderException("LEADER_UNAVAILABLE", $"无法连接 leader（{pipePath}）：{ex.Message}", ex);
        }
        return await HandshakeAsync(pipe, pipePath, capabilities, clientType, registerTimeoutMs, readyTimeoutMs, log, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 在一条已建立的双向字节流上完成 leader 握手（SSH 端口转发 / 远端中继等非命名管道传输）。
    /// </summary>
    public static Task<GrokLeaderClient> ConnectStreamAsync(
        Stream stream, string address, LeaderCapabilities capabilities, string clientType = "coax",
        int registerTimeoutMs = GrokLeaderEndpoint.RegistrationResponseTimeoutMs,
        int readyTimeoutMs = GrokLeaderEndpoint.DefaultReadyTimeoutMs,
        Action<string>? log = null, CancellationToken ct = default) =>
        HandshakeAsync(stream, address, capabilities, clientType, registerTimeoutMs, readyTimeoutMs, log, ct);

    private static async Task<GrokLeaderClient> HandshakeAsync(Stream pipe, string address,
        LeaderCapabilities capabilities, string clientType,
        int registerTimeoutMs, int readyTimeoutMs,
        Action<string>? log, CancellationToken ct)
    {
        var client = new GrokLeaderClient(pipe, address);
        client._log = log;
        try
        {
            log?.Invoke($"[leader] connected {address}");
            client._readLoop = Task.Run(() => client.ReadLoopAsync(log), CancellationToken.None);
            await client.SendRegisterAsync(capabilities, clientType).ConfigureAwait(false);

            using var registerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            registerCts.CancelAfter(registerTimeoutMs + readyTimeoutMs);
            var completed = await Task.WhenAny(client._ready.Task, Task.Delay(Timeout.Infinite, registerCts.Token))
                .ConfigureAwait(false);
            if (completed != client._ready.Task)
                throw new LeaderException("LEADER_REGISTER_TIMEOUT",
                    $"leader 未在 {registerTimeoutMs + readyTimeoutMs}ms 内完成握手（{address}）");
            client.Registration = await client._ready.Task.ConfigureAwait(false);
            if (client.Registration.ProtocolVersionAssumed)
                log?.Invoke("[leader] registered 未带 leader_protocol_version，按 1 处理");
            log?.Invoke($"[leader] registered client_id={client.Registration.ClientId} " +
                        $"protocol={client.Registration.ProtocolVersion} binary={client.Registration.BinaryVersion ?? "?"}");
            return client;
        }
        catch (LeaderException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw new LeaderException("LEADER_UNAVAILABLE", $"无法连接 leader（{address}）：{ex.Message}", ex);
        }
    }

    private static (string Server, string Name) SplitPipePath(string pipePath)
    {
        const string prefix = @"\\.\pipe\";
        var name = pipePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? pipePath[prefix.Length..]
            : pipePath.TrimStart('\\');
        return (".", name);
    }

    private async Task SendRegisterAsync(LeaderCapabilities caps, string clientType)
    {
        var frame = new JsonObject
        {
            ["type"] = "register",
            ["client_type"] = clientType,
            ["mode"] = "stdio",
            ["capabilities"] = new JsonObject
            {
                ["yolo_mode"] = caps.YoloMode,
                ["auto_mode"] = caps.AutoMode,
                ["default_model"] = caps.DefaultModel,
                ["client_version"] = caps.ClientVersion,
                ["code_nav_enabled"] = caps.CodeNavEnabled,
                ["terminal"] = caps.Terminal,
                ["fs_read"] = caps.FsRead,
                ["fs_write"] = caps.FsWrite,
                ["status_line"] = caps.StatusLine,
                ["user_message_echo"] = caps.UserMessageEcho,
            },
        };
        await WriteFrameAsync(LeaderFrameDecoder.EncodeFrame(frame.ToJsonString())).ConfigureAwait(false);
    }

    /// <summary>发送一条完整 JSON-RPC 消息（NDJSON 行，尾部换行会被去掉）。</summary>
    public async Task<bool> SendAcpLineAsync(string line, CancellationToken ct = default)
    {
        if (_closed) return false;
        var payload = (line ?? "").TrimEnd('\r', '\n');
        if (payload.Length == 0) return true;
        var frame = LeaderFrameDecoder.EncodeFrame(new JsonObject
        {
            ["type"] = "acp",
            ["payload"] = payload,
        }.ToJsonString());
        try
        {
            await WriteFrameAsync(frame, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            // 上层已在排空/状态里收口；这里保留一条原因，避免「消息丢了但日志是干净的」（D-10）。
            _log?.Invoke($"[leader] 发送失败（{Address}）：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public async Task PingAsync(CancellationToken ct = default)
    {
        if (_closed) return;
        try
        {
            await WriteFrameAsync(LeaderFrameDecoder.EncodeFrame("""{"type":"ping"}"""), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 连接已断：由关闭事件收口；心跳失败仍要留一条原因（D-10）。
            _log?.Invoke($"[leader] 心跳失败（{Address}）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task WriteFrameAsync(byte[] frame, CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _pipe.WriteAsync(frame, ct).ConfigureAwait(false);
            await _pipe.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync(Action<string>? log)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (!_lifecycle.IsCancellationRequested)
            {
                var read = await _pipe.ReadAsync(buffer, _lifecycle.Token).ConfigureAwait(false);
                if (read <= 0) break;
                foreach (var text in _decoder.Push(buffer.AsSpan(0, read)))
                    HandleFrame(text, log);
            }
        }
        catch (OperationCanceledException) { /* 主动关闭 */ }
        catch (Exception ex)
        {
            if (!_closed) ProtocolError?.Invoke(ex.Message);
        }
        finally
        {
            MarkClosed();
        }
    }

    private void HandleFrame(string text, Action<string>? log)
    {
        JsonObject? msg;
        try { msg = JsonNode.Parse(text) as JsonObject; }
        catch (Exception ex)
        {
            ProtocolError?.Invoke("leader 帧不是合法 JSON：" + ex.Message);
            return;
        }
        if (msg is null) return;
        var type = msg["type"]?.GetValue<string>() ?? "";
        switch (type)
        {
            case "registered":
            {
                var clientId = msg["client_id"] is JsonValue cid && cid.TryGetValue<int>(out var c) ? c : 0;
                var wireProtocol = msg["leader_protocol_version"];
                var assumed = wireProtocol is null;
                var protocol = wireProtocol is JsonValue pv && pv.TryGetValue<int>(out var p)
                    ? p
                    : GrokLeaderEndpoint.LeaderProtocolVersion;
                if (protocol != GrokLeaderEndpoint.LeaderProtocolVersion)
                {
                    if (Interlocked.Exchange(ref _registerSettled, 1) == 0)
                        _ready.TrySetException(new LeaderException("LEADER_PROTOCOL_MISMATCH",
                            $"leader 协议 {protocol} != {GrokLeaderEndpoint.LeaderProtocolVersion}；" +
                            "请升级 grok 或回退 stdio"));
                    return;
                }
                var registration = new LeaderRegistration(clientId, msg["ready"]?.GetValue<bool>() != false,
                    protocol, assumed, msg["leader_binary_version"]?.GetValue<string>());
                Registration = registration;
                if (registration.Ready && Interlocked.Exchange(ref _registerSettled, 1) == 0)
                {
                    _ready.TrySetResult(registration);
                    log?.Invoke("[leader] ready");
                }
                return;
            }
            case "leader_ready":
                if (Registration is not null && Interlocked.Exchange(ref _registerSettled, 1) == 0)
                {
                    _ready.TrySetResult(Registration);
                    log?.Invoke("[leader] leader_ready");
                }
                return;
            case "acp":
                if (msg["payload"]?.GetValue<string>() is { Length: > 0 } payload)
                    AcpLine?.Invoke(payload.TrimEnd('\r', '\n'));
                return;
            case "shutting_down":
                ShuttingDown?.Invoke(msg["reason"]?.GetValue<string>() ?? "manual");
                return;
            case "shutdown":
                log?.Invoke("[leader] shutdown received");
                return;
            case "pong":
                return;
            case "error":
                ProtocolError?.Invoke($"leader error {msg["code"]}: {msg["message"]}");
                if (Interlocked.Exchange(ref _registerSettled, 1) == 0)
                    _ready.TrySetException(new LeaderException("LEADER_REGISTER_REJECTED",
                        $"leader error {msg["code"]}: {msg["message"]}"));
                return;
            default:
                log?.Invoke($"[leader] 忽略未知帧类型 '{type}'");
                return;
        }
    }

    private void MarkClosed()
    {
        if (_closed) return;
        _closed = true;
        if (!_ready.Task.IsCompleted)
        {
            if (Interlocked.Exchange(ref _registerSettled, 1) == 0)
                _ready.TrySetException(new LeaderException("LEADER_TRANSPORT_CLOSED",
                    $"leader 连接在握手完成前关闭（{Address}）"));
        }
        try { AcpLine = null; } catch (Exception) { /* 订阅者已释放 */ }
        Closed?.Invoke(Address);
    }

    public async ValueTask DisposeAsync()
    {
        try { _lifecycle.Cancel(); } catch (Exception) { /* 已取消 */ }
        try { _pipe.Dispose(); } catch (Exception) { /* 已关闭 */ }
        if (_readLoop is not null)
        {
            try { await _readLoop.ConfigureAwait(false); } catch (Exception) { /* 读循环由关闭收口 */ }
        }
        _writeGate.Dispose();
        _lifecycle.Dispose();
        MarkClosed();
    }
}

/// <summary>leader 连接 / 协议错误（调用方据此回退 stdio）。</summary>
public sealed class LeaderException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
}
