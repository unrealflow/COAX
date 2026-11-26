using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 「Agent 运行」页控件。宿主只做两件事：<see cref="Attach"/> 注入视图模型，
/// 需要定位时调 <see cref="ScrollToTurn(int)"/>（或按条目 id 的重载）。
/// </summary>
public partial class AgentRunPageView : UserControl
{
    private AgentRunPageViewModel? _bound;

    public AgentRunPageView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private ItemsControl? List => this.FindControl<ItemsControl>("TurnList");

    private ScrollViewer? Scroll => this.FindControl<ScrollViewer>("TurnScroll");

    /// <summary>注入视图模型（直接设 DataContext，同时接管滚动请求）。</summary>
    public void Attach(AgentRunPageViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
    }

    /// <summary>把指定下标的轮次滚进视口。</summary>
    public void ScrollToTurn(int index)
    {
        var list = List;
        if (list is null || index < 0 || index >= list.ItemCount) return;
        if (list.ContainerFromIndex(index) is Control realized)
        {
            realized.BringIntoView();
            return;
        }

        // 虚拟化把远处的行回收了：先按实测算出的平均行高估一个偏移把目标带进窗口，
        // 容器建出来后下一帧再用 BringIntoView 做精确对齐（跳很远时第一帧可能只是近似）。
        var scroll = Scroll;
        if (scroll is null) return;
        var rowHeight = EstimateRowHeight(list);
        scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, index * rowHeight - rowHeight));
        Dispatcher.UIThread.Post(() => Align(list, index), DispatcherPriority.Loaded);
        Dispatcher.UIThread.Post(() => Align(list, index), DispatcherPriority.Background);
    }

    /// <summary>按条目 id 滚进视口；返回是否找到该轮次。</summary>
    public bool ScrollToTurn(string turnId)
    {
        var index = (DataContext as AgentRunPageViewModel)?.IndexOfTurn(turnId) ?? -1;
        if (index < 0) return false;
        ScrollToTurn(index);
        return true;
    }

    private static void Align(ItemsControl list, int index)
    {
        if (list.ContainerFromIndex(index) is Control realized) realized.BringIntoView();
    }

    private static double EstimateRowHeight(ItemsControl list)
    {
        var sum = 0.0;
        var count = 0;
        var probe = Math.Min(list.ItemCount, 12);
        for (var i = 0; i < probe; i++)
        {
            if (list.ContainerFromIndex(i) is not Control control) continue;
            var height = control.Bounds.Height;
            if (height <= 0) continue;
            sum += height;
            count++;
        }

        return count > 0 ? sum / count : 48.0;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        var next = DataContext as AgentRunPageViewModel;
        if (ReferenceEquals(next, _bound)) return;
        if (_bound is not null) _bound.ScrollToTurnRequested -= OnScrollToTurnRequested;
        _bound = next;
        if (_bound is not null) _bound.ScrollToTurnRequested += OnScrollToTurnRequested;
    }

    private void OnScrollToTurnRequested(int index) => ScrollToTurn(index);
}
