using System.Globalization;
using System.Text.RegularExpressions;
using ChatACP.WorkerServer.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// nx 头部 `notify-select` 的一项：Primary（注入侧栏）/ Next（链式传递）/ 关闭。
/// merged duty 下 Next 置灰（<see cref="Enabled"/> 绑到 ComboBoxItem 的 IsEnabled）。
/// </summary>
public sealed record WorkerNotifyOption(string Value, string Label, bool Enabled)
{
    /// <summary>没有 ItemTemplate 时框架取 ToString。</summary>
    public override string ToString() => Label;
}

/// <summary>Workers 面板的一行（对齐 ChatACP worker 列表：职责 + 状态 + 写权限 + pid）。</summary>
public sealed partial class WorkerRow : ObservableObject
{
    public WorkerRow(WorkerListItem item)
    {
        Id = item.WorkerId;
        Label = item.Label;
        Duty = item.Duty;
        AgentName = item.AgentName;
        Status = item.Status;
        CanWrite = item.CanWrite;
        PidText = item.Pid?.ToString() ?? "-";
        ModelText = string.IsNullOrWhiteSpace(item.ModelId) ? "Default" : item.ModelId;
        Cwd = item.Cwd ?? "";
        LastActiveAt = item.LastActiveAt ?? 0;
        SessionCount = item.SessionCount;
        NotifyMode = item.NotifyMode ?? "";
        NotifyEnabled = item.NotifyEnabled == true;
        NotifyPending = item.NotifyPending == true;
        Busy = item.Busy;
        PendingPermission = item.PendingPermission;
        WrittenFiles = item.WrittenFiles?.Select(f => f.Path).ToList() ?? [];
    }

    public string Id { get; }

    public string Label { get; }

    public string Duty { get; }

    /// <summary>agent 客户端名（nx `.nav-item-sub > .row-agent` 槽）。</summary>
    public string AgentName { get; }

    public string Status { get; }

    public bool CanWrite { get; }

    public string PidText { get; }

    public string ModelText { get; }

    /// <summary>worker 进程的工作目录（nx `em` 工具提示的 `cwd …` 段）。</summary>
    public string Cwd { get; }

    public string NotifyMode { get; }

    public bool NotifyEnabled { get; }

    public bool NotifyPending { get; }

    /// <summary>最后一次活动的 unix 毫秒（nx `.rel-time` 的来源）。</summary>
    public long LastActiveAt { get; }

    public int SessionCount { get; }

    public bool Busy { get; }

    public bool PendingPermission { get; }

    /// <summary>这轮 worker 写过的文件（nx 的已写徽标 + 弹层，V4.2）。</summary>
    public IReadOnlyList<string> WrittenFiles { get; }

    public int WriteCount => WrittenFiles.Count;

    public bool HasWrites => WriteCount > 0;

    public string WritesHeader => $"Wrote {WriteCount} files";

    /// <summary>徽标悬停：前 12 个路径，避免提示过长。</summary>
    public string WritesTip => string.Join(Environment.NewLine, WrittenFiles.Take(12))
        + (WriteCount > 12 ? Environment.NewLine + $"…and {WriteCount - 12} more" : "");

    /// <summary>列表选中态（`.nav-item.worker-row.selected`）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    public string MetaText => $"{Duty} · {Status}{(Busy ? " · busy" : "")}";

    /// <summary>
    /// merged duty（designer+reviewer）固定 Primary 通知，nx 的 notify-select 里 Next 置灰。
    /// </summary>
    public bool IsMergedDuty => string.Equals(Duty, WorkerDutyId.DesignerReviewer, StringComparison.Ordinal);

    /// <summary>nx：`option next disabled={q}`，`q = duty === "designer+reviewer"`。</summary>
    public bool CanNotifyNext => !IsMergedDuty;

    /// <summary>行工具提示（nx `em(worker)`：id · 状态 · model · N 会话 · 写权限）。</summary>
    public string DetailText => string.Join(" · ", new[]
    {
        Id,
        Status,
        $"model {ModelText}",
        $"{SessionCount} sessions",
        Cwd.Length > 0 ? $"cwd {Cwd}" : "",
    }.Where(part => part.Length > 0));

    /// <summary>这行 worker 能不能写文件（composer 的 `.rw-badge` 用「可写 / 只读」）。</summary>
    public string WriteText => CanWrite ? "Writable" : "Read-only";

    /// <summary>nx `Li(status,busy,perm)` 之外的通知归类：`next` / `primary` / `none`。</summary>
    private string NotifyKind => NotifyMode.Length > 0 ? NotifyMode : NotifyEnabled ? "primary" : "none";

    /// <summary>nx：`g!=="none"` 或 `notifyPending`  副行多一枚 `.ins-badge`（`P` / `N`）。</summary>
    public bool HasNotifyBadge => NotifyKind != "none" || NotifyPending;

    public string NotifyBadgeText => NotifyKind == "next" ? "N" : "P";

    /// <summary>nx 的 badge title：`Next 链式通知` / `Primary 通知` + 可选的 ` · 已注册完成回调`。</summary>
    public string NotifyTooltip => NotifyPending && !NotifyEnabled
        ? "Completion callback registered"
        : (NotifyKind == "next" ? "Next (chained) notification" : "Primary session notification")
          + (NotifyPending ? " · Completion callback registered" : "");

    /// <summary>duty 色键（nx：designer=charts-blue、developer=ok、reviewer/subagent=purple、designer+reviewer=warn）。</summary>
    public string DutyKey => Duty switch
    {
        "designer" => "designer",
        "developer" => "developer",
        "reviewer" => "reviewer",
        "designer+reviewer" => "auto",
        _ when Duty.Contains("reviewer", StringComparison.OrdinalIgnoreCase)
               && Duty.Contains("designer", StringComparison.OrdinalIgnoreCase) => "auto",
        _ when Duty.Contains("developer", StringComparison.OrdinalIgnoreCase) => "developer",
        _ when Duty.Contains("reviewer", StringComparison.OrdinalIgnoreCase) => "reviewer",
        _ => "designer",
    };

    public bool IsDesigner => DutyKey == "designer";

    public bool IsDeveloper => DutyKey == "developer";

    public bool IsReviewer => DutyKey == "reviewer";

    public bool IsAuto => DutyKey == "auto";

    /// <summary>`.duty-badge` 的文本（nx `Zh(duty)`：design / develop / review / d+r）。</summary>
    public string DutyBadgeText => DutyKey switch
    {
        "designer" => "design",
        "developer" => "develop",
        "reviewer" => "review",
        "auto" => "d+r",
        _ => Duty,
    };

    /// <summary>`.row-avatar` 的缩写（nx `Ec(label, agentName)`：按分隔符切词取首字母，最多两枚）。
    /// nx 的切词只认 ASCII 字母数字（`grok:designer+reviewer` → `GD`），中文标签会退化成空串；
    /// 这里补一条中日韩分支：有拉丁词 按 nx 取（两个拉丁词取首字母、单个拉丁词取前两位），
    /// 全是中文 取前两个汉字。</summary>
    public string AvatarText => Initials(Label, AgentName);

    public static string Initials(string label, string agentName)
    {
        var source = label.Length > 0 ? label : agentName;
        var latin = new List<string>();
        var cjk = new List<char>();
        foreach (Match token in Regex.Matches(source, @"[A-Za-z0-9]+|[\u3400-\u9fff]+"))
        {
            if (char.IsAsciiLetterOrDigit(token.Value[0]))
            {
                latin.Add(token.Value);
            }
            else
            {
                foreach (var ch in token.Value) cjk.Add(ch);
            }
        }
        if (latin.Count >= 2)
        {
            return $"{Coax.Desktop.Services.GraphemeTruncation.Take(latin[0], 1).ToUpperInvariant()}{Coax.Desktop.Services.GraphemeTruncation.Take(latin[1], 1).ToUpperInvariant()}";
        }
        if (latin.Count == 1)
        {
            return Coax.Desktop.Services.GraphemeTruncation.Take(latin[0], 2).ToUpperInvariant();
        }
        return cjk.Count > 0 ? string.Concat(cjk.Take(2)) : "?";
    }

    /// <summary>`.rel-time`（nx `Jb(lastActiveAt)`）：刚刚 / N 分钟前 / N 小 前 / N 天前 / YYYY-MM-DD。</summary>
    public string RelTime => FormatRelTime(LastActiveAt);

    public static string FormatRelTime(long epochMs)
    {
        if (epochMs <= 0) return "";
        var delta = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - epochMs;
        if (delta < 60_000) return "just now";
        if (delta < 3_600_000) return $"{delta / 60_000} min ago";
        if (delta < 86_400_000) return $"{delta / 3_600_000} h ago";
        if (delta < 7 * 86_400_000L) return $"{delta / 86_400_000} d ago";
        return DateTimeOffset.FromUnixTimeMilliseconds(epochMs).ToLocalTime()
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>`.row-dot` 色键：等待授权 &gt; 错误 &gt; 运行 &gt; 启动 &gt; 就绪。</summary>
    public string DotKey => PendingPermission ? "perm"
        : Status == "error" ? "err"
        : Status == "running" || Busy ? "running"
        : Status == "starting" ? "starting"
        : Status == "idle" ? "done"
        : "";

    public bool DotStarting => DotKey == "starting";

    public bool DotRunning => DotKey == "running";

    public bool DotPerm => DotKey == "perm";

    public bool DotErr => DotKey == "err";

    public bool DotDone => DotKey == "done";
}

/// <summary>duty 选择药丸（nx `.duty-pill`：height 28、radius 999、选中 = accent 实心）。
/// 它只出现在「新建 Worker」弹层里（nx `Gs`），文案取 nx `nk` 的短表：设计 / 开发 / 审查 / 设+审。</summary>
public sealed partial class DutyPillRow(WorkerDutyInfo duty) : ObservableObject
{
    public string Id { get; } = duty.Id;

    public string Label { get; } = ShortLabel(duty);

    /// <summary>弹层里药丸下方那行 `.field-hint` 的前半（`只读` / `可写`）。</summary>
    public string Summary { get; } = duty.Summary;

    public bool CanWrite { get; } = duty.CanWrite;

    public bool IsDefault { get; } = duty.IsDefault;

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>nx：`${summary}${id==="developer" ? " · 全局最多 1 个" : " · 同职责默认复用"}`。</summary>
    public string Hint => Summary + (Id == "developer" ? " · at most 1 globally" : " · reused by default for the same duty");

    private static string ShortLabel(WorkerDutyInfo d) => d.Id switch
    {
        "designer" => "Design",
        "developer" => "Develop",
        "reviewer" => "Review",
        "designer+reviewer" => "D+R",
        _ => d.LabelZh.Length > 0 ? d.LabelZh : d.Id,
    };
}

/// <summary>Workflow 面板的一行。</summary>
public sealed partial class WorkflowRow : ObservableObject
{
    public WorkflowRow(string id, string name, string storage, string runStatus, string lastError, string reportPath)
    {
        Id = id;
        Name = name;
        Storage = storage;
        RunStatus = runStatus;
        LastError = lastError;
        ReportPath = reportPath;
    }

    public string Id { get; }

    public string Name { get; }

    public string Storage { get; }

    public string RunStatus { get; }

    public string LastError { get; }

    public string ReportPath { get; }

    public string MetaText => $"{Storage} · run={RunStatus}";

    public bool HasError => !string.IsNullOrEmpty(LastError);

    public bool HasReport => !string.IsNullOrEmpty(ReportPath);

    /// <summary>列表选中态（`.history-row.active`）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>
    /// 引擎为该脚本槽分配的 workflowId（`Select` 建立活动槽后回填）。`Run()` 与运行态快照
    /// 都以这个 id 作键，脚本文件引用（`storage:stem`）本身取不到运行记录。
    /// </summary>
    [ObservableProperty]
    private string? _engineId;

    /// <summary>`.wf-status-chip` 色键（running|paused|done|error|stopped）。</summary>
    public string ChipKey => RunStatus switch
    {
        "running" => "running",
        "paused" => "paused",
        "done" => "done",
        "error" => "error",
        _ => "",
    };

    public bool ChipRunning => ChipKey == "running";

    public bool ChipPaused => ChipKey == "paused";

    public bool ChipDone => ChipKey == "done";

    public bool ChipError => ChipKey == "error";
}

/// <summary>workflow 运行步骤徽标（`.wf-step-badge`：点 + `id · duty`，按状态上色）。</summary>
public sealed class WorkflowStepRow
{
    public WorkflowStepRow(string id, string duty, string status)
    {
        Text = string.IsNullOrWhiteSpace(duty) ? id : $"{id} · {duty}";
        IsBusy = status == "running";
        IsDone = status == "done";
        IsFailed = status == "error";
        IsPaused = status == "paused";
        IsSkipped = status == "skipped";
    }

    public string Text { get; }

    public bool IsBusy { get; }

    public bool IsDone { get; }

    public bool IsFailed { get; }

    public bool IsPaused { get; }

    public bool IsSkipped { get; }
}

/// <summary>workflow 事件日志行（`.wf-log-line`）。</summary>
public sealed class WorkflowEventRow(string line)
{
    public string Line { get; } = line;
}

/// <summary>Spectator 旁观会话的一行（子代理只读镜像，对齐 ChatACP 工作台的同名条目）。</summary>
public sealed partial class SpectatorRow : ObservableObject
{
    public SpectatorRow(SubagentSpectatorUi ui, bool canDismiss = false)
    {
        Id = ui.Id;
        Label = ui.Label;
        Status = ui.Status;
        ToolLineId = ui.ToolLineId;
        Messages = ui.Messages;
        CanDismiss = canDismiss;
    }

    public string Id { get; }

    public string Label { get; }

    /// <summary>主会话子代理的条目可手动移除；worker 槽位的旁观属于进程池，不在这里删。</summary>
    public bool CanDismiss { get; }

    /// <summary>终态原样（<c>in_progress</c> / <c>completed</c> / <c>failed</c> …），显示走 <see cref="StatusText"/>。</summary>
    public string Status { get; }

    public string ToolLineId { get; }

    /// <summary>时间线消息（输入 / 思考 / 工具 / 正文 / 结果），选中后由会话流模板渲染。</summary>
    public IReadOnlyList<WorkerMessageRecord> Messages { get; }

    public string StatusText => Status switch
    {
        "in_progress" => "Running",
        "completed" => "Completed",
        "failed" => "Failed",
        "cancelled" or "canceled" => "Cancelled",
        "superseded" => "Superseded",
        _ => Status.Length > 0 ? Status : "Unknown",
    };

    public bool Running => Status == "in_progress";

    public bool Failed => Status == "failed";

    public bool Done => Status == "completed";

    /// <summary>列表选中态（`.nav-item.selected`）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    public string MetaText => $"{StatusText} · {Messages.Count} messages";

    public string DetailText => $"Subagent · {StatusText} · {Messages.Count} messages (read-only)";
}
