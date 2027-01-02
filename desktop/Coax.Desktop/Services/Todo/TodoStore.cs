using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services.Todo;

/// <summary>
/// TODO 的工作区持久化（设计文档 §4）：<c>&lt;workspace&gt;/.vscode/.wci/todo/</c> 下的 queue.json 是权威快照，
/// events.jsonl 只增不改，autopilot.lease 做单实例仲裁，sessions.json 保存 todo → Grok 会话映射。
/// <para>
/// 写入走 「取跨进程锁 → 重读盘 → 改 → 原子替换 → 追加事件」；解析失败的文件只隔离、不静默重建空队列。
/// 所有读取返回深拷贝，UI 改动不会直接落到磁盘。
/// </para>
/// </summary>
public sealed class TodoStore
{
    public const int SchemaVersion = 1;
    private const int EventRotateBytes = 4 * 1024 * 1024;
    private const int EventKeepFiles = 3;
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    private readonly string _cwd;
    private readonly Func<TodoSettings> _settings;
    private readonly Action<string>? _log;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private string? _loadError;
    private bool _migrated;

    public TodoStore(string cwd, Func<TodoSettings>? settings = null, Action<string>? log = null,
        Func<DateTimeOffset>? now = null)
    {
        _cwd = cwd;
        _settings = settings ?? TodoPolicy.Read;
        _log = log;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public string RootDir => Path.Combine(_cwd, ".vscode", ".wci", "todo");

    /// <summary>本队列所属工作区根（聚合面板据此标注归属）。</summary>
    public string WorkspacePath => _cwd;
    public string QueuePath => Path.Combine(RootDir, "queue.json");
    public string EventsPath => Path.Combine(RootDir, "events.jsonl");
    public string SessionsPath => Path.Combine(RootDir, "sessions.json");
    public string ArchivePath => Path.Combine(RootDir, "archive.jsonl");
    public string LeasePath => Path.Combine(RootDir, "autopilot.lease");
    public string RunDir => Path.Combine(RootDir, "run");

    /// <summary>最近一次解析失败的说明；UI 据此显示「队列已隔离」。</summary>
    public string? LoadError
    {
        get { lock (_gate) return _loadError; }
    }

    // ───────────────────────────── 读取 ─────────────────────────────

    /// <summary>启动时读一次并做崩溃迁移（Running → Paused），之后进程内只迁移一次。</summary>
    public TodoQueueSnapshot LoadAndMigrate()
    {
        var snapshot = Load();
        lock (_gate)
        {
            if (_migrated) return snapshot;
            _migrated = true;
        }
        if (snapshot.LoadError is not null) return snapshot;
        var stale = snapshot.Items.Where(i => i.Status == TodoStatus.Running).Select(i => i.Id).ToList();
        if (stale.Count == 0) return snapshot;
        var actor = "system";
        if (!Mutate(items =>
            {
                var changed = false;
                foreach (var item in items)
                {
                    if (item.Status != TodoStatus.Running) continue;
                    item.Status = TodoStatus.Paused;
                    item.UpdatedAt = _now();
                    item.BlockedReason = null;
                    changed = true;
                }
                return changed;
            }, "todo.paused", todoId: null, actor: actor, data: "reason=crash"))
        {
            return Load();
        }
        AppendEvent("todo.paused", null, actor, "reason=crash items=" + stale.Count);
        _log?.Invoke($"[todo] 恢复：{stale.Count} 个 Running 项转为 Paused");
        return Load();
    }

    public TodoQueueSnapshot Load()
    {
        string? text = null;
        try
        {
            if (WorkspaceStore.FileExists(QueuePath))
                text = WorkspaceStore.ReadAllText(QueuePath);
        }
        catch (Exception ex)
        {
            return Quarantine($"Cannot read {QueuePath}: {ex.Message}");
        }

        lock (_gate)
        {
            if (_loadError is not null) return new TodoQueueSnapshot(SchemaVersion, _now(), [], _loadError);
        }
        if (text is null) return new TodoQueueSnapshot(SchemaVersion, _now(), [], null);
        if (text.Trim().Length == 0) return Quarantine("queue.json is empty");

        try
        {
            var root = JsonNode.Parse(text) as JsonObject;
            if (root is null) return Quarantine("queue.json is not a JSON object");
            var version = Json.IntOf(root, "v") ?? 0;
            if (version > SchemaVersion)
                return Quarantine($"queue.json schema v={version} is newer than the supported v={SchemaVersion}");
            var items = ParseItems(root["items"]);
            return new TodoQueueSnapshot(
                version < 1 ? 1 : version,
                DateTimeOffset.TryParse(Json.StrOf(root, "updatedAt"), out var at) ? at : _now(),
                items,
                null);
        }
        catch (Exception ex)
        {
            return Quarantine("Failed to parse queue.json: " + ex.Message);
        }
    }

    public TodoItem? Get(string id) => Load().Items.FirstOrDefault(i => i.Id == id);

    public IReadOnlyList<TodoEventRecord> RecentEvents(int limit)
    {
        var result = new List<TodoEventRecord>();
        try
        {
            if (!WorkspaceStore.FileExists(EventsPath)) return result;
            var lines = ReadTailLines(EventsPath, Math.Max(1, limit));
            foreach (var line in lines)
            {
                if (TryParseEvent(line) is { } record) result.Add(record);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke("[todo] 读取事件失败：" + ex.Message);
        }
        return result;
    }

    public IReadOnlyList<TodoEventRecord> RecentEventsFor(string todoId, int limit) =>
        RecentEvents(limit).Where(e => string.Equals(e.TodoId, todoId, StringComparison.Ordinal)).ToList();

    // ───────────────────────────── 写入 ─────────────────────────────

    /// <summary>在锁内「重读 → 修改 → 原子写」；失败返回 false 并给出原因，不覆盖磁盘。</summary>
    public bool Mutate(Func<List<TodoItem>, bool> change, string eventKind, string? todoId,
        out string? error, string actor = "user", string? data = null)
        => MutateCore((items, _) => change(items), eventKind, todoId, out error, actor, data);

    /// <summary>需要回填失败原因的写操作走这个重载：闭包把原因写进 <paramref name="ctx"/>。</summary>
    public bool Mutate(Func<List<TodoItem>, TodoChangeContext, bool> change, string eventKind, string? todoId,
        out string? error, string actor = "user", string? data = null)
        => MutateCore(change, eventKind, todoId, out error, actor, data);

    private bool MutateCore(Func<List<TodoItem>, TodoChangeContext, bool> change, string eventKind, string? todoId,
        out string? error, string actor = "user", string? data = null)
    {
        lock (_gate)
        {
            if (_loadError is not null)
            {
                error = _loadError;
                return false;
            }
        }
        try
        {
            using var lease = WorkspaceStore.Acquire(QueuePath, LockTimeout);
            var current = Load();
            if (current.LoadError is not null)
            {
                error = current.LoadError;
                return false;
            }
            List<TodoItem> items = [.. current.Items.Select(i => i.Clone())];
            var ctx = new TodoChangeContext();
            if (!change(items, ctx)) { error = ctx.Error; return false; }
            TrimArchive(items);
            WriteQueue(items);
            error = null;
            AppendEvent(eventKind, todoId, actor, data);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _log?.Invoke($"[todo] 写入失败 {eventKind}：{ex.Message}");
            return false;
        }
    }

    public bool Mutate(Func<List<TodoItem>, bool> change, string eventKind, string? todoId,
        string actor = "user", string? data = null) => Mutate(change, eventKind, todoId, out _, actor, data);

    public bool Mutate(Func<List<TodoItem>, TodoChangeContext, bool> change, string eventKind, string? todoId,
        string actor = "user", string? data = null) => Mutate(change, eventKind, todoId, out _, actor, data);

    public bool AddTodo(string title, string body, string? acceptance, IReadOnlyList<TodoCheck>? checks,
        int order, TodoOrigin origin, out TodoItem? created, out string? error, string? id = null)
    {
        created = null;
        error = null;
        var newId = id ?? NewId();
        var settings = _settings();
        var truncated = body.Length > settings.MaxBodyBytes;
        if (truncated) body = body[..settings.MaxBodyBytes];
        if (!Mutate((items, ctx) =>
            {
                if (items.Count(i => i.Status == TodoStatus.Pending) >= settings.MaxPendingItems)
                {
                    ctx.Error = $"Pending item limit reached ({settings.MaxPendingItems})";
                    return false;
                }
                var item = new TodoItem
                {
                    Id = newId,
                    Title = title?.Trim() ?? "",
                    Body = body,
                    Acceptance = string.IsNullOrWhiteSpace(acceptance) ? null : acceptance,
                    Checks = [.. (checks ?? []).Select(c => c.Clone())],
                    Order = order,
                    Origin = origin,
                    CreatedAt = _now(),
                    UpdatedAt = _now(),
                    BodyTruncated = truncated,
                };
                items.Add(item);
                return true;
            }, "todo.created", newId, out error, origin == TodoOrigin.Agent ? "agent" : "user"))
        {
            if (error is null) error = "Write failed";
            return false;
        }
        created = Get(newId);
        return created is not null;
    }

    public bool UpdateTodo(string id, Action<TodoItem> edit, out string? error)
    {
        error = null;
        return Mutate((items, ctx) =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) { ctx.Error = "unknown todo id"; return false; }
            edit(item);
            item.UpdatedAt = _now();
            return true;
        }, "todo.updated", id, out error, "user");
    }

    public bool DeleteTodo(string id, out string? error) =>
        Mutate(items => items.RemoveAll(i => i.Id == id) > 0, "todo.deleted", id, out error, "user");

    /// <summary>认领：只允许 Pending / Paused；成功返回认领后的副本。</summary>
    public TodoItem? Claim(string id, out string? error)
    {
        error = null;
        TodoItem? claimed = null;
        if (!Mutate((items, ctx) =>
            {
                var item = items.FirstOrDefault(i => i.Id == id);
                if (item is null) { ctx.Error = "unknown todo id"; return false; }
                if (item.Status is not (TodoStatus.Pending or TodoStatus.Paused))
                {
                    ctx.Error = $"Status {item.Status} cannot be claimed";
                    return false;
                }
                item.Status = TodoStatus.Running;
                item.StartedAt ??= _now();
                item.UpdatedAt = _now();
                item.EndedAt = null;
                item.BlockedReason = null;
                claimed = item.Clone();
                return true;
            }, "todo.claimed", id, out error, "autopilot", "attempt=" + (Get(id)?.Attempts ?? 0)))
        {
            return null;
        }
        return claimed ?? Get(id);
    }

    /// <summary>回合开始：Attempts +1 并落 turn.started；返回新的回合序号（0 表示失败）。</summary>
    public int BeginTurn(string id)
    {
        var attempt = 0;
        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.Attempts++;
            item.Status = TodoStatus.Running;
            item.UpdatedAt = _now();
            attempt = item.Attempts;
            return true;
        }, "todo.turn.started", id, "autopilot");
        return attempt;
    }

    public bool BindSession(string id, string localSessionId, string? grokSessionId)    {
        var ok = Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.LocalSessionId = localSessionId;
            if (!string.IsNullOrWhiteSpace(grokSessionId)) item.SessionId = grokSessionId;
            item.UpdatedAt = _now();
            return true;
        }, "todo.updated", id, "autopilot", "session=" + localSessionId);
        if (ok && !string.IsNullOrWhiteSpace(grokSessionId)) WriteSession(id, grokSessionId!);
        return ok;
    }

    public string? StoredSessionId(string id) => ReadSessions().TryGetValue(id, out var value) ? value : null;

    /// <summary>撤销上一拍 BeginTurn 的计数（自身会话忙、没真正发出回合时用）。</summary>
    public bool RevertTurn(string id) =>
        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null || item.Attempts <= 0) return false;
            item.Attempts--;
            item.UpdatedAt = _now();
            return true;
        }, "todo.turn.ended", id, "autopilot", "reverted");

    public bool NoteTurnEnded(string id) =>        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.LastTurnAt = _now();
            item.UpdatedAt = _now();
            return true;
        }, "todo.turn.ended", id, "autopilot");

    /// <summary>证据校验失败：累计次数并落事件；调用方决定是否转 Blocked。</summary>
    public int NoteVerificationFailure(string id, IReadOnlyList<string> failures)
    {
        var count = 0;
        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.VerificationFailures++;
            count = item.VerificationFailures;
            item.UpdatedAt = _now();
            return true;
        }, "todo.evidence.rejected", id, "autopilot", string.Join(" | ", failures));
        return count;
    }

    /// <summary>
    /// 执行会话提交完成申请：证据已过宿主复核，但状态只落到 <see cref="TodoStatus.Review"/>，
    /// 记录申请人 / 时间 / 总结，等 Agent 确认。
    /// </summary>
    public bool RequestReview(string id, IReadOnlyList<TodoEvidence> evidence, string? handoff, string? summary,
        bool weakEvidence, string actor = "agent")
    {
        var ok = Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            var now = _now();
            item.Status = TodoStatus.Review;
            item.EndedAt = null;
            item.UpdatedAt = now;
            item.Evidence = [.. evidence.Select(e => e.Clone())];
            if (!string.IsNullOrWhiteSpace(handoff)) item.Handoff = handoff;
            item.WeakEvidence = weakEvidence;
            item.Review = new TodoReviewRequest
            {
                State = TodoReviewState.Requested,
                Summary = summary,
                RequestedAt = now,
                RequestedBy = item.LocalSessionId ?? item.SessionId ?? actor,
            };
            return true;
        }, "todo.review.requested", id, actor, summary);
        return ok;
    }

    /// <summary>Agent 验证未通过：退回待处理，保留申请人信息与失败原因（计数由调用方累加）。</summary>
    public bool RejectReview(string id, string reason, string actor = "agent")
    {
        var ok = Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            var now = _now();
            item.Status = TodoStatus.Pending;
            item.EndedAt = null;
            // 原因在条目的原因行可见（下次认领时 Claim 会清掉）。
            item.BlockedReason = "Coordinator verification rejected: " + reason;
            item.UpdatedAt = now;
            var review = item.Review ?? new TodoReviewRequest { RequestedAt = now };
            review.State = TodoReviewState.Rejected;
            review.DecidedAt = now;
            review.DecidedBy = actor;
            review.Note = reason;
            item.Review = review;
            return true;
        }, "todo.review.rejected", id, actor, reason);
        return ok;
    }

    /// <summary>
    /// 落 Done 的唯一存储入口（执行会话不能直接调到这里）：
    /// 记录验证者 / 时间 / 依据，清校验失败计数与阻塞原因。
    /// </summary>
    public bool Complete(string id, IReadOnlyList<TodoEvidence> evidence, string? handoff, string? summary,
        bool weakEvidence, string actor = "agent", string? reviewNote = null)
    {
        var ok = Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            var now = _now();
            item.Status = TodoStatus.Done;
            item.EndedAt = now;
            item.UpdatedAt = now;
            item.Evidence = [.. evidence.Select(e => e.Clone())];
            if (!string.IsNullOrWhiteSpace(handoff)) item.Handoff = handoff;
            item.VerificationFailures = 0;
            item.WeakEvidence = weakEvidence;
            item.BlockedReason = null;
            var review = item.Review ?? new TodoReviewRequest { RequestedAt = now };
            if (!string.IsNullOrWhiteSpace(summary)) review.Summary = summary;
            review.State = TodoReviewState.Approved;
            review.DecidedAt = now;
            review.DecidedBy = actor;
            review.Note = reviewNote;
            item.Review = review;
            return true;
        }, "todo.completed", id, actor, summary);
        return ok;
    }

    public bool Block(string id, string reason, string actor = "agent") =>
        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.Status = TodoStatus.Blocked;
            item.BlockedReason = reason;
            item.EndedAt = _now();
            item.UpdatedAt = _now();
            return true;
        }, "todo.blocked", id, actor, reason);

    public bool Fail(string id, string reason, string actor = "autopilot") =>
        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.Status = TodoStatus.Failed;
            item.BlockedReason = reason;
            item.EndedAt = _now();
            item.UpdatedAt = _now();
            return true;
        }, "todo.failed", id, actor, reason);

    public bool Cancel(string id, string actor = "user") =>
        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.Status = TodoStatus.Cancelled;
            item.EndedAt = _now();
            item.UpdatedAt = _now();
            return true;
        }, "todo.cancelled", id, actor);

    public bool Pause(string id, string reason, string actor = "user") =>
        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.Status = TodoStatus.Paused;
            item.BlockedReason = reason;
            item.UpdatedAt = _now();
            return true;
        }, "todo.paused", id, actor, reason);

    /// <summary>人点重试：Blocked / Failed / Paused / Cancelled 回到 Pending（保留 Order 与正文）。</summary>
    public bool Requeue(string id, out string? error)
    {
        error = null;
        return Mutate((items, ctx) =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) { ctx.Error = "unknown todo id"; return false; }
            if (item.Status == TodoStatus.Running) { ctx.Error = "Running items cannot be retried"; return false; }
            item.Status = TodoStatus.Pending;
            item.BlockedReason = null;
            item.EndedAt = null;
            item.VerificationFailures = 0;
            item.LastTurnAt = null;
            item.UpdatedAt = _now();
            // 人点重试 / 直接启动：撤回上一份完成申请，重新走执行 → 申请 → 验证。
            item.Review = null;
            return true;
        }, "todo.resumed", id, "user");
    }

    /// <summary>
    /// 人点「重试」：等价于删除旧条目并新建一条同内容的 TODO。
    /// 新条目回合数、校验失败计数、会话绑定与证据全部归零，旧回合上限不会继续生效。
    /// </summary>
    public bool RetryAsNew(string id, out TodoItem? created, out string? error)
    {
        created = null;
        error = null;
        var newId = NewId();
        var written = Mutate((items, ctx) =>
        {
            var index = items.FindIndex(i => i.Id == id);
            if (index < 0) { ctx.Error = "unknown todo id"; return false; }
            var source = items[index];
            if (source.Status == TodoStatus.Running) { ctx.Error = "Running items cannot be retried"; return false; }
            if (source.Status == TodoStatus.Pending) { ctx.Error = "The pending item is already queued"; return false; }
            var maxPending = _settings().MaxPendingItems;
            if (items.Count(i => i.Status == TodoStatus.Pending) >= maxPending)
            {
                ctx.Error = $"Pending item limit reached ({maxPending})";
                return false;
            }
            var now = _now();
            items[index] = new TodoItem
            {
                Id = newId,
                Title = source.Title,
                Body = source.Body,
                Acceptance = source.Acceptance,
                Checks = [.. source.Checks.Select(c => c.Clone())],
                Status = TodoStatus.Pending,
                Order = source.Order,
                Origin = source.Origin,
                CreatedAt = now,
                UpdatedAt = now,
                BodyTruncated = source.BodyTruncated,
            };
            return true;
        }, "todo.retried", newId, out error, "user", "old=" + id);
        if (!written)
        {
            if (error is null) error = "Write failed";
            return false;
        }
        created = Get(newId);
        return created is not null;
    }

    public bool AppendCheck(string id, TodoCheck check) =>
        Mutate(items =>
        {
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return false;
            item.Checks.Add(check.Clone());
            item.UpdatedAt = _now();
            return true;
        }, "todo.updated", id, "agent", "appendCheck=" + check.Kind);

    /// <summary>当前进行中的条目（同一时刻最多一条）。</summary>
    public TodoItem? CurrentRunning() =>
        Load().Items.FirstOrDefault(i => i.Status == TodoStatus.Running);

    /// <summary>下一件可做的：Pending / Paused，按 Order 再按 CreatedAt。</summary>
    public TodoItem? NextRunnable() => Load().Items
        .Where(i => i.Status is TodoStatus.Pending or TodoStatus.Paused)
        .OrderBy(i => i.Order)
        .ThenBy(i => i.CreatedAt)
        .FirstOrDefault();

    public int PendingCount => Load().Items.Count(i => i.Status == TodoStatus.Pending);

    public string NewId() =>
        "todo-" + Guid.NewGuid().ToString("N")[..8];

    // ───────────────────────────── 事件 ─────────────────────────────

    public void AppendEvent(string kind, string? todoId, string actor, string? data = null)
    {
        var line = new JsonObject
        {
            ["ts"] = _now().ToString("O"),
            ["kind"] = kind,
            ["todoId"] = todoId,
            ["actor"] = actor,
            ["data"] = data,
        }.ToJsonString();
        try
        {
            WorkspaceStore.CreateDirectory(RootDir);
            using var guard = WorkspaceStore.Acquire(EventsPath, LockTimeout);
            RotateEventsIfNeeded();
            WorkspaceStore.AppendText(EventsPath, line + "\n");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[todo] 事件落盘失败 {kind}：{ex.Message}");
        }
    }

    private void RotateEventsIfNeeded()
    {
        try
        {
            if (!WorkspaceStore.FileExists(EventsPath)) return;
            if (WorkspaceStore.Stat(EventsPath).Length < EventRotateBytes) return;
            for (var i = EventKeepFiles - 1; i >= 1; i--)
            {
                var from = i == 1 ? EventsPath : Path.Combine(RootDir, $"events.{i - 1}.jsonl");
                var to = Path.Combine(RootDir, $"events.{i}.jsonl");
                if (WorkspaceStore.FileExists(to)) WorkspaceStore.Delete(to);
                if (WorkspaceStore.FileExists(from)) WorkspaceStore.Move(from, to);
            }
            _log?.Invoke("[todo] 事件文件已轮转");
        }
        catch (Exception ex)
        {
            _log?.Invoke("[todo] 事件轮转失败：" + ex.Message);
        }
    }

    private static IReadOnlyList<string> ReadTailLines(string path, int limit)
    {
        var lines = new List<string>();
        if (WorkspaceStore.IsRemote)
        {
            var text = WorkspaceStore.ReadAllText(path) ?? "";
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                lines.Add(line);
                if (lines.Count > limit) lines.RemoveAt(0);
            }
            return lines;
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
            if (lines.Count > limit) lines.RemoveAt(0);
        }
        return lines;
    }

    private static TodoEventRecord? TryParseEvent(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is not JsonObject obj) return null;
            return new TodoEventRecord(
                DateTimeOffset.TryParse(Json.StrOf(obj, "ts"), out var at) ? at : DateTimeOffset.MinValue,
                Json.StrOf(obj, "kind") ?? "",
                Json.StrOf(obj, "todoId"),
                Json.StrOf(obj, "actor") ?? "",
                Json.StrOf(obj, "data"));
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ───────────────────────────── 租约 ─────────────────────────────

    public sealed record LeaseInfo(string InstanceId, int Pid, DateTimeOffset StartedAt,
        DateTimeOffset HeartbeatAt, string State);

    public LeaseInfo? ReadLease()
    {
        try
        {
            if (!WorkspaceStore.FileExists(LeasePath)) return null;
            var leaseText = WorkspaceStore.ReadAllText(LeasePath);
            if (string.IsNullOrEmpty(leaseText) || JsonNode.Parse(leaseText) is not JsonObject obj) return null;
            return new LeaseInfo(
                Json.StrOf(obj, "instanceId") ?? "",
                Json.IntOf(obj, "pid") ?? 0,
                DateTimeOffset.TryParse(Json.StrOf(obj, "startedAt"), out var started) ? started : DateTimeOffset.MinValue,
                DateTimeOffset.TryParse(Json.StrOf(obj, "heartbeatAt"), out var beat) ? beat : DateTimeOffset.MinValue,
                Json.StrOf(obj, "state") ?? "");
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>拿到 / 续租；另一个实例心跳仍新鲜时返回 false 并给出它。</summary>
    public bool TryAcquireLease(string instanceId, TimeSpan staleAfter, out LeaseInfo? holder, out string? error)
    {
        holder = null;
        error = null;
        try
        {
            using var guard = WorkspaceStore.Acquire(LeasePath, LockTimeout);
            var existing = ReadLease();
            if (existing is not null && !string.Equals(existing.InstanceId, instanceId, StringComparison.Ordinal)
                && _now() - existing.HeartbeatAt < staleAfter)
            {
                holder = existing;
                return false;
            }
            var now = _now();
            var lease = existing is { } other && !string.Equals(other.InstanceId, instanceId, StringComparison.Ordinal)
                ? new LeaseInfo(instanceId, Environment.ProcessId, now, now, "starting")
                : new LeaseInfo(instanceId, Environment.ProcessId, existing?.StartedAt ?? now, now, "running");
            WriteLease(lease);
            if (existing is not null && !string.Equals(existing.InstanceId, instanceId, StringComparison.Ordinal))
                AppendEvent("autopilot.takeover", null, "autopilot",
                    $"stalePid={existing.Pid} state={existing.State}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void HeartbeatLease(string instanceId, string state)
    {
        try
        {
            using var guard = WorkspaceStore.Acquire(LeasePath, LockTimeout);
            var existing = ReadLease();
            if (existing is null || !string.Equals(existing.InstanceId, instanceId, StringComparison.Ordinal))
            {
                WriteLease(new LeaseInfo(instanceId, Environment.ProcessId, _now(), _now(), state));
                return;
            }
            if (_now() - existing.HeartbeatAt < TimeSpan.FromSeconds(5) && existing.State == state) return;
            WriteLease(existing with { HeartbeatAt = _now(), State = state });
        }
        catch (Exception)
        {
            // 心跳失败下一拍再试；不外抛。
        }
    }

    public void ReleaseLease(string instanceId)
    {
        try
        {
            using var guard = WorkspaceStore.Acquire(LeasePath, LockTimeout);
            var existing = ReadLease();
            if (existing is null || !string.Equals(existing.InstanceId, instanceId, StringComparison.Ordinal)) return;
            WorkspaceStore.Delete(LeasePath);
        }
        catch (Exception)
        {
            // 退出期竞态：陈旧租约会在 3 个 tick 后被下一实例抢占。
        }
    }

    private void WriteLease(LeaseInfo lease)
    {
        WorkspaceStore.WriteAllText(LeasePath, new JsonObject
        {
            ["instanceId"] = lease.InstanceId,
            ["pid"] = lease.Pid,
            ["startedAt"] = lease.StartedAt.ToString("O"),
            ["heartbeatAt"] = lease.HeartbeatAt.ToString("O"),
            ["state"] = lease.State,
        }.ToJsonString());
    }

    // ───────────────────────────── 会话映射 ─────────────────────────────

    public IReadOnlyDictionary<string, string> ReadSessions()
    {
        try
        {
            if (!WorkspaceStore.FileExists(SessionsPath)) return new Dictionary<string, string>();
            var sessionsText = WorkspaceStore.ReadAllText(SessionsPath);
            if (string.IsNullOrEmpty(sessionsText) || JsonNode.Parse(sessionsText) is not JsonObject obj)
                return new Dictionary<string, string>();
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in obj)
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var s)) map[key] = s;
            }
            return map;
        }
        catch (Exception)
        {
            return new Dictionary<string, string>();
        }
    }

    private void WriteSession(string todoId, string grokSessionId)
    {
        try
        {
            using var guard = WorkspaceStore.Acquire(SessionsPath, LockTimeout);
            var map = ReadSessions().ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            map[todoId] = grokSessionId;
            var root = new JsonObject();
            foreach (var (key, value) in map.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                root[key] = value;
            WorkspaceStore.WriteAllText(SessionsPath, root.ToJsonString());
        }
        catch (Exception ex)
        {
            _log?.Invoke("[todo] 会话映射写入失败：" + ex.Message);
        }
    }

    // ───────────────────────────── 序列化 ─────────────────────────────

    private void WriteQueue(List<TodoItem> items)
    {
        var root = new JsonObject
        {
            ["v"] = SchemaVersion,
            ["updatedAt"] = _now().ToString("O"),
            ["stats"] = StatsJson(items),
            ["items"] = new JsonArray([.. items.Select(i => (JsonNode?)ToJson(i))]),
        };
        WorkspaceStore.WriteAllText(QueuePath, root.ToJsonString());
    }

    private void TrimArchive(List<TodoItem> items)
    {
        var max = Math.Max(20, _settings().MaxDoneRetained);
        var done = items.Where(i => i.Status == TodoStatus.Done)
            .OrderBy(i => i.EndedAt ?? i.UpdatedAt).ToList();
        if (done.Count <= max) return;
        var overflow = done.Take(done.Count - max).ToList();
        try
        {
            WorkspaceStore.CreateDirectory(RootDir);
            WorkspaceStore.AppendText(ArchivePath,
                string.Join("\n", overflow.Select(item => ToJson(item).ToJsonString())) + "\n");
        }
        catch (Exception ex)
        {
            _log?.Invoke("[todo] 归档失败：" + ex.Message);
            return;
        }
        items.RemoveAll(overflow.Contains);
    }

    private TodoQueueSnapshot Quarantine(string error)
    {
        lock (_gate)
        {
            if (_loadError is not null) return new TodoQueueSnapshot(SchemaVersion, _now(), [], _loadError);
            var target = WorkspaceStore.TryQuarantine(QueuePath);
            _loadError = target is null ? error : $"{error} (quarantined to {Path.GetFileName(target)})";
            _log?.Invoke("[todo] " + _loadError);
            AppendEvent("store.quarantined", null, "system", _loadError);
            return new TodoQueueSnapshot(SchemaVersion, _now(), [], _loadError);
        }
    }

    private static JsonObject StatsJson(List<TodoItem> items)
    {
        var stats = TodoQueueStats.Of(items);
        return new JsonObject
        {
            ["pending"] = stats.Pending,
            ["running"] = stats.Running,
            ["paused"] = stats.Paused,
            ["review"] = stats.Review,
            ["done"] = stats.Done,
            ["blocked"] = stats.Blocked,
            ["failed"] = stats.Failed,
            ["cancelled"] = stats.Cancelled,
        };
    }

    private static List<TodoItem> ParseItems(JsonNode? node)
    {
        var list = new List<TodoItem>();
        if (node is not JsonArray array) return list;
        foreach (var entry in array)
        {
            if (entry is JsonObject obj) list.Add(FromJson(obj));
        }
        return list;
    }

    internal static JsonObject ToJson(TodoItem item) => new()
    {
        ["id"] = item.Id,
        ["title"] = item.Title,
        ["body"] = item.Body,
        ["acceptance"] = item.Acceptance,
        ["checks"] = new JsonArray([.. item.Checks.Select(c => (JsonNode?)CheckToJson(c))]),
        ["status"] = item.Status.ToString().ToLowerInvariant(),
        ["order"] = item.Order,
        ["attempts"] = item.Attempts,
        ["verificationFailures"] = item.VerificationFailures,
        ["sessionId"] = item.SessionId,
        ["localSessionId"] = item.LocalSessionId,
        ["handoff"] = item.Handoff,
        ["evidence"] = new JsonArray([.. item.Evidence.Select(e => (JsonNode?)EvidenceToJson(e))]),
        ["blockedReason"] = item.BlockedReason,
        ["origin"] = item.Origin == TodoOrigin.Agent ? "agent" : "manual",
        ["createdAt"] = item.CreatedAt.ToString("O"),
        ["updatedAt"] = item.UpdatedAt.ToString("O"),
        ["startedAt"] = item.StartedAt?.ToString("O"),
        ["endedAt"] = item.EndedAt?.ToString("O"),
        ["lastTurnAt"] = item.LastTurnAt?.ToString("O"),
        ["dirtyAtStart"] = item.DirtyAtStart,
        ["bodyTruncated"] = item.BodyTruncated,
        ["weakEvidence"] = item.WeakEvidence,
        ["needsReview"] = item.NeedsReview,
        ["review"] = item.Review is null ? null : ReviewToJson(item.Review),
    };

    internal static TodoItem FromJson(JsonObject obj) => new()
    {
        Id = Json.StrOf(obj, "id") ?? "",
        Title = Json.StrOf(obj, "title") ?? "",
        Body = Json.StrOf(obj, "body") ?? "",
        Acceptance = Json.StrOf(obj, "acceptance"),
        Checks = [.. (Json.Arr(obj["checks"]) ?? []).OfType<JsonObject>().Select(CheckFromJson)],
        Status = ParseStatus(Json.StrOf(obj, "status")),
        Order = Json.IntOf(obj, "order") ?? 0,
        Attempts = Json.IntOf(obj, "attempts") ?? 0,
        VerificationFailures = Json.IntOf(obj, "verificationFailures") ?? 0,
        SessionId = Json.StrOf(obj, "sessionId"),
        LocalSessionId = Json.StrOf(obj, "localSessionId"),
        Handoff = Json.StrOf(obj, "handoff"),
        Evidence = [.. (Json.Arr(obj["evidence"]) ?? []).OfType<JsonObject>().Select(EvidenceFromJson)],
        BlockedReason = Json.StrOf(obj, "blockedReason"),
        Origin = string.Equals(Json.StrOf(obj, "origin"), "agent", StringComparison.OrdinalIgnoreCase)
            ? TodoOrigin.Agent : TodoOrigin.Manual,
        CreatedAt = ParseAt(Json.StrOf(obj, "createdAt")),
        UpdatedAt = ParseAt(Json.StrOf(obj, "updatedAt")),
        StartedAt = ParseAt(Json.StrOf(obj, "startedAt")),
        EndedAt = ParseAt(Json.StrOf(obj, "endedAt")),
        LastTurnAt = ParseAt(Json.StrOf(obj, "lastTurnAt")),
        DirtyAtStart = Json.BoolOf(obj, "dirtyAtStart") ?? false,
        BodyTruncated = Json.BoolOf(obj, "bodyTruncated") ?? false,
        WeakEvidence = Json.BoolOf(obj, "weakEvidence") ?? false,
        NeedsReview = Json.BoolOf(obj, "needsReview"),
        Review = obj["review"] is JsonObject review ? ReviewFromJson(review) : null,
    };

    private static JsonObject ReviewToJson(TodoReviewRequest review) => new()
    {
        ["state"] = review.State.ToString().ToLowerInvariant(),
        ["summary"] = review.Summary,
        ["requestedAt"] = review.RequestedAt.ToString("O"),
        ["requestedBy"] = review.RequestedBy,
        ["decidedAt"] = review.DecidedAt?.ToString("O"),
        ["decidedBy"] = review.DecidedBy,
        ["note"] = review.Note,
    };

    private static TodoReviewRequest ReviewFromJson(JsonObject obj) => new()
    {
        State = Json.StrOf(obj, "state")?.ToLowerInvariant() switch
        {
            "approved" => TodoReviewState.Approved,
            "rejected" => TodoReviewState.Rejected,
            _ => TodoReviewState.Requested,
        },
        Summary = Json.StrOf(obj, "summary"),
        RequestedAt = ParseAt(Json.StrOf(obj, "requestedAt")),
        RequestedBy = Json.StrOf(obj, "requestedBy"),
        DecidedAt = DateTimeOffset.TryParse(Json.StrOf(obj, "decidedAt"), out var decided) ? decided : null,
        DecidedBy = Json.StrOf(obj, "decidedBy"),
        Note = Json.StrOf(obj, "note"),
    };

    private static JsonObject CheckToJson(TodoCheck check) => new()
    {
        ["kind"] = check.Kind == TodoCheckKind.FileContains ? "fileContains" : "command",
        ["command"] = check.Command,
        ["expectExit"] = check.ExpectExit,
        ["path"] = check.Path,
        ["pattern"] = check.Pattern,
        ["expect"] = check.Expect == TodoExpectation.Absent ? "absent" : "present",
    };

    private static TodoCheck CheckFromJson(JsonObject obj) => new()
    {
        Kind = string.Equals(Json.StrOf(obj, "kind"), "fileContains", StringComparison.OrdinalIgnoreCase)
            ? TodoCheckKind.FileContains : TodoCheckKind.Command,
        Command = Json.StrOf(obj, "command"),
        ExpectExit = Json.IntOf(obj, "expectExit"),
        Path = Json.StrOf(obj, "path"),
        Pattern = Json.StrOf(obj, "pattern"),
        Expect = string.Equals(Json.StrOf(obj, "expect"), "absent", StringComparison.OrdinalIgnoreCase)
            ? TodoExpectation.Absent : TodoExpectation.Present,
    };

    internal static JsonObject EvidenceToJson(TodoEvidence evidence) => new()
    {
        ["kind"] = evidence.Kind.ToString().ToLowerInvariant(),
        ["path"] = evidence.Path,
        ["line"] = evidence.Line,
        ["expectChangedSinceStart"] = evidence.ExpectChangedSinceStart,
        ["contains"] = evidence.Contains,
        ["minBytes"] = evidence.MinBytes,
        ["command"] = evidence.Command,
        ["expectExit"] = evidence.ExpectExit,
        ["timeoutMs"] = evidence.TimeoutMs,
        ["pattern"] = evidence.Pattern,
        ["paths"] = evidence.Paths.Count == 0 ? null : new JsonArray([.. evidence.Paths.Select(p => (JsonNode?)p)]),
        ["expect"] = evidence.Expect == TodoExpectation.Absent ? "absent" : "present",
        ["text"] = evidence.Text,
    };

    internal static TodoEvidence EvidenceFromJson(JsonObject obj) => new()
    {
        Kind = ParseEvidenceKind(Json.StrOf(obj, "kind")),
        Path = Json.StrOf(obj, "path"),
        Line = Json.IntOf(obj, "line"),
        ExpectChangedSinceStart = Json.BoolOf(obj, "expectChangedSinceStart") ?? true,
        Contains = Json.StrOf(obj, "contains"),
        MinBytes = Json.IntOf(obj, "minBytes"),
        Command = Json.StrOf(obj, "command"),
        ExpectExit = Json.IntOf(obj, "expectExit"),
        TimeoutMs = Json.IntOf(obj, "timeoutMs"),
        Pattern = Json.StrOf(obj, "pattern"),
        Paths = [.. (Json.Arr(obj["paths"]) ?? []).Select(n => Json.Str(n)).Where(s => s is not null).Select(s => s!)],
        Expect = string.Equals(Json.StrOf(obj, "expect"), "absent", StringComparison.OrdinalIgnoreCase)
            ? TodoExpectation.Absent : TodoExpectation.Present,
        Text = Json.StrOf(obj, "text"),
    };

    internal static TodoStatus ParseStatus(string? value) => value?.ToLowerInvariant() switch
    {
        "running" => TodoStatus.Running,
        "paused" => TodoStatus.Paused,
        "review" => TodoStatus.Review,
        "done" => TodoStatus.Done,
        "blocked" => TodoStatus.Blocked,
        "failed" => TodoStatus.Failed,
        "cancelled" => TodoStatus.Cancelled,
        _ => TodoStatus.Pending,
    };

    private static TodoEvidenceKind ParseEvidenceKind(string? value) => value?.ToLowerInvariant() switch
    {
        "file" => TodoEvidenceKind.File,
        "command" => TodoEvidenceKind.Command,
        "grep" => TodoEvidenceKind.Grep,
        _ => TodoEvidenceKind.Note,
    };

    private static DateTimeOffset ParseAt(string? value) =>
        DateTimeOffset.TryParse(value, out var at) ? at : DateTimeOffset.UtcNow;

    /// <summary>将 "偏移 → 偏移 + 长度" 的正文片段露出给 UI（不做内容裁剪）。</summary>
    public string BodyPreview(string id, int maxChars = 240)
    {
        var body = Get(id)?.Body ?? "";
        return body.Length <= maxChars ? body : body[..maxChars] + "…";
    }
}
