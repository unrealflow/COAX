using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Coax.AgentProtocol;

namespace Coax.AgentHost;

internal static class Program
{
    private static readonly object WriteGate = new();
    private static readonly string[] Capabilities =
        ["turn", "compact", "resume", "cancel", "permission", "ping", "shutdown"];

    public static int Main(string[] args) => MainAsync(args).GetAwaiter().GetResult();

    private static async Task<int> MainAsync(string[] args)
    {
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        HostSession? host = null;

        void Emit(object frame)
        {
            string json = frame switch
            {
                AgentWire.ReadyEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.ReadyEvent),
                AgentWire.DeltaEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.DeltaEvent),
                AgentWire.ThinkingEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.ThinkingEvent),
                AgentWire.ToolCallEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.ToolCallEvent),
                AgentWire.ToolResultEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.ToolResultEvent),
                AgentWire.UsageEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.UsageEvent),
                AgentWire.CompactionEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.CompactionEvent),
                AgentWire.StatusEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.StatusEvent),
                AgentWire.TurnEndEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.TurnEndEvent),
                AgentWire.ErrorEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.ErrorEvent),
                AgentWire.PermissionRequestEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.PermissionRequestEvent),
                AgentWire.PermissionResponseEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.PermissionResponseEvent),
                AgentWire.PongEvent e => JsonSerializer.Serialize(e, AgentJsonContext.Default.PongEvent),
                _ => throw new NotSupportedException($"unsupported frame type {frame.GetType().Name}"),
            };
            lock (WriteGate) stdout.WriteLine(json);
            host?.Touch();
        }

        void Log(string line) => Console.Error.WriteLine("coax-agent-host: " + line);

        using var cts = new CancellationTokenSource();
        host = new HostSession(Emit, Log);
        StartParentWatchdog(Arg(args, "--parent-pid"), host);
        StartIdleWatchdog(host);

        Emit(new AgentWire.ReadyEvent(AgentWire.Protocol, Environment.ProcessId, Capabilities));

        try
        {
            string? line;
            while ((line = await stdin.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                host.Touch();
                if (string.IsNullOrWhiteSpace(line)) continue;
                AgentInbound? inbound;
                try
                {
                    inbound = JsonSerializer.Deserialize(line, AgentJsonContext.Default.AgentInbound);
                }
                catch (JsonException)
                {
                    Emit(new AgentWire.ErrorEvent("", "bad-json", "line is not valid JSON"));
                    continue;
                }
                if (inbound is null) continue;
                var id = inbound.Id ?? "";
                var type = inbound.Type ?? "";
                switch (type)
                {
                    case "turn":
                        _ = Task.Run(() => host.TurnAsync(new AgentWire.TurnRequest(
                            id,
                            inbound.Model!,
                            inbound.Effort ?? AgentReasoningPresets.DefaultId,
                            inbound.System,
                            inbound.Input ?? "",
                            inbound.SessionId,
                            inbound.WorkingDirectory,
                            inbound.CapabilityUrl,
                            inbound.CapabilityToken,
                            inbound.IdentitySessionId,
                            inbound.IdentityGroupId,
                            inbound.IdentityAgentId,
                            inbound.IdentityTurnIndex,
                            inbound.Summary,
                            inbound.ConversationReset,
                            inbound.Images), cts.Token));
                        break;
                    case "compact":
                        _ = Task.Run(() => host.CompactAsync(new AgentWire.CompactRequest(
                            id, inbound.SessionId, inbound.ModelId, inbound.Effort, inbound.System,
                            inbound.Instructions, inbound.Model), cts.Token));
                        break;
                    case "resume":
                        _ = Task.Run(() => host.ResumeAsync(new AgentWire.ResumeRequest(
                            id, inbound.SessionId ?? "", inbound.Model), cts.Token));
                        break;
                    case "cancel":
                        host.Cancel(id);
                        break;
                    case "permission_response":
                        host.CompletePermission(new AgentWire.PermissionResponseEvent(
                            inbound.InteractionId ?? "", inbound.Decision ?? "", inbound.Feedback, inbound.Reason) { Id = id });
                        break;
                    case "ping":
                        Emit(new AgentWire.PongEvent(id));
                        break;
                    case "shutdown":
                        return 0;
                    default:
                        Emit(new AgentWire.ErrorEvent(id, "unknown-type", $"unknown message type: {type}"));
                        break;
                }
            }
        }
        finally
        {
            cts.Cancel();
            await host.DisposeAsync().ConfigureAwait(false);
        }

        return 0;
    }

    private static string? Arg(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static void StartParentWatchdog(string? raw, HostSession host)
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

    private static void StartIdleWatchdog(HostSession host)
    {
        const int seconds = 1800;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(10_000).ConfigureAwait(false);
                if (!host.HasInFlight && Environment.TickCount64 - host.LastActivity > seconds * 1000L)
                    Environment.Exit(0);
            }
        });
    }
}
