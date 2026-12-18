using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace ChatACP.WorkerServer.Core.Local;

/// <summary>
/// MCP 回环 HTTP 的会话 ID 登记表（B1-3 / S-06）：<c>coax-&lt;32 hex&gt;</c> 随机生成，
/// 记录最后使用时间并在超时后失效（TTL）；失效或未知 ID 到来时为一个新会话签发新 ID，
/// 不断开既有客户端（MCP 客户端只回传响应头里的 ID，重连后也能平滑换新）。
/// </summary>
public sealed class McpSessionRegistry
{
    /// <summary>会话空闲 TTL（与常见 Streamable HTTP 会话一致：30 分钟）。</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly Func<DateTimeOffset> _utcNow;

    public McpSessionRegistry(TimeSpan? ttl = null, Func<DateTimeOffset>? utcNow = null)
    {
        _ttl = ttl ?? DefaultTtl;
        if (_ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>当前有效会话数（清理超时后）。</summary>
    public int Count
    {
        get
        {
            Prune();
            return _sessions.Count;
        }
    }

    /// <summary>为当前请求确定会话 ID：已知且未超时则续期并沿用；否则签发新 ID。</summary>
    public string TouchOrIssue(string? presented)
    {
        var now = _utcNow();
        if (!string.IsNullOrEmpty(presented) && _sessions.TryGetValue(presented, out var last))
        {
            if (now - last <= _ttl)
            {
                _sessions[presented] = now;
                return presented;
            }
            _sessions.TryRemove(presented, out _);
        }
        Prune();
        var id = NewId();
        _sessions[id] = now;
        return id;
    }

    /// <summary>会话 ID 是否仍在有效期内（不续期）。</summary>
    public bool IsActive(string? id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        return _sessions.TryGetValue(id, out var last) && _utcNow() - last <= _ttl;
    }

    /// <summary>显式移除会话（DELETE / 会话结束）。</summary>
    public bool Remove(string? id) => !string.IsNullOrEmpty(id) && _sessions.TryRemove(id, out _);

    /// <summary>清理超时会话，返回清理条数。</summary>
    public int Prune()
    {
        var now = _utcNow();
        var removed = 0;
        foreach (var pair in _sessions)
        {
            if (now - pair.Value > _ttl && _sessions.TryRemove(pair.Key, out _)) removed++;
        }
        return removed;
    }

    /// <summary>生成新的随机会话 ID：<c>coax-</c> + 16 字节随机数的 32 位小写十六进制。</summary>
    public static string NewId()
    {
        return "coax-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }
}
