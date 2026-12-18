using ChatACP.WorkerServer.Core.Local;

namespace Coax.Desktop.Services;

/// <summary>
/// loopback 令牌比较（G8）：统一委托 <see cref="LocalEndpointPolicy.Matches"/>
/// （双侧 SHA-256 + <see cref="System.Security.Cryptography.CryptographicOperations.FixedTimeEquals"/>）。
/// </summary>
public static class TokenGuard
{
    public static bool Matches(string provided, string expected) =>
        LocalEndpointPolicy.Matches(provided, expected);
}
