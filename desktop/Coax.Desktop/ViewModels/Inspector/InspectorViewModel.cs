using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using ChatACP.WorkerServer.Core;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Inspector（报文检查器）对外部的依赖（plan §2.3 / Phase 3 第 5 步）：
/// 会话运行时、worker 池与窗口侧浮层开关都经这里，子 VM 不直接持有窗口 VM。
/// </summary>
public interface IInspectorHost
{
    IUiDispatcher Ui { get; }

    /// <summary>窗口内全部会话运行时（含后台工作区）：每条会话一条独立报文通道。</summary>
    IReadOnlyList<SessionRuntime> SessionRuntimes { get; }

    SessionRuntime? ActiveSession { get; }

    bool IsBusy { get; }

    /// <summary>检查器面板是否可见：不可见时 worker 状态变化只保留通道行，不重建时间线。</summary>
    bool InspectorOpen { get; }

    /// <summary>当前工作区是否已建运行时（决定是否列出「MCP 审计」通道）。</summary>
    bool RuntimeBuilt { get; }

    /// <summary>报文归档文件路径（未启用 --wire-log 时为 null）。</summary>
    string? WireLogPath { get; }

    IReadOnlyList<WorkerListItem> ListWorkers();

    /// <summary>一条会话的主通道 id（与 WireTap 写入时一致）。</summary>
    string ChannelIdFor(SessionRuntime runtime);

    void ShowToast(string text);

    void CopyText(string text);
}

/// <summary>
/// 中区 Inspector 报文检查器（plan §2.3 / Phase 3 第 5 步）：通道列表、时间线、详情卡、
/// 步骤胶囊与运行日志。窗口 VM 保留同名转发属性 / 命令，AXAML 绑定与探针读取路径不变。
/// F8 的 MCP 工具面审计经 <see cref="NoteAudit"/> 汇入「MCP 审计」通道，与运行日志分列。
/// </summary>
public sealed partial class InspectorViewModel : ObservableObject
{
    private readonly IInspectorHost _host;

    public InspectorViewModel(IInspectorHost host) => _host = host;

    public const int WireLineLimit = 400;

    /// <summary>Inspector 通道 id：主会话 / worker（前缀 + workerId）/ 应用诊断日志 / MCP 审计。</summary>
    public const string PrimaryChannelId = "primary";

    public const string WorkerPrefix = "worker:";

    public const string AppChannelId = "app";

    public const string AuditChannelId = "mcp-audit";

    /// <summary>Inspector 时间线：当前选中通道的报文（最新在上）。</summary>
    public ObservableCollection<WireLine> WireLines { get; } = [];

    /// <summary>Inspector 左导航的报文通道（nx `.ins-nav-item`）。</summary>
    public ObservableCollection<InsChannelRow> InsChannels { get; } = [];

    /// <summary>Inspector 详情卡的键值行（nx `.ins-kv`）。</summary>
    public ObservableCollection<InsKvRow> InsKv { get; } = [];

    /// <summary>Inspector 的步骤胶囊：按 ACP 方法族计数（nx `.ins-step-pill`）。</summary>
    public ObservableCollection<InsStepRow> InsSteps { get; } = [];

    /// <summary>每个通道的报文全量（时间线只显示当前选中通道；nx `.ins-timeline`）。</summary>
    private readonly Dictionary<string, List<WireLine>> _insByChannel = new(StringComparer.Ordinal);

    /// <summary>进程/报文/厂商通知等诊断日志：只在 inspector 里呈现，避免污染会话流。</summary>
    public ObservableCollection<LogRow> Diagnostics { get; } = [];

    /// <summary>已缓存的通道数（探针：切工作区后应归零）。</summary>
    public int BufferCount => _insByChannel.Count;

    /// <summary>是否有选中通道（`.ins-runview` 与 `.ins-empty` 的切换开关）。</summary>
    public bool HasInsSelection => SelectedInsChannel is not null;

    public bool NoInsSelection => SelectedInsChannel is null;

    public bool InsStateOk => InsStateKey == "ok";

    public bool InsStateRunning => InsStateKey == "running";

    public bool InsStateError => InsStateKey == "error";

    /// <summary>选中通道没有报文（nx `.ins-timeline-empty`）。</summary>
    public bool InsTimelineEmpty => WireLines.Count == 0;

    public bool HasInsEvents => WireLines.Count > 0;

    /// <summary>报文归档路径（nx `.ins-footer-filetext`）。</summary>
    public string InsArchiveText => _host.WireLogPath ?? "Not enabled (no --wire-log directory)";

    /// <summary>Inspector 头部状态胶囊的文案与状态键（nx `.ins-pill[data-state]`）。</summary>
    [ObservableProperty]
    private string _insStateText = "Disconnected";

    [ObservableProperty]
    private string _insStateKey = "idle";

    /// <summary>Inspector 头部计数文本（nx `.ins-counts`）。</summary>
    [ObservableProperty]
    private string _insCountsText = "";

    /// <summary>详情卡的运行标题 / 元信息（nx `.ins-run-name` / `.ins-run-meta`）。</summary>
    [ObservableProperty]
    private string _insRunName = "";

    [ObservableProperty]
    private string _insRunMeta = "";

    /// <summary>选中的通道（nx `.ins-nav-item[data-selected]`）。</summary>
    [ObservableProperty]
    private InsChannelRow? _selectedInsChannel;

    /// <summary>底部反馈（nx `.ins-footer-note`）。</summary>
    [ObservableProperty]
    private string _insFooterNote = "";

    /// <summary>时间线是否被条数上限截断（nx `.ins-timeline-more`）。</summary>
    [ObservableProperty]
    private bool _hasInsTimelineMore;

    partial void OnSelectedInsChannelChanged(InsChannelRow? value) => RebuildInsDetail();

    partial void OnInsStateKeyChanged(string value)
    {
        OnPropertyChanged(nameof(InsStateOk));
        OnPropertyChanged(nameof(InsStateRunning));
        OnPropertyChanged(nameof(InsStateError));
    }

    /// <summary>切工作区 / 建运行时前清空投影：通道行与报文桶都属于上一块工作区。</summary>
    public void Reset()
    {
        InsChannels.Clear();
        _insByChannel.Clear();
        RefreshInsHeader();
    }

    /// <summary>重建 Inspector 左导航的通道列表（打开面板 / 手动刷新时调用）。</summary>
    public void RefreshChannels()
    {
        var selectedId = SelectedInsChannel?.Id;
        InsChannels.Clear();
        // 每条会话一条主通道：并行会话（含别的页签里跑着的）各自有独立时间线。
        foreach (var runtime in _host.SessionRuntimes)
        {
            InsChannels.Add(MakeInsChannel(_host.ChannelIdFor(runtime),
                "Session · " + Truncate(runtime.TrajectoryTitle, 18), "session", PrimaryInsSub(runtime),
                runtime.Busy ? "running" : "done", false));
        }
        if (_host.SessionRuntimes.Count == 0)
        {
            InsChannels.Add(MakeInsChannel(PrimaryChannelId, "Session", "session", "Agent not started", "done", false));
        }
        foreach (var worker in _host.ListWorkers())
        {
            InsChannels.Add(MakeInsChannel(WorkerPrefix + worker.WorkerId, worker.Label, "worker",
                WorkerInsSub(worker), WorkerInsDotKey(worker), worker.PendingPermission));
        }
        InsChannels.Add(MakeInsChannel(AppChannelId, "Runtime Log", "app",
            "process / theme / vendor notices", "done", false));
        if (_host.RuntimeBuilt)
        {
            InsChannels.Add(MakeInsChannel(AuditChannelId, "MCP Audit", "mcp",
                "tool calls · capability · latency", "done", false));
        }

        // 不自动选中（nx 侧没点条目时 `.ins-main` 显示 `.ins-empty`）。
        SelectedInsChannel = InsChannels.FirstOrDefault(c => c.Id == selectedId);
        foreach (var channel in InsChannels) channel.IsSelected = channel.Id == SelectedInsChannel?.Id;
        PruneChannelBuffers();
        RefreshInsHeader();
    }

    /// <summary>
    /// 通道列表重建后丢掉已不可达的报文桶（会话 / worker 回收、切工作区后旧通道）。
    /// 时间线的数据源只剩当前列表里的通道，桶数不会随历史 worker 数增长。
    /// </summary>
    private void PruneChannelBuffers()
    {
        if (_insByChannel.Count == 0) return;
        var alive = InsChannels.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _insByChannel.Keys.Where(k => !alive.Contains(k)).ToList())
            _insByChannel.Remove(id);
    }

    /// <summary>
    /// 轻量刷新：只改副标题 / 状态点，并补上新出现的 worker。
    /// `WorkerPool.Changed` 每次流式分片都会触发（Apply 末尾），所以这里不重建通道列表与时间线。
    /// </summary>
    public void RefreshChannelsLight()
    {
        if (!_host.InspectorOpen) return;
        var workers = _host.ListWorkers();
        foreach (var worker in workers)
        {
            var id = WorkerPrefix + worker.WorkerId;
            var row = InsChannels.FirstOrDefault(c => c.Id == id);
            if (row is null)
            {
                row = MakeInsChannel(id, worker.Label, "worker", WorkerInsSub(worker), WorkerInsDotKey(worker),
                    worker.PendingPermission);
                // 固定顺序：主会话 → worker… → 运行日志 / 审计。
                InsChannels.Insert(Math.Max(1, InsChannels.Count - 2), row);
            }
            row.Sub = WorkerInsSub(worker);
            row.DotKey = WorkerInsDotKey(worker);
            row.PendingPermission = worker.PendingPermission;
        }
        var alive = workers.Select(w => WorkerPrefix + w.WorkerId).ToHashSet(StringComparer.Ordinal);
        for (var i = InsChannels.Count - 1; i >= 0; i--)
        {
            if (!InsChannels[i].Id.StartsWith(WorkerPrefix, StringComparison.Ordinal)) continue;
            if (alive.Contains(InsChannels[i].Id)) continue;
            if (SelectedInsChannel == InsChannels[i])
            {
                SelectedInsChannel = InsChannels.FirstOrDefault(c => c.Kind == "session");
            }
            _insByChannel.Remove(InsChannels[i].Id);
            InsChannels.RemoveAt(i);
        }
        RefreshInsHeader();
    }

    private InsChannelRow MakeInsChannel(string id, string title, string kind, string sub, string dotKey, bool perm)
        => new(id, title, kind)
        {
            Sub = sub,
            DotKey = dotKey,
            PendingPermission = perm,
            Count = _insByChannel.TryGetValue(id, out var list) ? list.Count : 0,
            IsSelected = id == SelectedInsChannel?.Id,
        };

    private string PrimaryInsSub(SessionRuntime? runtime = null)
    {
        runtime ??= _host.ActiveSession;
        if (runtime is null) return "Agent not started";
        var id = runtime.SessionId is { Length: > 0 } value ? Truncate(value, 26) : "No session";
        return (runtime.Busy ? "Turn running · " : "Ready · ") + id;
    }

    private string SessionInsText() =>
        _host.ActiveSession?.SessionId is { Length: > 0 } id ? Truncate(id, 26) : "No session";

    private static string WorkerInsSub(WorkerListItem worker)
    {
        var text = worker.Duty + " · " + worker.Status;
        if (worker.Busy) text += " · busy";
        if (!worker.CanWrite) text += " · read-only";
        return text;
    }

    private static string WorkerInsDotKey(WorkerListItem worker) =>
        worker.PendingPermission ? "perm"
        : worker.Status == "error" ? "err"
        : worker.Busy || worker.Status == "running" ? "running"
        : worker.Status == "starting" ? "starting"
        : "done";

    /// <summary>头部状态胶囊与计数（nx `.ins-pill` / `.ins-counts`）。</summary>
    private void RefreshInsHeader()
    {
        var total = _insByChannel.Values.Sum(v => v.Count);
        if (InsChannels.FirstOrDefault(c => c.Kind == "session") is { } primary)
        {
            primary.Sub = PrimaryInsSub();
            primary.DotKey = _host.IsBusy ? "running" : "done";
        }
        var hasError = InsChannels.Any(c => c.DotKey == "err");
        var busy = InsChannels.Any(c => c.DotKey is "running" or "starting");
        InsStateKey = hasError ? "error" : busy ? "running" : "ok";
        InsStateText = hasError ? "Error" : busy ? "Running" : "Ready";
        InsCountsText = $"{InsChannels.Count} channels · {total} frames";
        OnPropertyChanged(nameof(InsArchiveText));
    }

    /// <summary>选中通道后的详情（nx `.ins-runview`：run-header / card / usage / steps / timeline）。</summary>
    private void RebuildInsDetail()
    {
        var channel = SelectedInsChannel;
        WireLines.Clear();
        InsKv.Clear();
        InsSteps.Clear();
        InsFooterNote = "";
        HasInsTimelineMore = false;
        OnPropertyChanged(nameof(HasInsSelection));
        OnPropertyChanged(nameof(NoInsSelection));
        if (channel is null)
        {
            InsRunName = "";
            InsRunMeta = "";
            NotifyInsTimeline();
            return;
        }

        var list = _insByChannel.TryGetValue(channel.Id, out var cached) ? cached : [];
        foreach (var line in list.Take(WireLineLimit)) WireLines.Add(line);
        HasInsTimelineMore = list.Count >= WireLineLimit;

        var up = list.Count(l => l.IsOut);
        var err = list.Count(l => l.IsError);
        InsRunName = channel.Title;
        InsRunMeta = channel.Kind switch
        {
            "session" => "ACP session · " + channel.Sub,
            "worker" => "worker · " + channel.Sub,
            "mcp" => "MCP tool audit · " + channel.Sub,
            _ => "App diagnostics · " + channel.Sub,
        };
        InsKv.Add(new InsKvRow("Channel", channel.Kind));
        InsKv.Add(new InsKvRow("Frames", $"{list.Count} (up {up} · down {list.Count - up})"));
        InsKv.Add(new InsKvRow("Errors", err.ToString()));
        if (channel.Kind != "app") InsKv.Add(new InsKvRow("Session", channel.Kind == "session" ? channel.Sub : SessionInsText()));
        InsKv.Add(new InsKvRow("Archive", InsArchiveText));
        RefreshInsSteps();
        RefreshInsHeader();
        NotifyInsTimeline();
    }

    private void NotifyInsTimeline()
    {
        OnPropertyChanged(nameof(InsTimelineEmpty));
        OnPropertyChanged(nameof(HasInsEvents));
    }

    /// <summary>步骤胶囊：按 ACP 方法族分组计数，含错误的组按 err 着色。</summary>
    private void RefreshInsSteps()
    {
        InsSteps.Clear();
        if (SelectedInsChannel is not { } channel) return;
        if (!_insByChannel.TryGetValue(channel.Id, out var list) || list.Count == 0) return;
        foreach (var group in list.GroupBy(l => l.IsError ? "Errors" : MethodFamily(l.Method))
                                  .OrderByDescending(g => g.Count())
                                  .Take(8))
        {
            var dot = group.Any(l => l.IsError) ? "err" : group.Any(l => l.IsPhase) ? "running" : "done";
            InsSteps.Add(new InsStepRow(group.Key, dot, group.Count()));
        }
    }

    private static string MethodFamily(string method) => method switch
    {
        "" => "Diagnostic",
        "result/error" => "Response",
        "notification" => "Notification",
        _ => method,
    };

    /// <summary>把一条事件写进它的通道；该通道正被选中时，时间线同步插到最前面。</summary>
    public void Append(WireLine line)
    {
        if (!_insByChannel.TryGetValue(line.Channel, out var list))
        {
            list = [];
            _insByChannel[line.Channel] = list;
        }
        list.Insert(0, line);
        while (list.Count > WireLineLimit) list.RemoveAt(list.Count - 1);

        if (InsChannels.FirstOrDefault(c => c.Id == line.Channel) is { } channel) channel.Count = list.Count;
        if (SelectedInsChannel?.Id == line.Channel)
        {
            WireLines.Insert(0, line);
            while (WireLines.Count > WireLineLimit) WireLines.RemoveAt(WireLines.Count - 1);
            HasInsTimelineMore = WireLines.Count >= WireLineLimit;
            OnPropertyChanged(nameof(InsTimelineEmpty));
            OnPropertyChanged(nameof(HasInsEvents));
            RefreshInsSteps();
        }
        RefreshInsHeader();
    }

    /// <summary>
    /// 一条诊断日志：进「运行日志」通道与 <see cref="Diagnostics"/>。
    /// 调用方负责 ANSI 清洗与日志级别过滤（窗口侧 <c>LogVisible</c>）。
    /// </summary>
    public void AppendDiagnostic(string text, string category)
    {
        if (!_host.Ui.CheckAccess())
        {
            _host.Ui.Post(() => AppendDiagnostic(text, category));
            return;
        }
        Diagnostics.Insert(0, new LogRow(text, category));
        while (Diagnostics.Count > WireLineLimit) Diagnostics.RemoveAt(Diagnostics.Count - 1);
        // 诊断日志是 Inspector 的另一路事件源（nx 侧只有一条 `.ins-timeline` 时间线）。
        // 是否标红只看 "error" 类别：vendor 是协议通知、permission 是自动允许/拒绝记录，均属信息日志。
        Append(new WireLine(AppChannelId, NowClock(), category, "", text)
        {
            IsError = category is "error",
        });
    }

    /// <summary>
    /// F8 审计展示：一次 MCP 工具调用进「MCP 审计」通道（来源 / 端点 / 结果 / 耗时 / 参数体积）。
    /// 落盘与进程日志由 <see cref="McpAuditLog"/> 负责，这里只做面板投影。
    /// </summary>
    public void NoteAudit(McpAuditEntry entry)
    {
        if (!_host.Ui.CheckAccess())
        {
            _host.Ui.Post(() => NoteAudit(entry));
            return;
        }
        var reason = entry.Reason is { Length: > 0 } value ? " · " + value : "";
        Append(new WireLine(AuditChannelId, NowClock(), entry.Outcome, entry.Tool,
            $"{entry.Caller} · {entry.Server}/{entry.Tool} · {entry.Outcome}{reason}" +
            $" · {entry.ElapsedMs}ms · {entry.ArgKeys.Count} keys/{entry.ArgChars} chars")
        {
            IsError = entry.Outcome is "denied" or "error" or "exception",
        });
    }

    [RelayCommand]
    private void SelectInsChannel(InsChannelRow? row)
    {
        if (row is null) return;
        foreach (var channel in InsChannels) channel.IsSelected = ReferenceEquals(channel, row);
        SelectedInsChannel = row;
    }

    [RelayCommand]
    private void RefreshInspector()
    {
        RefreshChannels();
        InsFooterNote = $"Refreshed: {InsChannels.Count} channels · {_insByChannel.Values.Sum(v => v.Count)} frames";
    }

    [RelayCommand]
    private void ClearInsChannel()
    {
        if (SelectedInsChannel is not { } channel) return;
        if (_insByChannel.TryGetValue(channel.Id, out var list)) list.Clear();
        channel.Count = 0;
        RebuildInsDetail();
        InsFooterNote = "Cleared the frames of this channel";
    }

    [RelayCommand]
    private void CopyInsTimeline()
    {
        if (SelectedInsChannel is not { } channel) return;
        var list = _insByChannel.TryGetValue(channel.Id, out var cached) ? cached : [];
        if (list.Count == 0)
        {
            InsFooterNote = "This channel has no frames yet";
            return;
        }
        _host.CopyText(string.Join(Environment.NewLine,
            list.Select(l => $"{l.Time}\t{l.Badge}\t{l.Method}\t{l.Msg}")));
        _host.ShowToast("Frames copied to clipboard");
        InsFooterNote = $"Copied {list.Count} frames";
    }

    [RelayCommand]
    private void OpenInsArchive()
    {
        if (_host.WireLogPath is not { Length: > 0 } path)
        {
            InsFooterNote = "Archive is not enabled (no --wire-log directory at startup)";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            InsFooterNote = "Opened the archive with the system default app";
        }
        catch (Exception ex)
        {
            InsFooterNote = "Failed to open archive: " + ex.Message;
        }
    }

    private static string NowClock() => DateTimeOffset.Now.ToString("HH:mm:ss");

    private static string Truncate(string? text, int max) => GraphemeTruncation.Truncate(text, max);
}
