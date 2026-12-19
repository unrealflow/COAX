using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Coax.Desktop.Controls;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B3-C2（U-10）：<see cref="MarkdownView"/> 排版索引、块窗口命中与 Cursor 复用的热路径断言。
/// 测试进程没有 Avalonia 应用生命周期，静态初始化只补齐 <see cref="TextLayout"/> 需要的 Skia / HarfBuzz 服务。
/// </summary>
public sealed class MarkdownViewHotPathTests
{
    static MarkdownViewHotPathTests()
    {
        AvaloniaLocator.CurrentMutable.Bind<IAssetLoader>().ToConstant(new EmptyAssetLoader());
        Avalonia.Skia.SkiaPlatform.Initialize();
        AvaloniaLocator.CurrentMutable.Bind<ITextShaperImpl>()
            .ToConstant(new Avalonia.Harfbuzz.HarfBuzzTextShaper());
    }

    [Fact]
    public void CodeRunSource_500Lines_UsesLogarithmicComparisons()
    {
        var code = string.Join("\n", Enumerable.Range(0, 500).Select(i => $"var x{i} = {i};"));
        Assert.True(code.Length < 16 * 1024, $"code length must stay below chunked-highlight threshold: {code.Length}");
        var view = new MarkdownView { Text = "```cs\n" + code + "\n```" };
        view.Rebuild();
        view.MeasureForTest(600);

        var block = Assert.Single(view.BlocksForTest);
        var source = view.RunSourceForTest(block);
        Assert.NotNull(source);
        Assert.True(source!.EntryCount >= 500, $"entries={source.EntryCount}");
        var bound = (int)Math.Ceiling(Math.Log2(source.EntryCount)) + 2;

        source.ResetStatsForTest();
        for (var i = 0; i < source.Length; i++) source.GetTextRun(i);
        var random = new Random(1234);
        var order = Enumerable.Range(0, source.Length).OrderBy(_ => random.Next()).ToArray();
        foreach (var index in order) source.GetTextRun(index);

        Assert.True(source.MaxLookupComparisons <= bound,
            $"max comparisons {source.MaxLookupComparisons} > {bound} (entries={source.EntryCount})");
        Assert.Equal(source.Length * 2, source.Lookups);
    }

    [Fact]
    public void RunSource_MatchesLegacyReverseScan_ForAllIndices()
    {
        var view = new MarkdownView
        {
            Text = "a `` b $x+1$ c\n\n```cs\nvar alpha = 1;\nvar beta = 2;\n```",
        };
        view.Rebuild();
        view.MeasureForTest(600);

        var sources = view.BlocksForTest
            .Select(block => view.RunSourceForTest(block))
            .Where(source => source is not null && source.EntryCount > 0)
            .ToList();
        Assert.True(sources.Count >= 2, $"expected paragraph + code sources, got {sources.Count}");

        foreach (var source in sources)
        {
            source!.ResetStatsForTest();
            for (var index = -2; index <= source.Length + 2; index++)
            {
                var expected = source.LegacyGetTextRunForTest(index);
                var actual = source.GetTextRun(index);
                if (expected is TextCharacters expectedCharacters)
                {
                    var actualCharacters = Assert.IsType<TextCharacters>(actual);
                    Assert.Equal(expectedCharacters.Length, actualCharacters.Length);
                    Assert.Equal(expectedCharacters.Text.ToString(), actualCharacters.Text.ToString());
                }
                else
                {
                    Assert.Same(expected, actual);
                }
            }
        }
    }

    [Fact]
    public void Hover_SamePosition100Times_WritesCursorOnce_AndReusesHandInstance()
    {
        var view = new MarkdownView { Text = "```cs\nvar a = 1;\n```\n\nparagraph" };
        view.Rebuild();
        view.MeasureForTest(600);

        var rects = view.CopyButtonRectsForTest;
        Assert.Single(rects);
        var center = rects[0].Rect.Center;

        for (var i = 0; i < 100; i++) view.UpdateHoverForTest(center);
        Assert.Equal(1, view.CursorWritesForTest);
        Assert.True(view.InteractionStateForTest.HoverLayout);
        var hand = view.Cursor;

        view.UpdateHoverForTest(new Point(0, 0));
        Assert.Equal(2, view.CursorWritesForTest);
        Assert.Null(view.Cursor);
        Assert.False(view.InteractionStateForTest.HoverLayout);

        view.UpdateHoverForTest(center);
        Assert.Equal(3, view.CursorWritesForTest);
        Assert.Same(hand, view.Cursor);
        for (var i = 0; i < 20; i++) view.UpdateHoverForTest(center);
        Assert.Equal(3, view.CursorWritesForTest);
    }

    [Fact]
    public void HitEntry_UsesBlockWindow_AndMatchesFullScanInsideBlocks()
    {
        var text = string.Join("\n\n",
            Enumerable.Range(0, 220).Select(i => $"Paragraph {i} with several words for hit testing."));
        var view = new MarkdownView { Text = text };
        view.Rebuild();
        view.MeasureForTest(600);
        var blockCount = view.BlocksForTest.Count;
        Assert.True(blockCount >= 200, $"blocks={blockCount}");

        for (var i = 0; i < blockCount; i += 37)
        {
            var rect = view.GetBlockRect(i);
            Assert.NotNull(rect);
            var point = rect!.Value.Center;

            var ok = view.TryHitEntryForTest(point, out var entry, out var character);
            Assert.True(ok);
            Assert.False(view.HitUsedFullScanForTest, $"block {i} should hit inside the block window");
            Assert.True(view.HitBlocksVisitedForTest <= 3, $"visited={view.HitBlocksVisitedForTest}");

            var fullOk = view.TryHitEntryFullScanForTest(point, out var fullEntry, out var fullCharacter);
            Assert.True(fullOk);
            Assert.Equal(fullEntry, entry);
            Assert.Equal(fullCharacter, character);
        }
    }

    [Fact]
    public void HitEntry_NearestFallback_MatchesFullScan()
    {
        var text = string.Join("\n\n",
            Enumerable.Range(0, 30).Select(i => $"Paragraph {i} with several words for hit testing."));
        var view = new MarkdownView { Text = text };
        view.Rebuild();
        view.MeasureForTest(600);
        var probes = view.ProbeBlocks;
        Assert.True(probes.Count >= 30);

        var points = new List<Point>();
        for (var i = 0; i < probes.Count; i += 7)
        {
            var bounds = probes[i].Bounds;
            points.Add(new Point(10_000, bounds.Top + bounds.Height / 2));
            points.Add(new Point(10, bounds.Bottom + 1));
        }
        points.Add(new Point(10, probes[0].Bounds.Top - 25));
        points.Add(new Point(10, probes[^1].Bounds.Bottom + 25));

        foreach (var point in points)
        {
            var ok = view.TryHitEntryForTest(point, out var entry, out var character);
            var fullOk = view.TryHitEntryFullScanForTest(point, out var fullEntry, out var fullCharacter);
            Assert.Equal(fullOk, ok);
            if (!ok) continue;
            Assert.Equal(fullEntry, entry);
            Assert.Equal(fullCharacter, character);
        }
    }

    [Fact]
    public void Render_CollectsVisibleButtons_InBlockOrder()
    {
        var text = "```cs\nvar a = 1;\n```\n\npara\n\n```cs\nvar b = 2;\n```\n\n```json\n{\"a\":1}\n```";
        var view = new MarkdownView { Text = text };
        view.Rebuild();
        view.MeasureForTest(600);

        var expected = view.CopyButtonRectsForTest;
        Assert.True(expected.Count >= 3, $"buttons={expected.Count}");
        using var target = new RenderTargetBitmap(new PixelSize(600, Math.Max(1, (int)Math.Ceiling(view.ContentHeight))));
        using (var context = target.CreateDrawingContext()) view.Render(context);

        var actual = view.VisibleButtonsForTest;
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Same(expected[i].Block, actual[i].Block);
            Assert.Equal(expected[i].Rect, actual[i].Rect);
        }

        view.UpdateHoverForTest(expected[0].Rect.Center);
        Assert.True(view.InteractionStateForTest.HoverLayout);
        Assert.Equal(1, view.CursorWritesForTest);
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
