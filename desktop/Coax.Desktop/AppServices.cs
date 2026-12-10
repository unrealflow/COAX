using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.DependencyInjection;

namespace Coax.Desktop;

/// <summary>
/// 组合根（M2）：显式注册应用服务，不扫描程序集，保证 NativeAOT 裁剪安全。
/// <para>
/// A3：基础设施（UI 边界 / 窗口 / 对话框 / 剪贴板 / 注意力）、进程级领域服务与窗口 VM 工厂
/// 都从这份清单解析。VM 通过构造函数接收服务，不自行 <c>new</c> 有状态服务。
/// </para>
/// </summary>
public static class AppServices
{
    /// <summary>建容器。每次调用返回独立实例（测试与探针各自一份）。</summary>
    public static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        // 基础设施：UI 线程边界。
        services.AddSingleton<IUiDispatcher>(AvaloniaUiDispatcher.Shared);
        services.AddSingleton<IUiScheduler>(AvaloniaUiScheduler.Shared);
        services.AddSingleton<IClipboardService>(AvaloniaClipboardService.Shared);
        services.AddSingleton<IWindowService>(AvaloniaWindowService.Shared);
        services.AddSingleton<IDialogService>(InPanelDialogService.Shared);
        // 领域：跨工作区共享的进程级服务。
        services.AddSingleton<IAttentionService>(AttentionService.Shared);
        services.AddSingleton(ProcessBudget.Shared);
        services.AddSingleton(TerminalSessionRegistry.Shared);
        services.AddSingleton(PtyHostClient.Shared);
        // 工厂：带运行时参数（cwd / autorun）的窗口 VM。
        services.AddSingleton<MainViewModelFactory>();
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }
}

/// <summary>
/// A3: the window view model is built by the container (runtime cwd / autorun are the only
/// parameters that arrive after the container exists). Tests resolve the factory the same way.
/// </summary>
public sealed class MainViewModelFactory
{
    private readonly IServiceProvider _services;

    public MainViewModelFactory(IServiceProvider services) => _services = services;

    public ViewModels.MainWindowViewModel Create(string? cwd, string? autoRunPrompt) =>
        new(cwd, autoRunPrompt,
            _services.GetRequiredService<IUiDispatcher>(),
            _services.GetRequiredService<IUiScheduler>(),
            _services.GetRequiredService<IAttentionService>(),
            _services.GetRequiredService<IWindowService>());
}
