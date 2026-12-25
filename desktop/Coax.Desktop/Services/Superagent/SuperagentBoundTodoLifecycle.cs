using System;
using System.Collections.Generic;
using System.Linq;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services.Superagent;

/// <summary><c>create_session(todoId)</c> 的认领结果；<see cref="ErrorCode"/> 为 null 表示已认领并计了一次回合。</summary>
public sealed record SuperagentTodoClaim(TodoItem? Item, string? ErrorCode, string? Message)
{
    public bool Ok => Item is not null && ErrorCode is null;

    public static SuperagentTodoClaim Success(TodoItem item) => new(item, null, null);

    public static SuperagentTodoClaim Fail(string errorCode, string message) => new(null, errorCode, message);
}

/// <summary>绑定会话回合结束时的回收去向。</summary>
public enum SuperagentBoundTodoEnd
{
    /// <summary>条目已是终态（Done / Blocked / Failed / Cancelled）：只清绑定。</summary>
    Completed,

    /// <summary>仍是 Running 且未到回合上限：转 Paused，下一次接管可继续。</summary>
    Paused,

    /// <summary>仍是 Running 且到了回合上限：转 Blocked。</summary>
    Blocked,

    /// <summary>条目不在队列 / 已不是 Running：只清绑定，不改状态。</summary>
    Detached,
}

/// <summary>一次回收的落点（<see cref="StatusAfter"/> 是写盘后的读回值）。</summary>
public sealed record SuperagentBoundTodoReclaim(string TodoId, TodoStatus? StatusBefore, TodoStatus? StatusAfter,
    SuperagentBoundTodoEnd End, int Attempts, string? Error);

/// <summary>
/// 派发会话绑定 TODO 的生命周期（设计文档 §3.3.1）：
/// 认领 → 计一次回合 → 回合结束仍未提交完成时回收，避免永久占住 Running。
/// 纯服务（只依赖 <see cref="TodoStore"/>），窗口与单测共用同一条实现。
/// </summary>
public static class SuperagentBoundTodoLifecycle
{
    public const string Actor = "superagent";

    /// <summary>会话创建失败的回滚原因（认领后必须回到 Paused，不留 Running）。</summary>
    public const string CreateFailedReason = "Failed to create the dispatch session";

    /// <summary>回合结束仍未提交完成：转 Paused，可继续。</summary>
    public const string EndedWithoutDoneReason = "Dispatch session ended without completing";

    /// <summary>回合数到上限：转 Blocked。</summary>
    public const string TurnLimitReason = "Turn limit exceeded";

    /// <summary>认领成功但计回合写盘被拒。</summary>
    public const string BeginTurnFailedReason = "Failed to record the turn after claiming";

    /// <summary>回收事件种类（只记仍是 Running 的那条路径）。</summary>
    public const string EndedEventKind = "todo.bound-session-ended";

    /// <summary>
    /// 认领：只接受 Pending / Paused；成功的条目置 Running 并计一次 attempt。
    /// <paramref name="otherStores"/> 只在目标工作区找不到该 id 时用于区分 WORKSPACE_MISMATCH。
    /// </summary>
    public static SuperagentTodoClaim Claim(TodoStore store, string? todoId, IEnumerable<TodoStore>? otherStores = null)
    {
        if (string.IsNullOrWhiteSpace(todoId))
            return SuperagentTodoClaim.Fail("TODO_UNKNOWN_ID", "todoId 不能为空");
        var id = todoId.Trim();
        var item = store.Get(id);
        if (item is null)
        {
            if (otherStores is not null && otherStores.Any(other => other.Get(id) is not null))
                return SuperagentTodoClaim.Fail("WORKSPACE_MISMATCH", $"TODO {id} 不属于该工作区");
            return SuperagentTodoClaim.Fail("TODO_UNKNOWN_ID", "没有这个 TODO：" + id);
        }
        if (item.Status == TodoStatus.Running)
            return SuperagentTodoClaim.Fail("TODO_ALREADY_RUNNING", $"TODO {id} 正在执行中");
        if (item.Status is not (TodoStatus.Pending or TodoStatus.Paused))
            return SuperagentTodoClaim.Fail("TODO_NOT_CLAIMABLE", $"TODO {id} 状态 {item.Status} 不可认领");

        var claimed = store.Claim(id, out var error);
        if (claimed is null)
            return SuperagentTodoClaim.Fail("TODO_WRITE_FAILED", error ?? "认领写盘失败");
        if (store.BeginTurn(id) == 0)
        {
            // 不能留下没有 attempt 的 Running：退回 Paused 并如实报错。
            store.Pause(id, BeginTurnFailedReason, Actor);
            return SuperagentTodoClaim.Fail("TODO_WRITE_FAILED", "认领后计回合失败（队列写入被拒）");
        }
        return SuperagentTodoClaim.Success(store.Get(id) ?? claimed);
    }

    /// <summary>会话创建失败的回滚：认领后的条目不留在 Running。</summary>
    public static bool Rollback(TodoStore store, string? todoId) =>
        !string.IsNullOrWhiteSpace(todoId) && store.Pause(todoId.Trim(), CreateFailedReason, Actor);

    /// <summary>
    /// 对一个已绑定条目的运行时做回收并清 <see cref="SessionRuntime.BoundTodoId"/>：
    /// 派发返回时（首回合已经结束）与之后每个 <c>OnTurnEnded</c> 共用这一处，保证只收口一次。
    /// </summary>
    public static SuperagentBoundTodoReclaim? Reconcile(SessionRuntime runtime, TodoStore store, int maxTurnsPerTodo)
    {
        if (runtime.BoundTodoId is not { Length: > 0 } todoId) return null;
        runtime.BoundTodoId = null;
        return Reclaim(store, todoId, maxTurnsPerTodo);
    }

    /// <summary>
    /// 回合结束回收：终态只清绑定；仍是 Running 时按 attempt 上限转 Blocked，否则转 Paused。
    /// 返回 null 表示没有绑定。调用方负责清 <c>SessionRuntime.BoundTodoId</c>。
    /// </summary>
    public static SuperagentBoundTodoReclaim? Reclaim(TodoStore store, string? todoId, int maxTurnsPerTodo)
    {
        if (string.IsNullOrWhiteSpace(todoId)) return null;
        var id = todoId.Trim();
        var item = store.Get(id);
        if (item is null)
            return new(id, null, null, SuperagentBoundTodoEnd.Detached, 0, null);
        if (item.IsTerminal)
            return new(id, item.Status, item.Status, SuperagentBoundTodoEnd.Completed, item.Attempts, null);
        if (item.Status != TodoStatus.Running)
            return new(id, item.Status, item.Status, SuperagentBoundTodoEnd.Detached, item.Attempts, null);

        var limit = Math.Max(1, maxTurnsPerTodo);
        var block = item.Attempts >= limit;
        var written = block
            ? store.Block(id, TurnLimitReason, Actor)
            : store.Pause(id, EndedWithoutDoneReason, Actor);
        var after = store.Get(id);
        if (!written)
            return new(id, item.Status, after?.Status, SuperagentBoundTodoEnd.Detached, item.Attempts, "write failed");

        store.AppendEvent(EndedEventKind, id, Actor,
            $"status={after?.Status.ToString().ToLowerInvariant() ?? "unknown"} " +
            $"attempt={item.Attempts} max={limit} reason={(block ? TurnLimitReason : EndedWithoutDoneReason)}");
        return new(id, item.Status, after?.Status,
            block ? SuperagentBoundTodoEnd.Blocked : SuperagentBoundTodoEnd.Paused, item.Attempts, null);
    }
}
