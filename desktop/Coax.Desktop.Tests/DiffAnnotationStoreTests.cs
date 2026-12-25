using System.Linq;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>F2 的评论队列：跨文件分组、同区间复用、diff 刷新后按锚定文本重定位。</summary>
public sealed class DiffAnnotationStoreTests
{
    private static DiffLine Add(string text) => new("add", text);

    [Fact]
    public void BuildPrompt_GroupsByFileAndCountsFiles()
    {
        var store = new DiffAnnotationStore();
        store.Add(@"/ws/src/a.cs", "src/a.cs", 12, 13, "+alpha", "判空");
        store.Add(@"/ws/src/a.cs", "src/a.cs", 40, 40, "+omega", null);
        store.Add(@"/ws/src/b.cs", "src/b.cs", 7, 7, "+beta", "命名");

        var prompt = store.BuildPrompt();

        Assert.Contains("涉及 2 个文件", prompt);
        Assert.Contains("@src/a.cs", prompt);
        Assert.Contains("@src/b.cs", prompt);
        if (prompt.IndexOf("@src/a.cs", System.StringComparison.Ordinal) >
            prompt.IndexOf("@src/b.cs", System.StringComparison.Ordinal))
            Assert.Fail("同文件条目应归组在相邻位置，文件顺序按首次出现");
        Assert.Contains("Lines 12–13：判空", prompt);
        Assert.Contains("Line 40：请检查这里的改动", prompt);
        Assert.Contains("Line 7：命名", prompt);
    }

    [Fact]
    public void Reanchor_InsertedLinesAbove_MovesToSameAnchorText()
    {
        var store = new DiffAnnotationStore();
        var annotation = store.Add(@"/ws/a.cs", "a.cs", 10, 10, "+target", "x");

        var refreshed = Enumerable.Range(0, 20).Select(i => Add(i == 11 ? "+target" : "+line" + i)).ToList();
        store.Reanchor(@"/ws/a.cs", refreshed);

        Assert.Equal(12, annotation.StartLine);
        Assert.Equal(DiffAnnotationState.Draft, annotation.State);
    }

    [Fact]
    public void Reanchor_MissingAnchor_MarksStaleInsteadOfWrongRow()
    {
        var store = new DiffAnnotationStore();
        var annotation = store.Add(@"/ws/a.cs", "a.cs", 5, 5, "+gone", "x");

        store.Reanchor(@"/ws/a.cs", [Add("+other"), Add("+lines")]);

        Assert.Equal(5, annotation.StartLine);
        Assert.Equal(DiffAnnotationState.Stale, annotation.State);
    }

    [Fact]
    public void Reanchor_OtherFile_LeavesAnnotationUntouched()
    {
        var store = new DiffAnnotationStore();
        var annotation = store.Add(@"/ws/a.cs", "a.cs", 5, 5, "+target", "x");

        store.Reanchor(@"/ws/other.cs", [Add("+target")]);

        Assert.Equal(5, annotation.StartLine);
        Assert.Equal(DiffAnnotationState.Draft, annotation.State);
    }

    [Fact]
    public void Add_SameFileAndRange_ReusesEntry()
    {
        var store = new DiffAnnotationStore();
        var first = store.Add(@"/ws/a.cs", "a.cs", 3, 3, "+a", "旧");
        var second = store.Add(@"/ws/a.cs", "a.cs", 3, 3, "+a", "新");

        Assert.Same(first, second);
        Assert.Equal("新", second.Body);
        Assert.Single(store.Items);
    }

    [Fact]
    public void MarkSent_AndClearSent()
    {
        var store = new DiffAnnotationStore();
        store.Add(@"/ws/a.cs", "a.cs", 1, 1, "+a", "x");
        store.Add(@"/ws/a.cs", "a.cs", 2, 2, "+b", "y");

        store.MarkSent();
        Assert.All(store.Items, a => Assert.Equal(DiffAnnotationState.Sent, a.State));
        Assert.Equal(2, store.Count);

        store.Clear();
        Assert.Equal(0, store.Count);
    }
}
