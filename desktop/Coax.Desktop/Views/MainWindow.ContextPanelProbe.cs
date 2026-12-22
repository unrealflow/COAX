#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp.Leader;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 输入栏上下文用量 hover 面板的真实宿主探针（<c>COAX_PROBE_CTXPANEL=1</c>，
/// 场景 <c>probe.ps1 shot context-panel</c>）：
/// 合成 PointerEntered/Exited 走生产事件链 → 面板开合、字段来自同一份用量、窄窗夹取、
/// 切到 Super 全局会话后同一枚环 / 同一份面板仍生效。
/// 报告写 <c>59-context-panel.probe.txt</c>。
/// </summary>
public partial class MainWindow
{
    internal async Task RunContextPanelProbeAsync(string dir)
    {
        var started = DateTime.UtcNow;
        void Trace(string stage) => File.AppendAllText(
            Path.Combine(dir, "59-context-panel.trace.txt"),
            $"{DateTime.UtcNow - started} {stage}\n");
        Trace("start");
        var lines = new List<string>();
        var vm = await WaitForViewModelAsync();
        Trace($"vm={vm is not null}");
        var donut = await WaitForNamedAsync<Border>("ContextDonutHit");
        Trace($"donut={donut is not null}");
        var panel = await WaitForNamedAsync<Border>("ContextUsagePopover");
        Trace($"panel={panel is not null}");
        if (vm is null || donut is null || panel is null)
        {
            lines.Add($"CTXPANEL.setup ok=False vm={vm is not null} donut={donut is not null} panel={panel is not null}");
            WriteProbe(dir, "59-context-panel.probe.txt", lines);
            return;
        }

        // 用与 ContextStats 探针同一份 ChatACP 夹具喂生产方法，面板字段从这里取。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.Composer.SetContextWindow(262_144);
            vm.ProbeApplyPromptUsage(new JsonObject
            {
                ["_meta"] = JsonNode.Parse("""
                {
                  "modelId": "deepseek-v4.1-flash",
                  "inputTokens": 115102,
                  "outputTokens": 798,
                  "totalTokens": 150888,
                  "cachedReadTokens": 112433,
                  "reasoningTokens": 190,
                  "usage": {
                    "inputTokens": 633965,
                    "outputTokens": 5121,
                    "totalTokens": 639086,
                    "cachedReadTokens": 609000,
                    "modelCalls": 6,
                    "apiDurationMs": 72000,
                    "numTurns": 6,
                    "modelUsage": {
                      "deepseek-v4.1-flash": {
                        "inputTokens": 633965, "outputTokens": 5121, "totalTokens": 639086,
                        "modelCalls": 6, "apiDurationMs": 72000
                      }
                    }
                  }
                }
                """),
            });
        });
        var snapshot = vm.Composer.ContextPanel.Snapshot;
        Trace($"fields title='{snapshot.Title}'");
        var fieldsOk = snapshot.Title == "Context 用量 · 150,888 / 262,144 (58%)" &&
                       snapshot.TurnInputText == "115,102（缓存读取 112,433）" &&
                       snapshot.SessionCallsText == "6 · API 耗时 1.2min" &&
                       snapshot.Models.Count == 1;
        lines.Add($"CTXPANEL.fields ok={fieldsOk} title='{snapshot.Title}' " +
                  $"input='{snapshot.TurnInputText}' calls='{snapshot.SessionCallsText}' models={snapshot.Models.Count}");

        // 普通会话：合成 hover → 140 ms 延迟后开；移出立即关。
        await HoverAsync(donut, entered: true);
        Trace("hover-enter-raised");
        var opened = await WaitContextPanelUiAsync(() => vm.ContextPanelOpen && panel.IsVisible, 1200);
        Trace($"opened={opened}");
        var openedState = opened
            ? $"open={vm.ContextPanelOpen} visible={panel.IsVisible}"
            : $"open={vm.ContextPanelOpen} visible={panel.IsVisible}";
        lines.Add($"CTXPANEL.normal-hover-opens ok={opened} {openedState}");

        await Task.Delay(180);
        var geometry = await Dispatcher.UIThread.InvokeAsync(() => PanelGeometry(panel));
        lines.Add($"CTXPANEL.normal-panel-visible ok={geometry.Visible} {geometry.Text}");
        // 面板只读：无复制按钮 / 无任何按钮、环无 ToolTip、面板不参与命中测试。
        var passive = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var donutTip = ToolTip.GetTip(donut) as string ?? "";
            var donutButtons = donut.GetVisualDescendants().OfType<Button>().Count();
            var panelButtons = panel.GetVisualDescendants().OfType<Button>().Count();
            var panelHit = panel.IsHitTestVisible;
            return (donutTip, donutButtons, panelButtons, panelHit);
        });
        var passiveOk = passive.donutTip.Length == 0 && passive.donutButtons == 0 &&
                        passive.panelButtons == 0 && !passive.panelHit;
        lines.Add($"CTXPANEL.passive-readonly ok={passiveOk} donutTip='{passive.donutTip}' " +
                  $"donutButtons={passive.donutButtons} panelButtons={passive.panelButtons} " +
                  $"hitTest={passive.panelHit}");
        await ShotAsync(dir, "59-context-panel");

        // 窄窗：宽度压到 900（窗口下限），面板仍须落在视口内。
        await Dispatcher.UIThread.InvokeAsync(() => Width = 900);
        Trace("width-900-set");
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(PlaceContextPanel);
        Trace("placed-narrow");
        var narrow = await Dispatcher.UIThread.InvokeAsync(() => PanelGeometry(panel));
        lines.Add($"CTXPANEL.narrow-fit ok={narrow.Fits} {narrow.Text}");

        await HoverAsync(donut, entered: false);
        Trace("hover-exit-raised");
        var closed = await WaitContextPanelUiAsync(() => !vm.ContextPanelOpen && !panel.IsVisible, 800);
        Trace($"closed={closed}");
        lines.Add($"CTXPANEL.hover-exit-closes ok={closed} open={vm.ContextPanelOpen} visible={panel.IsVisible}");

        // Super 全局会话：同一个输入卡 / 同一个面板，切过去后 hover 仍能开。
        await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateSuperAgentCommand.Execute(null));
        Trace("super-command");
        var superReady = await WaitContextPanelUiAsync(() => vm.IsSuperSurface, 4000);
        Trace($"superReady={superReady}");
        await Task.Delay(250);
        var superDonut = await WaitForNamedAsync<Border>("ContextDonutHit");
        Trace($"superDonut={superDonut is not null}");
        var superOpened = false;
        var superTitle = "";
        if (superDonut is not null)
        {
            await HoverAsync(superDonut, entered: true);
            superOpened = await WaitContextPanelUiAsync(() => vm.ContextPanelOpen && panel.IsVisible, 1200);
            superTitle = vm.Composer.ContextPanel.Snapshot.Title;
        }
        // 上下文口径回归：5 次工具调用（各 20k prompt / 1k output）按生产 CaptureUsage 路径喂进去，
        // 环的分子必须是最后一次 prompt（20,000），不是累加和（100,000）加输出。
        await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperagentFeedToolLoop(5, 20_000, 1_000));
        var contextSynced = await WaitContextPanelUiAsync(() => vm.ProbeTurnUsed == 20_000, 2000);
        var superUsage = vm.ProbeSuperagentUsage;
        var superWindow = vm.ProbeContextWindow;
        var superPct = vm.ContextDonutPercent;
        var contextOk = contextSynced && superUsage.Calls == 5 && superUsage.LastPrompt == 20_000 &&
                        superUsage.Input == 100_000 && superUsage.Context == 20_000 &&
                        superPct is > 0 and <= 100;
        Trace($"superContext synced={contextSynced} used={vm.ProbeTurnUsed} pct={superPct:0}");
        lines.Add($"CTXPANEL.super-context ok={contextOk} used={vm.ProbeTurnUsed} window={superWindow} " +
                  $"calls={superUsage.Calls} lastPrompt={superUsage.LastPrompt} input={superUsage.Input} " +
                  $"context={superUsage.Context} pct={superPct:0}");

        // 抗串写回归：中栏显示 Super 时，工作区活动会话的实时用量 / 窗口上报不得改写同一个环。
        // 修复前这两条会分别把分子改成 12,345、把分母改成 262,144，环在两路数据间来回跳。
        var stomp = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var usedApplied = vm.ProbeApplyWorkspaceLiveUsage(12_345);
            var usedAfter = vm.ProbeTurnUsed;
            var windowApplied = vm.ProbeApplyWorkspaceContextWindow(262_144);
            return (UsedApplied: usedApplied, UsedAfter: usedAfter, WindowApplied: windowApplied,
                WindowAfter: vm.ProbeContextWindow);
        });
        var noStompOk = (!stomp.UsedApplied || stomp.UsedAfter == 20_000) &&
                        (!stomp.WindowApplied || stomp.WindowAfter == superWindow);
        Trace($"superNoStomp ok={noStompOk} used={stomp.UsedAfter} window={stomp.WindowAfter}");
        lines.Add($"CTXPANEL.super-no-stomp ok={noStompOk} usedApplied={stomp.UsedApplied} " +
                  $"used={stomp.UsedAfter} windowApplied={stomp.WindowApplied} window={stomp.WindowAfter}");
        Trace($"superOpened={superOpened} title='{superTitle}'");
        lines.Add($"CTXPANEL.super-hover-opens ok={superReady && superOpened} " +
                  $"surface={vm.IsSuperSurface} open={vm.ContextPanelOpen} title='{superTitle}'");
        if (superOpened) await ShotAsync(dir, "59b-context-panel-super");
        await HoverAsync(superDonut ?? donut, entered: false);

        // ── 右栏状态栏 Grok Leader 会话面板（mock 下注入假后端，验证真实控件链路） ──
        var fakeSessions = new List<GrokLeaderSession>
        {
            new("01a29c9f-5d89-7433-9216-0257d0614f15", "COAX 会话甲", @"D:\SDK\COAX",
                "model-a", "high", "working", true, null, 200),
            new("01a2989b-ccad-7393-9ed0-b871f2feb4f5", "COAX 会话乙", @"E:\SDK\game",
                "model-b", "high", "idle", true, null, 100),
            new("01a29cfb-fae6-7402-b862-4440f986c4e9", "休眠会话", @"D:\SDK\other",
                "model-c", "high", "dormant", false, null, 300),
        };
        var closedSids = new List<string>();
        var listMode = "normal";
        await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSetLeaderBackend(
            () => Task.FromResult<IReadOnlyList<GrokLeaderSession>?>(
                listMode == "unreachable" ? null : fakeSessions.ToList()),
            sid =>
            {
                closedSids.Add(sid);
                fakeSessions.RemoveAll(s => s.SessionId == sid);
                return Task.FromResult("closed");
            }));
        var leaderButtonFound = await WaitContextPanelUiAsync(
            () => FindVisibleNamed<Button>("statusBar:leader") is not null, 2000);
        var leaderButton = await Dispatcher.UIThread.InvokeAsync(() => FindVisibleNamed<Button>("statusBar:leader"));
        var leaderChip = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (leaderButton is null) return "button=null";
            var icons = leaderButton.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Count();
            var texts = leaderButton.GetVisualDescendants().OfType<TextBlock>()
                .Count(t => t.IsVisible && !string.IsNullOrEmpty(t.Text));
            var tip = ToolTip.GetTip(leaderButton) as string ?? "";
            return $"icons={icons} visibleTexts={texts} tip='{tip}'";
        });
        lines.Add($"CTXPANEL.leader-button ok={leaderButtonFound && leaderButton is not null} {leaderChip}");

        await Dispatcher.UIThread.InvokeAsync(() => vm.LeaderSessions.TogglePanel());
        var leaderLoaded = await WaitContextPanelUiAsync(() =>
            vm.LeaderSessions.IsPanelOpen && !vm.LeaderSessions.IsLoading &&
            vm.LeaderSessions.Sessions.Count == 2, 2000);
        var leaderPanel = await WaitForNamedAsync<Border>("LeaderSessionsPopover");
        await Dispatcher.UIThread.InvokeAsync(PlaceFlyouts);
        await Task.Delay(250);
        var leaderContent = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (leaderPanel is null) return (Ok: false, Text: "panel=null");
            var texts = leaderPanel.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsVisible).Select(t => t.Text ?? "").ToList();
            var closeButtons = leaderPanel.GetVisualDescendants().OfType<Button>()
                .Count(b => (b.Content as string) == "关闭");
            var refresh = leaderPanel.GetVisualDescendants().OfType<Button>()
                .Any(b => AutomationProperties.GetAutomationId(b) == "LeaderSessionsRefresh");
            var hasTitle = texts.Contains("COAX 会话甲");
            var hasCwd = texts.Contains(@"D:\SDK\COAX");
            var hasActivity = texts.Contains("working");
            var hasShort = texts.Contains("01a29c9f");
            var ok = leaderPanel.IsVisible && leaderPanel.Bounds.Width > 0 && hasTitle && hasCwd &&
                     hasActivity && hasShort && closeButtons == 2 && refresh;
            return (Ok: ok, Text: $"title={hasTitle} cwd={hasCwd} activity={hasActivity} short={hasShort} " +
                                  $"closeButtons={closeButtons} refresh={refresh} visible={leaderPanel.IsVisible}");
        });
        var leaderPlace = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (leaderPanel is null || leaderButton is null) return (Ok: false, Text: "missing");
            var panelAt = leaderPanel.TranslatePoint(new Point(0, 0), this);
            var anchorAt = leaderButton.TranslatePoint(new Point(0, 0), this);
            if (panelAt is null || anchorAt is null) return (Ok: false, Text: "translate=null");
            var px = panelAt.Value.X;
            var py = panelAt.Value.Y;
            var pw = leaderPanel.Bounds.Width;
            var ph = leaderPanel.Bounds.Height;
            var ok = px >= 0 && py >= 0 && px + pw <= Bounds.Width + 0.5 &&
                     py + ph <= anchorAt.Value.Y + 0.5 && py + ph <= Bounds.Height + 0.5;
            return (Ok: ok, Text: $"panel={px:0},{py:0} {pw:0}x{ph:0} anchor={anchorAt.Value.X:0},{anchorAt.Value.Y:0} " +
                                  $"window={Bounds.Width:0}x{Bounds.Height:0}");
        });
        lines.Add($"CTXPANEL.leader-panel ok={leaderLoaded && leaderPanel is not null && leaderContent.Ok} " +
                  $"loaded={leaderLoaded} {leaderContent.Text}");
        lines.Add($"CTXPANEL.leader-place ok={leaderPlace.Ok} {leaderPlace.Text}");
        if (leaderPanel is { IsVisible: true }) await ShotAsync(dir, "59c-leader-panel");

        // 行尾关闭：只关选中的 resident 会话，成功后刷新列表并显示结果。
        var rowSid = "01a29c9f-5d89-7433-9216-0257d0614f15";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.LeaderSessions.Sessions.FirstOrDefault(s => s.SessionId == rowSid);
            if (row is not null) vm.LeaderSessions.CloseSessionCommand.Execute(row);
        });
        var leaderClosed = await WaitContextPanelUiAsync(() =>
            closedSids.Contains(rowSid) && !vm.LeaderSessions.IsClosing &&
            vm.LeaderSessions.Sessions.Count == 1 &&
            !vm.LeaderSessions.Sessions.Any(s => s.SessionId == rowSid), 2500);
        var closeInfo = await Dispatcher.UIThread.InvokeAsync(() =>
            $"closedSids={closedSids.Count} rows={vm.LeaderSessions.Sessions.Count} " +
            $"count='{vm.LeaderSessions.CountText}' msg='{vm.LeaderSessions.StatusMessage}'");
        lines.Add($"CTXPANEL.leader-close ok={leaderClosed && vm.LeaderSessions.StatusMessage.Contains("已关闭")} {closeInfo}");

        // 不可达 / 空列表态。
        listMode = "unreachable";
        await Dispatcher.UIThread.InvokeAsync(() => vm.LeaderSessions.RefreshCommand.Execute(null));
        var errorShown = await WaitContextPanelUiAsync(() =>
            !vm.LeaderSessions.IsLoading && vm.LeaderSessions.HasError && vm.LeaderSessions.Sessions.Count == 0, 1500);
        var errorText = vm.LeaderSessions.ErrorText;
        listMode = "normal";
        fakeSessions.Clear();
        await Dispatcher.UIThread.InvokeAsync(() => vm.LeaderSessions.RefreshCommand.Execute(null));
        var emptyShown = await WaitContextPanelUiAsync(() =>
            !vm.LeaderSessions.IsLoading && !vm.LeaderSessions.HasError && vm.LeaderSessions.IsEmpty, 1500);
        lines.Add($"CTXPANEL.leader-states error={errorShown} empty={emptyShown} errorText='{errorText}'");

        // 点外部关闭：向透明捕获层抛 PointerPressed。
        var scrim = await WaitForNamedAsync<Border>("LeaderPanelScrim");
        if (scrim is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
                scrim.RaiseEvent(new PointerPressedEventArgs(
                    scrim, pointer, this, new Point(10, 10), (ulong)Environment.TickCount64,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
            });
        }
        var outsideClosed = await WaitContextPanelUiAsync(() =>
            !vm.LeaderPanelOpen && !vm.LeaderSessions.IsPanelOpen, 800);

        // Esc 关闭：重开后再关。
        await Dispatcher.UIThread.InvokeAsync(() => vm.LeaderSessions.TogglePanel());
        var reopened = await WaitContextPanelUiAsync(() => vm.LeaderPanelOpen, 800);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var args = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                Source = this,
            };
            this.RaiseEvent(args);
        });
        var escClosed = await WaitContextPanelUiAsync(() =>
            !vm.LeaderPanelOpen && !vm.LeaderSessions.IsPanelOpen, 800);
        lines.Add($"CTXPANEL.leader-dismiss outside={outsideClosed} scrim={scrim is not null} " +
                  $"reopened={reopened} esc={escClosed}");

        // 被关闭会话属于本窗口时同步本地清理：用当前活动会话的真实 sessionId 走面板关闭。
        var localId = vm.ProbeActiveLocalId;
        var localSid = string.IsNullOrEmpty(localId) ? "" : vm.ProbeSessionIdOf(localId);
        var localCleaned = false;
        if (!string.IsNullOrEmpty(localSid))
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSetLeaderBackend(
                () => Task.FromResult<IReadOnlyList<GrokLeaderSession>?>(new List<GrokLeaderSession>
                {
                    new(localSid, "本窗口会话", @"D:\SDK\COAX", "model-a", "high", "idle", true, null, 1),
                }),
                _ => Task.FromResult("closed")));
            await Dispatcher.UIThread.InvokeAsync(() => vm.LeaderSessions.TogglePanel());
            var localLoaded = await WaitContextPanelUiAsync(() =>
                vm.LeaderSessions.IsPanelOpen && !vm.LeaderSessions.IsLoading &&
                vm.LeaderSessions.Sessions.Count == 1, 1500);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var row = vm.LeaderSessions.Sessions.FirstOrDefault();
                if (row is not null) vm.LeaderSessions.CloseSessionCommand.Execute(row);
            });
            localCleaned = localLoaded && await WaitContextPanelUiAsync(() =>
                !vm.LeaderSessions.IsClosing && !vm.ProbeTabIds.Contains(localId), 3000);
        }
        lines.Add($"CTXPANEL.leader-local-cleanup ok={localCleaned} localId='{localId}' sid='{localSid}' " +
                  $"tabs='{string.Join(",", vm.ProbeTabIds)}'");

        await Dispatcher.UIThread.InvokeAsync(() => Width = 1440);
        WriteProbe(dir, "59-context-panel.probe.txt", lines);
        Trace("done");
    }

    private async Task<MainWindowViewModel?> WaitForViewModelAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            if (_vm is { } vm) return vm;
            await Task.Delay(100);
        }
        return null;
    }

    private async Task<T?> WaitForNamedAsync<T>(string name) where T : Control
    {
        for (var i = 0; i < 100; i++)
        {
            if (FindNamed<T>(name) is { } found && found.IsAttachedToVisualTree()) return found;
            await Task.Delay(100);
        }
        return null;
    }

    private async Task HoverAsync(Control target, bool entered)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
            var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), this)
                     ?? new Point(0, 0);
            var eventType = entered ? InputElement.PointerEnteredEvent : InputElement.PointerExitedEvent;
            target.RaiseEvent(new PointerEventArgs(eventType, target, pointer, this, at,
                (ulong)Environment.TickCount64,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                KeyModifiers.None));
        });
    }

    private async Task<bool> WaitContextPanelUiAsync(Func<bool> condition, int timeoutMs, int stepMs = 20)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await Dispatcher.UIThread.InvokeAsync(condition)) return true;
            await Task.Delay(stepMs);
        }
        return await Dispatcher.UIThread.InvokeAsync(condition);
    }

    private (bool Visible, bool Fits, string Text) PanelGeometry(Border panel)
    {
        var left = Canvas.GetLeft(panel);
        var top = Canvas.GetTop(panel);
        var width = panel.Bounds.Width;
        var height = panel.Bounds.Height;
        var viewportW = Bounds.Width;
        var viewportH = Bounds.Height;
        var visible = panel.IsVisible && width > 0 && height > 0 && !double.IsNaN(left) && !double.IsNaN(top);
        var fits = visible && left >= -0.5 && top >= -0.5 &&
                   left + width <= viewportW + 0.5 && top + height <= viewportH + 0.5;
        var text = $"left={left:0.#} top={top:0.#} w={width:0.#} h={height:0.#} " +
                   $"viewport={viewportW:0.#}x{viewportH:0.#} visible={visible}";
        return (visible, fits, text);
    }
}
#endif
