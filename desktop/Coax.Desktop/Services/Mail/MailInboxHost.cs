using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Mail;

/// <summary>
/// 邮箱派发消费者：邮箱读写与轮询都在独立的 Coax.MailService 进程里，桌面端只从
/// <c>mail_events_next</c> 取派发事件，接到既有自动化链路，然后 <c>mail_event_ack</c>。
/// <list type="bullet">
/// <item><c>targetKind=super</c> → <see cref="AutomationService.SuperTurn"/>（Super 会话回合，忙时进延迟队列）。</item>
/// <item><c>targetKind=session</c> → 该工作区 <see cref="AutomationService.RunAgentPrompt"/>（在本工作区活动会话里跑回合）。</item>
/// <item><c>targetKind=todo</c> → <see cref="TodoDispatch"/> 写入该工作区 TODO，由自动驾驶起独立会话。</item>
/// </list>
/// 服务进程不存在时循环只等不抛：邮箱整页显示不可用，不在本进程内起收信服务。
/// </summary>
internal static class MailInboxHost
{
    private const int AgentTimeoutMs = 300_000;
    private const int EventWaitMs = 25_000;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private static readonly object Gate = new();
    private static CancellationTokenSource? _cts;

    /// <summary>
    /// <c>targetKind=todo</c> 的落点（窗口注入）：写入工作区 TODO 队列。
    /// 返回 <see cref="MailTodoDispatchResult.Retry"/>=true 时事件不 ack，等下一轮重试。
    /// </summary>
    public static Func<MailTodoRequest, CancellationToken, Task<MailTodoDispatchResult>>? TodoDispatch { get; set; }

    /// <summary>启动事件消费循环；<c>COAX_MAIL_DISABLE=1</c> 可整体关闭（探针 / 离线环境）。</summary>
    public static void Start()
    {
        if (Environment.GetEnvironmentVariable("COAX_MAIL_DISABLE") == "1") return;
        lock (Gate)
        {
            if (_cts is not null) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => ConsumeAsync(ct), CancellationToken.None);
        }
    }

    /// <summary>停止消费循环（应用退出 / 探针收尾）。</summary>
    public static void Stop()
    {
        lock (Gate)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }
    }

    private static async Task ConsumeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            CoaxCommandResult result;
            try
            {
                result = await MailServiceClient.Shared.CallAsync("mail_events_next",
                    new JsonObject { ["waitMs"] = EventWaitMs }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("mail events: " + ex.GetType().Name + ": " + ex.Message);
                if (!await DelayAsync(RetryDelay, ct).ConfigureAwait(false)) return;
                continue;
            }

            if (!result.Ok)
            {
                // 服务未构建 / 未启动：等它可用，不做进程内回退。
                if (!await DelayAsync(RetryDelay, ct).ConfigureAwait(false)) return;
                continue;
            }

            if (result.Data?["events"] is not JsonArray events || events.Count == 0) continue;

            var stalled = false;
            foreach (var node in events)
            {
                if (ct.IsCancellationRequested) return;
                if (node is not JsonObject entry) continue;
                var id = entry["id"]?.GetValue<string>() ?? "";
                if (id.Length == 0) continue;

                bool handled;
                try
                {
                    handled = await DispatchAsync(entry, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("mail dispatch: " + ex.GetType().Name + ": " + ex.Message);
                    handled = true;
                }

                if (!handled)
                {
                    // 派发通道还没就绪（开机竞态）：不 ack，等下一轮重试；其余事件照常消费。
                    stalled = true;
                    continue;
                }

                await MailServiceClient.Shared.CallAsync("mail_event_ack",
                    new JsonObject { ["id"] = id }, CancellationToken.None).ConfigureAwait(false);
            }

            if (stalled && !await DelayAsync(RetryDelay, ct).ConfigureAwait(false)) return;
        }
    }

    private static async Task<bool> DispatchAsync(JsonObject entry, CancellationToken ct)
    {
        var ruleId = entry["ruleId"]?.GetValue<string>() ?? "";
        var ruleName = entry["ruleName"]?.GetValue<string>() ?? ruleId;
        var accountId = entry["accountId"]?.GetValue<string>() ?? "";
        var messageId = entry["messageId"]?.GetValue<string>() ?? "";
        var subject = entry["subject"]?.GetValue<string>() ?? "";
        var from = entry["from"]?.GetValue<string>() ?? "";
        var prompt = entry["prompt"]?.GetValue<string>() ?? "";
        var targetKind = entry["targetKind"]?.GetValue<string>() ?? MailTarget.Super;
        var targetWorkspace = entry["targetWorkspace"]?.GetValue<string>() ?? "";
        var isSuper = string.Equals(targetKind, MailTarget.Super, StringComparison.OrdinalIgnoreCase);
        var isTodo = string.Equals(targetKind, MailTarget.Todo, StringComparison.OrdinalIgnoreCase);
        var workspace = isSuper ? "@super" : targetWorkspace;

        if (isTodo)
        {
            var todo = TodoDispatch;
            if (todo is null) return false;
            MailTodoDispatchResult outcome;
            try
            {
                outcome = await todo(
                    new MailTodoRequest(accountId, ruleId, ruleName, targetWorkspace, subject, from, messageId,
                        prompt), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("mail todo dispatch: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            if (outcome.Ok) return true;
            Debug.WriteLine("mail todo dispatch failed: " + (outcome.Error ?? "unknown"));
            // 永久错误（工作区不存在等）已记桌面日志，确认掉避免堵住后续邮件；瞬时错误留给下一轮。
            return !outcome.Retry;
        }

        var jobId = "mail-" + ruleId + "-" + ShortId(messageId);
        var job = new CronJob(
            Id: jobId,
            Cron: "",
            Prompt: prompt,
            Enabled: true,
            NextRun: null,
            LastRun: null,
            Workspace: workspace,
            Name: "Mail · " + ruleName,
            Trigger: "mail");

        if (isSuper)
        {
            var dispatch = AutomationService.SuperTurn;
            if (dispatch is null) return false;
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
                Debug.WriteLine("mail super dispatch: " + ex.GetType().Name + ": " + ex.Message);
                return true;
            }
            return outcome.Outcome != CronSuperOutcome.Unavailable;
        }

        var automation = AutomationService.FindByWorkspace(targetWorkspace);
        if (automation?.RunAgentPrompt is not { } runner) return false;

        // 回合可能跑几分钟：只负责启动，失败写调试日志，不阻塞其他事件。
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await runner(
                    new CronAgentRequest(jobId, targetWorkspace, prompt, entry["mailFilePath"]?.GetValue<string>() ?? "",
                        AgentTimeoutMs),
                    CancellationToken.None).ConfigureAwait(false);
                Debug.WriteLine(result.Ok
                    ? "mail workspace turn finished: " + Clip(result.FinalText ?? "")
                    : "mail workspace turn failed: " + (result.Error ?? "unknown"));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("mail workspace turn threw: " + ex.GetType().Name + ": " + ex.Message);
            }
        });
        return true;
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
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

/// <summary><c>targetKind=todo</c> 的派发入参：提示词已含引用正文与隔离副本路径。</summary>
internal sealed record MailTodoRequest(
    string AccountId,
    string RuleId,
    string RuleName,
    string Workspace,
    string Subject,
    string From,
    string MessageId,
    string Prompt);

/// <summary>写入 TODO 的结果；<see cref="Retry"/> 为 false 表示永久错误，事件确认后不再重投。</summary>
internal sealed record MailTodoDispatchResult(bool Ok, string? TodoId, string? Error, bool Retry)
{
    public static MailTodoDispatchResult Created(string todoId) => new(true, todoId, null, false);
    public static MailTodoDispatchResult Fail(string error) => new(false, null, error, true);
    public static MailTodoDispatchResult Drop(string error) => new(false, null, error, false);
}
