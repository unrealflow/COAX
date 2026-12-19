using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Notifications;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// X-06：自动化任务页与通知渠道页的删除确认（请求 → 确认条 → 取消 / Esc / 刷新保留数据 → 确认后写盘并刷新）。
/// 用临时 CHATACP_HOME 隔离共享配置，不触碰用户目录。
/// </summary>
public sealed class DeleteConfirmTests : IDisposable
{
    private readonly string? _previousHome;
    private readonly string _home;

    public DeleteConfirmTests()
    {
        _previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        _home = Path.Combine(Path.GetTempPath(), "coax-delete-confirm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("CHATACP_HOME", _home);
        ResetCronStore();
    }

    public void Dispose()
    {
        ResetCronStore();
        Environment.SetEnvironmentVariable("CHATACP_HOME", _previousHome);
        try
        {
            if (Directory.Exists(_home)) Directory.Delete(_home, true);
        }
        catch (Exception)
        {
            // 临时目录残留不影响断言。
        }
    }

    /// <summary>清空进程级 cron 静态状态（与 AutomationCronPersistenceTests 同一手法）。</summary>
    private static void ResetCronStore()
    {
        var type = typeof(AutomationService);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        type.GetField("CronLoaded", flags)!.SetValue(null, false);
        type.GetField("CronRev", flags)!.SetValue(null, 0L);
        foreach (var name in new[] { "CronJobs", "DeletedKeys", "CronOwners" })
        {
            var value = type.GetField(name, flags)!.GetValue(null)!;
            value.GetType().GetMethod("Clear")!.Invoke(value, null);
        }
    }

    [Fact]
    public void InlineConfirmBar_Puts_Cancel_Before_Confirm_So_Default_Focus_Is_Safe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var xaml = File.ReadAllText(Path.Combine(dir!.FullName, "desktop", "Coax.Desktop", "Controls", "InlineConfirmBar.axaml"));
        var cancel = xaml.IndexOf("Content=\"取消\"", StringComparison.Ordinal);
        var confirm = xaml.IndexOf("ConfirmText", StringComparison.Ordinal);
        Assert.True(cancel >= 0 && confirm >= 0 && cancel < confirm, "取消按钮应排在确认按钮之前，FocusTrap 默认焦点才落在取消上");
        Assert.Contains("FocusTrap.IsEnabled=\"True\"", xaml);
    }

    [Fact]
    public void Automation_RequestDelete_Requires_Confirm_And_Cancel_Keeps_Job()
    {
        var id = "del-" + Guid.NewGuid().ToString("N")[..6];
        AutomationService.UpsertJob(id, "每日巡检", "0 9 * * *", "巡检", _home, enabled: true);
        var page = new AutomationPageViewModel(() => Array.Empty<AutomationWorkspaceOption>(), () => _home,
            () => { }, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
        var row = Assert.Single(page.Tasks, r => r.Id == id);
        Assert.False(page.HasPendingDeleteTask);

        page.RequestDeleteCommand.Execute(row);
        Assert.True(page.HasPendingDeleteTask);
        Assert.Contains("每日巡检", page.PendingDeleteTaskText);
        Assert.Contains("不可恢复", page.PendingDeleteTaskText);
        Assert.Contains(AutomationService.AllJobs, j => j.Id == id);
        Assert.Single(page.Tasks);

        // 窗口 Esc 取消入口：只清 pending，数据保留。
        Assert.True(MainWindowViewModel.CancelPendingPageDeletes(null, page, null));
        Assert.False(page.HasPendingDeleteTask);
        Assert.Contains(AutomationService.AllJobs, j => j.Id == id);
        Assert.False(MainWindowViewModel.CancelPendingPageDeletes(null, page, null));

        page.RequestDeleteCommand.Execute(row);
        page.RefreshCommand.Execute(null);
        Assert.False(page.HasPendingDeleteTask);
        Assert.Contains(AutomationService.AllJobs, j => j.Id == id);

        page.RequestDeleteCommand.Execute(row);
        page.ConfirmDeleteCommand.Execute(null);
        Assert.False(page.HasPendingDeleteTask);
        Assert.DoesNotContain(AutomationService.AllJobs, j => j.Id == id);
        Assert.True(page.IsEmpty);
        Assert.Contains("已删除", page.StatusText);
    }

    [Fact]
    public void NotificationChannel_RequestDelete_Requires_Confirm_And_Cancel_Keeps_Channel()
    {
        FeishuChannelStore.Upsert(new FeishuChannel("qa", "https://example.invalid/hook"));
        var page = new NotificationChannelsPageViewModel(() => { });
        var row = Assert.Single(page.Channels);
        Assert.False(page.HasPendingDeleteChannel);

        page.RequestDeleteCommand.Execute(row);
        Assert.True(page.HasPendingDeleteChannel);
        Assert.Contains("qa", page.PendingDeleteChannelText);
        Assert.Contains("不可恢复", page.PendingDeleteChannelText);
        Assert.Contains(FeishuChannelStore.List(), c => c.Name == "qa");
        Assert.Single(page.Channels);

        Assert.True(MainWindowViewModel.CancelPendingPageDeletes(null, null, page));
        Assert.False(page.HasPendingDeleteChannel);
        Assert.Contains(FeishuChannelStore.List(), c => c.Name == "qa");
        Assert.False(MainWindowViewModel.CancelPendingPageDeletes(null, null, page));

        page.RequestDeleteCommand.Execute(row);
        page.RefreshCommand.Execute(null);
        Assert.False(page.HasPendingDeleteChannel);
        Assert.Contains(FeishuChannelStore.List(), c => c.Name == "qa");

        page.RequestDeleteCommand.Execute(row);
        page.ConfirmDeleteCommand.Execute(null);
        Assert.False(page.HasPendingDeleteChannel);
        Assert.Empty(page.Channels);
        Assert.DoesNotContain(FeishuChannelStore.List(), c => c.Name == "qa");
        Assert.Contains("已删除", page.StatusText);
    }
}
