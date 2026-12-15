using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services;

/// <summary>
/// 一个回合的「回答段」（ChatACP <c>agentFinalText</c> 口径，d91a12a）：
/// 最后一个工具 / 计划 / 压缩边界**之后**的助手正文，而不是整回合的全部文本。
/// <para>
/// 为什么要这一段：回合里常有「打算做什么 → 调工具 → 解释结果」的多段正文，
/// 以工具收尾（最后一段是工具行、后面没有正文）时回退到上一段非空正文。
/// </para>
/// <para>纯函数，不依赖 UI，可直接单测。</para>
/// </summary>
public static class TurnAnswerSegment
{
    /// <summary>
    /// 取 <paramref name="rows"/> 末尾的那一段回答正文；没有正文时返回空串。
    /// <paramref name="fallback"/> 是调用方手里的整回合文本：只有在行里找不到正文
    /// （例如宿主隐藏回合只累计了 buffer）时才用它。
    /// </summary>
    public static string Of(IReadOnlyList<TranscriptRow> rows, string fallback = "")
    {
        if (rows is { Count: > 0 })
        {
            // 从尾往前找：跳过尾部工具 / 计划 / 压缩 / 思考行，收集连续正文段。
            var end = -1;
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                if (rows[i] is AssistantRow { Text.Length: > 0 })
                {
                    end = i;
                    break;
                }
                // 已经碰到上一轮的正文（空回合边界）就不再往前找。
                if (rows[i] is UserRow) break;
            }
            if (end >= 0)
            {
                var start = end;
                while (start > 0 && rows[start - 1] is AssistantRow) start--;
                var parts = new List<string>(end - start + 1);
                for (var i = start; i <= end; i++)
                {
                    if (rows[i] is AssistantRow { Text: { Length: > 0 } text }) parts.Add(text);
                }
                if (parts.Count > 0) return string.Join("\n\n", parts);
            }
        }
        return fallback;
    }
}