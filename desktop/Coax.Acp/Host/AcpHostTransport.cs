using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;

namespace Coax.Acp;

/// <summary>AcpHostTransport 连接失败的分类：确定性错误不重试，瞬时失败按总时间预算重试。</summary>
public enum AcpHostConnectFailureKind
{
    HostPathMissing,
    HostStartFailed,
    HostRejected,
    Transient,
}

/// <summary>ACP 宿主连接失败：<see cref="Kind"/> 区分确定性错误与瞬时预算耗尽，消息保留原始错误。</summary>
public sealed class AcpHostConnectException : Exception
{
    public AcpHostConnectException(AcpHostConnectFailureKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public AcpHostConnectFailureKind Kind { get; }

    public bool IsDeterministic => Kind != AcpHostConnectFailureKind.Transient;
}

/// <summary>
/// ACP 宿主的客户端侧（2026-12-08 内存对照 §4-7）。
/// <para>
/// 渲染进程不再直接 spawn agent：由一个 <c>Coax.AcpHost</c> 子进程持有 agent 的 stdio 与生命周期，
/// 本类只负责建立命名管道、发送 open 指令、把管道包成 <see cref="IAcpDuplex"/> 交给
/// <c>AcpClient</c>。宿主确定性失败立即抛 <see cref="AcpHostConnectException"/>（不重试），
/// 瞬时失败按总时间预算重试；调用方 <c>GrokSession</c> 仍可在失败时回退同进程 stdio。
/// </para>
/// <para>
/// 一个界面进程只起一个宿主；每条会话一条管道连接。宿主随父进程退出，空闲 10 分钟自停。
/// </para>
/// </summary>
public static class AcpHostTransport
{
    private static readonly object Gate = new();
    private static Process? _host;
    private static string? _pipeName;

    /// <summary>宿主可执行文件是否存在（构建 / 发布带上了才会走进程隔离）。</summary>
    public static bool Available => ResolveHostPath() is not null;

    /// <summary>本进程是否已经起了宿主（诊断）。</summary>
    public static int? HostPid
    {
        get { lock (Gate) return _host is { HasExited: false } p ? p.Id : null; }
    }

    /// <summary>
    /// 启动（或复用）宿主并打开一个 agent 连接。确定性错误（宿主路径缺失 / 启动失败 /
    /// 宿主显式 error）立即抛 <see cref="AcpHostConnectException"/>；瞬时失败按总时间预算重试。
    /// </summary>
    public static async Task<HostDuplex> ConnectAsync(string command, IReadOnlyList<string> args,
        string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var pipe = EnsureHost();
        return await ConnectPipeAsync(pipe, command, args, cwd, env, ct).ConfigureAwait(false);
    }

    private const int ConnectAttemptTimeoutMs = 250;
    private const int RetryDelayMs = 100;
    private const int ConnectBudgetMs = 14_000;

    /// <summary>测试缝：连接总时间预算（0 = 使用 <see cref="ConnectBudgetMs"/>）。</summary>
    internal static int ConnectBudgetMsForTest { get; set; }

    /// <summary>测试缝：宿主路径解析钩子（null = 走真实解析）。</summary>
    internal static Func<string?>? ResolveHostPathForTest { get; set; }

    internal static async Task<HostDuplex> ConnectPipeAsync(string pipe, string command,
        IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        var budget = ConnectBudgetMsForTest > 0 ? ConnectBudgetMsForTest : ConnectBudgetMs;
        var deadline = Environment.TickCount64 + budget;
        Exception? lastError = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            NamedPipeClientStream? client = null;
            try
            {
                client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(ConnectAttemptTimeoutMs, ct).ConfigureAwait(false);
                var reader = new StreamReader(client, new UTF8Encoding(false),
                    detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
                var writer = new StreamWriter(client, new UTF8Encoding(false), bufferSize: 64 * 1024, leaveOpen: true)
                {
                    AutoFlush = true,
                    NewLine = "\n",
                };

                var open = new JsonObject
                {
                    ["coax"] = "open",
                    ["command"] = command,
                    ["cwd"] = cwd,
                    ["args"] = new JsonArray(args.Select(a => (JsonNode?)a).ToArray()),
                };
                var envNode = new JsonObject();
                foreach (var kv in env) envNode[kv.Key] = kv.Value;
                open["env"] = envNode;
                await writer.WriteLineAsync(open.ToJsonString()).ConfigureAwait(false);

                var reply = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (reply is null) throw new IOException("host pipe closed before open reply");
                JsonObject? node;
                try
                {
                    node = JsonNode.Parse(reply) as JsonObject;
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException("host open reply is not valid JSON", ex);
                }
                if (node is not null && (bool?)node["ok"] == true)
                {
                    var pid = (int?)node["pid"];
                    return new HostDuplex(client, reader, writer, pid);
                }

                // 宿主显式拒绝（非 open 帧 / spawn 失败）：确定性错误，原样保留 error 文本且不重试。
                var error = (string?)node?["error"] ?? "host open failed";
                reader.Dispose();
                writer.Dispose();
                await client.DisposeAsync().ConfigureAwait(false);
                throw new AcpHostConnectException(AcpHostConnectFailureKind.HostRejected, error);
            }
            catch (AcpHostConnectException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                await Task.Delay((int)Math.Min(RetryDelayMs, remaining), ct).ConfigureAwait(false);
                if (Environment.TickCount64 >= deadline) break;
            }
        }
        throw new AcpHostConnectException(AcpHostConnectFailureKind.Transient,
            $"ACP 宿主连接超时（预算 {budget} ms）：{lastError?.Message ?? "unknown"}", lastError);
    }

    /// <summary>
    /// 起一个只承载 MCP HTTP 监听的宿主进程（2026-12-08 §4-10）：监听器与每请求调度因此
    /// 不在桌面进程里。宿主通过命名管道把请求转给桌面进程，管道名由调用方持有。
    /// </summary>
    public static Process? StartMcpRelay(int port, string pipeName, string token, Action<string>? log = null,
        int forwardHostPort = 0)
    {
        var path = ResolveHostPath();
        if (path is null)
        {
            log?.Invoke("ACP 宿主不可用：MCP HTTP 监听留在进程外失败");
            return null;
        }
        try
        {
            var info = BuildMcpRelayStartInfo(port, pipeName, token, path, forwardHostPort);
            var process = Process.Start(info);
            if (process is null) log?.Invoke("ACP 宿主启动失败：MCP 监听不可用");
            return process;
        }
        catch (Exception ex)
        {
            log?.Invoke("ACP 宿主启动异常：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 构造 AcpHost MCP 中继的启动信息（B1-1 / S-07）：token 经环境变量 <c>COAX_MCP_TOKEN</c>
    /// 下发，不再出现在命令行参数与进程列表里（同用户进程仍可读取进程环境块，属系统同用户边界）。
    /// </summary>
    public static ProcessStartInfo BuildMcpRelayStartInfo(int port, string pipeName, string token, string hostPath,
        int forwardHostPort = 0)
    {
        var info = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        info.ArgumentList.Add("--mcp-port");
        info.ArgumentList.Add(port.ToString());
        info.ArgumentList.Add("--mcp-pipe");
        info.ArgumentList.Add(pipeName);
        if (forwardHostPort > 0)
        {
            info.ArgumentList.Add("--mcp-forward-port");
            info.ArgumentList.Add(forwardHostPort.ToString());
        }
        info.Environment["COAX_MCP_TOKEN"] = token;
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(Environment.ProcessId.ToString());
        return info;
    }

    /// <summary>界面退出时收掉宿主（父进程 watchdog 也会兜底）。</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            try { if (_host is { HasExited: false }) _host.Kill(entireProcessTree: true); }
            catch (Exception) { /* 已退出 */ }
            _host?.Dispose();
            _host = null;
            _pipeName = null;
        }
    }

    private static string EnsureHost()
    {
        lock (Gate)
        {
            if (_host is { HasExited: false } && _pipeName is not null) return _pipeName;
            // 崩溃恢复：旧宿主已退出，释放它的句柄再起新的。
            if (_host is not null)
            {
                try { _host.Dispose(); } catch (Exception) { /* 已释放 */ }
                _host = null;
            }
            var path = ResolveHostPath();
            if (path is null)
                throw new AcpHostConnectException(AcpHostConnectFailureKind.HostPathMissing,
                    "ACP 宿主不可用：未找到 Coax.AcpHost 可执行文件");
            var pipe = "coax-acp-host-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
            try
            {
                var info = new ProcessStartInfo(path)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory,
                };
                info.ArgumentList.Add("--pipe");
                info.ArgumentList.Add(pipe);
                info.ArgumentList.Add("--parent-pid");
                info.ArgumentList.Add(Environment.ProcessId.ToString());
                _host = Process.Start(info);
                if (_host is null)
                    throw new AcpHostConnectException(AcpHostConnectFailureKind.HostStartFailed,
                        "ACP 宿主启动失败：Process.Start 返回 null");
                _pipeName = pipe;
                return pipe;
            }
            catch (AcpHostConnectException)
            {
                _host = null;
                _pipeName = null;
                throw;
            }
            catch (Exception ex)
            {
                _host = null;
                _pipeName = null;
                throw new AcpHostConnectException(AcpHostConnectFailureKind.HostStartFailed,
                    "ACP 宿主启动失败：" + ex.Message, ex);
            }
        }
    }

    private static string? ResolveHostPath()
    {
        if (ResolveHostPathForTest is { } resolveForTest) return resolveForTest();
        return ResolveHostPathFrom(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("COAX_ACP_HOST"));
    }

    internal static string? ResolveHostPathFrom(string baseDir, string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)) return overridePath;

        var candidates = new List<string>
        {
            Path.Combine(baseDir, "Coax.AcpHost.exe"),
            Path.Combine(baseDir, "Coax.AcpHost"),
        };
        // 开发产物：desktop/<Project>/bin/<cfg>/<tfm> → desktop/Coax.AcpHost/bin/<cfg>/<tfm>。
        // 配置与 TFM 从当前 baseDir 布局推导，不再写死 Release / Debug / net10.0。
        var trimmed = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tfmDir = Path.GetFileName(trimmed);
        var cfgDir = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? "");
        var binDir = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(trimmed) ?? "") ?? "");
        if (!string.IsNullOrEmpty(tfmDir) && !string.IsNullOrEmpty(cfgDir) &&
            string.Equals(binDir, "bin", StringComparison.OrdinalIgnoreCase))
        {
            var hostBase = Path.GetFullPath(Path.Combine(trimmed, "..", "..", "..", "..",
                "Coax.AcpHost", "bin", cfgDir, tfmDir));
            candidates.Add(Path.Combine(hostBase, "Coax.AcpHost.exe"));
            candidates.Add(Path.Combine(hostBase, "Coax.AcpHost"));
        }
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;
        return null;
    }
}

/// <summary>一条 host 连接：单向转发 ACP 行，控制消息（open/exit/stderr/pong）在本地消化。</summary>
public sealed class HostDuplex : IAcpDuplex, IAsyncDisposable
{
    private readonly NamedPipeClientStream _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;

    internal HostDuplex(NamedPipeClientStream stream, StreamReader reader, StreamWriter writer, int? pid)
    {
        _stream = stream;
        _reader = reader;
        _writer = writer;
        Pid = pid;
    }

    public int? Pid { get; }

    public int? ExitCode { get; private set; }

    public Task SendLineAsync(string line, CancellationToken ct = default) =>
        _writer.WriteLineAsync(line.AsMemory(), ct);

    public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
    {
        while (true)
        {
            string? line;
            try { line = await _reader.ReadLineAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { return; }
            if (line is null) return;

            if (line.StartsWith("{\"coax\":", StringComparison.Ordinal))
            {
                try
                {
                    if (JsonNode.Parse(line) is JsonObject control)
                    {
                        var kind = (string?)control["coax"];
                        if (kind == "exit")
                        {
                            ExitCode = (int?)control["code"];
                            return;
                        }
                        // stderr / pong / open 回执都在连接建立阶段处理，转发阶段忽略。
                        continue;
                    }
                }
                catch (Exception) { /* 不是合法控制帧：按普通行转发 */ }
            }
            onLine(line);
        }
    }

    public async Task CloseAsync()
    {
        try { await _writer.WriteLineAsync("{\"coax\":\"stop\"}").ConfigureAwait(false); }
        catch (Exception) { /* 已断开 */ }
        try { await _stream.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* 已断开 */ }
    }

    public async ValueTask DisposeAsync()
    {
        _reader.Dispose();
        _writer.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
    }
}
