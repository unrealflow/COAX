using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services.Superagent;

/// <summary>一个被监视的工作区：队列 + 可选的已建调度器（用来优先接收 Change 通知）。</summary>
public sealed record SuperagentTodoWatchTarget(string Workspace, string Label, TodoStore Store, TodoAutopilot? Autopilot);

/// <summary>「需你处理」的 TODO 提示（设计文档 §3.4）。</summary>
public sealed record SuperagentTodoNotice(
    string Workspace,
    string Label,
    string TodoId,
    string ShortId,
    string Title,
    TodoStatus Status,
    DateTimeOffset UpdatedAt,
    string? BlockedReason)
{
    /// <summary>去重键 <c>(workspace, todoId, status, updatedAt)</c>；状态变化后可再次提示。</summary>
    public string DedupKey =>
        Workspace + "|" + TodoId + "|" + Status.ToString().ToLowerInvariant() + "|" +
        UpdatedAt.ToUniversalTime().ToString("O");

    public string StatusText => Status switch
    {
        TodoStatus.Failed => "Failed",
        TodoStatus.Review => "Awaiting Super verification",
        _ => "Blocked",
    };

    public string Message => Status == TodoStatus.Review
        ? $"TODO 等待 Super 验证：{Label} · {ShortId} {Title}（执行会话已提交完成申请，验证通过后才算 Done）"
        : $"TODO 需要你处理：{Label} · {ShortId} {Title}（{StatusText}）" +
          (string.IsNullOrWhiteSpace(BlockedReason) ? "" : "\n原因：" + BlockedReason);
}

/// <summary>
/// TODO 监视（设计文档 §3.4 / §5）：范围 = 驻留工作区 + <c>WorkspaceLauncher.List()</c>；
/// 已建 <see cref="TodoAutopilot"/> 的工作区优先订阅 <c>Changed</c>，其余与跨实例写入由 30 s 轮询兜底。
/// 只读 <see cref="TodoStore"/>，零模型调用；去重记录写 Super 状态文件。
/// </summary>
public sealed class SuperagentTodoWatcher : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private sealed class TimerScope : IDisposable
    {
        private readonly Timer _timer;
        public TimerScope(TimeSpan period, Action action) =>
            _timer = new Timer(_ => action(), null, period, period);
        public void Dispose() => _timer.Dispose();
    }

    private readonly Func<IReadOnlyList<SuperagentTodoWatchTarget>> _targets;
    private readonly SuperagentStore _state;
    private readonly IUiDispatcher _ui;
    private readonly Action<string>? _log;
    private readonly TimeSpan _poll;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;

    private readonly Dictionary<TodoAutopilot, Action> _subscribed = new();
    private readonly object _gate = new();
    private IDisposable? _pollTimer;
    private int _scanning;
    private long _lastScanTicks = -PollIntervalMs;
    private bool _disposed;

    private const long PollIntervalMs = 30_000;

    public SuperagentTodoWatcher(Func<IReadOnlyList<SuperagentTodoWatchTarget>> targets, SuperagentStore state,
        IUiDispatcher ui, Action<string>? log = null, TimeSpan? poll = null,
        Func<TimeSpan, Action, IDisposable>? schedule = null)
    {
        _targets = targets;
        _state = state;
        _ui = ui;
        _log = log;
        _poll = poll ?? PollInterval;
        _schedule = schedule ?? ((period, action) => new TimerScope(period, action));
    }

    /// <summary>新出现的「需你处理」条目；在 UI 线程触发。</summary>
    public event Action<SuperagentTodoNotice>? Noticed;

    /// <summary>开始监视（启动即调；<c>superagent.enabled=false</c> 时也只读本地队列）。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _pollTimer is not null) return;
            _pollTimer = _schedule(_poll, () => _ui.Post(Scan));
        }
        _ui.Post(Scan);
    }

    /// <summary>立即扫一遍（UI 线程）；轮询与 <c>TodoAutopilot.Changed</c> 都汇到这里。</summary>
    public void Scan()
    {
        if (!_ui.CheckAccess())
        {
            _ui.Post(Scan);
            return;
        }
        if (_disposed || Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            _lastScanTicks = Environment.TickCount64;
            RefreshSubscriptions();

            var notices = new List<SuperagentTodoNotice>();
            foreach (var target in _targets())
            {
                TodoQueueSnapshot snapshot;
                try { snapshot = target.Store.Load(); }
                catch (Exception ex)
                {
                    _log?.Invoke($"TODO 监视跳过 {target.Workspace}：{ex.Message}");
                    continue;
                }
                if (snapshot.LoadError is not null)
                {
                    _log?.Invoke($"TODO 队列不可用（{target.Workspace}）：{snapshot.LoadError}");
                    continue;
                }
                foreach (var item in snapshot.Items)
                {
                    // 需你处理（Blocked / Failed）+ 待 Super 验证：两类都要求 Super 侧有动作。
                    if (!TodoNeedsYou.IsNeedsYou(item.Status) && item.Status != TodoStatus.Review) continue;
                    var notice = new SuperagentTodoNotice(target.Workspace, target.Label, item.Id, item.ShortId,
                        item.EffectiveTitle, item.Status, item.UpdatedAt, item.BlockedReason);
                    if (_state.HasNotified(notice.DedupKey)) continue;
                    _state.MarkNotified(notice.DedupKey);
                    notices.Add(notice);
                }
            }

            foreach (var notice in notices.OrderBy(n => n.UpdatedAt))
            {
                try { Noticed?.Invoke(notice); }
                catch (Exception ex) { _log?.Invoke("TODO 提示处理失败：" + ex.Message); }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    /// <summary>调度器变化 → 合并一拍到 UI；同一秒内的重复通知只扫一次。</summary>
    private void OnAutopilotChanged()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastScanTicks) < 1_000) return;
        _ui.Post(Scan);
    }

    private void RefreshSubscriptions()
    {
        var current = _targets().Where(t => t.Autopilot is not null)
            .Select(t => t.Autopilot!)
            .Distinct()
            .ToList();

        foreach (var autopilot in _subscribed.Keys.ToArray())
        {
            if (current.Contains(autopilot)) continue;
            autopilot.Changed -= _subscribed[autopilot];
            _subscribed.Remove(autopilot);
        }
        foreach (var autopilot in current)
        {
            if (_subscribed.ContainsKey(autopilot)) continue;
            Action handler = OnAutopilotChanged;
            autopilot.Changed += handler;
            _subscribed[autopilot] = handler;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pollTimer?.Dispose();
            _pollTimer = null;
            foreach (var (autopilot, handler) in _subscribed) autopilot.Changed -= handler;
            _subscribed.Clear();
        }
    }
}
