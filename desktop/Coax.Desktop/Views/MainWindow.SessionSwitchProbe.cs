#if COAX_PROBE
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 多工作区 / 多 Session 切换探针（<c>COAX_PROBE_SESSIONSWITCH=1</c>）。
/// 建两个临时工作区（A / B，各带一个 git 改动），在 A 摆好工作台 / 文件 / 源代码管理 / 两条终端，
/// 再与 B 来回切换，逐项打印 PASS/FAIL：
/// <list type="number">
/// <item>页签集合与选中页复原；右栏 ContentControl 绑的是当前工作区的 VM。</item>
/// <item>A / B 各自有 Session 时交替切换，活动会话、行数与末行预览跟着换，A 的流不回写 B。</item>
/// <item>快速连切 16 次后停留：列宽 / 侧栏显隐 / 窄窗 chrome 不漂移，旧 diff / 旧列表 / 旧标题不残留。</item>
/// <item>每次切工作区的 begin→end / begin→idle 耗时（QPC ms）与中位数 / 最大值。</item>
/// </list>
/// 输出写进 <c>COAX_PROBE_SESSIONSWITCH_OUT</c>（缺省用 <c>--shot</c> 目录，再缺省落 %TEMP%）。
/// 不经过 <c>--shot</c> 分发表时由本文件的静态构造函数自接线；给了 <c>--shot</c> 目录时
/// 交给主任务补的那一段分发，避免两条路径并发。
/// </summary>
public partial class MainWindow
{
    private const string SessionSwitchProbeFile = "81-session-switch.probe.txt";
    private const string SessionSwitchProbeTrigger = "COAX_PROBE_SESSIONSWITCH";
    private const string SessionSwitchProbeOut = "COAX_PROBE_SESSIONSWITCH_OUT";
    private const string SessionSwitchProbeExit = "COAX_PROBE_SESSIONSWITCH_EXIT";

    /// <summary>
    /// 自带触发：窗口类型第一次使用时挂一次，窗口出现、VM 就位后再跑，正常启动路径不受影响。
    /// 有 <c>--shot</c> 目录时跳过，交给 CaptureEvidenceAsync 里的分发（主任务接线）。
    /// </summary>
    static MainWindow()
    {
        if (Environment.GetEnvironmentVariable(SessionSwitchProbeTrigger) == "1" &&
            Program.ShotDirectory is not { Length: > 0 })
        {
            try
            {
                Dispatcher.UIThread.Post(() => _ = SessionSwitchProbeBootstrapAsync(),
                    DispatcherPriority.Background);
            }
            catch (Exception)
            {
                // 非 Avalonia 宿主（设计器 / 单测直接 new MainWindow）：探针不接。
            }
        }
        OrchestratorPanelProbeWire();
        MainPanelProbeWire();
        TodoBoundProbeWire();
        MasterWorkerProbeWire();
        AutomationSuperProbeWire();
    }

    private static async Task SessionSwitchProbeBootstrapAsync()
    {
        var dir = SwsResolveOutDir();
        Directory.CreateDirectory(dir);
        Console.WriteLine("[sessionswitch] out=" + dir);
        try
        {
            // VM 在 Opened 的 Background 回调里构造；等它挂上再跑。
            for (var i = 0; i < 900; i++)
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                        { MainWindow: MainWindow window } &&
                    window._vm is { } vm && !string.IsNullOrWhiteSpace(vm.Cwd))
                {
                    try
                    {
                        await window.RunSessionSwitchProbeAsync(dir);
                    }
                    catch (Exception ex)
                    {
                        WriteSessionSwitchReport(dir,
                            "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                            (ex.StackTrace ?? "") + "\n");
                    }
                    finally
                    {
                        var exit = Program.ShotExit ||
                                   Environment.GetEnvironmentVariable(SessionSwitchProbeExit) == "1";
                        if (exit) Dispatcher.UIThread.Post(window.Close);
                    }
                    return;
                }
                await Task.Delay(100);
            }
            WriteSessionSwitchReport(dir, "[FATAL] 120 s 内没有等到 MainWindow 的 VM\n");
        }
        catch (Exception ex)
        {
            WriteSessionSwitchReport(dir, "[FATAL] bootstrap " + ex.GetType().Name + ": " + ex.Message + "\n");
        }
    }

    private static string SwsResolveOutDir()
    {
        var dir = Environment.GetEnvironmentVariable(SessionSwitchProbeOut);
        if (string.IsNullOrWhiteSpace(dir)) dir = Program.ShotDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Path.GetTempPath(), "coax-sws-out-" + Guid.NewGuid().ToString("N")[..8]);
        return Path.GetFullPath(dir);
    }

    private static void WriteSessionSwitchReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, SessionSwitchProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响应用退出。
        }
    }

    // ───────────────────────────── 探针主体 ─────────────────────────────

    private async Task RunSessionSwitchProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new StringBuilder();
        var vm = _vm;
        if (vm is null)
        {
            WriteSessionSwitchReport(dir, "[FATAL] vm=<null>\n");
            return;
        }

        var original = vm.Cwd;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var wsA = Path.Combine(Path.GetTempPath(), "coax-sws-a-" + tag);
        var wsB = Path.Combine(Path.GetTempPath(), "coax-sws-b-" + tag);
        var markers = ("SWS-A-" + tag, "SWS-B-" + tag);
        var samples = new List<SwsSwitchSample>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracePath = Environment.GetEnvironmentVariable("COAX_START_TRACE");

        report.AppendLine("# Coax 多工作区 / 多 Session 切换探针");
        report.AppendLine($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId}");
        report.AppendLine($"startCwd={original}");
        report.AppendLine($"workspaceA={wsA}");
        report.AppendLine($"workspaceB={wsB}");
        report.AppendLine($"trigger={SessionSwitchProbeTrigger}=1 outDir={dir}");

        // 增量落盘：外部重建会按进程名结束 Coax.Desktop（build.ps1 -Kill），
        // 被半路打断时也要留下已完成段落；每段开头记一次耗时便于定位断点。
        var clock = Stopwatch.StartNew();
        void Save() => WriteSessionSwitchReport(dir, report.ToString());
        string Mark(string stage) => $"[MARK] {stage} elapsed={clock.ElapsedMilliseconds}ms";
        Save();

        try
        {
            Directory.CreateDirectory(wsA);
            Directory.CreateDirectory(wsB);
            report.AppendLine($"[FIX] repoA file=a-only.txt {SwsSeedRepo(wsA, "a-only.txt", "a\n")}");
            report.AppendLine($"[FIX] repoB file=b-only.txt {SwsSeedRepo(wsB, "b-only.txt", "b\n")}");
            Save();

            // 首帧与 VM 的 defer 启动先落定，避免把启动成本记进第一次切换。
            await Task.Delay(1200);

            // ───────── C1：页签集合 / 选中页 / 右栏 VM 归属 ─────────
            report.AppendLine(Mark("C1.begin"));
            Save();
            var aArrived = await SwsSwitchAsync(wsA, "C1-A-first", samples, seen);
            await SwsWaitAsync(() => _vm?.Cwd == wsA, 15000);
            await Task.Delay(700);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var m = _vm!;
                m.DetailsOpen = true;
                m.DetailsMaximized = false;
                m.WorkbenchTabOpen = true;
                m.FilesTabOpen = true;
                m.OpenDetailsTabCommand.Execute("1");
            });
            await Task.Delay(300);
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.OpenDetailsTabCommand.Execute("5"));
            await SwsWaitAsync(() => _vm is { SourceControlTabOpen: true }, 15000);
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.NewTerminalTabCommand.Execute(null));
            await Task.Delay(800);
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.NewTerminalTabCommand.Execute(null));
            await Task.Delay(800);
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.OpenDetailsTabCommand.Execute("5"));
            await SwsWaitAsync(() => _vm?.SourceControl.Changes.Count > 0, 30000);
            await Task.Delay(700);

            var tabsA = SwsCaptureTabs();
            var hostA = SwsHostBinding(wsA);
            report.AppendLine($"[C1] A-first arrived={aArrived} {SwsTabsText(tabsA)}");
            report.AppendLine($"[C1] A-first {hostA.Text}");
            await ShotAsync(dir, "81-sws-a-first");
            await DumpTreeAsync(dir, "81-sws-a-first");

            await SwsSwitchAsync(wsB, "C1-B-first", samples, seen);
            await SwsWaitAsync(() => _vm?.Cwd == wsB, 15000);
            await Task.Delay(600);
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.OpenDetailsTabCommand.Execute("5"));
            await SwsWaitAsync(() => _vm?.SourceControl.Changes.Count > 0, 30000);
            await Task.Delay(700);

            var tabsB = SwsCaptureTabs();
            var hostB = SwsHostBinding(wsB);
            report.AppendLine($"[C1] B-first {SwsTabsText(tabsB)}");
            report.AppendLine($"[C1] B-first {hostB.Text}");
            await ShotAsync(dir, "82-sws-b-first");

            await SwsSwitchAsync(wsA, "C1-A-back", samples, seen);
            await SwsWaitAsync(() => _vm?.Cwd == wsA, 15000);
            await Task.Delay(900);

            var tabsA2 = SwsCaptureTabs();
            var hostA2 = SwsHostBinding(wsA);
            report.AppendLine($"[C1] A-back {SwsTabsText(tabsA2)}");
            report.AppendLine($"[C1] A-back {hostA2.Text}");
            await ShotAsync(dir, "83-sws-a-restored");

            SwsCheck(report, "C1/tabs-restored",
                string.Equals(tabsA2.Keys, tabsA.Keys, StringComparison.Ordinal) &&
                tabsA2.Terminals == tabsA.Terminals,
                $"workspace={wsA} expect keys=[{tabsA.Keys}] terminals={tabsA.Terminals} " +
                $"actual keys=[{tabsA2.Keys}] terminals={tabsA2.Terminals}");
            SwsCheck(report, "C1/selected-restored",
                tabsA2.Selected == tabsA.Selected && tabsA2.ActiveKey == tabsA.ActiveKey &&
                tabsA2.ActiveTerminal == tabsA.ActiveTerminal,
                $"expect selected={tabsA.Selected} activeKey={tabsA.ActiveKey} terminal={tabsA.ActiveTerminal} " +
                $"actual selected={tabsA2.Selected} activeKey={tabsA2.ActiveKey} terminal={tabsA2.ActiveTerminal}");
            SwsCheck(report, "C1/panel-vm-A", hostA.Ok && hostA2.Ok,
                $"workspace={wsA} expect scmRoot/treeRoot/viewerRoot={wsA} hostBound=True; first={hostA.Text}; back={hostA2.Text}");
            SwsCheck(report, "C1/panel-vm-B", hostB.Ok,
                $"workspace={wsB} expect scmRoot/treeRoot/viewerRoot={wsB} hostBound=True; {hostB.Text}");
            SwsCheck(report, "C1/switch-effective", !tabsB.Equals(tabsA),
                $"A=[{SwsTabsText(tabsA)}] B=[{SwsTabsText(tabsB)}]");
            report.AppendLine(Mark("C1.done"));
            Save();

            // ───────── C2：A / B 各自的 Session 交替切换 ─────────
            report.AppendLine(Mark("C2.begin"));
            Save();
            var (markerA, markerB) = markers;

            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(90000);
            await SwsWaitAsync(() => _vm?.HasSession == true, 30000);
            var localA = vm.ProbeActiveLocalId;
            var idA = vm.ProbeSessionIdOf(localA);
            var rowsA0 = vm.ProbeRowCount(localA);
            _ = vm.ProbeSendAsync(markerA);
            var grewA = await SwsWaitAsync(() => vm.ProbeRowCount(localA) > rowsA0, 30000);
            await vm.ProbeWaitReadyAsync(60000);
            await Task.Delay(500);
            var sessionA = SwsSessionSnapshot(markerA, markerB);
            var rowsA1 = sessionA.Rows;
            report.AppendLine($"[C2] A-first grew={grewA} id='{idA}' {SwsSessionText(sessionA)}");
            await ShotAsync(dir, "83b-sws-a-session");

            await SwsSwitchAsync(wsB, "C2-B-first", samples, seen);
            await SwsWaitAsync(() => _vm?.Cwd == wsB, 15000);
            await Task.Delay(400);
            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(90000);
            await SwsWaitAsync(() => _vm?.HasSession == true, 30000);
            var localB = vm.ProbeActiveLocalId;
            var idB = vm.ProbeSessionIdOf(localB);
            var rowsB0 = vm.ProbeRowCount(localB);
            _ = vm.ProbeSendAsync(markerB);
            var grewB = await SwsWaitAsync(() => vm.ProbeRowCount(localB) > rowsB0, 30000);
            await vm.ProbeWaitReadyAsync(60000);
            await Task.Delay(500);
            var sessionB = SwsSessionSnapshot(markerB, markerA);
            var rowsB1 = sessionB.Rows;
            report.AppendLine($"[C2] B-first grew={grewB} id='{idB}' {SwsSessionText(sessionB)}");

            report.AppendLine($"[C2] ids distinct={!string.Equals(idA, idB, StringComparison.Ordinal)} " +
                              $"aLocal='{localA}' bLocal='{localB}' aId='{idA}' bId='{idB}'");
            SwsCheck(report, "C2/ids-distinct", !string.Equals(idA, idB, StringComparison.Ordinal),
                $"workspaceA={wsA} idA='{idA}' workspaceB={wsB} idB='{idB}'");
            // mock 的回合脚本是常量，两个会话的尾行文案天然相同；这里能判定的是
            // 「视图里的行数 == 当前活动会话运行时的行数、且末行非空」，再配合 own/foreign 标记。
            var tailsSame = string.Equals(sessionA.Last, sessionB.Last, StringComparison.Ordinal);
            report.AppendLine($"[C2] tails same={tailsSame} a='{sessionA.Last}' b='{sessionB.Last}' " +
                              $"viewA={sessionA.ViewRows}/rtA={sessionA.Rows} viewB={sessionB.ViewRows}/rtB={sessionB.Rows}");
            SwsCheck(report, "C2/preview-follows-session",
                sessionA.ViewRows == sessionA.Rows && sessionB.ViewRows == sessionB.Rows &&
                !sessionA.Last.StartsWith("<empty>", StringComparison.Ordinal) &&
                !sessionB.Last.StartsWith("<empty>", StringComparison.Ordinal),
                $"note='{(tailsSame ? "mock 尾行文案相同（脚本常量），按视图行数=本会话运行时行数判定" : "尾行随会话不同")}' " +
                $"A.view={sessionA.ViewRows} A.runtime={sessionA.Rows} A.last='{sessionA.Last}' " +
                $"B.view={sessionB.ViewRows} B.runtime={sessionB.Rows} B.last='{sessionB.Last}'");
            Save();

            for (var round = 0; round < 3; round++)
            {
                await SwsSwitchAsync(wsA, $"C2-A-r{round}", samples, seen);
                await SwsWaitAsync(() => _vm?.Cwd == wsA, 15000);
                await Task.Delay(450);
                var sa = SwsSessionSnapshot(markerA, markerB);
                report.AppendLine($"[C2] A-round{round} {SwsSessionText(sa)}");
                SwsCheck(report, $"C2/A-r{round}", SwsSessionMatches(sa, wsA, idA, rowsA1),
                    $"expect cwd={wsA} id='{idA}' own='{markerA}' foreign='{markerB}' minRows={rowsA1} " +
                    $"actual cwd={sa.Cwd} id='{sa.ActiveId}' rows={sa.Rows} own={sa.OwnMarker} " +
                    $"foreign={sa.ForeignMarker} activeTab='{sa.ActiveTab}' local='{sa.Local}'");

                await SwsSwitchAsync(wsB, $"C2-B-r{round}", samples, seen);
                await SwsWaitAsync(() => _vm?.Cwd == wsB, 15000);
                await Task.Delay(450);
                var sb = SwsSessionSnapshot(markerB, markerA);
                report.AppendLine($"[C2] B-round{round} {SwsSessionText(sb)}");
                SwsCheck(report, $"C2/B-r{round}", SwsSessionMatches(sb, wsB, idB, rowsB1),
                    $"expect cwd={wsB} id='{idB}' own='{markerB}' foreign='{markerA}' minRows={rowsB1} " +
                    $"actual cwd={sb.Cwd} id='{sb.ActiveId}' rows={sb.Rows} own={sb.OwnMarker} " +
                    $"foreign={sb.ForeignMarker} activeTab='{sb.ActiveTab}' local='{sb.Local}'");
                Save();
            }

            // A 的回合还没收尾就切走：B 的视图里不能出现 A 的流式正文。
            await SwsSwitchAsync(wsA, "C2-A-stream", samples, seen);
            await SwsWaitAsync(() => _vm?.Cwd == wsA, 15000);
            await Task.Delay(300);
            var streamMarker = markerA + "-stream";
            var beforeStream = vm.ProbeRowCount(localA);
            _ = vm.ProbeSendAsync(streamMarker);
            await Task.Delay(200);
            await SwsSwitchAsync(wsB, "C2-B-during-stream", samples, seen);
            await SwsWaitAsync(() => _vm?.Cwd == wsB, 15000);
            await Task.Delay(2600);
            var bText = string.Concat(vm.Rows.Select(SwsRowText));
            var leaked = bText.Contains(streamMarker, StringComparison.Ordinal);
            var bOwn = bText.Contains(markerB, StringComparison.Ordinal);
            report.AppendLine($"[C2] B-during-stream own={bOwn} leakedA={leaked} rows={vm.Rows.Count}");
            SwsCheck(report, "C2/no-cross-stream", !leaked,
                $"workspace={wsB} expect leakedA=False actual leakedA={leaked} ownB={bOwn} marker='{streamMarker}'");

            await SwsSwitchAsync(wsA, "C2-A-after-stream", samples, seen);
            await SwsWaitAsync(() => _vm?.Cwd == wsA, 15000);
            var arrived = await SwsWaitAsync(() =>
                string.Concat(vm.Rows.Select(SwsRowText)).Contains(streamMarker, StringComparison.Ordinal), 30000);
            await vm.ProbeWaitReadyAsync(60000);
            var rowsAfterStream = vm.ProbeRowCount(localA);
            SwsCheck(report, "C2/stream-landed-in-A", arrived && rowsAfterStream > beforeStream,
                $"workspace={wsA} expect markerArrived=True rows>{beforeStream} " +
                $"actual markerArrived={arrived} rows {beforeStream}->{rowsAfterStream}");
            report.AppendLine(Mark("C2.done"));
            Save();

            // ───────── C3：快速连切后布局 / chrome / 残留 ─────────
            report.AppendLine(Mark("C3.begin"));
            Save();
            var widthBefore = Width;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Width = 1000;
                var m = _vm!;
                m.DetailsOpen = true;
                m.DetailsMaximized = false;
                m.SidebarCollapsed = false;
                ApplyLayoutColumns();
            });
            await Task.Delay(1100);
            await Dispatcher.UIThread.InvokeAsync(() => _vm!.OpenDetailsTabCommand.Execute("5"));
            await Task.Delay(500);

            // 造一条「上一个工作区的 diff」：切走再切回后覆盖层必须收起、选中项必须为空。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var m = _vm!;
                var entry = m.SourceControl.Changes.FirstOrDefault();
                if (entry is not null)
                {
                    m.SelectedDiffFile = entry;
                    m.DiffOpen = true;
                }
            });
            await SwsWaitAsync(() => _vm?.SelectedDiffFile is { DiffReady: true }, 30000);
            await Task.Delay(400);

            var layoutFirst = SwsLayoutSnapshot();
            var tabsFirst = SwsCaptureTabs();
            report.AppendLine($"[C3] first {SwsLayoutText(layoutFirst)}");
            report.AppendLine($"[C3] first {SwsTabsText(tabsFirst)}");
            await ShotAsync(dir, "85-sws-narrow-first");
            Save();

            for (var i = 0; i < 16; i++)
            {
                var target = i % 2 == 0 ? wsB : wsA;
                await SwsSwitchAsync(target, $"C3-rapid{i}", samples, seen);
                if (i % 4 == 3) await Task.Delay(40);
                Save();
            }
            await SwsSwitchAsync(wsA, "C3-final-A", samples, seen);
            await SwsWaitAsync(() => _vm?.Cwd == wsA, 15000);
            await Task.Delay(1600);

            var layoutNow = SwsLayoutSnapshot();
            var tabsNow = SwsCaptureTabs();
            var layoutDiff = SwsCompareLayout(layoutFirst, layoutNow);
            var keysDiff = string.Equals(layoutFirst.Keys, layoutNow.Keys, StringComparison.Ordinal)
                ? ""
                : $"keys [{layoutFirst.Keys}]->[{layoutNow.Keys}]";
            var selectDiff = tabsNow.Selected == tabsFirst.Selected &&
                             string.Equals(tabsNow.ActiveKey, tabsFirst.ActiveKey, StringComparison.Ordinal) &&
                             string.Equals(tabsNow.ActiveTerminal, tabsFirst.ActiveTerminal, StringComparison.Ordinal)
                ? ""
                : $"selected {tabsFirst.Selected}->{tabsNow.Selected} " +
                  $"activeKey={tabsFirst.ActiveKey}->{tabsNow.ActiveKey} " +
                  $"terminal={tabsFirst.ActiveTerminal}->{tabsNow.ActiveTerminal}";
            var noStaleDiff = !vm.DiffOpen && vm.SelectedDiffFile is null && vm.DiffTitle.Length == 0;
            var titleOk = string.Equals(vm.ShellTitle, vm.WorkspaceName, StringComparison.Ordinal) ||
                          vm.ShellTitle.StartsWith(vm.WorkspaceName + " · ", StringComparison.Ordinal);
            var hostNow = SwsHostBinding(wsA);
            var listOk = hostNow.Ok &&
                         string.Equals(vm.SourceControl.Root, vm.Cwd, StringComparison.OrdinalIgnoreCase);

            report.AppendLine($"[C3] after-rapid {SwsLayoutText(layoutNow)}");
            report.AppendLine($"[C3] after-rapid {SwsTabsText(tabsNow)}");
            report.AppendLine($"[C3] residue diffOpen={vm.DiffOpen} selected='{vm.SelectedDiffFile?.FileName ?? "-"}' " +
                              $"title='{vm.DiffTitle}' shell='{vm.ShellTitle}' workspace='{vm.WorkspaceName}'");
            await ShotAsync(dir, "84-sws-rapid-settle");
            await DumpTreeAsync(dir, "84-sws-rapid-settle");

            SwsCheck(report, "C3/layout-no-drift", layoutDiff.Length == 0,
                layoutDiff.Length == 0
                    ? $"first={SwsLayoutText(layoutFirst)} now={SwsLayoutText(layoutNow)}"
                    : $"diffs={layoutDiff}; first={SwsLayoutText(layoutFirst)} now={SwsLayoutText(layoutNow)}");
            SwsCheck(report, "C3/tabs-stable", keysDiff.Length == 0,
                keysDiff.Length == 0 ? $"keys=[{layoutNow.Keys}]" : keysDiff);
            SwsCheck(report, "C3/tab-selection-stable", selectDiff.Length == 0,
                selectDiff.Length == 0
                    ? $"selected={tabsNow.Selected} activeKey={tabsNow.ActiveKey} terminal={tabsNow.ActiveTerminal} workspace={wsA}"
                    : selectDiff + $" workspace={wsA}");
            SwsCheck(report, "C3/no-stale-diff", noStaleDiff,
                $"expect diffOpen=False selected='-' title='' actual diffOpen={vm.DiffOpen} " +
                $"selected='{vm.SelectedDiffFile?.FileName ?? "-"}' title='{vm.DiffTitle}'");
            SwsCheck(report, "C3/no-stale-title-list", titleOk && listOk,
                $"shell='{vm.ShellTitle}' expect prefix='{vm.WorkspaceName}' " +
                $"scmRoot={vm.SourceControl.Root} cwd={vm.Cwd} {hostNow.Text}");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (double.IsFinite(widthBefore) && widthBefore > 0) Width = widthBefore;
                ApplyLayoutColumns();
            });
            report.AppendLine(Mark("C3.done"));
            Save();

            // ───────── C4：切换耗时（QPC ms） ─────────
            report.AppendLine(Mark("C4.begin"));
            foreach (var s in samples)
            {
                report.AppendLine($"[SW] {s.Label} workspace={SwsPathLabel(s.Path, wsA, wsB)} cold={s.Cold} " +
                                  $"begin->end={s.EndMs:0.00}ms begin->idle={s.IdleMs:0.00}ms");
            }
            var endValues = samples.Select(s => s.EndMs).ToList();
            var idleValues = samples.Select(s => s.IdleMs).ToList();
            var warm = samples.Where(s => !s.Cold).ToList();
            report.AppendLine($"[C4] switches={samples.Count} begin->end median={SwsMedian(endValues):0.00}ms " +
                              $"max={SwsMax(endValues):0.00}ms begin->idle median={SwsMedian(idleValues):0.00}ms " +
                              $"max={SwsMax(idleValues):0.00}ms");
            if (warm.Count > 0)
            {
                report.AppendLine($"[C4] warm n={warm.Count} begin->end median={SwsMedian(warm.Select(s => s.EndMs)):0.00}ms " +
                                  $"max={SwsMax(warm.Select(s => s.EndMs)):0.00}ms " +
                                  $"begin->idle median={SwsMedian(warm.Select(s => s.IdleMs)):0.00}ms " +
                                  $"max={SwsMax(warm.Select(s => s.IdleMs)):0.00}ms");
            }
            if (tracePath is { Length: > 0 } && File.Exists(tracePath))
            {
                var ends = SwsReadTraceEnds(tracePath);
                report.AppendLine($"[C4] trace.end count={ends.Count} values=[{string.Join(",", ends.Select(v => v.ToString("0.0", CultureInfo.InvariantCulture)))}] " +
                                  $"source='{tracePath}'");
            }
        }
        catch (Exception ex)
        {
            report.AppendLine($"[FATAL] {ex.GetType().Name}: {ex.Message}");
            report.AppendLine(ex.StackTrace ?? "");
            Save();
        }
        finally
        {
            // 回到启动工作区，避免把探针的临时目录留成「上次工作区」。
            try
            {
                if (_vm is not null && !string.Equals(_vm.Cwd, original, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(original))
                {
                    await OpenWorkspaceInProcessAsync(original, null);
                    await Task.Delay(600);
                }
            }
            catch (Exception ex)
            {
                report.AppendLine($"[CLEANUP] back-to-origin failed {ex.GetType().Name}: {ex.Message}");
            }

            SweepWorkspaceRegistry(wsA);
            SweepWorkspaceRegistry(wsB);
            try { _vm?.RefreshWorkspacesCommand.Execute(null); } catch (Exception) { /* 退出前的刷新 */ }

            report.AppendLine($"[CLEANUP] wsA={wsA} delete={SwsTryDelete(wsA, "coax-sws-a-")}");
            report.AppendLine($"[CLEANUP] wsB={wsB} delete={SwsTryDelete(wsB, "coax-sws-b-")}");

            var text = report.ToString();
            var passed = text.Split('\n').Count(line => line.Contains("] PASS", StringComparison.Ordinal));
            var failed = text.Split('\n').Count(line => line.Contains("] FAIL", StringComparison.Ordinal));
            report.AppendLine($"[SUMMARY] pass={passed} fail={failed} note='FAIL 即主任务要修的切换缺陷'");
            WriteSessionSwitchReport(dir, report.ToString());
        }
    }

    // ───────────────────────────── 切换与快照 ─────────────────────────────

    private readonly record struct SwsSwitchSample(string Label, string Path, double EndMs, double IdleMs, bool Cold);

    private readonly record struct SwsTabState(string Keys, int Selected, string ActiveKey, int Terminals,
        string ActiveTerminal);

    private readonly record struct SwsSessionState(string Cwd, string ActiveId, string Local, int Rows, int ViewRows,
        string Last, bool OwnMarker, bool ForeignMarker, int Tabs, string ActiveTab, string Title, string ShellTitle);

    private sealed record SwsLayoutState(double[] Columns, double SidePref, double DetailsPref, bool DetailsOpen,
        int Tab, bool SidebarCollapsed, bool NarrowExpanded, bool RailVisible, bool SideContentVisible,
        bool PillVisible, string Keys);

    /// <summary>
    /// 切工作区并计时：begin 取调用前一刻，end 取 <see cref="OpenWorkspaceInProcessAsync"/> 返回时
    /// （它内部同步打 <c>workspace.switch.end</c>），idle 取它排在 Background 档的
    /// <c>workspace.switch.idle</c> 之后我们补排的一次回调。Stopwatch 走 QPC。
    /// </summary>
    private async Task<bool> SwsSwitchAsync(string path, string label, List<SwsSwitchSample> samples,
        HashSet<string> seen)
    {
        var cold = !seen.Contains(path);
        seen.Add(path);
        var begin = Stopwatch.GetTimestamp();
        await OpenWorkspaceInProcessAsync(path, null);
        var end = Stopwatch.GetTimestamp();
        var idle = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            var now = Stopwatch.GetTimestamp();
            idle.TrySetResult((now - begin) * 1000.0 / Stopwatch.Frequency);
        }, DispatcherPriority.Background);
        var idleMs = await idle.Task;
        var endMs = (end - begin) * 1000.0 / Stopwatch.Frequency;
        samples.Add(new SwsSwitchSample(label, path, endMs, idleMs, cold));
        return _vm is not null && string.Equals(_vm.Cwd, path, StringComparison.OrdinalIgnoreCase);
    }

    private SwsTabState SwsCaptureTabs()
    {
        var vm = _vm;
        if (vm is null) return new SwsTabState("-", -1, "-", 0, "-");
        return new SwsTabState(
            string.Join(",", vm.DetailsTabs.Select(t => t.Key)),
            vm.DetailsTab,
            vm.DetailsTabs.FirstOrDefault(t => t.IsActive)?.Key ?? "-",
            vm.Terminals.Count,
            vm.ActiveTerminalId);
    }

    private static string SwsTabsText(SwsTabState state) =>
        $"selected={state.Selected} activeKey={state.ActiveKey} terminals={state.Terminals} " +
        $"activeTerminal={state.ActiveTerminal} keys=[{state.Keys}]";

    private (bool Ok, string Text) SwsHostBinding(string expectedCwd)
    {
        var vm = _vm;
        var scmHost = this.FindControl<ContentControl>("SourceControlHost");
        var treeHost = this.FindControl<ContentControl>("FilesTreeHost");
        var viewerHost = this.FindControl<ContentControl>("FilesViewerHost");
        var scmBound = ReferenceEquals(scmHost?.Content, vm?.SourceControl);
        var treeBound = ReferenceEquals(treeHost?.Content, vm?.FileTree);
        var viewerBound = ReferenceEquals(viewerHost?.Content, vm?.FileViewer);
        var rootsOk = vm is not null
                      && string.Equals(vm.SourceControl.Root, expectedCwd, StringComparison.OrdinalIgnoreCase)
                      && string.Equals(vm.FileTree.Root, expectedCwd, StringComparison.OrdinalIgnoreCase)
                      && string.Equals(vm.FileViewer.Root, expectedCwd, StringComparison.OrdinalIgnoreCase);
        var files = vm is null ? "-" : string.Join(",", vm.SourceControl.Changes.Select(e => e.FileName));
        var text = $"cwd={vm?.Cwd ?? "-"} expectCwd={expectedCwd} scmRoot={vm?.SourceControl.Root ?? "-"} " +
                   $"treeRoot={vm?.FileTree.Root ?? "-"} viewerRoot={vm?.FileViewer.Root ?? "-"} " +
                   $"hostScm={scmBound} hostTree={treeBound} hostViewer={viewerBound} " +
                   $"hostScmType={scmHost?.Content?.GetType().Name ?? "null"} " +
                   $"vmScmType={vm?.SourceControl.GetType().Name ?? "null"} scmFiles=[{files}]";
        return (scmBound && treeBound && viewerBound && rootsOk, text);
    }

    private SwsSessionState SwsSessionSnapshot(string ownMarker, string otherMarker)
    {
        var vm = _vm;
        var local = vm?.ProbeActiveLocalId ?? "";
        var rows = local.Length > 0 && vm is not null ? vm.ProbeRowCount(local) : -1;
        var text = vm is null ? "" : string.Concat(vm.Rows.Select(SwsRowText));
        return new SwsSessionState(
            vm?.Cwd ?? "-",
            vm?.ActiveSessionId ?? "-",
            local,
            rows,
            vm?.Rows.Count ?? -1,
            SwsLastPreview(vm),
            text.Contains(ownMarker, StringComparison.Ordinal),
            text.Contains(otherMarker, StringComparison.Ordinal),
            vm?.SessionTabs.Count ?? -1,
            vm?.SessionTabs.FirstOrDefault(t => t.IsActive)?.LocalId ?? "-",
            vm?.ActiveSessionTitle ?? "",
            vm?.ShellTitle ?? "");
    }

    private static bool SwsSessionMatches(SwsSessionState state, string expectedCwd, string expectedId, int minRows) =>
        string.Equals(state.Cwd, expectedCwd, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(state.ActiveId, expectedId, StringComparison.Ordinal) &&
        state.OwnMarker && !state.ForeignMarker &&
        state.Rows >= minRows &&
        string.Equals(state.ActiveTab, state.Local, StringComparison.Ordinal);

    private static string SwsSessionText(SwsSessionState state) =>
        $"cwd={state.Cwd} id='{state.ActiveId}' local='{state.Local}' rows={state.Rows} view={state.ViewRows} " +
        $"last='{state.Last}' " +
        $"own={state.OwnMarker} foreign={state.ForeignMarker} tabs={state.Tabs} activeTab='{state.ActiveTab}' " +
        $"title='{state.Title}' shell='{state.ShellTitle}'";

    private static string SwsLastPreview(MainWindowViewModel? vm)
    {
        if (vm is null || vm.Rows.Count == 0) return "<empty>";
        var last = vm.Rows[^1];
        var text = SwsRowText(last).Replace("\r", " ").Replace("\n", " ");
        if (text.Length > 80) text = text[..80] + "…";
        return $"{vm.Rows.Count}|{last.GetType().Name}|{text}";
    }

    private static string SwsRowText(TranscriptRow row) => row switch
    {
        UserRow u => u.Text,
        AssistantRow a => a.Text,
        ThoughtRow t => t.Text,
        SystemRow s => s.Text,
        LogRow l => l.Text,
        ErrorRow e => e.Text,
        ElicitationCardRow ec => ec.Message,
        _ => "",
    };

    private SwsLayoutState SwsLayoutSnapshot()
    {
        var vm = _vm;
        var columns = new double[4];
        if (this.FindControl<Grid>("AppShell") is { } grid)
        {
            for (var i = 0; i < columns.Length && i < grid.ColumnDefinitions.Count; i++)
                columns[i] = grid.ColumnDefinitions[i].ActualWidth;
        }
        return new SwsLayoutState(
            columns,
            Math.Round(_sidebarWidth, 1),
            Math.Round(_detailsWidth, 1),
            vm?.DetailsOpen ?? false,
            vm?.DetailsTab ?? -1,
            vm?.SidebarCollapsed ?? false,
            _narrowExpanded,
            this.FindControl<StackPanel>("SidebarRail")?.IsEffectivelyVisible ?? false,
            this.FindControl<DockPanel>("SidebarContent")?.IsEffectivelyVisible ?? false,
            this.FindControl<Border>("UsagePill")?.IsVisible ?? false,
            vm is null ? "-" : string.Join(",", vm.DetailsTabs.Select(t => t.Key)));
    }

    private static string SwsLayoutText(SwsLayoutState state) =>
        $"cols=[{string.Join(",", state.Columns.Select(c => c.ToString("0.0", CultureInfo.InvariantCulture)))}] " +
        $"sidePref={state.SidePref} detailsPref={state.DetailsPref} detailsOpen={state.DetailsOpen} " +
        $"tab={state.Tab} sidebarCollapsed={state.SidebarCollapsed} narrowExpanded={state.NarrowExpanded} " +
        $"rail={state.RailVisible} sideContent={state.SideContentVisible} pill={state.PillVisible} " +
        $"keys=[{state.Keys}]";

    private static string SwsCompareLayout(SwsLayoutState first, SwsLayoutState now)
    {
        var diffs = new List<string>();
        for (var i = 0; i < first.Columns.Length; i++)
        {
            if (Math.Abs(first.Columns[i] - now.Columns[i]) > 1.0)
                diffs.Add($"col{i} {first.Columns[i]:0.0}->{now.Columns[i]:0.0}");
        }
        if (Math.Abs(first.SidePref - now.SidePref) > 0.5) diffs.Add($"sidePref {first.SidePref}->{now.SidePref}");
        if (Math.Abs(first.DetailsPref - now.DetailsPref) > 0.5)
            diffs.Add($"detailsPref {first.DetailsPref}->{now.DetailsPref}");
        if (first.DetailsOpen != now.DetailsOpen) diffs.Add($"detailsOpen {first.DetailsOpen}->{now.DetailsOpen}");
        if (first.SidebarCollapsed != now.SidebarCollapsed)
            diffs.Add($"sidebarCollapsed {first.SidebarCollapsed}->{now.SidebarCollapsed}");
        if (first.NarrowExpanded != now.NarrowExpanded)
            diffs.Add($"narrowExpanded {first.NarrowExpanded}->{now.NarrowExpanded}");
        if (first.RailVisible != now.RailVisible) diffs.Add($"rail {first.RailVisible}->{now.RailVisible}");
        if (first.SideContentVisible != now.SideContentVisible)
            diffs.Add($"sideContent {first.SideContentVisible}->{now.SideContentVisible}");
        if (first.PillVisible != now.PillVisible) diffs.Add($"pill {first.PillVisible}->{now.PillVisible}");
        return string.Join("; ", diffs);
    }

    // ───────────────────────────── 夹具与小工具 ─────────────────────────────

    private static string SwsSeedRepo(string dir, string fileName, string content)
    {
        var notes = new List<string>();
        try
        {
            var init = SourceControlService.RunResult(dir, ["init", "-q"], 30000);
            File.WriteAllText(Path.Combine(dir, fileName), content);
            var add = SourceControlService.RunResult(dir, ["add", fileName], 30000);
            var commit = SourceControlService.RunResult(dir,
                ["-c", "user.name=probe", "-c", "user.email=probe@example.com", "commit", "-q", "-m", "seed"],
                30000);
            // 提交后再改一次：工作树里留下一条未暂存改动，源代码管理页有行可点。
            File.WriteAllText(Path.Combine(dir, fileName), content + "changed\n");
            notes.Add($"init={init.ExitCode} add={add.ExitCode} commit={commit.ExitCode}");
            if (!init.Ok || !add.Ok || !commit.Ok)
                notes.Add($"git='{commit.Text.Replace('\n', ' ')}'");
        }
        catch (Exception ex)
        {
            notes.Add($"error={ex.GetType().Name}:{ex.Message}");
        }
        return string.Join(" ", notes);
    }

    private static async Task<bool> SwsWaitAsync(Func<bool?> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            if (await Dispatcher.UIThread.InvokeAsync(condition) is true) return true;
            await Task.Delay(100);
        }
        return false;
    }

    private static void SwsCheck(StringBuilder report, string id, bool ok, string detail)
    {
        report.Append('[').Append(id).Append("] ").Append(ok ? "PASS" : "FAIL");
        if (detail.Length > 0) report.Append(' ').Append(detail);
        report.AppendLine();
    }

    private static string SwsPathLabel(string path, string wsA, string wsB) =>
        string.Equals(path, wsA, StringComparison.OrdinalIgnoreCase) ? "A"
        : string.Equals(path, wsB, StringComparison.OrdinalIgnoreCase) ? "B"
        : path;

    private static double SwsMedian(IEnumerable<double> values)
    {
        var list = values.OrderBy(v => v).ToList();
        if (list.Count == 0) return 0;
        return list.Count % 2 == 1
            ? list[list.Count / 2]
            : (list[list.Count / 2 - 1] + list[list.Count / 2]) / 2.0;
    }

    private static double SwsMax(IEnumerable<double> values)
    {
        var max = double.MinValue;
        foreach (var value in values) if (value > max) max = value;
        return max == double.MinValue ? 0 : max;
    }

    private static List<double> SwsReadTraceEnds(string path)
    {
        var values = new List<double>();
        try
        {
            // 轨迹写入器常开且只共享读写（StartTrace.TraceSink），默认 FileShare.Read 会 IOException。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                const string prefix = "workspace.switch.end ";
                if (!parts[2].StartsWith(prefix, StringComparison.Ordinal)) continue;
                var token = parts[2][prefix.Length..].Split(' ')[0];
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
                    values.Add(ms);
            }
        }
        catch (Exception)
        {
            // 计时文件读不到不影响其它结论。
        }
        return values;
    }

    private void SweepWorkspaceRegistry(string path)
    {
        try { WorkspaceLauncher.Forget(path); } catch (Exception) { /* 注册表不可写 */ }
    }

    /// <summary>只删本探针在 %TEMP% 下建的夹具目录；句柄还开着时留给退出后的外部清理。</summary>
    private static string SwsTryDelete(string path, string marker)
    {
        var full = Path.GetFullPath(path);
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
            !full.Contains(marker, StringComparison.Ordinal))
            return "refused";
        // 刚切走时文件树 / 源代码管理的后台扫描可能还握着句柄：退避重试几次再放弃。
        string last = "absent";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!Directory.Exists(full)) return "absent";
                foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(full, recursive: true);
                return "deleted";
            }
            catch (Exception ex)
            {
                last = "failed:" + ex.GetType().Name;
                Thread.Sleep(350);
            }
        }
        return last;
    }
}
#endif
