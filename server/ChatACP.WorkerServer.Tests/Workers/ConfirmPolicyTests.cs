using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Workers;

// B4：confirmPolicy / confirmPatterns 匹配层。覆盖默认档、glob、正则、对象写法、
// 「拒绝优先」与坏正则兜底（坏规则不得变成自动放行）。
public class ConfirmPolicyTests
{
    private static JsonArray Rules(params string[] items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add(item);
        return array;
    }

    [Fact]
    public void EmptyConfig_Asks()
    {
        var policy = ConfirmPolicy.Parse(null, null);
        Assert.Equal(ConfirmVerdict.Ask, policy.Decide("Write", "写文件", @"D:\ws\a.txt"));
        Assert.Equal(0, policy.RuleCount);
    }

    [Fact]
    public void AllowGlob_MatchesToolNameCaseInsensitive()
    {
        var policy = ConfirmPolicy.Parse("ask", Rules("allow:read*"));
        Assert.Equal(ConfirmVerdict.Allow, policy.Decide("ReadFile", "读取", null));
        Assert.Equal(ConfirmVerdict.Ask, policy.Decide("WriteFile", "写入", null));
    }

    [Fact]
    public void DenyWins_OverBroadAllow()
    {
        var policy = ConfirmPolicy.Parse("ask", Rules("allow:*", "deny:*rm -rf*"));
        Assert.Equal(ConfirmVerdict.Allow, policy.Decide("Read", "读取", null));
        Assert.Equal(ConfirmVerdict.Deny, policy.Decide("Bash", "rm -rf /tmp/x", null));
    }

    [Fact]
    public void RegexRule_MatchesPathCandidate()
    {
        var policy = ConfirmPolicy.Parse("ask", Rules(@"deny:re:.*\.env$"));
        Assert.Equal(ConfirmVerdict.Deny, policy.Decide("Write", "写文件", @"D:\ws\app.env"));
        Assert.Equal(ConfirmVerdict.Ask, policy.Decide("Write", "写文件", @"D:\ws\app.cs"));
    }

    [Fact]
    public void ObjectRule_WithActionAndRegex()
    {
        var patterns = new JsonArray
        {
            new JsonObject { ["pattern"] = "^Terminal$", ["action"] = "deny", ["regex"] = true },
            new JsonObject { ["pattern"] = "Read*", ["action"] = "allow" },
        };
        var policy = ConfirmPolicy.Parse("ask", patterns);
        Assert.Equal(ConfirmVerdict.Deny, policy.Decide("Terminal"));
        Assert.Equal(ConfirmVerdict.Allow, policy.Decide("ReadFile"));
        Assert.Equal(ConfirmVerdict.Ask, policy.Decide("WriteFile"));
        Assert.Equal(2, policy.RuleCount);
    }

    [Fact]
    public void DefaultPolicy_Allow_And_Deny()
    {
        Assert.Equal(ConfirmVerdict.Allow, ConfirmPolicy.Parse("auto", null).Decide("Write"));
        Assert.Equal(ConfirmVerdict.Deny, ConfirmPolicy.Parse("never", null).Decide("Write"));
        Assert.Equal(ConfirmVerdict.Ask, ConfirmPolicy.Parse("nonsense", null).Decide("Write"));
    }

    [Fact]
    public void AskRule_OverridesDefaultAllow()
    {
        var policy = ConfirmPolicy.Parse("allow", Rules("ask:write*"));
        Assert.Equal(ConfirmVerdict.Allow, policy.Decide("ReadFile"));
        // 显式 ask 规则压过默认 allow：写操作仍要用户确认。
        Assert.Equal(ConfirmVerdict.Ask, policy.Decide("WriteFile"));
    }

    [Fact]
    public void BadRegex_IsDropped_NotAutoAllowed()
    {
        var policy = ConfirmPolicy.Parse("ask", Rules(@"allow:re:([a-z"));
        Assert.Equal(ConfirmVerdict.Ask, policy.Decide("Write"));
        Assert.Equal(0, policy.RuleCount);
    }

    [Fact]
    public void Explain_ReportsMatchedRule()
    {
        var policy = ConfirmPolicy.Parse("ask", Rules("deny:write*"));
        var (verdict, reason) = policy.Explain("WriteFile", "写文件");
        Assert.Equal(ConfirmVerdict.Deny, verdict);
        Assert.Contains("deny:write*", reason);
        Assert.Contains("WriteFile", reason);

        var (fallback, why) = policy.Explain("ReadFile");
        Assert.Equal(ConfirmVerdict.Ask, fallback);
        Assert.Equal("default:ask", why);
    }
}
