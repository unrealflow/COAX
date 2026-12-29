using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Mail;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 邮箱核心（不触网）：规则求值顺序 / 跳过原因、JSONC 账户与规则解析、去重与限流、
/// 提示词隔离、收信编排与队列策略、config.read 脱敏。
/// </summary>
public sealed class MailCoreTests
{
    private static string NewHome()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-mail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string home)
    {
        try { Directory.Delete(home, true); }
        catch (IOException) { /* 句柄未释放时留给系统临时目录 */ }
        catch (UnauthorizedAccessException) { /* 同上 */ }
    }

    private static MailAccount Account(string id = "work") => new(
        id, "Work", "me@example.com", "imap.example.com", 993, "ssl", "password",
        "me@example.com", "app-password-1234", "", "INBOX", true);

    private static MailEnvelope Mail(
        long uid = 10,
        string messageId = "<m1@example.com>",
        string from = "Billing <billing@vendor.example>",
        string subject = "Invoice 42 due",
        string body = "Amount: 100 USD\nDue date: tomorrow",
        string folder = "INBOX",
        IReadOnlyList<MailAttachment>? attachments = null) =>
        new("work", folder, uid, messageId, from, "billing@vendor.example", "me@example.com",
            subject, new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.FromHours(8)),
            body, "", attachments ?? [], body.Length);

    private static MailRule Rule(
        string id,
        int order = 100,
        bool enabled = true,
        MailMatch? match = null,
        string extract = "text",
        string policy = MailRule.PolicyAuto,
        bool stopOnFirst = true,
        int maxPerHour = 0,
        string target = MailTarget.Super,
        string? prompt = null) =>
        new(id, id, enabled, order, match ?? MailMatch.Empty, extract, prompt ?? "do {{rule}} for {{subject}}",
            new MailTarget(target, target is MailTarget.Session or MailTarget.Todo ? "D:\\SDK\\COAX" : "", ""),
            policy, stopOnFirst, maxPerHour);

    // ───────────────────────── 规则求值 ─────────────────────────

    [Fact]
    public void Evaluate_OrdersByOrderThenId_AndStopsOnFirst()
    {
        var rules = new[]
        {
            Rule("b", order: 20),
            Rule("c", order: 10),
            Rule("a", order: 20),
        };
        var decision = MailRuleEvaluator.Evaluate(rules, Mail());
        Assert.True(decision.Hit);
        Assert.Equal("c", decision.Matches[0].Rule.Id);
        Assert.Single(decision.Matches);
    }

    [Fact]
    public void Evaluate_MatchesEveryRuleWhenStopOnFirstFalse()
    {
        var rules = new[]
        {
            Rule("one", order: 1, stopOnFirst: false),
            Rule("two", order: 2, stopOnFirst: true),
        };
        var decision = MailRuleEvaluator.Evaluate(rules, Mail());
        Assert.Equal(new[] { "one", "two" }, decision.Matches.Select(m => m.Rule.Id));
    }

    [Fact]
    public void Evaluate_ReportsSkipReasons()
    {
        var match = new MailMatch("payroll@", "", "", ["amount"], false, [], "");
        var decision = MailRuleEvaluator.Evaluate([Rule("bad", match: match)], Mail());
        Assert.False(decision.Hit);
        Assert.Equal("from-mismatch", Assert.Single(decision.Skips).Reason);
    }

    [Fact]
    public void Evaluate_AttachmentAndFolderConditions()
    {
        var match = new MailMatch("", "", "", [], true, [".pdf"], "Archive");
        Assert.False(MailRuleEvaluator.Evaluate([Rule("r", match: match)], Mail()).Hit);
        var inFolder = Mail(folder: "Archive", attachments: [new MailAttachment("invoice.PDF", "application/pdf", 10)]);
        var decision = MailRuleEvaluator.Evaluate([Rule("r", match: match)], inFolder);
        Assert.True(decision.Hit);
    }

    [Fact]
    public void Evaluate_DisabledRuleIsIgnored_AndInvalidRegexIsSkipped()
    {
        var disabled = Rule("off", enabled: false);
        var invalid = Rule("bad", match: new MailMatch("", "", "(", [], false, [], ""));
        var decision = MailRuleEvaluator.Evaluate([disabled, invalid], Mail());
        Assert.False(decision.Hit);
        Assert.Equal("invalid-subject-regex", Assert.Single(decision.Skips).Reason);
    }

    // ───────────────────────── 去重 / 限流 ─────────────────────────

    [Fact]
    public void Throttle_DedupesMessageIdWithinAccount()
    {
        var now = DateTimeOffset.Parse("2026-12-28T10:00:00+08:00");
        var throttle = new MailThrottle(() => now);
        Assert.Equal(MailAdmission.Accepted, throttle.Admit("work", "<m1>", 10));
        Assert.Equal(MailAdmission.Duplicate, throttle.Admit("work", "<m1>", 10));
        Assert.Equal(MailAdmission.Accepted, throttle.Admit("other", "<m1>", 10));
    }

    [Fact]
    public void Throttle_RateLimitsPerMinute_AndRecoversAfterWindow()
    {
        var now = DateTimeOffset.Parse("2026-12-28T10:00:00+08:00");
        var throttle = new MailThrottle(() => now);
        Assert.Equal(MailAdmission.Accepted, throttle.Admit("work", "<1>", 2));
        Assert.Equal(MailAdmission.Accepted, throttle.Admit("work", "<2>", 2));
        Assert.Equal(MailAdmission.RateLimited, throttle.Admit("work", "<3>", 2));
        now = now.AddSeconds(61);
        Assert.Equal(MailAdmission.Accepted, throttle.Admit("work", "<3>", 2));
    }

    [Fact]
    public void Throttle_RuleHourlyLimit()
    {
        var now = DateTimeOffset.Parse("2026-12-28T10:00:00+08:00");
        var throttle = new MailThrottle(() => now);
        Assert.True(throttle.AllowRule("r", 1));
        Assert.False(throttle.AllowRule("r", 1));
        now = now.AddHours(1).AddSeconds(1);
        Assert.True(throttle.AllowRule("r", 1));
        Assert.True(throttle.AllowRule("unlimited", 0));
    }

    [Fact]
    public void Throttle_StateRoundTripKeepsDedupe()
    {
        var now = DateTimeOffset.Parse("2026-12-28T10:00:00+08:00");
        var first = new MailThrottle(() => now);
        first.Admit("work", "<m1>", 0);
        var state = new System.Text.Json.Nodes.JsonObject();
        first.WriteState(state);

        var second = new MailThrottle(() => now);
        second.LoadState(state);
        Assert.Equal(MailAdmission.Duplicate, second.Admit("work", "<m1>", 0));
    }

    // ───────────────────────── 配置解析 ─────────────────────────

    [Fact]
    public void Store_LoadsJsoncAccounts_AndRejectsMissingCredential()
    {
        var home = NewHome();
        try
        {
            File.WriteAllText(MailFiles.Config(home), """
                // 注释应被忽略
                {
                  "accounts": [
                    {
                      "id": "work", "name": "Work", "address": "me@example.com",
                      "imapHost": "imap.example.com", "imapPort": 993, "imapSecurity": "ssl",
                      "auth": "password", "username": "me@example.com",
                      "password": "app-password-1234",
                    },
                    { "id": "broken", "address": "bad", "imapHost": "h", "username": "u", "password": "p" },
                  ],
                }
                """);
            var config = MailStore.LoadAccounts(home);
            Assert.Single(config.Accounts);
            Assert.Equal("me@example.com", config.Accounts[0].Username);
            Assert.Contains("broken", config.Error);
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void Store_AccountRoundTrip_AndValidation()
    {
        var home = NewHome();
        try
        {
            MailStore.SaveAccounts(home, [Account()]);
            var loaded = MailStore.LoadAccounts(home).Accounts.Single();
            Assert.Equal("app-password-1234", loaded.Password);
            Assert.Null(MailStore.ValidateAccount(loaded));

            var oauth = loaded with { Auth = "oauth2", Password = "", Token = "" };
            Assert.Contains("token", MailStore.ValidateAccount(oauth)!);
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void Store_RulesRoundTrip_AndRejectInvalidRegex()
    {
        var home = NewHome();
        try
        {
            var rule = Rule("invoice", match: new MailMatch("billing@", "", "Invoice \\d+", ["due"], true, [".pdf"], "INBOX"));
            MailStore.SaveRules(home, [rule]);
            var loaded = MailStore.LoadRules(home);
            Assert.Null(loaded.Error);
            var rt = Assert.Single(loaded.Rules);
            Assert.Equal("Invoice \\d+", rt.Match.SubjectRegex);
            Assert.Equal(new[] { ".pdf" }, rt.Match.AttachmentExtensions);

            Assert.Contains("subjectRegex", MailStore.ValidateRule(rule with
            {
                Match = rule.Match with { SubjectRegex = "(" },
            })!);
            Assert.Contains("workspace", MailStore.ValidateRule(Rule("s", target: MailTarget.Session) with
            {
                Target = new MailTarget(MailTarget.Session, "", ""),
            })!);
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void Target_Todo_ParsesAndRequiresWorkspace()
    {
        var parsed = MailTarget.Parse(new JsonObject
        {
            ["kind"] = "todo",
            ["workspace"] = "D:\\SDK\\COAX",
        });
        Assert.Equal(MailTarget.Todo, parsed.Kind);
        Assert.Equal("D:\\SDK\\COAX", parsed.Workspace);

        Assert.Null(MailStore.ValidateRule(Rule("todo", target: MailTarget.Todo)));
        Assert.Contains("workspace", MailStore.ValidateRule(Rule("todo", target: MailTarget.Todo) with
        {
            Target = new MailTarget(MailTarget.Todo, "", ""),
        })!);
        Assert.Contains("sessionId", MailStore.ValidateRule(Rule("todo", target: MailTarget.Todo) with
        {
            Target = new MailTarget(MailTarget.Todo, "D:\\SDK\\COAX", "s1"),
        })!);
    }

    [Fact]
    public void TodoPlanner_StableIdAndClippedTitle()
    {
        var id = MailTodoPlanner.Id("account1", "<m1@example.com>", "aot-gate");
        Assert.Equal(id, MailTodoPlanner.Id("account1", "<m1@example.com>", "aot-gate"));
        Assert.NotEqual(id, MailTodoPlanner.Id("account1", "<m2@example.com>", "aot-gate"));
        Assert.StartsWith("todo-", id);
        Assert.Equal(13, id.Length);

        Assert.Equal("[Mail] Run failed: aot-gate", MailTodoPlanner.Title("Run failed: aot-gate", "rule"));
        Assert.Equal("[Mail] rule", MailTodoPlanner.Title("   ", "rule"));
        Assert.Equal(120, MailTodoPlanner.Title(new string('x', 200), "rule").Length);
    }

    [Fact]
    public void Prompt_ExpandsPlaceholders_AndQuotesUntrustedBody()
    {
        var rule = Rule("invoice", prompt: MailPrompt.DefaultTemplate);
        var prompt = MailPrompt.Compose(rule, Account(), Mail(), "/tmp/mail-1.txt");
        Assert.Contains("Subject: Invoice 42 due", prompt);
        Assert.Contains("/tmp/mail-1.txt", prompt);
        Assert.Contains("> [UNTRUSTED EMAIL CONTENT", prompt);
        Assert.Contains("> Amount: 100 USD", prompt);
        Assert.Contains("Message-Id: <m1@example.com>", prompt);
    }

    [Fact]
    public void Prompt_TruncatesHugeBody()
    {
        var body = new string('x', MailText.MaxPromptBodyChars + 100);
        var prompt = MailPrompt.Compose(Rule("r", prompt: MailPrompt.DefaultTemplate), Account(),
            Mail(body: body), "/tmp/m.txt");
        Assert.Contains("[body truncated", prompt);
        Assert.DoesNotContain(new string('x', MailText.MaxPromptBodyChars + 10), prompt);
    }

    [Fact]
    public void Html_ToText_DropsScriptAndTags()
    {
        var text = MailText.HtmlToText("<style>p{}</style><p>Hello <b>world</b></p><script>evil()</script>");
        Assert.Equal("Hello world", text);
    }

    // ───────────────────────── 收信编排 ─────────────────────────

    private sealed class FakeTransport : IMailTransport
    {
        public List<MailEnvelope> Messages { get; } = [];
        public string MaxUid { get; set; } = "0";
        public int Fetches { get; private set; }

        public Task<MailFetchResult> FetchAsync(MailFetchRequest request, CancellationToken ct)
        {
            Fetches++;
            if (string.IsNullOrWhiteSpace(request.Cursor))
                return Task.FromResult(new MailFetchResult(true, null, [], MaxUid));
            var cursor = uint.TryParse(request.Cursor, out var c) ? c : 0;
            var batch = Messages.Where(m => m.Uid > cursor).OrderBy(m => m.Uid).ToList();
            return Task.FromResult(new MailFetchResult(true, null, batch, MaxUid));
        }

        public Task<MailSendResult> SendAsync(MailAccount account, string to, string subject, string text,
            CancellationToken ct) => Task.FromResult(MailSendResult.Sent());
    }

    private static MailInboxService NewService(string home, FakeTransport transport,
        List<MailDispatchRequest> dispatched, Func<MailDispatchRequest, MailDispatchResult>? result = null)
    {
        return new MailInboxService(home, transport,
            (request, _) =>
            {
                dispatched.Add(request);
                return Task.FromResult(result?.Invoke(request) ?? MailDispatchResult.Sent("session-1"));
            });
    }

    [Fact]
    public async Task Service_FirstPollEstablishesBaseline_WithoutDispatchingHistory()
    {
        var home = NewHome();
        try
        {
            MailStore.SaveAccounts(home, [Account()]);
            MailStore.SaveRules(home, [Rule("any")]);
            var transport = new FakeTransport { MaxUid = "42" };
            transport.Messages.Add(Mail());
            var dispatched = new List<MailDispatchRequest>();
            await using var service = NewService(home, transport, dispatched);

            var result = await service.PollAsync(CancellationToken.None);
            Assert.True(result.Ok);
            Assert.Empty(dispatched);
            Assert.Contains(service.Recent(), e => e.Message.Contains("baseline"));
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public async Task Service_DispatchesMatchingMail_ThenDedupesOnReplay()
    {
        var home = NewHome();
        try
        {
            MailStore.SaveAccounts(home, [Account()]);
            MailStore.SaveRules(home, [Rule("invoice")]);
            var transport = new FakeTransport { MaxUid = "10" };
            transport.Messages.Add(Mail(uid: 10));
            var dispatched = new List<MailDispatchRequest>();
            await using var service = NewService(home, transport, dispatched);

            await service.PollAsync(CancellationToken.None); // 基线：UID 10 之前的邮件不派发
            transport.MaxUid = "11";
            transport.Messages.Add(Mail(uid: 11));
            var second = await service.PollAsync(CancellationToken.None);
            Assert.Equal(1, second.Fetched);
            Assert.Equal(1, second.Dispatched);
            Assert.Single(dispatched);
            Assert.Equal("invoice", dispatched[0].Mail.RuleId);
            Assert.True(File.Exists(dispatched[0].MailFilePath));

            service.ResetCursor("work");
            await service.PollAsync(CancellationToken.None); // 基线推进到 11
            transport.MaxUid = "12";
            transport.Messages.Add(Mail(uid: 12)); // 同一 Message-Id 再次投递
            var replay = await service.PollAsync(CancellationToken.None);
            Assert.Equal(1, replay.Skipped);
            Assert.Single(dispatched);
            Assert.Contains(service.Recent(), e => e.Message == "duplicate Message-Id");
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public async Task Service_NoRule_RecordsSkipOnly()
    {
        var home = NewHome();
        try
        {
            MailStore.SaveAccounts(home, [Account()]);
            MailStore.SaveRules(home, [Rule("payroll", match: new MailMatch("payroll@", "", "", [], false, [], ""))]);
            var transport = new FakeTransport { MaxUid = "10" };
            transport.Messages.Add(Mail(uid: 10));
            var dispatched = new List<MailDispatchRequest>();
            await using var service = NewService(home, transport, dispatched);

            await service.PollAsync(CancellationToken.None);
            transport.MaxUid = "11";
            transport.Messages.Add(Mail(uid: 11));
            var second = await service.PollAsync(CancellationToken.None);
            Assert.Empty(dispatched);
            Assert.Equal(1, second.Fetched);
            Assert.Equal(0, second.Matched);
            Assert.Contains(service.Recent(), e => e.Kind == "skip" && e.Message.StartsWith("no rule matched"));
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public async Task Service_QueuePolicy_OnlyQueuesUntilApproved()
    {
        var home = NewHome();
        try
        {
            MailStore.SaveAccounts(home, [Account()]);
            MailStore.SaveRules(home, [Rule("review", policy: MailRule.PolicyQueue)]);
            var transport = new FakeTransport { MaxUid = "10" };
            transport.Messages.Add(Mail(uid: 10));
            var dispatched = new List<MailDispatchRequest>();
            await using var service = NewService(home, transport, dispatched);

            await service.PollAsync(CancellationToken.None);
            transport.MaxUid = "11";
            transport.Messages.Add(Mail(uid: 11));
            var second = await service.PollAsync(CancellationToken.None);
            Assert.Equal(1, second.Queued);
            Assert.Empty(dispatched);
            var queued = Assert.Single(service.Queue());
            Assert.Equal("review", queued.RuleId);

            var approved = await service.ApproveAsync(queued.Id, CancellationToken.None);
            Assert.True(approved.Ok);
            Assert.Single(dispatched);
            Assert.Empty(service.Queue());
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public async Task Service_DispatchFailure_IsJournaledAndNotCountedAsRun()
    {
        var home = NewHome();
        try
        {
            MailStore.SaveAccounts(home, [Account()]);
            MailStore.SaveRules(home, [Rule("any")]);
            var transport = new FakeTransport { MaxUid = "10" };
            transport.Messages.Add(Mail(uid: 10));
            var dispatched = new List<MailDispatchRequest>();
            await using var service = NewService(home, transport, dispatched,
                _ => MailDispatchResult.Fail("super agent unavailable"));

            await service.PollAsync(CancellationToken.None);
            transport.MaxUid = "11";
            transport.Messages.Add(Mail(uid: 11));
            var second = await service.PollAsync(CancellationToken.None);
            Assert.Equal(0, second.Dispatched);
            Assert.Contains(service.Recent(), e => e.IsError && e.Message.Contains("super agent unavailable"));
        }
        finally { Cleanup(home); }
    }

    // ───────────────────────── config.read 脱敏 ─────────────────────────

    [Fact]
    public void ConfigRead_MailTargets_AreWhitelistedAndRedacted()
    {
        var home = NewHome();
        try
        {
            var account = Account();
            MailStore.SaveAccounts(home, [account]);
            File.WriteAllText(Path.Combine(home, "coax-mail.jsonc"), """
                { "accounts": [ { "id": "work", "password": "app-password-1234", "token": "oauth-secret-xyz" } ] }
                """);

            var outcome = SuperagentConfigRead.Read("mail", home, 64 * 1024);
            Assert.Null(outcome.Error);
            var content = outcome.Data!["content"]!.GetValue<string>();
            Assert.DoesNotContain("app-password-1234", content);
            Assert.DoesNotContain("oauth-secret-xyz", content);
            Assert.Contains("\"***\"", content);

            var rules = SuperagentConfigRead.Read("mail-rules", home, 64 * 1024);
            Assert.NotNull(rules.Error); // 文件不存在时明确报错，而不是回退到任意路径
        }
        finally { Cleanup(home); }
    }
}
