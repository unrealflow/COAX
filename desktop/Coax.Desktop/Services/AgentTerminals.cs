using System.Collections.ObjectModel;
using System.Text;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>agent 终端条目的状态（与 ACP <see cref="AgentTerminalOutcome"/> 同构）。</summary>
public enum AgentTerminalState
{
    Running,
    Exited,
    Failed,
    Killed,
    TimedOut,
}

/// <summary>
/// 界面投影用的一条 agent 终端命令（设计文档 §4.1）。属性都走变更通知：
/// 条带里的耗时每秒刷、输出抽屉随 Append 批量刷新，集合本身只增不改序。
/// </summary>
public sealed partial class AgentTerminalEntry : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    public required string Id { get; init; }

    /// <summary><c>run_terminal</c> | <c>terminal_create</c>。</summary>
    public required string Origin { get; init; }

    public required string Command { get; init; }

    public required string Cwd { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public string? AcpTerminalId { get; init; }

    public string? SessionId { get; init; }

    public string? WorkspaceId { get; init; }

    public string? WorkspaceName { get; init; }

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private AgentTerminalState _state;

    /// <summary>用户已点停止、正在等进程真正退出（此刻仍算运行中，不谎报已中止）。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _stopRequested;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private int? _exitCode;

    /// <summary>最近 64 KB 输出（UI 直接绑定；尾部保留，超出部分从头部丢）。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string _outputTail = "";

    /// <summary>累计收到的输出字节数（含被上限丢掉的部分）。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private long _outputBytes;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _outputTruncated;

    /// <summary>运行时按 1 s 刷新。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private TimeSpan _elapsed;

    /// <summary>条目行下的输出抽屉是否展开。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _isExpanded;

    public bool IsRunning => State == AgentTerminalState.Running;

    // 条带按状态着色（§7.2）：成功 CoaxOk、失败 / 中止 CoaxErr、超时 CoaxWarn。
    // 「退出」只有在退出码为 0 时才算成功：退出 3 的命令不能显示成绿色 ✓。
    public bool IsOk => State == AgentTerminalState.Exited && ExitCode is null or 0;

    public bool IsAborted => State == AgentTerminalState.Killed;

    public bool IsFailed => State == AgentTerminalState.Failed
        || (State == AgentTerminalState.Exited && !IsOk);

    public bool IsTimedOut => State == AgentTerminalState.TimedOut;

    public bool CanStop => IsRunning;

    public bool HasOutput => OutputTail.Length > 0;

    /// <summary>
    /// agent 给的「这条命令在做什么」一句话（ChatACP tool_call 的 <c>description</c>）。
    /// 条目名优先用它，没有时退回程序名；见 <see cref="TerminalEntryNaming"/>。
    /// </summary>
    private string? _description;

    public string? Description
    {
        get => _description;
        set
        {
            if (!SetProperty(ref _description, value)) return;
            OnPropertyChanged(nameof(EntryName));
        }
    }

    /// <summary>
    /// 条带 / 气泡上的条目名，口径与 ChatACP execute 类工具标签一致：
    /// 有使用描述用 <c>Run: 说明</c>，否则用 <c>Run 程序名</c>（剥离前置 cd 段）。
    /// </summary>
    public string EntryName => TerminalEntryNaming.EntryName(Command, Description);

    /// <summary>命令显示成单行：多行命令在条带里折成一行，完整文本仍在工具行里。</summary>
    public string CommandDisplay
    {
        get
        {
            var flat = Command.Replace('\r', ' ').Replace('\n', ' ').Trim();
            while (flat.Contains("  ", StringComparison.Ordinal)) flat = flat.Replace("  ", " ");
            return flat.Length <= 120 ? flat : flat[..120] + "…";
        }
    }

    public string Glyph => State switch
    {
        AgentTerminalState.Running => StopRequested ? "◐" : "●",
        AgentTerminalState.Exited => IsOk ? "✓" : "✕",
        AgentTerminalState.Killed => "✕",
        AgentTerminalState.TimedOut => "⏱",
        _ => "!",
    };

    public string StateLabel => State switch
    {
        AgentTerminalState.Running => StopRequested ? "Stopping" : "Running",
        AgentTerminalState.Exited => IsOk ? "Exited" : "Exited with a non-zero code",
        AgentTerminalState.Killed => "Killed",
        AgentTerminalState.TimedOut => "Timed out",
        _ => "Failed",
    };

    public string ElapsedText => $"{(int)Elapsed.TotalMinutes:00}:{Elapsed.Seconds:00}";

    public string StatusText => State switch
    {
        AgentTerminalState.Running => $"{StateLabel} {ElapsedText}",
        AgentTerminalState.Exited => $"{StateLabel} {ExitCode?.ToString() ?? "?"} · {ElapsedText}",
        _ => $"{StateLabel} · {ElapsedText}",
    };

    public string OriginLabel => Origin == "terminal_create" ? "ACP" : "run";

    public string WorkspaceLabel => WorkspaceName is { Length: > 0 } name
        ? name
        : (Cwd.TrimEnd('\\', '/') is { Length: > 0 } tail ? Path.GetFileName(tail) : Cwd);

    public string OutputBytesText => OutputBytes < 1024
        ? $"{OutputBytes} B"
        : OutputBytes < 1024 * 1024
            ? $"{OutputBytes / 1024.0:0.#} KB"
            : $"{OutputBytes / (1024.0 * 1024.0):0.#} MB";

    /// <summary>输出抽屉文本：最近 200 行（UI 上限，独立于 64 KB tail），清掉 ANSI 后只读显示。</summary>
    public string DrawerText
    {
        get
        {
            if (OutputTail.Length == 0) return "(no output yet)";
            // 注册表存原文（agent 侧要拿完整字节）；清洗只在显示层做，SelectableTextBlock 不解析 ANSI。
            var plain = ChatACP.WorkerServer.Core.Text.AnsiText.Strip(OutputTail);
            // 去掉尾部换行：否则「最近 200 行」会让最后一行变成空行。
            var lines = plain.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            var tail = lines.Length <= 200 ? lines : lines[^200..];
            return string.Join('\n', tail).Replace("\r", "");
        }
    }

    /// <summary>tail 的 UTF-8 字节数（注册表按字节算全局上限，避免每条重算）。</summary>
    internal int TailBytes { get; set; }

    partial void OnStateChanged(AgentTerminalState value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsOk));
        OnPropertyChanged(nameof(IsAborted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsTimedOut));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnStopRequestedChanged(bool value)
    {
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnExitCodeChanged(int? value)
    {
        OnPropertyChanged(nameof(IsOk));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnElapsedChanged(TimeSpan value)
    {
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnOutputTailChanged(string value)
    {
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(DrawerText));
    }

    partial void OnOutputBytesChanged(long value) => OnPropertyChanged(nameof(OutputBytesText));
}

/// <summary>
/// 窗口级 agent 终端注册表（设计文档 §4.2）：与页签无关，两条终端路径（宿主工具
/// <c>run_terminal</c> 与 ACP <c>terminal/create</c>）都往这里报事件；UI 读条目，agent 走各自通道。
///
/// 线程模型：采集端在任意线程调 <see cref="IAgentTerminalHandle.Append"/>；条目集合只在该窗口的
/// UI 线程改（<c>post</c> 封送）。输出按 100 ms / 4 KB 合批，避免刷屏命令把 UI 时间片吃满。
/// </summary>
public sealed class AgentTerminals : IAgentTerminalSink, IDisposable
{
    public const int MaxEntries = 200;
    public const int BatchMs = 100;
    public const int BatchBytes = 4096;
    public const int MaxTailBytes = 64 * 1024;
    public const long MaxTotalTailBytes = 2 * 1024 * 1024;

    private readonly Action<Action> _post;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Handle> _handles = new(StringComparer.Ordinal);
    private readonly ObservableCollection<AgentTerminalEntry> _entries = [];
    private int _seq;
    private Timer? _ticker;
    private bool _disposed;

    public AgentTerminals(Action<Action> post, Action<string>? log = null)
    {
        _post = post;
        _log = log;
    }

    /// <summary>最新在前；集合只在 UI 线程变。</summary>
    public ObservableCollection<AgentTerminalEntry> Entries => _entries;

    public event Action? Changed;

    /// <summary>展开中的条目追加了一批输出（UI 线程）：窗口据此把抽屉继续滚到底。</summary>
    public event Action<AgentTerminalEntry>? OutputAppended;

    public int Count => _entries.Count;

    public int RunningCount
    {
        get
        {
            var running = 0;
            foreach (var entry in _entries) if (entry.IsRunning) running++;
            return running;
        }
    }

    public IAgentTerminalHandle? Begin(AgentTerminalStartInfo info) => Begin(info, info.Description);

    /// <summary>
    /// 开一条新的 agent 终端条目。每次都分配新的 id（<c>acp-N</c> / <c>run-N</c>），
    /// 不复用已有条目；<paramref name="description"/> 是 agent 给的使用描述，用于条目名。
    /// </summary>
    public IAgentTerminalHandle? Begin(AgentTerminalStartInfo info, string? description)
    {
        if (_disposed) return null;
        var id = Interlocked.Increment(ref _seq);
        var prefix = string.Equals(info.Origin, "terminal_create", StringComparison.Ordinal)
            ? "acp"
            : "run";
        var entry = new AgentTerminalEntry
        {
            Id = $"{prefix}-{id}",
            Origin = info.Origin,
            Command = info.Command,
            Cwd = info.Cwd,
            StartedAt = DateTimeOffset.Now,
            AcpTerminalId = info.AcpTerminalId,
            SessionId = info.SessionId,
            WorkspaceId = info.WorkspaceId,
            WorkspaceName = info.WorkspaceName,
            Description = TerminalEntryNaming.Describe(description),
        };
        var handle = new Handle(this, entry);
        _handles[entry.Id] = handle;
        _post(() => AddEntry(handle));
        return handle;
    }

    /// <summary>
    /// 回填使用描述：宿主桥只拿得到工具参数，描述有时只出现在工具调用的 <c>_meta</c>
    /// （ChatACP 也是先读参数、再读 <c>_meta</c>）。只给同一条命令、仍在运行、还没有描述的
    /// 条目补名；已结束的历史条目保持原样。
    /// </summary>
    public bool DescribeRunning(string? command, string? description)
    {
        var desc = TerminalEntryNaming.Describe(description);
        if (desc is null || string.IsNullOrWhiteSpace(command)) return false;
        var wanted = command.Trim();
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            if (!entry.IsRunning || entry.Description is not null) continue;
            if (!string.Equals(entry.Command.Trim(), wanted, StringComparison.Ordinal)) continue;
            entry.Description = desc;
            return true;
        }
        return false;
    }

    /// <summary>请求停止一条命令。只发一次停止回调；状态在采集端确认退出后才变「已中止」。</summary>
    public bool Stop(string? id)
    {
        if (string.IsNullOrEmpty(id) || !_handles.TryGetValue(id, out var handle)) return false;
        var action = handle.RequestStop();
        if (action is null)
        {
            _log?.Invoke($"[terminal] stop {id} 已发出（采集端尚未挂回调）");
            return true;
        }
        try
        {
            if (!action())
            {
                // 杀不动：撤回「正在停止」，让用户能再点一次，也不让条带停留在假的停止态。
                handle.CancelStopRequest();
                _log?.Invoke($"[terminal] stop {id} 失败：采集端拒绝或无法终止进程");
                return false;
            }
            _log?.Invoke($"[terminal] stop {id} 已下发");
            return true;
        }
        catch (Exception ex)
        {
            handle.CancelStopRequest();
            _log?.Invoke($"[terminal] stop {id} 失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>工作区关闭：只停该工作区的运行项，窗口级注册表与其它工作区的条目保留。</summary>
    public void StopWorkspace(string? workspaceId)
    {
        if (string.IsNullOrEmpty(workspaceId)) return;
        foreach (var entry in _entries.ToList())
        {
            if (!string.Equals(entry.WorkspaceId, workspaceId, StringComparison.Ordinal)) continue;
            if (entry.IsRunning) Stop(entry.Id);
        }
    }

    /// <summary>关窗：停掉所有运行项，保留条目供最后一次投影（随后 Dispose）。</summary>
    public void StopAll()
    {
        foreach (var entry in _entries.ToList())
            if (entry.IsRunning) Stop(entry.Id);
    }

    /// <summary>清除已完成条目；运行中的保留。迟到的 Append / Complete 不会复活已清条目。</summary>
    public void ClearCompleted()
    {
        _post(() =>
        {
            foreach (var entry in _entries.ToList())
            {
                if (entry.IsRunning) continue;
                _entries.Remove(entry);
                _handles.TryRemove(entry.Id, out _);
            }
            AfterMutate();
        });
    }

    /// <summary>测试/诊断：把某条目的待投递输出立即落 UI（不等 100 ms 合批）。</summary>
    internal void FlushPending(string? id = null)
    {
        foreach (var handle in _handles.Values)
        {
            if (id is not null && !string.Equals(handle.Entry.Id, id, StringComparison.Ordinal)) continue;
            Flush(handle);
        }
    }

    /// <summary>测试/诊断：在 UI 线程跑一次「耗时刷新」（正常由 1 s 计时器驱动）。</summary>
    internal void RefreshElapsedForTest() => _post(Tick);

    // ─────────────────────────── 句柄 ───────────────────────────

    private void AddEntry(Handle handle)
    {
        if (_disposed) return;
        _entries.Insert(0, handle.Entry);
        TrimEntries();
        StartTicker();
        AfterMutate();
    }

    private void AppendText(Handle handle, string text)
    {
        if (_disposed || text.Length == 0) return;
        lock (handle.Gate)
        {
            if (handle.Completed) return;
            handle.Pending.Append(text);
            handle.PendingBytes += Encoding.UTF8.GetByteCount(text);
        }
        if (handle.PendingBytes >= BatchBytes) Flush(handle);
        else ScheduleFlush(handle);
    }

    private void ScheduleFlush(Handle handle)
    {
        lock (handle.Gate)
        {
            if (handle.FlushScheduled) return;
            handle.FlushScheduled = true;
        }
        _ = Task.Delay(BatchMs).ContinueWith(_ => Flush(handle), TaskScheduler.Default);
    }

    private void Flush(Handle handle)
    {
        lock (handle.Gate)
        {
            handle.FlushScheduled = false;
            if (handle.Pending.Length == 0) return;
        }
        // 合批文本留到落 UI 时才取走：中途不存在「已从 Pending 取出、尚未应用」的窗口，
        // 退出时 Complete / FlushPending 都能看到全部待投递输出。
        _post(() => ApplyPending(handle));
    }

    private void ApplyPending(Handle handle)
    {
        string text;
        lock (handle.Gate)
        {
            if (handle.Pending.Length == 0) return;
            text = handle.Pending.ToString();
            handle.Pending.Clear();
            handle.PendingBytes = 0;
        }
        ApplyAppend(handle.Entry, text);
    }

    private void Complete(Handle handle, int? exitCode, AgentTerminalOutcome outcome)
    {
        lock (handle.Gate)
        {
            if (handle.Completed) return;
            handle.Completed = true;
        }
        // 退出事件可能早于最后一块输出：先同步冲一次 pending，再落终态。
        string? pending = null;
        lock (handle.Gate)
        {
            if (handle.Pending.Length > 0)
            {
                pending = handle.Pending.ToString();
                handle.Pending.Clear();
                handle.PendingBytes = 0;
            }
        }
        _post(() =>
        {
            if (pending is { Length: > 0 }) ApplyAppend(handle.Entry, pending);
            ApplyComplete(handle.Entry, exitCode, outcome);
        });
    }

    private void ApplyAppend(AgentTerminalEntry entry, string text)
    {
        if (!_entries.Contains(entry)) return; // 已清除条目：迟到输出丢弃
        entry.OutputBytes += Encoding.UTF8.GetByteCount(text);
        var combined = entry.OutputTail + text;
        var (tail, trimmed) = TruncateTail(combined, MaxTailBytes);
        entry.TailBytes = Encoding.UTF8.GetByteCount(tail);
        entry.OutputTail = tail;
        if (trimmed) entry.OutputTruncated = true;
        TrimTotalTails();
        // 抽屉展开时持续滚底：DrawerText 变了但滚动条不会自己跟。
        if (entry.IsExpanded) OutputAppended?.Invoke(entry);
    }

    private void ApplyComplete(AgentTerminalEntry entry, int? exitCode, AgentTerminalOutcome outcome)
    {
        if (!_entries.Contains(entry)) return;
        entry.ExitCode = exitCode;
        entry.State = outcome switch
        {
            AgentTerminalOutcome.Killed => AgentTerminalState.Killed,
            AgentTerminalOutcome.TimedOut => AgentTerminalState.TimedOut,
            AgentTerminalOutcome.Failed => AgentTerminalState.Failed,
            AgentTerminalOutcome.Exited => AgentTerminalState.Exited,
            _ => AgentTerminalState.Exited,
        };
        entry.Elapsed = DateTimeOffset.Now - entry.StartedAt;
        if (!entry.IsRunning) entry.StopRequested = false;
        if (RunningCount == 0) StopTicker();
        // 运行项完成时才第一次变成「可淘汰」：200 条裁剪必须在这里再跑一次，
        // 否则 200 个运行项先后结束后会长期停留在 201+ 条。
        TrimEntries();
        TrimTotalTails();
        AfterMutate();
    }

    private void TrimEntries()
    {
        while (_entries.Count > MaxEntries)
        {
            var victim = _entries.LastOrDefault(e => !e.IsRunning);
            if (victim is null)
            {
                _log?.Invoke($"[terminal] 条目数 {_entries.Count} 超过 {MaxEntries}，全部运行中：保留不淘汰");
                break;
            }
            _entries.Remove(victim);
            _handles.TryRemove(victim.Id, out _);
        }
    }

    /// <summary>全局 tail 上限 2 MB：先清最早的已完成条目，全是运行项时裁最旧 tail。</summary>
    private void TrimTotalTails()
    {
        long Total() { long sum = 0; foreach (var e in _entries) sum += e.TailBytes; return sum; }
        var guard = 0;
        while (Total() > MaxTotalTailBytes && guard++ < 1000)
        {
            var victim = _entries.LastOrDefault(e => !e.IsRunning && e.TailBytes > 0);
            if (victim is not null)
            {
                _entries.Remove(victim);
                _handles.TryRemove(victim.Id, out _);
                continue;
            }
            var oldestRunning = _entries.LastOrDefault(e => e.TailBytes > 0);
            if (oldestRunning is null) break;
            oldestRunning.TailBytes = 0;
            oldestRunning.OutputTail = "";
            oldestRunning.OutputTruncated = true;
        }
    }

    private void AfterMutate()
    {
        StartTickerIfNeeded();
        Changed?.Invoke();
    }

    private void StartTicker()
    {
        lock (_gate)
        {
            if (_ticker is not null || _disposed) return;
            _ticker = new Timer(_ => _post(Tick), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    private void StartTickerIfNeeded()
    {
        if (RunningCount > 0) StartTicker();
        else StopTicker();
    }

    private void StopTicker()
    {
        lock (_gate)
        {
            _ticker?.Dispose();
            _ticker = null;
        }
    }

    private void Tick()
    {
        if (_disposed) return;
        var running = 0;
        var now = DateTimeOffset.Now;
        foreach (var entry in _entries)
        {
            if (!entry.IsRunning) continue;
            running++;
            entry.Elapsed = now - entry.StartedAt;
        }
        if (running == 0) StopTicker();
    }

    private static (string Tail, bool Trimmed) TruncateTail(string text, int maxBytes)
    {
        if (text.Length == 0) return ("", false);
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes <= maxBytes) return (text, false);
        // 从尾部往前按完整字符累加（不劈开代理对 / 多字节字符）。
        var start = text.Length;
        var used = 0;
        while (start > 0)
        {
            var step = start >= 2 && char.IsSurrogatePair(text[start - 2], text[start - 1]) ? 2 : 1;
            var size = Encoding.UTF8.GetByteCount(text.AsSpan(start - step, step));
            if (used + size > maxBytes) break;
            used += size;
            start -= step;
        }
        return (text[start..], true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAll();
        StopTicker();
        _handles.Clear();
    }

    private sealed class Handle(AgentTerminals owner, AgentTerminalEntry entry) : IAgentTerminalHandle
    {
        internal readonly object Gate = new();
        internal readonly StringBuilder Pending = new();
        internal bool FlushScheduled;
        internal int PendingBytes;
        internal bool Completed;
        private Func<bool>? _stop;
        private int _stopInvoked;

        public AgentTerminalEntry Entry { get; } = entry;

        public string Id => Entry.Id;

        public void Append(string text) => owner.AppendText(this, text);

        public void SetStop(Func<bool> stop)
        {
            Func<bool>? immediate = null;
            lock (Gate)
            {
                _stop = stop;
                if (Volatile.Read(ref _stopInvoked) == 1) immediate = stop;
            }
            if (immediate is not null)
            {
                // 停止请求先于回调注册：现在补执行。失败必须撤回「正在停止」，否则条目会永久停在
                // StopRequested（用户以为已下发，实际进程未动）。
                var ok = false;
                try { ok = immediate(); } catch { ok = false; }
                if (!ok)
                {
                    CancelStopRequest();
                    owner._log?.Invoke($"[terminal] stop {Id} 失败：晚挂回调拒绝或无法终止进程");
                }
            }
        }

        internal Func<bool>? RequestStop()
        {
            if (Interlocked.Exchange(ref _stopInvoked, 1) == 1) return null;
            owner._post(() => Entry.StopRequested = true);
            lock (Gate) return _stop;
        }

        internal void CancelStopRequest()
        {
            Interlocked.Exchange(ref _stopInvoked, 0);
            owner._post(() => Entry.StopRequested = false);
        }

        public void Complete(int? exitCode, AgentTerminalOutcome outcome) =>
            owner.Complete(this, exitCode, outcome);
    }
}
