using System.Collections.ObjectModel;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.Services;

public enum ChangeStatus
{
    Pending,
    Kept,
    Undone,
    Failed,
}

/// <summary>变更条的一行（对齐 ChatACP <c>.change-row</c>：文件徽章 + 路径 + ±行数 + 操作）。</summary>
public partial class ChangeEntry : ObservableObject
{
    private readonly string? _before;

    public ChangeEntry(string absolutePath, string? before, string after)
    {
        Path = absolutePath;
        _before = before;
        After = after;
        var diff = TextDiff.Compute(before, after);
        Added = diff.Added;
        Removed = diff.Removed;
        DiffLines = BuildLines(diff);

        var hunks = new List<HunkRow>();
        for (var i = 0; i < diff.Hunks.Count && i < diff.HunkSpans.Count; i++)
        {
            var span = diff.HunkSpans[i];
            var lines = diff.Hunks[i].Select(line => new DiffLine(
                line.Type, line.Type switch { "add" => "+", "del" => "-", _ => " " } + line.Text)).ToList();
            hunks.Add(new HunkRow(i, $"@@ -{span.OldStart},{span.OldCount} +{span.NewStart},{span.NewCount} @@",
                lines, span));
        }
        Hunks = hunks;
    }

    /// <summary>把本文件的旧/新内容按行拆开（与 TextDiff 的切分口径一致）。</summary>
    public static List<string> SplitLines(string text)
    {
        var list = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            list.Add(text[start..i].TrimEnd('\r'));
            start = i + 1;
        }
        if (start < text.Length || text.Length == 0) list.Add(text[start..]);
        return list;
    }

    public string Path { get; }

    public string After { get; }

    public string FileName => System.IO.Path.GetFileName(Path);

    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";

    public bool IsNew => _before is null;

    public string Badge => IsNew ? "NEW" : "MOD";

    public int Added { get; }

    public int Removed { get; }

    public string DeltaText => $"+{Added} -{Removed}";

    public IReadOnlyList<DiffLine> DiffLines { get; }

    /// <summary>hunk 级视图（Stage / Unstage / Revert 的操作单元）。</summary>
    public IReadOnlyList<HunkRow> Hunks { get; }

    [ObservableProperty]
    private ChangeStatus _status = ChangeStatus.Pending;

    [ObservableProperty]
    private string? _note;

    /// <summary>Diff 面板里是否选中（文件列表高亮）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    public bool IsPending => Status == ChangeStatus.Pending;

    partial void OnStatusChanged(ChangeStatus value) => OnPropertyChanged(nameof(IsPending));

    /// <summary>撤销：新文件删除，已有文件写回写前内容（走 Core 写管线，保 EOL/BOM）。</summary>
    public string? BeforeText => _before;

    private static IReadOnlyList<DiffLine> BuildLines(TextDiff.Result diff)
    {
        var lines = new List<DiffLine>();
        foreach (var hunk in diff.Hunks)
        {
            if (lines.Count > 0) lines.Add(new DiffLine("gap", "⋯"));
            foreach (var line in hunk)
            {
                var prefix = line.Type switch { "add" => "+", "del" => "-", _ => " " };
                lines.Add(new DiffLine(line.Type, prefix + line.Text));
            }
        }
        if (lines.Count == 0) lines.Add(new DiffLine("ctx", "(内容无行级差异)"));
        return lines;
    }
}

public sealed record DiffLine(string Kind, string Text)
{
    public bool IsAdd => Kind == "add";
    public bool IsDel => Kind == "del";
    public bool IsGap => Kind == "gap";
}

/// <summary>
/// 一个 diff hunk：头部范围 + 行 + 行级操作状态。
/// Stage/Unstage 只改审核标记（本地文件已落盘）；Revert 把这一块改回写前内容。
/// </summary>
public sealed partial class HunkRow : ObservableObject
{
    public HunkRow(int index, string header, IReadOnlyList<DiffLine> lines, TextDiff.HunkSpan span)
    {
        Index = index;
        Header = header;
        Lines = lines;
        Span = span;
    }

    public int Index { get; }

    public string Header { get; }

    public IReadOnlyList<DiffLine> Lines { get; }

    public TextDiff.HunkSpan Span { get; }

    [ObservableProperty]
    private bool _isStaged;

    [ObservableProperty]
    private bool _isReverted;

    public string StatusText => IsReverted ? "已还原" : IsStaged ? "已接受" : "";

    public bool HasStatus => StatusText.Length > 0;

    partial void OnIsStagedChanged(bool value) => NotifyStatus();

    partial void OnIsRevertedChanged(bool value) => NotifyStatus();

    private void NotifyStatus()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
    }
}

/// <summary>
/// Keep/Undo 台账：把反向写桥的每次落盘记成一条待审记录。
/// Keep = 接受写盘（快照基线已在写管线内更新）；Undo = 恢复写前内容。
/// </summary>
public sealed class ChangeTracker
{
    private readonly string _cwd;
    private readonly FsSnapshotStore _snapshots;
    private readonly MemoryStore? _memory;

    public ChangeTracker(string cwd, FsSnapshotStore snapshots, MemoryStore? memory = null)
    {
        _cwd = cwd;
        _snapshots = snapshots;
        _memory = memory;
    }

    public ObservableCollection<ChangeEntry> Entries { get; } = [];

    public int PendingCount => Entries.Count(e => e.Status == ChangeStatus.Pending);

    public event Action<ChangeEntry, string>? Resolved;

    public ChangeEntry Record(GrokFileWriteEvent e)
    {
        // 同一文件多次写入合并成一条：保留最早的写前内容，Undo 才能一步回到本轮起点。
        var existing = Entries.LastOrDefault(x => string.Equals(x.Path, e.AbsolutePath, StringComparison.OrdinalIgnoreCase)
                                                  && x.Status == ChangeStatus.Pending);
        if (existing is not null)
        {
            var merged = new ChangeEntry(existing.Path, existing.BeforeText, e.After);
            var index = Entries.IndexOf(existing);
            Entries[index] = merged;
            return merged;
        }

        var entry = new ChangeEntry(e.AbsolutePath, e.Before, e.After);
        Entries.Add(entry);
        return entry;
    }

    public async Task KeepAsync(ChangeEntry entry)
    {
        // 重复点击「保留」不再重复写决策记忆。
        if (entry.Status == ChangeStatus.Kept) return;
        entry.Status = ChangeStatus.Kept;
        entry.Note = "已保留";

        // E3：保留即一次决策，写进宿主记忆（host_context 的 memory_checkpoint），
        // 后续 memory_search 能查到“这个改动被保留过”，无需重复确认。
        var summary = $"保留改动 {entry.FileName}（+{entry.Added} -{entry.Removed}）";
        if (_memory is not null && !_memory.All().Any(m => string.Equals(m.Summary, summary, StringComparison.Ordinal)))
        {
            _memory.Append(summary, "primary", [], []);
        }

        await Task.CompletedTask.ConfigureAwait(false);
        Resolved?.Invoke(entry, $"保留改动 {entry.FileName}（+{entry.Added} -{entry.Removed}）");
    }

    public async Task UndoAsync(ChangeEntry entry)
    {
        try
        {
            if (entry.BeforeText is null)
            {
                if (File.Exists(entry.Path)) File.Delete(entry.Path);
            }
            else
            {
                await WritePipeline.WriteAsync(new WritePipelineRequest
                {
                    WorkspaceId = "primary",
                    Duty = "developer",
                    WorkspaceRoots = [_cwd],
                    Cwd = _cwd,
                    Role = "hub",
                    FilePath = entry.Path,
                    Content = entry.BeforeText,
                    SnapshotStore = _snapshots,
                    // Undo 是用户显式操作，必须绕过 stale-write 守卫，否则回滚会被自己的守卫挡住。
                    GuardEnabled = false,
                    PreserveEol = true,
                    DirtyFilePolicy = "off",
                }).ConfigureAwait(false);
            }

            entry.Status = ChangeStatus.Undone;
            entry.Note = "已撤销";
            Resolved?.Invoke(entry, $"撤销改动 {entry.FileName}");
        }
        catch (Exception ex)
        {
            entry.Status = ChangeStatus.Failed;
            entry.Note = "撤销失败: " + ex.Message;
            Resolved?.Invoke(entry, $"撤销 {entry.FileName} 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// hunk 级还原：用写前内容的对应行替换这一块的新内容，其余块保持现状。
    /// 成功后用新内容重建台账条目（返回新条目，供 UI 重新绑定）。
    /// </summary>
    public async Task<ChangeEntry?> RevertHunkAsync(ChangeEntry entry, HunkRow hunk)
    {
        if (entry.Status != ChangeStatus.Pending || hunk.IsReverted) return entry;
        try
        {
            var before = ChangeEntry.SplitLines(entry.BeforeText ?? "");
            var after = ChangeEntry.SplitLines(entry.After);
            var span = hunk.Span;

            var oldStart = Math.Clamp(span.OldStart - 1, 0, before.Count);
            var oldEnd = Math.Clamp(oldStart + span.OldCount, oldStart, before.Count);
            var newStart = Math.Clamp(span.NewStart - 1, 0, after.Count);
            var newEnd = Math.Clamp(newStart + span.NewCount, newStart, after.Count);

            var updated = new List<string>(after.Count + span.OldCount);
            updated.AddRange(after.Take(newStart));
            updated.AddRange(before.Skip(oldStart).Take(oldEnd - oldStart));
            updated.AddRange(after.Skip(newEnd));
            var text = string.Join("\n", updated);

            await WritePipeline.WriteAsync(new WritePipelineRequest
            {
                WorkspaceId = "primary",
                Duty = "developer",
                WorkspaceRoots = [_cwd],
                Cwd = _cwd,
                Role = "hub",
                FilePath = entry.Path,
                Content = text,
                SnapshotStore = _snapshots,
                GuardEnabled = false,
                PreserveEol = true,
                DirtyFilePolicy = "off",
            }).ConfigureAwait(false);

            hunk.IsReverted = true;
            var fresh = new ChangeEntry(entry.Path, entry.BeforeText, text);
            if (fresh.Added == 0 && fresh.Removed == 0)
            {
                fresh.Status = ChangeStatus.Undone;
                fresh.Note = "已完整还原";
            }
            var index = Entries.IndexOf(entry);
            if (index >= 0) Entries[index] = fresh;
            Resolved?.Invoke(fresh, $"还原 hunk {hunk.Header}（{entry.FileName}）");
            return fresh;
        }
        catch (Exception ex)
        {
            entry.Note = "hunk 还原失败: " + ex.Message;
            Resolved?.Invoke(entry, $"还原 {entry.FileName} 的 hunk 失败: {ex.Message}");
            return entry;
        }
    }

    public async Task KeepAllAsync()
    {
        foreach (var entry in Entries.Where(e => e.Status == ChangeStatus.Pending).ToList())
        {
            await KeepAsync(entry).ConfigureAwait(false);
        }
    }

    public async Task UndoAllAsync()
    {
        foreach (var entry in Entries.Where(e => e.Status == ChangeStatus.Pending).ToList())
        {
            await UndoAsync(entry).ConfigureAwait(false);
        }
    }

    /// <summary>已处理的记录移出待审区（与 ChatACP 的变更条一致：审核完即消失）。</summary>
    public void PruneResolved()
    {
        foreach (var entry in Entries.Where(e => e.Status != ChangeStatus.Pending).ToList())
        {
            Entries.Remove(entry);
        }
    }
}
