using System;
using System.Collections.Generic;
using System.Linq;

namespace Coax.Desktop.Services.Todo;

/// <summary>
/// TODO 状态机（设计文档 §3.3）。Paused 会在下一次接管时继续，其余终态不会自动再调度。
/// <see cref="Review"/> 是执行会话提交完成申请后的中间态：调度器不再派回合，等 Agent 验证。
/// </summary>
public enum TodoStatus
{
    Pending,
    Running,
    Paused,
    Done,
    Blocked,
    Failed,
    Cancelled,
    /// <summary>执行会话已提交完成申请，等待 Agent 验证；无人验证时停在这里，不会被自报成 Done。</summary>
    Review,
}

/// <summary>完成申请的结论（<see cref="TodoItem.Review"/>）。</summary>
public enum TodoReviewState
{
    /// <summary>已提交，等待 Agent 验证。</summary>
    Requested,
    /// <summary>Agent 复核通过，条目已转 Done。</summary>
    Approved,
    /// <summary>Agent 复核未通过，条目已退回待处理。</summary>
    Rejected,
}

/// <summary>
/// 完成申请与验证记录：谁在何时申请、谁在何时验证、依据与结论。
/// 只有 Agent 的确认动作能把 <see cref="TodoReviewState.Approved"/> 写进队列。
/// </summary>
public sealed class TodoReviewRequest
{
    public TodoReviewState State { get; set; } = TodoReviewState.Requested;
    /// <summary>执行会话提交的一句话总结。</summary>
    public string? Summary { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    /// <summary>申请人（执行会话的 sessionId；取不到时记 agent）。</summary>
    public string? RequestedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
    /// <summary>验证结论与依据（检查项数量 / 失败原因）。</summary>
    public string? Note { get; set; }

    public TodoReviewRequest Clone() => new()
    {
        State = State,
        Summary = Summary,
        RequestedAt = RequestedAt,
        RequestedBy = RequestedBy,
        DecidedAt = DecidedAt,
        DecidedBy = DecidedBy,
        Note = Note,
    };
}

/// <summary>条目来源：人写 / agent 通过 todo_note(addAsTodo) 建议。</summary>
public enum TodoOrigin
{
    Manual,
    Agent,
}

/// <summary>机器可核对的验收项类型（§3.2，保持可判定）。</summary>
public enum TodoCheckKind
{
    Command,
    FileContains,
}

/// <summary>fileContains 的证据方向。</summary>
public enum TodoExpectation
{
    Present,
    Absent,
}

/// <summary>人写的验收项：宿主在 todo_complete 时无条件执行一遍，优先于 agent 自报。</summary>
public sealed class TodoCheck
{
    public TodoCheckKind Kind { get; set; } = TodoCheckKind.Command;
    public string? Command { get; set; }
    public int? ExpectExit { get; set; }
    public string? Path { get; set; }
    public string? Pattern { get; set; }
    public TodoExpectation Expect { get; set; } = TodoExpectation.Present;

    public TodoCheck Clone() => new()
    {
        Kind = Kind,
        Command = Command,
        ExpectExit = ExpectExit,
        Path = Path,
        Pattern = Pattern,
        Expect = Expect,
    };
}

/// <summary>agent 自报的证据（§9.1）；note 不计分，只供人读。</summary>
public enum TodoEvidenceKind
{
    File,
    Command,
    Grep,
    Note,
}

public sealed class TodoEvidence
{
    public TodoEvidenceKind Kind { get; set; } = TodoEvidenceKind.Note;
    public string? Path { get; set; }
    public int? Line { get; set; }
    public bool ExpectChangedSinceStart { get; set; } = true;
    public string? Contains { get; set; }
    public long? MinBytes { get; set; }
    public string? Command { get; set; }
    public int? ExpectExit { get; set; }
    public int? TimeoutMs { get; set; }
    public string? Pattern { get; set; }
    public List<string> Paths { get; set; } = [];
    public TodoExpectation Expect { get; set; } = TodoExpectation.Present;
    public string? Text { get; set; }

    public TodoEvidence Clone() => new()
    {
        Kind = Kind,
        Path = Path,
        Line = Line,
        ExpectChangedSinceStart = ExpectChangedSinceStart,
        Contains = Contains,
        MinBytes = MinBytes,
        Command = Command,
        ExpectExit = ExpectExit,
        TimeoutMs = TimeoutMs,
        Pattern = Pattern,
        Paths = [.. Paths],
        Expect = Expect,
        Text = Text,
    };
}

/// <summary>一条工作区 TODO（§3.1）。字段名与 queue.json 的小驼峰一一对应（见 TodoStore.ToJson）。</summary>
public sealed class TodoItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Acceptance { get; set; }
    public List<TodoCheck> Checks { get; set; } = [];
    public TodoStatus Status { get; set; } = TodoStatus.Pending;
    public int Order { get; set; }
    public int Attempts { get; set; }
    public int VerificationFailures { get; set; }
    public string? SessionId { get; set; }
    public string? LocalSessionId { get; set; }
    public string? Handoff { get; set; }
    public List<TodoEvidence> Evidence { get; set; } = [];
    public string? BlockedReason { get; set; }
    public TodoOrigin Origin { get; set; } = TodoOrigin.Manual;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public DateTimeOffset? LastTurnAt { get; set; }
    public bool DirtyAtStart { get; set; }
    public bool BodyTruncated { get; set; }
    /// <summary>弱证据完成（只有 note / 未复核命令），面板显示「待人工抽查」。</summary>
    public bool WeakEvidence { get; set; }
    /// <summary>预留：需要 reviewer 复核门（决策 1 本轮不启用）。</summary>
    public bool? NeedsReview { get; set; }
    /// <summary>完成申请与 Super 验证记录；旧队列没有该字段时为 null。</summary>
    public TodoReviewRequest? Review { get; set; }

    public bool IsTerminal => Status is TodoStatus.Done or TodoStatus.Blocked or TodoStatus.Failed or TodoStatus.Cancelled;

    /// <summary>标题为空时取正文首行截断，保证列表与提示词都有可读名字。</summary>
    public string EffectiveTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title)) return Title.Trim();
            var line = Body.Split('\n', 2)[0].Trim();
            if (line.Length == 0) return "(Untitled TODO)";
            return line.Length <= 48 ? line : line[..48] + "…";
        }
    }

    public TodoItem Clone() => new()
    {
        Id = Id,
        Title = Title,
        Body = Body,
        Acceptance = Acceptance,
        Checks = [.. Checks.Select(c => c.Clone())],
        Status = Status,
        Order = Order,
        Attempts = Attempts,
        VerificationFailures = VerificationFailures,
        SessionId = SessionId,
        LocalSessionId = LocalSessionId,
        Handoff = Handoff,
        Evidence = [.. Evidence.Select(e => e.Clone())],
        BlockedReason = BlockedReason,
        Origin = Origin,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        StartedAt = StartedAt,
        EndedAt = EndedAt,
        LastTurnAt = LastTurnAt,
        DirtyAtStart = DirtyAtStart,
        BodyTruncated = BodyTruncated,
        WeakEvidence = WeakEvidence,
        NeedsReview = NeedsReview,
        Review = Review?.Clone(),
    };

    /// <summary>短 id 前缀（面板与日志用）：todo-a1b2c3d4 → #a1b2c3d4。</summary>
    public string ShortId => Id.StartsWith("todo-", StringComparison.Ordinal) ? "#" + Id[5..] : "#" + Id;
}

/// <summary>Mutate 的可变上下文：闭包把「为什么不改」写进 Error，外层据此回填 out 参数。</summary>
public sealed class TodoChangeContext
{
    public string? Error { get; set; }
}

/// <summary>队列统计（queue.json 的 stats 段与面板头）。</summary>
public sealed record TodoQueueStats(
    int Pending, int Running, int Paused, int Review, int Done, int Blocked, int Failed, int Cancelled)
{
    public int Total => Pending + Running + Paused + Review + Done + Blocked + Failed + Cancelled;

    public string Summary =>
        $"{Pending} pending · {Running + Paused} active · {Review} awaiting verification · {Done} done · " +
        $"{Blocked + Failed} blocked";

    public static TodoQueueStats Of(IEnumerable<TodoItem> items)
    {
        var list = items as IReadOnlyCollection<TodoItem> ?? items.ToList();
        int Count(TodoStatus status) => list.Count(i => i.Status == status);
        return new TodoQueueStats(Count(TodoStatus.Pending), Count(TodoStatus.Running), Count(TodoStatus.Paused),
            Count(TodoStatus.Review), Count(TodoStatus.Done), Count(TodoStatus.Blocked), Count(TodoStatus.Failed),
            Count(TodoStatus.Cancelled));
    }
}

/// <summary>一次读取的队列快照（深拷贝；调用方改它不会影响磁盘）。</summary>
public sealed record TodoQueueSnapshot(
    int Version,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<TodoItem> Items,
    string? LoadError)
{
    public TodoQueueStats Stats => TodoQueueStats.Of(Items);
}

public sealed record TodoEventRecord(DateTimeOffset At, string Kind, string? TodoId, string Actor, string? Data);

/// <summary>
/// TODO 聚合面板的一个工作区来源。<see cref="Label"/> 与 <c>list_workspaces</c> 同源
/// （<c>WorkspaceLauncher.DisplayName</c>），<see cref="Path"/> 是规范化后的工作区根。
/// </summary>
public sealed record TodoWorkspaceSource(string Path, string Label, TodoStore Store)
{
    /// <summary>归属展示用：标签为空时按「未知」显示，不猜路径名。</summary>
    public string SafeLabel => string.IsNullOrWhiteSpace(Label) ? "Unknown" : Label;
}

/// <summary>证据校验的单条结果。</summary>
public sealed record TodoEvidenceCheck(
    string Kind,
    string Target,
    bool Ok,
    bool Strong,
    string Detail);

/// <summary>一次校验的合并结果：全部通过才允许转 Done；只有弱证据时打待人工抽查标记。</summary>
public sealed record TodoVerificationResult(
    bool Passed,
    bool WeakEvidence,
    IReadOnlyList<TodoEvidenceCheck> Checks,
    IReadOnlyList<string> Failures,
    string? Permission = null,
    string? PermissionMessage = null)
{
    public static TodoVerificationResult Pass(bool weak) => new(true, weak, [], []);
}
