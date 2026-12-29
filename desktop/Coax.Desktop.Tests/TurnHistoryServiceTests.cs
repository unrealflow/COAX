using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 回合快照：跳过 / 超时基线不得让序号回退，慢 git 超时后进入冷却、冷却结束可重试。
/// </summary>
public sealed class TurnHistoryServiceTests : IDisposable
{
    private readonly string _root;
    private readonly List<string> _workspaces = [];

    public TurnHistoryServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-turn-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var workspace in _workspaces)
        {
            DeleteTree(workspace);
            DeleteTree(TurnHistoryService.RootFor(workspace));
        }
        DeleteTree(_root);
    }

    [Fact]
    public async Task EndTurn_Skipped_Baseline_Increments_Sequence_Instead_Of_Zero()
    {
        var repo = NewGitRepo();
        var logs = new List<string>();
        using var service = new TurnHistoryService(repo, line => { lock (logs) logs.Add(line); })
        {
            EndTurnWorkTimeoutOverrideMs = 5000,
        };
        Directory.CreateDirectory(service.Root);
        File.WriteAllText(Path.Combine(service.Root, "state.json"),
            new JsonObject { ["workspace"] = repo, ["sequence"] = 3 }.ToJsonString());

        var result = await service.EndTurnAsync("hello", "t-skip", "model",
            TurnBaseline.Skipped("t-skip", "基线超时（>1200ms）"));

        Assert.True(result.Recorded, result.Note);
        Assert.EndsWith("-0004-end", result.Ref, StringComparison.Ordinal);
        Assert.DoesNotContain("-0000-", result.Ref, StringComparison.Ordinal);
        var state = JsonNode.Parse(File.ReadAllText(Path.Combine(service.Root, "state.json")))!.AsObject();
        Assert.Equal(4, state["sequence"]!.GetValue<int>());
        var turns = await service.ListAsync();
        Assert.Contains(turns, turn => turn.Ref.EndsWith("-0004-end", StringComparison.Ordinal) &&
                                       turn.BaseRef.Length == 0);
        Assert.DoesNotContain(turns, turn => turn.Ref.Contains("-0000-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CaptureBaseline_Timeout_Enters_Cooldown_Then_Retries_After_Expiry()
    {
        var repo = NewGitRepo();
        var logs = new List<string>();
        using var service = new TurnHistoryService(repo, line => { lock (logs) logs.Add(line); })
        {
            BaselineTimeoutOverrideMs = 600,
            BaselineCooldownOverrideMs = 150,
        };
        try
        {
            // 首次慢 git：超时降级并进入冷却；超时与失败合并一行，不各打一行。
            service.GitDelayOnceMs = 2000;
            var first = await service.CaptureBaselineAsync("hello", "t1", "model");
            Assert.False(first.Recorded);
            Assert.Contains("Baseline timed out", first.Note, StringComparison.Ordinal);
            lock (logs)
            {
                Assert.Equal(1, logs.Count(line => line.Contains("回合基线失败", StringComparison.Ordinal)));
                Assert.DoesNotContain(logs, line => line.StartsWith("回合基线超时", StringComparison.Ordinal));
            }

            // 冷却期内直接跳过，不再等待超时。
            var second = await service.CaptureBaselineAsync("hello", "t2", "model");
            Assert.False(second.Recorded);
            Assert.Equal("cooldown", second.Note);

            // 条件轮询等冷却结束（不写死 Delay，避免慢机抖动）。
            await WaitUntilAsync(() => !service.InBaselineCooldownForTest, "第一次冷却结束");
            service.GitDelayOnceMs = 2000;
            var third = await service.CaptureBaselineAsync("hello", "t3", "model");
            Assert.False(third.Recorded);
            Assert.Contains("Baseline timed out", third.Note, StringComparison.Ordinal);
            var fourth = await service.CaptureBaselineAsync("hello", "t4", "model");
            Assert.False(fourth.Recorded);
            Assert.Equal("cooldown", fourth.Note);
            lock (logs)
            {
                // 30s 节流：第二次失败不重复刷失败日志。
                Assert.Equal(1, logs.Count(line => line.Contains("回合基线失败", StringComparison.Ordinal)));
            }

            // 再次冷却结束后恢复正常记录（放宽超时，避免慢机误判）。
            await WaitUntilAsync(() => !service.InBaselineCooldownForTest, "第二次冷却结束");
            service.BaselineTimeoutOverrideMs = 5000;
            var fifth = await service.CaptureBaselineAsync("hello", "t5", "model");
            Assert.True(fifth.Recorded, fifth.Note);
            Assert.Equal(1, fifth.Sequence);
            lock (logs)
            {
                Assert.Contains(logs, line => line.Contains("冷却", StringComparison.Ordinal));
            }
        }
        finally
        {
            service.GitDelayOnceMs = 0;
        }
    }

    [Fact]
    public async Task EndTurn_Twice_SameSecond_EndRefs_Coexist()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 5000,
            EndTurnWorkTimeoutOverrideMs = 5000,
            FixedUtcNowForTest = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        var baseline = await service.CaptureBaselineAsync("first", "t1", "model");
        Assert.True(baseline.Recorded, baseline.Note);

        File.WriteAllText(Path.Combine(repo, "note.txt"), "second\n");
        var first = await service.EndTurnAsync("first", "t1", "model", baseline);
        Assert.True(first.Recorded, first.Note);
        Assert.Equal("refs/turns/20260101T000000Z-0001-end", first.Ref);

        File.WriteAllText(Path.Combine(repo, "note.txt"), "third\n");
        var second = await service.EndTurnAsync("second", "t2", "model",
            TurnBaseline.Skipped("t2", "基线超时（>1200ms）"));
        Assert.True(second.Recorded, second.Note);
        Assert.Equal("refs/turns/20260101T000000Z-0002-end", second.Ref);

        var turns = await service.ListAsync();
        Assert.Contains(turns, turn => turn.Ref == "turns/20260101T000000Z-0001-end");
        Assert.Contains(turns, turn => turn.Ref == "turns/20260101T000000Z-0002-end");
    }

    [Fact]
    public async Task CaptureBaseline_RealRepoProbeTimeout_Is_Not_Cached()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 3000,
            BaselineCooldownOverrideMs = 0,
        };
        var probeCalls = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (args.Length >= 2 && args[0] == "rev-parse" && args[1] == "--show-toplevel")
            {
                Interlocked.Increment(ref probeCalls);
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(-1, "", "git 超时", TimedOut: true));
            }
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var first = await service.CaptureBaselineAsync("hello", "t1", "model");
        Assert.False(first.Recorded);
        Assert.Contains("Cannot locate the Git repository root", first.Note, StringComparison.Ordinal);
        Assert.False(service.RealRepoResolvedForTest);
        Assert.Equal(1, Volatile.Read(ref probeCalls));

        service.GitRunnerOverride = null;
        var second = await service.CaptureBaselineAsync("hello", "t2", "model");
        Assert.True(second.Recorded, second.Note);
        Assert.True(service.RealRepoResolvedForTest);
        Assert.Equal(1, second.Sequence);
    }

    [Fact]
    public async Task Cleanup_PruneMeta_RefsFailure_Does_Not_Delete_Meta()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { }) { CleanupTimeoutOverrideMs = 10_000 };
        var metaDir = Path.Combine(service.Root, "meta");
        Directory.CreateDirectory(metaDir);
        var metaFile = Path.Combine(metaDir, "deadbeef.json");
        File.WriteAllText(metaFile, "{}");
        service.GitRunnerOverride = (args, _) =>
        {
            if (args.Contains("for-each-ref") && args.Contains("--format=%(objectname)"))
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(1, "", "refs fail"));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var ok = await service.CleanupAsync();
        Assert.False(ok);
        Assert.True(File.Exists(metaFile));
    }

    [Fact]
    public async Task EndTurn_WorkBudget_Timeout_Returns_Skipped()
    {
        var repo = NewGitRepo();
        var logs = new List<string>();
        using var service = new TurnHistoryService(repo, line => { lock (logs) logs.Add(line); })
        {
            EndTurnWorkTimeoutOverrideMs = 400,
        };
        service.GitRunnerOverride = async (args, token) =>
        {
            if (args.Contains("--porcelain=v1"))
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            return null;
        };

        var clock = Stopwatch.StartNew();
        var result = await service.EndTurnAsync("hello", "t1", "model",
            TurnBaseline.Skipped("t1", "skip"));
        clock.Stop();

        Assert.False(result.Recorded);
        Assert.Contains("Turn end timed out", result.Note, StringComparison.Ordinal);
        Assert.True(clock.ElapsedMilliseconds < 5000, "耗时 " + clock.ElapsedMilliseconds);
        lock (logs)
        {
            Assert.Contains(logs, line => line.Contains("回合结束快照超时", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task DeferredCleanup_Failure_Resets_Flag_And_Retries_Next_EndTurn()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            EndTurnWorkTimeoutOverrideMs = 5000,
            CleanupTimeoutOverrideMs = 10_000,
            DeferredCleanupRetryOverrideMs = 0,
        };
        service.Start();
        var listCalls = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (args.Contains("for-each-ref") && args.Contains("--format=%(refname)"))
            {
                if (Interlocked.Increment(ref listCalls) == 1)
                    return Task.FromResult<TurnHistoryService.GitRun?>(
                        new TurnHistoryService.GitRun(1, "", "cleanup fail"));
            }
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var first = await service.EndTurnAsync("a", "t1", "model", TurnBaseline.Skipped("t1", "skip"));
        Assert.True(first.Recorded, first.Note);
        var cleanup1 = service.DeferredCleanupTaskForTest;
        Assert.NotNull(cleanup1);
        await cleanup1!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, service.DeferredCleanupAttemptsForTest);
        Assert.Equal(1, Volatile.Read(ref listCalls));

        File.WriteAllText(Path.Combine(repo, "note.txt"), "second\n");
        var second = await service.EndTurnAsync("b", "t2", "model", TurnBaseline.Skipped("t2", "skip"));
        Assert.True(second.Recorded, second.Note);
        var cleanup2 = service.DeferredCleanupTaskForTest;
        Assert.NotNull(cleanup2);
        await cleanup2!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, service.DeferredCleanupAttemptsForTest);
        Assert.Equal(2, Volatile.Read(ref listCalls));

        File.WriteAllText(Path.Combine(repo, "note.txt"), "third\n");
        var third = await service.EndTurnAsync("c", "t3", "model", TurnBaseline.Skipped("t3", "skip"));
        Assert.True(third.Recorded, third.Note);
        Assert.Equal(2, service.DeferredCleanupAttemptsForTest);
        Assert.Equal(2, Volatile.Read(ref listCalls));
    }

    [Fact]
    public async Task EnsureRepository_CorruptShadow_Rebuilds_And_SetsVerified()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 5000,
            BaselineCooldownOverrideMs = 0,
        };
        var shadow = Path.Combine(service.Root, "shadow.git");
        Directory.CreateDirectory(shadow);
        File.WriteAllText(Path.Combine(shadow, "junk.txt"), "broken");
        var checks = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (IsBareCheck(args) && Interlocked.Increment(ref checks) == 1)
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(128, "", "fatal: not a git repository: " + args[0]));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var result = await service.CaptureBaselineAsync("hello", "t1", "model");

        Assert.True(result.Recorded, result.Note);
        Assert.True(service.RepoVerifiedForTest);
        Assert.Equal(2, checks);
        Assert.False(File.Exists(Path.Combine(shadow, "junk.txt")));
        Assert.True(File.Exists(Path.Combine(shadow, "HEAD")));
    }

    [Fact]
    public async Task EnsureRepository_DeleteFailure_DoesNotSetVerified_AndCanRetry()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 5000,
            BaselineCooldownOverrideMs = 0,
        };
        var shadow = Path.Combine(service.Root, "shadow.git");
        Directory.CreateDirectory(shadow);
        var locked = Path.Combine(shadow, "locked.txt");
        File.WriteAllText(locked, "x");
        var checks = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (IsBareCheck(args) && Interlocked.Increment(ref checks) == 1)
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(128, "", "fatal: not a git repository: " + args[0]));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        using (var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var first = await service.CaptureBaselineAsync("hello", "t1", "model");
            Assert.False(first.Recorded);
            Assert.False(service.RepoVerifiedForTest);
            Assert.True(File.Exists(locked));
        }

        var second = await service.CaptureBaselineAsync("hello", "t2", "model");
        Assert.True(second.Recorded, second.Note);
        Assert.True(service.RepoVerifiedForTest);
        Assert.False(File.Exists(locked));
    }

    [Fact]
    public async Task EnsureRepository_JunctionOutsideRoot_RefusesDelete_And_NotVerified()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 5000,
            BaselineCooldownOverrideMs = 0,
        };
        var shadow = Path.Combine(service.Root, "shadow.git");
        var outside = Path.Combine(_root, "outside-shadow");
        Directory.CreateDirectory(service.Root);
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        var link = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "/c", "mklink", "/J", shadow, outside },
        })!;
        link.WaitForExit(5000);
        Assert.Equal(0, link.ExitCode);
        try
        {
            var result = await service.CaptureBaselineAsync("hello", "t1", "model");

            Assert.False(result.Recorded);
            Assert.False(service.RepoVerifiedForTest);
            Assert.True(File.Exists(sentinel));
            Assert.True(Directory.Exists(outside));
        }
        finally
        {
            try { if (Directory.Exists(shadow)) Directory.Delete(shadow, recursive: false); }
            catch (Exception) { /* 临时目录由 Dispose 清理 */ }
        }
    }

    [Fact]
    public async Task EnsureRepository_IndeterminateCheck_DoesNotDelete_OrSetVerified()
    {
        var repo = NewGitRepo();
        var logs = new List<string>();
        using var service = new TurnHistoryService(repo, line => { lock (logs) logs.Add(line); })
        {
            BaselineTimeoutOverrideMs = 5000,
            BaselineCooldownOverrideMs = 0,
        };
        var shadow = Path.Combine(service.Root, "shadow.git");
        Directory.CreateDirectory(shadow);
        var sentinel = Path.Combine(shadow, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        var checks = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (IsBareCheck(args) && Interlocked.Increment(ref checks) == 1)
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(-1, "", "git 超时", TimedOut: true));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var first = await service.CaptureBaselineAsync("hello", "t1", "model");

        Assert.False(first.Recorded);
        Assert.Contains("Shadow repository unavailable", first.Note, StringComparison.Ordinal);
        lock (logs) Assert.Contains(logs, line => line.Contains("不确定", StringComparison.Ordinal));
        Assert.False(service.RepoVerifiedForTest);
        Assert.True(File.Exists(sentinel));

        var second = await service.CaptureBaselineAsync("hello", "t2", "model");
        Assert.True(second.Recorded, second.Note);
        Assert.True(service.RepoVerifiedForTest);
        Assert.False(File.Exists(sentinel));
    }

    [Theory]
    [InlineData("fatal: detected dubious ownership in repository at 'X'")]
    [InlineData("fatal: unable to read config file 'C:/Users/x/.gitconfig': Permission denied")]
    [InlineData("fatal: bad config line 1 in file C:/Users/x/.gitconfig")]
    [InlineData("fatal: Out of memory, malloc failed")]
    public async Task EnsureRepository_EnvironmentFatal_IsIndeterminate_DoesNotDelete(string message)
    {
        var repo = NewGitRepo();
        var logs = new List<string>();
        using var service = new TurnHistoryService(repo, line => { lock (logs) logs.Add(line); })
        {
            BaselineTimeoutOverrideMs = 5000,
            BaselineCooldownOverrideMs = 0,
        };
        var shadow = Path.Combine(service.Root, "shadow.git");
        Directory.CreateDirectory(shadow);
        var sentinel = Path.Combine(shadow, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        var checks = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (IsBareCheck(args) && Interlocked.Increment(ref checks) == 1)
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(128, "", message));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var first = await service.CaptureBaselineAsync("hello", "t1", "model");

        Assert.False(first.Recorded);
        Assert.Contains("Shadow repository unavailable", first.Note, StringComparison.Ordinal);
        Assert.False(service.RepoVerifiedForTest);
        Assert.True(File.Exists(sentinel));
        lock (logs) Assert.Contains(logs, line => line.Contains("不确定", StringComparison.Ordinal));

        var second = await service.CaptureBaselineAsync("hello", "t2", "model");
        Assert.True(second.Recorded, second.Note);
        Assert.True(service.RepoVerifiedForTest);
        Assert.False(File.Exists(sentinel));
    }

    [Theory]
    [InlineData("fatal: not a git repository: 'X'")]
    [InlineData("fatal: invalid gitfile format: X/.git")]
    [InlineData("fatal: bad object HEAD")]
    [InlineData("fatal: bad tree object deadbeef")]
    public async Task EnsureRepository_ExplicitCorruption_DeletesAndRebuilds(string message)
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 5000,
            BaselineCooldownOverrideMs = 0,
        };
        var shadow = Path.Combine(service.Root, "shadow.git");
        Directory.CreateDirectory(shadow);
        var sentinel = Path.Combine(shadow, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        var checks = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (IsBareCheck(args) && Interlocked.Increment(ref checks) == 1)
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(128, "", message));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var result = await service.CaptureBaselineAsync("hello", "t1", "model");

        Assert.True(result.Recorded, result.Note);
        Assert.True(service.RepoVerifiedForTest);
        Assert.Equal(2, checks);
        Assert.False(File.Exists(sentinel));
    }

    [Fact]
    public async Task ListAsync_TruncatedOutput_ReturnsEmpty()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 5000,
            EndTurnWorkTimeoutOverrideMs = 5000,
        };
        var baseline = await service.CaptureBaselineAsync("hello", "t1", "model");
        Assert.True(baseline.Recorded, baseline.Note);
        File.WriteAllText(Path.Combine(repo, "note.txt"), "second\n");
        var end = await service.EndTurnAsync("hello", "t1", "model", baseline);
        Assert.True(end.Recorded, end.Note);
        Assert.NotEmpty(await service.ListAsync());

        service.GitRunnerOverride = (args, _) => args.Contains("for-each-ref")
            ? Task.FromResult<TurnHistoryService.GitRun?>(
                new TurnHistoryService.GitRun(0, "", "", StdoutTruncated: true))
            : Task.FromResult<TurnHistoryService.GitRun?>(null);

        Assert.Empty(await service.ListAsync());
    }

    [Fact]
    public async Task CaptureBaseline_TruncatedStatus_EntersCooldown()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 5000,
            BaselineCooldownOverrideMs = 60_000,
        };
        service.GitRunnerOverride = (args, _) =>
        {
            if (args.Contains("--porcelain=v1"))
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(0, "", "", StdoutTruncated: true));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var result = await service.CaptureBaselineAsync("hello", "t1", "model");

        Assert.False(result.Recorded);
        Assert.Contains("status output incomplete", result.Note, StringComparison.Ordinal);
        Assert.True(service.InBaselineCooldownForTest);
    }

    [Fact]
    public async Task CaptureBaseline_GateTimeout_Logs_But_DoesNotEnterCooldown()
    {
        var repo = NewGitRepo();
        var logs = new List<string>();
        using var service = new TurnHistoryService(repo, line => { lock (logs) logs.Add(line); })
        {
            BaselineTimeoutOverrideMs = 400,
            BaselineCooldownOverrideMs = 60_000,
            CleanupTimeoutOverrideMs = 10_000,
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.GitRunnerOverride = async (args, _) =>
        {
            if (args.Contains("for-each-ref") && args.Contains("--format=%(refname)"))
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return new TurnHistoryService.GitRun(0, "", "");
            }
            return null;
        };

        var holder = service.CleanupAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var baseline = await service.CaptureBaselineAsync("hello", "t1", "model");

            Assert.False(baseline.Recorded);
            Assert.Contains("Baseline timed out waiting for the snapshot queue", baseline.Note, StringComparison.Ordinal);
            Assert.False(service.InBaselineCooldownForTest);
            lock (logs)
            {
                Assert.Contains(logs, line => line.Contains("等待快照队列超时", StringComparison.Ordinal));
            }
        }
        finally
        {
            release.TrySetResult();
            await holder.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task PruneMeta_TruncatedRefs_DoesNotDeleteMeta()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { }) { CleanupTimeoutOverrideMs = 10_000 };
        var metaDir = Path.Combine(service.Root, "meta");
        Directory.CreateDirectory(metaDir);
        var metaFile = Path.Combine(metaDir, "deadbeef.json");
        File.WriteAllText(metaFile, "{}");
        service.GitRunnerOverride = (args, _) =>
        {
            if (args.Contains("for-each-ref") && args.Contains("--format=%(objectname)"))
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(0, "", "", StdoutTruncated: true));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var ok = await service.CleanupAsync();

        Assert.False(ok);
        Assert.True(File.Exists(metaFile));
    }

    [Fact]
    public async Task IsGitWorkspace_TruncatedProbe_IsNotCached()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { });
        var calls = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (args.Contains("--is-inside-work-tree") && Interlocked.Increment(ref calls) == 1)
                return Task.FromResult<TurnHistoryService.GitRun?>(
                    new TurnHistoryService.GitRun(0, "", "", StdoutTruncated: true));
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        Assert.False(await service.CheckGitWorkspaceAsync());
        Assert.True(await service.CheckGitWorkspaceAsync());
    }

    [Fact]
    public async Task CaptureBaseline_RealRepoProbeTruncated_IsNotCached()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            BaselineTimeoutOverrideMs = 5000,
            BaselineCooldownOverrideMs = 0,
        };
        var calls = 0;
        service.GitRunnerOverride = (args, _) =>
        {
            if (args.Length >= 2 && args[0] == "rev-parse" && args[1] == "--show-toplevel")
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 1)
                    return Task.FromResult<TurnHistoryService.GitRun?>(
                        new TurnHistoryService.GitRun(0, "", "", StdoutTruncated: true));
                if (n == 2)
                    return Task.FromResult<TurnHistoryService.GitRun?>(new TurnHistoryService.GitRun(0, "", ""));
            }
            return Task.FromResult<TurnHistoryService.GitRun?>(null);
        };

        var first = await service.CaptureBaselineAsync("hello", "t1", "model");
        Assert.False(first.Recorded);
        Assert.Contains("Cannot locate the Git repository root", first.Note, StringComparison.Ordinal);
        Assert.False(service.RealRepoResolvedForTest);

        // top 为空同样不缓存，后续探测仍可成功。
        var empty = await service.CaptureBaselineAsync("hello", "t2", "model");
        Assert.False(empty.Recorded);
        Assert.False(service.RealRepoResolvedForTest);

        var third = await service.CaptureBaselineAsync("hello", "t3", "model");
        Assert.True(third.Recorded, third.Note);
        Assert.True(service.RealRepoResolvedForTest);
    }

    [Fact]
    public async Task EndTurn_Paused_Skip_StillTriggersDeferredCleanup()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            Paused = true,
            CleanupTimeoutOverrideMs = 10_000,
        };
        service.Start();

        var result = await service.EndTurnAsync("hello", "t1", "model", TurnBaseline.Skipped("t1", "skip"));

        Assert.False(result.Recorded);
        Assert.Contains("Turn snapshots paused", result.Note, StringComparison.Ordinal);
        await WaitUntilAsync(() => service.DeferredCleanupAttemptsForTest == 1, "延后清理触发");
        var task = service.DeferredCleanupTaskForTest;
        Assert.NotNull(task);
        await task!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, service.CleanupRunsForTest);
    }

    [Fact]
    public async Task DeferredCleanup_ConcurrentTrigger_And_Backoff_AreAtomic()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { })
        {
            DeferredCleanupRetryOverrideMs = 300,
            CleanupTimeoutOverrideMs = 10_000,
        };
        service.Start();
        var listCalls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.GitRunnerOverride = async (args, _) =>
        {
            if (args.Contains("for-each-ref") && args.Contains("--format=%(refname)") &&
                Interlocked.Increment(ref listCalls) == 1)
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return new TurnHistoryService.GitRun(1, "", "cleanup fail");
            }
            return null;
        };

        service.TriggerDeferredCleanupForTest();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => service.TriggerDeferredCleanupForTest())));
        Assert.Equal(1, service.DeferredCleanupAttemptsForTest);
        Assert.Equal(1, service.CleanupRunsForTest);

        release.TrySetResult();
        var first = service.DeferredCleanupTaskForTest;
        Assert.NotNull(first);
        await first!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, service.CleanupRunsForTest);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => service.TriggerDeferredCleanupForTest())));
        await Task.Delay(80);
        Assert.Equal(1, service.DeferredCleanupAttemptsForTest);
        Assert.Equal(1, service.CleanupRunsForTest);

        await Task.Delay(400);
        service.TriggerDeferredCleanupForTest();
        var second = service.DeferredCleanupTaskForTest;
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        await second!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, service.DeferredCleanupAttemptsForTest);
        Assert.Equal(2, service.CleanupRunsForTest);
    }

    [Fact]
    public async Task RunGitProcess_NormalExit_WithHeldPipe_SetsStdoutTruncated()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { });
        var pidFile = Path.Combine(_root, "hold.pid");
        var holdScript = WritePs1("hold.ps1",
            $"[System.IO.File]::WriteAllText('{pidFile}', [string]$PID)\nStart-Sleep -Seconds 30\n");
        try
        {
            var clock = Stopwatch.StartNew();
            var run = await service.RunGitProcessForTestAsync(CmdHoldInfo("hold", holdScript), CancellationToken.None);
            clock.Stop();

            Assert.True(run.StdoutTruncated, "应置截断标志");
            Assert.True(run.OutputIncomplete);
            Assert.True(clock.ElapsedMilliseconds < 10_000, "耗时 " + clock.ElapsedMilliseconds);
        }
        finally
        {
            if (TryReadPid(pidFile) is { } pid) KillPid(pid);
        }
    }

    [Fact]
    public async Task RunGitBytes_ProcessExitedWithHeldPipe_RespectsDeadline()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { }) { GitTimeoutOverrideMs = 800 };
        var pidFile = Path.Combine(_root, "hold-bytes.pid");
        var holdScript = WritePs1("hold-bytes.ps1",
            $"[System.IO.File]::WriteAllText('{pidFile}', [string]$PID)\nStart-Sleep -Seconds 30\n");
        try
        {
            var clock = Stopwatch.StartNew();
            var bytes = await service.RunGitBytesProcessForTestAsync(CmdHoldInfo("hold-bytes", holdScript), CancellationToken.None);
            clock.Stop();

            Assert.Null(bytes);
            Assert.True(clock.ElapsedMilliseconds < 10_000, "耗时 " + clock.ElapsedMilliseconds);
        }
        finally
        {
            if (TryReadPid(pidFile) is { } pid) KillPid(pid);
        }
    }

    [Fact]
    public async Task RunGitProcess_Timeout_KillsProcessTree()
    {
        var repo = NewGitRepo();
        // 超时必须覆盖脚本里 Start-Process 冷启动（runner 上 > 2 s）：先父进程被 2 s 杀掉，
        // 子进程还没起来，pid 文件永远不会写，断言等的是不存在的进程。
        using var service = new TurnHistoryService(repo, _ => { }) { GitTimeoutOverrideMs = 8000 };
        var pidFile = Path.Combine(_root, "timeout.pid");
        var script = WritePs1("parent-timeout.ps1",
            "$child = Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 30' " +
            "-WindowStyle Hidden -PassThru\n" +
            $"Set-Content -LiteralPath '{pidFile}' -Value $child.Id\nStart-Sleep -Seconds 30\n");
        try
        {
            var clock = Stopwatch.StartNew();
            var run = await service.RunGitProcessForTestAsync(PsInfo(script), CancellationToken.None);
            clock.Stop();

            Assert.True(run.TimedOut, "应超时");
            Assert.True(clock.ElapsedMilliseconds < 20_000, "耗时 " + clock.ElapsedMilliseconds);
            await WaitUntilAsync(() => TryReadPid(pidFile) is not null, "子进程写 pid", 5000);
            var childPid = TryReadPid(pidFile);
            Assert.NotNull(childPid);
            await WaitUntilAsync(() => !IsProcessAlive(childPid!.Value), "子进程被杀死", 5000);
        }
        finally
        {
            if (TryReadPid(pidFile) is { } pid) KillPid(pid);
        }
    }

    [Fact]
    public async Task RunGitBytes_Timeout_KillsProcessTree()
    {
        var repo = NewGitRepo();
        using var service = new TurnHistoryService(repo, _ => { }) { GitTimeoutOverrideMs = 8000 };
        var pidFile = Path.Combine(_root, "timeout-bytes.pid");
        var script = WritePs1("parent-timeout-bytes.ps1",
            "$child = Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 30' " +
            "-WindowStyle Hidden -PassThru\n" +
            $"Set-Content -LiteralPath '{pidFile}' -Value $child.Id\nStart-Sleep -Seconds 30\n");
        try
        {
            var clock = Stopwatch.StartNew();
            var bytes = await service.RunGitBytesProcessForTestAsync(PsInfo(script), CancellationToken.None);
            clock.Stop();

            Assert.Null(bytes);
            Assert.True(clock.ElapsedMilliseconds < 20_000, "耗时 " + clock.ElapsedMilliseconds);
            await WaitUntilAsync(() => TryReadPid(pidFile) is not null, "子进程写 pid", 5000);
            var childPid = TryReadPid(pidFile);
            Assert.NotNull(childPid);
            await WaitUntilAsync(() => !IsProcessAlive(childPid!.Value), "子进程被杀死", 5000);
        }
        finally
        {
            if (TryReadPid(pidFile) is { } pid) KillPid(pid);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("等待超时：" + what);
            await Task.Delay(10);
        }
    }

    private string NewGitRepo()
    {
        var dir = Path.Combine(_root, "repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        RunGit(dir, "init", "--quiet");
        File.WriteAllText(Path.Combine(dir, "note.txt"), "first\n");
        var full = Path.GetFullPath(dir);
        _workspaces.Add(full);
        return full;
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("git 未启动");
        var err = process.StandardError.ReadToEnd();
        process.WaitForExit(10_000);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("git 失败：" + err);
    }

    private static bool IsBareCheck(string[] args) =>
        args.Length >= 3 && args[0].StartsWith("--git-dir=", StringComparison.Ordinal) &&
        args[1] == "rev-parse" && args[2] == "--git-dir";

    private string WritePs1(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static ProcessStartInfo PsInfo(string scriptPath)
    {
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-ExecutionPolicy");
        info.ArgumentList.Add("Bypass");
        info.ArgumentList.Add("-File");
        info.ArgumentList.Add(scriptPath);
        return info;
    }

    private ProcessStartInfo CmdHoldInfo(string name, string holdScript)
    {
        var batch = WritePs1(name + ".cmd",
            "@echo off\r\n" +
            $"start \"\" /b powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{holdScript}\"\r\n" +
            "echo hello\r\n");
        var info = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("/c");
        info.ArgumentList.Add(batch);
        return info;
    }

    private static int? TryReadPid(string pidFile)
    {
        try
        {
            if (!File.Exists(pidFile)) return null;
            var text = File.ReadAllText(pidFile).Trim();
            return int.TryParse(text, out var pid) ? pid : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void KillPid(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // 已退出
        }
    }

    private static void DeleteTree(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, FileAttributes.Normal);
                }
                catch (Exception)
                {
                    // 单个文件清理失败交给下面 Directory.Delete 报错。
                }
            }
            Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // 清理失败不拦测试：临时目录由系统回收。
        }
    }
}
