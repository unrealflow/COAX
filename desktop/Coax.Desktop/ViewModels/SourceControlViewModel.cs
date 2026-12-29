using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>提交行上的一个引用（HEAD / 远程分支 / 标签），渲染成小胶囊。</summary>
public sealed record CommitRef(string Name, bool IsHead, bool IsTag);

/// <summary>
/// 提交图的一行：短哈希 + 标题 + 作者 + 引用列表。
/// 不再渲染 <c>git log --graph</c> 的 ASCII 轨道（那是终端观感），对齐 VS Code 的提交列表形态。
/// </summary>
public sealed partial class CommitGraphRow : ObservableObject
{
    public CommitGraphRow(int index, string hash, string shortHash, string subject, string author,
        IReadOnlyList<CommitRef> refs)
    {
        Index = index;
        Hash = hash;
        ShortHash = shortHash;
        Subject = subject;
        Author = author;
        Refs = refs;
    }

    public int Index { get; }

    public string Hash { get; }

    public string ShortHash { get; }

    public string Subject { get; }

    public string Author { get; }

    public IReadOnlyList<CommitRef> Refs { get; }

    public bool HasRefs => Refs.Count > 0;

    public string Tip => ShortHash + " " + Subject + " — " + Author;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// 右栏「源代码管理」页签：列出 git 工作树相对 HEAD 的变更，点一行在 Diff 面板打开该文件
/// （左侧文件列表切换成本页的变更集，不混进 agent 的 Keep/Undo 台账）。
/// 每个工作区一份（<see cref="WorkspaceState.SourceControl"/>），根目录随工作区走。
///
/// 刷新分两段：status 快照先出列表（一条 git 进程），每行的 diff 在点开时才生成；
/// 多个入口（页签切换 / 工作区切换 / 操作后刷新）并发刷新时合并成一次，避免重复跑 git。
/// </summary>
public partial class SourceControlViewModel : ObservableObject, IPaneFreezable
{
    private readonly string _workspaceRoot;
    /// <summary>活动仓库根：默认等于工作区根；在「存储库」区块点另一个仓库时切过去。</summary>
    private string _root;
    private readonly SemaphoreSlim _gitGate = new(1, 1);
    private readonly HashSet<ChangeEntry> _diffLoading = [];
    /// <summary>历史提交里正在生成单文件 diff 的行（同一行重复点只跑一次 git）。</summary>
    private readonly HashSet<ChangeEntry> _commitDiffLoading = [];

    /// <summary>D4：非活动工作区冻结——后台刷新只置脏，切回来补一次。</summary>
    private bool _frozen;
    private bool _refreshDeferred;

    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (!value && _refreshDeferred && _loaded)
            {
                _refreshDeferred = false;
                _ = RefreshAsync();
            }
        }
    }

    /// <summary>会话变更台账：Git 覆盖不到的观测条目（工作区外 / 非 Git / 被忽略）从这里补进列表。</summary>
    private ChangeTracker? _changes;

    /// <summary>本页至少完整刷新过一次；之前台账变化不触发扫描，避免空工作区反复跑 git。</summary>
    private bool _loaded;

    private int _generation;
    private bool _refreshing;
    private bool _refreshAgain;

    /// <summary>目录的显式开合（用户点过的）：未记录的目录按「折叠到首个分叉」的默认值。</summary>
    private readonly Dictionary<string, bool> _folderOpen = new(StringComparer.OrdinalIgnoreCase);

    private const string StagedGroupKey = "staged";
    private const string UnstagedGroupKey = "unstaged";
    private const string StagedGroupTitle = "Staged Changes";
    private const string UnstagedGroupTitle = "Changes";

    /// <summary>Group expand state; kept across refreshes and persisted with the layout.</summary>
    private bool _stagedGroupOpen = true;
    private bool _unstagedGroupOpen = true;

    private Func<string, string, Task>? _promptAccept;

    /// <summary>提示浮层的代次：后台枚举回来时比对，丢弃已被取消 / 被新提示替换的结果。</summary>
    private int _promptGen;

    public SourceControlViewModel(string root)
    {
        _root = root;
        _workspaceRoot = root;
    }

    /// <summary>本页当前显示的工作区根目录（探针与外部工具定位仓库用；不随活动仓库变化）。</summary>
    public string WorkspaceRoot => _workspaceRoot;

    /// <summary>活动仓库根目录：Changes / Graph / Git 操作都作用于它。</summary>
    public string Root => _root;

    /// <summary>
    /// 接入会话的变更台账：git 表达不了的观测条目（工作区外路径、非 Git 工作区）
    /// 也列在本页，作为只读行；Keep / Undo 仍由会话流下方的变更条负责。
    /// </summary>
    public void AttachChanges(ChangeTracker changes)
    {
        if (ReferenceEquals(_changes, changes)) return;
        if (_changes is not null) _changes.Entries.CollectionChanged -= OnChangesChanged;
        _changes = changes;
        // 台账在回合里持续增长：页签已经打开过时跟着刷新，别等用户手动点刷新。
        // 冻结工作区由 RefreshAsync 守卫置脏，不在这里分支。
        changes.Entries.CollectionChanged += OnChangesChanged;
        // 页签先打开、运行后才建：补一次，别等用户手动刷新。
        if (_loaded) _ = RefreshAsync();
    }

    private void OnChangesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_loaded) _ = RefreshAsync();
    }

    /// <summary>PF1: detach the change ledger and drop loaded rows; root-scoped git state rebuilds on next access.</summary>
    public void ReleaseResources()
    {
        if (_changes is not null)
        {
            _changes.Entries.CollectionChanged -= OnChangesChanged;
            _changes = null;
        }
        Changes.Clear();
        FlatItems.Clear();
        TreeRows.Clear();
        CommitGraphRows.Clear();
        _graphLoadedFor = null;
        SelectedCommit = null;
        _diffLoading.Clear();
        _commitDiffLoading.Clear();
        _loaded = false;
        _refreshDeferred = false;
        OnPropertyChanged(nameof(HasCommitGraph));
        OnPropertyChanged(nameof(ShowGraphRows));
        OnPropertyChanged(nameof(GraphEmptyText));
    }

    public BulkObservableCollection<ChangeEntry> Changes { get; } = [];

    /// <summary>List-view rows: SourceControlGroupRow headers followed by ChangeEntry rows.</summary>
    public BulkObservableCollection<object> FlatItems { get; } = [];

    /// <summary>树视图的扁平行序列（目录 + 文件，按层级缩进）。</summary>
    public BulkObservableCollection<SourceControlNode> TreeRows { get; } = [];

    [ObservableProperty]
    private bool _isTreeView = true;

    [ObservableProperty]
    private bool _loading;

    [ObservableProperty]
    private string _summary = "No changes";

    [ObservableProperty]
    private string _branch = "";

    [ObservableProperty]
    private string _error = "";

    [ObservableProperty]
    private string _commitMessage = "";

    /// <summary>排序口径：name / path / status（「查看与排序」子菜单）。</summary>
    [ObservableProperty]
    private string _sortMode = "name";

    /// <summary>git 命令输出（「显示 Git 输出」）。</summary>
    [ObservableProperty]
    private string _gitOutput = "";

    [ObservableProperty]
    private bool _gitOutputVisible;

    [ObservableProperty]
    private bool _gitBusy;

    public bool HasChanges => Changes.Count > 0;

    public bool HasBranch => Branch.Length > 0;

    public bool HasError => Error.Length > 0;

    /// <summary>列表 / 树区块始终占位（VS Code 的「Changes」组即使 0 条也显示标题与计数）。</summary>
    public bool ShowFlat => !IsTreeView;

    public bool ShowTree => IsTreeView;

    /// <summary>Changes 组展开且确实没有改动时，在组标题下给一行空态说明。</summary>
    public bool ShowChangesEmptyHint => Changes.Count == 0 && _unstagedGroupOpen;

    public string ChangesEmptyText => "No changes";

    public string ViewToggleTip => IsTreeView ? "View as List" : "View as Tree";

    /// <summary>「查看与排序」菜单里的形态项：当前是树就显示「以列表形式查看」。</summary>
    public string ViewAsListHeader => IsTreeView ? "View as List" : "View as Tree";

    public bool SortByName => SortMode == "name";

    public bool SortByPath => SortMode == "path";

    public bool SortByStatus => SortMode == "status";

    // ── 三块可折叠区块（对齐 VS Code SCM：Changes / Repositories / Graph）──────────
    // Changes、Staged Changes 两个组行由 FlatItems / TreeRows 生成（保留原面板的行能力），
    // Repositories 与 Graph 是本页固定的两块。

    /// <summary>工作区里发现的 Git 仓库（工作区根 + 嵌套仓库）。点行切换活动仓库。</summary>
    public BulkObservableCollection<RepositoryRow> Repositories { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRepositories))]
    private bool _repositoriesExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepositoriesEmptyText))]
    private bool _repositoriesBusy;

    public bool ShowRepositories => RepositoriesExpanded;

    public bool HasRepositories => Repositories.Count > 0;

    public string RepositoriesCountText => Repositories.Count.ToString();

    public string RepositoriesEmptyText => RepositoriesBusy
        ? "Scanning repositories…"
        : "No Git repositories in this workspace";

    /// <summary>提交图区块：展开状态 + 行集 + 加载 / 空态。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGraphContent))]
    [NotifyPropertyChangedFor(nameof(ShowGraphRows))]
    [NotifyPropertyChangedFor(nameof(GraphCountText))]
    private bool _graphExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGraphRows))]
    [NotifyPropertyChangedFor(nameof(GraphCountText))]
    private bool _graphLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGraphEmpty))]
    private string _graphEmptyText = "No commits yet";

    [ObservableProperty]
    private CommitGraphRow? _selectedCommit;

    public bool ShowGraphContent => GraphExpanded;

    public bool ShowGraphRows => GraphExpanded && !GraphLoading && CommitGraphRows.Count > 0;

    public bool ShowGraphEmpty => GraphExpanded && !GraphLoading && CommitGraphRows.Count == 0;

    public string GraphCountText => GraphLoading ? "…" : CommitGraphRows.Count > 0 ? CommitGraphRows.Count.ToString() : "";

    // ── 区块高度（分隔条拖动 → 布局清单；面板按实际高度等比应用）──────────────────

    private double _changesSectionHeight = ScmSectionMetrics.DefaultChangesHeight;
    private double _repositoriesSectionHeight = ScmSectionMetrics.DefaultRepositoriesHeight;
    private double _graphSectionHeight = ScmSectionMetrics.DefaultGraphHeight;
    private double _gitOutputHeight = ScmSectionMetrics.DefaultGitOutputHeight;

    /// <summary>Changes 区块的偏好高度（像素）；面板按三块比例缩放到可用高度。</summary>
    public double ChangesSectionHeight
    {
        get => _changesSectionHeight;
        set => SetHeight(ref _changesSectionHeight, ScmSectionMetrics.ClampSection(value,
            ScmSectionMetrics.DefaultChangesHeight), nameof(ChangesSectionHeight));
    }

    public double RepositoriesSectionHeight
    {
        get => _repositoriesSectionHeight;
        set => SetHeight(ref _repositoriesSectionHeight, ScmSectionMetrics.ClampSection(value,
            ScmSectionMetrics.DefaultRepositoriesHeight), nameof(RepositoriesSectionHeight));
    }

    public double GraphSectionHeight
    {
        get => _graphSectionHeight;
        set => SetHeight(ref _graphSectionHeight, ScmSectionMetrics.ClampSection(value,
            ScmSectionMetrics.DefaultGraphHeight), nameof(GraphSectionHeight));
    }

    /// <summary>Git Output 框的高度（像素）：面板拖动分隔条写入，展开态立即可见。</summary>
    public double GitOutputHeight
    {
        get => _gitOutputHeight;
        set => SetHeight(ref _gitOutputHeight, ScmSectionMetrics.ClampGitOutput(value), nameof(GitOutputHeight));
    }

    private void SetHeight(ref double field, double value, string name)
    {
        if (Math.Abs(field - value) < 0.5) return;
        field = value;
        OnPropertyChanged(name);
    }

    /// <summary>双击分隔条 / 恢复默认：三块回到默认比例（Changes 占主导）。</summary>
    public void ResetSectionHeights()
    {
        ChangesSectionHeight = ScmSectionMetrics.DefaultChangesHeight;
        RepositoriesSectionHeight = ScmSectionMetrics.DefaultRepositoriesHeight;
        GraphSectionHeight = ScmSectionMetrics.DefaultGraphHeight;
        RaiseLayoutChanged();
    }

    /// <summary>拖动松手后把新区块高度写回布局清单（与折叠 / 视图 / 排序同一条持久化链）。</summary>
    public void PersistSectionHeights() => RaiseLayoutChanged();

    // ── 提示浮层（分支列表 / 输入框 / 破坏性操作确认）──────────────────────────

    [ObservableProperty]
    private bool _promptOpen;

    [ObservableProperty]
    private string _promptTitle = "";

    [ObservableProperty]
    private string _promptHint = "";

    [ObservableProperty]
    private string _promptTextLabel = "Name";

    [ObservableProperty]
    private string _promptText = "";

    [ObservableProperty]
    private string _promptSecondLabel = "";

    [ObservableProperty]
    private string _promptSecondText = "";

    [ObservableProperty]
    private bool _promptHasText;

    [ObservableProperty]
    private bool _promptHasSecond;

    [ObservableProperty]
    private bool _promptHasOptions;

    /// <summary>选项型提示正在后台枚举候选（分支 / 远程 / 贮藏 / 标签）。</summary>
    [ObservableProperty]
    private bool _promptLoading;

    [ObservableProperty]
    private string? _promptSelection;

    [ObservableProperty]
    private string _promptAcceptText = "OK";

    public ObservableCollection<string> PromptOptions { get; } = [];

    partial void OnIsTreeViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFlat));
        OnPropertyChanged(nameof(ShowTree));
        OnPropertyChanged(nameof(ViewToggleTip));
        OnPropertyChanged(nameof(ViewAsListHeader));
        RebuildRows();
        RaiseLayoutChanged();
    }

    partial void OnBranchChanged(string value) => OnPropertyChanged(nameof(HasBranch));

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    partial void OnSortModeChanged(string value)
    {
        OnPropertyChanged(nameof(SortByName));
        OnPropertyChanged(nameof(SortByPath));
        OnPropertyChanged(nameof(SortByStatus));
        ApplySort();
        RebuildRows();
        RaiseLayoutChanged();
    }

    /// <summary>折叠 / 视图 / 排序写回布局清单；恢复布局时不回写（避免恢复过程反复落盘）。</summary>
    private bool _applyingLayout;

    private void RaiseLayoutChanged()
    {
        if (!_applyingLayout) LayoutChanged?.Invoke();
    }

    /// <summary>布局清单里的源代码管理状态快照（与页签同一份 <c>WorkspaceLayout</c>）。</summary>
    public ScmLayout SnapshotLayout() => new()
    {
        TreeView = IsTreeView,
        SortMode = SortMode,
        ChangesExpanded = _unstagedGroupOpen,
        StagedExpanded = _stagedGroupOpen,
        RepositoriesExpanded = RepositoriesExpanded,
        GraphExpanded = GraphExpanded,
        ChangesHeight = _changesSectionHeight,
        RepositoriesHeight = _repositoriesSectionHeight,
        GraphHeight = _graphSectionHeight,
        GitOutputHeight = _gitOutputHeight,
    };

    /// <summary>按布局清单恢复折叠 / 视图 / 排序 / 区块高度（旧文件没有该字段时保持默认）。</summary>
    public void ApplyLayout(ScmLayout? layout)
    {
        if (layout is null) return;
        _applyingLayout = true;
        try
        {
            if (layout.TreeView is { } tree) IsTreeView = tree;
            if (layout.SortMode is "name" or "path" or "status") SortMode = layout.SortMode;
            _unstagedGroupOpen = layout.ChangesExpanded;
            _stagedGroupOpen = layout.StagedExpanded;
            RepositoriesExpanded = layout.RepositoriesExpanded;
            GraphExpanded = layout.GraphExpanded;
            if (layout.ChangesHeight is { } changes) ChangesSectionHeight = changes;
            if (layout.RepositoriesHeight is { } repositories) RepositoriesSectionHeight = repositories;
            if (layout.GraphHeight is { } graph) GraphSectionHeight = graph;
            if (layout.GitOutputHeight is { } output) GitOutputHeight = output;
            RebuildRows();
        }
        finally
        {
            _applyingLayout = false;
        }
        if (GraphExpanded) _ = EnsureCommitGraphAsync();
    }

    /// <summary>点行：宿主把 Diff 面板切到本页的变更集并选中该条。</summary>
    public event Action<ChangeEntry>? DiffRequested;

    /// <summary>某条变更的 diff 异步生成完成（宿主要重填正在展示的 Diff 面板）。</summary>
    public event Action<ChangeEntry>? DiffUpdated;

    /// <summary>一次扫描后变更列表被重建（宿主按路径把选中的 diff 重映射到新条目）。</summary>
    public event Action<IReadOnlyList<ChangeEntry>>? ChangesRebuilt;

    /// <summary>右键「打开文件」：走文件查看器（与文件树同一个打开链）。</summary>
    public event Action<ChangeEntry>? FileRequested;

    /// <summary>「回合快照…」：台账之外，每轮用户输入后的工作区快照由窗口统一展示。</summary>
    public event Action? TurnHistoryRequested;

    /// <summary>
    /// 工作树被一次 git 写操作改过（提交 / 暂存 / 丢弃 / 分支 / 贮藏…）：文件面板的 Git 装饰
    /// 据此自动刷新。只在这条写路径上广播，面板自身的只读重扫不触发文件树重读。
    /// </summary>
    public event Action? WorktreeChanged;

    /// <summary>一次完整重扫完成（分支与变更列表已更新）：状态栏等派生视图据此同步。</summary>
    public event Action? Refreshed;

    /// <summary>折叠 / 视图 / 排序变了：宿主把布局清单写回（与页签同一条持久化链）。</summary>
    public event Action? LayoutChanged;

    /// <summary>
    /// 重扫 git 状态。并发调用合并成一次（页签切换 / 工作区切换 / 操作后刷新会叠在一起），
    /// 扫描本身在线程池（status + numstat 两次 git），过期结果按代次号丢弃。
    /// </summary>
    public async Task RefreshAsync()
    {
        // D4：非活动工作区不跑 git 扫描，只记脏；解冻时补一次。
        if (_frozen)
        {
            _refreshDeferred = true;
            return;
        }
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }

        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                await RefreshOnceAsync();
            }
            while (_refreshAgain);
        }
        finally
        {
            _refreshing = false;
            // 收尾瞬间又来的请求不能丢：补跑一次（下一次调用会重入这里）。
            if (_refreshAgain)
            {
                _refreshAgain = false;
                _ = RefreshAsync();
            }
        }
    }

    private async Task RefreshOnceAsync()
    {
        var generation = ++_generation;
        Loading = true;
        if (Changes.Count == 0) Summary = "Loading…";
        var root = _root;
        var snapshot = await Task.Run(() => SourceControlService.ReadSnapshot(root));
        if (generation != _generation) return;

        // 一次 ReplaceAll 落定整表：逐项 Add 会让两个列表控件为每一行走一遍容器生命周期。
        var next = new List<ChangeEntry>(snapshot.Changes.Count);
        foreach (var change in snapshot.Changes)
        {
            var full = SourceControlService.FullPath(root, change.RelativePath);
            var folder = Path.GetDirectoryName(change.RelativePath)?.Replace(Path.DirectorySeparatorChar, '/') ?? "";
            var relative = change.RelativePath.Replace(Path.DirectorySeparatorChar, '/');
            var code = change.Code;
            var untracked = code == "??";
            var conflict = IsConflict(code);
            var x = code.Length > 0 ? code[0] : ' ';
            var y = code.Length > 1 ? code[1] : ' ';
            // VS Code parity: X column goes to Staged Changes, Y column / untracked goes to Changes.
            // MM / AM files appear once in each group with their own stats and diff.
            var staged = !untracked && !conflict && IsStagedColumn(x);
            var worktree = untracked || conflict || IsWorktreeColumn(y) || (!staged && !untracked);
            if (staged)
            {
                var entry = ChangeEntry.Pending(full, code, folder, relative, staged: true);
                if (snapshot.StagedStats.TryGetValue(change.RelativePath, out var stat))
                    entry.ApplyStat(stat.Added, stat.Removed);
                next.Add(entry);
            }
            if (worktree)
            {
                var entry = ChangeEntry.Pending(full, code, folder, relative, staged: false);
                if (snapshot.WorktreeStats.TryGetValue(change.RelativePath, out var stat))
                    entry.ApplyStat(stat.Added, stat.Removed);
                next.Add(entry);
            }
        }
        Changes.ReplaceAll(next);

        var observed = AppendObservedChanges(root, snapshot);

        Branch = snapshot.Branch;
        // 非 Git 工作区但台账里有改动的：列表照常显示，提示行说明 Git 操作不可用。
        Error = !snapshot.IsRepo && Changes.Count > 0
            ? "Not a Git workspace: listing tool-observed changes only; Git actions unavailable"
            : snapshot.Error ?? "";
        ApplySort();
        Summary = !snapshot.IsRepo
            ? Changes.Count == 0
                ? "Source control unavailable"
                : $"{Changes.Count} changes"
            : Changes.Count == 0
                ? "No changes"
                : snapshot.Truncated
                    ? $"{Changes.Count}+ changes (first {SourceControlService.MaxEntries} shown)"
                    : observed > 0
                        ? $"{Changes.Count} changes ({observed} not covered by Git)"
                        : $"{Changes.Count} changes";
        RebuildRows();
        ChangesRebuilt?.Invoke(Changes);
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ShowFlat));
        OnPropertyChanged(nameof(ShowTree));
        Loading = false;
        _loaded = true;
        Refreshed?.Invoke();
        // 「存储库」区块首次打开时扫一次（后台线程）；之后靠标题刷新 / 仓库行操作重扫。
        if (!_repositoriesLoaded) _ = RefreshRepositoriesAsync();
        _ = PrefetchDiffsAsync(generation);
    }

    /// <summary>
    /// 列表出来后按顺序在后台预取前若干条的 diff：用户点左栏时不至于先等一条 git 子进程。
    /// 串行执行（不并发跑一堆 LCS），大改动文件留给点开时按需生成；列表重建会换代终止。
    /// </summary>
    private async Task PrefetchDiffsAsync(int generation)
    {
        const int maxEntries = 30;
        const int maxChangedLines = 4000;
        var prefetched = 0;
        foreach (var entry in Changes.ToList())
        {
            if (generation != _generation || _frozen) return;
            if (prefetched >= maxEntries) return;
            if (entry.DiffReady || entry.GitPath.Length == 0) continue;
            if (entry.StatsReady && entry.Added + entry.Removed > maxChangedLines) continue;
            prefetched++;
            await LoadDiffAsync(entry, staged: entry.IsStaged);
        }
    }

    /// <summary>
    /// 把台账里 Git 表达不了的条目补进列表：工作区外的路径、非 Git 工作区里的改动，
    /// 以及 git status 列不出的仓库内路径（.gitignore 下的写盘）。
    /// 这些行没有 Git 路径，行内暂存 / 丢弃不提供（<see cref="ChangeEntry.GitActionable"/> 为 false）。
    /// 返回补进来的条数。
    /// </summary>
    private int AppendObservedChanges(string root, RepoSnapshot snapshot)
    {
        if (_changes is null) return 0;
        string prefix;
        try
        {
            prefix = Path.GetFullPath(root)
                         .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     + Path.DirectorySeparatorChar;
        }
        catch (Exception)
        {
            return 0;
        }

        var added = 0;
        foreach (var entry in _changes.Entries.ToList())
        {
            if (entry.Status != ChangeStatus.Pending) continue;
            string full;
            try { full = Path.GetFullPath(entry.Path); }
            catch (Exception) { continue; }
            var inside = full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            var relative = inside ? Path.GetRelativePath(root, full).Replace('\\', '/') : "";
            string category;
            if (inside && snapshot.IsRepo)
            {
                // 仓库内的普通改动由 git status 负责。git 列不出来的（.gitignore 下的写盘）
                // 仍需补进列表；列表被截断时无法判断是否已列出，先不补，避免重复与误标。
                if (snapshot.Truncated) continue;
                if (snapshot.Changes.Any(c =>
                        string.Equals(c.RelativePath.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase)))
                    continue;
                category = "Ignored";
            }
            else
            {
                category = inside ? "Non-Git" : "External";
            }

            var folder = inside
                ? Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? ""
                : Path.GetDirectoryName(full) ?? "";
            entry.ScmFolder = category == "External"
                ? "External · " + folder
                : folder.Length == 0 ? $"{category} · ./" : $"{category} · {folder}/";
            entry.ScmTreePath = inside
                ? category + "/" + relative
                : "External/" + entry.FileName;
            Changes.Add(entry);
            added++;
        }
        return added;
    }

    /// <summary>
    /// 点行开 Diff。允许并发：一条大文件的 diff 还在后台生成时，点另一行要立即切过去；
    /// 迟到的那条由宿主按当前选中项过滤。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenDiff(ChangeEntry? entry)
    {
        if (entry is null) return;
        DiffRequested?.Invoke(entry);
        if (entry.DiffReady) return;
        await EnsureDiffAsync(entry);
    }

    /// <summary>按需生成一条 diff（线程池）；同一文件重复点只跑一次。</summary>
    public Task EnsureDiffAsync(ChangeEntry entry) => LoadDiffAsync(entry, staged: entry.IsStaged);

    /// <summary>F5：<c>file diff --staged</c> 强制取索引快照（index vs HEAD），复用同一渲染路径。</summary>
    public Task EnsureStagedDiffAsync(ChangeEntry entry) => LoadDiffAsync(entry, staged: true);

    private async Task LoadDiffAsync(ChangeEntry entry, bool staged)
    {
        if (!staged && entry.DiffReady) return;
        if (!_diffLoading.Add(entry)) return;
        // 台账条目没有 Git 路径：内容在记账时已经算好；缺 diff 时只给说明，不能拿空路径去问 git。
        if (entry.GitPath.Length == 0)
        {
            _diffLoading.Remove(entry);
            entry.MarkDiffUnavailable("Tool result entry has no Git diff to generate");
            DiffUpdated?.Invoke(entry);
            return;
        }
        // 加载中的说明由宿主按 DiffReady 兜底展示（DiffDisplayNote），条目本身只承载结果。
        var change = new GitChange(entry.GitPath, entry.GitCode);
        var root = _root;
        var result = await Task.Run(() => SourceControlService.LoadDiff(root, change, staged));
        _diffLoading.Remove(entry);
        if (result.Payload is { } payload) entry.Apply(payload);
        else entry.MarkDiffUnavailable(result.Note ?? "Unable to generate diff");
        DiffUpdated?.Invoke(entry);
    }

    [RelayCommand]
    private void OpenFile(ChangeEntry? entry)
    {
        if (entry is not null) FileRequested?.Invoke(entry);
    }

    [RelayCommand]
    private void ToggleView()
    {
        IsTreeView = !IsTreeView;
    }

    [RelayCommand]
    private void ViewAsList()
    {
        IsTreeView = false;
    }

    [RelayCommand]
    private void ViewAsTree()
    {
        IsTreeView = true;
    }

    [RelayCommand]
    private void SortBy(string? mode)
    {
        if (mode is "name" or "path" or "status") SortMode = mode;
    }

    [RelayCommand]
    private void ToggleGroup(string? key)
    {
        if (key == StagedGroupKey) _stagedGroupOpen = !_stagedGroupOpen;
        else if (key == UnstagedGroupKey) _unstagedGroupOpen = !_unstagedGroupOpen;
        else return;
        RebuildRows();
        RaiseLayoutChanged();
    }

    /// <summary>「存储库」区块标题：收起 / 展开；展开时补一次仓库扫描（只扫一次，之后靠标题刷新）。</summary>
    [RelayCommand]
    private void ToggleRepositories()
    {
        RepositoriesExpanded = !RepositoriesExpanded;
        if (RepositoriesExpanded) _ = RefreshRepositoriesAsync();
        RaiseLayoutChanged();
    }

    /// <summary>提交图区块标题：收起 / 展开；展开时按需跑 <c>git log</c>。</summary>
    [RelayCommand]
    private void ToggleGraph()
    {
        GraphExpanded = !GraphExpanded;
        if (GraphExpanded) _ = EnsureCommitGraphAsync();
        RaiseLayoutChanged();
    }

    private static string FolderKey(string group, string path) =>
        group.Length == 0 ? path : group + "/" + path;

    [RelayCommand]
    private void ToggleFolder(SourceControlNode? node)
    {
        if (node is not { IsFolder: true }) return;
        // 记下用户对这一个目录的显式选择；默认值随「首个分叉」规则重算。
        _folderOpen[FolderKey(node.GroupKey, node.Path)] = !node.IsExpanded;
        RebuildRows();
    }

    [RelayCommand]
    private Task Refresh() => RefreshAsync();

    [RelayCommand]
    private void ShowGitOutput() => GitOutputVisible = !GitOutputVisible;

    // ── Git 操作（菜单）──────────────────────────────────────────────────────────

    private async Task<GitResult> GitAsync(string[] args, int timeoutMs = 120000)
    {
        await _gitGate.WaitAsync();
        GitBusy = true;
        try
        {
            AppendOutput("$ git " + string.Join(' ', args));
            var result = await Task.Run(() => SourceControlService.RunResult(_root, args, timeoutMs));
            if (result.Text.Length > 0) AppendOutput(result.Text);
            AppendOutput($"[exit {result.ExitCode}]");
            if (!result.Ok) GitOutputVisible = true;
            return result;
        }
        finally
        {
            _gitGate.Release();
            GitBusy = false;
        }
    }

    private async Task<GitResult> RunAndRefresh(string[] args, int timeoutMs = 120000)
    {
        var result = await GitAsync(args, timeoutMs);
        await RefreshAsync();
        // 面板自己的列表已是最新；工作树是同一条，文件树要跟着放下旧装饰（提交后徽章应立即消失）。
        WorktreeChanged?.Invoke();
        return result;
    }

    private void AppendOutput(string text)
    {
        var next = GitOutput.Length == 0 ? text : GitOutput.TrimEnd() + "\n" + text;
        var lines = next.Split('\n');
        if (lines.Length > 400) next = string.Join('\n', lines[^400..]);
        GitOutput = next;
    }

    private void SetOutput(string text)
    {
        var lines = text.Split('\n');
        if (lines.Length > 2000) text = string.Join('\n', lines[..2000]) + "\n…(output truncated)";
        GitOutput = text.TrimEnd();
        GitOutputVisible = true;
    }

    /// <summary>提交失败（含 pre-commit / hook 拒绝）的要点：内联显示在提交框下方。</summary>
    [ObservableProperty]
    private string _commitFailureText = "";

    /// <summary>
    /// AI 起草提交说明（F1）：把打包好的提示交给宿主放进输入框，仍走现有 ACP 会话；
    /// SCM 面板不持有 agent 会话，避免后台工作区直接驱动前台会话。
    /// </summary>
    public event Action<string>? AiDraftRequested;

    [RelayCommand]
    private Task Pull() => RunAndRefresh(["pull"], 180000);

    [RelayCommand]
    private Task Push() => RunAndRefresh(["push"], 180000);

    /// <summary>
    /// F1：force-with-lease 作为独立动作。确认文案带上游前进的提交数（会被替换掉的那几个），
    /// 上游没有前进时说明只是一次普通覆盖。
    /// </summary>
    [RelayCommand]
    private async Task ForcePush()
    {
        var ahead = await CountRangeAsync("@{u}..HEAD").ConfigureAwait(true);
        var behind = await CountRangeAsync("HEAD..@{u}").ConfigureAwait(true);
        if (ahead < 0 || behind < 0)
        {
            SetOutput("No upstream branch for this branch: set upstream before force-pushing.");
            return;
        }
        var hint = behind > 0
            ? $"Upstream has {behind} commits not in this branch: --force-with-lease overwrites the remote with the " +
              $"{ahead} local commits ahead and drops those {behind} remote commits. " +
              "Use only when they are already replaced locally."
            : $"Overwrite the remote with the local branch (--force-with-lease); " +
              $"{ahead} commits ahead, no new remote commits.";
        ShowConfirm("Force Push (force-with-lease)", hint,
            () => RunAndRefresh(["push", "--force-with-lease"], 180000));
    }

    /// <summary>`git rev-list --count &lt;range&gt;`；失败（无 upstream / 非仓库）返回 -1。后台线程执行，不阻塞 UI。</summary>
    private async Task<int> CountRangeAsync(string range)
    {
        var result = await Task.Run(() => SourceControlService.RunResult(_root, ["rev-list", "--count", range], 5000))
            .ConfigureAwait(true);
        if (!result.Ok) return -1;
        return int.TryParse(result.Stdout.Trim(), out var count) ? count : -1;
    }

    [RelayCommand]
    private async Task Sync()
    {
        var pull = await GitAsync(["pull"], 180000);
        if (!pull.Ok) return;
        await RunAndRefresh(["push"], 180000);
    }

    [RelayCommand]
    private Task Fetch() => RunAndRefresh(["fetch", "--all", "--prune"], 180000);

    [RelayCommand]
    private void Clone() =>
        ShowPrompt("Clone Repository", "New directory to clone into; switch to it with Open Workspace afterwards.",
            textLabel: "Repository URL", secondLabel: "Target Directory",
            accept: async (url, dir) =>
            {
                if (url.Length == 0 || dir.Length == 0) return;
                var target = Path.IsPathRooted(dir)
                    ? dir
                    : Path.Combine(Path.GetDirectoryName(_root) ?? _root, dir);
                var result = await GitAsync(["clone", url, target], 300000);
                if (result.Ok) SetOutput(result.Text + "\nClone complete: " + target);
            },
            hasSecond: true);

    [RelayCommand]
    private Task Checkout() => ShowOptionsPrompt(
        "Checkout To", "Pick the branch to check out.",
        () => SourceControlService.AllBranches(_root),
        branch => RunAndRefresh(["checkout", branch]));

    [RelayCommand]
    private void AddCoAuthor() =>
        ShowPrompt("Add Co-author", "Appended to the end of the commit message:",
            textLabel: "Name", secondLabel: "Email",
            accept: (name, email) =>
            {
                if (name.Length == 0 || email.Length == 0) return Task.CompletedTask;
                var trailer = $"Co-authored-by: {name} <{email}>";
                CommitMessage = CommitMessage.Trim().Length == 0
                    ? trailer
                    : CommitMessage.TrimEnd() + "\n\n" + trailer;
                return Task.CompletedTask;
            },
            hasSecond: true);

    /// <summary>
    /// F1：AI 起草提交说明。把暂存区的文件清单 / stat / diff 打包成提示放进输入框，
    /// 由现有 ACP 会话生成；没有暂存内容时退回工作树 diff。
    /// </summary>
    [RelayCommand]
    private async Task DraftCommitMessage()
    {
        // git 调用放线程池：起草提交说明的命令在 UI 线程触发，不阻塞窗口。
        var stat = await Task.Run(() =>
            SourceControlService.RunResult(_root, ["diff", "--cached", "--stat"], 8000)).ConfigureAwait(true);
        if (!stat.Ok || stat.Stdout.Trim().Length == 0)
        {
            stat = await Task.Run(() =>
                SourceControlService.RunResult(_root, ["diff", "--stat"], 8000)).ConfigureAwait(true);
            if (!stat.Ok || stat.Stdout.Trim().Length == 0)
            {
                SetOutput("Nothing to describe: stage or modify files before asking AI to draft a commit message.");
                return;
            }
        }
        var names = await Task.Run(() =>
            SourceControlService.RunResult(_root, ["diff", "--cached", "--name-status"], 8000)).ConfigureAwait(true);
        if (!names.Ok || names.Stdout.Trim().Length == 0)
            names = await Task.Run(() =>
                SourceControlService.RunResult(_root, ["diff", "--name-status"], 8000)).ConfigureAwait(true);
        var patch = await Task.Run(() =>
            SourceControlService.RunResult(_root, ["diff", "--cached", "-U2"], 15000)).ConfigureAwait(true);
        if (!patch.Ok || patch.Stdout.Trim().Length == 0)
            patch = await Task.Run(() =>
                SourceControlService.RunResult(_root, ["diff", "-U2"], 15000)).ConfigureAwait(true);

        var changed = CapBlock(names.Stdout.Trim(), 120);
        var patchText = CapBlock(patch.Stdout.Trim(), 400);
        var prompt =
            "请为当前更改起草一条提交说明：\n" +
            "- 首行简明概括（≤ 72 字符），需要时第二段列要点；\n" +
            "- 用中文，语气与现有提交记录一致；\n" +
            "- 只输出提交说明正文，不要代码块、不要解释。\n\n" +
            $"分支：{(Branch.Length == 0 ? "未知" : Branch)}\n\n" +
            "变更文件（name-status）：\n" + changed + "\n\n" +
            "变更统计（diff --stat）：\n" + CapBlock(stat.Stdout.Trim(), 60) + "\n\n" +
            "diff 预览（截断）：\n" + patchText;
        AiDraftRequested?.Invoke(prompt);
        SetOutput("Draft request placed in the composer: send it to let the agent generate the message.");
    }

    /// <summary>提示用的代码块截断：按行保留，末尾标注总行数。</summary>
    private static string CapBlock(string text, int maxLines)
    {
        var lines = text.Split('\n');
        return lines.Length <= maxLines
            ? text
            : string.Join('\n', lines[..maxLines]) + $"\n…（共 {lines.Length} 行，已截断）";
    }

    /// <summary>提交失败时把 hook / pre-commit 的拒绝理由留在提交框下方（F1 内联）。</summary>
    private void RecordCommitFailure(GitResult result)
    {
        var text = result.Text.Trim();
        if (text.Length == 0) text = $"[exit {result.ExitCode}]";
        var lines = text.Split('\n');
        CommitFailureText = lines.Length <= 12 ? text : string.Join('\n', lines[..12]) + "\n…";
        GitOutputVisible = true;
    }

    public bool HasCommitFailure => CommitFailureText.Length > 0;

    partial void OnCommitFailureTextChanged(string value) => OnPropertyChanged(nameof(HasCommitFailure));

    [RelayCommand]
    private void DismissCommitFailure() => CommitFailureText = "";

    [RelayCommand]
    private async Task Commit()
    {
        var message = CommitMessage.Trim();
        if (message.Length == 0)
        {
            SetOutput("Commit message is empty: write a summary first.");
            return;
        }
        var result = await RunAndRefresh(["commit", "-m", message]);
        if (result.Ok)
        {
            CommitMessage = "";
            CommitFailureText = "";
        }
        else
        {
            RecordCommitFailure(result);
        }
    }

    [RelayCommand]
    private async Task CommitAll()
    {
        var message = CommitMessage.Trim();
        if (message.Length == 0)
        {
            SetOutput("Commit message is empty: write a summary first.");
            return;
        }
        var add = await GitAsync(["add", "-A"]);
        if (!add.Ok)
        {
            RecordCommitFailure(add);
            return;
        }
        var result = await RunAndRefresh(["commit", "-m", message]);
        if (result.Ok)
        {
            CommitMessage = "";
            CommitFailureText = "";
        }
        else
        {
            RecordCommitFailure(result);
        }
    }

    [RelayCommand]
    private async Task CommitStaged()
    {
        var message = CommitMessage.Trim();
        if (message.Length == 0)
        {
            SetOutput("Commit message is empty: write a summary first.");
            return;
        }
        var result = await RunAndRefresh(["commit", "-m", message]);
        if (result.Ok)
        {
            CommitMessage = "";
            CommitFailureText = "";
        }
        else
        {
            RecordCommitFailure(result);
        }
    }

    [RelayCommand]
    private async Task CommitAmend()
    {
        var message = CommitMessage.Trim();
        var result = await RunAndRefresh(message.Length > 0
            ? ["commit", "--amend", "-m", message]
            : ["commit", "--amend", "--no-edit"]);
        if (result.Ok)
        {
            CommitMessage = "";
            CommitFailureText = "";
        }
        else
        {
            RecordCommitFailure(result);
        }
    }

    [RelayCommand]
    private void UndoLastCommit() =>
        ShowConfirm("Undo Last Commit", "Move HEAD back one commit, keeping changes staged (git reset --soft HEAD~1).",
            () => RunAndRefresh(["reset", "--soft", "HEAD~1"]));

    [RelayCommand]
    private Task StageAll() => RunAndRefresh(["add", "-A"]);

    [RelayCommand]
    private Task UnstageAll() => RunAndRefresh(["reset"]);

    [RelayCommand]
    private void DiscardAll() =>
        ShowConfirm("Discard All Changes", "Tracked files return to HEAD; untracked files are deleted. This cannot be undone.",
            async () =>
            {
                // 先清 index：已暂存的新文件在 checkout 里恢复不了，重置后会落到未跟踪再被 clean 掉。
                var reset = await GitAsync(["reset"]);
                if (!reset.Ok) return;
                var checkout = await GitAsync(["checkout", "--", "."]);
                if (!checkout.Ok) return;
                await RunAndRefresh(["clean", "-fd"]);
            });

    [RelayCommand]
    private void CreateBranch() =>
        ShowPrompt("Create Branch", "Create from HEAD and switch to it (git checkout -b).", accept: (name, _) =>
            name.Length == 0 ? Task.CompletedTask : RunAndRefresh(["checkout", "-b", name]));

    [RelayCommand]
    private void RenameBranch() =>
        ShowPrompt("Rename Branch", "New name for the current branch (git branch -m).", accept: (name, _) =>
            name.Length == 0 ? Task.CompletedTask : RunAndRefresh(["branch", "-m", name]));

    [RelayCommand]
    private Task DeleteBranch()
    {
        var current = Branch;
        return ShowOptionsPrompt(
            "Delete Branch", "Deletes merged branches only (git branch -d).",
            () => SourceControlService.LocalBranches(_root)
                .Where(b => !string.Equals(b, current, StringComparison.OrdinalIgnoreCase))
                .ToArray(),
            branch => RunAndRefresh(["branch", "-d", branch]));
    }

    [RelayCommand]
    private Task MergeBranch()
    {
        var current = Branch;
        return ShowOptionsPrompt(
            "Merge Branch", "Merge the selected branch into the current one (git merge).",
            () => SourceControlService.AllBranches(_root)
                .Where(b => !string.Equals(b, current, StringComparison.OrdinalIgnoreCase))
                .ToArray(),
            branch => RunAndRefresh(["merge", branch]));
    }

    [RelayCommand]
    private void AddRemote() =>
        ShowPrompt("Add Remote", "For example origin + https://example.com/repo.git.",
            textLabel: "Name", secondLabel: "URL",
            accept: (name, url) => name.Length == 0 || url.Length == 0
                ? Task.CompletedTask
                : RunAndRefresh(["remote", "add", name, url]),
            hasSecond: true);

    [RelayCommand]
    private Task RemoveRemote() => ShowOptionsPrompt(
        "Remove Remote", "Removes local configuration only; the remote repository is untouched.",
        () => SourceControlService.Remotes(_root),
        remote => RunAndRefresh(["remote", "remove", remote]));

    [RelayCommand]
    private Task Stash() => RunAndRefresh(["stash", "push", "-u", "-m", "coax: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")]);

    [RelayCommand]
    private Task StashPop() => RunAndRefresh(["stash", "pop"]);

    [RelayCommand]
    private Task StashApply() => RunAndRefresh(["stash", "apply"]);

    [RelayCommand]
    private Task DropStash() => ShowOptionsPrompt(
        "Drop Stash", "Delete the selected entry from the stash stack (git stash drop).",
        () => SourceControlService.StashEntries(_root),
        stash =>
        {
            ShowConfirm("Drop Stash", $"Delete {stash}? This cannot be undone.",
                () => RunAndRefresh(["stash", "drop", stash]));
            return Task.CompletedTask;
        });

    [RelayCommand]
    private void CreateTag() =>
        ShowPrompt("Create Tag", "Tag the current commit (git tag).", accept: (name, _) =>
            name.Length == 0 ? Task.CompletedTask : RunAndRefresh(["tag", name]));

    [RelayCommand]
    private Task DeleteTag() => ShowOptionsPrompt(
        "Delete Tag", "Deletes local tags only (git tag -d).",
        () => SourceControlService.Tags(_root),
        tag =>
        {
            ShowConfirm("Delete Tag", $"Delete local tag {tag}.", () => RunAndRefresh(["tag", "-d", tag]));
            return Task.CompletedTask;
        });

    [RelayCommand]
    private void ShowTurnHistory() => TurnHistoryRequested?.Invoke();

    // PF2: commit graph is a virtualized row list, not a 2000-line text blob.
    // 现在是面板内第三块可折叠区块（Graph），不再是底部临时输出框。
    public BulkObservableCollection<CommitGraphRow> CommitGraphRows { get; } = [];

    public bool HasCommitGraph => CommitGraphRows.Count > 0;

    /// <summary>上次填充提交图的活动仓库：同一仓库重复展开不重复跑 <c>git log</c>。</summary>
    private string? _graphLoadedFor;

    private bool _graphLoadingGate;

    private void FillCommitGraph(string text)
    {
        // 提交图一次 200 行：整表一次 Reset。
        var rows = new List<CommitGraphRow>();
        var index = 0;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Length == 0) continue;
            var parts = line.Split('\x01');
            if (parts.Length < 5) continue;
            rows.Add(new CommitGraphRow(index++, parts[0], parts[1], parts[2], parts[3], ParseRefs(parts[4])));
        }
        CommitGraphRows.ReplaceAll(rows);
        if (rows.Count == 0) GraphEmptyText = "No commits yet";
        OnPropertyChanged(nameof(HasCommitGraph));
        OnPropertyChanged(nameof(ShowGraphRows));
        OnPropertyChanged(nameof(ShowGraphEmpty));
        OnPropertyChanged(nameof(GraphCountText));
        StartTrace.Mark($"scm.commitgraph rows={CommitGraphRows.Count}");
    }

    /// <summary><c>%D</c> 的引用列表（<c>HEAD -&gt; main, origin/main, tag: v1</c>）拆成胶囊；最多 3 个。</summary>
    private static IReadOnlyList<CommitRef> ParseRefs(string decorations)
    {
        if (decorations.Length == 0) return [];
        var refs = new List<CommitRef>(3);
        foreach (var raw in decorations.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            var name = raw.Trim();
            var head = name == "HEAD" || name.StartsWith("HEAD -> ", StringComparison.Ordinal);
            if (name.StartsWith("HEAD -> ", StringComparison.Ordinal)) name = name["HEAD -> ".Length..];
            var tag = name.StartsWith("tag: ", StringComparison.Ordinal);
            if (tag) name = name["tag: ".Length..];
            if (name.Length == 0 || name.EndsWith("/HEAD", StringComparison.Ordinal)) continue;
            refs.Add(new CommitRef(name, head, tag));
            if (refs.Count == 3) break;
        }
        return refs;
    }

    /// <summary>按需加载提交图：展开区块 / 切换活动仓库 / 显式刷新时调用。</summary>
    public async Task EnsureCommitGraphAsync(bool force = false)
    {
        if (_graphLoadingGate) return;
        if (!force && string.Equals(_graphLoadedFor, _root, StringComparison.OrdinalIgnoreCase)) return;
        _graphLoadingGate = true;
        GraphLoading = true;
        try
        {
            var root = _root;
            var result = await Task.Run(() => SourceControlService.RunResult(root,
                ["log", "--all", "-n", "200", "--date=short", "--pretty=format:%H%x01%h%x01%s%x01%an%x01%D"], 15000));
            if (!string.Equals(root, _root, StringComparison.OrdinalIgnoreCase)) return;
            _graphLoadedFor = root;
            FillCommitGraph(result.Ok ? result.Stdout : "");
            if (!result.Ok)
                GraphEmptyText = result.Stderr.Contains("does not have any commits", StringComparison.OrdinalIgnoreCase)
                    ? "No commits yet"
                    : "Commit graph unavailable";
        }
        finally
        {
            _graphLoadingGate = false;
            GraphLoading = false;
        }
    }

    [RelayCommand]
    private async Task ShowCommitGraph()
    {
        // 菜单版仍把原始 --graph 输出写进 Git 输出区（历史入口保持一致）；
        // 面板里的 Graph 区块用同一份历史的结构化行，不渲染 ASCII 轨道。
        var raw = await GitAsync(["log", "--graph", "--oneline", "--decorate", "--all", "-n", "200"]);
        if (!raw.Ok) return;
        GraphExpanded = true;
        await EnsureCommitGraphAsync(force: true);
        SetOutput(raw.Text);
        RaiseLayoutChanged();
    }

    /// <summary>图区块标题上的刷新：重取当前活动仓库的提交图。</summary>
    [RelayCommand]
    private async Task RefreshCommitGraph()
    {
        GraphExpanded = true;
        await EnsureCommitGraphAsync(force: true);
        RaiseLayoutChanged();
    }

    /// <summary>
    /// 点提交行：选中并发起「在 Diff 里看该提交」。宿主立即露出覆盖层（左侧列表先空着并给加载提示），
    /// 文件列表由一次 <c>git diff-tree</c> 取回后经 <see cref="CommitDiffLoaded"/> 补齐。
    /// 旧的「git show 文本倒进 Git Output」支路已移除：Git Output 只服务菜单里的写操作与失败输出。
    /// </summary>
    [RelayCommand]
    private async Task OpenCommit(CommitGraphRow? row)
    {
        if (row is null) return;
        SelectCommit(row);
        var set = new CommitDiffSet(this, row.Hash, row.ShortHash, row.Subject);
        CommitDiffRequested?.Invoke(set);

        var root = _root;
        var changes = await Task.Run(() => SourceControlService.ReadCommitFiles(root, row.Hash));
        // 期间切换了活动仓库：这份列表不属于当前面板，丢弃（覆盖层已由新仓库的点击替换）。
        if (!string.Equals(root, _root, StringComparison.OrdinalIgnoreCase)) return;
        set.Fill(changes, root);
        CommitDiffLoaded?.Invoke(set);
    }

    /// <summary>「点提交看 diff」的两拍：请求（立即开覆盖层）与就绪（文件列表已填）。</summary>
    public event Action<CommitDiffSet>? CommitDiffRequested;

    public event Action<CommitDiffSet>? CommitDiffLoaded;

    /// <summary>按需生成「该提交 vs 父提交」的单文件 diff；同一行重复点只跑一次。</summary>
    internal async Task EnsureCommitDiffAsync(CommitDiffSet set, ChangeEntry entry)
    {
        if (entry.DiffReady) return;
        if (!_commitDiffLoading.Add(entry)) return;
        if (!set.TryGet(entry, out var change))
        {
            _commitDiffLoading.Remove(entry);
            entry.MarkDiffUnavailable("This file is not part of the commit diff");
            DiffUpdated?.Invoke(entry);
            return;
        }
        var root = _root;
        var result = await Task.Run(() => SourceControlService.LoadCommitDiff(root, set.Hash, change));
        _commitDiffLoading.Remove(entry);
        if (result.Payload is { } payload) entry.Apply(payload);
        else entry.MarkDiffUnavailable(result.Note ?? "Unable to generate diff");
        DiffUpdated?.Invoke(entry);
    }

    private void SelectCommit(CommitGraphRow row)
    {
        foreach (var candidate in CommitGraphRows) candidate.IsSelected = ReferenceEquals(candidate, row);
        SelectedCommit = row;
    }

    private void ClearCommitGraph()
    {
        CommitGraphRows.Clear();
        _graphLoadedFor = null;
        SelectedCommit = null;
        GraphEmptyText = "No commits yet";
        OnPropertyChanged(nameof(HasCommitGraph));
        OnPropertyChanged(nameof(ShowGraphRows));
        OnPropertyChanged(nameof(ShowGraphEmpty));
        OnPropertyChanged(nameof(GraphCountText));
    }

    // ── 「存储库」区块：工作区里的 Git 仓库（点行切活动仓库）──────────────────────

    private bool _repositoriesLoaded;

    /// <summary>
    /// 扫描工作区里的 Git 仓库并读取各仓库的分支 / ahead-behind / 待提交条数。
    /// 只在首次打开页签时跑一次；标题上的刷新按钮与仓库行上的 fetch/pull/push 后按 force 重扫。
    /// </summary>
    public async Task RefreshRepositoriesAsync(bool force = false)
    {
        if (RepositoriesBusy) return;
        if (_repositoriesLoaded && !force) return;
        RepositoriesBusy = true;
        try
        {
            var root = _workspaceRoot;
            var rows = await Task.Run(() =>
            {
                var list = new List<RepositoryRow>();
                foreach (var path in SourceControlService.DiscoverRepositories(root))
                {
                    var status = SourceControlService.ReadStatusBar(path);
                    list.Add(new RepositoryRow
                    {
                        Path = path,
                        Name = status.RepoName.Length > 0 ? status.RepoName : Path.GetFileName(path),
                        Branch = status.Branch,
                        Ahead = status.Ahead,
                        Behind = status.Behind,
                        HasUpstream = status.HasUpstream,
                    });
                }
                return list;
            });
            Repositories.ReplaceAll(rows);
            _repositoriesLoaded = true;
            OnPropertyChanged(nameof(HasRepositories));
            OnPropertyChanged(nameof(RepositoriesCountText));
            OnPropertyChanged(nameof(RepositoriesEmptyText));
            EnsureActiveRepository();
        }
        finally
        {
            RepositoriesBusy = false;
        }
    }

    /// <summary>活动仓库必须落在扫描结果里：优先工作区根，其次第一个发现的仓库。</summary>
    private void EnsureActiveRepository()
    {
        if (Repositories.Count == 0) return;
        var active = Repositories.FirstOrDefault(r =>
                         string.Equals(r.Path, _root, StringComparison.OrdinalIgnoreCase))
                     ?? Repositories[0];
        foreach (var row in Repositories) row.IsActive = ReferenceEquals(row, active);
        if (string.Equals(active.Path, _root, StringComparison.OrdinalIgnoreCase)) return;
        _root = active.Path;
        ClearCommitGraph();
        if (_loaded) _ = RefreshAsync();
    }

    /// <summary>点仓库行：切换活动仓库，Changes 与 Graph 两块跟着换内容。</summary>
    [RelayCommand]
    private async Task SelectRepository(RepositoryRow? row)
    {
        if (row is null) return;
        foreach (var candidate in Repositories) candidate.IsActive = ReferenceEquals(candidate, row);
        if (string.Equals(row.Path, _root, StringComparison.OrdinalIgnoreCase)) return;
        _root = row.Path;
        ClearCommitGraph();
        await RefreshAsync();
        if (GraphExpanded) await EnsureCommitGraphAsync(force: true);
    }

    [RelayCommand]
    private Task RefreshRepositories() => RefreshRepositoriesAsync(force: true);

    [RelayCommand]
    private Task RepoPull(RepositoryRow? row) => RunInRepository(row, ["pull"], 180000);

    [RelayCommand]
    private Task RepoPush(RepositoryRow? row) => RunInRepository(row, ["push"], 180000);

    [RelayCommand]
    private Task RepoFetch(RepositoryRow? row) => RunInRepository(row, ["fetch", "--all", "--prune"], 180000);

    /// <summary>
    /// 仓库行右键的 fetch / pull / push：直接在该仓库目录里跑，改的不是活动仓库。
    /// 完成后重扫仓库行（ahead/behind 变了），活动仓库是自己时顺带刷新变更列表与文件树装饰。
    /// </summary>
    private async Task RunInRepository(RepositoryRow? row, string[] args, int timeoutMs)
    {
        if (row is null) return;
        await _gitGate.WaitAsync();
        GitBusy = true;
        try
        {
            AppendOutput($"$ git -C {row.Name} " + string.Join(' ', args));
            var result = await Task.Run(() => SourceControlService.RunResult(row.Path, args, timeoutMs));
            if (result.Text.Length > 0) AppendOutput(result.Text);
            AppendOutput($"[exit {result.ExitCode}]");
            if (!result.Ok) GitOutputVisible = true;
        }
        finally
        {
            _gitGate.Release();
            GitBusy = false;
        }
        await RefreshRepositoriesAsync(force: true);
        if (string.Equals(row.Path, _root, StringComparison.OrdinalIgnoreCase))
        {
            await RefreshAsync();
            WorktreeChanged?.Invoke();
        }
    }

    [RelayCommand]
    private async Task VisualizeHistory()
    {
        var result = await GitAsync(["log", "--graph", "--stat", "--all", "-n", "80"]);
        if (result.Ok) SetOutput(result.Text);
    }

    /// <summary>
    /// F1: local pull-request summary (branch, upstream, commits to merge, diffstat).
    /// Works without a network round-trip; the remote host decides the actual PR.
    /// </summary>
    [RelayCommand]
    private async Task ShowPullRequestDetails()
    {
        var branch = await GitAsync(["rev-parse", "--abbrev-ref", "HEAD"]);
        var upstream = await GitAsync(["rev-parse", "--abbrev-ref", "@{u}"]);
        if (!upstream.Ok)
        {
            SetOutput("No upstream branch for this branch: `git push -u` first, then check PR details.");
            return;
        }
        var ahead = await CountRangeAsync("@{u}..HEAD").ConfigureAwait(true);
        var behind = await CountRangeAsync("HEAD..@{u}").ConfigureAwait(true);
        var log = await GitAsync(["log", "--oneline", "--decorate", "@{u}..HEAD"]);
        var stat = await GitAsync(["diff", "--stat", "@{u}...HEAD"]);
        var body = new System.Text.StringBuilder();
        body.AppendLine($"Branch: {branch.Text.Trim()} → {upstream.Text.Trim()}");
        body.AppendLine($"To merge: {Math.Max(0, ahead)} commits; new upstream: {Math.Max(0, behind)} commits");
        body.AppendLine();
        body.AppendLine("Commits:");
        body.AppendLine(log.Ok && log.Text.Trim().Length > 0 ? log.Text.TrimEnd() : "(no commits to merge)");
        body.AppendLine();
        body.AppendLine("Diffstat:");
        body.AppendLine(stat.Ok && stat.Text.Trim().Length > 0 ? stat.Text.TrimEnd() : "(no file changes)");
        SetOutput(body.ToString());
    }

    /// <summary>F1: per-repo recipes are the repository's git aliases (`.git/config` [alias]).</summary>
    [RelayCommand]
    private Task RunRecipe() => ShowOptionsPrompt(
        "Run Repository Recipe",
        "Repository recipes come from git aliases (`git config alias.*`); the selected one runs and refreshes.",
        () => SourceControlService.RunResult(_root, ["config", "--get-regexp", "^alias\\."], 5000)
            .Stdout.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("alias.", StringComparison.Ordinal))
            .Select(line => line["alias.".Length..].Split(' ', 2)[0])
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray(),
        name => RunAndRefresh([name]));

    // ── 行内操作（右键菜单）─────────────────────────────────────────────────────

    [RelayCommand]
    private Task StageFile(ChangeEntry? entry) =>
        entry is null || entry.GitPath.Length == 0
            ? Task.CompletedTask
            : RunAndRefresh(["add", "--", entry.GitPath]);

    [RelayCommand]
    private Task UnstageFile(ChangeEntry? entry) =>
        entry is null || entry.GitPath.Length == 0
            ? Task.CompletedTask
            : RunAndRefresh(["reset", "HEAD", "--", entry.GitPath]);

    [RelayCommand]
    private void DiscardFile(ChangeEntry? entry)
    {
        if (entry is null || entry.GitPath.Length == 0) return;
        var code = entry.GitCode;
        ShowConfirm("Discard Changes", $"Restore {entry.FileName} to HEAD; untracked files are deleted.",
            async () =>
            {
                if (entry.IsStaged)
                {
                    // Staged entry: reset index to HEAD; staged additions are cleaned from the worktree,
                    // other entries are restored to HEAD (index + worktree).
                    var reset = await GitAsync(["reset", "HEAD", "--", entry.GitPath]);
                    if (!reset.Ok) return;
                    await RunAndRefresh(code.Length > 0 && code[0] == 'A'
                        ? ["clean", "-f", "--", entry.GitPath]
                        : ["checkout", "HEAD", "--", entry.GitPath]);
                    return;
                }
                // Changes group: untracked files are deleted; tracked files restore to index.
                await RunAndRefresh(code == "??"
                    ? ["clean", "-f", "--", entry.GitPath]
                    : ["checkout", "--", entry.GitPath]);
            });
    }

    // ── 提示浮层 ────────────────────────────────────────────────────────────────

    private void ShowPrompt(
        string title,
        string hint,
        Func<string, string, Task> accept,
        string textLabel = "Name",
        string secondLabel = "",
        bool hasSecond = false,
        IReadOnlyList<string>? options = null)
    {
        PromptTitle = title;
        PromptHint = hint;
        PromptTextLabel = textLabel;
        PromptSecondLabel = secondLabel;
        PromptHasSecond = hasSecond;
        PromptText = "";
        PromptSecondText = "";
        PromptHasText = options is null;
        PromptAcceptText = "OK";
        _promptGen++;
        PromptLoading = false;
        PromptOptions.Clear();
        if (options is not null)
        {
            foreach (var option in options) PromptOptions.Add(option);
        }
        PromptHasOptions = PromptOptions.Count > 0;
        PromptSelection = PromptOptions.FirstOrDefault();
        if (!PromptHasText && !PromptHasOptions)
        {
            PromptHint = hint + "\n(no options)";
        }
        _promptAccept = accept;
        PromptOpen = true;
    }

    /// <summary>
    /// 选项型提示：浮层先开、候选在后台枚举（分支 / 远程 / 贮藏 / 标签），git 慢时 UI 不阻塞。
    /// 结果回来时按代次号丢弃已被取消 / 被新提示替换的那一次。
    /// </summary>
    private async Task ShowOptionsPrompt(string title, string hint, Func<string[]> load, Func<string, Task> accept)
    {
        ShowPrompt(title, hint, (option, _) => accept(option), options: Array.Empty<string>());
        var generation = _promptGen;
        PromptLoading = true;
        PromptHint = hint + "\nLoading candidates…";

        string[] options;
        try
        {
            options = await Task.Run(load);
        }
        catch (Exception ex)
        {
            options = [];
            if (generation == _promptGen) PromptHint = hint + "\nLoad failed: " + ex.Message;
        }

        if (generation != _promptGen || !PromptOpen) return;
        foreach (var option in options) PromptOptions.Add(option);
        PromptLoading = false;
        PromptHasOptions = PromptOptions.Count > 0;
        PromptSelection = PromptOptions.FirstOrDefault();
        PromptHint = PromptHasOptions ? hint : hint + "\n(no options)";
    }

    /// <summary>宿主发起的破坏性操作确认：复用本页提示浮层，避免再开一套确认 UI。</summary>
    public void Confirm(string title, string hint, Func<Task> accept) => ShowConfirm(title, hint, accept);

    private void ShowConfirm(string title, string hint, Func<Task> accept)
    {
        PromptTitle = title;
        PromptHint = hint;
        PromptHasText = false;
        PromptHasSecond = false;
        PromptHasOptions = false;
        _promptGen++;
        PromptLoading = false;
        PromptOptions.Clear();
        PromptSelection = null;
        PromptAcceptText = "Confirm";
        _promptAccept = (_, _) => accept();
        PromptOpen = true;
    }

    [RelayCommand]
    private async Task PromptAccept()
    {
        // 候选还在后台枚举：不执行，浮层留着等候选就位。
        if (PromptLoading) return;
        // 选项型提示（分支 / 远程 / 贮藏…）没有选中项时不执行，留在浮层里让用户继续选。
        if (PromptHasOptions && string.IsNullOrWhiteSpace(PromptSelection)) return;
        var accept = _promptAccept;
        var first = PromptHasOptions ? PromptSelection ?? "" : PromptText.Trim();
        var second = PromptSecondText.Trim();
        PromptOpen = false;
        _promptAccept = null;
        _promptGen++;
        if (accept is not null) await accept(first, second);
    }

    [RelayCommand]
    private void PromptCancel()
    {
        PromptOpen = false;
        _promptAccept = null;
        _promptGen++;
        PromptLoading = false;
    }

    // ── 列表 / 树 ───────────────────────────────────────────────────────────────

    private void ApplySort()
    {
        if (Changes.Count <= 1) return;
        var sorted = Changes.ToList();
        sorted.Sort(CompareEntries);
        var changed = false;
        for (var i = 0; i < sorted.Count; i++)
        {
            if (!ReferenceEquals(sorted[i], Changes[i]))
            {
                changed = true;
                break;
            }
        }
        if (!changed) return;
        Changes.ReplaceAll(sorted);
    }

    private static bool IsStagedColumn(char x) => x is 'A' or 'M' or 'D' or 'R' or 'C' or 'T';

    private static bool IsWorktreeColumn(char y) => y is 'A' or 'M' or 'D' or 'T' or 'U';

    private static bool IsConflict(string code) =>
        code == "DD" || code == "AA" || code == "UU" ||
        (code.Length == 2 && (code[0] == 'U' || code[1] == 'U'));

    private int CompareEntries(ChangeEntry a, ChangeEntry b)
    {
        if (a.IsStaged != b.IsStaged) return a.IsStaged ? -1 : 1;
        var primary = SortMode switch
        {
            "path" => string.Compare(a.DisplayPath, b.DisplayPath, StringComparison.OrdinalIgnoreCase),
            "status" => string.Compare(a.GitLetter, b.GitLetter, StringComparison.OrdinalIgnoreCase),
            _ => string.Compare(a.FileName, b.FileName, StringComparison.OrdinalIgnoreCase),
        };
        return primary != 0
            ? primary
            : string.Compare(a.DisplayPath, b.DisplayPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Rebuild both list and tree display rows (group headers + entries).</summary>
    private void RebuildRows()
    {
        RebuildFlat();
        RebuildTree();
        OnPropertyChanged(nameof(ShowChangesEmptyHint));
        OnPropertyChanged(nameof(ChangesEmptyText));
    }

    /// <summary>
    /// Changes 组始终在（VS Code 形态：0 条也显示标题与计数，标题下给空态说明）；
    /// Staged Changes 只在有暂存条目时出现，排在 Changes 之后。
    /// </summary>
    private void RebuildFlat()
    {
        var rows = new List<object>();
        var staged = Changes.Where(e => e.IsStaged).ToList();
        var unstaged = Changes.Where(e => !e.IsStaged).ToList();
        rows.Add(new SourceControlGroupRow(UnstagedGroupKey, UnstagedGroupTitle, unstaged.Count, _unstagedGroupOpen));
        if (_unstagedGroupOpen)
            foreach (var entry in unstaged) rows.Add(entry);
        if (staged.Count > 0)
        {
            rows.Add(new SourceControlGroupRow(StagedGroupKey, StagedGroupTitle, staged.Count, _stagedGroupOpen));
            if (_stagedGroupOpen)
                foreach (var entry in staged) rows.Add(entry);
        }
        FlatItems.ReplaceAll(rows);
    }

    /// <summary>
    /// Tree view: one directory tree per group (staged / changes), each headed by a collapsible group row.
    /// Default expand rule per group: single-child chains expand until the first branching directory.
    /// Emitting keeps the historical default (fold to first fork): A/B/C all changed shows only A/B/C.
    /// </summary>
    private void RebuildTree()
    {
        var rows = new List<SourceControlNode>();
        if (IsTreeView)
        {
            AddGroupTree(rows, UnstagedGroupKey, UnstagedGroupTitle, Changes.Where(e => !e.IsStaged).ToList(), _unstagedGroupOpen);
            var staged = Changes.Where(e => e.IsStaged).ToList();
            if (staged.Count > 0) AddGroupTree(rows, StagedGroupKey, StagedGroupTitle, staged, _stagedGroupOpen);
        }
        TreeRows.ReplaceAll(rows);
    }

    private void AddGroupTree(List<SourceControlNode> rows, string groupKey, string title, List<ChangeEntry> entries, bool open)
    {
        rows.Add(new SourceControlNode
        {
            Name = title,
            Path = groupKey,
            GroupKey = groupKey,
            Depth = 0,
            IsGroup = true,
            FileCount = entries.Count,
            IsExpanded = open,
        });
        if (!open) return;

        var root = new FolderNode("", "");
        foreach (var entry in entries)
        {
            var path = entry.TreePath.Replace(Path.DirectorySeparatorChar, '/');
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var folder = root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (!folder.Folders.TryGetValue(segments[i], out var child))
                {
                    child = new FolderNode(segments[i], folder.Path.Length == 0 ? segments[i] : folder.Path + "/" + segments[i]);
                    folder.Folders[segments[i]] = child;
                }
                folder = child;
            }
            folder.Files.Add(entry);
        }

        Emit(root, 1, Children(root) > 1);

        static int Children(FolderNode dir) => dir.Folders.Count + dir.Files.Count;

        void Emit(FolderNode dir, int depth, bool stopped)
        {
            foreach (var child in dir.Folders.Values)
            {
                var expanded = _folderOpen.TryGetValue(FolderKey(groupKey, child.Path), out var isOpen) ? isOpen : !stopped;
                rows.Add(new SourceControlNode
                {
                    Name = child.Name,
                    Path = child.Path,
                    GroupKey = groupKey,
                    Depth = depth,
                    IsFolder = true,
                    FileCount = Count(child),
                    IsExpanded = expanded,
                });
                if (expanded) Emit(child, depth + 1, stopped || Children(child) > 1);
            }
            foreach (var file in dir.Files.OrderBy(f => f, Comparer<ChangeEntry>.Create(CompareEntries)))
            {
                rows.Add(new SourceControlNode
                {
                    Name = file.FileName,
                    Path = file.DisplayPath,
                    GroupKey = groupKey,
                    Depth = depth,
                    Entry = file,
                });
            }
        }

        static int Count(FolderNode dir)
        {
            var total = dir.Files.Count;
            foreach (var child in dir.Folders.Values) total += Count(child);
            return total;
        }
    }

    private sealed class FolderNode(string name, string path)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public SortedDictionary<string, FolderNode> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<ChangeEntry> Files { get; } = [];
    }
}
