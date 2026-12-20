#if COAX_PROBE
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Coax.Desktop.Views;

/// <summary>
/// D3 / 真实壁纸取证（<c>COAX_PROBE_WALLPAPER=1</c>）：进程内生成一张渐变 PNG，
/// 走与主题包相同的 <see cref="ShellTheme.ApplyProbeWallpaper"/> 解码与 cover 摆位，
/// 断言两层（会话区 / 主区）拿到 <c>ImageBrush</c> 且透明度生效，留一张同位置截图。
/// </summary>
public partial class MainWindow
{
    private async Task RunWallpaperProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        void Add(string text) => lines.Add(text);

        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Add("[WP0] vm=<null>");
            WriteProbe(dir, "92-wallpaper.probe.txt", lines);
            return;
        }

        var png = Path.Combine(Path.GetTempPath(), "coax-wallpaper-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                using var bitmap = new RenderTargetBitmap(new PixelSize(320, 180), new Vector(96, 96));
                var art = new Border
                {
                    Width = 320,
                    Height = 180,
                    Background = new LinearGradientBrush
                    {
                        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                        GradientStops =
                        {
                            new GradientStop(Color.Parse("#FFC2185B"), 0),
                            new GradientStop(Color.Parse("#FF1E88E5"), 1),
                        },
                    },
                };
                art.Measure(new Size(320, 180));
                art.Arrange(new Rect(0, 0, 320, 180));
                bitmap.Render(art);
                bitmap.Save(png, PngBitmapEncoderOptions.Default);
            });

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.Theme.ApplyProbeWallpaper(png, 1.0);
                if (FindNamed<Border>("ChatWallpaperLayer") is { } chat)
                    vm.Theme.UpdateChatWallpaperGeometry(chat.Bounds.Width, chat.Bounds.Height);
                if (FindNamed<Border>("MainWallpaperLayer") is { } main)
                    vm.Theme.UpdateMainWallpaperGeometry(main.Bounds.Width, main.Bounds.Height);
            });
            await Task.Delay(900);

            var state = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var chat = FindNamed<Border>("ChatWallpaperLayer");
                var main = FindNamed<Border>("MainWallpaperLayer");
                return (
                    vm.WallpaperBrush is ImageBrush,
                    vm.WorkersWallpaperBrush is ImageBrush,
                    chat?.Background is ImageBrush,
                    main?.Background is ImageBrush,
                    vm.WallpaperOpacity,
                    chat?.Bounds.Width ?? 0,
                    main?.Bounds.Width ?? 0);
            });
            var ok = state.Item1 && state.Item2 && state.Item3 && state.Item4 &&
                     state.Item5 > 0.9 && state.Item6 > 100 && state.Item7 > 100;
            Add($"[WP1] d3.real-wallpaper ok={ok} vmChat={state.Item1} vmMain={state.Item2} " +
                $"chatBrush={state.Item3} mainBrush={state.Item4} opacity={state.Item5:0.00} " +
                $"chatW={state.Item6:0.0} mainW={state.Item7:0.0} png={new FileInfo(png).Length}B");

            await ShotAsync(dir, "92-wallpaper");
            Add("[WP2] d3.sample-shot ok=" + File.Exists(Path.Combine(dir, "92-wallpaper.png")));
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.Theme.ClearProbeWallpaper());
            try { File.Delete(png); } catch (Exception) { /* 临时 PNG 清理 */ }
        }

        WriteProbe(dir, "92-wallpaper.probe.txt", lines);
    }
}
#endif
