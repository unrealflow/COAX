using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Coax.Desktop.Services.Superagent;

/// <summary>独立进程启动失败的分类：确定性错误立即失败，重载失败保留旧进程。</summary>
public enum SuperagentHostFailureKind
{
    ExeMissing,
    StartFailed,
    HandshakeFailed,
    ProtocolMismatch,
}

/// <summary>Super Agent 独立进程不可用：消息保留原始失败原因，供日志与「重载」结果直接展示。</summary>
public sealed class SuperagentHostException : Exception
{
    public SuperagentHostException(SuperagentHostFailureKind kind, string message, Exception? inner = null)
        : base(message, inner) => Kind = kind;

    public SuperagentHostFailureKind Kind { get; }
}

/// <summary>子进程握手结果：版本 / 构建号 / 协议 / 能力清单。</summary>
public sealed record SuperagentHostInfo(
    string Version,
    string Build,
    int Protocol,
    IReadOnlyList<string> Capabilities,
    int Pid,
    string ExePath);

/// <summary>
/// <c>Coax.SuperAgent</c> 子进程的客户端侧（形态对齐工作区的 Grok agent 与 <c>Coax.AcpHost</c>）：
/// 按可执行文件定位 → 首次使用时拉起 → stdio 握手 → NDJSON 逐行收发。
/// <para>
/// 默认不启动：只有 Super 会话第一次需要模型调用（或显式预热）才 <see cref="EnsureAsync"/>。
/// <see cref="ReloadAsync"/> 先拉起新进程并完成握手，成功后才替换并结束旧进程；失败时旧进程继续服务，
/// 明确抛出 <see cref="SuperagentHostException"/>，不静默降级成「功能消失」。
/// </para>
/// </summary>
public static class SuperagentHostProcess
{
    private const string ExeName = "Coax.SuperAgent";
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly object Gate = new();

    private static Host? _host;
    /// <summary>在途启动：预热与首个回合可能同时要求启动，合并成一次，避免拉起两个子进程后覆盖泄漏。</summary>
    private static Task<Host>? _startTask;

    /// <summary>可执行文件是否存在：Super agent 必须走独立进程，缺失时会话直接标记不可用，不做进程内回退。</summary>
    public static bool Available => ResolveExePath() is not null;

    /// <summary>当前已启动的进程信息（未启动为 null）。</summary>
    public static SuperagentHostInfo? Current
    {
        get { lock (Gate) return _host is { Alive: true } host ? host.Info : null; }
    }

    /// <summary>测试 / 诊断用：替换可执行文件解析（null = 走真实解析）。</summary>
    internal static Func<string?>? ResolveExePathOverride { get; set; }

    /// <summary>握手超时：自包含首次启动可能较慢，给足 15 s。</summary>
    internal static int HandshakeTimeoutMs { get; set; } = 15_000;

    /// <summary>确保子进程已启动并握手完成；已就绪时直接返回。</summary>
    public static async Task<SuperagentHostInfo> EnsureAsync(CancellationToken ct = default)
    {
        Task<Host> start;
        lock (Gate)
        {
            if (_host is { Alive: true } ready) return ready.Info;
            start = _startTask ??= Task.Run(StartAndAdoptAsync);
        }
        // 调用方的 ct 只影响等待：在途启动继续跑，下次调用直接复用结果。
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
    /// 会话状态不在这条链路上（会话 / 工具有桌面进程持有），因此重载不丢历史。
    /// </summary>
    public static async Task<SuperagentHostInfo> ReloadAsync(Action<string>? log = null,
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
            catch (SuperagentHostException ex)
            {
                log?.Invoke("Super agent 预热启动失败，重载重新拉起：" + ex.Message);
            }
        }

        Host? previous;
        lock (Gate) previous = _host;

        Host replacement = await StartAsync(ct).ConfigureAwait(false);

        lock (Gate) _host = replacement;
        previous?.Dispose();

        log?.Invoke(previous is null
            ? $"Super agent 独立进程已启动：build={replacement.Info.Build} pid={replacement.Info.Pid}"
            : $"Super agent 独立进程已重载：build={replacement.Info.Build} pid={replacement.Info.Pid}");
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

    /// <summary>
    /// 发送一条请求并按帧返回响应（<c>ev</c> 为 update / done / error / cancelled / pong）。
    /// 同一个子进程可并发承载多条请求；取消时向子进程发送 <c>cancel</c>。
    /// </summary>
    public static async IAsyncEnumerable<JsonObject> StreamAsync(string op, JsonObject payload,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var info = await EnsureAsync(ct).ConfigureAwait(false);
        Host host;
        lock (Gate)
        {
            host = _host ?? throw new SuperagentHostException(SuperagentHostFailureKind.StartFailed,
                "Super agent 独立进程已退出：" + info.ExePath);
        }

        var id = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true });
        host.Handlers[id] = frame =>
        {
            channel.Writer.TryWrite(frame);
            var ev = (string?)frame["ev"];
            if (ev is "done" or "error" or "cancelled")
            {
                host.Handlers.TryRemove(id, out _);
                channel.Writer.TryComplete();
            }
        };

        var frame = payload.DeepClone() as JsonObject ?? new JsonObject();
        frame["id"] = id;
        frame["op"] = op;
        try
        {
            await host.SendAsync(frame, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            host.Handlers.TryRemove(id, out _);
            channel.Writer.TryComplete(ex);
            throw new SuperagentHostException(SuperagentHostFailureKind.StartFailed,
                "Super agent 独立进程写入失败：" + ex.Message, ex);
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
            // 提前退出（用户停止 / 上层 break）时通知子进程取消，避免请求继续跑完。
            if (host.Handlers.TryRemove(id, out _)) host.TryWrite(new JsonObject { ["id"] = id, ["op"] = "cancel" });
            channel.Writer.TryComplete();
        }
    }

    // ───────────────────────────── 进程启动 ─────────────────────────────

    private static async Task<Host> StartAsync(CancellationToken ct)
    {
        var path = ResolveExePath();
        if (path is null)
            throw new SuperagentHostException(SuperagentHostFailureKind.ExeMissing,
                $"未找到 {ExeName}.exe（发布目录 / 开发产物 bin 都没有；用 build.ps1 编出后重试）");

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
            process = Process.Start(info) ?? throw new SuperagentHostException(
                SuperagentHostFailureKind.StartFailed, "Process.Start 返回 null");
        }
        catch (SuperagentHostException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SuperagentHostException(SuperagentHostFailureKind.StartFailed,
                "Super agent 独立进程启动失败：" + ex.Message, ex);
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
            if (ex is SuperagentHostException) throw;
            throw new SuperagentHostException(SuperagentHostFailureKind.HandshakeFailed,
                "Super agent 独立进程握手失败：" + ex.Message, ex);
        }
    }

    private static async Task<SuperagentHostInfo> ReadHandshakeAsync(StreamReader reader, Host host,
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
            throw new SuperagentHostException(SuperagentHostFailureKind.HandshakeFailed,
                $"Super agent 独立进程握手超时（{HandshakeTimeoutMs} ms）" + host.StderrTail());
        }
        if (line is null)
            throw new SuperagentHostException(SuperagentHostFailureKind.HandshakeFailed,
                "Super agent 独立进程未输出握手帧即退出" + host.StderrTail());

        var frame = JsonNode.Parse(line) as JsonObject;
        if ((string?)frame?["coax"] != "ready")
            throw new SuperagentHostException(SuperagentHostFailureKind.HandshakeFailed,
                "首帧不是 ready：" + Truncate(line));

        var protocol = (int?)frame!["protocol"] ?? 0;
        if (protocol != SuperagentWire.Protocol)
            throw new SuperagentHostException(SuperagentHostFailureKind.ProtocolMismatch,
                $"协议版本不一致：子进程 {protocol}，桌面 {SuperagentWire.Protocol}（换回匹配的二进制）");

        var capabilities = (frame["capabilities"] as JsonArray)?
            .Select(node => node?.GetValue<string>() ?? "")
            .Where(value => value.Length > 0)
            .ToList() ?? [];

        return new SuperagentHostInfo(
            (string?)frame["version"] ?? "",
            (string?)frame["build"] ?? "",
            protocol,
            capabilities,
            (int?)frame["pid"] ?? 0,
            host.ExePath);
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception) { /* 已退出 */ }
        try { process.Dispose(); } catch (Exception) { /* 已释放 */ }
    }

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200] + "…";

    // ───────────────────────────── 路径解析 ─────────────────────────────

    /// <summary>子进程可执行文件：环境变量覆盖 → 应用目录 → 开发态 <c>desktop/Coax.SuperAgent/bin/&lt;cfg&gt;/&lt;tfm&gt;</c>。</summary>
    public static string? ResolveExePath()
    {
        if (ResolveExePathOverride is { } resolve) return resolve();
        return ResolveExePathFrom(AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable("COAX_SUPERAGENT_EXE"));
    }

    internal static string? ResolveExePathFrom(string baseDir, string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)) return overridePath;

        var candidates = new List<string>
        {
            Path.Combine(baseDir, ExeName + ".exe"),
            Path.Combine(baseDir, ExeName),
        };
        // 开发产物：desktop/<Project>/bin/<cfg>/<tfm> → desktop/Coax.SuperAgent/bin/<cfg>/<tfm>。
        var trimmed = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tfm = Path.GetFileName(trimmed);
        var cfg = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? "");
        var bin = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(trimmed) ?? "") ?? "");
        if (!string.IsNullOrEmpty(tfm) && !string.IsNullOrEmpty(cfg) &&
            string.Equals(bin, "bin", StringComparison.OrdinalIgnoreCase))
        {
            var hostBase = Path.GetFullPath(Path.Combine(trimmed, "..", "..", "..", "..",
                "Coax.SuperAgent", "bin", cfg, tfm));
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
        private SuperagentHostInfo? _info;

        public Host(Process process, StreamReader reader, StreamWriter writer, string exePath)
        {
            _process = process;
            _reader = reader;
            _writer = writer;
            ExePath = exePath;
        }

        public string ExePath { get; }

        public ConcurrentDictionary<string, Action<JsonObject>> Handlers { get; } = new(StringComparer.Ordinal);

        public SuperagentHostInfo Info => _info ?? throw new InvalidOperationException("尚未握手");

        public bool Alive
        {
            get
            {
                try { return !_process.HasExited; }
                catch (Exception) { return false; }
            }
        }

        public void StartLoop(SuperagentHostInfo info)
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
                var exit = "Super agent 独立进程已退出" + StderrTail();
                foreach (var (_, handler) in Handlers)
                {
                    handler(new JsonObject
                    {
                        ["ev"] = "error",
                        ["kind"] = "HostExited",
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
