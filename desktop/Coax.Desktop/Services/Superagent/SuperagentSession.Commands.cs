using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super agent 的斜杠命令面（/compact、/new、/history、/stop、/help）：目录与执行都在会话这一侧，
/// 与 ACP 的 <c>available_commands_update</c> 同一契约——命令由 agent 发布、客户端照原样展示；
/// 窗口只负责把选中的命令转进来，并订阅需要浮层的动作（/history）。
/// </summary>
public sealed partial class SuperagentSession
{
    /// <summary>命令目录（输入栏面板的数据源，窗口投影进本会话的命令表）。</summary>
    public IReadOnlyList<SuperagentCommand> AvailableCommands => SuperagentCommands.All;

    /// <summary>/history 打开归档浮层：会话只发请求，浮层归窗口。</summary>
    public event Action? ShowHistoryRequested;

    /// <summary>
    /// 执行一条斜杠命令：在本机完成，文本不进入模型 prompt；失败时在会话流落一条可读原因，不静默吞掉。
    /// </summary>
    public async Task<SuperagentOutcome> ExecuteCommandAsync(string name, CancellationToken ct = default)
    {
        var command = SuperagentCommands.Match("/" + (name ?? "").Trim().TrimStart('/'));
        if (command is null)
            return SuperagentOutcome.Fail("UNKNOWN_COMMAND", "unknown Super agent command: /" + name);

        SuperagentOutcome outcome;
        try
        {
            outcome = command switch
            {
                SuperagentCommands.Compact => await CompactCommandAsync(ct).ConfigureAwait(true),
                SuperagentCommands.New => await NewConversationCommandAsync().ConfigureAwait(true),
                SuperagentCommands.History => HistoryCommand(),
                SuperagentCommands.Stop => StopCommand(),
                SuperagentCommands.Help => await HelpCommandAsync().ConfigureAwait(true),
                _ => SuperagentOutcome.Fail("UNKNOWN_COMMAND", "unknown Super agent command: /" + command),
            };
        }
        catch (Exception ex)
        {
            // 命令层保证有可读结果：异常不外泄成调用方的静默失败。
            outcome = SuperagentOutcome.Fail("COMMAND_FAILED", ex.GetType().Name + ": " + ex.Message);
        }
        if (outcome.Error is { } error)
            await NoticeAsync($"/{command} did not run: {outcome.Message ?? error}").ConfigureAwait(true);
        return outcome;
    }

    /// <summary>手动压缩：与自动压缩共用同一条 <c>CompactAsync(manual: true)</c> 与 <c>_compacting</c> 互斥。</summary>
    private async Task<SuperagentOutcome> CompactCommandAsync(CancellationToken ct)
    {
        if (!_configured)
            return SuperagentOutcome.Fail(_hostMissing ? "SUPERAGENT_HOST_MISSING" : "SUPERAGENT_MODEL_MISSING",
                _hostMissing
                    ? "the Super agent process is missing; rebuild with build.ps1"
                    : "no model is configured for the Super agent");
        var statusBefore = _runtime.StatusText;
        await _ui.InvokeAsync(() => _runtime.StatusText = "Super agent · Compacting context…").ConfigureAwait(true);
        var outcome = await CompactContextAsync(ct).ConfigureAwait(true);
        if (outcome.Error is { } error)
        {
            await _ui.InvokeAsync(() => _runtime.StatusText = statusBefore).ConfigureAwait(true);
            return error switch
            {
                "SESSION_BUSY" => SuperagentOutcome.Fail(error,
                    "a turn is running; stop it or wait for the turn to end"),
                "COMPACTION_IN_PROGRESS" => SuperagentOutcome.Fail(error,
                    "another compaction is already running"),
                _ => outcome,
            };
        }
        var data = outcome.Data as JsonObject;
        var before = JsonNumber(data, "tokensBefore");
        var after = JsonNumber(data, "tokensAfter");
        await NoticeAsync($"Context compacted: {before:n0} → {after:n0} tokens").ConfigureAwait(true);
        return outcome;
    }

    /// <summary>压缩结果里的计数：JsonValue 的实际类型是 Int32 / Int64 不定，按能读到的宽度取。</summary>
    private static long JsonNumber(JsonObject? data, string key)
    {
        if (data?[key] is not JsonValue value) return 0;
        if (value.TryGetValue<long>(out var wide)) return wide;
        return value.TryGetValue<int>(out var narrow) ? narrow : 0;
    }

    /// <summary>/new：当前对话先归档再清空；在途回合按既有 10 s 等待逻辑处理。</summary>
    private async Task<SuperagentOutcome> NewConversationCommandAsync()
    {
        if (!await StartNewConversationAsync().ConfigureAwait(true))
            return SuperagentOutcome.Fail("SESSION_BUSY",
                "the turn did not stop within 10 s; stop it and try /new again");
        return SuperagentOutcome.Ok(new JsonObject { ["conversation"] = "new" });
    }

    /// <summary>/history：归档目录非空才打开浮层；空列表给出可读原因。</summary>
    private SuperagentOutcome HistoryCommand()
    {
        if (_store.ListConversations().Count == 0)
            return SuperagentOutcome.Fail("NO_HISTORY", "no archived conversations yet");
        ShowHistoryRequested?.Invoke();
        return SuperagentOutcome.Ok(new JsonObject { ["historyOpened"] = true });
    }

    /// <summary>/stop：只取消在途回合；没有回合时明确返回，而不是假装已停止。</summary>
    private SuperagentOutcome StopCommand()
    {
        if (!Busy) return SuperagentOutcome.Fail("NO_TURN", "no turn is running");
        Cancel();
        return SuperagentOutcome.Ok(new JsonObject { ["stopped"] = true });
    }

    /// <summary>/help：命令清单落在会话流里（与其它系统行同一渲染路径），并说明命令不发模型。</summary>
    private async Task<SuperagentOutcome> HelpCommandAsync()
    {
        var text = new StringBuilder("Super agent commands (run locally, never sent to the model):");
        foreach (var command in SuperagentCommands.All)
            text.Append('\n').Append('/').Append(command.Name).Append(" — ").Append(command.Description);
        await NoticeAsync(text.ToString()).ConfigureAwait(true);
        return SuperagentOutcome.Ok(new JsonObject { ["commands"] = SuperagentCommands.All.Count });
    }

    private Task NoticeAsync(string text) =>
        _ui.InvokeAsync(() => _runtime.Rows.Add(new SystemRow(text)));
}
