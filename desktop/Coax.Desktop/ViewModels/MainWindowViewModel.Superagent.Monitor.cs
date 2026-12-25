using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Super agent 的后台运行时（设计文档 §3.4 / §3.6 / §4.3）：TODO 监视、派发会话观察窗、回报写入与自动继续。
/// 监视只读本地队列、零模型调用；观察窗只认 Coax 窗口内输入时间戳。
/// </summary>
public partial class MainWindowViewModel
{
    private DispatchedSessionTracker? _dispatchTracker;
    private SuperagentTodoWatcher? _todoWatcher;
    private SuperagentReportWriter? _reportWriter;
    private readonly SuperagentAutoContinue _superAutoContinue = new();
    private readonly Dictionary<string, TodoStore> _watchStores = new(StringComparer.OrdinalIgnoreCase);
    private bool _monitorStarted;

    /// <summary>启动监视与观察窗；与 <c>superagent.enabled</c> 解耦（关掉自动拉起也要提示 TODO）。</summary>
    internal void StartSuperagentMonitor()
    {
        if (_monitorStarted) return;
        _monitorStarted = true;
#if COAX_PROBE
        _superStore ??= SuperagentProbeInjection.CreateStore();
#else
        _superStore ??= new SuperagentStore();
#endif

        AttachDispatchTracker(ReportWindow());
        _reportWriter = new SuperagentReportWriter();

        _todoWatcher = new SuperagentTodoWatcher(SuperagentTodoTargets, _superStore, _ui,
            line => AddLog(line, "superagent"), TodoPollInterval());
        _todoWatcher.Noticed += notice => _ui.Post(() => OnSuperagentTodoNotice(notice));
        _todoWatcher.Start();
    }

    internal void StopSuperagentMonitor()
    {
        _todoWatcher?.Dispose();
        _todoWatcher = null;
        _dispatchTracker?.Dispose();
        _dispatchTracker = null;
        // 关窗收尾：Super 运行时是窗口级全局会话，不在工作区会话列表里；退出前统一退订行集合与四回调。
        _superSession?.Cancel();
        if (_superRuntime is { } runtime)
        {
            runtime.Rows.CollectionChanged -= OnSuperRowsChanged;
            Stream.DiscardPendingAppends(runtime);
            Stream.ForgetUnreadPendingFor(runtime);
            runtime.DetachRows();
        }
    }

    /// <summary>
    /// 装配派发会话观察窗（默认 5 分钟）；探针可换成秒级短窗口，进程退出即弃，不落任何配置。
    /// </summary>
    private void AttachDispatchTracker(TimeSpan? window)
    {
        _dispatchTracker?.Dispose();
        _dispatchTracker = new DispatchedSessionTracker(SuperagentInputClock.Shared, window);
        _dispatchTracker.Changed += () => _ui.Post(RefreshDispatchReportRows);
        _dispatchTracker.ReportDue += turn => _ui.Post(() =>
        {
            try { CompleteDispatchReport(turn); }
            catch (Exception ex) { AddLog("派发回报处理失败：" + ex.Message, "superagent"); }
        });
    }

    /// <summary>观察窗时长：验收 / 单测可用环境变量压到秒级；默认 5 分钟。</summary>
    private static TimeSpan? ReportWindow()
    {
        var raw = Environment.GetEnvironmentVariable("COAX_SUPERAGENT_REPORT_WINDOW_SECONDS");
        return int.TryParse(raw, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    /// <summary>TODO 轮询间隔：验收可压到秒级；默认 30 s。</summary>
    private static TimeSpan? TodoPollInterval()
    {
        var raw = Environment.GetEnvironmentVariable("COAX_SUPERAGENT_TODO_POLL_SECONDS");
        return int.TryParse(raw, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    /// <summary>mock / 探针入口：立即扫一遍 TODO 队列（只读）。</summary>
    internal void SuperagentScanTodoNow() => _todoWatcher?.Scan();

    /// <summary>mock / 探针入口：伪造应用内最后输入时刻（观察窗取消判定）。</summary>
    internal static void SuperagentTouchInput(DateTimeOffset at) => SuperagentInputClock.Shared.OverrideLastInput(at);

    // ───────────────────────────── TODO 监视 ─────────────────────────────

    /// <summary>监视范围：驻留工作区 + <c>WorkspaceLauncher.List()</c>；非驻留工作区只读队列，不建运行时。</summary>
    private IReadOnlyList<SuperagentTodoWatchTarget> SuperagentTodoTargets()
    {
        var targets = new List<SuperagentTodoWatchTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Host is { } host)
        {
            foreach (var (path, state) in host.Residents)
            {
                if (!seen.Add(path)) continue;
                targets.Add(new SuperagentTodoWatchTarget(path, WorkspaceLabelOf(path), state.TodoStore,
                    state.Runtime?.Autopilot));
            }
        }
        foreach (var entry in WorkspaceLauncher.List())
        {
            var path = WorkspaceLauncher.Normalize(entry.Path);
            if (path is null || !seen.Add(path)) continue;
            targets.Add(new SuperagentTodoWatchTarget(path, WorkspaceLauncher.NameOf(entry),
                WatchStoreOf(path), null));
        }
        return targets;
    }

    private string WorkspaceLabelOf(string path)
    {
        var row = Workspaces.FirstOrDefault(w =>
            string.Equals(WorkspaceLauncher.Normalize(w.Path), path, StringComparison.OrdinalIgnoreCase));
        return row?.DisplayName ?? Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
    }

    private TodoStore WatchStoreOf(string cwd)
    {
        if (_watchStores.TryGetValue(cwd, out var store)) return store;
        store = new TodoStore(cwd, log: message => AddLog(message, "superagent"));
        _watchStores[cwd] = store;
        return store;
    }

    /// <summary>一条 TODO 进入「需你处理」：Super 会话提示 + 注意力同键覆盖（与自动驾驶共用 <c>todo:&lt;id&gt;</c>）+ 入口未读。</summary>
    private void OnSuperagentTodoNotice(SuperagentTodoNotice notice)
    {
        var runtime = EnsureSuperRuntime();
        var row = new SuperagentNoticeRow(notice.Message, "Open TODO page",
            SuperagentNoticeAction.Todo, notice.Workspace);
        row.Activated += target => _ = OpenSuperagentNoticeAsync(target);
        runtime.Rows.Add(row);
        MarkSuperagentUnread(runtime);

        _attention.Raise(new AttentionEntry(notice.Workspace, "todo:" + notice.TodoId,
            AttentionKind.Error, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        AddLog($"TODO 需你处理（{notice.Label}）：{notice.ShortId} {notice.Title}", "superagent");
    }

    // ───────────────────────────── 观察窗与回报 ─────────────────────────────

    /// <summary>登记由 Super agent 创建的会话；此后每个助手回合结束都会开观察窗。</summary>
    private void TrackDispatchedSession(WorkspaceState state, SessionRuntime runtime, string title)
    {
        _dispatchTracker?.Track(state.Cwd, runtime.LocalId,
            runtime.SessionId.Length > 0 ? runtime.SessionId : null, title);
    }

    /// <summary>
    /// 绑定 TODO 的执行会话回合结束回收（§3.3.1）：终态只清绑定；仍是 Running 时按 attempt 上限
    /// 转 Blocked 或 Paused，避免永久占住 Running。派发返回时与 <c>OnTurnEnded</c> 共用这一处，
    /// 谁先看到 <c>BoundTodoId</c> 谁收口，后者幂等跳过。
    /// </summary>
    internal void ReclaimBoundTodo(SessionRuntime runtime)
    {
        var store = (runtime.Workspace ?? _state).TodoStore;
        var result = SuperagentBoundTodoLifecycle.Reconcile(runtime, store, TodoPolicy.Read().MaxTurnsPerTodo);
        if (result is null) return;
        switch (result.End)
        {
            case SuperagentBoundTodoEnd.Completed:
                AddLog($"派发会话已提交 TODO {result.TodoId}：{result.StatusAfter?.ToString().ToLowerInvariant()}",
                    "superagent");
                break;
            case SuperagentBoundTodoEnd.Paused:
                AddLog($"派发会话结束未提交完成：TODO {result.TodoId} 转 Paused（attempt {result.Attempts}）",
                    "superagent");
                break;
            case SuperagentBoundTodoEnd.Blocked:
                AddLog($"派发会话结束未提交完成：TODO {result.TodoId} 超过回合上限，转 Blocked（attempt {result.Attempts}）",
                    "superagent");
                break;
        }
        if (result.Error is { Length: > 0 } error)
            AddLog($"绑定 TODO {result.TodoId} 回收写盘失败：{error}", "superagent");
    }

    private void RefreshDispatchReportRows()
    {
        if (Host is { } host)
        {
            foreach (var state in host.Residents.Values) RefreshSessionTabsFor(state);
        }
        else
        {
            RefreshSessionTabsFor(_state);
        }
    }

    /// <summary>会话行回报图标：等待 / 已取消 / 已回报 + 悬停文案。</summary>
    private void ApplyDispatchReportState(SessionTabRow row, string workspace, string localId)
    {
        var phase = _dispatchTracker?.PhaseOf(workspace, localId) ?? DispatchedReportPhase.None;
        var (glyph, tip) = SuperSurfaceRouting.ReportBadge(
            phase, _dispatchTracker?.TipOf(workspace, localId) ?? "");
        row.ReportGlyph = glyph;
        row.ReportTip = tip;
    }

    /// <summary>观察窗结束且无应用内输入：写最后一回合 Markdown，向 Super 会话插入回报消息。</summary>
    private void CompleteDispatchReport(DispatchedTurn turn)
    {
        if (_reportWriter is null) return;
        var runtime = FindSessionRuntime(turn.Workspace, turn.LocalId);
        if (runtime is null)
        {
            AddLog($"派发会话已关闭，跳过回报：{turn.LocalId}", "superagent");
            return;
        }
        SuperagentReport report;
        try
        {
            report = _reportWriter.Write(turn.Workspace, turn, runtime.Rows.ToList());
        }
        catch (Exception ex)
        {
            AddLog($"回报文档写入失败：{ex.Message}", "superagent");
            return;
        }

        var title = runtime.TrajectoryTitle.Length > 0 ? runtime.TrajectoryTitle : turn.LocalId;
        var summary = turn.LastAssistant.Length > 0
            ? TruncateSuperText(turn.LastAssistant, 1024)
            : "（本回合无文本输出）";
        var message = $"{WorkspaceLabelOf(turn.Workspace)} · {title}\n" +
                      $"结束状态：{SuperagentReportWriter.StatusText(turn.Status)} · 第 {turn.TurnSeq} 轮\n" +
                      $"最后一条助手消息：{summary}\n" +
                      $"文档：{report.Path}";
        var row = new SuperagentNoticeRow(message, "View the last turn in full",
            SuperagentNoticeAction.Report, report.Path);
        row.Activated += target => _ = OpenSuperagentNoticeAsync(target);

        var super = EnsureSuperRuntime();
        super.Rows.Add(row);
        MarkSuperagentUnread(super);
        OnDispatchReportCommitted(turn, title);
    }

    private SessionRuntime? FindSessionRuntime(string workspace, string localId)
    {
        IEnumerable<WorkspaceState> states = Host is { } host ? host.Residents.Values : [_state];
        return states
            .Where(s => string.Equals(s.Cwd, workspace, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.Sessions)
            .FirstOrDefault(r => string.Equals(r.LocalId, localId, StringComparison.Ordinal));
    }

    // ───────────────────────────── 自动继续 ─────────────────────────────

    /// <summary>
    /// 回报写入后唤醒 Super agent：连续最多 3 轮，用户亲自发消息清零；自动轮拒绝需授权命令。
    /// 不切表面、不改输入框，只累计入口未读。
    /// </summary>
    private void OnDispatchReportCommitted(DispatchedTurn turn, string title)
    {
        if (!_superAutoContinue.CanRun)
        {
            AddLog($"Super agent 自动继续已达上限（{SuperagentAutoContinue.MaxRounds} 轮），等待用户", "superagent");
            return;
        }
        if (_superSession is not { Available: true })
        {
            AddLog("Super agent 模型未配置：跳过自动继续", "superagent");
            return;
        }
        if (_superSession.Busy)
        {
            AddLog("Super agent 正在回合中：本次自动继续跳过（不消耗轮次）", "superagent");
            return;
        }
        var round = _superAutoContinue.TryBegin();
        if (round == 0) return;
        AddLog($"Super agent 自动继续第 {round}/{SuperagentAutoContinue.MaxRounds} 轮：{title}", "superagent");
        _ = RunSuperagentAutoContinueAsync(turn, round);
    }

    private async Task RunSuperagentAutoContinueAsync(DispatchedTurn turn, int round)
    {
        if (_superSession is not { } session) return;
        var prompt =
            $"[自动处理] 收到派发会话的结果回报（第 {round}/{SuperagentAutoContinue.MaxRounds} 轮）：" +
            $"{WorkspaceLabelOf(turn.Workspace)} · {(turn.Title.Length > 0 ? turn.Title : turn.LocalId)}。请阅读回报文档并继续跟进；" +
            "不要重复派发同一任务，不要伪装用户消息。";
        try
        {
            // 没有真正开回合（忙碌早退 / 模型未配置）时回退本轮额度，不白耗 3 轮上限。
            if (!await session.SendAsync(prompt, autoContinue: true).ConfigureAwait(true))
                _superAutoContinue.Rollback(round);
        }
        catch (Exception ex)
        {
            AddLog("Super agent 自动继续失败：" + ex.Message, "superagent");
        }
    }

    // ───────────────────────────── 打开链 ─────────────────────────────

    /// <summary>点提示行动作：TODO 页先切工作区再打开；回报文档先切工作区再走文件面板，找不到工作区退回系统默认应用。</summary>
    private async Task OpenSuperagentNoticeAsync(SuperagentNoticeRow row)
    {
        switch (row.Action)
        {
            case SuperagentNoticeAction.Todo:
                if (await ((ISuperagentToolHost)this).SuperagentEnterWorkspaceAsync(row.Target)
                        .ConfigureAwait(true) is null)
                {
                    ShowToast("The workspace was removed; cannot open the TODO page");
                    return;
                }
                OpenTodoPageCommand.Execute(null);
                break;

            case SuperagentNoticeAction.Report:
                var path = row.Target;
                if (!File.Exists(path))
                {
                    ShowToast("Report document rotated out and deleted: " + path);
                    return;
                }
                var workspace = WorkspaceForPath(path);
                if (workspace is not null &&
                    await ((ISuperagentToolHost)this).SuperagentEnterWorkspaceAsync(workspace)
                        .ConfigureAwait(true) is not null)
                {
                    FileViewer.Open(path);
                    ShowFilesPane();
                }
                else
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                        { UseShellExecute = true }); }
                    catch (Exception ex) { AddLog("打开回报文档失败：" + ex.Message, "superagent"); }
                }
                break;
        }
    }

    private string? WorkspaceForPath(string path) => SuperSurfaceRouting.WorkspaceForPath(
        path, Workspaces.Select(row => row.Path).Concat(Host?.Residents.Keys ?? Enumerable.Empty<string>()));

    // ───────────────────────────── 未读 ─────────────────────────────

    /// <summary>新行到达：入口亮未读；正在看 Super 时视为已读（同一判定在 <see cref="SuperSurfaceRouting.RowArrived"/>）。</summary>
    internal void NoteSuperagentRowArrived(SessionRuntime runtime) => NoteSuperagentRowsArrived(runtime, 1);

    /// <summary>批量新行到达：与逐行调用 <see cref="NoteSuperagentRowArrived"/> 等价。</summary>
    internal void NoteSuperagentRowsArrived(SessionRuntime runtime, int count)
    {
        if (count <= 0) return;
        SuperSurfaceRouting.RowsArrived(runtime, count, _superSurfaceActive);
        RaiseSuperagentUnreadChanged();
    }

    private void MarkSuperagentUnread(SessionRuntime runtime)
    {
        SuperSurfaceRouting.RowArrived(runtime, _superSurfaceActive);
        RaiseSuperagentUnreadChanged();
    }

    private void RaiseSuperagentUnreadChanged()
    {
        OnPropertyChanged(nameof(SuperagentUnread));
        OnPropertyChanged(nameof(HasSuperagentUnread));
        SyncNavEntries();
    }

    private static string TruncateSuperText(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
