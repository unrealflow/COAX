using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 自动化作业的可选字段（create / edit 共用）。属性为 null 表示「未传」，由调用方决定保持原值；
/// 文本字段传空串表示显式清除（与 Automation 页把空输入落成 null 的口径一致）。
/// </summary>
public sealed record SuperagentAutomationFields(
    string? Precheck = null,
    string? Task = null,
    string? Script = null,
    string? Input = null,
    bool? ReuseSession = null,
    int? MissedRunGraceMinutes = null,
    bool? RunAgent = null,
    string? AgentPrompt = null,
    int? AgentTimeoutMs = null);

/// <summary>
/// <c>automation.edit</c> 的入参。<see cref="Workspace"/> 只用于定位作业；
/// 改目标工作区用 <see cref="Target"/>（不传保持原目标）。
/// 所有可空字段传 null 表示保持原值。
/// </summary>
public sealed record SuperagentAutomationEdit(
    string Id,
    string? Workspace,
    string? Name,
    string? Prompt,
    string? Cron,
    string? ScheduleKind,
    bool? Enabled,
    string? Target = null,
    IReadOnlyList<string>? Channels = null,
    string? Precheck = null,
    string? Task = null,
    string? Script = null,
    string? Input = null,
    bool? ReuseSession = null,
    int? MissedRunGraceMinutes = null,
    bool? RunAgent = null,
    string? AgentPrompt = null,
    int? AgentTimeoutMs = null);

/// <summary>
/// <c>automation.get</c> / <c>automation.edit</c> 的纯逻辑：定位、字段合并、目标校验与完整投影。
/// 持久化仍由调用方走 <see cref="AutomationService.UpsertJob"/> / <c>DeleteJob</c>，这里不改服务语义。
/// </summary>
internal static class SuperagentAutomationCapability
{
    /// <summary>按 id + 工作区定位；<paramref name="workspace"/> 为空时在全部作业里查找。</summary>
    public static CronJob? Find(IReadOnlyList<CronJob> jobs, string id, string? workspace)
    {
        var target = NormalizeKey(workspace);
        return jobs.FirstOrDefault(job =>
            string.Equals(job.Id, id, StringComparison.OrdinalIgnoreCase) &&
            (target.Length == 0 ||
             string.Equals(NormalizeKey(job.Workspace), target, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>工作区比较键：sentinel 归一化，真实路径优先用已存在的绝对路径。</summary>
    public static string NormalizeKey(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return "";
        var text = workspace.Trim();
        if (AutomationService.IsSuperTarget(text)) return AutomationService.SuperTarget;
        if (AutomationService.IsAllWorkspacesTarget(text)) return AutomationService.AllWorkspacesTarget;
        if (AutomationService.IsControlTarget(text)) return AutomationService.ControlTarget;
        return WorkspaceLauncher.Normalize(text) ?? text.TrimEnd('\\', '/');
    }

    /// <summary>完整字段投影（<c>automation.get</c>）：list 刻意不返回的正文在这里给出。</summary>
    public static JsonObject Detail(CronJob job) => new()
    {
        ["id"] = job.Id,
        ["name"] = job.Name,
        ["cron"] = job.Cron,
        ["trigger"] = job.Trigger,
        ["workspace"] = job.Workspace,
        ["enabled"] = job.Enabled,
        ["lastRun"] = job.LastRun?.ToString("O"),
        ["nextRun"] = job.NextRun?.ToString("O"),
        ["prompt"] = job.Prompt,
        ["task"] = job.Task,
        ["script"] = job.Script,
        ["input"] = job.Input,
        ["effectiveInput"] = job.EffectiveInput,
        ["precheck"] = job.Precheck,
        ["channels"] = job.Channels is { Count: > 0 }
            ? new JsonArray([.. job.Channels.Select(channel => (JsonNode?)JsonValue.Create(channel))])
            : null,
        ["reuseSession"] = job.ReuseSession,
        ["missedRunGraceMinutes"] = job.MissedRunGraceMinutes,
        ["runAgent"] = job.RunAgent,
        ["agentPrompt"] = job.AgentPrompt,
        ["agentTimeoutMs"] = job.AgentTimeoutMs,
        ["action"] = job.Action?.ToJson(),
    };

    /// <summary>
    /// 合并一次编辑：未传字段保持原值，空文本字段清除，可空数字 &lt;= 0 清除。
    /// 目标工作区与触发方式的组合在这里做唯一一次校验。
    /// </summary>
    public static (CronJob? Next, string? ErrorCode, string? Message) Merge(
        CronJob job, SuperagentAutomationEdit edit, string nextWorkspace)
    {
        var trigger = string.IsNullOrWhiteSpace(edit.ScheduleKind)
            ? job.Trigger
            : edit.ScheduleKind.Trim().ToLowerInvariant();
        if (trigger is not ("cron" or "turn"))
            return (null, "AUTOMATION_BAD_ARGS", "scheduleKind 只能是 cron 或 turn");

        if (AutomationService.IsControlTarget(nextWorkspace))
            return (null, "AUTOMATION_BAD_ARGS", "@control 是内部目标，不能把作业改到该工作区");
        if (AutomationService.IsAllWorkspacesTarget(nextWorkspace) && trigger != "turn")
            return (null, "AUTOMATION_BAD_ARGS", "@all 只支持 Primary 回合触发（cron 跨工作区请用 @super）");
        if (AutomationService.IsSuperTarget(nextWorkspace) && trigger != "cron")
            return (null, "AUTOMATION_BAD_ARGS", "@super 只支持定时触发");
        if (job.Action is not null && trigger != "cron")
            return (null, "AUTOMATION_BAD_ARGS", "启停作业只支持定时触发");

        var name = string.IsNullOrWhiteSpace(edit.Name) ? job.Name : edit.Name.Trim();
        if (name.Length == 0)
            return (null, "AUTOMATION_BAD_ARGS", "name 不能为空");

        var prompt = edit.Prompt ?? job.Prompt;
        var task = Pick(edit.Task, job.Task);
        var script = Pick(edit.Script, job.Script);
        if (prompt.Trim().Length == 0 && string.IsNullOrWhiteSpace(task) && string.IsNullOrWhiteSpace(script))
            return (null, "AUTOMATION_BAD_ARGS", "prompt 不能为空（脚本 / 任务作业可只填 script / task）");

        var reuseSession = edit.ReuseSession ?? job.ReuseSession;
        var runAgent = edit.RunAgent ?? job.RunAgent;
        var precheck = Pick(edit.Precheck, job.Precheck);
        if (AutomationService.IsSuperTarget(nextWorkspace) &&
            (task is not null || script is not null || precheck is not null || reuseSession || runAgent))
            return (null, "AUTOMATION_BAD_ARGS",
                "Super 目标只支持纯提示词定时作业：不支持 task / script / precheck / reuseSession / runAgent");

        if (AutomationService.ValidateCrossWorkspaceScript(nextWorkspace, script) is { } scriptError)
            return (null, "AUTOMATION_BAD_SCRIPT_PATH", scriptError);

        var cron = string.IsNullOrWhiteSpace(edit.Cron) ? job.Cron : edit.Cron.Trim();
        if (trigger == "cron")
        {
            if (cron.Length == 0)
                return (null, "AUTOMATION_BAD_ARGS", "cron 作业必须提供 cron");
            if (!CronExpression.TryParse(cron, out _, out var cronError))
                return (null, "AUTOMATION_BAD_CRON", cronError ?? "cron 表达式无效");
        }

        var input = edit.Input is null ? job.Input : edit.Input.Trim();
        if (input.Length > 0 &&
            !string.Equals(input, "none", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(input, "primaryOutput", StringComparison.OrdinalIgnoreCase))
            return (null, "AUTOMATION_BAD_ARGS", "input 只能是 none 或 primaryOutput（空串 = 清除）");
        if (string.Equals(input, "primaryOutput", StringComparison.OrdinalIgnoreCase)) input = "primaryOutput";
        else if (string.Equals(input, "none", StringComparison.OrdinalIgnoreCase)) input = "none";

        var next = job with
        {
            Name = name,
            Cron = trigger == "turn" ? "" : cron,
            Prompt = prompt,
            Workspace = nextWorkspace,
            Enabled = edit.Enabled ?? job.Enabled,
            Trigger = trigger,
            Precheck = precheck,
            ReuseSession = reuseSession,
            MissedRunGraceMinutes = edit.MissedRunGraceMinutes is { } grace ? Math.Max(0, grace) : job.MissedRunGraceMinutes,
            Task = task,
            Script = script,
            Input = input,
            Channels = edit.Channels is null ? job.Channels : [.. edit.Channels],
            RunAgent = runAgent,
            AgentPrompt = Pick(edit.AgentPrompt, job.AgentPrompt),
            AgentTimeoutMs = edit.AgentTimeoutMs is { } timeout ? (timeout > 0 ? timeout : null) : job.AgentTimeoutMs,
        };
        return (next, null, null);
    }

    /// <summary>null = 保持原值；空白串 = 清除；其余去首尾空白。</summary>
    private static string? Pick(string? value, string? current) =>
        value is null ? current : (string.IsNullOrWhiteSpace(value) ? null : value.Trim());
}
