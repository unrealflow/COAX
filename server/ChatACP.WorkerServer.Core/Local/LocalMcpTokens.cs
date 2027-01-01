using System.Security.Cryptography;
using System.Text;

namespace ChatACP.WorkerServer.Core.Local;

/// <summary>
/// 本地 MCP 桥的角色 token 派生与识别：桌面 <c>McpBridge</c> 与 <c>Coax.AcpHost.McpRelay</c> 共用同一口径。
/// primary 直接使用主 token；worker / master 使用 SHA-256 派生值（不可反推主 token）。
/// HTTP 入口只负责确认「是本进程发出的角色 token」，具体角色与工具门控仍由桌面侧按来源裁决。
/// </summary>
public static class LocalMcpTokens
{
    public const string PrimaryRole = "primary";
    public const string WorkerRole = "worker";
    public const string MasterRole = "master";

    /// <summary>按调用来源派生 bearer：master → master 派生 token；worker* → worker 派生 token；其余 → 主 token。</summary>
    public static string ForRole(string token, string? caller)
    {
        if (string.Equals(caller, MasterRole, StringComparison.Ordinal)) return Master(token);
        if (caller is not null && caller.StartsWith(WorkerRole, StringComparison.Ordinal)) return Worker(token);
        return token;
    }

    public static string Worker(string token) => Derive(token + ":worker");

    public static string Master(string token) => Derive(token + ":master");

    /// <summary>由请求携带的 token 判定调用来源；未知或空返回 null。比较走常量时间。</summary>
    public static string? CallerOf(string? provided, string token)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(token)) return null;
        if (LocalEndpointPolicy.Matches(provided, token)) return PrimaryRole;
        if (LocalEndpointPolicy.Matches(provided, Worker(token))) return WorkerRole;
        if (LocalEndpointPolicy.Matches(provided, Master(token))) return MasterRole;
        return null;
    }

    /// <summary>HTTP 入口预检：主 token 与所有角色派生 token 均放行，未知值拒绝。</summary>
    public static bool IsAuthorized(string? provided, string token) => CallerOf(provided, token) is not null;

    private static string Derive(string material) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
}
