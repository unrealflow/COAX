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
    private string? _afterFallback;
    private IReadOnlyList<DiffLine>? _noteLines;
    private int _added;
    private int _removed;
    private bool _statsReady;
    private bool _diffReady = true;
    private IReadOnlyList<HunkRow> _hunks = [];
    /// <summary>扁平 / 整篇视图的行序列缓存：切换文件回来时不必重建（条目内容写定后不再变化）。</summary>
    private IReadOnlyList<DiffSplitRow>? _splitRows;
    private IReadOnlyList<DiffSplitRow>? _fullRows;
    /// <summary>扁平行快照缓存：切文件回来不重复建 1 万个 DiffLine（分配与 GC 都会落在 UI 线程）。</summary>
    private IReadOnlyList<DiffLine>? _flatLines;
    /// <summary>条目持有的字符数缓存：只在正文 / hunk 写入点重算（详见 <see cref="EstimatedChars"/>）。</summary>
    private long _estimatedChars;

    public ChangeEntry(string absolutePath, string? before, string after)
        : this(absolutePath, before, after, baselineKnown: true, source: "", computeDiff: true)
    {
    }

    internal ChangeEntry(string absolutePath, string? before, string after, bool baselineKnown, string source,
        bool computeDiff)
    {
        Path = absolutePath;
        BaselineKnown = baselineKnown;
        Source = source;
        if (!computeDiff)
        {
            _before = before;
            _afterFallback = after;
            _diffReady = false;
            RecomputeEstimatedChars();
            return;
        }
        Apply(Compute(before, after));
    }

    /// <summary>
    /// 源代码管理列表的占位行：先用 git status 的记录建行（列表立即可见），每行内容与 diff
    /// 在点开该文件时才生成。扫描期把每个变更文件都 diff 一遍（最多 120 条 × 2 MB 的 LCS）
    /// 会把 CPU 与 GC 打满，是面板「卡死」的来源。
    /// </summary>
    private ChangeEntry(string absolutePath, string gitCode, string gitFolder, string gitPath, bool staged = false)
    {
        Path = absolutePath;
        GitCode = gitCode;
        GitFolder = gitFolder;
        GitPath = gitPath;
        IsStaged = staged;
        _diffReady = false;
    }

    public static ChangeEntry Pending(string absolutePath, string gitCode, string gitFolder, string gitPath, bool staged = false) =>
        new(absolutePath, gitCode, gitFolder, gitPath, staged);

    /// <summary>
    /// 历史提交里的一个文件：与源代码管理行同形（状态字母 / 目录 / ± 行数），
    /// 正文在该行点开时由 <see cref="SourceControlViewModel"/> 从该提交与父提交的 blob 生成。
    /// <paramref name="source"/> 写进 Diff 面板的副标题，避免被读成工作区未提交的改动。
    /// </summary>
    public static ChangeEntry CommitFile(string absolutePath, string gitCode, string gitFolder, string gitPath, string source) =>
        new(absolutePath, gitCode, gitFolder, gitPath) { Source = source, BaselineKnown = true };

    /// <summary>在后台算好的 diff 结果：± 计数与 hunk 视图。写后正文与扁平行视图按需重建。</summary>
    public sealed record DiffPayload(
        string? Before, int Added, int Removed, IReadOnlyList<HunkRow> Hunks);

    public static DiffPayload Compute(string? before, string after)
    {
        var diff = TextDiff.Compute(before, after);
        var oldLines = before is null ? null : IndexLines(before);
        var hunks = new List<HunkRow>(diff.Hunks.Count);
        var display = 0;
        for (var i = 0; i < diff.Hunks.Count && i < diff.HunkSpans.Count; i++)
        {
            var span = diff.HunkSpans[i];
            if (i > 0) display++; // 两块之间的折叠行
            var hunkLines = new List<DiffLine>(diff.Hunks[i].Count);
            var oldLine = span.OldStart;
            var newLine = span.NewStart;
            foreach (var line in diff.Hunks[i])
            {
                var kind = line.Type;
                DiffLine row;
                if (before is null)
                {
                    // 无写前基线：旧行只有空内容，整行由条目留存。
                    row = DiffLine.Owned(kind, line.Text,
                        kind switch { "add" => '+', "del" => '-', _ => ' ' },
                        kind == "add" ? null : oldLine,
                        kind == "del" ? null : newLine,
                        ++display);
                }
                else if (kind == "add")
                {
                    // 新增行是唯一必须留存的正文；其余行引用写前文本的区间。
                    row = DiffLine.Owned(kind, line.Text, '+', null, newLine, ++display);
                }
                else
                {
                    var (offset, length) = oldLines![oldLine - 1];
                    row = DiffLine.FromSource(kind, kind == "del" ? '-' : ' ', before, offset, length,
                        kind == "del" ? null : oldLine,
                        kind == "del" ? null : newLine,
                        ++display);
                }

                hunkLines.Add(row);
                if (kind != "add") oldLine++;
                if (kind != "del") newLine++;
            }
            hunks.Add(new HunkRow(i, $"@@ -{span.OldStart},{span.OldCount} +{span.NewStart},{span.NewCount} @@",
                hunkLines, span));
        }
        return new DiffPayload(before, diff.Added, diff.Removed, hunks);
    }

    /// <summary>应用一份 diff（在 UI 线程调用）：占位行的 ± 计数与 Diff 面板内容一起就位。</summary>
    public void Apply(DiffPayload payload)
    {
        _before = payload.Before;
        _afterFallback = null;
        _noteLines = null;
        _added = payload.Added;
        _removed = payload.Removed;
        _statsReady = true;
        _hunks = payload.Hunks;
        _diffReady = true;
        _splitRows = null;
        _fullRows = null;
        _flatLines = null;
        Note = null;
        RecomputeEstimatedChars();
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
        _noteLines = [new DiffLine("ctx", note)];
        _hunks = [];
        _splitRows = null;
        _fullRows = null;
        _flatLines = null;
        Note = note;
        RecomputeEstimatedChars();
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

    /// <summary>
    /// 写前内容是否已知。Grok 的 <c>search_replace</c> 只回报 hunk 级 oldText / newText，
    /// 拿不到整文件基线时这里是 false：diff 仍可看，整文件撤销必须拒绝。
    /// </summary>
    public bool BaselineKnown { get; init; }

    /// <summary>条目来源（bridge / grok / host 等），Diff 面板脚注据此标注。</summary>
    public string Source { get; init; } = "";

    /// <summary>台账来源：<c>turn-shadow</c> / <c>tool-result</c> / <c>host-mcp</c>（设计文档 §4.6）。</summary>
    public string Origin { get; init; } = "";

    /// <summary>产生该条目的回合（turn-shadow 条目有值）。</summary>
    public string TurnId { get; init; } = "";

    /// <summary>本轮之前的提交（写前基线的来源）。</summary>
    public string PrevCommit { get; init; } = "";

    /// <summary>本轮提交（撤销守卫比较的 blob 来源）。</summary>
    public string CurrCommit { get; init; } = "";

    /// <summary>路径在工作区之外：只保留工具结果 diff，不提供 Keep / Undo。</summary>
    public bool OutsideWorkspace { get; init; }

    /// <summary>本轮之前该路径是否存在（turn-shadow 条目用于区分新增 / 删除）。</summary>
    public bool ExistedBefore { get; init; } = true;

    /// <summary>整文件撤销是否可用；不可用时 <see cref="UndoHint"/> 说明原因。</summary>
    [ObservableProperty]
    private bool _undoAvailable;

    [ObservableProperty]
    private string _undoHint = "Waiting for the turn snapshot to provide a full-file baseline";

    public bool CanKeep => Status == ChangeStatus.Pending;

    public bool CanUndo => Status == ChangeStatus.Pending && UndoAvailable && !OutsideWorkspace;

    /// <summary>按钮区显示一行「不可撤销」及原因（设计文档 §4.6 的「显示原因」）。</summary>
    public bool ShowUndoBlocked => Status == ChangeStatus.Pending && !CanUndo;

    public string UndoShortReason => OutsideWorkspace ? "Cannot undo (outside workspace)" : "Cannot undo";

    partial void OnUndoAvailableChanged(bool value) => NotifyUndoState();

    partial void OnUndoHintChanged(string value) => NotifyUndoState();

    private void NotifyUndoState()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(ShowUndoBlocked));
    }

    /// <summary>
    /// 写后正文按需重建：hunk 视图里 ctx / del 行引用写前文本，add 行留存自身内容，
    /// 不再常驻整份写后字符串（M6）。没有 hunk 时优先用构造时给的写后正文
    /// （跳过 diff 或 diff 不可用），否则内容未变，写前即写后。
    /// </summary>
    public string After => _hunks.Count > 0 ? RebuildAfter() : _afterFallback ?? _before ?? "";

    private string RebuildAfter()
    {
        if (_before is null)
        {
            // 无写前基线：旧侧是空文本（SplitLines("") = 一行空内容），diff 里的 ctx 行
            // 就是新文件里的空行。只收 add 行会丢掉这些空行，条目的 After 与磁盘不一致，
            // 撤销时被当成「写入后被外部修改」而拒绝删除。
            var lines = new List<string>();
            foreach (var hunk in _hunks)
            foreach (var line in hunk.Lines)
                if (line.Kind != "del")
                    lines.Add(line.Content);
            return string.Join("\n", lines);
        }

        var oldLines = SplitLines(_before);
        var result = new List<string>(oldLines.Count + 8);
        var cursor = 0;
        foreach (var hunk in _hunks)
        {
            var start = Math.Clamp(hunk.Span.OldStart - 1, 0, oldLines.Count);
            while (cursor < start) result.Add(oldLines[cursor++]);
            foreach (var line in hunk.Lines)
            {
                switch (line.Kind)
                {
                    case "add":
                        result.Add(line.Content);
                        break;
                    case "del":
                        if (cursor < oldLines.Count) cursor++;
                        break;
                    default:
                        if (cursor < oldLines.Count) result.Add(oldLines[cursor++]);
                        break;
                }
            }
        }
        while (cursor < oldLines.Count) result.Add(oldLines[cursor++]);
        return string.Join("\n", result);
    }

    public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>探针读数：构造期算 diff 的耗时（LCS / 分段）。</summary>
    internal double LastBuildMs { get; set; }

    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";

    /// <summary>git 状态码（porcelain XY；空 = 来自 agent 写入台账，没有 git 状态）。</summary>
    public string GitCode { get; init; } = "";

    /// <summary>相对仓库根的路径（/ 分隔；源代码管理树按它分层）。</summary>
    public string GitPath { get; init; } = "";

    /// <summary>True for the staged group (X column), false for the changes group (Y column).</summary>
    public bool IsStaged { get; init; }

    /// <summary>相对仓库根的目录（源代码管理列表的第二行）；空 = 仓库根。</summary>
    public string GitFolder { get; init; } = "";

    /// <summary>文件夹行显示哪条相对路径：git 条目用 GitPath，台账条目退回绝对路径。</summary>
    public string DisplayPath => GitPath.Length > 0 ? GitPath : Path;

    /// <summary>源代码管理列表的状态字母：U 未跟踪 / A 新增 / D 删除 / M 修改。</summary>
    public string GitLetter => GitCode switch
    {
        "" => IsNew ? "A" : "M",
        "??" => "U",
        _ => SideLetter(),
    };

    private string SideLetter()
    {
        var ch = IsStaged ? GitCode[0] : GitCode.Length > 1 ? GitCode[1] : ' ';
        return ch switch
        {
            'A' => "A",
            'D' => "D",
            '?' => "U",
            _ => "M",
        };
    }

    public bool GitIsNew => GitLetter is "U" or "A";

    public bool GitIsDeleted => GitLetter == "D";

    public bool GitIsModified => GitLetter == "M";

    /// <summary>Diff 左栏 / 源代码管理列表共用的徽标：git 条目用状态字母，台账条目用 NEW / MOD。</summary>
    public string DisplayBadge => GitCode.Length > 0 ? GitLetter : Badge;

    /// <summary>源代码管理列表第二行：相对目录，仓库根目录显示成 <c>./</c>。</summary>
    public string GitFolderText => GitFolder.Length == 0 ? "./" : GitFolder + "/";

    /// <summary>
    /// 源代码管理列表第二行。git 条目用仓库内相对目录；台账里 Git 表达不了的条目
    /// （工作区外 / 非 Git 工作区 / 被忽略）由面板填「外部 / 非 Git / 忽略」+ 目录。
    /// </summary>
    public string FolderText => ScmFolder.Length > 0 ? ScmFolder : GitFolderText;

    /// <summary>面板为 Git 管不到的条目填的目录说明（空 = 常规 git 条目）。</summary>
    [ObservableProperty]
    private string _scmFolder = "";

    partial void OnScmFolderChanged(string value) => OnPropertyChanged(nameof(FolderText));

    /// <summary>Git 管不到条目的树路径（带「外部 / 非 Git」根段）；空 = 用 <see cref="GitPath"/>。</summary>
    [ObservableProperty]
    private string _scmTreePath = "";

    /// <summary>源代码管理树的分层路径：git 条目用仓库相对路径，其余用面板给的带标记路径。</summary>
    public string TreePath => GitPath.Length > 0 ? GitPath : ScmTreePath.Length > 0 ? ScmTreePath : FileName;

    /// <summary>暂存 / 取消暂存 / 丢弃是 git 行内动作；台账条目没有 git 路径，不提供。</summary>
    public bool GitActionable => GitPath.Length > 0;

    public bool CanStage => GitActionable && !IsStaged;

    public bool CanUnstage => GitActionable && IsStaged;

    public bool IsNew => GitCode.Length > 0 ? GitLetter is "U" or "A" : !ExistedBefore || (BaselineKnown && _before is null);

    public string Badge => IsNew ? "NEW" : "MOD";

    /// <summary>Diff 面板脚注：来源与基线可用性（无来源时为空）。</summary>
    public string SourceNote => Source.Length == 0
        ? ""
        : (BaselineKnown || UndoAvailable ? $"Source: {Source}" : $"Source: {Source} (no pre-write full text; full-file undo unavailable)");

    public bool HasSourceNote => SourceNote.Length > 0;

    public int Added => _added;

    public int Removed => _removed;

    /// <summary>计数是否已知（numstat 或完整 diff 已到）。未知时不显示 ± 文本。</summary>
    public bool StatsReady => _statsReady;

    public string DeltaText => _statsReady ? $"+{_added} -{_removed}" : "";

    public bool DiffReady => _diffReady;

    /// <summary>
    /// Diff 面板的扁平行视图：hunk 行 + 块间折叠行，按需拼出、不常驻（M6）。
    /// hunk 视图只加一次快照；扁平模式按可视窗口虚拟化渲染。
    /// </summary>
    public IReadOnlyList<DiffLine> DiffLines
    {
        get
        {
            if (_flatLines is { } cached) return cached;
            if (_noteLines is { } note) return _flatLines = note;
            if (_hunks.Count == 0) return _flatLines = [NoDiffLine()];
            var count = _hunks.Count - 1;
            foreach (var hunk in _hunks) count += hunk.Lines.Count;
            var flat = new List<DiffLine>(count);
            for (var i = 0; i < _hunks.Count; i++)
            {
                if (i > 0) flat.Add(new DiffLine("gap", "\u22ef", null, null, flat.Count + 1));
                foreach (var line in _hunks[i].Lines) flat.Add(line);
            }
            return _flatLines = flat;
        }
    }

    /// <summary>
    /// 无行级差异的占位行：按条目缓存一份。`DiffLine.IsSelected` 是可观察属性，
    /// 面板持有 `DiffLines` 的快照、选区命令却重新取一遍列表再写选中态，
    /// 两者必须落到同一实例；条目之间不共享，否则选中态互相串。
    /// </summary>
    private DiffLine? _noDiffLine;

    private DiffLine NoDiffLine()
    {
        if (_noDiffLine is { } line) return line;
        _noDiffLine = new DiffLine("ctx", NoDiffText, null, null, 1);
        return _noDiffLine;
    }

    /// <summary>占位行文本。</summary>
    private const string NoDiffText = "(\u5185\u5bb9\u65e0\u884c\u7ea7\u5dee\u5f02)";

    /// <summary>hunk 级视图（Stage / Unstage / Revert 的操作单元）。</summary>
    public IReadOnlyList<HunkRow> Hunks => _hunks;

    /// <summary>扁平 diff 的并排行（hunk 行 + 块间 gap）；同一条目内复用，切回文件不重建。</summary>
    public IReadOnlyList<DiffSplitRow> SplitRows => _splitRows ??= DiffSplitRow.Build(DiffLines);

    /// <summary>
    /// 整篇文件视图的并排行：未改动行也保留，行号连续。
    /// 按 hunk 的 <see cref="TextDiff.HunkSpan"/> 走旧文件与新文件：hunk 之间补上下文行，
    /// hunk 内部沿用统一的并排配对，因此新增 / 删除行的着色与 hunk 视图一致。
    /// </summary>
    public IReadOnlyList<DiffSplitRow> BuildFullRows()
    {
        if (_fullRows is { } cached) return cached;
        if (_noteLines is { } note)
        {
            _fullRows = DiffSplitRow.Build(note);
            return _fullRows;
        }

        var afterLines = SplitLines(After);
        List<string> oldLines = _before is null ? [] : SplitLines(_before);
        var rows = new List<DiffSplitRow>(afterLines.Count + 16);
        var oldCursor = 0;
        var oldNo = 1;
        var newNo = 1;

        void AddContext()
        {
            if (oldCursor >= oldLines.Count || newNo - 1 >= afterLines.Count) return;
            var text = afterLines[newNo - 1];
            var line = new DiffLine("ctx", text, oldNo, newNo, 0);
            rows.Add(new DiffSplitRow(line, line, isGap: false, isContext: true));
            oldCursor++;
            oldNo++;
            newNo++;
        }

        // 写后正文已用完（删减多）时，剩余旧侧行只在左边显示，保证整篇视图仍覆盖旧文件全部行。
        void AddOldOnly()
        {
            if (oldCursor >= oldLines.Count) return;
            var line = new DiffLine("ctx", oldLines[oldCursor], oldNo, null, 0);
            rows.Add(new DiffSplitRow(line, null, isGap: false, isContext: true));
            oldCursor++;
            oldNo++;
        }

        foreach (var hunk in _hunks)
        {
            var span = hunk.Span;
            var start = Math.Clamp(span.OldStart - 1, 0, oldLines.Count);
            while (oldCursor < start)
            {
                if (newNo - 1 < afterLines.Count) AddContext();
                else AddOldOnly();
            }
            foreach (var row in DiffSplitRow.Build(hunk.Lines)) rows.Add(row);
            oldCursor = Math.Min(oldLines.Count, start + span.OldCount);
            oldNo = span.OldStart + span.OldCount;
            newNo = span.NewStart + span.NewCount;
        }
        while (oldCursor < oldLines.Count && newNo - 1 < afterLines.Count) AddContext();
        while (oldCursor < oldLines.Count) AddOldOnly();
        // 容错：写后内容比 hunk 覆盖的范围长（理论上不该出现）时补尾部新增行。
        while (newNo - 1 < afterLines.Count)
        {
            var line = new DiffLine("add", afterLines[newNo - 1], null, newNo, 0);
            rows.Add(new DiffSplitRow(null, line, isGap: false, isContext: true));
            newNo++;
        }

        _fullRows = rows;
        return _fullRows;
    }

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

    partial void OnStatusChanged(ChangeStatus value)
    {
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(CanKeep));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(ShowUndoBlocked));
    }

    /// <summary>撤销：新文件删除，已有文件写回写前内容（走 Core 写管线，保 EOL/BOM）。</summary>
    public string? BeforeText => _before;

    /// <summary>
    /// 条目实际持有的字符数（M8 观测）：写前文本 + 未算 diff 时的写后文本 + 新增行
    /// （ctx / del 行引用写前文本，不重复计）。
    /// 缓存值只读；<see cref="Apply"/> / <see cref="MarkDiffUnavailable"/> / 构造（跳过 diff）时重算，
    /// 这三处之外正文与 hunk 不再变化。
    /// </summary>
    public long EstimatedChars => _estimatedChars;

    private void RecomputeEstimatedChars()
    {
        long chars = (_before?.Length ?? 0) + (_afterFallback?.Length ?? 0);
        foreach (var hunk in _hunks)
        foreach (var line in hunk.Lines)
            chars += line.OwnedChars;
        _estimatedChars = chars;
    }

    /// <summary>
    /// 台账基线里已经吸收了外部修改（hunk 还原时把磁盘现值带回了整份文件）。
    /// 这种条目不再允许整文件撤销：写回写前内容会覆盖那些不属于本次写入的修改。
    /// </summary>
    public bool ExternalEditsAbsorbed { get; init; }

    /// <summary>按 <see cref="SplitLines"/> 的口径记每行在原文里的区间（去掉行尾 \r）。</summary>
    private static (int Offset, int Length)[] IndexLines(string text)
    {
        var spans = new List<(int Offset, int Length)>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            var end = i;
            while (end > start && text[end - 1] == '\r') end--;
            spans.Add((start, end - start));
            start = i + 1;
        }
        if (start < text.Length || text.Length == 0) spans.Add((start, text.Length - start));
        return spans.ToArray();
    }
}

public sealed partial class DiffLine : ObservableObject
{
    private readonly string _text;
    private readonly string? _source;
    private readonly int _offset;
    private readonly int _length;
    private readonly char _sign;

    public DiffLine(string kind, string text)
        : this(kind, text, null, null, 0)
    {
    }

    public DiffLine(string kind, string text, int? oldLine, int? newLine, int displayIndex)
    {
        Kind = kind;
        _text = text;
        OldLine = oldLine;
        NewLine = newLine;
        DisplayIndex = displayIndex;
    }

    private DiffLine(string kind, char sign, string? source, int offset, int length, string text,
        int? oldLine, int? newLine, int displayIndex)
    {
        Kind = kind;
        _sign = sign;
        _source = source;
        _offset = offset;
        _length = length;
        _text = text;
        OldLine = oldLine;
        NewLine = newLine;
        DisplayIndex = displayIndex;
    }

    /// <summary>整行正文由条目留存（新增行 / 无基线时的旧行）。</summary>
    internal static DiffLine Owned(string kind, string text, char sign, int? oldLine, int? newLine,
        int displayIndex) =>
        new(kind, sign, null, 0, text.Length, text, oldLine, newLine, displayIndex);

    /// <summary>ctx / del 行只记写前文本的区间，渲染与取正文时才切片（M6）。</summary>
    internal static DiffLine FromSource(string kind, char sign, string source, int offset, int length,
        int? oldLine, int? newLine, int displayIndex) =>
        new(kind, sign, source, offset, length, "", oldLine, newLine, displayIndex);

    public string Kind { get; }

    /// <summary>行正文（带 +/-/空格 前缀）；懒行在每次读取时从写前文本切片。</summary>
    public string Text
    {
        get
        {
            if (_source is null) return _sign == '\0' ? _text : Compose(_sign, _text);
            return string.Create(_length + 1, this, static (span, self) =>
            {
                span[0] = self._sign;
                self._source!.AsSpan(self._offset, self._length).CopyTo(span[1..]);
            });
        }
    }

    /// <summary>本行独占的字符数（含前缀）；引用写前文本的 ctx / del 行不计。</summary>
    public int OwnedChars => _source is null ? _text.Length + 1 : 0;

    /// <summary>
    /// 去掉前缀的正文（重建写后内容与 hunk 还原用）。`Text` 在无前缀行上返回整串，
    /// 这里也返回原文，两边对同一个实例给出同一行内容。
    /// </summary>
    internal string Content => _source is not null
        ? _source.Substring(_offset, _length)
        : _text;

    private static string Compose(char sign, string text) => string.Create(text.Length + 1, (sign, text),
        static (span, state) =>
        {
            span[0] = state.sign;
            state.text.AsSpan().CopyTo(span[1..]);
        });

    /// <summary>old-file line number (1-based); null for added rows.</summary>
    public int? OldLine { get; }

    /// <summary>new-file line number (1-based); null for deleted rows.</summary>
    public int? NewLine { get; }

    /// <summary>1-based index in the flat diff list (what annotations anchor to).</summary>
    public int DisplayIndex { get; }

    public string OldNoText => OldLine?.ToString() ?? "";
    public string NewNoText => NewLine?.ToString() ?? "";

    public bool IsAdd => Kind == "add";
    public bool IsDel => Kind == "del";
    public bool IsGap => Kind == "gap";

    /// <summary>F2: range selection in the gutter (Shift+click extends).</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>虚拟化面板未实现行的行高估值：11.5px 等宽单行、不换行。</summary>
    public double EstimatedRowHeight => 16;
}

/// <summary>
/// 并排 diff 的一行：左 = 写前（旧行），右 = 写后（新行）。
/// 上下文行两侧共享同一个 <see cref="DiffLine"/>；同一变更块里的删 / 增行按序配对，
/// 多出的一侧留空表示占位。行内容按侧长自动换行，左右在同一栅格行里天然对齐。
/// </summary>
public sealed class DiffSplitRow
{
    internal DiffSplitRow(DiffLine? left, DiffLine? right, bool isGap, bool isContext = false)
    {
        Left = left;
        Right = right;
        IsGap = isGap;
        IsContext = isContext;
    }

    /// <summary>写前侧的行；null = 该侧是本行占位。</summary>
    public DiffLine? Left { get; }

    /// <summary>写后侧的行；null = 该侧是本行占位。</summary>
    public DiffLine? Right { get; }

    /// <summary>两个 hunk 之间的省略行（扁平 diff 的 <c>gap</c>）。</summary>
    public bool IsGap { get; }

    /// <summary>整篇文件视图里未改动的上下文行：两侧同源、没有行级评论锚点。</summary>
    public bool IsContext { get; }

    public bool HasLeft => Left is not null;
    public bool HasRight => Right is not null;

    /// <summary>上下文行不提供评论锚点（注释按 hunk 扁平序列定位，整篇视图没有稳定锚点）。</summary>
    public bool CanCommentLeft => HasLeft && !IsContext;

    public bool CanCommentRight => HasRight && !IsContext;

    public string LeftNoText => Left?.OldNoText ?? "";
    public string RightNoText => Right?.NewNoText ?? "";

    /// <summary>去掉 +/-/空格 前缀后的单行正文（两侧同口径）。</summary>
    public string LeftText => Left is null || IsGap ? "" : Left.Content;
    public string RightText => Right is null || IsGap ? "" : Right.Content;

    public bool LeftAdd => Left?.IsAdd == true;
    public bool LeftDel => Left?.IsDel == true;
    public bool RightAdd => Right?.IsAdd == true;
    public bool RightDel => Right?.IsDel == true;

    /// <summary>行内逐 token 着色时的底色语义（TokenText 的 add / del）。</summary>
    public string? LeftTone => LeftAdd ? "add" : LeftDel ? "del" : null;

    public string? RightTone => RightAdd ? "add" : RightDel ? "del" : null;

    /// <summary>同行即删又增：中间沟槽画 VS Code 的修改箭头。</summary>
    public bool IsReplaced => Left is not null && Right is not null && Left.IsDel && Right.IsAdd;

    /// <summary>换行后的行高无法预估：给单行基准，实测后由虚拟化面板回写。</summary>
    public double EstimatedRowHeight => 17;

    /// <summary>把统一的 diff 行序列配对成并排行：ctx 两侧同源，连续增删块按序左右配对。</summary>
    public static IReadOnlyList<DiffSplitRow> Build(IReadOnlyList<DiffLine> lines)
    {
        var rows = new List<DiffSplitRow>(lines.Count);
        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            if (line.IsGap)
            {
                rows.Add(new DiffSplitRow(null, null, isGap: true));
                i++;
                continue;
            }
            if (!line.IsAdd && !line.IsDel)
            {
                rows.Add(new DiffSplitRow(line, line, isGap: false));
                i++;
                continue;
            }
            var dels = new List<DiffLine>();
            var adds = new List<DiffLine>();
            while (i < lines.Count && (lines[i].IsAdd || lines[i].IsDel))
            {
                if (lines[i].IsDel) dels.Add(lines[i]);
                else adds.Add(lines[i]);
                i++;
            }
            for (var k = 0; k < Math.Max(dels.Count, adds.Count); k++)
            {
                rows.Add(new DiffSplitRow(
                    k < dels.Count ? dels[k] : null,
                    k < adds.Count ? adds[k] : null,
                    isGap: false));
            }
        }
        return rows;
    }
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

    /// <summary>
    /// 并排视图的行序列（上下文两侧同源，增删按块配对）。
    /// 与扁平视图同一口径按需拼出：构造 hunk 卡时为每个 hunk 常驻一份副本会撞内存工装上限，
    /// 只有真正展开该卡时才物化，之后同一条目内复用。
    /// </summary>
    public IReadOnlyList<DiffSplitRow> SplitRows => _splitRows ??= DiffSplitRow.Build(Lines);

    private IReadOnlyList<DiffSplitRow>? _splitRows;

    /// <summary>虚拟化面板未实现行的高度估值：头部 + 每行 16px + 卡片内边距。</summary>
    public double EstimatedRowHeight => 44 + Lines.Count * 16.0;

    public TextDiff.HunkSpan Span { get; }

    [ObservableProperty]
    private bool _isAccepted;

    [ObservableProperty]
    private bool _isReverted;

    /// <summary>还原失败原因（磁盘内容已变 / 位置已变），显示在 hunk 行下方。</summary>
    [ObservableProperty]
    private string? _note;

    public string StatusText => IsReverted ? "Reverted" : Note ?? (IsAccepted ? "Accepted" : "");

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

    /// <summary>变更台账的根目录（W5：只含本工作区的文件）。</summary>
    public string Cwd => _cwd;

    public ChangeTracker(string cwd, FsSnapshotStore snapshots)
    {
        _cwd = cwd;
        _snapshots = snapshots;
    }

    public ObservableCollection<ChangeEntry> Entries { get; } = [];

    public int PendingCount => Entries.Count(e => e.Status == ChangeStatus.Pending);

    /// <summary>影子仓库（turn-shadow 条目的撤销源）；由工作区容器在构造后注入。</summary>
    public TurnHistoryService? TurnHistory { get; set; }

    public event Action<ChangeEntry, string>? Resolved;

    public ChangeEntry Record(GrokFileWriteEvent e)
    {
        // 同一文件多次写入合并成一条：保留最早的写前内容，Undo 才能一步回到本轮起点。
        var existing = Entries.LastOrDefault(x => string.Equals(x.Path, e.AbsolutePath, StringComparison.OrdinalIgnoreCase)
                                                  && x.Status == ChangeStatus.Pending);
        if (existing is not null)
        {
            var merged = new ChangeEntry(existing.Path, existing.BeforeText, e.After)
            {
                Source = existing.Source,
                Origin = existing.Origin,
                UndoAvailable = existing.UndoAvailable,
                UndoHint = existing.UndoHint,
            };
            var index = Entries.IndexOf(existing);
            Entries[index] = merged;
            return merged;
        }

        var entry = new ChangeEntry(e.AbsolutePath, e.Before, e.After)
        {
            Origin = "host-mcp",
            UndoAvailable = true,
        };
        Entries.Add(entry);
        return entry;
    }

    /// <summary>非 Git 工作区：整本台账都不提供 Undo（Keep 只收起条目）。</summary>
    public void MarkShadowUnavailable(string reason)
    {
        foreach (var entry in Entries)
        {
            if (entry.Status != ChangeStatus.Pending) continue;
            entry.UndoAvailable = false;
            entry.UndoHint = reason;
        }
    }

    /// <summary>Observed diff 的正文上限：再大只记条目与说明，不在这条路径上跑 LCS。</summary>
    private const int MaxObservedDiffChars = 2 * 1024 * 1024;

    /// <summary>
    /// 工具读取到的整文件内容：作为后续写 / 改的写前基线（关闭 ACP 反向 fs 后的 recent-read）。
    /// 只保留最近一次读取；写盘成功后由写管线更新。
    /// </summary>
    public void NoteRead(string path, string? content)
    {
        if (string.IsNullOrEmpty(path)) return;
        _snapshots.Set(path, content);
    }

    /// <summary>最近一次读取 / 写入留下的整文件基线（没有时返回 null）。</summary>
    public string? BaselineOf(string path) => string.IsNullOrEmpty(path) ? null : _snapshots.Get(path);

    /// <summary>
    /// 记录一次「从工具结果观察到」的写入（关闭 ACP 反向 fs 后的来源）。
    /// <paramref name="before"/> 为空表示只有修改片段、没有整文件基线：条目照常建（diff / 计数可用），
    /// 但整文件撤销会被拒绝。
    /// </summary>
    public ChangeEntry RecordObserved(string path, string? before, string? after, string source = "grok",
        bool outsideWorkspace = false)
    {
        var text = after ?? "";
        var existing = Entries.LastOrDefault(x =>
            string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase) && x.Status == ChangeStatus.Pending);

        var (entry, isNew) = existing is null
            ? (NewObserved(path, before, text, source, outsideWorkspace), true)
            : (MergeObserved(existing, before, text, source, outsideWorkspace), false);

        if (isNew) Entries.Add(entry);
        return entry;
    }

    /// <summary>
    /// 回合快照建立后按文件写台账：写前基线来自 prev 提交，撤销走后者的原始字节。
    /// 同一路径的旧工具条目被替换（Origin 取 turn-shadow，脚注写实际来源）。
    /// </summary>
    public ChangeEntry RecordTurnSnapshot(string absolutePath, string turnId, string prevCommit, string currCommit,
        bool existedBefore, string? before, string after)
    {
        var known = before is not null;
        var computeDiff = after.Length <= MaxObservedDiffChars;
        var entry = new ChangeEntry(absolutePath, before, after, known, "Turn snapshot", computeDiff)
        {
            Origin = "turn-shadow",
            TurnId = turnId,
            PrevCommit = prevCommit,
            CurrCommit = currCommit,
            ExistedBefore = existedBefore,
            UndoAvailable = true,
            UndoHint = "",
        };
        if (!computeDiff)
            entry.MarkDiffUnavailable($"Body is {after.Length / 1024} KB, over the diff limit; only the entry is kept. " +
                                      "Open the file to see the current content.");

        var existing = Entries.LastOrDefault(x =>
            string.Equals(x.Path, absolutePath, StringComparison.OrdinalIgnoreCase) && x.Status == ChangeStatus.Pending);
        if (existing is null) Entries.Add(entry);
        else Entries[Entries.IndexOf(existing)] = entry;
        return entry;
    }

    private static ChangeEntry NewObserved(string path, string? before, string after, string source,
        bool outsideWorkspace)
    {
        var known = before is not null;
        var entry = new ChangeEntry(path, before, after, known, source, computeDiff: known || after.Length <= MaxObservedDiffChars)
        {
            Origin = "tool-result",
            OutsideWorkspace = outsideWorkspace,
            UndoAvailable = false,
            UndoHint = outsideWorkspace ? "Undo is not available outside the workspace" : "Waiting for the turn snapshot to provide a full-file baseline",
        };
        if (!entry.DiffReady)
        {
            entry.MarkDiffUnavailable($"Body is {after.Length / 1024} KB, over the diff limit; " +
                                      "only the entry is kept. Open the file to see the current content.");
        }
        return entry;
    }

    private ChangeEntry MergeObserved(ChangeEntry existing, string? before, string after, string source,
        bool outsideWorkspace)
    {
        // 同一文件多次观察合并成一条：最早的写前内容优先（撤销回到本轮起点）。
        var baseline = existing.BeforeText ?? before;
        var known = existing.BaselineKnown || before is not null;
        var merged = new ChangeEntry(existing.Path, baseline, after, known, source,
            computeDiff: known || after.Length <= MaxObservedDiffChars)
        {
            ExternalEditsAbsorbed = existing.ExternalEditsAbsorbed,
            Origin = existing.Origin, TurnId = existing.TurnId, PrevCommit = existing.PrevCommit,
            CurrCommit = existing.CurrCommit, ExistedBefore = existing.ExistedBefore,
            OutsideWorkspace = existing.OutsideWorkspace || outsideWorkspace,
            UndoAvailable = existing.UndoAvailable,
            UndoHint = existing.UndoHint,
        };
        if (!merged.DiffReady)
        {
            merged.MarkDiffUnavailable($"Body is {after.Length / 1024} KB, over the diff limit; " +
                                       "only the entry is kept. Open the file to see the current content.");
        }
        var index = Entries.IndexOf(existing);
        if (index >= 0) Entries[index] = merged;
        return merged;
    }

    public async Task KeepAsync(ChangeEntry entry)
    {
        // 重复点击「保留」不再重复写决策记忆。
        if (entry.Status == ChangeStatus.Kept) return;
        entry.Status = ChangeStatus.Kept;
        entry.Note = "Kept";

        await Task.CompletedTask.ConfigureAwait(false);
        Resolved?.Invoke(entry, $"Kept changes in {entry.FileName} (+{entry.Added} -{entry.Removed})");
    }

    public async Task UndoAsync(ChangeEntry entry)
    {
        if (entry.OutsideWorkspace)
        {
            Conflict(entry, "Undo is not available outside the workspace");
            return;
        }
        if (entry.Origin == "turn-shadow")
        {
            await UndoFromTurnAsync(entry).ConfigureAwait(false);
            return;
        }
        if (!entry.UndoAvailable)
        {
            Conflict(entry, entry.UndoHint.Length > 0 ? entry.UndoHint : "Full-file undo is unavailable");
            return;
        }
        if (!entry.BaselineKnown)
        {
            Conflict(entry, "No pre-write baseline (the tool result only provided a patch); full-file undo is unavailable. Revert hunk by hunk or resolve manually.");
            return;
        }
        try
        {
            var disk = ReadDisk(entry.Path);
            if (disk.Error is not null)
            {
                Conflict(entry, "Failed to read from disk: " + disk.Error);
                return;
            }
            if (entry.ExternalEditsAbsorbed)
            {
                Conflict(entry, "The file has external changes (absorbed by hunk reverts); full-file undo was not applied (revert hunk by hunk or merge manually)");
                return;
            }

            if (entry.BeforeText is null)
            {
                if (!disk.Exists)
                {
                    entry.Status = ChangeStatus.Undone;
                    entry.Note = "File no longer exists";
                    Resolved?.Invoke(entry, $"Reverted {entry.FileName} (the file no longer exists)");
                    return;
                }
                // 新文件删除同样要确认磁盘上还是本次写入的内容：被继续编辑的文件不能直接删掉。
                if (!SameLines(disk.Text, entry.After))
                {
                    Conflict(entry, "The file was modified externally after the write; it was not deleted");
                    return;
                }
                // 删除前紧邻地再读一次：File.Delete 没有写管线那样的守卫，窗口只能这样收窄。
                var again = ReadDisk(entry.Path);
                if (again.Error is not null || !again.Exists || !SameLines(again.Text, entry.After))
                {
                    Conflict(entry, "The file changed again after verification; it was not deleted");
                    return;
                }
                WorkspaceStore.Delete(entry.Path);
            }
            else
            {
                if (!disk.Exists)
                {
                    Conflict(entry, "The file was deleted externally; undo was not applied (it is not recreated from stale content)");
                    return;
                }
                if (!SameLines(disk.Text, entry.After))
                {
                    Conflict(entry, "The file was modified externally after the write; undo was not applied (merge manually)");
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
                    Conflict(entry, "The file changed again after verification; undo was not applied (retry or merge manually)");
                    return;
                }
            }

            entry.Status = ChangeStatus.Undone;
            entry.Note = "Reverted";
            Resolved?.Invoke(entry, $"Reverted {entry.FileName}");
        }
        catch (Exception ex)
        {
            entry.Status = ChangeStatus.Failed;
            entry.Note = "Undo failed: " + ex.Message;
            Resolved?.Invoke(entry, $"Failed to revert {entry.FileName}: {ex.Message}");
        }
    }

    /// <summary>turn-shadow 条目：直接按影子快照的 prev 字节撤销（保留 BOM / 换行 / 编码）。</summary>
    private async Task UndoFromTurnAsync(ChangeEntry entry)
    {
        if (TurnHistory is null || entry.PrevCommit.Length == 0 && entry.CurrCommit.Length == 0)
        {
            Conflict(entry, "The turn snapshot is unavailable; undo was not applied");
            return;
        }
        try
        {
            var relative = Path.GetRelativePath(_cwd, entry.Path).Replace('\\', '/');
            var (ok, message) = await TurnHistory.UndoFileAsync(entry.PrevCommit, entry.CurrCommit,
                relative, entry.ExistedBefore).ConfigureAwait(false);
            if (!ok)
            {
                Conflict(entry, message);
                return;
            }
            entry.Status = ChangeStatus.Undone;
            entry.Note = "Reverted";
            Resolved?.Invoke(entry, message);
        }
        catch (Exception ex)
        {
            entry.Status = ChangeStatus.Failed;
            entry.Note = "Undo failed: " + ex.Message;
            Resolved?.Invoke(entry, $"Failed to revert {entry.FileName}: {ex.Message}");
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
                hunk.Note = "Failed to read from disk: " + disk.Error;
                return entry;
            }
            if (!disk.Exists)
            {
                hunk.Note = "The file was deleted externally; revert was not applied";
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
                var text = line.Content;
                switch (line.Kind)
                {
                    case "del":
                        updated.Add(text);
                        break;
                    case "add":
                        addSeen++;
                        if (cursor >= current.Count || !string.Equals(current[cursor], text, StringComparison.Ordinal))
                        {
                            hunk.Note = "This hunk changed externally after the write or moved; revert was not applied";
                            return entry;
                        }
                        cursor++;
                        break;
                    default:
                        if (cursor >= current.Count)
                        {
                            hunk.Note = "The file is shorter than recorded; revert was not applied (check manually)";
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
                    hunk.Note = $"This hunk moved (context matched {ctxMatched}/{ctxSeen}); revert was not applied";
                    return entry;
                }
                if (ctxSeen == 0 && externalEdits)
                {
                    hunk.Note = "This hunk has no context to verify and the file changed externally; revert was not applied";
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
                hunk.Note = "The file changed again after verification; revert was not applied (retry)";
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
                fresh.Note = "Fully reverted";
            }
            var index = Entries.IndexOf(entry);
            if (index >= 0) Entries[index] = fresh;
            Resolved?.Invoke(fresh, $"Reverted hunk {hunk.Header} ({entry.FileName})");
            return fresh;
        }
        catch (Exception ex)
        {
            hunk.Note = "Hunk revert failed: " + ex.Message;
            Resolved?.Invoke(entry, $"Failed to revert a hunk in {entry.FileName}: {ex.Message}");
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
            if (!WorkspaceStore.FileExists(path)) return new DiskState(false, "", null);
            var text = DiskText.ReadOrNull(path);
            return text is null
                ? new DiskState(false, "", "Cannot decode the file content")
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
        entry.Note = "Conflict: " + reason;
        Resolved?.Invoke(entry, $"Undo for {entry.FileName} was not applied: {reason}");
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
