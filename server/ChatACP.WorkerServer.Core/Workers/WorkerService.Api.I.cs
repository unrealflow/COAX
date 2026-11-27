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

    /// <summary>
    /// AgentReverseHandlers.Elicitation 实现：allowAll + form → 按 schema 默认值
    /// accept；无面板连接 → decline（agent.ts 1922-1936 语义）。
    /// </summary>
    private async Task<JsonObject?> HandleElicitationAsync(WorkerSlot slot, WorkerSession sess, AgentEntry entry, ElicitationRequest req)
    {
        if (req.Mode == "form" && IsAllowAllPolicy(entry.ApprovalMode))
        {
            // accept with schema defaults
            var defaults = new JsonObject();
            if (req.Schema?["properties"] is JsonObject props)
            {
                foreach (var (key, node) in props)
                {
                    if (node is JsonObject prop && prop["default"] is not null)
                        defaults[key] = prop["default"]!.DeepClone();
                }
            }
            return new JsonObject { ["action"] = "accept", ["values"] = defaults };
        }
        if (!HasAnyClient()) return null; // decline
        var requestId = NewId("eli");
        var info = new PendingElicitationInfo
        {
            WorkspaceId = slot.WorkspaceId,
            RequestId = requestId,
            Mode = req.Mode,
            Message = req.Message,
            Schema = req.Schema,
            Url = req.Url,
        };
        var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock) _pendingElicitations[requestId] = new PendingElicitationEntry { Info = info, Tcs = tcs };
        try
        {
            _sink.ElicitationRequested(slot.WorkspaceId, info);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(120_000)).ConfigureAwait(false);
            return finished == tcs.Task ? await tcs.Task.ConfigureAwait(false) : null;
        }
        finally
        {
            lock (_stateLock) _pendingElicitations.Remove(requestId);
            _sink.ElicitationResolved(slot.WorkspaceId, requestId);
        }
    }

    /// <summary>elicitation.respond（HTTP API 层调用）。</summary>
    public bool ElicitationRespond(string requestId, JsonObject? values)
    {
        PendingElicitationEntry? pending;
        lock (_stateLock) _pendingElicitations.TryGetValue(requestId, out pending);
        if (pending is null) return false;
        pending.Tcs.TrySetResult(values);
        return true;
    }

    // ───────────────────────────── 改动审阅 / 还原（A3）─────────────────────────────

    /// <summary>
    /// open_diff：磁盘当前 vs session FileOrigins 基线（agent 改动前）的行级 diff。
    /// 无基线（agent 未写过该文件）→ hasBaseline:false；磁盘不存在 → exists:false。
    /// </summary>
    public JsonObject OpenDiff(string? workerId, string workspaceId, string path)
    {
        var slot = FindWorker(workerId);
        var sess = slot is not null && slot.Sessions.TryGetValue(slot.ActiveLocalId ?? "", out var s)
            ? s
            : null;
        if (sess is null)
            throw Err(ErrorCodes.WorkerNotFound, $"no active session for worker: {workerId}");
        var abs = WritePipeline.ResolveAbsolute(path, sess.Cwd);
        string? baseline;
        lock (_stateLock) sess.FileOrigins.TryGetValue(abs, out baseline);
        var current = DiskText.ReadOrNull(abs);
        if (baseline is null)
            return new JsonObject
            {
                ["path"] = abs,
                ["exists"] = current is not null,
                ["hasBaseline"] = false,
            };
        var diff = TextDiff.Compute(baseline, current);
        var hunks = new JsonArray();
        foreach (var hunk in diff.Hunks)
        {
            var lines = new JsonArray();
            foreach (var ln in hunk)
                lines.AddNode((JsonNode)new JsonObject { ["type"] = ln.Type, ["text"] = ln.Text });
            hunks.AddNode((JsonNode)new JsonObject { ["lines"] = lines });
        }
        return new JsonObject
        {
            ["path"] = abs,
            ["exists"] = current is not null,
            ["hasBaseline"] = true,
            ["added"] = diff.Added,
            ["removed"] = diff.Removed,
            ["hunks"] = hunks,
        };
    }

    /// <summary>
    /// workers.revert_file：把 session FileOrigins 基线写回磁盘（新增文件 → 删除）。
    /// 成功后同步 SnapshotStore 基线（防 stale-write 误拒后续 agent 写）。
    /// </summary>
    public JsonObject RevertFile(string workerId, string path)
    {
        var slot = RequireScopedWorker(workerId, null);
        var sess = slot.Sessions.TryGetValue(slot.ActiveLocalId ?? "", out var s) ? s : null;
        if (sess is null)
            throw Err(ErrorCodes.WorkerNotFound, $"no active session for worker: {workerId}");
        var abs = WritePipeline.ResolveAbsolute(path, sess.Cwd);
        string? baseline;
        lock (_stateLock) sess.FileOrigins.TryGetValue(abs, out baseline);
        if (baseline is null)
            throw Err(ErrorCodes.NotFound, $"no baseline recorded for: {abs} (agent never wrote it)");
        if (baseline.Length == 0 && !File.Exists(abs))
            throw Err(ErrorCodes.NotFound, $"file does not exist: {abs}");
        if (baseline.Length == 0)
        {
            File.Delete(abs);
        }
        else
        {
            var dir = Path.GetDirectoryName(abs);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(abs, baseline, new System.Text.UTF8Encoding(false));
        }
        lock (_stateLock)
        {
            sess.SnapshotStore.Set(abs, baseline);
            sess.FileOrigins.Remove(abs);
            var key = FsSnapshotStore.NormalizePathKey(abs);
            slot.WrittenFiles.RemoveAll(w => FsSnapshotStore.NormalizePathKey(w.Path) == key);
        }
        FireWorkerChanged(slot);
        return new JsonObject { ["path"] = abs, ["reverted"] = true };
    }

    /// <summary>workers.dismiss_writes：Keep All — 仅清 banner，文件保留磁盘改动。</summary>
    public JsonObject DismissWrites(string workerId)
    {
        var slot = RequireScopedWorker(workerId, null);
        ResetWrittenFilesBanner(slot);
        return new JsonObject { ["dismissed"] = true };
    }
}
