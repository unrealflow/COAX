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
                runtime.HasTranscriptEarlier && runtime.ArchivedRemaining == 0,
                $"earlier={runtime.HasTranscriptEarlier} archived={runtime.ArchivedRemaining} cursor={runtime.TranscriptCursor}");
            runtime.ResetTranscript();
            Check(failures, "TRANSCRIPT-RESET",
                !runtime.HasTranscriptEarlier && runtime.TranscriptCursor == 0,
                $"earlier={runtime.HasTranscriptEarlier} cursor={runtime.TranscriptCursor}");

            // 新会话跑完一轮不应出现「显示更早」：裁剪只有内存档案，游标为 0。
            runtime.TranscriptCursor = 0;
            var assistant = new AssistantRow("一轮回复正文");
            assistant.Seq = runtime.NextRowSeq();
            runtime.Rows.Add(assistant);
            for (var i = 0; i < 10; i++) runtime.EnforceRowBudget();
            Check(failures, "TRANSCRIPT-NO-PHANTOM",
                !runtime.HasTranscriptEarlier && runtime.ArchivedRemaining == 0,
                $"earlier={runtime.HasTranscriptEarlier} archived={runtime.ArchivedRemaining} rows={runtime.Rows.Count}");

            // ── 折叠底 / 受保护前缀（docs/design/done/2026-12-09-history-fold-retention-chatacp-parity.md §6.1） ──
            // 上限之内一行不裁：单回合 800 行（远超旧的 400 上限）也必须完整保留。
            var oneTurn = new SessionRuntime { LocalId = "fold-one-turn", Session = session };
            AddFoldTurn(oneTurn, "单回合", tools: 800);
            for (var i = 0; i < 10; i++) oneTurn.EnforceRowBudget();
            Check(failures, "FOLD-FLOOR-ONE-TURN",
                oneTurn.Rows.Count == 801 && oneTurn.TrimmedRows == 0 && oneTurn.FoldFloor == 0,
                $"rows={oneTurn.Rows.Count} trimmed={oneTurn.TrimmedRows} floor={oneTurn.FoldFloor} " +
                $"protected={oneTurn.ProtectedStart}");

            // 10 轮 × 200 行 = 2000 行：超过 1600 上限才裁掉最早的 2 轮，最近 3 个用户回合整段在。
            var threeTurns = new SessionRuntime { LocalId = "fold-three-turns", Session = session };
            for (var turn = 0; turn < 10; turn++) AddFoldTurn(threeTurns, $"第 {turn} 轮", tools: 199);
            var floorBefore = threeTurns.FoldFloor;
            for (var i = 0; i < 10; i++) threeTurns.EnforceRowBudget();
            var archivedOk = WaitArchived(threeTurns, 400, 4000);
            var firstKept = (threeTurns.Rows.FirstOrDefault() as UserRow)?.Text ?? "";
            Check(failures, "FOLD-FLOOR-THREE-TURNS",
                threeTurns.Rows.Count == SessionRuntime.ProtectedRowCeiling &&
                threeTurns.TrimmedRows == 400 && firstKept == "第 2 轮用户输入" && archivedOk,
                $"floorBefore={floorBefore} rows={threeTurns.Rows.Count} trimmed={threeTurns.TrimmedRows} " +
                $"first='{firstKept}' archived={threeTurns.ArchivedRemaining} archivedOk={archivedOk} " +
                $"floor={threeTurns.FoldFloor} protected={threeTurns.ProtectedStart}");

            // 巨型单回合也是「最近的用户回合」：受保护前缀不能被 1600 上限折掉（§4.1 硬承诺）。
            var ceiling = new SessionRuntime { LocalId = "fold-ceiling", Session = session };
            AddFoldTurn(ceiling, "巨型回合", tools: 3000);
            for (var i = 0; i < 10; i++) ceiling.EnforceRowBudget();
            Check(failures, "FOLD-FLOOR-CEILING",
                ceiling.Rows.Count == 3001 && ceiling.TrimmedRows == 0 && ceiling.ProtectedStart == 0,
                $"rows={ceiling.Rows.Count} trimmed={ceiling.TrimmedRows} floor={ceiling.FoldFloor} " +
                $"ceiling={SessionRuntime.ProtectedRowCeiling} protected={ceiling.ProtectedStart}");

            // 最近 3 个用户回合合计超过 1600 行：硬承诺优先，整段保留，不能按固定行数裁进最近回合。
            var heavyTurns = new SessionRuntime { LocalId = "fold-heavy-turns", Session = session };
            for (var turn = 0; turn < 10; turn++) AddFoldTurn(heavyTurns, $"第 {turn} 轮", tools: 599);
            for (var i = 0; i < 10; i++) heavyTurns.EnforceRowBudget();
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
            for (var i = 0; i < 10; i++) revealed.EnforceRowBudget();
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
            for (var i = 0; i < 10; i++) pinned.EnforceRowBudget();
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
            GrokSessionDisk.HomeOverride = null;
            if (Environment.GetEnvironmentVariable("COAX_TRANSCRIPT_REAL") is { Length: > 0 } real &&
                GrokTranscriptLog.Open(real, null) is { } realLog)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var realSlice = realLog.ReadTail();
                var realUpdates = 0;
                for (var i = 0; i < realSlice.Count; i++) if (realSlice.ParseAt(i) is not null) realUpdates++;
                Check(failures, "TRANSCRIPT-REAL-TAIL", realUpdates > 0,
                    $"lines={realSlice.Count} updates={realUpdates} " +
                    $"bytes={new FileInfo(realLog.Path).Length} start={realSlice.StartOffset} " +
                    $"ms={watch.ElapsedMilliseconds}");
            }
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

    /// <summary>追加一个用户回合：1 个 UserRow + <paramref name="tools"/> 个工具行。</summary>
    private static void AddFoldTurn(SessionRuntime runtime, string label, int tools)
    {
        runtime.Rows.Add(new UserRow($"{label}用户输入"));
        for (var i = 0; i < tools; i++)
            runtime.Rows.Add(new ToolRow($"{label}-{i}", "read_file", "read", $"{label} 工具 {i}"));
    }

    /// <summary>等后台档案批任务把裁掉的行计入计数（ApplyBatch 是异步写链）。</summary>
    private static bool WaitArchived(SessionRuntime runtime, int expected, int timeoutMs)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (runtime.ArchivedRemaining == expected) return true;
            Thread.Sleep(25);
        }
        return runtime.ArchivedRemaining == expected;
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

    private static void Check(List<string> failures, string name, bool ok, string detail)
    {
        Console.WriteLine($"{name}  {(ok ? "ok" : "FAIL")}  {detail}");
        if (!ok) failures.Add($"{name} {detail}");
    }
}
