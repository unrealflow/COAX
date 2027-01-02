using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Messages;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using Coax.Desktop.Services.Agent;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ───────────────────────────── 发送与更新 ─────────────────────────────

    // 允许并发：回合进行中按回车 / 点发送走会话自己的输入队列（SendTip 的「排队」文案），
    // 不因 AsyncRelayCommand.IsRunning 把第二次发送挡在门外。
    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    private async Task SendAsync()
    {
        var images = PendingImages.ToList();
        var text = InputText?.Trim() ?? "";
        // 编排运行 / 复核期间的用户发送是细调（取消在途通道回合、采纳下一用户回合），
        // 规划期仍按接管处理（D9）。判定必须在发送前做：这条消息随后照常发出。
        // Super 表面不属于任何工作区编排：不参与接管判定。
        if (!IsSuperSurface) HandleOrchestrationSend(text);
        // 钉住发送目标：自动建会话要等 agent 起来，期间用户可能切到别的工作区 / 会话，
        // 消息必须落在发起发送的那条会话上，而不是解析到切换后的 ChatSurface。
        var ownerState = _state;
        var origin = ChatSurface;
        if (images.Count > 0) Composer.ClearPendingImages();
        // 空工作区（默认不启动 agent）：首条消息就地起一个 agent，再把这一轮发出去。
        // 顺序与 dsh 的 blank session 一致——先建会话（session/new），再送 prompt。
        if (origin is null)
        {
            StartTrace.Mark("session.send.autocreate");
            await CreateSessionAsync(null, workspace: ownerState).ConfigureAwait(true);
            origin = ownerState.ActiveSession;
            if (origin is null)
            {
                ShowToast("Agent failed to start; the message was not sent");
                return;
            }
        }
        await SendTextAsync(text, images: images, target: origin).ConfigureAwait(true);
    }

    [RelayCommand]
    private void UseCommand(CommandItem? item)
    {
        if (item is null) return;
        PaletteOpen = false;
        SelectPaletteRow(-1);
        if (item.Source == "agent")
        {
            Composer.ApplySlashName(item.Name);
            return;
        }
        RunAppCommand(item.Name);
    }

    /// <summary>
    /// 发送入口：目标会话在调用时解析（显式 target 或当前会话），回合编排归 <see cref="SessionController.SendAsync"/>。
    /// 返回值表示消息已被消费 / 处理（可出队），不保证开启回合：空消息或图片超预算结算返回 true，
    /// 忙碌 / 重连竞态返回 false（忙碌入队时队列保留该条，由排空重试）；模型未配置等由各目标自己的返回值决定。
    /// </summary>
    private async Task<bool> SendTextAsync(string text, bool autoContinue = false,
        IReadOnlyList<ImageAttachment>? images = null, SessionRuntime? target = null,
        bool revisionEligible = true, bool reviewChain = false, bool alreadyQueued = false,
        QueuedMessage? queuedMessage = null)
    {
        var result = await SendTextWithResultAsync(text, autoContinue, images, target, revisionEligible, reviewChain,
            alreadyQueued, queuedMessage).ConfigureAwait(true);
        return result is SendDispatchResult.Sent or SendDispatchResult.RejectedConsumed;
    }

    /// <summary>C-27：同 <see cref="SendTextAsync"/>，返回实际派发结果供需要区分的调用方使用。</summary>
    private async Task<SendDispatchResult> SendTextWithResultAsync(string text, bool autoContinue = false,
        IReadOnlyList<ImageAttachment>? images = null, SessionRuntime? target = null,
        bool revisionEligible = true, bool reviewChain = false, bool alreadyQueued = false,
        QueuedMessage? queuedMessage = null)
    {
        var runtime = target ?? ChatSurface;
        if (runtime is not null && ReferenceEquals(runtime, ChatSurface))
            Composer.ResetLiveUsageGate(); // 新一轮：清空实时值去重基线与 1500 ms 起点
        if (runtime is null) return SendDispatchResult.Rejected;
        if (runtime.IsAgent)
            return await SendAgentAsync(text, images).ConfigureAwait(true)
                ? SendDispatchResult.Sent
                : SendDispatchResult.Rejected;
        if (runtime.Controller is not { } controller) return SendDispatchResult.Rejected;
        // 主从工作区：首次用户消息（及 Master 的 dev* 数量变化后的首条用户消息）前置身份提示；
        // 注入后的完整文本就是实际发往 agent 的文本，OnSendBegin 原样显示（不隐蔽）。
        // 宿主注入通知（revisionEligible=false）与 "/" 开头的斜杠命令（去前导空白后）不触发身份注入，
        // 也不消耗首次注入状态 / 改写 Master 的数量变化基线。
        if (revisionEligible && !IsSlashCommandText(text))
            text = ApplyMasterWorkerInjection(runtime, text);
#if COAX_PROBE
        runtime.ProbeLastAgentText = text;
#endif
        return await controller.SendWithResultAsync(text, autoContinue, images, revisionEligible, reviewChain,
                alreadyQueued, queuedMessage)
            .ConfigureAwait(true);
    }

    // ───────────────────────────── 任务编排（Ctrl+Shift+Enter） ─────────────────────────────

    /// <summary>编排计划步骤上限的兜底值（真实值取 <c>workers.orchestrator.maxSteps</c>，默认 8，clamp 1–32）。</summary>
    private const int OrchestratorMaxSteps = OrchestratorPolicy.DefaultMaxSteps;

    /// <summary>
    /// 编排入口：策略与 designer 可用性检查 → 规划回合 → 校验 / 一次修正 →
    /// 编译两条通道并启动。规划回合隐藏正文（计划 JSON 只通过卡片与 plan.json 体现）。
    /// </summary>
    [RelayCommand]
    private async Task OrchestrateAsync()
    {
        var origin = InputText?.Trim() ?? "";
        if (origin.Length == 0)
        {
            ShowToast("Enter the task to orchestrate first");
            return;
        }
        // workers.orchestrator 策略（ChatACP getOrchestratorConfig）：每次编排重读，
        // 显式 enabled=false 直接转普通发送并说明原因，不静默什么都不做。
        var policy = OrchestratorPolicy.Read(_agentsConfig);
        if (!policy.Enabled)
        {
            ShowToast("Orchestration is off (workers.orchestrator.enabled=false); sent as a normal message");
            AddLog("编排未启用（workers.orchestrator.enabled=false），转普通发送", "orchestrator");
            await SendTextAsync(origin).ConfigureAwait(true);
            return;
        }
        // 编排固定发起方工作区：建会话与后续状态更新都不跟随 await 期间的工作区切换。
        var orchestrationWorkspace = _state;
        if (orchestrationWorkspace.ActiveSession is null)
        {
            await CreateSessionAsync(null, workspace: orchestrationWorkspace).ConfigureAwait(true);
            if (orchestrationWorkspace.ActiveSession is null)
            {
                ShowToast("Agent failed to start; orchestration did not begin");
                return;
            }
        }
        var session = orchestrationWorkspace.ActiveSession;
        if (session.Busy)
        {
            ShowToast("This session is busy; orchestration needs an idle session");
            return;
        }

        var state = _state;
        // 编排启动清除任何原有 Goal（设计 D7）；绑定本次编排的会话。
        state.OrchestratorSession = session;
        ClearOrchestratorGoal(state);

        // 规划期也属于这次 run：卡片已可见，Stop / 普通发送必须能取消在途的规划回合。
        CancelOrchestratorPlanning(state, "Replaced by a new orchestration");
        var runId = ++state.OrchestratorRunSeq;
        var planning = new OrchestratorPlanning { RunId = runId };
        state.OrchestratorPlanning = planning;
        var planCt = planning.Cts.Token;
        void FinishPlanning()
        {
            if (ReferenceEquals(state.OrchestratorPlanning, planning))
                state.OrchestratorPlanning = null;
            planning.Cts.Dispose();
        }
        bool PlanningCancelled() =>
            planCt.IsCancellationRequested || !ReferenceEquals(state.OrchestratorPlanning, planning)
            || state.OrchestratorRunSeq != runId;

        var roles = Runtime.Workers.RoleAvailability();
        var available = roles.Where(kv => kv.Value).Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);

        if (!available.Contains(OrchestratorRoles.Designer))
        {
            // Simple fallback：没有 designer → 以用户原话开 Goal，再普通发送原话。
            AddLog("编排：没有可见的 designer，转普通发送（Simple fallback）", "orchestrator");
            FinishPlanning();
            await SetOrchestratorGoalAsync(state, origin).ConfigureAwait(true);
            InputText = origin;
            await SendTextAsync(origin).ConfigureAwait(true);
            return;
        }

        // Stop 旧编排并换新面板快照：同一工作区只保留一份活动状态（不再是会话流里的气泡）。
        state.Orchestrator?.Stop("Replaced by a new orchestration");
        // 停止键绑定到卡片所属工作区：切到别的工作区后，面板上的停止键仍停在原编排（审计 D-12）。
        var card = new OrchestratorPanelViewModel { StopRequested = () => StopOrchestration(state) };
        card.Apply("Orchestration · Planning", "Generating a plan…", "planning", "", null);
        state.OrchestratorCard = card;
        InputText = "";
        NotifyOrchestratorPanel();

        // 会话摘录：规划器与次要任务据此接续本会话已进行的工作（触发原话另行逐字传递）。
        var sessionContext = BuildOrchestratorSessionContext(state);
        var orchestrator = state.Orchestrator ??= CreateOrchestrator(state);
        var storeExcerpt = BuildOrchestratorStoreExcerpt(state, origin, policy.MaxStoreChars);
        var planPrompt = OrchestratorPlanner.BuildPlanningPrompt(origin, available, policy.MaxSteps,
            storeExcerpt, sessionContext);
        var userContent = OrchestratorPlanner.BuildUserContent(origin, available, policy.MaxSteps,
            storeExcerpt, sessionContext);
        string? plannedText = null;
        var llmPlanned = false;
        try
        {
            plannedText = await OrchestratorPlanner.CompleteAsync(
                OrchestratorPlanner.SystemPrompt, userContent, _agentsConfig, planCt,
                message => Post(() => AddLog(message, "orchestrator")),
                policy.PlanTimeoutMs, policy.RequestTimeoutMs).ConfigureAwait(true);
            llmPlanned = true;
            AddLog("编排：独立规划器返回计划", "orchestrator");
        }
        catch (OperationCanceledException)
        {
            FinishPlanning();
            return;
        }
        catch (Exception ex)
        {
            AddLog("编排独立规划器不可用，回退主会话规划回合：" + ex.Message, "orchestrator");
        }

        if (!llmPlanned)
        {
            var reply = await session.Controller!
                .SendHostAsync("[orchestrator · 规划] 正在生成计划…", planPrompt, hideOutput: true, planCt)
                .ConfigureAwait(true);
            if (PlanningCancelled())
            {
                FinishPlanning();
                return;
            }
            if (!reply.Ok)
            {
                FinishPlanning();
                RejectOrchestration(card, "Planning turn failed: " + (reply.Error ?? "unknown error"), origin);
                return;
            }
            plannedText = reply.Text ?? "";
        }

        var node = OrchestratorPlanner.ExtractPlanJson(plannedText ?? "");
        var options = new OrchestratorPlanOptions(policy.MaxSteps, available);
        var validation = node is null
            ? OrchestratorPlanCompiler.Fail([new OrchestratorPlanIssue("PLAN_NOT_OBJECT", "$", null,
                "The planner reply contained no parsable plan JSON")])
            : OrchestratorPlanCompiler.ParseAndValidate(node, options);

        if (!validation.Ok)
        {
            // 一次修正：把结构化诊断回灌规划器，只修涉及内容。
            var repairPrompt = OrchestratorPlanner.BuildValidationRepairPrompt(validation.Issues, available,
                policy.MaxSteps);
            string? repairedText = null;
            if (llmPlanned)
            {
                try
                {
                    repairedText = await OrchestratorPlanner.CompleteAsync(
                        OrchestratorPlanner.SystemPrompt, repairPrompt, _agentsConfig, planCt,
                        message => Post(() => AddLog(message, "orchestrator")),
                        policy.PlanTimeoutMs, policy.RequestTimeoutMs).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    FinishPlanning();
                    return;
                }
                catch (Exception ex)
                {
                    AddLog("编排规划修正请求失败：" + ex.Message, "orchestrator");
                }
            }
            else
            {
                var repaired = await session.Controller!
                    .SendHostAsync("[orchestrator · 规划修正] 计划未通过校验，正在修正…", repairPrompt,
                        hideOutput: true, planCt)
                    .ConfigureAwait(true);
                if (PlanningCancelled())
                {
                    FinishPlanning();
                    return;
                }
                repairedText = repaired.Ok ? repaired.Text : null;
            }
            node = repairedText is null ? null : OrchestratorPlanner.ExtractPlanJson(repairedText);
            validation = node is null
                ? OrchestratorPlanCompiler.Fail([new OrchestratorPlanIssue("PLAN_NOT_OBJECT", "$", null,
                    "The repair pass still returned no parsable plan JSON")])
                : OrchestratorPlanCompiler.ParseAndValidate(node, options);
        }

        if (!validation.Ok || validation.Plan is null)
        {
            FinishPlanning();
            RejectOrchestration(card, validation.Error ?? "Plan validation failed", origin);
            return;
        }

        var plan = validation.Plan;
        if (plan.Simple)
        {
            // 单步可完成：转普通发送；没有 designer 的 fallback 用原话开 Goal，这里 plan 有 designer。
            FinishPlanning();
            state.OrchestratorCard = null;
            NotifyOrchestratorPanel();
            AddLog("编排：规划判定为单步任务，转普通发送", "orchestrator");
            InputText = origin;
            await SendTextAsync(origin).ConfigureAwait(true);
            return;
        }

        if (PlanningCancelled())
        {
            FinishPlanning();
            return;
        }

        FinishPlanning();
        card.Apply("Orchestration · Starting", "Plan validated; starting the primary and secondary tasks", "running", plan.Goal, null);
        NotifyOrchestratorPanel();
        orchestrator.Start(plan, origin, sessionContext);
        StartTrace.Mark("orchestrator.start");
    }

    /// <summary>
    /// 普通发送与编排的关系（2026-11-26）：规划期仍按接管取消；运行 / 复核期是<b>细调</b>——
    /// 取消在途通道回合、记下用户补充并采纳下一回合，验收目标不变。
    /// </summary>
    private void HandleOrchestrationSend(string text)
    {
        var state = _state;
        if (state.OrchestratorPlanning is not null)
        {
            CancelOrchestratorPlanning(state, "User took over: normal send");
            return;
        }
        if (state.Orchestrator is { Active: true } orchestrator)
        {
            if (orchestrator.OnUserSend(text))
            {
                AddLog("编排已采纳本条用户补充（验收目标不变）", "orchestrator");
                return;
            }
            orchestrator.Stop("User took over: normal send");
            // 只停编排自己的 Goal：用户消息上的目标是独立的验收基准，普通发送不接管它。
            if (state.ReviewLoop is { Goal: { MessageId: null } } loop) loop.Stop("TAKEN_OVER");
            AddLog("编排已被新的用户发送接管", "orchestrator");
            return;
        }
        // 终态编排（已完成 / 已失败）不再影响发送；Goal 回路按自己的武装状态独立运行。
    }

    /// <summary>停止当前工作区的编排（卡片上的停止键）：规划期与运行期都覆盖。</summary>
    public void StopOrchestration() => StopOrchestration(_state);

    /// <summary>停止指定工作区的编排：切到别的工作区后，旧工作区的面板停止键仍指向自己的 run。</summary>
    private void StopOrchestration(WorkspaceState state)
    {
        // 只停编排 Goal；用户消息 Goal 仍按它自己的开关运行。
        if (state.ReviewLoop is { Goal: { MessageId: null } } loop) loop.Stop("STOPPED");
        if (state.OrchestratorPlanning is not null)
        {
            CancelOrchestratorPlanning(state, "User cancelled");
            return;
        }
        var orchestrator = state.Orchestrator;
        if (orchestrator is not { Active: true }) return;
        orchestrator.Stop("User cancelled");
        AddLog("编排已取消", "orchestrator");
    }

    /// <summary>
    /// 取消规划期：CTS 触发 <c>session/cancel</c>，run 代次前进使迟到的规划结果作废，
    /// 卡片同步落到 cancelled（否则用户会看到一张永远「规划中」的卡）。
    /// </summary>
    private void CancelOrchestratorPlanning(WorkspaceState state, string reason)
    {
        if (state.OrchestratorPlanning is not { } planning) return;
        state.OrchestratorPlanning = null;
        state.OrchestratorRunSeq++;
        try { planning.Cts.Cancel(); } catch (Exception) { /* already disposed */ }
        state.OrchestratorCard?.Apply("Orchestration · Cancelled", reason, "cancelled", "", null);
        NotifyOrchestratorPanel();
        AddLog("编排规划已取消：" + reason, "orchestrator");
        ScrollRequested?.Invoke();
    }

    private void RejectOrchestration(OrchestratorPanelViewModel card, string error, string origin)
    {
        card.Apply("Orchestration · Plan rejected", error, "rejected", "", null);
        NotifyOrchestratorPanel();
        AddLog("编排计划被拒：" + error, "orchestrator");
        // 恢复 Composer 原文：计划没执行，用户可以直接改需求重试。
        InputText = origin;
        ScrollRequested?.Invoke();
    }

    private OrchestratorService CreateOrchestrator(WorkspaceState state)
    {
        var service = _orchestratorFactory.Create(new OrchestratorPorts
        {
            RunPrimaryAsync = (text, ct) => RunOrchestratorPrimaryAsync(state, text, ct),
            RunWorkflowAsync = (script, name, timeout, ct, progress) =>
                RunOrchestratorWorkflowAsync(state, script, name, timeout, ct, progress),
            RunReviewAsync = (material, ct) => RunOrchestratorReviewAsync(state, material, ct),
            InjectPrimaryAsync = text => InjectOrchestratorRepairAsync(state, text),
            NotifyPrimaryAsync = text => SendToOrchestratorSessionAsync(state, text),
            SetGoal = goal => SetOrchestratorGoalAsync(state, goal),
            ClearGoal = () => ClearOrchestratorGoal(state),
            CancelPrimaryAsync = () => CancelOrchestratorPrimaryAsync(state),
            CancelReviewAsync = () => CancelOrchestratorReviewAsync(state),
            CurrentUserTurnSeq = () => state.OrchestratorSession?.Controller!.UserTurnSeq ?? 0,
            WaitForUserTurnAsync = (afterSeq, timeoutMs) => WaitForOrchestratorUserTurnAsync(state, afterSeq, timeoutMs),
            GoalAllowed = () => OrchestratorPolicy.Read(_agentsConfig).GoalFromPlan,
            KeepPlans = () => OrchestratorPolicy.Read(_agentsConfig).KeepPlans,
            Post = Post,
            Log = (message, channel) => Post(() => AddLog(message, channel)),
        }, state.Cwd);
        service.Changed += snapshot => Post(() => ApplyOrchestratorState(state, snapshot));
        return service;
    }

    /// <summary>用户细调：取消主会话在途回合（下一个普通用户回合会接续）。</summary>
    private Task CancelOrchestratorPrimaryAsync(WorkspaceState state)
    {
        var session = state.OrchestratorSession;
        if (session is null) return Task.CompletedTask;
        return _ui.InvokeAsync(async () =>
        {
            try { await session.Session!.CancelAsync().ConfigureAwait(true); }
            catch (Exception ex) { AddLog("编排细调取消主任务失败：" + ex.Message, "orchestrator"); }
        });
    }

    /// <summary>用户细调：取消在途复核派发；复核回来后按新回合重建材料再复核。</summary>
    private Task CancelOrchestratorReviewAsync(WorkspaceState state)
    {
        try { state.OrchestratorReviewCts?.Cancel(); }
        catch (Exception) { /* 已释放 */ }
        return Task.CompletedTask;
    }

    /// <summary>等待一条真实用户回合结束（编排细调的采纳点）。</summary>
    private async Task<OrchestratorUserTurn?> WaitForOrchestratorUserTurnAsync(
        WorkspaceState state, int afterSeq, int timeoutMs)
    {
        var session = state.OrchestratorSession;
        if (session is null) return null;
        var record = await session.Controller!.WaitForUserTurnAsync(afterSeq, timeoutMs).ConfigureAwait(false);
        // 合并进主任务结果的是这一回合的助手交付（ChatACP `text: s.agentText`）；
        // 用户原话只作为诊断字段随行，不能当成交付写进复核材料。
        return record is null
            ? null
            : new OrchestratorUserTurn(record.Seq, record.AgentText, record.Ok, record.StopReason, record.Text);
    }

    private async Task<OrchestratorPrimaryOutcome> RunOrchestratorPrimaryAsync(WorkspaceState state,
        string text, CancellationToken ct)
    {
        return await _ui.InvokeAsync(async () =>
        {
            var session = state.OrchestratorSession;
            if (session is null) return new OrchestratorPrimaryOutcome(false, null, "NO_SESSION", false);
            if (session.Busy) return new OrchestratorPrimaryOutcome(false, null, "PRIMARY_BUSY", false);
            var turn = await session.Controller!
                .SendHostAsync("[orchestrator · 主任务] 主会话正在执行…", text, hideOutput: false, ct)
                .ConfigureAwait(true);
            if (turn.Cancelled) return new OrchestratorPrimaryOutcome(false, turn.Text, "Cancelled", true);
            if (!turn.Ok) return new OrchestratorPrimaryOutcome(false, turn.Text, turn.Error, false);
            // 只写文件、不回文本的回合不算失败。
            return new OrchestratorPrimaryOutcome(true, turn.Text, null, false);
        });
    }

    private async Task<OrchestratorWorkflowOutcome> RunOrchestratorWorkflowAsync(WorkspaceState state,
        string script, string name, int runTimeoutMs, CancellationToken ct, Action<JsonObject>? progress)
    {
        var runtime = state.Runtime;
        if (runtime is null)
            return new OrchestratorWorkflowOutcome(false, "error", null, "Workspace runtime is not running");
        var run = await runtime.Workflows.RunScriptAsync(script, name, runTimeoutMs, ct, progress)
            .ConfigureAwait(false);
        if (run["error"] is not null)
            return new OrchestratorWorkflowOutcome(false, "error", null,
                run["message"]?.GetValue<string>() ?? "workflow failed to start");
        return OrchestratorWorkflowOutcome.FromRun(run);
    }

    private async Task<OrchestratorReviewOutcome> RunOrchestratorReviewAsync(WorkspaceState state,
        string materialPath, CancellationToken ct)
    {
        var runtime = state.Runtime;
        if (runtime is null) return new OrchestratorReviewOutcome(false, null, "Workspace runtime is not running");
        if (!runtime.Workers.Enabled) return new OrchestratorReviewOutcome(false, null, "workers are disabled");
        if (!runtime.Workers.RoleAvailable(OrchestratorRoles.Reviewer))
            return new OrchestratorReviewOutcome(false, null, "No reviewer worker available");
        string? workerId = null;
        var leased = false;
        // 用户细调要能打断复核回合：本次派发自己的 CTS（linked，Stop 仍然有效）。
        var reviewCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        state.OrchestratorReviewCts = reviewCts;
        var token = reviewCts.Token;
        try
        {
            var prompt = $$"""
                编排复核门（只读，不改文件）：
                工作区：{{state.Cwd}}　复核材料：{{materialPath}}
                请先读复核材料，再逐条核对主任务与次要任务的真实产物（可读文件、跑只读命令）。

                要求：
                1. 以材料里的「用户原话」与「验收目标」为验收基准拆成可判定条目；
                2. 逐条自行验证，met=true 须附证据（文件:行 或 命令+输出），无证据视为未达成；
                3. designer 方案仅参考，不因实现路线不同就判 FAIL；
                4. PASS 仅当 requirementCheck 非空、全部 met=true 且有证据、p0 与 p1 为空；否则 FAIL；
                5. requirementCheck 每项必须同时含 item / met / evidence 三个键；met 是布尔值；
                6. p0 / p1 / p2 用字符串数组（一条意见一个字符串），不要塞对象。

                回复末尾另起一行，只输出：
                {"verdict":"PASS"|"FAIL","summary":"一句话结论","requirementCheck":[{"item":"…","source":"user|plan:<path>","met":true,"evidence":"…"}],"p0":[],"p1":[],"p2":[]}
                """;
            // 合并 duty（designer+reviewer）也服务 reviewer；CreateAsync 默认复用空闲槽位。
            var duty = runtime.Workers.ResolveDutyForRole(WorkerDutyId.Reviewer);
            var before = runtime.Workers.List().Select(w => w.WorkerId).ToHashSet(StringComparer.Ordinal);
            var worker = await runtime.Workers.CreateAsync(duty, "编排复核 reviewer", ct: token)
                .ConfigureAwait(false);
            workerId = worker.WorkerId;
            leased = !before.Contains(workerId);

            var sent = await runtime.Workers
                .SendAsync(workerId, prompt, WorkerNotifyMode.None, token).ConfigureAwait(false);
            if (sent["ok"]?.GetValue<bool>() != true)
                return new OrchestratorReviewOutcome(false, null,
                    sent["error"]?.GetValue<string>() ?? "Reviewer turn failed");
            var reply = sent["assistantText"]?.GetValue<string>() ?? "";
            if (ReviewLoopService.ParseVerdict(reply) is null)
            {
                // 同一个 reviewer 会话上显式重发一次「只输出 JSON」。
                var retryPrompt = $$"""
                    上一次回包没有可解析的复核结论。请只输出一个 JSON 对象（不要解释、不要代码围栏）：
                    {"verdict":"PASS"|"FAIL","summary":"…","requirementCheck":[{"item":"…","met":true,"evidence":"…"}],"p0":[],"p1":[],"p2":[]}
                    复核材料：{{materialPath}}
                    """;
                var retry = await runtime.Workers
                    .SendAsync(workerId, retryPrompt, WorkerNotifyMode.None, token).ConfigureAwait(false);
                if (retry["ok"]?.GetValue<bool>() == true)
                    reply = retry["assistantText"]?.GetValue<string>() ?? reply;
            }
            return new OrchestratorReviewOutcome(true, reply, null);
        }
        catch (OperationCanceledException)
        {
            return new OrchestratorReviewOutcome(false, null, "Review cancelled", true);
        }
        catch (Exception ex)
        {
            return new OrchestratorReviewOutcome(false, null, ex.Message);
        }
        finally
        {
            if (ReferenceEquals(state.OrchestratorReviewCts, reviewCts)) state.OrchestratorReviewCts = null;
            reviewCts.Dispose();
            // Lease release: only the slot this gate created is removed.
            if (leased && workerId is not null)
            {
                try { await runtime.Workers.RemoveAsync(workerId).ConfigureAwait(true); }
                catch (Exception ex) { AddLog("编排 reviewer 释放失败：" + ex.Message, "orchestrator"); }
            }
        }
    }

    /// <summary>
    /// 复核 FAIL 的修复回合：真的向编排绑定的会话发起一轮宿主回合（ChatACP sendSummary，
    /// PromptKind=orchestrator；回合结束后复核回路自动再送审）。主会话忙碌时进它自己的队列，
    /// 出队后仍按「不计入用户回合」的宿主语义发送。可见气泡，但不占用户回合号。
    /// </summary>
    private Task InjectOrchestratorRepairAsync(WorkspaceState state, string text)
        => _ui.InvokeAsync(async () =>
        {
            var session = state.OrchestratorSession;
            if (session is null)
            {
                AddLog("编排修复回合无法注入：没有绑定会话", "orchestrator");
                return;
            }
            // 修复回合必须驱动下一次捕获：否则 FAIL → 返工 → 再送审的回路停在这里。
            await SendTextAsync(text, target: session, revisionEligible: false, reviewChain: true).ConfigureAwait(true);
        });

    /// <summary>把宿主消息投递给编排绑定的会话；忙碌时走该会话自己的输入队列。</summary>
    private Task SendToOrchestratorSessionAsync(WorkspaceState state, string text)
        => _ui.InvokeAsync(() =>
        {
            // 编排完成通知不是用户消息，也不再向 agent 发一个真实回合：ChatACP 的编排显式
            // notifyPrimary:false，状态经面板表达（审计 D-16）。这里只留一条系统行 + 日志。
            AddLog(text, "orchestrator");
            state.OrchestratorSession?.Rows.Add(new SystemRow(text));
        });

    /// <summary>
    /// 复核 FAIL 的修复 Goal：写 Goal 面板并武装复核回路（修复回合结束自动再送审）。
    /// 返回是否真的武装成功——FAIL 的 detail 必须写实际结果，不能写配置承诺。
    /// </summary>
    private async Task<bool> SetOrchestratorGoalAsync(WorkspaceState state, string goal)
    {
        var armed = false;
        void Body()
        {
            var session = state.OrchestratorSession;
            if (session is null) return;
            // Goal 与 Plan 分区共存（对齐 ChatACP setAssistantGoal）：保留 agent 的计划步骤，
            // 只有清单为空时才把 Goal 当首条（Simple fallback）。审计 D-13。
            if (session.PlanEntries.Count == 0)
                session.PlanEntries.Add(new PlanEntryViewModel(goal, "in_progress", "high"));
            session.PlanSummary = "Orchestration goal · fixing review findings";
            if (ReferenceEquals(state, _state) && ReferenceEquals(session, _activeSession))
            {
                PlanEntries = session.PlanEntries;
                PlanSummary = session.PlanSummary;
                OnPropertyChanged(nameof(GoalText));
            }

            // F-ORC-9：Goal 不只改 UI——武装复核回路，修复回合结束时自动再送审；
            // 后续 FAIL 由回路自己写意见并投递返工要求。
            // 回执取 Arm 的实际结果（对齐 ChatACP setAssistantGoal 的 boolean）：
            // 用 HasCarrier 代替会把「回路已武装但暂无 reviewer」误报成「Goal 未开启」。
            var loop = state.ReviewLoop ??= CreateReviewLoop(state);
            var target = CreateReviewTarget(session);
            // 已有用户消息 Goal 时保留用户原话作为验收基准，计划 Goal 只更新胶囊 / 计划条目。
            armed = loop.Arm(target, goal, keepUserGoal: loop.Goal is { MessageId: not null });
            if (armed && !loop.HasCarrier())
                AddLog("编排：Goal 已开启，但当前没有 reviewer 载体；修复回合结束后无法自动再送审", "orchestrator");
            NotifyOrchestratorPanel();
        }
        // 后台线程（编排复核循环）调用时异步封送到 UI 线程，不再同步阻塞等待调度器。
        if (_ui.CheckAccess()) Body();
        else await _ui.InvokeAsync(Body).ConfigureAwait(true);
        return armed;
    }

    /// <summary>编排启动时清除旧 Goal（设计 D7）：不动会话流，只清计划条目与摘要。</summary>
    private void ClearOrchestratorGoal(WorkspaceState state)
    {
        var session = state.OrchestratorSession ?? state.ActiveSession;
        // 计划 Goal 清除不动用户消息 Goal：用户原话的验收基准只由气泡开关控制。
        if (state.ReviewLoop is { Goal: { MessageId: null } } loop) loop.ClearGoal("ORCHESTRATOR_CLEARED");
        NotifyOrchestratorPanel();
        if (session is null) return;
        session.PlanEntries.Clear();
        session.PlanSummary = "";
        if (ReferenceEquals(state, _state) && ReferenceEquals(session, _activeSession))
        {
            PlanEntries = session.PlanEntries;
            PlanSummary = "";
            NotifyGoalChanged();
        }
    }

    /// <summary>
    /// 编排状态快照落到所属工作区的 Goal/Plan 面板（最新一份覆盖上一份，不产生会话流行）。
    /// 后台工作区的推送也必须落到它自己的卡上：不能按「当前工作区」过滤（F-ORC-12）。
    /// </summary>
    private void ApplyOrchestratorState(WorkspaceState state, OrchestratorRunState snapshot)
    {
        var card = state.OrchestratorCard;
        if (card is null) return;
        card.Apply(snapshot);
        if (ReferenceEquals(state, _state)) NotifyOrchestratorPanel();
    }

    /// <summary>
    /// 切工作区时按该工作区服务的最新快照补投影：后台推送可能早于卡片创建，
    /// 或卡片被规划期占位替换；运行中的快照与同计划的终态快照都重新落一次。
    /// </summary>
    private void ProjectOrchestratorCard(WorkspaceState state)
    {
        if (state.OrchestratorCard is { } card && state.Orchestrator?.State is { } snapshot
            && (snapshot.Active
                || string.Equals(card.PlanId, snapshot.PlanId, StringComparison.Ordinal)))
        {
            card.Apply(snapshot);
        }
        if (ReferenceEquals(state, _state)) NotifyOrchestratorPanel();
    }

    /// <summary>
    /// 规划注入的会话摘录（对齐 ChatACP sessionContext）：取本会话最近 200 行的
    /// 用户 / 助手 / 工具 / 计划 / 错误，按 6000 字符预算从新往旧拼。
    /// </summary>
    private static string BuildOrchestratorSessionContext(WorkspaceState state)
    {
        var session = state.OrchestratorSession ?? state.ActiveSession;
        if (session is null) return "";
        var records = new List<SessionDigestRecord>();
        var start = Math.Max(0, session.Rows.Count - 200);
        for (var i = start; i < session.Rows.Count; i++)
        {
            switch (session.Rows[i])
            {
                case UserRow user:
                    records.Add(new SessionDigestRecord("user", user.Text));
                    break;
                case AssistantRow assistant:
                    records.Add(new SessionDigestRecord("assistant", assistant.Text));
                    break;
                case ToolRow tool:
                    records.Add(new SessionDigestRecord("tool", tool.Title,
                        Label: tool.Name, Path: tool.Path, Status: tool.StatusText));
                    break;
                case PlanRow plan:
                    records.Add(new SessionDigestRecord("plan",
                        string.Join("；", plan.Entries.Select(e => e.Content))));
                    break;
                case ErrorRow error:
                    records.Add(new SessionDigestRecord("error", error.Text));
                    break;
            }
        }
        return OrchestratorSessionDigest.Build(records);
    }

    /// <summary>规划注入的仓库摘录：按用户原话检索记忆，上限取 <c>workers.orchestrator.maxStoreChars</c>。</summary>
    private string BuildOrchestratorStoreExcerpt(WorkspaceState state, string origin, int budget)
    {
        try
        {
            if (state.Runtime is not { } runtime) return "";
            return MemorySearch.ReadExcerpt(runtime.Cwd, origin, budget);
        }
        catch (Exception ex)
        {
            // 记忆检索失败不该表现成「没有相关记忆」（审计 D-10）。
            AddLog("编排：会话记忆检索失败，已跳过摘录：" + ex.Message, "orchestrator");
            return "";
        }
    }

    /// <summary>控制层的渲染钩子：把一条更新应用到它自己的会话。</summary>
    public void ApplyUpdate(SessionRuntime runtime, GrokUpdate update) => Apply(update, runtime);

    /// <summary>控制层的界面钩子：回放收尾后的轨迹重算、滚动与空态刷新（仅活动会话）。</summary>
    public void AfterReplay(SessionRuntime runtime)
    {
        if (!ReferenceEquals(runtime, _activeSession)) return;
        // 工具行状态刚被改写，轨迹面板要跟着重算。
        RefreshTrajectory();
        NotifyEarlierChanged();
        OnPropertyChanged(nameof(IsTranscriptEmpty));
        // 回放期间没有逐条滚动：这里一次性落到最新一行。
        ScrollRequested?.Invoke();
    }

    public async Task<bool> SendQueuedAsync(SessionRuntime runtime, QueuedMessage message) =>
        // 返回值语义见 SendTextAsync：true 表示消息已被消费 / 处理（可出队），不保证开启回合。
        // queuedMessage 让控制层在取得回合槽（真正开始执行）时立即通知界面出队并刷新排队条。
        await SendTextAsync(message.Text, images: message.Images, target: runtime,
            revisionEligible: message.RevisionEligible, reviewChain: message.ReviewChain,
            alreadyQueued: true, queuedMessage: message).ConfigureAwait(false);

    /// <summary>排空异常的错误入口：记录会话与类型，门闩由控制器的 finally 释放。</summary>
    public void LogUpdateFlushError(SessionRuntime runtime, Exception ex)
    {
        var heap = GC.GetGCMemoryInfo().HeapSizeBytes / (1024 * 1024);
        var live = GC.GetTotalMemory(false) / (1024 * 1024);
        var frame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "";
        StartTrace.Mark($"update.flush.error {runtime.LocalId} {ex.GetType().Name} " +
                        $"heap={heap} live={live} frame='{frame}'");
        AddLog($"会话更新应用失败（{runtime.LocalId}）：{ex.GetType().Name}: {ex.Message}", "error");
    }

    public void LogBacklog(SessionRuntime runtime) =>
        AddLog($"会话积压过深（{runtime.LocalId}）：{runtime.PendingUpdates.Describe()}", "error");

    public bool IsActive(SessionRuntime runtime) => ReferenceEquals(runtime, _activeSession);

    // ── 控制层的创建钩子：建会话的编排在 SessionController.CreateAsync，这里只做界面动作 ──

    public WorkspaceState Workspace => _state;

    public AgentPreset? CurrentAgentPreset => SelectedAgent;

    public void PostAgentLog(string message) => Post(() => AddLog(message, "agent"));

    public void OnHostTransportFallback(string reason) => Post(() =>
    {
        StartTrace.Mark($"agent.host.fallback reason='{reason}'");
        AddLog(reason, "agent");
        ShowToast(reason);
    });

    public void OnSessionCapReached(bool showToast) => Post(() =>
    {
        AddLog($"进程额度已满（{ProcessBudget.Shared.Describe()}），未启动新会话", "agent");
        if (showToast) ShowToast("Session process budget is full; close a session or wait for an idle one");
    });

    public Task<bool> EnforceSessionCapAsync(bool needSlot) => EnforceSessionCapAsync(idleOverride: null, needSlot: needSlot);

    public GrokSessionOptions BuildLaunchProfile(WorkspaceState workspace, AgentPreset? preset) =>
        BuildProfile(workspace, preset);

    public void RememberAgentPreset(WorkspaceState workspace, AgentPreset? preset)
    {
        workspace.SessionAgent = preset;
        if (ReferenceEquals(workspace, _state)) _sessionAgent = preset;
    }

    public int DetachReplacingRuntime(WorkspaceState workspace, SessionRuntime replacing)
    {
        var replaceIndex = workspace.Sessions.IndexOf(replacing);
        if (replaceIndex >= 0) workspace.Sessions.RemoveAt(replaceIndex);
        if (ReferenceEquals(workspace.ActiveSession, replacing))
        {
            workspace.ActiveSession = null;
            if (ReferenceEquals(workspace, _state)) _session = null;
        }
        return replaceIndex;
    }

    public void OnSessionStarting(WorkspaceState workspace, SessionRuntime runtime,
        SystemRow? replayNotice) => Post(() =>
    {
        runtime.StatusPill = "Starting";
        runtime.StatusText = runtime.LoadingSessionId.Length == 0 ? "Starting agent…" : "Loading session history…";
        runtime.StatusState = "running";
        if (replayNotice is not null) runtime.Rows.Add(replayNotice);
        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        if (!ReferenceEquals(workspace, _state)) AgentsChanged?.Invoke();
    });

    public void BeginReplayBanner(WorkspaceState workspace, SessionRuntime runtime)
    {
        // 进度浮条属于当前视图：后台工作区的载入进度留在它自己的状态行，不覆盖前台的浮条。
        if (!ReferenceEquals(workspace, _state)) return;
        ReplayActive = true;
        ReplayText = $"{runtime.ReplayLabel}… 0s";
        _replayTicker.Start();
    }

    public void EnsureWireLog()
    {
        if (string.IsNullOrWhiteSpace(Program.WireLogDirectory)) return;
        _wireLog ??= new WireLogRecorder(WireLogRecorder.DefaultPath(Program.WireLogDirectory!, "ui"));
        Post(() => AddLog("报文归档 " + _wireLog.Path, "wire"));
    }

    public void HookSession(SessionRuntime runtime) => Hook(runtime);

    public void QueueAgentAvailabilityRefresh() => Post(RefreshAgentAvailability);

    public async Task EnsureServicesAsync(WorkspaceState workspace)
    {
        // C-21：状态机单飞启动；失败时等待者收到异常，下次调用可重试。
        EnsureServicesStarted(workspace);
        await workspace.WaitServicesReadyAsync().ConfigureAwait(true);
    }

    public void SetMcpSessionSummary(WorkspaceState workspace, IReadOnlyList<JsonObject> servers)
    {
        void Apply()
        {
            // 摘要属于页头/诊断，只对当前工作区可见；后台工作区的建会话不覆盖前台摘要。
            if (!ReferenceEquals(workspace, _state)) return;
            McpSessionSummary = string.Join(",", servers.Select(s => Json.StrOf(s, "name") ?? "?")) +
                                $" (builtin+preset={servers.Count})";
        }
        if (_ui.CheckAccess()) Apply();
        else _ui.Post(Apply);
    }

    /// <summary>会话就绪：模型 / 状态 / 回放排空与收尾 / 页头，全部在 UI 线程完成。</summary>
    public async Task ApplySessionReadyAsync(WorkspaceState workspace, SessionRuntime runtime,
        string? loadSessionId, string? loadFallback, string version, SystemRow? replayNotice)
    {
        await _ui.InvokeAsync(async () =>
        {
            runtime.ModelName = runtime.Session!.Models.FirstOrDefault()?.Name ?? "?";
            // 强度写回会话自己的字段：回收恢复按 LaunchProfile / EffortId 重建，不跟随页头当前值。
            runtime.EffortId ??= runtime.LaunchProfile?.ReasoningEffort;
            runtime.StatusPill = "Ready";
            runtime.StatusState = "ready";
            var backend = runtime.Session.LeaderAddress is null
                ? $"pid {runtime.Session.ProcessId}"
                : "shared leader";
            runtime.StatusText = loadFallback is null
                ? $"Ready · agent {version} · {runtime.Session.Models.Count} models · {backend}"
                : $"Ready (history load failed; new session: {loadFallback}) · agent {version} · {backend}";
            // 回放的 session/update 在 load 响应之前就已全部到达读线程（这里在 UI 线程），
            // 先一次排空再收尾：既让 FinishReplay 看到完整行集，也不让队列里的更新晚于收尾应用。
            StartTrace.Mark($"replay.drain.begin pending={runtime.PendingUpdates.PendingCount} " +
                            $"bytes={runtime.PendingBytes} age={runtime.PendingAge.TotalMilliseconds:0}ms " +
                            $"queue={runtime.PendingUpdates.Describe()}");
            await runtime.Controller!.DrainAsync();
            StartTrace.Mark($"replay.drain.end rows={runtime.Rows.Count} {UiWorkScheduler.Ui.Describe()} " +
                            $"bytes={runtime.PendingBytes} queue={runtime.PendingUpdates.Describe()}");
            // 磁盘档案已经重建了会话流：agent 重放行到这里为止一律丢弃，随后按正常流继续。
            runtime.SuppressReplay = false;
            // 先撤掉「正在载入」提示：回放收尾要把会话流按窗口重建，不能把提示留在里面。
            if (replayNotice is not null) runtime.Rows.Remove(replayNotice);
            if (loadFallback is not null) runtime.Replaying = false;
            if (loadFallback is not null)
            {
                runtime.Rows.Add(new SystemRow(
                    $"历史会话 {loadSessionId} 载入失败（{loadFallback}），已改为新建会话。"));
                AddLog($"session/load 回退 session/new：{loadFallback}", "agent");
                // 失败可见化：主区错误行之外再弹一次 toast（只对当前会话提示，后台工作区的失败不串到前台）。
                if (ReferenceEquals(runtime, _activeSession)) ShowToast("Failed to load session history; started a new session");
            }
            else if (loadSessionId is not null)
            {
                runtime.Controller.FinishReplay();
                StartTrace.Mark("replay.finished");
            }
            if (loadSessionId is not null && ReferenceEquals(workspace, _state)) UpdateReplayBanner();
            if (ReferenceEquals(runtime, _activeSession))
            {
                // AgentText 由页头 AGENT 下拉的选中项给出（InitAgents 定），这里不再按 exe 名覆盖。
                ModelText = runtime.ModelName;
                SessionText = runtime.SessionId;
                ActiveSessionTitle = runtime.Title;
                // SelectedItem 必须落在已填充的 ItemsSource 里，否则 ComboBox 选不中（表现为占位文案）。
                Composer.ReplaceModels(runtime.Session.Models, runtime);
                AuthMethods.Clear();
                foreach (var m in runtime.Session.InitializeResult?.AuthMethods ?? [])
                    AuthMethods.Add(new AuthMethodRow(m.Id, m.Name, m.Description));
                AuthStatus = AuthMethods.Count == 0
                    ? "This agent declares no authMethods (no sign-in needed)"
                    : "Choose a sign-in method (ACP authenticate)";
                ApplyRuntimeStatus(runtime);
            }
            // 分母兜底：建会话时输入栏先于模型元数据投影（那时分母为 null），而 session/info
            // 失败一次后该会话不再重问；这里补一次「上报值 ?? 模型窗口」，分母不会一直停在缺省 250000。
            ApplySessionContextWindow(runtime, runtime.Session!.ContextWindowTokens);
            RefreshSessionTabs();
            AddLog($"会话 {runtime.SessionId} 已建立（{runtime.ExecutionCwd}）", "agent");
            // Master 就绪时补投此前因 Master 不存在而留在收件箱的 Worker 完成通知。
            if (runtime.SlotRole == "master")
                _ = DeliverPendingNoticesToMasterAsync(workspace);
        });
    }

    public Task DetachFailedRuntimeAsync(WorkspaceState workspace, SessionRuntime runtime) =>
        _ui.InvokeAsync(() =>
        {
            var wasActive = ReferenceEquals(workspace.ActiveSession, runtime);
            UnregisterRuntime(workspace, runtime);
            if (wasActive && ReferenceEquals(workspace, _state)) _session = null;
            if (ReferenceEquals(workspace, _state)) RefreshSessionTabs();
            else AgentsChanged?.Invoke();
        });

    public Task RestoreReclaimedRuntimeAsync(WorkspaceState workspace, SessionRuntime old,
        int index, Exception error) =>
        _ui.InvokeAsync(() =>
        {
            RestoreReclaimedRuntime(workspace, old, index, error);
            if (ReferenceEquals(workspace, _state)) RefreshSessionTabs();
            else AgentsChanged?.Invoke();
        });

    public void OnSessionStartFailed(WorkspaceState workspace, SessionRuntime runtime,
        Exception ex, SystemRow? replayNotice) => Post(() =>
    {
        // 启动失败：解除回放态；队列封口与释放由 SessionController 的统一清理完成（C-19 / C-20）。
        runtime.FailLoad();
        runtime.Replaying = false;
        if (replayNotice is not null) runtime.Rows.Remove(replayNotice);
        runtime.StatusPill = "Error";
        runtime.StatusText = "Start failed: " + ex.Message;
        runtime.StatusState = "error";
        runtime.Rows.Add(new ErrorRow(ex.ToString()));
        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        if (ReferenceEquals(workspace, _state)) RefreshSessionTabs();
        else AgentsChanged?.Invoke();
    });

    public async Task RefreshHistoryIfOpenAsync(WorkspaceState workspace)
    {
        // 历史面板只有当前工作区有视图；后台工作区的回包写完它自己的分页缓存即可，不刷新前台列表。
        if (ReferenceEquals(workspace, _state) && HistoryOpen)
            await RefreshSessionsAsync(workspace).ConfigureAwait(false);
    }

    public void InsertAttachedPathIfRequested()
    {
        // 取证钩子：模拟「附件按钮选中了某个文件」，走同一条 @路径 插入路径。
        if (Program.AttachPath is { Length: > 0 } attachPath) Post(() => Composer.InsertMention(attachPath));
    }

    // ── 控制层的发送钩子：回合编排在 SessionController.SendAsync ──

    public void OnMessageQueued(SessionRuntime runtime, string text,
        IReadOnlyList<ImageAttachment> images, bool revisionEligible, bool reviewChain) => Post(() =>
    {
        // 进该会话自己的队列：后台会话完成时排空的是它自己的消息。
        runtime.Queue.Add(new QueuedMessage(text)
        {
            Owner = this,
            Images = images,
            RevisionEligible = revisionEligible,
            ReviewChain = reviewChain,
        });
        // 排队即「发送被接受」：ChatACP 在按键那一刻就把这一条记进历史，
        // 排队期间按 ↑ 必须能取到刚发的回合（不能等出队时才记）。
        InputHistory.Remember(text);
        // 视图侧只动拥有这条队列的会话：后台会话的排队不能清掉当前会话的草稿，
        // 也不能把当前会话的会话流拽到底。
        if (ReferenceEquals(runtime, _activeSession))
        {
            runtime.DraftText = "";
            RefreshQueued();
            InputText = "";
            ScrollRequested?.Invoke();
        }
        AddLog($"消息已排队（当前回合结束后自动发送）：{Truncate(text, 40)}", "chat");
    });

    /// <summary>排队消息取得回合槽并开始执行：按引用从该会话队列移除，活动会话立即刷新排队条。</summary>
    public void OnQueuedMessageStarted(SessionRuntime runtime, QueuedMessage message) => Post(() =>
    {
        if (!runtime.Queue.Remove(message)) return;
        if (ReferenceEquals(runtime, _activeSession)) RefreshQueued();
    });

    /// <summary>
    /// 附图合计超预算：整条发送被拒（ChatACP assertImagesWithinBudget + restoreComposer）。
    /// 图片原样放回该会话草稿，用户删几张再发；文字草稿未被清空就不动。
    /// </summary>
    public void OnImagesRejected(SessionRuntime runtime, string text,
        IReadOnlyList<ImageAttachment> images, long totalBytes, long limitBytes) => Post(() =>
    {
        foreach (var image in images)
        {
            if (!runtime.PendingImages.Contains(image)) runtime.PendingImages.Add(image);
        }
        var detail = $"Attachments total {totalBytes / (1024.0 * 1024.0):0.0} MiB, over the limit " +
                     $"of {limitBytes / (1024.0 * 1024.0):0} MiB; not sent (images returned to the draft)";
        if (ReferenceEquals(runtime, _activeSession))
        {
            OnPropertyChanged(nameof(HasPendingImages));
            OnPropertyChanged(nameof(ImageCountText));
            if (string.IsNullOrEmpty(InputText) && text.Length > 0) InputText = text;
        }
        AddLog(detail, "attach");
        ShowToast(detail);
    });

    public void OnSendBegin(SessionRuntime runtime, string text,
        IReadOnlyList<ImageAttachment> images, int userTurnSeq, bool revisionEligible,
        bool recordInput = true, bool pinBottom = true)
    {
        Post(() =>
        {
            // 只有真实用户回合能设复核目标：宿主注入 / 续跑落成 h{n}，不进「用户原话」回退。
            // id 带会话标识：用户回合计号按会话自增，只用 u{seq} 会让不同会话的 u1 撞车。
            var isUserTurn = revisionEligible && userTurnSeq > 0;
            var messageId = isUserTurn
                ? ReviewMessageIds.ForUser(runtime.SessionKey, userTurnSeq)
                : ReviewMessageIds.ForHost(runtime.SessionKey, ++runtime.HostMessageSeq);
            var source = isUserTurn ? UserRowSource.User : UserRowSource.Host;
            // 只有活动会话的发送才收起当前浮层：后台会话（队列续跑 / 另一工作区）发出去的消息
            // 不该关掉用户正在看的命令面板。
            if (recordInput && ReferenceEquals(runtime, _activeSession)) PaletteOpen = false;
            // 回合槽由 SessionController 在第一个 await 之前占用（与 runtime.Busy 同一状态），这里不再改 Busy。
            runtime.TurnStamp++;
            runtime.LastPrompt = text;
            if (recordInput)
            {
                InputHistory.Remember(text);
                // 草稿按会话清：这条会话的文字已经发出去了，别的会话的草稿不动。
                runtime.DraftText = "";
            }
            runtime.StatusPill = "Working";
            runtime.StatusText = "Working";
            runtime.StatusState = "running";
            var active = ReferenceEquals(runtime, _activeSession);
            if (recordInput && active) InputText = "";
            if (active) ApplyRuntimeStatus(runtime);
            var shown = text;
            // 新用户回合是可见分段边界：上一段正文定稿、思考收尾（ChatACP userMessage 重置 streamSeg）。
            CloseSegmentCore(runtime);
            // 回显只留名称 / MIME / 字节数与缩略图：完整 base64 已经进了本次 ACP prompt，
            // 再跟着会话行常驻会按「行数 × 单图上限」长期占内存（ChatACP 同样只留 slim 回显）。
            runtime.Rows.Add(new UserRow(shown, EchoImages(images), messageId, source));
            runtime.ToolRows.Clear();
            runtime.TurnAssistantText = "";
            runtime.TurnFinalText = "";
            runtime.TurnAssistant.Clear();
            RefreshSessionTabs();
            if (!pinBottom) return;
            // 发送即重新钉底（ChatACP 在发送时把 following 重新拉起来），上一次浏览位置不再保留。
            // 只对当前会话生效：后台会话的发送不改变用户正在浏览的位置。
            runtime.AtBottom = true;
            if (ReferenceEquals(runtime, _activeSession))
            {
                AtBottom = true;
                ScrollRequested?.Invoke();
            }
        });
    }

    /// <summary>
    /// 真正开回合时先拍基线（早于 agent 写盘）。失败只写日志；回合结束回退到上一轮快照。
    /// 排队消息在出队后调用，基线不含入队前的在途改动。
    /// </summary>
    public async Task CaptureTurnBaselineAsync(SessionRuntime runtime, string text, bool userTurn)
    {
        var service = runtime.Workspace?.Runtime?.TurnHistory;
        if (service is null) return;
        // 宿主回合用 h 前缀：面板与日志能区分，不占真实用户回合的 turnId。
        var prefix = userTurn ? runtime.LocalId : "h" + runtime.LocalId;
        var turnId = $"{prefix}-{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}";
        runtime.TurnBaseline = null;
        TurnBaseline baseline;
        try
        {
            baseline = await service.CaptureBaselineAsync(text, turnId, runtime.ModelName).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Post(() => AddLog($"回合基线失败：{ex.Message}", "turn"));
            return;
        }
        runtime.TurnBaseline = baseline;
        if (!baseline.Recorded)
        {
            if (baseline.Note is { Length: > 0 } note && note is not ("Turn snapshots paused" or "Not a Git workspace"))
                Post(() => AddLog($"回合基线跳过：{note}", "turn"));
            return;
        }
        Post(() => AddLog($"回合基线 {baseline.BaseRef}（{turnId}）", "turn"));
    }

    /// <summary>回显用附件副本：不带 base64，缩略图各自后台解码；prompt 仍用原对象。</summary>
    private static IReadOnlyList<ImageAttachment> EchoImages(IReadOnlyList<ImageAttachment> images)
    {
        if (images.Count == 0) return images;
        var slim = new List<ImageAttachment>(images.Count);
        foreach (var image in images) slim.Add(image.ForEcho());
        return slim;
    }

    public void OnTurnCompleted(SessionRuntime runtime, GrokPromptResult result) => Post(() =>
    {
        // 回合槽由 SessionController 在链尾释放（含 auto-continue 链），这里不再改 Busy。
        runtime.StatusPill = "Ready";
        runtime.StatusText = $"Turn finished ({result.StopReason}) · {result.Usage?.TotalTokens ?? 0} tokens";
        runtime.StatusState = "ready";
        // 回合结束的权威值：prompt 结果对象根上的 _meta（ChatACP parsePromptMeta）。
        var usage = ContextBudget.FromPromptResult(result.Raw);
        // 权威值先落到会话上：后台会话结束时也要留着，切回来才能复算。
        runtime.TurnUsage = usage;
        runtime.LiveUsageGate.ObserveFinal(ContextBudget.TurnUsed(usage), Environment.TickCount64);
        if (ProjectsToComposer(runtime)) SetTurnUsage(usage);
        if (runtime.AssistantRow is null && runtime.TurnFinalText.Length == 0)
            runtime.Rows.Add(new SystemRow("(本回合无文本输出)"));
        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        RefreshSessionTabs();
        NotifyAttention(runtime, "done");
    });

    /// <summary>
    /// 成功用户回合：把**回答段**（最后一段正文，见 <see cref="TurnAnswerSegment"/>）挂到会话上。
    /// turn 作业要读本轮影子快照，必须等 <see cref="OnTurnIdle"/> 拍完 end 再触发（AOT 校验依赖最新 tree）。
    /// </summary>
    public void OnPrimaryTurnCompleted(SessionRuntime runtime, string agentText, int userTurnSeq)
    {
        // 主从工作区的 Worker 回合完成由 OnMasterWorkerTurnEnded 单独通知 Master/用户，不再触发主回合 turn 作业。
        if (runtime.SlotRole == "worker") return;
        var finalText = TurnAnswerSegment.Of(runtime.Rows, agentText);
        runtime.PendingPrimaryTurn = new PrimaryTurnTrigger(finalText, userTurnSeq,
            runtime.Session!.SessionId, runtime.AgentName);
    }

    public AutoContinueDecision DecideAutoContinue(SessionRuntime runtime, string? stopReason, string turnText)
        => _automation.EvaluateAutoContinue(turnText, stopReason, runtime.AutoContinues);

    public void LogAutoContinue(AutoContinueDecision decision) =>
        Post(() => AddLog("auto-continue：" + decision.Reason, "automation"));

    public void OnTurnFailed(SessionRuntime runtime, Exception ex) => Post(() =>
    {
        CloseSegmentCore(runtime);
        runtime.Rows.Add(new ErrorRow(ex.Message));
        runtime.StatusState = "error";
        runtime.StatusPill = "Error";
        runtime.StatusText = "Turn failed: " + ex.Message;
        if (ReferenceEquals(runtime, _activeSession)) ApplyRuntimeStatus(runtime);
        RefreshSessionTabs();
        NotifyAttention(runtime, "error");
        if (runtime.Workspace is null || ReferenceEquals(runtime.Workspace, _state)) RefreshStatusBarGit();
    });

    public void OnTurnEnded(SessionRuntime runtime, bool reviewChain, int userTurnSeq, TurnEndedInfo info) => Post(() =>
    {
        // 回合序号只在链尾由 OnSessionTurnEnd 推进（AgentRun 页「第 N 轮」与回报文档共用）；这里只读。
        // 复核捕获只认用户回合与回路自己的返工回合；auto-continue / 普通宿主注入结束不触发。
        runtime.LastTurnReview = reviewChain;
        // 回合结束是分段边界：Grok 的 finish_turn 先收尾思考，尾部未封口正文并入气泡定稿（V2.7）。
        CloseSegmentCore(runtime);
        // 正文在行创建后还会增长（定稿合并 / 工具输出），收尾时按实际内容重算一次预算。
        runtime.EnforceRowBudget(force: true);
        StartTrace.Mark($"memory.turn rows={runtime.Rows.Count} tools={runtime.ToolRows.Count} " +
                        $"chars={runtime.RowChars} trimmed={runtime.TrimmedRows}");
        if (ReferenceEquals(runtime, ChatSurface)) IsBusy = runtime.Busy;
        // 派发会话每个助手回合结束开 5 分钟观察窗（用户回合与宿主回合同一口径）。
        // 回合标识由跟踪器按会话单调编号：链内每个回合各开一窗，与 SessionRuntime.TurnSeq（链级）解耦。
        _dispatchTracker?.NoteTurnEnded(
            runtime.Workspace?.Cwd ?? _state.Cwd,
            runtime.LocalId,
            runtime.SessionId,
            runtime.TrajectoryTitle,
            info.Kind switch
            {
                TurnOutcomeKind.Cancelled => DispatchedTurnStatus.Cancelled,
                TurnOutcomeKind.Failed => DispatchedTurnStatus.Failed,
                _ => DispatchedTurnStatus.Completed,
            },
            runtime.AssistantRow?.Text is { Length: > 0 } finalText
                ? finalText
                : runtime.TurnFinalText.Length > 0
                    ? runtime.TurnFinalText
                    : runtime.TurnAssistantText);
        // 绑定 TODO 的执行会话：与派发观察窗同一个回合结束信号，只在这里收口一次（§3.3.1）。
        ReclaimBoundTodo(runtime);
        // 主从工作区 Worker 回合结束：落槽位状态、入完成通知队列并通知 Master / 用户。
        // auto-continue 链中只在最后一段发完成通知，避免中间续跑被当成 Worker 已完成。
        if (runtime.SlotRole == "worker" && !info.ChainContinues)
            OnMasterWorkerTurnEnded(runtime, info);
        // agent 回合可能改写了工作树：状态栏的仓库 / 分支 / ahead-behind 与脏标记跟着重扫。
        if (runtime.Workspace is null || ReferenceEquals(runtime.Workspace, _state)) RefreshStatusBarGit();
        // 回合快照的 end 在 OnTurnIdle 拍：auto-continue 的中间段不单独成轮。
    });

    /// <summary>
    /// 回合链收尾时固定提示、turnId 与代次：快照后台排队时即使下一回合已经开始，
    /// 也不会把新回合的改动记到上一轮（服务在扫描前再核对一次代次）。
    /// </summary>
    private void ScheduleSnapshot(SessionRuntime runtime, PrimaryTurnTrigger? pending)
    {
        var prompt = runtime.LastPrompt;
        runtime.LastPrompt = "";
        var baseline = runtime.TurnBaseline;
        runtime.TurnBaseline = null;
        var turnId = baseline?.TurnId is { Length: > 0 } id
            ? id
            : $"{runtime.LocalId}-{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}";
        var stamp = runtime.TurnStamp;
        runtime.SnapshotTask = SnapshotTurnAsync(runtime, prompt, turnId, stamp, baseline, pending);
    }

    /// <summary>回合完成后的工作区快照：以发送时的 base 为起点，end 单独成提交或指向 base。</summary>
    private async Task SnapshotTurnAsync(SessionRuntime runtime, string prompt, string turnId, int stamp,
        TurnBaseline? baseline, PrimaryTurnTrigger? pending)
    {
        try
        {
            var service = runtime.Workspace?.Runtime?.TurnHistory;
            if (service is null) return;
            var changes = runtime.Workspace?.Runtime?.Changes;
            var result = await service.EndTurnAsync(prompt, turnId, runtime.ModelName, baseline,
                () => runtime.TurnStamp == stamp).ConfigureAwait(false);
            if (result.BaselineFallback)
                Post(() => AddLog($"回合基线不可用，回退上一轮快照（{turnId}）", "turn"));
            if (!result.Recorded)
            {
                // 暂停 / 非 Git / 无改动属于正常跳过，只在意外失败时写日志。
                if (result.Note is { Length: > 0 } note
                    && note is not ("No changes this turn" or "Turn snapshots paused" or "Not a Git workspace" or "Next turn already started"))
                    Post(() => AddLog($"回合快照跳过：{note}", "turn"));
                if (result.Note == "Not a Git workspace" && changes is not null)
                    Post(() => changes.MarkShadowUnavailable("Undo is not available outside Git workspaces"));
                return;
            }

            // 回合快照落账：终端命令等不经工具结果的改动也进入 Keep / Undo 链。
            // 基线缺失时 prev 为空：没有可归属的写前状态，不落账（否则首轮会把整库算成新增）。
            var list = changes is null || result.PrevCommit.Length == 0
                ? (IReadOnlyList<TurnChange>)[]
                : await service.ChangesAsync(result.PrevCommit, result.Commit).ConfigureAwait(false);
            var cwd = runtime.Workspace?.Cwd ?? "";
            Post(() =>
            {
                if (changes is not null && cwd.Length > 0)
                {
                    foreach (var change in list)
                    {
                        var absolute = Path.Combine(cwd, change.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                        changes.RecordTurnSnapshot(absolute, turnId, result.PrevCommit, result.Commit,
                            change.ExistedBefore, change.ExistedBefore ? change.Before : null, change.After);
                    }
                    if (ReferenceEquals(runtime, _activeSession))
                    {
                        OnPropertyChanged(nameof(HasChanges));
                        OnPropertyChanged(nameof(ChangeTitle));
                    }
                }
                AddLog($"回合快照 {result.Ref}（{turnId}，{list.Count} 个文件）", "turn");
            });
        }
        catch (Exception ex)
        {
            // 快照是后台任务：异常必须在这里观察掉，否则会以 unobserved-task 形式进崩溃转储。
            Post(() => AddLog($"回合快照失败：{ex.GetType().Name}: {ex.Message}", "turn"));
        }
        finally
        {
            // turn 作业依赖 ShadowGit 的最新 end ref：快照写完才触发（失败也触发，脚本会按
            // CHATACP_SHADOW_AVAILABLE / 上一轮 ref 自行判定，不把异常吞成「没有变更」）。
            if (pending is not null)
            {
                var automation = runtime.Workspace?.Automation ?? _state.Automation;
                _automationTasks.Track(automation.OnPrimaryTurnAsync(pending.AgentText, pending.TurnId, pending.SessionId,
                    pending.AgentName));
            }
        }
    }

    public void OnTurnIdle(SessionRuntime runtime)
    {
        // 回合链真正结束（没有续跑）：以发送时的 base 拍 end，再把本轮差异落账。
        var pending = runtime.PendingPrimaryTurn;
        runtime.PendingPrimaryTurn = null;
        ScheduleSnapshot(runtime, pending);
        // 回合槽已释放（或链尾结束）：以运行时 Busy 为准刷新页头忙碌态；自动继续链内
        // OnTurnEnded 读到的 Busy 仍为真，这里在链尾释放后把它收口为 false。
        Post(() =>
        {
            if (ReferenceEquals(runtime, ChatSurface)) IsBusy = runtime.Busy;
        });
        // 主会话自己的一轮交付结束：复核回路若在等这个会话的交付，这里触发捕获
        //（回路自身的回合也会进这里；只有绑定的会话才会被捕获）。
        Post(() => OnSessionTurnEnd(runtime));
        Post(() => runtime.EnforceRowBudget(force: true));
        // 回合收尾的最后一帧常把 WS 顶到 400+：这里立刻收尾 GC + 压缩回收，
        // 别等 15 s 后的巡检；两者同一路径，避免「先收尾、后回收」把峰值又顶回去。
        // 走线程池，别让回收的同步段占住 UI 线程。
        _ = Task.Run(MemoryGuard.TrimIfHigh);
        // 无续跑才排空队列（排空发生在链尾释放回合槽之后；槽保护防止与续跑并发）。
        Post(() => DrainQueueObserved(runtime));
        // Master 回合结束后补投此前被拒绝 / 等待中的 Worker 完成通知（收件箱未 ack 的部分）。
        if (runtime.SlotRole == "master" && runtime.Workspace is { } masterWorkspace)
            _ = DeliverPendingNoticesToMasterAsync(masterWorkspace);
    }

    /// <summary>回合槽 / wake 锁存变化后按运行时 Busy 刷新页头忙碌态（链异常提前退出也收口）。</summary>
    public void OnTurnBusyChanged(SessionRuntime runtime) => Post(() =>
    {
        // 仍有回合在跑（本端槽或 agent 自发回合锁存）时，失败 / 取消文案不能把页头停在非运行态。
        if (runtime.Busy)
        {
            runtime.StatusPill = "Working";
            runtime.StatusText = "Working";
            runtime.StatusState = "running";
            if (IsTargetActive(runtime)) ApplyRuntimeStatus(runtime);
        }
        if (ReferenceEquals(runtime, ChatSurface)) IsBusy = runtime.Busy;
        // OnTurnCompleted / OnTurnEnded 在槽释放前就会刷标签，那一刻读数仍是 Running；
        // 槽释放后的收口只有这一处，必须同时按真实忙碌态重会话行，否则左栏一直停在 Running。
        UpdateSessionTab(runtime);
    });

    /// <summary>启动排空并观察返回的任务：异常 / 取消写错误日志，避免 fire-and-forget 吞错。</summary>
    private void DrainQueueObserved(SessionRuntime runtime)
    {
        var task = runtime.Controller?.DrainQueueAsync();
        if (task is null) return;
        _ = task.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                Post(() => AddLog(
                    $"[queue] {runtime.LocalId} 排空队列异常：{t.Exception?.GetBaseException().Message}", "error"));
            }
            else if (t.IsCanceled)
            {
                Post(() => AddLog($"[queue] {runtime.LocalId} 排空队列被取消", "error"));
            }
            else if (runtime.SlotRole == "master" && runtime.Workspace is { } masterWorkspace)
            {
                // 排队消息全部送达后，把等待中的 Worker 完成通知补投给 Master。
                _ = DeliverPendingNoticesToMasterAsync(masterWorkspace);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void LogAutoContinueAttempt(int count, string prompt) =>
        Post(() => AddLog($"auto-continue 第 {count} 次续跑：{Truncate(prompt, 60)}", "automation"));

}
