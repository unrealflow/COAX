using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 会话流「ACP 更新 → 行」的唯一投影实现。主 Chat、Worker 面板与子代理旁观都从这里取工具行：
/// 气泡名口径（MCP <c>Server Action</c> / terminal <c>Run: …</c> / agent 标题）、输入段、
/// 结果段（Diff / Output / 图片 / 引用站点）、读取行区间与预览都在此落地。
/// 面板层只保留自己的副作用（滚动追随、轨迹、写盘台账、Quick Open 索引），不再各自复制一套映射。
/// </summary>
internal static class TranscriptProjection
{
    /// <summary>工具名：ACP 首帧的 <c>title</c> 常常就是工具名。</summary>
    public static string ToolNameOf(GrokToolCall call) => call.ToolName ?? call.Title ?? "tool";

    /// <summary>terminal / execute 类工具：气泡名走 ChatACP execute 分支的命名口径。</summary>
    public static bool IsTerminalTool(GrokToolCall call)
    {
        var kind = call.Kind ?? "";
        var tool = call.ToolName ?? "";
        return kind.Contains("execute", StringComparison.OrdinalIgnoreCase)
               || kind.Contains("terminal", StringComparison.OrdinalIgnoreCase)
               || kind.Contains("shell", StringComparison.OrdinalIgnoreCase)
               || tool.Contains("terminal", StringComparison.OrdinalIgnoreCase)
               || tool.Contains("run_terminal", StringComparison.OrdinalIgnoreCase)
               || tool.Contains("shell", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>工具入参（rawInput / input）；没有对象时返回 null。</summary>
    public static JsonObject? ToolArgsOf(GrokToolCall call) =>
        Json.Obj(call.Raw["rawInput"]) ?? Json.Obj(call.Raw["input"]);

    public static string? ToolCommandOf(GrokToolCall call)
    {
        if (ToolArgsOf(call) is not { } args) return call.Title;
        return Json.StrOf(args, "command") ?? Json.StrOf(args, "cmd")
            ?? Json.StrOf(args, "script") ?? call.Title;
    }

    public static string? ToolDescriptionOf(GrokToolCall call, JsonObject? updateMeta) =>
        TerminalEntryNaming.DescriptionOfTool(ToolArgsOf(call), updateMeta);

    /// <summary>
    /// MCP 派发的被调工具名（<c>chatacp-tools__view_image</c>）：<c>use_tool</c> 的
    /// <c>rawInput.tool_name</c>。派发调用本身的 <c>title</c> 只有 <c>use_tool</c>，没有信息量。
    /// </summary>
    public static string? McpToolNameOf(GrokToolCall call)
    {
        var rawInput = Json.Obj(call.Raw["rawInput"]) ?? Json.Obj(call.Raw["input"]);
        return Json.StrOf(rawInput, "tool_name") ?? Json.StrOf(rawInput, "toolName");
    }

    /// <summary>工具气泡名：MCP 派发 → terminal 命名 → agent 标题。</summary>
    public static string ToolBubbleTitle(GrokToolCall call, JsonObject? updateMeta)
    {
        if (ToolClassContract.Classify(call.ToolName, call.Kind) == ToolVerb.McpCall)
        {
            return McpToolPresentation.TryDescribeCall(call)?.BaseTitle
                   ?? ToolClassContract.McpTitle(McpToolNameOf(call), call.Title);
        }
        if (IsTerminalTool(call))
        {
            return TerminalEntryNaming.EntryNameOf(
                ToolCommandOf(call), ToolDescriptionOf(call, updateMeta), call.Title, TerminalEntryNaming.DefaultVerb);
        }
        return call.Title ?? ToolNameOf(call);
    }

    /// <summary>
    /// 建一条工具行：与主会话完全同形（首段是截断后的输入 JSON，状态 / 类型 / 路径直接落到行上）。
    /// 调用方负责把行插进自己的集合、注册 <c>ToolRows</c> 并挂宿主回调。
    /// </summary>
    public static ToolRow CreateToolRow(GrokToolCall call, string callId, JsonObject? updateMeta = null)
    {
        var row = new ToolRow(callId, ToolNameOf(call), call.Kind ?? "other", ToolBubbleTitle(call, updateMeta));
        if (McpToolPresentation.TryDescribeCall(call) is { } mcp)
        {
            ApplyMcpCall(row, mcp);
        }
        else
        {
            row.Sections.Add(new ToolSection("Input", "input", CapBody(call.InputJson ?? "{}")));
        }
        if (call.Status is { Length: > 0 } status) row.Status = status;
        if (call.Path is { Length: > 0 } path) row.Path = path;
        return row;
    }

    /// <summary>
    /// MCP 调用展示：拆掉 <c>use_tool</c> 外壳，入参段只放 <c>tool_input</c> 并保留原始 JSON 视图；
    /// 标题与摘要合并为「服务 · 动作 · 参数 · 结果」，完成帧缺 rawInput 时不清空。
    /// </summary>
    private static void ApplyMcpCall(ToolRow row, McpCallDisplay mcp)
    {
        row.SetMcpCall(mcp.BaseTitle, mcp.ArgumentSummary, mcp.ServerName, mcp.ToolName, mcp.ActionArgument);
        if (!mcp.HasArguments) return;
        var body = CapBody(mcp.ArgumentsJson);
        var raw = mcp.RawInputJson.Length <= SessionRuntime.MaxToolBodyChars ? mcp.RawInputJson : null;
        if (row.FindSection("input") is { } existing)
        {
            existing.SetLabel("Arguments");
            existing.UpdateBody(body);
            existing.SetRawBody(raw);
            return;
        }
        var created = new ToolSection("Arguments", "input", body);
        created.SetRawBody(raw);
        row.Sections.Insert(0, created);
    }

    /// <summary>
    /// 把一条 <c>tool_call</c> / <c>tool_call_update</c> 原地并进已有行：状态、类型与标题按主会话口径重算。
    /// <paramref name="allowTitleFromUpdate"/> 对应主会话的回放例外（回放期的 result 更新不覆盖标题）。
    /// </summary>
    public static void ApplyToolCall(
        ToolRow row, GrokToolCall call, bool isUpdate, bool allowTitleFromUpdate, JsonObject? updateMeta)
    {
        if (call.Status is { Length: > 0 } status) row.Status = status;
        if (call.Kind is { Length: > 0 } kind) row.KindTag = kind;

        // MCP 行按拆包后的服务 / 动作 / 入参重算；结果帧不带 rawInput 时保留已有元数据，不回退成 MCP。
        // terminal 行始终按使用描述重算；其余行在 update 到达时才接受 agent 给的人类可读标题。
        if (row.Verb == ToolVerb.McpCall)
        {
            if (McpToolPresentation.TryDescribeCall(call) is { } mcp) ApplyMcpCall(row, mcp);
        }
        else if (call.Title is { Length: > 0 } title && isUpdate && allowTitleFromUpdate)
        {
            row.Title = title;
        }

        if (IsTerminalTool(call))
        {
            row.Title = TerminalEntryNaming.EntryNameOf(
                ToolCommandOf(call), ToolDescriptionOf(call, updateMeta), call.Title, TerminalEntryNaming.DefaultVerb);
        }
    }

    /// <summary>工具结果对「显示」的作用；返回读取类结果的行区间与写前基线（台账由调用方记账）。</summary>
    public readonly record struct ToolResultShape(bool IsSlice, string ReadBaseline, bool HasReadBaseline);

    /// <summary>
    /// 结果段：Diff → 输出全文 / 内联段 → 预览 → 图片段 → 读取行区间。
    /// <paramref name="absolutePath"/> 已由调用方按自己的基准目录解析；空串表示解析不出。
    /// </summary>
    public static ToolResultShape ApplyResult(
        ToolRow row, GrokToolResult result, bool isUpdate, string absolutePath)
    {
        if (row.Path.Length == 0 && absolutePath.Length > 0) row.Path = absolutePath;

        if (result.Diffs.Count > 0)
        {
            var body = DiffBodyOf(result.Diffs);
            if (row.DiffSection is { } existing) existing.UpdateBody(body);
            else
            {
                row.DiffSection = new ToolSection("Changes", "diff", body);
                row.Sections.Add(row.DiffSection);
            }
        }

        // MCP 结果：rawOutput.output 的 OkayOutput/Error 字符串已由结果解析拆出，
        // 段落展示内层载荷（JSON 走 YAML 树），rawOutput 信封保留在 Raw JSON 切换里。
        var failedMcp = row.IsFailed || result.McpIsError;
        if (result.IsMcp || row.Verb == ToolVerb.McpCall)
        {
            var server = result.McpServer ?? row.McpServerName;
            var tool = result.McpTool ?? row.McpToolName;
            if (!row.IsMcpPresentation && McpToolPresentation.BaseTitleFor(server, tool) is { } baseTitle)
                row.SetMcpCall(baseTitle, null, server, tool, null);
            row.SetMcpResultSummary(McpToolPresentation.DescribeResult(server, tool, result.Text, failedMcp));
        }

        if (result.Text.Length > 0 && isUpdate)
        {
            // 完整正文原样保留（大输出由行内落临时文件）；内联段只保存相对全文的区间。
            row.SetFullOutput(result.Text);
            if (result.IsMcp)
            {
                var raw = result.Text.Length <= SessionRuntime.MaxToolBodyChars
                    ? result.RawOutputEnvelopeJson(SessionRuntime.MaxToolBodyChars)
                    : null;
                row.BindOutputBody(result.Text, failedMcp ? "Error" : "Result", raw);
            }
            else
            {
                row.BindOutputBody(result.Text);
            }
            if (!row.IsFailed && row.CollectsWebSources)
            {
                foreach (var host in WebSources.Extract(result.Text)) row.Sources.Add(host);
            }
        }
        else if (result.IsMcp && result.McpHasEnvelope && isUpdate)
        {
            // 成功但载荷为空 / 失败但没有错误正文：展开后给明确结论，不留下空白结果段。
            var raw = result.Text.Length <= SessionRuntime.MaxToolBodyChars
                ? result.RawOutputEnvelopeJson(SessionRuntime.MaxToolBodyChars)
                : null;
            var section = row.EnsureOutputSection(failedMcp ? "Error" : "Result", raw);
            section.UpdateBody(failedMcp ? "Failed with no error details" : "No output");
        }
        row.RefreshPreview();

        // 图片产物（view_image / 截图工具）：路径是本地图片时在详情里出一段缩略图。
        if (row.ImageSection is null
            && row.Path is { Length: > 0 } imagePath
            && ToolSection.LooksLikeImage(imagePath))
        {
            row.ImageSection = new ToolSection("Image", "image", "", imagePath);
            row.Sections.Add(row.ImageSection);
        }

        // 路径解析不出来时既没有写前基线也没有可点击的行区间（与主会话的早退口径一致）。
        if (result.Operation == GrokToolOperation.Read && absolutePath.Length > 0)
        {
            // raw_output 是没带行号前缀的原文，最适合当写前基线；只有带行号的 content 时剥掉前缀。
            // 范围读取（start>1 或带 end/limit）只拿到局部正文，不能当整文件基线。
            var slice = result.StartLine is > 1 || result.EndLine is not null;
            var baseline = result.RawOutput is { Length: > 0 } raw
                ? raw
                : StripReadLineNumbers(result.Text);
            row.StartLine = result.StartLine;
            row.EndLine = result.EndLine;
            var usable = !slice && baseline.Length > 0;
            row.ResultBaseline = usable ? baseline : null;
            return new ToolResultShape(slice, baseline, usable);
        }

        return default;
    }

    /// <summary>Diff 段正文：每块先给旧行（-）再给新行（+）；大块只保留前半并标注。</summary>
    public static string DiffBodyOf(IReadOnlyList<GrokToolDiff> diffs)
    {
        const int cap = 200_000;
        var sb = new StringBuilder();
        foreach (var diff in diffs)
        {
            if (sb.Length >= cap) break;
            if (diffs.Count > 1 && diff.Path.Length > 0) sb.Append("--- ").AppendLine(diff.Path);
            AppendDiffLines(sb, diff.Before, '-', cap);
            AppendDiffLines(sb, diff.After, '+', cap);
        }
        if (sb.Length >= cap)
            sb.Append("\n…(diff text exceeds 200,000 characters; open the file page for the full content)");
        return sb.ToString().TrimEnd();
    }

    private static void AppendDiffLines(StringBuilder sb, string? text, char sign, int cap)
    {
        if (string.IsNullOrEmpty(text) || sb.Length >= cap) return;
        var start = 0;
        while (start <= text.Length && sb.Length < cap)
        {
            var end = text.IndexOf('\n', start);
            var line = (end < 0 ? text[start..] : text[start..end]).TrimEnd('\r');
            sb.Append(sign).Append(line).Append('\n');
            if (end < 0) break;
            start = end + 1;
        }
    }

    /// <summary>剥掉 <c>12→</c> 形态的行号前缀（读工具 content 的带行号形态）。</summary>
    public static string StripReadLineNumbers(string text)
    {
        if (text.Length == 0) return text;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var arrow = lines[i].IndexOf('→');
            if (arrow <= 0) continue;
            var digits = true;
            for (var j = 0; j < arrow; j++)
            {
                if (char.IsDigit(lines[i][j])) continue;
                digits = false;
                break;
            }
            if (digits) lines[i] = lines[i][(arrow + 1)..];
        }
        return string.Join('\n', lines);
    }

    /// <summary>工具段正文的字符上限（与主会话同一预算来源）。</summary>
    public static string CapBody(string text) =>
        text.Length <= SessionRuntime.MaxToolBodyChars
            ? text
            : text[..SessionRuntime.MaxToolBodyChars] + ToolRow.InlineTruncationNote;

    /// <summary>
    /// 思考行：回放的记录按运行态落默认折叠档；首帧即 completed 时沿用会话粘性档
    /// （Grok 的 <c>default_display_mode</c>）。
    /// </summary>
    public static ThoughtRow CreateThoughtRow(string text, string? status, FoldMode sticky)
    {
        var running = IsOpenStatus(status);
        var initial = FoldContract.ThoughtInitial(running);
        var fold = running ? initial : FoldContract.AfterThoughtDone(initial, sticky);
        return new ThoughtRow(text) { IsRunning = running, FoldMode = fold };
    }

    /// <summary>流式 / 回放后的思考更新：状态结束必须回写运行态与结束档，否则表头恒为「思考中」。</summary>
    public static void ApplyThoughtUpdate(ThoughtRow row, string text, string? status, FoldMode sticky)
    {
        row.Text = text;
        if (IsOpenStatus(status)) row.Resume();
        else row.MarkDone(sticky);
    }

    public static bool IsOpenStatus(string? status) => status is null or "" or "in_progress" or "pending";
}
