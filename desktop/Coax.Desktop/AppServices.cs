using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Microsoft.Extensions.DependencyInjection;

namespace Coax.Desktop;

/// <summary>
/// 组合根（M2）：显式注册应用服务，不扫描程序集，保证 NativeAOT 裁剪安全。
/// <para>
/// 目前注册 UI 调度边界；Phase 1/2 的其余服务（剪贴板 / 对话框 / 窗口 / 调度器 / 领域服务）
/// 按同一份清单逐步加入。VM 通过构造函数接收服务，不自行 <c>new</c> 有状态服务。
/// </para>
/// </summary>
public static class AppServices
{
    /// <summary>建容器。每次调用返回独立实例（测试与探针各自一份）。</summary>
    public static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IUiDispatcher>(AvaloniaUiDispatcher.Shared);
        services.AddSingleton<IUiScheduler>(AvaloniaUiScheduler.Shared);
        services.AddSingleton<IClipboardService>(AvaloniaClipboardService.Shared);
        services.AddSingleton<IWindowService>(AvaloniaWindowService.Shared);
        services.AddSingleton<IDialogService>(InPanelDialogService.Shared);
        services.AddSingleton<IAttentionService>(AttentionService.Shared);
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }
}
