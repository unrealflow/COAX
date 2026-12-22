using System;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>ShellTheme 主题应用事件：单个订阅者异常不影响其他订阅者与后续通知。</summary>
public sealed class ShellThemeTests
{
    [Fact]
    public void ThemeApplied_Subscriber_Exception_Is_Isolated()
    {
        var calls = 0;
        Action handlers = () => throw new InvalidOperationException("boom");
        handlers += () => calls++;
        handlers += () => throw new ArgumentException("bad");
        handlers += () => calls++;

        var error = Record.Exception(() => ShellTheme.NotifyThemeSubscribers(handlers));

        Assert.Null(error);
        Assert.Equal(2, calls);
        ShellTheme.NotifyThemeSubscribers(null);
    }
}
