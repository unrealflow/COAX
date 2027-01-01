using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using Coax.AgentProtocol;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Coax.Desktop.Services.Agent;

/// <summary>独立进程启动失败的分类：确定性错误立即失败，重载失败保留旧进程。</summary>
public enum AgentHostFailureKind
{
    ExeMissing,
    StartFailed,
    HandshakeFailed,
    ProtocolMismatch,
}

/// <summary>Agent 独立进程不可用：消息保留原始失败原因，供日志与「重载」结果直接展示。</summary>
public sealed class AgentHostException : Exception
{
    public AgentHostException(AgentHostFailureKind kind, string message, Exception? inner = null)
        : base(message, inner) => Kind = kind;

    public AgentHostFailureKind Kind { get; }
}

/// <summary>子进程握手结果：协议 / 能力清单 / 进程号 / 可执行文件。</summary>
public sealed record AgentHostInfo(
    string Version,
    string Build,
    string Protocol,
    IReadOnlyList<string> Capabilities,
    int Pid,
    string ExePath);

/// <summary>
/// <c>Coax.AgentHost</c> 子进程的客户端侧（形态对齐工作区的 Grok agent 与 <c>Coax.AcpHost</c>）：
/// 按可执行文件定位 → 首次使用时拉起 → stdio 握手 → NDJSON 逐行收发。
/// </summary>
public static class AgentHostProcess
{
    private const string ExeName = "Coax.AgentHost";
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly object Gate = new();

    private static Host? _host;
    private static Task<Host>? _startTask;

    /// <summary>可执行文件是否存在：Agent 必须走独立进程，缺失时会话直接标记不可用。</summary>
    public static bool Available => ResolveExePath() is not null;

    /// <summary>当前已启动的进程信息（未启动为 null）。</summary>
    public static AgentHostInfo? Current
    {
        get { lock (Gate) return _host is { Alive: true } host ? host.Info : null; }
    }

    internal static Func<string?>? ResolveExePathOverride { get; set; }

    internal static int HandshakeTimeoutMs { get; set; } = 15_000;

    /// <summary>确保子进程已启动并握手完成；已就绪时直接返回。</summary>
    public static async Task<AgentHostInfo> EnsureAsync(CancellationToken ct = default)
    {
        Task<Host> start;
        lock (Gate)
        {
            if (_host is { Alive: true } ready) return ready.Info;
            start = _startTask ??= Task.Run(StartAndAdoptAsync);
        }
        return (await start.WaitAsync(ct).ConfigureAwait(false)).Info;
    }

    private static async Task<Host> StartAndAdoptAsync()
    {
        try
        {
            var started = await StartAsync(CancellationToken.None).ConfigureAwait(false);
            lock (Gate)
            {
                _host = started;
                _startTask = null;
            }
            return started;
        }
        catch
        {
            lock (Gate) _startTask = null;
            throw;
        }
    }

    /// <summary>
    /// 免重启重载：拉起新二进制并握手，成功后替换旧进程；失败时保留旧进程并抛出分类错误。
    /// </summary>
    public static async Task<AgentHostInfo> ReloadAsync(Action<string>? log = null,
        CancellationToken ct = default)
    {
        Task<Host>? pending;
        lock (Gate) pending = _startTask;
        if (pending is not null)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (AgentHostException ex)
            {
                log?.Invoke("Agent 预热启动失败，重载重新拉起：" + ex.Message);
            }
        }

        Host? previous;
        lock (Gate) previous = _host;

        Host replacement = await StartAsync(ct).ConfigureAwait(false);

        lock (Gate) _host = replacement;
        previous?.Dispose();

        log?.Invoke(previous is null
            ? $"Coordinator 独立进程已启动：pid={replacement.Info.Pid}"
            : $"Coordinator 独立进程已重载：pid={replacement.Info.Pid}");
        return replacement.Info;
    }

    /// <summary>浏览器退出时收掉子进程（父进程守望也会兜底）。</summary>
    public static void Shutdown()
    {
        Host? host;
        lock (Gate)
        {
            host = _host;
            _host = null;
        }
        host?.Dispose();
    }

    /// <summary>向子进程写一帧不需要回流的消息（如 <c>permission_response</c>）。</summary>
    public static void Send(string type, JsonObject payload)
    {
        Host? host;
        lock (Gate) host = _host;
        if (host is null || !host.Alive) return;
        var frame = payload.DeepClone() as JsonObject ?? new JsonObject();
        frame["type"] = type;
        host.TryWrite(frame);
    }

    /// <summary>
    /// 发送一条请求并按帧返回响应（<c>type</c> 为 ready / delta / tool.call / status / turn.end / error ...）。
    /// <c>payload</c> 必须已带 <c>id</c>；流在终止帧到达时结束，提前退出时向子进程发送 <c>cancel</c>。
    /// </summary>
    public static async IAsyncEnumerable<JsonObject> StreamAsync(string type, JsonObject payload,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (payload["id"] is null) payload["id"] = Guid.NewGuid().ToString("N");
        var id = (string?)payload["id"] ?? Guid.NewGuid().ToString("N");
        payload["type"] = type;

        var info = await EnsureAsync(ct).ConfigureAwait(false);
        Host host;
        lock (Gate)
        {
            host = _host ?? throw new AgentHostException(AgentHostFailureKind.StartFailed,
                "Coordinator 独立进程已退出：" + info.ExePath);
        }

        var channel = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true });
        host.Handlers[id] = frame =>
        {
            channel.Writer.TryWrite(frame);
            if (IsTerminal(type, frame))
            {
                host.Handlers.TryRemove(id, out _);
                channel.Writer.TryComplete();
            }
        };

        try
        {
            await host.SendAsync(payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            host.Handlers.TryRemove(id, out _);
            channel.Writer.TryComplete(ex);
            throw new AgentHostException(AgentHostFailureKind.StartFailed,
                "Coordinator 独立进程写入失败：" + ex.Message, ex);
        }

        try
        {
            await foreach (var reply in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return reply;
            }
        }
        finally
        {
            if (host.Handlers.TryRemove(id, out _))
                host.TryWrite(new JsonObject { ["id"] = id, ["type"] = "cancel" });
            channel.Writer.TryComplete();
        }
    }

    private static bool IsTerminal(string requestType, JsonObject frame)
    {
        var type = (string?)frame["type"];
        if (type == "pong") return requestType == "ping";
        if (type == "error")
        {
            if (requestType == "turn") return (string?)frame["code"] == "HostExited";
            return true;
        }
        if (type == "status")
        {
            var kind = (string?)frame["kind"];
            return requestType switch
            {
                "compact" => kind == "compacted",
                "resume" => kind == "resumed",
                _ => false,
            };
        }
        return requestType == "turn" && type == "turn.end";
    }

    // ───────────────────────────── 进程启动 ─────────────────────────────

    private static async Task<Host> StartAsync(CancellationToken ct)
    {
        var path = ResolveExePath();
        if (path is null)
            throw new AgentHostException(AgentHostFailureKind.ExeMissing,
                $"未找到 {ExeName}（发布目录 / 开发产物 bin 都没有；用 build.ps1 编出后重试）");

        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(Environment.ProcessId.ToString());

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new AgentHostException(
                AgentHostFailureKind.StartFailed, "Process.Start 返回 null");
        }
        catch (AgentHostException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AgentHostException(AgentHostFailureKind.StartFailed,
                "Coordinator 独立进程启动失败：" + ex.Message, ex);
        }

        try
        {
            var reader = new StreamReader(process.StandardOutput.BaseStream, Utf8,
                detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
            var writer = new StreamWriter(process.StandardInput.BaseStream, Utf8, 64 * 1024, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
            var host = new Host(process, reader, writer, path);

            process.ErrorDataReceived += (_, args) =>
            {
                if (!string.IsNullOrEmpty(args.Data)) host.Stderr(args.Data);
            };
            process.BeginErrorReadLine();

            var ready = await ReadHandshakeAsync(reader, host, ct).ConfigureAwait(false);
            host.StartLoop(ready);
            return host;
        }
        catch (Exception ex)
        {
            Kill(process);
            if (ex is AgentHostException) throw;
            throw new AgentHostException(AgentHostFailureKind.HandshakeFailed,
                "Coordinator 独立进程握手失败：" + ex.Message, ex);
        }
    }

    private static async Task<AgentHostInfo> ReadHandshakeAsync(StreamReader reader, Host host,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HandshakeTimeoutMs);
        string? line;
        try
        {
            line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AgentHostException(AgentHostFailureKind.HandshakeFailed,
                $"Coordinator 独立进程握手超时（{HandshakeTimeoutMs} ms）" + host.StderrTail());
        }
        if (line is null)
            throw new AgentHostException(AgentHostFailureKind.HandshakeFailed,
                "Coordinator 独立进程未输出握手帧即退出" + host.StderrTail());

        var frame = JsonNode.Parse(line) as JsonObject;
        if ((string?)frame?["type"] != "ready")
            throw new AgentHostException(AgentHostFailureKind.HandshakeFailed,
                "首帧不是 ready：" + Truncate(line));

        var protocol = (string?)frame!["protocol"] ?? "";
        if (!string.Equals(protocol, AgentWire.Protocol, StringComparison.Ordinal))
            throw new AgentHostException(AgentHostFailureKind.ProtocolMismatch,
                $"协议版本不一致：子进程 {protocol}，桌面 {AgentWire.Protocol}（换回匹配的二进制）");

        var capabilities = (frame["capabilities"] as JsonArray)?
            .Select(node => node?.GetValue<string>() ?? "")
            .Where(value => value.Length > 0)
            .ToList() ?? [];

        var (version, build) = ReadBinaryInfo(host.ExePath);
        return new AgentHostInfo(
            version,
            build,
            protocol,
            capabilities,
            (int?)frame["pid"] ?? 0,
            host.ExePath);
    }

    private static (string Version, string Build) ReadBinaryInfo(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = info.FileVersion ?? "";
            var build = !string.IsNullOrWhiteSpace(info.ProductVersion) ? info.ProductVersion! : version;
            if (string.IsNullOrWhiteSpace(build))
                build = File.GetLastWriteTimeUtc(path).ToString("yyyyMMddHHmm");
            return (version, build);
        }
        catch (Exception)
        {
            return ("", "");
        }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception) { /* 已退出 */ }
        try { process.Dispose(); } catch (Exception) { /* 已释放 */ }
    }

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200] + "…";

    // ───────────────────────────── 路径解析 ─────────────────────────────

    /// <summary>子进程可执行文件：环境变量覆盖 → 应用目录 → 开发态 <c>desktop/Coax.AgentHost/bin/&lt;cfg&gt;/&lt;tfm&gt;</c>。</summary>
    public static string? ResolveExePath()
    {
        if (ResolveExePathOverride is { } resolve) return resolve();
        return ResolveExePathFrom(AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable("COAX_AGENT_HOST_EXE"));
    }

    internal static string? ResolveExePathFrom(string baseDir, string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)) return overridePath;

        var candidates = new List<string>
        {
            Path.Combine(baseDir, ExeName + ".exe"),
            Path.Combine(baseDir, ExeName),
        };
        var trimmed = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tfm = Path.GetFileName(trimmed);
        var cfg = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? "");
        var bin = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(trimmed) ?? "") ?? "");
        if (!string.IsNullOrEmpty(tfm) && !string.IsNullOrEmpty(cfg) &&
            string.Equals(bin, "bin", StringComparison.OrdinalIgnoreCase))
        {
            var hostBase = Path.GetFullPath(Path.Combine(trimmed, "..", "..", "..", "..",
                "Coax.AgentHost", "bin", cfg, tfm));
            candidates.Add(Path.Combine(hostBase, ExeName + ".exe"));
            candidates.Add(Path.Combine(hostBase, ExeName));
        }
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    // ───────────────────────────── 连接 ─────────────────────────────

    private sealed class Host : IDisposable
    {
        private readonly Process _process;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly StringBuilder _stderrTail = new();
        private readonly CancellationTokenSource _loop = new();
        private AgentHostInfo? _info;

        public Host(Process process, StreamReader reader, StreamWriter writer, string exePath)
        {
            _process = process;
            _reader = reader;
            _writer = writer;
            ExePath = exePath;
        }

        public string ExePath { get; }

        public ConcurrentDictionary<string, Action<JsonObject>> Handlers { get; } = new(StringComparer.Ordinal);

        public AgentHostInfo Info => _info ?? throw new InvalidOperationException("尚未握手");

        public bool Alive
        {
            get
            {
                try { return !_process.HasExited; }
                catch (Exception) { return false; }
            }
        }

        public void StartLoop(AgentHostInfo info)
        {
            _info = info;
            _ = Task.Run(ReadLoopAsync);
        }

        public async Task SendAsync(JsonObject frame, CancellationToken ct)
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try { await _writer.WriteLineAsync(frame.ToJsonString().AsMemory(), ct).ConfigureAwait(false); }
            finally { _writeGate.Release(); }
        }

        public void TryWrite(JsonObject frame)
        {
            _ = Task.Run(async () =>
            {
                try { await SendAsync(frame, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* 已断开 */ }
            });
        }

        public void Stderr(string line)
        {
            lock (_stderrTail)
            {
                _stderrTail.AppendLine(line);
                if (_stderrTail.Length > 8 * 1024) _stderrTail.Remove(0, _stderrTail.Length - 4096);
            }
        }

        public string StderrTail()
        {
            lock (_stderrTail)
            {
                var text = _stderrTail.ToString().Trim();
                return text.Length == 0 ? "" : "；stderr：" + Truncate(text);
            }
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                string? line;
                while ((line = await _reader.ReadLineAsync(_loop.Token).ConfigureAwait(false)) is not null)
                {
                    JsonObject? frame;
                    try { frame = JsonNode.Parse(line) as JsonObject; }
                    catch (Exception) { continue; }
                    if (frame is null) continue;
                    var id = (string?)frame["id"];
                    if (id is null || !Handlers.TryGetValue(id, out var handler)) continue;
                    handler(frame);
                }
            }
            catch (OperationCanceledException) { /* 主动关闭 */ }
            catch (Exception) { /* 管道断开：按退出处理 */ }
            finally
            {
                var exit = "Coordinator 独立进程已退出" + StderrTail();
                foreach (var (id, handler) in Handlers)
                {
                    handler(new JsonObject
                    {
                        ["type"] = "error",
                        ["id"] = id,
                        ["code"] = "HostExited",
                        ["message"] = exit,
                    });
                }
                Handlers.Clear();
            }
        }

        public void Dispose()
        {
            try { _loop.Cancel(); } catch (Exception) { /* 已取消 */ }
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception) { /* 已退出 */ }
            try { _writer.Dispose(); } catch (Exception) { /* 已释放 */ }
            try { _reader.Dispose(); } catch (Exception) { /* 已释放 */ }
            try { _process.Dispose(); } catch (Exception) { /* 已释放 */ }
            _writeGate.Dispose();
            _loop.Dispose();
        }
    }
}
