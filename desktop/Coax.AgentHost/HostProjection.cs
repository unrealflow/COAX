using System.Text;
using System.Text.Json;
using Coax.AgentProtocol;
using CodeAlta.Agent;

namespace Coax.AgentHost;

internal sealed class HostProjection
{
    private readonly string _turnId;
    private readonly string _sessionId;
    private readonly Action<object> _emit;
    private readonly object _lock = new();

    // 按 (contentId, kind) 记已流式交付过的内容：Anthropic 流式响应里思考块与正文块共用同一个
    // message.id 作为 ContentId，只按 contentId 记会让两类互相覆盖，完成事件回查失配后整段重发。
    private readonly HashSet<(string ContentId, AgentContentKind Kind)> _streamedContents = new();
    private readonly Dictionary<string, AgentActivityEvent> _activities = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedResults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AgentActivityEvent> _finalActivities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AgentContentCompletedEvent> _finalOutputs = new(StringComparer.Ordinal);
    private readonly StringBuilder _reply = new();
    private bool _ended;
    private bool _compactionEmitted;

    public HostProjection(string turnId, string sessionId, Action<object> emit)
    {
        _turnId = turnId;
        _sessionId = sessionId;
        _emit = emit;
    }

    public bool CompactionEmitted
    {
        get { lock (_lock) return _compactionEmitted; }
    }

    public bool Ended
    {
        get { lock (_lock) return _ended; }
    }

    public string Reply
    {
        get { lock (_lock) return _reply.ToString(); }
    }

    public void OnEvent(AgentEvent evt)
    {
        lock (_lock)
        {
            if (_ended) return;
            switch (evt)
            {
                case AgentContentDeltaEvent delta:
                    OnDelta(delta);
                    break;
                case AgentContentCompletedEvent completed:
                    OnCompleted(completed);
                    break;
                case AgentActivityEvent activity:
                    OnActivity(activity);
                    break;
                case AgentSessionUpdateEvent update:
                    OnUpdate(update);
                    break;
                case AgentErrorEvent error:
                    OnError(error);
                    break;
            }
        }
    }

    public void FlushPendingResults()
    {
        lock (_lock)
        {
            foreach (var callId in _finalActivities.Keys.ToArray())
                TryEmitResult(callId);
        }
    }

    public void EndIfNeeded(string? sessionId, string reason, string? errorCode)
    {
        lock (_lock)
        {
            FlushPendingResultsLocked();
            if (_ended) return;
            _ended = true;
            Emit(new AgentWire.TurnEndEvent(_turnId, reason, _reply.ToString(), sessionId ?? _sessionId, errorCode));
        }
    }

    private void OnDelta(AgentContentDeltaEvent delta)
    {
        if (string.IsNullOrEmpty(delta.Delta)) return;
        var contentId = delta.ContentId ?? string.Empty;
        switch (delta.Kind)
        {
            case AgentContentKind.Assistant:
                _streamedContents.Add((contentId, AgentContentKind.Assistant));
                Emit(new AgentWire.DeltaEvent(_turnId, delta.Delta, "text", contentId));
                break;
            case AgentContentKind.Reasoning:
            case AgentContentKind.ReasoningSummary:
                _streamedContents.Add((contentId, AgentContentKind.Reasoning));
                Emit(new AgentWire.ThinkingEvent(_turnId, delta.Delta, contentId));
                break;
        }
    }

    private void OnCompleted(AgentContentCompletedEvent completed)
    {
        var contentId = completed.ContentId ?? string.Empty;
        switch (completed.Kind)
        {
            case AgentContentKind.Assistant:
                if (!string.IsNullOrEmpty(completed.Content))
                {
                    _reply.Append(completed.Content);
                    if (!_streamedContents.Contains((contentId, AgentContentKind.Assistant)))
                        Emit(new AgentWire.DeltaEvent(_turnId, completed.Content, "text", contentId));
                }
                _streamedContents.Add((contentId, AgentContentKind.Assistant));
                break;
            case AgentContentKind.Reasoning:
            case AgentContentKind.ReasoningSummary:
                if (!string.IsNullOrEmpty(completed.Content) &&
                    !_streamedContents.Contains((contentId, AgentContentKind.Reasoning)))
                    Emit(new AgentWire.ThinkingEvent(_turnId, completed.Content, contentId));
                _streamedContents.Add((contentId, AgentContentKind.Reasoning));
                break;
            case AgentContentKind.ToolOutput:
                EmitToolResult(completed.ParentActivityId, completed);
                break;
        }
    }

    private void OnActivity(AgentActivityEvent activity)
    {
        if (activity.Kind is not (AgentActivityKind.ToolCall or AgentActivityKind.McpToolCall
            or AgentActivityKind.CommandExecution or AgentActivityKind.FileChange
            or AgentActivityKind.DynamicToolCall or AgentActivityKind.CollabAgentToolCall
            or AgentActivityKind.Skill or AgentActivityKind.WebSearch or AgentActivityKind.ImageGeneration))
            return;
        if (activity.ParentActivityId is not null)
            return;

        var callId = activity.ActivityId;
        if (string.IsNullOrEmpty(callId)) return;

        if (activity.Phase == AgentActivityPhase.Started)
        {
            if (_activities.TryAdd(callId, activity))
                Emit(new AgentWire.ToolCallEvent(_turnId, callId, activity.Name ?? string.Empty, ArgumentsJson(activity)));
            return;
        }

        if (activity.Phase is AgentActivityPhase.Completed or AgentActivityPhase.Failed or AgentActivityPhase.Canceled)
        {
            _activities[callId] = activity;
            _finalActivities[callId] = activity;
            TryEmitResult(callId);
        }
    }

    private void EmitToolResult(string? callId, AgentContentCompletedEvent? output)
    {
        if (string.IsNullOrEmpty(callId)) return;
        if (output is not null) _finalOutputs[callId] = output;
        TryEmitResult(callId);
    }

    private void TryEmitResult(string callId)
    {
        if (_emittedResults.Contains(callId)) return;
        if (!_finalActivities.TryGetValue(callId, out var activity)) return;
        _finalOutputs.TryGetValue(callId, out var output);
        EmitResult(callId, activity, output);
    }

    private void FlushPendingResultsLocked()
    {
        foreach (var callId in _finalActivities.Keys.ToArray())
            TryEmitResult(callId);
    }

    private void EmitResult(string callId, AgentActivityEvent activity, AgentContentCompletedEvent? output)
    {
        if (!_emittedResults.Add(callId)) return;
        var parts = AgentToolCallProjection.Project(activity, output);
        var name = parts.Name ?? activity.Name ?? string.Empty;
        var isError = activity.Phase == AgentActivityPhase.Failed || !string.IsNullOrEmpty(parts.Error);
        var content = parts.Output ?? parts.Error ?? string.Empty;
        Emit(new AgentWire.ToolResultEvent(_turnId, callId, name, content, isError, parts.Diff));
    }

    private void OnUpdate(AgentSessionUpdateEvent update)
    {
        switch (update.Kind)
        {
            case AgentSessionUpdateKind.UsageUpdated:
                OnUsage(update);
                break;
            case AgentSessionUpdateKind.CompactionStarted:
                Emit(new AgentWire.StatusEvent(_turnId, "compacting", update.Message ?? "compacting"));
                break;
            case AgentSessionUpdateKind.CompactionCompleted:
                OnCompaction(update);
                break;
            case AgentSessionUpdateKind.Warning:
                Emit(new AgentWire.StatusEvent(_turnId, "warning", update.Message ?? string.Empty));
                break;
            case AgentSessionUpdateKind.Reconnecting:
                Emit(new AgentWire.StatusEvent(_turnId, "reconnecting", update.Message ?? string.Empty));
                break;
            case AgentSessionUpdateKind.Idle:
                if (!_ended)
                {
                    _ended = true;
                    Emit(new AgentWire.TurnEndEvent(_turnId, "completed", _reply.ToString(), _sessionId, null));
                }
                break;
        }
    }

    private void OnUsage(AgentSessionUpdateEvent update)
    {
        if (update.Usage?.LastOperation is not { } op) return;
        if (string.Equals(update.Message, "Compaction summary usage updated.", StringComparison.Ordinal)) return;
        var input = op.InputTokens ?? 0;
        var read = Math.Max(0, op.CachedInputTokens ?? op.CacheReadTokens ?? 0);
        var write = Math.Max(0, op.CacheWriteTokens ?? 0);
        Emit(new AgentWire.UsageEvent(input, op.OutputTokens ?? 0, read, write, op.Model, op.ReasoningEffort) { Id = _turnId });
    }

    private void OnCompaction(AgentSessionUpdateEvent update)
    {
        long tokensBefore = 0;
        long tokensAfter = 0;
        var reason = "manual";
        string? summary = null;
        if (update.Details is { ValueKind: JsonValueKind.Object } details)
        {
            if (details.TryGetProperty("summaryMarkdown", out var markdown) && markdown.ValueKind == JsonValueKind.String)
                summary = markdown.GetString();
            if (details.TryGetProperty("tokensBefore", out var before) && before.ValueKind == JsonValueKind.Number && before.TryGetInt64(out var b))
                tokensBefore = b;
            if (details.TryGetProperty("tokensAfter", out var after) && after.ValueKind == JsonValueKind.Number && after.TryGetInt64(out var a))
                tokensAfter = a;
            if (details.TryGetProperty("trigger", out var trigger) && trigger.ValueKind == JsonValueKind.String && trigger.GetString() is { Length: > 0 } t)
                reason = t.ToLowerInvariant();
        }
        _compactionEmitted = true;
        Emit(new AgentWire.CompactionEvent(_turnId, reason, tokensBefore, tokensAfter) { Summary = summary });
    }

    private void OnError(AgentErrorEvent error)
    {
        if (error.IsCancellation)
        {
            _ended = true;
            Emit(new AgentWire.TurnEndEvent(_turnId, "cancelled", null, _sessionId, null));
            return;
        }
        var code = error.Failure?.Kind.ToString() ?? "agent_error";
        Emit(new AgentWire.ErrorEvent(_turnId, code, error.Message));
        if (!_ended)
        {
            _ended = true;
            Emit(new AgentWire.TurnEndEvent(_turnId, "error", _reply.ToString(), _sessionId, code));
        }
    }

    private static string ArgumentsJson(AgentActivityEvent activity)
    {
        if (activity.Details is { ValueKind: JsonValueKind.Object } details &&
            details.TryGetProperty("arguments", out var arguments))
            return arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText();
        return "{}";
    }

    private void Emit(object frame) => _emit(frame);
}
