using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>工作区注册表的一项：目录 + 用户可改的显示名 + 最近使用时间。</summary>
public sealed class WorkspaceEntry
{
    public string Path { get; set; } = "";

    /// <summary>自定义显示名；为空时按末级目录名显示。</summary>
    public string? DisplayName { get; set; }

    /// <summary>Unix 毫秒时间戳，列表按它倒序。</summary>
    public long LastUsedAt { get; set; }
}

/// <summary>
/// 工作区（Coax 的启动目录 <c>--cwd</c>）注册表，落在
/// <c>~/.chatacp/coax-workspaces.json</c>。旧版本的 <c>recent</c> 字符串数组在读取时
/// 自动升级为 <c>workspaces</c> 结构，首次写入前留一份 <c>.bak</c>。
/// 目录被删掉时条目保留（界面上标灰），不会静默清理用户的选择。
/// </summary>
public static class WorkspaceLauncher
{
    private const int MaxRecent = 8;

    private const int MaxWorkspaces = 24;

    private static readonly object Gate = new();

    // 注册表在内存里保一份：切工作区会走 Remember（读 + 写各占几毫秒）。
    // 进程内只有本应用写这个文件，首次读进内存后就不再回读磁盘；
    // 手工改文件要重启才生效（单实例下不存在第二个写者）。
    private static List<WorkspaceEntry>? _entries;
    private static bool _legacy;
    private static bool _corrupt;
    private static bool _loaded;
    private static bool _dirty;
    private static bool _writing;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>工作区列表落盘路径：每个执行环境独立一份（本机 <c>coax-workspaces.json</c>，SSH 目标按目标哈希分区）。</summary>
    public static string StorePath
    {
        get
        {
            var name = "coax-workspaces.json";
            if (Coax.Acp.Remote.SshRemote.Current is { IsConnected: true } remote)
            {
                var key = WorkspaceStore.ShortHash(remote.Options.Target,
                    remote.Options.Port?.ToString() ?? "",
                    remote.Options.IdentityFile ?? "");
                name = $"coax-workspaces.ssh-{key}.json";
            }
            return Path.Combine(ThemePackService.ChatAcpHome, name);
        }
    }

    /// <summary>
    /// 工作区列表：按显示名字母序（同名字回退到路径）。行序只由名字决定，
    /// 打开 / 切换工作区不会把某一行挪位置。
    /// </summary>
    public static IReadOnlyList<WorkspaceEntry> List()
    {
        lock (Gate)
        {
            var (entries, _, corrupt) = Read();
            if (corrupt) return [];
            return entries
                .OrderBy(NameOf, NameComparer)
                .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>最近工作区的路径（菜单用）；按最近使用倒序，与左栏树的字母序无关。</summary>
    public static IReadOnlyList<string> Recent()
    {
        lock (Gate)
        {
            var (entries, _, corrupt) = Read();
            if (corrupt) return [];
            return entries
                .OrderByDescending(e => e.LastUsedAt)
                .Take(MaxRecent)
                .Select(e => e.Path)
                .ToArray();
        }
    }

    /// <summary>列表排序用的显示名：自定义名优先，否则末级目录名（不查列表，避免递归）。</summary>
    public static string NameOf(WorkspaceEntry entry) =>
        string.IsNullOrWhiteSpace(entry.DisplayName)
            ? FolderName(entry.Path)
            : entry.DisplayName!;

    /// <summary>目录名：末级目录名；盘符根保留完整路径。</summary>
    private static string FolderName(string path)
    {
        var name = Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    /// <summary>字母序比较：忽略大小写、按当前区域规则（排序稳定，与点击顺序无关）。</summary>
    public static readonly StringComparer NameComparer = StringComparer.CurrentCultureIgnoreCase;

    /// <summary>把目录放到最近使用首位；不存在或不是目录的路径会被忽略。</summary>
    public static void Remember(string? directory, string? displayName = null)
    {
        var full = Normalize(directory);
        if (full is null) return;
        lock (Gate)
        {
            var (entries, _, corrupt) = Read();
            if (corrupt) return;
            var entry = entries.FirstOrDefault(e =>
                string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                entry = new WorkspaceEntry { Path = full };
                entries.Add(entry);
            }
            if (!string.IsNullOrWhiteSpace(displayName)) entry.DisplayName = displayName.Trim();
            entry.LastUsedAt = Now();
            QueueWrite();
        }
    }

    /// <summary>只改显示名，不动磁盘目录；空名回退到目录名。</summary>
    public static void Rename(string? directory, string? displayName)
    {
        var full = TryFullPath(directory);
        if (full is null) return;
        lock (Gate)
        {
            var (entries, _, corrupt) = Read();
            if (corrupt) return;
            var entry = entries.FirstOrDefault(e =>
                string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return;
            var name = displayName?.Trim();
            entry.DisplayName = string.IsNullOrWhiteSpace(name) ? null : name;
            QueueWrite();
        }
    }

    /// <summary>从列表移除（只删注册项，不动磁盘目录）。</summary>
    public static void Forget(string? directory)
    {
        var full = TryFullPath(directory);
        if (full is null) return;
        lock (Gate)
        {
            var (entries, _, corrupt) = Read();
            if (corrupt) return;
            entries.RemoveAll(e => string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase));
            QueueWrite();
        }
    }

    /// <summary>菜单里显示的工作区名：自定义名优先，否则末级目录名；盘符根目录保留完整路径。</summary>
    public static string DisplayName(string path)
    {
        var full = TryFullPath(path) ?? path;
        foreach (var entry in List())
        {
            if (!string.Equals(entry.Path, full, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(entry.DisplayName)) return entry.DisplayName!;
            break;
        }

        return FolderName(full);
    }

    /// <summary>规范化成存在的绝对目录；空串、坏路径、文件都返回 null。</summary>
    public static string? Normalize(string? directory)
    {
        var full = TryFullPath(directory);
        if (full is null) return null;
        return RemoteFs.IsRemote ? (RemoteFs.DirectoryExists(full) ? full : null) : (Directory.Exists(full) ? full : null);
    }

    private static string? TryFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            // TrimEndingDirectorySeparator 保留盘符根（D:\），普通目录去掉末尾分隔符。
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch
        {
            return null;
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// 宽进：新结构、旧 <c>recent</c> 数组都能读；解析失败时返回 corrupt，
    /// 调用方按空注册表运行并保留原文件，不做覆盖写入。内存命中后不再碰磁盘。
    /// </summary>
    private static (List<WorkspaceEntry> Entries, bool Legacy, bool Corrupt) Read()
    {
        lock (Gate)
        {
            if (_loaded) return (_entries!, _legacy, _corrupt);
            var (entries, legacy, corrupt) = ReadFromDisk();
            _entries = entries;
            _legacy = legacy;
            _corrupt = corrupt;
            _loaded = true;
            return (entries, legacy, corrupt);
        }
    }

    private static (List<WorkspaceEntry> Entries, bool Legacy, bool Corrupt) ReadFromDisk()
    {
        try
        {
            if (!File.Exists(StorePath)) return ([], false, false);
            var text = File.ReadAllText(StorePath);
            if (string.IsNullOrWhiteSpace(text)) return ([], false, true);
            if (JsonNode.Parse(text) is not JsonObject root) return ([], false, true);

            if (root["workspaces"] is JsonArray array)
            {
                var entries = new List<WorkspaceEntry>();
                foreach (var item in array)
                {
                    if (item is not JsonObject obj) continue;
                    var path = TryFullPath(StrOf(obj, "path"));
                    if (path is null) continue;
                    var name = StrOf(obj, "displayName");
                    var used = obj["lastUsedAt"] is JsonValue usedValue &&
                               usedValue.TryGetValue<long>(out var stamp)
                        ? stamp
                        : 0;
                    entries.Add(new WorkspaceEntry
                    {
                        Path = path,
                        DisplayName = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
                        LastUsedAt = used,
                    });
                }
                return (entries, false, false);
            }

            if (root["recent"] is JsonArray recent)
            {
                var stamp = Now();
                var entries = recent
                    .Select(node => node is JsonValue value && value.TryGetValue<string>(out var path)
                        ? TryFullPath(path)
                        : null)
                    .OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select((path, index) => new WorkspaceEntry { Path = path, LastUsedAt = stamp - index })
                    .ToList();
                return (entries, true, false);
            }

            return ([], false, false);
        }
        catch
        {
            // 坏文件只影响工作区列表；保留原文件供排查，用户下次改动前不会覆盖它。
            return ([], false, true);
        }
    }

    /// <summary>窄出：tmp + rename 原子替换；旧结构首次写入前留 <c>.bak</c>。</summary>
    private static void Write(List<WorkspaceEntry> entries, bool legacy)
    {
        try
        {
            var parent = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            // 只在第一次把旧结构升上来前留档：进程内后续每次写都会带 legacy 标记，
            // 无脑覆盖会把真正的旧档换成已经升级过的新档。
            if (legacy && File.Exists(StorePath) && !File.Exists(StorePath + ".bak"))
            {
                File.Copy(StorePath, StorePath + ".bak", overwrite: true);
            }

            var workspaces = new JsonArray();
            foreach (var entry in entries
                         .OrderByDescending(e => e.LastUsedAt)
                         .Take(MaxWorkspaces))
            {
                workspaces.AddNode((JsonNode)new JsonObject
                {
                    ["path"] = entry.Path,
                    ["displayName"] = string.IsNullOrWhiteSpace(entry.DisplayName)
                        ? null
                        : entry.DisplayName,
                    ["lastUsedAt"] = entry.LastUsedAt,
                });
            }

            var root = new JsonObject
            {
                ["version"] = 1,
                ["workspaces"] = workspaces,
            };
            var tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString(Json));
            File.Move(tmp, StorePath, overwrite: true);
        }
        catch
        {
            // 配置目录不可写时仍可打开工作区，只是不记历史。
        }
    }

    /// <summary>
    /// 写盘排到线程池：注册表每次切换都会改 <c>lastUsedAt</c>，同步读 + tmp/rename
    /// 会在切换路径上吃掉近 10 ms。内存里的列表就是当前真值，重复请求合并成一次写。
    /// </summary>
    private static void QueueWrite()
    {
        _dirty = true;
        if (_writing) return;
        _writing = true;
        _ = Task.Run(DrainWrites);
    }

    private static void DrainWrites()
    {
        while (true)
        {
            List<WorkspaceEntry> snapshot;
            bool legacy;
            lock (Gate)
            {
                if (!_dirty)
                {
                    _writing = false;
                    return;
                }
                _dirty = false;
                legacy = _legacy;
                snapshot = _entries is null
                    ? []
                    : _entries.Select(e => new WorkspaceEntry
                    {
                        Path = e.Path,
                        DisplayName = e.DisplayName,
                        LastUsedAt = e.LastUsedAt,
                    }).ToList();
            }
            Write(snapshot, legacy);
        }
    }

    private static string? StrOf(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>
    /// 在新窗口打开工作区：复用当前安装位置与 agent 配置，只换 <c>--cwd</c>。
    /// 主窗口现在走进程内切换，这里保留给外部调用方。
    /// </summary>
    public static bool TryOpenNewWindow(string directory, out string? error)
    {
        error = null;
        var full = Normalize(directory);
        if (full is null)
        {
            error = "目录不存在：" + directory;
            return false;
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            error = "取不到当前进程路径";
            return false;
        }

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = full,
                UseShellExecute = false,
            };

            // 开发期可能以 `dotnet Coax.Desktop.dll` 启动：先补回入口程序集再传参数。
            if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                var entry = Path.Combine(AppContext.BaseDirectory,
                    (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "Coax.Desktop") + ".dll");
                if (string.IsNullOrEmpty(entry))
                {
                    error = "取不到入口程序集";
                    return false;
                }
                start.ArgumentList.Add(entry);
            }

            start.ArgumentList.Add("--cwd");
            start.ArgumentList.Add(full);
            if (Program.UseMockAgent) start.ArgumentList.Add("--mock");
            if (Program.AgentPath is { Length: > 0 } agentPath)
            {
                start.ArgumentList.Add("--agent-path");
                start.ArgumentList.Add(agentPath);
            }
            if (Program.AgentId is { Length: > 0 } agentId)
            {
                start.ArgumentList.Add("--agent");
                start.ArgumentList.Add(agentId);
            }

            Process.Start(start);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
