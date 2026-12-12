using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Coax.Desktop.Controls;

/// <summary>
/// 会话流的跨块文本选区。Avalonia 的 <see cref="SelectableTextBlock"/> 只在单块内接收拖选；
/// 这里把一次拖拽换算成「起始块 + 结束块」之间的多块选区，各块仍用自带的高亮绘制，
/// 复制时按视觉顺序拼接。
///
/// 统一口径：
/// <list type="bullet">
/// <item>命中：与 SelectableTextBlock 自己一致，<c>TextLayout.HitTestPoint(position - Padding)</c>。</item>
/// <item>顺序：可视树深度优先（会话流是纵向栈，等价于文档顺序）。虚拟化只收录已实体的行，
///   也就是用户能选到的可见内容。</item>
/// <item>焦点：叶子块全部 <c>Focusable=false</c>，选区不靠焦点存活；宿主 ScrollViewer 收焦点后
///   Ctrl+C / Ctrl+A 才由这里接管。</item>
/// </list>
/// </summary>
public sealed class TranscriptSelection
{
    private sealed record Hit(SelectableTextBlock Block, int Index);

    /// <summary>拖到视口边缘多少像素内开始自动滚动。</summary>
    private const double EdgePx = 28;

    /// <summary>每次自动滚动的步长（像素）。</summary>
    private const double EdgeStep = 18;

    private readonly ScrollViewer _host;
    private readonly DispatcherTimer _edgeTimer;
    private readonly List<SelectableTextBlock> _blocks = [];
    private Hit? _anchor;
    private Hit? _focus;
    private Point _lastPoint;
    private Point _pressedAt;
    private double _edgeDelta;
    private bool _dragging;
    private bool _moved;
    private IPointer? _pointer;

    private TranscriptSelection(ScrollViewer host)
    {
        _host = host;
        host.Focusable = true;

        // Tunnel：先于 SelectableTextBlock 自己的指针逻辑接管，避免它把指针捕获到单块上。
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

    /// <summary>
    /// 这次指针按下已由会话流选区接管。MarkdownBlock 的行内文件引用点击据此让位：
    /// 否则拖选的起手点落在一个 `path:line` 上时会同时打开文件。
    /// </summary>
    public static bool PointerSelecting { get; private set; }

    /// <summary>当前是否有非空选区（探针与菜单启用态共用）。</summary>
    public bool HasSelection => _blocks.Any(b => b.SelectionStart != b.SelectionEnd);

    /// <summary>探针：滚动条按下后这里必须保持 false。</summary>
    internal bool DraggingForProbe => _dragging;

    /// <summary>选区文本，按可视顺序以换行拼接。</summary>
    public string SelectedText
    {
        get
        {
            var parts = new List<string>();
            foreach (var block in _blocks)
            {
                if (block.SelectionStart == block.SelectionEnd) continue;
                var text = block.SelectedText;
                if (text.Length > 0) parts.Add(text);
            }
            return string.Join("\n", parts);
        }
    }

    /// <summary>清空全部块的选区（点击空白、切换会话、重新开始拖拽前）。</summary>
    public void Clear()
    {
        foreach (var block in _blocks)
        {
            if (block.SelectionStart == 0 && block.SelectionEnd == 0) continue;
            block.SelectionStart = 0;
            block.SelectionEnd = 0;
        }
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
        var clipboard = TopLevel.GetTopLevel(_host)?.Clipboard;
        if (clipboard is null) return false;
        try
        {
            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception)
        {
            // Win32 的 OpenClipboard 会被其他进程短暂占用（CLIPBRD_E_CANT_OPEN）；复制失败按 false 上报。
            return false;
        }
    }

    /// <summary>选中已实体的全部块（Ctrl+A 在会话流内的语义）。</summary>
    public void SelectAll()
    {
        CollectBlocks();
        if (_blocks.Count == 0) return;
        foreach (var block in _blocks)
        {
            block.SelectionStart = 0;
            block.SelectionEnd = TextOf(block).Length;
        }
        _anchor = new Hit(_blocks[0], 0);
        _focus = new Hit(_blocks[^1], TextOf(_blocks[^1]).Length);
        _host.Focus();
    }

    // ─────────────────────────── 取证入口 ───────────────────────────

    /// <summary>当前已实体、可参与选区的块数（探针）。</summary>
    internal int BlockCountForProbe
    {
        get
        {
            CollectBlocks();
            return _blocks.Count;
        }
    }

    /// <summary>
    /// 探针：用两个宿主坐标走与拖拽完全相同的命中 / 换算路径，但不依赖真实指针设备。
    /// 返回 false 表示坐标没落到任何块上。
    /// </summary>
    internal bool SelectForProbe(Point from, Point to)
    {
        CollectBlocks();
        var a = HitAt(from);
        var b = HitAt(to);
        if (a is null || b is null) return false;
        _anchor = a;
        _focus = b;
        Apply(a, b);
        return true;
    }

    // ─────────────────────────── 指针 ───────────────────────────

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_host);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (FindAncestor<Button>(e.Source as Visual) is not null) return;
        if (FindAncestor<TextBox>(e.Source as Visual) is not null) return;
        // 滚动条的 Thumb / Track 要自己接收按下：选区若在这里捕获指针，整条滚动条拖不动。
        if (e.Source is Visual pressedSource && IsScrollBarHit(pressedSource, point.Position)) return;

        // 显式 markdown 链接按整块点击（MarkdownBlock.AttachLinkHandler）：让位给它，
        // 否则拖选会把链接点击吞掉。段落里的文件引用不受影响（拖选从普通文字起手）。
        if (e.Source is Visual source &&
            FindAncestor<SelectableTextBlock>(source) is { } sourceBlock &&
            sourceBlock.Classes.Contains("mdLinkBlock"))
        {
            Clear();
            return;
        }

        _lastPoint = e.GetPosition(_host);
        _pressedAt = _lastPoint;
        _moved = false;
        _pointer = e.Pointer;
        _dragging = true;
        CollectBlocks();
        if (_blocks.Count == 0) return;

        var hit = HitAt(_lastPoint);
        if (hit is null)
        {
            Clear();
            return;
        }

        if (e.ClickCount >= 3)
        {
            SelectWholeBlock(hit.Block);
            e.Pointer.Capture(_host);
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2)
        {
            SelectWord(hit);
            e.Pointer.Capture(_host);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _anchor is { } anchor &&
            _blocks.Contains(anchor.Block))
        {
            _focus = hit;
            Apply(anchor, hit);
        }
        else
        {
            Clear();
            _anchor = hit;
            _focus = hit;
            Apply(hit, hit);
        }

        _dragging = true;
        PointerSelecting = true;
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
        if (!_moved && Distance(position, _pressedAt) > 4) _moved = true;

        var hit = HitAt(position);
        if (hit is null) return;
        _focus = hit;
        Apply(anchor, hit);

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
        }
    }

    // ─────────────────────────── 选区换算 ───────────────────────────

    private void CollectBlocks()
    {
        _blocks.Clear();
        _blocks.AddRange(_host.GetVisualDescendants()
            .OfType<SelectableTextBlock>()
            .Where(b => b.IsEffectivelyVisible && b.Bounds.Width > 0 && b.Bounds.Height > 0));
    }

    /// <summary>把宿主坐标换成某块内的字符位置；落在块间的空隙时按纵向距离取最近的块。</summary>
    private Hit? HitAt(Point hostPoint)
    {
        SelectableTextBlock? nearest = null;
        var nearestDistance = double.MaxValue;
        foreach (var block in _blocks)
        {
            if (block.TranslatePoint(new Point(0, 0), _host) is not { } origin) continue;
            var bounds = new Rect(origin, block.Bounds.Size);
            if (bounds.Contains(hostPoint))
            {
                var local = hostPoint - origin - new Point(block.Padding.Left, block.Padding.Top);
                var index = block.TextLayout.HitTestPoint(local).TextPosition;
                return new Hit(block, Math.Clamp(index, 0, TextOf(block).Length));
            }

            var dx = hostPoint.X < bounds.Left ? bounds.Left - hostPoint.X
                : hostPoint.X > bounds.Right ? hostPoint.X - bounds.Right
                : 0;
            var dy = hostPoint.Y < bounds.Top ? bounds.Top - hostPoint.Y
                : hostPoint.Y > bounds.Bottom ? hostPoint.Y - bounds.Bottom
                : 0;
            var distance = dx * dx + dy * dy;
            if (distance >= nearestDistance) continue;
            nearestDistance = distance;
            nearest = block;
        }

        if (nearest is null) return null;
        // 块间的空隙：从上方进入落到行尾，从下方进入落到行首，纵向选择才连续。
        if (nearest.TranslatePoint(new Point(0, 0), _host) is not { } nearOrigin) return null;
        var atEnd = hostPoint.Y > nearOrigin.Y + nearest.Bounds.Height / 2;
        return new Hit(nearest, atEnd ? TextOf(nearest).Length : 0);
    }

    /// <summary>按首尾两块落选区，中间块整块选中。</summary>
    private void Apply(Hit a, Hit b)
    {
        var ia = _blocks.IndexOf(a.Block);
        var ib = _blocks.IndexOf(b.Block);
        if (ia < 0 || ib < 0) return;

        foreach (var block in _blocks)
        {
            if (block.SelectionStart == 0 && block.SelectionEnd == 0) continue;
            block.SelectionStart = 0;
            block.SelectionEnd = 0;
        }

        if (ia == ib)
        {
            var start = Math.Min(a.Index, b.Index);
            var end = Math.Max(a.Index, b.Index);
            a.Block.SelectionStart = start;
            a.Block.SelectionEnd = end;
            return;
        }

        var first = ia < ib ? a : b;
        var last = ia < ib ? b : a;
        first.Block.SelectionStart = first.Index;
        first.Block.SelectionEnd = TextOf(first.Block).Length;
        last.Block.SelectionStart = 0;
        last.Block.SelectionEnd = last.Index;

        var from = Math.Min(ia, ib) + 1;
        var to = Math.Max(ia, ib);
        for (var i = from; i < to; i++)
        {
            _blocks[i].SelectionStart = 0;
            _blocks[i].SelectionEnd = TextOf(_blocks[i]).Length;
        }
    }

    private void SelectWord(Hit hit)
    {
        var text = TextOf(hit.Block);
        if (text.Length == 0) return;
        var index = Math.Clamp(hit.Index, 0, text.Length - 1);
        var start = index;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        var end = index;
        while (end < text.Length && IsWordChar(text[end])) end++;
        if (start == end && end < text.Length) end++;
        _anchor = new Hit(hit.Block, start);
        _focus = new Hit(hit.Block, end);
        Apply(_anchor, _focus);
    }

    private void SelectWholeBlock(SelectableTextBlock block)
    {
        var length = TextOf(block).Length;
        _anchor = new Hit(block, 0);
        _focus = new Hit(block, length);
        Apply(_anchor, _focus);
    }

    private static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == '/';

    private static string TextOf(SelectableTextBlock block) =>
        block.Inlines is { Count: > 0 } inlines ? inlines.Text ?? "" : block.Text ?? "";

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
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
        var menu = new ContextMenu();
        menu.Items.Add(copy);
        menu.Items.Add(selectAll);
        menu.Opening += (_, _) => copy.IsEnabled = HasSelection;
        return menu;
    }
}
