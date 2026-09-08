using System.Text.Json.Nodes;
using ChatACP.WorkerServer;
using System.Diagnostics;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Bridge;
using ChatACP.WorkerServer.Core.Config;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;

var version = "0.1.0";

// CLI args
int port = 0;
string host = "127.0.0.1";
string? mcpDirOverride = null;
string? configPath = null;
for (var i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--port": int.TryParse(args[i + 1], out port); break;
        case "--host": host = args[i + 1]; break;
        case "--mcp-dir": mcpDirOverride = args[i + 1]; break;
        case "--config": configPath = args[i + 1]; break;
    }
}
if (host is not ("127.0.0.1" or "localhost" or "::1"))
{
    Console.Error.WriteLine("refusing to bind non-loopback host: " + host);
    return 2;
}

var serverConfig = ServerConfigLoader.Load(cliConfigPath: configPath);
if (port > 0) serverConfig.Port = port;
if (!string.IsNullOrEmpty(host)) serverConfig.Host = host;

var runtime = new RuntimeState();
if (!runtime.TryAcquireLock())
{
    Console.WriteLine("another WorkerServer instance is running; exiting.");
    return 0;
}

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls($"http://{serverConfig.Host}:{serverConfig.Port}");

var services = builder.Services;
services.AddSingleton(serverConfig);
services.AddSingleton<EventHub>();
services.AddSingleton<IWorkerEventSink>(sp => sp.GetRequiredService<EventHub>());
services.AddSingleton<WorkspaceRegistry>();
services.AddSingleton<IWorkspaceRegistry>(sp => sp.GetRequiredService<WorkspaceRegistry>());
services.AddSingleton<HostBridgeClient>();
services.AddSingleton<IHostBridgeClient>(sp => sp.GetRequiredService<HostBridgeClient>());
services.AddSingleton<IAgentsConfig>(_ => new AgentsConfig(
    Environment.GetEnvironmentVariable("CHATACP_AGENTS_CONFIG")));
services.AddSingleton<IAgentManagerFactory, AgentManagerFactory>();
services.AddSingleton(sp => new WorkerServiceOptions { ServerVersion = version });
services.AddSingleton<NotifyInbox>(sp =>
{
    var reg = sp.GetRequiredService<WorkspaceRegistry>();
    return new NotifyInbox(
        queueLimit: serverConfig.NotifyQueueLimit,
        persist: serverConfig.NotifyPersist,
        persistDirForWorkspace: wsId => reg.Get(wsId)?.WorkspacePath ?? "");
});
services.AddSingleton<INotifyInbox>(sp => sp.GetRequiredService<NotifyInbox>());
services.AddSingleton<WorkerService>();
services.AddSingleton<IWorkerService>(sp => sp.GetRequiredService<WorkerService>());
services.AddSingleton<IWorkflowWorkerDispatch>(sp => sp.GetRequiredService<WorkerService>());
services.AddSingleton<WorkflowEngine>();
services.AddSingleton<ApiDispatcher>();
services.AddSingleton<ToolEndpoint>();

var app = builder.Build();

var hub = app.Services.GetRequiredService<EventHub>();
hub.ServerVersion = version;
var registry = app.Services.GetRequiredService<WorkspaceRegistry>();
var bridge = app.Services.GetRequiredService<HostBridgeClient>();
var workers = app.Services.GetRequiredService<WorkerService>();
var engine = app.Services.GetRequiredService<WorkflowEngine>();
var dispatcher = app.Services.GetRequiredService<ApiDispatcher>();
var toolEndpoint = app.Services.GetRequiredService<ToolEndpoint>();
var inbox = app.Services.GetRequiredService<NotifyInbox>();

foreach (var entry in serverConfig.Workspaces)
{
    try
    {
        var reg = new WorkspaceRegistration
        {
            WorkspacePath = entry.Path,
            Name = entry.Name,
            ContextWindow = entry.ContextWindow,
            Capabilities = [],
        };
        var info = registry.Register(reg);
        _ = info;
        hub.Log("info", $"workspace loaded: {info.WorkspaceId} -> {entry.Path}");
    }
    catch (Exception ex)
    {
        hub.Log("warn", $"workspace load failed for {entry.Path}: {ex.Message}");
    }
}

inbox.OnAvailable += (ws, seq) => hub.NotificationAvailable(ws, seq);
inbox.OnConsumed += (ws, seq) => hub.NotificationConsumed(ws, seq);

app.Services.GetRequiredService<IAgentsConfig>().OnChanged += () =>
{
    try { hub.ConfigChanged(); }
    catch { }
};

app.Lifetime.ApplicationStarted.Register(() =>
{
    try
    {
        var addr = app.Urls.FirstOrDefault() ?? $"http://{serverConfig.Host}:{serverConfig.Port}";
        var portActual = new Uri(addr).Port;
        var state = runtime.LoadOrCreate(portActual);
        var opts = app.Services.GetRequiredService<WorkerServiceOptions>();
        opts.ServerBaseUrl = state.Url;
        opts.ServerToken = state.Token;
        opts.ServerSecret = state.Secret;
        opts.McpDir = ResolveMcpDir(mcpDirOverride ?? serverConfig.McpDir);
        opts.WorkersMcpScript = ResolveWorkersMcpScript(opts.McpDir);
        opts.NotifyInbox = inbox;
        opts.DirtyFilePolicy = serverConfig.DirtyFilePolicy;
        opts.GetErrorsCmd = serverConfig.GetErrorsCmd;
        opts.DefaultNotifyMode = serverConfig.NotifyDefaultMode;
        opts.PermissionTimeoutMs = serverConfig.PermissionTimeoutMs;
        Console.WriteLine($"ChatACP.WorkerServer v{version} listening on {state.Url} (pid {state.Pid})");
        Console.WriteLine($"workspaces: {registry.All().Count}; notify inbox {(opts.NotifyInbox is not null ? "enabled" : "disabled")}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("runtime.json write failed: " + ex.Message);
    }
});

static JsonObject RunToJson(WorkflowEngine engine, WorkflowRun run)
{
    var node = System.Text.Json.JsonSerializer.SerializeToNode(run, ApiJson.Options) as JsonObject ?? new JsonObject();
    var env = engine.GetToolEnvelope(run);
    if (env is not null)
    {
        node["timedOut"] = env.TimedOut;
        node["hint"] = env.Hint;
    }
    return node;
}

workers.SetWorkflowRunner(async req =>
{
    var ws = req.WorkspaceId
             ?? registry.All().FirstOrDefault()?.WorkspaceId
             ?? throw new WorkerServerException(ErrorCodes.NoWorkspace, "no workspace registered");
    var args = new WorkersToolArgs
    {
        WorkflowId = req.WorkflowId,
        ScriptFile = req.ScriptFile,
        Script = req.Script,
        Name = req.Name,
        PresetId = req.PresetId,
        Input = req.Input,
        Wait = req.Wait,
        TimeoutMs = req.TimeoutMs,
        NotifyMode = req.NotifyPrimary ? WorkerNotifyMode.Primary : WorkerNotifyMode.None,
    };
    var caller = new ToolCallerContext { CallerRole = "primary", CallerChannel = "mcp", WorkspaceId = ws };
    var run = await engine.RunByPresetOrIdAsync(ws, args, caller, CancellationToken.None).ConfigureAwait(false);
    return RunToJson(engine, run);
});
workers.SetWorkflowWaitRunner(async (workflowId, timeoutMs) =>
{
    var run = await engine.WaitAsync(workflowId, timeoutMs, CancellationToken.None).ConfigureAwait(false);
    return RunToJson(engine, run);
});
workers.SetWorkflowStopRunner(workflowId =>
{
    try { engine.Stop(workflowId); return true; }
    catch { return false; }
});

app.UseWorkerServerAuth(runtime);

app.MapGet("/health", () => Results.Json(new { ok = true, version }));
app.MapPost("/tool", async (HttpContext ctx, ToolEndpoint ep) => await ep.HandleAsync(ctx).ConfigureAwait(false));

app.MapPost("/api/{**method}", async (HttpContext ctx, string method) =>
{
    JsonObject? args = null;
    try
    {
        if (ctx.Request.ContentLength > 0)
            args = await ctx.Request.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
    }
    catch
    {
        return Results.Json(new { ok = false, error = new { code = ErrorCodes.BadJson, message = "request body is not valid JSON" } });
    }
    try
    {
        // R6-P0-1 / R7：磁盘历史 rename/delete（Grok/DSH）— Program 接线，避免整文件改 ApiDispatcher。
        if (method == "workers.sessions.history.rename")
        {
            var workerId = args?["workerId"]?.GetValue<string>() ?? throw new WorkerServerException(ErrorCodes.MissingParam, "workerId is required");
            var sessionId = args?["sessionId"]?.GetValue<string>() ?? throw new WorkerServerException(ErrorCodes.MissingParam, "sessionId is required");
            var title = args?["title"]?.GetValue<string>() ?? throw new WorkerServerException(ErrorCodes.MissingParam, "title is required");
            workers.RenameHistorySession(workerId, sessionId, title);
            return Results.Json(new { ok = true, result = new JsonObject() });
        }
        if (method == "workers.sessions.history.delete")
        {
            var workerId = args?["workerId"]?.GetValue<string>() ?? throw new WorkerServerException(ErrorCodes.MissingParam, "workerId is required");
            var sessionId = args?["sessionId"]?.GetValue<string>() ?? throw new WorkerServerException(ErrorCodes.MissingParam, "sessionId is required");
            workers.DeleteHistorySession(workerId, sessionId);
            return Results.Json(new { ok = true, result = new JsonObject() });
        }
        var result = await dispatcher.DispatchAsync(method, args, ctx.RequestAborted).ConfigureAwait(false);
        if (method == "shutdown")
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(200).ConfigureAwait(false);
                app.Lifetime.StopApplication();
            });
        }
        return Results.Json(new { ok = true, result });
    }
    catch (WorkerServerException ex)
    {
        return Results.Json(new { ok = false, error = new { code = ex.Code, message = ex.Message } });
    }
    catch (OperationCanceledException)
    {
        return Results.Json(new { ok = false, error = new { code = ErrorCodes.Cancelled, message = "request cancelled" } });
    }
    catch (Exception ex)
    {
        hub.Log("error", $"api {method} failed: {ex.Message}");
        return Results.Json(new { ok = false, error = new { code = ErrorCodes.Internal, message = ex.Message } });
    }
});

app.MapGet("/api/events", async (HttpContext ctx) =>
{
    var conn = hub.Connect();
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";
    try
    {
        var reader = conn.Outbound.Reader;
        while (!ctx.RequestAborted.IsCancellationRequested && await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var frame))
            {
                await ctx.Response.WriteAsync(frame).ConfigureAwait(false);
                await ctx.Response.Body.FlushAsync().ConfigureAwait(false);
            }
        }
    }
    catch (OperationCanceledException) { }
    finally { hub.Disconnect(conn.Id); }
});

var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
if (Directory.Exists(webRoot))
{
    var fileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(webRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = fileProvider });
    app.MapGet("/", () => Results.Content(
        File.ReadAllText(Path.Combine(webRoot, "index.html")), "text/html"));
}
else
{
    app.MapGet("/", () => Results.Content(
        "<!doctype html><title>ChatACP WorkerServer</title><h1>ChatACP WorkerServer</h1>" +
        $"<p>v{version} — panel dist not built (see server/web).</p>", "text/html"));
}

if (Directory.Exists(serverConfig.ThemePacksDir))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(serverConfig.ThemePacksDir),
        RequestPath = "/themes",
    });
}

var lastCpu = new Dictionary<int, (TimeSpan cpu, DateTime at)>();
_ = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
    while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
    {
        try
        {
            var selected = hub.GlobalSelection;
            if (selected is null || hub.ConnectionCount == 0) continue;
            var snap = workers.BuildState(selected);
            var entry = snap.Workers.FirstOrDefault(w => w.WorkerId == selected);
            if (entry?.Pid is not int pid) continue;
            using var proc = Process.GetProcessById(pid);
            var now = DateTime.UtcNow;
            var cpu = proc.TotalProcessorTime;
            double percent = 0;
            if (lastCpu.TryGetValue(pid, out var prev) && now > prev.at)
                percent = (cpu - prev.cpu).TotalMilliseconds / Environment.ProcessorCount / (now - prev.at).TotalMilliseconds * 100.0;
            lastCpu[pid] = (cpu, now);
            hub.WorkerMetrics(entry.WorkspaceId, entry.WorkerId, pid, Math.Round(percent, 1), proc.WorkingSet64,
                (now - proc.StartTime.ToUniversalTime()).TotalSeconds);
        }
        catch { }
    }
});

app.Lifetime.ApplicationStopping.Register(() => { });

app.Run();
runtime.Dispose();
return 0;

static string ResolveMcpDir(string? explicitDir)
{
    if (!string.IsNullOrEmpty(explicitDir) && Directory.Exists(explicitDir)) return explicitDir;
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
    {
        var candidate = Path.Combine(dir.FullName, "media", "mcp");
        if (Directory.Exists(candidate)) return candidate;
    }
    dir = new DirectoryInfo(AppContext.BaseDirectory);
    for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
    {
        var candidate = Path.Combine(dir.FullName, "thirdparty", "mcp");
        if (Directory.Exists(candidate)) return candidate;
    }
    return AppContext.BaseDirectory;
}

static string? ResolveWorkersMcpScript(string? mcpDir)
{
    if (string.IsNullOrEmpty(mcpDir)) return null;
    var vendored = Path.Combine(mcpDir, "workers-mcp.mjs");
    return File.Exists(vendored) ? vendored : null;
}
