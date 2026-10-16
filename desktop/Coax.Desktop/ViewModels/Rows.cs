using System.Collections.ObjectModel;
using System.ComponentModel;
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
}

// ───────────────────────────── 气泡行 ─────────────────────────────

public sealed partial class UserRow : TranscriptRow
{
    public UserRow(string text) => Text = text;

    public string Text { get; }

    public override string Role => "user";
}

public sealed partial class AssistantRow : TranscriptRow
{
    public AssistantRow(string text) => _text = text;

    [ObservableProperty]
    private string _text;

    public override string Role => "agent";
}

// ───────────────────────────── 思考行 ─────────────────────────────

public sealed partial class ThoughtRow : TranscriptRow
{
    public ThoughtRow(string text) => _text = text;

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isRunning = true;

    public override string Kind => "think";

    public override bool Spine => true;

    public override string Role => "thought";

    /// <summary>折叠态的预览：首行，过长截断（对应 <c>.thought-preview</c>）。</summary>
    public string Preview
    {
        get
        {
            var line = Text.Replace('\n', ' ').Trim();
            return line.Length <= 72 ? line : line[..72] + "…";
        }
    }

    public string HeadText => IsRunning ? "思考中" : "思考过程";

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    partial void OnTextChanged(string value) => OnPropertyChanged(nameof(Preview));
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(HeadText));
}

// ───────────────────────────── 工具行 ─────────────────────────────

public sealed partial class ToolSection : ObservableObject
{
    public ToolSection(string label, string kind, string body)
    {
        Label = label;
        Kind = kind;
        Body = body;
    }

    public string Label { get; }
    public string Kind { get; }
    public string Body { get; }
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

    public ObservableCollection<ToolSection> Sections { get; } = [];

    public override string ToString() => Title;

    // ── 状态栏（ChatACP 的 .spine-status 固定右列）──

    public bool IsRunning => Status is "in_progress" or "pending" or "";

    public bool IsCompleted => Status is "completed";

    public bool IsFailed => Status is "failed" or "error" or "cancelled";

    public string StatusGlyph => IsRunning ? "●" : IsFailed ? "✗" : "✓";

    public string StatusText => IsRunning ? "运行中" : IsFailed ? "失败" : "完成";

    public bool HasSections => Sections.Count > 0;

    // 珠子按类型着色（ChatACP 把 kind 色画在 2px 左边框上，这里画在珠子上）。
    public bool BeadRead => KindTag is "read" or "list";
    public bool BeadSearch => KindTag is "search" or "fetch";
    public bool BeadWrite => KindTag is "edit" or "write";
    public bool BeadExecute => KindTag is "execute" or "delete" or "run";

    // 字形取自 Segoe MDL2 Assets（Windows 自带图标字体），避免几何符号缺字。
    public string Glyph => KindTag switch
    {
        "read" or "list" => "\uE7C3",   // Page
        "search" or "fetch" => "\uE721", // Search
        "edit" or "write" => "\uE70F",   // Edit
        "execute" or "run" => "\uE756",  // CommandPrompt
        "delete" => "\uE74D",            // Delete
        "think" => "\uE82F",             // Lightbulb
        _ => "\uE9AE",                   // Unknown
    };

    partial void OnKindTagChanged(string value)
    {
        OnPropertyChanged(nameof(BeadRead));
        OnPropertyChanged(nameof(BeadSearch));
        OnPropertyChanged(nameof(BeadWrite));
        OnPropertyChanged(nameof(BeadExecute));
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(Kind));
    }

    public string SummaryLine => $"{KindTag} · {Title}";

    [RelayCommand]
    private void Toggle()
    {
        if (HasSections) IsExpanded = !IsExpanded;
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(StatusText));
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

    /// <summary>折叠态的箭头（nx 的 `.tool-chevron` 会随展开旋转 90°）。</summary>
    public string Chevron => IsOpen ? "\u25BE" : "\u25B8";

    public string Glyph => Items.Count > 0 ? Items[0].Glyph : "\uE9AE";

    public bool BeadRead => Items.Count > 0 && Items[0].BeadRead;

    public bool BeadSearch => Items.Count > 0 && Items[0].BeadSearch;

    public bool BeadWrite => Items.Count > 0 && Items[0].BeadWrite;

    public bool BeadExecute => Items.Count > 0 && Items[0].BeadExecute;

    // nx 的批状态：任一失败即失败，否则任一进行中即进行中，全部完成才算完成。
    public bool IsFailed => Items.Any(i => i.IsFailed);

    public bool IsRunning => !IsFailed && Items.Any(i => i.IsRunning);

    public bool IsCompleted => !IsFailed && !IsRunning && Items.Count > 0 && Items.All(i => i.IsCompleted);

    public string StatusGlyph => IsFailed ? "\u2717" : IsRunning ? "\u25CF" : IsCompleted ? "\u2713" : "";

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

    partial void OnIsOpenChanged(bool value) => OnPropertyChanged(nameof(Chevron));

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
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(BeadRead));
        OnPropertyChanged(nameof(BeadSearch));
        OnPropertyChanged(nameof(BeadWrite));
        OnPropertyChanged(nameof(BeadExecute));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(StatusGlyph));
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
    public ElicitationFieldViewModel(string name, string title, string? description, string type,
        bool required, IReadOnlyList<ElicitationOptionViewModel> options, object? initial)
    {
        Name = name;
        Title = title;
        Description = description;
        FieldType = type;
        IsRequired = required;
        Options = new ObservableCollection<ElicitationOptionViewModel>(options);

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

    public bool IsText => !IsBoolean && !IsChoice;

    public string LabelText => IsRequired ? Title + " *" : Title;

    [ObservableProperty]
    private string _textValue = "";

    [ObservableProperty]
    private bool _boolValue;

    [ObservableProperty]
    private ElicitationOptionViewModel? _selectedOption;

    /// <summary>当前正在展示的题（nx 的表单一次只渲染 <c>x[N]</c> 一题）。</summary>
    [ObservableProperty]
    private bool _isCurrent;

    public object? Value => IsBoolean ? BoolValue : IsChoice ? SelectedOption?.OptionId : TextValue;

    /// <summary>作答判定，驱动 nx 已答题的题号点样式与进度胶囊里的「已答 N」。</summary>
    public bool HasAnswer => IsBoolean
        ? BoolValue
        : IsChoice
            ? SelectedOption is not null
            : !string.IsNullOrWhiteSpace(TextValue);

    partial void OnSelectedOptionChanged(ElicitationOptionViewModel? value) => SyncActive();

    [RelayCommand]
    private void Choose(ElicitationOptionViewModel? option) => SelectedOption = option;

    private void SyncActive()
    {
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
                if (e.PropertyName is nameof(ElicitationFieldViewModel.TextValue)
                    or nameof(ElicitationFieldViewModel.BoolValue)
                    or nameof(ElicitationFieldViewModel.SelectedOption))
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
        Content = content;
        Status = status;
        Priority = priority;
    }

    public string Content { get; }
    public string Status { get; }
    public string Priority { get; }

    public bool IsDone => string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

    public bool IsActive => string.Equals(Status, "in_progress", StringComparison.OrdinalIgnoreCase);

    public string Mark => IsDone ? "✔" : IsActive ? "▸" : "○";

    /// <summary>done 态方框里的对勾（nx `.plan-item[data-state=done] .plan-box:after`）。</summary>
    public string Check => IsDone ? "✓" : "";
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
}
