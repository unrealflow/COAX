using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B3-C2（U-11 / U-12）：<see cref="MarkdownView"/> 隐藏门控重建、分组 Reset、交互状态清理与图片租约释放。
/// 测试进程没有 UI 线程与可视树，可见性边沿与 detach / attach 经内部测试缝驱动。
/// </summary>
public sealed class MarkdownViewLifecycleTests
{
    static MarkdownViewLifecycleTests()
    {
        AvaloniaLocator.CurrentMutable.Bind<IAssetLoader>().ToConstant(new EmptyAssetLoader());
        Avalonia.Skia.SkiaPlatform.Initialize();
        AvaloniaLocator.CurrentMutable.Bind<ITextShaperImpl>()
            .ToConstant(new Avalonia.Harfbuzz.HarfBuzzTextShaper());
    }

    private const string OnePixelPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    [Fact]
    public void Hidden_TextUpdates_DoNotParseOrLayout()
    {
        var view = new MarkdownView();
        view.SetVisibleForTest(false);
        for (var i = 0; i < 100; i++) view.Text = $"# Title {i}\n\nbody {i}";

        Assert.Equal(0, view.ParseRunsForTest);
        Assert.Equal(0, view.LayoutRunsForTest);
        Assert.True(view.CacheCountsForTest.AllEmpty);
        Assert.Empty(view.BlocksForTest);
    }

    [Fact]
    public void BecomeVisible_RebuildsOnceWithLatestText()
    {
        var view = new MarkdownView();
        view.SetVisibleForTest(false);
        for (var i = 0; i < 100; i++) view.Text = i == 99 ? "# Last\n\nbody" : $"# Title {i}\n\nbody {i}";
        Assert.Equal(0, view.ParseRunsForTest);

        view.SetVisibleForTest(true);
        Assert.Equal(1, view.ParseRunsForTest);
        Assert.Equal("# Last\n\nbody", view.BuiltTextForTest);
        view.MeasureForTest(600);
        Assert.Equal(1, view.LayoutRunsForTest);
        Assert.Equal(2, view.BlocksForTest.Count);

        view.SetVisibleForTest(true);
        view.FlushPendingRebuildForTest();
        Assert.Equal(1, view.ParseRunsForTest);
    }

    [Fact]
    public void VisibleThenHiddenThenUpdatesThenVisible_ShowsLatestText()
    {
        var view = new MarkdownView();
        view.SetVisibleForTest(true);
        view.Text = "alpha\n\nbeta";
        view.MeasureForTest(600);
        Assert.Equal(1, view.ParseRunsForTest);
        Assert.Equal(1, view.LayoutRunsForTest);

        view.SetVisibleForTest(false);
        var parseBefore = view.ParseRunsForTest;
        var layoutBefore = view.LayoutRunsForTest;
        for (var i = 0; i < 30; i++) view.Text = $"gamma {i}\n\ndelta {i}";
        Assert.Equal(parseBefore, view.ParseRunsForTest);
        Assert.Equal(layoutBefore, view.LayoutRunsForTest);

        view.SetVisibleForTest(true);
        Assert.Equal(parseBefore + 1, view.ParseRunsForTest);
        view.MeasureForTest(600);
        Assert.Equal(layoutBefore + 1, view.LayoutRunsForTest);
        Assert.Equal("gamma 29\n\ndelta 29", view.BuiltTextForTest);
        Assert.Equal(2, view.BlocksForTest.Count);
    }

    [Fact]
    public void DetachThenTextChangeThenAttach_RebuildsOnce()
    {
        var view = new MarkdownView();
        view.SetVisibleForTest(true);
        view.Text = "first";
        view.MeasureForTest(600);
        Assert.Equal(1, view.ParseRunsForTest);

        view.DetachForTest();
        Assert.True(view.CacheCountsForTest.AllEmpty);
        var parseBefore = view.ParseRunsForTest;
        for (var i = 0; i < 20; i++) view.Text = $"second {i}\n\nmore {i}";
        Assert.Equal(parseBefore, view.ParseRunsForTest);
        Assert.True(view.CacheCountsForTest.AllEmpty);

        view.AttachForTest();
        Assert.Equal(parseBefore + 1, view.ParseRunsForTest);
        Assert.Equal("second 19\n\nmore 19", view.BuiltTextForTest);
        Assert.Equal(2, view.BlocksForTest.Count);
    }

    [Fact]
    public void ReleaseParsedState_ClearsAllCaches_IncludingBlockIndices()
    {
        var view = new MarkdownView
        {
            Text = "alpha\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n```cs\nvar x = 1;\n```",
        };
        view.Rebuild();
        view.MeasureForTest(600);
        var counts = view.CacheCountsForTest;
        Assert.True(counts.Entries > 0 && counts.Layouts > 0 && counts.EntryIndex > 0 && counts.Tops > 0,
            $"expected populated caches, got {counts}");
        Assert.True(view.BlockIndexCountForTest > 0);

        view.ReleaseParsedStateForTest();
        Assert.True(view.CacheCountsForTest.AllEmpty, $"caches not empty: {view.CacheCountsForTest}");
        Assert.Equal(0, view.BlockIndexCountForTest);
        Assert.Equal(0, view.ContentHeight);
        Assert.False(view.HasSelection);

        view.Rebuild();
        view.MeasureForTest(600);
        Assert.True(view.BlockIndexCountForTest > 0);
        view.DetachForTest();
        Assert.True(view.CacheCountsForTest.AllEmpty, $"caches not empty after detach: {view.CacheCountsForTest}");
        Assert.Equal(0, view.BlockIndexCountForTest);
    }

    [Fact]
    public void ReleaseParsedState_ClearsInteractionState_AndReleasesPointerCapture()
    {
        var view = new MarkdownView { Text = "```cs\nvar a = 1;\n```\n\npara" };
        view.Rebuild();
        view.MeasureForTest(600);

        var rect = view.CopyButtonRectsForTest[0].Rect;
        view.UpdateHoverForTest(rect.Center);
        view.FocusVirtualButton(0);
        var barPointer = new FakePointer();
        var selfPointer = new FakePointer();
        Assert.True(view.BeginBarDragForTest(barPointer, 0, false));
        view.SetSelfDragForTest(selfPointer);

        var state = view.InteractionStateForTest;
        Assert.True(state.HoverLayout);
        Assert.Equal(0, state.ActiveButton);
        Assert.True(state.BarLayout && state.BarPointer && state.BarCaptured);
        Assert.True(state.SelfDragging && state.SelfPointer && state.SelfCaptured);
        Assert.Same(view, barPointer.Captured);

        view.ReleaseParsedStateForTest();
        Assert.True(view.InteractionStateForTest.IsIdle, $"interaction not idle: {view.InteractionStateForTest}");
        Assert.Null(barPointer.Captured);
        Assert.Null(selfPointer.Captured);
    }

    [Fact]
    public void ThemeOrWidthOrTypographyChange_ResetsInteractionState()
    {
        var view = new MarkdownView { Text = "```cs\nvar a = 1;\n```\n\npara" };
        view.Rebuild();
        view.MeasureForTest(600);

        view.UpdateHoverForTest(view.CopyButtonRectsForTest[0].Rect.Center);
        view.FocusVirtualButton(0);
        var bar = new FakePointer();
        Assert.True(view.BeginBarDragForTest(bar, 0, false));
        Assert.False(view.InteractionStateForTest.IsIdle);

        view.ThemeResourcesChangedForTest();
        Assert.True(view.InteractionStateForTest.IsIdle, $"theme reset failed: {view.InteractionStateForTest}");
        Assert.Null(bar.Captured);
        Assert.Equal(0, view.CacheCountsForTest.Layouts);
        Assert.Equal(0, view.CacheCountsForTest.Heights);
        Assert.Equal(0, view.CacheCountsForTest.VisibleButtons);

        view.MeasureForTest(600);
        view.UpdateHoverForTest(view.CopyButtonRectsForTest[0].Rect.Center);
        view.FocusVirtualButton(0);
        var bar2 = new FakePointer();
        Assert.True(view.BeginBarDragForTest(bar2, 0, false));
        Assert.False(view.InteractionStateForTest.IsIdle);

        view.MeasureForTest(400);
        Assert.True(view.InteractionStateForTest.IsIdle, $"width reset failed: {view.InteractionStateForTest}");
        Assert.Null(bar2.Captured);

        view.UpdateHoverForTest(view.CopyButtonRectsForTest[0].Rect.Center);
        view.FocusVirtualButton(0);
        Assert.False(view.InteractionStateForTest.IsIdle);
        view.FontSize = 14;
        Assert.True(view.InteractionStateForTest.IsIdle, $"typography reset failed: {view.InteractionStateForTest}");
    }

    [Fact]
    public async Task RestartImages_DisposesLeases_AndReMeasureRestarts()
    {
        var baseline = ImageDecoder.ActiveLeasesForTest;
        var dir = Path.Combine(Path.GetTempPath(), "coax-md-img-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var imagePath = Path.Combine(dir, "pixel.png");
        await File.WriteAllBytesAsync(imagePath, Convert.FromBase64String(OnePixelPngBase64));
        try
        {
            var (bitmap, lease) = await ImageDecoder.AcquireSharedToWidthAsync(imagePath, 32);
            Assert.NotNull(bitmap);
            Assert.NotNull(lease);
            Assert.Equal(baseline + 1, ImageDecoder.ActiveLeasesForTest);

            var view = new MarkdownView { BasePath = dir, Text = "![alt](pixel.png)" };
            view.Rebuild();
            var block = Assert.Single(view.BlocksForTest);
            Assert.True(view.InstallImageLeaseForTest(block, lease!));
            var state = view.ImageStateForTest(block);
            Assert.NotNull(state);
            Assert.Equal(baseline + 1, ImageDecoder.ActiveLeasesForTest);

            view.RestartImagesForTest();
            Assert.Equal(baseline, ImageDecoder.ActiveLeasesForTest);
            Assert.Null(view.ImageStateForTest(block));
            Assert.Equal(0, view.CacheCountsForTest.Images);
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Assert.Null(state!.GetType().GetField("Lease", flags)!.GetValue(state));
            Assert.Null(state.GetType().GetField("Cts", flags)!.GetValue(state));

            view.MeasureForTest(600);
            var restarted = view.ImageStateForTest(block);
            Assert.NotNull(restarted);
            Assert.NotNull(restarted!.GetType().GetField("Cts", flags)!.GetValue(restarted));

            view.DetachForTest();
            for (var i = 0; i < 200 && ImageDecoder.ActiveLeasesForTest != baseline; i++) await Task.Delay(20);
            Assert.Equal(baseline, ImageDecoder.ActiveLeasesForTest);
        }
        finally
        {
            // 共享缓存是进程级静态状态：先释放本用例安装的租约，再清空缓存，避免影响其它图片用例的租约与预算断言。
            ImageDecoder.ClearSharedCache();
            try
            {
                Directory.Delete(dir, true);
            }
            catch (Exception)
            {
                // 临时目录清理失败不影响断言。
            }
        }
    }

    [Fact]
    public void StreamingAppend_PreservesInteractionState_AndNonAppendResets()
    {
        var view = new MarkdownView();
        var initial = "```cs\nvar a = 1;\n```\n\npara\n\n";
        view.Text = initial;
        view.Rebuild();
        view.MeasureForTest(600);

        view.UpdateHoverForTest(view.CopyButtonRectsForTest[0].Rect.Center);
        view.FocusVirtualButton(0);
        var barPointer = new FakePointer();
        Assert.True(view.BeginBarDragForTest(barPointer, 0, false));

        using (var target = new RenderTargetBitmap(new PixelSize(600, Math.Max(1, (int)Math.Ceiling(view.ContentHeight)))))
        using (var context = target.CreateDrawingContext())
            view.Render(context);
        Assert.NotEmpty(view.VisibleButtonsForTest);
        Assert.True(view.InteractionStateForTest.HoverLayout);
        Assert.Equal(0, view.InteractionStateForTest.ActiveButton);
        Assert.True(view.InteractionStateForTest.BarLayout && view.InteractionStateForTest.BarCaptured);

        // 流式追加（前缀块布局保留）：交互状态沿用，抓条指针捕获不释放，旧可见按钮矩形清空。
        view.Text = initial + "tail paragraph";
        view.Rebuild();
        Assert.Equal(0, view.CacheCountsForTest.VisibleButtons);
        var preserved = view.InteractionStateForTest;
        Assert.True(preserved.HoverLayout, $"hover should survive append: {preserved}");
        Assert.Equal(0, preserved.ActiveButton);
        Assert.True(preserved.BarLayout && preserved.BarPointer && preserved.BarCaptured,
            $"bar drag should survive append: {preserved}");
        Assert.Same(view, barPointer.Captured);
        view.MeasureForTest(600);

        // 非追加重建清空布局：交互状态复位并归还指针捕获。
        view.Text = "完全不同的一段正文。";
        view.Rebuild();
        view.MeasureForTest(600);
        Assert.True(view.InteractionStateForTest.IsIdle,
            $"non-append rebuild should reset interaction: {view.InteractionStateForTest}");
        Assert.Null(barPointer.Captured);
    }

    [Fact]
    public void RestartImages_NoImages_IsNoOp_AndUnparsedEarlyReturnDoesNotThrow()
    {
        var unparsed = new MarkdownView();
        unparsed.RestartImagesForTest();
        Assert.Equal(0, unparsed.ParseRunsForTest);
        Assert.True(unparsed.CacheCountsForTest.AllEmpty);

        var view = new MarkdownView { Text = "plain\n\nsecond paragraph" };
        view.Rebuild();
        view.MeasureForTest(600);
        var before = view.CacheCountsForTest;
        var parseBefore = view.ParseRunsForTest;
        var layoutBefore = view.LayoutRunsForTest;

        view.RestartImagesForTest();

        Assert.Equal(before, view.CacheCountsForTest);
        Assert.Equal(parseBefore, view.ParseRunsForTest);
        Assert.Equal(layoutBefore, view.LayoutRunsForTest);
    }

    private sealed class FakePointer : IPointer
    {
        public int Id => 1;

        public IInputElement? Captured { get; private set; }

        public PointerType Type => PointerType.Mouse;

        public bool IsPrimary => true;

        public void Capture(IInputElement? control) => Captured = control;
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
