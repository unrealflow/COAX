using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>cron 作业行（对齐 ChatACP cronConfig 的作业形状）。</summary>
public sealed class CronJobRow
{
    public CronJobRow(CronJob job)
    {
        Id = job.Id;
        Cron = job.Cron;
        Prompt = job.Prompt;
        Enabled = job.Enabled;
        NextText = job.NextRun is { } next ? next.ToLocalTime().ToString("MM-dd HH:mm:ss") : "—";
        LastText = job.LastRun is { } last ? last.ToLocalTime().ToString("MM-dd HH:mm:ss") : "—";
        TriggerText = job.IsTurn ? "Primary 回合后" : "定时";
        TargetText = !string.IsNullOrWhiteSpace(job.Task) ? "task: " + job.Task
            : !string.IsNullOrWhiteSpace(job.Script) ? "script: " + job.Script
            : "提醒";
        // agent 段（ChatACP runAgent）：作业行要能一眼看出「这条会由 agent 分析日志」。
        AgentText = job.HasAgentSegment
            ? "agent 分析"
            : job.RunAgent ? "agent（未配提示词）" : "";
        LastStatus = job.LastStatus ?? "";
        Detail = job.Detail ?? "";
    }

    /// <summary>agent 段标签；空串表示这条作业不发 agent。</summary>
    public string AgentText { get; }

    /// <summary>最近一次运行状态（对齐 ChatACP lastStatus；空串 = 未运行过）。</summary>
    public string LastStatus { get; }

    /// <summary>最近一次运行详情（exit + 日志路径 / 无法解析 / agent 结果）。</summary>
    public string Detail { get; }

    public string Id { get; }

    public string Cron { get; }

    public string Prompt { get; }

    public bool Enabled { get; }

    public string NextText { get; }

    public string LastText { get; }

    public string TriggerText { get; }

    public string TargetText { get; }

    public string EnabledText => Enabled ? "启用" : "停用";

    public string MetaText => $"{TriggerText} · {TargetText}" +
        (AgentText.Length > 0 ? " · " + AgentText : "") +
        $" · {EnabledText} · 下次={NextText} · 上次={LastText}";
}

/// <summary>一条到点的 cron 提醒：逐条保存，草稿不被覆盖。</summary>
public sealed partial class CronReminderRow : ObservableObject, ICronReminder
{
    public CronReminderRow(CronJob job, DateTimeOffset at)
    {
        JobId = job.Id;
        Prompt = job.Prompt;
        AtText = at.ToLocalTime().ToString("MM-dd HH:mm:ss");
    }

    public string JobId { get; }

    public string Prompt { get; }

    public string AtText { get; }

    public string Title => $"{AtText} · {JobId}";

    public string Preview => GraphemeTruncation.Truncate(Prompt, 90);

    /// <summary>已经自动填进输入框（只在输入框为空时发生）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    private bool _applied;

    /// <summary>已经随切回工作区展示过；有草稿时保持待处理，但不再重复提醒。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    private bool _delivered;

    public string StateText => Applied ? "已填入输入框" : Delivered ? "待处理（草稿已保留）" : "待处理";
}

/// <summary>tasks.json 任务行。</summary>
public sealed class TaskRow
{
    public TaskRow(TaskDefinition definition)
    {
        Label = definition.Label;
        Type = definition.Type;
        CommandText = BuildCommand(definition);
        Group = definition.Group ?? "(默认组)";
    }

    public string Label { get; }

    public string Type { get; }

    public string CommandText { get; }

    public string Group { get; }

    public string MetaText => $"{Type} · {Group} · {CommandText}";

    private static string BuildCommand(TaskDefinition definition)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(definition.Command)) parts.Add(definition.Command!);
        parts.AddRange(definition.Args);
        return parts.Count == 0 ? "(无 command)" : string.Join(' ', parts);
    }
}

/// <summary>
/// 自动化面板（plan §4.9）：cron 作业增删启停、tasks.json 任务执行、随手命令、
/// git 快照、上下文构建、文件建议、诊断占位、飞书推送、auto-continue 开关。
/// 全部走 <see cref="AutomationService"/>，面板只做展示与触发。
/// </summary>
public sealed partial class AutomationPanelViewModel : ObservableObject, IPaneFreezable
{
    private readonly AutomationService _service;
    private readonly string _cwd;
    private readonly Func<bool>? _getAutoContinue;
    private readonly Action<bool>? _setAutoContinue;
    private readonly Action<string>? _applyPrompt;

    /// <summary>D4：非活动工作区冻结——服务事件只置脏，切回来补一次。</summary>
    private bool _frozen;
    private bool _jobsDeferred;

    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (!value && _jobsDeferred)
            {
                _jobsDeferred = false;
                RefreshJobs();
            }
        }
    }

    public AutomationPanelViewModel(AutomationService service, string cwd,
        Func<bool>? autoContinueEnabled = null, Action<bool>? setAutoContinue = null,
        Action<string>? applyPrompt = null)
    {
        _service = service;
        _cwd = cwd;
        _getAutoContinue = autoContinueEnabled;
        _setAutoContinue = setAutoContinue;
        _applyPrompt = applyPrompt;
        _service.Changed += OnServiceChanged;
        RefreshJobs();
        ReloadTasks();
        RefreshAutoContinue();
        LoadValidation();
    }

    private void OnServiceChanged()
    {
        if (_frozen) { _jobsDeferred = true; return; }
        RefreshJobs();
    }

    /// <summary>PF1: detach the service event and drop cron/task rows; next access rebuilds the panel.</summary>
    public void ReleaseResources()
    {
        _service.Changed -= OnServiceChanged;
        Jobs.Clear();
        Reminders.Clear();
        Tasks.Clear();
        _jobsDeferred = false;
    }

    /// <summary>Validation 源下拉：脚本直跑 / tasks.json 任务。</summary>
    public IReadOnlyList<string> ValidationSources { get; } = ["script", "task"];

    public ObservableCollection<CronJobRow> Jobs { get; } = [];

    /// <summary>
    /// 本工作区收到的 cron 提醒（逐条一行）。切回工作区时按这份列表逐条展示，
    /// 不再「只留最后一条提示词、其余消失」。
    /// </summary>
    public ObservableCollection<CronReminderRow> Reminders { get; } = [];

    [ObservableProperty]
    private CronReminderRow? _selectedReminder;

    public bool HasReminders => Reminders.Count > 0;

    /// <summary>记一条到点提醒；返回新增的行（调用方据此决定要不要填输入框）。</summary>
    public CronReminderRow AddReminder(CronJob job)
    {
        var row = new CronReminderRow(job, DateTimeOffset.Now);
        Reminders.Add(row);
        OnPropertyChanged(nameof(HasReminders));
        StatusText = $"cron 到点 {Reminders.Count} 条待处理（{job.Id}）";
        return row;
    }

    /// <summary>把选中的提醒显式填进输入框（用户点按钮时才会覆盖草稿）。</summary>
    [RelayCommand]
    private void ApplyReminder()
    {
        var row = SelectedReminder ?? Reminders.LastOrDefault();
        if (row is null) return;
        _applyPrompt?.Invoke(row.Prompt);
        row.Applied = true;
        row.Delivered = true;
        SelectedReminder = row;
        StatusText = $"已把 {row.JobId} 的提醒填进输入框";
    }

    [RelayCommand]
    private void ClearReminders()
    {
        Reminders.Clear();
        SelectedReminder = null;
        OnPropertyChanged(nameof(HasReminders));
        StatusText = "cron 提醒已清空";
    }

    public ObservableCollection<TaskRow> Tasks { get; } = [];

    [ObservableProperty]
    private CronJobRow? _selectedJob;

    [ObservableProperty]
    private TaskRow? _selectedTask;

    [ObservableProperty]
    private string _newJobId = "";

    [ObservableProperty]
    private string _newJobCron = "*/30 * * * *";

    [ObservableProperty]
    private string _newJobPrompt = "";

    [ObservableProperty]
    private string _commandText = "git status --porcelain";

    [ObservableProperty]
    private string _suggestQuery = "";

    /// <summary>Validation 配置（G1）：enabled/source/task/script/timeout/maxLog + 最近一次输出。</summary>
    [ObservableProperty]
    private bool _validationEnabled;

    [ObservableProperty]
    private string _validationSource = "script";

    [ObservableProperty]
    private string _validationTask = "";

    [ObservableProperty]
    private string _validationScript = "dotnet test";

    [ObservableProperty]
    private int _validationTimeoutMs = 600_000;

    [ObservableProperty]
    private int _validationMaxLogBytes = 65_536;

    [ObservableProperty]
    private string _validationOutput = "";

    [ObservableProperty]
    private string _statusText = "cron 调度器运行中";

    [ObservableProperty]
    private string _gitText = "（未取快照）";

    [ObservableProperty]
    private string _contextText = "（未构建）";

    [ObservableProperty]
    private string _suggestText = "（未查询）";

    [ObservableProperty]
    private string _diagnosticsText = "";

    [ObservableProperty]
    private string _taskOutputText = "（未执行）";

    [ObservableProperty]
    private string _autoContinueText = "";

    [ObservableProperty]
    private bool _autoContinueEnabled;

    public string CronPath => Path.Combine(SharedConfig.Home, "cron.json");

    public string TasksPath => Path.Combine(_cwd, ".vscode", "tasks.json");

    public string FeishuText
    {
        get
        {
            var channels = FeishuCard.ResolveChannels([FeishuCard.AllChannels]);
            if (channels.Count == 0) return "未配置（coax-channels.jsonc）";
            var names = string.Join("、", channels.Select(c => c.Name));
            return $"已配置 {channels.Count} 个渠道：{names}";
        }
    }

    [RelayCommand]
    private void RefreshJobs()
    {
        var selectedId = SelectedJob?.Id;
        Jobs.Clear();
        foreach (var job in _service.Jobs) Jobs.Add(new CronJobRow(job));
        if (selectedId is not null) SelectedJob = Jobs.FirstOrDefault(j => j.Id == selectedId) ?? Jobs.FirstOrDefault();
        StatusText = $"cron 作业 {Jobs.Count} 个（{Jobs.Count(j => j.Enabled)} 启用） · {CronPath}";
        OnPropertyChanged(nameof(FeishuText));
    }

    [RelayCommand]
    private void AddJob()
    {
        if (string.IsNullOrWhiteSpace(NewJobId) || string.IsNullOrWhiteSpace(NewJobCron))
        {
            StatusText = "新增作业需要 id 与 cron 表达式";
            return;
        }
        if (!CronExpression.TryParse(NewJobCron, out _, out var error))
        {
            StatusText = "cron 表达式无效：" + error;
            return;
        }
        var job = _service.AddJob(NewJobId.Trim(), NewJobCron.Trim(), NewJobPrompt.Trim());
        SelectedJob = Jobs.FirstOrDefault(j => j.Id == job.Id);
        StatusText = $"作业 {job.Id} 已写入（下次运行 {job.NextRun?.ToLocalTime():MM-dd HH:mm:ss}）";
        NewJobId = "";
        NewJobPrompt = "";
    }

    [RelayCommand]
    private void RemoveJob()
    {
        if (SelectedJob is null) return;
        var id = SelectedJob.Id;
        StatusText = _service.RemoveJob(id) ? $"作业 {id} 已删除" : $"作业 {id} 不存在";
    }

    [RelayCommand]
    private void ToggleJob()
    {
        if (SelectedJob is null) return;
        _service.SetJobEnabled(SelectedJob.Id, !SelectedJob.Enabled);
        StatusText = $"作业 {SelectedJob.Id} 已{(SelectedJob.Enabled ? "停用" : "启用")}";
    }

    private void LoadValidation()
    {
        var settings = _service.LoadValidation();
        ValidationEnabled = settings.Enabled;
        ValidationSource = settings.Source;
        ValidationTask = settings.Task;
        ValidationScript = settings.Script;
        ValidationTimeoutMs = settings.TimeoutMs;
        ValidationMaxLogBytes = settings.MaxLogBytes;
        ValidationOutput = $"enabled={settings.Enabled} · source={settings.Source} · task='{settings.Task}' · " +
                           $"script='{settings.Script}' · timeoutMs={settings.TimeoutMs} · maxLogBytes={settings.MaxLogBytes}";
    }

    private ValidationSettings CurrentValidation() => new(
        ValidationEnabled,
        ValidationSource == "task" ? "task" : "script",
        ValidationTask.Trim(),
        ValidationScript.Trim(),
        Math.Max(1000, ValidationTimeoutMs),
        Math.Max(0, ValidationMaxLogBytes));

    [RelayCommand]
    private void SaveValidation()
    {
        var settings = CurrentValidation();
        ValidationOutput = _service.SaveValidation(settings)
            ? "已保存到 agents.json：" + settings
            : "配置未写盘：agents.json 写入失败（可能已损坏隔离或写锁超时），请检查后重试";
    }

    [RelayCommand]
    private void UseSelectedTask()
    {
        if (SelectedTask is null) return;
        ValidationTask = SelectedTask.Label;
        ValidationSource = "task";
        ValidationOutput = $"已选任务 {SelectedTask.Label}（记得保存）";
    }

    [RelayCommand]
    private async Task RunValidationAsync()
    {
        var settings = CurrentValidation();
        ValidationOutput = $"执行中… source={settings.Source}";
        var result = await _service.RunValidationAsync(settings).ConfigureAwait(true);
        ValidationOutput = result.Detail + "\n" + Truncate(result.Output, 4000);
    }

    [RelayCommand]
    private void ReloadTasks()
    {
        var selected = SelectedTask?.Label;
        Tasks.Clear();
        foreach (var task in _service.Tasks.List()) Tasks.Add(new TaskRow(task));
        if (selected is not null) SelectedTask = Tasks.FirstOrDefault(t => t.Label == selected);
        SelectedTask ??= Tasks.FirstOrDefault();
    }

    [RelayCommand]
    private async Task RunTaskAsync()
    {
        if (SelectedTask is null)
        {
            TaskOutputText = "（没有可执行任务：需要 .vscode/tasks.json）";
            return;
        }
        TaskOutputText = $"执行中… {SelectedTask.Label}";
        var result = await _service.Tasks.RunAsync(SelectedTask.Label).ConfigureAwait(true);
        TaskOutputText =
            $"任务={SelectedTask.Label} · ok={result.Ok} · exit={result.ExitCode?.ToString() ?? "-"} · {result.DurationMs}ms\n" +
            (string.IsNullOrEmpty(result.Error) ? "" : "error: " + result.Error + "\n") +
            Truncate(result.Output, 4000);
    }

    [RelayCommand]
    private async Task RunCommandAsync()
    {
        if (string.IsNullOrWhiteSpace(CommandText))
        {
            TaskOutputText = "命令为空";
            return;
        }
        TaskOutputText = "执行中… " + CommandText;
        var result = await _service.Tasks.RunCommandAsync(CommandText).ConfigureAwait(true);
        TaskOutputText =
            $"cmd={CommandText} · ok={result.Ok} · exit={result.ExitCode?.ToString() ?? "-"} · {result.DurationMs}ms\n" +
            (string.IsNullOrEmpty(result.Error) ? "" : "error: " + result.Error + "\n") +
            Truncate(result.Output, 4000);
    }

    [RelayCommand]
    private async Task GitSnapshotAsync()
    {
        GitText = "取快照…";
        var snapshot = await _service.CaptureGitSnapshotAsync().ConfigureAwait(true);
        GitText = snapshot.Available
            ? $"head={snapshot.Head} · branch={snapshot.Branch} · 变更 {snapshot.ChangedFiles} 个文件\n" +
              Truncate(snapshot.DiffStat ?? "", 1200)
            : "不可用：" + snapshot.Error;
    }

    [RelayCommand]
    private async Task BuildContextAsync()
    {
        var context = await _service.BuildContextAsync(string.IsNullOrWhiteSpace(SuggestQuery) ? null : SuggestQuery).ConfigureAwait(true);
        ContextText = context.ToJsonString();
    }

    [RelayCommand]
    private void SuggestFiles()
    {
        var files = _service.SuggestFiles(SuggestQuery ?? "", 12);
        SuggestText = files.Count == 0 ? "（无命中）" : string.Join('\n', files);
    }

    [RelayCommand]
    private void CollectDiagnostics()
    {
        DiagnosticsText = _service.CollectDiagnostics().ToJsonString();
    }

    [RelayCommand]
    private async Task PushFeishuAsync()
    {
        StatusText = "飞书卡片推送中…";
        var ok = await _service.PushFeishuAsync("Coax 自动化面板", $"cwd={_cwd} · 作业 {Jobs.Count} 个").ConfigureAwait(true);
        StatusText = ok ? "飞书卡片已推送" : "飞书卡片未推送（未配置渠道或投递失败，详见日志）";
    }

    [RelayCommand]
    private void ToggleAutoContinue()
    {
        if (_setAutoContinue is null)
        {
            StatusText = "auto-continue 开关未接入（面板只读）";
            return;
        }
        _setAutoContinue(!AutoContinueEnabled);
        RefreshAutoContinue();
        StatusText = $"auto-continue {(AutoContinueEnabled ? "开" : "关")}";
    }

    /// <summary>从共用配置刷新 auto-continue 状态与说明（含 maxConsecutive / patterns）。</summary>
    public void RefreshAutoContinue()
    {
        var cfg = SharedConfig.AutoContinue;
        AutoContinueEnabled = _getAutoContinue?.Invoke() ?? (cfg.GetBool("enabled") ?? false);
        var max = cfg.GetInt("maxConsecutive");
        var patterns = cfg.GetStrings("patterns");
        var prompt = cfg.GetString("prompt");
        AutoContinueText =
            $"enabled={AutoContinueEnabled} · maxConsecutive={max?.ToString() ?? "-"} · " +
            $"patterns=[{string.Join(", ", patterns)}] · prompt={prompt ?? "-"} · {cfg.FilePath}";
        OnPropertyChanged(nameof(FeishuText));
    }

    private static string Truncate(string text, int max) => GraphemeTruncation.Truncate(text, max);
}
