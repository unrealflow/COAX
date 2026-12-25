using System.Collections.ObjectModel;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 右栏页签集合的宿主回调：终端实例与主区联动属于窗口 VM（Workbench 层），
/// 页签集合只负责「哪些 kind 在条上、当前选中哪一个」。
/// </summary>
public interface IDetailsTabsHost
{
    string Cwd { get; }

    IReadOnlyList<TerminalTabRow> TerminalTabs { get; }

    string ActiveTerminalId { get; set; }

    bool PaneStateApplied { get; set; }

    bool TerminalOpen { get; set; }

    int AgentRunningCount { get; }

    TerminalTabRow CreateTerminalTab(string? title = null, TerminalProfileConfig? profile = null,
        IReadOnlyList<string>? restoreLines = null, string? tabId = null, string? tabColor = null,
        string? tabIcon = null);

    void EnsureTerminalStarted(TerminalTabRow row);

    void CloseTerminalTab(string? id);

    void ForceCloseTerminalTab(TerminalTabRow row);

    void CloseAllTerminalTabs();

    void RequestSourceControlRefresh();

    /// <summary>页签行选中变化后，窗口 VM 补发 <c>ActiveTerminalId</c> / <c>Terminal</c> 通知。</summary>
    void NotifyActiveTerminalChanged();

    /// <summary>页签条刷新后，窗口 VM 补发由终端集合派生的可见性通知。</summary>
    void NotifyTerminalListsChanged();

    void NotifyMainPanels();

    /// <summary>导航类右栏动作前回到 Conversation 主面板（面板路由文档 §5.5）。</summary>
    void ShowConversationPanel();

    /// <summary>当前是否停在顶层页（TODO / 自动化）：顶层页打开时右栏动作先回 Conversation。</summary>
    bool MainPanelActive { get; }

    void FlushTrajectoryIfDirty();
}

/// <summary>
/// 右栏页签集合与每页签工厂（plan §2.3 DetailsTabsViewModel）。
/// 条上顺序：工作台 → 文件 → 终端 × N → 检查器 → Agent 运行 → 源代码管理；
/// 集合按 <see cref="DetailsTabRow.Key"/> 就地合并，切换只改 <c>IsActive</c>，不重建条。
/// </summary>
public sealed partial class DetailsTabsViewModel : ObservableObject, IPaneFreezable
{
    private readonly IDetailsTabsHost _host;

    /// <summary>D4：非活动工作区的页签条刷新只置脏，切回时补一次。</summary>
    private bool _frozen;
    private bool _refreshDeferred;

    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (!value && _refreshDeferred) RefreshDetailsTabs();
        }
    }

    public DetailsTabsViewModel(IDetailsTabsHost host) => _host = host;

    /// <summary>源代码管理页在 DetailsTab 序列里的下标（0 工作台 / 1 文件 / 2 终端 / 3 检查器 / 4 Agent 运行 / 5 源代码管理 / 6 VPN）。</summary>
    public const int SourceControlTabIndex = 5;

    /// <summary>agent 运行记录页的下标：枚举 <see cref="DetailsTabKind"/> 只声明到检查器，运行记录页复用同一个 int 空间。</summary>
    public const int AgentRunsTabIndex = 4;

    /// <summary>VPN 页签的下标（窗口级单例；追加在 5 之后，避免改动既有页签编号）。</summary>
    public const int VpnTabIndex = 6;

    private static readonly DetailsTabKind AgentRunsTabKind = (DetailsTabKind)AgentRunsTabIndex;

    [ObservableProperty]
    private bool _detailsOpen;

    [ObservableProperty]
    private bool _detailsMaximized;

    [ObservableProperty]
    private int _detailsTab = 1;

    [ObservableProperty]
    private bool _detailsPickerOpen;

    [ObservableProperty]
    private bool _workbenchTabOpen = true;

    [ObservableProperty]
    private bool _filesTabOpen = true;

    [ObservableProperty]
    private bool _inspectorTabOpen;

    [ObservableProperty]
    private bool _sourceControlTabOpen;

    [ObservableProperty]
    private bool _agentRunsTabOpen;

    [ObservableProperty]
    private bool _vpnTabOpen;

    /// <summary>布局恢复期间抑制「设 DetailsTab 即打开该页签」的副作用。</summary>
    private bool _suppressTabAutoOpen;

    public bool ShowDetailsEmpty => !HasAnyDetailsTab || DetailsPickerOpen;

    public bool ShowWorkbenchPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == 0 && WorkbenchTabOpen;

    public bool ShowFilesPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == 1 && FilesTabOpen;

    public bool ShowTerminalPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == 2 && HasTerminalTab;

    public bool ShowInspectorPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == 3 && InspectorTabOpen;

    public bool ShowSourceControlPanel =>
        DetailsOpen && !DetailsPickerOpen && DetailsTab == SourceControlTabIndex && SourceControlTabOpen;

    public bool ShowAgentRunsPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == AgentRunsTabIndex && AgentRunsTabOpen;

    public bool ShowVpnPanel => DetailsOpen && !DetailsPickerOpen && DetailsTab == VpnTabIndex && VpnTabOpen;

    private bool HasTerminalTab => _host.TerminalTabs.Count > 0;

    /// <summary>details 页签条的数据源（顺序：工作台 → 文件 → 终端 × N → 检查器 → Agent 运行 → 源代码管理）。</summary>
    public ObservableCollection<DetailsTabRow> DetailsTabs
    {
        get => _detailsTabs;
        private set => SetProperty(ref _detailsTabs, value);
    }

    private ObservableCollection<DetailsTabRow> _detailsTabs = [];

    // ── D1：右栏分屏。主组 = 现有页签条（DetailsTabs），副组 = 从主组拆出的页签。 ──
    // 终端归属靠稳定 id 记录：拆组只改条上归属，PTY 与视图实例不重建（验收「拖组不重建终端」）。
    [ObservableProperty]
    private bool _groupSplit;

    /// <summary>副组宽度占整条右栏的比例（0.2–0.8），组间拖动条写入。</summary>
    [ObservableProperty]
    private double _groupRatio = 0.5;

    private readonly List<PaneTabRef> _secondaryRefs = [];

    /// <summary>副组页签条（独立于主组；与主组的 Kind 可重复，终端按 id 唯一）。</summary>
    public ObservableCollection<DetailsTabRow> SecondaryTabs { get; } = [];

    /// <summary>副组活动页签的 kind（-1 = 无）。</summary>
    [ObservableProperty]
    private int _secondaryActiveKind = -1;

    public bool HasSecondaryTabs => SecondaryTabs.Count > 0;

    /// <summary>副组登记的终端 id：主组签条与终端宿主据此让位（PTY 与视图实例不变）。</summary>
    public IReadOnlyList<string> SecondaryTerminalIds =>
        _secondaryRefs.Where(r => r.Kind == 2)
            .Select(r => r.TerminalId ?? "")
            .Where(id => id.Length > 0)
            .ToList();

    /// <summary>副组内容可见性：只承载轻量页（文件 / 终端 / Agent 运行 / 源代码管理）。</summary>
    public bool ShowSecondaryFilesPanel => GroupSplit && SecondaryActiveKind == 1 && HasSecondaryKind(1);

    public bool ShowSecondaryTerminalPanel =>
        GroupSplit && SecondaryActiveKind == 2 && SecondaryTerminalTab() is not null;

    public bool ShowSecondaryAgentRunsPanel => GroupSplit && SecondaryActiveKind == AgentRunsTabIndex;

    public bool ShowSecondarySourceControlPanel => GroupSplit && SecondaryActiveKind == SourceControlTabIndex;

    private bool HasSecondaryKind(int kind) => _secondaryRefs.Any(r => r.Kind == kind);

    public TerminalTabRow? SecondaryTerminalTab()
    {
        var id = _secondaryRefs.FirstOrDefault(r => r.Kind == 2)?.TerminalId;
        if (string.IsNullOrEmpty(id)) return null;
        return _host.TerminalTabs.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
    }

    /// <summary>右栏里还有任何页签（空态按钮组的反面）。</summary>
    public bool HasAnyDetailsTab =>
        WorkbenchTabOpen || FilesTabOpen || HasTerminalTab || InspectorTabOpen
        || SourceControlTabOpen || AgentRunsTabOpen || VpnTabOpen || HasSecondaryTabs;

    /// <summary>页签条上的 kind 当前是否在条上；终端按「有没有终端页签」判定。</summary>
    public bool IsPaneTabOpen(int kind) => kind switch
    {
        0 => WorkbenchTabOpen,
        1 => FilesTabOpen,
        2 => HasTerminalTab,
        3 => InspectorTabOpen,
        4 => AgentRunsTabOpen,
        SourceControlTabIndex => SourceControlTabOpen,
        VpnTabIndex => VpnTabOpen,
        _ => false,
    };

    /// <summary>按布局清单恢复页签集合与活动页签（显式空列表留在空态）。</summary>
    public void ApplyLayoutSelection(int tab, bool open)
    {
        DetailsPickerOpen = false;
        _suppressTabAutoOpen = true;
        try
        {
            var target = Math.Clamp(tab, 0, VpnTabIndex);
            // 旧布局文件没有页签集合：目标 kind 不在条上就退到条上的第一个，
            // 否则面板全隐藏、空态又被「有条」挡住，右栏会读作一块空白。
            if (!IsPaneTabOpen(target))
            {
                var first = Enumerable.Range(0, VpnTabIndex + 1).FirstOrDefault(IsPaneTabOpen, -1);
                if (first >= 0) target = first;
            }
            DetailsTab = target;
        }
        finally
        {
            _suppressTabAutoOpen = false;
        }
        DetailsOpen = open;
        RefreshDetailsTabs();
    }

    public void SetPaneTabOpen(int kind, bool open)
    {
        switch (kind)
        {
            case 0: WorkbenchTabOpen = open; break;
            case 1: FilesTabOpen = open; break;
            case 3: InspectorTabOpen = open; break;
            case 4: AgentRunsTabOpen = open; break;
            case SourceControlTabIndex: SourceControlTabOpen = open; break;
            case VpnTabIndex: VpnTabOpen = open; break;
            case 2:
                // 终端没有单一开关：收起这个 kind 等于关掉本工作区的全部终端页签。
                if (!open) _host.CloseAllTerminalTabs();
                break;
            default: return;
        }
        RefreshDetailsTabs();
        _host.NotifyMainPanels();
    }

    /// <summary>收起 / 展开 details 列（Ctrl+Alt+B）；展开时回到上一个页签。</summary>
    [RelayCommand]
    private void ToggleDetails()
    {
        // 面板路由 §5.5：顶层页打开时先无条件回 Conversation，再执行展开 / 收起（DetailsOpen 已为 true 也要回）。
        if (_host.MainPanelActive) _host.ShowConversationPanel();
        DetailsOpen = !DetailsOpen;
    }

    /// <summary>右栏最大化：临时占满主区，center 收成 0 宽（右栏页签条仍可点回）。</summary>
    [RelayCommand]
    private void ToggleDetailsMaximized()
    {
        if (!DetailsOpen) return;
        DetailsMaximized = !DetailsMaximized;
    }

    /// <summary>空态按钮组：按 kind 打开页签（0 工作台 / 1 文件 / 2 终端 / 3 检查器 / 4 Agent 运行 / 5 源代码管理 / 6 VPN）。</summary>
    [RelayCommand]
    private void OpenDetailsTab(string? kind)
    {
        if (!int.TryParse(kind, out var value) || value is < 0 or > VpnTabIndex) return;
        _host.ShowConversationPanel();
        ShowPaneTab(value);
    }

    /// <summary>
    /// 页签条上的「+ ▾」：打开与「页签全关」相同的那块入口页（工作台 / 文件 / 检查器 /
    /// Agent 运行 / 新建终端）。再点一次收起并回到当前页签，选任一入口后也会自动收起。
    /// </summary>
    [RelayCommand]
    private void ToggleDetailsPicker()
    {
        if (!DetailsPickerOpen) _host.ShowConversationPanel();
        DetailsPickerOpen = !DetailsPickerOpen;
        DetailsOpen = true;
        _host.NotifyMainPanels();
    }

    /// <summary>打开某页签（页头按钮 / 快捷键 / 空态按钮）：顺手把它放回页签条。</summary>
    public void ShowPaneTab(int index)
    {
        DetailsPickerOpen = false;
        TerminalTabRow? created = null;
        if (index == 2 && !HasTerminalTab) created = _host.CreateTerminalTab();
        if (index == AgentRunsTabIndex) AgentRunsTabOpen = true;
        SetPaneTabOpen(index, true);
        DetailsTab = index;
        DetailsOpen = true;
        // 每次切到源代码管理都重扫一次：git 状态随时被终端 / 外部工具改动。
        if (index == SourceControlTabIndex) _host.RequestSourceControlRefresh();
        if (index == 2)
        {
            _host.TerminalOpen = true;
            var target = created ?? CurrentTerminal();
            if (target is not null) _host.EnsureTerminalStarted(target);
        }
    }

    private TerminalTabRow? CurrentTerminal() =>
        _host.TerminalTabs.FirstOrDefault(t => string.Equals(t.Id, _host.ActiveTerminalId, StringComparison.Ordinal))
        ?? _host.TerminalTabs.FirstOrDefault();

    /// <summary>点页签条：key 是单例 kind 的编号，或终端页签的实例 id。</summary>
    [RelayCommand]
    private void SelectDetailsTab(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        _host.ShowConversationPanel();
        DetailsPickerOpen = false;
        // 单例 kind 的编号到源代码管理为止（5）；终端实例 id 是字符串，落到下面的终端分支。
        if (int.TryParse(key, out var kind) && kind is >= 0 and <= VpnTabIndex)
        {
            ShowPaneTab(kind);
            return;
        }
        var row = _host.TerminalTabs.FirstOrDefault(t => string.Equals(t.Id, key, StringComparison.Ordinal));
        if (row is null) return;
        _host.ActiveTerminalId = row.Id;
        _host.NotifyActiveTerminalChanged();
        // 已经停在终端 kind 时 DetailsTab 不会变，高亮由这里手动刷新。
        DetailsTab = 2;
        DetailsOpen = true;
        _host.TerminalOpen = true;
        _host.EnsureTerminalStarted(row);
        RefreshDetailsTabs();
    }

    /// <summary>页签条上的关闭键：单例 kind 收起该页签，终端页签结束该 PTY。</summary>
    [RelayCommand]
    private void CloseDetailsTab(string? key) => CloseDetailsTabCore(key, force: false);

    /// <summary>批量关闭不再逐条确认：用户已经在菜单里选了「关闭其他 / 全部」。</summary>
    private void CloseDetailsTabCore(string? key, bool force)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (int.TryParse(key, out var kind) && kind is >= 0 and <= VpnTabIndex)
        {
            if (kind == 2)
            {
                _host.CloseAllTerminalTabs();
                FocusNextOpenTab(2);
                RefreshDetailsTabs();
                return;
            }
            ClosePaneTabAt(kind);
            return;
        }
        if (force)
        {
            var row = _host.TerminalTabs.FirstOrDefault(t => string.Equals(t.Id, key, StringComparison.Ordinal));
            if (row is not null) _host.ForceCloseTerminalTab(row);
            return;
        }
        _host.CloseTerminalTab(key);
    }

    /// <summary>右键「关闭其他页签」：保留当前页签，其余按单例 kind / 终端实例逐个关闭。</summary>
    [RelayCommand]
    private void CloseOtherDetailsTabs(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        foreach (var row in DetailsTabs.ToList())
        {
            if (string.Equals(row.Key, key, StringComparison.Ordinal)) continue;
            CloseDetailsTabCore(row.Key, force: true);
        }
        SelectDetailsTab(key);
    }

    /// <summary>右键「全部关闭」：页签全收起（终端实例结束 PTY），右栏留在空态入口。</summary>
    [RelayCommand]
    private void CloseAllDetailsTabs()
    {
        foreach (var row in DetailsTabs.ToList()) CloseDetailsTabCore(row.Key, force: true);
    }

    public void ClosePaneTabAt(int kind)
    {
        if (kind is < 0 or > VpnTabIndex) return;
        SetPaneTabOpen(kind, false);
        FocusNextOpenTab(kind);
        RefreshDetailsTabs();
    }

    /// <summary>
    /// 收掉某类页签后，把焦点交给剩下的第一个。一个都不剩时右栏保持打开：空态给入口组，
    /// 而不是把整列收掉、让用户再去找右栏开关。
    /// </summary>
    public void FocusNextOpenTab(int closingKind)
    {
        if (DetailsTab != closingKind) return;
        // 编号空间到源代码管理为止：收掉一个页签后要能落到它上面。
        var next = Enumerable.Range(0, VpnTabIndex + 1).FirstOrDefault(IsPaneTabOpen, -1);
        if (next >= 0) DetailsTab = next;
    }

    partial void OnDetailsPickerOpenChanged(bool value)
    {
        RefreshDetailsTabs();
        _host.NotifyMainPanels();
    }

    partial void OnDetailsOpenChanged(bool value)
    {
        if (!value)
        {
            DetailsMaximized = false;
            // 右栏收起后下次打开回到上次的页签，不停在入口页。
            DetailsPickerOpen = false;
        }
        _host.NotifyMainPanels();
        // 重新打开右栏即可能重新露出「轨迹」页签：补一次隐藏期间记账的重建。
        _host.FlushTrajectoryIfDirty();
    }

    partial void OnDetailsTabChanged(int value)
    {
        // 切到某页签即把它放回页签条：× / 快捷键收起的页签，用页头按钮还能叫回来。
        // 按布局恢复时跳过（ApplyPaneLayoutState）：显式空页签列表要留在空态。
        if (!_suppressTabAutoOpen && value is >= 0 and <= VpnTabIndex)
        {
            // 布局恢复可能直接停在终端页签：没有终端页签时补一条（PTY 在页签可见时才启动）。
            if (value == 2 && !HasTerminalTab) _host.CreateTerminalTab();
            if (value == AgentRunsTabIndex) AgentRunsTabOpen = true;
            if (value == SourceControlTabIndex) _host.RequestSourceControlRefresh();
            SetPaneTabOpen(value, true);
            DetailsPickerOpen = false;
        }
        RefreshDetailsTabs();
        _host.NotifyMainPanels();
        _host.FlushTrajectoryIfDirty();
    }

    partial void OnWorkbenchTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnFilesTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnInspectorTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnSourceControlTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnAgentRunsTabOpenChanged(bool value) => RefreshDetailsTabs();

    partial void OnVpnTabOpenChanged(bool value) => RefreshDetailsTabs();

    /// <summary>刷新页签条：就地合并集合、更新标题与高亮，并通知所有由它派生的可见性。</summary>
    public void RefreshDetailsTabs()
    {
        // D4：冻结期间只记脏；解冻时由 IsFrozen setter 补一次。
        if (_frozen)
        {
            _refreshDeferred = true;
            return;
        }
        _refreshDeferred = false;
        DetailsTabRefreshes++;
        var desired = new List<DetailsTabRow>();
        if (WorkbenchTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.Workbench, "Workbench", "IconLayers"));
        if (FilesTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.Files, "Files", "IconFolderTree"));
        if (SourceControlTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.SourceControl, "Source Control", "IconGitBranch"));
        foreach (var t in _host.TerminalTabs)
        {
            // D1：拆到副组的终端不再出现在主组条上（PTY 与视图实例不动，只是归属变了）。
            if (_secondaryRefs.Any(r => r.Kind == 2 && string.Equals(r.TerminalId, t.Id, StringComparison.Ordinal)))
                continue;
            desired.Add(new DetailsTabRow
            {
                Kind = DetailsTabKind.Terminal,
                TerminalId = t.Id,
                Terminal = t.Terminal,
                Title = t.Title,
                IconKey = string.IsNullOrEmpty(t.IconKey) ? "IconTerminal" : t.IconKey,
                Accent = ParseAccent(t.Color),
            });
        }
        if (InspectorTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.Inspector, "Inspector", "IconActivity"));
        if (AgentRunsTabOpen)
        {
            desired.Add(new DetailsTabRow
            {
                Kind = AgentRunsTabKind,
                Title = "Agent Runs",
                IconKey = "IconZap",
                IsBusy = _host.AgentRunningCount > 0,
            });
        }
        if (VpnTabOpen) desired.Add(MakeDetailsTab(DetailsTabKind.Vpn, "VPN", "IconGlobe"));

        foreach (var row in desired) row.IsActive = IsDetailsTabActive(row);

        // 页签条整表替换（单次 Reset），不逐条 Remove / Insert / Move：多次集合变更会在
        // ItemsControl 容器生成器处理通知期间再次改动集合（右栏宽度归零再展开时实测
        // 撞出过 Collection was modified）。键序不变（只是切高亮）时保留原实例就地更新，
        // 免得每次点页签都重建页签按钮。
        var sameKeys = desired.Count == DetailsTabs.Count;
        for (var i = 0; sameKeys && i < desired.Count; i++)
            sameKeys = string.Equals(desired[i].Key, DetailsTabs[i].Key, StringComparison.Ordinal);
        if (sameKeys)
        {
            for (var i = 0; i < desired.Count; i++)
            {
                DetailsTabs[i].Title = desired[i].Title;
                DetailsTabs[i].IconKey = desired[i].IconKey;
                DetailsTabs[i].Accent = desired[i].Accent;
                DetailsTabs[i].IsActive = desired[i].IsActive;
                // 「Agent 运行」的运行中圆点跟着整表刷新一起走：漏掉它时后台会话在跑、
                // 切回来页签仍是静止态，看不出还有任务在推进。
                if (DetailsTabs[i].IsBusy != desired[i].IsBusy)
                    DetailsTabs[i].IsBusy = desired[i].IsBusy;
            }
        }
        else
        {
            DetailsTabs = new ObservableCollection<DetailsTabRow>(desired);
        }

        NormalizeDetailsSelection(desired);
        RefreshSecondaryTabs();
        OnPropertyChanged(nameof(HasAnyDetailsTab));
        OnPropertyChanged(nameof(ShowDetailsEmpty));
        _host.NotifyTerminalListsChanged();
        _host.NotifyMainPanels();
    }

    /// <summary>
    /// D1：副组页签条按登记表重建。终端按 id 从全局集合取，不新建实例；
    /// 拆组 / 并组只改登记表，PTY 与终端视图保持原样。
    /// </summary>
    private void RefreshSecondaryTabs()
    {
        var desired = new List<DetailsTabRow>(_secondaryRefs.Count);
        foreach (var tabRef in _secondaryRefs)
        {
            if (tabRef.Kind == 2)
            {
                var terminal = _host.TerminalTabs.FirstOrDefault(
                    t => string.Equals(t.Id, tabRef.TerminalId, StringComparison.Ordinal));
                if (terminal is null) continue;
                desired.Add(new DetailsTabRow
                {
                    Kind = DetailsTabKind.Terminal,
                    TerminalId = terminal.Id,
                    Terminal = terminal.Terminal,
                    Title = terminal.Title,
                    IconKey = string.IsNullOrEmpty(terminal.IconKey) ? "IconTerminal" : terminal.IconKey,
                    Accent = ParseAccent(terminal.Color),
                });
                continue;
            }
            var (title, icon) = tabRef.Kind switch
            {
                0 => ("Workbench", "IconLayers"),
                1 => ("Files", "IconFolderTree"),
                3 => ("Inspector", "IconActivity"),
                AgentRunsTabIndex => ("Agent Runs", "IconZap"),
                SourceControlTabIndex => ("Source Control", "IconGitBranch"),
                VpnTabIndex => ("VPN", "IconGlobe"),
                _ => ("", ""),
            };
            if (icon.Length == 0) continue;
            desired.Add(MakeDetailsTab((DetailsTabKind)tabRef.Kind, title, icon));
        }

        for (var i = 0; i < desired.Count; i++) desired[i].IsActive = (int)desired[i].Kind == SecondaryActiveKind;

        var sameKeys = desired.Count == SecondaryTabs.Count;
        for (var i = 0; sameKeys && i < desired.Count; i++)
            sameKeys = string.Equals(desired[i].Key, SecondaryTabs[i].Key, StringComparison.Ordinal);
        if (sameKeys)
        {
            for (var i = 0; i < desired.Count; i++)
            {
                SecondaryTabs[i].Title = desired[i].Title;
                SecondaryTabs[i].IconKey = desired[i].IconKey;
                SecondaryTabs[i].Accent = desired[i].Accent;
                SecondaryTabs[i].IsActive = desired[i].IsActive;
            }
        }
        else
        {
            SecondaryTabs.Clear();
            foreach (var row in desired) SecondaryTabs.Add(row);
        }

        // 活动项不在副组里时落到第一项；副组空了就收起分屏（登记表尚未清空时保留）。
        if (desired.Count == 0 && _secondaryRefs.Count == 0)
        {
            GroupSplit = false;
            SecondaryActiveKind = -1;
        }
        else if (desired.Count > 0 && !desired.Any(r => (int)r.Kind == SecondaryActiveKind))
        {
            SecondaryActiveKind = (int)desired[0].Kind;
        }
        OnPropertyChanged(nameof(HasSecondaryTabs));
        OnPropertyChanged(nameof(ShowSecondaryFilesPanel));
        OnPropertyChanged(nameof(ShowSecondaryTerminalPanel));
        OnPropertyChanged(nameof(ShowSecondaryAgentRunsPanel));
        OnPropertyChanged(nameof(ShowSecondarySourceControlPanel));
    }

    /// <summary>D1：把主组的某页签拆到副组（副组为空时顺带建立分屏）。key 同页签条。</summary>
    [RelayCommand]
    private void SplitDetailsTab(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        PaneTabRef? refToMove = null;
        if (int.TryParse(key, out var kind) && kind is >= 0 and <= VpnTabIndex)
        {
            if (kind is 0 or 3) return; // 工作台 / 检查器固定在主组（整屏页面级内容）。
            if (_secondaryRefs.Any(r => r.Kind == kind)) return;
            refToMove = new PaneTabRef { Kind = kind };
        }
        else
        {
            var terminal = _host.TerminalTabs.FirstOrDefault(t => string.Equals(t.Id, key, StringComparison.Ordinal));
            if (terminal is null || _secondaryRefs.Any(r => r.Kind == 2 && string.Equals(r.TerminalId, terminal.Id, StringComparison.Ordinal)))
                return;
            refToMove = new PaneTabRef { Kind = 2, TerminalId = terminal.Id };
        }
        if (refToMove is null) return;

        if (refToMove.Kind is 1 or 4 or SourceControlTabIndex) SetPaneTabOpen(refToMove.Kind, false);
        _secondaryRefs.Add(refToMove);
        GroupSplit = true;
        if (SecondaryActiveKind < 0) SecondaryActiveKind = refToMove.Kind;
        RefreshDetailsTabs();
        _host.NotifyMainPanels();
    }

    /// <summary>D1：把副组页签并回主组并收起分屏。</summary>
    [RelayCommand]
    private void MergeDetailsGroups()
    {
        foreach (var refToMove in _secondaryRefs.ToList())
        {
            // 终端无需「加回」：主组默认列出全部未拆出的终端，登记表清掉即恢复。
            if (refToMove.Kind is 1 or 4 or SourceControlTabIndex) SetPaneTabOpen(refToMove.Kind, true);
        }
        _secondaryRefs.Clear();
        SecondaryTabs.Clear();
        SecondaryActiveKind = -1;
        GroupSplit = false;
        RefreshDetailsTabs();
        _host.NotifyMainPanels();
    }

    /// <summary>D1: drag a secondary terminal tab back to the primary group.</summary>
    public void MergeSecondaryTab(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        var refToDrop = _secondaryRefs.FirstOrDefault(
            r => r.Kind == 2 && string.Equals(r.TerminalId, key, StringComparison.Ordinal));
        if (refToDrop is null) return;
        _secondaryRefs.Remove(refToDrop);
        if (_secondaryRefs.Count == 0)
        {
            GroupSplit = false;
            SecondaryActiveKind = -1;
        }
        else if (SecondaryActiveKind == 2 && SecondaryTabs.All(t => !string.Equals(t.Key, key, StringComparison.Ordinal)))
        {
            SecondaryActiveKind = (int)_secondaryRefs[0].Kind;
        }
        RefreshDetailsTabs();
        _host.NotifyMainPanels();
    }

    /// <summary>D1: is this terminal currently owned by the secondary group?</summary>
    public bool IsSecondaryTerminal(string? id) =>
        !string.IsNullOrEmpty(id) && _secondaryRefs.Any(
            r => r.Kind == 2 && string.Equals(r.TerminalId, id, StringComparison.Ordinal));

    /// <summary>D1：点副组页签条。</summary>
    [RelayCommand]
    private void SelectSecondaryTab(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (int.TryParse(key, out var kind) && _secondaryRefs.Any(r => r.Kind == kind))
            SecondaryActiveKind = kind;
        RefreshSecondaryTabs();
        _host.NotifyMainPanels();
    }

    /// <summary>D1：关副组页签（终端结束 PTY，其余 kind 移出登记表）。</summary>
    [RelayCommand]
    private void CloseSecondaryTab(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (int.TryParse(key, out var kind))
        {
            _secondaryRefs.RemoveAll(r => r.Kind == kind);
        }
        else
        {
            var refToDrop = _secondaryRefs.FirstOrDefault(
                r => r.Kind == 2 && string.Equals(r.TerminalId, key, StringComparison.Ordinal));
            if (refToDrop is null) return;
            _secondaryRefs.Remove(refToDrop);
            _host.CloseTerminalTab(key);
        }
        if (_secondaryRefs.Count == 0) GroupSplit = false;
        RefreshDetailsTabs();
        _host.NotifyMainPanels();
    }

    /// <summary>D1：组间拖动条写入比例（0.2–0.8，与持久化同口径）。</summary>
    public void SetGroupRatio(double ratio)
    {
        if (!double.IsFinite(ratio)) return;
        GroupRatio = Math.Clamp(ratio, 0.2, 0.8);
    }

    /// <summary>D1：当前右栏 pane 树（主组 leaf 或主 / 副 split）。</summary>
    public PaneNode BuildPaneTree()
    {
        var primaryTabs = new List<PaneTabRef>();
        if (WorkbenchTabOpen) primaryTabs.Add(new PaneTabRef { Kind = 0 });
        if (FilesTabOpen) primaryTabs.Add(new PaneTabRef { Kind = 1 });
        if (SourceControlTabOpen) primaryTabs.Add(new PaneTabRef { Kind = SourceControlTabIndex });
        foreach (var t in _host.TerminalTabs)
        {
            if (_secondaryRefs.Any(r => r.Kind == 2 && string.Equals(r.TerminalId, t.Id, StringComparison.Ordinal)))
                continue;
            primaryTabs.Add(new PaneTabRef { Kind = 2, TerminalId = t.Id });
        }
        if (InspectorTabOpen) primaryTabs.Add(new PaneTabRef { Kind = 3 });
        if (AgentRunsTabOpen) primaryTabs.Add(new PaneTabRef { Kind = AgentRunsTabIndex });
        if (VpnTabOpen) primaryTabs.Add(new PaneTabRef { Kind = VpnTabIndex });

        var primary = PaneNode.Leaf(primaryTabs, Math.Max(0, DetailsTab));
        if (!GroupSplit || _secondaryRefs.Count == 0) return primary;
        var secondary = PaneNode.Leaf(_secondaryRefs.Select(r => r.Clone()), Math.Max(0, SecondaryActiveKind));
        return new PaneNode
        {
            Kind = PaneNodeKind.Split,
            First = primary,
            Second = secondary,
            Ratio = GroupRatio,
        };
    }

    /// <summary>D1：按 pane 树恢复。多级 split 平铺成主 / 副两组（UI 是两级分屏）。</summary>
    public void RestorePaneTree(PaneNode? tree)
    {
        _secondaryRefs.Clear();
        SecondaryTabs.Clear();
        GroupSplit = false;
        SecondaryActiveKind = -1;
        if (tree is null) return;
        if (tree.IsLeaf) return;
        var left = tree.First?.Leaves().SelectMany(l => l.Tabs ?? []).ToList() ?? [];
        var right = tree.Second?.Leaves().SelectMany(l => l.Tabs ?? []).ToList() ?? [];
        _secondaryRefs.AddRange(right);
        if (_secondaryRefs.Count == 0) return;
        GroupSplit = true;
        GroupRatio = tree.Ratio;
        var activeIndex = tree.Second?.Leaves().FirstOrDefault()?.ActiveIndex ?? 0;
        SecondaryActiveKind = _secondaryRefs[Math.Clamp(activeIndex, 0, _secondaryRefs.Count - 1)].Kind;
        // 左侧页签种回主组开合位：主组集合由 flags 决定，这里按左 leaf 恢复。
        var kinds = left.Select(t => t.Kind).ToHashSet();
        WorkbenchTabOpen = kinds.Contains(0);
        FilesTabOpen = kinds.Contains(1);
        InspectorTabOpen = kinds.Contains(3);
        SourceControlTabOpen = kinds.Contains(SourceControlTabIndex);
        AgentRunsTabOpen = kinds.Contains(AgentRunsTabIndex);
        VpnTabOpen = kinds.Contains(VpnTabIndex);
        RefreshSecondaryTabs();
    }

    private void NormalizeDetailsSelection(List<DetailsTabRow> desired)
    {
        if (desired.Count == 0) return;
        bool Has(int kind) => desired.Any(r => (int)r.Kind == kind);
        if (DetailsTab == 2 && HasTerminalTab && Has(2)) return;
        if (DetailsTab is not 2 and >= 0 and <= VpnTabIndex && Has(DetailsTab)) return;

        var fallback = desired[0];
        var targetKind = (int)fallback.Kind;
        if (targetKind == 2 && fallback.TerminalId is { Length: > 0 } id)
        {
            _host.ActiveTerminalId = id;
            _host.NotifyActiveTerminalChanged();
        }
        DetailsTab = targetKind;
    }

    private bool IsDetailsTabActive(DetailsTabRow row)
    {
        if (DetailsPickerOpen) return false;
        if (row.Kind == AgentRunsTabKind) return DetailsTab == AgentRunsTabIndex;
        return row.Kind switch
        {
            DetailsTabKind.Workbench => DetailsTab == 0,
            DetailsTabKind.Files => DetailsTab == 1,
            DetailsTabKind.Inspector => DetailsTab == 3,
            DetailsTabKind.SourceControl => DetailsTab == SourceControlTabIndex,
            DetailsTabKind.Vpn => DetailsTab == VpnTabIndex,
            _ => DetailsTab == 2 && string.Equals(row.TerminalId, _host.ActiveTerminalId, StringComparison.Ordinal),
        };
    }

    private static DetailsTabRow MakeDetailsTab(DetailsTabKind kind, string title, string iconKey) => new()
    {
        Kind = kind,
        Title = title,
        IconKey = iconKey,
    };

    /// <summary>页签条整表刷新次数（探针用：拖动中缝的手势里不该出现整表替换）。</summary>
    internal static long DetailsTabRefreshes;

    /// <summary>把当前右栏标量写回工作区状态。</summary>
    public void SaveTo(WorkspaceState s)
    {
        s.DetailsOpen = DetailsOpen;
        s.DetailsMaximized = DetailsMaximized;
        s.DetailsTab = DetailsTab;
        s.WorkbenchTabOpen = WorkbenchTabOpen;
        s.FilesTabOpen = FilesTabOpen;
        s.InspectorTabOpen = InspectorTabOpen;
        s.SourceControlTabOpen = SourceControlTabOpen;
        s.AgentRunsTabOpen = AgentRunsTabOpen;
        s.VpnTabOpen = VpnTabOpen;
        s.PaneTree = BuildPaneTree();
    }

    /// <summary>切工作区：直写后备字段并补一次通知（抑制「设页签即打开」的副作用）。</summary>
#pragma warning disable MVVMTK0034 // 恢复状态必须直写后备字段：走属性 setter 会触发对 agent 的写操作
    public void RestoreFrom(WorkspaceState s)
    {
        _detailsOpen = s.DetailsOpen;
        _detailsMaximized = s.DetailsMaximized;
        _workbenchTabOpen = s.WorkbenchTabOpen;
        _filesTabOpen = s.FilesTabOpen;
        _inspectorTabOpen = s.InspectorTabOpen;
        _sourceControlTabOpen = s.SourceControlTabOpen;
        _agentRunsTabOpen = s.AgentRunsTabOpen;
        _vpnTabOpen = s.VpnTabOpen;
        // 页签恢复不能触发「设页签即放回条上」的副作用：条上的集合由布局清单决定。
        _suppressTabAutoOpen = true;
        try { _detailsTab = s.DetailsTab; }
        finally { _suppressTabAutoOpen = false; }
        OnPropertyChanged(nameof(DetailsOpen));
        OnPropertyChanged(nameof(DetailsMaximized));
        OnPropertyChanged(nameof(DetailsTab));
        OnPropertyChanged(nameof(DetailsPickerOpen));
        OnPropertyChanged(nameof(WorkbenchTabOpen));
        OnPropertyChanged(nameof(FilesTabOpen));
        OnPropertyChanged(nameof(InspectorTabOpen));
        OnPropertyChanged(nameof(SourceControlTabOpen));
        OnPropertyChanged(nameof(AgentRunsTabOpen));
        OnPropertyChanged(nameof(VpnTabOpen));
        RestorePaneTree(s.PaneTree);
    }
#pragma warning restore MVVMTK0034

    private static UiBrush? ParseAccent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            return UiPaint.Solid(UiColor.Parse(value));
        }
        catch
        {
            return null;
        }
    }
}
