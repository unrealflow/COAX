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
[Collection("SuperagentHostProcess")]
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
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => new BlockingChatClient()));

        Assert.True(session.Available);
        Assert.Equal("显示名一", session.ModelName);
    }

    /// <summary>Super agent 只走独立进程：IPC 客户端装配失败（exe 缺失）时会话不可用，发送给出明确原因。</summary>
    [Fact]
    public async Task Missing_Host_Marks_Session_Unavailable_And_Explains_Why()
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
        var model = new SuperagentModel("key-host", "缺进程模型", "model-host", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        SuperagentHostProcess.ResolveExePathOverride = () => null;
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model]);

        Assert.False(await session.SendAsync("你好"));
        Assert.False(session.Available);
        Assert.True(session.HostMissing);
        Assert.Contains("Coax.SuperAgent.exe", session.HostError);
        Assert.Contains(runtime.Rows, row => row is SystemRow system &&
            system.Text.Contains("必须通过独立进程"));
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
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => new BlockingChatClient()));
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

    [Fact]
    public async Task Turn_Usage_Comes_From_Streamed_UsageContent()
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
        var model = new SuperagentModel("key-usage", "用量模型", "model-usage", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var client = new UsageChatClient();
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => client));
        Assert.True(session.Available);

        Assert.True(await session.SendAsync("第一问"));
        var first = runtime.TurnUsage;
        Assert.NotNull(first);
        // Anthropic：input_tokens 不含缓存读写，上下文用量 = 输入 + 缓存读取 + 缓存创建。
        Assert.Equal("用量模型", first!.ModelId);
        Assert.Equal(160, first.InputTokens);
        Assert.Equal(20, first.OutputTokens);
        // 上下文口径：环的分子 = 最后一次调用的 prompt（120+30+10 = 160），不含输出。
        Assert.Equal(160, first.TotalTokens);
        Assert.Equal(30, first.CachedReadTokens);
        Assert.Equal(1, first.Session!.ModelCalls);
        Assert.Equal(1, first.Session.NumTurns);
        Assert.Equal(1500, first.Session.ApiDurationMs);
        Assert.Equal(160, first.Session.ModelUsage!["用量模型"].InputTokens);

        Assert.True(await session.SendAsync("第二问"));
        var second = runtime.TurnUsage;
        Assert.Equal(160, second!.TotalTokens); // 第二回合的环取本回合最后一次 prompt，不含输出
        Assert.Equal(2, second.Session!.ModelCalls);
        Assert.Equal(2, second.Session.NumTurns);
        Assert.Equal(360, second.Session.TotalTokens); // 会话累计按回合累加：两回合 (160+20) × 2
        Assert.Equal(40, second.Session.OutputTokens);
    }

    [Fact]
    public void Tool_Loop_Context_Uses_The_Last_Prompt_Not_The_Cumulative_Input()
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
        var model = new SuperagentModel("key-loop", "用量模型", "model-loop", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model]);

        // 一次调用 prompt=20k / output=1k：环的分子是 20k，不是 21k。
        session.ProbeFeedToolLoop(calls: 1, prompt: 20_000, output: 1_000);
        var single = session.ProbeUsageSnapshot;
        Assert.Equal(20_000, single.LastPrompt);
        Assert.Equal(20_000, single.Context);
        Assert.Equal(20_000L, runtime.TurnUsage!.TotalTokens!.Value);

        // 同一回合 5 次调用各 20k：上下文仍是最后一次的 20k；成本输入才是累加和 100k。
        session.ProbeFeedToolLoop(calls: 5, prompt: 20_000, output: 1_000);
        var loop = session.ProbeUsageSnapshot;
        Assert.Equal(5, loop.Calls);
        Assert.Equal(100_000, loop.Input);
        Assert.Equal(20_000, loop.LastPrompt);
        Assert.Equal(20_000, loop.Context);
        Assert.Equal(20_000L, runtime.TurnUsage!.TotalTokens!.Value);
        Assert.Equal(100_000L, runtime.TurnUsage!.InputTokens!.Value);
        Assert.Equal(5_000L, runtime.TurnUsage!.OutputTokens!.Value);
        // 会话累计仍是成本口径：本回合两次喂数（1 + 5 次调用）都累加。
        Assert.Equal(6, runtime.TurnUsage!.Session!.ModelCalls);
    }

    [Fact]
    public void Compaction_Threshold_Uses_Context_Not_Cumulative_Input()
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
        var model = new SuperagentModel("key-threshold", "用量模型", "model-threshold", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model]);

        // 输入预算 128k：5 次调用各 20k → 累计输入 100k（>70%），真实上下文 20k（<30%）。
        session.ProbeFeedToolLoop(calls: 5, prompt: 20_000, output: 1_000);
        var usage = session.ProbeUsageSnapshot;
        const int budget = 128_000;
        Assert.True(usage.Input >= budget * 0.7);
        Assert.True(usage.Context!.Value < budget * 0.3);
        Assert.False(SuperagentSession.ShouldScheduleCompaction(usage.Context!.Value, budget, turnCount: 8));

        // 上下文到 70% 才调度；可压缩回合不足（保留 2 + 至少 4）同样不调度。
        Assert.True(SuperagentSession.ShouldScheduleCompaction(100_000, budget, turnCount: 8));
        Assert.True(SuperagentSession.ShouldScheduleCompaction(100_000, budget, turnCount: 6));
        Assert.False(SuperagentSession.ShouldScheduleCompaction(100_000, budget, turnCount: 5));
    }

    [Fact]
    public async Task Tool_Loop_Emits_One_Usage_Per_Client_Call()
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
        var model = new SuperagentModel("key-maf-loop", "用量模型", "model-maf-loop", "http://127.0.0.1:1",
            "sk-test", null, 800_000, 8_192,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var client = new ToolCallingUsageChatClient(prompt1: 500_000, prompt2: 520_000);
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => client));

        Assert.True(await session.SendAsync("看看工作区"));

        var snapshot = session.ProbeUsageSnapshot;
        // MAF 的工具循环里每个客户端调用只上报一次 usage：不能额外把「整轮汇总」当第四次调用塞进来。
        Assert.Equal(2, client.Calls);
        Assert.Equal(2, snapshot.Calls);
        Assert.Equal(1_020_000, snapshot.Input);
        Assert.Equal(520_000, snapshot.LastPrompt);
        Assert.Equal(520_000L, runtime.TurnUsage!.TotalTokens!.Value);
        Assert.Contains(runtime.Rows.OfType<ToolRow>(), row => row.Name == "list_workspaces");
    }

    [Fact]
    public async Task Turn_Usage_Restores_From_Store()
    {
        var ui = new SynchronousUiDispatcher();
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var model = new SuperagentModel("key-restore", "用量模型", "model-usage", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var store = new SuperagentStore(_storeRoot);
        var firstRuntime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var session = new SuperagentSession(firstRuntime, ui, host, tools, store,
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => new UsageChatClient()));
        Assert.True(await session.SendAsync("落盘用量"));

        // RecordTurn 异步写盘：等 session.json 出现 usage 字段。
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(store.SessionPath) &&
                File.ReadAllText(store.SessionPath).Contains("\"usage\"", StringComparison.Ordinal))
                break;
            await Task.Delay(20);
        }

        var runtime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var restored = new SuperagentSession(runtime, ui, host, tools, store,
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => new UsageChatClient()));
        _ = restored;
        Assert.NotNull(runtime.TurnUsage);
        Assert.Equal(160, runtime.TurnUsage!.TotalTokens); // 上下文口径随回合落盘恢复（不含输出）
        Assert.Equal(180, runtime.TurnUsage.Session!.TotalTokens);
        Assert.Equal(1, runtime.TurnUsage.Session.ModelCalls);
        Assert.Equal(1, runtime.TurnUsage.Session.NumTurns);
        Assert.Equal(1500, runtime.TurnUsage.Session.ApiDurationMs);
    }

    [Fact]
    public void Legacy_Persisted_Usage_Does_Not_Show_Cumulative_Cost_In_The_Ring()
    {
        // 修复前落盘：Total = 输入累加和 + 输出（105,000 > 100,000），最后一次 prompt 已丢失。
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns([
            new SuperagentTurn("旧问题", "旧回答", [], DateTimeOffset.UtcNow,
                Usage: new ContextUsage("旧模型", 100_000, 5_000, 105_000, null, null, null)),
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

        Assert.NotNull(runtime.TurnUsage);
        // 上下文未知：环按 0% 处理，不拿旧累加和冒充。
        Assert.Null(runtime.TurnUsage!.TotalTokens);
        Assert.Null(ContextBudget.ContextTokens(runtime.TurnUsage));
        // 会话累计仍是成本口径。
        Assert.Equal(105_000, runtime.TurnUsage.Session!.TotalTokens);
        Assert.Equal(100_000, runtime.TurnUsage.Session.InputTokens);
    }

    [Fact]
    public async Task Later_Turns_Send_Only_New_Messages_And_A_Stable_System_Prompt()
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
        var model = new SuperagentModel("key-delta", "增量模型", "model-delta", "http://127.0.0.1:1",
            "sk-test", null, 100_000, 1_000,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var client = new RecordingChatClient();
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => client));
        Assert.True(session.Available);

        Assert.True(await session.SendAsync("第一问"));
        Assert.True(await session.SendAsync("第二问"));

        Assert.Equal(2, client.Requests.Count);
        var first = client.Requests[0];
        var second = client.Requests[1];

        // system 只在播种轮出现一次；第二轮由 MAF 历史前置，不能整段重放。
        var firstSystem = Assert.Single(first, message => message.Role == ChatRole.System);
        var secondSystem = Assert.Single(second, message => message.Role == ChatRole.System);
        Assert.Equal(firstSystem.Text, secondSystem.Text);
        // 工作区清单属于实时环境快照，不得混进 system，否则每轮前缀都会变化。
        Assert.DoesNotContain("工作区清单", secondSystem.Text);

        // 第二轮 = 一次历史 + 新消息；历史正文不得被再送一遍。
        var firstUser = Assert.Single(first, message => message.Role == ChatRole.User);
        Assert.StartsWith("第一问", firstUser.Text);
        var secondUsers = second.Where(message => message.Role == ChatRole.User)
            .Select(message => message.Text).ToArray();
        Assert.Equal(2, secondUsers.Length);
        Assert.StartsWith("第一问", secondUsers[0]);
        Assert.Equal("第二问", secondUsers[1]);
        Assert.Single(second, message => message.Role == ChatRole.Assistant);
    }

    [Fact]
    public async Task Restored_Session_Keeps_The_System_Prompt_Once()
    {
        var ui = new SynchronousUiDispatcher();
        var store = new SuperagentStore(_storeRoot);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var model = new SuperagentModel("key-restore-delta", "恢复模型", "model-restore-delta",
            "http://127.0.0.1:1", "sk-test", null, 100_000, 1_000,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var firstRuntime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var firstClient = new RecordingChatClient();
        var first = new SuperagentSession(firstRuntime, ui, host, tools, store,
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => firstClient));
        Assert.True(await first.SendAsync("重启前的问题"));

        // agent session 异步落盘：等非空 JSON 出现后再恢复。
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(store.SessionPath) &&
                File.ReadAllText(store.SessionPath).Contains("\"agentSession\":\"", StringComparison.Ordinal))
                break;
            await Task.Delay(20);
        }

        var secondRuntime = new SessionRuntime(ui)
        {
            LocalId = "super",
            IsSuperagent = true,
            StandaloneByteBudget = Coax.Acp.SessionMemoryBudget.PerSessionReservedBytes,
        };
        var secondClient = new RecordingChatClient();
        var second = new SuperagentSession(secondRuntime, ui, host, tools, store,
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => secondClient));
        Assert.True(await second.SendAsync("重启后的问题"));

        // 恢复后走增量路径，system 必须来自持久化的历史且只出现一次。
        var request = Assert.Single(secondClient.Requests);
        var system = Assert.Single(request, message => message.Role == ChatRole.System);
        Assert.Contains("Super agent", system.Text);
        Assert.DoesNotContain("工作区清单", system.Text);
        Assert.StartsWith("重启后的问题", request.Last(message => message.Role == ChatRole.User).Text);
    }

    [Fact]
    public async Task Image_Attachment_Is_Sent_As_DataContent_And_Persisted_With_The_Turn()
    {
        var png = TinyPng();
        var path = Path.Combine(_workspace, "shot.png");
        await File.WriteAllBytesAsync(path, png);
        var image = new ImageAttachment(path, "image/png", Convert.ToBase64String(png), png.LongLength)
        {
            PixelWidth = 1,
            PixelHeight = 1,
        };
        var store = new SuperagentStore(_storeRoot);
        var (session, runtime, client) = CreateRecordingSession("key-image-a", store);

        Assert.True(await session.SendAsync("看图", [image]));

        // 用户行回显缩略图，但 base64 不进行对象。
        var user = Assert.Single(runtime.Rows.OfType<UserRow>());
        Assert.Single(user.Images);
        Assert.Equal("", user.Images[0].Base64);

        // 模型请求里是文本 + DataContent（Anthropic 适配器再映射成 image 块）。
        var request = Assert.Single(client.Requests);
        var contents = Assert.Single(request, message => message.Role == ChatRole.User).Contents;
        var data = Assert.Single(contents.OfType<DataContent>());
        Assert.Equal("image/png", data.MediaType);
        Assert.Equal(png, data.Data.ToArray());

        // 落盘：回合带引用，字节在侧车目录。
        await WaitForPersistedImagesAsync(store);
        var turn = Assert.Single(store.LoadSnapshot().Turns);
        var stored = Assert.Single(turn.Images!);
        Assert.True(File.Exists(store.Images.Resolve(stored)));
        Assert.Equal(png, store.Images.Read(stored));
    }

    [Fact]
    public async Task Restored_Image_Turn_Shows_Thumbnail_And_Replays_The_Image()
    {
        var png = TinyPng();
        var path = Path.Combine(_workspace, "shot-restore.png");
        await File.WriteAllBytesAsync(path, png);
        var image = new ImageAttachment(path, "image/png", Convert.ToBase64String(png), png.LongLength)
        {
            PixelWidth = 1,
            PixelHeight = 1,
        };
        var store = new SuperagentStore(_storeRoot);
        var (first, _, _) = CreateRecordingSession("key-image-b1", store);
        Assert.True(await first.SendAsync("看图", [image]));
        await WaitForPersistedImagesAsync(store);

        // 换模型 Key 恢复：_sessionNeedsSeed 为 true，历史整段重放，图片按侧车引用回读。
        var (restored, runtime, client) = CreateRecordingSession("key-image-b2", store);
        var user = Assert.Single(runtime.Rows.OfType<UserRow>());
        Assert.Single(user.Images);

        Assert.True(await restored.SendAsync("继续"));
        var replay = Assert.Single(client.Requests);
        var data = replay.Where(message => message.Role == ChatRole.User)
            .SelectMany(message => message.Contents)
            .OfType<DataContent>()
            .ToList();
        Assert.Single(data);
        Assert.Equal(png, data[0].Data.ToArray());
    }

    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    private (SuperagentSession Session, SessionRuntime Runtime, RecordingChatClient Client) CreateRecordingSession(
        string key, SuperagentStore store)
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
        var model = new SuperagentModel(key, "图像模型", "model-image", "http://127.0.0.1:1",
            "sk-test", null, 100_000, 1_000,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var client = new RecordingChatClient();
        var session = new SuperagentSession(runtime, ui, host, tools, store,
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => client));
        return (session, runtime, client);
    }

    private static async Task WaitForPersistedImagesAsync(SuperagentStore store)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(store.SessionPath) &&
                File.ReadAllText(store.SessionPath).Contains("\"images\"", StringComparison.Ordinal))
                return;
            await Task.Delay(20);
        }
    }

    /// <summary>每次调用都回一条正文 + usage：覆盖 MAF 把 UsageContent 随 update 透传的链路。</summary>
    private sealed class UsageChatClient : IChatClient
    {
        private static readonly ChatClientMetadata Metadata = new("usage");
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "答复")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _calls++;
            var counts = new AdditionalPropertiesDictionary<long>
            {
                ["cache_creation_input_tokens"] = 10,
                ["api_duration_ms"] = 1500,
            };
            var contents = new List<AIContent>
            {
                new TextContent("答复" + _calls),
                new UsageContent(new UsageDetails
                {
                    InputTokenCount = 120,
                    OutputTokenCount = 20,
                    TotalTokenCount = 140,
                    CachedInputTokenCount = 30,
                    AdditionalCounts = counts,
                }),
            };
            yield return new ChatResponseUpdate(ChatRole.Assistant, contents)
            {
                FinishReason = ChatFinishReason.Stop,
            };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) ? this
            : serviceType == typeof(ChatClientMetadata) ? Metadata
            : null;

        public void Dispose() { }
    }

    [Fact]
    public async Task Reasoning_Streams_Before_The_Turn_Ends()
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
        var model = new SuperagentModel("key-stream", "流式模型", "model-stream", "http://127.0.0.1:1",
            "sk-test", null, 1000, 100,
            new Dictionary<string, string>(), new Dictionary<string, string>(), SuperagentModel.SourceGrok);
        var session = new SuperagentSession(runtime, ui, host, tools, new SuperagentStore(_storeRoot),
            catalog: () => [model], transport: SuperagentLoopBridge.From((_, _) => new SlowReasoningChatClient()));
        Assert.True(session.Available);

        var send = session.SendAsync("想一想");
        ThoughtRow? thought = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            thought = runtime.Rows.OfType<ThoughtRow>().FirstOrDefault();
            if (thought is { Text.Length: > 0 }) break;
            await Task.Delay(5);
        }

        // 第一个思考分片到达时回合仍在进行：证明不是收尾后一次性投影。
        Assert.NotNull(thought);
        Assert.True(runtime.Busy, "思考分片到达时回合应仍在进行");
        Assert.Equal("先看", thought!.Text);
        Assert.True(thought!.IsRunning);

        Assert.True(await send.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("先看 a.txt", thought.Text);
        Assert.False(thought.IsRunning);
        Assert.Single(runtime.Rows.OfType<ThoughtRow>());
        var assistant = Assert.Single(runtime.Rows.OfType<AssistantRow>());
        Assert.Equal("结论", assistant.Text);
    }

    [Fact]
    public void Restores_Ordered_Segments_Including_Thought()
    {
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns([
            new SuperagentTurn("旧问题", "最终答复", [], DateTimeOffset.UtcNow, Segments:
            [
                new SuperagentSegment(SuperagentSegmentKind.Thought, "第一段思考"),
                new SuperagentSegment(SuperagentSegmentKind.Tool, "工具输出", "read_file"),
                new SuperagentSegment(SuperagentSegmentKind.Thought, "第二段思考"),
                new SuperagentSegment(SuperagentSegmentKind.Assistant, "最终答复"),
            ]),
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

        var sequence = runtime.Rows.Select(row => row switch
        {
            UserRow user => "user:" + user.Text,
            ThoughtRow thought => "thought:" + thought.Text,
            ToolRow tool => "tool:" + tool.Name + ":" + tool.Status,
            AssistantRow assistant => "assistant:" + assistant.Text,
            _ => "other",
        }).ToList();

        // 思考 / 工具 / 正文按落盘顺序回放，正文不再单独重复一次。
        Assert.Equal(new[]
        {
            "user:旧问题",
            "thought:第一段思考",
            "tool:read_file:completed",
            "thought:第二段思考",
            "assistant:最终答复",
        }, sequence);
    }

    /// <summary>
    /// 工具循环：第一次调用回 `list_workspaces` 工具调用 + usage，第二次带上工具结果回正文 + usage。
    /// 用来观察 MAF 一回合内每个客户端调用各自上报一次 usage 的序列。
    /// </summary>
    private sealed class ToolCallingUsageChatClient : IChatClient
    {
        private static readonly ChatClientMetadata Metadata = new("tool-loop-usage");
        private readonly long _prompt1;
        private readonly long _prompt2;

        public ToolCallingUsageChatClient(long prompt1, long prompt2)
        {
            _prompt1 = prompt1;
            _prompt2 = prompt2;
        }

        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("call-1", "list_workspaces",
                        new Dictionary<string, object?>()),
                    new UsageContent(new UsageDetails
                    {
                        InputTokenCount = _prompt1,
                        OutputTokenCount = 100,
                        TotalTokenCount = _prompt1 + 100,
                    }),
                ])
                {
                    FinishReason = ChatFinishReason.ToolCalls,
                };
                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant,
            [
                new TextContent("工作区已列出"),
                new UsageContent(new UsageDetails
                {
                    InputTokenCount = _prompt2,
                    OutputTokenCount = 50,
                    TotalTokenCount = _prompt2 + 50,
                }),
            ])
            {
                FinishReason = ChatFinishReason.Stop,
            };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) ? this
            : serviceType == typeof(ChatClientMetadata) ? Metadata
            : null;

        public void Dispose() { }
    }

    /// <summary>先交一段思考、停顿后再续写并给出正文 / 用量：覆盖增量可见性。</summary>
    private sealed class SlowReasoningChatClient : IChatClient
    {
        private static readonly ChatClientMetadata Metadata = new("slow-reasoning");

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("先看")]);
            await Task.Delay(250, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(" a.txt")]);
            await Task.Delay(20, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("结论")]);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails
            {
                InputTokenCount = 10,
                OutputTokenCount = 2,
                TotalTokenCount = 12,
            })]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) ? this
            : serviceType == typeof(ChatClientMetadata) ? Metadata
            : null;

        public void Dispose() { }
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

    /// <summary>记录每次调用实际收到的消息：断言历史只前置一次、system 与正文不重复。</summary>
    private sealed class RecordingChatClient : IChatClient
    {
        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "答复")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("答复")])
            {
                FinishReason = ChatFinishReason.Stop,
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IChatClient) ? this : null;

        public void Dispose() { }
    }
}
