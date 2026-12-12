using System;
using System.IO;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>A report without a single readable assertion is "probe incomplete" (exit 2), never green.</summary>
public sealed class ProbeSummaryTests
{
    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-probe-summary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void MissingDirectoryIsIncomplete()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-probe-missing-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(2, ProbeSummary.Commit(dir));
    }

    [Fact]
    public void EmptyReportIsIncomplete()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "10-empty.probe.txt"), "# 只有注释，没有断言\n");
            Assert.Equal(2, ProbeSummary.Commit(dir));
            Assert.True(File.Exists(Path.Combine(dir, ProbeSummary.FileName)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ResultLinesDecideTheExitCode()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "67-input-path.probe.txt"),
                "[IN4] screenHasMark=True running=True\nRESULT: PASS\n");
            Assert.Equal(0, ProbeSummary.Commit(dir));

            File.WriteAllText(Path.Combine(dir, "67-input-path.probe.txt"),
                "[IN4] screenHasMark=False running=True\nRESULT: FAIL\n");
            Assert.Equal(1, ProbeSummary.Commit(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DotAssertLinesDecideTheExitCode()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "70-fold.probe.txt"),
                "fold.assert.row-count pass rows=5\n");
            Assert.Equal(0, ProbeSummary.Commit(dir));

            File.WriteAllText(Path.Combine(dir, "70-fold.probe.txt"),
                "fold.assert.row-count fail rows=4\n");
            Assert.Equal(1, ProbeSummary.Commit(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AssertionsDecideTheExitCode()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "10-ok.probe.txt"),
                "[X] first ok=True\n[X] second ok=False\n");
            Assert.Equal(1, ProbeSummary.Commit(dir));

            File.WriteAllText(Path.Combine(dir, "10-ok.probe.txt"), "[X] only ok=True\n");
            Assert.Equal(0, ProbeSummary.Commit(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
