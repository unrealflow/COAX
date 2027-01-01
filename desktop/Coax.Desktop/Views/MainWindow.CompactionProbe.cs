#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 2026-12-12：上下文压缩卡的真实宿主取证（todo 2026-12-12-compaction-card）。
/// 用本机真实会话 <c>01a268bc-45e1-7bf2-99f8-9b5a54f681b7</c> 的 updates.jsonl 与
/// compaction_checkpoints 复制到 <c>--grok-home</c> 隔离目录（绝不写 ~/.grok），
/// 再注入 todo §0 的两条事件：一条 compaction_checkpoint 标记 + 一条 auto_compact_completed。
/// 断言：唯一卡片、摘要回填、meta 文案、默认收起 / 点击展开上限 320、与工具 / 思考行互不分组、
/// 压缩后的正文另起气泡、回放位置与摘要。
/// </summary>
public partial class MainWindow
{
    private const string CompactionSampleSession = "01a268bc-45e1-7bf2-99f8-9b5a54f681b7";

    // 样本会话：优先旧固定样本；本机已清理时自动挑选当前工作区里可回放的真实压缩会话。
    private string _compactionSampleSession = CompactionSampleSession;
    private string _compactionCheckpointId = "bfeb8776-20ec-4b08-9530-e4ce85746e7c";
    private string _compactionCheckpointFile =
        "compaction_checkpoints/bfeb8776-20ec-4b08-9530-e4ce85746e7c.json";

    // 回放夹具（只写隔离副本）：真实样本只有一次压缩、压缩后也没有正文。
    private const string ReplaySecondCheckpoint = "probe-second-checkpoint";
    private const string ReplaySecondSummary = "压缩探针：第二次压缩摘要正文。";
    private const string ReplayPostBody = "压缩探针：回放压缩后正文。";

    private const string AutoCompactCompletedLine =
        "{\"params\":{\"update\":{\"sessionUpdate\":\"auto_compact_completed\"," +
        "\"tokens_before\":234879,\"tokens_after\":27664,\"elapsed_ms\":41154,\"summary_preview\":null}}}";

    private async Task RunCompactionProbeAsync(string dir)
    {
        var lines = new List<string>();

        // ── 等首条消息把会话运行时装起来 ──
        await Task.Delay(2500);
        for (var wait = 0; wait < 30; wait++)
        {
            if (await Dispatcher.UIThread.InvokeAsync(() => _vm?.ProbeHasActiveSession == true)) break;
            await Task.Delay(500);
        }
        var readyTask = await Dispatcher.UIThread.InvokeAsync<Task?>(
            () => _vm?.ProbeWaitReadyAsync(8000));
        if (readyTask is not null) await readyTask;
        await Task.Delay(600);

        // ── 隔离目录准备：复制真实会话（updates / summary / checkpoints）──
        var copied = await Dispatcher.UIThread.InvokeAsync(CopySampleSession);
        lines.Add($"compact.assert.fixture {(copied.StartsWith("ok", StringComparison.Ordinal) ? "pass" : "fail")} {copied}");
        if (!copied.StartsWith("ok", StringComparison.Ordinal))
        {
            WriteProbe(dir, "62-compaction.probe.txt", lines);
            return;
        }

        var sessionId = _compactionSampleSession;

        // 首轮 mock 回合必须先收尾：runtime.Busy 在飞时 session/load 会被直接拒绝。
        for (var wait = 0; wait < 80; wait++)
        {
            var busy = await Dispatcher.UIThread.InvokeAsync(() => _vm?.ActiveSessionRuntime?.Busy ?? false);
            if (!busy) break;
            await Task.Delay(250);
        }

        // ── 清空当前会话流，用真实 Apply 入口注入「正文 → 思考 → 卡片 → 工具 → 正文」──
        var seeded = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime)
                return "no-runtime";
            // 工作台应用会盖住中间会话流：取证时回到 Chat 主视图。
            vm.WorkflowMainMode = false;
            vm.DetailsOpen = false;
            vm.WorkbenchTabOpen = false;
            runtime.Rows.Clear();
            // mock 运行时自带另一条会话 id；注入样本事件前登记载入目标，让会话路由按样本 id 放行。
            runtime.BeginLoad(sessionId);
            vm.SessionHost.RebuildDisplayWindow(runtime);

            vm.SessionHost.ApplyUpdate(runtime, Text(GrokUpdateKind.UserMessageChunk,
                "user_message_chunk", sessionId, "压缩探针：压缩前的问题"));
            vm.SessionHost.ApplyUpdate(runtime, Text(GrokUpdateKind.AgentMessageChunk,
                "agent_message_chunk", sessionId, "压缩探针：压缩前正文。"));

            var thought = new ThoughtRow("压缩探针：卡片前思考。", timed: false)
            {
                Seq = runtime.NextRowSeq(),
            };
            thought.MarkDone();
            runtime.Rows.Add(thought);

            var marker = Parse(CompactionCheckpointProbeLine(), sessionId);
            var completed = Parse(AutoCompactCompletedLine, sessionId);
            vm.SessionHost.ApplyUpdate(runtime, marker);
            vm.SessionHost.ApplyUpdate(runtime, completed);

            var tool = new ToolRow("probe-compaction-tool", "read_file", "read", "压缩探针：卡片后工具")
            {
                Seq = runtime.NextRowSeq(),
                Status = "completed",
                FoldMode = FoldMode.Collapsed,
            };
            runtime.Rows.Add(tool);
            vm.SessionHost.ApplyUpdate(runtime, Text(GrokUpdateKind.AgentMessageChunk,
                "agent_message_chunk", sessionId, "压缩探针：压缩后正文。"));

            vm.NormalizeDisplayRuns();
            return $"rows={runtime.Rows.Count} marker={marker.Kind} completed={completed.Kind} " +
                   $"tokens={completed.Compaction?.TokensBefore}->{completed.Compaction?.TokensAfter}";
        });
        lines.Add($"compact.assert.inject {(seeded.Contains("completed=AutoCompactCompleted") ? "pass" : "fail")} {seeded}");

        // ── 等摘要回填（磁盘读取最多 5×200ms×n，再加排版）──
        CompactionRow? card = null;
        for (var wait = 0; wait < 40; wait++)
        {
            await Task.Delay(250);
            card = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.Rows.OfType<CompactionRow>().FirstOrDefault());
            if (card is not null && !card.Pending) break;
        }

        var shape = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime)
                return "no-runtime";
            var cards = vm.Rows.OfType<CompactionRow>().ToList();
            var displayCards = vm.DisplayRows.OfType<CompactionRow>().ToList();
            var row = cards.FirstOrDefault();
            var meta = row?.MetaText ?? "<null>";
            var summaryLen = row?.Summary.Length ?? 0;
            var pending = row?.Pending ?? true;
            var open = row?.IsOpen ?? true;
            var cardAt = row is null ? -1 : vm.Rows.IndexOf(row);
            var rows = vm.Rows.ToList();
            var bubbleBefore = rows.OfType<AssistantRow>()
                .FirstOrDefault(r => r.Text.Contains("压缩探针：压缩前正文", StringComparison.Ordinal));
            var bubbleAfter = rows.OfType<AssistantRow>()
                .FirstOrDefault(r => r.Text.Contains("压缩探针：压缩后正文", StringComparison.Ordinal));
            var beforeAt = bubbleBefore is null ? -1 : rows.IndexOf(bubbleBefore);
            var afterAt = bubbleAfter is null ? -1 : rows.IndexOf(bubbleAfter);
            var assistantBefore = beforeAt >= 0 && beforeAt < cardAt;
            var assistantAfter = afterAt > cardAt;
            // 输出段边界：压缩前后必须是两条不同的 AssistantRow，旧气泡不得续写新正文。
            var distinctBubbles = bubbleBefore is not null && bubbleAfter is not null &&
                                  !ReferenceEquals(bubbleBefore, bubbleAfter);
            var oldExtended = bubbleBefore?.Text.Contains("压缩探针：压缩后正文", StringComparison.Ordinal) == true;
            var afterExtended = bubbleAfter?.Text.Contains("压缩探针：压缩前正文", StringComparison.Ordinal) == true;
            var afterBody = bubbleAfter?.Text.Contains("压缩探针：压缩后正文", StringComparison.Ordinal) == true;
            var order = string.Join(">", rows.Select(r => r.Role));
            // §4.4 的相对顺序：卡片前的正文 / 思考都在卡前，卡片后的正文与工具都在卡后。
            var thoughtRow = rows.OfType<ThoughtRow>().FirstOrDefault();
            var thoughtAt = thoughtRow is null ? -1 : rows.IndexOf(thoughtRow);
            var toolAt = rows.Skip(cardAt + 1).OfType<ToolRow>()
                .Select(r => rows.IndexOf(r)).FirstOrDefault(-1);
            var orderOk = beforeAt >= 0 && beforeAt < cardAt &&
                          cardAt < afterAt &&
                          thoughtAt >= 0 && thoughtAt < cardAt &&
                          toolAt > cardAt && toolAt < afterAt;
            var grouped = vm.DisplayRows.OfType<ToolBatchRow>()
                .Any(b => b.Entries.Any(e => ReferenceEquals(e, row)));
            var truncatedInto = vm.DisplayRows.OfType<TruncationRow>()
                .Any(t => t.Items.Any(i => ReferenceEquals(i, row)));
            var thought = vm.Rows.OfType<ThoughtRow>().FirstOrDefault();
            var thoughtStandalone = thought is not null &&
                                    vm.DisplayRows.Any(r => ReferenceEquals(r, thought));
            var toolStandalone = vm.Rows.OfType<ToolRow>()
                .Any(t => ReferenceEquals(t, vm.Rows.LastOrDefault(r => r is ToolRow)));
            return $"rows={vm.Rows.Count} cards={cards.Count} displayCards={displayCards.Count} " +
                   $"pending={pending} meta='{meta}' summaryLen={summaryLen} open={open} " +
                   $"cardAt={cardAt} beforeAt={beforeAt} afterAt={afterAt} " +
                   $"assistantBefore={assistantBefore} assistantAfter={assistantAfter} " +
                   $"distinct={distinctBubbles} oldExtended={oldExtended} afterExtended={afterExtended} " +
                   $"afterBody={afterBody} " +
                   $"orderOk={orderOk} order={order} thoughtAt={thoughtAt} toolAt={toolAt} " +
                   $"grouped={grouped} truncatedInto={truncatedInto} " +
                   $"thoughtStandalone={thoughtStandalone} toolStandalone={toolStandalone}";
        });
        var shapeOk = shape.Contains("cards=1 ", StringComparison.Ordinal) &&
                      shape.Contains("displayCards=1 ", StringComparison.Ordinal) &&
                      shape.Contains("pending=False", StringComparison.Ordinal) &&
                      shape.Contains("meta='234.9k → 27.7k tokens · 41.2s'", StringComparison.Ordinal) &&
                      shape.Contains("open=False", StringComparison.Ordinal) &&
                      shape.Contains("assistantBefore=True", StringComparison.Ordinal) &&
                      shape.Contains("assistantAfter=True", StringComparison.Ordinal) &&
                      shape.Contains("distinct=True", StringComparison.Ordinal) &&
                      shape.Contains("oldExtended=False", StringComparison.Ordinal) &&
                      shape.Contains("afterExtended=False", StringComparison.Ordinal) &&
                      shape.Contains("afterBody=True", StringComparison.Ordinal) &&
                      shape.Contains("orderOk=True", StringComparison.Ordinal) &&
                      shape.Contains("grouped=False", StringComparison.Ordinal) &&
                      shape.Contains("truncatedInto=False", StringComparison.Ordinal) &&
                      shape.Contains("thoughtStandalone=True", StringComparison.Ordinal);
        lines.Add($"compact.assert.card-shape {(shapeOk ? "pass" : "fail")} {shape}");

        // ── 点击表头：正文可见，高度上限 320 ──
        await Dispatcher.UIThread.InvokeAsync(() =>
            FindNamed<ScrollViewer>("TranscriptScroll")?.ScrollToEnd());
        await Task.Delay(800);
        var clicked = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("compactionRow"));
            var button = row?.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Classes.Contains("compactionHead"));
            if (button is null) return $"button=<null> row={(row is not null)}";
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return "raised";
        });
        string body = "scroll=<none>";
        for (var wait = 0; wait < 16; wait++)
        {
            await Task.Delay(250);
            body = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scroll = this.GetVisualDescendants().OfType<ScrollViewer>()
                    .FirstOrDefault(s => s.Classes.Contains("compactionScroll") && s.IsEffectivelyVisible);
                if (scroll is null) return "scroll=<none>";
                var block = scroll.GetVisualDescendants().OfType<MarkdownView>()
                    .FirstOrDefault(b => b.IsEffectivelyVisible);
                var open = _vm?.Rows.OfType<CompactionRow>().FirstOrDefault()?.IsOpen ?? false;
                return $"open={open} scroll=True h={scroll.Bounds.Height:0.#} " +
                       $"block={(block is not null)} blockH={(block?.Bounds.Height ?? -1):0.#}";
            });
            if (body.Contains("scroll=True", StringComparison.Ordinal)) break;
        }
        var bodyOk = body.Contains("open=True", StringComparison.Ordinal) &&
                     body.Contains("scroll=True", StringComparison.Ordinal) &&
                     body.Contains("block=True", StringComparison.Ordinal) &&
                     ParseHeight(body) is { } h && h > 8 && h <= 320.5;
        lines.Add($"compact.assert.expand {(bodyOk ? "pass" : "fail")} clicked={clicked} {body}");

        await Task.Delay(500);
        // 把卡片滚进视口再截图：截图只见形状，几何以同一时刻的 tree 为准。
        var onScreen = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("compactionRow"));
            if (row is null) return "row=<null>";
            row.BringIntoView();
            return "brought";
        });
        await Task.Delay(600);
        onScreen = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("compactionRow"));
            if (row is null) return "row=<null>";
            var top = row.TranslatePoint(new Point(0, 0), this);
            var visible = row.IsEffectivelyVisible && top is { } p && p.Y >= 0 && p.Y + row.Bounds.Height <= Bounds.Height;
            return $"visible={visible} y={(top?.Y ?? -1):0.#} h={row.Bounds.Height:0.#}";
        });
        lines.Add($"compact.assert.on-screen {(onScreen.Contains("visible=True", StringComparison.Ordinal) ? "pass" : "fail")} {onScreen}");
        await ShotAsync(dir, "62-compaction");
        await DumpTreeAsync(dir, "62-compaction");
        await DumpStylesAsync(dir, "62-compaction");

        // ── 截断组：卡片后面再堆 12 条收起工具，N more 组不得包含卡片 ──
        var truncation = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime)
                return "no-runtime";
            for (var i = 0; i < 12; i++)
            {
                // edit 类不成工具组（ToolClassContract.Family 为空）：一行一条才能形成 N more 截断组。
                runtime.Rows.Add(new ToolRow("probe-compaction-bulk-" + i, "edit", "edit",
                    "压缩探针：批量编辑 " + i)
                {
                    Seq = runtime.NextRowSeq(),
                    Status = "completed",
                    FoldMode = FoldMode.Collapsed,
                });
            }
            vm.NormalizeDisplayRuns();
            vm.SessionHost.RebuildDisplayWindow(runtime);
            var card = vm.Rows.OfType<CompactionRow>().FirstOrDefault();
            var groups = vm.DisplayRows.OfType<TruncationRow>().ToList();
            var inside = groups.Any(g => g.Items.Any(i => ReferenceEquals(i, card)));
            var topLevel = card is not null && vm.DisplayRows.Any(r => ReferenceEquals(r, card));
            return $"groups={groups.Count} inside={inside} topLevel={topLevel} " +
                   $"participants=[{string.Join(",", groups.Select(g => g.Participants))}]";
        });
        var truncationOk = truncation.Contains("inside=False", StringComparison.Ordinal) &&
                           truncation.Contains("topLevel=True", StringComparison.Ordinal) &&
                           !truncation.Contains("groups=0", StringComparison.Ordinal);
        lines.Add($"compact.assert.truncation {(truncationOk ? "pass" : "fail")} {truncation}");

        // ── live 通道：真实通知帧 `_x.ai/session_notification` 承载压缩事件（Grok 协议文档：auto-compact）──
        var notifyStart = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime) return "no-runtime";
            var before = runtime.Rows.OfType<CompactionRow>().Count();
            var checkpointParams = (JsonObject)JsonNode.Parse(
                "{\"sessionId\":\"" + sessionId + "\",\"update\":{\"sessionUpdate\":\"compaction_checkpoint\"," +
                "\"checkpoint_id\":\"" + _compactionCheckpointId + "\",\"checkpoint_file\":\"" +
                _compactionCheckpointFile + "\"}}")!;
            var completedParams = (JsonObject)JsonNode.Parse(
                "{\"sessionId\":\"" + sessionId + "\",\"update\":{\"sessionUpdate\":\"auto_compact_completed\"," +
                "\"tokens_before\":198765,\"tokens_after\":19876,\"summary_preview\":null}}")!;
            var markerUpdate = GrokUpdate.ParseCompactionNotification(checkpointParams);
            var completedUpdate = GrokUpdate.ParseCompactionNotification(completedParams);
            if (markerUpdate is null || completedUpdate is null)
                return $"parse-fail marker={(markerUpdate is null ? "null" : markerUpdate.Kind.ToString())} " +
                       $"completed={(completedUpdate is null ? "null" : completedUpdate.Kind.ToString())}";
            vm.SessionHost.ApplyUpdate(runtime, markerUpdate);
            vm.SessionHost.ApplyUpdate(runtime, completedUpdate);
            return $"before={before} marker={markerUpdate.RawKind} completed={completedUpdate.RawKind}";
        });
        var notifyOk = false;
        for (var wait = 0; wait < 40; wait++)
        {
            await Task.Delay(250);
            var state = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime) return "no-runtime";
                var cards = runtime.Rows.OfType<CompactionRow>().ToList();
                var last = cards.LastOrDefault();
                if (cards.Count < 2 || last is null || last.Pending) return $"cards={cards.Count} pending={(last?.Pending.ToString() ?? "<null>")}";
                var inDisplay = vm.DisplayRows.OfType<CompactionRow>().Any(r => ReferenceEquals(r, last));
                return $"cards={cards.Count} pending={last.Pending} summaryLen={last.Summary.Length} " +
                       $"meta='{last.MetaText}' inDisplay={inDisplay}";
            });
            if (state.Contains("summaryLen=", StringComparison.Ordinal) &&
                !state.Contains("summaryLen=0", StringComparison.Ordinal) &&
                state.Contains("inDisplay=True", StringComparison.Ordinal))
            {
                notifyOk = true;
                lines.Add($"compact.assert.notification pass {notifyStart} {state}");
                break;
            }
        }
        if (!notifyOk)
        {
            var state = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is not { } vm || vm.ActiveSessionRuntime is not { } runtime) return "no-runtime";
                var cards = runtime.Rows.OfType<CompactionRow>().ToList();
                return $"cards={cards.Count} display={vm.DisplayRows.OfType<CompactionRow>().Count()}";
            });
            lines.Add($"compact.assert.notification fail {notifyStart} {state}");
        }

        // ── 回放：载入隔离副本，卡片位置与原回合一致、摘要非空；同时回归确定性长尾（dev1 样本式）场景 ──
        var longTailId = _vm?.Cwd is { Length: > 0 } longTailCwd
            ? CreateDeterministicLongTailSession(longTailCwd)
            : "";
        var replay = await ReplayCompactionAsync(sessionId, longTailId);
        lines.Add($"compact.assert.replay {(replay.Ok ? "pass" : "fail")} {replay.Detail}");

        WriteProbe(dir, "62-compaction.probe.txt", lines);
    }

    private const int CompactionActiveWriteSeconds = 30;
    private const int CompactionMaxSampleBytes = 64 * 1024 * 1024;

    private sealed record CompactionSnapshot(
        byte[] Updates, string? Summary, IReadOnlyDictionary<string, byte[]> Checkpoints);

    private readonly record struct CompactionMarkerInfo(int LineIndex, string? CheckpointId, string CheckpointFile);

    private sealed record LongTailFixtureInfo(string CheckpointId, string CheckpointFile);

    /// <summary>把真实样本会话复制进隔离 grok-home；返回 <c>ok …</c> 或 <c>fail …</c>。</summary>
    private string CopySampleSession()
    {
        var home = GrokSessionDisk.HomeOverride;
        if (string.IsNullOrWhiteSpace(home)) return "fail no-grok-home-override";
        if (_vm is not { } vm || string.IsNullOrWhiteSpace(vm.Cwd)) return "fail no-cwd";
        var cwd = vm.Cwd;
        var profileRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".grok", "sessions");
        // 隔离副本使用全新会话 id：真实工作区里同一 id 的会话可能仍在写入，而 SessionDiscovery
        // 会跨 home 按更新时间取最新目录；沿用原 id 会让回放读到真实文件而不是隔离夹具。
        var fixtureId = Guid.NewGuid().ToString("D");
        var dest = Path.Combine(GrokSessionDisk.GetGrokSessionsRoot(home),
            GrokSessionDisk.GrokEncodeDirName(cwd), fixtureId);
        var overrideValue = Environment.GetEnvironmentVariable("COAX_PROBE_COMPACTION_SESSION");
        string sourceLabel;
        if (!string.IsNullOrWhiteSpace(overrideValue))
        {
            var overrideDir = ResolveOverrideSampleDir(cwd, profileRoot, overrideValue.Trim());
            if (overrideDir is null) return "fail override-source-missing:" + overrideValue.Trim();
            if (!TryCaptureStableSample(overrideDir, out var overrideSnapshot, out var overrideWhy))
                return "fail override-unstable:" + overrideWhy;
            var marker = default(CompactionMarkerInfo);
            if (!TryAnalyzeCompactionSnapshot(overrideSnapshot!, out marker, out var overrideAnalyzeWhy))
            {
                // 显式调试样本允许没有标准配对；沿用旧的「第一个 checkpoint 文件」兜底。
                var firstCp = overrideSnapshot!.Checkpoints.Keys.OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();
                if (firstCp is null) return "fail override-no-checkpoint:" + overrideAnalyzeWhy;
                marker = new CompactionMarkerInfo(-1, Path.GetFileNameWithoutExtension(firstCp),
                    "compaction_checkpoints/" + firstCp);
            }
            WriteSnapshotFixture(dest, fixtureId, cwd, overrideSnapshot!);
            _compactionCheckpointId = marker.CheckpointId ?? Path.GetFileNameWithoutExtension(marker.CheckpointFile);
            _compactionCheckpointFile = marker.CheckpointFile;
            sourceLabel = "override:" + Path.GetFileName(overrideDir.TrimEnd('\\', '/'));
        }
        else
        {
            var candidates = PickSuitableCompactionSources(cwd, profileRoot, out var skipped);
            CompactionSnapshot? snapshot = null;
            CompactionMarkerInfo pickedMarker = default;
            string? pickedId = null;
            foreach (var candidate in candidates)
            {
                if (!TryCaptureStableSample(candidate.Dir, out var candidateSnapshot, out _)) continue;
                if (!TryAnalyzeCompactionSnapshot(candidateSnapshot!, out var candidateMarker, out _)) continue;
                snapshot = candidateSnapshot;
                pickedMarker = candidateMarker;
                pickedId = candidate.Id;
                break;
            }
            if (snapshot is not null && pickedId is not null)
            {
                WriteSnapshotFixture(dest, fixtureId, cwd, snapshot);
                _compactionCheckpointId = pickedMarker.CheckpointId ??
                                          Path.GetFileNameWithoutExtension(pickedMarker.CheckpointFile);
                _compactionCheckpointFile = pickedMarker.CheckpointFile;
                sourceLabel = "real:" + pickedId;
            }
            else
            {
                // 没有合适/安静的样本，或候选在拷贝瞬间被追加：走确定性长尾夹具，结果与环境状态无关。
                var info = WriteDeterministicLongTailBase(dest, fixtureId, cwd);
                _compactionCheckpointId = info.CheckpointId;
                _compactionCheckpointFile = info.CheckpointFile;
                sourceLabel = "deterministic-long-tail" + (string.IsNullOrEmpty(skipped) ? "" : "(" + skipped + ")");
            }
        }
        _compactionSampleSession = fixtureId;
        var summaryPath = Path.Combine(dest, "summary.json");
        if (File.Exists(summaryPath)) File.SetLastWriteTimeUtc(summaryPath, DateTime.UtcNow);
        var fixture = AppendReplayFixture(dest, fixtureId);
        if (!fixture.StartsWith("ok", StringComparison.Ordinal)) return "fail replay-fixture " + fixture;
        return "ok sample=" + fixtureId + " source=" + sourceLabel + " dest=" + dest + " " + fixture;
    }

    private static string? ResolveOverrideSampleDir(string cwd, string profileRoot, string selected)
    {
        if (Directory.Exists(selected) && File.Exists(Path.Combine(selected, "updates.jsonl")))
            return Path.GetFullPath(selected);
        foreach (var dir in GrokSessionDisk.EncodeGrokSessionCwdCandidates(cwd))
        {
            var candidate = Path.Combine(profileRoot, dir, selected);
            if (File.Exists(Path.Combine(candidate, "updates.jsonl"))) return candidate;
        }
        return null;
    }

    private static bool IsSessionActivelyWriting(string sessionDir)
    {
        var now = DateTime.UtcNow;
        foreach (var name in new[] { "updates.jsonl", "summary.json" })
        {
            var path = Path.Combine(sessionDir, name);
            try
            {
                if (File.Exists(path) &&
                    (now - File.GetLastWriteTimeUtc(path)).TotalSeconds < CompactionActiveWriteSeconds)
                    return true;
            }
            catch (Exception)
            {
                return true;
            }
        }
        return false;
    }

    private static List<(string Dir, string Id, long Length)> PickSuitableCompactionSources(
        string cwd, string profileRoot, out string skipped)
    {
        var candidates = new List<(string Dir, string Id, long Length)>();
        var skipList = new List<string>();
        var roots = new List<string>();
        foreach (var dir in GrokSessionDisk.EncodeGrokSessionCwdCandidates(cwd))
            roots.Add(Path.Combine(profileRoot, dir));
        if (Directory.Exists(profileRoot))
            roots.AddRange(Directory.EnumerateDirectories(profileRoot).OrderBy(d => d, StringComparer.Ordinal));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var sessionDir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (!seen.Add(sessionDir)) continue;
                var updates = Path.Combine(sessionDir, "updates.jsonl");
                if (!File.Exists(updates)) continue;
                long length;
                try { length = new FileInfo(updates).Length; }
                catch (Exception) { continue; }
                if (length <= 0 || length > CompactionMaxSampleBytes) continue;
                var id = Path.GetFileName(sessionDir);
                if (IsSessionActivelyWriting(sessionDir))
                {
                    skipList.Add(id + ":active");
                    continue;
                }
                if (!TryAnalyzeCompactionFile(sessionDir, length, out var why))
                {
                    skipList.Add(id + ":" + why);
                    continue;
                }
                candidates.Add((sessionDir, id, length));
            }
        }
        skipped = skipList.Count == 0 ? "" : string.Join(",", skipList.Take(4));
        return candidates.OrderBy(c => c.Length).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    private static bool TryAnalyzeCompactionFile(string sessionDir, long length, out string why)
    {
        why = "";
        try
        {
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            using var stream = new FileStream(updates, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < length) { why = "shrunk"; return false; }
            if (!EndsWithNewline(updates)) { why = "incomplete-tail"; return false; }
            var tailStart = Math.Max(0, length - GrokTranscriptLog.WindowBytes);
            stream.Seek(tailStart, SeekOrigin.Begin);
            var tail = new byte[length - tailStart];
            var read = 0;
            while (read < tail.Length)
            {
                var n = stream.Read(tail, read, tail.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read != tail.Length) { why = "short-tail"; return false; }
            return AnalyzeCompactionTail(tail, length, tailStart > 0,
                file => LoadCheckpointFromDirectory(sessionDir, file), out _, out why);
        }
        catch (Exception ex)
        {
            why = ex.GetType().Name;
            return false;
        }
    }

    private static bool EndsWithNewline(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length <= 0) return false;
            stream.Seek(-1, SeekOrigin.End);
            return stream.ReadByte() == '\n';
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static JsonObject? LoadCheckpointFromDirectory(string sessionDir, string checkpointFile)
    {
        try
        {
            var path = Path.Combine(sessionDir, checkpointFile.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryAnalyzeCompactionSnapshot(CompactionSnapshot snapshot,
        out CompactionMarkerInfo marker, out string why)
    {
        marker = default;
        why = "";
        var length = snapshot.Updates.Length;
        var start = Math.Max(0, length - GrokTranscriptLog.WindowBytes);
        var tail = new byte[length - start];
        Buffer.BlockCopy(snapshot.Updates, start, tail, 0, tail.Length);
        return AnalyzeCompactionTail(tail, length, start > 0, file =>
        {
            if (!snapshot.Checkpoints.TryGetValue(Path.GetFileName(file), out var bytes)) return null;
            try { return JsonNode.Parse(bytes) as JsonObject; }
            catch (Exception) { return null; }
        }, out marker, out why);
    }

    /// <summary>
    /// 真实样本必须满足：尾部窗口内恰好一对压缩事件（先 checkpoint 后 completed）、checkpoint 摘要可读，
    /// 且 completed 落在窗口后半段（行数 / 字节都不超过窗口一半）、压缩后用户回合不超过保护阈值，
    /// 保证回放补页与行预算不会把首卡裁掉。
    /// </summary>
    private static bool AnalyzeCompactionTail(byte[] tailBytes, long fullLength, bool tailStartsMidFile,
        Func<string, JsonObject?> loadCheckpoint, out CompactionMarkerInfo marker, out string why)
    {
        marker = default;
        why = "";
        if (tailBytes.Length == 0) { why = "empty-tail"; return false; }
        var start = 0;
        if (tailStartsMidFile)
        {
            var nl = Array.IndexOf(tailBytes, (byte)'\n');
            if (nl < 0) { why = "no-newline"; return false; }
            start = nl + 1;
        }
        var lines = new List<(string Text, long StartAbs, long EndAbs)>();
        var from = start;
        while (from < tailBytes.Length)
        {
            var nl = Array.IndexOf(tailBytes, (byte)'\n', from, tailBytes.Length - from);
            if (nl < 0) break;
            var text = Encoding.UTF8.GetString(tailBytes, from, nl - from);
            lines.Add((text, fullLength - tailBytes.Length + from, fullLength - tailBytes.Length + nl + 1));
            from = nl + 1;
        }
        if (lines.Count > GrokTranscriptLog.WindowLines)
            lines = lines.GetRange(lines.Count - GrokTranscriptLog.WindowLines, GrokTranscriptLog.WindowLines);
        var checkpoints = new List<(int Idx, string? Id, string File)>();
        var completions = new List<int>();
        for (var i = 0; i < lines.Count; i++)
        {
            var text = lines[i].Text;
            if (!text.Contains("\"compaction_checkpoint\"", StringComparison.Ordinal) &&
                !text.Contains("\"auto_compact_completed\"", StringComparison.Ordinal)) continue;
            try
            {
                if (JsonNode.Parse(text) is not JsonObject root || root["params"] is not JsonObject parameters) continue;
                var update = GrokUpdate.Parse(parameters);
                if (update.Kind == GrokUpdateKind.CompactionCheckpoint &&
                    update.Compaction is { CheckpointFile.Length: > 0 } cp)
                    checkpoints.Add((i, cp.CheckpointId, cp.CheckpointFile));
                else if (update.Kind == GrokUpdateKind.AutoCompactCompleted)
                    completions.Add(i);
            }
            catch (Exception)
            {
                // 半行 / 坏行：忽略，不当作压缩事件。
            }
        }
        if (checkpoints.Count != 1 || completions.Count != 1)
        {
            why = $"pairs={checkpoints.Count}/{completions.Count}";
            return false;
        }
        var cpEvent = checkpoints[0];
        var doneIdx = completions[0];
        if (cpEvent.Idx >= doneIdx) { why = "pair-order"; return false; }
        var postLines = lines.Count - 1 - doneIdx;
        var postBytes = fullLength - lines[doneIdx].EndAbs;
        if (postLines > GrokTranscriptLog.WindowLines / 2 ||
            postBytes > GrokTranscriptLog.WindowBytes / 2)
        {
            why = $"too-far-post lines={postLines} bytes={postBytes}";
            return false;
        }
        var postUsers = 0;
        for (var i = doneIdx + 1; i < lines.Count; i++)
            if (lines[i].Text.Contains("\"sessionUpdate\":\"user_message_chunk\"", StringComparison.Ordinal))
                postUsers++;
        if (postUsers >= SessionRuntime.HistoryProtectedTurns)
        {
            why = "post-users=" + postUsers;
            return false;
        }
        var checkpoint = loadCheckpoint(cpEvent.File);
        if (checkpoint is null) { why = "checkpoint-missing"; return false; }
        if (string.IsNullOrWhiteSpace(CompactionCheckpoint.ExtractSummary(checkpoint)))
        {
            why = "summary-empty";
            return false;
        }
        marker = new CompactionMarkerInfo(cpEvent.Idx, cpEvent.Id, cpEvent.File);
        return true;
    }

    private static bool TryCaptureStableSample(string sourceDir, out CompactionSnapshot? snapshot, out string why)
    {
        snapshot = null;
        why = "";
        var updates = Path.Combine(sourceDir, "updates.jsonl");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var info = new FileInfo(updates);
                if (!info.Exists) { why = "updates-missing"; return false; }
                var length = info.Length;
                if (length <= 0 || length > CompactionMaxSampleBytes)
                {
                    why = "size=" + length;
                    return false;
                }
                var mtime = info.LastWriteTimeUtc;
                var bytes = new byte[length];
                using (var stream = new FileStream(updates, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var read = 0;
                    while (read < bytes.Length)
                    {
                        var n = stream.Read(bytes, read, bytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read != bytes.Length)
                    {
                        why = "short-read";
                        Thread.Sleep(25);
                        continue;
                    }
                }
                info.Refresh();
                if (info.Length != length || info.LastWriteTimeUtc != mtime)
                {
                    why = "changed-during-read";
                    Thread.Sleep(25);
                    continue;
                }
                if (bytes[^1] != (byte)'\n') { why = "incomplete-tail"; continue; }
                try { _ = new UTF8Encoding(false, true).GetString(bytes); }
                catch (Exception)
                {
                    why = "invalid-utf8";
                    continue;
                }
                string? summary = null;
                var summaryPath = Path.Combine(sourceDir, "summary.json");
                if (File.Exists(summaryPath)) summary = File.ReadAllText(summaryPath);
                var cps = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var cpDir = Path.Combine(sourceDir, "compaction_checkpoints");
                if (Directory.Exists(cpDir))
                {
                    foreach (var file in Directory.EnumerateFiles(cpDir, "*.json")
                                 .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
                        cps[Path.GetFileName(file)] = File.ReadAllBytes(file);
                }
                snapshot = new CompactionSnapshot(bytes, summary, cps);
                return true;
            }
            catch (Exception ex)
            {
                why = ex.GetType().Name + ":" + ex.Message;
                Thread.Sleep(25);
            }
        }
        return false;
    }

    private static string? ExtractSessionIdFromUpdates(byte[] updates)
    {
        try
        {
            var text = Encoding.UTF8.GetString(updates);
            var nl = text.IndexOf('\n');
            var first = nl >= 0 ? text[..nl] : text;
            if (JsonNode.Parse(first) is JsonObject root &&
                root["params"] is JsonObject parameters &&
                parameters["sessionId"] is JsonValue idValue &&
                idValue.TryGetValue<string>(out var id) && !string.IsNullOrEmpty(id))
                return id;
        }
        catch (Exception)
        {
            // 坏首行按没有旧 id 处理（只做兜底替换）。
        }
        return null;
    }

    private static void WriteSnapshotFixture(string dest, string fixtureId, string cwd, CompactionSnapshot snapshot)
    {
        Directory.CreateDirectory(dest);
        var cpDir = Path.Combine(dest, "compaction_checkpoints");
        Directory.CreateDirectory(cpDir);
        var oldId = ExtractSessionIdFromUpdates(snapshot.Updates);
        var updatesText = Encoding.UTF8.GetString(snapshot.Updates);
        if (!string.IsNullOrEmpty(oldId) && oldId != fixtureId)
            updatesText = updatesText.Replace(oldId, fixtureId, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(dest, "updates.jsonl"), updatesText, new UTF8Encoding(false));
        foreach (var pair in snapshot.Checkpoints)
        {
            var body = Encoding.UTF8.GetString(pair.Value);
            if (!string.IsNullOrEmpty(oldId) && oldId != fixtureId)
                body = body.Replace(oldId, fixtureId, StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(cpDir, pair.Key), body, new UTF8Encoding(false));
        }
        string summary;
        if (!string.IsNullOrWhiteSpace(snapshot.Summary))
        {
            summary = snapshot.Summary!;
            if (!string.IsNullOrEmpty(oldId) && oldId != fixtureId)
                summary = summary.Replace(oldId, fixtureId, StringComparison.Ordinal);
        }
        else
        {
            summary = new JsonObject
            {
                ["info"] = new JsonObject { ["id"] = fixtureId, ["cwd"] = cwd },
                ["created_at"] = DateTimeOffset.UtcNow.ToString("o"),
                ["updated_at"] = DateTimeOffset.UtcNow.ToString("o"),
                ["current_model_id"] = "grok-4.7",
                ["num_chat_messages"] = 12,
            }.ToJsonString();
        }
        File.WriteAllText(Path.Combine(dest, "summary.json"), summary, new UTF8Encoding(false));
    }

    private static string JsonEnvelope(string method, string sessionId, JsonObject update) =>
        new JsonObject
        {
            ["method"] = method,
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["update"] = update,
            },
        }.ToJsonString();

    private static void AddLongTailToolPair(List<string> lines, string sessionId, string id, string payload)
    {
        var toolId = "longtail-" + id;
        lines.Add(JsonEnvelope("session/update", sessionId, new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = toolId,
            ["title"] = "longtail " + id,
            ["kind"] = "execute",
            ["status"] = "pending",
        }));
        lines.Add(JsonEnvelope("session/update", sessionId, new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = toolId,
            ["status"] = "completed",
            ["content"] = new JsonArray((JsonNode)new JsonObject
            {
                ["type"] = "content",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = payload },
            }),
        }));
    }

    /// <summary>
    /// 确定性的 dev1 样本式夹具：先前历史超过 2MB 尾部窗口，窗口内先出现
    /// <c>_x.ai/session/update</c> 的 auto_compact_started / compaction_checkpoint /
    /// auto_compact_completed，压缩后仍有大量工具更新，且尾部用户回合不足 3 个以触发补页。
    /// </summary>
    private static LongTailFixtureInfo WriteDeterministicLongTailBase(string dest, string sessionId, string cwd)
    {
        Directory.CreateDirectory(dest);
        var cpDir = Path.Combine(dest, "compaction_checkpoints");
        Directory.CreateDirectory(cpDir);
        var checkpointId = Guid.NewGuid().ToString("D");
        var checkpointFile = "compaction_checkpoints/" + checkpointId + ".json";
        const string summaryLead =
            "This session is being continued from a previous conversation that ran out of context. " +
            "The summary below covers the earlier portion of the conversation.";
        var checkpoint = new JsonObject
        {
            ["checkpoint_id"] = checkpointId,
            ["compacted_history"] = new JsonArray
            {
                (JsonNode)new JsonObject
                {
                    ["type"] = "user",
                    ["synthetic_reason"] = "compaction_meta",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = summaryLead + "\n确定性长尾回归夹具摘要：压缩后仍有大量工具更新。",
                    },
                },
            },
        };
        File.WriteAllText(Path.Combine(cpDir, checkpointId + ".json"), checkpoint.ToJsonString(),
            new UTF8Encoding(false));

        var lines = new List<string>();
        // 早先历史：放在尾部 2MB 窗口之外，回放收尾补页时读回并补足用户回合。
        for (var i = 0; i < 4; i++)
            lines.Add(ReplayLine(sessionId, "user_message_chunk", "确定性长尾夹具：早先用户消息 " + i));
        lines.Add(ReplayLine(sessionId, "agent_message_chunk", "确定性长尾夹具：早先助手回复。"));
        const int preToolPairs = 80;
        const int postToolPairs = 45;
        var big = new string('a', 16500);
        for (var i = 0; i < preToolPairs; i++)
            AddLongTailToolPair(lines, sessionId, "pre-" + i, big);
        lines.Add(ReplayLine(sessionId, "agent_message_chunk", "确定性长尾夹具：压缩前最后一条助手正文。"));
        lines.Add(JsonEnvelope("_x.ai/session/update", sessionId, new JsonObject
        {
            ["sessionUpdate"] = "auto_compact_started",
            ["tokens_used"] = 425543,
            ["context_window"] = 500000,
            ["percentage"] = 85,
            ["reason"] = "Context window 85% full",
        }));
        lines.Add(JsonEnvelope("_x.ai/session/update", sessionId, new JsonObject
        {
            ["sessionUpdate"] = "compaction_checkpoint",
            ["checkpoint_id"] = checkpointId,
            ["prompt_index_at_compaction"] = 2,
            ["checkpoint_file"] = checkpointFile,
            ["schema_version"] = 1,
            ["created_at"] = "2027-01-01T15:05:32.141800+00:00",
        }));
        lines.Add(JsonEnvelope("_x.ai/session/update", sessionId, new JsonObject
        {
            ["sessionUpdate"] = "auto_compact_completed",
            ["tokens_before"] = 425543,
            ["tokens_after"] = 20167,
            ["elapsed_ms"] = 21835,
            ["summary_preview"] = null,
        }));
        lines.Add(ReplayLine(sessionId, "user_message_chunk", "确定性长尾夹具：压缩后继续问工具结果。"));
        lines.Add(ReplayLine(sessionId, "agent_thought_chunk", "确定性长尾夹具：压缩后思考。"));
        for (var i = 0; i < postToolPairs; i++)
            AddLongTailToolPair(lines, sessionId, "post-" + i, big);
        lines.Add(ReplayLine(sessionId, "agent_message_chunk", "确定性长尾夹具：第二次压缩前正文。"));
        File.WriteAllText(Path.Combine(dest, "updates.jsonl"), string.Join('\n', lines) + "\n",
            new UTF8Encoding(false));
        var summary = new JsonObject
        {
            ["info"] = new JsonObject
            {
                ["id"] = sessionId,
                ["cwd"] = cwd,
                ["title"] = "compaction long-tail fixture",
            },
            ["session_summary"] = "compaction long-tail fixture",
            ["created_at"] = "2027-01-01T15:00:00Z",
            ["updated_at"] = "2027-01-01T15:05:32Z",
            ["current_model_id"] = "grok-4.7",
            ["num_chat_messages"] = 12,
        };
        File.WriteAllText(Path.Combine(dest, "summary.json"), summary.ToJsonString(), new UTF8Encoding(false));
        return new LongTailFixtureInfo(checkpointId, checkpointFile);
    }

    private static string CreateDeterministicLongTailSession(string cwd)
    {
        try
        {
            var home = GrokSessionDisk.HomeOverride;
            if (string.IsNullOrWhiteSpace(home)) return "";
            var id = Guid.NewGuid().ToString("D");
            var dest = Path.Combine(GrokSessionDisk.GetGrokSessionsRoot(home),
                GrokSessionDisk.GrokEncodeDirName(cwd), id);
            WriteDeterministicLongTailBase(dest, id, cwd);
            var fixture = AppendReplayFixture(dest, id);
            return fixture.StartsWith("ok", StringComparison.Ordinal) ? id : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    private string CompactionCheckpointProbeLine() =>
        "{\"params\":{\"update\":{\"sessionUpdate\":\"compaction_checkpoint\"," +
        "\"checkpoint_id\":\"" + _compactionCheckpointId + "\",\"prompt_index_at_compaction\":3," +
        "\"checkpoint_file\":\"" + _compactionCheckpointFile + "\"," +
        "\"schema_version\":1,\"created_at\":\"2026-12-12T07:03:42.993393900+00:00\"}}}";

    /// <summary>
    /// 在隔离副本尾部补造回放夹具：第一条压缩后的正文 + 第二次压缩（标记 / 完成事件 / 正文）。
    /// 两次压缩各有自己的 checkpoint 文件，回放里应各自读到自己的摘要。
    /// 真实 <c>~/.grok</c> 样本不动。
    /// </summary>
    private static string AppendReplayFixture(string dest, string sessionId)
    {
        var updates = Path.Combine(dest, "updates.jsonl");
        if (!File.Exists(updates)) return "updates-missing";
        var lines = File.ReadAllLines(updates).ToList();
        var completedAt = lines.FindLastIndex(line =>
            line.Contains("\"sessionUpdate\":\"auto_compact_completed\"", StringComparison.Ordinal));
        if (completedAt < 0) return "completed-missing";

        var checkpointDir = Path.Combine(dest, "compaction_checkpoints");
        Directory.CreateDirectory(checkpointDir);
        var second = new JsonObject
        {
            ["checkpoint_id"] = ReplaySecondCheckpoint,
            ["compacted_history"] = new JsonArray
            {
                // 显式转成 JsonNode：集合初始化器会优先绑定 JsonArray.Add<T>(T)，
                // 传 JsonObject 时命中非基元重载，触发 IL2026 / IL3050（AOT 把裁剪告警当错误）。
                (JsonNode)new JsonObject
                {
                    ["type"] = "user",
                    ["synthetic_reason"] = "compaction_meta",
                    ["content"] = new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = ReplaySecondSummary,
                    },
                },
            },
        };
        File.WriteAllText(Path.Combine(checkpointDir, ReplaySecondCheckpoint + ".json"),
            second.ToJsonString());

        lines.Insert(completedAt + 1, ReplayLine(sessionId, "agent_message_chunk", ReplayPostBody));
        lines.Add(ReplayLine(sessionId, "compaction_checkpoint", null,
            ",\"checkpoint_id\":\"" + ReplaySecondCheckpoint + "\"," +
            "\"checkpoint_file\":\"compaction_checkpoints/" + ReplaySecondCheckpoint + ".json\""));
        lines.Add(ReplayLine(sessionId, "auto_compact_completed", null,
            ",\"tokens_before\":15000,\"tokens_after\":900,\"elapsed_ms\":1000,\"summary_preview\":null"));
        lines.Add(ReplayLine(sessionId, "agent_message_chunk", "压缩探针：第二次压缩后正文。"));
        File.WriteAllText(updates, string.Join('\n', lines) + "\n");
        return "ok second=" + ReplaySecondCheckpoint + " bodyAt=" + (completedAt + 1);
    }

    /// <summary>拼一行 <c>session/update</c>；正文走 <see cref="JsonValue"/> 转义，避免手写 JSON。</summary>
    private static string ReplayLine(string sessionId, string kind, string? text, string extra = "")
    {
        var update = new System.Text.StringBuilder();
        update.Append("{\"sessionUpdate\":\"").Append(kind).Append('"');
        if (text is not null)
        {
            update.Append(",\"content\":{\"type\":\"text\",\"text\":")
                .Append(JsonValue.Create(text)!.ToJsonString()).Append('}');
        }
        update.Append(extra).Append('}');
        return "{\"method\":\"session/update\",\"params\":{\"sessionId\":"
            + JsonValue.Create(sessionId)!.ToJsonString() + ",\"update\":" + update + "}}";
    }

    private async Task<(bool Ok, string Detail)> ReplayCompactionAsync(string sessionId, string longTailSessionId)
    {
        var primary = await ReplayOneCompactionAsync(sessionId);
        var longTail = longTailSessionId.Length > 0
            ? await ReplayOneCompactionAsync(longTailSessionId)
            : (Ok: false, Detail: "missing");
        // 主样本与确定性长尾回归样本都必须通过；把长尾字段并入同一断言，探针断言总数保持 8 项。
        var ok = primary.Ok && longTail.Ok;
        return (ok, primary.Detail + $" | longTailOk={longTail.Ok} longTail=({longTail.Detail})");
    }

    private async Task<(bool Ok, string Detail)> ReplayOneCompactionAsync(string sessionId)
    {
        if (_vm is not { } vm) return (false, "no-vm");
        if (vm.ActiveSessionRuntime is not { } runtime) return (false, "no-runtime");

        // 载入历史的第一段就是这条产品路径：从 updates.jsonl 尾部窗口逐条 ParseAt → ApplyUpdate。
        // 不再走 session/load（首轮 mock 回合在飞时 runtime.Busy 会直接拒绝载入）。
        var applied = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // 上一轮回放收尾会置 SuppressReplay，二次回放前必须清零，否则回放更新会被整批丢弃；
            // 同时清掉 ToolRows 字典等会话级索引，避免同名工具沿用到上一轮 Rows 里已被摘掉的旧行。
            runtime.SuppressReplay = false;
            runtime.Rows.Clear();
            runtime.ToolRows.Clear();
            runtime.ClearSubagentState();
            runtime.ResetRowSeq();
            runtime.ResetRevealed();
            runtime.ResetCompactionSummary();
            runtime.RowWindowPinned = false;
            runtime.RowWindowStart = 0;
            runtime.Transcript = GrokTranscriptLog.Open(sessionId, vm.Cwd);
            runtime.BeginLoad(sessionId);
            vm.SessionHost.RebuildDisplayWindow(runtime);
            return runtime.Transcript is null ? -1 : 0;
        });
        if (applied < 0) return (false, "transcript=<null>");
        var replayResult = await runtime.Controller!.ReplayTranscriptAsync();
        if (replayResult.Applied > 0)
            await Dispatcher.UIThread.InvokeAsync(() => vm.SessionHost.RebuildDisplayWindow(runtime));

        // 回放夹具里有两次压缩：等两张卡都回填完（各自读自己的检查点）。
        var cards = new List<CompactionRow>();
        for (var wait = 0; wait < 120; wait++)
        {
            await Task.Delay(250);
            cards = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.ActiveSessionRuntime is { } rt
                    ? rt.Rows.OfType<CompactionRow>().ToList()
                    : new List<CompactionRow>());
            if (cards.Count >= 2 && cards.All(c => !c.Pending)) break;
        }

        if (cards.Count < 2)
            return (false, $"applied={replayResult.Applied} cards={cards.Count} (expected 2)");
        var detail = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vmNow = _vm!;
            var rt = vmNow.ActiveSessionRuntime!;
            var list = rt.Rows.OfType<CompactionRow>().ToList();
            var first = list[0];
            var last = list[^1];
            var firstAt = rt.Rows.IndexOf(first);
            var lastAt = rt.Rows.IndexOf(last);
            var before = firstAt > 0 ? rt.Rows.Take(firstAt).OfType<AssistantRow>().LastOrDefault() : null;
            var after = firstAt >= 0 ? rt.Rows.Skip(firstAt + 1).OfType<AssistantRow>().FirstOrDefault() : null;
            var afterAt = after is null ? -1 : rt.Rows.IndexOf(after);
            // §4.4：压缩后正文是卡片下一条新气泡；卡片前的气泡不因压缩后续写。
            var distinct = before is not null && after is not null &&
                           !ReferenceEquals(before, after);
            var postBody = after?.Text.Contains(ReplayPostBody, StringComparison.Ordinal) == true;
            var oldIntact = before?.Text.Contains(ReplayPostBody, StringComparison.Ordinal) != true;
            var orderOk = firstAt >= 0 && afterAt > firstAt;
            // §2/P1-1：两次压缩各读自己的 checkpoint，旧卡不能回填最后一次的摘要。
            var summaries = list.Select(c => c.Summary).ToList();
            var ownSummaries = summaries.Count == 2 && summaries[0].Length > 0 &&
                               summaries[1] == ReplaySecondSummary &&
                               summaries[0] != summaries[1];
            var toolAfter = firstAt >= 0 && rt.Rows.Skip(firstAt + 1).OfType<ToolRow>().Any();
            var display = list.All(c => vmNow.DisplayRows.OfType<CompactionRow>()
                .Any(r => ReferenceEquals(r, c)));
            return $"applied={replayResult.Applied} session={rt.SessionId} cards={list.Count} " +
                   $"pending={list.Any(c => c.Pending)} firstAt={firstAt} lastAt={lastAt}/{rt.Rows.Count} " +
                   $"afterAt={afterAt} distinct={distinct} postBody={postBody} oldIntact={oldIntact} " +
                   $"orderOk={orderOk} ownSummaries={ownSummaries} " +
                   $"firstLen={(summaries.Count > 0 ? summaries[0].Length : -1)} " +
                   $"secondLen={(summaries.Count > 1 ? summaries[1].Length : -1)} " +
                   $"secondMeta='{last.MetaText}' toolAfter={toolAfter} display={display}";
        });
        var ok = ReplayDetailOk(detail);
        return (ok, detail);
    }

    private static bool ReplayDetailOk(string detail) =>
        detail.Contains("cards=2 ", StringComparison.Ordinal) &&
        !detail.Contains("pending=True", StringComparison.Ordinal) &&
        detail.Contains("distinct=True", StringComparison.Ordinal) &&
        detail.Contains("postBody=True", StringComparison.Ordinal) &&
        detail.Contains("oldIntact=True", StringComparison.Ordinal) &&
        detail.Contains("orderOk=True", StringComparison.Ordinal) &&
        detail.Contains("ownSummaries=True", StringComparison.Ordinal) &&
        detail.Contains("secondMeta='15k → 900 tokens · 1.0s'", StringComparison.Ordinal) &&
        detail.Contains("toolAfter=True", StringComparison.Ordinal) &&
        detail.Contains("display=True", StringComparison.Ordinal);

    private static GrokUpdate Text(GrokUpdateKind kind, string raw, string sessionId, string text) =>
        new(kind, raw, sessionId, text, null, [], new JsonObject(), new JsonObject());

    private static GrokUpdate Parse(string line, string sessionId)
    {
        var parameters = (JsonObject)JsonNode.Parse(line)!["params"]!;
        return GrokUpdate.Parse(parameters) with
        {
            SessionId = sessionId,
        };
    }

    private static double? ParseHeight(string text)
    {
        const string key = "h=";
        var at = text.IndexOf(key, StringComparison.Ordinal);
        if (at < 0) return null;
        var end = text.IndexOf(' ', at + key.Length);
        var slice = end > at ? text[(at + key.Length)..end] : text[(at + key.Length)..];
        return double.TryParse(slice, out var value) ? value : null;
    }
}
#endif
