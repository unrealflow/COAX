using Coax.Desktop;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// A3：组合根登记完整领域服务 / 工厂，全部可以从容器解析（ValidateOnBuild 之外再做一次显式回查），
/// 进程级服务是单例，按工作区 / 按会话的对象由工厂产出。
/// </summary>
public sealed class CompositionRootTests
{
    [Fact]
    public void CompositionRootResolvesInfrastructureDomainAndFactories()
    {
        using var provider = AppServices.Build();

        Assert.Same(provider.GetRequiredService<IUiDispatcher>(),
            provider.GetRequiredService<IUiDispatcher>());
        Assert.Same(provider.GetRequiredService<IAttentionService>(),
            provider.GetRequiredService<IAttentionService>());
        Assert.Same(provider.GetRequiredService<WorkspaceHost>(),
            provider.GetRequiredService<WorkspaceHost>());

        Assert.NotNull(provider.GetRequiredService<WorkspaceRuntimeFactory>());
        Assert.NotNull(provider.GetRequiredService<SessionControllerFactory>());
        Assert.NotNull(provider.GetRequiredService<OrchestratorServiceFactory>());
        Assert.NotNull(provider.GetRequiredService<McpToolSurfaceFactory>());
        Assert.NotNull(provider.GetRequiredService<SourceControlGateway>());
        Assert.NotNull(provider.GetRequiredService<MainViewModelFactory>());
    }

    [Fact]
    public async Task PerWorkspaceAutomationIsNeverShared()
    {
        var factory = new WorkspaceServiceFactory();
        var a = factory.CreateAutomation(Path.GetTempPath());
        var b = factory.CreateAutomation(Path.GetTempPath());
        try
        {
            Assert.NotSame(a, b);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public void SourceControlGatewayUsesTheSameStaticService()
    {
        var gateway = new SourceControlGateway();
        var root = Path.GetTempPath();
        var snapshot = gateway.Snapshot(root, max: 1);
        Assert.Equal(SourceControlService.IsRepo(root), snapshot.IsRepo);
    }
}
