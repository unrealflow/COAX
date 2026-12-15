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

/// <summary><see cref="SuperagentSession"/>：启动时把本地回合恢复成会话行（行模型与 Chat 共用）。</summary>
public sealed class SuperagentSessionTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _storeRoot;

    public SuperagentSessionTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _workspace = Path.Combine(Path.GetTempPath(), "coax-superagent-session-ws-" + id);
        _storeRoot = Path.Combine(Path.GetTempPath(), "coax-superagent-session-store-" + id);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, true); } catch (Exception) { }
        try { Directory.Delete(_storeRoot, true); } catch (Exception) { }
    }

    [Fact]
    public void Restores_Persisted_Turns_Into_Rows()
    {
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns([
            new SuperagentTurn("旧问题", "旧回答",
                [new SuperagentStoredTool("read_file", "AGENTS.md 内容")], DateTimeOffset.UtcNow),
        ]);

        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var session = new SuperagentSession(runtime, ui, host, tools, store);

        var user = Assert.Single(runtime.Rows.OfType<UserRow>());
        Assert.Equal("旧问题", user.Text);
        var tool = Assert.Single(runtime.Rows.OfType<ToolRow>());
        Assert.Equal("read_file", tool.Name);
        Assert.Equal("completed", tool.Status);
        var assistant = Assert.Single(runtime.Rows.OfType<AssistantRow>());
        Assert.Equal("旧回答", assistant.Text);
        Assert.Equal("旧问题", session.LastUserText);
        Assert.Same(runtime, session.Runtime);
        Assert.False(runtime.Busy);
    }

    [Fact]
    public void Auto_Continue_Turns_Restore_As_System_Rows()
    {
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns([
            new SuperagentTurn("用户问题", "旧回答",
                [new SuperagentStoredTool("read_file", "A")], DateTimeOffset.UtcNow.AddMinutes(-2)),
            new SuperagentTurn("[自动处理] 收到派发会话的结果回报", "自动回答",
                [new SuperagentStoredTool("grep", "B")], DateTimeOffset.UtcNow.AddMinutes(-1), Auto: true),
        ]);

        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        _ = new SuperagentSession(runtime, ui, host, tools, store);

        // 自动继续轮不得伪装成用户消息；工具行 id 跨回合唯一。
        var user = Assert.Single(runtime.Rows.OfType<UserRow>());
        Assert.Equal("用户问题", user.Text);
        var system = Assert.Single(runtime.Rows.OfType<SystemRow>());
        Assert.Contains("自动处理", system.Text);
        var toolIds = runtime.Rows.OfType<ToolRow>().Select(r => r.CallId).ToList();
        Assert.Equal(2, toolIds.Count);
        Assert.Equal(2, toolIds.Distinct().Count());
    }

    [Fact]
    public async Task User_Turn_Resets_AutoContinue_Chain_And_Auto_Turn_Does_Not()
    {
        var store = new SuperagentStore(_storeRoot);
        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var chain = new SuperagentAutoContinue();
        // 注入空模型目录：走「模型未配置」分支，不装配 agent、不发网络请求。
        var session = new SuperagentSession(runtime, ui, host, tools, store,
            onUserMessage: chain.OnUserMessage, catalog: () => []);
        Assert.False(session.Available);

        Assert.Equal(1, chain.TryBegin());
        Assert.Equal(2, chain.TryBegin());
        Assert.Equal(3, chain.TryBegin());
        Assert.False(chain.CanRun);

        await session.SendAsync("用户消息");
        Assert.True(chain.CanRun);
        Assert.Equal("用户消息", session.LastUserText);
        Assert.Equal(1, chain.TryBegin());

        chain.TryBegin();
        chain.TryBegin();
        Assert.False(chain.CanRun);
        Assert.False(await session.SendAsync("自动处理", autoContinue: true));
        // 自动继续轮不得覆盖「最近真实用户消息」（create_session 复制护栏读它）。
        Assert.Equal("用户消息", session.LastUserText);
        Assert.False(chain.CanRun);
    }

    [Fact]
    public void RefreshModel_Reads_Injected_Catalog()
    {
        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var model = new SuperagentModel("key-1", "显示名一", "model-1", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model]);

        Assert.True(session.Available);
        Assert.Equal("显示名一", session.ModelName);
    }

    [Fact]
    public async Task Stop_Cancels_The_InFlight_Turn()
    {
        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var model = new SuperagentModel("key-2", "显示名二", "model-2", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model], clientFactory: _ => new BlockingChatClient());
        Assert.True(session.Available);

        var send = session.SendAsync("你好");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!runtime.Busy && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(runtime.Busy, "回合应在等待模型响应时保持忙碌");

        // 停止键：取消在途回合，会话自己落一条系统提示并收尾。
        session.Cancel();
        Assert.True(await send.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(runtime.Busy);
        Assert.Contains(runtime.Rows.OfType<SystemRow>(), row => row.Text.Contains("已取消当前回合"));
    }

    /// <summary>阻塞到取消的聊天客户端：覆盖发送 / 停止键取消的完整回合生命周期（不触网）。</summary>
    private sealed class BlockingChatClient : IChatClient
    {
        private static readonly ChatClientMetadata Metadata = new("blocking");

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
            serviceType == typeof(IChatClient) ? this
            : serviceType == typeof(ChatClientMetadata) ? Metadata
            : null;

        public void Dispose() { }
    }
}
