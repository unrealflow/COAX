using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Mail;

/// <summary>
/// 桌面侧 <c>Coax.MailService</c> 客户端：懒启动子进程（stdio）、MCP 握手、按请求 id 复用同一条通道。
/// <para>
/// 写侧串行、读侧单循环按 <c>id</c> 分发：<c>mail_events_next</c> 的长轮询不会堵住面板刷新。
/// 服务退出后在途请求统一失败，下一次调用自动重启。
/// 服务只产生事件与数据，回合派发仍由桌面负责。
/// </para>
/// </summary>
public sealed class MailServiceClient : IAsyncDisposable
{
    public static MailServiceClient Shared { get; } = new();

    private const string ServerName = "coax-mail";
    private const int HandshakeTimeoutMs = 15_000;
    private const int CallTimeoutMs = 60_000;

    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly StringBuilder _stderr = new();
    private Process? _process;
    private StreamWriter? _stdin;
    private int _nextId;
    private string? _startError;

    public bool IsRunning => _process is { HasExited: false };

    /// <summary>服务可执行文件是否可解析（未构建开发产物时为 false）。</summary>
    public bool Available => ResolveExe() is not null;

    /// <summary>调用一个 MCP 工具；返回结构化数据或可读错误。凭据只存在于服务进程。</summary>
    public async Task<CoaxCommandResult> CallAsync(string tool, JsonObject? args, CancellationToken ct)
    {
        bool started;
        try
        {
            started = await EnsureStartedAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CoaxCommandResult.Failure("MAIL_SERVICE_TIMEOUT", "邮箱服务启动超时");
        }
        if (!started) return CoaxCommandResult.Failure("MAIL_SERVICE_UNAVAILABLE", LastError());

        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[id] = completion;
        try
        {
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = tool,
                    ["arguments"] = args?.DeepClone() ?? new JsonObject(),
                },
            };

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CallTimeoutMs);
            using var cancel = timeout.Token.Register(() => completion.TrySetCanceled(timeout.Token));

            await _writeGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                await _stdin!.WriteLineAsync(request.ToJsonString(WireJson)).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }

            var response = await completion.Task.ConfigureAwait(false);
            return Interpret(response);
        }
        catch (OperationCanceledException)
        {
            // 超时（含调用方取消）：通道状态不可信，整体重启。
            Stop();
            return CoaxCommandResult.Failure("MAIL_SERVICE_TIMEOUT", "邮箱服务调用超时");
        }
        catch (Exception ex)
        {
            Stop();
            return CoaxCommandResult.Failure("MAIL_SERVICE", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    private async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (_process is { HasExited: false }) return true;

        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_process is { HasExited: true }) Stop();
            if (_process is not null) return true;
            return await StartAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task<bool> StartAsync(CancellationToken ct)
    {
        _startError = null;
        _stderr.Clear();
        var exe = ResolveExe();
        if (exe is null)
        {
            _startError = "找不到 Coax.MailService.exe（先运行 build.ps1 -Dev -Fast 或用 COAX_MAIL_SERVICE_EXE 指定）";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            psi.ArgumentList.Add("--stdio");
            psi.ArgumentList.Add("--parent");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.ArgumentList.Add("--home");
            psi.ArgumentList.Add(SharedConfig.Home);

            var process = Process.Start(psi) ?? throw new InvalidOperationException("进程启动失败");
            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (_stderr)
                {
                    if (_stderr.Length > 4000) _stderr.Remove(0, _stderr.Length - 4000);
                    _stderr.AppendLine(e.Data);
                }
            };
            process.BeginErrorReadLine();

            _process = process;
            _stdin = process.StandardInput;
            // 单读循环按 id 分发；不保留任务句柄，进程退出时由 EndOfStream 收尾。
            _ = Task.Run(() => ReadLoopAsync(process.StandardOutput));

            var initId = Interlocked.Increment(ref _nextId);
            var initCompletion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pending) _pending[initId] = initCompletion;
            var init = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = initId,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-11-25",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "coax-desktop", ["version"] = "1.0.0" },
                },
            };
            await _stdin.WriteLineAsync(init.ToJsonString(WireJson)).ConfigureAwait(false);

            JsonObject response;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshake.CancelAfter(HandshakeTimeoutMs);
                response = await initCompletion.Task.WaitAsync(handshake.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_pending) _pending.Remove(initId);
            }
            var server = response["result"]?["serverInfo"]?["name"]?.GetValue<string>();
            if (!string.Equals(server, ServerName, StringComparison.Ordinal))
                throw new InvalidOperationException("服务握手失败：serverInfo=" + (server ?? "(null)"));

            await _stdin.WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
            }.ToJsonString(WireJson) + "\n").ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _startError = ex.GetType().Name + ": " + ex.Message;
            Stop();
            return false;
        }
    }

    /// <summary>单读循环：按 <c>id</c> 分发给等待方；通道结束（进程退出）时让所有在途请求失败。</summary>
    private async Task ReadLoopAsync(StreamReader stdout)
    {
        try
        {
            while (true)
            {
                var line = await stdout.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;
                JsonObject? node;
                try { node = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (node is null) continue;
                if (node["id"] is not JsonValue idValue || !idValue.TryGetValue<int>(out var id)) continue;

                TaskCompletionSource<JsonObject>? completion;
                lock (_pending)
                {
                    _pending.TryGetValue(id, out completion);
                    if (completion is not null) _pending.Remove(id);
                }
                completion?.TrySetResult(node);
            }
        }
        catch (Exception)
        {
            // 进程被杀 / 通道关闭：统一在 finally 里让在途请求失败。
        }
        finally
        {
            FailPending(new IOException("邮箱服务已退出"));
        }
    }

    private void FailPending(Exception error)
    {
        List<TaskCompletionSource<JsonObject>> waiting;
        lock (_pending)
        {
            waiting = [.. _pending.Values];
            _pending.Clear();
        }
        foreach (var completion in waiting) completion.TrySetException(error);
    }

    private CoaxCommandResult Interpret(JsonObject response)
    {
        if (response["error"] is JsonObject error)
        {
            var message = error["message"]?.GetValue<string>() ?? "unknown";
            var code = error["code"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? c : -32603;
            return CoaxCommandResult.Failure("MAIL_RPC_" + code, message);
        }

        var result = response["result"] as JsonObject ?? new JsonObject();
        var data = result["structuredContent"] as JsonObject;
        var isError = result["isError"] is JsonValue ev && ev.TryGetValue<bool>(out var flag) && flag;
        if (isError)
        {
            var code = data?["error"]?["code"]?.GetValue<string>() ?? "MAIL_TOOL";
            var message = data?["error"]?["message"]?.GetValue<string>() ?? ContentText(result);
            return CoaxCommandResult.Failure(code, message);
        }
        if (data is null)
        {
            var text = ContentText(result);
            data = new JsonObject { ["text"] = text };
        }
        return CoaxCommandResult.Success(data.DeepClone());
    }

    private static string ContentText(JsonObject result)
    {
        if (result["content"] is not JsonArray blocks) return "";
        foreach (var block in blocks)
            if (block?["type"]?.GetValue<string>() == "text")
                return block["text"]?.GetValue<string>() ?? "";
        return "";
    }

    private string LastError()
    {
        string stderr;
        lock (_stderr) stderr = _stderr.ToString().Trim();
        var detail = string.IsNullOrEmpty(stderr) ? "" : "；stderr: " + stderr.Split('\n').LastOrDefault()?.Trim();
        return (_startError ?? "邮箱服务不可用") + detail;
    }

    private static string? ResolveExe()
    {
        if (Environment.GetEnvironmentVariable("COAX_MAIL_SERVICE_EXE") is { Length: > 0 } custom &&
            File.Exists(custom))
            return custom;

        var local = Path.Combine(AppContext.BaseDirectory, "Coax.MailService.exe");
        if (File.Exists(local)) return local;

        // 开发布局：desktop\Coax.Desktop\bin\<cfg>\net10.0\ → desktop\Coax.MailService\bin\<cfg>\net10.0\
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        var config = baseDir.Parent?.Name ?? "Release";
        foreach (var cfg in new[] { config, "Release", "Debug" })
        {
            var candidate = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..",
                "Coax.MailService", "bin", cfg, "net10.0", "Coax.MailService.exe"));
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private void Stop()
    {
        try { _stdin?.Dispose(); } catch (Exception) { /* 已关闭 */ }
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        }
        catch (Exception) { /* 已退出 */ }
        try { _process?.Dispose(); } catch (Exception) { /* 已释放 */ }
        _stdin = null;
        _process = null;
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}
