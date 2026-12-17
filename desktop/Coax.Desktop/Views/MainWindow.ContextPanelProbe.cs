using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
