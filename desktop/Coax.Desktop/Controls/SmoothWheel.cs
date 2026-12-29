using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;

namespace Coax.Desktop.Controls;

/// <summary>
/// 普通 <see cref="ScrollViewer"/> 的分格滚轮插值：与会话流
/// （<see cref="TranscriptAutoScroll"/>）同一口径——一格 48 px 摊到 ~120 ms 内追上，
/// 避免一帧跳一整格。精度滚动（触控板小数 delta）、带修饰键、指针落在内层可滚动内容、
/// 关动效时一律交给原生滚动。
/// <para>用法：<c>ctl:SmoothWheel.IsEnabled="True"</c>（文件查看器的代码区 / Markdown 区）。</para>
/// </summary>
public static class SmoothWheel
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, bool>("IsEnabled", typeof(SmoothWheel));

    private sealed class Wheel
    {
        public Wheel(ScrollViewer host)
        {
            Host = host;
            Timer = new DispatcherTimer(TimeSpan.FromMilliseconds(TranscriptAutoScroll.WheelFrameMs),
                DispatcherPriority.Render, (_, _) => Tick());
            Timer.Stop();
            host.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            host.AddHandler(InputElement.PointerPressedEvent, OnPressed,
                RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        public ScrollViewer Host { get; }

        private DispatcherTimer Timer { get; }

        private readonly Stopwatch _clock = new();

        private bool _active;

        private double _target;

        private long _lastTicks;

        public void Detach()
        {
            Stop();
            Host.RemoveHandler(InputElement.PointerWheelChangedEvent, OnWheel);
            Host.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        }

        public void Stop()
        {
            _active = false;
            Timer.Stop();
        }

        private void OnWheel(object? sender, PointerWheelEventArgs e)
        {
            if (!MotionPolicy.Enabled) return;
            if (e.KeyModifiers != KeyModifiers.None) return;
            if (!TranscriptAutoScroll.IsNotchWheel(e.Delta.Y)) return;
            if (WheelBelongsToInnerContent(Host, e)) return;
            var max = Host.Extent.Height - Host.Viewport.Height;
            if (max <= 1) return;
            var from = _active ? _target : Host.Offset.Y;
            var target = TranscriptAutoScroll.WheelTargetFor(from, e.Delta.Y, max);
            if (Math.Abs(target - Host.Offset.Y) < 0.5 && !_active) return;
            _target = target;
            if (!_active)
            {
                _active = true;
                _lastTicks = 0;
                _clock.Restart();
                Timer.Start();
            }
            e.Handled = true;
        }

        private void OnPressed(object? sender, PointerPressedEventArgs e) => Stop();

        private void Tick()
        {
            if (!_active)
            {
                Timer.Stop();
                return;
            }
            var ticks = _clock.Elapsed.Ticks;
            var rawDt = _lastTicks == 0
                ? TranscriptAutoScroll.WheelFrameMs
                : (ticks - _lastTicks) * 1000.0 / Stopwatch.Frequency;
            _lastTicks = ticks;
            var dt = rawDt > 0 ? Math.Min(TranscriptAutoScroll.MaxDtMs, rawDt) : TranscriptAutoScroll.WheelFrameMs;
            var current = Host.Offset.Y;
            var k = 1 - Math.Exp(-dt / TranscriptAutoScroll.WheelTauMs);
            var next = current + (_target - current) * k;
            if (Math.Abs(_target - next) < 0.5)
            {
                Host.Offset = new Vector(Host.Offset.X, _target);
                _active = false;
                Timer.Stop();
                return;
            }
            Host.Offset = new Vector(Host.Offset.X, next);
        }
    }

    private static readonly ConditionalWeakTable<ScrollViewer, Wheel> Wheels = new();

    static SmoothWheel() => IsEnabledProperty.Changed.AddClassHandler<ScrollViewer>(OnEnabledChanged);

    public static bool GetIsEnabled(ScrollViewer host) => host.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(ScrollViewer host, bool value) => host.SetValue(IsEnabledProperty, value);

    private static void OnEnabledChanged(ScrollViewer host, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.NewValue is true)
        {
            if (Wheels.TryGetValue(host, out _)) return;
            Wheels.Add(host, new Wheel(host));
            return;
        }
        if (Wheels.TryGetValue(host, out var wheel))
        {
            Wheels.Remove(host);
            wheel.Detach();
        }
    }

    /// <summary>
    /// 指针下方是否已有会自己消费滚轮的内容：内层 <see cref="ScrollViewer"/>（代码块 / 内嵌面板），
    /// 或 <see cref="MarkdownView"/> 里可纵向 / 横向滚动的 JSON / 代码块。
    /// </summary>
    private static bool WheelBelongsToInnerContent(ScrollViewer host, PointerWheelEventArgs e)
    {
        for (var visual = e.Source as Visual;
             visual is not null && !ReferenceEquals(visual, host);
             visual = visual.GetVisualParent())
        {
            if (visual is ScrollViewer) return true;
            if (visual is MarkdownView view && view.ConsumesWheelAt(e.GetPosition(view))) return true;
        }
        return false;
    }
}
