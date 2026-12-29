using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Coax.Desktop.Controls;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 渲染期补建排版导致高度变化时，<see cref="MarkdownView"/> 必须把 InvalidateMeasure 排到下一拍：
/// 渲染过程内同步失效会抛「Visual was invalidated during the render pass」。
/// 该约束只能在真实渲染回合里观测（渲染 → 补建 → 失效排队），
/// 取代原先读 MarkdownView.cs 源码字符串位置的 B3_8 断言。
/// </summary>
public sealed class MarkdownViewRenderPhaseTests
{
    static MarkdownViewRenderPhaseTests()
    {
        AvaloniaLocator.CurrentMutable.Bind<IAssetLoader>().ToConstant(new EmptyAssetLoader());
        Avalonia.Skia.SkiaPlatform.Initialize();
        AvaloniaLocator.CurrentMutable.Bind<ITextShaperImpl>()
            .ToConstant(new Avalonia.Harfbuzz.HarfBuzzTextShaper());
    }

    [Fact]
    public void Render_Rebuilds_Stale_Block_And_Defers_Measure_Invalidation()
    {
        var view = new MarkdownView { Text = Paragraphs(100) };
        view.Rebuild();
        view.SetVisibleForTest(true);
        view.SetViewportForTest(new Rect(0, 0, 600, 200));

        // 走公开布局通道：只有 Measure 会把 IsMeasureValid 置 true，失效守卫才可观测。
        view.Measure(new Size(600, double.PositiveInfinity));
        Assert.True(view.IsMeasureValid);

        // 宽度变化只重建视口内块；视口外块保留 600 宽度的高度占位。
        var staleBefore = view.StaleHeightPlaceholdersForTest;
        view.Measure(new Size(400, double.PositiveInfinity));
        Assert.True(view.StaleHeightPlaceholdersForTest > staleBefore,
            $"未产生占位高度：{view.StaleHeightPlaceholdersForTest} / {staleBefore}");

        // 把视口滚到占位块上，Render 会按 400 宽度补建它并改高度。
        var target = 80;
        var top = view.ProbeBlocks[target].Bounds.Top;
        view.SetViewportForTest(new Rect(0, top - 50, 400, 200));

        var missesBefore = view.LayoutMissesForTest;
        var deferredBefore = view.DeferredMeasurePostsForTest;
        var height = Math.Max(1, (int)Math.Ceiling(view.ContentHeight));
        using var bitmap = new RenderTargetBitmap(new PixelSize(400, height));
        using (var context = bitmap.CreateDrawingContext())
            view.Render(context); // 同步失效会在这里抛渲染期失效异常

        Assert.True(view.LayoutMissesForTest > missesBefore, "渲染回合没有补建视口内占位块");
        Assert.True(view.DeferredMeasurePostsForTest > deferredBefore,
            "渲染期补建没有走延迟失效分支");
        Assert.True(view.IsMeasureValid, "渲染期内已同步失效 Measure，没有排到下一拍");
    }

    private static string Paragraphs(int count) =>
        string.Join("\n\n", Enumerable.Range(0, count).Select(i => $"p{i:D3} {new string('x', 40)}"));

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
