using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;

namespace Coax.Acp;

/// <summary>
/// ACP 宿主的客户端侧（2026-12-08 内存对照 §4-7）。
/// <para>
/// 渲染进程不再直接 spawn agent：由一个 <c>Coax.AcpHost</c> 子进程持有 agent 的 stdio 与生命周期，
/// 本类只负责建立命名管道、发送 open 指令、把管道包成 <see cref="IAcpDuplex"/> 交给
/// <c>AcpClient</c>。宿主不可用时返回 null，调用方回退同进程 stdio（行为与改造前一致）。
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
    /// 启动（或复用）宿主并打开一个 agent 连接。失败返回 null，调用方回退同进程 spawn。
    /// </summary>
    public static async Task<HostDuplex?> ConnectAsync(string command, IReadOnlyList<string> args,
        string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var pipe = EnsureHost();
        if (pipe is null) return null;

        for (var attempt = 0; attempt < 40; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            NamedPipeClientStream? client = null;
            try
            {
                client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(250, ct).ConfigureAwait(false);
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
                var node = reply is null ? null : JsonNode.Parse(reply) as JsonObject;
                if (node is not null && (bool?)node["ok"] == true)
                {
                    var pid = (int?)node["pid"];
                    return new HostDuplex(client, reader, writer, pid);
                }

                var error = (string?)node?["error"] ?? "host open failed";
                reader.Dispose();
                writer.Dispose();
                await client.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException(error);
            }
            catch (Exception) when (attempt < 39)
            {
                if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        return null;
    }

    /// <summary>
    /// 起一个只承载 MCP HTTP 监听的宿主进程（2026-12-08 §4-10）：监听器与每请求调度因此
    /// 不在桌面进程里。宿主通过命名管道把请求转给桌面进程，管道名由调用方持有。
    /// </summary>
    public static Process? StartMcpRelay(int port, string pipeName, string token, Action<string>? log = null)
    {
        var path = ResolveHostPath();
        if (path is null)
        {
            log?.Invoke("ACP 宿主不可用：MCP HTTP 监听留在进程外失败");
            return null;
        }
        try
        {
            var info = BuildMcpRelayStartInfo(port, pipeName, token, path);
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
    public static ProcessStartInfo BuildMcpRelayStartInfo(int port, string pipeName, string token, string hostPath)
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

    private static string? EnsureHost()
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
            if (path is null) return null;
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
                _pipeName = pipe;
                return _host is null ? null : pipe;
            }
            catch (Exception)
            {
                _host = null;
                _pipeName = null;
                return null;
            }
        }
    }

    private static string? ResolveHostPath()
    {
        var overridePath = Environment.GetEnvironmentVariable("COAX_ACP_HOST");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)) return overridePath;

        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "Coax.AcpHost.exe"),
            Path.Combine(baseDir, "Coax.AcpHost"),
            // 开发产物：desktop/Coax.Desktop/bin/<cfg>/net10.0 → desktop/Coax.AcpHost/bin/<cfg>/net10.0
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..",
                "Coax.AcpHost", "bin", "Release", "net10.0", "Coax.AcpHost.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..",
                "Coax.AcpHost", "bin", "Debug", "net10.0", "Coax.AcpHost.exe")),
        };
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
