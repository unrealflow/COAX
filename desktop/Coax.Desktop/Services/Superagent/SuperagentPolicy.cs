using System;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// <c>agents.json</c> 的 <c>superagent</c> 段（设计文档 §3.2 / §3.5）。
/// 每次读取重读文件；写只动本段（与 <see cref="Coax.Desktop.Services.Todo.TodoPolicy"/> 同一范式）。
/// </summary>
public sealed record SuperagentSettings(bool Enabled, string? ModelKey, string? EffortId)
{
    public const string Section = "superagent";

    /// <summary>
    /// 默认值：<see cref="Enabled"/> = true 表示「允许懒启动」——应用启动时不创建 Super 运行时、
    /// 不拉起 Coax.SuperAgent 子进程；首次点击 Super 入口才装配。
    /// </summary>
    public static SuperagentSettings Default { get; } = new(Enabled: true, ModelKey: null, EffortId: null);
}

public static class SuperagentPolicy
{
    /// <summary>读一次配置；缺字段用默认值（enabled=true 即允许懒启动；model 缺失返回 null，由调用方回落目录首项）。</summary>
    public static SuperagentSettings Read()
    {
        SharedConfig.ReadOnlyConfig? config = null;
        try { config = SharedConfig.AgentsReadOnly; }
        catch (Exception) { /* 读不到配置就按默认；模型缺失时会话仍可见、输入禁用 */ }
        if (config is null) return SuperagentSettings.Default;
        return new SuperagentSettings(
            config.GetBool(SuperagentSettings.Section, "enabled") ?? true,
            Trim(config.GetString(SuperagentSettings.Section, "model")),
            Trim(config.GetString(SuperagentSettings.Section, "reasoningEffort")));
    }

    /// <summary>写自动拉起开关；写盘失败返回 false。</summary>
    public static bool SaveEnabled(bool enabled)
    {
        var config = SharedConfig.Agents;
        config.Set(JsonValue.Create(enabled), SuperagentSettings.Section, "enabled");
        return config.Save();
    }

    /// <summary>写当前选择的模型 <c>Key</c>（<c>&lt;identityBaseUrl&gt;|&lt;modelId&gt;</c>），下一轮生效；写盘失败返回 false。</summary>
    public static bool SaveModel(string key)
    {
        var config = SharedConfig.Agents;
        config.Set(JsonValue.Create(key), SuperagentSettings.Section, "model");
        return config.Save();
    }

    /// <summary>写 Super agent 的推理强度档位（<see cref="SuperagentReasoningEfforts"/> 的 id），重启后恢复；写盘失败返回 false。</summary>
    public static bool SaveEffort(string effortId)
    {
        var config = SharedConfig.Agents;
        config.Set(JsonValue.Create(SuperagentReasoningEfforts.NormalizeId(effortId)),
            SuperagentSettings.Section, "reasoningEffort");
        return config.Save();
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
