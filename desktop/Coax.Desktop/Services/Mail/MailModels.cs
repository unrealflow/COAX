using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Mail;

/// <summary>
/// 一个邮箱账户（落盘 <c>~/.chatacp/coax-mail.jsonc</c>）。
/// <para>认证二选一：<c>auth</c>=password 用授权码 / 密码；<c>auth</c>=oauth2 用 <c>token</c>（XOAUTH2）。
/// 凭据只在这里与传输层之间流动：日志、<c>config.read</c>、面板状态都只出现掩码。</para>
/// </summary>
public sealed record MailAccount(
    string Id,
    string Name,
    string Address,
    string ImapHost,
    int ImapPort,
    string ImapSecurity,
    string Auth,
    string Username,
    string Password,
    string Token,
    string Folder = "INBOX",
    bool Enabled = true,
    string SmtpHost = "",
    int SmtpPort = 465,
    string SmtpSecurity = "ssl")
{
    public bool UsesOAuth => string.Equals(Auth, "oauth2", StringComparison.OrdinalIgnoreCase);

    public string Endpoint => $"{Username}@{ImapHost}:{ImapPort}";

    /// <summary>是否配了发信（回执 / 测试信）；为空表示只收不发。</summary>
    public bool CanSend => !string.IsNullOrWhiteSpace(SmtpHost);

    public static MailAccount? Parse(JsonObject o)
    {
        var id = Str(o, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        return new MailAccount(
            id.Trim(),
            Str(o, "name") ?? id.Trim(),
            Str(o, "address") ?? "",
            Str(o, "imapHost") ?? "",
            Int(o, "imapPort") ?? 993,
            NormalizeSecurity(Str(o, "imapSecurity"), "ssl"),
            NormalizeAuth(Str(o, "auth")),
            Str(o, "username") ?? Str(o, "address") ?? "",
            Str(o, "password") ?? "",
            Str(o, "token") ?? "",
            string.IsNullOrWhiteSpace(Str(o, "folder")) ? "INBOX" : Str(o, "folder")!,
            !(o["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var on) && !on),
            Str(o, "smtpHost") ?? "",
            Int(o, "smtpPort") ?? 465,
            NormalizeSecurity(Str(o, "smtpSecurity"), "ssl"));
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["id"] = Id,
            ["name"] = Name,
            ["address"] = Address,
            ["imapHost"] = ImapHost,
            ["imapPort"] = ImapPort,
            ["imapSecurity"] = ImapSecurity,
            ["auth"] = Auth,
            ["username"] = Username,
            ["folder"] = Folder,
        };
        if (!Enabled) o["enabled"] = false;
        if (!string.IsNullOrEmpty(Password)) o["password"] = Password;
        if (!string.IsNullOrEmpty(Token)) o["token"] = Token;
        if (!string.IsNullOrWhiteSpace(SmtpHost))
        {
            o["smtpHost"] = SmtpHost;
            o["smtpPort"] = SmtpPort;
            o["smtpSecurity"] = SmtpSecurity;
        }
        return o;
    }

    private static string NormalizeSecurity(string? value, string fallback) =>
        (value ?? "").Trim().ToLowerInvariant() switch
        {
            "ssl" => "ssl",
            "starttls" => "starttls",
            "none" => "none",
            "" => fallback,
            _ => fallback,
        };

    private static string NormalizeAuth(string? value) =>
        string.Equals((value ?? "").Trim(), "oauth2", StringComparison.OrdinalIgnoreCase) ? "oauth2" : "password";

    internal static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    internal static bool? Bool(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    internal static IReadOnlyList<string> Strings(JsonObject o, string key)
    {
        if (o[key] is not JsonArray array) return [];
        var list = new List<string>();
        foreach (var item in array)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                list.Add(s.Trim());
        }
        return list;
    }
}

/// <summary>邮件附件元数据；正文与字节在 <c>extract</c>=attachment 时才按白名单落地。</summary>
public sealed record MailAttachment(string FileName, string ContentType, long SizeBytes);

/// <summary>归一化后的一封邮件（UID 只在所属文件夹内唯一）。</summary>
public sealed record MailEnvelope(
    string AccountId,
    string Folder,
    long Uid,
    string MessageId,
    string From,
    string FromAddress,
    string To,
    string Subject,
    DateTimeOffset Date,
    string TextBody,
    string HtmlBody,
    IReadOnlyList<MailAttachment> Attachments,
    long SizeBytes)
{
    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>规则匹配与提示词用的纯文本：优先 text/plain，其次 HTML 转文本。</summary>
    public string BodyText =>
        !string.IsNullOrWhiteSpace(TextBody) ? TextBody : MailText.HtmlToText(HtmlBody);

    public string DisplayDate => Date.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

/// <summary>规则的匹配条件（全部满足才算命中；空条件视为「不限制」）。</summary>
public sealed record MailMatch(
    string From,
    string To,
    string SubjectRegex,
    IReadOnlyList<string> BodyKeywords,
    bool RequireAttachment,
    IReadOnlyList<string> AttachmentExtensions,
    string Folder)
{
    public static readonly MailMatch Empty = new("", "", "", [], false, [], "");

    public IReadOnlyList<string> Describe()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(From)) parts.Add("from~" + From);
        if (!string.IsNullOrWhiteSpace(To)) parts.Add("to~" + To);
        if (!string.IsNullOrWhiteSpace(SubjectRegex)) parts.Add("subject~/" + SubjectRegex + "/");
        if (BodyKeywords.Count > 0) parts.Add("body⊃" + string.Join("+", BodyKeywords));
        if (RequireAttachment) parts.Add("hasAttachments");
        if (AttachmentExtensions.Count > 0) parts.Add("ext⊂" + string.Join(",", AttachmentExtensions));
        if (!string.IsNullOrWhiteSpace(Folder)) parts.Add("folder=" + Folder);
        return parts.Count == 0 ? ["match any"] : parts;
    }
}

/// <summary>
/// 命中规则后的执行目标：<c>super</c> = Super 会话回合；<c>session</c> = 指定工作区的活动会话；
/// <c>todo</c> = 指定工作区的 TODO 队列（由自动驾驶起独立会话）。
/// </summary>
public sealed record MailTarget(string Kind, string Workspace, string SessionId)
{
    public const string Super = "super";
    public const string Session = "session";
    public const string Todo = "todo";

    public static MailTarget Parse(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            var kind = (MailAccount.Str(o, "kind") ?? "").Trim().ToLowerInvariant();
            return new MailTarget(
                kind == Session ? Session : kind == Todo ? Todo : Super,
                MailAccount.Str(o, "workspace") ?? "",
                MailAccount.Str(o, "sessionId") ?? "");
        }
        return new MailTarget(Super, "", "");
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["kind"] = Kind };
        if (!string.IsNullOrWhiteSpace(Workspace)) o["workspace"] = Workspace;
        if (!string.IsNullOrWhiteSpace(SessionId)) o["sessionId"] = SessionId;
        return o;
    }
}

/// <summary>
/// 一条可配置规则。求值顺序见 <see cref="MailRuleEvaluator"/>：先按 Order 升序、再用 Id 序数序打破平局；
/// 命中后是否继续看同一封邮件的 <see cref="StopOnFirst"/>。
/// </summary>
public sealed record MailRule(
    string Id,
    string Name,
    bool Enabled,
    int Order,
    MailMatch Match,
    string Extract,
    string PromptTemplate,
    MailTarget Target,
    string Policy,
    bool StopOnFirst,
    int MaxPerHour)
{
    public const string PolicyAuto = "auto";
    public const string PolicyQueue = "queue";

    /// <summary>auto = 直接派发；queue = 只入队，面板里人工确认后才派发。</summary>
    public bool AutoRun => !string.Equals(Policy, PolicyQueue, StringComparison.OrdinalIgnoreCase);

    public bool MatchesOnlyFirst => StopOnFirst;

    public static MailRule? Parse(JsonObject o)
    {
        var id = MailAccount.Str(o, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var m = o["match"] as JsonObject ?? new JsonObject();
        var match = new MailMatch(
            MailAccount.Str(m, "from") ?? "",
            MailAccount.Str(m, "to") ?? "",
            MailAccount.Str(m, "subjectRegex") ?? "",
            MailAccount.Strings(m, "bodyKeywords"),
            MailAccount.Bool(m, "hasAttachments") ?? false,
            NormalizeExtensions(MailAccount.Strings(m, "attachmentExtensions")),
            MailAccount.Str(m, "folder") ?? "");
        return new MailRule(
            id.Trim(),
            MailAccount.Str(o, "name") ?? id.Trim(),
            !(o["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var on) && !on),
            MailAccount.Int(o, "order") ?? 100,
            match,
            NormalizeExtract(MailAccount.Str(o, "extract")),
            MailAccount.Str(o, "promptTemplate") ?? MailPrompt.DefaultTemplate,
            MailTarget.Parse(o["target"]),
            string.Equals((MailAccount.Str(o, "policy") ?? "").Trim(), PolicyQueue, StringComparison.OrdinalIgnoreCase)
                ? PolicyQueue : PolicyAuto,
            MailAccount.Bool(o, "stopOnFirst") ?? true,
            Math.Max(0, MailAccount.Int(o, "maxPerHour") ?? 0));
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["id"] = Id,
            ["name"] = Name,
            ["order"] = Order,
            ["enabled"] = Enabled,
            ["match"] = new JsonObject
            {
                ["from"] = Match.From,
                ["to"] = Match.To,
                ["subjectRegex"] = Match.SubjectRegex,
                ["bodyKeywords"] = new JsonArray(Match.BodyKeywords.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
                ["hasAttachments"] = Match.RequireAttachment,
                ["attachmentExtensions"] = new JsonArray(Match.AttachmentExtensions.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
                ["folder"] = Match.Folder,
            },
            ["extract"] = Extract,
            ["target"] = Target.ToJson(),
            ["policy"] = Policy,
            ["stopOnFirst"] = StopOnFirst,
            ["promptTemplate"] = PromptTemplate,
        };
        if (MaxPerHour > 0) o["maxPerHour"] = MaxPerHour;
        return o;
    }

    /// <summary>扩展名归一：小写、补前导点，去空。</summary>
    public static IReadOnlyList<string> NormalizeExtensions(IReadOnlyList<string> raw)
    {
        var list = new List<string>();
        foreach (var item in raw)
        {
            var ext = item.Trim().ToLowerInvariant();
            if (ext.Length == 0) continue;
            if (!ext.StartsWith('.')) ext = "." + ext;
            if (!list.Contains(ext)) list.Add(ext);
        }
        return list;
    }

    private static string NormalizeExtract(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() switch
        {
            "html" => "html",
            "attachment" => "attachment",
            _ => "text",
        };
}

/// <summary>规则命中记录（含命中的条件文案，便于日志解释为什么触发）。</summary>
public sealed record MailRuleMatch(MailRule Rule, IReadOnlyList<string> Because);

/// <summary>被跳过的规则及原因（未命中条件 / 正则非法 / 停用）。</summary>
public sealed record MailRuleSkip(string RuleId, string Reason);

public sealed record MailRuleDecision(IReadOnlyList<MailRuleMatch> Matches, IReadOnlyList<MailRuleSkip> Skips)
{
    public bool Hit => Matches.Count > 0;
}

/// <summary>同一封邮件的准入判定：重复 Message-Id、限流、账户暂停。</summary>
public enum MailAdmission
{
    Accepted,
    Duplicate,
    RateLimited,
}

/// <summary>一次收信的结果（供面板与测试断言）。</summary>
public sealed record MailPollResult(
    bool Ok,
    string? Error,
    int Accounts,
    int Fetched,
    int Matched,
    int Dispatched,
    int Queued,
    int Skipped)
{
    public static MailPollResult Fail(string error) => new(false, error, 0, 0, 0, 0, 0, 0);
}

/// <summary>邮件的最小身份（日志 / 队列 / 派发共用，不携带正文）。</summary>
public sealed record MailRef(
    string AccountId,
    string RuleId,
    string MessageId,
    string From,
    string Subject,
    string Folder)
{
    public static MailRef Of(MailEnvelope mail, string ruleId) =>
        new(mail.AccountId, ruleId, mail.MessageId, mail.From, mail.Subject, mail.Folder);
}

/// <summary>规则命中后交给执行链路的请求。<see cref="MailFilePath"/> 是正文的隔离副本路径。</summary>
public sealed record MailDispatchRequest(
    MailRule Rule,
    MailAccount Account,
    MailRef Mail,
    string Prompt,
    string MailFilePath);

/// <summary>派发结果：SessionId 为实际接收回合的会话；Queued 表示只入队未启动。</summary>
public sealed record MailDispatchResult(bool Ok, string? SessionId, string? Error, bool Queued = false)
{
    public static MailDispatchResult Sent(string? sessionId) => new(true, sessionId, null);
    public static MailDispatchResult QueuedAt(string id) => new(true, null, null, true);
    public static MailDispatchResult Fail(string error) => new(false, null, error);
}

/// <summary>队列里等待人工确认的一条（policy=queue）。</summary>
public sealed record MailQueuedDispatch(
    string Id,
    string RuleId,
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
