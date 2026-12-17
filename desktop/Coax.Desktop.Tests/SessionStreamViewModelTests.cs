using System;
using System.Collections.Generic;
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
        public IUiDispatcher Ui { get; } = new SynchronousUiDispatcher();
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
        Assert.Equal("2 条新消息", stream.JumpBottomText);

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
}
