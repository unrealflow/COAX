namespace Coax.Desktop.Services;

/// <summary>
/// cron 作业的「跑完脚本让 agent 看日志」段（对齐 ChatACP cronScheduler.ts runAgent 段，54a7c14）。
/// <para>
/// 语义：脚本先跑、日志落盘，然后把 <b>日志路径</b>（绝不含正文）交给 agent 分析，
/// agent 的最终回答才是推给飞书的卡片正文。<c>channels</c> 为空时仍然跑 agent，只是不推。
/// </para>
/// <para>
/// 与 ChatACP 的一处刻意差异：ChatACP <c>runAgent=false</c> 时完全忽略 channels；
/// COAX 旧作业都只填了 channels 没有 runAgent，直接照搬会让既有推送静默消失，
/// 因此 <c>runAgent=false</c> 保留原有的「脚本结果卡片」语义（超集，不丢行为）。
/// </para>
/// </summary>
public sealed record CronAgentRequest(
    string JobId, string Workspace, string Prompt, string LogPath, int TimeoutMs);

/// <summary>agent 段结果：<see cref="Ok"/> 为 false 时 <see cref="Error"/> 会以 <c>skipped: …</c> 写进卡片。</summary>
public sealed record CronAgentResult(bool Ok, string? FinalText, string? Error, bool TimedOut)
{
    public static CronAgentResult Skipped(string reason) => new(false, null, reason, false);
}

/// <summary>cron agent 段的纯函数部分（提示词拼装 / 超时归一），便于单测。</summary>
public static class CronAgentPrompt
{
    /// <summary>agent 段默认超时（3 分钟，与 ChatACP cronScheduler DEFAULT_AGENT_TIMEOUT_MS 同值）。</summary>
    public const int DefaultTimeoutMs = 180_000;

    /// <summary>
    /// 把作业里的 <c>agentPrompt</c> 模板拼成真提示词：
    /// 替换 <c>{logPath}</c>；替换后仍不含路径就补一行 <c>Log file path: …</c>
    /// （否则 agent 手里只有一句「看下日志」而不知道看哪份）。
    /// </summary>
    public static string Compose(string template, string logPath)
    {
        var prompt = (template ?? "").Replace("{logPath}", logPath ?? "", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(logPath) && !prompt.Contains(logPath, StringComparison.Ordinal))
            prompt = prompt.TrimEnd() + "\n\nLog file path: " + logPath;
        return prompt;
    }

    /// <summary>作业级超时优先；非法值（≤0）回落到默认。</summary>
    public static int ResolveTimeout(int? jobTimeoutMs) =>
        jobTimeoutMs is { } ms && ms > 0 ? ms : DefaultTimeoutMs;

    /// <summary>
    /// turn 校验失败回传原会话的默认提示词（对齐 ChatACP validation fix：只给日志路径，不内联正文）。
    /// 自定义模板支持 <c>{jobId}</c> / <c>{exitCode}</c> / <c>{logPath}</c>。
    /// </summary>
    public const string DefaultFixTemplate = """
        [COAX Validation] 作业 `{jobId}` 的校验脚本失败（exit code {exitCode}）。
        Log file path: `{logPath}`
        需要失败细节时读取该日志；完整日志正文不会内联进本提示词。
        请修复代码，让这个校验脚本通过。
        约束：
        - 只修失败需要的范围，不要扩大改动。
        - 不要停用或删除校验作业来「通过」。
        - 这是唯一一轮自动修复；修完后会再跑一次校验做复检，复检失败不再自动回传。
        """;

    /// <summary>拼装 turn 校验失败的 fix 提示词；空模板用内置文案。</summary>
    public static string ComposeFix(string jobId, string? template, int? exitCode, string? logPath)
    {
        var raw = string.IsNullOrWhiteSpace(template) ? DefaultFixTemplate : template!;
        var code = exitCode?.ToString() ?? "unknown";
        var path = logPath ?? "";
        var prompt = raw
            .Replace("{jobId}", jobId ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{exitCode}", code, StringComparison.OrdinalIgnoreCase)
            .Replace("{logPath}", path, StringComparison.OrdinalIgnoreCase);
        if (path.Length > 0 && !prompt.Contains(path, StringComparison.Ordinal))
            prompt = prompt.TrimEnd() + "\n\nLog file path: " + path;
        return prompt;
    }

    /// <summary>agent 段是否值得跑：<c>runAgent</c> 为真且模板非空。</summary>
    public static bool ShouldRun(bool runAgent, string? template) =>
        runAgent && !string.IsNullOrWhiteSpace(template);
}
