using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class FileTreePanel : UserControl
{
    private FileTreeViewModel? _vm;

    public FileTreePanel()
    {
        InitializeComponent();
        // 隧道层拦截回车/ESC：内联编辑提交/取消，避免 TextBox 先消费需要 hack 的场景。
        AddHandler(InputElement.KeyDownEvent, OnEditKeyDown, RoutingStrategies.Tunnel);
        // 气泡层处理 VS Code 同款键盘操作：F2 重命名 / Delete 删除 / Shift+F10 或 App 键开右键菜单。
        AddHandler(InputElement.KeyDownEvent, OnTreeKeyDown, RoutingStrategies.Bubble);
        // 右键在菜单打开前记下目标行：整棵文件树只挂一份 ContextMenu。
        AddHandler(InputElement.PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.InlineEditRequested -= OnInlineEditRequested;
            _vm.RevealRequested -= OnRevealRequested;
        }
        _vm = DataContext as FileTreeViewModel;
        if (_vm is not null)
        {
            _vm.InlineEditRequested += OnInlineEditRequested;
            _vm.RevealRequested += OnRevealRequested;
        }
    }

    /// <summary>
    /// 把焦点落到本面板的筛选框（Ctrl+Shift+F）。按本面板的可视子树找，不用窗口级
    /// <c>FindNamed</c> / 全窗扫描：副组页里还有一份同名 <c>FtFilter</c>，全窗扫描可能抓到那一份；
    /// 面板宿主是懒挂载的，第一次调用时控件可能还没生成，这里按帧重试到出现为止。
    /// </summary>
    public void FocusFilter(int attempt = 0) => Dispatcher.UIThread.Post(() =>
    {
        var box = this.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "FtFilter");
        if (box is null || !this.IsEffectivelyVisible)
        {
            if (attempt < 8) FocusFilter(attempt + 1);
            return;
        }
        box.Focus();
        box.SelectAll();
    }, attempt == 0 ? DispatcherPriority.Background : DispatcherPriority.Loaded);

    private void OnInlineEditRequested(FileTreeNode node)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var box = this.GetVisualDescendants()
                .OfType<TextBox>()
                .FirstOrDefault(b => ReferenceEquals(b.DataContext, node));
            if (box is null) return;
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not TextBox tb || tb.DataContext is not FileTreeNode node || !node.IsEditing) return;
        switch (e.Key)
        {
            case Key.Enter:
                _vm?.CommitEdit(node);
                e.Handled = true;
                break;
            case Key.Escape:
                _vm?.CancelEdit(node);
                e.Handled = true;
                break;
        }
    }

    private void OnEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not TextBox tb || tb.DataContext is not FileTreeNode node || !node.IsEditing) return;
        _vm?.CommitEdit(node);
    }

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsRightButtonPressed) return;
        _vm?.ContextRow = FindRowNode(e.Source as Control);
    }

    /// <summary>从事件源往上找承载 FileTreeNode 的行按钮。</summary>
    private static FileTreeNode? FindRowNode(Control? source)
    {
        for (var control = source; control is not null; control = control.GetVisualParent() as Control)
        {
            if (control is Button && control.DataContext is FileTreeNode node) return node;
        }
        return null;
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (e.Source is TextBox) return; // editing handled by tunnel handler
        var sel = _vm.SelectedNode;
        switch (e.Key)
        {
            case Key.F2:
                _vm.BeginRename(sel);
                e.Handled = true;
                break;
            case Key.Delete:
                _vm.DeleteRecycle(sel);
                e.Handled = true;
                break;
            case Key.F10 when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
            case Key.Apps:
                OpenRowContextMenu(sel);
                e.Handled = true;
                break;
        }
    }

    private void OpenRowContextMenu(FileTreeNode? node)
    {
        if (node is null || _vm is null) return;
        _vm.ContextRow = node;
        FtTree.ContextMenu?.Open(FtTree);
    }

    /// <summary>选中行落在滚动区外时把它带进视野（VS Code autoReveal）。</summary>
    private void OnRevealRequested(FileTreeNode node)
    {
        Dispatcher.UIThread.Post(() =>
        {
            (FtTree.ContainerFromItem(node) as Control)?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }
}
