using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Services.Orchestrator;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Goal/Plan 面板里的「编排状态」一行（主任务或一个次要任务）。
/// 每次快照重建，不做增量绑定：步骤数量少（≤ 10 行），重建比逐字段 INPC 更稳。
/// </summary>
public sealed class OrchestratorStepViewModel
{
    public OrchestratorStepViewModel(OrchestratorStatusStep step)
    {
        Id = step.Id;
        Title = step.Title;
        Primary = step.Primary;
        AssigneeText = step.Primary ? "Primary task" : step.Assignee;
        Status = step.Status;
        Reason = step.Reason ?? "";
        StatusText = step.Status switch
        {
            "pending" => "Waiting",
            "running" => "Running",
            "done" => "Done",
            "error" => "Failed",
            "skipped" => "Skipped",
            "cancelled" => "Cancelled",
            _ => step.Status,
        };
    }

    public string Id { get; }
    public string Title { get; }
    public bool Primary { get; }
    public string AssigneeText { get; }
    public string Status { get; }
    public string Reason { get; }
    public string StatusText { get; }
    public bool IsRunning => Status == "running";
    public bool IsDone => Status == "done";
    public bool IsFailed => Status == "error";
    public bool IsSkippedOrCancelled => Status is "skipped" or "cancelled";
    public bool HasReason => Reason.Length > 0;
}

/// <summary>
/// 编排状态的单一快照（对齐 ChatACP 2026-11-26：取消独立状态气泡，编排状态并入 Goal/Plan 面板）。
/// 面板只保留最新一份；规划期由宿主直接 <see cref="Apply(string,string,string,string,string?)"/>，
/// 运行期由 <see cref="Apply(OrchestratorRunState)"/> 覆盖。
/// </summary>
public sealed partial class OrchestratorPanelViewModel : ObservableObject
{
    public OrchestratorPanelViewModel(string planId = "op-pending") => PlanId = planId;

    public string PlanId { get; private set; }

    /// <summary>停止键入口（宿主注入：停规划回合 / 停双通道 / 停复核派发）。</summary>
    public Action? StopRequested { get; set; }

    [ObservableProperty] private string _title = "Orchestration · Planning";

    [ObservableProperty] private string _detail = "";

    [ObservableProperty] private string _status = "planning";

    [ObservableProperty] private string _goal = "";

    [ObservableProperty] private string _verdict = "";

    [ObservableProperty] private string _progressText = "";

    public ObservableCollection<OrchestratorStepViewModel> Steps { get; } = [];

    public bool CanStop => Status is "planning" or "running" or "reviewing";

    public bool IsDone => Status == "done";

    public bool IsFailed => Status is "error" or "review_failed" or "rejected";

    public bool ShowSpinner => Status is "planning" or "running" or "reviewing";

    public bool HasDetail => Detail.Length > 0;

    public bool HasGoal => Goal.Length > 0;

    public bool HasVerdict => Verdict.Length > 0;

    public bool HasSteps => Steps.Count > 0;

    public string StatusText => Status switch
    {
        "planning" => "Planning",
        "running" => "Running",
        "reviewing" => "Reviewing",
        "done" => "Done",
        "review_failed" => "Review failed",
        "rejected" => "Plan rejected",
        "cancelled" => "Cancelled",
        _ => "Failed",
    };

    /// <summary>折叠 pill 上的附加段（完成数 / 总数；没有步骤时为空）。</summary>
    public string PillText => ProgressText.Length > 0 ? "Orchestration " + ProgressText : "Orchestration";

    /// <summary>规划期快照（<see cref="OrchestratorService.Start"/> 之前卡片已可见）。</summary>
    public void Apply(string title, string detail, string status, string goal, string? verdict)
    {
        Title = title;
        Detail = detail;
        Status = status;
        Goal = goal;
        Verdict = verdict ?? "";
        ProgressText = "";
        Steps.Clear();
        NotifyDerived();
    }

    /// <summary>运行期快照：状态、detail、进度与步骤行整体替换（只保留最新一份）。</summary>
    public void Apply(OrchestratorRunState snapshot)
    {
        if (!string.Equals(PlanId, snapshot.PlanId, StringComparison.Ordinal))
        {
            PlanId = snapshot.PlanId;
            OnPropertyChanged(nameof(PlanId));
        }
        Title = snapshot.Title;
        Detail = snapshot.Detail;
        Status = snapshot.Status switch
        {
            OrchestratorStatus.Planning => "planning",
            OrchestratorStatus.Running => "running",
            OrchestratorStatus.Reviewing => "reviewing",
            OrchestratorStatus.Done => "done",
            OrchestratorStatus.ReviewFailed => "review_failed",
            OrchestratorStatus.Rejected => "rejected",
            OrchestratorStatus.Cancelled => "cancelled",
            _ => "error",
        };
        Goal = snapshot.Goal;
        Verdict = snapshot.Verdict ?? "";
        ProgressText = snapshot.ProgressText;
        Steps.Clear();
        foreach (var step in snapshot.Steps) Steps.Add(new OrchestratorStepViewModel(step));
        NotifyDerived();
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(HasGoal));
        OnPropertyChanged(nameof(HasVerdict));
        OnPropertyChanged(nameof(HasSteps));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(PillText));
    }

    [RelayCommand] private void Stop() => StopRequested?.Invoke();
}
