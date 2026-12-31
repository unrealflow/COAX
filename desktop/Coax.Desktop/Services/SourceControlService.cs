using System.Diagnostics;
using System.Text;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Desktop.Services;

/// <summary>一条 git 工作区变更：相对路径（/ 分隔）+ porcelain 双字符状态码。</summary>
public sealed record GitChange(string RelativePath, string Code);

/// <summary>一条变更的 ± 行数（<c>git diff --numstat</c>；二进制文件为 0/0）。</summary>
public sealed record GitStat(int Added, int Removed);

/// <summary>一次 git 调用的结果（退出码 + 两路输出）。</summary>
public sealed record GitResult(int ExitCode, string Stdout, string Stderr)
{
    public bool Ok => ExitCode == 0;

    /// <summary>stdout + stderr 的合并文本（去掉末尾空行）。</summary>
    public string Text
    {
        get
        {
            var text = Stdout.TrimEnd();
            var err = Stderr.TrimEnd();
            if (err.Length == 0) return text;
            return text.Length == 0 ? err : text + "\n" + err;
        }
    }
}

/// <summary>一次扫描的完整快照：分支 + 状态 + ± 统计（status / rev-parse / numstat 三次 git 进程）。</summary>
public sealed record RepoSnapshot(
    bool IsRepo,
    string Branch,
    IReadOnlyList<GitChange> Changes,
    IReadOnlyDictionary<string, GitStat> StagedStats,
    IReadOnlyDictionary<string, GitStat> WorktreeStats,
    string? Error,
    bool Truncated = false);

/// <summary>
/// 右栏状态栏 Git 按钮的快照：仓库名 / 分支 / 上游 ahead-behind / 暂存区与工作树脏标记。
/// 由一次 <c>git status --porcelain=v2 --branch -z</c> 加一次 <c>rev-parse --show-toplevel</c> 读出。
/// </summary>
public sealed record GitStatusBarSnapshot(
    bool IsRepo,
    string RepoName,
    string Branch,
    int Ahead,
    int Behind,
    bool HasUpstream,
    bool HasStaged,
    bool HasUnstaged,
    int PendingChanges)
{
    public static GitStatusBarSnapshot Empty { get; } = new(false, "", "", 0, 0, false, false, false, 0);
}

/// <summary>按需加载的一条 diff；<see cref="Note"/> 非空表示只给说明（二进制 / 超大 / 读盘失败）。</summary>
public sealed record ScmDiff(ChangeEntry.DiffPayload? Payload, string? Note);

/// <summary>
/// 历史提交相对父提交的一条文件变更（Graph 点提交时的左侧文件列表）。
/// <para>
/// <see cref="Status"/> 是 <c>git diff-tree --name-status</c> 的首字母（A / M / D / R / C / T）；
/// 重命名与复制同时给旧路径 <see cref="OldPath"/>（其余为空串）。± 行数来自同一提交的 numstat，
/// 二进制文件为 -1（不显示计数）。
/// </para>
/// </summary>
public sealed record CommitFileChange(string Path, string OldPath, char Status, int Added, int Removed)
{
    /// <summary>该文件在提交里的旧路径（重命名 / 复制前）；没有时等于 <see cref="Path"/>。</summary>
    public string BeforePath => OldPath.Length > 0 ? OldPath : Path;

    public bool IsBinary => Added < 0 || Removed < 0;
}

/// <summary>
/// 源代码管理面板的数据源：把 git 工作树相对 HEAD 的差异读成 <see cref="ChangeEntry"/>，
/// 复用 Diff 面板同一条渲染链（TextDiff + HunkRow）。
///
/// 取数口径（对齐 VS Code 的「更改」组）：<c>git status --porcelain -z --no-renames</c>
/// 列出 HEAD → 工作树的合并视图；± 计数走一次 <c>git diff HEAD --numstat -z</c>；
/// 文件内容（<c>before</c> = <c>git show HEAD:path</c>，<c>after</c> = 磁盘内容）在点开时才读。
/// 扫描期不生成任何 diff —— 120 条变更逐个做 LCS 会打满 CPU/GC，是面板卡死的主因。
/// </summary>
public static class SourceControlService
{
    /// <summary>单次列出的上限：更大的仓库只列前 N 条（列表不虚拟化，行再多也会拖慢渲染）。</summary>
    public const int MaxEntries = 500;

    /// <summary>文本 diff 的字节上限；超过按「未生成 diff」列出。</summary>
    private const long MaxTextBytes = 2 * 1024 * 1024;

    public static bool IsRepo(string root) =>
        RemoteFs.Exists(Path.Combine(root, ".git"));

    /// <summary>仓库扫描时跳过的目录名（构建产物 / 依赖缓存 / 隐藏目录），避免在大工作区里白走。</summary>
    private static readonly string[] RepoScanSkipDirs =
    [
        "node_modules", ".vs", ".idea", ".vscode", "bin", "obj", "Intermediate", "IntermediateData",
        "Saved", "DerivedDataCache", "artifacts", ".wci", "Library", "Temp", "Build", ".cache",
    ];

    /// <summary>
    /// 列出工作区下的 Git 仓库（工作区根 + 嵌套仓库），供源代码管理的「存储库」区块使用。
    /// 广度优先 + 深度 / 目录数 / 时间预算三重上限：引擎级工作区目录数极大，不能让一次扫描拖住面板。
    /// 命中仓库后仍继续下探（工作区根是仓库时，里面还可能有子仓库，与 VS Code 的 Repositories 一致）。
    /// </summary>
    public static IReadOnlyList<string> DiscoverRepositories(string root, int maxDepth = 4,
        int maxDirectories = 4000, int timeBudgetMs = 800, int maxRepos = 24)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(root)) return found;
        if (RemoteFs.IsRemote)
        {
            if (IsRepo(root)) found.Add(root);
            return found;
        }
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        var clock = Environment.TickCount64;
        while (queue.Count > 0 && found.Count < maxRepos && visited < maxDirectories)
        {
            if (Environment.TickCount64 - clock > timeBudgetMs) break;
            var (dir, depth) = queue.Dequeue();
            visited++;
            if (IsRepo(dir)) found.Add(dir);
            if (depth >= maxDepth) continue;
            string[] children;
            try { children = Directory.GetDirectories(dir); }
            catch (Exception) { continue; }
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (name.Length == 0 || name[0] == '.') continue;
                if (RepoScanSkipDirs.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                queue.Enqueue((child, depth + 1));
            }
        }
        return found;
    }

    /// <summary>当前分支名；detached HEAD 时返回 "HEAD"。</summary>
    public static string Branch(string root)
    {
        var branch = Run(root, ["rev-parse", "--abbrev-ref", "HEAD"], 4000)?.Trim();
        return string.IsNullOrWhiteSpace(branch) || branch == "HEAD" ? "detached HEAD" : branch;
    }

    /// <summary>
    /// 状态栏用的轻量 Git 状态：仓库根名 + 分支 + 上游 ahead/behind + 暂存/未暂存脏标记。
    /// 合并成两次 git 进程（toplevel + porcelain v2 --branch），不读文件内容、不算 diff。
    /// </summary>
    public static GitStatusBarSnapshot ReadStatusBar(string root, int timeoutMs = 6000)
    {
        if (string.IsNullOrWhiteSpace(root)) return GitStatusBarSnapshot.Empty;
        var toplevel = Run(root, ["rev-parse", "--show-toplevel"], 4000);
        if (string.IsNullOrWhiteSpace(toplevel)) return GitStatusBarSnapshot.Empty;

        var repoRoot = toplevel.Trim().TrimEnd('/', '\\');
        var repoName = "";
        try { repoName = Path.GetFileName(repoRoot); }
        catch (ArgumentException) { /* 非法路径字符：回退下面 */ }
        if (repoName.Length == 0)
        {
            try { repoName = Path.GetFileName(root.TrimEnd('/', '\\')); }
            catch (ArgumentException) { repoName = root; }
        }

        var status = RunResult(root,
            ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--no-renames"],
            timeoutMs);
        if (!status.Ok)
            return new GitStatusBarSnapshot(true, repoName, "", 0, 0, false, false, false, 0);

        var branch = "";
        var ahead = 0;
        var behind = 0;
        var hasUpstream = false;
        var hasStaged = false;
        var hasUnstaged = false;
        var pendingChanges = 0;
        foreach (var record in status.Stdout.Split('\0'))
        {
            if (record.Length == 0) continue;
            if (record.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                var head = record["# branch.head ".Length..].Trim();
                branch = head == "(detached)" ? "detached HEAD" : head;
            }
            else if (record.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                hasUpstream = true;
            }
            else if (record.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                foreach (var part in record["# branch.ab ".Length..]
                             .Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.Length > 1 && part[0] == '+' && int.TryParse(part[1..], out var aheadCount))
                        ahead = aheadCount;
                    else if (part.Length > 1 && part[0] == '-' && int.TryParse(part[1..], out var behindCount))
                        behind = behindCount;
                }
            }
            else if (record.StartsWith("? ", StringComparison.Ordinal))
            {
                hasUnstaged = true;
                pendingChanges++;
            }
            else if (record.StartsWith("u ", StringComparison.Ordinal) && record.Length >= 4)
            {
                hasUnstaged = true;
                pendingChanges++;
                if (record[2] != '.' && record[2] != ' ') hasStaged = true;
            }
            else if ((record.StartsWith("1 ", StringComparison.Ordinal)
                      || record.StartsWith("2 ", StringComparison.Ordinal)) && record.Length >= 4)
            {
                // porcelain v2 记录：`1 XY ...` / `2 XY ...`；X = 索引状态、Y = 工作树状态，`.` 表示无变更。
                var x = record[2];
                var y = record[3];
                if (x != '.' && x != ' ') hasStaged = true;
                if (y != '.' && y != ' ') hasUnstaged = true;
                pendingChanges++;
            }
        }
        if (branch.Length == 0) branch = "detached HEAD";
        return new GitStatusBarSnapshot(true, repoName, branch, ahead, behind, hasUpstream, hasStaged, hasUnstaged,
            pendingChanges);
    }

    /// <summary>扫描入口：status（一条记录）+ numstat（一次调用）→ 立即可渲染的列表。</summary>
    public static RepoSnapshot ReadSnapshot(string root, int max = MaxEntries)
    {
        if (!IsRepo(root))
            return new RepoSnapshot(false, "", [], new Dictionary<string, GitStat>(),
                new Dictionary<string, GitStat>(), "Current workspace is not a Git repository");

        var status = RunResult(root, ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=all"], 8000);
        if (!status.Ok)
            return new RepoSnapshot(true, Branch(root), [], new Dictionary<string, GitStat>(),
                new Dictionary<string, GitStat>(), "Failed to read Git status");

        var (changes, truncated) = ParseStatus(status.Stdout, max);
        var stagedStats = ReadNumStat(root, cached: true);
        var worktreeStats = ReadNumStat(root, cached: false);
        return new RepoSnapshot(true, Branch(root), changes, stagedStats, worktreeStats, null, truncated);
    }

    /// <summary>全量状态（文件树徽标用，不设条数上限）。</summary>
    public static IReadOnlyList<GitChange> ReadAllStatus(string root, int timeoutMs = 5000, int max = int.MaxValue)
    {
        var result = RunResult(root, ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=all"], timeoutMs);
        return result.Ok ? ParseStatus(result.Stdout, max).List : [];
    }

    /// <summary>
    /// 解析 <c>--porcelain -z</c> 输出：最多收 <paramref name="max"/> 条，超出时标记
    /// <c>Truncated</c>（继续扫到第一条被丢弃的有效记录为止，列表与提示一致）。
    /// </summary>
    private static (IReadOnlyList<GitChange> List, bool Truncated) ParseStatus(string output, int max)
    {
        var list = new List<GitChange>();
        if (max <= 0) return (list, false);
        var truncated = false;
        var i = 0;
        while (i < output.Length)
        {
            var end = output.IndexOf('\0', i);
            if (end < 0) end = output.Length;
            var record = output[i..end];
            i = end + 1;
            // 一条记录 = XY + 空格 + path（--no-renames 保证没有第二条路径字段）。
            if (record.Length < 4 || record[2] != ' ') continue;
            var x = record[0];
            var y = record[1];
            var path = record[3..].Trim();
            if (path.Length == 0) continue;
            if (x == '!' && y == '!') continue; // 忽略项默认不出现在更改列表
            if (list.Count >= max)
            {
                truncated = true;
                break;
            }
            list.Add(new GitChange(path, new string([x, y])));
        }
        return (list, truncated);
    }

    /// <summary>HEAD → 工作树的逐文件行数（一次 git 进程；未跟踪文件不在里面）。</summary>
    private static IReadOnlyDictionary<string, GitStat> ReadNumStat(string root, bool cached)
    {
        var map = new Dictionary<string, GitStat>(StringComparer.OrdinalIgnoreCase);
        var result = cached
            ? RunResult(root, ["diff", "--cached", "--numstat", "--no-renames", "-z"], 8000)
            : RunResult(root, ["diff", "--numstat", "--no-renames", "-z"], 8000);
        if (!result.Ok) return map;
        var output = result.Stdout;
        var i = 0;
        while (i < output.Length)
        {
            var end = output.IndexOf('\0', i);
            if (end < 0) end = output.Length;
            var record = output[i..end];
            i = end + 1;
            var tab1 = record.IndexOf('\t');
            if (tab1 <= 0) continue;
            var tab2 = record.IndexOf('\t', tab1 + 1);
            if (tab2 < 0) continue;
            var addedText = record[..tab1];
            var removedText = record[(tab1 + 1)..tab2];
            var path = record[(tab2 + 1)..];
            if (path.Length == 0) continue;
            var added = int.TryParse(addedText, out var a) ? a : 0;
            var removed = int.TryParse(removedText, out var r) ? r : 0;
            map[path] = new GitStat(added, removed);
        }
        return map;
    }

    /// <summary>相对路径 → 绝对路径（git 的 / 分隔统一成平台分隔符）。</summary>
    public static string FullPath(string root, string relative) =>
        Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>
    /// 点开某条变更时生成 diff（在后台线程调用）：读 HEAD 版本与磁盘内容，再交给 TextDiff。
    /// <paramref name="staged"/> 为真时右侧取索引快照（<c>git show :path</c>），即
    /// <c>file diff --staged</c> 的 index-vs-HEAD 语义。
    /// </summary>
    public static ScmDiff LoadDiff(string root, GitChange change, bool staged = false)
    {
        try
        {
            var full = FullPath(root, change.RelativePath);
            var untracked = change.Code == "??";
            // Staged group: HEAD -> index; Changes group: index -> working tree.
            string? before = untracked
                ? null
                : staged
                    ? Run(root, ["show", "HEAD:" + change.RelativePath], 8000)
                    : Run(root, ["show", ":" + change.RelativePath], 8000);

            string after;
            if (staged)
            {
                // 索引里没有该路径（新删除的暂存）时按空内容处理。
                after = Run(root, ["show", ":" + change.RelativePath], 8000) ?? "";
                if (after.Contains('\0'))
                    return new ScmDiff(null, "Binary file: no text diff generated");
            }
            else if (!RemoteFs.FileExists(full))
            {
                after = "";
            }
            else
            {
                var stat = RemoteFs.Stat(full);
                if (stat.Length > MaxTextBytes)
                    return new ScmDiff(null, "File exceeds 2 MB: no text diff generated");
                var bytes = RemoteFs.ReadAllBytesOrNull(full) ?? [];
                if (Array.IndexOf(bytes, (byte)0) >= 0)
                    return new ScmDiff(null, "Binary file: no text diff generated");
                after = Encoding.UTF8.GetString(bytes);
            }

            if (before is not null && before.Contains('\0'))
                return new ScmDiff(null, "Binary file: no text diff generated");

            return new ScmDiff(ChangeEntry.Compute(before, after), null);
        }
        catch (Exception ex)
        {
            return new ScmDiff(null, "Failed to read file: " + ex.Message);
        }
    }

    /// <summary>
    /// 一次列出提交相对父提交的文件级变更（Graph 点提交 → Diff 弹窗的左侧列表）。
    /// 两条 git 进程：<c>diff-tree --name-status -M</c> 给状态与路径，<c>diff-tree --numstat -M</c> 给 ± 行数。
    /// merge / 空提交没有对父提交的 diff，返回空列表（调用方给空态提示）。
    /// </summary>
    public static IReadOnlyList<CommitFileChange> ReadCommitFiles(string root, string hash)
    {
        if (!IsRepo(root)) return [];
        var names = RunResult(root,
            ["diff-tree", "--no-commit-id", "--name-status", "-r", "-z", "-M", hash], 15000);
        if (!names.Ok) return [];
        var entries = ParseNameStatusZ(names.Stdout);
        if (entries.Count == 0) return [];

        var stats = new Dictionary<string, (int Added, int Removed)>(StringComparer.OrdinalIgnoreCase);
        var numstat = RunResult(root,
            ["diff-tree", "--no-commit-id", "--numstat", "-r", "-z", "-M", hash], 15000);
        if (numstat.Ok) stats = ParseNumStatZ(numstat.Stdout);

        var list = new List<CommitFileChange>(entries.Count);
        foreach (var (status, oldPath, path) in entries)
        {
            var stat = stats.TryGetValue(path, out var found) ? found : (Added: -1, Removed: -1);
            list.Add(new CommitFileChange(path, oldPath, status, stat.Added, stat.Removed));
        }
        return list;
    }

    /// <summary>
    /// 历史提交里单个文件的 diff（点左侧文件时在后台线程生成）：
    /// <c>show &lt;hash&gt;^:旧路径</c> ↔ <c>show &lt;hash&gt;:新路径</c>，与工作区当前 diff 是两份内容。
    /// </summary>
    public static ScmDiff LoadCommitDiff(string root, string hash, CommitFileChange change)
    {
        try
        {
            string? before = null;
            if (change.Status != 'A')
            {
                var oldBlob = ReadBlobAt(root, hash + "^:" + change.BeforePath);
                if (oldBlob.Note is { } oldNote) return new ScmDiff(null, oldNote);
                before = oldBlob.Text;
            }
            string after;
            if (change.Status == 'D')
            {
                after = "";
            }
            else
            {
                var newBlob = ReadBlobAt(root, hash + ":" + change.Path);
                if (newBlob.Note is { } newNote) return new ScmDiff(null, newNote);
                after = newBlob.Text ?? "";
            }
            return new ScmDiff(ChangeEntry.Compute(before, after), null);
        }
        catch (Exception ex)
        {
            return new ScmDiff(null, "Failed to read the commit: " + ex.Message);
        }
    }

    /// <summary>读一个 <c>rev:path</c> 的文本内容；二进制 / 超大 / 读不到时给说明而不是正文。</summary>
    private static (string? Text, string? Note) ReadBlobAt(string root, string spec)
    {
        var size = RunResult(root, ["cat-file", "-s", spec], 8000);
        // 根提交的 `<hash>^` / 已重命名的旧路径读不到：按空基线处理（diff 显示为全新增）。
        if (!size.Ok) return (null, null);
        if (!long.TryParse(size.Stdout.Trim(), out var bytes)) return (null, null);
        if (bytes > MaxTextBytes) return (null, "File exceeds 2 MB: no text diff generated");
        if (bytes == 0) return ("", null);
        var text = Run(root, ["show", spec], 15000);
        if (text is null) return (null, "Unable to read the file at this commit");
        if (text.Contains('\0')) return (null, "Binary file: no text diff generated");
        return (text, null);
    }

    /// <summary>解析 <c>--name-status -z</c>：<c>M\0path\0</c>，重命名 / 复制是 <c>R100\0old\0new\0</c>。</summary>
    private static List<(char Status, string OldPath, string Path)> ParseNameStatusZ(string output)
    {
        var entries = new List<(char, string, string)>();
        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var record = tokens[i];
            if (record.Length == 0) continue;
            var status = record[0];
            if (status is 'R' or 'C')
            {
                if (i + 2 >= tokens.Length) break;
                entries.Add((status, tokens[i + 1], tokens[i + 2]));
                i += 2;
            }
            else if (status is 'A' or 'M' or 'D' or 'T')
            {
                if (i + 1 >= tokens.Length) break;
                entries.Add((status, "", tokens[i + 1]));
                i += 1;
            }
            else
            {
                // 未知记录无法确定占几个 token：停下，不猜后续字段。
                break;
            }
        }
        return entries;
    }

    /// <summary>
    /// 解析 <c>--numstat -z</c>：普通记录是 <c>added\tremoved\tpath\0</c>；
    /// 重命名 / 复制是 <c>added\tremoved\t\0old\0new\0</c>（路径字段为空，后两个 token 才是旧 / 新路径），
    /// 键按新路径。二进制文件的 added / removed 是 <c>-</c>，统一记 -1。
    /// </summary>
    private static Dictionary<string, (int Added, int Removed)> ParseNumStatZ(string output)
    {
        var map = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var record = tokens[i];
            var tab1 = record.IndexOf('\t');
            if (tab1 <= 0) continue;
            var tab2 = record.IndexOf('\t', tab1 + 1);
            if (tab2 < 0) continue;
            var addedText = record[..tab1];
            var removedText = record[(tab1 + 1)..tab2];
            var path = record[(tab2 + 1)..];
            if (path.Length == 0)
            {
                if (i + 2 >= tokens.Length) break;
                i += 2;
                path = tokens[i];
            }
            if (path.Length == 0) continue;
            map[path] = (int.TryParse(addedText, out var added) ? added : -1,
                int.TryParse(removedText, out var removed) ? removed : -1);
        }
        return map;
    }

    /// <summary>
    /// 起一个 git 进程并收集两路输出。非交互（GIT_TERMINAL_PROMPT=0 / GCM_INTERACTIVE=never）：
    /// 网络操作要求凭据时立即失败，不会挂在密码提示上把面板拖死。
    /// </summary>
    public static GitResult RunResult(string root, string[] args, int timeoutMs)
    {
        if (Coax.Acp.Remote.SshRemote.Current is { IsConnected: true } remote)
        {
            var env = new Dictionary<string, string>
            {
                ["GIT_TERMINAL_PROMPT"] = "0",
                ["GCM_INTERACTIVE"] = "never",
                ["GIT_OPTIONAL_LOCKS"] = "0",
            };
            try
            {
                var result = remote.RunProcess("git", args, root, env, timeoutMs);
                return new GitResult(result.ExitCode, Encoding.UTF8.GetString(result.Stdout),
                    Encoding.UTF8.GetString(result.Stderr));
            }
            catch (Exception ex)
            {
                return new GitResult(-1, "", "Unable to start git: " + ex.Message);
            }
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            psi.Environment["GCM_INTERACTIVE"] = "never";
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";

            using var proc = Process.Start(psi);
            if (proc is null) return new GitResult(-1, "", "Unable to start git");
            // 异步读取原始输出（保留 CRLF / LF，不做逐行拼接规范化）：过程退出后以有界轮询收齐两路读取任务。
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
                try { proc.WaitForExit(2000); } catch (Exception) { /* 进程未退 */ }
                return new GitResult(-1, FinishRead(stdoutTask), "git timed out (" + timeoutMs + " ms)");
            }
            proc.WaitForExit(); // 等进程退出（读取任务随流关闭完成）
            return new GitResult(proc.ExitCode, FinishRead(stdoutTask), FinishRead(stderrTask));
        }
        catch (Exception ex)
        {
            return new GitResult(-1, "", "Unable to start git: " + ex.Message); // git 不在 PATH / 目录被锁
        }
    }

    /// <summary>
    /// 收齐已启动的异步读取任务：进程退出后流已关闭，以有界轮询等待完成（不调用 Task 同步等待 API），
    /// 保留原始换行；超时 / 失败返回空串。
    /// </summary>
    private static string FinishRead(Task<string> read, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!read.IsCompleted && Environment.TickCount64 < deadline) Thread.Sleep(1);
        return read.Status == TaskStatus.RanToCompletion ? read.Result : "";
    }

    /// <summary>只需要 stdout 的读操作；超时 / 非零退出 / 启动失败都返回 null。</summary>
    private static string? Run(string root, string[] args, int timeoutMs)
    {
        var result = RunResult(root, args, timeoutMs);
        return result.Ok ? result.Stdout : null;
    }

    public static string[] LocalBranches(string root) =>
        Lines(RunResult(root, ["for-each-ref", "--format=%(refname:short)", "refs/heads"], 5000));

    /// <summary>本地分支 + 远程分支（远程去掉 <c>origin/</c> 前缀前先保留全名，方便签出远程跟踪分支）。</summary>
    public static string[] AllBranches(string root) =>
        Lines(RunResult(root, ["for-each-ref", "--format=%(refname:short)", "refs/heads", "refs/remotes"], 5000))
            .Where(b => !b.EndsWith("/HEAD", StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static string[] Remotes(string root) =>
        Lines(RunResult(root, ["remote"], 5000));

    public static string[] StashEntries(string root) =>
        Lines(RunResult(root, ["stash", "list", "--format=%gd\t%gs"], 5000))
            .Select(line => line.Split('\t')[0])
            .Where(s => s.Length > 0)
            .ToArray();

    public static string[] Tags(string root) =>
        Lines(RunResult(root, ["tag", "--list", "--sort=-creatordate"], 5000));

    private static string[] Lines(GitResult result) =>
        result.Ok
            ? result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
}
