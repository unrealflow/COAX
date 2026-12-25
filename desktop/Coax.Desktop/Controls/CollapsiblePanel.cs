using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;

namespace Coax.Desktop.Controls;

/// <summary>
/// 列表条目下方展开的编辑区（TODO / 自动化 / 通知渠道共用）。
/// 第一次展开时才按 <see cref="DeferredTemplate"/> 构建子树：没有进入编辑态的条目
/// 不创建表单控件。展开 / 收起按内容实际高度做高度过渡，收起结束后退出可视树，
/// 折叠态不占布局、不参与 Tab；动效关闭（<see cref="MotionPolicy"/>）时直接落终态。
/// </summary>
public sealed class CollapsiblePanel : Decorator
{
    /// <summary>与 CoaxMotionBase（0:0:0.16）一致。</summary>
    /// <summary>与 CoaxMotionBase（0:0:0.16）一致。</summary>
    private static readonly TimeSpan Motion = TimeSpan.FromMilliseconds(160);

    /// <summary>过渡收尾的余量：按墙钟等待，不等过渡实例回调，留几毫秒避免切除终帧。</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(30);

    private static readonly SplineEasing Ease = new(0.16, 1, 0.3, 1);

    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<CollapsiblePanel, bool>(nameof(IsExpanded));

    public static readonly StyledProperty<IDataTemplate?> DeferredTemplateProperty =
        AvaloniaProperty.Register<CollapsiblePanel, IDataTemplate?>(nameof(DeferredTemplate));

    public static readonly StyledProperty<object?> ContentContextProperty =
        AvaloniaProperty.Register<CollapsiblePanel, object?>(nameof(ContentContext));

    private bool _realized;

    /// <summary>每次展开 / 收起自增：被新请求抢占的旧任务不再写回状态。</summary>
    private int _version;

    static CollapsiblePanel()
    {
        IsExpandedProperty.Changed.AddClassHandler<CollapsiblePanel>(
            static (panel, args) => panel.OnExpandedChanged(args.GetNewValue<bool>()));
        // 绑定顺序不保证：模板晚于 IsExpanded 到达时补一次展开。
        DeferredTemplateProperty.Changed.AddClassHandler<CollapsiblePanel>(
            static (panel, _) => panel.OnTemplateChanged());
        ContentContextProperty.Changed.AddClassHandler<CollapsiblePanel>(
            static (panel, args) => panel.OnContentContextChanged(args.GetNewValue<object?>()));
    }

    public CollapsiblePanel()
    {
        ClipToBounds = true;
        IsVisible = false;
        Height = 0;
        Opacity = 0;
    }

    /// <summary>展开 / 收起，由条目行的编辑状态绑定驱动。</summary>
    public bool IsExpanded
    {
        get => GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    /// <summary>编辑器模板：首次展开时构建一次，之后随行复用。</summary>
    public IDataTemplate? DeferredTemplate
    {
        get => GetValue(DeferredTemplateProperty);
        set => SetValue(DeferredTemplateProperty, value);
    }

    /// <summary>
    /// 模板内容的数据上下文。行模板的 DataContext 是行 VM，而编辑器要绑页面上的草稿字段与命令，
    /// 所以内容上下文单独传入；未设置时本控件不展开（等绑定到达）。
    /// 由构造直接注入，内容里不写 <c>$parent</c> 查找：模板在挂树前构建，祖先查找会落空。
    /// </summary>
    public object? ContentContext
    {
        get => GetValue(ContentContextProperty);
        set => SetValue(ContentContextProperty, value);
    }

    /// <summary>模板内容是否已构建（供探针读取）。</summary>
    public bool IsRealized => _realized;

    private void OnExpandedChanged(bool expanded)
    {
        if (!expanded)
        {
            _ = ApplyAsync(expanded: false);
            return;
        }
        // 内容上下文没来先不展开：占位不撑高，等 OnContentContextChanged 补一次。
        if (ContentContext is null) return;
        Realize();
        _ = ApplyAsync(expanded: true);
    }

    private void OnTemplateChanged()
    {
        if (!IsExpanded || ContentContext is null) return;
        Realize();
        _ = ApplyAsync(expanded: true);
    }

    private void Realize()
    {
        if (_realized || DeferredTemplate is not { } template) return;
        // ContentContext 没到就等：行刷新时 IsEditing 先于绑定为 true，
        // 此时按行 VM 构建会让表单（页面草稿字段 / 命令）全部静默失效。
        if (ContentContext is not { } context) return;
        if (template.Build(context) is not { } built) return;
        // DataTemplate.Build 不落 DataContext（正常由宿主继承），这里显式注入，
        // 内容在挂树前就绑到页面 VM，不再依赖 $parent 祖先查找。
        built.DataContext = context;
        _realized = true;
        Child = built;
    }

    /// <summary>内容上下文晚到（行刷新时先置 IsEditing，绑定后到）：补构建 / 补展开 / 改挂。</summary>
    private void OnContentContextChanged(object? context)
    {
        if (context is null) return;
        if (!_realized)
        {
            if (!IsExpanded) return;
            Realize();
            _ = ApplyAsync(expanded: true);
            return;
        }
        if (Child is not { } child) return;
        if (ReferenceEquals(child.DataContext, context)) return;
        child.DataContext = context;
    }

    private async Task ApplyAsync(bool expanded)
    {
        var version = ++_version;
        if (expanded) await ExpandAsync(version);
        else await CollapseAsync(version);
    }

    private Task ExpandAsync(int version, int attempt = 0)
    {
        // 起播前先解掉过渡：NaN（自动高度）→ 0 这一步要立即生效，只有 0 → 自然高度走动画。
        Transitions = null;
        Height = 0;
        Opacity = 0;
        IsVisible = true;

        if (!MotionPolicy.Enabled)
        {
            Height = double.NaN;
            Opacity = 1;
            return Task.CompletedTask;
        }

        if (!this.IsAttachedToVisualTree())
        {
            // 新建条目时 IsEditing 先于行挂树置位：此刻无处可滚、也量不出高度，等一拍。
            if (attempt < 3)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (version == _version) _ = ExpandAsync(version, attempt + 1);
                }, DispatcherPriority.Loaded);
                return Task.CompletedTask;
            }
            Height = double.NaN;
            Opacity = 1;
            return Task.CompletedTask;
        }

        var natural = MeasureNatural();
        if (natural <= 1)
        {
            // 行刚插入 / 刚重建时还没有布局宽度，量不出自然高度；此时落终态会变成
            // 无动画展开且不滚动（新建条目的编辑区留在视口外）。等一拍再量。
            if (attempt < 3)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (version == _version) _ = ExpandAsync(version, attempt + 1);
                }, DispatcherPriority.Loaded);
                return Task.CompletedTask;
            }
            Height = double.NaN;
            Opacity = 1;
            return Task.CompletedTask;
        }

        Transitions = MakeTransitions();
        Height = natural;
        Opacity = 1;
        return FinishAsync(version, expanded: true);
    }

    private Task CollapseAsync(int version)
    {
        // 先读当前布局高度：进行中的展开过渡被取消后，以最后渲染的高度为收起起点。
        var current = Bounds.Height;
        Transitions = null;
        if (!IsVisible)
        {
            Height = 0;
            Opacity = 0;
            return Task.CompletedTask;
        }

        if (!MotionPolicy.Enabled || !this.IsAttachedToVisualTree() || current <= 1)
        {
            Height = 0;
            Opacity = 0;
            ClearFocusInside();
            IsVisible = false;
            return Task.CompletedTask;
        }

        Height = current;
        Transitions = MakeTransitions();
        Height = 0;
        Opacity = 0;
        return FinishAsync(version, expanded: false);
    }

    private async Task FinishAsync(int version, bool expanded)
    {
        await Task.Delay(Motion + Settle);
        if (version != _version) return;
        Transitions = null;
        if (expanded)
        {
            // 交还自动高度：展开后错误文案等变化不再被测量的旧高度裁掉。
            Height = double.NaN;
            Opacity = 1;
            // 这一帧的 Bounds 还是展开前的值，等一轮布局再滚；
            // 目标是整行（条目头 + 编辑区），只对准本面板会把条目头滚出视口。
            // 新建的行在末尾：ScrollViewer 的 Extent 要多等一拍才把新高度算进去，
            // 否则 BringIntoView 会被旧的滚动上限夹住，所以再挂一次 LayoutUpdated。
            void Align()
            {
                if (version != _version) return;
                (this.GetVisualParent<Control>() ?? this).BringIntoView();
            }
            void OnLayout(object? sender, EventArgs e)
            {
                LayoutUpdated -= OnLayout;
                Align();
            }
            LayoutUpdated += OnLayout;
            Dispatcher.UIThread.Post(Align, DispatcherPriority.Loaded);
            Dispatcher.UIThread.Post(Align, DispatcherPriority.Background);
        }
        else
        {
            Height = 0;
            Opacity = 0;
            ClearFocusInside();
            IsVisible = false;
        }
    }

    /// <summary>
    /// 收起前把焦点移出本面板：隐藏后内部控件不再可聚焦，
    /// 焦点若留在其中，键盘输入会落到不可见的 TextBox 上。
    /// </summary>
    private void ClearFocusInside()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager is not { } focus) return;
        Visual? node = focus.GetFocusedElement() as Visual;
        while (node is not null)
        {
            if (ReferenceEquals(node, this))
            {
                focus.Focus(null);
                return;
            }
            node = node.GetVisualParent();
        }
    }

    /// <summary>
    /// 内容自然高度：Height 锁在 0 时子级测出来也是 0，所以直接按无限高重测子级。
    /// 折叠态本控件没有布局宽度，取父级（行容器）宽度。
    /// </summary>
    private double MeasureNatural()
    {
        if (Child is not { } child) return 0;
        var width = Bounds.Width;
        if (width <= 0) width = this.GetVisualParent<Layoutable>()?.Bounds.Width ?? 0;
        width -= Padding.Left + Padding.Right;
        if (width <= 0) return 0;
        child.Measure(new Size(width, double.PositiveInfinity));
        var height = child.DesiredSize.Height + Padding.Top + Padding.Bottom;
        return double.IsFinite(height) ? height : 0;
    }

    private static Transitions MakeTransitions() => new()
    {
        new DoubleTransition { Property = HeightProperty, Duration = Motion, Easing = Ease },
        new DoubleTransition { Property = OpacityProperty, Duration = Motion, Easing = Ease },
    };
}
