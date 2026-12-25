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
    [ObservableProperty] private string _automationTurnTooltip = "Automation · after primary turn";
    [ObservableProperty] private IReadOnlyList<AutomationTurnJobRow> _automationTurnJobs = [];
    [ObservableProperty] private bool _hasAutomationTurnJobs;
    [ObservableProperty] private string _automationTurnCountText = "";
    [ObservableProperty] private string _automationTurnSessionStatusText = "Session: not running";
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
                var scope = AutomationService.IsAllWorkspacesTarget(job.Workspace) ? "All workspaces" : "Current workspace";
                var target = !string.IsNullOrWhiteSpace(job.Task) ? "task · " + job.Task
                    : !string.IsNullOrWhiteSpace(job.Script) ? "script · " + job.Script
                    : job.WantsPush ? "Push primary-turn output" : "Turn reminder";
                var meta = $"{scope} · {target}";
                rows.Add(new AutomationTurnJobRow(title, meta, title + "\n" + meta));
            }
            AutomationTurnJobs = rows;
            HasAutomationTurnJobs = rows.Count > 0;
            AutomationTurnCountText = rows.Count > 0 ? $"{rows.Count} enabled" : "";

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
                AutomationTurnSessionStatusText = "Session: not running";
                AutomationTurnSessionRunning = false;
                AutomationTurnSessionPassed = false;
                AutomationTurnSessionFailed = false;
                AutomationTurnTooltip = rows.Count == 0
                    ? "Automation · after primary turn: no enabled jobs in this workspace"
                    : $"Automation · after primary turn: {rows.Count} enabled · session not running";
            }
            else
            {
                var label = StatusLabel(latest.Status);
                AutomationTurnSessionStatusText = $"Session: {label} · {latest.JobName}";
                AutomationTurnSessionRunning = tone == "running";
                AutomationTurnSessionPassed = tone == "passed";
                AutomationTurnSessionFailed = tone == "failed";
                AutomationTurnTooltip = $"Automation · after primary turn: {label} · {latest.JobName}";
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
            AutomationTurnSessionStatusText = "Session: not running";
            AutomationTurnSessionRunning = false;
            AutomationTurnSessionPassed = false;
            AutomationTurnSessionFailed = false;
            AutomationTurnTooltip = "Automation · after primary turn";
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
        "running" => "Running",
        "agent_running" => "Agent running",
        "passed" or "pushed" or "agent_done" => "Completed",
        "failed" or "error" => "Error",
        "push_failed" => "Push failed",
        _ => "Not running",
    };
}
