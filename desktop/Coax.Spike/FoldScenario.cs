using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Coax.Acp;

namespace Coax.Spike;

/// <summary>
/// 折叠预览（K1）回归：新实现与整改前实现逐字符对拍，并给出 UI 线程成本。
/// 旧实现原样保留在 <see cref="Reference"/>，只用于对拍，不参与产品路径。
/// </summary>
internal static class FoldScenario
{
    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== 场景 fold：预览折叠对拍与成本 ===");

        // 1) 固定边界 + 随机差分。
        foreach (var text in EdgeCases())
            Compare(text, failures);
        var random = new Random(20261208);
        for (var i = 0; i < 400; i++)
        {
            var length = random.Next(0, 4000);
            var sb = new StringBuilder(length);
            for (var j = 0; j < length; j++)
            {
                var roll = random.Next(100);
                sb.Append(roll < 8 ? '\n' : roll < 11 ? '\r' : roll < 14 ? ' ' : roll < 16 ? '汉' : (char)('a' + random.Next(26)));
            }
            Compare(sb.ToString(), failures);
        }

        // 2) 预览源已被夹到首尾片段（带 PreviewMarker）时，省略行必须写裸 `…`：
        //    中间的行数不可知，不能把首尾片段的行数当成全文行数展示。
        var marked = string.Join('\n', Enumerable.Range(0, 200)) +
                     ToolOutputStore.PreviewMarker +
                     string.Join('\n', Enumerable.Range(300, 200));
        foreach (var kind in new[] { "read", "execute", "other" })
        {
            var output = FoldPreviewContract.For(kind, marked);
            if (output.Contains("lines", StringComparison.Ordinal))
                failures.Add($"fold: marker branch counted lines (kind={kind})");
            if (!output.Contains('…'))
                failures.Add($"fold: marker branch lost ellipsis (kind={kind})");
        }

        // 2) 成本（预热后取 3 次最小值；与本机 CPU 绑定，只作前后对照）。
        Console.WriteLine("chars,shape,fold_ms,allocKB,old_ms,old_allocKB");
        foreach (var (chars, manyLines) in new[]
        {
            (4_000, false), (4_000, true), (64_000, false), (64_000, true),
            (256_000, false), (256_000, true), (1_000_000, false), (1_000_000, true),
            (4_000_000, false), (4_000_000, true), (8_000_000, false), (8_000_000, true),
        })
        {
            var text = Build(chars, manyLines);
            var kind = manyLines ? "execute" : "other";
            var foldMs = Measure(() => FoldPreviewContract.For(kind, text), out var foldAlloc);
            var oldMs = Measure(() => Reference.For(kind, text), out var oldAlloc);
            Console.WriteLine($"{chars},{(manyLines ? "60col-lines" : "one-long-line")}," +
                              $"{foldMs:0.00},{foldAlloc / 1024},{oldMs:0.00},{oldAlloc / 1024}");
        }
        Console.WriteLine();
    }

    private static void Compare(string text, List<string> failures)
    {
        foreach (var kind in new[] { "read", "execute", "other" })
        {
            var expected = Reference.For(kind, text);
            var actual = FoldPreviewContract.For(kind, text);
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                var at = 0;
                while (at < expected.Length && at < actual.Length && expected[at] == actual[at]) at++;
                failures.Add($"fold: For({kind}) mismatch len={text.Length} at={at} " +
                             $"expectedLen={expected.Length} actualLen={actual.Length} " +
                             $"e={(at < expected.Length ? ((int)expected[at]).ToString() : "end")} " +
                             $"a={(at < actual.Length ? ((int)actual[at]).ToString() : "end")} " +
                             $"expected=[{Escape(expected)}] actual=[{Escape(actual)}] " +
                             $"input=[{Escape(text)}]");
                return;
            }
        }
        if (Reference.WrapLines(text).Count != FoldPreviewContract.WrapLines(text).Count)
            failures.Add($"fold: WrapLines count mismatch len={text.Length}");
        if (Reference.HeadVisual(text, 3) != FoldPreviewContract.HeadVisual(text, 3))
            failures.Add($"fold: HeadVisual mismatch len={text.Length}");
        var expectedCanFold = Reference.VisualLineCount(text) > 3;
        var actualCanFold = FoldPreviewContract.CountVisualLinesUpTo(text, FoldPreviewContract.PromptColumns, 4) > 3;
        if (expectedCanFold != actualCanFold)
            failures.Add($"fold: CanFold mismatch len={text.Length}");
    }

    private static string Escape(string value) =>
        value.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "\\0");

    private static IEnumerable<string> EdgeCases()
    {
        yield return "";
        yield return "\n";
        yield return "\r\n";
        yield return "a";
        yield return "a\n";
        yield return "a\n\nb";
        yield return new string('a', 47) + "\n" + new string('b', 49);
        yield return string.Join(' ', Enumerable.Repeat("word", 120));
        yield return string.Join('\n', Enumerable.Range(0, 400));
    }

    private static string Build(int chars, bool manyLines)
    {
        var random = new Random(chars ^ (manyLines ? 1 : 0));
        var sb = new StringBuilder(chars + chars / 60 + 8);
        var written = 0;
        while (written < chars)
        {
            var take = Math.Min(manyLines ? 60 : chars, chars - written);
            for (var i = 0; i < take; i++)
            {
                var roll = random.Next(100);
                sb.Append(roll < 6 ? ' ' : roll == 6 ? '汉' : (char)('a' + random.Next(26)));
            }
            written += take;
            if (manyLines && written < chars) sb.Append('\n');
        }
        return sb.ToString();
    }

    private static double Measure(Func<string> run, out long alloc)
    {
        run();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(true);
        var best = double.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var clock = Stopwatch.StartNew();
            run();
            clock.Stop();
            if (clock.Elapsed.TotalMilliseconds < best) best = clock.Elapsed.TotalMilliseconds;
        }
        alloc = GC.GetTotalAllocatedBytes(true) - before;
        return best;
    }

    /// <summary>整改前实现（2026-12-08 卡顿取证时的 Coax.Acp/FoldPreviewContract.cs）。</summary>
    private static class Reference
    {
        private const int PreviewColumns = 48;
        private const int PromptColumns = 48;
        private const int ReadHeadLines = 5, ReadTailLines = 3, ExecuteHeadLines = 2, ExecuteTailLines = 3, DefaultHeadLines = 3;

        public static string For(string kind, string text) => For(kind, text, PreviewColumns);

        public static string For(string kind, string text, int columns)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (columns < 8) columns = 8;
            return kind switch
            {
                "read" or "list" => HeadTailVisual(text, ReadHeadLines, ReadTailLines, false, columns),
                "execute" => HeadTailVisual(text, ExecuteHeadLines, ExecuteTailLines, true, columns),
                _ => HeadTailVisual(text, DefaultHeadLines, 0, true, columns),
            };
        }

        public static int VisualLineCount(string text) => WrapLines(text, PromptColumns).Count;

        public static List<string> WrapLines(string text, int columns = PreviewColumns)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text)) return result;
            if (columns < 1) columns = 1;
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n') continue;
                AppendWrapped(result, text[start..i], columns);
                start = i + 1;
            }
            if (start < text.Length) AppendWrapped(result, text[start..], columns);
            return result;
        }

        public static string HeadVisual(string text, int lines, int columns = PromptColumns)
        {
            if (string.IsNullOrEmpty(text) || lines <= 0) return "";
            if (columns < 8) columns = 8;
            var wrapped = WrapLines(text, columns);
            if (wrapped.Count <= lines) return string.Join("\n", wrapped);
            var head = new List<string>(lines);
            for (var i = 0; i < lines; i++) head.Add(wrapped[i]);
            var budget = Math.Max(1, columns - 2);
            head[lines - 1] = TrimToWidth(head[lines - 1], budget).TrimEnd() + " …";
            return string.Join("\n", head);
        }

        private static string HeadTailVisual(string text, int first, int last, bool withCount, int columns)
        {
            var lines = WrapLines(text, columns);
            var total = lines.Count;
            if (total <= first + last) return string.Join("\n", lines);
            var output = new StringBuilder();
            for (var i = 0; i < first && i < total; i++)
            {
                if (i > 0) output.Append('\n');
                output.Append(lines[i]);
            }
            if (last <= 0)
            {
                output.Append('\n').Append(withCount ? $"… +{total - first} lines" : "…");
                return output.ToString();
            }
            output.Append('\n').Append(withCount ? $"… +{total - first - last} lines" : "…");
            for (var i = total - last; i < total; i++) output.Append('\n').Append(lines[i]);
            return output.ToString();
        }

        private static void AppendWrapped(List<string> output, string line, int columns)
        {
            var end = line.Length;
            if (end > 0 && line[end - 1] == '\r') end--;
            if (end == 0)
            {
                output.Add("");
                return;
            }
            var start = 0;
            while (start < end)
            {
                var width = 0;
                var lastSpace = -1;
                var i = start;
                while (i < end)
                {
                    if (Rune.DecodeFromUtf16(line.AsSpan(i, end - i), out var rune, out var consumed) != OperationStatus.Done)
                    {
                        rune = Rune.ReplacementChar;
                        consumed = 1;
                    }
                    var cell = RuneWidth(rune);
                    if (width + cell > columns && i > start) break;
                    if (rune.Value == ' ') lastSpace = i;
                    width += cell;
                    i += consumed;
                }
                if (i >= end)
                {
                    output.Add(line[start..end]);
                    return;
                }
                var cut = lastSpace > start ? lastSpace : i;
                output.Add(line[start..cut]);
                start = lastSpace > start ? lastSpace + 1 : i;
                while (start < end && line[start] == ' ') start++;
            }
        }

        private static string TrimToWidth(string line, int maxWidth)
        {
            var width = 0;
            var i = 0;
            var span = line.AsSpan();
            while (i < span.Length)
            {
                if (Rune.DecodeFromUtf16(span[i..], out var rune, out var consumed) != OperationStatus.Done) break;
                var cell = RuneWidth(rune);
                if (width + cell > maxWidth) break;
                width += cell;
                i += consumed;
            }
            return line[..i];
        }

        private static int RuneWidth(Rune rune)
        {
            if (rune.Value == 0) return 0;
            if (Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
                return 0;
            return IsWide(rune.Value) ? 2 : 1;
        }

        private static bool IsWide(int value) => value is
            >= 0x1100 and <= 0x115F or
            0x2329 or 0x232A or
            >= 0x2E80 and <= 0x303E or
            >= 0x3041 and <= 0x33FF or
            >= 0x3400 and <= 0x4DBF or
            >= 0x4E00 and <= 0x9FFF or
            >= 0xA000 and <= 0xA4CF or
            >= 0xA960 and <= 0xA97F or
            >= 0xAC00 and <= 0xD7A3 or
            >= 0xF900 and <= 0xFAFF or
            >= 0xFE10 and <= 0xFE19 or
            >= 0xFE30 and <= 0xFE6F or
            >= 0xFF00 and <= 0xFF60 or
            >= 0xFFE0 and <= 0xFFE6 or
            >= 0x1F300 and <= 0x1F64F or
            >= 0x1F900 and <= 0x1F9FF or
            >= 0x1FA70 and <= 0x1FAFF or
            >= 0x20000 and <= 0x3FFFD;
    }
}
