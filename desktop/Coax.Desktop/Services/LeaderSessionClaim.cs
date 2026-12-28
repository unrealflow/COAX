using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>当前拥有某个 leader 会话的窗口。</summary>
public sealed record LeaderSessionOwner(string WindowId, int Pid, long ClaimedAt);

/// <summary>请求接管的窗口（在旧属主释放前只写这个标记，不抢 owner）。</summary>
public sealed record LeaderSessionTakeover(string ByWindowId, int ByPid, long RequestedAt);

/// <summary>
/// 一条 leader 会话的归属记录（磁盘唯一权威）。
/// <para>
/// leader 不暴露订阅/驱动表，跨窗口协作只能靠这份旁路事实：谁在驱动、谁在请求接管。
/// 路径 <c>~/.chatacp/grok-leader/sessions/&lt;sha1(normalizedCwd + "\0" + sessionId)&gt;.json</c>，
/// 写入走 <see cref="AtomicFile"/>，读方永远看不到半份 JSON。
/// </para>
/// </summary>
public sealed class LeaderSessionClaim
{
    public string SessionId { get; set; } = "";
    public string Cwd { get; set; } = "";
    public LeaderSessionOwner? Owner { get; set; }
    public LeaderSessionTakeover? Takeover { get; set; }
    public long? ReleasedAt { get; set; }

    public JsonObject ToJson() => new()
    {
        ["sessionId"] = SessionId,
        ["cwd"] = Cwd,
        ["owner"] = Owner is null
            ? null
            : new JsonObject
            {
                ["windowId"] = Owner.WindowId,
                ["pid"] = Owner.Pid,
                ["claimedAt"] = Owner.ClaimedAt,
            },
        ["takeover"] = Takeover is null
            ? null
            : new JsonObject
            {
                ["byWindowId"] = Takeover.ByWindowId,
                ["byPid"] = Takeover.ByPid,
                ["requestedAt"] = Takeover.RequestedAt,
            },
        ["releasedAt"] = ReleasedAt,
    };

    public static LeaderSessionClaim? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject obj) return null;
            var sessionId = Json.StrOf(obj, "sessionId");
            var cwd = Json.StrOf(obj, "cwd");
            if (sessionId is null || cwd is null) return null;
            var claim = new LeaderSessionClaim { SessionId = sessionId, Cwd = cwd };
            if (Json.Obj(obj["owner"]) is { } owner)
            {
                var windowId = Json.StrOf(owner, "windowId");
                if (windowId is not null)
                {
                    claim.Owner = new LeaderSessionOwner(
                        windowId,
                        Json.IntOf(owner, "pid") ?? 0,
                        Json.LongOf(owner, "claimedAt") ?? 0);
                }
            }
            if (Json.Obj(obj["takeover"]) is { } takeover)
            {
                var byWindowId = Json.StrOf(takeover, "byWindowId");
                if (byWindowId is not null)
                {
                    claim.Takeover = new LeaderSessionTakeover(
                        byWindowId,
                        Json.IntOf(takeover, "byPid") ?? 0,
                        Json.LongOf(takeover, "requestedAt") ?? 0);
                }
            }
            claim.ReleasedAt = Json.LongOf(obj, "releasedAt");
            return claim;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// 跨窗口 leader 会话归属仲裁（ChatACP <c>leaderSessionClaim.ts</c> 的等价实现）。
/// 只碰 claim 文件，不改 leader 进程；连接/重连仍在 <see cref="Coax.Acp.GrokSession"/>。
/// </summary>
public sealed class LeaderSessionClaimStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly Func<long> _now;
    private readonly Func<int, bool> _pidAlive;

    public LeaderSessionClaimStore(
        string? windowId = null, int? pid = null, string? rootDir = null,
        Func<long>? now = null, Func<int, bool>? isPidAlive = null)
    {
        WindowId = string.IsNullOrWhiteSpace(windowId) ? MakeWindowId() : windowId!;
        Pid = pid ?? Environment.ProcessId;
        RootDir = rootDir ?? RootDirForHome();
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _pidAlive = isPidAlive ?? IsPidAlive;
    }

    public string WindowId { get; }
    public int Pid { get; }
    public string RootDir { get; }

    /// <summary><c>~/.chatacp/grok-leader/sessions</c>。</summary>
    public static string RootDirForHome(string? homeDir = null) => Path.Combine(
        homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".chatacp", "grok-leader", "sessions");

    /// <summary>进程级窗口标识 <c>w&lt;pid&gt;-&lt;6 hex&gt;</c>：重载即新属主，崩溃进程不再应答。</summary>
    public static string MakeWindowId(int? pid = null) =>
        $"w{pid ?? Environment.ProcessId}-{Random.Shared.Next(0x100000, 0xFFFFFF):x6}";

    /// <summary>一条 (cwd, sessionId) 的稳定键：SHA1(normalize(cwd) + "\0" + sessionId)。</summary>
    public static string ClaimKey(string sessionId, string cwd)
    {
        var normalized = GrokSessionDisk.NormalizeSessionCwd(cwd);
        var bytes = Encoding.UTF8.GetBytes(normalized + "\0" + sessionId);
        return Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
    }

    public string FilePath(string sessionId, string cwd) =>
        Path.Combine(RootDir, ClaimKey(sessionId, cwd) + ".json");

    public LeaderSessionClaim? Read(string sessionId, string cwd)
    {
        var file = FilePath(sessionId, cwd);
        try
        {
            return File.Exists(file) ? LeaderSessionClaim.Parse(File.ReadAllText(file)) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>原子替换；目标目录不存在时创建。</summary>
    public void Write(LeaderSessionClaim claim)
    {
        AtomicFile.WriteAllText(FilePath(claim.SessionId, claim.Cwd),
            claim.ToJson().ToJsonString(SerializerOptions) + "\n");
    }

    /// <summary>另一个活着的窗口是属主（已释放 = 无主）。</summary>
    public bool IsOwnedByOther(LeaderSessionClaim? claim)
    {
        if (claim?.Owner is null) return false;
        if (claim.Owner.WindowId == WindowId) return false;
        if (claim.ReleasedAt is not null) return false;
        return _pidAlive(claim.Owner.Pid);
    }

    /// <summary>另一个窗口请求接管。</summary>
    public bool IsTakeoverByOther(LeaderSessionClaim? claim) =>
        claim?.Takeover is not null && claim.Takeover.ByWindowId != WindowId;

    /// <summary>另一个活窗口正持有接管请求（请求方进程已死的旧标记不算）。</summary>
    public bool HasForeignLiveTakeover(LeaderSessionClaim? claim) =>
        claim?.Takeover is { } takeover
        && takeover.ByWindowId != WindowId
        && _pidAlive(takeover.ByPid);

    /// <summary>
    /// 本窗口能否让 leader 关闭该会话（设计 2026-12-18 §4.1）：claim 文件是唯一判据。
    /// 外来活 takeover 一律不可关；无主 / 本窗口是属主 / 已释放 / 属主已死可关；
    /// 其它窗口活属主不可关。无 claim 返回 false，由调用方结合本窗口持有场景另行判定。
    /// </summary>
    public bool CanClose(string sessionId, string cwd)
    {
        var claim = Read(sessionId, cwd);
        if (claim is null) return false;
        if (HasForeignLiveTakeover(claim)) return false;
        if (claim.Owner is null) return true;
        if (claim.Owner.WindowId == WindowId) return true;
        if (claim.ReleasedAt is not null) return true;
        return !_pidAlive(claim.Owner.Pid);
    }

    /// <summary>无需等待即可成为属主：无主 / 属主进程已死 / 已释放 / 本来就是自己。</summary>
    public bool CanClaim(LeaderSessionClaim? claim)
    {
        if (claim?.Owner is null) return true;
        if (claim.Owner.WindowId == WindowId) return true;
        return !_pidAlive(claim.Owner.Pid) || claim.ReleasedAt is not null;
    }

    /// <summary>写自己为属主，清掉 takeover / released 标记。</summary>
    public LeaderSessionClaim ClaimOwner(string sessionId, string cwd)
    {
        var claim = new LeaderSessionClaim
        {
            SessionId = sessionId,
            Cwd = cwd,
            Owner = new LeaderSessionOwner(WindowId, Pid, _now()),
        };
        Write(claim);
        return claim;
    }

    /// <summary>
    /// 请求接管：写 takeover 但保留既有 owner；旧属主释放后才写新 owner。
    /// <paramref name="requestedAt"/> 可透传，让赢得时间戳比较的一方重新断言而不再前移时间。
    /// </summary>
    public LeaderSessionClaim RequestTakeover(string sessionId, string cwd, long? requestedAt = null)
    {
        var current = Read(sessionId, cwd);
        var claim = new LeaderSessionClaim
        {
            SessionId = sessionId,
            Cwd = cwd,
            Owner = current?.Owner,
            Takeover = new LeaderSessionTakeover(WindowId, Pid, requestedAt ?? _now()),
        };
        Write(claim);
        return claim;
    }

    /// <summary>放弃接管时撤掉自己的 takeover（只撤仍属于自己的）。</summary>
    public void ClearTakeoverIfMine(string sessionId, string cwd)
    {        var current = Read(sessionId, cwd);
        if (current?.Takeover is null || current.Takeover.ByWindowId != WindowId) return;
        var next = new LeaderSessionClaim
        {
            SessionId = current.SessionId,
            Cwd = current.Cwd,
            Owner = current.Owner,
            ReleasedAt = current.ReleasedAt,
        };
        Write(next);
    }

    /// <summary>释放：只有当前属主写 releasedAt；已失去归属的窗口不能覆盖新属主。</summary>
    public LeaderSessionClaim? Release(string sessionId, string cwd)
    {
        var current = Read(sessionId, cwd);
        if (current?.Owner is not null && current.Owner.WindowId != WindowId) return current;
        var claim = new LeaderSessionClaim
        {
            SessionId = sessionId,
            Cwd = cwd,
            Owner = current?.Owner?.WindowId == WindowId ? current.Owner : null,
            Takeover = current?.Takeover,
            ReleasedAt = _now(),
        };
        Write(claim);
        return claim;
    }

    /// <summary>
    /// 监听一条 claim（文件轮询，默认 1 s）：先回调当前值，之后只在解析结果变化时回调。
    /// 旧属主据此响应 <c>takeover</c>（ChatACP <c>leaderClaimStore.watch</c> 的等价实现）。
    /// </summary>
    public IDisposable Watch(string sessionId, string cwd, Action<LeaderSessionClaim?> callback,
        int pollIntervalMs = 1000)
    {
        var gate = new object();
        var file = FilePath(sessionId, cwd);
        var stamp = new ClaimFileStamp(file);
        var last = Serialize(Read(sessionId, cwd));
        var alive = true;

        void Dispatch()
        {
            lock (gate)
            {
                if (!alive) return;
                // 每秒一次的轮询只读文件戳：claim 由 AtomicFile 整体替换，未变时不必读盘 + 解析 + 序列化。
                if (!stamp.Changed()) return;
                var claim = Read(sessionId, cwd);
                var serialized = Serialize(claim);
                if (string.Equals(serialized, last, StringComparison.Ordinal)) return;
                last = serialized;
                try { callback(claim); } catch (Exception) { /* 回调异常不打断监听 */ }
            }
        }

        try { callback(Read(sessionId, cwd)); } catch (Exception) { /* 同上 */ }
        var timer = new Timer(_ => Dispatch(), null, pollIntervalMs, pollIntervalMs);
        return new ClaimWatch(() =>
        {
            lock (gate) alive = false;
            timer.Dispose();
        });
    }

    /// <summary>
    /// claim 文件的变更戳（存在性 + 最后写入时间 + 长度）。<see cref="FileInfo.Refresh"/> 只做一次 stat，
    /// 不变时整轮轮询不产生读盘与 JSON 分配。
    /// </summary>
    private sealed class ClaimFileStamp
    {
        private readonly FileInfo _info;
        private bool _exists;
        private long _ticks;
        private long _length;

        public ClaimFileStamp(string file)
        {
            _info = new FileInfo(file);
            _exists = _info.Exists;
            _ticks = _exists ? _info.LastWriteTimeUtc.Ticks : 0;
            _length = _exists ? _info.Length : 0;
        }

        public bool Changed()
        {
            try
            {
                _info.Refresh();
                var exists = _info.Exists;
                var ticks = exists ? _info.LastWriteTimeUtc.Ticks : 0;
                var length = exists ? _info.Length : 0;
                if (exists == _exists && ticks == _ticks && length == _length) return false;
                _exists = exists;
                _ticks = ticks;
                _length = length;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 读不到戳时按「有变化」处理：下一轮照常读文件并按解析结果去重。
                return true;
            }
        }
    }

    private static string Serialize(LeaderSessionClaim? claim) =>
        claim is null ? "" : claim.ToJson().ToJsonString(SerializerOptions);

    private sealed class ClaimWatch(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            dispose();
        }
    }

    /// <summary>
    /// 并发接管胜者：<c>requestedAt</c> 晚者胜；时间戳相同比 pid（大者胜），
    /// 保证每个窗口得到同一结论。
    /// </summary>
    public static int CompareTakeovers(LeaderSessionTakeover? a, LeaderSessionTakeover? b)
    {
        if (a is null && b is null) return 0;
        if (a is null) return -1;
        if (b is null) return 1;
        if (a.RequestedAt != b.RequestedAt) return a.RequestedAt.CompareTo(b.RequestedAt);
        return a.ByPid.CompareTo(b.ByPid);
    }

    /// <summary><c>pid</c> 是否活着；<c>EPERM</c> 也算活着（进程存在但属于其他用户）。</summary>
    public static bool IsPidAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 进程存在但无权查询：仍然算活着。
            return true;
        }
    }
}
