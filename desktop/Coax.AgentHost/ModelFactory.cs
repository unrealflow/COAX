using System.Threading;
using Coax.AgentProtocol;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using Microsoft.Extensions.AI;

namespace Coax.AgentHost;

internal sealed record ActiveTurn(AgentWire.ModelEndpoint Endpoint, AgentHeaderSnapshot Identity, string TurnId, string EffortId);

internal sealed class ModelFactory
{
    private static readonly AsyncLocal<ActiveTurn?> Current = new();

    public static IDisposable Push(ActiveTurn turn)
    {
        var previous = Current.Value;
        Current.Value = turn;
        return new Pop(previous);
    }

    public static ActiveTurn Require()
        => Current.Value ?? throw new InvalidOperationException("model endpoint is not set for the current turn");

    public static string? EffortId => Current.Value?.EffortId;

    public static string? CurrentTurnId => Current.Value?.TurnId;

    public static ValueTask<IChatClient> CreateChatClientAsync(ModelProviderRuntimeDescriptor descriptor, CancellationToken ct)
    {
        var turn = Require();
        var model = ToModel(turn.Endpoint);
        var client = new AnthropicMessagesChatClient(
            model,
            log: static message => Console.Error.WriteLine($"coax-agent-host: {message}"),
            context: AgentConversationContext.FromSnapshot(turn.Identity));
        return ValueTask.FromResult<IChatClient>(client);
    }

    public static Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor descriptor, CancellationToken ct)
    {
        var turn = Require();
        return Task.FromResult<IReadOnlyList<AgentModelInfo>>([ToModelInfo(turn.Endpoint, descriptor.ProviderKey)]);
    }

    public static AgentModel ToModel(AgentWire.ModelEndpoint endpoint)
        => new(
            endpoint.Key,
            endpoint.DisplayName,
            endpoint.ModelId,
            endpoint.BaseUrl,
            endpoint.ApiKey,
            endpoint.ApiKeyEnv,
            endpoint.ContextWindow,
            endpoint.MaxOutputTokens,
            endpoint.ReasoningEfforts ?? new Dictionary<string, string>(),
            endpoint.ExtraHeaders ?? new Dictionary<string, string>(),
            endpoint.Source);

    private static AgentModelInfo ToModelInfo(AgentWire.ModelEndpoint endpoint, string providerKey)
    {
        var efforts = MapSupportedEfforts(endpoint.ReasoningEfforts);
        var defaultEffort = MapEffort(endpoint.ReasoningEfforts is { Count: > 0 } && endpoint.ReasoningEfforts.TryGetValue("default", out var configured)
            ? configured
            : AgentReasoningPresets.DefaultId);
        var capabilities = new Dictionary<string, object?>
        {
            ["contextWindow"] = (long)(endpoint.ContextWindow is int contextWindow && contextWindow > 0 ? contextWindow : 128_000),
        };
        if (endpoint.MaxOutputTokens is int maxOutputTokens && maxOutputTokens > 0)
            capabilities["outputTokenLimit"] = (long)maxOutputTokens;
        if (efforts is not null)
            capabilities[AgentReasoningEffortCapability.CompleteListKey] = true;

        return new AgentModelInfo(
            endpoint.ModelId,
            endpoint.DisplayName,
            Description: null,
            Provider: providerKey,
            DefaultReasoningEffort: efforts is null ? null : defaultEffort,
            SupportedReasoningEfforts: efforts,
            Capabilities: capabilities);
    }

    private static IReadOnlyList<AgentReasoningEffort>? MapSupportedEfforts(Dictionary<string, string>? configured)
    {
        if (configured is not { Count: > 0 })
            return [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High];

        var efforts = new List<AgentReasoningEffort>();
        foreach (var key in configured.Keys)
        {
            if (string.Equals(key, "default", StringComparison.OrdinalIgnoreCase))
                continue;
            var effort = MapEffort(key);
            if (!efforts.Contains(effort))
                efforts.Add(effort);
        }
        return efforts.Count == 0 ? [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High] : efforts;
    }

    public static AgentReasoningEffort MapEffort(string? id)
        => AgentReasoningPresets.FromId(id).Id switch
        {
            "low" => AgentReasoningEffort.Low,
            "medium" => AgentReasoningEffort.Medium,
            _ => AgentReasoningEffort.High,
        };

    public static void ConfigureOptions(AgentTurnRequest request, ChatOptions options)
    {
        var endpoint = Require().Endpoint;
        var configured = endpoint.MaxOutputTokens is int max && max > 0 ? max : 8192;
        var budget = AgentReasoningPresets.FromId(Current.Value?.EffortId).BudgetTokens;
        options.MaxOutputTokens = Math.Max(configured, budget + 4096);
        options.Reasoning = new ReasoningOptions { Effort = AgentReasoningPresets.FromId(Current.Value?.EffortId).Effort };
    }

    private sealed class Pop(ActiveTurn? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Current.Value = previous;
        }
    }
}
