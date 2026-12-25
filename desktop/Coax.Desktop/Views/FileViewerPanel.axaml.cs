using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class FileViewerPanel : UserControl
{
    private ItemsControl? _lines;
    private ItemsControl? _tabs;
    private TextBox? _findBox;
    private ScrollViewer? _lineScroll;
    private FileViewerViewModel? _attached;

    public FileViewerPanel()
    {
        InitializeComponent();
        _lines = this.FindControl<ItemsControl>("LineList");
        _tabs = this.FindControl<ItemsControl>("EditorTabs");
        _findBox = this.FindControl<TextBox>("FindBox");
        _lineScroll = this.FindControl<ScrollViewer>("LineScroll");
        AddHandler(KeyDownEvent, OnPanelKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => Attach(Vm);
    }

    private FileViewerViewModel? Vm => DataContext as FileViewerViewModel;

    /// <summary>活动页签可能落在横向滚动区外（第 4 个之后）：切换 / 新增时把它滚进视野。</summary>
    private void Attach(FileViewerViewModel? vm)
    {
        if (ReferenceEquals(_attached, vm)) return;
        if (_attached is not null)
        {
            _attached.Tabs.CollectionChanged -= OnTabsChanged;
            _attached.PropertyChanged -= OnViewerPropertyChanged;
            _attached.ScrollToLineRequested -= OnScrollToLineRequested;
        }
        _attached = vm;
        if (vm is null) return;
        vm.Tabs.CollectionChanged += OnTabsChanged;
        vm.PropertyChanged += OnViewerPropertyChanged;
        vm.ScrollToLineRequested += OnScrollToLineRequested;
        ScrollActiveTabIntoView();
    }

    /// <summary>
    /// 文件引用跳转到第 N 行：虚拟化列表只实例化视口内的行，目标行通常还没建控件。
    /// 先按首行高度估算目标偏移，滚过去后再让已实现的行容器做精确 <c>BringIntoView</c>。
    /// </summary>
    private void OnScrollToLineRequested(int index)
    {
        if (_lineScroll is null || _lines is null || index < 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            var first = _lines.ContainerFromIndex(0) as Control;
            var rowHeight = first?.Bounds.Height is > 0 and var h ? h : 18;
            _lineScroll.Offset = new Avalonia.Vector(
                _lineScroll.Offset.X, Math.Max(0, index * rowHeight - 60));
            Dispatcher.UIThread.Post(() =>
            {
                (_lines.ContainerFromIndex(index) as Control)?.BringIntoView();
            }, DispatcherPriority.Loaded);
        }, DispatcherPriority.Loaded);
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ScrollActiveTabIntoView();
        // X-10：页签行是动态生成的交互控件，集合变化后补一次可读名。
        Dispatcher.UIThread.Post(() => AccessibilityNames.Apply(this), DispatcherPriority.Background);
    }

    private void OnViewerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileViewerViewModel.ActiveTab)) ScrollActiveTabIntoView();
    }

    private void ScrollActiveTabIntoView()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var vm = Vm;
            if (_tabs is null || vm?.ActiveTab is not { } active) return;
            var index = vm.Tabs.IndexOf(active);
            if (index < 0) return;
            (_tabs.ContainerFromIndex(index) as Control)?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void OnImageViewportSized(object? sender, SizeChangedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        vm.SetImageViewport(e.NewSize.Width, scale);
    }

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;

        // Ctrl+Tab / Ctrl+Shift+Tab 在页签组里循环。
        if (e.Key == Key.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            vm.CycleTab(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
            return;
        }

        if (ShortcutTable.Is(e, ShortcutId.ViewerFind))
        {
            e.Handled = true;
            vm.ToggleFindCommand.Execute(null);
            if (vm.FindOpen) FocusFind();
            return;
        }

        // Ctrl+Shift+C：复制整份内容（与终端「复制」同键位口径）。
        if (ShortcutTable.Is(e, ShortcutId.ViewerCopyAll))
        {
            e.Handled = true;
            vm.CopyContent(null);
        }
    }

    private void OnFindKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Escape)
        {
            vm.ToggleFindCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;

        e.Handled = true;
        GoToMatch(vm.FindNext(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1));
    }

    private void OnFindNextClick(object? sender, RoutedEventArgs e) => GoToMatch(Vm?.FindNext(1) ?? -1);

    private void OnFindPrevClick(object? sender, RoutedEventArgs e) => GoToMatch(Vm?.FindNext(-1) ?? -1);

    private void FocusFind()
    {
        // 查找条刚变可见时布局还没量；下一帧再取焦点。
        Dispatcher.UIThread.Post(() =>
        {
            _findBox?.Focus();
            _findBox?.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void GoToMatch(int index)
    {
        if (index < 0 || _lines is null) return;
        var container = _lines.ContainerFromIndex(index);
        (container as Control)?.BringIntoView();
    }

    private void OnTabContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is null || sender is not Control control || control.DataContext is not EditorTab tab) return;
        BuildTabMenu(tab).ShowAt(control);
        e.Handled = true;
    }

    /// <summary>页签菜单（VS Code 布局的子集）：关闭族 / 复制族 / 定位族。右键与取证共用。</summary>
    internal MenuFlyout BuildTabMenu(EditorTab tab)
    {
        var menu = new MenuFlyout();
        if (Vm is not { } vm) return menu;
        menu.Items.Add(Item("Close", () => vm.CloseTabCommand.Execute(tab)));
        menu.Items.Add(Item("Close other tabs", () => vm.CloseOtherTabs(tab)));
        menu.Items.Add(Item("Close tabs to the right", () => vm.CloseTabsToRight(tab)));
        menu.Items.Add(Item("Close all", () => vm.CloseAllTabsCommand.Execute(null)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Add to chat", () => vm.RequestAddToChat(tab)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Copy path", () => vm.CopyPathOf(tab)));
        menu.Items.Add(Item("Copy relative path", () => vm.CopyRelativePathOf(tab)));
        menu.Items.Add(Item("Copy file name", () => vm.CopyNameOf(tab)));
        menu.Items.Add(Item("Copy all content", () => vm.CopyContent(tab)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Reveal in file tree", () => vm.RequestRevealInTree(tab)));
        menu.Items.Add(Item("Reveal in File Explorer", () => vm.RevealInExplorerOf(tab)));
        return menu;
    }

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }
}
