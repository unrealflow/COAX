using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Superagent;
using Microsoft.Extensions.AI;

namespace Coax.SuperAgent;

/// <summary>
/// Super Agent 的独立宿主进程（stdio NDJSON，协议见 <see cref="SuperagentWire"/>）。
/// <para>
/// 形态对齐工作区里的 Grok agent 子进程：桌面进程按可执行文件定位 → 拉起 → 握手（版本 / 能力）→
/// 逐行收发 → 父进程退出即自停。这里只承载「模型请求 → 响应解析」（<see cref="AnthropicMessagesChatClient"/>）；
/// 会话循环、工具执行、记忆与 TODO 监视留在桌面进程，因此重载本进程不丢会话状态。
/// </para>
/// <para>
/// stdout 只写协议帧，诊断一律走 stderr；替换二进制后 MVID 变化，桌面握手即可看到新的 build id。
/// </para>
/// </summary>
internal static class Program
{
    private static readonly object WriteGate = new();
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> InFlight = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static long _lastActivity = Environment.TickCount64;

    /// <summary>当前请求 id：客户端诊断日志据此标帧（跨 await 流动，便于桌面侧归到对应回合）。</summary>
    private static readonly AsyncLocal<string?> CurrentRequest = new();

    /// <summary>随二进制变化：每次重编都不同，用于「换包后重载生效」的可复核证据。</summary>
    private static string Build =>
        typeof(Program).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    private static string Version =>
        typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

    private static readonly string[] Capabilities =
    [
        "chat.stream",
        "chat.complete",
        "agent.turn",
        "agent.compact",
        "mcp.tools",
        "thinking",
        "images",
        "usage",
        "prompt-cache",
    ];

    /// <summary>会话循环单例：换模型 / 新对话时由请求里的 <c>modelKey</c> / <c>reset</c> 自行失效。</summary>
    private static readonly AgentRuntime Agent = new(line => Console.Error.WriteLine("coax-superagent: " + line));

    // .NET 11 的 async Main 会生成 AsyncHelpers.HandleAsyncEntryPoint，NativeAOT 运行时没有该方法；
    // 用同步 Main 包异步体，保持行为不变。
    public static int Main(string[] args) => MainAsync(args).GetAwaiter().GetResult();

    private static async Task<int> MainAsync(string[] args)
    {
        if (args.Contains("--selftest", StringComparer.Ordinal)) return await SelfTest.RunAsync();
        if (args.Contains("--version", StringComparer.Ordinal))
        {
            Console.Out.WriteLine($"{Version} build={Build} protocol={SuperagentWire.Protocol}");
            return 0;
        }

        StartParentWatchdog(Arg(args, "--parent-pid"));
        StartIdleWatchdog();

        using var stdout = new System.IO.StreamWriter(Console.OpenStandardOutput(),
            new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var stdin = new System.IO.StreamReader(Console.OpenStandardInput(),
            new UTF8Encoding(false));

        Write(stdout, new JsonObject
        {
            ["coax"] = "ready",
            ["protocol"] = SuperagentWire.Protocol,
            ["version"] = Version,
            ["build"] = Build,
            ["pid"] = Environment.ProcessId,
            ["capabilities"] = new JsonArray(Capabilities.Select(c => (JsonNode?)c).ToArray()),
        });

        string? line;
        while ((line = await stdin.ReadLineAsync().ConfigureAwait(false)) is not null)
        {
            Volatile.Write(ref _lastActivity, Environment.TickCount64);
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject request;
            try
            {
                request = JsonNode.Parse(line) as JsonObject ?? throw new FormatException("不是 JSON 对象");
            }
            catch (Exception ex)
            {
                WriteError(stdout, "", "BAD_FRAME", ex.Message);
                continue;
            }

            var id = (string?)request["id"] ?? "";
            var op = (string?)request["op"] ?? "";
            switch (op)
            {

                case "chat.stream":
                    Launch(stdout, id, ct => StreamAsync(stdout, id, request, ct));
                    break;
                case "chat.complete":
                    Launch(stdout, id, ct => CompleteAsync(stdout, id, request, ct));
                    break;
                case "agent.turn":
                    Launch(stdout, id, ct => Agent.TurnAsync(request,
                        frame => EmitAsync(stdout, id, frame), ct));
                    break;
                case "agent.compact":
                    Launch(stdout, id, ct => Agent.CompactAsync(request,
                        frame => EmitAsync(stdout, id, frame), ct));
                    break;
                case "cancel":
                    if (InFlight.TryGetValue(id, out var cancellation)) cancellation.Cancel();
                    break;
                case "shutdown":
                    return 0;
                default:
                    WriteError(stdout, id, "BAD_OP", "未知 op：" + op);
                    break;
            }
        }

        return 0;
    }

    private static void Launch(System.IO.StreamWriter stdout, string id, Func<CancellationToken, Task> work)
    {
        var cts = new CancellationTokenSource();
        InFlight[id] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await work(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Write(stdout, new JsonObject { ["id"] = id, ["ev"] = "cancelled" });
            }
            catch (Exception ex)
            {
                WriteError(stdout, id, ex.GetType().Name, ex.Message);
            }
            finally
            {
                InFlight.TryRemove(id, out _);
                cts.Dispose();
            }
        });
    }

    private static async Task StreamAsync(System.IO.StreamWriter stdout, string id, JsonObject request,
        CancellationToken ct)
    {
        CurrentRequest.Value = id;
        var client = CreateClient(request, stdout);
        var messages = SuperagentWire.DecodeMessages(request["messages"]);
        var options = SuperagentWire.DecodeOptions(request["options"]);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(messages, options, ct).ConfigureAwait(false))
        {
            updates.Add(update);
            Write(stdout, new JsonObject
            {
                ["id"] = id,
                ["ev"] = "update",
                ["u"] = SuperagentWire.EncodeUpdate(update),
            });
        }
        var response = updates.ToChatResponse();
        Write(stdout, new JsonObject
        {
            ["id"] = id,
            ["ev"] = "done",
            ["response"] = SuperagentWire.EncodeResponse(response),
        });
    }

    private static async Task CompleteAsync(System.IO.StreamWriter stdout, string id, JsonObject request,
        CancellationToken ct)
    {
        CurrentRequest.Value = id;
        var client = CreateClient(request, stdout);
        var messages = SuperagentWire.DecodeMessages(request["messages"]);
        var options = SuperagentWire.DecodeOptions(request["options"]);
        var response = await client.GetResponseAsync(messages, options, ct).ConfigureAwait(false);
        Write(stdout, new JsonObject
        {
            ["id"] = id,
            ["ev"] = "done",
            ["response"] = SuperagentWire.EncodeResponse(response),
        });
    }

    private static AnthropicMessagesChatClient CreateClient(JsonObject request, System.IO.StreamWriter stdout)
    {
        var model = SuperagentWire.DecodeModel(request["model"]);
        var identity = SuperagentWire.DecodeIdentity(request["identity"]);
        var context = identity is null ? null : SuperagentConversationContext.FromSnapshot(identity);
        return new AnthropicMessagesChatClient(model, Http, line => Write(stdout, new JsonObject
        {
            ["id"] = CurrentRequest.Value ?? "",
            ["ev"] = "log",
            ["message"] = line,
        }), context);
    }

    private static async Task EmitAsync(System.IO.StreamWriter stdout, string id, JsonObject frame)
    {
        if ((string?)frame["id"] is not { Length: > 0 }) frame["id"] = id;
        Write(stdout, frame);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static void Write(System.IO.StreamWriter stdout, JsonObject frame)
    {
        var json = frame.ToJsonString();
        lock (WriteGate) stdout.WriteLine(json);
        Volatile.Write(ref _lastActivity, Environment.TickCount64);
    }

    private static void WriteError(System.IO.StreamWriter stdout, string id, string kind, string message) =>
        Write(stdout, new JsonObject
        {
            ["id"] = id,
            ["ev"] = "error",
            ["kind"] = kind,
            ["message"] = message,
        });

    private static string? Arg(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>父进程退出即自停（与 Coax.AcpHost 同一守望口径），避免重载后留下孤儿进程。</summary>
    private static void StartParentWatchdog(string? raw)
    {
        if (!int.TryParse(raw, out var parentPid) || parentPid <= 0) return;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(2000).ConfigureAwait(false);
                try
                {
                    using var _ = Process.GetProcessById(parentPid);
                }
                catch (ArgumentException)
                {
                    Environment.Exit(0);
                }
            }
        });
    }

    /// <summary>闲置自停：桌面进程崩溃但守望来不及退出时的兜底（30 分钟无请求即退出）。</summary>
    private static void StartIdleWatchdog()
    {
        const int seconds = 1800;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(10_000).ConfigureAwait(false);
                if (InFlight.IsEmpty && Environment.TickCount64 - Volatile.Read(ref _lastActivity) > seconds * 1000L)
                    Environment.Exit(0);
            }
        });
    }
}
