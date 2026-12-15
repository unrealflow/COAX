using System;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// ImageSendPolicy：发出去之前是否要缩图、缩到多大。
/// 口径对齐 dsh 0.2.3-alpha.1 / 0.3.0-rc.1「按尺寸和字节上限缩图，原始附件不变」。
/// </summary>
public sealed class ImageSendPolicyTests
{
    [Fact]
    public void SmallImageIsSentAsIs()
    {
        var plan = ImageSendPolicy.For(800, 600, 300 * 1024);
        Assert.False(plan.Scale);
        Assert.Equal(800, plan.Width);
        Assert.Equal(600, plan.Height);
    }

    [Fact]
    public void OversizedEdgeIsScaledDownKeepingAspect()
    {
        var plan = ImageSendPolicy.For(4000, 3000, 900 * 1024);
        Assert.True(plan.Scale);
        Assert.Equal(ImageSendPolicy.MaxEdge, plan.Width);
        Assert.Equal(ImageSendPolicy.MaxEdge * 3 / 4, plan.Height);
    }

    [Fact]
    public void ExactlyAtLimitIsNotScaled()
    {
        var plan = ImageSendPolicy.For(ImageSendPolicy.MaxEdge, ImageSendPolicy.MaxEdge, ImageSendPolicy.MaxBytes);
        Assert.False(plan.Scale);
    }

    [Fact]
    public void OversizedBytesButSmallEdgeStillScales()
    {
        // 字节超限但边长不大：仍要重编码（降质量 / 缩边），否则 prompt 里会塞进十几 MB 的 base64。
        var plan = ImageSendPolicy.For(1200, 900, ImageSendPolicy.MaxBytes * 3);
        Assert.True(plan.Scale);
        Assert.True(plan.Quality < 100);
    }

    [Fact]
    public void UnknownDimensionsFallBackToBytesRule()
    {
        var plan = ImageSendPolicy.For(0, 0, ImageSendPolicy.MaxBytes + 1);
        Assert.True(plan.Scale);
        // 读不出尺寸时不放大：以质量让步为主。
        Assert.Equal(0, plan.Width);
    }

    [Fact]
    public void DegenerateInputsDoNotThrow()
    {
        Assert.False(ImageSendPolicy.For(1, 1, 1).Scale);
        Assert.False(ImageSendPolicy.For(-5, -5, 0).Scale);
    }
}