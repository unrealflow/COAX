using System;
using System.IO;
using System.Text.Json.Nodes;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// <see cref="SuperagentPolicy"/>：默认开启、只改 <c>agents.json</c> 的 <c>superagent</c> 段（同 TodoPolicy 范式）。
/// 用 <c>CHATACP_HOME</c> 重定向到临时 home，不触碰用户配置。
/// </summary>
public sealed class SuperagentPolicyTests : IDisposable
{
    private readonly string? _previousHome;
    private readonly string _home;

    public SuperagentPolicyTests()
    {
        _previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        _home = Path.Combine(Path.GetTempPath(), "coax-superagent-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("CHATACP_HOME", _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CHATACP_HOME", _previousHome);
        try { Directory.Delete(_home, true); } catch (Exception) { }
    }

    [Fact]
    public void Missing_Config_Defaults_To_Enabled_Without_Model()
    {
        var settings = SuperagentPolicy.Read();
        Assert.True(settings.Enabled);
        Assert.Null(settings.ModelKey);
    }

    [Fact]
    public void Saves_Only_The_Superagent_Section()
    {
        var path = Path.Combine(_home, "agents.json");
        File.WriteAllText(path, """{"theme":{"pack":"x"},"todo":{"enabled":false}}""");

        SuperagentPolicy.SaveModel("https://api.anthropic.com|claude-x");
        SuperagentPolicy.SaveEnabled(false);

        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal("x", root["theme"]!["pack"]!.GetValue<string>());
        Assert.False(root["todo"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("https://api.anthropic.com|claude-x", root["superagent"]!["model"]!.GetValue<string>());
        Assert.False(root["superagent"]!["enabled"]!.GetValue<bool>());

        var read = SuperagentPolicy.Read();
        Assert.False(read.Enabled);
        Assert.Equal("https://api.anthropic.com|claude-x", read.ModelKey);
    }

    [Fact]
    public void Blank_Model_Is_Treated_As_Unset()
    {
        var path = Path.Combine(_home, "agents.json");
        File.WriteAllText(path, """{"superagent":{"model":"   "}}""");
        Assert.Null(SuperagentPolicy.Read().ModelKey);
        Assert.True(SuperagentPolicy.Read().Enabled);
    }
}
