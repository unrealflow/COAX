using System.Text.Json.Nodes;
using Coax.Desktop.Services.Mail;

namespace Coax.MailService;

/// <summary>一次工具调用的结果：文本摘要 + 结构化数据（写入 MCP <c>structuredContent</c>）。</summary>
internal sealed record ToolResult(bool IsError, string Text, JsonObject? Data)
{
    public static ToolResult Ok(string text, JsonObject? data = null) => new(false, text, data);

    public static ToolResult Fail(string code, string message) => new(true, message, new JsonObject
    {
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    });
}

/// <summary>
/// 邮箱工具的目录与实现（P0-1 / P0-1b）：账户 / 规则读写、收信浏览、发信、队列与日志只读。
/// 轮询与派发事件（<c>mail_poll</c> / <c>mail_events_next</c>）留到派发阶段；
/// 本阶段不改游标，浏览走独立只读连接。
/// </summary>
internal sealed class MailTools
{
    private readonly string _home;
    private readonly MailInboxService? _inbox;
    private readonly MailKitTransport _transport = new();

    public MailTools(string home) : this(home, null)
    {
    }

    public MailTools(string home, MailInboxService? inbox)
    {
        _home = home;
        _inbox = inbox;
    }

    public IReadOnlyList<JsonObject> Definitions() =>
    [
        ToolDef("mail_status", "邮箱服务状态：账户 / 规则 / 队列计数与最近错误（不含正文与凭据）",
            [], [], readOnly: true, destructive: false, openWorld: false),
        ToolDef("mail_accounts_list", "账户列表；password / token 恒为掩码，只给 hasPassword / hasToken",
            [], [], readOnly: true, destructive: false, openWorld: false),
        ToolDef("mail_account_upsert", "新增或更新账户；password / token 省略或留空表示保持原值",
            new JsonObject { ["account"] = Obj("账户字段（id 必填）") }, ["account"],
            readOnly: false, destructive: false, openWorld: false),
        ToolDef("mail_account_delete", "删除账户（同时删除它的加密凭据）",
            new JsonObject { ["id"] = StrProp("账户 id") }, ["id"],
            readOnly: false, destructive: true, openWorld: false),
        ToolDef("mail_test", "连接测试：CONNECT + AUTHENTICATE + EXAMINE，不取邮件",
            new JsonObject { ["account"] = StrProp("账户 id") }, ["account"],
            readOnly: true, destructive: false, openWorld: true),
        ToolDef("mail_list", "列出文件夹最近 N 封的头部（uid / 时间 / 发件人 / 主题 / 附件），不改轮询游标",
            new JsonObject
            {
                ["account"] = StrProp("账户 id"),
                ["folder"] = StrProp("文件夹（默认账户的 folder）"),
                ["limit"] = IntProp("条数 1–50，默认 20"),
                ["beforeUid"] = IntProp("只看 UID 小于该值的邮件（翻页）"),
            }, ["account"],
            readOnly: true, destructive: false, openWorld: true),
        ToolDef("mail_read", "按 UID 读一封：正文文本（截断）+ 附件元数据，并写一份隔离快照",
            new JsonObject
            {
                ["account"] = StrProp("账户 id"),
                ["uid"] = IntProp("邮件 UID"),
                ["folder"] = StrProp("文件夹（默认账户的 folder）"),
                ["maxChars"] = IntProp("正文上限 500–20000，默认 8000"),
            }, ["account", "uid"],
            readOnly: true, destructive: false, openWorld: true),
        ToolDef("mail_send", "用账户的 SMTP 发一封纯文本邮件",
            new JsonObject
            {
                ["account"] = StrProp("账户 id"),
                ["to"] = StrProp("收件人地址"),
                ["subject"] = StrProp("主题"),
                ["text"] = StrProp("正文（纯文本）"),
            }, ["account", "to", "subject", "text"],
            readOnly: false, destructive: false, openWorld: true),
        ToolDef("mail_rules_list", "规则全字段列表",
            [], [], readOnly: true, destructive: false, openWorld: false),
        ToolDef("mail_rule_validate", "只校验不落盘的规则检查（正则 / 目标 / 限流）",
            new JsonObject { ["rule"] = Obj("规则对象") }, ["rule"],
            readOnly: true, destructive: false, openWorld: false),
        ToolDef("mail_rule_upsert", "新增或按 id 更新一条规则（order 升序求值）",
            new JsonObject { ["rule"] = Obj("规则对象（id 必填）") }, ["rule"],
            readOnly: false, destructive: false, openWorld: false),
        ToolDef("mail_rule_delete", "按 id 删除一条规则",
            new JsonObject { ["id"] = StrProp("规则 id") }, ["id"],
            readOnly: false, destructive: true, openWorld: false),
        ToolDef("mail_queue_list", "待人工批准的邮件派发队列（policy=queue）",
            new JsonObject { ["limit"] = IntProp("条数 1–50，默认 20") }, [],
            readOnly: true, destructive: false, openWorld: false),
        ToolDef("mail_queue_approve", "批准一条待确认邮件：转为派发事件，等待消费方启动回合",
            new JsonObject { ["queueId"] = StrProp("队列 id") }, ["queueId"],
            readOnly: false, destructive: false, openWorld: false),
        ToolDef("mail_queue_reject", "丢弃一条待确认邮件（记日志）",
            new JsonObject { ["queueId"] = StrProp("队列 id") }, ["queueId"],
            readOnly: false, destructive: false, openWorld: false),
        ToolDef("mail_poll", "立即收一拍（不改配置；命中后写派发事件）",
            [], [], readOnly: false, destructive: false, openWorld: true),
        ToolDef("mail_events_next", "取走待消费的派发事件（长轮询，默认最多等 25 s）",
            new JsonObject { ["waitMs"] = IntProp("等待毫秒 0–30000，默认 25000") }, [],
            readOnly: false, destructive: false, openWorld: false),
        ToolDef("mail_event_ack", "确认已消费的派发事件（失败或放弃时也应 ack）",
            new JsonObject { ["id"] = StrProp("事件 id") }, ["id"],
            readOnly: false, destructive: false, openWorld: false),
        ToolDef("mail_log", "收信日志尾部（默认 50 条）",
            new JsonObject { ["limit"] = IntProp("条数 1–200，默认 50") }, [],
            readOnly: true, destructive: false, openWorld: false),
    ];

    public async Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken ct)
    {
        try
        {
            return name switch
            {
                "mail_status" => Status(),
                "mail_accounts_list" => AccountsList(),
                "mail_account_upsert" => UpsertAccount(args),
                "mail_account_delete" => DeleteAccount(args),
                "mail_test" => await TestAsync(args, ct).ConfigureAwait(false),
                "mail_list" => await ListAsync(args, ct).ConfigureAwait(false),
                "mail_read" => await ReadAsync(args, ct).ConfigureAwait(false),
                "mail_send" => await SendAsync(args, ct).ConfigureAwait(false),
                "mail_rules_list" => RulesList(),
                "mail_rule_validate" => ValidateRule(args),
                "mail_rule_upsert" => UpsertRule(args),
                "mail_rule_delete" => DeleteRule(args),
                "mail_queue_list" => QueueList(args),
                "mail_queue_approve" => await ApproveAsync(args, ct).ConfigureAwait(false),
                "mail_queue_reject" => Reject(args),
                "mail_poll" => await PollAsync(ct).ConfigureAwait(false),
                "mail_events_next" => await EventsNextAsync(args, ct).ConfigureAwait(false),
                "mail_event_ack" => Ack(args),
                "mail_log" => Log(args),
                _ => ToolResult.Fail("MAIL_UNKNOWN_TOOL", "unknown tool: " + name),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Fail("MAIL_INTERNAL", ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ───────────────────────────── 状态 / 账户 ─────────────────────────────

    private ToolResult Status()
    {
        var accounts = MailSecretStore.LoadAccounts(_home);
        var rules = MailStore.LoadRules(_home);
        var queue = MailQueueStore.Load(_home);
        var events = MailEventStore.Load(_home);
        var status = _inbox?.SnapshotStatus();
        var accountRows = new JsonArray();
        if (status is not null)
        {
            foreach (var row in status.Accounts)
            {
                accountRows.Add((JsonNode)new JsonObject
                {
                    ["accountId"] = row.AccountId,
                    ["name"] = row.Name,
                    ["enabled"] = row.Enabled,
                    ["lastPoll"] = row.LastPoll?.ToString("O"),
                    ["lastMessageAt"] = row.LastMessageAt?.ToString("O"),
                    ["lastError"] = row.LastError,
                    ["fetched"] = row.Fetched,
                });
            }
        }
        var data = new JsonObject
        {
            ["version"] = "1.0.0",
            ["home"] = _home,
            ["accounts"] = accounts.Accounts.Count,
            ["rules"] = rules.Rules.Count,
            ["queue"] = queue.Count,
            ["events"] = events.Count,
            ["running"] = status?.Running ?? false,
            ["lastPoll"] = status?.LastPoll?.ToString("O"),
            ["lastError"] = status?.LastError ?? accounts.Error ?? rules.Error,
            ["accountStatus"] = accountRows,
        };
        return ToolResult.Ok($"{data["accounts"]} account(s), {data["rules"]} rule(s), {data["queue"]} queued, {data["events"]} event(s)", data);
    }

    private ToolResult AccountsList()
    {
        var config = MailSecretStore.LoadAccounts(_home);
        var array = new JsonArray();
        foreach (var account in config.Accounts) array.Add((JsonNode)AccountJson(account));
        return ToolResult.Ok($"{config.Accounts.Count} account(s)", new JsonObject
        {
            ["accounts"] = array,
            ["error"] = config.Error,
        });
    }

    private ToolResult UpsertAccount(JsonObject args)
    {
        if (args["account"] is not JsonObject incoming)
            return ToolResult.Fail("MAIL_VALIDATION", "account 必须是对象");
        var id = Str(incoming, "id")?.Trim() ?? "";
        if (id.Length == 0) return ToolResult.Fail("MAIL_VALIDATION", "account.id 不能为空");

        var config = MailSecretStore.LoadAccounts(_home);
        var existing = config.Accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        var merged = existing?.ToJson() ?? new JsonObject { ["id"] = id };
        foreach (var pair in incoming)
        {
            if (pair.Key is "password" or "token") continue;
            merged[pair.Key] = pair.Value?.DeepClone();
        }
        if (Str(incoming, "password") is { Length: > 0 } password) merged["password"] = password;
        if (Str(incoming, "token") is { Length: > 0 } token) merged["token"] = token;

        var account = MailAccount.Parse(merged);
        if (account is null) return ToolResult.Fail("MAIL_VALIDATION", "account 解析失败（id 必填）");
        if (MailStore.ValidateAccount(account) is { } invalid)
            return ToolResult.Fail("MAIL_VALIDATION", invalid);

        var list = config.Accounts.Where(a => !string.Equals(a.Id, id, StringComparison.Ordinal)).ToList();
        list.Add(account);
        if (!MailSecretStore.SaveAccounts(_home, list, out var secretError))
            return ToolResult.Fail("MAIL_SECRETS", secretError ?? "凭据写入失败");
        MailStore.SaveAccounts(_home, list, includeSecrets: false);
        return ToolResult.Ok($"saved account {account.Id}", new JsonObject { ["account"] = AccountJson(account) });
    }

    private ToolResult DeleteAccount(JsonObject args)
    {
        var id = Str(args, "id")?.Trim() ?? "";
        if (id.Length == 0) return ToolResult.Fail("MAIL_VALIDATION", "id 不能为空");
        var config = MailSecretStore.LoadAccounts(_home);
        if (config.Accounts.All(a => !string.Equals(a.Id, id, StringComparison.Ordinal)))
            return ToolResult.Fail("MAIL_UNKNOWN_ACCOUNT", "account not found: " + id);

        var list = config.Accounts.Where(a => !string.Equals(a.Id, id, StringComparison.Ordinal)).ToList();
        MailStore.SaveAccounts(_home, list, includeSecrets: false);
        var secrets = MailSecretStore.Load(_home, out _).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        secrets.Remove(id);
        MailSecretStore.Save(_home, secrets, out _);
        return ToolResult.Ok($"deleted account {id}", new JsonObject
        {
            ["deleted"] = id,
            ["remaining"] = list.Count,
        });
    }

    // ───────────────────────────── 收信浏览 / 发送 ─────────────────────────────

    private async Task<ToolResult> TestAsync(JsonObject args, CancellationToken ct)
    {
        if (FindAccount(args) is not { } account) return AccountError(args);
        var result = await _transport.TestAccountAsync(account, ct).ConfigureAwait(false);
        return result.Ok
            ? ToolResult.Ok(result.Error ?? "connected", new JsonObject { ["ok"] = true, ["message"] = result.Error })
            : ToolResult.Fail("MAIL_IMAP", result.Error ?? "unknown");
    }

    private async Task<ToolResult> ListAsync(JsonObject args, CancellationToken ct)
    {
        if (FindAccount(args) is not { } account) return AccountError(args);
        var folder = Str(args, "folder");
        var limit = Math.Clamp(Int(args, "limit") ?? 20, 1, 50);
        var before = Uint(args, "beforeUid");
        var result = await _transport.ListAsync(account, folder, limit, before, ct).ConfigureAwait(false);
        if (!result.Ok) return ToolResult.Fail("MAIL_IMAP", result.Error ?? "unknown");

        var items = new JsonArray();
        foreach (var item in result.Items)
        {
            items.Add((JsonNode)new JsonObject
            {
                ["uid"] = item.Uid,
                ["date"] = item.Date.ToString("O"),
                ["from"] = item.From,
                ["fromAddress"] = item.FromAddress,
                ["to"] = item.To,
                ["subject"] = item.Subject,
                ["messageId"] = item.MessageId,
                ["hasAttachments"] = item.HasAttachments,
                ["size"] = item.Size,
            });
        }
        var name = folder ?? account.Folder;
        return ToolResult.Ok($"{result.Items.Count} message(s) in {name} (total {result.FolderCount})", new JsonObject
        {
            ["account"] = account.Id,
            ["folder"] = name,
            ["folderCount"] = result.FolderCount,
            ["items"] = items,
        });
    }

    private async Task<ToolResult> ReadAsync(JsonObject args, CancellationToken ct)
    {
        if (FindAccount(args) is not { } account) return AccountError(args);
        var uid = Uint(args, "uid") ?? 0;
        if (uid == 0) return ToolResult.Fail("MAIL_VALIDATION", "uid 必须是正整数");
        var maxChars = Math.Clamp(Int(args, "maxChars") ?? 8_000, 500, 20_000);
        var result = await _transport.ReadAsync(account, Str(args, "folder"), uid, ct).ConfigureAwait(false);
        if (!result.Ok || result.Mail is null) return ToolResult.Fail("MAIL_IMAP", result.Error ?? "unknown");

        var mail = result.Mail;
        string? snapshot = null;
        string? snapshotError = null;
        try
        {
            snapshot = MailQuarantine.Write(_home, mail);
        }
        catch (Exception ex)
        {
            snapshotError = ex.GetType().Name + ": " + ex.Message;
        }

        var attachments = new JsonArray();
        foreach (var attachment in mail.Attachments)
        {
            attachments.Add((JsonNode)new JsonObject
            {
                ["fileName"] = attachment.FileName,
                ["contentType"] = attachment.ContentType,
                ["size"] = attachment.SizeBytes,
            });
        }

        var text = mail.TextBody;
        var truncated = text.Length > maxChars;
        if (truncated) text = text[..maxChars];

        return ToolResult.Ok($"mail {uid} from {mail.FromAddress}: {mail.Subject}", new JsonObject
        {
            ["account"] = account.Id,
            ["folder"] = mail.Folder,
            ["uid"] = uid,
            ["messageId"] = mail.MessageId,
            ["from"] = mail.From,
            ["fromAddress"] = mail.FromAddress,
            ["to"] = mail.To,
            ["subject"] = mail.Subject,
            ["date"] = mail.Date.ToString("O"),
            ["text"] = text,
            ["truncated"] = truncated,
            ["textLength"] = mail.TextBody.Length,
            ["htmlLength"] = mail.HtmlBody.Length,
            ["attachments"] = attachments,
            ["snapshotPath"] = snapshot,
            ["snapshotError"] = snapshotError,
        });
    }

    private async Task<ToolResult> SendAsync(JsonObject args, CancellationToken ct)
    {
        if (FindAccount(args) is not { } account) return AccountError(args);
        var to = Str(args, "to")?.Trim() ?? "";
        var subject = Str(args, "subject") ?? "";
        var text = Str(args, "text") ?? "";
        if (to.Length == 0) return ToolResult.Fail("MAIL_VALIDATION", "to 不能为空");
        if (!account.CanSend) return ToolResult.Fail("MAIL_SMTP_NOT_CONFIGURED", "smtpHost 未配置，账户只能收信");
        var result = await _transport.SendAsync(account, to, subject, text, ct).ConfigureAwait(false);
        return result.Ok
            ? ToolResult.Ok("sent", new JsonObject { ["ok"] = true })
            : ToolResult.Fail("MAIL_SMTP", result.Error ?? "unknown");
    }

    // ───────────────────────────── 规则 / 队列 / 日志 ─────────────────────────────

    private ToolResult RulesList()
    {
        var config = MailStore.LoadRules(_home);
        var array = new JsonArray();
        foreach (var rule in config.Rules) array.Add((JsonNode)rule.ToJson());
        return ToolResult.Ok($"{config.Rules.Count} rule(s)", new JsonObject
        {
            ["rules"] = array,
            ["error"] = config.Error,
        });
    }

    private ToolResult ValidateRule(JsonObject args)
    {
        if (args["rule"] is not JsonObject json) return ToolResult.Fail("MAIL_VALIDATION", "rule 必须是对象");
        var rule = MailRule.Parse(json);
        if (rule is null) return ToolResult.Fail("MAIL_VALIDATION", "rule.id 不能为空");
        if (MailStore.ValidateRule(rule) is { } invalid) return ToolResult.Fail("MAIL_VALIDATION", invalid);
        return ToolResult.Ok("rule ok", new JsonObject { ["ok"] = true, ["id"] = rule.Id });
    }

    private ToolResult UpsertRule(JsonObject args)
    {
        if (args["rule"] is not JsonObject json) return ToolResult.Fail("MAIL_VALIDATION", "rule 必须是对象");
        var rule = MailRule.Parse(json);
        if (rule is null) return ToolResult.Fail("MAIL_VALIDATION", "rule.id 不能为空");
        if (MailStore.ValidateRule(rule) is { } invalid) return ToolResult.Fail("MAIL_VALIDATION", invalid);

        var config = MailStore.LoadRules(_home);
        var list = config.Rules.Where(r => !string.Equals(r.Id, rule.Id, StringComparison.Ordinal)).ToList();
        list.Add(rule);
        MailStore.SaveRules(_home, list);
        return ToolResult.Ok($"saved rule {rule.Id}", new JsonObject
        {
            ["rule"] = rule.ToJson(),
            ["rules"] = list.Count,
        });
    }

    private ToolResult DeleteRule(JsonObject args)
    {
        var id = Str(args, "id")?.Trim() ?? "";
        if (id.Length == 0) return ToolResult.Fail("MAIL_VALIDATION", "id 不能为空");
        var config = MailStore.LoadRules(_home);
        var list = config.Rules.Where(r => !string.Equals(r.Id, id, StringComparison.Ordinal)).ToList();
        if (list.Count == config.Rules.Count) return ToolResult.Fail("MAIL_UNKNOWN_RULE", "rule not found: " + id);
        MailStore.SaveRules(_home, list);
        return ToolResult.Ok($"deleted rule {id}", new JsonObject { ["deleted"] = id, ["remaining"] = list.Count });
    }

    private ToolResult QueueList(JsonObject args)
    {
        var limit = Math.Clamp(Int(args, "limit") ?? 20, 1, 50);
        var queue = MailQueueStore.Load(_home);
        var array = new JsonArray();
        foreach (var item in queue.Take(limit))
        {
            array.Add((JsonNode)new JsonObject
            {
                ["id"] = item.Id,
                ["ruleId"] = item.RuleId,
                ["accountId"] = item.AccountId,
                ["messageId"] = item.MessageId,
                ["subject"] = item.Subject,
                ["from"] = item.From,
                ["folder"] = item.Folder,
                ["at"] = item.At.ToString("O"),
                ["mailFilePath"] = item.MailFilePath,
            });
        }
        return ToolResult.Ok($"{queue.Count} queued", new JsonObject
        {
            ["total"] = queue.Count,
            ["items"] = array,
        });
    }

    private ToolResult Log(JsonObject args)
    {
        var limit = Math.Clamp(Int(args, "limit") ?? 50, 1, 200);
        var entries = new MailJournal(_home).Recent(limit);
        var array = new JsonArray();
        foreach (var entry in entries)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["at"] = entry.At.ToString("O"),
                ["kind"] = entry.Kind,
                ["account"] = entry.AccountId,
                ["messageId"] = entry.MessageId,
                ["rule"] = entry.RuleId,
                ["message"] = entry.Message,
            });
        }
        return ToolResult.Ok($"{entries.Count} log entry/entries", new JsonObject { ["items"] = array });
    }

    private async Task<ToolResult> ApproveAsync(JsonObject args, CancellationToken ct)
    {
        if (_inbox is null) return ToolResult.Fail("MAIL_SERVICE_NOT_READY", "收信服务未启动");
        var queueId = Str(args, "queueId")?.Trim() ?? "";
        if (queueId.Length == 0) return ToolResult.Fail("MAIL_VALIDATION", "queueId 不能为空");
        var result = await _inbox.ApproveAsync(queueId, ct).ConfigureAwait(false);
        return result.Ok
            ? ToolResult.Ok("approved", new JsonObject
            {
                ["ok"] = true,
                ["queued"] = result.Queued,
                ["session"] = result.SessionId,
            })
            : ToolResult.Fail("MAIL_QUEUE", result.Error ?? "approve failed");
    }

    private ToolResult Reject(JsonObject args)
    {
        if (_inbox is null) return ToolResult.Fail("MAIL_SERVICE_NOT_READY", "收信服务未启动");
        var queueId = Str(args, "queueId")?.Trim() ?? "";
        if (queueId.Length == 0) return ToolResult.Fail("MAIL_VALIDATION", "queueId 不能为空");
        return _inbox.Discard(queueId)
            ? ToolResult.Ok("rejected", new JsonObject { ["ok"] = true })
            : ToolResult.Fail("MAIL_QUEUE", "queue item not found: " + queueId);
    }

    private async Task<ToolResult> PollAsync(CancellationToken ct)
    {
        if (_inbox is null) return ToolResult.Fail("MAIL_SERVICE_NOT_READY", "收信服务未启动");
        var result = await _inbox.PollAsync(ct).ConfigureAwait(false);
        var data = new JsonObject
        {
            ["ok"] = result.Ok,
            ["error"] = result.Error,
            ["accounts"] = result.Accounts,
            ["fetched"] = result.Fetched,
            ["matched"] = result.Matched,
            ["dispatched"] = result.Dispatched,
            ["queued"] = result.Queued,
            ["skipped"] = result.Skipped,
        };
        return result.Ok
            ? ToolResult.Ok($"{result.Accounts} account(s): {result.Fetched} fetched, {result.Matched} matched, " +
                            $"{result.Dispatched} event(s), {result.Queued} queued", data)
            : ToolResult.Fail("MAIL_IMAP", result.Error ?? "poll failed");
    }

    private async Task<ToolResult> EventsNextAsync(JsonObject args, CancellationToken ct)
    {
        var wait = Math.Clamp(Int(args, "waitMs") ?? 25_000, 0, 30_000);
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(wait);
        while (true)
        {
            var events = MailEventStore.Load(_home);
            if (events.Count > 0)
            {
                var array = new JsonArray();
                foreach (var entry in events.Take(20)) array.Add((JsonNode)EventJson(entry));
                return ToolResult.Ok($"{events.Count} event(s)", new JsonObject { ["events"] = array });
            }
            if (DateTimeOffset.UtcNow >= deadline)
                return ToolResult.Ok("no events", new JsonObject { ["events"] = new JsonArray() });
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
    }

    private ToolResult Ack(JsonObject args)
    {
        var id = Str(args, "id")?.Trim() ?? "";
        if (id.Length == 0) return ToolResult.Fail("MAIL_VALIDATION", "id 不能为空");
        return MailEventStore.Ack(_home, id)
            ? ToolResult.Ok("acked", new JsonObject { ["ok"] = true })
            : ToolResult.Fail("MAIL_EVENT", "event not found: " + id);
    }

    private static JsonObject EventJson(MailDispatchEvent entry) => new()
    {
        ["id"] = entry.Id,
        ["ruleId"] = entry.RuleId,
        ["ruleName"] = entry.RuleName,
        ["targetKind"] = entry.TargetKind,
        ["targetWorkspace"] = entry.TargetWorkspace,
        ["accountId"] = entry.AccountId,
        ["messageId"] = entry.MessageId,
        ["subject"] = entry.Subject,
        ["from"] = entry.From,
        ["folder"] = entry.Folder,
        ["prompt"] = entry.Prompt,
        ["mailFilePath"] = entry.MailFilePath,
        ["at"] = entry.At.ToString("O"),
    };

    // ───────────────────────────── 辅助 ─────────────────────────────

    private MailAccount? FindAccount(JsonObject args)
    {
        var id = Str(args, "account")?.Trim() ?? "";
        if (id.Length == 0) return null;
        return MailSecretStore.LoadAccounts(_home).Accounts
            .FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
    }

    private static ToolResult AccountError(JsonObject args) =>
        ToolResult.Fail("MAIL_UNKNOWN_ACCOUNT", "account not found: " + (Str(args, "account") ?? ""));

    private static JsonObject AccountJson(MailAccount account) => new()
    {
        ["id"] = account.Id,
        ["name"] = account.Name,
        ["address"] = account.Address,
        ["imapHost"] = account.ImapHost,
        ["imapPort"] = account.ImapPort,
        ["imapSecurity"] = account.ImapSecurity,
        ["auth"] = account.Auth,
        ["username"] = account.Username,
        ["folder"] = account.Folder,
        ["enabled"] = account.Enabled,
        ["smtpHost"] = account.SmtpHost,
        ["smtpPort"] = account.SmtpPort,
        ["smtpSecurity"] = account.SmtpSecurity,
        ["hasPassword"] = account.Password.Length > 0,
        ["hasToken"] = account.Token.Length > 0,
    };

    private static JsonObject ToolDef(string name, string description, JsonObject properties,
        string[] required, bool readOnly, bool destructive, bool openWorld)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false,
        };
        if (required.Length > 0)
            schema["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema,
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = readOnly,
                ["destructiveHint"] = destructive,
                ["idempotentHint"] = readOnly,
                ["openWorldHint"] = openWorld,
            },
        };
    }

    private static JsonObject StrProp(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    private static JsonObject IntProp(string description) =>
        new() { ["type"] = "integer", ["description"] = description };

    private static JsonObject Obj(string description) =>
        new() { ["type"] = "object", ["description"] = description };

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static uint? Uint(JsonObject o, string key)
    {
        if (Int(o, key) is { } i && i > 0) return (uint)i;
        if (o[key] is JsonValue v && v.TryGetValue<long>(out var l) && l > 0 && l <= uint.MaxValue) return (uint)l;
        return null;
    }
}
