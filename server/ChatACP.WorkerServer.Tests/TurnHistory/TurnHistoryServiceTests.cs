using Coax.Desktop.Services;
using Xunit;

namespace ChatACP.WorkerServer.Tests.TurnHistory;

/// <summary>
/// 回合快照的集成测试：在临时工作区跑真实 git 子进程（影子 GIT_DIR 不碰真实仓库）。
/// 口径（2026-12-07）：用户发送时拍 base，回合完成拍 end；本轮 diff / Undo 只覆盖 base→end，
/// 发送前的手改进入 base，不进入本轮变更。
/// </summary>
public sealed class TurnHistoryServiceTests : IDisposable
{
    private readonly string _workspace;
    private readonly TurnHistoryService _service;

    public TurnHistoryServiceTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "coax-turn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspace);
        _service = new TurnHistoryService(_workspace, _ => { });
    }

    [Fact]
    public async Task BaselineExcludesWritesMadeAfterSend()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "a.txt"), "v1\n");

        var baseline = await Capture("t1");
        Assert.True(baseline.Recorded, baseline.Note);
        Assert.EndsWith("-base", baseline.BaseRef);
        Assert.Contains("a.txt", Names(baseline.BaseCommit));

        // agent 发送后的新建文件只进 end，不进 base。
        await File.WriteAllTextAsync(Path.Combine(_workspace, "b.txt"), "new\n");
        Assert.DoesNotContain("b.txt", Names(baseline.BaseCommit));

        var end = await Finish("t1", baseline);
        Assert.True(end.Recorded, end.Note);
        Assert.Equal(baseline.BaseCommit, end.PrevCommit);
        Assert.Contains("b.txt", Names(end.Commit));

        var changes = await _service.ChangesAsync(baseline.BaseCommit, end.Commit);
        var added = Assert.Single(changes);
        Assert.Equal("b.txt", added.RelativePath);
        Assert.Equal("A", added.Status);
        Assert.False(added.ExistedBefore);
    }

    [Fact]
    public async Task ManualEditsBeforeSendStayInBaseline()
    {
        InitGit();
        var file = Path.Combine(_workspace, "a.txt");
        await File.WriteAllTextAsync(file, "v1\n");
        var first = await Capture("t1");
        await File.WriteAllTextAsync(file, "v2\n");
        var firstEnd = await Finish("t1", first);
        Assert.True(firstEnd.Recorded, firstEnd.Note);

        // 两轮之间的手改：下一轮 base 吸收它，本轮 diff 不包含。
        await File.WriteAllTextAsync(file, "v3\n");
        var second = await Capture("t2");
        Assert.True(second.Recorded, second.Note);
        Assert.Equal("v3\n", await _service.BaselineOfFileAsync(file, second.BaseCommit));

        await File.WriteAllTextAsync(file, "v4\n");
        var secondEnd = await Finish("t2", second);
        Assert.True(secondEnd.Recorded, secondEnd.Note);

        var changes = await _service.ChangesAsync(second.BaseCommit, secondEnd.Commit);
        var edit = Assert.Single(changes);
        Assert.Equal("a.txt", edit.RelativePath);
        Assert.Equal("v3\n", edit.Before);
        Assert.Equal("v4\n", edit.After);
    }

    [Fact]
    public async Task BaselineReusesPreviousCommitWhenTreeUnchanged()
    {
        InitGit();
        var file = Path.Combine(_workspace, "a.txt");
        await File.WriteAllTextAsync(file, "v1\n");
        var first = await Capture("t1");
        await File.WriteAllTextAsync(file, "v2\n");
        var firstEnd = await Finish("t1", first);
        Assert.True(firstEnd.Recorded, firstEnd.Note);

        var second = await Capture("t2");
        Assert.True(second.Recorded, second.Note);
        Assert.Equal(firstEnd.Commit, second.BaseCommit);
        Assert.NotEqual(first.BaseRef, second.BaseRef);
        // base2 复用 end1：影子仓库里仍只有 2 个提交对象。
        Assert.Equal("2", GitOut("rev-list", "--all", "--count").Trim());
    }

    [Fact]
    public async Task EndWithoutChangesPointsAtBaseline()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "a.txt"), "v1\n");
        var baseline = await Capture("t1");
        var end = await Finish("t1", baseline);

        Assert.False(end.Recorded);
        Assert.Equal("本轮无改动", end.Note);
        Assert.Equal(baseline.BaseCommit, end.Commit);
        Assert.Equal(baseline.BaseCommit, end.PrevCommit);
        Assert.Equal(0, GitRaw("show-ref", "--verify", "--quiet", end.Ref));
        Assert.Equal(baseline.BaseCommit, GitOut("rev-parse", "HEAD").Trim());
    }

    [Fact]
    public async Task ListPairsBaseAndEndPerTurn()
    {
        InitGit();
        var file = Path.Combine(_workspace, "a.txt");
        await File.WriteAllTextAsync(file, "v1\n");
        var b1 = await Capture("t1");
        await File.WriteAllTextAsync(file, "v2\n");
        var e1 = await Finish("t1", b1);

        var b2 = await Capture("t2");
        await File.WriteAllTextAsync(file, "v3\n");
        var e2 = await Finish("t2", b2);

        var list = await _service.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal(e2.Commit, list[0].Commit);
        Assert.Equal(b2.BaseCommit, list[0].BaseCommit);
        Assert.EndsWith("-end", list[0].Ref);
        Assert.Equal(e1.Commit, list[1].Commit);
        Assert.Equal(b1.BaseCommit, list[1].BaseCommit);
        Assert.EndsWith("-base", list[1].BaseRef);
    }

    [Fact]
    public async Task RestoreIgnoresSkippedBinaryFilesAndAllowsRepeatedRestore()
    {
        InitGit();
        var text = Path.Combine(_workspace, "text.txt");
        var png = Path.Combine(_workspace, "logo.png");
        await File.WriteAllTextAsync(text, "v1\n");
        byte[] binary = [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01, 0x02];
        await File.WriteAllBytesAsync(png, binary);

        var baseline = await Capture("t1");
        await File.WriteAllTextAsync(text, "v2\n");
        var end = await Finish("t1", baseline);
        Assert.True(end.Recorded, end.Note);

        // 跳过的二进制留在磁盘上：恢复守卫不再把它当成快照后的新内容。
        var restored = await _service.RestoreAsync(baseline.BaseCommit);
        Assert.True(restored.Ok, restored.Message);
        Assert.Equal("v1\n", await File.ReadAllTextAsync(text));
        Assert.Equal(binary, await File.ReadAllBytesAsync(png));

        // 连续恢复：再回到 end。
        var again = await _service.RestoreAsync(end.Commit);
        Assert.True(again.Ok, again.Message);
        Assert.Equal("v2\n", await File.ReadAllTextAsync(text));
    }

    [Fact]
    public async Task RestoreMovesHeadAndStateSoNextTurnKeepsAttribution()
    {
        InitGit();
        var file = Path.Combine(_workspace, "a.txt");
        await File.WriteAllTextAsync(file, "v1\n");
        var first = await Capture("t1");
        await File.WriteAllTextAsync(file, "v2\n");
        var firstEnd = await Finish("t1", first);
        Assert.True(firstEnd.Recorded, firstEnd.Note);

        var restored = await _service.RestoreAsync(first.BaseCommit);
        Assert.True(restored.Ok, restored.Message);
        Assert.Equal("v1\n", await File.ReadAllTextAsync(file));

        // 恢复后 HEAD 与 state 都回到恢复点：下一轮 base 直接复用该提交。
        var second = await Capture("t2");
        Assert.True(second.Recorded, second.Note);
        Assert.Equal(first.BaseCommit, second.BaseCommit);

        await File.WriteAllTextAsync(file, "v3\n");
        var secondEnd = await Finish("t2", second);
        Assert.True(secondEnd.Recorded, secondEnd.Note);
        var changes = await _service.ChangesAsync(second.BaseCommit, secondEnd.Commit);
        var edit = Assert.Single(changes);
        Assert.Equal("v1\n", edit.Before);
        Assert.Equal("v3\n", edit.After);
    }

    [Fact]
    public async Task RestoreRefusesWhenDiskChangedAfterSnapshot()
    {
        InitGit();
        var file = Path.Combine(_workspace, "b.txt");
        await File.WriteAllTextAsync(file, "v1\n");
        var baseline = await Capture("t1");
        await File.WriteAllTextAsync(file, "v2\n");
        var end = await Finish("t1", baseline);

        // 快照结束后磁盘又被改：恢复会覆盖这些新内容，拒绝。
        await File.WriteAllTextAsync(file, "v3\n");
        var refused = await _service.RestoreAsync(end.Commit);
        Assert.False(refused.Ok);
        Assert.Contains("拒绝覆盖", refused.Message);
        Assert.Equal("v3\n", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task RestoreRefusesWhenUntrackedFileAppearedAfterSnapshot()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "tracked.txt"), "v1\n");
        var baseline = await Capture("t1");
        Assert.True(baseline.Recorded, baseline.Note);

        // 快照之后新建的文本文件：恢复会把它当成快照后的新内容，拒绝覆盖。
        await File.WriteAllTextAsync(Path.Combine(_workspace, "fresh.txt"), "later\n");
        var restored = await _service.RestoreAsync(baseline.BaseCommit);

        Assert.False(restored.Ok);
        Assert.Contains("拒绝覆盖", restored.Message);
        Assert.True(File.Exists(Path.Combine(_workspace, "fresh.txt")));
    }

    [Fact]
    public async Task CleanupDropsBaseAndEndRefsOlderThanRetention()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "c.txt"), "x\n");
        var baseline = await Capture("t1");
        var end = await Finish("t1", baseline);

        // 把 ref 改名成 4 天前的时间戳：清理按 ref 名里的 UTC 时间判断。
        var oldStamp = DateTime.UtcNow.AddDays(-4).ToString("yyyyMMdd'T'HHmmss'Z'");
        var oldBase = $"refs/turns/{oldStamp}-0001-base";
        var oldEnd = $"refs/turns/{oldStamp}-0001-end";
        Assert.Equal(0, GitRaw("update-ref", oldBase, baseline.BaseCommit));
        Assert.Equal(0, GitRaw("update-ref", oldEnd, end.Commit));

        await _service.CleanupAsync();

        Assert.NotEqual(0, GitRaw("show-ref", "--verify", "--quiet", oldBase));
        Assert.NotEqual(0, GitRaw("show-ref", "--verify", "--quiet", oldEnd));
        Assert.Equal(0, GitRaw("show-ref", "--verify", "--quiet", baseline.BaseRef));
        Assert.Equal(0, GitRaw("show-ref", "--verify", "--quiet", end.Ref));
    }

    [Fact]
    public async Task NonGitWorkspaceStaysDisabled()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace, "x.txt"), "x\n");

        var baseline = await _service.CaptureBaselineAsync("非 Git", "t1", "m");
        var end = await _service.EndTurnAsync("非 Git", "t1", "m", baseline);

        Assert.False(baseline.Recorded);
        Assert.Contains("非 Git 工作区", baseline.Note);
        Assert.False(end.Recorded);
        Assert.Contains("非 Git 工作区", end.Note);
        Assert.False(Directory.Exists(_service.Root));
        Assert.Empty(await _service.ListAsync());
    }

    [Fact]
    public async Task SkipsBinaryAndOversizedFiles()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "keep.txt"), "text\n");
        // NUL 字节：文本嗅探按二进制跳过。
        await File.WriteAllBytesAsync(Path.Combine(_workspace, "blob.bin"), [0x41, 0x00, 0x42]);
        // 超过 5 MB：直接跳过，不读盘。
        await File.WriteAllTextAsync(Path.Combine(_workspace, "big.txt"),
            new string('a', (int)TurnHistoryService.MaxTextBytes + 16));

        var baseline = await Capture("t1");
        Assert.True(baseline.Recorded, baseline.Note);

        var names = Names(baseline.BaseCommit);
        Assert.Contains("keep.txt", names);
        Assert.DoesNotContain("blob.bin", names);
        Assert.DoesNotContain("big.txt", names);
    }

    [Fact]
    public async Task BaselineOfFileUsesRequestedCommit()
    {
        InitGit();
        var file = Path.Combine(_workspace, "d.txt");
        await File.WriteAllTextAsync(file, "before\n");
        var baseline = await Capture("t1");
        await File.WriteAllTextAsync(file, "after\n");
        var end = await Finish("t1", baseline);

        Assert.Equal("before\n", await _service.BaselineOfFileAsync(file, baseline.BaseCommit));
        Assert.Equal("after\n", await _service.BaselineOfFileAsync(file, end.Commit));
        Assert.Equal("after\n", await _service.BaselineOfFileAsync(file));
        // 工作区外路径不读影子仓库。
        Assert.Null(await _service.BaselineOfFileAsync(Path.Combine(Path.GetTempPath(), "outside.txt")));
    }

    [Fact]
    public async Task DiffBetweenTurnsShowsTheTurnChange()
    {
        InitGit();
        var file = Path.Combine(_workspace, "a.txt");
        await File.WriteAllTextAsync(file, "one\n");
        var baseline = await Capture("t1");
        await File.AppendAllTextAsync(file, "two\n");
        var end = await Finish("t1", baseline);

        var diff = await _service.DiffAsync(baseline.BaseCommit, end.Commit);
        Assert.Contains("+two", diff);
        // 真实仓库的 refs 没有被写入。
        Assert.Equal("", ProcessOut("for-each-ref refs/turns", _workspace).Trim());
    }

    [Fact]
    public async Task ChangesAsyncReportsAddModifyDelete()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "edit.txt"), "one\n");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "drop.txt"), "gone\n");
        var baseline = await Capture("t1");

        await File.WriteAllTextAsync(Path.Combine(_workspace, "edit.txt"), "one\ntwo\n");
        File.Delete(Path.Combine(_workspace, "drop.txt"));
        await File.WriteAllTextAsync(Path.Combine(_workspace, "added.txt"), "new\n");
        var end = await Finish("t1", baseline);
        Assert.True(end.Recorded, end.Note);

        var changes = await _service.ChangesAsync(baseline.BaseCommit, end.Commit);
        var add = Assert.Single(changes, c => c.RelativePath == "added.txt");
        Assert.Equal("A", add.Status);
        Assert.False(add.ExistedBefore);
        var edit = Assert.Single(changes, c => c.RelativePath == "edit.txt");
        Assert.Equal("M", edit.Status);
        Assert.True(edit.ExistedBefore);
        Assert.Equal("one\n", edit.Before);
        Assert.Equal("one\ntwo\n", edit.After);
        var drop = Assert.Single(changes, c => c.RelativePath == "drop.txt");
        Assert.Equal("D", drop.Status);
        Assert.True(drop.ExistedBefore);
        Assert.Equal("gone\n", drop.Before);
        Assert.Equal("", drop.After);
    }

    [Fact]
    public async Task UndoRestoresModifiedFileByteExactIncludingBom()
    {
        InitGit();
        var file = Path.Combine(_workspace, "bom.txt");
        // UTF-8 BOM + CRLF：撤销必须按字节还原，不能把 BOM 或换行改掉。
        byte[] original = [0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i', 0x0D, 0x0A];
        await File.WriteAllBytesAsync(file, original);
        var baseline = await Capture("t1");

        await File.WriteAllTextAsync(file, "changed\n");
        var end = await Finish("t1", baseline);
        Assert.True(end.Recorded, end.Note);

        var undone = await _service.UndoFileAsync(baseline.BaseCommit, end.Commit, "bom.txt",
            existedBefore: true);

        Assert.True(undone.Ok, undone.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task UndoDeletesFileCreatedInTurn()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "keep.txt"), "base\n");
        var baseline = await Capture("t1");

        var created = Path.Combine(_workspace, "new.txt");
        await File.WriteAllTextAsync(created, "added\n");
        var end = await Finish("t1", baseline);
        Assert.True(end.Recorded, end.Note);

        var undone = await _service.UndoFileAsync(baseline.BaseCommit, end.Commit, "new.txt",
            existedBefore: false);

        Assert.True(undone.Ok, undone.Message);
        Assert.False(File.Exists(created));
    }

    public void Dispose()
    {
        _service.Dispose();
        try
        {
            if (Directory.Exists(_workspace))
            {
                // 临时 GUID 目录：确认真实路径仍在 %TEMP% 下再递归删除。
                var full = Path.GetFullPath(_workspace);
                var temp = Path.GetFullPath(Path.GetTempPath());
                if (full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(full.TrimEnd('\\'), temp.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(full, recursive: true);
                }
            }
            var shadow = _service.Root;
            if (Directory.Exists(shadow)) Directory.Delete(shadow, recursive: true);
        }
        catch (Exception)
        {
            // 临时目录清理失败不影响测试结论。
        }
    }

    private string Shadow => Path.Combine(_service.Root, "shadow.git");

    private Task<TurnBaseline> Capture(string turnId) =>
        _service.CaptureBaselineAsync(turnId, turnId, "test-model");

    private Task<TurnSnapshotResult> Finish(string turnId, TurnBaseline baseline) =>
        _service.EndTurnAsync(turnId, turnId, "test-model", baseline);

    private string Names(string commit) =>
        ProcessOut($"--git-dir=\"{Shadow}\" ls-tree -r --name-only {commit}", _workspace);

    private string GitOut(params string[] args) => ProcessOut(
        $"--git-dir=\"{Shadow}\" " + string.Join(' ', args), _workspace);

    private int GitRaw(params string[] args) => Process(
        "git", "--git-dir=\"" + Shadow + "\" " + string.Join(' ', args), _workspace);

    private void InitGit() =>
        Assert.Equal(0, Process("git", $"init --quiet \"{_workspace}\"", _workspace));

    private static string ProcessOut(string args, string? cwd = null)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", args)
        {
            WorkingDirectory = cwd ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (process is null) return "";
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(30_000);
        return output;
    }

    private static int Process(string name, string args, string? cwd = null)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(name, args)
        {
            WorkingDirectory = cwd ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (process is null) return -1;
        process.WaitForExit(30_000);
        return process.HasExited ? process.ExitCode : -1;
    }
}
