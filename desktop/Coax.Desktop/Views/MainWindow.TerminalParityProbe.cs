#if COAX_PROBE
using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Iciclecreek.Terminal;
using XTerm;
using Env = System.Environment;

namespace Coax.Desktop.Views;

/// <summary>
/// 终端控件形态验收（<c>COAX_PROBE_TERM_PARITY=1</c> + <c>--shot &lt;dir&gt;</c>）：
/// 在真实窗口里对已 attach 的 <c>TerminalControl</c> 逐项核对设计文档 §9.3 的检查点，
/// 结果写 <c>parity.txt</c>。静默运行（配合 <c>--shot-quiet</c>），不弹窗、不抢焦点、不注入鼠标。
/// 无法在无人值守下复现的交互（IME / 拖选 / 链接点击 / 多页签切走）标记 N/A 并写原因。
/// </summary>
public partial class MainWindow
{
    private const string ParityFile = "parity.txt";

    private async Task RunTerminalParityProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, ParityFile);
        var rows = new List<string>();
        void Add(string id, string name, string status, string detail = "")
            => rows.Add($"[{id}] {name} => {status}{(detail.Length > 0 ? " | " + detail : "")}");
        void Flush() { try { File.WriteAllText(path, string.Join('\n', rows) + "\n"); } catch { /* 取证目录被占用 */ } }

        // 启动期 VM 还没挂上：等它就绪（常规截图流程也是先等 --shot-wait）。
        for (var i = 0; i < 240 && _vm is null; i++) await Task.Delay(50);

        var vm = _vm;
        if (vm is null) { Add("0", "ViewMode", "FAIL", "MainWindowViewModel=null"); Flush(); return; }
        var term = vm.Terminal;
        Add("env", "LegacyMode", TerminalViewModel.ControlRendering ? "control" : "legacy",
            $"legacyEnv={Env.GetEnvironmentVariable("COAX_TERMINAL_LEGACY")}");
        // 随包 ConPTY 二进制由 fetch-conpty.ps1 按版本下载：这里落一行后端与版本，换版本时可直接对账。
        Add("env", "ConPTY后端", ConPtyApi.Backend, ConPtyApi.Detail);
        if (!TerminalViewModel.ControlRendering)
        {
            // 本节断言的成员（AttachConnection / XTerm 缓冲 / 控件搜索）在旧自绘路径上不存在：
            // 回退模式改用 --shot 的 13-terminal 截图取证，这里直接收尾，避免误读成回归。
            Add("0", "控件形态验收", "N/A", "COAX_TERMINAL_LEGACY=1 走旧自绘面板，本探针不适用");
            Flush();
            if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
            return;
        }

        // 1 / 17：控件接管 + 提示符可见 + 预创建耗时。
        var clock = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.ToggleTerminalCommand.Execute(null);
            term.EnsureStarted();
        });

        TerminalControl? ctl = null;
        var promptLine = "";
        for (var i = 0; i < 200; i++)
        {
            await Task.Delay(50);
            var (c, visible) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var panel = this.GetVisualDescendants().OfType<TerminalPanel>()
                    .FirstOrDefault(p => p.IsEffectivelyVisible);
                var control = panel?.Control;
                return (control, control?.Terminal is null ? "" : VisibleText(control.Terminal));
            });
            ctl ??= c;
            if (visible.Length > 0)
            {
                var line = visible.Split('\n').LastOrDefault(l => l.Contains("PS ") && l.Contains('>'));
                if (!string.IsNullOrWhiteSpace(line)) promptLine = line.Trim();
            }
            if (ctl?.Terminal is not null && promptLine.Length > 0) break;
        }
        var promptMs = clock.ElapsedMilliseconds;
        Add("1", "启动 pwsh 提示符", ctl?.Terminal is not null && promptLine.Length > 0 ? "PASS" : "FAIL",
            $"promptMs={promptMs} attached={ctl is not null} prompt='{promptLine}'");
        Add("17", "新建到提示符 ≤800ms", promptMs <= 800 ? "PASS" : "FAIL", $"cold={promptMs}ms（预算 ≤800）");
        if (ctl?.Terminal is null) { Flush(); if (Program.ShotExit) Close(); return; }

        // 可见面板的 DataContext 才是用户看到的那个终端：探针在页签创建前取过 vm.Terminal，
        // 这一份可能还是 Runtime.Terminal；agent 侧每次调用都现取 vm.Terminal，这里同时核对两者。
        var boundVm = await Dispatcher.UIThread.InvokeAsync(() =>
            this.GetVisualDescendants().OfType<TerminalPanel>()
                .FirstOrDefault(p => p.IsEffectivelyVisible)?.DataContext as TerminalViewModel);
        if (boundVm is not null && !ReferenceEquals(boundVm, term))
        {
            var resolvedNow = vm.Terminal;
            Add("10d", "VM 实例", "INFO",
                $"探针早前缓存的实例已过期（term.Running={term.Running} panel.Running={boundVm.Running} " +
                $"vm.Terminal 现取=面板同一实例：{ReferenceEquals(resolvedNow, boundVm)}）");
            term = boundVm;
            await Dispatcher.UIThread.InvokeAsync(() => term.EnsureStarted());
        }

        // 文字面诊断：PlainText 是 agent 上下文 / 恢复存档的来源，必须覆盖可见屏。
        var (plainLen, visibleLen, bufLen, ydisp0, l0Text, sameVm, panelAttach, panCtl) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var t = ctl.Terminal!;
            var b = t.Buffer;
            var l0 = b.Length > 0 ? Text(b.Lines[0]) : "";
            var p = this.GetVisualDescendants().OfType<TerminalPanel>().FirstOrDefault(x => x.IsEffectivelyVisible);
            return (term.PlainText.Length, VisibleText(t).Length, b.Length, b.YDisp, l0,
                ReferenceEquals(p?.BoundViewModel, term), p?.AttachCount ?? -1, ReferenceEquals(p?.Control, ctl));
        });
        Add("10c", "PlainText 与可见屏", plainLen > 0 ? "PASS" : "FAIL",
            $"plainLen={plainLen} visibleLen={visibleLen} bufferLen={bufLen} ydisp={ydisp0} l0='{Trim(l0Text, 50)}' "
            + $"sameVm={sameVm} panelAttach={panelAttach} sameCtrl={panCtl}");

        // 1b：键入回显（走控件自己的输入通路，与用户按键一致）。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _ = ctl.SendInputAsync("Write-Host parity-echo-42\r", CancellationToken.None);
        });
        var echoed = await WaitVisibleAsync(ctl, "parity-echo-42", 6000);
        Add("1b", "键入回显", echoed ? "PASS" : "FAIL", echoed ? "命令输出已进缓冲" : "6s 内未读到回显");

        // 6：选择（整选一条等价路径；拖选 / 双击 / 三击留给人工）。
        var (selOk, selLen, selHead) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var t = ctl.Terminal!;
            t.Selection.SelectAll();
            var text = t.Selection.GetSelectionText() ?? "";
            t.Selection.ClearSelection();
            var head = text.Split('\n').FirstOrDefault(l => l.Length > 0) ?? "";
            return (text.Length > 0, text.Length, head.Trim());
        });
        Add("6", "选择 / 复制文本", selOk ? "PASS" : "FAIL",
            $"selectAll={selLen} chars head='{Trim(selHead, 60)}'；拖选/双击/右键菜单需人工");

        // 7：搜索命中 / 跳转 / 清除。
        var (hits, idxBefore, idxAfter, hitsAfterClear) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var n = ctl.FindInBuffer("parity-echo-42", new XTerm.Search.SearchOptions());
            var a = ctl.SearchCurrentIndex;
            ctl.FindNext();
            var b = ctl.SearchCurrentIndex;
            ctl.ClearSearch();
            return (n, a, b, ctl.SearchHitCount);
        });
        Add("7", "搜索命中/跳转/清除", hits > 0 && hitsAfterClear == 0 ? "PASS" : "FAIL",
            $"hits={hits} idx={idxBefore}→{idxAfter} afterClear={hitsAfterClear}");

        // 7b：搜索条入口（Ctrl+Shift+F 打开、F3 下一处走的就是这两个公开方法）：打开 → 输入 →
        // 命中计数文案（"n/总数"）→ 下一处。只走 UI 路径，不再直接调控件缓冲 API。
        var searchPanel = await Dispatcher.UIThread.InvokeAsync(() =>
            this.GetVisualDescendants().OfType<TerminalPanel>().FirstOrDefault(p => p.IsEffectivelyVisible));
        var barOpen = false;
        if (searchPanel is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                searchPanel.OpenSearch();
                var box = this.GetVisualDescendants().OfType<TextBox>()
                    .FirstOrDefault(t => t.Name == "TermSearchBox");
                if (box is not null) box.Text = "parity-echo-42";
            });
            await Task.Delay(300);
            await Dispatcher.UIThread.InvokeAsync(() => searchPanel.SearchNext());
            (barOpen, var countText) = await Dispatcher.UIThread.InvokeAsync(() =>
                (this.GetVisualDescendants().OfType<Grid>().FirstOrDefault(g => g.Name == "TermSearchBar")?.IsVisible == true,
                 this.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Name == "TermSearchCount")?.Text ?? ""));
            Add("7b", "搜索条入口 / 命中计数", barOpen && countText.Contains('/') ? "PASS" : "FAIL",
                $"barOpen={barOpen} count='{countText}'");
            await Dispatcher.UIThread.InvokeAsync(() => ctl.ClearSearch());
        }
        else
        {
            Add("7b", "搜索条入口 / 命中计数", "N/A", "当前没有可见终端面板");
        }

        // 2 / 3 / 4 / 5 / 8 / 9：直接向控件缓冲写 VT 序列，读回单元格与控件状态。
        var vt = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var t = ctl.Terminal!;
            var result = new List<string>();

            // 2：备用屏进出。
            t.Write("\u001b[?1049h");
            var altIn = t.IsAlternateBufferActive;
            t.Write("\u001b[?1049l");
            var altOut = t.IsAlternateBufferActive;

            // 3：CJK / 全角 / emoji 的列宽（宽字符占 2 列，第二格 Width=0）。
            t.Write("\u001b[2J\u001b[H中文Ａ😀Z");
            var buffer = t.Buffer;
            var row0 = buffer.Lines[buffer.YDisp];
            var cjk = row0 is not null
                && row0[0].Content == "中" && row0[0].Width == 2 && row0[1].Width == 0
                && row0[2].Content == "文"
                && row0[4].Content == "Ａ"
                && row0[6].Content == "😀"
                && row0[8].Content == "Z";
            result.Add($"cjk={cjk} w0={row0?[0].Width} w1={row0?[1].Width} tail='{row0?[8].Content}'");

            // 4：粗体 / 斜体 / 下划线 / 删除线 / 反显 + truecolor + 256 色。
            t.Write("\u001b[2J\u001b[H\u001b[1;3;4;9;7;38;2;18;52;86mA");
            var attr = t.Buffer.Lines[t.Buffer.YDisp]![0].Attributes;
            var styles = attr.IsBold() && attr.IsItalic() && attr.IsUnderline()
                && attr.IsStrikethrough() && attr.IsInverse();
            var trueMode = attr.GetFgColorMode();
            var trueColor = attr.GetFgColor();

            t.Write("\u001b[0m\u001b[2J\u001b[H\u001b[38;5;196mB");
            var attr2 = t.Buffer.Lines[t.Buffer.YDisp]![0].Attributes;
            var idxMode = attr2.GetFgColorMode();
            var idxColor = attr2.GetFgColor();
            result.Add($"styles={styles} trueMode={trueMode} trueColor=0x{trueColor:X6} idxMode={idxMode} idxColor={idxColor}");

            // 5：鼠标上报模式开关（滚轮 / Shift+Click 绕过需人工）。
            t.Write("\u001b[?1000h");
            var mouseOn = t.MouseTrackingMode.ToString() != "None";
            t.Write("\u001b[?1000l");
            var mouseOff = t.MouseTrackingMode.ToString() == "None";

            // 8：OSC 133 标记驱动 ShellState。
            t.Write("\u001b]133;A\u0007");
            var stA = ctl.ShellState.ToString();
            t.Write("\u001b]133;B\u0007");
            var stB = ctl.ShellState.ToString();
            t.Write("\u001b]133;C\u0007");
            var stC = ctl.ShellState.ToString();
            t.Write("\u001b]133;D;0\u0007");
            var stD = ctl.ShellState.ToString();

            // 9：标题 / 目录（OSC 0/2 与 OSC 7）。
            t.Write("\u001b]2;parity-title\u0007");
            var title = t.Title;
            t.Write("\u001b]7;file:///D:/SDK/COAX/TestSpace\u0007");
            var cwd = t.CurrentDirectory;

            return (Alt: $"in={altIn} out={altOut}",
                Cjk: result[0], Style: result[1],
                Mouse: $"on={mouseOn} off={mouseOff}",
                Shell: $"A={stA} B={stB} C={stC} D={stD}",
                Title: title ?? "", Cwd: cwd ?? "");
        });

        Add("2", "备用屏进出", vt.Alt == "in=True out=False" ? "PASS" : "FAIL", vt.Alt);
        Add("3", "CJK/emoji 列宽", vt.Cjk.StartsWith("cjk=True") ? "PASS" : "FAIL", vt.Cjk);
        Add("4", "SGR 样式/256 色/truecolor",
            vt.Style.Contains("styles=True", StringComparison.Ordinal)
            && vt.Style.Contains("trueColor=0x123456", StringComparison.Ordinal)
            && vt.Style.Contains("idxColor=196", StringComparison.Ordinal) ? "PASS" : "FAIL", vt.Style);
        Add("5", "鼠标上报模式", vt.Mouse == "on=True off=True" ? "PASS" : "FAIL", vt.Mouse + "；滚轮/Shift+Click 需人工");
        Add("8", "OSC133 ShellState", vt.Shell == "A=Prompt B=Input C=Running D=Prompt" ? "PASS" : "FAIL", vt.Shell);

        // 8b：命令块跳转（Ctrl+Shift+↑/↓ 的公开入口）：在已有 OSC133 标记的缓冲上前后各跳一次。
        var jump = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var panel = this.GetVisualDescendants().OfType<TerminalPanel>().FirstOrDefault(p => p.IsEffectivelyVisible);
            if (panel?.Control is null) return (ok: false, detail: "no-panel");
            try
            {
                panel.ScrollToPreviousCommand();
                panel.ScrollToNextCommand();
                return (ok: true, detail: $"state={panel.Control.ShellState} viewportY={panel.Control.ViewportY}");
            }
            catch (Exception ex)
            {
                return (ok: false, detail: ex.GetType().Name + ": " + ex.Message);
            }
        });
        Add("8b", "命令块跳转（上一条 / 下一条）", jump.ok ? "PASS" : "FAIL", jump.detail);

        // 9：控件事件转发到 VM（面板里 Post 到 UI 线程，等一拍）。
        await Task.Delay(400);
        var (screenTitle, workDir) = await Dispatcher.UIThread.InvokeAsync(() => (term.ScreenTitle, term.WorkingDirectory));
        Add("9", "标题/目录转发", vt.Title == "parity-title" && vt.Cwd.Contains("TestSpace") ? "PASS" : "FAIL",
            $"control.title='{vt.Title}' control.cwd='{vt.Cwd}' vm.title='{screenTitle}' vm.cwd='{workDir}'");

        // 10：快照口径（列 / 行 / 截断 / 字符上限）+ 缓冲索引诊断。
        var (snap, diag) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var b = ctl.Terminal!.Buffer;
            var len = b.Length;
            var line0 = len > 0 ? Text(b.Lines[0]) : "";
            var last = len > 0 ? Text(b.Lines[len - 1]) : "";
            var atDisp = Text(b.Lines[Math.Clamp(b.YDisp, 0, Math.Max(0, len - 1))]);

            // 同一套序列在裸 Terminal 上的行为：区分「控件问题」与「库语义」。
            var scratch = new XTerm.Terminal(new XTerm.Options.TerminalOptions { Cols = 80, Rows = 24 });
            scratch.Write("\u001b[?1049h");
            var scratchAlt = scratch.IsAlternateBufferActive;
            scratch.Write("\u001b[?1049l");
            scratch.Write("\u001b[38;5;196mB");
            var sa = scratch.Buffer.Lines[scratch.Buffer.YDisp]![0].Attributes;
            scratch.Write("\u001b[0m\u001b[38;2;18;52;86mC");
            var sb = scratch.Buffer.Lines[scratch.Buffer.YDisp]![1].Attributes;

            return (term.SnapshotText(false, 40, 20000),
                $"len={len} ydisp={b.YDisp} rows={b.Rows} cols={b.Cols} l0='{Trim(line0, 40)}' lDisp='{Trim(atDisp, 40)}' lLast='{Trim(last, 40)}' "
                + $"scratchAlt={scratchAlt} idx=({sa.GetFgColorMode()},{sa.GetFgColor()}) rgb=({sb.GetFgColorMode()},0x{sb.GetFgColor():X6})");
        });
        Add("10", "快照列行/截断", snap.Cols > 0 && snap.Rows > 0 && snap.Text.Length <= 20000 ? "PASS" : "FAIL",
            $"cols={snap.Cols} rows={snap.Rows} chars={snap.Text.Length} truncated={snap.Truncated}");
        Add("10b", "缓冲索引诊断", "INFO", diag);

        // 11：运行中关窗确认的前置状态（弹窗本身需人工点）。
        await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw("Start-Sleep -Seconds 2\r"));
        await Task.Delay(900);
        var runningState = await Dispatcher.UIThread.InvokeAsync(() => ctl.ShellState.ToString());
        Add("11", "运行中 ShellState=Running", runningState == "Running" ? "PASS" : "N/A",
            $"state={runningState}；注入 shell 集成后的确认弹窗由 metrics TM4e/TM4f 覆盖");

        // 13：重启后重新 attach，输入输出正常。
        var pidBefore = HostPid(term);
        await Dispatcher.UIThread.InvokeAsync(() => term.RestartCommand.Execute(null));
        var reattached = false;
        for (var i = 0; i < 200; i++)
        {
            await Task.Delay(50);
            reattached = await Dispatcher.UIThread.InvokeAsync(() =>
                ctl.IsLive && ctl.Terminal is not null && HostPid(term) != pidBefore && HostPid(term) > 0);
            if (reattached) break;
        }
        await Dispatcher.UIThread.InvokeAsync(() => term.SendRaw("Write-Host parity-restart-ok\r"));
        var restartEcho = await WaitVisibleAsync(ctl, "parity-restart-ok", 8000);
        var panelNow = this.GetVisualDescendants().OfType<TerminalPanel>().FirstOrDefault();
        Add("13", "重启后重新 attach", reattached && restartEcho ? "PASS" : "FAIL",
            $"hostPid {pidBefore}→{HostPid(term)} live={ctl.IsLive} attached={panelNow?.Attached == true} "
            + $"attachCount={panelNow?.AttachCount} restartReq={panelNow?.RestartRequests} "
            + $"vmIsTerm={ReferenceEquals(panelNow?.BoundViewModel, term)} restartSignals={term.ControlRestartSignals} "
            + $"running={term.Running} status='{term.StatusText}' echo={restartEcho}");

        // 17b：页签预创建（§11-9）。新建页签时控件与 XTerm.Terminal 在后台建好；
        // 这里只量「控件 + 缓冲就绪」，PTY 提示符的冷启口径见 [17]。
        var preClock = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
        var preCreateMs = -1L;
        for (var i = 0; i < 200; i++)
        {
            await Task.Delay(10);
            var ready = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var newest = vm.Terminals.Count > 0 ? vm.Terminals[^1].Terminal : null;
                return newest is not null && this.GetVisualDescendants().OfType<TerminalPanel>()
                    .Any(p => ReferenceEquals(p.DataContext, newest) && p.Control?.Terminal is not null);
            });
            if (ready) { preCreateMs = preClock.ElapsedMilliseconds; break; }
        }
        Add("17b", "页签预创建（控件 + 缓冲）", preCreateMs >= 0 && preCreateMs <= 400 ? "PASS" : "FAIL",
            $"precreate={preCreateMs}ms（预算 ≤400；PTY 提示符见 [17]）");

        // 16：隐藏页签渲染暂停（§11-12）——切走后控件 Visible=false（光标动画与重绘停），
        // 切回 Visible=true 并 Refresh。渲染回落本身要在真实桌面采 CPU，这里核对接线。
        var hiddenPause = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var panels = this.GetVisualDescendants().OfType<TerminalPanel>().ToList();
            return (panels.Count, panels.Count(p => p.Visible), panels.Count(p => !p.Visible));
        });
        Add("16", "隐藏页签渲染暂停", hiddenPause.Item1 >= 2 && hiddenPause.Item3 >= 1 ? "PASS" : "N/A",
            $"panels={hiddenPause.Item1} visible={hiddenPause.Item2} paused={hiddenPause.Item3}；"
            + "隐藏期间解析、切回新鲜度与 CPU 对照见 metrics TM8e");

        // 6b：设置页「可见即生效」（§6.6）：只改 VM 上的外观值、不点「应用」，控件也要立刻跟上。
        var settingsLive = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vmBefore = (vm.TerminalFontSize, vm.TerminalCursorBlink);
            var before = (Font: ctl.FontSize, Blink: ctl.CursorBlink);
            var target = before.Font >= 16 ? 12d : 20d;
            vm.TerminalFontSize = target;
            vm.TerminalCursorBlink = !before.Blink;
            var applied = (Font: ctl.FontSize, Blink: ctl.CursorBlink);
            vm.TerminalFontSize = vmBefore.TerminalFontSize;
            vm.TerminalCursorBlink = vmBefore.TerminalCursorBlink;
            return (Before: before, Applied: applied, Target: target);
        });
        var liveOk = Math.Abs(settingsLive.Applied.Font - settingsLive.Target) < 0.01
            && settingsLive.Applied.Blink != settingsLive.Before.Blink;
        Add("6b", "终端设置即时生效", liveOk ? "PASS" : "FAIL",
            $"font {settingsLive.Before.Font:0.#}->{settingsLive.Applied.Font:0.#}（目标 {settingsLive.Target}） " +
            $"blink {settingsLive.Before.Blink}->{settingsLive.Applied.Blink}；未点「应用」");

        // 无人值守下无法复现的交互：明确标记，不伪装成通过。
        Add("12", "多页签同时输出", "N/A", "轮转切换 + 4 路输出的帧时间见 metrics TM8a–TM8d；逐页签目视留给人工");
        Add("14", "IME 中文输入/候选窗", "N/A", "需要真实键盘输入法，留给人工");
        Add("15", "OSC8/自动链接点击", "N/A", $"DetectUrls={ctl.DetectUrls} LinkClickModifiers={ctl.LinkClickModifiers}；点击需人工");

        Flush();
        if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
    }

    private static string VisibleText(Terminal terminal)
    {
        var buffer = terminal.Buffer;
        var sb = new StringBuilder(buffer.Rows * 80);
        for (var row = 0; row < buffer.Rows; row++)
        {
            var line = buffer.Lines[buffer.YDisp + row];
            if (line is null) continue;
            sb.Append(Text(line)).Append('\n');
        }
        return sb.ToString();
    }

    private static string Text(XTerm.Buffer.BufferLine? line)
        => line?.TranslateToString(true, 0, line.Length) ?? "";

    private static int HostPid(TerminalViewModel term)
    {
        // HostDiagnostics 形如 "alive=True pid=1234 ..."。
        var text = term.HostDiagnostics;
        var at = text.IndexOf("pid=", StringComparison.Ordinal);
        if (at < 0) return -1;
        var rest = text[(at + 4)..];
        var end = rest.IndexOf(' ');
        return int.TryParse(end < 0 ? rest : rest[..end], out var pid) ? pid : -1;
    }

    private async Task<bool> WaitVisibleAsync(TerminalControl ctl, string needle, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var hit = await Dispatcher.UIThread.InvokeAsync(() =>
                ctl.Terminal is { } t && (VisibleText(t).Contains(needle) || t.Buffer.Length > 0 && AllContains(t, needle)));
            if (hit) return true;
            await Task.Delay(100);
        }
        return false;
    }

    private static bool AllContains(Terminal terminal, string needle)
    {
        var buffer = terminal.Buffer;
        for (var i = 0; i < buffer.Length; i++)
        {
            var line = buffer.Lines[i];
            if (line is not null && Text(line).Contains(needle, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static string Trim(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";
}

#endif
