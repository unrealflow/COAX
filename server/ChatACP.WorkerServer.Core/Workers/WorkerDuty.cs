using System.Text;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// Worker duty presets — workerDuty.ts 逐字移植（纯函数）。
// 4 固定职责：designer（默认/只读）、developer（可写/全局最多 1）、reviewer（只读）、
// designer+reviewer（合并/只读/notify 固定 Primary/Next 链拒绝）。
// 写门闩在宿主侧（写管线）执行。
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>写门闩结果（workerDuty.ts WriteGateResult 同构）。</summary>
public sealed record WorkerWriteGate(bool Ok, string? Code = null, string? Message = null)
{
    public static readonly WorkerWriteGate OkResult = new(true);
}

/// <summary>职责预设（workerDuty.ts WorkerDutyPreset 同构）。</summary>
public sealed record WorkerDutyPreset(string Id, string Label, string LabelZh, bool CanWrite, string Summary);

public static class WorkerDuty
{
    public const string DefaultDuty = WorkerDutyId.Designer;

    private static readonly Dictionary<string, WorkerDutyPreset> Presets = new(StringComparer.Ordinal)
    {
        [WorkerDutyId.Designer] = new(
            WorkerDutyId.Designer, "Designer", "设计师", false,
            "Read-only: design and planning; file writes are blocked"),
        [WorkerDutyId.Developer] = new(
            WorkerDutyId.Developer, "Developer", "开发者", true,
            "Writable: workspace only (at most 1 globally; paths outside the workspace are rejected)"),
        [WorkerDutyId.Reviewer] = new(
            WorkerDutyId.Reviewer, "Reviewer", "审查者", false,
            "Read-only: review and feedback; file writes are blocked"),
        [WorkerDutyId.DesignerReviewer] = new(
            WorkerDutyId.DesignerReviewer, "Designer+Reviewer", "设计+审查", false,
            "Read-only: combined design and review; file writes are blocked; notifications always go to the primary session"),
    };

    public static bool IsDutyId(string? v) =>
        v is WorkerDutyId.Designer or WorkerDutyId.Developer or WorkerDutyId.Reviewer or WorkerDutyId.DesignerReviewer;

    /// <summary>Resolve duty; unknown/empty → default designer.</summary>
    public static string ResolveDuty(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return IsDutyId(s) ? s : DefaultDuty;
    }

    public static WorkerDutyPreset GetPreset(string duty) => Presets[duty];

    public static bool CanWrite(string duty) => GetPreset(duty).CanWrite;

    /// <summary>
    /// Duty system prompt injected on every send to a worker.
    /// Rendered in the panel message list (prepended to user text).
    /// 逐字对齐 workerDuty.ts buildDutyInjectPrompt（shell hint 由 server 端解析）。
    /// </summary>
    public static string BuildDutyInjectPrompt(string duty, string? shellHint = null)
    {
        var p = GetPreset(duty);
        var writeRule = p.CanWrite
            ? "Write: workspace only via ACP fs/write_text_file (outside → WRITE_OUTSIDE_WORKSPACE). Prefer abs paths."
            : "Write: forbidden (host blocks). Read/analyze only.";

        var focus = duty switch
        {
            WorkerDutyId.Designer => "Do: design/plans/trade-offs; no code impl.",
            WorkerDutyId.Developer => "Do: minimal correct code changes; summarize edits.",
            WorkerDutyId.DesignerReviewer =>
                "Do: first produce the design/plan, then review your own output (correctness/risks/tests); read-only, writing is blocked.",
            _ => "Do: review correctness/risks/tests; no writes (blocked).",
        };

        return string.Join("\n",
            $"[ChatACP Worker · {p.Label}/{p.LabelZh}] {p.Id}: {p.Summary}",
            writeRule,
            focus,
            "Stay on duty; if another duty is needed, say so and stop.",
            // Soft preference only — env may claim bash while host often runs pwsh/cmd.
            $"{shellHint ?? DefaultShellHint()} · prefer this for host terminal/* first, then adapt if wrong (env Shell banner is not authority).",
            "Paths: / ≡ \\; prefer read/fs for existence, not shell probes.");
    }

    /// <summary>Combine duty inject block + user text for agent prompt and visible UI.</summary>
    public static string ComposeWorkerSendText(string duty, string userText, string? shellHint = null)
    {
        var body = (userText ?? "").Trim();
        var inject = BuildDutyInjectPrompt(duty, shellHint);
        return body.Length == 0 ? inject : $"{inject}\n\n---\n\n{body}";
    }

    /// <summary>Strip the duty inject prefix composed by ComposeWorkerSendText, if any.</summary>
    public static string StripDutyInjectPrefix(string composed)
    {
        var sep = composed.IndexOf("\n\n---\n\n", StringComparison.Ordinal);
        return sep >= 0 ? composed[(sep + 7)..].Trim() : composed;
    }

    /// <summary>
    /// Fixed linear Next-chain hop: designer → developer → reviewer → primary.
    /// 'primary' = chain tail. designer+reviewer never participates.
    /// </summary>
    public static string NextWorkerDutyHop(string duty) => duty switch
    {
        WorkerDutyId.Designer => WorkerDutyId.Developer,
        WorkerDutyId.Developer => WorkerDutyId.Reviewer,
        WorkerDutyId.Reviewer => "primary",
        _ => "primary",
    };

    /// <summary>Host-side write gate: only developer may write.</summary>
    public static WorkerWriteGate AssertWorkerWriteAllowed(string duty)
    {
        if (GetPreset(duty).CanWrite) return WorkerWriteGate.OkResult;
        return new WorkerWriteGate(false, ErrorCodes.WriteForbidden,
            $"Worker duty \"{duty}\" cannot write files (only developer may write).");
    }

    /// <summary>
    /// Developer may write only under an open workspace folder.
    /// Outside paths are explicitly rejected so the agent never sees a false
    /// "write succeeded" when the host cannot/should not touch them.
    /// </summary>
    public static WorkerWriteGate AssertWorkerWriteInWorkspace(string absPath, IReadOnlyList<string> workspaceRoots)
    {
        var resolved = (absPath ?? "").Trim();
        if (resolved.Length == 0)
        {
            return new WorkerWriteGate(false, ErrorCodes.WriteOutsideWorkspace,
                "Write path is empty. Provide an absolute path under the workspace.");
        }
        if (IsInsideWorkspace(resolved, workspaceRoots)) return WorkerWriteGate.OkResult;
        return new WorkerWriteGate(false, ErrorCodes.WriteOutsideWorkspace,
            "Worker developer may only write inside the VS Code workspace. " +
            $"Path is outside workspace: {resolved}. " +
            "Open that folder as a workspace folder, or copy the files into the current workspace before editing.");
    }

    /// <summary>permissions.ts isInsideWorkspace 移植（大小写不敏感，含根相等）。</summary>
    public static bool IsInsideWorkspace(string absPath, IReadOnlyList<string> workspaceRoots)
    {
        string norm;
        try { norm = Path.GetFullPath(absPath).ToLowerInvariant(); }
        catch { return false; }
        foreach (var root in workspaceRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string r;
            try { r = Path.GetFullPath(root).ToLowerInvariant(); }
            catch { continue; }
            if (!r.EndsWith(Path.DirectorySeparatorChar) && !r.EndsWith(Path.AltDirectorySeparatorChar))
                r += Path.DirectorySeparatorChar;
            if (norm == r.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ||
                norm.StartsWith(r)) return true;
        }
        return false;
    }

    /// <summary>Snapshot for UI / MCP consumers.</summary>
    public static List<WorkerDutyInfo> ListDutyPresets()
    {
        var list = new List<WorkerDutyInfo>();
        foreach (var id in WorkerDutyId.All)
        {
            var p = Presets[id];
            list.Add(new WorkerDutyInfo
            {
                Id = p.Id,
                Label = p.Label,
                LabelZh = p.LabelZh,
                CanWrite = p.CanWrite,
                Summary = p.Summary,
                IsDefault = id == DefaultDuty,
            });
        }
        return list;
    }

    /// <summary>
    /// Default shell hint (terminal.ts formatDefaultShellHint 同形).
    /// Server 版不做交互式探测：PATH 上找 pwsh → powershell，找不到报 unknown。
    /// </summary>
    public static string DefaultShellHint()
    {
        var (kind, path) = ResolveDefaultShell();
        return path is null
            ? "Terminal (prefer first): unknown"
            : $"Terminal (prefer first): {kind} · {path}";
    }

    private static (string Kind, string? Path) ResolveDefaultShell()
    {
        var exe = FindOnPath("pwsh.exe") ?? FindOnPath("pwsh");
        if (exe is not null) return ("pwsh", exe);
        exe = FindOnPath("powershell.exe") ?? FindOnPath("powershell");
        if (exe is not null) return ("powershell", exe);
        var windir = Environment.GetEnvironmentVariable("WINDIR");
        if (!string.IsNullOrEmpty(windir))
        {
            var sysPs = System.IO.Path.Combine(windir, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(sysPs)) return ("powershell", sysPs);
        }
        return ("unknown", null);
    }

    private static string? FindOnPath(string fileName)
    {
        try
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv)) return null;
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate;
                try { candidate = System.IO.Path.Combine(dir.Trim(), fileName); }
                catch { continue; }
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
            // never throw from a hint builder
        }
        return null;
    }
}
