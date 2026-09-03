using System.Security.Cryptography;
using System.Text;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

public class AgentTypeTests
{
    // ───────────────────────── detectAgentType ─────────────────────────

    [Theory]
    [InlineData("grok", "grok")]
    [InlineData("grok.exe", "grok")]
    [InlineData("C:\\Program Files\\grok-build\\grok.exe", "grok")]
    [InlineData("grok-0.2.99", "grok")]
    [InlineData("Grok.CMD", "grok")]
    [InlineData("reasonix", "reasonix")]
    [InlineData("reasonix.cmd", "reasonix")]
    [InlineData("/usr/local/bin/reasonix", "reasonix")]
    [InlineData("myflicker", "myflicker")]
    [InlineData("myflicker.cmd", "myflicker")]
    [InlineData("node", "generic")]
    [InlineData("dsh", "generic")]
    [InlineData("", "generic")]
    public void DetectAgentType_KnownCommands(string command, string expected)
    {
        Assert.Equal(expected, AgentType.DetectAgentType(command));
    }

    // ───────────────────────── approvalModeToPolicy ─────────────────────────

    [Theory]
    [InlineData("auto", "allowAll")]
    [InlineData("yolo", "allowAll")]
    [InlineData("dontAsk", "allowAll")]
    [InlineData("DONTASK", "allowAll")]
    [InlineData(" ask ", "ask")]
    [InlineData("default", "ask")]
    [InlineData("plan", "ask")]
    [InlineData("autoEdit", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ApprovalModeToPolicy_Mapping(string? mode, string? expected)
    {
        Assert.Equal(expected, AgentType.ApprovalModeToPolicy(mode));
    }

    // ───────────────────────── buildAgentArgs ─────────────────────────

    [Fact]
    public void BuildAgentArgs_PassesThroughCleanArgs()
    {
        var args = AgentType.BuildAgentArgs(["agent", "stdio", "--model=fast"]);
        Assert.Equal(["agent", "stdio", "--model=fast"], args);
    }

    [Fact]
    public void BuildAgentArgs_FlattensJoinedCommandTokens()
    {
        var args = AgentType.BuildAgentArgs(["agent stdio"]);
        Assert.Equal(["agent", "stdio"], args);
    }

    [Fact]
    public void BuildAgentArgs_KeepsPathsWithSpacesAndQuotedValues()
    {
        var args = AgentType.BuildAgentArgs(
        [
            @"C:\Program Files\agent\app.exe",
            "--name=\"my agent\"",
            "--flag=value with spaces",
        ]);
        Assert.Equal(
        [
            @"C:\Program Files\agent\app.exe",
            "--name=\"my agent\"",
            "--flag=value with spaces",
        ], args);
    }

    [Fact]
    public void BuildAgentArgs_SkipsEmptyTokens()
    {
        var args = AgentType.BuildAgentArgs(["", "agent", "", "stdio"]);
        Assert.Equal(["agent", "stdio"], args);
    }

    // ───────────────────────── per-worker token ─────────────────────────

    [Fact]
    public void WorkerToken_HmacSha256_HexLowercase()
    {
        var token = WorkerToken.DeriveWorkerToken("s3cret", "w_ab12cd34");
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("s3cret"));
        var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes("w_ab12cd34"))).ToLowerInvariant();
        Assert.Equal(expected, token);
        Assert.Equal(64, token.Length);
        Assert.Equal(token, token.ToLowerInvariant());
    }
}

public class WorkerServerExceptionTests
{
    [Fact]
    public void Exception_Carries_Code()
    {
        var ex = new WorkerServerException(ErrorCodes.Cancelled, "cancelled by user");
        Assert.Equal(ErrorCodes.Cancelled, ex.Code);
        Assert.Equal("cancelled by user", ex.Message);
    }
}
