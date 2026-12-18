using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-A：agent 侧 <c>--always-approve</c> 改为显式策略——会话 / 启动 / worker 选项默认不传，
/// 窗口保留 <c>!ApprovalAskMode</c> 显式控制，worker 自动批准仍由 PermissionSelector 承担。
/// </summary>
public sealed class AlwaysApproveDefaultTests
{
    [Fact]
    public void LaunchProfile_Does_Not_Add_Flag_By_Default()
    {
        var profile = GrokLaunchProfile.Create(new GrokLaunchOptions
        {
            Cwd = Path.GetTempPath(),
            ExecutablePath = "grok",
        });

        Assert.DoesNotContain("--always-approve", profile.Args);
        Assert.Equal("stdio", profile.Args[^1]);
    }

    [Fact]
    public void LaunchProfile_Adds_Flag_Only_When_Explicitly_Enabled()
    {
        // 窗口策略：ApprovalAskMode=false 时显式开启，true 时关闭。
        var autoProfile = GrokLaunchProfile.Create(new GrokLaunchOptions
        {
            Cwd = Path.GetTempPath(),
            ExecutablePath = "grok",
            AlwaysApprove = !false,
        });
        var askProfile = GrokLaunchProfile.Create(new GrokLaunchOptions
        {
            Cwd = Path.GetTempPath(),
            ExecutablePath = "grok",
            AlwaysApprove = !true,
        });

        Assert.Contains("--always-approve", autoProfile.Args);
        Assert.DoesNotContain("--always-approve", askProfile.Args);
    }

    [Fact]
    public void Verbatim_CommandOverride_Is_Unaffected_By_AlwaysApprove()
    {
        var profile = GrokLaunchProfile.Create(new GrokLaunchOptions
        {
            Cwd = Path.GetTempPath(),
            CommandOverride = "kimi",
            ArgsOverride = ["acp"],
            AlwaysApprove = true,
        });
        Assert.Equal("kimi", profile.Command);
        Assert.Equal(["acp"], profile.Args);
    }

    [Fact]
    public void Session_And_Worker_Options_Default_To_No_AlwaysApprove()
    {
        Assert.False(new GrokSessionOptions { Cwd = Path.GetTempPath() }.AlwaysApprove);
        Assert.False(new GrokLaunchOptions { Cwd = Path.GetTempPath() }.AlwaysApprove);
        Assert.False(new WorkerPoolOptions { Cwd = Path.GetTempPath() }.AlwaysApprove);
    }

    [Fact]
    public async Task Worker_PermissionSelector_Still_Always_Approves()
    {
        var request = GrokPermissionRequest.Parse(new JsonObject
        {
            ["sessionId"] = "s1",
            ["toolCall"] = new JsonObject { ["toolCallId"] = "tc-1", ["title"] = "run" },
            ["options"] = new JsonArray(
                new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow once", ["kind"] = "allow_once" },
                new JsonObject { ["optionId"] = "deny", ["name"] = "Deny", ["kind"] = "reject_once" }),
        });
        Assert.Equal("allow_once", await WorkerPool.SelectWorkerPermission(request));
    }
}
