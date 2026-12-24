using System.Reflection;
using System.Text.Json.Nodes;
using Coax.Acp;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 多会话连接（worker 标签页）的 mode / configOptions 按会话分桶：
/// 后台会话的上报写入自己的快照，不再覆盖焦点会话的连接级字段。
/// </summary>
public sealed class SessionConfigRoutingTests
{
    [Fact]
    public async Task Mode_And_Config_Are_Per_Session_On_MultiSession_Connection()
    {
        var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = Path.GetTempPath(),
            LeaderEnabled = false,
            MultiSession = true,
        });
        try
        {
            var state = StateOf(session);
            state.SessionId = "s1";

            state.TrackSessionConfig(ModeUpdate("s2", "plan"));
            state.TrackSessionConfig(ConfigUpdate("s2", "reasoning_effort", "high"));
            state.TrackSessionConfig(ModeUpdate("s1", "default"));
            state.TrackSessionConfig(ConfigUpdate("s1", "reasoning_effort", "low"));

            Assert.Equal("default", state.ModeIdForSession("s1"));
            Assert.Equal("plan", state.ModeIdForSession("s2"));
            Assert.Equal("low", Assert.Single(state.ConfigOptionsForSession("s1")).CurrentValue);
            Assert.Equal("high", Assert.Single(state.ConfigOptionsForSession("s2")).CurrentValue);

            // 连接级字段只跟随焦点会话（s1），不被后到达的后台会话覆盖。
            Assert.Equal("default", state.CurrentModeId);
            Assert.Equal("low", Assert.Single(state.ConfigOptions).CurrentValue);
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static GrokUpdate ModeUpdate(string sessionId, string modeId) => new(
        GrokUpdateKind.CurrentModeUpdate,
        "current_mode_update",
        sessionId,
        null,
        null,
        [],
        new JsonObject { ["currentModeId"] = modeId },
        new JsonObject());

    private static GrokUpdate ConfigUpdate(string sessionId, string id, string value) => new(
        GrokUpdateKind.ConfigOptionUpdate,
        "config_option_update",
        sessionId,
        null,
        null,
        [],
        new JsonObject
        {
            ["configOptions"] = new JsonArray(new JsonObject
            {
                ["id"] = id,
                ["currentValue"] = value,
                ["options"] = new JsonArray(value),
            }),
        },
        new JsonObject());

    private static GrokSessionState StateOf(GrokSession session) =>
        (GrokSessionState)typeof(GrokSession)
            .GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;
}
