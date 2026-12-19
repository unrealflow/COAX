using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Orchestrator;
using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// orc：编排状态面板 / 会话摘录 / 细调采纳 / 复核 FAIL 顺序 / Stop / workflow 步骤细调。
/// 对应 ChatACP 9ce8aab（状态并入 Goal/Plan 面板）与 02541bb（细调、会话上下文、FAIL 锚点）。
/// 纯本地断言 + Coax.MockAgent 的 worker 回合，不消耗真实额度。
/// </summary>
public static class OrchestratorScenario
{
    private const string PassJson = """
    {"verdict":"PASS","summary":"验收通过","requirementCheck":[{"item":"验收目标 G","met":true,"evidence":"主任务与步骤产物齐全"}],"p0":[],"p1":[],"p2":[]}
    """;

    private const string FailJson = """
    {"verdict":"FAIL","summary":"还差设置页分组","requirementCheck":[{"item":"设置页分组","met":false,"evidence":"未见分组"}],"p0":["补齐分组"],"p1":[],"p2":[]}
    """;

    public static async Task RunAsync(string cwd, List<string> failures)
    {
        Console.WriteLine("=== 场景 orc：编排面板 / 会话摘录 / 细调 / 复核顺序 ===");
        var home = Path.Combine(Path.GetTempPath(), "coax-orc-home-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(home);
        var previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            DigestScenario(failures);
            PanelScenario(failures);
            PolicyScenario(home, failures);
            await FineTuneScenarioAsync(cwd, failures);
            ReviewFailOrderScenario(cwd, failures);
            ReviewFailGoalDisabledScenario(cwd, failures);
            ReviewCancelledScenario(cwd, failures);
            StopScenario(cwd, failures);
            await WorkerRevisionScenarioAsync(cwd, failures);
        }
        catch (Exception ex)
        {
            failures.Add($"orc: 场景异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATACP_HOME", previousHome);
            try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
            Console.WriteLine();
        }
    }

    // ───────────────────────────── 会话摘录 ─────────────────────────────

    private static void DigestScenario(List<string> failures)
    {
        var records = new List<SessionDigestRecord>
        {
            new("user", "最早记录", HostAuthored: false),
            new("thought", "内部思考", HostAuthored: false),
            new("assistant", "较早的助手结论", HostAuthored: false),
            new("tool", "写文件", "写文件", @"C:\ws\a.cs", "completed"),
            new("plan", "扫描 → 提交", HostAuthored: false),
            new("error", "构建失败", HostAuthored: false),
            new("assistant", "最新结论", HostAuthored: false),
            new("user", "宿主提示：请继续", HostAuthored: true),
        };
        var digest = OrchestratorSessionDigest.Build(records);
        Check(failures, "R-ORC-DIGEST-ORDER",
            digest.IndexOf("最早记录", StringComparison.Ordinal) < digest.IndexOf("最新结论", StringComparison.Ordinal),
            FirstLine(digest));
        Check(failures, "R-ORC-DIGEST-THOUGHT", !digest.Contains("内部思考", StringComparison.Ordinal), "thought dropped");
        Check(failures, "R-ORC-DIGEST-TOOL",
            digest.Contains("- 工具：写文件（completed） C:\\ws\\a.cs", StringComparison.Ordinal), "tool line");
        Check(failures, "R-ORC-DIGEST-LABELS",
            digest.Contains("- 用户：", StringComparison.Ordinal)
            && digest.Contains("- 助手：", StringComparison.Ordinal)
            && digest.Contains("- 计划：", StringComparison.Ordinal)
            && digest.Contains("- 错误：", StringComparison.Ordinal)
            && digest.Contains("- 宿主提示：", StringComparison.Ordinal), "labels");
        Check(failures, "R-ORC-DIGEST-BLOCK",
            OrchestratorSessionDigest.Block(digest).StartsWith("## 当前会话上下文", StringComparison.Ordinal)
            && OrchestratorSessionDigest.Block("") == "", "block header");

        // 预算：40 条各 200 字只取最新的一段，总数不超预算。
        var many = new List<SessionDigestRecord>();
        for (var i = 0; i < 40; i++)
            many.Add(new SessionDigestRecord("user", "条目" + i + "-" + new string('x', 200)));
        var bounded = OrchestratorSessionDigest.Build(many);
        Check(failures, "R-ORC-DIGEST-BUDGET",
            bounded.Length <= OrchestratorSessionDigest.MaxChars,
            $"len={bounded.Length} max={OrchestratorSessionDigest.MaxChars}");
        Check(failures, "R-ORC-DIGEST-NEWEST",
            bounded.Contains("条目39-", StringComparison.Ordinal)
            && !bounded.Contains("条目0-", StringComparison.Ordinal), "newest kept");

        // 单条超长：头 + 中段省略 + 尾，长度收口到单条预算。
        var longLine = OrchestratorSessionDigest.Build(
            [new SessionDigestRecord("assistant", new string('y', 3000))]);
        Check(failures, "R-ORC-DIGEST-CLAMP",
            longLine.Contains("…（中段省略）…", StringComparison.Ordinal) && longLine.Length < 1000,
            $"len={longLine.Length}");
    }

    // ───────────────────────────── 面板状态 ─────────────────────────────

    private static void PanelScenario(List<string> failures)
    {
        var stopped = 0;
        var panel = new OrchestratorPanelViewModel { StopRequested = () => stopped++ };
        panel.Apply("编排 · 规划中", "正在生成计划…", "planning", "", null);
        Check(failures, "R-ORC-PANEL-PLANNING",
            panel.StatusText == "规划中" && panel.ShowSpinner && panel.CanStop && panel.PillText == "编排",
            $"status={panel.StatusText} spinner={panel.ShowSpinner} pill={panel.PillText}");

        var state = new OrchestratorRunState(
            "op-test", "验收目标 G", "原始需求", OrchestratorStatus.Running, "主任务已完成，等待次要任务结算",
            "主任务结果", null, DateTimeOffset.UtcNow,
            [
                new OrchestratorStatusStep("primary", "主任务 P", "primary", true, "done"),
                new OrchestratorStatusStep("scan", "扫描", "developer", false, "running"),
            ],
            RevisionCount: 1);
        panel.Apply(state);
        Check(failures, "R-ORC-PANEL-STEPS",
            panel.HasSteps && panel.Steps.Count == 2
            && panel.Steps[0].IsDone && panel.Steps[0].AssigneeText == "主任务"
            && panel.Steps[1].IsRunning && panel.Steps[1].StatusText == "进行中",
            $"steps={panel.Steps.Count} progress={panel.ProgressText}");
        Check(failures, "R-ORC-PANEL-PROGRESS",
            panel.ProgressText == "1/2" && panel.PillText == "编排 1/2" && panel.CanStop,
            $"progress={panel.ProgressText} pill={panel.PillText}");
        Check(failures, "R-ORC-PANEL-PLANID", panel.PlanId == "op-test", panel.PlanId);

        panel.StopCommand.Execute(null);
        Check(failures, "R-ORC-PANEL-STOP", stopped == 1, $"stopped={stopped}");

        panel.Apply(new OrchestratorRunState(
            "op-test", "验收目标 G", "原始需求", OrchestratorStatus.Done, "复核通过：ok",
            "主任务结果", "PASS", DateTimeOffset.UtcNow,
            [new OrchestratorStatusStep("primary", "主任务 P", "primary", true, "done")],
            RevisionCount: 1));
        Check(failures, "R-ORC-PANEL-DONE",
            panel.IsDone && panel.HasVerdict && !panel.ShowSpinner && !panel.CanStop
            && panel.StatusText == "完成",
            $"done={panel.IsDone} verdict={panel.HasVerdict}");
    }

    // ───────────────────────────── 细调采纳 ─────────────────────────────

    private static async Task FineTuneScenarioAsync(string cwd, List<string> failures)
    {
        var workflowGate = new TaskCompletionSource<OrchestratorWorkflowOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewCalls = 0;
        string? materialText = null;
        var injects = new List<string>();
        var notifies = new List<string>();
        var cancelPrimary = 0;
        var cancelReview = 0;
        var userTurnSeq = 0;
        var waits = 0;

        var service = new OrchestratorService(new OrchestratorPorts
        {
            RunPrimaryAsync = (_, _) => Task.FromResult(
                new OrchestratorPrimaryOutcome(true, "主任务结果 P1", null, false)),
            RunWorkflowAsync = (_, _, _, _, _) => workflowGate.Task,
            RunReviewAsync = (material, _) =>
            {
                reviewCalls++;
                if (File.Exists(material)) materialText = File.ReadAllText(material);
                return Task.FromResult(new OrchestratorReviewOutcome(true, PassJson, null));
            },
            InjectPrimaryAsync = text =>
            {
                lock (injects) injects.Add(text);
                return Task.CompletedTask;
            },
            NotifyPrimaryAsync = text =>
            {
                lock (notifies) notifies.Add(text);
                return Task.CompletedTask;
            },
            SetGoal = _ => Task.FromResult(true),
            ClearGoal = () => { },
            CancelPrimaryAsync = () => { Interlocked.Increment(ref cancelPrimary); return Task.CompletedTask; },
            CancelReviewAsync = () => { Interlocked.Increment(ref cancelReview); return Task.CompletedTask; },
            CurrentUserTurnSeq = () => userTurnSeq,
            WaitForUserTurnAsync = (after, _) =>
            {
                waits++;
                userTurnSeq = after + 1;
                // Text 是这一回合的助手交付（agentText），Prompt 才是用户原话；
                // 合并与复核材料只能拿交付，不能把补充指令当成交付（ChatACP index.ts:904-910）。
                return Task.FromResult<OrchestratorUserTurn?>(
                    new OrchestratorUserTurn(after + 1, "助手交付：已改用 X 方案并跑通", true, "end_turn",
                        "补充：改用 X 方案"));
            },
            Post = action => action(),
        }, cwd);

        var started = service.Start(Plan(), "原始需求", "- 用户：先把设置页分组");
        Check(failures, "R-ORC-START", started.Steps.Count == 3 && started.Active,
            $"steps={started.Steps.Count} status={started.Status}");

        await WaitUntilAsync(() => service.State?.Detail.Contains("主任务已完成", StringComparison.Ordinal) == true, 5_000);
        var accepted = service.OnUserSend("补充：改用 X 方案");
        Check(failures, "R-ORC-FINETUNE-ACCEPT",
            accepted && service.State?.RevisionCount == 1 && Volatile.Read(ref cancelPrimary) == 1,
            $"accepted={accepted} revisions={service.State?.RevisionCount} cancelPrimary={cancelPrimary}");

        workflowGate.SetResult(new OrchestratorWorkflowOutcome(true, "done", null, null,
        [
            new OrchestratorStepOutcome("design", "design", "designer", "done", null, null),
            new OrchestratorStepOutcome("scan", "scan", "developer", "done", null, null),
        ]));

        await WaitUntilAsync(() => service.State?.Status == OrchestratorStatus.Done, 8_000);
        var final = service.State;
        Check(failures, "R-ORC-FINETUNE-DONE",
            final?.Status == OrchestratorStatus.Done && final.Verdict == "PASS" && reviewCalls == 1,
            $"status={final?.Status} verdict={final?.Verdict} reviews={reviewCalls}");
        Check(failures, "R-ORC-FINETUNE-MERGE",
            final?.PrimaryText?.Contains("主任务结果 P1", StringComparison.Ordinal) == true
            && final.PrimaryText.Contains("助手交付：已改用 X 方案并跑通", StringComparison.Ordinal)
            // 合并的是助手交付：用户那句补充指令不能出现在主任务结果里。
            && !final.PrimaryText.Contains("补充：改用 X 方案", StringComparison.Ordinal)
            && waits >= 1,
            $"primary={FirstLine(final?.PrimaryText ?? "")} waits={waits}");
        Check(failures, "R-ORC-FINETUNE-MATERIAL",
            materialText?.Contains("## 执行中的用户补充", StringComparison.Ordinal) == true
            && materialText.Contains("1. 补充：改用 X 方案", StringComparison.Ordinal)
            && materialText.Contains("助手交付：已改用 X 方案并跑通", StringComparison.Ordinal)
            && materialText.Contains("## 当前会话上下文", StringComparison.Ordinal)
            && materialText.Contains("先把设置页分组", StringComparison.Ordinal),
            materialText is null ? "(no material)" : "material ok");
        Check(failures, "R-ORC-FINETUNE-GOAL-UNCHANGED",
            final?.Goal == "验收目标 G", final?.Goal ?? "(null)");
        Check(failures, "R-ORC-FINETUNE-PASS-NOTIFY",
            notifies.Any(t => t.StartsWith("编排复核通过", StringComparison.Ordinal))
            && injects.Count == 0,
            $"notifies={notifies.Count} injects={injects.Count}");
    }

    // ───────────────────────────── workers.orchestrator 策略 ─────────────────────────────

    /// <summary>F-ORC-4：策略块的默认值、夹取范围与 wci.llm 回退（agents.json 就地写读）。</summary>
    private static void PolicyScenario(string home, List<string> failures)
    {
        var path = Path.Combine(home, "agents.json");
        File.WriteAllText(path, "{}");
        var defaults = OrchestratorPolicy.Read(SharedConfig.Load("agents.json"));
        Check(failures, "R-ORC-POLICY-DEFAULTS",
            defaults.Enabled && defaults.GoalFromPlan && defaults.MaxSteps == 8
            && defaults.MaxStoreChars == 12_000 && defaults.PlanTimeoutMs == 150_000
            && defaults.RequestTimeoutMs == 600_000 && defaults.KeepPlans == 20,
            $"{defaults}");

        File.WriteAllText(path, """
        {"workers":{"orchestrator":{"enabled":false,"goalFromPlan":false,"maxSteps":100,
          "maxStoreChars":10,"planTimeoutMs":0,"requestTimeoutMs":1,"keepPlans":0}},
         "wci":{"llm":{"baseUrl":"https://llm.example","apiKey":"k","modelId":"m"}}}
        """);
        var custom = OrchestratorPolicy.Read(SharedConfig.Load("agents.json"));
        Check(failures, "R-ORC-POLICY-CLAMP",
            !custom.Enabled && !custom.GoalFromPlan && custom.MaxSteps == 32
            && custom.MaxStoreChars == 1_000 && custom.PlanTimeoutMs == 0
            && custom.RequestTimeoutMs == 2_000 && custom.KeepPlans == 1,
            $"{custom}");

        var (baseUrl, apiKey, modelId) = OrchestratorPlanner.ResolveLlmConfig(SharedConfig.Load("agents.json"));
        Check(failures, "R-ORC-POLICY-LLM-FALLBACK",
            baseUrl == "https://llm.example" && apiKey == "k" && modelId == "m",
            $"baseUrl={baseUrl ?? "(null)"} model={modelId ?? "(null)"}");

        // 恢复空配置：后续子场景不读 agents.json，保持干净便于定位问题。
        File.WriteAllText(path, "{}");
    }

    /// <summary>goalFromPlan=false：FAIL 不开启 Goal，只注入一次修复要求（detail 如实写明）。</summary>
    private static void ReviewFailGoalDisabledScenario(string cwd, List<string> failures)
    {
        var goals = 0;
        var injects = 0;
        var service = new OrchestratorService(new OrchestratorPorts
        {
            RunPrimaryAsync = (_, _) => Task.FromResult(
                new OrchestratorPrimaryOutcome(true, "主任务结果", null, false)),
            RunWorkflowAsync = (_, _, _, _, _) => Task.FromResult(
                new OrchestratorWorkflowOutcome(true, "done", null, null)),
            RunReviewAsync = (_, _) => Task.FromResult(new OrchestratorReviewOutcome(true, FailJson, null)),
            InjectPrimaryAsync = _ => { Interlocked.Increment(ref injects); return Task.CompletedTask; },
            NotifyPrimaryAsync = _ => Task.CompletedTask,
            SetGoal = _ => { Interlocked.Increment(ref goals); return Task.FromResult(true); },
            GoalAllowed = () => false,
            ClearGoal = () => { },
            CancelPrimaryAsync = () => Task.CompletedTask,
            CancelReviewAsync = () => Task.CompletedTask,
            CurrentUserTurnSeq = () => 0,
            WaitForUserTurnAsync = (_, _) => Task.FromResult<OrchestratorUserTurn?>(null),
            Post = action => action(),
        }, cwd);

        service.Start(Plan(), "原始需求");
        WaitUntilAsync(() => service.State?.Status == OrchestratorStatus.ReviewFailed, 8_000).GetAwaiter().GetResult();
        var final = service.State;
        Check(failures, "R-ORC-FAIL-GOALFROMPLAN-FALSE",
            Volatile.Read(ref goals) == 0 && Volatile.Read(ref injects) == 1
            && final?.Detail.Contains("goalFromPlan=false", StringComparison.Ordinal) == true,
            $"goals={goals} injects={injects} detail={FirstLine(final?.Detail ?? "")}");
    }

    // ───────────────────────────── 复核取消（D-17） ─────────────────────────────

    /// <summary>复核回合被取消且没有替换回合：结算为 Cancelled，不能伪装成 Done。</summary>
    private static void ReviewCancelledScenario(string cwd, List<string> failures)
    {
        var goals = 0;
        var notifies = 0;
        var service = new OrchestratorService(new OrchestratorPorts
        {
            RunPrimaryAsync = (_, _) => Task.FromResult(
                new OrchestratorPrimaryOutcome(true, "主任务结果", null, false)),
            RunWorkflowAsync = (_, _, _, _, _) => Task.FromResult(
                new OrchestratorWorkflowOutcome(true, "done", null, null)),
            RunReviewAsync = (_, _) => Task.FromResult(
                new OrchestratorReviewOutcome(false, null, "复核已取消", true)),
            InjectPrimaryAsync = _ => Task.CompletedTask,
            NotifyPrimaryAsync = _ => { Interlocked.Increment(ref notifies); return Task.CompletedTask; },
            SetGoal = _ => { Interlocked.Increment(ref goals); return Task.FromResult(true); },
            ClearGoal = () => { },
            CancelPrimaryAsync = () => Task.CompletedTask,
            CancelReviewAsync = () => Task.CompletedTask,
            CurrentUserTurnSeq = () => 0,
            WaitForUserTurnAsync = (_, _) => Task.FromResult<OrchestratorUserTurn?>(null),
            Post = action => action(),
        }, cwd);

        service.Start(Plan(), "原始需求");
        WaitUntilAsync(() => service.State?.Status == OrchestratorStatus.Cancelled, 8_000).GetAwaiter().GetResult();
        var final = service.State;
        Check(failures, "R-ORC-REVIEW-CANCELLED",
            final?.Status == OrchestratorStatus.Cancelled
            && final.Detail.Contains("取消", StringComparison.Ordinal)
            && Volatile.Read(ref goals) == 0 && Volatile.Read(ref notifies) == 1,
            $"status={final?.Status} detail={FirstLine(final?.Detail ?? "")} goals={goals} notifies={notifies}");
    }

    // ───────────────────────────── 复核 FAIL 顺序 ─────────────────────────────

    private static void ReviewFailOrderScenario(string cwd, List<string> failures)
    {
        var events = new List<string>();
        var injects = new List<string>();
        var service = new OrchestratorService(new OrchestratorPorts
        {
            RunPrimaryAsync = (_, _) => Task.FromResult(
                new OrchestratorPrimaryOutcome(true, "主任务结果", null, false)),
            RunWorkflowAsync = (_, _, _, _, _) => Task.FromResult(
                new OrchestratorWorkflowOutcome(true, "done", null, null)),
            RunReviewAsync = (_, _) => Task.FromResult(new OrchestratorReviewOutcome(true, FailJson, null)),
            InjectPrimaryAsync = text =>
            {
                lock (events)
                {
                    events.Add("inject");
                    injects.Add(text);
                }
                return Task.CompletedTask;
            },
            NotifyPrimaryAsync = _ => Task.CompletedTask,
            SetGoal = _ =>
            {
                lock (events) events.Add("goal");
                // 模拟锚点丢失：Goal 没武装成功，必须如实写进 detail 并继续注入修复要求。
                return Task.FromResult(false);
            },
            ClearGoal = () => { },
            CancelPrimaryAsync = () => Task.CompletedTask,
            CancelReviewAsync = () => Task.CompletedTask,
            CurrentUserTurnSeq = () => 0,
            WaitForUserTurnAsync = (_, _) => Task.FromResult<OrchestratorUserTurn?>(null),
            Post = action => action(),
        }, cwd);

        service.Start(Plan(), "原始需求");
        WaitUntilAsync(() => service.State?.Status == OrchestratorStatus.ReviewFailed, 8_000).GetAwaiter().GetResult();
        var final = service.State;
        string order;
        lock (events) order = string.Join(",", events);
        Check(failures, "R-ORC-FAIL-ORDER", order == "goal,inject", order);
        Check(failures, "R-ORC-FAIL-UNARMED-DETAIL",
            final?.Status == OrchestratorStatus.ReviewFailed
            && final.Detail.Contains("Goal 未开启", StringComparison.Ordinal)
            && final.Verdict == "FAIL",
            final?.Detail ?? "(null)");
        Check(failures, "R-ORC-FAIL-INJECT",
            injects.Count == 1 && injects[0].StartsWith("【编排复核未通过】", StringComparison.Ordinal)
            && injects[0].Contains("验收目标 G", StringComparison.Ordinal),
            injects.Count == 0 ? "(no inject)" : FirstLine(injects[0]));
    }

    // ───────────────────────────── Stop ─────────────────────────────

    private static void StopScenario(string cwd, List<string> failures)
    {
        var primaryGate = new TaskCompletionSource<OrchestratorPrimaryOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var workflowGate = new TaskCompletionSource<OrchestratorWorkflowOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelPrimary = 0;
        var cancelReview = 0;
        var reviews = 0;

        var service = new OrchestratorService(new OrchestratorPorts
        {
            RunPrimaryAsync = (_, _) => primaryGate.Task,
            RunWorkflowAsync = (_, _, _, _, _) => workflowGate.Task,
            RunReviewAsync = (_, _) =>
            {
                Interlocked.Increment(ref reviews);
                return Task.FromResult(new OrchestratorReviewOutcome(true, PassJson, null));
            },
            InjectPrimaryAsync = _ => Task.CompletedTask,
            NotifyPrimaryAsync = _ => Task.CompletedTask,
            SetGoal = _ => Task.FromResult(true),
            ClearGoal = () => { },
            CancelPrimaryAsync = () => { Interlocked.Increment(ref cancelPrimary); return Task.CompletedTask; },
            CancelReviewAsync = () => { Interlocked.Increment(ref cancelReview); return Task.CompletedTask; },
            CurrentUserTurnSeq = () => 0,
            WaitForUserTurnAsync = (_, _) => Task.FromResult<OrchestratorUserTurn?>(null),
            Post = action => action(),
        }, cwd);

        service.Start(Plan(), "原始需求");
        WaitUntilAsync(() => service.State?.Status == OrchestratorStatus.Running, 3_000).GetAwaiter().GetResult();
        service.Stop("用户接管");
        var stopped = service.State;
        Check(failures, "R-ORC-STOP-STATE",
            stopped?.Status == OrchestratorStatus.Cancelled
            && stopped.Steps.All(s => s.Status == "cancelled")
            && Volatile.Read(ref cancelPrimary) == 1 && Volatile.Read(ref cancelReview) == 1,
            $"status={stopped?.Status} steps={string.Join(",", stopped?.Steps.Select(s => s.Status) ?? [])}");

        // 迟到的通道结果不得覆盖已取消状态，也不得进入复核。
        primaryGate.SetResult(new OrchestratorPrimaryOutcome(true, "迟到的结果", null, false));
        workflowGate.SetResult(new OrchestratorWorkflowOutcome(true, "done", null, null));
        Thread.Sleep(300);
        Check(failures, "R-ORC-STOP-LATE",
            service.State?.Status == OrchestratorStatus.Cancelled && Volatile.Read(ref reviews) == 0,
            $"status={service.State?.Status} reviews={reviews}");
    }

    // ───────────────────────────── workflow 步骤细调（worker） ─────────────────────────────

    private static async Task WorkerRevisionScenarioAsync(string cwd, List<string> failures)
    {
        var exe = ResolveMockAgent();
        if (exe is null)
        {
            failures.Add("orc: 找不到 Coax.MockAgent.exe（先构建 desktop\\Coax.slnx）");
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), "coax-orc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            await using var pool = new WorkerPool(new WorkerPoolOptions
            {
                Cwd = root,
                WorkspaceId = "coax-orc",
                ExecutablePath = exe,
                Enabled = true,
                MaxWorkers = 1,
                AlwaysApprove = true,
                // mock agent 不接真 leader。
                LeaderEnabled = false,
            });
            var worker = await pool.CreateAsync(WorkerDutyId.Developer, "orc-revision");
            var slot = SlotOf(pool, worker.WorkerId);
            if (slot is null)
            {
                failures.Add("orc: WorkerPool 私有 Slot 反射失败");
                return;
            }

            // 步骤回合在等这个会话：面板输入入队并取消在途回合，不单独占一轮。
            SetField(slot, "WorkflowWait", true);
            var queued = await pool.SendAsync(worker.WorkerId, "补充：改用 X 方案");
            var queuedFlag = queued["queued"]?.GetValue<bool>() == true;
            var queuedCount = QueueOf(slot).Count;
            Check(failures, "R-ORC-WORKER-QUEUE", queuedFlag && queuedCount == 1,
                $"queued={queuedFlag} count={queuedCount}");

            // workflowTurn：首回合结束后把这条入口当作同一步的下一回合发出。
            var sent = await pool.SendAsync(worker.WorkerId, "初始步骤提示", workflowTurn: true);
            var ok = sent["ok"]?.GetValue<bool>() == true;
            var cancelled = sent["cancelled"]?.GetValue<bool>() == true;
            var snapshot = pool.Snapshot(worker.WorkerId);
            var userTexts = (snapshot?.Messages ?? []).Where(m => m.Role == "user").Select(m => m.Text).ToList();
            Check(failures, "R-ORC-WORKER-ADOPT",
                ok && !cancelled
                && userTexts.Any(t => t.Contains("初始步骤提示", StringComparison.Ordinal))
                && userTexts.Any(t => t.Contains("补充：改用 X 方案", StringComparison.Ordinal)),
                $"ok={ok} cancelled={cancelled} users={userTexts.Count}");
            Check(failures, "R-ORC-WORKER-CLEAN",
                FieldBool(slot, "WorkflowWait") == false && QueueOf(slot).Count == 0,
                $"workflowWait={FieldBool(slot, "WorkflowWait")} queued={QueueOf(slot).Count}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
        }
    }

    // ───────────────────────────── 底板 ─────────────────────────────

    private static OrchestratorCompiledPlan Plan() => new(
        "验收目标 G",
        false,
        new OrchestratorPrimaryTask("主任务 P", "按计划改代码并自测", []),
        new OrchestratorPlanStep("design", "方案", "designer", [], [], "出方案"),
        [new OrchestratorPlanStep("scan", "扫描", "developer", [], [], "扫描现有结构")],
        [["design"], ["scan"]]);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(40).ConfigureAwait(false);
        }
    }

    private static object? SlotOf(WorkerPool pool, string workerId)
    {
        var field = typeof(WorkerPool).GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic);
        return field?.GetValue(pool) is IDictionary dict ? dict[workerId] : null;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "编排取证按字段名反射 worker 槽位；AOT 发布包不运行 Spike 探针。")]
    private static void SetField(object slot, string name, object value) =>
        slot.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public)?.SetValue(slot, value);

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "编排取证按字段名反射 worker 槽位；AOT 发布包不运行 Spike 探针。")]
    private static bool? FieldBool(object slot, string name) =>
        slot.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public)?.GetValue(slot) is bool flag
            ? flag
            : null;

    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "编排取证按字段名反射 worker 槽位；AOT 发布包不运行 Spike 探针。")]
    private static IList QueueOf(object slot) =>
        slot.GetType().GetField("RevisionQueue", BindingFlags.Instance | BindingFlags.Public)?.GetValue(slot)
            is IList list ? list : new List<string>();

    private static string? ResolveMockAgent()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop"))) dir = dir.Parent;
        if (dir is null) return null;
        var tfm = Path.GetFileName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        foreach (var config in new[] { "Debug", "Release" })
        foreach (var folder in new[] { tfm, "net10.0", "net9.0" })
        {
            var path = Path.Combine(dir.FullName, "desktop", "Coax.MockAgent", "bin", config, folder,
                "Coax.MockAgent.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static string FirstLine(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 120 ? line : line[..120] + "…";
    }

    private static void Check(List<string> failures, string tag, bool ok, string detail)
    {
        Console.WriteLine($"  [{tag}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add($"orc: {tag} — {detail}");
    }
}
