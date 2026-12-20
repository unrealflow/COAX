using System.Text.RegularExpressions;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>工作区目录遍历、条目预算与 glob（U-06 自 HostToolBridge 拆出的静态辅助，行为等价）。</summary>
internal static class DirectoryWalker
{
    internal static readonly string[] SkipDirs = [".git", "bin", "obj", "node_modules", ".vs", "dist"];

    /// <summary>单次遍历的全局条目预算（B1-5 / S-13）；超限停止并令调用方标注 <c>truncated</c>。</summary>
    internal const int WalkMaxEntries = 200_000;

    /// <summary>测试钩子：覆盖遍历条目预算（缩小后验证 truncated 路径）。</summary>
    internal static int? WalkMaxEntriesForTest { get; set; }

    /// <summary>测试钩子：返回 true 时在枚举该目录时注入异常（验证 enumErrors / truncated，P2-2）。</summary>
    internal static Func<string, bool, bool>? ForceEnumErrorForTest { get; set; }

    internal sealed class WalkState
    {
        public int Entries;
        public bool Truncated;
        public string? TruncatedReason;
        public int EnumErrors;

        public void MarkTruncated(string reason)
        {
            Truncated = true;
            TruncatedReason ??= reason;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception) { return true; }
    }

    /// <summary>
    /// 递归枚举工作区内文件（B1-A 复审 P1-3）：不跟随内嵌 junction / 符号链接，目录与文件
    /// 都经 <see cref="WorkspacePolicy.IsEntryInside"/> 校验真实路径；无权限或属性读取失败按跳过处理。
    /// B1-5 / S-13：逐目录隔离枚举期异常（无权限 / 超长路径 / IO），并有全局条目预算。
    /// </summary>
    internal static IEnumerable<string> Walk(string cwd, string root, string realRoot, WalkState state, int depth = 0,
        bool skipKnownDirs = true)
    {
        if (state.Truncated) yield break;
        if (depth > 12)
        {
            // P2-2：深度上限截断也要让调用方可见。
            state.MarkTruncated("depth");
            yield break;
        }
        if (!Directory.Exists(root)) yield break;
        var files = SafeEnumerate(root, dirsOnly: false, state);
        foreach (var f in files)
        {
            if (IsReparsePoint(f) || !WorkspacePolicy.IsEntryInside(cwd, realRoot, f)) continue;
            yield return f;
        }
        if (state.Truncated) yield break;

        var dirs = SafeEnumerate(root, dirsOnly: true, state);
        foreach (var d in dirs)
        {
            if (skipKnownDirs && SkipDirs.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) continue;
            if (IsReparsePoint(d) || !WorkspacePolicy.IsEntryInside(cwd, realRoot, d)) continue;
            foreach (var f in Walk(cwd, d, realRoot, state, depth + 1, skipKnownDirs)) yield return f;
            if (state.Truncated) yield break;
        }
    }

    /// <summary>逐项推进枚举并在枚举期异常时结束该目录（保留已得项），同时扣减全局条目预算。</summary>
    private static List<string> SafeEnumerate(string dir, bool dirsOnly, WalkState state)
    {
        var result = new List<string>();
        IEnumerator<string>? enumerator = null;
        try
        {
            if (ForceEnumErrorForTest is { } hook && hook(dir, dirsOnly))
                throw new IOException("injected enumeration failure");
            enumerator = dirsOnly
                ? Directory.EnumerateDirectories(dir).GetEnumerator()
                : Directory.EnumerateFiles(dir).GetEnumerator();
            while (true)
            {
                try
                {
                    if (!enumerator.MoveNext()) break;
                }
                catch (Exception)
                {
                    // 枚举期异常（无权限 / 路径过长 / IO）：保留已得条目并结束该目录；结果可能不全。
                    state.EnumErrors++;
                    state.MarkTruncated("enum");
                    break;
                }
                result.Add(enumerator.Current);
                if (++state.Entries >= (WalkMaxEntriesForTest ?? WalkMaxEntries))
                {
                    state.MarkTruncated("entries");
                    break;
                }
            }
        }
        catch (Exception)
        {
            // 构造枚举器失败（目录刚被删除 / 无权限）：该目录视为空，结果可能不全。
            state.EnumErrors++;
            state.MarkTruncated("enum");
        }
        finally
        {
            enumerator?.Dispose();
        }
        return result;
    }

    /// <summary>极简 glob：支持 <c>*</c> / <c>?</c>，大小写不敏感；带超时（B1-5 / S-13），超时抛 <c>TIMEOUT</c>（P2-3）。</summary>
    internal static bool GlobMatch(string pattern, string name)
    {
        if (pattern is "*" or "") return true;
        var regex = "^" + EscapeGlob(pattern) + "$";
        try
        {
            return Regex.IsMatch(name, regex, RegexOptions.IgnoreCase, HostToolBridge.RegexMatchTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new AcpException("glob: pattern match timeout", "TIMEOUT");
        }
    }

    private static string EscapeGlob(string pattern) =>
        Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".");
}