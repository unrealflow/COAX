using Coax.Desktop.Services;

namespace Coax.Desktop.Services.Orchestrator;

/// <summary>
/// 任务编排策略块 <c>workers.orchestrator</c>（对齐 ChatACP <c>getOrchestratorConfig</c>）：
/// 默认开启；缺省项与夹取范围见各字段注释，缺省 <c>llm</c> 复用 <c>wci.llm</c>（见 <see cref="OrchestratorPlanner.ResolveLlmConfig"/>）。
/// </summary>
public sealed record OrchestratorPolicy(
    bool Enabled,
    bool GoalFromPlan,
    int MaxSteps,
    int MaxStoreChars,
    int PlanTimeoutMs,
    int RequestTimeoutMs,
    int KeepPlans)
{
    public const int DefaultMaxSteps = 8;
    public const int DefaultMaxStoreChars = 12_000;
    public const int DefaultPlanTimeoutMs = 150_000;
    public const int DefaultRequestTimeoutMs = 600_000;
    public const int DefaultKeepPlans = 20;

    /// <summary>每次调用都重读 agents.json（配置改动不要求重启）；显式 <c>false</c> 才关闭。</summary>
    public static OrchestratorPolicy Read(SharedConfig config) => new(
        config.GetBool("workers", "orchestrator", "enabled") ?? true,
        config.GetBool("workers", "orchestrator", "goalFromPlan") ?? true,
        Clamp(config.GetInt("workers", "orchestrator", "maxSteps"), DefaultMaxSteps, 1, 32),
        Clamp(config.GetInt("workers", "orchestrator", "maxStoreChars"), DefaultMaxStoreChars, 1_000, 60_000),
        // 0 = 不设整体截止（用户取消仍生效）；正值夹到 2 s–1 h。
        Limit(config.GetInt("workers", "orchestrator", "planTimeoutMs"), DefaultPlanTimeoutMs, 2_000, 3_600_000),
        // 0 = 不设单次尝试截止（仅受 planTimeoutMs 约束）。
        Limit(config.GetInt("workers", "orchestrator", "requestTimeoutMs"), DefaultRequestTimeoutMs,
            2_000, 3_600_000),
        Clamp(config.GetInt("workers", "orchestrator", "keepPlans"), DefaultKeepPlans, 1, 200));

    private static int Clamp(int? value, int fallback, int min, int max) =>
        value is null ? fallback : Math.Clamp(value.Value, min, max);

    private static int Limit(int? value, int fallback, int min, int max)
    {
        if (value is null) return fallback;
        if (value.Value == 0) return 0;
        return Math.Clamp(value.Value, min, max);
    }
}
