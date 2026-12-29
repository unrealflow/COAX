using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Coax.Desktop.Services.Mail;

/// <summary>
/// 邮箱进程级宿主：唯一 <see cref="MailInboxService"/>（独立 home：<c>SharedConfig.Home</c>），
/// 把命中规则的任务接到既有自动化链路：
/// <list type="bullet">
/// <item><c>target.kind=super</c> → <see cref="AutomationService.SuperTurn"/>（Super 会话回合，忙时进延迟队列）。</item>
/// <item><c>target.kind=session</c> → 该工作区 <see cref="AutomationService.RunAgentPrompt"/>（在本工作区活动会话里跑回合）。</item>
/// </list>
/// 轮询在后台线程；派发只负责「启动」，会话回合的最终结果由 <see cref="MailInboxService.Record"/> 回写日志。
/// </summary>
internal static class MailInboxHost
{
    private const int DefaultPollSeconds = 60;
    private const int AgentTimeoutMs = 300_000;

    private static readonly object Gate = new();
    private static MailInboxService? _service;

    public static MailInboxService Service
    {
        get
        {
            lock (Gate) return _service ??= Create();
        }
    }

    /// <summary>启动后台轮询；<c>COAX_MAIL_DISABLE=1</c> 可整体关闭（探针 / 离线环境）。</summary>
    public static void Start()
    {
        if (Environment.GetEnvironmentVariable("COAX_MAIL_DISABLE") == "1") return;
        Service.Start(PollInterval());
    }

    /// <summary>连接测试（设置面板的「测试连接」）：只 CONNECT + AUTH + SELECT。</summary>
    public static Task<MailSendResult> TestAccountAsync(MailAccount account, CancellationToken ct) =>
        new MailKitTransport().TestAccountAsync(account, ct);

    /// <summary>发送一封测试信（SMTP 可选能力；未配置 smtpHost 时明确失败）。</summary>
    public static Task<MailSendResult> SendTestAsync(MailAccount account, CancellationToken ct) =>
        new MailKitTransport().SendAsync(account, account.Address,
            "[COAX] test message",
            "This is a test message sent by COAX to verify SMTP settings.\n" +
            "If you can read this, outgoing mail works.", ct);

    public static TimeSpan PollInterval()
    {
        var raw = Environment.GetEnvironmentVariable("COAX_MAIL_POLL_SECONDS");
        var seconds = int.TryParse(raw, out var value) ? Math.Clamp(value, 15, 3600) : DefaultPollSeconds;
        return TimeSpan.FromSeconds(seconds);
    }

    private static MailInboxService Create() =>
        new(SharedConfig.Home, new MailKitTransport(), DispatchAsync,
            log: line => Debug.WriteLine(line));

    private static async Task<MailDispatchResult> DispatchAsync(MailDispatchRequest request, CancellationToken ct)
    {
        var rule = request.Rule;
        var jobId = "mail-" + rule.Id + "-" + ShortId(request.Mail.MessageId);
        var workspace = rule.Target.Kind == MailTarget.Super ? "@super" : rule.Target.Workspace;
        var job = new CronJob(
            Id: jobId,
            Cron: "",
            Prompt: request.Prompt,
            Enabled: true,
            NextRun: null,
            LastRun: null,
            Workspace: workspace,
            Name: "Mail · " + rule.Name,
            Trigger: "mail");

        if (rule.Target.Kind == MailTarget.Super)
        {
            var dispatch = AutomationService.SuperTurn;
            if (dispatch is null) return MailDispatchResult.Fail("Super agent dispatch channel is not ready");
            CronSuperDispatch outcome;
            try
            {
                outcome = await dispatch(job, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return MailDispatchResult.Fail(ex.GetType().Name + ": " + ex.Message);
            }
            return outcome.Outcome switch
            {
                CronSuperOutcome.Sent => MailDispatchResult.Sent("super"),
                CronSuperOutcome.Queued => MailDispatchResult.Sent("super (queued until idle)"),
                _ => MailDispatchResult.Fail(outcome.Reason ?? "Super agent is not available"),
            };
        }

        var automation = AutomationService.FindByWorkspace(rule.Target.Workspace);
        if (automation?.RunAgentPrompt is not { } runner)
            return MailDispatchResult.Fail("workspace session channel is not ready: " + rule.Target.Workspace);

        // 回合可能跑几分钟：这里只负责启动，结果回写日志，避免阻塞其他账户的收信。
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await runner(
                    new CronAgentRequest(jobId, rule.Target.Workspace, request.Prompt, request.MailFilePath,
                        AgentTimeoutMs),
                    CancellationToken.None).ConfigureAwait(false);
                Service.Record(result.Ok ? "dispatch" : "error", request.Account.Id, request.Mail.MessageId,
                    rule.Id, result.Ok
                        ? "workspace turn finished" + (string.IsNullOrWhiteSpace(result.FinalText) ? "" : " (" + Clip(result.FinalText) + ")")
                        : "workspace turn failed: " + (result.Error ?? "unknown"));
            }
            catch (Exception ex)
            {
                Service.Record("error", request.Account.Id, request.Mail.MessageId, rule.Id,
                    "workspace turn threw: " + ex.GetType().Name + ": " + ex.Message);
            }
        });
        return MailDispatchResult.Sent("workspace:" + rule.Target.Workspace);
    }

    private static string ShortId(string messageId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(messageId ?? ""));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    private static string Clip(string text)
    {
        var line = MailText.OneLine(text);
        return line.Length <= 120 ? line : line[..120] + "…";
    }
}
