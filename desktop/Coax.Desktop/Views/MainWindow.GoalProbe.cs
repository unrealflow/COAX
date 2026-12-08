using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 用户消息 Goal 开关的四态取证（<c>COAX_PROBE_GOAL=1</c>）。
/// <para>
/// 走生产路径：命令 <c>ToggleMessageGoalCommand</c> 与回路的 <c>PauseGoal / ResumeGoal / MarkDone</c>，
/// 每次切换后回读该行的 <c>GoalStatus</c>、Goal 键的实际几何与 opacity，并落整窗图 + 布局树。
/// 静默运行（配合 <c>--shot-quiet</c>），不注入鼠标、不抢前台；hover 态无法在无头桌面上触发，
/// 报告里只声明「样式已编译进产物」。
/// </para>
/// </summary>
public partial class MainWindow
{
    private const string GoalProbeFile = "70-goal.probe.txt";

    private async Task RunGoalProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new StringBuilder();
        report.AppendLine("# Coax 用户消息 Goal 四态取证");
        report.AppendLine($"dir={dir}");

        // 等一个可设目标的真实用户回合（mock 的 --autorun 消息带 u{n}）。
        UserRow? row = null;
        for (var i = 0; i < 150 && row is null; i++)
        {
            row = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<UserRow>().LastOrDefault(r => r.CanBeGoal));
            if (row is null) await Task.Delay(200);
        }
        if (_vm is null || row is null)
        {
            report.AppendLine("no goal-able user row");
            await CaptureAsync("70-goal-none", report);
            File.WriteAllText(Path.Combine(dir, GoalProbeFile), report.ToString());
            return;
        }

        // 等 mock 回合收尾再量：流式追加会推动会话流，四态截图之间布局必须稳定。
        for (var i = 0; i < 300; i++)
        {
            var idle = await Dispatcher.UIThread.InvokeAsync(() => _vm is { IsBusy: false });
            if (idle) break;
            await Task.Delay(200);
        }
        await Task.Delay(500);

        // 用户提示在会话流顶部：滚到顶让气泡进入视口。
        await ScrollToAsync(0);
        await SettleAsync();

        report.AppendLine(await GoalReadoutAsync(row, "none"));
        await CaptureAsync("70-goal-none", report);

        // Active（mock 没有 reviewer 载体：目标保持 active 并显示「无可用 Reviewer」提示）。
        await Dispatcher.UIThread.InvokeAsync(() => _vm.ToggleMessageGoalCommand.Execute(row));
        await SettleAsync();
        report.AppendLine(await GoalReadoutAsync(row, "active"));
        await CaptureAsync("70-goal-active", report);

        // Paused：轮次用尽。
        await Dispatcher.UIThread.InvokeAsync(() => _vm.ProbeReviewLoop.PauseGoal("MAX_ROUNDS"));
        await SettleAsync();
        report.AppendLine(await GoalReadoutAsync(row, "paused"));
        await CaptureAsync("70-goal-paused", report);

        // Done：恢复后 PASS。
        await Dispatcher.UIThread.InvokeAsync(() => _vm.ProbeReviewLoop.ResumeGoal());
        await Dispatcher.UIThread.InvokeAsync(() => _vm.ProbeReviewLoop.MarkDone());
        await SettleAsync();
        report.AppendLine(await GoalReadoutAsync(row, "done"));
        await CaptureAsync("70-goal-done", report);

        // Cancelled：再点同一个目标（Done → Cancelled）。
        await Dispatcher.UIThread.InvokeAsync(() => _vm.ToggleMessageGoalCommand.Execute(row));
        await SettleAsync();
        report.AppendLine(await GoalReadoutAsync(row, "cancelled"));
        await CaptureAsync("70-goal-cancelled", report);

        File.WriteAllText(Path.Combine(dir, GoalProbeFile), report.ToString());
    }

    private async Task<string> GoalReadoutAsync(UserRow row, string stage) =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var buttons = this.GetVisualDescendants().OfType<Button>()
                .Where(b => ReferenceEquals(b.DataContext, row))
                .Where(b => b.Classes.Contains("msgGoal") || b.Classes.Contains("msgCopy"))
                .Select(b =>
                {
                    var origin = b.TranslatePoint(new Point(0, 0), this) ?? default;
                    var cls = b.Classes.Contains("msgGoal") ? "msgGoal" : "msgCopy";
                    return (cls, x: origin.X, y: origin.Y,
                        size: $"{b.Bounds.Width:0}x{b.Bounds.Height:0}", b.Opacity);
                })
                .OrderBy(t => t.x)
                .ToList();
            var order = string.Join(" -> ", buttons.Select(b => $"{b.cls}@{b.x:0}"));
            var goal = buttons.FirstOrDefault(b => b.cls == "msgGoal");
            return $"{stage}: status={row.GoalStatus} hint='{row.GoalHint}' tip='{row.GoalTip}' " +
                   $"order=[{order}] goal=(x={goal.x:0} y={goal.y:0} w={goal.size} opacity={goal.Opacity:0.00})";
        });
}
