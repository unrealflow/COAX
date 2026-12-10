using System.Threading.Tasks;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class DialogServiceTests
{
    [Fact]
    public async Task NoHandlerDeniesByDefault()
    {
        var dialog = new InPanelDialogService();
        Assert.False(await dialog.ConfirmAsync("标题", "说明"));
    }

    [Fact]
    public async Task RegisteredHandlerAnswers()
    {
        var dialog = new InPanelDialogService
        {
            Handler = (title, message, _) => Task.FromResult(title == "ok"),
        };
        Assert.True(await dialog.ConfirmAsync("ok", "说明"));
        Assert.False(await dialog.ConfirmAsync("no", "说明"));
    }
}
