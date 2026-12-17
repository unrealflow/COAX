using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Todo;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// <c>todo.get</c> / <c>todo.complete</c> 的命令面核心（与 MCP 的 <c>todo_get</c> / <c>todo_complete</c> 同源）：
/// 读详情按 <see cref="TodoPolicy"/> 上限截断正文；完成判定只认宿主执行的机器检查项，
/// Super 没有「进行中的会话」身份，不能凭自述标完成。
/// </summary>
internal static class SuperagentTodoDetail
{
    public const int EventLimit = 40;

    /// <summary>单条详情：正文 / 验收 / 检查项 / 证据 / 交接 / 最近事件。</summary>
    public static SuperagentOutcome Get(TodoStore store, string id, int maxBodyBytes)
    {
        if (store.Get(id) is not { } item)
            return SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);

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
        return SuperagentOutcome.Ok(json);
    }

    /// <summary>
    /// 复用宿主的完成校验（<see cref="TodoEvidenceVerifier"/>）：只执行条目自带的机器检查项。
    /// 全部通过才转 Done；没有检查项或任一失败都返回明确错误码，状态保持不变。
    /// </summary>
    public static async Task<SuperagentOutcome> CompleteAsync(TodoStore store, string workspacePath, string id,
        string? summary, Func<TodoSettings> settings, Action<string>? log, CancellationToken ct = default)
    {
        if (store.Get(id) is not { } item)
            return SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);
        if (item.Status == TodoStatus.Done)
            return SuperagentOutcome.Ok(new JsonObject
            {
                ["id"] = id,
                ["status"] = "done",
                ["alreadyDone"] = true,
            });
        if (item.Checks.Count == 0)
            return SuperagentOutcome.Fail("TODO_NO_EVIDENCE",
                "该 TODO 没有机器检查项：Super 不能只凭自述标完成；先用 todo.edit 补 checksJson，" +
                "或让执行会话在自己回合里 todo_complete 提交证据");

        var verifier = new TodoEvidenceVerifier(workspacePath, settings, log);
        var verification = await verifier.VerifyAsync(item, [], ct).ConfigureAwait(false);
        var checks = new JsonArray([.. verification.Checks.Select(check => (JsonNode?)new JsonObject
        {
            ["kind"] = check.Kind,
            ["target"] = check.Target,
            ["ok"] = check.Ok,
            ["detail"] = check.Detail,
        })]);
        if (!verification.Passed)
        {
            var detail = verification.Failures.Count == 0
                ? "机器检查项未全部通过"
                : string.Join("\n", verification.Failures);
            return new SuperagentOutcome(
                new JsonObject
                {
                    ["id"] = id,
                    ["status"] = item.Status.ToString().ToLowerInvariant(),
                    ["checks"] = checks,
                },
                "TODO_CHECK_FAILED", detail);
        }

        var cleanSummary = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
        if (!store.Complete(id, [], null, cleanSummary, weakEvidence: false, actor: "superagent"))
            return new SuperagentOutcome(
                new JsonObject { ["id"] = id, ["checks"] = checks },
                "TODO_WRITE_FAILED", "完成状态落盘失败（队列可能被隔离或锁超时）");
        log?.Invoke($"[todo] {item.ShortId} 由 Super agent 标记完成（checks={verification.Checks.Count}）");

        return SuperagentOutcome.Ok(new JsonObject
        {
            ["id"] = id,
            ["status"] = "done",
            ["weakEvidence"] = false,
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
