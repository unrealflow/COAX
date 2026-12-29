using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// R2 / R3 / R5 / R6 / R7 / R8 定向回归（零额度，不起 agent 进程）：
/// 复核回路按会话 + 回合绑定且同一回合只触发一次；续跑计数与队列归属会话；
/// 恢复沿用原启动配置；更新队列合并 / 度量 / 磁盘溢出；调度异常不遗留门闩；
/// cron 提醒逐条保存且不覆盖草稿。
/// </summary>
public static class R2Scenario
{
    public static async Task RunAsync(string cwd, List<string> failures)
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-r2-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            ReviewTargetBinding(root, failures);
            SessionOwnership(root, failures);
            LaunchProfilePreserved(failures);
            PendingQueueMerge(failures);
            PendingQueueSpill(root, failures);
            PendingQueueFaults(failures);
            SchedulerErrorLatch(failures);
            CronReminders(root, failures);
        }
        catch (Exception ex)
        {
            failures.Add($"r2: 场景异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
        }

        await Task.CompletedTask;
    }

    // ───────────────────────────── R2：回合绑定 ─────────────────────────────

    private static void ReviewTargetBinding(string root, List<string> failures)
    {
        var workers = new WorkerPool(new WorkerPoolOptions { Cwd = root, Enabled = true });
        var log = new List<string>();
        var loops = new List<Action>();
        var service = new ReviewLoopService(workers.ToReviewOps(), action => action(),
            (message, _) => log.Add(message), root, root, () => null);

        var sends = new List<string>();
        // C-25：两个工作区局部键同名的运行时，进程内唯一 SessionKey 互不相同。
        var owner = new SessionRuntime { LocalId = "session-1" };
        var other = new SessionRuntime { LocalId = "session-1" };
        var target = new ReviewTarget(owner.SessionKey, 3,
            () => new ReviewSnapshot("(transcript)", "目标"),
            () => "目标",
            text => { sends.Add(text); return Task.CompletedTask; },
            LegacyKey: owner.LocalId);

        var armedReceipt = service.Arm(target);
        // Goal 回执读 Arm 的结果，不读 HasCarrier：没有 reviewer 载体也能武装（修 FAIL 回执）。
        Check(failures, "R2-ARM-RECEIPT", armedReceipt && service.Active,
            $"receipt={armedReceipt} active={service.Active} carriers=0");

        Check(failures, "R2-ARM-STATE", service.Active && service.Snapshot().Phase == ReviewLoopPhase.Armed,
            service.Snapshot().Phase.ToString());
        Check(failures, "R2-TURN-NOT-YET",
            !service.WantsTurnEnd(owner.SessionKey, 3) && !service.WantsTurnEnd(owner.SessionKey, 2),
            "武装时的回合与更早的回合都不应触发");
        Check(failures, "R2-TURN-OTHER-SESSION", !service.WantsTurnEnd(other.SessionKey, 4),
            "别的会话的回合结束不应触发本回路");
        Check(failures, "R2-TURN-NEXT", service.WantsTurnEnd(owner.SessionKey, 4), "武装后完成的回合应触发");

        var first = service.TryBeginTurn(owner.SessionKey, 4);
        var again = service.TryBeginTurn(owner.SessionKey, 4);
        Check(failures, "R2-TURN-ONCE", first && !again, $"first={first} again={again}");

        // 越权 / 键不匹配的中止不影响回路；键匹配（含同名 LocalId 的另一运行时）才停。
        service.Stop("test-reset");
        service.Arm(target);
        service.AbortIfSession(other.SessionKey, "无关会话");
        var stillArmed = service.Active;
        service.AbortIfSession(owner.SessionKey, "会话已关闭");
        Check(failures, "R2-ABORT-BINDING", stillArmed && !service.Active,
            $"afterOther={stillArmed} afterOwn={service.Active}");

        // FAIL 返工投递：走目标自带的 Send（显式投递原会话，不经「当前会话」）。
        service.Arm(target);
        service.TryBeginTurn(owner.SessionKey, 5);
        Check(failures, "R2-SEND-TARGET", sends.Count == 0 && target.Send is not null,
            $"sends={sends.Count}（投递入口存在且未被提前调用）");
        service.Stop("done");
        _ = loops;
    }

    // ───────────────────────────── R3：状态归属会话 ─────────────────────────────

    private static void SessionOwnership(string root, List<string> failures)
    {
        var a = new SessionRuntime
        {
            LocalId = "session-a",
            Session = NewSession(root),
        };
        var b = new SessionRuntime
        {
            LocalId = "session-b",
            Session = NewSession(root),
        };

        a.Queue.Add(new QueuedMessage("排队 A"));
        a.AutoContinues = 2;
        a.TurnSeq = 7;

        Check(failures, "R3-QUEUE-OWNER", a.Queue.Count == 1 && b.Queue.Count == 0,
            $"a={a.Queue.Count} b={b.Queue.Count}");
        Check(failures, "R3-COUNTER-OWNER", a.AutoContinues == 2 && b.AutoContinues == 0,
            $"a={a.AutoContinues} b={b.AutoContinues}");
        Check(failures, "R3-TURN-OWNER", a.TurnSeq == 7 && b.TurnSeq == 0,
            $"a={a.TurnSeq} b={b.TurnSeq}");
        a.PendingUpdates.Enqueue(TextUpdate("积压 A"));
        Check(failures, "R3-PENDING-OWNER",
            a.PendingUpdates.Count == 1 && b.PendingUpdates.Count == 0,
            $"a={a.PendingUpdates.Count} b={b.PendingUpdates.Count}");
        a.ClearPendingUpdates();
    }

    // ───────────────────────────── R5：恢复沿用原启动配置 ─────────────────────────────

    private static void LaunchProfilePreserved(List<string> failures)
    {
        var original = new GrokSessionOptions
        {
            Cwd = @"C:\workspace",
            Model = "model-original",
            ReasoningEffort = "high",
            AlwaysApprove = false,
            CommandOverride = "kimi",
            ArgsOverride = ["acp"],
            ExtraEnv = new Dictionary<string, string> { ["MODE"] = "original" },
            FsBridgeEnabled = true,
            FsBridgeRead = false,
            FsBridgeWrite = true,
            WriteGuardEnabled = false,
            Log = _ => { },
        };
        var logs = new List<string>();
        var restored = original.WithLog(logs.Add);

        Check(failures, "R5-PROFILE-KEEP",
            restored.Model == "model-original" && restored.ReasoningEffort == "high"
            && !restored.AlwaysApprove && restored.CommandOverride == "kimi"
            && restored.ArgsOverride.SequenceEqual(["acp"])
            && restored.ExtraEnv["MODE"] == "original"
            && restored.FsBridgeEnabled && restored.FsBridgeRead == false && restored.FsBridgeWrite == true
            && !restored.WriteGuardEnabled && restored.Cwd == original.Cwd,
            $"model={restored.Model} effort={restored.ReasoningEffort} approve={restored.AlwaysApprove} " +
            $"cmd={restored.CommandOverride} env={restored.ExtraEnv.GetValueOrDefault("MODE")}");

        restored.Log?.Invoke("恢复日志");
        Check(failures, "R5-PROFILE-LOG", logs.SequenceEqual(["恢复日志"]),
            $"logs={logs.Count}");
    }

    // ───────────────────────────── R6：合并 / 度量 / 溢出 ─────────────────────────────

    private static void PendingQueueMerge(List<string> failures)
    {
        using var queue = new PendingUpdateQueue("merge");
        queue.Enqueue(TextUpdate("a"));
        queue.Enqueue(TextUpdate("b"));
        queue.Enqueue(TextUpdate("c"));
        var countAfterText = queue.Count;
        var merged = queue.TryDequeue(out var item) ? item : null;
        var emptyAfter = queue.IsEmpty && queue.Bytes == 0;
        Check(failures, "R6-QUEUE-MERGE",
            countAfterText == 1 && merged?.Text == "abc" && emptyAfter,
            $"count={countAfterText} text='{merged?.Text}' empty={emptyAfter}");

        // 相邻分片之外的事件不会被合并掉：顺序保持不变。
        queue.Enqueue(TextUpdate("x"));
        queue.Enqueue(ToolUpdate("read"));
        queue.Enqueue(TextUpdate("y"));
        var seen = new List<string>();
        while (queue.TryDequeue(out var next)) seen.Add(next.Kind == GrokUpdateKind.ToolCall ? "[tool]" : next.Text ?? "");
        Check(failures, "R6-QUEUE-ORDER", seen.SequenceEqual(["x", "[tool]", "y"]),
            $"seen={string.Join(",", seen)}");

        // §5 实测：积压年龄与字节数。等 60ms 让年龄可观测，阈值留出时钟抖动余量。
        using var aged = new PendingUpdateQueue("aged");
        aged.Enqueue(TextUpdate("wait"));
        Thread.Sleep(60);
        var ageMs = aged.Age.TotalMilliseconds;
        var agedBytes = aged.Bytes;
        Check(failures, "R6-QUEUE-METRICS", ageMs >= 40 && agedBytes > 0,
            $"age={ageMs:0}ms bytes={agedBytes} {aged.Describe()}");
    }

    private static void PendingQueueSpill(string root, List<string> failures)
    {
        using var queue = new PendingUpdateQueue("spill");
        var chunk = new string('x', 100_000);
        var expected = 0;
        var memBefore = GC.GetTotalMemory(forceFullCollection: false);
        // 交替正文与工具行：正文分片不合并，积压超过软上限后应落到磁盘。
        for (var i = 0; i < 60; i++)
        {
            queue.Enqueue(TextUpdate($"{i}:{chunk}"));
            queue.Enqueue(ToolUpdate($"t{i}"));
            expected += 2;
            if (queue.Spilling) break;
        }

        var spilling = queue.Spilling;
        var spillBytes = queue.SpillBytes;
        var memDelta = GC.GetTotalMemory(forceFullCollection: false) - memBefore;
        var descriptors = queue.Describe();

        // 全部读回：条数与顺序都不丢，读完溢出文件被删除。
        var textIndexes = new List<int>();
        var toolCount = 0;
        while (queue.TryDequeue(out var update))
        {
            if (update.Kind == GrokUpdateKind.ToolCall)
            {
                toolCount++;
                continue;
            }
            var text = update.Text ?? "";
            var colon = text.IndexOf(':');
            textIndexes.Add(colon > 0 && int.TryParse(text[..colon], out var n) ? n : -1);
        }
        var drained = !queue.Spilling && queue.IsEmpty && queue.PendingCount == 0;
        var orderOk = textIndexes.Count > 0
                      && textIndexes.SequenceEqual(Enumerable.Range(textIndexes[0], textIndexes.Count));

        Check(failures, "R6-SPILL-OPEN", spilling && spillBytes > 0,
            $"spilling={spilling} spill={spillBytes}B memDelta={memDelta / 1024}KB {descriptors}");
        Check(failures, "R6-SPILL-DRAIN", drained && toolCount == textIndexes.Count,
            $"drained={drained} text={textIndexes.Count} tool={toolCount} expected>={expected}");
        Check(failures, "R6-SPILL-ORDER", orderOk,
            $"order={orderOk} first={textIndexes.FirstOrDefault()} count={textIndexes.Count}");
    }

    /// <summary>R6 异常路径：写盘失败、读盘失败、单行解析失败都不得丢掉已入队的事件。</summary>
    private static void PendingQueueFaults(List<string> failures)
    {
        // 1) 写盘失败：已写进文件的事件照常读回，失败的一条排在其后。
        using (var writeFault = new PendingUpdateQueue("fault-write"))
        {
            FillToSpill(writeFault);
            var before = writeFault.PendingCount;
            writeFault.FailNextAppendForTest = true;
            writeFault.Enqueue(TextUpdate("tail:after-write-failure"));
            var afterFail = writeFault.PendingCount;
            var error = writeFault.SpillError;
            var seen = Drain(writeFault, out var synthesized);
            Check(failures, "R6-FAULT-WRITE-KEEPS-EVENTS",
                error is not null && afterFail == before + 1 && seen.Count == afterFail
                && seen[^1] == "tail:after-write-failure" && synthesized == 0,
                $"error='{error}' pending={before}->{afterFail} drained={seen.Count} last='{seen.LastOrDefault()}'");
        }

        // 2) 读盘失败：文件保留、错误可见，下一次排空重试成功。
        using (var readFault = new PendingUpdateQueue("fault-read"))
        {
            FillToSpill(readFault);
            var pending = readFault.PendingCount;
            readFault.FailNextReadForTest = true;
            var first = readFault.TryDequeue(out _);
            var keptFile = File.Exists(readFault.SpillPathForTest);
            var readError = readFault.SpillError;
            var drained = Drain(readFault, out _);
            Check(failures, "R6-FAULT-READ-RETRIES",
                !first && keptFile && readError is not null && drained.Count == pending && readFault.IsEmpty,
                $"first={first} kept={keptFile} error='{readError}' drained={drained.Count} pending={pending}");
        }

        // 3) 单行解析失败：按原文合成一条正文，事件数不减。
        using (var parseFault = new PendingUpdateQueue("fault-parse"))
        {
            FillToSpill(parseFault);
            var pending = parseFault.PendingCount;
            parseFault.InjectRawSpillLineForTest("{ this is not json");
            var drained = Drain(parseFault, out var synthesized);
            var rawKept = drained.Any(t => t.Contains("原文保留", StringComparison.Ordinal));
            Check(failures, "R6-FAULT-PARSE-KEEPS-RAW",
                parseFault.SpillParseErrors == 1 && rawKept && synthesized >= 1 && drained.Count == pending + 1,
                $"parseErrors={parseFault.SpillParseErrors} raw={rawKept} drained={drained.Count} pending={pending}");
        }

        // 4) 部分写入：文件尾部留下无换行残行，尾部队列仍能放行，事件不丢也不永久阻塞。
        using (var partial = new PendingUpdateQueue("fault-partial"))
        {
            FillToSpill(partial);
            var before = partial.PendingCount;
            partial.PartialNextAppendForTest = true;
            partial.Enqueue(TextUpdate("tail:after-partial"));
            var drained = Drain(partial, out _);
            Check(failures, "R6-FAULT-PARTIAL-WRITE",
                drained.Count == before + 1 && drained[^1] == "tail:after-partial" && partial.IsEmpty,
                $"pending={before} drained={drained.Count} last='{drained.LastOrDefault()}' " +
                $"empty={partial.IsEmpty} error='{partial.SpillError}'");
        }
    }

    private static void FillToSpill(PendingUpdateQueue queue)
    {
        var chunk = new string('x', 100_000);
        for (var i = 0; i < 80 && !queue.Spilling; i++)
        {
            queue.Enqueue(TextUpdate($"{i}:{chunk}"));
            if (!queue.Spilling) queue.Enqueue(ToolUpdate($"t{i}"));
        }
    }

    private static List<string> Drain(PendingUpdateQueue queue, out int synthesized)
    {
        var all = new List<string>();
        synthesized = 0;
        while (queue.TryDequeue(out var update))
        {
            if (update.Kind == GrokUpdateKind.ToolCall)
            {
                all.Add("[tool]");
                continue;
            }
            var text = update.Text ?? "";
            if (text.StartsWith("溢出回放：", StringComparison.Ordinal)) synthesized++;
            all.Add(text);
        }
        return all;
    }

    // ───────────────────────────── R7：调度异常不遗留门闩 ─────────────────────────────
    private static void SchedulerErrorLatch(List<string> failures)
    {
        var scheduler = new UiWorkScheduler();
        var ran = new List<string>();
        var errors = new List<string>();
        scheduler.RunSliceForTest(
            (UiWorkTier.UserVisible, () => throw new InvalidOperationException("boom"), null),
            (UiWorkTier.UserVisible, () => { ran.Add("after-error"); return true; }, null));
        var describe = scheduler.Describe();

        // 再排一项：门闩已在 finally 释放，后续工作照常执行。
        scheduler.RunSliceForTest((UiWorkTier.Background, () => { ran.Add("later"); return true; }, null));

        Check(failures, "R7-ERROR-ISOLATED",
            ran.SequenceEqual(["after-error", "later"]) && describe.Contains("errors=1"),
            $"ran={string.Join(",", ran)} {describe}");
        Check(failures, "R7-LATCH-RELEASED", scheduler.PendingCountForTest == 0,
            $"pending={scheduler.PendingCountForTest} {describe}");

        // onError 回调：错误入口被调用而不是被吞掉。
        var scheduler2 = new UiWorkScheduler();
        var handled = new List<string>();
        scheduler2.RunSliceForTest(
            (UiWorkTier.UserBlocking, () => throw new InvalidOperationException("boom2"), ex => handled.Add(ex.Message)));
        Check(failures, "R7-ERROR-CALLBACK", handled.SequenceEqual(["boom2"]),
            $"handled={handled.Count} {scheduler2.Describe()}");

        // §5 实测：一个时间片跑完 200 个就绪项；打印耗时作为帧延迟参考，不设硬阈值。
        var bulk = new UiWorkScheduler();
        var bulkRan = 0;
        var items = Enumerable.Range(0, 200)
            .Select(_ => (UiWorkTier.Background, (Func<bool>)(() => { bulkRan++; return true; }), (Action<Exception>?)null))
            .ToArray();
        var clock = Stopwatch.StartNew();
        bulk.RunSliceForTest(items);
        clock.Stop();
        Check(failures, "R7-SLICE-METRICS", bulkRan == 200 && bulk.PendingCountForTest == 0,
            $"items={bulkRan} elapsed={clock.Elapsed.TotalMilliseconds:0.0}ms {bulk.Describe()}");

        _ = errors;
    }

    // ───────────────────────────── R8：cron 提醒逐条保存 ─────────────────────────────

    private static void CronReminders(string root, List<string> failures)
    {
        var home = Path.Combine(root, "chatacp-home");
        Directory.CreateDirectory(home);
        var previous = Environment.GetEnvironmentVariable("CHATACP_HOME");
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            var workspace = Path.Combine(root, "ws-reminders");
            Directory.CreateDirectory(workspace);
            var automation = new AutomationService(workspace);
            var applied = new List<string>();
            var panel = new AutomationPanelViewModel(automation, workspace,
                applyPrompt: text => applied.Add(text));

            panel.AddReminder(new CronJob("job-a", "*/5 * * * *", "提醒 A 的提示词", true, null, null));
            panel.AddReminder(new CronJob("job-b", "*/5 * * * *", "提醒 B 的提示词", true, null, null));

            Check(failures, "R8-REMINDERS-KEPT",
                panel.Reminders.Count == 2
                && panel.Reminders[0].Prompt == "提醒 A 的提示词"
                && panel.Reminders[1].Prompt == "提醒 B 的提示词"
                && panel.HasReminders && !panel.Reminders[0].Applied && !panel.Reminders[1].Applied,
                $"count={panel.Reminders.Count} first='{panel.Reminders[0].Prompt}'");

            // 显式「填入输入框」：只动被点的那一条，其余保持待处理。
            panel.SelectedReminder = panel.Reminders[1];
            panel.ApplyReminderCommand.Execute(null);
            Check(failures, "R8-REMINDER-APPLY",
                applied.SequenceEqual(["提醒 B 的提示词"])
                && panel.Reminders[1].Applied && !panel.Reminders[0].Applied,
                $"applied={applied.Count} a={panel.Reminders[0].Applied} b={panel.Reminders[1].Applied}");

            // §4 第 6 步：投递决策抽成纯函数。空草稿填最后一条；有草稿保留并计数；没有待展示则什么都不做。
            panel.AddReminder(new CronJob("job-c", "*/5 * * * *", "提醒 C 的提示词", true, null, null));
            var fill = CronReminderDelivery.Build(panel.Reminders, "");
            Check(failures, "R8-DELIVERY-FILL-EMPTY",
                fill.Delivered.Count == 2 && fill.Fill?.Prompt == "提醒 C 的提示词" && fill.PreservedCount == 0,
                $"count={fill.Delivered.Count} fill='{fill.Fill?.Prompt}' preserved={fill.PreservedCount}");

            var keep = CronReminderDelivery.Build(panel.Reminders, "客户草稿");
            Check(failures, "R8-DELIVERY-KEEP-DRAFT",
                keep.Delivered.Count == 2 && keep.Fill is null && keep.PreservedCount == 2,
                $"count={keep.Delivered.Count} fill={keep.Fill?.Prompt ?? "null"} preserved={keep.PreservedCount}");

            // 有草稿时：展示了但没填入，行状态必须是「草稿已保留」，不能冒充已填入。
            // 文案跟生产一致（AutomationPanelViewModel.StateText 已英文化）。
            foreach (var row in keep.Delivered) row.Delivered = true;
            fill.Fill!.Applied = true;
            var a = panel.Reminders[0];
            var b = panel.Reminders[1];
            var c = panel.Reminders[2];
            Check(failures, "R8-DELIVERY-STATE",
                !a.Applied && b.Applied && c.Applied
                && a.StateText == "Pending (draft kept)"
                && c.StateText == "Inserted into composer"
                && b.StateText == "Inserted into composer",
                $"a='{a.StateText}' b='{b.StateText}' c='{c.StateText}' applied={a.Applied},{b.Applied},{c.Applied}");

            var none = CronReminderDelivery.Build(panel.Reminders, "");
            Check(failures, "R8-DELIVERY-NONE",
                none.Delivered.Count == 0 && none.Fill is null && none.PreservedCount == 0,
                $"count={none.Delivered.Count}");

            panel.ClearRemindersCommand.Execute(null);
            Check(failures, "R8-REMINDER-CLEAR", panel.Reminders.Count == 0 && !panel.HasReminders,
                $"count={panel.Reminders.Count}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATACP_HOME", previous);
        }
    }

    // ───────────────────────────── 工具 ─────────────────────────────

    private static GrokSession NewSession(string root) => new(new GrokSessionOptions
    {
        Cwd = root,
        AlwaysApprove = true,
        Log = _ => { },
    });

    private static GrokUpdate TextUpdate(string text) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = "s1",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "agent_message_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        },
        ["_meta"] = new JsonObject(),
    });

    private static GrokUpdate ToolUpdate(string title) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = "s1",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = "call-" + title,
            ["title"] = title,
            ["kind"] = "read",
            ["status"] = "pending",
            ["rawInput"] = new JsonObject { ["path"] = "a.txt" },
        },
        ["_meta"] = new JsonObject(),
    });

    private static void Check(List<string> failures, string tag, bool ok, string detail)
    {
        Console.WriteLine($"  [{tag}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add($"r2: {tag} — {detail}");
    }

    private static string Compact(string text) =>
        text.Replace("\r", "").Replace("\n", "\\n") is { Length: > 80 } s ? s[..80] + "…" : text.Replace("\r", "").Replace("\n", "\\n");
}
