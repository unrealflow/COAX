using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    /// <summary>
    /// 取证：历史条目「载入」是否复用当前 agent（ACP <c>session/load</c>）。
    /// 判据 = 页签与 LocalId 不变、SessionText 换成目标会话、trace 的 probe.load 段内没有
    /// session.create / agent.started；关掉唯一 agent 后入口变灰。
    /// </summary>
    private async Task RunLoadSessionProbeAsync(string dir)
    {
        var probe = new List<string>();
        var targetId = "";

        // 干净启动时 MainWindowViewModel 由 window.Opened 以 Background 优先级创建，探针跑在
        // 更早的时机；不等它就会让第 1 步的 NewSession 变成空操作（基线
        // artifacts/verify/fold-parity/baseline.md §3.2 F1）。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(250);
        if (_vm is null)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, "51-load-session.probe.txt"),
                    "load-session.aborted vm=<null> waitedMs=30000\n"));
            return;
        }

        // 1) 空工作区（没有 agent）：载入入口必须是灰的。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            probe.Add($"empty.hasLiveAgent={_vm?.HasLiveAgent}");
            probe.Add($"empty.canExecute={_vm?.LoadSessionCommand.CanExecute(null)}");
            probe.Add($"empty.tabs={_vm?.SessionTabs.Count}");
            _vm?.NewSessionCommand.Execute(null);
        });

        // 2) 起一个 agent（session/new，不发 prompt）：载入入口才允许点。
        for (var i = 0; i < 120; i++)
        {
            var ready = await Dispatcher.UIThread.InvokeAsync(() => _vm is { HasLiveAgent: true, IsBusy: false });
            if (ready) break;
            await Task.Delay(500);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return;
            Coax.Desktop.Services.StartTrace.Mark("probe.load.begin");
            probe.Add($"cwd={_vm.Cwd}");
            probe.Add($"hasLiveAgent={_vm.HasLiveAgent}");
            probe.Add($"canExecute={_vm.LoadSessionCommand.CanExecute(null)}");
            probe.Add($"activeSession={_vm.ActiveSessionId}");
            probe.Add($"status='{_vm.StatusText}'");
            probe.Add($"tabsBefore={_vm.SessionTabs.Count}");
            probe.Add($"localBefore={string.Join(",", _vm.SessionTabs.Select(t => t.LocalId))}");
            probe.Add("tabRows=" + string.Join(" | ", _vm.SessionTabs.Select(t => $"{t.LocalId}:{t.Status}:{t.Title}")));
            probe.Add("diag=" + string.Join(" | ", _vm.Diagnostics.TakeLast(4).Select(d => d.Text.Replace("\n", " "))));
            var disk = ChatACP.WorkerServer.Core.Acp.GrokSessionDisk.ListSessions(_vm.Cwd, null).Sessions;
            probe.Add($"diskSessions={disk.Count}");
            var pick = disk.FirstOrDefault(s => !string.IsNullOrEmpty(s.SessionId) &&
                !_vm.SessionTabs.Any(t => t.Tip.Contains(s.SessionId, StringComparison.Ordinal)));
            if (pick is null) return;
            targetId = pick.SessionId;
            probe.Add($"target={pick.SessionId}");
            probe.Add($"targetTitle='{pick.Title}'");
            _vm.LoadSessionCommand.Execute(new SessionListItem(pick.SessionId,
                pick.Title ?? "(未命名会话)", "", pick.NumMessages, pick.ModelId));
        });
        // 别用固定 2.5 s 猜载入耗时：大档案（本轮目标 211 MB）解析可能更久，轮询到真实切换为止。
        for (var i = 0; i < 80; i++)
        {
            var loaded = await Dispatcher.UIThread.InvokeAsync(() =>
                string.Equals(_vm?.SessionText, targetId, StringComparison.Ordinal));
            if (loaded) break;
            await Task.Delay(250);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Coax.Desktop.Services.StartTrace.Mark("probe.load.end");
            probe.Add($"tabsAfter={_vm?.SessionTabs.Count}");
            probe.Add($"localAfter={string.Join(",", _vm?.SessionTabs.Select(t => t.LocalId) ?? [])}");
            probe.Add($"activeTitle='{_vm?.ActiveSessionTitle}'");
            probe.Add($"sessionText={_vm?.SessionText}");
            probe.Add($"loadedMatches={string.Equals(_vm?.SessionText, targetId, StringComparison.Ordinal)}");
            probe.Add($"statusAfter='{_vm?.StatusText}'");
            probe.Add("diagAfter=" + string.Join(" | ",
                (_vm?.Diagnostics ?? []).TakeLast(4).Select(d => d.Text.Replace("\n", " "))));
        });
        await ShotAsync(dir, "51-load-session-loaded");
        await DumpTreeAsync(dir, "51-load-session-loaded");

        // 3) 载入后立刻发送：控制层必须直接开回合，不能等用户点「停止」才放行
        //    （真机曾出现：载入历史会话后发送无反应，点停止后消息才发出）。
        const string afterLoadSend = "载入后补一句：继续任务";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Coax.Desktop.Services.StartTrace.Mark("probe.load.send");
            if (_vm is null) return;
            _vm.InputText = afterLoadSend;
            _vm.SendCommand.Execute(null);
        });
        var accepted = false;
        var turnEnded = false;
        for (var i = 0; i < 60; i++)
        {
            var snapshot = await Dispatcher.UIThread.InvokeAsync(() => (
                user: _vm?.DisplayRows.OfType<UserRow>()
                    .Any(r => r.Text.Contains(afterLoadSend, StringComparison.Ordinal)) ?? false,
                busy: _vm?.IsBusy ?? false));
            accepted |= snapshot.user;
            if (accepted && !snapshot.busy)
            {
                turnEnded = true;
                break;
            }
            await Task.Delay(250);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            probe.Add($"send.accepted={accepted}");
            probe.Add($"send.turnEnded={turnEnded}");
            probe.Add($"send.queued={_vm?.QueuedMessages.Count ?? -1}");
            probe.Add($"send.awaitingUser={_vm?.ActiveSessionRuntime?.Rows.Any(r => r is PermissionCardRow { IsResolved: false } or ElicitationCardRow { IsResolved: false }) ?? false}");
            probe.Add($"send.status='{_vm?.StatusText}'");
        });
        await ShotAsync(dir, "51c-load-session-send");
        await DumpTreeAsync(dir, "51c-load-session-send");

        // 关掉唯一的 agent：没有可载入的连接，入口应变灰。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var tab = _vm?.SessionTabs.FirstOrDefault();
            if (tab is not null) _vm!.CloseSessionTabCommand.Execute(tab);
        });
        await Task.Delay(1500);
        static string ButtonState(Button b) =>
            (b.IsEffectivelyEnabled ? "on" : "off")
            + (b.Classes.Contains(":disabled") ? "!d" : "")
            + (b.IsEnabled ? "" : "!raw");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            probe.Add($"hasLiveAgentAfterClose={_vm?.HasLiveAgent}");
            probe.Add($"tabsAfterClose={_vm?.SessionTabs.Count}");
            probe.Add($"canExecuteAfterClose={_vm?.LoadSessionCommand.CanExecute(null)}");
            _vm?.ToggleHistoryCommand.Execute(null);
        });
        await Task.Delay(800);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // 命令闸门在 Avalonia 里落成 IsEffectivelyEnabled，Button 用它去挂 :disabled；
            // 直接读 IsEnabled 拿到的是属性原值，永远是 true。
            probe.Add("loadButtons=" + string.Join(",", this.GetVisualDescendants().OfType<Button>()
                .Where(b => ReferenceEquals(b.Command, _vm?.LoadSessionCommand))
                .Select(ButtonState)));
            probe.Add("resumeButtons=" + string.Join(",", this.GetVisualDescendants().OfType<Button>()
                .Where(b => ReferenceEquals(b.Command, _vm?.ResumeSessionCommand))
                .Select(ButtonState)));
        });
        await ShotAsync(dir, "51b-load-session-disabled");
        await DumpTreeAsync(dir, "51b-load-session-disabled");
        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "51-load-session.probe.txt"),
                string.Join("\n", probe) + "\n"));
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));
    }
    /// <summary>composer 待发送缩略图 → 全窗灯箱（与 Markdown 图片同一条预览路径）。</summary>
    private void OnPendingImageClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ImageAttachment image) return;
        try
        {
            ImageLightbox.Show(TopLevel.GetTopLevel(this), new Avalonia.Media.Imaging.Bitmap(image.FilePath));
        }
        catch (Exception ex)
        {
            _vm?.NoteUi("图片预览失败：" + ex.Message);
        }
    }

    /// <summary>
    /// worker 工具条的「更多配置」：展开 / 收起卡片内的抽屉。
    /// nx 的 `.config-drawer` 是 `position:absolute` 的卡片内浮层，不是系统弹出层。
    /// </summary>
    private void OnWorkerConfigMoreClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is { } vm) vm.WorkerConfigDrawerOpen = !vm.WorkerConfigDrawerOpen;
    }

    /// <summary>主输入卡的「更多」抽屉：组被折进抽屉后由这枚键开合（同 worker 卡）。</summary>
    private void OnComposerConfigMoreClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is { } vm) vm.ComposerConfigDrawerOpen = !vm.ComposerConfigDrawerOpen;
    }

    /// <summary>
    /// nx `.composer-shell:focus-within` 的等价实现：Border 自己不参与焦点，
    /// 用输入框（以及壳内下拉）的焦点事件回读焦点是否还落在壳内，切 `hasFocus` 类。
    /// </summary>
    private void OnComposerFocusChanged(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(UpdateComposerFocus, DispatcherPriority.Input);

    private void UpdateComposerFocus()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        // 两处输入卡是同一个组件（chat / worker）：`:focus-within` 的焦点环必须同时生效。
        // 工作台那一片在 DataTemplate 里，名字不在窗口 namescope，只能按可视树找 ——
        // 顺带把「以后再加一处 composerShell」也覆盖掉。
        foreach (var shell in this.GetVisualDescendants().OfType<Border>())
        {
            if (!shell.Classes.Contains("composerShell")) continue;
            shell.Classes.Set("hasFocus", focused is not null && IsInside(focused, shell));
        }
    }

    private static bool IsInside(Visual node, Visual ancestor)
    {
        for (Visual? v = node; v is not null; v = v.GetVisualParent())
        {
            if (ReferenceEquals(v, ancestor)) return true;
        }
        return false;
    }

    /// <summary>把某一行滚到视口上方（取证用：工具批落在回合中段，不滚动看不到）。</summary>
    private void ScrollRowIntoView(TranscriptRow row)
    {
        if (_scroll is null) return;
        if (FindPresenter(this, row) is not { } presenter) return;
        if (presenter.TranslatePoint(new Point(0, 0), _scroll) is not { } point) return;
        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, _scroll.Offset.Y + point.Y - 40));
    }

    private static Visual? FindPresenter(Visual root, object dataContext)
    {
        foreach (var child in root.GetVisualChildren())
        {
            if (child is Avalonia.Controls.Presenters.ContentPresenter { DataContext: { } dc }
                && ReferenceEquals(dc, dataContext)) return child;
            if (FindPresenter(child, dataContext) is { } found) return found;
        }

        return null;
    }

    /// <summary>
    /// 上下文统计探针（<c>COAX_PROBE_CTX=1</c>）：把 ChatACP
    /// <c>sessionControllerUsage.test.ts</c> 的 META 夹具直接喂给窗口 VM 的生产方法，
    /// 核对「回合末权威值 / 实时白名单 + 1500 ms 节流 / 分母 250000」三条。
    /// </summary>
    private async Task RunContextStatsProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        if (vm is null)
        {
            lines.Add("[CTX0] vm=<null>");
            WriteProbe(dir, "56-context.probe.txt", lines);
            return;
        }

        const string metaJson = """
        {
          "modelId": "deepseek/deepseek-v4-flash",
          "totalTokens": 138837,
          "inputTokens": 138488,
          "outputTokens": 349,
          "cachedReadTokens": 138368,
          "reasoningTokens": 0,
          "usage": { "inputTokens": 1888869, "outputTokens": 7614, "totalTokens": 1896483,
                     "cachedReadTokens": 1882496, "modelCalls": 14, "numTurns": 14 }
        }
        """;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.ProbeResetLiveUsage();
            lines.Add($"[CTX0] initial used={vm.ProbeTurnUsed} window={vm.ProbeContextWindow} pct={vm.ContextDonutPercent:0}");

            // 生产路径读的是 prompt 结果对象根上的 _meta，这里按同一层级包一层。
            var result = new JsonObject { ["_meta"] = JsonNode.Parse(metaJson) };
            vm.ProbeApplyPromptUsage(result);
            var finalUsed = vm.ProbeTurnUsed;
            var finalPct = vm.ContextDonutPercent;
            lines.Add($"[CTX1] final used={finalUsed} window={vm.ProbeContextWindow} " +
                      $"pct={finalPct:0} title='{vm.ContextDonutTitle}'");

            // 实时：通知根 _meta.totalTokens=45421（tool_call 白名单）→ 接受；同值 / 太快 → 拒绝。
            var first = vm.ProbeApplyLiveUsage("tool_call", 45_421, 10_000);
            lines.Add($"[CTX2] liveAccepted={first} used={vm.ProbeTurnUsed} pct={vm.ContextDonutPercent:0}");
            var dup = vm.ProbeApplyLiveUsage("tool_call", 45_421, 12_000);
            var tooFast = vm.ProbeApplyLiveUsage("agent_message_chunk", 99_999, 10_400);
            var later = vm.ProbeApplyLiveUsage("agent_message_chunk", 99_999, 20_000);
            var nonLive = vm.ProbeApplyLiveUsage("usage_update", 12_345, 40_000);
            lines.Add($"[CTX3] dup={dup} throttled={tooFast} later={later} nonLive={nonLive} " +
                      $"used={vm.ProbeTurnUsed} pct={vm.ContextDonutPercent:0}");

            var pctFinal = vm.ContextDonutPercent;
            lines.Add($"[CTX4] window={vm.ProbeContextWindow} finalUsed={finalUsed} finalPct={finalPct:0} " +
                      $"ok={finalUsed == 138_837 && finalPct == 56} liveUsed={vm.ProbeTurnUsed} livePct={pctFinal:0}");
        });

        await ShotAsync(dir, "56-context");
        WriteProbe(dir, "56-context.probe.txt", lines);
    }

/// <summary>
    /// 上下文窗口分母探针（<c>COAX_PROBE_CTXWINDOW=1</c>）：核对「agent 上报的会话窗口
    /// （<c>x.ai/session/info</c>）优先于模型元数据」这条回路真的接通了。
    /// <para>
    /// 判据：① 模型元数据里 grok-4.7-build-fast 的窗口是 512,000；② mock agent 的
    /// <c>session/info</c> 报 635,000；③ 会话上的有效窗口应是 635,000 而不是 512,000，
    /// 也不是缺省 250,000；④ 切到 grok-4.6 后上报值被清掉、分母回落到该模型的 256,000。
    /// </para>
    /// </summary>
    private async Task RunContextWindowProbeAsync(string dir)
    {
        var lines = new List<string>();
        // 会话 VM 是首帧之后才接管的（AttachViewModel）：这里等它，不要一看到 null 就判失败。
        for (var i = 0; i < 100 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            lines.Add("[CW0] vm=<null>（10s 内未接管）");
            lines.Add($"[CW9] ok=False");
            WriteProbe(dir, "58-context-window.probe.txt", lines);
            return;
        }

        // 静态取证（--mock 无 --autorun）时工作区里没有会话：先起一个，分母才有意义。
        if (vm.ProbeActiveSession is null)
        {
            await vm.NewSessionCommand.ExecuteAsync(null);
            for (var i = 0; i < 200 && vm.ProbeActiveSession?.Session is null; i++) await Task.Delay(100);
        }

        var modelWindow = 0L;
        var effective = 0L;
        var reported = "no-session";
        var switchWindow = 0L;
        var backWindow = 0L;

        // 等 session/info 回来：newSession 末尾是异步发的，探针可能抢在前面。
        var session = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeActiveSession?.Session);
        for (var i = 0; i < 40 && session is not null; i++)
        {
            if (session.ContextWindowTokens is { } probe && probe > 0) break;
            await Task.Delay(100);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (session is null) return;
            modelWindow = session.ModelContextWindow() ?? 0;
            reported = session.ContextWindowTokens?.ToString("N0") ?? "null";
            effective = vm.ProbeContextWindowTokens;
        });

        if (session is not null)
        {
            try
            {
                await session.SetModelAsync("grok-4.6");
                switchWindow = await WaitWindowAsync(vm, session);
                await session.SetModelAsync("grok-4.7-build-fast");
                backWindow = await WaitWindowAsync(vm, session);
            }
            catch (Exception ex)
            {
                lines.Add("[CW9] 切模型失败：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        lines.Add($"[CW1] modelWindow={modelWindow:N0} reported={reported} effective={effective:N0}");
        lines.Add($"[CW2] afterSwitch(grok-4.6)={switchWindow:N0} afterBack(grok-4.7-build-fast)={backWindow:N0}");
        // mock 的 session/info 恒定报 635,000（真实 agent 报了 override 就是这个形态）：
        // 分母必须采信它，而不是模型元数据（grok-4.7 是 2,000,000），也不是缺省 250,000；
        // 切模型后上报值仍优先（agent 重新给了 session 值），不会掉回模型元数据。
        var preferReported = effective == 635_000 && reported == "635,000";
        var notModelWindow = effective != modelWindow;
        var notDefault = effective != 250_000;
        var survivesModelSwitch = switchWindow == 635_000 && backWindow == 635_000;
        // 兜底口径：agent 不答 session/info 时（旧 mock 二进制 / COAX_MOCK_NO_SESSION_INFO=1
        // 直接驱动 mock），分母必须回落到模型元数据，不能停在缺省 250000。
        var noReported = reported == modelWindow.ToString("N0");
        var fallbackOk = effective == modelWindow && effective != 250_000;
        lines.Add($"[CW3] preferReported={preferReported} notModelWindow={notModelWindow} " +
                  $"notDefault={notDefault} survivesModelSwitch={survivesModelSwitch} noReported={noReported}");
        var cw4Ok = noReported ? fallbackOk : preferReported && notModelWindow && notDefault && survivesModelSwitch;
        lines.Add(noReported
            ? $"[CW4] ok={cw4Ok} · agent 未上报窗口，分母回落模型元数据 {modelWindow:N0}（effective={effective:N0}）"
            : cw4Ok
                ? "[CW4] ok=True · 分母采信 agent 上报值，且与模型元数据无关"
                : "[CW4] ok=False · 分母口径未接通");
        WriteProbe(dir, "58-context-window.probe.txt", lines);
    }

    /// <summary>切模型后等分母回来（agent 重新答一次 session/info），最多 5 s。</summary>
    private static async Task<long> WaitWindowAsync(MainWindowViewModel vm, GrokSession session)
    {
        for (var i = 0; i < 50; i++)
        {
            if (session.ContextWindowTokens is { } tokens && tokens == 635_000) break;
            await Task.Delay(100);
        }
        return await Dispatcher.UIThread.InvokeAsync(() => (long)vm.ProbeContextWindowTokens);
    }

    /// <summary>
    /// 按钮白框探针（<c>COAX_PROBE_BUTTONS=1</c>）：枚举当前真实窗口里所有可见按钮，
    /// 逐个强制 <c>:pointerover</c> / <c>:pressed</c> 与焦点，然后整窗渲染并统计纯白像素。
    /// 「白框」的判定是控件外扩 4px 环上的 #FFFFFF：深色主题里正常状态不会出现纯白。
    /// 同时把每个按钮的客户区矩形落盘，供外部低层鼠标逐个点击复核。
    /// </summary>
    private async Task RunButtonsProbeAsync(string dir)
    {
        var lines = new List<string>();
        var coords = new System.Text.StringBuilder();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Task.Delay(300);

        var buttons = await Dispatcher.UIThread.InvokeAsync(() =>
            this.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Bounds.Width > 0 && b.Bounds.Height > 0)
                .ToList());

        lines.Add($"[BT0] visibleButtons={buttons.Count}");
        var fails = 0;
        for (var i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            var name = string.IsNullOrEmpty(b.Name) ? "-" : b.Name;
            var cls = b.Classes.Count == 0 ? "-" : string.Join('.', b.Classes);
            var tip = (ToolTip.GetTip(b) as string ?? "").Replace('\r', ' ').Replace('\n', ' ');
            var box = await Dispatcher.UIThread.InvokeAsync(() =>
                new Rect(b.TranslatePoint(new Point(0, 0), this) ?? default, b.Bounds.Size));

            var hover = await MeasureWhiteAsync(b, ":pointerover", focus: false);
            var pressed = await MeasureWhiteAsync(b, ":pressed", focus: false);
            var focus = await MeasureWhiteAsync(b, null, focus: true);
            var bad = hover.Ring > 0 || pressed.Ring > 0 || focus.Ring > 0;
            if (bad) fails++;
            lines.Add($"[BT{i + 1}] name='{name}' classes='{cls}' box={box.X:0},{box.Y:0},{box.Width:0}x{box.Height:0} " +
                      $"hover={hover.Whole}/{hover.Ring} pressed={pressed.Whole}/{pressed.Ring} " +
                      $"focus={focus.Whole}/{focus.Ring} tip='{(tip.Length > 40 ? tip[..40] : tip)}'");
            coords.AppendLine($"{i + 1}\t{box.X + box.Width / 2:0}\t{box.Y + box.Height / 2:0}\t" +
                              $"{box.Width:0}x{box.Height:0}\t{name}\t{cls}\t{tip}");
        }

        lines.Add($"[BT9] fails={fails} total={buttons.Count}");
        File.WriteAllText(Path.Combine(dir, "57-buttons.coords.txt"),
            "idx\tx\ty\tsize\tname\tclasses\ttip\n" + coords);
        await ShotAsync(dir, "57-buttons");
        WriteProbe(dir, "57-buttons.probe.txt", lines);
    }

    private readonly record struct WhiteCount(int Whole, int Ring);

    private async Task<WhiteCount> MeasureWhiteAsync(Button b, string? pseudo, bool focus)
    {
        var result = new WhiteCount(0, 0);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (pseudo is not null) ((IPseudoClasses)b.Classes).Set(pseudo, true);
            if (focus) b.Focus();
        });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var w = (int)Math.Round(Bounds.Width);
            var h = (int)Math.Round(Bounds.Height);
            if (w <= 0 || h <= 0) return;
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new PixelSize(w, h), new Vector(96, 96));
            bitmap.Render(this);
            var stride = w * 4;
            var handle = Marshal.AllocHGlobal(stride * h);
            var buf = new byte[stride * h];
            try
            {
                bitmap.CopyPixels(new PixelRect(0, 0, w, h), handle, stride * h, stride);
                Marshal.Copy(handle, buf, 0, buf.Length);
            }
            finally
            {
                Marshal.FreeHGlobal(handle);
            }

            var whole = 0;
            for (var o = 0; o < buf.Length; o += 4)
                if (buf[o] > 250 && buf[o + 1] > 250 && buf[o + 2] > 250) whole++;

            var box = new Rect(b.TranslatePoint(new Point(0, 0), this) ?? default, b.Bounds.Size);
            var x0 = Math.Max(0, (int)box.X - 4);
            var x1 = Math.Min(w - 1, (int)box.Right + 4);
            var y0 = Math.Max(0, (int)box.Y - 4);
            var y1 = Math.Min(h - 1, (int)box.Bottom + 4);
            var ring = 0;
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    if (x >= box.X && x <= box.Right && y >= box.Y && y <= box.Bottom) continue;
                    var o = (y * w + x) * 4;
                    if (buf[o] > 250 && buf[o + 1] > 250 && buf[o + 2] > 250) ring++;
                }
            }
            result = new WhiteCount(whole, ring);
            if (pseudo is not null) ((IPseudoClasses)b.Classes).Set(pseudo, false);
        });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        return result;
    }
    /// <summary>
    /// 启动时间线：从窗口可见起按 <see cref="Program.ShotTimeline"/> 的时刻各抓一帧（PNG + 布局树 + 样式），
    /// 并在 <c>timeline.txt</c> 里记当时的列宽读数，用于判「首帧即骨架、全程无纯色帧、无列宽跳变」。
    /// </summary>
    private async Task RunShotTimelineAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new List<string>();
        foreach (var at in Program.ShotTimeline)
        {
            // 时刻按进程起点折算（§4.5）：窗口出现前的帧会被跳过，日志里写明抓到的是哪一拍。
            var wait = at * 1000 - Program.StartedAt.Elapsed.TotalMilliseconds;
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait));
            var name = FormattableString.Invariant($"t{at:0.0}");
            await ShotAsync(dir, name);
            await DumpTreeAsync(dir, name);
            var columns = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
            log.Add(FormattableString.Invariant(
                $"{name} at={at:0.0}s elapsed={Program.StartedAt.Elapsed.TotalMilliseconds:0}ms {columns}"));
        }
        File.WriteAllText(Path.Combine(dir, "timeline.txt"), string.Join('\n', log) + "\n");
        if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
    }

    /// <summary>探针口径：取纯文本末尾 <paramref name="count"/> 行的可见内容。</summary>
    private static string TailLines(string text, int count) =>
        string.Join("\\n", text.Split('\n').Select(l => l.TrimEnd()).TakeLast(count));

    private async Task ShotAsync(string dir, string name)
    {
        // 截图把整窗渲染一遍并在 UI 线程上编码 PNG（1440x900 约 1 s）。取证自身的开销单独打标，
        // 整场 frameGap 里 >=1 s 的长帧才能和用户操作区分开。
        Program.ShotStage = "shot:" + name;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var width = (int)Math.Round(Bounds.Width);
        var height = (int)Math.Round(Bounds.Height);
        if (width <= 0 || height <= 0) return;
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96));
        bitmap.Render(this);
        var path = Path.Combine(dir, name + ".png");
        await Dispatcher.UIThread.InvokeAsync(() => bitmap.Save(path, PngBitmapEncoderOptions.Default));
    }

    /// <summary>
    /// token 配色旁证：把可见 TextBlock 里挂了 <c>tok*</c> / <c>mdInlineCode</c> 类的 Run
    /// 连同解析后的前景色落盘。截图看色差会受缩放着色影响，色值文本是可复核的读数。
    /// </summary>
    private async Task DumpTokenColorsAsync(string dir, string name)
    {
        // 色值转储要遍历所有 TextBlock 的 Run，属于取证开销：单独打标。
        Program.ShotStage = "dump:" + name;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var sb = new System.Text.StringBuilder();
            var runs = this.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Inlines is not null)
                .SelectMany(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>())
                .Where(r => r.Classes.Any(c => c.StartsWith("tok", StringComparison.Ordinal)
                    || c == "mdInlineCode"
                    || c == "mdFileRef"
                    || c == "mdLink"))
                .ToList();
            sb.Append($"runs={runs.Count}\n");
            foreach (var r in runs)
            {
                var cls = string.Join('.', r.Classes);
                var color = r.Foreground is ISolidColorBrush b ? b.Color.ToString() : "<null>";
                var text = (r.Text ?? "").Replace("\r", "").Replace("\n", "\\n");
                if (text.Length > 48) text = text[..48] + "…";
                sb.Append($"{cls}\t{color}\t{text}\n");
            }
            File.WriteAllText(Path.Combine(dir, name + ".tokens.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// 行文本长度：分段取证只需要「这一行装了多少字」，按行类型取对应正文即可，
    /// 不展开 Markdown 也不实例化控件（视口外的行在可视树里不存在）。
    /// </summary>
    private static int RowTextLength(TranscriptRow row) => row switch
    {
        UserRow u => u.Text.Length,
        AssistantRow a => a.Text.Length,
        ThoughtRow t => t.Text.Length,
        ToolBatchRow b => b.Items.Sum(i => i.Title.Length + i.Sections.Sum(s => s.BodyLength)),
        ToolRow r => r.Title.Length + r.Sections.Sum(s => s.BodyLength),
        SystemRow s => s.Text.Length,
        LogRow l => l.Text.Length,
        ErrorRow e => e.Text.Length,
        PlanRow p => p.Entries.Sum(x => x.Content.Length),
        _ => 0,
    };

    /// <summary>
    /// Geometry side-evidence for the screenshot: dump the visual tree with each node's arranged bounds.
    /// Readable numbers beat pixel guessing when checking whether a panel clips its content.
    /// </summary>
    /// <summary>文件树选中态旁证：选中路径、IsSelected、是否在可见行里、展开的目录链。</summary>
    private string FileTreeSelectionProbe()
    {
        var tree = _vm?.FileTree;
        if (tree is null) return "tree=null\n";
        var selected = tree.SelectedNode;
        return $"treeSelected={selected?.FullPath}\n" +
               $"treeSelectedIsSelected={selected?.IsSelected}\n" +
               $"treeSelectedVisible={(selected is not null && tree.Rows.Contains(selected))}\n" +
               "treeExpanded=" + string.Join(",", tree.Rows.Where(r => r.IsDir && r.IsExpanded).Select(r => r.RelPath)) + "\n";
    }

    private async Task DumpTreeAsync(string dir, string name)
    {
        // 可视树转储与 PNG 编码一样压在 UI 线程上，同样单独打标。
        Program.ShotStage = "dump:" + name;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // 取证时优先转储当前真正盖在主区上的那一层：Ctrl+P 面板 / 自动化页 / 工作台。
            Visual root = _vm?.QuickOpen?.IsOpen == true && this.FindControl<Control>("QuickOpenHost") is { } quickHost
                ? quickHost
                : _vm?.AutomationPageOpen == true && this.FindControl<Control>("AutomationPageHost") is { } automationHost
                    ? automationHost
                    : WorkbenchContent is not null && _vm?.WorkbenchOpen == true ? WorkbenchContent : this;
            var sb = new System.Text.StringBuilder();
            var lines = 0;
            void Walk(Visual v, int depth)
            {
                if (depth > 24 || lines > 12000) return;
                var b = v.Bounds;
                var kind = v.GetType().Name;
                var classes = (v as StyledElement)?.Classes is { Count: > 0 } c ? "." + string.Join('.', c) : "";
                var nm = (v as Control)?.Name is { Length: > 0 } n ? "#" + n : "";
                var visible = v is Visual && v is Control ctl2 && !ctl2.IsVisible ? " hidden" : "";
                // 输入框带上当前文本：截图可能被裁切/缩略，树转储给出可逐字核对的同一时刻状态。
                var text = v is TextBox tb && tb.Text is { Length: > 0 } tt
                    ? " text='" + (tt.Length > 120 ? tt[..120] + "…" : tt) + "'"
                    : "";
                sb.Append(' ', depth * 2)
                    .Append(kind).Append(nm).Append(classes)
                    .Append(" [").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                    .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']')
                    .Append(visible)
                    .Append(text)
                    .Append(MotionNote(v))
                    .AppendLine();
                lines++;
                foreach (var child in v.GetVisualChildren()) Walk(child, depth + 1);
            }
            Walk(root, 0);
            sb.AppendLine();
            sb.Append(DumpChains());
            File.WriteAllText(Path.Combine(dir, name + ".tree.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// 布局旁证：几个关键容器逐层打印祖先链（Bounds 在父级里的位置 / 期望尺寸 / 对齐 /
    /// Grid 行号列号 / 外边距 / 显式高度）。父子几何对不上时（例：主区面板只占半屏且贴底、
    /// 浮层落在窗口左上角），这一段能直接读出是哪一层改掉了尺寸或对齐，不必在 PNG 上猜。
    /// </summary>
    private static readonly string[] ChainProbes =
    [
        "WorkbenchPane", "CreateWorkerPopover", "WorkerHeadMenu",
    ];

    private string DumpChains()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var name in ChainProbes)
        {
            if (this.FindControl<Control>(name) is not { } target) continue;
            sb.Append("── chain: ").Append(name).AppendLine();
            Visual? v = target;
            while (v is not null)
            {
                var b = v.Bounds;
                sb.Append("   ").Append(v.GetType().Name);
                if ((v as Control)?.Name is { Length: > 0 } n) sb.Append('#').Append(n);
                if ((v as StyledElement)?.Classes is { Count: > 0 } c) sb.Append('.').Append(string.Join('.', c));
                sb.Append(" b=[").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                  .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']');
                if (v is Layoutable lay)
                {
                    sb.Append(" des=").Append((int)lay.DesiredSize.Width).Append('x').Append((int)lay.DesiredSize.Height)
                      .Append(" va=").Append(lay.VerticalAlignment)
                      .Append(" ha=").Append(lay.HorizontalAlignment)
                      .Append(" h=").Append(double.IsNaN(lay.Height) ? "auto" : lay.Height.ToString("0.##"))
                      .Append(" m=").Append(lay.Margin.ToString());
                }
                if (v is Control vc)
                {
                    sb.Append(" row=").Append(Avalonia.Controls.Grid.GetRow(vc))
                      .Append(" col=").Append(Avalonia.Controls.Grid.GetColumn(vc))
                      .Append(" rowSpan=").Append(Avalonia.Controls.Grid.GetRowSpan(vc));
                }
                if (v is Avalonia.Controls.Grid pg)
                {
                    sb.Append(" rows=").Append(pg.RowDefinitions.Count);
                    foreach (var rd in pg.RowDefinitions)
                    {
                        sb.Append('/').Append(rd.Height.ToString());
                    }
                }
                sb.AppendLine();
                v = v.GetVisualParent();
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Style side-evidence: dump the effective (computed) background / foreground / font / radius /
    /// padding of the controls mirrored from nx. Readable style numbers beat pixel guessing when
    /// judging whether a mirrored rule actually reached the control template.
    /// </summary>
    private static readonly System.Collections.Generic.HashSet<string> ProbedClasses =
    [
        "header", "brandTitle", "brandSubtitle", "agentLabel", "statusPill", "statusText", "iconBtn", "usageText",
        "fileMenuBtn", "composerInput", "paneTab",
        "bubble", "user", "assistant", "bubbleLabel", "userMark", "body", "msgCopy", "copied",
        "loadEarlier", "emptyState", "emptyArt", "emptyMark", "emptyTitle", "emptyHint",
        "emptyGlow", "emptyRing", "brandMark", "emptyBody", "suggestionChips", "suggestionChip",
        "rail", "bead", "batchBead", "statusLane", "toolSummary", "thoughtToggle", "toolDetail",
        "jsonTree", "jsonCopyBtn", "wsRunDot", "wsRailGlyph",
        "jumpWrap", "jumpBottom", "hasUnread", "toastItem",
        "usagePill", "usageDot", "composerShell", "composerToolbar", "headerSelect",
        "statusHalo", "statusDot", "donutTrack", "donutArc", "sendBtn", "msgGoal",
        "selectChevron", "paneTab", "paneApp", "paneMain", "panelSep",
        "historyPopover", "historyRow", "historyDot", "backdropGlass",
        "configLabel", "configInput",
        "navTitle", "navRail", "navItem", "navRow", "rowBtn", "rowAvatar", "rowDot",
        "dutyRail", "dutyBadge", "dutyPill",
        "wfEditor", "wfGutter", "wfGutterText", "wfRunInput", "wfRunBtn", "wfRunWrap",
        "wfChip", "wfChipDot", "wfPhasePill", "wfStepBadge", "wfStepDot", "wfLog", "wfLogLine", "wfLogEmpty", "wfResult",
        "mdCode", "mdCodeHead", "mdCodeLang", "mdCodeText", "hunkCard", "editorTab", "editorTabLabel",
        "planTitle", "planBadge",
        "insApp", "insHeader", "insTitle", "insPill", "insDot", "insCounts",
        "insNav", "insNavSection", "insNavItem", "insNavItemMain", "insNavItemTitle", "insNavItemSub",
        "insBadge", "insStatusDot",
        "insEmpty", "insEmptyTitle", "insEmptyHint",
        "insRunView", "insRunHeader", "insRunName", "insRunMeta",
        "insCard", "insListTitle", "insKv", "insKvKey", "insKvVal",
        "insUsage", "insUsageBar", "insUsageFill", "insUsageUnknown",
        "insSteps", "insStepPill", "insStepDot", "insStepCount",
        "insTimeline", "insTimelineEmpty", "insTimelineMore", "insDashed",
        "insEventRow", "insEventTime", "insEventBadge", "insEventMsg",
        "insFooter", "insFooterBtn", "insFooterNote", "insFooterFileText",
        "elicitationCard", "elicProgress", "elicProgressText", "elicDots", "elicDotRing", "elicDot",
        "elicBody", "elicField", "elicLabel", "elicDesc", "elicInput", "elicCheck",
        "elicOptions", "elicOptionRing", "elicOption", "elicStrip", "elicMarker", "elicOptionBody",
        "elicOptionLabel", "elicOptionDesc", "elicNav", "elicNavBtn", "elicActions",
        "batchSummary", "batchChevron", "toolBatchList", "toolBatchItem", "batchBead", "batchLabel",
        "sessionTabs", "sessionTab", "sessionTabLabel", "tabBusyDot", "tabPermMark",
        "workerTranscript", "workerEmpty", "workerEmptyTitle", "workerView", "workflowView",
        "workerHead", "workerHeadBody", "chRow1", "chRow2", "runName", "runMeta", "chSelect",
        "sectionHead", "sectionHeadTitle", "sectionCount", "sectionHint", "navEmpty",
        "navBrandRow", "navBrandTitle", "navBrandMark", "navBrandDot", "navCollapse",
        "newWorker", "searchRow", "navSearch", "searchGlyph", "headIconBtn",
        "rowName", "rowSub", "rowGlyph", "navRailBar", "railAdd", "railWorker", "railBtn",
        "workerEmptyArt", "workerEmptyGlow", "workerEmptyRing", "workerEmptyBody", "workerEmptyMark",
        "navPopover", "navPopoverTitle", "popField", "fieldCaption", "popHint", "popSelect", "popInput",
        "popCheck", "dutyPills", "rowAgent", "relTime", "workerSuggestionChips", "workerSuggestionChip",
        "chMenu",
        "emptyKeys", "emptyKbd", "emptyKeyHint",
        // 文件查看器 / Markdown：取证时把这些类的实际前景、字号、底色打进 style.txt。
        "keyword", "string", "comment", "number", "symbol", "codeLineNo", "viewerLine", "termRow",
        "miniBtn", "pathBtn", "railAdd", "railWorker", "elicNavBtn", "insFooterBtn",
        "mdText", "mdH1", "mdH2", "mdH3", "mdBullet", "mdTask", "mdQuote", "mdQuoteText",
        "mdRule", "mdCode", "mdCodeHead", "mdCodeLang", "mdCodeText",
        "mdTable", "mdTableCell", "mdTableHead", "mdTableCellBox", "mdTableHeadBox",
        "mdImage", "mdImageAlt", "mdLink",
        // agent 运行记录页（原终端条带，已迁成独立页）：状态、摘要、停止键、输出抽屉的实际样式与文本。
        "agentTermStrip", "agentTermSummary", "agentTermIcon",
        "agentTermRow", "agentTermCmd", "agentTermState", "agentTermMeta", "agentTermGlyph",
        "agentTermStop", "agentTermClear", "agentTermDrawer", "agentTermOutput", "agentRunChip",
        // 上下文压缩卡：表头 / meta / 展开体 / 滚动区 / 空态 / Memory 的实际属性；
        // 卡片是 probed 根，内部 mdText 随 underProbed 一起落盘（字号证据）。
        "compactionRow", "compactionRail", "compactionHead", "compactionIcon", "compactionSpin",
        "compactionTitle", "compactionMeta", "compactionBody", "compactionScroll",
        "compactionEmpty", "compactionMemoryBox", "compactionMemory",
    ];

    /// <summary>dump 用的短文本（压掉换行、截断），让控件当前值可以直接读出来。
    /// Markdown 行是 Inlines 而非 Text，按 Run 串起来才能读到实际内容。</summary>
    private static string Quote(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "-";
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 48 ? flat : flat[..48] + "…";
    }

    private static string QuoteText(TextBlock tb)
    {
        var text = tb.Text;
        if (string.IsNullOrEmpty(text) && tb.Inlines is { Count: > 0 })
            text = string.Concat(tb.Inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
        return Quote(text);
    }

    private static string ShadowText(Avalonia.Media.BoxShadows shadows)
    {
        if (shadows.Count == 0) return "-";
        var parts = new List<string>(shadows.Count);
        for (var i = 0; i < shadows.Count; i++)
        {
            var x = shadows[i];
            parts.Add(FormattableString.Invariant(
                $"{x.OffsetX:0.##},{x.OffsetY:0.##},{x.Blur:0.##},{x.Spread:0.##} #{x.Color.A:X2}{x.Color.R:X2}{x.Color.G:X2}{x.Color.B:X2}"));
        }
        return string.Join(';', parts);
    }

    private static string BrushText(Avalonia.Media.IBrush? brush) => brush switch
    {
        null => "-",
        Avalonia.Media.SolidColorBrush s => "#" + s.Color.A.ToString("X2") + s.Color.R.ToString("X2") + s.Color.G.ToString("X2") + s.Color.B.ToString("X2"),
        Avalonia.Media.Immutable.ImmutableSolidColorBrush i => "#" + i.Color.A.ToString("X2") + i.Color.R.ToString("X2") + i.Color.G.ToString("X2") + i.Color.B.ToString("X2"),
        Avalonia.Media.LinearGradientBrush => "linear",
        _ => brush.GetType().Name,
    };

    private static string ThicknessText(Avalonia.Thickness t) =>
        t.Left == t.Right && t.Top == t.Bottom
            ? t.Left.ToString("0.##")
            : t.Left.ToString("0.##") + "," + t.Top.ToString("0.##") + "," + t.Right.ToString("0.##") + "," + t.Bottom.ToString("0.##");

    private async Task DumpStylesAsync(string dir, string name)
    {
        // 样式转储走全量可视树 + 文本落盘，属于取证开销：单独打标。
        Program.ShotStage = "dump:" + name;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var sb = new System.Text.StringBuilder();
            var lines = 0;
            void Walk(Visual v, bool underProbed)
            {
                if (lines > 6000) return; // 文件查看器的代码 token 会把行数顶到几千，上限放宽
                var hit = (v is StyledElement s0 && s0.Classes.Count > 0 && s0.Classes.Any(ProbedClasses.Contains))
                    // 模板里的下拉箭头没有类名，按名字单独捞出来确认它已塌陷（DesiredSize 归零）。
                    || v is Control { Name: "DropDownGlyph" };
                if ((hit || (underProbed && v is TextBlock)) && v is StyledElement se)
                {
                    var b = v.Bounds;
                    var hidden = v is Control c2 && !c2.IsVisible ? " hidden" : "";
                    sb.Append(v.GetType().Name).Append('.').Append(string.Join('.', se.Classes))
                      .Append(" [").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                      .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']').Append(hidden);
                    switch (v)
                    {
                        case Coax.Desktop.Controls.BackdropGlass frost:
                            sb.Append(" frost=").Append(frost.FrostProbe);
                            break;
                        case Border bd:
                            sb.Append(" bg=").Append(BrushText(bd.Background))
                              .Append(" line=").Append(BrushText(bd.BorderBrush))
                              .Append(" lw=").Append(ThicknessText(bd.BorderThickness))
                              .Append(" r=").Append(bd.CornerRadius.ToString())
                              .Append(" pad=").Append(ThicknessText(bd.Padding))
                              .Append(" sh=").Append(ShadowText(bd.BoxShadow));
                            break;
                        case Avalonia.Controls.Primitives.TemplatedControl tc:
                            sb.Append(" bg=").Append(BrushText(tc.Background))
                              .Append(" line=").Append(BrushText(tc.BorderBrush))
                              .Append(" lw=").Append(ThicknessText(tc.BorderThickness))
                              .Append(" r=").Append(tc.CornerRadius.ToString())
                              .Append(" pad=").Append(ThicknessText(tc.Padding))
                              .Append(" fs=").Append(tc.FontSize.ToString("0.##"))
                              .Append(" font=").Append(tc.FontFamily.Name);
                            // hover 反馈大多写在 `/template/ ContentPresenter` 上，按钮自身的 Background
                            // 读不到变化；把模板底也打出来，悬停前后可直接对比。
                            if (v is Button btn)
                            {
                                var tpl = btn.GetVisualDescendants()
                                    .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                                sb.Append(" tpl-bg=").Append(BrushText(tpl?.Background))
                                  .Append(" tpl-line=").Append(BrushText(tpl?.BorderBrush))
                                  .Append(" opacity=").Append(btn.Opacity.ToString("0.##"));
                            }
                            break;
                        case Panel p:
                            sb.Append(" bg=").Append(BrushText(p.Background));
                            break;
                        case TextBlock tb:
                            sb.Append(" fg=").Append(BrushText(tb.Foreground))
                              .Append(" fs=").Append(tb.FontSize.ToString("0.##"))
                              .Append(" fw=").Append(tb.FontWeight.ToString())
                              .Append(" font=").Append(tb.FontFamily.Name)
                              .Append(" pad=").Append(ThicknessText(tb.Padding))
                              .Append(" text=\"").Append(QuoteText(tb)).Append('"');
                            break;
                        case Avalonia.Controls.Shapes.Shape sh:
                            sb.Append(" fill=").Append(BrushText(sh.Fill))
                              .Append(" stroke=").Append(BrushText(sh.Stroke))
                              .Append(" sw=").Append(sh.StrokeThickness.ToString("0.##"));
                            // 弧线（donutArc）要看得出扫角：StreamGeometry 不回读路径文本，
                            // 能判定的是包围盒——弧从 12 点起顺时针，pct=1 时弦宽约 r*sin(3.6°)=0.38。
                            if (sh is Avalonia.Controls.Shapes.Path { Data: { } shapePath })
                            {
                                var pb = shapePath.Bounds;
                                sb.Append(" bounds=").Append(FormattableString.Invariant(
                                    $"({pb.X:0.##},{pb.Y:0.##} {pb.Width:0.##}x{pb.Height:0.##})"));
                            }
                            break;
                    }
                    // 下拉当前值 + 选项数：几何 dump 里补上“选中了哪个”（nx select 的 value）。
                    if (v is Avalonia.Controls.ComboBox combo)
                    {
                        sb.Append(" sel=").Append(Quote(combo.SelectedItem?.ToString()))
                          .Append(" items=").Append(combo.ItemCount);
                    }
                    sb.AppendLine();
                    lines++;
                }
                foreach (var child in v.GetVisualChildren()) Walk(child, underProbed || hit);
            }
            Walk(this, false);
            // composer 输入框的模板边框没有类名，但它是「输入时整块变黑 + 蓝框」的来源，
            // 按 PART_BorderElement 的名字单独取证；focus 与否都记录。
            if (this.FindControl<TextBox>("ComposerInput") is { } composer
                && composer.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_BorderElement") is { } part)
            {
                sb.Append("PROBE composerInput.PART_BorderElement bg=").Append(BrushText(part.Background))
                  .Append(" line=").Append(BrushText(part.BorderBrush))
                  .Append(" lw=").Append(ThicknessText(part.BorderThickness))
                  .Append(" focused=").Append(composer.IsFocused)
                  .AppendLine();
            }
            File.WriteAllText(Path.Combine(dir, name + ".style.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// 动效旁证：把节点的当前不透明度与变换矩阵读进 dump。动画/过渡进行中时这里就是中间值，
    /// 比在 PNG 上量像素可靠（例：spinner 的 RotateTransform.Angle、弹层进场的 translate+scale）。
    /// 只在「非恒等变换」或「挂了过渡」时才写，免得 dump 每行都拖一串数字。
    /// </summary>
    private static string MotionNote(Visual v)
    {
        var sb = new System.Text.StringBuilder();
        if (v.Opacity < 1)
        {
            sb.Append(" op=").Append(v.Opacity.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (v.RenderTransform is not { } t) return sb.ToString();
        var m = t.Value;
        var transitions = v is Avalonia.Animation.Animatable { Transitions.Count: > 0 };
        if (m.IsIdentity && !transitions) return sb.ToString();

        sb.Append(" tf=").Append(t.GetType().Name).Append(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $" m[{m.M11:0.###} {m.M12:0.###} {m.M21:0.###} {m.M22:0.###} {m.M31:0.##} {m.M32:0.##}]"));
        return sb.ToString();
    }

    private static string Sanitize(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray();
        return new string(chars).Trim('-');
    }

}
