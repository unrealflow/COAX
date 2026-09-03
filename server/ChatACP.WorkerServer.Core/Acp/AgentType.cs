using System.Text.RegularExpressions;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>Agent type 判别（agentArgs.ts AgentType 同构）。</summary>
public static class AgentTypes
{
    public const string Generic = "generic";
    public const string Reasonix = "reasonix";
    public const string Grok = "grok";
    public const string Myflicker = "myflicker";
}

/// <summary>
/// agentArgs.ts 移植：buildAgentArgs / flattenCliArgTokens / approvalModeToPolicy /
/// detectAgentType。任务说明允许简化 detectAgentType（按 command 关键词识别）。
/// </summary>
public static class AgentType
{
    /// <summary>
    /// 构造 spawn 参数表：无注入——直接 flatten baseArgs（TS 版同语义，
    /// approvalMode 不再影响 CLI args，只驱动客户端权限策略）。
    /// </summary>
    public static List<string> BuildAgentArgs(IEnumerable<string> baseArgs) =>
        FlattenCliArgTokens(baseArgs);

    /// <summary>
    /// approvalMode → 客户端权限策略：
    /// auto / yolo / dontask → allowAll；ask / default / plan → ask；
    /// 其它（autoEdit、空、null）→ null（调用方保留自己的回退值）。
    /// </summary>
    public static string? ApprovalModeToPolicy(string? mode)
    {
        return (mode ?? "").Trim().ToLowerInvariant() switch
        {
            "auto" or "yolo" or "dontask" => "allowAll",
            "ask" or "default" or "plan" => "ask",
            _ => null,
        };
    }

    /// <summary>
    /// 摊平 agents.json 常见误配（多个 CLI token 写成一个字符串，
    /// 如 ["agent stdio"] → ["agent","stdio"]）。
    /// 带路径分隔符、含 '='、或以引号开头的 token 不拆（路径/带值 flag/有意引号）。
    /// </summary>
    public static List<string> FlattenCliArgTokens(IEnumerable<string> args)
    {
        var joinedTokenRegex = new Regex(@"\s");
        var outArgs = new List<string>();
        foreach (var raw in args)
        {
            var a = raw ?? "";
            if (a.Length == 0) continue;
            var looksLikeJoinedCommands =
                joinedTokenRegex.IsMatch(a) &&
                !a.Contains('/') && !a.Contains('\\') &&
                !a.Contains('=') &&
                !(a.StartsWith('"') || a.StartsWith('\''));
            if (looksLikeJoinedCommands)
            {
                var parts = a.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1) { outArgs.AddRange(parts); continue; }
            }
            outArgs.Add(a);
        }
        return outArgs;
    }

    /// <summary>
    /// 从 command 探测 agent 类型：取 basename（去目录、去扩展名、去 .cmd shim
    /// 后缀）匹配已知 agent 名。简化自 TS（reasonix/grok*/myflicker 之外一概 generic；
    /// dsh 按 agentName 判定，与 ChatACP agent.ts 一致）。
    /// </summary>
    public static string DetectAgentType(string command)
    {
        if (string.IsNullOrEmpty(command)) return AgentTypes.Generic;
        var name = Path.GetFileNameWithoutExtension(command.Trim());
        name = Regex.Replace(name, @"\.cmd$", "", RegexOptions.IgnoreCase).ToLowerInvariant();
        if (name == "reasonix") return AgentTypes.Reasonix;
        // grok.exe / grok-0.2.99 → grok
        if (name == "grok" || name.StartsWith("grok-")) return AgentTypes.Grok;
        if (name == "myflicker") return AgentTypes.Myflicker;
        // dsh → generic（与 ChatACP detectAgentType 一致：dsh 不靠 command 判别）。
        return AgentTypes.Generic;
    }
}
