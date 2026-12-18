namespace Coax.Acp;

/// <summary>启动参数（决策 §11-4 自动批准、§11-6 独立后端）。</summary>
public sealed class GrokLaunchOptions
{
    /// <summary>会话 cwd（也是工作区边界根）。</summary>
    public required string Cwd { get; init; }

    /// <summary>null → <see cref="GrokLocation.ResolveExecutable"/>。</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>启动模型（<c>-m</c>）；null → 交给 CLI 的当前模型。</summary>
    public string? Model { get; init; }

    /// <summary>推理强度（<c>--reasoning-effort</c>）。</summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>
    /// 是否传 <c>--always-approve</c>（B1-A：缺省 <c>false</c>，由显式策略开启；
    /// 窗口会话按 <c>!ApprovalAskMode</c> 传入）。
    /// </summary>
    public bool AlwaysApprove { get; init; }

    /// <summary>额外参数（透传给 <c>grok agent</c>，插在 <c>stdio</c> 之前）。</summary>
    public IReadOnlyList<string> ExtraArgs { get; init; } = [];

    /// <summary>
    /// 逐字命令行：非空时不再拼 <c>grok agent … stdio</c>，直接按
    /// <see cref="CommandOverride"/> + <see cref="ArgsOverride"/> spawn。
    /// <c>~/.chatacp/agents.json</c> 里各 agent 的开关面互不相同（<c>kimi acp</c>、
    /// <c>codex-acp</c>、<c>agy_acp_server.exe</c>），原样透传才能都跑起来。
    /// </summary>
    public string? CommandOverride { get; init; }

    /// <summary><see cref="CommandOverride"/> 生效时的完整参数表（第一个参数不是 exe）。</summary>
    public IReadOnlyList<string> ArgsOverride { get; init; } = [];

    /// <summary>MCP 内联输出上限；Grok 默认 20 KB 会截断 <c>view_image</c> 的 data URI。</summary>
    public int MaxMcpOutputBytes { get; init; } = 10 * 1024 * 1024;

    public IReadOnlyDictionary<string, string> ExtraEnv { get; init; } =
        new Dictionary<string, string>();

    public Action<string>? Log { get; init; }
}

/// <summary>解析后的启动形态（command / args / env）。</summary>
public sealed record GrokLaunchProfile(
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env)
{
    public static GrokLaunchProfile Create(GrokLaunchOptions o)
    {
        // 预设的逐字命令行（agents.json 的 `command` / `args`）：原样 spawn。
        // 环境变量只并 ExtraEnv —— `GROK_MAX_MCP_OUTPUT_BYTES` 是 grok 专有旋钮，
        // 塞给 kimi / codex 之类只会污染它们的环境。
        if (!string.IsNullOrWhiteSpace(o.CommandOverride))
        {
            var verbatimEnv = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in o.ExtraEnv) verbatimEnv[kv.Key] = kv.Value;
            return new GrokLaunchProfile(o.CommandOverride!, o.ArgsOverride, verbatimEnv);
        }

        var command = string.IsNullOrWhiteSpace(o.ExecutablePath)
            ? GrokLocation.ResolveExecutable()
            : o.ExecutablePath!;

        var args = new List<string> { "agent" };
        if (!string.IsNullOrWhiteSpace(o.Model)) { args.Add("-m"); args.Add(o.Model!); }
        if (!string.IsNullOrWhiteSpace(o.ReasoningEffort))
        {
            args.Add("--reasoning-effort");
            args.Add(o.ReasoningEffort!);
        }
        if (o.AlwaysApprove) args.Add("--always-approve");
        // leader 不可用时的本地 stdio 回退：恒定 --no-leader，避免 CLI 自己再接一次共享后端
        //（leader 通道由 GrokSession 显式接管，不回落到 CLI 的隐式接入）。
        args.Add("--no-leader");
        if (o.ExtraArgs.Count > 0) args.AddRange(o.ExtraArgs);
        args.Add("stdio");

        var env = BuildAgentEnv(o.MaxMcpOutputBytes, o.ExtraEnv);

        return new GrokLaunchProfile(command, args, env);
    }

    /// <summary>
    /// grok agent 进程的环境底板：MCP 内联输出上限 + 预设自带 env。
    /// leader 的 detached 拉起复用同一份，否则共享后端拿不到 10 MiB 上限，
    /// <c>view_image</c> 的 data URI 会被 CLI 默认的 20 KB 截断。
    /// </summary>
    public static Dictionary<string, string> BuildAgentEnv(
        int maxMcpOutputBytes, IReadOnlyDictionary<string, string>? extraEnv)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GROK_MAX_MCP_OUTPUT_BYTES"] = maxMcpOutputBytes.ToString(),
        };
        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv) env[kv.Key] = kv.Value;
        }
        return env;
    }

    public string ArgsForLog()
    {
        var parts = new List<string> { Quote(Path.GetFileName(Command)) };
        foreach (var a in Args) parts.Add(Quote(a));
        return string.Join(' ', parts);

        static string Quote(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;
    }
}
