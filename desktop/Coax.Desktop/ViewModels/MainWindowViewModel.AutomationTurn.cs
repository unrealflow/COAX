using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 自动化 turn 作业「直接运行」的输入来源（2026-12-18）：
/// 从目标工作区已激活且最近回合完成的会话里取最后一条回答；<c>@all</c> 走所有驻留工作区。
/// 没有可用会话时返回 null，由 <see cref="AutomationService"/> 使用默认正文。
/// </summary>
public partial class MainWindowViewModel
{
    private AutomationService.PrimaryTurnOutput? LastCompletedTurnForAutomationOnUi(string workspace)
    {
        // 旧作业没有工作区字段：按当前工作区处理（与 OwnerFor 的「第一个驻留工作区」语义一致）。
        if (string.IsNullOrWhiteSpace(workspace)) return FindCompletedTurn(_state);
        if (AutomationService.IsAllWorkspacesTarget(workspace))
        {
            var seen = new HashSet<WorkspaceState>(ReferenceEqualityComparer.Instance);
            if (Host is { } host)
            {
                foreach (var state in host.Residents.Values)
                {
                    if (!seen.Add(state)) continue;
                    if (FindCompletedTurn(state) is { } found) return found;
                }
            }
            return FindCompletedTurn(_state);
        }

        if (Host is { } residents)
        {
            foreach (var state in residents.Residents.Values)
            {
                if (SameWorkspace(state.Cwd, workspace)
                    && FindCompletedTurn(state) is { } found)
                    return found;
            }
        }
        return SameWorkspace(_state.Cwd, workspace) ? FindCompletedTurn(_state) : null;
    }

    private static AutomationService.PrimaryTurnOutput? FindCompletedTurn(WorkspaceState state) =>
        FindCompletedTurn(state.Sessions, state.ActiveSession);

    /// <summary>纯选择逻辑：当前会话优先，其余按标签顺序从后往前；跳过运行中 / 空回答 / Super 会话。</summary>
    internal static AutomationService.PrimaryTurnOutput? FindCompletedTurn(
        IReadOnlyList<SessionRuntime> sessions, SessionRuntime? active)
    {
        if (active is { } current && TryCompletedAnswer(current, out var activeText))
            return Output(current, activeText);
        for (var i = sessions.Count - 1; i >= 0; i--)
        {
            var runtime = sessions[i];
            if (ReferenceEquals(runtime, active)) continue;
            if (TryCompletedAnswer(runtime, out var text)) return Output(runtime, text);
        }
        return null;
    }

    private static bool TryCompletedAnswer(SessionRuntime runtime, out string text)
    {
        text = "";
        // 跑着回合的会话没有「已完成消息」；Super 全局会话不在工作区标签里，这里再兜一层。
        if (runtime.Busy || runtime.IsSuperagent) return false;
        var answer = TurnAnswerSegment.Of(runtime.Rows, runtime.TurnAssistantText);
        if (string.IsNullOrWhiteSpace(answer)) return false;
        text = answer;
        return true;
    }

    private static AutomationService.PrimaryTurnOutput Output(SessionRuntime runtime, string text)
    {
        // SessionRuntime.TurnSeq 目前没有自增点；控制层的 UserTurnSeq 是真实用户回合的权威序号。
        var turnId = runtime.Controller?.UserTurnSeq ?? runtime.TurnSeq;
        return new(text, turnId, string.IsNullOrEmpty(runtime.SessionId) ? null : runtime.SessionId,
            DateTimeOffset.Now, string.IsNullOrEmpty(runtime.AgentName) ? null : runtime.AgentName);
    }

    private static bool SameWorkspace(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            return string.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'),
                Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
