using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class FileViewerPanel : UserControl
{
    private ItemsControl? _lines;
    private TextBox? _findBox;

    public FileViewerPanel()
    {
        InitializeComponent();
        _lines = this.FindControl<ItemsControl>("LineList");
        _findBox = this.FindControl<TextBox>("FindBox");
        AddHandler(KeyDownEvent, OnPanelKeyDown, RoutingStrategies.Tunnel);
    }

    private FileViewerViewModel? Vm => DataContext as FileViewerViewModel;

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

        if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            vm.ToggleFindCommand.Execute(null);
            if (vm.FindOpen) FocusFind();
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
}
