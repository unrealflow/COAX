using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 左栏工作区树对外部的依赖（plan §2.3 SidebarViewModel）：宿主、目录选择与「切过去」都经这里，
/// 子 VM 不直接持有窗口 VM。
/// </summary>
public interface ISidebarHost
{
    string Cwd { get; }

    /// <summary>已驻留工作区的目录（未在「最近工作区」里的也要出现在树里）。</summary>
    IReadOnlyCollection<string> ResidentWorkspaces { get; }

    /// <summary>该工作区当前的 agent（会话标签）；未驻留返回 null。</summary>
    IReadOnlyList<SessionTabRow>? ResidentAgents(string path);

    void RequestOpenWorkspace(string path);

    void RequestLaunchAgent(string path);

    /// <summary>导航类动作前回到 Conversation 主面板（面板路由文档 §5.5）。</summary>
    void ShowConversationPanel();

    Task<string?> PickWorkspaceAsync();

    void ReportProblem(string message);

    /// <summary>改名成功：窗口的标题 / 工作区名等派生文本要重算。</summary>
    void OnWorkspaceRenamed();

    /// <summary>主从工作区开关切换后的提示与刷新（持久化由 Sidebar 写入 .vscode/.wci/master-worker.json）。</summary>
    void OnMasterWorkerChanged(string path, bool enabled);

    string DefaultWorkspace { get; }
}

/// <summary>
/// 左栏「工作区 → agent」树（plan §2.3）：行集合、当前标记、agent 列表与重命名卡片。
/// 会话历史浮层仍由窗口 VM 承载，下一步迁入。
/// </summary>
public sealed partial class SidebarViewModel : ObservableObject
{
    private readonly ISidebarHost _host;
    private readonly IAttentionService _attention;

    public SidebarViewModel(ISidebarHost host, IAttentionService? attention = null)
    {
        _host = host;
        _attention = attention ?? AttentionService.Shared;
        _attention.Changed += RefreshAttention;
        RefreshAttention();
    }

    /// <summary>F3: the sidebar and the taskbar flash read the same inbox.</summary>
    public ObservableCollection<AttentionEntry> AttentionEntries { get; } = [];

    public int AttentionCount => AttentionEntries.Count;

    public bool HasAttention => AttentionCount > 0;

    public string AttentionCountText => AttentionCount > 99 ? "99+" : AttentionCount.ToString();

    public string AttentionSummary => AttentionCount == 0
        ? "No pending attention events"
        : string.Join("\n", AttentionEntries.Take(8).Select(e =>
            $"{Path.GetFileName(e.Workspace.TrimEnd('\\', '/'))} · {e.Source} · {LabelOf(e.Kind)}"));

    public void RefreshAttention()
    {
        AttentionEntries.Clear();
        foreach (var entry in _attention.Entries.Where(e => string.Equals(e.Workspace, _host.Cwd, StringComparison.OrdinalIgnoreCase)))
            AttentionEntries.Add(entry);
        OnPropertyChanged(nameof(AttentionCount));
        OnPropertyChanged(nameof(HasAttention));
        OnPropertyChanged(nameof(AttentionCountText));
        OnPropertyChanged(nameof(AttentionSummary));
    }

    /// <summary>Click the badge: mark this workspace's entries read.</summary>
    [RelayCommand]
    private void DismissAttention()
    {
        foreach (var entry in _attention.Entries
                     .Where(e => string.Equals(e.Workspace, _host.Cwd, StringComparison.OrdinalIgnoreCase))
                     .ToList())
            _attention.Dismiss(entry.Workspace, entry.Source);
        RefreshAttention();
    }

    private static string LabelOf(AttentionKind kind) => kind switch
    {
        AttentionKind.Done => "Done",
        AttentionKind.Error => "Failed",
        AttentionKind.Permission => "Waiting for approval",
        _ => "worker",
    };

    public ObservableCollection<WorkspaceRow> Workspaces { get; } = [];

    /// <summary>宿主侧目录选择器（左栏「添加工作区」用）。</summary>
    public Func<Task<string?>>? WorkspacePicker { get; set; }

    /// <summary>正在重命名的工作区（左栏内联卡片）；null 表示卡片关闭。</summary>
    [ObservableProperty]
    private WorkspaceRow? _renamingWorkspace;

    [ObservableProperty]
    private string _renameWorkspaceName = "";

    public bool HasRenamingWorkspace => RenamingWorkspace is not null;

    partial void OnRenamingWorkspaceChanged(WorkspaceRow? value) =>
        OnPropertyChanged(nameof(HasRenamingWorkspace));

    /// <summary>树里是否有任何工作区起了 agent（空态提示用）。</summary>
    public bool HasAnyAgents => Workspaces.Any(w => w.HasAgents);

    private string _filterQuery = "";

    /// <summary>X-07：左栏工作区与会话树的当前过滤串（空串 = 不过滤）。</summary>
    public string FilterQuery => _filterQuery;

    /// <summary>X-07：有过滤串且所有工作区都被滤掉（显示空结果提示）。</summary>
    public bool FilterEmpty => _filterQuery.Length > 0 && Workspaces.All(w => !w.IsFilterVisible);

    /// <summary>X-07：应用左栏过滤串（大小写不敏感子串；工作区行与旗下会话行各自置可见位）。</summary>
    public void ApplyFilter(string? query)
    {
        _filterQuery = query?.Trim() ?? "";
        foreach (var row in Workspaces) row.ApplyFilter(_filterQuery);
        OnPropertyChanged(nameof(FilterQuery));
        OnPropertyChanged(nameof(FilterEmpty));
    }

    [RelayCommand]
    private void OpenWorkspace(WorkspaceRow? row)
    {
        if (row is null) return;
        // 目录被删 / 盘符不在：给可见反馈，不再静默返回。
        if (row.IsMissing)
        {
            _host.ReportProblem($"Workspace directory not found: {row.Path}");
            return;
        }
        // 点当前工作区：不重开工作区，只把主面板收回 Conversation（顶层页打开时这是退出入口）。
        if (row.IsCurrent)
        {
            _host.ShowConversationPanel();
            return;
        }
        StartTrace.Mark($"workspace.open {row.Path}");
        WorkspaceLauncher.Remember(row.Path);
        _host.RequestOpenWorkspace(row.Path);
    }

    /// <summary>Ctrl+Shift+] / Ctrl+Shift+[：按最近使用顺序在未缺失的工作区之间循环。</summary>
    [RelayCommand]
    private void NextWorkspace() => CycleWorkspace(1);

    [RelayCommand]
    private void PreviousWorkspace() => CycleWorkspace(-1);

    private void CycleWorkspace(int delta)
    {
        var rows = Workspaces.Where(w => !w.IsMissing).ToList();
        if (rows.Count < 2) return;
        var index = rows.FindIndex(w => w.IsCurrent);
        if (index < 0) index = 0;
        OpenWorkspace(rows[(index + delta + rows.Count) % rows.Count]);
    }

    [RelayCommand]
    private async Task AddWorkspaceAsync()
    {
        var path = await _host.PickWorkspaceAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path)) return;
        WorkspaceLauncher.Remember(path);
        _host.RequestOpenWorkspace(path);
    }

    [RelayCommand]
    private void RenameWorkspace(WorkspaceRow? row)
    {
        if (row is null) return;
        RenameWorkspaceName = row.DisplayName;
        RenamingWorkspace = row;
    }

    [RelayCommand]
    private void CancelRenameWorkspace()
    {
        RenamingWorkspace = null;
        RenameWorkspaceName = "";
    }

    [RelayCommand]
    private void ConfirmRenameWorkspace()
    {
        if (RenamingWorkspace is not { } row) return;
        WorkspaceLauncher.Rename(row.Path, RenameWorkspaceName);
        RenamingWorkspace = null;
        RenameWorkspaceName = "";
        LoadWorkspaces();
        _host.OnWorkspaceRenamed();
    }

    /// <summary>只删注册项、不动磁盘目录；移除当前工作区时先切到邻居。</summary>
    [RelayCommand]
    private void RemoveWorkspace(WorkspaceRow? row)
    {
        if (row is null) return;
        var fallback = Workspaces.FirstOrDefault(w => !w.IsMissing && w.Path != row.Path);
        WorkspaceLauncher.Forget(row.Path);
        if (row.IsCurrent) _host.RequestOpenWorkspace(fallback?.Path ?? _host.DefaultWorkspace);
        LoadWorkspaces();
    }

    [RelayCommand]
    private void RefreshWorkspaces() => LoadWorkspaces();

    /// <summary>
    /// 宿主切回某个驻留工作区时调用：只刷新「当前工作区」标记与各行的 agent 列表。
    /// 切换是热路径，这里不回读 <c>coax-workspaces.json</c>；集合真变了（外部改文件、
    /// 新驻留工作区不在表里）才退回完整刷新。
    /// </summary>
    public void SyncWorkspaceSelection()
    {
        var current = WorkspaceLauncher.Normalize(_host.Cwd);
        foreach (var path in _host.ResidentWorkspaces)
        {
            if (!Workspaces.Any(row => string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                LoadWorkspaces();
                return;
            }
        }
        foreach (var row in Workspaces)
        {
            row.IsCurrent = current is not null &&
                            string.Equals(row.Path, current, StringComparison.OrdinalIgnoreCase);
            if (_host.ResidentAgents(row.Path) is { } agents) row.SetAgents(agents);
        }
        OnPropertyChanged(nameof(HasAnyAgents));
        ApplyFilter(_filterQuery);
    }

    public void LoadWorkspaces()
    {
        var current = WorkspaceLauncher.Normalize(_host.Cwd);
        var paths = new List<string>();
        if (current is not null) paths.Add(current);
        paths.AddRange(WorkspaceLauncher.List().Select(entry => entry.Path));
        // 已驻留但不在「最近工作区」里的目录也要出现，否则切过去以后列表会丢掉它。
        paths.AddRange(_host.ResidentWorkspaces);

        // 行序只按显示名字母序（同名回退到路径）：打开 / 切换工作区、点击会话都不挪动任何一行。
        var present = paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(WorkspaceLauncher.DisplayName, WorkspaceLauncher.NameComparer)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 就地合并（不清空集合）：agent 每次增删 / 状态变化都会走到这里，整棵树重建会丢
        // 左栏的滚动位置，也会让双击的第二次按下落到新控件上。这里只更新现有行的标记、
        // agent 列表与行位次，行对象本身留在原处。
        for (var i = Workspaces.Count - 1; i >= 0; i--)
        {
            if (!present.Contains(Workspaces[i].Path, StringComparer.OrdinalIgnoreCase))
                Workspaces.RemoveAt(i);
        }
        for (var i = 0; i < present.Count; i++)
        {
            var path = present[i];
            var row = Workspaces.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                row = new WorkspaceRow(path, WorkspaceLauncher.DisplayName(path), false);
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName is nameof(WorkspaceRow.IsFilterVisible)) OnPropertyChanged(nameof(FilterEmpty));
                };
                Workspaces.Insert(Math.Min(i, Workspaces.Count), row);
            }
            var at = Workspaces.IndexOf(row);
            if (at != i) Workspaces.Move(at, i);
            row.DisplayName = WorkspaceLauncher.DisplayName(path);
            row.IsMissing = !Directory.Exists(path);
            row.IsCurrent = string.Equals(path, current, StringComparison.OrdinalIgnoreCase);
            row.IsMasterWorker = Coax.Desktop.Services.MasterWorker.MasterWorkerStore.IsEnabled(path);
            // 驻留工作区把它的会话标签原样搬过来；未驻留（还没切过去）的工作区是空行，
            // 双击才起 agent。
            row.SetAgents(_host.ResidentAgents(path) ?? (IReadOnlyList<SessionTabRow>)Array.Empty<SessionTabRow>());
        }
        OnPropertyChanged(nameof(HasAnyAgents));
        ApplyFilter(_filterQuery);
    }

    /// <summary>右键：把普通工作区转为「主从工作区」/ 退出主从模式（状态落 .vscode/.wci/master-worker.json）。</summary>
    [RelayCommand]
    private void ToggleMasterWorker(WorkspaceRow? row)
    {
        if (row is null) return;
        if (row.IsMissing)
        {
            _host.ReportProblem($"Workspace directory not found: {row.Path}");
            return;
        }
        var enabled = !Coax.Desktop.Services.MasterWorker.MasterWorkerStore.IsEnabled(row.Path);
        Coax.Desktop.Services.MasterWorker.MasterWorkerStore.SetEnabled(row.Path, enabled);
        LoadWorkspaces();
        _host.OnMasterWorkerChanged(row.Path, enabled);
    }

    /// <summary>双击工作区行：在该工作区起一个新 agent。</summary>
    [RelayCommand]
    private void LaunchAgent(WorkspaceRow? row)
    {
        if (row is null) return;
        if (row.IsMissing)
        {
            _host.ReportProblem($"Workspace directory not found: {row.Path}");
            return;
        }
        WorkspaceLauncher.Remember(row.Path);
        StartTrace.Mark($"agent.launch {row.Path}");
        _host.RequestLaunchAgent(row.Path);
    }
}
