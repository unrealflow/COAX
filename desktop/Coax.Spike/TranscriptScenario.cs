using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using ChatACP.WorkerServer.Core.Acp;

namespace Coax.Spike;

/// <summary>
/// Grok 会话档案（<c>updates.jsonl</c>）回归：
/// 尾部窗口解析、向前翻页游标、以及「显示更早」横幅只按档案游标判定。
/// </summary>
internal static class TranscriptScenario
{
    public static Task RunAsync(List<string> failures)
    {
        Console.WriteLine("=== 场景 transcript：Grok 档案尾部窗口 / 向前翻页 / 横幅口径 ===");
        // 分配事件取证：覆盖本进程 transcript 场景的整个生命周期（夹具构造与读取分相位统计）。
        using var alloc = new AllocationMonitor();
        var home = Path.Combine(Path.GetTempPath(), "coax", "transcript-spike", Guid.NewGuid().ToString("N"));
        // 档案目录按 cwd 编码：用固定临时路径，与仓库位置和本机盘符无关。
        var cwd = Path.Combine(Path.GetTempPath(), "coax-spike-workspace");
        var sessionId = Guid.NewGuid().ToString();
        try
        {
            var dir = Path.Combine(home, ".grok", "sessions", GrokSessionDisk.GrokEncodeDirName(cwd), sessionId);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "summary.json"), new JsonObject
            {
                ["info"] = new JsonObject { ["id"] = sessionId, ["cwd"] = cwd },
                ["session_summary"] = "spike",
                ["updated_at"] = "2026-12-08T00:00:00Z",
                ["num_chat_messages"] = 2,
            }.ToJsonString());
            // 返回可解析的事件数：usage_update 与 vendor 行都会被 GrokTranscriptLog 跳过。
            var written = WriteUpdates(Path.Combine(dir, "updates.jsonl"), sessionId);

            GrokSessionDisk.HomeOverride = home;
            var log = GrokTranscriptLog.Open(sessionId, cwd);
            Check(failures, "TRANSCRIPT-OPEN", log is not null, $"path={(log?.Path ?? "-")}");
            if (log is null) return Task.CompletedTask;

            var tail = log.ReadTail();
            var parsed = 0;
            for (var i = 0; i < tail.Count; i++) if (tail.ParseAt(i) is not null) parsed++;
            Check(failures, "TRANSCRIPT-TAIL-PARSE", parsed == written,
                $"parsed={parsed} expected={written} lines={tail.Count} start={tail.StartOffset}");
            GrokUpdate? lastParsed = null;
            for (var i = tail.Count - 1; i >= 0 && lastParsed is null; i--) lastParsed = tail.ParseAt(i);
            Check(failures, "TRANSCRIPT-TAIL-ORDER",
                lastParsed?.Kind == GrokUpdateKind.Plan &&
                tail.ParseAt(0)?.Kind == GrokUpdateKind.UserMessageChunk,
                $"first={tail.ParseAt(0)?.Kind} last={lastParsed?.Kind}");

            // 向前翻页：游标严格递减，最终到 0；每页都是更早的事件。
            var cursor = tail.OffsetOf(60);
            var pages = 0;
            var monotonic = true;
            while (cursor > 0 && pages < 10)
            {
                var page = log.ReadBefore(cursor);
                if (page.Count == 0) break;
                if (page.StartOffset >= cursor) monotonic = false;
                cursor = page.StartOffset;
                pages++;
            }
            Check(failures, "TRANSCRIPT-PAGE-BACK", pages > 0 && monotonic && cursor == 0,
                $"pages={pages} monotonic={monotonic} cursor={cursor}");

            // 横幅口径：本进程档案为空、游标之前有事件 → HasEarlier；重置后归零。
            var session = new GrokSession(new GrokSessionOptions
            {
                Cwd = cwd,
                AlwaysApprove = true,
                Log = _ => { },
            });
            var runtime = new SessionRuntime { LocalId = "transcript-spike", Session = session };
            runtime.Transcript = log;
            runtime.TranscriptCursor = tail.OffsetOf(60);
            Check(failures, "TRANSCRIPT-EARLIER-FLAG",
                runtime.HasTranscriptEarlier,
                $"earlier={runtime.HasTranscriptEarlier} cursor={runtime.TranscriptCursor}");
            runtime.ResetTranscript();
            Check(failures, "TRANSCRIPT-RESET",
                !runtime.HasTranscriptEarlier && runtime.TranscriptCursor == 0,
                $"earlier={runtime.HasTranscriptEarlier} cursor={runtime.TranscriptCursor}");

            // 新会话无磁盘 Transcript，预算裁剪只处理内存行，游标为 0。
            runtime.TranscriptCursor = 0;
            var assistant = new AssistantRow("一轮回复正文");
            assistant.Seq = runtime.NextRowSeq();
            runtime.Rows.Add(assistant);
            for (var i = 0; i < 10; i++) runtime.EnforceRowBudget(force: true);
            Check(failures, "TRANSCRIPT-NO-PHANTOM",
                !runtime.HasTranscriptEarlier,
                $"earlier={runtime.HasTranscriptEarlier} rows={runtime.Rows.Count}");

            // ── 折叠底 / 受保护前缀（docs/design/done/2026-12-09-history-fold-retention-chatacp-parity.md §6.1） ──
            // 上限之内一行不裁：单回合 800 行（远超旧的 400 上限）也必须完整保留。
            var oneTurn = new SessionRuntime { LocalId = "fold-one-turn", Session = session };
            AddFoldTurn(oneTurn, "单回合", tools: 800);
            for (var i = 0; i < 10; i++) oneTurn.EnforceRowBudget(force: true);
            Check(failures, "FOLD-FLOOR-ONE-TURN",
                oneTurn.Rows.Count == 801 && oneTurn.TrimmedRows == 0 && oneTurn.FoldFloor == 0,
                $"rows={oneTurn.Rows.Count} trimmed={oneTurn.TrimmedRows} floor={oneTurn.FoldFloor} " +
                $"protected={oneTurn.ProtectedStart}");

            // 10 轮 × 200 行 = 2000 行：超过 1600 上限才裁掉最早的 2 轮，最近 3 个用户回合整段在。
            var threeTurns = new SessionRuntime { LocalId = "fold-three-turns", Session = session };
            for (var turn = 0; turn < 10; turn++) AddFoldTurn(threeTurns, $"第 {turn} 轮", tools: 199);
            var floorBefore = threeTurns.FoldFloor;
            for (var i = 0; i < 10; i++) threeTurns.EnforceRowBudget(force: true);
            var firstKept = (threeTurns.Rows.FirstOrDefault() as UserRow)?.Text ?? "";
            Check(failures, "FOLD-FLOOR-THREE-TURNS",
                threeTurns.Rows.Count == SessionRuntime.ProtectedRowCeiling &&
                threeTurns.TrimmedRows == 400 && firstKept == "第 2 轮用户输入",
                $"floorBefore={floorBefore} rows={threeTurns.Rows.Count} trimmed={threeTurns.TrimmedRows} " +
                $"first='{firstKept}' " +
                $"floor={threeTurns.FoldFloor} protected={threeTurns.ProtectedStart}");

            // 巨型单回合也是「最近的用户回合」：受保护前缀不能被 1600 上限折掉（§4.1 硬承诺）。
            var ceiling = new SessionRuntime { LocalId = "fold-ceiling", Session = session };
            AddFoldTurn(ceiling, "巨型回合", tools: 3000);
            for (var i = 0; i < 10; i++) ceiling.EnforceRowBudget(force: true);
            Check(failures, "FOLD-FLOOR-CEILING",
                ceiling.Rows.Count == 3001 && ceiling.TrimmedRows == 0 && ceiling.ProtectedStart == 0,
                $"rows={ceiling.Rows.Count} trimmed={ceiling.TrimmedRows} floor={ceiling.FoldFloor} " +
                $"ceiling={SessionRuntime.ProtectedRowCeiling} protected={ceiling.ProtectedStart}");

            // 最近 3 个用户回合合计超过 1600 行：硬承诺优先，整段保留，不能按固定行数裁进最近回合。
            var heavyTurns = new SessionRuntime { LocalId = "fold-heavy-turns", Session = session };
            for (var turn = 0; turn < 10; turn++) AddFoldTurn(heavyTurns, $"第 {turn} 轮", tools: 599);
            for (var i = 0; i < 10; i++) heavyTurns.EnforceRowBudget(force: true);
            var heavyFirst = (heavyTurns.Rows.FirstOrDefault() as UserRow)?.Text ?? "";
            Check(failures, "FOLD-FLOOR-LAST-TURNS",
                heavyTurns.Rows.Count == 1800 && heavyTurns.TrimmedRows == 4200 &&
                heavyFirst == "第 7 轮用户输入" && heavyTurns.ProtectedStart == heavyTurns.FoldFloor,
                $"rows={heavyTurns.Rows.Count} trimmed={heavyTurns.TrimmedRows} first='{heavyFirst}' " +
                $"floor={heavyTurns.FoldFloor} protected={heavyTurns.ProtectedStart}");

            // 已展开页不回收：400 行复活页 + 800 行尾部（超过旧的 800 行 RowLimit），预算裁行不能动它们。
            var revealed = new SessionRuntime { LocalId = "fold-revealed", Session = session };
            var revealedPage = new List<TranscriptRow>();
            for (var i = 0; i < SessionRuntime.HistoryRevealStep; i++) revealedPage.Add(new SystemRow($"复活页 {i}"));
            revealed.ReserveRevealed(revealedPage);
            foreach (var row in revealedPage) revealed.Rows.Add(row);
            AddFoldTurn(revealed, "复活页之后", tools: 799);
            var headRow = revealed.Rows[0];
            for (var i = 0; i < 10; i++) revealed.EnforceRowBudget(force: true);
            Check(failures, "FOLD-FLOOR-REVEAL-KEEP",
                revealed.RevealedRows == SessionRuntime.HistoryRevealStep &&
                ReferenceEquals(revealed.Rows[0], headRow) &&
                revealed.Rows.Count == 1200 && revealed.TrimmedRows == 0,
                $"revealed={revealed.RevealedRows} rows={revealed.Rows.Count} trimmed={revealed.TrimmedRows} " +
                $"headKept={ReferenceEquals(revealed.Rows[0], headRow)}");

            // 用户显式展开窗口头（pin）：没有档案复活行时也冻结行级回收，直到切会话 / 重开。
            var pinned = new SessionRuntime { LocalId = "fold-pin", Session = session };
            for (var turn = 0; turn < 10; turn++) AddFoldTurn(pinned, $"第 {turn} 轮", tools: 199);
            pinned.RowWindowPinned = true;
            var pinHead = pinned.Rows[0];
            for (var i = 0; i < 10; i++) pinned.EnforceRowBudget(force: true);
            Check(failures, "FOLD-FLOOR-PIN",
                pinned.Rows.Count == 2000 && pinned.TrimmedRows == 0 && ReferenceEquals(pinned.Rows[0], pinHead),
                $"rows={pinned.Rows.Count} trimmed={pinned.TrimmedRows} protected={pinned.ProtectedStart} " +
                $"headKept={ReferenceEquals(pinned.Rows[0], pinHead)}");

            // 切后台：受保护前缀（上限内的行）不折回。
            var lastKept = threeTurns.Rows[^1];
            threeTurns.TrimInactive();
            Check(failures, "FOLD-FLOOR-INACTIVE",
                threeTurns.Rows.Count >= 1200 && ReferenceEquals(threeTurns.Rows[^1], lastKept),
                $"rows={threeTurns.Rows.Count} trimmed={threeTurns.TrimmedRows} " +
                $"protected={threeTurns.ProtectedStart} tailKept={ReferenceEquals(threeTurns.Rows[^1], lastKept)}");

            // 每行对象图实测：作为 ProtectedRowCeiling 的依据（正文 200 字符的合成行）。
            var memRuntime = new SessionRuntime { LocalId = "fold-memory", Session = session };
            var beforeBytes = GC.GetTotalMemory(forceFullCollection: true);
            for (var i = 0; i < 2000; i++) memRuntime.Rows.Add(new SystemRow(new string('m', 200)));
            var afterBytes = GC.GetTotalMemory(forceFullCollection: true);
            var perRow = (afterBytes - beforeBytes) / 2000.0;
            Check(failures, "FOLD-FLOOR-MEMORY", perRow > 0 && perRow < 8 * 1024,
                $"perRow={perRow:0} bytes total={afterBytes - beforeBytes} rows=2000 chains=windows");

            // 可选只读测量：COAX_TRANSCRIPT_REAL=<sessionId> 时读真实档案的尾部窗口。
            // 独立方法承载大对象，返回后局部引用全部失效，LOH 采样只反映读取路径本身。
            RunRealMeasurement(failures, alloc);
            RunBigEquivalence(home, cwd, failures, alloc);
            // LOH 代理口径：先于 >2 MB 大行用例采样，避免把测试夹具正文算进读取路径。
            var lohBytes = MeasureLoh();
            Check(failures, "TRANSCRIPT-LOH", lohBytes >= 0 && lohBytes < 4 * 1024 * 1024,
                $"lohBytes={lohBytes} heapBytes={GC.GetTotalMemory(false)} " +
                $"totalAllocated={GC.GetTotalAllocatedBytes(false)}");
            RunGiantLineCase(home, cwd, failures, alloc);
            // 仅记录：大行夹具本身（2.5 MB 字符串）会留在 LOH，不代表读取路径分配。
            Console.WriteLine($"TRANSCRIPT-LOH-AFTER-GIANT  info  lohBytes={MeasureLoh()}");
            var life = alloc.Lifetime;
            Console.WriteLine($"TRANSCRIPT-ALLOC-LIFETIME  info  maxEvent={life.MaxBytes} " +
                              $"events={life.Events} threshold={4 * 1024 * 1024}");
        }
        catch (Exception ex)
        {
            failures.Add("TRANSCRIPT-EXCEPTION " + ex);
            Console.WriteLine("  FAIL TRANSCRIPT-EXCEPTION " + ex.Message);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
            try { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); }
            catch (Exception) { /* 探针目录清理失败不影响结论 */ }
        }

        return Task.CompletedTask;
    }

    /// <summary>真实档案只读测量（COAX_TRANSCRIPT_REAL=&lt;sessionId&gt;）；大对象留在本方法栈内。</summary>
    private static void RunRealMeasurement(List<string> failures, AllocationMonitor alloc)
    {
        GrokSessionDisk.HomeOverride = null;
        if (Environment.GetEnvironmentVariable("COAX_TRANSCRIPT_REAL") is not { Length: > 0 } real) return;
        if (GrokTranscriptLog.Open(real, null) is not { } realLog) return;

        var indexWatch = System.Diagnostics.Stopwatch.StartNew();
        realLog.IndexReady.GetAwaiter().GetResult();
        var indexMs = indexWatch.ElapsedMilliseconds;
        alloc.ResetPhase();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var realSlice = realLog.ReadTail();
        var realUpdates = 0;
        for (var i = 0; i < realSlice.Count; i++) if (realSlice.ParseAt(i) is not null) realUpdates++;
        Check(failures, "TRANSCRIPT-REAL-TAIL", realUpdates > 0,
            $"lines={realSlice.Count} updates={realUpdates} pageBytes={realSlice.ByteLength} " +
            $"window={realSlice.WindowBytes} extra={realSlice.ExtraBytes} " +
            $"bytes={new FileInfo(realLog.Path).Length} start={realSlice.StartOffset} " +
            $"idxMs={indexMs} anchors={realLog.IndexAnchors.Count} " +
            $"ms={watch.ElapsedMilliseconds}");

        // P1 验收：连续向前翻 20 页；单块 ≤ 256 KB，游标严格递减。
        // 页字节可能突破 2 MB——窗口整个落在一条超长行内部时会向文件头回退扩读（P1-3），
        // 此时 ByteLength = WindowBytes + ExtraBytes，全部计入，不再只留最后一次扫描。
        var realCursor = realSlice.StartOffset;
        var realPages = 0;
        long maxPageBytes = 0;
        long maxExtra = 0;
        var realBounded = true;
        while (realCursor > 0 && realPages < 20)
        {
            var page = realLog.ReadBefore(realCursor);
            if (page.Count == 0) break;
            maxPageBytes = Math.Max(maxPageBytes, page.ByteLength);
            maxExtra = Math.Max(maxExtra, page.ExtraBytes);
            if (page.MaxChunkBytes > GrokTranscriptLog.ChunkBytes) realBounded = false;
            if (page.ChunkCount != (int)((page.ByteLength + GrokTranscriptLog.ChunkBytes - 1) /
                GrokTranscriptLog.ChunkBytes)) realBounded = false;
            if (realLog.PeakRentBytes > GrokTranscriptLog.ChunkBytes) realBounded = false;
            if (page.StartOffset >= realCursor) break;
            realCursor = page.StartOffset;
            realPages++;
        }
        var readAlloc = alloc.Phase;
        Check(failures, "TRANSCRIPT-REAL-PAGES", realPages == 20 && realBounded,
            $"pages={realPages} maxPageBytes={maxPageBytes} maxExtra={maxExtra} " +
            $"maxChunk={GrokTranscriptLog.ChunkBytes} peakRent={realLog.PeakRentBytes} cursor={realCursor}");
        Check(failures, "TRANSCRIPT-ALLOC-READ",
            readAlloc.Events > 0 && readAlloc.MaxBytes < 4 * 1024 * 1024,
            $"maxEvent={readAlloc.MaxBytes} events={readAlloc.Events} threshold={4 * 1024 * 1024} " +
            $"scope=tail+20pages+parse");
    }

    /// <summary>强制整代 / LOH 压缩后的 LOH 存活字节（代理口径）。</summary>
    private static long MeasureLoh()
    {
        for (var i = 0; i < 3; i++)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        var info = GC.GetGCMemoryInfo();
        return info.GenerationInfo.Length > 3 ? info.GenerationInfo[3].SizeAfterBytes : -1;
    }

    /// <summary>
    /// P1-3：前后普通行、中间一条 &gt;2 MB 合法事件。连续翻页必须拿回全部行，
    /// 巨行只出现一次，游标最终回到真实文件头 0。
    /// </summary>
    private static void RunGiantLineCase(string home, string cwd, List<string> failures, AllocationMonitor alloc)
    {
        var giant = new string('G', 2_500_000);
        var texts = new[] { "m0", "m1", giant, "m3", "m4" };
        var id = Guid.NewGuid().ToString();
        var dir = Path.Combine(home, ".grok", "sessions", GrokSessionDisk.GrokEncodeDirName(cwd), id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = id, ["cwd"] = cwd },
            ["session_summary"] = "spike-giant",
            ["updated_at"] = "2026-12-12T00:00:00Z",
            ["num_chat_messages"] = texts.Length,
        }.ToJsonString());
        var file = Path.Combine(dir, "updates.jsonl");
        var sb = new StringBuilder(giant.Length + 4096);
        foreach (var text in texts) sb.Append(BigLine(text)).Append('\n');
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));

        GrokSessionDisk.HomeOverride = home;
        var log = GrokTranscriptLog.Open(id, cwd);
        Check(failures, "TRANSCRIPT-GIANT-OPEN", log is not null, $"path={(log?.Path ?? "-")}");
        if (log is null) return;
        log.IndexReady.GetAwaiter().GetResult();

        // 分配相位：只覆盖读页 + 逐行解析；夹具字符串构造在相位之外。
        alloc.ResetPhase();
        var cursor = log.Length;
        var seen = new List<string>();
        var pages = 0;
        var monotonic = true;
        var pageAccounting = true;
        var maxWindow = 0L;
        var maxExtra = 0L;
        var giantPages = 0;
        while (cursor > 0 && pages < 10)
        {
            var page = log.ReadBefore(cursor);
            if (page.Count == 0) break;
            if (page.StartOffset >= cursor) monotonic = false;
            if (page.ByteLength != page.WindowBytes + page.ExtraBytes) pageAccounting = false;
            if (page.ChunkCount != (int)((page.ByteLength + GrokTranscriptLog.ChunkBytes - 1) /
                GrokTranscriptLog.ChunkBytes)) pageAccounting = false;
            if (page.ExtraBytes > 0)
            {
                giantPages++;
                maxExtra = Math.Max(maxExtra, page.ExtraBytes);
            }
            maxWindow = Math.Max(maxWindow, page.WindowBytes);
            Console.WriteLine($"TRANSCRIPT-GIANT-PAGE  info  page={pages} lines={page.Count} " +
                              $"window={page.WindowBytes} extra={page.ExtraBytes} bytes={page.ByteLength} " +
                              $"chunks={page.ChunkCount} maxChunk={page.MaxChunkBytes}");
            for (var i = 0; i < page.Count; i++)
                if (page.ParseAt(i) is { } update) seen.Add(update.Text ?? "");
            cursor = page.StartOffset;
            pages++;
        }
        Check(failures, "TRANSCRIPT-GIANT-PAGES",
            cursor == 0 && monotonic && seen.Count == texts.Length &&
            seen.Count(text => text == giant) == 1 &&
            giantPages == 1 && pageAccounting &&
            log.PeakRentBytes <= GrokTranscriptLog.ChunkBytes,
            $"pages={pages} lines={seen.Count} giant={seen.Count(t => t == giant)} " +
            $"giantPages={giantPages} maxWindow={maxWindow} maxExtra={maxExtra} " +
            $"peakRent={log.PeakRentBytes} cursor={cursor}");

        // >256 KB 且跨块的行必须能完整解析。
        var giantUpdate = seen.FirstOrDefault(text => text.Length > 256 * 1024);
        Check(failures, "TRANSCRIPT-GIANT-PARSE", giantUpdate == giant,
            $"parsed={(giantUpdate?.Length ?? -1)} expected={giant.Length}");

        var giantAlloc = alloc.Phase;
        // 仅记录：巨行正文物化（2.5 MB 字符 → 5 MB UTF-16 字符串）落在 LOH；GCAllocationTick
        // 是预算采样，短相位可能整段不触发 tick，因此这里只记录、不对 ≤4 MB 下断言。
        Console.WriteLine($"TRANSCRIPT-ALLOC-GIANT  info  maxEvent={giantAlloc.MaxBytes} " +
                          $"events={giantAlloc.Events} scope=giant-line-parse sampling=budget");
    }

    /// <summary>合成 6 MB 档案：新旧路径 20 页逐行 / 逐游标等价（整段参考切行）。</summary>
    private static void RunBigEquivalence(string home, string cwd, List<string> failures,
        AllocationMonitor alloc)
    {
        const int lineCount = 30_000;
        var bigId = Guid.NewGuid().ToString();
        var bigDir = Path.Combine(home, ".grok", "sessions", GrokSessionDisk.GrokEncodeDirName(cwd), bigId);
        Directory.CreateDirectory(bigDir);
        File.WriteAllText(Path.Combine(bigDir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = bigId, ["cwd"] = cwd },
            ["session_summary"] = "spike-big",
            ["updated_at"] = "2026-12-12T00:00:00Z",
            ["num_chat_messages"] = lineCount,
        }.ToJsonString());
        var bigFile = Path.Combine(bigDir, "updates.jsonl");
        {
            var sb = new StringBuilder(lineCount * 200);
            for (var i = 0; i < lineCount; i++) sb.Append(BigLine($"b{i:D5}-{new string('y', 120)}")).Append('\n');
            File.WriteAllText(bigFile, sb.ToString(), new UTF8Encoding(false));
        }
        GrokSessionDisk.HomeOverride = home;
        var bigLog = GrokTranscriptLog.Open(bigId, cwd);
        Check(failures, "TRANSCRIPT-EQ-OPEN", bigLog is not null, $"path={(bigLog?.Path ?? "-")}");
        if (bigLog is null) return;

        bigLog.IndexReady.GetAwaiter().GetResult();
        var (refStarts, refTexts) = ReferenceLines(File.ReadAllBytes(bigFile));
        // 温一遍读页 + 解析：IL 下第一次调用会把 JIT 分配记进相位（实测首跑 8.4 MB、次跑 262 KB），
        // 预算只该衡量稳态分配。
        var warm = bigLog.ReadBefore(bigLog.Length);
        if (warm.Count > 0) _ = warm.ParseAt(0);
        // 参考切行的整段字节数组在相位之外；只测量 20 页读页 + 逐行解析。
        alloc.ResetPhase();
        var eqCursor = bigLog.Length;
        var eqPages = 0;
        var equal = true;
        var detail = "";
        while (eqCursor > 0 && eqPages < 20)
        {
            var page = bigLog.ReadBefore(eqCursor);
            if (page.Count == 0) break;
            var firstLine = refStarts.IndexOf((int)page.StartOffset);
            if (firstLine < 0 || page.PageEnd != eqCursor)
            {
                equal = false;
                detail = $"page={eqPages} start={page.StartOffset} end={page.PageEnd}";
                break;
            }
            for (var i = 0; i < page.Count; i++)
            {
                var line = firstLine + i;
                if (line >= refStarts.Count || page.OffsetOf(i) != refStarts[line] ||
                    page.ParseAt(i)?.Text != ReferenceText(refTexts[line]))
                {
                    equal = false;
                    detail = $"page={eqPages} i={i} line={line} offset={page.OffsetOf(i)}";
                    break;
                }
            }
            if (!equal) break;
            eqCursor = page.StartOffset;
            eqPages++;
        }
        Check(failures, "TRANSCRIPT-EQ-PAGES", equal && eqPages == 20,
            $"pages={eqPages} equal={equal} cursor={eqCursor} lines={refStarts.Count} {detail}");
        var eqAlloc = alloc.Phase;
        // NativeAOT 不产出 GCAllocationTick（CI 实测 events=0、maxEvent=0）：预算断言只在 IL 下有意义，
        // 否则每次 AOT 发布都会误报。功能等价性（EQ-PAGES）照常断言。
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            Console.WriteLine($"TRANSCRIPT-ALLOC-EQ  info  AOT 无 GCAllocationTick，跳过预算断言 " +
                              $"events={eqAlloc.Events} maxEvent={eqAlloc.MaxBytes}");
        else
            Check(failures, "TRANSCRIPT-ALLOC-EQ",
                eqAlloc.Events > 0 && eqAlloc.MaxBytes < 4 * 1024 * 1024,
                $"maxEvent={eqAlloc.MaxBytes} events={eqAlloc.Events} threshold={4 * 1024 * 1024} " +
                $"scope=20pages+parse");
    }

    /// <summary>追加一个用户回合：1 个 UserRow + <paramref name="tools"/> 个工具行。</summary>
    private static void AddFoldTurn(SessionRuntime runtime, string label, int tools)
    {
        runtime.Rows.Add(new UserRow($"{label}用户输入"));
        for (var i = 0; i < tools; i++)
            runtime.Rows.Add(new ToolRow($"{label}-{i}", "read_file", "read", $"{label} 工具 {i}"));
    }

    /// <summary>写一份会话更新流：分片 / 思考 / 工具 / 计划 + 会被跳过的用量与非会话行。</summary>
    private static int WriteUpdates(string path, string sessionId)
    {
        var sb = new StringBuilder();
        var count = 0;
        void Emit(JsonObject update)
        {
            sb.Append(new JsonObject
            {
                ["timestamp"] = 1_796_717_277,
                ["method"] = "session/update",
                ["params"] = new JsonObject { ["sessionId"] = sessionId, ["update"] = update },
            }.ToJsonString()).Append('\n');
            count++;
        }

        for (var i = 0; i < 40; i++)
            Emit(new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["content"] = Text($"u{i}") });
        for (var i = 0; i < 60; i++)
            Emit(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = Text($"a{i}") });
        for (var i = 0; i < 5; i++)
            Emit(new JsonObject { ["sessionUpdate"] = "agent_thought_chunk", ["content"] = Text($"t{i}") });
        for (var i = 0; i < 3; i++)
            Emit(new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = $"call-{i}",
                ["title"] = "读取文件",
                ["rawInput"] = new JsonObject { ["path"] = "a.cs" },
            });
        for (var i = 0; i < 3; i++)
            Emit(new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update",
                ["toolCallId"] = $"call-{i}",
                ["status"] = "completed",
            });
        Emit(new JsonObject
        {
            ["sessionUpdate"] = "plan",
            ["entries"] = new JsonArray(new JsonObject { ["content"] = "步骤", ["status"] = "pending" }),
        });
        Emit(new JsonObject { ["sessionUpdate"] = "usage_update", ["totalTokens"] = 1234 });
        sb.Append(new JsonObject { ["method"] = "vendor/other", ["params"] = new JsonObject() }.ToJsonString()).Append('\n');
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        // usage_update 会被读取器跳过，不计入可解析事件。
        return count - 1;
    }

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static string BigLine(string text) => new JsonObject
    {
        ["timestamp"] = 1,
        ["method"] = "session/update",
        ["params"] = new JsonObject
        {
            ["sessionId"] = "s",
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = Text(text),
            },
        },
    }.ToJsonString();

    /// <summary>参考正文：从整段切出的行 JSON 里取 <c>params.update.content.text</c>。</summary>
    private static string ReferenceText(string json) =>
        JsonNode.Parse(json)!["params"]!["update"]!["content"]!["text"]!.GetValue<string>();

    /// <summary>整段参考切行：行首偏移与正文（尾部残行保留，与读取器同口径）。</summary>
    private static (List<int> Starts, List<string> Texts) ReferenceLines(byte[] raw)
    {
        var starts = new List<int>();
        var texts = new List<string>();
        var cursor = 0;
        while (cursor < raw.Length)
        {
            var nl = Array.IndexOf(raw, (byte)'\n', cursor);
            var stop = nl < 0 ? raw.Length : nl;
            if (stop > cursor)
            {
                starts.Add(cursor);
                texts.Add(Encoding.UTF8.GetString(raw, cursor, stop - cursor));
            }
            if (nl < 0) break;
            cursor = nl + 1;
        }
        return (starts, texts);
    }

    private static void Check(List<string> failures, string name, bool ok, string detail)
    {
        Console.WriteLine($"{name}  {(ok ? "ok" : "FAIL")}  {detail}");
        if (!ok) failures.Add($"{name} {detail}");
    }
}
