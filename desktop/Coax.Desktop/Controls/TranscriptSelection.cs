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
    private readonly Dictionary<SelectableTextBlock, SelectableTextTarget> _adapters = new();
    private TextTargetHit? _anchor;
    private TextTargetHit? _focus;
    private Point _lastPoint;
    private Point _pressedAt;
    private double _edgeDelta;
    private bool _dragging;
    private bool _moved;
    private IPointer? _pointer;
    private TranscriptRow? _menuRow;

    /// <summary>X-04：右键菜单请求折叠 / 展开命中的行（窗口侧据此更新折叠目标并切换）。</summary>
    public event Action<TranscriptRow?>? FoldRowRequested;

    /// <summary>X-04：右键菜单请求切换命中助手行的原始 Markdown。</summary>
    public event Action<AssistantRow?>? RawRowRequested;

    private TranscriptSelection(ScrollViewer host)
    {
        _host = host;
        host.Focusable = true;

        // Tunnel：先于文本目标自己的指针逻辑接管；滚动条与图片 / 复制按钮由目标自己处理。
        host.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Tunnel, handledEventsToo: true);
        host.KeyDown += OnKeyDown;

        _edgeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Input, OnEdgeTick);
        host.ContextMenu = BuildMenu();
    }

    /// <summary>挂到会话流宿主；同一宿主重复调用返回同一实例。</summary>
    public static TranscriptSelection Attach(ScrollViewer host) =>
        Attached.GetValue(host, h => new TranscriptSelection(h));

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
        _anchor = null;
        _focus = null;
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

    /// <summary>选中全部已实体目标的全部块（Ctrl+A 在会话流内的语义）。</summary>
    public void SelectAll()
    {
        CollectTargets();
        if (_targets.Count == 0) return;
        foreach (var target in _targets) target.SelectAll();
        _anchor = new TextTargetHit(_targets[0], 0, 0);
        var last = _targets[^1];
        _focus = new TextTargetHit(last, Math.Max(0, last.BlockCount - 1), last.GetBlockLength(Math.Max(0, last.BlockCount - 1)));
        _host.Focus();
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
        _anchor = a;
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
            _targets.Contains(anchor.Target))
        {
            _focus = target;
            Apply(anchor, target);
        }
        else
        {
            Clear();
            _anchor = target;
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
        foreach (var bar in _host.GetVisualDescendants().OfType<ScrollBar>())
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
        if (HitAt(_lastPoint) is { } hit)
        {
            _focus = hit;
            Apply(anchor, hit);
        }    }

    // ─────────────────────────── 选区换算 ───────────────────────────

    private void CollectTargets()
    {
        _targets.Clear();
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
                _targets.Add(adapter);
            }
        }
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

    /// <summary>按首尾目标落选区，中间目标整块选中。</summary>
    private void Apply(TextTargetHit a, TextTargetHit b)
    {
        CollectTargets();
        var ia = _targets.IndexOf(a.Target);
        var ib = _targets.IndexOf(b.Target);
        if (ia < 0 || ib < 0) return;
        foreach (var target in _targets) target.ClearSelection();

        if (ia == ib)
        {
            a.Target.ApplySelection(a, b);
            return;
        }

        var first = ia < ib ? a : b;
        var last = ia < ib ? b : a;
        var firstLastBlock = Math.Max(0, first.Target.BlockCount - 1);
        first.Target.ApplySelection(first,
            new TextTargetHit(first.Target, firstLastBlock, first.Target.GetBlockLength(firstLastBlock)));
        last.Target.ApplySelection(new TextTargetHit(last.Target, 0, 0), last);

        var from = Math.Min(ia, ib) + 1;
        var to = Math.Max(ia, ib);
        for (var i = from; i < to; i++) _targets[i].SelectAll();
    }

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
        _anchor = anchor;
        _focus = focus;
        Apply(anchor, focus);
    }

    private void SelectWholeBlock(TextTargetHit hit)
    {
        var length = hit.Target.GetBlockLength(hit.BlockIndex);
        var anchor = new TextTargetHit(hit.Target, hit.BlockIndex, 0);
        var focus = new TextTargetHit(hit.Target, hit.BlockIndex, length);
        _anchor = anchor;
        _focus = focus;
        Apply(anchor, focus);
    }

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
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
            e.KeyModifiers.HasFlag(KeyModifiers.Shift) ||
            e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            return;
        }

        switch (e.Key)
        {
            case Key.C:
                if (Copy()) e.Handled = true;
                break;
            case Key.A:
                SelectAll();
                e.Handled = true;
                break;
        }
    }

    private ContextMenu BuildMenu()
    {
        var copy = new MenuItem { Header = "复制" };
        copy.Click += (_, _) => Copy();
        var selectAll = new MenuItem { Header = "全选" };
        selectAll.Click += (_, _) => SelectAll();
        // X-04：右键菜单提供折叠（E）与原始 Markdown（r）入口，作用于右键命中的那一行；l / h 仍用短键。
        var foldRow = new MenuItem { Header = "折叠 / 展开此行（E）" };
        foldRow.Click += (_, _) => FoldRowRequested?.Invoke(_menuRow);
        var rawRow = new MenuItem { Header = "查看原始 Markdown（r）" };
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
