using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using Coax.Acp;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-3 C-06：会话流批量裁剪（RemoveRange 单次 Remove 通知、不发 Reset）、
/// 预算门控（片路径不全表扫描）、工具正文增量记账与 TrimToBytes 最多两次复查。
/// </summary>
public sealed class SessionRuntimeTrimTests
{
    /// <summary>只记录 Post 不在回调里执行：让测试能先建 2000 行，再单独触发一次裁剪。</summary>
    private sealed class DeferredUiDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _posted = new();

        public bool CheckAccess() => true;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => _posted.Enqueue(action);

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => action();

        public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => Task.FromResult(action());

        public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => action();
    }

    private static SessionRuntime CreateRuntime(long standaloneBudget = 0)
    {
        return new SessionRuntime(new DeferredUiDispatcher())
        {
            LocalId = "b2b-trim",
            Session = null!,
            StandaloneByteBudget = standaloneBudget,
        };
    }

    private static void AddAssistantRows(SessionRuntime runtime, int count)
    {
        for (var i = 0; i < count; i++) runtime.Rows.Add(new AssistantRow($"row-{i:D4}"));
    }

    private static long EstimateBytesForTest(SessionRuntime runtime, long chars, int rows)
    {
        var rendered = Math.Min(rows, 32);
        return chars * 2 +
               rows * SessionMemoryBudget.RowObjectBytes +
               rendered * SessionMemoryBudget.RowRenderBytes;
    }

    [Fact]
    public void Trim_2000_Rows_Single_CollectionChanged()
    {
        var runtime = CreateRuntime();
        AddAssistantRows(runtime, 2000);

        var events = new List<NotifyCollectionChangedAction>();
        void Handler(object? sender, NotifyCollectionChangedEventArgs e) => events.Add(e.Action);
        runtime.Rows.CollectionChanged += Handler;
        runtime.EnforceRowBudget(force: true);
        runtime.Rows.CollectionChanged -= Handler;

        Assert.Equal(1600, runtime.Rows.Count);
        Assert.Equal(400, runtime.TrimmedRows);
        Assert.Equal(0, runtime.RowWindowStart);
        Assert.Equal(0, runtime.TranscriptCursor);
        Assert.Equal(runtime.Rows.Sum(r => (long)r.EstimatedChars), runtime.RowChars);
        Assert.InRange(events.Count, 1, 2);
        Assert.All(events, action => Assert.Equal(NotifyCollectionChangedAction.Remove, action));
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, events);
        Assert.Equal("row-0400", ((AssistantRow)runtime.Rows[0]).Text);
    }

    [Fact]
    public void Trim_2000_Rows_Duration()
    {
        // 基线：逐行 RemoveAt + 每行全表扫描（旧 OnRowsChanged 的 EnforceToolOutputBudget / OwnedOutputChars）。
        var baselineRows = new ObservableCollection<TranscriptRow>();
        AddBaselineRows(baselineRows, 2000);
        long sink = 0;
        baselineRows.CollectionChanged += (_, e) =>
        {
            foreach (TranscriptRow row in baselineRows)
            {
                if (row is ToolRow tool) sink += tool.OutputMemoryChars;
                sink += row.EstimatedChars;
            }
            foreach (TranscriptRow row in baselineRows)
                if (row is ToolRow tool) sink += tool.OutputMemoryChars;
            if (e.OldItems is { } old)
                foreach (TranscriptRow row in old) sink -= row.EstimatedChars;
        };
        var baselineClock = Stopwatch.StartNew();
        for (var i = 0; i < 400; i++) baselineRows.RemoveAt(0);
        baselineClock.Stop();
        var baselineMs = baselineClock.Elapsed.TotalMilliseconds;

        var runtime = CreateRuntime();
        AddAssistantRows(runtime, 2000);
        var batchClock = Stopwatch.StartNew();
        runtime.EnforceRowBudget(force: true);
        batchClock.Stop();
        var batchMs = batchClock.Elapsed.TotalMilliseconds;

        Assert.Equal(1600, runtime.Rows.Count);
        Assert.True(sink != 0);
        Assert.True(batchMs <= 50, $"批量裁剪耗时 {batchMs:0.00}ms > 50ms（基线 {baselineMs:0.00}ms）");
        Assert.True(batchMs * 5 <= baselineMs || batchMs < 1.0,
            $"批量裁剪 {batchMs:0.00}ms 应为逐行基线 {baselineMs:0.00}ms 的 1/5 以内");
    }

    private static void AddBaselineRows(ObservableCollection<TranscriptRow> rows, int count)
    {
        for (var i = 0; i < count; i++) rows.Add(new AssistantRow($"row-{i:D4}"));
    }

    [Fact]
    public void EnforceRowBudget_Skips_Full_Scan_Within_Limits()
    {
        var within = CreateRuntime();
        AddAssistantRows(within, 10);
        var scansBefore = within.BudgetFullScansForTest;
        for (var i = 0; i < 10; i++) within.EnforceRowBudget();
        Assert.Equal(0, within.BudgetFullScansForTest - scansBefore);

        var over = CreateRuntime();
        AddAssistantRows(over, 1700);
        var overBefore = over.BudgetFullScansForTest;
        over.EnforceRowBudget();
        Assert.Equal(1, over.BudgetFullScansForTest - overBefore);
        Assert.Equal(1600, over.Rows.Count);
    }

    [Fact]
    public void Tool_Output_Budget_Incremental_Matches_Full_Scan()
    {
        var runtime = CreateRuntime();
        var fullA = new string('a', 100_000);
        var rowA = new ToolRow("c1", "read_file", "read", "a.cs");
        rowA.SetFullOutput(fullA);
        rowA.BindOutputBody(fullA);
        var fullB = new string('b', 60_000);
        var rowB = new ToolRow("c2", "read_file", "read", "b.cs");
        rowB.SetFullOutput(fullB);
        rowB.BindOutputBody(fullB);
        Assert.Equal(100_000, rowA.OutputMemoryChars);
        Assert.Equal(60_000, rowB.OutputMemoryChars);

        runtime.Rows.Add(rowA);
        runtime.Rows.Add(rowB);
        Assert.Equal(runtime.OwnedOutputCharsRecomputedForTest(), runtime.OwnedOutputCharsCachedForTest);

        runtime.Rows.Remove(rowB);
        Assert.Equal(runtime.OwnedOutputCharsRecomputedForTest(), runtime.OwnedOutputCharsCachedForTest);

        runtime.Rows.Add(rowB);
        Assert.Equal(160_000, runtime.OwnedOutputCharsCachedForTest);
        runtime.EnforceToolOutputBudgetForTest(100_000);
        Assert.True(rowA.OutputSpilled);
        Assert.Equal(0, rowA.OutputMemoryChars);
        Assert.Equal(runtime.OwnedOutputCharsRecomputedForTest(), runtime.OwnedOutputCharsCachedForTest);
        Assert.Equal(60_000, runtime.OwnedOutputCharsCachedForTest);
    }

    [Fact]
    public void TrimToBytes_Converges_In_Two_Passes()
    {
        // 预算极小且受保护前缀（尾部 1600 行）拦住：TrimToBytes 必须在 ≤2 轮内早退，不空转。
        var blocked = CreateRuntime(standaloneBudget: 1_000_000);
        AddAssistantRows(blocked, 2000);
        blocked.EnforceRowBudget(force: true);
        Assert.Equal(1600, blocked.Rows.Count);
        Assert.InRange(blocked.TrimToBytesPassesForTest, 1, 2);
        var estimate = EstimateBytesForTest(blocked, blocked.RowChars, blocked.Rows.Count);
        Assert.True(estimate > 1_000_000, $"保护前缀被保留，估算仍超预算：{estimate}");

        // 预算充足：不进入 TrimToBytes 复查。
        var ample = CreateRuntime(standaloneBudget: long.MaxValue / 4);
        AddAssistantRows(ample, 2000);
        ample.EnforceRowBudget(force: true);
        Assert.Equal(1600, ample.Rows.Count);
        Assert.Equal(0, ample.TrimToBytesPassesForTest);
    }
}