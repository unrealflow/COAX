using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 代理组一行：ComboBox 选中即切换节点（对齐 ChatACP vpnPanel 的组列表）。
/// 组行自持切换逻辑，面板 XAML 只做双向绑定，code-behind 不需要事件处理。
/// </summary>
public sealed partial class VpnGroupRow : ObservableObject
{
    private readonly Func<string, string, Task> _select;
    private bool _applying;

    public VpnGroupRow(VpnProxyGroup group, Func<string, string, Task> select)
    {
        Name = group.Name;
        Type = group.Type;
        Now = group.Now;
        All = new ObservableCollection<string>(group.All);
        _select = select;
        _applying = true;
        // now 未必在 all 中（URLTest 自动测速）：回落到首项，避免下拉显示空白
        Selected = All.Contains(group.Now) ? group.Now : All.FirstOrDefault();
        _applying = false;
    }

    public string Name { get; }

    public string Type { get; }

    public string Now { get; private set; }

    public ObservableCollection<string> All { get; }

    [ObservableProperty]
    private string? _selected;

    partial void OnSelectedChanged(string? value)
    {
        if (_applying || string.IsNullOrEmpty(value) || value == Now) return;
        Now = value;
        OnPropertyChanged(nameof(Now));
        _ = ApplyAsync(value);
    }

    private async Task ApplyAsync(string proxy)
    {
        try { await _select(Name, proxy); }
        catch { /* fail-soft：切换失败由服务日志体现，不打断 UI */ }
    }
}

/// <summary>VPN 面板视图模型（对应 ChatACP <c>vpn/vpnPanel.ts</c> 的信息架构）。</summary>
public sealed partial class VpnPanelViewModel : ObservableObject, IPaneFreezable
{
    private bool _frozen;
    private bool _refreshDeferred;

    /// <summary>D4: inactive workspace defers a refresh until it is shown again.</summary>
    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (!value && _refreshDeferred)
            {
                _refreshDeferred = false;
                _ = RefreshAsync();
            }
        }
    }
    private readonly VpnService _service;
    private readonly IUiDispatcher _ui;
    private string? _subscriptionUrl;

    public VpnPanelViewModel(VpnService service, IUiDispatcher? ui = null)
    {
        _service = service;
        _ui = ui ?? UiDefaults.Ui;
        _status = service.Status;
        _statusText = service.StatusText;
        _subscriptionUrl = ReadSubscriptionUrl();
        _coreAllowedHostsText = ReadCoreAllowedHosts();
        _coreSha256 = ReadCoreSha256();
        Sync();
        _service.Changed += OnServiceChanged;
        // 首帧就把组列表补上；服务未运行时 GetGroupsAsync 静默返回空表
        _ = LoadGroupsAsync();
    }

    /// <summary>PF1: detach the service event and drop the group list; next access rebuilds the panel.</summary>
    public void ReleaseResources()
    {
        _service.Changed -= OnServiceChanged;
        Groups.Clear();
        Log.Clear();
        _refreshDeferred = false;
    }

    [ObservableProperty]
    private VpnStatus _status;

    [ObservableProperty]
    private string _statusText;

    /// <summary>核心下载地址（面板输入框；为空时下载按钮报 core-url-invalid）。</summary>
    [ObservableProperty]
    private string _coreUrl = "";

    /// <summary>核心下载主机白名单（逗号 / 分号 / 空格分隔，写回 <c>vpn.coreAllowedHosts</c>，P2-9）。</summary>
    [ObservableProperty]
    private string _coreAllowedHostsText = "";

    /// <summary>核心文件 SHA-256（64 位十六进制，写回 <c>vpn.coreSha256</c>，P2-9）。</summary>
    [ObservableProperty]
    private string _coreSha256 = "";

    /// <summary>核心策略保存结果（成功为“已保存”，失败含 <see cref="SharedConfig.SaveFailureText"/>）。</summary>
    [ObservableProperty]
    private string _corePolicyStatus = "";

    public ObservableCollection<VpnGroupRow> Groups { get; } = [];

    public ObservableCollection<string> Log { get; } = [];

    public bool IsRunning => Status.Running;

    public bool HasError => !string.IsNullOrEmpty(Status.Error);

    public string EnabledText => Status.Enabled ? "Yes" : "No";

    public string PidText => Status.Pid?.ToString() ?? "—";

    public string ErrorText => string.IsNullOrEmpty(Status.Error) ? "—" : DescribeError(Status.Error!);

    public string SubscriptionUrlText => string.IsNullOrWhiteSpace(_subscriptionUrl) ? "(not configured)" : _subscriptionUrl!;

    public string SubscriptionUpdatedAtText =>
        string.IsNullOrWhiteSpace(Status.SubscriptionUpdatedAt) ? "Subscription: never updated" : $"Subscription: {Status.SubscriptionUpdatedAt}";

    /// <summary>日志区文本（单文本框绑定，避免长列表反复重建导致滚动跳动）。</summary>
    public string LogText => Log.Count == 0 ? "(no logs)" : string.Join(Environment.NewLine, Log);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_frozen)
        {
            _refreshDeferred = true;
            return;
        }
        await _service.RefreshAsync();
        Sync();
        await LoadGroupsAsync();
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        await _service.StartAsync();
        Sync();
        await LoadGroupsAsync();
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        await _service.StopAsync();
        Sync();
    }

    [RelayCommand]
    private async Task UpdateSubscriptionAsync()
    {
        await _service.UpdateSubscriptionAsync();
        Sync();
    }

    [RelayCommand]
    private async Task DownloadCoreAsync()
    {
        await _service.DownloadCoreAsync((CoreUrl ?? "").Trim());
        Sync();
    }

    /// <summary>保存核心下载策略（P2-9）：写回 <c>agents.json</c> 的 <c>vpn.coreAllowedHosts</c> / <c>vpn.coreSha256</c>；失败不覆盖缓存并显示原因。</summary>
    [RelayCommand]
    private void SaveCorePolicy()
    {
        try
        {
            var cfg = SharedConfig.Agents;
            var hosts = (CoreAllowedHostsText ?? "")
                .Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
                .Select(h => h.Trim())
                .Where(h => h.Length > 0)
                .ToList();
            if (hosts.Count == 0)
            {
                cfg.Remove("vpn", "coreAllowedHosts");
            }
            else
            {
                var array = new JsonArray();
                foreach (var host in hosts) array.Add((JsonNode?)JsonValue.Create(host));
                cfg.Set(array, "vpn", "coreAllowedHosts");
            }
            var sha = (CoreSha256 ?? "").Trim();
            if (sha.Length == 0) cfg.Remove("vpn", "coreSha256");
            else cfg.Set(JsonValue.Create(sha), "vpn", "coreSha256");
            CorePolicyStatus = cfg.Save() ? "Saved" : "Save failed: " + cfg.SaveFailureText;
        }
        catch (Exception ex)
        {
            CorePolicyStatus = "Save failed: " + ex.Message;
        }
    }

    /// <summary>
    /// 切换代理组的当前节点（组行 ComboBox 与外部调用共用）。
    /// 不做成 [RelayCommand]：MVVM Toolkit 的 RelayCommand 不支持双参数方法。
    /// </summary>
    public async Task SelectAsync(string group, string proxy)
    {
        await _service.SelectAsync(group, proxy);
        Sync();
    }

    private async Task LoadGroupsAsync()
    {
        var groups = await _service.GetGroupsAsync();
        Groups.Clear();
        foreach (var group in groups) Groups.Add(new VpnGroupRow(group, SelectAsync));
    }

    /// <summary>从服务拉一次快照（同步、无网络）。</summary>
    private void Sync()
    {
        Status = _service.Status;
        StatusText = _service.StatusText;
        _subscriptionUrl = ReadSubscriptionUrl();
        OnPropertyChanged(nameof(SubscriptionUrlText));

        Log.Clear();
        foreach (var line in _service.Log) Log.Add(line);
        OnPropertyChanged(nameof(LogText));
    }

    partial void OnStatusChanged(VpnStatus value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(EnabledText));
        OnPropertyChanged(nameof(PidText));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(SubscriptionUpdatedAtText));
    }

    private void OnServiceChanged()
    {
        // 服务事件可能来自任意线程：UI 线程直接刷新，其余线程投回 UI 线程。
        if (_ui.CheckAccess()) Sync();
        else _ui.Post(Sync);
    }

    private static string? ReadSubscriptionUrl()
    {
        try { return SharedConfig.AgentsReadOnly.GetString("vpn", "subscriptionUrl"); }
        catch { return null; }
    }

    private static string ReadCoreAllowedHosts()
    {
        try
        {
            var cfg = SharedConfig.AgentsReadOnly;
            var list = cfg.GetStrings("vpn", "coreAllowedHosts");
            if (list.Length > 0) return string.Join(", ", list);
            return cfg.GetString("vpn", "coreAllowedHosts") ?? "";
        }
        catch { return ""; }
    }

    private static string ReadCoreSha256()
    {
        try { return SharedConfig.AgentsReadOnly.GetString("vpn", "coreSha256") ?? ""; }
        catch { return ""; }
    }

    /// <summary>P2-9：核心下载 / 配置错误码转为面板可直接操作的中文提示。</summary>
    internal static string DescribeError(string code) => code switch
    {
        "core-host-not-allowed" =>
            "core-host-not-allowed: the core download host is not in the vpn.coreAllowedHosts allowlist; add it under Core Host Allowlist below and click Save Core Policy",
        "core-hash-missing" =>
            "core-hash-missing: no valid vpn.coreSha256 configured (64 hex chars); fill it in below and click Save Core Policy",
        "core-url-invalid" => "core-url-invalid: the core download URL must be an https URL",
        "core-hash-mismatch" => "core-hash-mismatch: SHA-256 of the downloaded file does not match vpn.coreSha256; not written to disk",
        "core-download-invalid" => "core-download-invalid: unexpected core file size (under 1 MB); not written to disk",
        "core-download-failed" => "core-download-failed: core download failed (stop mihomo before updating the core); see logs",
        _ => code,
    };
}
