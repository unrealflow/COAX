using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>SessionStreamViewModel 的分页窗口同步 / 工具折叠 / 未读 / 「显示更早」（plan §2.3 第 4 步）。</summary>
public sealed class SessionStreamViewModelTests
{
    private sealed class FakeHost : ISessionStreamHost
    {
        public FakeHost(IUiDispatcher? ui = null) => Ui = ui ?? new SynchronousUiDispatcher();

        public IUiDispatcher Ui { get; }
        public SessionRuntime? ActiveSession { get; set; }
        public bool ShowThinking { get; set; } = true;
        public bool ReplayActive { get; set; }
        public int TailRequests { get; private set; }
        public int HistoryReveals { get; private set; }
        public List<TranscriptRow> Dropped { get; } = [];
        public List<string> Logs { get; } = [];
        public List<GrokUpdate> Applied { get; } = [];

        public void RequestNewTail() => TailRequests++;
        public void DropTrajectoryEntry(TranscriptRow row) => Dropped.Add(row);
        public void AddLog(string text, string category) => Logs.Add(category + ":" + text);
        public void ApplyTranscriptUpdate(GrokUpdate update, SessionRuntime target) => Applied.Add(update);
        public void NotifyHistoryRevealed() => HistoryReveals++;
    }

    /// <summary>队列化 UI 调度器：Post 入队、由测试统一 Drain，模拟同一 UI 拍内多次追加的合并窗口。</summary>
    private sealed class QueuedUiDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _posted = new();

        public bool CheckAccessResult { get; set; } = true;

        public bool PostThrows { get; set; }

        public bool CheckAccess() => CheckAccessResult;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            if (PostThrows) throw new InvalidOperationException("dispatcher closed");
            _posted.Enqueue(action);
        }

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => action();

        public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            Task.FromResult(action());

        public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            action();

        public int Drain()
        {
            var count = 0;
            while (_posted.Count > 0)
            {
                _posted.Dequeue()();
                count++;
            }
            return count;
        }
    }

    private static (FakeHost Host, SessionStreamViewModel Stream, SessionRuntime Runtime) Build()
    {
        var host = new FakeHost();
        var stream = new SessionStreamViewModel(host);
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "test-1",
            Session = null!,
        };
        host.ActiveSession = runtime;
        runtime.Rows.CollectionChanged += (_, e) => stream.OnRowsChanged(runtime, e);
        runtime.ForgetUnreadPending = () => stream.ForgetUnreadPendingFor(runtime);
        runtime.ForgetUnreadPendingRow = stream.ForgetUnreadPendingRow;
        return (host, stream, runtime);
    }

    private static (FakeHost Host, SessionStreamViewModel Stream, SessionRuntime Runtime) BuildQueued(
        QueuedUiDispatcher ui)
    {
        var host = new FakeHost(ui);
        var stream = new SessionStreamViewModel(host);
        var runtime = new SessionRuntime(ui) { LocalId = "test-queued", Session = null! };
        host.ActiveSession = runtime;
        runtime.Rows.CollectionChanged += (_, e) => stream.OnRowsChanged(runtime, e);
        runtime.FlushPendingRowAppends = stream.FlushPendingAppends;
        runtime.DiscardPendingRowAppends = () => stream.DiscardPendingAppends(runtime);
        runtime.ForgetUnreadPending = () => stream.ForgetUnreadPendingFor(runtime);
        runtime.ForgetUnreadPendingRow = stream.ForgetUnreadPendingRow;
        return (host, stream, runtime);
    }

    [Fact]
    public void Rows_SyncIntoDisplayWindow()
    {
        var (host, stream, runtime) = Build();

        runtime.Rows.Add(new UserRow("你好"));
        runtime.Rows.Add(new AssistantRow("收到"));

        Assert.Equal(2, stream.DisplayRows.Count);
        Assert.Equal(0, stream.HiddenEarlierCount);
        Assert.False(stream.HasEarlier);
        Assert.False(stream.IsTranscriptEmpty);
        Assert.True(host.TailRequests >= 2);
    }

    [Fact]
    public void Consecutive_Tail_Appends_Coalesce_Into_Single_Flush()
    {
        var ui = new QueuedUiDispatcher();
        var host = new FakeHost(ui);
        var stream = new SessionStreamViewModel(host);
        var runtime = new SessionRuntime(ui) { LocalId = "batch-1", Session = null! };
        host.ActiveSession = runtime;
        runtime.Rows.CollectionChanged += (_, e) => stream.OnRowsChanged(runtime, e);

        var flushesBefore = stream.AppendFlushesForTest;
        var localBefore = stream.LocalNormalizationsForTest;
        for (var i = 0; i < 200; i++) runtime.Rows.Add(new SystemRow($"batch {i}"));

        // 同一 UI 拍内 Send 回调尚未执行：显示窗口与计数器都不应提前变化。
        Assert.Empty(stream.DisplayRows);
        Assert.Equal(0, stream.AppendFlushesForTest - flushesBefore);

        Assert.Equal(1, ui.Drain());
        Assert.Equal(1, stream.AppendFlushesForTest - flushesBefore);
        Assert.Equal(200, stream.LastAppendBatchSizeForTest);
        Assert.Equal(200, stream.DisplayRows.Count);
        Assert.Equal(1, stream.LocalNormalizationsForTest - localBefore);
        Assert.Equal(1, host.TailRequests);
    }

    [Fact]
    public void MidListInsert_KeepsModelOrderInDisplay()
    {
        var (_, stream, runtime) = Build();
        runtime.Rows.Add(new UserRow("q1"));
        runtime.Rows.Add(new AssistantRow("a1"));
        runtime.Rows.Add(new UserRow("q2"));
        runtime.Rows.Add(new AssistantRow("a2"));

        // Super agent 的压缩卡按摘要边界插在全量集合中间；窗口必须按集合顺序显示，不能追到末尾。
        runtime.Rows.Insert(2, new CompactionRow(100, 10, 500, pending: false, summary: "摘要"));

        Assert.Collection(stream.DisplayRows,
            row => Assert.IsType<UserRow>(row),
            row => Assert.IsType<AssistantRow>(row),
            row => Assert.IsType<CompactionRow>(row),
            row => Assert.IsType<UserRow>(row),
            row => Assert.IsType<AssistantRow>(row));
    }

    [Fact]
    public void AdjacentToolRows_FoldIntoOneBatch()
    {
        var (_, stream, runtime) = Build();

        runtime.Rows.Add(new UserRow("看下文件"));
        runtime.Rows.Add(new ToolRow("c1", "read_file", "read", "读取 a.cs"));
        runtime.Rows.Add(new ToolRow("c2", "read_file", "read", "读取 b.cs"));

        Assert.Equal(2, stream.DisplayRows.Count);
        Assert.IsType<ToolBatchRow>(stream.DisplayRows[1]);
        Assert.Equal(2, ((ToolBatchRow)stream.DisplayRows[1]).Items.Count);
    }

    [Fact]
    public void HiddenThinkingRows_DoNotReachDisplay()
    {
        var (host, stream, runtime) = Build();
        host.ShowThinking = false;

        runtime.Rows.Add(new UserRow("问题"));
        runtime.Rows.Add(new ThoughtRow("内部推理", timed: false));
        runtime.Rows.Add(new AssistantRow("回答"));

        Assert.Equal(2, stream.DisplayRows.Count);
        Assert.DoesNotContain(stream.DisplayRows, row => row is ThoughtRow);
    }

    [Fact]
    public void Unread_CountsOnlyWhileBrowsing_AndClearsAtBottom()
    {
        var (_, stream, runtime) = Build();

        stream.ReportAtBottom(false);
        runtime.Rows.Add(new AssistantRow("第一段"));
        runtime.Rows.Add(new AssistantRow("第二段"));

        Assert.Equal(2, stream.UnreadCount);
        Assert.True(stream.HasUnread);
        Assert.True(stream.ShowJumpBottom);
        Assert.Equal("2 new messages", stream.JumpBottomText);

        stream.ReportAtBottom(true);
        Assert.Equal(0, stream.UnreadCount);
        Assert.False(stream.ShowJumpBottom);
    }

    [Fact]
    public async Task LoadEarlier_RewindsWindowHeadAndPinsIt()
    {
        var (host, stream, runtime) = Build();
        for (var i = 0; i < 20; i++) runtime.Rows.Add(new UserRow("m" + i));

        runtime.RowWindowStart = 10;
        stream.RebuildDisplay(runtime);
        Assert.Equal(10, stream.DisplayRows.Count);

        await stream.LoadEarlierCommand.ExecuteAsync(null);

        Assert.Equal(20, stream.DisplayRows.Count);
        Assert.Equal(0, runtime.RowWindowStart);
        Assert.True(runtime.RowWindowPinned);
        Assert.True(host.HistoryReveals >= 1);
    }

    [Fact]
    public void RowsReset_ClearsDisplayWindow()
    {
        var (_, stream, runtime) = Build();
        runtime.Rows.Add(new UserRow("m0"));
        runtime.Rows.Add(new UserRow("m1"));
        runtime.RowWindowStart = 1;

        runtime.Rows.Clear();

        Assert.Empty(stream.DisplayRows);
        Assert.Equal(0, runtime.RowWindowStart);
        Assert.False(runtime.RowWindowPinned);
        Assert.True(stream.IsTranscriptEmpty || stream.DisplayRows.Count == 0);
    }

    [Fact]
    public void RestoreAndSave_RoundTripsScrollState()
    {
        var (_, stream, _) = Build();
        var state = new WorkspaceState
        {
            Cwd = @"C:\ws",
            WorkspaceId = "w1",
            Automation = null!, // 纯数据往返：本用例不触达工作区服务
            Vpn = null!,
            UnreadCount = 3,
            AtBottom = false,
        };

        stream.RestoreFrom(state);
        Assert.Equal(3, stream.UnreadCount);
        Assert.False(stream.AtBottom);
        Assert.True(stream.ShowJumpBottom);

        state.UnreadCount = 0;
        state.AtBottom = true;
        stream.SaveTo(state);
        Assert.Equal(3, state.UnreadCount);
        Assert.False(state.AtBottom);
    }

    [Fact]
    public void EstimatedRowHeight_FoldsTitleOnly_AndScalesWithText()
    {
        var folded = new ToolRow("c1", "read_file", "read", "读取 a.cs");
        Assert.Equal(27, folded.EstimatedRowHeight);

        var longText = new string('x', 600);
        var user = new UserRow(longText);
        // 600 字符 ≈ 10 视觉行：40 + 10×20 = 240。
        Assert.Equal(240, user.EstimatedRowHeight);

        var empty = new UserRow("");
        Assert.Equal(96, empty.EstimatedRowHeight);
    }

    /// <summary>Edit 类工具不参与动词组 run（<see cref="ToolClassContract.JoinsRun"/> 不含 Edit），
    /// 收起态下连续 12 条会收进一个截断组（隐藏前 2 条，留 10 条可见）。</summary>
    private static ToolRow TruncationMember(int seq, string output = "")
    {
        var row = new ToolRow("edit-" + seq, "edit", "edit", "编辑 a" + seq + ".cs") { Seq = seq };
        if (output.Length > 0)
        {
            row.SetFullOutput(output);
            row.BindOutputBody(output);
        }
        return row;
    }

    [Fact]
    public void RebuildDisplay_DetachesOldTruncationGroup_AndKeepsMembers()
    {
        var (_, stream, runtime) = Build();
        for (var i = 0; i < 12; i++) runtime.Rows.Add(TruncationMember(i + 1, i == 0 ? new string('x', 64) : ""));
        stream.RebuildDisplay(runtime);

        var oldGroup = Assert.Single(stream.DisplayRows.OfType<TruncationRow>());
        Assert.Equal(2, oldGroup.Items.Count);
        var oldMember = Assert.IsType<ToolRow>(oldGroup.Items[0]);
        var notified = 0;
        oldGroup.PropertyChanged += (_, _) => notified++;

        stream.RebuildDisplay(runtime);

        var newGroup = Assert.Single(stream.DisplayRows.OfType<TruncationRow>());
        Assert.NotSame(oldGroup, newGroup);
        Assert.Empty(oldGroup.Items);
        Assert.Empty(oldGroup.Lines);
        Assert.Equal(0, oldGroup.Count);
        // 旧组头不再订阅成员行：改成员状态不会回调旧组头。
        oldMember.Status = "running";
        Assert.Equal(0, notified);
        // 成员行仍归全量集合与新建的截断组；转移路径不 Dispose 成员（store 正文仍在）。
        Assert.Contains(oldMember, runtime.Rows);
        Assert.Contains(oldMember, newGroup.Items);
        Assert.True(oldMember.FullOutputStoreForTest.Length > 0);
        // 孤立的旧组头切展开态不抛（Items 已空，OnIsOpenChanged 走空集合守卫）。
        oldGroup.IsOpen = true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RebuildAndDetachCurrentGroup(SessionStreamViewModel stream, SessionRuntime runtime)
    {
        var previous = stream.DisplayRows.OfType<TruncationRow>().Single();
        stream.RebuildDisplay(runtime);
        return new WeakReference(previous);
    }

    [Fact]
    public void RepeatedRebuildDisplay_ReleasesOldTruncationGroups()
    {
        var (_, stream, runtime) = Build();
        for (var i = 0; i < 12; i++) runtime.Rows.Add(TruncationMember(i + 1));
        stream.RebuildDisplay(runtime);
        var refs = new List<WeakReference>(200);
        for (var i = 0; i < 200; i++) refs.Add(RebuildAndDetachCurrentGroup(stream, runtime));

        for (var pass = 0; pass < 5 && refs.Any(r => r.IsAlive); pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.Equal(0, refs.Count(r => r.IsAlive));
        Assert.Single(stream.DisplayRows.OfType<TruncationRow>());
    }

    [Fact]
    public void Reset_DisposesTruncationMembersPermanently()
    {
        var (_, stream, runtime) = Build();
        for (var i = 0; i < 12; i++)
            runtime.Rows.Add(TruncationMember(i + 1, i == 0 ? new string('x', 64) : ""));
        stream.RebuildDisplay(runtime);
        var group = Assert.Single(stream.DisplayRows.OfType<TruncationRow>());
        var member = Assert.IsType<ToolRow>(group.Items[0]);
        Assert.True(member.FullOutputStoreForTest.Length > 0);

        runtime.Rows.Clear();

        Assert.Empty(stream.DisplayRows);
        Assert.Empty(group.Items);
        Assert.Empty(group.Lines);
        // 永久丢弃路径逐项 Dispose 成员：后台 store.Dispose 把 Length 归零。
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (member.FullOutputStoreForTest.Length > 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
        Assert.Equal(0, member.FullOutputStoreForTest.Length);
    }

    [Fact]
    public void Streaming_Fifty_Consecutive_Tool_Calls_Keep_SameEntrySet_Comparisons_Linear()
    {
        var (_, stream, runtime) = Build();
        runtime.Rows.Add(new UserRow("读取多个文件"));
        SessionStreamViewModel.ResetNormalizeCountersForTest();
        var fullBefore = stream.FullNormalizationsForTest;
        var localBefore = stream.LocalNormalizationsForTest;
        long previousChecks = 0;
        for (var i = 0; i < 50; i++)
        {
            runtime.Rows.Add(new ToolRow($"c{i}", "read_file", "read", $"读取 {i}.cs"));
            var checks = SessionStreamViewModel.SameEntrySetChecksForTest - previousChecks;
            Assert.InRange(checks, 0, i + 2);
            previousChecks = SessionStreamViewModel.SameEntrySetChecksForTest;
        }

        var batch = Assert.Single(stream.DisplayRows.OfType<ToolBatchRow>());
        Assert.Equal(50, batch.Items.Count);
        Assert.True(stream.FullNormalizationsForTest - fullBefore <= 1,
            $"full normalizations grew by {stream.FullNormalizationsForTest - fullBefore}");
        Assert.Equal(50, stream.LocalNormalizationsForTest - localBefore);
        Assert.True(stream.LastNormalizeStartForTest > 0);

        // 等长集合路径（整窗归一保持同一批条目）：每轮恰好 m 次逐项核对，旧实现 O(m²)。
        SessionStreamViewModel.ResetNormalizeCountersForTest();
        for (var round = 0; round < 50; round++) stream.NormalizeDisplayRuns();
        Assert.Equal(50L * 50, SessionStreamViewModel.SameEntrySetChecksForTest);
        Assert.Equal(50, Assert.Single(stream.DisplayRows.OfType<ToolBatchRow>()).Items.Count);
    }

    [Fact]
    public void Streaming_Append_Keeps_Full_Window_Normalizations_Constant()
    {
        var (_, stream, runtime) = Build();
        runtime.Rows.Add(new UserRow("查一下"));
        runtime.Rows.Add(new AssistantRow("开始"));
        var fullBefore = stream.FullNormalizationsForTest;
        var localBefore = stream.LocalNormalizationsForTest;
        for (var i = 0; i < 50; i++)
            runtime.Rows.Add(new ToolRow($"t{i}", "read_file", "read", $"读取 {i}.cs"));

        Assert.True(stream.FullNormalizationsForTest - fullBefore <= 2,
            $"full normalizations grew by {stream.FullNormalizationsForTest - fullBefore}");
        Assert.Equal(50, stream.LocalNormalizationsForTest - localBefore);
        Assert.True(stream.LastNormalizeStartForTest > 0);
        Assert.Contains(stream.DisplayRows, row => row is ToolBatchRow batch && batch.Items.Count == 50);
    }

    [Fact]
    public void Local_Normalize_Matches_Full_Window_Normalize()
    {
        static string KindName(TranscriptRow row) => row switch
        {
            ToolBatchRow => "batch",
            ToolRow => "tool",
            ThoughtRow => "thought",
            UserRow => "user",
            AssistantRow => "assistant",
            _ => row.GetType().Name,
        };

        static List<(string Kind, int Seq, int[] Entries)> Snapshot(IEnumerable<TranscriptRow> rows) =>
            rows.Select(row => (KindName(row), row.Seq,
                row is ToolBatchRow batch ? batch.Entries.Select(e => e.Seq).ToArray() : [])).ToList();

        static List<TranscriptRow> Scenario()
        {
            var rows = new List<TranscriptRow>
            {
                new UserRow("开始"),
                new ThoughtRow("想一想", timed: false),
            };
            for (var i = 0; i < 6; i++)
                rows.Add(new ToolRow($"l{i}", "read_file", "read", $"读取 {i}.cs"));
            rows.Add(new ThoughtRow("再想一想", timed: false));
            rows.Add(new AssistantRow("中间说明"));
            rows.Add(new ToolRow("x0", "edit", "edit", "编辑 a.cs"));
            for (var i = 0; i < 12; i++)
                rows.Add(new ToolRow($"e{i}", "edit", "edit", $"编辑 b{i}.cs"));
            rows.Add(new UserRow("继续"));
            for (var i = 0; i < 5; i++)
                rows.Add(new ToolRow($"r{i}", "read_file", "read", $"读取 {i}.md"));
            return rows;
        }

        var (_, streamLocal, runtimeLocal) = Build();
        foreach (var row in Scenario()) runtimeLocal.Rows.Add(row);

        var hostFull = new FakeHost();
        var runtimeFull = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "test-full", Session = null! };
        var seq = 0;
        foreach (var row in Scenario())
        {
            row.Seq = ++seq;
            runtimeFull.Rows.Add(row);
        }
        hostFull.ActiveSession = runtimeFull;
        var streamFull = new SessionStreamViewModel(hostFull);
        streamFull.RebuildDisplay(runtimeFull);

        static string Format(List<(string Kind, int Seq, int[] Entries)> s) =>
            string.Join(" | ", s.Select(x => $"{x.Kind}:{x.Seq}[{string.Join(",", x.Entries)}]"));

        var localRows = streamLocal.DisplayRows.ToList();
        var fullRows = streamFull.DisplayRows.ToList();
        Assert.NotEmpty(localRows);
        var fullText = Format(Snapshot(fullRows));
        Assert.Equal(fullText, Format(Snapshot(localRows)));
        for (var i = 0; i < localRows.Count; i++)
        {
            if (localRows[i] is ToolBatchRow localBatch && fullRows[i] is ToolBatchRow fullBatch)
                Assert.Equal(string.Join(",", fullBatch.Entries.Select(e => e.Seq)),
                    string.Join(",", localBatch.Entries.Select(e => e.Seq)));
        }

        // 局部路径结果再走整窗归一必须保持不变（逐项引用相等，条目序列一致）。
        var localRefs = streamLocal.DisplayRows.ToList();
        streamLocal.NormalizeDisplayRuns();
        Assert.Equal(localRefs.Count, streamLocal.DisplayRows.Count);
        for (var i = 0; i < localRefs.Count; i++) Assert.Same(localRefs[i], streamLocal.DisplayRows[i]);
        Assert.Equal(fullText, Format(Snapshot(streamLocal.DisplayRows)));
    }

    [Fact]
    public void Reorder_Skips_Moves_When_Order_Matches()
    {
        var host = new ToolBatchRow("read");
        var rows = Enumerable.Range(0, 50)
            .Select(i => (TranscriptRow)new ToolRow($"c{i}", "read_file", "read", $"读取 {i}.cs") { Seq = i })
            .ToList();
        host.SetEntries(rows);

        SessionStreamViewModel.ResetNormalizeCountersForTest();
        SessionStreamViewModel.ReorderEntriesForTest(host, rows.ToList());
        Assert.Equal(0, SessionStreamViewModel.ReorderMovesForTest);
        Assert.Equal(rows, host.Entries);
        Assert.Equal(rows.Cast<ToolRow>(), host.Items);

        var reversed = rows.AsEnumerable().Reverse().ToList();
        SessionStreamViewModel.ReorderEntriesForTest(host, reversed);
        Assert.Equal(reversed, host.Entries);
        Assert.Equal(reversed.Cast<ToolRow>(), host.Items);
        Assert.InRange(SessionStreamViewModel.ReorderMovesForTest, 1, rows.Count * 2);
    }

    [Fact]
    public void Unread_StreamNote_CountsNewVisibleRowOnce_And_DeduplicatesSameRowUpdates()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);
        stream.ReportAtBottom(false);

        var first = new AssistantRow("第一段");
        runtime.Rows.Add(first);
        stream.NoteStreamedText(first);
        Assert.Equal(0, stream.UnreadCount);

        ui.Drain();
        Assert.Equal(1, stream.UnreadCount);

        // 同一行流式续写：不新增行，不重复计未读。
        first.AppendStreaming("续写");
        stream.NoteStreamedText(first);
        ui.Drain();
        Assert.Equal(1, stream.UnreadCount);

        var second = new AssistantRow("第二段");
        runtime.Rows.Add(second);
        stream.NoteStreamedText(second);
        ui.Drain();
        Assert.Equal(2, stream.UnreadCount);
        Assert.Equal("2 new messages", stream.JumpBottomText);

        stream.ReportAtBottom(true);
        Assert.Equal(0, stream.UnreadCount);
        Assert.False(stream.ShowJumpBottom);
    }

    [Fact]
    public void AdjacentThoughtRows_Absorb_Under_SynchronousDispatcher_WithoutReentrancy()
    {
        var (_, stream, runtime) = Build();

        var first = new ThoughtRow("先想一步", timed: false);
        var second = new ThoughtRow("再想一步", timed: false);
        runtime.Rows.Add(first);
        runtime.Rows.Add(second);

        var kept = Assert.IsType<ThoughtRow>(Assert.Single(runtime.Rows));
        Assert.Same(first, kept);
        Assert.Equal("先想一步再想一步", kept.Text);
        Assert.True(second.IsAbsorbed);
        var shown = Assert.IsType<ThoughtRow>(Assert.Single(stream.DisplayRows));
        Assert.Same(first, shown);
    }

    [Fact]
    public void AdjacentThoughtRows_Absorb_Under_QueuedDispatcher_WithoutReentrancy()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);

        var first = new ThoughtRow("先想一步", timed: false);
        var second = new ThoughtRow("再想一步", timed: false);
        runtime.Rows.Add(first);
        runtime.Rows.Add(second);
        Assert.Equal(2, runtime.Rows.Count);

        Assert.Equal(1, ui.Drain());

        var kept = Assert.IsType<ThoughtRow>(Assert.Single(runtime.Rows));
        Assert.Same(first, kept);
        Assert.Equal("先想一步再想一步", kept.Text);
        Assert.True(second.IsAbsorbed);
        var shown = Assert.IsType<ThoughtRow>(Assert.Single(stream.DisplayRows));
        Assert.Same(first, shown);
    }

    [Fact]
    public void FlushPendingAppends_ComputesWindowStartFromLastUserRowPosition()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);
        for (var i = 0; i < 405; i++) runtime.Rows.Add(new AssistantRow($"old-{i}"));
        ui.Drain();
        stream.RebuildDisplay(runtime);
        Assert.Equal(405, stream.DisplayRows.Count);
        Assert.Equal(0, runtime.RowWindowStart);

        // 同一批里 UserRow 后面还有 21 行：窗口起点按 UserRow 到达时的 406 行算（=6），不是批末 427（=27）。
        runtime.Rows.Add(new UserRow("问题"));
        for (var i = 0; i < 21; i++) runtime.Rows.Add(new AssistantRow($"after-{i}"));
        Assert.Equal(0, runtime.RowWindowStart);

        ui.Drain();

        Assert.Equal(6, runtime.RowWindowStart);
        Assert.Equal(427 - 6, stream.DisplayRows.Count);
    }

    [Fact]
    public void DiscardPendingAppends_ClearsPendingBeforeQueuedFlush()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);
        var flushesBefore = stream.AppendFlushesForTest;
        runtime.Rows.Add(new AssistantRow("a"));
        runtime.Rows.Add(new AssistantRow("b"));

        // 非 UI 线程（CheckAccess=false）丢弃也必须同步清掉 pending，稍后排队的 Flush 不得写入。
        ui.CheckAccessResult = false;
        stream.DiscardPendingAppends(runtime);
        ui.CheckAccessResult = true;
        ui.Drain();

        Assert.Equal(flushesBefore, stream.AppendFlushesForTest);
        Assert.Empty(stream.DisplayRows);
    }

    [Fact]
    public void TrimInactive_FlushesPendingAppends_AndQueuedFlushStaysNoOp()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);
        for (var i = 0; i < 5; i++) runtime.Rows.Add(new AssistantRow($"row-{i}"));
        Assert.Empty(stream.DisplayRows);

        runtime.TrimInactive();

        Assert.Equal(5, stream.DisplayRows.Count);
        Assert.Equal(1, stream.AppendFlushesForTest);
        ui.Drain();
        Assert.Equal(1, stream.AppendFlushesForTest);
        Assert.Equal(5, stream.DisplayRows.Count);
    }

    [Fact]
    public void DetachRows_ClearsPendingAppends()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);
        var flushesBefore = stream.AppendFlushesForTest;
        runtime.Rows.Add(new AssistantRow("pending"));
        Assert.Empty(stream.DisplayRows);

        runtime.DetachRows();
        ui.Drain();

        Assert.Equal(flushesBefore, stream.AppendFlushesForTest);
        Assert.Empty(stream.DisplayRows);
    }

    [Fact]
    public void ReleaseTranscript_ClearsPendingAppends()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);
        var flushesBefore = stream.AppendFlushesForTest;
        runtime.Rows.Add(new AssistantRow("pending"));

        runtime.ReleaseTranscriptForReclaim();
        ui.Drain();

        Assert.Equal(flushesBefore, stream.AppendFlushesForTest);
        Assert.Empty(stream.DisplayRows);
        Assert.Empty(runtime.Rows);
    }

    [Fact]
    public void Unread_StreamContinueAfterScrollingUp_CountsTheRowOnce()
    {
        var (_, stream, runtime) = Build();

        // Add 在底：不计未读，登记为「已 Add 未计」。
        var row = new AssistantRow("第一段");
        runtime.Rows.Add(row);
        Assert.Equal(0, stream.UnreadCount);

        // 离底后同一行续写：补计一次。
        stream.ReportAtBottom(false);
        row.AppendStreaming("续写");
        stream.NoteStreamedText(row);
        Assert.Equal(1, stream.UnreadCount);

        // 后续续写不再重复计。
        row.AppendStreaming("再续");
        stream.NoteStreamedText(row);
        Assert.Equal(1, stream.UnreadCount);
    }

    [Fact]
    public void Unread_NewRowWhileBrowsing_CountedOnceByAdd_AndContinueDoesNotRepeat()
    {
        var (_, stream, runtime) = Build();
        stream.ReportAtBottom(false);

        var row = new AssistantRow("新消息");
        runtime.Rows.Add(row);
        Assert.Equal(1, stream.UnreadCount);

        row.AppendStreaming("续写");
        stream.NoteStreamedText(row);
        Assert.Equal(1, stream.UnreadCount);

        // 回底清零后再次离底，同一行已计过，续写不重复。
        stream.ReportAtBottom(true);
        Assert.Equal(0, stream.UnreadCount);
        stream.ReportAtBottom(false);
        stream.NoteStreamedText(row);
        Assert.Equal(0, stream.UnreadCount);
    }

    [Fact]
    public void Unread_ReturningToBottom_ClearsCount_AndPendingRows()
    {
        var (_, stream, runtime) = Build();

        var pendingRow = new AssistantRow("贴底");
        runtime.Rows.Add(pendingRow);
        stream.ReportAtBottom(false);
        runtime.Rows.Add(new AssistantRow("浏览"));
        Assert.Equal(1, stream.UnreadCount);

        stream.ReportAtBottom(true);
        Assert.Equal(0, stream.UnreadCount);
        stream.ReportAtBottom(false);
        stream.NoteStreamedText(pendingRow);
        Assert.Equal(0, stream.UnreadCount);
    }

    [Fact]
    public void Unread_ExcludesHiddenThinkingRows_ButCountsRetainedRows()
    {
        var ui = new QueuedUiDispatcher();
        var (host, stream, runtime) = BuildQueued(ui);
        host.ShowThinking = false;
        stream.ReportAtBottom(false);

        runtime.Rows.Add(new ThoughtRow("隐藏思考", timed: false));
        runtime.Rows.Add(new AssistantRow("回答"));
        ui.Drain();

        Assert.Equal(1, stream.UnreadCount);
        Assert.Single(stream.DisplayRows);
        Assert.IsType<AssistantRow>(stream.DisplayRows[0]);
    }

    [Fact]
    public void Unread_CountsOnlyRetainedRow_WhenAdjacentThoughtsAbsorb()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);
        stream.ReportAtBottom(false);

        var first = new ThoughtRow("先想", timed: false);
        var second = new ThoughtRow("再想", timed: false);
        runtime.Rows.Add(first);
        runtime.Rows.Add(second);
        ui.Drain();

        Assert.True(second.IsAbsorbed);
        Assert.Single(stream.DisplayRows);
        Assert.Equal(1, stream.UnreadCount);
    }

    [Fact]
    public void Unread_StreamNote_SkipsHiddenThoughtAndAbsorbedRow()
    {
        var (host, stream, runtime) = Build();
        host.ShowThinking = false;
        var hidden = new ThoughtRow("隐藏", timed: false);
        runtime.Rows.Add(hidden);
        stream.ReportAtBottom(false);
        stream.NoteStreamedText(hidden);
        Assert.Equal(0, stream.UnreadCount);

        stream.ReportAtBottom(true);
        host.ShowThinking = true;
        var first = new ThoughtRow("一", timed: false);
        var absorbed = new ThoughtRow("二", timed: false);
        runtime.Rows.Add(first);
        runtime.Rows.Add(absorbed);
        Assert.True(absorbed.IsAbsorbed);
        stream.ReportAtBottom(false);
        stream.NoteStreamedText(absorbed);
        Assert.Equal(0, stream.UnreadCount);
    }

    [Fact]
    public void AddRows_Batch_EntersStream_AndCountsUnreadLikeIndividualRows()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);
        stream.ReportAtBottom(false);

        var user = new UserRow("问题");
        var first = new AssistantRow("回答一");
        var second = new AssistantRow("回答二");
        runtime.AddRows([user, first, second]);
        Assert.Empty(stream.DisplayRows);
        Assert.Equal(0, stream.UnreadCount);

        Assert.Equal(1, ui.Drain());
        Assert.Equal(3, stream.DisplayRows.Count);
        Assert.Equal(3, stream.UnreadCount);

        // 批内行后续流式续写不再重复计。
        second.AppendStreaming("续写");
        stream.NoteStreamedText(second);
        Assert.Equal(3, stream.UnreadCount);
    }

    [Fact]
    public void FlushPendingAppends_NonUiEmptyBatch_ClearsQueuedFlag()
    {
        var ui = new QueuedUiDispatcher();
        var (_, stream, runtime) = BuildQueued(ui);

        ui.CheckAccessResult = false;
        stream.FlushPendingAppends();
        ui.CheckAccessResult = true;

        runtime.Rows.Add(new AssistantRow("row"));
        Assert.Equal(1, ui.Drain());
        Assert.Single(stream.DisplayRows);
    }

    [Fact]
    public void FlushPendingAppends_DropsPending_WhenRuntimeDetachedBeforeWrite()
    {
        var ui = new QueuedUiDispatcher();
        var host = new FakeHost(ui);
        var stream = new SessionStreamViewModel(host);
        var runtime = new SessionRuntime(ui) { LocalId = "detached", Session = null! };
        host.ActiveSession = runtime;
        runtime.Rows.CollectionChanged += (_, e) => stream.OnRowsChanged(runtime, e);

        runtime.Rows.Add(new AssistantRow("待写"));
        runtime.DetachRows();
        ui.Drain();

        Assert.Empty(stream.DisplayRows);
        Assert.Equal(0, stream.AppendFlushesForTest);
    }

    [Fact]
    public void UnreadPending_Eviction_MarksOldestCounted_And_LaterPendingRowStillCounts()
    {
        var (_, stream, runtime) = Build();
        var rows = new List<AssistantRow>(257);
        for (var i = 0; i < 257; i++)
        {
            var row = new AssistantRow($"贴底-{i}");
            rows.Add(row);
            runtime.Rows.Add(row);
        }

        Assert.Equal(256, stream.UnreadPendingCountForTest);
        var evicted = rows[0];
        Assert.True(evicted.UnreadCounted);

        stream.ReportAtBottom(false);
        evicted.AppendStreaming("续写");
        stream.NoteStreamedText(evicted);
        Assert.Equal(0, stream.UnreadCount);

        var pending = rows[^1];
        pending.AppendStreaming("续写");
        stream.NoteStreamedText(pending);
        Assert.Equal(1, stream.UnreadCount);
    }

    [Fact]
    public void UnreadPending_Clears_On_InactiveReset_Detach_And_Release()
    {
        var (host, stream, runtime) = Build();
        runtime.Rows.Add(new AssistantRow("待补计"));
        Assert.Equal(1, stream.UnreadPendingCountForTest);
        var other = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "other", Session = null! };
        host.ActiveSession = other;
        runtime.Rows.Clear();
        Assert.Equal(0, stream.UnreadPendingCountForTest);

        host.ActiveSession = runtime;
        runtime.Rows.Add(new AssistantRow("detach"));
        Assert.Equal(1, stream.UnreadPendingCountForTest);
        runtime.DetachRows();
        Assert.Equal(0, stream.UnreadPendingCountForTest);

        var (host2, stream2, runtime2) = Build();
        host2.ActiveSession = runtime2;
        runtime2.Rows.Add(new AssistantRow("release"));
        Assert.Equal(1, stream2.UnreadPendingCountForTest);
        runtime2.ReleaseTranscriptForReclaim();
        Assert.Equal(0, stream2.UnreadPendingCountForTest);
    }

    [Fact]
    public void UnreadPending_Switch_And_ForgetRow_Clear_Stale_Entries()
    {
        var (host, stream, runtime) = Build();
        var other = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "other", Session = null! };
        runtime.Rows.Add(new AssistantRow("A"));
        Assert.Equal(1, stream.UnreadPendingCountForTest);
        host.ActiveSession = other;
        stream.ForgetUnreadPendingExcept(other);
        Assert.Equal(0, stream.UnreadPendingCountForTest);

        other.Rows.CollectionChanged += (_, e) => stream.OnRowsChanged(other, e);
        var row = new AssistantRow("B");
        other.Rows.Add(row);
        Assert.Equal(1, stream.UnreadPendingCountForTest);
        stream.ForgetUnreadPendingRow(row);
        Assert.Equal(0, stream.UnreadPendingCountForTest);
        stream.ReportAtBottom(false);
        row.AppendStreaming("续写");
        stream.NoteStreamedText(row);
        Assert.Equal(0, stream.UnreadCount);

        stream.ReportAtBottom(true);
        other.Rows.Add(new AssistantRow("C"));
        Assert.Equal(1, stream.UnreadPendingCountForTest);
        stream.ForgetUnreadPendingFor(other);
        Assert.Equal(0, stream.UnreadPendingCountForTest);
    }

    [Fact]
    public void NonUi_Cleanup_Post_Failure_Is_Swallowed_And_Clears_Directly()
    {
        var ui = new QueuedUiDispatcher();
        var (host, stream, runtime) = BuildQueued(ui);
        runtime.Rows.Add(new AssistantRow("待补计"));
        ui.Drain();
        Assert.Equal(1, stream.UnreadPendingCountForTest);

        // DetachRows 在非 UI 线程触发 ForgetUnreadPending；Post 抛异常不得冒出去，降级直接清。
        ui.CheckAccessResult = false;
        ui.PostThrows = true;
        runtime.DetachRows();
        Assert.Equal(0, stream.UnreadPendingCountForTest);

        // Except / Row 的 Post 失败同样不抛，降级直接清。
        var ui2 = new QueuedUiDispatcher();
        var (host2, stream2, runtime2) = BuildQueued(ui2);
        var row = new AssistantRow("待补计");
        runtime2.Rows.Add(row);
        ui2.Drain();
        Assert.Equal(1, stream2.UnreadPendingCountForTest);

        ui2.CheckAccessResult = false;
        ui2.PostThrows = true;
        stream2.ForgetUnreadPendingRow(row);
        Assert.Equal(0, stream2.UnreadPendingCountForTest);

        ui2.CheckAccessResult = true;
        ui2.PostThrows = false;
        runtime2.Rows.Add(new AssistantRow("再补计"));
        ui2.Drain();
        Assert.Equal(1, stream2.UnreadPendingCountForTest);
        var other = new SessionRuntime(ui2) { LocalId = "other", Session = null! };
        host2.ActiveSession = other;
        ui2.CheckAccessResult = false;
        ui2.PostThrows = true;
        stream2.ForgetUnreadPendingExcept(other);
        Assert.Equal(0, stream2.UnreadPendingCountForTest);
    }

    [Fact]
    public void NonUi_Cleanup_Post_Checks_Owner_Before_Clearing()
    {
        var ui = new QueuedUiDispatcher();
        var (host, stream, runtime) = BuildQueued(ui);
        runtime.Rows.Add(new AssistantRow("待补计"));
        ui.Drain();
        Assert.Equal(1, stream.UnreadPendingCountForTest);
        var other = new SessionRuntime(ui) { LocalId = "other", Session = null! };

        // 目标运行时仍是当前会话：晚到的 ForgetUnreadPendingFor 不按旧意图清掉它的待补计条目。
        ui.CheckAccessResult = false;
        host.ActiveSession = runtime;
        stream.ForgetUnreadPendingFor(runtime);
        // 旧的 Except 目标已不是当前会话：晚到执行不误清当前会话的条目。
        stream.ForgetUnreadPendingExcept(other);
        ui.CheckAccessResult = true;
        ui.Drain();
        Assert.Equal(1, stream.UnreadPendingCountForTest);

        // 当前会话确实切到 other 后，Except(other) 生效。
        ui.CheckAccessResult = false;
        host.ActiveSession = other;
        stream.ForgetUnreadPendingExcept(other);
        ui.CheckAccessResult = true;
        ui.Drain();
        Assert.Equal(0, stream.UnreadPendingCountForTest);

        // 切走后清理旧会话仍然生效。
        var ui2 = new QueuedUiDispatcher();
        var (host2, stream2, runtime2) = BuildQueued(ui2);
        runtime2.Rows.Add(new AssistantRow("待补计"));
        ui2.Drain();
        Assert.Equal(1, stream2.UnreadPendingCountForTest);
        ui2.CheckAccessResult = false;
        host2.ActiveSession = other;
        stream2.ForgetUnreadPendingFor(runtime2);
        ui2.CheckAccessResult = true;
        ui2.Drain();
        Assert.Equal(0, stream2.UnreadPendingCountForTest);
    }
}
