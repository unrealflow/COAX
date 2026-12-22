using System.Collections.Generic;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;

namespace Coax.Desktop.Views;

/// <summary>
/// 右栏底部状态栏的窗口侧交互：右键弹出可勾选菜单，按注册按钮切换显示 / 隐藏；
/// 隐藏集合变化时写回布局清单（coax-layout.json），重启后保持。
/// </summary>
public partial class MainWindow
{
    private void OnStatusBarContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is null || sender is not Control control) return;
        var items = _vm.StatusBar.AllItems.Where(item => item.IsAvailable).ToList();
        if (items.Count == 0) return;
        var flyout = new MenuFlyout();
        foreach (var item in items)
        {
            var entry = item;
            var menuItem = new MenuItem
            {
                Header = entry.Title,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = entry.IsVisible,
                StaysOpenOnClick = true,
            };
            AutomationProperties.SetAutomationId(menuItem, "statusbar-menu:" + entry.Id);
            menuItem.Click += (_, _) => _vm?.StatusBar.ToggleItem(entry.Id);
            flyout.Items.Add(menuItem);
        }
        flyout.ShowAt(control);
    }

    private void OnLeaderPanelScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        _vm?.LeaderSessions.ClosePanel();
        e.Handled = true;
    }

    private void OnStatusBarHiddenChanged()
    {
        if (_vm is null) return;
        _layout.HiddenStatusBarItems = _vm.StatusBar.HiddenIds.ToList();
        if (_restoringLayout) return;
        SaveLayout();
    }
}
