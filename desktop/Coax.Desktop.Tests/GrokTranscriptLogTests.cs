using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// P1-A：稀疏行索引（updates.idx）+ 分块读页。
/// 断言锚点与真实行首一致、单页 ≤ 2 MB / 800 行、追加只补尾部、残行行为、不可写目录退化。
/// </summary>
[Collection("hibernation-serial")]
public sealed class GrokTranscriptLogTests
{
    private static readonly string Cwd = Path.Combine(Path.GetTempPath(), "coax-transcript-ws");

    [Fact]
    public async Task Index_AnchorsMatchRealLineStarts()
    {
        var lines = new List<string>();
        for (var i = 0; i < 300; i++) lines.Add(Line($"m{i}", pad: i % 7 == 0 ? 4000 : 0));
        var fixture = Fixture(lines);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            await log.EnsureIndexedAsync();

            Assert.Equal(300, log.IndexedLines);
            Assert.Equal(1 + 300 / GrokTranscriptLog.IndexStride, log.IndexAnchors.Count);
            var raw = File.ReadAllBytes(fixture.File);
            foreach (var (line, offset) in log.IndexAnchors)
            {
                Assert.True(offset == 0 || raw[offset - 1] == (byte)'\n',
                    $"anchor {line} offset {offset} is not a line start");
                // 行号 = offset 之前的换行数。
                var counted = 0;
                for (var i = 0; i < offset; i++)
                    if (raw[i] == (byte)'\n') counted++;
                Assert.Equal(line, counted);
            }

            // 读页起点的偏移必须落在真实行首集合里（索引对齐，或按残行规则对齐到下一行）。
            var starts = LineStarts(raw);
            var slice = log.ReadTail();
            Assert.Contains(slice.StartOffset, starts);
            for (var i = 0; i < slice.Count; i++)
                Assert.Contains(slice.OffsetOf(i), starts);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Pages_AreByteAndLineBounded()
    {
        var lines = new List<string>();
        for (var i = 0; i < 2100; i++) lines.Add(Line($"l{i}", pad: i % 11 == 0 ? 3000 : 0));
        var fixture = Fixture(lines);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var pages = 0;
            var cursor = log.Length;
            while (cursor > 0 && pages < 40)
            {
                var slice = log.ReadBefore(cursor);
                Assert.False(slice.Failed, $"page at {cursor} exhausted back-off");
                Assert.True(slice.ByteLength <= GrokTranscriptLog.WindowBytes,
                    $"page bytes {slice.ByteLength} > {GrokTranscriptLog.WindowBytes}");
                // 普通页没有回退扩读：实际读取字节 = 页窗口字节。
                Assert.Equal(slice.WindowBytes, slice.ByteLength);
                Assert.Equal(0L, slice.ExtraBytes);
                // 单块 ≤ 256 KB：顺序扫描不产生页级大块。
                Assert.True(slice.MaxChunkBytes <= GrokTranscriptLog.ChunkBytes,
                    $"block {slice.MaxChunkBytes} > {GrokTranscriptLog.ChunkBytes}");
                Assert.Equal((int)((slice.ByteLength + GrokTranscriptLog.ChunkBytes - 1) / GrokTranscriptLog.ChunkBytes),
                    slice.ChunkCount);
                Assert.True(log.PeakRentBytes <= GrokTranscriptLog.ChunkBytes,
                    $"rent {log.PeakRentBytes} > {GrokTranscriptLog.ChunkBytes}");
                Assert.InRange(slice.Count, 0, GrokTranscriptLog.WindowLines);
                pages++;
                if (slice.Count == 0) break;
                Assert.True(slice.StartOffset < cursor, "cursor must move backwards");
                cursor = slice.StartOffset;
            }
            Assert.Equal(0, cursor);

            // 读一页的托管分配低于 LOH 阈值（4 MB）。
            var before = GC.GetAllocatedBytesForCurrentThread();
            var tail = log.ReadTail();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 4 * 1024 * 1024,
                $"page read allocated {allocated} bytes");
            Assert.True(tail.ByteLength > 0);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task OffsetOf_MatchesWholeFileReference_OnAnchoredAndUnalignedPages()
    {
        var lines = new List<string>();
        for (var i = 0; i < 2400; i++) lines.Add(Line($"o{i}", pad: i % 13 == 0 ? 3000 : 0));
        var fixture = Fixture(lines);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var raw = File.ReadAllBytes(fixture.File);
            var (starts, texts) = ReferenceLines(raw);
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var tail = log.ReadTail();
            AssertOffsetsMatchReference(tail, starts, texts, starts.Count);

            // 非锚点页：取消索引后读一个任意字节位置的页，起点落在行中，按残行规则跳过首行。
            var cursor = starts[1700];
            var unaligned = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(unaligned);
            unaligned!.Cancel();
            await unaligned.IndexReady;
            var page = unaligned.ReadBefore(cursor);
            Assert.Equal(cursor, page.PageEnd);
            AssertOffsetsMatchReference(page, starts, texts, 1700);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    /// <summary>页内每一行的绝对偏移与源文件整段切行的结果一致，正文可按偏移取回。</summary>
    private static void AssertOffsetsMatchReference(TranscriptSlice slice, List<int> starts,
        List<string> texts, int upperLine)
    {
        Assert.True(slice.Count > 0);
        var firstLine = starts.IndexOf((int)slice.StartOffset);
        Assert.True(firstLine >= 0, $"page start {slice.StartOffset} is not a line start");
        Assert.True(firstLine < upperLine);
        for (var i = 0; i < slice.Count; i++)
        {
            var line = firstLine + i;
            Assert.True(line < upperLine, "page must stay below the cursor");
            Assert.Equal(starts[line], slice.OffsetOf(i));
            var update = slice.ParseAt(i);
            Assert.NotNull(update);
            Assert.Equal(ReferenceText(texts[line]), update!.Text);
        }
    }

    /// <summary>参考正文：从整段切出的行 JSON 里取 <c>params.update.content.text</c>。</summary>
    private static string ReferenceText(string json) =>
        JsonNode.Parse(json)!["params"]!["update"]!["content"]!["text"]!.GetValue<string>();

    /// <summary>整段源文件按 '\n' 切行：行首偏移与正文（与读取器同口径，尾部残行保留）。</summary>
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
                texts.Add(System.Text.Encoding.UTF8.GetString(raw, cursor, stop - cursor));
            }
            if (nl < 0) break;
            cursor = nl + 1;
        }
        return (starts, texts);
    }

    [Fact]
    public async Task Truncation_RebuildsIndexAndSurvivesReopen()
    {
        var fixture = Fixture(Enumerable.Range(0, 300).Select(i => Line($"t{i}", pad: 200)).ToList());
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            await log.EnsureIndexedAsync();
            Assert.Equal(300, log.IndexedLines);

            // 把源文件截到第 100 行：下一次补索引必须发现长度回退并从头重建。
            var raw = File.ReadAllBytes(fixture.File);
            var cut = 0;
            for (var newlines = 0; newlines < 100; cut++)
                if (raw[cut] == (byte)'\n') newlines++;
            File.WriteAllBytes(fixture.File, raw[..cut]);
            await log.EnsureIndexedAsync();
            Assert.Equal(100, log.IndexedLines);
            Assert.Equal(1 + 100 / GrokTranscriptLog.IndexStride, log.IndexAnchors.Count);
            Assert.Equal(100, log.ReadTail().Count);

            var reopened = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(reopened);
            await reopened!.IndexReady;
            Assert.Equal(100, reopened.IndexedLines);
            Assert.Equal(log.IndexAnchors, reopened.IndexAnchors.ToList());

            // 重新追加到 150 行：只补尾部，旧锚点原样保留。
            var anchorsBefore = reopened.IndexAnchors.ToList();
            File.AppendAllText(fixture.File,
                string.Concat(Enumerable.Range(300, 50).Select(i => Line($"t{i}", pad: 200) + "\n")),
                new UTF8Encoding(false));
            await reopened.EnsureIndexedAsync();
            Assert.Equal(150, reopened.IndexedLines);
            Assert.Equal(anchorsBefore, reopened.IndexAnchors.Take(anchorsBefore.Count).ToList());
            Assert.Equal(1 + 150 / GrokTranscriptLog.IndexStride, reopened.IndexAnchors.Count);

            // sidecar 被写坏（锚点不在行首）：加载时校验失败，从源文件重建出同样的索引。
            var sidecar = Path.Combine(Path.GetDirectoryName(fixture.File)!, "updates.idx");
            var sidecarLines = File.ReadAllLines(sidecar);
            sidecarLines[1] = sidecarLines[1].Split(',') is [_, _, var seq] ? $"64,5,{seq}" : sidecarLines[1];
            File.WriteAllLines(sidecar, sidecarLines);
            var recovered = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(recovered);
            await recovered!.IndexReady;
            await recovered.EnsureIndexedAsync();
            Assert.Equal(150, recovered.IndexedLines);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Cancellation_StopsScan_AndReopenRecoversFromSidecar()
    {
        // 12000 × ~1 KB 正文：扫描要跨多块，取消能落在中间。
        var lines = new List<string>();
        for (var i = 0; i < 12000; i++) lines.Add(Line($"c{i:D5}", pad: 500));
        var fixture = Fixture(lines);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            log!.Cancel();
            await log.IndexReady;

            // 取消是正常路径：重新打开从 sidecar 断点继续，最终得到完整索引。
            var reopened = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(reopened);
            await reopened!.IndexReady;
            await reopened.EnsureIndexedAsync();
            Assert.Equal(12000, reopened.IndexedLines);
            Assert.Equal(1 + 12000 / GrokTranscriptLog.IndexStride, reopened.IndexAnchors.Count);
            var raw = File.ReadAllBytes(fixture.File);
            var (starts, _) = ReferenceLines(raw);
            foreach (var (line, offset) in reopened.IndexAnchors)
                Assert.Equal(starts[line], offset);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task LargeLine_ParsesAcrossRentBlocks()
    {
        // 单行 >256 KB：必须按 256 KB 租块分次读，不能用一块行长大缓冲。
        var body = new string('L', 300_000);
        var fixture = Fixture([Line("before"), Line(body), Line("after")]);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var slice = log.ReadTail();
            var parsed = new List<string>();
            for (var i = 0; i < slice.Count; i++)
                if (slice.ParseAt(i) is { } update) parsed.Add(update.Text ?? "");
            Assert.Equal(3, parsed.Count);
            Assert.Equal(body, parsed[1]);
            Assert.True(log.PeakRentBytes <= GrokTranscriptLog.ChunkBytes,
                $"rent {log.PeakRentBytes} > {GrokTranscriptLog.ChunkBytes}");
            Assert.True(slice.ByteLength > 300_000);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task GiantLine_DoesNotSwallowEarlierHistory()
    {
        // 前后都有普通行、中间一条 2.5 MB 合法事件：窗口落在该行内部时向文件头回退找行首，
        // 不能返回空页把游标清 0；连续翻页必须拿回全部 5 行且巨行只出现一次。
        var giant = new string('G', 2_500_000);
        var fixture = Fixture([Line("g0"), Line("g1"), Line(giant), Line("g3"), Line("g4")]);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var cursor = log.Length;
            var texts = new List<string>();
            var pages = 0;
            long totalRead = 0;
            var giantPage = false;
            while (cursor > 0 && pages < 10)
            {
                var page = log.ReadBefore(cursor);
                Assert.True(page.Count > 0, $"page {pages} empty at cursor={cursor}");
                Assert.False(page.Failed);
                // 记账：实际读取 = 页窗口 + 回退探测 / 重复扫描；块数与读取量吻合。
                Assert.True(page.ByteLength >= page.WindowBytes);
                Assert.Equal(page.ExtraBytes, page.ByteLength - page.WindowBytes);
                Assert.Equal((int)((page.ByteLength + GrokTranscriptLog.ChunkBytes - 1) / GrokTranscriptLog.ChunkBytes),
                    page.ChunkCount);
                if (page.ExtraBytes > 0)
                {
                    // 巨行页：窗口按行边界扩到整条行，真实读取必然超过 2 MB。
                    Assert.False(giantPage, "只有一页会因巨行回退扩读");
                    giantPage = true;
                    Assert.True(page.WindowBytes > GrokTranscriptLog.WindowBytes,
                        $"giant page window {page.WindowBytes} should cover the whole line");
                }
                totalRead += page.ByteLength;
                for (var i = 0; i < page.Count; i++)
                    if (page.ParseAt(i) is { } update) texts.Add(update.Text ?? "");
                Assert.True(page.StartOffset < cursor, "cursor must move backwards");
                cursor = page.StartOffset;
                pages++;
            }
            Assert.Equal(0, cursor);
            Assert.True(giantPage, "2.5 MB 行必须触发回退扩读");
            Assert.True(totalRead >= new FileInfo(fixture.File).Length,
                $"read {totalRead} < file {new FileInfo(fixture.File).Length}");
            Assert.Equal(5, texts.Count);
            Assert.Equal(1, texts.Count(text => text == giant));
            Assert.Contains("g0", texts);
            Assert.Contains("g4", texts);
            Assert.True(log.PeakRentBytes <= GrokTranscriptLog.ChunkBytes);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task BackoffExhaustion_DoesNotReportFakeFileHead()
    {
        // 3 MB 单行：窗口 [len-2 MB, len) 全程落在行内部。注入 0 步回退模拟防御上限耗尽，
        // 必须带回非零 StartOffset 且 Failed=true；调用方据此保持游标，不能误判为文件头 0。
        var giant = new string('H', 3_000_000);
        var fixture = Fixture([Line("h0"), Line(giant)]);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var failed = log.ReadSliceWithBackoff(log.Length, backoffLimit: 0);
            Assert.True(failed.Failed);
            Assert.Equal(0, failed.Count);
            Assert.True(failed.StartOffset > 0, $"fake file head: StartOffset={failed.StartOffset}");
            Assert.Equal(Math.Max(0, log.Length - GrokTranscriptLog.WindowBytes), failed.StartOffset);
            Assert.Equal(failed.WindowBytes, failed.ByteLength);
            Assert.Equal(0L, failed.ExtraBytes);
            Assert.Equal(GrokTranscriptLog.WindowBytes / GrokTranscriptLog.ChunkBytes, failed.ChunkCount);
            Assert.True(log.PeakRentBytes <= GrokTranscriptLog.ChunkBytes);

            // 正常路径（上限按文件大小推导）从同一位置继续：回退到行首并最终到真实文件头。
            var cursor = log.Length;
            var texts = new List<string>();
            while (cursor > 0)
            {
                var page = log.ReadBefore(cursor);
                Assert.False(page.Failed);
                Assert.True(page.Count > 0);
                for (var i = 0; i < page.Count; i++)
                    if (page.ParseAt(i) is { } update) texts.Add(update.Text ?? "");
                cursor = page.StartOffset;
            }
            Assert.Equal(0, cursor);
            Assert.Equal(2, texts.Count);
            Assert.Equal(1, texts.Count(text => text == giant));
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Append_OnlyAddsTailAnchors()
    {
        var fixture = Fixture(Enumerable.Range(0, 200).Select(i => Line($"a{i}")).ToList());
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            await log.EnsureIndexedAsync();
            var anchorsBefore = log.IndexAnchors.ToList();
            var linesBefore = log.IndexedLines;
            Assert.Equal(200, linesBefore);

            File.AppendAllText(fixture.File,
                string.Concat(Enumerable.Range(0, 140).Select(i => Line($"b{i}") + "\n")),
                new UTF8Encoding(false));
            await log.EnsureIndexedAsync();

            Assert.Equal(linesBefore + 140, log.IndexedLines);
            Assert.Equal(anchorsBefore.Count + 140 / GrokTranscriptLog.IndexStride, log.IndexAnchors.Count);
            // 旧锚点原样保留：索引只追加尾部，没有重建整表。
            Assert.Equal(anchorsBefore, log.IndexAnchors.Take(anchorsBefore.Count).ToList());

            Assert.True(log.IndexPersisted);
            var sidecar = Path.Combine(Path.GetDirectoryName(fixture.File)!, "updates.idx");
            Assert.True(File.Exists(sidecar));

            // 新开一份从 sidecar 直接恢复，不需要重新扫描就有一致的锚点。
            var reopened = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(reopened);
            await reopened!.IndexReady;
            Assert.Equal(log.IndexedLines, reopened.IndexedLines);
            Assert.Equal(log.IndexAnchors.Count, reopened.IndexAnchors.Count);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task PartialTailLine_IsKeptUntilCompleted()
    {
        var fixture = Fixture([Line("first")]);
        // 追加一行但去掉换行：尾部半行。
        File.AppendAllText(fixture.File, Line("partial"), new UTF8Encoding(false));
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            await log.EnsureIndexedAsync();
            Assert.Equal(1, log.IndexedLines);   // 第二个换行还没出现
            Assert.Equal(2, log.ReadTail().Count); // 尾行照样可以读（SplitLines 残行行为）

            // 补上换行与下一行：半行成为完整行，索引补上尾部。
            File.AppendAllText(fixture.File, "\n" + Line("third") + "\n", new UTF8Encoding(false));
            await log.EnsureIndexedAsync();
            Assert.Equal(3, log.IndexedLines);
            Assert.Equal(3, log.ReadTail().Count);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task UnwritableSidecar_FallsBackToMemoryIndex()
    {
        var fixture = Fixture(Enumerable.Range(0, 200).Select(i => Line($"c{i}")).ToList());
        // 用目录占住 updates.idx：FileStream 打不开 → 索引只能留在内存里，不抛错。
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture.File)!, "updates.idx"));
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            await log.EnsureIndexedAsync();
            Assert.False(log.IndexPersisted);
            Assert.Equal(200, log.IndexedLines);
            Assert.Equal(1 + 200 / GrokTranscriptLog.IndexStride, log.IndexAnchors.Count);
            Assert.True(log.ReadTail().Count > 0);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public void FastPath_MatchesDom_ForContentObjectAndMetas()
    {
        var json = ChunkLine("agent_message_chunk", "hello-fast", "content-object",
            totalTokens: 43_210, paramsHide: true, updateHide: true);
        var bytes = Encoding.UTF8.GetBytes(json);

        var fast = GrokTranscriptLog.TryParseTextChunkFast(bytes);
        var dom = GrokTranscriptLog.ParseRoot(JsonNode.Parse(bytes) as JsonObject);

        AssertSameUpdate(dom, fast);
        Assert.Equal(43_210L, fast!.Meta["totalTokens"]!.GetValue<long>());
        Assert.True(fast.Meta["hideFromScrollback"]!.GetValue<bool>());
        Assert.True(fast.Payload["_meta"]!["hideFromScrollback"]!.GetValue<bool>());
    }

    [Fact]
    public void FastPath_MatchesDom_ForContentTextAndUpdateText()
    {
        foreach (var (source, json) in new[]
                 {
                     ("content-text", ChunkLine("agent_thought_chunk", "content-body", "content-text")),
                     ("update-text", ChunkLine("user_message_chunk", "update-body", "update-text")),
                 })
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            var fast = GrokTranscriptLog.TryParseTextChunkFast(bytes);
            var dom = GrokTranscriptLog.ParseRoot(JsonNode.Parse(bytes) as JsonObject);
            AssertSameUpdate(dom, fast);
            Assert.Equal(source == "content-text" ? "content-body" : "update-body", fast!.Text);
        }
    }

    [Fact]
    public void FastPath_RejectsUnknownKeysAndNonTextKinds()
    {
        foreach (var json in new[]
                 {
                     ChunkLine("agent_message_chunk", "x", "content-object", unknown: "params"),
                     ChunkLine("agent_message_chunk", "x", "content-object", unknown: "update"),
                     ChunkLine("agent_message_chunk", "x", "content-object", unknown: "paramsMeta"),
                     ChunkLine("agent_message_chunk", "x", "content-object", unknown: "updateMeta"),
                     ChunkLine("agent_message_chunk", "x", "content-extra"),
                     ChunkLine("tool_call", "x", "content-object"),
                 })
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            Assert.Null(GrokTranscriptLog.TryParseTextChunkFast(bytes));
        }
    }

    [Fact]
    public async Task FastPath_LargeLineAcrossChunkBoundary_MatchesDom()
    {
        var text = new string('F', 400_000);
        var json = ChunkLine("agent_message_chunk", text, "content-object",
            totalTokens: 1, updateHide: true);
        var bytes = Encoding.UTF8.GetBytes(json);
        Assert.True(bytes.Length > GrokTranscriptLog.ChunkBytes);

        var fast = GrokTranscriptLog.TryParseTextChunkFast(Segmented(bytes, GrokTranscriptLog.ChunkBytes));
        var dom = GrokTranscriptLog.ParseRoot(JsonNode.Parse(bytes) as JsonObject);
        AssertSameUpdate(dom, fast);
        Assert.Equal(text, fast!.Text);

        // 通过文件读取走 ParseLine 的大行分支：仍是 256 KB 租块 + ReadOnlySequence。
        var fixture = Fixture([ChunkLine("agent_message_chunk", text, "content-object", totalTokens: 2)]);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            var parsed = log.ReadTail().ParseAt(0);
            Assert.NotNull(parsed);
            Assert.Equal(text, parsed!.Text);
            Assert.True(log.PeakRentBytes <= GrokTranscriptLog.ChunkBytes);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task ParseLine_FallsBackToDom_OnFastPathMisses()
    {
        var noMeta = new JsonObject
        {
            ["timestamp"] = 1,
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "s",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "no-meta" },
                },
            },
        }.ToJsonString();
        var contentArray = new JsonObject
        {
            ["timestamp"] = 1,
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "s",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_thought_chunk",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text", ["text"] = "array-content",
                    }),
                },
                ["_meta"] = new JsonObject { ["totalTokens"] = 5 },
            },
        }.ToJsonString();
        var noText = new JsonObject
        {
            ["timestamp"] = 1,
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "s",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "user_message_chunk",
                    ["_meta"] = new JsonObject { ["modelId"] = "m" },
                },
                ["_meta"] = new JsonObject { ["totalTokens"] = 6 },
            },
        }.ToJsonString();
        var rootUnknown = JsonNode.Parse(ChunkLine("agent_message_chunk", "root-extra", "content-object"))!
            .AsObject();
        rootUnknown["futureRoot"] = 1;
        var updateMetaUnknown = JsonNode.Parse(ChunkLine("agent_message_chunk", "meta-extra",
            "content-object", updateHide: true))!.AsObject();
        updateMetaUnknown["params"]!["update"]!["_meta"]!["futureMeta"] = 1;

        var lines = new[]
        {
            noMeta, contentArray, noText, rootUnknown.ToJsonString(), updateMetaUnknown.ToJsonString(),
        };
        foreach (var line in lines)
            Assert.Null(GrokTranscriptLog.TryParseTextChunkFast(Encoding.UTF8.GetBytes(line)));

        var fixture = Fixture(lines);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            var slice = log.ReadTail();
            Assert.Equal(lines.Length, slice.Count);
            for (var i = 0; i < lines.Length; i++)
            {
                var dom = GrokTranscriptLog.ParseRoot(JsonNode.Parse(lines[i]) as JsonObject);
                AssertSameUpdate(dom, slice.ParseAt(i));
            }
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    private static void AssertSameUpdate(GrokUpdate? dom, GrokUpdate? fast)
    {
        Assert.NotNull(dom);
        Assert.NotNull(fast);
        Assert.Equal(dom!.Kind, fast!.Kind);
        Assert.Equal(dom.RawKind, fast.RawKind);
        Assert.Equal(dom.SessionId, fast.SessionId);
        Assert.Equal(dom.Text, fast.Text);
        Assert.True(JsonNode.DeepEquals(dom.Meta, fast.Meta),
            $"Meta differs: dom={dom.Meta.ToJsonString()} fast={fast.Meta.ToJsonString()}");
        Assert.True(JsonNode.DeepEquals(dom.Payload, fast.Payload),
            $"Payload differs: dom={dom.Payload.ToJsonString()} fast={fast.Payload.ToJsonString()}");
    }

    /// <summary>合成文本分片：params / update / 两处 _meta 都带已知键，便于差分。</summary>
    private static string ChunkLine(string kind, string text, string source,
        long totalTokens = 7, bool paramsHide = false, bool updateHide = false, string? unknown = null)
    {
        var update = new JsonObject { ["sessionUpdate"] = kind };
        switch (source)
        {
            case "content-object":
                update["content"] = new JsonObject { ["type"] = "text", ["text"] = text };
                break;
            case "content-text":
                update["content"] = new JsonObject { ["text"] = text };
                break;
            case "update-text":
                update["text"] = text;
                break;
            case "content-extra":
                update["content"] = new JsonObject
                {
                    ["type"] = "text", ["text"] = text, ["resource"] = "file://x",
                };
                break;
        }
        if (updateHide || unknown == "updateMeta")
        {
            update["_meta"] = new JsonObject
            {
                ["hideFromScrollback"] = true,
                ["modelId"] = "m",
                ["promptIndex"] = 3,
            };
            if (unknown == "updateMeta") update["_meta"]!["futureMeta"] = 1;
        }
        if (unknown == "update") update["futureField"] = 1;
        var paramsMeta = new JsonObject
        {
            ["totalTokens"] = totalTokens,
            ["eventId"] = "e",
            ["hideFromScrollback"] = paramsHide,
        };
        if (unknown == "paramsMeta") paramsMeta["futureMeta"] = 1;
        var parameters = new JsonObject
        {
            ["sessionId"] = "s",
            ["update"] = update,
            ["_meta"] = paramsMeta,
        };
        if (unknown == "params") parameters["futureParam"] = 1;
        return new JsonObject
        {
            ["timestamp"] = 1,
            ["timestamp_us"] = 1_000_000,
            ["method"] = "session/update",
            ["params"] = parameters,
        }.ToJsonString();
    }

    /// <summary>把完整行切成 ≤ <paramref name="chunk"/> 的多个段，模拟大行的 ReadOnlySequence。</summary>
    private static ReadOnlySequence<byte> Segmented(byte[] bytes, int chunk)
    {
        BufferSegment? first = null;
        BufferSegment? last = null;
        for (var offset = 0; offset < bytes.Length; offset += chunk)
        {
            var memory = bytes.AsMemory(offset, Math.Min(chunk, bytes.Length - offset));
            if (first is null) first = last = new BufferSegment(memory);
            else last = last!.Append(memory);
        }
        return new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
    }

    private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
    {
        public BufferSegment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public BufferSegment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new BufferSegment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    [Fact]
    public async Task Sidecar_Header_IsV2_WithCrc_And_TamperedCrc_Rebuilds()
    {
        var fixture = Fixture(Enumerable.Range(0, 150).Select(i => Line($"c{i}")).ToList());
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            await log.EnsureIndexedAsync();

            var dir = Path.GetDirectoryName(fixture.File)!;
            var sidecar = Path.Combine(dir, "updates.idx");
            var lines = File.ReadAllLines(sidecar);
            Assert.StartsWith("coax-idx 2 ", lines[0]);
            Assert.Contains("crc=", lines[0]);

            // 头部校验值改错（锚点主体仍合法）：加载时 CRC 不匹配 → 从源重建，锚点一致。
            var badHeader = System.Text.RegularExpressions.Regex.Replace(lines[0], "crc=[0-9a-f]{8}", "crc=00000000");
            Assert.NotEqual(lines[0], badHeader);
            File.WriteAllLines(sidecar, new[] { badHeader }.Concat(lines.Skip(1)).ToArray());

            var reopened = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(reopened);
            await reopened!.IndexReady;
            await reopened.EnsureIndexedAsync();
            Assert.Equal(150, reopened.IndexedLines);
            Assert.Equal(log.IndexAnchors, reopened.IndexAnchors.ToList());
            Assert.StartsWith("coax-idx 2 ", File.ReadAllLines(sidecar)[0]);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Sidecar_V1_Header_Loads_And_Upgrades_ToV2()
    {
        var fixture = Fixture(Enumerable.Range(0, 150).Select(i => Line($"c{i}")).ToList());
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            await log.EnsureIndexedAsync();

            var dir = Path.GetDirectoryName(fixture.File)!;
            var sidecar = Path.Combine(dir, "updates.idx");
            var lines = File.ReadAllLines(sidecar);
            var header = lines[0];
            var crcIndex = header.IndexOf(" crc=", StringComparison.Ordinal);
            Assert.True(crcIndex > "coax-idx 2 ".Length);
            var v1Header = "coax-idx 1 " + header["coax-idx 2 ".Length..crcIndex];
            File.WriteAllLines(sidecar, new[] { v1Header }.Concat(lines.Skip(1)).ToArray());

            var reopened = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(reopened);
            await reopened!.IndexReady;
            await reopened.EnsureIndexedAsync();
            Assert.Equal(150, reopened.IndexedLines);
            Assert.Equal(log.IndexAnchors, reopened.IndexAnchors.ToList());

            // 读取 v1 后整份原子升级为 v2 头（带 crc）。
            var upgraded = File.ReadAllLines(sidecar);
            Assert.StartsWith("coax-idx 2 ", upgraded[0]);
            Assert.Contains("crc=", upgraded[0]);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Sidecar_Truncated_File_Rebuilds_And_Stays_Consistent()
    {
        var fixture = Fixture(Enumerable.Range(0, 150).Select(i => Line($"c{i}")).ToList());
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            await log.EnsureIndexedAsync();

            var dir = Path.GetDirectoryName(fixture.File)!;
            var sidecar = Path.Combine(dir, "updates.idx");
            var raw = File.ReadAllBytes(sidecar);
            File.WriteAllBytes(sidecar, raw[..Math.Min(25, raw.Length)]);

            var recovered = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(recovered);
            await recovered!.IndexReady;
            await recovered.EnsureIndexedAsync();
            Assert.Equal(150, recovered.IndexedLines);
            Assert.Equal(log.IndexAnchors, recovered.IndexAnchors.ToList());
            Assert.StartsWith("coax-idx 2 ", File.ReadAllLines(sidecar)[0]);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    private static (string Home, string SessionId, string File) Fixture(IReadOnlyList<string> lines)
    {
        var home = Path.Combine(Path.GetTempPath(), "coax-transcript-" + Guid.NewGuid().ToString("N"));
        var sessionId = Guid.NewGuid().ToString();
        var dir = Path.Combine(home, ".grok", "sessions", GrokSessionDisk.GrokEncodeDirName(Cwd), sessionId);
        Directory.CreateDirectory(dir);
        // 会话发现按 summary.json + updates.jsonl 判定；缺 summary 时 FindSessionDirectory 不返回该目录。
        File.WriteAllText(Path.Combine(dir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sessionId, ["cwd"] = Cwd },
            ["session_summary"] = "transcript-test",
            ["updated_at"] = "2026-12-12T00:00:00Z",
            ["num_chat_messages"] = 1,
        }.ToJsonString());
        var file = Path.Combine(dir, "updates.jsonl");
        File.WriteAllText(file, string.Concat(lines.Select(line => line + "\n")), new UTF8Encoding(false));
        return (home, sessionId, file);
    }

    private static string Line(string text, int pad = 0) =>
        new JsonObject
        {
            ["timestamp"] = 1,
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "s",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = pad > 0 ? text + new string('x', pad) : text,
                    },
                },
            },
        }.ToJsonString();

    private static HashSet<long> LineStarts(byte[] raw)
    {
        var starts = new HashSet<long> { 0 };
        for (var i = 0; i < raw.Length; i++)
            if (raw[i] == (byte)'\n') starts.Add(i + 1);
        return starts;
    }

    private static void Cleanup(string home)
    {
        try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 测试清理 */ }
    }
}
