using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>Super 工具 / 注册表测试共用的窗口替身：只有一条工作区、一个已打开会话。</summary>
internal sealed class FakeSuperagentToolHost : ISuperagentToolHost
{
    public FakeSuperagentToolHost(string root)
    {
        Root = Path.GetFullPath(root);
        Ui = new SynchronousUiDispatcher();
    }

    public string Root { get; }

    public IUiDispatcher Ui { get; }

    public int CreateCalls { get; private set; }

    private int _created;

    /// <summary>与窗口实现同口径：每轮最多 1 个会话。</summary>
    public bool SuperagentCanCreateSession => _created < 1;

    public void SuperagentResetCreateLimit() => _created = 0;

    public IReadOnlyList<SuperagentWorkspaceInfo> SuperagentListWorkspaces() =>
        [new SuperagentWorkspaceInfo(Root, "ws", true, false, 1)];

    public string? SuperagentResolveWorkspace(string workspace)
    {
        if (string.Equals(workspace, "ws", StringComparison.OrdinalIgnoreCase)) return Root;
        try
        {
            var full = Path.GetFullPath(workspace);
            return string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), Root, StringComparison.OrdinalIgnoreCase)
                ? Root
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public Task<SuperagentWorkspaceInfo?> SuperagentEnterWorkspaceAsync(string workspace) =>
        Task.FromResult(SuperagentResolveWorkspace(workspace) is null
            ? null
            : SuperagentListWorkspaces()[0]);

    public Task<SuperagentCreatedSessionInfo?> SuperagentCreateSessionAsync(string workspace, string prompt)
    {
        if (SuperagentResolveWorkspace(workspace) is null || !SuperagentCanCreateSession)
            return Task.FromResult<SuperagentCreatedSessionInfo?>(null);
        _created++;
        CreateCalls++;
        return Task.FromResult<SuperagentCreatedSessionInfo?>(
            new SuperagentCreatedSessionInfo("sess-" + CreateCalls, "local-" + CreateCalls, prompt, Root));
    }

    public Task<bool> SuperagentSendMessageAsync(string sessionId, string text) =>
        Task.FromResult(sessionId is "s1" or "local-1");

    public Task<bool> SuperagentStopTurnAsync(string sessionId) =>
        Task.FromResult(sessionId is "s1" or "local-1");

    public IReadOnlyList<SuperagentRecentSessionInfo> SuperagentListRecentSessions(string workspace, int limit) =>
        [new SuperagentRecentSessionInfo("s1", "标题", DateTimeOffset.Parse("2026-12-15T10:00:00Z"))];

    public IReadOnlyList<SuperagentTodoInfo> SuperagentListTodos(string workspace, string status, int limit) =>
        [new SuperagentTodoInfo("t1", "修登录", "blocked", DateTimeOffset.Parse("2026-12-15T10:00:00Z"), "回合上限")];
}
