using System;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// <c>create_session</c> 的 task 整理护栏（主文档 §3.3 / 命令面 §1）：task 必须由 Super 整理成
/// 可执行任务说明，可以引用用户原文，但不能把用户最新一条消息原样转发出去。
/// </summary>
public static class SuperagentTaskText
{
    private static readonly Regex Whitespace = new("\\s+", RegexOptions.Compiled);

    /// <summary>空白归一化：连续空白（含换行 / 全角空白之外的制表）折叠成一个空格并去首尾。</summary>
    public static string Normalize(string? text) => Whitespace.Replace(text ?? "", " ").Trim();

    /// <summary>task 与用户最新消息按空白归一化后完全相同。</summary>
    public static bool IsCopyOf(string? task, string? latestUserText)
    {
        var user = Normalize(latestUserText);
        if (user.Length == 0) return false;
        return string.Equals(Normalize(task), user, StringComparison.Ordinal);
    }
}
