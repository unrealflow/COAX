using System.Collections.ObjectModel;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 一次「点 Graph 提交看 diff」的文件集：左侧列表 = 该提交相对父提交的变更文件，
/// 右侧内容在点开单条时才由 <see cref="SourceControlViewModel"/> 从该提交与父提交的 blob 生成。
/// <para>
/// 复用现有 Diff 覆盖层：宿主把它交给 <c>MainWindowViewModel</c> 的 <c>SetDiffFiles</c>，
/// 与源代码管理页点文件时同一条渲染链（hunk / 并排 / 选中区 / Files 页签入口）。
/// </para>
/// </summary>
public sealed class CommitDiffSet
{
    private readonly SourceControlViewModel _owner;
    private readonly Dictionary<ChangeEntry, CommitFileChange> _files = [];

    internal CommitDiffSet(SourceControlViewModel owner, string hash, string shortHash, string subject)
    {
        _owner = owner;
        Hash = hash;
        ShortHash = shortHash;
        Subject = subject;
    }

    public string Hash { get; }

    public string ShortHash { get; }

    public string Subject { get; }

    /// <summary>标题前缀：短哈希 + 提交标题（Diff 覆盖层标题与列表副标题都用它）。</summary>
    public string Title => ShortHash.Length == 0 ? Subject : $"{ShortHash}  {Subject}";

    public ObservableCollection<ChangeEntry> Files { get; } = [];

    /// <summary>该提交的文件列表是否已经取到（区分「加载中」与「空提交 / merge 无 diff」）。</summary>
    public bool Loaded { get; private set; }

    /// <summary>一次 <c>git diff-tree</c> 的结果映射成与 Changes 同形的行（文件列表先出，diff 后取）。</summary>
    internal void Fill(IReadOnlyList<CommitFileChange> changes, string root)
    {
        Files.Clear();
        _files.Clear();
        foreach (var change in changes)
        {
            var full = SourceControlService.FullPath(root, change.Path);
            var folder = Path.GetDirectoryName(change.Path)?.Replace('\\', '/') ?? "";
            // 状态字母与源代码管理行同一套：A / D 原样，重命名与复制按修改显示（旧路径写在副标题）。
            // 两列写同一个字母：ChangeEntry 的字母按「暂存 / 未暂存」取不同列，历史提交没有这两列之分。
            var code = change.Status switch
            {
                'A' => "AA",
                'D' => "DD",
                _ => "MM",
            };
            var source = "commit " + ShortHash;
            if (change.OldPath.Length > 0) source += " · renamed from " + change.OldPath;
            else if (change.Status == 'D') source += " · deleted in this commit";
            var entry = ChangeEntry.CommitFile(full, code, folder, change.Path, source);
            if (!change.IsBinary) entry.ApplyStat(change.Added, change.Removed);
            Files.Add(entry);
            _files[entry] = change;
        }
        Loaded = true;
    }

    internal bool TryGet(ChangeEntry entry, out CommitFileChange change)
    {
        if (_files.TryGetValue(entry, out var found))
        {
            change = found;
            return true;
        }
        change = null!;
        return false;
    }

    /// <summary>点左侧某一行时按需生成「该提交 vs 父提交」的单文件 diff（后台线程）。</summary>
    public Task EnsureDiffAsync(ChangeEntry entry) => _owner.EnsureCommitDiffAsync(this, entry);
}
