using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>通知渠道列表的一行；测试结果只留在内存，不写盘。</summary>
public sealed partial class NotificationChannelRow : ObservableObject
{
    public NotificationChannelRow(FeishuChannel channel)
    {
        Channel = channel;
        Name = channel.Name;
        Enabled = channel.Enabled;
        Kind = FeishuChannelStore.KindOf(channel);
        Endpoint = FeishuChannelStore.EndpointOf(channel);
        EnabledText = Enabled ? "已启用" : "已停用";
        ToggleText = Enabled ? "停用" : "启用";
    }

    public FeishuChannel Channel { get; }

    public string Name { get; }

    public bool Enabled { get; }

    public string Kind { get; }

    public string Endpoint { get; }

    public string EnabledText { get; }

    public string ToggleText { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestText))]
    private string _testText = "";

    [ObservableProperty]
    private bool _isTesting;

    public bool HasTestText => TestText.Length > 0;
}

/// <summary>
/// 「通知渠道」并列面板：与自动化任务 / TODO 同级的顶层页。
/// 负责渠道 CRUD、启停与逐渠道测试；数据写回 <c>~/.chatacp/coax-channels.jsonc</c>（JSONC）。
/// </summary>
public sealed partial class NotificationChannelsPageViewModel : ObservableObject
{
    private readonly Action _close;
    private readonly Action<string>? _toast;
    private string _editingName = "";
    public NotificationChannelsPageViewModel(Action close, Action<string>? toast = null)
    {
        _close = close;
        _toast = toast;
        Refresh();
    }

    public ObservableCollection<NotificationChannelRow> Channels { get; } = [];

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _countText = "";

    public bool IsEmpty => Channels.Count == 0;

    [ObservableProperty]
    private bool _drawerOpen;

    [ObservableProperty]
    private string _drawerTitle = "新建渠道";

    [ObservableProperty]
    private string _draftName = "";

    public string[] DomainOptions { get; } = ["飞书", "Lark"];

    [ObservableProperty]
    private int _draftDomainIndex;

    [ObservableProperty]
    private string _draftWebhook = "";

    [ObservableProperty]
    private string _draftSignSecret = "";

    [ObservableProperty]
    private string _draftChatId = "";

    [ObservableProperty]
    private string _draftAppId = "";

    [ObservableProperty]
    private string _draftAppSecret = "";

    [ObservableProperty]
    private bool _draftEnabled = true;

    [ObservableProperty]
    private string _draftError = "";

    [RelayCommand]
    private void Refresh()
    {
        PendingDeleteChannel = null;
        Channels.Clear();
        foreach (var channel in FeishuChannelStore.List()
                     .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            Channels.Add(new NotificationChannelRow(channel));
        CountText = $"{Channels.Count} 个渠道";
        StatusText = Channels.Count == 0
            ? "还没有渠道；新建后可用「测试」验证投递。"
            : $"共 {Channels.Count} 个渠道";
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void NewChannel()
    {
        _editingName = "";
        DrawerTitle = "新建渠道";
        DraftName = "";
        DraftDomainIndex = 0;
        DraftWebhook = "";
        DraftSignSecret = "";
        DraftChatId = "";
        DraftAppId = "";
        DraftAppSecret = "";
        DraftEnabled = true;
        DraftError = "";
        DrawerOpen = true;
    }

    [RelayCommand]
    private void Edit(NotificationChannelRow? row)
    {
        if (row is null) return;
        _editingName = row.Name;
        DrawerTitle = "编辑渠道";
        DraftName = row.Channel.Name;
        DraftDomainIndex = row.Channel.Domain == "lark" ? 1 : 0;
        DraftWebhook = row.Channel.Webhook ?? "";
        DraftSignSecret = row.Channel.SignSecret ?? "";
        DraftChatId = row.Channel.ChatId ?? "";
        DraftAppId = row.Channel.AppId ?? "";
        DraftAppSecret = row.Channel.AppSecret ?? "";
        DraftEnabled = row.Channel.Enabled;
        DraftError = "";
        DrawerOpen = true;
    }

    /// <summary>X-06：待确认删除的渠道（先挂确认条，确认后才写盘）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingDeleteChannel))]
    [NotifyPropertyChangedFor(nameof(PendingDeleteChannelText))]
    private NotificationChannelRow? _pendingDeleteChannel;

    public bool HasPendingDeleteChannel => PendingDeleteChannel is not null;

    public string PendingDeleteChannelText => PendingDeleteChannel is null
        ? ""
        : $"确认删除渠道「{PendingDeleteChannel.Name}」？Webhook / 密钥 / chatId 配置会从本机渠道配置移除，不可恢复。";

    [RelayCommand]
    private void RequestDelete(NotificationChannelRow? row)
    {
        if (row is null) return;
        PendingDeleteChannel = row;
    }

    [RelayCommand]
    private void CancelDelete() => PendingDeleteChannel = null;

    [RelayCommand]
    private void ConfirmDelete()
    {
        var row = PendingDeleteChannel;
        if (row is null) return;
        PendingDeleteChannel = null;
        try
        {
            if (!FeishuChannelStore.Delete(row.Name))
            {
                StatusText = "删除失败：渠道不存在";
                return;
            }
            Refresh();
            StatusText = $"已删除渠道「{row.Name}」";
            _toast?.Invoke(StatusText);
        }
        catch (Exception ex)
        {
            StatusText = "删除失败：" + FeishuChannelStore.Redact(ex.Message);
        }
    }

    [RelayCommand]
    private void Toggle(NotificationChannelRow? row)
    {
        if (row is null) return;
        try
        {
            FeishuChannelStore.Upsert(row.Channel with { Enabled = !row.Enabled });
            Refresh();
            StatusText = $"渠道「{row.Name}」已{(row.Enabled ? "停用" : "启用")}";
        }
        catch (Exception ex)
        {
            StatusText = "写入失败：" + FeishuChannelStore.Redact(ex.Message);
        }
    }

    [RelayCommand]
    private async Task TestAsync(NotificationChannelRow? row)
    {
        if (row is null || row.IsTesting) return;
        row.IsTesting = true;
        row.TestText = "测试中…";
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await FeishuCard.SendAsync(new FeishuCardOptions(
                JobName: "COAX 渠道测试",
                Status: FeishuCardStatus.Info,
                FinalText: $"这是一张来自 COAX 的渠道测试卡片：**{row.Name}**。\n\n收到即表示该渠道可用。",
                Title: "COAX 渠道测试",
                Meta: ["via notification channels panel"]), [row.Name]).ConfigureAwait(true);
            watch.Stop();
            row.TestText = result.Ok
                ? $"成功 · {result.Via} · {watch.ElapsedMilliseconds} ms"
                : "失败 · " + FeishuChannelStore.Redact(result.Error ?? "未知错误");
            StatusText = $"测试「{row.Name}」：{row.TestText}";
            _toast?.Invoke(StatusText);
        }
        catch (Exception ex)
        {
            row.TestText = "失败 · " + FeishuChannelStore.Redact(ex.Message);
            StatusText = $"测试「{row.Name}」：{row.TestText}";
        }
        finally
        {
            row.IsTesting = false;
        }
    }

    [RelayCommand]
    private void Save()
    {
        var name = DraftName.Trim();
        if (name.Length == 0)
        {
            DraftError = "渠道名不能为空";
            return;
        }
        var channel = new FeishuChannel(
            name,
            Blank(DraftWebhook),
            Blank(DraftSignSecret),
            Blank(DraftChatId),
            Blank(DraftAppId),
            Blank(DraftAppSecret),
            DraftDomainIndex == 1 ? "lark" : "feishu",
            DraftEnabled);
        if (FeishuChannelStore.Validate(channel) is { } error)
        {
            DraftError = error;
            return;
        }
        try
        {
            FeishuChannelStore.Upsert(channel);
            if (_editingName.Length > 0
                && !string.Equals(_editingName, name, StringComparison.OrdinalIgnoreCase))
                FeishuChannelStore.Delete(_editingName);
            DrawerOpen = false;
            Refresh();
            StatusText = $"已保存渠道「{name}」";
            _toast?.Invoke(StatusText);
        }
        catch (Exception ex)
        {
            DraftError = "写入失败：" + FeishuChannelStore.Redact(ex.Message);
        }
    }

    [RelayCommand]
    private void CloseDrawer() => DrawerOpen = false;

    [RelayCommand]
    private void Close() => _close();

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
