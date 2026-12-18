using System;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Todo;

/// <summary>
/// <c>agents.json</c> 的 <c>todoAutopilot</c> 段（设计文档 §12）。每次读取都重读文件，
/// 所有数值按范围夹取：配置写坏了只影响自动驾驶行为，不把面板挡在门外。
/// </summary>
public sealed record TodoSettings(
    bool Enabled,
    int IdleMinutes,
    int TickSeconds,
    int MaxTurnsPerTodo,
    int MaxVerificationFailures,
    int MaxTodosPerShift,
    bool AllowWhenLocked,
    bool AllowDirtyStart,
    bool AllowHostRerunCommands,
    string? SessionModel,
    string? AgentPreset,
    int MaxPendingItems,
    int MaxDoneRetained,
    int MaxBodyBytes,
    string? QuietHours)
{
    public static TodoSettings Default { get; } = new(
        false, 30, 10, 6, 2, 20, true, false, true, null, null, 500, 200, 64 * 1024, null);
}

public static class TodoPolicy
{
    public const string Section = "todoAutopilot";

    /// <summary>读一次配置；缺字段用默认值，非法值夹到范围内的边界。</summary>
    public static TodoSettings Read()
    {
        SharedConfig.ReadOnlyConfig? config = null;
        try { config = SharedConfig.AgentsReadOnly; }
        catch (Exception) { /* 读不到配置就按默认值，自动驾驶保持关闭 */ }
        if (config is null) return TodoSettings.Default;

        return new TodoSettings(
            config.GetBool(Section, "enabled") ?? TodoSettings.Default.Enabled,
            Clamp(config.GetInt(Section, "idleMinutes") ?? 30, 1, 240),
            Clamp(config.GetInt(Section, "tickSeconds") ?? 10, 5, 300),
            Clamp(config.GetInt(Section, "maxTurnsPerTodo") ?? 6, 1, 20),
            Clamp(config.GetInt(Section, "maxVerificationFailures") ?? 2, 1, 5),
            Clamp(config.GetInt(Section, "maxTodosPerShift") ?? 20, 1, 200),
            config.GetBool(Section, "allowWhenLocked") ?? true,
            config.GetBool(Section, "allowDirtyStart") ?? false,
            config.GetBool(Section, "allowHostRerunCommands") ?? true,
            Trim(config.GetString(Section, "sessionModel")),
            Trim(config.GetString(Section, "agentPreset")),
            Clamp(config.GetInt(Section, "maxPendingItems") ?? 500, 10, 5000),
            Clamp(config.GetInt(Section, "maxDoneRetained") ?? 200, 20, 2000),
            Clamp(config.GetInt(Section, "maxBodyBytes") ?? 64 * 1024, 8 * 1024, 1024 * 1024),
            NormalizeQuietHours(config.GetString(Section, "quietHours")));
    }

    /// <summary>把开关与常用数值写回 <c>agents.json</c>（只动自己这一段）；失败返回 false（原因见 <see cref="SharedConfig.SaveFailureText"/>）。</summary>
    public static bool Save(TodoSettings settings)
    {
        var config = SharedConfig.Agents;
        config.Set(JsonValue.Create(settings.Enabled), Section, "enabled");
        config.Set(JsonValue.Create(settings.IdleMinutes), Section, "idleMinutes");
        config.Set(JsonValue.Create(settings.TickSeconds), Section, "tickSeconds");
        config.Set(JsonValue.Create(settings.MaxTurnsPerTodo), Section, "maxTurnsPerTodo");
        config.Set(JsonValue.Create(settings.MaxVerificationFailures), Section, "maxVerificationFailures");
        config.Set(JsonValue.Create(settings.MaxTodosPerShift), Section, "maxTodosPerShift");
        config.Set(JsonValue.Create(settings.AllowWhenLocked), Section, "allowWhenLocked");
        config.Set(JsonValue.Create(settings.AllowDirtyStart), Section, "allowDirtyStart");
        config.Set(JsonValue.Create(settings.AllowHostRerunCommands), Section, "allowHostRerunCommands");
        config.Set(JsonValue.Create(settings.MaxPendingItems), Section, "maxPendingItems");
        config.Set(JsonValue.Create(settings.MaxDoneRetained), Section, "maxDoneRetained");
        config.Set(JsonValue.Create(settings.MaxBodyBytes), Section, "maxBodyBytes");
        if (string.IsNullOrWhiteSpace(settings.SessionModel)) config.Remove(Section, "sessionModel");
        else config.Set(JsonValue.Create(settings.SessionModel), Section, "sessionModel");
        if (string.IsNullOrWhiteSpace(settings.AgentPreset)) config.Remove(Section, "agentPreset");
        else config.Set(JsonValue.Create(settings.AgentPreset), Section, "agentPreset");
        if (string.IsNullOrWhiteSpace(settings.QuietHours)) config.Remove(Section, "quietHours");
        else config.Set(JsonValue.Create(settings.QuietHours), Section, "quietHours");
        return config.Save();
    }

    /// <summary><c>22:00-07:00</c> 这类窗口；格式不对时返回 null（视为不限）。</summary>
    public static string? NormalizeQuietHours(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parts = raw.Trim().Split('-', 2);
        if (parts.Length != 2) return null;
        if (!TryParseClock(parts[0], out _) || !TryParseClock(parts[1], out _)) return null;
        return parts[0].Trim() + "-" + parts[1].Trim();
    }

    /// <summary>当前本地时间是否落在静默窗口内；跨零点（22:00-07:00）按两段处理。</summary>
    public static bool InQuietHours(string? quietHours, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(quietHours)) return false;
        var parts = quietHours.Split('-', 2);
        if (parts.Length != 2) return false;
        if (!TryParseClock(parts[0], out var start) || !TryParseClock(parts[1], out var end)) return false;
        var minutes = now.LocalDateTime.Hour * 60 + now.LocalDateTime.Minute;
        return start <= end
            ? minutes >= start && minutes < end
            : minutes >= start || minutes < end;
    }

    private static bool TryParseClock(string text, out int minutes)
    {
        minutes = 0;
        var parts = text.Trim().Split(':', 2);
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], out var h) || h is < 0 or > 23) return false;
        if (!int.TryParse(parts[1], out var m) || m is < 0 or > 59) return false;
        minutes = h * 60 + m;
        return true;
    }

    private static int Clamp(int value, int min, int max) => Math.Clamp(value, min, max);

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
