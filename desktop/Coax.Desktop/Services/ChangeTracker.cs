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

    [ObservableProperty]
    private ChangeStatus _status = ChangeStatus.Pending;

    [ObservableProperty]
    private string? _note;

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
/// Keep/Undo 台账：把反向写桥的每次落盘记成一条待审记录。
/// Keep = 接受写盘（快照基线已在写管线内更新）；Undo = 恢复写前内容。
/// </summary>
public sealed class ChangeTracker
{
    private readonly string _cwd;
    private readonly FsSnapshotStore _snapshots;

    public ChangeTracker(string cwd, FsSnapshotStore snapshots)
    {
        _cwd = cwd;
        _snapshots = snapshots;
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
        entry.Status = ChangeStatus.Kept;
        entry.Note = "已保留";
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
