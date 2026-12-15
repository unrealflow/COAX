using System;
using System.IO;
using System.Linq;
using System.Text;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>回报文档：只取最后一个 UserRow 到末尾、文件名、2 MB 上限与 50 份轮转。</summary>
public sealed class SuperagentReportWriterTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(),
        "coax-superagent-report-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_workspace, true); } catch (Exception) { }
    }

    [Fact]
    public void Slices_From_The_Last_User_Turn_And_Writes_Markdown()
    {
        TranscriptRow[] rows =
        {
            new UserRow("旧问题"),
            new AssistantRow("旧回答"),
            new UserRow("新问题"),
            new ToolRow("call-1", "read_file", "read", "read_file"),
            new AssistantRow("新回答"),
        };
        var turn = new DispatchedTurn
        {
            Workspace = _workspace,
            LocalId = "session-1",
            SessionId = "sess-abc",
            Title = "修登录",
            TurnSeq = 3,
            EndedAt = DateTimeOffset.UtcNow,
            Status = DispatchedTurnStatus.Completed,
            LastAssistant = "新回答",
        };

        var report = new SuperagentReportWriter().Write(_workspace, turn, rows);
        Assert.True(File.Exists(report.Path));
        Assert.EndsWith("sess-abc-3.md", report.Path);
        var text = File.ReadAllText(report.Path);
        Assert.Contains("## 最后一回合", text);
        Assert.Contains("## 👤 user", text);
        Assert.Contains("新问题", text);
        Assert.Contains("新回答", text);
        Assert.Contains("结束状态：完成", text);
        Assert.DoesNotContain("旧问题", text);
        Assert.DoesNotContain("旧回答", text);
    }

    [Fact]
    public void Old_Files_Are_Rotated_To_Fifty()
    {
        var directory = Path.Combine(_workspace, ".wci", "superagent", "reports");
        Directory.CreateDirectory(directory);
        var stamp = DateTime.UtcNow.AddMinutes(-60);
        for (var i = 0; i < 55; i++)
        {
            var path = Path.Combine(directory, $"old-{i:00}.md");
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, stamp.AddMinutes(i));
        }

        var turn = new DispatchedTurn
        {
            Workspace = _workspace,
            LocalId = "session-1",
            SessionId = "sess-abc",
            TurnSeq = 1,
            EndedAt = DateTimeOffset.UtcNow,
            Status = DispatchedTurnStatus.Completed,
        };
        new SuperagentReportWriter().Write(_workspace, turn,
            new TranscriptRow[] { new UserRow("p"), new AssistantRow("r") });

        Assert.Equal(SuperagentReportWriter.MaxFiles,
            Directory.EnumerateFiles(directory, "*.md").Count());
    }

    [Fact]
    public void Byte_Cap_Is_Enforced()
    {
        var text = new string('测', 2_000);
        var capped = SuperagentReportWriter.CapBytes(text, 1_000);
        Assert.True(Encoding.UTF8.GetByteCount(capped) <= 1_000);
        Assert.Contains("已截断", capped);
    }

    [Fact]
    public void Unsafe_Session_Id_Is_Sanitized()
    {
        var turn = new DispatchedTurn
        {
            Workspace = _workspace,
            LocalId = "session-1",
            SessionId = "a/b:c*?",
            TurnSeq = 1,
            EndedAt = DateTimeOffset.UtcNow,
            Status = DispatchedTurnStatus.Failed,
        };
        var report = new SuperagentReportWriter().Write(_workspace, turn, [new UserRow("p")]);
        Assert.Equal("a_b_c__-1.md", Path.GetFileName(report.Path));
        Assert.Contains("结束状态：失败", File.ReadAllText(report.Path));
    }
}
