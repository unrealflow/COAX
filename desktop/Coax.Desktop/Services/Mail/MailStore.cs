using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services.Mail;

/// <summary>COAX 邮箱文件布局（全部在 <c>~/.chatacp</c> 下，与通知渠道同级）。</summary>
public static class MailFiles
{
    public const string ConfigName = "coax-mail.jsonc";
    public const string RulesName = "coax-mail-rules.jsonc";
    public const string StateName = "coax-mail-state.json";
    public const string QueueName = "coax-mail-queue.json";
    public const string EventsName = "coax-mail-events.json";
    public const string JournalName = "coax-mail-log.jsonl";
    public const string InboxDirName = "coax-mail-inbox";

    public static string Config(string home) => Path.Combine(home, ConfigName);
    public static string Rules(string home) => Path.Combine(home, RulesName);
    public static string State(string home) => Path.Combine(home, StateName);
    public static string Queue(string home) => Path.Combine(home, QueueName);
    public static string Events(string home) => Path.Combine(home, EventsName);
    public static string Journal(string home) => Path.Combine(home, JournalName);
    public static string Inbox(string home) => Path.Combine(home, InboxDirName);
}

/// <summary>账户配置读取结果；损坏的文件不抛出，错误交给面板展示。</summary>
public sealed record MailAccountConfig(IReadOnlyList<MailAccount> Accounts, string? Error);

/// <summary>规则配置读取结果。</summary>
public sealed record MailRuleConfig(IReadOnlyList<MailRule> Rules, string? Error);

/// <summary>
/// 账户 / 规则的 JSONC 存取与校验。写入走 <see cref="AtomicFile"/>；读取容忍注释与尾逗号。
/// 校验错误文案不含任何凭据原文。
/// </summary>
public static class MailStore
{
    private const string AccountHeader =
        "// COAX 邮箱账户（JSONC）：面板保存会重写本文件，行内注释不会保留。\n" +
        "// 字段：id / name / address / imapHost / imapPort / imapSecurity(ssl|starttls|none) /\n" +
        "//       auth(password|oauth2) / username / password / token / folder / enabled /\n" +
        "//       smtpHost / smtpPort / smtpSecurity。password 与 token 二选一。\n";

    private static readonly string RuleHeader =
        "// COAX 邮件规则（JSONC）：order 升序求值，同序按 id 序数序；stopOnFirst 默认 true。\n" +
        "// match: from / to（不区分大小写子串）/ subjectRegex / bodyKeywords（全部命中）/\n" +
        "//        hasAttachments / attachmentExtensions / folder。\n" +
        "// extract: text|html|attachment；policy: auto|queue；target: {kind:super|session, workspace, sessionId}。\n" +
        "// promptTemplate 支持占位符：" + string.Join(" ", MailPrompt.Placeholders) + "\n";

    private static readonly Regex IdPattern = new(
        "^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant);

    // ─────────────────────────────── 账户 ───────────────────────────────

    public static MailAccountConfig LoadAccounts(string home) => LoadAccounts(home, requireCredentials: true);

    /// <summary>
    /// 读取账户。<paramref name="requireCredentials"/>=false 供服务端使用：凭据已拆到 DPAPI secrets 文件，
    /// JSONC 里没有 password / token 不应导致账户被跳过。
    /// </summary>
    public static MailAccountConfig LoadAccounts(string home, bool requireCredentials)
    {
        var path = MailFiles.Config(home);
        var root = MailJsonc.ReadObject(path, out var error);
        if (root is null) return new MailAccountConfig([], error);
        var list = new List<MailAccount>();
        var errors = new List<string>();
        if (root["accounts"] is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not JsonObject o) continue;
                var account = MailAccount.Parse(o);
                if (account is null)
                {
                    errors.Add("账户缺少 id，已跳过");
                    continue;
                }
                if (ValidateAccount(account, requireCredentials) is { } invalid)
                {
                    errors.Add($"{account.Id}: {invalid}");
                    continue;
                }
                list.Add(account);
            }
        }
        return new MailAccountConfig(list, errors.Count > 0 ? string.Join("；", errors) : null);
    }

    /// <param name="includeSecrets">false 时 JSONC 不写 password / token（凭据在 DPAPI secrets 文件）。</param>
    public static void SaveAccounts(string home, IReadOnlyList<MailAccount> accounts, bool includeSecrets = true)
    {
        var array = new JsonArray(accounts.Select(a =>
        {
            JsonObject json = a.ToJson();
            if (!includeSecrets)
            {
                json.Remove("password");
                json.Remove("token");
            }
            return (JsonNode)json;
        }).ToArray());
        var root = new JsonObject { ["version"] = 1, ["accounts"] = array };
        AtomicFile.WriteAllText(MailFiles.Config(home), AccountHeader + root.ToJsonString(WriteOptions) + "\n");
    }

    /// <summary>返回首个校验错误；通过返回 null。</summary>
    public static string? ValidateAccount(MailAccount account) => ValidateAccount(account, requireCredentials: true);

    /// <summary>校验账户；<paramref name="requireCredentials"/>=false 时允许凭据为空（服务端读取拆表配置）。</summary>
    public static string? ValidateAccount(MailAccount account, bool requireCredentials)
    {
        if (!IdPattern.IsMatch(account.Id ?? "")) return "id 只能包含字母 / 数字 / . _ -，长度 1–64";
        if (!account.Address.Contains('@', StringComparison.Ordinal)) return "address 必须是完整邮箱地址";
        if (string.IsNullOrWhiteSpace(account.ImapHost)) return "imapHost 不能为空";
        if (account.ImapPort is < 1 or > 65535) return "imapPort 必须在 1–65535";
        if (string.IsNullOrWhiteSpace(account.Folder)) return "folder 不能为空";
        if (string.IsNullOrWhiteSpace(account.Username)) return "username 不能为空";
        if (requireCredentials)
        {
            if (account.UsesOAuth)
            {
                if (string.IsNullOrWhiteSpace(account.Token)) return "auth=oauth2 时必须填 token";
            }
            else if (string.IsNullOrWhiteSpace(account.Password))
            {
                return "auth=password 时必须填 password（授权码）";
            }
        }
        if (account.CanSend && account.SmtpPort is < 1 or > 65535) return "smtpPort 必须在 1–65535";
        return null;
    }

    // ─────────────────────────────── 规则 ───────────────────────────────

    public static MailRuleConfig LoadRules(string home)
    {
        var path = MailFiles.Rules(home);
        var root = MailJsonc.ReadObject(path, out var error);
        if (root is null) return new MailRuleConfig([], error);
        var list = new List<MailRule>();
        var errors = new List<string>();
        if (root["rules"] is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not JsonObject o) continue;
                var rule = MailRule.Parse(o);
                if (rule is null)
                {
                    errors.Add("规则缺少 id，已跳过");
                    continue;
                }
                if (ValidateRule(rule) is { } invalid)
                {
                    errors.Add($"{rule.Id}: {invalid}");
                    continue;
                }
                list.Add(rule);
            }
        }
        var duplicate = list.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) errors.Add("规则 id 重复：" + duplicate.Key);
        return new MailRuleConfig(list, errors.Count > 0 ? string.Join("；", errors) : null);
    }

    public static void SaveRules(string home, IReadOnlyList<MailRule> rules)
    {
        var array = new JsonArray(rules.Select(r => (JsonNode)r.ToJson()).ToArray());
        var root = new JsonObject { ["version"] = 1, ["rules"] = array };
        AtomicFile.WriteAllText(MailFiles.Rules(home), RuleHeader + root.ToJsonString(WriteOptions) + "\n");
    }

    /// <summary>返回首个校验错误；非法正则在这里被拦下（不会进入求值循环）。</summary>
    public static string? ValidateRule(MailRule rule)
    {
        if (!IdPattern.IsMatch(rule.Id ?? "")) return "id 只能包含字母 / 数字 / . _ -，长度 1–64";
        if (string.IsNullOrWhiteSpace(rule.Name)) return "name 不能为空";
        if (rule.Name.Length > 120) return "name 不能超过 120 字符";
        if (rule.Order is < 0 or > 100000) return "order 必须在 0–100000";
        if (rule.Match.From.Length > 200 || rule.Match.To.Length > 200) return "from / to 不能超过 200 字符";
        if (!string.IsNullOrWhiteSpace(rule.Match.SubjectRegex))
        {
            try
            {
                _ = new Regex(rule.Match.SubjectRegex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(200));
            }
            catch (Exception ex) when (ex is ArgumentException or RegexParseException)
            {
                return "subjectRegex 非法：" + ex.Message;
            }
        }
        if (rule.Match.BodyKeywords.Count > 32) return "bodyKeywords 最多 32 个";
        if (rule.Match.BodyKeywords.Any(k => k.Length > 200)) return "bodyKeywords 单项不能超过 200 字符";
        if (rule.Extract is not ("text" or "html" or "attachment")) return "extract 必须是 text / html / attachment";
        if (rule.Policy is not (MailRule.PolicyAuto or MailRule.PolicyQueue)) return "policy 必须是 auto / queue";
        if (rule.Target.Kind is not (MailTarget.Super or MailTarget.Session or MailTarget.Todo))
            return "target.kind 必须是 super / session / todo";
        if (rule.Target.Kind is MailTarget.Session or MailTarget.Todo
            && string.IsNullOrWhiteSpace(rule.Target.Workspace))
            return "target=session / todo 时必须填 workspace";
        if (string.IsNullOrWhiteSpace(rule.PromptTemplate)) return "promptTemplate 不能为空";
        if (rule.PromptTemplate.Length > 20_000) return "promptTemplate 不能超过 20000 字符";
        if (rule.Target.Kind != MailTarget.Session
            && !rule.Target.SessionId.Equals("", StringComparison.Ordinal))
            return "target 不是 session 时不要再填 sessionId";
        if (rule.MaxPerHour is < 0 or > 600) return "maxPerHour 必须在 0–600（0 = 不限）";
        return null;
    }

    private static readonly System.Text.Json.JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
}

/// <summary>
/// JSONC 读取：字符串感知地剥掉 <c>//</c> / <c>/* */</c> 注释与尾逗号后再交给 System.Text.Json。
/// 只服务邮箱配置（渠道 / 任务各有自己的清理器），解析失败返回 null 并给出可读错误。
/// </summary>
public static class MailJsonc
{
    public static JsonObject? ReadObject(string path, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;
            var node = JsonNode.Parse(Strip(text));
            if (node is JsonObject obj) return obj;
            error = Path.GetFileName(path) + " 的根节点必须是对象";
            return null;
        }
        catch (Exception ex)
        {
            error = Path.GetFileName(path) + " 解析失败：" + ex.Message;
            return null;
        }
    }

    public static string Strip(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < text.Length)
                {
                    sb.Append(text[++i]);
                    continue;
                }
                if (c == '"') inString = false;
                continue;
            }
            if (c == '"')
            {
                inString = true;
                sb.Append(c);
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                if (i < text.Length) sb.Append('\n');
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i++;
                sb.Append(' ');
                continue;
            }
            sb.Append(c);
        }
        return RemoveTrailingCommas(sb.ToString());
    }

    private static string RemoveTrailingCommas(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < text.Length) sb.Append(text[++i]);
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; sb.Append(c); continue; }
            if (c == ',')
            {
                var j = i + 1;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j < text.Length && (text[j] == '}' || text[j] == ']')) continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>凭据掩码：面板与日志只出现尾号，不出现原文。</summary>
public static class MailSecrets
{
    public static string Mask(string? secret)
    {
        var text = secret ?? "";
        if (text.Length == 0) return "";
        if (text.Length <= 4) return "***";
        return "***" + text[^2..];
    }

    /// <summary>把任意文本里出现的账户凭据整值替换成掩码（异常文案、日志共用）。</summary>
    public static string Redact(string? text, IEnumerable<MailAccount> accounts)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var redacted = text;
        foreach (var account in accounts)
        {
            foreach (var secret in new[] { account.Password, account.Token })
            {
                if (string.IsNullOrWhiteSpace(secret) || secret.Length < 4) continue;
                redacted = redacted.Replace(secret, "***", StringComparison.Ordinal);
            }
        }
        return redacted;
    }
}


