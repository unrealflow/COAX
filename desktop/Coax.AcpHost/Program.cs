using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Local;

namespace Coax.AcpHost;

/// <summary>
/// ACP 宿主的进程边界（2026-12-08 内存对照 §4-7）：agent 进程由本进程 spawn 并持有，
/// 渲染进程只通过命名管道收发 NDJSON。
/// <para>
/// 每个连接 = 一个 agent：客户端先发 <c>{"coax":"open",...}</c>，宿主 spawn 后逐行转发；
/// agent 退出时先发 <c>{"coax":"exit","code":N}</c> 再关管道。宿主随父进程退出，
/// 空闲 10 分钟无连接也会自行结束。
/// </para>
/// </summary>
public static class Program
{
    private const int IdleExitMs = 10 * 60 * 1000;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static int _connections;
    private static long _lastActivity = Environment.TickCount64;
    private static int _parentPid;
    private static bool _mcpActive;

    public static int Main(string[] args)
    {
        var pipeName = "";
        var mcpPort = 0;
        var mcpPipe = "";
        var mcpForwardPort = 0;
        // B1-1 / S-07：token 优先经环境变量下发（不再出现在命令行参数里）；--mcp-token 仅留作手工兼容。
        var mcpToken = Environment.GetEnvironmentVariable("COAX_MCP_TOKEN") ?? "";
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe": if (i + 1 < args.Length) pipeName = args[++i]; break;
                case "--parent-pid": if (i + 1 < args.Length && int.TryParse(args[++i], out var pid)) _parentPid = pid; break;
                case "--mcp-port": if (i + 1 < args.Length && int.TryParse(args[++i], out var port)) mcpPort = port; break;
                case "--mcp-pipe": if (i + 1 < args.Length) mcpPipe = args[++i]; break;
                case "--mcp-forward-port":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var forwardPort)) mcpForwardPort = forwardPort;
                    break;
                case "--mcp-token": if (i + 1 < args.Length) mcpToken = args[++i]; break;
            }
        }
        var serveMcp = mcpPort > 0 && mcpPipe.Length > 0;
        if (pipeName.Length == 0 && !serveMcp)
        {
            Console.Error.WriteLine("Coax.AcpHost: --pipe <name> or --mcp-port/--mcp-pipe required");
            return 2;
        }

        using var cts = new CancellationTokenSource();
        _ = Task.Run(() => WatchParent(cts));
        _ = Task.Run(() => WatchIdle(cts));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        if (serveMcp)
        {
            _mcpActive = true;
            _ = Task.Run(() => McpRelay.RunAsync(mcpPort, mcpPipe, mcpToken, cts.Token, mcpForwardPort));
        }
        if (pipeName.Length == 0)
        {
            cts.Token.WaitHandle.WaitOne();
            CuaSession.Shutdown();
            return 0;
        }

        var accept = AcceptLoopAsync(pipeName, cts.Token);
        try { accept.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        CuaSession.Shutdown();
        return 0;
    }

    private static async Task AcceptLoopAsync(string pipeName, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var server = LocalEndpointPolicy.CreateUserPipe(pipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances);
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ServeAsync(server, ct));
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        try
        {
            await using (server)
            {
                using var reader = new StreamReader(server, Utf8NoBom, detectEncodingFromByteOrderMarks: false,
                    bufferSize: 64 * 1024, leaveOpen: true);
                using var writer = new StreamWriter(server, Utf8NoBom, bufferSize: 64 * 1024, leaveOpen: true)
                {
                    AutoFlush = true,
                    NewLine = "\n",
                };
                var writeLock = new object();

                void Send(string line)
                {
                    lock (writeLock)
                    {
                        try { writer.WriteLine(line); }
                        catch (Exception) { /* 客户端已断开 */ }
                    }
                }

                // 第一条必须是 open：宿主不在客户端没给启动参数时猜 agent。
                var first = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (first is null || !TryOpen(first, out var command, out var args, out var cwd, out var env))
                {
                    Send("{\"coax\":\"open\",\"ok\":false,\"error\":\"expected open\"}");
                    return;
                }

                var finalEnv = EnvSanitize.Sanitize(EnvSanitize.CollectProcessEnv());
                foreach (var kv in env) finalEnv[kv.Key] = kv.Value;
                EnvSanitize.ApplyMachineSystemProxy(finalEnv);

                SpawnedAgent agent;
                try
                {
                    agent = AgentSpawn.Spawn(new AgentSpawnRequest
                    {
                        Command = command,
                        Args = args,
                        Cwd = cwd,
                        Env = finalEnv,
                        Log = line => Console.Error.WriteLine("[spawn] " + line),
                    });
                }
                catch (Exception ex)
                {
                    Send("{\"coax\":\"open\",\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}");
                    return;
                }

                using (agent)
                {
                    Send("{\"coax\":\"open\",\"ok\":true,\"pid\":" + agent.Pid + "}");
                    using var stdin = new StreamWriter(agent.Stdin, Utf8NoBom) { AutoFlush = false, NewLine = "\n" };
                    var stdinLock = new object();
                    var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                    // stderr 全速排空，避免 Windows 管道写满拖死 agent；尾部只留在宿主诊断输出里。
                    _ = Task.Run(() => DrainStderrAsync(agent.Stderr), CancellationToken.None);
                    _ = Task.Run(async () =>
                    {
                        using var stdout = new StreamReader(agent.Stdout, Utf8NoBom,
                            detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024);
                        try
                        {
                            while (await stdout.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                                Send(line);
                        }
                        catch (Exception) { /* agent 退出 */ }
                        finally { stdoutDone.TrySetResult(); }
                    }, CancellationToken.None);

                    _ = Task.Run(async () =>
                    {
                        var code = await agent.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                        stdoutDone.TrySetResult();
                        Send("{\"coax\":\"exit\",\"code\":" + (code?.ToString() ?? "null") + "}");
                        try { writer.Flush(); } catch (Exception) { /* 已断开 */ }
                        try { server.Disconnect(); } catch (Exception) { /* 已断开 */ }
                    }, CancellationToken.None);

                    // 管道 → agent stdin；控制消息在宿主侧处理。
                    while (true)
                    {
                        string? line;
                        try { line = await reader.ReadLineAsync(ct).ConfigureAwait(false); }
                        catch (Exception) { line = null; }
                        if (line is null) break;
                        _lastActivity = Environment.TickCount64;
                        if (TryControl(line, out var control))
                        {
                            if (control == "stop")
                            {
                                try { stdin.Flush(); stdin.BaseStream.Dispose(); } catch (Exception) { /* 已关 */ }
                                await Task.Delay(800).ConfigureAwait(false);
                                agent.KillTree(line2 => Console.Error.WriteLine("[stop] " + line2));
                                break;
                            }
                            if (control == "ping") Send("{\"coax\":\"pong\"}");
                            continue;
                        }
                        try
                        {
                            lock (stdinLock)
                            {
                                stdin.WriteLine(line);
                                stdin.Flush();
                            }
                        }
                        catch (Exception) { break; }
                    }

                    // 客户端主动断开：收掉 agent，别把子进程留给孤儿。
                    if (!stdoutDone.Task.IsCompleted)
                        agent.KillTree(line2 => Console.Error.WriteLine("[detach] " + line2));
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[serve] " + ex.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
            _lastActivity = Environment.TickCount64;
        }
    }

    private static bool TryOpen(string line, out string command, out IReadOnlyList<string> args,
        out string cwd, out Dictionary<string, string> env)
    {
        command = "";
        args = [];
        cwd = Environment.CurrentDirectory;
        env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var node = JsonNode.Parse(line) as JsonObject;
            if (node is null || (string?)node["coax"] != "open") return false;
            command = (string?)node["command"] ?? "";
            cwd = (string?)node["cwd"] ?? cwd;
            if (node["args"] is JsonArray array)
                args = array.Select(item => (string?)item ?? "").ToArray();
            if (node["env"] is JsonObject envNode)
                foreach (var kv in envNode)
                    if ((string?)kv.Value is { } value) env[kv.Key] = value;
            return command.Length > 0;
        }
        catch (Exception) { return false; }
    }

    private static bool TryControl(string line, out string command)
    {
        command = "";
        if (!line.StartsWith("{\"coax\":", StringComparison.Ordinal)) return false;
        try
        {
            var node = JsonNode.Parse(line) as JsonObject;
            command = (string?)node?["coax"] ?? "";
            return command.Length > 0;
        }
        catch (Exception) { return false; }
    }

    private static async Task DrainStderrAsync(Stream stream)
    {
        try
        {
            using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false);
            while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                Console.Error.WriteLine("[agent] " + line);
        }
        catch (Exception) { /* agent 退出 */ }
    }

    private static async Task WatchParent(CancellationTokenSource cts)
    {
        if (_parentPid <= 0) return;
        while (!cts.IsCancellationRequested)
        {
            try
            {
                using var parent = Process.GetProcessById(_parentPid);
                if (parent.HasExited) break;
            }
            catch (Exception) { break; }
            try { await Task.Delay(3000, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        cts.Cancel();
    }

    private static async Task WatchIdle(CancellationTokenSource cts)
    {
        while (!cts.IsCancellationRequested)
        {
            try { await Task.Delay(30_000, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (!_mcpActive &&
                Volatile.Read(ref _connections) == 0 &&
                Environment.TickCount64 - Interlocked.Read(ref _lastActivity) > IdleExitMs)
            {
                cts.Cancel();
                return;
            }
        }
    }

    private static string Escape(string text) =>
        text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
}
