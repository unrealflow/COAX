using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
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

    [Fact]
    public void CodeBlock_DrawsOnlyViewportLines_AndPixelsMatchFullRender()
    {
        var code = string.Join("\n", Enumerable.Range(0, 80).Select(i => $"var value{i} = {i};"));
        var view = new MarkdownView { Text = "```cs\n" + code + "\n```" };
        view.Rebuild();
        view.MeasureForTest(600);
        var block = Assert.Single(view.ProbeBlocks);
        var height = Math.Max(1, (int)Math.Ceiling(view.ContentHeight));
        using var full = RenderBitmap(view, 600, height);
        var total = view.CodeLinesTotalForTest;
        Assert.True(total >= 80, $"total={total}");
        Assert.Equal(total, view.CodeLinesDrawnForTest);

        var bands = new[]
        {
            new Rect(0, block.Bounds.Top + 40, 600, 120),
            new Rect(0, block.Bounds.Top + block.Bounds.Height / 2, 600, 120),
            new Rect(0, block.Bounds.Bottom - 140, 600, 120),
        };
        foreach (var band in bands)
        {
            view.SetViewportForTest(band);
            using var clipped = RenderBitmap(view, 600, height);
            var drawn = view.CodeLinesDrawnForTest;
            Assert.InRange(drawn, 1, total - 1);
            Assert.True(drawn < total / 2, $"band={band} drawn={drawn} total={total}");
            AssertPixelsEqualInBand(full, clipped, (int)band.Top, (int)band.Bottom);
        }
    }

    [Fact]
    public void RunProperties_Cache_Clears_On_Typography_And_Theme_Change()
    {
        var view = new MarkdownView { Text = "```cs\nvar x = 1;\n```\n\n`inline`" };
        view.Rebuild();
        view.MeasureForTest(600);
        Assert.True(view.RunPropertiesCacheCountForTest > 0);
        view.FontSize = 15;
        Assert.Equal(0, view.RunPropertiesCacheCountForTest);
        view.MeasureForTest(600);
        Assert.True(view.RunPropertiesCacheCountForTest > 0);
        view.ThemeResourcesChangedForTest();
        Assert.Equal(0, view.RunPropertiesCacheCountForTest);
    }

    private static RenderTargetBitmap RenderBitmap(MarkdownView view, int width, int height)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
        using (var context = bitmap.CreateDrawingContext()) view.Render(context);
        return bitmap;
    }

    private static void AssertPixelsEqualInBand(RenderTargetBitmap expected, RenderTargetBitmap actual,
        int top, int bottom)
    {
        var size = new PixelSize(expected.PixelSize.Width, expected.PixelSize.Height);
        using var frameA = new BufferFramebuffer(size);
        using var frameB = new BufferFramebuffer(size);
        expected.CopyPixels(frameA);
        actual.CopyPixels(frameB);
        var rowA = new byte[frameA.RowBytes];
        var rowB = new byte[frameB.RowBytes];
        var from = Math.Max(0, top);
        var to = Math.Min(bottom, size.Height);
        for (var y = from; y < to; y++)
        {
            Marshal.Copy(IntPtr.Add(frameA.Address, y * frameA.RowBytes), rowA, 0, rowA.Length);
            Marshal.Copy(IntPtr.Add(frameB.Address, y * frameB.RowBytes), rowB, 0, rowB.Length);
            Assert.True(rowA.AsSpan().SequenceEqual(rowB), $"pixel mismatch at row {y}");
        }
    }

    private sealed class BufferFramebuffer : ILockedFramebuffer
    {
        public BufferFramebuffer(PixelSize size)
        {
            Size = size;
            RowBytes = size.Width * 4;
            Address = Marshal.AllocHGlobal(RowBytes * Math.Max(1, size.Height));
        }

        public IntPtr Address { get; }
        public PixelSize Size { get; }
        public int RowBytes { get; }
        public Vector Dpi => new(96, 96);
        public PixelFormat Format => PixelFormat.Bgra8888;
        public AlphaFormat AlphaFormat => AlphaFormat.Premul;
        public void Dispose() => Marshal.FreeHGlobal(Address);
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
