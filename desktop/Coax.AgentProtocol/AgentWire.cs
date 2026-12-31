using System.Text.Json;
using System.Text.Json.Serialization;

namespace Coax.AgentProtocol;

/// <summary>
/// Coax.AgentHost 与桌面之间的 NDJSON 线上格式（coax-agent/1）。一行一个 JSON 对象，UTF-8。
/// 桌面解析 grok / dsh 配置后把模型端点经 <see cref="TurnRequest"/> 交给宿主，宿主自身不读配置文件。
/// </summary>
public static class AgentWire
{
    public const string Protocol = "coax-agent/1";

    public sealed record ReadyEvent(string Protocol, int Pid, string[] Capabilities) { public string Type => "ready"; }

    public sealed record ModelEndpoint(
        string Key,
        string DisplayName,
        string ModelId,
        string BaseUrl,
        string? ApiKey,
        string? ApiKeyEnv,
        int? ContextWindow,
        int? MaxOutputTokens,
        Dictionary<string, string>? ReasoningEfforts,
        Dictionary<string, string>? ExtraHeaders,
        string Source);

    public sealed record TurnRequest(
        string Id,
        ModelEndpoint Model,
        string Effort,
        string? System,
        string Input,
        string? SessionId,
        string? WorkingDirectory,
        string? CapabilityUrl,
        string? CapabilityToken,
        string? IdentitySessionId,
        string? IdentityGroupId,
        string? IdentityAgentId,
        int IdentityTurnIndex,
        string? Summary,
        bool ConversationReset,
        IReadOnlyList<string>? Images) { public string Type => "turn"; }

    public sealed record DeltaEvent(string Id, string Text, string Kind, string? ContentId) { public string Type => "delta"; }

    public sealed record ThinkingEvent(string Id, string Text, string? ContentId) { public string Type => "thinking"; }

    public sealed record UsageEvent(long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens, string? Model, string? Effort)
    {
        public string Id { get; init; } = "";
        public string Type => "usage";
    }

    public sealed record CompactionEvent(string Id, string Reason, long TokensBefore, long TokensAfter)
    {
        public string? Summary { get; init; }
        public string Type => "compaction";
    }

    public sealed record ToolCallEvent(string Id, string CallId, string Name, string ArgumentsJson) { public string Type => "tool.call"; }

    public sealed record ToolResultEvent(string Id, string CallId, string Name, string Content, bool IsError, string? Diff) { public string Type => "tool.result"; }

    public sealed record StatusEvent(string Id, string Kind, string Message) { public string Type => "status"; }

    public sealed record TurnEndEvent(string Id, string Reason, string? Reply, string? SessionId, string? ErrorCode) { public string Type => "turn.end"; }

    public sealed record ErrorEvent(string Id, string Code, string Message) { public string Type => "error"; }

    public sealed record PermissionRequestEvent(
        string Id,
        string InteractionId,
        string Kind,
        string? Command,
        string? WorkingDirectory,
        string? Reason,
        string? GrantRoot,
        string? ReviewDescription,
        string? Detail,
        string? Server,
        string? SkillName,
        string? Browser,
        string? Profile,
        string? Site,
        string? Action,
        string? Subject,
        IReadOnlyList<string>? ActionsJson)
    {
        public string Type => "permission_request";
        public bool OutsideSandbox { get; init; }
        public bool RequiresUserDecision { get; init; }
    }

    public sealed record PermissionResponseEvent(string InteractionId, string Decision, string? Feedback, string? Reason)
    {
        public string Type => "permission_response";
        public string Id { get; init; } = "";
    }

    public sealed record CancelRequest(string Id) { public string Type => "cancel"; }

    public sealed record CompactRequest(string Id, string? SessionId, string? ModelId, string? Effort, string? System, string? Instructions, ModelEndpoint? Model = null) { public string Type => "compact"; }

    public sealed record ResumeRequest(string Id, string SessionId, ModelEndpoint? Model = null) { public string Type => "resume"; }

    public sealed record PingRequest(string Id) { public string Type => "ping"; }

    public sealed record PongEvent(string Id) { public string Type => "pong"; }

    public sealed record ShutdownRequest(string Id) { public string Type => "shutdown"; }
}

/// <summary>入站请求的识别类型：顶层 type 字段决定反序列化的 record。</summary>
public sealed class AgentInbound
{
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";
    public AgentWire.ModelEndpoint? Model { get; set; }
    public string? Effort { get; set; }
    public string? System { get; set; }
    public string? Input { get; set; }
    public string? SessionId { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? CapabilityUrl { get; set; }
    public string? CapabilityToken { get; set; }
    public string? IdentitySessionId { get; set; }
    public string? IdentityGroupId { get; set; }
    public string? IdentityAgentId { get; set; }
    public int IdentityTurnIndex { get; set; }
    public string? Summary { get; set; }
    public bool ConversationReset { get; set; }
    public string? InteractionId { get; set; }
    public string? Decision { get; set; }
    public string? Feedback { get; set; }
    public string? Reason { get; set; }
    public string? ModelId { get; set; }
    public string? Instructions { get; set; }
    public string[]? Images { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentWire.ReadyEvent))]
[JsonSerializable(typeof(AgentWire.ModelEndpoint))]
[JsonSerializable(typeof(AgentWire.TurnRequest))]
[JsonSerializable(typeof(AgentWire.DeltaEvent))]
[JsonSerializable(typeof(AgentWire.ThinkingEvent))]
[JsonSerializable(typeof(AgentWire.UsageEvent))]
[JsonSerializable(typeof(AgentWire.CompactionEvent))]
[JsonSerializable(typeof(AgentWire.ToolCallEvent))]
[JsonSerializable(typeof(AgentWire.ToolResultEvent))]
[JsonSerializable(typeof(AgentWire.StatusEvent))]
[JsonSerializable(typeof(AgentWire.TurnEndEvent))]
[JsonSerializable(typeof(AgentWire.ErrorEvent))]
[JsonSerializable(typeof(AgentWire.PermissionRequestEvent))]
[JsonSerializable(typeof(AgentWire.PermissionResponseEvent))]
[JsonSerializable(typeof(AgentWire.CancelRequest))]
[JsonSerializable(typeof(AgentWire.CompactRequest))]
[JsonSerializable(typeof(AgentWire.ResumeRequest))]
[JsonSerializable(typeof(AgentWire.PingRequest))]
[JsonSerializable(typeof(AgentWire.PongEvent))]
[JsonSerializable(typeof(AgentWire.ShutdownRequest))]
[JsonSerializable(typeof(AgentInbound))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class AgentJsonContext : JsonSerializerContext;
