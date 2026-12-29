using System;
using System.IO;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>压缩落盘日志的行数上限、超长截断与目录约定。</summary>
public sealed class SuperagentCompactionLogTests : IDisposable
{
    private readonly string _dir;

    public SuperagentCompactionLogTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "coax-compact-log-" + Guid.NewGuid().ToString("N")[..10]);
    }

    [Fact]
    public void Write_Appends_One_Line_Per_Event()
    {
        var log = new SuperagentCompactionLog(_dir);
        log.Write("check ctx=100 budget=200 -> skip");
        log.Write("start manual=False");

        var path = Assert.Single(Directory.GetFiles(_dir, "superagent-compact-*.log"));
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Contains("check ctx=100 budget=200 -> skip", lines[0]);
        Assert.Contains($"pid={Environment.ProcessId}", lines[0]);
        Assert.Contains("start manual=False", lines[1]);
    }

    [Fact]
    public void Write_Truncates_Overlong_Message()
    {
        var log = new SuperagentCompactionLog(_dir);
        var body = new string('x', SuperagentCompactionLog.MaxMessageChars + 50);
        log.Write(body);

        var path = Assert.Single(Directory.GetFiles(_dir, "superagent-compact-*.log"));
        var line = File.ReadAllText(path);
        Assert.Contains("…", line);
        Assert.DoesNotContain(new string('x', SuperagentCompactionLog.MaxMessageChars + 1), line);
    }

    [Fact]
    public void Write_Stops_After_Line_Cap()
    {
        var log = new SuperagentCompactionLog(_dir);
        for (var i = 0; i < SuperagentCompactionLog.MaxLinesPerRun + 10; i++) log.Write("line " + i);

        var path = Assert.Single(Directory.GetFiles(_dir, "superagent-compact-*.log"));
        Assert.Equal(SuperagentCompactionLog.MaxLinesPerRun, File.ReadAllLines(path).Length);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* 测试清理失败不影响结果 */ }
    }
}
