using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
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
    public MailAccountRow(MailAccount account, MailAccountStatus? status)
    {
        Account = account;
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
        TargetText = rule.Target.Kind == MailTarget.Session
            ? "Session · " + rule.Target.Workspace
            : "Super agent";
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

    public static MailAccountDraft From(MailAccount account) => new()
    {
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
/// 收信在后台线程，面板只读快照；<see cref="MailInboxService.Changed"/> 回到 UI 线程刷新。
/// </summary>
public sealed partial class MailPageViewModel : ObservableObject
{
    private readonly Action _close;
    private readonly Action<string> _toast;
    private readonly Action<Action> _post;
    private readonly MailInboxService _service;

    public MailPageViewModel(Action close, Action<string> toast, Action<Action> post, MailInboxService service)
    {
        _close = close;
        _toast = toast;
        _post = post;
        _service = service;
        _service.Changed += OnServiceChanged;
        Refresh();
    }

    public BulkObservableCollection<MailAccountRow> Accounts { get; } = [];
    public BulkObservableCollection<MailRuleRow> Rules { get; } = [];
    public BulkObservableCollection<MailQueueRow> Queue { get; } = [];
    public BulkObservableCollection<MailLogRow> Logs { get; } = [];

    public IReadOnlyList<string> SecurityOptions { get; } = ["ssl", "starttls", "none"];
    public IReadOnlyList<string> AuthOptions { get; } = ["password", "oauth2"];
    public IReadOnlyList<string> ExtractOptions { get; } = ["text", "html", "attachment"];
    public IReadOnlyList<string> PolicyOptions { get; } = [MailRule.PolicyAuto, MailRule.PolicyQueue];
    public IReadOnlyList<string> TargetOptions { get; } = [MailTarget.Super, MailTarget.Session];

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

    private void OnServiceChanged()
    {
        try { _post(Refresh); }
        catch (Exception) { /* 窗口已关 */ }
    }

    [RelayCommand]
    private void Refresh()
    {
        var accountConfig = MailStore.LoadAccounts(SharedConfig.Home);
        var ruleConfig = MailStore.LoadRules(SharedConfig.Home);
        var status = _service.SnapshotStatus();
        var statusById = status.Accounts.ToDictionary(a => a.AccountId, StringComparer.OrdinalIgnoreCase);

        // 每次刷新整表一次 Reset：逐项 Add 会让三个列表各走一遍容器生命周期。
        var accountRows = new List<MailAccountRow>();
        foreach (var account in accountConfig.Accounts)
        {
            accountRows.Add(new MailAccountRow(account,
                statusById.TryGetValue(account.Id, out var row) ? row : null));
        }
        Accounts.ReplaceAll(accountRows);

        var lastHits = _service.Recent(200)
            .Where(e => e.Kind == "dispatch" && e.RuleId.Length > 0)
            .GroupBy(e => e.RuleId)
            .ToDictionary(g => g.Key, g => g.First().At.ToLocalTime().ToString("MM-dd HH:mm"), StringComparer.Ordinal);
        var ruleRows = new List<MailRuleRow>();
        foreach (var rule in ruleConfig.Rules.OrderBy(r => r.Order).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            ruleRows.Add(new MailRuleRow(rule,
                lastHits.TryGetValue(rule.Id, out var hit) ? "Last hit " + hit : "No hits yet"));
        }
        Rules.ReplaceAll(ruleRows);

        Queue.ReplaceAll(_service.Queue().Select(item => new MailQueueRow(item)).ToList());
        OnPropertyChanged(nameof(QueueCountText));
        OnPropertyChanged(nameof(IsEmpty));

        Logs.ReplaceAll(_service.Recent(40).Select(entry => new MailLogRow(entry)).ToList());

        ConfigError = string.Join(" · ", new[] { accountConfig.Error, ruleConfig.Error }
            .Where(e => !string.IsNullOrWhiteSpace(e)));
        StatusText = "Background polling every " + (int)MailInboxHost.PollInterval().TotalSeconds + " s · " +
            (status.LastPoll is { } polled ? "last " + polled.ToLocalTime().ToString("HH:mm:ss") : "not polled yet") +
            (status.LastError is { Length: > 0 } error ? " · last error: " + error : "");
        AccountsTitle = Accounts.Count == 0 ? "Accounts" : "Accounts (" + Accounts.Count + ")";
        RulesTitle = Rules.Count == 0 ? "Rules" : "Rules (" + Rules.Count + ")";
    }

    [RelayCommand]
    private async Task PollNowAsync()
    {
        StatusText = "Polling now…";
        var result = await _service.PollAsync(CancellationToken.None).ConfigureAwait(true);
        Refresh();
        StatusText = result.Ok
            ? $"Polled {result.Accounts} account(s): {result.Fetched} fetched, {result.Matched} matched, " +
              $"{result.Dispatched} started, {result.Queued} queued, {result.Skipped} skipped"
            : "Poll failed: " + (result.Error ?? "unknown");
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
        AccountDraft = MailAccountDraft.From(row.Account);
    }

    [RelayCommand]
    private void CancelEdit()
    {
        DraftError = "";
        AccountDraft = null;
        RuleDraft = null;
    }

    [RelayCommand]
    private void SaveAccount()
    {
        if (AccountDraft is not { } draft) return;
        var account = draft.ToAccount();
        if (MailStore.ValidateAccount(account) is { } error)
        {
            DraftError = error;
            return;
        }
        var list = MailStore.LoadAccounts(SharedConfig.Home).Accounts
            .Where(a => !string.Equals(a.Id, account.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(account);
        try
        {
            MailStore.SaveAccounts(SharedConfig.Home, list);
            AccountDraft = null;
            DraftError = "";
            Refresh();
            _toast("Account saved: " + account.Name);
        }
        catch (Exception ex)
        {
            DraftError = MailSecrets.Redact(ex.Message, list);
        }
    }

    [RelayCommand]
    private void DeleteAccount(MailAccountRow? row)
    {
        if (row is null) return;
        var list = MailStore.LoadAccounts(SharedConfig.Home).Accounts
            .Where(a => !string.Equals(a.Id, row.Account.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        MailStore.SaveAccounts(SharedConfig.Home, list);
        Refresh();
        _toast("Account removed: " + row.Name);
    }

    [RelayCommand]
    private void ToggleAccount(MailAccountRow? row)
    {
        if (row is null) return;
        var list = MailStore.LoadAccounts(SharedConfig.Home).Accounts
            .Select(a => string.Equals(a.Id, row.Account.Id, StringComparison.OrdinalIgnoreCase)
                ? a with { Enabled = !a.Enabled }
                : a)
            .ToList();
        MailStore.SaveAccounts(SharedConfig.Home, list);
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
            var result = await MailInboxHost.TestAccountAsync(row.Account, CancellationToken.None).ConfigureAwait(true);
            row.TestText = result.Ok ? "Connected. " + (result.Error ?? "") : "Failed: " + result.Error;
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
            var result = await MailInboxHost.SendTestAsync(row.Account, CancellationToken.None).ConfigureAwait(true);
            row.TestText = result.Ok ? "Test mail sent to " + row.Account.Address : "Send failed: " + result.Error;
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
    private void SaveRule()
    {
        if (RuleDraft is not { } draft) return;
        var rule = draft.ToRule();
        if (MailStore.ValidateRule(rule) is { } error)
        {
            DraftError = error;
            return;
        }
        var list = MailStore.LoadRules(SharedConfig.Home).Rules
            .Where(r => !string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(rule);
        try
        {
            MailStore.SaveRules(SharedConfig.Home, list);
            RuleDraft = null;
            DraftError = "";
            Refresh();
            _toast("Rule saved: " + rule.Name);
        }
        catch (Exception ex)
        {
            DraftError = ex.Message;
        }
    }

    [RelayCommand]
    private void DeleteRule(MailRuleRow? row)
    {
        if (row is null) return;
        var list = MailStore.LoadRules(SharedConfig.Home).Rules
            .Where(r => !string.Equals(r.Id, row.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        MailStore.SaveRules(SharedConfig.Home, list);
        Refresh();
        _toast("Rule removed: " + row.Name);
    }

    [RelayCommand]
    private void ToggleRule(MailRuleRow? row)
    {
        if (row is null) return;
        var list = MailStore.LoadRules(SharedConfig.Home).Rules
            .Select(r => string.Equals(r.Id, row.Id, StringComparison.OrdinalIgnoreCase)
                ? r with { Enabled = !r.Enabled }
                : r)
            .ToList();
        MailStore.SaveRules(SharedConfig.Home, list);
        Refresh();
    }

    [RelayCommand]
    private async Task ApproveAsync(MailQueueRow? row)
    {
        if (row is null) return;
        var result = await _service.ApproveAsync(row.Id, CancellationToken.None).ConfigureAwait(true);
        if (!result.Ok) _toast("Approve failed: " + (result.Error ?? "unknown"));
        Refresh();
    }

    [RelayCommand]
    private void Discard(MailQueueRow? row)
    {
        if (row is null) return;
        _service.Discard(row.Id);
        Refresh();
    }

    [RelayCommand]
    private void Close() => _close();

    /// <summary>页面关闭时解除订阅（页面 VM 由窗口缓存，重复打开不会叠加回调）。</summary>
    public void Detach() => _service.Changed -= OnServiceChanged;
}


