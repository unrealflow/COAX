#if COAX_PROBE
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services.Orchestrator;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 编排状态面板探针（<c>COAX_PROBE_ORC=1</c>）：把一份运行中的编排快照挂到 Goal/Plan 浮层，
/// 在真实宿主里核对 DataTemplate 已实例化、步骤行有非零几何、折叠胶囊显示进度。
/// 报告写 <c>82-orchestrator-panel.probe.txt</c>（<c>--shot</c> 目录或 <c>COAX_PROBE_ORC_OUT</c>）。
/// 静默运行（配合 <c>--shot-quiet</c>），不抢前台。
/// </summary>
public partial class MainWindow
{
    private const string OrcProbeTrigger = "COAX_PROBE_ORC";
    private const string OrcProbeOut = "COAX_PROBE_ORC_OUT";
    private const string OrcProbeExit = "COAX_PROBE_ORC_EXIT";
    private const string OrcProbeFile = "82-orchestrator-panel.probe.txt";

    /// <summary>由 <c>MainWindow</c> 的静态构造函数调用（一个类型只能有一个静态构造函数）。</summary>
    private static void OrchestratorPanelProbeWire()
    {
        if (Environment.GetEnvironmentVariable(OrcProbeTrigger) != "1") return;
        try
        {
            Dispatcher.UIThread.Post(() => _ = OrcProbeBootstrapAsync(), DispatcherPriority.Background);
        }
        catch (Exception)
        {
            // 非 Avalonia 宿主：探针不接。
        }
    }

    private static string OrcProbeDir()
    {
        var dir = Environment.GetEnvironmentVariable(OrcProbeOut);
        if (string.IsNullOrWhiteSpace(dir)) dir = Program.ShotDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Path.GetTempPath(), "coax-orc-probe-" + Guid.NewGuid().ToString("N")[..8]);
        return Path.GetFullPath(dir);
    }

    private static void WriteOrcProbeReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, OrcProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响应用退出。
        }
    }

    private static async Task OrcProbeBootstrapAsync()
    {
        var dir = OrcProbeDir();
        Directory.CreateDirectory(dir);
        Console.WriteLine("[orc-probe] out=" + dir);
        try
        {
            for (var i = 0; i < 900; i++)
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                        { MainWindow: MainWindow window } &&
                    window._vm is { } vm && !string.IsNullOrWhiteSpace(vm.Cwd))
                {
                    try
                    {
                        await window.RunOrcProbeAsync(vm, dir);
                    }
                    catch (Exception ex)
                    {
                        WriteOrcProbeReport(dir,
                            "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                            (ex.StackTrace ?? "") + "\n");
                    }
                    finally
                    {
                        // 与 --shot 并用时让取证流程自己收尾（提前关窗会截不到图）。
                        if (Environment.GetEnvironmentVariable(OrcProbeExit) == "1")
                            Dispatcher.UIThread.Post(window.Close);
                    }
                    return;
                }
                await Task.Delay(100);
            }
            WriteOrcProbeReport(dir, "[FATAL] 120 s 内没有等到 MainWindow 的 VM\n");
        }
        catch (Exception ex)
        {
            WriteOrcProbeReport(dir, "[FATAL] bootstrap " + ex.GetType().Name + ": " + ex.Message + "\n");
        }
    }

    private async Task RunOrcProbeAsync(MainWindowViewModel vm, string dir)
    {
        string[] titles =
        [
            "主任务：落地设置页分组",
            "方案：分组信息架构",
            "实施：改动设置页",
        ];
        var card = new OrchestratorPanelViewModel();
        card.Apply(new OrchestratorRunState(
            "op-probe", "把设置页改成分组", "把设置页改成分组",
            OrchestratorStatus.Running, "主任务已完成，等待次要任务结算", "主任务结果",
            null, DateTimeOffset.UtcNow,
            [
                new OrchestratorStatusStep("primary", titles[0], "primary", true, "done"),
                new OrchestratorStatusStep("design", titles[1], "designer", false, "done"),
                new OrchestratorStatusStep("dev", titles[2], "developer", false, "running"),
            ],
            0));

        vm.ShowOrchestratorPanelForProbe(card);
        // 两次布局：一次让浮层显示，一次让 ItemsControl 生成步骤行。
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Task.Delay(400);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);

        var visualRoot = (Visual)this;
        var texts = visualRoot.GetVisualDescendants().OfType<TextBlock>().ToList();
        var content = visualRoot.GetVisualDescendants().OfType<ContentControl>()
            .FirstOrDefault(c => ReferenceEquals(c.Content, card));

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# 编排状态面板探针");
        sb.AppendLine($"vm.HasOrchestratorPanel={vm.HasOrchestratorPanel} HasPlan={vm.HasPlan} GoalOpen={vm.GoalOpen}");
        sb.AppendLine($"cardContent={(content is null ? "missing" : "found")} " +
                      $"bounds={(content is null ? "-" : $"{content.Bounds.Width:0}x{content.Bounds.Height:0}")}");

        var header = texts.FirstOrDefault(t => t.Text == "编排状态");
        Check(sb, "HEADER", header is not null && header.Bounds.Height > 0,
            header is null ? "missing" : $"{header.Bounds.Width:0}x{header.Bounds.Height:0}");

        for (var i = 0; i < titles.Length; i++)
        {
            var title = texts.FirstOrDefault(t => t.Text == titles[i]);
            Check(sb, "STEP-" + (i + 1), title is not null && title.Bounds.Width > 0 && title.Bounds.Height > 0,
                title is null ? "missing" : $"{title.Bounds.Width:0}x{title.Bounds.Height:0}");
        }

        var pill = texts.FirstOrDefault(t => t.Text == "编排 2/3");
        Check(sb, "PILL", pill is not null && pill.Bounds.Height > 0,
            pill is null ? "missing" : $"{pill.Bounds.Width:0}x{pill.Bounds.Height:0}");

        var statusChip = texts.FirstOrDefault(t => t.Text == "运行中");
        Check(sb, "STATUS-CHIP", statusChip is not null && statusChip.Bounds.Height > 0,
            statusChip is null ? "missing" : $"{statusChip.Bounds.Width:0}x{statusChip.Bounds.Height:0}");

        // 后台工作区的快照也必须落到它自己的卡上（F-ORC-12）：推送不能按当前工作区过滤，
        // 也不能改动当前工作区正在显示的面板。
        var bgCard = new OrchestratorPanelViewModel();
        var background = vm.ProbeCreateBackgroundWorkspace("probe-bg", bgCard);
        vm.ProbeApplyOrchestratorState(background, new OrchestratorRunState(
            "op-bg", "后台目标", "后台目标", OrchestratorStatus.Running, "后台运行中", "后台结果",
            null, DateTimeOffset.UtcNow,
            [new OrchestratorStatusStep("primary", "后台主任务", "primary", true, "done")], 0));
        Check(sb, "BG-SNAPSHOT",
            bgCard.Status == "running" && bgCard.PlanId == "op-bg"
            && ReferenceEquals(vm.OrchestratorPanel, card),
            $"status={bgCard.Status} plan={bgCard.PlanId} current={ReferenceEquals(vm.OrchestratorPanel, card)}");

        // 后台工作区的复核回路必须绑定它自己的 worker 池：编排 FAIL 可能来自后台工作区，
        // 不能串用当前视图那一份（F-RL-12 / 后台 FAIL 闭环）。
        var bgRuntime = vm.ProbeEnsureRuntime(background);
        var bgLoop = vm.ProbeCreateReviewLoop(background);
        var ownsPool = ReferenceEquals(bgLoop.WorkersForProbe, bgRuntime.Workers);
        var distinctPool = !ReferenceEquals(bgLoop.WorkersForProbe, vm.ProbeCurrentWorkers);
        Check(sb, "BG-REVIEWLOOP-OWNER", ownsPool && distinctPool,
            $"own={ownsPool} distinct={distinctPool}");

        var report = sb.ToString();
        Console.Write(report);
        WriteOrcProbeReport(dir, report);
    }

    private static void Check(System.Text.StringBuilder sb, string tag, bool ok, string detail) =>
        sb.AppendLine($"[{tag}] {(ok ? "PASS" : "FAIL")} {detail}");
}
#endif
