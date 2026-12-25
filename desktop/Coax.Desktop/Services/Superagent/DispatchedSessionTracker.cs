using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Coax.Desktop.Services;

namespace Coax.Desktop.Services.Superagent;

/// <summary>派发会话的回报阶段（设计文档 §3.6 的状态图标）。</summary>
public enum DispatchedReportPhase
{
    None,
    Waiting,
    Cancelled,
    Reported,
}

/// <summary>助手回合的结束结局。</summary>
public enum DispatchedTurnStatus
{
    Completed,
    Failed,
    Cancelled,
}

/// <summary>一次被跟踪的助手回合：观察窗结束后生成回报文档。</summary>
public sealed class DispatchedTurn
{
    public required string Workspace { get; init; }

    public required string LocalId { get; init; }

    public string SessionId { get; set; } = "";

    public string Title { get; set; } = "";

    public int TurnSeq { get; init; }

    public DateTimeOffset EndedAt { get; init; }

    public DispatchedTurnStatus Status { get; init; }

    public string LastAssistant { get; init; } = "";

    public DispatchedReportPhase Phase { get; set; } = DispatchedReportPhase.Waiting;

    public string Key => Workspace + "\u0000" + LocalId + "\u0000" + TurnSeq;
}

/// <summary>
/// 派发会话观察窗（设计文档 §3.6 / §4.3）：只跟踪 Super agent <c>create_session</c> 建立的会话。
/// 每个助手回合结束开一个独立观察窗；窗内出现应用内输入即取消回报。进程退出时未完成的窗直接丢弃，
/// 不落盘、也不在重启后补报。
/// </summary>
public sealed class DispatchedSessionTracker : IDisposable
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);

    /// <summary>每个会话保留的回合记录上限（更早的已回报 / 已取消记录与计时器一并回收）。</summary>
    public const int MaxTurnsPerSession = 8;

    private sealed class SessionScope
    {
        public required string Workspace { get; init; }
        public required string LocalId { get; init; }
        public string SessionId { get; set; } = "";
        public string Title { get; set; } = "";
    }

    private sealed class TimerScope : IDisposable
    {
        private readonly Timer _timer;
        public TimerScope(TimeSpan delay, Action action) =>
            _timer = new Timer(_ => action(), null, delay, Timeout.InfiniteTimeSpan);
        public void Dispose() => _timer.Dispose();
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionScope> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DispatchedTurn> _turns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IDisposable> _timers = new(StringComparer.Ordinal);

    /// <summary>逐会话助手回合序号：链内每个回合各占一号（不依赖 <c>SessionRuntime.TurnSeq</c> 的链级口径）。</summary>
    private readonly Dictionary<string, int> _seqs = new(StringComparer.Ordinal);
    private readonly ISuperagentInputClock _input;
    private readonly TimeSpan _window;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private bool _disposed;

    public DispatchedSessionTracker(ISuperagentInputClock input, TimeSpan? window = null,
        Func<DateTimeOffset>? now = null, Func<TimeSpan, Action, IDisposable>? schedule = null)
    {
        _input = input;
        _window = window ?? DefaultWindow;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _schedule = schedule ?? ((delay, action) => new TimerScope(delay, action));
        _input.Touched += OnInput;
    }

    /// <summary>跟踪状态变化（会话行图标 / 悬停文案）。</summary>
    public event Action? Changed;

    /// <summary>观察窗结束且无应用内输入：生成回报。回调在计时器线程触发，订阅方自行封送 UI。</summary>
    public event Action<DispatchedTurn>? ReportDue;

    public TimeSpan Window => _window;

    /// <summary>登记由 Super agent 创建的会话；同一 (workspace, localId) 只登记一次。</summary>
    public bool Track(string workspace, string localId, string? sessionId, string title)
    {
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(localId)) return false;
        lock (_gate)
        {
            if (_sessions.ContainsKey(KeyOf(workspace, localId))) return false;
            _sessions[KeyOf(workspace, localId)] = new SessionScope
            {
                Workspace = workspace,
                LocalId = localId,
                SessionId = sessionId ?? "",
                Title = title,
            };
            return true;
        }
    }

    public bool IsTracked(string workspace, string localId)
    {
        lock (_gate) return _sessions.ContainsKey(KeyOf(workspace, localId));
    }

    /// <summary>某个会话的最新一轮回报阶段（没有回合时 <see cref="DispatchedReportPhase.None"/>）。</summary>
    public DispatchedReportPhase PhaseOf(string workspace, string localId)
    {
        lock (_gate)
        {
            var latest = _turns.Values
                .Where(t => SameSession(t, workspace, localId))
                .OrderByDescending(t => t.TurnSeq)
                .FirstOrDefault();
            return latest?.Phase ?? DispatchedReportPhase.None;
        }
    }

    /// <summary>悬停文案：等待回报带剩余时间；取消 / 已回报给原因。</summary>
    public string TipOf(string workspace, string localId)
    {
        DispatchedTurn? latest;
        lock (_gate)
        {
            latest = _turns.Values
                .Where(t => SameSession(t, workspace, localId))
                .OrderByDescending(t => t.TurnSeq)
                .FirstOrDefault();
        }
        if (latest is null) return "";
        return latest.Phase switch
        {
            DispatchedReportPhase.Waiting => "Awaiting report · " + RemainingText(latest.EndedAt, _now(), _window) + " left",
            DispatchedReportPhase.Cancelled => "Report cancelled: you interacted with Coax during the observation window",
            DispatchedReportPhase.Reported => "Reported: the result was written to the Super session",
            _ => "",
        };
    }

    /// <summary>
    /// 回合结束：开观察窗。只对已登记会话生效；会话标题随最新值更新。
    /// 回合标识用跟踪器自己的单调序号：同一条回合链里的每个助手回合各开一窗、各写一份文档。
    /// </summary>
    public void NoteTurnEnded(string workspace, string localId, string sessionId, string title,
        DispatchedTurnStatus status, string lastAssistant)
    {
        string key;
        DispatchedTurn turn;
        lock (_gate)
        {
            if (_disposed) return;
            var sessionKey = KeyOf(workspace, localId);
            if (!_sessions.TryGetValue(sessionKey, out var scope)) return;
            if (!string.IsNullOrWhiteSpace(sessionId)) scope.SessionId = sessionId;
            if (!string.IsNullOrWhiteSpace(title)) scope.Title = title;
            var turnSeq = _seqs.TryGetValue(sessionKey, out var previous) ? previous + 1 : 1;
            _seqs[sessionKey] = turnSeq;

            turn = new DispatchedTurn
            {
                Workspace = workspace,
                LocalId = localId,
                SessionId = scope.SessionId,
                Title = scope.Title,
                TurnSeq = turnSeq,
                EndedAt = _now(),
                Status = status,
                LastAssistant = lastAssistant,
                Phase = DispatchedReportPhase.Waiting,
            };
            key = turn.Key;
            _turns[key] = turn;
            if (_timers.Remove(key, out var pending)) pending.Dispose();
            _timers[key] = _schedule(_window, () => OnWindowElapsed(key));
            PruneLocked(sessionKey);
        }
        Changed?.Invoke();
    }

    /// <summary>只保留每个会话最近 <see cref="MaxTurnsPerSession"/> 轮；更早的记录与计时器一并释放。</summary>
    private void PruneLocked(string sessionKey)
    {
        var stale = _turns.Values
            .Where(t => string.Equals(KeyOf(t.Workspace, t.LocalId), sessionKey, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.TurnSeq)
            .Skip(MaxTurnsPerSession)
            .Select(t => t.Key)
            .ToList();
        foreach (var key in stale)
        {
            _turns.Remove(key);
            if (_timers.Remove(key, out var timer)) timer.Dispose();
        }
    }

    /// <summary>丢弃未完成的观察窗（应用退出）：重启后不补报。</summary>
    public void Dispose()
    {
        List<IDisposable> timers;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            timers = _timers.Values.ToList();
            _timers.Clear();
        }
        _input.Touched -= OnInput;
        foreach (var timer in timers)
        {
            try { timer.Dispose(); } catch (Exception) { }
        }
    }

    public IReadOnlyList<DispatchedTurn> Turns
    {
        get { lock (_gate) return _turns.Values.OrderBy(t => t.TurnSeq).ToList(); }
    }

    private void OnInput()
    {
        var touchedAt = _input.LastInputUtc;
        var changed = false;
        lock (_gate)
        {
            foreach (var turn in _turns.Values)
            {
                if (turn.Phase != DispatchedReportPhase.Waiting || touchedAt <= turn.EndedAt) continue;
                turn.Phase = DispatchedReportPhase.Cancelled;
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    private void OnWindowElapsed(string key)
    {
        DispatchedTurn? due = null;
        lock (_gate)
        {
            if (_disposed) return;
            if (_timers.Remove(key, out var timer)) timer.Dispose();
            if (!_turns.TryGetValue(key, out var turn) || turn.Phase != DispatchedReportPhase.Waiting) return;
            if (_input.LastInputUtc > turn.EndedAt)
            {
                turn.Phase = DispatchedReportPhase.Cancelled;
                due = null;
            }
            else
            {
                turn.Phase = DispatchedReportPhase.Reported;
                due = turn;
            }
        }
        Changed?.Invoke();
        if (due is not null) ReportDue?.Invoke(due);
    }

    /// <summary>同一会话的两个键：工作区先规范化、两者再按大小写不敏感比较。</summary>
    private static bool SameSession(DispatchedTurn turn, string workspace, string localId) =>
        string.Equals(KeyOf(turn.Workspace, turn.LocalId), KeyOf(workspace, localId), StringComparison.OrdinalIgnoreCase);

    /// <summary>会话键：(workspace, localId) 规范化后的大小写归一形式，不同写法落在同一格。</summary>
    private static string KeyOf(string workspace, string localId) =>
        Canonical(workspace) + "\u0000" + localId.ToLowerInvariant();

    /// <summary>
    /// 工作区路径先走 <see cref="WorkspaceLauncher.Normalize"/>（已移除的目录退回原文），
    /// 再去掉末尾分隔符并统一小写：Windows 路径大小写不同仍是同一个工作区。
    /// </summary>
    private static string Canonical(string workspace) =>
        (WorkspaceLauncher.Normalize(workspace) ?? workspace).TrimEnd('\\', '/').ToLowerInvariant();

    private static string RemainingText(DateTimeOffset endedAt, DateTimeOffset now, TimeSpan window)
    {
        var left = endedAt + window - now;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        return $"{(int)left.TotalMinutes}:{left.Seconds:00}";
    }
}
