using System.Text.Json;
using System.Text.Json.Serialization;
using Coax.Desktop.Services.Persistence;

namespace Coax.Desktop.Services;

/// <summary>一条终端页签的可恢复文本。</summary>
public sealed class TerminalRestoreEntry
{
    /// <summary>页签稳定 id（布局清单里同一个值）；旧存档为空，恢复时按位置回退。</summary>
    public string? Id { get; set; }

    /// <summary>存档时的页签标题（诊断用；标题可能被 shell 改写）。</summary>
    public string? Title { get; set; }

    /// <summary>最近若干行纯文本（不含 ANSI）。</summary>
    public List<string>? Lines { get; set; }
}

/// <summary>文本恢复清单：工作区 → 每条终端页签的最近输出。</summary>
public sealed class TerminalRestoreState
{
    public Dictionary<string, List<TerminalRestoreEntry>>? Workspaces { get; set; }

    /// <summary>写盘代数（B1-4）：每次原子写回自增，用于锁内读改写校验。</summary>
    public long Rev { get; set; }
}

/// <summary>
/// 终端文本恢复（R6 的文本一半）：退出 / 切走工作区时把每条终端页签的最后 200 行落到
/// <c>~/.chatacp/coax-terminal-restore.json</c>，下次启动按页签位置回填到滚动区。
/// 与布局清单分文件：输出体量与写入时机都和 <c>coax-layout.json</c> 不同，
/// 不让它拖慢布局的原子写。PTY 与进程状态不恢复（revive 属独立 pty host）。
/// </summary>
public static class TerminalRestoreStore
{
    /// <summary>每条页签保留的文本行数上限。</summary>
    public const int MaxLines = 200;

    /// <summary>单条页签的文本字节上限（超出从头部丢，保留最近的输出）。</summary>
    private const int MaxBytesPerTab = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static string StorePath => Path.Combine(ThemePackService.ChatAcpHome, "coax-terminal-restore.json");

    /// <summary>读取某工作区第 <paramref name="index"/> 条终端页签的恢复文本（没有则空）。</summary>
    public static IReadOnlyList<string> Load(string? workspace, int index)
    {
        if (index < 0) return [];
        var all = LoadAll(workspace);
        return index < all.Count && all[index] is { } lines ? lines : [];
    }

    /// <summary>读取某工作区的全部页签文本（启动恢复时一次读盘，避免逐页签重复解析）。</summary>
    public static IReadOnlyList<IReadOnlyList<string>> LoadAll(string? workspace)
    {
        var entries = LoadEntries(workspace);
        var result = new List<IReadOnlyList<string>>(entries.Count);
        foreach (var entry in entries)
            result.Add(entry.Lines is { Count: > 0 } lines ? lines : []);
        return result;
    }

    private static TerminalRestoreState Parse(string text) =>
        JsonSerializer.Deserialize(text, TerminalRestoreJsonContext.Default.TerminalRestoreState)
        ?? throw new JsonException("terminal restore root is null");

    private static long GetRev(TerminalRestoreState state) => state.Rev;

    private static string Serialize(TerminalRestoreState state, long rev)
    {
        state.Rev = rev;
        return JsonSerializer.Serialize(state, TerminalRestoreJsonContext.Default.TerminalRestoreState);
    }

    private static void Log(string message) => System.Diagnostics.Trace.WriteLine(message);

    /// <summary>读取某工作区的原始条目（含 id，供按 id 匹配）。</summary>
    public static List<TerminalRestoreEntry> LoadEntries(string? workspace)
    {
        var key = LayoutStore.WorkspaceKey(workspace);
        var loaded = PersistStore.Load(StorePath, Parse, static () => new TerminalRestoreState(), Log);
        if (loaded.Status != PersistLoadStatus.Ok) return [];
        var workspaces = Canonical(loaded.Value);
        return workspaces.TryGetValue(key, out var entries) && entries is not null
            ? entries
            : [];
    }

    /// <summary>
    /// 取一条页签的恢复文本：id 非空且存档里存在同 id 条目时按 id 匹配，
    /// 否则按位置（旧存档）。这样关掉中间页签后其余页签的文本不会前移。
    /// </summary>
    public static IReadOnlyList<string> LoadFor(string? workspace, string? id, int index)
    {
        var entries = LoadEntries(workspace);
        if (entries.Count == 0) return [];
        if (!string.IsNullOrEmpty(id))
        {
            foreach (var entry in entries)
            {
                if (entry?.Id is { Length: > 0 } stored &&
                    string.Equals(stored, id, StringComparison.Ordinal))
                    return entry.Lines is { Count: > 0 } lines ? lines : [];
            }
        }
        if (index < 0 || index >= entries.Count || entries[index] is not { } legacyEntry ||
            legacyEntry.Lines is not { Count: > 0 })
            return [];
        return ClaimLegacyId(workspace, id, index, legacyEntry);
    }

    /// <summary>
    /// 旧存档没有 id：按位置取到文本后立刻把当前页签 id 写回存档（一次性迁移）。
    /// 之前只是读时回退，关掉中间页签后下一次启动仍会按位置错配。
    /// </summary>
    private static IReadOnlyList<string> ClaimLegacyId(string? workspace, string? id, int index,
        TerminalRestoreEntry entry)
    {
        if (!string.IsNullOrEmpty(id) && string.IsNullOrEmpty(entry.Id))
        {
            entry.Id = id;
            try
            {
                var key = LayoutStore.WorkspaceKey(workspace);
                PersistStore.Mutate(StorePath, Parse, static () => new TerminalRestoreState(), state =>
                {
                    var workspaces = Canonical(state);
                    if (workspaces.TryGetValue(key, out var rows) && index < rows.Count &&
                        rows[index] is { } row && string.IsNullOrEmpty(row.Id))
                    {
                        row.Id = id;
                        state.Workspaces = workspaces;
                    }
                    return state;
                }, Serialize, GetRev, log: Log);
            }
            catch (Exception ex)
            {
                // 迁移失败只影响下一次按位置回退，不影响本次恢复；记录原因不再静默。
                System.Diagnostics.Trace.WriteLine($"[terminal-restore] 旧 id 迁移写盘失败：{ex.Message}");
            }
        }
        return entry.Lines is { Count: > 0 } lines ? lines : [];
    }

    /// <summary>
    /// 写回某工作区的全部终端页签文本。空文本的页签沿用上一次存档（页签没被打开过时，
    /// 不该把它上一轮的内容抹掉）。只保留当前工作区条目之外的旧数据。
    /// </summary>
    public static void Save(string? workspace, IReadOnlyList<(string Title, IReadOnlyList<string> Lines)> tabs,
        TimeSpan? lockTimeout = null)
    {
        var tagged = new List<(string? Id, string Title, IReadOnlyList<string> Lines)>(tabs.Count);
        foreach (var (title, lines) in tabs) tagged.Add((null, title, lines));
        Save(workspace, tagged, lockTimeout);
    }

    /// <summary>
    /// 带稳定 id 的写回（R6）：关掉中间页签后，剩余页签的文本仍按 id 对应。
    /// </summary>
    public static void Save(string? workspace,
        IReadOnlyList<(string? Id, string Title, IReadOnlyList<string> Lines)> tabs,
        TimeSpan? lockTimeout = null)
    {
        var key = LayoutStore.WorkspaceKey(workspace);
        try
        {
            PersistStore.Mutate(StorePath, Parse, static () => new TerminalRestoreState(), state =>
            {
                state.Workspaces ??= new Dictionary<string, List<TerminalRestoreEntry>>(StringComparer.OrdinalIgnoreCase);
                var workspaces = Canonical(state);
                var existing = workspaces.TryGetValue(key, out var old) ? old : null;

                var entries = new List<TerminalRestoreEntry>(tabs.Count);
                for (var i = 0; i < tabs.Count; i++)
                {
                    var (id, title, lines) = tabs[i];
                    var kept = Trim(lines);
                    if (kept.Count == 0 && existing is not null && CarryOver(existing, id, i) is { } carried)
                    {
                        entries.Add(carried);
                        continue;
                    }
                    entries.Add(new TerminalRestoreEntry
                    {
                        Id = string.IsNullOrWhiteSpace(id) ? null : id,
                        Title = title,
                        Lines = kept.Count == 0 ? null : kept,
                    });
                }
                workspaces[key] = entries;
                state.Workspaces = workspaces;
                return state;
            }, Serialize, GetRev, log: Log, lockTimeout: lockTimeout);
        }
        catch (Exception ex)
        {
            // 配置目录不可写时恢复不持久化，运行不受影响；记录原因不再静默。
            System.Diagnostics.Trace.WriteLine($"[terminal-restore] 写盘失败：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>空文本页签沿用旧存档：优先同 id，其次同位置（旧存档没有 id）。</summary>
    private static TerminalRestoreEntry? CarryOver(List<TerminalRestoreEntry> existing, string? id, int index)
    {
        if (!string.IsNullOrEmpty(id))
        {
            foreach (var entry in existing)
            {
                if (entry?.Id is { Length: > 0 } stored && string.Equals(stored, id, StringComparison.Ordinal))
                    return entry;
            }
        }
        var carried = index < existing.Count ? existing[index] : null;
        // 旧存档没有 id：沿用内容时顺手补上当前页签 id，下一次按 id 匹配。
        if (carried is not null && string.IsNullOrEmpty(carried.Id) && !string.IsNullOrEmpty(id))
            carried.Id = id;
        return carried;
    }

    /// <summary>读回的工作区字典按路径大小写不敏感重建（JSON 不保留比较器）。</summary>
    private static Dictionary<string, List<TerminalRestoreEntry>> Canonical(TerminalRestoreState? state)
    {
        var map = new Dictionary<string, List<TerminalRestoreEntry>>(StringComparer.OrdinalIgnoreCase);
        if (state?.Workspaces is null) return map;
        foreach (var (raw, entries) in state.Workspaces)
        {
            if (entries is null) continue;
            map[LayoutStore.WorkspaceKey(raw)] = entries;
        }
        return map;
    }

    /// <summary>行数与字节数双重上限，超了从头部丢（保留最近的输出）。</summary>
    private static List<string> Trim(IReadOnlyList<string> lines)
    {
        var start = Math.Max(0, lines.Count - MaxLines);
        var kept = new List<string>(Math.Min(lines.Count, MaxLines));
        var bytes = 0;
        for (var i = start; i < lines.Count; i++)
        {
            var line = lines[i].Replace('\r', ' ').TrimEnd();
            if (line.Length > 2000) line = line[..2000];
            var cost = line.Length * 2 + 2;
            if (bytes + cost > MaxBytesPerTab) break;
            bytes += cost;
            kept.Add(line);
        }
        // 头部可能是上一次会话遗留的旧输出：去掉开头的空行，恢复时更干净。
        var first = 0;
        while (first < kept.Count && kept[first].Length == 0) first++;
        return first == 0 ? kept : kept.GetRange(first, kept.Count - first);
    }
}
