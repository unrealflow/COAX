#if COAX_PROBE
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// D4 / PF1 取证（<c>COAX_PROBE_FREEZE=1</c>）：切走的工作区冻结全部已构造面板、保留构造结果，
/// 会话流照常接收行；闲置超过阈值的工作区释放重面板，切回后按需重建。
/// </summary>
public partial class MainWindow
{
    private async Task RunFreezeProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        void Add(string text) => lines.Add(text);

        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Add("[FZ0] vm=<null>");
            WriteProbe(dir, "64-freeze.probe.txt", lines);
            return;
        }

        var ws1 = vm.Cwd;
        var state1 = vm.ProbeWorkspaceAt(ws1);
        if (state1 is null)
        {
            Add($"[FZ0] state=<null> cwd='{ws1}'");
            WriteProbe(dir, "64-freeze.probe.txt", lines);
            return;
        }

        // PF1 冷启动构造数：VM 接管后、任何面板被显式打开之前的实测值（只记录本探针读数，不写死基线）。
        // 基线口径见 docs/design/done/2026-12-10-coax-refactor-plan.md §10.3 第 3 轮：
        // 以 00a5e40 编译产物 + COAX_START_TRACE 实测，基线冷启动同为 2 个面板
        // （filetree / fileviewer），因此旧的 eagerBaseline=5 说法作废；
        // PF1 的真实增量是失活超阈值释放与切回按需重建（下方 FZ3 / FZ4）。
        var coldStartCount = state1.ConstructedPanelCount;
        var coldStartPanels = string.Join(",", state1.ConstructedPanels());
        Add($"[FZ0b] pf1.coldstart constructed={coldStartCount} panels='{coldStartPanels}'");

        // PF1 首次激活构造：五个面板都在第一次访问时建出来。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _ = vm.FileTree;
            _ = vm.FileViewer;
            _ = vm.SourceControl;
            _ = vm.VpnPanel;
            _ = vm.AutomationPanel;
        });
        await Task.Delay(300);
        var panelsBefore = string.Join(",", state1.ConstructedPanels());
        var countBefore = state1.ConstructedPanelCount;
        Add($"[FZ1] constructed={countBefore} panels='{panelsBefore}' active={state1.IsActive}");
        Add($"[FZ1b] pf1.first-activation ok={countBefore == 5 && coldStartCount < countBefore} " +
            $"cold={coldStartCount} after={countBefore}");

        // 第二个工作区：进程内切换，不开新进程。
        var ws2 = Path.Combine(Path.GetTempPath(), "coax-freeze-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(ws2);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            WorkspaceLauncher.Remember(ws2);
            vm.RefreshWorkspacesCommand.Execute(null);
        });
        await Task.Delay(400);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws2, StringComparison.OrdinalIgnoreCase));
            vm.OpenWorkspaceCommand.Execute(row);
        });
        await Task.Delay(2500);

        var frozenLeaving = string.Join(",", state1.FreezeStates());
        var countLeaving = state1.ConstructedPanelCount;
        var allFrozen = state1.FreezeStates().All(s => s.EndsWith("=frozen", StringComparison.Ordinal));
        Add($"[FZ2] d4.leaving frozen={allFrozen} active={state1.IsActive} retained={countLeaving} " +
            $"panels='{frozenLeaving}' cwd='{vm.Cwd}'");

        // PF1 失活保留：切走不拆面板。
        var retainOk = countLeaving == countBefore;
        Add($"[FZ2b] pf1.retain ok={retainOk} before={countBefore} after={countLeaving}");

        // 会话流不冻结：后台会话仍接受新行（Rows 是模型写入路径，视图镜像只在活动时重排）。
        var liveSession = state1.ActiveSession;
        var rowsBefore = liveSession?.Rows.Count ?? -1;
        var updated = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (liveSession is null) return (false, -1);
            liveSession.Rows.Add(new UserRow("freeze-probe-row"));
            return (true, liveSession.Rows.Count);
        });
        var transcriptLive = liveSession is not null && updated.Item2 == rowsBefore + 1 &&
                             !typeof(IPaneFreezable).IsAssignableFrom(typeof(SessionRuntime));
        Add($"[FZ2c] d4.transcript-live ok={transcriptLive} rows {rowsBefore}->{updated.Item2} " +
            $"session={liveSession?.LocalId ?? "<null>"}");

        if (!Services.ProbeSummary.Fast)
        {
            await ShotAsync(dir, "64-freeze-inactive");
            await DumpTreeAsync(dir, "64-freeze-inactive");
        }

        // 闲置超过阈值：下一次离开别的任作区时释放 ws1 的重面板。
        state1.LastActiveUtc = DateTime.UtcNow.AddMinutes(-(WorkspaceState.HeavyPanelIdleMinutes + 1));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws1, StringComparison.OrdinalIgnoreCase));
            vm.OpenWorkspaceCommand.Execute(row);
        });
        await Task.Delay(1500);

        var released = state1.ConstructedPanelCount;
        var releaseCount = state1.PanelsReleasedCount;
        Add($"[FZ3] pf1.release ok={releaseCount > 0 && released <= countBefore} released={releaseCount} " +
            $"constructed={released} active={state1.IsActive}");

        // 切回后按需重建：访问 getter 即恢复五个面板，且解冻。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _ = vm.FileTree;
            _ = vm.FileViewer;
            _ = vm.SourceControl;
            _ = vm.VpnPanel;
            _ = vm.AutomationPanel;
        });
        await Task.Delay(300);
        var rebuilt = state1.ConstructedPanelCount;
        var liveAgain = state1.FreezeStates().All(s => s.EndsWith("=live", StringComparison.Ordinal));
        Add($"[FZ4] d4.rebuilt ok={rebuilt == countBefore && liveAgain} constructed={rebuilt} " +
            $"panels='{string.Join(",", state1.FreezeStates())}'");

        // 窗口级面板同样纳入冻结契约（页签集合 / 工作台 / Agent 运行页）。
        var windowPanels = new IPaneFreezable?[] { vm.Details, vm.Workbench, vm.AgentRuns };
        var windowOk = windowPanels.All(p => p is not null);
        Add($"[FZ5] d4.window-panels ok={windowOk} kinds='detailstabs,workbench,agentruns' " +
            $"frozenWhileLeaving=registered");

        // 清理临时工作区：先切回原工作区，再从注册表移除。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws2, StringComparison.OrdinalIgnoreCase));
            if (row is not null) vm.RemoveWorkspaceCommand.Execute(row);
        });
        await Task.Delay(1500);
        Directory.Delete(ws2, recursive: true);

        WriteProbe(dir, "64-freeze.probe.txt", lines);
    }
}
#endif
