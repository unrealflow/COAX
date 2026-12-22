using System;
using System.Linq;
using Avalonia;
using Coax.Desktop;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>渲染 / 合成后端环境变量解析：未设置、各后端值、未知值与大小写归一。</summary>
public sealed class ProgramRenderModeTests
{
    private static Win32RenderingMode[] R(string? env) => Program.RenderModesFor(env).ToArray();

    private static Win32CompositionMode[] C(string? env) => Program.CompositionModesFor(env).ToArray();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("angle")]
    [InlineData("ANGLE")]
    [InlineData("gpu")]
    [InlineData("GPU")]
    [InlineData("unknown")]
    [InlineData("Software2")]
    public void RenderModes_Default_And_Unknown_Use_AngleEgl_Then_Software(string? env)
    {
        Assert.Equal(new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Software }, R(env));
    }

    [Theory]
    [InlineData("software")]
    [InlineData("SOFTWARE")]
    [InlineData(" Software ")]
    public void RenderModes_Software_Only_Uses_Software(string? env)
    {
        Assert.Equal(new[] { Win32RenderingMode.Software }, R(env));
    }

    [Theory]
    [InlineData("vulkan")]
    [InlineData("VULKAN")]
    public void RenderModes_Vulkan_Uses_Vulkan_Then_Software(string? env)
    {
        Assert.Equal(new[] { Win32RenderingMode.Vulkan, Win32RenderingMode.Software }, R(env));
    }

    [Theory]
    [InlineData("wgl")]
    [InlineData("WGL")]
    public void RenderModes_Wgl_Uses_Wgl_Then_Software(string? env)
    {
        Assert.Equal(new[] { Win32RenderingMode.Wgl, Win32RenderingMode.Software }, R(env));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    public void CompositionModes_Default_And_Unknown_Use_WinUI_Then_Redirection(string? env)
    {
        Assert.Equal(new[]
        {
            Win32CompositionMode.WinUIComposition,
            Win32CompositionMode.RedirectionSurface,
        }, C(env));
    }

    [Theory]
    [InlineData("redirection", Win32CompositionMode.RedirectionSurface)]
    [InlineData("REDIRECTION", Win32CompositionMode.RedirectionSurface)]
    public void CompositionModes_Redirection_Only_Uses_Redirection(string env, Win32CompositionMode expected)
    {
        Assert.Equal(new[] { expected }, C(env));
    }

    [Theory]
    [InlineData("dxgi", Win32CompositionMode.LowLatencyDxgiSwapChain)]
    [InlineData("DXGI", Win32CompositionMode.LowLatencyDxgiSwapChain)]
    [InlineData("direct", Win32CompositionMode.DirectComposition)]
    [InlineData("Direct", Win32CompositionMode.DirectComposition)]
    public void CompositionModes_SingleBackend_Uses_That_Mode(string env, Win32CompositionMode expected)
    {
        Assert.Equal(new[] { expected }, C(env));
    }
}
