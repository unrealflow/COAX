using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Mail;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>邮箱账户列表行（含最近一拍状态与测试结果）。</summary>
public sealed partial class MailAccountRow : ObservableObject
{
    public MailAccountRow(MailAccount account, MailAccountStatus? status, bool hasStoredSecret)
    {
        Account = account;
        HasStoredSecret = hasStoredSecret;
        Name = account.Name;
        Address = account.Address;
        Endpoint = $"IMAP {account.ImapHost}:{account.ImapPort} · {account.Folder} · {account.Auth}";
        Enabled = account.Enabled;
        LastPoll = status?.LastPoll is { } polled ? "Last poll " + polled.ToLocalTime().ToString("HH:mm:ss") : "Never polled";
        LastMessage = status?.LastMessageAt is { } message
            ? "Last mail " + message.ToLocalTime().ToString("HH:mm:ss")
            : "No mail yet";
        LastError = status?.LastError ?? "";
        Fetched = status is { Fetched: > 0 } ? status.Fetched + " fetched" : "";
    }

    public MailAccount Account { get; }

    public bool HasStoredSecret { get; }

    public string Name { get; }

    public string Address { get; }

    public string Endpoint { get; }

    public bool Enabled { get; }

    public string EnabledText => Enabled ? "Enabled" : "Paused";

    public string LastPoll { get; }

    public string LastMessage { get; }

    public string Fetched { get; }

    public string LastError { get; }

    public bool HasError => LastError.Length > 0;

    public string Meta => string.Join(" · ", new[] { LastPoll, LastMessage, Fetched }
        .Where(s => s.Length > 0));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestText))]
    private string _testText = "";
    [ObservableProperty] private bool _isTesting;

    public bool HasTestText => TestText.Length > 0;
}

/// <summary>规则列表行：展示匹配条件、目标与最近一次命中。</summary>
public sealed class MailRuleRow
{
    public MailRuleRow(MailRule rule, string lastHit)
    {
        Rule = rule;
        Id = rule.Id;
        Name = rule.Name;
        Enabled = rule.Enabled;
        OrderText = "order " + rule.Order;
        Conditions = string.Join(" · ", rule.Match.Describe());
        TargetText = rule.Target.Kind switch
        {
            MailTarget.Session => "Session · " + rule.Target.Workspace,
            MailTarget.Todo => "TODO · " + rule.Target.Workspace,
            _ => "Coordinator",
        };
        PolicyText = rule.AutoRun ? "Auto run" : "Queue for approval";
        LimitText = rule.MaxPerHour > 0 ? rule.MaxPerHour + "/h" : "";
        LastHit = lastHit;
    }

    public MailRule Rule { get; }

    public string Id { get; }

    public string Name { get; }

    public bool Enabled { get; }

    public string EnabledText => Enabled ? "Enabled" : "Paused";

    public string OrderText { get; }

    public string Conditions { get; }

    public string TargetText { get; }

    public string PolicyText { get; }

    public string LimitText { get; }

    public string LastHit { get; }

    public bool HasLastHit => LastHit.Length > 0;

    public string Meta => string.Join(" · ", new[] { OrderText, TargetText, PolicyText, LimitText }
        .Where(s => s.Length > 0));
}

public sealed class MailQueueRow
{
    public MailQueueRow(MailQueuedDispatch item)
    {
        Item = item;
        Id = item.Id;
        Subject = string.IsNullOrWhiteSpace(item.Subject) ? "(no subject)" : item.Subject;
        From = item.From;
        Rule = item.RuleId;
        AtText = item.At.ToLocalTime().ToString("MM-dd HH:mm");
    }

    public MailQueuedDispatch Item { get; }

    public string Id { get; }

    public string Subject { get; }

    public string From { get; }

    public string Rule { get; }

    public string AtText { get; }

    public string Meta => $"{Rule} · {From} · {AtText}";
}

/// <summary>浏览区账户下拉项：只带展示文本，凭据与完整账户留在 Accounts 行。</summary>
public sealed record MailBrowseAccount(string Id, string Label);

/// <summary>邮件列表行（mail_list）：UID 是当前文件夹内的稳定定位。</summary>
public sealed partial class MailBrowseRow : ObservableObject
{
    public MailBrowseRow(MailBrowseItem item)
    {
        Uid = item.Uid;
        Subject = string.IsNullOrWhiteSpace(item.Subject) ? "(no subject)" : item.Subject;
        From = string.IsNullOrWhiteSpace(item.FromAddress) ? item.From : item.FromAddress;
        DateText = item.Date == DateTimeOffset.MinValue
            ? ""
            : item.Date.ToLocalTime().ToString("MM-dd HH:mm");
        HasAttachments = item.HasAttachments;
    }

    public uint Uid { get; }

    public string Subject { get; }

    public string From { get; }

    public string DateText { get; }

    public bool HasAttachments { get; }

    public string Meta => HasAttachments ? DateText + " · attachment" : DateText;

    [ObservableProperty] private bool _isSelected;
}

/// <summary>邮件正文（mail_read）：正文已截断，完整副本路径在 <see cref="SnapshotPath"/>。</summary>
public sealed record MailMessageDetail(
    string Subject,
    string FromLine,
    string ToLine,
    string DateText,
    string Body,
    string AttachmentsText,
    string SnapshotPath,
    string TruncatedText)
{
    public bool HasAttachments => AttachmentsText.Length > 0;
    public bool HasSnapshot => SnapshotPath.Length > 0;
    public bool HasTruncatedText => TruncatedText.Length > 0;
}

public sealed class MailLogRow
{
    public MailLogRow(MailJournalEntry entry)
    {
        Kind = entry.Kind;
        AtText = entry.At.ToLocalTime().ToString("HH:mm:ss");
        Message = entry.Message;
        Meta = string.Join(" · ", new[] { entry.AccountId, entry.RuleId, entry.MessageId }
            .Where(s => s.Length > 0));
        IsError = entry.IsError;
    }

    public string Kind { get; }

    public string AtText { get; }

    public string Message { get; }

    public string Meta { get; }

    public bool IsError { get; }
}

/// <summary>账户编辑草稿（面板保存前先本地校验，错误文案不出现凭据原文）。</summary>
public sealed partial class MailAccountDraft : ObservableObject
{
    [ObservableProperty] private string _id = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private string _imapHost = "";
    [ObservableProperty] private string _imapPort = "993";
    [ObservableProperty] private string _imapSecurity = "ssl";
    [ObservableProperty] private string _auth = "password";
    [ObservableProperty] private string _username = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _token = "";
    [ObservableProperty] private string _folder = "INBOX";
    [ObservableProperty] private bool _enabled = true;

    /// <summary>该账户在服务端已存凭据：留空表示保持原值（凭据不回填到面板）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordPlaceholder))]
    [NotifyPropertyChangedFor(nameof(TokenPlaceholder))]
    private bool _hasStoredSecret;

    public string PasswordPlaceholder => HasStoredSecret
        ? "Saved in mail service — leave blank to keep"
        : "Required for auth=password";

    public string TokenPlaceholder => HasStoredSecret
        ? "Saved in mail service — leave blank to keep"
        : "Required for auth=oauth2";

    public static MailAccountDraft From(MailAccount account, bool hasStoredSecret) => new()
    {
        HasStoredSecret = hasStoredSecret,
        Id = account.Id,
        Name = account.Name,
        Address = account.Address,
        ImapHost = account.ImapHost,
        ImapPort = account.ImapPort.ToString(),
        ImapSecurity = account.ImapSecurity,
        Auth = account.Auth,
        Username = account.Username,
        Password = account.Password,
        Token = account.Token,
        Folder = account.Folder,
        Enabled = account.Enabled,
    };

    public MailAccount ToAccount() => new(
        Id.Trim(), Name.Trim(), Address.Trim(), ImapHost.Trim(),
        int.TryParse(ImapPort, out var port) ? port : 0,
        ImapSecurity.Trim(), Auth.Trim(), Username.Trim(), Password, Token,
        string.IsNullOrWhiteSpace(Folder) ? "INBOX" : Folder.Trim(), Enabled);
}

/// <summary>规则编辑草稿：列表字段用逗号分隔，保存时归一成数组。</summary>
public sealed partial class MailRuleDraft : ObservableObject
{
    [ObservableProperty] private string _id = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _order = "100";
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private string _fromPattern = "";
    [ObservableProperty] private string _toPattern = "";
    [ObservableProperty] private string _subjectRegex = "";
    [ObservableProperty] private string _bodyKeywords = "";
    [ObservableProperty] private bool _hasAttachments;
    [ObservableProperty] private string _attachmentExtensions = "";
    [ObservableProperty] private string _folder = "";
    [ObservableProperty] private string _extract = "text";
    [ObservableProperty] private string _policy = MailRule.PolicyAuto;
    [ObservableProperty] private bool _stopOnFirst = true;
    [ObservableProperty] private string _targetKind = MailTarget.Super;
    [ObservableProperty] private string _workspace = "";
    [ObservableProperty] private string _maxPerHour = "0";
    [ObservableProperty] private string _promptTemplate = MailPrompt.DefaultTemplate;

    public static MailRuleDraft From(MailRule rule) => new()
    {
        Id = rule.Id,
        Name = rule.Name,
        Order = rule.Order.ToString(),
        Enabled = rule.Enabled,
        FromPattern = rule.Match.From,
        ToPattern = rule.Match.To,
        SubjectRegex = rule.Match.SubjectRegex,
        BodyKeywords = string.Join(", ", rule.Match.BodyKeywords),
        HasAttachments = rule.Match.RequireAttachment,
        AttachmentExtensions = string.Join(", ", rule.Match.AttachmentExtensions),
        Folder = rule.Match.Folder,
        Extract = rule.Extract,
        Policy = rule.Policy,
        StopOnFirst = rule.StopOnFirst,
        TargetKind = rule.Target.Kind,
        Workspace = rule.Target.Workspace,
        MaxPerHour = rule.MaxPerHour.ToString(),
        PromptTemplate = rule.PromptTemplate,
    };

    public MailRule ToRule() => new(
        Id.Trim(),
        Name.Trim(),
        Enabled,
        int.TryParse(Order, out var order) ? order : 0,
        new MailMatch(
            FromPattern.Trim(), ToPattern.Trim(), SubjectRegex.Trim(),
            Split(BodyKeywords), HasAttachments, MailRule.NormalizeExtensions(Split(AttachmentExtensions)),
            Folder.Trim()),
        Extract.Trim(), PromptTemplate,
        new MailTarget(TargetKind, Workspace.Trim(), ""),
        Policy.Trim(), StopOnFirst, int.TryParse(MaxPerHour, out var limit) ? limit : 0);

    private static IReadOnlyList<string> Split(string csv) =>
        (csv ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// 邮箱并列面板：账户 / 规则两块的列表 + 就地编辑器，外加人工确认队列与收信日志。
/// 收信在独立的 Coax.MailService 进程里，面板只经 MCP 工具读写；服务不可用时整页显示不可用。
/// </summary>
public sealed partial class MailPageViewModel : ObservableObject
{
    private readonly Action _close;
    private readonly Action<string> _toast;
    private readonly Action<Action> _post;
    private readonly MailServiceClient _client = MailServiceClient.Shared;
    private readonly System.Threading.Timer _timer;
    private int _refreshing;
    private int _loadingMessages;
    private int _detailSeq;
    private bool _suppressBrowseReload;
    private string? _loadedAccountId;

    public MailPageViewModel(Action close, Action<string> toast, Action<Action> post)
    {
        _close = close;
        _toast = toast;
        _post = post;
        // 面板只经 MCP 工具读写；服务未构建 / 未启动时显示不可用，不做进程内回退。
        _timer = new System.Threading.Timer(_ => Refresh(), null, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(6));
        Refresh();
    }

    public BulkObservableCollection<MailAccountRow> Accounts { get; } = [];
    public BulkObservableCollection<MailRuleRow> Rules { get; } = [];
    public BulkObservableCollection<MailQueueRow> Queue { get; } = [];
    public BulkObservableCollection<MailLogRow> Logs { get; } = [];

    /// <summary>浏览区的账户下拉；不与 6 秒刷新的 Accounts 集合共用，避免选中项被整体替换。</summary>
    public ObservableCollection<MailBrowseAccount> BrowseAccounts { get; } = [];
    public BulkObservableCollection<MailBrowseRow> Messages { get; } = [];

    [ObservableProperty] private MailBrowseAccount? _selectedBrowseAccount;
    [ObservableProperty] private MailBrowseRow? _selectedMessage;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessageDetail))]
    private MailMessageDetail? _messageDetail;
    [ObservableProperty] private bool _isLoadingMessages;
    [ObservableProperty] private bool _hasMoreMessages;
    [ObservableProperty] private string _messagesStatus = "Select a mailbox, then press Refresh messages.";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessageError))]
    private string _messageError = "";

    public bool HasMessages => Messages.Count > 0;
    public bool HasQueue => Queue.Count > 0;
    public bool HasMessageDetail => MessageDetail is not null;
    public bool HasMessageError => MessageError.Length > 0;

    public IReadOnlyList<string> SecurityOptions { get; } = ["ssl", "starttls", "none"];
    public IReadOnlyList<string> AuthOptions { get; } = ["password", "oauth2"];
    public IReadOnlyList<string> ExtractOptions { get; } = ["text", "html", "attachment"];
    public IReadOnlyList<string> PolicyOptions { get; } = [MailRule.PolicyAuto, MailRule.PolicyQueue];
    public IReadOnlyList<string> TargetOptions { get; } = [MailTarget.Super, MailTarget.Session, MailTarget.Todo];

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _configError = "";
    [ObservableProperty] private string _accountsTitle = "Accounts";
    [ObservableProperty] private string _rulesTitle = "Rules";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingAccount))]
    [NotifyPropertyChangedFor(nameof(AccountEditorTitle))]
    private MailAccountDraft? _accountDraft;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingRule))]
    [NotifyPropertyChangedFor(nameof(RuleEditorTitle))]
    private MailRuleDraft? _ruleDraft;

    [ObservableProperty] private string _draftError = "";

    public bool IsEditingAccount => AccountDraft is not null;

    public bool IsEditingRule => RuleDraft is not null;

    public string AccountEditorTitle => AccountDraft is not null && AccountDraft.Id.Length > 0
        ? "Edit account " + AccountDraft.Id
        : "New account";

    public string RuleEditorTitle => RuleDraft is not null && RuleDraft.Id.Length > 0
        ? "Edit rule " + RuleDraft.Id
        : "New rule";

    public bool IsEmpty => Accounts.Count == 0 && Rules.Count == 0;

    public string QueueCountText => Queue.Count == 0 ? "No pending mail" : Queue.Count + " awaiting approval";

    [RelayCommand]
    private void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            var accounts = await _client.CallAsync("mail_accounts_list", new JsonObject(), CancellationToken.None)
                .ConfigureAwait(false);
            var rules = await _client.CallAsync("mail_rules_list", new JsonObject(), CancellationToken.None)
                .ConfigureAwait(false);
            var status = await _client.CallAsync("mail_status", new JsonObject(), CancellationToken.None)
                .ConfigureAwait(false);
            var queue = await _client.CallAsync("mail_queue_list", new JsonObject { ["limit"] = 50 },
                CancellationToken.None).ConfigureAwait(false);
            var log = await _client.CallAsync("mail_log", new JsonObject { ["limit"] = 40 },
                CancellationToken.None).ConfigureAwait(false);
            _post(() => Apply(accounts, rules, status, queue, log));
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    private void Apply(CoaxCommandResult accountsResult, CoaxCommandResult rulesResult,
        CoaxCommandResult statusResult, CoaxCommandResult queueResult, CoaxCommandResult logResult)
    {
        if (!accountsResult.Ok)
        {
            ApplyUnavailable(accountsResult.Message ?? accountsResult.Error ?? "not running");
            return;
        }

        var statusRows = (statusResult.Data?["accountStatus"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(ParseStatus)
            .Where(s => s is not null)
            .Select(s => s!)
            .ToDictionary(s => s.AccountId, StringComparer.OrdinalIgnoreCase);

        var accountRows = new List<MailAccountRow>();
        foreach (var node in accountsResult.Data?["accounts"] as JsonArray ?? [])
        {
            if (node is not JsonObject o || MailAccount.Parse(o) is not { } account) continue;
            var hasSecret = o["hasPassword"] is JsonValue hp && hp.TryGetValue<bool>(out var hasPassword) && hasPassword ||
                            o["hasToken"] is JsonValue ht && ht.TryGetValue<bool>(out var hasToken) && hasToken;
            accountRows.Add(new MailAccountRow(account,
                statusRows.TryGetValue(account.Id, out var status) ? status : null, hasSecret));
        }
        Accounts.ReplaceAll(accountRows);
        SyncBrowseAccounts(accountRows);

        var logs = (logResult.Data?["items"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(ParseLog)
            .Where(e => e is not null)
            .Select(e => e!)
            .ToList();
        Logs.ReplaceAll(logs.Select(e => new MailLogRow(e)).ToList());

        var lastHits = logs
            .Where(e => e.Kind == "dispatch" && e.RuleId.Length > 0)
            .GroupBy(e => e.RuleId)
            .ToDictionary(g => g.Key, g => g.First().At.ToLocalTime().ToString("MM-dd HH:mm"), StringComparer.Ordinal);
        var ruleRows = new List<MailRuleRow>();
        foreach (var node in rulesResult.Data?["rules"] as JsonArray ?? [])
        {
            if (node is not JsonObject o || MailRule.Parse(o) is not { } rule) continue;
            ruleRows.Add(new MailRuleRow(rule,
                lastHits.TryGetValue(rule.Id, out var hit) ? "Last hit " + hit : "No hits yet"));
        }
        ruleRows.Sort((a, b) => a.Rule.Order != b.Rule.Order
            ? a.Rule.Order.CompareTo(b.Rule.Order)
            : string.CompareOrdinal(a.Rule.Id, b.Rule.Id));
        Rules.ReplaceAll(ruleRows);

        Queue.ReplaceAll((queueResult.Data?["items"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(ParseQueued)
            .Where(q => q is not null)
            .Select(q => new MailQueueRow(q!))
            .ToList());

        OnPropertyChanged(nameof(QueueCountText));
        OnPropertyChanged(nameof(HasQueue));
        OnPropertyChanged(nameof(IsEmpty));

        ConfigError = string.Join(" · ", new[]
        {
            accountsResult.Data?["error"]?.GetValue<string>(),
            rulesResult.Data?["error"]?.GetValue<string>(),
        }.Where(e => !string.IsNullOrWhiteSpace(e)));

        var running = statusResult.Data?["running"] is JsonValue rv && rv.TryGetValue<bool>(out var r) && r;
        var statusText = running ? "Mail service running" : "Mail service idle";
        if (DateTimeOffset.TryParse(statusResult.Data?["lastPoll"]?.GetValue<string>(), out var polled))
            statusText += " · last poll " + polled.ToLocalTime().ToString("HH:mm:ss");
        var lastError = statusResult.Data?["lastError"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(lastError)) statusText += " · last error: " + lastError;
        StatusText = statusText;

        AccountsTitle = Accounts.Count == 0 ? "Accounts" : "Accounts (" + Accounts.Count + ")";
        RulesTitle = Rules.Count == 0 ? "Rules" : "Rules (" + Rules.Count + ")";
    }

    /// <summary>
    /// 账户下拉与 6 秒刷新解耦：id / 文案都没变时不重建集合，选中项保持同一个实例，
    /// 不会因为一次状态刷新又去连一次 IMAP。
    /// </summary>
    private void SyncBrowseAccounts(IReadOnlyList<MailAccountRow> rows)
    {
        var options = rows
            .Select(row => new MailBrowseAccount(row.Account.Id, row.Name + " <" + row.Address + ">"))
            .ToList();
        var unchanged = options.Count == BrowseAccounts.Count;
        if (unchanged)
        {
            for (var i = 0; i < options.Count; i++)
            {
                if (!string.Equals(options[i].Id, BrowseAccounts[i].Id, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(options[i].Label, BrowseAccounts[i].Label, StringComparison.Ordinal))
                {
                    unchanged = false;
                    break;
                }
            }
        }
        if (unchanged) return;

        var selectedId = SelectedBrowseAccount?.Id;
        _suppressBrowseReload = true;
        try
        {
            BrowseAccounts.Clear();
            foreach (var option in options) BrowseAccounts.Add(option);
            SelectedBrowseAccount = options.FirstOrDefault(option =>
                                    string.Equals(option.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                                ?? options.FirstOrDefault();
        }
        finally
        {
            _suppressBrowseReload = false;
        }
        OnPropertyChanged(nameof(SelectedBrowseAccount));
    }

    partial void OnSelectedBrowseAccountChanged(MailBrowseAccount? value)
    {
        if (_suppressBrowseReload || value is null) return;
        if (string.Equals(value.Id, _loadedAccountId, StringComparison.OrdinalIgnoreCase)) return;
        // 切账户不自动连 IMAP：清掉上一账户的内容，等用户点 Refresh messages。
        Messages.ReplaceAll([]);
        SelectedMessage = null;
        MessageDetail = null;
        _detailSeq++;
        HasMoreMessages = false;
        MessagesStatus = "Press Refresh messages to load " + value.Label;
        OnPropertyChanged(nameof(HasMessages));
    }

    partial void OnSelectedMessageChanged(MailBrowseRow? value)
    {
        foreach (var row in Messages) row.IsSelected = ReferenceEquals(row, value);
        MessageError = "";
        if (value is null)
        {
            MessageDetail = null;
            return;
        }
        _ = LoadMessageAsync(value);
    }

    [RelayCommand]
    private void OpenMessage(MailBrowseRow? row) => SelectedMessage = row;

    [RelayCommand]
    private Task RefreshMessagesAsync() => LoadMessagesAsync(reset: true);

    [RelayCommand]
    private Task LoadOlderMessagesAsync() => LoadMessagesAsync(reset: false);

    private async Task LoadMessagesAsync(bool reset)
    {
        if (SelectedBrowseAccount is not { } account) return;
        if (Interlocked.Exchange(ref _loadingMessages, 1) == 1) return;
        IsLoadingMessages = true;
        if (reset)
        {
            _loadedAccountId = account.Id;
            MessageDetail = null;
            SelectedMessage = null;
            _detailSeq++;
        }
        try
        {
            var args = new JsonObject { ["account"] = account.Id, ["limit"] = 30 };
            if (!reset && Messages.Count > 0) args["beforeUid"] = Messages[^1].Uid;
            var result = await _client.CallAsync("mail_list", args, CancellationToken.None).ConfigureAwait(false);
            _post(() => ApplyMessages(result, reset));
        }
        finally
        {
            Volatile.Write(ref _loadingMessages, 0);
            _post(() => IsLoadingMessages = false);
        }
    }

    private void ApplyMessages(CoaxCommandResult result, bool reset)
    {
        if (!result.Ok)
        {
            MessageError = "Could not load messages: " + (result.Message ?? result.Error ?? "mail service unavailable");
            MessagesStatus = "Load failed";
            if (reset) Messages.ReplaceAll([]);
            OnPropertyChanged(nameof(HasMessages));
            return;
        }

        var rows = (result.Data?["items"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(node => node is JsonObject o && o["uid"] is JsonValue uv && uv.TryGetValue<uint>(out var uid)
                ? new MailBrowseRow(new MailBrowseItem(
                    uid,
                    o["date"] is JsonValue dv && DateTimeOffset.TryParse(dv.GetValue<string>(), out var date)
                        ? date
                        : DateTimeOffset.MinValue,
                    o["from"]?.GetValue<string>() ?? "",
                    o["fromAddress"]?.GetValue<string>() ?? "",
                    o["to"]?.GetValue<string>() ?? "",
                    o["subject"]?.GetValue<string>() ?? "",
                    o["messageId"]?.GetValue<string>() ?? "",
                    o["hasAttachments"] is JsonValue av && av.TryGetValue<bool>(out var hasAttachments) && hasAttachments,
                    o["size"] is JsonValue sv && sv.TryGetValue<int>(out var size) ? size : 0))
                : null)
            .Where(row => row is not null)
            .Select(row => row!)
            .ToList();

        if (reset)
        {
            Messages.ReplaceAll(rows);
        }
        else
        {
            var known = Messages.Select(row => row.Uid).ToHashSet();
            foreach (var row in rows.Where(row => !known.Contains(row.Uid))) Messages.Add(row);
        }

        MessageError = "";
        var total = result.Data?["folderCount"] is JsonValue fv && fv.TryGetValue<int>(out var count) ? count : 0;
        MessagesStatus = Messages.Count == 0
            ? "No messages in this folder"
            : Messages.Count + (total > 0 ? " of " + total : "") + " message(s)";
        HasMoreMessages = rows.Count >= 30;
        OnPropertyChanged(nameof(HasMessages));
    }

    private async Task LoadMessageAsync(MailBrowseRow row)
    {
        var seq = ++_detailSeq;
        var account = SelectedBrowseAccount;
        if (account is null) return;
        MessageError = "";
        var result = await _client.CallAsync("mail_read", new JsonObject
        {
            ["account"] = account.Id,
            ["uid"] = row.Uid,
            ["maxChars"] = 20_000,
        }, CancellationToken.None).ConfigureAwait(false);
        _post(() =>
        {
            if (seq != _detailSeq) return;
            if (!result.Ok)
            {
                MessageError = "Could not read this message: " +
                               (result.Message ?? result.Error ?? "mail service unavailable");
                return;
            }
            var data = result.Data;
            var text = data?["text"]?.GetValue<string>() ?? "";
            if (text.Length == 0 && data?["htmlLength"] is JsonValue hv && hv.TryGetValue<int>(out var html) && html > 0)
                text = "(HTML-only message. The full copy is saved in the quarantine snapshot.)";
            var attachments = (data?["attachments"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Select(item =>
                {
                    var name = item["fileName"]?.GetValue<string>() ?? "(unnamed)";
                    var type = item["contentType"]?.GetValue<string>() ?? "";
                    var size = item["size"] is JsonValue sv && sv.TryGetValue<long>(out var bytes) ? bytes : 0;
                    return name + (type.Length > 0 ? " (" + type + ", " + size + " B)" : " (" + size + " B)");
                })
                .ToList();
            var truncated = data?["truncated"] is JsonValue tv && tv.TryGetValue<bool>(out var cut) && cut;
            MessageDetail = new MailMessageDetail(
                data?["subject"]?.GetValue<string>() ?? row.Subject,
                "From: " + (data?["from"]?.GetValue<string>() ?? row.From),
                "To: " + (data?["to"]?.GetValue<string>() ?? ""),
                data?["date"] is JsonValue dv && DateTimeOffset.TryParse(dv.GetValue<string>(), out var date)
                    ? date.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                    : row.DateText,
                text,
                attachments.Count == 0 ? "" : "Attachments: " + string.Join("; ", attachments),
                data?["snapshotPath"]?.GetValue<string>() ?? "",
                truncated ? "Body truncated. Full copy: " + (data?["snapshotPath"]?.GetValue<string>() ?? "") : "");
        });
    }

    private void ApplyUnavailable(string message)
    {
        Accounts.ReplaceAll([]);
        Rules.ReplaceAll([]);
        Queue.ReplaceAll([]);
        Logs.ReplaceAll([]);
        Messages.ReplaceAll([]);
        BrowseAccounts.Clear();
        SelectedBrowseAccount = null;
        SelectedMessage = null;
        MessageDetail = null;
        MessagesStatus = "Mail service unavailable";
        MessageError = "";
        ConfigError = "Mail service unavailable: " + message;
        StatusText = "Mail service unavailable";
        AccountsTitle = "Accounts";
        RulesTitle = "Rules";
        OnPropertyChanged(nameof(QueueCountText));
        OnPropertyChanged(nameof(HasQueue));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasMessages));
    }

    private static MailAccountStatus? ParseStatus(JsonObject o)
    {
        var id = o["accountId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id)) return null;
        return new MailAccountStatus(
            id,
            o["name"]?.GetValue<string>() ?? id,
            o["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var enabled) && enabled,
            "",
            o["lastPoll"] is JsonValue lp && DateTimeOffset.TryParse(lp.GetValue<string>(), out var lastPoll)
                ? lastPoll
                : null,
            o["lastMessageAt"] is JsonValue lm && DateTimeOffset.TryParse(lm.GetValue<string>(), out var lastMessage)
                ? lastMessage
                : null,
            o["lastError"]?.GetValue<string>(),
            o["fetched"] is JsonValue fv && fv.TryGetValue<int>(out var fetched) ? fetched : 0);
    }

    private static MailQueuedDispatch? ParseQueued(JsonObject o)
    {
        var id = o["id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id)) return null;
        return new MailQueuedDispatch(
            id,
            o["ruleId"]?.GetValue<string>() ?? "",
            o["accountId"]?.GetValue<string>() ?? "",
            o["messageId"]?.GetValue<string>() ?? "",
            o["subject"]?.GetValue<string>() ?? "",
            o["from"]?.GetValue<string>() ?? "",
            o["folder"]?.GetValue<string>() ?? "",
            "",
            o["mailFilePath"]?.GetValue<string>() ?? "",
            o["at"] is JsonValue av && DateTimeOffset.TryParse(av.GetValue<string>(), out var at)
                ? at
                : DateTimeOffset.Now);
    }

    private static MailJournalEntry? ParseLog(JsonObject o)
    {
        if (o["kind"]?.GetValue<string>() is not { Length: > 0 } kind) return null;
        return new MailJournalEntry(
            o["at"] is JsonValue av && DateTimeOffset.TryParse(av.GetValue<string>(), out var at)
                ? at
                : DateTimeOffset.Now,
            kind,
            o["account"]?.GetValue<string>() ?? "",
            o["messageId"]?.GetValue<string>() ?? "",
            o["rule"]?.GetValue<string>() ?? "",
            o["message"]?.GetValue<string>() ?? "");
    }

    [RelayCommand]
    private async Task PollNowAsync()
    {
        StatusText = "Polling now…";
        var result = await _client.CallAsync("mail_poll", new JsonObject(), CancellationToken.None).ConfigureAwait(true);
        Refresh();
        StatusText = result.Ok
            ? "Polled " + (result.Data?["accounts"]?.GetValue<int>() ?? 0) + " account(s): " +
              (result.Data?["fetched"]?.GetValue<int>() ?? 0) + " fetched, " +
              (result.Data?["matched"]?.GetValue<int>() ?? 0) + " matched, " +
              (result.Data?["dispatched"]?.GetValue<int>() ?? 0) + " event(s), " +
              (result.Data?["queued"]?.GetValue<int>() ?? 0) + " queued"
            : "Poll failed: " + (result.Message ?? result.Error ?? "unknown");
        if (!result.Ok) _toast(StatusText);
    }

    [RelayCommand]
    private void NewAccount()
    {
        DraftError = "";
        RuleDraft = null;
        AccountDraft = new MailAccountDraft { Id = "account" + (Accounts.Count + 1), Name = "Mailbox" };
    }

    [RelayCommand]
    private void EditAccount(MailAccountRow? row)
    {
        if (row is null) return;
        DraftError = "";
        RuleDraft = null;
        AccountDraft = MailAccountDraft.From(row.Account, row.HasStoredSecret);
    }

    [RelayCommand]
    private void CancelEdit()
    {
        DraftError = "";
        AccountDraft = null;
        RuleDraft = null;
    }

    [RelayCommand]
    private async Task SaveAccountAsync()
    {
        if (AccountDraft is not { } draft) return;
        var account = draft.ToAccount();
        // 凭据留空表示保持原值，本地只校验字段形状，账号完整校验交给服务端合并后的账户。
        if (MailStore.ValidateAccount(account, requireCredentials: false) is { } error)
        {
            DraftError = error;
            return;
        }
        var result = await _client.CallAsync("mail_account_upsert",
            new JsonObject { ["account"] = account.ToJson() }, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok)
        {
            DraftError = result.Message ?? result.Error ?? "save failed";
            return;
        }
        AccountDraft = null;
        DraftError = "";
        Refresh();
        _toast("Account saved: " + account.Name);
    }

    [RelayCommand]
    private async Task DeleteAccountAsync(MailAccountRow? row)
    {
        if (row is null) return;
        var result = await _client.CallAsync("mail_account_delete",
            new JsonObject { ["id"] = row.Account.Id }, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok)
        {
            _toast("Delete failed: " + (result.Message ?? result.Error ?? "unknown"));
            return;
        }
        Refresh();
        _toast("Account removed: " + row.Name);
    }

    [RelayCommand]
    private async Task ToggleAccountAsync(MailAccountRow? row)
    {
        if (row is null) return;
        var result = await _client.CallAsync("mail_account_upsert", new JsonObject
        {
            ["account"] = new JsonObject { ["id"] = row.Account.Id, ["enabled"] = !row.Account.Enabled },
        }, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok) _toast("Update failed: " + (result.Message ?? result.Error ?? "unknown"));
        Refresh();
    }

    [RelayCommand]
    private async Task TestAccountAsync(MailAccountRow? row)
    {
        if (row is null) return;
        row.IsTesting = true;
        row.TestText = "Connecting…";
        try
        {
            var result = await _client.CallAsync("mail_test", new JsonObject { ["account"] = row.Account.Id },
                CancellationToken.None).ConfigureAwait(true);
            row.TestText = result.Ok
                ? "Connected. " + (result.Data?["message"]?.GetValue<string>() ?? "")
                : "Failed: " + (result.Message ?? result.Error ?? "unknown");
        }
        catch (Exception ex)
        {
            row.TestText = "Failed: " + ex.Message;
        }
        finally
        {
            row.IsTesting = false;
        }
    }

    [RelayCommand]
    private async Task SendTestAsync(MailAccountRow? row)
    {
        if (row is null) return;
        row.IsTesting = true;
        row.TestText = "Sending…";
        try
        {
            var result = await _client.CallAsync("mail_send", new JsonObject
            {
                ["account"] = row.Account.Id,
                ["to"] = row.Account.Address,
                ["subject"] = "COAX mail test",
                ["text"] = "COAX mail pipeline test at " + DateTimeOffset.Now.ToString("O"),
            }, CancellationToken.None).ConfigureAwait(true);
            row.TestText = result.Ok
                ? "Test mail sent to " + row.Account.Address
                : "Send failed: " + (result.Message ?? result.Error ?? "unknown");
        }
        catch (Exception ex)
        {
            row.TestText = "Send failed: " + ex.Message;
        }
        finally
        {
            row.IsTesting = false;
        }
    }

    [RelayCommand]
    private void NewRule()
    {
        DraftError = "";
        AccountDraft = null;
        RuleDraft = new MailRuleDraft
        {
            Id = "rule" + (Rules.Count + 1),
            Name = "New rule",
            Order = ((Rules.Count + 1) * 10).ToString(),
        };
    }

    [RelayCommand]
    private void EditRule(MailRuleRow? row)
    {
        if (row is null) return;
        DraftError = "";
        AccountDraft = null;
        RuleDraft = MailRuleDraft.From(row.Rule);
    }

    [RelayCommand]
    private async Task SaveRuleAsync()
    {
        if (RuleDraft is not { } draft) return;
        var rule = draft.ToRule();
        if (MailStore.ValidateRule(rule) is { } error)
        {
            DraftError = error;
            return;
        }
        var result = await _client.CallAsync("mail_rule_upsert",
            new JsonObject { ["rule"] = rule.ToJson() }, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok)
        {
            DraftError = result.Message ?? result.Error ?? "save failed";
            return;
        }
        RuleDraft = null;
        DraftError = "";
        Refresh();
        _toast("Rule saved: " + rule.Name);
    }

    [RelayCommand]
    private async Task DeleteRuleAsync(MailRuleRow? row)
    {
        if (row is null) return;
        var result = await _client.CallAsync("mail_rule_delete",
            new JsonObject { ["id"] = row.Id }, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok)
        {
            _toast("Delete failed: " + (result.Message ?? result.Error ?? "unknown"));
            return;
        }
        Refresh();
        _toast("Rule removed: " + row.Name);
    }

    [RelayCommand]
    private async Task ToggleRuleAsync(MailRuleRow? row)
    {
        if (row is null) return;
        var flipped = row.Rule with { Enabled = !row.Rule.Enabled };
        var result = await _client.CallAsync("mail_rule_upsert",
            new JsonObject { ["rule"] = flipped.ToJson() }, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok) _toast("Update failed: " + (result.Message ?? result.Error ?? "unknown"));
        Refresh();
    }

    [RelayCommand]
    private async Task ApproveAsync(MailQueueRow? row)
    {
        if (row is null) return;
        var result = await _client.CallAsync("mail_queue_approve",
            new JsonObject { ["queueId"] = row.Id }, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok) _toast("Approve failed: " + (result.Message ?? result.Error ?? "unknown"));
        Refresh();
    }

    [RelayCommand]
    private async Task DiscardAsync(MailQueueRow? row)
    {
        if (row is null) return;
        var result = await _client.CallAsync("mail_queue_reject",
            new JsonObject { ["queueId"] = row.Id }, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok) _toast("Discard failed: " + (result.Message ?? result.Error ?? "unknown"));
        Refresh();
    }

    [RelayCommand]
    private void Close() => _close();

    /// <summary>页面关闭时停掉轮询定时器（页面 VM 由窗口缓存，重复打开不会叠加）。</summary>
    public void Detach() => _timer.Dispose();
}


