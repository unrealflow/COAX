namespace Coax.Desktop.Services;

/// <summary>
/// B4-2：关闭顺序表的挂钩集合。生产由组合根（<c>AppServices</c>）填充真实实现，
/// 单测用记录委托断言顺序；每个步骤独立捕获退出期竞态，后续步骤继续执行。
/// </summary>
public sealed class AppShutdownHooks
{
    public Action StopMemoryGuard { get; init; } = static () => { };
    public Action StopAutomationCron { get; init; } = static () => { };
    public Action ShutdownQuickOpen { get; init; } = static () => { };
    public Action ShutdownHostTransport { get; init; } = static () => { };
    public Action WaitToolOutput { get; init; } = static () => { };
    public List<string> Executed { get; } = [];

    internal void Record(string step)
    {
        lock (Executed) Executed.Add(step);
    }
}

/// <summary>
/// B4-2：单一关闭顺序表（关窗路径与进程退出路径共用）。
/// 顺序：落盘（调用方先做）→ 进程级 worker 与计时器（MemoryGuard → AutomationCron）→
/// QuickOpen → 会话与子进程 → AcpHostTransport → 后台释放排空。
/// 宿主传输必须在会话收尾之后停止：会话先置 intentional stop 并收尾，宿主随后被杀才不会触发恢复 / 重连。
/// </summary>
public static class AppShutdown
{
    public static readonly string[] Order =
    [
        "memory-guard",
        "automation-cron",
        "quick-open",
        "sessions",
        "acp-host",
        "tool-output",
    ];

    private static void Safe(string step, AppShutdownHooks hooks, Action? action)
    {
        hooks.Record(step);
        try { action?.Invoke(); }
        catch (Exception) { /* 退出期竞态 */ }
    }

    /// <summary>停进程级 worker 与计时器（MemoryGuard → AutomationCron）。</summary>
    public static void StopTimers(AppShutdownHooks hooks)
    {
        Safe("memory-guard", hooks, hooks.StopMemoryGuard);
        Safe("automation-cron", hooks, hooks.StopAutomationCron);
    }

    /// <summary>停 QuickOpen 索引与持久化计时器（在会话收尾之前；不依赖会话连接）。</summary>
    public static void StopQuickOpen(AppShutdownHooks hooks) =>
        Safe("quick-open", hooks, hooks.ShutdownQuickOpen);

    /// <summary>停计时器与 QuickOpen（关窗收尾态同步调用，之后异步关会话与宿主）。</summary>
    public static void StopBeforeSessions(AppShutdownHooks hooks)
    {
        StopTimers(hooks);
        StopQuickOpen(hooks);
    }

    /// <summary>
    /// 停会话与子进程，随后收掉 ACP 宿主传输（顺序表第 4 → 5 步）。
    /// 会话收尾先置 intentional stop 再关通道，宿主传输最后才被杀，关闭期间不触发恢复 / 重连。
    /// </summary>
    public static async Task StopSessionsAsync(AppShutdownHooks hooks, Func<Task>? shutdownSessions)
    {
        hooks.Record("sessions");
        if (shutdownSessions is not null)
        {
            try { await shutdownSessions().ConfigureAwait(false); }
            catch (Exception) { /* 退出期竞态 */ }
        }
        Safe("acp-host", hooks, hooks.ShutdownHostTransport);
    }

    /// <summary>排空后台工具正文释放。</summary>
    public static void StopReleases(AppShutdownHooks hooks) =>
        Safe("tool-output", hooks, hooks.WaitToolOutput);

    /// <summary>
    /// 进程退出路径兜底（同步）：计时器 → QuickOpen → 宿主 → 释放排空；已停止的步骤幂等。
    /// 正常关窗路径已在会话收尾之后停宿主；直接退出兜底时同样放在释放排空之前。
    /// </summary>
    public static void RunExitTail(AppShutdownHooks hooks)
    {
        StopTimers(hooks);
        StopQuickOpen(hooks);
        Safe("acp-host", hooks, hooks.ShutdownHostTransport);
        StopReleases(hooks);
    }

    /// <summary>完整顺序（关闭流程测试用）：计时器 → QuickOpen → 会话 → 宿主 → 释放排空。</summary>
    public static async Task RunAllAsync(AppShutdownHooks hooks, Func<Task>? shutdownSessions = null)
    {
        StopTimers(hooks);
        StopQuickOpen(hooks);
        await StopSessionsAsync(hooks, shutdownSessions).ConfigureAwait(false);
        StopReleases(hooks);
    }
}
