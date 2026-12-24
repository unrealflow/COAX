using System.Linq;
using System.Text.Json.Nodes;
using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 子代理时间线（C1）：按到达顺序保留输入 / 思考 / 正文 / 工具的交错，正文带上界，
/// 子工具按 id 原位更新，旁观消息把进度行插在结果之前（对齐 ChatACP spectatorStore）。
/// </summary>
public sealed class SubagentTimelineTests
{
    [Fact]
    public void Timeline_Keeps_Arrival_Order_And_Coalesces_Consecutive_Chunks()
    {
        var model = new SubagentTimelineModel();
        Assert.True(model.AppendInput("核对"));
        Assert.True(model.AppendInput("折叠预览"));           // 连续同类 → 合并进同一条
        Assert.True(model.AppendThought("先读 FoldPreviewContract。"));
        Assert.True(model.AppendMessage("预览行预算与折叠态一致。"));
        Assert.True(model.UpsertTool(ToolCall("child-read-1", "read_file", "read", "in_progress",
            "desktop/Coax.Acp/FoldPreviewContract.cs")));
        Assert.True(model.AppendThought("工具回来后再确认。"));
        Assert.True(model.UpsertTool(ToolCall("child-read-1", null, null, "completed", null)));
        Assert.True(model.SetProgress(ProgressEvent()));
        Assert.True(model.SetResult("read 5+3、execute 2+3、思考尾 3 已核对。"));

        var kinds = model.Timeline.Select(e => e.Kind).ToList();
        Assert.Equal(
            [
                SubagentTimelineKind.Input, SubagentTimelineKind.Thought, SubagentTimelineKind.Message,
                SubagentTimelineKind.Tool, SubagentTimelineKind.Thought,
            ],
            kinds);
        Assert.Equal("核对折叠预览", model.Timeline[0].Text);
        Assert.Single(model.Timeline, e => e.Kind == SubagentTimelineKind.Tool);

        var messages = model.BuildMessages();
        Assert.Equal(["user", "system", "assistant", "system", "system", "system", "assistant"],
            messages.Select(m => m.Role).ToList());
        Assert.Equal("message", messages[0].Kind);
        Assert.Equal("thought", messages[1].Kind);
        Assert.Contains("核对折叠预览", messages[0].Text);
        Assert.Contains("FoldPreviewContract", messages[1].Text);
        var tool = messages[3];
        Assert.Equal("tool", tool.Kind);
        Assert.Equal("read_file", tool.Label);
        Assert.Equal("completed", tool.Status);
        // 进度行插在结果之前，结果固定收尾。
        Assert.Contains("子工具 3 次", messages[5].Text);
        Assert.StartsWith("**Result**", messages[6].Text, System.StringComparison.Ordinal);
        Assert.Contains("已核对", messages[6].Text);
    }

    [Fact]
    public void Streams_Are_Capped_Once_With_Marker()
    {
        var model = new SubagentTimelineModel();
        Assert.True(model.AppendThought(new string('x', SubagentTimelineModel.MaxTextChars + 10)));
        // 超限后追加的尾片不再进入正文，也不再重复追加标记。
        Assert.False(model.AppendThought("tail"));
        var text = model.Timeline.Single().Text;
        Assert.Equal(SubagentTimelineModel.MaxTextChars + SubagentTimelineModel.TruncatedMarker.Length, text.Length);
        Assert.EndsWith(SubagentTimelineModel.TruncatedMarker, text);
    }

    [Fact]
    public void Tool_Upsert_Keeps_Position_And_Ignores_Blank_Fields()
    {
        var model = new SubagentTimelineModel();
        Assert.True(model.UpsertTool(ToolCall("a", "read_file", "read", "completed", "a.cs")));
        Assert.True(model.UpsertTool(ToolCall("b", "grep", "search", "running", "/repo")));
        // 只带状态的更新：标签、位置、路径沿用第一次；不新增条目。
        Assert.True(model.UpsertTool(ToolCall("a", null, null, "failed", null)));

        var tools = model.Timeline.Where(e => e.Kind == SubagentTimelineKind.Tool).ToList();
        Assert.Equal(2, tools.Count);
        Assert.Equal("read_file", tools[0].Label);
        Assert.Equal("failed", tools[0].Status);
        Assert.Equal("a.cs", tools[0].Detail);
        Assert.Equal("grep", tools[1].Label);
        // 无变化的重复更新不算改动。
        Assert.False(model.UpsertTool(ToolCall("a", null, null, "failed", null)));
    }

    [Fact]
    public void Tool_Detail_Is_Capped_At_200_Chars()
    {
        var model = new SubagentTimelineModel();
        var path = "/repo/" + new string('p', 400);
        model.UpsertTool(ToolCall("a", "read_file", "read", "completed", path));
        var tool = model.Timeline.Single();
        Assert.Equal(SubagentTimelineModel.MaxToolDetailChars + 1, tool.Detail.Length);
        Assert.EndsWith("…", tool.Detail);
        var message = model.BuildMessages().Single();
        Assert.Equal(tool.Detail, message.Detail);
    }

    [Fact]
    public void Revision_Advances_Only_On_Change()
    {
        var model = new SubagentTimelineModel();
        var start = model.Revision;
        Assert.True(model.AppendInput("x"));
        Assert.Equal(start + 1, model.Revision);
        Assert.False(model.AppendInput(""));
        Assert.Equal(start + 1, model.Revision);
        Assert.True(model.SetResult("结论"));
        // 同一条结果重复写入不前进，旁观快照也就不必重建。
        var afterResult = model.Revision;
        Assert.False(model.SetResult("结论"));
        Assert.Equal(afterResult, model.Revision);
    }

    [Fact]
    public void Result_Echoing_The_Final_Message_Is_Not_Duplicated()
    {
        var model = new SubagentTimelineModel();
        Assert.True(model.AppendMessage("SPECTATOR-PROBE-DONE\nC1 形态概括：…"));
        Assert.True(model.SetResult("SPECTATOR-PROBE-DONE\nC1 形态概括：…"));
        var messages = model.BuildMessages();
        // 同一份结论只出现一次：正文即结果时不再追加「Result」。
        Assert.Single(messages);
        Assert.Equal("assistant", messages[0].Role);

        // 结论与正文不同（mock 的 finished.output）时仍单独收尾。
        var distinct = new SubagentTimelineModel();
        distinct.AppendMessage("CHILD-A-OUTPUT 预览行预算与折叠态一致。");
        distinct.SetResult("read 5+3、execute 2+3、思考尾 3 已核对。");
        var both = distinct.BuildMessages();
        Assert.Equal(2, both.Count);
        Assert.StartsWith("**Result**", both[1].Text, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Label_Prefers_Description_Then_Type()
    {
        Assert.Equal("Subagent · 核对折叠预览", SubagentTimelineModel.LabelOf(" 核对折叠预览 ", "explore"));
        Assert.Equal("Subagent · explore", SubagentTimelineModel.LabelOf(" ", "explore"));
        Assert.Equal("Subagent", SubagentTimelineModel.LabelOf(null, null));
    }

    [Fact]
    public void Description_Update_Bumps_Revision_Only_On_Change()
    {
        var model = new SubagentTimelineModel();
        Assert.True(model.SetDescription("核对折叠预览"));
        Assert.Equal("核对折叠预览", model.Description);
        var revision = model.Revision;
        // 同值 / 空值不推进：旁观列表不因重复的 spawn 帧反复重建。
        Assert.False(model.SetDescription(" 核对折叠预览 "));
        Assert.False(model.SetDescription(null));
        Assert.Equal(revision, model.Revision);
        Assert.True(model.SetDescription("旁观会话实测"));
        Assert.Equal(revision + 1, model.Revision);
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
