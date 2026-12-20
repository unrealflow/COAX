#if COAX_PROBE
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Coax.Desktop.Services;

namespace Coax.Desktop.Views;

/// <summary>
/// D3 / D5 evidence probe (<c>COAX_PROBE_STATE_TOKENS=1</c>): draw the four agent status
/// tokens at fixed positions, sample their rendered pixels, and screenshot grapheme samples.
/// </summary>
public partial class MainWindow
{
    private const int ChipW = 48;
    private const int ChipH = 28;

    private async Task RunStateTokensProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();

        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);

        // 浮层画布在窗口模板里；启动早期可能还没挂进可视树，回落到 OverlayLayer。
        var layer = FindNamed<Canvas>("FlyoutLayer")
                    ?? global::Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(this);
        if (layer is null)
        {
            lines.Add("[ST0] d3.state-tokens ok=False flyout-layer=<null>");
            WriteProbe(dir, "90-state-tokens.probe.txt", lines);
            return;
        }

        var samples = new (string Name, Color Color)[]
        {
            ("done", CoaxPalette.Ok),
            ("error", CoaxPalette.Err),
            ("permission", CoaxPalette.Warn),
            ("worker", CoaxPalette.Running),
        };

        var panel = new StackPanel
        {
            Spacing = 4,
            Background = new SolidColorBrush(Color.Parse("#FF101215")),
            Margin = new Thickness(8),
        };
        var chips = new Border[samples.Length];
        var chipRow = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
        for (var i = 0; i < samples.Length; i++)
        {
            var chip = new Border
            {
                Width = ChipW,
                Height = ChipH,
                Background = new SolidColorBrush(samples[i].Color),
                CornerRadius = new CornerRadius(4),
            };
            chips[i] = chip;
            chipRow.Children.Add(chip);
        }
        panel.Children.Add(new TextBlock { Text = "D3 status tokens", Foreground = Brushes.White, FontSize = 11 });
        panel.Children.Add(chipRow);

        // D5: the same truncation used by tabs / titles, with emoji / combining / CJK samples.
        const int width = 12;
        var emojiSource = string.Concat(Enumerable.Repeat(
            "\U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466", 3)) + " family";
        var combiningSource = string.Concat(Enumerable.Repeat("e\u0301", 10)) + " combining";
        var cjkSource = "中文测试中文测试中文测试中文测试";
        var emoji = GraphemeTruncation.Truncate(emojiSource, width);
        var combining = GraphemeTruncation.Truncate(combiningSource, width);
        var cjk = GraphemeTruncation.Truncate(cjkSource, width);
        foreach (var (label, original, truncated) in new[]
                 {
                     ("emoji", emojiSource, emoji),
                     ("combining", combiningSource, combining),
                     ("cjk", cjkSource, cjk),
                 })
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"{label}: {truncated}  (source {GraphemeTruncation.DisplayWidth(original)} cols)",
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Cascadia Mono,Consolas,monospace"),
                FontSize = 11,
            });
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Canvas.SetLeft(panel, 16);
            Canvas.SetTop(panel, 16);
            layer.Children.Add(panel);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            panel.Arrange(new Rect(panel.DesiredSize));
        });
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        await Task.Delay(120);

        var colored = new bool[samples.Length];
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var w = (int)Math.Round(Bounds.Width);
            var h = (int)Math.Round(Bounds.Height);
            if (w <= 0 || h <= 0) return;
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new PixelSize(w, h), new Vector(96, 96));
            bitmap.Render(this);
            var stride = w * 4;
            var handle = Marshal.AllocHGlobal(stride * h);
            var buffer = new byte[stride * h];
            try
            {
                bitmap.CopyPixels(new PixelRect(0, 0, w, h), handle, stride * h, stride);
                Marshal.Copy(handle, buffer, 0, buffer.Length);
            }
            finally
            {
                Marshal.FreeHGlobal(handle);
            }

            for (var i = 0; i < chips.Length; i++)
            {
                var origin = chips[i].TranslatePoint(new Point(ChipW / 2.0, ChipH / 2.0), this);
                if (origin is not { } point) continue;
                var x = (int)Math.Round(point.X);
                var y = (int)Math.Round(point.Y);
                if (x < 0 || y < 0 || x >= w || y >= h) continue;
                var offset = (y * w + x) * 4;
                // BGRA; tolerate a few units of rounding.
                colored[i] = Math.Abs(buffer[offset + 2] - samples[i].Color.R) <= 6 &&
                             Math.Abs(buffer[offset + 1] - samples[i].Color.G) <= 6 &&
                             Math.Abs(buffer[offset] - samples[i].Color.B) <= 6;
            }
        });

        for (var i = 0; i < samples.Length; i++)
            lines.Add($"[ST1.{samples[i].Name}] d3.{samples[i].Name} ok={colored[i]} " +
                      $"expected={samples[i].Color.R:X2}{samples[i].Color.G:X2}{samples[i].Color.B:X2}");

        var emojiOk = GraphemeTruncation.DisplayWidth(emoji) <= width &&
                      emoji.EndsWith('\u2026') && GraphemeTruncation.DisplayWidth(emoji) > 0;
        var combiningOk = GraphemeTruncation.DisplayWidth(combining) <= width &&
                          !combining.Contains('\uFFFD');
        var cjkOk = GraphemeTruncation.DisplayWidth(cjk) <= width && cjk.EndsWith('\u2026');
        lines.Add($"[ST2.emoji] d5.emoji ok={emojiOk} width={GraphemeTruncation.DisplayWidth(emoji)} text='{emoji}'");
        lines.Add($"[ST2.combining] d5.combining ok={combiningOk} width={GraphemeTruncation.DisplayWidth(combining)} text='{combining}'");
        lines.Add($"[ST2.cjk] d5.cjk ok={cjkOk} width={GraphemeTruncation.DisplayWidth(cjk)} text='{cjk}'");

        await ShotAsync(dir, "90-state-tokens");
        lines.Add("[ST3] d5.sample-shot ok=" + File.Exists(Path.Combine(dir, "90-state-tokens.png")));

        await Dispatcher.UIThread.InvokeAsync(() => layer.Children.Remove(panel));
        WriteProbe(dir, "90-state-tokens.probe.txt", lines);
    }
}
#endif
