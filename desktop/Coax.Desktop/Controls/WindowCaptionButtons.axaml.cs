using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Coax.Desktop.Controls;

/// <summary>
/// 自绘窗口三钮（面板路由文档 §5.4）：命令按当前顶层窗口解析，主窗口与独立右栏窗口都走同一份。
/// </summary>
public partial class WindowCaptionButtons : UserControl
{
    public WindowCaptionButtons() => InitializeComponent();

    private Window? Host => TopLevel.GetTopLevel(this) as Window;

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        if (Host is { } window) window.WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object? sender, RoutedEventArgs e)
    {
        if (Host is not { } window) return;
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Host?.Close();
}
