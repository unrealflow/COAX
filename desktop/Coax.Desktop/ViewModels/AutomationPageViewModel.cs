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
public sealed partial class AutomationTaskRow : ObservableObject
{
    public AutomationTaskRow(CronJob job, string workspaceName)
    {
        Job = job;
        WorkspaceName = workspaceName;
        Name = string.IsNullOrWhiteSpace(job.Name) ? FallbackName(job.Prompt) : job.Name;
        Prompt = job.Prompt;
        PromptPreview = GraphemeTruncation.Truncate(job.Prompt.Replace('\n', ' ').Trim(), 110);
        Enabled = job.Enabled;
        Schedule = job.IsTurn ? "After Turn" : AutomationPageViewModel.DescribeCron(job.Cron);
        NextText = job.NextRun is { } next ? next.ToLocalTime().ToString("MM-dd HH:mm") : "—";
        LastText = job.LastRun is { } last ? last.ToLocalTime().ToString("MM-dd HH:mm") : "Never run";
        TargetText = job.Action is { } action
            ? $"Toggle Job · {action.TargetId} → {(action.Enabled ? "On" : "Off")}"
            : AutomationService.IsAllWorkspacesTarget(job.Workspace)
                ? (job.IsTurn ? "Turn · All Workspaces" : "All Workspaces · cron does not dispatch")
            : AutomationService.IsSuperTarget(job.Workspace) ? "Super Agent Turn"
            : !string.IsNullOrWhiteSpace(job.Task) ? "task: " + job.Task
            : !string.IsNullOrWhiteSpace(job.Script) ? "script: " + job.Script
            : "Reminder";
        MetaText = $"{Schedule} · {TargetText} · Next {NextText} · Last {LastText}";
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

    public string EnabledText => Enabled ? "Enabled" : "Paused";

    public string ToggleText => Enabled ? "Pause Task" : "Enable Task";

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

    /// <summary>条目下方展开编辑器（页面同一时刻只展开一条）。</summary>
    [ObservableProperty]
    private bool _isEditing;

    private static string FallbackName(string prompt)
    {
        var line = prompt.Replace("\r", "").Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
        if (string.IsNullOrEmpty(line)) return "Untitled Task";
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

    public BulkObservableCollection<AutomationTaskRow> Tasks { get; } = [];

    public ObservableCollection<string> Filters { get; } = ["Enabled", "Paused", "All"];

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
        ? "No matching automation tasks"
        : FilterIndex == 1 ? "No paused automation tasks" : "No enabled automation tasks";

    public string EmptyHint => "Let the agent run on a schedule: session digests, code patrols, daily reports.";

    public string CountText => $"{EnabledCount} enabled · {PausedCount} paused";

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
        // 搜索在每次按键上过滤：整表一次 Reset。
        Tasks.ReplaceAll(view.ToList());
        RestoreEditingRow();
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(ToolsPanel));
        RefreshTargetJobs();
    }

    /// <summary>
    /// 重建列表后把行内编辑状态挪到新行上：共享表变更触发的自动刷新
    /// （<see cref="Refresh"/> 会重建行对象）不能把正在编辑的条目收走。
    /// 草稿字段在页面上，行对象换了输入也不丢。
    /// </summary>
    private void RestoreEditingRow()
    {
        var previous = _editingRow;
        _editingRow = null;
        if (previous is null || EditingId.Length == 0) return;
        foreach (var row in Tasks)
        {
            if (!string.Equals(row.Id, EditingId, StringComparison.Ordinal)) continue;
            if (!string.Equals(row.Workspace, _editingWorkspace, StringComparison.OrdinalIgnoreCase)) continue;
            _editingRow = row;
            row.IsEditing = true;
            return;
        }
        // 条目已被删除、停用或被筛掉：编辑态收口，避免草稿还认为在编辑一条不存在的作业。
        EditingId = "";
        _editingWorkspace = "";
        DraftError = "";
        OnPropertyChanged(nameof(HasInlineEdit));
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
        if (AutomationService.IsAllWorkspacesTarget(path)) return "All Workspaces";
        if (AutomationService.IsControlTarget(path)) return "Global Control";
        if (names.TryGetValue(path, out var name)) return name;
        if (string.IsNullOrEmpty(path)) return "No Workspace Bound";
        try { return Path.GetFileName(path.TrimEnd('\\', '/')); }
        catch { return path; }
    }

    // ── 行操作 ──

    [RelayCommand]
    private void Toggle(AutomationTaskRow? row)
    {
        if (row is null) return;
        AutomationService.SetJobEnabled(row.Id, row.Workspace, !row.Enabled);
        StatusText = row.Enabled ? $"Paused \"{row.Name}\"" : $"Enabled \"{row.Name}\"";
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
                ? $"Ran \"{row.Name}\": target {action.TargetId} → {(action.Enabled ? "On" : "Off")}"
                : allTurn
                    ? $"Pushed the last answer of the active session for \"{row.Name}\""
                : superTarget
                    ? $"Dispatch requested for \"{row.Name}\": runs when Super agent is idle, otherwise queued"
                : row.Job.IsTurn
                    ? $"Triggered \"{row.Name}\": uses the last answer of the active session (default body when none)"
                    : $"Triggered \"{row.Name}\": script job started, reminder delivered"
            : action is not null
                ? $"Trigger failed: toggle action for \"{row.Name}\" did not run"
                : allTurn
                    ? $"Trigger failed: \"{row.Name}\" has no resident workspace to supply session input"
                : superTarget
                    ? $"Trigger failed: \"{row.Name}\" not dispatched (Super agent not ready or job disabled)"
                    : $"Trigger failed: target workspace is not resident ({row.WorkspaceName})";
    }

    /// <summary>X-06：待确认删除的自动化任务（先挂确认条，确认后才删除）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingDeleteTask))]
    [NotifyPropertyChangedFor(nameof(PendingDeleteTaskText))]
    private AutomationTaskRow? _pendingDeleteTask;

    public bool HasPendingDeleteTask => PendingDeleteTask is not null;

    public string PendingDeleteTaskText => PendingDeleteTask is null
        ? ""
        : $"Delete automation task \"{PendingDeleteTask.Name}\"? The definition and schedule are removed from this workspace. This cannot be undone.";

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
            ? $"Deleted \"{row.Name}\""
            : $"Delete failed: \"{row.Name}\" no longer exists";
        Refresh();
    }

    // ── 新建 / 行内编辑 ──

    [ObservableProperty]
    private string _editingId = "";

    /// <summary>行内展开编辑的那一行；null = 没有条目在编辑。</summary>
    private AutomationTaskRow? _editingRow;

    /// <summary>编辑行的归属工作区：刷新重建行后按 Id + 工作区找回（Id 只保证工作区内唯一）。</summary>
    private string _editingWorkspace = "";

    public bool HasInlineEdit => _editingRow is not null;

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

    /// <summary>agent 段只对脚本/任务作业有意义（turn 作业的卡片正文本来就是主输出）。</summary>
    public bool ShowAgentSegment => !IsTurnJob && !IsSuperTarget && !IsCrossWorkspaceTarget && !IsJobToggleJob;

    /// <summary>turn 校验失败回传原会话（对齐 ChatACP validation fix，仅主作业可见）。</summary>
    public bool ShowTurnValidation => IsTurnJob && !IsSuperTarget && !IsJobToggleJob &&
        (!string.IsNullOrWhiteSpace(DraftTask) || !string.IsNullOrWhiteSpace(DraftScript));

    /// <summary>cron 目标直选 Super Agent。</summary>
    public bool IsSuperTarget => AutomationService.IsSuperTarget(DraftWorkspace?.Path);

    /// <summary>跨所有工作区的主回合（turn 专用）。</summary>
    public bool IsCrossWorkspaceTarget => AutomationService.IsAllWorkspacesTarget(DraftWorkspace?.Path);

    public bool ShowCronOptions => ShowSchedule && !IsSuperTarget && !IsJobToggleJob;

    public bool ShowTaskTarget => IsTurnJob && !IsSuperTarget && !IsJobToggleJob;

    public bool ShowChannels => !IsJobToggleJob;

    public bool ShowTrigger => !IsJobToggleJob;

    public bool ShowPrompt => !IsJobToggleJob;

    /// <summary>启停作业动作不暴露工作区；内部写 @control。</summary>
    public bool ShowWorkspace => !IsJobToggleJob;

    public IReadOnlyList<string> ActionOptions { get; } = ["Prompt / Script", "Toggle Main Job"];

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

    public IReadOnlyList<string> TargetEnabledOptions { get; } = ["Enable Job on Schedule", "Disable Job on Schedule"];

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

    public IReadOnlyList<string> TriggerOptions { get; } = ["Scheduled", "After Turn"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTurnJob))]
    [NotifyPropertyChangedFor(nameof(ShowSchedule))]
    private int _draftTriggerIndex;

    /// <summary>主回合后触发：不参与 cron 计时，按回合串行执行。</summary>
    public bool IsTurnJob => DraftTriggerIndex == 1;

    public bool ShowSchedule => DraftTriggerIndex == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTurnValidation))]
    private string _draftTask = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTurnValidation))]
    private string _draftScript = "";

    public IReadOnlyList<string> InputOptions { get; } = ["No Input", "Primary Output"];

    [ObservableProperty]
    private int _draftInputIndex = 1;

    /// <summary>飞书渠道名（逗号分隔）；空 = 不推送，* / @all = 全部启用渠道。</summary>
    [ObservableProperty]
    private string _draftChannels = "";

    [ObservableProperty]
    private string _draftError = "";

    public bool IsCustom => DraftRepeatIndex == 3;

    public bool ShowWeekday => DraftRepeatIndex == 2;

    public IReadOnlyList<string> RepeatOptions { get; } = ["Hourly", "Daily", "Weekly", "Custom cron"];

    public IReadOnlyList<string> WeekdayOptions { get; } = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    [ObservableProperty]
    private IReadOnlyList<AutomationWorkspaceOption> _workspaceChoices = [];

    partial void OnDraftRepeatIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowWeekday));
        OnPropertyChanged(nameof(IsCustom));
    }

    /// <summary>
    /// 新建：直接落一条默认作业（每天 09:00、无脚本 / 目标动作、停用），再切到它的行内编辑器。
    /// 停用保证默认条目不会真的触发；用户保存时再决定启用。
    /// </summary>
    [RelayCommand]
    private void NewTask()
    {
        CollapseEditingRow();
        OnPropertyChanged(nameof(HasInlineEdit));
        DraftError = "";
        // 停用作业落在 Paused 分区：先回到「All / 清空搜索」，否则新条目在列表里不可见。
        FilterIndex = 2;
        SearchText = "";
        RefreshWorkspaceChoices();
        var workspace = WorkspaceChoices.FirstOrDefault(w =>
                            string.Equals(w.Path, _currentCwd(), StringComparison.OrdinalIgnoreCase))?.Path
                        ?? WorkspaceChoices.FirstOrDefault()?.Path
                        ?? _currentCwd();
        var name = NewTaskName();
        var id = NewId(name);
        try
        {
            AutomationService.UpsertJob(id, name, "0 9 * * *", "", workspace, enabled: false);
        }
        catch (ArgumentException ex)
        {
            StatusText = "Create failed: " + ex.Message;
            return;
        }
        Refresh();
        if (Tasks.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal)) is { } row)
        {
            EditTask(row);
            return;
        }
        StatusText = $"Created \"{name}\"";
    }

    /// <summary>默认名：`New automation task`、`New automation task 2`…，保证 id 也不撞。</summary>
    private static string NewTaskName()
    {
        var names = AutomationService.AllJobs.Select(j => j.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        const string baseName = "New automation task";
        if (!names.Contains(baseName)) return baseName;
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{baseName} {i}";
            if (!names.Contains(candidate)) return candidate;
        }
        return $"{baseName} {DateTime.Now:HHmmss}";
    }

    [RelayCommand]
    private void EditTask(AutomationTaskRow? row)
    {
        if (row is null) return;
        // 再点同一条的 Edit 视为收起；换一条则先收起上一条。
        if (ReferenceEquals(_editingRow, row))
        {
            CancelEdit();
            return;
        }
        CollapseEditingRow();
        EditingId = row.Id;
        _editingRow = row;
        _editingWorkspace = row.Workspace;
        row.IsEditing = true;
        OnPropertyChanged(nameof(HasInlineEdit));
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
                option = new AutomationJobOption(toggle.TargetId, toggle.TargetId + " (missing)");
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
        NotifyActionFlags();
    }

    /// <summary>收起行内编辑器（草稿丢弃，不写盘）。</summary>
    [RelayCommand]
    private void CancelEdit()
    {
        CollapseEditingRow();
        EditingId = "";
        DraftError = "";
        RefreshTargetJobs();
        OnPropertyChanged(nameof(HasInlineEdit));
    }

    private void CollapseEditingRow()
    {
        if (_editingRow is { IsEditing: true } row) row.IsEditing = false;
        _editingRow = null;
        _editingWorkspace = "";
    }

    [RelayCommand]
    private void Save()
    {
        var name = DraftName.Trim();
        if (name.Length == 0) { DraftError = "Task name is required"; return; }

        // 启停主作业：只落 cron + jobToggle，不要求提示词 / 工作区 / 渠道。
        if (IsJobToggleJob)
        {
            if (DraftTargetJob is null) { DraftError = "Select the main job to toggle"; return; }
            if (string.Equals(EditingId, DraftTargetJob.Id, StringComparison.Ordinal))
            {
                DraftError = "Target job cannot be this task";
                return;
            }
            if (BuildCron(out var toggleError) is not { } toggleCron)
            {
                DraftError = toggleError ?? "Invalid cron expression";
                return;
            }
            var targetExists = AutomationService.AllJobs.Any(j =>
                string.Equals(j.Id, DraftTargetJob.Id, StringComparison.Ordinal)
                && j.IsTurn && AutomationService.IsAllWorkspacesTarget(j.Workspace));
            if (!targetExists)
            {
                DraftError = "Target job does not exist or is not a cross-workspace main job";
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
            StatusText = EditingId.Length > 0 ? $"Updated \"{name}\"" : $"Created \"{name}\"";
            _toast?.Invoke(StatusText);
            // 行内编辑器先收起；Refresh 会把列表换成新快照（编辑状态由 RestoreEditingRow 判定）。
            CollapseEditingRow();
            EditingId = "";
            OnPropertyChanged(nameof(HasInlineEdit));
            DraftError = "";
            Refresh();
            return;
        }

        if (DraftWorkspace is null) { DraftError = "Select a workspace"; return; }

        var task = DraftTask.Trim();
        var script = DraftScript.Trim();
        var allWorkspaces = AutomationService.IsAllWorkspacesTarget(DraftWorkspace.Path);
        var superTarget = AutomationService.IsSuperTarget(DraftWorkspace.Path);
        if (allWorkspaces && !IsTurnJob)
        {
            DraftError = "All Workspaces supports the after-turn trigger only";
            return;
        }
        if (superTarget && IsTurnJob)
        {
            DraftError = "Super Agent targets support the scheduled trigger only";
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
            else { DraftError = "Task content is required"; return; }
        }
        if (superTarget)
        {
            if (task.Length > 0 || script.Length > 0 || DraftPrecheck.Trim().Length > 0
                || DraftRunAgent || DraftAgentPrompt.Trim().Length > 0)
            {
                DraftError = "Global targets accept prompts and Feishu channels only; task, script, precheck, and agent sections do not apply";
                return;
            }
        }

        var cron = "";
        if (!IsTurnJob)
        {
            var built = BuildCron(out var error);
            if (built is null)
            {
                DraftError = error ?? "Invalid cron expression";
                return;
            }
            cron = built;
        }

        if (task.Length > 0 && script.Length > 0)
        {
            DraftError = "Set either a task label or a script command, not both";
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
            DraftError = "Analyze with agent requires an agent prompt ({logPath} is available)";
            return;
        }
        var agentTimeoutMs = 0;
        if (DraftAgentTimeoutMinutes.Trim().Length > 0)
        {
            if (!double.TryParse(DraftAgentTimeoutMinutes.Trim(), out var minutes) || minutes <= 0)
            {
                DraftError = "Agent timeout must be a positive number of minutes (blank = 10 min default)";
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
        StatusText = EditingId.Length > 0 ? $"Updated \"{name}\"" : $"Created \"{name}\"";
        _toast?.Invoke(StatusText);
        CollapseEditingRow();
        EditingId = "";
        OnPropertyChanged(nameof(HasInlineEdit));
        DraftError = "";
        Refresh();
    }

    private void RefreshWorkspaces()
    {
        RefreshWorkspaceChoices();
        EnsureDraftWorkspace();
        RefreshTargetJobs();
    }

    /// <summary>按触发方式生成工作区下拉：主回合才出现「所有工作区」，cron 保留 Super Agent。</summary>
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
            list.Add(new AutomationWorkspaceOption(AutomationService.AllWorkspacesTarget, "All Workspaces"));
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
        if (string.IsNullOrWhiteSpace(DraftName)) DraftName = "Push Turn Answer";
        DraftPrompt = "";
        DraftError = "";
        NotifyActionFlags();
    }

    private string? BuildCron(out string? error)
    {
        error = null;
        if (!TryParseTime(DraftTime, out var hour, out var minute))
        {
            error = "Time must be HH:mm";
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
        error = parseError ?? "Invalid cron expression";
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
            return "Every minute";
        if (hour == "*" && int.TryParse(minute, out var mm) && parts[2] == "*" && parts[3] == "*" && parts[4] == "*")
            return $"Hourly at minute {mm}";
        if (int.TryParse(hour, out var h) && int.TryParse(minute, out var m) && parts[2] == "*" && parts[3] == "*")
        {
            if (parts[4] == "*") return $"Daily {h:00}:{m:00}";
            if (int.TryParse(parts[4], out var dow) && dow is >= 0 and <= 7)
                return $"Weekly on {WeekdayName(dow == 7 ? 0 : dow)} {h:00}:{m:00}";
        }
        return $"Custom · {cron}";
    }

    private static string WeekdayName(int dow) => dow switch
    {
        0 => "Sun", 1 => "Mon", 2 => "Tue", 3 => "Wed", 4 => "Thu", 5 => "Fri", 6 => "Sat", _ => "?",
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
