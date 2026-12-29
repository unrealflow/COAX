using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 源代码管理树视图的一行：目录节点（可折叠）或文件节点（点开 Diff）。
/// 树是拍平成一维行序列渲染的，<see cref="Depth"/> 决定缩进。
/// </summary>
public sealed class SourceControlNode
{
    public required string Name { get; init; }

    /// <summary>相对仓库根的路径；目录用目录路径，文件用 git 的路径（<c>/</c> 分隔）。</summary>
    public required string Path { get; init; }

    public int Depth { get; init; }

    public bool IsFolder { get; init; }

    /// <summary>Group header row (Staged Changes / Changes).</summary>
    public bool IsGroup { get; init; }

    /// <summary>Group namespace: staged / unstaged.</summary>
    public string GroupKey { get; init; } = "";

    public bool IsFile => !IsFolder && !IsGroup;

    /// <summary>目录下（含子目录）的文件数。</summary>
    public int FileCount { get; init; }

    public bool IsExpanded { get; init; }

    /// <summary>文件行对应的变更；目录行为 null。</summary>
    public ChangeEntry? Entry { get; init; }

    /// <summary>每层缩进 12px，与文件树的行内缩进一致。</summary>
    public double IndentWidth => Depth * 12;

    public string CountText => FileCount.ToString();
}

/// <summary>List-view group header row.</summary>
public sealed record SourceControlGroupRow(string Key, string Title, int Count, bool IsExpanded)
{
    public string CountText => Count.ToString();
}

/// <summary>
/// 「存储库」区块的一行：工作区里的一个 Git 仓库（工作区根或嵌套仓库）。
/// 分支 / 上游 ahead-behind / 待提交条数来自状态栏同一条读取链（<see cref="Services.SourceControlService.ReadStatusBar"/>）。
/// 点行把它设为活动仓库，Changes / Graph 两块跟着切过去。
/// </summary>
public sealed partial class RepositoryRow : ObservableObject
{
    public required string Path { get; init; }

    public required string Name { get; init; }

    public string Branch { get; init; } = "";

    public int Ahead { get; init; }

    public int Behind { get; init; }

    public bool HasUpstream { get; init; }

    /// <summary>活动仓库：Changes / Graph 两块显示它的内容；行上以 accent 底色标出。</summary>
    [ObservableProperty]
    private bool _isActive;

    public string Tip => Path;

    public bool ShowBranch => Branch.Length > 0;

    /// <summary>与 VS Code 一致的 <c>↓behind ↑ahead</c>；没有上游时不显示。</summary>
    public string SyncText => HasUpstream ? $"↓{Behind} ↑{Ahead}" : "";

    public bool ShowSync => HasUpstream;
}
