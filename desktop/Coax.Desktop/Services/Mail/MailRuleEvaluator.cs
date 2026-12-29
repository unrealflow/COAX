using System.Text.RegularExpressions;

namespace Coax.Desktop.Services.Mail;

/// <summary>
/// 规则求值（纯函数，可单测）：
/// <list type="number">
/// <item>只取 <c>enabled</c> 的规则，按 <c>order</c> 升序排序，同序按 <c>id</c> 序数序（确定顺序）。</item>
/// <item>单条规则内所有条件 AND；空条件不限制。</item>
/// <item>命中后 <c>stopOnFirst</c>=true 立即停止（默认），false 继续求值后续规则。</item>
/// <item>未命中 / 正则非法都记进 <see cref="MailRuleDecision.Skips"/>，供面板解释「为什么没触发」。</item>
/// </list>
/// </summary>
public static class MailRuleEvaluator
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    public static MailRuleDecision Evaluate(IReadOnlyList<MailRule> rules, MailEnvelope mail)
    {
        var ordered = rules
            .Where(r => r.Enabled)
            .OrderBy(r => r.Order)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
        var matches = new List<MailRuleMatch>();
        var skips = new List<MailRuleSkip>();
        foreach (var rule in ordered)
        {
            var reason = Test(rule, mail, out var because);
            if (reason is null) matches.Add(new MailRuleMatch(rule, because));
            else skips.Add(new MailRuleSkip(rule.Id, reason));
            if (reason is null && rule.StopOnFirst) break;
        }
        return new MailRuleDecision(matches, skips);
    }

    /// <summary>命中返回 null，并把命中的条件写进 <paramref name="because"/>；否则返回跳过原因。</summary>
    public static string? Test(MailRule rule, MailEnvelope mail, out IReadOnlyList<string> because)
    {
        var hit = new List<string>();
        because = hit;
        var match = rule.Match;

        if (!string.IsNullOrWhiteSpace(match.Folder)
            && !string.Equals(match.Folder.Trim(), mail.Folder, StringComparison.OrdinalIgnoreCase))
            return "folder-mismatch";

        if (!string.IsNullOrWhiteSpace(match.From)
            && !Contains(mail.From + " " + mail.FromAddress, match.From))
            return "from-mismatch";

        if (!string.IsNullOrWhiteSpace(match.To) && !Contains(mail.To, match.To))
            return "to-mismatch";

        if (!string.IsNullOrWhiteSpace(match.SubjectRegex))
        {
            bool subjectHit;
            try
            {
                subjectHit = Regex.IsMatch(mail.Subject ?? "", match.SubjectRegex,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            }
            catch (Exception ex) when (ex is ArgumentException or RegexParseException)
            {
                return "invalid-subject-regex";
            }
            catch (RegexMatchTimeoutException)
            {
                return "subject-regex-timeout";
            }
            if (!subjectHit) return "subject-regex-no-match";
            hit.Add("subject~/" + match.SubjectRegex + "/");
        }
        if (!string.IsNullOrWhiteSpace(match.From)) hit.Add("from~" + match.From);

        if (match.BodyKeywords.Count > 0)
        {
            var body = MailText.ForRule(mail, rule.Extract);
            foreach (var keyword in match.BodyKeywords)
            {
                if (!body.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    return "body-keyword-missing:" + keyword;
            }
            hit.Add("body⊃" + string.Join("+", match.BodyKeywords));
        }

        if (match.RequireAttachment && !mail.HasAttachments) return "no-attachment";

        if (match.AttachmentExtensions.Count > 0)
        {
            var any = mail.Attachments.Any(a =>
                match.AttachmentExtensions.Any(ext =>
                    Path.GetExtension(a.FileName).Equals(ext, StringComparison.OrdinalIgnoreCase)));
            if (!any) return "attachment-ext-mismatch";
            hit.Add("ext⊂" + string.Join(",", match.AttachmentExtensions));
        }

        if (hit.Count == 0) hit.Add("match-any");
        return null;
    }

    private static bool Contains(string haystack, string needle) =>
        haystack.Contains(needle.Trim(), StringComparison.OrdinalIgnoreCase);
}
