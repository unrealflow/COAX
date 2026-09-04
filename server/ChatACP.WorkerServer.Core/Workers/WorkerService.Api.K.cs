using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Config;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// IWorkerService 剩余成员：快照/订阅、wait、notify 设置、模型/agent 切换、session
// 生命周期、导出、权限/confirm/elicitation pending 与 respond、restore。
// （workerService.ts 777-812 / 1176-1238 / 1476-1645 / 2412-2560 / 2616-2664 /
// 3668-3923 / 4023-4089 移植）
// ─────────────────────────────────────────────────────────────────────────────

public partial class WorkerService
{

    /// <summary>B1：Fork —— 新建会话并把当前 transcript（到 messageId 为止，含）复制为新会话历史。
    /// agent 侧为全新 ACP session（无法克隆其内部上下文），UI 保留完整历史。notify 重置 none。</summary>
    public void ForkSession(string workerId, string? localId, string? messageId)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = ResolveSession(slot, localId, null);
        bool busy;
        lock (_stateLock) busy = sess.Busy;
        if (busy) throw Err(ErrorCodes.Busy, "Worker is busy — stop the turn first");
        _ = Task.Run(async () =>
        {
            try
            {
                var newSessionId = await sess.Manager.NewSessionAsync(sess.Cwd, CancellationToken.None).ConfigureAwait(false);
                lock (_stateLock)
                {
                    var end = sess.Messages.Count;
                    if (!string.IsNullOrWhiteSpace(messageId))
                    {
                        var idx = sess.Messages.FindIndex(m => m.Id == messageId);
                        if (idx >= 0) end = idx + 1;
                    }
                    var copy = new List<WorkerMessageRecord>(end);
                    for (var i = 0; i < end && i < sess.Messages.Count; i++)
                    {
                        var m = sess.Messages[i];
                        copy.Add(new WorkerMessageRecord
                        {
                            Id = m.Id,
                            Role = m.Role,
                            Text = m.Text,
                            Kind = m.Kind,
                            Label = m.Label,
                            ToolKind = m.ToolKind,
                            Status = m.Status,
                            Detail = m.Detail,
                            DetailSections = m.DetailSections is null
                                ? null
                                : m.DetailSections.Select(s => new WorkerMessageDetailSection
                                {
                                    Kind = s.Kind,
                                    Label = s.Label,
                                    Body = s.Body,
                                }).ToList(),
                            Path = m.Path,
                            Variant = m.Variant,
                            Source = m.Source,
                        });
                    }
                    sess.Generation += 1;
                    sess.Messages.Clear();
                    sess.Messages.AddRange(copy);
                    sess.MessagesRevision++;
                    sess.Queue.Clear();
                    sess.LastError = null;
                    sess.NotifyMode = WorkerNotifyMode.None;
                    sess.SessionId = newSessionId;
                    sess.Status = WorkerSlotStatus.Idle;
                    slot.Status = WorkerSlotStatus.Idle;
                    slot.LastActiveAt = Now;
                    slot.WrittenFiles.Clear();
                }
                FireWorkerChanged(slot);
                PushSessionMessages(slot, sess);
            }
            catch (Exception err)
            {
                lock (_stateLock)
                {
                    sess.LastError = err.Message;
                    sess.Status = WorkerSlotStatus.Error;
                    slot.Status = WorkerSlotStatus.Error;
                }
                FireWorkerChanged(slot);
            }
        });
    }
}
