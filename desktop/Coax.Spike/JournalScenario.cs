using Coax.Acp;
using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// 持久会话日志（<see cref="SessionJournal"/>）回归：
/// 跨重启读回、按 Seq 去重取最后一份、窗口之前的页不消费。
/// </summary>
internal static class JournalScenario
{
    public static async Task RunAsync(List<string> failures)
    {
        Console.WriteLine("=== 场景 journal：持久历史 / 重启读回 / 去重 ===");
        var root = Path.Combine(Path.GetTempPath(), "coax", "journal-spike",
            Guid.NewGuid().ToString("N"));
        try
        {
            var journal = SessionJournal.OpenAt(root);
            for (var seq = 0; seq < 600; seq++) journal.Append(Snapshot(seq, $"assistant-{seq}"));
            var count = journal.Count;
            var chars = journal.Chars;
            await journal.FlushAsync();
            journal.Dispose();

            Check(failures, "JOURNAL-COUNT", count == 600, $"count={count}");
            Check(failures, "JOURNAL-CHARS", chars > 0, $"chars={chars}");

            // 跨重启：索引存在时不再扫全量文件，行序仍按 Seq。
            journal = SessionJournal.OpenAt(root);
            var tail = await journal.ReadTailAsync(100);
            Check(failures, "JOURNAL-TAIL-ORDER",
                tail.Count == 100 && tail[0].Seq == 500 && tail[^1].Seq == 599,
                $"count={tail.Count} first={tail.FirstOrDefault()?.Seq} last={tail.LastOrDefault()?.Seq}");

            var before = await journal.ReadBeforeAsync(500, 50);
            Check(failures, "JOURNAL-BEFORE",
                before.Count == 50 && before[0].Seq == 450 && before[^1].Seq == 499,
                $"count={before.Count} first={before.FirstOrDefault()?.Seq} last={before.LastOrDefault()?.Seq}");

            // 同一 Seq 的流式终稿覆盖初稿：读取只看最后一份。
            journal.Append(Snapshot(599, "assistant-599-final"));
            var last = await journal.ReadTailAsync(1);
            Check(failures, "JOURNAL-UPSERT",
                last.Count == 1 && last[0].Seq == 599 && last[0].Text == "assistant-599-final",
                $"count={last.Count} seq={last.FirstOrDefault()?.Seq} text='{last.FirstOrDefault()?.Text}'");
            journal.Dispose();

            // 文件在，关掉再开仍能读；显式删除才清目录。
            journal = SessionJournal.OpenAt(root);
            var again = await journal.ReadTailAsync(1);
            Check(failures, "JOURNAL-REOPEN",
                again.Count == 1 && again[0].Text == "assistant-599-final",
                $"count={again.Count} text='{again.FirstOrDefault()?.Text}'");
            journal.Dispose();

            SessionJournal.DeleteAt(root);
            Check(failures, "JOURNAL-DELETE", !Directory.Exists(root), $"exists={Directory.Exists(root)}");
        }
        catch (Exception ex)
        {
            failures.Add("JOURNAL-EXCEPTION " + ex);
            Console.WriteLine("  FAIL JOURNAL-EXCEPTION " + ex.Message);
        }
        finally
        {
            SessionJournal.DeleteAt(root);
        }
    }

    private static RowSnapshot Snapshot(int seq, string text) => new()
    {
        Kind = RowSnapshotKind.Assistant,
        Seq = seq,
        Text = text,
        Chars = text.Length,
    };

    private static void Check(List<string> failures, string name, bool ok, string detail)
    {
        Console.WriteLine($"{name}  {(ok ? "ok" : "FAIL")}  {detail}");
        if (!ok) failures.Add($"{name} {detail}");
    }
}
