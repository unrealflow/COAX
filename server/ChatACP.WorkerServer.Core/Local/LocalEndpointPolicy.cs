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
    /// <param name="allowForwardedLoopbackPort">
    /// SSH 反向转发（ssh -R）模式：远端请求的 Host 端口是远端分配端口，与本机监听端口不同，
    /// 此时只要求主机名为回环地址与合法端口；本机模式保持严格匹配当前监听端口。
    /// </param>
    public static bool HostAllowed(string? hostHeader, int port, bool allowForwardedLoopbackPort = false)
    {
        if (port <= 0 || string.IsNullOrWhiteSpace(hostHeader)) return false;
        var host = hostHeader.Trim();
        if (!allowForwardedLoopbackPort)
        {
            return string.Equals(host, "127.0.0.1:" + port, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "localhost:" + port, StringComparison.OrdinalIgnoreCase);
        }
        const string v4 = "127.0.0.1:";
        const string name = "localhost:";
        if (host.StartsWith(v4, StringComparison.OrdinalIgnoreCase)) return IsValidPort(host[v4.Length..]);
        if (host.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return IsValidPort(host[name.Length..]);
        return false;
    }

    /// <summary>
    /// Origin 头：缺失放行（本地 agent / MCP 客户端通常不带）；存在时只接受当前监听端口的
    /// http://127.0.0.1 / http://localhost（SSH 反向转发模式放开端口，见 <see cref="HostAllowed"/>）。
    /// </summary>
    public static bool OriginAllowed(string? originHeader, int port, bool allowForwardedLoopbackPort = false)
    {
        if (string.IsNullOrWhiteSpace(originHeader)) return true;
        if (port <= 0) return false;
        var origin = originHeader.Trim();
        if (!allowForwardedLoopbackPort)
        {
            return string.Equals(origin, "http://127.0.0.1:" + port, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(origin, "http://localhost:" + port, StringComparison.OrdinalIgnoreCase);
        }
        const string v4 = "http://127.0.0.1:";
        const string name = "http://localhost:";
        if (origin.StartsWith(v4, StringComparison.OrdinalIgnoreCase)) return IsValidPort(origin[v4.Length..]);
        if (origin.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return IsValidPort(origin[name.Length..]);
        return false;
    }

    private static bool IsValidPort(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 5) return false;
        foreach (var ch in token)
            if (ch < '0' || ch > '9') return false;
        return int.TryParse(token, out var port) && port > 0 && port <= 65535;
    }

    /// <summary>Host 与 Origin 同时通过。</summary>
    public static bool HeadersAllowed(string? hostHeader, string? originHeader, int port,
        bool allowForwardedLoopbackPort = false) =>
        HostAllowed(hostHeader, port, allowForwardedLoopbackPort) &&
        OriginAllowed(originHeader, port, allowForwardedLoopbackPort);

    /// <summary>
    /// /health 与 / 的最小应答体：只保留 <c>ok:true</c>。
    /// 外部契约（ChatACP dsh sidecar probeWindow）要求 200 + JSON <c>ok:true</c>，且不加鉴权。
    /// </summary>
    public static JsonObject HealthPayload() => new() { ["ok"] = true };

    /// <summary>本地桥请求体默认字符上限（B1-5 / S-13）：1 MiB，超限由调用方回 413。</summary>
    /// <remarks>
    /// 有界读取按 UTF-8 解码后的字符计数（非 ASCII 文本下字符上限先触发）。
    /// Content-Length 是字节数，预检共用同一数值（见 <see cref="DefaultMaxBodyBytes"/>）。
    /// </remarks>
    public const int DefaultMaxBodyChars = 1024 * 1024;

    /// <summary>本地桥 Content-Length 字节预检上限（P2-5）：与 <see cref="DefaultMaxBodyChars"/> 同值 1 MiB。</summary>
    public const int DefaultMaxBodyBytes = DefaultMaxBodyChars;

    /// <summary>
    /// MCP 回环 HTTP 请求体上限（P2-1）：32 KiB 字符，有界读取按 UTF-8 解码后的字符计数；
    /// 超限由 <c>McpRelay</c> 回 413 <c>payload-too-large</c>。
    /// 桌面管道单行帧上限为 64 KiB 字符（<c>Program.MaxForwardLineChars</c>）；MCP 转发请求用
    /// 非转义 Unicode JSON 序列化，非 ASCII 正文按 1 字符计，但正文内的引号 / 反斜杠仍会翻倍，
    /// 极端情况下超帧由桌面回错误帧（中继 413），不是硬保证。
    /// </summary>
    public const int MaxMcpBodyChars = 32 * 1024;

    /// <summary>
    /// MCP 请求体 Content-Length 字节预检上限（P1-2）：UTF-8 每个 UTF-16 字符最多 3 字节
    /// （BMP 3 字节 / 1 字符；补充平面 4 字节 / 2 字符），取 <see cref="MaxMcpBodyChars"/> * 3，
    /// 保证不会把字节数大于字符上限、但解码后字符数未超限的非 ASCII 请求提前 413。
    /// 真正上限仍由 <see cref="ReadBoundedTextAsync"/> 的字符计数裁决。
    /// </summary>
    public const int MaxMcpBodyBytes = MaxMcpBodyChars * 3;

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
