using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    /// <summary>
    /// 输入卡宽度：容器宽减左右留白（16+16），封顶 <see cref="ComposerMaxWidth"/>。
    /// 不用 Stretch + MaxWidth 表达「居中且封顶」——Avalonia 在 Stretch 被 MaxWidth 夹住后靠左排，
    /// 宽栏时卡会贴左；Center 又会把卡缩到内容宽（worker 卡曾因此比栏宽窄 57px）。
    /// 所以宽度由这里按容器实测宽写死，居中交给 HorizontalAlignment=Center。
    /// </summary>
    private void ApplyComposerWidth(double width, double sidebar, double details)
    {
        var chat = Math.Max(0, width - sidebar - details - SplitterWidth);
        ApplyComposerWidthFor(chat);
    }

    /// <summary>
    /// 按中栏宽度写主输入卡（两片玻璃 + 壳）的宽度与紧凑档。
    /// 中栏宽取 <c>ChatHeader</c> 的实测 bounds（见 <see cref="SyncComposerWidthFromLayout"/>），
    /// 布局每次收敛都会重算，拖窗口边框时不会比列慢一拍。
    /// </summary>
    private void ApplyComposerWidthFor(double chat)
    {
        if (!double.IsFinite(chat) || chat <= 0) return;
        var composer = ComposerWidthFor(chat);
        SetCardWidth(this.FindControl<Control>("ComposerGlass"), composer);
        SetCardWidth(this.FindControl<Control>("ComposerShell"), composer);
        // 窄中栏（右栏 720 打开时中栏只剩 436）放不下 MODEL / REASONING EFFORT 两个微标签：
        // 收起标签只留下拉，避免工具条被 ClipToBounds 裁掉右端。
        // 这一句只是首帧初值：量出自然宽以后由 ApplyComposerFit 接手，否则两处写法每帧互相改一次，
        // 标签的显隐会一直触发新的布局轮次。
        if (_vm is { } vm && !_composerFitMeasured) vm.ComposerCompact = composer < CompactComposerBelow;
        ApplyChatColumnWidths(chat, dragging: false);
    }

    /// <summary>
    /// 会话栏内容列：会话流 / 粘性提示 / 变更条共用一条居中列，封顶 <see cref="ChatColumnMaxWidth"/>（dsh 920）。
    /// 输入卡单独封顶 952；右栏打开、中栏不足时这一列等价于铺满。右侧浮动件按同一列的右缘定位。
    /// </summary>
    private void ApplyChatColumnWidths(double chat, bool dragging)
    {
        if (!double.IsFinite(chat) || chat <= 0) return;
        var width = ChatColumnWidthFor(chat);
        // 拖动中与输入卡同样按 24px 量化，两者的中线才不会来回抖。
        if (dragging) width = Math.Round(width / 24) * 24;
        SetCardWidth(TranscriptColumn, width);
        SetCardWidth(StickyPrompt, width);
        SetCardWidth(ChangesGlass, width);
        SetCardWidth(ChangesBar, width);
        // 用户气泡上限吃同一条列宽：窄列铺满、宽列 75% 封顶（规则见 UserBubbleWidthFor）。
        if (_vm is { } vm) vm.UserBubbleMaxWidth = UserBubbleWidthFor(width);

        // 浮动件贴「内容列右缘 - 14」：列外留白补进右外边距（窄栏时留白为 0，就是原来的 14）。
        var right = Math.Max(0, (chat - width) / 2) + 14;
        SetMargin(ChatJumpWrap, top: 0, bottom: 16, right: right);
        SetMargin(ChatPlanPill, top: 12, bottom: 0, right: right);
        SetMargin(ChatGoalPanel, top: 46, bottom: 0, right: right);
    }

    /// <summary>只改外边距，值没变就不写（否则每次布局收敛都会自己再触发一轮）。</summary>
    private static void SetMargin(Control? target, double top, double bottom, double right)
    {
        if (target is null) return;
        var margin = new Thickness(0, top, right, bottom);
        if (target.Margin.Equals(margin)) return;
        target.Margin = margin;
    }

    private static double ComposerWidthFor(double available) =>
        Math.Min(ComposerMaxWidth, Math.Max(0, available - ComposerSideInset));

    private static double ChatColumnWidthFor(double available) =>
        Math.Min(ChatColumnMaxWidth, Math.Max(0, available - ComposerSideInset));

    /// <summary>
    /// 用户气泡的最大宽度 = <c>min(列宽, max(618, 0.75 × 列宽))</c>。
    /// 618 是 ZCode 的用户气泡上限（max-w-xl = 36rem），0.75 是本轮确认的宽窗口比例；
    /// 列宽 ≤ 618 时气泡铺满整列，列宽 618–824 固定 618，再宽按 75% 随列宽增长（交点 824 = 618 / 0.75）。
    /// </summary>
    internal static double UserBubbleWidthFor(double column)
    {
        if (!double.IsFinite(column) || column <= 0) return 618;
        return Math.Min(column, Math.Max(618, column * 0.75));
    }

    /// <summary>写宽度；初值是 NaN（未设过），所以非有限值必须先归到「要写」这一支。</summary>
    private static bool SetCardWidth(Control? target, double width)
    {
        if (target is null) return false;
        if (double.IsFinite(target.Width) && Math.Abs(target.Width - width) <= 0.5) return false;
        target.Width = width;
        return true;
    }

    /// <summary>主输入卡里各组件的自然宽（折进抽屉后量到 0，用上一次可见时的值）。</summary>
    private readonly Dictionary<string, double> _composerFitWidths = new(StringComparer.Ordinal);

    /// <summary>已量到自然宽并给出过结论：此后紧凑档由 <see cref="ApplyComposerFit"/> 独占写入。</summary>
    private bool _composerFitMeasured;

    private double ComposerFitWidth(Control? control, string key)
    {
        if (control is null) return 0;
        if (control.Bounds.Width > 0) _composerFitWidths[key] = control.Bounds.Width;
        return _composerFitWidths.TryGetValue(key, out var width) ? width : 0;
    }

    /// <summary>
    /// 主输入卡的选择器退让，与 <see cref="ApplyWorkerComposerFit"/> 逐级同构（这台卡没有 MODE 组）：
    /// 全带标签 → 去标签 → 折 REASONING EFFORT → 折 MODEL。折起来的组进卡片内的「更多」抽屉，
    /// 不让 ComboBox 模板的固定开销把内容列压成 0（只剩一个箭头）。
    /// </summary>
    private void ApplyComposerFit()
    {
        ComposerFits++;
        if (_vm is not { } vm) return;
        var shell = this.FindControl<Border>("ComposerShell");
        var pickers = this.FindControl<Grid>("ComposerPickers");
        var right = this.FindControl<Control>("ComposerToolbarRight");
        if (shell is null || pickers is null || right is null) return;
        if (shell.Bounds.Width <= 0) return;

        var model = ComposerFitWidth(this.FindControl<ComboBox>("ComposerModelSelect"), "model");
        var effort = ComposerFitWidth(this.FindControl<ComboBox>("ComposerEffortSelect"), "effort");
        var modelLabel = ComposerFitWidth(this.FindControl<TextBlock>("ComposerModelLabel"), "modelLabel");
        var effortLabel = ComposerFitWidth(this.FindControl<TextBlock>("ComposerEffortLabel"), "effortLabel");
        // 首帧还没量出下拉的自然宽：这一轮不下结论，保留上一轮的折叠结论，等下一次 LayoutUpdated。
        if (model <= 0 || pickers.Bounds.Width <= 0) return;
        if (vm.HasReasoningEffort && effort <= 0) return;

        // 可用宽 = 选择器栅格自己的实测宽：它坐在工具条 `*,Auto` 的星号列里，
        // 已经扣掉 Border 的左右内边距、左簇的附件键与右簇（donut + 送审 + 停止⇄发送）。
        var avail = pickers.Bounds.Width;
        const double gap = 8;      // 组与组之间（nx `.toolbar-pickers{gap:8px}`）
        const double labelGap = 6; // 组内 label 与下拉之间
        const double moreWidth = 34; // 图标 14 + 间距 3 + 计数角标 + 右侧留白（见 configMoreBtn 样式）

        double Need(bool labels, bool modelInline, bool effortInline)
        {
            var width = 0.0;
            var count = 0;
            if (modelInline)
            {
                width += model + (labels ? labelGap + modelLabel : 0);
                count++;
            }
            if (vm.HasReasoningEffort && effortInline)
            {
                width += effort + (labels ? labelGap + effortLabel : 0);
                count++;
            }
            if (!modelInline || (vm.HasReasoningEffort && !effortInline))
            {
                width += moreWidth;
                count++;
            }
            return width + gap * Math.Max(0, count - 1);
        }

        var compact = false;
        var modelInline = true;
        var effortInline = true;
        if (Need(true, true, true) > avail)
        {
            compact = true;
            if (Need(false, true, true) > avail)
            {
                effortInline = false;
                if (Need(false, true, false) > avail) modelInline = false;
            }
        }

        if (vm.ComposerCompact != compact) vm.ComposerCompact = compact;
        if (vm.ComposerModelInline != modelInline) vm.ComposerModelInline = modelInline;
        if (vm.ComposerEffortInline != effortInline) vm.ComposerEffortInline = effortInline;
        _composerFitMeasured = true;
        // 没有折起来的组就收起抽屉：卡宽变了以后旧抽屉不该悬在输入区上。
        if (!vm.HasComposerFoldedConfig && vm.ComposerConfigDrawerOpen) vm.ComposerConfigDrawerOpen = false;
    }

    /// <summary>
    /// 布局收敛后按容器实测宽校正两张输入卡：窗口拖边 / 中缝拖动 / 右栏开合都会改容器宽，
    /// 只在 SizeChanged 里算会落到旧列宽上（卡比栏慢一拍）。写入前比对，稳定后不再触发新布局。
    /// </summary>
    private void SyncComposerWidthFromLayout(bool dragging = false)
    {
        if (this.FindControl<Border>("ChatHeader") is { } header)
        {
            var width = ComposerWidthFor(header.Bounds.Width);
            // 拖动中按 24px 量化：每帧精确跟随会让输入卡的宽度写入再触发一轮整窗重排。
            if (dragging) width = Math.Round(width / 24) * 24;
            SetCardWidth(this.FindControl<Control>("ComposerGlass"), width);
            SetCardWidth(this.FindControl<Control>("ComposerShell"), width);
            // 内容列与输入卡同宽同量化：两者左边线在宽栏时对齐。
            ApplyChatColumnWidths(header.Bounds.Width, dragging);
            // 主输入卡的选择器退让跟着中栏实测宽走（右栏关着也要算，所以放在下面的 details 早退之前）。
            // 拖动期间不重算：折叠结论会换模板，松手时由 CommitDetailsWidthFromLayout 补一次。
            if (!dragging) ApplyComposerFit();
        }

        // worker 卡在右栏模板里（名字不在窗口 namescope，只能走可视树）：容器是 worker 视图根栅格。
        if (_vm is not { DetailsOpen: true }) return;
        if (_workerView is null || TopLevel.GetTopLevel(_workerView) is null) ResolveWorkerComposerControls();
        if (_workerView is { } view && view.Bounds.Width > 0)
        {
            var width = ComposerWidthFor(view.Bounds.Width);
            if (dragging) width = Math.Round(width / 24) * 24;
            SetCardWidth(_workerGlass, width);
            SetCardWidth(_workerShell, width);
        }
    }

    /// <summary>worker 输入卡里各组件的自然宽（折进浮层后量到 0，用上一次可见时的值）。</summary>
    private readonly Dictionary<string, double> _workerFitWidths = new(StringComparer.Ordinal);

    /// <summary>上一次宽度适配的结论，供 <c>47-probe.txt</c> 打印。</summary>
    private string _workerFitProbe = "<unmeasured>";

    private Border? _workerShell;
    private BackdropGlass? _workerGlass;
    private Grid? _workerView;
    private Control? _workerRight;
    private ComboBox? _workerModeSelect;
    private ComboBox? _workerModelSelect;
    private ComboBox? _workerEffortSelect;
    private TextBlock? _workerModeLabel;
    private TextBlock? _workerModelLabel;
    private TextBlock? _workerEffortLabel;

    /// <summary>
    /// 这几个控件都在 worker 页签的模板里，`FindControl` 从窗口名下找不到，只能走可视树；
    /// 找到后缓存，避免每帧 LayoutUpdated 都遍历一遍整棵可视树。
    /// </summary>
    private void ResolveWorkerComposerControls()
    {
        _workerShell = FindNamed<Border>("WorkerComposerShell");
        _workerGlass = FindNamed<BackdropGlass>("WorkerComposerGlass");
        _workerView = FindNamed<Grid>("WorkerView");
        _workerRight = FindNamed<Control>("WorkerComposerRight");
        _workerModeSelect = FindNamed<ComboBox>("WorkerModeSelect");
        _workerModelSelect = FindNamed<ComboBox>("WorkerModelSelect");
        _workerEffortSelect = FindNamed<ComboBox>("WorkerEffortSelect");
        _workerModeLabel = FindNamed<TextBlock>("WorkerModeLabel");
        _workerModelLabel = FindNamed<TextBlock>("WorkerModelLabel");
        _workerEffortLabel = FindNamed<TextBlock>("WorkerEffortLabel");
    }

    private double WorkerFitWidth(Control? control, string key)
    {
        if (control is null) return 0;
        // 折进浮层的组不在可视树里量出 0 宽，这里保留它上一次可见时的自然宽。
        if (control.Bounds.Width > 0) _workerFitWidths[key] = control.Bounds.Width;
        return _workerFitWidths.TryGetValue(key, out var width) ? width : 0;
    }

    /// <summary>
    /// worker 输入卡的宽度适配：nx `.toolbar-pickers` 放不下的组进 `config-more-btn` 浮层
    /// （`.config-drawer`），不会把半个下拉留在卡片边上。按自然宽逐级退让：
    /// 全带标签 → 去标签 → 折 THINKING → 折 MODEL。
    /// </summary>
    private void ApplyWorkerComposerFit()
    {
        WorkerComposerFits++;
        if (_vm is not { } vm) return;
        // 页签切换会重建这块模板：缓存的引用脱离可视树时重新解析。
        if (_workerShell is null || TopLevel.GetTopLevel(_workerShell) is null) ResolveWorkerComposerControls();
        if (_workerShell is not { } shell || _workerRight is not { } right) return;
        if (shell.Bounds.Width <= 0) return;

        var mode = WorkerFitWidth(_workerModeSelect, "mode");
        var model = WorkerFitWidth(_workerModelSelect, "model");
        var effort = WorkerFitWidth(_workerEffortSelect, "effort");
        var modeLabel = WorkerFitWidth(_workerModeLabel, "modeLabel");
        var modelLabel = WorkerFitWidth(_workerModelLabel, "modelLabel");
        var effortLabel = WorkerFitWidth(_workerEffortLabel, "effortLabel");
        // 首帧还没量出下拉的自然宽：这一轮不下结论，等下一次 LayoutUpdated。
        if (mode <= 0 || right.Bounds.Width <= 0)
        {
            _workerFitProbe = "pending";
            return;
        }

        // 工具条 Border 左右内边距各 10（`composerToolbar`）；右簇（donut + 停止 + 发送）按内容取宽。
        var avail = shell.Bounds.Width - 20 - right.Bounds.Width;
        const double gap = 8;      // nx `.toolbar-pickers{gap:8px}`
        const double labelGap = 6; // nx 组内 label 与下拉之间 6
        const double moreWidth = 34; // 图标 14 + 间距 3 + 计数角标 + 右侧留白（见 configMoreBtn 样式）

        double Need(bool labels, bool modelInline, bool effortInline)
        {
            var width = 0.0;
            var count = 0;
            if (vm.HasWorkerModes)
            {
                width += mode + (labels ? labelGap + modeLabel : 0);
                count++;
            }
            if (vm.HasWorkerModels && modelInline)
            {
                width += model + (labels ? labelGap + modelLabel : 0);
                count++;
            }
            if (vm.HasWorkerEffort && effortInline)
            {
                width += effort + (labels ? labelGap + effortLabel : 0);
                count++;
            }
            if ((vm.HasWorkerModels && !modelInline) || (vm.HasWorkerEffort && !effortInline))
            {
                width += moreWidth;
                count++;
            }
            return width + gap * Math.Max(0, count - 1);
        }

        var compact = false;
        var modelInline = true;
        var effortInline = true;
        if (Need(true, true, true) > avail)
        {
            compact = true;
            if (Need(false, true, true) > avail)
            {
                effortInline = false;
                if (Need(false, true, false) > avail) modelInline = false;
            }
        }

        if (vm.WorkerToolbarCompact != compact) vm.WorkerToolbarCompact = compact;
        if (vm.WorkerModelInline != modelInline) vm.WorkerModelInline = modelInline;
        if (vm.WorkerEffortInline != effortInline) vm.WorkerEffortInline = effortInline;
        // 没有折起来的组就收起抽屉：卡宽变了以后旧抽屉不该悬在输入区上。
        if (!vm.HasWorkerFoldedConfig && vm.WorkerConfigDrawerOpen) vm.WorkerConfigDrawerOpen = false;

        _workerFitProbe = $"avail={avail:0.#} compact={compact} modelInline={modelInline} " +
            $"effortInline={effortInline} folded={vm.WorkerFoldedConfigCount} " +
            $"modeW={mode:0.#} modelW={model:0.#} effortW={effort:0.#} " +
            $"labels={modeLabel:0.#}/{modelLabel:0.#}/{effortLabel:0.#}";
    }

    /// <summary>
    /// details 上限：扣掉中栏保底 <see cref="CenterMin"/> 后的余量。默认 720 只是「双击回位」的宽度，
    /// 不是硬上限：以前这里封顶 720，而拖动时列上并无上限，于是向右拉窄正常、向左加宽会在松手瞬间
    /// 被 clamp 拨回 720（用户看到的「松手弹回」）。上限与拖动约束必须同源。
    /// </summary>
    private static double DetailsMaxFor(double width, double sidebar) =>
        Math.Max(DetailsMin, width - sidebar - CenterMin - SplitterWidth);

    /// <summary>
    /// 把 sidebar / chat / details 的宽度写进列栅格（AppShell，唯一持有列定义的那个 Grid）。
    /// 上下限全部在这里按窗口宽度求值（XAML 不再存第二份），收缩链：details 先压到
    /// <see cref="DetailsMin"/> → 仍不够就整列关闭（宽度 0，子树保持挂载、偏好保留）→
    /// 最后才让 center 吸收；sidebar 不因缩窗变窄，窄窗（&lt;1024）走 56 的 rail，
    /// 手动展开后按用户宽度显示，不再被自动折叠覆盖。
    /// </summary>
    private void ApplyLayoutColumns()
    {
        if (_vm is null) return;
        var width = ClientSize.Width > 0 ? ClientSize.Width : Width;
        if (!double.IsFinite(width) || width <= 0) width = 1440;
        ApplyLayoutColumns(new LayoutDemand(width, _vm.SidebarCollapsed, _vm.DetailsOpen, _vm.DetailsMaximized,
            _vm.MainPanelActive));
    }

    /// <summary>列布局的入参：从 VM 取（稳态）或从 <see cref="LayoutStore"/> 取（Show 之前）。</summary>
    private readonly record struct LayoutDemand(
        double Width, bool SidebarCollapsed, bool DetailsOpen, bool DetailsMaximized, bool MainPanelActive);

    /// <summary>
    /// S0：窗口创建 / Show 之前按布局清单写一次列宽（此时还没有 VM）。VM 接管后走
    /// <see cref="ApplyLayoutColumns()"/>，入参来自同一份 <see cref="LayoutStore"/>，两次写入同值。
    /// </summary>
    private void PreapplyLayoutColumns()
    {
        var width = _layout.WindowWidth;
        if (!double.IsFinite(width) || width <= 0) width = 1440;
        ApplyLayoutColumns(new LayoutDemand(width, _layout.SidebarCollapsed, _layout.DetailsOpen, false, false));
    }

    private void ApplyLayoutColumns(LayoutDemand demand)
    {
        var width = demand.Width;
        // A2：列宽解算是纯函数（Services/LayoutMath），这里只处理副作用。
        var resolved = Services.LayoutMath.Resolve(width, _sidebarWidth, _detailsWidth, demand.SidebarCollapsed,
            demand.DetailsOpen, demand.DetailsMaximized, _narrowExpanded, demand.MainPanelActive);
        var narrow = resolved.Narrow;
        if (!narrow) _narrowExpanded = false;
        // 窄窗手动展开 = 覆盖层：列宽仍是 56，侧栏 280 盖在中栏上（L5）。
        var overlay = resolved.Overlay;
        // rail 与内容区的切换跟实际生效的折叠态走：窄窗自动收起时用户偏好仍是展开的，
        // 只绑 SidebarCollapsed 会让 56px 列里继续排着完整侧栏内容（宽内容被裁）。
        if (_vm is { } railVm) railVm.SidebarRailShown = resolved.Collapsed;

        // 用户偏好值 → 当前窗口可显示的侧栏宽；折叠态固定 rail。
        var sidebarPref = resolved.SidebarPreference;
        var sidebar = resolved.SidebarColumn;

        var detailsMax = resolved.DetailsMax;
        var details = resolved.DetailsColumn;
        // PF4：入参没变的重复调用直接收敛，不再整树重写列宽 / 重新同步面板。
        var demandKey = new LayoutSignature(width, sidebar, details, detailsMax, resolved.Maximized,
            overlay, sidebarPref, resolved.Collapsed, resolved.Narrow, _narrowExpanded, demand.MainPanelActive);
        if (_appliedLayoutSignature is { } applied && applied == demandKey && _appliedWindowWidth > 0)
            return;
        LayoutApplies++;
        _appliedLayoutSignature = demandKey;
        if (_appliedWindowWidth <= 0)
        {
            StartTrace.Mark($"layout.first win={width:0.#} sidebar={sidebar:0.#} details={details:0.#} " +
                            $"stored={_layout.SidebarWidth:0.#}/{_layout.DetailsWidth:0.#} open={_layout.DetailsOpen} " +
                            $"appliedBeforeVisible={!this.FindControl<Grid>("AppShell")!.IsEffectivelyVisible}");
        }

        // 右栏最大化：details 吃掉 center 的宽度，center 列压到 0（页签条仍在，可点回）。
        if (resolved.Maximized)
        {
            _effectiveDetailsWidth = Math.Max(DetailsMin, width - sidebar - SplitterWidth);
            if (this.FindControl<Grid>("AppShell") is { } maximizedGrid &&
                maximizedGrid.ColumnDefinitions.Count >= 4)
            {
                var maxCols = maximizedGrid.ColumnDefinitions;
                maxCols[0].Width = new GridLength(sidebar);
                maxCols[0].MinWidth = 0;
                maxCols[0].MaxWidth = double.PositiveInfinity;
                maxCols[1].Width = new GridLength(0);
                maxCols[1].MinWidth = 0;
                maxCols[2].Width = new GridLength(0);
                maxCols[3].Width = new GridLength(1, GridUnitType.Star);
                maxCols[3].MinWidth = 0;
                maxCols[3].MaxWidth = double.PositiveInfinity;
                // D2：最大化也让右栏面板在本帧拿到新宽度（终端 / 文件面板按像素测量）。
                SyncFittedPanes(maximizedGrid);
            }
                ApplySidebarOverlay(false, sidebarPref);
            // 最大化时检查器拿到整窗宽度，导航回到用户偏好的形态（自动收起只服务窄右栏）。
            if (_vm is { WorkbenchNavAutoCollapsed: true } maxVm) maxVm.WorkbenchNavAutoCollapsed = false;
            SetLayoutHint(false, "");
            return;
        }

        _effectiveDetailsWidth = details;
        ApplyComposerWidth(width, sidebar, details);

        // 列几何只写在持有中缝的 AppShell 上：RootShell 不再复制一份列定义（否则拖动后两份失步）。
        if (this.FindControl<Grid>("AppShell") is { } shell && shell.ColumnDefinitions.Count >= 4)
        {
            var cols = shell.ColumnDefinitions;
            cols[0].Width = new GridLength(sidebar);
            cols[0].MinWidth = 0;
            cols[0].MaxWidth = double.PositiveInfinity;
            cols[1].Width = new GridLength(1, GridUnitType.Star);
            // 软下限：硬 MinWidth 在缩窗时会把整列顶出窗口；下限由上面的收缩链负责。
            cols[1].MinWidth = 0;
            // 从最大化还原时把中缝列恢复成 4px，否则拖动柄会留在 0 宽；
            // 顶层页占主区时整列（视觉线 + 拖动热区）一起释放，中栏吃满剩余宽度。
            cols[2].Width = new GridLength(demand.MainPanelActive ? 0 : SplitterWidth);
            // details 列硬下限为 0：拖动中允许越过折叠阈值，收起与否由释放事件决定。
            cols[3].Width = new GridLength(details);
            cols[3].MinWidth = 0;
            // 上限与 CommitDetailsWidthFromLayout 的 clamp 同源：GridSplitter 拖到这里就停住，
            // 不会先越过上限、松手再被拨回（「松手弹回」的另一半原因）。
            cols[3].MaxWidth = detailsMax;
        }

        ApplySidebarOverlay(overlay, sidebarPref);
        ApplyFilesTreeWidth(details);

        // D2：列宽落盘后同帧跑布局 —— 右栏终端 / 文件面板按新宽度完成 measure + resize，
        // 下一帧不会先画旧尺寸（拖动中缝时每帧一条 PointerMoved，同步一次）。
        if (this.FindControl<Grid>("AppShell") is { } fittedShell) SyncFittedPanes(fittedShell);

        // 右栏窄于 640 时工作台导航让位：248 的固定导航会把检查器挤到不到 200 宽，
        // 头部、会话胶囊、worker 输入卡都被剪。只写自动位，用户自己的收起偏好原样保留。
        // 用户从窄轨主动点开过一次就暂停自动位，避免「点了没反应」；右栏拉宽到 640 以上再复位。
        if (details >= 640 || details <= 0) _navAutoSuppressed = false;
        if (_vm is { } navVm)
        {
            var navAuto = demand.DetailsOpen && details > 0 && details < 640 && !_navAutoSuppressed;
            if (navVm.WorkbenchNavAutoCollapsed != navAuto) navVm.WorkbenchNavAutoCollapsed = navAuto;
        }

        _appliedDetailsWidth = details;
        _appliedWindowWidth = width;
        TraceLayout($"apply want sidebar={sidebar:0.#} details={details:0.#} max={detailsMax:0.#} " +
                    $"pref={_detailsWidth:0.#} win={width:0.#}");

        // details 整列收起时中缝后面没有可拖的内容，隐藏热区避免「拖了没反应」。
        if (this.FindControl<GridSplitter>("ChatSplitter") is { } chatSplitter)
            chatSplitter.IsVisible = details > 0;

        // 偏好是打开、窗口却放不下时给提示；用户主动关掉的不提示。
        var suppressed = resolved.DetailsSuppressed;
        SetLayoutHint(suppressed,
            suppressed ? "Not enough width; the details pane is collapsed (widen the window or press Ctrl+Alt+B to expand)" : "");
        ApplyDetailsGroupColumns();
    }

    /// <summary>
    /// D1：右栏内部主 / 副组列宽。分屏关闭时副组两列收成 0，主组占满；
    /// 比例来自 <see cref="DetailsTabsViewModel.GroupRatio"/>，拖动条释放时写回。
    /// </summary>
    private void ApplyDetailsGroupColumns()
    {
        if (this.FindControl<Grid>("DetailsGroupsGrid") is not { } grid || grid.ColumnDefinitions.Count < 3)
            return;
        var split = _vm?.Details.GroupSplit == true && _vm.Details.HasSecondaryTabs;
        var ratio = split ? Math.Clamp(_vm!.Details.GroupRatio, 0.2, 0.8) : 0;
        var cols = grid.ColumnDefinitions;
        cols[0].Width = new GridLength(1 - ratio, GridUnitType.Star);
        cols[1].Width = new GridLength(split ? SplitterWidth : 0);
        cols[2].Width = new GridLength(ratio, GridUnitType.Star);
        if (this.FindControl<GridSplitter>("DetailsGroupSplitter") is { } splitter)
            splitter.IsVisible = split;
    }

    /// <summary>D1：组间拖动条释放：按新列宽写回比例并落盘。</summary>
    private void OnDetailsGroupSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_vm is null) return;
        if (this.FindControl<Grid>("DetailsGroupsGrid") is not { } grid || grid.ColumnDefinitions.Count < 3)
            return;
        var secondary = grid.ColumnDefinitions[2].ActualWidth;
        var total = grid.Bounds.Width;
        if (total > 1 && secondary > 0) _vm.Details.SetGroupRatio(secondary / total);
        ApplyDetailsGroupColumns();
        SaveLayout();
        e.Handled = true;
    }

    private void OnDetailsGroupSplitterDoubleTapped(object? sender, TappedEventArgs? e)
    {
        _vm?.Details.SetGroupRatio(0.5);
        ApplyDetailsGroupColumns();
        SaveLayout();
        if (e is not null) e.Handled = true;
    }

    /// <summary>
    /// L4：侧栏折叠 / 展开的 150 ms 过渡。折叠先把内容淡出 + 左移，等过渡结束再换列宽；
    /// 展开先换列宽，再从 -14 px / 0 透明度推回。动效关闭时不跑过渡，直接落终态。
    /// </summary>
    private void InitSidebarMotion()
    {
        if (this.FindControl<DockPanel>("SidebarContent") is not { } content) return;
        var slide = new TranslateTransform();
        _sidebarSlide = slide;
        content.RenderTransform = slide;
        var ease = new CubicEaseOut();
        var duration = TimeSpan.FromMilliseconds(150);
        content.Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = duration, Easing = ease },
        };
        slide.Transitions = new Transitions
        {
            new DoubleTransition { Property = TranslateTransform.XProperty, Duration = duration, Easing = ease },
        };
    }

    private void OnToggleSidebarClick(object? sender, RoutedEventArgs e)
        => UiEventHandler.Fire(ToggleSidebarAnimatedAsync, "window.toggle-sidebar");

    private async Task ToggleSidebarAnimatedAsync()
    {
        if (_vm is null || _sidebarAnimating) return;
        _sidebarAnimating = true;
        var sw = Stopwatch.StartNew();
        try
        {
            var collapse = !_vm.SidebarCollapsed;
            var content = this.FindControl<DockPanel>("SidebarContent");
            var animate = _sidebarSlide is not null && content is not null && MotionPolicy.Enabled;
            if (collapse)
            {
                if (animate && content!.IsEffectivelyVisible)
                {
                    content.Opacity = 0;
                    _sidebarSlide!.X = -14;
                    await Task.Delay(160);
                }
                _vm.SidebarCollapsed = true;
                if (content is not null) content.Opacity = 1;
                if (_sidebarSlide is not null) _sidebarSlide.X = 0;
            }
            else
            {
                _vm.SidebarCollapsed = false;
                if (animate)
                {
                    content!.Opacity = 0;
                    _sidebarSlide!.X = -14;
                    // 让首帧先把 0 / -14 画出去，下一拍再推到终态，过渡才有起点。
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                    content.Opacity = 1;
                    _sidebarSlide.X = 0;
                    await Task.Delay(160);
                }
            }
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("window.toggle-sidebar", ex);
        }
        finally
        {
            _sidebarAnimating = false;
            _lastSidebarAnimMs = sw.Elapsed.TotalMilliseconds;
            StartTrace.Mark($"sidebar.anim {_lastSidebarAnimMs:0}ms collapsed={_vm?.SidebarCollapsed}");
        }
    }

    /// <summary>
    /// 窄轨上的「展开导航」。自动收起时先把自动位按下去（并记住这次是用户主动要的），
    /// 不能走 ToggleWorkbenchNav：那时用户偏好本来就是展开的，翻一下反而成了收起。
    /// </summary>
    private void OnExpandWorkbenchNavClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.WorkbenchNavAutoCollapsed)
        {
            _navAutoSuppressed = true;
            _vm.WorkbenchNavAutoCollapsed = false;
            return;
        }
        _vm.WorkbenchNavCollapsed = false;
    }

    /// <summary>L5：窄窗手动展开的侧栏盖在中栏上；宽窗仍占自己的列。</summary>
    private void ApplySidebarOverlay(bool overlay, double width)
    {
        if (this.FindControl<Border>("SidebarShell") is not { } shell) return;
        if (overlay)
        {
            Grid.SetColumnSpan(shell, 2);
            shell.Width = Math.Max(SidebarMin, width);
            shell.HorizontalAlignment = HorizontalAlignment.Left;
            shell.ZIndex = 20;
        }
        else
        {
            Grid.SetColumnSpan(shell, 1);
            shell.Width = double.NaN;
            shell.HorizontalAlignment = HorizontalAlignment.Stretch;
            shell.ZIndex = 0;
        }
        // 覆盖态换不透光底 + 右缘投影：chrome 玻璃的 82% 半透明会让底下的聊天内容透到侧栏上。
        shell.Classes.Set("overlay", overlay);
        if (this.FindControl<Border>("SidebarScrim") is { } scrim) scrim.IsVisible = overlay;
    }

    private void OnSidebarScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        _narrowExpanded = false;
        ApplyLayoutColumns();
        if (e is not null) e.Handled = true;
    }

    /// <summary>L7：右栏脱离主窗口成独立窗口；关闭该窗口回到第 3 列。</summary>
    private void OnDetachDetailsClick(object? sender, RoutedEventArgs e) => ToggleDetachDetails();

    private void ToggleDetachDetails()
    {
        if (_detailsWindow is not null)
        {
            _detailsWindow.Close();
            return;
        }
        if (_vm is null) return;
        if (this.FindControl<Border>("DetailsFrame") is not { } frame) return;
        if (this.FindControl<Grid>("AppShell") is not { } shell) return;
        if (shell.Children.IndexOf(frame) < 0) return;

        shell.Children.Remove(frame);
        if (this.FindControl<Control>("DetailsWindowButtons") is { } buttons) buttons.IsVisible = false;
        if (this.FindControl<Border>("SidebarScrim") is { } scrim) scrim.IsVisible = false;
        _detailsDetached = true;

        var win = new Window
        {
            Title = "Coax · Details",
            Width = Math.Max(360, _effectiveDetailsWidth > 0 ? _effectiveDetailsWidth : DetailsDefault),
            Height = Math.Max(420, ClientSize.Height - 90),
            DataContext = _vm,
            Content = frame,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = Icon,
        };
        _detailsWindow = win;
        win.Closed += (s, _) =>
        {
            if (s is Window closing) closing.Content = null;
            ReattachDetails(frame);
        };
        win.Show(this);
        StartTrace.Mark($"details.detach width={win.Width:0}");
        ApplyLayoutColumns();
    }

    private void ReattachDetails(Border frame)
    {
        var wasDetached = _detailsDetached;
        _detailsWindow = null;
        _detailsDetached = false;
        if (this.FindControl<Control>("DetailsWindowButtons") is { } buttons) buttons.IsVisible = true;
        if (!_shutdownStarted && frame.Parent is null &&
            this.FindControl<Grid>("AppShell") is { } shell)
        {
            Grid.SetRow(frame, 1);
            Grid.SetColumn(frame, 3);
            shell.Children.Add(frame);
        }
        if (wasDetached) StartTrace.Mark("details.reattach");
        ApplyLayoutColumns();
    }

    /// <summary>右栏页签右键：终端页签可重命名 / 按 profile 新建；批量关闭（L6）。</summary>
    private void OnDetailsTabContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is null || sender is not Control control || control.DataContext is not DetailsTabRow row) return;
        var flyout = new MenuFlyout();
        if (row.IsTerminal && row.TerminalId is { Length: > 0 })
        {
            var rename = new MenuItem { Header = "Rename…" };
            rename.Click += (_, _) => ShowRenameTabFlyout(control, row);
            flyout.Items.Add(rename);
            flyout.Items.Add(new Separator());
        }
        var create = new MenuItem { Header = "New terminal" };
        var profiles = _vm.TerminalProfileChoices;
        if (profiles.Count == 0)
        {
            var plain = new MenuItem { Header = "Default shell" };
            plain.Click += (_, _) => _vm.NewTerminalTabCommand.Execute(null);
            create.Items.Add(plain);
        }
        else
        {
            foreach (var profile in profiles)
            {
                var item = new MenuItem
                {
                    Header = profile.IsDefault ? profile.Name + " (default)" : profile.Name,
                };
                var id = profile.Id;
                item.Click += (_, _) => _vm.NewTerminalTabWithProfileCommand.Execute(id);
                create.Items.Add(item);
            }
        }
        flyout.Items.Add(create);
        if (_vm.HasClosedTerminal)
            flyout.Items.Add(new MenuItem { Header = "Reopen closed terminals", Command = _vm.ReopenClosedTerminalCommand });
        flyout.Items.Add(new Separator());
        flyout.Items.Add(_vm.Hibernating
            ? new MenuItem { Header = "Wake (restore draft)", Command = _vm.WakeFromHibernationCommand }
            : new MenuItem { Header = "Hibernate (free memory)", Command = _vm.HibernateCommand });
        // D1：把页签拆到副组（右栏内左右分屏）；工作台 / 检查器固定在主组。
        if (row.Kind is not DetailsTabKind.Workbench and not DetailsTabKind.Inspector)
        {
            var split = new MenuItem { Header = "Split to the right group", Command = _vm.SplitDetailsTabCommand, CommandParameter = row.Key };
            flyout.Items.Add(split);
            if (_vm.Details.GroupSplit)
                flyout.Items.Add(new MenuItem { Header = "Merge the secondary group back", Command = _vm.MergeDetailsGroupsCommand });
            flyout.Items.Add(new Separator());
        }
        var others = new MenuItem { Header = "Close other tabs", Command = _vm.CloseOtherDetailsTabsCommand, CommandParameter = row.Key };
        var all = new MenuItem { Header = "Close all", Command = _vm.CloseAllDetailsTabsCommand };
        flyout.Items.Add(others);
        flyout.Items.Add(all);
        flyout.ShowAt(control);
        e.Handled = true;
    }

    /// <summary>页签内联重命名：一个小浮层 + Enter / 取消，不新开对话框（R1）。</summary>
    private void ShowRenameTabFlyout(Control anchor, DetailsTabRow row)
    {
        var box = new TextBox { Text = row.Title, Width = 220, PlaceholderText = "Tab name" };
        var ok = new Button { Content = "Rename", Classes = { "miniBtn" } };
        var cancel = new Button { Content = "Cancel", Classes = { "miniBtn" } };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var panel = new StackPanel { Spacing = 6 };
        var flyout = new Flyout { Content = panel };
        panel.Children.Add(new TextBlock { Text = "Terminal tab name", Classes = { "fieldDesc" } });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        panel.Children.Add(new TextBlock { Text = "Color (applies on click)", Classes = { "fieldDesc" } });
        var swatches = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (hex, name) in new[]
                 {
                     ("", "Default"), ("#e06c75", "Red"), ("#e5c07b", "Yellow"), ("#98c379", "Green"),
                     ("#56b6c2", "Cyan"), ("#61afef", "Blue"), ("#c678dd", "Purple"), ("#abb2bf", "Gray"),
                 })
        {
            var swatch = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Background = hex.Length > 0 ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(hex)) : null,
            };
            ToolTip.SetTip(swatch, name);
            var captured = hex;
            swatch.Click += (_, _) =>
            {
                _vm?.SetTerminalTabColor(row.TerminalId, captured);
                flyout.Hide();
            };
            swatches.Children.Add(swatch);
        }
        panel.Children.Add(swatches);

        panel.Children.Add(new TextBlock { Text = "Icon", Classes = { "fieldDesc" } });
        var iconRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var (key, label) in new[]
                 {
                     ("", "Default"), ("IconCode", "Code"), ("IconCommand", "Command"),
                     ("IconBot", "Bot"), ("IconZap", "Zap"), ("IconFolder", "Folder"),
                 })
        {
            var iconButton = new Button { Content = label, Classes = { "miniBtn" } };
            var captured = key;
            iconButton.Click += (_, _) =>
            {
                _vm?.SetTerminalTabIcon(row.TerminalId, captured);
                flyout.Hide();
            };
            iconRow.Children.Add(iconButton);
        }
        panel.Children.Add(iconRow);

        void Apply()
        {
            _vm?.RenameTerminalTab(row.TerminalId, box.Text ?? "");
            flyout.Hide();
        }
        ok.Click += (_, _) => Apply();
        cancel.Click += (_, _) => flyout.Hide();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Apply();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                flyout.Hide();
                e.Handled = true;
            }
        };
        flyout.ShowAt(anchor);
        box.Focus();
        box.SelectAll();
    }

    /// <summary>空态 / 页签面板里的 profile 下拉：按选中的 shell 新建终端（R5）。</summary>
    private void OnNewTerminalMenuClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Control anchor) return;
        var flyout = new MenuFlyout();
        foreach (var profile in _vm.TerminalProfileChoices)
        {
            var item = new MenuItem
            {
                Header = profile.IsDefault ? profile.Name + " (default)" : profile.Name,
            };
            ToolTip.SetTip(item, profile.Path);
            var id = profile.Id;
            item.Click += (_, _) => _vm.NewTerminalTabWithProfileCommand.Execute(id);
            flyout.Items.Add(item);
        }
        if (flyout.Items.Count == 0)
        {
            var plain = new MenuItem { Header = "Default shell" };
            plain.Click += (_, _) => _vm.NewTerminalTabCommand.Execute(null);
            flyout.Items.Add(plain);
        }
        if (_vm.HasClosedTerminal)
        {
            flyout.Items.Add(new Separator());
            flyout.Items.Add(new MenuItem { Header = "Reopen closed terminals", Command = _vm.ReopenClosedTerminalCommand });
        }
        flyout.Items.Add(new Separator());
        flyout.Items.Add(_vm.Hibernating
            ? new MenuItem { Header = "Wake (restore draft)", Command = _vm.WakeFromHibernationCommand }
            : new MenuItem { Header = "Hibernate (free memory)", Command = _vm.HibernateCommand });
        flyout.ShowAt(anchor);
    }

    // ── 页签拖拽排序（R1）：隧道阶段观察，不吞点击；移动超过 10 px 才算拖动。 ──

    private bool _tabDragHooked;
    private string? _dragTabId;
    private Point _dragTabStart;
    private bool _dragTabArmed;

    private void HookDetailsTabDrag()
    {
        if (_tabDragHooked) return;
        if (this.FindControl<ScrollViewer>("DetailsTabScroll") is not { } scroll) return;
        _tabDragHooked = true;
        scroll.AddHandler(PointerPressedEvent, OnDetailsTabDragPressed, RoutingStrategies.Tunnel, true);
        scroll.AddHandler(PointerMovedEvent, OnDetailsTabDragMoved, RoutingStrategies.Tunnel, true);
        scroll.AddHandler(PointerReleasedEvent, OnDetailsTabDragReleased, RoutingStrategies.Tunnel, true);
    }

    private void OnDetailsTabDragPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragTabId = null;
        _dragTabArmed = false;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (FindTabRow(e.Source as Visual) is not { } row || row.TerminalId.Length == 0) return;
        _dragTabId = row.TerminalId;
        _dragTabStart = e.GetPosition(this);
    }

    private void OnDetailsTabDragMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTabId is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ResetTabDrag();
            return;
        }
        var point = e.GetPosition(this);
        if (!_dragTabArmed &&
            Math.Abs(point.X - _dragTabStart.X) + Math.Abs(point.Y - _dragTabStart.Y) < 10) return;
        _dragTabArmed = true;
        Cursor = new Cursor(StandardCursorType.SizeAll);
    }

    private void OnDetailsTabDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        var id = _dragTabId;
        var armed = _dragTabArmed;
        var point = e.GetPosition(this);
        ResetTabDrag();
        if (!armed || id is null) return;
        ReleaseDetailsTabDrag(id, point);
    }

    /// <summary>
    /// D1：拖组释放的落点判定。事件链与探针共用这一条路径——落点在另一组就换组，
    /// 落在自己组的条上就排序；两边都不命中时不做任何事。
    /// </summary>
    private void ReleaseDetailsTabDrag(string id, Point point)
    {
        if (_vm is null) return;
        var fromSecondary = _vm.Details.IsSecondaryTerminal(id);
        var inSecondary = ContainsPoint(FindNamed<Control>("DetailsSecondaryGroup"), point);
        var inPrimary = ContainsPoint(FindNamed<Control>("DetailsContent"), point);
        // D1：单组时把页签拖到本组条右侧 25% 即拆组；拆组后拖回本组则并组。
        if (!_vm.Details.GroupSplit && inPrimary &&
            FindNamed<Control>("DetailsContent") is { } content &&
            content.TranslatePoint(new Point(0, 0), this) is { } origin &&
            point.X > origin.X + content.Bounds.Width * 0.75)
        {
            _vm.SplitDetailsTabCommand.Execute(id);
            return;
        }
        if (inSecondary && !fromSecondary)
        {
            _vm.SplitDetailsTabCommand.Execute(id);
            return;
        }
        if (inPrimary && fromSecondary)
        {
            _vm.Details.MergeSecondaryTab(id);
            return;
        }
        var target = TabIndexAt(point);
        if (target >= 0) _vm.MoveTerminalTab(id, target);
    }

    private bool ContainsPoint(Control? control, Point point)
    {
        if (control is not { IsEffectivelyVisible: true }) return false;
        if (control.TranslatePoint(new Point(0, 0), this) is not { } origin) return false;
        return new Rect(origin, control.Bounds.Size).Contains(point);
    }

    private void ResetTabDrag()
    {
        _dragTabId = null;
        _dragTabArmed = false;
        Cursor = Cursor.Default;
    }

    private void OnDiffSplitLeftPressed(object? sender, PointerPressedEventArgs e) =>
        OnDiffSplitSidePressed(sender, e, left: true);

    private void OnDiffSplitRightPressed(object? sender, PointerPressedEventArgs e) =>
        OnDiffSplitSidePressed(sender, e, left: false);

    /// <summary>并排 diff 左 / 右栏的 gutter 点击：与会话流同一套选区语义（Shift 扩选）。</summary>
    private void OnDiffSplitSidePressed(object? sender, PointerPressedEventArgs e, bool left)
    {
        if (_vm is null) return;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        // 行内的「+」评论钮自己处理点击。
        for (var v = e.Source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Button) return;
        if (sender is not Control { DataContext: DiffSplitRow row }) return;
        _vm.SelectDiffLine(left ? row.Left : row.Right, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    private static DetailsTabRow? FindTabRow(Visual? source)
    {
        for (var v = source; v is not null; v = v.GetVisualParent())
            if (v is Control { DataContext: DetailsTabRow row }) return row;
        return null;
    }

    private int TabIndexAt(Point point)
    {
        if (_vm is null || this.FindControl<ItemsControl>("DetailsTabItems") is not { } items) return -1;
        var tabs = _vm.DetailsTabs;
        for (var i = 0; i < tabs.Count; i++)
        {
            if (items.ContainerFromIndex(i) is not Control container) continue;
            var origin = container.TranslatePoint(new Point(0, 0), this);
            if (origin is null) continue;
            var bounds = new Rect(origin.Value, container.Bounds.Size);
            if (!bounds.Contains(point)) continue;
            if (tabs[i].Kind == DetailsTabKind.Terminal)
            {
                var ordinal = 0;
                for (var j = 0; j < i; j++)
                    if (tabs[j].Kind == DetailsTabKind.Terminal) ordinal++;
                return ordinal;
            }
            return point.X < bounds.Center.X ? 0 : _vm.Terminals.Count - 1;
        }
        return -1;
    }

    /// <summary>
    /// 2026-11-18 r22 backlog 复核：L4 侧栏过渡 / L5 覆盖层 / L6 页签关闭与批量关闭 / L7 detach。
    /// 只跑这一拍，输出 60-*.probe.txt；进一步的工作区 / 会话段在同一入口续写。
    /// </summary>
    private static void WriteProbe(string dir, string name, List<string> lines) =>
        File.WriteAllText(Path.Combine(dir, name), string.Join("\n", lines) + "\n");


    /// <summary>composer 待发送缩略图 → 全窗灯箱（与 Markdown 图片同一条预览路径）。</summary>
    private void OnPendingImageClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ImageAttachment image) return;
        try
        {
            ImageLightbox.Show(TopLevel.GetTopLevel(this), new Avalonia.Media.Imaging.Bitmap(image.FilePath));
        }
        catch (Exception ex)
        {
            _vm?.NoteUi("Image preview failed: " + ex.Message);
        }
    }

    /// <summary>
    /// worker 工具条的「更多配置」：展开 / 收起卡片内的抽屉。
    /// nx 的 `.config-drawer` 是 `position:absolute` 的卡片内浮层，不是系统弹出层。
    /// </summary>
    private void OnWorkerConfigMoreClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is { } vm) vm.WorkerConfigDrawerOpen = !vm.WorkerConfigDrawerOpen;
    }

    /// <summary>主输入卡的「更多」抽屉：组被折进抽屉后由这枚键开合（同 worker 卡）。</summary>
    private void OnComposerConfigMoreClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is { } vm) vm.ComposerConfigDrawerOpen = !vm.ComposerConfigDrawerOpen;
    }

    /// <summary>
    /// nx `.composer-shell:focus-within` 的等价实现：Border 自己不参与焦点，
    /// 用输入框（以及壳内下拉）的焦点事件回读焦点是否还落在壳内，切 `hasFocus` 类。
    /// </summary>
    private void OnComposerFocusChanged(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(UpdateComposerFocus, DispatcherPriority.Input);

    private void UpdateComposerFocus()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        // 两处输入卡是同一个组件（chat / worker）：`:focus-within` 的焦点环必须同时生效。
        // 工作台那一片在 DataTemplate 里，名字不在窗口 namescope，只能按可视树找 ——
        // 顺带把「以后再加一处 composerShell」也覆盖掉。
        foreach (var shell in this.GetVisualDescendants().OfType<Border>())
        {
            if (!shell.Classes.Contains("composerShell")) continue;
            shell.Classes.Set("hasFocus", focused is not null && IsInside(focused, shell));
        }
    }

    private static bool IsInside(Visual node, Visual ancestor)
    {
        for (Visual? v = node; v is not null; v = v.GetVisualParent())
        {
            if (ReferenceEquals(v, ancestor)) return true;
        }
        return false;
    }
}
