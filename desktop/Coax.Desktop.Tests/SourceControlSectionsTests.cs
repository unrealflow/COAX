using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 源代码管理三块区块（对齐 VS Code SCM：Changes / Repositories / Graph）：
/// 空态组行、布局快照往返、仓库发现、提交图行的哈希解析。
/// </summary>
public sealed class SourceControlSectionsTests
{
    private static void Git(string root, params string[] args)
    {
        var result = SourceControlService.RunResult(root, args, 20000);
        if (!result.Ok) throw new InvalidOperationException("git " + string.Join(' ', args) + " failed: " + result.Text);
    }

    private static string NewRepo(params string[] extraDirs)
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-scm-sections-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-b", "main");
        Git(dir, "config", "user.email", "coax-tests@example.com");
        Git(dir, "config", "user.name", "Coax Tests");
        Git(dir, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\n");
        Git(dir, "add", "a.txt");
        Git(dir, "commit", "-m", "init", "-q");
        foreach (var extra in extraDirs) Directory.CreateDirectory(Path.Combine(dir, extra));
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
        catch (Exception) { /* 临时目录留给系统清理 */ }
    }

    [Fact]
    public async Task CleanRepo_KeepsChangesGroupAndEmptyHint()
    {
        var dir = NewRepo();
        try
        {
            var vm = new SourceControlViewModel(dir);
            await vm.RefreshAsync();

            var group = Assert.IsType<SourceControlGroupRow>(Assert.Single(vm.FlatItems));
            Assert.Equal("unstaged", group.Key);
            Assert.Equal("Changes", group.Title);
            Assert.Equal(0, group.Count);
            Assert.True(vm.ShowChangesEmptyHint);
            Assert.Equal("No changes", vm.ChangesEmptyText);
            // Staged Changes 只在有暂存条目时出现（VS Code 同形）。
            Assert.DoesNotContain(vm.FlatItems, row => row is SourceControlGroupRow { Key: "staged" });
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void Layout_SnapshotAndApplyRoundTrip()
    {
        var vm = new SourceControlViewModel(Path.GetTempPath());
        vm.IsTreeView = false;
        vm.SortMode = "path";
        vm.GraphExpanded = true;
        vm.RepositoriesExpanded = false;

        var snapshot = vm.SnapshotLayout();
        Assert.False(snapshot.TreeView);
        Assert.Equal("path", snapshot.SortMode);
        Assert.True(snapshot.GraphExpanded);
        Assert.False(snapshot.RepositoriesExpanded);

        var restored = new SourceControlViewModel(Path.GetTempPath());
        restored.ApplyLayout(snapshot);
        Assert.False(restored.IsTreeView);
        Assert.Equal("path", restored.SortMode);
        Assert.True(restored.GraphExpanded);
        Assert.False(restored.RepositoriesExpanded);
    }

    [Fact]
    public void SectionHeights_RoundTripThroughLayoutAndClampToSharedBounds()
    {
        var vm = new SourceControlViewModel(Path.GetTempPath());
        vm.ChangesSectionHeight = 640;
        vm.RepositoriesSectionHeight = 120;
        vm.GraphSectionHeight = 300;
        vm.GitOutputHeight = 240;

        var snapshot = vm.SnapshotLayout();
        Assert.Equal(640, snapshot.ChangesHeight);
        Assert.Equal(120, snapshot.RepositoriesHeight);
        Assert.Equal(300, snapshot.GraphHeight);
        Assert.Equal(240, snapshot.GitOutputHeight);

        var restored = new SourceControlViewModel(Path.GetTempPath());
        restored.ApplyLayout(snapshot);
        Assert.Equal(640, restored.ChangesSectionHeight);
        Assert.Equal(120, restored.RepositoriesSectionHeight);
        Assert.Equal(300, restored.GraphSectionHeight);
        Assert.Equal(240, restored.GitOutputHeight);

        // 拖动上限与持久化 clamp 同源（ScmSectionMetrics）：越界值回落到同一组上下限。
        vm.ChangesSectionHeight = 1;
        Assert.Equal(ScmSectionMetrics.MinSectionHeight, vm.ChangesSectionHeight);
        vm.GraphSectionHeight = 99999;
        Assert.Equal(ScmSectionMetrics.MaxSectionHeight, vm.GraphSectionHeight);
        vm.GitOutputHeight = 1;
        Assert.Equal(ScmSectionMetrics.MinGitOutputHeight, vm.GitOutputHeight);
        vm.GitOutputHeight = 99999;
        Assert.Equal(ScmSectionMetrics.MaxGitOutputHeight, vm.GitOutputHeight);

        // 双击分隔条恢复默认高度：三块回到默认比例。
        restored.ResetSectionHeights();
        Assert.Equal(ScmSectionMetrics.DefaultChangesHeight, restored.ChangesSectionHeight);
        Assert.Equal(ScmSectionMetrics.DefaultRepositoriesHeight, restored.RepositoriesSectionHeight);
        Assert.Equal(ScmSectionMetrics.DefaultGraphHeight, restored.GraphSectionHeight);
    }

    [Fact]
    public void ReadCommitFiles_MapsRenameDeleteAndBinaryStats()
    {
        var dir = NewRepo();
        try
        {
            Git(dir, "mv", "a.txt", "renamed.txt");
            File.WriteAllText(Path.Combine(dir, "gone.txt"), "gone\n");
            Git(dir, "add", "-A");
            Git(dir, "commit", "-qm", "rename and add");
            var renameCommit = Head(dir);
            var renameFiles = SourceControlService.ReadCommitFiles(dir, renameCommit);
            var renamed = Assert.Single(renameFiles, f => f.Path == "renamed.txt");
            Assert.Equal('R', renamed.Status);
            Assert.Equal("a.txt", renamed.OldPath);
            Assert.Equal("a.txt", renamed.BeforePath);
            Assert.False(renamed.IsBinary);
            Assert.Equal(0, renamed.Added);
            Assert.Equal(0, renamed.Removed);

            File.Delete(Path.Combine(dir, "gone.txt"));
            File.WriteAllBytes(Path.Combine(dir, "bin.dat"), [0, 1, 2, 3]);
            Git(dir, "add", "-A");
            Git(dir, "commit", "-qm", "delete and binary");
            var deleteCommit = Head(dir);
            var deleteFiles = SourceControlService.ReadCommitFiles(dir, deleteCommit);
            var deleted = Assert.Single(deleteFiles, f => f.Path == "gone.txt");
            Assert.Equal('D', deleted.Status);
            var binary = Assert.Single(deleteFiles, f => f.Path == "bin.dat");
            Assert.True(binary.IsBinary);

            // 删除文件的 diff 右侧为空、左侧是该提交里的内容；二进制给说明而不是正文。
            var deleteDiff = SourceControlService.LoadCommitDiff(dir, deleteCommit, deleted);
            Assert.NotNull(deleteDiff.Payload);
            Assert.Equal(1, deleteDiff.Payload!.Removed);
            var binaryDiff = SourceControlService.LoadCommitDiff(dir, deleteCommit, binary);
            Assert.Null(binaryDiff.Payload);
            Assert.Contains("Binary", binaryDiff.Note);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void ReadCommitFiles_MergeCommitHasNoFileDiff()
    {
        var dir = NewRepo();
        try
        {
            Git(dir, "checkout", "-q", "-b", "side");
            File.WriteAllText(Path.Combine(dir, "side.txt"), "side\n");
            Git(dir, "add", "-A");
            Git(dir, "commit", "-qm", "side change");
            Git(dir, "checkout", "-q", "main");
            File.WriteAllText(Path.Combine(dir, "main.txt"), "main\n");
            Git(dir, "add", "-A");
            Git(dir, "commit", "-qm", "main change");
            Git(dir, "merge", "--no-ff", "-m", "merge side", "side");
            var merge = Head(dir);
            Assert.Empty(SourceControlService.ReadCommitFiles(dir, merge));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task OpenCommit_OpensCommitDiffSetAndLeavesGitOutputClosed()
    {
        var dir = NewRepo();
        try
        {
            File.AppendAllText(Path.Combine(dir, "a.txt"), "two\n");
            Git(dir, "commit", "-am", "second commit", "-q");

            var vm = new SourceControlViewModel(dir);
            await vm.EnsureCommitGraphAsync(force: true);
            var head = vm.CommitGraphRows.First();

            CommitDiffSet? requested = null;
            CommitDiffSet? loaded = null;
            vm.CommitDiffRequested += set => requested = set;
            vm.CommitDiffLoaded += set => loaded = set;

            await vm.OpenCommitCommand.ExecuteAsync(head);

            Assert.NotNull(requested);
            Assert.Same(requested, loaded);
            Assert.True(loaded!.Loaded);
            Assert.Contains(head.ShortHash, loaded.Title);
            var file = Assert.Single(loaded.Files);
            Assert.Equal("a.txt", file.GitPath);
            Assert.Equal(1, file.Added);
            Assert.Equal(0, file.Removed);

            // 单文件 diff 在点开时才生成：内容是该提交 vs 父提交，不是工作区当前改动。
            await loaded.EnsureDiffAsync(file);
            Assert.True(file.DiffReady);
            Assert.NotEmpty(file.Hunks);

            // 旧路径已移除：点提交不再把 git show 文本倒进 Git Output（写操作才用它）。
            Assert.False(vm.GitOutputVisible);
            Assert.Equal("", vm.GitOutput);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task OpenCommit_OnMergeCommitDeliversEmptyFileSet()
    {
        var dir = NewRepo();
        try
        {
            Git(dir, "checkout", "-q", "-b", "side");
            File.WriteAllText(Path.Combine(dir, "side.txt"), "side\n");
            Git(dir, "add", "-A");
            Git(dir, "commit", "-qm", "side change");
            Git(dir, "checkout", "-q", "main");
            File.WriteAllText(Path.Combine(dir, "main.txt"), "main\n");
            Git(dir, "add", "-A");
            Git(dir, "commit", "-qm", "main change");
            Git(dir, "merge", "--no-ff", "-m", "merge side", "side");

            var vm = new SourceControlViewModel(dir);
            await vm.EnsureCommitGraphAsync(force: true);
            var merge = vm.CommitGraphRows.First(row => row.Subject.StartsWith("merge side", StringComparison.Ordinal));

            CommitDiffSet? loaded = null;
            vm.CommitDiffLoaded += set => loaded = set;
            await vm.OpenCommitCommand.ExecuteAsync(merge);

            // merge 提交没有对父提交的文件级 diff：给空集合 + Loaded，宿主据此显示空态而不是空白弹窗。
            Assert.NotNull(loaded);
            Assert.True(loaded!.Loaded);
            Assert.Empty(loaded.Files);
            Assert.False(vm.GitOutputVisible);
        }
        finally { Cleanup(dir); }
    }

    private static string Head(string root) =>
        SourceControlService.RunResult(root, ["rev-parse", "HEAD"], 20000).Stdout.Trim();

    [Fact]
    public async Task RefreshRepositories_ListsWorkspaceRootAndNestedRepo()
    {
        var dir = NewRepo("nested");
        try
        {
            var nested = Path.Combine(dir, "nested");
            Git(nested, "init", "-b", "main");
            Git(nested, "config", "user.email", "coax-tests@example.com");
            Git(nested, "config", "user.name", "Coax Tests");
            Git(nested, "config", "commit.gpgsign", "false");

            var vm = new SourceControlViewModel(dir);
            await vm.RefreshRepositoriesAsync();

            Assert.Equal(2, vm.Repositories.Count);
            Assert.Equal(dir, vm.Repositories[0].Path);
            Assert.Contains(vm.Repositories, row => row.Path == nested);
            Assert.True(vm.Repositories.Single(row => row.Path == dir).IsActive);
            Assert.Equal(dir, vm.Root);
            Assert.Equal("main", vm.Repositories[0].Branch);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task EnsureCommitGraph_ParsesCommitHashesAndSubjects()
    {
        var dir = NewRepo();
        try
        {
            File.AppendAllText(Path.Combine(dir, "a.txt"), "two\n");
            Git(dir, "commit", "-am", "second commit", "-q");

            var vm = new SourceControlViewModel(dir);
            vm.GraphExpanded = true;
            await vm.EnsureCommitGraphAsync(force: true);

            Assert.True(vm.HasCommitGraph);
            var commits = vm.CommitGraphRows.ToList();
            Assert.Equal(2, commits.Count);
            Assert.All(commits, row =>
            {
                Assert.Equal(40, row.Hash.Length);
                Assert.True(row.ShortHash.Length >= 7);
            });
            Assert.Contains(commits, row => row.Subject.StartsWith("second commit", StringComparison.Ordinal));
            Assert.Contains(commits, row => row.Refs.Any(r => r.Name == "main" && r.IsHead));
            Assert.True(vm.ShowGraphRows);
        }
        finally { Cleanup(dir); }
    }
}
