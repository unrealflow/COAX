using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;
using SkiaSharp;

namespace Coax.Desktop.Services;

/// <summary>
/// 浏览器工具（plan §4.5）：起 Edge/Chrome <c>--remote-debugging-port</c>，再用 CDP over WebSocket
/// 做导航 / 截图 / 取文本 / 关闭。连接的是浏览器级 WebSocket（<c>/json/version</c> 的
/// <c>webSocketDebuggerUrl</c>），通过 <c>Target.attachToTarget(flatten)</c> 拿到 page 会话后再发 Page/Runtime 命令。
///
/// 用户数据目录迁到 <c>%LOCALAPPDATA%/Coax/browser-profile/&lt;工作区哈希&gt;</c>（B1-3 / S-06），
/// 不落进工作区；截图缺省落该目录下的 <c>shots</c>，并受 <see cref="WorkspacePolicy"/> 约束。
/// 只管理自己启起的浏览器进程；全部异常在返回体里消化，不向调用方抛出。
/// </summary>
public sealed class BrowserCdp : IAsyncDisposable
{
    private const int CdpTimeoutMs = 20_000;
    private const int StartupPollCount = 40;
    private const int StartupPollDelayMs = 250;
    internal const int MaxFrameBytes = 64 * 1024 * 1024;
    internal const int MaxDrainChars = 64 * 1024;

    private readonly string _cwd;
    private readonly Action<string>? _log;
    private readonly object _pendingGate = new();
    private readonly Dictionary<int, TaskCompletionSource<JsonObject>> _pending = [];
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private Process? _proc;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receive;
    private string? _sessionId;
    private string _wsUrl = "";
    private string _browserPath = "";
    private int _port;
    private int _nextId;

    public BrowserCdp(string cwd, Action<string>? log = null)
    {
        _cwd = cwd;
        _log = log;
    }

    /// <summary>浏览器 profile 根目录（B1-3 / S-06）：在 <c>%LOCALAPPDATA%/Coax/browser-profile/&lt;工作区键&gt;</c>。</summary>
    internal string ProfileDir => ResolveProfileDir(_cwd);

    internal static string ResolveProfileDir(string cwd, string? localAppData = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(localAppData)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppData;
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "Coax", "browser-profile", WorkspaceKey(cwd));
    }

    /// <summary>工作区键：cwd 规范化后的 SHA-256 前 16 位十六进制。</summary>
    internal static string WorkspaceKey(string cwd)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(cwd)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (OperatingSystem.IsWindows()) normalized = normalized.ToLowerInvariant();
        }
        catch (Exception)
        {
            normalized = cwd ?? "";
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16].ToLowerInvariant();
    }

    /// <summary>启动参数（B1-3 / S-06）：移除 <c>--remote-allow-origins=*</c>，profile 指向工作区外目录。</summary>
    internal static IReadOnlyList<string> BuildLaunchArguments(string profileDir, int port) =>
    [
        "--headless=new",
        "--disable-gpu",
        "--no-first-run",
        "--no-default-browser-check",
        $"--remote-debugging-port={port}",
        $"--user-data-dir={profileDir}",
        "about:blank",
    ];

    /// <summary>是否已有可用会话（WebSocket 处于 Open）。</summary>
    public bool Running => _ws is { State: WebSocketState.Open };

    /// <summary>探测 Edge / Chrome 可执行文件（标准安装路径 + PATH），找不到返回 null。</summary>
    public static string? FindBrowser()
    {
        var candidates = new List<string>
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\Edge\Application\msedge.exe"),
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Google\Chrome\Application\chrome.exe"),
            "/usr/bin/microsoft-edge",
            "/usr/bin/google-chrome",
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser",
            "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
            "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
        };
        foreach (var path in candidates)
        {
            try { if (File.Exists(path)) return path; }
            catch (Exception) { /* 忽略非法路径 */ }
        }

        string[] names = OperatingSystem.IsWindows()
            ? ["msedge.exe", "chrome.exe"]
            : ["microsoft-edge", "google-chrome", "chromium", "chromium-browser"];
        var separator = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), name);
                    if (File.Exists(full)) return full;
                }
                catch (Exception) { /* 忽略非法 PATH 段 */ }
            }
        }
        return null;
    }

    /// <summary>args: { action: "launch"|"navigate"|"screenshot"|"text"|"close", url, path, fullPage, waitMs }。</summary>
    public async Task<JsonObject> RunAsync(JsonObject args, CancellationToken ct = default)
    {
        try
        {
            var action = (Str(args, "action") ?? "launch").ToLowerInvariant();
            return action switch
            {
                "launch" => await LaunchAsync(ct).ConfigureAwait(false),
                "navigate" => await NavigateAsync(args, ct).ConfigureAwait(false),
                "screenshot" => await ScreenshotAsync(args, ct).ConfigureAwait(false),
                "text" => await TextAsync(args, ct).ConfigureAwait(false),
                "close" => await CloseAsync().ConfigureAwait(false),
                _ => Err("bad-action", $"未知 browser action：{action}（可选 launch / navigate / screenshot / text / close）"),
            };
        }
        catch (OperationCanceledException)
        {
            return Err("canceled", "浏览器操作已取消");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[browser] 异常：{ex.Message}");
            return Err("internal-error", ex.Message);
        }
    }

    // ─────────────────────────── 动作 ───────────────────────────

    private async Task<JsonObject> LaunchAsync(CancellationToken ct)
    {
        if (Running) return SessionInfo();

        var browser = FindBrowser();
        if (browser is null) return Err("browser-not-found", "未找到 msedge.exe / chrome.exe");

        var port = FreePort();
        var profile = ProfileDir;
        try { Directory.CreateDirectory(profile); }
        catch (Exception ex) { return Err("profile-failed", "无法创建浏览器用户目录：" + ex.Message); }

        var psi = new ProcessStartInfo
        {
            FileName = browser,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var flag in BuildLaunchArguments(profile, port)) psi.ArgumentList.Add(flag);

        try
        {
            _proc = Process.Start(psi);
            if (_proc is null) return Err("browser-launch-failed", "浏览器进程启动失败");
        }
        catch (Exception ex)
        {
            return Err("browser-launch-failed", "浏览器进程启动失败：" + ex.Message);
        }

        // 抽干管道，避免子进程写满缓冲区阻塞；按固定块读取并丢弃，不在内存里累计整段输出。
        _ = DrainAsync(_proc.StandardOutput, message => _log?.Invoke(message));
        _ = DrainAsync(_proc.StandardError, message => _log?.Invoke(message));

        var versionWs = await WaitForVersionAsync(port, ct).ConfigureAwait(false);
        if (versionWs is null)
        {
            await DisposeSessionAsync().ConfigureAwait(false);
            return Err("browser-launch-failed", $"浏览器未在预期时间内暴露 CDP 端口 {port}");
        }

        _port = port;
        _wsUrl = versionWs;
        _browserPath = browser;
        try
        {
            await ConnectAsync(versionWs, ct).ConfigureAwait(false);
            await AttachPageAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DisposeSessionAsync().ConfigureAwait(false);
            return Err("cdp-connect-failed", "CDP 连接失败：" + ex.Message);
        }

        _log?.Invoke($"[browser] 已启动 {Path.GetFileName(browser)} pid={_proc.Id} port={port}");
        return SessionInfo();
    }

    private JsonObject SessionInfo() => new()
    {
        ["ok"] = true,
        ["pid"] = _proc?.Id ?? 0,
        ["port"] = _port,
        ["wsUrl"] = _wsUrl,
        ["browser"] = _browserPath,
    };

    private async Task<JsonObject> NavigateAsync(JsonObject args, CancellationToken ct)
    {
        var url = Str(args, "url");
        if (url is null) return Err("bad-argument", "navigate 需要 url 参数");
        if (await EnsureRunningAsync(ct).ConfigureAwait(false) is { } failure) return failure;

        await SendAsync("Page.navigate", new JsonObject { ["url"] = url }, _sessionId, ct).ConfigureAwait(false);
        await WaitForLoadAsync(args, ct).ConfigureAwait(false);
        var info = await PageInfoAsync(ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["url"] = info.Url,
            ["title"] = info.Title,
            ["status"] = info.Status,
        };
    }

    private async Task<JsonObject> TextAsync(JsonObject args, CancellationToken ct)
    {
        if (await EnsureRunningAsync(ct).ConfigureAwait(false) is { } failure) return failure;
        if (Str(args, "url") is { } url)
        {
            await SendAsync("Page.navigate", new JsonObject { ["url"] = url }, _sessionId, ct).ConfigureAwait(false);
            await WaitForLoadAsync(args, ct).ConfigureAwait(false);
        }
        var info = await PageInfoAsync(ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["url"] = info.Url,
            ["title"] = info.Title,
            ["text"] = info.Text,
        };
    }

    private async Task<JsonObject> ScreenshotAsync(JsonObject args, CancellationToken ct)
    {
        if (await EnsureRunningAsync(ct).ConfigureAwait(false) is { } failure) return failure;
        if (Str(args, "url") is { } url)
        {
            await SendAsync("Page.navigate", new JsonObject { ["url"] = url }, _sessionId, ct).ConfigureAwait(false);
            await WaitForLoadAsync(args, ct).ConfigureAwait(false);
        }

        var fullPage = args["fullPage"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        var resp = await SendAsync("Page.captureScreenshot",
            new JsonObject { ["format"] = "png", ["captureBeyondViewport"] = fullPage }, _sessionId, ct)
            .ConfigureAwait(false);
        var base64 = resp["data"]?.GetValue<string>();
        if (base64 is null) return Err("screenshot-failed", "CDP 未返回截图数据");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (Exception ex) { return Err("screenshot-failed", "截图 base64 解码失败：" + ex.Message); }

        string target;
        var requestedPath = Str(args, "path");
        try { target = ResolveOutPath(requestedPath); }
        catch (Exception ex) { return Err("path-escape", "截图路径不能逃出工作区：" + ex.Message); }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
        }
        catch (Exception ex) { return Err("screenshot-failed", "写入截图失败：" + ex.Message); }

        var width = 0;
        var height = 0;
        using (var bmp = SKBitmap.Decode(bytes))
        {
            if (bmp is not null) { width = bmp.Width; height = bmp.Height; }
        }
        _log?.Invoke($"[browser] 截图 {target} {width}x{height} {bytes.Length}B");
        return BuildScreenshotResult(target, bytes.Length, width, height, requestedPath is null or "");
    }

    /// <summary>P2-11：默认截图目录在工作区外时的响应体说明。</summary>
    internal const string DefaultScreenshotNote =
        "默认截图目录位于工作区外（%LOCALAPPDATA%/Coax/browser-profile/<hash>/shots），" +
        "工作区路径工具会拒绝该路径，请用 view_image 读取；需要工作区内路径请显式传 path";

    internal static JsonObject BuildScreenshotResult(string target, int bytes, int width, int height, bool usedDefaultPath)
    {
        var result = new JsonObject
        {
            ["ok"] = true,
            ["path"] = target,
            ["bytes"] = bytes,
            ["width"] = width,
            ["height"] = height,
        };
        if (usedDefaultPath) result["note"] = DefaultScreenshotNote;
        return result;
    }

    private async Task<JsonObject> CloseAsync()
    {
        await DisposeSessionAsync().ConfigureAwait(false);
        return new JsonObject { ["ok"] = true, ["closed"] = true };
    }

    // ─────────────────────────── 启动 / CDP ───────────────────────────

    private async Task<JsonObject?> EnsureRunningAsync(CancellationToken ct)
    {
        if (Running) return null;
        var launched = await LaunchAsync(ct).ConfigureAwait(false);
        return launched["error"] is null ? null : launched;
    }

    private async Task<string?> WaitForVersionAsync(int port, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var i = 0; i < StartupPollCount && !ct.IsCancellationRequested; i++)
        {
            try
            {
                var text = await http.GetStringAsync($"http://127.0.0.1:{port}/json/version", ct).ConfigureAwait(false);
                var node = JsonNode.Parse(text) as JsonObject;
                if (node?["webSocketDebuggerUrl"]?.GetValue<string>() is { Length: > 0 } ws) return ws;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch (Exception) { /* 端口未就绪，继续轮询 */ }
            await Task.Delay(StartupPollDelayMs, ct).ConfigureAwait(false);
        }
        return null;
    }

    private async Task ConnectAsync(string wsUrl, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
        _ws = ws;
        _cts = new CancellationTokenSource();
        _receive = Task.Run(() => ReceiveLoopAsync(ws, _cts.Token));
    }

    private async Task AttachPageAsync(CancellationToken ct)
    {
        var targets = await SendAsync("Target.getTargets", new JsonObject(), null, ct).ConfigureAwait(false);
        string? targetId = null;
        if (targets["targetInfos"] is JsonArray infos)
        {
            foreach (var info in infos)
            {
                if (info is JsonObject o && o["type"]?.GetValue<string>() == "page")
                {
                    targetId = o["targetId"]?.GetValue<string>();
                    if (targetId is not null) break;
                }
            }
        }
        if (targetId is null)
        {
            var created = await SendAsync("Target.createTarget",
                new JsonObject { ["url"] = "about:blank" }, null, ct).ConfigureAwait(false);
            targetId = created["targetId"]?.GetValue<string>();
        }
        if (targetId is null)
        {
            _log?.Invoke("[browser] 未找到可附加的 page target");
            return;
        }

        var attach = await SendAsync("Target.attachToTarget",
            new JsonObject { ["targetId"] = targetId, ["flatten"] = true }, null, ct).ConfigureAwait(false);
        _sessionId = attach["sessionId"]?.GetValue<string>();
        if (_sessionId is null) _log?.Invoke("[browser] Target.attachToTarget 未返回 sessionId");
    }

    private async Task<JsonObject> SendAsync(string method, JsonObject? prms, string? sessionId, CancellationToken ct)
    {
        var ws = _ws ?? throw new InvalidOperationException("CDP 未连接");
        var id = Interlocked.Increment(ref _nextId);
        var message = new JsonObject { ["id"] = id, ["method"] = method };
        if (prms is not null) message["params"] = prms;
        if (sessionId is not null) message["sessionId"] = sessionId;

        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingGate) _pending[id] = tcs;

        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(CdpTimeoutMs, ct)).ConfigureAwait(false);
        if (completed != tcs.Task)
        {
            lock (_pendingGate) _pending.Remove(id);
            throw new TimeoutException($"CDP {method} 超时");
        }

        var response = await tcs.Task.ConfigureAwait(false);
        if (response["error"] is JsonObject error)
            throw new InvalidOperationException($"{method}: {error["message"]?.GetValue<string>()}");
        return response["result"] as JsonObject ?? new JsonObject();
    }

    private async Task WaitForLoadAsync(JsonObject args, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                var resp = await SendAsync("Runtime.evaluate",
                    new JsonObject { ["expression"] = "document.readyState", ["returnByValue"] = true },
                    _sessionId, ct).ConfigureAwait(false);
                if (resp["result"]?["value"]?.GetValue<string>() == "complete") break;
            }
            catch (Exception) { break; }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        var waitMs = Int(args, "waitMs") ?? 0;
        if (waitMs > 0) await Task.Delay(waitMs, ct).ConfigureAwait(false);
    }

    private async Task<(string Url, string Title, string Text, int Status)> PageInfoAsync(CancellationToken ct)
    {
        const string expression =
            "JSON.stringify({url:location.href,title:document.title," +
            "text:(document.body?document.body.innerText:'')," +
            "status:((performance.getEntriesByType('navigation')[0]||{}).responseStatus||0)})";
        var resp = await SendAsync("Runtime.evaluate",
            new JsonObject { ["expression"] = expression, ["returnByValue"] = true }, _sessionId, ct)
            .ConfigureAwait(false);
        var raw = resp["result"]?["value"]?.GetValue<string>();
        if (raw is null) return ("", "", "", 0);
        var node = JsonNode.Parse(raw) as JsonObject;
        return (
            node?["url"]?.GetValue<string>() ?? "",
            node?["title"]?.GetValue<string>() ?? "",
            node?["text"]?.GetValue<string>() ?? "",
            (int)Math.Round(node?["status"]?.GetValue<double>() ?? 0));
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (!CanAppendFrame(ms.Length, result.Count, MaxFrameBytes))
                    {
                        _log?.Invoke("[browser] CDP 帧超过上限，关闭连接");
                        ms.SetLength(0);
                        ws.Abort();
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                HandleMessage(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
            }
        }
        catch (Exception) { /* 连接关闭或取消 */ }
    }

    private void HandleMessage(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject node) return;
            if (node["id"] is JsonValue v && v.TryGetValue<int>(out var id))
            {
                TaskCompletionSource<JsonObject>? tcs;
                lock (_pendingGate) _pending.Remove(id, out tcs);
                tcs?.TrySetResult(node);
            }
        }
        catch (Exception) { /* 非 JSON 或事件帧，忽略 */ }
    }

    // ─────────────────────────── 关闭 ───────────────────────────

    /// <summary>关闭 WebSocket 并杀掉自己启起的浏览器进程（<c>entireProcessTree</c>）。</summary>
    public async ValueTask DisposeAsync()
    {
        await DisposeSessionAsync().ConfigureAwait(false);
        _sendGate.Dispose();
    }

    private async Task DisposeSessionAsync()
    {
        var ws = _ws;
        _ws = null;
        var cts = _cts;
        _cts = null;

        if (cts is not null)
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch (Exception) { /* 已释放 */ }
        }
        if (ws is not null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                        .ConfigureAwait(false);
            }
            catch (Exception) { /* 已断开 */ }
            try { ws.Dispose(); } catch (Exception) { /* 忽略 */ }
        }
        if (_receive is not null)
        {
            // 收尾只需要给接收循环一个让出的机会：浏览器进程随后整树 Kill，不必等满 1 s。
            await Task.WhenAny(_receive, Task.Delay(200)).ConfigureAwait(false);
            _receive = null;
        }
        cts?.Dispose();

        var proc = _proc;
        _proc = null;
        if (proc is not null)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception) { /* 已退出 */ }
            try { proc.Dispose(); } catch (Exception) { /* 忽略 */ }
        }

        lock (_pendingGate)
        {
            foreach (var tcs in _pending.Values) tcs.TrySetCanceled();
            _pending.Clear();
        }
        _sessionId = null;
        _port = 0;
        _wsUrl = "";
        _log?.Invoke("[browser] 会话已关闭");
    }

    // ─────────────────────────── 小工具 ───────────────────────────

    internal string ResolveOutPath(string? path)
    {
        if (path is null or "")
            return Path.Combine(ProfileDir, "shots", $"shot-{DateTime.Now:yyyyMMdd-HHmmss}.png");

        // B1-3 / S-06：绝对与相对输出路径走同一工作区策略（词法 + 符号链接真实路径）。
        if (!WorkspacePolicy.TryResolveInWorkspace(_cwd, path, allowAbsolute: true, requireExists: false,
                out var full, out var error))
            throw new AcpException($"path rejected: {error}", "PATH_OUTSIDE_WORKSPACE");
        return full;
    }

    /// <summary>接收帧累计上限判断（B1-3 / S-06）：追加后超过 <paramref name="maxBytes"/> 即拒绝。</summary>
    internal static bool CanAppendFrame(long currentLength, int chunkLength, int maxBytes) =>
        currentLength >= 0 && chunkLength >= 0 && currentLength + chunkLength <= maxBytes;

    /// <summary>
    /// 抽干子进程输出（B1-3 / S-06）：固定 4K 字符缓冲循环读取并丢弃，内存占用恒定；
    /// 累计超过 <see cref="MaxDrainChars"/> 后只记一次提示，继续排空管道避免子进程阻塞。
    /// </summary>
    internal static async Task<long> DrainAsync(TextReader reader, Action<string>? onTruncated = null)
    {
        var buffer = new char[4096];
        long total = 0;
        var warned = false;
        try
        {
            while (true)
            {
                var n = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
                if (!warned && total > MaxDrainChars)
                {
                    warned = true;
                    onTruncated?.Invoke($"[browser] 进程输出超过 {MaxDrainChars} 字符，已丢弃后续内容");
                }
            }
        }
        catch (Exception) { /* 进程退出 */ }
        return total;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static JsonObject Err(string code, string hint) => new()
    {
        ["error"] = code,
        ["hint"] = hint,
    };
}
