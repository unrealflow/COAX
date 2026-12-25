using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services.Orchestrator;

/// <summary>
/// 编排角色（ChatACP planCompiler.ts 的 ORCHESTRATOR_ROLES）。
/// 合并职责 designer+reviewer 在派发层展开成两个角色，编排层只看角色。
/// </summary>
public static class OrchestratorRoles
{
    public const string Designer = "designer";
    public const string Developer = "developer";
    public const string Reviewer = "reviewer";

    public static readonly IReadOnlyList<string> All = [Designer, Developer, Reviewer];

    public static bool IsRole(string? role) =>
        role is Designer or Developer or Reviewer;

    /// <summary>只读角色：步骤不得声明 writes。</summary>
    public static bool IsReadOnly(string? role) => role is Designer or Reviewer;
}

/// <summary>主任务：由 Primary 在主会话执行，不进入 Rhai 脚本。</summary>
public sealed record OrchestratorPrimaryTask(
    string Title,
    string Prompt,
    IReadOnlyList<string> Writes);

/// <summary>次要任务步骤（worker-only）。</summary>
public sealed record OrchestratorPlanStep(
    string Id,
    string Title,
    string Assignee,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string> Writes,
    string Prompt);

/// <summary>校验 + 编译后的计划。design 是宿主合成的方案研究步。</summary>
public sealed record OrchestratorCompiledPlan(
    string Goal,
    bool Simple,
    OrchestratorPrimaryTask? Primary,
    OrchestratorPlanStep? Design,
    IReadOnlyList<OrchestratorPlanStep> Steps,
    IReadOnlyList<IReadOnlyList<string>> Waves)
{
    /// <summary>只有非 simple 且带主任务的计划才执行双通道。</summary>
    public bool HasChannels => !Simple && Primary is not null;
}

/// <summary>一条结构化校验问题（回灌规划器做一次修正）。</summary>
public sealed record OrchestratorPlanIssue(
    string Code,
    string? Path,
    string? StepId,
    string Message,
    IReadOnlyList<string>? AvailableRoles = null);

public sealed record OrchestratorPlanOptions(
    int MaxSteps,
    IReadOnlySet<string> AvailableRoles)
{
    /// <summary>ChatACP 默认 maxSteps=8（clamp 1–32）。</summary>
    public static OrchestratorPlanOptions Default(IReadOnlySet<string>? roles = null) =>
        new(8, roles ?? new HashSet<string>(OrchestratorRoles.All, StringComparer.Ordinal));
}

/// <summary>校验结果：ok=false 时 issues 是所有独立问题，Caller 用 First 生成一行错误。</summary>
public sealed record OrchestratorPlanValidation(
    bool Ok,
    OrchestratorCompiledPlan? Plan,
    string? Error,
    IReadOnlyList<OrchestratorPlanIssue> Issues)
{
    public bool Rejected => !Ok && Issues.Any(i =>
        i.Code is "MISSING_PRIMARY_TASK" or "PRIMARY_NOT_A_STEP" or "PRIMARY_WRITE_OVERLAP");
}

/// <summary>
/// 计划契约：解析规划器 JSON、校验、合成 design 步、计算拓扑波次（ChatACP
/// <c>orchestrator/planCompiler.ts</c> 的 C# 等价实现）。
/// </summary>
public static class OrchestratorPlanCompiler
{
    public const string DesignStepId = "design";
    private const int PromptClamp = 600;

    public static OrchestratorPlanValidation Fail(IReadOnlyList<OrchestratorPlanIssue> issues)
    {
        var first = issues.Count > 0 ? issues[0].Message : "Plan validation failed";
        var error = issues.Count > 1 ? $"{first} ({issues.Count - 1} more issues)" : first;
        return new OrchestratorPlanValidation(false, null, error, issues);
    }

    /// <summary>把规划器回包（JSON 对象）校验并编译成可执行计划。</summary>
    public static OrchestratorPlanValidation ParseAndValidate(JsonNode? raw, OrchestratorPlanOptions options)
    {
        if (raw is not JsonObject obj)
        {
            return Fail([new OrchestratorPlanIssue("PLAN_NOT_OBJECT", "$", null, "Plan JSON is not an object")]);
        }

        var goal = Str(obj, "goal");
        if (obj["simple"] is JsonValue simpleValue && simpleValue.TryGetValue<bool>(out var simple) && simple)
        {
            return new OrchestratorPlanValidation(true,
                new OrchestratorCompiledPlan(goal, true, null, null, [], []), null, []);
        }
        if (goal.Length == 0)
        {
            return Fail([new OrchestratorPlanIssue("MISSING_GOAL", "$.goal", null, "Plan is missing goal (acceptance target)")]);
        }

        if (obj["steps"] is not null and not JsonArray)
        {
            return Fail([new OrchestratorPlanIssue("MISSING_FIELD", "$.steps", null, "steps must be an array")]);
        }
        var rawSteps = obj["steps"] as JsonArray ?? [];
        if (rawSteps.Count > options.MaxSteps)
        {
            return Fail([new OrchestratorPlanIssue("TOO_MANY_STEPS", "$.steps", null,
                $"{rawSteps.Count} steps exceed the limit of {options.MaxSteps}")]);
        }

        var issues = new List<OrchestratorPlanIssue>();

        // ── 主任务 ──
        OrchestratorPrimaryTask? primary = null;
        if (obj["primary"] is not JsonObject p)
        {
            issues.Add(new OrchestratorPlanIssue("MISSING_PRIMARY_TASK", "$.primary", null,
                "Plan is missing the primary task (the main deliverable must be executed by Primary)"));
        }
        else
        {
            var title = Str(p, "title");
            var prompt = Str(p, "prompt");
            if (title.Length == 0)
                issues.Add(new OrchestratorPlanIssue("MISSING_PRIMARY_TASK", "$.primary.title", null, "primary task is missing title"));
            if (prompt.Length == 0)
                issues.Add(new OrchestratorPlanIssue("MISSING_PRIMARY_TASK", "$.primary.prompt", null, "primary task is missing prompt"));
            if (title.Length > 0 && prompt.Length > 0)
                primary = new OrchestratorPrimaryTask(title, prompt, StrArray(p, "writes"));
        }

        // ── 次要任务步骤 ──
        var parsed = new List<(int Index, OrchestratorPlanStep Step)>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rawSteps.Count; i++)
        {
            var at = $"$.steps[{i}]";
            if (rawSteps[i] is not JsonObject s)
            {
                issues.Add(new OrchestratorPlanIssue("MISSING_FIELD", at, null, $"step {i + 1} is not an object"));
                continue;
            }
            var id = Str(s, "id");
            var title = Str(s, "title");
            var assignee = Str(s, "assignee");
            var prompt = Str(s, "prompt");
            var bad = false;
            if (id.Length == 0)
            {
                issues.Add(new OrchestratorPlanIssue("MISSING_FIELD", $"{at}.id", null, "step is missing id"));
                bad = true;
            }
            else if (id == DesignStepId)
            {
                issues.Add(new OrchestratorPlanIssue("DUPLICATE_STEP_ID", $"{at}.id", id,
                    "step id \"design\" is reserved for the host-synthesized step; pick another"));
                bad = true;
            }
            else if (!ids.Add(id))
            {
                issues.Add(new OrchestratorPlanIssue("DUPLICATE_STEP_ID", $"{at}.id", id, $"duplicate step id: {id}"));
                bad = true;
            }
            if (title.Length == 0)
            {
                issues.Add(new OrchestratorPlanIssue("MISSING_FIELD", $"{at}.title", id.Length > 0 ? id : null,
                    $"step {id} is missing title"));
                bad = true;
            }
            if (assignee.Length == 0)
            {
                issues.Add(new OrchestratorPlanIssue("MISSING_FIELD", $"{at}.assignee", id.Length > 0 ? id : null,
                    $"step {id} is missing assignee"));
                bad = true;
            }
            else if (assignee == "primary")
            {
                issues.Add(new OrchestratorPlanIssue("PRIMARY_NOT_A_STEP", $"{at}.assignee", id.Length > 0 ? id : null,
                    $"step {id} cannot use primary; the primary task belongs under the top-level $.primary"));
                bad = true;
            }
            if (prompt.Length == 0)
            {
                issues.Add(new OrchestratorPlanIssue("MISSING_FIELD", $"{at}.prompt", id.Length > 0 ? id : null,
                    $"step {id} is missing prompt"));
                bad = true;
            }
            if (bad) continue;
            parsed.Add((i, new OrchestratorPlanStep(id, title, assignee,
                StrArray(s, "dependsOn"), StrArray(s, "writes"), prompt)));
        }

        // 结构性断裂后面再查没有意义：一次收集完回灌一次修正。
        if (issues.Count > 0) return Fail(issues);

        // ── 角色 ──
        var available = options.AvailableRoles.ToArray();
        var roleIssues = new List<OrchestratorPlanIssue>();
        foreach (var (index, step) in parsed)
        {
            var at = $"$.steps[{index}].assignee";
            if (!OrchestratorRoles.IsRole(step.Assignee))
            {
                roleIssues.Add(new OrchestratorPlanIssue("UNKNOWN_ROLE", at, step.Id,
                    $"step {step.Id} has an unknown assignee role: {step.Assignee}", available));
            }
            else if (!options.AvailableRoles.Contains(step.Assignee))
            {
                roleIssues.Add(new OrchestratorPlanIssue("ROLE_UNAVAILABLE", at, step.Id,
                    $"role {step.Assignee} of step {step.Id} has no visible worker right now", available));
            }
            if (OrchestratorRoles.IsReadOnly(step.Assignee) && step.Writes.Count > 0)
            {
                roleIssues.Add(new OrchestratorPlanIssue("READ_ONLY_WRITES", $"$.steps[{index}].writes", step.Id,
                    $"step {step.Id} is {step.Assignee} and must not declare writes"));
            }
        }
        if (!options.AvailableRoles.Contains(OrchestratorRoles.Designer))
        {
            roleIssues.Add(new OrchestratorPlanIssue("ROLE_UNAVAILABLE", "$.primary", DesignStepId,
                "The plan needs a designer for the research step, but no designer worker is visible", available));
        }
        if (roleIssues.Count > 0) return Fail(roleIssues);

        // ── 依赖 ──
        var stepIds = new HashSet<string>(parsed.Select(p => p.Step.Id), StringComparer.Ordinal);
        var depIssues = new List<OrchestratorPlanIssue>();
        var steps = new List<OrchestratorPlanStep>();
        foreach (var (index, step) in parsed)
        {
            foreach (var dep in step.DependsOn)
            {
                if (dep == step.Id)
                {
                    depIssues.Add(new OrchestratorPlanIssue("UNKNOWN_DEPENDENCY", $"$.steps[{index}].dependsOn",
                        step.Id, $"step {step.Id} depends on itself"));
                }
                else if (!stepIds.Contains(dep))
                {
                    depIssues.Add(new OrchestratorPlanIssue("UNKNOWN_DEPENDENCY", $"$.steps[{index}].dependsOn",
                        step.Id, $"step {step.Id} depends on a missing step: {dep}"));
                }
            }
            steps.Add(step with { DependsOn = step.DependsOn.Distinct(StringComparer.Ordinal).ToArray() });
        }
        if (depIssues.Count > 0) return Fail(depIssues);

        // ── 拓扑波次 / 环检测 ──
        var indeg = steps.ToDictionary(s => s.Id, s => s.DependsOn.Count, StringComparer.Ordinal);
        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            foreach (var dep in step.DependsOn)
            {
                if (!children.TryGetValue(dep, out var list)) children[dep] = list = [];
                list.Add(step.Id);
            }
        }
        var waves = new List<IReadOnlyList<string>>();
        var frontier = steps.Where(s => indeg[s.Id] == 0).Select(s => s.Id).ToList();
        var processed = 0;
        while (frontier.Count > 0)
        {
            waves.Add(frontier);
            processed += frontier.Count;
            var next = new List<string>();
            foreach (var id in frontier)
            {
                if (!children.TryGetValue(id, out var list)) continue;
                foreach (var child in list)
                {
                    var left = indeg[child] - 1;
                    indeg[child] = left;
                    if (left == 0) next.Add(child);
                }
            }
            frontier = next;
        }
        if (processed != steps.Count)
        {
            var stuck = steps.Where(s => indeg[s.Id] > 0).Select(s => s.Id).ToArray();
            return Fail([new OrchestratorPlanIssue("DEPENDENCY_CYCLE", null, stuck.FirstOrDefault(),
                $"step dependencies form a cycle: {string.Join(", ", stuck)}")]);
        }

        // ── 写范围 ──
        var byId = steps.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var overlapIssues = new List<OrchestratorPlanIssue>();
        foreach (var wave in waves.Where(w => w.Count > 1))
        {
            for (var i = 0; i < wave.Count; i++)
            for (var j = i + 1; j < wave.Count; j++)
            {
                var a = byId[wave[i]];
                var b = byId[wave[j]];
                foreach (var wa in a.Writes)
                foreach (var wb in b.Writes)
                {
                    if (PathsOverlap(wa, wb))
                    {
                        overlapIssues.Add(new OrchestratorPlanIssue("PARALLEL_WRITE_OVERLAP", null, $"{a.Id}/{b.Id}",
                            $"parallel steps {a.Id} / {b.Id} have overlapping writes: {wa} ↔ {wb}"));
                    }
                }
            }
        }
        if (primary is not null)
        {
            foreach (var step in steps)
            foreach (var wa in primary.Writes)
            foreach (var wb in step.Writes)
            {
                if (PathsOverlap(wa, wb))
                {
                    overlapIssues.Add(new OrchestratorPlanIssue("PRIMARY_WRITE_OVERLAP", "$.primary.writes", step.Id,
                        $"primary and step {step.Id} have overlapping writes: {wa} ↔ {wb}"));
                }
            }
        }
        if (overlapIssues.Count > 0) return Fail(overlapIssues);

        var design = BuildDesignStep(primary!, steps);
        return new OrchestratorPlanValidation(true,
            new OrchestratorCompiledPlan(goal, false, primary, design, steps, waves), null, []);
    }

    /// <summary>宿主合成的 designer 方案研究步：覆盖主任务与全部次要任务。</summary>
    public static OrchestratorPlanStep BuildDesignStep(OrchestratorPrimaryTask primary, IReadOnlyList<OrchestratorPlanStep> steps)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[编排 · 方案研究] 为本计划的每个执行单元给出可执行的方案路径：实现步骤、关键文件/接口、风险与验证方式。");
        sb.AppendLine("只输出方案，不要修改文件；按执行单元分节。");
        sb.AppendLine();
        sb.Append("- 主任务（Primary 执行）：").Append(primary.Title).Append(" —— ")
          .AppendLine(Clamp(primary.Prompt, PromptClamp));
        foreach (var step in steps)
        {
            sb.Append("- 次要任务 ").Append(step.Id).Append('（').Append(step.Assignee).Append("）：")
              .Append(step.Title).Append(" —— ").AppendLine(Clamp(step.Prompt, PromptClamp));
        }
        return new OrchestratorPlanStep(DesignStepId,
            $"方案研究（主任务 + {steps.Count} 个次要任务）",
            OrchestratorRoles.Designer, [], [], sb.ToString().TrimEnd());
    }

    /// <summary>win32 大小写不敏感、分隔符统一后的路径重叠判定。</summary>
    public static bool PathsOverlap(string a, string b)
    {
        var x = NormPath(a);
        var y = NormPath(b);
        if (x.Length == 0 || y.Length == 0) return false;
        return x == y || x.StartsWith(y + "/", StringComparison.Ordinal)
                     || y.StartsWith(x + "/", StringComparison.Ordinal);
    }

    private static string NormPath(string p) =>
        (p ?? "").Replace('\\', '/').TrimStart('.', '/').TrimEnd('/').ToLowerInvariant();

    internal static string Clamp(string text, int max)
    {
        var t = (text ?? "").Trim();
        if (t.Length <= max) return t;
        var head = (int)(max * 0.6);
        var tail = max - head;
        return t[..head] + "\n…（原文 " + t.Length + " 字符，中段省略）\n" + t[^tail..];
    }

    /// <summary>Rhai 字符串字面量（引号、反斜杠与换行转义）。</summary>
    public static string RhaiString(string? value)
    {
        var sb = new StringBuilder("\"");
        foreach (var ch in value ?? "")
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>
    /// 把次要任务通道编译成固定 Rhai 模板：design 与无依赖波次进 wave 1 的 parallel，
    /// 有依赖的波次串行并有守卫。主任务不在这里出现。
    /// </summary>
    public static string CompilePlanToRhai(OrchestratorCompiledPlan plan, string planId, string originText,
        string? sessionContext = null)
    {
        if (plan.Simple) throw new InvalidOperationException("simple 计划不应编译为 workflow 脚本");
        var primary = plan.Primary ?? throw new InvalidOperationException("计划缺少 primary，无法编译");
        var design = plan.Design ?? BuildDesignStep(primary, plan.Steps);

        var emitted = new List<OrchestratorPlanStep> { design };
        emitted.AddRange(plan.Steps);
        var byId = emitted.ToDictionary(s => s.Id, StringComparer.Ordinal);
        // 规划器的 id 是不可信文本：变量名按发射顺序固定为 sN。
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < emitted.Count; i++) vars[emitted[i].Id] = $"s{i}";

        var contextBlock = OrchestratorSessionDigest.Block(sessionContext);
        var inputText = Clamp(
            $"用户原话：\n{originText}\n\n验收目标：\n{plan.Goal}\n\n" +
            "主任务由 Primary 在主会话执行，不在本脚本内；本脚本只执行可并行的次要任务。" +
            (contextBlock.Length > 0 ? "\n\n" + contextBlock : ""),
            12000);

        var effWaves = plan.Waves.Count > 0
            ? new List<IReadOnlyList<string>> { new[] { design.Id }.Concat(plan.Waves[0]).ToArray() }
                .Concat(plan.Waves.Skip(1)).ToList()
            : [new[] { design.Id }];

        var lines = new List<string>
        {
            "let meta = #{",
            $"    name: {RhaiString($"orchestrator-{planId}")},",
            $"    description: {RhaiString($"任务编排：{Clamp(plan.Goal, 120)}")},",
            "};",
            "",
            "fn step_ok(r) {",
            "    if r == () { false } else { r.success }",
            "}",
            "",
            "fn with_upstream(p, r, label) {",
            "    if r == () { return p; }",
            "    if r.export_path != () { return p + \"\\n\\n上游产物（\" + label + \"）: \" + r.export_path; }",
            "    if r.output != () { return p + \"\\n\\n上游步骤（\" + label + \"）输出（内联）:\\n\" + r.output; }",
            "    p",
            "}",
            "",
            $"let task_input = {RhaiString(inputText)};",
            "",
        };

        var waveNo = 0;
        foreach (var wave in effWaves)
        {
            waveNo++;
            var waveSteps = wave.Select(id => byId.GetValueOrDefault(id)).Where(s => s is not null).Cast<OrchestratorPlanStep>().ToList();
            var hasDeps = waveSteps.Any(s => s.DependsOn.Count > 0);
            lines.Add($"// ---- wave {waveNo} ----");
            if (!hasDeps && waveSteps.Count > 1 && waveSteps.Count <= 16)
            {
                foreach (var step in waveSteps)
                {
                    var v = vars[step.Id];
                    lines.Add($"let p_{v} = {RhaiString(step.Prompt)};");
                    lines.Add($"p_{v} += \"\\n\\n\" + task_input;");
                }
                lines.Add($"let rw_{waveNo} = parallel([");
                foreach (var step in waveSteps)
                {
                    var v = vars[step.Id];
                    lines.Add($"    #{{ prompt: p_{v}, duty: {RhaiString(step.Assignee)}, label: {RhaiString(step.Id)} }},");
                }
                lines.Add("]);");
                for (var i = 0; i < waveSteps.Count; i++)
                    lines.Add($"let r_{vars[waveSteps[i].Id]} = rw_{waveNo}[{i}];");
                lines.Add("");
                continue;
            }
            foreach (var step in waveSteps)
            {
                var v = vars[step.Id];
                var guards = string.Join(" && ", step.DependsOn.Select(d =>
                    $"step_ok(r_{(vars.TryGetValue(d, out var dv) ? dv : "?")})"));
                lines.Add($"let r_{v} = ();");
                lines.Add($"if {(guards.Length > 0 ? guards : "true")} {{");
                lines.Add($"    let p_{v} = {RhaiString(step.Prompt)};");
                lines.Add($"    p_{v} += \"\\n\\n\" + task_input;");
                foreach (var dep in step.DependsOn)
                    lines.Add($"    p_{v} = with_upstream(p_{v}, r_{vars.GetValueOrDefault(dep, "?")}, {RhaiString(dep)});");
                lines.Add($"    r_{v} = agent(p_{v}, #{{ duty: {RhaiString(step.Assignee)}, label: {RhaiString(step.Id)} }});");
                lines.Add("}");
                lines.Add("");
            }
        }
        lines.Add($"complete(#{{ planId: {RhaiString(planId)} }});");
        lines.Add("");
        return string.Join('\n', lines);
    }

    /// <summary>主任务回合正文（固定顺序，用户原话逐字保留）。</summary>
    public static string BuildPrimaryTurnText(OrchestratorCompiledPlan plan, string originText)
    {
        var primary = plan.Primary ?? throw new InvalidOperationException("计划缺少 primary");
        var sb = new StringBuilder();
        sb.Append("[orchestrator · 主任务] ").AppendLine(primary.Title);
        sb.AppendLine();
        sb.AppendLine("## 用户原话（逐字，验收基准）");
        sb.AppendLine(originText.Trim());
        sb.AppendLine();
        sb.AppendLine("## 本回合负责的主任务");
        sb.AppendLine(primary.Prompt.Trim());
        sb.AppendLine();
        sb.AppendLine("## 验收目标");
        sb.AppendLine(plan.Goal.Trim());
        if (plan.Steps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 同时进行的次要任务（由 Workers 执行，不要代做）");
            foreach (var step in plan.Steps)
                sb.Append("- ").Append(step.Id).Append('（').Append(step.Assignee).Append("）：").AppendLine(step.Title);
        }
        return sb.ToString().TrimEnd();
    }

    private static string Str(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return "";
        return node is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
    }

    private static IReadOnlyList<string> StrArray(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonArray array) return [];
        return array.OfType<JsonValue>()
            .Select(v => v.TryGetValue<string>(out var s) ? s.Trim() : "")
            .Where(s => s.Length > 0)
            .ToArray();
    }
}
