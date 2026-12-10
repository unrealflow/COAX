using System.Threading.Tasks;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class ClipboardServiceTests
{
    [Fact]
    public async Task InMemoryClipboardRoundTrips()
    {
        var clipboard = new InMemoryClipboardService();
        await clipboard.SetTextAsync("hello");
        Assert.Equal("hello", await clipboard.GetTextAsync());
        Assert.Single(clipboard.Writes);
    }

    [Fact]
    public async Task InMemoryClipboardKeepsLastWrite()
    {
        var clipboard = new InMemoryClipboardService();
        await clipboard.SetTextAsync("a");
        await clipboard.SetTextAsync("b");
        Assert.Equal("b", await clipboard.GetTextAsync());
        Assert.Equal(["a", "b"], clipboard.Writes);
    }
}
