using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChatACP.WorkerServer.Core.Text;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Controls;

/// <summary>
/// 会话正文的 Markdown 渲染：一条输出只有一个 <see cref="MarkdownView"/>，所有文字由
/// <see cref="TextLayout"/> 整形并自绘，代码底 / 表格网格 / 图片 / 块公式 / Mermaid / JSON 卡
/// 都在同一个控件的 <see cref="Render"/> 里画出，不再产生文本子控件。
/// <para>
/// 颜色 / 字号 / 圆角只读主题资源（<c>md*</c> 对应的 <c>Coax*</c> 令牌），主题或资源变化后
/// 失效排版与绘图缓存；流式追加保留 PF4 尾部复用、增量追加与分片解析语义。
/// </para>
/// </summary>
public sealed class MarkdownView : Control, ITranscriptTextTarget
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text));

    /// <summary>相对路径基准目录（图片等）。为空时按进程工作目录解析。</summary>
    public static readonly StyledProperty<string?> BasePathProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(BasePath));

    /// <summary>正文基准字号；0 表示跟随主题 <c>CoaxFsChat</c>（压缩摘要宿主可覆盖为 11.5）。</summary>
    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<MarkdownView, double>(nameof(FontSize));

    /// <summary>正文基准行高；0 表示跟随主题 <c>CoaxFsChatLine</c>（压缩摘要宿主可覆盖为 17.3）。</summary>
    public static readonly StyledProperty<double> LineHeightProperty =
        AvaloniaProperty.Register<MarkdownView, double>(nameof(LineHeight));

    /// <summary>
    /// 按内容收缩宽度：全部块都是单行段落时，DesiredSize.Width 取实际文本宽（用户气泡右对齐随内容收缩）。
    /// 默认铺满可用宽度；含换行段落 / 列表 / 代码 / 表格 / 图片等块时仍按可用宽度铺满。
    /// </summary>
    public static readonly StyledProperty<bool> ShrinkToContentProperty =
        AvaloniaProperty.Register<MarkdownView, bool>(nameof(ShrinkToContent));

    public static readonly RoutedEvent<FileRefEventArgs> FileRefInvokedEvent =
        RoutedEvent.Register<MarkdownView, FileRefEventArgs>(nameof(FileRefInvoked), RoutingStrategies.Bubble);

    /// <summary>首次装载（新建控件、内容一次性到位）走到这个行数仍同步解析。</summary>
    private const int FullParseLineLimit = 2000;

    /// <summary>流式追加超过这个行数就分片解析。</summary>
    private const int ProgressiveLineLimit = 400;

    private const int ProgressiveSubChunkLines = 20;
    private const int ProgressiveSliceMs = 5;

    /// <summary>块间距（旧 StackPanel Spacing=6）。</summary>
    private const double BlockGap = 6;

    /// <summary>折叠摘要 / 压缩卡的行内纵向留白上限。</summary>
    private const double JsonBodyMaxHeight = 340;

    /// <summary>邻近可见范围之外不再常驻排版的补充余量上限（块数）；裁剪门已改为按可见范围。</summary>
    private const int LayoutKeep = 48;

    /// <summary>可见范围上下各保留的像素余量（滚动预排版）。</summary>
    private const double LayoutMargin = 200;

    /// <summary>布局 trace 低频输出间隔（每 N 次测量打一次）。</summary>
    private const int LayoutTraceEveryN = 120;

    private const double EdgePx = 28;

    private readonly MarkdownParser _parser = new();
    private readonly List<string> _lines = [];
    private readonly List<SelectionEntry> _entries = [];
    /// <summary>上一次 <see cref="BuildEntries"/> 时的块实例，用于流式追加时复用前缀模型。</summary>
    private readonly List<MdBlock> _builtBlocks = [];
    /// <summary>块的选区条目：流式追加时前缀块沿用同一实例，排版缓存里的 TextItem 才不会指向旧条目。</summary>
    private readonly Dictionary<MdBlock, SelectionEntry> _entryCache = new();
    private readonly Dictionary<object, InlineModel> _models = new();
    private readonly Dictionary<MdBlock, SelectionEntry> _entryByBlock = new();
    private readonly Dictionary<(MdBlock Block, int Row, int Column), SelectionEntry> _entryByCell = new();
    private readonly Dictionary<SelectionEntry, int> _entryIndex = new();
    private readonly Dictionary<MdBlock, BlockLayout> _layouts = new();
    private readonly List<(BlockLayout Layout, Rect Rect)> _visibleButtons = [];
    private readonly List<BlockLayout> _buttonBuffer = [];
    /// <summary>本帧代码块绘制行数 / 总行数（测试缝：视口裁剪核对）。</summary>
    private int _codeLinesDrawnThisFrame;
    private int _codeLinesTotalThisFrame;
    private readonly Dictionary<MdBlock, HeightEntry> _heights = new();
    private readonly Dictionary<MdBlock, ImageState> _images = new();
    private readonly List<double> _tops = [];
    private readonly List<double> _blockHeights = [];

    private string _builtText = "";
    /// <summary>上一次规范化时的原始 Text（增量规范化据此只清洗新增后缀）。</summary>
    private string _rawText = "";
    /// <summary>上一次原始 Text 是否含 ESC：含 ESC 时后续追加一律整段清洗，避免未闭合转义跨片残留。</summary>
    private bool _rawHasEscape;
    /// <summary>本次 BuildEntries 中新旧表格配对映射（旧表实例 → 新表实例），供选区稳定标识重指向。</summary>
    private readonly Dictionary<MdBlock, MdBlock> _blockRemap = new();
    private bool _parseComplete;
    private bool _pendingRebuild;
    private bool _wasVisible;
    private bool _visibilityHooked;
    private bool _testVisibilityActive;
    private bool _testAttached;
    private bool _testVisible = true;
    private Rect? _testViewport;

    /// <summary>U-19 测试缝：布局 / 高度 / 占位计数。</summary>
    internal int LayoutHitsForTest { get; private set; }

    internal int LayoutMissesForTest { get; private set; }

    internal int StaleHeightPlaceholdersForTest { get; private set; }

    internal int DiscardedLayoutsForTest { get; private set; }

    /// <summary>渲染期补建排版后把 InvalidateMeasure 排到下一拍的次数（渲染回合集成用例观测）。</summary>
    internal int DeferredMeasurePostsForTest { get; private set; }
    private int _hitBlocksVisited;
    private bool _hitUsedFullScan;
    private int _rebuildGeneration;
    private CancellationTokenSource? _parseCts;
    private CancellationTokenSource _imageCts = new();
    private double _lastWidth;
    private double _contentHeight;
    /// <summary>上次绘制覆盖的块区间（内容坐标）：视口移出这个区间才需要重绘。</summary>
    private double _drawnTop;
    private double _drawnBottom = -1;
    private int _themeStamp;
    /// <summary>复制按钮宽度缓存：字体 / 字号 / 主题样式切换时由 OnTypographyChanged / OnThemeResourcesChanged 清空。</summary>
    private double _copyButtonWidth = -1;
    private ThemeStyle _style;
    /// <summary>RunProperties 缓存：主题 / 字号 / 字体失效点清空。</summary>
    private readonly Dictionary<RunPropsKey, GenericTextRunProperties> _runPropsCache = new();
    private readonly List<CodeToken> _codeTokens = [];
    private long _frameStamp;
    /// <summary>正在 Render 内补建可见块排版：此时不能同步 InvalidateMeasure（Avalonia 会抛渲染期失效异常）。</summary>
    private bool _rendering;
    private string _plainText = "";
    /// <summary>纯文本按需构建：流式每片都整段拼一遍是纯浪费，只有选区 / 无障碍读它时才建。</summary>
    private bool _plainDirty = true;

    /// <summary>整篇重解析次数（G3）——增量追加不增加这个数。</summary>
    public int FullParses { get; private set; }

    /// <summary>流式追加只解析新增块的次数（G3）。</summary>
    public int AppendedParses { get; private set; }

    static MarkdownView()
    {
        TextProperty.Changed.AddClassHandler<MarkdownView>((c, _) => c.OnTextChanged());
        BasePathProperty.Changed.AddClassHandler<MarkdownView>((c, _) => c.OnBasePathChanged());
        FontSizeProperty.Changed.AddClassHandler<MarkdownView>((c, _) => c.OnTypographyChanged());
        LineHeightProperty.Changed.AddClassHandler<MarkdownView>((c, _) => c.OnTypographyChanged());
        ShrinkToContentProperty.Changed.AddClassHandler<MarkdownView>((c, _) => c.InvalidateMeasure());
        IsVisibleProperty.Changed.AddClassHandler<MarkdownView>((c, _) => c.OnVisibilityChanged());
    }

    private void OnTypographyChanged()
    {
        _copyButtonWidth = -1;
        _runPropsCache.Clear();
        _layouts.Clear();
        _heights.Clear();
        _visibleButtons.Clear();
        ResetInteractionState();
        InvalidateMeasure();
        InvalidateVisual();
    }

    public MarkdownView()
    {
        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, false);
        ClipToBounds = false;
        // 滚动 / 虚拟化重排只平移控件，不会重绘未标脏的控件；绘制按视口剪切后要靠这个事件补画。
        EffectiveViewportChanged += OnEffectiveViewportChanged;
        _style = LoadStyle();
        ResourcesChanged += (_, _) => OnThemeResourcesChanged();
        ActualThemeVariantChanged += (_, _) => OnThemeResourcesChanged();
        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, _) => ResetInteractionState(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        // 块内滚轮插值（JSON 纵向 / 代码横向）：与会话流同口径，一格 48 px 摊到 ~120 ms。
        _blockWheelTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(TranscriptAutoScroll.WheelFrameMs),
            DispatcherPriority.Render, (_, _) => BlockWheelTick());
        _blockWheelTimer.Stop();
    }

    public event EventHandler<FileRefEventArgs>? FileRefInvoked
    {
        add => AddHandler(FileRefInvokedEvent, value);
        remove => RemoveHandler(FileRefInvokedEvent, value);
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string? BasePath
    {
        get => GetValue(BasePathProperty);
        set => SetValue(BasePathProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public double LineHeight
    {
        get => GetValue(LineHeightProperty);
        set => SetValue(LineHeightProperty, value);
    }

    public bool ShrinkToContent
    {
        get => GetValue(ShrinkToContentProperty);
        set => SetValue(ShrinkToContentProperty, value);
    }

    // ─────────────────────────── 探针 / 协调器入口 ───────────────────────────

    public int BlockCount => _entries.Count;

    internal double ContentHeight => _contentHeight;

    /// <summary>块顺序拼接的纯文本（G3 流式 / 整篇对账）。</summary>
    internal string PlainText
    {
        get
        {
            if (!_plainDirty) return _plainText;
            _plainText = BuildPlainText();
            _plainDirty = false;
            return _plainText;
        }
    }

    internal string SelectedText => GetSelectedText();

    internal IReadOnlyList<BlockProbe> ProbeBlocks
    {
        get
        {
            var list = new List<BlockProbe>(_parser.Blocks.Count);
            if (_tops.Count != _parser.Blocks.Count || _blockHeights.Count != _parser.Blocks.Count)
                return list;
            for (var i = 0; i < _parser.Blocks.Count; i++)
            {
                var block = _parser.Blocks[i];
                list.Add(new BlockProbe(MarkdownTextHelpers.KindOf(block), MarkdownTextHelpers.BlockText(block), BlockBounds(i)));
            }
            return list;
        }
    }

    internal IReadOnlyList<Rect> ProbeTableRects
    {
        get
        {
            var list = new List<Rect>();
            var count = _parser.Blocks.Count;
            var (start, end) = VisibleBlockRange();
            for (var i = Math.Max(0, start); i <= end && i < count; i++)
            {
                if (_parser.Blocks[i] is not MdTable table) continue;
                var layout = LayoutFor(table);
                if (layout is null) continue;
                list.Add(new Rect(0, i < _tops.Count ? _tops[i] : 0, Math.Max(layout.Width, layout.TableWidth), layout.Height));
            }
            return list;
        }
    }

    internal int ProbeJsonCards => _parser.Blocks.Count(b => b is MdJsonBlock);

    internal int ProbeCodeFences => _parser.Blocks.Count(b => b is MdCodeFence);

    /// <summary>Mermaid 图摘要（32-diagram-math 探针）：复用解析器的节点 / 边统计。</summary>
    internal IReadOnlyList<MermaidProbe> ProbeMermaids
    {
        get
        {
            var list = new List<MermaidProbe>();
            for (var i = 0; i < _parser.Blocks.Count; i++)
            {
                if (_parser.Blocks[i] is not MdMermaidBlock block) continue;
                var diagram = MermaidParser.Parse(block.Source, 12);
                list.Add(new MermaidProbe(
                    block.Source, diagram.Nodes.Count, diagram.Edges.Count,
                    string.Join("|", diagram.Nodes.Select(n => n.Label)),
                    string.Join("|", diagram.Edges.Select(e => e.Label)),
                    diagram.Participants.Count,
                    string.Join("|", diagram.Participants.Select(p => p.Label)),
                    diagram.Messages.Count,
                    string.Join("|", diagram.Messages.Select(m => m.Text)),
                    BlockBounds(i)));
            }
            return list;
        }
    }

    /// <summary>块公式摘要（同探针）：LaTeX / 排版树 / 盒尺寸。</summary>
    internal IReadOnlyList<MathProbe> ProbeMathBlocks
    {
        get
        {
            var list = new List<MathProbe>();
            for (var i = 0; i < _parser.Blocks.Count; i++)
            {
                if (_parser.Blocks[i] is not MdMathBlock block) continue;
                var box = MathParser.Parse(block.Latex, 17, true);
                list.Add(new MathProbe(block.Latex, true, box.Describe(), FormattableString.Invariant($"{box.W:0.#}x{box.H:0.#}@{box.B:0.#}"),
                    BlockBounds(i)));
            }
            return list;
        }
    }

    /// <summary>行内公式摘要（同探针）：逐片段解析成可绘制盒。</summary>
    internal IReadOnlyList<MathProbe> ProbeInlineMath
    {
        get
        {
            var list = new List<MathProbe>();
            for (var i = 0; i < _parser.Blocks.Count; i++)
            {
                var block = _parser.Blocks[i];
                var inlines = block switch
                {
                    MdParagraph paragraph => paragraph.Inlines,
                    MdHeading heading => heading.Inlines,
                    MdListItem item => item.Inlines,
                    MdQuote quote => quote.Inlines,
                    _ => null,
                };
                if (inlines is null) continue;
                foreach (var inline in inlines)
                {
                    if (inline.Kind != MdInlineKind.Math) continue;
                    var box = MathParser.Parse(inline.Text, 14, false);
                    list.Add(new MathProbe(inline.Text, false, box.Describe(),
                        FormattableString.Invariant($"{box.W:0.#}x{box.H:0.#}@{box.B:0.#}"), BlockBounds(i)));
                }
            }
            return list;
        }
    }

    private Rect BlockBounds(int index)
    {
        var y = index >= 0 && index < _tops.Count ? _tops[index] : 0;
        var height = index >= 0 && index < _blockHeights.Count ? _blockHeights[index] : 0;
        return new Rect(0, y, _lastWidth > 0 ? _lastWidth : Bounds.Width, height);
    }

    internal IReadOnlyList<int> ProbeHeadingLevels =>
        _parser.Blocks.OfType<MdHeading>().Select(h => h.Level).ToList();

    /// <summary>标题枚举（fold 探针的 H4–H6 同框）：级别 / 字号 / 控件内矩形 / 文本。</summary>
    internal IReadOnlyList<HeadingProbe> ProbeHeadings
    {
        get
        {
            var list = new List<HeadingProbe>();
            for (var i = 0; i < _parser.Blocks.Count; i++)
            {
                if (_parser.Blocks[i] is not MdHeading heading) continue;
                var level = Math.Clamp(heading.Level, 1, 6);
                var y = i < _tops.Count ? _tops[i] : 0;
                var height = i < _blockHeights.Count ? _blockHeights[i] : 0;
                list.Add(new HeadingProbe(level, _style.Headings[level - 1],
                    new Rect(0, y, _lastWidth > 0 ? _lastWidth : Bounds.Width, height),
                    MarkdownTextHelpers.ModelText(heading.Inlines)));
            }
            return list;
        }
    }

    /// <summary>当前指针落点的块 / 字符（协调器走与拖拽完全相同的路径）。</summary>
    public bool TryHit(Point point, out TextTargetHit hit)
    {
        if (TryHitEntry(ToLocal(point), out var entry, out var character))
        {
            hit = new TextTargetHit(this, entry, character);
            return true;
        }
        hit = default;
        return false;
    }

    public void ApplySelection(TextTargetHit anchor, TextTargetHit focus)
    {
        if (anchor.Target != this || focus.Target != this) return;
        var a = Math.Clamp(anchor.BlockIndex, 0, Math.Max(0, _entries.Count - 1));
        var b = Math.Clamp(focus.BlockIndex, 0, Math.Max(0, _entries.Count - 1));
        if (_entries.Count == 0) return;
        if (a == b)
        {
            _selAnchorBlock = a;
            _selFocusBlock = a;
            _selAnchorChar = Math.Min(anchor.CharIndex, _entries[a].Length);
            _selFocusChar = Math.Min(focus.CharIndex, _entries[a].Length);
        }
        else if (a < b)
        {
            _selAnchorBlock = a;
            _selAnchorChar = Math.Min(anchor.CharIndex, _entries[a].Length);
            _selFocusBlock = b;
            _selFocusChar = Math.Min(focus.CharIndex, _entries[b].Length);
        }
        else
        {
            _selAnchorBlock = b;
            _selAnchorChar = Math.Min(focus.CharIndex, _entries[b].Length);
            _selFocusBlock = a;
            _selFocusChar = Math.Min(anchor.CharIndex, _entries[a].Length);
        }
        _selAnchorIdentity = IdentityFor(_entries[_selAnchorBlock], _selAnchorChar);
        _selFocusIdentity = IdentityFor(_entries[_selFocusBlock], _selFocusChar);
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        if (_selAnchorBlock == 0 && _selFocusBlock == 0 && _selAnchorChar == 0 && _selFocusChar == 0) return;
        ResetSelectionState();
        InvalidateVisual();
    }

    private void ResetSelectionState()
    {
        _selAnchorBlock = 0;
        _selFocusBlock = 0;
        _selAnchorChar = 0;
        _selFocusChar = 0;
        _selAnchorIdentity = null;
        _selFocusIdentity = null;
    }

    /// <summary>U-09 复查：自选路径写选区下标时同步记录稳定标识，正文重建后按标识校验而不是滞留旧下标。</summary>
    private void SetSelfSelection(int anchorBlock, int anchorChar, int focusBlock, int focusChar)
    {
        if (anchorBlock < 0 || anchorBlock >= _entries.Count ||
            focusBlock < 0 || focusBlock >= _entries.Count)
        {
            ResetSelectionState();
            return;
        }
        _selAnchorBlock = anchorBlock;
        _selAnchorChar = Math.Clamp(anchorChar, 0, _entries[anchorBlock].Length);
        _selFocusBlock = focusBlock;
        _selFocusChar = Math.Clamp(focusChar, 0, _entries[focusBlock].Length);
        _selAnchorIdentity = IdentityFor(_entries[_selAnchorBlock], _selAnchorChar);
        _selFocusIdentity = IdentityFor(_entries[_selFocusBlock], _selFocusChar);
    }

    public void SelectAll()
    {
        if (_entries.Count == 0) return;
        _selAnchorBlock = 0;
        _selAnchorChar = 0;
        _selFocusBlock = _entries.Count - 1;
        _selFocusChar = _entries[^1].Length;
        _selAnchorIdentity = IdentityFor(_entries[0], 0);
        _selFocusIdentity = IdentityFor(_entries[^1], _selFocusChar);
        InvalidateVisual();
    }

    /// <summary>
    /// U-09：解析结果重建后用「块 + 行 / 列 + 字符」稳定标识校验选区，而不是无条件清空。
    /// 两端仍是有效条目时保留选区并夹取字符偏移；单端失效裁到另一端；两端都失效才复位。
    /// </summary>
    private void ValidateSelection()
    {
        if (_selAnchorIdentity is not { } anchorId || _selFocusIdentity is not { } focusId)
        {
            // U-09 复查：没有稳定标识的下标状态（如旧自选路径遗留）无法校验，重建后一律复位。
            if (_selAnchorBlock != 0 || _selFocusBlock != 0 || _selAnchorChar != 0 || _selFocusChar != 0)
            {
                ResetSelectionState();
                InvalidateVisual();
            }
            return;
        }
        if (_entries.Count == 0)
        {
            ResetSelectionState();
            InvalidateVisual();
            return;
        }
        var anchorOk = TryResolveSelection(anchorId, out var ai, out var ac);
        var focusOk = TryResolveSelection(focusId, out var fi, out var fc);
        if (!anchorOk && !focusOk)
        {
            ResetSelectionState();
            InvalidateVisual();
            return;
        }
        if (!anchorOk)
        {
            ai = fi;
            ac = fc;
        }
        if (!focusOk)
        {
            fi = ai;
            fc = ac;
        }
        _selAnchorBlock = ai;
        _selAnchorChar = ac;
        _selFocusBlock = fi;
        _selFocusChar = fc;
        _selAnchorIdentity = IdentityFor(_entries[ai], ac);
        _selFocusIdentity = IdentityFor(_entries[fi], fc);
        InvalidateVisual();
    }

    private bool TryResolveSelection(SelectionAnchor identity, out int index, out int charIndex)
    {
        index = -1;
        charIndex = 0;
        var block = identity.Block;
        if (_blockRemap.TryGetValue(block, out var mapped)) block = mapped;
        if (!_blockIndices.ContainsKey(block)) return false;
        SelectionEntry? entry;
        if (identity.Row < 0)
        {
            if (!_entryByBlock.TryGetValue(block, out entry)) return false;
        }
        else if (!_entryByCell.TryGetValue((block, identity.Row, identity.Column), out entry))
        {
            return false;
        }
        if (!_entryIndex.TryGetValue(entry, out index)) return false;
        charIndex = Math.Clamp(identity.CharIndex, 0, entry.Length);
        return true;
    }

    private static SelectionAnchor IdentityFor(SelectionEntry entry, int charIndex) =>
        new(entry.Block, entry.Row, entry.Column, charIndex);

    public string GetSelectedText()
    {
        if (!HasSelection) return "";
        var (first, firstChar, last, lastChar) = SelectionRange();
        if (first < 0 || last < first || last >= _entries.Count) return "";
        var parts = new List<string>();
        SelectionEntry? lastTable = null;
        for (var i = first; i <= last; i++)
        {
            var entry = _entries[i];
            var start = i == first ? firstChar : 0;
            var end = i == last ? lastChar : entry.Length;
            if (end <= start) continue;
            var text = entry.Slice(start, end - start);
            if (text.Length == 0) continue;
            // 代码围栏被完整覆盖时补带语言标识的三反引号（设计 §11-7）。
            if (entry.Block is MdCodeFence fence && start == 0 && end == entry.Length)
            {
                var language = fence.Language.Trim();
                text = "```" + language + "\n" + text + "\n```";
            }
            // 表格同一行的单元格用制表符分隔（可直接粘进表格软件）；其余块按行拼接。
            if (entry.Block is MdTable && lastTable?.Block == entry.Block && lastTable.Row == entry.Row)
                parts[^1] += "\t" + text;
            else
                parts.Add(text);
            lastTable = entry.Block is MdTable ? entry : null;
        }
        return string.Join("\n", parts);
    }

    public int GetBlockLength(int blockIndex) =>
        blockIndex >= 0 && blockIndex < _entries.Count ? _entries[blockIndex].Length : 0;

    public string GetBlockText(int blockIndex) =>
        blockIndex >= 0 && blockIndex < _entries.Count ? _entries[blockIndex].Text : "";

    public Rect? GetBlockRect(int blockIndex)
    {
        if (blockIndex < 0 || blockIndex >= _entries.Count) return null;
        var entry = _entries[blockIndex];
        var layout = LayoutFor(entry.Block);
        if (layout is null) return null;
        if (!TryItem(layout, entry, out var item)) return null;
        var y = TopOf(entry.Block) + item.Y;
        var x = item.X - layout.HOffset;
        var rect = new Rect(x, y, Math.Max(1, item.Layout.Width), Math.Max(item.Layout.Height, 1));
        return ToHost(rect);
    }

    private Point ToLocal(Point hostPoint)
    {
        if (this.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault() is { } host &&
            host.TranslatePoint(hostPoint, this) is { } local)
        {
            return local;
        }
        return hostPoint;
    }

    private Rect ToHost(Rect rect)
    {
        if (this.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault() is { } host &&
            this.TranslatePoint(rect.TopLeft, host) is { } origin)
        {
            return new Rect(origin, rect.Size);
        }
        return rect;
    }

    internal bool HasSelection
    {
        get
        {
            if (_entries.Count == 0) return false;
            var (first, firstChar, last, lastChar) = SelectionRange();
            return first != last || firstChar != lastChar;
        }
    }

    // ─────────────────────────── 测试缝（U-09） ───────────────────────────

    /// <summary>测试缝：当前解析后的块实例序列（顺序即块下标）。</summary>
    internal IReadOnlyList<MdBlock> BlocksForTest => _parser.Blocks;

    /// <summary>测试缝：按指定宽度走排版（与 MeasureOverride 同一路径，不需要已挂可视树）。</summary>
    internal void MeasureForTest(double width) => MeasureMarkdown(new Size(width, double.PositiveInfinity));

    /// <summary>测试缝：按指定宽度走排版并返回 DesiredSize（核对 ShrinkToContent 的宽度）。</summary>
    internal Size MeasureSizeForTest(double width) => MeasureMarkdown(new Size(width, double.PositiveInfinity));

    /// <summary>测试缝：表格布局里的单元格 TextLayout 引用（行优先，含新增 / 变化行）。</summary>
    internal IReadOnlyList<TextLayout> CellLayoutsForTest(MdBlock block)
    {
        var layout = LayoutFor(block);
        if (layout is null || layout.Kind != BlockKind.Table) return [];
        var result = new List<TextLayout>(layout.Cells.Count);
        foreach (var cell in layout.Cells) result.Add(cell.Layout);
        return result;
    }

    /// <summary>测试缝：表格布局里的单元格条目引用（核对前缀 SelectionEntry 复用）。</summary>
    internal IReadOnlyList<object> CellEntriesForTest(MdBlock block)
    {
        var layout = LayoutFor(block);
        if (layout is null || layout.Kind != BlockKind.Table) return [];
        var result = new List<object>(layout.Cells.Count);
        foreach (var cell in layout.Cells)
        {
            if (cell.Entry is { } entry) result.Add(entry);
        }
        return result;
    }

    /// <summary>测试缝：选区锚点稳定标识。</summary>
    internal (MdBlock Block, int Row, int Column, int CharIndex)? AnchorIdentityForTest =>
        _selAnchorIdentity is { } id ? (id.Block, id.Row, id.Column, id.CharIndex) : null;

    /// <summary>测试缝：选区焦点稳定标识。</summary>
    internal (MdBlock Block, int Row, int Column, int CharIndex)? FocusIdentityForTest =>
        _selFocusIdentity is { } id ? (id.Block, id.Row, id.Column, id.CharIndex) : null;

    /// <summary>测试缝：当前选区下标与字符偏移。</summary>
    internal (int AnchorBlock, int AnchorChar, int FocusBlock, int FocusChar) SelectionIndicesForTest =>
        (_selAnchorBlock, _selAnchorChar, _selFocusBlock, _selFocusChar);

    /// <summary>测试缝：规范化后的已解析正文（不含挂起尾部）。</summary>
    internal string BuiltTextForTest => _builtText;

    /// <summary>测试缝：自选路径写选区（与按下 / 自拖共用同一入口）。</summary>
    internal void SelfSelectForTest(int anchorBlock, int anchorChar, int focusBlock, int focusChar) =>
        SetSelfSelection(anchorBlock, anchorChar, focusBlock, focusChar);

    /// <summary>测试缝：双击词选路径。</summary>
    internal void SelectWordAtForTest(int entryIndex, int character) => SelectWordAt(entryIndex, character);

    // ─────────────────────────── 测试缝（U-10 / U-11 / U-12） ───────────────────────────

    internal int ParseRunsForTest { get; private set; }

    internal int LayoutRunsForTest { get; private set; }

    internal int CursorWritesForTest { get; private set; }

    internal int HitBlocksVisitedForTest => _hitBlocksVisited;

    internal bool HitUsedFullScanForTest => _hitUsedFullScan;

    internal ModelRunSource? RunSourceForTest(MdBlock block) => LayoutFor(block)?.Source;

    internal IReadOnlyList<(MdBlock Block, Rect Rect)> CopyButtonRectsForTest
    {
        get
        {
            var list = new List<(MdBlock, Rect)>();
            foreach (var layout in ButtonLayouts())
                list.Add((layout.Block, layout.CopyButton.Translate(new Vector(0, TopOf(layout.Block)))));
            return list;
        }
    }

    internal IReadOnlyList<(MdBlock Block, Rect Rect)> VisibleButtonsForTest
    {
        get
        {
            var list = new List<(MdBlock, Rect)>(_visibleButtons.Count);
            foreach (var (layout, rect) in _visibleButtons) list.Add((layout.Block, rect));
            return list;
        }
    }

    internal int CodeLinesDrawnForTest => _codeLinesDrawnThisFrame;

    internal int CodeLinesTotalForTest => _codeLinesTotalThisFrame;

    internal int RunPropertiesCacheCountForTest => _runPropsCache.Count;

    internal bool TryHitEntryForTest(Point local, out int entryIndex, out int character) =>
        TryHitEntry(local, out entryIndex, out character);

    internal bool TryHitEntryFullScanForTest(Point local, out int entryIndex, out int character) =>
        TryHitEntryFull(local, out entryIndex, out character);

    internal void UpdateHoverForTest(Point local) => UpdateHover(local);

    internal void SetVisibleForTest(bool visible)
    {
        _testVisibilityActive = true;
        _testAttached = true;
        _testVisible = visible;
        _wasVisible = visible;
        OnVisibilityChanged();
    }

    /// <summary>U-19 测试缝：无头进程里模拟可视视口（内容坐标矩形）；null 恢复按 Bounds / 可视树计算。</summary>
    internal void SetViewportForTest(Rect? viewport) => _testViewport = viewport;

    /// <summary>U-19 测试缝：当前裁剪保留的块下标区间与指定块当前缓存布局宽度。</summary>
    internal (int Start, int End) RetainedLayoutRangeForTest => RetentionBlockRange();

    internal double? LayoutWidthForTest(int blockIndex) =>
        blockIndex >= 0 && blockIndex < _parser.Blocks.Count &&
        _layouts.TryGetValue(_parser.Blocks[blockIndex], out var layout)
            ? layout.Width
            : null;

    internal void FlushPendingRebuildForTest()
    {
        _testVisibilityActive = true;
        _testAttached = true;
        _testVisible = true;
        _wasVisible = true;
        if (!_pendingRebuild) return;
        _pendingRebuild = false;
        Rebuild();
    }

    internal void DetachForTest()
    {
        _testVisibilityActive = true;
        _testAttached = false;
        HandleDetachedFromTree();
    }

    internal void AttachForTest()
    {
        _testVisibilityActive = true;
        _testAttached = true;
        HandleAttachedToTree();
    }

    internal void ThemeResourcesChangedForTest() => OnThemeResourcesChanged();

    internal void RestartImagesForTest() => RestartImages();

    internal object? ImageStateForTest(MdBlock block) =>
        _images.TryGetValue(block, out var state) ? state : null;

    internal bool InstallImageLeaseForTest(MdBlock block, ImageDecoder.ImageLease lease)
    {
        if (!_parser.Blocks.Contains(block)) return false;
        var state = new ImageState("", "");
        state.Bitmap = lease.Bitmap;
        state.Lease = lease;
        state.Cts = new CancellationTokenSource();
        _images[block] = state;
        return true;
    }

    internal readonly record struct CacheCounts(
        int Entries, int EntryByBlock, int EntryByCell, int EntryIndex, int Layouts, int Heights,
        int Images, int EntryCache, int BlockRemap, int Tops, int BlockHeights, int BlockIndices, int VisibleButtons)
    {
        public bool AllEmpty =>
            Entries == 0 && EntryByBlock == 0 && EntryByCell == 0 && EntryIndex == 0 && Layouts == 0 &&
            Heights == 0 && Images == 0 && EntryCache == 0 && BlockRemap == 0 && Tops == 0 &&
            BlockHeights == 0 && BlockIndices == 0 && VisibleButtons == 0;
    }

    internal CacheCounts CacheCountsForTest => new(
        _entries.Count, _entryByBlock.Count, _entryByCell.Count, _entryIndex.Count, _layouts.Count,
        _heights.Count, _images.Count, _entryCache.Count, _blockRemap.Count, _tops.Count, _blockHeights.Count,
        _blockIndices.Count, _visibleButtons.Count);

    internal int BlockIndexCountForTest => _blockIndices.Count;

    internal readonly record struct InteractionSnapshot(
        bool HoverLayout, int ActiveButton, bool BarLayout, bool BarVertical, bool BarPointer,
        bool SelfDragging, bool SelfPointer, bool BarCaptured, bool SelfCaptured)
    {
        public bool IsIdle =>
            !HoverLayout && ActiveButton < 0 && !BarLayout && !BarVertical && !BarPointer &&
            !SelfDragging && !SelfPointer && !BarCaptured && !SelfCaptured;
    }

    internal InteractionSnapshot InteractionStateForTest => new(
        _hoverLayout is not null,
        _activeButton,
        _barLayout is not null,
        _barVertical,
        _barPointer is not null,
        _selfDragging,
        _selfPointer is not null,
        _barPointer is not null && ReferenceEquals(_barPointer.Captured, this),
        _selfPointer is not null && ReferenceEquals(_selfPointer.Captured, this));

    internal bool BeginBarDragForTest(IPointer pointer, int blockIndex, bool vertical)
    {
        if (blockIndex < 0 || blockIndex >= _parser.Blocks.Count) return false;
        var layout = LayoutFor(_parser.Blocks[blockIndex]);
        if (layout is null) return false;
        _barLayout = layout;
        _barVertical = vertical;
        _barPointer = pointer;
        pointer.Capture(this);
        return true;
    }

    internal void SetSelfDragForTest(IPointer pointer)
    {
        _selfDragging = true;
        _selfPointer = pointer;
        pointer.Capture(this);
    }

    internal void ReleaseParsedStateForTest() => ReleaseParsedState();

    internal bool IsLinkHit(Point hostPoint)
    {
        var local = ToLocal(hostPoint);
        return TryHitInlineTarget(local, out _);
    }

    internal bool IsInteractivePress(Point hostPoint)
    {
        var local = ToLocal(hostPoint);
        var index = BlockIndexAt(local.Y);
        if (index >= 0)
        {
            var first = Math.Max(0, index - 1);
            var last = Math.Min(_parser.Blocks.Count - 1, index + 1);
            for (var i = first; i <= last; i++)
            {
                var layout = LayoutFor(_parser.Blocks[i]);
                if (layout is null) continue;
                if (layout.CopyButton.Width > 0 &&
                    layout.CopyButton.Translate(new Vector(0, _tops[i])).Contains(local)) return true;
                if (layout.ImageRect is { } image &&
                    image.Translate(new Vector(0, _tops[i])).Contains(local)) return true;
            }
            return false;
        }
        foreach (var layout in _layouts.Values)
        {
            if (layout.CopyButton.Width > 0 && layout.CopyButton.Translate(new Vector(0, TopOf(layout.Block))).Contains(local)) return true;
            if (layout.ImageRect is { } image && image.Translate(new Vector(0, TopOf(layout.Block))).Contains(local)) return true;
        }
        return false;
    }

    /// <summary>复制按钮（内部虚拟焦点 / 无障碍子节点）的几何与文案。</summary>
    internal IReadOnlyList<VirtualButton> VirtualButtons
    {
        get
        {
            var buttons = ButtonLayouts();
            var list = new List<VirtualButton>(buttons.Count);
            for (var i = 0; i < buttons.Count; i++)
            {
                var layout = buttons[i];
                list.Add(new VirtualButton(i, layout.Kind == BlockKind.Json ? "Copy JSON" : "Copy code"));
            }
            return list;
        }
    }

    internal void InvokeVirtualButton(int index)
    {
        var buttons = ButtonLayouts();
        if (index < 0 || index >= buttons.Count) return;
        _ = CopyBlockAsync(buttons[index]);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MarkdownViewAutomationPeer(this);

    internal string AutomationSummary
    {
        get
        {
            var text = PlainText.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (text.Length == 0) return "Markdown";
            return text.Length <= 240 ? text : text[..240] + "…";
        }
    }

    internal string AutomationText => PlainText;

    internal Rect ButtonRect(int index)
    {
        var buttons = ButtonLayouts();
        if (index < 0 || index >= buttons.Count) return default;
        var layout = buttons[index];
        var origin = layout.CopyButton;
        if (TopLevel.GetTopLevel(this) is { } top && this.TranslatePoint(new Point(origin.X, origin.Y), top) is { } p)
            return new Rect(p, origin.Size);
        return origin;
    }

    /// <summary>U-03：标题块（块下标 / 1–6 级 / 纯文本摘要），供 peer 暴露 HeaderItem 与 HeadingLevel。</summary>
    internal IReadOnlyList<(int BlockIndex, int Level, string Text)> AutomationHeadings
    {
        get
        {
            var list = new List<(int BlockIndex, int Level, string Text)>();
            for (var i = 0; i < _parser.Blocks.Count; i++)
            {
                if (_parser.Blocks[i] is not MdHeading heading) continue;
                var level = Math.Clamp(heading.Level, 1, 6);
                list.Add((i, level, MarkdownTextHelpers.ModelText(heading.Inlines)));
            }
            return list;
        }
    }

    /// <summary>U-03：标题块在顶层坐标系的矩形（与按钮同口径）。</summary>
    internal Rect HeadingRect(int index)
    {
        var local = BlockBounds(index);
        if (TopLevel.GetTopLevel(this) is { } top && this.TranslatePoint(new Point(local.X, local.Y), top) is { } p)
            return new Rect(p, local.Size);
        return local;
    }

    // ─────────────────────────── 解析 ───────────────────────────

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_visibilityHooked)
        {
            LayoutUpdated += OnLayoutForVisibility;
            _visibilityHooked = true;
        }
        HandleAttachedToTree();
    }

    private void HandleAttachedToTree()
    {
        // 重新入树时按当前资源刷新样式并清空复制按钮宽度缓存：离树期间主题 / 字号可能已变更。
        _style = LoadStyle();
        _copyButtonWidth = -1;
        _runPropsCache.Clear();
        _wasVisible = IsVisibleForGate;
        if ((!_parseComplete || _pendingRebuild) && IsVisibleForGate)
        {
            _pendingRebuild = false;
            Rebuild();
        }
        else if (!IsVisibleForGate)
        {
            _pendingRebuild = true;
        }
        RestartImages();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_visibilityHooked)
        {
            LayoutUpdated -= OnLayoutForVisibility;
            _visibilityHooked = false;
        }
        HandleDetachedFromTree();
    }

    private void HandleDetachedFromTree()
    {
        StopBlockWheel();
        _wasVisible = false;
        _parseCts?.Cancel();
        _parseCts?.Dispose();
        _parseCts = null;
        ReleaseImages();
        // 离屏 / 回收池里的视图不再绘制：释放解析结果与排版缓存，重新入树时由 OnAttachedToVisualTree
        // 重建。行容器回收后会绑定到别的行，保留旧文本的解析结果也用不上。
        ReleaseParsedState();
    }

    private void OnVisibilityChanged()
    {
        if (!IsAttachedForGate || !IsVisibleForGate || !_pendingRebuild) return;
        _pendingRebuild = false;
        Rebuild();
    }

    private void OnLayoutForVisibility(object? sender, EventArgs e)
    {
        var visible = IsVisibleForGate;
        if (visible == _wasVisible) return;
        _wasVisible = visible;
        if (visible && _pendingRebuild)
        {
            _pendingRebuild = false;
            Rebuild();
        }
    }

    private bool IsAttachedForGate => _testVisibilityActive ? _testAttached : this.IsAttachedToVisualTree();

    private bool IsVisibleForGate => _testVisibilityActive ? _testVisible : IsEffectivelyVisible;

    /// <summary>丢弃解析状态（块树、模型、条目与块下标）。</summary>
    private void ResetParsedState()
    {
        _rebuildGeneration++;
        _parseComplete = false;
        _parser.Reset();
        _lines.Clear();
        _models.Clear();
        _entries.Clear();
        _builtBlocks.Clear();
        _entryByBlock.Clear();
        _entryByCell.Clear();
        _entryIndex.Clear();
        _blockIndices.Clear();
        _plainText = "";
        _plainDirty = true;
        _entryCache.Clear();
        _blockRemap.Clear();
        ResetSelectionState();
        _builtText = "";
        _rawText = "";
        _rawHasEscape = false;
    }

    /// <summary>丢弃排版与高度缓存（含绘制时收集的可见按钮矩形）。</summary>
    private void ResetLayoutCache()
    {
        // 布局对象要被换掉：插值目标随旧对象失效，先停掉，避免对已丢弃的块继续写偏移。
        StopBlockWheel();
        _blockWheelLayout = null;
        _layouts.Clear();
        _heights.Clear();
        _blockHeights.Clear();
        _tops.Clear();
        _visibleButtons.Clear();
        _contentHeight = 0;
    }

    /// <summary>复位悬停 / 按钮 / 滚动条 / 自拖状态并归还仍持有的指针捕获。</summary>
    private void ResetInteractionState()
    {
        _hoverLayout = null;
        _activeButton = -1;
        if (ReferenceEquals(_barPointer?.Captured, this)) _barPointer?.Capture(null);
        if (ReferenceEquals(_selfPointer?.Captured, this)) _selfPointer?.Capture(null);
        _barLayout = null;
        _barVertical = false;
        _barPointer = null;
        _selfDragging = false;
        _selfPointer = null;
        if (_handActive)
        {
            _handActive = false;
            Cursor = null;
            CursorWritesForTest++;
        }
        InvalidateVisual();
    }

    /// <summary>追加路径只丢弃指向已移除布局的交互引用；前缀块仍存活时保留悬停 / 拖拽 / 按钮焦点。</summary>
    private void ReconcileInteractionAfterRebuild()
    {
        if (_hoverLayout is { } hover &&
            !(_layouts.TryGetValue(hover.Block, out var liveHover) && ReferenceEquals(liveHover, hover)))
            _hoverLayout = null;
        if (_barLayout is { } bar &&
            !(_layouts.TryGetValue(bar.Block, out var liveBar) && ReferenceEquals(liveBar, bar)))
            EndBarDrag();
    }

    /// <summary>
    /// 丢弃与当前 <see cref="Text"/> 绑定的解析结果（块树、模型、条目、排版 / 高度缓存与交互状态）。
    /// <see cref="_builtText"/> 一并清空：入树重建时必须重新解析，不能命中旧文本的早退分支。
    /// </summary>
    private void ReleaseParsedState()
    {
        ResetParsedState();
        ResetLayoutCache();
        ResetInteractionState();
        _copyButtonWidth = -1;
        _runPropsCache.Clear();
    }

    private void OnThemeResourcesChanged()
    {
        _themeStamp++;
        _copyButtonWidth = -1;
        _runPropsCache.Clear();
        _style = LoadStyle();
        _layouts.Clear();
        _heights.Clear();
        _visibleButtons.Clear();
        ResetInteractionState();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void OnBasePathChanged()
    {
        if (_parser.Blocks.All(b => b is not MdImage)) return;
        ReleaseImages();
        foreach (var block in _parser.Blocks.Where(b => b is MdImage)) _layouts.Remove(block);
        _heights.Clear();
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>
    /// 正文变化：只有已在可视树里的视图立即重建。离屏 / 回收池里的视图由
    /// <see cref="OnAttachedToVisualTree"/> 在回到屏幕上时按最新正文重建一次，
    /// 避免流式每个分片都让所有行容器重新解析与排版。
    /// </summary>
    private void OnTextChanged()
    {
        if (!IsAttachedForGate || !IsVisibleForGate)
        {
            _pendingRebuild = true;
            return;
        }
        _pendingRebuild = false;
        Rebuild();
    }

    public void Rebuild()
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            RebuildCore();
        }
        finally
        {
            UiAllocStats.NoteMarkdown(GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
    }

    private void RebuildCore()
    {
        ParseRunsForTest++;
        _pendingRebuild = false;
        _rebuildGeneration++;
        var generation = _rebuildGeneration;
        _parseCts?.Cancel();
        _parseCts?.Dispose();
        _parseCts = new CancellationTokenSource();
        var token = _parseCts.Token;
        var raw = Text ?? "";
        var previous = _builtText;
        var oldLineCount = _lines.Count;
        string text;
        // 增量规范化（U-09）：只在已完成解析、新文本以上次原始文本为前缀、且新旧原始文本都不含
        // ESC 时只清洗新增后缀并在 _lines 上增量追加；ANSI 在分片边界上可能不闭合（未闭合序列的
        // 后半段不含 ESC），含 ESC 的正文一律整段清洗，避免残留 "[31m" 之类残串。
        var incrementalText = _parseComplete && _rawText.Length > 0 &&
                              raw.Length >= _rawText.Length &&
                              raw.StartsWith(_rawText, StringComparison.Ordinal) &&
                              !_rawHasEscape &&
                              raw.IndexOf('\u001b', _rawText.Length) < 0;
        if (incrementalText)
        {
            var suffix = NormalizeIncrementalSuffix(raw);
            _rawText = raw;
            if (suffix.Length == 0)
            {
                _parseComplete = true;
                return;
            }
            text = string.Concat(previous, suffix);
            AppendLines(suffix);
        }
        else
        {
            text = NormalizeFull(raw);
            _rawText = raw;
            _rawHasEscape = raw.IndexOf('\u001b') >= 0;
            if (_parseComplete && string.Equals(text, _builtText, StringComparison.Ordinal)) return;
            ReplaceLines(text);
        }
        var wasComplete = _parseComplete;
        _parseComplete = false;

        // PF4：流式尾部（未封口段落 / 表格）增量更新。旧文本是新文本的前缀、旧文本没有以空行收尾时，
        // 从上一拍尾部段落或表格的起始行重解析；块对象身份与排版缓存保留前缀。
        var tailStartLine = _parser.TailParagraphStartLine >= 0
            ? _parser.TailParagraphStartLine
            : _parser.TailTableStartLine;
        // 行尾单个换行会把末尾块在 ParseLines 的空行处冲刷出去（缓冲区已空、旧文本又不以空行收尾），
        // 此时以末块起始行作为尾部重解析起点，流式按行追加仍走增量路径。
        if (tailStartLine < 0 && _parser.Blocks.Count > 0)
            tailStartLine = _parser.Blocks[^1].StartLine;
        if (wasComplete && tailStartLine >= 0 &&
            text.Length > previous.Length &&
            text.StartsWith(previous, StringComparison.Ordinal) &&
            !previous.EndsWith("\n\n", StringComparison.Ordinal))
        {
            if (tailStartLine < _lines.Count)
            {
                _parser.Rewind(tailStartLine);
                _parser.ParseLines(_lines, tailStartLine, _lines.Count);
                _parser.Finish(_lines);
                AppendedParses++;
                OnParsed(text, append: true);
                return;
            }
        }

        // G3：流式正文只会在块封口后追加（旧文本是新文本的前缀、且旧文本以空行收尾）。
        if (wasComplete && previous.Length > 0 &&
            text.Length > previous.Length &&
            text.StartsWith(previous, StringComparison.Ordinal) &&
            previous.EndsWith("\n\n", StringComparison.Ordinal))
        {
            var previousLines = oldLineCount;
            var addedLines = _lines.Count - oldLineCount + 1;
            AppendedParses++;
            var start = Math.Max(0, previousLines - 1);
            if (addedLines <= ProgressiveLineLimit)
            {
                _parser.ParseLines(_lines, start, _lines.Count);
                _parser.Finish(_lines);
                OnParsed(text, append: true);
            }
            else
            {
                BuildProgressive(start, generation, token, text);
            }
            return;
        }

        FullParses++;
        _parseCts ??= new CancellationTokenSource();
        _parser.Reset();
        ReplaceLines(text);
        ReleaseImagesForMissingBlocks(reset: true);
        ValidateSelection(); // 解析前按旧条目先裁剪一次；OnParsed 在 BuildEntries 后按新条目再校验。
        if (_lines.Count <= FullParseLineLimit)
        {
            _parser.ParseLines(_lines, 0, _lines.Count);
            _parser.Finish(_lines);
            OnParsed(text, append: false);
            return;
        }
        BuildProgressive(0, generation, token, text);
    }

    /// <summary>
    /// 增量路径：新增原始后缀做换行归一。上一片原始文本以 '\r' 结尾时，整段归一已把该 '\r'
    /// 折成 '\n'；若新后缀以 '\n' 开头，二者构成跨片 CRLF，需要跳过这个 '\n' 才能与整段归一等价。
    /// </summary>
    private string NormalizeIncrementalSuffix(string raw)
    {
        var start = _rawText.Length;
        if (_rawText.Length > 0 && _rawText[^1] == '\r' && start < raw.Length && raw[start] == '\n') start++;
        return raw[start..].Replace("\r\n", "\n").Replace('\r', '\n');
    }

    /// <summary>整段清洗（首片 / 非追加 / 非前缀 / 含 ESC 的不安全边界）：ANSI 清洗 + 换行归一。</summary>
    private static string NormalizeFull(string raw) =>
        AnsiText.Strip(raw).Replace("\r\n", "\n").Replace('\r', '\n');

    private void ReplaceLines(string text)
    {
        _lines.Clear();
        _lines.AddRange(text.Split('\n'));
        _builtText = text;
    }

    /// <summary>把规范化后的新增后缀增量追加到 _lines（与整段 Split('\n') 等价），不重建未变行。</summary>
    private void AppendLines(string suffix)
    {
        if (suffix.Length == 0) return;
        _builtText = string.Concat(_builtText, suffix);
        if (_lines.Count == 0)
        {
            _lines.AddRange(suffix.Split('\n'));
            return;
        }
        var lineStart = 0;
        for (var i = 0; i < suffix.Length; i++)
        {
            if (suffix[i] != '\n') continue;
            var segment = suffix[lineStart..i];
            if (lineStart == 0) _lines[^1] += segment;
            else _lines.Add(segment);
            lineStart = i + 1;
        }
        var tail = suffix[lineStart..];
        if (lineStart == 0) _lines[^1] += tail;
        else _lines.Add(tail);
    }

    private void BuildProgressive(int start, int generation, CancellationToken ct, string text)
    {
        ValidateSelection(); // 后台分片前按旧条目先裁剪；分片回调与 OnParsed 在 BuildEntries 后按新条目再校验。
        var index = start;
        UiWorkScheduler.Ui.Post(UiWorkTier.Background, () =>
        {
            if (ct.IsCancellationRequested || generation != _rebuildGeneration) return true;
            var started = Stopwatch.GetTimestamp();
            do
            {
                var end = Math.Min(_lines.Count, index + ProgressiveSubChunkLines);
                _parser.ParseLines(_lines, index, end);
                index = end;
            }
            while (index < _lines.Count &&
                   Stopwatch.GetElapsedTime(started).TotalMilliseconds < ProgressiveSliceMs);
            BuildEntries();
            ValidateSelection();
            InvalidateMeasure();
            InvalidateVisual();
            if (index < _lines.Count) return false;
            _parser.Finish(_lines);
            OnParsed(text, append: false);
            return true;
        }, ct, null, "MarkdownView.progressive");
    }

    private void OnParsed(string text, bool append)
    {
        _parseComplete = true;
        _builtText = text;
        BuildEntries(append);
        ValidateSelection();
        ReleaseImagesForMissingBlocks(reset: false);
        _plainDirty = true;
        if (!append) _heights.Clear();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void ReleaseImagesForMissingBlocks(bool reset)
    {
        var live = new HashSet<MdBlock>(_parser.Blocks);
        var stale = _images.Keys.Where(b => !live.Contains(b)).ToList();
        foreach (var block in stale)
        {
            _images[block].Dispose();
            _images.Remove(block);
            _heights.Remove(block);
        }
        foreach (var block in _layouts.Keys.Where(b => !live.Contains(b)).ToList()) _layouts.Remove(block);
        foreach (var block in _heights.Keys.Where(b => !live.Contains(b)).ToList()) _heights.Remove(block);
        if (reset) ReleaseImages();
    }

    private void ReleaseImages()
    {
        foreach (var state in _images.Values) state.Dispose();
        _images.Clear();
        foreach (var block in _parser.Blocks)
        {
            if (block is not MdImage) continue;
            _layouts.Remove(block);
            _heights.Remove(block);
        }
    }

    private void RestartImages()
    {
        if (!_parseComplete) return;
        ReleaseImages();
        InvalidateMeasure();
        InvalidateVisual();
    }

    // ─────────────────────────── 模型 → 选区条目 ───────────────────────────

    private sealed class SelectionEntry(MdBlock block, int row, int column, InlineModel? model, string? code)
    {
        public MdBlock Block { get; set; } = block;
        public int Row { get; } = row;
        public int Column { get; } = column;
        public InlineModel? Model { get; } = model;
        public string? Code { get; } = code;
        public int Length => Code?.Length ?? Model?.LayoutLength ?? 0;
        public string Text => Code ?? Model?.LayoutText ?? "";

        public string Slice(int start, int length) =>
            Code is { } code
                ? code.Substring(Math.Clamp(start, 0, code.Length), Math.Clamp(length, 0, code.Length - Math.Clamp(start, 0, code.Length)))
                : Model?.Slice(start, length) ?? "";
    }

    private sealed class InlineModel(List<ModelSegment> segments, string plainText, string layoutText, int layoutLength)
    {
        public InlineModel(List<ModelSegment> segments, int layoutLength)
            : this(segments, "", "", layoutLength)
        {
        }

        public List<ModelSegment> Segments { get; } = segments;
        public string PlainText { get; } = plainText;
        public string LayoutText { get; } = layoutText;
        public int LayoutLength { get; } = layoutLength;

        public string Slice(int start, int length)
        {
            if (length <= 0) return "";
            var end = start + length;
            var builder = new StringBuilder();
            foreach (var segment in Segments)
            {
                var segEnd = segment.LayoutStart + segment.LayoutLength;
                if (segEnd <= start || segment.LayoutStart >= end) continue;
                if (segment.IsMath)
                {
                    builder.Append(segment.Text);
                    continue;
                }
                var localStart = Math.Max(start, segment.LayoutStart) - segment.LayoutStart;
                var localEnd = Math.Min(end, segEnd) - segment.LayoutStart;
                builder.Append(segment.Text.AsSpan(localStart, localEnd - localStart));
            }
            return builder.ToString();
        }
    }

    private sealed class ModelSegment
    {
        public int LayoutStart;
        public int LayoutLength;
        public bool IsMath;
        public string Text = "";
        public MdInline? Source;
        public TokenKind? Token;
    }

    private void BuildEntries(bool append = false)
    {
        var blocks = _parser.Blocks;
        // 流式追加：解析器保留前缀块的实例身份，尾部未封口段落换成新实例。
        // 只复用引用相同的段落 / 标题 / 列表 / 引用块的 InlineModel，避免每个分片把整篇
        // 正文的模型与两套 StringBuilder 全部重建（逐 chunk 的 O(n²) 分配）。
        var reuseCount = append ? MarkdownAppendPolicy.StablePrefixCount(_builtBlocks, blocks) : 0;
        List<InlineModel?>? reused = null;
        if (reuseCount > 0)
        {
            reused = new List<InlineModel?>(reuseCount);
            for (var i = 0; i < reuseCount; i++)
            {
                var block = blocks[i];
                var reusable = block is MdParagraph or MdHeading or MdListItem or MdQuote &&
                               _models.ContainsKey(block);
                reused.Add(reusable ? _models[block] : null);
            }
        }

        // U-09 表格前缀复用：解析器每次 FlushTable 都新建 MdTable / MdTableRow，引用身份不等；
        // 与上一次同位置的旧表按 (row, column) 逐格比对内容，一致的单元格复用旧模型与选区条目。
        // 必须在清空 _models / _entries 前完成配对读取。
        Dictionary<MdBlock, TableReuse>? tableReuse = null;
        List<(TableReuse Reuse, MdTable NewTable)>? tablePairs = null;
        if (append)
        {
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is not MdTable newTable) continue;
                if (i >= _builtBlocks.Count || _builtBlocks[i] is not MdTable oldTable) continue;
                var reuse = BuildTableReuse(oldTable, newTable);
                if (reuse is null) continue;
                (tableReuse ??= [])[newTable] = reuse;
                (tablePairs ??= []).Add((reuse, newTable));
            }
        }

        _entries.Clear();
        _models.Clear();
        _blockIndices.Clear();
        _blockRemap.Clear();
        for (var i = 0; i < blocks.Count; i++) _blockIndices[blocks[i]] = i;
        // 追加时前缀块的模型与条目实例都不变：沿用旧条目，排版缓存里的 TextItem 才不会
        // 指向旧条目（否则只能整篇丢排版缓存，等于每片都把全部块重新整形一遍）。
        var cache = append && _entryCache.Count > 0 ? _entryCache : null;
        HashSet<MdBlock>? recreated = null;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var oldModel = reused is not null && i < reused.Count ? reused[i] : null;
            switch (block)
            {
                case MdParagraph paragraph:
                {
                    var model = oldModel ?? BuildModel(paragraph.Inlines);
                    _models[block] = model;
                    AddEntry(block, -1, -1, model, null);
                    break;
                }
                case MdHeading heading:
                {
                    var model = oldModel ?? BuildModel(heading.Inlines);
                    _models[block] = model;
                    AddEntry(block, -1, -1, model, null);
                    break;
                }
                case MdListItem list:
                {
                    var model = oldModel ?? BuildModel(list.Inlines);
                    _models[block] = model;
                    AddEntry(block, -1, -1, model, null);
                    break;
                }
                case MdQuote quote:
                {
                    var model = oldModel ?? BuildModel(quote.Inlines);
                    _models[block] = model;
                    AddEntry(block, -1, -1, model, null);
                    break;
                }
                case MdCodeFence fence:
                    AddEntry(block, -1, -1, null, fence.Code);
                    break;
                case MdTable table:
                {
                    TableReuse? reuse = null;
                    tableReuse?.TryGetValue(table, out reuse);
                    if (reuse is not null) _blockRemap[reuse.OldTable] = table;
                    for (var r = 0; r < table.Rows.Count; r++)
                    {
                        var row = table.Rows[r];
                        for (var c = 0; c < row.Cells.Count; c++)
                        {
                            if (reuse is not null && reuse.Cells.TryGetValue((r, c), out var oldCell))
                            {
                                oldCell.Entry.Block = table;
                                _models[TableCellKey(table, r, c)] = oldCell.Model;
                                _entries.Add(oldCell.Entry);
                                continue;
                            }
                            var model = BuildModel(row.Cells[c]);
                            _models[TableCellKey(table, r, c)] = model;
                            if (append) (recreated ??= []).Add(block);
                            _entries.Add(new SelectionEntry(block, r, c, model, null));
                        }
                    }
                    break;
                }
            }
        }

        void AddEntry(MdBlock block, int row, int column, InlineModel? model, string? code)
        {
            if (cache is not null && cache.TryGetValue(block, out var cached) &&
                (model is null || ReferenceEquals(cached.Model, model)))
            {
                _entries.Add(cached);
                return;
            }
            if (cache is not null && cache.ContainsKey(block)) (recreated ??= []).Add(block);
            _entries.Add(new SelectionEntry(block, row, column, model, code));
        }
        // 选区条目换了实例：排版缓存里的 TextItem 持有旧条目，必须按新条目重建。
        // 高度缓存可以保留：Render 会对进入视口却缺排版的块按需 GetLayout 补建，
        // 因此流式追加 / 视口外回收后不会出现「有高度、没绘制」的空块。
        _entryByBlock.Clear();
        _entryByCell.Clear();
        _entryIndex.Clear();
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            _entryIndex[entry] = i;
            if (entry.Row < 0) _entryByBlock[entry.Block] = entry;
            else _entryByCell[(entry.Block, entry.Row, entry.Column)] = entry;
        }
        if (append)
        {
            // 表格可增量复用：旧表的 BlockLayout 迁到新表实例，前缀行 TextItem（含 TextLayout 引用）
            // 原样保留，只重建尾部变化 / 新增行；无需让 recreated 丢掉整张表的排版缓存。
            if (tablePairs is not null)
            {
                foreach (var (reuse, newTable) in tablePairs)
                {
                    var oldTable = reuse.OldTable;
                    if (!_layouts.TryGetValue(oldTable, out var oldLayout) || oldLayout.Kind != BlockKind.Table ||
                        oldTable.Columns != newTable.Columns)
                        continue;
                    _layouts.Remove(oldTable);
                    _heights.Remove(oldTable);
                    UpdateTableLayout(oldLayout, newTable, reuse.PrefixRows);
                    _layouts[newTable] = oldLayout;
                    _heights[newTable] = new HeightEntry(oldLayout.Width, oldLayout.Stamp, oldLayout.Height);
                    recreated?.Remove(newTable);
                }
            }
            // 追加只失效「条目被换掉 / 已不存在」的块，前缀块的排版与高度全部保留。
            foreach (var block in _layouts.Keys.Where(b => !_blockIndices.ContainsKey(b) ||
                                                           (recreated?.Contains(b) ?? false)).ToList())
                _layouts.Remove(block);
            foreach (var block in _heights.Keys.Where(b => !_blockIndices.ContainsKey(b) ||
                                                           (recreated?.Contains(b) ?? false)).ToList())
                _heights.Remove(block);
            _visibleButtons.Clear();
            ReconcileInteractionAfterRebuild();
        }
        else
        {
            _layouts.Clear();
            _visibleButtons.Clear();
            ResetInteractionState();
        }
        _entryCache.Clear();
        foreach (var entry in _entries)
            if (entry.Row < 0) _entryCache[entry.Block] = entry;
        _builtBlocks.Clear();
        _builtBlocks.AddRange(blocks);
    }

    private sealed class TableReuse(MdTable oldTable)
    {
        public MdTable OldTable { get; } = oldTable;
        public Dictionary<(int Row, int Column), (InlineModel Model, SelectionEntry Entry)> Cells { get; } = new();
        public int PrefixRows;
    }

    /// <summary>
    /// 配对同位置的新旧表格：列数一致才可复用；按 (row, column) 比较单元格片段内容 / 样式 / 链接目标，
    /// 一致的复用旧 InlineModel 与 SelectionEntry，并记录前缀未变行数供增量更新排版。
    /// </summary>
    private TableReuse? BuildTableReuse(MdTable oldTable, MdTable newTable)
    {
        if (oldTable.Columns != newTable.Columns) return null;
        var columns = Math.Max(1, newTable.Columns);
        var reuse = new TableReuse(oldTable);
        var prefixOpen = true;
        for (var r = 0; r < newTable.Rows.Count; r++)
        {
            var newRow = newTable.Rows[r];
            var oldRow = r < oldTable.Rows.Count ? oldTable.Rows[r] : null;
            var rowSame = oldRow is not null && oldRow.IsHeader == newRow.IsHeader &&
                          oldRow.Cells.Count == newRow.Cells.Count;
            for (var c = 0; c < newRow.Cells.Count && c < columns; c++)
            {
                var same = oldRow is not null && c < oldRow.Cells.Count && CellsEqual(oldRow.Cells[c], newRow.Cells[c]);
                if (same &&
                    _models.TryGetValue(TableCellKey(oldTable, r, c), out var model) &&
                    _entryByCell.TryGetValue((oldTable, r, c), out var entry))
                {
                    reuse.Cells[(r, c)] = (model, entry);
                }
                else
                {
                    rowSame = false;
                }
            }
            if (rowSame)
            {
                if (prefixOpen) reuse.PrefixRows++;
            }
            else
            {
                prefixOpen = false;
            }
        }
        if (reuse.PrefixRows > oldTable.Rows.Count) reuse.PrefixRows = oldTable.Rows.Count;
        return reuse;
    }

    private static bool CellsEqual(IReadOnlyList<MdInline> left, IReadOnlyList<MdInline> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a.Kind != b.Kind || a.Style != b.Style || a.IsFileRef != b.IsFileRef ||
                !string.Equals(a.Target, b.Target, StringComparison.Ordinal) ||
                !string.Equals(a.Text, b.Text, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 表格排版增量更新：保留前缀行已有的 TextItem / TextLayout 引用（只把 Block 重指向新表实例），
    /// 从首个变化 / 新增行起重排尾部行并重算 RowTops / Height；列宽沿用旧布局（列数与宽度未变才走到这里）。
    /// </summary>
    private void UpdateTableLayout(BlockLayout layout, MdTable table, int prefixRows)
    {
        var columns = Math.Max(1, table.Columns);
        var columnWidth = layout.ColumnWidths.Length > 0 ? layout.ColumnWidths[0] : 0;
        if (columnWidth <= 0)
        {
            layout.Height = 0;
            return;
        }
        var oldRowCount = layout.RowTops.Length;
        var oldTops = layout.RowTops;
        var oldHeight = layout.Height;
        var keptRows = Math.Min(prefixRows, Math.Min(oldRowCount, table.Rows.Count));
        var keepItems = keptRows * columns;
        if (layout.Items.Count > keepItems) layout.Items.RemoveRange(keepItems, layout.Items.Count - keepItems);
        if (layout.Cells.Count > keepItems) layout.Cells.RemoveRange(keepItems, layout.Cells.Count - keepItems);
        for (var i = 0; i < layout.Items.Count; i++) layout.Items[i].Block = table;

        var rowTops = new List<double>(table.Rows.Count);
        for (var r = 0; r < keptRows; r++) rowTops.Add(oldTops[r]);
        var y = keptRows == 0 ? 0d : keptRows < oldRowCount ? oldTops[keptRows] : oldHeight - 2;
        var cellWidth = Math.Max(1, columnWidth - 16);
        for (var r = keptRows; r < table.Rows.Count; r++)
        {
            var row = table.Rows[r];
            var rowHeight = 24d;
            for (var c = 0; c < columns; c++)
            {
                var model = _models[TableCellKey(table, r, c)];
                var size = row.IsHeader ? _style.TableHead : _style.TableCell;
                var weight = row.IsHeader ? FontWeight.SemiBold : FontWeight.Normal;
                var text = BuildTextLayout(model, cellWidth, size,
                    new Typeface(_style.Ui, FontStyle.Normal, weight), double.NaN, TextWrapping.Wrap, _style.Fg);
                var entry = EntryOf(table, r, c);
                var item = new TextItem(table, text, entry)
                {
                    X = c * columnWidth + 8,
                    Y = y + 5,
                };
                layout.Cells.Add(item);
                layout.Items.Add(item);
                rowHeight = Math.Max(rowHeight, text.Height + 10);
            }
            rowTops.Add(y);
            y += rowHeight;
        }
        layout.RowTops = rowTops.ToArray();
        layout.Height = y + 2;
        layout.Block = table;
    }

    private static object TableCellKey(MdBlock block, int row, int column) => (block, row, column);

    private static InlineModel BuildModel(IReadOnlyList<MdInline> inlines)
    {
        var segments = new List<ModelSegment>();
        var plain = new StringBuilder();
        var layout = new StringBuilder();
        var offset = 0;
        foreach (var inline in inlines)
        {
            var segment = new ModelSegment { LayoutStart = offset, Source = inline };
            if (inline.Kind == MdInlineKind.Math)
            {
                segment.IsMath = true;
                segment.LayoutLength = 1;
                segment.Text = inline.Text;
                plain.Append(inline.Text);
                layout.Append('\uFFFC');
            }
            else
            {
                segment.LayoutLength = inline.Text.Length;
                segment.Text = inline.Text;
                plain.Append(inline.Text);
                layout.Append(inline.Text);
            }
            offset += segment.LayoutLength;
            segments.Add(segment);
        }
        return new InlineModel(segments, plain.ToString(), layout.ToString(), offset);
    }

    private (int first, int firstChar, int last, int lastChar) SelectionRange()
    {
        var count = _entries.Count;
        if (count == 0) return (0, 0, 0, 0);
        var a = Math.Clamp(_selAnchorBlock, 0, count - 1);
        var b = Math.Clamp(_selFocusBlock, 0, count - 1);
        var anchorChar = Math.Clamp(_selAnchorChar, 0, _entries[a].Length);
        var focusChar = Math.Clamp(_selFocusChar, 0, _entries[b].Length);
        if (a < b) return (a, anchorChar, b, focusChar);
        if (a > b) return (b, focusChar, a, anchorChar);
        var start = Math.Min(anchorChar, focusChar);
        var end = Math.Max(anchorChar, focusChar);
        return (a, start, a, end);
    }

    // ─────────────────────────── 布局 ───────────────────────────

    /// <summary>选区端点的稳定标识（块实例 + 表格行 / 列 + 字符偏移）：流式重建后按它校验范围。</summary>
    private readonly record struct SelectionAnchor(MdBlock Block, int Row, int Column, int CharIndex);

    private int _selAnchorBlock;
    private int _selFocusBlock;
    private int _selAnchorChar;
    private int _selFocusChar;
    private SelectionAnchor? _selAnchorIdentity;
    private SelectionAnchor? _selFocusIdentity;

    private double BaseFontSize => FontSize > 0 ? FontSize : _style.Chat;

    private double BaseLineHeight => LineHeight > 0 ? LineHeight : _style.ChatLine;

    private double ResolveWidth(double available) =>
        double.IsFinite(available) && available > 0 ? Math.Floor(available) : _lastWidth > 0 ? _lastWidth : 600;

    /// <summary>
    /// 视口（窗口 → 本控件本地坐标的可见矩形）变化时补画：滚动 / 行重排只平移控件，未标脏的控件
    /// 不会重跑 <see cref="Render"/>，按视口剪掉的块就一直没有绘制命令，表现为正文整片空白。
    /// 上次绘制已经覆盖新视口时不重绘，小幅滚动仍由 ±200px 预绘余量承担。
    /// </summary>
    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (_tops.Count == 0) return;
        var clip = e.EffectiveViewport.Intersect(new Rect(Bounds.Size));
        if (clip.Width <= 0 || clip.Height <= 0) return;
        if (clip.Top >= _drawnTop - 0.5 && clip.Bottom <= _drawnBottom + 0.5) return;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            return MeasureMarkdown(availableSize);
        }
        finally
        {
            UiAllocStats.NoteMeasure(GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
    }

    private Size MeasureMarkdown(Size availableSize)
    {
        LayoutRunsForTest++;
        _frameStamp++;
        var width = ResolveWidth(availableSize.Width);
        var widthChanged = Math.Abs(width - _lastWidth) > 0.01;
        if (widthChanged)
        {
            // 宽度变化：布局失效，高度按宽度戳记保留为占位（视口内块在 Render / GetLayout 时按新宽度重建）。
            _lastWidth = width;
            _layouts.Clear();
            _visibleButtons.Clear();
            ResetInteractionState();
        }
        var blocks = _parser.Blocks;
        _tops.Clear();
        _blockHeights.Clear();
        var y = 0d;
        var clip = VisibleClip();
        var shrink = ShrinkToContent;
        var naturalWidth = 0d;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var (top, bottom) = MarkdownHeadingLayout.Margins(block);
            var height = GetHeightForMeasure(block, i, width, y + top, clip, out var contentWidth);
            if (shrink)
            {
                if (contentWidth >= 0) naturalWidth = Math.Max(naturalWidth, contentWidth);
                else shrink = false;
            }
            _tops.Add(y + top);
            _blockHeights.Add(height);
            y += top + height + bottom + (i < blocks.Count - 1 ? BlockGap : 0);
        }
        _contentHeight = y;
        TrimLayouts();
        if (widthChanged || _frameStamp % LayoutTraceEveryN == 0)
            StartTrace.Mark($"md.layout hit={LayoutHitsForTest} miss={LayoutMissesForTest} " +
                            $"layouts={_layouts.Count} heights={_heights.Count} width={width:0}");
        var desiredWidth = width;
        if (ShrinkToContent)
        {
            // 空文本不占宽；全部是单行段落时取最宽一行取整 + 1px 余量，避免下一拍被边界折成两行。
            desiredWidth = blocks.Count == 0
                ? 0
                : shrink ? Math.Min(width, Math.Ceiling(naturalWidth) + 1) : width;
        }
        return new Size(desiredWidth, Math.Max(0, y));
    }

    /// <summary>
    /// 测量通道：高度只查 / 写高度缓存，未命中只建一次临时布局取高度；
    /// 只有视口附近块（表格 / 图片始终保留）进入 <see cref="_layouts"/>，其余立即丢弃。
    /// </summary>
    private double GetHeightForMeasure(MdBlock block, int blockIndex, double width, double blockTop, Rect? clip,
        out double contentWidth)
    {
        if (_heights.TryGetValue(block, out var existing) && existing.Stamp == _themeStamp)
        {
            if (Math.Abs(existing.Width - width) < 0.01)
            {
                LayoutHitsForTest++;
                contentWidth = existing.ContentWidth;
                return existing.Height;
            }
            // 宽度戳记不同：视口内块立即按新宽度重建布局并修正高度；视口外沿用旧高度占位，延迟重建。
            if (clip is { } viewport && IsNearViewport(blockTop, existing.Height, viewport))
            {
                LayoutMissesForTest++;
                var rebuilt = BuildBlock(block, width);
                rebuilt.Width = width;
                rebuilt.Stamp = _themeStamp;
                rebuilt.Used = _frameStamp;
                _heights[block] = new HeightEntry(width, _themeStamp, rebuilt.Height, rebuilt.ContentWidth);
                _layouts[block] = rebuilt;
                contentWidth = rebuilt.ContentWidth;
                return rebuilt.Height;
            }
            StaleHeightPlaceholdersForTest++;
            contentWidth = -1; // 新宽度下未重建：固有宽未知，按铺满处理。
            return existing.Height;
        }
        LayoutMissesForTest++;
        var layout = BuildBlock(block, width);
        layout.Width = width;
        layout.Stamp = _themeStamp;
        layout.Used = _frameStamp;
        _heights[block] = new HeightEntry(width, _themeStamp, layout.Height, layout.ContentWidth);
        if (ShouldRetainLayout(block, blockIndex, blockTop, layout.Height, clip))
            _layouts[block] = layout;
        else
            DiscardedLayoutsForTest++;
        contentWidth = layout.ContentWidth;
        return layout.Height;
    }

    private static bool IsNearViewport(double top, double height, Rect visible) =>
        top + height >= visible.Top - LayoutMargin && top <= visible.Bottom + LayoutMargin;

    private bool ShouldRetainLayout(MdBlock block, int blockIndex, double top, double height, Rect? clip)
    {
        // 表格 / 图片保留常驻布局：U-09 前缀复用的表格布局迁移与图片状态依赖它。
        if (block is MdTable or MdImage || _images.ContainsKey(block)) return true;
        if (clip is { } visible) return IsNearViewport(top, height, visible);
        // 离树 / 首次排列尚无视口：只保留头部邻近余量，首次 Render 后按绘制范围裁剪。
        return blockIndex < LayoutKeep;
    }

    private void TrimLayouts()
    {
        if (_layouts.Count == 0) return;
        var count = _parser.Blocks.Count;
        if (count == 0)
        {
            _layouts.Clear();
            return;
        }
        var (start, end) = RetentionBlockRange();
        var stale = new List<MdBlock>();
        for (var i = 0; i < count; i++)
        {
            if (i >= start && i <= end) continue;
            var block = _parser.Blocks[i];
            if (block is MdTable or MdImage || _images.ContainsKey(block)) continue;
            if (_layouts.ContainsKey(block)) stale.Add(block);
        }
        foreach (var block in stale) _layouts.Remove(block);
    }

    /// <summary>裁剪保留范围：可见视口 ± 余量；离树时回退最后一次实际绘制范围，无记录则保留全部。</summary>
    private (int start, int end) RetentionBlockRange()
    {
        var count = _parser.Blocks.Count;
        if (count == 0) return (0, -1);
        if (_tops.Count != count || _blockHeights.Count != count) return (0, count - 1);
        if (VisibleClip() is { } clip)
            return ContentRange(clip.Top - LayoutMargin, clip.Bottom + LayoutMargin);
        if (_drawnBottom >= _drawnTop)
            return ContentRange(_drawnTop - LayoutMargin, _drawnBottom + LayoutMargin);
        return (0, count - 1);
    }

    private (int start, int end) ContentRange(double top, double bottom)
    {
        var start = FirstBlockBottomAtOrAfter(top);
        var end = LastBlockTopAtOrBefore(bottom);
        return (start, Math.Max(start, end));
    }

    private (int start, int end) VisibleBlockRange()
    {
        if (_tops.Count == 0) return (0, -1);
        if (VisibleClip() is not { } clip) return (0, _tops.Count - 1);
        return ContentRange(clip.Top - LayoutMargin, clip.Bottom + LayoutMargin);
    }

    /// <summary>满足「块底边 ≥ y」的最小块下标；没有时返回块数。</summary>
    private int FirstBlockBottomAtOrAfter(double y)
    {
        var lo = 0;
        var hi = _tops.Count - 1;
        var result = _tops.Count;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_tops[mid] + _blockHeights[mid] >= y)
            {
                result = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return result;
    }

    /// <summary>满足「块顶边 ≤ y」的最大块下标；没有时返回 -1。</summary>
    private int LastBlockTopAtOrBefore(double y)
    {
        var lo = 0;
        var hi = _tops.Count - 1;
        var result = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_tops[mid] <= y)
            {
                result = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return result;
    }

    /// <summary>按块顶 / 高度前缀和二分定位纵向坐标所在块；未测量或与解析块不同步时返回 -1。</summary>
    private int BlockIndexAt(double y)
    {
        var count = _tops.Count;
        if (count == 0 || count != _parser.Blocks.Count || _blockHeights.Count != count) return -1;
        var index = FirstBlockBottomAtOrAfter(y);
        return index >= count ? count - 1 : index;
    }

    private Rect? VisibleClip()
    {
        if (_testViewport is { } testViewport) return testViewport;
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return null;
        var clip = new Rect(0, 0, Bounds.Width, Bounds.Height);
        foreach (var ancestor in this.GetVisualAncestors())
        {
            if (ancestor is not Visual visual || visual.Bounds.Width <= 0 || visual.Bounds.Height <= 0) continue;
            if (visual.TranslatePoint(default, this) is not { } origin) continue;
            var rect = new Rect(origin, visual.Bounds.Size);
            if (rect.Intersects(clip)) clip = clip.Intersect(rect);
        }
        return clip;
    }

    private double TopOf(MdBlock block)
    {
        var index = IndexOf(block);
        return index >= 0 && index < _tops.Count ? _tops[index] : 0;
    }

    private readonly Dictionary<MdBlock, int> _blockIndices = new();

    private int IndexOf(MdBlock block) =>
        _blockIndices.TryGetValue(block, out var index) ? index : -1;

    private BlockLayout GetLayout(MdBlock block, double width)
    {
        if (_layouts.TryGetValue(block, out var existing) &&
            Math.Abs(existing.Width - width) < 0.01 && existing.Stamp == _themeStamp)
        {
            LayoutHitsForTest++;
            existing.Used = _frameStamp;
            return existing;
        }
        LayoutMissesForTest++;
        var layout = BuildBlock(block, width);
        layout.Width = width;
        layout.Used = _frameStamp;
        layout.Stamp = _themeStamp;
        _layouts[block] = layout;
        var changed = _heights.TryGetValue(block, out var old) &&
                      (Math.Abs(old.Height - layout.Height) > 0.01 ||
                       Math.Abs(old.Width - width) > 0.01 || old.Stamp != _themeStamp);
        _heights[block] = new HeightEntry(width, _themeStamp, layout.Height, layout.ContentWidth);
        // 宽度变化首帧用旧高度占位；视口内按需重建后高度变了，重测修正前缀和。
        if (changed && _tops.Count == _parser.Blocks.Count && _blockHeights.Count == _tops.Count)
        {
            // X-08 / ui-surface -Full 取证：Render 补建刚进视口的块时高度变化会走到这里，
            // 渲染过程内同步 InvalidateMeasure 会抛「Visual was invalidated during the render pass」，
            // 排到下一拍重测即可（滚动期间 Measure 本来也会补跑）。
            if (_rendering)
            {
                DeferredMeasurePostsForTest++;
                Dispatcher.UIThread.Post(() => InvalidateMeasure(), DispatcherPriority.Background);
            }
            else
            {
                InvalidateMeasure();
            }
        }
        return layout;
    }

    /// <summary>按当前测量宽度取布局：缓存缺失（被裁 / 宽度变化 / 未测量）时走 <see cref="GetLayout"/> 补建。</summary>
    private BlockLayout? LayoutFor(MdBlock block)
    {
        var width = _lastWidth > 0 ? _lastWidth : Bounds.Width;
        if (_layouts.TryGetValue(block, out var existing) &&
            Math.Abs(existing.Width - width) < 0.01 && existing.Stamp == _themeStamp)
        {
            if (width > 0) LayoutHitsForTest++;
            existing.Used = _frameStamp;
            return existing;
        }
        if (width <= 0) return existing;
        return GetLayout(block, width);
    }

    private sealed class HeightEntry(double width, int stamp, double height, double contentWidth = -1)
    {
        public double Width { get; } = width;
        public int Stamp { get; } = stamp;
        public double Height { get; } = height;
        /// <summary>单行段落的固有文本宽；-1 表示该块不可按内容收缩（列表 / 代码 / 表格 / 图片 / 多行段落）。</summary>
        public double ContentWidth { get; } = contentWidth;
    }

    private enum BlockKind
    {
        Paragraph,
        Heading,
        List,
        Quote,
        Code,
        Table,
        Image,
        Rule,
        Math,
        Mermaid,
        Json,
    }

    private sealed class BlockLayout(MdBlock block, BlockKind kind)
    {
        public MdBlock Block { get; set; } = block;
        public BlockKind Kind { get; } = kind;
        public int Stamp;
        public long Used;
        public double Width;
        /// <summary>单行段落的固有文本宽；-1 表示不可按内容收缩。</summary>
        public double ContentWidth = -1;
        public double CardWidth;
        public double Height;
        public double HOffset;
        public double HMax;
        public double VOffset;
        public double VMax;
        public readonly List<TextItem> Items = [];
        public readonly List<TextItem> Cells = [];
        public double[] ColumnWidths = [];
        public double[] RowTops = [];
        public double TableWidth;
        public double Indent;
        public TextLayout? MarkerLayout;
        public double MarkerX;
        public double MarkerWidth;
        public IBrush? MarkerBrush;
        public TextLayout? Body;
        public double BodyX;
        public double BodyY;
        public double BodyWidth;
        public double BodyHeight;
        public string CopyText = "";
        public string CopyLabel = "";
        public string? Feedback;
        public Rect CopyButton;
        public ModelRunSource? Source;
        public FormattedText? HintText;
        public string? CachedCopyLabel;
        public FormattedText? CachedCopyText;
        public TextLayout? JsonHeaderTitle;
        public TextLayout? JsonHeaderMeta;
        public TextLayout? JsonTail;
        public ImageState? Image;
        public Rect? ImageRect;
        public Rect? AltRect;
        public MBox? MathBox;
        public double MathX;
        public double MathY;
        public Diagram? Diagram;
        public double DiagramScale = 1;
        public double DiagramX;
        public double DiagramY;
    }

    private sealed class TextItem(MdBlock block, TextLayout layout, SelectionEntry? entry)
    {
        public MdBlock Block { get; set; } = block;
        public TextLayout Layout { get; } = layout;
        public SelectionEntry? Entry { get; } = entry;
        public double X;
        public double Y;
        /// <summary>行内代码底色区域（TextLayout 本地坐标）；Render 时画在文字下面。</summary>
        public readonly List<Rect> CodeChips = [];
    }

    private BlockLayout BuildBlock(MdBlock block, double width)
    {
        var layout = block switch
        {
            MdParagraph paragraph => BuildParagraph(paragraph, width),
            MdHeading heading => BuildHeading(heading, width),
            MdListItem list => BuildList(list, width),
            MdQuote quote => BuildQuote(quote, width),
            MdCodeFence fence => BuildCode(fence, width),
            MdTable table => BuildTable(table, width),
            MdImage image => BuildImage(image, width),
            MdRule rule => BuildRule(rule, width),
            MdMathBlock math => BuildMathBlock(math, width),
            MdMermaidBlock mermaid => BuildMermaid(mermaid, width),
            MdJsonBlock json => BuildJson(json, width),
            _ => new BlockLayout(block, BlockKind.Paragraph) { Width = width },
        };
        layout.Width = width;
        return layout;
    }

    private BlockLayout BuildParagraph(MdParagraph block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Paragraph);
        var model = _models[block];
        var text = BuildTextLayout(model, width, BaseFontSize, NormalTypeface(), BaseLineHeight, TextWrapping.Wrap,
            null, false, out var source);
        layout.Source = source;
        var item = new TextItem(block, text, EntryOf(block));
        CollectCodeChips(item, model);
        layout.Items.Add(item);
        layout.Height = text.Height;
        // 只把单行段落当作可收缩块；折行段落 / 其余块按可用宽度铺满。
        layout.ContentWidth = text.TextLines.Count <= 1 ? text.WidthIncludingTrailingWhitespace : -1;
        return layout;
    }

    /// <summary>行内代码的底色区域：参考端 code chip（12% 前景 + 1/5px padding）。</summary>
    private static void CollectCodeChips(TextItem item, InlineModel model)
    {
        foreach (var segment in model.Segments)
        {
            if (segment.Source is not { Style: MdInlineStyle.Code, IsFileRef: false }) continue;
            if (segment.LayoutLength <= 0) continue;
            foreach (var rect in item.Layout.HitTestTextRange(segment.LayoutStart, segment.LayoutLength))
            {
                if (rect.Width > 0) item.CodeChips.Add(rect);
            }
        }
    }

    /// <summary>行内代码 chip 底：垂直按行内文字收窄（code 字号 + 2），左右各 2px。</summary>
    private void DrawCodeChips(DrawingContext context, TextItem item, Point origin)
    {
        if (item.CodeChips.Count == 0) return;
        var height = Math.Max(4, _style.InlineCode + 2);
        foreach (var rect in item.CodeChips)
        {
            var h = Math.Min(height, Math.Max(4, rect.Height - 1));
            var chip = new Rect(rect.X - 4, rect.Center.Y - h / 2, rect.Width + 8, h);
            if (chip.Width <= 0) continue;
            context.DrawRectangle(_style.Fg12, null, chip.Translate(new Vector(origin.X, origin.Y)), 4, 4);
        }
    }

    private BlockLayout BuildHeading(MdHeading block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Heading);
        var model = _models[block];
        var level = MarkdownHeadingLayout.ClampLevel(block.Level);
        var size = _style.Headings[level - 1];
        var weight = MarkdownHeadingLayout.HeadingWeight(level);
        // 参考端：全部标题用前景色，权重 600；层级只靠字号区分。
        var text = BuildTextLayout(model, width, size, new Typeface(_style.Ui, FontStyle.Normal, weight), double.NaN,
            TextWrapping.Wrap, _style.Fg, false, out var source);
        layout.Source = source;
        var item = new TextItem(block, text, EntryOf(block));
        CollectCodeChips(item, model);
        layout.Items.Add(item);
        // h2 下方 1px 分隔线，与参考端一致。
        layout.Height = text.Height + (level == 2 ? 4 : 0);
        return layout;
    }

    private BlockLayout BuildList(MdListItem block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.List);
        var model = _models[block];
        var indent = block.Indent * 4.0;
        // 标记列 = 标记实际宽 + 6px 间隔（参考端 list-style 的视觉间隔），至少 16。
        var markerWidth = Math.Max(16.0, Math.Ceiling(TextWidth(block.Marker, BaseFontSize, FontWeight.Normal)) + 6);
        var bodyWidth = Math.Max(1, width - indent - markerWidth);
        var marker = BuildTextLayout(BuildModel([MdInline.TextRun(block.Marker)]), markerWidth, BaseFontSize,
            NormalTypeface(), BaseLineHeight, TextWrapping.NoWrap);
        var body = BuildTextLayout(model, bodyWidth, BaseFontSize, NormalTypeface(), BaseLineHeight, TextWrapping.Wrap,
            null, false, out var source);
        layout.Source = source;
        var item = new TextItem(block, body, EntryOf(block));
        CollectCodeChips(item, model);
        item.X = indent + markerWidth;
        layout.Items.Add(item);
        layout.Indent = indent;
        layout.MarkerLayout = marker;
        layout.MarkerX = indent;
        layout.MarkerWidth = markerWidth;
        layout.MarkerBrush = block.IsTask ? _style.Task : _style.Muted;
        layout.Height = Math.Max(body.Height, marker.Height);
        return layout;
    }

    private BlockLayout BuildQuote(MdQuote block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Quote);
        var model = _models[block];
        var bodyWidth = Math.Max(1, width - 13);
        var body = BuildTextLayout(model, bodyWidth, BaseFontSize, NormalTypeface(), BaseLineHeight, TextWrapping.Wrap,
            _style.Muted, false, out var source);
        layout.Source = source;
        var item = new TextItem(block, body, EntryOf(block));
        item.X = 13;
        item.Y = 2;
        CollectCodeChips(item, model);
        layout.Items.Add(item);
        layout.Body = body;
        layout.BodyX = 13;
        layout.BodyY = 2;
        layout.BodyWidth = bodyWidth;
        layout.Height = body.Height + 4;
        return layout;
    }

    private BlockLayout BuildCode(MdCodeFence block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Code);
        var body = BuildCodeLayout(block, out var source);
        layout.Source = source;
        const double headerHeight = 28;
        var bodyHeight = body.Height + 20;
        layout.Height = 2 + headerHeight + bodyHeight;
        layout.Body = body;
        layout.BodyX = 12;
        layout.BodyY = 1 + headerHeight + 10;
        layout.BodyWidth = Math.Max(1, width - 2);
        layout.BodyHeight = bodyHeight;
        layout.HMax = Math.Max(0, body.WidthIncludingTrailingWhitespace + 24 - width);
        layout.CopyText = block.Code;
        layout.CopyLabel = "Copy";
        var codeItem = new TextItem(block, body, EntryOf(block)) { X = 12, Y = layout.BodyY };
        layout.Items.Add(codeItem);
        var label = block.Language.Length > 0 ? block.Language.ToUpperInvariant() : "CODE";
        layout.HintText = MakeFormatted(label, 10, FontWeight.SemiBold, _style.Muted);
        var buttonWidth = CopyButtonWidth();
        layout.CopyButton = new Rect(width - buttonWidth - 8, 1 + (headerHeight - 20) / 2, buttonWidth, 20);
        return layout;
    }

    private TextLayout BuildCodeLayout(MdCodeFence block, out ModelRunSource source)
    {
        var code = block.Code;
        var model = BuildCodeModel(code, block.Language);
        return BuildTextLayout(model, double.PositiveInfinity, _style.Code, MonoTypeface(), double.NaN,
            TextWrapping.NoWrap, null, true, out source);
    }

    private InlineModel BuildCodeModel(string code, string language)
    {
        var segments = new List<ModelSegment>();
        var offset = 0;
        StringBuilder? merge = null;
        var mergeIndex = -1;
        void FlushMerge()
        {
            if (merge is null) return;
            segments[mergeIndex].Text = merge.ToString();
            merge = null;
            mergeIndex = -1;
        }
        void Add(string text, TokenKind? token = null)
        {
            if (text.Length == 0) return;
            if (segments.Count > 0 && segments[^1].Token == token)
            {
                if (merge is null)
                {
                    mergeIndex = segments.Count - 1;
                    merge = new StringBuilder(segments[mergeIndex].Text);
                }
                merge.Append(text);
                segments[mergeIndex].LayoutLength += text.Length;
                offset += text.Length;
                return;
            }
            FlushMerge();
            segments.Add(new ModelSegment
            {
                LayoutStart = offset,
                LayoutLength = text.Length,
                Text = text,
                Source = MdInline.TextRun(text),
                Token = token,
            });
            offset += text.Length;
        }

        var lang = MarkdownTextHelpers.TokenLang(language);
        if (lang is null || code.Length >= CodeText.ChunkedHighlightChars)
        {
            Add(code);
        }
        else
        {
            var start = 0;
            var firstLine = true;
            while (start <= code.Length)
            {
                if (!firstLine) Add("\n");
                var end = code.IndexOf('\n', start);
                var length = (end < 0 ? code.Length : end) - start;
                FileViewerViewModel.ScanInto(code.AsSpan(start, length), lang, _codeTokens);
                foreach (var token in _codeTokens)
                    Add(token.Text, token.Kind == TokenKind.Plain ? null : token.Kind);
                firstLine = false;
                if (end < 0) break;
                start = end + 1;
            }
        }
        FlushMerge();
        return new InlineModel(segments, offset);
    }

    private BlockLayout BuildTable(MdTable block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Table);
        var columns = Math.Max(1, block.Columns);
        var wide = columns >= 5;
        var available = Math.Max(1, width - 2);
        var columnWidth = wide ? 168 : Math.Max(56, Math.Floor(available / columns));
        layout.TableWidth = columnWidth * columns;
        layout.HMax = Math.Max(0, layout.TableWidth - available);
        layout.ColumnWidths = new double[columns];
        for (var c = 0; c < columns; c++) layout.ColumnWidths[c] = columnWidth;

        var rowTops = new List<double>(block.Rows.Count);
        var y = 0d;
        const double cellPadX = 10;
        var cellWidth = Math.Max(1, columnWidth - cellPadX * 2);
        for (var r = 0; r < block.Rows.Count; r++)
        {
            var row = block.Rows[r];
            var rowHeight = 24d;
            var rowCells = new List<TextItem>();
            for (var c = 0; c < columns; c++)
            {
                var inlines = c < row.Cells.Count ? row.Cells[c] : [];
                var model = _models[TableCellKey(block, r, c)];
                var size = row.IsHeader ? _style.TableHead : _style.TableCell;
                var weight = row.IsHeader ? FontWeight.SemiBold : FontWeight.Normal;
                var alignment = c < block.Alignments.Count ? block.Alignments[c] switch
                {
                    MdTableAlign.Center => TextAlignment.Center,
                    MdTableAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Left,
                } : TextAlignment.Left;
                var text = BuildTextLayout(model, cellWidth, size,
                    new Typeface(_style.Ui, FontStyle.Normal, weight), double.NaN, TextWrapping.Wrap, _style.Fg,
                    alignment: alignment);
                var entry = EntryOf(block, r, c);
                var item = new TextItem(block, text, entry)
                {
                    X = c * columnWidth + cellPadX,
                    Y = y + 5,
                };
                CollectCodeChips(item, model);
                rowCells.Add(item);
                layout.Cells.Add(item);
                layout.Items.Add(item);
                rowHeight = Math.Max(rowHeight, text.Height + 10);
                _ = inlines;
            }
            rowTops.Add(y);
            y += rowHeight;
        }
        layout.RowTops = rowTops.ToArray();
        layout.Height = y + 2;
        return layout;
    }

    private BlockLayout BuildImage(MdImage block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Image);
        var state = EnsureImage(block);
        if (state is { Failed: false, Bitmap: null })
        {
            // 解码中：占位高度按源图宽高比，换入位图不顶动下方内容。
            var natural = state.PixelWidth > 0 ? state.PixelWidth : AgentContentPolicy.DecodeWidth;
            var aspect = state.PixelWidth > 0 && state.PixelHeight > 0 ? (double)state.PixelHeight / state.PixelWidth : 0.6;
            var imageWidth = Math.Min(width, natural);
            imageWidth = Math.Max(imageWidth, 1);
            var imageHeight = Math.Max(imageWidth * aspect, 96);
            if (imageHeight > 420)
            {
                imageHeight = 420;
                imageWidth = Math.Min(imageWidth, 420 / aspect);
            }
            layout.Height = imageHeight;
            layout.ImageRect = new Rect(0, 0, imageWidth, imageHeight);
            layout.Image = state;
            return layout;
        }
        if (state is { Bitmap: { } } and not { Failed: true })
        {
            var pixelWidth = state.Bitmap.PixelSize.Width;
            var pixelHeight = state.Bitmap.PixelSize.Height;
            var aspect = pixelWidth > 0 && pixelHeight > 0 ? (double)pixelHeight / pixelWidth : 0.6;
            var imageWidth = Math.Min(width, Math.Max(1, pixelWidth > 0 ? pixelWidth : AgentContentPolicy.DecodeWidth));
            var imageHeight = Math.Max(imageWidth * aspect, 96);
            if (imageHeight > 420)
            {
                imageHeight = 420;
                imageWidth = Math.Min(imageWidth, 420 / aspect);
            }
            layout.Height = imageHeight;
            layout.ImageRect = new Rect(0, 0, imageWidth, imageHeight);
            layout.Image = state;
            return layout;
        }
        // alt 回退：只有文案，没有图片盒。
        var alt = BuildTextLayout(BuildModel([MdInline.TextRun(block.Alt, MdInlineStyle.ImageAlt)]), width,
            Math.Max(9, _style.Chat * 0.92), NormalTypeface(), double.NaN, TextWrapping.Wrap, _style.Muted);
        layout.Height = alt.Height;
        layout.AltRect = new Rect(0, 0, Math.Min(width, alt.Width + 2), alt.Height);
        return layout;
    }

    private BlockLayout BuildRule(MdRule block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Rule);
        layout.Height = 1;
        return layout;
    }

    private BlockLayout BuildMathBlock(MdMathBlock block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Math);
        var box = MathParser.Parse(block.Latex, 17, true);
        layout.MathBox = box;
        layout.MathX = 14;
        layout.MathY = 8;
        layout.HMax = Math.Max(0, box.W + 28 + 2 - width);
        layout.Height = box.H + 16 + 2;
        return layout;
    }

    private BlockLayout BuildMermaid(MdMermaidBlock block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Mermaid);
        var diagram = MermaidParser.Parse(block.Source, 12);
        layout.Diagram = diagram;
        var chartWidth = Math.Max(10, diagram.W + 4);
        var chartHeight = Math.Max(10, diagram.H + 4);
        var scale = width > 26 && chartWidth > width - 26 ? (width - 26) / chartWidth : 1;
        layout.DiagramScale = scale;
        layout.DiagramX = 12;
        layout.DiagramY = 10;
        layout.CardWidth = Math.Min(width, chartWidth * scale + 26);
        layout.Height = chartHeight * scale + 22;
        return layout;
    }

    private BlockLayout BuildJson(MdJsonBlock block, double width)
    {
        var layout = new BlockLayout(block, BlockKind.Json);
        var model = BuildJsonModel(block.Json);
        var body = BuildTextLayout(model, Math.Max(1, width - 20), _style.Code, MonoTypeface(), double.NaN,
            TextWrapping.Wrap, _style.Fg, false, out var source);
        layout.Source = source;
        layout.Body = body;
        layout.BodyX = 10;
        layout.BodyY = 26 + 8;
        layout.BodyWidth = Math.Max(1, width - 20);
        layout.BodyHeight = Math.Min(body.Height + 16, JsonBodyMaxHeight);
        layout.VMax = Math.Max(0, body.Height + 16 - JsonBodyMaxHeight);
        var tail = block.Truncated
            ? BuildTextLayout(BuildModel([MdInline.TextRun("Truncated: only the parseable prefix is rendered; see View full text for the full content", MdInlineStyle.ImageAlt)]),
                Math.Max(1, width - 20), 11, NormalTypeface(), double.NaN, TextWrapping.Wrap, _style.Muted)
            : null;
        layout.JsonTail = tail;
        layout.Height = 2 + 26 + layout.BodyHeight + (tail?.Height ?? 0) + (tail is null ? 0 : 6);
        layout.CopyText = block.Json;
        layout.CopyLabel = "Copy";
        layout.JsonHeaderTitle = BuildTextLayout(BuildModel([MdInline.TextRun("JSON")]), width, 10, NormalTypeface(),
            double.NaN, TextWrapping.NoWrap, _style.Muted);
        layout.JsonHeaderMeta = BuildTextLayout(BuildModel([MdInline.TextRun(JsonText.Describe(block.Json), MdInlineStyle.ImageAlt)]),
            width, 11, NormalTypeface(), double.NaN, TextWrapping.NoWrap, _style.Muted);
        var buttonWidth = CopyButtonWidth();
        layout.CopyButton = new Rect(width - buttonWidth - 8, 5, buttonWidth, 18);
        return layout;
    }

    private InlineModel BuildJsonModel(string json)
    {
        if (!JsonTree.TryBuildLines(json, out var lines)) return BuildModel([MdInline.TextRun(json)]);
        var segments = new List<ModelSegment>();
        var plain = new StringBuilder();
        var layout = new StringBuilder();
        var offset = 0;
        void Add(string text, string? cls)
        {
            if (text.Length == 0) return;
            var (style, token) = cls switch
            {
                "tokKeyword" => (MdInlineStyle.Normal, TokenKind.Keyword),
                "tokString" => (MdInlineStyle.Normal, TokenKind.String),
                "tokComment" => (MdInlineStyle.Normal, TokenKind.Comment),
                "tokNumber" => (MdInlineStyle.Normal, TokenKind.Number),
                "tokSymbol" => (MdInlineStyle.Normal, TokenKind.Symbol),
                _ => (MdInlineStyle.Normal, (TokenKind?)null),
            };
            var inline = MdInline.TextRun(text, style);
            segments.Add(new ModelSegment
            {
                LayoutStart = offset,
                LayoutLength = text.Length,
                Text = text,
                Source = inline,
                Token = token,
            });
            plain.Append(text);
            layout.Append(text);
            offset += text.Length;
        }
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0) Add("\n", null);
            foreach (var segment in lines[i]) Add(segment.Text, segment.Class);
        }
        return new InlineModel(segments, plain.ToString(), layout.ToString(), offset);
    }

    private SelectionEntry? EntryOf(MdBlock block) =>
        _entryByBlock.TryGetValue(block, out var entry) ? entry : null;

    private SelectionEntry? EntryOf(MdBlock block, int row, int column) =>
        _entryByCell.TryGetValue((block, row, column), out var entry) ? entry : null;

    // ─────────────────────────── 排版构造 ───────────────────────────

    private TextLayout BuildTextLayout(InlineModel model, double width, double size, Typeface typeface,
        double lineHeight, TextWrapping wrap, IBrush? fallback = null, bool noWrap = false,
        TextAlignment alignment = TextAlignment.Left) =>
        BuildTextLayout(model, width, size, typeface, lineHeight, wrap, fallback, noWrap, alignment, out _);

    private TextLayout BuildTextLayout(InlineModel model, double width, double size, Typeface typeface,
        double lineHeight, TextWrapping wrap, IBrush? fallback, bool noWrap, out ModelRunSource source) =>
        BuildTextLayout(model, width, size, typeface, lineHeight, wrap, fallback, noWrap, TextAlignment.Left, out source);

    private TextLayout BuildTextLayout(InlineModel model, double width, double size, Typeface typeface,
        double lineHeight, TextWrapping wrap, IBrush? fallback, bool noWrap, TextAlignment alignment,
        out ModelRunSource source)
    {
        var entries = new List<SourceEntry>(model.Segments.Count);
        var offset = 0;
        foreach (var segment in model.Segments)
        {
            var inline = segment.Source;
            if (segment.IsMath)
            {
                var box = MathParser.Parse(segment.Text, Math.Max(8, size), false);
                entries.Add(new SourceEntry(offset, null, null, new InlineMathRun(box, _style.Fg)));
                offset += 1;
                continue;
            }

            var props = RunProperties(inline, segment.Token, size, typeface, fallback);
            entries.Add(new SourceEntry(offset, segment.Text, props, null));
            offset += segment.Text.Length;
        }
        var paragraph = new GenericTextParagraphProperties(
            new GenericTextRunProperties(typeface, size, null, fallback ?? _style.Fg),
            alignment,
            wrap,
            lineHeight,
            0);
        source = new ModelRunSource(entries, offset);
        var maxWidth = noWrap ? double.PositiveInfinity : Math.Max(1, width);
        return new TextLayout(source, paragraph, null, maxWidth, double.PositiveInfinity, 0);
    }

    private readonly record struct RunPropsKey(TokenKind? Token, MdInlineStyle Style, bool FileRef, double Size,
        FontFamily Family, FontStyle FontStyleValue, FontWeight Weight, IBrush Fallback);

    private GenericTextRunProperties RunProperties(MdInline? inline, TokenKind? token, double size, Typeface typeface,
        IBrush? fallback)
    {
        var style = inline?.Style ?? MdInlineStyle.Normal;
        var baseBrush = fallback ?? _style.Fg;
        var key = new RunPropsKey(token, style, inline is { IsFileRef: true }, size,
            typeface.FontFamily, typeface.Style, typeface.Weight, baseBrush);
        if (_runPropsCache.TryGetValue(key, out var cached)) return cached;
        var brush = baseBrush;
        var weight = typeface.Weight;
        var fontStyle = typeface.Style;
        TextDecorationCollection? decorations = null;
        var familyTypeface = typeface;
        var runSize = size;
        if (token is { } kind)
        {
            brush = kind switch
            {
                TokenKind.Keyword => _style.TokKeyword,
                TokenKind.String => _style.TokString,
                TokenKind.Comment => _style.TokComment,
                TokenKind.Number => _style.TokNumber,
                TokenKind.Symbol => _style.TokSymbol,
                _ => brush,
            };
        }
        if (inline is { IsFileRef: true }) brush = _style.FileRefFg;
        switch (style)
        {
            case MdInlineStyle.Bold:
                weight = FontWeight.Bold;
                break;
            case MdInlineStyle.Italic:
                fontStyle = FontStyle.Italic;
                break;
            case MdInlineStyle.BoldItalic:
                weight = FontWeight.Bold;
                fontStyle = FontStyle.Italic;
                break;
            case MdInlineStyle.Strikethrough:
                decorations = TextDecorations.Strikethrough;
                break;
            case MdInlineStyle.Code:
                familyTypeface = new Typeface(_style.Mono, FontStyle.Normal, FontWeight.Normal);
                runSize = _style.InlineCode;
                // 参考端行内代码用 VS Code textPreformat 暖色（#cc9962），底为 12% 前景 chip。
                if (inline is not { IsFileRef: true }) brush = _style.InlineCodeFg;
                break;
            case MdInlineStyle.Link:
                // 参考端链接无下划线，靠链接色区分；悬停下划线在纯 TextLayout 里做不到。
                if (inline is not { IsFileRef: true }) brush = _style.Link;
                break;
            case MdInlineStyle.ImageAlt:
                if (inline is not { IsFileRef: true }) brush = _style.Muted;
                break;
        }
        var effective = new Typeface(familyTypeface.FontFamily,
            style is MdInlineStyle.Italic or MdInlineStyle.BoldItalic ? FontStyle.Italic : fontStyle,
            weight);
        var properties = new GenericTextRunProperties(effective, Math.Max(1, runSize), decorations, brush);
        _runPropsCache[key] = properties;
        return properties;
    }

    internal sealed class SourceEntry(int start, string? text, TextRunProperties? props, DrawableTextRun? run)
    {
        public int Start { get; } = start;
        public string? Text { get; } = text;
        public TextRunProperties? Props { get; } = props;
        public DrawableTextRun? Run { get; } = run;
    }

    internal sealed class ModelRunSource : ITextSource
    {
        private readonly List<SourceEntry> _entries;
        private readonly int[] _starts;
        private readonly int _length;
        private int _cursor;

        internal ModelRunSource(List<SourceEntry> entries, int length)
        {
            _entries = entries;
            _length = length;
            _starts = new int[entries.Count];
            for (var i = 0; i < entries.Count; i++) _starts[i] = entries[i].Start;
        }

        public int Length => _length;

        public int EntryCount => _entries.Count;

        public int Lookups { get; private set; }

        public int LastLookupComparisons { get; private set; }

        public int MaxLookupComparisons { get; private set; }

        public void ResetStatsForTest()
        {
            Lookups = 0;
            LastLookupComparisons = 0;
            MaxLookupComparisons = 0;
        }

        public TextRun? GetTextRun(int index)
        {
            Lookups++;
            if (index < 0 || index >= _length || _entries.Count == 0)
            {
                LastLookupComparisons = 0;
                return null;
            }
            var count = _entries.Count;
            var entryIndex = -1;
            if (_cursor >= 0 && _cursor < count &&
                index >= _starts[_cursor] &&
                (_cursor == count - 1 || index < _starts[_cursor + 1]))
            {
                entryIndex = _cursor;
                LastLookupComparisons = 0;
            }
            else
            {
                var lo = 0;
                var hi = count - 1;
                var comparisons = 0;
                while (lo <= hi)
                {
                    var mid = lo + ((hi - lo) >> 1);
                    comparisons++;
                    if (_starts[mid] <= index)
                    {
                        entryIndex = mid;
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid - 1;
                    }
                }
                LastLookupComparisons = comparisons;
                if (comparisons > MaxLookupComparisons) MaxLookupComparisons = comparisons;
                _cursor = entryIndex;
            }
            if (entryIndex < 0) return null;
            var entry = _entries[entryIndex];
            if (entry.Run is { } run) return index == entry.Start ? run : null;
            var local = index - entry.Start;
            return local < entry.Text!.Length
                ? new TextCharacters(entry.Text.AsMemory(local), entry.Props!)
                : null;
        }

        /// <summary>测试缝：旧的反向线性扫描实现，用于逐索引对账。</summary>
        public TextRun? LegacyGetTextRunForTest(int index)
        {
            if (index < 0 || index >= _length) return null;
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (index < entry.Start) continue;
                if (entry.Run is { } run) return index == entry.Start ? run : null;
                var local = index - entry.Start;
                return local < entry.Text!.Length
                    ? new TextCharacters(entry.Text.AsMemory(local), entry.Props!)
                    : null;
            }
            return null;
        }
    }

    private sealed class InlineMathRun(MBox box, IBrush brush) : DrawableTextRun
    {
        private readonly Pen _pen = new(brush, 1);
        private readonly IBrush _brush = brush;
        private readonly GenericTextRunProperties _properties = new(
            new Typeface(MathParser.MathFont), 12, null, brush, null, BaselineAlignment.Baseline);

        public override Size Size => new(box.W + 2, box.H + 2);

        /// <summary>公式盒的基线（像素）：文字行的基线减去它即公式盒顶点的绘制位置。</summary>
        public override double Baseline => box.B + 1;

        public override TextRunProperties? Properties => _properties;

        public override ReadOnlyMemory<char> Text => "\uFFFC".AsMemory();

        public override void Draw(DrawingContext context, Point origin)
        {
            box.Draw(context, _brush, _pen, origin.X + 1, origin.Y + box.B + 1);
        }
    }

    private InlineMathRun MathRun(string latex, double size) =>
        new(MathParser.Parse(latex, Math.Max(8, size), false), _style.Fg);

    private Typeface NormalTypeface() => new(_style.Ui, FontStyle.Normal, FontWeight.Normal);

    private Typeface MonoTypeface() => new(_style.Mono, FontStyle.Normal, FontWeight.Normal);

    // ─────────────────────────── 绘制 ───────────────────────────

    /// <summary>记下这一帧实际产生绘制命令的块区间（内容坐标），供视口变化时判断是否需要补画。</summary>
    private void RecordDrawnRange(int start, int end)
    {
        if (start < 0 || end < start || start >= _tops.Count || end >= _tops.Count || end >= _blockHeights.Count)
        {
            _drawnTop = 0;
            _drawnBottom = -1;
            return;
        }
        _drawnTop = _tops[start];
        _drawnBottom = _tops[end] + _blockHeights[end];
    }

    public override void Render(DrawingContext context)
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            RenderCore(context);
        }
        finally
        {
            UiAllocStats.NoteRender(GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
    }

    private void RenderCore(DrawingContext context)
    {
        base.Render(context);
        _frameStamp++;
        _visibleButtons.Clear();
        _codeLinesDrawnThisFrame = 0;
        _codeLinesTotalThisFrame = 0;
        var width = _lastWidth > 0 ? _lastWidth : Bounds.Width;
        if (width <= 0 || _parser.Blocks.Count == 0) return;
        _rendering = true;
        try
        {
            using (context.PushTextOptions(TextOptions.GetTextOptions(this)))
            {
                var (start, end) = VisibleBlockRange();
                RecordDrawnRange(start, end);
                for (var i = start; i <= end && i < _parser.Blocks.Count; i++)
                {
                    var block = _parser.Blocks[i];
                    // 高度缓存命中时排版可能已被回收：这里补建，否则刚进视口的块会被静默跳过。
                    var layout = GetLayout(block, width);
                    var y = _tops.Count > i ? _tops[i] : 0;
                    DrawBlock(context, layout, y, width);
                }
                if (IsFocused && (HasSelection || _activeButton >= 0))
                {
                    context.DrawRectangle(null, _style.FocusPen,
                        new Rect(0.5, 0.5, Math.Max(0, width - 1), Math.Max(0, _contentHeight - 1)), 4, 4);
                }
                // Render 会补建刚进视口的排版；滚动期间 Measure 不一定再跑，这里始终按可见范围回收。
                TrimLayouts();
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    private void DrawBlock(DrawingContext context, BlockLayout layout, double y, double width)
    {
        switch (layout.Kind)
        {
            case BlockKind.Paragraph:
                DrawTextBlock(context, layout, y, null);
                break;
            case BlockKind.Heading:
                DrawTextBlock(context, layout, y, null);
                if (layout.Block is MdHeading { Level: 2 })
                {
                    var lineY = y + layout.Items[0].Layout.Height + 2;
                    context.DrawLine(_style.Line70Pen, new Point(0, lineY), new Point(width, lineY));
                }
                break;
            case BlockKind.List:
                DrawList(context, layout, y);
                break;
            case BlockKind.Quote:
                DrawQuote(context, layout, y);
                break;
            case BlockKind.Code:
                DrawCode(context, layout, y, width);
                break;
            case BlockKind.Table:
                DrawTable(context, layout, y, width);
                break;
            case BlockKind.Image:
                DrawImage(context, layout, y, width);
                break;
            case BlockKind.Rule:
                context.FillRectangle(_style.Line, new Rect(0, y, width, 1));
                break;
            case BlockKind.Math:
                DrawMath(context, layout, y, width);
                break;
            case BlockKind.Mermaid:
                DrawMermaid(context, layout, y);
                break;
            case BlockKind.Json:
                DrawJson(context, layout, y, width);
                break;
        }
    }

    private void DrawTextBlock(DrawingContext context, BlockLayout layout, double y, IBrush? background)
    {
        var item = layout.Items[0];
        var origin = new Point(item.X, y + item.Y);
        DrawCodeChips(context, item, origin);
        DrawSelection(context, layout, item, y);
        item.Layout.Draw(context, origin);
        DrawHoverUnderline(context, item, origin);
        _ = background;
    }

    /// <summary>悬停链接下划线：参考端只在 hover 时加下划线，正文 Info 保持无下划线。</summary>
    private void DrawHoverUnderline(DrawingContext context, TextItem item, Point origin)
    {
        if (_hoverLink is not { } link || item.Entry?.Model is not { } model) return;
        var pen = new Pen(_style.Link, 1);
        foreach (var segment in model.Segments)
        {
            if (!ReferenceEquals(segment.Source, link) || segment.LayoutLength <= 0) continue;
            foreach (var rect in item.Layout.HitTestTextRange(segment.LayoutStart, segment.LayoutLength))
            {
                var y = origin.Y + rect.Bottom - 1;
                context.DrawLine(pen, new Point(origin.X + rect.X, y), new Point(origin.X + rect.Right, y));
            }
        }
    }

    private void DrawList(DrawingContext context, BlockLayout layout, double y)
    {
        if (layout.MarkerLayout is { } marker)
        {
            var brush = layout.MarkerBrush ?? _style.Muted;
            using (context.PushOpacity(0.9))
            {
                marker.Draw(context, new Point(layout.MarkerX, y));
            }
            _ = brush;
        }
        var item = layout.Items[0];
        var origin = new Point(item.X, y + item.Y);
        DrawCodeChips(context, item, origin);
        DrawSelection(context, layout, item, y);
        item.Layout.Draw(context, origin);
        DrawHoverUnderline(context, item, origin);
    }

    private void DrawQuote(DrawingContext context, BlockLayout layout, double y)
    {
        var bodyHeight = Math.Max(1, layout.Height - 4);
        context.FillRectangle(_style.Accent, new Rect(0, y, 3, layout.Height));
        var origin = new Point(layout.BodyX, y + layout.BodyY);
        DrawCodeChips(context, layout.Items[0], origin);
        DrawSelection(context, layout, layout.Items[0], y);
        layout.Body!.Draw(context, origin);
        DrawHoverUnderline(context, layout.Items[0], origin);
        _ = bodyHeight;
    }

    private void DrawSelection(DrawingContext context, BlockLayout layout, TextItem item, double blockY)
    {
        if (!HasSelection) return;
        if (!SelectionRangeFor(item, out var start, out var length) || length <= 0) return;
        var origin = new Point(item.X - layout.HOffset, blockY + item.Y);
        foreach (var rect in item.Layout.HitTestTextRange(start, length))
        {
            context.FillRectangle(_style.Selection, rect.Translate(origin));
        }
    }

    private bool SelectionRangeFor(TextItem item, out int start, out int length)
    {
        start = 0;
        length = 0;
        if (item.Entry is not { } entry) return false;
        if (!_entryIndex.TryGetValue(entry, out var index)) return false;
        var (first, firstChar, last, lastChar) = SelectionRange();
        if (index < first || index > last) return false;
        var from = index == first ? firstChar : 0;
        var to = index == last ? lastChar : entry.Length;
        if (to <= from) return false;
        start = from;
        length = to - from;
        return true;
    }

    private void DrawCode(DrawingContext context, BlockLayout layout, double y, double width)
    {
        var outer = new Rect(0, y, width, layout.Height);
        context.DrawRectangle(_style.ToolBg, _style.ToolPen, outer, _style.Radius, _style.Radius);
        using (context.PushClip(new RoundedRect(outer, _style.Radius)))
        {
            var header = new Rect(1, y + 1, width - 2, 28);
            context.FillRectangle(_style.Fg08, header);
            context.DrawLine(_style.Line70Pen, new Point(1, header.Bottom), new Point(width - 1, header.Bottom));
            if (layout.HintText is { } hint)
                context.DrawText(hint, new Point(10, y + 8));
            DrawCopyButton(context, layout, y, _hoverLayout == layout);
            if (layout.Body is { } body)
            {
                var bodyTop = y + layout.BodyY;
                using (context.PushClip(new Rect(1, bodyTop, width - 2, layout.BodyHeight)))
                {
                    if (HasSelection) DrawSelection(context, layout, layout.Items[0], y);
                    DrawCodeBody(context, body, layout.BodyX - layout.HOffset, bodyTop, width, layout.BodyHeight);
                }
                DrawHorizontalBar(context, layout, y, width, layout.BodyY + layout.BodyHeight + 4);
            }
        }
    }

    /// <summary>按可见视口裁剪代码正文行：只画与 clip 相交的行（上下各留 1 行余量）。</summary>
    private void DrawCodeBody(DrawingContext context, TextLayout body, double originX, double bodyTop,
        double width, double bodyHeight)
    {
        var lines = body.TextLines;
        _codeLinesTotalThisFrame += lines.Count;
        var visibleClip = VisibleClip();
        if (visibleClip is not { } clip)
        {
            body.Draw(context, new Point(originX, bodyTop));
            _codeLinesDrawnThisFrame += lines.Count;
            return;
        }
        var bodyClip = new Rect(1, bodyTop, width - 2, bodyHeight);
        var visible = clip.Intersect(bodyClip);
        if (visible.Width <= 0 || visible.Height <= 0) return;
        var top = visible.Top - bodyTop;
        var bottom = visible.Bottom - bodyTop;
        var margin = lines.Count > 0 ? Math.Max(1, lines[0].Height) : 1;
        var lineTop = 0d;
        var drawn = 0;
        foreach (var line in lines)
        {
            var lineBottom = lineTop + line.Height;
            if (lineBottom >= top - margin && lineTop <= bottom + margin)
            {
                line.Draw(context, new Point(originX, bodyTop + lineTop));
                drawn++;
            }
            lineTop = lineBottom;
        }
        _codeLinesDrawnThisFrame += drawn;
    }

    private void DrawCopyButton(DrawingContext context, BlockLayout layout, double y, bool hover)
    {
        if (layout.CopyButton.Width <= 0) return;
        var rect = layout.CopyButton.Translate(new Vector(0, y));
        _visibleButtons.Add((layout, rect));
        var background = hover ? _style.Fg12 : _style.Fg08;
        context.DrawRectangle(background, _style.Line70Pen, rect, 6, 6);
        var text = CopyButtonFormatted(layout);
        context.DrawText(text, new Point(rect.Center.X - text.Width / 2, rect.Center.Y - text.Height / 2));
    }

    private string CopyLabel(BlockLayout layout) => layout.Feedback ?? layout.CopyLabel;

    private FormattedText CopyButtonFormatted(BlockLayout layout)
    {
        var label = CopyLabel(layout);
        if (layout.CachedCopyText is not null &&
            string.Equals(layout.CachedCopyLabel, label, StringComparison.Ordinal))
        {
            return layout.CachedCopyText;
        }
        var text = MakeFormatted(label, 11, FontWeight.Normal, _style.Muted);
        layout.CachedCopyLabel = label;
        layout.CachedCopyText = text;
        return text;
    }

    private void DrawHorizontalBar(DrawingContext context, BlockLayout layout, double y, double width, double barY)
    {
        if (layout.HMax <= 0) return;
        var track = new Rect(1, barY, width - 2, 3);
        context.FillRectangle(_style.Fg08, track);
        var visible = (width - 2) * (width - 2) / Math.Max(1, layout.HMax + width - 2);
        var thumbWidth = Math.Max(24, visible);
        var maxX = Math.Max(1, width - 2 - thumbWidth);
        var x = 1 + maxX * (layout.HMax <= 0 ? 0 : layout.HOffset / layout.HMax);
        context.FillRectangle(_style.Muted45, new Rect(x, barY, thumbWidth, 3));
    }

    private void DrawTable(DrawingContext context, BlockLayout layout, double y, double width)
    {
        var outer = new Rect(0, y, width, layout.Height);
        context.DrawRectangle(null, _style.Line70Pen, outer, _style.Radius, _style.Radius);
        using (context.PushClip(new RoundedRect(outer, _style.Radius)))
        {
            var headerHeight = layout.RowTops.Length > 0
                ? (layout.RowTops.Length > 1 ? layout.RowTops[1] : layout.Height - 2)
                : 0;
            if (headerHeight > 0)
                context.FillRectangle(_style.Fg12, new Rect(1, y + 1, outer.Width - 2, headerHeight - 1));
            var offset = layout.HOffset;
            for (var r = 0; r < layout.RowTops.Length; r++)
            {
                var rowTop = y + 1 + layout.RowTops[r];
                var rowBottom = r + 1 < layout.RowTops.Length
                    ? y + 1 + layout.RowTops[r + 1]
                    : y + layout.Height - 1;
                for (var c = 0; c < layout.ColumnWidths.Length; c++)
                {
                    var left = 1 + c * layout.ColumnWidths[c] - offset;
                    var right = left + layout.ColumnWidths[c];
                    if (right < 1 || left > width) continue;
                    context.DrawLine(_style.Line70Pen, new Point(right, rowTop), new Point(right, rowBottom));
                    context.DrawLine(_style.Line70Pen, new Point(left, rowBottom), new Point(right, rowBottom));
                }
            }
            foreach (var cell in layout.Cells)
            {
                var origin = new Point(cell.X - offset, y + 1 + cell.Y);
                DrawCodeChips(context, cell, origin);
                DrawSelection(context, layout, cell, y);
                cell.Layout.Draw(context, origin);
                DrawHoverUnderline(context, cell, origin);
            }
        }
        DrawHorizontalBar(context, layout, y, width, y + layout.Height - 7);
    }

    private void DrawImage(DrawingContext context, BlockLayout layout, double y, double width)
    {
        if (layout.Image is { Bitmap: { } } state && layout.ImageRect is { } rect)
        {
            context.DrawImage(state.Bitmap, new Rect(rect.X, y + rect.Y, rect.Width, rect.Height));
            return;
        }
        _ = width;
        _ = y;
    }

    private void DrawMath(DrawingContext context, BlockLayout layout, double y, double width)
    {
        var box = layout.MathBox!;
        var outer = new Rect(0, y, Math.Min(width, box.W + 30), layout.Height);
        context.DrawRectangle(_style.ToolBg, _style.ToolPen, outer, _style.Radius, _style.Radius);
        using (context.PushClip(new RoundedRect(outer, _style.Radius)))
        {
            using (context.PushTransform(Matrix.CreateTranslation(layout.MathX - layout.HOffset, y + layout.MathY)))
            {
                box.Draw(context, _style.Fg, _style.FgPen, 1, box.B + 1);
            }
        }
        DrawHorizontalBar(context, layout, y, width, y + layout.Height - 7);
    }

    private void DrawMermaid(DrawingContext context, BlockLayout layout, double y)
    {
        var diagram = layout.Diagram!;
        var outer = new Rect(0, y, Math.Max(1, layout.CardWidth), layout.Height);
        context.DrawRectangle(_style.ToolBg, _style.ToolPen, outer, _style.Radius, _style.Radius);
        using (context.PushClip(new RoundedRect(outer, _style.Radius)))
        {
            using (context.PushTransform(Matrix.CreateScale(layout.DiagramScale, layout.DiagramScale) *
                                         Matrix.CreateTranslation(layout.DiagramX, y + layout.DiagramY)))
            {
                diagram.Draw(context, _style.Fg, _style.Line, _style.Fg05, _style.Muted);
            }
        }
    }

    private void DrawJson(DrawingContext context, BlockLayout layout, double y, double width)
    {
        var outer = new Rect(0, y, width, layout.Height);
        context.DrawRectangle(null, _style.Line70Pen, outer, _style.Radius, _style.Radius);
        using (context.PushClip(new RoundedRect(outer, _style.Radius)))
        {
            context.FillRectangle(_style.Fg08, new Rect(1, y + 1, width - 2, 25));
            context.DrawLine(_style.Line70Pen, new Point(1, y + 26), new Point(width - 1, y + 26));
            layout.JsonHeaderTitle?.Draw(context, new Point(10, y + 5));
            layout.JsonHeaderMeta?.Draw(context, new Point(46, y + 5));
            DrawCopyButton(context, layout, y, _hoverLayout == layout);
            var bodyTop = y + 26;
            using (context.PushClip(new Rect(1, bodyTop, width - 2, layout.BodyHeight)))
            {
                layout.Body!.Draw(context, new Point(layout.BodyX, bodyTop + 8 - layout.VOffset));
            }
            if (layout.VMax > 0)
            {
                var track = new Rect(width - 7, bodyTop + 4, 3, layout.BodyHeight - 8);
                context.FillRectangle(_style.Fg08, track);
                var visible = Math.Max(16, track.Height * track.Height / (layout.Body!.Height + 16));
                var maxY = Math.Max(0, track.Height - visible);
                var thumbY = track.Y + maxY * (layout.VMax <= 0 ? 0 : layout.VOffset / layout.VMax);
                context.FillRectangle(_style.Muted45, new Rect(track.X, thumbY, 3, visible), 1.5f);
            }
            layout.JsonTail?.Draw(context, new Point(10, y + 26 + layout.BodyHeight + 3));
        }
    }

    // ─────────────────────────── 交互 ───────────────────────────

    private static readonly Cursor? HandCursor = CreateHandCursor();

    private static Cursor? CreateHandCursor()
    {
        try
        {
            return new Cursor(StandardCursorType.Hand);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[markdown] 创建手型光标失败，回退默认光标：{ex.Message}");
            try
            {
                return Cursor.Default;
            }
            catch (Exception fallbackEx)
            {
                Trace.WriteLine($"[markdown] 创建默认光标失败：{fallbackEx.Message}");
                return null;
            }
        }
    }

    private BlockLayout? _hoverLayout;
    private MdInline? _hoverLink;
    private int _activeButton = -1;
    private BlockLayout? _barLayout;
    private bool _barVertical;
    private IPointer? _barPointer;
    private bool _handActive;

    // 块内滚轮插值（JSON 纵向 / 代码横向）：目标偏移与动画时钟，指针按下或离树即停。
    private readonly DispatcherTimer _blockWheelTimer;

    private readonly Stopwatch _blockWheelClock = new();

    private BlockLayout? _blockWheelLayout;

    private bool _blockWheelVertical;

    private double _blockWheelTarget;

    private long _blockWheelLastTicks;

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        StopBlockWheel();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var local = e.GetPosition(this);
        // 自绘滚动条先于按钮 / 选区接管按下：抓条拖动不能同时起选区。
        if (BeginBarDrag(local, e)) return;
        if (TryHitButton(local, out var button))
        {
            _activeButton = IndexOfButton(button);
            Focus();
            _ = CopyBlockAsync(button);
            e.Handled = true;
            return;
        }
        if (TryHitImage(local, out var image))
        {
            var state = image.Image!;
            if (state.Bitmap is { } bitmap)
            {
                ImageLightbox.Show(TopLevel.GetTopLevel(this), bitmap, state.Path);
                e.Handled = true;
            }
            return;
        }
        if (TranscriptSelection.PointerSelecting) return;
        if (TryHitInlineTarget(local, out var target))
        {
            InvokeTarget(target);
            e.Handled = true;
            return;
        }
        // 会话流外（文件查看器 / 压缩摘要）没有协调器：控件自己接管拖选。
        if (!TranscriptSelection.IsHostedBy(this)) BeginSelfSelection(local, e);
    }

    /// <summary>按下点是否落在自绘滚动条上：会话流协调器据此让出选区。</summary>
    internal bool IsBarHit(Point hostPoint) => TryBarRect(ToLocal(hostPoint), out _, out _);

    /// <summary>命中自绘滚动条（代码围栏 / 宽表 / 宽公式的横向条，JSON 卡的纵向条）。</summary>
    private bool TryBarRect(Point local, out BlockLayout? layout, out bool vertical)
    {
        var index = BlockIndexAt(local.Y);
        if (index >= 0)
        {
            var first = Math.Max(0, index - 1);
            var last = Math.Min(_parser.Blocks.Count - 1, index + 1);
            for (var i = first; i <= last; i++)
            {
                var candidate = LayoutFor(_parser.Blocks[i]);
                if (candidate is null) continue;
                if (!TryBarRect(candidate, _tops[i], local, out vertical)) continue;
                layout = candidate;
                return true;
            }
        }
        foreach (var candidate in _layouts.Values)
        {
            if (!TryBarRect(candidate, TopOf(candidate.Block), local, out vertical)) continue;
            layout = candidate;
            return true;
        }
        layout = null;
        vertical = false;
        return false;
    }

    private static bool TryBarRect(BlockLayout candidate, double top, Point local, out bool vertical)
    {
        if (candidate.Block is MdJsonBlock && candidate.VMax > 0 && candidate.BodyHeight > 1)
        {
            var track = new Rect(candidate.Width - 7, top + 30, 3, candidate.BodyHeight - 8);
            if (InflateBar(track).Contains(local))
            {
                vertical = true;
                return true;
            }
        }
        if (candidate.HMax > 0)
        {
            var barY = candidate.Kind == BlockKind.Code
                ? top + candidate.BodyY + candidate.BodyHeight + 4
                : top + candidate.Height - 7;
            var track = new Rect(1, barY, Math.Max(1, candidate.Width - 2), 3);
            if (InflateBar(track).Contains(local))
            {
                vertical = false;
                return true;
            }
        }
        vertical = false;
        return false;
    }

    /// <summary>3px 的细条要放大命中区：按下落在条附近的 6×8 区域都算抓条。</summary>
    private static Rect InflateBar(Rect rect) => new(rect.X - 3, rect.Y - 4, rect.Width + 6, rect.Height + 8);

    private bool BeginBarDrag(Point local, PointerPressedEventArgs e)
    {
        if (!TryBarRect(local, out var layout, out var vertical) || layout is null) return false;
        _barLayout = layout;
        _barVertical = vertical;
        _barPointer = e.Pointer;
        e.Pointer.Capture(this);
        DragBar(local);
        e.Handled = true;
        return true;
    }

    /// <summary>thumb 中心跟随指针：按条内相对位置换算偏移，点击条即跳转。</summary>
    private void DragBar(Point local)
    {
        if (_barLayout is not { } layout) return;
        if (_barVertical)
        {
            var trackY = TopOf(layout.Block) + 30;
            var trackH = layout.BodyHeight - 8;
            if (trackH <= 0 || layout.Body is null) return;
            var visible = Math.Max(16, trackH * trackH / (layout.Body.Height + 16));
            var maxY = Math.Max(0, trackH - visible);
            var t = Math.Clamp((local.Y - (trackY + visible / 2)) / Math.Max(1, maxY), 0, 1);
            layout.VOffset = t * layout.VMax;
        }
        else
        {
            var trackW = Math.Max(1, layout.Width - 2);
            var visible = trackW * trackW / Math.Max(1, layout.HMax + trackW);
            var thumb = Math.Max(24, visible);
            var maxX = Math.Max(1, trackW - thumb);
            var t = Math.Clamp((local.X - (1 + thumb / 2)) / maxX, 0, 1);
            layout.HOffset = t * layout.HMax;
        }
        InvalidateVisual();
    }

    private void EndBarDrag()
    {
        _barLayout = null;
        _barVertical = false;
        if (ReferenceEquals(_barPointer?.Captured, this)) _barPointer?.Capture(null);
        _barPointer = null;
    }

    private bool _selfDragging;
    private IPointer? _selfPointer;

    private void BeginSelfSelection(Point local, PointerPressedEventArgs e)
    {
        if (ContextMenu is null)
        {
            ContextMenu = new ContextMenu();
            var copy = new MenuItem { Header = "Copy" };
            copy.Click += (_, _) => _ = CopySelectionToClipboardAsync();
            var selectAll = new MenuItem { Header = "Select all" };
            selectAll.Click += (_, _) => SelectAll();
            ContextMenu.Items.Add(copy);
            ContextMenu.Items.Add(selectAll);
        }
        if (!TryHitEntry(local, out var entry, out var character)) return;
        if (e.ClickCount >= 3)
        {
            SetSelfSelection(entry, 0, entry, GetBlockLength(entry));
        }
        else if (e.ClickCount == 2)
        {
            SelectWordAt(entry, character);
        }
        else
        {
            SetSelfSelection(entry, character, entry, character);
        }
        _selfDragging = true;
        _selfPointer = e.Pointer;
        e.Pointer.Capture(this);
        Focus();
        InvalidateVisual();
        e.Handled = true;
    }

    private void SelectWordAt(int entryIndex, int character)
    {
        var text = GetBlockText(entryIndex);
        if (text.Length == 0) return;
        var index = Math.Clamp(character, 0, text.Length - 1);
        var start = index;
        while (start > 0 && MarkdownTextHelpers.IsWordChar(text[start - 1])) start--;
        var end = index;
        while (end < text.Length && MarkdownTextHelpers.IsWordChar(text[end])) end++;
        if (start == end && end < text.Length) end++;
        SetSelfSelection(entryIndex, start, entryIndex, end);
    }


    private async Task CopySelectionToClipboardAsync()
    {
        var text = GetSelectedText();
        if (text.Length == 0) return;
        // 与菜单复制同一条重试链路：剪贴板被占用时不静默失败。
        await UiDefaults.CopyPaste.TrySetTextAsync(text);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        var local = e.GetPosition(this);
        if (_barLayout is not null)
        {
            DragBar(local);
            e.Handled = true;
            return;
        }
        if (_selfDragging)
        {
            if (TryHitEntry(local, out var entry, out var character))
            {
                _selFocusBlock = entry;
                _selFocusChar = Math.Clamp(character, 0, _entries[entry].Length);
                _selFocusIdentity = IdentityFor(_entries[_selFocusBlock], _selFocusChar);
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }
        UpdateHover(local);
    }

    private void UpdateHover(Point local)
    {
        var previous = _hoverLayout;
        var previousLink = _hoverLink;
        _hoverLayout = null;
        _hoverLink = null;
        if (_visibleButtons.Count > 0)
        {
            foreach (var (layout, rect) in _visibleButtons)
            {
                if (!rect.Contains(local)) continue;
                _hoverLayout = layout;
                break;
            }
        }
        else
        {
            foreach (var layout in _layouts.Values)
            {
                if (layout.CopyButton.Width > 0 && layout.CopyButton.Translate(new Vector(0, TopOf(layout.Block))).Contains(local))
                {
                    _hoverLayout = layout;
                    break;
                }
            }
        }
        var hasTarget = TryHitInlineTarget(local, out var hoverTarget);
        if (hasTarget) _hoverLink = hoverTarget;
        var hand = _hoverLayout is not null || hasTarget || TryHitImage(local, out _);
        if (hand != _handActive)
        {
            _handActive = hand;
            Cursor = hand ? HandCursor : null;
            CursorWritesForTest++;
        }
        // 离开复制按钮就复位「已复制 / 复制失败」，避免按钮长期停在反馈文案上。
        if (previous is { Feedback: not null } && !ReferenceEquals(previous, _hoverLayout))
            previous.Feedback = null;
        if (!ReferenceEquals(previous, _hoverLayout) || !ReferenceEquals(previousLink, _hoverLink))
            InvalidateVisual();
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_barLayout is not null)
        {
            EndBarDrag();
            e.Handled = true;
            return;
        }
        if (!_selfDragging) return;
        _selfDragging = false;
        if (ReferenceEquals(_selfPointer?.Captured, this)) _selfPointer?.Capture(null);
        _selfPointer = null;
        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var local = e.GetPosition(this);
        foreach (var (layout, top) in WheelCandidates(local))
        {
            if (TryWheelLayout(layout, top, local, e)) return;
        }
    }

    /// <summary>该点下方是否有会自己消费滚轮的内容块（JSON 纵向 / 代码块横向）。</summary>
    public bool ConsumesWheelAt(Point local)
    {
        foreach (var (layout, top) in WheelCandidates(local))
        {
            if (!new Rect(0, top, layout.Width, layout.Height).Contains(local)) continue;
            if (layout.Kind == BlockKind.Json && layout.VMax > 0) return true;
            if (layout.HMax > 0) return true;
        }
        return false;
    }

    /// <summary>滚轮候选块：命中行优先取上下一块（块间空隙仍归最近块），否则扫全部布局。</summary>
    private IEnumerable<(BlockLayout Layout, double Top)> WheelCandidates(Point local)
    {
        var index = BlockIndexAt(local.Y);
        if (index >= 0)
        {
            var first = Math.Max(0, index - 1);
            var last = Math.Min(_parser.Blocks.Count - 1, index + 1);
            for (var i = first; i <= last; i++)
            {
                var layout = LayoutFor(_parser.Blocks[i]);
                if (layout is not null) yield return (layout, _tops[i]);
            }
            yield break;
        }
        foreach (var layout in _layouts.Values)
            yield return (layout, TopOf(layout.Block));
    }

    private bool TryWheelLayout(BlockLayout layout, double top, Point local, PointerWheelEventArgs e)
    {
        var rect = new Rect(0, top, layout.Width, layout.Height);
        if (!rect.Contains(local)) return false;
        if (layout.Kind == BlockKind.Json && layout.VMax > 0)
        {
            ApplyBlockWheel(layout, vertical: true, e);
            e.Handled = true;
            return true;
        }
        if (layout.HMax > 0)
        {
            ApplyBlockWheel(layout, vertical: false, e);
            e.Handled = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 块内滚动：分格滚轮且动效开启时按会话流同口径插值（48 px/格、55 ms 时间常数）；
    /// 精度滚动 / 修饰键 / 关动效直接落位。
    /// </summary>
    private void ApplyBlockWheel(BlockLayout layout, bool vertical, PointerWheelEventArgs e)
    {
        var max = vertical ? layout.VMax : layout.HMax;
        var current = vertical ? layout.VOffset : layout.HOffset;
        var smooth = MotionPolicy.Enabled
                     && e.KeyModifiers == KeyModifiers.None
                     && TranscriptAutoScroll.IsNotchWheel(e.Delta.Y);
        if (!smooth)
        {
            StopBlockWheel();
            SetBlockWheel(layout, vertical,
                Math.Clamp(current - e.Delta.Y * TranscriptAutoScroll.WheelStepPx, 0, max));
            InvalidateVisual();
            return;
        }
        var from = _blockWheelLayout == layout && _blockWheelVertical == vertical && _blockWheelTimer.IsEnabled
            ? _blockWheelTarget
            : current;
        _blockWheelLayout = layout;
        _blockWheelVertical = vertical;
        _blockWheelTarget = TranscriptAutoScroll.WheelTargetFor(from, e.Delta.Y, max);
        if (_blockWheelTimer.IsEnabled) return;
        _blockWheelLastTicks = 0;
        _blockWheelClock.Restart();
        _blockWheelTimer.Start();
    }

    private static void SetBlockWheel(BlockLayout layout, bool vertical, double value)
    {
        if (vertical) layout.VOffset = value;
        else layout.HOffset = value;
    }

    private void BlockWheelTick()
    {
        if (_blockWheelLayout is not { } layout)
        {
            _blockWheelTimer.Stop();
            return;
        }
        var ticks = _blockWheelClock.Elapsed.Ticks;
        var rawDt = _blockWheelLastTicks == 0
            ? TranscriptAutoScroll.WheelFrameMs
            : (ticks - _blockWheelLastTicks) * 1000.0 / Stopwatch.Frequency;
        _blockWheelLastTicks = ticks;
        var dt = rawDt > 0
            ? Math.Min(TranscriptAutoScroll.MaxDtMs, rawDt)
            : TranscriptAutoScroll.WheelFrameMs;
        var current = _blockWheelVertical ? layout.VOffset : layout.HOffset;
        var k = 1 - Math.Exp(-dt / TranscriptAutoScroll.WheelTauMs);
        var next = current + (_blockWheelTarget - current) * k;
        if (Math.Abs(_blockWheelTarget - next) < 0.5) next = _blockWheelTarget;
        SetBlockWheel(layout, _blockWheelVertical, next);
        InvalidateVisual();
        if (next == _blockWheelTarget) _blockWheelTimer.Stop();
    }

    private void StopBlockWheel() => _blockWheelTimer.Stop();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
            !e.KeyModifiers.HasFlag(KeyModifiers.Shift) &&
            !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (e.Key == Key.A)
            {
                SelectAll();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.C)
            {
                _ = CopySelectionToClipboardAsync();
                e.Handled = true;
                return;
            }
        }
        if (_activeButton >= 0)
        {
            if (e.Key == Key.Tab)
            {
                var buttons = ButtonLayouts();
                if (buttons.Count > 0)
                {
                    var current = Math.Clamp(_activeButton, 0, buttons.Count - 1);
                    _activeButton = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                        ? (current - 1 + buttons.Count) % buttons.Count
                        : (current + 1) % buttons.Count;
                    e.Handled = true;
                    return;
                }
            }
            if (e.Key is Key.Enter or Key.Space)
            {
                var buttons = ButtonLayouts();
                if (_activeButton >= 0 && _activeButton < buttons.Count) _ = CopyBlockAsync(buttons[_activeButton]);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                _activeButton = -1;
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _activeButton = -1;
        InvalidateVisual();
    }

    private bool TryHitButton(Point local, out BlockLayout layout)
    {
        var index = BlockIndexAt(local.Y);
        if (index >= 0)
        {
            var first = Math.Max(0, index - 1);
            var last = Math.Min(_parser.Blocks.Count - 1, index + 1);
            for (var i = first; i <= last; i++)
            {
                var candidate = LayoutFor(_parser.Blocks[i]);
                if (candidate is null || candidate.CopyButton.Width <= 0) continue;
                if (!candidate.CopyButton.Translate(new Vector(0, _tops[i])).Contains(local)) continue;
                layout = candidate;
                return true;
            }
            layout = null!;
            return false;
        }
        foreach (var candidate in _layouts.Values)
        {
            if (candidate.CopyButton.Width <= 0) continue;
            var rect = candidate.CopyButton.Translate(new Vector(0, TopOf(candidate.Block)));
            if (!rect.Contains(local)) continue;
            layout = candidate;
            return true;
        }
        layout = null!;
        return false;
    }

    private int IndexOfButton(BlockLayout layout) => ButtonLayouts().IndexOf(layout);

    /// <summary>按块（文档）序返回复制按钮布局；返回共享缓冲区，调用方须在下次调用前用完，不可持有或重入。</summary>
    private List<BlockLayout> ButtonLayouts()
    {
        _buttonBuffer.Clear();
        var blocks = _parser.Blocks;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            // 复制按钮只出现在代码围栏与 JSON 卡上；按需补建布局，缓存被裁后仍能返回完整按钮序。
            if (block is not (MdCodeFence or MdJsonBlock)) continue;
            var layout = LayoutFor(block);
            if (layout is not null && layout.CopyButton.Width > 0) _buttonBuffer.Add(layout);
        }
        return _buttonBuffer;
    }

    private bool TryHitImage(Point local, out BlockLayout layout)
    {
        var index = BlockIndexAt(local.Y);
        if (index >= 0)
        {
            var first = Math.Max(0, index - 1);
            var last = Math.Min(_parser.Blocks.Count - 1, index + 1);
            for (var i = first; i <= last; i++)
            {
                var candidate = LayoutFor(_parser.Blocks[i]);
                if (candidate?.ImageRect is not { } rect) continue;
                if (!rect.Translate(new Vector(0, _tops[i])).Contains(local)) continue;
                layout = candidate;
                return true;
            }
            layout = null!;
            return false;
        }
        foreach (var candidate in _layouts.Values)
        {
            if (candidate.ImageRect is not { } rect) continue;
            var translated = rect.Translate(new Vector(0, TopOf(candidate.Block)));
            if (!translated.Contains(local)) continue;
            layout = candidate;
            return true;
        }
        layout = null!;
        return false;
    }

    private bool TryHitInlineTarget(Point local, out MdInline target)
    {
        var index = BlockIndexAt(local.Y);
        if (index >= 0)
        {
            var first = Math.Max(0, index - 1);
            var last = Math.Min(_parser.Blocks.Count - 1, index + 1);
            for (var i = first; i <= last; i++)
            {
                var layout = LayoutFor(_parser.Blocks[i]);
                if (layout is null) continue;
                if (TryHitInlineTarget(layout, _tops[i], local, out target)) return true;
            }
            target = null!;
            return false;
        }
        foreach (var layout in _layouts.Values)
        {
            if (TryHitInlineTarget(layout, TopOf(layout.Block), local, out target)) return true;
        }
        target = null!;
        return false;
    }

    private static bool TryHitInlineTarget(BlockLayout layout, double top, Point local, out MdInline target)
    {
        foreach (var item in layout.Items)
        {
            var origin = new Point(item.X - layout.HOffset, top + item.Y);
            var rect = new Rect(origin.X, origin.Y, Math.Max(1, item.Layout.Width), Math.Max(1, item.Layout.Height));
            if (!rect.Contains(local)) continue;
            var hit = item.Layout.HitTestPoint(local - origin);
            if (!hit.IsInside) continue;
            foreach (var segment in item.Entry?.Model?.Segments ?? Enumerable.Empty<ModelSegment>())
            {
                if (hit.TextPosition < segment.LayoutStart ||
                    hit.TextPosition >= segment.LayoutStart + segment.LayoutLength) continue;
                if (segment.Source is not { } inline) break;
                if (inline.Target is { Length: > 0 } || inline.IsFileRef)
                {
                    target = inline;
                    return true;
                }
                break;
            }
        }
        target = null!;
        return false;
    }

    private bool TryHitEntry(Point point, out int entryIndex, out int character)
    {
        _hitBlocksVisited = 0;
        _hitUsedFullScan = false;
        var blockCount = _parser.Blocks.Count;
        var blockIndex = BlockIndexAt(point.Y);
        if (blockIndex >= 0 && _tops.Count == blockCount && _blockHeights.Count == blockCount)
        {
            var first = Math.Max(0, blockIndex - 1);
            var last = Math.Min(blockCount - 1, blockIndex + 1);
            var bestIndex = -1;
            var bestChar = 0;
            var bestDistance = double.MaxValue;
            for (var b = first; b <= last; b++)
            {
                _hitBlocksVisited++;
                var layout = LayoutFor(_parser.Blocks[b]);
                if (layout is null) continue;
                var top = _tops[b];
                foreach (var item in layout.Items)
                {
                    if (item.Entry is not { } entry || !_entryIndex.TryGetValue(entry, out var idx)) continue;
                    var origin = new Point(item.X - layout.HOffset, top + item.Y);
                    var rect = new Rect(origin.X, origin.Y, Math.Max(1, item.Layout.Width), Math.Max(1, item.Layout.Height));
                    if (rect.Contains(point))
                    {
                        var hit = item.Layout.HitTestPoint(point - origin);
                        entryIndex = idx;
                        character = Math.Clamp(hit.TextPosition, 0, entry.Length);
                        return true;
                    }
                    var dx = point.X < rect.Left ? rect.Left - point.X : point.X > rect.Right ? point.X - rect.Right : 0;
                    var dy = point.Y < rect.Top ? rect.Top - point.Y : point.Y > rect.Bottom ? point.Y - rect.Bottom : 0;
                    var distance = dx * dx + dy * dy;
                    if (distance > bestDistance ||
                        (distance == bestDistance && bestIndex >= 0 && idx >= bestIndex)) continue;
                    bestDistance = distance;
                    bestIndex = idx;
                    bestChar = point.Y > rect.Center.Y ? entry.Length : 0;
                }
            }
            var hasOutside = first > 0 || last < blockCount - 1;
            var outsideBound = double.PositiveInfinity;
            if (first > 0)
                outsideBound = Math.Min(outsideBound, Math.Max(0, point.Y - _tops[first]));
            if (last < blockCount - 1)
                outsideBound = Math.Min(outsideBound,
                    Math.Max(0, _tops[last] + _blockHeights[last] - point.Y));
            if (bestIndex >= 0 && (!hasOutside || bestDistance < outsideBound * outsideBound))
            {
                entryIndex = bestIndex;
                character = bestChar;
                return true;
            }
        }
        return TryHitEntryFull(point, out entryIndex, out character);
    }

    private bool TryHitEntryFull(Point point, out int entryIndex, out int character)
    {
        _hitUsedFullScan = true;
        var count = _parser.Blocks.Count;
        if (count == 0 || _tops.Count != count || _blockHeights.Count != count)
        {
            // 未测量 / 流式重建期（_tops 与解析块不同步）：只查已有排版缓存，不为整篇补建。
            return TryHitEntryCached(point, out entryIndex, out character);
        }
        var blockIndex = BlockIndexAt(point.Y);
        if (blockIndex < 0) return TryHitEntryCached(point, out entryIndex, out character);

        // 全量回退也只在指针所在块附近补建排版（±2 块，至多 5 个布局），其余块保持跳过。
        var first = Math.Max(0, blockIndex - 2);
        var last = Math.Min(count - 1, blockIndex + 2);
        _hitBlocksVisited = last - first + 1;
        var bestIndex = -1;
        var bestChar = 0;
        var bestDistance = double.MaxValue;
        for (var b = first; b <= last; b++)
        {
            var layout = LayoutFor(_parser.Blocks[b]);
            if (layout is null) continue;
            var top = _tops[b];
            foreach (var item in layout.Items)
            {
                if (item.Entry is not { } entry || !_entryIndex.TryGetValue(entry, out var idx)) continue;
                var origin = new Point(item.X - layout.HOffset, top + item.Y);
                var rect = new Rect(origin.X, origin.Y, Math.Max(1, item.Layout.Width), Math.Max(1, item.Layout.Height));
                if (rect.Contains(point))
                {
                    var hit = item.Layout.HitTestPoint(point - origin);
                    entryIndex = idx;
                    character = Math.Clamp(hit.TextPosition, 0, entry.Length);
                    return true;
                }
                var dx = point.X < rect.Left ? rect.Left - point.X : point.X > rect.Right ? point.X - rect.Right : 0;
                var dy = point.Y < rect.Top ? rect.Top - point.Y : point.Y > rect.Bottom ? point.Y - rect.Bottom : 0;
                var distance = dx * dx + dy * dy;
                if (distance > bestDistance ||
                    (distance == bestDistance && bestIndex >= 0 && idx >= bestIndex)) continue;
                bestDistance = distance;
                bestIndex = idx;
                bestChar = point.Y > rect.Center.Y ? entry.Length : 0;
            }
        }
        entryIndex = bestIndex;
        character = bestChar;
        return bestIndex >= 0;
    }

    /// <summary>命中回退的只读兜底：只使用已缓存的排版，不为任何块补建布局。</summary>
    private bool TryHitEntryCached(Point point, out int entryIndex, out int character)
    {
        _hitBlocksVisited = _layouts.Count;
        var bestIndex = -1;
        var bestChar = 0;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (!_layouts.TryGetValue(entry.Block, out var layout)) continue;
            if (!TryItem(layout, entry, out var item)) continue;
            var origin = new Point(item.X - layout.HOffset, TopOf(entry.Block) + item.Y);
            var rect = new Rect(origin.X, origin.Y, Math.Max(1, item.Layout.Width), Math.Max(1, item.Layout.Height));
            if (rect.Contains(point))
            {
                var hit = item.Layout.HitTestPoint(point - origin);
                entryIndex = i;
                character = Math.Clamp(hit.TextPosition, 0, entry.Length);
                return true;
            }
            var dx = point.X < rect.Left ? rect.Left - point.X : point.X > rect.Right ? point.X - rect.Right : 0;
            var dy = point.Y < rect.Top ? rect.Top - point.Y : point.Y > rect.Bottom ? point.Y - rect.Bottom : 0;
            var distance = dx * dx + dy * dy;
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            bestIndex = i;
            bestChar = point.Y > rect.Center.Y ? entry.Length : 0;
        }
        entryIndex = bestIndex;
        character = bestChar;
        return bestIndex >= 0;
    }

    private static bool TryItem(BlockLayout layout, SelectionEntry entry, out TextItem item)
    {
        foreach (var candidate in layout.Items)
        {
            if (ReferenceEquals(candidate.Entry, entry))
            {
                item = candidate;
                return true;
            }
        }
        item = null!;
        return false;
    }

    private void InvokeTarget(MdInline inline)
    {
        if (inline.Target is { Length: > 0 } link) OpenLinkTarget(link);
        else if (inline.IsFileRef)
            RaiseEvent(new FileRefEventArgs(FileRefInvokedEvent) { Reference = inline.Text });
    }

    /// <summary>
    /// 链接目标分派：<c>http(s)</c> / <c>mailto</c> 交给系统浏览器；文件路径（含行号）抛
    /// <see cref="FileRefInvokedEvent"/>，由窗口按工作区解析。
    /// </summary>
    private void OpenLinkTarget(string target)
    {
        var value = target.Trim();
        if (value.Length == 0) return;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ||
             uri.Scheme == Uri.UriSchemeMailto))
        {
            OpenExternal(uri);
            return;
        }
        if (uri is { IsFile: true })
        {
            RaiseEvent(new FileRefEventArgs(FileRefInvokedEvent) { Reference = uri.LocalPath });
            return;
        }
        if (FileRefParser.LooksLikeFileRef(value) || value.Contains('/') || value.Contains('\\'))
        {
            RaiseEvent(new FileRefEventArgs(FileRefInvokedEvent) { Reference = value });
            return;
        }
        OpenExternal(value);
    }

    private void OpenExternal(string value)
    {
        try
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ||
                 uri.Scheme == Uri.UriSchemeMailto))
            {
                OpenExternal(uri);
            }
        }
        catch
        {
            // 外部链接失败不影响正文。
        }
    }

    private async void OpenExternal(Uri uri)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(uri);
        }
        catch
        {
            // 启动器不可用时静默。
        }
    }

    private async Task CopyBlockAsync(BlockLayout layout)
    {
        if (layout.CopyText.Length == 0)
        {
            layout.Feedback = "Copy failed";
            InvalidateVisual();
            return;
        }
        // 与菜单复制同一条重试链路：占用 / 未挂载时直接给出可见失败。
        layout.Feedback = await UiDefaults.CopyPaste.TrySetTextAsync(layout.CopyText) ? "Copied" : "Copy failed";
        InvalidateVisual();
    }

    // ─────────────────────────── 图片 ───────────────────────────

    private sealed class ImageState(string path, string alt)
    {
        public string Path { get; } = path;
        public string Alt { get; } = alt;
        public int PixelWidth;
        public int PixelHeight;
        public bool Failed;
        public Bitmap? Bitmap;
        public ImageDecoder.ImageLease? Lease;
        public CancellationTokenSource? Cts;
        public int Generation;

        public void Dispose()
        {
            Cts?.Cancel();
            Cts?.Dispose();
            Cts = null;
            Lease?.Dispose();
            Lease = null;
            Bitmap = null;
        }
    }

    private ImageState? EnsureImage(MdImage block)
    {
        if (_images.TryGetValue(block, out var existing)) return existing;
        var path = ResolveLocalPath(block.Source);
        var state = new ImageState(path ?? "", block.Alt);
        if (path is null || !AgentContentPolicy.AllowImagePath(path, BasePath, out _))
        {
            state.Failed = true;
            _images[block] = state;
            return state;
        }
        var (pixelWidth, pixelHeight) = ProbePixelSize(path);
        state.PixelWidth = pixelWidth;
        state.PixelHeight = pixelHeight;
        _images[block] = state;
        StartImage(state, block, path);
        return state;
    }

    private void StartImage(ImageState state, MdImage block, string path)
    {
        state.Cts?.Cancel();
        state.Cts?.Dispose();
        state.Cts = CancellationTokenSource.CreateLinkedTokenSource(_imageCts.Token);
        var generation = ++state.Generation;
        _ = LoadImageAsync(state, block, path, generation, state.Cts.Token);
    }

    private async Task LoadImageAsync(ImageState state, MdImage block, string path, int generation, CancellationToken ct)
    {
        var (bitmap, lease) = await ImageDecoder.AcquireSharedToWidthAsync(path, AgentContentPolicy.DecodeWidth, ct)
            .ConfigureAwait(true);
        if (ct.IsCancellationRequested || generation != state.Generation)
        {
            lease?.Dispose();
            return;
        }
        if (bitmap is null)
        {
            state.Failed = true;
            lease?.Dispose();
        }
        else
        {
            state.Lease?.Dispose();
            state.Lease = lease;
            state.Bitmap = bitmap;
            if (state.PixelWidth <= 0 || state.PixelHeight <= 0)
            {
                state.PixelWidth = bitmap.PixelSize.Width;
                state.PixelHeight = bitmap.PixelSize.Height;
            }
        }
        if (state.Bitmap is not null && TopLevel.GetTopLevel(this) is null)
        {
            state.Lease?.Dispose();
            state.Lease = null;
            state.Bitmap = null;
            ImageDecoder.NoteOffscreenDecode();
        }
        _heights.Remove(block);
        _layouts.Remove(block);
        InvalidateMeasure();
        InvalidateVisual();
    }

    private static (int Width, int Height) ProbePixelSize(string path)
    {
        try
        {
            var head = new byte[32 * 1024];
            using var stream = File.OpenRead(path);
            var read = 0;
            while (read < head.Length)
            {
                var n = stream.Read(head, read, head.Length - read);
                if (n <= 0) break;
                read += n;
            }
            return AgentContentPolicy.TryReadPixelSize(new ReadOnlySpan<byte>(head, 0, read), out var w, out var h)
                ? (w, h) : (0, 0);
        }
        catch (Exception)
        {
            return (0, 0);
        }
    }

    private string? ResolveLocalPath(string source)
    {
        var src = source.Trim();
        if (src.Length == 0) return null;
        if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            src.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        src = Uri.UnescapeDataString(src);
        if (Path.IsPathRooted(src)) return src;
        var baseDir = string.IsNullOrWhiteSpace(BasePath) ? Environment.CurrentDirectory : BasePath!;
        return Path.GetFullPath(Path.Combine(baseDir, src));
    }


    // ─────────────────────────── 文本辅助 ───────────────────────────

    private string BuildPlainText()
    {
        var parts = new List<string>();
        foreach (var block in _parser.Blocks)
        {
            var text = MarkdownTextHelpers.BlockText(block);
            if (text.Length > 0) parts.Add(text);
        }
        return string.Join("\n", parts);
    }

    private double TextWidth(string text, double size, FontWeight weight) =>
        new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(_style.Ui, FontStyle.Normal, weight), size, _style.Fg).Width;

    private double CopyButtonWidth()
    {
        if (_copyButtonWidth >= 0) return _copyButtonWidth;
        _copyButtonWidth = Math.Max(56, TextWidth("Copy failed", 11, FontWeight.Normal) + 18);
        return _copyButtonWidth;
    }

    private FormattedText MakeFormatted(string text, double size, FontWeight weight, IBrush brush) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(_style.Ui, FontStyle.Normal, weight), size, brush);

    // ─────────────────────────── 主题资源 ───────────────────────────

    private sealed class ThemeStyle
    {
        public FontFamily Ui = FontFamily.Default;
        public FontFamily Mono = FontFamily.Default;
        public double Chat = 13;
        public double ChatLine = 20.8;
        public double Code = 12;
        public double InlineCode = 12;
        public double TableCell = 11.7;
        public double TableHead = 11.5;
        public double[] Headings = [17, 15, 13.5, 13, 12.5, 12];
        public IBrush Fg = Brushes.Gainsboro;
        public IBrush Muted = Brushes.Gray;
        public IBrush Muted65 = Brushes.Gray;
        public IBrush Muted45 = Brushes.DimGray;
        public IBrush Accent = Brushes.DodgerBlue;
        public IBrush Line = Brushes.DimGray;
        public IBrush Line70 = Brushes.DimGray;
        public IBrush Fg05 = Brushes.Transparent;
        public IBrush Fg07 = Brushes.Transparent;
        public IBrush Fg08 = Brushes.Transparent;
        public IBrush Fg12 = Brushes.Transparent;
        public IBrush ToolBg = Brushes.Transparent;
        public IBrush ToolBorder = Brushes.DimGray;
        public IBrush InlineCodeFg = Brushes.Goldenrod;
        public IBrush FileRefFg = Brushes.DeepSkyBlue;
        public IBrush Link = Brushes.DeepSkyBlue;
        public IBrush Task = Brushes.MediumPurple;
        public IBrush Selection = Brushes.Transparent;
        public IBrush TokKeyword = Brushes.SteelBlue;
        public IBrush TokString = Brushes.IndianRed;
        public IBrush TokComment = Brushes.SeaGreen;
        public IBrush TokNumber = Brushes.DarkSeaGreen;
        public IBrush TokSymbol = Brushes.Khaki;
        public double Radius = 8;
        public Pen ToolPen = new(Brushes.DimGray, 1);
        public Pen Line70Pen = new(Brushes.DimGray, 1);
        public Pen FgPen = new(Brushes.Gainsboro, 1);
        public Pen FocusPen = new(Brushes.DodgerBlue, 1);
    }

    internal void SelectVirtualButton(int index) => InvokeVirtualButton(index);

    internal void FocusVirtualButton(int index) => _activeButton = index;

    private ThemeStyle LoadStyle()
    {
        var style = new ThemeStyle();
        style.Ui = Res<FontFamily>("CoaxFontUi", style.Ui);
        style.Mono = Res<FontFamily>("CoaxFontMono", style.Mono);
        style.Chat = Res<double>("CoaxFsChat", style.Chat);
        style.ChatLine = Res<double>("CoaxFsChatLine", style.ChatLine);
        style.Code = Res<double>("CoaxFsCode", style.Code);
        style.InlineCode = Res<double>("CoaxFsInlineCode", style.InlineCode);
        style.Headings[0] = Res<double>("CoaxFsH1", style.Headings[0]);
        style.Headings[1] = Res<double>("CoaxFsH2", style.Headings[1]);
        style.Headings[2] = Res<double>("CoaxFsH3", style.Headings[2]);
        style.Headings[3] = Res<double>("CoaxFsH4", style.Headings[3]);
        style.Headings[4] = Res<double>("CoaxFsH5", style.Headings[4]);
        style.Headings[5] = Res<double>("CoaxFsH6", style.Headings[5]);
        style.Fg = Res<IBrush>("CoaxFg", style.Fg);
        style.Muted = Res<IBrush>("CoaxMuted", style.Muted);
        style.Muted65 = Res<IBrush>("CoaxMuted65", style.Muted65);
        style.Muted45 = Res<IBrush>("CoaxMuted45", style.Muted45);
        style.Accent = Res<IBrush>("CoaxAccent", style.Accent);
        style.Line = Res<IBrush>("CoaxLine", style.Line);
        style.Line70 = Res<IBrush>("CoaxLine70", style.Line70);
        style.Fg05 = Res<IBrush>("CoaxFg05", style.Fg05);
        style.Fg07 = Res<IBrush>("CoaxFg07", style.Fg07);
        style.Fg08 = Res<IBrush>("CoaxFg08", style.Fg08);
        style.Fg12 = Res<IBrush>("CoaxFg12", style.Fg12);
        style.ToolBg = Res<IBrush>("CoaxToolDetailBg", style.ToolBg);
        style.ToolBorder = Res<IBrush>("CoaxToolBorder", style.ToolBorder);
        style.InlineCodeFg = Res<IBrush>("CoaxInlineCodeFg", style.InlineCodeFg);
        style.FileRefFg = Res<IBrush>("CoaxFileRefFg", style.FileRefFg);
        style.Link = Res<IBrush>("CoaxLink", style.Link);
        style.Task = Res<IBrush>("CoaxPurple82", style.Task);
        style.Selection = Res<IBrush>("CoaxTextSelection", style.Selection);
        style.TokKeyword = Res<IBrush>("CoaxTokKeyword", style.TokKeyword);
        style.TokString = Res<IBrush>("CoaxTokString", style.TokString);
        style.TokComment = Res<IBrush>("CoaxTokComment", style.TokComment);
        style.TokNumber = Res<IBrush>("CoaxTokNumber", style.TokNumber);
        style.TokSymbol = Res<IBrush>("CoaxTokSymbol", style.TokSymbol);
        var radius = Res<CornerRadius>("CoaxRadiusSm", new CornerRadius(8));
        style.Radius = radius.TopLeft;
        style.ToolPen = new Pen(style.ToolBorder, 1);
        style.Line70Pen = new Pen(style.Line70, 1);
        style.FgPen = new Pen(style.Fg, 1);
        style.FocusPen = new Pen(style.Accent, 1);
        return style;
    }

    private T Res<T>(string key, T fallback)
    {
        if (TryGetResource(key, null, out var value) && value is T typed) return typed;
        if (Application.Current is { } app && app.TryGetResource(key, null, out var appValue) && appValue is T appTyped)
            return appTyped;
        return fallback;
    }

    // ─────────────────────────── 只读几何类型 ───────────────────────────

    internal readonly record struct BlockProbe(string Kind, string Text, Rect Bounds);

    internal readonly record struct MermaidProbe(
        string Source, int NodeCount, int EdgeCount, string NodeLabels, string EdgeLabels,
        int ParticipantCount, string ParticipantLabels, int MessageCount, string MessageLabels, Rect Bounds);

    internal readonly record struct MathProbe(string Latex, bool Display, string Layout, string Metrics, Rect Bounds);

    internal readonly record struct HeadingProbe(int Level, double FontSize, Rect Bounds, string Text);

    internal readonly record struct VirtualButton(int Index, string Name);
}

/// <summary>正文里点中文件引用时抛出：<see cref="Reference"/> 是 `path:line[-line]` 原文。</summary>
public sealed class FileRefEventArgs : RoutedEventArgs
{
    public FileRefEventArgs(RoutedEvent routedEvent) : base(routedEvent)
    {
    }

    public string Reference { get; init; } = "";
}
