using System.Diagnostics;
using System.Text;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Desktop.Services;

/// <summary>一条 git 工作区变更：相对路径（/ 分隔）+ porcelain 双字符状态码。</summary>
public sealed record GitChange(string RelativePath, string Code);

/// <summary>
/// 源代码管理面板的数据源：把 git 工作树相对 HEAD 的差异读成 <see cref="ChangeEntry"/>，
/// 复用 Diff 面板同一条渲染链（TextDiff + HunkRow）。
///
/// 取数口径（对齐 VS Code 的「更改」组）：<c>git status --porcelain -z --no-renames</c>
/// 列出 HEAD → 工作树的合并视图；<c>before</c> 取 <c>git show HEAD:path</c>，
/// <c>after</c> 取磁盘内容；未跟踪文件按新文件处理（无 HEAD 版本）。
/// </summary>
public static class SourceControlService
{
    /// <summary>单次列出的上限：更大的仓库只列前 N 条，避免逐个文件起 git 进程拖住面板。</summary>
    public const int MaxEntries = 120;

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

    public static IReadOnlyList<GitChange> ReadStatus(string root, int timeoutMs = 5000) =>
        ParseStatus(root, timeoutMs, MaxEntries);

    /// <summary>全量状态（文件树徽标用，不设条数上限）。</summary>
    public static IReadOnlyList<GitChange> ReadAllStatus(string root, int timeoutMs = 5000) =>
        ParseStatus(root, timeoutMs, int.MaxValue);

    private static IReadOnlyList<GitChange> ParseStatus(string root, int timeoutMs, int max)
    {
        var list = new List<GitChange>();
        var output = Run(root, ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=all"], timeoutMs);
        if (output is null) return list;
        var i = 0;
        while (i < output.Length && list.Count < max)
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
            list.Add(new GitChange(path, new string([x, y])));
        }
        return list;
    }

    /// <summary>把一条状态读成 Diff 面板能直接用的条目；二进制 / 超大文件只给说明行。</summary>
    public static ChangeEntry? BuildEntry(string root, GitChange change)
    {
        var full = Path.GetFullPath(Path.Combine(
            root, change.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var folder = Path.GetDirectoryName(change.RelativePath)?.Replace('\\', '/') ?? "";

        string? before = change.Code == "??"
            ? null
            : Run(root, ["show", "HEAD:" + change.RelativePath], 8000);

        string? after;
        try
        {
            if (!File.Exists(full))
            {
                after = "";
            }
            else
            {
                var info = new FileInfo(full);
                if (info.Length > MaxTextBytes)
                    return Placeholder(full, change, folder, "文件超过 2 MB：未生成文本 diff");
                var bytes = File.ReadAllBytes(full);
                if (Array.IndexOf(bytes, (byte)0) >= 0)
                    return Placeholder(full, change, folder, "二进制文件：未生成文本 diff");
                after = Encoding.UTF8.GetString(bytes);
            }
        }
        catch (Exception)
        {
            return null;
        }

        if (before is not null && before.Contains('\0'))
            return Placeholder(full, change, folder, "二进制文件：未生成文本 diff");

        return new ChangeEntry(full, before, after)
        {
            GitCode = change.Code,
            GitFolder = folder,
        };
    }

    private static ChangeEntry Placeholder(string full, GitChange change, string folder, string note) =>
        new(full, "", "")
        {
            GitCode = change.Code,
            GitFolder = folder,
            Note = note,
        };

    /// <summary>起一个 git 进程；超时 / 非零退出 / 启动失败都返回 null。</summary>
    private static string? Run(string root, string[] args, int timeoutMs)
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
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
                return null;
            }
            proc.WaitForExit(); // 让 ReadToEnd 闭合
            return proc.ExitCode == 0 ? stdout.Result : null;
        }
        catch (Exception)
        {
            return null; // git 不在 PATH / 目录被锁
        }
    }
}
