using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-5 C-09：TaskRunner 流式读取并按上限保留头尾（不全量读入），超时 / CronPrecheck 超时
/// 后读取任务与管道收尾无残留。
/// </summary>
public sealed class B2cTaskRunnerTests : IDisposable
{
    private readonly string _root;

    public B2cTaskRunnerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-b2c-taskrunner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        var inputDir = TaskRunner.ResolveInputDir(_root);
        try { if (Directory.Exists(inputDir)) Directory.Delete(inputDir, true); } catch (Exception) { /* 测试清理 */ }
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    private string WriteScript(string name, string body)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, body, new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public async Task Large_Output_Is_Streamed_And_Truncated_With_Head_Tail()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = WriteScript("big.ps1",
            "$line = 'h' * 64 + 'x' * 200000 + 't' * 64\n" +
            "for ($i = 0; $i -lt 40; $i++) { [Console]::Out.WriteLine($line) }\n");
        var runner = new TaskRunner(_root);
        var result = await runner.RunCommandAsync(script,
            new TaskRunOptions(MaxLogBytes: 4096, LogLabel: "b2c-big"));

        Assert.True(result.Ok, result.Error);
        // 总量 ~8 MB，输出只持有头和尾（各约一半上限）加截断标记，不会全量读入。
        Assert.True(result.Output.Length <= 4200, $"output length={result.Output.Length}");
        Assert.Contains("h", result.Output);
        Assert.Contains("t", result.Output);
        Assert.Contains("已截断中间", result.Output);
        Assert.Equal(0, TaskRunner.OutstandingPumpsForTest);
        var validation = Path.Combine(_root, ".chatacp", "validation");
        var logPath = Path.Combine(validation, "last.log");
        Assert.True(File.Exists(logPath));
        Assert.True(new FileInfo(logPath).Length <= 6000, $"log bytes={new FileInfo(logPath).Length}");
    }

    [Fact]
    public async Task Timeout_Kills_Process_And_Leaves_No_Outstanding_Pumps()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = WriteScript("sleep.ps1", "Start-Sleep -Seconds 30\n");
        var runner = new TaskRunner(_root);
        var sw = Stopwatch.StartNew();
        var result = await runner.RunCommandAsync(script, new TaskRunOptions(TimeoutMs: 800));
        sw.Stop();
        Assert.False(result.Ok);
        Assert.Contains("超时", result.Error ?? "");
        Assert.True(sw.Elapsed.TotalSeconds < 12, $"elapsed={sw.Elapsed.TotalSeconds:0.0}s");
        var deadline = Environment.TickCount64 + 2000;
        while (TaskRunner.OutstandingPumpsForTest > 0 && Environment.TickCount64 < deadline)
            await Task.Delay(20);
        Assert.Equal(0, TaskRunner.OutstandingPumpsForTest);
    }

    [Fact]
    public async Task CronPrecheck_Timeout_Waits_Reads_And_Leaves_No_Outstanding_Drains()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sw = Stopwatch.StartNew();
        var code = await CronPrecheck.RunAsync("Start-Sleep -Seconds 30", timeoutMs: 1000);
        sw.Stop();
        Assert.Equal(-1, code);
        Assert.True(sw.Elapsed.TotalSeconds < 12, $"elapsed={sw.Elapsed.TotalSeconds:0.0}s");
        var deadline = Environment.TickCount64 + 2000;
        while (CronPrecheck.OutstandingDrainsForTest > 0 && Environment.TickCount64 < deadline)
            await Task.Delay(20);
        Assert.Equal(0, CronPrecheck.OutstandingDrainsForTest);
    }

    [Fact]
    public void Cron_RunOptions_Use_Validation_Budget()
    {
        var validation = new ValidationSettings(true, "script", "", "echo hi", 12_345, 4096);
        var env = new Dictionary<string, string> { ["A"] = "1" };
        var options = AutomationService.BuildCronRunOptions(
            validation, "job-1", 7, "primary text", "primaryOutput", env);
        Assert.Equal(12_345, options.TimeoutMs);
        Assert.Equal(4096, options.MaxLogBytes);
        Assert.Equal("primary text", options.InputText);
        Assert.Equal("job-1", options.InputLabel);
        Assert.Equal("cron-job-1", options.LogLabel);
        Assert.Equal("1", options.ExtraEnv!["A"]);

        var literal = AutomationService.BuildCronRunOptions(
            validation, "job-2", null, "primary", "literal", env);
        Assert.Null(literal.InputText);
    }
}
