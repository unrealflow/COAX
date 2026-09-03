using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;

namespace ChatACP.WorkerServer.Core.Workers;

/// <summary>AgentManager 工厂（DI 用；集成层注册）。</summary>
public sealed class AgentManagerFactory : IAgentManagerFactory
{
    public IAgentManager Create(AgentManagerOptions options) => new Acp.AgentManager(options);
}

/// <summary>
/// Workflow 引擎的完成注入扩展点（引擎经 as 探测，WorkflowContracts.cs）：
/// v3 独立模式复用 NotifyInbox（设计文档 §10；无 inbox 记日志并静默丢）。
/// </summary>
public sealed partial class WorkerService : IWorkflowPrimaryNotify
{
    /// <summary>完成通知入队（workflow run 终态通知）。</summary>
    public void NotifyPrimary(string workspaceId, string text)
    {
        var inbox = _opts.NotifyInbox;
        if (inbox is null)
        {
            _sink.Log("warn", $"[workflow] primary notify dropped: no NotifyInbox configured");
            return;
        }
        var notice = new WorkerCompletionNotice
        {
            WorkspaceId = workspaceId,
            WorkerId = "",
            Duty = "",
            Status = WorkerSlotStatus.Idle,
            Ok = true,
            FinishedAt = Now,
            Text = text,
        };
        try
        {
            inbox.Enqueue(workspaceId, notice);
        }
        catch (Exception ex)
        {
            _sink.Log("warn", $"[workflow] primary notify failed: {ex.Message}");
        }
    }
}
