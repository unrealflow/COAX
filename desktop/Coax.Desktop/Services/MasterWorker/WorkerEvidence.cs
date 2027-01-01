using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.MasterWorker;

/// <summary>变更证据里的单个文件条目（工作树状态或 HEAD 提交的 numstat）。</summary>
public sealed class WorkerEvidenceFile
{
    public string Status { get; set; } = "";
    public string Path { get; set; } = "";
    public int Added { get; set; }
    public int Deleted { get; set; }
    public bool Binary { get; set; }

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["status"] = Status,
            ["path"] = Path,
            ["added"] = Added,
            ["deleted"] = Deleted,
            ["binary"] = Binary,
        };
        return o;
    }

    public static WorkerEvidenceFile FromJson(JsonObject o) => new()
    {
        Status = Str(o, "status"),
        Path = Str(o, "path"),
        Added = Int(o, "added"),
        Deleted = Int(o, "deleted"),
        Binary = Bool(o, "binary"),
    };

    internal static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    internal static int Int(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;

    internal static bool Bool(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}

/// <summary>Worker 回合的可核实变更证据（非 git 或采集失败时 Available=false 并带 Error）。</summary>
public sealed class WorkerEvidence
{
    public bool Available { get; set; }
    public string Workspace { get; set; } = "";
    public string Directory { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Head { get; set; } = "";
    public string LastCommit { get; set; } = "";
    public bool Dirty { get; set; }
    public List<WorkerEvidenceFile> Files { get; set; } = [];
    public int Insertions { get; set; }
    public int Deletions { get; set; }
    public string DiffStat { get; set; } = "";
    public List<WorkerEvidenceFile> LastCommitFiles { get; set; } = [];
    public int LastCommitInsertions { get; set; }
    public int LastCommitDeletions { get; set; }
    public string LastCommitDiffStat { get; set; } = "";
    public string Error { get; set; } = "";

    public JsonObject ToJson()
    {
        var files = new JsonArray();
        foreach (var file in Files) files.Add(file.ToJson());
        var lastFiles = new JsonArray();
        foreach (var file in LastCommitFiles) lastFiles.Add(file.ToJson());
        var o = new JsonObject
        {
            ["available"] = Available,
            ["workspace"] = Workspace,
            ["directory"] = Directory,
            ["branch"] = Branch,
            ["head"] = Head,
            ["lastCommit"] = LastCommit,
            ["dirty"] = Dirty,
            ["files"] = files,
            ["insertions"] = Insertions,
            ["deletions"] = Deletions,
            ["diffStat"] = DiffStat,
            ["lastCommitFiles"] = lastFiles,
            ["lastCommitInsertions"] = LastCommitInsertions,
            ["lastCommitDeletions"] = LastCommitDeletions,
            ["lastCommitDiffStat"] = LastCommitDiffStat,
        };
        if (!string.IsNullOrWhiteSpace(Error)) o["error"] = Error;
        return o;
    }

    public static WorkerEvidence? FromJson(JsonObject? o)
    {
        if (o is null) return null;
        var evidence = new WorkerEvidence
        {
            Available = WorkerEvidenceFile.Bool(o, "available"),
            Workspace = WorkerEvidenceFile.Str(o, "workspace"),
            Directory = WorkerEvidenceFile.Str(o, "directory"),
            Branch = WorkerEvidenceFile.Str(o, "branch"),
            Head = WorkerEvidenceFile.Str(o, "head"),
            LastCommit = WorkerEvidenceFile.Str(o, "lastCommit"),
            Dirty = WorkerEvidenceFile.Bool(o, "dirty"),
            Insertions = WorkerEvidenceFile.Int(o, "insertions"),
            Deletions = WorkerEvidenceFile.Int(o, "deletions"),
            DiffStat = WorkerEvidenceFile.Str(o, "diffStat"),
            LastCommitInsertions = WorkerEvidenceFile.Int(o, "lastCommitInsertions"),
            LastCommitDeletions = WorkerEvidenceFile.Int(o, "lastCommitDeletions"),
            LastCommitDiffStat = WorkerEvidenceFile.Str(o, "lastCommitDiffStat"),
            Error = WorkerEvidenceFile.Str(o, "error"),
        };
        if (o["files"] is JsonArray files)
            foreach (var node in files)
                if (node is JsonObject file) evidence.Files.Add(WorkerEvidenceFile.FromJson(file));
        if (o["lastCommitFiles"] is JsonArray lastFiles)
            foreach (var node in lastFiles)
                if (node is JsonObject file) evidence.LastCommitFiles.Add(WorkerEvidenceFile.FromJson(file));
        return evidence;
    }
}

/// <summary>
/// 后台采集 Worker 所在目录的 git 变更证据：工作区 / 分支 / HEAD / 最近提交 / 工作树变更文件与
/// numstat / 最近提交的变更文件与 numstat。只读命令，总预算 <see cref="TotalBudgetMs"/>，
/// 非 git 目录或 git 不可用时快速降级为 <see cref="WorkerEvidence.Available"/> = false。
/// </summary>
public static class WorkerEvidenceCollector
{
    private const int TotalBudgetMs = 1500;
    private const int ReadTimeoutMs = 500;

    public static async Task<WorkerEvidence> CaptureAsync(string workspaceRoot, string workspaceName,
        string? workerDirectory, string? slotName = null, CancellationToken ct = default)
    {
        var root = MasterWorkerStore.NormalizeRoot(workspaceRoot);
        var directory = string.IsNullOrWhiteSpace(workerDirectory) ? root : workerDirectory.Trim();
        var evidence = new WorkerEvidence
        {
            Workspace = string.IsNullOrWhiteSpace(workspaceName)
                ? Path.GetFileName(root.TrimEnd('\\', '/'))
                : workspaceName,
            Directory = RelativeDirectory(root, directory),
        };
        if (string.IsNullOrWhiteSpace(directory))
        {
            evidence.Error = "worker directory unavailable";
            return evidence;
        }
        if (WorkspaceStore.IsRemote)
        {
            evidence.Error = "git evidence unavailable for remote workspace";
            return evidence;
        }
        try
        {
            if (!Directory.Exists(directory))
            {
                evidence.Error = "worker directory missing";
                return evidence;
            }
            // 只认 Worker 目录自身的仓库（.git 目录或 worktree 的 .git 文件）；
            // 普通子目录不冒充父仓库的工作树，避免报告错误分支 / 把父仓库改动算到 Worker 头上。
            var dotGit = Path.Combine(directory, ".git");
            if (!Directory.Exists(dotGit) && !File.Exists(dotGit))
            {
                evidence.Error = "not a git repository (no .git in worker directory)";
                return evidence;
            }

            var deadline = Environment.TickCount64 + TotalBudgetMs;
            var status = await RunGitAsync(directory, ["status", "--porcelain=v1", "--branch", "--untracked-files=all"],
                deadline, ct).ConfigureAwait(false);
            if (!status.Ok)
            {
                evidence.Error = TruncateError(status.Error);
                return evidence;
            }

            evidence.Available = true;
            evidence.Branch = ParseBranch(status.Output);
            var files = ParseStatusFiles(status.Output);

            var log = await RunGitAsync(directory, ["log", "-1", "--format=%h%x09%s"], deadline, ct).ConfigureAwait(false);
            if (log.Ok)
            {
                var line = log.Output.Trim().Split('\n')[0].Trim();
                var tab = line.IndexOf('\t');
                evidence.Head = tab >= 0 ? line[..tab].Trim() : line;
                evidence.LastCommit = tab >= 0
                    ? $"{line[..tab].Trim()} {line[(tab + 1)..].Trim()}".Trim()
                    : line;
            }

            var diff = await RunGitAsync(directory, ["diff", "HEAD", "--numstat"], deadline, ct).ConfigureAwait(false);
            if (!diff.Ok)
                diff = await RunGitAsync(directory, ["diff", "--numstat"], deadline, ct).ConfigureAwait(false);
            var stats = diff.Ok ? ParseNumstat(diff.Output) : new Dictionary<string, (int Added, int Deleted, bool Binary)>();
            foreach (var file in files)
            {
                if (!stats.TryGetValue(file.Path, out var stat)) continue;
                file.Added = stat.Added;
                file.Deleted = stat.Deleted;
                file.Binary = stat.Binary;
            }
            evidence.Files = files;
            evidence.Dirty = files.Count > 0;
            evidence.Insertions = files.Sum(f => f.Added);
            evidence.Deletions = files.Sum(f => f.Deleted);
            evidence.DiffStat = FormatDiffStat(files.Count, evidence.Insertions, evidence.Deletions);

            var show = await RunGitAsync(directory, ["show", "-1", "--numstat", "--format=", "HEAD"],
                deadline, ct).ConfigureAwait(false);
            if (show.Ok)
            {
                var lastFiles = new List<WorkerEvidenceFile>();
                foreach (var entry in ParseNumstatEntries(show.Output))
                {
                    lastFiles.Add(new WorkerEvidenceFile
                    {
                        Status = "",
                        Path = entry.Path,
                        Added = entry.Added,
                        Deleted = entry.Deleted,
                        Binary = entry.Binary,
                    });
                }
                evidence.LastCommitFiles = lastFiles;
                evidence.LastCommitInsertions = lastFiles.Sum(f => f.Added);
                evidence.LastCommitDeletions = lastFiles.Sum(f => f.Deleted);
                evidence.LastCommitDiffStat = FormatDiffStat(lastFiles.Count, evidence.LastCommitInsertions,
                    evidence.LastCommitDeletions);
            }
            return evidence;
        }
        catch (Exception ex)
        {
            evidence.Available = false;
            evidence.Error = "git evidence failed: " + ex.GetType().Name;
            return evidence;
        }
    }

    private static string RelativeDirectory(string root, string directory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(directory)) return "";
            return Path.GetRelativePath(root, directory).Replace('\\', '/');
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static string TruncateError(string error)
    {
        var line = (error ?? "").Trim().Split('\n')[0].Trim();
        if (line.Length == 0) line = "git unavailable";
        return line.Length > 240 ? line[..240] + "…" : line;
    }

    private static string ParseBranch(string statusOutput)
    {
        foreach (var raw in statusOutput.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("## ", StringComparison.Ordinal)) continue;
            var rest = line[3..].Trim();
            const string noCommits = "No commits yet on ";
            if (rest.StartsWith(noCommits, StringComparison.Ordinal)) return rest[noCommits.Length..].Trim();
            const string initialCommit = "Initial commit on ";
            if (rest.StartsWith(initialCommit, StringComparison.Ordinal)) return rest[initialCommit.Length..].Trim();
            if (rest.StartsWith("HEAD (no branch)", StringComparison.Ordinal)) return "(detached)";
            var dots = rest.IndexOf("...", StringComparison.Ordinal);
            if (dots >= 0) rest = rest[..dots];
            var space = rest.IndexOf(' ');
            if (space >= 0) rest = rest[..space];
            return rest.Trim();
        }
        return "";
    }

    private static List<WorkerEvidenceFile> ParseStatusFiles(string statusOutput)
    {
        var files = new List<WorkerEvidenceFile>();
        foreach (var raw in statusOutput.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("## ", StringComparison.Ordinal)) continue;
            if (line.Length < 4) continue;
            var status = line[..2].Trim();
            var path = line[3..].Trim();
            if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
            if (path.Length == 0) continue;
            files.Add(new WorkerEvidenceFile { Status = status, Path = path });
        }
        return files;
    }

    private static Dictionary<string, (int Added, int Deleted, bool Binary)> ParseNumstat(string output)
    {
        var map = new Dictionary<string, (int Added, int Deleted, bool Binary)>(StringComparer.Ordinal);
        foreach (var entry in ParseNumstatEntries(output))
            map[entry.Path] = (entry.Added, entry.Deleted, entry.Binary);
        return map;
    }

    private static List<(string Path, int Added, int Deleted, bool Binary)> ParseNumstatEntries(string output)
    {
        var list = new List<(string Path, int Added, int Deleted, bool Binary)>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            var path = string.Join('\t', parts[2..]).Trim();
            if (path.Length == 0) continue;
            var binary = parts[0].Trim() == "-" || parts[1].Trim() == "-";
            var added = !binary && int.TryParse(parts[0], out var a) ? a : 0;
            var deleted = !binary && int.TryParse(parts[1], out var d) ? d : 0;
            list.Add((path, added, deleted, binary));
        }
        return list;
    }

    public static string FormatDiffStat(int files, int insertions, int deletions)
    {
        if (files <= 0) return "";
        var sb = new StringBuilder();
        sb.Append(files).Append(files == 1 ? " file changed" : " files changed");
        if (insertions > 0)
            sb.Append(", ").Append(insertions).Append(insertions == 1 ? " insertion(+)" : " insertions(+)");
        if (deletions > 0)
            sb.Append(", ").Append(deletions).Append(deletions == 1 ? " deletion(-)" : " deletions(-)");
        return sb.ToString();
    }

    private sealed record GitCommandResult(bool Ok, string Output, string Error);

    private static async Task<GitCommandResult> RunGitAsync(string workingDirectory, IReadOnlyList<string> args,
        long deadlineTicks, CancellationToken ct)
    {
        var remaining = deadlineTicks - Environment.TickCount64;
        if (remaining <= 0) return new GitCommandResult(false, "", "git command timed out");
        if (ct.IsCancellationRequested) return new GitCommandResult(false, "", "git capture cancelled");

        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(workingDirectory);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return new GitCommandResult(false, "", "git did not start");
        }
        catch (Exception ex)
        {
            return new GitCommandResult(false, "", "failed to start git: " + ex.Message);
        }

        var outTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter((int)Math.Clamp(remaining, 1, int.MaxValue));
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
            try { process.WaitForExit(300); } catch (Exception) { /* 已退出 */ }
            _ = ReadOrEmptyAsync(outTask);
            _ = ReadOrEmptyAsync(errTask);
            return new GitCommandResult(false, "", "git command timed out");
        }

        var stdout = await ReadOrEmptyAsync(outTask).ConfigureAwait(false);
        var stderr = await ReadOrEmptyAsync(errTask).ConfigureAwait(false);
        if (process.ExitCode == 0) return new GitCommandResult(true, stdout, "");
        var error = stderr.Trim();
        return new GitCommandResult(false, stdout,
            error.Length > 0 ? error : $"git exited with code {process.ExitCode}");
    }

    private static async Task<string> ReadOrEmptyAsync(Task<string> read)
    {
        try
        {
            return await read.WaitAsync(TimeSpan.FromMilliseconds(ReadTimeoutMs)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            ObserveOrDiscard(read);
            return "";
        }
    }

    private static void ObserveOrDiscard(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
