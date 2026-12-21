using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>收口修复：StopSessionAsync 的 finally 保底与动效策略同步不覆盖用户覆盖。</summary>
public sealed class ArchPolishCloseoutTests
{
    [Fact]
    public async Task StopSessionAsync_Stops_Session_When_PreStop_Cleanup_Throws()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-stop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        MainWindowViewModel? vm = null;
        GrokSession? session = null;
        try
        {
            vm = new MainWindowViewModel(cwd: dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            session = new GrokSession(new GrokSessionOptions { Cwd = dir });
            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "stop-1",
                Session = session,
                // ReleaseLeaderSession 先释放监听句柄：这里抛出模拟前置清理失败。
                LeaderClaimWatch = new ThrowingDisposable(),
            };
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => vm.StopSessionAsync(runtime));
            Assert.Equal("leader-watch-dispose", ex.Message);

            var connection = typeof(GrokSession)
                .GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
            var intentional = (bool)connection.GetType()
                .GetField("_intentionalStop", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
            Assert.True(intentional);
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
    public void SyncMotionFromPolicy_Refreshes_Display_Without_Writing_User_Override()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-motion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = MotionPolicy.UserOverride;
        MainWindowViewModel? vm = null;
        try
        {
            MotionPolicy.UserOverride = null;
            vm = new MainWindowViewModel(cwd: dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            var baseline = MotionPolicy.Enabled;
            Assert.Equal(baseline, vm.MotionEnabled);
            Assert.Equal(!baseline, vm.MotionOff);

            MotionPolicy.UserOverride = !baseline;
            vm.SyncMotionFromPolicy();
            Assert.Equal(!baseline, vm.MotionEnabled);
            Assert.Equal(baseline, vm.MotionOff);
            Assert.Equal(!baseline, MotionPolicy.UserOverride);

            MotionPolicy.UserOverride = null;
            vm.SyncMotionFromPolicy();
            Assert.Equal(MotionPolicy.Enabled, vm.MotionEnabled);
            Assert.Null(MotionPolicy.UserOverride);
        }
        finally
        {
            MotionPolicy.UserOverride = previous;
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    [Fact]
    public void AccessibilityNames_Treats_Path_And_Collision_Suffix_Ids_As_Positional()
    {
        Assert.True(AccessibilityNames.IsPositional("#0/2/5"));
        Assert.True(AccessibilityNames.IsPositional("Button#2"));
        Assert.True(AccessibilityNames.IsPositional("ComposerInput#12"));
        Assert.False(AccessibilityNames.IsPositional("ComposerInput"));
        Assert.False(AccessibilityNames.IsPositional("ScmView#bad"));
        Assert.False(AccessibilityNames.IsPositional("quickopen:docs/notes#2"));
        Assert.False(AccessibilityNames.IsPositional("scm-list:src/a#3"));
        Assert.False(AccessibilityNames.IsPositional("scm-tree:dir/b#12"));
        Assert.False(AccessibilityNames.IsPositional("file:assets/logo#2"));
        Assert.False(AccessibilityNames.IsPositional(null));
    }

    private sealed class ThrowingDisposable : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("leader-watch-dispose");
    }
}
