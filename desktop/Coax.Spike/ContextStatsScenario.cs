using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// 上下文统计口径对比（零额度、无网络、无 UI）：
/// 用 ChatACP 单测里的固定报文，分别算「ChatACP 口径」与「Coax 现口径」，
/// 把差异明细写到临时目录的 <c>coax-context-stats.tokens.txt</c>，供主任务取证。
///
/// 现口径是按代码复刻（不实例化 VM）：
/// <list type="bullet">
/// <item>实时值：<c>MainWindowViewModel.HandleUpdate</c> 的 <c>usage_update</c> 分支读
///   <c>update.totalTokens</c>（扁平字段）；真实 grok 把值放在通知根 <c>_meta.totalTokens</c>，这里永远读不到。</item>
/// <item>回合结束：<c>turn_completed</c> 分支读 <c>update.usage.totalTokens</c>（会话累计）。</item>
/// <item>分母：模型 <c>_meta.contextWindows</c> 的最大值，其次 <c>totalContextTokens</c>。</item>
/// <item>舍入：<c>Math.Round</c>（银行家舍入）。</item>
/// </list>
/// </summary>
internal static class ContextStatsScenario
{
    /// <summary>ChatACP <c>src/__tests__/sessionControllerUsage.test.ts</c> 的 <c>META</c> 夹具（逐字）。</summary>
    private const string PromptMetaJson = """
    {
      "modelId": "deepseek/deepseek-v4-flash",
      "totalTokens": 138837,
      "inputTokens": 138488,
      "outputTokens": 349,
      "cachedReadTokens": 138368,
      "reasoningTokens": 0,
      "usage": {
        "inputTokens": 1888869,
        "outputTokens": 7614,
        "totalTokens": 1896483,
        "cachedReadTokens": 1882496,
        "modelCalls": 14,
        "numTurns": 14
      }
    }
    """;

    /// <summary>真实 grok 的实时用量形状：值在通知参数根 <c>_meta</c>，<c>update</c> 里没有 token 字段。</summary>
    private const string LiveNotificationJson = """
    {
      "sessionId": "active-s1",
      "update": { "sessionUpdate": "tool_call", "toolCallId": "call-1" },
      "_meta": { "totalTokens": 45421 }
    }
    """;

    /// <summary>MockAgent / 主会话通路自己造的扁平 <c>usage_update</c>（真实 grok 不发这条）。</summary>
    private const string MockUsageUpdateJson = """
    {
      "sessionId": "active-s1",
      "update": { "sessionUpdate": "usage_update", "totalTokens": 45421,
                  "inputTokens": 45301, "outputTokens": 118 }
    }
    """;

    /// <summary>回合结束通知：<c>usage</c> 是会话累计（ChatACP 只把它放进弹层）。</summary>
    private const string TurnCompletedJson = """
    {
      "sessionId": "active-s1",
      "update": { "sessionUpdate": "turn_completed", "stopReason": "end_turn",
                  "usage": { "inputTokens": 1888869, "outputTokens": 7614,
                             "totalTokens": 1896483, "cachedReadTokens": 1882496 } }
    }
    """;

    /// <summary>模型元信息：Coax 现口径从这里取分母（两个候选窗口取最大 = 2,000,000）。</summary>
    private const string ModelMetaJson = """
    {
      "modelId": "deepseek/deepseek-v4-flash",
      "name": "DeepSeek V4 Flash",
      "_meta": { "totalContextTokens": 2000000, "contextWindows": [128000, 2000000] }
    }
    """;

    public static void Run(string cwd, List<string> failures)
    {
        _ = cwd;
        var meta = Json.Obj(JsonNode.Parse(PromptMetaJson))!;
        var liveNote = Json.Obj(JsonNode.Parse(LiveNotificationJson))!;
        var mockNote = Json.Obj(JsonNode.Parse(MockUsageUpdateJson))!;
        var turnNote = Json.Obj(JsonNode.Parse(TurnCompletedJson))!;
        var model = GrokModelInfo.Parse(Json.Obj(JsonNode.Parse(ModelMetaJson))!);

        // ── ChatACP 口径 ──────────────────────────────────────────────
        var chatAcpUsage = ContextBudget.ParsePromptMeta(meta)!;
        var chatAcpWindow = ContextBudget.ResolveWindow(null);
        var chatAcpUsed = ContextBudget.TurnUsed(chatAcpUsage) ?? 0;
        var chatAcpPct = ContextBudget.Percent(chatAcpUsed, chatAcpWindow);
        var chatAcpDisplay = ContextBudget.Display(chatAcpUsage);

        // 回合中的实时值：tool_call 通知 + 根 _meta.totalTokens。
        var liveNode = Json.StrOf(Json.Obj(liveNote["update"])!, "sessionUpdate");
        var liveMeta = Json.Obj(liveNote["_meta"]);
        var liveTotal = ContextBudget.LiveTotalOf(liveMeta);
        var gate = new ContextBudget.LiveUsageGate();
        gate.ResetForTurn();
        var gateFirst = gate.TryAccept(liveNode, liveTotal, 0);
        var gateDup = gate.TryAccept(liveNode, liveTotal, 100);
        var gateTooSoon = gate.TryAccept(liveNode, 99_999, 500);
        var gateAfterInterval = gate.TryAccept(liveNode, 99_999, 1_700);
        var liveUsed = ContextBudget.MergeLive(chatAcpUsage, gateAfterInterval ? 99_999 : liveTotal)!.TotalTokens ?? 0;

        // ── Coax 现口径（按 MainWindowViewModel 现有代码复刻）──────────
        var coaxLiveTotal = Json.Long(Json.Obj(liveNote["update"])?["totalTokens"]);
        var mockLiveTotal = Json.Long(Json.Obj(mockNote["update"])?["totalTokens"]);
        var coaxTurnTotal = GrokUsage.Parse(Json.Obj(turnNote["update"])?["usage"])?.TotalTokens;
        var coaxWindow = model.ContextWindows.Count > 0
            ? model.ContextWindows.Max()
            : model.TotalContextTokens is { } total and > 0 ? total : 250_000;
        var coaxTurnPct = coaxTurnTotal is { } ct and > 0
            ? Math.Clamp(Math.Round(ct * 100.0 / coaxWindow), 0, 100)
            : 0;

        // ── 舍入口径（JS Math.round 半值向上 vs .NET 银行家舍入）──────
        var jsHalf = ContextBudget.Percent(1250, chatAcpWindow);
        var dotnetHalf = Math.Round(1250 * 100.0 / chatAcpWindow);

        // ── 会话流字数（证明正文长短不参与统计）─────────────────────
        var samples = new List<ContextTextSample>
        {
            new(ContextTextKind.UserPrompt, new string('u', 1_200)),
            new(ContextTextKind.AssistantText, new string('a', 48_000)),
            new(ContextTextKind.Thought, new string('t', 6_400)),
            new(ContextTextKind.ToolInput, new string('i', 900)),
            new(ContextTextKind.ToolOutput, new string('o', 120_000)),
        };
        var tally = ContextBudget.TallyChars(samples);
        var tallyEstimated = ContextBudget.ApproximateTokensFromChars(tally.Total);

        // ── 断言 ─────────────────────────────────────────────────────
        Check(failures, "CTX-TURN-USED", chatAcpUsed == 138_837,
            $"ChatACP turnUsed={chatAcpUsed}（期望 138837，取 _meta.totalTokens 而非会话累计）");
        Check(failures, "CTX-WINDOW", chatAcpWindow == 250_000,
            $"ChatACP window={chatAcpWindow}（chatacp.contextWindow 缺省 250000）");
        Check(failures, "CTX-PERCENT", chatAcpPct == 56,
            $"ChatACP pct={chatAcpPct}（138837/250000=55.53%）");
        Check(failures, "CTX-CACHE-TURN",
            Math.Abs((chatAcpDisplay.TurnCacheHitRate ?? 0) - 138368.0 / 138488.0) < 1e-9,
            $"turnCacheHitRate={chatAcpDisplay.TurnCacheHitRate:0.000000}（138368/138488）");
        Check(failures, "CTX-CACHE-SESSION",
            Math.Abs((chatAcpDisplay.SessionCacheHitRate ?? 0) - 1882496.0 / 1888869.0) < 1e-9,
            $"sessionCacheHitRate={chatAcpDisplay.SessionCacheHitRate:0.000000}");
        Check(failures, "CTX-LIVE-META", liveTotal == 45_421,
            $"通知根 _meta.totalTokens={liveTotal}（形状对齐 ChatACP 单测 45421）");
        Check(failures, "CTX-GATE-FIRST", gateFirst, "首批实时值应被接受");
        Check(failures, "CTX-GATE-DEDUPE", !gateDup, "同值应被去重");
        Check(failures, "CTX-GATE-INTERVAL", !gateTooSoon, "1500ms 内的新值应被节流");
        Check(failures, "CTX-GATE-AFTER", gateAfterInterval, "间隔过后的新值应被接受");
        Check(failures, "CTX-LIVE-USED", liveUsed == 99_999,
            $"实时刷新后 turnUsed={liveUsed}（保留会话累计 1896483 不动）");
        Check(failures, "CTX-LIVE-KEEPS-SESSION",
            ContextBudget.MergeLive(chatAcpUsage, 99_999)?.Session?.TotalTokens == 1_896_483,
            "实时刷新只换本回合 totalTokens");
        Check(failures, "CTX-ROUND-JS", jsHalf == 1 && dotnetHalf == 0,
            $"used=1250/250000：ChatACP(Math.round)=1，Math.Round={dotnetHalf}（现口径 0%）");

        // 现口径的偏差（这三条断言是「差异存在」的证据，正好说明为什么要替换）。
        Check(failures, "CTX-DRIFT-LIVE", coaxLiveTotal is null,
            $"Coax 现口径读 update.totalTokens={coaxLiveTotal?.ToString() ?? "null"}"
            + $"（真实 grok 只有 _meta.totalTokens={liveTotal}）");
        Check(failures, "CTX-DRIFT-TURN", coaxTurnTotal == 1_896_483,
            $"Coax 现口径回合末取会话累计 totalTokens={coaxTurnTotal}（ChatACP 取本回合 138837）");
        Check(failures, "CTX-DRIFT-WINDOW", coaxWindow == 2_000_000 && coaxTurnPct == 95,
            $"Coax 现口径 window={coaxWindow} pct={coaxTurnPct}（ChatACP window=250000 pct=56）");
        Check(failures, "CTX-ROWS-IGNORED", tally.Total > 170_000 && ContextBudget.TurnUsed(chatAcpUsage) == 138_837,
            $"会话流 {tally.Total:N0} 字（≈{tallyEstimated:N0} tokens）不影响 turnUsed="
            + $"{ContextBudget.TurnUsed(chatAcpUsage)}");

        var report = BuildReport(
            chatAcpUsed, chatAcpWindow, chatAcpPct, chatAcpDisplay,
            liveTotal, gateFirst, gateDup, gateTooSoon, gateAfterInterval, liveUsed,
            coaxLiveTotal, mockLiveTotal, coaxTurnTotal, coaxWindow, coaxTurnPct,
            jsHalf, dotnetHalf, tally, tallyEstimated);

        Console.WriteLine(report);
        var outPath = WriteReport(report, failures);
        if (outPath is not null) Console.WriteLine($"  [CTX] tokens-report: {outPath}");
    }

    private static string BuildReport(
        long chatAcpUsed, int chatAcpWindow, double chatAcpPct, UsageDisplay display,
        long? liveTotal, bool gateFirst, bool gateDup, bool gateTooSoon, bool gateAfter, long liveUsed,
        long? coaxLiveTotal, long? mockLiveTotal, long? coaxTurnTotal, int coaxWindow, double coaxTurnPct,
        double jsHalf, double dotnetHalf, ContextCharTally tally, long tallyEstimated)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Coax Chat 输入栏上下文统计 · ChatACP 口径 vs Coax 现口径");
        sb.AppendLine("=========================================================");
        sb.AppendLine("ChatACP 源: D:\\SDK\\ChatACP @ 49ea2a0");
        sb.AppendLine("  分子 src/acp-module/usage/usageStats.ts turnUsedTokens()");
        sb.AppendLine("  分母 src/shared/config.ts getContextWindow()");
        sb.AppendLine("  百分比 webview-ui/src/chat/components/ContextDonut.tsx");
        sb.AppendLine("  实时值 src/acp-module/chat/sessionController.ts maybeUpdateLiveUsage()");
        sb.AppendLine("固定输入: src/__tests__/sessionControllerUsage.test.ts META + tool_call/_meta 45421");
        sb.AppendLine();
        sb.AppendLine("[1] 统计范围：客户端从不按字数估 token");
        sb.AppendLine("  ----------------------------------------------------------------");
        sb.AppendLine("  system prompt    agent 侧计入（客户端不可见）");
        sb.AppendLine("  历史消息         agent 侧计入");
        sb.AppendLine("  工具结果         agent 侧计入");
        sb.AppendLine("  附件（图片）     agent 侧计入，无客户端占位权重");
        sb.AppendLine("  当前输入         计入本回合输入 token");
        sb.AppendLine("  会话流正文       不参与（见 [5]）");
        sb.AppendLine();
        sb.AppendLine("[2] 同一份报文，两个口径的读数");
        sb.AppendLine("  ----------------------------------------------------------------");
        sb.AppendLine($"  {"项目",-18}{"ChatACP",16}{"Coax 现口径",16}  差值");
        sb.AppendLine($"  {"本回合 used",-18}{chatAcpUsed,16:N0}{coaxTurnTotal?.ToString("N0") ?? "0",16}  "
                      + $"{(coaxTurnTotal ?? 0) - chatAcpUsed:+#,0;-#,0;0}");
        sb.AppendLine($"  {"分母 window",-18}{chatAcpWindow,16:N0}{coaxWindow,16:N0}  {coaxWindow - chatAcpWindow:+#,0;-#,0;0}");
        sb.AppendLine($"  {"百分比",-18}{chatAcpPct,15:0}%{coaxTurnPct,15:0}%  {coaxTurnPct - chatAcpPct:+0;-0;0}pt");
        sb.AppendLine($"  {"实时值(工具中)",-18}{(liveTotal ?? 0),16:N0}{coaxLiveTotal?.ToString("N0") ?? "0",16}  "
                      + $"{(coaxLiveTotal ?? 0) - (liveTotal ?? 0):+#,0;-#,0;0}");
        sb.AppendLine();
        sb.AppendLine("[3] 实时刷新（回合中）");
        sb.AppendLine("  ----------------------------------------------------------------");
        sb.AppendLine($"  通知根 _meta.totalTokens          = {liveTotal?.ToString("N0") ?? "null"}");
        sb.AppendLine($"  ChatACP 门控 首批/同值/太快/过后  = {gateFirst}/{!gateDup}/{!gateTooSoon}/{gateAfter}");
        sb.AppendLine($"  ChatACP 刷新后 used               = {liveUsed:N0}（会话累计保持 1,896,483）");
        sb.AppendLine($"  Coax 读 update.totalTokens        = {coaxLiveTotal?.ToString("N0") ?? "null"}（真实 grok 无此字段）");
        sb.AppendLine($"  Coax 读 mock usage_update.total   = {mockLiveTotal?.ToString("N0") ?? "null"}（仅模拟器生效）");
        sb.AppendLine();
        sb.AppendLine("[4] 舍入与 Cache 命中率");
        sb.AppendLine("  ----------------------------------------------------------------");
        sb.AppendLine($"  used=1250 / 250000     ChatACP={jsHalf:0}%  Math.Round={dotnetHalf:0}%");
        sb.AppendLine($"  Cache 命中率 回合      {display.TurnCacheHitRate:0.000000}（138368/138488）");
        sb.AppendLine($"  Cache 命中率 会话      {display.SessionCacheHitRate:0.000000}（1882496/1888869）");
        sb.AppendLine();
        sb.AppendLine("[5] 会话流字数（诊断，不参与统计）");
        sb.AppendLine("  ----------------------------------------------------------------");
        sb.AppendLine($"  UserRow.Text              {tally.UserPrompt,12:N0}");
        sb.AppendLine($"  AssistantRow.Text         {tally.AssistantText,12:N0}");
        sb.AppendLine($"  ThoughtRow.Text           {tally.Thought,12:N0}");
        sb.AppendLine($"  ToolRow 入参              {tally.ToolInput,12:N0}");
        sb.AppendLine($"  ToolRow.Sections[].Body   {tally.ToolOutput,12:N0}");
        sb.AppendLine($"  合计                      {tally.Total,12:N0} 字 ≈ {tallyEstimated:N0} tokens（4 字/token 粗估）");
        sb.AppendLine("  结论：正文再长 100 倍，ChatACP 环上的 used 仍是 agent 上报值。");
        sb.AppendLine();
        sb.AppendLine("[6] 待替换调用点（详见 developer 回复）");
        sb.AppendLine("  desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs");
        sb.AppendLine("    6192-6201  UsageUpdate 分支 → 改读 update.Meta[\"totalTokens\"] + LiveUsageGate");
        sb.AppendLine("    6231-6240  TurnCompleted  → 不再用 update.usage（会话累计）；ChatACP 不读这条");
        sb.AppendLine("    3788-3811  ContextDonutPercent/Title → ContextBudget.Percent/Title");
        sb.AppendLine("    3851-3857  ContextWindowTokens → ContextBudget.ResolveWindow");
        sb.AppendLine("    5943-5954  OnTurnCompleted  → ContextBudget.FromPromptResult(result.Raw) 权威值");
        sb.AppendLine("    9605       worker 环 → ContextBudget.TurnUsed(ActiveSessionUsage)");
        return sb.ToString();
    }

    private static string? WriteReport(string report, List<string> failures)
    {
        var path = Environment.GetEnvironmentVariable("COAX_CTX_OUT");
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(Path.GetTempPath(), "coax-context-stats.tokens.txt");
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, report, new UTF8Encoding(false));
            var back = File.ReadAllText(path, Encoding.UTF8);
            if (back.Contains('\uFFFD') || back.Length != report.Length)
            {
                failures.Add($"ctx: 报告回读不一致 len={back.Length}/{report.Length}");
                return null;
            }
            return path;
        }
        catch (Exception ex)
        {
            failures.Add($"ctx: 写报告失败 {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void Check(List<string> failures, string tag, bool ok, string detail)
    {
        Console.WriteLine($"  [{(ok ? "OK" : "FAIL")}] {tag} {detail}");
        if (!ok) failures.Add($"{tag}: {detail}");
    }
}
