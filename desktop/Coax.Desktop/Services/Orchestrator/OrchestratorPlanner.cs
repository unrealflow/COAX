using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coax.Acp;

namespace Coax.Desktop.Services.Orchestrator;

/// <summary>
/// 规划器的提示词、回包提取与一次修正提示（ChatACP <c>orchestrator/planner.ts</c> 的等价实现）。
/// 规划优先走独立 LLM 请求（<see cref="CompleteAsync"/>），未配置端点时由宿主回退到 Primary 规划回合。
/// </summary>
public static partial class OrchestratorPlanner
{
    /// <summary>规划器系统提示词（与 ChatACP SYSTEM_PROMPT 同规则，逐条对应）。</summary>
    public const string SystemPrompt = """
        你是 Coax 的任务编排规划器。把用户请求拆成「主任务」与「可并行的次要任务」，供宿主编译成两条通道。

        只输出一个 JSON 对象，不要 Markdown 代码块，不要解释：
        {
          "simple": false,
          "goal": "可逐条核对的验收目标（不要放宽用户原话）",
          "primary": {
            "title": "简短标题",
            "prompt": "直接投递给 Primary 的完整任务；内联必需背景与完成标准",
            "writes": ["src/a.cs"]
          },
          "steps": [
            {
              "id": "b",
              "title": "简短标题",
              "assignee": "designer | developer | reviewer",
              "dependsOn": [],
              "writes": ["src/b.cs"],
              "prompt": "直接投递给执行者的完整任务；内联必需背景与完成标准"
            }
          ]
        }

        规则：
        - 主要交付物写进顶层 primary，必须由 Primary 执行；不要把主要交付物分配给 developer。
        - steps 只放可与主任务并行执行的次要任务；与主任务无产物依赖的步骤用空数组 dependsOn。
        - 不要输出 designer 方案研究步：宿主会自动合成一个覆盖主任务与全部次要任务的 designer 步。
        - assignee 只能取给定角色列表里的值；steps 中禁止出现 primary。
        - designer / reviewer 不得写文件：writes 必须为空数组。
        - 仅 developer 可写文件；同一并行分组写范围不得重叠；primary.writes 也不得与任一 steps[].writes 重叠。
        - 依赖必须指向存在的步骤 id，不能成环。
        - 同一分组内互不依赖的步骤会并行执行；一个步骤只有一个执行者。
        - 步骤数不超过上限；任务本身单步可完成时输出 {"simple": true, "goal": "..."}。
        - 每个 prompt 要自足：说明目标、输入、完成标准；不要假设执行者读过 store.md。
        """;

    /// <summary>规划回合的用户正文：用户原话 + 可用角色 + 上限 + 仓库摘录 + 会话上下文。</summary>
    public static string BuildUserContent(string originText, IReadOnlyCollection<string> availableRoles,
        int maxSteps, string? storeExcerpt = null, string? sessionContext = null)
    {
        var roles = availableRoles.Count > 0 ? string.Join(" / ", availableRoles) : "（无）";
        var store = string.IsNullOrWhiteSpace(storeExcerpt)
            ? "（无匹配内容，未注入）"
            : storeExcerpt.Trim();
        var parts = new List<string>
        {
            "## 用户原话\n" + originText.Trim(),
            "## 可用角色\n" + roles,
            "## 步骤数上限\n" + maxSteps.ToString(),
            "## store.md 相关摘录\n" + store,
        };
        // 会话摘录让规划器接续本会话已进行的工作（ChatACP sessionContext）。
        var context = OrchestratorSessionDigest.Block(sessionContext);
        if (context.Length > 0) parts.Add(context);
        return string.Join("\n\n", parts);
    }

    /// <summary>完整规划回合正文：系统规则在前，避免主会话把规则当普通上下文。</summary>
    public static string BuildPlanningPrompt(string originText, IReadOnlyCollection<string> availableRoles,
        int maxSteps, string? storeExcerpt = null, string? sessionContext = null) =>
        "[orchestrator · 规划] 先只输出计划 JSON，不要执行任务。\n\n" + SystemPrompt +
        "\n\n" + BuildUserContent(originText, availableRoles, maxSteps, storeExcerpt, sessionContext);

    /// <summary>校验失败后的修正提示：只修诊断涉及的内容。</summary>
    public static string BuildValidationRepairPrompt(IReadOnlyList<OrchestratorPlanIssue> issues,
        IReadOnlyCollection<string> availableRoles, int maxSteps)
    {
        const int maxDiagnostics = 24;
        var capped = issues.Take(maxDiagnostics).ToArray();
        var omitted = issues.Count - capped.Length;
        var roles = availableRoles.Count > 0 ? string.Join(" / ", availableRoles) : "（无）";
        var sb = new StringBuilder();
        sb.AppendLine("上一条计划没有通过校验。请输出修正后的完整 JSON 对象（只输出 JSON，不要 Markdown 代码块、不要解释）。");
        sb.AppendLine("要求：");
        sb.AppendLine("1. 保留用户原话对应的目标，以及没有报错步骤的原有内容；");
        sb.AppendLine("2. 只修复下面诊断涉及的内容，不要重写无关步骤；");
        sb.AppendLine("3. 不得为了通过校验而删除必要任务或改变用户目标；");
        sb.AppendLine("4. 主任务必须写在顶层 primary（title/prompt/writes）；steps 只能放次要任务，不得出现 primary；");
        sb.AppendLine($"5. 当前可用角色：{roles}");
        sb.AppendLine($"6. 步骤数上限：{maxSteps}。");
        sb.AppendLine();
        sb.AppendLine(omitted > 0
            ? $"诊断（只列出前 {capped.Length} 项，另有 {omitted} 项未列出）："
            : "诊断（JSON 数组，字段 code / path / stepId / message）：");
        var array = new JsonArray();
        foreach (var issue in capped)
        {
            array.AddNode((JsonNode)new JsonObject
            {
                ["code"] = issue.Code,
                ["path"] = issue.Path,
                ["stepId"] = issue.StepId,
                ["message"] = issue.Message,
            });
        }
        sb.AppendLine("```json");
        sb.AppendLine(array.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        sb.AppendLine("```");
        return sb.ToString().TrimEnd();
    }

    /// <summary>独立规划 LLM 配置：<c>orchestrator.planner.*</c> 优先，未配置时回退 <c>wci.llm.*</c>。</summary>
    public static (string? BaseUrl, string? ApiKey, string? ModelId) ResolveLlmConfig(SharedConfig config) => (
        config.GetString("orchestrator", "planner", "baseUrl") ?? config.GetString("wci", "llm", "baseUrl"),
        config.GetString("orchestrator", "planner", "apiKey") ?? config.GetString("wci", "llm", "apiKey"),
        config.GetString("orchestrator", "planner", "modelId") ?? config.GetString("wci", "llm", "modelId"));

    /// <summary>规划器 HTTP 不可重试的错误（4xx / 配置缺失 / 回包为空）。</summary>
    public sealed class PlannerException(string message) : Exception(message);

    /// <summary>
    /// 共享连接池：每次规划都 new HttpClient 会在连续编排时耗尽本地端口（审计 D-11）。
    /// 单次超时改用每次尝试自己的 CTS——<c>workers.orchestrator.requestTimeoutMs</c> 要能单独设置。
    /// </summary>
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// 独立规划请求（不经 ACP 主会话）：OpenAI 兼容 <c>/chat/completions</c>，
    /// 传输失败 300ms / 900ms 两次退避重试；4xx 与用户取消不重试（ChatACP F-ORC-5/F-ORC-6）。
    /// <paramref name="planTimeoutMs"/> / <paramref name="requestTimeoutMs"/> 为 0 表示该层不设截止。
    /// </summary>
    public static async Task<string> CompleteAsync(string systemPrompt, string userContent,
        SharedConfig config, CancellationToken ct, Action<string>? log = null,
        int planTimeoutMs = OrchestratorPolicy.DefaultPlanTimeoutMs,
        int requestTimeoutMs = OrchestratorPolicy.DefaultRequestTimeoutMs)
    {
        var (baseUrl, apiKey, modelId) = ResolveLlmConfig(config);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(modelId))
            throw new PlannerException("orchestrator.planner 未配置（需要 baseUrl + modelId）");

        var url = baseUrl.TrimEnd('/');
        if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            url += "/chat/completions";
        var body = new JsonObject
        {
            ["model"] = modelId,
            ["messages"] = new JsonArray
            {
                (JsonNode)new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                (JsonNode)new JsonObject { ["role"] = "user", ["content"] = userContent },
            },
            ["temperature"] = 0.1,
        }.ToJsonString();

        var delays = new[] { 300, 900 };
        Exception? last = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (planTimeoutMs > 0) budget.CancelAfter(planTimeoutMs);
        var token = budget.Token;
        for (var attempt = 0; attempt <= delays.Length; attempt++)
        {
            // 单次尝试截止：与整体预算串联，谁先到算谁超时。
            using var attemptBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (requestTimeoutMs > 0) attemptBudget.CancelAfter(requestTimeoutMs);
            var attemptToken = attemptBudget.Token;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                if (!string.IsNullOrWhiteSpace(apiKey))
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);

                using var response = await Http.SendAsync(request, attemptToken).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(attemptToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    if ((code == 429 || code >= 500) && attempt < delays.Length)
                    {
                        log?.Invoke($"[orchestrator] planner HTTP {code}，{delays[attempt]}ms 后重试");
                        await Task.Delay(delays[attempt], token).ConfigureAwait(false);
                        continue;
                    }
                    throw new PlannerException($"planner HTTP {code}: {Clip(text, 400)}");
                }

                var parsed = JsonNode.Parse(text) as JsonObject;
                var choice = Json.Obj(Json.Arr(parsed?["choices"])?.FirstOrDefault());
                var reply = Json.StrOf(choice ?? new JsonObject(), "text")
                            ?? Json.StrOf(Json.Obj(choice?["message"]) ?? new JsonObject(), "content")
                            ?? "";
                if (string.IsNullOrWhiteSpace(reply))
                    throw new PlannerException("planner 回包为空");
                return reply;
            }
            catch (PlannerException)
            {
                throw;
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new PlannerException(planTimeoutMs > 0
                    ? $"planner 超时（{planTimeoutMs / 1000} s 整体预算）"
                    : "planner 超时（整体预算）");
            }
            catch (OperationCanceledException) when (attemptBudget.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // 单次尝试超时按可重试的传输失败处理（与 ChatACP requestTimeoutMs 语义一致）。
                last = new TimeoutException($"planner 单次请求超时（{requestTimeoutMs / 1000} s）");
                if (attempt >= delays.Length) break;
                log?.Invoke($"[orchestrator] planner 单次请求超时，{delays[attempt]}ms 后重试");
                try { await Task.Delay(delays[attempt], token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw new PlannerException("planner 超时（整体预算）"); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                last = ex;
                if (attempt >= delays.Length) break;
                log?.Invoke($"[orchestrator] planner 请求失败（{ex.Message}），{delays[attempt]}ms 后重试");
                await Task.Delay(delays[attempt], token).ConfigureAwait(false);
            }
        }
        throw new PlannerException("planner 传输失败：" + (last?.Message ?? "unknown"));
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    /// <summary>从自由文本里提取计划 JSON：先代码块，再整段，再逐个平衡对象。</summary>
    public static JsonNode? ExtractPlanJson(string text)
    {
        var raw = text ?? "";
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;

        var candidates = new List<string> { trimmed };
        foreach (Match match in FencedRegex().Matches(raw))
        {
            var body = match.Groups[1].Value.Trim();
            if (body.Length == 0) continue;
            candidates.Add(body);
            candidates.AddRange(BalancedObjects(body));
        }
        candidates.AddRange(BalancedObjects(trimmed));
        var repaired = RepairJsonText(trimmed);
        if (!ReferenceEquals(repaired, trimmed) && repaired != trimmed)
            candidates.AddRange(BalancedObjects(repaired));

        foreach (var candidate in candidates)
        {
            var node = TryParse(candidate);
            if (node is JsonObject plan && IsPlanLike(plan)) return plan;
        }
        return null;
    }

    /// <summary>只有带计划字段的对象才算计划，避免把普通回答里的 JSON 当计划。</summary>
    public static bool IsPlanLike(JsonObject obj) =>
        obj.ContainsKey("simple") || obj.ContainsKey("primary") || obj.ContainsKey("goal");

    /// <summary>模型回包里的确定性修复：BOM、零宽字符、智能引号、注释、尾逗号、Python 字面量。</summary>
    public static string RepairJsonText(string input)
    {
        var s = (input ?? "").TrimStart('\uFEFF')
            .Replace("\u200B", "").Replace("\u200C", "").Replace("\u200D", "")
            .Replace('\u201C', '"').Replace('\u201D', '"').Replace('\u201E', '"')
            .Replace('\u2018', '\'').Replace('\u2019', '\'');

        var sb = new StringBuilder(s.Length + 16);
        var inString = false;
        var quote = '"';
        var escape = false;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (inString)
            {
                if (escape) { sb.Append(ch); escape = false; }
                else if (ch == '\\') { sb.Append(ch); escape = true; }
                else if (ch == quote) { sb.Append('"'); inString = false; }
                else if (ch == '\n') sb.Append("\\n");
                else if (ch == '\r') sb.Append("\\r");
                else if (ch == '\t') sb.Append("\\t");
                else sb.Append(ch);
                continue;
            }
            if (ch is '"' or '\'') { inString = true; quote = ch; sb.Append('"'); continue; }
            if (ch == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') i++;
                sb.Append('\n');
                continue;
            }
            if (ch == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < s.Length && !(s[i] == '*' && s[i + 1] == '/')) i++;
                i++;
                continue;
            }
            if (ch == '\uFF0C') { sb.Append(','); continue; }
            if (ch == '\uFF1A') { sb.Append(':'); continue; }
            if (ch == ',')
            {
                var j = i + 1;
                while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                if (j < s.Length && (s[j] == '}' || s[j] == ']')) continue;
                sb.Append(ch);
                continue;
            }
            if (char.IsAsciiLetter(ch) || ch == '_')
            {
                var j = i + 1;
                while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] is '_' or '$' or '-')) j++;
                var word = s[i..j];
                if (word is "True" or "False" or "None")
                {
                    sb.Append(word == "None" ? "null" : word.ToLowerInvariant());
                }
                else
                {
                    var k = j;
                    while (k < s.Length && char.IsWhiteSpace(s[k])) k++;
                    var prev = sb.ToString().TrimEnd();
                    var prevChar = prev.Length > 0 ? prev[^1] : '\0';
                    sb.Append(k < s.Length && s[k] == ':' && prevChar is '{' or ',' ? $"\"{word}\"" : word);
                }
                i = j - 1;
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>扫描平衡的 {...} 片段（字符串里的花括号不计数），最多 64 个起点。</summary>
    public static IEnumerable<string> BalancedObjects(string text)
    {
        var starts = 0;
        for (var start = 0; start < text.Length && starts < 64; start++)
        {
            if (text[start] != '{') continue;
            starts++;
            var depth = 0;
            var inString = false;
            var escape = false;
            for (var i = start; i < text.Length; i++)
            {
                var ch = text[i];
                if (inString)
                {
                    if (escape) escape = false;
                    else if (ch == '\\') escape = true;
                    else if (ch == '"') inString = false;
                    continue;
                }
                if (ch == '"') inString = true;
                else if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        yield return text[start..(i + 1)];
                        break;
                    }
                }
            }
        }
    }

    private static JsonNode? TryParse(string candidate)
    {
        try { return JsonNode.Parse(candidate); }
        catch (Exception) { return null; }
    }

    [GeneratedRegex(@"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase)]
    private static partial Regex FencedRegex();
}
