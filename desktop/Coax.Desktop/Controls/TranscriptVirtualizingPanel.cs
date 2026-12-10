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
        private readonly Action<Control, int, int> _updateElementIndex;
        private int _scrollToIndex = -1;
        private Control? _scrollToElement;
        private bool _isInLayout;
        private bool _isWaitingForViewportUpdate;
        private double _lastEstimatedElementSizeU = 25;
        private double _traceExtent;
        private double[]? _traceRowModel;
        private ScrollViewer? _scrollHost;
        private TranscriptRealizedStackElements? _measureElements;
        private TranscriptRealizedStackElements? _realizedElements;
        private IScrollAnchorProvider? _scrollAnchorProvider;
        private Rect _viewport;
        private Dictionary<object, Stack<Control>>? _recyclePool;
        private Control? _focusedElement;
        private int _focusedIndex = -1;
        private Control? _realizingElement;
        private int _realizingIndex = -1;
        private double _bufferFactor;

        private bool _hasReachedStart = false;
        private bool _hasReachedEnd = false;
        private Rect _lastMeasuredExtendedViewport;
        private Rect _lastKnownExtendedViewport;

        // ── 逐行高度缓存 ──
        // 会话流行高从二十几像素到几十万像素（展开的工具输出），已实现行的高斯平均外推会
        // 放大到几十倍，并把上一次实现过的超高行均值一直留在 _lastEstimatedElementSizeU 里。
        // 这里按行对象累积真实高度：已测量的行用精确值，未测量的行用 DefaultItemHeight。
        private const double DefaultItemHeight = 96;

        /// <summary>折叠行的实际高度（单行标题栏）；未测量时按它估算，避免几千像素的上界被实测一次性收回。</summary>
        private const double FoldedItemHeight = 27;
        private readonly Dictionary<object, double> _heights = new(ReferenceEqualityComparer.Instance);

        // ── 换页恢复 ──
        // SetProcessWorkingSetSize(-1,-1) 后第一次布局会一次性回填近八千次缺页（实测 28.3 s 首帧）。
        // 换页后几帧把可用视口按 35% → 60% → 85% → 100% 渐进扩大，缺页摊到多帧，首帧不再等全部回填。
        private double _pageRecoverProgress = 1;
        private long _pageRecoverSeenAt;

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

            // 换页后渐进回填：每次 Measure 把可用视口扩大一档，排下一帧继续。
            var pageRecoverAt = MemoryGuard.PageRecoverAtTicks;
            if (pageRecoverAt != _pageRecoverSeenAt)
            {
                _pageRecoverSeenAt = pageRecoverAt;
                _pageRecoverProgress = 0.35;
            }
            else if (_pageRecoverProgress < 1)
            {
                _pageRecoverProgress = Math.Min(1, _pageRecoverProgress + 0.25);
            }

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

                // We need to set the lastEstimatedElementSizeU before calling CalculateDesiredSize()
                _ = EstimateElementSizeU();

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

                // If the viewport is disjunct then we can recycle everything.
                if (viewport.viewportIsDisjunct)
                    _realizedElements.RecycleAllElements(_recycleElement);

                // Do the measure, creating/recycling elements as necessary to fill the viewport. Don't
                // write to _realizedElements yet, only _measureElements.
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

                return CalculateDesiredSize(orientation, items, viewport);
            }
            finally
            {
                _isInLayout = false;
                // 渐进回填还没到满视口：排下一帧继续扩大，避免一次性回填全部缺页。
                if (_pageRecoverProgress < 1)
                    Dispatcher.UIThread.Post(InvalidateMeasure, DispatcherPriority.Render);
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
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _scrollAnchorProvider = null;
        }

        protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
        {
            InvalidateMeasure();

            // Always update special elements
            UpdateSpecialElementsOnItemsChanged(e);
            PruneHeightCache(items, e);

            if (_realizedElements is null)
                return;

            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    _realizedElements.ItemsInserted(e.NewStartingIndex, e.NewItems!.Count, _updateElementIndex);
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

        private MeasureViewport CalculateMeasureViewport(Orientation orientation, IReadOnlyList<object?> items)
        {
            Debug.Assert(_realizedElements is not null);

            // Use the extended viewport for calculations
            var viewport = _lastMeasuredExtendedViewport;

            // Get the viewport in the orientation direction.
            var viewportStart = orientation == Orientation.Horizontal ? viewport.X : viewport.Y;
            var viewportEnd = orientation == Orientation.Horizontal ? viewport.Right : viewport.Bottom;
            if (_pageRecoverProgress < 1)
                viewportEnd = viewportStart + (viewportEnd - viewportStart) * _pageRecoverProgress;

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

            // Check if the anchor element is not within the currently realized elements.
            var disjunct = anchorIndex < _realizedElements.FirstIndex ||
                anchorIndex > _realizedElements.LastIndex;

            return new MeasureViewport
            {
                anchorIndex = anchorIndex,
                anchorU = anchorU,
                viewportUStart = viewportStart,
                viewportUEnd = viewportEnd,
                viewportIsDisjunct = disjunct,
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
                                              $"cached={item is not null && _heights.ContainsKey(item)}{extra}");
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

        /// <summary>行在主轴上的高度：已测量过就用真实值，否则用默认估值。</summary>
        private double HeightOf(object? item)
        {
            if (item is not null && _heights.TryGetValue(item, out var height) && height > 0)
                return height;

            return EstimateHeight(item);
        }

        /// <summary>
        /// 未测量行的上界估算（「先算再估」）：按正文长度折算视觉行，不再一律按 96px。
        /// 真实测量会回写 <see cref="_heights"/>；估算只影响 extent 与滚动条，
        /// 让长正文行在实现瞬间不会突然把滚动条撑开。
        /// </summary>
        private static double EstimateHeight(object? item)
        {
            if (item is TranscriptRow row)
            {
                // 折叠行只渲染一行标题。按全文长度估算会给出几千像素的上界，实测回填时整行收缩，
                // 把视口上方的内容一次性抬走——慢速上翻时的回弹大半来自这批「估 4000、量出 27」。
                var folded = row switch
                {
                    ToolRow tool => tool.FoldMode == Coax.Acp.FoldMode.Collapsed,
                    ThoughtRow thought => thought.FoldMode == Coax.Acp.FoldMode.Collapsed,
                    ToolBatchRow batch => !batch.IsOpen,
                    _ => false,
                };
                if (folded)
                    return FoldedItemHeight;

                var chars = row.EstimatedChars;
                if (chars > 0)
                {
                    // 会话内容列约 60 字符宽，13px 正文行高约 20px，行内边距合计约 40px。
                    var lines = (chars + 59) / 60;
                    return Math.Min(4000, 40 + lines * 20.0);
                }
            }
            return DefaultItemHeight;
        }

        private double SumItemHeights(IReadOnlyList<object?> items, int from, int toExclusive)
        {
            var total = 0.0;
            var start = Math.Max(0, from);
            var end = Math.Min(toExclusive, items.Count);

            for (var i = start; i < end; ++i)
                total += HeightOf(items[i]);

            return total;
        }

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
                    if (Services.StartTrace.Enabled && _heights.TryGetValue(item, out var oldHeight) &&
                        Math.Abs(oldHeight - sizeU) > 1)
                    {
                        var seq = item is TranscriptRow row ? $" seq={row.Seq}" : string.Empty;
                        Services.StartTrace.Mark($"panel.row idx={index}{seq} {oldHeight:0}->{sizeU:0} first={first}");
                    }
                    _heights[item] = sizeU;
                }
            }
        }

        /// <summary>
        /// 条目移除时修剪高度缓存。Reset（整表重建）刻意保留缓存：会话流整体重建时行对象多数复用，
        /// 清空会让 extent 先塌到默认估值再涨回来，正是要消掉的跳变；只在缓存明显超出列表规模时剪一次。
        /// </summary>
        private void PruneHeightCache(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Remove:
                case NotifyCollectionChangedAction.Replace:
                    if (e.OldItems is { } oldItems)
                    {
                        foreach (var item in oldItems)
                        {
                            if (item is not null)
                                _heights.Remove(item);
                        }
                    }
                    break;

                case NotifyCollectionChangedAction.Reset:
                    if (_heights.Count > 4096)
                        PruneStaleHeights(items);
                    break;
            }
        }

        private void PruneStaleHeights(IReadOnlyList<object?> items)
        {
            var live = new HashSet<object>(ReferenceEqualityComparer.Instance);

            foreach (var item in items)
            {
                if (item is not null)
                    live.Add(item);
            }

            var stale = new List<object>();

            foreach (var key in _heights.Keys)
            {
                if (!live.Contains(key))
                    stale.Add(key);
            }

            foreach (var key in stale)
                _heights.Remove(key);
        }

        /// <summary>旧版 Take/Recycle 快速路径：保留一份「已实现行均值」，只给无缓存数据的兜底路径用。</summary>
        private double EstimateElementSizeU()
        {
            if (_realizedElements is null)
                return _lastEstimatedElementSizeU;

            var orientation = Orientation;
            var total = 0.0;
            var divisor = 0.0;

            // Average the desired size of the realized, measured elements.
            foreach (var element in _realizedElements.Elements)
            {
                if (element is null || !element.IsMeasureValid)
                    continue;
                var sizeU = orientation == Orientation.Horizontal ?
                    element.DesiredSize.Width :
                    element.DesiredSize.Height;
                total += sizeU;
                ++divisor;
            }

            // Check we have enough information on which to base our estimate.
            if (divisor == 0 || total == 0)
                return _lastEstimatedElementSizeU;

            // Store and return the estimate.
            return _lastEstimatedElementSizeU = total / divisor;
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

            // Anchor 一律从逐行高度缓存从头累加：已测量行用实测高度，未测量行用估算。
            // 旧实现用 _realizedElements.StartU + DesiredSize 沿实现区间走，这份「排列位置」与
            // 高度模型会长期分叉：行在实现窗口外换了内容后，缓存已经更新，StartU 仍带着上一次
            // 排列的绝对位置；一旦该行重新实现并重排，位置整段跳变（慢滚里观测到的 553/663 px
            // 就是旧排列位置向模型位置一次性对齐的那一段）。列表已被行窗口限制在数百行，
            // 每次从原点累加与 CalculateDesiredSize 的全表累加同量级。
            var positionU = 0.0;
            var startIndex = 0;

            while (startIndex < itemCount - 1)
            {
                var next = positionU + HeightOf(items[startIndex]);
                if (next > viewportStartU)
                    break;
                positionU = next;
                ++startIndex;
            }

            index = startIndex;
            position = positionU;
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
                    var before = 0.0;
                    for (var i = Math.Max(0, index); i < first && i < items.Count; ++i)
                        before += HeightOf(items[i]);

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

                    var after = 0.0;
                    for (var i = last + 1; i < index && i < items.Count; ++i)
                        after += HeightOf(items[i]);

                    return realized.StartU + realizedSpan + after;
                }

                return realized.StartU;
            }

            // No realized range at all: measure the height model from the origin.
            var total = 0.0;
            for (var i = 0; i < index && i < items.Count; ++i)
                total += HeightOf(items[i]);

            return total;
        }

        private void RealizeElements(
            IReadOnlyList<object?> items,
            Size availableSize,
            ref MeasureViewport viewport)
        {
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
                PushToRecyclePool(recycleKey, element);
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
                PushToRecyclePool(recycleKey, element);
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

        private void PushToRecyclePool(object recycleKey, Control element)
        {
            _recyclePool ??= new();

            if (!_recyclePool.TryGetValue(recycleKey, out var pool))
            {
                pool = new();
                _recyclePool.Add(recycleKey, pool);
            }

            pool.Push(element);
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
            public bool viewportIsDisjunct;
        }
    }
}
