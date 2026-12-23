using Coax.Desktop.Services;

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
