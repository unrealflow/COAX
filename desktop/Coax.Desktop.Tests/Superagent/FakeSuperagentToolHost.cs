using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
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

    /// <summary>最近一条真实用户消息（create_session 复制护栏）；测试按需设置。</summary>
    public string? LastUserText { get; set; }

    /// <summary>TODO 上限 / 截断口径；null 用 <see cref="TodoPolicy.Read"/>。</summary>
    public TodoSettings? TodoSettings { get; set; }

    /// <summary>写入成功的 TODO（测试断言用）。</summary>
    public List<TodoItem> CreatedTodos { get; } = [];

    /// <summary>自动化只读列表（测试注入）。</summary>
    public List<CronJob> Automations { get; } = [];

    /// <summary>自动化写入请求（测试断言用）。</summary>
    public List<string> AutomationWrites { get; } = [];

    /// <summary>最近一次 create_automation 收到的渠道（null 表示未传）。</summary>
    public IReadOnlyList<string>? LastAutomationChannels { get; private set; }

    /// <summary>list_recent_sessions 的替身数据（可按测试改写）。</summary>
    public List<SuperagentRecentSessionInfo> RecentSessions { get; } =
        [new SuperagentRecentSessionInfo("s1", "标题", DateTimeOffset.Parse("2026-12-15T10:00:00Z"))];

    private int _created;

    /// <summary>与窗口实现同口径：每轮最多 1 个会话。</summary>
    public bool SuperagentCanCreateSession => _created < 1;

    public void SuperagentResetCreateLimit() => _created = 0;

    string? ISuperagentToolHost.SuperagentLatestUserText => LastUserText;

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

    /// <summary>create_session 的落点覆盖：注入认领失败等错误码（null 走替身成功路径）。</summary>
    public SuperagentSessionDispatch? DispatchOverride { get; set; }

    /// <summary>最近一次 create_session 收到的 todoId（null 表示普通派发）。</summary>
    public string? LastTodoId { get; private set; }

    public Task<SuperagentSessionDispatch> SuperagentCreateSessionAsync(string workspace, string task, string? todoId)
    {
        LastTodoId = todoId;
        if (SuperagentResolveWorkspace(workspace) is null || !SuperagentCanCreateSession)
            return Task.FromResult(new SuperagentSessionDispatch(null, "SESSION_CREATE_FAILED", "替身拒绝"));
        if (DispatchOverride is { } injected) return Task.FromResult(injected);
        _created++;
        CreateCalls++;
        var claimed = !string.IsNullOrWhiteSpace(todoId);
        return Task.FromResult(new SuperagentSessionDispatch(
            new SuperagentCreatedSessionInfo("sess-" + CreateCalls, "local-" + CreateCalls, task, Root,
                claimed ? todoId : null, claimed), null, null));
    }

    public Task<bool> SuperagentSendMessageAsync(string sessionId, string text) =>
        Task.FromResult(sessionId is "s1" or "local-1");

    public Task<bool> SuperagentStopTurnAsync(string sessionId) =>
        Task.FromResult(sessionId is "s1" or "local-1");

    public IReadOnlyList<SuperagentRecentSessionInfo> SuperagentListRecentSessions(string workspace, int limit) =>
        RecentSessions.Take(Math.Clamp(limit, 1, 20)).ToList();

    public IReadOnlyList<SuperagentTodoInfo> SuperagentListTodos(string workspace, string status, int limit) =>
        [new SuperagentTodoInfo("t1", "修登录", "blocked", DateTimeOffset.Parse("2026-12-15T10:00:00Z"), "回合上限")];

    public SuperagentTodoWriteResult SuperagentCreateTodo(string workspace, string title, string body,
        string? acceptance, IReadOnlyList<TodoCheck>? checks, int? order)
    {
        if (SuperagentResolveWorkspace(workspace) is not { } path)
            return new(null, "WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var settings = TodoSettings ?? TodoPolicy.Read();
        var store = new TodoStore(path, () => settings);
        var snapshot = store.Load();
        if (snapshot.LoadError is not null)
            return new(null, "TODO_WRITE_FAILED", "TODO 队列不可读：" + snapshot.LoadError);
        if (snapshot.Items.Count(item => item.Status == TodoStatus.Pending) >= settings.MaxPendingItems)
            return new(null, "TODO_LIMIT", $"待做条目已达上限 {settings.MaxPendingItems}");
        var orderValue = order ?? snapshot.Items
            .Where(item => item.Status == TodoStatus.Pending)
            .Select(item => item.Order)
            .DefaultIfEmpty(0)
            .Max() + 1;
        if (!store.AddTodo(title, body, acceptance, checks, orderValue, TodoOrigin.Agent,
                out var created, out var error) || created is null)
            return new(null, "TODO_WRITE_FAILED", error ?? "写入失败");
        CreatedTodos.Add(created);
        return new(new SuperagentTodoCreatedInfo(created.Id, created.EffectiveTitle,
            created.Status.ToString().ToLowerInvariant(), created.Order, created.BodyTruncated), null, null);
    }

    public IReadOnlyList<CronJob> SuperagentListAutomations() => Automations;

    public SuperagentAutomationWriteResult SuperagentCreateAutomation(string workspace, string id, string name,
        string prompt, string trigger, string cron, bool enabled, IReadOnlyList<string>? channels = null,
        CronJobAction? action = null, SuperagentAutomationFields? fields = null)
    {
        // 与生产宿主一致：@super / @all / @control 都是 sentinel，不解析成工作区路径。
        var target = AutomationService.IsSuperTarget(workspace) ? AutomationService.SuperTarget
            : AutomationService.IsAllWorkspacesTarget(workspace) ? AutomationService.AllWorkspacesTarget
            : AutomationService.IsControlTarget(workspace) ? AutomationService.ControlTarget
            : null;
        if (target is not null)
        {
            LastAutomationChannels = channels;
            AutomationWrites.Add(trigger + ":" + cron + ":" + name);
            var globalJob = new CronJob(id, cron, prompt, enabled,
                enabled && trigger != "turn" ? DateTimeOffset.Parse("2026-12-16T00:00:00Z") : null,
                null, target, name, Trigger: trigger, Action: action,
                Channels: channels is { Count: > 0 } ? [.. channels] : null,
                Precheck: fields?.Precheck, Task: fields?.Task, Script: fields?.Script,
                Input: fields?.Input ?? "", ReuseSession: fields?.ReuseSession ?? false,
                MissedRunGraceMinutes: fields?.MissedRunGraceMinutes ?? 0,
                RunAgent: fields?.RunAgent ?? false, AgentPrompt: fields?.AgentPrompt,
                AgentTimeoutMs: fields?.AgentTimeoutMs);
            Automations.Add(globalJob);
            return new(globalJob, null, null);
        }
        if (SuperagentResolveWorkspace(workspace) is not { } path)
            return new(null, "WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        LastAutomationChannels = channels;
        AutomationWrites.Add(trigger + ":" + cron + ":" + name);
        var job = new CronJob(id, cron, prompt, enabled,
            enabled && trigger != "turn" ? DateTimeOffset.Parse("2026-12-16T00:00:00Z") : null,
            null, path, name, Trigger: trigger,
            Channels: channels is { Count: > 0 } ? [.. channels] : null,
            Precheck: fields?.Precheck, Task: fields?.Task, Script: fields?.Script,
            Input: fields?.Input ?? "", ReuseSession: fields?.ReuseSession ?? false,
            MissedRunGraceMinutes: fields?.MissedRunGraceMinutes ?? 0,
            RunAgent: fields?.RunAgent ?? false, AgentPrompt: fields?.AgentPrompt,
            AgentTimeoutMs: fields?.AgentTimeoutMs);
        Automations.Add(job);
        return new(job, null, null);
    }
}
