using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// 宿主工具桥（plan §4.3 / §11-2）：loopback HTTP + Bearer token，
/// 契约对齐 ChatACP 的 <c>~/.chatacp/host-bridge.json</c>（<c>version / url / token / pid / updatedAt</c>），
/// 路由为 <c>POST /call</c>，body <c>{name, arguments}</c>。
///
/// 文件与终端工具复用 ACP 反向桥的同一套实现（<see cref="GrokFsBridge"/> 的写管线与
/// <see cref="GrokTerminalBridge"/>），因此宿主工具与 Grok 自带工具走同一条写守卫 / 快照链路。
/// <c>get_errors</c> 按决策 §11-2 不挂 LSP，返回空诊断集并在返回体标注。
/// </summary>
public sealed class HostToolBridge : IAsyncDisposable
{
    private const int DefaultTimeoutMs = 120_000;

    private static readonly string[] FileTools =
        ["read_file", "list_dir", "create_directory", "file_search", "grep_search", "get_errors", "write_file"];

    private static readonly string[] TerminalTools =
        ["run_terminal", "terminal_create", "terminal_wait_for_exit", "terminal_output",
         "kill_terminal", "release_terminal", "terminal_snapshot", "terminal_history",
         "terminal_selection", "terminal_last_command", "terminal_cwd"];

    /// <summary>宿主工具对 agent 单次返回的输出上限（run_terminal stdout+stderr 合计）。</summary>
    private const int RunTerminalOutputLimitBytes = 1024 * 1024;

    private readonly Func<GrokSession?> _session;
    private readonly string _cwd;
    private readonly Action<string>? _log;
    private readonly AgentTerminals? _terminals;
    private readonly string? _workspaceId;
    private readonly string? _workspaceName;
    private readonly Func<string?, int, bool, CancellationToken, Task<JsonObject>>? _readTerminal;
    private readonly Func<string?, int, CancellationToken, Task<JsonObject>>? _readTerminalHistory;
    private readonly Func<string?, CancellationToken, Task<JsonObject>>? _readTerminalContext;
    private CancellationTokenSource _cts = new();
    private HttpListener? _listener;
    private Task? _loop;
    private bool _exitHooked;

    public HostToolBridge(Func<GrokSession?> session, string cwd, Action<string>? log = null,
        AgentTerminals? terminals = null,
        string? workspaceId = null,
        string? workspaceName = null,
        Func<string?, int, bool, CancellationToken, Task<JsonObject>>? readTerminal = null,
        Func<string?, int, CancellationToken, Task<JsonObject>>? readTerminalHistory = null,
        Func<string?, CancellationToken, Task<JsonObject>>? readTerminalContext = null)
    {
        _session = session;
        _cwd = cwd;
        _log = log;
        _terminals = terminals;
        _workspaceId = workspaceId;
        _workspaceName = workspaceName;
        _readTerminal = readTerminal;
        _readTerminalHistory = readTerminalHistory;
        _readTerminalContext = readTerminalContext;
    }

    /// <summary>
    /// agent 可读取当前终端（P3，默认开）。关闭后 <c>terminal_snapshot</c> 不再出现在
    /// <see cref="EffectiveToolNames"/> 里，<c>/health</c> 与分发一起拒绝。
    /// </summary>
    public bool TerminalSnapshotEnabled { get; set; } = true;

    /// <summary>OSC 133 命令历史（P4，默认关）。关闭时不注入 shell 集成、不广告也不接受工具。</summary>
    public bool TerminalHistoryEnabled { get; set; }


    /// <summary>与 ChatACP 扩展共用的清单路径。</summary>
    public static string SharedConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp", "host-bridge.json");

    /// <summary>共用路径被别的存活进程占用时退到这里的专用清单。</summary>
    public static string PrivateConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp", "host-bridge.coax.json");

    /// <summary>本次实际写入的清单路径（可能是共用路径，也可能是专用路径）。</summary>
    public string ConfigPath { get; private set; } = SharedConfigPath;

    public string Url { get; private set; } = "";

    public string Token { get; private set; } = "";

    public bool Running => _listener?.IsListening == true;

    /// <summary>工具名清单（白名单全集，供自检与设置事实表复用）。</summary>
    public static IReadOnlyList<string> ToolNames => [.. FileTools, .. TerminalTools];

    /// <summary>本次实例实际广告 / 接受的工具：受「agent 可读取当前终端」与 P4 开关约束。</summary>
    public IReadOnlyList<string> EffectiveToolNames
    {
        get
        {
            if (TerminalSnapshotEnabled && TerminalHistoryEnabled) return ToolNames;
            var names = new List<string>(ToolNames.Count);
            foreach (var name in ToolNames)
            {
                if (name == "terminal_snapshot" && !TerminalSnapshotEnabled) continue;
                if (name == "terminal_history" && !TerminalHistoryEnabled) continue;
                // R8 上下文三件套跟随「agent 读终端」开关；最近命令还需命令历史。
                if (name is "terminal_selection" or "terminal_cwd" && !TerminalSnapshotEnabled) continue;
                if (name == "terminal_last_command" && (!TerminalSnapshotEnabled || !TerminalHistoryEnabled)) continue;
                names.Add(name);
            }
            return names;
        }
    }


    public void Start()
    {
        if (Running) return;
        // 关掉最后一个 agent 会停监听；再次起 agent 时换一个新的取消源，循环才能重新跑。
        if (_cts.IsCancellationRequested)
        {
            _cts.Dispose();
            _cts = new CancellationTokenSource();
        }
        Token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var port = FreePort();
        Url = $"http://127.0.0.1:{port}";
        _listener = new HttpListener();
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        WriteConfig();
        // 进程退出时清掉清单：agent 不应拿到已失效的端口。
        if (!_exitHooked)
        {
            _exitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveConfigIfOurs();
        }
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log?.Invoke($"宿主工具桥 {Url}（{EffectiveToolNames.Count} 个工具，token 已写入 {ConfigPath}）");
    }

    /// <summary>进程退出或重启时清掉清单文件，避免 agent 拿到过期端口。</summary>
    public async Task StopAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _listener?.Stop(); } catch { /* 已停止 */ }
        // Stop() 只停循环，http.sys 的前缀注册要 Close() 才释放；
        // 只 Stop 的话端口还会接受连接然后挂住（TCP 通、无响应），读作「服务没停」。
        try { _listener?.Close(); } catch { /* 已释放 */ }
        _listener = null;
        RemoveConfigIfOurs();
        if (_loop is not null) await Task.WhenAny(_loop, Task.Delay(1000)).ConfigureAwait(false);
    }

    private void RemoveConfigIfOurs()
    {
        try
        {
            if (File.Exists(ConfigPath) && ReadPid(ConfigPath) == Environment.ProcessId) File.Delete(ConfigPath);
        }
        catch (IOException) { /* 删不掉就留着，pid 校验会兜住 */ }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    // ─────────────────────────── HTTP ───────────────────────────

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is HttpListener l && l.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await l.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) { return; }

            _ = Task.Run(async () =>
            {
                try { await HandleAsync(ctx, ct).ConfigureAwait(false); }
                catch (Exception ex) { await ReplyAsync(ctx, 500, new JsonObject { ["error"] = ex.Message }).ConfigureAwait(false); }
            }, CancellationToken.None);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var path = ctx.Request.Url?.AbsolutePath ?? "/";
        if (path is "/health" or "/")
        {
            await ReplyAsync(ctx, 200, new JsonObject
            {
                ["ok"] = true,
                ["pid"] = Environment.ProcessId,
                ["tools"] = new JsonArray(EffectiveToolNames.Select(t => (JsonNode?)t).ToArray()),
            }).ConfigureAwait(false);
            return;
        }

        if (path != "/call" || !string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync(ctx, 404, new JsonObject { ["error"] = "not found" }).ConfigureAwait(false);
            return;
        }

        if (!Authorized(ctx.Request))
        {
            await ReplyAsync(ctx, 401, new JsonObject { ["error"] = "unauthorized" }).ConfigureAwait(false);
            return;
        }

        var body = await ReadBodyAsync(ctx.Request, ct).ConfigureAwait(false);
        var node = JsonNode.Parse(body) as JsonObject;
        var name = node?["name"]?.GetValue<string>() ?? "";
        var arguments = node?["arguments"] as JsonObject ?? [];
        if (name.Length == 0)
        {
            await ReplyAsync(ctx, 400, new JsonObject { ["error"] = "missing name" }).ConfigureAwait(false);
            return;
        }

        try
        {
            var result = await DispatchAsync(name, arguments, ct).ConfigureAwait(false);
            _log?.Invoke($"[bridge] {name} ok");
            await ReplyAsync(ctx, 200, result).ConfigureAwait(false);
        }
        catch (AcpException ex)
        {
            _log?.Invoke($"[bridge] {name} 失败：{ex.Code ?? "error"} {ex.Message}");
            await ReplyAsync(ctx, 200, new JsonObject
            {
                ["error"] = ex.Message,
                ["code"] = ex.Code,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[bridge] {name} 异常：{ex.Message}");
            await ReplyAsync(ctx, 200, new JsonObject { ["error"] = ex.Message }).ConfigureAwait(false);
        }
    }

    private bool Authorized(HttpListenerRequest request)
    {
        var header = request.Headers["Authorization"];
        if (string.IsNullOrEmpty(header)) return false;
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        return TokenGuard.Matches(header[prefix.Length..].Trim(), Token);
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    private static async Task ReplyAsync(HttpListenerContext ctx, int status, JsonObject payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        try
        {
            await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception) { /* 客户端提前断开 */ }
        finally { ctx.Response.Close(); }
    }

    // ─────────────────────────── 工具分发 ───────────────────────────

    /// <summary>白名单分发；未知工具直接拒绝（对齐「越权工具被拒」的验收项）。</summary>
    public async Task<JsonObject> DispatchAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        if (!EffectiveToolNames.Contains(name, StringComparer.Ordinal))
            throw new AcpException($"tool not in host bridge whitelist: {name}", "TOOL_NOT_ALLOWED", -32601);

        return name switch
        {
            "read_file" => ReadFile(arguments),
            "list_dir" => ListDir(arguments),
            "create_directory" => CreateDirectory(arguments),
            "file_search" => FileSearch(arguments),
            "grep_search" => GrepSearch(arguments),
            "get_errors" => GetErrors(),
            "write_file" => await WriteFileAsync(arguments).ConfigureAwait(false),
            "run_terminal" => await RunTerminalAsync(arguments, ct).ConfigureAwait(false),
            "terminal_snapshot" => await TerminalSnapshotAsync(arguments, ct).ConfigureAwait(false),
            "terminal_history" => await TerminalHistoryAsync(arguments, ct).ConfigureAwait(false),
            "terminal_selection" => await TerminalContextAsync(arguments, "selection", ct).ConfigureAwait(false),
            "terminal_last_command" => await TerminalContextAsync(arguments, "lastCommand", ct).ConfigureAwait(false),
            "terminal_cwd" => await TerminalContextAsync(arguments, "cwd", ct).ConfigureAwait(false),
            _ => await TerminalAsync(name, arguments, ct).ConfigureAwait(false),
        };
    }

    private GrokFsBridge Fs => _session()?.FsBridge
        ?? throw new AcpException("会话未就绪：文件桥不可用", "SESSION_NOT_READY");

    private JsonObject ReadFile(JsonObject a)
    {
        var path = Str(a, "path") ?? Str(a, "file_path")
            ?? throw new AcpException("read_file: missing path", "BAD_ARGUMENT");
        var read = Fs.Read(path, Int(a, "line"), Int(a, "limit"));
        // 桥契约返回文本：图片仍走 data URL（view_image 的 MCP 面复用同一实现）。
        return new JsonObject { ["content"] = read["content"]?.GetValue<string>() ?? "" };
    }

    private JsonObject ListDir(JsonObject a)
    {
        var abs = Resolve(Str(a, "path") ?? ".");
        if (!Directory.Exists(abs)) throw new AcpException($"cannot list {abs}: no such directory", "NOT_FOUND");
        var entries = new JsonArray();
        foreach (var dir in Directory.EnumerateDirectories(abs).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            entries.AddNode((JsonNode)new JsonObject { ["name"] = Path.GetFileName(dir), ["path"] = dir, ["type"] = "directory" });
        foreach (var file in Directory.EnumerateFiles(abs).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            entries.AddNode((JsonNode)new JsonObject
            {
                ["name"] = Path.GetFileName(file),
                ["path"] = file,
                ["type"] = "file",
                ["size"] = new FileInfo(file).Length,
            });
        return new JsonObject { ["path"] = abs, ["entries"] = entries };
    }

    private JsonObject CreateDirectory(JsonObject a)
    {
        var abs = Resolve(Str(a, "path") ?? throw new AcpException("create_directory: missing path", "BAD_ARGUMENT"));
        Directory.CreateDirectory(abs);
        _log?.Invoke($"[bridge] create_directory {abs}");
        return new JsonObject { ["ok"] = true, ["path"] = abs };
    }

    /// <summary>
    /// 文件名搜索：按 <c>name</c>（glob）过滤，<c>path</c> 限定根。
    /// 自研扫描器（不依赖 ripgrep / Node），跳过 .git / bin / obj / node_modules。
    /// </summary>
    private JsonObject FileSearch(JsonObject a)
    {
        var pattern = Str(a, "query") ?? Str(a, "pattern") ?? "*";
        var root = Resolve(Str(a, "path") ?? ".");
        var max = Int(a, "maxResults") ?? 200;
        var hits = new JsonArray();
        foreach (var file in Walk(root))
        {
            var name = Path.GetFileName(file);
            if (!GlobMatch(pattern, name)) continue;
            hits.AddValue(file);
            if (hits.Count >= max) break;
        }
        return new JsonObject { ["pattern"] = pattern, ["root"] = root, ["matches"] = hits };
    }

    /// <summary>内容搜索：正则或字面量，返回 <c>path / line / text</c> 三元组。</summary>
    private JsonObject GrepSearch(JsonObject a)
    {
        var needle = Str(a, "query") ?? Str(a, "pattern")
            ?? throw new AcpException("grep_search: missing query", "BAD_ARGUMENT");
        var root = Resolve(Str(a, "path") ?? ".");
        var max = Int(a, "maxResults") ?? 200;
        var caseSensitive = a["caseSensitive"]?.GetValue<bool>() ?? false;
        var include = Str(a, "include");
        Regex regex;
        try
        {
            regex = new Regex(needle, RegexOptions.Compiled |
                (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase));
        }
        catch (ArgumentException)
        {
            regex = new Regex(Regex.Escape(needle), RegexOptions.Compiled |
                (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase));
        }

        var matches = new JsonArray();
        foreach (var file in Walk(root))
        {
            if (include is { Length: > 0 } && !GlobMatch(include, Path.GetFileName(file))) continue;
            string[] lines;
            try { lines = File.ReadAllLines(file); }
            catch (IOException) { continue; }
            for (var i = 0; i < lines.Length; i++)
            {
                if (!regex.IsMatch(lines[i])) continue;
                matches.AddNode((JsonNode)new JsonObject { ["path"] = file, ["line"] = i + 1, ["text"] = lines[i].Trim() });
                if (matches.Count >= max) break;
            }
            if (matches.Count >= max) break;
        }
        return new JsonObject { ["query"] = needle, ["root"] = root, ["matches"] = matches };
    }

    /// <summary>决策 §11-2：不挂 LSP —— 保留工具面，返回空诊断集并标注不可用。</summary>
    private JsonObject GetErrors() => new()
    {
        ["diagnostics"] = new JsonArray(),
        ["count"] = 0,
        ["note"] = "诊断不可用：Coax 未挂 LSP（决策 §11-2），get_errors 保留工具面并返回空集。",
    };

    private async Task<JsonObject> WriteFileAsync(JsonObject a)
    {
        var path = Str(a, "path") ?? Str(a, "file_path")
            ?? throw new AcpException("write_file: missing path", "BAD_ARGUMENT");
        var content = Str(a, "content") ?? "";
        await Fs.WriteAsync(path, content).ConfigureAwait(false);
        return new JsonObject { ["ok"] = true, ["path"] = WritePipelinePath(path) };
    }

    /// <summary>
    /// 执行一条 shell 命令（设计文档 §5.1）：输出按字符块流式读取（保留原始换行与无换行尾行），
    /// 同时把原文追加到窗口级注册表；stdout+stderr 合计保存上限 1 MB，超限继续排空管道但不再保留，
    /// 返回 JSON 只新增可选的 <c>killed</c> / <c>truncated</c> 字段。
    /// 停止有三条独立来源：用户点「停止」（killed）、超时（timedOut）、HTTP 请求取消（killed）。
    /// </summary>
    private async Task<JsonObject> RunTerminalAsync(JsonObject a, CancellationToken ct)
    {
        var command = Str(a, "command") ?? throw new AcpException("run_terminal: missing command", "BAD_ARGUMENT");
        var cwd = Resolve(Str(a, "cwd") ?? ".");
        var timeout = Int(a, "timeoutMs") ?? DefaultTimeoutMs;

        var handle = _terminals?.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = command,
            Cwd = cwd,
            WorkspaceId = _workspaceId,
            WorkspaceName = _workspaceName,
            // 条目名优先用这条命令的使用描述（ChatACP execute 标签口径）。
            Description = TerminalEntryNaming.DescriptionOf(a),
        });

        using var userStop = new CancellationTokenSource();
        var userStopped = 0;
        handle?.SetStop(() =>
        {
            Interlocked.Exchange(ref userStopped, 1);
            try { userStop.Cancel(); return true; }
            catch (ObjectDisposedException) { return true; /* 已收尾：进程已退出 */ }
        });

        var psi = new ProcessStartInfo
        {
            // 与 ACP 终端桥同一个 shell（Windows=cmd.exe），两条终端路径行为一致。
            FileName = OperatingSystem.IsWindows()
                ? Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe"
                : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? "/d /s /c " + command : "-c " + command,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            handle?.Complete(null, AgentTerminalOutcome.Failed);
            _log?.Invoke($"[bridge] run_terminal 启动失败：{ex.Message} ({command})");
            throw new AcpException("run_terminal 启动失败：" + ex.Message, "START_FAILED");
        }

        var budget = new TerminalOutputBudget(RunTerminalOutputLimitBytes);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outTask = PumpAsync(process.StandardOutput, stdout, handle, budget);
        var errTask = PumpAsync(process.StandardError, stderr, handle, budget);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, userStop.Token);
        if (timeout > 0) timeoutCts.CancelAfter(timeout);

        var canceled = false;
        var killConfirmed = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
            try { process.Kill(true); }
            catch (InvalidOperationException) { /* 已退出：下面按 HasExited 判定 */ }
            catch (Exception ex) { _log?.Invoke($"[bridge] run_terminal 终止失败：{ex.Message}"); }
            // Kill 只表示信号已下发：等真实退出（上限 5 s），再收管道 EOF，最后一行输出不丢。
            try
            {
                using var exitWait = new CancellationTokenSource(5000);
                await process.WaitForExitAsync(exitWait.Token).ConfigureAwait(false);
            }
            catch (Exception) { /* 超时：进程仍活着，下面按「停止失败」收尾 */ }
            try { killConfirmed = process.HasExited; } catch (Exception) { killConfirmed = false; }
        }

        // 管道读循环在进程退出后自然 EOF；极端情况下（句柄未关）限时等待，不把工具调用挂死。
        await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(5000)).ConfigureAwait(false);

        var killedByUser = Volatile.Read(ref userStopped) == 1;
        var canceledByRequest = canceled && !killedByUser && ct.IsCancellationRequested;
        var timedOut = canceled && !killedByUser && !canceledByRequest;
        var stopRequested = killedByUser || canceledByRequest;
        // 「已中止」必须建立在进程真的退出之上：杀不动时如实报失败，不谎报 killed。
        var stopConfirmed = stopRequested && killConfirmed;
        var stopFailed = stopRequested && !killConfirmed;
        int? exitCode = null;
        try { if (process.HasExited) exitCode = process.ExitCode; } catch (Exception) { exitCode = null; }

        var outcome = stopFailed
            ? AgentTerminalOutcome.Failed
            : stopConfirmed
                ? AgentTerminalOutcome.Killed
                : timedOut
                    ? AgentTerminalOutcome.TimedOut
                    : AgentTerminalOutcome.Exited;
        // 中止且已确认退出没有真实退出码：与工具返回的 exitCode=-1 对齐，条带不显示「-」。
        var reportedExit = exitCode ?? (stopConfirmed ? -1 : null);
        handle?.Complete(reportedExit, outcome);

        _log?.Invoke($"[bridge] run_terminal exit={exitCode?.ToString() ?? "-"} killed={stopConfirmed} " +
                     $"stopFailed={stopFailed} timedOut={timedOut} truncated={budget.Truncated} ({command})");
        var result = new JsonObject
        {
            ["command"] = command,
            ["cwd"] = cwd,
            ["exitCode"] = exitCode ?? -1,
            ["timedOut"] = timedOut,
            ["stdout"] = stdout.ToString(),
            ["stderr"] = stderr.ToString(),
        };
        if (stopConfirmed) result["killed"] = true;
        if (stopFailed)
        {
            result["killed"] = false;
            result["killFailed"] = true;
        }
        if (budget.Truncated) result["truncated"] = true;
        return result;
    }

    /// <summary>
    /// 逐块读取一路输出：原文回给 agent（受合计上限约束）并追加到注册表（注册表另有 64 KB 保尾）。
    /// 达到上限后仍继续读，保证子进程不会因管道写满而卡死。
    /// </summary>
    private static async Task PumpAsync(StreamReader reader, StringBuilder sink,
        IAgentTerminalHandle? handle, TerminalOutputBudget budget)
    {
        var buffer = new char[8192];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false)) > 0)
            {
                var chunk = new string(buffer, 0, n);
                handle?.Append(chunk);
                var take = budget.Take(chunk, out var kept);
                if (take > 0) sink.Append(kept, 0, take);
            }
        }
        catch (Exception) { /* 进程被杀时的管道中止 */ }
    }

    /// <summary>宿主工具对 agent 的单次返回上限（stdout+stderr 合计，按 UTF-8 字节计）。</summary>
    private sealed class TerminalOutputBudget(int limitBytes)
    {
        private readonly object _gate = new();
        private int _remaining = Math.Max(0, limitBytes);

        public bool Truncated { get; private set; }

        /// <summary>返回可保留的字符数，<paramref name="kept"/> 为按 UTF-8 字节边界截好的前缀。</summary>
        public int Take(string chunk, out string kept)
        {
            kept = chunk;
            lock (_gate)
            {
                if (_remaining <= 0)
                {
                    if (chunk.Length > 0) Truncated = true;
                    kept = "";
                    return 0;
                }
                var bytes = Encoding.UTF8.GetByteCount(chunk);
                if (bytes <= _remaining)
                {
                    _remaining -= bytes;
                    return chunk.Length;
                }
                var chars = Utf8PrefixChars(chunk, _remaining);
                if (chars < chunk.Length) Truncated = true;
                kept = chunk[..chars];
                _remaining = 0;
                return chars;
            }
        }

        private static int Utf8PrefixChars(string text, int maxBytes)
        {
            var used = 0;
            var i = 0;
            while (i < text.Length)
            {
                var step = i + 1 < text.Length && char.IsSurrogatePair(text[i], text[i + 1]) ? 2 : 1;
                var size = Encoding.UTF8.GetByteCount(text.AsSpan(i, step));
                if (used + size > maxBytes) break;
                used += size;
                i += step;
            }
            return i;
        }
    }

    /// <summary>
    /// <c>terminal_snapshot</c>（设计文档 §8.1）：读当前 / 指定用户终端页签的文本快照。
    /// 读取委托由工作区运行时提供（闭包绑定该工作区的 Terminal 集合，并封送到 UI 线程）；
    /// 桥本身不引用任何 UI 类型。
    /// </summary>
    private async Task<JsonObject> TerminalSnapshotAsync(JsonObject a, CancellationToken ct)
    {
        var read = _readTerminal
            ?? throw new AcpException("会话未就绪：终端快照不可用", "SESSION_NOT_READY");
        var tabId = Str(a, "tabId");
        var maxLines = Int(a, "maxLines") ?? 200;
        maxLines = Math.Clamp(maxLines, 1, 2000);
        var includeScrollback = a["includeScrollback"]?.GetValue<bool>() ?? true;
        var result = await read(tabId, maxLines, includeScrollback, ct).ConfigureAwait(false);
        if (result["error"] is not null) throw new AcpException(
            result["error"]!.GetValue<string>(), result["code"]?.GetValue<string>() ?? "NO_TERMINAL");
        return result;
    }

    /// <summary><c>terminal_history</c>（P4）：结构化命令历史；开关关闭时白名单已拒绝。</summary>
    private async Task<JsonObject> TerminalHistoryAsync(JsonObject a, CancellationToken ct)
    {
        var read = _readTerminalHistory
            ?? throw new AcpException("终端历史不可用（shell 集成未启用）", "TOOL_NOT_ALLOWED");
        var tabId = Str(a, "tabId");
        var max = Math.Clamp(Int(a, "maxCommands") ?? 50, 1, 200);
        return await read(tabId, max, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// R8 上下文三件套：<c>terminal_selection</c> / <c>terminal_last_command</c> / <c>terminal_cwd</c>。
    /// 共用一次 UI 线程读取，按 <paramref name="field"/> 只回一项，避免把整段输出塞进上下文。
    /// </summary>
    private async Task<JsonObject> TerminalContextAsync(JsonObject a, string field, CancellationToken ct)
    {
        var read = _readTerminalContext
            ?? throw new AcpException("会话未就绪：终端上下文不可用", "SESSION_NOT_READY");
        var result = await read(Str(a, "tabId"), ct).ConfigureAwait(false);
        if (result["error"] is not null) throw new AcpException(
            result["error"]!.GetValue<string>(), result["code"]?.GetValue<string>() ?? "NO_TERMINAL");
        var reply = new JsonObject
        {
            ["tabId"] = result["tabId"]?.DeepClone(),
            ["title"] = result["title"]?.DeepClone(),
            ["cwd"] = result["cwd"]?.DeepClone(),
            ["running"] = result["running"]?.DeepClone(),
        };
        switch (field)
        {
            case "selection":
                reply["selection"] = result["selection"]?.DeepClone() ?? "";
                break;
            case "cwd":
                break;
            default:
                reply["historyEnabled"] = result["historyEnabled"]?.DeepClone() ?? false;
                reply["lastCommand"] = result["lastCommand"]?.DeepClone();
                reply["exitCode"] = result["exitCode"]?.DeepClone();
                reply["output"] = result["lastOutput"]?.DeepClone() ?? "";
                reply["outputTruncated"] = result["lastOutputTruncated"]?.DeepClone() ?? false;
                break;
        }
        return reply;
    }

    /// <summary>
    /// <c>terminal_*</c> 六件套直接复用 ACP 的终端桥（同一批终端 id 空间），
    /// 方法名按白名单映射到 ACP 方法（create/wait_for_exit/output/kill/release）。
    /// </summary>
    private async Task<JsonObject> TerminalAsync(string name, JsonObject arguments, CancellationToken ct)
    {
        var terminal = _session()?.TerminalBridge
            ?? throw new AcpException("会话未就绪：终端桥不可用", "SESSION_NOT_READY");
        var method = name switch
        {
            "terminal_create" => "terminal/create",
            "terminal_wait_for_exit" => "terminal/wait_for_exit",
            "terminal_output" => "terminal/output",
            "kill_terminal" => "terminal/kill",
            "release_terminal" => "terminal/release",
            _ => throw new AcpException($"unknown terminal tool: {name}", "TOOL_NOT_ALLOWED", -32601),
        };
        var args = arguments.DeepClone() as JsonObject ?? [];
        if (method == "terminal/create" && Str(args, "cwd") is null) args["cwd"] = _cwd;
        return await terminal.HandleAsync(method, args, ct).ConfigureAwait(false);
    }

    // ─────────────────────────── 小工具 ───────────────────────────

    private string Resolve(string path) => WritePipeline.ResolveAbsolute(path, _cwd);

    private string WritePipelinePath(string path) => Resolve(path);

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static readonly string[] SkipDirs = [".git", "bin", "obj", "node_modules", ".vs", "dist"];

    private static IEnumerable<string> Walk(string root, int depth = 0)
    {
        if (depth > 12 || !Directory.Exists(root)) yield break;
        IEnumerable<string> files;
        IEnumerable<string> dirs;
        try
        {
            files = Directory.EnumerateFiles(root);
            dirs = Directory.EnumerateDirectories(root);
        }
        catch (UnauthorizedAccessException) { yield break; }

        foreach (var f in files) yield return f;
        foreach (var d in dirs)
        {
            if (SkipDirs.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var f in Walk(d, depth + 1)) yield return f;
        }
    }

    /// <summary>极简 glob：支持 <c>*</c> / <c>?</c>，大小写不敏感。</summary>
    private static bool GlobMatch(string pattern, string name)
    {
        if (pattern is "*" or "") return true;
        var regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(name, regex, RegexOptions.IgnoreCase);
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private void WriteConfig()
    {
        // 共用清单可能属于另一个存活的宿主（如 VS Code 的 ChatACP 扩展）：
        // 那种情况下不抢占共用文件，改写专用清单。
        var holder = ReadPid(SharedConfigPath);
        ConfigPath = holder is int pid && pid != Environment.ProcessId && IsAlive(pid)
            ? PrivateConfigPath
            : SharedConfigPath;

        var dir = Path.GetDirectoryName(ConfigPath)!;
        Directory.CreateDirectory(dir);
        var payload = new JsonObject
        {
            ["version"] = 1,
            ["url"] = Url,
            ["token"] = Token,
            ["pid"] = Environment.ProcessId,
            ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        File.WriteAllText(ConfigPath, payload.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
        }));
    }

    private static bool IsAlive(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (Exception) { return false; }
    }

    private static int? ReadPid(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            return node?["pid"]?.GetValue<int>();
        }
        catch (Exception) { return null; }
    }
}
