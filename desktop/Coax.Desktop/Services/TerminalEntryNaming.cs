using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// agent 终端条目名（会话流里的终端气泡、agent 运行条带）的取值口径，对标 ChatACP
/// 0.24.6 / HEAD 49ea2a0 的 execute 类工具标签：
/// <list type="bullet">
/// <item>有「使用描述」时用 <c>{verb}: {description}</c>，clamp 120 ——
///   <c>src/acp-module/chat/toolUi.ts:378-412</c>（<c>descriptionFromTool</c>）与
///   <c>:644-650</c>（execute 分支）。描述依次取自工具参数根、<c>_meta</c>、
///   <c>_meta["x.ai/tool"].description</c>。</item>
/// <item>没有描述时用 <c>{verb} {program}</c>，program = 程序名 + 短子命令，clamp 72；
///   取程序名之前先剥掉前置 <c>cd/pushd/popd/chdir</c> 段与尾部重定向 ——
///   <c>toolUi.ts:419-457</c>（<c>commandProgramLabel</c>）、<c>:363-371</c>、<c>:661-663</c>。
///   ChatACP 拼的是两个空格，但随后的 <c>clampLabel</c> 会把连续空白折成一个，
///   最终显示为 <c>Run npm test</c>。</item>
/// </list>
/// 纯函数、无 UI 依赖；空白折叠、ANSI 清洗与省略号复用 <see cref="TerminalTitleFormatter"/>，
/// 与终端页签命名保持同一套文本处理。
/// </summary>
public static class TerminalEntryNaming
{
    /// <summary>没有动词时使用的默认动词（ChatACP <c>KIND_VERB.execute = 'Run'</c>）。</summary>
    public const string DefaultVerb = "Run";

    /// <summary>带使用描述时的长度上限（ChatACP <c>clampLabel(…, 120)</c>）。</summary>
    public const int DescriptionMax = 120;

    /// <summary>程序名的长度上限（ChatACP <c>commandProgramLabel(cmd, 48)</c>）。</summary>
    public const int ProgramMax = 48;

    /// <summary>程序名兜底标签的长度上限（ChatACP <c>clampLabel</c> 默认 72）。</summary>
    public const int ProgramLabelMax = 72;


    private static readonly string[] MetaDescriptionKeys = ["description", "desc", "summary"];

    private static readonly string[] GenericTitles =
        ["run", "execute", "run_terminal", "run_terminal_command", "terminal", "terminal_create", "tool", "shell", "command"];

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex TrailingFdRedirect = new(@"\s+\d*>&\d+\s*$", RegexOptions.Compiled);
    private static readonly Regex TrailingRedirect = new(@"\s+\d*>\s*\S+\s*$", RegexOptions.Compiled);
    private static readonly Regex LeadingChdir = new(
        @"^(?:cd|pushd|popd|chdir)\b(?:\s+/[dD])?(?:\s+(?:""[^""]*""|'[^']*'|\S+))*\s*(?:&&|;)\s*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EnvAssignment = new(@"^[A-Za-z_]\w*=", RegexOptions.Compiled);

    /// <summary>
    /// 条目名：使用描述优先（<c>Run: 说明</c>），其次程序名（<c>Run  npm</c>），
    /// 再退到 agent 标题，最后只剩动词。与 ChatACP <c>formatToolLabel</c> 的 execute 分支一致。
    /// </summary>
    public static string EntryName(string? command, string? description, string? verb = null, string? title = null)
    {
        var action = TerminalTitleFormatter.Sanitize(verb) is { Length: > 0 } v ? v : DefaultVerb;
        if (Describe(description) is { } desc) return Clamp(action + ": " + desc, DescriptionMax);
        var program = ProgramLabel(command);
        if (program.Length > 0) return Clamp(action + "  " + program, ProgramLabelMax);
        if (TerminalTitleFormatter.Sanitize(title) is { Length: > 0 } t && !IsGenericTitle(t))
            return Clamp(t, ProgramLabelMax);
        return action;
    }

    /// <summary>清洗一条使用描述（空白折叠、去 ANSI / 控制字符）；空白返回 null。</summary>
    public static string? Describe(string? description) =>
        TerminalTitleFormatter.Sanitize(description) is { Length: > 0 } text ? text : null;

    /// <summary>
    /// 程序名（+ 短子命令）：先剥尾部重定向与前置 cd 段，再取第一个非环境变量赋值的 token 的
    /// 末级文件名，后面接一个像子命令的参数。与 ChatACP <c>commandProgramLabel</c> 同规则。
    /// </summary>
    public static string ProgramLabel(string? command, int max = ProgramMax)
    {
        var flat = Flatten(command);
        if (flat.Length == 0) return "";
        flat = TrailingRedirect.Replace(TrailingFdRedirect.Replace(flat, ""), "").Trim();
        for (var guard = 0; guard < 6; guard++)
        {
            var match = LeadingChdir.Match(flat);
            if (!match.Success) break;
            flat = flat[match.Length..].Trim();
        }
        // 只剩 cd 段（没有后续命令）：退回整条命令，别把标签做成裸「Run  cd」。
        if (flat.Length == 0) return Clamp(command, max);

        var parts = flat.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var index = 0;
        while (index < parts.Length && EnvAssignment.IsMatch(parts[index])) index++;
        var program = (index < parts.Length ? parts[index] : parts[0]).Trim('"', '\'');
        if (program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) program = program[..^4];
        var name = LastSegment(program);

        var sub = "";
        if (index + 1 < parts.Length)
        {
            var next = parts[index + 1];
            if (!next.StartsWith('-') && next.IndexOf('\\') < 0 && next.IndexOf('/') < 0 && next.Length < 24)
                sub = " " + next.Trim('"', '\'');
        }

        if (IsDirectoryChanger(name) && sub.Length == 0) return Clamp(flat, max);

        var label = (name + sub).Trim();
        if (label.Length == 0) label = flat;
        if (label.Length <= max) return label;
        // 程序名本身几乎没有信息量时，用整条命令的截断更有辨识度。
        if (name.Length <= 2) return Clamp(flat, max);
        return TerminalTitleFormatter.Truncate(label, max);
    }

    /// <summary>
    /// 从工具参数里取使用描述（ChatACP <c>descriptionFromTool</c>）：根上的
    /// <c>description/desc/summary/purpose/rationale</c>，再钻一层 MCP 信封
    /// （<c>tool_input</c> / <c>arguments</c> / <c>input</c> 等）。
    /// </summary>
    public static string? DescriptionOf(JsonObject? toolArgs) => ToolDescription.Of(toolArgs);

    /// <summary>
    /// 工具参数 + 通知 <c>_meta</c> 两处一起找描述：先参数，再 <c>_meta</c> 的
    /// <c>description/desc/summary</c>，最后 <c>_meta["x.ai/tool"].description</c>。
    /// </summary>
    public static string? DescriptionOfTool(JsonObject? toolArgs, JsonObject? meta)
    {
        if (DescriptionOf(toolArgs) is { } fromArgs) return fromArgs;
        if (meta is null) return null;
        foreach (var key in MetaDescriptionKeys)
        {
            if (Describe(Json.StrOf(meta, key)) is { } metaDescription) return metaDescription;
        }
        if (Json.Obj(meta["x.ai/tool"]) is { } xai
            && Describe(Json.StrOf(xai, "description")) is { } toolDescription)
        {
            return toolDescription;
        }
        return null;
    }

    /// <summary>折叠空白并截到 <paramref name="max"/> 个字符（含省略号），与 ChatACP <c>clampLabel</c> 一致。</summary>
    public static string Clamp(string? text, int max) =>
        TerminalTitleFormatter.Truncate(Flatten(text), max);

    /// <summary>
    /// 完整的终端条目名：没有使用描述时也接受会话流里已经算好的标题
    /// （<c>ToolRow.Title</c> 来自 <c>_meta["x.ai/tool"].label</c>），避免和气泡名两套写法。
    /// </summary>
    public static string EntryNameOf(string? command, string? description, string? title, string verb = DefaultVerb) =>
        EntryName(command, description, verb, title);


    private static bool IsGenericTitle(string title)
    {
        foreach (var candidate in GenericTitles)
        {
            if (string.Equals(title, candidate, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsDirectoryChanger(string name) =>
        name.Equals("cd", StringComparison.OrdinalIgnoreCase)
        || name.Equals("pushd", StringComparison.OrdinalIgnoreCase)
        || name.Equals("popd", StringComparison.OrdinalIgnoreCase)
        || name.Equals("chdir", StringComparison.OrdinalIgnoreCase);

    private static string LastSegment(string path)
    {
        var cut = path.LastIndexOfAny(['\\', '/']);
        return cut >= 0 ? path[(cut + 1)..] : path;
    }

    private static string Flatten(string? text) =>
        string.IsNullOrEmpty(text) ? "" : Whitespace.Replace(text.Replace('\r', ' ').Replace('\n', ' '), " ").Trim();
}
