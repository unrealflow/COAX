using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Local;

/// <summary>
/// 本地端点统一策略（B1-1 / S-07）：命名管道只允许当前用户、loopback 令牌常量时间比较、
/// 回环 HTTP 校验 Host / Origin、/health 只回存活状态。桌面端、AcpHost 与 Core 共用这一份实现。
/// </summary>
public static class LocalEndpointPolicy
{
    /// <summary>MCP 管道 / AcpHost 管道 / 单实例管道的统一创建选项（仅当前用户可连）。</summary>
    public const PipeOptions CurrentUserPipe = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    /// <summary>创建只允许当前用户连接的命名管道服务端（所有本地管道统一走这里）。</summary>
    public static NamedPipeServerStream CreateUserPipe(string pipeName, PipeDirection direction,
        int maxServerInstances) =>
        new(pipeName, direction, maxServerInstances, PipeTransmissionMode.Byte, CurrentUserPipe);

    /// <summary>token 比较：两侧各自 SHA-256 后再常量时间比较，长度差不通过耗时泄露。</summary>
    public static bool Matches(string? provided, string? expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected)) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Host 头只接受当前监听端口的 127.0.0.1 / localhost（防 DNS rebinding）。</summary>
    public static bool HostAllowed(string? hostHeader, int port)
    {
        if (port <= 0 || string.IsNullOrWhiteSpace(hostHeader)) return false;
        var host = hostHeader.Trim();
        return string.Equals(host, "127.0.0.1:" + port, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "localhost:" + port, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Origin 头：缺失放行（本地 agent / MCP 客户端通常不带）；存在时只接受当前监听端口的
    /// http://127.0.0.1 / http://localhost。
    /// </summary>
    public static bool OriginAllowed(string? originHeader, int port)
    {
        if (string.IsNullOrWhiteSpace(originHeader)) return true;
        if (port <= 0) return false;
        var origin = originHeader.Trim();
        return string.Equals(origin, "http://127.0.0.1:" + port, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(origin, "http://localhost:" + port, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Host 与 Origin 同时通过。</summary>
    public static bool HeadersAllowed(string? hostHeader, string? originHeader, int port) =>
        HostAllowed(hostHeader, port) && OriginAllowed(originHeader, port);

    /// <summary>
    /// /health 与 / 的最小应答体：只保留 <c>ok:true</c>。
    /// 外部契约（ChatACP dsh sidecar probeWindow）要求 200 + JSON <c>ok:true</c>，且不加鉴权。
    /// </summary>
    public static JsonObject HealthPayload() => new() { ["ok"] = true };

    /// <summary>本地桥请求体默认字符上限（B1-5 / S-13）：1 MiB，超限由调用方回 413。</summary>
    public const int DefaultMaxBodyChars = 1024 * 1024;

    /// <summary>
    /// 有界读取请求体（B1-5 / S-13）：按块读 UTF-8 字符并累计，超过 <paramref name="maxChars"/>
    /// 立即停止并返回 <c>(null, true)</c>，不继续增长缓冲。
    /// </summary>
    public static async Task<(string? Text, bool Exceeded)> ReadBoundedTextAsync(Stream stream, int maxChars,
        CancellationToken ct = default)
    {
        if (maxChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChars));
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 8192, leaveOpen: true);
        var sb = new StringBuilder();
        var buffer = new char[8192];
        while (true)
        {
            var n = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (n <= 0) return (sb.ToString(), false);
            if (sb.Length + n > maxChars) return (null, true);
            sb.Append(buffer, 0, n);
        }
    }
}
