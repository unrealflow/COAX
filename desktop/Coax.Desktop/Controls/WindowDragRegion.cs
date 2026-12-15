using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Coax.Desktop.Controls;

/// <summary>
/// 窗口拖动区（面板路由文档 §5.4）：与 <c>ChatHeader</c> 同一套手势 —— 按下后指针移动超过 4px
/// 才起拖（双击留给最大化 / 还原），指针落在按钮 / 输入框上的按下交还控件。
/// 用法：<c>ctl:WindowDragRegion.IsEnabled="True"</c> 挂在透明底的 Border 上（透明底是命中前提）。
/// </summary>
public class WindowDragRegion
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<WindowDragRegion, Control, bool>("IsEnabled");

    private static readonly AttachedProperty<bool> HandlersAttachedProperty =
        AvaloniaProperty.RegisterAttached<WindowDragRegion, Control, bool>("HandlersAttached");

    private static readonly ConditionalWeakTable<Control, DragState> States = new();

    static WindowDragRegion() => IsEnabledProperty.Changed.AddClassHandler<Control>(OnIsEnabledChanged);

    public static bool GetIsEnabled(Control control) => control.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(Control control, bool value) => control.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(Control control, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.NewValue is not true || control.GetValue(HandlersAttachedProperty)) return;
        control.SetValue(HandlersAttachedProperty, true);
        control.PointerPressed += (_, e) => OnPressed(control, e);
        control.PointerMoved += (_, e) => OnMoved(control, e);
        control.PointerReleased += (_, _) => Clear(control);
        control.PointerCaptureLost += (_, _) => Clear(control);
        control.DoubleTapped += (_, e) => OnDoubleTapped(control, e);
    }

    private static void OnPressed(Control control, PointerPressedEventArgs e)
    {
        Clear(control);
        if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
        // 双击交给 OnDoubleTapped 切换最大化 / 还原。
        if (e.ClickCount >= 2) return;
        if (IsInteractive(e.Source as Visual, control)) return;
        var state = States.GetValue(control, _ => new DragState());
        state.Start = e.GetPosition(control);
        state.Press = e;
    }

    private static void OnMoved(Control control, PointerEventArgs e)
    {
        var state = States.GetValue(control, _ => new DragState());
        if (state.Start is not { } start || state.Press is not { } press) return;
        if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            Clear(control);
            return;
        }
        var now = e.GetPosition(control);
        if (Math.Abs(now.X - start.X) < 4 && Math.Abs(now.Y - start.Y) < 4) return;
        Clear(control);
        if (TopLevel.GetTopLevel(control) is not Window window) return;
        try { window.BeginMoveDrag(press); }
        catch { /* 指针已释放：移动循环未建立 */ }
    }

    private static void OnDoubleTapped(Control control, TappedEventArgs e)
    {
        if (IsInteractive(e.Source as Visual, control)) return;
        if (TopLevel.GetTopLevel(control) is not Window window) return;
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private static void Clear(Control control)
    {
        if (!States.TryGetValue(control, out var state)) return;
        state.Start = null;
        state.Press = null;
    }

    private static bool IsInteractive(Visual? source, Control boundary)
    {
        while (source is not null && !ReferenceEquals(source, boundary))
        {
            if (source is Button or ComboBox or TextBox or Menu or MenuItem) return true;
            source = source.GetVisualParent();
        }
        return false;
    }

    private sealed class DragState
    {
        public Point? Start;
        public PointerPressedEventArgs? Press;
    }
}
