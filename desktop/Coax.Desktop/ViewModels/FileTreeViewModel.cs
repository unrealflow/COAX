using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.ViewModels;

/// <summary>文件树的一行（扁平化模型，Depth 负责缩进，展开/折叠重排可见行）。</summary>
public partial class FileTreeNode : ObservableObject
{
    public FileTreeNode(string name, string fullPath, bool isDir, int depth, bool isRoot = false)
    {
        Name = name;
        FullPath = fullPath;
        IsDir = isDir;
        Depth = depth;
        IsRoot = isRoot;
    }

    public string Name { get; private set; }

    public string FullPath { get; private set; }

    /// <summary>Back reference used by node-scoped commands (right-click menu wiring).</summary>
    public FileTreeViewModel? Owner { get; set; }

    /// <summary>Rename on disk done: update display pair and icon categories.</summary>
    public void CommitName(string newFullPath, string newName)
    {
        FullPath = newFullPath;
        Name = newName;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(FullPath));
        NotifyIconCategory();
    }

    /// <summary>VS Code 开新文件/文件夹时，在行名处内联输入；占位提交后才落盘。</summary>
    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private string _editName = "";

    /// <summary>编辑语义：keyword-create-dir / keyword-create-file / rename。</summary>
    public string EditMode { get; set; } = "rename";

    public bool IsPlaceholder => EditMode is "create-dir" or "create-file";

    public bool IsDir { get; }

    public int Depth { get; }

    public bool IsRoot { get; }

    /// <summary>懒加载的子项（目录展开时填充；文件恒为空）。</summary>
    public ObservableCollection<FileTreeNode> Children { get; } = [];

    /// <summary>相对工作区根（Git 状态查询用）。</summary>
    public string? RelPath { get; set; }

    /// <summary>
    /// Git 状态码：文件行是 porcelain 双字符码（M / ?? / A…），目录行是子孙聚合后的规范码
    /// （M / U / D / C）。空串表示无变化。派生属性一并通知，样式类才能跟着变。
    /// </summary>
    public string GitCode
    {
        get => _gitCode;
        set
        {
            var next = value ?? "";
            if (string.Equals(_gitCode, next, StringComparison.Ordinal)) return;
            _gitCode = next;
            var (letter, tone) = GitDecoration.Of(next);
            GitLetter = letter;
            GitTone = tone;
            OnPropertyChanged(nameof(GitCode));
            OnPropertyChanged(nameof(HasStatus));
            OnPropertyChanged(nameof(ShowGitBadge));
            OnPropertyChanged(nameof(GitLetter));
            OnPropertyChanged(nameof(GitTone));
            OnPropertyChanged(nameof(IsGitModified));
            OnPropertyChanged(nameof(IsGitAdded));
            OnPropertyChanged(nameof(IsGitDeleted));
            OnPropertyChanged(nameof(IsGitConflict));
        }
    }
    private string _gitCode = "";

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _childrenLoaded;

    public bool HasStatus => _gitCode.Length > 0;

    /// <summary>行尾单字母徽章（VS Code 口径：M/A/D/U/C）；目录行不带字母，只按子孙聚合着色。</summary>
    public string GitLetter { get; private set; } = "";

    /// <summary>语义色档：modified / added / deleted / conflict；样式类按它着色。</summary>
    public string GitTone { get; private set; } = "";

    /// <summary>徽章只挂在文件行：目录行按子孙聚合着色（对标 VS Code explorer 的目录表现）。</summary>
    public bool ShowGitBadge => !IsDir && HasStatus;

    public bool IsGitModified => GitTone == GitDecoration.Modified;
    public bool IsGitAdded => GitTone == GitDecoration.Added;
    public bool IsGitDeleted => GitTone == GitDecoration.Deleted;
    public bool IsGitConflict => GitTone == GitDecoration.Conflict;

    public bool IsFile => !IsDir;

    // VS Code Seti 风格的类别图标（先用类别布尔属性 + 样式着色，避免引入 per-file 图标资产）。
    private static readonly HashSet<string> CodeExts = new(StringComparer.Ordinal)
    {
        ".cs", ".ts", ".tsx", ".js", ".jsx", ".py", ".rs", ".go", ".java", ".kt", ".cpp", ".cc", ".cxx",
        ".h", ".hpp", ".c", ".m", ".swift", ".php", ".rb", ".lua", ".pl", ".r", ".sql", ".hs", ".ex", ".zig",
    };
    private static readonly HashSet<string> CfgExts = new(StringComparer.Ordinal)
    {
        ".json", ".json5", ".jsonc", ".yaml", ".yml", ".toml", ".xml", ".ini", ".cfg", ".conf", ".env", ".props", ".editorconfig",
    };
    private static readonly HashSet<string> ScriptExts = new(StringComparer.Ordinal)
    { ".ps1", ".psm1", ".bat", ".cmd", ".sh", ".bash", ".zsh", ".fish", ".nu" };
    private static readonly HashSet<string> DocExts = new(StringComparer.Ordinal)
    { ".md", ".mdx", ".txt", ".rtf", ".rst", ".adoc" };
    private static readonly HashSet<string> ImgExts = new(StringComparer.Ordinal)
    { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".ico", ".bmp", ".tiff" };
    private static readonly HashSet<string> ProjExts = new(StringComparer.Ordinal)
    { ".sln", ".slnx", ".csproj", ".fsproj", ".vbproj", ".vcxproj", ".uproject", ".props", ".targets", ".cake" };

    public string Ext => System.IO.Path.GetExtension(Name).ToLowerInvariant();
    public bool IsIconCode => CodeExts.Contains(Ext);
    public bool IsIconCfg => CfgExts.Contains(Ext);
    public bool IsIconScript => ScriptExts.Contains(Ext);
    public bool IsIconDoc => DocExts.Contains(Ext);
    public bool IsIconImg => ImgExts.Contains(Ext);
    public bool IsIconProj => ProjExts.Contains(Ext) && !IsIconCfg;

    private void NotifyIconCategory()
    {
        OnPropertyChanged(nameof(Ext));
        OnPropertyChanged(nameof(IsIconCode));
        OnPropertyChanged(nameof(IsIconCfg));
        OnPropertyChanged(nameof(IsIconScript));
        OnPropertyChanged(nameof(IsIconDoc));
        OnPropertyChanged(nameof(IsIconImg));
        OnPropertyChanged(nameof(IsIconProj));
    }

    /// <summary>缩进宽度（Depth × 14px）。</summary>
    public double Indent => Depth * 14.0;

    /// <summary>Physical parent row for rescans after create/rename/delete.</summary>
    public FileTreeNode? Parent { get; set; }

    [RelayCommand]
    private void MenuNewFile() { Owner?.BeginNew(this, "create-file"); }
    [RelayCommand]
    private void MenuNewFolder() { Owner?.BeginNew(this, "create-dir"); }
    [RelayCommand]
    private void MenuRename() { Owner?.BeginRename(this); }
    [RelayCommand]
    private void MenuDelete() { Owner?.DeleteRecycle(this); }
    [RelayCommand]
    private void MenuCopyPath() { Owner?.CopyPathOf(this); }
    [RelayCommand]
    private void MenuCopyRel() { Owner?.CopyRelPathOf(this); }
    [RelayCommand]
    private void MenuExplorer() { Owner?.RevealInExplorerOf(this); }

    /// <summary>把这条路径作为 <c>@相对路径</c> 引用插进对话草稿（不自动发送）。</summary>
    [RelayCommand]
    private void MenuAddToChat() { Owner?.RequestAddToChat(this); }
    [RelayCommand]
    private void EditCommit() { Owner?.CommitEdit(this); }
    [RelayCommand]
    private void EditCancel() { Owner?.CancelEdit(this); }
}

/// <summary>
/// 文件树的可见行集合：展开/折叠/筛选整表重排只发一次 Reset 通知；内容未变时连 Reset 都不发，
/// 避免面包屑定位、折叠已折叠目录这类空操作白重建可见容器。
/// </summary>
public sealed class FileTreeRows : BulkObservableCollection<FileTreeNode>;

/// <summary>
/// 资源管理器：工作区根下的懒加载文件树，行带 Git 状态标记（对标 ZCode workspace-file-tree）。
/// 展开/折叠维护一个扁平 <see cref="Rows"/>，可用单个 ItemsControl 渲染，缩进由 Depth 决定。
/// </summary>
public partial class FileTreeViewModel : ObservableObject, IPaneFreezable
{
    // 目录不再按名字过滤：sessions-export、node_modules、bin/obj 等都会显示。
    // 树是懒加载的，根目录只枚举一层；重目录的枚举成本由用户展开时触发。

    /// <summary>D4：非活动工作区冻结——git 状态读取只置脏，切回来补一次。</summary>
    private bool _frozen;
    private bool _gitDeferred;

    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (!value && _gitDeferred)
            {
                _gitDeferred = false;
                _ = RefreshGitStatusAsync();
            }
        }
    }

    /// <summary>PF1: drop the expanded tree; the workspace rebuilds the panel on next access.</summary>
    public void ReleaseResources()
    {
        _rootNode = null;
        Rows.Clear();
        Crumbs.Clear();
        _gitDeferred = false;
    }

    /// <summary>忽略的文件名。</summary>
    private static readonly HashSet<string> IgnoreFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", "Thumbs.db", "package-lock.json", "yarn.lock", "pnpm-lock.yaml",
    };

    /// <summary>筛选扫描跳过的目录：VCS 元数据与依赖 / 构建产物会把扫描预算先吃光。</summary>
    private static readonly HashSet<string> SkipSearchDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "bin", "obj",
    };

    private readonly string _root;

    /// <summary>UI 调度缝：过滤防抖的落地走这里（单测注入同步实现，不依赖 UI 循环）。</summary>
    private readonly IUiDispatcher _ui;

    /// <summary>树根节点：筛选结果态会把 Rows 换成扁平命中列表，重排可见行时靠它定位。</summary>
    private FileTreeNode? _rootNode;

    public FileTreeViewModel(string root, IUiDispatcher? ui = null)
    {
        _root = root;
        _ui = ui ?? UiDefaults.Ui;
        Rows = [];
    }

    public FileTreeRows Rows { get; }

    public string Root => _root;

    /// <summary>双击文件打开（发给 FileViewer）。</summary>
    public event Action<string>? FileOpened;

    /// <summary>
    /// 右键「添加到对话」：把该路径作为引用插进输入卡（dsh 0.2.3-alpha.1「添加到对话」）。
    /// 只插引用、聚焦输入卡，不自动发送 —— 用户还能继续补话。
    /// </summary>
    public event Action<string>? AddToChatRequested;

    internal void RequestAddToChat(FileTreeNode node) => AddToChatRequested?.Invoke(node.FullPath);

    /// <summary>刷新后由宿主刷新 Git 状态。</summary>
    public event Action? Refreshed;

    [ObservableProperty]
    private bool _loaded;

    [ObservableProperty]
    private string _statusLine = "";

    /// <summary>
    /// 资源管理器筛选框（VS Code explorer 的 filter）：非空时把树换成扁平的文件命中列表，
    /// 匹配范围为相对路径；清空后回到展开树。搜索在后台线程跑，代数号丢弃过期结果。
    /// </summary>
    [ObservableProperty]
    private string _filter = "";

    /// <summary>当前处于筛选结果态（此时 Rows 是扁平列表而非树）。</summary>
    [ObservableProperty]
    private bool _filtering;

    private int _filterGeneration;

    /// <summary>过滤输入防抖：每次按键都会枚举整棵目录（最多 60 000 文件），停顿后再扫。</summary>
    private int _filterSchedule;

    private System.Threading.Timer? _filterTimer;

    partial void OnFilterChanged(string value)
    {
        var token = ++_filterSchedule;
        _filterTimer?.Dispose();
        _filterTimer = null;
        if (value.Length == 0)
        {
            ApplyFilter();
            return;
        }
        _filterTimer = new System.Threading.Timer(_ => _ui.Post(() =>
        {
            if (token != _filterSchedule) return;
            ApplyFilter();
        }), null, 140, System.Threading.Timeout.Infinite);
    }

    private async void ApplyFilter()
    {
        try
        {
            var query = (Filter ?? "").Trim();
            var generation = ++_filterGeneration;
            if (query.Length == 0)
            {
                Filtering = false;
                RebuildVisible();
                return;
            }

            Filtering = true;
            var root = _root;
            List<(string Path, string Rel)> hits;
            try
            {
                hits = await Task.Run(() => SearchFiles(root, query)).ConfigureAwait(true);
            }
            catch (Exception)
            {
                hits = [];
            }
            if (generation != _filterGeneration) return;

            var hitRows = new List<FileTreeNode>(hits.Count);
            foreach (var (path, rel) in hits)
            {
                var node = new FileTreeNode(Path.GetFileName(path), path, false, 0) { RelPath = rel, Owner = this };
                node.Parent = null;
                hitRows.Add(node);
            }
            Rows.ReplaceAll(hitRows);
            // 筛选结果是全新的节点：把最近一次 git 结果补上，否则筛选视图里所有行都没有装饰。
            ApplyGitStatus(_gitStatus);
            // 还没读过 git（首次就输入筛选）：补一次后台读取，结果回来会落到当前这批命中行上。
            if (_gitStatus.Count == 0) _ = RefreshGitStatusAsync();
            Crumbs.Clear();
            SelectedNode = null;
            Loaded = true;
            StatusLine = hits.Count == 0 ? $"No matches: {query}" : $"Filtered {hits.Count} files ({query})";
        }
        catch (Exception ex)
        {
            Filtering = false;
            UiEventHandler.Report("filetree.filter", ex);
        }
    }

    /// <summary>按相对路径包含匹配文件；扫描全部目录，命中数设上限。</summary>
    private static List<(string Path, string Rel)> SearchFilesRemote(string root, string query)
    {
        const int maxHits = 300;
        var hits = new List<(string Path, string Rel, int Score)>();
        foreach (var rel in RemoteFs.WalkFilesCached(root, 60000))
        {
            var name = Path.GetFileName(rel);
            if (IgnoreFiles.Contains(name)) continue;
            var score = FuzzyMatcher.Score(rel, query);
            if (score <= 0) continue;
            hits.Add((Path.Combine(root, rel.Replace('/', '\\')), rel, score));
            if (hits.Count >= maxHits * 8) break;
        }
        hits.Sort((a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase);
        });
        if (hits.Count > maxHits) hits.RemoveRange(maxHits, hits.Count - maxHits);
        return hits.Select(h => (h.Path, h.Rel)).ToList();
    }

    private static List<(string Path, string Rel)> SearchFiles(string root, string query)
    {
        if (RemoteFs.IsRemote) return SearchFilesRemote(root, query);
        // 广度优先：根 / 浅层目录先扫，深目录不抢扫描预算（docs、TestSpace 这类大目录会在浅层命中之后）。
        const int maxScan = 60000;
        const int maxHits = 300;
        // 先按子串 / 模糊子序列收候选（比命中上限多收一倍），再按分数截断：
        // 单纯「先到先得」会让模糊命中永远排在字母序前面，快速打开也拿不到最相关的那一批。
        var hits = new List<(string Path, string Rel, int Score)>();
        var pending = new Queue<string>();
        pending.Enqueue(root);
        var scanned = 0;
        while (pending.Count > 0 && hits.Count < maxHits * 2 && scanned < maxScan)
        {
            var dir = pending.Dequeue();
            IEnumerable<string> subDirs;
            IEnumerable<string> files;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
                files = Directory.EnumerateFiles(dir);
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var file in files)
            {
                scanned++;
                var name = Path.GetFileName(file);
                if (IgnoreFiles.Contains(name)) continue;
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                var score = FuzzyMatcher.Score(rel, query);
                if (score <= 0) continue;
                hits.Add((file, rel, score));
                if (hits.Count >= maxHits * 2) break;
            }
            foreach (var sub in subDirs)
            {
                var leaf = Path.GetFileName(sub);
                // 点目录（.git / .tmp / .vscode …）在筛选里一律不进：它们只装工具链产物。
                if (leaf.StartsWith('.') || SkipSearchDirs.Contains(leaf)) continue;
                pending.Enqueue(sub);
            }
        }
        hits.Sort((a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase);
        });
        if (hits.Count > maxHits) hits.RemoveRange(maxHits, hits.Count - maxHits);
        return hits.Select(h => (h.Path, h.Rel)).ToList();
    }

    /// <summary>Keyboard target for F2 / Delete / Shift+F10; set when a row is clicked or toggled.</summary>
    [ObservableProperty]
    private FileTreeNode? _selectedNode;

    /// <summary>
    /// 右键菜单的目标行。菜单本身只有一份（挂在文件树宿主上），
    /// 命令通过 <c>ContextRow.*Command</c> 取到当前行；未命中行时为 null，菜单项自动禁用。
    /// </summary>
    [ObservableProperty]
    private FileTreeNode? _contextRow;

    private FileTreeNode? _lastSelected;

    partial void OnSelectedNodeChanged(FileTreeNode? value)
    {
        if (_lastSelected is not null) _lastSelected.IsSelected = false;
        _lastSelected = value;
        if (value is not null) value.IsSelected = true;
        UpdateCrumbs();
    }

    /// <summary>树顶面包屑（根 → 选中节点链），由 <see cref="OnSelectedNodeChanged"/> 与 RebuildVisible 维护。</summary>
    public ObservableCollection<FileTreeCrumb> Crumbs { get; } = [];

    [RelayCommand]
    private void Refresh()
    {
        LoadRoots();
        Refreshed?.Invoke();
    }

    public void LoadRoots()
    {
        Rows.Clear();
        if (!RemoteFs.DirectoryExists(_root))
        {
            StatusLine = "Workspace folder does not exist";
            return;
        }
        var rootNode = new FileTreeNode(Path.GetFileName(_root), _root, true, 0, isRoot: true)
        {
            RelPath = "",
            Owner = this,
        };
        _rootNode = rootNode;
        Rows.Add(rootNode);
        Expand(rootNode);
        StatusLine = Path.GetFullPath(_root);
        Loaded = true;
        _ = RefreshGitStatusAsync();
        UpdateCrumbs();
        if (Filter.Length > 0) ApplyFilter();
    }

    /// <summary>
    /// git status 移出 UI 线程：<see cref="GitStatusService.Read"/> 最多等 4 秒，
    /// 在 UI 线程上跑会卡住整窗（打开文件面板时的顿挫来源之一）。带代数号丢弃过期结果。
    /// U-04：非事件处理器改为返回 <see cref="Task"/>，异常在内部观察并记录。
    /// </summary>
    public async Task RefreshGitStatusAsync()
    {
        if (_frozen)
        {
            _gitDeferred = true;
            return;
        }
        var generation = ++_gitGeneration;
        var root = _root;
        try
        {
            var map = await Task.Run(() => GitStatusService.Read(root)).ConfigureAwait(true);
            if (generation != _gitGeneration) return;
            ApplyGitStatus(map);
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("filetree.git-status", ex);
        }
    }

    private int _gitGeneration;

    [RelayCommand]
    private void Activate(FileTreeNode? node)
    {
        if (node is null) return;
        SelectedNode = node;
        if (node.IsDir) ToggleExpand(node);
        else OpenPath(node);
    }

    [RelayCommand]
    private void ToggleExpand(FileTreeNode? node)
    {
        if (node is null || !node.IsDir) return;
        SelectedNode = node;
        if (node.IsExpanded)
        {
            node.IsExpanded = false;
            RebuildVisible();
        }
        else
        {
            Expand(node);
        }
    }

    [RelayCommand]
    private void OpenPath(FileTreeNode? node)
    {
        if (node is null || node.IsDir) return;
        FileOpened?.Invoke(node.FullPath);
    }

    /// <summary>展开节点（懒加载子目录），并保持展开态重排可见行。</summary>
    private async void Expand(FileTreeNode node)
    {
        if (node.IsLoading) return;
        node.IsLoading = true;
        try
        {
            if (!node.ChildrenLoaded)
            {
                // 大目录（node_modules 级）的枚举与属性读挪到后台，回来再一次性建节点。
                var path = node.FullPath;
                try
                {
                    var entries = await Task.Run(() => ReadChildPaths(path)).ConfigureAwait(true);
                    ApplyChildren(node, entries);
                }
                catch (Exception ex)
                {
                    node.Children.Add(new FileTreeNode("(read failed: " + ex.Message + ")", path, false, node.Depth + 1));
                }
                node.ChildrenLoaded = true;
            }
            node.IsExpanded = true;
            RebuildVisible();
            // 懒加载出来的子行还没见过 status：复用最近一次结果补装饰（展开大目录不必再跑一次 git）。
            ApplyGitStatus(_gitStatus);
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("filetree.expand", ex);
        }
        finally
        {
            node.IsLoading = false;
            // 目录装载是异步的：先前落空的定位请求在这一层装好后重试一次（文件面板「定位到文件」）。
            if (_pendingReveal is { } pending && RevealAndSelect(pending)) _pendingReveal = null;
        }
    }

    private sealed record ChildEntries(string[] Dirs, string[] Files);

    /// <summary>只读目录（可在后台线程调用）：全部子目录与文件，均已排序。</summary>
    private ChildEntries ReadChildPaths(string path)
    {
        var dirs = new List<string>();
        var files = new List<string>();
        if (RemoteFs.ListDirectory(path) is { } remoteEntries)
        {
            foreach (var entry in remoteEntries)
            {
                var full = Path.Combine(path, entry.Name);
                if (entry.IsDir) dirs.Add(full);
                else if (!entry.Hidden && !IgnoreFiles.Contains(entry.Name)) files.Add(full);
            }
        }
        else
        {
            foreach (var dir in Directory.EnumerateDirectories(path)) dirs.Add(dir);
            foreach (var info in new DirectoryInfo(path).EnumerateFiles())
            {
                if (IgnoreFiles.Contains(info.Name)) continue;
                if ((info.Attributes & FileAttributes.Hidden) != 0) continue;
                files.Add(info.FullName);
            }
        }

        dirs.Sort(StringComparer.OrdinalIgnoreCase);
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return new ChildEntries([.. dirs], [.. files]);
    }

    /// <summary>UI 线程：把枚举结果灌进节点集合（一次布局）。</summary>
    private void ApplyChildren(FileTreeNode node, ChildEntries entries)
    {
        node.Children.Clear();
        foreach (var dir in entries.Dirs)
        {
            var child = new FileTreeNode(Path.GetFileName(dir), dir, true, node.Depth + 1) { RelPath = RelOf(dir) };
            child.Owner = this;
            child.Parent = node;
            node.Children.Add(child);
        }
        foreach (var file in entries.Files)
        {
            var child = new FileTreeNode(Path.GetFileName(file), file, false, node.Depth + 1) { RelPath = RelOf(file) };
            child.Owner = this;
            child.Parent = node;
            node.Children.Add(child);
        }
    }

    private void LoadChildren(FileTreeNode node)
    {
        try
        {
            ApplyChildren(node, ReadChildPaths(node.FullPath));
        }
        catch (Exception ex)
        {
            node.Children.Add(new FileTreeNode("(read failed: " + ex.Message + ")", node.FullPath, false, node.Depth + 1));
        }
    }


    private string RelOf(string path)
    {
        var rel = Path.GetRelativePath(_root, path).Replace('\\', '/');
        return rel == "." ? "" : rel;
    }

    /// <summary>按「根 → 展开目录 → 文件」DFS 重建可见行；同时上溯给目录聚合 Git 状态。</summary>
    private void RebuildVisible()
    {
        // 筛选结果态由 ApplyFilter 独占 Rows：后台展开回调晚到也不能把树写回去。
        if (Filtering) return;
        // 筛选结果态下 Rows 是扁平命中列表（可能为空），根节点从 _rootNode 取：
        // 否则「筛选 0 命中后清空筛选」会把整棵树留在空白。
        var root = _rootNode;
        if (root is null || !root.ChildrenLoaded)
        {
            Crumbs.Clear();
            return;
        }
        var next = new List<FileTreeNode>();
        Walk(root, next);
        // 原地替换（保持绑定集合引用）：一次 Reset 落定整表。
        Rows.ReplaceAll(next);
        UpdateCrumbs();
    }

    /// <summary>重算 Crumbs：SelectedNode 的 Parent 链；删除/折叠后裁到仍可见的前缀。</summary>
    public void UpdateCrumbs()
    {
        if (Filtering) return; // 筛选结果是扁平列表，没有可展示的目录链
        var chain = new List<FileTreeNode>();
        var n = SelectedNode;
        while (n is not null)
        {
            chain.Insert(0, n);
            n = n.Parent;
        }
        // 后台展开回调可能在其他线程原地改 Rows（测试无 UI 同步上下文时），先取快照再枚举。
        var rows = Rows.ToList();
        if (rows.Count > 0)
        {
            var root = rows[0];
            var visible = new HashSet<FileTreeNode>(rows);
            chain = chain.Where(c => c == root || visible.Contains(c)).ToList();
            if (chain.Count == 0 || chain[0] != root) chain.Insert(0, root);
        }
        else
        {
            chain.Clear();
        }
        Crumbs.Clear();
        for (var i = 0; i < chain.Count; i++)
        {
            Crumbs.Add(new FileTreeCrumb(chain[i].Name, chain[i].FullPath, chain[i].IsDir, i == chain.Count - 1)
            {
                OwnerRef = this,
            });
        }
    }

    [RelayCommand]
    private void NavigateCrumb(FileTreeCrumb? crumb)
    {
        if (crumb is not null) NavigateTo(crumb.FullPath);
    }

    /// <summary>单击面包屑：定位该目录/文件行并展开其父链（VS Code explorer breadcrumb 行为）。</summary>
    public void NavigateTo(string fullPath)
    {
        var node = Rows.FirstOrDefault(r => string.Equals(r.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (node is null)
        {
            Reveal(RelOf(fullPath), selectFile: false);
            node = Rows.FirstOrDefault(r => string.Equals(r.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        }
        if (node is null) return;
        SelectedNode = node;
        if (node.IsDir && !node.IsExpanded) Expand(node);
    }

    private void Walk(FileTreeNode node, List<FileTreeNode> output)
    {
        output.Add(node);
        if (!node.IsDir || !node.IsExpanded) return;
        foreach (var child in node.Children)
        {
            if (child.IsDir && child.IsExpanded)
            {
                Walk(child, output);
            }
            else
            {
                output.Add(child);
            }
        }
    }

    /// <summary>
    /// 最近一次 git status 结果（相对路径 → porcelain 码）。筛选态新建的行直接复用它，
    /// 不必为每一次输入再跑一次 git。
    /// </summary>
    private IReadOnlyDictionary<string, string> _gitStatus =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>把 git status 结果刷到行上：文件行按相对路径匹配，目录行聚合子孙状态。</summary>
    public void ApplyGitStatus(IReadOnlyDictionary<string, string> statusByPath)
    {
        _gitStatus = statusByPath;
        foreach (var row in Rows)
        {
            row.GitCode = row.RelPath is { } rel && statusByPath.TryGetValue(rel, out var code) ? code : "";
        }
        // 目录聚合：先建「相对路径 → 可见目录行」索引，再让每条变更路径沿父路径上溯一次。
        // 走变更表（而非可见行）是为了让折叠目录里的未跟踪文件也能照亮父层级 —— 那些子行还没枚举。
        // 成本是 变更数 × 深度，与可见行数无关，也不做全表 StartsWith（12.8× 聚合优化保持不变）。
        if (Rows.Count == 0) return;
        var dirs = new Dictionary<string, FileTreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows)
        {
            if (row.IsDir && !row.IsRoot && row.RelPath is { Length: > 0 } rel) dirs[rel] = row;
        }
        if (dirs.Count == 0) return; // 筛选结果态是扁平文件列表，没有目录要聚合
        foreach (var (path, code) in statusByPath)
        {
            var tone = GitDecoration.Of(code).Tone;
            var rank = GitDecoration.Rank(tone);
            if (rank == 0) continue;
            var canonical = GitDecoration.Canonical(tone);
            var child = path;
            var slash = child.LastIndexOf('/');
            while (slash > 0)
            {
                var parent = child[..slash];
                // 只认整段父路径：`src` 不会因 `src2/x` 被点亮（旧实现的 "src/" 前缀同理）。
                if (dirs.TryGetValue(parent, out var dir) && GitDecoration.Rank(dir.GitTone) < rank)
                    dir.GitCode = canonical;
                child = parent;
                slash = child.LastIndexOf('/');
            }
        }
    }

    // ===== VS Code 化的树内创建/重命名/删除/复制（S1 批次） =====
    public event Action<string>? RequestClipboardText;

    /// <summary>占位/重命名进入内联编辑后触发，宿主据此 focus 编辑框并全选。</summary>
    public event Action<FileTreeNode>? InlineEditRequested;

    /// <summary>在 anchor（目录用其自身，文件用其父目录）下创建占位节点并进入内联编辑。</summary>
    public void BeginNew(FileTreeNode? anchor, string mode)
    {
        if (anchor is null || Rows.Count == 0) return;
        CancelAnyEdit();
        var parent = anchor.IsDir ? anchor : (anchor.Parent ?? Rows[0]);
        if (!parent.IsRoot) parent.IsExpanded = true;
        if (!parent.ChildrenLoaded) LoadChildren(parent);
        parent.ChildrenLoaded = true;
        parent.IsExpanded = true;
        var ph = new FileTreeNode("~", Path.Combine(parent.FullPath, "~"), mode == "create-dir", parent.Depth + 1)
        {
            Owner = this,
            Parent = parent,
            EditMode = mode,
            EditName = "",
            IsEditing = true,
        };
        var firstNonDir = parent.Children.FirstOrDefault(c => !c.IsDir);
        int insertAt = mode == "create-dir" && firstNonDir is not null
            ? parent.Children.IndexOf(firstNonDir)
            : parent.Children.Count;
        parent.Children.Insert(insertAt, ph);
        RebuildVisible();
        InlineEditRequested?.Invoke(ph);
    }

    public void BeginRename(FileTreeNode? node)
    {
        if (node is null || node.IsRoot || node.IsPlaceholder) return;
        CancelAnyEdit();
        node.EditMode = "rename";
        node.EditName = node.Name;
        node.IsEditing = true;
        RebuildVisible();
        InlineEditRequested?.Invoke(node);
    }

    public void CommitEdit(FileTreeNode? node)
    {
        if (node is null) return;
        var name = node.EditName.Trim();
        if (name.Length == 0) { CancelEdit(node); return; }
        if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0) { StatusLine = "Name cannot contain a path separator"; return; }
        var parent = node.Parent ?? Rows.FirstOrDefault(r => r.IsRoot);
        if (parent is null) return;

        try
        {
            if (node.IsPlaceholder)
            {
                var path = Path.Combine(parent.FullPath, name);
                if (RemoteFs.Exists(path)) { StatusLine = "A file or folder with that name already exists"; return; }
                if (node.IsDir) RemoteFs.CreateDirectory(path);
                else RemoteFs.CreateFile(path);
                RemoteFs.InvalidateWalk();
                node.CommitName(path, name);
                node.IsEditing = false;
                if (node.IsDir)
                {
                    node.ChildrenLoaded = true;
                    LoadChildren(node);
                    node.IsExpanded = true;
                }
                else
                {
                    FileOpened?.Invoke(path);
                }
            }
            else
            {
                var dir = Path.GetDirectoryName(node.FullPath) ?? _root;
                var dst = Path.Combine(dir, name);
                if (string.Equals(dst, node.FullPath, StringComparison.OrdinalIgnoreCase)) { node.IsEditing = false; return; }
                if (RemoteFs.Exists(dst)) { StatusLine = "A file or folder with that name already exists"; return; }
                RemoteFs.Move(node.FullPath, dst);
                RemoteFs.InvalidateWalk();
                node.CommitName(dst, name);
                node.IsEditing = false;
            }
            node.EditName = "";
        }
        catch (Exception ex)
        {
            StatusLine = "Operation failed: " + ex.Message;
        }
        Rescan(parent);
    }

    public void CancelEdit(FileTreeNode? node)
    {
        if (node is null) return;
        node.IsEditing = false;
        node.EditName = "";
        if (node.IsPlaceholder)
        {
            node.Parent?.Children.Remove(node);
            RebuildVisible();
        }
    }

    private void CancelAnyEdit()
    {
        foreach (var row in Rows)
        {
            if (row.IsEditing) CancelEdit(row);
        }
    }

    private void Rescan(FileTreeNode parent)
    {
        parent.ChildrenLoaded = false;
        LoadChildren(parent);
        parent.ChildrenLoaded = true;
        RebuildVisible();
        _ = RefreshGitStatusAsync();
    }

    /// <summary>删除到回收站（shell32 SHFileOperation FOF_ALLOWUNDO），不做撕參式硬删。</summary>
    public void DeleteRecycle(FileTreeNode? node)
    {
        if (node is null || node.IsRoot) return;
        var parent = node.Parent ?? Rows.FirstOrDefault(r => r.IsRoot);
        try
        {
            if (RemoteFs.IsRemote) RemoteFs.Delete(node.FullPath);
            else RecycleBin.DeleteToRecycleBin(node.FullPath, node.IsDir);
            RemoteFs.InvalidateWalk();
            if (node.IsEditing) CancelEdit(node);
        }
        catch (Exception ex)
        {
            StatusLine = "Delete failed: " + ex.Message;
            return;
        }
        if (parent is not null) Rescan(parent);
    }

    public void CopyPathOf(FileTreeNode? node)
    {
        if (node is null) return;
        // 复制绝对路径（Windows 反斜杠）：粘贴进终端 / 编辑器即可使用。
        var path = node.FullPath;
        try { path = Path.GetFullPath(path); }
        catch (Exception) { /* 非法路径字符等：退回枚举得到的原字符串 */ }
        RequestClipboardText?.Invoke(path);
    }
    public void CopyRelPathOf(FileTreeNode? node)
    {
        if (node is null) return;
        var rel = RelOf(node.FullPath);
        RequestClipboardText?.Invoke(rel.Length == 0 ? node.Name : rel.Replace('/', '\\'));
    }
    public void RevealInExplorerOf(FileTreeNode? node)
    {
        if (node is null || RemoteFs.IsRemote || !Directory.Exists(node.FullPath) && !File.Exists(node.FullPath)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", "/select, \"" + node.FullPath + "\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private void CollapseAll()
    {
        CancelAnyEdit();
        foreach (var row in Rows.Where(r => r.IsDir).ToList())
        {
            row.IsExpanded = false;
        }
        RebuildVisible();
    }

    /// <summary>展开到指定相对路径的父目录；selectFile 时再选中该文件行。</summary>
    public void Reveal(string relativePath, bool selectFile = false)
    {
        if (Filtering) return;
        if (Rows.Count == 0) LoadRoots();
        var parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        var current = Rows.FirstOrDefault(r => r.IsRoot);
        if (current is null) return;
        var dirParts = selectFile ? parts.Take(parts.Length - 1) : parts;
        foreach (var part in dirParts)
        {
            var child = current.Children.FirstOrDefault(c => c.IsDir && string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase));
            if (child is null) break;
            if (!child.ChildrenLoaded) LoadChildren(child);
            child.ChildrenLoaded = true;
            child.IsExpanded = true;
            current = child;
        }
        RebuildVisible();
        if (!selectFile) return;
        var rel = relativePath.Replace('\\', '/');
        var target = Rows.FirstOrDefault(r => !r.IsDir && string.Equals(r.RelPath, rel, StringComparison.OrdinalIgnoreCase));
        if (target is null) return;
        SelectedNode = target;
        RevealRequested?.Invoke(target);
    }

    /// <summary>按绝对路径展开父链并选中文件；宿主用它响应页签切换与「在文件树中定位」。</summary>
    public bool RevealAndSelect(string fullPath)
    {
        var rel = RelOf(fullPath);
        if (rel.Length == 0 || rel.StartsWith("..", StringComparison.Ordinal)) return false;
        Reveal(rel, selectFile: true);
        return SelectedNode is not null &&
               string.Equals(SelectedNode.FullPath, fullPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>上一次没定位成功的请求：目录还在异步枚举时，<see cref="Expand"/> 装好后重试。</summary>
    private string? _pendingReveal;

    /// <summary>
    /// 定位并选中一个文件，容忍「树里还没有这一行」：目录缓存比磁盘旧（agent / 外部工具刚写出文件）时
    /// 重扫该文件所在的那一层再定位；那一层自己还在异步装载时记下请求，装好后由
    /// <see cref="Expand"/> 补一次。工作区外的路径不展开、不重扫。
    /// </summary>
    public bool RevealAndSelectFresh(string fullPath)
    {
        if (RevealAndSelect(fullPath))
        {
            _pendingReveal = null;
            return true;
        }
        var rel = RelOf(fullPath);
        if (rel.Length == 0 || rel.StartsWith("..", StringComparison.Ordinal)) return false;
        var parentRel = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
        if (parentRel.Length > 0)
        {
            var parent = Rows.FirstOrDefault(r => r.IsDir &&
                string.Equals(r.RelPath, parentRel, StringComparison.OrdinalIgnoreCase));
            if (parent is not null)
            {
                parent.ChildrenLoaded = false;
                LoadChildren(parent);
                parent.IsExpanded = true;
                RebuildVisible();
                if (RevealAndSelect(fullPath)) return true;
            }
        }
        _pendingReveal = fullPath;
        return false;
    }

    /// <summary>行已选中：宿主据此把该行滚进视野。</summary>
    public event Action<FileTreeNode>? RevealRequested;
}

/// <summary>树顶面包屑的一节（根 → 选中节点链）；点击定位并展开该目录（VS Code explorer breadcrumb）。</summary>
public sealed partial class FileTreeCrumb : ObservableObject
{
    public string Name { get; }
    public string FullPath { get; }
    public bool IsDir { get; }
    public bool IsLast { get; }
    public FileTreeViewModel? OwnerRef { get; init; }

    public FileTreeCrumb(string name, string fullPath, bool isDir, bool isLast)
    {
        Name = name;
        FullPath = fullPath;
        IsDir = isDir;
        IsLast = isLast;
    }

    [RelayCommand]
    private void Navigate() => OwnerRef?.NavigateTo(FullPath);
}

/// <summary>
/// VS Code 口径的 Git 装饰：porcelain 双字符码 → 单字母（M/A/D/U/C）+ 语义色档。
/// 文件行与目录聚合共用这一套映射，避免「一行显示字母、另一行显示中文」两套口径。
/// </summary>
public static class GitDecoration
{
    public const string Modified = "modified";
    public const string Added = "added";
    public const string Deleted = "deleted";
    public const string Conflict = "conflict";

    /// <summary>porcelain 码 → （单字母, 色档）。空串 = 无装饰。</summary>
    public static (string Letter, string Tone) Of(string code)
    {
        var trimmed = (code ?? "").Trim();
        if (trimmed.Length == 0) return ("", "");
        // 目录聚合写回的规范码（单字母 M/U/D/C）：先按这几档认，再由 porcelain 规则兜底。
        if (trimmed is "M" or "U" or "D" or "C")
            return trimmed switch
            {
                "M" => ("M", Modified),
                "U" => ("U", Added),
                "D" => ("D", Deleted),
                _ => ("C", Conflict),
            };
        // 未合并（冲突）：porcelain v1 的 UU / AA / DD / AU / UA / DU / UD。
        if (trimmed is "UU" or "AA" or "DD" or "AU" or "UA" or "DU" or "UD")
            return ("C", Conflict);
        if (trimmed == "??") return ("U", Added);
        if (trimmed == "!!") return ("", ""); // 忽略项不出现在更改列表，也不装饰
        // 工作树侧删除优先：文件已经不在磁盘上时，红字比「已暂存新增」更贴近用户看到的状态。
        if (trimmed.Contains('D')) return ("D", Deleted);
        if (trimmed.Contains('A')) return ("A", Added);
        if (trimmed.Contains('M')) return ("M", Modified);
        // 兜底（T 类型变更等）：保留首个有效字符，按修改色显示，不吞掉状态。
        var letter = trimmed[0] == ' ' ? trimmed[^1] : trimmed[0];
        return letter == ' ' ? ("", "") : (letter.ToString(), Modified);
    }

    /// <summary>目录聚合写回 <see cref="FileTreeNode.GitCode"/> 用的规范码；再走 <see cref="Of"/> 即得字母与色档。</summary>
    public static string Canonical(string tone) => tone switch
    {
        Conflict => "C",
        Deleted => "D",
        Added => "U",
        Modified => "M",
        _ => "",
    };

    /// <summary>聚合优先级：冲突 &gt; 删除 &gt; 新增/未跟踪 &gt; 修改；目录取子孙里最高的一档。</summary>
    public static int Rank(string tone) => tone switch
    {
        Conflict => 4,
        Deleted => 3,
        Added => 2,
        Modified => 1,
        _ => 0,
    };
}

/// <summary>解析 `git status --porcelain -z`，相对路径（/ 分隔）→ 双字符状态码。</summary>
public static class GitStatusService
{
    public static IReadOnlyDictionary<string, string> Read(string root, int timeoutMs = 4000)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!SourceControlService.IsRepo(root)) return map;
        // 与源代码管理面板共用同一个解析器：porcelain 的 X 可以是空格（未暂存改动），
        // 旧解析按 IndexOf(' ') 取分隔位会把这些记录整条丢掉。
        foreach (var change in SourceControlService.ReadAllStatus(root, timeoutMs))
        {
            var code = change.Code.Trim();
            map[change.RelativePath] = code.Length > 0 ? code : "M";
        }
        return map;
    }
}
