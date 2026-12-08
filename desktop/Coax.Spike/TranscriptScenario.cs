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
