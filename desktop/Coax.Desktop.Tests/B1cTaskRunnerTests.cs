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
/// B1-C / B1-4-6：TaskRunner 验证日志原子串行写、失败原因带路径，脚本输入文件迁到
/// <c>%LOCALAPPDATA%/Coax/validation-input/&lt;工作区哈希&gt;</c> 并受数量 / 总量上限治理。
/// </summary>
public sealed class B1cTaskRunnerTests : IDisposable
{
    private readonly string _root;

    public B1cTaskRunnerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-b1c-taskrunner-" + Guid.NewGuid().ToString("N"));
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
    public async Task Input_File_Moves_Out_Of_Workspace_And_Is_Readable_By_Script()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = WriteScript("capture.ps1",
            "[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'captured.txt'), [IO.File]::ReadAllText($env:CHATACP_PRIMARY_OUTPUT_FILE))\n" +
            "[Console]::Out.WriteLine('captured')\n");
        var runner = new TaskRunner(_root);
        var result = await runner.RunCommandAsync(script, new TaskRunOptions(
            InputText: "primary 正文", InputLabel: "probe", LogLabel: "cron-input"));

        Assert.True(result.Ok, result.Error);
        var validation = Path.Combine(_root, ".chatacp", "validation");
        Assert.True(File.Exists(Path.Combine(validation, "last.log")));
        Assert.True(File.Exists(result.LogPath));
        Assert.Empty(Directory.GetFiles(validation, "primary-input-*.txt"));

        var inputDir = TaskRunner.ResolveInputDir(_root);
        var inputs = Directory.GetFiles(inputDir, "primary-input-*.txt");
        Assert.Single(inputs);
        Assert.StartsWith(Path.GetFullPath(inputDir), Path.GetFullPath(inputs[0]));
        Assert.Equal("primary 正文", File.ReadAllText(Path.Combine(_root, "captured.txt")));
        Assert.Equal("primary 正文", File.ReadAllText(inputs[0]));
    }

    [Fact]
    public async Task Input_Dir_Cleanup_Keeps_File_Count_Cap_And_Removes_Oldest()
    {
        if (!OperatingSystem.IsWindows()) return;
        var inputDir = TaskRunner.ResolveInputDir(_root);
        Directory.CreateDirectory(inputDir);
        var now = DateTime.UtcNow;
        var dummies = new List<string>();
        for (var i = 0; i < 25; i++)
        {
            var path = Path.Combine(inputDir, $"primary-input-old-{i:D2}-20260101-000000-000.txt");
            File.WriteAllText(path, new string('x', 16), new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, now.AddMinutes(-(i + 1)));
            dummies.Add(path);
        }

        var script = WriteScript("noop.ps1", "[Console]::Out.WriteLine('ok')\n");
        var result = await new TaskRunner(_root).RunCommandAsync(script,
            new TaskRunOptions(InputText: "body", InputLabel: "cap", LogLabel: "cron-cap"));
        Assert.True(result.Ok, result.Error);

        var files = Directory.GetFiles(inputDir, "primary-input-*.txt");
        Assert.True(files.Length <= TaskRunner.InputDirMaxFiles, $"files={files.Length}");
        // mtime 越靠前（索引越大）越旧：25 + 1 个新文件 → 删掉最旧的 6 个（19..24）。
        for (var i = 19; i < 25; i++) Assert.False(File.Exists(dummies[i]), $"dummy {i} should be removed");
        Assert.True(File.Exists(dummies[0]));
    }

    [Fact]
    public async Task AttachLog_Concurrent_Tasks_Keep_Archives_And_One_Complete_LastLog()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = WriteScript("mark.ps1", "[Console]::Out.WriteLine($env:COAX_MARKER)\n");
        var runner = new TaskRunner(_root);
        var labels = Enumerable.Range(0, 5).Select(i => $"cron-job-{i}").ToArray();
        var tasks = labels.Select((label, i) => runner.RunCommandAsync(script, new TaskRunOptions(
            ExtraEnv: new Dictionary<string, string> { ["COAX_MARKER"] = $"MARKER-{i}" },
            LogLabel: label))).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.Ok, r.Error));
        var validation = Path.Combine(_root, ".chatacp", "validation");
        Assert.Empty(Directory.GetFiles(validation, "*.tmp-*"));
        var lastPath = Path.Combine(validation, "last.log");
        var last = File.ReadAllText(lastPath);
        Assert.StartsWith("[chatacp] validation start ", last);
        Assert.Contains("[chatacp] durationMs=", last);

        var archives = Directory.GetFiles(validation, "cron-job-*.log");
        Assert.Equal(5, archives.Length);
        var archiveContents = archives.Select(File.ReadAllText).ToList();
        Assert.Contains(last, archiveContents);
        for (var i = 0; i < 5; i++)
        {
            var matching = archiveContents.Single(c => c.Contains($"MARKER-{i}"));
            Assert.StartsWith("[chatacp] validation start ", matching);
        }
    }

    [Fact]
    public async Task AttachLog_Failure_Logs_Path_And_Exception_Message()
    {
        if (!OperatingSystem.IsWindows()) return;
        // .chatacp 被文件占住：validation 目录建不出来 → 写日志失败，消息含路径与异常文本。
        File.WriteAllText(Path.Combine(_root, ".chatacp"), "not a directory", new UTF8Encoding(false));
        var script = WriteScript("ok.ps1", "[Console]::Out.WriteLine('ok')\n");
        var logs = new List<string>();
        var runner = new TaskRunner(_root, logs.Add);
        var result = await runner.RunCommandAsync(script, new TaskRunOptions(LogLabel: "cron-fail"));

        Assert.True(result.Ok);
        Assert.Null(result.LogPath);
        Assert.Contains(logs, l => l.Contains("写入验证日志失败") && l.Contains("last.log"));
    }
}
