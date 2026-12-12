using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// Synthesizes routed input events on the UI thread. No OS-level injection, no window
/// activation: focus is process-local and shortcuts keep their explicit modifiers.
/// </summary>
internal static class UiInputSimulator
{
    public static bool Focus(Control control)
    {
        if (!control.IsEffectivelyEnabled || !control.IsEffectivelyVisible) return false;
        if (!control.Focusable) return false;
        return control.Focus();
    }

    public static void Click(Control control, TopLevel root, MouseButton button, int count)
    {
        if (count is < 1 or > 2) count = 1;
        if (button == MouseButton.Left && control is (TextBox or ComboBox or Slider))
            Focus(control);

        var center = Center(control, root);
        var pointer = NewPointer();
        var stamp = (ulong)Environment.TickCount64;
        var pressModifiers = button switch
        {
            MouseButton.Right => RawInputModifiers.RightMouseButton,
            MouseButton.Middle => RawInputModifiers.MiddleMouseButton,
            _ => RawInputModifiers.LeftMouseButton,
        };
        var pressKind = button switch
        {
            MouseButton.Right => PointerUpdateKind.RightButtonPressed,
            MouseButton.Middle => PointerUpdateKind.MiddleButtonPressed,
            _ => PointerUpdateKind.LeftButtonPressed,
        };

        for (var i = 0; i < count; i++)
        {
            control.RaiseEvent(new PointerPressedEventArgs(control, pointer, root, center,
                stamp + (ulong)(i * 32),
                new PointerPointProperties(pressModifiers, pressKind), KeyModifiers.None,
                clickCount: i + 1));
            control.RaiseEvent(new PointerReleasedEventArgs(control, pointer, root, center,
                stamp + (ulong)(i * 32 + 16),
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, button));
        }
    }

    public static string Type(Control control, string text)
    {
        if (!Focus(control))
            throw new InvalidOperationException(
                $"ui.type target {control.GetType().Name} cannot take focus");
        if (control is not TextBox and not Controls.TerminalKeySink)
            throw new InvalidOperationException(
                $"ui.type target {control.GetType().Name} does not accept text input");

        control.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Source = control,
            Text = text,
        });
        return control is TextBox box ? box.Text ?? "" : "";
    }

    public static void SendKey(Control? target, Key key, KeyModifiers modifiers)
    {
        Interactive source = target ?? throw new InvalidOperationException("ui.key: no focus target");
        if (target is not null) Focus(target);
        var focused = target is null
            ? null
            : TopLevel.GetTopLevel(target)?.FocusManager?.GetFocusedElement();
        if (focused is Interactive focusedInteractive) source = focusedInteractive;

        var symbol = key switch
        {
            >= Key.A and <= Key.Z => key.ToString().ToLowerInvariant(),
            >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
            _ => null,
        };
        source.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Source = source,
            Key = key,
            KeyModifiers = modifiers,
            KeySymbol = symbol,
        });
        source.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyUpEvent,
            Source = source,
            Key = key,
            KeyModifiers = modifiers,
            KeySymbol = symbol,
        });
    }

    /// <summary>
    /// 取证捷径：隐藏桌面有时不把合成滚轮路由到 <c>ScrollContentPresenter</c>，此时直接写
    /// <c>ScrollViewer.Offset</c> 兜底。探针把它关掉，只有真实事件链产生位移才算通过。
    /// </summary>
    internal static bool AllowOffsetFallback { get; set; } = true;

    public static bool Scroll(Control control, TopLevel root, double deltaX, double deltaY,
        Point? at = null)
    {
        var pointer = NewPointer();
        var center = at ?? Center(control, root);
        // A real wheel targets content under the pointer: ScrollContentPresenter handles it and scrolls
        // its host. Raising on the ScrollViewer itself bypasses that content routing in Avalonia 12.
        var source = root.InputHitTest(center) as Control;
        if ((source is null || ReferenceEquals(source, control)) && control is ScrollViewer sv)
        {
            source = sv.GetVisualDescendants().OfType<ItemsControl>()
                .FirstOrDefault(i => i.IsEffectivelyVisible);
        }
        source ??= control;
        // A transcript row may sit inside a horizontally scrolling code/preview host; the wheel
        // belongs to the nearest ancestor that can actually scroll vertically.
        var hosts = control is ScrollViewer self
            ? new List<ScrollViewer> { self }
            : source.GetVisualAncestors().OfType<ScrollViewer>().ToList();
        var host = hosts.FirstOrDefault(h => string.Equals(h.Name, "TranscriptScroll", StringComparison.Ordinal))
            ?? hosts.FirstOrDefault(h => h.Extent.Height - h.Viewport.Height > 1)
            ?? hosts.FirstOrDefault();
        var before = host?.Offset.Y ?? 0;
        source.RaiseEvent(new PointerWheelEventArgs(source, pointer, root, center,
            (ulong)Environment.TickCount64, default(PointerPointProperties), KeyModifiers.None,
            new Vector(deltaX, deltaY)));
        var afterWheel = host?.Offset.Y ?? 0;
        // Transcript intent handlers listen on the ScrollViewer itself (tunnel, handledEventsToo).
        // A synthetic wheel raised on content may not reach them, so the scroll would snap back to
        // the follow position; raise once on the host as well to register the user intent.
        if (host is not null && !ReferenceEquals(source, host) && Math.Abs(afterWheel - before) < 0.01)
        {
            host.RaiseEvent(new PointerWheelEventArgs(host, pointer, root, center,
                (ulong)Environment.TickCount64, default(PointerPointProperties), KeyModifiers.None,
                new Vector(deltaX, deltaY)));
            afterWheel = host.Offset.Y;
        }
        // Headless windows do not always route the synthetic wheel to ScrollContentPresenter;
        // apply the offset change the wheel would produce, clamped to the scrollable range.
        if (AllowOffsetFallback && host is not null && Math.Abs(afterWheel - before) < 0.01 &&
            Math.Abs(deltaY) >= 0.01)
        {
            var max = Math.Max(0, host.Extent.Height - host.Viewport.Height);
            var target = Math.Clamp(before - deltaY, 0, max);
            host.Offset = new Vector(host.Offset.X, target);
        }

        return host is not null;
    }

    public static void Drag(Control control, TopLevel root, Point from, Point to, int steps)
    {
        steps = Math.Clamp(steps, 1, 120);
        var pointer = NewPointer();
        var stamp = (ulong)Environment.TickCount64;
        control.RaiseEvent(new PointerPressedEventArgs(control, pointer, root, from, stamp,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None));
        for (var i = 1; i <= steps; i++)
        {
            var at = new Point(
                from.X + (to.X - from.X) * i / steps,
                from.Y + (to.Y - from.Y) * i / steps);
            var source = pointer.Captured is Control captured ? captured : control;
            source.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, source, pointer, root,
                at, stamp + (ulong)(i * 16),
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                KeyModifiers.None));
        }

        var end = pointer.Captured is Control released ? released : control;
        end.RaiseEvent(new PointerReleasedEventArgs(end, pointer, root, to,
            stamp + (ulong)((steps + 1) * 16),
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left));
    }

    public static Point Center(Control control, TopLevel root) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)
        ?? control.TranslatePoint(default, root)
        ?? default;

    private static Pointer NewPointer() =>
        new(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
}
