using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Avalonia;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 用户气泡宽度对齐 ChatACP（`.msg.user{align-self:flex-end;max-width:520px}`）：
/// <see cref="MarkdownView"/> 在 <see cref="MarkdownView.ShrinkToContent"/> 下对单行段落报告固有文本宽，
/// 右对齐气泡才能随内容收缩；默认与多行 / 非段落块仍铺满可用宽度。
/// </summary>
public sealed class MarkdownViewShrinkTests
{
    static MarkdownViewShrinkTests()
    {
        AvaloniaLocator.CurrentMutable.Bind<IAssetLoader>().ToConstant(new EmptyAssetLoader());
        Avalonia.Skia.SkiaPlatform.Initialize();
        AvaloniaLocator.CurrentMutable.Bind<ITextShaperImpl>()
            .ToConstant(new Avalonia.Harfbuzz.HarfBuzzTextShaper());
    }

    private static MarkdownView Make(string text, bool shrink)
    {
        var view = new MarkdownView { Text = text, ShrinkToContent = shrink };
        view.Rebuild();
        view.SetVisibleForTest(true);
        return view;
    }

    [Fact]
    public void DefaultMeasure_FillsAvailableWidth()
    {
        var view = Make("确认", shrink: false);
        var size = view.MeasureSizeForTest(490);
        Assert.Equal(490, size.Width);
        Assert.True(size.Height > 0);
    }

    [Fact]
    public void ShortPrompt_ShrinkToContent_UsesIntrinsicWidth()
    {
        var view = Make("确认", shrink: true);
        var size = view.MeasureSizeForTest(490);
        Assert.InRange(size.Width, 1, 120);
        Assert.True(size.Height > 0);
        // 重复测量保持同一宽度：+1px 取整余量避免边界折行来回抖动。
        Assert.Equal(size.Width, view.MeasureSizeForTest(490).Width);
    }

    [Fact]
    public void WiderText_ShrinkToContent_GrowsWidth()
    {
        var shortView = Make("确认", shrink: true);
        var shortSize = shortView.MeasureSizeForTest(490);
        var longView = Make("确认确认确认确认确认确认", shrink: true);
        var longSize = longView.MeasureSizeForTest(490);
        Assert.True(longSize.Width > shortSize.Width,
            $"long={longSize.Width} short={shortSize.Width}");
        Assert.True(longSize.Width < 490);
    }

    [Fact]
    public void WrappedParagraph_ShrinkToContent_FillsAvailableWidth()
    {
        var view = Make(new string('汉', 200), shrink: true);
        var size = view.MeasureSizeForTest(490);
        Assert.Equal(490, size.Width);
    }

    [Fact]
    public void NonParagraphBlock_ShrinkToContent_FillsAvailableWidth()
    {
        var fence = Make("```cs\nvar a = 1;\n```", shrink: true);
        Assert.Equal(490, fence.MeasureSizeForTest(490).Width);

        var heading = Make("# 标题", shrink: true);
        Assert.Equal(490, heading.MeasureSizeForTest(490).Width);
    }

    [Fact]
    public void MultipleShortParagraphs_ShrinkToContent_TakesWidestLine()
    {
        var view = Make("短\n\n稍长一点的第二段", shrink: true);
        var size = view.MeasureSizeForTest(490);
        Assert.InRange(size.Width, 1, 300);
        Assert.True(size.Height > 0);
    }

    [Fact]
    public void EmptyText_ShrinkToContent_HasZeroWidth()
    {
        var view = Make("", shrink: true);
        var size = view.MeasureSizeForTest(490);
        Assert.Equal(0, size.Width);
        Assert.Equal(0, size.Height);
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
