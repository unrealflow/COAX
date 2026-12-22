using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Coax.Desktop.Views;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>B4-4 C-13：静态计时器、静态事件与视图订阅的释放 / 配对。</summary>
public sealed class B4aC13Tests
{
    private static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static int CountEventSubscribers(object target, string fieldName)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            var field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field is null) continue;
            var handler = field.GetValue(target) as Delegate;
            return handler?.GetInvocationList().Length ?? 0;
        }
        return 0;
    }

    private static int CountStaticEventSubscribers(Type type, string fieldName)
    {
        var field = type.GetField(fieldName, BindingFlags.Static | BindingFlags.NonPublic);
        var handler = field?.GetValue(null) as Delegate;
        return handler?.GetInvocationList().Length ?? 0;
    }

    [Fact]
    public void QuickOpenService_Shutdown_Is_Idempotent_And_Stops_Persisting()
    {
        var home = TempDir("coax-qo-home-");
        var root = Path.Combine(home, "ws");
        Directory.CreateDirectory(root);
        var previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CHATACP_HOME", home);
            QuickOpenService.ResetForTest();
            QuickOpenService.Touch(root, "a.txt");
            QuickOpenService.Shutdown();
            Assert.True(QuickOpenService.ShutdownForTest);
            var flushes = QuickOpenService.FlushCountForTest;
            Assert.Equal(1, flushes);

            // 重复 Shutdown 幂等；收尾后 Touch 不再写盘 / 不再触碰已释放计时器。
            QuickOpenService.Shutdown();
            Assert.Equal(flushes, QuickOpenService.FlushCountForTest);
            QuickOpenService.Touch(root, "b.txt");
            QuickOpenService.Touch(root, "c.txt");
            Assert.False(QuickOpenService.PersistDirtyForTest);
            Assert.Equal(flushes, QuickOpenService.FlushCountForTest);
            Assert.Contains("c.txt", QuickOpenService.Recent(root));
        }
        finally
        {
            QuickOpenService.ResetForTest();
            Environment.SetEnvironmentVariable("CHATACP_HOME", previousHome);
            try { Directory.Delete(home, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public void QuickOpenSubscriptions_Attach_Detach_Does_Not_Double_Subscribe()
    {
        var dir = TempDir("coax-qo-sub-");
        var scheduler = new ManualUiScheduler();
        var vm1 = new QuickOpenViewModel(() => dir, _ => { }, new SynchronousUiDispatcher(), scheduler);
        var vm2 = new QuickOpenViewModel(() => dir, _ => { }, new SynchronousUiDispatcher(), scheduler);
        var propertyCalls = 0;
        var resultsCalls = 0;
        var subscriptions = new QuickOpenSubscriptions(
            (_, e) =>
            {
                if (e.PropertyName == nameof(QuickOpenViewModel.IsOpen)) propertyCalls++;
            },
            (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Add) resultsCalls++;
            });
        try
        {
            subscriptions.Attach(vm1);
            vm1.Results.Add(Hit("a.txt"));
            vm1.IsOpen = true;
            Assert.Equal(1, resultsCalls);
            Assert.Equal(1, propertyCalls);

            // 同实例重挂不叠加订阅。
            subscriptions.Attach(vm1);
            vm1.Results.Add(Hit("b.txt"));
            vm1.IsOpen = false;
            Assert.Equal(2, resultsCalls);
            Assert.Equal(2, propertyCalls);

            // 换 VM：旧 VM 不再收到通知，新 VM 只订阅一次。
            subscriptions.Attach(vm2);
            vm1.Results.Add(Hit("c.txt"));
            vm1.IsOpen = true;
            Assert.Equal(2, resultsCalls);
            Assert.Equal(2, propertyCalls);
            vm2.Results.Add(Hit("d.txt"));
            vm2.IsOpen = true;
            Assert.Equal(3, resultsCalls);
            Assert.Equal(3, propertyCalls);

            // 卸载：VM 静默。
            subscriptions.Attach(null);
            vm2.Results.Add(Hit("e.txt"));
            vm2.IsOpen = false;
            Assert.Equal(3, resultsCalls);
            Assert.Equal(3, propertyCalls);

            // 重新挂回：仍然只订阅一次。
            subscriptions.Attach(vm1);
            vm1.Results.Add(Hit("f.txt"));
            Assert.Equal(4, resultsCalls);
        }
        finally
        {
            subscriptions.Attach(null);
            vm1.Dispose();
            vm2.Dispose();
            try { Directory.Delete(dir, true); } catch { /* 临时目录 */ }
        }
    }

    private static QuickOpenHit Hit(string name)
        => new(Path.Combine(Path.GetTempPath(), name), name, name, "", 100, false);

    [Fact]
    public void QuickOpenViewModel_Dispose_Is_Idempotent()
    {
        var dir = TempDir("coax-qo-vm-");
        var scheduler = new ManualUiScheduler();
        var vm = new QuickOpenViewModel(() => dir, _ => { }, new SynchronousUiDispatcher(), scheduler);
        try
        {
            vm.Query = "abc";
            vm.Dispose();
            vm.Dispose();
            vm.Query = "def";
            scheduler.Advance(TimeSpan.FromSeconds(1));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public void AutomationPage_Dispose_Unsubscribes_Shared_Event_And_Is_Idempotent()
    {
        var before = CountStaticEventSubscribers(typeof(AutomationService), "ChangedShared");
        var page = new AutomationPageViewModel(
            () => Array.Empty<AutomationWorkspaceOption>(),
            () => Path.GetTempPath(),
            () => { },
            ui: new SynchronousUiDispatcher(),
            scheduler: new ManualUiScheduler());
        Assert.Equal(before + 1, CountStaticEventSubscribers(typeof(AutomationService), "ChangedShared"));
        page.Dispose();
        page.Dispose();
        Assert.Equal(before, CountStaticEventSubscribers(typeof(AutomationService), "ChangedShared"));
    }

    [Fact]
    public void RegisterRuntime_Subscribes_Once_And_Unregister_Removes_Subscription()
    {
        var dir = TempDir("coax-vm-rt-");
        MainWindowViewModel? vm = null;
        try
        {
            vm = new MainWindowViewModel(cwd: dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            var workspace = new WorkspaceState
            {
                Cwd = dir,
                WorkspaceId = "bg-rt",
                Automation = null!,
                Vpn = null!,
            };
            var runtime = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "s-1", Session = null! };
            var before = CountEventSubscribers(runtime.Rows, "CollectionChanged");
            vm.RegisterRuntime(workspace, runtime);
            Assert.Equal(before + 1, CountEventSubscribers(runtime.Rows, "CollectionChanged"));
            var handler = runtime.RowsChangedHandler;
            Assert.NotNull(handler);
            vm.RegisterRuntime(workspace, runtime);
            Assert.Equal(before + 1, CountEventSubscribers(runtime.Rows, "CollectionChanged"));
            Assert.Same(handler, runtime.RowsChangedHandler);
            vm.UnregisterRuntime(workspace, runtime);
            // UnregisterRuntime 退订视图模型处理器，同时 DetachRows 退订运行时自身的记账订阅。
            Assert.Equal(0, CountEventSubscribers(runtime.Rows, "CollectionChanged"));
            Assert.Null(runtime.RowsChangedHandler);
        }
        finally
        {
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public void RegisterSuperRuntime_Switches_Subscription_To_New_Runtime()
    {
        var dir = TempDir("coax-vm-super-");
        MainWindowViewModel? vm = null;
        try
        {
            vm = new MainWindowViewModel(cwd: dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            var first = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "super-1", Session = null! };
            var second = new SessionRuntime(new SynchronousUiDispatcher()) { LocalId = "super-2", Session = null! };
            var b1 = CountEventSubscribers(first.Rows, "CollectionChanged");
            var b2 = CountEventSubscribers(second.Rows, "CollectionChanged");
            vm.RegisterSuperRuntime(first);
            Assert.Equal(b1 + 1, CountEventSubscribers(first.Rows, "CollectionChanged"));
            Assert.Equal(b2, CountEventSubscribers(second.Rows, "CollectionChanged"));
            vm.RegisterSuperRuntime(second);
            Assert.Equal(b1, CountEventSubscribers(first.Rows, "CollectionChanged"));
            Assert.Equal(b2 + 1, CountEventSubscribers(second.Rows, "CollectionChanged"));
            vm.RegisterSuperRuntime(second);
            Assert.Equal(b2 + 1, CountEventSubscribers(second.Rows, "CollectionChanged"));
            // 关窗收尾：Super 运行时的行订阅与四回调一并清掉。
            vm.StopSuperagentMonitor();
            Assert.Equal(0, CountEventSubscribers(second.Rows, "CollectionChanged"));
            Assert.Null(second.ForgetUnreadPending);
            Assert.Null(second.ForgetUnreadPendingRow);
            Assert.Null(second.FlushPendingRowAppends);
            Assert.Null(second.DiscardPendingRowAppends);
        }
        finally
        {
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public async Task ActivateSession_Repeated_Current_Keeps_Streaming_Row_Unread_Pending()
    {
        var dir = TempDir("coax-vm-reactivate-");
        MainWindowViewModel? vm = null;
        GrokSession? session = null;
        try
        {
            vm = new MainWindowViewModel(cwd: dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            session = new GrokSession(new GrokSessionOptions { Cwd = dir });
            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "session-1",
                Session = session,
            };
            vm.RegisterRuntime(vm.State, runtime);
            Assert.Same(runtime, vm.ActiveSessionRuntime);

            // 贴底登记的流式行进入未读待补计；上翻后重复激活当前会话不得清掉它。
            var row = new AssistantRow("先来一段");
            runtime.Rows.Add(row);
            Assert.Equal(1, vm.Stream.UnreadPendingCountForTest);
            vm.Stream.ReportAtBottom(false);
            vm.ActivateSession(runtime);
            Assert.Equal(1, vm.Stream.UnreadPendingCountForTest);

            row.AppendStreaming("续写");
            vm.NoteStreamedText(row);
            Assert.Equal(1, vm.Stream.UnreadCount);
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync(); } catch (Exception) { /* 已停 */ }
            }
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    [Fact]
    public void DetachSharedEvents_Removes_Static_Subscriptions_And_Is_Idempotent()
    {
        var dir = TempDir("coax-vm-detach-");
        var themeBefore = CountEventSubscribers(ShellTheme.Shared, "PropertyChanged");
        var sharedBefore = CountStaticEventSubscribers(typeof(AutomationService), "ChangedShared");
        MainWindowViewModel? vm = null;
        try
        {
            vm = new MainWindowViewModel(cwd: dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            Assert.Equal(themeBefore + 1, CountEventSubscribers(ShellTheme.Shared, "PropertyChanged"));
            Assert.Equal(sharedBefore + 1, CountStaticEventSubscribers(typeof(AutomationService), "ChangedShared"));
            vm.DetachSharedEvents();
            vm.DetachSharedEvents();
            Assert.Equal(themeBefore, CountEventSubscribers(ShellTheme.Shared, "PropertyChanged"));
            Assert.Equal(sharedBefore, CountStaticEventSubscribers(typeof(AutomationService), "ChangedShared"));
        }
        finally
        {
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch { /* 临时目录 */ }
        }
    }
}
