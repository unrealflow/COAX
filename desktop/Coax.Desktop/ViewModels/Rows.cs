using System.Collections.ObjectModel;
using System.ComponentModel;
using ChatACP.WorkerServer.Core.Text;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 会话流行基类。布局对标 ChatACP <c>next.css</c> 的 <c>.spine-row</c>：
/// 左侧 26px 竖轨 + 类型珠（kind），右侧 40px 状态栏（state），中间内容。
/// <see cref="Spine"/> 为 true 的行走这套三列网格；气泡行（你/助手）走整宽对齐。
/// </summary>
public abstract partial class TranscriptRow : ObservableObject
{
    /// <summary>珠子类型，决定珠子的强调色：read / list / search / write / execute / think / delete / ""。</summary>
    public virtual string Kind => "";

    /// <summary>是否套用 spine 三列布局（思考行与工具行）。</summary>
    public virtual bool Spine => false;

    /// <summary>aria 式的行标签，供无障碍与截图核对。</summary>
    public abstract string Role { get; }

    /// <summary>复制反馈态（nx `.msg-copy.copied{opacity:.9;color:ok}`）。</summary>
    [ObservableProperty]
    private bool _copied;

    /// <summary>行被会话流丢弃时释放部署在行上的图片（G4：此前没有释放路径）。</summary>
    public virtual void Dispose()
    {
    }
}

// ───────────────────────────── 气泡行 ─────────────────────────────

/// <summary>
/// 流式行：分片先攒进 StringBuilder，按时间片一次性写回 Text（G4）。
/// 逐 chunk 做 `Text += chunk` 会每片复制整串，长回合退化成二次方拷贝。
/// </summary>
public interface IStreamingRow
{
    void AppendStreaming(string chunk);

    /// <summary>把攒下的分片写回 <c>Text</c>；文本长度没变时不动（不触发重建）。</summary>
    void FlushStreaming();
}

/// <summary>
/// 单行字符上限：会话行数上限（20000 行）不约束单行字节数，一次巨大工具输出 / 循环打印
/// 可以把一行做成几十 MB。超限只截断这一行并留可见标记，不丢整条消息。
/// </summary>
public static class StreamCap
{
    public const int MaxChars = SessionRuntime.MaxRowChars;

    public const string Marker = "\n\n…（已截断：超过单行字符上限）";

    public static void Append(System.Text.StringBuilder sink, string chunk, ref bool truncated)
    {
        if (truncated || chunk.Length == 0) return;
        var room = MaxChars - sink.Length;
        if (room <= 0)
        {
            truncated = true;
            sink.Append(Marker);
            return;
        }
        if (chunk.Length <= room)
        {
            sink.Append(chunk);
            return;
        }
        sink.Append(chunk, 0, room);
        truncated = true;
        sink.Append(Marker);
    }
}

public sealed partial class UserRow : TranscriptRow, IStreamingRow
{
    private readonly System.Text.StringBuilder _stream = new();
    private bool _truncated;

    public UserRow(string text, IReadOnlyList<ImageAttachment>? images = null)
    {
        text = AnsiText.Strip(text);
        if (text.Length > StreamCap.MaxChars)
        {
            text = text[..StreamCap.MaxChars] + StreamCap.Marker;
            _truncated = true;
        }
        _text = text;
        _stream.Append(text);
        Images = new ObservableCollection<ImageAttachment>(images ?? []);
    }

    /// <inheritdoc />
    public void AppendStreaming(string chunk) => StreamCap.Append(_stream, chunk, ref _truncated);

    /// <inheritdoc />
    public void FlushStreaming()
    {
        var text = AnsiText.Strip(_stream.ToString());
        if (text.Length == Text.Length) return;
        Text = text;
    }

    [ObservableProperty]
    private string _text;

    /// <summary>这条消息带出去的附图：气泡里回显缩略图（V3.4）。</summary>
    public ObservableCollection<ImageAttachment> Images { get; }

    public bool HasImages => Images.Count > 0;

    public bool HasText => Text.Length > 0;

    public override string Role => "user";

    partial void OnTextChanged(string value) => OnPropertyChanged(nameof(HasText));
}

public sealed partial class AssistantRow : TranscriptRow, IStreamingRow
{
    private readonly System.Text.StringBuilder _stream = new();
    private bool _truncated;

    public AssistantRow(string text)
    {
        text = AnsiText.Strip(text);
        if (text.Length > StreamCap.MaxChars)
        {
            text = text[..StreamCap.MaxChars] + StreamCap.Marker;
            _truncated = true;
        }
        _text = text;
        _stream.Append(text);
        SplitStreaming();
    }

    /// <inheritdoc />
    public void AppendStreaming(string chunk) => StreamCap.Append(_stream, chunk, ref _truncated);

    /// <inheritdoc />
    public void FlushStreaming()
    {
        var text = AnsiText.Strip(_stream.ToString());
        if (text.Length == Text.Length) return;
        Text = text;
    }

    [ObservableProperty]
    private string _text;

    public override string Role => "agent";

    /// <summary>已封口部分（以空行分段、不在代码围栏内）：流式期间这段文本不再变化，</summary>
    /// <remarks>MarkdownBlock 因此不会重建已渲染的块（V2.7）。</remarks>
    public string BodyText { get; private set; } = "";

    /// <summary>尾部未封口部分：流式期间只走纯文本控件，不再每 chunk 重建 Markdown 树。</summary>
    public string TailText { get; private set; } = "";

    public bool HasTail => TailText.Length > 0;

    partial void OnTextChanged(string value) => SplitStreaming();

    private void SplitStreaming()
    {
        var (body, tail) = StreamingMarkdown.Split(Text);
        if (body != BodyText)
        {
            BodyText = body;
            OnPropertyChanged(nameof(BodyText));
        }
        if (tail == TailText) return;
        TailText = tail;
        OnPropertyChanged(nameof(TailText));
        OnPropertyChanged(nameof(HasTail));
        // 取证：流式期间尾部确实走纯文本支路（V2.7）；只记第一帧，避免每 chunk 写盘。
        if (tail.Length > 0 && !_tailMarked)
        {
            _tailMarked = true;
            Coax.Desktop.Services.StartTrace.Mark(
                $"assistant.tail len={tail.Length} body={body.Length} text={Text.Length}");
        }
    }

    private bool _tailMarked;

    /// <summary>回合收尾：尾部并入正文，在同一个气泡容器里一次性定稿。</summary>
    public void FinalizeStreaming()
    {
        if (TailText.Length == 0) return;
        BodyText = Text;
        TailText = "";
        OnPropertyChanged(nameof(BodyText));
        OnPropertyChanged(nameof(TailText));
        OnPropertyChanged(nameof(HasTail));
        Coax.Desktop.Services.StartTrace.Mark($"assistant.finalize len={Text.Length}");
    }
}

/// <summary>
/// 流式正文切分：在空行处分段，代码围栏（```）内部不切。
/// 已封口段交给 MarkdownBlock（文本不变即不重建），尾部交给纯文本。
/// </summary>
public static class StreamingMarkdown
{
    public static (string Body, string Tail) Split(string text)
    {
        if (text.Length == 0) return ("", "");
        var lines = text.Split('\n');
        var inFence = false;
        var lastClosed = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal)) inFence = !inFence;
            if (!inFence && lines[i].Trim().Length == 0) lastClosed = i;
        }
        if (lastClosed < 0) return ("", text);
        if (lastClosed >= lines.Length - 1) return (text, "");
        var body = string.Join("\n", lines, 0, lastClosed + 1);
        var tail = string.Join("\n", lines, lastClosed + 1, lines.Length - lastClosed - 1);
        return (body, tail);
    }
}

// ───────────────────────────── 思考行 ─────────────────────────────

public sealed partial class ThoughtRow : TranscriptRow, IStreamingRow
{
    private readonly System.Text.StringBuilder _stream = new();
    private bool _truncated;
    private readonly DateTime? _startedAt;
    private DateTime? _endedAt;

    public ThoughtRow(string text, bool timed = true)
    {
        text = AnsiText.Strip(text);
        if (text.Length > StreamCap.MaxChars)
        {
            text = text[..StreamCap.MaxChars] + StreamCap.Marker;
            _truncated = true;
        }
        _text = text;
        _stream.Append(text);
        if (timed) _startedAt = DateTime.UtcNow;
    }

    /// <inheritdoc />
    public void AppendStreaming(string chunk) => StreamCap.Append(_stream, chunk, ref _truncated);

    /// <inheritdoc />
    public void FlushStreaming()
    {
        var text = AnsiText.Strip(_stream.ToString());
        if (text.Length == Text.Length) return;
        Text = text;
    }

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isRunning = true;

    public override string Kind => "think";

    public override bool Spine => true;

    public override string Role => "thought";

    /// <summary>思考时长（秒）；回放的行没有起止台账，返回 null，不补造时长。</summary>
    public double? DurationSeconds =>
        _startedAt is { } start && _endedAt is { } end ? (end - start).TotalSeconds : null;

    /// <summary>结束思考段（正文开始 / 工具调用 / 新一轮思考都会收束当前行）。</summary>
    public void MarkDone()
    {
        if (_endedAt is not null) return;
        _endedAt = DateTime.UtcNow;
        IsRunning = false;
        OnPropertyChanged(nameof(HeadText));
    }

    /// <summary>折叠态预览：流式中显示最新输出（尾部），结束后显示开头。</summary>
    public string Preview
    {
        get
        {
            var line = Text.Replace('\n', ' ').Trim();
            if (!IsRunning && line.Length > 72) return line[..72] + "…";
            return line.Length <= 72 ? line : "…" + line[^72..];
        }
    }

    public string HeadText => IsRunning
        ? "思考中"
        : DurationSeconds is { } seconds
            ? $"思考 {seconds:0}s"
            : "思考过程";

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    partial void OnTextChanged(string value) => OnPropertyChanged(nameof(Preview));
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(HeadText));
}

// ───────────────────────────── 工具行 ─────────────────────────────

public sealed partial class ToolSection : ObservableObject
{
    public ToolSection(string label, string kind, string body, string? imagePath = null)
    {
        Label = label;
        Kind = kind;
        Body = body;
        IsJson = LooksLikeJson(body);
        // 解码不占 UI 线程（G4）：先在后台按宽度缩放，完成后再换入缩略图。
        _ = LoadImageAsync(imagePath, body);
    }

    public string Label { get; }
    public string Kind { get; }
    public string Body { get; }

    /// <summary>正文是完整 JSON 对象 / 数组（V2.10）：详情改走缩进树，不再铺原始大括号文本。</summary>
    public bool IsJson { get; }

    public bool HasBody => Body.Length > 0;

    /// <summary>非 JSON 正文才交给 <c>CodeText</c>；JSON 由 <c>JsonTree</c> 单独渲染。</summary>
    public bool ShowRawBody => HasBody && !IsJson;

    /// <summary>工具输出里的图片（V3.6）：先看本地文件，再看正文里的 data URI。</summary>
    [ObservableProperty]
    private Avalonia.Media.Imaging.Bitmap? _image;

    public bool HasImage => Image is not null;

    /// <summary>行被丢弃时释放解码后的缩略图。</summary>
    public void DisposeImage()
    {
        var image = Image;
        Image = null;
        image?.Dispose();
    }

    /// <summary>工具行缩略图：走有界解码管道，失败只影响缩略图（G4 / G8）。</summary>
    private async Task LoadImageAsync(string? path, string body)
    {
        try
        {
            if (path is { Length: > 0 } && File.Exists(path) && AgentContentPolicy.IsImageExtension(path))
            {
                if (!AgentContentPolicy.AllowImagePath(path, null, out var why))
                {
                    Coax.Desktop.Services.StartTrace.Mark($"tool.image.reject '{why}'");
                    return;
                }
                var bitmap = await ImageDecoder.DecodeToWidthAsync(path).ConfigureAwait(true);
                if (bitmap is not null) Image = bitmap;
                return;
            }

            const string mark = "data:image/";
            var at = body.IndexOf(mark, StringComparison.Ordinal);
            // 超大正文（整段 base64）不在这里解码：缩略图收益小于一次性内存峰值。
            if (at < 0 || body.Length > 8_000_000) return;
            var comma = body.IndexOf(',', at);
            if (comma < 0) return;
            var rest = body[(comma + 1)..];
            var end = rest.IndexOfAny(['"', ')', ']', ' ', '\n', '\r']);
            var b64 = end > 0 ? rest[..end] : rest;
            var decoded = await Task.Run(() => ImageDecoder.DecodeBase64(b64)).ConfigureAwait(true);
            if (decoded is not null) Image = decoded;
        }
        catch (Exception)
        {
            // 图片解码失败只影响缩略图，正文照常显示。
        }
    }

    /// <summary>只认完整对象 / 数组：散落的 token 集合不能当 JSON 卡渲染。</summary>
    private static bool LooksLikeJson(string body)
    {
        var trimmed = body.AsSpan().TrimStart();
        if (trimmed.Length < 2 || (trimmed[0] != '{' && trimmed[0] != '[')) return false;
        if (body.Length > 256 * 1024) return false;
        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(body);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>工具行按路径补图片段的判定（V3.6）。</summary>
    internal static bool LooksLikeImage(string path) => AgentContentPolicy.IsImageExtension(path);
}

public sealed partial class ToolRow : TranscriptRow
{
    public ToolRow(string callId, string name, string kind, string title)
    {
        CallId = callId;
        Name = name;
        _kindTag = string.IsNullOrWhiteSpace(kind) ? "other" : kind;
        _title = title;
    }

    public string CallId { get; }

    public string Name { get; }

    [ObservableProperty]
    private string _kindTag;

    public override string Kind => KindTag;

    public override bool Spine => true;

    public override string Role => "tool";

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _status = "in_progress";

    [ObservableProperty]
    private bool _isExpanded;

    /// <summary>
    /// 工具调用的目标路径（nx <c>Lue</c>：<c>locations[0]</c> 优先，其次 rawInput 的
    /// path/file_path/target_file…）。拿到路径且未失败的行在 nx 里是
    /// <c>tool-row--action</c>：整行是按钮，不展开、不画箭头。
    /// </summary>
    [ObservableProperty]
    private string _path = "";

    public ObservableCollection<ToolSection> Sections { get; } = [];

    public override void Dispose()
    {
        foreach (var section in Sections) section.DisposeImage();
        base.Dispose();
    }

    /// <summary>工具调用首次出现的时刻（trajectory 时间线）。</summary>
    public DateTime StartedAt { get; } = DateTime.Now;

    public override string ToString() => Title;

    // ── 状态栏（ChatACP 的 .spine-status 固定右列）──

    // nx ToolStatus（Transcript.tsx 的 `Yw`）按状态原文分派：
    //   completed|done|success|ok → 绿圆勾；error|failed → 红圆叉；
    //   pending|running|in_progress → 旋转 loader；cancelled|canceled|aborted → 弱化圆减号；
    //   其余非空状态直接把原文当文本显示；空状态整栏不画。
    public bool IsRunning => Status is "in_progress" or "pending" or "";

    public bool IsCompleted => Status is "completed" or "done" or "success" or "ok";

    public bool IsFailed => Status is "failed" or "error";

    public bool IsCancelled => Status is "cancelled" or "canceled" or "aborted";

    public bool IsUnknownStatus =>
        !string.IsNullOrEmpty(Status) && !IsRunning && !IsCompleted && !IsFailed && !IsCancelled;

    public string StatusText => IsRunning ? "运行中"
        : IsFailed ? "失败"
        : IsCancelled ? "已取消"
        : IsCompleted ? "完成"
        : Status;

    public bool HasSections => Sections.Count > 0;

    // 珠子按类型着色（ChatACP 把 kind 色画在 2px 左边框上，这里画在珠子上）。
    public bool BeadRead => KindTag is "read" or "list";
    public bool BeadSearch => KindTag is "search" or "fetch";
    public bool BeadWrite => KindTag is "edit" or "write";
    public bool BeadExecute => KindTag is "execute" or "delete" or "run";

    partial void OnKindTagChanged(string value)
    {
        OnPropertyChanged(nameof(BeadRead));
        OnPropertyChanged(nameof(BeadSearch));
        OnPropertyChanged(nameof(BeadWrite));
        OnPropertyChanged(nameof(BeadExecute));
        OnPropertyChanged(nameof(Kind));
    }

    public string SummaryLine => $"{KindTag} · {Title}";

    /// <summary>路径行（见 <see cref="Path"/>）：nx 的条件是 <c>path && status!=="failed"</c>。</summary>
    public bool IsPathAction => Path.Length > 0 && !IsFailed;

    /// <summary>nx 只在可展开的工具行上画 chevron；路径行整行是按钮，没有箭头。</summary>
    public bool ShowsChevron => !IsPathAction;

    /// <summary>路径行被点击（nx 的 <c>Re.openFile</c> / <c>Re.openDiff</c>），由宿主决定开哪个面。</summary>
    public event Action<ToolRow>? Activated;

    [RelayCommand]
    private void Toggle()
    {
        // nx：带路径且未失败 → tool-row--action，点击直接开文件 / Diff，没有展开态。
        if (IsPathAction)
        {
            Activated?.Invoke(this);
            return;
        }
        if (HasSections) IsExpanded = !IsExpanded;
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsCancelled));
        OnPropertyChanged(nameof(IsUnknownStatus));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsPathAction));
        OnPropertyChanged(nameof(ShowsChevron));
    }

    partial void OnPathChanged(string value)
    {
        // 路径行没有展开态（nx 直接 return 掉 detail 分支），路径后到时收回已展开的面板。
        if (IsPathAction) IsExpanded = false;
        OnPropertyChanged(nameof(IsPathAction));
        OnPropertyChanged(nameof(ShowsChevron));
    }
}

/// <summary>
/// 连续同类工具行的合并行（nx `.spine-row.tool-row--batch`）。
/// 折叠时只留一行摘要（`查看 N 个文件` / `执行 N 条命令`）与右栏状态；
/// 展开后按 `.tool-batch-list` 的紧凑样式逐条列出（16px 珠列、无连接线、11px 弱化标签）。
/// </summary>
public sealed partial class ToolBatchRow : TranscriptRow
{
    public ToolBatchRow(string family) => Family = family;

    /// <summary>nx 的分批族：read|list|search|fetch 归一批，execute 单独一批，其余工具不参与合并。</summary>
    public static string? FamilyOf(string kindTag) => kindTag switch
    {
        "read" or "list" or "search" or "fetch" => "view",
        "execute" => "exec",
        _ => null,
    };

    public string Family { get; }

    public ObservableCollection<ToolRow> Items { get; } = [];

    public override string Role => "tool-batch";

    [ObservableProperty]
    private bool _isOpen;

    /// <summary>
    /// nx 的摘要文案：查看族取「查看 N 个文件」（N 先取 read 的条数，没有 read 时取总条数），
    /// execute 取「执行 N 条命令」，其余兜底「kind × N」。
    /// </summary>
    public string Label
    {
        get
        {
            if (Family == "view")
            {
                var reads = Items.Count(i => i.KindTag == "read");
                return $"查看 {(reads > 0 ? reads : Items.Count)} 个文件";
            }

            if (Family == "exec") return $"执行 {Items.Count} 条命令";
            return $"{(Items.Count > 0 ? Items[0].KindTag : "tool")} × {Items.Count}";
        }
    }

    /// <summary>批内首条的 kind：批行珠子与折叠箭头都按它取图标。</summary>
    public string KindTag => Items.Count > 0 ? Items[0].KindTag : "other";

    public bool BeadRead => Items.Count > 0 && Items[0].BeadRead;

    public bool BeadSearch => Items.Count > 0 && Items[0].BeadSearch;

    public bool BeadWrite => Items.Count > 0 && Items[0].BeadWrite;

    public bool BeadExecute => Items.Count > 0 && Items[0].BeadExecute;

    // nx 的批状态：任一失败即失败，否则任一进行中即进行中，全部完成才算完成。
    public bool IsFailed => Items.Any(i => i.IsFailed);

    public bool IsRunning => !IsFailed && Items.Any(i => i.IsRunning);

    public bool IsCompleted => !IsFailed && !IsRunning && Items.Count > 0 && Items.All(i => i.IsCompleted);

    public string StatusText => IsFailed ? "失败" : IsRunning ? "运行中" : IsCompleted ? "完成" : "";

    public void Add(ToolRow row)
    {
        Attach(row);
        Items.Add(row);
        Refresh();
    }

    public void Insert(int index, ToolRow row)
    {
        Attach(row);
        Items.Insert(index, row);
        Refresh();
    }

    public bool Remove(TranscriptRow row)
    {
        if (row is not ToolRow tool || !Items.Remove(tool)) return false;
        Refresh();
        return true;
    }

    [RelayCommand]
    private void Toggle() => IsOpen = !IsOpen;

    private void Attach(ToolRow row) => row.PropertyChanged += OnItemChanged;

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolRow.Status)) Refresh();
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(KindTag));
        OnPropertyChanged(nameof(BeadRead));
        OnPropertyChanged(nameof(BeadSearch));
        OnPropertyChanged(nameof(BeadWrite));
        OnPropertyChanged(nameof(BeadExecute));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(StatusText));
    }
}

/// <summary>
/// worker 的一个会话标签（nx `.session-tab`：12px、padding 2/8、圆角 999、
/// fg 14% 描边 + 弱化字色，active = accent 55% 描边 + accent 16% 底 + accent 字色 + 600）。
/// </summary>
public sealed partial class WorkerSessionTabRow : ObservableObject
{
    public WorkerSessionTabRow(string localId, string? title, string status, bool busy, bool pendingPermission,
        bool isActive)
    {
        LocalId = localId;
        _title = title ?? "";
        _statusText = status;
        _busy = busy;
        _pendingPermission = pendingPermission;
        _isActive = isActive;
    }

    public string LocalId { get; }

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _statusText;

    [ObservableProperty]
    private bool _busy;

    [ObservableProperty]
    private bool _pendingPermission;

    [ObservableProperty]
    private bool _isActive;

    /// <summary>标签文案：标题优先，缺失时取本地 id 前 10 位（nx 的 <c>title ?? localId.slice(0,10)</c>）。</summary>
    public string Label => Title.Length > 0
        ? Title
        : LocalId.Length > 10 ? LocalId[..10] : LocalId;

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(Label));
}

// ───────────────────────────── 系统 / 事件 / 错误行 ─────────────────────────────

public sealed partial class SystemRow(string text) : TranscriptRow
{
    public string Text { get; } = text;

    public override string Role => "system";
}

public sealed partial class LogRow(string text, string category = "event") : TranscriptRow
{
    public string Text { get; } = text;

    public string Category { get; } = category;

    public override string Role => "log";
}

public sealed partial class ErrorRow(string text) : TranscriptRow
{
    public string Text { get; } = text;

    public override string Role => "error";
}

// ───────────────────────────── 卡片：权限 / 提问 ─────────────────────────────

public sealed partial class PermissionOptionViewModel : ObservableObject
{
    public PermissionOptionViewModel(string optionId, string name, string kind)
    {
        OptionId = optionId;
        Name = name;
        Kind = kind;
    }

    public string OptionId { get; }
    public string Name { get; }
    public string Kind { get; }

    public bool IsReject => Kind.Contains("reject", StringComparison.OrdinalIgnoreCase);
}

public sealed partial class PermissionCardRow : TranscriptRow
{
    private readonly Action<PermissionCardRow, string?> _resolve;

    public PermissionCardRow(string title, string description, string? pathText,
        IEnumerable<PermissionOptionViewModel> options, Action<PermissionCardRow, string?> resolve)
    {
        Title = title;
        Description = description;
        PathText = pathText;
        Options = new ObservableCollection<PermissionOptionViewModel>(options);
        _resolve = resolve;
    }

    public string Title { get; }
    public string Description { get; }
    public string? PathText { get; }
    public bool HasPath => !string.IsNullOrWhiteSpace(PathText);

    public ObservableCollection<PermissionOptionViewModel> Options { get; }

    [ObservableProperty]
    private bool _isResolved;

    [ObservableProperty]
    private string _resolvedText = "";

    public override string Role => "permission";

    [RelayCommand]
    private void Choose(PermissionOptionViewModel? option)
    {
        if (IsResolved) return;
        _resolve(this, option?.OptionId);
    }
}

/// <summary>提问表单的一个可选项（nx `.elic-option`：圆形标记 + 标题 + 说明）。</summary>
public sealed partial class ElicitationOptionViewModel(string optionId, string title, string description)
    : ObservableObject
{
    public string OptionId { get; } = optionId;

    public string Title { get; } = title;

    public string Description { get; } = description;

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    /// <summary>nx 里选中选项的 accent 描边 + accent 20% 底 + 左侧竖条。</summary>
    [ObservableProperty]
    private bool _isActive;
}

public sealed partial class ElicitationFieldViewModel : ObservableObject
{
    /// <summary>「Custom / Other」行的保留 id：选中后回传用户输入的自由文本（V3.2）。</summary>
    public const string CustomOptionId = "__custom";

    public ElicitationFieldViewModel(string name, string title, string? description, string type,
        bool required, IReadOnlyList<ElicitationOptionViewModel> options, object? initial)
    {
        Name = name;
        Title = title;
        Description = description;
        FieldType = type;
        IsRequired = required;
        Options = new ObservableCollection<ElicitationOptionViewModel>(options);

        // choice 字段统一追加「Custom / Other」行（ChatACP `askHandler.ts:129-131` 同语义）。
        if (options.Count > 0)
            Options.Add(new ElicitationOptionViewModel(CustomOptionId, "Custom / Other", "输入自定义答案"));

        foreach (var option in Options)
        {
            option.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(ElicitationOptionViewModel.IsActive)) return;
                OnPropertyChanged(nameof(HasAnswer));
                OnPropertyChanged(nameof(IsCustomActive));
            };
        }

        if (initial is bool b) BoolValue = b;
        else if (initial is not null) TextValue = initial.ToString() ?? "";

        SelectedOption = Options.FirstOrDefault(o =>
            string.Equals(o.OptionId, TextValue, StringComparison.Ordinal));
        SyncActive();
    }

    public string Name { get; }

    public string Title { get; }

    public string? Description { get; }

    public string FieldType { get; }

    public bool IsRequired { get; }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public ObservableCollection<ElicitationOptionViewModel> Options { get; }

    public bool IsBoolean => string.Equals(FieldType, "boolean", StringComparison.OrdinalIgnoreCase);

    public bool IsChoice => Options.Count > 0;

    /// <summary><c>multiselect</c>：选项渲染成 checkbox 组，答案按数组回传（V3.3）。</summary>
    public bool IsMulti => IsChoice && string.Equals(FieldType, "multiselect", StringComparison.OrdinalIgnoreCase);

    public bool IsSingleChoice => IsChoice && !IsMulti;

    public bool IsText => !IsBoolean && !IsChoice;

    public string LabelText => IsRequired ? Title + " *" : Title;

    [ObservableProperty]
    private string _textValue = "";

    [ObservableProperty]
    private bool _boolValue;

    [ObservableProperty]
    private ElicitationOptionViewModel? _selectedOption;

    /// <summary>「Custom / Other」被选中后填的自由文本。</summary>
    [ObservableProperty]
    private string _customValue = "";

    /// <summary>当前正在展示的题（nx 的表单一次只渲染 <c>x[N]</c> 一题）。</summary>
    [ObservableProperty]
    private bool _isCurrent;

    private bool IsCustomOption(ElicitationOptionViewModel? option) =>
        option is not null && option.OptionId == CustomOptionId;

    /// <summary>当前题是否在等「Custom / Other」的自由文本：多选看该行的勾选态。</summary>
    public bool IsCustomActive => IsMulti
        ? Options.Any(o => o.IsActive && o.OptionId == CustomOptionId)
        : IsCustomOption(SelectedOption);

    public object? Value => IsBoolean
        ? BoolValue
        : IsMulti
            ? MultiValues
            : IsChoice
                ? IsCustomActive ? CustomValue.Trim() : SelectedOption?.OptionId
                : TextValue;

    private IReadOnlyList<string> MultiValues
    {
        get
        {
            var list = Options
                .Where(o => o.IsActive && o.OptionId != CustomOptionId)
                .Select(o => o.OptionId)
                .ToList();
            if (Options.Any(o => o.IsActive && o.OptionId == CustomOptionId)
                && CustomValue.Trim() is { Length: > 0 } custom)
                list.Add(custom);
            return list;
        }
    }

    /// <summary>作答判定，驱动 nx 已答题的题号点样式与进度胶囊里的「已答 N」。</summary>
    public bool HasAnswer => IsBoolean
        ? BoolValue
        : IsMulti
            ? Options.Any(o => o.IsActive)
                && (!Options.Any(o => o.IsActive && o.OptionId == CustomOptionId)
                    || CustomValue.Trim().Length > 0)
            : IsChoice
                ? SelectedOption is not null
                    && (!IsCustomActive || CustomValue.Trim().Length > 0)
                : !string.IsNullOrWhiteSpace(TextValue);

    partial void OnSelectedOptionChanged(ElicitationOptionViewModel? value) => SyncActive();

    partial void OnCustomValueChanged(string value)
    {
        OnPropertyChanged(nameof(HasAnswer));
        OnPropertyChanged(nameof(IsCustomActive));
    }

    partial void OnTextValueChanged(string value) => OnPropertyChanged(nameof(HasAnswer));

    partial void OnBoolValueChanged(bool value) => OnPropertyChanged(nameof(HasAnswer));

    [RelayCommand]
    private void Choose(ElicitationOptionViewModel? option)
    {
        if (option is null) return;
        if (IsMulti)
        {
            // checkbox 语义：点一下切勾选，答案按数组回传。
            option.IsActive = !option.IsActive;
            return;
        }
        SelectedOption = option;
    }

    private void SyncActive()
    {
        if (IsMulti) return; // 多选时 IsActive 就是勾选态，由 Choose 切换。
        foreach (var option in Options) option.IsActive = ReferenceEquals(option, SelectedOption);
    }
}

/// <summary>题号导航点（nx `.elic-dot`：18×18 圆形、当前题 accent 实心、已答题 accent 26% 底）。</summary>
public sealed partial class ElicitationDotViewModel(int index, string title) : ObservableObject
{
    public int Index { get; } = index;

    public string Ordinal { get; } = (index + 1).ToString();

    /// <summary>nx 的 <c>title</c> 提示文本，形如「1. 写进笔记的要点」。</summary>
    public string Tooltip { get; } = (index + 1) + ". " + title;

    [ObservableProperty]
    private bool _isCurrent;

    [ObservableProperty]
    private bool _isAnswered;
}

public sealed partial class ElicitationCardRow : TranscriptRow
{
    private readonly Action<ElicitationCardRow, string, IReadOnlyDictionary<string, object?>> _respond;

    public ElicitationCardRow(string message, string mode, IEnumerable<ElicitationFieldViewModel> fields,
        Action<ElicitationCardRow, string, IReadOnlyDictionary<string, object?>> respond)
    {
        Message = message;
        Mode = mode;
        Fields = new ObservableCollection<ElicitationFieldViewModel>(fields);
        _respond = respond;

        foreach (var field in Fields)
        {
            field.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ElicitationFieldViewModel.HasAnswer))
                {
                    SyncNavigation();
                }
            };
        }

        Dots = new ObservableCollection<ElicitationDotViewModel>(
            Fields.Select((f, i) => new ElicitationDotViewModel(i, f.Title)));
        SyncNavigation();
    }

    public string Message { get; }

    /// <summary>ACP 提问的 <c>mode</c>：<c>form</c> 走「表单追问」，其余走「Agent 追问」（nx 标题行同款分支）。</summary>
    public string Mode { get; }

    public ObservableCollection<ElicitationFieldViewModel> Fields { get; }

    public ObservableCollection<ElicitationDotViewModel> Dots { get; }

    public string HeaderTitle => string.Equals(Mode, "form", StringComparison.OrdinalIgnoreCase)
        ? "表单追问"
        : "Agent 追问";

    /// <summary>多题时才显示题号点与进度胶囊（nx 里的 <c>k</c>）。</summary>
    public bool IsMultiQuestion => Fields.Count > 1;

    [ObservableProperty]
    private int _currentIndex;

    public ElicitationFieldViewModel? CurrentField => Fields.Count == 0
        ? null
        : Fields[Math.Clamp(CurrentIndex, 0, Fields.Count - 1)];

    public int AnsweredCount => Fields.Count(f => f.HasAnswer);

    public string ProgressText => $"第 {CurrentIndex + 1} / {Fields.Count} 题 · 已答 {AnsweredCount}";

    public bool HasPrev => CurrentIndex > 0;

    public bool HasNext => CurrentIndex < Fields.Count - 1;

    [ObservableProperty]
    private bool _isResolved;

    [ObservableProperty]
    private string _resolvedText = "";

    public override string Role => "elicitation";

    partial void OnCurrentIndexChanged(int value) => SyncNavigation();

    /// <summary>点题号跳题（nx `.elic-dot` 的跳转回调）。</summary>
    [RelayCommand]
    private void GoTo(int index)
    {
        if (index >= 0 && index < Fields.Count) CurrentIndex = index;
    }

    [RelayCommand]
    private void Prev() => CurrentIndex = Math.Max(0, CurrentIndex - 1);

    [RelayCommand]
    private void Next() =>
        CurrentIndex = Fields.Count == 0 ? 0 : Math.Min(Fields.Count - 1, CurrentIndex + 1);

    [RelayCommand]
    private void Submit()
    {
        if (IsResolved) return;
        var answers = Fields.ToDictionary(f => f.Name, f => f.Value);
        _respond(this, "accept", answers);
    }

    [RelayCommand]
    private void Decline()
    {
        if (IsResolved) return;
        _respond(this, "decline", new Dictionary<string, object?>());
    }

    private void SyncNavigation()
    {
        var current = CurrentField;
        foreach (var field in Fields) field.IsCurrent = ReferenceEquals(field, current);
        for (var i = 0; i < Dots.Count; i++)
        {
            Dots[i].IsCurrent = i == CurrentIndex;
            Dots[i].IsAnswered = i < Fields.Count && Fields[i].HasAnswer;
        }

        OnPropertyChanged(nameof(CurrentField));
        OnPropertyChanged(nameof(HasPrev));
        OnPropertyChanged(nameof(HasNext));
        OnPropertyChanged(nameof(AnsweredCount));
        OnPropertyChanged(nameof(ProgressText));
    }
}

/// <summary>一条 toast 提示（nx `.toast-item`：12px、panel 92% 底、line 80% 边）。</summary>
public sealed partial class ToastViewModel(string text) : ObservableObject
{
    public string Text { get; } = text;
}

// ───────────────────────────── 计划行 ─────────────────────────────

public sealed partial class PlanEntryViewModel : ObservableObject
{
    public PlanEntryViewModel(string content, string status, string priority)
    {
        _content = content;
        _status = status;
        _priority = priority;
    }

    [ObservableProperty]
    private string _content;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private string _priority;

    public bool IsDone => string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

    public bool IsActive => string.Equals(Status, "in_progress", StringComparison.OrdinalIgnoreCase);

    public bool IsCancelled => string.Equals(Status, "cancelled", StringComparison.OrdinalIgnoreCase);

    private string? _restoreStatus;

    /// <summary>
    /// V3.7：Goal 行点击即开关。非 cancelled 状态先记下来再置 cancelled（灰色）；
    /// 再点一次恢复原状态。Goal 没有独立协议字段，状态挂在计划条目上。
    /// </summary>
    public void ToggleCancelled()
    {
        if (IsCancelled)
        {
            Status = string.IsNullOrEmpty(_restoreStatus) ? "pending" : _restoreStatus;
        }
        else
        {
            _restoreStatus = Status;
            Status = "cancelled";
        }
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsCancelled));
    }
}

public sealed partial class PlanRow : TranscriptRow
{
    public PlanRow(IEnumerable<PlanEntryViewModel> entries) =>
        Entries = new ObservableCollection<PlanEntryViewModel>(entries);

    public ObservableCollection<PlanEntryViewModel> Entries { get; }

    public override string Role => "plan";

    public int DoneCount => Entries.Count(e => e.IsDone);

    public int TotalCount => Entries.Count;

    public bool IsExpanded { get; set; } = true;

    public string Summary => $"计划 {DoneCount}/{TotalCount}";

    /// <summary>清单标题右侧的计数胶囊（nx `.plan-count`）。</summary>
    public string CountText => $"{DoneCount}/{TotalCount}";

    /// <summary>
    /// agent 连发 planUpdate 时原地刷新：按序复用已有条目、追加新增、裁掉多出的尾部，
    /// 行位置与高度都不抖（V3.8，ChatACP `1171876`）。
    /// </summary>
    public void Update(IReadOnlyList<PlanEntryViewModel> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (i < Entries.Count)
            {
                Entries[i].Content = entries[i].Content;
                Entries[i].Status = entries[i].Status;
                Entries[i].Priority = entries[i].Priority;
            }
            else
            {
                Entries.Add(entries[i]);
            }
        }
        while (Entries.Count > entries.Count) Entries.RemoveAt(Entries.Count - 1);

        OnPropertyChanged(nameof(DoneCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(CountText));
    }

    // ── C2 计划审批（cindy PlanReviewBubble 语义：Approve/Feedback/Cancel + 过期痕迹） ──
    // ACP 协议没有 agent 发起的 plan-review 请求，审批条由用户在最新一处 plan 行上触发：
    // 批准 → 回发确认指令；反馈 → 预填输入框；取消 → 仅收起（agent 留在计划模式）。
    public const string ReviewPending = "pending";

    /// <summary>审批状态：pending / approved / feedback / cancelled / expired。worker 转写里的 plan 行无 Owner，不出审批条。</summary>
    [ObservableProperty] private string _reviewState = ReviewPending;

    /// <summary>挂了 Owner 的才是主会话 plan 行（worker 转写共用此模板但不挂）。</summary>
    public MainWindowViewModel? Owner { get; set; }

    public bool ReviewVisible => Owner is not null && ReviewState == ReviewPending;

    public bool ReviewSettled => Owner is not null && ReviewState != ReviewPending;

    public string ReviewStateText => ReviewState switch
    {
        "approved" => "已批准 · 按此计划执行",
        "feedback" => "已反馈 · 在下方输入框继续补充",
        "expired" => "已过期 · 新计划已就绪",
        "cancelled" => "已取消审批",
        _ => "",
    };

    partial void OnReviewStateChanged(string value)
    {
        OnPropertyChanged(nameof(ReviewVisible));
        OnPropertyChanged(nameof(ReviewSettled));
        OnPropertyChanged(nameof(ReviewStateText));
    }

    [RelayCommand] private void ApprovePlan() => Owner?.ApprovePlan(this);

    [RelayCommand] private void StartFeedback() => Owner?.FeedbackPlan(this);

    [RelayCommand] private void CancelPlanReview() => Owner?.CancelPlanReview(this);
}

/// <summary>ACP initialize 返回的一条 <c>authMethods</c>（A19 登录入口）。</summary>
public sealed class AuthMethodRow(string id, string? name, string? description)
{
    public string Id { get; } = id;

    public string Label { get; } = string.IsNullOrWhiteSpace(name) ? id : $"{name}（{id}）";

    public string Description { get; } = description ?? "";

    public string Detail => Description.Length > 0 ? Description : "ACP authenticate";
}

/// <summary>快捷键一览的一行（R2 / C16）。</summary>
public sealed class ShortcutRow(string keys, string action)
{
    public string Keys { get; } = keys;

    public string Action { get; } = action;
}
