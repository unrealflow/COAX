using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// Worker / 旁观的会话流与主 Chat 共用同一套「ACP 更新 → 行」投影
/// （<see cref="TranscriptProjection"/>）：气泡名口径、输入段、结果段、读取行区间都只此一份实现。
/// 这些用例锁住投影本身，防止面板侧再各自写回简化映射。
/// </summary>
public sealed class WorkerTranscriptParityTests
{
    private static GrokToolCall Call(
        string id,
        string? title,
        string? kind,
        string? status,
        string? toolName,
        JsonObject raw,
        string? inputJson = null,
        string? path = null) =>
        new(id, title, kind, status, toolName, inputJson, path, raw);

    [Fact]
    public void McpDispatchUsesServerActionTitle()
    {
        var raw = new JsonObject { ["rawInput"] = new JsonObject { ["tool_name"] = "server__action" } };
        var call = Call("t1", "use_tool", "other", "in_progress", "use_tool", raw);

        var row = TranscriptProjection.CreateToolRow(call, "t1");

        Assert.Equal("Server Action", row.Title);
        Assert.Equal("use_tool", row.Name);
        Assert.Equal("other", row.KindTag);
        Assert.Equal("in_progress", row.Status);
        Assert.Equal("input", row.Sections[0].Kind);
        Assert.Equal("{}", row.Sections[0].Body);
    }

    [Fact]
    public void TerminalToolTitleUsesRunVerb()
    {
        var raw = new JsonObject { ["rawInput"] = new JsonObject { ["command"] = "npm test" } };
        var call = Call("t2", "run_terminal", "execute", "in_progress", "run_terminal", raw);

        var row = TranscriptProjection.CreateToolRow(call, "t2");

        Assert.StartsWith("Run", row.Title);
        Assert.Contains("npm", row.Title);
    }

    [Fact]
    public void ReplayUpdateKeepsEstablishedTitle()
    {
        var first = Call("t3", "grep old", "search", "in_progress", "grep", new JsonObject());
        var row = TranscriptProjection.CreateToolRow(first, "t3");

        var update = Call("t3", "Later title", "search", "completed", "grep", new JsonObject());
        TranscriptProjection.ApplyToolCall(row, update, isUpdate: true, allowTitleFromUpdate: false, null);

        Assert.Equal("completed", row.Status);
        Assert.Equal("grep old", row.Title);

        // 非回放的更新才接受 agent 给的人类可读标题。
        TranscriptProjection.ApplyToolCall(row, update, isUpdate: true, allowTitleFromUpdate: true, null);
        Assert.Equal("Later title", row.Title);
    }

    [Fact]
    public void ResultCreatesDiffSectionWithSharedBody()
    {
        var content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "diff",
                ["path"] = "a.cs",
                ["oldText"] = "old",
                ["newText"] = "new",
            },
        };
        var call = Call("t4", "edit_file", "edit", "completed", "edit_file",
            new JsonObject { ["content"] = content },

            inputJson: "{\"file_path\":\"a.cs\"}");

        var row = TranscriptProjection.CreateToolRow(call, "t4");
        var result = GrokToolResult.Parse(call);
        var shape = TranscriptProjection.ApplyResult(row, result, isUpdate: true, "/ws/a.cs");

        Assert.NotNull(row.DiffSection);
        Assert.Equal("diff", row.DiffSection!.Kind);
        Assert.Equal(TranscriptProjection.DiffBodyOf(result.Diffs), row.DiffSection.Body);
        Assert.Contains("-old", row.DiffSection.Body);
        Assert.Contains("+new", row.DiffSection.Body);
        Assert.Equal("/ws/a.cs", row.Path);
        Assert.False(shape.HasReadBaseline);
    }

    [Fact]
    public void ResultBindsOutputTextToInlineSection()
    {
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "hello output" } };
        var call = Call("t5", "grep", "search", "completed", "grep", new JsonObject { ["content"] = content });

        var row = TranscriptProjection.CreateToolRow(call, "t5");
        var result = GrokToolResult.Parse(call);
        TranscriptProjection.ApplyResult(row, result, isUpdate: true, "");

        Assert.NotNull(row.OutputSection);
        Assert.Equal("hello output", row.OutputSection!.Body);
    }

    [Fact]
    public void ReadResultCarriesLineRangeAndBaseline()
    {
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "1→alpha\n2→beta" } };
        var raw = new JsonObject
        {
            ["content"] = content,
            ["rawInput"] = new JsonObject { ["file_path"] = "b.cs" },
        };
        var call = Call("t6", "read_file", "read", "completed", "read_file", raw);

        var row = TranscriptProjection.CreateToolRow(call, "t6");
        var result = GrokToolResult.Parse(call);
        var shape = TranscriptProjection.ApplyResult(row, result, isUpdate: true, "/ws/b.cs");

        Assert.True(shape.HasReadBaseline);
        Assert.Equal("alpha\nbeta", shape.ReadBaseline);
        Assert.Equal(shape.ReadBaseline, row.ResultBaseline);
        Assert.Equal("/ws/b.cs", row.Path);
    }

    [Fact]
    public void SlicedReadIsNotUsableAsBaseline()
    {
        var raw = new JsonObject
        {
            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "40→alpha" } },
            ["rawInput"] = new JsonObject { ["file_path"] = "c.cs", ["line"] = 40 },
        };
        var call = Call("t7", "read_file", "read", "completed", "read_file", raw);

        var row = TranscriptProjection.CreateToolRow(call, "t7");
        var shape = TranscriptProjection.ApplyResult(row, GrokToolResult.Parse(call), isUpdate: true, "/ws/c.cs");

        Assert.True(shape.IsSlice);
        Assert.False(shape.HasReadBaseline);
        Assert.Null(row.ResultBaseline);
        Assert.Equal(40, row.StartLine);
    }

    [Fact]
    public void MergeKeepsInputFromFirstFrameAndContentFromUpdate()
    {
        var first = Call("t8", "read_file", "read", "in_progress", "read_file",
            new JsonObject { ["rawInput"] = new JsonObject { ["file_path"] = "d.cs" } });
        var update = Call("t8", null, null, "completed", null,
            new JsonObject { ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "body" } } });

        var merged = GrokToolCallMerge.Combine(first, update);
        var result = GrokToolResult.Parse(merged);

        Assert.Equal("d.cs", result.Path);
        Assert.Equal("body", GrokToolResult.TextOf(result.Source));
        Assert.Equal("completed", merged.Status);
        Assert.NotNull(merged.Raw["rawInput"]);
    }

    [Fact]
    public void ThoughtRowFollowsStatusAndStickyFold()
    {
        var running = TranscriptProjection.CreateThoughtRow("thinking", "in_progress", FoldMode.Expanded);
        Assert.True(running.IsRunning);

        TranscriptProjection.ApplyThoughtUpdate(running, "thinking done", "completed", FoldMode.Collapsed);

        Assert.False(running.IsRunning);
        Assert.Equal("thinking done", running.Text);
        Assert.Equal(FoldMode.Collapsed, running.FoldMode);
    }

    [Fact]
    public void SubagentSpectatorResolvesMergedToolCall()
    {
        var row = new ToolRow("line1", "spawn_subagent", "other", "spawn");
        var spectator = new SubagentSpectator(row, "line1", "child-session");
        var first = Call("tool_x", "read_file", "read", "in_progress", "read_file",
            new JsonObject { ["rawInput"] = new JsonObject { ["file_path"] = "e.cs" } });
        var update = Call("tool_x", null, null, "completed", null,
            new JsonObject { ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "done" } } });

        spectator.Model.UpsertTool(first);
        spectator.Model.UpsertTool(update);

        var call = spectator.ToolCallOf("spec_tool_tool_x");

        Assert.NotNull(call);
        Assert.Equal("e.cs", GrokToolResult.Parse(call!).Path);
        Assert.Equal("completed", call!.Status);
    }
}
