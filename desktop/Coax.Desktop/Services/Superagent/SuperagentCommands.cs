using System;
using System.Collections.Generic;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super agent 对外发布的一条斜杠命令（与 ACP 的 <c>available_commands_update</c> 同形：名字 + 一句话说明）。
/// </summary>
public sealed record SuperagentCommand(string Name, string Description);

/// <summary>
/// Super agent 自己的斜杠命令目录：由 <see cref="SuperagentSession"/> 发布、输入栏按 ACP 同一条规则展示；
/// 命令在本机执行，原文不进入模型 prompt。新增命令只改这一张表与 <see cref="SuperagentSession"/> 的分发。
/// </summary>
public static class SuperagentCommands
{
    public const string Compact = "compact";
    public const string New = "new";
    public const string History = "history";
    public const string Stop = "stop";
    public const string Help = "help";

    /// <summary>面板顺序按必要性排：压缩 → 新对话 → 历史 → 停止 → 帮助。</summary>
    public static IReadOnlyList<SuperagentCommand> All { get; } =
    [
        new(Compact, "Compact the context now: older turns become a summary"),
        new(New, "Start a new conversation (the current one is archived)"),
        new(History, "Open archived Super agent conversations"),
        new(Stop, "Stop the running turn"),
        new(Help, "List Super agent commands"),
    ];

    /// <summary>整段输入就是一条已登记命令时返回规范名（忽略大小写与首尾空白）；正文另有内容时返回 null。</summary>
    public static string? Match(string? text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length < 2 || trimmed[0] != '/' || trimmed.Contains('\n')) return null;
        var bare = trimmed[1..];
        foreach (var command in All)
            if (string.Equals(bare, command.Name, StringComparison.OrdinalIgnoreCase))
                return command.Name;
        return null;
    }

    /// <summary>输入框里只剩这一条命令时才允许清空：不吞用户在同一行后写的正文。</summary>
    public static bool IsCommandOnly(string? text, string name) =>
        string.Equals(Match(text), name, StringComparison.OrdinalIgnoreCase);
}
