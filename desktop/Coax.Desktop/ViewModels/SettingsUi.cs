using System;
using System.Linq;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// X-03：设置页过滤结果。按每个设置项的用户标签、配置键与 Tooltip 关键词匹配，
/// 节可见性由节内行可见性汇总；没有任何命中时 <see cref="NoMatches"/> 驱动空态文案。
/// </summary>
public sealed partial class SettingsFilterState : ObservableObject
{
    [ObservableProperty] private bool _approvalVisible;
    [ObservableProperty] private bool _writeGuardVisible;
    [ObservableProperty] private bool _motionVisible;
    [ObservableProperty] private bool _autoContinueVisible;
    [ObservableProperty] private bool _primaryCreateLockVisible;
    [ObservableProperty] private bool _terminalSnapshotVisible;
    [ObservableProperty] private bool _computerUseVisible;
    [ObservableProperty] private bool _computerUseConsentVisible;
    [ObservableProperty] private bool _shellIntegrationVisible;
    [ObservableProperty] private bool _agentConfigVisible;
    [ObservableProperty] private bool _runDocsVisible;
    [ObservableProperty] private bool _runSectionVisible;

    [ObservableProperty] private bool _authSectionVisible;

    [ObservableProperty] private bool _wallpaperVisible;
    [ObservableProperty] private bool _wallpaperSectionVisible;

    [ObservableProperty] private bool _fontUiVisible;
    [ObservableProperty] private bool _fontChatVisible;
    [ObservableProperty] private bool _fontThoughtVisible;
    [ObservableProperty] private bool _fontInputVisible;
    [ObservableProperty] private bool _fontChromeVisible;
    [ObservableProperty] private bool _fontMonoVisible;
    [ObservableProperty] private bool _fontSectionVisible;

    [ObservableProperty] private bool _terminalFontVisible;
    [ObservableProperty] private bool _terminalFontSizeVisible;
    [ObservableProperty] private bool _terminalLineHeightVisible;
    [ObservableProperty] private bool _terminalMinContrastVisible;
    [ObservableProperty] private bool _terminalCloseConfirmVisible;
    [ObservableProperty] private bool _terminalCursorStyleVisible;
    [ObservableProperty] private bool _terminalCursorBlinkVisible;
    [ObservableProperty] private bool _terminalRightClickVisible;
    [ObservableProperty] private bool _terminalBellVisible;
    [ObservableProperty] private bool _terminalIgnoreBracketedVisible;
    [ObservableProperty] private bool _terminalPasteWarningVisible;
    [ObservableProperty] private bool _terminalWorkspaceTrustVisible;
    [ObservableProperty] private bool _terminalProfileVisible;
    [ObservableProperty] private bool _terminalSectionVisible;

    [ObservableProperty] private bool _themeSectionVisible;
    [ObservableProperty] private bool _diagnosticsSectionVisible;
    [ObservableProperty] private bool _noMatches;

    public SettingsFilterState() => Apply("");

    public void Apply(string? filter)
    {
        var query = (filter ?? "").Trim();
        bool M(params string[] terms) =>
            query.Length == 0 || terms.Any(term => term.Contains(query, StringComparison.OrdinalIgnoreCase));

        const string run = "运行开关";
        ApprovalVisible = M(run, "批准档位", "批准模式", "每次询问", "自动批准", "approvalMode", "--always-approve");
        WriteGuardVisible = M(run, "写守卫", "拒绝过期写入", "writeGuard", "stale-write");
        MotionVisible = M(run, "界面动效", "动效", "动画", "MotionPolicy");
        AutoContinueVisible = M(run, "自动继续", "auto-continue", "maxConsecutive", "prompt");
        PrimaryCreateLockVisible = M(run, "禁止主会话新建并行会话", "主会话新建", "禁止主会话", "primary 创建锁", "workers.primaryCreateLock");
        TerminalSnapshotVisible = M(run, "agent 读终端", "读取当前终端", "terminal.snapshot", "terminal_snapshot");
        ComputerUseVisible = M(run, "计算机操作", "Computer Use", "computerUse.enabled", "重新检测", "cua-mcp");
        ComputerUseConsentVisible = M(run, "计算机操作授权方式", "CUA 授权", "整场授权", "每次询问", "computerUse.consent");
        ShellIntegrationVisible = M(run, "终端命令历史", "命令历史", "terminal.history", "OSC 133");
        AgentConfigVisible = M(run, "Agent 配置", "agents.json", "自定义 agent", "编辑");
        RunDocsVisible = M(run, "说明", "重启当前会话", "计算机操作", "读取当前终端", "终端命令历史");
        RunSectionVisible = ApprovalVisible || WriteGuardVisible || MotionVisible || AutoContinueVisible
                            || PrimaryCreateLockVisible || TerminalSnapshotVisible || ComputerUseVisible
                            || ComputerUseConsentVisible || ShellIntegrationVisible || AgentConfigVisible
                            || RunDocsVisible;

        AuthSectionVisible = M("登录 / 鉴权", "登录", "鉴权", "authenticate", "authMethods", "凭据");

        WallpaperVisible = M("背景图权重", "背景图", "壁纸", "theme.imageWeight");
        WallpaperSectionVisible = WallpaperVisible;

        const string fonts = "字体";
        FontUiVisible = M(fonts, "全局字体", "fontFamily");
        FontChatVisible = M(fonts, "会话正文", "chatFontSize");
        FontThoughtVisible = M(fonts, "思考内容", "thoughtFontSize");
        FontInputVisible = M(fonts, "输入框", "inputFontSize");
        FontChromeVisible = M(fonts, "界面与列表", "chromeFontSize");
        FontMonoVisible = M(fonts, "代码与终端", "monoFontSize");
        FontSectionVisible = FontUiVisible || FontChatVisible || FontThoughtVisible || FontInputVisible
                             || FontChromeVisible || FontMonoVisible;

        const string terminal = "终端外观";
        TerminalFontVisible = M(terminal, "字体族", "terminal.fontFamily");
        TerminalFontSizeVisible = M(terminal, "字号", "terminal.fontSize");
        TerminalLineHeightVisible = M(terminal, "行高", "terminal.lineHeight");
        TerminalMinContrastVisible = M(terminal, "最小对比度", "terminal.minContrast");
        TerminalCloseConfirmVisible = M(terminal, "关闭确认", "关闭仍在运行的终端页签", "terminal.closeConfirm");
        TerminalCursorStyleVisible = M(terminal, "光标样式", "terminal.cursorStyle");
        TerminalCursorBlinkVisible = M(terminal, "光标闪烁", "闪烁", "terminal.cursorBlink");
        TerminalRightClickVisible = M(terminal, "右键行为", "terminal.rightClickBehavior");
        TerminalBellVisible = M(terminal, "bell", "响铃", "terminal.bellDuration");
        TerminalIgnoreBracketedVisible = M(terminal, "忽略 shell 的 bracketed paste 请求",
            "bracketed paste", "terminal.ignoreBracketedPasteMode");
        TerminalPasteWarningVisible = M(terminal, "多行粘贴先确认", "粘贴确认", "terminal.pasteWarning");
        TerminalWorkspaceTrustVisible = M(terminal, "工作区信任", "信任此工作区", "trustedWorkspaces");
        TerminalProfileVisible = M(terminal, "profile", "终端配置摘要", "默认配置");
        TerminalSectionVisible = TerminalFontVisible || TerminalFontSizeVisible || TerminalLineHeightVisible
                                 || TerminalMinContrastVisible || TerminalCloseConfirmVisible
                                 || TerminalCursorStyleVisible || TerminalCursorBlinkVisible
                                 || TerminalRightClickVisible || TerminalBellVisible
                                 || TerminalIgnoreBracketedVisible || TerminalPasteWarningVisible
                                 || TerminalWorkspaceTrustVisible || TerminalProfileVisible;

        ThemeSectionVisible = M("主题包", "主题", "theme.uiTheme", "ThemePacks");
        DiagnosticsSectionVisible = M("诊断", "配置键", "事实表", "diagnostics", "SettingsFacts", "agents.json");

        NoMatches = !(RunSectionVisible || AuthSectionVisible || WallpaperSectionVisible || FontSectionVisible
                      || TerminalSectionVisible || ThemeSectionVisible || DiagnosticsSectionVisible);
        OnPropertyChanged(nameof(NoMatches));
    }
}

/// <summary>X-03：设置面板的过滤 / 折叠 / 保存提示状态。</summary>
public partial class MainWindowViewModel
{
    public SettingsFilterState SettingsVisibility { get; } = new();

    internal UiWorkScheduler WorkScheduler => _workScheduler;

    [ObservableProperty] private string _settingsFilter = "";

    partial void OnSettingsFilterChanged(string value) => SettingsVisibility.Apply(value);

    /// <summary>运行开关的长段技术说明（默认折叠）。</summary>
    [ObservableProperty] private bool _runDocsExpanded;

    /// <summary>诊断节（配置键与事实表）默认折叠；展开时才开启按来源的 UI 长帧归因。</summary>
    [ObservableProperty] private bool _diagnosticsExpanded;

    partial void OnDiagnosticsExpandedChanged(bool value)
    {
        _workScheduler.SourceAttributionEnabled = value;
        if (value) RefreshSettingsFacts();
    }

    /// <summary>X-15 残留：设置面板打开 / 关闭时诊断节处于折叠态，归因必须保持关闭（即使启动开关曾打开）。</summary>
    private void ResetDiagnosticsGate() => _workScheduler.SourceAttributionEnabled = false;

    /// <summary>终端外观有未写回 coax-terminal.json 的改动（含 5 个预览 CheckBox）。</summary>
    [ObservableProperty] private bool _terminalDirty;

    public string TerminalSaveHint => TerminalDirty
        ? "未保存 · 点「应用终端设置并写回 coax-terminal.json」"
        : "已保存到 coax-terminal.json";

    partial void OnTerminalDirtyChanged(bool value) => OnPropertyChanged(nameof(TerminalSaveHint));

    private void MarkTerminalDirty() => TerminalDirty = true;

    /// <summary>X-03：按当前值与磁盘 coax-terminal.json 的差异刷新保存提示（打开设置面板时与重置后）。</summary>
    private void RefreshTerminalDirty() => TerminalDirty = TerminalSettings.DiffersFromDisk(
        TerminalFontFamily, TerminalFontSize, TerminalLineHeight, TerminalMinContrast, TerminalCloseConfirm,
        TerminalIgnoreBracketedPaste, TerminalPasteWarning, TerminalBellDuration, TerminalRightClickBehavior,
        TerminalCursorStyle, TerminalCursorBlink);
}
