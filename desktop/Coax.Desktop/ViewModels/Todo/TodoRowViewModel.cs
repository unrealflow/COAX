using System;
using System.Linq;
using Coax.Desktop.Services.Todo;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// TODO 列表的一行（<see cref="TodoItem"/> 的展示投影，随队列快照重建）。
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
        Item = item;
        Source = workspace;
        WorkspaceLabel = workspace?.SafeLabel ?? "Unknown";
        WorkspacePath = workspace?.Path ?? "";
        IsCurrentWorkspace = isCurrentWorkspace;
        WorkspaceTip = (WorkspacePath.Length > 0 ? WorkspacePath : WorkspaceLabel) +
                       (isCurrentWorkspace ? " · Current workspace" : "");
        Id = item.Id;
        ShortId = item.ShortId;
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
                   or TodoStatus.Cancelled;
        CanStart = item.Status is TodoStatus.Pending or TodoStatus.Paused or TodoStatus.Blocked
                   or TodoStatus.Failed or TodoStatus.Cancelled;
        CanCancel = item.Status is TodoStatus.Pending or TodoStatus.Running or TodoStatus.Paused;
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
    }

    public TodoItem Item { get; }

    /// <summary>聚合面板的归属来源（跨工作区写入走它的 store）；单工作区显式为 null。</summary>
    public TodoWorkspaceSource? Source { get; }

    /// <summary>所属工作区的 label，与工作区清单 / list_workspaces 一致。</summary>
    public string WorkspaceLabel { get; }

    public string WorkspacePath { get; }

    public bool IsCurrentWorkspace { get; }

    /// <summary>胶囊的悬停提示：完整路径，必要时补「当前工作区」。</summary>
    public string WorkspaceTip { get; }

    public string Id { get; }

    public string ShortId { get; }

    public string Title { get; }

    public TodoStatus Status { get; }

    public string StatusText { get; }

    /// <summary>样式的类名：pending / running / paused / done / blocked / failed / cancelled。</summary>
    public string StatusKey { get; }

    public int Order { get; }

    public int Attempts { get; }

    public string OriginText { get; }

    public bool HasChecks { get; }

    public string ChecksText { get; }

    public string AcceptanceText { get; }

    public string HandoffText { get; }

    public string BlockedText { get; }

    public bool HasBlocked => BlockedText.Length > 0;

    public bool WeakEvidence { get; }

    public bool IsTerminal { get; }

    public bool CanRetry { get; }

    /// <summary>可被用户直接启动（待做 / 暂停 / 需你处理）；进行中与已完成不显示启动。</summary>
    public bool CanStart { get; }

    public bool CanCancel { get; }

    public bool CanMove { get; }

    public string SessionLocalId { get; }

    public bool HasSession { get; }

    public string ProgressText { get; }

    public string MetaText { get; }

    public string DetailText { get; }

    /// <summary>条目下方展开编辑器（页面同一时刻只展开一条）。</summary>
    [ObservableProperty]
    private bool _isEditing;

    public string BodyPreview => Item.Body.Length <= 240 ? Item.Body : Item.Body[..240] + "…";

    public static string Describe(TodoStatus status) => status switch
    {
        TodoStatus.Pending => "Pending",
        TodoStatus.Running => "Running",
        TodoStatus.Paused => "Paused",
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
