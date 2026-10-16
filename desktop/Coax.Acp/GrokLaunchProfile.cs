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

    /// <summary>默认自动批准（对齐 ChatACP 预设的 <c>approvalMode: auto</c>）。</summary>
    public bool AlwaysApprove { get; init; } = true;

    /// <summary>额外参数（透传给 <c>grok agent</c>，插在 <c>stdio</c> 之前）。</summary>
    public IReadOnlyList<string> ExtraArgs { get; init; } = [];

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
        // 决策 §11-6：独立后端，恒定 --no-leader（不可配置，避免与用户 CLI 会话争抢共享后端）。
        args.Add("--no-leader");
        if (o.ExtraArgs.Count > 0) args.AddRange(o.ExtraArgs);
        args.Add("stdio");

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GROK_MAX_MCP_OUTPUT_BYTES"] = o.MaxMcpOutputBytes.ToString(),
        };
        foreach (var kv in o.ExtraEnv) env[kv.Key] = kv.Value;

        return new GrokLaunchProfile(command, args, env);
    }

    public string ArgsForLog()
    {
        var parts = new List<string> { Quote(Path.GetFileName(Command)) };
        foreach (var a in Args) parts.Add(Quote(a));
        return string.Join(' ', parts);

        static string Quote(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;
    }
}
