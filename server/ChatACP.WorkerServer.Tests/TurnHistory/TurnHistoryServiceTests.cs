using Coax.Desktop.Services;
using Xunit;

namespace ChatACP.WorkerServer.Tests.TurnHistory;

/// <summary>
/// 回合快照的集成测试：在临时工作区跑真实 git 子进程（影子 GIT_DIR 不碰真实仓库）。
/// 覆盖「无改动不产生空提交 / 改后分支 diff / 恢复到上一轮 / 磁盘又变时拒绝覆盖 / 过期清理 /
/// 非 Git 工作区关闭 / 二进制与超大文件跳过」。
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
    public async Task SnapshotsSkipUnchangedTurnsAndDiffBetweenThem()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "a.txt"), "one\n");

        var first = await _service.SnapshotAsync("第一轮：新增 a.txt", "s-1", "test-model");
        Assert.True(first.Recorded, first.Note);
        Assert.False(string.IsNullOrEmpty(first.Commit));

        var unchanged = await _service.SnapshotAsync("第二轮：无改动", "s-2", "test-model");
        Assert.False(unchanged.Recorded);
        Assert.Equal("本轮无改动", unchanged.Note);

        await File.AppendAllTextAsync(Path.Combine(_workspace, "a.txt"), "two\n");
        var second = await _service.SnapshotAsync("第三轮：追加一行", "s-3", "test-model");
        Assert.True(second.Recorded, second.Note);
        Assert.NotEqual(first.Commit, second.Commit);

        var diff = await _service.DiffAsync(first.Commit, second.Commit);
        Assert.Contains("+two", diff);

        var list = await _service.ListAsync();
        Assert.True(list.Count >= 2);

        // 真实仓库的 refs 没有被写入。
        Assert.Equal("", GitOut(_workspace, "for-each-ref", "refs/turns").Trim());
    }

    [Fact]
    public async Task RestoreRefusesWhenDiskChangedAfterSnapshot()
    {
        InitGit();
        var file = Path.Combine(_workspace, "b.txt");
        await File.WriteAllTextAsync(file, "v1\n");
        var first = await _service.SnapshotAsync("v1", "s-1", "m");
        Assert.True(first.Recorded, first.Note);

        await File.WriteAllTextAsync(file, "v2\n");
        var second = await _service.SnapshotAsync("v2", "s-2", "m");
        Assert.True(second.Recorded, second.Note);

        var restored = await _service.RestoreAsync(first.Commit);
        Assert.True(restored.Ok, restored.Message);
        Assert.Equal("v1\n", await File.ReadAllTextAsync(file));

        // 磁盘在恢复后又被改动：再恢复到 v1 时，最近快照已与磁盘不同，拒绝覆盖。
        await File.WriteAllTextAsync(file, "v3\n");
        var refused = await _service.RestoreAsync(first.Commit);
        Assert.False(refused.Ok);
        Assert.Contains("拒绝覆盖", refused.Message);
    }

    [Fact]
    public async Task CleanupDropsRefsOlderThanRetention()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "c.txt"), "x\n");
        var snapshot = await _service.SnapshotAsync("清理样本", "s-1", "m");
        Assert.True(snapshot.Recorded, snapshot.Note);

        // 把 ref 改名成 4 天前的时间戳：清理按 ref 名里的 UTC 时间判断。
        var oldStamp = DateTime.UtcNow.AddDays(-4).ToString("yyyyMMdd'T'HHmmss'Z'");
        var oldRef = $"refs/turns/{oldStamp}-0001";
        var shadow = Path.Combine(_service.Root, "shadow.git");
        Assert.Equal(0, GitRaw($"--git-dir=\"{shadow}\" update-ref {oldRef} {snapshot.Commit}"));

        await _service.CleanupAsync();

        Assert.NotEqual(0, GitRaw($"--git-dir=\"{shadow}\" show-ref --verify --quiet {oldRef}"));
    }

    [Fact]
    public async Task NonGitWorkspaceStaysDisabled()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace, "x.txt"), "x\n");

        var snapshot = await _service.SnapshotAsync("非 Git", "s-1", "m");

        Assert.False(snapshot.Recorded);
        Assert.Contains("非 Git 工作区", snapshot.Note);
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

        var snapshot = await _service.SnapshotAsync("过滤", "s-1", "m");
        Assert.True(snapshot.Recorded, snapshot.Note);

        var shadow = Path.Combine(_service.Root, "shadow.git");
        var names = ProcessOut($"--git-dir=\"{shadow}\" ls-tree -r --name-only {snapshot.Commit}", _workspace);
        Assert.Contains("keep.txt", names);
        Assert.DoesNotContain("blob.bin", names);
        Assert.DoesNotContain("big.txt", names);
    }

    [Fact]
    public async Task BaselineOfFileComesFromPreviousTurn()
    {
        InitGit();
        var file = Path.Combine(_workspace, "d.txt");
        await File.WriteAllTextAsync(file, "before\n");
        var first = await _service.SnapshotAsync("before", "s-1", "m");
        Assert.True(first.Recorded, first.Note);

        await File.WriteAllTextAsync(file, "after\n");
        var baseline = await _service.BaselineOfFileAsync(file);

        Assert.Equal("before\n", baseline);
        // 工作区外路径不读影子仓库。
        Assert.Null(await _service.BaselineOfFileAsync(Path.Combine(Path.GetTempPath(), "outside.txt")));
    }

    [Fact]
    public async Task RestoreRefusesWhenUntrackedFileAppearedAfterSnapshot()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "tracked.txt"), "v1\n");
        var snapshot = await _service.SnapshotAsync("v1", "s-1", "m");
        Assert.True(snapshot.Recorded, snapshot.Note);

        // 快照之后新建的未跟踪文件：恢复会把它当成快照后的新内容，拒绝覆盖。
        await File.WriteAllTextAsync(Path.Combine(_workspace, "fresh.txt"), "later\n");
        var restored = await _service.RestoreAsync(snapshot.Commit);

        Assert.False(restored.Ok);
        Assert.Contains("拒绝覆盖", restored.Message);
        Assert.True(File.Exists(Path.Combine(_workspace, "fresh.txt")));
    }

    [Fact]
    public async Task ChangesAsyncReportsAddModifyDelete()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "edit.txt"), "one\n");
        await File.WriteAllTextAsync(Path.Combine(_workspace, "drop.txt"), "gone\n");
        var first = await _service.SnapshotAsync("base", "s-1", "m");
        Assert.True(first.Recorded, first.Note);

        await File.WriteAllTextAsync(Path.Combine(_workspace, "edit.txt"), "one\ntwo\n");
        File.Delete(Path.Combine(_workspace, "drop.txt"));
        await File.WriteAllTextAsync(Path.Combine(_workspace, "added.txt"), "new\n");
        var second = await _service.SnapshotAsync("change", "s-2", "m");
        Assert.True(second.Recorded, second.Note);

        var changes = await _service.ChangesAsync(first.Commit, second.Commit);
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
    public async Task FirstSnapshotIsBaselineWithoutTurnChanges()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "existing.txt"), "base\n");
        var first = await _service.SnapshotAsync("first", "s-1", "m");
        Assert.True(first.Recorded, first.Note);
        Assert.Equal("", first.PrevCommit);

        // 首轮没有可归属的写前状态：不能把整库算成新增（否则撤销会删除所有既有文件）。
        Assert.Empty(await _service.ChangesAsync(first.PrevCommit, first.Commit));
    }

    [Fact]
    public async Task UndoRestoresModifiedFileByteExactIncludingBom()
    {
        InitGit();
        var file = Path.Combine(_workspace, "bom.txt");
        // UTF-8 BOM + CRLF：撤销必须按字节还原，不能把 BOM 或换行改掉。
        byte[] original = [0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i', 0x0D, 0x0A];
        await File.WriteAllBytesAsync(file, original);
        var first = await _service.SnapshotAsync("base", "s-1", "m");
        Assert.True(first.Recorded, first.Note);

        await File.WriteAllTextAsync(file, "changed\n");
        var second = await _service.SnapshotAsync("change", "s-2", "m");
        Assert.True(second.Recorded, second.Note);

        var undone = await _service.UndoFileAsync(first.Commit, second.Commit, "bom.txt", existedBefore: true);

        Assert.True(undone.Ok, undone.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task UndoDeletesFileCreatedInTurn()
    {
        InitGit();
        await File.WriteAllTextAsync(Path.Combine(_workspace, "keep.txt"), "base\n");
        var first = await _service.SnapshotAsync("base", "s-1", "m");
        Assert.True(first.Recorded, first.Note);

        var created = Path.Combine(_workspace, "new.txt");
        await File.WriteAllTextAsync(created, "added\n");
        var second = await _service.SnapshotAsync("add", "s-2", "m");
        Assert.True(second.Recorded, second.Note);

        var undone = await _service.UndoFileAsync(first.Commit, second.Commit, "new.txt", existedBefore: false);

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

    private void InitGit() => Assert.Equal(0, GitRaw($"init --quiet \"{_workspace}\""));

    private static string GitOut(string cwd, params string[] args) => ProcessOut(string.Join(' ', args), cwd);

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

    private static int GitRaw(string args, string? cwd = null) => Process("git", args, cwd);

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
