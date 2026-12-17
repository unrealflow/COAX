using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// P1 收尾命令的登记表契约：命令存在、参数形状正确、校验先于 handler。
/// 窗口行为（hunk / 自动驾驶开关）由真实宿主探针覆盖，这里只防「登记了但参数口径漂移」。
/// </summary>
public sealed class SuperagentCommandSurfaceTests : IDisposable
{
    private readonly string _root;

    public SuperagentCommandSurfaceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-surface-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    [Fact]
    public void P1_Residual_Commands_Are_Registered()
    {
        var registry = Registry(out _);
        foreach (var name in new[]
                 {
                     "session.search", "chat.accept-hunk", "chat.reject-hunk",
                     "chat.clear-selection", "todo.autopilot", "automation.refresh",
                     "workflow.validate",
                 })
            Assert.True(registry.Contains(name), name);
    }

    [Fact]
    public async Task Session_Search_Requires_Query_And_Rejects_Unknown_Params()
    {
        var registry = Registry(out _);
        var missing = await registry.ExecuteAsync("session.search", new JsonObject(), approved: false,
            CancellationToken.None);
        Assert.False(missing.Ok);
        Assert.Equal("MISSING_PARAM: query", missing.Error);

        var unknown = await registry.ExecuteAsync("session.search",
            new JsonObject { ["query"] = "ab", ["extra"] = 1 }, approved: false, CancellationToken.None);
        Assert.Equal("UNKNOWN_PARAM: extra", unknown.Error);

        var wrongType = await registry.ExecuteAsync("session.search",
            new JsonObject { ["query"] = 42 }, approved: false, CancellationToken.None);
        Assert.Equal("INVALID_PARAM: query (string)", wrongType.Error);
    }

    [Fact]
    public async Task Hunk_Commands_Validate_Index_Type()
    {
        var registry = Registry(out _);
        foreach (var name in new[] { "chat.accept-hunk", "chat.reject-hunk" })
        {
            var result = await registry.ExecuteAsync(name, new JsonObject { ["index"] = "first" },
                approved: false, CancellationToken.None);
            Assert.False(result.Ok);
            Assert.Equal("INVALID_PARAM: index (int)", result.Error);
        }
    }

    [Fact]
    public async Task Toggle_And_Refresh_Contracts()
    {
        var registry = Registry(out _);
        var missing = await registry.ExecuteAsync("todo.autopilot", new JsonObject(), approved: false,
            CancellationToken.None);
        Assert.Equal("MISSING_PARAM: enabled", missing.Error);

        var bad = await registry.ExecuteAsync("todo.autopilot", new JsonObject { ["enabled"] = "yes" },
            approved: false, CancellationToken.None);
        Assert.Equal("INVALID_PARAM: enabled (bool)", bad.Error);

        var extra = await registry.ExecuteAsync("automation.refresh", new JsonObject { ["extra"] = true },
            approved: false, CancellationToken.None);
        Assert.Equal("UNKNOWN_PARAM: extra", extra.Error);

        var selection = await registry.ExecuteAsync("chat.clear-selection", new JsonObject { ["extra"] = 1 },
            approved: false, CancellationToken.None);
        Assert.Equal("UNKNOWN_PARAM: extra", selection.Error);
    }

    [Fact]
    public async Task Todo_Delete_Stays_Reachable_For_Done_Items()
    {
        var registry = Registry(out var host);
        var descriptor = Assert.Single(registry.Describe("todo"), entry => entry.Name == "todo.delete");
        Assert.True(descriptor.Destructive);
        Assert.Contains("已完成", descriptor.Description);

        var seen = new List<string>();
        host.TodoDeleteHandler = (workspace, id) =>
        {
            seen.Add(workspace + "/" + id);
            return SuperagentOutcome.Ok(new JsonObject { ["id"] = id, ["deleted"] = true });
        };
        var result = await registry.ExecuteAsync("todo.delete",
            new JsonObject { ["workspace"] = "ws", ["id"] = "t-done" }, approved: false, CancellationToken.None);
        Assert.True(result.Ok);
        Assert.Equal(["ws/t-done"], seen);
    }

    private CoaxCommandRegistry Registry(out NotFoundCommandHost host)
    {
        host = new NotFoundCommandHost();
        var registry = new CoaxCommandRegistry(new SynchronousUiDispatcher());
        CoaxCommandRegistry.RegisterSuperagentP0(registry, new FakeSuperagentToolHost(_root));
        CoaxCommandRegistry.RegisterSuperagentP1(registry, host);
        return registry;
    }

    /// <summary>只用于参数校验：任何 handler 被真正调用都说明测试写错了。</summary>
    private sealed class NotFoundCommandHost : ISuperagentCommandHost
    {
        public IUiDispatcher Ui { get; } = new SynchronousUiDispatcher();

        private static Task<SuperagentOutcome> Async() => throw new NotSupportedException("handler must not run");
        private static SuperagentOutcome Sync() => throw new NotSupportedException("handler must not run");

        public Task<SuperagentOutcome> CompactContextAsync(CancellationToken ct) => Async();
        public Task<SuperagentOutcome> SessionActivateAsync(string workspace, string sessionId, bool replay) => Async();
        public Task<SuperagentOutcome> SessionCloseAsync(string? workspace, string sessionId) => Async();
        public Task<SuperagentOutcome> SessionRenameAsync(string workspace, string sessionId, string title) => Async();
        public Task<SuperagentOutcome> SessionSetPinnedAsync(string? workspace, string sessionId, bool? pinned) => Async();
        public Task<SuperagentOutcome> SessionDeleteAsync(string workspace, string sessionId) => Async();
        public Task<SuperagentOutcome> SessionRestoreAsync(string workspace, string sessionId, bool replay) => Async();
        public Task<SuperagentOutcome> SessionSearchAsync(string query, string? workspace, int limit) => Async();
        public SuperagentOutcome AutomationRefresh() => Sync();
        public SuperagentOutcome AutomationGet(string id, string? workspace) => Sync();
        public Task<SuperagentOutcome> AutomationLogsAsync(string id, string? workspace, int limit) => Async();
        public SuperagentOutcome ConfigRead(string target) => Sync();
        public Task<SuperagentOutcome> AutomationEditAsync(SuperagentAutomationEdit edit) => Async();
        public Task<SuperagentOutcome> AutomationDeleteAsync(string id, string? workspace) => Async();
        public Task<SuperagentOutcome> AutomationSetEnabledAsync(string id, string? workspace, bool enabled) => Async();
        public Task<SuperagentOutcome> AutomationRunAsync(string id, string? workspace) => Async();
        public Task<SuperagentOutcome> AutomationValidateAsync(string? id, string? workspace, string? name,
            string? prompt, string? cron, string? scheduleKind) => Async();
        public SuperagentOutcome NotificationChannelsList() => Sync();
        public SuperagentOutcome NotificationChannelUpsert(string name, string? domain, string? webhook,
            string? signSecret, string? chatId, string? appId, string? appSecret, bool? enabled) => Sync();
        public SuperagentOutcome NotificationChannelDelete(string name) => Sync();
        public Task<SuperagentOutcome> NotificationChannelTestAsync(string name) => Async();
        public SuperagentOutcome WorkflowList(string? workspace, string? storage, string? filter) => Sync();
        public Task<SuperagentOutcome> WorkflowRunAsync(string? workspace, string name, string? input) => Async();
        public Task<SuperagentOutcome> WorkflowWaitAsync(string? workspace, string name, int timeoutMs) => Async();
        public SuperagentOutcome WorkflowStop(string? workspace, string name) => Sync();
        public SuperagentOutcome WorkflowCreate(string? workspace, string name, string? storage) => Sync();
        public SuperagentOutcome WorkflowImport(string? workspace, string path) => Sync();
        public SuperagentOutcome WorkflowExport(string? workspace, string name) => Sync();
        public SuperagentOutcome WorkflowRename(string? workspace, string name, string newName) => Sync();
        public SuperagentOutcome WorkflowDelete(string? workspace, string name) => Sync();
        public SuperagentOutcome WorkflowValidate(string? workspace, string name, bool deep) => Sync();
        public SuperagentOutcome TodoEdit(string workspace, string id, string? title, string? body,
            string? acceptance, string? checksJson, int? order) => Sync();
        public SuperagentOutcome TodoGet(string workspace, string id) => Sync();
        public Task<SuperagentOutcome> TodoCompleteAsync(string workspace, string id, string? summary,
            CancellationToken ct) => Async();
        public SuperagentOutcome TodoDelete(string workspace, string id) =>
            TodoDeleteHandler is { } handler ? handler(workspace, id) : Sync();
        /// <summary>只为命令面测试：默认任何 handler 调用都视为测试写错。</summary>
        public Func<string, string, SuperagentOutcome>? TodoDeleteHandler { get; set; }
        public SuperagentOutcome TodoPause(string workspace, string id, string? reason) => Sync();
        public SuperagentOutcome TodoResume(string workspace, string id) => Sync();
        public SuperagentOutcome TodoCancel(string workspace, string id) => Sync();
        public SuperagentOutcome TodoMove(string workspace, string id, string direction, int steps) => Sync();
        public SuperagentOutcome TodoOpen(string? workspace) => Sync();
        public SuperagentOutcome ChatEdit(string? text, string? target) => Sync();
        public Task<SuperagentOutcome> ChatReplayAsync() => Async();
        public Task<SuperagentOutcome> ChatCopyAsync(string? target) => Async();
        public Task<SuperagentOutcome> ChatKeepAsync() => Async();
        public Task<SuperagentOutcome> ChatUndoAsync() => Async();
        public SuperagentOutcome ChatDiff(string? file) => Sync();
        public SuperagentOutcome ChatAcceptHunk(string? file, int? index) => Sync();
        public Task<SuperagentOutcome> ChatRejectHunkAsync(string? file, int? index) => Async();
        public SuperagentOutcome ChatClearSelection() => Sync();
        public SuperagentOutcome TodoSetAutopilot(bool enabled) => Sync();
    }
}
