using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 计算机操作（Computer Use）：**复用 dsh 桌面版自带的 <c>cua-mcp</c>**，COAX 不实现第二套
/// 输入注入 / 截图 / 无障碍栈。开关只决定「会话的 mcpServers 里是否挂 <c>dsh-cua</c>」。
/// <para>
/// 这条链路和 dsh 官方给 Codex / Claude Code 的接入方式完全一致（同一个 stdio server、同样三个工具），
/// 原生助手用的是安装目录里已编译好的 <c>dsh-cua-windows.exe</c>，不额外安装任何东西。
/// </para>
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>检测结果的缓存（设置页与建会话都要用，只在开启 / 重新检测时刷新）。</summary>
    private DshCuaInstall? _cuaInstall;

    /// <summary>最近一次检测失败的原因（给设置页一行可读文案）。</summary>
    private string? _cuaDetectError;

    /// <summary>供 AcpHost 管道线程读取的不可变快照（设置变动时在 UI 线程整体替换）。</summary>
    private sealed record CuaRelaySnapshot(bool Enabled, DshCuaInstall? Install, string Consent, string? Error);

    private volatile CuaRelaySnapshot _cuaRelaySnapshot = new(false, null, "allow", null);

    private void RefreshCuaRelaySnapshot() =>
        _cuaRelaySnapshot = new(ComputerUseEnabled, _cuaInstall, ComputerUseConsent, _cuaDetectError);

    /// <summary>AcpHost 按需启动 dsh-cua 时实时取配置：只读快照，不切线程也不扫盘。</summary>
    private DshCuaConfigResult ResolveCuaRelayConfig(string workspace)
    {
        var snap = _cuaRelaySnapshot;
        if (!snap.Enabled) return DshCuaConfigResult.Fail("计算机操作已关闭");
        if (snap.Install is not { } install)
            return DshCuaConfigResult.Fail(snap.Error ?? "未检测到 DeepSeek Harness 桌面版");
        return DshCuaConfigResult.Ok(DshComputerUse.BuildSpawnConfig(install, workspace, snap.Consent));
    }

    /// <summary>设置变动后重启各工作区的 MCP 监听宿主：释放旧 dsh-cua 子进程，URL 保持不变。</summary>
    private void RestartCuaRelays()
    {
        var states = Host is { } host
            ? host.Residents.Values.ToList()
            : new List<WorkspaceState> { _state };
        if (!states.Contains(_state)) states.Add(_state);
        foreach (var state in states)
        {
            try
            {
                if (state.Runtime?.Mcp is { Running: true } mcp) mcp.RestartRelay();
            }
            catch (Exception)
            {
                // 单个工作区宿主重启失败不影响设置写回；下次建会话会按 HttpListening 兜底。
            }
        }
    }

    /// <summary>取证口：最近一次检测命中的安装（关闭状态也会有值，便于截图留证）。</summary>
    internal DshCuaInstall? DetectedComputerUse => _cuaInstall;

    /// <summary>agent 是否可以使用 dsh 桌面版的计算机操作（写回 <c>agents.json</c> 的 <c>computerUse.enabled</c>）。</summary>
    [ObservableProperty]
    private bool _computerUseEnabled;

    /// <summary>显式指定 dsh 安装根 / 可执行文件（留空 = 自动探测）。</summary>
    [ObservableProperty]
    private string _computerUseDshPath = "";

    /// <summary>显式指定 Harness home（留空 = <基础 home>\cua-mcp 隔离目录）。</summary>
    [ObservableProperty]
    private string _computerUseHome = "";

    /// <summary><c>allow</c>（整场授权）或 <c>elicit</c>（由客户端询问，agent 通常不支持）。</summary>
    [ObservableProperty]
    private string _computerUseConsent = "allow";

    public string ComputerUseText => SettingsText.ComputerUse(ComputerUseEnabled, ComputerUseConsent);

    /// <summary>授权方式的中文展示（checked = 整场授权）；字符串值 allow / elicit 只留在配置与诊断。</summary>
    public bool ComputerUseAllow => string.Equals(ComputerUseConsent, "allow", StringComparison.Ordinal);

    public string ComputerUseConsentText => SettingsText.ComputerUseConsent(ComputerUseConsent);

    /// <summary>设置页明细：启动器 + home + 来源；探测失败时给原因。</summary>
    public string ComputerUseDetail
    {
        get
        {
            if (_cuaInstall is { } install)
                return $"{install.Launcher} · home={install.Home} · source={install.Source}";
            return _cuaDetectError ?? "No dsh desktop installation found (set the path in Settings)";
        }
    }

    /// <summary>三个 MCP 工具的一行摘要，只在开启时展示。</summary>
    public string ComputerUseTools => DshComputerUse.ToolNames;

    partial void OnComputerUseEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ComputerUseText));
        RefreshCuaRelaySnapshot();
    }

    partial void OnComputerUseConsentChanged(string value)
    {
        OnPropertyChanged(nameof(ComputerUseText));
        OnPropertyChanged(nameof(ComputerUseDetail));
        OnPropertyChanged(nameof(ComputerUseAllow));
        OnPropertyChanged(nameof(ComputerUseConsentText));
        RefreshCuaRelaySnapshot();
    }

    /// <summary>
    /// 启动时读回。**缺省开启**：dsh 桌面版装好就有能力，用户不必先找开关；
    /// 关掉的偏好会以 <c>computerUse.enabled=false</c> 留在 agents.json 里，下次照旧关闭。
    /// </summary>
    private void LoadComputerUse()
    {
        ComputerUseDshPath = _agentsConfig.GetString("computerUse", "dshPath") ?? "";
        ComputerUseHome = _agentsConfig.GetString("computerUse", "home") ?? "";
        var consent = _agentsConfig.GetString("computerUse", "consent");
        ComputerUseConsent = DshComputerUse.IsConsentMode(consent) ? consent! : "allow";
        ComputerUseEnabled = _agentsConfig.GetBool("computerUse", "enabled") ?? DshComputerUse.DefaultEnabled;
        DetectComputerUse();
    }

    /// <summary>
    /// 探测安装并补齐 <c>cua-mcp</c> profile 清单（注册表 / 进程枚举 / 目录候选都在服务层）。
    /// 只在开启 / 手动重新检测 / 启动读回时执行：建会话路径不应该每次都扫盘。
    /// </summary>
    private void DetectComputerUse()
    {
        try
        {
            var (install, error) = DshComputerUse.Detect(ComputerUseDshPath, ComputerUseHome);
            _cuaInstall = install;
            _cuaDetectError = error;
        }
        catch (Exception ex)
        {
            _cuaInstall = null;
            _cuaDetectError = "Detection failed: " + ex.Message;
        }
        RefreshCuaRelaySnapshot();
        OnPropertyChanged(nameof(ComputerUseDetail));
        OnPropertyChanged(nameof(ComputerUseEnabled));
    }

    /// <summary>设置页「计算机操作」开关：写回配置并重启当前会话（mcpServers 只在建会话时下发）。</summary>
    [RelayCommand]
    private void ToggleComputerUse()
    {
        ComputerUseEnabled = !ComputerUseEnabled;
        _agentsConfig.Set(JsonValue.Create(ComputerUseEnabled), "computerUse", "enabled");
        if (!string.IsNullOrWhiteSpace(ComputerUseConsent))
            _agentsConfig.Set(JsonValue.Create(ComputerUseConsent), "computerUse", "consent");
        var saved = _agentsConfig.Save();
        if (!saved)
            AddLog($"计算机操作设置未写盘：{_agentsConfig.SaveFailureText}", "setting");
        if (ComputerUseEnabled) DetectComputerUse();
        OnPropertyChanged(nameof(ComputerUseDetail));
        AddAction(saved
                ? $"Computer use: {ComputerUseText} (written to agents.json)"
                : "Computer use setting not saved",
            "setting", saved ? $"computerUse.enabled={ComputerUseEnabled}" : _agentsConfig.SaveFailureText);
        if (ComputerUseEnabled && _cuaInstall is null)
            ShowToast("Enabled, but no DeepSeek Harness desktop installation was found: set the path in Settings");
        RestartCuaRelays();
        RestartLiveAgent();
    }

    /// <summary>切换同意方式：<c>allow</c>（整场授权） ↔ <c>elicit</c>（每次询问）。</summary>
    [RelayCommand]
    private void ToggleComputerUseConsent()
    {
        ComputerUseConsent = ComputerUseConsent == "allow" ? "elicit" : "allow";
        _agentsConfig.Set(JsonValue.Create(ComputerUseConsent), "computerUse", "consent");
        var saved = _agentsConfig.Save();
        if (!saved)
            AddLog($"计算机操作同意方式未写盘：{_agentsConfig.SaveFailureText}", "setting");
        AddAction(saved
                ? $"Computer use authorization: {ComputerUseConsentText} (written to agents.json)"
                : "Computer use authorization not saved",
            "setting", saved ? $"computerUse.consent={ComputerUseConsent}" : _agentsConfig.SaveFailureText);
        RestartCuaRelays();
        RestartLiveAgent();
    }

    /// <summary>手动重新检测（升级 / 挪目录后不必重启客户端）。</summary>
    [RelayCommand]
    private void RefreshComputerUse()
    {
        DetectComputerUse();
        AddAction($"Computer use detection: {ComputerUseDetail}", "setting", "computerUse.detect");
        ShowToast(_cuaInstall is null ? "No dsh desktop computer use detected" : "Found dsh desktop computer use");
    }

    /// <summary>
    /// 把 <c>dsh-cua</c> 的 HTTP 中转条目追加进会话的 mcpServers（<see cref="BuildSessionMcpServers"/> 调用）。
    /// 探测过就复用缓存；只为建会话路径省一次扫盘，失败时不阻塞建会话。
    /// </summary>
    private void AppendComputerUseServer(List<JsonObject> servers, McpBridge mcp)
    {
        if (!ComputerUseEnabled) return;
        if (_cuaInstall is null) DetectComputerUse();
        if (_cuaInstall is null) return;
        if (servers.Any(s => string.Equals(Json.StrOf(s, "name"), DshComputerUse.ServerName,
                StringComparison.OrdinalIgnoreCase))) return;
        if (!mcp.EnsureHttpListening()) return;
        servers.Add(DshComputerUse.BuildRelayServerEntry(mcp.CuaUrl,
            mcp.TokenFor(McpPolicy.PrimaryCaller)));
    }
}
