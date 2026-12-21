using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class QuickOpenView : UserControl
{
    private readonly QuickOpenSubscriptions _subscriptions;

    public QuickOpenView()
    {
        InitializeComponent();
        // X-10：动态行 id 挂在 ListBoxItem 容器上（交互白名单内，Coverage / ui.tree 可收录）。
        ResultsList.ContainerPrepared += OnResultContainerPrepared;
        _subscriptions = new QuickOpenSubscriptions(OnVmPropertyChanged, OnResultsChanged);
        Loaded += OnLoaded;
    }

    private static void OnResultContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not ListBoxItem item) return;
        var hit = item.Content as QuickOpenHit ?? item.DataContext as QuickOpenHit;
        AutomationProperties.SetAutomationId(item, hit is null ? "" : "quickopen:" + hit.RelativePath);
    }

    private QuickOpenViewModel? Vm => _subscriptions.Current;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // C-13：在树内才订阅 DataContextChanged，卸载时成对退订并摘掉 VM 订阅。
        DataContextChanged -= OnDataContextChanged;
        DataContextChanged += OnDataContextChanged;
        _subscriptions.Attach(DataContext as QuickOpenViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DataContextChanged -= OnDataContextChanged;
        _subscriptions.Attach(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e) => FocusSearch();

    private void OnDataContextChanged(object? sender, EventArgs e)
        => _subscriptions.Attach(DataContext as QuickOpenViewModel);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickOpenViewModel.IsOpen) && Vm?.IsOpen == true) FocusSearch();
        // 键盘 ↑/↓ 只改 VM 索引：把选中行同步到列表，否则高亮停在旧行上。
        if (e.PropertyName == nameof(QuickOpenViewModel.SelectedIndex) && Vm is { } vm)
        {
            ResultsList.SelectedIndex = vm.SelectedIndex;
        }
    }

    private void OnResultsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 结果集是整体重建的（Clear + Add）：只在 Reset 时补一次选中，避免每条 Add 都排一次。
        if (Vm is null || e.Action != NotifyCollectionChangedAction.Reset) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Vm?.IsOpen == true) ResultsList.SelectedIndex = Vm.SelectedIndex;
            // X-10：结果行是动态生成的，重置后补一次可读名。
            AccessibilityNames.Apply(ResultsList);
        }, DispatcherPriority.Background);
    }

    private void FocusSearch()
    {
        // 面板刚上屏时控件模板还没应用：排到布局之后再把焦点放进搜索框。
        Dispatcher.UIThread.Post(() =>
        {
            if (Vm?.IsOpen != true) return;
            SearchBox.Focus();
            SearchBox.CaretIndex = SearchBox.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    private void OnResultsDoubleTapped(object? sender, TappedEventArgs e) => Vm?.CommitCommand.Execute(null);
}

/// <summary>
/// C-13：<see cref="QuickOpenView"/> 对 VM 的订阅配对（PropertyChanged / Results.CollectionChanged）。
/// 与控件生命周期解耦，方便单测覆盖卸载 / 重挂不双重订阅。
/// </summary>
internal sealed class QuickOpenSubscriptions
{
    private readonly PropertyChangedEventHandler _onPropertyChanged;
    private readonly NotifyCollectionChangedEventHandler _onResultsChanged;

    public QuickOpenSubscriptions(PropertyChangedEventHandler onPropertyChanged,
        NotifyCollectionChangedEventHandler onResultsChanged)
    {
        _onPropertyChanged = onPropertyChanged;
        _onResultsChanged = onResultsChanged;
    }

    public QuickOpenViewModel? Current { get; private set; }

    public void Attach(QuickOpenViewModel? vm)
    {
        if (ReferenceEquals(vm, Current)) return;
        if (Current is not null)
        {
            Current.PropertyChanged -= _onPropertyChanged;
            Current.Results.CollectionChanged -= _onResultsChanged;
        }
        Current = vm;
        if (Current is not null)
        {
            Current.PropertyChanged += _onPropertyChanged;
            Current.Results.CollectionChanged += _onResultsChanged;
        }
    }
}
