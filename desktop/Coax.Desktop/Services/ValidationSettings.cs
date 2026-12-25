using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>Validation 执行结果（面板展示与取证共用）。</summary>
public sealed record ValidationResult(bool Ok, string Source, string Detail, string Output, long DurationMs);

/// <summary>
/// Validation 配置（对齐 ChatACP 的 <c>chatacp.validation.*</c>）：
/// <c>enabled</c> / <c>source</c>（task|script）/ <c>task</c>（tasks.json 的 label）/
/// <c>script</c>（直接命令）/ <c>timeoutMs</c> / <c>maxLogBytes</c>。
/// 落在 <c>~/.chatacp/agents.json</c> 的 <c>validation</c> 段，只写自己这几个键。
/// </summary>
public sealed record ValidationSettings(
    bool Enabled,
    string Source,
    string Task,
    string Script,
    int TimeoutMs,
    int MaxLogBytes)
{
    public static ValidationSettings Default { get; } = new(false, "script", "", "", 600_000, 64 * 1024);

    public static ValidationSettings Load()
    {
        var cfg = SharedConfig.AgentsReadOnly;
        var source = cfg.GetString("validation", "source")?.Trim().ToLowerInvariant();
        return new ValidationSettings(
            cfg.GetBool("validation", "enabled") ?? false,
            source is "task" or "script" ? source! : "script",
            cfg.GetString("validation", "task") ?? "",
            cfg.GetString("validation", "script") ?? "",
            Positive(cfg.GetInt("validation", "timeoutMs"), Default.TimeoutMs),
            Positive(cfg.GetInt("validation", "maxLogBytes"), Default.MaxLogBytes));
    }

    public bool Save()
    {
        var cfg = SharedConfig.Agents;
        cfg.Set(Enabled, "validation", "enabled");
        cfg.Set(Source is "task" ? "task" : "script", "validation", "source");
        cfg.Set(Task ?? "", "validation", "task");
        cfg.Set(Script ?? "", "validation", "script");
        cfg.Set(Positive(TimeoutMs, Default.TimeoutMs), "validation", "timeoutMs");
        cfg.Set(Positive(MaxLogBytes, Default.MaxLogBytes), "validation", "maxLogBytes");
        return cfg.Save();
    }

    /// <summary>按 source 选择执行路径；缺配置 / 未启用时返回 <c>Ok=false</c> 与原因。</summary>
    public async Task<ValidationResult> RunAsync(string cwd, Action<string>? log = null)
    {
        if (!Enabled) return new ValidationResult(false, Source, "validation 未启用", "", 0);
        var runner = new TaskRunner(cwd, log);
        var budget = new TaskRunOptions(Positive(TimeoutMs, Default.TimeoutMs), Positive(MaxLogBytes, Default.MaxLogBytes));

        TaskRunResult? result;
        string label;
        if (Source == "task")
        {
            label = Task?.Trim() ?? "";
            result = label.Length == 0 ? null : await runner.RunAsync(label, budget).ConfigureAwait(false);
        }
        else
        {
            label = Script?.Trim() ?? "";
            result = label.Length == 0 ? null : await runner.RunCommandAsync(label, budget, cwd).ConfigureAwait(false);
        }

        if (result is null)
            return new ValidationResult(false, Source, $"Missing {(Source == "task" ? "task" : "script")} configuration", "", 0);

        var detail = result.Ok
            ? $"{Source}={label} · ok · exit={result.ExitCode?.ToString() ?? "-"} · {result.DurationMs}ms"
            : $"{Source}={label} · 失败 · {result.Error ?? "exit=" + result.ExitCode?.ToString()}";
        return new ValidationResult(result.Ok, Source, detail, result.Output ?? "", result.DurationMs);
    }

    private static int Positive(int? value, int fallback) => value is > 0 ? value.Value : fallback;

    /// <summary>测试 / 取证用：直接构造一份配置，不落盘。</summary>
    public ValidationSettings With(bool enabled, string source, string task, string script, int timeoutMs, int maxLogBytes) =>
        new(enabled, source, task, script, timeoutMs, maxLogBytes);
}
