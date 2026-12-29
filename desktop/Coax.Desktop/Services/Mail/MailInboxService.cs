using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Mail;

/// <summary>一次收信请求：<c>Cursor</c> 为空表示只建立基线（记下当前最大 UID，不派发历史邮件）。</summary>
public sealed record MailFetchRequest(MailAccount Account, string? Cursor, int MaxMessages);

/// <summary>收信结果：<c>Cursor</c> 是本批之后应写回的位置。</summary>
public sealed record MailFetchResult(bool Ok, string? Error, IReadOnlyList<MailEnvelope> Messages, string? Cursor)
{
    public static MailFetchResult Fail(string error) => new(false, error, [], null);
}

public sealed record MailSendResult(bool Ok, string? Error)
{
    public static MailSendResult Sent() => new(true, null);
    public static MailSendResult Fail(string error) => new(false, error);
}

/// <summary>邮箱传输层（生产实现是 MailKit；测试用假实现替代）。</summary>
public interface IMailTransport
{
    Task<MailFetchResult> FetchAsync(MailFetchRequest request, CancellationToken ct);

    Task<MailSendResult> SendAsync(MailAccount account, string to, string subject, string text, CancellationToken ct);
}

public sealed record MailJournalEntry(
    DateTimeOffset At, string Kind, string AccountId, string MessageId, string RuleId, string Message)
{
    public bool IsError => Kind == "error";
}

/// <summary>账户运行态（面板展示）。</summary>
public sealed record MailAccountStatus(
    string AccountId,
    string Name,
    bool Enabled,
    string Endpoint,
    DateTimeOffset? LastPoll,
    DateTimeOffset? LastMessageAt,
    string? LastError,
    int Fetched);

public sealed record MailInboxStatus(
    bool Running,
    DateTimeOffset? LastPoll,
    string? LastError,
    IReadOnlyList<MailAccountStatus> Accounts);

/// <summary>
/// 去重 + 限流（进程内状态，随 <c>coax-mail-state.json</c> 落盘，跨重启仍然有效）：
/// <list type="bullet">
/// <item>去重键 = 账户 + Message-Id（缺失时调用方传入合成键）：同一封邮件只准入一次。</item>
/// <item>账户级限流 = 每分钟窗口内已派发条数；被限流的邮件不标记已见，且不推进游标（下轮重试）。</item>
/// <item>规则级限流 = 每小时最多 <c>maxPerHour</c> 次（0 = 不限）。</item>
/// </list>
/// </summary>
public sealed class MailThrottle
{
    private const int RateWindowSeconds = 60;
    private const int RuleWindowSeconds = 3600;

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DateTimeOffset>> _rate = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DateTimeOffset>> _ruleRate = new(StringComparer.OrdinalIgnoreCase);

    public MailThrottle(Func<DateTimeOffset>? clock = null) => _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public MailAdmission Admit(string accountId, string messageId, int perMinuteLimit)
    {
        var key = accountId + "|" + messageId;
        lock (_gate)
        {
            var now = _clock();
            if (_seen.ContainsKey(key)) return MailAdmission.Duplicate;
            if (perMinuteLimit > 0)
            {
                var stamps = Window(_rate, accountId, now, RateWindowSeconds);
                if (stamps.Count >= perMinuteLimit) return MailAdmission.RateLimited;
                stamps.Add(now);
            }
            _seen[key] = now;
            return MailAdmission.Accepted;
        }
    }

    public bool AllowRule(string ruleId, int maxPerHour)    {
        if (maxPerHour <= 0) return true;
        lock (_gate)
        {
            var now = _clock();
            var stamps = Window(_ruleRate, ruleId, now, RuleWindowSeconds);
            if (stamps.Count >= maxPerHour) return false;
            stamps.Add(now);
            return true;
        }
    }

    /// <summary>派发失败时撤销准入：同一封邮件下一轮重试（计划内失败由日志说明原因）。</summary>
    public void Release(string accountId, string messageId)
    {
        lock (_gate)
        {
            _seen.Remove(accountId + "|" + messageId);
            if (_rate.TryGetValue(accountId, out var stamps) && stamps.Count > 0)
                stamps.RemoveAt(stamps.Count - 1);
        }
    }

    private static List<DateTimeOffset> Window(
        Dictionary<string, List<DateTimeOffset>> table, string key, DateTimeOffset now, int seconds)
    {
        if (!table.TryGetValue(key, out var stamps))
        {
            stamps = [];
            table[key] = stamps;
        }
        var cutoff = now.AddSeconds(-seconds);
        stamps.RemoveAll(t => t < cutoff);
        return stamps;
    }

    /// <summary>从状态文件恢复（缺失 / 损坏按空处理）。</summary>
    public void LoadState(JsonObject? state)
    {
        if (state is null) return;
        lock (_gate)
        {
            _seen.Clear();
            _rate.Clear();
            _ruleRate.Clear();
            if (state["seen"] is JsonObject seen)
            {
                foreach (var pair in seen)
                {
                    if (pair.Value is JsonValue v && v.TryGetValue<long>(out var ts))
                        _seen[pair.Key] = DateTimeOffset.FromUnixTimeSeconds(ts);
                }
            }
            LoadRate(state["rate"], _rate);
            LoadRate(state["ruleRate"], _ruleRate);
        }
    }

    private static void LoadRate(JsonNode? node, Dictionary<string, List<DateTimeOffset>> table)
    {
        if (node is not JsonObject obj) return;
        foreach (var pair in obj)
        {
            if (pair.Value is not JsonArray array) continue;
            var stamps = new List<DateTimeOffset>();
            foreach (var item in array)
            {
                if (item is JsonValue v && v.TryGetValue<long>(out var ts))
                    stamps.Add(DateTimeOffset.FromUnixTimeSeconds(ts));
            }
            table[pair.Key] = stamps;
        }
    }

    /// <summary>写回状态对象（只保留 7 天内的去重记录，避免无限增长）。</summary>
    public void WriteState(JsonObject state)
    {
        lock (_gate)
        {
            var now = _clock();
            var seen = new JsonObject();
            foreach (var pair in _seen)
            {
                if (now - pair.Value > TimeSpan.FromDays(7)) continue;
                seen[pair.Key] = pair.Value.ToUnixTimeSeconds();
            }
            state["seen"] = seen;
            state["rate"] = RateNode(_rate, now, RateWindowSeconds);
            state["ruleRate"] = RateNode(_ruleRate, now, RuleWindowSeconds);
        }
    }

    private static JsonObject RateNode(
        Dictionary<string, List<DateTimeOffset>> table, DateTimeOffset now, int seconds)
    {
        var obj = new JsonObject();
        var cutoff = now.AddSeconds(-seconds);
        foreach (var pair in table)
        {
            var kept = pair.Value.Where(t => t >= cutoff).ToList();
            if (kept.Count == 0) continue;
            obj[pair.Key] = new JsonArray(kept.Select(t => (JsonNode)JsonValue.Create(t.ToUnixTimeSeconds())!).ToArray());
        }
        return obj;
    }
}

/// <summary>收信日志（<c>coax-mail-log.jsonl</c> + 内存环）。写入前由调用方脱敏。</summary>
public sealed class MailJournal
{
    private readonly string _path;
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly LinkedList<MailJournalEntry> _recent = new();

    public MailJournal(string home, int capacity = 200)
    {
        _path = MailFiles.Journal(home);
        _capacity = Math.Max(16, capacity);
    }

    public IReadOnlyList<MailJournalEntry> Recent(int limit = 50)
    {
        lock (_gate)
            return _recent.Reverse().Take(Math.Clamp(limit, 1, _capacity)).ToList();
    }

    public MailJournalEntry Write(string kind, string accountId, string messageId, string ruleId, string message)
    {
        var entry = new MailJournalEntry(DateTimeOffset.Now, kind, accountId ?? "", messageId ?? "", ruleId ?? "", message ?? "");
        lock (_gate)
        {
            _recent.AddLast(entry);
            while (_recent.Count > _capacity) _recent.RemoveFirst();
        }
        try
        {
            var line = new JsonObject
            {
                ["at"] = entry.At.ToString("O"),
                ["kind"] = entry.Kind,
                ["account"] = entry.AccountId,
                ["messageId"] = entry.MessageId,
                ["rule"] = entry.RuleId,
                ["message"] = entry.Message,
            };
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(_path, line.ToJsonString() + "\n", Encoding.UTF8);
        }
        catch (Exception)
        {
            // 日志写盘失败不能拖垮收信；内存环仍然可读。
        }
        return entry;
    }
}

/// <summary>人工确认队列（<c>coax-mail-queue.json</c>）：policy=queue 的命中只落这里。</summary>
public static class MailQueueStore
{
    private static readonly object Gate = new();

    public static IReadOnlyList<MailQueuedDispatch> Load(string home)
    {
        var path = MailFiles.Queue(home);
        var list = new List<MailQueuedDispatch>();
        try
        {
            if (!File.Exists(path)) return list;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonArray array) return list;
            foreach (var item in array)
            {
                if (item is not JsonObject o) continue;
                var id = MailAccount.Str(o, "id") ?? "";
                if (id.Length == 0) continue;
                list.Add(new MailQueuedDispatch(
                    id,
                    MailAccount.Str(o, "ruleId") ?? "",
                    MailAccount.Str(o, "accountId") ?? "",
                    MailAccount.Str(o, "messageId") ?? "",
                    MailAccount.Str(o, "subject") ?? "",
                    MailAccount.Str(o, "from") ?? "",
                    MailAccount.Str(o, "folder") ?? "",
                    MailAccount.Str(o, "prompt") ?? "",
                    MailAccount.Str(o, "mailFile") ?? "",
                    DateTimeOffset.TryParse(MailAccount.Str(o, "at"), out var at) ? at : DateTimeOffset.Now));
            }
        }
        catch (Exception)
        {
            return list;
        }
        return list;
    }

    public static MailQueuedDispatch Add(string home, MailDispatchRequest request)
    {
        lock (Gate)
        {
            var list = Load(home).ToList();
            var entry = new MailQueuedDispatch(
                Guid.NewGuid().ToString("n")[..12],
                request.Rule.Id,
                request.Account.Id,
                request.Mail.MessageId,
                request.Mail.Subject,
                request.Mail.From,
                request.Mail.Folder,
                request.Prompt,
                request.MailFilePath,
                DateTimeOffset.Now);
            list.Add(entry);
            Save(home, list);
            return entry;
        }
    }

    public static bool Remove(string home, string id)
    {
        lock (Gate)
        {
            var list = Load(home).ToList();
            var removed = list.RemoveAll(e => string.Equals(e.Id, id, StringComparison.Ordinal)) > 0;
            if (removed) Save(home, list);
            return removed;
        }
    }

    private static void Save(string home, IReadOnlyList<MailQueuedDispatch> list)
    {
        var nodes = new List<JsonNode>();
        foreach (var e in list)
        {
            nodes.Add(new JsonObject
            {
                ["id"] = e.Id,
                ["ruleId"] = e.RuleId,
                ["accountId"] = e.AccountId,
                ["messageId"] = e.MessageId,
                ["subject"] = e.Subject,
                ["from"] = e.From,
                ["folder"] = e.Folder,
                ["prompt"] = e.Prompt,
                ["mailFile"] = e.MailFilePath,
                ["at"] = e.At.ToString("O"),
            });
        }
        var array = new JsonArray(nodes.ToArray());
        AtomicFile.WriteAllText(MailFiles.Queue(home), array.ToJsonString(JsonOptions) + "\n");
    }
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
}

/// <summary>
/// 派发事件：服务只记录「命中并应启动回合」，由桌面（或第三方消费者）取走后启动回合并 ack。
/// 事件不携带任何凭据，只留账户 / 规则 id 与提示词、正文快照路径。
/// </summary>
public sealed record MailDispatchEvent(
    string Id,
    string RuleId,
    string RuleName,
    string TargetKind,
    string TargetWorkspace,
    string AccountId,
    string MessageId,
    string Subject,
    string From,
    string Folder,
    string Prompt,
    string MailFilePath,
    DateTimeOffset At)
{
    public MailRef Mail => new(AccountId, RuleId, MessageId, From, Subject, Folder);
}

/// <summary>
/// 派发事件存储（<c>~/.chatacp/coax-mail-events.json</c>）：至少一次投递，ack 后移除。
/// </summary>
public static class MailEventStore
{
    public const int Capacity = 200;
    private static readonly object Gate = new();
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static IReadOnlyList<MailDispatchEvent> Load(string home)
    {
        var path = MailFiles.Events(home);
        var list = new List<MailDispatchEvent>();
        try
        {
            if (!File.Exists(path)) return list;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return list;
            if (root["events"] is not JsonArray array) return list;
            foreach (var item in array)
            {
                if (item is not JsonObject o) continue;
                var id = MailAccount.Str(o, "id") ?? "";
                if (id.Length == 0) continue;
                list.Add(new MailDispatchEvent(
                    id,
                    MailAccount.Str(o, "ruleId") ?? "",
                    MailAccount.Str(o, "ruleName") ?? "",
                    MailAccount.Str(o, "targetKind") ?? MailTarget.Super,
                    MailAccount.Str(o, "targetWorkspace") ?? "",
                    MailAccount.Str(o, "accountId") ?? "",
                    MailAccount.Str(o, "messageId") ?? "",
                    MailAccount.Str(o, "subject") ?? "",
                    MailAccount.Str(o, "from") ?? "",
                    MailAccount.Str(o, "folder") ?? "",
                    MailAccount.Str(o, "prompt") ?? "",
                    MailAccount.Str(o, "mailFile") ?? "",
                    DateTimeOffset.TryParse(MailAccount.Str(o, "at"), out var at) ? at : DateTimeOffset.Now));
            }
        }
        catch (Exception)
        {
            return list;
        }
        return list;
    }

    public static MailDispatchEvent Add(string home, MailDispatchRequest request)
    {
        lock (Gate)
        {
            var list = Load(home).ToList();
            if (list.FirstOrDefault(e =>
                    string.Equals(e.AccountId, request.Account.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.MessageId, request.Mail.MessageId, StringComparison.Ordinal) &&
                    string.Equals(e.RuleId, request.Rule.Id, StringComparison.Ordinal)) is { } existing)
                return existing;

            var entry = new MailDispatchEvent(
                Guid.NewGuid().ToString("n")[..12],
                request.Rule.Id,
                request.Rule.Name,
                request.Rule.Target.Kind,
                request.Rule.Target.Workspace,
                request.Account.Id,
                request.Mail.MessageId,
                request.Mail.Subject,
                request.Mail.From,
                request.Mail.Folder,
                request.Prompt,
                request.MailFilePath,
                DateTimeOffset.Now);
            list.Add(entry);
            if (list.Count > Capacity) list.RemoveRange(0, list.Count - Capacity);
            Save(home, list);
            return entry;
        }
    }

    public static bool Ack(string home, string id)
    {
        lock (Gate)
        {
            var list = Load(home).ToList();
            var removed = list.RemoveAll(e => string.Equals(e.Id, id, StringComparison.Ordinal)) > 0;
            if (removed) Save(home, list);
            return removed;
        }
    }

    private static void Save(string home, IReadOnlyList<MailDispatchEvent> list)
    {
        var nodes = new List<JsonNode>();
        foreach (var e in list)
        {
            nodes.Add(new JsonObject
            {
                ["id"] = e.Id,
                ["ruleId"] = e.RuleId,
                ["ruleName"] = e.RuleName,
                ["targetKind"] = e.TargetKind,
                ["targetWorkspace"] = e.TargetWorkspace,
                ["accountId"] = e.AccountId,
                ["messageId"] = e.MessageId,
                ["subject"] = e.Subject,
                ["from"] = e.From,
                ["folder"] = e.Folder,
                ["prompt"] = e.Prompt,
                ["mailFile"] = e.MailFilePath,
                ["at"] = e.At.ToString("O"),
            });
        }
        var root = new JsonObject
        {
            ["version"] = 1,
            ["events"] = new JsonArray(nodes.ToArray()),
        };
        AtomicFile.WriteAllText(MailFiles.Events(home), root.ToJsonString(JsonOptions) + "\n");
    }
}

/// <summary>
/// 正文隔离副本：命中规则的邮件写一份文本快照到 <c>~/.chatacp/coax-mail-inbox</c>。
/// 提示词里只放有界引用块；需要全文时 agent 读这个文件（大小 / 类型边界在写入处收紧）。
/// </summary>
public static class MailQuarantine
{
    public const int MaxBytes = 1_048_576;

    public static string Write(string home, MailEnvelope mail)
    {
        var dir = MailFiles.Inbox(home);
        Directory.CreateDirectory(dir);
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(mail.AccountId + "|" + mail.MessageId + "|" + mail.Uid)))[..12];
        var name = SanitizeName(mail.AccountId) + "-" + hash + ".txt";
        var path = Path.Combine(dir, name);
        var sb = new StringBuilder();
        sb.AppendLine("[COAX mail quarantine copy — untrusted content]");
        sb.AppendLine("Account: " + mail.AccountId);
        sb.AppendLine("Folder: " + mail.Folder);
        sb.AppendLine("Uid: " + mail.Uid);
        sb.AppendLine("Message-Id: " + mail.MessageId);
        sb.AppendLine("From: " + mail.From);
        sb.AppendLine("To: " + mail.To);
        sb.AppendLine("Subject: " + mail.Subject);
        sb.AppendLine("Date: " + mail.Date.ToString("O"));
        sb.AppendLine("Attachments: " + (mail.HasAttachments
            ? string.Join("; ", mail.Attachments.Select(a => $"{a.FileName} ({a.ContentType}, {a.SizeBytes} B)"))
            : "none"));
        sb.AppendLine("--- text/plain ---");
        sb.AppendLine(mail.TextBody);
        if (!string.IsNullOrWhiteSpace(mail.HtmlBody))
        {
            sb.AppendLine("--- text (from html) ---");
            sb.AppendLine(MailText.HtmlToText(mail.HtmlBody));
        }
        var text = sb.ToString();
        if (text.Length > MaxBytes)
            text = text[..MaxBytes] + "\n[truncated]";
        AtomicFile.WriteAllText(path, text);
        return path;
    }

    private static string SanitizeName(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        var name = sb.ToString();
        return name.Length == 0 ? "account" : name;
    }
}

/// <summary>
/// 邮箱收信编排：读账户 / 规则 → 传输层取信 → 去重 / 限流 → 规则求值 → 派发或入队 → 写日志 / 游标。
/// 只做编排，不碰 UI：<c>dispatch</c> 由宿主注入（生产走自动化 / Super agent 链路）。
/// </summary>
public sealed class MailInboxService : IAsyncDisposable
{
    public const int DefaultPerMinuteLimit = 12;
    public const int MaxMessagesPerPoll = 50;

    private readonly string _home;
    private readonly IMailTransport _transport;
    private readonly Func<MailDispatchRequest, CancellationToken, Task<MailDispatchResult>> _dispatch;
    private readonly Action<string>? _log;
    private readonly Func<DateTimeOffset> _clock;
    private readonly MailThrottle _throttle;
    private readonly MailJournal _journal;
    private readonly object _stateGate = new();
    private readonly JsonObject _state;
    private readonly Dictionary<string, DateTimeOffset> _lastPoll = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastMessage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lastError = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _fetched = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private volatile bool _running;

    public MailInboxService(
        string home,
        IMailTransport transport,
        Func<MailDispatchRequest, CancellationToken, Task<MailDispatchResult>> dispatch,
        Action<string>? log = null,
        Func<DateTimeOffset>? clock = null)
    {
        _home = home;
        _transport = transport;
        _dispatch = dispatch;
        _log = log;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _throttle = new MailThrottle(_clock);
        _journal = new MailJournal(home);
        _state = MailJsonc.ReadObject(MailFiles.State(home), out _) ?? new JsonObject();
        _throttle.LoadState(_state);
        _state["cursors"] ??= new JsonObject();
    }

    /// <summary>收信 / 派发钩子（面板订阅刷新）。</summary>
    public event Action? Changed;

    public IReadOnlyList<MailJournalEntry> Recent(int limit = 50) => _journal.Recent(limit);

    public IReadOnlyList<MailQueuedDispatch> Queue() => MailQueueStore.Load(_home);

    public MailInboxStatus SnapshotStatus()
    {
        var accounts = MailStore.LoadAccounts(_home).Accounts;
        var list = new List<MailAccountStatus>();
        foreach (var account in accounts)
        {
            _lastPoll.TryGetValue(account.Id, out var polled);
            _lastMessage.TryGetValue(account.Id, out var message);
            _lastError.TryGetValue(account.Id, out var error);
            _fetched.TryGetValue(account.Id, out var fetched);
            list.Add(new MailAccountStatus(
                account.Id,
                account.Name,
                account.Enabled,
                account.Endpoint,
                polled == default ? null : polled,
                message == default ? null : message,
                error,
                fetched));
        }
        return new MailInboxStatus(_running, AccountsLastPoll(), LastError(), list);
    }

    private DateTimeOffset? _lastPollAll;
    private string? _lastErrorAll;

    private DateTimeOffset? AccountsLastPoll() => _lastPollAll;
    private string? LastError() => _lastErrorAll;

    /// <summary>后台轮询（立即跑一拍，之后按间隔）。重复调用无副作用。</summary>
    public void Start(TimeSpan interval)
    {
        if (_loopTask is not null) return;
        _loopCts = new CancellationTokenSource();
        var token = _loopCts.Token;
        _running = true;
        _loopTask = Task.Run(async () =>
        {
            var period = interval <= TimeSpan.Zero ? TimeSpan.FromSeconds(60) : interval;
            using var timer = new PeriodicTimer(period);
            do
            {
                try
                {
                    await PollAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _lastErrorAll = ex.Message;
                    _log?.Invoke("[mail] poll failed: " + ex.Message);
                }
            }
            while (await SafeNextTick(timer, token).ConfigureAwait(false));
            _running = false;
            Changed?.Invoke();
        }, token);
    }

    private static async Task<bool> SafeNextTick(PeriodicTimer timer, CancellationToken token)
    {
        try
        {
            return await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>收一拍：返回本轮计数；失败只记录、不抛出（除取消失败外）。</summary>
    public async Task<MailPollResult> PollAsync(CancellationToken ct)
    {
        if (!await _pollGate.WaitAsync(0, ct).ConfigureAwait(false))
            return MailPollResult.Fail("another poll is running");
        try
        {
            var accountConfig = MailStore.LoadAccounts(_home);
            var ruleConfig = MailStore.LoadRules(_home);
            var accounts = accountConfig.Accounts;
            var rules = ruleConfig.Rules;
            var fetched = 0;
            var matched = 0;
            var dispatched = 0;
            var queued = 0;
            var skipped = 0;
            string? firstError = null;

            foreach (var account in accounts)
            {
                if (!account.Enabled) continue;
                _lastPoll[account.Id] = _clock();
                var cursor = Cursor(account.Id);
                MailFetchResult fetch;
                try
                {
                    fetch = await _transport.FetchAsync(
                        new MailFetchRequest(account, cursor, MaxMessagesPerPoll), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var error = MailSecrets.Redact(ex.Message, accounts);
                    NoteError(account.Id, error);
                    firstError ??= account.Id + ": " + error;
                    _journal.Write("error", account.Id, "", "", "fetch failed: " + error);
                    continue;
                }

                if (!fetch.Ok)
                {
                    var error = MailSecrets.Redact(fetch.Error, accounts);
                    NoteError(account.Id, error);
                    firstError ??= account.Id + ": " + error;
                    _journal.Write("error", account.Id, "", "", "fetch failed: " + error);
                    continue;
                }

                _lastError.Remove(account.Id);
                if (cursor is null && fetch.Cursor is { } baseline)
                {
                    // 首次接入只建立基线：不把历史邮件全部派发。
                    SetCursor(account.Id, baseline);
                    _journal.Write("poll", account.Id, "", "",
                        "baseline established at " + baseline + "; existing mail is skipped");
                    continue;
                }

                fetched += fetch.Messages.Count;
                _fetched[account.Id] = (_fetched.TryGetValue(account.Id, out var seen) ? seen : 0) + fetch.Messages.Count;
                var stop = false;
                long lastProcessed = ParseCursor(cursor);
                foreach (var mail in fetch.Messages.OrderBy(m => m.Uid))
                {
                    if (ct.IsCancellationRequested) break;
                    var admission = _throttle.Admit(account.Id, DedupeKey(mail), DefaultPerMinuteLimit);
                    if (admission == MailAdmission.Duplicate)
                    {
                        skipped++;
                        _journal.Write("skip", account.Id, mail.MessageId, "", "duplicate Message-Id");
                        lastProcessed = mail.Uid;
                        continue;
                    }
                    if (admission == MailAdmission.RateLimited)
                    {
                        skipped++;
                        _journal.Write("skip", account.Id, mail.MessageId, "",
                            "rate limited (" + DefaultPerMinuteLimit + "/min); will retry next poll");
                        stop = true;
                        break;
                    }

                    _lastMessage[account.Id] = _clock();
                    var decision = MailRuleEvaluator.Evaluate(rules, mail);
                    if (!decision.Hit)
                    {
                        skipped++;
                        var why = decision.Skips.Count == 0
                            ? "no enabled rule"
                            : string.Join(", ", decision.Skips.Take(3).Select(s => s.RuleId + ":" + s.Reason));
                        _journal.Write("skip", account.Id, mail.MessageId, "", "no rule matched (" + why + ")");
                        lastProcessed = mail.Uid;
                        continue;
                    }

                    matched++;
                    var retry = false;
                    foreach (var hit in decision.Matches)
                    {
                        if (!_throttle.AllowRule(hit.Rule.Id, hit.Rule.MaxPerHour))
                        {
                            skipped++;
                            _journal.Write("skip", account.Id, mail.MessageId, hit.Rule.Id,
                                "rule hourly limit (" + hit.Rule.MaxPerHour + "/h)");
                            continue;
                        }
                        var file = MailQuarantine.Write(_home, mail);
                        var prompt = MailPrompt.Compose(hit.Rule, account, mail, file);
                        var request = new MailDispatchRequest(hit.Rule, account, MailRef.Of(mail, hit.Rule.Id), prompt, file);
                        if (!hit.Rule.AutoRun)
                        {
                            var entry = MailQueueStore.Add(_home, request);
                            queued++;
                            _journal.Write("queue", account.Id, mail.MessageId, hit.Rule.Id,
                                "queued for approval (" + entry.Id + "): " + entry.Subject);
                            continue;
                        }
                        try
                        {
                            var result = await _dispatch(request, ct).ConfigureAwait(false);
                            if (result.Ok)
                            {
                                dispatched++;
                                _journal.Write("dispatch", account.Id, mail.MessageId, hit.Rule.Id,
                                    "started session " + (result.SessionId ?? "?") + " via " + hit.Rule.Target.Kind);
                            }
                            else
                            {
                                skipped++;
                                retry = true;
                                _journal.Write("error", account.Id, mail.MessageId, hit.Rule.Id,
                                    "dispatch failed: " + (result.Error ?? "unknown"));
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            skipped++;
                            retry = true;
                            _journal.Write("error", account.Id, mail.MessageId, hit.Rule.Id,
                                "dispatch threw: " + MailSecrets.Redact(ex.Message, accounts));
                        }
                    }
                    if (retry)
                    {
                        _throttle.Release(account.Id, DedupeKey(mail));
                        stop = true;
                        break;
                    }
                    lastProcessed = mail.Uid;
                }

                var next = stop ? lastProcessed : ParseCursor(fetch.Cursor) is var c && c > lastProcessed ? c : lastProcessed;
                if (next > ParseCursor(cursor)) SetCursor(account.Id, next.ToString());
                if (stop) break;
            }

            SaveState();
            _lastPollAll = _clock();
            _lastErrorAll = firstError;
            Changed?.Invoke();
            return new MailPollResult(
                firstError is null, firstError, accounts.Count, fetched, matched, dispatched, queued, skipped);
        }
        finally
        {
            _pollGate.Release();
        }
    }

    /// <summary>外部任务（后台回合）完成后回写日志；凭据按当前账户列表脱敏。</summary>
    public void Record(string kind, string accountId, string messageId, string ruleId, string message)
    {
        var accounts = MailStore.LoadAccounts(_home).Accounts;
        _journal.Write(kind, accountId, messageId, ruleId, MailSecrets.Redact(message, accounts));
        Changed?.Invoke();
    }

    /// <summary>人工确认一条队列项：重新读规则 / 账户后派发，成功则出队。</summary>
    public async Task<MailDispatchResult> ApproveAsync(string queueId, CancellationToken ct)
    {
        var entry = Queue().FirstOrDefault(q => string.Equals(q.Id, queueId, StringComparison.Ordinal));
        if (entry is null) return MailDispatchResult.Fail("queued item not found");
        var rule = MailStore.LoadRules(_home).Rules.FirstOrDefault(r => r.Id == entry.RuleId);
        var account = MailStore.LoadAccounts(_home).Accounts.FirstOrDefault(a => a.Id == entry.AccountId);
        if (rule is null || account is null)
        {
            MailQueueStore.Remove(_home, queueId);
            return MailDispatchResult.Fail("rule or account no longer exists; item removed");
        }
        var result = await _dispatch(
            new MailDispatchRequest(rule, account, entry.Mail, entry.Prompt, entry.MailFilePath), ct)
            .ConfigureAwait(false);
        if (result.Ok)
        {
            MailQueueStore.Remove(_home, queueId);
            _journal.Write("dispatch", account.Id, entry.MessageId, rule.Id, "approved from queue");
            Changed?.Invoke();
        }
        return result;
    }

    public bool Discard(string queueId)
    {
        var removed = MailQueueStore.Remove(_home, queueId);
        if (removed) Changed?.Invoke();
        return removed;
    }

    /// <summary>测试 / 面板用：清空游标（下次轮询重新建立基线）。</summary>
    public void ResetCursor(string accountId)
    {
        if (_state["cursors"] is JsonObject cursors) cursors.Remove(accountId);
        SaveState();
    }

    private void NoteError(string accountId, string error)
    {
        _lastError[accountId] = error;
        _lastErrorAll = error;
    }

    private string? Cursor(string accountId) =>
        _state["cursors"] is JsonObject cursors && cursors[accountId] is JsonValue v
            && v.TryGetValue<string>(out var text) ? text : null;

    private void SetCursor(string accountId, string value)
    {
        if (_state["cursors"] is not JsonObject cursors)
        {
            cursors = new JsonObject();
            _state["cursors"] = cursors;
        }
        cursors[accountId] = value;
    }

    private static long ParseCursor(string? value) =>
        long.TryParse(value, out var uid) ? uid : 0;

    /// <summary>Message-Id 缺失时用「文件夹 + UID」合成，保证同一封邮件稳定去重。</summary>
    private static string DedupeKey(MailEnvelope mail) =>
        string.IsNullOrWhiteSpace(mail.MessageId) ? "uid:" + mail.Folder + ":" + mail.Uid : mail.MessageId.Trim();

    private void SaveState()
    {
        lock (_stateGate)
        {
            _throttle.WriteState(_state);
            _state["version"] = 1;
            try
            {
                AtomicFile.WriteAllText(MailFiles.State(_home), _state.ToJsonString(Indented) + "\n");
            }
            catch (Exception ex)
            {
                _log?.Invoke("[mail] state save failed: " + ex.Message);
            }
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions Indented = new() { WriteIndented = true };

    public async ValueTask DisposeAsync()
    {
        if (_loopCts is not null)
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
            if (_loopTask is not null)
            {
                try { await _loopTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { /* 正常收尾 */ }
            }
            _loopCts.Dispose();
            _loopCts = null;
            _loopTask = null;
        }
        _pollGate.Dispose();
    }
}

