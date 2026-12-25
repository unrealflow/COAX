using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>PF2: one row of the virtualized commit graph.</summary>
public sealed record CommitGraphRow(int Index, string Text)
{
    public string IndexText => (Index + 1).ToString();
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
    private readonly string _root;
    private readonly SemaphoreSlim _gitGate = new(1, 1);
    private readonly HashSet<ChangeEntry> _diffLoading = [];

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

    /// <summary>Group expand state; kept across refreshes.</summary>
    private bool _stagedGroupOpen = true;
    private bool _unstagedGroupOpen = true;

    private Func<string, string, Task>? _promptAccept;

    /// <summary>提示浮层的代次：后台枚举回来时比对，丢弃已被取消 / 被新提示替换的结果。</summary>
    private int _promptGen;

    public SourceControlViewModel(string root) => _root = root;

    /// <summary>本页对应的工作区根目录（探针与外部工具定位仓库用）。</summary>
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
        CommitGraphVisible = false;
        _diffLoading.Clear();
        _loaded = false;
        _refreshDeferred = false;
        OnPropertyChanged(nameof(HasCommitGraph));
    }

    public ObservableCollection<ChangeEntry> Changes { get; } = [];

    /// <summary>List-view rows: SourceControlGroupRow headers followed by ChangeEntry rows.</summary>
    public ObservableCollection<object> FlatItems { get; } = [];

    /// <summary>树视图的扁平行序列（目录 + 文件，按层级缩进）。</summary>
    public ObservableCollection<SourceControlNode> TreeRows { get; } = [];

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

    public bool ShowFlat => HasChanges && !IsTreeView;

    public bool ShowTree => HasChanges && IsTreeView;

    public string ViewToggleTip => IsTreeView ? "View as List" : "View as Tree";

    /// <summary>「查看与排序」菜单里的形态项：当前是树就显示「以列表形式查看」。</summary>
    public string ViewAsListHeader => IsTreeView ? "View as List" : "View as Tree";

    public bool SortByName => SortMode == "name";

    public bool SortByPath => SortMode == "path";

    public bool SortByStatus => SortMode == "status";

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

        Changes.Clear();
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
                Changes.Add(entry);
            }
            if (worktree)
            {
                var entry = ChangeEntry.Pending(full, code, folder, relative, staged: false);
                if (snapshot.WorktreeStats.TryGetValue(change.RelativePath, out var stat))
                    entry.ApplyStat(stat.Added, stat.Removed);
                Changes.Add(entry);
            }
        }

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
    public ObservableCollection<CommitGraphRow> CommitGraphRows { get; } = [];

    [ObservableProperty]
    private bool _commitGraphVisible;

    [ObservableProperty]
    private string _commitGraphTitle = "Commit Graph";

    public bool HasCommitGraph => CommitGraphRows.Count > 0;

    [RelayCommand]
    private void CloseCommitGraph()
    {
        CommitGraphVisible = false;
        CommitGraphRows.Clear();
        OnPropertyChanged(nameof(HasCommitGraph));
    }

    private void FillCommitGraph(string text, string title)
    {
        CommitGraphRows.Clear();
        var index = 0;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
            CommitGraphRows.Add(new CommitGraphRow(index++, line));
        CommitGraphTitle = $"{title} ({CommitGraphRows.Count} lines, virtualized)";
        CommitGraphVisible = true;
        OnPropertyChanged(nameof(HasCommitGraph));
        StartTrace.Mark($"scm.commitgraph rows={CommitGraphRows.Count}");
    }

    [RelayCommand]
    private async Task ShowCommitGraph()
    {
        var result = await GitAsync(["log", "--graph", "--oneline", "--decorate", "--all", "-n", "200"]);
        if (result.Ok) FillCommitGraph(result.Text, "Commit Graph");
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
        Changes.Clear();
        foreach (var entry in sorted) Changes.Add(entry);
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
    }

    private void RebuildFlat()
    {
        FlatItems.Clear();
        if (Changes.Count == 0) return;
        var staged = Changes.Where(e => e.IsStaged).ToList();
        var unstaged = Changes.Where(e => !e.IsStaged).ToList();
        if (staged.Count > 0)
        {
            FlatItems.Add(new SourceControlGroupRow(StagedGroupKey, StagedGroupTitle, staged.Count, _stagedGroupOpen));
            if (_stagedGroupOpen)
                foreach (var entry in staged) FlatItems.Add(entry);
        }
        if (unstaged.Count > 0)
        {
            FlatItems.Add(new SourceControlGroupRow(UnstagedGroupKey, UnstagedGroupTitle, unstaged.Count, _unstagedGroupOpen));
            if (_unstagedGroupOpen)
                foreach (var entry in unstaged) FlatItems.Add(entry);
        }
    }

    /// <summary>
    /// Tree view: one directory tree per group (staged / changes), each headed by a collapsible group row.
    /// Default expand rule per group: single-child chains expand until the first branching directory.
    /// Emitting keeps the historical default (fold to first fork): A/B/C all changed shows only A/B/C.
    /// </summary>
    private void RebuildTree()
    {
        TreeRows.Clear();
        if (!IsTreeView || Changes.Count == 0) return;
        AddGroupTree(StagedGroupKey, StagedGroupTitle, Changes.Where(e => e.IsStaged).ToList(), _stagedGroupOpen);
        AddGroupTree(UnstagedGroupKey, UnstagedGroupTitle, Changes.Where(e => !e.IsStaged).ToList(), _unstagedGroupOpen);
    }

    private void AddGroupTree(string groupKey, string title, List<ChangeEntry> entries, bool open)
    {
        if (entries.Count == 0) return;
        TreeRows.Add(new SourceControlNode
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

        var rows = new List<SourceControlNode>();
        Emit(root, 1, Children(root) > 1);
        foreach (var row in rows) TreeRows.Add(row);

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
