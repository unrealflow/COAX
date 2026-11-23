using System.Security.Cryptography;
using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// loopback 令牌比较（G8）：先各自 SHA-256 再 <see cref="CryptographicOperations.FixedTimeEquals"/>，
/// 既常量时间，也不让长度差通过耗时泄露。
/// </summary>
public static class TokenGuard
{
    public static bool Matches(string provided, string expected)
    {
        if (provided.Length == 0 || expected.Length == 0) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}