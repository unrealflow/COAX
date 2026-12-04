using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class QuickOpenView : UserControl
{
    private QuickOpenViewModel? _vm;

    public QuickOpenView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as QuickOpenViewModel);
        Loaded += (_, _) => FocusSearch();
    }

    private void Attach(QuickOpenViewModel? vm)
    {
        if (ReferenceEquals(vm, _vm)) return;
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.Results.CollectionChanged -= OnResultsChanged;
        }
        _vm = vm;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.Results.CollectionChanged += OnResultsChanged;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickOpenViewModel.IsOpen) && _vm?.IsOpen == true) FocusSearch();
        // 键盘 ↑/↓ 只改 VM 索引：把选中行同步到列表，否则高亮停在旧行上。
        if (e.PropertyName == nameof(QuickOpenViewModel.SelectedIndex) && _vm is not null)
        {
            ResultsList.SelectedIndex = _vm.SelectedIndex;
        }
    }

    private void OnResultsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 结果集是整体重建的（Clear + Add）：只在 Reset 时补一次选中，避免每条 Add 都排一次。
        if (_vm is null || e.Action != NotifyCollectionChangedAction.Reset) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm?.IsOpen == true) ResultsList.SelectedIndex = _vm.SelectedIndex;
        }, DispatcherPriority.Background);
    }

    private void FocusSearch()
    {
        // 面板刚上屏时控件模板还没应用：排到布局之后再把焦点放进搜索框。
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm?.IsOpen != true) return;
            SearchBox.Focus();
            SearchBox.CaretIndex = SearchBox.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    private void OnResultsDoubleTapped(object? sender, TappedEventArgs e) => _vm?.CommitCommand.Execute(null);
}
