using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// M6：编辑台账只留写前文本 + hunk 区间；写后正文与扁平行视图按需重建，
/// 撤销 / hunk 还原 / diff 面板的行为保持不变。
/// </summary>
public sealed class ChangeEntryCompactTests
{
    private static bool SameLines(string a, string b) =>
        ChangeEntry.SplitLines(a).SequenceEqual(ChangeEntry.SplitLines(b), StringComparer.Ordinal);

    private static (string Before, string After) TwoHunkSample()
    {
        var beforeLines = Enumerable.Range(1, 30).Select(i => "line-" + i).ToArray();
        var afterLines = (string[])beforeLines.Clone();
        afterLines[1] = "line-2-changed";
        afterLines[27] = "line-28-changed";
        return (string.Join("\n", beforeLines) + "\n", string.Join("\n", afterLines) + "\n");
    }

    [Fact]
    public void After_IsRebuiltFromBeforeAndHunks()
    {
        var (before, after) = TwoHunkSample();
        var entry = new ChangeEntry("/tmp/hunks.cs", before, after);
        Assert.Same(before, entry.BeforeText);
        Assert.True(SameLines(after, entry.After));
        Assert.Equal(2, entry.Added);
        Assert.Equal(2, entry.Removed);
        Assert.Equal(2, entry.Hunks.Count);
        var ownedAdds = entry.Hunks.SelectMany(h => h.Lines)
            .Where(l => l.Kind == "add")
            .Sum(l => l.OwnedChars);
        Assert.Equal(before.Length + ownedAdds, entry.EstimatedChars);
    }

    [Fact]
    public void NewFile_After_IsRebuiltFromAddedLines()
    {
        var entry = new ChangeEntry("/tmp/new.cs", null, "one\ntwo\n");
        Assert.True(SameLines("one\ntwo\n", entry.After));
        Assert.Equal(2, entry.Added);
        Assert.Single(entry.Hunks);
    }

    [Fact]
    public void NewFile_WithBlankLines_AfterMatchesDisk()
    {
        // 无写前基线时旧侧是 SplitLines("") 的一行空内容：新文件里的空行会以 ctx 行出现。
        // 重建 After 必须收这些行，否则撤销新文件时与磁盘比对不上、被当成外部修改。
        var after = "\nintro\n\nbody\ntail\n";
        var entry = new ChangeEntry("/tmp/new-blank.cs", null, after);
        Assert.True(SameLines(after, entry.After));
    }

    [Fact]
    public void Apply_FromPayload_KeepsAfterAndFlatViewConsistent()
    {
        var (before, after) = TwoHunkSample();
        var entry = ChangeEntry.Pending("/tmp/hunks.cs", "M", "", "hunks.cs");
        entry.Apply(ChangeEntry.Compute(before, after));

        Assert.True(SameLines(after, entry.After));
        Assert.Equal(2, entry.Added);
        Assert.Equal(2, entry.Removed);

        var lines = entry.DiffLines;
        var expected = entry.Hunks.Sum(h => h.Lines.Count) + entry.Hunks.Count - 1;
        Assert.Equal(expected, lines.Count);
        Assert.Single(lines, l => l.IsGap);
        for (var i = 0; i < lines.Count; i++)
        {
            Assert.Equal(i + 1, lines[i].DisplayIndex);
            var line = lines[i];
            if (line.IsGap) continue;
            var sign = line.Kind switch { "add" => '+', "del" => '-', _ => ' ' };
            Assert.Equal(sign, line.Text[0]);
        }
    }

    [Fact]
    public void LargeFile_After_RebuildsAcrossManyHunks()
    {
        var beforeLines = Enumerable.Range(0, 400).Select(i => "row-" + i).ToArray();
        var afterLines = (string[])beforeLines.Clone();
        for (var i = 5; i < afterLines.Length; i += 30) afterLines[i] = "row-" + i + "-changed";
        var before = string.Join("\n", beforeLines) + "\n";
        var after = string.Join("\n", afterLines) + "\n";

        var entry = new ChangeEntry("/tmp/big.cs", before, after);
        Assert.True(SameLines(after, entry.After));
        Assert.True(entry.Hunks.Count > 10);
        Assert.True(entry.DiffLines.Count > entry.Hunks.Sum(h => h.Lines.Count));
    }

    [Fact]
    public void BuildFullRows_Covers_Every_Line_Of_The_New_File()
    {
        // 用户口径：整篇文件视图必须从第 1 行到最后一行连续，不能被 hunk 周边裁掉。
        var (before, after) = TwoHunkSample();
        var entry = new ChangeEntry("/tmp/hunks.cs", before, after);
        var rows = entry.BuildFullRows();

        Assert.Equal(30, rows.Count);
        Assert.Equal("1", rows[0].LeftNoText);
        Assert.Equal("30", rows[^1].RightNoText);
        Assert.All(rows, r => Assert.False(r.IsGap));
        Assert.All(rows, r => Assert.NotNull(r.Left));
        Assert.Equal("line-30", rows[^1].Right!.Content);
        Assert.Contains(rows, r => r.RightNoText == "2" && r.LeftTone == "del");
        Assert.Contains(rows, r => r.RightNoText == "28" && r.LeftTone == "del");
    }

    [Fact]
    public void EmptyDiff_PlaceholderLines_AreDistinctPerEntry()
    {
        // 无行级差异的占位行由选区逻辑写 IsSelected：面板快照与选区命令必须落到同一实例，
        // 条目之间又必须各持一份，不能串选中态。
        var a = new ChangeEntry("/tmp/a.cs", "same\ntext\n", "same\ntext\n");
        var b = new ChangeEntry("/tmp/b.cs", "same\ntext\n", "same\ntext\n");
        Assert.Empty(a.Hunks);
        Assert.Empty(b.Hunks);
        var lineA = a.DiffLines[0];
        Assert.Same(lineA, a.DiffLines[0]);
        var lineB = b.DiffLines[0];
        Assert.NotSame(lineA, lineB);
        lineA.IsSelected = true;
        Assert.True(a.DiffLines[0].IsSelected);
        Assert.False(lineB.IsSelected);
    }

    [Fact]
    public void DiffLine_PublicRows_TextAndContentAgree()
    {
        // 公开构造的行（注释 / 占位行）没有 +/-/空格 前缀：Text 返回整串，Content 也必须返回原文。
        var line = new DiffLine("ctx", "hello");
        Assert.Equal("hello", line.Text);
        Assert.Equal("hello", line.Content);
        var gap = new DiffLine("gap", "\u22ef");
        Assert.Equal("\u22ef", gap.Text);
        Assert.Equal("\u22ef", gap.Content);
    }

    [Fact]
    public async Task RevertHunk_RestoresOnlyThatHunk()
    {
        var (before, after) = TwoHunkSample();
        var root = Path.Combine(Path.GetTempPath(), "coax-change-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "hunks.cs");
            File.WriteAllText(path, after);
            var tracker = new ChangeTracker(root, new FsSnapshotStore());
            var entry = tracker.Record(new GrokFileWriteEvent(path, before, after, DateTimeOffset.UtcNow));
            Assert.Equal(2, entry.Hunks.Count);

            var fresh = await tracker.RevertHunkAsync(entry, entry.Hunks[0]);
            Assert.NotNull(fresh);
            var disk = File.ReadAllText(path);
            Assert.Contains("line-2\n", disk);
            Assert.Contains("line-28-changed", disk);
            Assert.DoesNotContain("line-2-changed", disk);
            Assert.True(SameLines(disk, fresh!.After));
            Assert.Equal(1, fresh.Added);
            Assert.Equal(1, fresh.Removed);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
