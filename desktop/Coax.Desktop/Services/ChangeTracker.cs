using System.Collections.ObjectModel;
using ChatACP.WorkerServer.Core;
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

    /// <summary>磁盘内容在写入后又被改过：回滚未执行，等待人工确认。</summary>
    Conflict,
}

/// <summary>变更条的一行（对齐 ChatACP <c>.change-row</c>：文件徽章 + 路径 + ±行数 + 操作）。</summary>
public partial class ChangeEntry : ObservableObject
{
    private string? _before;
    private int _added;
    private int _removed;
    private bool _statsReady;
    private bool _diffReady = true;
    private IReadOnlyList<DiffLine> _diffLines = [];
    private IReadOnlyList<HunkRow> _hunks = [];

    public ChangeEntry(string absolutePath, string? before, string after)
    {
        Path = absolutePath;
        Apply(Compute(before, after));
    }

    /// <summary>
    /// 源代码管理列表的占位行：先用 git status 的记录建行（列表立即可见），每行内容与 diff
    /// 在点开该文件时才生成。扫描期把每个变更文件都 diff 一遍（最多 120 条 × 2 MB 的 LCS）
    /// 会把 CPU 与 GC 打满，是面板「卡死」的来源。
    /// </summary>
    private ChangeEntry(string absolutePath, string gitCode, string gitFolder, string gitPath)
    {
        Path = absolutePath;
        GitCode = gitCode;
        GitFolder = gitFolder;
        GitPath = gitPath;
        _diffReady = false;
    }

    public static ChangeEntry Pending(string absolutePath, string gitCode, string gitFolder, string gitPath) =>
        new(absolutePath, gitCode, gitFolder, gitPath);

    /// <summary>在后台算好的 diff 结果：内容、± 计数与 Diff 面板的两种行视图。</summary>
    public sealed record DiffPayload(
        string? Before, string After, int Added, int Removed,
        IReadOnlyList<DiffLine> Lines, IReadOnlyList<HunkRow> Hunks);

    public static DiffPayload Compute(string? before, string after)
    {
        var diff = TextDiff.Compute(before, after);
        var hunks = new List<HunkRow>();
        for (var i = 0; i < diff.Hunks.Count && i < diff.HunkSpans.Count; i++)
        {
            var span = diff.HunkSpans[i];
            var lines = diff.Hunks[i].Select(line => new DiffLine(
                line.Type, line.Type switch { "add" => "+", "del" => "-", _ => " " } + line.Text)).ToList();
            hunks.Add(new HunkRow(i, $"@@ -{span.OldStart},{span.OldCount} +{span.NewStart},{span.NewCount} @@",
                lines, span));
        }
        return new DiffPayload(before, after, diff.Added, diff.Removed, BuildLines(diff), hunks);
    }

    /// <summary>应用一份 diff（在 UI 线程调用）：占位行的 ± 计数与 Diff 面板内容一起就位。</summary>
    public void Apply(DiffPayload payload)
    {
        _before = payload.Before;
        After = payload.After;
        _added = payload.Added;
        _removed = payload.Removed;
        _statsReady = true;
        _diffLines = payload.Lines;
        _hunks = payload.Hunks;
        _diffReady = true;
        Note = null;
        OnPropertyChanged(nameof(DiffReady));
        OnPropertyChanged(nameof(Added));
        OnPropertyChanged(nameof(Removed));
        OnPropertyChanged(nameof(DeltaText));
        OnPropertyChanged(nameof(DiffLines));
        OnPropertyChanged(nameof(Hunks));
        OnPropertyChanged(nameof(IsNew));
        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(DisplayBadge));
    }

    /// <summary>扫描期从 <c>git diff HEAD --numstat</c> 拿到的 ± 计数（不读文件内容）。</summary>
    public void ApplyStat(int added, int removed)
    {
        _added = added;
        _removed = removed;
        _statsReady = true;
        OnPropertyChanged(nameof(Added));
        OnPropertyChanged(nameof(Removed));
        OnPropertyChanged(nameof(DeltaText));
    }

    /// <summary>diff 无法生成（二进制 / 超大 / 读盘失败）：Diff 面板只留一条说明。</summary>
    public void MarkDiffUnavailable(string note)
    {
        _diffReady = true;
        _diffLines = [new DiffLine("ctx", note)];
        _hunks = [];
        Note = note;
        OnPropertyChanged(nameof(DiffReady));
        OnPropertyChanged(nameof(DiffLines));
        OnPropertyChanged(nameof(Hunks));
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

    public string After { get; private set; } = "";

    public string FileName => System.IO.Path.GetFileName(Path);

    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";

    /// <summary>git 状态码（porcelain XY；空 = 来自 agent 写入台账，没有 git 状态）。</summary>
    public string GitCode { get; init; } = "";

    /// <summary>相对仓库根的路径（/ 分隔；源代码管理树按它分层）。</summary>
    public string GitPath { get; init; } = "";

    /// <summary>相对仓库根的目录（源代码管理列表的第二行）；空 = 仓库根。</summary>
    public string GitFolder { get; init; } = "";

    /// <summary>文件夹行显示哪条相对路径：git 条目用 GitPath，台账条目退回绝对路径。</summary>
    public string DisplayPath => GitPath.Length > 0 ? GitPath : Path;

    /// <summary>源代码管理列表的状态字母：U 未跟踪 / A 新增 / D 删除 / M 修改。</summary>
    public string GitLetter => GitCode switch
    {
        "" => IsNew ? "A" : "M",
        "??" => "U",
        _ when GitCode.Contains('D') => "D",
        _ when GitCode.Contains('A') => "A",
        _ => "M",
    };

    public bool GitIsNew => GitLetter is "U" or "A";

    public bool GitIsDeleted => GitLetter == "D";

    public bool GitIsModified => GitLetter == "M";

    /// <summary>Diff 左栏 / 源代码管理列表共用的徽标：git 条目用状态字母，台账条目用 NEW / MOD。</summary>
    public string DisplayBadge => GitCode.Length > 0 ? GitLetter : Badge;

    /// <summary>源代码管理列表第二行：相对目录，仓库根目录显示成 <c>./</c>。</summary>
    public string GitFolderText => GitFolder.Length == 0 ? "./" : GitFolder + "/";

    public bool IsNew => GitCode.Length > 0 ? GitLetter is "U" or "A" : _before is null;

    public string Badge => IsNew ? "NEW" : "MOD";

    public int Added => _added;

    public int Removed => _removed;

    /// <summary>计数是否已知（numstat 或完整 diff 已到）。未知时不显示 ± 文本。</summary>
    public bool StatsReady => _statsReady;

    public string DeltaText => _statsReady ? $"+{_added} -{_removed}" : "";

    public bool DiffReady => _diffReady;

    public IReadOnlyList<DiffLine> DiffLines => _diffLines;

    /// <summary>hunk 级视图（Stage / Unstage / Revert 的操作单元）。</summary>
    public IReadOnlyList<HunkRow> Hunks => _hunks;

    [ObservableProperty]
    private ChangeStatus _status = ChangeStatus.Pending;

    [ObservableProperty]
    private string? _note;

    /// <summary>审核结论 / 冲突原因是否可显示（变更条与 diff 导航共用）。</summary>
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);

    partial void OnNoteChanged(string? value) => OnPropertyChanged(nameof(HasNote));

    /// <summary>Diff 面板里是否选中（文件列表高亮）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    public bool IsPending => Status == ChangeStatus.Pending;

    partial void OnStatusChanged(ChangeStatus value) => OnPropertyChanged(nameof(IsPending));

    /// <summary>撤销：新文件删除，已有文件写回写前内容（走 Core 写管线，保 EOL/BOM）。</summary>
    public string? BeforeText => _before;

    /// <summary>
    /// 台账基线里已经吸收了外部修改（hunk 还原时把磁盘现值带回了整份文件）。
    /// 这种条目不再允许整文件撤销：写回写前内容会覆盖那些不属于本次写入的修改。
    /// </summary>
    public bool ExternalEditsAbsorbed { get; init; }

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
/// 接受 / 取消接受只改审核标记（本地文件已落盘，不触碰 Git index）；
/// 还原把这一块改回写前内容（只动这一块，检查磁盘上的当前位置是否仍是这一块的写入结果）。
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
    private bool _isAccepted;

    [ObservableProperty]
    private bool _isReverted;

    /// <summary>还原失败原因（磁盘内容已变 / 位置已变），显示在 hunk 行下方。</summary>
    [ObservableProperty]
    private string? _note;

    public string StatusText => IsReverted ? "已还原" : Note ?? (IsAccepted ? "已接受" : "");

    public bool HasStatus => StatusText.Length > 0;

    partial void OnIsAcceptedChanged(bool value) => NotifyStatus();

    partial void OnIsRevertedChanged(bool value) => NotifyStatus();

    partial void OnNoteChanged(string? value) => NotifyStatus();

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

    /// <summary>变更台账的根目录（W5：只含本工作区的文件）。</summary>
    public string Cwd => _cwd;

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
            // 记忆是决策的旁路证据：共享文件被别的进程占着写锁时不让「保留」失败。
            try { _memory.Append(summary, "primary", [], []); }
            catch (Exception ex) { StartTrace.Mark($"memory.append-skipped {ex.GetType().Name}"); }
        }

        await Task.CompletedTask.ConfigureAwait(false);
        Resolved?.Invoke(entry, $"保留改动 {entry.FileName}（+{entry.Added} -{entry.Removed}）");
    }

    public async Task UndoAsync(ChangeEntry entry)
    {
        try
        {
            var disk = ReadDisk(entry.Path);
            if (disk.Error is not null)
            {
                Conflict(entry, "读取磁盘失败：" + disk.Error);
                return;
            }
            if (entry.ExternalEditsAbsorbed)
            {
                Conflict(entry, "文件含外部修改（hunk 还原时已吸收），整文件撤销未执行（请逐块还原或人工合并）");
                return;
            }

            if (entry.BeforeText is null)
            {
                if (!disk.Exists)
                {
                    entry.Status = ChangeStatus.Undone;
                    entry.Note = "文件已不存在";
                    Resolved?.Invoke(entry, $"撤销改动 {entry.FileName}（文件已不存在）");
                    return;
                }
                // 新文件删除同样要确认磁盘上还是本次写入的内容：被继续编辑的文件不能直接删掉。
                if (!SameLines(disk.Text, entry.After))
                {
                    Conflict(entry, "文件在写入后被外部修改，未删除");
                    return;
                }
                // 删除前紧邻地再读一次：File.Delete 没有写管线那样的守卫，窗口只能这样收窄。
                var again = ReadDisk(entry.Path);
                if (again.Error is not null || !again.Exists || !SameLines(again.Text, entry.After))
                {
                    Conflict(entry, "文件在核对后又被修改，未删除");
                    return;
                }
                File.Delete(entry.Path);
            }
            else
            {
                if (!disk.Exists)
                {
                    Conflict(entry, "文件已被外部删除，撤销未执行（不凭旧内容重建）");
                    return;
                }
                if (!SameLines(disk.Text, entry.After))
                {
                    Conflict(entry, "文件在写入后被外部修改，撤销未执行（请人工合并）");
                    return;
                }
                // 用刚核对过的磁盘内容当守卫基线：写管线会自己再读一次磁盘并比对，
                // 核对与写入之间又被改过时以 STALE_WRITE 拒绝，撤销不会覆盖那份修改。
                _snapshots.Set(entry.Path, disk.Text);                try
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
                        GuardEnabled = true,
                        PreserveEol = true,
                        DirtyFilePolicy = "off",
                    }).ConfigureAwait(false);
                }
                catch (WorkerServerException ex) when (ex.Code == ErrorCodes.StaleWrite)
                {
                    Conflict(entry, "文件在核对后又被修改，撤销未执行（请重试或人工合并）");
                    return;
                }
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
    /// hunk 级还原：只在当前磁盘内容仍包含这一块写入结果时，把它替换回写前内容的对应行，
    /// 其余块与文件其他位置的后续修改都保持现状。块内被改过或位置已变则记为冲突，不覆盖。
    /// 成功后用新内容重建台账条目（返回新条目，供 UI 重新绑定）。
    /// </summary>
    public async Task<ChangeEntry?> RevertHunkAsync(ChangeEntry entry, HunkRow hunk)
    {
        if (entry.Status != ChangeStatus.Pending || hunk.IsReverted) return entry;
        try
        {
            var disk = ReadDisk(entry.Path);
            if (disk.Error is not null)
            {
                hunk.Note = "读取磁盘失败：" + disk.Error;
                return entry;
            }
            if (!disk.Exists)
            {
                hunk.Note = "文件已被外部删除，还原未执行";
                return entry;
            }

            var current = ChangeEntry.SplitLines(disk.Text);
            var span = hunk.Span;
            // 磁盘内容与台账基线不一致 = 块外/上下文里有外部修改；还原只动这一块，但整份基线
            // 从此不再代表「我们写下的内容」，整文件撤销必须转冲突。
            var externalEdits = !SameLines(disk.Text, entry.After);

            // 只按这一块重建：新增行必须仍按原样出现在原位置；上下文行取磁盘现值（保留块外 / 上下文里的外部修改）。
            var cursor = Math.Clamp(span.NewStart - 1, 0, current.Count);
            var updated = new List<string>(current.Count + 8);
            updated.AddRange(current.Take(cursor));
            var ctxSeen = 0;
            var ctxMatched = 0;
            var addSeen = 0;
            foreach (var line in hunk.Lines)
            {
                var text = line.Text.Length > 0 ? line.Text[1..] : "";
                switch (line.Kind)
                {
                    case "del":
                        updated.Add(text);
                        break;
                    case "add":
                        addSeen++;
                        if (cursor >= current.Count || !string.Equals(current[cursor], text, StringComparison.Ordinal))
                        {
                            hunk.Note = "这一块在写入后被外部修改或位置已变，还原未执行";
                            return entry;
                        }
                        cursor++;
                        break;
                    default:
                        if (cursor >= current.Count)
                        {
                            hunk.Note = "文件内容比台账记录短，还原未执行（请人工核对）";
                            return entry;
                        }
                        // 纯删除块在磁盘上没有可核对的新增行，位置只能靠上下文确认。
                        ctxSeen++;
                        if (string.Equals(current[cursor], text, StringComparison.Ordinal)) ctxMatched++;
                        updated.Add(current[cursor]);
                        cursor++;
                        break;
                }
            }
            // 有新增行的块已逐行核对过内容；纯删除块没有新增行，位置只能靠上下文：
            // 要求每一条上下文都对得上（重复上下文下「任意一条匹配」不足以定位），
            // 一条上下文都没有（整段文件内容被删）时要求磁盘仍与台账记录一致。
            if (addSeen == 0)
            {
                if (ctxSeen > 0 && ctxMatched != ctxSeen)
                {
                    hunk.Note = $"这一块的位置已变（上下文 {ctxMatched}/{ctxSeen} 条对得上），还原未执行";
                    return entry;
                }
                if (ctxSeen == 0 && externalEdits)
                {
                    hunk.Note = "这一块没有可核对的上下文，且文件已被外部修改，还原未执行";
                    return entry;
                }
            }
            updated.AddRange(current.Skip(cursor));
            var text2 = string.Join("\n", updated);

            // 同一份守卫基线语义：管线再读一次磁盘，核对与写入之间被改过就拒绝。
            _snapshots.Set(entry.Path, disk.Text);
            try
            {
                await WritePipeline.WriteAsync(new WritePipelineRequest
                {
                    WorkspaceId = "primary",
                    Duty = "developer",
                    WorkspaceRoots = [_cwd],
                    Cwd = _cwd,
                    Role = "hub",
                    FilePath = entry.Path,
                    Content = text2,
                    SnapshotStore = _snapshots,
                    GuardEnabled = true,
                    PreserveEol = true,
                    DirtyFilePolicy = "off",
                }).ConfigureAwait(false);
            }
            catch (WorkerServerException ex) when (ex.Code == ErrorCodes.StaleWrite)
            {
                hunk.Note = "这一块的文件在核对后又被修改，还原未执行（请重试）";
                return entry;
            }

            hunk.IsReverted = true;
            hunk.Note = null;
            var fresh = new ChangeEntry(entry.Path, entry.BeforeText, text2)
            {
                ExternalEditsAbsorbed = externalEdits || entry.ExternalEditsAbsorbed,
            };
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
            hunk.Note = "hunk 还原失败: " + ex.Message;
            Resolved?.Invoke(entry, $"还原 {entry.FileName} 的 hunk 失败: {ex.Message}");
            return entry;
        }
    }

    /// <summary>
    /// 磁盘当前内容；读取失败与「文件不存在」分开，前者按冲突处理。
    /// 解码与写管线共用 <see cref="DiskText"/>：守卫基线拿这份内容时才能与管线自己的读盘结果逐字相等。
    /// </summary>
    private readonly record struct DiskState(bool Exists, string Text, string? Error);

    private static DiskState ReadDisk(string path)
    {
        try
        {
            if (!File.Exists(path)) return new DiskState(false, "", null);
            var text = DiskText.ReadOrNull(path);
            return text is null
                ? new DiskState(false, "", "无法解码文件内容")
                : new DiskState(true, text, null);
        }
        catch (Exception ex)
        {
            return new DiskState(false, "", ex.Message);
        }
    }

    /// <summary>按行比较（忽略 EOL 写法与末尾换行）：写管线会保 EOL，磁盘上的 CRLF 与 LF 应视为同一内容。</summary>
    private static bool SameLines(string a, string b)
    {
        var left = ChangeEntry.SplitLines(a);
        var right = ChangeEntry.SplitLines(b);
        return left.Count == right.Count && left.SequenceEqual(right, StringComparer.Ordinal);
    }

    private void Conflict(ChangeEntry entry, string reason)
    {
        entry.Status = ChangeStatus.Conflict;
        entry.Note = "冲突：" + reason;
        Resolved?.Invoke(entry, $"撤销 {entry.FileName} 未执行：{reason}");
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

    /// <summary>
    /// 已处理的记录移出待审区（与 ChatACP 的变更条一致：审核完即消失）。
    /// 冲突项保留：它是待确认状态，移出会让「未覆盖的外部修改」失去可见落点。
    /// </summary>
    public void PruneResolved()
    {
        foreach (var entry in Entries.Where(e => e.Status is not (ChangeStatus.Pending or ChangeStatus.Conflict)).ToList())
        {
            Entries.Remove(entry);
        }
    }
}
