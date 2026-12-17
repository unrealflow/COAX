using System;
using System.Linq;
using Coax.Desktop.Services.Todo;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// TODO 列表的一行（<see cref="TodoItem"/> 的展示投影，随队列快照重建）。
/// 只读字段，不反向写存储：状态变化一律走页面命令重新读盘。
/// </summary>
public sealed class TodoRowViewModel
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
        WorkspaceLabel = workspace?.SafeLabel ?? "未知";
        WorkspacePath = workspace?.Path ?? "";
        IsCurrentWorkspace = isCurrentWorkspace;
        WorkspaceTip = (WorkspacePath.Length > 0 ? WorkspacePath : WorkspaceLabel) +
                       (isCurrentWorkspace ? " · 当前工作区" : "");
        Id = item.Id;
        ShortId = item.ShortId;
        Title = item.EffectiveTitle;
        Status = item.Status;
        StatusText = Describe(item.Status);
        StatusKey = item.Status.ToString().ToLowerInvariant();
        Order = item.Order;
        Attempts = item.Attempts;
        OriginText = item.Origin == TodoOrigin.Agent ? "agent 建议" : "";
        HasChecks = item.Checks.Count > 0;
        ChecksText = item.Checks.Count == 0
            ? ""
            : string.Join(" · ", item.Checks.Select(c => c.Kind == TodoCheckKind.Command
                ? "command"
                : "fileContains"));
        AcceptanceText = string.IsNullOrWhiteSpace(item.Acceptance) ? "" : "验收：" + FirstLine(item.Acceptance!);
        HandoffText = string.IsNullOrWhiteSpace(item.Handoff) ? "" : "交接：" + FirstLine(item.Handoff!);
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
            TodoStatus.Running => $"回合 {Math.Max(turn, 1)} · {Ago(item.StartedAt ?? item.UpdatedAt)}",
            TodoStatus.Paused => "已暂停 · 下次接管时继续",
            TodoStatus.Done => "完成 · " + Ago(item.EndedAt ?? item.UpdatedAt),
            TodoStatus.Blocked or TodoStatus.Failed => "需你处理 · " + Ago(item.EndedAt ?? item.UpdatedAt),
            TodoStatus.Cancelled => "已取消",
            _ => "待做 · 创建于 " + Ago(item.CreatedAt),
        };
        MetaText = string.Join(" · ", new[]
        {
            ProgressText,
            OriginText,
            HasChecks ? "有检查项" : "",
            WeakEvidence ? "弱证据" : "",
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

    public string BodyPreview => Item.Body.Length <= 240 ? Item.Body : Item.Body[..240] + "…";

    public static string Describe(TodoStatus status) => status switch
    {
        TodoStatus.Pending => "待做",
        TodoStatus.Running => "进行中",
        TodoStatus.Paused => "已暂停",
        TodoStatus.Done => "已完成",
        TodoStatus.Blocked => "需你处理",
        TodoStatus.Failed => "失败",
        TodoStatus.Cancelled => "已取消",
        _ => status.ToString(),
    };

    private static string BuildDetail(TodoItem item)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(item.Acceptance)) parts.Add("验收：" + item.Acceptance);
        if (item.Checks.Count > 0)
            parts.Add("检查项：" + string.Join("；", item.Checks.Select(c => c.Kind == TodoCheckKind.Command
                ? $"命令 {c.Command}（期望退出码 {c.ExpectExit ?? 0}）"
                : $"{c.Path} {(c.Expect == TodoExpectation.Absent ? "不含" : "含")} {c.Pattern}")));
        if (item.Evidence.Count > 0)
            parts.Add("证据：" + string.Join("；", item.Evidence.Select(e => e.Kind + " " +
                (e.Path ?? e.Command ?? e.Text ?? ""))));
        if (!string.IsNullOrWhiteSpace(item.Handoff)) parts.Add("交接：" + item.Handoff);
        if (!string.IsNullOrWhiteSpace(item.BlockedReason)) parts.Add("原因：" + item.BlockedReason);
        if (item.VerificationFailures > 0) parts.Add($"证据校验失败 {item.VerificationFailures} 次");
        if (item.BodyTruncated) parts.Add("原文超长已截断");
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
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours} 小时前";
        return $"{(int)delta.TotalDays} 天前";
    }
}
