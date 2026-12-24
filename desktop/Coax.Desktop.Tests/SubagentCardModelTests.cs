using System.Linq;
using System.Text.Json.Nodes;
using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 子代理卡片正文（C1）：分组顺序对齐 ChatACP child listener，正文带上界，子工具按 id 原位更新。
/// </summary>
public sealed class SubagentCardModelTests
{
    [Fact]
    public void Sections_Follow_ChatAcp_Order_And_Carry_Child_Stream()
    {
        var model = new SubagentCardModel();
        Assert.True(model.AppendInput("核对折叠预览的视觉行预算"));
        Assert.True(model.UpsertTool(ToolCall("child-read-1", "read_file", "read", "in_progress",
            "desktop/Coax.Acp/FoldPreviewContract.cs")));
        Assert.True(model.SetProgress(ProgressEvent()));
        Assert.True(model.AppendThought("先读 FoldPreviewContract。"));
        Assert.True(model.AppendOutput("预览行预算与折叠态一致。"));
        // 之后的 tool_call_update 只改同一条子工具的状态，不新增条目。
        Assert.True(model.UpsertTool(ToolCall("child-read-1", null, null, "completed", null)));
        Assert.True(model.SetResult("read 5+3、execute 2+3、思考尾 3 已核对。"));

        var labels = new[]
            {
                SubagentCardGroup.Input, SubagentCardGroup.Progress, SubagentCardGroup.Thought,
                SubagentCardGroup.Tools, SubagentCardGroup.Output, SubagentCardGroup.Result,
            }
            .Select(model.SectionOf)
            .Where(section => section is not null)
            .Select(section => section!.Label)
            .ToList();
        Assert.Equal(["输入", "进度", "思考", "子工具", "输出", "结果"], labels);

        Assert.Contains("核对折叠预览", model.SectionOf(SubagentCardGroup.Input)!.Body);
        Assert.Contains("子工具 3 次", model.SectionOf(SubagentCardGroup.Progress)!.Body);
        Assert.Contains("FoldPreviewContract", model.SectionOf(SubagentCardGroup.Thought)!.Body);
        Assert.Contains("预览行预算", model.SectionOf(SubagentCardGroup.Output)!.Body);
        Assert.Contains("已核对", model.SectionOf(SubagentCardGroup.Result)!.Body);

        var tools = model.SectionOf(SubagentCardGroup.Tools)!.Body;
        Assert.Contains("read_file · 完成", tools);
        Assert.Contains("FoldPreviewContract.cs", tools);
        // 同一 toolCallId 只有一行（update 改状态，不追加）。
        Assert.Single(tools.Split('\n'), line => line.StartsWith("• ", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Streams_Are_Capped_Once_With_Marker()
    {
        var model = new SubagentCardModel();
        Assert.True(model.AppendThought(new string('x', SubagentCardModel.MaxStreamChars + 10)));
        // 超限后追加的尾片不再进入正文，也不再重复追加标记。
        Assert.False(model.AppendThought("tail"));
        var body = model.SectionOf(SubagentCardGroup.Thought)!.Body;
        Assert.Equal(SubagentCardModel.MaxStreamChars + SubagentCardModel.TruncatedMarker.Length, body.Length);
        Assert.EndsWith(SubagentCardModel.TruncatedMarker, body);
    }

    [Fact]
    public void Tool_Upsert_Keeps_Position_And_Ignores_Blank_Fields()
    {
        var model = new SubagentCardModel();
        model.UpsertTool(ToolCall("a", "read_file", "read", "completed", "a.cs"));
        model.UpsertTool(ToolCall("b", "grep", "search", "running", "/repo"));
        // 只带状态的更新：标签、位置沿用第一次；不新增条目。
        model.UpsertTool(ToolCall("a", null, null, "failed", null));

        var lines = model.SectionOf(SubagentCardGroup.Tools)!.Body.Split('\n')
            .Where(line => line.StartsWith("• ", System.StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains("read_file", lines[0]);
        Assert.Contains("失败", lines[0]);
        Assert.Contains("grep", lines[1]);
    }

    [Fact]
    public void Tool_Detail_Is_Capped_At_200_Chars()
    {
        var model = new SubagentCardModel();
        var path = "/repo/" + new string('p', 400);
        model.UpsertTool(ToolCall("a", "read_file", "read", "completed", path));
        var body = model.SectionOf(SubagentCardGroup.Tools)!.Body;
        var detail = body.Split('\n').Single(line => line.StartsWith("  ", System.StringComparison.Ordinal));
        // 行首缩进 2 + 截断到 200 字符 + 省略号。
        Assert.Equal(2 + SubagentCardModel.MaxToolDetailChars + 1, detail.Length);
        Assert.EndsWith("…", detail);
    }

    [Fact]
    public void Dirty_Groups_Clear_After_MarkClean()
    {
        var model = new SubagentCardModel();
        model.AppendInput("x");
        Assert.True(model.IsDirty(SubagentCardGroup.Input));
        model.MarkClean();
        Assert.False(model.IsDirty(SubagentCardGroup.Input));
        // 同一正文不再标记为脏。
        model.SetResult("结论");
        Assert.False(model.SetResult("结论"));
        Assert.True(model.IsDirty(SubagentCardGroup.Result));
    }

    private static GrokToolCall ToolCall(string id, string? name, string? kind, string? status, string? path) =>
        new(id, name, kind, status, name, null, path, new JsonObject());

    private static SubagentEvent ProgressEvent() => SubagentEvent.Parse(new JsonObject
    {
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "subagent_progress",
            ["subagent_id"] = "sub-a",
            ["child_session_id"] = "child-a",
            ["duration_ms"] = 18_400,
            ["turn_count"] = 1,
            ["tool_call_count"] = 3,
            ["tokens_used"] = 6_200,
            ["tools_used"] = new JsonArray("read_file", "grep", "read_file"),
        },
    })!;
}
