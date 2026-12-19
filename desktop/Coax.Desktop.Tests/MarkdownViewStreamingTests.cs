using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ChatACP.WorkerServer.Core.Text;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// U-09：<see cref="MarkdownView"/> 流式追加的表格前缀复用、选区稳定标识校验与增量规范化。
/// 测试进程没有 Avalonia 应用生命周期，静态初始化只补齐 <see cref="Avalonia.Media.TextFormatting.TextLayout"/>
/// 需要的 Skia 字体 / 整形服务；不启动窗口、不挂可视树。
/// </summary>
public sealed class MarkdownViewStreamingTests
{
    static MarkdownViewStreamingTests()
    {
        AvaloniaLocator.CurrentMutable.Bind<IAssetLoader>().ToConstant(new EmptyAssetLoader());
        Avalonia.Skia.SkiaPlatform.Initialize();
        AvaloniaLocator.CurrentMutable.Bind<ITextShaperImpl>()
            .ToConstant(new Avalonia.Harfbuzz.HarfBuzzTextShaper());
    }

    private static string ExpectedNormalized(string raw) =>
        AnsiText.Strip(raw).Replace("\r\n", "\n").Replace('\r', '\n');

    private static void Feed(MarkdownView view, string raw, bool measure = false)
    {
        view.Text = raw;
        view.Rebuild();
        if (measure) view.MeasureForTest(600);
    }

    [Fact]
    public void StreamingTableAppend_ReusesPrefixLayoutsAndEntries()
    {
        var view = new MarkdownView();
        var text = "| h1 | h2 |\n|---|---|\n";
        Feed(view, text, measure: true);

        var initialTable = Assert.Single(view.BlocksForTest);
        var prefixLayouts = view.CellLayoutsForTest(initialTable);
        var prefixEntries = view.CellEntriesForTest(initialTable);
        Assert.Equal(2, prefixLayouts.Count); // 仅表头一行（分隔行不渲染）
        Assert.Equal(prefixLayouts.Count, prefixEntries.Count);
        var initialHeight = view.ContentHeight;

        for (var row = 0; row < 50; row++)
        {
            text += $"| r{row} | v{row} |\n";
            Feed(view, text, measure: true);
        }

        Assert.Equal(1, view.FullParses);
        Assert.Equal(50, view.AppendedParses);

        var finalTable = Assert.Single(view.BlocksForTest);
        Assert.NotSame(initialTable, finalTable);
        var finalLayouts = view.CellLayoutsForTest(finalTable);
        var finalEntries = view.CellEntriesForTest(finalTable);
        Assert.Equal(51 * 2, finalLayouts.Count);
        Assert.Equal(finalLayouts.Count, finalEntries.Count);
        // 前缀单元格的 TextLayout 与 SelectionEntry 实例原样复用。
        for (var i = 0; i < prefixLayouts.Count; i++)
        {
            Assert.Same(prefixLayouts[i], finalLayouts[i]);
            Assert.Same(prefixEntries[i], finalEntries[i]);
        }
        Assert.True(view.ContentHeight > initialHeight,
            $"表格高度应随追加增长：initial={initialHeight} final={view.ContentHeight}");
    }

    [Fact]
    public void StreamingTableAppend_PreservesCellSelectionIdentity()
    {
        var view = new MarkdownView();
        var text = "| h1 | h2 |\n|---|---|\n| r0 | v0 |";
        Feed(view, text, measure: true);
        var table = Assert.Single(view.BlocksForTest);

        view.ApplySelection(new TextTargetHit(view, 0, 0), new TextTargetHit(view, 0, 2));
        Assert.True(view.HasSelection);
        Assert.Equal("h1", view.GetSelectedText());

        for (var row = 1; row < 12; row++)
        {
            text += $"\n| r{row} | v{row} |";
            Feed(view, text, measure: true);
        }

        var newTable = Assert.Single(view.BlocksForTest);
        Assert.NotSame(table, newTable);
        Assert.True(view.HasSelection, "流式追加后前缀单元格选区应保留");
        Assert.Equal("h1", view.GetSelectedText());
        var (anchorBlock, anchorChar, focusBlock, focusChar) = view.SelectionIndicesForTest;
        Assert.Equal(0, anchorBlock);
        Assert.Equal(0, anchorChar);
        Assert.Equal(0, focusBlock);
        Assert.Equal(2, focusChar);
        Assert.Equal(newTable, view.AnchorIdentityForTest?.Block);
        Assert.Equal(newTable, view.FocusIdentityForTest?.Block);

        // 整段替换（非前缀）仍清空选区。
        Feed(view, "完全不同的一段正文。", measure: true);
        Assert.False(view.HasSelection);
        Assert.Null(view.AnchorIdentityForTest);
    }

    [Fact]
    public void StreamingTableAppend_SelectAllFocusStaysOnOriginalLastCell()
    {
        var view = new MarkdownView();
        var text = "| h1 | h2 |\n|---|---|\n| r0 | v0 |";
        Feed(view, text, measure: true);
        view.SelectAll();
        var selectedBefore = view.GetSelectedText();
        Assert.Contains("r0", selectedBefore);

        text += "\n| r1 | v1 |";
        Feed(view, text, measure: true);

        // 选区焦点按稳定标识仍落在原最后一格，不漂移到新追加的行。
        Assert.True(view.HasSelection);
        Assert.Equal(selectedBefore, view.GetSelectedText());
    }

    [Fact]
    public void StreamingAppend_PreservesSelectionInStablePrefixBlock()
    {
        var view = new MarkdownView();
        var text = "alpha\n\nbeta";
        Feed(view, text);
        view.ApplySelection(new TextTargetHit(view, 0, 1), new TextTargetHit(view, 0, 4));
        Assert.Equal("lph", view.GetSelectedText());

        text += " more";
        Feed(view, text);
        Assert.True(view.HasSelection);
        Assert.Equal("lph", view.GetSelectedText());

        Feed(view, "replaced");
        Assert.False(view.HasSelection);
    }

    [Fact]
    public void IncrementalNormalization_PlainAndCrlfChunks_StayEquivalentWithoutFullParse()
    {
        var view = new MarkdownView();
        var raw = "";
        var chunks = new[]
        {
            "line1\r",
            "\nline2\r",
            "\nline3\n",
            "line4",
            "\r",
            "\nline5",
        };
        var first = true;
        foreach (var chunk in chunks)
        {
            raw += chunk;
            Feed(view, raw);
            Assert.Equal(ExpectedNormalized(raw), view.BuiltTextForTest);
            if (first)
            {
                Assert.Equal(1, view.FullParses);
                first = false;
            }
            else
            {
                Assert.Equal(1, view.FullParses);
                Assert.True(view.AppendedParses >= 1);
            }
        }
        Assert.Equal("line1\nline2\nline3\nline4\nline5", view.BuiltTextForTest);
    }

    [Fact]
    public void IncrementalNormalization_UnclosedAnsiBoundary_FallsBackToFullStrip()
    {
        var view = new MarkdownView();
        var raw = "abc\u001b[3";
        Feed(view, raw);
        Assert.Equal("abc[3", view.BuiltTextForTest); // 整段清洗后未闭合片段的可见结果

        raw += "1mred\u001b[0m";
        Feed(view, raw);
        // 第二片不含 ESC，但因为上一片原始文本含 ESC，必须回退整段清洗，不能残留 "[31m"。
        Assert.Equal(ExpectedNormalized(raw), view.BuiltTextForTest);
        Assert.Equal("abcred", view.BuiltTextForTest);
        Assert.Equal(2, view.FullParses);
    }

    [Fact]
    public void IncrementalNormalization_EscapeSuffix_FallsBackToFullStrip()
    {
        var view = new MarkdownView();
        var raw = "plain ";
        Feed(view, raw);
        Assert.Equal(1, view.FullParses);

        raw += "\u001b[31mred\u001b[0m";
        Feed(view, raw);
        Assert.Equal(ExpectedNormalized(raw), view.BuiltTextForTest);
        Assert.Equal("plain red", view.BuiltTextForTest);
        Assert.Equal(1, view.FullParses);

        raw += " tail";
        Feed(view, raw);
        Assert.Equal(ExpectedNormalized(raw), view.BuiltTextForTest);
        Assert.Equal("plain red tail", view.BuiltTextForTest);
        Assert.Equal(1, view.FullParses);
    }

    [Fact]
    public void SelfSelection_WritesIdentity_AndResetsAfterReplacement()
    {
        var view = new MarkdownView();
        Feed(view, "alpha\n\nbeta");
        view.SelfSelectForTest(0, 1, 0, 4);
        Assert.True(view.HasSelection);
        Assert.Equal("lph", view.GetSelectedText());
        Assert.Equal(view.BlocksForTest[0], view.AnchorIdentityForTest?.Block);
        Assert.Equal(view.BlocksForTest[0], view.FocusIdentityForTest?.Block);
        Assert.Equal((0, 1, 0, 4), view.SelectionIndicesForTest);

        // 整段替换后块身份失效：自选选区按稳定标识校验复位，不再滞留旧下标。
        Feed(view, "replaced");
        Assert.False(view.HasSelection);
        Assert.Null(view.AnchorIdentityForTest);
        Assert.Null(view.FocusIdentityForTest);
    }

    [Fact]
    public void SelfSelection_SelectWord_WritesIdentity_AndSurvivesPrefixAppend()
    {
        var view = new MarkdownView();
        Feed(view, "alpha\n\nbeta");
        view.SelectWordAtForTest(0, 2);
        Assert.Equal("alpha", view.GetSelectedText());
        Assert.Equal(view.BlocksForTest[0], view.AnchorIdentityForTest?.Block);
        Assert.Equal(view.BlocksForTest[0], view.FocusIdentityForTest?.Block);

        Feed(view, "alpha\n\nbeta more");
        Assert.True(view.HasSelection);
        Assert.Equal("alpha", view.GetSelectedText());
    }

    private sealed class EmptyAssetLoader : IAssetLoader
    {
        public void SetDefaultAssembly(Assembly assembly)
        {
        }

        public bool Exists(Uri uri, Uri? baseUri) => false;

        public Stream Open(Uri uri, Uri? baseUri) => Stream.Null;

        public (Stream, Assembly) OpenAndGetAssembly(Uri uri, Uri? baseUri) =>
            (Stream.Null, typeof(EmptyAssetLoader).Assembly);

        public Assembly? GetAssembly(Uri uri, Uri? baseUri) => null;

        public IEnumerable<Uri> GetAssets(Uri uri, Uri? baseUri) => Array.Empty<Uri>();

        public void InvalidateAssemblyCache(string assemblyName)
        {
        }

        public void InvalidateAssemblyCache()
        {
        }
    }
}
