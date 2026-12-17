using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Coax.Desktop.Services.Superagent;

/// <summary>一个记忆作用域的浏览快照（Grok memory-v2 的 <c>global/</c> 或 <c>workspaces/&lt;slug-hash8&gt;/</c>）。</summary>
public sealed record GrokMemoryScopeSnapshot(
    string Scope,
    string Directory,
    bool Exists,
    string? Index,
    bool IndexTruncated,
    IReadOnlyList<GrokMemoryFileInfo> Topics,
    IReadOnlyList<GrokMemoryFileInfo> Observations,
    bool Truncated);

/// <summary>记忆文件元数据；<see cref="Path"/> 是作用域内相对路径（正斜杠）。</summary>
public sealed record GrokMemoryFileInfo(string Path, long Bytes, DateTimeOffset UpdatedAt);

/// <summary>一次记忆文件读取：<see cref="Content"/> 已按 <c>行号→正文</c> 编号。</summary>
public sealed record GrokMemoryText(
    string Scope,
    string Path,
    int TotalLines,
    int FromLine,
    int ReturnedLines,
    bool Truncated,
    string Content);

/// <summary>一处字面命中（行号从 1 开始）。</summary>
public sealed record GrokMemoryMatch(string Scope, string Path, int Line, string Text);

/// <summary>记忆检索结果；<see cref="Status"/> 为 <c>ok</c> / <c>empty</c> / <c>no_memory</c>。</summary>
public sealed record GrokMemorySearchOutcome(
    string Status,
    IReadOnlyList<GrokMemoryMatch> Matches,
    int FilesScanned,
    bool Truncated,
    string? Note);

/// <summary>
/// 只读访问 Grok Build 的 memory-v2 存储（对齐 <c>xai-grok-memory</c> 的目录与文件形状）：
/// <c>~/.grok/memory-v2/global/</c> 与 <c>~/.grok/memory-v2/workspaces/&lt;project-slug&gt;-&lt;hash8&gt;/</c>，
/// 每个作用域下是 <c>MEMORY.md</c>、<c>topics/*.md</c>、<c>observations/_inbox/*.md</c>。
/// <para>
/// 工作区目录名按 Grok 源码计算：有 <c>origin</c> 远端时用 <c>org/repo</c> 做 BLAKE3 摘要，
/// 否则用规范路径；slug 取仓库名（无仓库时取目录名），非字母数字折叠为 <c>-</c>，截 40 字符。
/// </para>
/// <para>只读：不写索引、不触发 /dream，也不改任何记忆文件。</para>
/// </summary>
public sealed class GrokMemoryStore
{
    public const int MaxFileBytes = 256 * 1024;
    public const int IndexMaxChars = 16 * 1024;
    public const int MaxListingPerSection = 500;
    public const int DefaultSearchLimit = 80;
    public const int MaxSearchLimit = 500;
    private const int MaxSearchFiles = 2000;
    private const int MaxMatchLineChars = 400;

    private static readonly ConcurrentDictionary<string, string> DirectoryCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _root;

    /// <summary><paramref name="root"/> 是 <c>memory-v2</c> 根；为空时取 <c>$GROK_HOME/memory-v2</c> 或 <c>~/.grok/memory-v2</c>。</summary>
    public GrokMemoryStore(string? root = null) =>
        _root = Path.GetFullPath(root ?? Path.Combine(GrokHome(), "memory-v2"));

    public string Root => _root;

    public static string GrokHome()
    {
        var overridden = Environment.GetEnvironmentVariable("GROK_HOME");
        if (!string.IsNullOrWhiteSpace(overridden)) return overridden;
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");
    }

    public string WorkspaceDirectory(string workspacePath) =>
        Path.Combine(_root, "workspaces", WorkspaceDirectoryName(workspacePath));

    /// <summary>
    /// 计算 <c>workspaces/</c> 下的目录名 <c>{slug}-{hash8}</c>。
    /// 与 <c>xai-grok-memory/src/storage.rs</c> 的 <c>compute_workspace_hash</c> 对齐。
    /// </summary>
    public static string WorkspaceDirectoryName(string workspacePath)
    {
        var canonical = CanonicalPath(workspacePath);
        return DirectoryCache.GetOrAdd(canonical, path =>
        {
            var identity = TryGitIdentity(path);
            string slugSource;
            string hashInput;
            if (identity is { Length: > 0 })
            {
                var slash = identity.LastIndexOf('/');
                slugSource = slash >= 0 ? identity[(slash + 1)..] : identity;
                hashInput = identity;
            }
            else
            {
                slugSource = Path.GetFileName(path.TrimEnd('\\', '/'));
                hashInput = path;
            }
            var slug = Slugify(slugSource, 40);
            if (slug.Length == 0) slug = "workspace";
            return slug + "-" + Blake3.Hex8(Encoding.UTF8.GetBytes(hashInput));
        });
    }

    /// <summary>列出作用域：<paramref name="scope"/> 为 <c>workspace</c> / <c>global</c> / <c>all</c>。</summary>
    public IReadOnlyList<GrokMemoryScopeSnapshot> List(string workspacePath, string? scope)
    {
        var wanted = NormalizeScope(scope);
        var snapshots = new List<GrokMemoryScopeSnapshot>(2);
        if (wanted is "workspace" or "all")
            snapshots.Add(Snapshot("workspace", WorkspaceDirectory(workspacePath)));
        if (wanted is "global" or "all")
            snapshots.Add(Snapshot("global", Path.Combine(_root, "global")));
        return snapshots;
    }

    /// <summary>
    /// 读取一个记忆文件。路径接受 <c>global/...</c> / <c>workspace/...</c> 前缀；
    /// 无前缀时先按当前工作区、再按全局查找。只接受作用域内的 <c>.md</c>。
    /// </summary>
    public GrokMemoryText? Read(string workspacePath, string path, out string? error, int? from = null,
        int? lines = null)
    {
        error = null;
        if (!TryResolveFile(workspacePath, path, out var scope, out var relative, out var full, out error))
            return null;
        try
        {
            var text = ReadCapped(full, out var truncated);
            var all = text.Replace("\r\n", "\n").Split('\n');
            var total = all.Length;
            var start = Math.Clamp((from ?? 1) - 1, 0, Math.Max(0, total - 1));
            var count = lines is { } limit && limit > 0 ? Math.Min(limit, total - start) : total - start;
            var builder = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                if (builder.Length > 0) builder.Append('\n');
                builder.Append(start + i + 1).Append('→').Append(all[start + i]);
            }
            return new GrokMemoryText(scope, relative, total, start + 1, count,
                truncated || start + count < total, builder.ToString());
        }
        catch (Exception ex)
        {
            error = "读取记忆文件失败：" + ex.Message;
            return null;
        }
    }

    /// <summary>字面检索（大小写不敏感）：扫 <c>topics/</c> 与 <c>observations/_inbox/</c>，每行最多一条命中。</summary>
    public GrokMemorySearchOutcome Search(string workspacePath, string query, string? scope, int? limit)
    {
        var needle = (query ?? "").Trim();
        if (needle.Length == 0)
            return new GrokMemorySearchOutcome("empty", [], 0, false, "query 不能为空");
        var capped = Math.Clamp(limit ?? DefaultSearchLimit, 1, MaxSearchLimit);
        var matches = new List<GrokMemoryMatch>();
        var scanned = 0;
        var truncated = false;
        var anyScope = false;

        foreach (var snapshot in List(workspacePath, scope))
        {
            if (!snapshot.Exists) continue;
            anyScope = true;
            foreach (var directory in new[] { "topics", "observations/_inbox" })
            {
                var dir = Path.Combine(snapshot.Directory, directory.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(dir)) continue;
                foreach (var file in EnumerateMarkdown(dir).Take(MaxSearchFiles))
                {
                    if (matches.Count >= capped) { truncated = true; break; }
                    scanned++;
                    string text;
                    try { text = ReadCapped(file.FullPath, out _); }
                    catch (Exception) { continue; }
                    var lines = text.Replace("\r\n", "\n").Split('\n');
                    for (var i = 0; i < lines.Length; i++)
                    {
                        if (lines[i].Length == 0) continue;
                        if (lines[i].IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (matches.Count >= capped) { truncated = true; break; }
                        var line = lines[i].Trim();
                        if (line.Length > MaxMatchLineChars) line = line[..MaxMatchLineChars] + "…";
                        matches.Add(new GrokMemoryMatch(snapshot.Scope, file.RelativePath, i + 1, line));
                    }
                    if (truncated) break;
                }
                if (truncated) break;
            }
            if (truncated) break;
        }

        if (matches.Count == 0)
            return anyScope
                ? new GrokMemorySearchOutcome("empty", [], scanned, false,
                    "没有字面命中：换更短的关键词，或用 memory_list 看主题文件名")
                : new GrokMemorySearchOutcome("no_memory", [], 0, false,
                    "该工作区还没有 Grok memory-v2 记忆目录（Grok 未开启记忆或尚未写入）");
        return new GrokMemorySearchOutcome("ok", matches, scanned, truncated,
            truncated ? "命中上限已到：缩小查询或提高 limit" : null);
    }

    private GrokMemoryScopeSnapshot Snapshot(string scope, string directory)
    {
        if (!Directory.Exists(directory))
            return new GrokMemoryScopeSnapshot(scope, directory, false, null, false, [], [], false);

        string? index = null;
        var indexTruncated = false;
        var indexPath = Path.Combine(directory, "MEMORY.md");
        if (File.Exists(indexPath))
        {
            try
            {
                if (new FileInfo(indexPath).LinkTarget is null)
                {
                    var text = ReadCapped(indexPath, out var indexFileTruncated);
                    if (text.Length > IndexMaxChars) { text = text[..IndexMaxChars]; indexFileTruncated = true; }
                    indexTruncated = indexFileTruncated;
                    index = text;
                }
            }
            catch (Exception) { /* 索引不可读时仍返回目录清单 */ }
        }

        var topics = ListSection(directory, "topics", out var topicsTruncated);
        var observations = ListSection(directory, "observations/_inbox", out var observationsTruncated);
        return new GrokMemoryScopeSnapshot(scope, directory, true, index, indexTruncated,
            topics, observations, topicsTruncated || observationsTruncated);
    }

    private static IReadOnlyList<GrokMemoryFileInfo> ListSection(string scopeDir, string section, out bool truncated)
    {
        truncated = false;
        var dir = Path.Combine(scopeDir, section.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(dir)) return [];
        var files = EnumerateMarkdown(dir).ToList();
        if (files.Count > MaxListingPerSection)
        {
            files = files.Take(MaxListingPerSection).ToList();
            truncated = true;
        }
        return files
            .OrderBy(f => f.RelativePath, StringComparer.Ordinal)
            .Select(f =>
            {
                var info = new FileInfo(f.FullPath);
                return new GrokMemoryFileInfo(f.RelativePath, info.Exists ? info.Length : 0,
                    info.Exists ? new DateTimeOffset(info.LastWriteTimeUtc) : default);
            })
            .ToList();
    }

    private static IEnumerable<(string FullPath, string RelativePath)> EnumerateMarkdown(string dir)
    {
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly); }
        catch (Exception) { yield break; }
        foreach (var full in entries)
        {
            string name;
            try
            {
                // 记忆目录里不接受符号链接：链接可以把读取引到作用域之外（Grok 的 is_safe_markdown_file 同规则）。
                if (new FileInfo(full).LinkTarget is not null) continue;
                name = Path.GetFileName(full);
            }
            catch (Exception) { continue; }
            yield return (full, name);
        }
    }

    private static string ReadCapped(string path, out bool truncated)
    {
        var info = new FileInfo(path);
        var length = (int)Math.Min(info.Length, MaxFileBytes);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var chunk = stream.Read(buffer, read, length - read);
            if (chunk <= 0) break;
            read += chunk;
        }
        truncated = info.Length > read;
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private bool TryResolveFile(string workspacePath, string path, out string scope, out string relative,
        out string full, out string? error)
    {
        scope = "workspace";
        relative = "";
        full = "";
        error = null;
        var normalized = (path ?? "").Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        normalized = normalized.TrimStart('/');
        if (normalized.Length == 0)
        {
            error = "path 不能为空";
            return false;
        }
        if (Path.IsPathRooted(normalized) || normalized.Contains(':')
            || normalized.Split('/').Any(part => part is ".." or "." or ""))
        {
            error = "路径必须是不含 .. 的作用域内相对路径：" + path;
            return false;
        }
        if (!normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            error = "记忆文件只接受 .md：" + path;
            return false;
        }

        var explicitScope = false;
        if (normalized.StartsWith("global/", StringComparison.OrdinalIgnoreCase))
        {
            scope = "global";
            normalized = normalized["global/".Length..];
            explicitScope = true;
        }
        else if (normalized.StartsWith("workspace/", StringComparison.OrdinalIgnoreCase))
        {
            scope = "workspace";
            normalized = normalized["workspace/".Length..];
            explicitScope = true;
        }

        var workspaceDir = WorkspaceDirectory(workspacePath);
        var globalDir = Path.Combine(_root, "global");
        if (!explicitScope && scope == "workspace"
            && !File.Exists(Path.Combine(workspaceDir, normalized.Replace('/', Path.DirectorySeparatorChar)))
            && File.Exists(Path.Combine(globalDir, normalized.Replace('/', Path.DirectorySeparatorChar))))
        {
            scope = "global";
        }

        var root = scope == "global" ? globalDir : workspaceDir;
        var candidate = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(root);
        if (!candidate.StartsWith(rootFull.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            error = "路径越出记忆作用域：" + path;
            return false;
        }
        if (!File.Exists(candidate))
        {
            error = (scope == "workspace" ? "工作区记忆里没有该文件：" : "全局记忆里没有该文件：") + path
                    + "（用 memory_list 查看可用文件）";
            return false;
        }
        try
        {
            if (new FileInfo(candidate).LinkTarget is not null)
            {
                error = "记忆文件不能是符号链接：" + path;
                return false;
            }
        }
        catch (Exception) { /* 链接信息读不到时按普通文件处理，后续读取仍受根路径校验约束 */ }
        relative = normalized;
        full = candidate;
        return true;
    }

    private static string NormalizeScope(string? scope)
    {
        var value = (scope ?? "").Trim().ToLowerInvariant();
        return value switch
        {
            "global" => "global",
            "all" => "all",
            _ => "workspace",
        };
    }

    private static string CanonicalPath(string path)
    {
        var full = Path.GetFullPath((path ?? "").Trim());
        return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
    }

    /// <summary>与 Grok 的 <c>normalize_remote_url</c> 对齐：输出 <c>org/repo</c>。</summary>
    public static string? NormalizeRemoteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var text = url.Trim();
        string path;
        var colon = text.IndexOf(':');
        if (colon > 0)
        {
            var head = text[..colon];
            if (head.Contains('@') && !head.Contains('/'))
            {
                path = text[(colon + 1)..];
            }
            else
            {
                var marker = text.IndexOf("//", StringComparison.Ordinal);
                if (marker < 0) return null;
                var afterScheme = text[(marker + 2)..];
                var slash = afterScheme.IndexOf('/');
                if (slash < 0) return null;
                path = afterScheme[(slash + 1)..];
            }
        }
        else
        {
            return null;
        }

        var cleaned = path.TrimEnd('/');
        while (cleaned.EndsWith(".git", StringComparison.Ordinal))
            cleaned = cleaned[..^4].TrimEnd('/');
        cleaned = cleaned.TrimStart('/');
        if (cleaned.Length == 0 || !cleaned.Contains('/')) return null;
        return cleaned;
    }

    /// <summary>与 Grok 的 <c>slugify</c> 对齐：小写、非 ASCII 字母数字折叠为 <c>-</c>、截断后去首尾 <c>-</c>。</summary>
    public static string Slugify(string? input, int maxLen)
    {
        var builder = new StringBuilder();
        var previousDash = false;
        foreach (var ch in (input ?? "").ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(ch);
                previousDash = false;
            }
            else if (!previousDash)
            {
                builder.Append('-');
                previousDash = true;
            }
        }
        var slug = builder.Length > maxLen ? builder.ToString(0, maxLen) : builder.ToString();
        return slug.Trim('-');
    }

    private static string? TryGitIdentity(string workspacePath)
    {
        try
        {
            var start = new ProcessStartInfo("git")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = workspacePath,
            };
            start.ArgumentList.Add("remote");
            start.ArgumentList.Add("get-url");
            start.ArgumentList.Add("origin");
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(true); } catch (Exception) { /* 已退出 */ }
                return null;
            }
            return process.ExitCode == 0 ? NormalizeRemoteUrl(output) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
