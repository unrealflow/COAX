using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Config;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// WorkerService — 会话 spawn / ensureWorker 复用策略 / send / wait / runPrompt /
// cancel / stop / auto-continue（workerService.ts 857-993, 1732-1950, 1974-2345,
// 2676-3100, 3553-3666, 3975-4021 移植）。
// ─────────────────────────────────────────────────────────────────────────────

public sealed partial class WorkerService
{

    private void RecordWorkerWrite(WorkerSlot slot, WorkerSession sess, string absPath)
    {
        WorkerMessageRecord record;
        lock (_stateLock)
        {
            var key = FsSnapshotStore.NormalizePathKey(absPath);
            var existingIdx = slot.WrittenFiles.FindIndex(w => FsSnapshotStore.NormalizePathKey(w.Path) == key);
            if (existingIdx >= 0) slot.WrittenFiles.RemoveAt(existingIdx);
            slot.WrittenFiles.Add(new WorkerWriteRecord { Path = absPath, At = Now, LocalId = sess.LocalId });
            while (slot.WrittenFiles.Count > MaxWrittenFiles)
                slot.WrittenFiles.RemoveAt(0);
            record = new WorkerMessageRecord
            {
                Id = NewId("w"),
                Role = "system",
                Text = "",
                Kind = "tool",
                Label = Path.GetFileName(absPath),
                Status = "completed",
                Detail = absPath,
                Source = "system",
            };
            sess.Messages.Add(record);
            sess.MessagesRevision++;
        }
        FireWorkerChanged(slot);
        _sink.WorkerChunk(slot.WorkspaceId, slot.WorkerId, sess.LocalId, record, sess.MessagesRevision);
    }

    private void FireWorkerChanged(WorkerSlot slot) => _sink.WorkerChanged(slot.WorkspaceId, ToListItem(slot));

    private void PushSessionMessages(WorkerSlot slot, WorkerSession sess)
    {
        List<WorkerMessageRecord> snapshot;
        bool truncated;
        long revision;
        lock (_stateLock)
        {
            (snapshot, truncated) = UiMessages.Limit(sess.Messages.ToList(), UiMessages.MaxUiSessionMessages);
            revision = sess.MessagesRevision;
        }
        _sink.WorkerMessages(slot.WorkspaceId, slot.WorkerId, sess.LocalId, snapshot, truncated, revision);
    }
}

/// <summary>agents.json workers.lastUsed 读取接缝（AgentsConfig 实现；集成方若替换实现需同时实现）。</summary>
public interface IAgentsConfigLastUsed
{
    JsonObject? GetLastUsed();
}
