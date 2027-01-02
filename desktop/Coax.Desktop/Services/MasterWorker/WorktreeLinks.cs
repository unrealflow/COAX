using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Coax.Desktop.Services.MasterWorker;

/// <summary>worktree 复用目录同步结果（错误码同时用于 chatacp-master 结构化失败）。</summary>
public sealed class WorktreeLinksResult
{
    public const string NotConfiguredError = "WORKTREE_LINKS_NOT_CONFIGURED";
    public const string ConflictError = "WORKTREE_LINKS_CONFLICT";
    public const string UnsupportedError = "WORKTREE_LINKS_UNSUPPORTED";
    public const string FailedError = "WORKTREE_LINKS_FAILED";

    public bool Ok { get; init; }
    public string ErrorCode { get; init; } = "";
    public string Message { get; init; } = "";
    public IReadOnlyList<string> Links { get; init; } = [];

    public static WorktreeLinksResult Success(IReadOnlyList<string>? links = null) =>
        new() { Ok = true, Links = links ?? [] };

    public static WorktreeLinksResult Fail(string code, string message) =>
        new() { Ok = false, ErrorCode = code, Message = message };
}

/// <summary>worker_delete purge 前检查 / 清理受管理链接的结果。</summary>
public sealed class WorktreePurgeResult
{
    public bool Ok { get; init; }
    public bool NotEmpty { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// 主从工作区的 worktree 目录复用：按 <c>&lt;workspace&gt;/.vscode/.wci/worktree-links.json</c>
/// 在 <c>.vscode/.wci/worktrees/devN</c> 里为主工作区目录建立 / 更新目录联接（junction）。
/// 只创建不要求管理员权限的目录联接；worktree 侧配置目标若为普通目录 / 文件 / 其他非 junction 项，
/// 只删除该目标本身（不触碰主工作区源目录与未配置目录）后替换为 junction。
/// </summary>
public static class WorktreeLinks
{
    public const string FileName = "worktree-links.json";
    private const uint IOReparseTagMountPoint = 0xA0000003;
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const uint ShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    private enum EntryKind
    {
        Missing,
        Directory,
        File,
        Junction,
        OtherReparse,
    }

    private sealed record LinkPlan(string Rel, string Source, string Target, EntryKind ReplaceKind = EntryKind.Missing);

    public static string ConfigPath(string workspace) =>
        Path.Combine(workspace, ".vscode", ".wci", FileName);

    /// <summary>
    /// 为新建 Worker 会话检查并同步槽位目录里的复用链接。失败时不留下半创建链接；
    /// 配置缺失 / 非法返回 <see cref="WorktreeLinksResult.NotConfiguredError"/>。
    /// </summary>
    public static WorktreeLinksResult EnsureWorkerSlot(string workspace, MasterWorkerSlot slot)
    {
        var root = MasterWorkerStore.NormalizeRoot(workspace);
        if (root.Length == 0)
            return WorktreeLinksResult.Fail(WorktreeLinksResult.NotConfiguredError,
                "工作区路径为空，无法读取 worktree 复用目录配置 .vscode/.wci/worktree-links.json");
        if (WorkspaceStore.IsRemote)
            return WorktreeLinksResult.Fail(WorktreeLinksResult.UnsupportedError,
                $"SSH 远端工作区不支持 worktree 目录联接（WORKTREE_LINKS_UNSUPPORTED），无法在该工作区新建 Worker 会话；配置路径 .vscode/.wci/worktree-links.json（{ConfigPath(root)}）在远端连接模式下不生效");
        if (slot.Role != "worker")
            return WorktreeLinksResult.Fail(WorktreeLinksResult.ConflictError, "只有 Worker 槽位需要同步 worktree 复用目录");
        if (!TryLoadConfig(root, out var directories, out var configError)) return configError!;
        if (!MasterWorkerStore.TryResolveSafeWorkerDirectory(root, slot, out var slotDir, out var pathError))
            return WorktreeLinksResult.Fail(WorktreeLinksResult.ConflictError,
                $"无法同步 worktree 复用目录：{pathError}");

        var configured = new HashSet<string>(directories, StringComparer.OrdinalIgnoreCase);
        var managedLinks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var slotExisted = Directory.Exists(slotDir);
        if (slotExisted && !TryScanManagedLinks(root, slotDir, managedLinks, out var scanError))
            return WorktreeLinksResult.Fail(WorktreeLinksResult.FailedError,
                $"无法检查 worktree 复用目录（{scanError}）：{slotDir}");

        var staleLinks = new List<string>();
        foreach (var pair in managedLinks)
        {
            if (!configured.Contains(pair.Key)) staleLinks.Add(pair.Value);
        }

        var updateLinks = new List<string>();
        var creates = new List<LinkPlan>();
        foreach (var rel in directories)
        {
            var parts = rel.Split('/');
            if (!TryCheckMasterSource(root, parts, out var source, out var sourceError))
                return WorktreeLinksResult.Fail(WorktreeLinksResult.ConflictError, sourceError);
            if (!TryCheckWorktreeAncestors(slotDir, parts, managedLinks, configured,
                    out var absentAfterStaleRemoval, out var ancestorError))
                return WorktreeLinksResult.Fail(WorktreeLinksResult.ConflictError, ancestorError);
            var target = CombineSegments(slotDir, parts);
            if (absentAfterStaleRemoval)
            {
                creates.Add(new LinkPlan(rel, source, target));
                continue;
            }
            var kind = ProbeEntry(target, out var linkTarget, out var probeError);
            if (probeError.Length > 0)
                return WorktreeLinksResult.Fail(WorktreeLinksResult.ConflictError,
                    $"无法检查 worktree 目标 {rel}（{probeError}）");
            switch (kind)
            {
                case EntryKind.Missing:
                    creates.Add(new LinkPlan(rel, source, target));
                    break;
                case EntryKind.Junction:
                    if (!SamePath(linkTarget, source))
                    {
                        updateLinks.Add(target);
                        creates.Add(new LinkPlan(rel, source, target));
                    }
                    break;
                case EntryKind.Directory:
                case EntryKind.File:
                case EntryKind.OtherReparse:
                    // 配置目标路径本身的非 junction 项：删除该项后替换为 junction（源目录与未配置目录不动）。
                    creates.Add(new LinkPlan(rel, source, target, kind));
                    break;
            }
        }

        var createLinks = new List<string>();
        var createdDirs = new List<string>();
        try
        {
            if (!slotExisted)
            {
                Directory.CreateDirectory(slotDir);
                createdDirs.Add(slotDir);
            }
            // 先移除过期托管链接与目标错误的目录联接（只删链接本身，不递归，不触碰目标内容）。
            foreach (var path in staleLinks.Concat(updateLinks)
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(p => p.Length))
            {
                RemoveJunction(path);
            }
            foreach (var stale in staleLinks)
            {
                var parent = Path.GetDirectoryName(stale);
                if (!string.IsNullOrEmpty(parent)) PruneEmptyParents(parent, slotDir);
            }
            foreach (var plan in creates)
            {
                if (plan.ReplaceKind != EntryKind.Missing)
                    DeleteReplacedTarget(plan.Target, plan.ReplaceKind);
                if (!Directory.Exists(plan.Source))
                    CreateDirectoryTracked(plan.Source, root, createdDirs);
                var parent = Path.GetDirectoryName(plan.Target);
                if (!string.IsNullOrEmpty(parent))
                    CreateDirectoryTracked(parent, slotDir, createdDirs);
                CreateJunction(plan.Target, plan.Source);
                createLinks.Add(plan.Target);
            }
            return WorktreeLinksResult.Success(directories.ToList());
        }
        catch (Exception ex)
        {
            foreach (var link in createLinks.AsEnumerable().Reverse())
            {
                try
                {
                    if (ProbeEntry(link, out _, out _) == EntryKind.Junction) RemoveJunction(link);
                }
                catch (Exception)
                {
                    // 回滚尽力而为：残留由下一次同步或用户清理处理。
                }
            }
            foreach (var dir in createdDirs.OrderByDescending(d => d.Length))
            {
                try
                {
                    if (Directory.Exists(dir) && IsRealDirectory(dir) && IsEmptyDirectory(dir))
                        Directory.Delete(dir, false);
                }
                catch (Exception)
                {
                    // 同上。
                }
            }
            return WorktreeLinksResult.Fail(WorktreeLinksResult.FailedError,
                $"同步 worktree 复用目录失败（{ex.Message}）：请检查配置 .vscode/.wci/worktree-links.json（{ConfigPath(root)}）");
        }
    }

    /// <summary>
    /// 既有 Worker 槽位的复用 / 刷新入口：按当前配置同步槽位目录（缺失创建、非 junction 目标转换、错误目标更新）。
    /// 配置缺失 / 非法与 SSH 远端工作区保持既有行为：跳过同步、不阻断已有 Worker。
    /// </summary>
    public static WorktreeLinksResult RefreshExistingWorkerSlot(string workspace, MasterWorkerSlot slot)
    {
        var root = MasterWorkerStore.NormalizeRoot(workspace);
        if (root.Length == 0 || slot.Role != "worker" || WorkspaceStore.IsRemote ||
            MasterWorkerStore.IsProbeProtected(root))
            return WorktreeLinksResult.Success();
        var result = EnsureWorkerSlot(workspace, slot);
        if (!result.Ok && result.ErrorCode == WorktreeLinksResult.NotConfiguredError)
            return WorktreeLinksResult.Success();
        return result;
    }

    /// <summary>
    /// worker_delete purge 前：目录必须只含受管理链接与空目录。校验全部通过后才删除链接本身
    /// （不递归、不触碰主工作区内容）和空目录，让后续空目录删除照常执行。
    /// </summary>
    public static WorktreePurgeResult ClearManagedLinksForPurge(string workspace, string slotDir)
    {
        var root = MasterWorkerStore.NormalizeRoot(workspace);
        if (root.Length == 0 || !Directory.Exists(slotDir)) return new WorktreePurgeResult { Ok = true };
        var links = new List<string>();
        var dirs = new List<string>();
        try
        {
            if (!ScanPurgeTree(root, slotDir, "", links, dirs, out var blocker))
                return new WorktreePurgeResult { Ok = false, NotEmpty = true, Message = blocker };
            foreach (var link in links) RemoveJunction(link);
            foreach (var dir in dirs)
            {
                if (Directory.Exists(dir) && IsRealDirectory(dir) && IsEmptyDirectory(dir))
                    Directory.Delete(dir, false);
            }
            return new WorktreePurgeResult { Ok = true };
        }
        catch (Exception ex)
        {
            return new WorktreePurgeResult { Ok = false, Message = "清理 worktree 目录联接失败：" + ex.Message };
        }
    }

    // ─────────────────────────── 配置读取与校验 ───────────────────────────

    private static bool TryLoadConfig(string root, out IReadOnlyList<string> directories,
        out WorktreeLinksResult? error)
    {
        directories = [];
        error = null;
        var path = ConfigPath(root);
        string? text;
        try
        {
            text = WorkspaceStore.ReadAllText(path);
        }
        catch (Exception ex)
        {
            error = WorktreeLinksResult.Fail(WorktreeLinksResult.NotConfiguredError,
                $"无法读取 worktree 复用目录配置 .vscode/.wci/worktree-links.json（{path}）：{ex.Message}。请修正该文件为 {{\"directories\":[\"node_modules\",\"vendor\"]}} 后重试");
            return false;
        }
        if (text is null)
        {
            error = WorktreeLinksResult.Fail(WorktreeLinksResult.NotConfiguredError,
                $"未配置 worktree 复用目录：缺少配置文件 .vscode/.wci/worktree-links.json（{path}）。请创建该文件并写入 {{\"directories\":[\"node_modules\",\"vendor\"]}}（相对工作区根的目录列表）后重新创建 Worker 会话");
            return false;
        }
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (Exception ex)
        {
            error = InvalidConfig(path, "JSON 解析失败：" + ex.Message);
            return false;
        }
        if (node is not JsonObject obj)
        {
            error = InvalidConfig(path, "顶层必须是 JSON 对象");
            return false;
        }
        if (obj["directories"] is not JsonArray array)
        {
            error = InvalidConfig(path, "缺少 directories 字符串数组");
            return false;
        }
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var raw))
            {
                error = InvalidConfig(path, "directories 只能包含字符串");
                return false;
            }
            var normalized = NormalizeRelative(raw, out var reason);
            if (normalized is null)
            {
                error = InvalidConfig(path, $"{reason}（条目 \"{raw}\"）");
                return false;
            }
            if (!seen.Add(normalized))
            {
                error = InvalidConfig(path, $"存在重复目录：{normalized}");
                return false;
            }
            list.Add(normalized);
        }
        for (var i = 0; i < list.Count; i++)
        {
            for (var j = 0; j < list.Count; j++)
            {
                if (i == j) continue;
                if (list[i].StartsWith(list[j] + "/", StringComparison.OrdinalIgnoreCase))
                {
                    error = InvalidConfig(path, $"目录不能互相嵌套：{list[j]} 与 {list[i]}");
                    return false;
                }
            }
        }
        directories = list;
        return true;
    }

    private static WorktreeLinksResult InvalidConfig(string path, string reason) =>
        WorktreeLinksResult.Fail(WorktreeLinksResult.NotConfiguredError,
            $"worktree 复用目录配置无效：{reason}；配置文件 .vscode/.wci/worktree-links.json（{path}）。请修正为 {{\"directories\":[\"node_modules\",\"vendor\"]}}（相对工作区根，禁止绝对路径、盘符、..、空项、重复项、嵌套项及 .vscode/.git 等内部目录）");

    private static string? NormalizeRelative(string raw, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            reason = "目录条目不能为空";
            return null;
        }
        var text = raw.Trim();
        if (text.StartsWith('/') || text.StartsWith('\\'))
        {
            reason = "不允许绝对路径";
            return null;
        }
        if (text.Contains(':'))
        {
            reason = "不允许盘符或带冒号的路径";
            return null;
        }
        var segments = new List<string>();
        foreach (var part in text.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0)
            {
                reason = "路径段为空";
                return null;
            }
            if (part == ".") continue;
            if (part == "..")
            {
                reason = "不允许包含 ..";
                return null;
            }
            if (part.Equals(".vscode", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".svn", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".hg", StringComparison.OrdinalIgnoreCase))
            {
                reason = "不允许指向 .vscode/.git 等内部目录";
                return null;
            }
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                reason = "路径段包含非法字符";
                return null;
            }
            segments.Add(part);
        }
        if (segments.Count == 0)
        {
            reason = "目录条目为空或仅包含 .";
            return null;
        }
        return string.Join('/', segments);
    }

    // ─────────────────────────── 预检与扫描 ───────────────────────────

    private static bool TryCheckMasterSource(string root, string[] parts, out string source, out string error)
    {
        source = CombineSegments(root, parts);
        error = "";
        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var kind = ProbeEntry(current, out _, out var probeError);
            if (probeError.Length > 0)
            {
                error = $"无法检查主工作区目录 {string.Join('/', parts)}（{probeError}）";
                return false;
            }
            if (kind == EntryKind.Missing) return true;
            if (kind == EntryKind.OtherReparse || kind == EntryKind.Junction)
            {
                error = $"主工作区源路径包含链接或重解析点，拒绝使用：{string.Join('/', parts)}";
                return false;
            }
            if (kind != EntryKind.Directory)
            {
                error = i == parts.Length - 1
                    ? $"主工作区源路径已存在但不是目录：{string.Join('/', parts)}"
                    : $"主工作区源路径段不是目录：{string.Join('/', parts[..(i + 1)])}";
                return false;
            }
        }
        return true;
    }

    private static bool TryCheckWorktreeAncestors(string slotDir, string[] parts,
        IReadOnlyDictionary<string, string> managedLinks, IReadOnlySet<string> configured,
        out bool absentAfterStaleRemoval, out string error)
    {
        absentAfterStaleRemoval = false;
        error = "";
        if (parts.Length <= 1) return true;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var rel = string.Join('/', parts.Take(i + 1));
            var path = CombineSegments(slotDir, parts.Take(i + 1).ToArray());
            var kind = ProbeEntry(path, out _, out var probeError);
            if (probeError.Length > 0)
            {
                error = $"无法检查 worktree 上级目录 {rel}（{probeError}）";
                return false;
            }
            if (kind == EntryKind.Missing) return true;
            if (kind == EntryKind.Directory) continue;
            if (kind == EntryKind.Junction && managedLinks.ContainsKey(rel) && !configured.Contains(rel))
            {
                // 该上级链接是配置移除后的过期托管链接，稍后先删除再建普通目录。
                absentAfterStaleRemoval = true;
                return true;
            }
            error = kind == EntryKind.Junction
                ? $"worktree 上级路径是未受管理的目录联接，拒绝穿越：{rel}"
                : $"worktree 上级路径不是普通目录：{rel}";
            return false;
        }
        return true;
    }

    private static bool TryScanManagedLinks(string root, string slotDir,
        Dictionary<string, string> managedLinks, out string error)
    {
        error = "";
        var stack = new Stack<(string Dir, string Rel)>();
        stack.Push((slotDir, ""));
        try
        {
            while (stack.Count > 0)
            {
                var (dir, relPrefix) = stack.Pop();
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    var name = Path.GetFileName(entry);
                    var rel = relPrefix.Length == 0 ? name : relPrefix + "/" + name;
                    var kind = ProbeEntry(entry, out var target, out var probeError);
                    if (probeError.Length > 0)
                    {
                        error = $"无法检查 {rel}：{probeError}";
                        return false;
                    }
                    if (kind == EntryKind.Junction)
                    {
                        if (SamePath(target, CombineSegments(root, rel.Split('/'))))
                            managedLinks[rel] = entry;
                        continue;
                    }
                    if (kind != EntryKind.Directory) continue;
                    if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".vscode", StringComparison.OrdinalIgnoreCase)) continue;
                    stack.Push((entry, rel));
                }
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        return true;
    }

    private static bool ScanPurgeTree(string root, string dir, string relPrefix,
        List<string> links, List<string> dirs, out string blocker)
    {
        blocker = "";
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            var name = Path.GetFileName(entry);
            var rel = relPrefix.Length == 0 ? name : relPrefix + "/" + name;
            var kind = ProbeEntry(entry, out var target, out _);
            if (kind == EntryKind.Junction)
            {
                if (!SamePath(target, CombineSegments(root, rel.Split('/'))))
                {
                    blocker = $"worktree 目录含非托管目录联接：{rel}";
                    return false;
                }
                links.Add(entry);
                continue;
            }
            if (kind == EntryKind.Directory)
            {
                if (!ScanPurgeTree(root, entry, rel, links, dirs, out blocker)) return false;
                dirs.Add(entry);
                continue;
            }
            blocker = $"worktree 目录含用户数据或非预期项：{rel}";
            return false;
        }
        return true;
    }

    // ─────────────────────────── 文件系统与目录联接 ───────────────────────────

    private static string CombineSegments(string root, IReadOnlyList<string> parts)
    {
        var current = root;
        for (var i = 0; i < parts.Count; i++) current = Path.Combine(current, parts[i]);
        return current;
    }

    private static string NormalizeComparable(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception)
        {
            return path.Trim().TrimEnd('\\', '/');
        }
    }

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(NormalizeComparable(left), NormalizeComparable(right), comparison);
    }

    private static EntryKind ProbeEntry(string path, out string linkTarget, out string error)
    {
        linkTarget = "";
        error = "";
        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return EntryKind.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return EntryKind.Missing;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return EntryKind.OtherReparse;
        }
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            if (OperatingSystem.IsWindows() && (attrs & FileAttributes.Directory) != 0 &&
                ReadReparseTag(path) == IOReparseTagMountPoint)
            {
                try
                {
                    var raw = new DirectoryInfo(path).LinkTarget;
                    if (string.IsNullOrEmpty(raw))
                    {
                        error = "无法读取目录联接目标";
                        return EntryKind.OtherReparse;
                    }
                    var resolved = Path.IsPathRooted(raw)
                        ? raw
                        : Path.Combine(Path.GetDirectoryName(path) ?? "", raw);
                    linkTarget = NormalizeComparable(resolved);
                    return EntryKind.Junction;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return EntryKind.OtherReparse;
                }
            }
            return EntryKind.OtherReparse;
        }
        return (attrs & FileAttributes.Directory) != 0 ? EntryKind.Directory : EntryKind.File;
    }

    private static uint ReadReparseTag(string path)
    {
        using var handle = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) return 0;
        var buffer = new byte[16384];
        if (!DeviceIoControl(handle, FsctlGetReparsePoint, IntPtr.Zero, 0, buffer,
                (uint)buffer.Length, out var returned, IntPtr.Zero) || returned < 4)
            return 0;
        return BitConverter.ToUInt32(buffer, 0);
    }

    /// <summary>删除 worktree 配置目标路径本身的非 junction 项（普通目录连同其中内容；链接只删链接本身）。</summary>
    private static void DeleteReplacedTarget(string path, EntryKind kind)
    {
        switch (kind)
        {
            case EntryKind.Directory:
                DeleteDirectoryTreeKeepingLinks(path);
                break;
            case EntryKind.File:
                DeleteFileForce(path);
                break;
            case EntryKind.OtherReparse:
                DeleteReparseEntry(path);
                break;
            default:
                throw new IOException($"目标类型不可替换：{path}");
        }
        if (ProbeEntry(path, out _, out var probeError) != EntryKind.Missing)
            throw new IOException("删除 worktree 目标后路径仍存在：" + path +
                                  (probeError.Length > 0 ? $"（{probeError}）" : ""));
    }

    private static void DeleteDirectoryTreeKeepingLinks(string dir)
    {
        var attrs = File.GetAttributes(dir);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            DeleteReparseEntry(dir);
            return;
        }
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            var entryAttrs = File.GetAttributes(entry);
            if ((entryAttrs & FileAttributes.ReparsePoint) != 0) DeleteReparseEntry(entry);
            else if ((entryAttrs & FileAttributes.Directory) != 0) DeleteDirectoryTreeKeepingLinks(entry);
            else DeleteFileForce(entry);
        }
        Directory.Delete(dir, false);
    }

    private static void DeleteFileForce(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }

    private static void DeleteReparseEntry(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.Directory) != 0)
        {
            try
            {
                Directory.Delete(path, false);
            }
            catch (Exception)
            {
                RunCmd(out _, "/d", "/c", "rmdir", path);
            }
        }
        else
        {
            DeleteFileForce(path);
        }
        if (ProbeEntry(path, out _, out _) != EntryKind.Missing)
            throw new IOException("删除 worktree 链接失败：" + path);
    }

    private static void RemoveJunction(string path)
    {
        var kind = ProbeEntry(path, out _, out var error);
        if (kind == EntryKind.Missing) return;
        if (kind != EntryKind.Junction)
            throw new IOException($"目标不是目录联接，拒绝删除：{path}" + (error.Length > 0 ? $"（{error}）" : ""));
        try
        {
            Directory.Delete(path, false);
        }
        catch (Exception)
        {
            RunCmd(out _, "/d", "/c", "rmdir", path);
        }
        if (ProbeEntry(path, out _, out _) != EntryKind.Missing)
            throw new IOException("删除目录联接后路径仍存在：" + path);
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var code = RunCmd(out var output, "/d", "/c", "mklink", "/J", linkPath, targetPath);
        if (code != 0 || ProbeEntry(linkPath, out var actual, out _) != EntryKind.Junction ||
            !SamePath(actual, targetPath))
        {
            throw new IOException($"mklink /J 失败（exit={code}）：{output}");
        }
    }

    private static int RunCmd(out string output, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new IOException("无法启动 cmd.exe");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000))
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
            throw new IOException("cmd.exe 超时");
        }
        output = (stdout.GetAwaiter().GetResult() + " " + stderr.GetAwaiter().GetResult()).Trim();
        return process.ExitCode;
    }

    private static void CreateDirectoryTracked(string path, string stopRoot, List<string> created)
    {
        var root = NormalizeComparable(stopRoot);
        var missing = new Stack<string>();
        var current = NormalizeComparable(path);
        while (current.Length > root.Length && !Directory.Exists(current))
        {
            missing.Push(current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = NormalizeComparable(parent);
        }
        while (missing.Count > 0)
        {
            var dir = missing.Pop();
            Directory.CreateDirectory(dir);
            created.Add(dir);
        }
    }

    private static void PruneEmptyParents(string start, string stopRoot)
    {
        var root = NormalizeComparable(stopRoot);
        var current = NormalizeComparable(start);
        while (current.Length > root.Length && Directory.Exists(current) && IsRealDirectory(current) &&
               IsEmptyDirectory(current))
        {
            try
            {
                Directory.Delete(current, false);
            }
            catch (Exception)
            {
                break;
            }
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = NormalizeComparable(parent);
        }
    }

    private static bool IsRealDirectory(string path)
    {
        try { return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory; }
        catch (Exception) { return false; }
    }

    private static bool IsEmptyDirectory(string path)
    {
        try { return !Directory.EnumerateFileSystemEntries(path).Any(); }
        catch (Exception) { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize, byte[] lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);
}
