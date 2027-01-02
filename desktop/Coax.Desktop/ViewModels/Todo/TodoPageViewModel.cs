using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 工作区级「TODO」顶层页（设计文档 §13）：自动驾驶状态条 + 队列分区 + 新建 / 编辑抽屉。
/// 数据源是 <see cref="TodoStore"/>（<c>.vscode/.wci/todo/queue.json</c>），写操作统一放到后台线程
/// （写盘会在锁上阻塞轮询，UI 线程不取锁）。
/// </summary>
public sealed partial class TodoPageViewModel : ObservableObject, IPaneFreezable
{
    private readonly TodoStore _store;
    private readonly TodoWorkspaceSource _selfSource;
    private readonly Func<IReadOnlyList<TodoWorkspaceSource>>? _workspaces;
    private readonly Func<string?>? _currentWorkspace;
    private readonly Func<TodoAutopilot?> _autopilot;
    private readonly Func<string, TodoAutopilot?>? _autopilotFor;
    private readonly Action<string>? _openSession;
    private readonly Action? _close;
    private readonly IUiDispatcher _ui;
    private readonly IUiTimer _timer;
    private bool _frozen;
    private TodoAutopilot? _subscribed;
    private readonly List<TodoAutopilot> _watched = [];

    public TodoPageViewModel(TodoStore store, Func<TodoAutopilot?> autopilot,
        Action<string>? openSession = null, Action? close = null,
        IUiDispatcher? ui = null, IUiScheduler? scheduler = null,
        Func<IReadOnlyList<TodoWorkspaceSource>>? workspaces = null,
        Func<string?>? currentWorkspace = null,
        Func<string, TodoAutopilot?>? autopilotFor = null)
    {
        _store = store;
        _selfSource = new TodoWorkspaceSource(store.WorkspacePath,
            WorkspaceLauncher.DisplayName(store.WorkspacePath), store);
        _workspaces = workspaces;
        _currentWorkspace = currentWorkspace;
        _autopilot = autopilot;
        _autopilotFor = autopilotFor;
        _openSession = openSession;
        _close = close;
        _ui = ui ?? UiDefaults.Ui;
        _timer = (scheduler ?? UiDefaults.Scheduler).Create(TimeSpan.FromMilliseconds(500), OnTick);
        _timer.Stop();
        Refresh();
    }

    // ── 生命周期 ──

    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (value)
            {
                _timer.Stop();
                Unsubscribe();
            }
            else
            {
                Subscribe();
                Refresh();
                if (IsOpen) _timer.Start();
            }
        }
    }

    public void ReleaseResources()
    {
        _timer.Stop();
        Unsubscribe();
    }

    /// <summary>页面是否可见：可见时每 500 ms 刷一次调度器快照（倒计时 / 当前项）。</summary>
    public bool IsOpen { get; private set; }

    /// <summary>顶层页打开时调用：刷一次并挂上调度器变化与轮询计时器。</summary>
    public void Open()
    {
        IsOpen = true;
        Subscribe();
        _dirty = false;
        _lastFullRefreshAt = DateTimeOffset.UtcNow;
        Refresh();
        if (!_frozen) _timer.Start();
    }

    /// <summary>页面关闭（或切走）时调用。</summary>
    public void ClosePage()
    {
        IsOpen = false;
        PendingDeleteTodo = null;
        _timer.Stop();
        Unsubscribe();
    }

    private void Subscribe()
    {
        if (_subscribed is not null) return;
        _subscribed = _autopilot();
        if (_subscribed is not null) _subscribed.Changed += OnAutopilotChanged;
    }

    private void Unsubscribe()
    {
        // 运行时重建后 _autopilot() 已是新实例：退订必须用订阅时的那个。
        if (_subscribed is { } autopilot) autopilot.Changed -= OnAutopilotChanged;
        _subscribed = null;
        // 其它工作区的调度器由 Start 按需建运行时后才存在：一并退订，避免页面关闭后仍收事件。
        foreach (var watched in _watched) watched.Changed -= OnAutopilotChanged;
        _watched.Clear();
    }

    /// <summary>订阅其它工作区的调度器：Start 之后聚合列表要跟着 Pending → Running / Done 刷新。</summary>
    private void Watch(TodoAutopilot autopilot)
    {
        if (ReferenceEquals(autopilot, _subscribed) || _watched.Contains(autopilot)) return;
        autopilot.Changed += OnAutopilotChanged;
        _watched.Add(autopilot);
    }

    private volatile bool _dirty;

    /// <summary>调度线程触发：只置脏标记，由 UI 线程合并刷新（这里不碰绑定属性）。</summary>
    private void OnAutopilotChanged() => MarkDirty();

    /// <summary>队列在别处被改（调度器 / MCP / 别的页面）：置脏标记并在 UI 线程刷一次。</summary>
    public void MarkDirty()
    {
        _dirty = true;
        _ui.Post(FlushDirty, UiDispatchPriority.Background);
    }

    private DateTimeOffset _lastFullRefreshAt = DateTimeOffset.MinValue;
    private static readonly TimeSpan MinFullRefreshInterval = TimeSpan.FromSeconds(1);

    private void FlushDirty()
    {
        if (!_dirty || _frozen || !IsOpen) return;
        // Raise 每拍 / 每次工具调用都会置脏：整表读盘解析限到 1 s 一次，计时器兜底。
        if (DateTimeOffset.UtcNow - _lastFullRefreshAt < MinFullRefreshInterval) return;
        _dirty = false;
        _lastFullRefreshAt = DateTimeOffset.UtcNow;
        Refresh();
    }

    /// <summary>500 ms 计时器（UI 线程）：有脏标记就整体刷新，否则只刷状态条。</summary>
    private void OnTick()
    {
        if (_frozen || !IsOpen) return;
        if (_dirty)
        {
            if (DateTimeOffset.UtcNow - _lastFullRefreshAt < MinFullRefreshInterval) return;
            _dirty = false;
            _lastFullRefreshAt = DateTimeOffset.UtcNow;
            Refresh();
            return;
        }
        RefreshHeader();
    }

    // ── 列表 ──

    public ObservableCollection<TodoRowViewModel> NeedsYou { get; } = [];

    public ObservableCollection<TodoRowViewModel> Running { get; } = [];

    /// <summary>执行会话已提交完成申请、等待 Agent 验证的条目。</summary>
    public ObservableCollection<TodoRowViewModel> Review { get; } = [];

    public ObservableCollection<TodoRowViewModel> Pending { get; } = [];

    public ObservableCollection<TodoRowViewModel> Done { get; } = [];

    [ObservableProperty]
    private bool _showDone;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _loadErrorText = "";

    public bool HasLoadError => LoadErrorText.Length > 0;

    [ObservableProperty]
    private string _phaseText = "Autopilot: not started";

    [ObservableProperty]
    private string _phaseHint = "";

    [ObservableProperty]
    private string _statsText = "";

    [ObservableProperty]
    private string _idleText = "";

    [ObservableProperty]
    private string _autopilotToggleText = "Autopilot off";

    [ObservableProperty]
    private bool _autopilotEnabled;

    public bool HasNeedsYou => NeedsYou.Count > 0;

    public bool HasRunning => Running.Count > 0;

    public bool HasReview => Review.Count > 0;

    public bool HasPending => Pending.Count > 0;

    public bool HasDone => Done.Count > 0;

    /// <summary>筛完后没有任何条目（已完成也算）：显示空态文案。</summary>
    public bool IsEmpty => !HasNeedsYou && !HasRunning && !HasReview && !HasPending && !HasDone;

    /// <summary>当前是否套了工作区或状态筛选（空态文案据此区分「本来就没有」与「被筛掉」）。</summary>
    public bool IsFiltered => WorkspaceFilterIndex > 0 || StatusFilterIndex > 0;

    [ObservableProperty]
    private string _emptyTitle = "Queue is empty";

    [ObservableProperty]
    private string _emptyHint = "Add a TODO; autopilot takes over after 30 minutes idle.";

    // ── 筛选（纯前端可见性；读取始终覆盖全部工作区） ──

    /// <summary>工作区筛选项：前两项固定（全部 / 仅当前），其后是各工作区 label（与工作区清单一致）。</summary>
    public ObservableCollection<string> WorkspaceFilters { get; } = ["All Workspaces", "Current Workspace Only"];

    /// <summary>具体工作区筛选项对应的规范化路径，下标 = <see cref="WorkspaceFilterIndex"/> - 2。</summary>
    private readonly List<string> _workspaceFilterPaths = [];

    [ObservableProperty]
    private int _workspaceFilterIndex;

    /// <summary>筛选清单重建中：索引回填不再触发一次整表 Refresh。</summary>
    private bool _rebuildingFilters;

    public ObservableCollection<string> StatusFilters { get; } =
        ["All Statuses", "Pending", "Running", "Awaiting verification", "Needs You", "Done"];

    [ObservableProperty]
    private int _statusFilterIndex;

    partial void OnWorkspaceFilterIndexChanged(int value)
    {
        if (_rebuildingFilters) return;
        Refresh();
    }

    partial void OnStatusFilterIndexChanged(int value) => Refresh();

    /// <summary>筛前条目总数（判断空态是「本来就没有」还是「被筛掉」）。</summary>
    private int _totalUnfiltered;

    public string DoneHeader => $"Done ({Done.Count})";

    public string NeedsYouHeader => $"Needs You ({NeedsYou.Count})";

    public string RunningHeader => $"Running ({Running.Count})";

    public string ReviewHeader => $"Awaiting Coordinator verification ({Review.Count})";

    public string PendingHeader => $"Pending ({Pending.Count})";

    partial void OnShowDoneChanged(bool value) => Refresh();

    [RelayCommand]
    private void ToggleDone() => ShowDone = !ShowDone;

    [RelayCommand]
    private void Close() => _close?.Invoke();

    [RelayCommand]
    private void Refresh()
    {
        if (_frozen) return;
        PendingDeleteTodo = null;
        var current = CurrentWorkspacePath();
        var sources = OrderedSources(Sources(out var providerError));
        RebuildWorkspaceFilters(sources);

        var errors = new List<string>();
        if (providerError is { Length: > 0 })
            errors.Add("Failed to read workspace list: " + providerError);

        var autopilot = _autopilot();
        // 按 (工作区, id) 复用已显示的行：刷新只 Apply 字段，行对象与容器引用不变，
        // 调度器每拍的 Raise 不会让 ItemsControl 清空重建（倒数归零不再闪）。
        var existingRows = new Dictionary<string, TodoRowViewModel>(StringComparer.Ordinal);
        foreach (var row in AllRows()) existingRows[RowKey(row.WorkspacePath, row.Id)] = row;
        var all = new List<TodoRowViewModel>();
        foreach (var source in sources)
        {
            TodoQueueSnapshot snapshot;
            try
            {
                snapshot = source.Store.Load();
            }
            catch (Exception ex)
            {
                // 单个工作区读失败不能拖垮整页：记下来，继续读其它工作区。
                errors.Add($"{source.SafeLabel}：{ex.Message}");
                continue;
            }
            if (snapshot.LoadError is { Length: > 0 } error)
                errors.Add($"{source.SafeLabel}：{error}");
            var isCurrent = SamePath(source.Path, current);
            foreach (var item in snapshot.Items)
            {
                var key = RowKey(source.Path, item.Id);
                // 工作区运行时重建后 store 实例会换：旧行要重造，否则行操作写回已废弃的队列。
                if (existingRows.Remove(key, out var row) &&
                    ReferenceEquals(row.Source?.Store, source.Store))
                    row.Apply(item, isCurrent ? autopilot : null, isCurrent);
                else
                    row = new TodoRowViewModel(item, isCurrent ? autopilot : null, source, isCurrent);
                all.Add(row);
            }
        }

        _totalUnfiltered = all.Count;
        LoadErrorText = string.Join("\n", errors);
        StatsText = BuildStats(all, sources.Count, errors.Count);

        // 确定且稳定的顺序：工作区（label → 路径）→ 工作区内 order → 更新时间（新在前）→ id 兜底。
        // 分区按状态分组；同一分组内保持这份顺序，因此多次刷新之间不会抖动。
        var ordered = all
            .Where(MatchesWorkspaceFilter)
            .Where(MatchesStatusFilter)
            .OrderBy(row => row.WorkspaceLabel, WorkspaceLauncher.NameComparer)
            .ThenBy(row => row.WorkspacePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Order)
            .ThenByDescending(row => row.Item.UpdatedAt)
            .ThenBy(row => row.Id, StringComparer.Ordinal)
            .ToList();

        var needsYou = new List<TodoRowViewModel>();
        var running = new List<TodoRowViewModel>();
        var review = new List<TodoRowViewModel>();
        var pending = new List<TodoRowViewModel>();
        var done = new List<TodoRowViewModel>();
        foreach (var row in ordered)
        {
            switch (row.Status)
            {
                case TodoStatus.Running:
                    running.Add(row);
                    break;
                case TodoStatus.Review:
                    review.Add(row);
                    break;
                case TodoStatus.Done:
                    done.Add(row);
                    break;
                default:
                    if (TodoNeedsYou.IsNeedsYou(row.Status)) needsYou.Add(row);
                    else pending.Add(row);
                    break;
            }
        }
        SyncSection(NeedsYou, needsYou);
        SyncSection(Running, running);
        SyncSection(Review, review);
        SyncSection(Pending, pending);
        SyncSection(Done, done);
        RestoreEditingRow();
        var hiddenByFilter = _totalUnfiltered > 0 && ordered.Count == 0;
        EmptyTitle = hiddenByFilter ? "No matching TODOs" : "Queue is empty";
        EmptyHint = hiddenByFilter
            ? "No items under the current workspace or status filter. Switch back to All Statuses or All Workspaces to see the rest."
            : "Add a TODO; autopilot takes over after 30 minutes idle.";
        OnPropertyChanged(nameof(HasNeedsYou));
        OnPropertyChanged(nameof(HasRunning));
        OnPropertyChanged(nameof(HasReview));
        OnPropertyChanged(nameof(HasPending));
        OnPropertyChanged(nameof(HasDone));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(HasLoadError));
        OnPropertyChanged(nameof(DoneHeader));
        OnPropertyChanged(nameof(NeedsYouHeader));
        OnPropertyChanged(nameof(RunningHeader));
        OnPropertyChanged(nameof(ReviewHeader));
        OnPropertyChanged(nameof(PendingHeader));
        RefreshHeader();
    }

    private IEnumerable<TodoRowViewModel> AllRows()
    {
        foreach (var row in NeedsYou) yield return row;
        foreach (var row in Running) yield return row;
        foreach (var row in Review) yield return row;
        foreach (var row in Pending) yield return row;
        foreach (var row in Done) yield return row;
    }

    /// <summary>行复用键：id 只在所属工作区内唯一，跨工作区聚合必须带路径。</summary>
    private static string RowKey(string workspacePath, string id) =>
        workspacePath.TrimEnd('\\', '/').ToUpperInvariant() + "\0" + id;

    /// <summary>
    /// 差量同步一个分区：相同位置的行直接保留，挪位用 <see cref="ObservableCollection{T}.Move"/>，
    /// 新增用 <see cref="ObservableCollection{T}.Insert"/>，多出来的从尾部移除。
    /// 不使用 <c>Clear</c>，避免 ItemsControl 在两次刷新之间出现空列表帧。
    /// </summary>
    private static void SyncSection(ObservableCollection<TodoRowViewModel> target,
        IReadOnlyList<TodoRowViewModel> desired)
    {
        for (var i = 0; i < desired.Count; i++)
        {
            var row = desired[i];
            if (i < target.Count && ReferenceEquals(target[i], row)) continue;
            var existing = -1;
            for (var j = i + 1; j < target.Count; j++)
            {
                if (!ReferenceEquals(target[j], row)) continue;
                existing = j;
                break;
            }
            if (existing >= 0) target.Move(existing, i);
            else target.Insert(i, row);
        }
        while (target.Count > desired.Count) target.RemoveAt(target.Count - 1);
    }

    /// <summary>
    /// 刷新后保住行内编辑状态：行对象按 id 复用，引用通常不变；
    /// 条目被删除或被筛掉时收口编辑态，避免草稿还认为在编辑一条不存在的条目。
    /// 草稿字段在页面上，行对象换了输入也不丢。
    /// </summary>
    private void RestoreEditingRow()
    {
        var previous = _editingRow;
        _editingRow = null;
        if (previous is null || EditingId.Length == 0) return;
        var store = _editingStore;
        foreach (var list in new[] { NeedsYou, Running, Review, Pending, Done })
        {
            foreach (var row in list)
            {
                if (!string.Equals(row.Id, EditingId, StringComparison.Ordinal)) continue;
                if (!ReferenceEquals(StoreOf(row), store)) continue;
                _editingRow = row;
                row.IsEditing = true;
                return;
            }
        }
        // 条目已被删除或被筛掉：编辑态收口，避免草稿还认为在编辑一条不存在的条目。
        EditingId = "";
        _editingStore = null;
        DraftError = "";
        OnPropertyChanged(nameof(HasInlineEdit));
    }

    // ── 跨工作区来源与筛选 ──

    /// <summary>
    /// 聚合来源：窗口注入的工作区清单；没有注入（单工作区调用方）或清单为空时退回本页的 store。
    /// 这里不新增数据源，只读各工作区既有的 <see cref="TodoStore"/>。
    /// </summary>
    private IReadOnlyList<TodoWorkspaceSource> Sources(out string? providerError)
    {
        providerError = null;
        if (_workspaces is { } provider)
        {
            try
            {
                var list = provider();
                if (list.Count > 0) return list;
                providerError = "Host returned no workspaces";
            }
            catch (Exception ex)
            {
                providerError = ex.Message;
            }
        }
        return [_selfSource];
    }

    private static List<TodoWorkspaceSource> OrderedSources(IReadOnlyList<TodoWorkspaceSource> sources) =>
        sources
            .OrderBy(source => source.SafeLabel, WorkspaceLauncher.NameComparer)
            .ThenBy(source => source.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private string CurrentWorkspacePath() =>
        _currentWorkspace?.Invoke() is { Length: > 0 } path ? path : _selfSource.Path;

    private static bool SamePath(string left, string right) =>
        left.Length > 0 && right.Length > 0 &&
        string.Equals(left.TrimEnd('\\', '/'), right.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 重建工作区筛选项并保住用户当前的选择（按路径找回）：读取语义不随筛选变化。
    /// 回填索引时置 <see cref="_rebuildingFilters"/>，避免再触发一次 Refresh。
    /// </summary>
    private void RebuildWorkspaceFilters(IReadOnlyList<TodoWorkspaceSource> sources)
    {
        var mode = WorkspaceFilterIndex;
        string? selectedPath = mode >= 2 && mode - 2 < _workspaceFilterPaths.Count
            ? _workspaceFilterPaths[mode - 2]
            : null;

        _workspaceFilterPaths.Clear();
        var labels = new List<string>(2 + sources.Count) { "All Workspaces", "Current Workspace Only" };
        foreach (var source in sources)
        {
            _workspaceFilterPaths.Add(source.Path);
            labels.Add(source.SafeLabel);
        }
        if (!LabelsEqual(WorkspaceFilters, labels))
        {
            WorkspaceFilters.Clear();
            foreach (var label in labels) WorkspaceFilters.Add(label);
        }

        var index = mode;
        if (mode >= 2)
        {
            index = 0;
            if (selectedPath is not null)
            {
                var slot = _workspaceFilterPaths.FindIndex(path =>
                    string.Equals(path, selectedPath, StringComparison.OrdinalIgnoreCase));
                if (slot >= 0) index = slot + 2;
            }
        }
        if (index != WorkspaceFilterIndex)
        {
            _rebuildingFilters = true;
            try { WorkspaceFilterIndex = index; }
            finally { _rebuildingFilters = false; }
        }
    }

    private static bool LabelsEqual(IReadOnlyList<string> current, IReadOnlyList<string> next)
    {
        if (current.Count != next.Count) return false;
        for (var i = 0; i < next.Count; i++)
            if (!string.Equals(current[i], next[i], StringComparison.Ordinal)) return false;
        return true;
    }

    private bool MatchesWorkspaceFilter(TodoRowViewModel row)
    {
        var index = WorkspaceFilterIndex;
        if (index <= 0) return true;
        if (index == 1) return row.IsCurrentWorkspace;
        var slot = index - 2;
        return slot < _workspaceFilterPaths.Count &&
               SamePath(row.WorkspacePath, _workspaceFilterPaths[slot]);
    }

    private bool MatchesStatusFilter(TodoRowViewModel row) => StatusFilterIndex switch
    {
        1 => row.Status is TodoStatus.Pending or TodoStatus.Paused,
        2 => row.Status == TodoStatus.Running,
        3 => row.Status == TodoStatus.Review,
        4 => TodoNeedsYou.IsNeedsYou(row.Status),
        5 => row.Status == TodoStatus.Done,
        _ => true,
    };

    private static string BuildStats(IReadOnlyList<TodoRowViewModel> rows, int workspaceCount, int failedCount)
    {
        var text = TodoQueueStats.Of(rows.Select(row => row.Item)).Summary;
        if (workspaceCount > 1) text += $" · {workspaceCount} workspaces";
        if (failedCount > 0) text += $" · {failedCount} failed to load";
        return text;
    }

    private void RefreshHeader()
    {
        var settings = TodoPolicy.Read();
        AutopilotEnabled = settings.Enabled;
        AutopilotToggleText = settings.Enabled ? "Autopilot on" : "Autopilot off (todoAutopilot.enabled)";
        var autopilot = _autopilot();
        if (autopilot is null)
        {
            PhaseText = settings.Enabled ? "Autopilot: workspace runtime not started" : "Autopilot: off";
            PhaseHint = "The workspace runtime is unavailable; see the error log.";
            IdleText = "";
            return;
        }
        var snapshot = autopilot.Snapshot();
        PhaseText = "Autopilot: " + DescribePhase(snapshot.Phase);
        PhaseHint = snapshot.Reason;
        var idle = TimeSpan.FromSeconds(Math.Max(0, snapshot.IdleSeconds));
        IdleText = $"Idle {(int)idle.TotalMinutes} min · threshold {settings.IdleMinutes} min";
        if (snapshot.NextCheckAtUtc is { } next)
        {
            var wait = next - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) IdleText += $" · next tick in {(int)Math.Ceiling(wait.TotalSeconds)} s";
        }
        if (snapshot.LastError is { Length: > 0 } error) PhaseHint += " · Last error: " + error;
    }

    private static string DescribePhase(TodoAutopilotPhase phase) => phase switch
    {
        TodoAutopilotPhase.Disabled => "Off",
        TodoAutopilotPhase.WaitingForIdle => "Waiting to take over",
        TodoAutopilotPhase.WaitingForWorkspace => "Yielding (workspace busy)",
        TodoAutopilotPhase.Running => "Running",
        TodoAutopilotPhase.FinishingThenYield => "Running · pauses after this item",
        TodoAutopilotPhase.Paused => "Paused (manual)",
        TodoAutopilotPhase.Idle => "Idle (empty queue)",
        TodoAutopilotPhase.FollowOtherInstance => "Another instance is scheduling",
        _ => phase.ToString(),
    };

    // ── 自动驾驶控制 ──

    [RelayCommand]
    private void TakeoverNow()
    {
        if (_autopilot() is not { } autopilot)
        {
            StatusText = "Workspace runtime unavailable: see the error log";
            return;
        }
        autopilot.TakeoverNow();
        StatusText = "Takeover requested (still subject to mutual exclusion and turn limit)";
        RefreshHeader();
    }

    [RelayCommand]
    private void PauseAutopilot()
    {
        if (_autopilot() is not { } autopilot) return;
        autopilot.Pause();
        StatusText = "Paused: stops after the current turn";
        RefreshHeader();
    }

    [RelayCommand]
    private void ResumeAutopilot()
    {
        if (_autopilot() is not { } autopilot) return;
        autopilot.Resume();
        StatusText = "Resumed: waiting for the next takeover";
        RefreshHeader();
    }

    [RelayCommand]
    private void InterruptAutopilot()
    {
        if (_autopilot() is not { } autopilot) return;
        autopilot.Interrupt();
        StatusText = "Interrupted the in-flight turn";
        RefreshHeader();
    }

    // ── 行操作 ──

    [RelayCommand]
    private async Task RetryAsync(TodoRowViewModel? row)
    {
        if (row is null) return;
        TodoItem? created = null;
        var error = await WriteAsync(StoreOf(row), store =>
        {
            store.RetryAsNew(row.Id, out created, out var e);
            return e;
        });
        if (error is not null)
        {
            StatusText = error;
            return;
        }
        StatusText = created is null
            ? "Retry failed: item not found"
            : $"Recreated {row.ShortId} → {created.ShortId} (new item, turn count reset)";
    }

    [RelayCommand]
    private async Task CancelTodoAsync(TodoRowViewModel? row)
    {
        if (row is null) return;
        var error = await WriteAsync(StoreOf(row), store => store.Cancel(row.Id, "user") ? null : "Cancel failed");
        StatusText = error ?? $"Cancelled {row.ShortId}";
    }

    /// <summary>X-06：待确认删除的 TODO 行（两步删除：先挂确认条，确认后才写盘）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingDeleteTodo))]
    [NotifyPropertyChangedFor(nameof(PendingDeleteTodoText))]
    private TodoRowViewModel? _pendingDeleteTodo;

    public bool HasPendingDeleteTodo => PendingDeleteTodo is not null;

    public string PendingDeleteTodoText => PendingDeleteTodo is null
        ? ""
        : $"Delete TODO \"{PendingDeleteTodo.Title}\"? The item and its turn records are removed from this workspace's TODO list. This cannot be undone.";

    /// <summary>第一步：把行挂到确认条上（不写盘）。</summary>
    [RelayCommand]
    private void RequestDeleteTodo(TodoRowViewModel? row)
    {
        if (row is null) return;
        PendingDeleteTodo = row;
    }

    [RelayCommand]
    private void CancelDeleteTodo() => PendingDeleteTodo = null;

    /// <summary>第二步：确认后删除并刷新列表。</summary>
    [RelayCommand]
    private async Task ConfirmDeleteTodoAsync()
    {
        var row = PendingDeleteTodo;
        if (row is null) return;
        PendingDeleteTodo = null;
        var error = await WriteAsync(StoreOf(row), store => { store.DeleteTodo(row.Id, out var e); return e; });
        StatusText = error ?? $"Deleted {row.ShortId}";
    }

    [RelayCommand]
    private async Task MoveUpAsync(TodoRowViewModel? row) => await MoveAsync(row, -1);

    [RelayCommand]
    private async Task MoveDownAsync(TodoRowViewModel? row) => await MoveAsync(row, +1);

    private async Task MoveAsync(TodoRowViewModel? row, int delta)
    {
        if (row is null) return;
        // 排序在归属工作区内进行：别的工作区的 order 不改动。
        var store = StoreOf(row);
        var items = store.Load().Items
            .Where(i => i.Status is TodoStatus.Pending or TodoStatus.Paused)
            .OrderBy(i => i.Order).ThenBy(i => i.CreatedAt).ToList();
        var index = items.FindIndex(i => i.Id == row.Id);
        if (index < 0) return;
        var target = index + delta;
        if (target < 0 || target >= items.Count) return;
        // 交换两行的顺序字段；相同的 Order 用位次补齐，避免整队重排。
        for (var i = 0; i < items.Count; i++) items[i].Order = i;
        (items[index].Order, items[target].Order) = (items[target].Order, items[index].Order);
        var moved = items[index];
        var neighbour = items[target];
        var error = await WriteAsync(store, s =>
        {
            if (!s.UpdateTodo(moved.Id, item => item.Order = moved.Order, out var first))
                return first ?? "Failed to write order";
            if (!s.UpdateTodo(neighbour.Id, item => item.Order = neighbour.Order, out var second))
                return second ?? "Failed to write order";
            return null;
        });
        StatusText = error ?? "Order updated";
    }

    [RelayCommand]
    private void OpenSession(TodoRowViewModel? row)
    {
        if (row is null || !row.HasSession) return;
        _openSession?.Invoke(row.SessionLocalId);
    }

    /// <summary>
    /// 直接启动某条 TODO：在它所属工作区立即交给自动驾驶（跳过空闲阈值与队列顺序）；
    /// 自动驾驶关闭时只跑这一条。目标工作区没有运行时由窗口侧按需建一份，不要求先切过去。
    /// </summary>
    [RelayCommand]
    private async Task StartTodoAsync(TodoRowViewModel? row)
    {
        if (row is null) return;
        if (row.Status == TodoStatus.Running)
        {
            StatusText = $"{row.ShortId} is running";
            return;
        }
        if (row.Status == TodoStatus.Done)
        {
            StatusText = $"{row.ShortId} is done; retry it before starting";
            return;
        }
        var autopilot = _autopilotFor is { } resolve ? resolve(row.WorkspacePath) : _autopilot();
        if (autopilot is null)
        {
            StatusText = row.IsCurrentWorkspace
                ? "Workspace runtime unavailable: see the error log"
                : $"Could not start the runtime for workspace \"{row.WorkspaceLabel}\": see the error log";
            return;
        }
        Watch(autopilot);
        var error = await autopilot.StartTodoAsync(row.Id);
        StatusText = error ?? $"Start requested for {row.ShortId} (idle threshold skipped)";
        if (error is null) RefreshHeader();
    }

    // ── 新建 / 行内编辑 ──

    [ObservableProperty]
    private string _editingId = "";

    /// <summary>行内展开编辑的那一行；null = 没有条目在编辑（新建抽屉不算）。</summary>
    private TodoRowViewModel? _editingRow;

    public bool HasInlineEdit => _editingRow is not null;

    /// <summary>正在编辑的条目所属队列（聚合面板里可能不是本工作区）；null = 本工作区。</summary>
    private TodoStore? _editingStore;

    [ObservableProperty]
    private string _draftTitle = "";

    [ObservableProperty]
    private string _draftBody = "";

    [ObservableProperty]
    private string _draftAcceptance = "";

    [ObservableProperty]
    private string _draftChecks = "";

    [ObservableProperty]
    private string _draftHandoff = "";

    [ObservableProperty]
    private int _draftOrder;

    [ObservableProperty]
    private string _draftError = "";

    public string ChecksHint =>
        "One per line, for example:\ncommand: dotnet test --filter Login => 0\nfile: src/Auth/LoginView.axaml contains TODO";

    /// <summary>新建：直接落一条默认条目（空标题 / 空正文），再切到它的行内编辑器。</summary>
    [RelayCommand]
    private async Task NewTodo()
    {
        CollapseEditingRow();
        OnPropertyChanged(nameof(HasInlineEdit));
        DraftError = "";
        // 新条目要能看见：先回到「全部工作区 / 全部状态」，否则筛选会把它藏在列表外。
        WorkspaceFilterIndex = 0;
        StatusFilterIndex = 0;
        var order = NextOrder();
        TodoItem? created = null;
        var error = await WriteAsync(_store, store =>
            store.AddTodo("", "", null, [], order, TodoOrigin.Manual, out created, out var e)
                ? null
                : e ?? "Write failed");
        if (error is not null)
        {
            StatusText = "Create failed: " + error;
            return;
        }
        if (created is not null && FindRow(created.Id) is { } row)
        {
            EditTodo(row);
            return;
        }
        StatusText = created is null ? "Create failed" : "Created " + created.ShortId;
    }

    /// <summary>列表里按 id 找当前行（刷新后行对象会重建，只能按 id 认）。</summary>
    private TodoRowViewModel? FindRow(string id)
    {
        foreach (var list in new[] { NeedsYou, Running, Review, Pending, Done })
        {
            foreach (var row in list)
            {
                if (string.Equals(row.Id, id, StringComparison.Ordinal)) return row;
            }
        }
        return null;
    }

    [RelayCommand]
    private void EditTodo(TodoRowViewModel? row)
    {
        if (row is null) return;
        // 再点同一条的 Edit 视为收起；换一条则先收起上一条。
        if (ReferenceEquals(_editingRow, row))
        {
            CancelEdit();
            return;
        }
        CollapseEditingRow();
        var item = row.Item;
        EditingId = item.Id;
        // 编辑跨工作区的条目必须写回它自己的队列。
        _editingStore = StoreOf(row);
        _editingRow = row;
        row.IsEditing = true;
        OnPropertyChanged(nameof(HasInlineEdit));
        DraftTitle = item.Title;
        DraftBody = item.Body;
        DraftAcceptance = item.Acceptance ?? "";
        DraftChecks = FormatChecks(item.Checks);
        DraftHandoff = item.Handoff ?? "";
        DraftOrder = item.Order;
        DraftError = "";
    }

    /// <summary>收起行内编辑器（草稿丢弃，不写盘）。</summary>
    [RelayCommand]
    private void CancelEdit()
    {
        CollapseEditingRow();
        EditingId = "";
        _editingStore = null;
        DraftError = "";
        OnPropertyChanged(nameof(HasInlineEdit));
    }

    /// <summary>行内编辑的收起：行的 IsEditing=false 由 CollapsiblePanel 播收起过渡。</summary>
    private void CollapseEditingRow()
    {
        if (_editingRow is { IsEditing: true } row) row.IsEditing = false;
        _editingRow = null;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var title = DraftTitle.Trim();
        var body = DraftBody.Trim();
        if (title.Length == 0 && body.Length == 0) { DraftError = "Title or body is required"; return; }
        if (!TryParseChecks(DraftChecks, out var checks, out var checkError))
        {
            DraftError = checkError ?? "Invalid check format";
            return;
        }
        var acceptance = string.IsNullOrWhiteSpace(DraftAcceptance) ? null : DraftAcceptance.Trim();
        var handoff = string.IsNullOrWhiteSpace(DraftHandoff) ? null : DraftHandoff.Trim();
        string? error;
        if (EditingId.Length > 0)
        {
            var id = EditingId;
            var order = Math.Max(0, DraftOrder);
            var target = _editingStore ?? _store;
            error = await WriteAsync(target, store => store.UpdateTodo(id, item =>
            {
                item.Title = title;
                item.Body = body;
                item.Acceptance = acceptance;
                item.Checks = [.. checks.Select(c => c.Clone())];
                item.Handoff = handoff;
                item.Order = order;
            }, out var e) ? null : e ?? "Save failed");
        }
        else
        {
            var order = Math.Max(0, DraftOrder);
            error = await WriteAsync(_store, store =>
            {
                if (!store.AddTodo(title, body, acceptance, checks, order, TodoOrigin.Manual,
                        out _, out var e)) return e ?? "Write failed";
                return null;
            });
        }
        if (error is not null)
        {
            DraftError = error;
            return;
        }
        StatusText = EditingId.Length > 0 ? "Saved" : "Added to queue";
        // 行内编辑器先收起；随后的 Refresh 会把列表换成新快照（编辑状态由 RestoreEditingRow 判定）。
        CollapseEditingRow();
        EditingId = "";
        _editingStore = null;
        OnPropertyChanged(nameof(HasInlineEdit));
        Refresh();
    }

    // ── Markdown 粘贴导入 ──

    [ObservableProperty]
    private bool _importOpen;

    [ObservableProperty]
    private string _importText = "";

    [ObservableProperty]
    private string _importError = "";

    [RelayCommand]
    private void OpenImport()
    {
        ImportText = "";
        ImportError = "";
        ImportOpen = true;
    }

    [RelayCommand]
    private void CloseImport() => ImportOpen = false;

    [RelayCommand]
    private async Task ImportAsync()
    {
        var lines = ImportText.Replace("\r", "").Split('\n');
        var titles = new List<string>();
        foreach (var line in lines)
        {
            var match = Regex.Match(line, @"^\s*(?:[-*+]|\d+[.)])\s*\[(?: |x|X)\]\s+(.+)$");
            if (match.Success && match.Groups[1].Value.Trim() is { Length: > 0 } title) titles.Add(title);
        }
        if (titles.Count == 0)
        {
            ImportError = "No Markdown checkbox lines found (- [ ] text)";
            return;
        }
        var order = NextOrder();
        string? error = null;
        await Task.Run(() =>
        {
            foreach (var title in titles.Take(200))
            {
                _store.AddTodo(title, title, null, null, order++, TodoOrigin.Manual, out _, out var e);
                if (e is not null) error = e;
            }
        });
        if (error is not null)
        {
            ImportError = error;
            return;
        }
        ImportOpen = false;
        StatusText = $"Imported {titles.Count}";
        Refresh();
    }

    // ── 设置抽屉 ──

    [ObservableProperty]
    private bool _settingsOpen;

    [ObservableProperty]
    private bool _settingsEnabled;

    [ObservableProperty]
    private string _settingsIdleMinutes = "30";

    [ObservableProperty]
    private string _settingsMaxTurns = "6";

    [ObservableProperty]
    private string _settingsSessionModel = "";

    [ObservableProperty]
    private string _settingsAgentPreset = "";

    [ObservableProperty]
    private string _settingsQuietHours = "";

    [ObservableProperty]
    private bool _settingsAllowDirtyStart;

    [ObservableProperty]
    private bool _settingsAllowHostRerun = true;

    [ObservableProperty]
    private string _settingsError = "";

    [RelayCommand]
    private void OpenSettings()
    {
        var settings = TodoPolicy.Read();
        SettingsEnabled = settings.Enabled;
        SettingsIdleMinutes = settings.IdleMinutes.ToString();
        SettingsMaxTurns = settings.MaxTurnsPerTodo.ToString();
        SettingsAllowDirtyStart = settings.AllowDirtyStart;
        SettingsAllowHostRerun = settings.AllowHostRerunCommands;
        SettingsSessionModel = settings.SessionModel ?? "";
        SettingsAgentPreset = settings.AgentPreset ?? "";
        SettingsQuietHours = settings.QuietHours ?? "";
        SettingsError = "";
        SettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings() => SettingsOpen = false;

    [RelayCommand]
    private void SaveSettings()
    {
        var current = TodoPolicy.Read();
        if (!int.TryParse(SettingsIdleMinutes.Trim(), out var idle) || idle is < 1 or > 240)
        {
            SettingsError = "Idle threshold must be 1–240 minutes";
            return;
        }
        if (!int.TryParse(SettingsMaxTurns.Trim(), out var turns) || turns is < 1 or > 20)
        {
            SettingsError = "Turn limit must be 1–20";
            return;
        }
        try
        {
            if (!TodoPolicy.Save(current with
            {
                Enabled = SettingsEnabled,
                IdleMinutes = idle,
                MaxTurnsPerTodo = turns,
                AllowDirtyStart = SettingsAllowDirtyStart,
                AllowHostRerunCommands = SettingsAllowHostRerun,
                SessionModel = string.IsNullOrWhiteSpace(SettingsSessionModel) ? null : SettingsSessionModel.Trim(),
                AgentPreset = string.IsNullOrWhiteSpace(SettingsAgentPreset) ? null : SettingsAgentPreset.Trim(),
                QuietHours = TodoPolicy.NormalizeQuietHours(SettingsQuietHours),
            }))
            {
                SettingsError = "Config not saved: agents.json write failed (corrupt file quarantined or write lock timed out)";
                return;
            }
        }
        catch (Exception ex)
        {
            SettingsError = "Write failed: " + ex.Message;
            return;
        }
        if (SettingsEnabled) _ = Task.Run(() => _autopilot()?.Start());
        SettingsOpen = false;
        StatusText = SettingsEnabled ? "Settings saved; autopilot on" : "Settings saved; autopilot off";
        RefreshHeader();
    }

    // ── 工具 ──

    /// <summary>该行归属工作区的队列；没有来源信息（单工作区调用）时退回本工作区。</summary>
    private TodoStore StoreOf(TodoRowViewModel row) => row.Source?.Store ?? _store;

    private async Task<string?> WriteAsync(TodoStore store, Func<TodoStore, string?> op)
    {
        string? error = null;
        await Task.Run(() => error = op(store));
        Refresh();
        return error;
    }

    private int NextOrder()
    {
        var items = _store.Load().Items.Where(i => i.Status == TodoStatus.Pending);
        return items.Select(i => i.Order).DefaultIfEmpty(0).Max() + 1;
    }

    private static string FormatChecks(IReadOnlyList<TodoCheck> checks) =>
        string.Join("\n", checks.Select(c => c.Kind == TodoCheckKind.Command
            ? $"command: {c.Command} => {c.ExpectExit ?? 0}"
            : $"file: {c.Path} {(c.Expect == TodoExpectation.Absent ? "absent" : "contains")} {c.Pattern}"));

    private static bool TryParseChecks(string text, out List<TodoCheck> checks, out string? error)
    {
        checks = [];
        error = null;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("command:", StringComparison.OrdinalIgnoreCase))
            {
                var rest = line["command:".Length..].Trim();
                var expect = 0;
                var arrow = rest.LastIndexOf("=>", StringComparison.Ordinal);
                if (arrow >= 0)
                {
                    var tail = rest[(arrow + 2)..].Trim();
                    if (int.TryParse(tail, out var parsed)) expect = parsed;
                    rest = rest[..arrow].Trim();
                }
                if (rest.Length == 0)
                {
                    error = "command check is missing a command";
                    return false;
                }
                checks.Add(new TodoCheck { Kind = TodoCheckKind.Command, Command = rest, ExpectExit = expect });
                continue;
            }
            if (line.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                var rest = line["file:".Length..].Trim();
                var expectAbsent = rest.Contains(" absent ", StringComparison.OrdinalIgnoreCase);
                var separator = expectAbsent ? " absent " : " contains ";
                var at = rest.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    error = "file check must be: file: <path> contains|absent <text>";
                    return false;
                }
                var path = rest[..at].Trim();
                var pattern = rest[(at + separator.Length)..].Trim();
                if (path.Length == 0 || pattern.Length == 0)
                {
                    error = "file check needs both a path and text";
                    return false;
                }
                checks.Add(new TodoCheck
                {
                    Kind = TodoCheckKind.FileContains,
                    Path = path,
                    Pattern = pattern,
                    Expect = expectAbsent ? TodoExpectation.Absent : TodoExpectation.Present,
                });
                continue;
            }
            error = "Unrecognized check: " + line;
            return false;
        }
        return true;
    }
}
