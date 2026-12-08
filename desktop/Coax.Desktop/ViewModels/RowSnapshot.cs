using Coax.Acp;

namespace Coax.Desktop.ViewModels;

/// <summary>可归档的行种类。批行 / 截断组是渲染容器，不进 <see cref="SessionRuntime.Rows"/>，无需快照。</summary>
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
}

/// <summary>工具段的最小副本（标签 / 种类 / 正文 / 图片路径）。</summary>
public sealed record ToolSectionSnapshot(string Label, string Kind, string Body, string? ImagePath);

/// <summary>用户消息附图的回显信息：只留路径 / MIME / 字节数，base64 在裁剪时释放。</summary>
public sealed record ImageRefSnapshot(string FilePath, string MimeType, long Bytes);

/// <summary>计划条目副本（不持有 <see cref="PlanEntryViewModel"/>，重建时新建实例）。</summary>
public sealed record PlanEntrySnapshot(string Content, string Status, string Priority);

/// <summary>
/// 被行数 / 正文预算裁掉的一行：只保留重建所需的正文与元信息。
/// 行对象（批容器 / 段 / 图片）在裁剪时释放；用户点「显示更早」时按页复活成
/// <see cref="TranscriptRow"/> 并重新插到 <see cref="SessionRuntime.Rows"/> 头部。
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
    /// 归档时文件由 <see cref="SessionArchive"/> 接管，恢复时按这个路径回读全文，
    /// 不再退回到被 64K 内联上限截断的段正文。
    /// </summary>
    public string? OutputPath { get; init; }

    /// <summary>工具正文全文的字符数（<see cref="OutputPath"/> 为空时不使用）。</summary>
    public int OutputLength { get; init; }

    // ── 用户附图 / 计划行 / 事件分类 ──
    public IReadOnlyList<ImageRefSnapshot> Images { get; init; } = [];
    public IReadOnlyList<PlanEntrySnapshot> PlanEntries { get; init; } = [];
    public string Category { get; init; } = "event";

    /// <summary>本行正文的字符量（与 <see cref="TranscriptRow.EstimatedChars"/> 同口径，供档案预算使用）。</summary>
    public int Chars { get; init; }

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
            row.Sections.Add(new ToolSection(section.Label, section.Kind, section.Body, section.ImagePath));
        row.DiffSection = row.FindSection("diff");
        row.OutputSection = row.FindSection("output");
        row.ImageSection = row.FindSection("image");
        // 全文按归档时记下的落盘位置回读；文件缺失时退回内联段（截断到 64K）。
        if (OutputPath is { Length: > 0 } path && System.IO.File.Exists(path))
            row.AdoptSpilledOutput(path, OutputLength);
        else if (row.OutputSection?.Body is { Length: > 0 } body)
            row.SetFullOutput(body);
        row.RefreshPreview();
        return row;
    }
}
