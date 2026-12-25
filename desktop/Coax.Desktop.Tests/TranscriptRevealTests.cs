using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// P1 复审整改：预算裁行后的源游标与「显示更早」连续翻页完整性。
/// 覆盖：裁头行把游标推进到最早保留行；行偏移 / 正文按源文件逐行对齐，20 页无重复、无跳过。
/// </summary>
[Collection("hibernation-serial")]
public sealed class TranscriptRevealTests
{
    private static readonly string Cwd = Path.Combine(Path.GetTempPath(), "coax-reveal-ws");

    [Fact]
    public async Task TrimAdvancesSourceCursorToEarliestKeptRow()
    {
        using var fixture = new Fixture(Enumerable.Range(0, 2000).Select(i => Line($"r{i:D4}")).ToList());
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "reveal-trim", Session = null! };
            runtime.Transcript = log;
            runtime.TranscriptCursor = fixture.Offsets[0];
            runtime.TranscriptPageEnd = fixture.Offsets[^1];
            for (var i = 0; i < fixture.Offsets.Count; i++)
            {
                var row = new AssistantRow($"r{i:D4}") { SourceOffset = fixture.Offsets[i] };
                runtime.Rows.Add(row);
            }

            // 预算受保护前缀 = 最近 1600 行：头部 400 行被丢弃，游标推进到最早保留行 r0400。
            const int protectedRows = SessionRuntime.ProtectedRowCeiling;
            const int trimmed = 2000 - protectedRows;
            Assert.Equal(protectedRows, runtime.Rows.Count);
            Assert.Equal($"r{trimmed:D4}", ((AssistantRow)runtime.Rows[0]).Text);
            Assert.Equal(runtime.Rows[0].SourceOffset, runtime.TranscriptCursor);
            // 被裁掉的行计入「显示更早」：游标之前的源行数正好等于裁掉的行数。
            Assert.Equal(trimmed, log!.LinesBefore(runtime.TranscriptCursor));
            Assert.True(runtime.HasTranscriptEarlier);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public async Task TwentyPages_AreContiguousAndContentMatchesSource()
    {
        // 每行约 200 字节：20 MB 级文件按 2 MB 页读取，20 页 × 400 行全部落在源文件行上。
        const int lineCount = 9000;
        var texts = Enumerable.Range(0, lineCount).Select(i => $"l{i:D5}-{new string('x', 120)}").ToList();
        using var fixture = new Fixture(texts.Select(Line).ToList());
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "reveal-20", Session = null! };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;
            runtime.TranscriptCursor = log.Length;

            var seenLines = new HashSet<int>();
            var previousCursor = runtime.TranscriptCursor;
            var previousPageRows = 0;
            for (var page = 0; page < 20; page++)
            {
                var rowsBefore = runtime.Rows.Count;
                await stream.LoadEarlierCommand.ExecuteAsync(null);
                var added = runtime.Rows.Count - rowsBefore;
                Assert.Equal(SessionRuntime.HistoryRevealStep, added);
                Assert.True(runtime.TranscriptCursor < previousCursor,
                    $"page {page}: cursor must move backwards {previousCursor} -> {runtime.TranscriptCursor}");

                var pageRows = runtime.Rows.Take(added).ToList();
                var offsets = pageRows.Select(row => row.SourceOffset).ToList();
                Assert.Equal(runtime.TranscriptCursor, offsets[0]);
                for (var i = 0; i < offsets.Count; i++)
                {
                    var line = fixture.LineAt(offsets[i]);
                    Assert.InRange(line, 0, lineCount - 1);
                    Assert.True(seenLines.Add(line), $"page {page}: source line {line} duplicated");
                    if (i > 0) Assert.True(offsets[i] > offsets[i - 1], $"page {page}: offsets must increase");
                }
                // 新一页完全在上一页之前：行号区间不重叠。
                Assert.True(seenLines.Count == (page + 1) * SessionRuntime.HistoryRevealStep);
                var expectedText = texts[fixture.LineAt(offsets[0])];
                Assert.Equal(expectedText, ((AssistantRow)pageRows[0]).Text);
                previousCursor = runtime.TranscriptCursor;
                previousPageRows += added;
            }
            Assert.Equal(previousPageRows, seenLines.Count);
            // 横幅口径：游标落在真实行首，且它之前的源行数 = 尚未翻出的更早行数。
            var cursorLine = fixture.LineAt(runtime.TranscriptCursor);
            Assert.True(cursorLine >= 0, "cursor must be a real line start");
            Assert.Equal(cursorLine, log!.LinesBefore(runtime.TranscriptCursor));
            Assert.Equal(lineCount - previousPageRows, cursorLine);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public async Task GiantLine_RevealKeepsWalkingToRealHeader()
    {
        var giant = new string('G', 2_500_000);
        var texts = new[] { "a0", "a1", "a2", giant, "b0", "b1" };
        using var fixture = new Fixture(texts.Select(Line).ToList());
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "reveal-giant", Session = null! };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;
            runtime.TranscriptCursor = log.Length;

            var passes = 0;
            while (runtime.HasTranscriptEarlier && passes++ < 5)
                await stream.LoadEarlierCommand.ExecuteAsync(null);

            Assert.False(runtime.HasTranscriptEarlier);
            Assert.Equal(0, runtime.TranscriptCursor);
            Assert.Equal(texts.Length, runtime.Rows.Count);
            // 行模型按 StreamCap 截断正文，但巨行必须解析出来且只出现一次。
            Assert.Equal(1, runtime.Rows.Count(row => row is AssistantRow a && a.Text.StartsWith("GGGG")));
            Assert.Contains(runtime.Rows, row => row is AssistantRow a && a.Text == "a0");
            Assert.Contains(runtime.Rows, row => row is AssistantRow a && a.Text == "b1");
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public async Task FailedPageKeepsCursor_RetryRevealsEachRowOnce()
    {
        // 3 MB 单行的尾页窗口：注入 0 步回退模拟防御上限耗尽。
        // 失败页不得把扫描起点写回游标；恢复后从同一位点重试，正文各出现一次，最终到真实文件头 0。
        var giant = new string('K', 3_000_000);
        var texts = new[] { "k0", "k1", giant };
        using var fixture = new Fixture(texts.Select(Line).ToList());
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "reveal-failed", Session = null! };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;
            runtime.TranscriptCursor = log.Length;
            runtime.TranscriptPageEnd = fixture.Offsets[0];

            log.BackoffLimitOverride = 0;
            var cursorBefore = runtime.TranscriptCursor;
            var pageEndBefore = runtime.TranscriptPageEnd;
            await stream.LoadEarlierCommand.ExecuteAsync(null);
            Assert.Equal(cursorBefore, runtime.TranscriptCursor);
            Assert.Equal(pageEndBefore, runtime.TranscriptPageEnd);
            Assert.Empty(runtime.Rows);
            Assert.True(runtime.HasTranscriptEarlier);

            log.BackoffLimitOverride = null;
            var passes = 0;
            while (runtime.HasTranscriptEarlier && passes++ < 5)
                await stream.LoadEarlierCommand.ExecuteAsync(null);

            Assert.False(runtime.HasTranscriptEarlier);
            Assert.Equal(0, runtime.TranscriptCursor);
            Assert.Equal(texts.Length, runtime.Rows.Count);
            Assert.Equal(1, runtime.Rows.Count(row => row is AssistantRow a && a.Text.StartsWith("KKKK")));
            Assert.Contains(runtime.Rows, row => row is AssistantRow a && a.Text == "k0");
            Assert.Contains(runtime.Rows, row => row is AssistantRow a && a.Text == "k1");
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public async Task TailFailureWithAgentReplay_DoesNotReinsertTail()
    {
        // 完整链路：读尾失败 → 采信 agent 全量回放 → 「显示更早」不得再把尾部正文插一遍。
        // 分页边界必须归 0（正文由 agent 推送）；否则 ReadBefore(文件尾) 会重复插入。
        var giant = new string('M', 3_000_000);
        var texts = new[] { "m0", "m1", giant };
        using var fixture = new Fixture(texts.Select(Line).ToList());
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "reveal-tail-failed",
                Session = null!,
            };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;

            // 1) 读尾失败（注入 0 步回退）：控制器先保留尾页作为磁盘重试点。
            log.BackoffLimitOverride = 0;
            var tail = log.ReadTail();
            Assert.True(tail.Failed);
            runtime.TranscriptCursor = tail.PageEnd;
            runtime.TranscriptPageEnd = tail.PageEnd;

            // 2) 不采信 agent 正文时保留尾页重试点；采信时分页边界归 0。
            runtime.OnTranscriptTailReadFailed(agentReplaysBody: false);
            Assert.Equal(tail.PageEnd, runtime.TranscriptCursor);
            Assert.Equal(tail.PageEnd, runtime.TranscriptPageEnd);
            runtime.OnTranscriptTailReadFailed(agentReplaysBody: true);
            Assert.Equal(0, runtime.TranscriptCursor);
            Assert.Equal(0, runtime.TranscriptPageEnd);
            Assert.False(runtime.HasTranscriptEarlier);

            // 3) agent 全量回放（session/load 把整段历史推回来）。
            foreach (var text in texts)
                host.ApplyTranscriptUpdate(Update(text), runtime);
            Assert.Equal(texts.Length, runtime.Rows.Count);

            // 4) 「显示更早」不得从磁盘尾部重复插入。
            await stream.LoadEarlierCommand.ExecuteAsync(null);
            Assert.Equal(texts.Length, runtime.Rows.Count);
            Assert.Equal(0, runtime.TranscriptCursor);
            Assert.False(runtime.HasTranscriptEarlier);
            Assert.Equal(1, runtime.Rows.Count(row => row is AssistantRow a && a.Text.StartsWith("MMMM")));
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public async Task ReplayTranscriptAsync_DeletedFile_ReturnsReadFailed()
    {
        // 控制器入口回归：Open 后删除 updates.jsonl，ReadTail 首行的长度读取即抛错。
        // catch 不得再读 Length；两种 agent 回放策略都必须返回 ReadFailed、不抛异常、游标有界、重试不重复正文。
        foreach (var agentReplaysBody in new[] { true, false })
        {
            var texts = new[] { "q0", "q1" };
            using var fixture = new Fixture(texts.Select(Line).ToList());
            GrokSessionDisk.HomeOverride = fixture.Home;
            try
            {
                var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
                Assert.NotNull(log);
                await log!.IndexReady;

                var runtime = new SessionRuntime(new SynchronousUiDispatcher())
                {
                    LocalId = $"close2-{agentReplaysBody}",
                    Session = null!,
                };
                runtime.Transcript = log;
                runtime.TranscriptCursor = 0;
                runtime.TranscriptPageEnd = 0;
                var hostProxy = DispatchProxy.Create<ISessionControllerHost, ControllerHostProxy>();
                var controller = new SessionController(runtime, hostProxy);

                // Open 已持有句柄与索引；随后档案被删除，长度读取会抛 FileNotFoundException。
                File.Delete(fixture.UpdatesPath);

                var result = await controller.ReplayTranscriptAsync(agentReplaysBody: agentReplaysBody);
                Assert.Equal(TranscriptReplayStatus.ReadFailed, result.Status);
                Assert.Equal(0, result.Applied);
                // 长度不可得 → 尾页重试点与游标都是 0（不保留脏值）。
                Assert.Equal(0, runtime.TranscriptCursor);
                Assert.Equal(0, runtime.TranscriptPageEnd);
                Assert.Empty(runtime.Rows);

                // 同一策略重试：依旧 ReadFailed、不应用行、不抛。
                var retry = await controller.ReplayTranscriptAsync(agentReplaysBody: agentReplaysBody);
                Assert.Equal(TranscriptReplayStatus.ReadFailed, retry.Status);
                Assert.Equal(0, retry.Applied);
                Assert.Empty(runtime.Rows);

                // agent 全量回放 / 手工行之后，「显示更早」不得重复插入正文。
                var streamHost = new TranscriptTestHost { ActiveSession = runtime };
                var stream = new SessionStreamViewModel(streamHost);
                foreach (var text in texts) streamHost.ApplyTranscriptUpdate(Update(text), runtime);
                await stream.LoadEarlierCommand.ExecuteAsync(null);
                Assert.Equal(texts.Length, runtime.Rows.Count);
                Assert.Equal(0, runtime.TranscriptCursor);
            }
            finally
            {
                GrokSessionDisk.HomeOverride = null;
            }
        }
    }

    [Fact]
    public async Task Prefetch_Earlier_Page_Fault_After_Release_Is_Observed()
    {
        var texts = Enumerable.Range(0, 800).Select(i => Line($"p{i:D4}")).ToList();
        using var fixture = new Fixture(texts);
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "reveal-prefetch",
                Session = null!,
            };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;
            runtime.TranscriptCursor = fixture.Offsets[400];

            // 先读一次让数据句柄落地；Dispose 关闭该句柄后，预取读页会抛已释放异常。
            _ = log.ReadBefore(fixture.Offsets[400]);
            log.Dispose();
            var completed = await stream.PrefetchEarlierPageForTest(runtime).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(completed);
            Assert.Equal(fixture.Offsets[400], runtime.TranscriptCursor);
            Assert.Empty(runtime.Rows);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public async Task TenConsecutiveReveals_StayWithinRevealedBudget()
    {
        var texts = Enumerable.Range(0, 5000).Select(i => Line($"t{i:D4}-{new string('z', 24)}")).ToList();
        using var fixture = new Fixture(texts);
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "reveal-10", Session = null! };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;
            runtime.TranscriptCursor = log.Length;

            for (var page = 0; page < 10; page++)
            {
                await stream.LoadEarlierCommand.ExecuteAsync(null);
                Assert.True(runtime.Rows.Count <= SessionRuntime.MaxRows + SessionRuntime.MaxRevealedRows,
                    $"page {page}: rows={runtime.Rows.Count} exceeds cap");
                Assert.True(runtime.RevealedRows <= SessionRuntime.MaxRevealedRows,
                    $"page {page}: revealed={runtime.RevealedRows} exceeds cap");
            }
            Assert.Equal(10 * SessionRuntime.HistoryRevealStep, runtime.Rows.Count);
            Assert.Equal(10 * SessionRuntime.HistoryRevealStep, runtime.RevealedRows);
            Assert.Equal(SessionRuntime.MaxRows + runtime.RevealedRows, runtime.RowLimitForTest);
            Assert.True(runtime.RowLimitForTest <= SessionRuntime.MaxRows + SessionRuntime.MaxRevealedRows);
            Assert.True(runtime.HasTranscriptEarlier);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public async Task RevealBeyondCap_SlidesRevealedWindow_AndStaysBounded()
    {
        var texts = Enumerable.Range(0, 8400).Select(i => $"l{i:D5}-{new string('s', 40)}").ToList();
        using var fixture = new Fixture(texts.Select(Line).ToList());
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "reveal-cap", Session = null! };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;
            runtime.TranscriptCursor = log.Length;

            for (var page = 0; page < 20; page++)
            {
                await stream.LoadEarlierCommand.ExecuteAsync(null);
                Assert.Equal((page + 1) * SessionRuntime.HistoryRevealStep, runtime.Rows.Count);
                Assert.True(runtime.Rows.Count <= SessionRuntime.MaxRows + SessionRuntime.MaxRevealedRows);
            }
            Assert.Equal(SessionRuntime.MaxRevealedRows, runtime.RevealedRows);
            Assert.Equal(0, runtime.TrimmedRows);

            await stream.LoadEarlierCommand.ExecuteAsync(null);
            Assert.Equal(SessionRuntime.MaxRevealedRows, runtime.RevealedRows);
            Assert.Equal(SessionRuntime.MaxRevealedRows, runtime.Rows.Count);
            Assert.Equal(SessionRuntime.HistoryRevealStep, runtime.TrimmedRows);
            Assert.Equal(0, runtime.TranscriptCursor);
            Assert.False(runtime.HasTranscriptEarlier);
            Assert.Equal(texts[0], ((AssistantRow)runtime.Rows[0]).Text);
            Assert.Equal(texts[7999], ((AssistantRow)runtime.Rows[^1]).Text);
            Assert.Equal(0, stream.HiddenEarlierCount);
            Assert.Equal("Show earlier messages", stream.LoadEarlierText);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public void ReserveRevealed_ClampsAtHardCap()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "reveal-reserve", Session = null! };
        var page = Enumerable.Range(0, SessionRuntime.HistoryRevealStep)
            .Select(_ => (TranscriptRow)new AssistantRow("x")).ToList();

        for (var i = 0; i < 21; i++) runtime.ReserveRevealed(page);

        Assert.Equal(SessionRuntime.MaxRevealedRows, runtime.RevealedRows);
        Assert.Equal(SessionRuntime.MaxRevealedRows, runtime.RevealedChars);
        Assert.Equal(SessionRuntime.MaxRows + SessionRuntime.MaxRevealedRows, runtime.RowLimitForTest);
    }

    [Fact]
    public async Task RevealInsertFailure_RollsBackRowsBudgetAndCursor()
    {
        var texts = Enumerable.Range(0, 800).Select(i => Line($"f{i:D4}")).ToList();
        using var fixture = new Fixture(texts);
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "reveal-insert-fail",
                Session = null!,
            };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;
            runtime.TranscriptCursor = log.Length;
            runtime.TranscriptPageEnd = 12345;
            var existing = new AssistantRow("tail");
            runtime.Rows.Add(existing);
            stream.BeforeRevealInsertForTest = i =>
            {
                if (i == SessionRuntime.HistoryRevealStep - 100)
                    throw new InvalidOperationException("injected-insert-boom");
            };

            var ok = await stream.LoadEarlierForAsync(runtime);

            Assert.False(ok);
            Assert.Single(runtime.Rows);
            Assert.Same(existing, runtime.Rows[0]);
            Assert.Equal(0, runtime.RevealedRows);
            Assert.Equal(0, runtime.RevealedChars);
            Assert.Equal(log.Length, runtime.TranscriptCursor);
            Assert.Equal(12345, runtime.TranscriptPageEnd);
            Assert.Equal(1, stream.RevealInsertFailuresForTest);
            Assert.Contains("transcript.reveal.insert.fail", stream.LastRevealInsertFailTraceForTest ?? "");
            Assert.Contains("injected-insert-boom", stream.LastRevealInsertFailTraceForTest ?? "");
            Assert.Equal(0, stream.RevealTrimLostRowsForTest);

            // 游标已回退：去掉注入后重试从同一页重读并成功插入。
            stream.BeforeRevealInsertForTest = null;
            Assert.True(await stream.LoadEarlierForAsync(runtime));
            Assert.Equal(1 + SessionRuntime.HistoryRevealStep, runtime.Rows.Count);
            Assert.True(runtime.TranscriptCursor < log.Length);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    [Fact]
    public async Task RevealInsertFailure_AfterTrim_ReportsTrimmedLostRows()
    {
        var texts = Enumerable.Range(0, 800).Select(i => Line($"g{i:D4}")).ToList();
        using var fixture = new Fixture(texts);
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "reveal-trim-fail",
                Session = null!,
            };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = log;
            runtime.TranscriptCursor = log.Length;
            for (var i = 0; i < SessionRuntime.HistoryRevealStep; i++)
                runtime.Rows.Add(new AssistantRow($"old{i}"));
            var reserved = Enumerable.Range(0, SessionRuntime.MaxRevealedRows)
                .Select(_ => (TranscriptRow)new AssistantRow("x"))
                .ToList();
            runtime.ReserveRevealed(reserved);
            foreach (var row in reserved) row.Dispose();
            Assert.Equal(SessionRuntime.MaxRevealedRows, runtime.RevealedRows);
            stream.BeforeRevealInsertForTest = i =>
            {
                if (i == SessionRuntime.HistoryRevealStep - 100)
                    throw new InvalidOperationException("boom-after-trim");
            };

            var ok = await stream.LoadEarlierForAsync(runtime);

            Assert.False(ok);
            Assert.Empty(runtime.Rows);
            Assert.Equal(SessionRuntime.HistoryRevealStep, runtime.TrimmedRows);
            Assert.Equal(SessionRuntime.MaxRevealedRows - SessionRuntime.HistoryRevealStep, runtime.RevealedRows);
            Assert.Equal(SessionRuntime.HistoryRevealStep, stream.RevealTrimLostRowsForTest);
            Assert.Equal($"transcript.reveal.trim.lost rows={SessionRuntime.HistoryRevealStep}",
                stream.LastRevealTrimLostTraceForTest);
            Assert.Equal(log.Length, runtime.TranscriptCursor);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = null;
        }
    }

    private static GrokUpdate Update(string text) => new(
        GrokUpdateKind.AgentMessageChunk, "agent_message_chunk", null, text, null,
        Array.Empty<JsonObject>(), new JsonObject(), new JsonObject());

    /// <summary>临时 Grok 档案：写出 <paramref name="lines"/> 并记录每行的绝对字节偏移。</summary>
    private sealed class Fixture : IDisposable
    {
        public string Home { get; }
        public string SessionId { get; }
        public string UpdatesPath { get; }
        public long Length { get; }
        public IReadOnlyList<long> Offsets { get; }
        private readonly Dictionary<long, int> _lineByOffset;

        public Fixture(IReadOnlyList<string> lines)
        {
            Home = Path.Combine(Path.GetTempPath(), "coax-reveal-" + Guid.NewGuid().ToString("N"));
            SessionId = Guid.NewGuid().ToString();
            var dir = Path.Combine(Home, ".grok", "sessions", GrokSessionDisk.GrokEncodeDirName(Cwd), SessionId);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "summary.json"), new JsonObject
            {
                ["info"] = new JsonObject { ["id"] = SessionId, ["cwd"] = Cwd },
                ["session_summary"] = "reveal-test",
                ["updated_at"] = "2026-12-12T00:00:00Z",
                ["num_chat_messages"] = lines.Count,
            }.ToJsonString());
            UpdatesPath = Path.Combine(dir, "updates.jsonl");
            var sb = new StringBuilder();
            var offsets = new List<long>(lines.Count);
            _lineByOffset = new Dictionary<long, int>(lines.Count);
            for (var i = 0; i < lines.Count; i++)
            {
                offsets.Add(sb.Length);
                _lineByOffset[sb.Length] = i;
                sb.Append(lines[i]).Append('\n');
            }
            System.IO.File.WriteAllText(UpdatesPath, sb.ToString(), new UTF8Encoding(false));
            Offsets = offsets;
            Length = new FileInfo(UpdatesPath).Length;
        }

        public int LineAt(long offset) => _lineByOffset.TryGetValue(offset, out var line) ? line : -1;

        public void Dispose()
        {
            try { Directory.Delete(Home, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    private static string Line(string text) =>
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
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                },
            },
        }.ToJsonString();
}

/// <summary>
/// 控制器测试宿主：<c>DispatchProxy</c> 只实现 <c>ReplayTranscriptAsync</c> 触达的成员，
/// 其余接口调用返回默认值。避免为一次回归手写整套 <see cref="ISessionControllerHost"/>。
/// </summary>
public class ControllerHostProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case "ApplyUpdate":
                if (args is { Length: >= 2 } && args[0] is SessionRuntime runtime && args[1] is GrokUpdate update)
                    runtime.Rows.Add(new AssistantRow(update.Text ?? ""));
                return null;
            case "PostAgentLog":
                return null;
        }
        var returnType = targetMethod?.ReturnType;
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType == typeof(bool)) return false;
        if (returnType == typeof(int)) return 0;
        if (returnType == typeof(string)) return "";
        return null;
    }
}
