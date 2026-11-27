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

    /// <summary>git status --porcelain 探测工作区未提交修改（相对路径，'/' 化 + 小写）。</summary>
    private static async Task<JsonObject?> GitDirtyPathsAsync(string workspacePath)
    {
        var dirty = new JsonArray();
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Directory.Exists(workspacePath) ? workspacePath : Directory.GetCurrentDirectory(),
            };
            psi.ArgumentList.Add("status");
            psi.ArgumentList.Add("--porcelain");
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) return new JsonObject { ["dirty"] = dirty };
            var stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0) return new JsonObject { ["dirty"] = dirty };
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (trimmed.Length <= 3) continue; // 跳过 XY 状态列
                var rel = trimmed[3..].Trim().Replace('\\', '/');
                if (rel.Length > 0) dirty.AddValue(rel);
            }
        }
        catch
        {
            // git 不可用 → 视为无脏文件
        }
        return new JsonObject { ["dirty"] = dirty };
    }

    // ───────────────────────────── ensureWorker（复用策略五条）─────────────────────────────

    internal sealed record EnsureOpts
    {
        public required string WorkspaceId { get; init; }
        public string? AgentName { get; init; }
        public string? Duty { get; init; }
        public string? Label { get; init; }
        public string? Cwd { get; init; }
        public string? ModelId { get; init; }
        public bool ForceNew { get; init; }
        /// <summary>primary/worker MCP: reuse only (never spawn). panel: may create.</summary>
        public string CallerRole { get; init; } = "primary";
        public string? ExcludeWorkerId { get; init; }
    }

    internal sealed record EnsureResult
    {
        public required WorkerSlot Slot { get; init; }
        public required WorkerSession Session { get; init; }
        public bool Reused { get; init; }
        public bool Recycled { get; init; }
    }
}
