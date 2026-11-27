using System.Text.Json.Nodes;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>
/// 用户终端快照 / 命令历史的读侧（设计文档 §8.1、§8.3）：只接受「某个工作区的
/// <see cref="WorkspaceState"/>」+ 可选 tabId，绝不回落到窗口当前工作区的终端。
/// 必须在 UI 线程调用（<see cref="WorkspaceRuntime"/> 负责封送）。
/// </summary>
public static class TerminalSnapshots
{
    /// <summary>单次快照上限（比会话流的 400 000 更保守，避免一次读屏把上下文顶满）。</summary>
    public const int MaxChars = 20_000;

    public static JsonObject Capture(WorkspaceState state, string? tabId, int maxLines, bool includeScrollback)
    {
        var row = Resolve(state, tabId, out var error);
        if (row is null) return error!;
        var text = row.Terminal.SnapshotText(includeScrollback, maxLines, MaxChars);
        var running = row.Terminal.Running;
        return new JsonObject
        {
            ["tabId"] = row.Id,
            ["title"] = row.Title,
            ["cwd"] = row.Terminal.Cwd,
            ["cols"] = text.Cols,
            ["rows"] = text.Rows,
            ["state"] = running ? "running" : "exited",
            // §8.1：宿主不运行时返回空文本。残留屏幕是「上一次」的内容，交给 agent 会被当成当前状态。
            ["text"] = running ? text.Text : "",
            ["truncated"] = running && text.Truncated,
        };
    }

    public static JsonObject History(WorkspaceState state, string? tabId, int maxCommands)
    {
        var row = Resolve(state, tabId, out var error);
        if (row is null) return error!;
        var commands = new JsonArray();
        var truncated = false;
        if (row.Terminal.ShellIntegrationEnabled)
        {
            var records = row.Terminal.History(maxCommands);
            foreach (var record in records)
            {
                commands.AddNode((JsonNode)new JsonObject
                {
                    ["command"] = record.Command,
                    ["exitCode"] = record.ExitCode,
                    ["output"] = record.Output,
                    ["truncated"] = record.Truncated,
                });
                if (record.Truncated) truncated = true;
            }
        }
        return new JsonObject
        {
            ["tabId"] = row.Id,
            ["title"] = row.Title,
            ["enabled"] = row.Terminal.ShellIntegrationEnabled,
            ["commands"] = commands,
            ["truncated"] = truncated,
        };
    }

    /// <summary>
    /// R8 终端上下文：当前选中文本、最近一条命令（含退出码与末尾输出）、当前工作目录。
    /// 与快照共用同一个页签解析与开关（<c>terminal.snapshot</c>）；命令历史关闭时
    /// <c>lastCommand</c> 为空并给出 <c>historyEnabled=false</c>。
    /// </summary>
    public static JsonObject Context(WorkspaceState state, string? tabId)
    {
        var row = Resolve(state, tabId, out var error);
        if (row is null) return error!;
        var selection = row.Terminal.SelectedText;
        if (selection.Length > MaxChars) selection = selection[..MaxChars];
        var record = row.Terminal.ShellIntegrationEnabled ? row.Terminal.History(1).FirstOrDefault() : null;
        var output = record?.Output ?? "";
        var outputTruncated = record?.Truncated ?? false;
        if (output.Length > 4000)
        {
            output = output[^4000..];
            outputTruncated = true;
        }
        return new JsonObject
        {
            ["tabId"] = row.Id,
            ["title"] = row.Title,
            ["cwd"] = row.Terminal.WorkingDirectory,
            ["running"] = row.Terminal.Running,
            ["selection"] = row.Terminal.Running ? selection : "",
            ["historyEnabled"] = row.Terminal.ShellIntegrationEnabled,
            ["lastCommand"] = record?.Command,
            ["exitCode"] = record?.ExitCode,
            ["lastOutput"] = output,
            ["lastOutputTruncated"] = outputTruncated,
        };
    }

    /// <summary>
    /// 缺省只读该工作区的活动页签；指定 tabId 时只在该工作区的终端集合里找。
    /// 没有页签返回 <c>NO_TERMINAL</c>（不拿工作区后备终端冒充），未知 id 返回 <c>NOT_FOUND</c>。
    /// </summary>
    private static TerminalTabRow? Resolve(WorkspaceState state, string? tabId, out JsonObject? error)
    {
        error = null;
        if (state.Terminals.Count == 0)
        {
            error = Error("当前工作区没有打开的终端页签", "NO_TERMINAL");
            return null;
        }
        var id = string.IsNullOrWhiteSpace(tabId) ? state.ActiveTerminalId : tabId;
        var row = string.IsNullOrEmpty(id)
            ? null
            : state.Terminals.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (row is null)
        {
            error = string.IsNullOrWhiteSpace(tabId)
                ? Error("当前工作区没有活动终端页签", "NO_TERMINAL")
                : Error($"未知终端页签：{tabId}", "NOT_FOUND");
        }
        return row;
    }

    private static JsonObject Error(string message, string code) => new()
    {
        ["error"] = message,
        ["code"] = code,
    };
}
