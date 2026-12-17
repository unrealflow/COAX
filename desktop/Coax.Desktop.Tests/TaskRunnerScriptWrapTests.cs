using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 自动化脚本命令封装（todo 2026-12-17）：Windows 上 .ps1 / .psm1 必须经
/// <c>powershell.exe -NoProfile -ExecutionPolicy Bypass -File</c> 执行，不能让 cmd 走文件关联。
/// </summary>
public sealed class TaskRunnerScriptWrapTests
{
    private const string Prefix = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File ";

    [Fact]
    public void Wrap_ProducesPowerShellCommandForAbsolutePath()
    {
        var wrapped = TaskRunner.WrapPowerShellScript(@"D:\repo\scripts\primary-output.ps1");
        Assert.Equal(Prefix + @"D:\repo\scripts\primary-output.ps1", wrapped);
    }

    [Fact]
    public void Wrap_KeepsQuotedPathWithSpaces()
    {
        var wrapped = TaskRunner.WrapPowerShellScript("\"D:\\my repo\\a b.ps1\"");
        Assert.Equal(Prefix + "\"D:\\my repo\\a b.ps1\"", wrapped);
    }

    [Fact]
    public void Wrap_HandlesPsm1AndCaseInsensitiveExtension()
    {
        Assert.StartsWith(Prefix, TaskRunner.WrapPowerShellScript(@"C:\x\mod.psm1"));
        Assert.StartsWith(Prefix, TaskRunner.WrapPowerShellScript(@"C:\x\UPPER.PS1"));
    }

    [Fact]
    public void Wrap_LeavesNonScriptCommandsAlone()
    {
        Assert.Equal("git status", TaskRunner.WrapPowerShellScript("git status"));
        Assert.Equal("npm test -- --watch", TaskRunner.WrapPowerShellScript("npm test -- --watch"));
        Assert.Equal("powershell.exe -NoProfile -File x.ps1", TaskRunner.WrapPowerShellScript("powershell.exe -NoProfile -File x.ps1"));
        Assert.Equal("echo.ps1.log", TaskRunner.WrapPowerShellScript("echo.ps1.log"));
    }

    [Fact]
    public void Wrap_ResolvesRelativePathAgainstBaseDir()
    {
        var wrapped = TaskRunner.WrapPowerShellScript("scripts\\a.ps1", @"D:\repo");
        Assert.Equal(Prefix + @"D:\repo\scripts\a.ps1", wrapped);
    }

    [Fact]
    public async Task RunCommand_WrapsScriptAndLogsRealCommandLineAndOutput()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(Path.GetTempPath(), "coax-taskrunner-wrap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var script = Path.Combine(root, "probe.ps1");
            File.WriteAllText(script,
                "[Console]::Out.WriteLine('[probe] script-ran')\n" +
                "if ($env:COAX_PROBE_VALUE) { [IO.File]::WriteAllText(" +
                "(Join-Path $PSScriptRoot 'probe-env.txt'), $env:COAX_PROBE_VALUE) }\n",
                new UTF8Encoding(false));

            var runner = new TaskRunner(root);
            var options = new TaskRunOptions(
                InputText: "primary body",
                InputLabel: "probe",
                ExtraEnv: new System.Collections.Generic.Dictionary<string, string>
                {
                    ["COAX_PROBE_VALUE"] = "env-reached",
                },
                LogLabel: "cron-probe-job");

            var result = await runner.RunCommandAsync(script, options);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("[probe] script-ran", result.Output);
            Assert.Equal("env-reached", File.ReadAllText(Path.Combine(root, "probe-env.txt")));

            var log = File.ReadAllText(Path.Combine(root, ".chatacp", "validation", "last.log"));
            Assert.Contains("ExecutionPolicy Bypass -File", log);
            Assert.Contains("[probe] script-ran", log);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 清理失败不拦测试 */ }
        }
    }
}
