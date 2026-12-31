using System;
using System.Text.Json.Nodes;

namespace Coax.AgentProtocol;

/// <summary>
/// <c>agents.json</c> 的 <c>agent</c> 段（设计文档 §3.2 / §3.5）。
/// 每次读取重读文件；写只动本段（与 <see cref="Coax.Desktop.Services.Todo.TodoPolicy"/> 同一范式）。
/// </summary>
public sealed record AgentSettings(string? ModelKey, string? EffortId)
{
    public const string Section = "agent";

    public static AgentSettings Default { get; } = new(ModelKey: null, EffortId: null);
}

public static class AgentPolicy
{
    /// <summary>读一次配置；缺字段用默认值（model 缺失返回 null，由调用方回落目录首项）。</summary>
    public static AgentSettings Read()
    {
        SharedConfig.ReadOnlyConfig? config = null;
        try { config = SharedConfig.AgentsReadOnly; }
        catch (Exception) { /* 读不到配置就按默认；模型缺失时会话仍可见、输入禁用 */ }
        if (config is null) return AgentSettings.Default;
        return new AgentSettings(
            Trim(config.GetString(AgentSettings.Section, "model")),
            Trim(config.GetString(AgentSettings.Section, "reasoningEffort")));
    }

    /// <summary>写当前选择的模型 <c>Key</c>（<c>&lt;identityBaseUrl&gt;|&lt;modelId&gt;</c>），下一轮生效；写盘失败返回 false。</summary>
    public static bool SaveModel(string key)
    {
        var config = SharedConfig.Agents;
        config.Set(JsonValue.Create(key), AgentSettings.Section, "model");
        return config.Save();
    }

    /// <summary>写推理强度档位（<see cref="AgentReasoningPresets"/> 的 id），重启后恢复；写盘失败返回 false。</summary>
    public static bool SaveEffort(string effortId)
    {
        var config = SharedConfig.Agents;
        config.Set(JsonValue.Create(AgentReasoningPresets.NormalizeId(effortId)),
            AgentSettings.Section, "reasoningEffort");
        return config.Save();
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
