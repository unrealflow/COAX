using System.Text.Json.Nodes;
using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// spawn 工具帧识别（对齐 ChatACP <c>isSubagentToolCall</c>）：spawn_subagent / Task 只出子代理链接行，
/// 输出轮询与普通工具仍走普通工具行；<c>rawInput.prompt</c> 是历史回放的输入来源。
/// </summary>
public sealed class SubagentSpawnFrameTests
{
    [Fact]
    public void Spawn_Tool_Call_Yields_Prompt_And_Description()
    {
        var call = Call("spawn_subagent", "spawn_subagent", new JsonObject
        {
            ["description"] = "核对折叠预览",
            ["prompt"] = "读一下 FoldPreviewContract 并给出结论。",
        });

        Assert.True(SubagentSpawnFrame.IsSpawn(call));
        Assert.True(SubagentSpawnFrame.TryGetRequest(call, out var request));
        Assert.Equal("call-1", request.ToolCallId);
        Assert.Equal("读一下 FoldPreviewContract 并给出结论。", request.Prompt);
        Assert.Equal("核对折叠预览", request.Description);
    }

    [Fact]
    public void Spawn_Update_With_Description_Title_Keeps_Tool_Name_Classification()
    {
        // tool_call_update 的 title 变成了描述，分类只能靠 _meta 的工具名。
        var call = Call("spawn_subagent", "子代理卡片实测", new JsonObject
        {
            ["variant"] = "Task",
            ["prompt"] = "验证旁观会话",
            ["description"] = "子代理卡片实测",
        });

        Assert.True(SubagentSpawnFrame.IsSpawn(call));
        Assert.True(SubagentSpawnFrame.TryGetRequest(call, out var request));
        Assert.Equal("验证旁观会话", request.Prompt);
        Assert.Equal("子代理卡片实测", request.Description);
    }

    [Fact]
    public void Output_Pollers_And_Regular_Tools_Are_Not_Spawn()
    {
        var poller = Call("get_command_or_subagent_output", "Get task output: term-9",
            new JsonObject { ["task_ids"] = new JsonArray("term-9") });
        Assert.False(SubagentSpawnFrame.IsSpawn(poller));
        Assert.False(SubagentSpawnFrame.TryGetRequest(poller, out _));

        var taskOutput = Call("TaskOutput", "TaskOutput", null);
        Assert.False(SubagentSpawnFrame.IsSpawn(taskOutput));

        var read = Call("read_file", "read_file", new JsonObject { ["target_file"] = "a.cs" });
        Assert.False(SubagentSpawnFrame.IsSpawn(read));
    }

    [Fact]
    public void Task_Title_With_Subagent_Type_Is_Spawn()
    {
        var call = Call(null, "Task: explore", new JsonObject
        {
            ["subagent_type"] = "explore",
            ["prompt"] = "探一下目录结构",
        });

        Assert.True(SubagentSpawnFrame.IsSpawn(call));
        Assert.True(SubagentSpawnFrame.TryGetRequest(call, out var request));
        Assert.Equal("探一下目录结构", request.Prompt);
        // 标题就是工具名时不能当描述用。
        Assert.Equal("", request.Description);
    }

    [Fact]
    public void Lifecycle_Frame_Parses_As_Subagent_Update()
    {
        var update = GrokUpdate.Parse(new JsonObject
        {
            ["sessionId"] = "parent-1",
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "subagent_finished",
                ["subagent_id"] = "sub-a",
                ["attempt_id"] = "att-1",
                ["child_session_id"] = "child-a",
                ["status"] = "completed",
                ["duration_ms"] = 9_003,
                ["tool_calls"] = 3,
                ["tokens_used"] = 25_042,
                ["output"] = "历史结论",
            },
        });

        Assert.Equal(GrokUpdateKind.SubagentLifecycle, update.Kind);
        Assert.Equal("subagent_finished", update.RawKind);
        Assert.NotNull(update.Subagent);
        Assert.Equal(SubagentEventKind.Finished, update.Subagent!.Kind);
        Assert.Equal("child-a", update.Subagent.ChildSessionId);
        Assert.Equal("历史结论", update.Subagent.Output);
    }

    private static GrokToolCall Call(string? toolName, string? title, JsonObject? rawInput)
    {
        var update = new JsonObject
        {
            ["toolCallId"] = "call-1",
            ["kind"] = "other",
        };
        if (title is not null) update["title"] = title;
        if (rawInput is not null) update["rawInput"] = rawInput;
        return new GrokToolCall("call-1", title, "other", null, toolName,
            rawInput?.ToJsonString(), null, update);
    }
}
