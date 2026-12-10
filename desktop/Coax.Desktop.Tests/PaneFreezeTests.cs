using System;
using System.IO;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>D4：非活动工作区面板冻结——后台刷新只置脏，解冻补一次。</summary>
public sealed class PaneFreezeTests
{
    private static void Git(string root, params string[] args)
    {
        var result = SourceControlService.RunResult(root, args, 20000);
        if (!result.Ok) throw new InvalidOperationException("git " + string.Join(' ', args) + " failed: " + result.Text);
    }

    private static string NewRepo()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-freeze-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-b", "main");
        Git(dir, "config", "user.email", "coax-tests@example.com");
        Git(dir, "config", "user.name", "Coax Tests");
        Git(dir, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\n");
        Git(dir, "add", "a.txt");
        Git(dir, "commit", "-m", "init", "-q");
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
    public async Task SourceControl_FrozenRefresh_DoesNotScan()
    {
        var dir = NewRepo();
        try
        {
            File.WriteAllText(Path.Combine(dir, "b.txt"), "two\n");
            var vm = new SourceControlViewModel(dir);
            vm.IsFrozen = true;

            await vm.RefreshAsync();

            Assert.False(vm.Loading);
            Assert.Empty(vm.Changes);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task SourceControl_UnfrozenRefresh_Scans()
    {
        var dir = NewRepo();
        try
        {
            File.WriteAllText(Path.Combine(dir, "b.txt"), "two\n");
            var vm = new SourceControlViewModel(dir);

            await vm.RefreshAsync();

            Assert.Single(vm.Changes);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void SourceControl_FreezeToggle_IsIdempotent()
    {
        var vm = new SourceControlViewModel(Path.GetTempPath());
        vm.IsFrozen = true;
        vm.IsFrozen = true;
        Assert.True(vm.IsFrozen);
        vm.IsFrozen = false;
        vm.IsFrozen = false;
        Assert.False(vm.IsFrozen);
    }

    [Fact]
    public void FileTree_FrozenGitRefresh_DoesNotRaiseChange()
    {
        var vm = new FileTreeViewModel(Path.GetTempPath());
        var raised = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == "Rows") raised++; };
        vm.IsFrozen = true;

        vm.RefreshGitStatusAsync();

        Assert.Equal(0, raised);
        Assert.True(vm.IsFrozen);
    }
}
