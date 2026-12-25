using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 状态栏的 Git 按钮：仓库名、分支名（带 * / + 脏标记）、上游 behind/ahead 计数。
/// 取数在后台线程（<see cref="SourceControlService.ReadStatusBar"/>），过期代次的结果丢弃；
/// 非 Git 工作区时 <see cref="IsAvailable"/> 为假，按钮从状态栏与右键菜单里隐去。
/// </summary>
public sealed partial class GitStatusBarItem : StatusBarItemBase
{
    private string _root = "";
    private int _generation;
    private bool _refreshing;
    private bool _refreshAgain;

    public GitStatusBarItem(Action openSourceControl)
        : base("git", "Git Status", StatusBarAlignment.Left, 100,
            new RelayCommand(openSourceControl))
    {
    }

    [ObservableProperty]
    private bool _isRepo;

    [ObservableProperty]
    private string _repoName = "";

    [ObservableProperty]
    private string _branch = "";

    [ObservableProperty]
    private int _ahead;

    [ObservableProperty]
    private int _behind;

    [ObservableProperty]
    private bool _hasUpstream;

    [ObservableProperty]
    private bool _hasStaged;

    [ObservableProperty]
    private bool _hasUnstaged;

    [ObservableProperty]
    private int _pendingChanges;

    public override bool IsAvailable => IsRepo;

    /// <summary>分支名 + 工作树 / 暂存脏标记（对齐参考图的 `branch*+`）。</summary>
    public string BranchDisplay => Branch + (HasUnstaged ? "*" : "") + (HasStaged ? "+" : "");

    /// <summary>behind ↓ 在前、ahead ↑ 在后（对齐参考图的 `0↓ 2↑`）。</summary>
    public string AheadBehindText => $"{Behind}↓ {Ahead}↑";

    public override string ToolTip
    {
        get
        {
            if (!IsRepo) return Title;
            var text = $"{RepoName}\nBranch: {BranchDisplay}";
            text += HasUpstream ? $"\nUpstream: {Behind} behind, {Ahead} ahead" : "\nNo upstream branch";
            text += $"\nPending changes: {PendingChanges} files";
            return text + "\nClick to open source control";
        }
    }

    public override IReadOnlyList<StatusBarSegment> Segments
    {
        get
        {
            if (!IsRepo) return [];
            var segments = new List<StatusBarSegment>(4) { new(RepoName, "IconRepo") };
            if (Branch.Length > 0) segments.Add(new StatusBarSegment(BranchDisplay, "IconGitBranchPlus"));
            if (HasUpstream) segments.Add(new StatusBarSegment(AheadBehindText, "IconSync"));
            segments.Add(new StatusBarSegment(PendingChanges.ToString(), "IconPendingChanges"));
            return segments;
        }
    }

    /// <summary>切工作区时换根目录：先清掉上一个仓库的读数，再后台刷新新目录。</summary>
    public void SetRoot(string root)
    {
        var next = root ?? "";
        if (string.Equals(_root, next, StringComparison.OrdinalIgnoreCase)) return;
        _root = next;
        _generation++;
        Apply(GitStatusBarSnapshot.Empty);
        _ = RefreshAsync();
    }

    /// <summary>重扫当前工作区的 Git 状态；并发调用合并成一次，正在跑时再来的请求排队补跑。</summary>
    public async Task RefreshAsync()
    {
        if (string.IsNullOrWhiteSpace(_root)) return;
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
                var root = _root;
                var generation = _generation;
                var snapshot = await Task.Run(() => SourceControlService.ReadStatusBar(root));
                if (generation != _generation) continue;
                Apply(snapshot);
            }
            while (_refreshAgain);
        }
        finally
        {
            _refreshing = false;
            if (_refreshAgain)
            {
                _refreshAgain = false;
                _ = RefreshAsync();
            }
        }
    }

    private void Apply(GitStatusBarSnapshot snapshot)
    {
        // 进入非仓库先把可用性落下（从状态栏移除）；进入仓库则先填字段再把可用性抬起，
        // 避免按钮刚出现时还带着上一个仓库的读数。
        if (!snapshot.IsRepo) IsRepo = false;
        RepoName = snapshot.RepoName;
        Branch = snapshot.Branch;
        Ahead = snapshot.Ahead;
        Behind = snapshot.Behind;
        HasUpstream = snapshot.HasUpstream;
        HasStaged = snapshot.HasStaged;
        HasUnstaged = snapshot.HasUnstaged;
        PendingChanges = snapshot.PendingChanges;
        if (snapshot.IsRepo) IsRepo = true;
        OnPropertyChanged(nameof(BranchDisplay));
        OnPropertyChanged(nameof(AheadBehindText));
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }

    partial void OnIsRepoChanged(bool value) => OnPropertyChanged(nameof(IsAvailable));

    partial void OnRepoNameChanged(string value)
    {
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }

    partial void OnBranchChanged(string value)
    {
        OnPropertyChanged(nameof(BranchDisplay));
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }

    partial void OnAheadChanged(int value)
    {
        OnPropertyChanged(nameof(AheadBehindText));
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }

    partial void OnBehindChanged(int value)
    {
        OnPropertyChanged(nameof(AheadBehindText));
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }

    partial void OnHasUpstreamChanged(bool value)
    {
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }

    partial void OnHasStagedChanged(bool value)
    {
        OnPropertyChanged(nameof(BranchDisplay));
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }

    partial void OnHasUnstagedChanged(bool value)
    {
        OnPropertyChanged(nameof(BranchDisplay));
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }

    partial void OnPendingChangesChanged(int value)
    {
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(ToolTip));
    }
}
