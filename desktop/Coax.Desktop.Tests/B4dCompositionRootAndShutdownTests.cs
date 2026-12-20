using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B4-D（B4-2）：组合根托管（cron 宿主 / 关闭顺序表 / SessionController 工厂与窄接口 / 静态隔离复位）。
/// 关闭顺序由记录器断言；cron 跨实例释放不影响进程级计时器与其他工作区。
/// </summary>
public sealed class B4dCompositionRootAndShutdownTests
{
    [Fact]
    public void CompositionRoot_Hosts_Cron_Host_And_Injects_SessionController_Dependencies()
    {
        using var provider = AppServices.Build();
        var cronHost = provider.GetRequiredService<AutomationCronHost>();
        Assert.Same(cronHost, provider.GetRequiredService<AutomationCronHost>());
        Assert.Same(cronHost, AutomationCronHost.Current);
        Assert.Same(UiWorkScheduler.Ui, provider.GetRequiredService<UiWorkScheduler>());

        var ui = new SynchronousUiDispatcher();
        var scheduler = new UiWorkScheduler(ui);
        var factory = new SessionControllerFactory(ui, scheduler);
        var runtime = new SessionRuntime(ui) { LocalId = "b4d-a", Session = null! };
        var proxy = DispatchProxy.Create<ISessionControllerHost, RecordingHostProxy>();
        var controller = factory.Create(runtime, proxy);
        Assert.Same(ui, ReadField<IUiDispatcher>(controller, "_ui"));
        Assert.Same(scheduler, ReadField<UiWorkScheduler>(controller, "_workScheduler"));

        var containerFactory = provider.GetRequiredService<SessionControllerFactory>();
        var containerController = containerFactory.Create(new SessionRuntime { LocalId = "b4d-b", Session = null! }, proxy);
        Assert.Same(provider.GetRequiredService<IUiDispatcher>(), ReadField<IUiDispatcher>(containerController, "_ui"));
        Assert.Same(provider.GetRequiredService<UiWorkScheduler>(),
            ReadField<UiWorkScheduler>(containerController, "_workScheduler"));
    }

    [Fact]
    public async Task SessionController_CreateAsync_Without_Factory_Remains_Compatible()
    {
        var parameter = typeof(SessionController)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(SessionController.CreateAsync))
            .GetParameters()
            .Last();
        Assert.Equal("sessionControllers", parameter.Name);
        Assert.True(parameter.IsOptional);
        Assert.Null(parameter.DefaultValue);

        var workspace = new WorkspaceState
        {
            Cwd = Path.GetTempPath(),
            WorkspaceId = "b4d-ws",
            Automation = null!,
            Vpn = null!,
        };
        var proxy = DispatchProxy.Create<ISessionControllerHost, RecordingHostProxy>();
        var created = await SessionController.CreateAsync(proxy, workspace, loadSessionId: null);
        Assert.Null(created);
    }

    [Fact]
    public async Task Shutdown_Window_Close_Path_Follows_Order_Table()
    {
        var order = new List<string>();
        var hooks = RecordingHooks(order);
        AppShutdown.StopBeforeSessions(hooks);
        await AppShutdown.StopSessionsAsync(hooks, () =>
        {
            order.Add("sessions");
            return Task.CompletedTask;
        });
        string[] expected = ["memory-guard", "automation-cron", "quick-open", "sessions", "acp-host"];
        Assert.Equal(expected, order);
        Assert.Equal(expected, hooks.Executed);
    }

    [Fact]
    public async Task Shutdown_Order_Table_Stops_Sessions_Before_Acp_Host()
    {
        var sessionsIndex = Array.IndexOf(AppShutdown.Order, "sessions");
        var hostIndex = Array.IndexOf(AppShutdown.Order, "acp-host");
        Assert.True(sessionsIndex >= 0);
        Assert.True(hostIndex > sessionsIndex);

        var order = new List<string>();
        var sessionsStopped = false;
        var hooks = new AppShutdownHooks
        {
            ShutdownHostTransport = () =>
            {
                // 宿主传输只能在会话收尾完成之后被杀，否则会话通道断开会被当成崩溃并触发恢复 / 重连。
                Assert.True(sessionsStopped);
                order.Add("acp-host");
            },
        };
        await AppShutdown.StopSessionsAsync(hooks, async () =>
        {
            await Task.Yield();
            sessionsStopped = true;
            order.Add("sessions");
        });
        Assert.Equal(["sessions", "acp-host"], order);
        Assert.Equal(["sessions", "acp-host"], hooks.Executed);
    }

    [Fact]
    public void CompositionRoot_Replacing_Lazy_Cron_Host_Stops_Its_Timer()
    {
        var previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        var home = Path.Combine(Path.GetTempPath(), "coax-b4d-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            AutomationService.ResetForTest();
            var lazy = AutomationService.Host;
            lazy.Start();
            Assert.True(lazy.IsRunning);
            Assert.NotNull(lazy.Timer);

            using var provider = AppServices.Build();
            var cronHost = provider.GetRequiredService<AutomationCronHost>();
            Assert.NotSame(lazy, cronHost);
            Assert.Same(cronHost, AutomationCronHost.Current);
            Assert.Same(cronHost, AutomationService.Host);
            Assert.False(lazy.IsRunning);
            Assert.Null(lazy.Timer);
        }
        finally
        {
            AutomationService.ResetForTest();
            Environment.SetEnvironmentVariable("CHATACP_HOME", previousHome);
            try { Directory.Delete(home, true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public void Shutdown_Process_Exit_Path_Follows_Order_Table()
    {
        var order = new List<string>();
        var hooks = RecordingHooks(order);
        AppShutdown.RunExitTail(hooks);
        string[] expected = ["memory-guard", "automation-cron", "quick-open", "acp-host", "tool-output"];
        Assert.Equal(expected, order);
        Assert.Equal(expected, hooks.Executed);
    }

    [Fact]
    public async Task Shutdown_Continues_After_Throwing_Hook()
    {
        var order = new List<string>();
        var hooks = new AppShutdownHooks
        {
            StopMemoryGuard = () => throw new InvalidOperationException("boom"),
            StopAutomationCron = () => order.Add("automation-cron"),
            ShutdownQuickOpen = () => order.Add("quick-open"),
            ShutdownHostTransport = () => order.Add("acp-host"),
            WaitToolOutput = () => order.Add("tool-output"),
        };
        await AppShutdown.RunAllAsync(hooks, () =>
        {
            order.Add("sessions");
            return Task.CompletedTask;
        });
        string[] expected = ["automation-cron", "quick-open", "sessions", "acp-host", "tool-output"];
        Assert.Equal(expected, order);
        Assert.Equal(AppShutdown.Order, hooks.Executed);
    }

    [Fact]
    public async Task Automation_Cron_Dispose_Removes_Only_Its_Owner_And_Keeps_Process_Timer()
    {
        var previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        var home = Path.Combine(Path.GetTempPath(), "coax-b4d-cron-" + Guid.NewGuid().ToString("N"));
        var wsA = Path.Combine(home, "ws-a");
        var wsB = Path.Combine(home, "ws-b");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        AutomationService.ResetForTest();
        var sharedChanges = 0;
        var aChanges = 0;
        var bChanges = 0;
        Action onShared = () => Interlocked.Increment(ref sharedChanges);
        AutomationService.ChangedShared += onShared;
        var a = new AutomationService(wsA);
        var b = new AutomationService(wsB);
        try
        {
            a.Changed += () => Interlocked.Increment(ref aChanges);
            b.Changed += () => Interlocked.Increment(ref bChanges);
            var host = AutomationService.Host;
            Assert.Equal(2, host.Owners.Count);
            a.StartScheduler();
            Assert.True(host.IsRunning);
            Assert.NotNull(host.Timer);

            await a.DisposeAsync();

            Assert.True(host.IsRunning);
            Assert.NotNull(host.Timer);
            Assert.Single(host.Owners);

            var fired = new TaskCompletionSource<CronJob>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.JobFired += job => fired.TrySetResult(job);
            var added = b.AddJob("b4d-job", "0 9 * * *", "prompt");
            Assert.True(AutomationService.FireNow(added.Id, wsB));
            var delivered = await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(added.Id, delivered.Id);
            Assert.True(bChanges > 0);
            Assert.True(sharedChanges > 0);
            Assert.Equal(0, aChanges);
        }
        finally
        {
            AutomationService.ChangedShared -= onShared;
            await a.DisposeAsync();
            await b.DisposeAsync();
            AutomationService.ResetForTest();
            Environment.SetEnvironmentVariable("CHATACP_HOME", previousHome);
            try { Directory.Delete(home, true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public void Automation_ResetForTest_Clears_Shared_State_And_Stops_Timer()
    {
        var previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        var home = Path.Combine(Path.GetTempPath(), "coax-b4d-reset-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(home, "ws");
        Directory.CreateDirectory(workspace);
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            AutomationService.ResetForTest();
            var host = AutomationService.Host;
            Assert.False(host.Loaded);
            Assert.False(host.IsRunning);
            Assert.Empty(host.Jobs);
            Assert.Empty(host.Owners);
            Assert.Empty(host.DeletedKeys);
            Assert.Null(host.Timer);

            var service = new AutomationService(workspace);
            service.StartScheduler();
            service.AddJob("j1", "0 9 * * *", "prompt");
            Assert.True(host.IsRunning);
            Assert.True(host.Loaded);
            Assert.NotEmpty(host.Jobs);
            Assert.Single(host.Owners);
            Assert.NotNull(host.Timer);

            AutomationService.ResetForTest();

            Assert.False(host.Loaded);
            Assert.False(host.IsRunning);
            Assert.Empty(host.Jobs);
            Assert.Empty(host.Owners);
            Assert.Empty(host.DeletedKeys);
            Assert.Null(host.Timer);
            Assert.Equal(0, host.Rev);
        }
        finally
        {
            AutomationService.ResetForTest();
            Environment.SetEnvironmentVariable("CHATACP_HOME", previousHome);
            try { Directory.Delete(home, true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public void Narrow_Host_Interfaces_Keep_Composite_And_DispatchProxy_Compatibility()
    {
        Type[] narrow =
        [
            typeof(ISessionUpdateSink),
            typeof(ISessionDiagnostics),
            typeof(ISessionLeaderHost),
            typeof(ISessionUiBridge),
            typeof(ISessionLifecycleHost),
        ];
        foreach (var iface in narrow)
        {
            Assert.True(iface.IsAssignableFrom(typeof(ISessionControllerHost)));
            Assert.True(iface.IsAssignableFrom(typeof(SessionHostAdapter)));
        }
        Assert.True(typeof(ISessionControllerHost).IsAssignableFrom(typeof(SessionHostAdapter)));

        var proxy = DispatchProxy.Create<ISessionControllerHost, RecordingHostProxy>();
        var recording = (RecordingHostProxy)(object)proxy;
        ((ISessionUpdateSink)proxy).RefreshQueued();
        ((ISessionDiagnostics)proxy).LogBacklog(null!);
        ((ISessionLeaderHost)proxy).ReleaseLeaderSession(null!);
        Assert.Contains(nameof(ISessionUpdateSink.RefreshQueued), recording.Calls);
        Assert.Contains(nameof(ISessionDiagnostics.LogBacklog), recording.Calls);
        Assert.Contains(nameof(ISessionLeaderHost.ReleaseLeaderSession), recording.Calls);
    }

    [Fact]
    public void Static_Isolation_Points_Clears_Shared_State()
    {
        ImageDecoder.ClearSharedCache();
        var (_, _, entries, bytes) = ImageDecoder.DescribeSharedCache();
        Assert.Equal(0, entries);
        Assert.Equal(0L, bytes);
        Assert.True(ImageDecoder.ActiveLeasesForTest >= 0);

        SharedConfig.InvalidateAgentsCache();
        SharedConfig.InvalidateAutoContinueCache();

        try
        {
            QuickOpenService.EnsureInitialized();
            QuickOpenService.ResetForTest();
            Assert.False(QuickOpenService.ShutdownForTest);
            Assert.False(QuickOpenService.PersistDirtyForTest);
        }
        finally
        {
            QuickOpenService.ResetForTest();
        }
    }

    private static AppShutdownHooks RecordingHooks(List<string> order) => new()
    {
        StopMemoryGuard = () => order.Add("memory-guard"),
        StopAutomationCron = () => order.Add("automation-cron"),
        ShutdownQuickOpen = () => order.Add("quick-open"),
        ShutdownHostTransport = () => order.Add("acp-host"),
        WaitToolOutput = () => order.Add("tool-output"),
    };

    private static T ReadField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private class RecordingHostProxy : DispatchProxy
    {
        public List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is not null)
            {
                lock (Calls) Calls.Add(targetMethod.Name);
                if (targetMethod.ReturnType == typeof(Task<bool>))
                    return Task.FromResult(false);
                if (targetMethod.ReturnType == typeof(Task))
                    return Task.CompletedTask;
                if (targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void))
                    return Activator.CreateInstance(targetMethod.ReturnType);
            }
            return null;
        }
    }
}
