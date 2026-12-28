using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 工作台的宿主回调（plan §2.3 WorkbenchViewModel）：终端页签落在工作区状态上，
/// Agent 运行页与会话头来自窗口层，子 VM 只做投影与命令。
/// </summary>
public interface IWorkbenchHost
{
    IUiDispatcher Ui { get; }

    IUiScheduler Scheduler { get; }

    WorkspaceState State { get; }

    DetailsTabsViewModel Details { get; }

    string Cwd { get; }

    /// <summary>F3：终端输出到达时判断「在屏即已读」。</summary>
    bool IsWindowActive { get; }

    /// <summary>F3：后台终端新输出后按同一收件箱计数闪任务栏。</summary>
    void RaiseAttentionWindowHint();

    bool ShellIntegrationEnabled { get; }

    bool TerminalOpen { get; set; }

    bool IsBusy { get; }

    SessionRuntime? ActiveSessionRuntime { get; }

    string? ActiveSessionId { get; }

    string ActiveSessionTitle { get; }

    /// <summary>跨工作区跳转：按工作区 id 找它的根目录（宿主先切过去再聚焦）。</summary>
    string? CwdOfWorkspace(string workspaceId);

    /// <summary>终端输出里的 path:line 链接：交给宿主打开到文件查看器。</summary>
    void RaiseTerminalFileRef(string reference);

    void RaiseAgentTerminalFocusRequested(string path, string? entryId);

    void RaiseAgentTerminalDrawerOpened(AgentTerminalEntry entry);

    void AppendToComposer(string text);
}

/// <summary>
/// 工作台（plan §2.3 / Phase 3 第 7 步）：终端页签集合（唯一可多实例的右栏 kind）、
/// 页签关闭确认、排序 / 颜色 / 图标、文本存档恢复，以及「Agent 运行」页的投影。
/// 窗口 VM 保留同名转发属性 / 命令，AXAML 绑定与探针读取路径不变。
/// </summary>
public sealed partial class WorkbenchViewModel : ObservableObject, IPaneFreezable
{
    private readonly IWorkbenchHost _host;
    private readonly IAttentionService _attention;

    /// <summary>D4：非活动工作区期间不投影 Agent 运行页；解冻时补一次。</summary>
    private bool _frozen;
    private bool _deferred;

    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (value || !_deferred) return;
            _deferred = false;
            OnAgentTerminalsChanged();
        }
    }

    public WorkbenchViewModel(IWorkbenchHost host, IAttentionService? attention = null)
    {
        _host = host;
        _attention = attention ?? AttentionService.Shared;
        AgentTerminals = new(action => host.Ui.Post(action));
        // 注册表是窗口级单例：条目变化只刷新窗口级计数 / 摘要，不随工作区重建。
        AgentTerminals.Changed += OnAgentTerminalsChanged;
        _agentRunSource = new AgentRunSourceAdapter(this);
        _agentRunActions = new AgentRunActionsAdapter(this);
        AgentRuns.Attach(_agentRunSource, _agentRunActions, action => host.Ui.Post(action));
    }

    private List<TerminalTabRow> TerminalsList => _host.State.Terminals;

    private string ActiveTerminalIdValue
    {
        get => _host.State.ActiveTerminalId;
        set => _host.State.ActiveTerminalId = value;
    }

    private int TerminalSeq
    {
        get => _host.State.TerminalSeq;
        set => _host.State.TerminalSeq = value;
    }

    /// <summary>打开的终端页签（按打开顺序）；关闭时先停掉该页签的 PTY 再移出。</summary>
    public IReadOnlyList<TerminalTabRow> Terminals => TerminalsList;

    /// <summary>当前选中的终端页签 id；没有终端页签时为空。</summary>
    public string ActiveTerminalId
    {
        get => ActiveTerminalIdValue;
        set => ActiveTerminalIdValue = value;
    }

    /// <summary>页签集合回调 / 布局恢复用：直接换活动页签。</summary>
    public void SetActiveTerminal(string id) => ActiveTerminalIdValue = id;

    /// <summary>F5 <c>terminal send</c>：向指定页签（缺省活动页签）写入原文，不聚焦窗口。</summary>
    public bool SendToTerminal(string? id, string text)
    {
        var key = string.IsNullOrWhiteSpace(id) ? ActiveTerminalIdValue : id;
        var row = TerminalsList.FirstOrDefault(t => string.Equals(t.Id, key, StringComparison.Ordinal));
        if (row is null) return false;
        row.Terminal.SendRaw(text);
        return true;
    }

    /// <summary>F5 <c>terminal wait --for tui-idle</c>：运行态与最近一次输出时刻。</summary>
    public (bool Running, long LastOutputTicks) TerminalIdleState(string? id)
    {
        var key = string.IsNullOrWhiteSpace(id) ? ActiveTerminalIdValue : id;
        var terminal = TerminalsList.FirstOrDefault(t => string.Equals(t.Id, key, StringComparison.Ordinal))?.Terminal;
        return terminal is null ? (false, 0) : (terminal.Running, terminal.LastOutputTicks);
    }

    public bool HasTerminalTab => TerminalsList.Count > 0;

    /// <summary>当前终端页签的视图模型；没有页签时为空（窗口层回落到运行时自带终端）。</summary>
    public TerminalViewModel? ActiveTerminal =>
        TerminalsList.FirstOrDefault(t => t.Id == ActiveTerminalIdValue)?.Terminal;

    private static readonly DetailsTabKind AgentRunsTabKind = (DetailsTabKind)DetailsTabsViewModel.AgentRunsTabIndex;

    /// <summary>可选 profile（探测 + coax-terminal.json 配置）。首次访问才探测本机 shell。</summary>
    public IReadOnlyList<TerminalProfileConfig> TerminalProfileChoices => ProfileCatalog.All;

    public string DefaultTerminalProfileName => ProfileCatalog.Default?.Name ?? "Default";

    /// <summary>进程里的终端页签序号（恢复存档时按已用 id 继续往后取）。</summary>
    public int TerminalSeqValue => TerminalSeq;

    /// <summary>新建一条终端页签并聚焦（终端是唯一可多实例的 kind）。</summary>
    [RelayCommand]
    private void NewTerminalTab()
    {
        var row = CreateTerminalTab();
        _host.Details.DetailsPickerOpen = false;
        _host.Details.DetailsTab = 2;
        _host.Details.DetailsOpen = true;
        _host.TerminalOpen = true;
        row.Terminal.EnsureStartedAsync();
    }

    /// <summary>按 profile 新建终端（页签条菜单 / 空态入口 / 右键菜单共用）。</summary>
    [RelayCommand]
    private void NewTerminalTabWithProfile(string? profileId)
    {
        var row = CreateTerminalTab(null, ProfileCatalog.Find(profileId));
        _host.Details.DetailsPickerOpen = false;
        _host.Details.DetailsTab = 2;
        _host.Details.DetailsOpen = true;
        _host.TerminalOpen = true;
        row.Terminal.EnsureStartedAsync();
    }

    public TerminalTabRow CreateTerminalTab(string? title = null, TerminalProfileConfig? profile = null,
        IReadOnlyList<string>? restoreLines = null, string? tabId = null, string? tabColor = null,
        string? tabIcon = null)
    {
        TerminalSeq++;
        var name = string.IsNullOrWhiteSpace(title) ? "Terminal " + TerminalSeq : title.Trim();
        var picked = profile ?? ProfileCatalog.Default;
        var id = string.IsNullOrWhiteSpace(tabId) ? "term-" + TerminalSeq : tabId.Trim();
        // 存档 id 形如 term-N：序号继续往后取，避免新页签撞上恢复出来的 id。
        if (id.StartsWith("term-", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan(5), out var storedSeq) && storedSeq > TerminalSeq) TerminalSeq = storedSeq;
        // 新页签按现有终端的字符网格起 PTY：右侧栏宽度相同，OpenConsole 的 --width/--height
        // 与面板一致，不必等第一次排版后再 resize。
        var gridHint = ActiveTerminal?.ControlGridHint;
        var row = new TerminalTabRow
        {
            Id = id,
            // 标题按布局清单恢复，编号不再从 1 重数；没有存档时仍用「终端 N」。
            Title = name,
            InitialTitle = name,
            Color = tabColor ?? "",
            IconKey = tabIcon ?? "",
            Terminal = new TerminalViewModel(_host.Cwd, action => _host.Ui.Post(action),
                _host.ShellIntegrationEnabled, picked, _host.Scheduler, sessionId: id)
            {
                ControlGridHint = gridHint,
            },
        };
        // 文本恢复（R6）：按页签位置回填上一次的滚动区文本，PTY 仍等可见时再起。
        if (restoreLines is { Count: > 0 }) row.Terminal.RestoreOutput(restoreLines);
        TerminalsList.Add(row);
        ActiveTerminalIdValue = row.Id;
        // 页签标题跟 shell 走：OSC 0/2 的窗口标题 / 前景命令 / cwd 变化 → 页签文字（VS Code 同义）。
        row.Terminal.TitleInputChanged += () => _host.Ui.Post(() => RefreshTerminalTabTitle(row));
        // 终端输出里的 path:line 链接：交给宿主打开到文件查看器（与正文文件引用同一条链）。
        row.Terminal.FileReferenceRequested += reference => _host.Ui.Post(() => _host.RaiseTerminalFileRef(reference));
        // F3：终端输出 / bell 进统一注意力收件箱；当前页签且窗口在前台视为已读。
        row.Terminal.Lines.CollectionChanged += (_, _) => RaiseTerminalAttention(row);
        row.Terminal.BellReceived += () => RaiseTerminalAttention(row);
        // 失败命令 Quick Fix（R3/R8.3）：命令 + 输出作为上下文进会话输入框，由用户决定发送。
        row.Terminal.QuickFixRequested += context => _host.Ui.Post(() => _host.AppendToComposer(context));
        NotifyTerminalsChanged();
        _host.Details.RefreshDetailsTabs();
        return row;
    }

    /// <summary>
    /// 终端页签标题：优先 shell 的窗口标题（OSC 0/2），其次前景命令，再次工作目录名；
    /// 只在文字真的变了才重建页签条（标题随提示符刷新时不该每拍重排一次条）。
    /// </summary>
    private void RefreshTerminalTabTitle(TerminalTabRow row)
    {
        if (row.UserTitled) return;
        var title = row.Terminal.ScreenTitle;
        if (string.IsNullOrWhiteSpace(title)) title = row.Terminal.ForegroundCommand;
        if (string.IsNullOrWhiteSpace(title)) title = System.IO.Path.GetFileName(row.Terminal.WorkingDirectory);
        if (string.IsNullOrWhiteSpace(title)) return;
        title = title.Trim();
        // shell 常把可执行文件全路径当标题：页签只留文件名（pwsh、node …），与 VS Code 的观感一致。
        if (title.Contains('\\') || title.Contains('/')) title = System.IO.Path.GetFileName(title);
        if (title.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) title = title[..^4];
        if (string.IsNullOrWhiteSpace(title)) return;
        if (title.Length > 40) title = Services.GraphemeTruncation.Truncate(title, 40);
        if (string.Equals(row.Title, title, StringComparison.Ordinal)) return;
        row.Title = title;
        _host.Details.RefreshDetailsTabs();
    }

    /// <summary>关闭一条终端页签：结束该 PTY；关的是当前页签时切到剩下的页签。</summary>
    [RelayCommand]
    private void CloseTerminalTab(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        var row = TerminalsList.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        // 注入 shell 集成时按 §9.3-11 用 ShellState == Running 判断：命令结束回到提示符就不再确认。
        // 没有注入的页签 ShellState 不会变化，退回「终端进程还活着」这一层判断，确认不被关掉。
        var busy = row.Terminal.ShellBusy;
        if (TerminalSettings.CloseConfirm &&
            (busy || (row.Terminal.Running && !row.Terminal.ShellIntegrationOn)))
        {
            PendingCloseTerminalId = row.Id;
            PendingCloseTerminalText = busy
                ? $"\"{row.Title}\" has a command running; closing will end the terminal process (pid {row.Terminal.ChildPid})."
                : $"\"{row.Title}\" is still running; closing will end the terminal process (pid {row.Terminal.ChildPid}).";
            return;
        }
        ForceCloseTerminalTab(row);
    }

    [ObservableProperty]
    private string _pendingCloseTerminalId = "";

    [ObservableProperty]
    private string _pendingCloseTerminalText = "";

    public bool HasPendingCloseTerminal => PendingCloseTerminalId.Length > 0;

    partial void OnPendingCloseTerminalIdChanged(string value) =>
        OnPropertyChanged(nameof(HasPendingCloseTerminal));

    /// <summary>确认关闭：按待确认 id 真关。</summary>
    [RelayCommand]
    private void ConfirmCloseTerminal()
    {
        var id = PendingCloseTerminalId;
        PendingCloseTerminalId = "";
        PendingCloseTerminalText = "";
        if (id.Length == 0) return;
        var row = TerminalsList.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is not null) ForceCloseTerminalTab(row);
    }

    [RelayCommand]
    private void CancelCloseTerminal()
    {
        PendingCloseTerminalId = "";
        PendingCloseTerminalText = "";
    }

    /// <summary>重命名终端页签（R1）：写 InitialTitle 并标记用户改名，shell 标题不再覆盖。</summary>
    public void RenameTerminalTab(string? id, string title)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(title)) return;
        var row = TerminalsList.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        var name = title.Trim();
        if (name.Length > 40) name = Services.GraphemeTruncation.Truncate(name, 40);
        row.InitialTitle = name;
        row.UserTitled = true;
        row.Title = name;
        _host.Details.RefreshDetailsTabs();
    }

    /// <summary>页签颜色（R1）：<c>#RRGGBB</c>；空串恢复主题色。</summary>
    public void SetTerminalTabColor(string? id, string color)
    {
        if (string.IsNullOrEmpty(id)) return;
        var row = TerminalsList.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        var value = color.Trim();
        row.Color = value.Length == 7 && value[0] == '#' && value[1..].All(Uri.IsHexDigit) ? value : "";
        _host.Details.RefreshDetailsTabs();
    }

    /// <summary>页签图标（R1）：资源键形如 <c>IconTerminal</c>；空串恢复默认终端图标。</summary>
    public void SetTerminalTabIcon(string? id, string iconKey)
    {
        if (string.IsNullOrEmpty(id)) return;
        var row = TerminalsList.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        var value = iconKey.Trim();
        row.IconKey = value.StartsWith("Icon", StringComparison.Ordinal) && value.Length <= 32 ? value : "";
        _host.Details.RefreshDetailsTabs();
    }

    /// <summary>拖拽排序（R1）：把终端页签移动到目标下标（只动终端这一组，其余 kind 的位置不变）。</summary>
    public void MoveTerminalTab(string? id, int targetIndex)
    {
        if (string.IsNullOrEmpty(id)) return;
        var row = TerminalsList.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null) return;
        var from = TerminalsList.IndexOf(row);
        var to = Math.Clamp(targetIndex, 0, TerminalsList.Count - 1);
        if (from == to) return;
        TerminalsList.RemoveAt(from);
        TerminalsList.Insert(to, row);
        OnPropertyChanged(nameof(Terminals));
        _host.Details.RefreshDetailsTabs();
    }

    public void ForceCloseTerminalTab(TerminalTabRow row)
    {
        var index = TerminalsList.IndexOf(row);
        TerminalsList.Remove(row);
        // F3：关掉的页签不再占注意力。
        _attention.Dismiss(_host.Cwd, "terminal:" + row.Id);
        // A1：默认保留进程（分离），「重新打开已关闭的终端」可接回；关掉 parkOnClose 时照旧结束。
        if (TerminalSettings.ParkOnClose) row.Terminal.Park(); else row.Terminal.Shutdown();
        if (TerminalSettings.ParkOnClose) RememberClosedTerminal(row);
        if (string.Equals(ActiveTerminalIdValue, row.Id, StringComparison.Ordinal))
        {
            // 关掉活动页签后接住原位：优先右边一条，没有就左边一条（条上顺序与视觉一致）。
            var next = TerminalsList.Count == 0
                ? null
                : TerminalsList[Math.Clamp(index, 0, TerminalsList.Count - 1)];
            ActiveTerminalIdValue = next?.Id ?? "";
        }
        NotifyTerminalsChanged();
        if (_host.Details.DetailsTab == 2)
        {
            if (TerminalsList.FirstOrDefault(t => string.Equals(t.Id, ActiveTerminalIdValue, StringComparison.Ordinal))
                is { } next) next.Terminal.EnsureStartedAsync();
            else _host.Details.FocusNextOpenTab(2);
        }
        _host.Details.RefreshDetailsTabs();
    }

    public void CloseAllTerminalTabs()
    {
        if (TerminalsList.Count == 0) return;
        foreach (var row in TerminalsList)
        {
            row.Terminal.Shutdown();
            _attention.Dismiss(_host.Cwd, "terminal:" + row.Id);
        }
        TerminalsList.Clear();
        ActiveTerminalIdValue = "";
        NotifyTerminalsChanged();
    }

    /// <summary>A1：最近关闭且可接回的终端页签（同工作区、进程可能仍在）。</summary>
    private sealed record ClosedTerminal(string Id, string Title, string Cwd, string Color, string IconKey);

    private readonly List<ClosedTerminal> _closedTerminals = [];

    private const int MaxClosedTerminals = 10;

    /// <summary>「重新打开已关闭的终端」是否可用。</summary>
    [ObservableProperty]
    private bool _hasClosedTerminal;

    private void RememberClosedTerminal(TerminalTabRow row)
    {
        _closedTerminals.RemoveAll(c => string.Equals(c.Id, row.Id, StringComparison.Ordinal));
        _closedTerminals.Add(new ClosedTerminal(row.Id, row.InitialTitle, _host.Cwd, row.Color, row.IconKey));
        while (_closedTerminals.Count > MaxClosedTerminals) _closedTerminals.RemoveAt(0);
        HasClosedTerminal = _closedTerminals.Count > 0;
    }

    /// <summary>
    /// A1：重新打开最近关闭的终端。进程还在会话表里就接回（先回放分离期间的输出），
    /// 已退出则按原 id / 标题 / 颜色起一个新 shell。
    /// </summary>
    [RelayCommand]
    private void ReopenClosedTerminal()
    {
        while (_closedTerminals.Count > 0)
        {
            var closed = _closedTerminals[^1];
            _closedTerminals.RemoveAt(_closedTerminals.Count - 1);
            HasClosedTerminal = _closedTerminals.Count > 0;
            // 切过工作区后不接回别的目录的页签：那里的终端有它自己的页签条。
            if (!string.Equals(closed.Cwd, _host.Cwd, StringComparison.OrdinalIgnoreCase)) continue;
            if (TerminalsList.Any(t => string.Equals(t.Id, closed.Id, StringComparison.Ordinal))) continue;
            var row = CreateTerminalTab(closed.Title, null, null, closed.Id, closed.Color, closed.IconKey);
            _host.Details.DetailsTab = 2;
            _host.Details.DetailsOpen = true;
            _host.TerminalOpen = true;
            row.Terminal.EnsureStartedAsync();
            _host.Details.RefreshDetailsTabs();
            return;
        }
    }

    private void NotifyTerminalsChanged()
    {
        OnPropertyChanged(nameof(Terminals));
        OnPropertyChanged(nameof(ActiveTerminalId));
        OnPropertyChanged(nameof(HasTerminalTab));
    }

    /// <summary>选中 / 切走终端页签后由页签集合回调：窗口层补发派生的绑定通知。</summary>
    public void NotifyActiveTerminalChanged()
    {
        OnPropertyChanged(nameof(ActiveTerminalId));
        OnPropertyChanged(nameof(ActiveTerminal));
    }

    /// <summary>终端页签集合变化（新建 / 关闭 / 排序）后的通知。</summary>
    public void NotifyTerminalListsChanged() => NotifyTerminalsChanged();

    /// <summary>
    /// F3：后台终端有新输出 / bell 时记一条注意力；当前页签在屏且窗口在前台时同键清除。
    /// 侧栏徽标与任务栏闪烁都读同一个 <see cref="IAttentionService"/>。
    /// </summary>
    private void RaiseTerminalAttention(TerminalTabRow row)
    {
        var onScreen = _host.IsWindowActive &&
                       string.Equals(ActiveTerminalIdValue, row.Id, StringComparison.Ordinal) &&
                       _host.Details.ShowTerminalPanel;
        _attention.Raise(new AttentionEntry(_host.Cwd, "terminal:" + row.Id,
            AttentionKind.Done, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), onScreen));
        if (!onScreen) _host.RaiseAttentionWindowHint();
    }

    /// <summary>工作区状态换了一份：页签集合整体换了引用，统一补发通知。</summary>
    public void NotifyRestored() => NotifyTerminalsChanged();

    /// <summary>
    /// 存档终端文本（R6）：退出 / 切走工作区时调用。按页签位置记最后 200 行，
    /// 下次启动由 <see cref="CreateTerminalTab"/> 回填到滚动区。
    /// </summary>
    public void CaptureTerminalRestore()
    {
        var tabs = new List<(string?, string, IReadOnlyList<string>)>(TerminalsList.Count);
        foreach (var row in TerminalsList)
            tabs.Add((row.Id, row.InitialTitle, row.Terminal.SnapshotText(TerminalRestoreStore.MaxLines)));
        TerminalRestoreStore.Save(_host.Cwd, tabs);
    }

    /// <summary>各终端页签的标题（顺序与 <see cref="Terminals"/> 一致），供布局清单落盘。</summary>
    public IReadOnlyList<string> TerminalTitlesSnapshot() =>
        TerminalsList.Select(t => string.IsNullOrEmpty(t.InitialTitle) ? t.Title : t.InitialTitle).ToList();

    /// <summary>各终端页签的稳定 id（顺序同上），文本恢复按它匹配。</summary>
    public IReadOnlyList<string> TerminalIdsSnapshot() => TerminalsList.Select(t => t.Id).ToList();

    /// <summary>各终端页签的颜色（空串 = 主题色），供布局清单落盘。</summary>
    public IReadOnlyList<string> TerminalColorsSnapshot() => TerminalsList.Select(t => t.Color).ToList();

    /// <summary>各终端页签的图标资源键（空串 = 默认图标）。</summary>
    public IReadOnlyList<string> TerminalIconsSnapshot() => TerminalsList.Select(t => t.IconKey).ToList();

    /// <summary>活动终端在 <see cref="Terminals"/> 里的下标；没有终端页签时返回 -1。</summary>
    public int ActiveTerminalIndex()
    {
        for (var i = 0; i < TerminalsList.Count; i++)
        {
            if (string.Equals(TerminalsList[i].Id, ActiveTerminalIdValue, StringComparison.Ordinal)) return i;
        }
        return TerminalsList.Count > 0 ? 0 : -1;
    }

    // ── agent 终端条带（P1/P2：宿主 run_terminal + ACP terminal_* 的统一投影） ──

    /// <summary>
    /// 窗口级 agent 终端注册表（设计文档 §4.2）：与页签无关，所有工作区与 worker 共享；
    /// 切工作区只换可见投影，不重建也不清空条目。
    /// </summary>
    public AgentTerminals AgentTerminals { get; }

    /// <summary>
    /// 「Agent 运行」页（与文件 / 检查器 / 工作台同级）的视图模型。数据全部由本类投影：
    /// 条目来自 <see cref="AgentTerminals"/>，页头来自当前会话；行对象由页面按 id 原地更新。
    /// </summary>
    public AgentRunPageViewModel AgentRuns { get; } = new();

    private readonly AgentRunSourceAdapter _agentRunSource;
    private readonly AgentRunActionsAdapter _agentRunActions;
    private IUiTimer? _agentRunTicker;

    /// <summary>注册表 + 会话头 → 页面快照。只读投影，不改注册表。</summary>
    private sealed class AgentRunSourceAdapter : IAgentRunSource
    {
        private readonly WorkbenchViewModel _owner;

        public AgentRunSourceAdapter(WorkbenchViewModel owner) => _owner = owner;

        public AgentRunSessionSnapshot? Snapshot => _owner.BuildAgentRunSnapshot();

        public event EventHandler? Changed;

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>页面上的按钮落到注册表：停止 / 展开输出 / 清除已完成。</summary>
    private sealed class AgentRunActionsAdapter : IAgentRunActions
    {
        private readonly WorkbenchViewModel _owner;

        public AgentRunActionsAdapter(WorkbenchViewModel owner) => _owner = owner;

        public void StopTurn(string turnId) => _owner.AgentTerminals.Stop(turnId);

        public void ToggleTurnOutput(string turnId) => _owner.ToggleAgentRunOutput(turnId);

        public void ClearCompletedTurns() => _owner.AgentTerminals.ClearCompleted();
    }

    public ObservableCollection<AgentTerminalEntry> AgentTerminalRuns => AgentTerminals.Entries;

    public int AgentTerminalRunningCount => AgentTerminals.RunningCount;

    public bool HasAgentTerminals => AgentTerminals.Count > 0;

    /// <summary>页头 chip 的可见性（只在有运行项时出现）。</summary>
    public bool AgentTerminalsRunning => AgentTerminalRunningCount > 0;

    /// <summary>收起态的摘要：运行数 + 最近一条命令；无运行项时退化成记录数。</summary>
    public string AgentTerminalSummary
    {
        get
        {
            var running = AgentTerminalRunningCount;
            var latest = AgentTerminals.Entries.FirstOrDefault();
            if (running > 0)
                return latest is null
                    ? $"{running} agent commands running"
                    : $"{running} agent commands running · latest {latest.EntryName}";
            return $"Agent runs ({AgentTerminals.Count})";
        }
    }

    private void OnAgentTerminalsChanged()
    {
        if (_frozen)
        {
            _deferred = true;
            return;
        }
        OnPropertyChanged(nameof(AgentTerminalRunningCount));
        OnPropertyChanged(nameof(HasAgentTerminals));
        OnPropertyChanged(nameof(AgentTerminalsRunning));
        OnPropertyChanged(nameof(AgentTerminalSummary));
        // 页签条上的运行点只写一次布尔值：逐行输出不触发页签集合重建。
        var busy = AgentTerminalRunningCount > 0;
        foreach (var row in _host.Details.DetailsTabs)
        {
            if (row.Kind != AgentRunsTabKind) continue;
            if (row.IsBusy != busy) row.IsBusy = busy;
            break;
        }
        UpdateAgentRunTicker();
        RefreshAgentRunPage();
    }

    /// <summary>页头 chip：定位最近一条运行记录（后台工作区先切过去）。</summary>
    [RelayCommand]
    private void OpenAgentTerminals()
    {
        var entry = AgentTerminals.Entries.FirstOrDefault(e => e.IsRunning)
                    ?? AgentTerminals.Entries.FirstOrDefault();
        if (entry?.WorkspaceId is { Length: > 0 } workspaceId &&
            !string.Equals(workspaceId, _host.State.WorkspaceId, StringComparison.Ordinal))
        {
            if (_host.CwdOfWorkspace(workspaceId) is { } path)
            {
                _host.RaiseAgentTerminalFocusRequested(path, entry.Id);
                return;
            }
        }
        FocusAgentTerminals(entry?.Id);
    }

    /// <summary>
    /// 切到右栏的 agent 运行记录页；<paramref name="entryId"/> 非空时同时展开该条输出。
    /// 页面是单例，用户终端仍留在各自的终端页签里，两者互不占用。
    /// </summary>
    public void FocusAgentTerminals(string? entryId)
    {
        AgentTerminalEntry? target = null;
        if (entryId is not null)
        {
            target = AgentTerminals.Entries.FirstOrDefault(e =>
                string.Equals(e.Id, entryId, StringComparison.Ordinal));
            if (target is not null) target.IsExpanded = true;
        }
        _host.Details.DetailsPickerOpen = false;
        _host.Details.DetailsOpen = true;
        _host.Details.AgentRunsTabOpen = true;
        _host.Details.DetailsTab = DetailsTabsViewModel.AgentRunsTabIndex;
        // 这一页只承载 agent 记录；用户终端页签不受影响，也不因为跳转被打开。
        _host.Details.RefreshDetailsTabs();
        OnPropertyChanged(nameof(AgentTerminalSummary));
        // 抽屉在页面模板里：等页面真的切过去再让宿主滚到底（宿主内部用 Background 档找滚动条）。
        if (target is not null) _host.RaiseAgentTerminalDrawerOpened(target);
    }

    /// <summary>当前会话 + 注册表 → 页面快照；条目顺序与注册表一致（新到旧）。</summary>
    private AgentRunSessionSnapshot BuildAgentRunSnapshot()
    {
        var runtime = _host.ActiveSessionRuntime;
        var entries = AgentTerminals.Entries;
        var turns = new List<AgentRunTurnSnapshot>(entries.Count);
        foreach (var entry in entries)
        {
            turns.Add(new AgentRunTurnSnapshot
            {
                Id = entry.Id,
                Title = entry.EntryName,
                Detail = entry.Command,
                OriginLabel = entry.OriginLabel,
                WorkspaceLabel = entry.WorkspaceLabel,
                State = entry.State switch
                {
                    AgentTerminalState.Running => AgentRunTurnState.Running,
                    AgentTerminalState.Killed => AgentRunTurnState.Aborted,
                    AgentTerminalState.TimedOut => AgentRunTurnState.TimedOut,
                    AgentTerminalState.Exited => entry.IsOk ? AgentRunTurnState.Ok : AgentRunTurnState.Failed,
                    _ => AgentRunTurnState.Failed,
                },
                ExitCode = entry.ExitCode,
                StopRequested = entry.StopRequested,
                StartedAt = entry.StartedAt,
                Elapsed = entry.Elapsed,
                OutputTail = entry.OutputTail,
                // 抽屉文本交给页面按 OutputTail 现算并按引用缓存：每秒投影 200 条时不重复洗 ANSI。
                DrawerText = null,
                OutputBytes = entry.OutputBytes,
                IsExpanded = entry.IsExpanded,
                CanStop = entry.CanStop,
            });
        }

        return new AgentRunSessionSnapshot
        {
            SessionId = runtime?.SessionId ?? _host.ActiveSessionId ?? "",
            Title = runtime?.Title ?? _host.ActiveSessionTitle,
            AgentName = runtime?.AgentName ?? "",
            ModelName = runtime?.ModelName ?? "",
            StatusText = runtime?.StatusText ?? "",
            StatusState = runtime?.StatusState ?? "ready",
            TurnSeq = runtime?.TurnSeq ?? 0,
            Busy = runtime?.Busy ?? _host.IsBusy,
            AutoContinues = runtime is { AutoContinues: > 0 },
            UsageText = runtime?.UsageText ?? "",
            Turns = turns,
        };
    }

    /// <summary>页面上的「展开输出」：切条目抽屉后重新投影（行按 id 复用，集合不动）。</summary>
    private void ToggleAgentRunOutput(string turnId)
    {
        var entry = AgentTerminals.Entries.FirstOrDefault(e =>
            string.Equals(e.Id, turnId, StringComparison.Ordinal));
        if (entry is null) return;
        ToggleAgentTerminalOutput(entry);
    }

    /// <summary>页面不可见时不投影：条目最多 200 条，隐藏页刷新纯属浪费。</summary>
    public void RefreshAgentRunPage()
    {
        if (_frozen)
        {
            _deferred = true;
            return;
        }
        if (!_host.Details.ShowAgentRunsPanel) return;
        _agentRunSource.Raise();
    }

    /// <summary>有运行中的命令时每秒投影一次，让「进行中 12s」这类文案走动。</summary>
    private void UpdateAgentRunTicker()
    {
        var needed = AgentTerminalRunningCount > 0;
        if (needed == (_agentRunTicker is not null)) return;
        if (needed)
        {
            _agentRunTicker = _host.Scheduler.Create(TimeSpan.FromSeconds(1), RefreshAgentRunPage);
            _agentRunTicker.Start();
        }
        else
        {
            _agentRunTicker?.Stop();
            _agentRunTicker = null;
        }
    }

    /// <summary>窗口关闭：停掉「Agent 运行」页的每秒投影。</summary>
    public void StopAgentRunPage()
    {
        if (_agentRunTicker is null) return;
        _agentRunTicker.Stop();
        _agentRunTicker = null;
    }

    [RelayCommand]
    private void StopAgentTerminal(AgentTerminalEntry? entry)
    {
        if (entry is null) return;
        AgentTerminals.Stop(entry.Id);
    }

    [RelayCommand]
    private void ToggleAgentTerminalOutput(AgentTerminalEntry? entry)
    {
        if (entry is null) return;
        entry.IsExpanded = !entry.IsExpanded;
        if (entry.IsExpanded) _host.RaiseAgentTerminalDrawerOpened(entry);
        RefreshAgentRunPage();
    }

    [RelayCommand]
    private void ClearCompletedAgentTerminals() => AgentTerminals.ClearCompleted();
}
