using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Microsoft.Extensions.AI;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// Super agent 自动 / 手动上下文压缩：摘要落库、压缩卡插入、后续回合只带摘要与保留回合、重启恢复。
/// 摘要客户端注入替身，不触网；MAF 压缩管线与真实实现同一条。
/// </summary>
public sealed class SuperagentCompactionTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _storeRoot;
    private readonly RecordingChatClient _client = new();

    public SuperagentCompactionTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _workspace = Path.Combine(Path.GetTempPath(), "coax-superagent-compact-ws-" + id);
        _storeRoot = Path.Combine(Path.GetTempPath(), "coax-superagent-compact-store-" + id);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, true); } catch (Exception) { }
        try { Directory.Delete(_storeRoot, true); } catch (Exception) { }
    }

    [Fact]
    public async Task Manual_Compaction_Persists_Summary_Card_And_Trims_Model_Context()
    {
        var (session, runtime, store) = Open(SeedTurns(3));

        var outcome = await session.CompactContextAsync(CancellationToken.None);
        Assert.Null(outcome.Error);
        Assert.True(await WaitUntilAsync(() => store.LoadSnapshot().Compactions.Count > 0),
            "压缩摘要没有在 5 s 内落盘");

        var snapshot = store.LoadSnapshot();
        var compaction = Assert.Single(snapshot.Compactions);
        Assert.Contains("任务与目标", compaction.Summary, StringComparison.Ordinal);
        Assert.Contains(runtime.Rows, row => row is CompactionRow { Pending: false });

        // 下一轮模型只看到摘要 + 最近 2 个回合；第 1 回合原文不再注入。
        _client.Requests.Clear();
        Assert.True(await session.SendAsync("后续问题"));
        Assert.True(_client.Requests.Count > 0,
            "requests=" + _client.Requests.Count + " rows=" +
            string.Join(",", runtime.Rows.Select(row => row.GetType().Name)));
        var sent = _client.Requests[^1];
        Assert.Contains(sent, message => TextOf(message).Contains("【上下文摘要】", StringComparison.Ordinal));
        Assert.DoesNotContain(sent, message => TextOf(message).Contains("第1问", StringComparison.Ordinal));
        Assert.Contains(sent, message => TextOf(message).Contains("第2问", StringComparison.Ordinal));
        Assert.Contains(sent, message => TextOf(message).Contains("后续问题", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Consecutive_Compactions_Keep_Boundary_Order_After_Restart()
    {
        var (session, runtime, store) = Open(SeedTurns(5), ModelLarge);

        Assert.Null((await session.CompactContextAsync(CancellationToken.None)).Error);
        Assert.True(await WaitUntilAsync(() => store.LoadSnapshot().Compactions.Count == 1),
            "第一次压缩摘要没有在 5 s 内落盘");

        Assert.True(await session.SendAsync("第6问"));
        Assert.Null((await session.CompactContextAsync(CancellationToken.None)).Error);
        Assert.True(await WaitUntilAsync(() => store.LoadSnapshot().Compactions.Count == 2),
            "第二次压缩摘要没有在 5 s 内落盘");

        AssertBoundaryOrder(runtime, "live");

        // 刷新 / 重启：按落盘回合与压缩记录重建，卡必须停在同一边界。
        var ui = new SynchronousUiDispatcher();
        var restoredRuntime = NewRuntime(ui);
        var restoredHost = new FakeSuperagentToolHost(_workspace);
        var restoredTools = new SuperagentTools(restoredHost, new CoaxCommandRegistry(ui));
        _ = new SuperagentSession(restoredRuntime, ui, restoredHost, restoredTools, store,
            catalog: () => [ModelLarge], transport: SuperagentLoopBridge.From((_, _) => _client));

        AssertBoundaryOrder(restoredRuntime, "restart");
    }

    /// <summary>两张卡分别落在第 4 / 第 5 问之前（第一次压缩覆盖第 1–3 问，第二次覆盖第 1–4 问）。</summary>
    private static void AssertBoundaryOrder(SessionRuntime runtime, string phase)
    {
        var rows = runtime.Rows.ToList();
        var cards = rows.Select((row, index) => (row, index))
            .Where(pair => pair.row is CompactionRow)
            .Select(pair => pair.index)
            .ToList();
        var q4 = rows.FindIndex(row => row is UserRow user && user.Text == "第4问");
        var q5 = rows.FindIndex(row => row is UserRow user && user.Text == "第5问");

        Assert.True(q4 > 0 && q5 > q4, $"{phase}: 回合顺序异常 q4={q4} q5={q5}");
        Assert.Equal(2, cards.Count);
        Assert.True(cards[0] < q4, $"{phase}: 第一张卡应在第 4 问之前 cards={string.Join(",", cards)} q4={q4}");
        Assert.True(cards[1] > q4 && cards[1] < q5,
            $"{phase}: 第二张卡应在第 4 问之后、第 5 问之前 cards={string.Join(",", cards)} q4={q4} q5={q5}");
    }

    [Fact]
    public async Task Compaction_Restores_Summary_And_Card_After_Restart()
    {
        var (session, _, store) = Open(SeedTurns(3));
        Assert.Null((await session.CompactContextAsync(CancellationToken.None)).Error);
        Assert.True(await WaitUntilAsync(() => store.LoadSnapshot().Compactions.Count > 0),
            "压缩摘要没有在 5 s 内落盘");

        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var restarted = new SuperagentSession(runtime, ui, host, tools, store,
            catalog: () => [ModelLarge], transport: SuperagentLoopBridge.From((_, _) => _client));

        Assert.Contains(runtime.Rows, row => row is CompactionRow { Pending: false });
        _client.Requests.Clear();
        Assert.True(await restarted.SendAsync("重启后"));
        var sent = Assert.Single(_client.Requests);
        Assert.Contains(sent, message => TextOf(message).Contains("【上下文摘要】", StringComparison.Ordinal));
        Assert.DoesNotContain(sent, message => TextOf(message).Contains("第1问", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Compaction_Without_Early_Turns_Is_Rejected()
    {
        var (session, _, _) = Open(SeedTurns(2));

        var outcome = await session.CompactContextAsync(CancellationToken.None);
        Assert.Equal("COMPACT_NO_TURNS", outcome.Error);
        Assert.Empty(_client.Requests);
    }

    [Fact]
    public async Task Failure_Returns_Error_And_Leaves_No_Summary()
    {
        var (session, runtime, store) = Open(SeedTurns(3));
        _client.Throw = true;

        var outcome = await session.CompactContextAsync(CancellationToken.None);
        Assert.Equal("COMPACTION_FAILED", outcome.Error);
        Assert.Empty(store.LoadSnapshot().Compactions);
        Assert.DoesNotContain(runtime.Rows, row => row is CompactionRow);
    }

    [Fact]
    public async Task Serial_Write_Queue_Persists_Latest_Turn_Then_Compaction()
    {
        var (session, runtime, store) = Open(SeedTurns(3), ModelLarge);
        Assert.True(await session.SendAsync("第4问"));
        Assert.True(await session.SendAsync("第5问"));
        Assert.True(await WaitUntilAsync(() => store.LoadSnapshot().Turns.Count >= 5),
            "连续回合没有落盘");
        Assert.Equal("第5问", store.LoadSnapshot().Turns[^1].Prompt);

        Assert.Null((await session.CompactContextAsync(CancellationToken.None)).Error);
        Assert.True(await WaitUntilAsync(() =>
        {
            var snapshot = store.LoadSnapshot();
            return snapshot.Compactions.Count == 1 && snapshot.Turns.Count == 5;
        }), "压缩快照没有在串行队列里落盘");
        var final = store.LoadSnapshot();
        Assert.Equal(5, final.Turns.Count);
        Assert.Equal("第5问", final.Turns[^1].Prompt);
        Assert.Single(final.Compactions);
    }

    [Fact]
    public async Task Serial_Write_Queue_Stale_Turn_Snapshot_Does_Not_Overwrite_Newer_Turn()
    {
        var (session, runtime, store) = Open(SeedTurns(3), ModelLarge);
        var attempts = 0;
        AtomicFile.BeforeMoveAttemptForTest = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1) Thread.Sleep(150);
        };
        try
        {
            Assert.True(await session.SendAsync("第4问"));
            Assert.True(await session.SendAsync("第5问"));
            Assert.True(await WaitUntilAsync(() =>
            {
                var snapshot = store.LoadSnapshot();
                return snapshot.Turns.Count == 5 && snapshot.Turns[^1].Prompt == "第5问";
            }, 5_000), "最新回合快照没有覆盖旧快照");
        }
        finally
        {
            AtomicFile.BeforeMoveAttemptForTest = null;
        }
        Assert.Equal(5, store.LoadSnapshot().Turns.Count);
    }

    private (SuperagentSession Session, SessionRuntime Runtime, SuperagentStore Store) Open(
        IReadOnlyList<SuperagentTurn> turns, SuperagentModel? model = null)
    {
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns(turns);
        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var session = new SuperagentSession(runtime, ui, host, tools, store,
            catalog: () => [model ?? Model], transport: SuperagentLoopBridge.From((_, _) => _client));
        return (session, runtime, store);
    }

    private static SessionRuntime NewRuntime(IUiDispatcher ui) => new(ui)
    {
        LocalId = "super",
        IsSuperagent = true,
        StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
    };

    private static SuperagentModel Model => new("key-compact", "压缩模型", "model-compact",
        "http://127.0.0.1:1", "sk-test", null, 1000, 100,
        new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);

    /// <summary>大窗口模型：压缩用例不因发送前门槛（90% 输入预算）自动触发额外压缩。</summary>
    private static SuperagentModel ModelLarge => Model with { ContextWindow = 200_000 };

    private static IReadOnlyList<SuperagentTurn> SeedTurns(int count)
    {
        var start = DateTimeOffset.UtcNow.AddMinutes(-count * 2);
        return Enumerable.Range(0, count)
            .Select(index => new SuperagentTurn(
                $"第{index + 1}问", $"第{index + 1}答",
                [new SuperagentStoredTool("read_file", "内容")],
                start.AddMinutes(index * 2)))
            .ToList();
    }

    private static string TextOf(ChatMessage message) =>
        string.Join("\n", message.Contents.OfType<TextContent>().Select(content => content.Text));

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    /// <summary>记录每次请求；摘要调用与流式正文都回固定四段摘要，便于断言「摘要进入下一轮」。</summary>
    private sealed class RecordingChatClient : IChatClient
    {
        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public bool Throw { get; set; }

        private const string Summary =
            "1. 任务与目标：整理工作区\n2. 关键决定：只读文件\n3. 工具与结果：read_file 成功\n4. 未完成与风险：无";

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            if (Throw) throw new InvalidOperationException("summary endpoint down");
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Summary)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            if (Throw) throw new InvalidOperationException("summary endpoint down");
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(Summary)]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) && serviceKey is null ? this : null;

        public void Dispose() { }
    }
}
