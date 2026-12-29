using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Super agent 的命令审批表面（设计 2026-12-29 §3）：需要授权的 <c>coax_do</c> / 写工具调用
/// 挂起在这里，卡片落进发起本次调用所在的 Super 会话流，等用户点批准 / 拒绝。
/// <para>
/// 审批卡复用 ACP 的 <see cref="PermissionCardRow"/> 链路（同一模板、同一注意力徽标），
/// 只多一条「destructive」标记。批准后注册表以已授权身份继续执行同一次调用，结果原样回给模型侧；
/// 拒绝 / 超时 / 回合取消都让命令不执行，卡片收口为不可点。
/// </para>
/// </summary>
public partial class MainWindowViewModel
{
    private const string CommandApproveOption = "approve";
    private const string CommandRejectOption = "reject";

    /// <summary>未决的命令审批（卡片 → 决策）。结算在 UI 线程、等待在工具线程，故用并发字典。</summary>
    private readonly ConcurrentDictionary<PermissionCardRow, TaskCompletionSource<CommandApprovalDecision>>
        _pendingCommandApprovals = new();

    /// <summary>
    /// 注册表的 <see cref="CoaxCommandRegistry.ApprovalHandler"/>：把请求变成 Super 会话流里的一张卡，
    /// 等用户裁决。<paramref name="ct"/> 由注册表按「回合取消 / 审批超时」链接好，触发即收口卡片。
    /// </summary>
    private async Task<CommandApprovalDecision> RequestCommandApprovalAsync(CommandApprovalRequest request,
        CancellationToken ct)
    {
        if (_superRuntime is not { } runtime) return CommandApprovalDecision.Unavailable;

        var pending = new TaskCompletionSource<CommandApprovalDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        PermissionCardRow? card = null;
        await _ui.InvokeAsync(() =>
        {
            card = new PermissionCardRow(
                request.Name,
                $"Super command needs your approval ({request.Reason}). {request.Description}",
                request.ArgsSummary,
                [
                    new PermissionOptionViewModel(CommandApproveOption, "Approve", "allow"),
                    new PermissionOptionViewModel(CommandRejectOption, "Reject", "reject"),
                ],
                (row, optionId) => ResolveCommandApproval(row, optionId),
                request.Destructive);
            _pendingCommandApprovals[card] = pending;
            runtime.Rows.Add(card);
            // 与 ACP 权限卡同一纪律：进注意力收件箱；后台会话的卡只在自己那条流里累计未读。
            NotifyAttention(runtime, "permission");
            if (!ReferenceEquals(runtime, ChatSurface)) runtime.Unread++;
        }).ConfigureAwait(false);

        // 卡片落下前回合就已经停了：立刻收口，不留一张还能点的僵尸卡。
        if (ct.IsCancellationRequested)
        {
            if (_pendingCommandApprovals.TryRemove(card!, out var early))
                early.TrySetResult(CommandApprovalDecision.Cancelled);
            _ui.Post(() => CloseCommandCard(card!, "No decision — command not executed"));
        }

        using var registration = ct.Register(() =>
        {
            if (!_pendingCommandApprovals.TryRemove(card!, out var waiting)) return;
            waiting.TrySetResult(CommandApprovalDecision.Cancelled);
            _ui.Post(() => CloseCommandCard(card!, "No decision — command not executed"));
        });

        return await pending.Task.ConfigureAwait(false);
    }

    /// <summary>卡片上的批准 / 拒绝（按钮命令，UI 线程）。</summary>
    private void ResolveCommandApproval(PermissionCardRow row, string? optionId)
    {
        row.IsResolved = true;
        var approved = string.Equals(optionId, CommandApproveOption, StringComparison.Ordinal);
        row.ResolvedText = approved ? "Approved — running now" : "Rejected — command not executed";
        if (_pendingCommandApprovals.TryRemove(row, out var pending))
            pending.TrySetResult(approved ? CommandApprovalDecision.Approved : CommandApprovalDecision.Denied);
    }

    /// <summary>把仍未决的审批卡收口为不可点（回合结束 / 取消）。</summary>
    private void CloseCommandCard(PermissionCardRow row, string text)
    {
        if (row.IsResolved) return;
        row.IsResolved = true;
        row.ResolvedText = text;
    }

    /// <summary>
    /// Super 回合收尾（完成 / 停止 / 异常）时结算所有未决审批：工具侧可能已被框架中止，
    /// 不能留下一张还挂着、点了也没人接的卡。
    /// </summary>
    private void CancelPendingCommandApprovals(string text)
    {
        foreach (var row in _pendingCommandApprovals.Keys.ToArray())
        {
            if (!_pendingCommandApprovals.TryRemove(row, out var waiting)) continue;
            waiting.TrySetResult(CommandApprovalDecision.Cancelled);
            CloseCommandCard(row, text);
        }
    }
}
