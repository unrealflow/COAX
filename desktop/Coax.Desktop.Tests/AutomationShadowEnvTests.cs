using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 自动化子进程的影子仓库坐标（todo-0772bf7c）：env 必须与 TurnHistoryService 同一套路径，
/// 非 Git 工作区 / 影子仓库未建立时 CHATACP_SHADOW_AVAILABLE=0。
/// </summary>
public sealed class AutomationShadowEnvTests
{
    [Fact]
    public void RootFor_MatchesServiceRootAndNormalizesSeparators()
    {
        var workspace = NewWorkspace();
        try
        {
            using var history = new TurnHistoryService(workspace, _ => { });
            Assert.Equal(TurnHistoryService.RootFor(workspace), history.Root);
            Assert.Equal(TurnHistoryService.RootFor(workspace + Path.DirectorySeparatorChar), history.Root);
        }
        finally
        {
            DeleteTree(workspace);
        }
    }

    [Fact]
    public async Task TurnJob_InjectsShadowCoordinates_WhenShadowRepoExists()
    {
        if (!OperatingSystem.IsWindows()) return;
        var workspace = NewWorkspace();
        var shadowRoot = TurnHistoryService.RootFor(workspace);
        try
        {
            Directory.CreateDirectory(Path.Combine(shadowRoot, "shadow.git"));
            File.WriteAllText(Path.Combine(shadowRoot, "state.json"), "{}", Utf8);

            var env = await RunEnvProbeAsync(workspace);
            Assert.Equal(workspace, env["CHATACP_WORKSPACE"]);
            Assert.Equal(shadowRoot, env["CHATACP_TURN_HISTORY_ROOT"]);
            Assert.Equal(Path.Combine(shadowRoot, "shadow.git"), env["CHATACP_SHADOW_GIT"]);
            Assert.Equal(Path.Combine(shadowRoot, "shadow.index"), env["CHATACP_SHADOW_INDEX"]);
            Assert.Equal(Path.Combine(shadowRoot, "state.json"), env["CHATACP_SHADOW_STATE"]);
            Assert.Equal("1", env["CHATACP_SHADOW_AVAILABLE"]);
        }
        finally
        {
            DeleteTree(shadowRoot);
            DeleteTree(workspace);
        }
    }

    [Fact]
    public async Task TurnJob_MarksShadowUnavailable_WhenRepoMissing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var workspace = NewWorkspace();
        var shadowRoot = TurnHistoryService.RootFor(workspace);
        DeleteTree(shadowRoot);
        try
        {
            var env = await RunEnvProbeAsync(workspace);
            Assert.Equal(workspace, env["CHATACP_WORKSPACE"]);
            Assert.Equal(shadowRoot, env["CHATACP_TURN_HISTORY_ROOT"]);
            Assert.Equal("0", env["CHATACP_SHADOW_AVAILABLE"]);
        }
        finally
        {
            DeleteTree(shadowRoot);
            DeleteTree(workspace);
        }
    }

    [Fact]
    public void ComposeFix_UsesDefaultTemplateAndLogPath()
    {
        var prompt = CronAgentPrompt.ComposeFix("job-a", null, 3, @"C:\ws\.chatacp\validation\last.log");
        Assert.Contains("job-a", prompt);
        Assert.Contains("exit code 3", prompt);
        Assert.Contains(@"C:\ws\.chatacp\validation\last.log", prompt);
        Assert.Contains("复检", prompt);
    }

    [Fact]
    public void ComposeFix_SubstitutesCustomTemplateAndAppendsMissingLogPath()
    {
        Assert.Equal("job read C:\\x.log exit 2",
            CronAgentPrompt.ComposeFix("job", "job read {logPath} exit {exitCode}", 2, @"C:\x.log"));

        var appended = CronAgentPrompt.ComposeFix("job", "fix it", 1, @"C:\x.log");
        Assert.Contains("fix it", appended);
        Assert.Contains(@"Log file path: C:\x.log", appended);
    }

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static string NewWorkspace()
    {
        var path = Path.Combine(Path.GetTempPath(), "coax-shadow-env-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return Path.GetFullPath(path);
    }

    private static async Task<Dictionary<string, string>> RunEnvProbeAsync(string workspace)
    {
        var script = Path.Combine(workspace, "env-probe.ps1");
        var output = Path.Combine(workspace, "env.txt");
        File.WriteAllText(script,
            "$keys = @('CHATACP_WORKSPACE','CHATACP_TURN_HISTORY_ROOT','CHATACP_SHADOW_GIT'," +
            "'CHATACP_SHADOW_INDEX','CHATACP_SHADOW_STATE','CHATACP_SHADOW_AVAILABLE')\n" +
            "$lines = @()\n" +
            "foreach ($k in $keys) { $lines += $k + '=' + [Environment]::GetEnvironmentVariable($k, 'Process') }\n" +
            "[IO.File]::WriteAllLines((Join-Path $PSScriptRoot 'env.txt'), $lines, " +
            "[Text.UTF8Encoding]::new($false))\n" +
            "exit 0\n",
            Utf8);

        await using var service = new AutomationService(workspace, _ => { });
        var job = new CronJob("shadow-env-" + Guid.NewGuid().ToString("N"), "", "", true, null, null,
            workspace, "shadow env", Trigger: "turn", Script: script);
        await service.FireTurnJobAsync(job);

        Assert.True(File.Exists(output), "env probe script did not produce env.txt");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(output))
        {
            var at = line.IndexOf('=');
            if (at <= 0) continue;
            result[line[..at]] = line[(at + 1)..];
        }
        return result;
    }

    private static void DeleteTree(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // 清理失败不拦测试：临时目录由系统回收。
        }
    }
}
