using ChatACP.WorkerServer.Core;
using Xunit;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// 7) 导出：命名 <duty>-sv-<UTCstamp>.md（毫秒冲突 +1ms）、每 duty 只数 -sv- 文件保留 5 份、
//    内容结构（剔除 duty 前缀、CRLF 归一、元信息 + Written files + 每轮 User/Assistant）。
public class ExportTests : IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    public void Dispose() => _h.Dispose();

    private string ExportDir => Path.Combine(_h.WorkspacePath, ".vscode", "workers");

    [Fact]
    public async Task Export_CompactMarkdown_NameAndContent()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Designer);
        await _h.Service.SendAsync(new WorkersToolArgs
        {
            Mode = "send", WorkerId = w.WorkerId, Text = "  design the flow  ", Wait = true, NotifyMode = "none",
        }, _h.McpPrimary());

        var file = Assert.Single(Directory.GetFiles(ExportDir));
        Assert.StartsWith("designer-sv-", Path.GetFileName(file));
        Assert.EndsWith(".md", file);
        var md = File.ReadAllText(file);
        Assert.Contains("# ChatACP Worker Session — Designer", md);
        Assert.Contains("- duty: designer", md);
        Assert.Contains($"- workerId: {w.WorkerId}", md);
        Assert.Contains("- agentName: echo", md);
        Assert.Contains("- status: idle", md);
        Assert.Contains("- turns: 1", md);
        Assert.DoesNotContain("[ChatACP Worker", md); // duty 注入前缀被剔除
        Assert.Contains("design the flow", md);
        Assert.Contains("## User", md);
        Assert.Contains("## Assistant", md);
        Assert.Contains("echo:", md);
        // UTC stamp 无 Windows 非法字符
        var stamp = Path.GetFileName(file)["designer-sv-".Length..^3];
        Assert.DoesNotContain(":", stamp);
        Assert.DoesNotContain(".", stamp);
    }

    [Fact]
    public async Task Export_RetentionKeepsFivePerDuty_CountingOnlySvFiles()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Developer);
        Directory.CreateDirectory(ExportDir);
        // 干扰文件：同前缀但无 -sv- 段 —— server prune 只数 -sv- 文件（两版互不越界）
        await File.WriteAllTextAsync(Path.Combine(ExportDir, "developer-old-local.md"), "plugin export");
        await File.WriteAllTextAsync(Path.Combine(ExportDir, "reviewer-sv-2020-01-01-00-00-00-000Z.md"), "other duty");

        var exportPaths = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            var data = await _h.Service.SendAsync(new WorkersToolArgs
            {
                Mode = "send", WorkerId = w.WorkerId, Text = $"turn {i}", Wait = true, NotifyMode = "none",
            }, _h.McpPrimary());
            Assert.NotNull(data.ExportPath);
            exportPaths.Add(data.ExportPath!);
        }
        // 前两份（最旧）被 prune，最新 5 份保留
        Assert.False(File.Exists(exportPaths[0]));
        Assert.False(File.Exists(exportPaths[1]));
        foreach (var path in exportPaths.Skip(2))
            Assert.True(File.Exists(path), $"expected kept: {path}");
        var svFiles = Directory.GetFiles(ExportDir, "developer-sv-*.md");
        Assert.Equal(5, svFiles.Length);
        // 非 -sv- 干扰文件与其它 duty 的 -sv- 文件不受影响
        Assert.True(File.Exists(Path.Combine(ExportDir, "developer-old-local.md")));
        Assert.True(File.Exists(Path.Combine(ExportDir, "reviewer-sv-2020-01-01-00-00-00-000Z.md")));
    }

    [Fact]
    public void Stamp_UniqueOnCollision()
    {
        var s1 = WorkerService.DutyExportStamp(1_700_000_000_000);
        Assert.Equal(s1, WorkerService.DutyExportStamp(1_700_000_000_000));
        Assert.NotEqual(s1, WorkerService.DutyExportStamp(1_700_000_000_001));
    }

    [Fact]
    public void CompactBody_Normalizes()
    {
        Assert.Equal("a\n\nb", WorkerService.CompactBody("a\r\n\r\n\r\n\r\nb  \t"));
        Assert.Equal(" x", WorkerService.CompactBody("\n\n x \n\n")); // TS 仅裁行尾空白与首尾空行
    }
}
