using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// vm：会话流 ViewModel 的纯本地断言（不起 agent、不建窗口）。
/// 覆盖两处增量状态机的等价性：流式切分器的增量结果必须与一次性切分逐字符一致
/// （含同长替换、回撤、围栏），工具段正文的 JSON 判定必须能双向翻转。
/// </summary>
public static class VmScenario
{
    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== 场景 vm：流式切分与工具段正文 ===");
        try
        {
            ScannerMatchesSplit(failures);
            TailFlushLandsLatest(failures);
            TailStopsReshapingPastCap(failures);
            JsonFlagFlipsBothWays(failures);
        }
        catch (Exception ex)
        {
            failures.Add($"vm: 场景异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Console.WriteLine();
        }
    }

    /// <summary>
    /// 增量切分器 vs 一次性切分：同一串输入逐步喂给 Scanner，每一步都要与 Split 的结果相同。
    /// 同长替换两条是本次修复的回归点——旧实现按长度判断「没变化」，会把已封口段留在尾部。
    /// </summary>
    private static void ScannerMatchesSplit(List<string> failures)
    {
        var cases = new (string Name, string[] Steps)[]
        {
            ("append", ["a", "a\n", "a\n\n", "a\n\nb", "a\n\nb\n", "a\n\nb\n\nc"]),
            ("same-len-blank-move", ["a\n\nb\nc", "a\nb\n\nc"]),
            ("same-len-blank-to-tail", ["para\n\nxx", "para\n\n\n\n"]),
            ("rollback", ["one\n\ntwo\n\nthree", "one\n\ntwo"]),
            ("fence", [
                "```cs\nvar x = 1;\n",
                "```cs\nvar x = 1;\nvar y = 2;\n",
                "```cs\nvar x = 1;\nvar y = 2;\n```\n\ntail",
            ]),
            ("ansi", ["x\u001b[31mred", "x\u001b[31mred\u001b[0m\n\n"]),
        };

        foreach (var (name, steps) in cases)
        {
            var scanner = new StreamingMarkdown.Scanner();
            var ok = true;
            var detail = $"{steps.Length} 步一致";
            foreach (var text in steps)
            {
                var got = scanner.Scan(text);
                var want = StreamingMarkdown.Split(text);
                if (got.Body == want.Body && got.Tail == want.Tail) continue;
                ok = false;
                detail = $"{Compact(text)} → scanner({Compact(got.Body)}|{Compact(got.Tail)}) " +
                         $"split({Compact(want.Body)}|{Compact(want.Tail)})";
                break;
            }
            Check(failures, $"VM-SCANNER-{name}", ok, detail);
        }
    }

    /// <summary>流式写回：后到的分片必须落到 Text 与尾部，同长但内容变化的串不能丢。</summary>
    private static void TailFlushLandsLatest(List<string> failures)
    {
        var row = new AssistantRow("先说一句");
        Check(failures, "VM-ROW-INIT",
            row.BodyText.Length == 0 && row.TailText == "先说一句",
            $"body='{Compact(row.BodyText)}' tail='{Compact(row.TailText)}'");

        row.AppendStreaming("\n\n第二段");
        row.FlushStreaming();
        Check(failures, "VM-ROW-SEAL",
            row.BodyText == "先说一句\n" && row.TailText == "第二段",
            $"body='{Compact(row.BodyText)}' tail='{Compact(row.TailText)}'");

        // 只有控制序列、可见文本没变：Text 不变，尾部也不能被清空。
        row.AppendStreaming("\u001b[31m");
        row.FlushStreaming();
        var kept = row.TailText == "第二段";

        row.AppendStreaming("！");
        row.FlushStreaming();
        var landed = row.TailText == "第二段！";
        Check(failures, "VM-ROW-ANSI-TAIL", kept && landed,
            $"kept={kept} landed={landed} tail='{Compact(row.TailText)}'");

        // 截断后长度不再增长：同长（且同内容）的写回应保持不动，不能清空已显示文本。
        var longRow = new AssistantRow(new string('x', StreamCap.MaxChars + 16));
        longRow.FlushStreaming();
        var capped = longRow.Text.EndsWith(StreamCap.Marker, StringComparison.Ordinal) &&
                     longRow.Text.Length == StreamCap.MaxChars + StreamCap.Marker.Length;
        longRow.AppendStreaming("more");
        longRow.FlushStreaming();
        Check(failures, "VM-ROW-CAP", capped && longRow.Text.Length == StreamCap.MaxChars + StreamCap.Marker.Length,
            $"len={longRow.Text.Length} marker={longRow.Text.EndsWith(StreamCap.Marker, StringComparison.Ordinal)}");
    }

    /// <summary>
    /// 尾部跨过 Markdown 上限后不能整体换形：已渲染的 Markdown 头段一旦切定就不再变，
    /// 余量只进纯文本续段；整段收尾时才并回正文。
    /// </summary>
    private static void TailStopsReshapingPastCap(List<string> failures)
    {
        // 一个一直不封口的代码围栏：80 行 × 64 字符，跨过 4 KB 上限后仍持续追加。
        var row = new AssistantRow("段首\n\n");
        row.FlushStreaming();
        row.AppendStreaming("```cs\n");
        var line = new string('x', 63) + "\n";
        string? previousMarkdown = null;
        var monotonic = true;
        var covered = true;
        var restGrew = false;
        var lastRest = 0;
        for (var i = 0; i < 80; i++)
        {
            row.AppendStreaming(line);
            row.FlushStreaming();
            if (previousMarkdown is { } prev && !row.TailMarkdown.StartsWith(prev, StringComparison.Ordinal))
            {
                monotonic = false;
            }
            previousMarkdown = row.TailMarkdown;
            if (row.TailMarkdown.Length + row.TailPlainRest.Length != row.TailText.Length) covered = false;
            if (row.TailPlainRest.Length > lastRest) restGrew = true;
            lastRest = row.TailPlainRest.Length;
        }
        Check(failures, "VM-TAIL-SPLIT",
            monotonic && covered && restGrew && row.TailPlainMono &&
            row.TailMarkdown.Length >= AssistantRow.TailMarkdownCap - 64 &&
            row.TailMarkdown.Length <= AssistantRow.TailMarkdownCap,
            $"head={row.TailMarkdown.Length} rest={row.TailPlainRest.Length} tail={row.TailText.Length} " +
            $"mono={row.TailPlainMono} grew={restGrew}");

        row.FinalizeStreaming();
        // 收尾只封口分片缓冲：已渲染的 Markdown 头段 / 纯文本续段保持原样，
        // 不再把整段 TailText 回写成 BodyText（那会让 MarkdownBlock 在收尾这一拍重建整行）。
        Check(failures, "VM-TAIL-FINAL",
            row.TailText.Length == 0 && row.HasMarkdownTail && row.HasPlainTail &&
            row.Text.Length > AssistantRow.TailMarkdownCap,
            $"body={row.BodyText.Length} tail={row.TailText.Length} " +
            $"head={row.TailMarkdown.Length} rest={row.TailPlainRest.Length} " +
            $"plain={row.HasPlainTail}");
    }

    /// <summary>工具段正文：JSON 判定要能 true→false（尾部追加了非 JSON 文本 / 拼接了两份文档）。</summary>
    private static void JsonFlagFlipsBothWays(List<string> failures)
    {
        var section = new ToolSection("t", "read", "{\"a\":1}");
        Check(failures, "VM-JSON-ENTER", section.IsJson && !section.ShowRawBody,
            $"isJson={section.IsJson} raw={section.ShowRawBody}");

        section.UpdateBody("{\"a\":1}\n读取完成 3 个文件");
        var exitOnText = !section.IsJson && section.ShowRawBody;

        section.UpdateBody("{\"a\":1,\"b\":[2,3]}");
        var reenter = section.IsJson;

        section.UpdateBody("{\"a\":1}{\"b\":2}");
        var exitOnConcat = !section.IsJson;

        Check(failures, "VM-JSON-EXIT", exitOnText && reenter && exitOnConcat,
            $"text={exitOnText} reenter={reenter} concat={exitOnConcat}");
    }

    private static void Check(List<string> failures, string tag, bool ok, string detail)
    {
        Console.WriteLine($"  [{tag}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add($"vm: {tag} — {detail}");
    }

    private static string Compact(string text, int max = 60)
    {
        var flat = text.ReplaceLineEndings("\\n");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
