using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>自动化页「关联工作区」下拉的一项。</summary>
public sealed record AutomationWorkspaceOption(string Path, string Name)
{
    public string Display => Name;
}

/// <summary>「启停主作业」动作的目标作业下拉项。</summary>
public sealed record AutomationJobOption(string Id, string Name)
{
    public string Display => Name;
}

/// <summary>自动化任务列表的一行（cron 作业的展示投影，随共享表刷新重建）。</summary>
public sealed class AutomationTaskRow
{
    public AutomationTaskRow(CronJob job, string workspaceName)
    {
        Job = job;
        WorkspaceName = workspaceName;
        Name = string.IsNullOrWhiteSpace(job.Name) ? FallbackName(job.Prompt) : job.Name;
        Prompt = job.Prompt;
        PromptPreview = GraphemeTruncation.Truncate(job.Prompt.Replace('\n', ' ').Trim(), 110);
        Enabled = job.Enabled;
        Schedule = job.IsTurn ? "主回合后" : AutomationPageViewModel.DescribeCron(job.Cron);
        NextText = job.NextRun is { } next ? next.ToLocalTime().ToString("MM-dd HH:mm") : "—";
        LastText = job.LastRun is { } last ? last.ToLocalTime().ToString("MM-dd HH:mm") : "从未运行";
        TargetText = job.Action is { } action
            ? $"启停作业 · {action.TargetId} → {(action.Enabled ? "打开" : "关闭")}"
            : AutomationService.IsAllWorkspacesTarget(job.Workspace)
                ? (job.IsTurn ? "主回合 · 所有工作区" : "所有工作区 · cron 不派发")
            : AutomationService.IsSuperTarget(job.Workspace) ? "Super agent 回合"
            : !string.IsNullOrWhiteSpace(job.Task) ? "task: " + job.Task
            : !string.IsNullOrWhiteSpace(job.Script) ? "script: " + job.Script
            : "提醒";
        MetaText = $"{Schedule} · {TargetText} · 下次 {NextText} · 上次 {LastText}";
        LastStatus = job.LastStatus ?? "";
        Detail = job.Detail ?? "";
    }

    public CronJob Job { get; }

    public string Id => Job.Id;

    public string Workspace => Job.Workspace;

    public string WorkspaceName { get; }

    public string Name { get; }

    public string Prompt { get; }

    public string PromptPreview { get; }

    public bool Enabled { get; }

    public string EnabledText => Enabled ? "已开启" : "已暂停";

    public string ToggleText => Enabled ? "暂停任务" : "开启任务";

    public string Schedule { get; }

    public string NextText { get; }

    public string LastText { get; }

    public string TargetText { get; }

    public string MetaText { get; }

    /// <summary>最近一次运行状态（对齐 ChatACP <c>CronJobState.lastStatus</c>；空串 = 未运行过）。</summary>
    public string LastStatus { get; }

    /// <summary>最近一次运行的详情（exit 码 + 日志路径 / 无法解析 / agent 结果）。</summary>
    public string Detail { get; }

    public bool HasLastStatus => LastStatus.Length > 0;

    public bool HasDetail => Detail.Length > 0;

    public bool StatusOk => LastStatus is "passed" or "pushed";

    public bool StatusErr => HasLastStatus && !StatusOk;

    private static string FallbackName(string prompt)
    {
        var line = prompt.Replace("\r", "").Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
        if (string.IsNullOrEmpty(line)) return "未命名任务";
        return GraphemeTruncation.Truncate(line, 26);
    }
}

/// <summary>
/// 顶层「自动化任务」页：跨工作区的 cron 作业列表、筛选、搜索与新建 / 编辑抽屉。
/// 数据仍写 <c>~/.chatacp/cron.json</c>（与 ChatACP / 旧自动化面板同一份），这里只换层级与形态。
/// </summary>
public sealed partial class AutomationPageViewModel : ObservableObject
{
    private readonly Func<IReadOnlyList<AutomationWorkspaceOption>> _workspaces;
    private readonly Func<string> _currentCwd;
    private readonly Action _close;
    private readonly Action<string>? _toast;
    private readonly IUiDispatcher _ui;
    private readonly IUiTimer _refreshTimer;
    private readonly Func<AutomationPanelViewModel?>? _activeToolsPanel;
    private readonly Action? _openChannels;
    private List<AutomationTaskRow> _all = [];

    public AutomationPageViewModel(Func<IReadOnlyList<AutomationWorkspaceOption>> workspaces,
        Func<string> currentCwd, Action close, Action<string>? toast = null,
        IUiDispatcher? ui = null, IUiScheduler? scheduler = null,
        Func<AutomationPanelViewModel?>? activeToolsPanel = null, Action? openChannels = null)
    {
        _workspaces = workspaces;
        _currentCwd = currentCwd;
        _close = close;
        _toast = toast;
        _activeToolsPanel = activeToolsPanel;
        _openChannels = openChannels;
        _ui = ui ?? UiDefaults.Ui;
        // 共享表可能从调度线程变更：只置脏标记，由 UI 定时器合并刷新（连续增删只刷一次）。
        AutomationService.ChangedShared += MarkDirty;
        // 计时器只在共享表变更后短时运行：空闲时不留下 4 次/秒的唤醒（CPU 与耗电）。
        _refreshTimer = (scheduler ?? UiDefaults.Scheduler)
            .Create(TimeSpan.FromMilliseconds(250), FlushDirty);
        _refreshTimer.Stop();
        RefreshWorkspaces();
        Refresh();
    }

    private volatile bool _dirty;
    private bool _disposed;

    private void MarkDirty()
    {
        if (_disposed) return;
        _dirty = true;
        _ui.Post(() =>
        {
            if (!_dirty) return;
            if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
            FlushDirty();
        }, UiDispatchPriority.Background);
    }

    private void FlushDirty()
    {
        if (!_dirty)
        {
            if (_refreshTimer.IsEnabled) _refreshTimer.Stop();
            return;
        }
        _dirty = false;
        Refresh();
        if (_refreshTimer.IsEnabled) _refreshTimer.Stop();
    }

    // ── 列表 ──

    public ObservableCollection<AutomationTaskRow> Tasks { get; } = [];

    public ObservableCollection<string> Filters { get; } = ["已开启", "已暂停", "全部"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAll))]
    private int _filterIndex;

    public bool IsAll => FilterIndex == 2;

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private int _enabledCount;

    [ObservableProperty]
    private int _pausedCount;

    public bool HasTasks => Tasks.Count > 0;

    public bool IsEmpty => Tasks.Count == 0;

    public string EmptyTitle => SearchText.Trim().Length > 0
        ? "没有匹配的自动化任务"
        : FilterIndex == 1 ? "没有已暂停的自动化任务" : "没有已开启的自动化任务";

    public string EmptyHint => "让 agent 按计划自动执行：会话摘要、代码巡检、日报整理。";

    public string CountText => $"{EnabledCount} 个已开启 · {PausedCount} 个已暂停";

    partial void OnFilterIndexChanged(int value) => Refresh();

    partial void OnSearchTextChanged(string value) => Refresh();

    [RelayCommand]
    private void Refresh()
    {
        PendingDeleteTask = null;
        var all = AutomationService.AllJobs;
        var names = _workspaces().ToDictionary(w => w.Path, w => w.Name, StringComparer.OrdinalIgnoreCase);
        _all = all.Select(j => new AutomationTaskRow(j, WorkspaceName(names, j.Workspace)))
            .OrderByDescending(r => r.Enabled)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        EnabledCount = _all.Count(r => r.Enabled);
        PausedCount = _all.Count(r => !r.Enabled);
        var needle = SearchText.Trim();
        IEnumerable<AutomationTaskRow> view = _all;
        view = FilterIndex switch
        {
            0 => view.Where(r => r.Enabled),
            1 => view.Where(r => !r.Enabled),
            _ => view,
        };
        if (needle.Length > 0)
        {
            view = view.Where(r =>
                r.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || r.Prompt.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || r.Schedule.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || r.WorkspaceName.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }
        Tasks.Clear();
        foreach (var row in view) Tasks.Add(row);
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(ToolsPanel));
        RefreshTargetJobs();
    }

    /// <summary>当前工作区的提醒 / 验证 / 快照面板；切工作区后由 Refresh 重新广播。</summary>
    public AutomationPanelViewModel? ToolsPanel => _activeToolsPanel?.Invoke();

    [ObservableProperty]
    private bool _toolsOpen;

    [RelayCommand]
    private void ToggleTools() => ToolsOpen = !ToolsOpen;

    [RelayCommand]
    private void CloseTools() => ToolsOpen = false;

    private static string WorkspaceName(IReadOnlyDictionary<string, string> names, string path)
    {
        if (AutomationService.IsSuperTarget(path)) return "Super Agent";
        if (AutomationService.IsAllWorkspacesTarget(path)) return "所有工作区";
        if (AutomationService.IsControlTarget(path)) return "全局控制";
        if (names.TryGetValue(path, out var name)) return name;
        if (string.IsNullOrEmpty(path)) return "未绑定工作区";
        try { return Path.GetFileName(path.TrimEnd('\\', '/')); }
        catch { return path; }
    }

    // ── 行操作 ──

    [RelayCommand]
    private void Toggle(AutomationTaskRow? row)
    {
        if (row is null) return;
        AutomationService.SetJobEnabled(row.Id, row.Workspace, !row.Enabled);
        StatusText = row.Enabled ? $"已暂停「{row.Name}」" : $"已开启「{row.Name}」";
    }

    [RelayCommand]
    private void RunNow(AutomationTaskRow? row)
    {
        if (row is null) return;
        var superTarget = AutomationService.IsSuperTarget(row.Workspace);
        var action = row.Job.Action;
        var allTurn = row.Job.IsTurn && AutomationService.IsAllWorkspacesTarget(row.Workspace);
        StatusText = AutomationService.FireNow(row.Id, row.Workspace)
            ? action is not null
                ? $"已执行「{row.Name}」：目标 {action.TargetId} → {(action.Enabled ? "打开" : "关闭")}"
                : allTurn
                    ? $"已用激活会话的最后一条回答推送「{row.Name}」"
                : superTarget
                    ? $"已请求派发「{row.Name}」：Super agent 空闲时开回合，忙则排队"
                : row.Job.IsTurn
                    ? $"已触发「{row.Name}」：使用激活会话的最后一条回答（无会话时用默认正文）"
                    : $"已触发「{row.Name}」：脚本作业已开始执行，提醒已投递"
            : action is not null
                ? $"触发失败：「{row.Name}」启停动作未执行"
                : allTurn
                    ? $"触发失败：「{row.Name}」没有驻留工作区可提供会话输入"
                : superTarget
                    ? $"触发失败：「{row.Name}」未派发（Super agent 未就绪或作业已停用）"
                    : $"触发失败：目标工作区未驻留（{row.WorkspaceName}）";
    }

    /// <summary>X-06：待确认删除的自动化任务（先挂确认条，确认后才删除）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingDeleteTask))]
    [NotifyPropertyChangedFor(nameof(PendingDeleteTaskText))]
    private AutomationTaskRow? _pendingDeleteTask;

    public bool HasPendingDeleteTask => PendingDeleteTask is not null;

    public string PendingDeleteTaskText => PendingDeleteTask is null
        ? ""
        : $"确认删除自动化任务「{PendingDeleteTask.Name}」？任务定义与排期会从该工作区移除，不可恢复。";

    [RelayCommand]
    private void RequestDelete(AutomationTaskRow? row)
    {
        if (row is null) return;
        PendingDeleteTask = row;
    }

    [RelayCommand]
    private void CancelDelete() => PendingDeleteTask = null;

    [RelayCommand]
    private void ConfirmDelete()
    {
        var row = PendingDeleteTask;
        if (row is null) return;
        PendingDeleteTask = null;
        StatusText = AutomationService.DeleteJob(row.Id, row.Workspace)
            ? $"已删除「{row.Name}」"
            : $"删除失败：「{row.Name}」已不存在";
        Refresh();
    }

    // ── 新建 / 编辑抽屉 ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DrawerTitle))]
    private bool _drawerOpen;

    [ObservableProperty]
    private string _editingId = "";

    [ObservableProperty]
    private string _draftName = "";

    [ObservableProperty]
    private string _draftPrompt = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSuperTarget))]
    [NotifyPropertyChangedFor(nameof(ShowCronOptions))]
    [NotifyPropertyChangedFor(nameof(ShowTaskTarget))]
    [NotifyPropertyChangedFor(nameof(ShowAgentSegment))]
    [NotifyPropertyChangedFor(nameof(ShowTurnValidation))]
    [NotifyPropertyChangedFor(nameof(ShowChannels))]
    private AutomationWorkspaceOption? _draftWorkspace;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustom))]
    private int _draftRepeatIndex = 1;

    [ObservableProperty]
    private string _draftTime = "09:00";

    [ObservableProperty]
    private int _draftWeekday;

    [ObservableProperty]
    private string _draftCron = "0 9 * * *";

    [ObservableProperty]
    private bool _draftEnabled = true;

    /// <summary>F6：前置检查命令（PowerShell 语义）；空 = 不检查，非零退出跳过本次。</summary>
    [ObservableProperty]
    private string _draftPrecheck = "";

    /// <summary>F6：到点直接续到当前空闲会话，而不是只填输入框。</summary>
    [ObservableProperty]
    private bool _draftReuseSession;

    /// <summary>F6：错点超过该分钟数直接跳过；0 = 不启用宽限。</summary>
    [ObservableProperty]
    private string _draftGraceMinutes = "0";

    // ── agent 段（ChatACP cronScheduler runAgent / agentPrompt / agentTimeoutMs，54a7c14）──

    /// <summary>脚本跑完后把日志<b>路径</b>交给 agent 分析，卡片正文换成 agent 的结论。</summary>
    [ObservableProperty]
    private bool _draftRunAgent;

    /// <summary>交给 agent 的提示词模板；<c>{logPath}</c> 会被替换成本次日志路径。</summary>
    [ObservableProperty]
    private string _draftAgentPrompt = "";

    /// <summary>agent 段超时（分钟，界面上按分钟填，落盘是毫秒）；空 = 默认 3 分钟。</summary>
    [ObservableProperty]
    private string _draftAgentTimeoutMinutes = "";

    /// <summary>agent 段只对脚本/任务作业有意义（turn 作业的卡片正文本来就是 Primary 输出）。</summary>
    public bool ShowAgentSegment => !IsTurnJob && !IsSuperTarget && !IsCrossWorkspaceTarget && !IsJobToggleJob;

    /// <summary>turn 校验失败回传原会话（对齐 ChatACP validation fix，仅 Primary 作业可见）。</summary>
    public bool ShowTurnValidation => IsTurnJob && !IsSuperTarget && !IsJobToggleJob &&
        (!string.IsNullOrWhiteSpace(DraftTask) || !string.IsNullOrWhiteSpace(DraftScript));

    /// <summary>cron 目标直选 Super Agent。</summary>
    public bool IsSuperTarget => AutomationService.IsSuperTarget(DraftWorkspace?.Path);

    /// <summary>跨所有工作区的 Primary 回合（turn 专用）。</summary>
    public bool IsCrossWorkspaceTarget => AutomationService.IsAllWorkspacesTarget(DraftWorkspace?.Path);

    public bool ShowCronOptions => ShowSchedule && !IsSuperTarget && !IsJobToggleJob;

    public bool ShowTaskTarget => IsTurnJob && !IsSuperTarget && !IsJobToggleJob;

    public bool ShowChannels => !IsJobToggleJob;

    public bool ShowTrigger => !IsJobToggleJob;

    public bool ShowPrompt => !IsJobToggleJob;

    /// <summary>启停作业动作不暴露工作区；内部写 @control。</summary>
    public bool ShowWorkspace => !IsJobToggleJob;

    public IReadOnlyList<string> ActionOptions { get; } = ["提示词 / 脚本", "启停主作业"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsJobToggleJob))]
    [NotifyPropertyChangedFor(nameof(ShowAgentSegment))]
    [NotifyPropertyChangedFor(nameof(ShowTurnValidation))]
    [NotifyPropertyChangedFor(nameof(ShowCronOptions))]
    [NotifyPropertyChangedFor(nameof(ShowTaskTarget))]
    [NotifyPropertyChangedFor(nameof(ShowChannels))]
    [NotifyPropertyChangedFor(nameof(ShowTrigger))]
    [NotifyPropertyChangedFor(nameof(ShowPrompt))]
    [NotifyPropertyChangedFor(nameof(ShowWorkspace))]
    private int _draftActionIndex;

    /// <summary>到点直接启停 Task 1，而不是发提示词。</summary>
    public bool IsJobToggleJob => DraftActionIndex == 1;

    public IReadOnlyList<string> TargetEnabledOptions { get; } = ["到点打开任务", "到点关闭任务"];

    [ObservableProperty]
    private int _draftTargetEnabledIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTargetJobs))]
    private IReadOnlyList<AutomationJobOption> _targetJobOptions = [];

    public bool HasTargetJobs => TargetJobOptions.Count > 0;

    [ObservableProperty]
    private AutomationJobOption? _draftTargetJob;

    partial void OnDraftActionIndexChanged(int value)
    {
        if (value == 1)
        {
            DraftTriggerIndex = 0;
            DraftPrecheck = "";
            DraftGraceMinutes = "0";
            DraftReuseSession = false;
            DraftTask = "";
            DraftScript = "";
            DraftRunAgent = false;
            DraftAgentPrompt = "";
            DraftAgentTimeoutMinutes = "";
            DraftChannels = "";
            DraftPrompt = "";
            DraftWorkspace = null;
            RefreshTargetJobs();
        }
        else
        {
            RefreshWorkspaceChoices();
            EnsureDraftWorkspace();
        }
        NotifyActionFlags();
    }

    partial void OnDraftTriggerIndexChanged(int value)
    {
        if (value == 1) DraftInputIndex = 1;
        RefreshWorkspaceChoices();
        EnsureDraftWorkspace();
        NotifyActionFlags();
    }

    partial void OnDraftWorkspaceChanged(AutomationWorkspaceOption? value)
    {
        if (value is not null && AutomationService.IsAllWorkspacesTarget(value.Path))
        {
            if (DraftTriggerIndex != 1) DraftTriggerIndex = 1;
        }
        else if (AutomationService.IsSuperTarget(value?.Path))
        {
            // Super 目标只支持 cron：切回定时并清空脚本面。
            if (DraftTriggerIndex != 0) DraftTriggerIndex = 0;
            DraftPrecheck = "";
            DraftGraceMinutes = "0";
            DraftReuseSession = false;
            DraftTask = "";
            DraftScript = "";
            DraftRunAgent = false;
            DraftAgentPrompt = "";
            DraftAgentTimeoutMinutes = "";
        }
        NotifyActionFlags();
    }

    private void NotifyActionFlags()
    {
        OnPropertyChanged(nameof(IsSuperTarget));
        OnPropertyChanged(nameof(IsCrossWorkspaceTarget));
        OnPropertyChanged(nameof(ShowAgentSegment));
        OnPropertyChanged(nameof(ShowTurnValidation));
        OnPropertyChanged(nameof(ShowCronOptions));
        OnPropertyChanged(nameof(ShowTaskTarget));
        OnPropertyChanged(nameof(ShowChannels));
        OnPropertyChanged(nameof(ShowTrigger));
        OnPropertyChanged(nameof(ShowPrompt));
        OnPropertyChanged(nameof(ShowWorkspace));
    }

    // ── 触发方式与脚本目标（对齐 ChatACP trigger / task / script / input / channels）──

    public IReadOnlyList<string> TriggerOptions { get; } = ["定时", "主回合后"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTurnJob))]
    [NotifyPropertyChangedFor(nameof(ShowSchedule))]
    private int _draftTriggerIndex;

    /// <summary>Primary 回合后触发：不参与 cron 计时，按回合串行执行。</summary>
    public bool IsTurnJob => DraftTriggerIndex == 1;

    public bool ShowSchedule => DraftTriggerIndex == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTurnValidation))]
    private string _draftTask = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTurnValidation))]
    private string _draftScript = "";

    public IReadOnlyList<string> InputOptions { get; } = ["不传输入", "主输出"];

    [ObservableProperty]
    private int _draftInputIndex = 1;

    /// <summary>飞书渠道名（逗号分隔）；空 = 不推送，* / @all = 全部启用渠道。</summary>
    [ObservableProperty]
    private string _draftChannels = "";

    [ObservableProperty]
    private string _draftError = "";

    public string DrawerTitle => EditingId.Length > 0 ? "编辑自动化任务" : "新建自动化任务";

    public bool IsCustom => DraftRepeatIndex == 3;

    public bool ShowWeekday => DraftRepeatIndex == 2;

    public IReadOnlyList<string> RepeatOptions { get; } = ["每小时", "每天", "每周", "自定义 cron"];

    public IReadOnlyList<string> WeekdayOptions { get; } = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    [ObservableProperty]
    private IReadOnlyList<AutomationWorkspaceOption> _workspaceChoices = [];

    partial void OnDraftRepeatIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowWeekday));
        OnPropertyChanged(nameof(IsCustom));
    }

    [RelayCommand]
    private void NewTask()
    {
        EditingId = "";
        DraftName = "";
        DraftPrompt = "";
        DraftActionIndex = 0;
        DraftTriggerIndex = 0;
        DraftTargetJob = null;
        DraftTargetEnabledIndex = 0;
        RefreshWorkspaceChoices();
        DraftWorkspace = WorkspaceChoices.FirstOrDefault(w =>
            string.Equals(w.Path, _currentCwd(), StringComparison.OrdinalIgnoreCase))
            ?? WorkspaceChoices.FirstOrDefault();
        DraftRepeatIndex = 1;
        DraftTime = NextHourText();
        DraftWeekday = (int)DateTime.Now.DayOfWeek;
        DraftCron = "0 9 * * *";
        DraftEnabled = true;
        DraftPrecheck = "";
        DraftReuseSession = false;
        DraftGraceMinutes = "0";
        DraftTask = "";
        DraftScript = "";
        DraftInputIndex = 1;
        DraftChannels = "";
        DraftRunAgent = false;
        DraftAgentPrompt = "";
        DraftAgentTimeoutMinutes = "";
        DraftError = "";
        DrawerOpen = true;
        RefreshTargetJobs();
    }

    [RelayCommand]
    private void EditTask(AutomationTaskRow? row)
    {
        if (row is null) return;
        EditingId = row.Id;
        DraftName = row.Name;
        DraftPrompt = row.Prompt;
        var toggle = row.Job.Action;
        DraftActionIndex = toggle is null ? 0 : 1;
        DraftTriggerIndex = row.Job.IsTurn ? 1 : 0;
        DraftTargetEnabledIndex = toggle?.Enabled == false ? 1 : 0;
        RefreshWorkspaceChoices();
        RefreshTargetJobs();
        if (toggle is not null)
        {
            DraftWorkspace = null;
            var option = TargetJobOptions.FirstOrDefault(o =>
                string.Equals(o.Id, toggle.TargetId, StringComparison.Ordinal));
            if (option is null)
            {
                option = new AutomationJobOption(toggle.TargetId, toggle.TargetId + "（缺失）");
                TargetJobOptions = [.. TargetJobOptions, option];
            }
            DraftTargetJob = option;
        }
        else
        {
            DraftTargetJob = null;
            DraftWorkspace = WorkspaceChoices.FirstOrDefault(w =>
                                string.Equals(w.Path, row.Workspace, StringComparison.OrdinalIgnoreCase))
                            ?? new AutomationWorkspaceOption(row.Workspace, row.Workspace);
        }
        (DraftRepeatIndex, DraftTime, DraftWeekday, DraftCron) = ParseCron(row.Job.Cron);
        DraftEnabled = row.Enabled;
        DraftPrecheck = row.Job.Precheck ?? "";
        DraftReuseSession = row.Job.ReuseSession;
        DraftGraceMinutes = row.Job.MissedRunGraceMinutes.ToString();
        DraftTask = row.Job.Task ?? "";
        DraftScript = row.Job.Script ?? "";
        DraftInputIndex = row.Job.EffectiveInput == "primaryOutput" ? 1 : 0;
        DraftChannels = row.Job.Channels is { Count: > 0 } ? string.Join(", ", row.Job.Channels) : "";
        DraftRunAgent = row.Job.RunAgent;
        DraftAgentPrompt = row.Job.AgentPrompt ?? "";
        DraftAgentTimeoutMinutes = row.Job.AgentTimeoutMs is { } ms && ms > 0
            ? (ms / 60_000.0).ToString("0.##")
            : "";
        DraftError = "";
        DrawerOpen = true;
        NotifyActionFlags();
    }

    [RelayCommand]
    private void CloseDrawer()
    {
        DrawerOpen = false;
        DraftError = "";
    }

    [RelayCommand]
    private void Save()
    {
        var name = DraftName.Trim();
        if (name.Length == 0) { DraftError = "请填写任务名称"; return; }

        // 启停主作业：只落 cron + jobToggle，不要求提示词 / 工作区 / 渠道。
        if (IsJobToggleJob)
        {
            if (DraftTargetJob is null) { DraftError = "请选择要启停的主作业"; return; }
            if (string.Equals(EditingId, DraftTargetJob.Id, StringComparison.Ordinal))
            {
                DraftError = "目标作业不能是任务自身";
                return;
            }
            if (BuildCron(out var toggleError) is not { } toggleCron)
            {
                DraftError = toggleError ?? "cron 表达式无效";
                return;
            }
            var targetExists = AutomationService.AllJobs.Any(j =>
                string.Equals(j.Id, DraftTargetJob.Id, StringComparison.Ordinal)
                && j.IsTurn && AutomationService.IsAllWorkspacesTarget(j.Workspace));
            if (!targetExists)
            {
                DraftError = "目标作业不存在，或不是跨工作区的主作业";
                return;
            }
            var toggleId = EditingId.Length > 0 ? EditingId : NewId(name);
            try
            {
                AutomationService.UpsertJob(toggleId, name, toggleCron, "启停主作业",
                    AutomationService.ControlTarget, DraftEnabled, trigger: "cron",
                    action: new CronJobAction(CronJobAction.JobToggle, DraftTargetJob.Id,
                        DraftTargetEnabledIndex == 0));
            }
            catch (ArgumentException ex)
            {
                DraftError = ex.Message;
                return;
            }
            StatusText = EditingId.Length > 0 ? $"已更新「{name}」" : $"已创建「{name}」";
            _toast?.Invoke(StatusText);
            DrawerOpen = false;
            DraftError = "";
            Refresh();
            return;
        }

        if (DraftWorkspace is null) { DraftError = "请选择关联工作区"; return; }

        var task = DraftTask.Trim();
        var script = DraftScript.Trim();
        var allWorkspaces = AutomationService.IsAllWorkspacesTarget(DraftWorkspace.Path);
        var superTarget = AutomationService.IsSuperTarget(DraftWorkspace.Path);
        if (allWorkspaces && !IsTurnJob)
        {
            DraftError = "「所有工作区」只支持主回合触发";
            return;
        }
        if (superTarget && IsTurnJob)
        {
            DraftError = "Super Agent 目标只支持定时触发";
            return;
        }
        if (AutomationService.ValidateCrossWorkspaceScript(DraftWorkspace.Path, script) is { } scriptError)
        {
            DraftError = scriptError;
            return;
        }

        var prompt = DraftPrompt.Trim();
        var turnPush = IsTurnJob && allWorkspaces && task.Length == 0 && script.Length == 0;
        if (prompt.Length == 0)
        {
            if (turnPush) prompt = "主回合推飞书";
            else { DraftError = "请填写任务内容"; return; }
        }
        if (superTarget)
        {
            if (task.Length > 0 || script.Length > 0 || DraftPrecheck.Trim().Length > 0
                || DraftRunAgent || DraftAgentPrompt.Trim().Length > 0)
            {
                DraftError = "全局目标只接受提示词与飞书渠道：任务 / 脚本 / 前置检查 / agent 段不适用";
                return;
            }
        }

        var cron = "";
        if (!IsTurnJob)
        {
            var built = BuildCron(out var error);
            if (built is null)
            {
                DraftError = error ?? "cron 表达式无效";
                return;
            }
            cron = built;
        }

        if (task.Length > 0 && script.Length > 0)
        {
            DraftError = "任务标签与脚本命令只能二选一";
            return;
        }

        var id = EditingId.Length > 0 ? EditingId : NewId(name);
        var grace = int.TryParse(DraftGraceMinutes.Trim(), out var parsedGrace) ? Math.Max(0, parsedGrace) : 0;
        var channels = DraftChannels
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var agentPrompt = DraftAgentPrompt.Trim();
        if (DraftRunAgent && !IsTurnJob && agentPrompt.Length == 0)
        {
            DraftError = "开启「交给 agent 分析」时必须填写 agent 提示词（可用 {logPath}）";
            return;
        }
        var agentTimeoutMs = 0;
        if (DraftAgentTimeoutMinutes.Trim().Length > 0)
        {
            if (!double.TryParse(DraftAgentTimeoutMinutes.Trim(), out var minutes) || minutes <= 0)
            {
                DraftError = "agent 超时请填正数分钟（留空 = 默认 10 分钟）";
                return;
            }
            agentTimeoutMs = (int)Math.Round(minutes * 60_000);
        }

        try
        {
            AutomationService.UpsertJob(id, name, cron, prompt, DraftWorkspace.Path, DraftEnabled,
                superTarget ? "" : DraftPrecheck.Trim(),
                !superTarget && DraftReuseSession,
                superTarget ? 0 : grace,
                trigger: superTarget ? "cron" : IsTurnJob ? "turn" : "cron",
                task: superTarget ? null : task,
                script: superTarget ? null : script,
                input: superTarget
                    ? ""
                    : task.Length > 0 || script.Length > 0
                        ? (DraftInputIndex == 1 ? "primaryOutput" : "none")
                        : "",
                channels: channels,
                runAgent: !superTarget && DraftRunAgent,
                agentPrompt: superTarget ? null : agentPrompt,
                agentTimeoutMs: superTarget ? null : agentTimeoutMs > 0 ? agentTimeoutMs : null);
        }
        catch (ArgumentException ex)
        {
            DraftError = ex.Message;
            return;
        }
        StatusText = EditingId.Length > 0 ? $"已更新「{name}」" : $"已创建「{name}」";
        _toast?.Invoke(StatusText);
        DrawerOpen = false;
        DraftError = "";
        Refresh();
    }

    private void RefreshWorkspaces()
    {
        RefreshWorkspaceChoices();
        EnsureDraftWorkspace();
        RefreshTargetJobs();
    }

    /// <summary>按触发方式生成工作区下拉：Primary 才出现「所有工作区」，cron 保留 Super Agent。</summary>
    private void RefreshWorkspaceChoices()
    {
        if (IsJobToggleJob)
        {
            WorkspaceChoices = [];
            return;
        }
        var registered = _workspaces();
        var list = new List<AutomationWorkspaceOption>();
        if (IsTurnJob)
        {
            list.AddRange(registered);
            list.Add(new AutomationWorkspaceOption(AutomationService.AllWorkspacesTarget, "所有工作区"));
        }
        else
        {
            list.Add(new AutomationWorkspaceOption(AutomationService.SuperTarget, "Super Agent"));
            list.AddRange(registered);
        }
        WorkspaceChoices = list;
    }

    private void EnsureDraftWorkspace()
    {
        if (IsJobToggleJob) return;
        if (DraftWorkspace is { } current
            && WorkspaceChoices.Any(w => string.Equals(w.Path, current.Path, StringComparison.OrdinalIgnoreCase)))
            return;
        DraftWorkspace = WorkspaceChoices.FirstOrDefault(w => !AutomationService.IsCrossWorkspaceTarget(w.Path)
                && !AutomationService.IsSuperTarget(w.Path))
            ?? WorkspaceChoices.FirstOrDefault();
    }

    /// <summary>「启停主作业」的目标：所有 @all 的 turn 作业。</summary>
    private void RefreshTargetJobs()
    {
        var exclude = EditingId;
        var jobs = AutomationService.AllJobs
            .Where(j => j.IsTurn && AutomationService.IsAllWorkspacesTarget(j.Workspace)
                && !string.Equals(j.Id, exclude, StringComparison.Ordinal))
            .OrderBy(j => j.Name, StringComparer.OrdinalIgnoreCase)
            .Select(j => new AutomationJobOption(j.Id, string.IsNullOrWhiteSpace(j.Name) ? j.Id : j.Name))
            .ToList();
        TargetJobOptions = jobs;
        if (DraftTargetJob is null
            || !jobs.Any(o => string.Equals(o.Id, DraftTargetJob.Id, StringComparison.Ordinal)))
            DraftTargetJob = jobs.FirstOrDefault();
    }

    [RelayCommand]
    private void UsePrimaryTurnPreset()
    {
        if (IsJobToggleJob) return;
        DraftTriggerIndex = 1;
        RefreshWorkspaceChoices();
        DraftWorkspace = WorkspaceChoices.FirstOrDefault(w => AutomationService.IsAllWorkspacesTarget(w.Path));
        DraftTask = "";
        DraftScript = "";
        DraftInputIndex = 1;
        DraftPrecheck = "";
        DraftGraceMinutes = "0";
        DraftReuseSession = false;
        DraftRunAgent = false;
        DraftAgentPrompt = "";
        DraftAgentTimeoutMinutes = "";
        if (string.IsNullOrWhiteSpace(DraftName)) DraftName = "主回合推飞书";
        DraftPrompt = "";
        DraftError = "";
        NotifyActionFlags();
    }

    private string? BuildCron(out string? error)
    {
        error = null;
        if (!TryParseTime(DraftTime, out var hour, out var minute))
        {
            error = "时间格式应为 HH:mm";
            return null;
        }
        return DraftRepeatIndex switch
        {
            0 => $"{minute} * * * *",
            1 => $"{minute} {hour} * * *",
            2 => $"{minute} {hour} * * {DraftWeekday}",
            _ => ValidateCron(DraftCron, out error),
        };
    }

    private string? ValidateCron(string cron, out string? error)
    {
        error = null;
        if (CronExpression.TryParse(cron, out _, out var parseError)) return cron.Trim();
        error = parseError ?? "cron 表达式无效";
        return null;
    }

    private static string NewId(string name)
    {
        var slug = new string(name.Where(char.IsLetterOrDigit).Take(16).ToArray()).ToLowerInvariant();
        if (slug.Length == 0) slug = "task";
        return $"{slug}-{DateTime.Now:yyyyMMddHHmmss}";
    }

    private static string NextHourText() => DateTime.Now.AddHours(1).ToString("HH:00");

    private static bool TryParseTime(string text, out int hour, out int minute)
    {
        hour = 0;
        minute = 0;
        var parts = text.Trim().Split(':');
        return parts.Length == 2 && int.TryParse(parts[0], out hour) && int.TryParse(parts[1], out minute)
               && hour is >= 0 and <= 23 && minute is >= 0 and <= 59;
    }

    /// <summary>把常见 cron 还原成表单；识别不了就落到「自定义」并原样显示。</summary>
    private static (int Repeat, string Time, int Weekday, string Cron) ParseCron(string cron)
    {
        var parts = cron.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 5 && int.TryParse(parts[0], out var minute))
        {
            if (parts[1] == "*" && parts[2] == "*" && parts[3] == "*" && parts[4] == "*")
                return (0, $"{minute:00}:00", 0, cron);
            if (int.TryParse(parts[1], out var hour) && parts[2] == "*" && parts[3] == "*")
            {
                if (parts[4] == "*") return (1, $"{hour:00}:{minute:00}", 0, cron);
                if (int.TryParse(parts[4], out var dow) && dow is >= 0 and <= 7)
                    return (2, $"{hour:00}:{minute:00}", dow == 7 ? 0 : dow, cron);
            }
        }
        return (3, "09:00", 0, cron);
    }

    /// <summary>cron 的中文简述（列表行副标题用）。</summary>
    public static string DescribeCron(string cron)
    {
        var parts = cron.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) return cron;
        var minute = parts[0];
        var hour = parts[1];
        if (hour == "*" && minute == "*" && parts[2] == "*" && parts[3] == "*" && parts[4] == "*")
            return "每分钟";
        if (hour == "*" && int.TryParse(minute, out var mm) && parts[2] == "*" && parts[3] == "*" && parts[4] == "*")
            return $"每小时第 {mm} 分";
        if (int.TryParse(hour, out var h) && int.TryParse(minute, out var m) && parts[2] == "*" && parts[3] == "*")
        {
            if (parts[4] == "*") return $"每天 {h:00}:{m:00}";
            if (int.TryParse(parts[4], out var dow) && dow is >= 0 and <= 7)
                return $"每周{WeekdayName(dow == 7 ? 0 : dow)} {h:00}:{m:00}";
        }
        return $"自定义 · {cron}";
    }

    private static string WeekdayName(int dow) => dow switch
    {
        0 => "日", 1 => "一", 2 => "二", 3 => "三", 4 => "四", 5 => "五", 6 => "六", _ => "?",
    };

    /// <summary>
    /// 页面离开主区（切到 TODO / 会话）：停掉短时刷新计时器；共享表再变更会按需重启。
    /// 页面实例保留，切回来只刷新列表，不重建。
    /// </summary>
    public void ClosePage()
    {
        _refreshTimer.Stop();
        _dirty = false;
    }

    /// <summary>C-13：页面实例随窗口处理：退订静态共享表并释放刷新计时器（幂等）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AutomationService.ChangedShared -= MarkDirty;
        _refreshTimer.Stop();
        _refreshTimer.Dispose();
    }

    [RelayCommand]
    private void OpenChannels() => _openChannels?.Invoke();

    [RelayCommand]
    private void Close() => _close();
}
