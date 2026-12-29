using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services;

/// <summary>
/// 浮层 / 模态卡的进出场：进场继续用样式层 <c>Border.overlayCard.shown</c> 的 200 ms 过渡，
/// 关闭时先把 <c>shown</c> 撤掉让退场过渡真正播完，再隐藏（原先 <c>IsVisible=false</c>
/// 与撤类同拍发生，退场被直接切掉）。退场期间控件仍在树上，因此顺带关掉命中，
/// 避免半透明的卡片再吃一次点击；重新打开会取消待执行的隐藏。
/// <para>
/// 用法：<c>services:OverlayExit.IsOpen="{Binding X}"</c> 替换
/// <c>IsVisible="{Binding X}"</c> + <c>Classes.shown="{Binding X}"</c> 这对绑定。
/// </para>
/// </summary>
public static class OverlayExit
{
    /// <summary>退场时长：与样式层 <c>.overlayCard</c> 过渡同档；短于它会在半透明处直接消失。</summary>
    private static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(200);

    public static readonly AttachedProperty<bool> IsOpenProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsOpen", typeof(OverlayExit));

    private sealed class ExitState
    {
        public int Generation;
    }

    private static readonly ConditionalWeakTable<Control, ExitState> States = new();

    static OverlayExit() => IsOpenProperty.Changed.AddClassHandler<Control>(OnIsOpenChanged);

    public static bool GetIsOpen(Control control) => control.GetValue(IsOpenProperty);

    public static void SetIsOpen(Control control, bool value) => control.SetValue(IsOpenProperty, value);

    private static void OnIsOpenChanged(Control control, AvaloniaPropertyChangedEventArgs args)
    {
        var state = States.GetValue(control, _ => new ExitState());
        state.Generation++;
        if (args.NewValue is true) Open(control);
        else Close(control, state);
    }

    private static void Open(Control control)
    {
        control.IsVisible = true;
        control.IsHitTestVisible = true;
        // 与 IsVisible 同拍加类：控件尚未参与布局时过渡从基态起播（与原先的绑定行为一致）。
        control.Classes.Add("shown");
    }

    private static void Close(Control control, ExitState state)
    {
        control.Classes.Remove("shown");
        control.IsHitTestVisible = false;
        if (!MotionPolicy.Enabled)
        {
            control.IsVisible = false;
            return;
        }
        var generation = state.Generation;
        UiRun.Once(ExitDuration, () =>
        {
            // 退场途中又打开了：隐藏交给新的 Open，旧计时作废。
            if (state.Generation != generation) return;
            control.IsVisible = false;
        });
    }
}
