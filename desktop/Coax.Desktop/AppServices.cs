using Coax.Desktop.Services;
using Coax.Desktop.Services.Orchestrator;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Coax.Desktop;

/// <summary>
/// 组合根（M2 / A3）：显式注册应用服务，不扫描程序集，保证 NativeAOT 裁剪安全。
/// <para>
/// 基础设施（UI 边界 / 窗口 / 对话框 / 剪贴板 / 注意力）、进程级领域服务、按工作区构造的
/// 领域工厂与窗口 VM 工厂都从这份清单解析。VM 通过构造函数接收服务，不自行 <c>new</c> 有状态服务。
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
        // B4-2：UI 工作调度器经组合根注入（Program 启动时替换 UiWorkScheduler.Ui 后此处解析到同一实例）。
        services.AddSingleton(_ => UiWorkScheduler.Ui);
        services.AddSingleton<IUiScheduler>(AvaloniaUiScheduler.Shared);
        services.AddSingleton<IClipboardService>(AvaloniaClipboardService.Shared);
        services.AddSingleton<IWindowService>(AvaloniaWindowService.Shared);
        services.AddSingleton<IDialogService>(InPanelDialogService.Shared);
        // 领域：跨工作区共享的进程级服务。
        services.AddSingleton<IAttentionService>(AttentionService.Shared);
        services.AddSingleton(ProcessBudget.Shared);
        services.AddSingleton(TerminalSessionRegistry.Shared);
        services.AddSingleton(PtyHostClient.Shared);
        services.AddSingleton<WorkspaceHost>();
        // U-05：进程级 MemoryGuard worker 由组合根托管（独立宿主，B4-2 可直接接管）。
        services.AddSingleton<MemoryGuardHost>();
        // B4-2：进程级 cron 调度宿主（唯一计时器 + 共享作业表），由组合根注册并纳入关闭顺序表。
        services.AddSingleton(_ =>
        {
            var host = new AutomationCronHost();
            AutomationCronHost.SetCurrent(host);
            return host;
        });
        // B4-2：关闭顺序表（关窗与进程退出共用；计时器 → 通道 → 会话 → 后台释放排空）。
        services.AddSingleton(sp => new AppShutdownHooks
        {
            StopMemoryGuard = () => sp.GetRequiredService<MemoryGuardHost>().Stop(),
            StopAutomationCron = () => sp.GetRequiredService<AutomationCronHost>().Stop(),
            ShutdownQuickOpen = QuickOpenService.Shutdown,
            // 会话收尾之后再停 ACP 宿主与 COAX 私有 leader：leader 先于会话被杀会触发无谓的重连。
            ShutdownHostTransport = () =>
            {
                Coax.Acp.AcpHostTransport.Shutdown();
                Coax.Acp.Leader.GrokPrivateLeaderSupervisor.Shared.Shutdown();
                // SSH 远端模式：停远端 leader 与端口转发隧道（远端主机守护进程留给其它实例复用）。
                Coax.Acp.Remote.SshRemote.Shutdown();
                // Agent 独立进程：与 ACP 宿主同一收尾时机（父进程守望也会兜底）。
                Coax.Desktop.Services.Agent.AgentHostProcess.Shutdown();
                // 邮箱服务：停派发消费循环并关子进程（服务自带的父进程守望会兜底）。
                Coax.Desktop.Services.Mail.MailInboxHost.Stop();
                _ = Coax.Desktop.Services.Mail.MailServiceClient.Shared.DisposeAsync();
            },
            WaitToolOutput = Program.WaitForToolOutputReleases,
        });
        // 领域工厂：带运行时参数（cwd / 端口 / 会话）的对象一律经工厂构造，每工作区 / 每会话一份。
        services.AddSingleton<WorkspaceServiceFactory>();
        services.AddSingleton<WorkspaceRuntimeFactory>();
        services.AddSingleton<SessionControllerFactory>();
        services.AddSingleton<OrchestratorServiceFactory>();
        services.AddSingleton<McpToolSurfaceFactory>();
        services.AddSingleton<SourceControlGateway>();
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

    public MainWindowViewModel Create(string? cwd, string? autoRunPrompt) =>
        new(cwd, autoRunPrompt,
            _services.GetRequiredService<IUiDispatcher>(),
            _services.GetRequiredService<IUiScheduler>(),
            _services.GetRequiredService<IAttentionService>(),
            _services.GetRequiredService<IWindowService>(),
            _services.GetRequiredService<WorkspaceServiceFactory>(),
            _services.GetRequiredService<OrchestratorServiceFactory>(),
            _services.GetRequiredService<McpToolSurfaceFactory>(),
            _services.GetRequiredService<WorkspaceRuntimeFactory>(),
            cronHost: _services.GetRequiredService<AutomationCronHost>(),
            sessionControllers: _services.GetRequiredService<SessionControllerFactory>());
}

/// <summary>A3：工作区级领域对象（自动化调度）按 cwd 构造，不注册为跨工作区单例。</summary>
public sealed class WorkspaceServiceFactory
{
    public AutomationService CreateAutomation(string cwd, Action<string>? log = null) =>
        new(cwd, log);
}

/// <summary>A3：工作区运行时（终端 / worker / 工具桥 / MCP）由工厂构造。</summary>
public sealed class WorkspaceRuntimeFactory
{
    public WorkspaceRuntime Create(WorkspaceRuntimeOptions options) => new(options);
}

/// <summary>A3：每个会话一份控制层；UI 调度边界从组合根注入。</summary>
public sealed class SessionControllerFactory
{
    private readonly IUiDispatcher _ui;
    private readonly UiWorkScheduler? _workScheduler;

    public SessionControllerFactory(IUiDispatcher ui, UiWorkScheduler? workScheduler = null)
    {
        _ui = ui;
        _workScheduler = workScheduler;
    }

    public SessionController Create(SessionRuntime runtime, ISessionControllerHost host) =>
        new(runtime, host, _ui, _workScheduler ?? UiWorkScheduler.Ui);
}

/// <summary>A3：编排服务带 ports 与 cwd，按工作区构造。</summary>
public sealed class OrchestratorServiceFactory
{
    public OrchestratorService Create(OrchestratorPorts ports, string cwd) => new(ports, cwd);
}

/// <summary>A3：MCP 工具面带运行时选项，按工作区构造；工厂把组合根的实例传进 WorkspaceRuntime。</summary>
public sealed class McpToolSurfaceFactory
{
    public McpToolSurface Create(McpToolSurfaceOptions options, Action<string>? log = null) =>
        new(options, log);
}

/// <summary>A3：源代码管理数据源的显式入口（静态服务经组合根登记，便于替换与测试）。</summary>
public sealed class SourceControlGateway
{
    public RepoSnapshot Snapshot(string root, int max = SourceControlService.MaxEntries) =>
        SourceControlService.ReadSnapshot(root, max);

    public ScmDiff LoadDiff(string root, GitChange change) => SourceControlService.LoadDiff(root, change);

    public GitResult Run(string root, string[] args, int timeoutMs) =>
        SourceControlService.RunResult(root, args, timeoutMs);
}
