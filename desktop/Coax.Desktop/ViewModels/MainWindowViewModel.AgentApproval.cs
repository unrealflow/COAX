using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coax.AgentProtocol;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Agent 的权限审批表面（设计 2026-12-29 §3）：宿主 <c>permission_request</c> 与需要授权的
/// <c>coax_do</c> / 写工具调用挂起在这里，卡片落进发起本次调用所在的 Agent 会话流，等用户点批准 / 拒绝。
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

    /// <summary>
    /// 自动同意开关（默认开，设置页 Runtime toggles 可切换，写回 <c>agents.json</c> 的 <c>agent.autoApprove</c>）：
    /// 打开时 Super agent 的命令审批与宿主权限请求都不弹卡，直接按批准 / 整场放行处理。
    /// </summary>
    [ObservableProperty]
    private bool _agentAutoApprove = true;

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
        if (AgentAutoApprove) return CommandApprovalDecision.Approved;

        var pending = new TaskCompletionSource<CommandApprovalDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        PermissionCardRow? card = null;
        await _ui.InvokeAsync(() =>
        {
            card = new PermissionCardRow(
                request.Name,
                "If approved, this runs immediately: " +
                (string.IsNullOrWhiteSpace(request.OnApprove) ? request.Description : request.OnApprove),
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

    private const string PermissionAllowOnceOption = "allow_once";
    private const string PermissionAllowForSessionOption = "allow_for_session";
    private const string PermissionAllowAlwaysOption = "allow_always";
    private const string PermissionCancelOption = "cancel";

    /// <summary>未决的宿主权限请求（卡片 → 决策）。结算在 UI 线程、等待在宿主帧循环线程。</summary>
    private readonly ConcurrentDictionary<PermissionCardRow, TaskCompletionSource<string>>
        _pendingPermissions = new();

    /// <summary>
    /// 宿主 <c>permission_request</c> 的桌面桥：按 Kind 生成标题 / 说明 / 可选项，卡片落进 Agent 会话流，
    /// 等用户裁决后返回 <c>allow_once</c> / <c>allow_for_session</c> / <c>cancel</c>。
    /// 取消时收口卡片并返回 <c>cancel</c>。
    /// </summary>
    private async Task<string> RequestAgentPermissionAsync(AgentWire.PermissionRequestEvent request, CancellationToken ct)
    {
        if (AgentAutoApprove) return PermissionAllowAlwaysOption;
        if (_superRuntime is not { } runtime) return PermissionCancelOption;

        var (title, description, pathText, options, destructive) = DescribeAgentPermission(request);
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        PermissionCardRow? card = null;
        await _ui.InvokeAsync(() =>
        {
            card = new PermissionCardRow(title, description, pathText, options,
                (row, optionId) => ResolveAgentPermission(row, optionId), destructive);
            _pendingPermissions[card] = pending;
            runtime.Rows.Add(card);
            NotifyAttention(runtime, "permission");
            if (!ReferenceEquals(runtime, ChatSurface)) runtime.Unread++;
        }).ConfigureAwait(false);

        if (ct.IsCancellationRequested && _pendingPermissions.TryRemove(card!, out var early))
        {
            early.TrySetResult(PermissionCancelOption);
            _ui.Post(() => CloseCommandCard(card!, "Cancelled — request not executed"));
        }

        using var registration = ct.Register(() =>
        {
            if (!_pendingPermissions.TryRemove(card!, out var waiting)) return;
            waiting.TrySetResult(PermissionCancelOption);
            _ui.Post(() => CloseCommandCard(card!, "Cancelled — request not executed"));
        });

        return await pending.Task.ConfigureAwait(false);
    }

    private static (string Title, string Description, string? PathText,
        List<PermissionOptionViewModel> Options, bool Destructive) DescribeAgentPermission(
        AgentWire.PermissionRequestEvent request)
    {
        var destructive = request.OutsideSandbox;
        var title = request.Kind switch
        {
            "commandExecution" => "Run command",
            "fileChange" => "Change files",
            "skill" => "Use skill",
            "browser" => "Control browser",
            "credential" => "Use credential",
            "sessionDeletion" => "Delete session",
            _ => "Coordinator permission request",
        };
        var description = request.Kind switch
        {
            "commandExecution" => JoinNonEmpty(
                request.Reason,
                request.OutsideSandbox ? "This command runs outside the sandbox." : null)
                ?? "The Coordinator wants to run a command.",
            "fileChange" => JoinNonEmpty(request.Reason, "The Coordinator wants to modify files.")
                ?? "The Coordinator wants to modify files.",
            "skill" => JoinNonEmpty(request.Server, request.SkillName, request.Detail)
                ?? "The Coordinator wants to use a skill.",
            "browser" => JoinNonEmpty(request.Browser, request.Profile, request.Site)
                ?? "The Coordinator wants to control the browser.",
            "credential" => JoinNonEmpty(request.Action, request.Subject, request.Detail)
                ?? "The Coordinator wants to use a credential.",
            "sessionDeletion" => request.Detail ?? "The Coordinator wants to delete a session.",
            _ => JoinNonEmpty(request.ReviewDescription, request.Detail)
                ?? "The Coordinator requests permission.",
        };
        var pathText = request.Kind switch
        {
            "commandExecution" => request.Command,
            "fileChange" => request.GrantRoot,
            _ => request.Detail,
        };
        var options = new List<PermissionOptionViewModel>
        {
            new(PermissionAllowOnceOption, "Allow once", "allow"),
            new(PermissionAllowForSessionOption, "Allow for this session", "allow"),
            new(PermissionCancelOption, "Cancel", "reject"),
        };
        return (title, description, pathText, options, destructive);
    }

    private static string? JoinNonEmpty(params string?[] parts)
    {
        var list = parts.Where(part => !string.IsNullOrWhiteSpace(part)).ToArray();
        return list.Length == 0 ? null : string.Join(" · ", list);
    }

    /// <summary>卡片上的权限决定（按钮命令，UI 线程）。</summary>
    private void ResolveAgentPermission(PermissionCardRow row, string? optionId)
    {
        row.IsResolved = true;
        var chosen = row.Options.FirstOrDefault(o => o.OptionId == optionId);
        row.ResolvedText = chosen is null
            ? "Cancelled"
            : (chosen.IsReject ? "Rejected" : "Allowed") + ": " + chosen.Name;
        if (_pendingPermissions.TryRemove(row, out var pending))
            pending.TrySetResult(optionId ?? PermissionCancelOption);
    }

    /// <summary>Agent 回合收尾（完成 / 停止 / 异常）时结算所有未决权限卡：按取消收口，返回 <c>cancel</c>。</summary>
    private void CancelPendingAgentPermissions(string text)
    {
        foreach (var row in _pendingPermissions.Keys.ToArray())
        {
            if (!_pendingPermissions.TryRemove(row, out var waiting)) continue;
            waiting.TrySetResult(PermissionCancelOption);
            CloseCommandCard(row, text);
        }
    }
}
