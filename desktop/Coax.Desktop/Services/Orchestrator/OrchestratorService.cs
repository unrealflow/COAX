using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Orchestrator;

/// <summary>编排状态（对齐 ChatACP orchestratorStatus 的 planning / running / reviewing / done / error / review_failed / rejected / cancelled）。</summary>
public enum OrchestratorStatus
{
    Planning,
    Running,
    Reviewing,
    Done,
    ReviewFailed,
    Error,
    Rejected,
    Cancelled,
}

/// <summary>主任务通道结算（成功 / 失败 / 取消，文本可为空：只写文件的回合不算失败）。</summary>
public sealed record OrchestratorPrimaryOutcome(bool Ok, string? Text, string? Error, bool Cancelled);

/// <summary>次要任务通道结算：脚本单步失败不一定抛异常，必须看步骤状态。</summary>
public sealed record OrchestratorWorkflowOutcome(
    bool Ok, string Status, string? ReportPath, string? Error,
    IReadOnlyList<OrchestratorStepOutcome>? Steps = null)
{
    public static OrchestratorWorkflowOutcome FromRun(JsonObject? run)
    {
        if (run is null) return new OrchestratorWorkflowOutcome(false, "missing", null, "workflow returned no run state");
        var status = run["status"]?.GetValue<string>() ?? "unknown";
        var report = run["reportPath"]?.GetValue<string>();
        var error = run["lastError"]?.GetValue<string>();
        var steps = new List<OrchestratorStepOutcome>();
        if (run["steps"] is JsonArray array)
        {
            foreach (var item in array.OfType<JsonObject>())
            {
                steps.Add(new OrchestratorStepOutcome(
                    item["id"]?.GetValue<string>() ?? "",
                    item["label"]?.GetValue<string>() ?? "",
                    item["duty"]?.GetValue<string>() ?? "",
                    item["status"]?.GetValue<string>() ?? "",
                    item["skippedReason"]?.GetValue<string>(),
                    item["lastError"]?.GetValue<string>()));
            }
        }
        var bad = steps.Where(s => s.Status is "error" or "skipped").ToArray();
        var ok = status == "done" && bad.Length == 0;
        if (!ok && string.IsNullOrWhiteSpace(error) && bad.Length > 0)
            error = string.Join(" | ", bad.Take(3).Select(s => $"{s.Duty}: {s.Status}"));
        return new OrchestratorWorkflowOutcome(ok, status, report, error, steps);
    }
}

/// <summary>一个次要任务步骤的结算（<c>Label</c> 是计划里的步骤 id，对应状态面板的行）。</summary>
public sealed record OrchestratorStepOutcome(
    string Id, string Label, string Duty, string Status, string? SkippedReason, string? LastError);

/// <summary>复核门结算。<c>Cancelled</c> 表示复核回合被用户细调打断，可重建材料后再复核。</summary>
public sealed record OrchestratorReviewOutcome(bool Available, string? Reply, string? Error, bool Cancelled = false);

/// <summary>
/// 一条可采纳的真实用户回合：<paramref name="Text"/> 是这一回合的<b>助手交付</b>（agentText），
/// 细调合并进主任务结果的是它；<paramref name="Prompt"/> 才是用户原话（仅用于日志 / 诊断）。
/// </summary>
public sealed record OrchestratorUserTurn(int Seq, string Text, bool Ok, string? StopReason, string? Prompt = null);

/// <summary>状态面板的一行：主任务与每个次要任务。</summary>
public sealed record OrchestratorStatusStep(
    string Id,
    string Title,
    string Assignee,
    bool Primary,
    string Status,
    string? Reason = null)
{
    public bool IsDone => Status is "done";
    public bool IsFailed => Status is "error";
    public bool IsSkipped => Status is "skipped";
    public bool IsCancelled => Status is "cancelled";
    public bool IsRunning => Status is "running";
    public bool IsPending => Status == "pending";
}

/// <summary>一次编排 run 的对外快照（单一实时状态：Goal/Plan 面板只保留最新一份）。</summary>
public sealed record OrchestratorRunState(
    string PlanId,
    string Goal,
    string OriginText,
    OrchestratorStatus Status,
    string Detail,
    string? PrimaryText,
    string? Verdict,
    DateTimeOffset StartedAt,
    IReadOnlyList<OrchestratorStatusStep> Steps,
    int RevisionCount)
{
    public bool Active => Status is OrchestratorStatus.Planning or OrchestratorStatus.Running or OrchestratorStatus.Reviewing;

    public string Title => Status switch
    {
        OrchestratorStatus.Planning => "Orchestration · Planning",
        OrchestratorStatus.Running => "Orchestration · Running (dual channel)",
        OrchestratorStatus.Reviewing => "Orchestration · Reviewing",
        OrchestratorStatus.Done => "Orchestration · Done",
        OrchestratorStatus.ReviewFailed => "Orchestration · Review failed",
        OrchestratorStatus.Rejected => "Orchestration · Plan rejected",
        OrchestratorStatus.Cancelled => "Orchestration · Cancelled",
        _ => "Orchestration · Failed",
    };

    public int DoneCount => Steps.Count(s => s.IsDone || s.IsFailed || s.IsSkipped || s.IsCancelled);

    public int TotalCount => Steps.Count;

    /// <summary>折叠 pill / 面板头部的进度文本（完成数 / 总数）。</summary>
    public string ProgressText => TotalCount == 0 ? "" : $"{DoneCount}/{TotalCount}";

    public bool ShowSpinner => Active;
}

/// <summary>编排服务需要的宿主端口（UI 线程由调用方封送，服务本身只做编排）。</summary>
public sealed class OrchestratorPorts
{
    /// <summary>主任务回合：宿主直接在主会话发一条真实回合。</summary>
    public required Func<string, CancellationToken, Task<OrchestratorPrimaryOutcome>> RunPrimaryAsync { get; init; }

    /// <summary>
    /// 次要任务通道：宿主建 workflow 槽、写脚本并运行；runTimeoutMs=0 表示本次不限时。
    /// 第三个参数是运行中的进度快照回调（每 400ms 一次，用于把 worker 终态及时推到面板）。
    /// </summary>
    public required Func<string, string, int, CancellationToken, Action<JsonObject>?, Task<OrchestratorWorkflowOutcome>> RunWorkflowAsync { get; init; }

    /// <summary>复核门：宿主派发 reviewer 并返回原文（解析与机械门在本服务里）。</summary>
    public required Func<string, CancellationToken, Task<OrchestratorReviewOutcome>> RunReviewAsync { get; init; }

    /// <summary>
    /// 把一条宿主消息注入主会话（通过通知 / 返工要求）。
    /// 用于复核 FAIL 的修复回合：这是一次真实的宿主回合，不是完成通知。
    /// </summary>
    public required Func<string, Task> InjectPrimaryAsync { get; init; }

    /// <summary>
    /// 编排完成通知：只落系统行 / 日志，不再向 agent 发一个真实回合
    /// （对齐 ChatACP 编排的 <c>notifyPrimary:false</c>）。
    /// </summary>
    public required Func<string, Task> NotifyPrimaryAsync { get; init; }

    /// <summary>开启计划 Goal（写会话 Goal 面板）；返回是否真的武装了复核回路。可经 UI 调度器异步封送。</summary>
    public required Func<string, Task<bool>> SetGoal { get; init; }

    /// <summary>
    /// <c>workers.orchestrator.goalFromPlan</c>：false 时 FAIL 不开启 Goal，只注入一次修复要求。
    /// 缺省视为允许（与 ChatACP 的默认 true 一致）。
    /// </summary>
    public Func<bool>? GoalAllowed { get; init; }

    /// <summary>清除编排前的旧 Goal。</summary>
    public required Action ClearGoal { get; init; }

    /// <summary>取消在途主任务回合（用户细调：取消后由普通用户回合接续）。</summary>
    public required Func<Task> CancelPrimaryAsync { get; init; }

    /// <summary>取消在途复核回合（用户细调：采纳新回合后重建材料再复核）。</summary>
    public required Func<Task> CancelReviewAsync { get; init; }

    /// <summary>
    /// <c>workers.orchestrator.keepPlans</c>：计划快照保留份数（含当前这轮）。
    /// 只清理 <c>~/.chatacp/orchestrator/op-*</c> 这类本应用生成的计划目录。
    /// </summary>
    public Func<int>? KeepPlans { get; init; }

    /// <summary>当前真实用户回合序号（细调采纳的基线）。</summary>
    public required Func<int> CurrentUserTurnSeq { get; init; }

    /// <summary>等待序号大于 <c>afterSeq</c> 的真实用户回合结束；超时返回 null。</summary>
    public required Func<int, int, Task<OrchestratorUserTurn?>> WaitForUserTurnAsync { get; init; }

    /// <summary>界面更新（由宿主 Post 到 UI 线程）。</summary>
    public required Action<Action> Post { get; init; }

    public Action<string, string>? Log { get; init; }
}

/// <summary>
/// 任务编排（ChatACP <c>orchestratorService</c> 的双通道等价实现）：
/// 主任务由 Primary 在主会话执行；次要任务交给 Rhai 脚本；两条通道同时启动、独立失败；
/// 双方都成功后才进复核门，PASS 只通知，FAIL 开 Goal 并注入修复要求。
/// <para>
/// 编排运行 / 复核期间的用户发送是<b>细调</b>（2026-11-26）：取消在途通道回合，采纳下一用户回合
/// 并合并主任务结果，验收目标不变。规划期的发送仍按接管处理（由宿主取消规划）。
/// </para>
/// </summary>
public sealed class OrchestratorService
{
    /// <summary>细调采纳的轮数上限（防止用户连续发言把同一次编排拖成无限回合）。</summary>
    private const int MaxPlanRevisions = 4;

    /// <summary>等待一次细调用户回合完成的预算。</summary>
    private const int RevisionTurnTimeoutMs = 900_000;

    /// <summary>合并后的主任务结果上限（保留最新部分）。</summary>
    private const int PrimaryTextMaxChars = 24_000;

    /// <summary>复核被细调打断后最多重发几次复核。</summary>
    private const int MaxReviewRevisions = 2;

    private readonly OrchestratorPorts _ports;
    private readonly string _cwd;
    private readonly object _gate = new();
    private RunRuntime? _run;
    private OrchestratorRunState? _state;

    public OrchestratorService(OrchestratorPorts ports, string cwd)
    {
        _ports = ports;
        _cwd = cwd;
    }

    public event Action<OrchestratorRunState>? Changed;

    public OrchestratorRunState? State
    {
        get { lock (_gate) return _state; }
    }

    public bool Active => State?.Active == true;

    /// <summary>开始一次编排：写入计划快照后立即返回，两条通道在后台推进。</summary>
    public OrchestratorRunState Start(OrchestratorCompiledPlan plan, string originText, string? sessionContext = null)
    {
        if (plan.Simple) throw new InvalidOperationException("simple plans must use the normal send path");
        var planId = "op-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                     Guid.NewGuid().ToString("n")[..4];
        var runtime = new RunRuntime(plan, originText, planId)
        {
            SessionContext = string.IsNullOrWhiteSpace(sessionContext) ? null : sessionContext.Trim(),
            LastUserTurnSeq = _ports.CurrentUserTurnSeq(),
            Steps = BuildSteps(plan),
        };
        OrchestratorRunState state;
        lock (_gate)
        {
            _run?.Cts?.Cancel();
            _run = runtime;
            runtime.Cts = new CancellationTokenSource();
            state = Snapshot(runtime);
            _state = state;
        }
        PersistPlan(runtime);
        PrunePlans(planId);
        Push(state);
        _ = Task.Run(() => ExecuteAsync(runtime));
        return state;
    }

    /// <summary>用户 Stop / 接管：取消派发并停 workflow；迟到的通道结果不再覆盖状态。</summary>
    public void Stop(string reason = "STOPPED")
    {
        RunRuntime? run;
        CancellationTokenSource? cts;
        OrchestratorRunState? state;
        lock (_gate)
        {
            run = _run;
            if (run is null || !IsActive(run.Status)) return;
            cts = run.Cts;
            run.Cts = null;
            run.Status = OrchestratorStatus.Cancelled;
            run.Detail = reason;
            for (var i = 0; i < run.Steps.Count; i++)
            {
                if (run.Steps[i].Status is "pending" or "running")
                    run.Steps[i] = run.Steps[i] with { Status = "cancelled", Reason = reason };
            }
            _state = Snapshot(run);
            state = _state;
        }
        try { cts?.Cancel(); } catch (Exception) { /* 已释放 */ }
        if (state is not null) Push(state);
        _ = _ports.CancelPrimaryAsync();
        _ = _ports.CancelReviewAsync();
        _ports.Log?.Invoke("编排已停止：" + reason, "orchestrator");
    }

    /// <summary>
    /// 普通用户发送到达。活动 run 的 running / reviewing 阶段按<b>细调</b>处理：
    /// 取消在途通道回合并记录用户补充，返回 true（调用方继续把这条消息当普通回合发出）。
    /// 规划期与终态返回 false，由宿主按原语义接管 / 忽略。
    /// </summary>
    public bool OnUserSend(string text)
    {
        RunRuntime? run;
        lock (_gate) run = _run;
        if (run is null) return false;
        if (run.Status is not (OrchestratorStatus.Running or OrchestratorStatus.Reviewing)) return false;

        var words = (text ?? "").Trim();
        lock (_gate)
        {
            run.RevisionSeq++;
            if (words.Length > 0)
            {
                run.RevisionTexts.Add(Clamp(words, 4_000));
                if (run.RevisionTexts.Count > 8)
                    run.RevisionTexts.RemoveRange(0, run.RevisionTexts.Count - 8);
            }
            _state = Snapshot(run);
        }
        _ports.Log?.Invoke($"编排细调 #{run.RevisionSeq}（验收目标不变）：{Clamp(words, 80)}", "orchestrator");
        _ = _ports.CancelPrimaryAsync();
        _ = _ports.CancelReviewAsync();
        Push(_state ?? Snapshot(run));
        return true;
    }

    private async Task ExecuteAsync(RunRuntime run)
    {
        // 捕获本次 run 的 CTS：Stop / 新编排会把 run.Cts 置空或替换，finally 里再读就漏了释放。
        var cts = run.Cts!;
        var ct = cts.Token;
        try
        {
            // 两条通道同时启动；任一通道失败只记该通道，不取消另一条。
            var workflowTask = SafeWorkflowAsync(run, ct);
            var primaryTask = SafePrimaryAsync(run, ct);
            await Task.WhenAll(workflowTask, primaryTask).ConfigureAwait(false);

            // 用户细调可能在两条通道都结算之后才到达：复核前统一采纳一次。
            var primary = await primaryTask.ConfigureAwait(false);
            var workflow = await workflowTask.ConfigureAwait(false);

            // 用户接管 / 已停止：迟到状态不得覆盖。
            if (!IsCurrent(run) || ct.IsCancellationRequested) return;

            // 主任务被细调取消不算通道失败：先采纳新回合，再判定通道结果。
            if (run.RevisionSeq > run.RevisionApplied)
            {
                primary = await AdoptPendingRevisionsAsync(run, primary, ct).ConfigureAwait(false);
                if (!IsCurrent(run) || ct.IsCancellationRequested) return;
            }

            if (!primary.Ok || !workflow.Ok)
            {
                var errorDetail = string.Join("; ", new[]
                {
                    primary.Ok ? null : "Primary: " + (primary.Error ?? (primary.Cancelled ? "cancelled" : "failed")),
                    workflow.Ok ? null : "Secondary: " + (workflow.Error ?? workflow.Status),
                }.Where(s => s is not null));
                Update(run, OrchestratorStatus.Error, errorDetail, primary.Text, null);
                return;
            }

            Update(run, OrchestratorStatus.Reviewing, "Both channels finished; the reviewer is reviewing", primary.Text, null);
            string material;
            try
            {
                material = WriteReviewMaterial(run, primary, workflow);
            }
            catch (Exception ex)
            {
                Update(run, OrchestratorStatus.Done, "Failed to write the review material; finishing degraded: " + ex.Message, primary.Text, null);
                return;
            }

            var (review, verdict) = await ReviewWithRevisionsAsync(run, primary, workflow, material, ct)
                .ConfigureAwait(false);
            if (!IsCurrent(run) || ct.IsCancellationRequested) return;

            if (!review.Available)
            {
                var why = review.Error ?? "no reviewer available";
                // 复核被取消（且未等到替换回合）与「降级完成」是两种结算：
                // 取消是终态 cancelled，不能伪装成 Done（审计 D-17）。
                if (review.Cancelled)
                {
                    Update(run, OrchestratorStatus.Cancelled,
                        "Review cancelled: the review turn was cancelled before producing a verdict (Goal unchanged)", primary.Text, null);
                    await NotifyAsync("Orchestration cancelled (review turn cancelled, no verdict)").ConfigureAwait(false);
                    return;
                }
                Update(run, OrchestratorStatus.Done,
                    $"Review degraded: {why} (Goal unchanged)", primary.Text, null);
                await NotifyAsync("Orchestration finished (review degraded): " + why).ConfigureAwait(false);
                return;
            }

            if (verdict is null)
            {
                Update(run, OrchestratorStatus.Done,
                    "Review degraded: the reviewer returned no parsable acceptance JSON (Goal unchanged)", primary.Text, null);
                await NotifyAsync("Orchestration finished (review degraded: acceptance JSON unparsable)").ConfigureAwait(false);
                return;
            }

            var rejection = ReviewLoopService.PassRejection(verdict);
            if (rejection is not null)
            {
                verdict = verdict with
                {
                    Verdict = "FAIL",
                    Summary = $"PASS rejected by the mechanical gate: {rejection}",
                    Degraded = true,
                };
            }

            if (string.Equals(verdict.Verdict, "PASS", StringComparison.Ordinal))
            {
                Update(run, OrchestratorStatus.Done,
                    "Review passed: " + (verdict.Summary ?? "no summary"), primary.Text, "PASS");
                await NotifyAsync("Orchestration review passed: " + (verdict.Summary ?? "no summary")).ConfigureAwait(false);
                return;
            }

            // FAIL：先开 Goal，再注入修复要求（顺序固定）；detail 记录实际结果。
            var advice = WriteAdvice(run, verdict);
            var allowed = true;
            try { allowed = _ports.GoalAllowed?.Invoke() ?? true; }
            catch (Exception ex) { _ports.Log?.Invoke("编排读取 goalFromPlan 失败：" + ex.Message, "orchestrator"); }
            var goalArmed = false;
            if (allowed)
            {
                try { goalArmed = await _ports.SetGoal(run.Plan.Goal).ConfigureAwait(false); }
                catch (Exception ex) { _ports.Log?.Invoke("编排 Goal 开启失败：" + ex.Message, "orchestrator"); }
            }
            var detail = !allowed
                ? "Review failed: a repair request was injected (goalFromPlan=false, Goal not armed)"
                : goalArmed
                    ? "Review failed: this plan's Goal was armed and a repair request injected"
                    : "Review failed: a repair request was injected (Goal not armed; see logs)";
            Update(run, OrchestratorStatus.ReviewFailed, detail + "; advice file: " + advice, primary.Text, "FAIL");
            await InjectRepairAsync(
                "【编排复核未通过】请按复核意见核实并修复，完成后继续说明结果。意见文件：" + advice +
                "\n验收目标：\n" + run.Plan.Goal).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stop / 细调取消：状态已由对应入口写入。
        }
        catch (Exception ex)
        {
            if (IsCurrent(run)) Update(run, OrchestratorStatus.Error, "Orchestration error: " + ex.Message, null, null);
        }
        finally
        {
            // 每次 run 结束都释放自己的 CTS（Cancel 不等于释放）；被新编排替换时同样生效（审计 D-07）。
            try { cts.Dispose(); } catch (Exception) { /* 已释放 */ }
        }
    }

    /// <summary>复核门：被细调打断时采纳新回合、重建材料并再复核（上限两次）。</summary>
    private async Task<(OrchestratorReviewOutcome Review, ReviewVerdict? Verdict)> ReviewWithRevisionsAsync(
        RunRuntime run, OrchestratorPrimaryOutcome primary, OrchestratorWorkflowOutcome workflow,
        string material, CancellationToken ct)
    {
        var reviewedSeq = run.RevisionSeq;
        var review = await RunReviewSafeAsync(run, material, ct).ConfigureAwait(false);
        var verdict = review.Available ? ReviewLoopService.ParseVerdict(review.Reply ?? "") : null;
        var rounds = 0;
        while (review.Cancelled && run.RevisionSeq > reviewedSeq && rounds < MaxReviewRevisions)
        {
            rounds++;
            if (!IsCurrent(run) || ct.IsCancellationRequested) return (review, verdict);
            primary = await AdoptPendingRevisionsAsync(run, primary, ct).ConfigureAwait(false);
            reviewedSeq = run.RevisionSeq;
            if (!IsCurrent(run) || ct.IsCancellationRequested) return (review, verdict);
            Update(run, OrchestratorStatus.Reviewing, "Review interrupted by a user revision; rebuilding the material from the new turn", primary.Text, null);
            material = WriteReviewMaterial(run, primary, workflow);
            review = await RunReviewSafeAsync(run, material, ct).ConfigureAwait(false);
            verdict = review.Available ? ReviewLoopService.ParseVerdict(review.Reply ?? "") : null;
        }
        return (review, verdict);
    }

    private async Task<OrchestratorReviewOutcome> RunReviewSafeAsync(
        RunRuntime run, string material, CancellationToken ct)
    {
        try
        {
            return await _ports.RunReviewAsync(material, ct).ConfigureAwait(false)
                   ?? new OrchestratorReviewOutcome(false, null, "review returned no result");
        }
        catch (OperationCanceledException)
        {
            return new OrchestratorReviewOutcome(false, null, "review cancelled", true);
        }
        catch (Exception ex)
        {
            return new OrchestratorReviewOutcome(false, null, ex.Message);
        }
    }

    private async Task<OrchestratorPrimaryOutcome> SafePrimaryAsync(RunRuntime run, CancellationToken ct)
    {
        OrchestratorPrimaryOutcome outcome;
        try
        {
            outcome = await _ports.RunPrimaryAsync(run.PrimaryTurnText, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            outcome = new OrchestratorPrimaryOutcome(false, null, "primary task cancelled", true);
        }
        catch (Exception ex)
        {
            _ports.Log?.Invoke("编排主任务通道失败：" + ex.Message, "orchestrator");
            outcome = new OrchestratorPrimaryOutcome(false, null, ex.Message, false);
        }
        if (!IsCurrent(run)) return outcome;

        // 主任务结算立即发布（2026-11-26）：workflow 通道可能还要跑很久，
        // 面板的主任务行必须马上落到完成 / 失败，而不是等两条通道一起结算。
        SetStep(run, "primary", outcome.Ok ? "done" : (outcome.Cancelled ? "running" : "error"),
            outcome.Ok ? null : outcome.Error);
        if (run.RevisionSeq > run.RevisionApplied)
            outcome = await AdoptPendingRevisionsAsync(run, outcome, ct).ConfigureAwait(false);
        if (!IsCurrent(run)) return outcome;

        SetStep(run, "primary", outcome.Ok ? "done" : (outcome.Cancelled ? "cancelled" : "error"),
            outcome.Ok ? null : outcome.Error);
        lock (_gate)
        {
            run.PrimaryText = outcome.Text;
            if (!outcome.Ok && !outcome.Cancelled) run.Detail = "Primary task failed; waiting for the secondary task";
            else if (outcome.Ok) run.Detail = "Primary task finished; waiting for the secondary task";
        }
        PublishCurrent(run);
        return outcome;
    }

    /// <summary>
    /// 把运行 / 复核期间的用户细调回合并入主任务结果（2026-11-26）。
    /// 用户发送取消在途回合后继续为普通回合；这里是编排侧的采纳：合并文本、推进步骤、
    /// 不改验收目标（<c>run.Plan.Goal</c> 与复核材料的「验收目标」保持原样）。
    /// </summary>
    private async Task<OrchestratorPrimaryOutcome> AdoptPendingRevisionsAsync(
        RunRuntime run, OrchestratorPrimaryOutcome baseOutcome, CancellationToken ct)
    {
        var ok = baseOutcome.Ok;
        var text = run.PrimaryText ?? baseOutcome.Text ?? "";
        var error = baseOutcome.Error;
        var cancelled = baseOutcome.Cancelled;
        var seq = run.LastUserTurnSeq;
        var guard = 0;
        while (IsCurrent(run) && !ct.IsCancellationRequested &&
               run.RevisionSeq > run.RevisionApplied && guard < MaxPlanRevisions)
        {
            guard++;
            var target = run.RevisionSeq;
            OrchestratorUserTurn? turn;
            try
            {
                turn = await _ports.WaitForUserTurnAsync(seq, RevisionTurnTimeoutMs).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            if (turn is null) break;

            if (turn.Ok)
            {
                ok = true;
                cancelled = false;
                error = null;
                // 合并的是这一回合的助手交付（ChatACP turn.agentText），不是用户那句补充指令。
                text = MergePrimaryText(text, turn.Text);
                lock (_gate) run.PrimaryText = text;
                _ports.Log?.Invoke(
                    $"编排已采纳用户补充 #{target}（验收目标不变）：{Clamp(turn.Prompt ?? "", 80)}", "orchestrator");
            }
            else
            {
                cancelled = string.Equals(turn.StopReason, "cancelled", StringComparison.OrdinalIgnoreCase)
                            || (turn.StopReason ?? "").Contains("cancel", StringComparison.OrdinalIgnoreCase);
                error = turn.StopReason ?? "PRIMARY_TURN_FAILED";
                _ports.Log?.Invoke($"编排细调回合 #{target} 未成功：{turn.StopReason ?? "unknown"}", "orchestrator");
            }

            lock (_gate)
            {
                run.RevisionApplied = target;
                run.LastUserTurnSeq = turn.Seq;
            }
            seq = turn.Seq;
            SetStep(run, "primary", ok ? "done" : "running", ok ? null : error);
            PublishCurrent(run);
        }
        return ok
            ? new OrchestratorPrimaryOutcome(true, text, null, false)
            : new OrchestratorPrimaryOutcome(false, text, error, cancelled);
    }

    private async Task<OrchestratorWorkflowOutcome> SafeWorkflowAsync(RunRuntime run, CancellationToken ct)
    {
        try
        {
            var script = OrchestratorPlanCompiler.CompilePlanToRhai(
                run.Plan, run.PlanId, run.OriginText, run.SessionContext);
            // 本次编排不限时（0）：只覆盖这一 run，不改用户的全局 workflow 超时。
            var outcome = await _ports.RunWorkflowAsync(
                script, "orchestrator-" + run.PlanId, 0, ct, snapshot => ApplyWorkflowProgress(run, snapshot))
                .ConfigureAwait(false);
            if (IsCurrent(run)) ApplyWorkflowOutcome(run, outcome);
            return outcome;
        }
        catch (OperationCanceledException)
        {
            return new OrchestratorWorkflowOutcome(false, "cancelled", null, "secondary task cancelled");
        }
        catch (Exception ex)
        {
            _ports.Log?.Invoke("编排次要任务通道失败：" + ex.Message, "orchestrator");
            return new OrchestratorWorkflowOutcome(false, "error", null, ex.Message);
        }
    }

    /// <summary>运行中进度：按 label 把 worker 步骤状态映射到面板行。</summary>
    private void ApplyWorkflowProgress(RunRuntime run, JsonObject snapshot)
    {
        if (!IsCurrent(run)) return;
        var outcome = OrchestratorWorkflowOutcome.FromRun(snapshot);
        if (outcome.Steps is not { Count: > 0 }) return;
        var changed = false;
        lock (_gate)
        {
            foreach (var step in outcome.Steps)
            {
                var id = string.IsNullOrWhiteSpace(step.Label) ? step.Id : step.Label;
                changed |= ApplyStepStatus(run, id, step.Status switch
                {
                    "waiting" => "running",
                    "pending" => "pending",
                    "done" => "done",
                    "error" => "error",
                    "skipped" => "skipped",
                    _ => "running",
                }, step.LastError ?? step.SkippedReason);
            }
            if (changed) _state = Snapshot(run);
        }
        if (changed) Push(_state ?? Snapshot(run));
    }

    /// <summary>通道最终结算：把尚未映射到的步骤按运行态补齐。</summary>
    private void ApplyWorkflowOutcome(RunRuntime run, OrchestratorWorkflowOutcome outcome)
    {
        lock (_gate)
        {
            foreach (var step in outcome.Steps ?? [])
            {
                var id = string.IsNullOrWhiteSpace(step.Label) ? step.Id : step.Label;
                ApplyStepStatus(run, id, step.Status switch
                {
                    "done" => "done",
                    "error" => "error",
                    "skipped" => "skipped",
                    _ => "error",
                }, step.LastError ?? step.SkippedReason);
            }
            _state = Snapshot(run);
        }
        Push(_state ?? Snapshot(run));
    }

    private async Task NotifyAsync(string text)
    {
        try { await _ports.NotifyPrimaryAsync(text).ConfigureAwait(false); }
        catch (Exception ex) { _ports.Log?.Invoke("编排通知写入失败：" + ex.Message, "orchestrator"); }
    }

    /// <summary>复核 FAIL 的修复要求必须真的发起一个宿主回合，否则「FAIL → 修复 → 再送审」是断的。</summary>
    private async Task InjectRepairAsync(string text)
    {
        try { await _ports.InjectPrimaryAsync(text).ConfigureAwait(false); }
        catch (Exception ex) { _ports.Log?.Invoke("编排修复回合注入失败：" + ex.Message, "orchestrator"); }
    }

    private string PlanDir(RunRuntime run) => Path.Combine(_cwd, ".vscode", ".wci", "orchestrator", run.PlanId);

    /// <summary>
    /// 计划快照保留（<c>workers.orchestrator.keepPlans</c>，ChatACP 默认 20）：
    /// 只清理 <c>&lt;Home&gt;/orchestrator/op-*</c> 下本应用生成的旧计划目录，当前这轮不计入。
    /// 清理失败只记日志：保留历史不影响编排本身。
    /// </summary>
    private void PrunePlans(string currentPlanId)
    {
        int keep;
        try { keep = _ports.KeepPlans?.Invoke() ?? OrchestratorPolicy.DefaultKeepPlans; }
        catch (Exception ex) { _ports.Log?.Invoke("编排读取 keepPlans 失败：" + ex.Message, "orchestrator"); return; }
        if (keep <= 0) return;
        var root = Path.Combine(_cwd, ".vscode", ".wci", "orchestrator");
        try
        {
            if (!WorkspaceStore.DirectoryExists(root)) return;
            var old = WorkspaceStore.ListEntries(root)
                .Where(entry => entry.IsDir && entry.Name.StartsWith("op-", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(entry.Name, currentPlanId, StringComparison.Ordinal))
                .OrderByDescending(entry => entry.LastWriteUtcTicks)
                .ToList();
            // 当前计划占一份：旧计划只留 keep-1 份。
            var surplus = old.Count - Math.Max(0, keep - 1);
            if (surplus <= 0) return;
            foreach (var dir in old.Skip(Math.Max(0, keep - 1))) WorkspaceStore.Delete(dir.FullPath);
            _ports.Log?.Invoke($"编排计划保留 {keep} 份（含本轮），已清理 {surplus} 份旧计划", "orchestrator");
        }
        catch (Exception ex)
        {
            _ports.Log?.Invoke("编排旧计划清理失败：" + ex.Message, "orchestrator");
        }
    }

    private void PersistPlan(RunRuntime run)
    {
        try
        {
            var dir = PlanDir(run);
            WorkspaceStore.CreateDirectory(dir);
            var planJson = new JsonObject
            {
                ["planId"] = run.PlanId,
                ["goal"] = run.Plan.Goal,
                ["originText"] = run.OriginText,
                ["primary"] = new JsonObject
                {
                    ["title"] = run.Plan.Primary?.Title,
                    ["prompt"] = run.Plan.Primary?.Prompt,
                    ["writes"] = ToArray(run.Plan.Primary?.Writes ?? []),
                },
                ["design"] = StepJson(run.Plan.Design),
                ["steps"] = new JsonArray([.. run.Plan.Steps.Select(s => (JsonNode?)StepJson(s))]),
                ["waves"] = new JsonArray([.. run.Plan.Waves.Select(w =>
                    (JsonNode?)new JsonArray([.. w.Select(id => (JsonNode?)JsonValue.Create(id))]))]),
            };
            WorkspaceStore.WriteAllText(Path.Combine(dir, "plan.json"),
                planJson.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _ports.Log?.Invoke("编排计划快照写入失败：" + ex.Message, "orchestrator");
        }
    }

    private static JsonObject StepJson(OrchestratorPlanStep? step) => step is null
        ? new JsonObject()
        : new JsonObject
        {
            ["id"] = step.Id,
            ["title"] = step.Title,
            ["assignee"] = step.Assignee,
            ["dependsOn"] = ToArray(step.DependsOn),
            ["writes"] = ToArray(step.Writes),
        };

    private static JsonArray ToArray(IReadOnlyList<string> values) =>
        new([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);

    /// <summary>复核材料：用户原话 + 验收目标 + 会话上下文 + 用户补充 + 主任务结果 + 次要任务。</summary>
    private string WriteReviewMaterial(RunRuntime run, OrchestratorPrimaryOutcome primary,
        OrchestratorWorkflowOutcome workflow)
    {
        var dir = PlanDir(run);
        WorkspaceStore.CreateDirectory(dir);
        var primaryPath = Path.Combine(dir, "primary-result.md");
        var primaryText = primary.Text ?? "";
        WorkspaceStore.WriteAllText(primaryPath, primaryText);

        var sb = new StringBuilder();
        sb.AppendLine("# 复核材料 · " + run.PlanId).AppendLine();
        sb.AppendLine("## 用户原话").AppendLine(run.OriginText.Trim()).AppendLine();
        sb.AppendLine("## 验收目标").AppendLine(run.Plan.Goal.Trim()).AppendLine();
        if (!string.IsNullOrWhiteSpace(run.SessionContext))
        {
            sb.AppendLine(OrchestratorSessionDigest.Block(run.SessionContext)).AppendLine();
        }
        if (run.RevisionTexts.Count > 0)
        {
            sb.AppendLine("## 执行中的用户补充（逐字，仅作执行上下文；验收目标不变）");
            for (var i = 0; i < run.RevisionTexts.Count; i++)
                sb.AppendLine($"{i + 1}. {run.RevisionTexts[i]}");
            sb.AppendLine();
        }
        sb.AppendLine("## 主任务（Primary 执行）");
        sb.AppendLine("- 标题：" + run.Plan.Primary?.Title);
        sb.AppendLine("- 声明写入：" + string.Join(", ", run.Plan.Primary?.Writes ?? []));
        sb.AppendLine("- 完整回复：" + primaryPath);
        sb.AppendLine();
        sb.AppendLine("### 主任务最终回复（节选）");
        sb.AppendLine(primaryText.Length > 0
            ? Excerpt(primaryText, 12000)
            : "（主任务回合无文本回复，只写了文件；按工作区产物核对）");
        sb.AppendLine();
        sb.AppendLine("## 次要任务（Rhai 脚本）");
        sb.AppendLine("- 运行状态：" + workflow.Status);
        if (!string.IsNullOrWhiteSpace(workflow.ReportPath))
            sb.AppendLine("- 完整产物：" + workflow.ReportPath);
        if (workflow.Steps is { Count: > 0 })
        {
            foreach (var step in workflow.Steps)
            {
                sb.Append("- ").Append(string.IsNullOrWhiteSpace(step.Label) ? step.Id : step.Label)
                  .Append("（").Append(step.Duty).Append(" · ")
                  .Append(step.Status).Append('）');
                if (!string.IsNullOrWhiteSpace(step.SkippedReason)) sb.Append(" 跳过：").Append(step.SkippedReason);
                if (!string.IsNullOrWhiteSpace(step.LastError)) sb.Append(" 错误：").Append(step.LastError);
                sb.AppendLine();
            }
        }
        sb.AppendLine();
        sb.AppendLine("## 方案路径（designer · design）");
        sb.AppendLine("- 由宿主合成，覆盖主任务与全部次要任务；产物见 workflow 报告");
        sb.AppendLine();
        sb.AppendLine("## 复核要求");
        sb.AppendLine("1. 逐条对照「验收目标」，核对主任务与每个次要任务的真实产物（可读文件、跑命令）。");
        sb.AppendLine("2. reviewer 依据用户原话、验收目标与真实交付自主判断；designer 方案仅参考。");
        sb.AppendLine("3. PASS 必须附完整 requirementCheck（每项 met=true 且有证据），p0/p1 为空。");
        sb.AppendLine("4. 最后只输出一个 JSON 对象（字段：verdict / summary / requirementCheck / p0 / p1 / p2）。");

        var path = Path.Combine(dir, "review-input.md");
        WorkspaceStore.WriteAllText(path, sb.ToString());
        return path;
    }

    private string WriteAdvice(RunRuntime run, ReviewVerdict verdict)
    {
        var dir = PlanDir(run);
        WorkspaceStore.CreateDirectory(dir);
        var sb = new StringBuilder();
        sb.AppendLine("# 复核意见 · " + run.PlanId).AppendLine();
        sb.AppendLine("- verdict: " + verdict.Verdict);
        if (!string.IsNullOrWhiteSpace(verdict.Summary)) sb.AppendLine("- summary: " + verdict.Summary);
        if (verdict.Degraded) sb.AppendLine("- degraded: true（回复缺规范 JSON 或 PASS 被机械门拒收）");
        sb.AppendLine();
        if (verdict.Requirements.Count > 0)
        {
            sb.AppendLine("## 逐条验收").AppendLine();
            foreach (var item in verdict.Requirements)
            {
                sb.Append("- [").Append(item.Met ? 'x' : ' ').Append("] ").Append(item.Item);
                if (!string.IsNullOrWhiteSpace(item.Source)) sb.Append("（").Append(item.Source).Append('）');
                if (!string.IsNullOrWhiteSpace(item.Evidence)) sb.Append(" — ").Append(item.Evidence);
                sb.AppendLine();
            }
            sb.AppendLine();
        }
        AppendList(sb, "P0", verdict.P0);
        AppendList(sb, "P1", verdict.P1);
        AppendList(sb, "P2", verdict.P2);
        sb.AppendLine("## reviewer 原文").AppendLine().AppendLine(verdict.Raw);
        var path = Path.Combine(dir, "review-advice.md");
        WorkspaceStore.WriteAllText(path, sb.ToString());
        return path;
    }

    private static void AppendList(StringBuilder sb, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        sb.AppendLine("## " + title).AppendLine();
        foreach (var item in items) sb.AppendLine("- " + item);
        sb.AppendLine();
    }

    /// <summary>头 60% + 尾 40% 的节选（评审输入预算）。</summary>
    internal static string Excerpt(string text, int max)
    {
        if (text.Length <= max) return text;
        var head = (int)(max * 0.6);
        var tail = max - head;
        return text[..head] + $"\n…（原文 {text.Length} 字符，中段省略）\n" + text[^tail..];
    }

    /// <summary>拼接细调回合，保证最新部分留在预算内。</summary>
    internal static string MergePrimaryText(string previous, string next)
    {
        var a = (previous ?? "").Trim();
        var b = (next ?? "").Trim();
        if (b.Length == 0) return a;
        if (a.Length == 0) return b;
        var merged = a + "\n\n---\n\n" + b;
        return merged.Length <= PrimaryTextMaxChars ? merged : merged[^PrimaryTextMaxChars..];
    }

    private static string Clamp(string text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }

    private static List<OrchestratorStatusStep> BuildSteps(OrchestratorCompiledPlan plan)
    {
        var steps = new List<OrchestratorStatusStep>();
        if (plan.Primary is { } primary)
            steps.Add(new OrchestratorStatusStep("primary", primary.Title, "primary", true, "running"));
        if (plan.Design is { } design)
            steps.Add(new OrchestratorStatusStep(design.Id, design.Title, design.Assignee, false, "pending"));
        foreach (var step in plan.Steps)
            steps.Add(new OrchestratorStatusStep(step.Id, step.Title, step.Assignee, false, "pending"));
        return steps;
    }

    private bool IsCurrent(RunRuntime run)
    {
        lock (_gate) return ReferenceEquals(_run, run);
    }

    private static bool IsActive(OrchestratorStatus status) =>
        status is OrchestratorStatus.Planning or OrchestratorStatus.Running or OrchestratorStatus.Reviewing;

    private void SetStep(RunRuntime run, string id, string status, string? reason = null)
    {
        lock (_gate)
        {
            if (ApplyStepStatus(run, id, status, reason)) _state = Snapshot(run);
        }
    }

    private static bool ApplyStepStatus(RunRuntime run, string id, string status, string? reason)
    {
        for (var i = 0; i < run.Steps.Count; i++)
        {
            var step = run.Steps[i];
            if (!string.Equals(step.Id, id, StringComparison.Ordinal)) continue;
            if (step.Status == status && string.Equals(step.Reason ?? "", reason ?? "", StringComparison.Ordinal))
                return false;
            run.Steps[i] = step with { Status = status, Reason = reason };
            return true;
        }
        return false;
    }

    private void PublishCurrent(RunRuntime run)
    {
        OrchestratorRunState? state;
        lock (_gate)
        {
            if (!ReferenceEquals(_run, run)) return;
            state = _state = Snapshot(run);
        }
        Push(state);
    }

    private void Update(RunRuntime run, OrchestratorStatus status, string detail,
        string? primaryText, string? verdict)
    {
        OrchestratorRunState? state;
        lock (_gate)
        {
            if (!ReferenceEquals(_run, run)) return;
            run.Status = status;
            run.Detail = detail;
            run.PrimaryText = primaryText;
            run.Verdict = verdict;
            // 终态：未结算的步骤一起落终态，进度条不会停在 running。
            if (!IsActive(status))
            {
                for (var i = 0; i < run.Steps.Count; i++)
                {
                    if (run.Steps[i].Status is "pending")
                        run.Steps[i] = run.Steps[i] with { Status = "skipped", Reason = "Orchestration finished" };
                }
            }
            state = _state = Snapshot(run);
        }
        Push(state);
        _ports.Log?.Invoke($"编排 {status}：{detail}", "orchestrator");
    }

    private static OrchestratorRunState Snapshot(RunRuntime run) => new(
        run.PlanId, run.Plan.Goal, run.OriginText, run.Status, run.Detail,
        run.PrimaryText, run.Verdict, run.StartedAt, [.. run.Steps], run.RevisionSeq);

    private void Push(OrchestratorRunState state)
    {
        _ports.Post(() => Changed?.Invoke(state));
    }

    private sealed class RunRuntime(OrchestratorCompiledPlan plan, string originText, string planId)
    {
        public OrchestratorCompiledPlan Plan { get; } = plan;
        public string OriginText { get; } = originText;
        public string PlanId { get; } = planId;
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public CancellationTokenSource? Cts { get; set; }
        public OrchestratorStatus Status { get; set; } = OrchestratorStatus.Running;
        public string Detail { get; set; } = "Started the primary and secondary channels";
        public string? Verdict { get; set; }
        public string? PrimaryText { get; set; }
        public string? SessionContext { get; init; }
        public List<OrchestratorStatusStep> Steps { get; set; } = [];

        /// <summary>细调序号（每条运行期用户发送 +1）。</summary>
        public int RevisionSeq { get; set; }

        /// <summary>已并入主任务结果的细调序号。</summary>
        public int RevisionApplied { get; set; }

        /// <summary>最近一条已采纳的用户回合序号。</summary>
        public int LastUserTurnSeq { get; set; }

        /// <summary>细调原文（复核材料引用；最多 8 条）。</summary>
        public List<string> RevisionTexts { get; } = [];

        public string PrimaryTurnText => OrchestratorPlanCompiler.BuildPrimaryTurnText(Plan, OriginText);
    }
}
