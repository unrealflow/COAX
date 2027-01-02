using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// R1 / R4 / R6 / R8 / R9 回归场景（零额度、不碰真实配置）：
/// 回滚只覆盖自己写下的内容、外部修改转冲突、hunk 还原只动这一块；
/// 记忆与 cron 的共享文件能读外部追加、损坏文件被隔离、写入是整份替换；
/// 进程额度是客户端级租约、单行超限只截断该行。
/// </summary>
public static class R1Scenario
{
    /// <summary>本次 r1 的逐项结果（Check 写入；汇总行据此给出字面 12/12）。</summary>
    private static readonly List<(string Tag, bool Ok)> Results = [];

    /// <summary>最初设计的 12 项核心回归（history：.vscode/.wci/memory/store.md「12 项检查」）。</summary>
    private static readonly string[] CoreChecks =
    [
        "R1-WHOLE-UNDO", "R1-WHOLE-CONFLICT", "R1-NEWFILE-CONFLICT", "R1-NEWFILE-UNDO",
        "R1-HUNK-SCOPE", "R1-HUNK-THEN-UNDO-CONFLICT", "R9-MEMORY-APPEND", "R9-MEMORY-FRESHNESS",
        "R9-MEMORY-CORRUPT", "R8-CRON-SCOPE", "R8-CRON-PERSIST", "R9-CRON-ATOMIC",
    ];

    public static async Task RunAsync(string cwd, List<string> failures)
    {
        lock (Results) Results.Clear();
        var root = Path.Combine(Path.GetTempPath(), "coax-r1-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            await RollbackWholeFileAsync(root, failures);
            await RollbackNewFileAsync(root, failures);
            await RevertHunkKeepsExternalEditAsync(root, failures);
            await RevertHunkShiftedAsync(root, failures);
            MemoryStoreScenario(root, failures);
            MemoryLockScenario(root, failures);
            MemoryOverwriteScenario(root, failures);
            CronStoreScenario(root, failures);
            ProcessBudgetScenario(failures);
            RowCapScenario(failures);
        }
        catch (Exception ex)
        {
            failures.Add($"r1: 场景异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
            ReportSummary();
        }
    }

    /// <summary>
    /// 汇总口径：逐项断言 + 最初 12 项核心回归的字面 12/12（新增检查只会让总数变多）。
    /// </summary>
    private static void ReportSummary()
    {
        lock (Results)
        {
            var total = Results.Count;
            var passed = Results.Count(r => r.Ok);
            var corePassed = CoreChecks.Count(tag => Results.Any(r => r.Tag == tag && r.Ok));
            Console.WriteLine($"  [R1-SUMMARY] {(passed == total ? "PASS" : "FAIL")} " +
                              $"{passed}/{total} checks PASS; core 12/12 {(corePassed == 12 ? "PASS" : $"FAIL ({corePassed}/12)")}");
        }
    }

    private static async Task RollbackWholeFileAsync(string root, List<string> failures)
    {
        var (path, entry, tracker) = Seed(root, "whole.txt", "old-a\nold-b\n", "new-a\nnew-b\n");
        await tracker.UndoAsync(entry);
        var text = File.ReadAllText(path);
        Check(failures, "R1-WHOLE-UNDO", SameLines(text, "old-a\nold-b\n"), $"撤销后内容='{Compact(text)}'");

        // 外部修改后再撤销：不能覆盖，转冲突。
        (path, entry, tracker) = Seed(root, "whole2.txt", "base\n", "agent\n");
        File.WriteAllText(path, "agent\nexternal\n");
        await tracker.UndoAsync(entry);
        text = File.ReadAllText(path);
        Check(failures, "R1-WHOLE-CONFLICT",
            entry.Status == ChangeStatus.Conflict && SameLines(text, "agent\nexternal\n"),
            $"status={entry.Status} note='{entry.Note}' 内容='{Compact(text)}'");
    }

    private static async Task RollbackNewFileAsync(string root, List<string> failures)
    {
        var (path, entry, tracker) = Seed(root, "created.txt", null, "created\n");
        File.WriteAllText(path, "created\nexternal\n");
        await tracker.UndoAsync(entry);
        Check(failures, "R1-NEWFILE-CONFLICT",
            entry.Status == ChangeStatus.Conflict && File.Exists(path) && SameLines(File.ReadAllText(path), "created\nexternal\n"),
            $"status={entry.Status} exists={File.Exists(path)} 内容='{(File.Exists(path) ? Compact(File.ReadAllText(path)) : "-")}'");

        // 未被外部改过的新文件：撤销应删除。
        (path, entry, tracker) = Seed(root, "created2.txt", null, "created\n");
        await tracker.UndoAsync(entry);
        Check(failures, "R1-NEWFILE-UNDO", !File.Exists(path) && entry.Status == ChangeStatus.Undone,
            $"status={entry.Status} exists={File.Exists(path)}");
    }

    private static async Task RevertHunkKeepsExternalEditAsync(string root, List<string> failures)
    {
        var before = BuildLines(("header", 1), ("P-keep", 12), ("P6", 1), ("P-tail", 12),
            ("mid", 1), ("Q-keep", 8), ("Q4", 1), ("Q-tail", 3), ("omega", 1));
        var after = before.Replace("\nP6\n", "\nP6-agent\n").Replace("\nQ4\n", "\nQ4-agent\n");
        var (path, entry, tracker) = Seed(root, "hunks.txt", before, after);

        var hunks = entry.Hunks;
        if (hunks.Count < 2)
        {
            failures.Add($"r1: 期望至少 2 个 hunk，实际 {hunks.Count}");
            return;
        }

        // 外部修改落在两个 hunk 之外（Q-tail 区域）。
        var external = after.Replace("\nQ-tail-1\n", "\nQ-tail-1-external\n");
        File.WriteAllText(path, external);

        var fresh = await tracker.RevertHunkAsync(entry, hunks[0]);
        var text = File.ReadAllText(path);
        var keptFirst = text.Contains("P6\n", StringComparison.Ordinal) && !text.Contains("P6-agent", StringComparison.Ordinal);
        var keptSecond = text.Contains("Q4-agent", StringComparison.Ordinal);
        var keptExternal = text.Contains("Q-tail-1-external", StringComparison.Ordinal);
        Check(failures, "R1-HUNK-SCOPE",
            keptFirst && keptSecond && keptExternal && fresh is not null,
            $"firstRestored={keptFirst} secondKept={keptSecond} externalKept={keptExternal}");

        if (fresh is not null)
        {
            await tracker.UndoAsync(fresh);
            Check(failures, "R1-HUNK-THEN-UNDO-CONFLICT",
                fresh.Status == ChangeStatus.Conflict,
                $"status={fresh.Status} note='{fresh.Note}'");
        }
    }

    private static void MemoryStoreScenario(string root, List<string> failures)
    {
        var workspace = Path.Combine(root, "memory-ws");
        Directory.CreateDirectory(workspace);
        var store = new MemoryStore(workspace);
        store.Append("第一条", "s1", [], []);
        var first = store.All();
        Check(failures, "R9-MEMORY-APPEND", first.Count == 1, $"count={first.Count}");

        // 外部追加（模拟 ChatACP 扩展写同一个文件）：下次读取必须可见。
        var path = store.Path0;
        var doc = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var entries = (JsonArray)doc["entries"]!;
        entries.AddNode(new JsonObject
        {
            ["id"] = "external",
            ["summary"] = "外部条目",
            ["at"] = DateTimeOffset.UtcNow.AddSeconds(1).ToString("o"),
            ["sessionId"] = "s2",
            ["next"] = new JsonArray(),
            ["blocked"] = new JsonArray(),
        });
        File.WriteAllText(path, doc.ToJsonString());
        var merged = store.All();
        Check(failures, "R9-MEMORY-FRESHNESS", merged.Count == 2, $"count={merged.Count}");

        // 损坏文件：按空表读取并隔离原文件，而不是让下一次写入覆盖。
        File.WriteAllText(path, "{ broken json");
        var afterCorrupt = store.All();
        var quarantined = store.QuarantinedPath;
        Check(failures, "R9-MEMORY-CORRUPT",
            afterCorrupt.Count == 0 && quarantined is not null && File.Exists(quarantined),
            $"count={afterCorrupt.Count} quarantine='{quarantined}'");
    }

    /// <summary>换名后被非协作写入者覆盖成无 rev 的整表：必须重新读盘合并，而不是当成功。</summary>
    private static void MemoryOverwriteScenario(string root, List<string> failures)
    {
        var workspace = Path.Combine(root, "memory-overwrite");
        Directory.CreateDirectory(workspace);
        var store = new MemoryStore(workspace);
        store.Append("本地一", "s1", [], []);

        AtomicFile.AfterWriteForTest = path =>
        {
            // 无 rev、只有外部条目：等价于旧版 ChatACP 扩展的整表覆盖。
            var payload = new JsonObject
            {
                ["version"] = 1,
                ["entries"] = new JsonArray(new JsonObject
                {
                    ["id"] = "external",
                    ["summary"] = "外部覆盖",
                    ["at"] = DateTimeOffset.UtcNow.AddSeconds(1).ToString("o"),
                    ["sessionId"] = "ext",
                    ["next"] = new JsonArray(),
                    ["blocked"] = new JsonArray(),
                }),
            };
            File.WriteAllText(path, payload.ToJsonString());
        };

        store.Append("本地二", "s2", [], []);
        var summaries = store.All().Select(e => e.Summary).ToList();
        Check(failures, "R9-MEMORY-OVERWRITE-MERGED",
            summaries.Contains("本地一") && summaries.Contains("本地二") && summaries.Contains("外部覆盖"),
            $"summaries='{string.Join(",", summaries)}'");

        var doc = JsonNode.Parse(File.ReadAllText(store.Path0))!.AsObject();
        var rev = doc["rev"]?.GetValue<long>() ?? 0;
        Check(failures, "R9-MEMORY-OVERWRITE-REV", rev >= 2, $"rev={rev}");
    }

    /// <summary>写锁被别的进程占着时，本次写入必须失败而不是无锁覆盖。</summary>
    private static void MemoryLockScenario(string root, List<string> failures)
    {
        var workspace = Path.Combine(root, "memory-lock");
        Directory.CreateDirectory(workspace);
        var store = new MemoryStore(workspace);
        store.Append("已有条目", "s1", [], []);
        var before = File.ReadAllText(store.Path0);

        using (AtomicFile.Acquire(store.Path0, TimeSpan.FromMilliseconds(100)))
        {
            var threw = false;
            try { store.Append("并发条目", "s2", [], []); }
            catch (TimeoutException) { threw = true; }
            var after = File.ReadAllText(store.Path0);
            Check(failures, "R9-MEMORY-LOCK-STRICT", threw && after == before,
                $"threw={threw} unchanged={after == before}");
        }

        // 锁释放后可以继续写；被拒绝的那条已从内存表回滚，不会偷偷落盘。
        store.Append("锁后条目", "s3", [], []);
        var summaries = store.All().Select(e => e.Summary).ToList();
        Check(failures, "R9-MEMORY-LOCK-RETRY",
            summaries.Contains("锁后条目") && !summaries.Contains("并发条目"),
            $"summaries='{string.Join(",", summaries)}'");
    }

    private static void CronStoreScenario(string root, List<string> failures)
    {
        var home = Path.Combine(root, "chatacp-home");
        Directory.CreateDirectory(home);
        var previous = Environment.GetEnvironmentVariable("CHATACP_HOME");
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            var wsA = Path.Combine(root, "ws-a");
            var wsB = Path.Combine(root, "ws-b");
            Directory.CreateDirectory(wsA);
            Directory.CreateDirectory(wsB);
            var a = new AutomationService(wsA);
            var b = new AutomationService(wsB);

            a.AddJob("job-a", "*/5 * * * *", "提醒 A");
            b.AddJob("job-b", "*/5 * * * *", "提醒 B");
            a.AddJob("job-a", "*/6 * * * *", "提醒 A2");

            var jobsA = a.Jobs;
            var jobsB = b.Jobs;
            Check(failures, "R8-CRON-SCOPE",
                jobsA.Count == 1 && jobsB.Count == 1
                && jobsA[0].Id == "job-a" && jobsA[0].Prompt == "提醒 A2"
                && jobsB[0].Id == "job-b",
                $"a={jobsA.Count} b={jobsB.Count} a0='{(jobsA.Count > 0 ? jobsA[0].Id : "-")}'");

            // 存储契约（workspace-store-split）：工作区作业写各自 .vscode/.wci/automation/jobs.json，
            // 全局 cron.json 只留 @super / @all / @control / 空工作区作业。
            var (idsA, workspacesA) = ReadCronJobs(AutomationService.WorkspaceJobsPath(wsA));
            var (idsB, workspacesB) = ReadCronJobs(AutomationService.WorkspaceJobsPath(wsB));
            var (globalIds, _) = ReadCronJobs(AutomationService.CronPath);
            Check(failures, "R8-CRON-PERSIST",
                idsA.SequenceEqual(["job-a"]) && idsB.SequenceEqual(["job-b"])
                && workspacesA.Count == 1 && workspacesA[0].EndsWith("ws-a", StringComparison.OrdinalIgnoreCase)
                && workspacesB.Count == 1 && workspacesB[0].EndsWith("ws-b", StringComparison.OrdinalIgnoreCase)
                && globalIds.Count == 0,
                $"a='{string.Join(",", idsA)}' b='{string.Join(",", idsB)}' global='{string.Join(",", globalIds)}'");

            // 原子写入：临时文件不残留。
            var leftovers = new[] { home, wsA, wsB }
                .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                .Where(f => Path.GetFileName(f).Contains(".tmp-", StringComparison.Ordinal))
                .ToList();
            Check(failures, "R9-CRON-ATOMIC", leftovers.Count == 0, $"tmp={leftovers.Count}");

            // 写锁被占：工作区 jobs.json 写入放弃而不是无锁覆盖；锁释放后的下一次写入把内存里的作业补上。
            var wsAPath = AutomationService.WorkspaceJobsPath(wsA);
            var beforeLock = File.ReadAllText(wsAPath);
            using (WorkspaceStore.Acquire(wsAPath, TimeSpan.FromMilliseconds(100)))
            {
                a.AddJob("job-c", "*/7 * * * *", "提醒 C");
                var afterLock = File.ReadAllText(wsAPath);
                Check(failures, "R9-CRON-LOCK-STRICT", afterLock == beforeLock,
                    $"unchanged={afterLock == beforeLock}");
            }
            a.AddJob("job-d", "*/8 * * * *", "提醒 D");
            var jobsAfter = a.Jobs;
            var (diskAfterLock, _) = ReadCronJobs(wsAPath);
            Check(failures, "R9-CRON-LOCK-RETRY",
                jobsAfter.Any(j => j.Id == "job-c") && jobsAfter.Any(j => j.Id == "job-d")
                && diskAfterLock.Contains("job-c") && diskAfterLock.Contains("job-d"),
                $"jobs='{string.Join(",", jobsAfter.Select(j => j.Id))}' disk='{string.Join(",", diskAfterLock)}'");

            // 换名后被非协作写入者覆盖成无 rev / 空作业表：全局文件写后按 rev 校验，重新读盘合并，已有作业不消失。
            AutomationService.UpsertJob("job-g", "", "*/5 * * * *", "全局提醒 G", "");
            var cronPath = AutomationService.CronPath;
            AtomicFile.AfterWriteForTest = path =>
            {
                if (string.Equals(path, cronPath, StringComparison.OrdinalIgnoreCase))
                    File.WriteAllText(path, new JsonObject { ["version"] = 1, ["jobs"] = new JsonArray() }.ToJsonString());
            };
            AutomationService.UpsertJob("job-h", "", "*/6 * * * *", "全局提醒 H", "");
            var (globalAfterMerge, _) = ReadCronJobs(cronPath);
            Check(failures, "R9-CRON-OVERWRITE-MERGED",
                globalAfterMerge.Contains("job-g") && globalAfterMerge.Contains("job-h"),
                $"ids='{string.Join(",", globalAfterMerge)}'");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATACP_HOME", previous);
        }
    }

    /// <summary>读 cron 作业文件的 id 与 workspace 列；文件不存在按空表处理。</summary>
    private static (List<string> Ids, List<string> Workspaces) ReadCronJobs(string path)
    {
        if (!File.Exists(path)) return ([], []);
        var saved = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var array = (JsonArray)saved["jobs"]!;
        return (
            array.Select(x => x?["id"]?.GetValue<string>() ?? "").ToList(),
            array.Select(x => x?["workspace"]?.GetValue<string>() ?? "").ToList());
    }

    /// <summary>R4：额度是客户端级租约 —— 满额拒绝、释放可复用、重复 Dispose 只减一次。</summary>
    /// <summary>纯删除块只能靠上下文定位：外部在块前插入内容后，位置对不上就不执行。</summary>
    private static async Task RevertHunkShiftedAsync(string root, List<string> failures)
    {
        const string before = "l1\nl2\nl3\nl4\nl5\nl6\nl7\n";
        const string after = "l1\nl2\nl4\nl5\nl6\nl7\n";
        var (path, entry, tracker) = Seed(root, "shifted.txt", before, after);
        var hunk = entry.Hunks.FirstOrDefault(h => h.Lines.Any(l => l.Kind == "del"));
        if (hunk is null)
        {
            failures.Add("r1: 位置变化用例没有删除块");
            return;
        }

        var shifted = "x0\n" + after;
        File.WriteAllText(path, shifted);
        await tracker.RevertHunkAsync(entry, hunk);
        var text = File.ReadAllText(path);
        Check(failures, "R1-HUNK-SHIFTED",
            SameLines(text, shifted) && entry.Status == ChangeStatus.Pending && !string.IsNullOrEmpty(hunk.Note),
            $"status={entry.Status} note='{hunk.Note}' 内容='{Compact(text)}'");
    }

    private static void ProcessBudgetScenario(List<string> failures)
    {
        var budget = ProcessBudget.Shared;
        var oldLimit = budget.Limit;
        var oldWorkerLimit = budget.WorkerLimit;
        ProcessBudget.Lease? first = null, second = null, overflow = null, reused = null;
        ProcessBudget.Lease? worker1 = null, worker2 = null, worker3 = null;
        try
        {
            budget.Limit = 2;
            budget.WorkerLimit = 1;
            Check(failures, "R4-BUDGET-EMPTY", budget.Agents == 0 && budget.Workers == 0, budget.Describe());

            var ok1 = budget.TryAcquire(out first);
            var ok2 = budget.TryAcquire(out second);
            var ok3 = budget.TryAcquire(out overflow);
            Check(failures, "R4-BUDGET-LIMIT",
                ok1 && ok2 && !ok3 && overflow is null && budget.Agents == 2,
                budget.Describe());

            first!.Dispose();
            first.Dispose();
            var ok4 = budget.TryAcquire(out reused);
            Check(failures, "R4-BUDGET-RELEASE", ok4 && budget.Agents == 2, budget.Describe());

            // Worker 与 primary 共用同一份客户端额度：池级上限与客户端上限取较小值。
            var w1 = budget.TryAcquireWorker(4, out worker1);
            var w2 = budget.TryAcquireWorker(4, out worker2);
            Check(failures, "R4-BUDGET-WORKER-CAP",
                w1 && worker1 is not null && !w2 && worker2 is null && budget.Workers == 1,
                budget.Describe());

            worker1!.Dispose();
            var w3 = budget.TryAcquireWorker(4, out worker3);
            Check(failures, "R4-BUDGET-WORKER-RELEASE",
                w3 && worker3 is not null && budget.Workers == 1, budget.Describe());

            // 客户端不设 worker 上限时，由池级 maxWorkers 兜住（先归还上一份再按池上限重领）。
            worker3?.Dispose();
            budget.WorkerLimit = 0;
            ProcessBudget.Lease? pool1 = null, pool2 = null, pool3 = null;
            var p1 = budget.TryAcquireWorker(2, out pool1);
            var p2 = budget.TryAcquireWorker(2, out pool2);
            var p3 = budget.TryAcquireWorker(2, out pool3);
            Check(failures, "R4-BUDGET-WORKER-POOL",
                p1 && p2 && !p3 && pool3 is null && budget.Workers == 2, budget.Describe());
            pool1?.Dispose();
            pool2?.Dispose();

            reused?.Dispose();
            second?.Dispose();
            Check(failures, "R4-BUDGET-DRAIN", budget.Agents == 0 && budget.Workers == 0, budget.Describe());
        }
        finally
        {
            reused?.Dispose();
            second?.Dispose();
            first?.Dispose();
            worker1?.Dispose();
            worker2?.Dispose();
            worker3?.Dispose();
            budget.Limit = oldLimit;
            budget.WorkerLimit = oldWorkerLimit;
        }
    }

    /// <summary>R6：单行超限只截断该行并留一次标记，后续流式分片不再增长。</summary>
    private static void RowCapScenario(List<string> failures)
    {
        var sink = new StringBuilder();
        var truncated = false;
        var chunk = new string('x', 50_000);
        for (var i = 0; i < 10; i++) StreamCap.Append(sink, chunk, ref truncated);
        var text = sink.ToString();
        var markerCount = 0;
        for (var i = text.IndexOf(StreamCap.Marker, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(StreamCap.Marker, i + StreamCap.Marker.Length, StringComparison.Ordinal))
        {
            markerCount++;
        }
        Check(failures, "R6-ROW-CAP",
            truncated && text.Length == StreamCap.MaxChars + StreamCap.Marker.Length && markerCount == 1,
            $"len={text.Length} max={StreamCap.MaxChars} markers={markerCount}");
    }

    private static (string Path, ChangeEntry Entry, ChangeTracker Tracker) Seed(
        string root, string name, string? before, string after)
    {
        var path = Path.Combine(root, name);
        if (before is not null) File.WriteAllText(path, before);
        else if (File.Exists(path)) File.Delete(path);
        File.WriteAllText(path, after);
        var tracker = new ChangeTracker(root, new FsSnapshotStore());
        var entry = tracker.Record(new GrokFileWriteEvent(path, before, after, DateTimeOffset.UtcNow));
        return (path, entry, tracker);
    }

    private static string BuildLines(params (string Text, int Count)[] parts)
    {
        var lines = new List<string>();
        foreach (var (text, count) in parts)
        {
            for (var i = 0; i < count; i++) lines.Add(count == 1 ? text : $"{text}-{i + 1}");
        }
        return string.Join("\n", lines) + "\n";
    }

    private static bool SameLines(string a, string b)
    {
        static string[] Split(string text) => text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        return Split(a).SequenceEqual(Split(b), StringComparer.Ordinal);
    }

    private static void Check(List<string> failures, string tag, bool ok, string detail)
    {
        Console.WriteLine($"  [{tag}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add($"r1: {tag} — {detail}");
        lock (Results) Results.Add((tag, ok));
    }

    private static string Compact(string text) =>
        text.Replace("\r", "").Replace("\n", "\\n") is { Length: > 80 } s ? s[..80] + "…" : text.Replace("\r", "").Replace("\n", "\\n");
}
