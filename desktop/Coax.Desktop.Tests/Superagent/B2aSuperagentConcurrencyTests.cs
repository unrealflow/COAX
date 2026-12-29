using System.Runtime.CompilerServices;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Microsoft.Extensions.AI;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// B2-2（C-04）：SuperagentSession 原子回合槽、CTS 代次、串行写队列失败可见。
/// </summary>
public sealed class B2aSuperagentConcurrencyTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _storeRoot;

    public B2aSuperagentConcurrencyTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _workspace = Path.Combine(Path.GetTempPath(), "coax-b2a-super-ws-" + id);
        _storeRoot = Path.Combine(Path.GetTempPath(), "coax-b2a-super-store-" + id);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        AtomicFile.BeforeMoveAttemptForTest = null;
        try { Directory.Delete(_workspace, true); } catch (Exception) { /* 临时目录 */ }
        try { Directory.Delete(_storeRoot, true); } catch (Exception) { /* 临时目录 */ }
    }

    private static SuperagentModel Model => new("key-conc", "并发模型", "model-conc", "http://127.0.0.1:1",
        "sk-test", null, 1000, 100,
        new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);

    private static SessionRuntime NewRuntime(IUiDispatcher ui) => new(ui)
    {
        LocalId = "super",
        IsSuperagent = true,
        StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
    };

    [Fact]
    public async Task Concurrent_SendAsync_Twenty_Attempts_Only_One_Enters_Turn()
    {
        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var client = new GateChatClient();
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [Model], transport: SuperagentLoopBridge.From((_, _) => client));
        Assert.True(session.Available);

        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 20)
            .Select(index => Task.Run(async () =>
            {
                gate.Wait();
                return await session.SendAsync("并发-" + index);
            }))
            .ToArray();
        gate.Set();

        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deadline = Environment.TickCount64 + 3_000;
        while (Environment.TickCount64 < deadline &&
               tasks.Count(task => task.IsCompletedSuccessfully && !task.Result) < 19)
        {
            await Task.Delay(10);
        }
        client.Release.TrySetResult();

        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, results.Count(started => started));
        Assert.Equal(1, client.Calls);
        Assert.False(runtime.Busy);
    }

    [Fact]
    public async Task Cancel_Then_Immediate_New_Turn_Keeps_New_Cts()
    {
        var ui = new HookUiDispatcher();
        var runtime = NewRuntime(ui);
        ui.Runtime = runtime;
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [Model], transport: SuperagentLoopBridge.From((_, _) => new BlockingChatClient()));
        Assert.True(session.Available);

        var sendA = session.SendAsync("A");
        await WaitUntilAsync(() => runtime.Busy, 5_000);
        Task<bool>? sendB = null;
        ui.WhenIdle = () => { sendB = session.SendAsync("B"); };

        session.Cancel();
        Assert.True(await sendA.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.NotNull(sendB);
        await WaitUntilAsync(() => runtime.Busy, 5_000);

        // B 是新一代 CTS：A 的 finally 不能清掉它，这里 Cancel 必须能取消 B。
        session.Cancel();
        Assert.True(await sendB!.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(runtime.Busy);

        // B 收尾已释放 CTS：再点取消不抛 ObjectDisposedException。
        session.Cancel();
        Assert.True(runtime.Rows.OfType<SystemRow>().Count(row => row.Text.Contains("已取消当前回合")) >= 2);
    }

    [Fact]
    public async Task Persist_Failure_Surfaces_ErrorRow_And_Event_Then_Queue_Recovers()
    {
        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var store = new SuperagentStore(_storeRoot);
        var session = new SuperagentSession(runtime, ui, host, tools, store,
            catalog: () => [Model], transport: SuperagentLoopBridge.From((_, _) => new EchoChatClient()));
        Assert.True(session.Available);
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PersistFailed += message => failed.TrySetResult(message);

        AtomicFile.BeforeMoveAttemptForTest = _ => throw new IOException("disk full");
        try
        {
            Assert.True(await session.SendAsync("写盘失败回合"));
            var message = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("历史写盘失败", message);
            Assert.Contains("disk full", message);
            Assert.Equal(message, session.LastPersistError);
            Assert.Contains(runtime.Rows.OfType<ErrorRow>(), row => row.Text == message);
        }
        finally
        {
            AtomicFile.BeforeMoveAttemptForTest = null;
        }

        // 队列不被失败卡死：后续回合正常落盘。
        Assert.True(await session.SendAsync("写盘恢复回合"));
        Assert.True(await WaitUntilAsync(() => store.LoadSnapshot().Turns.Count >= 2, 5_000),
            "后续写盘没有落盘");
        Assert.Contains(store.LoadSnapshot().Turns, turn => turn.Prompt == "写盘恢复回合");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    private sealed class HookUiDispatcher : IUiDispatcher
    {
        public SessionRuntime? Runtime { get; set; }
        public Action? WhenIdle { get; set; }

        public bool CheckAccess() => true;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) => action();

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            action();
            if (WhenIdle is { } hook && Runtime is { Busy: false })
            {
                WhenIdle = null;
                hook();
            }
            return Task.CompletedTask;
        }

        public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            action();

        public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            Task.FromResult(action());

        public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            action();
    }

    private sealed class GateChatClient : IChatClient
    {
        public int Calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")])
            {
                FinishReason = ChatFinishReason.Stop,
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) && serviceKey is null ? this : null;

        public void Dispose() { }
    }

    private sealed class BlockingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromCanceled<ChatResponse>(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) && serviceKey is null ? this : null;

        public void Dispose() { }
    }

    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "答复")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("答复")])
            {
                FinishReason = ChatFinishReason.Stop,
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) && serviceKey is null ? this : null;

        public void Dispose() { }
    }
}
