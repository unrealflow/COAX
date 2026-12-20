#if COAX_PROBE
using Avalonia.Threading;
using Coax.Desktop.Services;

namespace Coax.Desktop.Views;

/// <summary>
/// F3 取证（<c>COAX_PROBE_ATTENTION=1</c>）：会话 / 终端 / 权限等待三类来源同时入收件箱时，
/// 侧栏徽标、汇总文案与任务栏判据读同一个计数；在屏条目即时清除。
/// </summary>
public partial class MainWindow
{
    private async Task RunAttentionProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        void Add(string text) => lines.Add(text);

        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Add("[AT0] vm=<null>");
            WriteProbe(dir, "91-attention.probe.txt", lines);
            return;
        }

        var cwd = vm.Cwd;
        var inbox = AttentionService.Shared;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            inbox.Reset();
            inbox.Raise(new AttentionEntry(cwd, "session:probe", AttentionKind.Done, 1));
            inbox.Raise(new AttentionEntry(cwd, "terminal:probe", AttentionKind.Done, 2));
            inbox.Raise(new AttentionEntry(cwd, "session:probe-permission", AttentionKind.Permission, 3));
            vm.Sidebar.RefreshAttention();
        });
        await Task.Delay(80);

        var three = await Dispatcher.UIThread.InvokeAsync(() =>
            (vm.AttentionCount, inbox.Count, vm.AttentionCountText, vm.AttentionSummary));
        var sameCount = three.Item1 == 3 && three.Item2 == 3;
        Add($"[AT1] d3-sources same={sameCount} sidebar={three.Item1} inbox={three.Item2} " +
            $"text='{three.Item3}' summary='{three.Item4.Replace('\n', '|')}'");

        // 在屏即已读：同键重放 OnScreen=true 直接移除条目；其余两类保留。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            inbox.Raise(new AttentionEntry(cwd, "session:probe", AttentionKind.Done, 4, OnScreen: true));
            vm.Sidebar.RefreshAttention();
        });
        await Task.Delay(60);
        var onScreen = await Dispatcher.UIThread.InvokeAsync(() => (vm.AttentionCount, inbox.Count));
        Add($"[AT2] on-screen-read ok={onScreen.Item1 == 2 && onScreen.Item2 == 2} " +
            $"sidebar={onScreen.Item1} inbox={onScreen.Item2}");

        // 任务栏判据与侧栏同源：失焦 + 开关打开时按 inbox Count 决定是否闪。
        var wouldFlash = await Dispatcher.UIThread.InvokeAsync(() => inbox.Count > 0 && vm.HasAttention);
        Add($"[AT3] taskbar-same-source ok={wouldFlash} inbox={inbox.Count} hasAttention={vm.HasAttention}");

        // 清除本工作区后归零。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            inbox.DismissWorkspace(cwd);
            vm.Sidebar.RefreshAttention();
        });
        await Task.Delay(60);
        var cleared = await Dispatcher.UIThread.InvokeAsync(() => (vm.AttentionCount, vm.HasAttention, vm.AttentionCountText));
        Add($"[AT4] dismiss-workspace ok={cleared.Item1 == 0 && !cleared.Item2} " +
            $"sidebar={cleared.Item1} has={cleared.Item2} text='{cleared.Item3}'");

        inbox.Reset();
        WriteProbe(dir, "91-attention.probe.txt", lines);
    }
}
#endif
