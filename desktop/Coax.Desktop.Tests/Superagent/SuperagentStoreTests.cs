using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary><see cref="SuperagentStore"/>：原子写 / 恢复、损坏隔离与按 <c>SessionMemoryBudget</c> 口径裁剪。</summary>
public sealed class SuperagentStoreTests : IDisposable
{
    private readonly string _root;

    public SuperagentStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-superagent-store-" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    [Fact]
    public void Save_And_Load_Round_Trips_Turns()
    {
        var store = new SuperagentStore(_root);
        var at = DateTimeOffset.UtcNow;
        store.SaveTurns([
            new SuperagentTurn("读 AGENTS.md", "已读完", [new SuperagentStoredTool("read_file", "内容")], at),
            new SuperagentTurn("建会话", "已创建", [], at.AddSeconds(1)),
        ]);

        var loaded = store.LoadTurns();
        Assert.Equal(2, loaded.Count);
        Assert.Equal("读 AGENTS.md", loaded[0].Prompt);
        Assert.Equal("已读完", loaded[0].Reply);
        Assert.Equal("read_file", Assert.Single(loaded[0].Tools).Name);
        Assert.Equal("内容", loaded[0].Tools[0].Output);
        Assert.Equal("建会话", loaded[1].Prompt);
        Assert.True(File.Exists(store.SessionPath));
    }

    [Fact]
    public void Corrupt_File_Is_Quarantined_And_Loads_Empty()
    {
        Directory.CreateDirectory(_root);
        var store = new SuperagentStore(_root);
        File.WriteAllText(store.SessionPath, "{ not json");

        Assert.Empty(store.LoadTurns());
        Assert.False(File.Exists(store.SessionPath));
        Assert.True(Directory.EnumerateFiles(_root, "session.json.corrupt-*").Any());
    }

    [Fact]
    public void Trim_Keeps_Newest_Turns_Within_Char_Budget()
    {
        const int budget = SessionRuntime.MaxRowCharsTotal;
        var perTurn = SessionRuntime.MaxRowChars * 2;
        var turns = Enumerable.Range(0, 40)
            .Select(i => new SuperagentTurn(
                i.ToString("D2") + new string('p', SessionRuntime.MaxRowChars - 2),
                new string('r', SessionRuntime.MaxRowChars),
                [], DateTimeOffset.UtcNow.AddSeconds(i)))
            .ToList();

        var kept = SuperagentStore.TrimTurns(turns);
        var expected = budget / perTurn;
        Assert.Equal(expected, kept.Count);
        Assert.Equal((turns.Count - expected).ToString("D2"), kept[0].Prompt[..2]);
        Assert.Equal(turns[^1].Prompt, kept[^1].Prompt);
        Assert.True(kept.Sum(t => t.Prompt.Length + t.Reply.Length) <= budget);
    }

    [Fact]
    public void Trim_Keeps_A_Single_Oversized_Turn()
    {
        var huge = new SuperagentTurn(
            new string('p', SessionRuntime.MaxRowChars),
            new string('r', SessionRuntime.MaxRowChars),
            [new SuperagentStoredTool("read_file", new string('o', SessionRuntime.MaxToolBodyChars))],
            DateTimeOffset.UtcNow);

        var kept = SuperagentStore.TrimTurns([huge]);
        Assert.Same(huge, Assert.Single(kept));
        Assert.Empty(SuperagentStore.TrimTurns([]));
    }

    [Fact]
    public void Trim_Honours_Column_Budget_With_Tool_Rows()
    {
        var tool = new SuperagentStoredTool("read_file", "x");
        var turns = Enumerable.Range(0, SessionRuntime.MaxRows / 2 + 10)
            .Select(i => new SuperagentTurn("p" + i, "r" + i, [tool], DateTimeOffset.UtcNow.AddSeconds(i)))
            .ToList();

        var kept = SuperagentStore.TrimTurns(turns);
        Assert.True(kept.Count < turns.Count);
        Assert.True(kept.Count * 3 <= SessionRuntime.MaxRows);
    }

    [Fact]
    public void Segments_Round_Trip_In_Arrival_Order()
    {
        var store = new SuperagentStore(_root);
        var at = DateTimeOffset.UtcNow;
        store.SaveTurns([
            new SuperagentTurn("问题", "答复", [], at, Segments:
            [
                new SuperagentSegment(SuperagentSegmentKind.Thought, "先想"),
                new SuperagentSegment(SuperagentSegmentKind.Tool, "工具输出", "read_file"),
                new SuperagentSegment(SuperagentSegmentKind.Assistant, "答复"),
            ]),
        ]);

        var loaded = Assert.Single(store.LoadTurns());
        Assert.NotNull(loaded.Segments);
        var segments = loaded.Segments!;
        Assert.Equal(3, segments.Count);
        Assert.Equal(SuperagentSegmentKind.Thought, segments[0].Kind);
        Assert.Equal("先想", segments[0].Text);
        Assert.Equal(SuperagentSegmentKind.Tool, segments[1].Kind);
        Assert.Equal("read_file", segments[1].Name);
        Assert.Equal("工具输出", segments[1].Text);
        Assert.Equal(SuperagentSegmentKind.Assistant, segments[2].Kind);
        Assert.Equal("答复", segments[2].Text);
    }

    [Fact]
    public void Notified_Keys_Are_Deduplicated_Across_Instances()
    {
        var store = new SuperagentStore(_root);
        var again = new SuperagentStore(_root);
        const string key = @"D:\ws|todo-1|blocked|2026-12-15T00:00:00Z";

        Assert.False(store.HasNotified(key));
        store.MarkNotified(key);
        store.MarkNotified(key);
        Assert.True(again.HasNotified(key));
        Assert.False(store.HasNotified("other"));
    }
}
