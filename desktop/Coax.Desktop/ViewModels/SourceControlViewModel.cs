using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 右栏「源代码管理」页签：列出 git 工作树相对 HEAD 的变更，点一行在 Diff 面板打开该文件
/// （左侧文件列表切换成本页的变更集，不混进 agent 的 Keep/Undo 台账）。
/// 每个工作区一份（<see cref="WorkspaceState.SourceControl"/>），根目录随工作区走。
/// </summary>
public partial class SourceControlViewModel : ObservableObject
{
    private readonly string _root;
    private int _generation;

    public SourceControlViewModel(string root) => _root = root;

    /// <summary>变更条数超过这个值、且用户没手动切过视图时，默认用树结构。</summary>
    public const int TreeDefaultThreshold = 10;

    public ObservableCollection<ChangeEntry> Changes { get; } = [];

    /// <summary>树视图的扁平行序列（目录 + 文件，按层级缩进）。</summary>
    public ObservableCollection<SourceControlNode> TreeRows { get; } = [];

    /// <summary>树视图里已折叠的目录（相对路径）。</summary>
    private readonly HashSet<string> _collapsed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>用户手动切过视图后，不再按条数自动选默认。</summary>
    private bool _viewModeChosen;

    [ObservableProperty]
    private bool _isTreeView;

    [ObservableProperty]
    private bool _loading;

    [ObservableProperty]
    private string _summary = "没有变更";

    [ObservableProperty]
    private string _branch = "";

    [ObservableProperty]
    private string _error = "";

    public bool HasChanges => Changes.Count > 0;

    public bool HasBranch => Branch.Length > 0;

    public bool HasError => Error.Length > 0;

    public bool ShowFlat => HasChanges && !IsTreeView;

    public bool ShowTree => HasChanges && IsTreeView;

    public string ViewToggleTip => IsTreeView ? "切换为平铺列表" : "切换为树结构";

    partial void OnIsTreeViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFlat));
        OnPropertyChanged(nameof(ShowTree));
        OnPropertyChanged(nameof(ViewToggleTip));
        RebuildTree();
    }

    partial void OnBranchChanged(string value) => OnPropertyChanged(nameof(HasBranch));

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    /// <summary>点行：宿主把 Diff 面板切到本页的变更集并选中该条。</summary>
    public event Action<ChangeEntry>? DiffRequested;

    /// <summary>右键「打开文件」：走文件查看器（与文件树同一个打开链）。</summary>
    public event Action<ChangeEntry>? FileRequested;

    /// <summary>
    /// 重扫 git 状态。git 调用放在线程池（状态 + 每个文件一次 show），代次号丢弃过期结果。
    /// </summary>
    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        Loading = true;
        var root = _root;
        var (entries, branch, error) = await Task.Run(() =>
        {
            if (!SourceControlService.IsRepo(root))
                return (new List<ChangeEntry>(), "", "当前工作区不是 git 仓库");
            var status = SourceControlService.ReadStatus(root);
            var built = new List<ChangeEntry>(status.Count);
            foreach (var change in status)
            {
                if (SourceControlService.BuildEntry(root, change) is { } entry) built.Add(entry);
            }
            return (built, SourceControlService.Branch(root), "");
        }).ConfigureAwait(true);

        if (generation != _generation) return;
        Changes.Clear();
        foreach (var entry in entries) Changes.Add(entry);
        Branch = branch;
        Error = error;
        Summary = error.Length > 0
            ? "源代码管理不可用"
            : entries.Count == 0 ? "没有变更" : $"{entries.Count} 个变更";
        // 默认按条数选形态：小改动平铺更省纵向空间，超过阈值按目录分组。
        if (!_viewModeChosen) IsTreeView = entries.Count > TreeDefaultThreshold;
        RebuildTree();
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ShowFlat));
        OnPropertyChanged(nameof(ShowTree));
        Loading = false;
    }

    [RelayCommand]
    private void OpenDiff(ChangeEntry? entry)
    {
        if (entry is not null) DiffRequested?.Invoke(entry);
    }

    [RelayCommand]
    private void OpenFile(ChangeEntry? entry)
    {
        if (entry is not null) FileRequested?.Invoke(entry);
    }

    [RelayCommand]
    private void ToggleView()
    {
        _viewModeChosen = true;
        IsTreeView = !IsTreeView;
    }

    [RelayCommand]
    private void ToggleFolder(SourceControlNode? node)
    {
        if (node is not { IsFolder: true }) return;
        if (_collapsed.Contains(node.Path)) _collapsed.Remove(node.Path);
        else _collapsed.Add(node.Path);
        RebuildTree();
    }

    [RelayCommand]
    private Task Refresh() => RefreshAsync();

    /// <summary>把 <see cref="Changes"/> 投影成按目录分组的扁平行（目录在前，文件按名排序）。</summary>
    private void RebuildTree()
    {
        TreeRows.Clear();
        if (!IsTreeView || Changes.Count == 0) return;

        var root = new FolderNode("", "");
        foreach (var entry in Changes)
        {
            var segments = entry.Path.Split('/');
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
        Emit(root, 0);
        foreach (var row in rows) TreeRows.Add(row);
        return;

        void Emit(FolderNode dir, int depth)
        {
            foreach (var child in dir.Folders.Values)
            {
                var expanded = !_collapsed.Contains(child.Path);
                rows.Add(new SourceControlNode
                {
                    Name = child.Name,
                    Path = child.Path,
                    Depth = depth,
                    IsFolder = true,
                    FileCount = Count(child),
                    IsExpanded = expanded,
                });
                if (expanded) Emit(child, depth + 1);
            }
            foreach (var file in dir.Files.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase))
            {
                rows.Add(new SourceControlNode
                {
                    Name = file.FileName,
                    Path = file.Path,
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
