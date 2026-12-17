using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 假 Provider 的前置翻译必须与官方桥一致：固定字段体、未知字段丢弃、强制 tool_choice 拒绝。
/// </summary>
public sealed class FakeAnthropicBridgeTests
{
    [Fact]
    public void Translate_Drops_Fields_Outside_The_Bridge_Body()
    {
        using var document = JsonDocument.Parse("""
        {
          "model": "fake-model",
          "max_tokens": 4096,
          "metadata": { "user_id": "u" },
          "top_k": 17,
          "system": [
            { "type": "text", "text": "sys", "cache_control": { "type": "ephemeral" } }
          ],
          "messages": [
            { "role": "user", "content": [ { "type": "text", "text": "hi", "extra": "x" } ], "extra": "y" }
          ],
          "tools": [
            {
              "name": "read_file",
              "description": "d",
              "input_schema": { "type": "object" },
              "cache_control": { "type": "ephemeral" },
              "custom": 1
            }
          ],
          "tool_choice": { "type": "auto" }
        }
        """);

        var upstream = FakeAnthropicBridge.Translate(document.RootElement);
        var text = upstream.ToJsonString();

        Assert.DoesNotContain("metadata", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"extra\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"custom\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("top_k", text, StringComparison.Ordinal);
        Assert.Equal("cli-default-session-id", upstream["sessionId"]!.GetValue<string>());
        Assert.Equal(0, upstream["round"]!.GetValue<int>());
        Assert.Equal(1, upstream["temperature"]!.GetValue<int>());
        Assert.Equal("enabled", upstream["thinking"]!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal(10000, upstream["thinking"]!.AsObject()["budget_tokens"]!.GetValue<int>());

        var messages = upstream["messages"]!.AsArray();
        Assert.Equal("sys", messages[0]!.AsObject()["content"]!.GetValue<string>());
        Assert.Equal("ephemeral", messages[0]!.AsObject()["cache_control"]!.AsObject()["type"]!.GetValue<string>());

        var tools = upstream["tools"]!.AsArray();
        var function = tools[0]!.AsObject()["function"]!.AsObject();
        Assert.Equal("read_file", function["name"]!.GetValue<string>());
        Assert.Equal("d", function["description"]!.GetValue<string>());
        Assert.NotNull(function["parameters"]);
    }

    [Fact]
    public void Translate_Rejects_Forced_Tool_Choice()
    {
        using var document = JsonDocument.Parse("""
        {
          "model": "fake-model",
          "max_tokens": 4096,
          "messages": [ { "role": "user", "content": "hi" } ],
          "tools": [ { "name": "read_file", "input_schema": { "type": "object" } } ],
          "tool_choice": { "type": "any" }
        }
        """);

        Assert.Throws<FakeAnthropicBridge.BridgeException>(
            () => FakeAnthropicBridge.Translate(document.RootElement));
    }

    [Fact]
    public void Canonicalize_Ignores_Cache_Control_Directives()
    {
        using var first = Request("a", markerOnSecond: false);
        using var second = Request("a", markerOnSecond: true);

        var firstUpstream = FakeAnthropicBridge.Translate(first.RootElement);
        var secondUpstream = FakeAnthropicBridge.Translate(second.RootElement);

        Assert.Equal(FakeAnthropicBridge.Canonicalize(firstUpstream),
            FakeAnthropicBridge.Canonicalize(secondUpstream));
    }

    private static JsonDocument Request(string prompt, bool markerOnSecond)
    {
        var firstMarker = markerOnSecond ? "" : """
            , "cache_control": { "type": "ephemeral" }
            """;
        var secondMarker = markerOnSecond ? """
            , "cache_control": { "type": "ephemeral" }
            """ : "";
        return JsonDocument.Parse($$"""
        {
          "model": "fake-model",
          "max_tokens": 4096,
          "messages": [
            { "role": "user", "content": [
              { "type": "text", "text": "{{prompt}}"{{firstMarker}} },
              { "type": "text", "text": "tail"{{secondMarker}} }
            ] }
          ]
        }
        """);
    }
}
