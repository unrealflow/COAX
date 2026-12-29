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
