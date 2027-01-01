using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Todo;

namespace Coax.Desktop.Services.Agent;

/// <summary>
/// <c>todo.get</c> / <c>todo.complete</c> 的命令面核心（与 MCP 的 <c>todo_get</c> / <c>todo_complete</c> 同源）：
/// 读详情按 <see cref="TodoPolicy"/> 上限截断正文；完成判定只认宿主执行的机器检查项，
/// Super 没有「进行中的会话」身份，不能凭自述标完成。
/// </summary>
internal static class AgentTodoDetail
{
    public const int EventLimit = 40;

    /// <summary>单条详情：正文 / 验收 / 检查项 / 证据 / 交接 / 最近事件。</summary>
    public static AgentOutcome Get(TodoStore store, string id, int maxBodyBytes)
    {
        if (store.Get(id) is not { } item)
            return AgentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);

        var json = TodoStore.ToJson(item);
        json["title"] = item.EffectiveTitle;
        var (body, truncated) = Truncate(item.Body, maxBodyBytes);
        json["body"] = body;
        json["truncated"] = truncated;
        json["recentEvents"] = new JsonArray([.. store.RecentEventsFor(id, EventLimit)
            .Select(record => (JsonNode?)new JsonObject
            {
                ["ts"] = record.At.ToString("O"),
                ["kind"] = record.Kind,
                ["actor"] = record.Actor,
                ["data"] = record.Data,
            })]);
        return AgentOutcome.Ok(json);
    }

    /// <summary>
    /// Agent 的完成确认（<c>todo.complete</c>）：复用 <see cref="TodoEvidenceVerifier"/>。
    /// 待验证条目（<see cref="TodoStatus.Review"/>）按条目自带的机器检查项优先、否则复核执行会话提交的证据；
    /// 非待验证条目只执行机器检查项。通过则落 Done 并记录验证者 / 依据；不通过退回待处理并累计失败次数。
    /// </summary>
    public static async Task<AgentOutcome> CompleteAsync(TodoStore store, string workspacePath, string id,
        string? summary, Func<TodoSettings> settings, Action<string>? log, CancellationToken ct = default,
        Func<string, string, string, CancellationToken, Task<CoaxCommandResult>>? approveExecution = null)
    {
        if (store.Get(id) is not { } item)
            return AgentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);
        if (item.Status == TodoStatus.Done)
            return AgentOutcome.Ok(new JsonObject
            {
                ["id"] = id,
                ["status"] = "done",
                ["alreadyDone"] = true,
            });
        var reviewing = item.Status == TodoStatus.Review;
        if (item.Checks.Count == 0 && !reviewing)
            return AgentOutcome.Fail("TODO_NO_EVIDENCE",
                "该 TODO 没有机器检查项，也没有执行会话提交的完成申请：Coordinator 不能只凭自述标完成；" +
                "先用 todo.edit 补 checksJson，或让执行会话先 todo_complete 提交证据");

        var verifier = new TodoEvidenceVerifier(workspacePath, settings, log, approveExecution);
        var evidence = reviewing ? item.Evidence : [];
        var verification = await verifier.VerifyAsync(item, evidence, ct).ConfigureAwait(false);
        var checks = new JsonArray([.. verification.Checks.Select(check => (JsonNode?)new JsonObject
        {
            ["kind"] = check.Kind,
            ["target"] = check.Target,
            ["ok"] = check.Ok,
            ["detail"] = check.Detail,
        })]);
        if (verification.Permission is { } permissionError)
        {
            // R4：执行点授权未通过不是验证失败，不改状态 / 不累计失败数：TODO 停在原状态（Review 仍 Review）。
            log?.Invoke($"[todo] {item.ShortId} 验证命令未获授权（{permissionError}）：{verification.PermissionMessage}");
            return new AgentOutcome(new JsonObject
            {
                ["id"] = id,
                ["status"] = (store.Get(id)?.Status ?? item.Status).ToString().ToLowerInvariant(),
                ["checks"] = checks,
            }, permissionError, verification.PermissionMessage ?? "验证命令未获授权，未执行");
        }
        if (!verification.Passed)
        {
            var detail = verification.Failures.Count == 0
                ? "机器检查项未全部通过"
                : string.Join("\n", verification.Failures);
            if (reviewing)
            {
                // 驳回要走可继续处理的路径：计数落盘，达到上限才 Block，否则退回 Pending 并留下原因。
                var failures = store.NoteVerificationFailure(id, verification.Failures);
                if (failures >= Math.Max(1, settings().MaxVerificationFailures))
                    store.Block(id, "Coordinator verification failed " + failures + " times in a row", "agent");
                else
                    store.RejectReview(id, detail, "agent");
                log?.Invoke($"[todo] Coordinator 验证未通过 {item.ShortId}（{failures} 次）：{detail}");
            }
            return new AgentOutcome(
                new JsonObject
                {
                    ["id"] = id,
                    ["status"] = (store.Get(id)?.Status ?? item.Status).ToString().ToLowerInvariant(),
                    ["checks"] = checks,
                },
                "TODO_CHECK_FAILED", detail);
        }

        var cleanSummary = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
        var basis = verification.Checks.Count == 0
            ? (item.Checks.Count > 0 ? "checks passed" : "no machine checks")
            : $"{verification.Checks.Count} checks passed: " +
              string.Join("; ", verification.Checks.Select(c => c.Target));
        if (!store.Complete(id, evidence, null, cleanSummary, weakEvidence: verification.WeakEvidence,
                actor: "agent", reviewNote: basis))
            return new AgentOutcome(
                new JsonObject { ["id"] = id, ["checks"] = checks },
                "TODO_WRITE_FAILED", "完成状态落盘失败（队列可能被隔离或锁超时）");
        log?.Invoke($"[todo] {item.ShortId} 由 Coordinator 验证通过（checks={verification.Checks.Count}）");

        return AgentOutcome.Ok(new JsonObject
        {
            ["id"] = id,
            ["status"] = "done",
            ["verifiedBy"] = "agent",
            ["weakEvidence"] = verification.WeakEvidence,
            ["checks"] = checks,
        });
    }

    /// <summary>按 UTF-8 字节上限截断，返回是否截断（不拆码点）。</summary>
    internal static (string Text, bool Truncated) Truncate(string text, int maxBytes)
    {
        if (maxBytes <= 0 || Encoding.UTF8.GetByteCount(text) <= maxBytes) return (text, false);
        var used = 0;
        var take = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > maxBytes) break;
            used += rune.Utf8SequenceLength;
            take += rune.Utf16SequenceLength;
        }
        return (text[..take], true);
    }
}
