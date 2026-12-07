using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Coax.Desktop.Services;

namespace Coax.Desktop.Views;

/// <summary>
/// 多会话 / 多工作区「视图状态归属」探针（<c>COAX_PROBE_SESSIONLEAK=1</c>）。
/// 与 <c>MainWindow.SessionSwitchProbe.cs</c> 分工：那边核对页签 / 列宽 / 会话流不串与切换耗时，
/// 这边只核对输入卡与左导航列表这类「按会话 / 按工作区分键」的状态：
/// <list type="number">
/// <item>同一工作区两条会话的草稿与待发图互不串，切回各自恢复。</item>
/// <item>切到另一块工作区再切回，活动会话恢复自己的草稿，而不是上一块工作区残留的那份。</item>
/// <item>WCI 查询词与命中列表成对换（查询按工作区，列表不再留着上一块仓库的文件）。</item>
/// <item>切进还没建运行时的工作区时 worker / workflow 投影收起，不留可点的旧行。</item>
/// <item>后台工作区建会话不改当前视图；change_snapshot 的读 / Keep 只动发起方台账。</item>
/// <item>置顶、历史分页缓存、检查器通道、复核回路按工作区；后台回合不推进当前用量圆环。</item>
/// <item>后台会话的权限卡 / 表单落在它自己的会话流，不借用当前 Rows。</item>
/// </list>
/// 输出写进 <c>COAX_PROBE_SESSIONLEAK_OUT</c>，缺省用 <c>--shot</c> 目录，再缺省落 %TEMP%。
/// 由 <c>CaptureEvidenceAsync</c> 的探针分发表启动（与其它探针同一条入口）。
/// </summary>
public partial class MainWindow
{
    private const string IsoProbeFile = "82-session-isolation.probe.txt";
    private const string IsoOutVar = "COAX_PROBE_SESSIONLEAK_OUT";

    /// <summary>1×1 透明 PNG：待发图片只走附加链路，不需要真实内容。</summary>
    private const string IsoPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    internal async Task RunSessionIsolationProbeAsync(string dir)
    {
        var report = new StringBuilder();
        var tag = DateTime.Now.ToString("HHmmss");
        var clock = Stopwatch.StartNew();
        var pass = 0;
        var fail = 0;
        void Add(string line)
        {
            report.AppendLine(line);
            Console.WriteLine("[isoleak] " + line);
        }
        void Check(string name, bool ok, string detail)
        {
            if (ok) pass++; else fail++;
            Add($"[{(ok ? "PASS" : "FAIL")}] {name} :: {detail}");
        }
        int Pending(string json)
        {
            try { return (int?)JsonNode.Parse(json)?["pending"] ?? -1; }
            catch (Exception) { return -1; }
        }

        var vm = _vm;
        if (vm is null)
        {
            Add("[FATAL] MainWindow._vm 为空：探针必须在窗口 VM 就绪后运行");
            WriteIsoReport(dir, report.ToString());
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "coax-iso-" + tag);
        var wsA = Path.Combine(root, "a");
        var wsB = Path.Combine(root, "b");
        var png = Path.Combine(root, "dot.png");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);
        File.WriteAllText(Path.Combine(wsA, "alpha.cs"),
            "namespace IsoProbe;\npublic sealed class AlphaWidget { public int AlphaValue; }\n");
        File.WriteAllText(Path.Combine(wsB, "beta.cs"),
            "namespace IsoProbe;\npublic sealed class BetaWidget { public int BetaValue; }\n");
        File.WriteAllBytes(png, Convert.FromBase64String(IsoPngBase64));
        var originalCwd = vm.Cwd;

        try
        {
            // ── A. 同一工作区两条会话：草稿 / 待发图按会话各存一份 ──
            await OpenWorkspaceInProcessAsync(wsA, null);
            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(60000);
            var s1 = vm.ProbeActiveLocalId;
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "DRAFT-S1-" + tag);
            Check("A1/s1-draft", vm.InputText == "DRAFT-S1-" + tag, $"input='{vm.InputText}'");

            await vm.ProbeNewSessionAsync();
            await vm.ProbeWaitReadyAsync(60000);
            var s2 = vm.ProbeActiveLocalId;
            Check("A2/new-session-empty-draft", vm.InputText.Length == 0,
                $"s1={s1} s2={s2} input='{vm.InputText}'");
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "DRAFT-S2-" + tag);

            var back1 = vm.ProbeActivate(s1);
            Check("A3/back-to-s1-draft", back1 && vm.InputText == "DRAFT-S1-" + tag,
                $"activate={back1} input='{vm.InputText}' expect='DRAFT-S1-{tag}'");
            // 同一路径的对照：普通会话切换也走 Models.Clear() + 重填，看下拉是否同样丢选择。
            var a3combo = await Dispatcher.UIThread.InvokeAsync(() =>
                $"vm='{_vm?.SelectedModel}' combo='{this.FindControl<ComboBox>("ComposerModelSelect")?.SelectedItem as string}'");
            Add($"[INFO] A3/model-combo {a3combo}");

            await vm.AddImageAttachmentAsync(png);
            Check("A4/s1-image", vm.PendingImages.Count == 1, $"images={vm.PendingImages.Count}");

            var back2 = vm.ProbeActivate(s2);
            Check("A5/back-to-s2-draft", back2 && vm.InputText == "DRAFT-S2-" + tag,
                $"activate={back2} input='{vm.InputText}' expect='DRAFT-S2-{tag}'");
            Check("A6/s2-no-image", vm.PendingImages.Count == 0, $"images={vm.PendingImages.Count}");

            // ── B. 工作区往返：回到 A 时活动会话恢复自己的那份 ──
            await OpenWorkspaceInProcessAsync(wsB, null);
            Check("B1/b-empty-draft", vm.InputText.Length == 0, $"input='{vm.InputText}'");
            await OpenWorkspaceInProcessAsync(wsA, null);
            Check("B2/a-active-session", vm.ProbeActiveLocalId == s2,
                $"active='{vm.ProbeActiveLocalId}' expect='{s2}'");
            Check("B3/a-draft-restored", vm.InputText == "DRAFT-S2-" + tag,
                $"input='{vm.InputText}' expect='DRAFT-S2-{tag}'");
            // 切回来时 Models.Clear() + 重填会把 ComboBox.SelectedItem 双向写回 null；
            // RestoreSessionSurface 必须重新落一次当前模型，否则 MODEL 停在占位文案「模型」。
            // 逐拍回读 VM 与控件两侧，区分「VM 已恢复、绑定还没到控件」与「选择被控件丢弃」。
            async Task<(string Sel, string Com, int Idx, int Items, string Shown, bool Same, string Live)>
                ReadModelAsync()
            {
                return await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var live = _vm;
                    var combo = this.FindControl<ComboBox>("ComposerModelSelect");
                    return (live?.SelectedModel ?? "",
                        combo?.SelectedItem as string ?? "",
                        combo?.SelectedIndex ?? -1,
                        combo?.ItemCount ?? -1,
                        combo?.SelectionBoxItem as string ?? "",
                        ReferenceEquals(live, vm),
                        live is null ? "" : string.Join("|", live.Models));
                });
            }
            for (var tick = 0; tick < 6; tick++)
            {
                var s = await ReadModelAsync();
                Add($"[INFO] B3c/model@{tick * 200}ms selected='{s.Sel}' combo='{s.Com}' " +
                    $"index={s.Idx} items={s.Items} shown='{s.Shown}' sameVm={s.Same} models=[{s.Live}]");
                if (s.Com.Length > 0 && string.Equals(s.Com, s.Sel, StringComparison.Ordinal)) break;
                await Task.Delay(200);
            }
            var modelState = await ReadModelAsync();
            Check("B3b/model-restored",
                modelState.Sel.Length > 0
                && modelState.Live.Split('|').Contains(modelState.Sel)
                && string.Equals(modelState.Com, modelState.Sel, StringComparison.Ordinal)
                && !string.Equals(modelState.Sel, "模型", StringComparison.Ordinal),
                $"selected='{modelState.Sel}' combo='{modelState.Com}' shown='{modelState.Shown}' " +
                $"index={modelState.Idx} items={modelState.Items} sameVm={modelState.Same}");
            // 诊断：控件把选择丢了之后，重放一次赋值能否恢复（区分「通知没到控件」与「控件拒绝该值」）。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var live = _vm!;
                var combo = this.FindControl<ComboBox>("ComposerModelSelect");
                Add($"[INFO] B3d/reapply-before combo='{combo?.SelectedItem as string}' index={combo?.SelectedIndex ?? -1}");
                var wanted = modelState.Sel;
                live.SelectedModel = null;
                live.SelectedModel = wanted;
            });
            await Task.Delay(100);
            var reapplied = await ReadModelAsync();
            Add($"[INFO] B3d/reapply-after combo='{reapplied.Com}' index={reapplied.Idx} shown='{reapplied.Shown}'");
            vm.ProbeActivate(s1);
            Check("B4/a-s1-image-restored", vm.PendingImages.Count == 1,
                $"images={vm.PendingImages.Count}");

            // ── C. WCI 查询词与命中列表按工作区成对 ──
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.WciQuery = "AlphaWidget";
                vm.WciSearchCommand.Execute(null);
            });
            var hitsA = vm.WciHits.Count;
            Add($"[INFO] C/hits-a={hitsA} query='{vm.WciQuery}'");
            await OpenWorkspaceInProcessAsync(wsB, null);
            if (hitsA > 0)
            {
                Check("C1/b-hits-cleared", vm.WciHits.Count == 0,
                    $"hits={vm.WciHits.Count} expect=0");
            }
            Check("C2/b-query-not-leaked", vm.WciQuery != "AlphaWidget", $"query='{vm.WciQuery}'");
            await OpenWorkspaceInProcessAsync(wsA, null);
            Check("C3/a-query-restored", vm.WciQuery == "AlphaWidget", $"query='{vm.WciQuery}'");
            if (hitsA > 0)
            {
                Check("C4/a-hits-restored", vm.WciHits.Count == hitsA,
                    $"hits={vm.WciHits.Count} expect={hitsA}");
            }

            // ── D. 切进还没建运行时的工作区：worker / workflow 投影收起 ──
            await OpenWorkspaceInProcessAsync(wsA, null);
            var workersA = vm.Workers.Count;
            var workflowsA = vm.Workflows.Count;
            Add($"[INFO] D/ws-a workers={workersA} workflows={workflowsA}");
            var wsC = Path.Combine(root, "c");
            Directory.CreateDirectory(wsC);
            await OpenWorkspaceInProcessAsync(wsC, null);
            // 空工作区（从没起过 agent）不该因为切过来就建运行时：那会把 MCP / 工具桥一起拉起来。
            Check("D1/empty-ws-no-runtime", !vm.ProbeRuntimeBuilt, $"runtimeBuilt={vm.ProbeRuntimeBuilt}");
            if (workersA > 0)
            {
                Check("D2/empty-ws-worker-rows", vm.Workers.Count == 0,
                    $"workers={vm.Workers.Count} expect=0");
            }
            if (workflowsA > 0)
            {
                Check("D3/empty-ws-workflow-rows", vm.Workflows.Count == 0,
                    $"workflows={vm.Workflows.Count} expect=0");
            }
            await OpenWorkspaceInProcessAsync(wsA, null);
            if (workflowsA > 0)
            {
                Check("D4/back-to-a-workflow-rows", vm.Workflows.Count == workflowsA,
                    $"workflows={vm.Workflows.Count} expect={workflowsA}");
            }

            // ── E. 窄窗里切右栏页签：侧栏 rail 不该被抬成覆盖层 ──
            // 触发路径：窄窗 + 侧栏偏好展开（自动收成 rail）时点右栏页签。
            // 修复前这里会把 _narrowExpanded 推成 true，rail 变 280 覆盖层盖住中栏。
            var widthBefore = Width;
            var tabBefore = vm.DetailsTab;
            var collapsedBefore = vm.SidebarCollapsed;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.SidebarCollapsed = false;
                vm.DetailsOpen = true;
                Width = 900;
            });
            await Task.Delay(500);
            var narrowBefore = _narrowExpanded;
            var colsBefore = IsoShellChrome();
            await Dispatcher.UIThread.InvokeAsync(() => vm.DetailsTab = vm.DetailsTab == 0 ? 1 : 0);
            await Task.Delay(300);
            var narrowAfter = _narrowExpanded;
            var colsAfter = IsoShellChrome();
            Check("E1/narrow-tab-keeps-rail", narrowBefore == narrowAfter && colsBefore == colsAfter,
                $"narrowExpanded {narrowBefore}->{narrowAfter} {colsBefore} -> {colsAfter}");
            // 还原：先回宽窗，再恢复偏好与页签，避免还原动作本身在窄窗里置展开标记。
            await Dispatcher.UIThread.InvokeAsync(() => Width = widthBefore);
            await Task.Delay(400);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.DetailsTab = tabBefore;
                vm.SidebarCollapsed = collapsedBefore;
                ApplyLayoutColumns();
            });
            await Task.Delay(200);

            // ── F. 后台工作区建会话 / 变更台账归属（P0-1 + 创建路径固定工作区） ──
            await OpenWorkspaceInProcessAsync(wsA, null);
            vm.ProbeSeedChangeIn(wsA, Path.Combine(wsA, "alpha.cs"));
            var aActiveBefore = vm.ProbeActiveLocalId;
            var aSessionsBefore = vm.ProbeSessionIdsIn(wsA).Count;
            var aPendingSeed = Pending(await vm.ProbeChangeSnapshotInAsync(wsA, "list"));
            Check("F1/a-ledger-seeded", aPendingSeed == 1, $"a-pending={aPendingSeed}");

            var bCreated = await vm.ProbeCreateSessionInAsync(wsB);
            var bParts = (vm.ProbeSessionIdsIn(wsB).FirstOrDefault() ?? "").Split(':', 3);
            var bLocal = bParts.Length > 0 ? bParts[0] : "";
            var bAcpId = bParts.Length > 1 ? bParts[1] : "";
            if (bLocal.Length > 0) await vm.ProbeWaitSessionReadyInAsync(wsB, bLocal, 60000);
            Check("F2/bg-session-created", bCreated && bAcpId.Length > 0,
                $"created={bCreated} b='{string.Join(":", bParts)}'");
            Check("F3/current-session-untouched", vm.ProbeActiveLocalId == aActiveBefore,
                $"active='{vm.ProbeActiveLocalId}' expect='{aActiveBefore}'");
            Check("F4/a-session-list-untouched", vm.ProbeSessionIdsIn(wsA).Count == aSessionsBefore,
                $"a-sessions={vm.ProbeSessionIdsIn(wsA).Count} expect={aSessionsBefore}");

            // 台账委托按工作区：从任一当前视图读，A 只读 A、B 只读 B。
            var ledgerA = Pending(await vm.ProbeChangeSnapshotInAsync(wsA, "list"));
            var ledgerB = Pending(await vm.ProbeChangeSnapshotInAsync(wsB, "list"));
            Check("F5/ledger-read-owner", ledgerA == 1 && ledgerB == 0,
                $"a={ledgerA} b={ledgerB} expect a=1 b=0");

            await OpenWorkspaceInProcessAsync(wsB, null);
            var fromB_A = Pending(await vm.ProbeChangeSnapshotInAsync(wsA, "list"));
            var fromB_B = Pending(await vm.ProbeChangeSnapshotInAsync(wsB, "list"));
            Check("F6/ledger-a-from-b-view", fromB_A == 1, $"a={fromB_A}");
            Check("F7/ledger-b-from-b-view", fromB_B == 0, $"b={fromB_B}");

            vm.ProbeSeedChangeIn(wsB, Path.Combine(wsB, "beta.cs"));
            var bothA = Pending(await vm.ProbeChangeSnapshotInAsync(wsA, "list"));
            var bothB = Pending(await vm.ProbeChangeSnapshotInAsync(wsB, "list"));
            Check("F8/ledger-two-owners", bothA == 1 && bothB == 1, $"a={bothA} b={bothB}");

            // Keep 走 B 的台账：A 的待审条目必须原样留着。
            await vm.ProbeChangeSnapshotInAsync(wsB, "keep", Path.Combine(wsB, "beta.cs"));
            var afterKeepA = Pending(await vm.ProbeChangeSnapshotInAsync(wsA, "list"));
            var afterKeepB = Pending(await vm.ProbeChangeSnapshotInAsync(wsB, "list"));
            Check("F9/keep-b-not-touch-a", afterKeepA == 1 && afterKeepB == 0,
                $"a={afterKeepA} b={afterKeepB} expect a=1 b=0");

            // ── G. 置顶 / 历史页 / 检查器通道 / 复核回路按工作区 ──
            vm.ProbePinIn(wsA, aActiveBefore);
            Check("G1/pin-a-has", vm.ProbePinsIn(wsA).Contains(aActiveBefore), $"a='{vm.ProbePinsIn(wsA)}'");
            Check("G2/pin-b-clean", !vm.ProbePinsIn(wsB).Contains(aActiveBefore), $"b='{vm.ProbePinsIn(wsB)}'");

            // 先等后台触发的刷新收尾，避免显式刷新被「加载中」去重挡掉（那是正常的产品行为）。
            for (var i = 0; i < 50 && vm.ProbePageLoadingIn(wsA); i++) await Task.Delay(100);
            var aSeqBefore = vm.ProbePageSeqIn(wsA);
            var aPageBefore = vm.ProbeSessionPageIn(wsA);
            await vm.ProbeRefreshSessionsAsync(); // 当前 B
            for (var i = 0; i < 50 && vm.ProbePageLoadingIn(wsB); i++) await Task.Delay(100);
            var bSeq = vm.ProbePageSeqIn(wsB);
            var bPage = vm.ProbeSessionPageIn(wsB);
            Check("G3/history-page-owner", vm.ProbePageSeqIn(wsA) == aSeqBefore,
                $"a seq {aSeqBefore} -> {vm.ProbePageSeqIn(wsA)} b={bPage}");

            await OpenWorkspaceInProcessAsync(wsA, null);
            for (var i = 0; i < 50 && vm.ProbePageLoadingIn(wsA); i++) await Task.Delay(100);
            var aSeqRefresh = vm.ProbePageSeqIn(wsA);
            await vm.ProbeRefreshSessionsAsync();
            for (var i = 0; i < 50 && vm.ProbePageSeqIn(wsA) == aSeqRefresh; i++) await Task.Delay(100);
            var aPage = vm.ProbeSessionPageIn(wsA);
            var bPageAfterA = vm.ProbeSessionPageIn(wsB);
            Check("G4/history-page-switch",
                vm.ProbePageSeqIn(wsA) > aSeqRefresh && vm.ProbePageSeqIn(wsB) == bSeq,
                $"a {aPageBefore} -> {aPage} b {bPage} -> {bPageAfterA}");

            var aLocals = vm.ProbeSessionIdsIn(wsA).Select(x => x.Split(':', 3)[0]).ToList();
            var channels = vm.ProbeInsChannelIds()
                .Where(id => id.StartsWith("primary:", StringComparison.Ordinal)).ToList();
            var perSession = channels
                .Where(id => aLocals.Any(l => id.EndsWith(":" + l, StringComparison.Ordinal)))
                .Distinct().ToList();
            Check("G5/inspector-per-session",
                perSession.Count == aLocals.Count && channels.Count == channels.Distinct().Count(),
                $"channels=[{string.Join(",", channels)}] locals=[{string.Join(",", aLocals)}]");

            var loopA1 = vm.ProbeReviewLoopId;
            await OpenWorkspaceInProcessAsync(wsB, null);
            var loopB = vm.ProbeReviewLoopId;
            await OpenWorkspaceInProcessAsync(wsA, null);
            var loopA2 = vm.ProbeReviewLoopId;
            Check("G6/review-loop-per-ws", loopA1 != loopB && loopA1 == loopA2,
                $"a1={loopA1} b={loopB} a2={loopA2}");

            // Inspector 报文桶按通道列表回收：反复切工作区后不应留下已不可达会话的桶。
            var insRows = vm.ProbeInsChannelIds();
            Check("G8/inspector-buffers-bounded", vm.ProbeInsBufferCount <= insRows.Count,
                $"buckets={vm.ProbeInsBufferCount} channels={insRows.Count}");

            // 审批 / 表单落在属主会话流：当前显示 A，向后台 B 投卡。
            var bgPerm = vm.ProbePermissionCardIn(wsB, bLocal);
            var bgElic = vm.ProbeElicitationCardIn(wsB, bLocal);
            var bgCards = vm.ProbeCardsIn(wsB, bLocal);
            var aCards = vm.ProbeCardsIn(wsA, aActiveBefore);
            Check("G7/approval-cards-owner",
                bgPerm == 1 && bgElic == "card" && bgCards == 2 && aCards == 0,
                $"b-perm-delta={bgPerm} b-elic={bgElic} b-cards={bgCards} a-cards={aCards}");
            Add($"[INFO] G/effort a='{vm.ProbeEffortIn(wsA, aActiveBefore)}' b='{vm.ProbeEffortIn(wsB, bLocal)}'");

            // ── H. 后台回合只写它自己的用量，不推进当前会话的圆环 ──
            var currentUsedBefore = vm.ProbeTurnUsed;
            await vm.ProbeSendInAsync(wsB, bLocal, "iso-background-turn");
            await vm.ProbeWaitTurnIdleInAsync(wsB, bLocal, 60000);
            await Task.Delay(400);
            var currentUsedAfter = vm.ProbeTurnUsed;
            var bgUsed = vm.ProbeTurnUsedIn(wsB, bLocal);
            var bgUsage = vm.ProbeUsageIn(wsB, bLocal);
            Check("H1/current-ring-untouched", currentUsedAfter == currentUsedBefore,
                $"current {currentUsedBefore} -> {currentUsedAfter}");
            Check("H2/background-usage-kept", bgUsage == "set",
                $"b-usage={bgUsage} b-turn-used={bgUsed}");
        }
        catch (Exception ex)
        {
            Add("[FATAL] " + ex.GetType().Name + ": " + ex.Message);
            Add(ex.StackTrace ?? "");
        }
        finally
        {
            try { await OpenWorkspaceInProcessAsync(originalCwd, null); } catch (Exception) { /* 还原失败不影响结论 */ }
            foreach (var path in new[] { wsA, wsB, Path.Combine(root, "c") })
            {
                try { WorkspaceLauncher.Forget(path); } catch (Exception) { /* 注册表不可写 */ }
            }
            try { IsoTryDelete(root); } catch (Exception) { /* 已被占用 */ }
            Add($"[SUMMARY] pass={pass} fail={fail} elapsed={clock.Elapsed.TotalSeconds:0.0}s");
            WriteIsoReport(dir, report.ToString());
        }
    }

    /// <summary>AppShell 四列实际宽度 + rail / 内容区可见性；窄窗 chrome 的判定读数。</summary>
    private string IsoShellChrome()
    {
        var cols = "missing";
        if (this.FindControl<Grid>("AppShell") is { } grid)
        {
            var widths = new List<string>(grid.ColumnDefinitions.Count);
            foreach (var column in grid.ColumnDefinitions)
                widths.Add(column.ActualWidth.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture));
            cols = string.Join(",", widths);
        }
        var rail = this.FindControl<Control>("SidebarRail")?.IsEffectivelyVisible;
        var content = this.FindControl<Control>("SidebarContent")?.IsEffectivelyVisible;
        return $"cols=[{cols}] rail={rail} sideContent={content}";
    }

    /// <summary>输出目录：显式变量 → <c>--shot</c> 目录 → %TEMP% 下的唯一目录。</summary>
    private static string IsoResolveOutDir()
    {
        var explicitDir = Environment.GetEnvironmentVariable(IsoOutVar);
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            Directory.CreateDirectory(explicitDir);
            return explicitDir;
        }
        if (Program.ShotDirectory is { Length: > 0 } shot)
        {
            Directory.CreateDirectory(shot);
            return shot;
        }
        var fallback = Path.Combine(Path.GetTempPath(), "coax-iso-out-" + DateTime.Now.ToString("HHmmss"));
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static void WriteIsoReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, IsoProbeFile), text.Replace("\r\n", "\n"));
        }
        catch (Exception ex)
        {
            Console.WriteLine("[isoleak] 写报告失败：" + ex.Message);
        }
    }

    /// <summary>只删 %TEMP% 下带 <c>coax-iso-</c> 标记的本轮目录。</summary>
    private static void IsoTryDelete(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        if (!full.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        if (!Path.GetFileName(full).StartsWith("coax-iso-", StringComparison.Ordinal)) return;
        if (!Directory.Exists(full)) return;
        foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, System.IO.FileAttributes.Normal); } catch (Exception) { /* 只读文件 */ }
        }
        Directory.Delete(full, recursive: true);
    }
}
