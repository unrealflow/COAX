using System.Threading.Tasks;
using Coax.Desktop;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class UiDispatcherTests
{
    [Fact]
    public void CompositionRootResolvesUiDispatcher()
    {
        using var provider = AppServices.Build();
        Assert.NotNull(provider.GetRequiredService<IUiDispatcher>());
        Assert.NotNull(provider.GetRequiredService<IUiScheduler>());
        Assert.NotNull(provider.GetRequiredService<IClipboardService>());
    }

    [Fact]
    public void CompositionRootResolvesEveryRegisteredService()
    {
        using var provider = AppServices.Build();
        Assert.NotNull(provider.GetRequiredService<IWindowService>());
        Assert.NotNull(provider.GetRequiredService<IDialogService>());
        Assert.NotNull(provider.GetRequiredService<IAttentionService>());
        Assert.NotNull(provider.GetRequiredService<MainViewModelFactory>());
        Assert.Same(ProcessBudget.Shared, provider.GetRequiredService<ProcessBudget>());
        Assert.Same(TerminalSessionRegistry.Shared, provider.GetRequiredService<TerminalSessionRegistry>());
    }

    [Fact]
    public void SynchronousDispatcherRunsInline()
    {
        IUiDispatcher ui = new SynchronousUiDispatcher();
        var ran = 0;
        ui.Post(() => ran++);
        Assert.Equal(1, ran);
        Assert.True(ui.CheckAccess());
    }

    [Fact]
    public async Task SynchronousDispatcherInvokeAsyncRunsInline()
    {
        IUiDispatcher ui = new SynchronousUiDispatcher();
        var result = await ui.InvokeAsync(() => 42);
        Assert.Equal(42, result);

        var asyncResult = await ui.InvokeAsync(async () =>
        {
            await Task.Yield();
            return 7;
        });
        Assert.Equal(7, asyncResult);
    }
}
