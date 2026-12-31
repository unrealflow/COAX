using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Fs;
using ChatACP.WorkerServer.Core.Text;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// Worker 写文件管线（设计文档 §6.7 / workerService.ts workerWriteFile 2242-2345）。
// 顺序固定：duty 门闩 → 工作区边界 → dirtyFilePolicy → stale-write guard →
// create parent dirs → 写盘 → 回读校验 → 记账。
// 错误码与文案对齐 TS 版：WRITE_FORBIDDEN / WRITE_OUTSIDE_WORKSPACE /
// DIRTY_FILE_CONFLICT / STALE_WRITE / WRITE_FAILED / WRITE_VERIFY_FAILED。
// ─────────────────────────────────────────────────────────────────────────────

public sealed class WritePipelineRequest
{
    public required string WorkspaceId { get; init; }
    public required string Duty { get; init; }
    /// <summary>工作区边界判定的根目录（index 0 = 主 workspace folder）。</summary>
    public required IReadOnlyList<string> WorkspaceRoots { get; init; }
    /// <summary>会话 cwd（相对路径基准）。</summary>
    public required string Cwd { get; init; }
    /// <summary>worker（duty 门闩）| hub（primary 语义，允许写）。</summary>
    public string Role { get; init; } = "worker";
    /// <summary>agent 传入的原始路径（可相对）。</summary>
    public required string FilePath { get; init; }
    public required string Content { get; init; }
    /// <summary>stale-write 基线（agent 读/写播种）。</summary>
    public required FsSnapshotStore SnapshotStore { get; init; }
    /// <summary>chatacp.fs.writeGuard（reject=on / off），默认开。</summary>
    public bool GuardEnabled { get; init; } = true;
    /// <summary>chatacp.fs.preserveEol，默认开。</summary>
    public bool PreserveEol { get; init; } = true;
    /// <summary>confirm | block | off（workers.dirtyFilePolicy）。</summary>
    public string DirtyFilePolicy { get; init; } = "confirm";
    /// <summary>
    /// bridge `dirty_paths` 查询（Primary Keep/Undo 脏路径交集）。
    /// null / 返回 null（bridge 不可用）→ 视为无脏文件。
    /// </summary>
    public Func<JsonObject, Task<JsonObject?>>? DirtyPathsQuery { get; init; }
    /// <summary>
    /// confirm 面板交互（WorkerService 负责生成 requestId + PendingConfirmInfo +
    /// sink.ConfirmRequested + 等 confirms.respond）。null 或返回 false / 超时 /
    /// 无 SSE 客户端 → 拒绝（DIRTY_FILE_CONFLICT）。
    /// </summary>
    public Func<string, Task<bool>>? ConfirmAsync { get; init; }
    public bool HasConfirmClient { get; init; }
    public int ConfirmTimeoutMs { get; init; } = 120_000;
    /// <summary>记账回调（writtenFiles + message tool 行 + chunk 事件）。</summary>
    public Action<string>? OnWritten { get; init; }
    /// <summary>
    /// 写前回调（guard 通过后、createParentDirs/写盘前）：记录 agent 改动前的
    /// 原始内容供 open_diff / revert_file（A3）。参数 = (absPath, lastProvided, current)。
    /// </summary>
    public Action<string, string?, string?>? OnBeforeWrite { get; init; }
}

public static class WritePipeline
{
    /// <summary>执行写管线。成功返回绝对路径；失败抛 WorkerServerException。</summary>
    public static async Task<string> WriteAsync(WritePipelineRequest req)
    {
        // 1) duty 门闩 — only developer may write（hub = primary 语义，恒允许）。
        if (req.Role != "hub")
        {
            var dutyGate = WorkerDuty.AssertWorkerWriteAllowed(req.Duty);
            if (!dutyGate.Ok)
                throw new WorkerServerException(dutyGate.Code!, $"{dutyGate.Code}: {dutyGate.Message}");
        }

        // 2) 工作区边界 — resolve abs (relative → cwd) then reject outside.
        var abs = ResolveAbsolute(req.FilePath, req.Cwd);
        var wsGate = WorkerDuty.AssertWorkerWriteInWorkspace(abs, req.WorkspaceRoots);
        if (!wsGate.Ok)
            throw new WorkerServerException(wsGate.Code!, $"{wsGate.Code}: {wsGate.Message}");

        // 3) dirtyFilePolicy（confirm 判定用 bridge dirty_paths；bridge 不可用视为无脏文件）。
        if (req.DirtyFilePolicy != "off" && req.DirtyPathsQuery is not null)
        {
            if (await IsPrimaryDirtyPathAsync(abs, req))
            {
                var baseName = Path.GetFileName(abs);
                if (req.DirtyFilePolicy == "block")
                    throw new WorkerServerException(ErrorCodes.DirtyFileConflict,
                        $"Path has pending Primary Keep/Undo edits: {baseName}");
                var approved = false;
                if (req.ConfirmAsync is not null && req.HasConfirmClient)
                {
                    var confirmTask = req.ConfirmAsync(abs);
                    var timeoutTask = Task.Delay(Math.Max(1, req.ConfirmTimeoutMs));
                    var finished = await Task.WhenAny(confirmTask, timeoutTask).ConfigureAwait(false);
                    approved = finished == confirmTask && confirmTask.Result;
                }
                // 无 SSE 客户端 / 超时 / 拒绝 → DIRTY_FILE_CONFLICT
                if (!approved)
                    throw new WorkerServerException(ErrorCodes.DirtyFileConflict,
                        $"User blocked worker write on dirty Primary path: {baseName}");
            }
        }

        // 4) stale-write guard（先于 createDirectory）+ EOL/BOM 归一。
        var current = DiskText.ReadOrNull(abs);
        var lastProvided = req.SnapshotStore.Get(abs);
        var decision = WriteGuard.Guard(new WriteGuardArgs
        {
            Path = abs,
            Incoming = req.Content,
            Current = current,
            LastProvided = lastProvided,
            GuardEnabled = req.GuardEnabled,
            PreserveEol = req.PreserveEol,
        });
        if (decision.Rejected)
        {
            // 拒绝：基线重设为磁盘当前（防重试死循环），然后抛错让 agent 重读。
            WriteGuard.RecordOutcome(req.SnapshotStore, abs, decision, current);
            throw new WorkerServerException(ErrorCodes.StaleWrite, decision.Message!);
        }
        var toWrite = decision.Content;

        // 4.5) 写前回调：记录改动前原始内容（open_diff / revert_file 基线）。
        req.OnBeforeWrite?.Invoke(abs, lastProvided, current);

        // 5) create parent dirs.
        try
        {
            var dir = Path.GetDirectoryName(abs);
            if (!string.IsNullOrEmpty(dir)) HostIo.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            // parent may already exist; write will fail clearly if not
            System.Diagnostics.Trace.WriteLine($"[write-pipeline] 创建父目录失败 {abs}：{ex.Message}");
        }

        // 6) 写盘。按磁盘原编码写回（GBK 文件仍写 GBK；无法表示新字符时退回 UTF-8），
        //    否则 agent 全量重写会把整个文件的编码换掉。大文件只采样头尾判定编码（B1-4 / P-03）。
        var sample = HostIo.FileExists(abs)
            ? Text.TextCodec.ReadSample(abs)
            : new Text.TextCodec.FileSample([], [], false);
        var bytes = Text.TextCodec.EncodeLike(toWrite, sample, out _);
        try
        {
            if (HostIo.WriteBytesHook is not null) HostIo.WriteBytes(abs, bytes);
            else AtomicFile.WriteAllBytes(abs, bytes);
        }
        catch (Exception err)
        {
            throw new WorkerServerException(ErrorCodes.WriteFailed,
                $"WRITE_FAILED: Host could not write {abs}: {err.Message}");
        }

        // 7) 回读校验 — the agent never sees success when the file did not change.
        //    大文件（> 8 MiB）用长度 + 流式 SHA-256，避免两次全量读入内存。
        const int HashVerifyThresholdBytes = 8 * 1024 * 1024;
        if (HostIo.ReadBytesHook is not null || bytes.Length <= HashVerifyThresholdBytes)
        {
            byte[]? got;
            try
            {
                got = HostIo.ReadBytes(abs);
                if (got is null) throw new IOException("file not readable afterward");
            }
            catch (Exception err)
            {
                throw new WorkerServerException(ErrorCodes.WriteVerifyFailed,
                    $"WRITE_VERIFY_FAILED: Host reported write of {abs} but file is not readable afterward: {err.Message}");
            }
            if (!got.AsSpan().SequenceEqual(bytes))
            {
                throw new WorkerServerException(ErrorCodes.WriteVerifyFailed,
                    $"WRITE_VERIFY_FAILED: Host wrote {abs} but on-disk content differs " +
                    $"(got {got.Length} bytes, expected {bytes.Length}). The write did not take effect.");
            }
        }
        else
        {
            try
            {
                using var stream = new FileStream(abs, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length != bytes.Length)
                {
                    throw new WorkerServerException(ErrorCodes.WriteVerifyFailed,
                        $"WRITE_VERIFY_FAILED: Host wrote {abs} but on-disk content differs " +
                        $"(got {stream.Length} bytes, expected {bytes.Length}). The write did not take effect.");
                }
                var expected = System.Security.Cryptography.SHA256.HashData(bytes);
                var actual = await System.Security.Cryptography.SHA256.HashDataAsync(stream).ConfigureAwait(false);
                if (!actual.AsSpan().SequenceEqual(expected))
                {
                    throw new WorkerServerException(ErrorCodes.WriteVerifyFailed,
                        $"WRITE_VERIFY_FAILED: Host wrote {abs} but on-disk content differs " +
                        $"(sha256 mismatch, {stream.Length} bytes). The write did not take effect.");
                }
            }
            catch (WorkerServerException)
            {
                throw;
            }
            catch (Exception err)
            {
                throw new WorkerServerException(ErrorCodes.WriteVerifyFailed,
                    $"WRITE_VERIFY_FAILED: Host reported write of {abs} but file is not readable afterward: {err.Message}");
            }
        }

        // 8) 记账：写成功后播种快照（写后更新基线）+ writtenFiles / message 行。
        req.SnapshotStore.Set(abs, toWrite);
        req.OnWritten?.Invoke(abs);
        return abs;
    }

    /// <summary>workerService.ts workerReadFile 同构：相对 → cwd，missing → null。</summary>
    public static string? ReadTextFile(string cwd, string filePath)
    {
        var abs = ResolveAbsolute(filePath, cwd);
        return DiskText.ReadOrNull(abs);
    }

    public static string ResolveAbsolute(string filePath, string cwd)
    {
        var raw = filePath ?? "";
        if (Path.IsPathRooted(raw)) return Path.GetFullPath(raw);
        var baseDir = string.IsNullOrWhiteSpace(cwd) ? Directory.GetCurrentDirectory() : cwd;
        return Path.GetFullPath(System.IO.Path.Combine(baseDir, raw));
    }

    /// <summary>
    /// dirtyFileGuard.ts isPrimaryDirtyPath 移植：bridge dirty_paths 返回命中列表，
    /// 比较键 = workspace 相对路径 + '/' 化 + 小写，无根时绝对路径小写。
    /// </summary>
    private static async Task<bool> IsPrimaryDirtyPathAsync(string absPath, WritePipelineRequest req)
    {
        JsonObject? result;
        try
        {
            result = await req.DirtyPathsQuery!(new JsonObject { ["paths"] = new JsonArray(absPath) }).ConfigureAwait(false);
        }
        catch
        {
            result = null; // bridge 异常视为无脏文件
        }
        if (result is null) return false;

        // 插件侧返回 { dirty: string[] }（或 { paths: string[] }）— 两种形态都接受。
        List<string> dirtyPaths = [];
        foreach (var keyName in (string[])["dirty", "paths"])
        {
            if (result[keyName] is not JsonArray arr) continue;
            foreach (var n in arr)
                if (n is JsonValue v && v.TryGetValue<string>(out var s)) dirtyPaths.Add(s);
            break;
        }
        if (dirtyPaths.Count == 0) return false;

        var root = req.WorkspaceRoots.Count > 0 ? req.WorkspaceRoots[0] : "";
        var key = DirtyCompareKey(absPath, root);
        foreach (var d in dirtyPaths)
        {
            if (DirtyCompareKey(d, root) == key) return true;
        }
        return false;
    }

    /// <summary>dirtyFileGuard.ts norm() 移植（workspace 相对键优先）。</summary>
    public static string DirtyCompareKey(string p, string? workspaceRoot)
    {
        string abs;
        try { abs = Path.GetFullPath(p); }
        catch { return (p ?? "").Replace('\\', '/').ToLowerInvariant(); }
        if (!string.IsNullOrEmpty(workspaceRoot))
        {
            try
            {
                var rootFull = Path.GetFullPath(workspaceRoot);
                var rel = Path.GetRelativePath(rootFull, abs);
                if (rel.Length > 0 && !rel.StartsWith("..") && !Path.IsPathRooted(rel))
                    return rel.Replace('\\', '/').ToLowerInvariant();
            }
            catch
            {
                // fall through to absolute key
            }
        }
        return abs.Replace('\\', '/').ToLowerInvariant();
    }
}
