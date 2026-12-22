using System;
using System.Collections.Generic;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Chat 顶栏的 Automation 主回合后任务闪电标记：按当前会话显示最近一次状态，
/// 弹层列出当前工作区生效的已启用主回合后任务（含所有工作区的 @all 任务）。
/// </summary>
public partial class MainWindowViewModel
{
    [ObservableProperty] private bool _automationTurnRunning;
    [ObservableProperty] private bool _automationTurnPassed;
    [ObservableProperty] private bool _automationTurnFailed;
    [ObservableProperty] private string _automationTurnTooltip = "Automation 主回合后任务";
    [ObservableProperty] private IReadOnlyList<AutomationTurnJobRow> _automationTurnJobs = [];
    [ObservableProperty] private bool _hasAutomationTurnJobs;
    [ObservableProperty] private string _automationTurnCountText = "";
    [ObservableProperty] private string _automationTurnSessionStatusText = "当前会话：未运行";
    [ObservableProperty] private bool _automationTurnSessionRunning;
    [ObservableProperty] private bool _automationTurnSessionPassed;
    [ObservableProperty] private bool _automationTurnSessionFailed;

    private void RefreshAutomationTurnMarker()
    {
        try
        {
            var service = _state.Automation;
            var jobs = service.ActiveTurnJobs;
            var rows = new List<AutomationTurnJobRow>(jobs.Count);
            foreach (var job in jobs)
            {
                var title = string.IsNullOrWhiteSpace(job.Name) ? job.Id : job.Name;
                var scope = AutomationService.IsAllWorkspacesTarget(job.Workspace) ? "所有工作区" : "当前工作区";
                var target = !string.IsNullOrWhiteSpace(job.Task) ? "task · " + job.Task
                    : !string.IsNullOrWhiteSpace(job.Script) ? "script · " + job.Script
                    : job.WantsPush ? "推送主回合输出" : "回合提醒";
                var meta = $"{scope} · {target}";
                rows.Add(new AutomationTurnJobRow(title, meta, title + "\n" + meta));
            }
            AutomationTurnJobs = rows;
            HasAutomationTurnJobs = rows.Count > 0;
            AutomationTurnCountText = rows.Count > 0 ? $"已启用 {rows.Count} 个" : "";

            AutomationService.TurnSessionStatus? latest = null;
            var sessionId = _activeSession?.SessionId;
            if (!string.IsNullOrEmpty(sessionId)
                && service.TryGetTurnSessionStatus(sessionId, out var found))
                latest = found;
            var tone = latest is null ? "idle" : ToneOf(latest.Status);
            AutomationTurnRunning = tone == "running";
            AutomationTurnPassed = tone == "passed";
            AutomationTurnFailed = tone == "failed";

            if (latest is null)
            {
                AutomationTurnSessionStatusText = "当前会话：未运行";
                AutomationTurnSessionRunning = false;
                AutomationTurnSessionPassed = false;
                AutomationTurnSessionFailed = false;
                AutomationTurnTooltip = rows.Count == 0
                    ? "Automation 主回合后任务：当前工作区没有启用的任务"
                    : $"Automation 主回合后任务：{rows.Count} 个启用 · 当前会话未运行";
            }
            else
            {
                var label = StatusLabel(latest.Status);
                AutomationTurnSessionStatusText = $"当前会话：{label} · {latest.JobName}";
                AutomationTurnSessionRunning = tone == "running";
                AutomationTurnSessionPassed = tone == "passed";
                AutomationTurnSessionFailed = tone == "failed";
                AutomationTurnTooltip = $"Automation 主回合后任务：{label} · {latest.JobName}";
            }
        }
        catch (Exception)
        {
            AutomationTurnJobs = [];
            HasAutomationTurnJobs = false;
            AutomationTurnCountText = "";
            AutomationTurnRunning = false;
            AutomationTurnPassed = false;
            AutomationTurnFailed = false;
            AutomationTurnSessionStatusText = "当前会话：未运行";
            AutomationTurnSessionRunning = false;
            AutomationTurnSessionPassed = false;
            AutomationTurnSessionFailed = false;
            AutomationTurnTooltip = "Automation 主回合后任务";
        }
    }

    private static string ToneOf(string? status) => status switch
    {
        "running" or "agent_running" => "running",
        "passed" or "pushed" or "agent_done" => "passed",
        "failed" or "error" or "push_failed" => "failed",
        _ => "idle",
    };

    private static string StatusLabel(string? status) => status switch
    {
        "running" => "运行中",
        "agent_running" => "agent 运行中",
        "passed" or "pushed" or "agent_done" => "运行完成",
        "failed" or "error" => "出错",
        "push_failed" => "推送失败",
        _ => "未运行",
    };
}
