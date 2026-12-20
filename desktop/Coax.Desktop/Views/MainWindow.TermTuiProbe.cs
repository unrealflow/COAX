#if COAX_PROBE
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.ViewModels;
using Iciclecreek.Terminal;

namespace Coax.Desktop.Views;

/// <summary>
/// 终端滚动条与 TUI（全屏程序）取证（<c>COAX_PROBE_TERM_TUI=1</c>）：新建页签量滚动区
/// extent / viewport / offset 与滚动条可见性；再在页签里起真实 TUI（默认 <c>grok</c>），
/// 记录备用屏标志、行数与网格文本，确认全屏程序的绘制是否落到行集合上。
/// 探针只在进程内跑，配合 <c>--shot-quiet</c> 使用时不弹窗、不抢焦点、不注入鼠标。
/// </summary>
public partial class MainWindow
{
    private const string TermTuiProbeFile = "68-term-tui.probe.txt";

    private async Task RunTermTuiProbeAsync(string dir)
    {
        var lines = new List<string>();
        void Add(string s)
        {
            lines.Add(s);
            try { File.AppendAllText(Path.Combine(dir, TermTuiProbeFile), s + "\n"); } catch { }
        }
        try { File.WriteAllText(Path.Combine(dir, TermTuiProbeFile), ""); } catch { }

        // 探针由首帧触发，VM 在窗口 Opened 后按 Background 优先级接管：先等一拍再取。
        var vm = _vm;
        for (var i = 0; i < 100 && vm is null; i++)
        {
            await Task.Delay(100);
            vm = _vm;
        }
        if (vm is null)
        {
            Add("[TUI0] vm=<null>");
            return;
        }

        // 可选：按指定窗口尺寸取证（默认沿用恢复后的布局）。终端网格由面板宽度换算，
        // 窄窗只会看到 grok 的窄排版，量不到常见宽度下的画面。
        var wantWidth = int.TryParse(Environment.GetEnvironmentVariable("COAX_PROBE_TUI_WIDTH"), out var pw) ? pw : 0;
        var wantHeight = int.TryParse(Environment.GetEnvironmentVariable("COAX_PROBE_TUI_HEIGHT"), out var ph) ? ph : 0;
        if (wantWidth > 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Width = wantWidth;
                if (wantHeight > 0) Height = wantHeight;
            });
            await Task.Delay(700);
            Add($"[TUI1e] window={ClientSize.Width:0.#}x{ClientSize.Height:0.#}");
        }

        foreach (var row in vm.Terminals.ToList()) await CloseTabWithConfirmAsync(vm, row.Id);
        await Task.Delay(200);
        await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
        if (vm.Terminals.Count == 0)
        {
            Add("[TUI0] 新建页签失败");
            return;
        }
        var tab = vm.Terminals[^1];
        await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.EnsureStarted());
        await WaitTailAsync(tab.Terminal, _ => true, 15000, 20);
        await Task.Delay(800);

        var panel = this.GetVisualDescendants().OfType<TerminalPanel>()
            .FirstOrDefault(p => ReferenceEquals(p.DataContext, tab.Terminal));
        if (panel is null)
        {
            Add("[TUI0] 终端面板未挂上");
            return;
        }
        // 控件模式读控件的视口 / 缓冲；只有旧面板（COAX_TERMINAL_LEGACY=1）才有自绘滚动区。
        var control = panel.Control;
        var scroller = panel.FindControl<ScrollViewer>("TermScroller");
        string ScrollNow() => control is not null
            ? ControlGeometry(control)
            : scroller is not null ? ScrollGeometry(scroller) + $" cellH={CellH(panel):0.###}" : "n/a";

        Add($"[TUI1] newTerm tab={tab.Id} running={tab.Terminal.Running} " +
            $"lines={tab.Terminal.Lines.Count} plainLen={tab.Terminal.PlainText.Length} " +
            $"hasOutput={tab.Terminal.HasOutput} alt={tab.Terminal.AlternateScreen}");
        Add($"[TUI1b] scroll {ScrollNow()}");
        Add($"[TUI1c] grid={tab.Terminal.GridText}");
        Add("[TUI1f] " + (control is null
            ? "ctl=<null>"
            : $"ctl bounds={control.Bounds.Width:0.#}x{control.Bounds.Height:0.#} " +
              $"char={control.CharWidth:0.##}x{control.CharHeight:0.##} " +
              $"grid={control.Terminal.Cols}x{control.Terminal.Rows} host={tab.Terminal.HostDiagnostics}"));
        var rowView = panel.GetVisualDescendants().OfType<Controls.TerminalRowView>().FirstOrDefault();
        if (rowView is not null)
        {
            var items = panel.FindControl<ItemsControl>("TermItems");
            Add($"[TUI1d] rowBounds={rowView.Bounds.Height:0.###} rowDesired={rowView.DesiredSize.Height:0.###} " +
                $"rowLineH={RowLineH(rowView):0.###} itemsDesired={items?.DesiredSize.Height:0.###}");
        }
        await ShotAsync(dir, "68-term-new-empty");

        // 真实 TUI：默认 grok（可用 COAX_PROBE_TUI_CMD 换程序，取值按原样写入 shell）。
        var cmd = Environment.GetEnvironmentVariable("COAX_PROBE_TUI_CMD");
        if (string.IsNullOrWhiteSpace(cmd)) cmd = "grok";
        var dumpPath = Environment.GetEnvironmentVariable("COAX_DUMP_PTY");
        long DumpSize() => dumpPath is { Length: > 0 } && File.Exists(dumpPath)
            ? new FileInfo(dumpPath).Length
            : -1;
        // 输出文件是跨页签累计的：记基线，报告本页签真正收到的字节数（卡住时区分「grok 没画」与「泵没读」）。
        var dumpBase = DumpSize();
        await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.SendRaw(cmd + "\r"));

        var firstAltMs = -1L;
        var firstInkMs = -1L;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var step = 0; step < 100; step++)
        {
            await Task.Delay(250);
            var (altNow, inkNow) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var text = tab.Terminal.PlainText;
                var ink = 0;
                foreach (var ch in text)
                    if (ch != ' ' && ch != '\n' && ch != '\r') ink++;
                return (tab.Terminal.AlternateScreen, ink);
            });
            if (altNow && firstAltMs < 0) firstAltMs = clock.ElapsedMilliseconds;
            if (inkNow > 0 && firstInkMs < 0) firstInkMs = clock.ElapsedMilliseconds;
            if (step % 8 == 0)
                Add($"[TUI2p] t={clock.ElapsedMilliseconds}ms alt={altNow} ink={inkNow} " +
                    $"dump={DumpSize()} delta={DumpSize() - dumpBase}");
            if (firstInkMs >= 0 && altNow && inkNow >= 150) break;
        }
        Add($"[TUI2t] firstAltMs={firstAltMs} firstInkMs={firstInkMs} totalMs={clock.ElapsedMilliseconds} " +
            $"dumpBytes={DumpSize() - dumpBase}");
        Add($"[TUI2s] running={tab.Terminal.Running} status='{tab.Terminal.StatusText}' " +
            $"lines={tab.Terminal.Lines.Count}");

        // 首帧之后 TUI 还会继续刷（切 alt screen 的瞬间网格是空的）：等一拍再取最终画面。
        await Task.Delay(2500);

        var alt = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.AlternateScreen);
        var count = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.Lines.Count);
        var plain = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.PlainText);
        Add($"[TUI2] cmd='{cmd}' alt={alt} lines={count} plainLen={plain.Length}");
        Add("[TUI2g] " + (control is null
            ? "ctl=<null>"
            : $"ctl bounds={control.Bounds.Width:0.#}x{control.Bounds.Height:0.#} " +
              $"char={control.CharWidth:0.##}x{control.CharHeight:0.##} " +
              $"grid={control.Terminal.Cols}x{control.Terminal.Rows} host={tab.Terminal.HostDiagnostics}"));

        // 创建尺寸：第二个页签应直接按已排版面板的字符网格起 PTY（OpenConsole 的 --width/--height 对齐）。
        await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
        if (vm.Terminals.Count >= 2)
        {
            var second = vm.Terminals[^1];
            Add($"[TUI2h] secondTerm tab={second.Id} host={second.Terminal.HostDiagnostics}");
        }
        Add($"[TUI2b] scroll {await Dispatcher.UIThread.InvokeAsync(ScrollNow)}");
        var tail = plain.Split('\n')
            .Select(line => line.TrimEnd())
            .Where(line => line.Length > 0)
            .Take(40);
        Add("[TUI2c] screen:");
        foreach (var line in tail) Add("  | " + line);
        await ShotAsync(dir, "68-term-tui");

        // 可选：向 TUI 键入一段文本，确认按键真的进到 grok 的输入框（VS Code 里可以直接打字）。
        var keys = Environment.GetEnvironmentVariable("COAX_PROBE_TUI_KEYS");
        if (!string.IsNullOrEmpty(keys))
        {
            await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.SendRaw(keys));
            await Task.Delay(900);
            var typed = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.PlainText);
            Add($"[TUI2d] keys='{keys}' visible={typed.Contains(keys, StringComparison.Ordinal)} " +
                $"host={await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.HostDiagnostics)}");
            var typedTail = typed.Split('\n').Select(l => l.TrimEnd())
                .Where(l => l.Contains(keys, StringComparison.Ordinal)).Take(3);
            foreach (var line in typedTail) Add("  | " + line);
            await ShotAsync(dir, "68-term-tui-keys");
        }

        // 可选：运行中改窗口宽度。终端随布局 resize，grok 应按新网格重画且不丢备用屏。
        var resizeWidth = int.TryParse(Environment.GetEnvironmentVariable("COAX_PROBE_TUI_RESIZE"), out var rw) ? rw : 0;
        if (resizeWidth > 0)
        {
            var before = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.GridText);
            await Dispatcher.UIThread.InvokeAsync(() => Width = resizeWidth);
            await Task.Delay(1400);
            var after = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.GridText);
            var ink = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var count = 0;
                foreach (var ch in tab.Terminal.PlainText)
                    if (ch != ' ' && ch != '\n' && ch != '\r') count++;
                return count;
            });
            Add($"[TUI2e] resize {before} -> {after} ink={ink} " +
                $"alt={await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.AlternateScreen)} " +
                $"host={await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.HostDiagnostics)}");
            var resizedText = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.PlainText);
            Add("[TUI2f] screen:");
            foreach (var line in resizedText.Split('\n').Select(l => l.TrimEnd())
                         .Where(l => l.Length > 0).Take(40))
                Add("  | " + line);
            await ShotAsync(dir, "68-term-tui-resized");
        }

        // 退出 TUI，恢复页签可关闭状态。
        await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.SendRaw("\u001b"));
        await Task.Delay(400);
        await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.SendRaw("\u0003"));
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.SendRaw("\u0003exit\r"));
        await Task.Delay(600);
        Add($"[TUI3] exit alt={await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.AlternateScreen)} " +
            $"lines={await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.Lines.Count)}");
    }

    private static string ControlGeometry(TerminalControl control) =>
        $"ctl viewportY={control.ViewportY} maxScrollback={control.MaxScrollback} " +
        $"viewportLines={control.ViewportLines} bufferSize={control.BufferSize} " +
        $"alt={control.IsAlternateBuffer}";

    private static string ScrollGeometry(ScrollViewer scroller)
    {
        var bar = scroller.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(b => b.Orientation == Orientation.Vertical);
        var delta = scroller.Extent.Height - scroller.Viewport.Height;
        return $"extent={scroller.Extent.Height:0.#} viewport={scroller.Viewport.Height:0.#} " +
               $"offset={scroller.Offset.Y:0.#} delta={delta:0.#} " +
               $"barVisible={bar?.IsVisible} barMax={bar?.Maximum:0.#} barValue={bar?.Value:0.#}";
    }

    private static double CellH(TerminalPanel panel)
    {
        var field = typeof(TerminalPanel).GetField("_cellH",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return field?.GetValue(panel) is double value ? value : 0;
    }

    private static double RowLineH(Controls.TerminalRowView? row)
    {
        if (row is null) return 0;
        var field = typeof(Controls.TerminalRowView).GetField("_lineH",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return field?.GetValue(row) is double value ? value : 0;
    }
}
#endif
