using System;
using System.IO;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>源代码管理 F1：AI 起草提交说明 / force-with-lease 文案 / 提交失败内联（plan Phase 3 第 6 步）。</summary>
public sealed class SourceControlF1Tests
{
    private static void Git(string root, params string[] args)
    {
        var result = SourceControlService.RunResult(root, args, 20000);
        if (!result.Ok) throw new InvalidOperationException("git " + string.Join(' ', args) + " failed: " + result.Text);
    }

    private static string NewRepo()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-scm-" + Guid.NewGuid().ToString("N"));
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
            // Windows 上 git 对象文件是只读的：清掉属性再删，清理失败不影响断言。
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
        catch (Exception) { /* 临时目录留给系统清理 */ }
    }

    [Fact]
    public async Task ForcePush_WithoutUpstream_ReportsInsteadOfConfirming()
    {
        var dir = NewRepo();
        try
        {
            var vm = new SourceControlViewModel(dir);

            await vm.ForcePushCommand.ExecuteAsync(null);

            Assert.False(vm.PromptOpen);
            Assert.Contains("No upstream branch", vm.GitOutput);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task DraftCommitMessage_PackagesWorktreeDiffIntoPrompt()
    {
        var dir = NewRepo();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.txt"), "one\ntwo\n");
            var vm = new SourceControlViewModel(dir);
            var prompts = new System.Collections.Generic.List<string>();
            vm.AiDraftRequested += prompts.Add;

            await vm.DraftCommitMessageCommand.ExecuteAsync(null);

            var prompt = Assert.Single(prompts);
            Assert.Contains("提交说明", prompt);
            Assert.Contains("a.txt", prompt);
            Assert.Contains("placed in the composer", vm.GitOutput);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task DraftCommitMessage_WithoutChanges_ExplainsInstead()
    {
        var dir = NewRepo();
        try
        {
            var vm = new SourceControlViewModel(dir);
            var prompts = new System.Collections.Generic.List<string>();
            vm.AiDraftRequested += prompts.Add;

            await vm.DraftCommitMessageCommand.ExecuteAsync(null);

            Assert.Empty(prompts);
            Assert.Contains("Nothing to describe", vm.GitOutput);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Commit_OnCleanTree_ShowsInlineFailure()
    {
        var dir = NewRepo();
        try
        {
            var vm = new SourceControlViewModel(dir);
            vm.CommitMessage = "no-op";

            await vm.CommitCommand.ExecuteAsync(null);

            Assert.True(vm.HasCommitFailure);
            Assert.Contains("nothing to commit", vm.CommitFailureText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("no-op", vm.CommitMessage);

            vm.DismissCommitFailureCommand.Execute(null);
            Assert.False(vm.HasCommitFailure);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Commit_Succeeds_ClearsMessageAndFailure()
    {
        var dir = NewRepo();
        try
        {
            File.WriteAllText(Path.Combine(dir, "b.txt"), "new\n");
            var vm = new SourceControlViewModel(dir);
            vm.CommitMessage = "feat: add b";

            await vm.CommitAllCommand.ExecuteAsync(null);

            Assert.False(vm.HasCommitFailure);
            Assert.Equal("", vm.CommitMessage);
            Assert.False(string.IsNullOrWhiteSpace(SourceControlService.RunResult(dir, ["log", "-1", "--format=%s"], 5000).Stdout.Trim()));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task RunResult_Preserves_Crlf_In_Diff_And_DraftPrompt()
    {
        var dir = NewRepo();
        try
        {
            Git(dir, "config", "core.autocrlf", "false");
            File.WriteAllText(Path.Combine(dir, "a.txt"), "one\r\ntwo\r\nthree\r\n");

            var diff = SourceControlService.RunResult(dir, ["diff", "--no-color"], 10000);
            Assert.True(diff.Ok, diff.Stderr);
            Assert.Contains("+one\r\n", diff.Stdout, StringComparison.Ordinal);
            Assert.Contains("+two\r\n", diff.Stdout, StringComparison.Ordinal);

            var vm = new SourceControlViewModel(dir);
            var prompts = new System.Collections.Generic.List<string>();
            vm.AiDraftRequested += prompts.Add;
            await vm.DraftCommitMessageCommand.ExecuteAsync(null);

            var prompt = Assert.Single(prompts);
            Assert.Contains("+one\r\n", prompt, StringComparison.Ordinal);
            Assert.Contains("+two\r\n", prompt, StringComparison.Ordinal);
        }
        finally { Cleanup(dir); }
    }
}
