using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>Workers 面板的一行（对齐 ChatACP worker 列表：职责 + 状态 + 写权限 + pid）。</summary>
public sealed partial class WorkerRow : ObservableObject
{
    public WorkerRow(string id, string label, string duty, string status, string canWrite, string pid, string model,
        bool busy, bool pendingPermission)
    {
        Id = id;
        Label = label;
        Duty = duty;
        Status = status;
        CanWriteText = canWrite;
        PidText = pid;
        ModelText = model;
        Busy = busy;
        PendingPermission = pendingPermission;
    }

    public string Id { get; }

    public string Label { get; }

    public string Duty { get; }

    public string Status { get; }

    public string CanWriteText { get; }

    public string PidText { get; }

    public string ModelText { get; }

    public bool Busy { get; }

    public bool PendingPermission { get; }

    /// <summary>列表选中态（`.nav-item.worker-row.selected`）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    public string MetaText => $"{Duty} · {Status}{(Busy ? " · 忙" : "")}";

    public string DetailText => $"写权限：{CanWriteText} · pid={PidText} · 模型={ModelText}";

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

    public string DutyBadgeText => DutyKey switch
    {
        "auto" => "designer+reviewer",
        _ => DutyKey,
    };

    /// <summary>`.row-avatar` 里的单字母缩写。</summary>
    public string AvatarText
    {
        get
        {
            var source = Label.Length > 0 ? Label : Duty;
            foreach (var ch in source)
            {
                if (char.IsLetterOrDigit(ch)) return char.ToUpperInvariant(ch).ToString();
            }
            return "?";
        }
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

/// <summary>duty 选择药丸（`.duty-pill`：height 28、radius 999、选中 = accent 实心）。</summary>
public sealed partial class DutyPillRow(string id) : ObservableObject
{
    public string Id { get; } = id;

    public string Label { get; } = id;

    [ObservableProperty]
    private bool _isSelected;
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

    public string MetaText => $"{Storage} · 运行={RunStatus}";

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

/// <summary>Spectator 旁观视图的一行（子代理只读镜像）。</summary>
public sealed partial class SpectatorRow : ObservableObject
{
    public SpectatorRow(string id, string label, string status, string toolLineId, IReadOnlyList<string> messages)
    {
        Id = id;
        Label = label;
        Status = status;
        ToolLineId = toolLineId;
        Messages = [.. messages];
    }

    public string Id { get; }

    public string Label { get; }

    public string Status { get; }

    public string ToolLineId { get; }

    public IReadOnlyList<string> Messages { get; }

    public string MetaText => $"{Status} · {Messages.Count} 条 · {ToolLineId}";
}

/// <summary>WCI 视图的一行（discover 命中的文件）。</summary>
public sealed partial class WciHitRow : ObservableObject
{
    public WciHitRow(string path, int score, string symbols)
    {
        Path = path;
        Score = score;
        SymbolsText = symbols;
    }

    public string Path { get; }

    public int Score { get; }

    public string SymbolsText { get; }

    public string MetaText => $"score={Score}" + (SymbolsText.Length > 0 ? " · " + SymbolsText : "");
}
