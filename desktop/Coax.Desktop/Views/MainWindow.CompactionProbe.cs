#if COAX_PROBE
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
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

        // ── 回放：载入真实会话，卡片位置与原回合一致、摘要非空 ──
        var replay = await ReplayCompactionAsync(sessionId);
        lines.Add($"compact.assert.replay {(replay.Ok ? "pass" : "fail")} {replay.Detail}");

        WriteProbe(dir, "62-compaction.probe.txt", lines);
    }

    /// <summary>把真实样本会话复制进隔离 grok-home；返回 <c>ok …</c> 或 <c>fail …</c>。</summary>
    private string CopySampleSession()
    {
        var home = GrokSessionDisk.HomeOverride;
        if (string.IsNullOrWhiteSpace(home)) return "fail no-grok-home-override";
        if (_vm is not { } vm || string.IsNullOrWhiteSpace(vm.Cwd)) return "fail no-cwd";

        var profileRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".grok", "sessions");
        // 样本目录名按工作区 cwd 的 Grok 编码（反斜杠 / 冒号 / 驱动盘大小写）逐个候选探测；
        // 旧样本缺失时自动选压缩事件落在尾部回放窗口内、带 checkpoint 文件的真实会话。
        var resolved = ResolveCompactionSample(vm.Cwd, profileRoot);
        if (resolved is null) return "fail source-missing for cwd=" + vm.Cwd;
        var (source, sampleId) = resolved.Value;
        _compactionSampleSession = sampleId;

        var dest = Path.Combine(GrokSessionDisk.GetGrokSessionsRoot(home),
            GrokSessionDisk.GrokEncodeDirName(vm.Cwd), sampleId);
        Directory.CreateDirectory(dest);
        foreach (var name in new[] { "updates.jsonl", "summary.json" })
        {
            var from = Path.Combine(source, name);
            if (File.Exists(from)) File.Copy(from, Path.Combine(dest, name), overwrite: true);
        }
        var checkpoints = Path.Combine(source, "compaction_checkpoints");
        if (Directory.Exists(checkpoints))
        {
            var target = Path.Combine(dest, "compaction_checkpoints");
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(checkpoints, "*.json"))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }
        var copied = Path.Combine(dest, "compaction_checkpoints");
        var firstCheckpoint = Directory.Exists(copied)
            ? Directory.EnumerateFiles(copied, "*.json").OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault()
            : null;
        if (firstCheckpoint is not null)
        {
            var name = Path.GetFileName(firstCheckpoint);
            _compactionCheckpointId = Path.GetFileNameWithoutExtension(firstCheckpoint);
            _compactionCheckpointFile = "compaction_checkpoints/" + name;
        }
        // 列表 / 查找按目录更新时间取最新：隔离副本必须赢过真实会话，否则读到 ~/.grok 的那份。
        File.SetLastWriteTimeUtc(Path.Combine(dest, "summary.json"), DateTime.UtcNow);
        var fixture = AppendReplayFixture(dest, sampleId);
        if (!fixture.StartsWith("ok", StringComparison.Ordinal)) return "fail replay-fixture " + fixture;
        return "ok sample=" + sampleId + " dest=" + dest + " " + fixture;
    }

    /// <summary>选择可用的真实压缩样本：显式环境变量 → 旧固定样本 → 自动发现尾部窗口内的真实压缩会话。</summary>
    private static (string SourceDir, string SampleId)? ResolveCompactionSample(string cwd, string profileRoot)
    {
        var selected = Environment.GetEnvironmentVariable("COAX_PROBE_COMPACTION_SESSION");
        if (!string.IsNullOrWhiteSpace(selected))
        {
            var trimmed = selected.Trim();
            if (Directory.Exists(trimmed) && File.Exists(Path.Combine(trimmed, "updates.jsonl")))
                return (trimmed, Path.GetFileName(trimmed.TrimEnd('\\', '/')));
            foreach (var dir in GrokSessionDisk.EncodeGrokSessionCwdCandidates(cwd))
            {
                var candidate = Path.Combine(profileRoot, dir, trimmed);
                if (File.Exists(Path.Combine(candidate, "updates.jsonl"))) return (candidate, trimmed);
            }
            return null;
        }
        var roots = new List<string>();
        foreach (var dir in GrokSessionDisk.EncodeGrokSessionCwdCandidates(cwd))
            roots.Add(Path.Combine(profileRoot, dir));
        if (Directory.Exists(profileRoot))
            roots.AddRange(Directory.EnumerateDirectories(profileRoot));
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            var legacy = Path.Combine(root, CompactionSampleSession);
            if (File.Exists(Path.Combine(legacy, "updates.jsonl"))) return (legacy, CompactionSampleSession);
            string? bestId = null;
            long bestLen = long.MaxValue;
            foreach (var sessionDir in Directory.EnumerateDirectories(root))
            {
                var updates = Path.Combine(sessionDir, "updates.jsonl");
                if (!File.Exists(updates)) continue;
                var len = new FileInfo(updates).Length;
                if (len >= bestLen || len > 64L * 1024 * 1024) continue;
                if (!HasReplayableCompaction(updates, len)) continue;
                bestId = Path.GetFileName(sessionDir);
                bestLen = len;
            }
            if (bestId is not null) return (Path.Combine(root, bestId), bestId);
        }
        return null;
    }

    /// <summary>只看尾部回放窗口（2MB / 800 行）内是否有真实的压缩完成事件与 checkpoint 文件。</summary>
    private static bool HasReplayableCompaction(string updates, long length)
    {
        try
        {
            var tail = (int)Math.Min(length, GrokTranscriptLog.WindowBytes);
            var buffer = new byte[tail];
            using (var stream = new FileStream(updates, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                stream.Seek(length - tail, SeekOrigin.Begin);
                var read = 0;
                while (read < tail)
                {
                    var n = stream.Read(buffer, read, tail - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read != tail) return false;
            }
            var text = System.Text.Encoding.UTF8.GetString(buffer);
            if (!text.Contains("\"sessionUpdate\":\"auto_compact_completed\"", StringComparison.Ordinal)) return false;
            var lines = text.Split('\n');
            var first = tail < length ? 1 : 0;
            for (var i = lines.Length - 1; i >= first; i--)
            {
                var line = lines[i];
                if (!line.Contains("\"sessionUpdate\":\"auto_compact_completed\"", StringComparison.Ordinal)) continue;
                if (!line.Contains("\"method\":\"_x.ai/session/update\"", StringComparison.Ordinal)) continue;
                if (lines.Length - 1 - i > GrokTranscriptLog.WindowLines) return false;
                var dir = Path.Combine(Path.GetDirectoryName(updates)!, "compaction_checkpoints");
                return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.json").Any();
            }
            return false;
        }
        catch (Exception)
        {
            return false;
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

    private async Task<(bool Ok, string Detail)> ReplayCompactionAsync(string sessionId)
    {
        if (_vm is not { } vm) return (false, "no-vm");
        if (vm.ActiveSessionRuntime is not { } runtime) return (false, "no-runtime");

        // 载入历史的第一段就是这条产品路径：从 updates.jsonl 尾部窗口逐条 ParseAt → ApplyUpdate。
        // 不再走 session/load（首轮 mock 回合在飞时 runtime.Busy 会直接拒绝载入）。
        var applied = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            runtime.Rows.Clear();
            runtime.Transcript = GrokTranscriptLog.Open(sessionId, vm.Cwd);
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

        if (cards.Count < 2) return (false, $"applied={replayResult.Applied} cards={cards.Count} (expected 2)");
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
        var ok = detail.Contains("cards=2 ", StringComparison.Ordinal) &&
                 !detail.Contains("pending=True", StringComparison.Ordinal) &&
                 detail.Contains("distinct=True", StringComparison.Ordinal) &&
                 detail.Contains("postBody=True", StringComparison.Ordinal) &&
                 detail.Contains("oldIntact=True", StringComparison.Ordinal) &&
                 detail.Contains("orderOk=True", StringComparison.Ordinal) &&
                 detail.Contains("ownSummaries=True", StringComparison.Ordinal) &&
                 detail.Contains("secondMeta='15k → 900 tokens · 1.0s'", StringComparison.Ordinal) &&
                 detail.Contains("toolAfter=True", StringComparison.Ordinal) &&
                 detail.Contains("display=True", StringComparison.Ordinal);
        return (ok, detail);
    }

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
