using System.Buffers.Binary;
using System.Text;

namespace Coax.Acp.Leader;

/// <summary>
/// Grok leader 端点解析：把 leader socket 路径按 Rust <c>Path::hash</c> + SipHash-1-3
/// 推导成 Windows 命名管道名（对齐 ChatACP <c>leaderPipe.ts</c> 的逐字节实现）。
/// <para>
/// 金值来自 Rust <c>siphasher::sip::SipHasher13</c>：固定键 "groklead" / "er_pipe!"，
/// 哈希输入既包含路径字节，也包含 Rust <c>impl Hash for Path</c> 的组件分隔与 chunk_bits 尾串。
/// </para>
/// </summary>
public static class GrokLeaderEndpoint
{
    public const int LeaderProtocolVersion = 1;
    public const int MaxMessageSize = 64 * 1024 * 1024;
    public const int ConnectTimeoutMs = 5_000;
    public const int RegistrationResponseTimeoutMs = 10_000;
    public const int SpawnWaitTimeoutMs = 10_000;
    public const int DefaultReadyTimeoutMs = 120_000;
    public const int TakeoverWaitTimeoutMs = 3_000;
    public const int TakeoverSettleMs = 250;
    public const int EvictWaitTimeoutMs = 8_000;

    private const ulong SipHashK0 = 0x67726f6b6c656164UL; // "groklead"
    private const ulong SipHashK1 = 0x65725f7069706521UL; // "er_pipe!"
    private const ulong PrefixDiscriminantDisk = 5;

    /// <summary>UPSERT 判定用的管道枚举（Windows 仅 <c>\\.\pipe\grok-leader-&lt;16 hex&gt;</c>）。</summary>
    public static IReadOnlyList<string> ListLeaderPipes(string pipeRoot = @"\\.\pipe\", Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows()) return [];
        try
        {
            var names = Directory.EnumerateFileSystemEntries(pipeRoot)
                .Select(Path.GetFileName)
                .Where(name => name is { Length: 28 }
                               && name.StartsWith("grok-leader-", StringComparison.OrdinalIgnoreCase)
                               && name[12..].All(Uri.IsHexDigit))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return names!;
        }
        catch (Exception ex)
        {
            // 与「没有 leader 在跑」区分开：枚举失败要留原因（审计 D-10）。
            log?.Invoke($"[leader] 管道枚举失败（{pipeRoot}）：{ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    public static string ExpandHome(string path, string? homeDir = null)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var home = homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path == "~") return home;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(home, path[2..]);
        return path;
    }

    public static string DefaultLeaderSocketPath(string? homeDir = null) =>
        Path.Combine(homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".grok", "leader.sock");

    /// <summary>非生产实例：<c>~/.grok/leader&lt;suffix&gt;.sock</c>（suffix 只留字母数字 _-）。</summary>
    public static string SuffixedLeaderSocketPath(string suffix, string? homeDir = null)
    {
        var clean = new string((suffix ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-').ToArray());
        var name = clean.Length > 0 ? $"leader-{clean}.sock" : "leader.sock";
        return Path.Combine(homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".grok", name);
    }

    public static string LeaderPipeName(string socketPath, bool windows = true) =>
        $"grok-leader-{RustPathHash64(socketPath, windows):x16}";

    public static string LeaderPipePath(string socketPath, bool windows = true) =>
        @"\\.\pipe\" + LeaderPipeName(socketPath, windows);

    /// <summary>
    /// 端点候选（设计 §5.3 步骤 1–3）：显式 pipe → 显式 socket → 默认 socket → 唯一的已绑定管道。
    /// 多个 grok-leader 管道时不做猜测，必须显式 leaderPipe。
    /// </summary>
    public static IReadOnlyList<LeaderEndpointCandidate> LeaderEndpointCandidates(
        string? leaderPipe = null, string? leaderSocket = null, string? homeDir = null,
        bool windows = true, IReadOnlyList<string>? pipes = null, bool includeBoundPipes = true)
    {
        var outList = new List<LeaderEndpointCandidate>();
        var explicitPipe = (leaderPipe ?? "").Trim();
        if (explicitPipe.Length > 0)
        {
            string address;
            if (explicitPipe.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase))
                address = explicitPipe;
            else if (explicitPipe.StartsWith("//./pipe/", StringComparison.OrdinalIgnoreCase))
                address = @"\\.\pipe\" + explicitPipe["//./pipe/".Length..];
            else
                address = @"\\.\pipe\" + explicitPipe.TrimStart('\\');
            outList.Add(new LeaderEndpointCandidate(address, "leaderPipe"));
        }

        var explicitSocket = (leaderSocket ?? "").Trim();
        if (explicitSocket.Length > 0)
        {
            var resolved = ExpandHome(explicitSocket, homeDir);
            outList.Add(new LeaderEndpointCandidate(
                windows ? LeaderPipePath(resolved, windows) : resolved, "leaderSocket"));
        }

        var defaultSocket = DefaultLeaderSocketPath(homeDir);
        var defaultAddress = windows ? LeaderPipePath(defaultSocket, windows) : defaultSocket;
        if (!outList.Any(c => c.Address == defaultAddress))
            outList.Add(new LeaderEndpointCandidate(defaultAddress, "defaultSocket"));

        if (windows && includeBoundPipes)
        {
            var bound = pipes ?? ListLeaderPipes();
            if (bound.Count == 1)
            {
                var address = @"\\.\pipe\" + bound[0];
                if (!outList.Any(c => c.Address == address))
                    outList.Add(new LeaderEndpointCandidate(address, "pipeEnumeration"));
            }
        }
        return outList;
    }

    /// <summary>64 位 SipHash-1-3 of <see cref="RustPathHashInput"/>。</summary>
    public static ulong RustPathHash64(string rawPath, bool windows = true) =>
        SipHash13(RustPathHashInput(rawPath, windows), SipHashK0, SipHashK1);

    /// <summary>
    /// Rust <c>Path::hash</c> 的字节流：Windows 盘符前缀写 <c>Prefix::Disk</c> 判别式（5）与
    /// 大写盘符；逐组件写字节并累积 chunk_bits（每段 rotate-right 2 后累加）；尾部写 chunk_bits。
    /// </summary>
    public static byte[] RustPathHashInput(string rawPath, bool windows = true)
    {
        var sink = new List<byte>();
        var rest = rawPath ?? "";
        var verbatim = false;

        if (windows)
        {
            var verbatimMatch = System.Text.RegularExpressions.Regex.Match(rest, @"^\\\\\?\\([A-Za-z]):");
            var driveMatch = System.Text.RegularExpressions.Regex.Match(rest, @"^([A-Za-z]):");
            if (verbatimMatch.Success)
            {
                WriteUsize(sink, 2);
                sink.Add((byte)char.ToUpperInvariant(verbatimMatch.Groups[1].Value[0]));
                rest = rest[verbatimMatch.Length..];
                verbatim = true;
            }
            else if (driveMatch.Success)
            {
                WriteUsize(sink, PrefixDiscriminantDisk);
                sink.Add((byte)char.ToUpperInvariant(driveMatch.Groups[1].Value[0]));
                rest = rest[2..];
            }
        }

        var bytes = Encoding.UTF8.GetBytes(rest);
        var componentStart = 0;
        ulong chunkBits = 0;

        void Emit(int start, int end)
        {
            if (end <= start) return;
            for (var i = start; i < end; i++) sink.Add(bytes[i]);
            chunkBits = (chunkBits + (ulong)(end - start)) & ulong.MaxValue;
            chunkBits = ((chunkBits >> 2) | (chunkBits << 62)) & ulong.MaxValue;
        }

        for (var i = 0; i < bytes.Length; i++)
        {
            if (!IsSeparator(bytes[i], verbatim)) continue;
            Emit(componentStart, i);
            componentStart = i + 1;
            if (verbatim) continue;
            // 分隔符后紧跟的 `.` 组件被 Path::hash 归一化掉。
            if (componentStart < bytes.Length && bytes[componentStart] == (byte)'.')
            {
                var next = componentStart + 1;
                if (next == bytes.Length || IsSeparator(bytes[next], verbatim))
                    componentStart = next;
            }
        }
        Emit(componentStart, bytes.Length);
        WriteUsize(sink, chunkBits);
        return sink.ToArray();
    }

    /// <summary>SipHash-1-3（每块 1 轮压缩、3 轮终结），与 Rust <c>SipHasher13</c> 一致。</summary>
    public static ulong SipHash13(byte[] data, ulong k0, ulong k1)
    {
        var v = new ulong[]
        {
            k0 ^ 0x736f6d6570736575UL,
            k1 ^ 0x646f72616e646f6dUL,
            k0 ^ 0x6c7967656e657261UL,
            k1 ^ 0x7465646279746573UL,
        };

        var end = data.Length - data.Length % 8;
        for (var i = 0; i < end; i += 8)
        {
            var m = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i, 8));
            v[3] ^= m;
            Round(v);
            v[0] ^= m;
        }

        var tail = ((ulong)data.Length & 0xff) << 56;
        for (var i = 0; i < data.Length - end; i++)
            tail |= (ulong)data[end + i] << (8 * i);
        v[3] ^= tail;
        Round(v);
        v[0] ^= tail;

        v[2] ^= 0xff;
        Round(v);
        Round(v);
        Round(v);
        return v[0] ^ v[1] ^ v[2] ^ v[3];
    }

    private static void Round(ulong[] v)
    {
        v[0] = unchecked(v[0] + v[1]);
        v[1] = Rotl(v[1], 13);
        v[1] ^= v[0];
        v[0] = Rotl(v[0], 32);
        v[2] = unchecked(v[2] + v[3]);
        v[3] = Rotl(v[3], 16);
        v[3] ^= v[2];
        v[0] = unchecked(v[0] + v[3]);
        v[3] = Rotl(v[3], 21);
        v[3] ^= v[0];
        v[2] = unchecked(v[2] + v[1]);
        v[1] = Rotl(v[1], 17);
        v[1] ^= v[2];
        v[2] = Rotl(v[2], 32);
    }

    private static ulong Rotl(ulong x, int bits) => (x << bits) | (x >> (64 - bits));

    private static bool IsSeparator(byte b, bool verbatim) =>
        b == 0x5c || (!verbatim && b == 0x2f);

    private static void WriteUsize(List<byte> sink, ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        foreach (var b in buffer) sink.Add(b);
    }
}

/// <summary>一个 leader 端点候选：地址 + 来源（用于诊断与错误文案）。</summary>
public sealed record LeaderEndpointCandidate(string Address, string Source);
