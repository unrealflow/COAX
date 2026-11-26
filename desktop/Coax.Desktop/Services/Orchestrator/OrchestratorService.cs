using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Orchestrator;

/// <summary>编排卡片状态（对齐 ChatACP orchestratorCard 的 planning / running / reviewing / done / error / review_failed / rejected）。</summary>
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
        if (run is null) return new OrchestratorWorkflowOutcome(false, "missing", null, "workflow 未返回运行态");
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

public sealed record OrchestratorStepOutcome(string Id, string Duty, string Status, string? SkippedReason, string? LastError);

/// <summary>复核门结算。Available=false 表示没有 reviewer / 派发失败，按降级处理。</summary>
public sealed record OrchestratorReviewOutcome(bool Available, string? Reply, string? Error);

/// <summary>一次编排 run 的对外快照。</summary>
public sealed record OrchestratorRunState(
    string PlanId,
    string Goal,
    string OriginText,
    OrchestratorStatus Status,
    string Detail,
    string? PrimaryText,
    string? Verdict,
    DateTimeOffset StartedAt)
{
    public bool Active => Status is OrchestratorStatus.Planning or OrchestratorStatus.Running or OrchestratorStatus.Reviewing;

    public string Title => Status switch
    {
        OrchestratorStatus.Planning => "编排 · 规划中",
        OrchestratorStatus.Running => "编排 · 双通道运行中",
        OrchestratorStatus.Reviewing => "编排 · 复核中",
        OrchestratorStatus.Done => "编排 · 完成",
        OrchestratorStatus.ReviewFailed => "编排 · 复核未通过",
        OrchestratorStatus.Rejected => "编排 · 计划被拒",
        OrchestratorStatus.Cancelled => "编排 · 已取消",
        _ => "编排 · 失败",
    };
}

/// <summary>编排服务需要的宿主端口（UI 线程由调用方封送，服务本身只做编排）。</summary>
public sealed class OrchestratorPorts
{
    /// <summary>主任务回合：宿主直接在主会话发一条真实回合。</summary>
    public required Func<string, CancellationToken, Task<OrchestratorPrimaryOutcome>> RunPrimaryAsync { get; init; }

    /// <summary>次要任务通道：宿主建 workflow 槽、写脚本并运行；runTimeoutMs=0 表示本次不限时。</summary>
    public required Func<string, string, int, CancellationToken, Task<OrchestratorWorkflowOutcome>> RunWorkflowAsync { get; init; }

    /// <summary>复核门：宿主派发 reviewer 并返回原文（解析与机械门在本服务里）。</summary>
    public required Func<string, CancellationToken, Task<OrchestratorReviewOutcome>> RunReviewAsync { get; init; }

    /// <summary>把一段宿主消息注入主会话（通过通知 / 返工要求）。</summary>
    public required Func<string, Task> InjectPrimaryAsync { get; init; }

    /// <summary>开启计划 Goal（写会话 Goal 面板）。</summary>
    public required Action<string> SetGoal { get; init; }

    /// <summary>清除编排前的旧 Goal。</summary>
    public required Action ClearGoal { get; init; }

    /// <summary>界面更新（由宿主 Post 到 UI 线程）。</summary>
    public required Action<Action> Post { get; init; }

    public Action<string, string>? Log { get; init; }
}

/// <summary>
/// 任务编排（ChatACP <c>orchestratorService</c> 的双通道等价实现）：
/// 主任务由 Primary 在主会话执行；次要任务交给 Rhai 脚本；两条通道同时启动、独立失败；
/// 双方都成功后才进复核门，PASS 只通知，FAIL 开 Goal 并注入修复要求。
/// </summary>
public sealed class OrchestratorService
{
    private readonly OrchestratorPorts _ports;
    private readonly string _cwd;
    private readonly object _gate = new();
    private OrchestratorRunState? _state;
    private CancellationTokenSource? _cts;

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
    public OrchestratorRunState Start(OrchestratorCompiledPlan plan, string originText)
    {
        if (plan.Simple) throw new InvalidOperationException("simple 计划应走普通发送");
        var planId = "op-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                     Guid.NewGuid().ToString("n")[..4];
        var runtime = new RunRuntime(plan, originText, planId);
        var state = new OrchestratorRunState(planId, plan.Goal, originText,
            OrchestratorStatus.Running, "已启动主任务与次要任务两条通道", null, null, DateTimeOffset.UtcNow);
        lock (_gate)
        {
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            runtime.Cts = _cts;
            runtime.State = state;
            _state = state;
        }
        PersistPlan(runtime);
        Push(state);
        _ = Task.Run(() => ExecuteAsync(runtime));
        return state;
    }

    /// <summary>用户 Stop / 接管：取消派发并停 workflow；迟到的通道结果不再覆盖状态。</summary>
    public void Stop(string reason = "STOPPED")
    {
        CancellationTokenSource? cts;
        OrchestratorRunState? state;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            state = _state;
            if (state is null || !state.Active) return;
            _state = state with { Status = OrchestratorStatus.Cancelled, Detail = reason };
            state = _state;
        }
        try { cts?.Cancel(); } catch (Exception) { /* 已释放 */ }
        if (state is not null) Push(state);
        _ports.Log?.Invoke("编排已停止：" + reason, "orchestrator");
    }

    private async Task ExecuteAsync(RunRuntime run)
    {
        var plan = run.Plan;
        var ct = run.Cts!.Token;
        // 两条通道同时启动；任一通道失败只记该通道，不取消另一条。
        var workflowTask = SafeWorkflowAsync(run, ct);
        var primaryTask = SafePrimaryAsync(run, ct);
        await Task.WhenAll(workflowTask, primaryTask).ConfigureAwait(false);
        var workflow = await workflowTask.ConfigureAwait(false);
        var primary = await primaryTask.ConfigureAwait(false);

        // 用户接管 / 已停止：迟到状态不得覆盖。
        if (!IsCurrent(run) || ct.IsCancellationRequested) return;

        if (!primary.Ok || !workflow.Ok)
        {
            var detail = string.Join("；", new[]
            {
                primary.Ok ? null : "主任务：" + (primary.Error ?? (primary.Cancelled ? "已取消" : "失败")),
                workflow.Ok ? null : "次要任务：" + (workflow.Error ?? workflow.Status),
            }.Where(s => s is not null));
            Update(run, OrchestratorStatus.Error, detail, primary.Text, null);
            return;
        }

        Update(run, OrchestratorStatus.Reviewing, "双通道完成，reviewer 正在复核", primary.Text, null);
        string material;
        try
        {
            material = WriteReviewMaterial(run, primary, workflow);
        }
        catch (Exception ex)
        {
            Update(run, OrchestratorStatus.Done, "复核材料写入失败，按降级完成：" + ex.Message, primary.Text, null);
            return;
        }

        OrchestratorReviewOutcome review;
        try
        {
            review = await _ports.RunReviewAsync(material, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            review = new OrchestratorReviewOutcome(false, null, ex.Message);
        }
        if (!IsCurrent(run) || ct.IsCancellationRequested) return;

        if (!review.Available)
        {
            var why = review.Error ?? "没有可用的 reviewer";
            Update(run, OrchestratorStatus.Done,
                $"复核降级：{why}（未新建或改变 Goal）", primary.Text, null);
            await NotifyAsync("编排完成（复核降级）：" + why).ConfigureAwait(false);
            return;
        }

        var verdict = ReviewLoopService.ParseVerdict(review.Reply ?? "");
        if (verdict is null)
        {
            Update(run, OrchestratorStatus.Done,
                "复核降级：reviewer 未给出可解析的验收 JSON（未新建或改变 Goal）", primary.Text, null);
            await NotifyAsync("编排完成（复核降级：验收 JSON 不可解析）").ConfigureAwait(false);
            return;
        }

        var rejection = ReviewLoopService.PassRejection(verdict);
        if (rejection is not null)
        {
            verdict = verdict with
            {
                Verdict = "FAIL",
                Summary = $"PASS 被机械门拒收：{rejection}",
                Degraded = true,
            };
        }

        if (string.Equals(verdict.Verdict, "PASS", StringComparison.Ordinal))
        {
            Update(run, OrchestratorStatus.Done,
                "复核通过：" + (verdict.Summary ?? "无摘要"), primary.Text, "PASS");
            await NotifyAsync("编排复核通过：" + (verdict.Summary ?? "无摘要")).ConfigureAwait(false);
            return;
        }

        // FAIL：先开 Goal，再注入修复要求；后续「修复 → 再复核」交给 ReviewLoop。
        var advice = WriteAdvice(run, verdict);
        Update(run, OrchestratorStatus.ReviewFailed,
            "复核未通过：见 " + advice, primary.Text, "FAIL");
        _ports.SetGoal(plan.Goal);
        await NotifyAsync(
            "【编排复核未通过】请按复核意见核实并修复，完成后继续说明结果。意见文件：" + advice +
            "\n验收目标：\n" + plan.Goal).ConfigureAwait(false);
    }

    private async Task<OrchestratorPrimaryOutcome> SafePrimaryAsync(RunRuntime run, CancellationToken ct)
    {
        try
        {
            return await _ports.RunPrimaryAsync(run.PrimaryText, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new OrchestratorPrimaryOutcome(false, null, "主任务已取消", true);
        }
        catch (Exception ex)
        {
            _ports.Log?.Invoke("编排主任务通道失败：" + ex.Message, "orchestrator");
            return new OrchestratorPrimaryOutcome(false, null, ex.Message, false);
        }
    }

    private async Task<OrchestratorWorkflowOutcome> SafeWorkflowAsync(RunRuntime run, CancellationToken ct)
    {
        try
        {
            var script = OrchestratorPlanCompiler.CompilePlanToRhai(run.Plan, run.PlanId, run.OriginText);
            // 本次编排不限时（0）：只覆盖这一 run，不改用户的全局 workflow 超时。
            return await _ports.RunWorkflowAsync(script, "orchestrator-" + run.PlanId, 0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new OrchestratorWorkflowOutcome(false, "cancelled", null, "次要任务已取消");
        }
        catch (Exception ex)
        {
            _ports.Log?.Invoke("编排次要任务通道失败：" + ex.Message, "orchestrator");
            return new OrchestratorWorkflowOutcome(false, "error", null, ex.Message);
        }
    }

    private async Task NotifyAsync(string text)
    {
        try { await _ports.InjectPrimaryAsync(text).ConfigureAwait(false); }
        catch (Exception ex) { _ports.Log?.Invoke("编排通知注入失败：" + ex.Message, "orchestrator"); }
    }

    private string PlanDir(RunRuntime run) => Path.Combine(SharedConfig.Home, "orchestrator", run.PlanId);

    private void PersistPlan(RunRuntime run)
    {
        try
        {
            var dir = PlanDir(run);
            Directory.CreateDirectory(dir);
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
            AtomicFile.WriteAllText(Path.Combine(dir, "plan.json"),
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

    /// <summary>复核材料：用户原话 + 验收目标 + 主任务结果 + 各次要任务 + 方案研究。</summary>
    private string WriteReviewMaterial(RunRuntime run, OrchestratorPrimaryOutcome primary,
        OrchestratorWorkflowOutcome workflow)
    {
        var dir = PlanDir(run);
        Directory.CreateDirectory(dir);
        var primaryPath = Path.Combine(dir, "primary-result.md");
        var primaryText = primary.Text ?? "";
        AtomicFile.WriteAllText(primaryPath, primaryText);

        var sb = new StringBuilder();
        sb.AppendLine("# 复核材料 · " + run.PlanId).AppendLine();
        sb.AppendLine("## 用户原话").AppendLine(run.OriginText.Trim()).AppendLine();
        sb.AppendLine("## 验收目标").AppendLine(run.Plan.Goal.Trim()).AppendLine();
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
                sb.Append("- ").Append(step.Id).Append("（").Append(step.Duty).Append(" · ")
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
        AtomicFile.WriteAllText(path, sb.ToString());
        return path;
    }

    private string WriteAdvice(RunRuntime run, ReviewVerdict verdict)
    {
        var dir = PlanDir(run);
        Directory.CreateDirectory(dir);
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
        AtomicFile.WriteAllText(path, sb.ToString());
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

    private bool IsCurrent(RunRuntime run)
    {
        lock (_gate) return ReferenceEquals(_state, run.State);
    }

    private void Update(RunRuntime run, OrchestratorStatus status, string detail,
        string? primaryText, string? verdict)
    {
        OrchestratorRunState? state;
        lock (_gate)
        {
            if (!ReferenceEquals(_state, run.State)) return;
            state = run.State with
            {
                Status = status,
                Detail = detail,
                PrimaryText = primaryText,
                Verdict = verdict,
            };
            run.State = state;
            _state = state;
        }
        Push(state);
        _ports.Log?.Invoke($"编排 {status}：{detail}", "orchestrator");
    }

    private void Push(OrchestratorRunState state)
    {
        _ports.Post(() => Changed?.Invoke(state));
    }

    private sealed class RunRuntime(OrchestratorCompiledPlan plan, string originText, string planId)
    {
        public OrchestratorCompiledPlan Plan { get; } = plan;
        public string OriginText { get; } = originText;
        public string PlanId { get; } = planId;
        public CancellationTokenSource? Cts { get; set; }
        public OrchestratorRunState State { get; set; } = null!;

        public string PrimaryText => OrchestratorPlanCompiler.BuildPrimaryTurnText(Plan, OriginText);
    }
}
