#if COAX_PROBE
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
        report.AppendLine(TooltipReadout());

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

        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.GoalOpen = true; });
        await SettleAsync();
        report.AppendLine(await GoalPanelReadoutAsync());
        await CaptureAsync("70-goal-panel", report);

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

        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.GoalOpen = false; });

        File.WriteAllText(Path.Combine(dir, GoalProbeFile), report.ToString());
    }

    /// <summary>浮层取证：Goal 分区真实渲染出目标行（用户气泡上设的目标不再只存在于行状态里）。</summary>
    private async Task<string> GoalPanelReadoutAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var panel = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "ChatGoalPanel");
            var row = this.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Classes.Contains("goalRow"));
            var rowText = this.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("goalRowText"));
            var state = this.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("goalStateText"));
            var pill = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "ChatPlanPill");
            var pillText = this.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("planPill") && t.IsEffectivelyVisible);
            return $"panel: open={_vm?.GoalOpen} visible={panel?.IsEffectivelyVisible} " +
                   $"size={(panel is null ? "-" : $"{panel.Bounds.Width:0}x{panel.Bounds.Height:0}")} " +
                   $"goalRow={(row is null ? "missing" : $"{row.Bounds.Width:0}x{row.Bounds.Height:0}")} " +
                   $"text='{rowText?.Text}' state='{state?.Text}' " +
                   $"pillVisible={pill?.IsEffectivelyVisible} pillText='{pillText?.Text}'";
        });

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
            var bubble = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => ReferenceEquals(b.DataContext, row) && b.Classes.Contains("bubble"));
            var bubbleCls = bubble is null ? "missing" : string.Join(",", bubble.Classes);
            var fill = bubble?.Background is Avalonia.Media.ISolidColorBrush fb ? fb.Color.ToString() : "-";
            var edge = bubble?.BorderBrush is Avalonia.Media.ISolidColorBrush eb ? eb.Color.ToString() : "-";
            // 标签与圆点走样式覆盖（不是本地值）：回读实际前景 / 填充，防止同优先级样式被后写的压住。
            var label = this.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t =>
                ReferenceEquals(t.DataContext, row) && t.Classes.Contains("bubbleLabel"));
            var labelFg = label?.Foreground is Avalonia.Media.ISolidColorBrush lf ? lf.Color.ToString() : "-";
            var dot = this.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().FirstOrDefault(el =>
                ReferenceEquals(el.DataContext, row) && el.Classes.Contains("userMark"));
            var dotFill = dot?.Fill is Avalonia.Media.ISolidColorBrush df ? df.Color.ToString() : "-";
            var vm = _vm!;
            var text = vm.GoalText.Length > 28 ? vm.GoalText[..28] + "…" : vm.GoalText;
            return $"{stage}: status={row.GoalStatus} hint='{row.GoalHint}' tip='{row.GoalTip}' " +
                   $"order=[{order}] goal=(x={goal.x:0} y={goal.y:0} w={goal.size} opacity={goal.Opacity:0.00}) " +
                   $"bubble=[{bubbleCls}] fill={fill} edge={edge} labelFg={labelFg} dot={dotFill} " +
                   $"panel=[{vm.GoalPanelTitle}] state='{vm.GoalStateLabel}' text='{text}' hasGoal={vm.HasGoal}";
        });

    /// <summary>工具提示配色的可读性证据：回读资源，按 WCAG 相对亮度算对比度。</summary>
    private static string TooltipReadout()
    {
        var app = Application.Current;
        if (app is null || !app.TryFindResource("CoaxToolTipBg", out var b) || b is not Avalonia.Media.ISolidColorBrush bg ||
            !app.TryFindResource("CoaxFg", out var f) || f is not Avalonia.Media.ISolidColorBrush fg)
            return "tooltip: resources missing";
        var bc = bg.Color;
        var fc = fg.Color;
        static double Luminance(Avalonia.Media.Color c)
        {
            static double Ch(byte v)
            {
                var s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }
        var l1 = Luminance(bc);
        var l2 = Luminance(fc);
        var ratio = (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
        return $"tooltip: bg=#{bc.A:X2}{bc.R:X2}{bc.G:X2}{bc.B:X2} fg=#{fc.A:X2}{fc.R:X2}{fc.G:X2}{fc.B:X2} " +
               $"contrast={ratio:0.00}:1";
    }
}
#endif
