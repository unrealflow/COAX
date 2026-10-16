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
         "kill_terminal", "release_terminal"];

    private readonly Func<GrokSession?> _session;
    private readonly string _cwd;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private HttpListener? _listener;
    private Task? _loop;

    public HostToolBridge(Func<GrokSession?> session, string cwd, Action<string>? log = null)
    {
        _session = session;
        _cwd = cwd;
        _log = log;
    }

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

    /// <summary>工具名清单（白名单，供自检与 MCP 端点复用）。</summary>
    public static IReadOnlyList<string> ToolNames => [.. FileTools, .. TerminalTools];

    public void Start()
    {
        if (Running) return;
        Token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var port = FreePort();
        Url = $"http://127.0.0.1:{port}";
        _listener = new HttpListener();
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        WriteConfig();
        // 进程退出时清掉清单：agent 不应拿到已失效的端口。
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveConfigIfOurs();
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log?.Invoke($"宿主工具桥 {Url}（{ToolNames.Count} 个工具，token 已写入 {ConfigPath}）");
    }

    /// <summary>进程退出或重启时清掉清单文件，避免 agent 拿到过期端口。</summary>
    public async Task StopAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _listener?.Stop(); } catch { /* 已停止 */ }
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
                ["tools"] = new JsonArray(ToolNames.Select(t => (JsonNode?)t).ToArray()),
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
        return string.Equals(header[prefix.Length..].Trim(), Token, StringComparison.Ordinal);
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
        if (!ToolNames.Contains(name, StringComparer.Ordinal))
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
            entries.Add(new JsonObject { ["name"] = Path.GetFileName(dir), ["path"] = dir, ["type"] = "directory" });
        foreach (var file in Directory.EnumerateFiles(abs).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            entries.Add(new JsonObject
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
            hits.Add(file);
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
                matches.Add(new JsonObject { ["path"] = file, ["line"] = i + 1, ["text"] = lines[i].Trim() });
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

    private async Task<JsonObject> RunTerminalAsync(JsonObject a, CancellationToken ct)
    {
        var command = Str(a, "command") ?? throw new AcpException("run_terminal: missing command", "BAD_ARGUMENT");
        var cwd = Resolve(Str(a, "cwd") ?? ".");
        var timeout = Int(a, "timeoutMs") ?? DefaultTimeoutMs;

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
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var exited = true;
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            exited = false;
            try { process.Kill(true); } catch (Exception) { /* 已退出 */ }
        }

        var outText = await SafeAsync(stdout).ConfigureAwait(false);
        var errText = await SafeAsync(stderr).ConfigureAwait(false);
        _log?.Invoke($"[bridge] run_terminal exit={process.ExitCode} timedOut={!exited} ({command})");
        return new JsonObject
        {
            ["command"] = command,
            ["cwd"] = cwd,
            ["exitCode"] = exited ? process.ExitCode : -1,
            ["timedOut"] = !exited,
            ["stdout"] = outText,
            ["stderr"] = errText,
        };
    }

    private static async Task<string> SafeAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch (Exception) { return ""; }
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
