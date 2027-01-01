using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Messages;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ───────────────────────────── 主题包 ─────────────────────────────
    // 主题解析 / 壁纸解码都在 ShellTheme（进程级一份）；这里只保留配置写回与命令。

    private void LoadThemePacks() => Theme.ReloadPacks();

    /// <summary>应用主题：全进程一份，切工作区命中已应用状态时什么都不做（§九 X3）。</summary>
    public void ApplyThemeByName(string? name, bool force = false, bool announce = false) =>
        Theme.Apply(name, force, announce ? message => AddAction(message, "theme", "Theme pack applied") : null);

    /// <summary>切换主题包并写回 <c>agents.json</c> 的 <c>theme.uiTheme</c>（决策 §11-8）。</summary>
    [RelayCommand]
    private void PickTheme(string? name)
    {
        ThemeMenuOpen = false;
        if (string.IsNullOrWhiteSpace(name)) return;
        // 内置 Light/Dark：接受保留 id，写回 theme.uiTheme；命中时不扫描 theme-packs。
        if (CoaxPalette.TryGetBuiltin(name, out var builtin))
        {
            _agentsConfig.Set(JsonValue.Create(builtin.Id), "theme", "uiTheme");
            if (!_agentsConfig.Save())
                AddLog($"主题设置未写盘：{_agentsConfig.SaveFailureText}", "theme");
            ApplyThemeByName(builtin.Id, force: true, announce: true);
            return;
        }
        var pack = ThemePackService.List()
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(p.Id, name, StringComparison.OrdinalIgnoreCase));
        if (pack is null) return;
        _agentsConfig.Set(JsonValue.Create(pack.Id), "theme", "uiTheme");
        if (!_agentsConfig.Save())
            AddLog($"主题设置未写盘：{_agentsConfig.SaveFailureText}", "theme");
        // 用户明确选包：同名也要重读一次（磁盘上的包可能刚被替换）。
        ApplyThemeByName(pack.Id, force: true, announce: true);
    }

    [RelayCommand]
    private void ToggleThemeMenu() => ThemeMenuOpen = !ThemeMenuOpen;

    /// <summary>宿主侧文件选择器：主题包 zip。</summary>
    public Func<Task<string?>>? ThemeZipPicker { get; set; }

    /// <summary>宿主侧目录选择器：未打包的主题包目录。</summary>
    public Func<Task<string?>>? ThemeFolderPicker { get; set; }

    [RelayCommand]
    private Task ImportThemePackAsync() => ImportThemeAsync(zip: true);

    [RelayCommand]
    private Task ImportThemeFolderAsync() => ImportThemeAsync(zip: false);

    private async Task ImportThemeAsync(bool zip)
    {
        var picker = zip ? ThemeZipPicker : ThemeFolderPicker;
        if (picker is null) return;
        try
        {
            var path = await picker().ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(path)) return;
            var pack = ThemePackService.Import(path);
            LoadThemePacks();
            ApplyThemeByName(pack.Id, force: true, announce: true);
            AddAction("Theme pack imported: " + pack.Name, "theme", "Theme pack imported: " + pack.Name);
        }
        catch (Exception ex)
        {
            AddLog("导入主题包失败：" + ex.Message, "theme");
            AddAction("Failed to import theme pack", "theme", "Import failed: " + ex.Message);
        }
    }

    // ───────────────────────── agent 配置编辑器（agents.json）─────────────────────────

    public ObservableCollection<AgentConfigRow> AgentConfigs { get; } = [];

    [ObservableProperty]
    private bool _agentConfigOpen;

    partial void OnAgentConfigOpenChanged(bool value) => NotifyOverlayState();

    [ObservableProperty]
    private AgentConfigRow? _selectedAgentConfig;

    partial void OnSelectedAgentConfigChanged(AgentConfigRow? value)
    {
        if (value is null) return;
        AcAgentId = value.Id;
        AcCommand = value.Command;
        AcArgs = value.Args;
        AcEnv = value.Env;
        AcApprovalMode = value.ApprovalMode;
        AcDefaultModel = value.DefaultModel;
        AcSpawnMode = value.SpawnMode;
        AcMcpServers = value.McpServers;
    }

    [ObservableProperty] private string _acAgentId = "";
    [ObservableProperty] private string _acCommand = "";
    [ObservableProperty] private string _acArgs = "";
    [ObservableProperty] private string _acEnv = "";
    [ObservableProperty] private string _acApprovalMode = "";
    [ObservableProperty] private string _acDefaultModel = "";
    [ObservableProperty] private string _acSpawnMode = "";
    [ObservableProperty] private string _acMcpServers = "";
    [ObservableProperty] private string _agentConfigStatus = "";

    /// <summary>批准档位候选（空 = 不写该键，沿用 agent 默认）。</summary>
    public ObservableCollection<string> ApprovalModeOptions { get; } =
        ["", "ask", "auto", "yolo", "dontAsk", "never"];

    public ObservableCollection<string> SpawnModeOptions { get; } = ["", "raw", "bypass"];

    [RelayCommand]
    private void ToggleAgentConfig()
    {
        AgentConfigOpen = !AgentConfigOpen;
        if (AgentConfigOpen) LoadAgentConfigs();
    }

    private void LoadAgentConfigs()
    {
        AgentConfigs.Clear();
        if (_agentsConfig.Root["agents"] is JsonObject agents)
        {
            foreach (var (id, node) in agents)
            {
                if (node is not JsonObject o) continue;
                AgentConfigs.Add(new AgentConfigRow(
                    id,
                    Str(o, "command"),
                    JoinArgs(o["args"] as JsonArray),
                    JoinEnv(o["env"] as JsonObject),
                    Str(o, "approvalMode"),
                    Str(o, "defaultModel"),
                    Str(o, "spawnMode"),
                    JoinArgs(o["mcpServers"] as JsonArray)));
            }
        }
        SelectedAgentConfig = AgentConfigs.FirstOrDefault();
        OnPropertyChanged(nameof(AgentConfigSummary));
        AgentConfigStatus = AgentConfigs.Count == 0
            ? $"No presets in agents.json: {_agentsConfig.FilePath}"
            : $"{AgentConfigs.Count} presets · {_agentsConfig.FilePath}";

        static string Str(JsonObject o, string key) =>
            o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

        static string JoinArgs(JsonArray? arr) => arr is null
            ? ""
            : string.Join("\n", arr.OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0));

        static string JoinEnv(JsonObject? obj) => obj is null
            ? ""
            : string.Join("\n", obj.Select(kv =>
                kv.Value is JsonValue v && v.TryGetValue<string>(out var s) ? $"{kv.Key}={s}" : kv.Key));
    }

    [RelayCommand]
    private void SelectAgentConfig(AgentConfigRow? row) => SelectedAgentConfig = row;

    [RelayCommand]
    private void NewAgentConfig()
    {
        SelectedAgentConfig = null;
        AcAgentId = "";
        AcCommand = "";
        AcArgs = "";
        AcEnv = "";
        AcApprovalMode = "";
        AcDefaultModel = "";
        AcSpawnMode = "";
        AcMcpServers = "";
        AgentConfigStatus = "Enter an id and command, then click Save";
    }

    [RelayCommand]
    private void SaveAgentConfig()
    {
        var id = AcAgentId.Trim();
        if (id.Length == 0) { AgentConfigStatus = "ID is required"; return; }
        if (AcCommand.Trim().Length == 0) { AgentConfigStatus = "Command is required"; return; }

        // 保留该 agent 的未知键（例如插件注入的自定义字段），只覆盖编辑器管理的键。
        var command = AcCommand.Trim();
        var args = Lines(AcArgs);
        var env = new JsonObject();
        foreach (var (key, value) in ParseEnv(AcEnv)) env[key] = value;
        var approvalMode = AcApprovalMode;
        var defaultModel = AcDefaultModel;
        var spawnMode = AcSpawnMode;
        var mcpServers = Lines(AcMcpServers);
        _agentsConfig.Update(root =>
        {
            if (root["agents"] is not JsonObject agents)
            {
                agents = new JsonObject();
                root["agents"] = agents;
            }
            var entry = agents[id] as JsonObject ?? new JsonObject();
            entry["command"] = command;
            entry["args"] = args.DeepClone();
            entry["env"] = env.DeepClone();
            SetOrRemove(entry, "approvalMode", approvalMode);
            SetOrRemove(entry, "defaultModel", defaultModel);
            SetOrRemove(entry, "spawnMode", spawnMode);
            entry["mcpServers"] = mcpServers.DeepClone();
            agents[id] = entry;
        });

        if (_agentsConfig.Save())
        {
            AgentConfigStatus = $"Saved agents.{id} ({_agentsConfig.FilePath})";
            AddAction($"Agent config saved: {id}", "setting", "agents.json written");
        }
        else
        {
            AgentConfigStatus = $"Config not saved: {_agentsConfig.SaveFailureText}";
            AddAction($"Agent config not saved: {id}", "setting", _agentsConfig.SaveFailureText);
            AddLog($"agent 配置未写盘（{id}）：{_agentsConfig.SaveFailureText}", "setting");
        }
        InitAgents();
        LoadAgentConfigs();

        static JsonArray Lines(string text) => new(
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

        static void SetOrRemove(JsonObject entry, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) entry.Remove(key);
            else entry[key] = value.Trim();
        }
    }

    private static IEnumerable<(string Key, string Value)> ParseEnv(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;
            yield return (trimmed[..eq].Trim(), trimmed[(eq + 1)..].Trim());
        }
    }

    /// <summary>重新读取 agents.json：预设列表与默认 agent 立即刷新（设置页 + 取证共用）。</summary>
    [RelayCommand]
    private void ReloadAgents()
    {
        SharedConfig.InvalidateAgentsCache();
        InitAgents();
        LoadAgentConfigs();
        AddLog($"已重新读取 agent 预设（{_agentsConfig.FilePath}）", "agent");
    }

    [RelayCommand]
    private void DeleteAgentConfig()
    {
        var id = AcAgentId.Trim();
        if (id.Length == 0) { AgentConfigStatus = "Select an agent to delete first"; return; }
        if (_agentsConfig.Root["agents"] is not JsonObject agents || agents[id] is null)
        {
            AgentConfigStatus = $"agents.json has no {id}";
            return;
        }
        _agentsConfig.Update(root =>
        {
            if (root["agents"] is JsonObject current) current.Remove(id);
        });
        if (_agentsConfig.Save())
        {
            AgentConfigStatus = $"Deleted agents.{id}";
            AddAction($"Agent config deleted: {id}", "setting", "agents.json written");
        }
        else
        {
            AgentConfigStatus = $"Config not saved: {_agentsConfig.SaveFailureText}";
            AddAction($"Agent config deletion not saved: {id}", "setting", _agentsConfig.SaveFailureText);
            AddLog($"agent 配置删除未写盘（{id}）：{_agentsConfig.SaveFailureText}", "setting");
        }
        InitAgents();
        LoadAgentConfigs();
    }

    // ───────────────────────────── 设置 ─────────────────────────────

    // ── 字体设置（~/.chatacp/agents.json 的 ui 段）：全局字体 + 各区域字号 ──
    // 资源键由 CoaxControls.axaml 的样式 DynamicResource 引用，ApplyFonts 改键即全局生效。
    /// <summary>默认全局字体：霞鹜文楷（本机族名 LXGW WenKai），缺字回退 Cascadia Mono。</summary>
    private const string DefaultUiFont = CoaxFonts.DefaultUiFont;

    /// <summary>旧默认值；旧配置里存的是它时按「未选过」处理，跟随新默认。</summary>
    private const string LegacyDefaultUiFont = CoaxFonts.LegacyDefaultUiFont;

    public ObservableCollection<string> FontOptions { get; } = new()
    {
        DefaultUiFont,
        "LXGW WenKai",
        "Cascadia Mono",
        "Segoe UI",
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "Cascadia Code,Segoe UI,sans-serif",
    };

    [ObservableProperty]
    private string _uiFont = DefaultUiFont;

    [ObservableProperty]
    private double _chatFontSize = 13;

    [ObservableProperty]
    private double _inputFontSize = 13;

    [ObservableProperty]
    private double _chromeFontSize = 12;

    [ObservableProperty]
    private double _monoFontSize = 12;

    /// <summary>思考正文（spine 思考行的展开体）字号，独立于会话正文。</summary>
    [ObservableProperty]
    private double _thoughtFontSize = 12;

    partial void OnUiFontChanged(string value) => QueueApplyFonts();
    partial void OnChatFontSizeChanged(double value) => QueueApplyFonts();
    partial void OnInputFontSizeChanged(double value) => QueueApplyFonts();
    partial void OnChromeFontSizeChanged(double value) => QueueApplyFonts();
    partial void OnMonoFontSizeChanged(double value) => QueueApplyFonts();
    partial void OnThoughtFontSizeChanged(double value) => QueueApplyFonts();

    private bool _applyFontsQueued;

    /// <summary>
    /// 主题 / 字号档位一次会连写六个属性（字体族 + 五个字号）。每个回调都直接 ApplyFonts
    /// 会把同一份约 20 条应用级资源写六遍，每次写入都通知所有 DynamicResource 消费者重新解析。
    /// 这里合并到下一拍只应用一次；用户感知仍是同一帧生效。
    /// </summary>
    private void QueueApplyFonts()
    {
        if (_applyFontsQueued) return;
        _applyFontsQueued = true;
        _ui.Post(() =>
        {
            _applyFontsQueued = false;
            ApplyFonts();
        }, UiDispatchPriority.Background);
    }

    // ───────────────────────────── 日志级别（对齐 chatacp.logLevel） ─────────────────────────────

    /// <summary>级别从低到高；配置的级别之外的行不再进运行日志（报文通道不在此过滤）。</summary>
    public static readonly string[] LogLevelOrder = ["error", "warn", "info", "debug", "trace"];

    private string _logLevel = "info";

    /// <summary>运行日志过滤级别；写回 agents.json 的 <c>log.level</c>。</summary>
    public string LogLevel
    {
        get => _logLevel;
        set
        {
            var normalized = LogLevelOrder.Contains(value) ? value : "info";
            if (_logLevel == normalized) return;
            _logLevel = normalized;
            OnPropertyChanged();
            _agentsConfig.Set(JsonValue.Create(normalized), "log", "level");
            if (!_agentsConfig.Save())
                AddLog($"日志级别未写盘：{_agentsConfig.SaveFailureText}", "setting");
        }
    }

    private void LoadLogLevel()
    {
        var level = _agentsConfig.GetString("log", "level") ?? _agentsConfig.GetString("logLevel");
        if (!string.IsNullOrWhiteSpace(level) && LogLevelOrder.Contains(level.ToLowerInvariant()))
            _logLevel = level.ToLowerInvariant();
    }

    /// <summary>类别 → 级别：真实失败是 error；报文/更新是 trace；视图类与 vendor 协议通知是 debug（默认 info 不显示噪声）；其余是 info。</summary>
    internal static string LevelOfCategory(string category) => category switch
    {
        "error" => "error",
        "wire" or "update" or "traffic" => "trace",
        "ui" or "view" or "shot" or "layout" or "vendor" => "debug",
        _ => "info",
    };

    private bool LogVisible(string category)
        => Array.IndexOf(LogLevelOrder, LevelOfCategory(category)) <= Array.IndexOf(LogLevelOrder, _logLevel);

    /// <summary>启动时读回字体设置（缺省与 XAML 内的默认值一致）。</summary>
    private void LoadFonts()
    {
        var configuredFont = _agentsConfig.GetString("ui", "fontFamily");
        // 旧版本把默认值一并写回了配置；这一档按「没选过」处理，否则新默认对老配置不生效。
        UiFont = string.IsNullOrWhiteSpace(configuredFont) || configuredFont == LegacyDefaultUiFont
            ? DefaultUiFont
            : configuredFont;
        ChatFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "chatFontSize") ?? 13, 9, 28);
        InputFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "inputFontSize") ?? 13, 9, 28);
        ChromeFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "chromeFontSize") ?? 12, 9, 28);
        MonoFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "monoFontSize") ?? 12, 9, 28);
        ThoughtFontSize = Math.Clamp(_agentsConfig.GetDouble("ui", "thoughtFontSize") ?? 12, 9, 28);
        // 属性值与默认相同时不会触发 OnChanged，这里补一次：系统文字缩放（G6）必须在首帧生效。
        ApplyFonts();
    }

    /// <summary>把字体设置写进 Application.Resources（DynamicResource 引用即时生效）。</summary>
    public void ApplyFonts()
    {
        CoaxFonts.Apply(new CoaxFonts.Spec(UiFont, ChatFontSize, InputFontSize,
            ChromeFontSize, MonoFontSize, ThoughtFontSize));
    }

    [RelayCommand]
    private void ApplyFontsWithSave()
    {
        ApplyFonts();
        _agentsConfig.Set(JsonValue.Create(UiFont), "ui", "fontFamily");
        _agentsConfig.Set(JsonValue.Create(ChatFontSize), "ui", "chatFontSize");
        _agentsConfig.Set(JsonValue.Create(InputFontSize), "ui", "inputFontSize");
        _agentsConfig.Set(JsonValue.Create(ChromeFontSize), "ui", "chromeFontSize");
        _agentsConfig.Set(JsonValue.Create(MonoFontSize), "ui", "monoFontSize");
        _agentsConfig.Set(JsonValue.Create(ThoughtFontSize), "ui", "thoughtFontSize");
        if (_agentsConfig.Save())
        {
            AddAction("Font applied and written to agents.json (ui section)", "setting", "Font settings saved");
        }
        else
        {
            AddAction("Font applied but not written", "setting", _agentsConfig.SaveFailureText);
            AddLog($"字体设置未写盘：{_agentsConfig.SaveFailureText}", "setting");
        }
    }

    // ── 终端外观 / 行为（R2/R5）：coax-terminal.json，与 agents.json 解耦 ──

    [ObservableProperty]
    private string _terminalFontFamily = TerminalSettings.FontFamily;

    /// <summary>0 = 跟随「代码与终端」字号（CoaxFsMono）。</summary>
    [ObservableProperty]
    private double _terminalFontSize = TerminalSettings.FontSize;

    [ObservableProperty]
    private double _terminalLineHeight = TerminalSettings.LineHeight;

    [ObservableProperty]
    private bool _terminalMinContrast = TerminalSettings.MinContrast;

    [ObservableProperty]
    private bool _terminalCloseConfirm = TerminalSettings.CloseConfirm;

    [ObservableProperty]
    private bool _terminalIgnoreBracketedPaste = TerminalSettings.IgnoreBracketedPasteMode;

    [ObservableProperty]
    private bool _terminalPasteWarning = TerminalSettings.PasteWarning;

    [ObservableProperty]
    private double _terminalBellDuration = TerminalSettings.BellDuration;

    [ObservableProperty]
    private string _terminalRightClickBehavior = TerminalSettings.RightClickBehavior;

    [ObservableProperty]
    private string _terminalCursorStyle = TerminalSettings.CursorStyle;

    [ObservableProperty]
    private bool _terminalCursorBlink = TerminalSettings.CursorBlink;

    // 设置页「可见即生效」（§6.6）：改控件上的值就推给终端面板，点「应用」才写回文件。
    partial void OnTerminalFontFamilyChanged(string value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalFontSizeChanged(double value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalLineHeightChanged(double value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalMinContrastChanged(bool value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalCloseConfirmChanged(bool value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalIgnoreBracketedPasteChanged(bool value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalPasteWarningChanged(bool value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalBellDurationChanged(double value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalRightClickBehaviorChanged(string value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalCursorStyleChanged(string value) { PreviewTerminalSettings(); MarkTerminalDirty(); }
    partial void OnTerminalCursorBlinkChanged(bool value) { PreviewTerminalSettings(); MarkTerminalDirty(); }

    private void PreviewTerminalSettings() =>
        TerminalSettings.Preview(TerminalFontFamily, TerminalFontSize, TerminalLineHeight,
            TerminalMinContrast, TerminalCloseConfirm, TerminalIgnoreBracketedPaste,
            TerminalPasteWarning, TerminalBellDuration, TerminalRightClickBehavior,
            TerminalCursorStyle, TerminalCursorBlink);

    public IReadOnlyList<string> CursorStyleOptions { get; } =
        ["auto", "block", "block-outline", "underline", "underline-outline", "bar", "bar-outline"];

    public IReadOnlyList<string> RightClickOptions { get; } = ["default", "copyPaste", "paste", "selectWord", "nothing"];

    /// <summary>当前工作区信任状态（R5）；受限模式下不执行工作区来源的启动脚本。</summary>
    public string TerminalWorkspaceTrustText => TerminalSettings.IsWorkspaceTrusted(Cwd)
        ? "Workspace trusted"
        : "Workspace restricted (workspace-sourced scripts do not run)";

    public string TerminalSettingsSummary => TerminalSettings.Summary;

    public string TerminalProfileSummary =>
        $"{ProfileCatalog.All.Count} profiles (default {ProfileCatalog.Default?.Name ?? "default"})";

    [RelayCommand]
    private void ApplyTerminalAppearance()
    {
        var saved = TerminalSettings.Apply(TerminalFontFamily, TerminalFontSize, TerminalLineHeight,
            TerminalMinContrast, TerminalCloseConfirm, TerminalSettings.DefaultProfileId,
            TerminalIgnoreBracketedPaste, TerminalPasteWarning, TerminalBellDuration,
            TerminalRightClickBehavior, TerminalCursorStyle, TerminalCursorBlink,
            // 宽度表三项已从界面移除（§11-4）：控件没有对应 API，写回时保留配置文件里的现值。
            TerminalSettings.AmbiguousIsWide, TerminalSettings.UnicodeVersion,
            TerminalSettings.RescaleOverlappingGlyphs);
        _terminalDirtyVersion++;
        TerminalDirty = !saved;
        OnPropertyChanged(nameof(TerminalSettingsSummary));
        OnPropertyChanged(nameof(TerminalProfileSummary));
        OnPropertyChanged(nameof(DefaultTerminalProfileName));
        if (saved)
        {
            AddAction("Terminal settings written to coax-terminal.json (appearance / behavior / cursor)", "setting",
                "Terminal settings saved");
        }
        else
        {
            AddAction("Terminal settings applied but not written", "setting", "Failed to write coax-terminal.json (corrupt file or write-lock timeout)");
            AddLog("终端设置未写盘：coax-terminal.json 写入失败", "setting");
        }
    }

    /// <summary>信任当前工作区（R5）：写入 trustedWorkspaces 后，受限模式放开工作区脚本。</summary>
    [RelayCommand]
    private void TrustCurrentWorkspace()
    {
        if (TerminalSettings.TrustWorkspace(Cwd))
        {
            AddAction("Current workspace trusted", "setting", "Workspace trusted");
        }
        else
        {
            AddAction("Current workspace trusted but not written", "setting", "Failed to write coax-terminal.json (corrupt file or write-lock timeout)");
            AddLog("工作区信任状态未写盘：coax-terminal.json 写入失败", "setting");
        }
        OnPropertyChanged(nameof(TerminalWorkspaceTrustText));
    }

    /// <summary>profile 列表变化后刷新设置页摘要（探测在首次访问时执行）。</summary>
    public void RefreshTerminalProfiles()
    {
        OnPropertyChanged(nameof(TerminalProfileSummary));
        OnPropertyChanged(nameof(DefaultTerminalProfileName));
        OnPropertyChanged(nameof(TerminalProfileChoices));
    }

    /// <summary>设置页顶部开关行的「当前值」文案：状态在按钮旁边直接可读，不必滚到事实表。</summary>
    public string ApprovalModeText => SettingsText.ApprovalMode(ApprovalAskMode);

    /// <summary>批准档位的勾选语义：勾上 = 自动批准（OneWay 绑定，切换仍走 ToggleApprovalModeCommand）。</summary>
    public bool ApprovalAutoApprove => !ApprovalAskMode;

    /// <summary>Super agent 审批自动同意开关的当前值文案。</summary>
    public string AgentAutoApproveText => AgentAutoApprove ? "Auto-approve all requests" : "Ask every time";

    partial void OnAgentAutoApproveChanged(bool value) => OnPropertyChanged(nameof(AgentAutoApproveText));

    public string WriteGuardText => SettingsText.WriteGuard(WriteGuardEnabled);

    /// <summary>界面动效（G5）：COAX 自己的开关（默认开启，不跟随系统），持久化到 agents.json 的 ui.motion。</summary>
    [ObservableProperty]
    private bool _motionEnabled = MotionPolicy.Enabled;

    public string MotionText => SettingsText.Motion(MotionEnabled);

    /// <summary>给窗口的 noMotion 类：样式层据此取消过渡。</summary>
    public bool MotionOff => !MotionEnabled;

    private bool _syncingMotion;

    partial void OnMotionEnabledChanged(bool value)
    {
        if (!_syncingMotion) MotionPolicy.UserOverride = value;
        OnPropertyChanged(nameof(MotionText));
        OnPropertyChanged(nameof(MotionOff));
    }

    /// <summary>策略层被外部改动（例如探针直接改 MotionPolicy）后回填设置项，不回写 UserOverride。</summary>
    internal void SyncMotionFromPolicy()
    {
        var effective = MotionPolicy.Enabled;
        if (MotionEnabled == effective) return;
        _syncingMotion = true;
        try { MotionEnabled = effective; }
        finally { _syncingMotion = false; }
    }

    [RelayCommand]
    private void ToggleMotion()
    {
        MotionEnabled = !MotionEnabled;
        _agentsConfig.Set(JsonValue.Create(MotionEnabled), "ui", "motion");
        var saved = _agentsConfig.Save();
        if (!saved)
            AddLog($"界面动效设置未写盘：{_agentsConfig.SaveFailureText}", "setting");
        AddAction(saved
                ? $"UI motion: {(MotionEnabled ? "On" : "Off")} (written to agents.json)"
                : "UI motion setting not saved",
            "setting", saved ? $"ui.motion={MotionEnabled}" : _agentsConfig.SaveFailureText);
    }

    /// <summary>worker_wait 立即返回（默认开启），持久化到 agents.json 的 masterWorker.workerWaitImmediate。</summary>
    [ObservableProperty]
    private bool _workerWaitImmediate = true;

    public string WorkerWaitImmediateText => SettingsText.WorkerWaitImmediate(WorkerWaitImmediate);

    partial void OnWorkerWaitImmediateChanged(bool value) =>
        OnPropertyChanged(nameof(WorkerWaitImmediateText));

    [RelayCommand]
    private void ToggleWorkerWaitImmediate()
    {
        WorkerWaitImmediate = !WorkerWaitImmediate;
        _agentsConfig.Set(JsonValue.Create(WorkerWaitImmediate), "masterWorker", "workerWaitImmediate");
        var saved = _agentsConfig.Save();
        if (!saved)
            AddLog($"worker_wait 立即返回设置未写盘：{_agentsConfig.SaveFailureText}", "setting");
        AddAction(saved
                ? $"Instant worker_wait: {(WorkerWaitImmediate ? "On" : "Off")} (written to agents.json)"
                : "Instant worker_wait setting not saved",
            "setting", saved ? $"masterWorker.workerWaitImmediate={WorkerWaitImmediate}" : _agentsConfig.SaveFailureText);
    }

    public string AutoContinueText =>
        SettingsText.AutoContinue(AutoContinueEnabled, _autoContinueConfig.GetInt("maxConsecutive"));

    /// <summary>auto-continue 的实现细节（只进 Tooltip 与诊断节）。</summary>
    public string AutoContinueDetail => SettingsText.AutoContinueDetail(
        AutoContinueEnabled, _autoContinueConfig.GetInt("maxConsecutive"), _autoContinueConfig.GetString("prompt"));

    public string ImageWeightText => Theme.ImageWeightText;

    public string AgentConfigSummary =>
        AgentConfigs.Count == 0 ? "No custom agents configured" : $"{AgentConfigs.Count} custom agents";

    partial void OnApprovalAskModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ApprovalModeText));
        OnPropertyChanged(nameof(ApprovalAutoApprove));
    }

    partial void OnWriteGuardEnabledChanged(bool value) => OnPropertyChanged(nameof(WriteGuardText));

    partial void OnAutoContinueEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(AutoContinueText));
        OnPropertyChanged(nameof(AutoContinueDetail));
    }

    /// <summary>
    /// 读 auto-continue 的开关状态（内存里的配置对象，不碰磁盘）。
    /// 开关行自己显示当前值，所以点击「切换」只需要更新文本，不必重建整张事实表。
    /// </summary>
    private void LoadAutoContinue()
    {
        AutoContinueEnabled = _autoContinueConfig.GetBool("enabled") ?? false;
        OnPropertyChanged(nameof(AutoContinueText));
        OnPropertyChanged(nameof(AutoContinueDetail));
    }

    /// <summary>
    /// 设置页的只读事实表。构建包含读取 agents.json、扫描主题包目录（逐个解析 theme.json）与
    /// 桥清单，属于打开面板的一次性工作；点击「切换」不重建（2026-11-19 反馈里的卡顿来源）。
    /// </summary>
    private void RefreshSettingsFacts()
    {
        SettingsFacts.Clear();
        // 批准档位 / 写守卫 / auto-continue / primary 创建锁的当前值由设置页顶部的
        // 开关行直接显示（ApprovalModeText 等），这里不再重复列一遍。
        SettingsFacts.Add(new ToolSection("EOL/BOM", "setting", "Preserved (reuses Core WritePipeline)"));
        SettingsFacts.Add(new ToolSection("Shared config", "setting", _agentsConfig.FilePath));
        var vpnEnabled = _agentsConfig.GetBool("vpn", "enabled");
        SettingsFacts.Add(new ToolSection("VPN（vpn.enabled）", "setting", vpnEnabled is null ? "Not configured" : vpnEnabled.Value ? "On" : "Off"));
        var maxWorkers = _agentsConfig.GetInt("workers", "maxWorkers");
        SettingsFacts.Add(new ToolSection("workers.maxWorkers", "setting", maxWorkers?.ToString() ?? "Not configured"));
        SettingsFacts.Add(new ToolSection("Session processes (client-wide)", "setting", ProcessBudget.Shared.Describe()));
        var inject = _agentsConfig.GetBool("workers", "injectMcpToPrimary");
        SettingsFacts.Add(new ToolSection("workers.injectMcpToPrimary", "setting", inject?.ToString() ?? "Not configured"));
        SettingsFacts.Add(new ToolSection("wci.llm", "setting",
            _agentsConfig.GetString("wci", "llm", "modelId") is { } model
                ? $"modelId={model} (apiKey hidden)"
                : "Not configured"));
        SettingsFacts.Add(new ToolSection("Theme pack folder", "setting", ThemePackService.PacksRoot));
        SettingsFacts.Add(new ToolSection("Theme packs", "setting", ThemePackService.List().Count.ToString()));
        // 桥可能还没起（空工作区没 agent）：报「未启动」与默认清单路径，不为了设置页一行文案去建运行时。
        var bridge = _state.Runtime?.Bridge;
        SettingsFacts.Add(new ToolSection("Host tool bridge", "setting",
            bridge is { Running: true }
                ? $"{bridge.Url} ({bridge.EffectiveToolNames.Count} tools)"
                : "Not started"));
        SettingsFacts.Add(new ToolSection("Bridge manifest", "setting", bridge?.ConfigPath ?? HostToolBridge.SharedConfigPath));
        SettingsFacts.Add(new ToolSection("Bridge tool allowlist", "setting", string.Join(" / ",
            bridge?.EffectiveToolNames ?? HostToolBridge.ToolNames)));
        SettingsFacts.Add(new ToolSection("Agent terminal entries", "setting",
            $"{AgentTerminals.Count} entries ({AgentTerminalRunningCount} running)"));
        SettingsFacts.Add(new ToolSection("auto-continue（auto-continue.json）", "setting", AutoContinueDetail));
        // PF3：诊断节展开时由 OnDiagnosticsExpandedChanged 启用按来源的长帧归因（默认折叠 / 关闭）。
        SettingsFacts.Add(new ToolSection("UI timeslice (PF3)", "setting", UiWorkScheduler.Ui.Describe()));

        SettingsFacts.Add(new ToolSection("Log level (log.level)", "setting",
            $"{_logLevel} (switch from the command palette)"));
        // 宿主专用键：VS Code 扩展会消费，桌面端不读取；显式标出来，避免被当成漏读。
        SettingsFacts.Add(new ToolSection("Host-only keys", "setting",
            "logTraffic / debugAgent / detachedSpawn / inspector.refreshMs / statusBar.showBilling (not used by the desktop app)"));
    }

    [RelayCommand]
    private void ToggleApprovalMode()
    {
        ApprovalAskMode = !ApprovalAskMode;
        LoadAutoContinue();
        RestartLiveAgent();
    }

    /// <summary>Super agent 全部审批自动同意开关：切换即生效（无需重启），写回 agents.json 的 agent.autoApprove。</summary>
    [RelayCommand]
    private void ToggleAgentAutoApprove()
    {
        AgentAutoApprove = !AgentAutoApprove;
        _agentsConfig.Set(JsonValue.Create(AgentAutoApprove), "agent", "autoApprove");
        if (_agentsConfig.Save())
        {
            AddAction($"Coordinator approvals: {AgentAutoApproveText} (written to agents.json)", "setting",
                $"agent.autoApprove={AgentAutoApprove}");
        }
        else
        {
            AddAction("Coordinator approval setting not saved", "setting", _agentsConfig.SaveFailureText);
            AddLog($"agent.autoApprove 未写盘：{_agentsConfig.SaveFailureText}", "setting");
        }
    }

    [RelayCommand]
    private void ToggleWriteGuard()
    {
        WriteGuardEnabled = !WriteGuardEnabled;
        LoadAutoContinue();
        RestartLiveAgent();
    }

    /// <summary>
    /// 写回配置后重启当前会话；空工作区没有 agent 可重启，不该因为点一个开关就拉起进程。
    /// </summary>
    private void RestartLiveAgent()
    {
        if (_activeSession is { Session.IsAlive: true }) _ = RestartAsync(null);
    }

    [RelayCommand]
    private void ToggleAutoContinue() => SetAutoContinueEnabled(!AutoContinueEnabled);

    // ───────────────────────────── agent 终端可见性（设计文档 §8 / §9） ─────────────────────────────

    /// <summary>agent 可读取当前终端（P3，默认开）。关闭后宿主桥不广告也不接受 terminal_snapshot。</summary>
    [ObservableProperty]
    private bool _terminalSnapshotEnabled = true;

    /// <summary>OSC 133 shell 集成与 terminal_history（P4，默认关；新终端页签生效）。</summary>
    [ObservableProperty]
    private bool _shellIntegrationEnabled;

    /// <summary>会话流是否显示思考块（Grok 的 show_thinking_blocks；默认开，Ctrl+Shift+H 切换）。</summary>
    [ObservableProperty]
    private bool _showThinking = true;

    public string TerminalSnapshotText => SettingsText.TerminalSnapshot(TerminalSnapshotEnabled);

    public string ShellIntegrationText => SettingsText.ShellIntegration(ShellIntegrationEnabled);

    partial void OnTerminalSnapshotEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(TerminalSnapshotText));
        ApplyTerminalSettings();
    }

    partial void OnShellIntegrationEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShellIntegrationText));
        ApplyTerminalSettings();
    }

    [RelayCommand]
    private void ToggleTerminalSnapshot()
    {
        TerminalSnapshotEnabled = !TerminalSnapshotEnabled;
        _agentsConfig.Set(JsonValue.Create(TerminalSnapshotEnabled), "terminal", "snapshot");
        if (_agentsConfig.Save())
        {
            AddAction($"Agent can read the terminal: {TerminalSnapshotText} (written to agents.json)", "setting",
                $"terminal.snapshot={TerminalSnapshotEnabled}");
        }
        else
        {
            AddAction("Agent terminal-read setting not saved", "setting", _agentsConfig.SaveFailureText);
            AddLog($"terminal.snapshot 未写盘：{_agentsConfig.SaveFailureText}", "setting");
        }
    }

    [RelayCommand]
    private void ToggleShellIntegration()
    {
        ShellIntegrationEnabled = !ShellIntegrationEnabled;
        _agentsConfig.Set(JsonValue.Create(ShellIntegrationEnabled), "terminal", "history");
        if (_agentsConfig.Save())
        {
            AddAction($"Terminal command history: {ShellIntegrationText} (written to agents.json)", "setting",
                $"terminal.history={ShellIntegrationEnabled}");
        }
        else
        {
            AddAction("OSC 133 command history setting not saved", "setting", _agentsConfig.SaveFailureText);
            AddLog($"terminal.history 未写盘：{_agentsConfig.SaveFailureText}", "setting");
        }
    }

    /// <summary>设置变化同步到所有驻留工作区的宿主桥（工具白名单与 /call 分发必须同一口径；/health 不受影响）。</summary>
    private void ApplyTerminalSettings()
    {
        if (_state.Runtime is { } current) ApplyTerminalSettings(current);
        if (Host is null) return;
        foreach (var state in Host.Residents.Values)
            if (state.Runtime is { } runtime && !ReferenceEquals(runtime, _state.Runtime))
                ApplyTerminalSettings(runtime);
    }

    private void ApplyTerminalSettings(WorkspaceRuntime runtime)
    {
        runtime.TerminalSnapshotEnabled = TerminalSnapshotEnabled;
        runtime.TerminalHistoryEnabled = ShellIntegrationEnabled;
    }


    /// <summary>auto-continue 开关的唯一写入口（设置面板与自动化面板共用，写回共用配置）。</summary>
    private void SetAutoContinueEnabled(bool enabled)
    {
        AutoContinueEnabled = enabled;
        _autoContinueConfig.Set(JsonValue.Create(enabled), "enabled");
        var saved = _autoContinueConfig.Save();
        LoadAutoContinue();
        AutomationPanel.RefreshAutoContinue();
        if (saved)
        {
            AddAction($"auto-continue {(enabled ? "on" : "off")} (written to {_autoContinueConfig.FilePath})", "setting",
                $"auto-continue {(enabled ? "on" : "off")}");
        }
        else
        {
            AddAction($"auto-continue {(enabled ? "on" : "off")} (not saved)", "setting",
                _autoContinueConfig.SaveFailureText);
            AddLog($"auto-continue 设置未写盘：{_autoContinueConfig.SaveFailureText}", "setting");
        }
    }

    [RelayCommand]
    private void ApplyWallpaper()
    {
        _agentsConfig.Set(JsonValue.Create(Math.Clamp(ImageWeight, 0, 1)), "theme", "imageWeight");
        if (_agentsConfig.Save())
        {
            AddAction($"Wallpaper weight {ImageWeight:0.00} (written to agents.json)", "setting",
                $"Wallpaper weight {ImageWeight:0.00}");
        }
        else
        {
            AddAction($"Wallpaper weight {ImageWeight:0.00} (not saved)", "setting", _agentsConfig.SaveFailureText);
            AddLog($"背景图权重未写盘：{_agentsConfig.SaveFailureText}", "setting");
        }
        // 权重同时决定配色插值，因此写回后重新应用一次主题。
        ApplyThemeByName(_agentsConfig.GetString("theme", "uiTheme"), announce: true);
    }

}
