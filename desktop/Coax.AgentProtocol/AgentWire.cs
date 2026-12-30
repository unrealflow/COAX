using System.Text.Json;
using System.Text.Json.Serialization;

namespace Coax.AgentProtocol;

/// <summary>
/// Coax.AgentHost 与桌面之间的 NDJSON 线上格式（v1）。一行一个 JSON 对象，UTF-8。
/// 桌面解析 grok / dsh 配置后把模型端点经 <see cref="TurnRequest"/> 交给宿主，宿主自身不读配置文件。
/// </summary>
public static class AgentWire
{
    public const string Protocol = "coax-agent/1";

    /// <summary>宿主启动后第一行：协议版本、pid 与此进程可用的内置能力。</summary>
    public sealed record ReadyEvent(string Protocol, int Pid, string[] Capabilities) { public string Type => "ready"; }

    public sealed record ModelEndpoint(string Key, string BaseUrl, string ModelId, string ApiKey, string? ExtraHeadersJson);

    public sealed record TurnRequest(string Id, ModelEndpoint Model, string Effort, string? System, string Input) { public string Type => "turn"; }

    public sealed record DeltaEvent(string Id, string Text, string Kind) { public string Type => "delta"; }

    public sealed record UsageEvent(string Id, long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens) { public string Type => "usage"; }

    public sealed record CompactionEvent(string Id, string Reason, long TokensBefore, long TokensAfter) { public string Type => "compaction"; }

    public sealed record ToolCallEvent(string Id, string CallId, string Name, string ArgumentsJson) { public string Type => "tool_call"; }

    public sealed record ToolResultEvent(string Id, string CallId, string Content, bool IsError) { public string Type => "tool_result"; }

    public sealed record DoneEvent(string Id, string Reason) { public string Type => "done"; }

    public sealed record ErrorEvent(string Id, string Code, string Message) { public string Type => "error"; }

    public sealed record CancelRequest(string Id) { public string Type => "cancel"; }

    public sealed record PingRequest(string Id) { public string Type => "ping"; }

    public sealed record PongEvent(string Id) { public string Type => "pong"; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentWire.ReadyEvent))]
[JsonSerializable(typeof(AgentWire.TurnRequest))]
[JsonSerializable(typeof(AgentWire.ModelEndpoint))]
[JsonSerializable(typeof(AgentWire.DeltaEvent))]
[JsonSerializable(typeof(AgentWire.UsageEvent))]
[JsonSerializable(typeof(AgentWire.CompactionEvent))]
[JsonSerializable(typeof(AgentWire.ToolCallEvent))]
[JsonSerializable(typeof(AgentWire.ToolResultEvent))]
[JsonSerializable(typeof(AgentWire.DoneEvent))]
[JsonSerializable(typeof(AgentWire.ErrorEvent))]
[JsonSerializable(typeof(AgentWire.CancelRequest))]
[JsonSerializable(typeof(AgentWire.PingRequest))]
[JsonSerializable(typeof(AgentWire.PongEvent))]
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
public sealed partial class AgentJsonContext : JsonSerializerContext;
