using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Notifications;
using Coax.Desktop.Services.Superagent;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 通知渠道并列面板的窗口接线与渠道管理命令。
/// 面板与自动化 / TODO 同级：都走 <see cref="ShowMainPanel"/>，同一时刻只显示一个。
/// 回合通知由「Primary 回合推飞书」自动化作业负责，本文件不挂回合结束钩子。
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>通知渠道页是否占据主区（派生自主面板）。</summary>
    public bool ChannelsPageOpen => CurrentMainPanel == MainPanel.Channels;

    /// <summary>通知渠道页视图模型；首次打开才创建。</summary>
    [ObservableProperty]
    private NotificationChannelsPageViewModel? _notificationChannelsPage;

    private void EnsureNotificationChannelsPage()
    {
        NotificationChannelsPage ??= new NotificationChannelsPageViewModel(CloseChannelsPage, ShowToast);
        NotificationChannelsPage.RefreshCommand.Execute(null);
        OnPropertyChanged(nameof(NotificationChannelsPage));
    }

    [RelayCommand]
    private void OpenChannelsPage() => ShowMainPanel(MainPanel.Channels);

    [RelayCommand]
    private void CloseChannelsPage()
    {
        if (CurrentMainPanel == MainPanel.Channels) ShowMainPanel(MainPanel.Conversation);
    }

    [RelayCommand]
    private void ToggleChannelsPage() =>
        ShowMainPanel(CurrentMainPanel == MainPanel.Channels ? MainPanel.Conversation : MainPanel.Channels);

    // ───────────────────────── Super agent 渠道命令 ─────────────────────────

    SuperagentOutcome ISuperagentCommandHost.NotificationChannelsList()
    {
        var array = new JsonArray();
        foreach (var channel in FeishuChannelStore.List())
        {
            array.Add((JsonNode)new JsonObject
            {
                ["name"] = channel.Name,
                ["kind"] = FeishuChannelStore.KindOf(channel),
                ["endpoint"] = FeishuChannelStore.EndpointOf(channel),
                ["enabled"] = channel.Enabled,
                ["domain"] = channel.Domain,
            });
        }
        return SuperagentOutcome.Ok(new JsonObject { ["channels"] = array });
    }

    SuperagentOutcome ISuperagentCommandHost.NotificationChannelUpsert(string name, string? domain,
        string? webhook, string? signSecret, string? chatId, string? appId, string? appSecret, bool? enabled)
    {
        var clean = name?.Trim() ?? "";
        if (clean.Length == 0) return SuperagentOutcome.Fail("CHANNEL_BAD_ARGS", "渠道名不能为空");
        var existing = FeishuChannelStore.List()
            .FirstOrDefault(c => string.Equals(c.Name, clean, StringComparison.OrdinalIgnoreCase));
        var channel = new FeishuChannel(
            clean,
            webhook is null ? existing?.Webhook : Blank(webhook),
            signSecret is null ? existing?.SignSecret : Blank(signSecret),
            chatId is null ? existing?.ChatId : Blank(chatId),
            appId is null ? existing?.AppId : Blank(appId),
            appSecret is null ? existing?.AppSecret : Blank(appSecret),
            domain is null ? existing?.Domain ?? "feishu"
                : string.Equals(domain.Trim(), "lark", StringComparison.OrdinalIgnoreCase) ? "lark" : "feishu",
            enabled ?? existing?.Enabled ?? true);
        if (FeishuChannelStore.Validate(channel) is { } error)
            return SuperagentOutcome.Fail("CHANNEL_BAD_ARGS", error);
        try
        {
            FeishuChannelStore.Upsert(channel);
            return SuperagentOutcome.Ok(new JsonObject
            {
                ["name"] = channel.Name,
                ["kind"] = FeishuChannelStore.KindOf(channel),
                ["endpoint"] = FeishuChannelStore.EndpointOf(channel),
                ["enabled"] = channel.Enabled,
            });
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("CHANNEL_WRITE_FAILED", FeishuChannelStore.Redact(ex.Message));
        }
    }

    SuperagentOutcome ISuperagentCommandHost.NotificationChannelDelete(string name)
    {
        try
        {
            return FeishuChannelStore.Delete(name)
                ? SuperagentOutcome.Ok(new JsonObject { ["name"] = name, ["deleted"] = true })
                : SuperagentOutcome.Fail("CHANNEL_NOT_FOUND", "渠道不存在：" + name);
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("CHANNEL_DELETE_FAILED", FeishuChannelStore.Redact(ex.Message));
        }
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.NotificationChannelTestAsync(string name)
    {
        var channel = FeishuChannelStore.List()
            .FirstOrDefault(c => string.Equals(c.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (channel is null) return SuperagentOutcome.Fail("CHANNEL_NOT_FOUND", "渠道不存在：" + name);
        var watch = Stopwatch.StartNew();
        var result = await FeishuCard.SendAsync(new FeishuCardOptions(
            JobName: "COAX 渠道测试",
            Status: FeishuCardStatus.Info,
            FinalText: $"这是一张来自 COAX 的渠道测试卡片：**{channel.Name}**。\n\n收到即表示该渠道可用。",
            Title: "COAX 渠道测试",
            Meta: ["via super notification tool"]), [channel.Name]).ConfigureAwait(false);
        watch.Stop();
        return result.Ok
            ? SuperagentOutcome.Ok(new JsonObject
            {
                ["name"] = channel.Name,
                ["ok"] = true,
                ["via"] = result.Via,
                ["elapsedMs"] = watch.ElapsedMilliseconds,
            })
            : SuperagentOutcome.Fail("CHANNEL_TEST_FAILED",
                FeishuChannelStore.Redact(result.Error ?? "未知错误"));
    }

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
