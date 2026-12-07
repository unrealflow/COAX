using System.Text.Json.Nodes;
using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.FileRefs;

public class GrokToolResultTests
{
    private static GrokToolCall Call(string updateJson, string? name = null, string? kind = null)
    {
        var update = JsonNode.Parse(updateJson)!.AsObject();
        return new GrokToolCall(
            "call-1",
            Json.StrOf(update, "title"),
            kind ?? Json.StrOf(update, "kind"),
            Json.StrOf(update, "status"),
            name,
            null,
            ToolPath.Of(update),
            update);
    }

    [Fact]
    public void Parse_ReadFile_UsesRawOutput()
    {
        const string json = """
        {
          "sessionUpdate": "tool_call_update",
          "title": "Read a.ts",
          "status": "completed",
          "locations": [{ "path": "C:\\proj\\a.ts" }],
          "content": [
            { "type": "content", "content": { "type": "text", "text": "1→class A {}" } }
          ],
          "rawOutput": {
            "type": "ReadFile",
            "FileContent": {
              "content": "1→class A {}",
              "content_concise": "1→class A {}",
              "absolute_path": "C:\\proj\\a.ts",
              "offset": 10,
              "raw_output": "class A {}"
            }
          }
        }
        """;

        var result = GrokToolResult.Parse(Call(json, "read_file", "read"));

        Assert.Equal(GrokToolOperation.Read, result.Operation);
        Assert.Equal(@"C:\proj\a.ts", result.Path);
        Assert.Equal(10, result.StartLine);
        Assert.Equal("1→class A {}", result.Text);
        Assert.Equal("class A {}", result.RawOutput);
        Assert.Empty(result.Diffs);
    }

    [Fact]
    public void Parse_SearchReplace_ExtractsDiff()
    {
        const string json = """
        {
          "sessionUpdate": "tool_call_update",
          "title": "Edit a.ts",
          "kind": "edit",
          "content": [
            {
              "type": "diff",
              "path": "C:\\proj\\a.ts",
              "oldText": "old line",
              "newText": "new line"
            }
          ]
        }
        """;

        var result = GrokToolResult.Parse(Call(json, "search_replace", "edit"));

        Assert.Equal(GrokToolOperation.Edit, result.Operation);
        Assert.Equal(@"C:\proj\a.ts", result.Path);
        Assert.Single(result.Diffs);
        Assert.Equal("old line", result.Before);
        Assert.Equal("new line", result.After);
        Assert.Equal("", result.Text);
    }

    [Fact]
    public void Parse_Write_FallsBackToRawInput()
    {
        const string json = """
        {
          "sessionUpdate": "tool_call_update",
          "kind": "edit",
          "locations": [{ "path": "C:\\proj\\b.cs" }],
          "rawInput": {
            "variant": "Write",
            "file_path": "C:\\proj\\b.cs",
            "content": "new file body"
          }
        }
        """;

        var result = GrokToolResult.Parse(Call(json, "write", "edit"));

        Assert.Equal(GrokToolOperation.Write, result.Operation);
        Assert.Equal(@"C:\proj\b.cs", result.Path);
        Assert.Equal("new file body", result.After);
        Assert.Null(result.Before);
    }

    [Fact]
    public void Parse_ContentText_HandlesNestedTextBlock()
    {
        const string json = """
        {
          "sessionUpdate": "tool_call_update",
          "content": [
            { "type": "content", "content": { "type": "text", "text": "hello" } },
            { "type": "content", "content": { "type": "text", "text": "world" } }
          ]
        }
        """;

        Assert.Equal("hello\nworld", GrokToolResult.TextOf(JsonNode.Parse(json)!["content"]));
    }

    [Fact]
    public void Parse_ReadInputLineLimit_SetsRange()
    {
        const string json = """
        {
          "sessionUpdate": "tool_call_update",
          "rawInput": { "path": "src/a.ts", "line": 20, "limit": 15 },
          "content": [{ "type": "content", "content": { "type": "text", "text": "x" } }]
        }
        """;

        var result = GrokToolResult.Parse(Call(json, "read_file", "read"));

        Assert.Equal(20, result.StartLine);
        Assert.Equal(34, result.EndLine);
    }

    [Fact]
    public void Parse_ReplayWithoutRawOutput_StillYieldsText()
    {
        const string json = """
        {
          "sessionUpdate": "tool_call_update",
          "kind": "execute",
          "content": [{ "type": "content", "content": { "type": "text", "text": "ok" } }]
        }
        """;

        var result = GrokToolResult.Parse(Call(json, "run_terminal_command", "execute"));

        Assert.Equal(GrokToolOperation.Unknown, result.Operation);
        Assert.Equal("ok", result.Text);
        Assert.Null(result.Path);
    }
}
