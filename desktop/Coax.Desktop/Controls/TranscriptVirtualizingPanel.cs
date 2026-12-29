// 派生自 Avalonia 12.1.4 src/Avalonia.Controls/VirtualizingStackPanel.cs
// （MIT，Copyright (c) AvaloniaUI OÜ）。差异只有三处，都是为了修「行高方差极大时
// extent 会按已实现行均值外推、并保留陈旧均值」的跳转：
//   1) 增加逐行高度缓存 _heights：DesiredSize 的尾部按「每行缓存高度（未测量用默认值）」
//      求和，不再乘「已实现行平均高度」；
//   2) 视口锚点/目标行位置也用同一份缓存从已知位置累加，不再按均值线性外推；
//   3) 每次测量后把已实现行的真实高度写回缓存，条目增删时同步修剪。
// 其余实现（容器回收、焦点、BringIntoView、键盘导航）与原版一致。
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Generators;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.Utilities;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Controls
{
    /// <summary>
    /// Arranges and virtualizes content on a single line that is oriented either horizontally or vertically.
    /// Unlike <see cref="StackPanel"/> this panel only realizes containers inside the viewport, and unlike
    /// Avalonia's <c>VirtualizingStackPanel</c> it extrapolates the extent from a per-item height cache
    /// instead of the average height of the currently realized items.
    /// </summary>
    public class TranscriptVirtualizingPanel : VirtualizingPanel
    {
        /// <summary>
        /// Defines the <see cref="Orientation"/> property.
        /// </summary>
        public static readonly StyledProperty<Orientation> OrientationProperty =
            StackPanel.OrientationProperty.AddOwner<TranscriptVirtualizingPanel>();


        /// <summary>
        /// Defines the <see cref="CacheLength"/> property.
        /// </summary>
        public static readonly StyledProperty<double> CacheLengthProperty =
            AvaloniaProperty.Register<TranscriptVirtualizingPanel, double>(nameof(CacheLength), 0.0,
                validate: v => v is >= 0 and <= 2);

        private static readonly AttachedProperty<object?> RecycleKeyProperty =
            AvaloniaProperty.RegisterAttached<TranscriptVirtualizingPanel, Control, object?>("RecycleKey");

        private static readonly object s_itemIsItsOwnContainer = new object();
        private readonly Action<Control, int> _recycleElement;
        private readonly Action<Control> _recycleElementOnItemRemoved;

        /// <summary>每类行容器的回收池上限：覆盖一屏以上的反向回滚；再多就是常驻内存。</summary>
        private const int RecyclePoolPerKey = 24;
        private readonly Action<Control, int, int> _updateElementIndex;
        private int _scrollToIndex = -1;
        private Control? _scrollToElement;
        private bool _isInLayout;
        private bool _isWaitingForViewportUpdate;
        private double _traceExtent;
        private double[]? _traceRowModel;
        private ScrollViewer? _scrollHost;
        private TranscriptRealizedStackElements? _measureElements;
        private TranscriptRealizedStackElements? _realizedElements;
        private readonly List<(int Index, TranscriptRow Row, Control Container)> _realizedRowSnapshot = [];
        private int _realizedRowSnapshotVersion = -1;
        private int _realizedVersion;
        private int _realizedSnapshotBuilds;
        private IScrollAnchorProvider? _scrollAnchorProvider;
        private Rect _viewport;
        private Dictionary<object, Stack<Control>>? _recyclePool;
        private Control? _focusedElement;
        private int _focusedIndex = -1;
        private Control? _realizingElement;
        private int _realizingIndex = -1;
        private double _bufferFactor;

        // ── U-03：可访问 peer / 受控 live region 播报 ──
        private const int AnnounceQuietMs = 1500;
        private const int AnnounceMaxChars = 200;
        private DispatcherTimer? _announceTimer;
        private bool _quietDue;
        private string _announcementText = "";
        private string _announcedText = "";
        private string _announcedRoleKey = "";
        private int _announceRaiseCount;
        private int _testTotalCount = -1;

        /// <summary>U-03：peer 的 Select 回调（挂到主窗口后走与指针点击同一落点选择路径）。</summary>
        internal Action<TranscriptRow>? SelectRowHandler { get; set; }

        private bool _hasReachedStart = false;
        private bool _hasReachedEnd = false;
        private Rect _lastMeasuredExtendedViewport;
        private Rect _lastKnownExtendedViewport;

        // ── 逐行高度缓存 ──
        // 会话流行高从二十几像素到几十万像素（展开的工具输出），已实现行的高斯平均外推会
        // 放大到几十倍，逐行缓存用分块前缀和提供 O(1) 求和与 O(log n) 锚点，不再做均值估算。
        // 这里按行对象累积真实高度：已测量的行用精确值，未测量的行用行对象估算或 DefaultItemHeight。
        private const double DefaultItemHeight = 96;

        /// <summary>逐行高度缓存（PF2 基元）：会话流 / diff / 轨迹共用同一套 extent 模型。</summary>
        private readonly RowHeightCache _heights = new(EstimateHeight);

        // 手动换页已删除（2026-12-12 用户规则）：视口始终按全量计算，不再分帧回填。

        static TranscriptVirtualizingPanel()
        {
            CacheLengthProperty.Changed.AddClassHandler<TranscriptVirtualizingPanel>((x, e) => x.OnCacheLengthChanged(e));
        }

        public TranscriptVirtualizingPanel()
        {
            _recycleElement = RecycleElement;
            _recycleElementOnItemRemoved = RecycleElementOnItemRemoved;
            _updateElementIndex = UpdateElementIndex;

            _bufferFactor = Math.Max(0, CacheLength);
            EffectiveViewportChanged += OnEffectiveViewportChanged;
            AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);
        }

        /// <summary>
        /// Gets or sets the axis along which items are laid out.
        /// </summary>
        /// <value>
        /// One of the enumeration values that specifies the axis along which items are laid out.
        /// The default is Vertical.
        /// </value>
        public Orientation Orientation
        {
            get => GetValue(OrientationProperty);
            set => SetValue(OrientationProperty, value);
        }

        /// <summary>
        /// Gets or sets the CacheLength.
        /// </summary>
        /// <remarks>The factor determines how much additional space to maintain above and below the viewport.
        /// A value of 0.5 means half the viewport size will be buffered on each side (up-down or left-right)
        /// This uses more memory as more UI elements are realized, but greatly reduces the number of Measure-Arrange
        /// cycles which can cause heavy GC pressure depending on the complexity of the item layouts.
        /// </remarks>
        public double CacheLength
        {
            get => GetValue(CacheLengthProperty);
            set => SetValue(CacheLengthProperty, value);
        }

        /// <summary>
        /// Gets the index of the first realized element, or -1 if no elements are realized.
        /// </summary>
        public int FirstRealizedIndex => _realizedElements?.FirstIndex ?? -1;

        /// <summary>
        /// Gets the index of the last realized element, or -1 if no elements are realized.
        /// </summary>
        public int LastRealizedIndex => _realizedElements?.LastIndex ?? -1;

        /// <summary>
        /// Returns the viewport that contains any visible elements
        /// </summary>
        internal Rect ViewPort => _viewport;

        /// <summary>
        /// Returns the extended viewport that contains any visible elements and the additional elements for fast scrolling (viewport * CacheLength * 2)
        /// </summary>
        internal Rect LastMeasuredExtendedViewPort => _lastMeasuredExtendedViewport;

        protected override Size MeasureOverride(Size availableSize)
        {
            var items = Items;

            if (items.Count == 0)
                return default;

            var orientation = Orientation;

            // If we're bringing an item into view, ignore any layout passes until we receive a new
            // effective viewport.
            if (_isWaitingForViewportUpdate)
                return EstimateDesiredSize(orientation, items.Count);

            _isInLayout = true;

            try
            {
                _realizedElements?.ValidateStartU(Orientation);
                _realizedElements ??= new();
                _measureElements ??= new();

                // 上一拍 ArrangeOverride 的真实行位（当时的实现区间），用来定位视口上沿压在哪一行。
                // 缓存高度与排列位置曾长期分叉，直接读 Bounds 不依赖任何一侧的记账口径。
                List<(int Index, double Top, double Height)>? arrangedBefore = null;
                if (orientation == Orientation.Vertical && _realizedElements is { Count: > 0 } arrangedRange)
                {
                    arrangedBefore = new List<(int, double, double)>(arrangedRange.Count);
                    for (var i = 0; i < arrangedRange.Count; i++)
                    {
                        var element = arrangedRange.Elements[i];
                        if (element is null || element.Bounds.Height <= 0) continue;
                        arrangedBefore.Add((arrangedRange.FirstIndex + i, element.Bounds.Top, element.Bounds.Height));
                    }
                }

                // We handle horizontal and vertical layouts here so X and Y are abstracted to:
                // - Horizontal layouts: U = horizontal, V = vertical
                // - Vertical layouts: U = vertical, V = horizontal
                var viewport = CalculateMeasureViewport(orientation, items);

                // 脱节（anchor 落在已实现区间外）时不整窗回收：RealizeElements 按 index 复用与新窗口
                // 重叠的容器，只回收窗口外的那些；整窗回收会让边缘每跨一行都重建全部视口容器。
                RealizeElements(items, availableSize, ref viewport);

                // Now swap the measureElements and realizedElements collection.
                (_measureElements, _realizedElements) = (_realizedElements, _measureElements);
                _measureElements.ResetForReuse();

                // If there is a focused element is outside the visible viewport (i.e.
                // _focusedElement is non-null), ensure it's measured.
                _focusedElement?.Measure(availableSize);

                RememberMeasuredHeights(items);

                if (arrangedBefore is { Count: > 0 })
                {
                    // 视口上沿压在哪一行：按上一拍的真实行位找，取该行在新模型里的位置与旧行位之差。
                    // 这段差就是「视口上沿的同一处内容」在这次重排里挪了多少，偏移补同样的量。
                    var anchorIndex = -1;
                    var anchorTop = 0.0;
                    foreach (var (index, top, height) in arrangedBefore)
                    {
                        if (index < 0 || index >= items.Count) continue;
                        if (top + height <= _viewport.Top) continue;
                        anchorIndex = index;
                        anchorTop = top;
                        break;
                    }
                    if (anchorIndex >= 0)
                    {
                        var shift = SumItemHeights(items, 0, anchorIndex) - anchorTop;
                        CompensateViewportShift(shift, anchorIndex, anchorIndex, anchorTop);
                    }
                    else if (Services.StartTrace.Enabled)
                    {
                        Services.StartTrace.Mark($"panel.compensate.past-end viewport={_viewport.Top:0} " +
                                                  $"rows={arrangedBefore.Count} first={arrangedBefore[0].Index}");
                    }
                }
                else if (Services.StartTrace.Enabled)
                {
                    Services.StartTrace.Mark($"panel.compensate.skip viewport={_viewport.Top:0} arranged=0 " +
                                              $"realized={_realizedElements.FirstIndex}..{_realizedElements.LastIndex}");
                }

                _realizedVersion++;
                return CalculateDesiredSize(orientation, items, viewport);
            }
            finally
            {
                _isInLayout = false;
            }
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (_realizedElements is null)
                return default;

            _isInLayout = true;

            try
            {
                var orientation = Orientation;
                var u = _realizedElements!.StartU;

                // Collection changes before the realized range make its exact position unstable
                // until the next measure. ScrollIntoView can intentionally defer that measure
                // while waiting for an updated viewport, so use the same position estimate used
                // when realizing an element instead of arranging the range at NaN.
                if (double.IsNaN(u))
                    u = GetOrEstimateElementU(_realizedElements.FirstIndex);

                for (var i = 0; i < _realizedElements.Count; ++i)
                {
                    var e = _realizedElements.Elements[i];

                    if (e is not null)
                    {
                        var sizeU = _realizedElements.SizeU[i];
                        var rect = orientation == Orientation.Horizontal ?
                            new Rect(u, 0, sizeU, finalSize.Height) :
                            new Rect(0, u, finalSize.Width, sizeU);

                        e.Arrange(rect);

                        if (e.IsVisible && _viewport.Intersects(rect))
                        {
                            try
                            {
                                _scrollAnchorProvider?.RegisterAnchorCandidate(e);
                            }
                            catch (InvalidOperationException ex)
                            {
                                // Element might have been removed/reparented during virtualization; ignore but log for diagnostics.
                                Logger.TryGet(LogEventLevel.Verbose, LogArea.Layout)?.Log(this,
                                    "RegisterAnchorCandidate ignored for {Element}: not a descendant of ScrollAnchorProvider. {Message}",
                                    e, ex.Message);
                            }
                        }

                        u += orientation == Orientation.Horizontal ? rect.Width : rect.Height;
                    }
                }

                // Ensure that the focused element is in the correct position.
                if (_focusedElement is not null && _focusedIndex >= 0)
                {
                    var realizedEndU = u;
                    var sizeU = orientation == Orientation.Horizontal ?
                        _focusedElement.DesiredSize.Width :
                        _focusedElement.DesiredSize.Height;

                    u = GetOrEstimateElementU(_focusedIndex);

                    // The focused element's position is estimated as it's outside the realized
                    // range. A bad estimate must not place it over the realized elements in the
                    // viewport: an element before the realized range always ends at or before its
                    // start, and one after it always starts at or after its end.
                    if (_realizedElements.Count > 0 && !double.IsNaN(_realizedElements.StartU))
                    {
                        if (_focusedIndex < _realizedElements.FirstIndex)
                            u = Math.Min(u, _realizedElements.StartU - sizeU);
                        else if (_focusedIndex > _realizedElements.LastIndex)
                            u = Math.Max(u, realizedEndU);
                    }

                    var rect = orientation == Orientation.Horizontal ?
                        new Rect(u, 0, sizeU, finalSize.Height) :
                        new Rect(0, u, finalSize.Width, sizeU);

                    _focusedElement.Arrange(rect);
                }

                return finalSize;
            }
            finally
            {
                _isInLayout = false;
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _scrollAnchorProvider = this.FindAncestorOfType<IScrollAnchorProvider>();
            // U-03：peer 的 Select 走与指针点击相同的落点选择路径。
            SelectRowHandler = row =>
                this.GetVisualAncestors().OfType<Coax.Desktop.Views.MainWindow>().FirstOrDefault()
                    ?.SelectRowForAutomation(row);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _scrollAnchorProvider = null;
            StopAnnounceTimer();
            SelectRowHandler = null;
        }

        protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
        {
            _realizedVersion++;
            InvalidateMeasure();
            NoteTranscriptChanged(items, e);

            // Always update special elements
            UpdateSpecialElementsOnItemsChanged(e);
            PruneHeightCache(items, e);
            if (e.Action == NotifyCollectionChangedAction.Add)
            {
                // 批量 AddRange 必须带起始下标与新增列表；缺一时不能按追加处理。
                Debug.Assert(e.NewStartingIndex >= 0 && e.NewItems is not null,
                    "范围 Add 通知必须携带 NewStartingIndex 与 NewItems");
            }
            var appendAtEnd = e.Action == NotifyCollectionChangedAction.Add &&
                              e.NewItems is { Count: > 0 } &&
                              e.NewStartingIndex >= 0 &&
                              e.NewStartingIndex + e.NewItems.Count == items.Count;
            _heights.NoteCollectionChanged(appendAtEnd);

            if (_realizedElements is null)
                return;

            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    // 范围批量追加（TranscriptDisplayCollection.AddRange）一次补齐整段新增行。
                    if (e.NewStartingIndex >= 0 && e.NewItems is { } inserted)
                        _realizedElements.ItemsInserted(e.NewStartingIndex, inserted.Count, _updateElementIndex);
                    else
                        _realizedElements.ItemsReset(_recycleElementOnItemRemoved);
                    break;
                case NotifyCollectionChangedAction.Remove:
                    _realizedElements.ItemsRemoved(e.OldStartingIndex, e.OldItems!.Count, _updateElementIndex, _recycleElementOnItemRemoved);
                    break;
                case NotifyCollectionChangedAction.Replace:
                    _realizedElements.ItemsReplaced(e.OldStartingIndex, e.OldItems!.Count, _recycleElementOnItemRemoved);
                    break;
                case NotifyCollectionChangedAction.Move:
                    if (e.OldStartingIndex < 0)
                    {
                        goto case NotifyCollectionChangedAction.Reset;
                    }

                    _realizedElements.ItemsRemoved(e.OldStartingIndex, e.OldItems!.Count, _updateElementIndex, _recycleElementOnItemRemoved);
                    var insertIndex = e.NewStartingIndex;

                    if (e.NewStartingIndex > e.OldStartingIndex)
                    {
                        insertIndex -= e.OldItems!.Count - 1;
                    }

                    _realizedElements.ItemsInserted(insertIndex, e.NewItems!.Count, _updateElementIndex);
                    break;
                case NotifyCollectionChangedAction.Reset:
                    _realizedElements.ItemsReset(_recycleElementOnItemRemoved);
                    break;
            }
        }

        private void UpdateSpecialElementsOnItemsChanged(NotifyCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    if (e.NewStartingIndex < 0 || e.NewItems is null)
                    {
                        // malformed Add 在 OnItemsChanged 回退为 ItemsReset：焦点 / 滚动目标一并回收并清索引。
                        RecycleFocusedElement();
                        RecycleScrollToElement();
                        break;
                    }
                    if (_focusedElement is not null && e.NewStartingIndex <= _focusedIndex)
                    {
                        var oldIndex = _focusedIndex;
                        _focusedIndex += e.NewItems!.Count;
                        _updateElementIndex(_focusedElement, oldIndex, _focusedIndex);
                    }
                    if (_scrollToElement is not null && e.NewStartingIndex <= _scrollToIndex)
                    {
                        _scrollToIndex += e.NewItems!.Count;
                    }
                    break;
                case NotifyCollectionChangedAction.Remove:
                    if (_focusedElement is not null)
                    {
                        if (e.OldStartingIndex <= _focusedIndex && _focusedIndex < e.OldStartingIndex + e.OldItems!.Count)
                        {
                            RecycleFocusedElement();
                        }
                        else if (e.OldStartingIndex < _focusedIndex)
                        {
                            var oldIndex = _focusedIndex;
                            _focusedIndex -= e.OldItems!.Count;
                            _updateElementIndex(_focusedElement, oldIndex, _focusedIndex);
                        }
                    }
                    if (_scrollToElement is not null)
                    {
                        if (e.OldStartingIndex <= _scrollToIndex && _scrollToIndex < e.OldStartingIndex + e.OldItems!.Count)
                        {
                            RecycleScrollToElement();
                        }
                        else if (e.OldStartingIndex < _scrollToIndex)
                        {
                            _scrollToIndex -= e.OldItems!.Count;
                        }
                    }
                    break;
                case NotifyCollectionChangedAction.Replace:
                    if (_focusedElement is not null && e.OldStartingIndex <= _focusedIndex && _focusedIndex < e.OldStartingIndex + e.OldItems!.Count)
                    {
                        RecycleFocusedElement();
                    }
                    if (_scrollToElement is not null && e.OldStartingIndex <= _scrollToIndex && _scrollToIndex < e.OldStartingIndex + e.OldItems!.Count)
                    {
                        RecycleScrollToElement();
                    }
                    break;
                case NotifyCollectionChangedAction.Move:
                    if (e.OldStartingIndex < 0)
                    {
                        goto case NotifyCollectionChangedAction.Reset;
                    }

                    if (_focusedElement is not null)
                    {
                        if (e.OldStartingIndex <= _focusedIndex && _focusedIndex < e.OldStartingIndex + e.OldItems!.Count)
                        {
                            var oldIndex = _focusedIndex;
                            _focusedIndex = e.NewStartingIndex + (_focusedIndex - e.OldStartingIndex);
                            _updateElementIndex(_focusedElement, oldIndex, _focusedIndex);
                        }
                        else
                        {
                            var newFocusedIndex = _focusedIndex;

                            if (e.OldStartingIndex < _focusedIndex)
                            {
                                newFocusedIndex -= e.OldItems!.Count;
                            }

                            if (e.NewStartingIndex <= newFocusedIndex)
                            {
                                newFocusedIndex += e.NewItems!.Count;
                            }

                            if (newFocusedIndex != _focusedIndex)
                            {
                                var oldIndex = _focusedIndex;
                                _focusedIndex = newFocusedIndex;
                                _updateElementIndex(_focusedElement, oldIndex, _focusedIndex);
                            }
                        }
                    }

                    if (_scrollToElement is not null)
                    {
                        if (e.OldStartingIndex <= _scrollToIndex && _scrollToIndex < e.OldStartingIndex + e.OldItems!.Count)
                        {
                            _scrollToIndex = e.NewStartingIndex + (_scrollToIndex - e.OldStartingIndex);
                        }
                        else
                        {
                            var newScrollToIndex = _scrollToIndex;

                            if (e.OldStartingIndex < _scrollToIndex)
                            {
                                newScrollToIndex -= e.OldItems!.Count;
                            }

                            if (e.NewStartingIndex <= newScrollToIndex)
                            {
                                newScrollToIndex += e.NewItems!.Count;
                            }

                            _scrollToIndex = newScrollToIndex;
                        }
                    }
                    break;
                case NotifyCollectionChangedAction.Reset:
                    if (_focusedElement is not null)
                    {
                        RecycleFocusedElement();
                    }
                    if (_scrollToElement is not null)
                    {
                        RecycleScrollToElement();
                    }
                    break;
            }
        }

        protected override void OnItemsControlChanged(ItemsControl? oldValue)
        {
            base.OnItemsControlChanged(oldValue);

            // 换数据源就是换了一份行对象：旧缓存不再有参照意义。
            _heights.Clear();

            if (oldValue is not null)
                oldValue.PropertyChanged -= OnItemsControlPropertyChanged;
            if (ItemsControl is not null)
                ItemsControl.PropertyChanged += OnItemsControlPropertyChanged;

            _realizedElements?.ResetForReuse();
            _measureElements?.ResetForReuse();
            _realizedVersion++;
            if (ItemsControl is not null && _focusedElement is not null)
            {
                RecycleFocusedElement();
            }
            if (ItemsControl is not null && _scrollToElement is not null)
            {
                RecycleScrollToElement();
            }
            if (ItemsControl is null)
            {
                _focusedElement = null;
                _scrollToElement = null;
            }
            _focusedIndex = -1;
            _scrollToIndex = -1;
        }

        protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
        {
            var count = Items.Count;
            var fromControl = from as Control;

            if (count == 0 ||
                (fromControl is null && direction is not NavigationDirection.First and not NavigationDirection.Last))
                return null;

            var horiz = Orientation == Orientation.Horizontal;
            var fromIndex = fromControl != null ? IndexFromContainer(fromControl) : -1;
            var toIndex = fromIndex;

            switch (direction)
            {
                case NavigationDirection.First:
                    toIndex = 0;
                    break;
                case NavigationDirection.Last:
                    toIndex = count - 1;
                    break;
                case NavigationDirection.Next:
                    ++toIndex;
                    break;
                case NavigationDirection.Previous:
                    --toIndex;
                    break;
                case NavigationDirection.Left:
                    if (horiz)
                        --toIndex;
                    break;
                case NavigationDirection.Right:
                    if (horiz)
                        ++toIndex;
                    break;
                case NavigationDirection.Up:
                    if (!horiz)
                        --toIndex;
                    break;
                case NavigationDirection.Down:
                    if (!horiz)
                        ++toIndex;
                    break;
                default:
                    return null;
            }

            if (fromIndex == toIndex)
                return from;

            if (wrap)
            {
                if (toIndex < 0)
                    toIndex = count - 1;
                else if (toIndex >= count)
                    toIndex = 0;
            }

            return ScrollIntoView(toIndex);
        }

        protected override IEnumerable<Control>? GetRealizedContainers()
        {
            return _realizedElements?.Elements.Where(x => x is not null)!;
        }

        protected override Control? ContainerFromIndex(int index)
        {
            if (index < 0 || index >= Items.Count)
                return null;
            if (_scrollToIndex == index)
                return _scrollToElement;
            if (_focusedIndex == index)
                return _focusedElement;
            if (index == _realizingIndex)
                return _realizingElement;
            if (GetRealizedElement(index) is { } realized)
                return realized;
            if (Items[index] is Control c && c.GetValue(RecycleKeyProperty) == s_itemIsItsOwnContainer)
                return c;
            return null;
        }

        protected override int IndexFromContainer(Control container)
        {
            if (container == _scrollToElement)
                return _scrollToIndex;
            if (container == _focusedElement)
                return _focusedIndex;
            if (container == _realizingElement)
                return _realizingIndex;
            return _realizedElements?.GetIndex(container) ?? -1;
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new TranscriptPanelAutomationPeer(this);

        protected override Control? ScrollIntoView(int index)
        {
            var items = Items;

            if (_isInLayout || index < 0 || index >= items.Count || _realizedElements is null || !IsEffectivelyVisible)
                return null;

            if (GetRealizedElement(index) is Control element)
            {
                element.BringIntoView();
                return element;
            }

            // 未实现：按逐行高度缓存把目标行摆到估计位置，再交给外层 ScrollViewer 的
            // BringIntoView 滚动。布局管理器在本程序集外不可见，下一拍检查是否被测量阶段接纳；
            // 没被接纳（例如面板宽度不可用）就回收，避免留下一个未索引的内部子元素。
            var scrollToElement = GetOrCreateElement(items, index);
            scrollToElement.Measure(Size.Infinity);

            var anchorU = GetOrEstimateElementU(index);
            var rect = Orientation == Orientation.Horizontal ?
                new Rect(anchorU, 0, scrollToElement.DesiredSize.Width, scrollToElement.DesiredSize.Height) :
                new Rect(0, anchorU, scrollToElement.DesiredSize.Width, scrollToElement.DesiredSize.Height);
            scrollToElement.Arrange(rect);

            _scrollToElement = scrollToElement;
            _scrollToIndex = index;
            InvalidateMeasure();
            scrollToElement.BringIntoView();
            RecycleScrollToElementIfUnadopted(scrollToElement);

            return scrollToElement;
        }

        private void RecycleScrollToElementIfUnadopted(Control scrollToElement)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_scrollToElement, scrollToElement))
                    return;

                var scrollToIndex = _scrollToIndex;
                _scrollToElement = null;
                _scrollToIndex = -1;
                RecycleElement(scrollToElement, scrollToIndex);
            }, DispatcherPriority.Loaded);
        }

        internal IReadOnlyList<Control?> GetRealizedElements()
        {
            return _realizedElements?.Elements ?? Array.Empty<Control>();
        }

        internal int RealizedVersion => _realizedVersion;

        internal int RealizedSnapshotBuildsForTest => _realizedSnapshotBuilds;

        /// <summary>已实现顶层行的有序快照（行下标 + 行对象 + 容器）；随实现区间变化按版本重建。</summary>
        internal IReadOnlyList<(int Index, TranscriptRow Row, Control Container)> RealizedRowSnapshot
        {
            get
            {
                if (_realizedRowSnapshotVersion == _realizedVersion) return _realizedRowSnapshot;
                _realizedSnapshotBuilds++;
                _realizedRowSnapshot.Clear();
                if (_realizedElements is { } realized)
                {
                    var first = realized.FirstIndex;
                    for (var i = 0; i < realized.Count; ++i)
                    {
                        if (realized.Elements[i] is Control container &&
                            container.DataContext is TranscriptRow row)
                            _realizedRowSnapshot.Add((first + i, row, container));
                    }
                }
                _realizedRowSnapshotVersion = _realizedVersion;
                return _realizedRowSnapshot;
            }
        }

        /// <summary>探针读数：是否还有一个等待延后回收的 ScrollIntoView 目标容器。</summary>
        internal bool HasPendingScrollTarget => _scrollToElement is not null;

        /// <summary>探针读数：高度模型、已实现区间与当前视口（只读，不触发布局）。</summary>
        internal string DescribeLayoutSnapshot()
        {
            var items = Items;
            var realized = _realizedElements;
            var startU = realized?.StartU ?? double.NaN;

            var first = realized?.FirstIndex ?? -1;
            // before：已实现区间之前的行高之和——它是「视口上方内容高度」的直接读数，
            // 未实现行从估值换成实测时，这个数会自己长，读者看到的却是内容往下掉。
            var before = first <= 0 ? 0.0 : SumItemHeights(items, 0, first);

            return $"panel items={items.Count} realized={first}..{(realized?.LastIndex ?? -1)} " +
                   $"startU={startU:0} before={before:0} model={SumItemHeights(items, 0, items.Count):0} " +
                   $"cached={_heights.Count} bounds={Bounds.Height:0} " +
                   $"viewport={_viewport.Top:0}..{_viewport.Bottom:0}";
        }

        internal double SumItemHeightsForTest(IReadOnlyList<object?> items, int from, int toExclusive) =>
            SumItemHeights(items, from, toExclusive);

        internal (int Index, double Position) FindAnchorForTest(double viewportStartU) =>
            _heights.FindAnchor(Items, viewportStartU);

        internal int LastHeightScanForTest => _heights.LastScannedForTest;

        internal int ItemCount => Items.Count;

        internal int HeightCacheVersionForTest => _heights.Version;

        internal int HeightPrefixBuildsForTest => _heights.PrefixBuildsForTest;

        internal int HeightCacheCountForTest => _heights.Count;

        internal bool HasHeightForTest(object item) => _heights.Contains(item);

        internal void RecordHeightForTest(object item, double height) => _heights.Record(item, height);

        internal void PruneHeightCacheForTest(IReadOnlyList<object?> items, NotifyCollectionChangedAction action,
            System.Collections.IList? oldItems) => PruneHeightCache(items, action, oldItems);

        /// <summary>单测缝：注入已实现容器，验证高度缓存与快照版本复用，无需真实布局。</summary>
        internal void SetRealizedForTest(int firstIndex, IReadOnlyList<Control> elements, int? totalCount = null)
        {
            if (totalCount is { } total) _testTotalCount = total;
            _realizedElements ??= new();
            _realizedElements.ResetForReuse();
            for (var i = 0; i < elements.Count; i++)
                _realizedElements.Add(firstIndex + i, elements[i], i * 100, 100);
            _realizedVersion++;
        }

        /// <summary>单测缝：递增实现版本，模拟一次 Measure 后的快照失效。</summary>
        internal void BumpRealizedVersionForTest() => _realizedVersion++;

        // ── U-03：可访问性测试缝与受控播报 ──

        internal int TotalItemCount => _testTotalCount >= 0 ? _testTotalCount : Items.Count;

        internal string AutomationName()
        {
            var total = TotalItemCount;
            var first = FirstRealizedIndex;
            var last = LastRealizedIndex;
            if (total <= 0) return "Transcript";
            if (first < 0 || last < 0) return $"Transcript, {total} lines";
            return $"Transcript, lines {first + 1}–{last + 1} of {total}";
        }

        internal (int First, int Last, int Total) RealizedRangeForTest =>
            (FirstRealizedIndex, LastRealizedIndex, TotalItemCount);

        internal int FocusedIndexForTest => _focusedIndex;

        internal string LiveAnnouncementForTest => _announcedText;

        internal int RaiseCountForTest => _announceRaiseCount;

        /// <summary>U-03 单测缝：只驱动播报判定，不触碰排版与已实现容器。</summary>
        internal void NoteItemsChangedForTest(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e) =>
            NoteTranscriptChanged(items, e);

        /// <summary>U-03：回合封口时由宿主 / 单测触发一次受控播报。</summary>
        internal void NotifyTurnSealed()
        {
            if (_announcementText.Length == 0) _announcementText = BuildAnnouncementText(TotalItemCount);
            _quietDue = false;
            StopAnnounceTimer();
            RaiseAnnouncement(force: true);
        }

        internal void FlushQuietAnnouncementForTest()
        {
            _quietDue = false;
            RaiseAnnouncement();
        }

        internal void SelectRowForAutomation(TranscriptRow row)
        {
            if (SelectRowHandler is { } handler)
            {
                handler(row);
                return;
            }
            foreach (var (_, other, _) in RealizedRowSnapshot)
            {
                if (!ReferenceEquals(other, row)) other.IsSelected = false;
            }
            row.IsSelected = true;
        }

        private void NoteTranscriptChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
        {
            var roleKey = VisibleRoleKey(items);
            if (roleKey.Length == 0)
            {
                _quietDue = false;
                StopAnnounceTimer();
                return;
            }
            _announcementText = BuildAnnouncementText(items.Count);
            var addedUser = e.Action == NotifyCollectionChangedAction.Add &&
                            e.NewItems is not null && e.NewItems.OfType<UserRow>().Any();
            var roleChanged = _announcedRoleKey.Length > 0 &&
                              !string.Equals(roleKey, _announcedRoleKey, StringComparison.Ordinal);
            _announcedRoleKey = roleKey;
            if (addedUser || roleChanged)
            {
                // (a) 新 user 行标志上一回合封口 / (b) 可见行角色集合变化：立即受控播报一次。
                _quietDue = false;
                StopAnnounceTimer();
                RaiseAnnouncement();
                return;
            }
            // 流式追加：只更新内部计数与待播报文本，静默窗口到期才 raise（(c)）。
            _quietDue = true;
            ScheduleQuietTimer();
        }

        private string VisibleRoleKey(IReadOnlyList<object?> items)
        {
            var roles = new HashSet<string>(StringComparer.Ordinal);
            if (_realizedElements is not null)
            {
                foreach (var (_, row, _) in RealizedRowSnapshot) roles.Add(row.Role);
            }
            else
            {
                foreach (var item in items)
                {
                    if (item is TranscriptRow row) roles.Add(row.Role);
                }
            }
            if (roles.Count == 0) return "";
            var list = roles.ToList();
            list.Sort(StringComparer.Ordinal);
            return string.Join(",", list);
        }

        private string BuildAnnouncementText(int totalCount)
        {
            var first = FirstRealizedIndex;
            var last = LastRealizedIndex;
            var head = first >= 0 && last >= 0 && totalCount > 0
                ? $"Transcript, lines {first + 1}–{last + 1} of {totalCount}"
                : $"Transcript, {totalCount} lines";
            var roles = new List<string>();
            if (_realizedElements is not null)
            {
                foreach (var (_, row, _) in RealizedRowSnapshot)
                {
                    var label = TranscriptPanelAutomationPeer.RoleLabel(row.Role);
                    if (!roles.Contains(label)) roles.Add(label);
                }
            }
            var text = roles.Count > 0 ? head + "; contains: " + string.Join(", ", roles) : head;
            return text.Length > AnnounceMaxChars ? text[..AnnounceMaxChars] : text;
        }

        private void RaiseAnnouncement(bool force = false)
        {
            if (_announcementText.Length == 0) _announcementText = BuildAnnouncementText(TotalItemCount);
            if (!force && string.Equals(_announcementText, _announcedText, StringComparison.Ordinal)) return;
            var old = _announcedText;
            _announcedText = _announcementText;
            _announceRaiseCount++;
            ControlAutomationPeer.CreatePeerForElement(this)?.RaisePropertyChangedEvent(
                AutomationElementIdentifiers.ItemStatusProperty, old, _announcedText);
        }

        private void ScheduleQuietTimer()
        {
            if (_announceTimer is null)
            {
                _announceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AnnounceQuietMs) };
                _announceTimer.Tick += (_, _) =>
                {
                    _announceTimer!.Stop();
                    if (!_quietDue) return;
                    _quietDue = false;
                    RaiseAnnouncement();
                };
            }
            _announceTimer.Stop();
            _announceTimer.Start();
        }

        private void StopAnnounceTimer() => _announceTimer?.Stop();

        private MeasureViewport CalculateMeasureViewport(Orientation orientation, IReadOnlyList<object?> items)
        {
            Debug.Assert(_realizedElements is not null);

            // Use the extended viewport for calculations
            var viewport = _lastMeasuredExtendedViewport;

            // Get the viewport in the orientation direction.
            var viewportStart = orientation == Orientation.Horizontal ? viewport.X : viewport.Y;
            var viewportEnd = orientation == Orientation.Horizontal ? viewport.Right : viewport.Bottom;

            // Get or estimate the anchor element from which to start realization. If we are
            // scrolling to an element, use that as the anchor element. Otherwise, estimate the
            // anchor element based on the current viewport.
            int anchorIndex;
            double anchorU;

            if (_scrollToIndex >= 0 && _scrollToElement is not null)
            {
                anchorIndex = _scrollToIndex;
                anchorU = orientation == Orientation.Horizontal ? _scrollToElement.Bounds.Left : _scrollToElement.Bounds.Top;
            }
            else
            {
                GetOrEstimateAnchorElementForViewport(
                    viewportStart,
                    viewportEnd,
                    items.Count,
                    out anchorIndex,
                    out anchorU);
            }

            return new MeasureViewport
            {
                anchorIndex = anchorIndex,
                anchorU = anchorU,
                viewportUStart = viewportStart,
                viewportUEnd = viewportEnd,
            };
        }

        private Size CalculateDesiredSize(Orientation orientation, IReadOnlyList<object?> items, in MeasureViewport viewport)
        {
            // 逐行高度缓存就是 extent 的权威模型：直接累加全表行高。
            // 旧实现用 realizedEndU + 尾部估算，realized 区间的起点/终点带着上一拍的绝对位置，
            // 行高变化（高行收起）或实现区间平移时 extent 会反向漂移，滚动条和拖动落点随之跳动。
            // 列表被行窗口限制在几百行，每次布局累加一遍的成本可以忽略。
            var sizeU = SumItemHeights(items, 0, items.Count);
            if (Services.StartTrace.Enabled && Math.Abs(sizeU - _traceExtent) > 1)
            {
                var first = _realizedElements?.FirstIndex ?? -1;
                var before = first <= 0 ? 0.0 : SumItemHeights(items, 0, first);
                Services.StartTrace.Mark($"panel.extent {_traceExtent:0}->{sizeU:0} cached={_heights.Count} " +
                                          $"realized={first}..{_realizedElements?.LastIndex ?? -1} " +
                                          $"before={before:0} viewport={_viewport.Top:0}..{_viewport.Bottom:0}");
                TraceChangedRows(items);
                _traceExtent = sizeU;
            }
            var sizeV = viewport.measuredV;

            return orientation == Orientation.Horizontal ? new(sizeU, sizeV) : new(sizeV, sizeU);
        }

        /// <summary>行高模型两拍之间的逐行差（仅追踪态）：定位 extent 收缩来自哪一行、是缓存还是估算。</summary>
        private void TraceChangedRows(IReadOnlyList<object?> items)
        {
            var model = new double[items.Count];
            for (var i = 0; i < items.Count; i++)
                model[i] = HeightOf(items[i]);
            if (_traceRowModel is { } old && old.Length == model.Length)
            {
                for (var i = 0; i < model.Length; i++)
                {
                    if (Math.Abs(old[i] - model[i]) <= 1) continue;
                    var item = items[i];
                    var seq = item is TranscriptRow row ? $" seq={row.Seq}" : string.Empty;
                    var extra = item switch
                    {
                        ToolRow tool => $" kind=ToolRow fold={tool.FoldMode}",
                        ThoughtRow thought => $" kind=ThoughtRow fold={thought.FoldMode}",
                        _ => $" kind={item?.GetType().Name}",
                    };
                    Services.StartTrace.Mark($"panel.model idx={i}{seq} {old[i]:0}->{model[i]:0} " +
                                              $"cached={item is not null && _heights.Contains(item)}{extra}");
                }
            }
            else if (_traceRowModel is not null)
            {
                Services.StartTrace.Mark($"panel.model reset {_traceRowModel.Length}->{model.Length} rows");
            }
            _traceRowModel = model;
        }

        private Size EstimateDesiredSize(Orientation orientation, int itemCount)
        {
            if (_scrollToIndex >= 0 && _scrollToElement is not null)
            {
                // We have an element to scroll to, so we can estimate the desired size based on the
                // element's position and the remaining elements.
                var u = orientation == Orientation.Horizontal ?
                    _scrollToElement.Bounds.Right :
                    _scrollToElement.Bounds.Bottom;
                var sizeU = u + SumItemHeights(Items, _scrollToIndex + 1, itemCount);
                return orientation == Orientation.Horizontal ?
                    new(sizeU, DesiredSize.Height) :
                    new(DesiredSize.Width, sizeU);
            }

            return DesiredSize;
        }

        /// <summary>
        /// 旧行高模型写入的文档位置已经被新测量改写：等量挪动偏移，让视口上沿下的阅读锚点保持不动。
        /// 收缩在视口上方时这会把偏移往下减，而不是把读者留在原偏移从而看到内容整段上跳。
        /// </summary>
        private void CompensateViewportShift(double shift, int visibleIndex, int firstRealized, double firstOldU)
        {
            if (Math.Abs(shift) < 0.5) return;
            _scrollHost ??= this.FindAncestorOfType<ScrollViewer>();
            if (Services.StartTrace.Enabled)
                Services.StartTrace.Mark($"panel.compensate shift={shift:0} viewport={_viewport.Top:0} " +
                                          $"visible={visibleIndex} from={firstRealized}@{firstOldU:0} " +
                                          $"host={_scrollHost is not null}");
            TranscriptAutoScroll.CompensateContentShift(_scrollHost, shift);
        }

        private double HeightOf(object? item) => _heights.HeightOf(item);

        /// <summary>
        /// 未测量行的上界估算（「先算再估」）：行对象自己给出高度提示（会话行按正文长度折算、
        /// diff 行按单行等宽文本），未知类型退回默认值。真实测量会回写缓存；估算只影响 extent
        /// 与滚动条，让长正文行在实现瞬间不会突然把滚动条撑开。
        /// </summary>
        private static double EstimateHeight(object? item) => item switch
        {
            TranscriptRow row => row.EstimatedRowHeight,
            Coax.Desktop.Services.HunkRow hunk => hunk.EstimatedRowHeight,
            Coax.Desktop.Services.DiffLine line => line.EstimatedRowHeight,
            Coax.Desktop.Services.DiffSplitRow split => split.EstimatedRowHeight,
            _ => DefaultItemHeight,
        };

        private double SumItemHeights(IReadOnlyList<object?> items, int from, int toExclusive) =>
            _heights.Sum(items, from, toExclusive);

        /// <summary>测量后把已实现行的真实高度写回缓存（跨实现窗口保留，滚动来回不再漂移）。</summary>
        private void RememberMeasuredHeights(IReadOnlyList<object?> items)
        {
            if (_realizedElements is null)
                return;

            var first = _realizedElements.FirstIndex;

            for (var i = 0; i < _realizedElements.Count; ++i)
            {
                var index = first + i;

                if (index < 0 || index >= items.Count)
                    continue;

                var sizeU = _realizedElements.SizeU[i];

                if (double.IsNaN(sizeU) || sizeU <= 0 || _realizedElements.Elements[i] is null)
                    continue;

                if (items[index] is { } item)
                {
                    if (Services.StartTrace.Enabled && _heights.TryGet(item, out var oldHeight) &&
                        Math.Abs(oldHeight - sizeU) > 1)
                    {
                        var seq = item is TranscriptRow row ? $" seq={row.Seq}" : string.Empty;
                        Services.StartTrace.Mark($"panel.row idx={index}{seq} {oldHeight:0}->{sizeU:0} first={first}");
                    }
                    _heights.Record(item, sizeU);
                }
            }
        }

        /// <summary>
        /// 条目变化时修剪高度缓存：Replace / Remove 优先按 OldItems 删键，Move 不动键，
        /// 只有 Reset 或 Remove 缺 OldItems 时才整表 Prune；复用行保留实测高度。
        /// </summary>
        private void PruneHeightCache(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e) =>
            PruneHeightCache(items, e.Action, e.OldItems);

        private void PruneHeightCache(IReadOnlyList<object?> items, NotifyCollectionChangedAction action,
            System.Collections.IList? oldItems)
        {
            switch (action)
            {
                case NotifyCollectionChangedAction.Remove:
                case NotifyCollectionChangedAction.Replace:
                    if (oldItems is not null)
                    {
                        foreach (var item in oldItems)
                        {
                            if (item is not null)
                                _heights.Remove(item);
                        }
                        break;
                    }
                    _heights.Prune(items, threshold: 0);
                    break;

                case NotifyCollectionChangedAction.Move:
                    // 位置变化不改行键 / 高度；前缀失效由 NoteCollectionChanged 处理。
                    break;

                case NotifyCollectionChangedAction.Reset:
                    _heights.Prune(items, threshold: 0);
                    break;
            }
        }

        private void GetOrEstimateAnchorElementForViewport(
            double viewportStartU,
            double viewportEndU,
            int itemCount,
            out int index,
            out double position)
        {
            var items = Items;
            var horizontal = Orientation == Orientation.Horizontal;

            // We have no elements, or we're at the start of the viewport.
            if (itemCount <= 0 || Approx.IsZero(viewportStartU))
            {
                index = 0;
                position = 0;
                return;
            }

            var viewportEnd = horizontal ? _viewport.Right : _viewport.Bottom;

            if (!_hasReachedEnd && Approx.GreaterThanOrClose(
                viewportEnd,
                horizontal ? Bounds.Width : Bounds.Height))
            {
                index = itemCount - 1;
                position = viewportEnd - HeightOf(items[index]);
                return;
            }

            // Anchor 从逐行高度缓存的分块前缀和二分定位：与逐行累加同语义（首个使累计超过视口起点的行）。
            var anchor = _heights.FindAnchor(items, viewportStartU);
            index = anchor.Index;
            position = anchor.Position;
        }

        private double GetOrEstimateElementU(int index)
        {
            // Return the position of the existing element if realized.
            var u = _realizedElements?.GetElementU(index) ?? double.NaN;

            if (!double.IsNaN(u))
                return u;

            var items = Items;

            // If we have a valid StartU, accumulate the per-item height cache from the realized
            // range. Extrapolating with the realized average would let one very tall row (a tool
            // output) move every other row by hundreds of thousands of pixels.
            if (_realizedElements is { } realized && !double.IsNaN(realized.StartU))
            {
                var first = realized.FirstIndex;
                var last = realized.LastIndex;

                if (index < first)
                {
                    var before = SumItemHeights(items, Math.Max(0, index), Math.Min(first, items.Count));
                    return Math.Max(0, realized.StartU - before);
                }

                if (index > last)
                {
                    var realizedSpan = 0.0;

                    for (var i = 0; i < realized.SizeU.Count; ++i)
                    {
                        var sizeU = realized.SizeU[i];
                        realizedSpan += double.IsNaN(sizeU) ? DefaultItemHeight : sizeU;
                    }

                    var after = SumItemHeights(items, last + 1, Math.Min(index, items.Count));
                    return realized.StartU + realizedSpan + after;
                }

                return realized.StartU;
            }

            // No realized range at all: measure the height model from the origin.
            return SumItemHeights(items, 0, Math.Min(index, items.Count));
        }

        private void RealizeElements(
            IReadOnlyList<object?> items,
            Size availableSize,
            ref MeasureViewport viewport)
        {
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            Debug.Assert(_measureElements is not null);
            Debug.Assert(_realizedElements is not null);
            Debug.Assert(items.Count > 0);

            var index = viewport.anchorIndex;
            var horizontal = Orientation == Orientation.Horizontal;
            var u = viewport.anchorU;
            var viewportEnd = horizontal ? _viewport.Right : _viewport.Bottom;

            var anchorAtEnd = !_hasReachedEnd && index == items.Count - 1 &&
                !Approx.IsZero(viewport.viewportUStart) &&
                Approx.GreaterThanOrClose(viewportEnd, horizontal ? Bounds.Width : Bounds.Height);

            // Reset boundary flags
            _hasReachedStart = false;
            _hasReachedEnd = false;

            // If the anchor element is at the beginning of, or before, the start of the viewport
            // then we can recycle all elements before it.
            if (u <= viewport.anchorU)
                _realizedElements.RecycleElementsBefore(viewport.anchorIndex, _recycleElement);

            // Start at the anchor element and move forwards, realizing elements.
            do
            {
                _realizingIndex = index;
                var e = GetOrCreateElement(items, index);
                _realizingElement = e;

                e.Measure(availableSize);

                var sizeU = horizontal ? e.DesiredSize.Width : e.DesiredSize.Height;
                var sizeV = horizontal ? e.DesiredSize.Height : e.DesiredSize.Width;

                if (anchorAtEnd && index == viewport.anchorIndex)
                {
                    u = viewportEnd - sizeU;
                    viewport.anchorU = u;
                }

                _measureElements!.Add(index, e, u, sizeU);
                viewport.measuredV = Math.Max(viewport.measuredV, sizeV);

                u += sizeU;
                ++index;
                _realizingIndex = -1;
                _realizingElement = null;
            } while (u < viewport.viewportUEnd && index < items.Count);

            // Check if we reached the end of the collection
            _hasReachedEnd = index >= items.Count;

            // Store the last index and end U position for the desired size calculation.
            viewport.lastIndex = index - 1;
            viewport.realizedEndU = u;

            // We can now recycle elements after the last element.
            _realizedElements.RecycleElementsAfter(viewport.lastIndex, _recycleElement);

            // Next move backwards from the anchor element, realizing elements.
            index = viewport.anchorIndex - 1;
            u = viewport.anchorU;

            while (u > viewport.viewportUStart && index >= 0)
            {
                var e = GetOrCreateElement(items, index);

                e.Measure(availableSize);
                var sizeU = horizontal ? e.DesiredSize.Width : e.DesiredSize.Height;
                var sizeV = horizontal ? e.DesiredSize.Height : e.DesiredSize.Width;
                u -= sizeU;

                _measureElements!.Add(index, e, u, sizeU);
                viewport.measuredV = Math.Max(viewport.measuredV, sizeV);
                --index;
            }

            // Check if we reached the start of the collection
            _hasReachedStart = index < 0;

            // We can now recycle elements before the first element.
            _realizedElements.RecycleElementsBefore(index + 1, _recycleElement);
            UiAllocStats.NoteRealize(GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }

        private Control GetOrCreateElement(IReadOnlyList<object?> items, int index)
        {
            Debug.Assert(ItemContainerGenerator is not null);

            if ((GetRealizedElement(index) ??
                 GetRealizedElement(index, ref _focusedIndex, ref _focusedElement) ??
                 GetRealizedElement(index, ref _scrollToIndex, ref _scrollToElement)) is { } realized)
                return realized;

            var item = items[index];
            var generator = ItemContainerGenerator!;

            if (generator.NeedsContainer(item, index, out var recycleKey))
            {
                // ItemsControl 对所有非 Control 项返回同一个 DefaultRecycleKey，池子只有 2 个槽；
                // 行容器每建一次就是十几棵控件加整套样式对象，滚动时几乎每次实现都要重造。
                // 这里按行类型分池，配合 TranscriptRowHost 缓存子树，回收复用才真正省掉重建。
                recycleKey = item?.GetType() ?? recycleKey;
                return GetRecycledElement(item, index, recycleKey) ??
                       CreateElement(item, index, recycleKey);
            }
            else
            {
                return GetItemAsOwnContainer(item, index);
            }
        }

        private Control? GetRealizedElement(int index)
        {
            return _realizedElements?.GetElement(index);
        }

        private static Control? GetRealizedElement(
            int index,
            ref int specialIndex,
            ref Control? specialElement)
        {
            if (specialIndex == index)
            {
                Debug.Assert(specialElement is not null);

                var result = specialElement;
                specialIndex = -1;
                specialElement = null;
                return result;
            }

            return null;
        }

        private Control GetItemAsOwnContainer(object? item, int index)
        {
            Debug.Assert(ItemContainerGenerator is not null);

            var controlItem = (Control)item!;
            var generator = ItemContainerGenerator!;

            if (!controlItem.IsSet(RecycleKeyProperty))
            {
                generator.PrepareItemContainer(controlItem, controlItem, index);
                AddInternalChild(controlItem);
                controlItem.SetValue(RecycleKeyProperty, s_itemIsItsOwnContainer);
                generator.ItemContainerPrepared(controlItem, item, index);
            }

            controlItem.SetCurrentValue(Visual.IsVisibleProperty, true);
            return controlItem;
        }

        private Control? GetRecycledElement(object? item, int index, object? recycleKey)
        {
            Debug.Assert(ItemContainerGenerator is not null);

            if (recycleKey is null)
                return null;

            var generator = ItemContainerGenerator!;

            if (_recyclePool?.TryGetValue(recycleKey, out var recyclePool) == true && recyclePool.Count > 0)
            {
                var recycled = recyclePool.Pop();
                recycled.SetCurrentValue(Visual.IsVisibleProperty, true);
                generator.PrepareItemContainer(recycled, item, index);
                AddInternalChild(recycled);
                generator.ItemContainerPrepared(recycled, item, index);
                return recycled;
            }

            return null;
        }

        private Control CreateElement(object? item, int index, object? recycleKey)
        {
            Debug.Assert(ItemContainerGenerator is not null);

            var generator = ItemContainerGenerator!;
            var container = generator.CreateContainer(item, index, recycleKey);

            container.SetValue(RecycleKeyProperty, recycleKey);
            generator.PrepareItemContainer(container, item, index);
            AddInternalChild(container);
            generator.ItemContainerPrepared(container, item, index);

            return container;
        }

        private void RecycleElement(Control element, int index)
        {
            Debug.Assert(ItemsControl is not null);
            Debug.Assert(ItemContainerGenerator is not null);

            _scrollAnchorProvider?.UnregisterAnchorCandidate(element);

            var recycleKey = element.GetValue(RecycleKeyProperty);

            if (recycleKey is null)
            {
                ItemContainerGenerator!.ClearItemContainer(element);
                RemoveInternalChild(element);
            }
            else if (recycleKey == s_itemIsItsOwnContainer)
            {
                element.SetCurrentValue(Visual.IsVisibleProperty, false);
            }
            else if (KeyboardNavigation.GetTabOnceActiveElement(ItemsControl) == element)
            {
                _focusedElement = element;
                _focusedIndex = index;
            }
            else
            {
                ItemContainerGenerator!.ClearItemContainer(element);
                if (!PushToRecyclePool(recycleKey, element) && element is TranscriptRowHost host) host.Release();
                element.SetCurrentValue(Visual.IsVisibleProperty, false);
                RemoveInternalChild(element);
            }
        }

        private void RecycleElementOnItemRemoved(Control element)
        {
            Debug.Assert(ItemContainerGenerator is not null);

            _scrollAnchorProvider?.UnregisterAnchorCandidate(element);

            var recycleKey = element.GetValue(RecycleKeyProperty);

            if (recycleKey is null)
            {
                ItemContainerGenerator!.ClearItemContainer(element);
                RemoveInternalChild(element);
            }
            else if (recycleKey == s_itemIsItsOwnContainer)
            {
                RemoveInternalChild(element);
            }
            else
            {
                ItemContainerGenerator!.ClearItemContainer(element);
                if (!PushToRecyclePool(recycleKey, element) && element is TranscriptRowHost host) host.Release();
                element.SetCurrentValue(Visual.IsVisibleProperty, false);
                RemoveInternalChild(element);
            }
        }

        private void RecycleFocusedElement()
        {
            if (_focusedElement != null)
            {
                RecycleElementOnItemRemoved(_focusedElement);
            }
            _focusedElement = null;
            _focusedIndex = -1;
        }

        private void RecycleScrollToElement()
        {
            if (_scrollToElement != null)
            {
                RecycleElementOnItemRemoved(_scrollToElement);
            }
            _scrollToElement = null;
            _scrollToIndex = -1;
        }

        private bool PushToRecyclePool(object recycleKey, Control element)
        {
            _recyclePool ??= new();

            if (!_recyclePool.TryGetValue(recycleKey, out var pool))
            {
                pool = new();
                _recyclePool.Add(recycleKey, pool);
            }

            // 每类行容器留一屏多的备用：覆盖一次反向滚动，多余的容器不入池。
            // 调用方在入池失败时会释放子树，避免退役行控件树随组合视觉滞留。
            if (pool.Count >= RecyclePoolPerKey) return false;
            pool.Push(element);
            return true;
        }

        private void UpdateElementIndex(Control element, int oldIndex, int newIndex)
        {
            Debug.Assert(ItemContainerGenerator is not null);

            ItemContainerGenerator.ItemContainerIndexChanged(element, oldIndex, newIndex);
        }

        private Rect CalculateExtendedViewport(bool vertical, double viewportSize, double bufferSize)
        {

            var extendedViewportStart = vertical ?
                Math.Max(0, _viewport.Top - bufferSize) :
                Math.Max(0, _viewport.Left - bufferSize);

            var extendedViewportEnd = vertical ?
                Math.Min(Bounds.Height, _viewport.Bottom + bufferSize) :
                Math.Min(Bounds.Width, _viewport.Right + bufferSize);

            // If we are at the start of the list, append 2 * CacheLength additional items
            // If we are at the end of the list, prepend 2 * CacheLength additional items
            // - this way we always maintain "2 * CacheLength * element" items.
            if (vertical)
            {
                var spaceAbove = _viewport.Top - bufferSize;
                var spaceBelow = Bounds.Height - (_viewport.Bottom + bufferSize);

                if (spaceAbove < 0 && spaceBelow >= 0)
                    extendedViewportEnd = Math.Min(Bounds.Height, extendedViewportEnd + Math.Abs(spaceAbove));
                if (spaceAbove >= 0 && spaceBelow < 0)
                    extendedViewportStart = Math.Max(0, extendedViewportStart - Math.Abs(spaceBelow));
            }
            else
            {
                var spaceLeft = _viewport.Left - bufferSize;
                var spaceRight = Bounds.Width - (_viewport.Right + bufferSize);

                if (spaceLeft < 0 && spaceRight >= 0)
                    extendedViewportEnd = Math.Min(Bounds.Width, extendedViewportEnd + Math.Abs(spaceLeft));
                if (spaceLeft >= 0 && spaceRight < 0)
                    extendedViewportStart = Math.Max(0, extendedViewportStart - Math.Abs(spaceRight));
            }

            if (vertical)
            {
                return new Rect(
                    _viewport.X,
                    extendedViewportStart,
                    _viewport.Width,
                    extendedViewportEnd - extendedViewportStart);
            }
            else
            {
                return new Rect(
                    extendedViewportStart,
                    _viewport.Y,
                    extendedViewportEnd - extendedViewportStart,
                    _viewport.Height);
            }
        }

        private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
        {
            var vertical = Orientation == Orientation.Vertical;
            var oldViewportStart = vertical ? _viewport.Top : _viewport.Left;
            var oldViewportEnd = vertical ? _viewport.Bottom : _viewport.Right;
            var oldExtendedViewportStart = vertical ? _lastMeasuredExtendedViewport.Top : _lastMeasuredExtendedViewport.Left;
            var oldExtendedViewportEnd = vertical ? _lastMeasuredExtendedViewport.Bottom : _lastMeasuredExtendedViewport.Right;

            // 隐藏桌面 / 合成器瞬时给出空视口时保持上一帧视口：整表按原点重排会让
            // extent 先塌一截、滚动被夹到底部，正是「往上翻却跳回下方」的来源之一。
            if (e.EffectiveViewport.Width <= 0 || e.EffectiveViewport.Height <= 0)
            {
                if (_viewport.Width > 0 && _viewport.Height > 0)
                {
                    if (Services.StartTrace.Enabled)
                        Services.StartTrace.Mark($"panel.viewport.ignore empty keep={_viewport.Top:0}..{_viewport.Bottom:0}");
                    return;
                }
            }

            // Update current viewport
            _viewport = e.EffectiveViewport.Intersect(new(Bounds.Size));
            _isWaitingForViewportUpdate = false;

            // Calculate buffer sizes based on viewport dimensions
            var viewportSize = vertical ? _viewport.Height : _viewport.Width;
            var bufferSize = viewportSize * _bufferFactor;

            var extendedViewPort = CalculateExtendedViewport(vertical, viewportSize, bufferSize);

            // Determine if we need a new measure
            var newViewportStart = vertical ? _viewport.Top : _viewport.Left;
            var newViewportEnd = vertical ? _viewport.Bottom : _viewport.Right;
            var newExtendedViewportStart = vertical ? extendedViewPort.Top : extendedViewPort.Left;
            var newExtendedViewportEnd = vertical ? extendedViewPort.Bottom : extendedViewPort.Right;

            var needsMeasure = false;

            // Case 1: Viewport has changed significantly
            if (!Approx.AreClose(oldViewportStart, newViewportStart) ||
                !Approx.AreClose(oldViewportEnd, newViewportEnd))
            {
                // Case 1a: The new viewport exceeds the old extended viewport
                if (newViewportStart < oldExtendedViewportStart ||
                    newViewportEnd > oldExtendedViewportEnd)
                {
                    needsMeasure = true;
                }
                // Case 1b: The extended viewport has changed significantly
                else if (!Approx.AreClose(oldExtendedViewportStart, newExtendedViewportStart) ||
                         !Approx.AreClose(oldExtendedViewportEnd, newExtendedViewportEnd))
                {
                    // Check if we're about to scroll into an area where we don't have realized elements
                    // This would be the case if we're near the edge of our current extended viewport
                    var nearingEdge = false;

                    if (_realizedElements != null)
                    {
                        var firstRealizedElementU = _realizedElements.StartU;
                        var lastRealizedElementU = _realizedElements.StartU;

                        for (var i = 0; i < _realizedElements.Count; i++)
                        {
                            lastRealizedElementU += _realizedElements.SizeU[i];
                        }

                        // If scrolling up/left and nearing the top/left edge of realized elements
                        if (newViewportStart < oldViewportStart &&
                            newViewportStart - newExtendedViewportStart < bufferSize)
                        {
                            // Edge case: We're at item 0 with excess measurement space.
                            // Skip re-measuring since we're at the list start and it won't change the result.
                            // This prevents redundant Measure-Arrange cycles when at list beginning.
                            nearingEdge = !_hasReachedStart;
                        }

                        // If scrolling down/right and nearing the bottom/right edge of realized elements
                        if (newViewportEnd > oldViewportEnd &&
                            newExtendedViewportEnd - newViewportEnd < bufferSize)
                        {
                            // Edge case: We're at the last item with excess measurement space.
                            // Skip re-measuring since we're at the list end and it won't change the result.
                            // This prevents redundant Measure-Arrange cycles when at list beginning.
                            nearingEdge = !_hasReachedEnd;
                        }
                    }
                    else
                    {
                        nearingEdge = true;
                    }

                    needsMeasure = nearingEdge;
                }
            }

            // Supplementary check: detect viewport growth after a previous shrink.
            // The main comparison (Cases 1a/1b) uses _extendedViewport which only updates
            // on measure. When the viewport shrinks (e.g. ComboBox popup during filtering),
            // _extendedViewport stays stale-large, masking subsequent growth. Compare against
            // _lastKnownExtendedViewport (always updated) to catch this case.
            if (!needsMeasure)
            {
                var lastKnownStart = vertical ? _lastKnownExtendedViewport.Top : _lastKnownExtendedViewport.Left;
                var lastKnownEnd = vertical ? _lastKnownExtendedViewport.Bottom : _lastKnownExtendedViewport.Right;
                if (newViewportStart < lastKnownStart || newViewportEnd > lastKnownEnd)
                {
                    needsMeasure = true;
                }
            }

            _lastKnownExtendedViewport = extendedViewPort;

            // U-03：滚动 / 视口变化重新起算静默窗口，停止滚动 1.5 s 后再播报。
            if (_quietDue) ScheduleQuietTimer();

            if (needsMeasure)
            {
                // Only update the measure viewport when triggering a measure. This keeps the
                // wider realization range available for externally-triggered measures (e.g. from
                // OnItemsChanged), ensuring enough items are realized.
                _lastMeasuredExtendedViewport = extendedViewPort;
                InvalidateMeasure();
            }
        }

        private void OnItemsControlPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (_focusedElement is not null &&
                e.Property == KeyboardNavigation.TabOnceActiveElementProperty &&
                e.GetOldValue<IInputElement?>() == _focusedElement)
            {
                // TabOnceActiveElement has moved away from _focusedElement so we can recycle it.
                RecycleElement(_focusedElement, _focusedIndex);
                _focusedElement = null;
                _focusedIndex = -1;
            }
        }

        private void OnCacheLengthChanged(AvaloniaPropertyChangedEventArgs e)
        {
            var newValue = e.GetNewValue<double>();
            _bufferFactor = newValue;

            // Force a recalculation of the extended viewport on the next layout pass
            InvalidateMeasure();
        }

        /// <summary>WPF 风格的双精度近似比较（Avalonia 的 MathUtilities 为内部类型，此处等价实现）。</summary>
        private static class Approx
        {
            public static bool IsZero(double value) => Math.Abs(value) < 10.0 * double.Epsilon;

            public static bool AreClose(double value1, double value2)
            {
                if (value1 == value2)
                    return true;

                var epsilon = ((Math.Abs(value1) + Math.Abs(value2)) + 10.0) * double.Epsilon;
                return Math.Abs(value1 - value2) < epsilon;
            }

            public static bool GreaterThanOrClose(double value1, double value2) =>
                value1 > value2 || AreClose(value1, value2);
        }

        private struct MeasureViewport
        {
            public int anchorIndex;
            public double anchorU;
            public double viewportUStart;
            public double viewportUEnd;
            public double measuredV;
            public double realizedEndU;
            public int lastIndex;
        }
    }
}
