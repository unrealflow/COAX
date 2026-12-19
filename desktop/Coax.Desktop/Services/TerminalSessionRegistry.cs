using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Coax.Desktop.Services;

/// <summary>已分离终端（进程仍在运行，输出写进日志，等待重新附着）。</summary>
public sealed record ParkedTerminalInfo(string Key, string Title, string Cwd, int Pid, DateTimeOffset ParkedAt);

/// <summary>一次附着：会话、控件读端、分离期间的日志回放与会话 nonce。</summary>
public sealed record TerminalSessionLease(
    IPtySession Session, Stream Reader, string Journal, string Key, bool Reused, string? Nonce);

/// <summary>
/// A1：终端会话表（客户端）。会话归独立宿主进程持有，这里只负责附着 / 分离与列出可接回的终端。
/// </summary>
public interface ITerminalSessionRegistry
{
    /// <summary>取得该 key 的运行中会话与一条新的控件读端；宿主不在时启动，已分离时复用并回放日志。</summary>
    TerminalSessionLease Attach(string key, string title, string cwd, TerminalStartOptions options);

    /// <summary>分离：进程继续跑，输出进日志。</summary>
    void Park(string key);

    /// <summary>杀掉该 key 的进程并释放宿主。</summary>
    bool Kill(string key);

    /// <summary>杀掉全部会话（仅「退出 Coax」时调用；关窗收进托盘不结束 shell）。</summary>
    void KillAll();

    /// <summary>仍存活已分离终端（按分离时间新的在前）。</summary>
    IReadOnlyList<ParkedTerminalInfo> Parked { get; }

    /// <summary>该 key 分离期间的输出日志（诊断 / 取证）。</summary>
    string JournalOf(string key);
}

/// <summary>
/// 默认实现：转发到 <see cref="PtyHostServer"/> 的独立进程；宿主起不来或 <c>COAX_PTY_LOCAL=1</c> 时
/// 退回进程内宿主（与旧行为一致，进程随窗口退出）。
/// </summary>
public sealed class TerminalSessionRegistry : ITerminalSessionRegistry
{
    /// <summary>默认共享实例（终端 VM 由 ViewModel 直接构造，不经过 DI 容器）。</summary>
    public static TerminalSessionRegistry Shared { get; } = new();

    private static readonly bool ForceLocal = Environment.GetEnvironmentVariable("COAX_PTY_LOCAL") == "1";

    private readonly object _gate = new();
    private readonly Dictionary<string, IPtySession> _attached = new(StringComparer.Ordinal);

    /// <summary>页签 id → 会话表的复合 key（工作区 cwd + 页签 id）；探针与 UI 仍用短 id。</summary>
    private readonly Dictionary<string, string> _composite = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LocalEntry> _local = new(StringComparer.Ordinal);

    public TerminalSessionLease Attach(string key, string title, string cwd, TerminalStartOptions options)
    {
        var composite = Composite(cwd, key);
        lock (_gate) _composite[key] = composite;
        if (!ForceLocal)
        {
            try
            {
                if (PtyHostClient.Shared.EnsureStarted())
                {
                    var session = PtyHostClient.Shared.Attach(composite, title, cwd, options);
                    lock (_gate)
                    {
                        if (_attached.Remove(composite, out var old)) old.Dispose();
                        _attached[composite] = session;
                    }
                    // 宿主把日志单独放进帧：这里垫回「日志是读端首块」，控件解析到与进程内一致的连续流。
                    // T-04：宿主帧里的 Journal 已由宿主侧 Fanout 单点净化，这里直接使用，不再二次净化。
                    var replay = session.Journal;
                    var reader = new ReplayPrefixStream(replay, session.ReaderStream);
                    return new TerminalSessionLease(session, reader, replay, key, session.Reused, session.Nonce);
                }
            }
            catch (Exception) { /* 宿主不可用：退回进程内宿主，终端至少可用 */ }
        }
        return AttachLocal(composite, title, cwd, options);
    }

    private TerminalSessionLease AttachLocal(string composite, string title, string cwd, TerminalStartOptions options)
    {
        LocalEntry entry;
        bool reused;
        lock (_gate)
        {
            entry = _local.TryGetValue(composite, out var existing) ? existing : new LocalEntry();
            _local[composite] = entry;
            entry.Title = title;
            entry.Cwd = cwd;
            reused = entry.Started;
            if (!entry.Host.IsRunning)
            {
                entry.Host.StartForHost(options, entry.Fanout.Push);
                entry.Fanout.ResetJournal();
                entry.Started = true;
            }
            else if (options.Columns > 0 && options.Rows > 0)
            {
                entry.Host.Resize(options.Columns, options.Rows);
            }
        }
        var (reader, journal) = entry.Fanout.Attach();
        var session = new LocalPtySession(entry.Host);
        return new TerminalSessionLease(session, reader, reused ? journal : "", ShortKey(composite), reused,
            PtyHostProtocol.NonceOf(options));
    }

    public void Park(string key)
    {
        var composite = Resolve(key);
        IPtySession? session = null;
        lock (_gate)
        {
            if (_attached.Remove(composite, out var attached)) session = attached;
        }
        session?.Dispose();
        LocalEntry? local;
        lock (_gate) local = _local.GetValueOrDefault(composite);
        local?.Fanout.Detach();
    }

    public bool Kill(string key)
    {
        var composite = Resolve(key);
        IPtySession? session;
        lock (_gate)
        {
            session = _attached.Remove(composite, out var attached) ? attached : null;
        }
        if (session is not null)
        {
            session.Stop();
            session.Dispose();
            return true;
        }
        LocalEntry? local;
        lock (_gate)
        {
            local = _local.Remove(composite, out var removed) ? removed : null;
        }
        if (local is null) return !ForceLocal && PtyHostClient.Shared.Kill(composite);
        local.Fanout.Detach();
        local.Host.Dispose();
        return true;
    }

    public void KillAll()
    {
        List<IPtySession> sessions;
        List<LocalEntry> locals;
        lock (_gate)
        {
            sessions = _attached.Values.ToList();
            _attached.Clear();
            locals = _local.Values.ToList();
            _local.Clear();
        }
        foreach (var session in sessions)
        {
            session.Stop();
            session.Dispose();
        }
        foreach (var local in locals)
        {
            local.Fanout.Detach();
            local.Host.Dispose();
        }
        if (!ForceLocal) PtyHostClient.Shared.KillAll();
    }

    public IReadOnlyList<ParkedTerminalInfo> Parked
    {
        get
        {
            if (ForceLocal) return ParkedLocal();
            var list = PtyHostClient.Shared.List();
            if (list.Count > 0 || PtyHostClient.Shared.EnsureStarted(1500)) return Shorten(list);
            return ParkedLocal();
        }
    }

    private IReadOnlyList<ParkedTerminalInfo> ParkedLocal()
    {
        lock (_gate)
        {
            return _local
                .Where(entry => entry.Value.Host.IsRunning)
                .Select(entry => new ParkedTerminalInfo(ShortKey(entry.Key), entry.Value.Title, entry.Value.Cwd,
                    entry.Value.Host.ChildPid, DateTimeOffset.Now))
                .ToList();
        }
    }

    public string JournalOf(string key)
    {
        var composite = Resolve(key);
        if (!ForceLocal)
        {
            var tail = PtyHostClient.Shared.Tail(composite, 2 * 1024 * 1024);
            if (tail.Length > 0) return tail;
        }
        LocalEntry? local;
        lock (_gate) local = _local.GetValueOrDefault(composite);
        return local?.Fanout.Journal ?? "";
    }

    private string Resolve(string key)
    {
        lock (_gate) return _composite.TryGetValue(key, out var composite) ? composite : Composite("", key);
    }

    private static string Composite(string cwd, string key) =>
        cwd.TrimEnd('\\', '/').ToLowerInvariant() + "|" + key;

    private static string ShortKey(string composite)
    {
        var at = composite.LastIndexOf('|');
        return at >= 0 ? composite[(at + 1)..] : composite;
    }

    private static IReadOnlyList<ParkedTerminalInfo> Shorten(IReadOnlyList<ParkedTerminalInfo> list) =>
        list.Select(info => info with { Key = ShortKey(info.Key) }).ToList();

    /// <summary>进程内回退：宿主与分发归本进程。</summary>
    private sealed class LocalEntry
    {
        public string Title = "";
        public string Cwd = "";
        public TerminalHost Host { get; } = new();
        public PtyOutputFanout Fanout { get; } = new();
        public bool Started;
    }
}
