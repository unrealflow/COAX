using System;
using System.Linq;
using Coax.Desktop.Services.Todo;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// TODO 列表的一行（<see cref="TodoItem"/> 的展示投影）。
/// 队列刷新按 id 复用同一实例、只经 <see cref="Apply"/> 更新字段：
/// 调度器每拍都会触发整表刷新，重建行对象会让列表容器全部换掉、视区闪一帧空白。
/// 只读字段，不反向写存储：状态变化一律走页面命令重新读盘。
/// 唯一的可写状态是 <see cref="IsEditing"/>：页面用它控制条目下方的行内编辑器。
/// </summary>
public sealed partial class TodoRowViewModel : ObservableObject
{
    public TodoRowViewModel(TodoItem item, TodoAutopilot? autopilot)
        : this(item, autopilot, null, false)
    {
    }

    /// <param name="workspace">聚合面板里的来源工作区；单工作区调用传 null 时显示「未知」。</param>
    /// <param name="isCurrentWorkspace">是否为窗口当前显示的工作区（只影响提示文案）。</param>
    public TodoRowViewModel(TodoItem item, TodoAutopilot? autopilot, TodoWorkspaceSource? workspace,
        bool isCurrentWorkspace)
    {
        Source = workspace;
        Id = item.Id;
        ShortId = item.ShortId;
        Apply(item, autopilot, isCurrentWorkspace);
    }

    /// <summary>
    /// 用新的队列快照更新本行：只换投影字段，行对象与容器引用保持不变。
    /// 各属性经 <c>SetProperty</c> 仅在值变化时发通知，未变化的刷新是纯空操作。
    /// </summary>
    public void Apply(TodoItem item, TodoAutopilot? autopilot, bool isCurrentWorkspace)
    {
        Item = item;
        IsCurrentWorkspace = isCurrentWorkspace;
        WorkspaceLabel = Source?.SafeLabel ?? "Unknown";
        WorkspacePath = Source?.Path ?? "";
        WorkspaceTip = (WorkspacePath.Length > 0 ? WorkspacePath : WorkspaceLabel) +
                       (isCurrentWorkspace ? " · Current workspace" : "");
        Title = item.EffectiveTitle;
        Status = item.Status;
        StatusText = Describe(item.Status);
        StatusKey = item.Status.ToString().ToLowerInvariant();
        Order = item.Order;
        Attempts = item.Attempts;
        OriginText = item.Origin == TodoOrigin.Agent ? "Agent suggested" : "";
        HasChecks = item.Checks.Count > 0;
        ChecksText = item.Checks.Count == 0
            ? ""
            : string.Join(" · ", item.Checks.Select(c => c.Kind == TodoCheckKind.Command
                ? "command"
                : "fileContains"));
        AcceptanceText = string.IsNullOrWhiteSpace(item.Acceptance) ? "" : "Acceptance: " + FirstLine(item.Acceptance!);
        HandoffText = string.IsNullOrWhiteSpace(item.Handoff) ? "" : "Handoff: " + FirstLine(item.Handoff!);
        BlockedText = string.IsNullOrWhiteSpace(item.BlockedReason) ? "" : item.BlockedReason!;
        WeakEvidence = item.WeakEvidence;
        IsTerminal = item.IsTerminal;
        CanRetry = item.Status is TodoStatus.Blocked or TodoStatus.Failed or TodoStatus.Paused
                   or TodoStatus.Cancelled or TodoStatus.Review;
        CanStart = item.Status is TodoStatus.Pending or TodoStatus.Paused or TodoStatus.Blocked
                   or TodoStatus.Failed or TodoStatus.Cancelled or TodoStatus.Review;
        CanCancel = item.Status is TodoStatus.Pending or TodoStatus.Running or TodoStatus.Paused
                    or TodoStatus.Review;
        CanMove = item.Status is TodoStatus.Pending or TodoStatus.Paused;
        SessionLocalId = item.LocalSessionId ?? "";
        HasSession = !string.IsNullOrWhiteSpace(item.LocalSessionId) || !string.IsNullOrWhiteSpace(item.SessionId);

        var snapshot = autopilot?.Snapshot();
        var turn = snapshot?.CurrentTodoId is { Length: > 0 } current
                   && string.Equals(current, item.Id, StringComparison.Ordinal)
            ? snapshot!.CurrentAttempt
            : item.Attempts;
        ProgressText = item.Status switch
        {
            TodoStatus.Running => $"Turn {Math.Max(turn, 1)} · {Ago(item.StartedAt ?? item.UpdatedAt)}",
            TodoStatus.Paused => "Paused · resumes on next takeover",
            TodoStatus.Review => "Awaiting Super verification · requested " +
                                 Ago(item.Review?.RequestedAt ?? item.UpdatedAt),
            TodoStatus.Done => "Done · " + Ago(item.EndedAt ?? item.UpdatedAt),
            TodoStatus.Blocked or TodoStatus.Failed => "Needs you · " + Ago(item.EndedAt ?? item.UpdatedAt),
            TodoStatus.Cancelled => "Cancelled",
            _ => "Pending · created " + Ago(item.CreatedAt),
        };
        MetaText = string.Join(" · ", new[]
        {
            ProgressText,
            OriginText,
            HasChecks ? "Has checks" : "",
            WeakEvidence ? "Weak evidence" : "",
        }.Where(s => s.Length > 0));
        DetailText = BuildDetail(item);
        BodyPreview = item.Body.Length <= 240 ? item.Body : item.Body[..240] + "…";
    }

    private TodoItem _item = null!;

    public TodoItem Item
    {
        get => _item;
        private set => SetProperty(ref _item, value);
    }

    /// <summary>聚合面板的归属来源（跨工作区写入走它的 store）；单工作区显式为 null。</summary>
    public TodoWorkspaceSource? Source { get; }

    /// <summary>所属工作区的 label，与工作区清单 / list_workspaces 一致。</summary>
    private string _workspaceLabel = "Unknown";

    public string WorkspaceLabel
    {
        get => _workspaceLabel;
        private set => SetProperty(ref _workspaceLabel, value);
    }

    private string _workspacePath = "";

    public string WorkspacePath
    {
        get => _workspacePath;
        private set => SetProperty(ref _workspacePath, value);
    }

    private bool _isCurrentWorkspace;

    public bool IsCurrentWorkspace
    {
        get => _isCurrentWorkspace;
        private set => SetProperty(ref _isCurrentWorkspace, value);
    }

    private string _workspaceTip = "";

    /// <summary>胶囊的悬停提示：完整路径，必要时补「当前工作区」。</summary>
    public string WorkspaceTip
    {
        get => _workspaceTip;
        private set => SetProperty(ref _workspaceTip, value);
    }

    public string Id { get; }

    public string ShortId { get; }

    private string _title = "";

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    private TodoStatus _status;

    public TodoStatus Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    private string _statusText = "";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private string _statusKey = "";

    /// <summary>样式的类名：pending / running / paused / done / blocked / failed / cancelled。</summary>
    public string StatusKey
    {
        get => _statusKey;
        private set => SetProperty(ref _statusKey, value);
    }

    private int _order;

    public int Order
    {
        get => _order;
        private set => SetProperty(ref _order, value);
    }

    private int _attempts;

    public int Attempts
    {
        get => _attempts;
        private set => SetProperty(ref _attempts, value);
    }

    private string _originText = "";

    public string OriginText
    {
        get => _originText;
        private set => SetProperty(ref _originText, value);
    }

    private bool _hasChecks;

    public bool HasChecks
    {
        get => _hasChecks;
        private set => SetProperty(ref _hasChecks, value);
    }

    private string _checksText = "";

    public string ChecksText
    {
        get => _checksText;
        private set => SetProperty(ref _checksText, value);
    }

    private string _acceptanceText = "";

    public string AcceptanceText
    {
        get => _acceptanceText;
        private set => SetProperty(ref _acceptanceText, value);
    }

    private string _handoffText = "";

    public string HandoffText
    {
        get => _handoffText;
        private set => SetProperty(ref _handoffText, value);
    }

    private string _blockedText = "";

    public string BlockedText
    {
        get => _blockedText;
        private set
        {
            if (SetProperty(ref _blockedText, value)) OnPropertyChanged(nameof(HasBlocked));
        }
    }

    public bool HasBlocked => BlockedText.Length > 0;

    private bool _weakEvidence;

    public bool WeakEvidence
    {
        get => _weakEvidence;
        private set => SetProperty(ref _weakEvidence, value);
    }

    private bool _isTerminal;

    public bool IsTerminal
    {
        get => _isTerminal;
        private set => SetProperty(ref _isTerminal, value);
    }

    private bool _canRetry;

    public bool CanRetry
    {
        get => _canRetry;
        private set => SetProperty(ref _canRetry, value);
    }

    private bool _canStart;

    /// <summary>可被用户直接启动（待做 / 暂停 / 需你处理）；进行中与已完成不显示启动。</summary>
    public bool CanStart
    {
        get => _canStart;
        private set => SetProperty(ref _canStart, value);
    }

    private bool _canCancel;

    public bool CanCancel
    {
        get => _canCancel;
        private set => SetProperty(ref _canCancel, value);
    }

    private bool _canMove;

    public bool CanMove
    {
        get => _canMove;
        private set => SetProperty(ref _canMove, value);
    }

    private string _sessionLocalId = "";

    public string SessionLocalId
    {
        get => _sessionLocalId;
        private set => SetProperty(ref _sessionLocalId, value);
    }

    private bool _hasSession;

    public bool HasSession
    {
        get => _hasSession;
        private set => SetProperty(ref _hasSession, value);
    }

    private string _progressText = "";

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    private string _metaText = "";

    public string MetaText
    {
        get => _metaText;
        private set => SetProperty(ref _metaText, value);
    }

    private string _detailText = "";

    public string DetailText
    {
        get => _detailText;
        private set => SetProperty(ref _detailText, value);
    }

    private string _bodyPreview = "";

    public string BodyPreview
    {
        get => _bodyPreview;
        private set => SetProperty(ref _bodyPreview, value);
    }

    /// <summary>条目下方展开编辑器（页面同一时刻只展开一条）。</summary>
    [ObservableProperty]
    private bool _isEditing;

    public static string Describe(TodoStatus status) => status switch
    {
        TodoStatus.Pending => "Pending",
        TodoStatus.Running => "Running",
        TodoStatus.Paused => "Paused",
        TodoStatus.Review => "Awaiting verification",
        TodoStatus.Done => "Done",
        TodoStatus.Blocked => "Needs you",
        TodoStatus.Failed => "Failed",
        TodoStatus.Cancelled => "Cancelled",
        _ => status.ToString(),
    };

    private static string BuildDetail(TodoItem item)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(item.Acceptance)) parts.Add("Acceptance: " + item.Acceptance);
        if (item.Checks.Count > 0)
            parts.Add("Checks: " + string.Join("; ", item.Checks.Select(c => c.Kind == TodoCheckKind.Command
                ? $"command {c.Command} (expected exit {c.ExpectExit ?? 0})"
                : $"{c.Path} {(c.Expect == TodoExpectation.Absent ? "absent" : "contains")} {c.Pattern}")));
        if (item.Evidence.Count > 0)
            parts.Add("Evidence: " + string.Join("; ", item.Evidence.Select(e => e.Kind + " " +
                (e.Path ?? e.Command ?? e.Text ?? ""))));
        if (!string.IsNullOrWhiteSpace(item.Handoff)) parts.Add("Handoff: " + item.Handoff);
        if (!string.IsNullOrWhiteSpace(item.BlockedReason)) parts.Add("Reason: " + item.BlockedReason);
        if (item.VerificationFailures > 0) parts.Add($"Evidence check failed {item.VerificationFailures}×");
        if (item.Review is { } review)
        {
            parts.Add(review.State switch
            {
                TodoReviewState.Requested =>
                    "Completion requested by " + (review.RequestedBy ?? "agent") + " · " +
                    Ago(review.RequestedAt) + " · awaiting Super verification",
                TodoReviewState.Rejected =>
                    "Super verification rejected by " + (review.DecidedBy ?? "superagent") + ": " + review.Note,
                _ => "Verified by " + (review.DecidedBy ?? "superagent") + " · " +
                     (review.Note ?? "approved"),
            });
        }
        if (item.BodyTruncated) parts.Add("Body truncated");
        return string.Join("\n", parts);
    }

    private static string FirstLine(string text)
    {
        var line = text.Replace("\r", "").Split('\n')[0].Trim();
        return line.Length <= 80 ? line : line[..80] + "…";
    }

    private static string Ago(DateTimeOffset at)
    {
        var delta = DateTimeOffset.UtcNow - at;
        if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
        if (delta.TotalMinutes < 1) return "just now";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes} min ago";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours} h ago";
        return $"{(int)delta.TotalDays} d ago";
    }
}
