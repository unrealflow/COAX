#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Controls;
using Coax.Desktop.Services.Notifications;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// UI remote surface probe (design doc §8): drives <c>ui.*</c> on the real window,
/// then asserts the returned tree / delta reflects the change.
/// </summary>
public partial class MainWindow
{
    private async Task RunUiProbeAsync(string dir)
    {
        var lines = new List<string>();
        // 滚轮必须由真实事件链产生位移：关掉直接写 Offset 的兜底，探针本身验证这一条。
        UiInputSimulator.AllowOffsetFallback = false;
        var selfHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        var foregroundSelfSeen = 0;

        async Task<JsonObject> Call(JsonObject args)
        {
            var op = Dispatcher.UIThread.InvokeAsync(
                () => UiActionRouter.DispatchAsync(args, CancellationToken.None));
            var result = await op.ConfigureAwait(true);
            // The window must never take the foreground; other apps may change it between calls.
            if (selfHandle != IntPtr.Zero && GetForegroundWindow() == selfHandle) foregroundSelfSeen++;
            return result;
        }

        async Task<JsonObject> TreeAsync(bool bounds = false)
        {
            return await Call(new JsonObject
            {
                ["action"] = "ui.tree",
                ["interactiveOnly"] = true,
                ["includeValues"] = true,
                ["includeBounds"] = bounds,
            });
        }

        async Task<string> ExpectCode(JsonObject args)
        {
            try
            {
                var result = await Call(args);
                return result["ok"]?.GetValue<bool>() == true ? "EXECUTED" : "NO-OK";
            }
            catch (AcpException ex)
            {
                return ex.Code ?? "";
            }
        }

        static JsonObject? Find(JsonObject tree, string id)
        {
            if (tree["nodes"] is not JsonArray nodes) return null;
            foreach (var node in nodes)
                if (node is JsonObject obj && obj["id"]?.GetValue<string>() == id) return obj;
            return null;
        }

        static JsonArray Nodes(JsonObject tree) =>
            tree["nodes"] as JsonArray ?? new JsonArray();

        static string? FirstId(JsonObject tree, string prefix) =>
            Nodes(tree).Select(n => n?["id"]?.GetValue<string>())
                .FirstOrDefault(id => id?.StartsWith(prefix) == true);

        static long Rev(JsonObject tree) => tree["rev"]?.GetValue<long>() ?? -1;

        static int Count(JsonObject? node, string field) =>
            node?[field] is JsonArray array ? array.Count : 0;

        // The file tree and right-rail tabs populate asynchronously after the window opens.
        await Task.Delay(3000);

        // Reused evidence dirs may restore a layout with the details pane closed, which leaves
        // ChatSplitter hidden and the rail tabs unlaid; normalize the layout before measuring.
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm) return;
            vm.DetailsOpen = true;
            vm.WorkbenchTabOpen = true;
            vm.Details.ShowPaneTab(0);
            vm.DetailsTab = 0;
            // The file tree only fills on the first file open; the context-menu checks below
            // address `file:` rows, so load the roots up front.
            if (!vm.FileTree.Loaded) vm.FileTree.LoadRoots();
        });
        await Task.Delay(600);
        var foregroundBefore = GetForegroundWindow();

        var tree = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["interactiveOnly"] = true,
            ["includeValues"] = true,
            ["includeBounds"] = true,
        });
        var composer = Find(tree, "ComposerInput");
        lines.Add($"[UI] tree count={tree["count"]} rev={Rev(tree)} composer={composer is not null} " +
                  $"ok={composer is not null}");
        var since = Rev(tree);

        // §8: AutomationIds converge on business keys; no `类型#序号` positional ids remain.
        var typeSeqIds = Nodes(tree).Select(n => n?["id"]?.GetValue<string>())
            .Where(id => id is not null && System.Text.RegularExpressions.Regex.IsMatch(
                id, "^[A-Za-z][A-Za-z0-9]*#[0-9]+$"))
            .ToList();
        var unstable = Nodes(tree).Count(n => n?["unstable"]?.GetValue<bool>() == true);
        var generated = Nodes(tree).Count(n => n?["id"] is JsonValue idValue &&
            idValue.TryGetValue<string>(out var idText) && Services.AccessibilityNames.IsPositional(idText));
        var keyReport = new[] { "ComposerInput", "SendButton", "ComposerModelSelect", "ComposerEffortSelect", "HistoryButton" }
            .Select(id =>
            {
                var node = Nodes(tree).FirstOrDefault(n => n?["id"]?.GetValue<string>() == id);
                var state = node is null ? "absent"
                    : node["unstable"]?.GetValue<bool>() == true ? "unstable" : "ok";
                return (Id: id, State: state);
            })
            .ToList();
        // 推理强度组随会话能力显隐（会话建立前 absent 属正常），其余关键控件必须稳定。
        var stableKeys = keyReport.All(r => r.State == "ok" ||
            (r.Id == "ComposerEffortSelect" && r.State == "absent"));
        lines.Add($"[UI] keys typeSeq={typeSeqIds.Count} unstable={unstable} generated={generated} " +
                  $"stableKeys={stableKeys} {string.Join(" ", keyReport.Select(r => $"{r.Id}:{r.State}"))} " +
                  $"ok={typeSeqIds.Count == 0 && stableKeys}");

        // §8: a disabled control answers NOT_INTERACTIVE; a scroll host is not a text input.
        var disabledId = Nodes(tree)
            .FirstOrDefault(n => n?["enabled"]?.GetValue<bool>() == false)
            ?["id"]?.GetValue<string>();
        var disabledCode = disabledId is null
            ? "NO-DISABLED"
            : await ExpectCode(new JsonObject
            {
                ["action"] = "ui.click",
                ["target"] = disabledId,
            });
        var nonTextCode = await ExpectCode(new JsonObject
        {
            ["action"] = "ui.type",
            ["target"] = "TranscriptScroll",
            ["text"] = "x",
        });
        lines.Add($"[UI] not-interactive target={disabledId} disabled-click={disabledCode} " +
                  $"type-on-scroll={nonTextCode} " +
                  $"ok={disabledCode == "NOT_INTERACTIVE" && nonTextCode == "NOT_INTERACTIVE"}");

        var typed = await Call(new JsonObject
        {
            ["action"] = "ui.type",
            ["target"] = "ComposerInput",
            // "slow" makes the mock stream in 320 ms chunks, so the turn keeps the UI changing
            // through the whole settled-false window below.
            ["text"] = "slow 列出当前目录文件",
        });
        var afterType = await TreeAsync();
        var typedValue = Find(afterType, "ComposerInput")?["value"]?.GetValue<string>() ?? "";
        lines.Add($"[UI] type settled={typed["settled"]} valueLen={typedValue.Length} " +
                  $"ok={typedValue.EndsWith("列出当前目录文件", StringComparison.Ordinal)}");

        // §3.4: value predicates force values into the capture even without includeValues.
        var valueUntil = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["since"] = Rev(afterType),
            ["waitMs"] = 3000,
            ["until"] = new JsonObject { ["id"] = "ComposerInput", ["valueEquals"] = "slow 列出当前目录文件" },
        });
        lines.Add($"[UI] until-value timeout={valueUntil["timeout"]} " +
                  $"ok={valueUntil["timeout"]?.GetValue<bool>() == false}");

        // §8: Enter in the composer starts a mock turn; CancelButton appears and the input clears.
        var entered = await Call(new JsonObject
        {
            ["action"] = "ui.key",
            ["target"] = "ComposerInput",
            ["key"] = "Enter",
        });
        // §8: settled:false while the turn streams. The mock's 90 s slow turn only mutates
        // non-interactive text during the thinking phase, so retry at intervals and pass as soon
        // as any window sees continuous interactive change. Every attempt must still return
        // within maxMs instead of hanging the request.
        var settleSeen = false;
        var settleParts = new List<string>();
        for (var attempt = 0; attempt < 4 && !settleSeen; attempt++)
        {
            if (attempt > 0) await Task.Delay(6000);
            var streaming = await Call(new JsonObject
            {
                ["action"] = "ui.scroll",
                ["target"] = "TranscriptScroll",
                ["deltaY"] = 0,
                // Node text / value feed the stillness signature.
                ["includeValues"] = true,
                ["quietMs"] = 800,
                ["maxMs"] = 3000,
            });
            var settled = streaming["settled"]?.GetValue<bool>() == true;
            settleParts.Add($"#{attempt}:settled={settled},ms={streaming["tookMs"]}");
            settleSeen = !settled;
        }
        lines.Add($"[UI] settled-false seen={settleSeen} [{string.Join(";", settleParts)}] " +
                  $"ok={settleSeen}");

        // The turn becomes busy only after the mock agent process starts; poll for its stop key.
        var enterAt = Environment.TickCount64;
        var afterEnter = await TreeAsync();
        var cancelVisible = Find(afterEnter, "CancelButton") is not null;
        var appearMs = 0L;
        for (var wait = 0; wait < 50 && !cancelVisible; wait++)
        {
            await Task.Delay(200);
            afterEnter = await TreeAsync();
            cancelVisible = Find(afterEnter, "CancelButton") is not null;
            if (cancelVisible) appearMs = Environment.TickCount64 - enterAt;
        }
        var composerAfter = Find(afterEnter, "ComposerInput")?["value"]?.GetValue<string>() ?? "?";
        var enterCounts = entered["counts"] as JsonObject;
        lines.Add($"[UI] enter settled={entered["settled"]} " +
                  $"added={enterCounts?["added"]} changed={enterCounts?["changed"]} " +
                  $"cancel={cancelVisible} appearMs={appearMs} composerLen={composerAfter.Length} " +
                  $"ok={cancelVisible && composerAfter.Length == 0}");

        // §8: one blocking request ends when the turn's busy state clears.
        var turnStarted = Environment.TickCount64;
        var finished = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["interactiveOnly"] = true,
            ["since"] = since,
            ["waitMs"] = 120000,
            ["until"] = new JsonObject { ["id"] = "CancelButton", ["disappear"] = true },
        });
        var turnMs = Environment.TickCount64 - turnStarted;
        lines.Add($"[UI] turn timeout={finished["timeout"]} rev={Rev(finished)} ms={turnMs} " +
                  $"ok={finished["timeout"]?.GetValue<bool>() != true && Rev(finished) > since}");

        var key = await Call(new JsonObject
        {
            ["action"] = "ui.key",
            ["target"] = "ComposerInput",
            ["key"] = "Tab",
        });
        lines.Add($"[UI] key settled={key["settled"]} ok={key["ok"]?.GetValue<bool>() == true}");

        // §8: clicking a right-rail tab moves the `selected` flag between tab rows.
        // The pane was opened during setup so the tabs are laid out; `DetailsTab` starts at 0.
        var tabClick = await Call(new JsonObject
        {
            ["action"] = "ui.click",
            ["target"] = "tab:1",
        });
        await Task.Delay(150);
        var afterTab = await TreeAsync();
        var tab1Selected = Find(afterTab, "tab:1")?["selected"]?.GetValue<bool>() == true;
        var tab0Selected = Find(afterTab, "tab:0")?["selected"]?.GetValue<bool>() == true;
        var tabBack = await Call(new JsonObject
        {
            ["action"] = "ui.click",
            ["target"] = "tab:0",
        });
        lines.Add($"[UI] click-tab settled={tabClick["settled"]} focus={tabClick["focus"]} " +
                  $"tab1={tab1Selected} tab0={tab0Selected} back={tabBack["focus"]} " +
                  $"ok={tabClick["ok"]?.GetValue<bool>() == true && tab1Selected && !tab0Selected}");

        // §8: a wheel over the transcript changes its scroll offset.
        var scrollTree = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["interactiveOnly"] = true,
            ["includeBounds"] = true,
        });
        var transcriptNode = Find(scrollTree, "TranscriptScroll");
        var transcriptBounds = transcriptNode?["bounds"] as JsonArray;
        var foundScroll = transcriptBounds is { Count: 4 };
        double sx = 0, sy = 0;
        if (foundScroll)
        {
            sx = transcriptBounds![0]!.GetValue<double>() + transcriptBounds[2]!.GetValue<double>() / 2;
            sy = transcriptBounds[1]!.GetValue<double>() + transcriptBounds[3]!.GetValue<double>() / 2;
        }
        var scrollBefore = transcriptNode?["scrollOffset"]?.GetValue<double>() ?? 0;
        var scrollAfterAt = scrollBefore;
        var scrollAfterTarget = scrollBefore;
        var atCounts = "";
        var targetCounts = "";
        var movedDy = 0.0;
        if (foundScroll)
        {
            // The restored session may already sit at either end; the first direction that moves wins.
            foreach (var dy in new[] { -400.0, 400.0 })
            {
                var atScroll = await Call(new JsonObject
                {
                    ["action"] = "ui.scroll",
                    ["at"] = new JsonObject { ["x"] = sx, ["y"] = sy },
                    ["deltaY"] = dy,
                });
                atCounts = atScroll["counts"]?.ToJsonString() ?? "null";
                scrollAfterAt = Find(await TreeAsync(), "TranscriptScroll")?["scrollOffset"]
                    ?.GetValue<double>() ?? scrollAfterAt;
                if (Math.Abs(scrollAfterAt - scrollBefore) >= 8)
                {
                    movedDy = dy;
                    break;
                }
            }

            if (movedDy != 0)
            {
                var targetScroll = await Call(new JsonObject
                {
                    ["action"] = "ui.scroll",
                    ["target"] = "TranscriptScroll",
                    ["deltaY"] = -movedDy,
                });
                targetCounts = targetScroll["counts"]?.ToJsonString() ?? "null";
                scrollAfterTarget = Find(await TreeAsync(), "TranscriptScroll")?["scrollOffset"]
                    ?.GetValue<double>() ?? scrollAfterAt;
            }
        }
        var scrollMoved = foundScroll &&
            Math.Abs(scrollAfterAt - scrollBefore) >= 8 &&
            Math.Abs(scrollAfterTarget - scrollAfterAt) >= 8;
        lines.Add($"[UI] scroll at={sx:0},{sy:0} host={foundScroll} before={scrollBefore:0.0} " +
                  $"at={scrollAfterAt:0.0} target={scrollAfterTarget:0.0} " +
                  $"atCounts={atCounts} targetCounts={targetCounts} " +
                  $"offsetChanged={scrollMoved} ok={scrollMoved}");

        var delta = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["interactiveOnly"] = true,
            ["since"] = since,
        });
        lines.Add($"[UI] since={since} rev={Rev(delta)} stale={delta["staleRev"]} " +
                  $"ok={Rev(delta) > since}");

        // §8: drag moves the chat splitter; measure from a fresh tree so the layout normalized
        // during setup is reflected instead of the startup snapshot.
        var dragTree = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["interactiveOnly"] = true,
            ["includeBounds"] = true,
        });
        var dragBefore = Find(dragTree, "ChatSplitter")?["bounds"] as JsonArray;
        var hasSplitter = dragBefore is { Count: 4 } &&
            dragBefore[2]!.GetValue<double>() >= 2;
        double cx = 0, cy = 0;
        if (hasSplitter)
        {
            cx = dragBefore![0]!.GetValue<double>() + dragBefore[2]!.GetValue<double>() / 2;
            cy = dragBefore[1]!.GetValue<double>() + dragBefore[3]!.GetValue<double>() / 2;
        }

        if (!hasSplitter)
        {
            lines.Add("[UI] drag splitter=missing ok=False");
            lines.Add("[UI] drag-points splitter=missing ok=False");
        }
        else
        {
        var drag = await Call(new JsonObject
        {
            ["action"] = "ui.drag",
            ["target"] = "ChatSplitter",
            ["steps"] = 3,
        });
        var afterDrag = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["interactiveOnly"] = true,
            ["includeBounds"] = true,
        });
        var splitterAfter = Find(afterDrag, "ChatSplitter")?["bounds"] as JsonArray;
        var moved = splitterAfter is { Count: 4 } && dragBefore is { Count: 4 } &&
            Math.Abs(splitterAfter[0]!.GetValue<double>() - dragBefore[0]!.GetValue<double>()) >= 20;
        var restore = await Call(new JsonObject
        {
            ["action"] = "ui.drag",
            ["target"] = "ChatSplitter",
            ["from"] = new JsonObject { ["x"] = cx + 40, ["y"] = cy },
            ["to"] = new JsonObject { ["x"] = cx, ["y"] = cy },
            ["steps"] = 3,
        });
        lines.Add($"[UI] drag settled={drag["settled"]} restore={restore["settled"]} " +
                  $"moved={moved} ok={drag["ok"]?.GetValue<bool>() == true && moved}");

        // §8: the documented from/to-only drag form resolves its start control from the point.
        var pointsDrag = await Call(new JsonObject
        {
            ["action"] = "ui.drag",
            ["from"] = new JsonObject { ["x"] = cx, ["y"] = cy },
            ["to"] = new JsonObject { ["x"] = cx + 40, ["y"] = cy },
            ["steps"] = 3,
        });
        var afterPoints = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["interactiveOnly"] = true,
            ["includeBounds"] = true,
        });
        var pointsSplitter = Find(afterPoints, "ChatSplitter")?["bounds"] as JsonArray;
        var pointsMoved = pointsSplitter is { Count: 4 } && dragBefore is { Count: 4 } &&
            Math.Abs(pointsSplitter[0]!.GetValue<double>() - dragBefore[0]!.GetValue<double>()) >= 20;
        var restorePoints = await Call(new JsonObject
        {
            ["action"] = "ui.drag",
            ["target"] = "ChatSplitter",
            ["from"] = new JsonObject { ["x"] = cx + 40, ["y"] = cy },
            ["to"] = new JsonObject { ["x"] = cx, ["y"] = cy },
            ["steps"] = 3,
        });
        lines.Add($"[UI] drag-points settled={pointsDrag["settled"]} restore={restorePoints["settled"]} " +
                  $"moved={pointsMoved} ok={pointsDrag["ok"]?.GetValue<bool>() == true && pointsMoved}");
        }

        // §8: the synchronous probe path and the ui.click path select the same tab.
        var syncHit = await Dispatcher.UIThread.InvokeAsync(() => UiActionRouter.ClickSync("tab:0"));
        var afterSync = await TreeAsync();
        var syncFocused = string.Equals(Find(afterSync, "tab:0")?["focused"]?.ToString(), "true",
            StringComparison.OrdinalIgnoreCase);
        var clickBack = await Call(new JsonObject
        {
            ["action"] = "ui.click",
            ["target"] = "tab:1",
        });
        var backFocused = clickBack["focus"]?.GetValue<string>() == "tab:1";
        lines.Add($"[UI] click-parity sync={syncHit} focused={syncFocused} back={backFocused} " +
                  $"ok={syncHit && syncFocused && backFocused}");

        // §8: observe:"none" must not carry a diff body.
        var quiet = await Call(new JsonObject
        {
            ["action"] = "ui.scroll",
            ["target"] = "TranscriptScroll",
            ["deltaY"] = 0,
            ["observe"] = "none",
        });
        lines.Add($"[UI] observe-none hasDiff={quiet["diff"] is not null} " +
                  $"ok={quiet["diff"] is null && quiet["rev"] is not null}");

        // §8: right-click on a file-tree row opens its context menu.
        // The menu is hosted by the file tree, so make the Files tab active first.
        await Call(new JsonObject { ["action"] = "ui.click", ["target"] = "tab:1" });
        await Task.Delay(300);
        string? fileTarget = null;
        for (var attempt = 0; attempt < 4 && fileTarget is null; attempt++)
        {
            fileTarget = FirstId(await TreeAsync(), "file:");
            if (fileTarget is null) await Task.Delay(1000);
        }
        var menuItems = 0;
        var menuOk = false;
        var menuWentAway = false;
        if (fileTarget is not null)
        {
            var menu = await Call(new JsonObject
            {
                ["action"] = "ui.click",
                ["target"] = fileTarget,
                ["button"] = "right",
            });
            menuItems = menu["diff"]?["added"] is JsonArray added
                ? added.Count(n => n?["role"]?.GetValue<string>() == "MenuItem")
                : 0;
            menuOk = menu["ok"]?.GetValue<bool>() == true && menuItems > 0;

            // §8: clicking a menu item takes effect (the menu goes away).
            var copy = await Call(new JsonObject
            {
                ["action"] = "ui.click",
                ["target"] = "Copy Path",
            });
            menuWentAway = Count(copy["diff"] as JsonObject, "removed") > 0;
        }
        lines.Add($"[UI] right-click target={fileTarget ?? "<none>"} menuItems={menuItems} " +
                  $"clicked={menuWentAway} ok={menuOk && menuWentAway}");

        // 复制路径：目录内文件与根级文件都要把绝对路径写进剪贴板抽象，失败要有可见提示。
        // 取证环境的 OS 剪贴板可能被其它进程独占（Get-Clipboard 同样失败），
        // 这里用进程内剪贴板验证「菜单 → 事件 → 写入」整条链路，OS 写入另由 live 复核。
        var probeClipboard = new InMemoryClipboardService();
        var originalClipboard = Coax.Desktop.Services.UiDefaults.CopyPaste;
        Coax.Desktop.Services.UiDefaults.CopyPaste = probeClipboard;
        try
        {
            async Task<string?> CopyViaMenuAsync(string target)
            {
                await Call(new JsonObject
                {
                    ["action"] = "ui.click",
                    ["target"] = target,
                    ["button"] = "right",
                });
                await Call(new JsonObject { ["action"] = "ui.click", ["target"] = "Copy Path" });
                await Task.Delay(250);
                return probeClipboard.Text;
            }

            static bool HasTopLevelFiles(string dir)
            {
                try { return System.IO.Directory.EnumerateFiles(dir).Any(); }
                catch (Exception) { return false; }
            }

            // 根节点行的 AutomationId 也是 file:<根目录>；复制验证要落在真实文件上。
            var rootFileTarget = fileTarget;
            if (rootFileTarget is not null && !System.IO.File.Exists(rootFileTarget["file:".Length..]))
            {
                rootFileTarget = Nodes(await TreeAsync())
                    .Select(n => n?["id"]?.GetValue<string>())
                    .FirstOrDefault(id => id?.StartsWith("file:", StringComparison.Ordinal) == true
                        && System.IO.File.Exists(id["file:".Length..]));
            }
            var expectedRoot = rootFileTarget?["file:".Length..];
            var clipRoot = rootFileTarget is null ? null : await CopyViaMenuAsync(rootFileTarget);
            var rootCopied = expectedRoot is not null &&
                string.Equals(clipRoot, expectedRoot, StringComparison.OrdinalIgnoreCase) &&
                System.IO.Path.IsPathFullyQualified(clipRoot!);
            lines.Add($"[UI] copy-path root expected='{expectedRoot}' clip='{clipRoot}' ok={rootCopied}");

            // 展开一个「顶层就有文件」的子目录，再对目录内的文件复制路径（用户报告的失效场景）。
            string? nestedExpected = null;
            string? clipNested = null;
            if (rootFileTarget is not null)
            {
                var rootPath = _vm?.Cwd ?? "";
                var dirTargets = Nodes(await TreeAsync())
                    .Select(n => n?["id"]?.GetValue<string>())
                    .Where(id => id?.StartsWith("file:", StringComparison.Ordinal) == true)
                    .Select(id => id!["file:".Length..])
                    .Where(path => !string.Equals(path, rootPath, StringComparison.OrdinalIgnoreCase)
                        && System.IO.Directory.Exists(path)
                        && HasTopLevelFiles(path))
                    .Take(3)
                    .ToList();
                foreach (var dirPath in dirTargets)
                {
                    await Call(new JsonObject { ["action"] = "ui.click", ["target"] = "file:" + dirPath });
                    // 目录枚举在后台线程：轮询到子文件行出现为止，而不是固定等待。
                    for (var attempt = 0; attempt < 10 && nestedExpected is null; attempt++)
                    {
                        await Task.Delay(200);
                        foreach (var node in Nodes(await TreeAsync()))
                        {
                            var id = node?["id"]?.GetValue<string>();
                            if (id?.StartsWith("file:", StringComparison.Ordinal) != true) continue;
                            var path = id["file:".Length..];
                            if (System.IO.File.Exists(path) &&
                                path.StartsWith(dirPath + System.IO.Path.DirectorySeparatorChar,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                nestedExpected = path;
                                break;
                            }
                        }
                    }
                    if (nestedExpected is not null) break;
                }
                if (nestedExpected is not null)
                    clipNested = await CopyViaMenuAsync("file:" + nestedExpected);
            }
            var nestedCopied = nestedExpected is not null &&
                string.Equals(clipNested, nestedExpected, StringComparison.OrdinalIgnoreCase) &&
                System.IO.Path.IsPathFullyQualified(clipNested!);
            lines.Add($"[UI] copy-path nested expected='{nestedExpected}' clip='{clipNested}' " +
                      $"ok={nestedExpected is not null && nestedCopied}");

            // 复制失败必须可见：把剪贴板换成「始终失败」，右键菜单同一条路径要弹出失败提示。
            var failingToast = false;
            if (nestedExpected is not null)
            {
                Coax.Desktop.Services.UiDefaults.CopyPaste = new ProbeFailingClipboard();
                // 之前真实 OS 写入失败也可能留下同款 toast：先清空，避免把旧提示当成本轮反馈。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.Toasts.Clear());
                await CopyViaMenuAsync("file:" + nestedExpected);
                for (var attempt = 0; attempt < 12 && !failingToast; attempt++)
                {
                    await Task.Delay(100);
                    failingToast = await Dispatcher.UIThread.InvokeAsync(() =>
                        _vm?.Toasts.Any(t => t.Text.StartsWith("Failed to copy path", StringComparison.Ordinal)) == true);
                }
            }
            lines.Add($"[UI] copy-path feedback row='{nestedExpected}' toast={failingToast} ok={failingToast}");
        }
        finally
        {
            Coax.Desktop.Services.UiDefaults.CopyPaste = originalClipboard;
        }

        // Files 查看器：分格滚轮按 48 px / 55 ms 插值（与会话流同口径），不是一帧跳一整格。
        if (_vm is { } viewerVm)
        {
            var longFile = Path.Combine(viewerVm.Cwd ?? "", "desktop", "Coax.Desktop", "Controls",
                "TranscriptAutoScroll.cs");
            await Dispatcher.UIThread.InvokeAsync(() => viewerVm.FileViewer.Open(longFile));
            await Task.Delay(900);
            var lineScroll = FindNamed<ScrollViewer>("LineScroll");
            var lineList = FindNamed<ItemsControl>("LineList");
            var wheelStart = 0.0;
            var wheelFinal = 0.0;
            var extentOk = false;
            var samples = new List<double>();
            if (lineScroll is not null && lineList is not null && lineScroll.IsEffectivelyVisible)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    lineScroll.Offset = new Vector(lineScroll.Offset.X, 0);
                    wheelStart = lineScroll.Offset.Y;
                    extentOk = lineScroll.Extent.Height > lineScroll.Viewport.Height + 1;
                    var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
                    lineList.RaiseEvent(new PointerWheelEventArgs(lineList, pointer, this, new Point(60, 120),
                        (ulong)Environment.TickCount64, default(PointerPointProperties), KeyModifiers.None,
                        new Vector(0, -1)));
                });
                for (var i = 0; i < 10; i++)
                {
                    await Task.Delay(25);
                    samples.Add(await Dispatcher.UIThread.InvokeAsync(() => lineScroll.Offset.Y));
                }
                wheelFinal = samples[^1];
            }
            var intermediate = samples.Count(s => s > wheelStart + 0.5 && s < wheelFinal - 0.5);
            var wheelOk = lineScroll is not null && lineList is not null && extentOk
                          && Math.Abs(wheelFinal - wheelStart - 48) < 2
                          && intermediate >= 1;
            lines.Add($"[UI] viewer-wheel start={wheelStart:0.0} final={wheelFinal:0.0} " +
                      $"samples='{string.Join(",", samples.Select(s => s.ToString("0.0")))}' " +
                      $"intermediate={intermediate} ok={wheelOk}");
        }

        // §8: a dangerous target needs confirm; without it the router returns CONFIRM_REQUIRED.
        var confirmCode = "";
        if (fileTarget is not null)
        {
            await Call(new JsonObject
            {
                ["action"] = "ui.click",
                ["target"] = fileTarget,
                ["button"] = "right",
            });
            try
            {
                await Call(new JsonObject
                {
                    ["action"] = "ui.click",
                    ["target"] = "Move to Recycle Bin",
                });
                confirmCode = "EXECUTED";
            }
            catch (AcpException ex)
            {
                confirmCode = ex.Code ?? "";
            }
        }
        lines.Add($"[UI] confirm code={confirmCode} ok={confirmCode == "CONFIRM_REQUIRED"}");

        try
        {
            await Call(new JsonObject { ["action"] = "ui.key", ["key"] = "Escape" });
        }
        catch (Exception)
        {
            // No focused element to receive Escape; the coordinate check below closes the menu
            // through the click path if it is still open.
        }
        await Task.Delay(300);

        // §8: a coordinate click must not bypass the danger check: the final hit control is
        // checked, including the `target + at` form where the named target is harmless.
        // CloseButton is visible, enabled and dangerous; a regression would close the window.
        var boundsTree = await Call(new JsonObject
        {
            ["action"] = "ui.tree",
            ["interactiveOnly"] = true,
            ["includeBounds"] = true,
        });
        var closeNode = Nodes(boundsTree)
            .FirstOrDefault(n => n?["id"]?.GetValue<string>() == "CloseButton");
        var closeBounds = closeNode?["bounds"] as JsonArray;
        if (closeBounds is { Count: 4 })
        {
            var dx = closeBounds[0]!.GetValue<double>() + closeBounds[2]!.GetValue<double>() / 2;
            var dy = closeBounds[1]!.GetValue<double>() + closeBounds[3]!.GetValue<double>() / 2;
            var targetAt = await ExpectCode(new JsonObject
            {
                ["action"] = "ui.click",
                ["target"] = "HistoryButton",
                ["at"] = new JsonObject { ["x"] = dx, ["y"] = dy },
            });
            var atOnly = await ExpectCode(new JsonObject
            {
                ["action"] = "ui.click",
                ["at"] = new JsonObject { ["x"] = dx, ["y"] = dy },
            });
            lines.Add($"[UI] confirm-at target+at={targetAt} at={atOnly} " +
                      $"ok={targetAt == "CONFIRM_REQUIRED" && atOnly == "CONFIRM_REQUIRED"}");
        }
        else
        {
            lines.Add("[UI] confirm-at CloseButton bounds missing ok=False");
        }
        await Task.Delay(300);

        // X-03：设置面板（640×560 卡片、过滤、CheckBox 语义、诊断节默认折叠）。
        if (_vm is { } settingsVm)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // X-15 残留：--shot 会在 Program.cs 默认打开归因；先显式置假，验证打开设置且诊断折叠时保持关闭。
                settingsVm.WorkScheduler.SourceAttributionEnabled = false;
                settingsVm.SettingsOpen = true;
                settingsVm.SettingsFilter = "";
            });
            await Task.Delay(600);
            var settings = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var card = this.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "SettingsCard");
                var scroll = card?.GetVisualDescendants().OfType<ScrollViewer>()
                    .FirstOrDefault(s => s.Name == "SettingsScroll");
                var filter = card?.GetVisualDescendants().OfType<TextBox>()
                    .FirstOrDefault(t => t.PlaceholderText?.Contains("Filter settings", StringComparison.Ordinal) == true);
                var autoApprove = card?.GetVisualDescendants().OfType<CheckBox>()
                    .FirstOrDefault(c => (c.Content as string) == "Auto-approve");
                var toggleBoxes = card?.GetVisualDescendants().OfType<CheckBox>()
                    .Count(c => c.Command is not null && c.Classes.Contains("popCheck")) ?? 0;
                var sections = card?.GetVisualDescendants().OfType<Border>()
                    .Count(b => b.Classes.Contains("card")) ?? 0;
                var diagTextVisible = this.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.IsEffectivelyVisible && t.Text is { } text &&
                              (text.Contains("Host-only keys", StringComparison.Ordinal) ||
                               text.Contains("wci.llm", StringComparison.Ordinal) ||
                               text.Contains("桥工具白名单", StringComparison.Ordinal)));
                var widthLimit = Application.Current is { } app &&
                                 app.TryFindResource("CoaxOverlayW640", out var widthValue) &&
                                 widthValue is double width
                    ? width
                    : 640.0;
                return (Card: card is not null && card.Bounds.Width <= widthLimit + 0.5
                                     && card.Bounds.Height <= 560.5,
                    Size: $"{card?.Bounds.Width:0.#}x{card?.Bounds.Height:0.#}",
                    Scroll: scroll is not null, Filter: filter is not null,
                    Auto: autoApprove is not null && autoApprove.IsChecked == settingsVm.ApprovalAutoApprove,
                    ToggleBoxes: toggleBoxes, Sections: sections,
                    // 诊断节默认折叠，且折叠时归因保持关闭；首屏不出现诊断字段文本。
                    DiagInit: !settingsVm.DiagnosticsExpanded &&
                              !settingsVm.WorkScheduler.SourceAttributionEnabled &&
                              !diagTextVisible);
            });
            var settingsOk = settings.Card && settings.Scroll && settings.Filter && settings.Auto &&
                             settings.ToggleBoxes >= 9 && settings.Sections >= 6 && settings.DiagInit;
            lines.Add($"[UI] settings card={settings.Card} size={settings.Size} scroll={settings.Scroll} " +
                      $"filter={settings.Filter} autoApprove={settings.Auto} toggles={settings.ToggleBoxes} " +
                      $"sections={settings.Sections} diagCollapsed={settings.DiagInit} ok={settingsOk}");
            if (!ProbeSummary.Fast)
            {
                await ShotAsync(dir, "71-ui-settings");
                await DumpTreeAsync(dir, "71-ui-settings");
            }

            await Dispatcher.UIThread.InvokeAsync(() => settingsVm.SettingsFilter = "计算机操作");
            await Task.Delay(250);
            var filterHit = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var hidden = this.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Text == "Approval mode");
                var visible = this.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Text == "Computer use");
                return settingsVm.SettingsVisibility.RunSectionVisible
                       && settingsVm.SettingsVisibility.ComputerUseVisible
                       && !settingsVm.SettingsVisibility.FontSectionVisible
                       && hidden is { IsEffectivelyVisible: false }
                       && visible is { IsEffectivelyVisible: true };
            });
            await Dispatcher.UIThread.InvokeAsync(() => settingsVm.SettingsFilter = "zzzz-no-such-setting");
            await Task.Delay(250);
            var filterEmpty = await Dispatcher.UIThread.InvokeAsync(() =>
                settingsVm.SettingsVisibility.NoMatches &&
                this.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text == "No matching settings" && t.IsEffectivelyVisible));
            lines.Add($"[UI] settings-filter hit={filterHit} empty={filterEmpty} ok={filterHit && filterEmpty}");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                settingsVm.SettingsFilter = "";
                settingsVm.DiagnosticsExpanded = true;
            });
            await Task.Delay(250);
            var diagExpanded = await Dispatcher.UIThread.InvokeAsync(() =>
                settingsVm.DiagnosticsExpanded && settingsVm.WorkScheduler.SourceAttributionEnabled &&
                this.GetVisualDescendants().OfType<ItemsControl>()
                    .Any(c => ReferenceEquals(c.ItemsSource, settingsVm.SettingsFacts) && c.IsEffectivelyVisible));
            if (!ProbeSummary.Fast)
            {
                await ShotAsync(dir, "71-ui-settings-diagnostics");
                await DumpTreeAsync(dir, "71-ui-settings-diagnostics");
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                settingsVm.DiagnosticsExpanded = false;
                settingsVm.SettingsOpen = false;
            });
            await Task.Delay(400);
            var diagCollapsed = await Dispatcher.UIThread.InvokeAsync(() =>
                !settingsVm.WorkScheduler.SourceAttributionEnabled && !settingsVm.SettingsOpen);
            lines.Add($"[UI] settings-diagnostics expanded={diagExpanded} collapsed={diagCollapsed} " +
                      $"ok={diagExpanded && diagCollapsed}");
        }

        // X-04：快捷键浮层分组与命令面板键位列。
        if (_vm is { } shortcutsVm)
        {
            await Dispatcher.UIThread.InvokeAsync(() => shortcutsVm.ShortcutsOpen = true);
            await Task.Delay(400);
            string[] groupTitles = ["Global", "Session & folding", "Composer", "Files & viewer", "Terminal"];
            var shortcutState = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var visible = this.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && t.Classes.Contains("fieldLabel") && t.Text is not null)
                    .Select(t => t.Text!).ToHashSet();
                var missing = groupTitles.Where(g => !visible.Contains(g)).ToList();
                return (Missing: string.Join(",", missing), Groups: shortcutsVm.ShortcutGroups.Count);
            });
            if (!ProbeSummary.Fast)
            {
                await ShotAsync(dir, "71-ui-shortcuts");
                await DumpTreeAsync(dir, "71-ui-shortcuts");
            }
            await Dispatcher.UIThread.InvokeAsync(() => shortcutsVm.ShortcutsOpen = false);
            await Task.Delay(200);

            await Dispatcher.UIThread.InvokeAsync(() => shortcutsVm.TogglePaletteCommand.Execute(null));
            await Dispatcher.UIThread.InvokeAsync(() => shortcutsVm.PaletteQuery = "new session");
            await Task.Delay(350);
            var paletteOk = await Dispatcher.UIThread.InvokeAsync(() =>
                shortcutsVm.PaletteHits.Any(h => h.Keys == "Ctrl+N") &&
                this.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text == "Ctrl+N" && t.IsEffectivelyVisible));
            if (!ProbeSummary.Fast)
            {
                await ShotAsync(dir, "71-ui-palette");
                await DumpTreeAsync(dir, "71-ui-palette");
            }
            await Dispatcher.UIThread.InvokeAsync(() => shortcutsVm.PaletteOpen = false);
            await Task.Delay(200);
            lines.Add($"[UI] shortcuts groups={shortcutState.Groups} missing='{shortcutState.Missing}' " +
                      $"paletteKeys={paletteOk} ok={shortcutState.Missing.Length == 0 && paletteOk}");
        }

        // X-06：自动化任务页与通知渠道页删除确认（请求 → 确认条可见且未删除 → 取消保留 → 确认删除）。
        if (_vm is { } deleteVm)
        {
            var workspace = deleteVm.Cwd ?? "";
            var jobId = "uiprobe-del-" + Guid.NewGuid().ToString("N")[..6];
            var channelName = "uiprobe-del-" + Guid.NewGuid().ToString("N")[..6];
            bool autoRequest = false, autoBar = false, autoCancel = false, autoDeleted = false;
            bool chanRequest = false, chanBar = false, chanCancel = false, chanDeleted = false;
            try
            {
                AutomationService.UpsertJob(jobId, "探针巡检", "0 9 * * *", "巡检", workspace, enabled: true);
                await Dispatcher.UIThread.InvokeAsync(() => deleteVm.ShowMainPanel(MainPanel.Automation));
                await Task.Delay(500);
                var autoPage = deleteVm.AutomationPage;
                var autoRow = autoPage?.Tasks.FirstOrDefault(row => row.Id == jobId);
                if (autoPage is not null && autoRow is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => autoPage.RequestDeleteCommand.Execute(autoRow));
                    await Task.Delay(200);
                    autoRequest = await Dispatcher.UIThread.InvokeAsync(() =>
                        autoPage.HasPendingDeleteTask &&
                        autoPage.PendingDeleteTaskText.Contains("探针巡检", StringComparison.Ordinal) &&
                        autoPage.PendingDeleteTaskText.Contains("cannot be undone", StringComparison.Ordinal) &&
                        AutomationService.AllJobs.Any(job => job.Id == jobId && job.Workspace == workspace));
                    autoBar = await Dispatcher.UIThread.InvokeAsync(() =>
                        this.GetVisualDescendants().OfType<InlineConfirmBar>().Any(bar => bar.IsEffectivelyVisible));
                    await Dispatcher.UIThread.InvokeAsync(() => autoPage.CancelDeleteCommand.Execute(null));
                    autoCancel = await Dispatcher.UIThread.InvokeAsync(() =>
                        !autoPage.HasPendingDeleteTask &&
                        AutomationService.AllJobs.Any(job => job.Id == jobId && job.Workspace == workspace));
                    await Dispatcher.UIThread.InvokeAsync(() => autoPage.RequestDeleteCommand.Execute(autoRow));
                    await Dispatcher.UIThread.InvokeAsync(() => autoPage.ConfirmDeleteCommand.Execute(null));
                    await Task.Delay(250);
                    autoDeleted = await Dispatcher.UIThread.InvokeAsync(() =>
                        !AutomationService.AllJobs.Any(job => job.Id == jobId && job.Workspace == workspace) &&
                        autoPage.Tasks.All(row => row.Id != jobId));
                }

                FeishuChannelStore.Upsert(new FeishuChannel(channelName, "https://example.invalid/hook"));
                await Dispatcher.UIThread.InvokeAsync(() => deleteVm.ShowMainPanel(MainPanel.Channels));
                await Task.Delay(500);
                var channelsPage = deleteVm.NotificationChannelsPage;
                var channelRow = channelsPage?.Channels.FirstOrDefault(row => row.Name == channelName);
                if (channelsPage is not null && channelRow is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => channelsPage.RequestDeleteCommand.Execute(channelRow));
                    await Task.Delay(200);
                    chanRequest = await Dispatcher.UIThread.InvokeAsync(() =>
                        channelsPage.HasPendingDeleteChannel &&
                        channelsPage.PendingDeleteChannelText.Contains(channelName, StringComparison.Ordinal) &&
                        channelsPage.PendingDeleteChannelText.Contains("cannot be undone", StringComparison.Ordinal) &&
                        FeishuChannelStore.List().Any(channel => channel.Name == channelName));
                    chanBar = await Dispatcher.UIThread.InvokeAsync(() =>
                        this.GetVisualDescendants().OfType<InlineConfirmBar>().Any(bar => bar.IsEffectivelyVisible));
                    await Dispatcher.UIThread.InvokeAsync(() => channelsPage.CancelDeleteCommand.Execute(null));
                    chanCancel = await Dispatcher.UIThread.InvokeAsync(() =>
                        !channelsPage.HasPendingDeleteChannel &&
                        FeishuChannelStore.List().Any(channel => channel.Name == channelName));
                    await Dispatcher.UIThread.InvokeAsync(() => channelsPage.RequestDeleteCommand.Execute(channelRow));
                    await Dispatcher.UIThread.InvokeAsync(() => channelsPage.ConfirmDeleteCommand.Execute(null));
                    await Task.Delay(250);
                    chanDeleted = await Dispatcher.UIThread.InvokeAsync(() =>
                        FeishuChannelStore.List().All(channel => channel.Name != channelName) &&
                        channelsPage.Channels.All(row => row.Name != channelName));
                }
                await Dispatcher.UIThread.InvokeAsync(() => deleteVm.ShowMainPanel(MainPanel.Conversation));
            }
            finally
            {
                try { AutomationService.DeleteJob(jobId, workspace); } catch (Exception) { /* 夹具清理 */ }
                try { FeishuChannelStore.Delete(channelName); } catch (Exception) { /* 夹具清理 */ }
            }
            var autoOk = autoRequest && autoBar && autoCancel && autoDeleted;
            var chanOk = chanRequest && chanBar && chanCancel && chanDeleted;
            lines.Add($"[UI] delete-confirm automation={autoOk} channels={chanOk} ok={autoOk && chanOk}");
        }
        // X-01 / X-07：rail 与展开侧栏共用同一 NavEntries 实例；左栏过滤可命中空结果并恢复。
        if (_vm is { } b38Vm)
        {
            var navState = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var count = this.GetVisualDescendants().OfType<ItemsControl>()
                    .Count(c => ReferenceEquals(c.ItemsSource, b38Vm.NavEntries));
                return (Count: count, Entries: b38Vm.NavEntries.Count);
            });
            await Dispatcher.UIThread.InvokeAsync(() => b38Vm.SidebarFilter = "zzzz-no-such-workspace");
            await Task.Delay(150);
            var filterEmpty = await Dispatcher.UIThread.InvokeAsync(() =>
                b38Vm.Sidebar.FilterEmpty &&
                this.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text == "No matching workspace or session"));
            await Dispatcher.UIThread.InvokeAsync(() => b38Vm.SidebarFilter = "");
            await Task.Delay(150);
            var filterRestored = await Dispatcher.UIThread.InvokeAsync(() => !b38Vm.Sidebar.FilterEmpty);
            var navOk = navState.Count >= 2 && navState.Entries >= 4 && filterEmpty && filterRestored;
            lines.Add($"[UI] nav-source lists={navState.Count} entries={navState.Entries} " +
                      $"filterEmpty={filterEmpty} restored={filterRestored} ok={navOk}");
        }
        // U-03：会话流面板 peer（List / LiveSetting=Polite / 子节点）与 Markdown 标题级别读数。
        var transcriptPeer = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var panel = TranscriptList?.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
            var peer = panel is null ? null : Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(panel);
            var live = panel is null ? "absent" : Avalonia.Automation.AutomationProperties.GetLiveSetting(panel).ToString();
            var children = peer?.GetChildren().Count ?? -1;
            var doc = new MarkdownView { Width = 600, Text = "# 一级\n\n### 三级\n\n段落\n" };
            doc.Rebuild();
            var docPeer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(doc);
            var levels = (docPeer?.GetChildren().OfType<MarkdownHeadingPeer>() ?? Enumerable.Empty<MarkdownHeadingPeer>())
                .Select(h => h.GetHeadingLevel()).ToList();
            var ok = peer?.GetAutomationControlType() == Avalonia.Automation.Peers.AutomationControlType.List &&
                     live == "Polite" && children > 0 && levels.SequenceEqual(new[] { 1, 3 });
            return (Ok: ok,
                Desc: $"type={peer?.GetType().Name ?? "none"} name='{peer?.GetName()}' children={children} " +
                      $"live={live} headings={string.Join(",", levels)}");
        });
        lines.Add($"[UI] transcript-peer {transcriptPeer.Desc} ok={transcriptPeer.Ok}");
        var foregroundAfter = GetForegroundWindow();
        lines.Add($"[UI] foreground self={selfHandle} before={foregroundBefore} after={foregroundAfter} " +
                  $"selfSeen={foregroundSelfSeen} ok={foregroundSelfSeen == 0}");

        WriteProbe(dir, "71-ui.probe.txt", lines);
    }

    /// <summary>探针用：模拟剪贴板被占用（TrySetTextAsync 恒 false），验证失败提示可见。</summary>
    private sealed class ProbeFailingClipboard : IClipboardService
    {
        public Task SetTextAsync(string text) => Task.CompletedTask;
        public Task<bool> TrySetTextAsync(string text) => Task.FromResult(false);
        public Task<string?> GetTextAsync() => Task.FromResult<string?>(null);
    }
}
#endif
