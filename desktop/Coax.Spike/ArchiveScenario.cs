using Coax.Acp;
using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// 会话档案（<see cref="SessionArchive"/>）回归：
/// 滚动淘汰后继续写不复用现存段名；整页读出后可以原样归还；连续分页不丢行、不重复。
/// </summary>
internal static class ArchiveScenario
{
    public static async Task RunAsync(List<string> failures)
    {
        Console.WriteLine("=== 场景 archive：磁盘档案分段 / 分页 / 归还 ===");
        var root = Path.Combine(Path.GetTempPath(), "coax", "archive-spike",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var archive = new SessionArchive(root);
            var seq = 0;
            // 写满并超过 ArchiveRows：触发多轮淘汰。淘汰后继续写，正是旧实现段名回绕的区间。
            for (; seq < SessionMemoryBudget.ArchiveRows + 800; seq++) await archive.AppendAsync(Snapshot(seq));

            // 先取一行，等写链把当前段刷到磁盘，再核对文件名。
            var newest = await archive.TakeTailAsync(1);
            var files = Directory.GetFiles(root).Select(Path.GetFileName).ToArray();
            Check(failures, "ARCHIVE-SEGMENT-UNIQUE",
                files.Length == files.Distinct(StringComparer.OrdinalIgnoreCase).Count() &&
                files.Length >= archive.SegmentCount - 1,
                $"files={files.Length} segments={archive.SegmentCount}");

            var expected = archive.Count + newest.Count;
            Console.WriteLine("  " + archive.DiagnoseForTest());
            // 分页从最新往回取：每页内部升序，页与页之间向前移；拼回整体后应严格升序。
            var seen = new List<int>();
            while (true)
            {
                var page = await archive.TakeTailAsync(400);
                if (page.Count == 0) break;
                Console.WriteLine($"  page={page.Count} first={page[0].Seq} last={page[^1].Seq} left={archive.Count}");
                seen.InsertRange(0, page.Select(p => p.Seq));
            }
            seen.AddRange(newest.Select(p => p.Seq));

            var monotonic = true;
            for (var i = 1; i < seen.Count; i++)
                if (seen[i] <= seen[i - 1]) monotonic = false;
            Check(failures, "ARCHIVE-DRAIN-NO-DUP",
                seen.Count == expected && seen.Distinct().Count() == expected,
                $"seen={seen.Count} expected={expected} distinct={seen.Distinct().Count()}");
            Check(failures, "ARCHIVE-DRAIN-ORDER", monotonic,
                $"first={seen.FirstOrDefault()} last={seen.LastOrDefault()} count={seen.Count}");
            Check(failures, "ARCHIVE-DRAIN-COUNT", archive.Count == 0, $"count={archive.Count}");
            Check(failures, "ARCHIVE-DRAIN-CHARS", archive.Chars == 0, $"chars={archive.Chars}");

            // 部分读走一段后的字符账务：保留前缀的合计要等于档案剩余总量。
            // 归还页必须插回取出位置：等待期间新归档的行更新，归还页排到它们之后就是顺序错乱。
            for (var s = 0; s < 256; s++) await archive.AppendAsync(Snapshot(s));
            var page1 = await archive.TakeTailAsync(100);
            Check(failures, "ARCHIVE-PARTIAL-CHARS",
                archive.Count == 156 && archive.Chars == 156L * RowChars,
                $"count={archive.Count} chars={archive.Chars} expected={156L * RowChars}");

            // 归还语义：读出一页、原样放回，再读回来的应是同一批行（切会话时的保底路径）。
            archive.RestoreTail(page1);
            var page2 = await archive.TakeTailAsync(100);
            var same = page1.Count == page2.Count &&
                       page1.Zip(page2).All(p => p.First.Seq == p.Second.Seq);
            Check(failures, "ARCHIVE-RESTORE-ROUNDTRIP", same,
                $"first={page1.Count} second={page2.Count}");

            // 交错归档：等待期间后台会话又归档了一条更新的行，归还页仍要排在它之前。
            await archive.AppendAsync(Snapshot(256));
            archive.RestoreTail(page2);
            var drained = new List<RowSnapshot>();
            while (true)
            {
                var page = await archive.TakeTailAsync(400);
                if (page.Count == 0) break;
                drained.InsertRange(0, page);
            }
            var ordered = drained.Select(p => p.Seq).SequenceEqual(Enumerable.Range(0, 257));
            Check(failures, "ARCHIVE-RESTORE-ORDER", ordered,
                $"count={drained.Count} first={drained.FirstOrDefault()?.Seq} last={drained.LastOrDefault()?.Seq}");
            Check(failures, "ARCHIVE-RESTORE-CHARS", archive.Chars == 0, $"chars={archive.Chars}");

            // 慢盘：持续追加时待写列表仍有界；越界走回压等待写链，不丢任何一条。
            using (var slow = new SessionArchive(Path.Combine(root, "slow")))
            {
                slow.WriteDelayForTest = TimeSpan.FromMilliseconds(1);
                const int total = 3_000;
                (int Rows, long Chars, int Waits) mid = default;
                for (var i = 0; i < total; i++)
                {
                    await slow.AppendAsync(Snapshot(i, 1_000));
                    if (i == 1_500) mid = slow.PendingForTest();
                }
                var pending = slow.PendingForTest();
                Check(failures, "ARCHIVE-PENDING-BOUND",
                    mid.Rows <= SessionMemoryBudget.ArchivePendingRows &&
                    mid.Chars <= SessionMemoryBudget.ArchivePendingChars &&
                    mid.Rows > 0 &&
                    pending.Rows <= SessionMemoryBudget.ArchivePendingRows &&
                    pending.Chars <= SessionMemoryBudget.ArchivePendingChars &&
                    pending.Waits > 0,
                    $"mid={mid.Rows}/{mid.Chars} after={pending.Rows}/{pending.Chars} " +
                    $"waits={pending.Waits}");

                var slowDrained = new List<RowSnapshot>();
                while (true)
                {
                    var page = await slow.TakeTailAsync(400);
                    if (page.Count == 0) break;
                    slowDrained.InsertRange(0, page);
                }
                var slowMonotonic = true;
                for (var i = 1; i < slowDrained.Count; i++)
                    if (slowDrained[i].Seq <= slowDrained[i - 1].Seq) slowMonotonic = false;
                // 慢盘 + 回压：档案按保留预算（1.5M 字符 / 4000 行）留下最新一段，
                // 留下的行必须连续到最新一条，中间不能因积压缺行。
                Check(failures, "ARCHIVE-SLOW-NO-LOSS",
                    slowDrained.Count is > 0 and <= 1_500 &&
                    slowDrained[^1].Seq == total - 1 && slowMonotonic,
                    $"count={slowDrained.Count} last={slowDrained[^1].Seq} " +
                    $"monotonic={slowMonotonic} readFailures={slow.ReadFailuresForTest}");
                await slow.TakeTailAsync(1);
            }

            // 工具全文：落盘文件随归档转移所有权，读回后全文完整，行释放时删文件。
            var toolsRoot = Path.Combine(root, "tools");
            Directory.CreateDirectory(toolsRoot);
            var fullText = new string('T', 100_000);
            var original = Path.Combine(toolsRoot, "tool.txt");
            File.WriteAllText(original, fullText);
            var toolSnapshot = new RowSnapshot
            {
                Kind = RowSnapshotKind.Tool,
                Seq = 10_000,
                CallId = "call-1",
                Name = "read",
                KindTag = "read",
                Title = "read tool.txt",
                Sections = [new ToolSectionSnapshot("输出", "output", new string('T', 1_000), null)],
                OutputPath = original,
                OutputLength = fullText.Length,
                Chars = 1_000,
            };
            using (var toolArchive = new SessionArchive(Path.Combine(root, "tools-archive")))
            {
                await toolArchive.AppendAsync(toolSnapshot);
                var page = await toolArchive.TakeTailAsync(1);
                var restored = page.SingleOrDefault();
                var moved = restored?.OutputPath;
                Check(failures, "ARCHIVE-TOOL-FULL-FILE",
                    moved is { Length: > 0 } && File.Exists(moved) &&
                    File.ReadAllText(moved) == fullText,
                    $"path={moved} exists={moved is not null && File.Exists(moved)}");
                if (restored is not null)
                {
                    var row = (ToolRow)restored.Restore();
                    Check(failures, "ARCHIVE-TOOL-FULL-RESTORE",
                        row.ReadFullOutput() == fullText,
                        $"chars={row.ReadFullOutput().Length} expected={fullText.Length}");
                    row.Dispose();
                    await Task.Delay(300);
                }
                Check(failures, "ARCHIVE-TOOL-FILE-CLEANED",
                    moved is null || !File.Exists(moved),
                    $"path={moved} exists={moved is not null && File.Exists(moved)}");
            }

            // 内存中超过内联上限（64000 字符）的全文：归档前落盘，恢复后仍能完整回读。
            var memoryText = new string('M', 100_000);
            var memoryRow = new ToolRow("call-2", "read", "read", "read big.txt");
            memoryRow.SetFullOutput(memoryText);
            var memorySnapshot = memoryRow.SnapshotForArchive();
            memoryRow.Dispose();
            using (var memoryArchive = new SessionArchive(Path.Combine(root, "memory-archive")))
            {
                if (memorySnapshot is not null) await memoryArchive.AppendAsync(memorySnapshot);
                // 落盘是后台写：等它把全文写出来再读回。
                await Task.Delay(300);
                var page = await memoryArchive.TakeTailAsync(1);
                var restored = page.SingleOrDefault();
                var full = restored is null ? "" : ((ToolRow)restored.Restore()).ReadFullOutput();
                Check(failures, "ARCHIVE-TOOL-MEMORY-RESTORE",
                    full == memoryText,
                    $"chars={full.Length} expected={memoryText.Length} " +
                    $"path={restored?.OutputPath}");
            }

            // 读失败不消费：段文件暂时不可读时，档案保留计数与行，恢复可读后还能读回。
            using (var flaky = new SessionArchive(Path.Combine(root, "flaky")))
            {
                for (var i = 0; i < 40; i++) await flaky.AppendAsync(Snapshot(i));
                await flaky.TakeTailAsync(1);
                var victim = flaky.SegmentPathsForTest()
                    .FirstOrDefault(p => File.Exists(p) && File.ReadAllLines(p).Length > 0);
                Check(failures, "ARCHIVE-READ-FAILURE-SETUP", victim is not null, $"path={victim}");
                if (victim is not null)
                {
                    MoveWithRetry(victim, victim + ".bak");
                    var before = flaky.Count;
                    var failedPage = await flaky.TakeTailAsync(10);
                    Check(failures, "ARCHIVE-READ-FAILURE-KEEPS",
                        failedPage.Count == 0 && flaky.Count == before &&
                        flaky.ReadFailuresForTest > 0,
                        $"page={failedPage.Count} count={flaky.Count} expected={before} " +
                        $"failures={flaky.ReadFailuresForTest}");
                    MoveWithRetry(victim + ".bak", victim);
                    var recovered = new List<RowSnapshot>();
                    while (true)
                    {
                        var page = await flaky.TakeTailAsync(400);
                        if (page.Count == 0) break;
                        recovered.InsertRange(0, page);
                    }
                    Check(failures, "ARCHIVE-READ-FAILURE-RECOVERS",
                        recovered.Count == before,
                        $"count={recovered.Count} expected={before}");
                }
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 临时目录 */ }
        }
        Console.WriteLine();
    }

    private const int RowChars = 40;

    /// <summary>文件刚写完时 Windows 上可能还有瞬时共享冲突（索引 / 杀软），移动重试几次。</summary>
    private static void MoveWithRetry(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(from, to);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                System.Threading.Thread.Sleep(50);
            }
        }
    }

    private static RowSnapshot Snapshot(int seq, int chars = RowChars) => new()
    {
        Kind = RowSnapshotKind.Assistant,
        Seq = seq,
        Text = $"row-{seq}-" + new string('x', 32),
        Chars = chars,
    };

    private static void Check(List<string> failures, string name, bool ok, string detail)
    {
        Console.WriteLine($"  {name,-30} {(ok ? "ok" : "FAIL")}  {detail}");
        if (!ok) failures.Add(name);
    }
}
