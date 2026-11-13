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
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.InlineEditRequested -= OnInlineEditRequested;
            _vm.RequestClipboardText -= OnClipboardTextRequested;
        }
        _vm = DataContext as FileTreeViewModel;
        if (_vm is not null)
        {
            _vm.InlineEditRequested += OnInlineEditRequested;
            _vm.RequestClipboardText += OnClipboardTextRequested;
        }
    }

    private void OnClipboardTextRequested(string text)
    {
        var transfer = new Avalonia.Input.DataTransfer();
        transfer.Add(Avalonia.Input.DataTransferItem.CreateText(text));
        _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetDataAsync(transfer);
    }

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
        if (node is null) return;
        var row = this.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(b => ReferenceEquals(b.DataContext, node));
        row?.ContextMenu?.Open(row);
    }
}
