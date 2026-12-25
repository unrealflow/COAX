using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 一轮 agent 运行（= 宿主代为执行的一条终端命令）的状态。与
/// <c>Services.AgentTerminalState</c> 一一对应，但不引用它，方便宿主换实现。
/// </summary>
public enum AgentRunTurnState
{
    /// <summary>正在执行（含「已请求停止、等进程退出」）。</summary>
    Running,

    /// <summary>正常退出（退出码 0 或缺省）。</summary>
    Ok,

    /// <summary>失败：状态为 Failed，或退出码非零。</summary>
    Failed,

    /// <summary>被用户 / 宿主中止。</summary>
    Aborted,

    /// <summary>超时。</summary>
    TimedOut,
}

/// <summary>
/// 一轮运行的只读快照。宿主把 <c>AgentTerminalEntry</c>（命令级）投影成它，
/// 本页只负责排字，不读窗口静态资源、不碰任何服务实例。
/// </summary>
public sealed record AgentRunTurnSnapshot
{
    /// <summary>稳定标识（宿主侧条目 id）。刷新时按它做原地更新，长列表不会整表重建。</summary>
    public required string Id { get; init; }

    /// <summary>条目名。ChatACP 口径：有使用描述时 <c>Run: 说明</c>，否则 <c>Run 程序名</c>。</summary>
    public required string Title { get; init; }

    /// <summary>完整命令文本，只做悬浮提示。</summary>
    public string? Detail { get; init; }

    /// <summary><c>run</c> / <c>ACP</c>，与条带时期的 OriginLabel 同义。</summary>
    public string OriginLabel { get; init; } = "run";

    /// <summary>工作区名（宿主已折叠成短名）。</summary>
    public string WorkspaceLabel { get; init; } = "";

    public AgentRunTurnState State { get; init; }

    /// <summary>退出码；运行中与超时为空。</summary>
    public int? ExitCode { get; init; }

    /// <summary>已点停止、正在等进程退出。只影响运行中的文案。</summary>
    public bool StopRequested { get; init; }

    /// <summary>本轮开始时刻。</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>已持续时长。运行中由宿主每秒刷新，结束后停在最后一帧。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>原始输出尾部（可选）。没有 <see cref="DrawerText"/> 时本页自己从它取摘要。</summary>
    public string? OutputTail { get; init; }

    /// <summary>宿主清洗过（去 ANSI / 截行）的抽屉文本；为空时本页从 <see cref="OutputTail"/> 现算。</summary>
    public string? DrawerText { get; init; }

    public long OutputBytes { get; init; }

    /// <summary>输出抽屉是否展开。</summary>
    public bool IsExpanded { get; init; }

    /// <summary>宿主此刻允许停止（运行中且未被要求停止）。</summary>
    public bool CanStop { get; init; }
}

/// <summary>
/// 当前会话的只读快照：会话头 + 本轮会话的全部运行轮次。
/// 轮次按新到旧排列与宿主集合一致（<c>AgentTerminals.AddEntry</c> 用 <c>Insert(0, …)</c>）。
/// </summary>
public sealed record AgentRunSessionSnapshot
{
    public string SessionId { get; init; } = "";

    /// <summary>会话标题；空则页头退回「Agent 运行记录」。</summary>
    public string Title { get; init; } = "";

    public string AgentName { get; init; } = "";

    public string ModelName { get; init; } = "";

    /// <summary>状态文案（<c>SessionRuntime.StatusText</c>），空则「就绪」。</summary>
    public string StatusText { get; init; } = "";

    /// <summary>状态机取值（<c>SessionRuntime.StatusState</c>）：ready / running / error / idle。</summary>
    public string StatusState { get; init; } = "ready";

    /// <summary>已完成的对话回合数（<c>SessionRuntime.TurnSeq</c>）。</summary>
    public int TurnSeq { get; init; }

    public bool Busy { get; init; }

    /// <summary>复核回路是否开着（<c>SessionRuntime.AutoContinues</c>）。</summary>
    public bool AutoContinues { get; init; }

    /// <summary>上下文用量文案（<c>SessionRuntime.UsageText</c>）。</summary>
    public string UsageText { get; init; } = "";

    public IReadOnlyList<AgentRunTurnSnapshot> Turns { get; init; } = Array.Empty<AgentRunTurnSnapshot>();
}

/// <summary>宿主侧数据源。也可不用它，直接调 <see cref="AgentRunPageViewModel.Apply"/>。</summary>
public interface IAgentRunSource
{
    AgentRunSessionSnapshot? Snapshot { get; }

    event EventHandler? Changed;
}

/// <summary>宿主侧动作：本页只有按钮，不持有服务实例。</summary>
public interface IAgentRunActions
{
    void StopTurn(string turnId);

    void ToggleTurnOutput(string turnId);

    void ClearCompletedTurns();
}

/// <summary>
/// 一行运行轮次的展示模型。属性走变更通知：运行中的耗时每秒刷，
/// 刷新时按 <see cref="Id"/> 原地赋值，容器不会被回收重建。
/// </summary>
public sealed partial class AgentRunTurnRow : ObservableObject
{
    public AgentRunTurnRow(AgentRunTurnSnapshot snapshot, int index)
    {
        Id = snapshot.Id;
        Apply(snapshot, index);
    }

    /// <summary>宿主侧稳定标识（<c>AgentTerminalEntry.Id</c>）。</summary>
    public string Id { get; }

    // 上一次算摘要用的输出实例：每秒刷新时字符串引用没变就不重复去 ANSI / 拆行。
    private string? _tailSeen;
    private string? _drawerSeen;

    /// <summary>1 起的显示序号，最新一轮是 1。</summary>
    [ObservableProperty]
    private int _index;

    [ObservableProperty]
    private string _indexText = "";

    [ObservableProperty]
    private string _title = "";

    /// <summary>完整命令，只做悬浮提示。</summary>
    [ObservableProperty]
    private string _detail = "";

    [ObservableProperty]
    private string _glyph = "●";

    /// <summary>「12:04:05 → 12:04:18」，运行中收尾是省略号。</summary>
    [ObservableProperty]
    private string _rangeText = "";

    /// <summary>「1.8s」/「2m03s」，运行中是「进行中 12s」。</summary>
    [ObservableProperty]
    private string _durationText = "";

    /// <summary>状态 + 退出码 + 耗时，与条带时期的 StatusText 同形。</summary>
    [ObservableProperty]
    private string _stateText = "";

    /// <summary>第二行的合并信息：「12:04:05 → 12:04:18 · 1.8s · 1.2 KB · Coax · run」。</summary>
    [ObservableProperty]
    private string _metaText = "";

    [ObservableProperty]
    private string _originLabel = "run";

    [ObservableProperty]
    private string _workspaceLabel = "";

    /// <summary>产出一句话摘要：输出里最后一行非空文本（去 ANSI、折空白、clamp 120）。</summary>
    [ObservableProperty]
    private string _outputSummary = "";

    [ObservableProperty]
    private bool _hasOutputSummary;

    [ObservableProperty]
    private string _outputBytesText = "";

    [ObservableProperty]
    private string _drawerText = "";

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isOk;

    [ObservableProperty]
    private bool _isAborted;

    [ObservableProperty]
    private bool _isFailed;

    [ObservableProperty]
    private bool _isTimedOut;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _canStop;

    /// <summary>按快照原地刷新。生成的 setter 自带相等判断，重复赋值不触发通知。</summary>
    internal void Apply(AgentRunTurnSnapshot snapshot, int index)
    {
        Index = index;
        IndexText = $"#{index}";
        Title = snapshot.Title;
        Detail = snapshot.Detail ?? "";
        OriginLabel = snapshot.OriginLabel;
        WorkspaceLabel = snapshot.WorkspaceLabel;
        IsRunning = snapshot.State == AgentRunTurnState.Running;
        IsOk = snapshot.State == AgentRunTurnState.Ok;
        IsFailed = snapshot.State == AgentRunTurnState.Failed;
        IsAborted = snapshot.State == AgentRunTurnState.Aborted;
        IsTimedOut = snapshot.State == AgentRunTurnState.TimedOut;
        Glyph = snapshot.State switch
        {
            AgentRunTurnState.Running => snapshot.StopRequested ? "◐" : "●",
            AgentRunTurnState.Ok => "✓",
            AgentRunTurnState.Aborted => "✕",
            AgentRunTurnState.TimedOut => "⏱",
            _ => "✕",
        };

        var end = snapshot.StartedAt + snapshot.Elapsed;
        RangeText = IsRunning
            ? $"{Clock(snapshot.StartedAt)} → …"
            : $"{Clock(snapshot.StartedAt)} → {Clock(end)}";
        DurationText = IsRunning ? $"Running {Duration(snapshot.Elapsed)}" : Duration(snapshot.Elapsed);
        StateText = snapshot.State switch
        {
            AgentRunTurnState.Running => snapshot.StopRequested ? "Stopping" : "Running",
            AgentRunTurnState.Ok => "Exited",
            AgentRunTurnState.Aborted => "Aborted",
            AgentRunTurnState.TimedOut => "Timed out",
            _ => "Failed",
        };
        if (snapshot.ExitCode is { } code) StateText = $"{StateText} {code}";

        OutputBytesText = Bytes(snapshot.OutputBytes);
        if (!ReferenceEquals(_tailSeen, snapshot.OutputTail) ||
            !string.Equals(_drawerSeen, snapshot.DrawerText, StringComparison.Ordinal))
        {
            _tailSeen = snapshot.OutputTail;
            _drawerSeen = snapshot.DrawerText;
            DrawerText = Drawer(snapshot);
            OutputSummary = Summarize(snapshot.DrawerText ?? snapshot.OutputTail);
            HasOutputSummary = OutputSummary.Length > 0;
        }

        IsExpanded = snapshot.IsExpanded;
        CanStop = snapshot.CanStop && IsRunning;

        var meta = new List<string>(5) { RangeText, DurationText };
        if (snapshot.OutputBytes > 0) meta.Add(OutputBytesText);
        if (WorkspaceLabel.Length > 0) meta.Add(WorkspaceLabel);
        if (OriginLabel.Length > 0) meta.Add(OriginLabel);
        MetaText = string.Join(" · ", meta);
    }

    private static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalSeconds < 60) return span.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m{span.Seconds:00}s";
        return $"{(int)span.TotalHours}h{span.Minutes:00}m";
    }

    private static string Bytes(long bytes)
    {
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
        return (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
    }

    private static string Drawer(AgentRunTurnSnapshot snapshot)
    {
        if (!string.IsNullOrEmpty(snapshot.DrawerText)) return snapshot.DrawerText;
        if (string.IsNullOrEmpty(snapshot.OutputTail)) return "(no output)";
        // 宿主没给清洗好的文本时，这里只做最小去 ANSI + 取尾部 200 行，与条带时期同口径。
        var plain = AnsiStripper.Strip(snapshot.OutputTail).Replace("\r\n", "\n").TrimEnd('\n');
        var lines = plain.Split('\n');
        var tail = lines.Length <= 200 ? lines : lines[^200..];
        return string.Join('\n', tail).Replace("\r", "");
    }

    private static string Summarize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var plain = AnsiStripper.Strip(text).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = plain.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length > 0) return Clamp(line, 120);
        }

        return "";
    }

    private static string Clamp(string text, int max)
    {
        var sb = new StringBuilder(Math.Min(text.Length, max + 1));
        var lastWasSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace) sb.Append(' ');
                lastWasSpace = true;
                continue;
            }

            sb.Append(ch);
            lastWasSpace = false;
            if (sb.Length > max) break;
        }

        var flat = sb.ToString().TrimEnd();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}

/// <summary>
/// 「Agent 运行」页的视图模型：只做数据整形（会话头、轮次、起止、状态、耗时、产出摘要）。
/// 不引用 <c>MainWindowViewModel</c>，宿主通过 <see cref="Apply"/> 或 <see cref="IAgentRunSource"/> 喂数据。
/// </summary>
public sealed partial class AgentRunPageViewModel : ObservableObject, IPaneFreezable
{
    /// <summary>D4：非活动工作区期间不再投影；解冻时用当前快照补一次。</summary>
    private bool _frozen;
    private bool _deferred;

    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (!value && _deferred) OnSourceChanged(_source, EventArgs.Empty);
        }
    }

    public void ReleaseResources() => Detach();

    private IAgentRunSource? _source;
    private IAgentRunActions? _actions;
    private Action<Action>? _dispatch;

    /// <summary>轮次行。按 Id 原地更新，顺序与宿主集合一致（新到旧）。</summary>
    public ObservableCollection<AgentRunTurnRow> Turns { get; } = new();

    [ObservableProperty]
    private string _headerTitle = "Agent Runs";

    /// <summary>「12 条 · 运行 1 · 自动续跑」。</summary>
    [ObservableProperty]
    private string _headerSummary = "";

    /// <summary>「grok · grok-4.7 · 第 5 轮」。</summary>
    [ObservableProperty]
    private string _sessionLine = "";

    /// <summary>「12:03:00 → 12:06:12 · 共 3m12s」。</summary>
    [ObservableProperty]
    private string _timingText = "";

    [ObservableProperty]
    private string _usageText = "";

    /// <summary>有上下文用量时才显示用量列，窄面板不浪费一格。</summary>
    [ObservableProperty]
    private bool _hasUsage;

    [ObservableProperty]
    private string _sessionStatusText = "Ready";

    [ObservableProperty]
    private bool _isSessionRunning;

    [ObservableProperty]
    private bool _isSessionError;

    [ObservableProperty]
    private string _emptyTitle = "No runs yet";

    [ObservableProperty]
    private string _emptyHint = "Terminal commands the agent runs through the host are listed here by turn; your own terminals are in the Terminal tab.";

    /// <summary>当前选中的轮次（宿主可用来恢复上次位置）。</summary>
    [ObservableProperty]
    private string? _selectedTurnId;

    /// <summary>需要把某一轮滚进视口时触发，参数是 <see cref="Turns"/> 下标。</summary>
    public event Action<int>? ScrollToTurnRequested;

    public bool HasTurns => Turns.Count > 0;

    public bool IsEmpty => Turns.Count == 0;

    /// <summary>
    /// 宿主接线入口。给了 <paramref name="source"/> 就订阅它；<paramref name="dispatch"/> 用来把
    /// 后台线程的变更送回 UI 线程（宿主通常把后台变更 Post 回 UI 线程）。
    /// </summary>
    public void Attach(IAgentRunSource? source, IAgentRunActions? actions = null, Action<Action>? dispatch = null)
    {
        Detach();
        _source = source;
        _actions = actions;
        _dispatch = dispatch;
        if (_source is null)
        {
            Apply(null);
            return;
        }

        _source.Changed += OnSourceChanged;
        Apply(_source.Snapshot);
    }

    /// <summary>解绑数据源与动作。控件被移出可视树时应调用。</summary>
    public void Detach()
    {
        if (_source is not null) _source.Changed -= OnSourceChanged;
        _source = null;
        _actions = null;
        _dispatch = null;
    }

    private void OnSourceChanged(object? sender, EventArgs e)
    {
        var source = _source;
        if (source is null) return;
        // D4：后台工作区只记脏，切回（解冻）时补一次投影。
        if (_frozen)
        {
            _deferred = true;
            return;
        }
        _deferred = false;
        var dispatch = _dispatch;
        if (dispatch is null) Apply(source.Snapshot);
        else dispatch(() => Apply(_source?.Snapshot));
    }

    /// <summary>整体刷新。为空快照时回到空态。</summary>
    public void Apply(AgentRunSessionSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            Turns.Clear();
            HeaderTitle = "Agent Runs";
            HeaderSummary = "";
            SessionLine = "";
            TimingText = "";
            UsageText = "";
            HasUsage = false;
            SessionStatusText = "Ready";
            IsSessionRunning = false;
            IsSessionError = false;
            OnPropertyChanged(nameof(HasTurns));
            OnPropertyChanged(nameof(IsEmpty));
            return;
        }

        var turns = snapshot.Turns;
        Rebuild(turns);

        var running = 0;
        var total = TimeSpan.Zero;
        DateTimeOffset? first = null;
        DateTimeOffset? last = null;
        for (var i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            if (turn.State == AgentRunTurnState.Running) running++;
            total += turn.Elapsed;
            if (first is null || turn.StartedAt < first) first = turn.StartedAt;
            var end = turn.StartedAt + turn.Elapsed;
            if (last is null || end > last) last = end;
        }

        HeaderTitle = string.IsNullOrWhiteSpace(snapshot.Title) ? "Agent Runs" : snapshot.Title.Trim();
        HeaderSummary = turns.Count == 0
            ? "No runs yet"
            : $"{turns.Count} runs · {running} running" + (snapshot.AutoContinues ? " · auto-continue" : "");

        var agent = string.IsNullOrWhiteSpace(snapshot.AgentName) ? "No agent connected" : snapshot.AgentName.Trim();
        var model = snapshot.ModelName?.Trim();
        var turnText = snapshot.TurnSeq > 0 ? $"Turn {snapshot.TurnSeq}" : "New session";
        SessionLine = string.IsNullOrEmpty(model) || model.Equals(agent, StringComparison.OrdinalIgnoreCase)
            ? $"{agent} · {turnText}"
            : $"{agent} · {model} · {turnText}";

        SessionStatusText = string.IsNullOrWhiteSpace(snapshot.StatusText)
            ? (snapshot.Busy ? "Running" : "Ready")
            : snapshot.StatusText.Trim();
        IsSessionRunning = snapshot.Busy
            || string.Equals(snapshot.StatusState, "running", StringComparison.OrdinalIgnoreCase);
        IsSessionError = string.Equals(snapshot.StatusState, "error", StringComparison.OrdinalIgnoreCase);

        TimingText = first is null || last is null || turns.Count == 0
            ? ""
            : $"{first.Value.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)} → " +
              $"{last.Value.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)} · total {Span(total)}";

        UsageText = snapshot.UsageText?.Trim() ?? "";
        HasUsage = UsageText.Length > 0;
        OnPropertyChanged(nameof(HasTurns));
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>滚到某一轮并反馈给视图。</summary>
    public void SelectTurn(string? turnId)
    {
        SelectedTurnId = turnId;
        var index = IndexOfTurn(turnId);
        if (index >= 0) ScrollToTurnRequested?.Invoke(index);
    }

    public int IndexOfTurn(string? turnId)
    {
        if (string.IsNullOrEmpty(turnId)) return -1;
        for (var i = 0; i < Turns.Count; i++)
            if (string.Equals(Turns[i].Id, turnId, StringComparison.Ordinal))
                return i;
        return -1;
    }

    [RelayCommand]
    private void StopTurn(AgentRunTurnRow? row)
    {
        if (row is null || !row.CanStop) return;
        _actions?.StopTurn(row.Id);
    }

    [RelayCommand]
    private void ToggleTurn(AgentRunTurnRow? row)
    {
        if (row is null) return;
        _actions?.ToggleTurnOutput(row.Id);
    }

    [RelayCommand]
    private void ClearCompleted() => _actions?.ClearCompletedTurns();

    /// <summary>
    /// 按 Id 差量合并：新增插到对应下标、消失的移除、仍在的原地重新赋值、顺序变化用 Move。
    /// 这样长列表刷新只动受影响的容器，滚动位置也不会跳。
    /// </summary>
    private void Rebuild(IReadOnlyList<AgentRunTurnSnapshot> snapshot)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < snapshot.Count; i++) wanted.Add(snapshot[i].Id);

        for (var i = Turns.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Turns[i].Id))
                Turns.RemoveAt(i);

        for (var i = 0; i < snapshot.Count; i++)
        {
            var id = snapshot[i].Id;
            var at = -1;
            for (var k = 0; k < Turns.Count; k++)
            {
                if (!string.Equals(Turns[k].Id, id, StringComparison.Ordinal)) continue;
                at = k;
                break;
            }

            if (at < 0)
            {
                Turns.Insert(i, new AgentRunTurnRow(snapshot[i], i + 1));
                continue;
            }

            if (at != i) Turns.Move(at, i);
            Turns[i].Apply(snapshot[i], i + 1);
        }
    }

    private static string Span(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalSeconds < 60) return span.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m{span.Seconds:00}s";
        return $"{(int)span.TotalHours}h{span.Minutes:00}m";
    }
}

/// <summary>去掉 CSI / OSC 转义序列。只用于显示层，不改宿主保存的原文。</summary>
internal static class AnsiStripper
{
    public static string Strip(string text)
    {
        if (text.IndexOf('\u001b') < 0) return text;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch != '\u001b')
            {
                sb.Append(ch);
                continue;
            }

            if (i + 1 >= text.Length) break;
            if (text[i + 1] == '[')
            {
                i += 2;
                while (i < text.Length && !(text[i] >= '@' && text[i] <= '~')) i++;
                continue;
            }

            i++; // ESC + 单字符（例如 OSC 起始的 ] 由后续扫掉）
        }

        return sb.ToString();
    }
}
