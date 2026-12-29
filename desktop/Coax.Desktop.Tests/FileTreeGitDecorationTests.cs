using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 文件树 Git 装饰（VS Code 形态）：porcelain 码 → 单字母/色档、目录聚合码、筛选结果态的码。
/// 夹具沿用 <see cref="PaneFreezeTests"/> 的临时仓库写法；git 读取走生产路径（GitStatusService.Read）。
/// </summary>
public sealed class FileTreeGitDecorationTests
{
    private static void Git(string root, params string[] args)
    {
        var result = SourceControlService.RunResult(root, args, 20000);
        if (!result.Ok) throw new InvalidOperationException("git " + string.Join(' ', args) + " failed: " + result.Text);
    }

    /// <summary>一个提交过 a/mod/dead/sub 的仓库，再叠上「改 / 删 / 未跟踪目录」三种变更。</summary>
    private static string NewRepo()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-filetree-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-b", "main");
        Git(dir, "config", "user.email", "coax-tests@example.com");
        Git(dir, "config", "user.name", "Coax Tests");
        Git(dir, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "a\n");
        File.WriteAllText(Path.Combine(dir, "mod.txt"), "one\n");
        Directory.CreateDirectory(Path.Combine(dir, "dead"));
        File.WriteAllText(Path.Combine(dir, "dead", "gone.txt"), "gone\n");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "sub", "keep.txt"), "keep\n");
        Git(dir, "add", "-A");
        Git(dir, "commit", "-m", "init", "-q");

        File.WriteAllText(Path.Combine(dir, "mod.txt"), "two\n");
        File.Delete(Path.Combine(dir, "dead", "gone.txt"));
        Directory.CreateDirectory(Path.Combine(dir, "newdir"));
        File.WriteAllText(Path.Combine(dir, "newdir", "untracked.txt"), "new\n");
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

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs = 20000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMs) return false;
            await Task.Delay(25);
        }
        return true;
    }

    /// <summary>测试侧快照枚举：筛选异步 void 的 Rows.Clear/Add 期间枚举可能重入，捕获后按条件重试。</summary>
    private static bool RowsMatch(FileTreeViewModel vm, Func<IReadOnlyList<FileTreeNode>, bool> predicate)
    {
        try { return predicate(vm.Rows.ToList()); }
        catch (InvalidOperationException) { return false; }
    }

    private static FileTreeNode Row(FileTreeViewModel vm, string name)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                var rows = vm.Rows.ToList();
                var found = rows.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
                if (found is not null) return found;
                last = new InvalidOperationException("row not found: " + name + "（rows=" + rows.Count + "）");
            }
            catch (InvalidOperationException ex)
            {
                last = ex;
            }
            if (attempt < 19) System.Threading.Thread.Sleep(1);
        }
        throw new InvalidOperationException("rows unstable: " + name + " (" + last?.Message + ")", last);
    }

    [Theory]
    [InlineData("", "", "")]
    [InlineData("M", "M", GitDecoration.Modified)]
    [InlineData("MM", "M", GitDecoration.Modified)]
    [InlineData("A", "A", GitDecoration.Added)]
    [InlineData("AM", "A", GitDecoration.Added)]
    [InlineData("??", "U", GitDecoration.Added)]
    [InlineData("D", "D", GitDecoration.Deleted)]
    [InlineData("MD", "D", GitDecoration.Deleted)]
    [InlineData("UU", "C", GitDecoration.Conflict)]
    [InlineData("AA", "C", GitDecoration.Conflict)]
    [InlineData("DD", "C", GitDecoration.Conflict)]
    [InlineData("AU", "C", GitDecoration.Conflict)]
    [InlineData("U", "U", GitDecoration.Added)]
    [InlineData("C", "C", GitDecoration.Conflict)]
    [InlineData("!!", "", "")]
    public void GitDecoration_MapsPorcelainCodesToVsCodeLetters(string code, string letter, string tone)
    {
        var (actualLetter, actualTone) = GitDecoration.Of(code);
        Assert.Equal(letter, actualLetter);
        Assert.Equal(tone, actualTone);
    }

    [Fact]
    public async Task FileTree_FileRows_DirectoryAggregate_AndUnchangedRows()
    {
        var dir = NewRepo();
        try
        {
            var vm = new FileTreeViewModel(dir, new SynchronousUiDispatcher());
            vm.LoadRoots();

            Assert.True(await WaitForAsync(() => RowsMatch(vm,
                    rows => rows.Any(r => r.Name == "mod.txt" && r.HasStatus))),
                "git 状态没有落到文件行上");

            var modified = Row(vm, "mod.txt");
            Assert.Equal("M", modified.GitCode);
            Assert.Equal("M", modified.GitLetter);
            Assert.True(modified.IsGitModified);
            Assert.True(modified.ShowGitBadge);

            // 删除只存在于 git 状态里（磁盘上已没有该文件行）：目录聚合要把它表达成红档。
            var deletedDir = Row(vm, "dead");
            Assert.Equal("D", deletedDir.GitLetter);
            Assert.True(deletedDir.IsGitDeleted,
                $"code='{deletedDir.GitCode}' letter='{deletedDir.GitLetter}' tone='{deletedDir.GitTone}'");
            Assert.False(deletedDir.ShowGitBadge);

            // 折叠的新目录（子文件不在 Rows 里）也要靠聚合点亮。
            var untrackedDir = Row(vm, "newdir");
            Assert.Equal("U", untrackedDir.GitLetter);
            Assert.True(untrackedDir.IsGitAdded,
                $"code='{untrackedDir.GitCode}' letter='{untrackedDir.GitLetter}' tone='{untrackedDir.GitTone}'");
            Assert.False(untrackedDir.ShowGitBadge); // 目录只着色，不带字母徽章

            var unchangedDir = Row(vm, "sub");
            Assert.False(unchangedDir.HasStatus);

            var unchanged = Row(vm, "a.txt");
            Assert.False(unchanged.HasStatus);
            Assert.False(unchanged.ShowGitBadge);

            var root = Row(vm, vm.Rows[0].Name);
            Assert.False(root.HasStatus);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task FileTree_FilteredRows_KeepGitDecoration()
    {
        var dir = NewRepo();
        try
        {
            var vm = new FileTreeViewModel(dir, new SynchronousUiDispatcher());
            vm.LoadRoots();
            Assert.True(await WaitForAsync(() => RowsMatch(vm,
                    rows => rows.Any(r => r.Name == "mod.txt" && r.HasStatus))),
                "git 状态没有落到文件行上");

            vm.Filter = "mod";
            Assert.True(await WaitForAsync(() => vm.Filtering && RowsMatch(vm,
                    rows => rows.Any(r => r.Name == "mod.txt"))),
                "筛选结果没有出现");

            var hit = Row(vm, "mod.txt");
            Assert.Equal("M", hit.GitLetter);
            Assert.True(hit.IsGitModified);
            Assert.True(hit.ShowGitBadge);

            vm.Filter = "zzz-no-such-file-zzz";
            Assert.True(await WaitForAsync(() => RowsMatch(vm, rows => rows.Count == 0)), "无命中筛选应清空行");
        }
        finally { Cleanup(dir); }
    }
}
