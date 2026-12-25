using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Controls;

/// <summary>
/// 会话流的跨目标文本选区协调器。<see cref="MarkdownView"/> 与仍为 SelectableTextBlock 的折叠提示 /
/// 纯文本续段 / raw markdown 都是 <see cref="ITranscriptTextTarget"/>：首尾目标内部分选、中间目标整块，
/// 复制按视觉顺序以换行拼接。
/// <para>
/// 命中统一走目标的 <c>TryHit</c>（宿主坐标）；焦点由宿主 ScrollViewer 持有，Ctrl+C / Ctrl+A
/// 由这里接管。拖拽期间置 <see cref="PointerSelecting"/>，正文里的文件引用 / 链接点击据此让位。
/// </para>
/// </summary>
public sealed class TranscriptSelection
{
    /// <summary>拖到视口边缘多少像素内开始自动滚动。</summary>
    private const double EdgePx = 28;

    /// <summary>每次自动滚动的步长（像素）。</summary>
    private const double EdgeStep = 18;

    private readonly ScrollViewer _host;
    private readonly DispatcherTimer _edgeTimer;
    private readonly List<ITranscriptTextTarget> _targets = [];
    private readonly Dictionary<ITranscriptTextTarget, int> _targetIndex = new();
    private readonly Dictionary<SelectableTextBlock, SelectableTextTarget> _adapters = new();
    private readonly HashSet<ITranscriptTextTarget> _appliedWhole = [];
    private readonly Dictionary<ITranscriptTextTarget, (TextTargetHit Anchor, TextTargetHit Focus)> _appliedBoundary = new();
    private TextTargetHit? _anchor;
    private TextTargetHit? _focus;
    private AnchorIdentity? _anchorIdentity;
    private int _anchorLastIndex = -1;
    private bool _applied;
    private Point _lastPoint;
    private Point _pressedAt;
    private double _edgeDelta;
    private bool _dragging;
    private bool _moved;
    private IPointer? _pointer;
    private TranscriptRow? _menuRow;
    private int _collectCount;
    private TranscriptVirtualizingPanel? _panel;
    private bool _panelProbed;
    private (int First, int Last) _realizedRange = (-1, -1);
    private List<ScrollBar>? _scrollBars;
    private (int First, int Last)? _testRealized;
    private int? _testRowCount;
    private Func<IReadOnlyList<ITranscriptTextTarget>>? _testTargetSource;

    /// <summary>锚点的稳定标识：行 + 块号 + 块内字符偏移（目标被虚拟化回收后据此恢复）。</summary>
    private readonly record struct AnchorIdentity(TranscriptRow Row, int BlockIndex, int CharIndex);

    /// <summary>X-04：右键菜单请求折叠 / 展开命中的行（窗口侧据此更新折叠目标并切换）。</summary>
    public event Action<TranscriptRow?>? FoldRowRequested;

    /// <summary>X-04：右键菜单请求切换命中助手行的原始 Markdown。</summary>
    public event Action<AssistantRow?>? RawRowRequested;

    /// <summary>会话流内的操作提示（如全选只覆盖已显示行），由宿主接到 toast / 状态栏。</summary>
    public event Action<string>? HintRequested;

    internal string? LastHintForTest { get; private set; }

    private TranscriptSelection(ScrollViewer host, bool buildMenu)
    {
        _host = host;
        host.Focusable = true;

        // Tunnel：先于文本目标自己的指针逻辑接管；滚动条与图片 / 复制按钮由目标自己处理。
        host.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Tunnel, handledEventsToo: true);
        host.DetachedFromVisualTree += (_, _) => Release();
        host.AttachedToVisualTree += (_, _) => ResetVisualCaches();
        host.KeyDown += OnKeyDown;

        _edgeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Input, OnEdgeTick);
        if (buildMenu) host.ContextMenu = BuildMenu();
    }

    /// <summary>宿主离开可视树：结束拖拽并清空目标 / 适配器缓存，绑定控件生命周期。</summary>
    private void Release()
    {
        EndDrag();
        _targets.Clear();
        _targetIndex.Clear();
        _adapters.Clear();
        _anchor = null;
        _focus = null;
        _anchorIdentity = null;
        _anchorLastIndex = -1;
        _applied = false;
        _appliedWhole.Clear();
        _appliedBoundary.Clear();
        _scrollBars = null;
        _panel = null;
        _panelProbed = false;
        _realizedRange = (-1, -1);
    }

    private void ResetVisualCaches()
    {
        _scrollBars = null;
        _panel = null;
        _panelProbed = false;
    }

    /// <summary>挂到会话流宿主；同一宿主重复调用返回同一实例。</summary>
    public static TranscriptSelection Attach(ScrollViewer host) =>
        Attached.GetValue(host, h => new TranscriptSelection(h, buildMenu: true));

    /// <summary>测试缝：跳过右键菜单构建（测试进程无 Avalonia UI 线程时菜单项集合会校验线程归属）。</summary>
    internal static TranscriptSelection AttachForTest(ScrollViewer host) => new(host, buildMenu: false);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ScrollViewer, TranscriptSelection>
        Attached = new();

    /// <summary>控件是否在已挂协调器的会话流宿主里（文件查看器 / 压缩摘要里没有）。</summary>
    public static bool IsHostedBy(Visual visual)
    {
        foreach (var ancestor in visual.GetVisualAncestors())
        {
            if (ancestor is ScrollViewer scroll && Attached.TryGetValue(scroll, out _)) return true;
        }
        return false;
    }

    /// <summary>
    /// 这次指针拖拽已由会话流选区接管。MarkdownView 的文件引用 / 链接点击据此让位：
    /// 否则拖选的起手点落在一个 `path:line` 上时会同时打开文件。
    /// </summary>
    public static bool PointerSelecting { get; private set; }

    /// <summary>当前是否有非空选区（探针与菜单启用态共用）。</summary>
    public bool HasSelection
    {
        get
        {
            CollectTargets();
            return _targets.Any(t => t.GetSelectedText().Length > 0);
        }
    }

    /// <summary>探针：滚动条按下后这里必须保持 false。</summary>
    internal bool DraggingForProbe => _dragging;

    /// <summary>选区文本，按可视顺序以换行拼接。</summary>
    public string SelectedText
    {
        get
        {
            CollectTargets();
            var parts = new List<string>();
            foreach (var target in _targets)
            {
                var text = target.GetSelectedText();
                if (text.Length > 0) parts.Add(text);
            }
            return string.Join("\n", parts);
        }
    }

    /// <summary>清空全部目标的选区（点击空白、切换会话、重新开始拖拽前）。</summary>
    public void Clear()
    {
        CollectTargets();
        foreach (var target in _targets) target.ClearSelection();
        foreach (var target in _appliedBoundary.Keys) target.ClearSelection();
        foreach (var target in _appliedWhole) target.ClearSelection();
        _anchor = null;
        _focus = null;
        _anchorIdentity = null;
        _anchorLastIndex = -1;
        _applied = false;
        _appliedWhole.Clear();
        _appliedBoundary.Clear();
    }

    /// <summary>复制当前选区；没有选区时返回 false。</summary>
    public bool Copy()
    {
        if (SelectedText.Length == 0) return false;
        _ = CopyAsync();
        return true;
    }

    /// <summary>复制当前选区并等剪贴板写入完成；剪贴板被别的进程占用时返回 false。</summary>
    public async Task<bool> CopyAsync()
    {
        var text = SelectedText;
        if (text.Length == 0) return false;
        // 与菜单 / 控件复制共用 IClipboardService 的重试链路。
        return await UiDefaults.CopyPaste.TrySetTextAsync(text);
    }

    /// <summary>右键菜单「全选已显示内容」的文案（与 Ctrl+A 的已实现范围语义对齐）。</summary>
    internal const string SelectAllMenuLabel = "Select all shown content";

    /// <summary>选中全部已实体目标的全部块（Ctrl+A 在会话流内的语义）。</summary>
    public void SelectAll()
    {
        LastHintForTest = null;
        CollectTargets();
        if (_targets.Count == 0) return;
        foreach (var target in _appliedBoundary.Keys) target.ClearSelection();
        foreach (var target in _appliedWhole) target.ClearSelection();
        foreach (var target in _targets) target.SelectAll();
        _applied = true;
        _appliedWhole.Clear();
        _appliedBoundary.Clear();
        foreach (var target in _targets) _appliedWhole.Add(target);
        CaptureAnchor(new TextTargetHit(_targets[0], 0, 0));
        var last = _targets[^1];
        _focus = new TextTargetHit(last, Math.Max(0, last.BlockCount - 1), last.GetBlockLength(Math.Max(0, last.BlockCount - 1)));
        _host.Focus();
        var range = CurrentRealizedRange();
        var total = _panel?.ItemCount ?? _testRowCount;
        if (total is { } count && count > 0 &&
            (range is not { } realized || realized.First > 0 || realized.Last < count - 1))
        {
            LastHintForTest = "Selected all currently shown content; click Show earlier to reach older rows";
            HintRequested?.Invoke(LastHintForTest);
        }
    }

    // ─────────────────────────── 取证入口 ───────────────────────────

    /// <summary>当前已实体、可参与选区的块数（探针）。</summary>
    internal int BlockCountForProbe
    {
        get
        {
            CollectTargets();
            return _targets.Sum(t => t.BlockCount);
        }
    }

    /// <summary>
    /// 探针：用两个宿主坐标走与拖拽完全相同的命中 / 换算路径，但不依赖真实指针设备。
    /// 返回 false 表示坐标没落到任何块上。
    /// </summary>
    internal bool SelectForProbe(Point from, Point to)
    {
        CollectTargets();
        if (HitAt(from) is not { } a || HitAt(to) is not { } b) return false;
        ResetAppliedRange();
        CaptureAnchor(a);
        _focus = b;
        Apply(a, b);
        return true;
    }

    // ─────────────────────────── 指针 ───────────────────────────

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_host);
        if (point.Properties.IsRightButtonPressed)
        {
            // X-04：右键命中的行留给右键菜单的折叠 / 原始 Markdown 项。
            _menuRow = FindRow(e.Source as Visual);
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (FindAncestor<Button>(e.Source as Visual) is not null) return;
        if (FindAncestor<TextBox>(e.Source as Visual) is not null) return;
        // 滚动条的 Thumb / Track 要自己接收按下：选区若在这里捕获指针，整条滚动条拖不动。
        if (e.Source is Visual pressedSource && IsScrollBarHit(pressedSource, point.Position)) return;
        // MarkdownView 的复制按钮 / 图片 / 链接自己处理点击：这里让位，避免起手即建选区。
        if (FindAncestor<MarkdownView>(e.Source as Visual) is { } view &&
            (view.IsInteractivePress(point.Position) || view.IsLinkHit(point.Position) ||
             view.IsBarHit(point.Position)))
            return;

        // 显式 markdown 链接按整块点击：让位给它，否则拖选会把链接点击吞掉。
        if (e.Source is Visual source &&
            FindAncestor<SelectableTextBlock>(source) is { } sourceBlock &&
            sourceBlock.Classes.Contains("mdLinkBlock"))
        {
            Clear();
            return;
        }

        _lastPoint = point.Position;
        _pressedAt = _lastPoint;
        _moved = false;
        _pointer = e.Pointer;
        _dragging = true;
        PointerSelecting = false;
        CollectTargets();
        if (_targets.Count == 0) return;

        var hit = HitAt(_lastPoint);
        if (hit is not { } target)
        {
            Clear();
            return;
        }

        if (e.ClickCount >= 3)
        {
            SelectWholeBlock(target);
            e.Pointer.Capture(_host);
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2)
        {
            SelectWord(target);
            e.Pointer.Capture(_host);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _anchor is { } anchor &&
            _targetIndex.ContainsKey(anchor.Target))
        {
            _focus = target;
            Apply(anchor, target);
        }
        else
        {
            Clear();
            CaptureAnchor(target);
            _focus = target;
            Apply(target, target);
        }

        _dragging = true;
        e.Pointer.Capture(_host);
        e.Handled = true;
    }

    /// <summary>
    /// 按下点落在滚动条上（含行内嵌套滚动条）。事件源是 ScrollBar 模板里的 Thumb/Track 时，
    /// 祖先判定就够；源落在模板外时按可视矩形兜底，避免把滚动条槽位当成文本。
    /// </summary>
    private bool IsScrollBarHit(Visual? source, Point hostPoint)
    {
        if (FindAncestor<ScrollBar>(source) is not null) return true;
        // 缓存宿主里的滚动条引用（含行内嵌套滚动条），按下时不再全树 OfType<ScrollBar> 扫描。
        var bars = _scrollBars ??= _host.GetVisualDescendants().OfType<ScrollBar>().ToList();
        foreach (var bar in bars)
        {
            if (!bar.IsEffectivelyVisible || bar.Bounds.Width <= 0 || bar.Bounds.Height <= 0) continue;
            if (bar.TranslatePoint(new Point(0, 0), _host) is not { } origin) continue;
            if (new Rect(origin, bar.Bounds.Size).Contains(hostPoint)) return true;
        }
        return false;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging || _anchor is not { } anchor) return;
        var position = e.GetPosition(_host);
        _lastPoint = position;
        if (!_moved && Distance(position, _pressedAt) > 4)
        {
            _moved = true;
            PointerSelecting = true;
        }

        // realized 区间未变时复用拖拽开始时采集的目标；变化时才增量重采。
        EnsureTargets();
        var hit = HitAt(position);
        if (hit is not { } target) return;
        _focus = target;
        Apply(anchor, target);

        // 边缘自动滚动：先记方向，定时器在指针不动时也继续推进。
        var height = _host.Viewport.Height;
        _edgeDelta = position.Y < EdgePx ? -EdgeStep
            : position.Y > height - EdgePx ? EdgeStep
            : 0;
        if (_edgeDelta != 0 && !_edgeTimer.IsEnabled) _edgeTimer.Start();
        if (_edgeDelta == 0) _edgeTimer.Stop();
        e.Handled = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        _pointer = e.Pointer;
        var wasDragging = _dragging;
        EndDrag();
        if (HasSelection) _host.Focus();
        if (wasDragging) e.Handled = true;
    }

    private void EndDrag()
    {
        _dragging = false;
        PointerSelecting = false;
        _edgeDelta = 0;
        _edgeTimer.Stop();
        if (ReferenceEquals(_pointer?.Captured, _host)) _pointer?.Capture(null);
        _pointer = null;
    }

    private void OnEdgeTick(object? sender, EventArgs e)
    {
        if (!_dragging || _edgeDelta == 0 || _anchor is not { } anchor)
        {
            _edgeTimer.Stop();
            return;
        }
        var offset = _host.Offset;
        var target = Math.Clamp(offset.Y + _edgeDelta, 0, Math.Max(0, _host.Extent.Height - _host.Viewport.Height));
        if (Math.Abs(target - offset.Y) < 0.5)
        {
            _edgeTimer.Stop();
            return;
        }
        _host.Offset = new Vector(offset.X, target);
        EnsureTargets();
        if (HitAt(_lastPoint) is { } hit)
        {
            _focus = hit;
            Apply(anchor, hit);
        }
    }

    // ─────────────────────────── 选区换算 ───────────────────────────

    /// <summary>
    /// 全量采集当前可见目标（按下 / 探针 / 全选共用）：扫描宿主可视树，重建顺序索引，
    /// 并对账 _adapters 只保留仍在树上的 SelectableTextBlock 适配器。
    /// </summary>
    private void CollectTargets()
    {
        _collectCount++;
        _targets.Clear();
        _targetIndex.Clear();
        if (_testTargetSource is { } testSource)
        {
            foreach (var target in testSource()) _targets.Add(target);
            RebuildTargetIndex();
            _realizedRange = CurrentRealizedRange() ?? (-1, -1);
            _adapters.Clear();
            return;
        }

        HashSet<SelectableTextBlock>? currentBlocks = null;
        foreach (var visual in _host.GetVisualDescendants())
        {
            if (visual is MarkdownView view)
            {
                if (IsVisible(view)) _targets.Add(view);
                continue;
            }
            if (visual is SelectableTextBlock text &&
                IsVisible(text) &&
                !text.GetVisualAncestors().Any(a => a is MarkdownView))
            {
                if (!_adapters.TryGetValue(text, out var adapter))
                {
                    adapter = new SelectableTextTarget(text, _host);
                    _adapters[text] = adapter;
                }
                (currentBlocks ??= []).Add(text);
                _targets.Add(adapter);
            }
        }
        RebuildTargetIndex();
        _realizedRange = CurrentRealizedRange() ?? (-1, -1);
        PruneAdapters(currentBlocks);
    }

    /// <summary>拖拽过程中的轻量对账：realized 区间变化时才重新采集，未变化直接复用。</summary>
    private void EnsureTargets()
    {
        var range = CurrentRealizedRange();
        if (range is null) return;
        if (_targets.Count > 0 && range.Value == _realizedRange) return;
        CollectTargets();
    }

    private (int First, int Last)? CurrentRealizedRange()
    {
        if (_testRealized is { } test) return test;
        if (!_panelProbed)
        {
            _panel = _host.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
            _panelProbed = true;
        }
        if (_panel is not { } panel) return null;
        return (panel.FirstRealizedIndex, panel.LastRealizedIndex);
    }

    private void RebuildTargetIndex()
    {
        for (var i = 0; i < _targets.Count; i++) _targetIndex[_targets[i]] = i;
    }

    /// <summary>对账适配器表：只保留当前仍被采集的 SelectableTextBlock，旧控件随生命周期回收。</summary>
    private void PruneAdapters(HashSet<SelectableTextBlock>? current)
    {
        if (_adapters.Count == 0) return;
        if (current is null || current.Count == 0)
        {
            _adapters.Clear();
            return;
        }
        List<SelectableTextBlock>? stale = null;
        foreach (var block in _adapters.Keys)
            if (!current.Contains(block)) (stale ??= []).Add(block);
        if (stale is null) return;
        foreach (var block in stale) _adapters.Remove(block);
    }

    private static bool IsVisible(Control control) =>
        control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0;

    /// <summary>把宿主坐标换成某目标内的块 / 字符；落在目标间空隙时按纵向距离取最近的块。</summary>
    private TextTargetHit? HitAt(Point hostPoint)
    {
        TextTargetHit? best = null;
        var bestDistance = double.MaxValue;
        foreach (var target in _targets)
        {
            if (!target.TryHit(hostPoint, out var hit)) continue;
            var rect = target.GetBlockRect(hit.BlockIndex);
            if (rect is { } bounds && bounds.Contains(hostPoint)) return hit;
            var distance = rect is { } r ? Distance(hostPoint, r) : double.MaxValue;
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = hit;
        }
        return best;
    }

    /// <summary>按首尾目标落选区，中间目标整块选中；增量更新只触碰离开 / 新进 / 命中变化的目标。</summary>
    private void Apply(TextTargetHit a, TextTargetHit b)
    {
        EnsureTargets();
        if (_targets.Count == 0) return;

        // 锚点目标被虚拟化回收时按「行 / 块 / 字符」稳定标识恢复，拖拽可继续扩展。
        if (!_targetIndex.ContainsKey(a.Target))
        {
            if (!TryRecoverAnchor(b.Target, out var recovered)) return;
            a = recovered;
        }
        if (!_targetIndex.TryGetValue(a.Target, out var ia)) return;
        if (!_targetIndex.TryGetValue(b.Target, out var ib)) return;
        _anchorLastIndex = ia;

        var first = ia <= ib ? a : b;
        var last = ia <= ib ? b : a;
        var lo = Math.Min(ia, ib);
        var hi = Math.Max(ia, ib);
        var firstTarget = _targets[lo];
        var lastTarget = _targets[hi];

        var nextBoundary = new Dictionary<ITranscriptTextTarget, (TextTargetHit Anchor, TextTargetHit Focus)>(2);
        if (lo == hi)
        {
            nextBoundary[firstTarget] = (first, last);
        }
        else
        {
            nextBoundary[firstTarget] = (first, EndHit(firstTarget));
            nextBoundary[lastTarget] = (StartHit(lastTarget), last);
        }
        HashSet<ITranscriptTextTarget>? nextWhole = null;
        if (hi - lo > 1)
        {
            nextWhole = new HashSet<ITranscriptTextTarget>();
            for (var i = lo + 1; i < hi; i++) nextWhole.Add(_targets[i]);
        }

        if (!_applied)
        {
            // 首次 / 词选 / 整块 / 探针：全清（含已离开目标列表的旧目标）后再落选。
            foreach (var target in _appliedBoundary.Keys) target.ClearSelection();
            foreach (var target in _appliedWhole) target.ClearSelection();
            foreach (var target in _targets) target.ClearSelection();
            _appliedWhole.Clear();
            _appliedBoundary.Clear();
            _applied = true;
            foreach (var pair in nextBoundary) pair.Key.ApplySelection(pair.Value.Anchor, pair.Value.Focus);
            if (nextWhole is not null)
            {
                foreach (var target in nextWhole)
                {
                    target.SelectAll();
                    _appliedWhole.Add(target);
                }
            }
            foreach (var pair in nextBoundary) _appliedBoundary[pair.Key] = pair.Value;
            return;
        }

        // 离开选区的旧目标清掉（目标已不在 _targets 里的也清）。
        foreach (var pair in _appliedBoundary)
            if (!nextBoundary.ContainsKey(pair.Key) && (nextWhole is null || !nextWhole.Contains(pair.Key)))
                pair.Key.ClearSelection();
        foreach (var target in _appliedWhole)
            if (!nextBoundary.ContainsKey(target) && (nextWhole is null || !nextWhole.Contains(target)))
                target.ClearSelection();

        // 首尾边界：新进入、由整块变边界或命中变化时才落 ApplySelection。
        foreach (var pair in nextBoundary)
        {
            var target = pair.Key;
            if (!_appliedBoundary.TryGetValue(target, out var previous) ||
                !previous.Anchor.Equals(pair.Value.Anchor) ||
                !previous.Focus.Equals(pair.Value.Focus))
            {
                target.ApplySelection(pair.Value.Anchor, pair.Value.Focus);
            }
        }

        // 中间目标：新进入或由边界变整块时 SelectAll，原本就是整块的保持不动。
        if (nextWhole is not null)
        {
            foreach (var target in nextWhole)
            {
                if (!_appliedWhole.Contains(target) || _appliedBoundary.ContainsKey(target))
                    target.SelectAll();
            }
        }

        _appliedBoundary.Clear();
        foreach (var pair in nextBoundary) _appliedBoundary[pair.Key] = pair.Value;
        _appliedWhole.Clear();
        if (nextWhole is not null) foreach (var target in nextWhole) _appliedWhole.Add(target);
    }

    private static TextTargetHit StartHit(ITranscriptTextTarget target) => new(target, 0, 0);

    private static TextTargetHit EndHit(ITranscriptTextTarget target)
    {
        var block = Math.Max(0, target.BlockCount - 1);
        return new TextTargetHit(target, block, target.GetBlockLength(block));
    }

    /// <summary>锚点目标不在当前 realized 集合时恢复：先按行匹配，行也不在则夹到首 / 尾目标。</summary>
    private bool TryRecoverAnchor(ITranscriptTextTarget focusTarget, out TextTargetHit recovered)
    {
        recovered = default;
        if (_anchorIdentity is not { } id) return false;
        for (var i = 0; i < _targets.Count; i++)
        {
            var candidate = _targets[i];
            if (RowOf(candidate) is not { } row || !ReferenceEquals(row, id.Row)) continue;
            var block = Math.Clamp(id.BlockIndex, 0, Math.Max(0, candidate.BlockCount - 1));
            var ch = Math.Clamp(id.CharIndex, 0, candidate.GetBlockLength(block));
            recovered = new TextTargetHit(candidate, block, ch);
            _anchor = recovered;
            return true;
        }
        if (_targets.Count == 0) return false;
        // 行已回收：朝焦点方向夹到当前已实体首 / 尾目标，保持 _dragging 可继续扩展。
        var focusIndex = _targetIndex.TryGetValue(focusTarget, out var fi) ? fi : _targets.Count - 1;
        var anchorAbove = _anchorLastIndex < 0 || focusIndex >= _anchorLastIndex;
        recovered = anchorAbove
            ? new TextTargetHit(_targets[0], 0, 0)
            : EndHit(_targets[^1]);
        _anchor = recovered;
        return true;
    }

    private static TranscriptRow? RowOf(ITranscriptTextTarget target) => target switch
    {
        ITranscriptRowOwner owner => owner.Row,
        SelectableTextTarget adapter => FindRow(adapter.Block),
        Visual visual => FindRow(visual),
        _ => null,
    };

    /// <summary>记录锚点及其「行 / 块 / 字符」稳定标识（锚点目标被回收后据此恢复）。</summary>
    private void CaptureAnchor(TextTargetHit hit)
    {
        _anchor = hit;
        _anchorIdentity = RowOf(hit.Target) is { } row
            ? new AnchorIdentity(row, hit.BlockIndex, hit.CharIndex)
            : null;
        _anchorLastIndex = _targetIndex.TryGetValue(hit.Target, out var index) ? index : 0;
    }

    /// <summary>下一次 Apply 走「全清再落选」路径（词选 / 整块 / 探针）。</summary>
    private void ResetAppliedRange() => _applied = false;

    private void SelectWord(TextTargetHit hit)
    {
        var text = hit.Target.GetBlockText(hit.BlockIndex);
        if (text.Length == 0) return;
        var index = Math.Clamp(hit.CharIndex, 0, text.Length - 1);
        var start = index;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        var end = index;
        while (end < text.Length && IsWordChar(text[end])) end++;
        if (start == end && end < text.Length) end++;
        var anchor = new TextTargetHit(hit.Target, hit.BlockIndex, start);
        var focus = new TextTargetHit(hit.Target, hit.BlockIndex, end);
        ResetAppliedRange();
        CaptureAnchor(anchor);
        _focus = focus;
        Apply(anchor, focus);
    }

    private void SelectWholeBlock(TextTargetHit hit)
    {
        var length = hit.Target.GetBlockLength(hit.BlockIndex);
        var anchor = new TextTargetHit(hit.Target, hit.BlockIndex, 0);
        var focus = new TextTargetHit(hit.Target, hit.BlockIndex, length);
        ResetAppliedRange();
        CaptureAnchor(anchor);
        _focus = focus;
        Apply(anchor, focus);
    }

    // ─────────────────────────── 测试缝 ───────────────────────────

    internal int CollectCountForTest => _collectCount;

    internal int AdapterCountForTest => _adapters.Count;

    internal void AddAdapterForTest(SelectableTextBlock block) =>
        _adapters[block] = new SelectableTextTarget(block, _host);

    internal TextTargetHit? AnchorForTest => _anchor;

    internal void SetTargetsForTest(IReadOnlyList<ITranscriptTextTarget> targets)
    {
        var copy = targets.ToList();
        _testTargetSource = () => copy;
        CollectTargets();
    }

    internal void SetRealizedRangeForTest(int first, int last) => _testRealized = (first, last);

    internal void SetRowCountForTest(int count) => _testRowCount = count;

    internal void BeginDragForTest(TextTargetHit anchor)
    {
        ResetAppliedRange();
        CaptureAnchor(anchor);
        _focus = anchor;
        _dragging = true;
        Apply(anchor, anchor);
    }

    internal void ApplyForTest(TextTargetHit anchor, TextTargetHit focus)
    {
        _focus = focus;
        Apply(anchor, focus);
    }

    internal void ReleaseForTest() => Release();

    private static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == '/';

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double Distance(Point point, Rect rect)
    {
        var dx = point.X < rect.Left ? rect.Left - point.X : point.X > rect.Right ? point.X - rect.Right : 0;
        var dy = point.Y < rect.Top ? rect.Top - point.Y : point.Y > rect.Bottom ? point.Y - rect.Bottom : 0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static T? FindAncestor<T>(Visual? visual) where T : Control
    {
        while (visual is not null)
        {
            if (visual is T match) return match;
            visual = visual.GetVisualParent();
        }
        return null;
    }

    // ─────────────────────────── 键盘与菜单 ───────────────────────────

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        var focus = TopLevel.GetTopLevel(_host)?.FocusManager?.GetFocusedElement();
        if (HandleKey(e.Key, e.KeyModifiers, e.Source, focus, out var handled) && handled)
            e.Handled = true;
    }

    private bool HandleKey(Key key, KeyModifiers modifiers, object? source, IInputElement? focus, out bool handled)
    {
        handled = false;
        if (!modifiers.HasFlag(KeyModifiers.Control) ||
            modifiers.HasFlag(KeyModifiers.Shift) ||
            modifiers.HasFlag(KeyModifiers.Alt))
        {
            return false;
        }
        if (!AllowsKeySource(source, focus)) return false;

        switch (key)
        {
            case Key.C:
                if (Copy()) handled = true;
                return handled;
            case Key.A:
                SelectAll();
                handled = true;
                return true;
        }
        return false;
    }

    /// <summary>只处理宿主背景或文本目标上的快捷键；输入框 / 其它可编辑控件保留自己的 Ctrl+C / Ctrl+A。</summary>
    private bool AllowsKeySource(object? source, IInputElement? focus)
    {
        var sourceVisual = source as Visual;
        var focusVisual = focus as Visual;
        if (FindAncestor<TextBox>(sourceVisual) is not null ||
            FindAncestor<TextBox>(focusVisual) is not null) return false;
        return IsTranscriptKeyVisual(sourceVisual) || IsTranscriptKeyVisual(focusVisual);
    }

    private bool IsTranscriptKeyVisual(Visual? visual)
    {
        if (visual is null) return false;
        if (ReferenceEquals(visual, _host)) return true;
        return FindAncestor<MarkdownView>(visual) is not null ||
               FindAncestor<SelectableTextBlock>(visual) is not null;
    }

    internal bool HandleKeyForTest(Key key, KeyModifiers modifiers, object? source, IInputElement? focus = null)
    {
        HandleKey(key, modifiers, source, focus, out var handled);
        return handled;
    }

    private ContextMenu BuildMenu()
    {
        var copy = new MenuItem { Header = "Copy" };
        copy.Click += (_, _) => Copy();
        var selectAll = new MenuItem { Header = SelectAllMenuLabel };
        selectAll.Click += (_, _) => SelectAll();
        // X-04：右键菜单提供折叠（E）与原始 Markdown（r）入口，作用于右键命中的那一行；l / h 仍用短键。
        var foldRow = new MenuItem { Header = "Fold / unfold this row (E)" };
        foldRow.Click += (_, _) => FoldRowRequested?.Invoke(_menuRow);
        var rawRow = new MenuItem { Header = "View raw Markdown (r)" };
        rawRow.Click += (_, _) => RawRowRequested?.Invoke(_menuRow as AssistantRow);
        var menu = new ContextMenu();
        menu.Items.Add(copy);
        menu.Items.Add(selectAll);
        menu.Items.Add(new Separator());
        menu.Items.Add(foldRow);
        menu.Items.Add(rawRow);
        menu.Opening += (_, _) => copy.IsEnabled = HasSelection;
        menu.Closed += (_, _) => _menuRow = null;
        return menu;
    }

    /// <summary>X-04：从命中控件向上找所属的会话流行（右键菜单用）。</summary>
    private static TranscriptRow? FindRow(Visual? visual)
    {
        for (var current = visual; current is not null; current = current.GetVisualParent())
            if (current is StyledElement { DataContext: TranscriptRow row }) return row;
        return null;
    }

    // ─────────────────────────── SelectableTextBlock 适配器 ───────────────────────────

    private sealed class SelectableTextTarget(SelectableTextBlock block, ScrollViewer host) : ITranscriptTextTarget
    {
        public int BlockCount => 1;

        /// <summary>适配器背后的控件（坐标换算 / 行归属）。</summary>
        internal SelectableTextBlock Block => block;

        public bool TryHit(Point hostPoint, out TextTargetHit hit)
        {
            hit = default;
            var rect = GetBlockRect(0);
            if (rect is not { } bounds) return false;
            var local = host.TranslatePoint(hostPoint, block) ?? default;
            var index = block.TextLayout?.HitTestPoint(local - new Point(block.Padding.Left, block.Padding.Top))
                .TextPosition ?? 0;
            var length = GetBlockLength(0);
            if (!bounds.Contains(hostPoint))
            {
                index = hostPoint.Y > bounds.Center.Y ? length : 0;
            }
            hit = new TextTargetHit(this, 0, Math.Clamp(index, 0, length));
            return true;
        }

        public void ApplySelection(TextTargetHit anchor, TextTargetHit focus)
        {
            if (anchor.Target != this || focus.Target != this) return;
            block.SelectionStart = Math.Clamp(Math.Min(anchor.CharIndex, focus.CharIndex), 0, GetBlockLength(0));
            block.SelectionEnd = Math.Clamp(Math.Max(anchor.CharIndex, focus.CharIndex), 0, GetBlockLength(0));
        }

        public void ClearSelection()
        {
            if (block.SelectionStart == 0 && block.SelectionEnd == 0) return;
            block.SelectionStart = 0;
            block.SelectionEnd = 0;
        }

        public void SelectAll()
        {
            block.SelectionStart = 0;
            block.SelectionEnd = GetBlockLength(0);
        }

        public string GetSelectedText() => block.SelectedText;

        public string GetBlockText(int blockIndex) => TextOf(block);

        public int GetBlockLength(int blockIndex) => TextOf(block).Length;

        public Rect? GetBlockRect(int blockIndex) =>
            block.TranslatePoint(new Point(0, 0), host) is { } origin
                ? new Rect(origin, block.Bounds.Size)
                : null;

        private static string TextOf(SelectableTextBlock text) =>
            text.Inlines is { Count: > 0 } inlines ? inlines.Text ?? "" : text.Text ?? "";
    }
}
