using Coax.Acp;

namespace Coax.Desktop.ViewModels;

/// <summary>可快照的行种类。批行 / 截断组是渲染容器，不进 <see cref="SessionRuntime.Rows"/>，无需快照。</summary>
public enum RowSnapshotKind
{
    User,
    Assistant,
    Thought,
    Tool,
    Plan,
    System,
    Log,
    Error,
    /// <summary>自动化运行事件（对齐 ChatACP validation-event 行）。</summary>
    Automation,
    /// <summary>Grok 上下文压缩卡（auto_compact_completed + 磁盘 checkpoint 摘要）。</summary>
    Compaction,
}

/// <summary>工具段的最小副本（标签 / 种类 / 正文 / 图片路径）。</summary>
public sealed record ToolSectionSnapshot(string Label, string Kind, string Body, string? ImagePath,
    string? RawBody = null);

/// <summary>用户消息附图的回显信息：只留路径 / MIME / 字节数，base64 在裁剪时释放。</summary>
public sealed record ImageRefSnapshot(string FilePath, string MimeType, long Bytes);

/// <summary>计划条目副本（不持有 <see cref="PlanEntryViewModel"/>，重建时新建实例）。</summary>
public sealed record PlanEntrySnapshot(string Content, string Status, string Priority);

/// <summary>
/// 行的可重建副本（正文与元信息）。行对象（批容器 / 段 / 图片）在裁剪时释放；
/// 副本用于单测 / 诊断与折叠回归，产品不再把它落成第二份会话历史。
/// </summary>
public sealed record RowSnapshot
{
    public required RowSnapshotKind Kind { get; init; }

    /// <summary>到达序号（<see cref="TranscriptRow.Seq"/>）：探针与单测按它核对行序。</summary>
    public int Seq { get; init; }

    /// <summary>正文（用户 / 助手 / 思考 / 系统 / 事件 / 错误）。</summary>
    public string Text { get; init; } = "";

    public FoldMode FoldMode { get; init; }

    // ── 工具行 ──
    public string CallId { get; init; } = "";
    public string Name { get; init; } = "";
    public string KindTag { get; init; } = "";
    public string Title { get; init; } = "";
    public string Status { get; init; } = "";
    public string Path { get; init; } = "";
    public IReadOnlyList<ToolSectionSnapshot> Sections { get; init; } = [];

    /// <summary>
    /// 工具正文全文的落盘位置（仅在正文超过内存上限时存在）。
    /// 落盘文件随行对象生命周期管理，按这个路径回读全文，不退回到 64K 内联截断。
    /// </summary>
    public string? OutputPath { get; init; }

    /// <summary>工具正文全文的字符数（<see cref="OutputPath"/> 为空时不使用）。</summary>
    public int OutputLength { get; init; }

    // ── 用户附图 / 计划行 / 事件分类 ──
    public IReadOnlyList<ImageRefSnapshot> Images { get; init; } = [];
    public IReadOnlyList<PlanEntrySnapshot> PlanEntries { get; init; } = [];
    public string Category { get; init; } = "event";
    /// <summary>自动化事件级别（success / error / warn / info）。</summary>
    public string Level { get; init; } = "info";

    /// <summary>本行正文的字符量（与 <see cref="TranscriptRow.EstimatedChars"/> 同口径，供行预算使用）。</summary>
    public int Chars { get; init; }

    // ── 上下文压缩卡 ──
    public long TokensBefore { get; init; }
    public long TokensAfter { get; init; }
    public long ElapsedMs { get; init; }
    public string Summary { get; init; } = "";
    public bool Pending { get; init; }
    public string? MemoryPath { get; init; }
    public bool IsOpen { get; init; }

    /// <summary>把快照复活成行：折叠态、工具段与计划条目都按裁剪时的读数恢复。</summary>
    public TranscriptRow Restore() => Kind switch
    {
        RowSnapshotKind.User => RestoreUser(),
        RowSnapshotKind.Assistant => new AssistantRow(Text),
        RowSnapshotKind.Thought => RestoreThought(),
        RowSnapshotKind.Tool => RestoreTool(),
        RowSnapshotKind.Plan => new PlanRow(
            PlanEntries.Select(p => new PlanEntryViewModel(p.Content, p.Status, p.Priority))),
        RowSnapshotKind.Log => new LogRow(Text, Category),
        RowSnapshotKind.Error => new ErrorRow(Text),
        RowSnapshotKind.Automation => new AutomationEventRow(Text, Level),
        RowSnapshotKind.Compaction => new CompactionRow(
            TokensBefore >= 0 ? TokensBefore : null,
            TokensAfter >= 0 ? TokensAfter : null,
            ElapsedMs >= 0 ? ElapsedMs : null,
            Pending, Summary, MemoryPath) { IsOpen = IsOpen },
        _ => new SystemRow(Text),
    };

    private UserRow RestoreUser()
    {
        var images = Images.Select(i =>
        {
            var image = new ImageAttachment(i.FilePath, i.MimeType, "", i.Bytes);
            image.BeginLoadThumb();
            return image;
        }).ToList();
        return new UserRow(Text, images);
    }

    private ThoughtRow RestoreThought()
    {
        // timed:false：回放行没有起止台账，不补造思考时长。
        return new ThoughtRow(Text, timed: false) { FoldMode = FoldMode, IsRunning = false };
    }

    private ToolRow RestoreTool()
    {
        var row = new ToolRow(CallId, Name, KindTag, Title)
        {
            Status = Status,
            Path = Path,
            FoldMode = FoldMode,
        };
        foreach (var section in Sections)
        {
            var restored = new ToolSection(section.Label, section.Kind, section.Body, section.ImagePath);
            restored.SetRawBody(section.RawBody);
            row.Sections.Add(restored);
        }
        row.DiffSection = row.FindSection("diff");
        row.OutputSection = row.FindSection("output");
        row.ImageSection = row.FindSection("image");
        // 全文按快照记下的落盘位置回读；文件缺失时退回内联段（截断到 64K）。
        if (OutputPath is { Length: > 0 } path && System.IO.File.Exists(path))
            row.AdoptSpilledOutput(path, OutputLength);
        else if (row.OutputSection?.Body is { Length: > 0 } body)
            row.SetFullOutput(body);
        row.RefreshPreview();
        return row;
    }
}
