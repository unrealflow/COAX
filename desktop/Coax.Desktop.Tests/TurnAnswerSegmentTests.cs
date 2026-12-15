using System.Collections.Generic;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 回答段口径（ChatACP d91a12a 的 <c>agentFinalText</c>）：只取最后一个工具 / 计划 /
/// 压缩边界之后的正文，工具收尾时回退上一段非空正文。
/// </summary>
public sealed class TurnAnswerSegmentTests
{
    private static List<TranscriptRow> Rows(params TranscriptRow[] rows) => [.. rows];

    [Fact]
    public void TakesTextAfterLastToolRow()
    {
        var rows = Rows(
            new AssistantRow("我先看一下构建配置。"),
            new ToolRow("t1", "读取 build.ps1", "read", "读取 build.ps1"),
            new AssistantRow("结论：CI 里少了一步。"),
            new AssistantRow("建议加上 -Dev。"),
            new ToolRow("t2", "运行测试", "terminal", "运行测试"),
            new AssistantRow("测试全绿。")
        );
        // 最后一个工具之后的正文，连续段合并。
        Assert.Equal("测试全绿。", TurnAnswerSegment.Of(rows, "整回合"));
    }

    [Fact]
    public void FallsBackToPreviousSegmentWhenTurnEndsWithTool()
    {
        var rows = Rows(
            new AssistantRow("第一段结论。"),
            new ToolRow("t1", "写文件", "write", "写文件")
        );
        // 以工具收尾：回退到上一段非空正文（工具之后的空正文不算）。
        Assert.Equal("第一段结论。", TurnAnswerSegment.Of(rows, "整回合"));
    }

    [Fact]
    public void MergesContiguousAssistantRows()
    {
        var rows = Rows(
            new ToolRow("t1", "读取", "read", "读取"),
            new AssistantRow("段落一"),
            new AssistantRow("段落二")
        );
        Assert.Equal("段落一" + (char)10 + (char)10 + "段落二", TurnAnswerSegment.Of(rows, ""));
    }

    [Fact]
    public void StopsAtPreviousUserTurn()
    {
        var rows = Rows(
            new AssistantRow("上一轮的回答"),
            new UserRow("这是本轮提问")
        );
        // 本轮没有正文：用调用方的整回合兜底，不把上一轮的正文当本轮结论。
        Assert.Equal("整回合", TurnAnswerSegment.Of(rows, "整回合"));
    }

    [Fact]
    public void EmptyRowsUseFallback()
    {
        Assert.Equal("兜底", TurnAnswerSegment.Of([], "兜底"));
        Assert.Equal("", TurnAnswerSegment.Of([], ""));
    }

    [Fact]
    public void ThinkingRowsDoNotCountAsAnswer()
    {
        var rows = Rows(
            new AssistantRow("结论 A"),
            new ThoughtRow("想一下")
        );
        Assert.Equal("结论 A", TurnAnswerSegment.Of(rows, "整回合"));
    }
}
