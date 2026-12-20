using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Coax.Desktop.Services;

/// <summary>
/// G7：模态浮层的焦点约束与归还。
/// 打开时记住触发元素并把焦点送进浮层，Tab / Shift+Tab 在浮层内循环，关闭后焦点回到原处。
/// 用法：<c>services:FocusTrap.IsEnabled="True"</c>（浮层根控件）。
/// </summary>
public static class FocusTrap
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(FocusTrap));

    static FocusTrap() => IsEnabledProperty.Changed.AddClassHandler<Control>(OnEnabledChanged);

    public static void SetIsEnabled(Control control, bool value) => control.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(Control control) => control.GetValue(IsEnabledProperty);

    /// <summary>代码里构造的浮层（灯箱）直接挂这个。</summary>
    public static void Attach(Control root) => SetIsEnabled(root, true);

    private static readonly ConditionalWeakTable<Control, Trap> Traps = new();

    private static void OnEnabledChanged(Control control, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.NewValue is true)
        {
            if (!Traps.TryGetValue(control, out _)) _ = new Trap(control);
            return;
        }
        if (Traps.TryGetValue(control, out var trap))
        {
            Traps.Remove(control);
            trap.Detach();
        }
    }

    /// <summary>浮层内可 Tab 到的控件（按视觉顺序）。</summary>
    private static List<Control> Focusables(Control root) => root.GetVisualDescendants()
        .OfType<Control>()
        .Where(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled)
        .ToList();

    private sealed class Trap
    {
        private readonly Control _root;
        private IInputElement? _previous;
        private bool _trapped;

        public Trap(Control root)
        {
            _root = root;
            Traps.Add(root, this);
            _root.PropertyChanged += OnPropertyChanged;
            _root.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
            if (_root.IsVisible) Enter();
        }

        /// <summary>X-08：IsEnabled 从 true 变为 false（固定面板关闭）时解绑并归还焦点，避免重复挂陷阱。</summary>
        public void Detach()
        {
            _root.PropertyChanged -= OnPropertyChanged;
            _root.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
            Leave();
        }

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != Visual.IsVisibleProperty) return;
            if (_root.IsVisible) Enter();
            else Leave();
        }

        private void Enter()
        {
            if (_trapped) return;
            _trapped = true;
            // 浮层内容首帧才物化：每次进入时补一遍可读名。
            AccessibilityNames.Apply(_root);
            var manager = TopLevel.GetTopLevel(_root)?.FocusManager;
            _previous = manager?.GetFocusedElement();
            // 浮层刚显示时子控件还没排好版：等一拍再送焦点。
            Dispatcher.UIThread.Post(() =>
            {
                if (!_root.IsVisible) return;
                var manager = TopLevel.GetTopLevel(_root)?.FocusManager;
                foreach (var candidate in Focusables(_root))
                {
                    candidate.Focus(NavigationMethod.Tab);
                    if (ReferenceEquals(manager?.GetFocusedElement(), candidate)) break;
                }
            }, DispatcherPriority.Input);
        }

        private void Leave()
        {
            if (!_trapped) return;
            _trapped = false;
            var previous = _previous;
            _previous = null;
            Dispatcher.UIThread.Post(() =>
            {
                if (previous is Control { IsEffectivelyVisible: true } c) c.Focus(NavigationMethod.Tab);
            }, DispatcherPriority.Input);
        }

        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.Tab || !_trapped) return;
            var list = Focusables(_root);
            if (list.Count == 0) return;
            var manager = TopLevel.GetTopLevel(_root)?.FocusManager;
            var focused = manager?.GetFocusedElement();
            var index = focused is null ? -1 : list.FindIndex(c => ReferenceEquals(c, focused));
            var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
            var pos = index < 0 ? (step > 0 ? -1 : 0) : index;
            // 逐个试：模板里的控件可能 Focusable=true 但拿不到焦点，跳过继续走下一格。
            for (var i = 0; i < list.Count; i++)
            {
                pos += step;
                if (pos < 0) pos = list.Count - 1;
                else if (pos >= list.Count) pos = 0;
                var candidate = list[pos];
                candidate.Focus(NavigationMethod.Tab);
                if (!ReferenceEquals(manager?.GetFocusedElement(), focused)) break;
            }
            e.Handled = true;
        }
    }
}
