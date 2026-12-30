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
        EnabledText = Enabled ? "Enabled" : "Disabled";
        ToggleText = Enabled ? "Disable" : "Enable";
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

    /// <summary>条目下方展开编辑器（页面同一时刻只展开一条）。</summary>
    [ObservableProperty]
    private bool _isEditing;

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

    public BulkObservableCollection<NotificationChannelRow> Channels { get; } = [];

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _countText = "";

    public bool IsEmpty => Channels.Count == 0;

    /// <summary>底部状态条只在有操作结果时出现：与页头计数相同的一句不重复显示，空态有独立提示。</summary>
    public bool ShowStatusNote => !IsEmpty && StatusText.Length > 0 && StatusText != CountText;

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(ShowStatusNote));

    partial void OnCountTextChanged(string value) => OnPropertyChanged(nameof(ShowStatusNote));

    /// <summary>行内展开编辑的那一行；null = 没有条目在编辑。</summary>
    private NotificationChannelRow? _editingRow;

    public bool HasInlineEdit => _editingRow is not null;

    [ObservableProperty]
    private string _draftName = "";

    public string[] DomainOptions { get; } = ["Feishu", "Lark"];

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
        Channels.ReplaceAll(FeishuChannelStore.List()
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(channel => new NotificationChannelRow(channel))
            .ToList());
        RestoreEditingRow();
        CountText = $"{Channels.Count} channels";
        StatusText = Channels.Count == 0
            ? "No channels yet; create one and use Test to verify delivery."
            : $"{Channels.Count} channels";
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>
    /// 重建列表后把行内编辑状态挪到新行上：启停 / 测试 / 删除触发的刷新
    /// 不能把正在编辑的渠道收走（草稿字段在页面上，输入不丢）。
    /// </summary>
    private void RestoreEditingRow()
    {
        var previous = _editingRow;
        _editingRow = null;
        if (previous is null || _editingName.Length == 0) return;
        foreach (var row in Channels)
        {
            if (!string.Equals(row.Name, _editingName, StringComparison.OrdinalIgnoreCase)) continue;
            _editingRow = row;
            row.IsEditing = true;
            return;
        }
        // 渠道已被删除或改名：编辑态收口。
        _editingName = "";
        DraftError = "";
        OnPropertyChanged(nameof(HasInlineEdit));
    }

    /// <summary>
    /// 新建：直接落一条默认渠道（停用、无 endpoint），再切到它的行内编辑器；
    /// 默认名按 `new-channel` / `new-channel-2`… 递增，保存前随时可改。
    /// </summary>
    [RelayCommand]
    private void NewChannel()
    {
        CollapseEditingRow();
        OnPropertyChanged(nameof(HasInlineEdit));
        _editingName = "";
        DraftError = "";
        var name = NewChannelName();
        try
        {
            FeishuChannelStore.Upsert(new FeishuChannel(name, Enabled: false));
        }
        catch (Exception ex)
        {
            StatusText = "Create failed: " + FeishuChannelStore.Redact(ex.Message);
            return;
        }
        Refresh();
        if (Channels.FirstOrDefault(r =>
                string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)) is { } row)
        {
            Edit(row);
            return;
        }
        StatusText = $"Created channel \"{name}\"";
    }

    /// <summary>默认名：`new-channel`、`new-channel-2`…，避开已有渠道。</summary>
    private static string NewChannelName()
    {
        var names = FeishuChannelStore.List().Select(c => c.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        const string baseName = "new-channel";
        if (!names.Contains(baseName)) return baseName;
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{baseName}-{i}";
            if (!names.Contains(candidate)) return candidate;
        }
        return $"{baseName}-{DateTime.Now:HHmmss}";
    }

    [RelayCommand]
    private void Edit(NotificationChannelRow? row)
    {
        if (row is null) return;
        // 再点同一条的 Edit 视为收起；换一条则先收起上一条。
        if (ReferenceEquals(_editingRow, row))
        {
            CancelEdit();
            return;
        }
        CollapseEditingRow();
        _editingName = row.Name;
        _editingRow = row;
        row.IsEditing = true;
        OnPropertyChanged(nameof(HasInlineEdit));
        DraftName = row.Channel.Name;
        DraftDomainIndex = row.Channel.Domain == "lark" ? 1 : 0;
        DraftWebhook = row.Channel.Webhook ?? "";
        DraftSignSecret = row.Channel.SignSecret ?? "";
        DraftChatId = row.Channel.ChatId ?? "";
        DraftAppId = row.Channel.AppId ?? "";
        DraftAppSecret = row.Channel.AppSecret ?? "";
        DraftEnabled = row.Channel.Enabled;
        DraftError = "";
    }

    /// <summary>收起行内编辑器（草稿丢弃，不写盘）。</summary>
    [RelayCommand]
    private void CancelEdit()
    {
        CollapseEditingRow();
        _editingName = "";
        DraftError = "";
        OnPropertyChanged(nameof(HasInlineEdit));
    }

    private void CollapseEditingRow()
    {
        if (_editingRow is { IsEditing: true } row) row.IsEditing = false;
        _editingRow = null;
    }

    /// <summary>X-06：待确认删除的渠道（先挂确认条，确认后才写盘）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingDeleteChannel))]
    [NotifyPropertyChangedFor(nameof(PendingDeleteChannelText))]
    private NotificationChannelRow? _pendingDeleteChannel;

    public bool HasPendingDeleteChannel => PendingDeleteChannel is not null;

    public string PendingDeleteChannelText => PendingDeleteChannel is null
        ? ""
        : $"Delete channel \"{PendingDeleteChannel.Name}\"? The webhook, secret, and chatId are removed from this machine's channel config. This cannot be undone.";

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
                StatusText = "Delete failed: channel not found";
                return;
            }
            Refresh();
            StatusText = $"Deleted channel \"{row.Name}\"";
            _toast?.Invoke(StatusText);
        }
        catch (Exception ex)
        {
            StatusText = "Delete failed: " + FeishuChannelStore.Redact(ex.Message);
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
            StatusText = $"Channel \"{row.Name}\" {(row.Enabled ? "disabled" : "enabled")}";
        }
        catch (Exception ex)
        {
            StatusText = "Write failed: " + FeishuChannelStore.Redact(ex.Message);
        }
    }

    [RelayCommand]
    private async Task TestAsync(NotificationChannelRow? row)
    {
        if (row is null || row.IsTesting) return;
        row.IsTesting = true;
        row.TestText = "Testing…";
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await FeishuCard.SendAsync(new FeishuCardOptions(
                JobName: "COAX Channel Test",
                Status: FeishuCardStatus.Info,
                FinalText: $"Test card from COAX for channel **{row.Name}**.\n\nReceiving this means the channel works.",
                Title: "COAX Channel Test",
                Meta: ["via notification channels panel"]), [row.Name]).ConfigureAwait(true);
            watch.Stop();
            row.TestText = result.Ok
                ? $"OK · {result.Via} · {watch.ElapsedMilliseconds} ms"
                : "Failed · " + FeishuChannelStore.Redact(result.Error ?? "unknown error");
            StatusText = $"Test \"{row.Name}\": {row.TestText}";
            _toast?.Invoke(StatusText);
        }
        catch (Exception ex)
        {
            row.TestText = "Failed · " + FeishuChannelStore.Redact(ex.Message);
            StatusText = $"Test \"{row.Name}\": {row.TestText}";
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
            DraftError = "Channel name is required";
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
            // 行内编辑器先收起；Refresh 会把列表换成新数据（编辑状态由 RestoreEditingRow 判定）。
            CollapseEditingRow();
            _editingName = "";
            OnPropertyChanged(nameof(HasInlineEdit));
            Refresh();
            StatusText = $"Saved channel \"{name}\"";
            _toast?.Invoke(StatusText);
        }
        catch (Exception ex)
        {
            DraftError = "Write failed: " + FeishuChannelStore.Redact(ex.Message);
        }
    }

    [RelayCommand]
    private void Close() => _close();

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
