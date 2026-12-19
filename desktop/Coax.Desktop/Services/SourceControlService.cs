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
    IReadOnlyDictionary<string, GitStat> Stats,
    string? Error,
    bool Truncated = false);

/// <summary>按需加载的一条 diff；<see cref="Note"/> 非空表示只给说明（二进制 / 超大 / 读盘失败）。</summary>
public sealed record ScmDiff(ChangeEntry.DiffPayload? Payload, string? Note);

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
        Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git"));

    /// <summary>当前分支名；detached HEAD 时返回 "HEAD"。</summary>
    public static string Branch(string root)
    {
        var branch = Run(root, ["rev-parse", "--abbrev-ref", "HEAD"], 4000)?.Trim();
        return string.IsNullOrWhiteSpace(branch) || branch == "HEAD" ? "detached HEAD" : branch;
    }

    /// <summary>扫描入口：status（一条记录）+ numstat（一次调用）→ 立即可渲染的列表。</summary>
    public static RepoSnapshot ReadSnapshot(string root, int max = MaxEntries)
    {
        if (!IsRepo(root))
            return new RepoSnapshot(false, "", [], new Dictionary<string, GitStat>(), "当前工作区不是 git 仓库");

        var status = RunResult(root, ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=all"], 8000);
        if (!status.Ok)
            return new RepoSnapshot(true, Branch(root), [], new Dictionary<string, GitStat>(), "读取 git 状态失败");

        var (changes, truncated) = ParseStatus(status.Stdout, max);
        var stats = ReadNumStat(root);
        return new RepoSnapshot(true, Branch(root), changes, stats, null, truncated);
    }

    public static IReadOnlyList<GitChange> ReadStatus(string root, int timeoutMs = 5000) =>
        ReadAllStatus(root, timeoutMs, MaxEntries);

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
    private static IReadOnlyDictionary<string, GitStat> ReadNumStat(string root)
    {
        var map = new Dictionary<string, GitStat>(StringComparer.OrdinalIgnoreCase);
        var result = RunResult(root, ["diff", "HEAD", "--numstat", "--no-renames", "-z"], 8000);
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
            string? before = change.Code == "??" ? null : Run(root, ["show", "HEAD:" + change.RelativePath], 8000);

            string after;
            if (staged)
            {
                // 索引里没有该路径（新删除的暂存）时按空内容处理。
                after = Run(root, ["show", ":" + change.RelativePath], 8000) ?? "";
                if (after.Contains('\0'))
                    return new ScmDiff(null, "二进制文件：未生成文本 diff");
            }
            else if (!File.Exists(full))
            {
                after = "";
            }
            else
            {
                var info = new FileInfo(full);
                if (info.Length > MaxTextBytes)
                    return new ScmDiff(null, "文件超过 2 MB：未生成文本 diff");
                var bytes = File.ReadAllBytes(full);
                if (Array.IndexOf(bytes, (byte)0) >= 0)
                    return new ScmDiff(null, "二进制文件：未生成文本 diff");
                after = Encoding.UTF8.GetString(bytes);
            }

            if (before is not null && before.Contains('\0'))
                return new ScmDiff(null, "二进制文件：未生成文本 diff");

            return new ScmDiff(ChangeEntry.Compute(before, after), null);
        }
        catch (Exception ex)
        {
            return new ScmDiff(null, "读取文件失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 起一个 git 进程并收集两路输出。非交互（GIT_TERMINAL_PROMPT=0 / GCM_INTERACTIVE=never）：
    /// 网络操作要求凭据时立即失败，不会挂在密码提示上把面板拖死。
    /// </summary>
    public static GitResult RunResult(string root, string[] args, int timeoutMs)
    {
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
            if (proc is null) return new GitResult(-1, "", "无法启动 git");
            // 异步事件收集两路输出：不持有 Task 同步等待（超时杀进程后用有界 WaitForExit 收尾）。
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var outputGate = new object();
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (outputGate) stdout.Append(e.Data).Append('\n');
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (outputGate) stderr.Append(e.Data).Append('\n');
            };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
                try { proc.WaitForExit(2000); } catch (Exception) { /* 进程未退 */ }
                lock (outputGate)
                    return new GitResult(-1, stdout.ToString(), "git 超时（" + timeoutMs + " ms）");
            }
            proc.WaitForExit(); // 无参重载等异步输出事件排空
            lock (outputGate) return new GitResult(proc.ExitCode, stdout.ToString(), stderr.ToString());
        }
        catch (Exception ex)
        {
            return new GitResult(-1, "", "无法启动 git：" + ex.Message); // git 不在 PATH / 目录被锁
        }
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
