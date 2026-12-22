using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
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
    // 拆分卡的两个叶子聚合可见性：DeferredContent 自身 IsVisible 绑它们，
    // 避免整行被过滤隐藏时叶子仍参与测量同步门。
    [ObservableProperty] private bool _fontLeafAVisible;
    [ObservableProperty] private bool _fontLeafBVisible;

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
    [ObservableProperty] private bool _terminalLeafAVisible;
    [ObservableProperty] private bool _terminalLeafBVisible;

    [ObservableProperty] private bool _themeSectionVisible;
    [ObservableProperty] private bool _diagnosticsSectionVisible;
    [ObservableProperty] private bool _noMatches;

    public SettingsFilterState() => Apply("");

    /// <summary>最近一次 Apply 的耗时（ms）与时间戳，仅用于设置打开诊断。</summary>
    internal double LastApplyMs { get; private set; }

    internal long LastApplyTicks { get; private set; }

    public void Apply(string? filter)
    {
        var clock = Stopwatch.StartNew();
        ApplyCore(filter);
        LastApplyMs = clock.Elapsed.TotalMilliseconds;
        LastApplyTicks = Stopwatch.GetTimestamp();
    }

    private void ApplyCore(string? filter)
    {
        var query = (filter ?? "").Trim();
        bool M(params string[] terms) =>
            query.Length == 0 || terms.Any(term => term.Contains(query, StringComparison.OrdinalIgnoreCase));

        const string run = "运行开关";
        var approvalVisible = M(run, "批准档位", "批准模式", "每次询问", "自动批准", "approvalMode", "--always-approve");
        var writeGuardVisible = M(run, "写守卫", "拒绝过期写入", "writeGuard", "stale-write");
        var motionVisible = M(run, "界面动效", "动效", "动画", "MotionPolicy");
        var autoContinueVisible = M(run, "自动继续", "auto-continue", "maxConsecutive", "prompt");
        var primaryCreateLockVisible = M(run, "禁止主会话新建并行会话", "主会话新建", "禁止主会话", "primary 创建锁", "workers.primaryCreateLock");
        var terminalSnapshotVisible = M(run, "agent 读终端", "读取当前终端", "terminal.snapshot", "terminal_snapshot");
        var computerUseVisible = M(run, "计算机操作", "Computer Use", "computerUse.enabled", "重新检测", "cua-mcp");
        var computerUseConsentVisible = M(run, "计算机操作授权方式", "CUA 授权", "整场授权", "每次询问", "computerUse.consent");
        var shellIntegrationVisible = M(run, "终端命令历史", "命令历史", "terminal.history", "OSC 133");
        var agentConfigVisible = M(run, "Agent 配置", "agents.json", "自定义 agent", "编辑");
        var runDocsVisible = M(run, "说明", "重启当前会话", "计算机操作", "读取当前终端", "终端命令历史");
        var runSectionVisible = approvalVisible || writeGuardVisible || motionVisible || autoContinueVisible
                                || primaryCreateLockVisible || terminalSnapshotVisible || computerUseVisible
                                || computerUseConsentVisible || shellIntegrationVisible || agentConfigVisible
                                || runDocsVisible;

        var authSectionVisible = M("登录 / 鉴权", "登录", "鉴权", "authenticate", "authMethods", "凭据");

        var wallpaperVisible = M("背景图权重", "背景图", "壁纸", "theme.imageWeight");
        var wallpaperSectionVisible = wallpaperVisible;

        const string fonts = "字体";
        var fontUiVisible = M(fonts, "全局字体", "fontFamily");
        var fontChatVisible = M(fonts, "会话正文", "chatFontSize");
        var fontThoughtVisible = M(fonts, "思考内容", "thoughtFontSize");
        var fontInputVisible = M(fonts, "输入框", "inputFontSize");
        var fontChromeVisible = M(fonts, "界面与列表", "chromeFontSize");
        var fontMonoVisible = M(fonts, "代码与终端", "monoFontSize");
        var fontSectionVisible = fontUiVisible || fontChatVisible || fontThoughtVisible || fontInputVisible
                                 || fontChromeVisible || fontMonoVisible;
        var fontLeafAVisible = fontUiVisible || fontChatVisible || fontThoughtVisible;
        var fontLeafBVisible = fontInputVisible || fontChromeVisible || fontMonoVisible;

        const string terminal = "终端外观";
        var terminalFontVisible = M(terminal, "字体族", "terminal.fontFamily");
        var terminalFontSizeVisible = M(terminal, "字号", "terminal.fontSize");
        var terminalLineHeightVisible = M(terminal, "行高", "terminal.lineHeight");
        var terminalMinContrastVisible = M(terminal, "最小对比度", "terminal.minContrast");
        var terminalCloseConfirmVisible = M(terminal, "关闭确认", "关闭仍在运行的终端页签", "terminal.closeConfirm");
        var terminalCursorStyleVisible = M(terminal, "光标样式", "terminal.cursorStyle");
        var terminalCursorBlinkVisible = M(terminal, "光标闪烁", "闪烁", "terminal.cursorBlink");
        var terminalRightClickVisible = M(terminal, "右键行为", "terminal.rightClickBehavior");
        var terminalBellVisible = M(terminal, "bell", "响铃", "terminal.bellDuration");
        var terminalIgnoreBracketedVisible = M(terminal, "忽略 shell 的 bracketed paste 请求",
            "bracketed paste", "terminal.ignoreBracketedPasteMode");
        var terminalPasteWarningVisible = M(terminal, "多行粘贴先确认", "粘贴确认", "terminal.pasteWarning");
        var terminalWorkspaceTrustVisible = M(terminal, "工作区信任", "信任此工作区", "trustedWorkspaces");
        var terminalProfileVisible = M(terminal, "profile", "终端配置摘要", "默认配置");
        var terminalSectionVisible = terminalFontVisible || terminalFontSizeVisible || terminalLineHeightVisible
                                     || terminalMinContrastVisible || terminalCloseConfirmVisible
                                     || terminalCursorStyleVisible || terminalCursorBlinkVisible
                                     || terminalRightClickVisible || terminalBellVisible
                                     || terminalIgnoreBracketedVisible || terminalPasteWarningVisible
                                     || terminalWorkspaceTrustVisible || terminalProfileVisible;
        var terminalLeafAVisible = terminalFontVisible || terminalFontSizeVisible || terminalLineHeightVisible;
        var terminalLeafBVisible = terminalMinContrastVisible || terminalCloseConfirmVisible
                                   || terminalCursorStyleVisible || terminalCursorBlinkVisible
                                   || terminalRightClickVisible || terminalBellVisible
                                   || terminalIgnoreBracketedVisible || terminalPasteWarningVisible
                                   || terminalWorkspaceTrustVisible || terminalProfileVisible;

        var themeSectionVisible = M("主题包", "主题", "theme.uiTheme", "ThemePacks");
        var diagnosticsSectionVisible = M("诊断", "配置键", "事实表", "diagnostics", "SettingsFacts", "agents.json");

        var noMatches = !(runSectionVisible || authSectionVisible || wallpaperSectionVisible || fontSectionVisible
                          || terminalSectionVisible || themeSectionVisible || diagnosticsSectionVisible);

        // 逐个比较，只在值变化时赋值；生成的属性 setter 只在变化时触发 OnPropertyChanged。
        if (ApprovalVisible != approvalVisible) ApprovalVisible = approvalVisible;
        if (WriteGuardVisible != writeGuardVisible) WriteGuardVisible = writeGuardVisible;
        if (MotionVisible != motionVisible) MotionVisible = motionVisible;
        if (AutoContinueVisible != autoContinueVisible) AutoContinueVisible = autoContinueVisible;
        if (PrimaryCreateLockVisible != primaryCreateLockVisible) PrimaryCreateLockVisible = primaryCreateLockVisible;
        if (TerminalSnapshotVisible != terminalSnapshotVisible) TerminalSnapshotVisible = terminalSnapshotVisible;
        if (ComputerUseVisible != computerUseVisible) ComputerUseVisible = computerUseVisible;
        if (ComputerUseConsentVisible != computerUseConsentVisible) ComputerUseConsentVisible = computerUseConsentVisible;
        if (ShellIntegrationVisible != shellIntegrationVisible) ShellIntegrationVisible = shellIntegrationVisible;
        if (AgentConfigVisible != agentConfigVisible) AgentConfigVisible = agentConfigVisible;
        if (RunDocsVisible != runDocsVisible) RunDocsVisible = runDocsVisible;
        if (RunSectionVisible != runSectionVisible) RunSectionVisible = runSectionVisible;
        if (AuthSectionVisible != authSectionVisible) AuthSectionVisible = authSectionVisible;
        if (WallpaperVisible != wallpaperVisible) WallpaperVisible = wallpaperVisible;
        if (WallpaperSectionVisible != wallpaperSectionVisible) WallpaperSectionVisible = wallpaperSectionVisible;
        if (FontUiVisible != fontUiVisible) FontUiVisible = fontUiVisible;
        if (FontChatVisible != fontChatVisible) FontChatVisible = fontChatVisible;
        if (FontThoughtVisible != fontThoughtVisible) FontThoughtVisible = fontThoughtVisible;
        if (FontInputVisible != fontInputVisible) FontInputVisible = fontInputVisible;
        if (FontChromeVisible != fontChromeVisible) FontChromeVisible = fontChromeVisible;
        if (FontMonoVisible != fontMonoVisible) FontMonoVisible = fontMonoVisible;
        if (FontSectionVisible != fontSectionVisible) FontSectionVisible = fontSectionVisible;
        if (FontLeafAVisible != fontLeafAVisible) FontLeafAVisible = fontLeafAVisible;
        if (FontLeafBVisible != fontLeafBVisible) FontLeafBVisible = fontLeafBVisible;
        if (TerminalFontVisible != terminalFontVisible) TerminalFontVisible = terminalFontVisible;
        if (TerminalFontSizeVisible != terminalFontSizeVisible) TerminalFontSizeVisible = terminalFontSizeVisible;
        if (TerminalLineHeightVisible != terminalLineHeightVisible) TerminalLineHeightVisible = terminalLineHeightVisible;
        if (TerminalMinContrastVisible != terminalMinContrastVisible) TerminalMinContrastVisible = terminalMinContrastVisible;
        if (TerminalCloseConfirmVisible != terminalCloseConfirmVisible) TerminalCloseConfirmVisible = terminalCloseConfirmVisible;
        if (TerminalCursorStyleVisible != terminalCursorStyleVisible) TerminalCursorStyleVisible = terminalCursorStyleVisible;
        if (TerminalCursorBlinkVisible != terminalCursorBlinkVisible) TerminalCursorBlinkVisible = terminalCursorBlinkVisible;
        if (TerminalRightClickVisible != terminalRightClickVisible) TerminalRightClickVisible = terminalRightClickVisible;
        if (TerminalBellVisible != terminalBellVisible) TerminalBellVisible = terminalBellVisible;
        if (TerminalIgnoreBracketedVisible != terminalIgnoreBracketedVisible) TerminalIgnoreBracketedVisible = terminalIgnoreBracketedVisible;
        if (TerminalPasteWarningVisible != terminalPasteWarningVisible) TerminalPasteWarningVisible = terminalPasteWarningVisible;
        if (TerminalWorkspaceTrustVisible != terminalWorkspaceTrustVisible) TerminalWorkspaceTrustVisible = terminalWorkspaceTrustVisible;
        if (TerminalProfileVisible != terminalProfileVisible) TerminalProfileVisible = terminalProfileVisible;
        if (TerminalSectionVisible != terminalSectionVisible) TerminalSectionVisible = terminalSectionVisible;
        if (TerminalLeafAVisible != terminalLeafAVisible) TerminalLeafAVisible = terminalLeafAVisible;
        if (TerminalLeafBVisible != terminalLeafBVisible) TerminalLeafBVisible = terminalLeafBVisible;
        if (ThemeSectionVisible != themeSectionVisible) ThemeSectionVisible = themeSectionVisible;
        if (DiagnosticsSectionVisible != diagnosticsSectionVisible) DiagnosticsSectionVisible = diagnosticsSectionVisible;
        if (NoMatches != noMatches) NoMatches = noMatches;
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

    /// <summary>终端脏状态版本：后台比较返回时版本 / 脏标记变过就丢弃。</summary>
    private int _terminalDirtyVersion;

    public string TerminalSaveHint => TerminalDirty
        ? "未保存 · 点「应用终端设置并写回 coax-terminal.json」"
        : "已保存到 coax-terminal.json";

    partial void OnTerminalDirtyChanged(bool value) => OnPropertyChanged(nameof(TerminalSaveHint));

    private void MarkTerminalDirty()
    {
        _terminalDirtyVersion++;
        TerminalDirty = true;
    }

    /// <summary>X-03：按当前值与磁盘 coax-terminal.json 的差异刷新保存提示（打开设置面板时与重置后）。</summary>
    private void RefreshTerminalDirty()
    {
        var fontFamily = TerminalFontFamily;
        var fontSize = TerminalFontSize;
        var lineHeight = TerminalLineHeight;
        var minContrast = TerminalMinContrast;
        var closeConfirm = TerminalCloseConfirm;
        var ignoreBracketed = TerminalIgnoreBracketedPaste;
        var pasteWarning = TerminalPasteWarning;
        var bellDuration = TerminalBellDuration;
        var rightClick = TerminalRightClickBehavior;
        var cursorStyle = TerminalCursorStyle;
        var cursorBlink = TerminalCursorBlink;
        var version = ++_terminalDirtyVersion;
        var dirty = TerminalDirty;
        // 读盘比较放线程池；写盘由 TerminalSettings 静态锁串行。
        _ = Task.Run(() =>
        {
            bool differs;
            try
            {
                differs = TerminalSettings.DiffersFromDisk(fontFamily, fontSize, lineHeight, minContrast,
                    closeConfirm, ignoreBracketed, pasteWarning, bellDuration, rightClick, cursorStyle, cursorBlink);
            }
            catch (Exception)
            {
                return;
            }
            try
            {
                _ui.Post(() =>
                {
                    if (!SettingsOpen) return;
                    if (version != _terminalDirtyVersion) return;
                    if (TerminalDirty != dirty) return;
                    TerminalDirty = differs;
                });
            }
            catch (Exception)
            {
                // 调度器已关闭：丢弃这次后台比较结果，避免未观察任务异常。
            }
        });
    }
}
