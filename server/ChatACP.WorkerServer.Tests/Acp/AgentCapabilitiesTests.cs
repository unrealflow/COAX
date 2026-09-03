using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

/// <summary>
/// ParseAgentCapabilities 能力位解析（对齐 agent.ts 语义）：
/// loadSession 读顶层布尔；sessionCapabilities.list/resume 键存在即支持（空对象 {} 也算）；
/// logout 读 auth.logout；promptCapabilities 布尔。
/// </summary>
public class AgentCapabilitiesTests
{
    private static AgentCapabilities Parse(string json)
        => AgentManager.ParseAgentCapabilities(JsonNode.Parse(json) as JsonObject);

    // ───────────────────── grok 形态（真实 initialize 返回） ─────────────────────

    [Fact]
    public void Parse_GrokShape_TopLevelLoadSessionAndEmptyObjectSessionCaps()
    {
        var caps = Parse("""
            {
              "loadSession": true,
              "promptCapabilities": { "image": false, "audio": false, "embeddedContext": true },
              "mcpCapabilities": { "http": true, "sse": true },
              "sessionCapabilities": { "list": {}, "resume": {}, "close": {} },
              "auth": {}
            }
            """);

        Assert.True(caps.LoadSession);          // 顶层 loadSession: true
        Assert.True(caps.SessionList == true);  // sessionCapabilities.list 空对象键存在
        Assert.True(caps.SessionResume == true);
        Assert.False(caps.PromptImage);
        Assert.False(caps.PromptAudio);
        Assert.True(caps.PromptEmbeddedContext);
        Assert.False(caps.SessionLogout == true); // auth 无 logout 键
    }

    [Fact]
    public void Parse_GrokShape_LoadSessionFalseWhenTopLevelMissing()
    {
        var caps = Parse("""
            {
              "sessionCapabilities": { "list": {}, "resume": {} },
              "auth": {}
            }
            """);

        Assert.False(caps.LoadSession);
        Assert.True(caps.SessionList == true);
        Assert.True(caps.SessionResume == true);
    }

    [Fact]
    public void Parse_GrokShape_LogoutFromAuthKeyPresence()
    {
        var caps = Parse("""
            {
              "loadSession": true,
              "sessionCapabilities": {},
              "auth": { "logout": {} }
            }
            """);

        Assert.True(caps.SessionLogout == true); // auth.logout 空对象键存在
    }

    // ───────────────────── echo-agent 形态（布尔 true） ─────────────────────

    [Fact]
    public void Parse_EchoShape_BooleanCapabilities()
    {
        var caps = Parse("""
            {
              "loadCapabilities": { "loadSession": true },
              "sessionCapabilities": { "list": true, "resume": true, "load": true }
            }
            """);

        Assert.True(caps.LoadSession);          // loadCapabilities.loadSession 布尔 true
        Assert.True(caps.SessionList == true);
        Assert.True(caps.SessionResume == true);
    }

    // ───────────────────── sessionCapabilities.load 键存在（向后兼容） ─────────────────────

    [Fact]
    public void Parse_SessionCapsLoadKeyPresence_LoadSessionTrue()
    {
        // 无顶层 loadSession、无 loadCapabilities.loadSession，仅 sessionCapabilities.load
        // 键存在（非布尔空对象）——验证 LoadSession 第三源 OR 分支独立生效。
        var caps = Parse("""
            {
              "sessionCapabilities": { "load": {}, "list": true, "resume": true }
            }
            """);

        Assert.True(caps.LoadSession);
        Assert.True(caps.SessionList == true);
        Assert.True(caps.SessionResume == true);
    }

    [Fact]
    public void Parse_SessionCapsLoadMissing_LoadSessionFalse()
    {
        // 三源均缺 → LoadSession 必须为 false（防第三源 OR 分支过度放宽）。
        var caps = Parse("""
            {
              "sessionCapabilities": { "list": true }
            }
            """);

        Assert.False(caps.LoadSession);
        Assert.True(caps.SessionList == true);
    }

    // ───────────────────── 缺省 / null ─────────────────────

    [Fact]
    public void Parse_NullCaps_AllDefaults()
    {
        var caps = AgentManager.ParseAgentCapabilities(null);

        Assert.False(caps.LoadSession);
        Assert.True(caps.SessionList == null);
        Assert.True(caps.SessionResume == null);
        Assert.False(caps.PromptImage);
        Assert.False(caps.PromptAudio);
        Assert.False(caps.PromptEmbeddedContext);
    }

    [Fact]
    public void Parse_EmptyCaps_AllDefaults()
    {
        var caps = Parse("{}");

        Assert.False(caps.LoadSession);
        Assert.True(caps.SessionList == null);
        Assert.True(caps.SessionResume == null);
        Assert.True(caps.SessionLogout == null);
    }
}
