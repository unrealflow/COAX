using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// Super 对话框归档（新会话 / 载入历史前自动归档）与载入恢复：历史只属于 Super 自己的存储，
/// 不读写工作区会话。
/// </summary>
public sealed class SuperagentConversationArchiveTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _storeRoot;

    public SuperagentConversationArchiveTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _workspace = Path.Combine(Path.GetTempPath(), "coax-superagent-archive-ws-" + id);
        _storeRoot = Path.Combine(Path.GetTempPath(), "coax-superagent-archive-store-" + id);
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
        StandaloneByteBudget = SessionMemoryBudget.PerSessionReservedBytes,
    };

    [Fact]
    public void Archive_List_Load_Round_Trips_Text_Turns()
    {
        var store = new SuperagentStore(_storeRoot);
        var at = DateTimeOffset.UtcNow;
        var turn = new SuperagentTurn("第一问", "第一答", [new SuperagentStoredTool("read_file", "内容")], at,
            Segments: [new SuperagentSegment(SuperagentSegmentKind.Assistant, "第一答")],
            Images: [new SuperagentTurnImage("img-1.png", "image/png", 10, 1, 1)]);
        var id = store.ArchiveConversation([turn],
            [new SuperagentCompaction(at, "摘要", at, at, 100, 10, "m", 5)], "model-key");
        Assert.NotNull(id);

        var list = Assert.Single(store.ListConversations());
        Assert.Equal(id, list.Id);
        Assert.Equal("第一问", list.Title);
        Assert.Equal(1, list.TurnCount);
        Assert.Equal("model-key", list.Model);

        var snapshot = store.LoadConversation(id!);
        Assert.NotNull(snapshot);
        Assert.Equal("第一问", Assert.Single(snapshot!.Turns).Prompt);
        Assert.Equal("摘要", Assert.Single(snapshot.Compactions).Summary);
        // 归档不保留附图引用：侧车随当前会话轮转，跨归档引用会悬空。
        Assert.Null(snapshot.Turns[0].Images);
    }

    [Fact]
    public void Empty_Conversation_Is_Not_Archived()
    {
        var store = new SuperagentStore(_storeRoot);
        Assert.Null(store.ArchiveConversation([], [], null));
        Assert.Empty(store.ListConversations());
    }

    [Fact]
    public void Conversation_Id_Must_Stay_Inside_Archive_Directory()
    {
        var store = new SuperagentStore(_storeRoot);
        Assert.Null(store.LoadConversation("../session"));
        Assert.Null(store.LoadConversation("a/b"));
        Assert.Null(store.LoadConversation(""));
    }

    [Fact]
    public async Task StartNewConversation_Archives_Previous_Dialogue()
    {
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns([new SuperagentTurn("旧问题", "旧回答", [], DateTimeOffset.UtcNow)]);
        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var session = new SuperagentSession(runtime, ui, host, tools, store);

        Assert.True(await session.StartNewConversationAsync());

        Assert.Empty(store.LoadTurns());
        Assert.Empty(runtime.Rows);
        var archived = Assert.Single(store.ListConversations());
        Assert.Equal("旧问题", archived.Title);
    }

    [Fact]
    public async Task LoadConversation_Restores_Rows_And_Store()
    {
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns([new SuperagentTurn("旧问题", "旧回答", [], DateTimeOffset.UtcNow)]);
        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var session = new SuperagentSession(runtime, ui, host, tools, store);

        Assert.True(await session.StartNewConversationAsync());
        var archived = Assert.Single(store.ListConversations());
        Assert.Empty(runtime.Rows);

        Assert.True(await session.LoadConversationAsync(archived.Id));

        Assert.Contains(runtime.Rows, row => row is UserRow user && user.Text == "旧问题");
        Assert.Contains(runtime.Rows, row => row is AssistantRow assistant && assistant.Text == "旧回答");
        Assert.Equal("旧问题", session.LastUserText);
        Assert.Single(store.LoadTurns());
        // 载入前的空对话不产生新归档。
        Assert.Single(store.ListConversations());
    }

    [Fact]
    public async Task LoadConversation_Missing_Id_Keeps_Current_Dialogue()
    {
        var store = new SuperagentStore(_storeRoot);
        store.SaveTurns([new SuperagentTurn("当前问题", "当前回答", [], DateTimeOffset.UtcNow)]);
        var ui = new SynchronousUiDispatcher();
        var runtime = NewRuntime(ui);
        var host = new FakeSuperagentToolHost(_workspace);
        var tools = new SuperagentTools(host, new CoaxCommandRegistry(ui));
        var session = new SuperagentSession(runtime, ui, host, tools, store);

        Assert.False(await session.LoadConversationAsync("missing-id"));
        Assert.Equal("当前问题", session.LastUserText);
        Assert.Contains(runtime.Rows, row => row is UserRow user && user.Text == "当前问题");
        Assert.Empty(store.ListConversations());
    }
}
