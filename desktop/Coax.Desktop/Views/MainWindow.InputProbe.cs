#if COAX_PROBE
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 键盘链路取证（<c>COAX_PROBE_INPUT=1</c>）：焦点是否落在 <see cref="TerminalKeySink"/>、
/// TextInput 与 KeyDown 能否经 sink 进入 ConPTY 并在屏幕上回显。其余终端探针直接调
/// <c>TerminalViewModel.SendRaw</c>，绕过了这一段，本探针专门补这个缺口。
/// </summary>
public partial class MainWindow
{
    private const string InputProbeFile = "67-input-path.probe.txt";

    private async Task RunInputPathProbeAsync(string dir)
    {
        var path = Path.Combine(dir, InputProbeFile);
        var lines = new List<string>();
        void Add(string s)
        {
            lines.Add(s);
            try { File.AppendAllText(path, s + "\n"); } catch { /* 取证目录不可写时只保留内存行 */ }
        }
        try { File.WriteAllText(path, ""); } catch { /* 同上 */ }

        TerminalTabRow? row = null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            row = _vm?.Terminals.FirstOrDefault(t => t.Id == _vm.ActiveTerminalId)
                  ?? _vm?.Terminals.FirstOrDefault();
            row?.Terminal.EnsureStarted();
        });
        if (row is null)
        {
            Add("[IN0] no terminal tab");
            return;
        }
        Add($"[IN0] tab={row.Id} running={row.Terminal.Running} focus={FocusLabel()}");
        await Task.Delay(1500);
        Add($"[IN1] running={row.Terminal.Running} diag={row.Terminal.HostDiagnostics} focus={FocusLabel()}");

        TerminalPanel? panel = null;
        TerminalKeySink? sink = null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            panel = this.GetVisualDescendants().OfType<TerminalPanel>()
                .FirstOrDefault(p => ReferenceEquals(p.DataContext, row!.Terminal));
            sink = panel?.FindControl<TerminalKeySink>("TermKeySink");
        });
        if (sink is null)
        {
            Add($"[IN2] sink missing panelFound={panel is not null}");
            return;
        }

        var focusedBefore = FocusLabel();
        var focusOk = await Dispatcher.UIThread.InvokeAsync(() => sink!.Focus());
        var focusedAfter = FocusLabel();
        Add($"[IN2] panelVisible={panel!.IsEffectivelyVisible} sinkVisible={sink.IsEffectivelyVisible} " +
            $"sinkEnabled={sink.IsEffectivelyEnabled} sinkFocusable={sink.Focusable} focusOk={focusOk} " +
            $"before='{focusedBefore}' after='{focusedAfter}'");

        // 1) TextInput 直达 sink（与操作系统投递的文本同一条路径）。
        var mark = "COAXIN" + Environment.TickCount64 % 100000;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            sink!.RaiseEvent(new TextInputEventArgs
            {
                RoutedEvent = InputElement.TextInputEvent,
                Source = sink,
                Text = mark,
            });
        });
        Add($"[IN3] textInputRaised mark={mark} sinkTextLen={sink.Text?.Length ?? -1}");
        await Task.Delay(400);

        // 2) KeyDown 直达 sink：Enter 应转成 \r 并由 sink 吃掉。
        var enterHandled = false;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var key = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Source = sink,
                Key = Key.Enter,
            };
            sink!.RaiseEvent(key);
            enterHandled = key.Handled;
        });
        Add($"[IN3b] enterHandled={enterHandled}");

        await Task.Delay(1500);
        var text = await Dispatcher.UIThread.InvokeAsync(() => row!.Terminal.PlainText);
        Add($"[IN4] screenHasMark={text.Contains(mark, StringComparison.Ordinal)} " +
            $"screenLen={text.Length} running={row.Terminal.Running} focus={FocusLabel()}");
        Add("RESULT: " + (text.Contains(mark, StringComparison.Ordinal) ? "PASS" : "FAIL"));
    }
}
#endif
