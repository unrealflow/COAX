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

/// <summary>Super 表面的「新会话」：清空全局会话的对话，不换运行时、不落工作区。</summary>
public sealed class SuperagentNewConversationTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _storeRoot;

    public SuperagentNewConversationTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _workspace = Path.Combine(Path.GetTempPath(), "coax-superagent-new-ws-" + id);
        _storeRoot = Path.Combine(Path.GetTempPath(), "coax-superagent-new-store-" + id);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, true); } catch (Exception) { }
        try { Directory.Delete(_storeRoot, true); } catch (Exception) { }
    }

    private static SessionRuntime NewRuntime(IUiDispatcher ui) => new(ui)
    {
        LocalId = "super",
        IsSuperagent = true,
        StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
    };

    [Fact]
    public async Task StartNewConversation_Clears_Rows_History_Usage_And_Store()
    {
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns([
            new SuperagentTurn("旧问题", "旧回答",
                [new SuperagentStoredTool("read_file", "AGENTS.md 内容")], DateTimeOffset.UtcNow),
        ]);

        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var session = new SuperagentSession(runtime, ui, host, tools, store);
        session.Runtime.DraftText = "半句话";
        Assert.NotEmpty(runtime.Rows);

        Assert.True(await session.StartNewConversationAsync());

        Assert.Empty(runtime.Rows);
        Assert.Empty(runtime.ToolRows);
        Assert.Null(session.LastUserText);
        Assert.Null(runtime.TurnUsage);
        Assert.Equal("", runtime.DraftText);
        Assert.Equal("Ready", runtime.StatusPill);
        Assert.Empty(store.LoadTurns());

        // 重启后不得把上一段对话恢复回来。
        var restarted = NewRuntime(ui);
        _ = new SuperagentSession(restarted, ui, host, tools, store);
        Assert.Empty(restarted.Rows);
    }

    [Fact]
    public async Task New_Conversation_Is_Empty_And_Accepts_A_New_Turn()
    {
        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var model = new SuperagentModel("key-new", "新会话模型", "model-new", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => new EchoChatClient()));
        Assert.True(session.Available);

        Assert.True(await session.SendAsync("第一问"));
        Assert.True(await session.StartNewConversationAsync());
        Assert.Empty(runtime.Rows);

        Assert.True(await session.SendAsync("第二问"));
        Assert.Equal("第二问", session.LastUserText);
        Assert.Single(runtime.Rows.OfType<UserRow>());
        Assert.DoesNotContain(runtime.Rows, row => row is UserRow user && user.Text == "第一问");
        Assert.Single(runtime.Rows.OfType<AssistantRow>());
    }

    /// <summary>回合进行中点「新会话」：先取消在途回合，上一段的请求不得写进新对话。</summary>
    [Fact]
    public async Task New_Conversation_While_Busy_Cancels_And_Drops_The_Previous_Turn()
    {
        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var model = new SuperagentModel("key-busy", "阻塞模型", "model-busy", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var store = new SuperagentStore(_storeRoot);
        var session = new SuperagentSession(runtime, ui, host, tools, store,
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => new BlockingChatClient()));
        Assert.True(session.Available);

        var send = session.SendAsync("进行中");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!runtime.Busy && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(runtime.Busy, "回合应在等待模型响应时保持忙碌");

        Assert.True(await session.StartNewConversationAsync());
        Assert.True(await send.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(runtime.Busy);
        Assert.Empty(runtime.Rows);
        Assert.Null(session.LastUserText);
        Assert.Empty(store.LoadTurns());
    }

    /// <summary>每次调用回一条正文，覆盖「新会话后仍能正常收发」。</summary>
    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "答复")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("答复")])
            {
                FinishReason = ChatFinishReason.Stop,
            };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) ? this : null;

        public void Dispose() { }
    }

    /// <summary>阻塞到取消的聊天客户端：覆盖「回合进行中点新会话」。</summary>
    private sealed class BlockingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromCanceled<ChatResponse>(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) ? this : null;

        public void Dispose() { }
    }
}
