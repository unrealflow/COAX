using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// cron agent 段（ChatACP cronScheduler runAgent）：提示词拼装与超时归一。
/// 这里的口径错了会让 agent 收到「看下日志」却不知道看哪份，或者拿错超时。
/// </summary>
public sealed class CronAgentPromptTests
{
    [Fact]
    public void ReplacesLogPathPlaceholder()
    {
        var prompt = CronAgentPrompt.Compose(@"分析 {logPath} 里的失败用例", @"C:\ws\.chatacp\validation\a.log");
        Assert.Equal(@"分析 C:\ws\.chatacp\validation\a.log 里的失败用例", prompt);
        // 已含路径：不再追加提示行。
        Assert.DoesNotContain("Log file path:", prompt);
    }

    [Fact]
    public void AppendsPathWhenTemplateOmitsIt()
    {
        var prompt = CronAgentPrompt.Compose("把失败的测试归类", "/tmp/job.log");
        // 模板里没有 {logPath}：必须补一行，否则 agent 不知道日志在哪。
        Assert.Contains("Log file path: /tmp/job.log", prompt);
        Assert.StartsWith("把失败的测试归类", prompt);
    }

    [Fact]
    public void EmptyLogPathLeavesPromptAlone()
    {
        var prompt = CronAgentPrompt.Compose("做点事 {logPath}", "");
        Assert.Equal("做点事 ", prompt);
    }

    [Fact]
    public void PlaceholderReplacementIsCaseInsensitive()
    {
        Assert.Equal("x path", CronAgentPrompt.Compose("x {LOGPATH}", "path"));
    }

    [Fact]
    public void TimeoutFallsBackToProjectDefault()
    {
        // 与 ChatACP cronScheduler DEFAULT_AGENT_TIMEOUT_MS = 180_000 同值。
        Assert.Equal(180_000, CronAgentPrompt.DefaultTimeoutMs);
        Assert.Equal(180_000, CronAgentPrompt.ResolveTimeout(null));
        Assert.Equal(180_000, CronAgentPrompt.ResolveTimeout(0));
        Assert.Equal(180_000, CronAgentPrompt.ResolveTimeout(-5));
        Assert.Equal(5_000, CronAgentPrompt.ResolveTimeout(5_000));
    }

    [Fact]
    public void ShouldRunRequiresFlagAndTemplate()
    {
        Assert.True(CronAgentPrompt.ShouldRun(true, "go"));
        Assert.False(CronAgentPrompt.ShouldRun(true, "   "));
        Assert.False(CronAgentPrompt.ShouldRun(true, null));
        Assert.False(CronAgentPrompt.ShouldRun(false, "go"));
    }
}
