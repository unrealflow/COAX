using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 上下文压缩卡（todo 2026-12-12）的纯逻辑契约：tokens 格式化与 ChatACP <c>formatTokens</c>
/// 同规则、表头 meta 文案、checkpoint 定位 / 摘要摘取、折叠分组断行、快照往返、记忆日志去重。
/// </summary>
public sealed class CompactionCardTests
{
    private const string Lead =
        "This session is being continued from a previous conversation that ran out of context.";

    [Fact]
    public void Protocol_ParsesCompactionWireKinds()
    {
        static JsonObject Params(string line) => (JsonObject)JsonNode.Parse(line)!["params"]!;
        var checkpoint = GrokUpdate.Parse(Params(
            "{\"params\":{\"update\":{\"sessionUpdate\":\"compaction_checkpoint\"," +
            "\"checkpoint_id\":\"bfeb8776-20ec-4b08-9530-e4ce85746e7c\"," +
            "\"checkpoint_file\":\"compaction_checkpoints/bfeb8776-20ec-4b08-9530-e4ce85746e7c.json\"}}}"));
        Assert.Equal(GrokUpdateKind.CompactionCheckpoint, checkpoint.Kind);
        Assert.Equal("bfeb8776-20ec-4b08-9530-e4ce85746e7c", checkpoint.Compaction?.CheckpointId);

        var completed = GrokUpdate.Parse(Params(
            "{\"params\":{\"update\":{\"sessionUpdate\":\"auto_compact_completed\"," +
            "\"tokens_before\":234879,\"tokens_after\":27664,\"elapsed_ms\":41154,\"summary_preview\":null}}}"));
        Assert.Equal(GrokUpdateKind.AutoCompactCompleted, completed.Kind);
        Assert.Equal(234879, completed.Compaction?.TokensBefore);
        Assert.Equal(27664, completed.Compaction?.TokensAfter);
        Assert.Equal(41154, completed.Compaction?.ElapsedMs);
    }

    [Fact]
    public void TranscriptSlice_AcceptsXaiExtensionMethod()
    {
        const string line =
            "{\"method\":\"_x.ai/session/update\",\"params\":{\"update\":{" +
            "\"sessionUpdate\":\"auto_compact_completed\",\"tokens_before\":234879," +
            "\"tokens_after\":27664,\"elapsed_ms\":41154,\"summary_preview\":null}}}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(line);
        var slice = new TranscriptSlice(0, bytes, [(0, bytes.Length)]);
        var update = slice.ParseAt(0);
        Assert.NotNull(update);
        Assert.Equal(GrokUpdateKind.AutoCompactCompleted, update!.Kind);
    }

    [Theory]
    [InlineData(234879, "234.9k")]
    [InlineData(27664, "27.7k")]
    [InlineData(1000, "1k")]
    [InlineData(999, "999")]
    [InlineData(0, "0")]
    [InlineData(1_000_000, "1M")]
    [InlineData(1_500_000, "1.5M")]
    public void FormatTokens_MatchesChatAcp(long tokens, string expected) =>
        Assert.Equal(expected, CompactionRow.FormatTokens(tokens));

    [Fact]
    public void MetaText_SamplePayload()
    {
        var row = new CompactionRow(234879, 27664, 41154, pending: false, summary: "x");
        Assert.Equal("234.9k → 27.7k tokens · 41.2s", row.MetaText);
        Assert.False(row.IsOpen);
        Assert.Equal("compaction", row.Role);
        // 事件到达时先落 pending 卡，摘要由磁盘异步回填。
        Assert.True(new CompactionRow(234879, 27664, 41154).Pending);
    }

    [Fact]
    public void MetaText_HandlesMissingCounts()
    {
        Assert.Equal("→ 27.7k tokens", new CompactionRow(null, 27664, null).MetaText);
        Assert.Equal("context window reset", new CompactionRow(null, null, null).MetaText);
        Assert.Equal("1k → 1 tokens · 0.5s", new CompactionRow(1000, 1, 500).MetaText);
    }

    [Fact]
    public void ExtractSummary_PrefersLeadItemAndStripsIt()
    {
        var checkpoint = Checkpoint(
            ("compaction_meta", "<user_info>\nOS Version: windows\n</user_info>"),
            ("compaction_meta", Lead + "\n\nThe summary below covers the earlier portion of the conversation.\n\nSummary:\nkept body"),
            ("project_instructions", new string('x', 200)));
        var summary = CompactionCheckpoint.ExtractSummary(checkpoint);
        Assert.NotNull(summary);
        Assert.StartsWith("Summary:", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("This session is being continued", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractSummary_FallsBackToLongestNonUserInfo()
    {
        var checkpoint = Checkpoint(
            ("compaction_meta", "<user_info>prefix</user_info>"),
            ("compaction_meta", "short"),
            ("compaction_meta", "the longest kept text"));
        Assert.Equal("the longest kept text",
            CompactionCheckpoint.ExtractSummary(checkpoint));
    }

    [Fact]
    public async Task ReadLatest_UsesUpdatesMarker()
    {
        var sessionDir = NewSessionDir();
        try
        {
            WriteCheckpoint(sessionDir, "cp-9", "Summary:\nfrom marker");
            File.WriteAllText(Path.Combine(sessionDir, "updates.jsonl"),
                "{\"params\":{\"update\":{\"sessionUpdate\":\"compaction_checkpoint\"," +
                "\"checkpoint_id\":\"cp-9\",\"checkpoint_file\":\"compaction_checkpoints/cp-9.json\"}}}\n");
            var found = await CompactionCheckpoint.ReadLatestAsync(sessionDir, CancellationToken.None, attempts: 1);
            Assert.NotNull(found);
            Assert.Equal("cp-9", found!.CheckpointId);
            Assert.Equal("compaction_checkpoints/cp-9.json", found.CheckpointFile);
            Assert.Equal("Summary:\nfrom marker", found.Summary);
        }
        finally
        {
            DeleteQuietly(sessionDir);
        }
    }

    [Fact]
    public async Task ReadLatest_FallsBackToNewestCheckpointFile()
    {
        var sessionDir = NewSessionDir();
        try
        {
            File.WriteAllText(Path.Combine(sessionDir, "updates.jsonl"), "{\"params\":{}}\n");
            WriteCheckpoint(sessionDir, "old", "old body");
            WriteCheckpoint(sessionDir, "new", "new body");
            File.SetLastWriteTimeUtc(Path.Combine(sessionDir, "compaction_checkpoints", "old.json"),
                DateTime.UtcNow.AddMinutes(-10));
            File.SetLastWriteTimeUtc(Path.Combine(sessionDir, "compaction_checkpoints", "new.json"),
                DateTime.UtcNow);
            var found = await CompactionCheckpoint.ReadLatestAsync(sessionDir, CancellationToken.None, attempts: 1);
            Assert.NotNull(found);
            Assert.Equal("compaction_checkpoints/new.json", found!.CheckpointFile);
            Assert.Equal("new body", found.Summary);
        }
        finally
        {
            DeleteQuietly(sessionDir);
        }
    }

    // 两次不同压缩的回放：完成事件与最近的前置标记配对，旧卡读旧文件。
    [Fact]
    public async Task Pairing_TwoCompactions_EachReadsItsOwnCheckpoint()
    {
        var sessionDir = NewSessionDir();
        try
        {
            WriteCheckpoint(sessionDir, "cp-first", "first body");
            WriteCheckpoint(sessionDir, "cp-second", "second body");
            // 目录里第二条的 mtime 更新：若按「最新文件」读，旧卡会被串成 second body。
            File.SetLastWriteTimeUtc(Path.Combine(sessionDir, "compaction_checkpoints", "cp-first.json"),
                DateTime.UtcNow.AddMinutes(-10));
            File.SetLastWriteTimeUtc(Path.Combine(sessionDir, "compaction_checkpoints", "cp-second.json"),
                DateTime.UtcNow);

            var runtime = NewRuntime("pairing-test");
            var pairing = new CompactionPairing();
            var now = DateTime.UtcNow;

            pairing.Observe(runtime, Compaction("cp-first"));
            var firstDone = pairing.Complete(runtime, "234879|27664|41154", dedupe: true, now);
            Assert.False(firstDone.Skip);
            Assert.NotNull(firstDone.Marker);
            Assert.Equal("compaction_checkpoints/cp-first.json", firstDone.Marker!.CheckpointFile);

            // 标记消费时目录里已经有更新的 cp-second：仍要读 cp-first 自己的文件。
            var first = await CompactionCheckpoint.ReadAsync(sessionDir, firstDone.Marker,
                CancellationToken.None, attempts: 1);
            Assert.NotNull(first);
            Assert.Equal("first body", first!.Summary);
            Assert.Equal("cp-first", first.CheckpointId);

            pairing.Observe(runtime, Compaction("cp-second"));
            var secondDone = pairing.Complete(runtime, "15000|900|1000", dedupe: true, now.AddSeconds(1));
            Assert.False(secondDone.Skip);
            Assert.NotNull(secondDone.Marker);
            var second = await CompactionCheckpoint.ReadAsync(sessionDir, secondDone.Marker,
                CancellationToken.None, attempts: 1);
            Assert.NotNull(second);
            Assert.Equal("second body", second!.Summary);
            Assert.NotEqual(first.Summary, second.Summary);

            // 标记用尽：没有配对的完成事件退回最新文件（降级路径）。
            Assert.Null(pairing.Complete(runtime, "15000|900|1000", dedupe: false,
                now.AddSeconds(2)).Marker);
        }
        finally
        {
            DeleteQuietly(sessionDir);
        }
    }

    // 一次重试同时重发 checkpoint + completed：重复标记必须被清掉，不能顶掉下一次压缩。
    [Fact]
    public async Task Pairing_DuplicateRetry_SecondCardReadsSecondCheckpoint()
    {
        var sessionDir = NewSessionDir();
        try
        {
            WriteCheckpoint(sessionDir, "cp-first", "first body");
            WriteCheckpoint(sessionDir, "cp-second", "second body");
            var runtime = NewRuntime("dup-test");
            var pairing = new CompactionPairing();
            var now = DateTime.UtcNow;

            // 第 1 次压缩：标记 + 完成 → 第一张卡读 cp-first。
            pairing.Observe(runtime, Compaction("cp-first"));
            var firstDone = pairing.Complete(runtime, "234879|27664|41154", dedupe: true, now);
            Assert.False(firstDone.Skip);
            var first = await CompactionCheckpoint.ReadAsync(sessionDir, firstDone.Marker,
                CancellationToken.None, attempts: 1);
            Assert.NotNull(first);
            Assert.Equal("first body", first!.Summary);

            // 同一次压缩的重试（1 s 后）：重发标记 + 完成。命中 15 s 窗口 → 不插卡，重复标记被清。
            pairing.Observe(runtime, Compaction("cp-first"));
            var retry = pairing.Complete(runtime, "234879|27664|41154", dedupe: true, now.AddSeconds(1));
            Assert.True(retry.Skip);
            Assert.Null(retry.Marker);

            // 第 2 次压缩不能被残留标记顶掉：第二张卡必须读 cp-second 的摘要。
            pairing.Observe(runtime, Compaction("cp-second"));
            var secondDone = pairing.Complete(runtime, "15000|900|1000", dedupe: true, now.AddSeconds(2));
            Assert.False(secondDone.Skip);
            Assert.Equal("cp-second", secondDone.Marker!.CheckpointId);
            var second = await CompactionCheckpoint.ReadAsync(sessionDir, secondDone.Marker,
                CancellationToken.None, attempts: 1);
            Assert.NotNull(second);
            Assert.Equal("second body", second!.Summary);
            Assert.NotEqual(first.Summary, second.Summary);

            // 队列没有残留标记。
            Assert.Null(pairing.Complete(runtime, "15000|900|1000", dedupe: false,
                now.AddSeconds(3)).Marker);
        }
        finally
        {
            DeleteQuietly(sessionDir);
        }
    }

    // 去重与标记按会话隔离：另一会话的重复事件不抑制本会话，也不消费本会话的标记。
    [Fact]
    public void Pairing_SessionsAreIsolated()
    {
        var runtimeA = NewRuntime("sess-a");
        var runtimeB = NewRuntime("sess-b");
        var pairing = new CompactionPairing();
        var now = DateTime.UtcNow;

        // B 正常落一张卡，随后窗口内重发同签名：只有 B 进入去重。
        pairing.Observe(runtimeB, Compaction("cp-b1"));
        var bFirst = pairing.Complete(runtimeB, "100|50|10", dedupe: true, now);
        Assert.False(bFirst.Skip);
        Assert.Equal("cp-b1", bFirst.Marker!.CheckpointId);
        pairing.Observe(runtimeB, Compaction("cp-b2"));
        Assert.True(pairing.Complete(runtimeB, "100|50|10", dedupe: true, now.AddSeconds(1)).Skip);
        Assert.Null(pairing.Complete(runtimeB, "999|1|1", dedupe: false, now.AddSeconds(2)).Marker);

        // A 第一次收到同样的签名：全局共用去重会误判为重复，按会话隔离必须正常落卡。
        pairing.Observe(runtimeA, Compaction("cp-a1"));
        var aFirst = pairing.Complete(runtimeA, "100|50|10", dedupe: true, now.AddSeconds(3));
        Assert.False(aFirst.Skip);
        Assert.Equal("cp-a1", aFirst.Marker!.CheckpointId);

        // A 自己的重复事件只丢弃 A 的最新标记。
        pairing.Observe(runtimeA, Compaction("cp-a2"));
        Assert.True(pairing.Complete(runtimeA, "100|50|10", dedupe: true, now.AddSeconds(4)).Skip);
        Assert.Null(pairing.Complete(runtimeA, "999|1|1", dedupe: false, now.AddSeconds(5)).Marker);
    }

    [Fact]
    public async Task Marker_FileMissing_FallsBackToNewestCheckpoint()
    {
        var sessionDir = NewSessionDir();
        try
        {
            WriteCheckpoint(sessionDir, "cp-real", "fallback body");
            var marker = new CompactionMarker("cp-ghost", "compaction_checkpoints/cp-ghost.json");
            var found = await CompactionCheckpoint.ReadAsync(sessionDir, marker,
                CancellationToken.None, attempts: 1);
            Assert.NotNull(found);
            Assert.Equal("compaction_checkpoints/cp-real.json", found!.CheckpointFile);
            Assert.Equal("fallback body", found.Summary);
        }
        finally
        {
            DeleteQuietly(sessionDir);
        }
    }

    [Fact]
    public async Task ReadLatest_MissingEverything_ReturnsNull()
    {
        var sessionDir = NewSessionDir();
        try
        {
            Assert.Null(await CompactionCheckpoint.ReadLatestAsync(sessionDir, CancellationToken.None, attempts: 1));
        }
        finally
        {
            DeleteQuietly(sessionDir);
        }
    }

    [Fact]
    public void Snapshot_RoundTripsCompactionRow()
    {
        var row = new CompactionRow(234879, 27664, 41154, pending: false,
            summary: "Summary:\nbody", memoryPath: CompactionMemoryLog.RelativePath) { IsOpen = true };
        var restored = Assert.IsType<CompactionRow>(row.Snapshot()!.Restore());
        Assert.Equal(234879, restored.TokensBefore);
        Assert.Equal(27664, restored.TokensAfter);
        Assert.Equal(41154, restored.ElapsedMs);
        Assert.False(restored.Pending);
        Assert.Equal("Summary:\nbody", restored.Summary);
        Assert.Equal(CompactionMemoryLog.RelativePath, restored.MemoryPath);
        Assert.True(restored.IsOpen);
    }

    [Fact]
    public void CompactionRow_BreaksToolAndTruncationRuns()
    {
        var (_, stream, runtime) = BuildStream();
        for (var i = 0; i < 6; i++) runtime.Rows.Add(CollapsedTool("t" + i));
        runtime.Rows.Add(new CompactionRow(234879, 27664, 41154, pending: false, summary: "body"));
        for (var i = 0; i < 6; i++) runtime.Rows.Add(CollapsedTool("u" + i));

        // 卡片不并入任何工具组 / N more 组：两侧各自成组，卡片单独留在中间。
        Assert.Equal(3, stream.DisplayRows.Count);
        Assert.IsType<ToolBatchRow>(stream.DisplayRows[0]);
        Assert.IsType<CompactionRow>(stream.DisplayRows[1]);
        Assert.IsType<ToolBatchRow>(stream.DisplayRows[2]);
        foreach (var batch in stream.DisplayRows.OfType<ToolBatchRow>())
            Assert.DoesNotContain(batch.Items.Cast<TranscriptRow>(), item => item is CompactionRow);
    }

    [Fact]
    public void CompactionRow_IsNotAffectedByGlobalFolds()
    {
        var (_, stream, runtime) = BuildStream();
        var card = new CompactionRow(234879, 27664, 41154, pending: false, summary: "body");
        runtime.Rows.Add(new ThoughtRow("推理", timed: false));
        runtime.Rows.Add(card);
        runtime.Rows.Add(CollapsedTool("t1"));

        stream.SetAllFolds(expand: true);
        Assert.False(card.IsOpen);
        stream.SetAllFolds(expand: false);
        Assert.False(card.IsOpen);
        Assert.True(stream.DisplayRows.OfType<CompactionRow>().Any());
    }

    [Fact]
    public void ReplaySuppression_DropsCompactionEvents()
    {
        // 磁盘档案已回填卡片后，agent 的 session/load 会重推整段历史：压缩事件必须随正文一起丢，
        // 否则每次载入都会在列表末尾追加一遍重复的压缩卡（并污染后续压缩的 checkpoint 配对）。
        Assert.True(SessionRuntime.DropsDuringReplay(GrokUpdateKind.AutoCompactCompleted));
        Assert.True(SessionRuntime.DropsDuringReplay(GrokUpdateKind.CompactionCheckpoint));
        Assert.True(SessionRuntime.DropsDuringReplay(GrokUpdateKind.AgentMessageChunk));
        Assert.True(SessionRuntime.DropsDuringReplay(GrokUpdateKind.ToolCall));
        Assert.False(SessionRuntime.DropsDuringReplay(GrokUpdateKind.UsageUpdate));
        Assert.False(SessionRuntime.DropsDuringReplay(GrokUpdateKind.SessionInfoUpdate));
    }

    [Fact]
    public async Task MemoryLog_AppendsOncePerCheckpoint()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-compaction-" + Guid.NewGuid().ToString("N"));
        try
        {
            var info = new CompactionCheckpointInfo("cp-1", "compaction_checkpoints/cp-1.json",
                "Summary:\nbody", null);
            var first = await CompactionMemoryLog.AppendAsync(root, "session-1", info, info.Summary,
                "grok", 234879, 27664, 41154);
            var second = await CompactionMemoryLog.AppendAsync(root, "session-1", info, info.Summary,
                "grok", 234879, 27664, 41154);
            Assert.Equal(CompactionMemoryLog.RelativePath, first);
            Assert.Equal(first, second);

            var text = await File.ReadAllTextAsync(Path.Combine(root,
                CompactionMemoryLog.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            Assert.Equal(1, CountOccurrences(text, "<!-- chatacp-compaction: cp-1 -->"));
            Assert.Contains("234,879 → 27,664 (41.2s)", text, StringComparison.Ordinal);
            Assert.Contains("### Summary", text, StringComparison.Ordinal);
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    // ───────────────────────────── 夹具 ─────────────────────────────

    private sealed class FakeHost : ISessionStreamHost
    {
        public IUiDispatcher Ui { get; } = new SynchronousUiDispatcher();
        public SessionRuntime? ActiveSession { get; set; }
        public bool ShowThinking { get; set; } = true;
        public bool ReplayActive { get; set; }
        public void RequestNewTail() { }
        public void DropTrajectoryEntry(TranscriptRow row) { }
        public void AddLog(string text, string category) { }
        public void ApplyTranscriptUpdate(GrokUpdate update, SessionRuntime target) { }
        public void NotifyHistoryRevealed() { }
    }

    private static (FakeHost Host, SessionStreamViewModel Stream, SessionRuntime Runtime) BuildStream()
    {
        var host = new FakeHost();
        var stream = new SessionStreamViewModel(host);
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "compaction-test",
            Session = null!,
        };
        host.ActiveSession = runtime;
        runtime.Rows.CollectionChanged += (_, e) => stream.OnRowsChanged(runtime, e);
        return (host, stream, runtime);
    }

    private static ToolRow CollapsedTool(string id)
    {
        var row = new ToolRow(id, "read_file", "read", "读取 " + id);
        row.FoldMode = FoldMode.Collapsed;
        return row;
    }

    private static JsonObject Checkpoint(params (string Reason, string Text)[] items)
    {
        var history = new JsonArray();
        foreach (var (reason, text) in items)
        {
            var item = new JsonObject
            {
                ["type"] = "user",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            };
            if (reason.Length > 0) item["synthetic_reason"] = reason;
            history.Add(item);
        }
        return new JsonObject
        {
            ["checkpoint_id"] = "cp-x",
            ["compacted_history"] = history,
        };
    }

    private static string NewSessionDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-compaction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "compaction_checkpoints"));
        return dir;
    }

    private static SessionRuntime NewRuntime(string localId) =>
        new(new SynchronousUiDispatcher()) { LocalId = localId, Session = null! };

    private static GrokCompaction Compaction(string checkpointId) =>
        new(234879, 27664, 41154, checkpointId,
            "compaction_checkpoints/" + checkpointId + ".json", new JsonObject());

    private static void WriteCheckpoint(string sessionDir, string id, string summary)
    {
        var checkpoint = new JsonObject
        {
            ["checkpoint_id"] = id,
            ["compacted_history"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "user",
                    ["synthetic_reason"] = "compaction_meta",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = summary },
                },
            },
        };
        File.WriteAllText(Path.Combine(sessionDir, "compaction_checkpoints", id + ".json"),
            checkpoint.ToJsonString());
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }

    private static void DeleteQuietly(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* 临时目录清理失败不影响断言 */ }
    }
}
