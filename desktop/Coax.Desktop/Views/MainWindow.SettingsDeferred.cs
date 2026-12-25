using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>设置区延迟卡逐卡挂载计时（build = Realize + 模板构建；layout = 挂载到测量完成）与触发来源。</summary>
internal sealed class SettingsDeferredTiming
{
    private readonly Dictionary<string, (double BuildMs, double LayoutMs, string Source)> _mounts =
        new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    internal double TotalBuildMs { get; private set; }

    internal double TotalLayoutMs { get; private set; }

    internal double TotalMs => TotalBuildMs + TotalLayoutMs;

    internal int Count => _order.Count;

    internal void Record(string key, string source, double buildMs, double layoutMs)
    {
        buildMs = Normalize(buildMs);
        layoutMs = Normalize(layoutMs);
        if (_mounts.TryGetValue(key, out var previous))
        {
            TotalBuildMs -= previous.BuildMs;
            TotalLayoutMs -= previous.LayoutMs;
            _mounts[key] = (buildMs, layoutMs, source);
        }
        else
        {
            _order.Add(key);
            _mounts[key] = (buildMs, layoutMs, source);
        }
        TotalBuildMs += buildMs;
        TotalLayoutMs += layoutMs;
    }

    private static double Normalize(double ms) =>
        double.IsNaN(ms) || double.IsInfinity(ms) || ms < 0 ? 0 : ms;

    internal bool TryGetMs(string key, out double ms)
    {
        if (_mounts.TryGetValue(key, out var entry))
        {
            ms = entry.BuildMs + entry.LayoutMs;
            return true;
        }
        ms = 0;
        return false;
    }

    internal bool TryGetSplit(string key, out double buildMs, out double layoutMs)
    {
        if (_mounts.TryGetValue(key, out var entry))
        {
            buildMs = entry.BuildMs;
            layoutMs = entry.LayoutMs;
            return true;
        }
        buildMs = 0;
        layoutMs = 0;
        return false;
    }

    internal string? SourceOf(string key) => _mounts.TryGetValue(key, out var entry) ? entry.Source : null;

    internal string Format()
    {
        if (_order.Count == 0)
            return "mountMs= totalMountMs=0.0 totalBuildMs=0.0 totalLayoutMs=0.0";
        var parts = new string[_order.Count];
        for (var i = 0; i < _order.Count; i++)
        {
            var key = _order[i];
            var (buildMs, layoutMs, source) = _mounts[key];
            parts[i] = $"{key}:build={Fmt(buildMs)},layout={Fmt(layoutMs)}:{source}";
        }
        return $"mountMs={string.Join(",", parts)} totalMountMs={Fmt(TotalMs)} " +
               $"totalBuildMs={Fmt(TotalBuildMs)} totalLayoutMs={Fmt(TotalLayoutMs)}";
    }

    private static string Fmt(double ms) => ms.ToString("0.0", CultureInfo.InvariantCulture);

    internal void Reset()
    {
        _mounts.Clear();
        _order.Clear();
        TotalBuildMs = 0;
        TotalLayoutMs = 0;
    }
}

/// <summary>设置区 7 张卡的延迟挂载策略（纯函数，单测可直接驱动）。</summary>
internal static class SettingsDeferredPolicy
{
    internal static readonly string[] CardKeys = ["auth", "wallpaper", "font", "terminal", "theme", "diagnostics"];

    /// <summary>卡片映射表：外壳 Name / 标题文本对齐；LeafNames 对应卡内串行 DeferredContent 子块。</summary>
    internal readonly record struct CardSpec(
        string Key, string ShellName, string Title, string[] LeafNames, double EstimatedHeight = 0);

    internal static readonly CardSpec[] CardSpecs =
    [
        new("run", "SettingsCardRun", "Runtime toggles", []),
        new("auth", "SettingsCardAuth", "Sign in / Authenticate", ["SettingsDeferredAuth"], 128),
        new("wallpaper", "SettingsCardWallpaper", "Wallpaper weight", ["SettingsDeferredWallpaper"], 132),
        new("font", "SettingsCardFont", "Fonts", ["SettingsDeferredFontA", "SettingsDeferredFontB"], 312),
        new("terminal", "SettingsCardTerminal", "Terminal appearance",
            ["SettingsDeferredTerminalA", "SettingsDeferredTerminalB"], 430),
        new("theme", "SettingsCardTheme", "Theme pack", ["SettingsDeferredTheme"], 190),
        new("diagnostics", "SettingsCardDiagnostics", "Diagnostics (config keys and runtime state)",
            ["SettingsDeferredDiagnostics"], 46),
    ];

    internal static bool IsSectionVisible(string key, SettingsFilterState visibility) => key switch
    {
        "auth" => visibility.AuthSectionVisible,
        "wallpaper" => visibility.WallpaperSectionVisible,
        "font" => visibility.FontSectionVisible,
        "terminal" => visibility.TerminalSectionVisible,
        "theme" => visibility.ThemeSectionVisible,
        "diagnostics" => visibility.DiagnosticsSectionVisible,
        _ => false,
    };

    /// <summary>过滤生效时命中的可见延迟卡（run 卡立即挂载，不在此列）。</summary>
    internal static List<string> MountKeysForFilter(string? filter, SettingsFilterState visibility)
    {
        var keys = new List<string>();
        if (string.IsNullOrWhiteSpace(filter)) return keys;
        foreach (var key in CardKeys)
            if (IsSectionVisible(key, visibility)) keys.Add(key);
        return keys;
    }

    /// <summary>过滤挂载分拍：首张可同步挂，其余入队按拍挂（已挂卡跳过）。</summary>
    internal static (string? First, List<string> Queued) PlanFilterMounts(
        IReadOnlyList<string> keys, IReadOnlyCollection<string> realizedKeys)
    {
        string? first = null;
        var queued = new List<string>();
        foreach (var key in keys)
        {
            if (realizedKeys.Contains(key)) continue;
            if (first is null) first = key;
            else queued.Add(key);
        }
        return (first, queued);
    }

    /// <summary>诊断展开时强制挂载诊断卡。</summary>
    internal static string? ForcedKey(bool diagnosticsExpanded) => diagnosticsExpanded ? "diagnostics" : null;

    /// <summary>预加载带内取第一张未挂载卡（单帧最多挂 1 张，其余留给下一拍）。</summary>
    internal static string? SelectBandMountKey(
        IReadOnlyList<(string Key, double Top, double Height)> cards, double bandTop, double bandBottom)
    {
        foreach (var card in cards)
            if (card.Top + card.Height >= bandTop && card.Top <= bandBottom) return card.Key;
        return null;
    }

    /// <summary>预加载带候选：内容可见且未挂载（折叠诊断卡 IsVisible=false 时不挂）。</summary>
    internal static bool IsBandCandidate(bool hasContent, bool realized, bool contentVisible) =>
        hasContent && !realized && contentVisible;

    /// <summary>可见但连续该拍数仍量不出高度的叶子兜底收尾，避免同步门永久占用。</summary>
    internal const int LeafAwaitingMeasureLayouts = 3;

    /// <summary>零高度且可见的叶子等真实测量（最多 3 个布局拍）；不可见或已满拍立即收尾。</summary>
    internal static bool LeafAwaitingMeasure(bool effectivelyVisible, double boundsHeight, int layoutPasses = 0) =>
        effectivelyVisible && boundsHeight <= 0 && layoutPasses < LeafAwaitingMeasureLayouts;

    /// <summary>挂载候选：未实现且当前可见；隐藏叶子跳过构建。</summary>
    internal static bool IsMountCandidate(bool realized, bool effectivelyVisible) =>
        !realized && effectivelyVisible;

    /// <summary>是否还有可挂的可见叶子；隐藏叶子不计入，避免过滤待挂队列空转。</summary>
    internal static bool HasVisibleUnrealizedLeaf(IReadOnlyList<(bool Realized, bool Visible)> leaves)
    {
        foreach (var leaf in leaves)
            if (IsMountCandidate(leaf.Realized, leaf.Visible)) return true;
        return false;
    }

    /// <summary>外壳 Name / 标题文本 → 卡片键；匹配失败返回 null（调用方写 trace）。</summary>
    internal static string? ResolveCardKey(string? shellName, string? title)
    {
        if (!string.IsNullOrWhiteSpace(shellName))
            foreach (var spec in CardSpecs)
                if (string.Equals(spec.ShellName, shellName, StringComparison.Ordinal)) return spec.Key;
        if (!string.IsNullOrWhiteSpace(title))
            foreach (var spec in CardSpecs)
                if (string.Equals(spec.Title, title, StringComparison.Ordinal)) return spec.Key;
        return null;
    }

    /// <summary>高度缓存宽度匹配：容忍滚动条出现带来的视口宽度收窄。</summary>
    internal static bool WidthMatchesForCache(double cachedWidth, double width)
    {
        if (double.IsNaN(width) || width <= 0) return false;
        return Math.Abs(cachedWidth - Math.Round(width)) <= 24.0;
    }
}

public partial class MainWindow
{
    private static readonly Dictionary<string, (double Width, double Height)> SettingsDeferredHeightCache = new(StringComparer.Ordinal);

    /// <summary>单帧挂载间隔下限（ms）：上一张完成测量后至少要跨过一帧才允许挂下一张。</summary>
    private const double SettingsDeferredMinMountIntervalMs = 8.0;

    private sealed class SettingsDeferredLeaf
    {
        internal required string Key { get; init; }
        internal required string CardKey { get; init; }
        internal required DeferredContent Content { get; init; }
        internal bool PendingMeasure { get; set; }
        internal string PendingSource { get; set; } = "";
        internal long PendingStartedAt { get; set; }
        internal double PendingBuildMs { get; set; }
        internal int PendingLayoutPasses { get; set; }
    }

    private sealed class SettingsDeferredCard
    {
        internal required string Key { get; init; }
        internal required Border Shell { get; init; }
        internal List<SettingsDeferredLeaf> Leaves { get; } = [];
        internal double AccumBuildMs { get; set; }
        internal double AccumLayoutMs { get; set; }

        internal bool IsFullyRealized
        {
            get
            {
                if (Leaves.Count == 0) return false;
                foreach (var leaf in Leaves)
                    if (!leaf.Content.IsRealized) return false;
                return true;
            }
        }

        internal bool HasUnrealizedLeaf
        {
            get
            {
                foreach (var leaf in Leaves)
                    if (!leaf.Content.IsRealized) return true;
                return false;
            }
        }

        internal bool HasUnrealizedVisibleLeaf
        {
            get
            {
                foreach (var leaf in Leaves)
                    if (SettingsDeferredPolicy.IsMountCandidate(
                            leaf.Content.IsRealized, leaf.Content.IsEffectivelyVisible))
                        return true;
                return false;
            }
        }

        internal bool AnyLeafVisible
        {
            get
            {
                foreach (var leaf in Leaves)
                    if (leaf.Content.IsEffectivelyVisible) return true;
                return false;
            }
        }
    }

    private ScrollViewer? _settingsScroll;
    private Panel? _settingsContentPanel;
    private List<SettingsDeferredCard>? _settingsCards;
    private DispatcherTimer? _settingsDeferredTimer;
    private bool _settingsBandDirty;
    private bool _settingsInitialBandEvaluated;
    private bool _inSettingsDeferredBand;
    private int _settingsDeferredRound;
    private double _settingsPlaceholderWidth = double.NaN;
    private double _settingsLastKnownOffsetY = double.NaN;
    private (SettingsDeferredCard Card, double Inner, double OriginY, double OffsetY)? _settingsPendingAnchor;
    private readonly List<string> _settingsDeferredMountedKeys = [];
    private readonly List<int> _settingsDeferredRealizedTicks = [];
    private readonly List<(string Key, string Source)> _settingsPendingMounts = [];
    private int _settingsDeferredMountOperations;
    private readonly SettingsDeferredTiming _settingsDeferredTiming = new();
    private readonly List<(string Key, double Top, double Height)> _settingsBandScratch = [];
    private bool _settingsDeferredMeasureInFlight;
    private long _settingsDeferredLastMountCompletedTicks;
    private double _settingsWarmupMs = -1;
    private bool _settingsWarmupStarted;

    // C：设置打开路径分段计时（仅诊断，不改行为）。
    private bool _settingsOpenProbeActive;
    private long _settingsOpenProbeStartTicks;
    private double _settingsOpenInflateTotalMs = -1;
    private double _settingsOpenInflateMs = -1;
    private double _settingsOpenHookMs = -1;
    private double _settingsOpenBandMs = -1;
    private double _settingsOpenLayoutMs = -1;
    private bool _settingsOpenLayoutCaptured;

    internal int SettingsDeferredMountedCount => _settingsDeferredMountedKeys.Count;
    internal IReadOnlyList<string> SettingsDeferredMountedKeys => _settingsDeferredMountedKeys;
    internal int SettingsDeferredMountOperations => _settingsDeferredMountOperations;
    internal double SettingsDeferredWarmupMs => _settingsWarmupMs;

    private void BeginSettingsOpenProbe()
    {
        _settingsOpenProbeActive = _vm is { SettingsOpen: true };
        _settingsOpenProbeStartTicks = Stopwatch.GetTimestamp();
        _settingsOpenInflateTotalMs = -1;
        _settingsOpenInflateMs = -1;
        _settingsOpenHookMs = -1;
        _settingsOpenBandMs = -1;
        _settingsOpenLayoutMs = -1;
        _settingsOpenLayoutCaptured = false;
    }

    private void RecordSettingsOpenInflate(double inflateMs, double hookMs, double totalMs)
    {
        if (!_settingsOpenProbeActive) return;
        _settingsOpenInflateMs = inflateMs;
        _settingsOpenHookMs = hookMs;
        _settingsOpenInflateTotalMs = totalMs;
    }

    /// <summary>设置打开路径各段耗时（探针诊断行，不参与业务逻辑）。</summary>
    internal string SettingsOpenProbeText
    {
        get
        {
            var total = _settingsOpenProbeActive
                ? Stopwatch.GetElapsedTime(_settingsOpenProbeStartTicks).TotalMilliseconds
                : 0;
            var visibility = 0.0;
            var trapNames = 0.0;
            var trapCoverage = 0.0;
            if (_vm is { } vm && _settingsOpenProbeActive)
            {
                // VM 打开回调 / 绑定更新可能先于窗口属性通知执行：紧邻打开前 50ms 内的记录也算本次打开段。
                if (IsNearSettingsOpen(vm.SettingsVisibility.LastApplyTicks))
                    visibility = vm.SettingsVisibility.LastApplyMs;
                if (IsNearSettingsOpen(FocusTrap.LastEnterTicks))
                {
                    trapNames = FocusTrap.LastEnterNamesMs;
                    trapCoverage = FocusTrap.LastEnterCoveragePostMs;
                }
            }
            return $"openMs=inflateTotal:{FmtOpenMs(_settingsOpenInflateTotalMs)},inflate:{FmtOpenMs(_settingsOpenInflateMs)}," +
                   $"hook:{FmtOpenMs(_settingsOpenHookMs)},trapNames:{FmtOpenMs(trapNames)}," +
                   $"trapCoveragePost:{FmtOpenMs(trapCoverage)},visibility:{FmtOpenMs(visibility)}," +
                   $"band:{FmtOpenMs(_settingsOpenBandMs)},layout:{FmtOpenMs(_settingsOpenLayoutMs)},total:{FmtOpenMs(total)}";
        }
    }

    private bool IsNearSettingsOpen(long ticks)
    {
        if (ticks <= 0) return false;
        if (ticks >= _settingsOpenProbeStartTicks) return true;
        // 绑定更新 / VM 回调可能先于窗口属性通知执行（首次打开实测在 150ms 量级），留足回看窗口。
        return Stopwatch.GetElapsedTime(ticks, _settingsOpenProbeStartTicks).TotalMilliseconds < 400;
    }

    private static string FmtOpenMs(double ms) =>
        (ms < 0 ? 0 : ms).ToString("0.0", CultureInfo.InvariantCulture);

    internal string SettingsDeferredProbeText =>
        $"mounted={_settingsDeferredMountedKeys.Count}/{SettingsDeferredPolicy.CardKeys.Length} " +
        $"keys={string.Join(",", _settingsDeferredMountedKeys)} " +
        $"mountOps={_settingsDeferredMountOperations} " +
        $"realizedTicks={string.Join(",", _settingsDeferredRealizedTicks)} " +
        _settingsDeferredTiming.Format() +
        $" warmupMs={_settingsWarmupMs.ToString("0.0", CultureInfo.InvariantCulture)}";

    internal static int SettingsDeferredHeightCacheCountForTest => SettingsDeferredHeightCache.Count;

    internal static void SeedSettingsDeferredHeightCacheForTest(string key, double width, double height) =>
        SettingsDeferredHeightCache[key] = (width, height);

    internal static void InvalidateSettingsDeferredHeightCache() => SettingsDeferredHeightCache.Clear();

    internal static void ClearSettingsDeferredHeightCacheForTest() => SettingsDeferredHeightCache.Clear();

    private void ResetSettingsDeferredRunState()
    {
        _settingsDeferredMountOperations = 0;
        _settingsPlaceholderWidth = double.NaN;
        _settingsDeferredRound = 0;
        _settingsDeferredTiming.Reset();
        _settingsBandDirty = false;
        _settingsInitialBandEvaluated = false;
        _settingsPendingAnchor = null;
        _settingsLastKnownOffsetY = double.NaN;
        _settingsDeferredMeasureInFlight = false;
        _settingsDeferredLastMountCompletedTicks = 0;
        _settingsPendingMounts.Clear();
        if (_settingsCards is null) return;
        foreach (var card in _settingsCards)
        {
            card.AccumBuildMs = 0;
            card.AccumLayoutMs = 0;
            foreach (var leaf in card.Leaves)
            {
                leaf.PendingMeasure = false;
                leaf.PendingLayoutPasses = 0;
            }
        }
    }

    private void InvalidateSettingsDeferredHeights()
    {
        InvalidateSettingsDeferredHeightCache();
        _settingsPlaceholderWidth = double.NaN;
        if (_vm is { SettingsOpen: true } && _settingsCards is not null)
        {
            ApplySettingsPlaceholders(force: true);
            _settingsBandDirty = true;
        }
    }

    /// <summary>主题色板 / 壁纸落定后清空高度缓存（ShellTheme 应用完成同步回调）。</summary>
    private void OnThemeApplied() => InvalidateSettingsDeferredHeights();

    private void OnSettingsDeferredOpenChanged()
    {
        if (_vm is not { } vm) return;
        ResetSettingsDeferredRunState();
        if (!vm.SettingsOpen)
        {
            StopSettingsDeferredTimer();
            return;
        }
        _settingsBandDirty = true;
        if (!EnsureSettingsDeferredHooked()) return;
        var bandClock = Stopwatch.StartNew();
        ApplySettingsPlaceholders(force: true);
        if (!string.IsNullOrWhiteSpace(vm.SettingsFilter))
        {
            OnSettingsDeferredFilterChanged();
            _settingsOpenBandMs = bandClock.Elapsed.TotalMilliseconds;
            return;
        }
        EvaluateSettingsDeferredBand("open");
        _settingsOpenBandMs = bandClock.Elapsed.TotalMilliseconds;
        if (HasUnrealizedSettingsCards() && _settingsDeferredTimer is null)
            StartSettingsDeferredTimer();
        else if (!HasUnrealizedSettingsCards())
            StopSettingsDeferredTimer();
    }

    private void OnSettingsDeferredFilterChanged()
    {
        if (_vm is not { SettingsOpen: true } vm) return;
        if (!EnsureSettingsDeferredHooked()) return;
        var filter = vm.SettingsFilter;
        var keys = SettingsDeferredPolicy.MountKeysForFilter(filter, vm.SettingsVisibility);
        _settingsPendingMounts.RemoveAll(entry =>
            string.Equals(entry.Source, "filter", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(filter))
        {
            _settingsBandDirty = true;
            EvaluateSettingsDeferredBand("filter");
            return;
        }
        var realized = new List<string>();
        if (_settingsCards is not null)
            foreach (var card in _settingsCards)
                if (card.IsFullyRealized) realized.Add(card.Key);
        var (first, rest) = SettingsDeferredPolicy.PlanFilterMounts(keys, realized);
        foreach (var key in rest) _settingsPendingMounts.Add((key, "filter"));
        if (first is not null)
        {
            if (MountSettingsCardByKey(first, "filter") &&
                FindSettingsCard(first) is { HasUnrealizedVisibleLeaf: true })
                _settingsPendingMounts.Insert(0, (first, "filter"));
        }
        if (_settingsPendingMounts.Count > 0)
            StartSettingsDeferredTimer();
        else
            StopSettingsDeferredTimer();
    }

    private void OnSettingsDeferredDiagnosticsChanged()
    {
        if (_vm is not { SettingsOpen: true, DiagnosticsExpanded: true } vm) return;
        if (!EnsureSettingsDeferredHooked()) return;
        if (SettingsDeferredPolicy.ForcedKey(vm.DiagnosticsExpanded) is { } key &&
            MountSettingsCardByKey(key, "diagnostics") &&
            FindSettingsCard(key) is { HasUnrealizedVisibleLeaf: true })
            QueueSettingsPendingMount(key, "diagnostics");
    }

    private void OnSettingsDeferredLayoutUpdated()
    {
        if (_vm is not { SettingsOpen: true }) return;
        if (!EnsureSettingsDeferredHooked()) return;
        ApplySettingsPlaceholders(force: false);
        FlushSettingsDeferredLayout();
        // 诊断展开的 IsVisible 绑定可能晚于属性回调一拍：布局后补挂（仍走单帧门禁）。
        if (_vm is { SettingsOpen: true, DiagnosticsExpanded: true } &&
            FindSettingsCard("diagnostics") is { HasUnrealizedVisibleLeaf: true })
            MountSettingsCardByKey("diagnostics", "diagnostics");
        if (_settingsBandDirty || HasUnrealizedSettingsCards())
            EvaluateSettingsDeferredBand("scroll");
        if (HasUnrealizedSettingsCards() && _settingsDeferredTimer is null &&
            (_settingsBandDirty || !_settingsInitialBandEvaluated || _settingsPendingMounts.Count > 0))
            StartSettingsDeferredTimer();
        if (_settingsOpenProbeActive && !_settingsOpenLayoutCaptured)
        {
            _settingsOpenLayoutCaptured = true;
            _settingsOpenLayoutMs = Stopwatch.GetElapsedTime(_settingsOpenProbeStartTicks).TotalMilliseconds;
        }
    }

    private void OnSettingsScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_settingsScroll is { } scroll)
        {
            var offsetY = scroll.Offset.Y;
            if (!double.IsNaN(_settingsLastKnownOffsetY) &&
                Math.Abs(offsetY - _settingsLastKnownOffsetY) > 0.5)
            {
                // 补偿尚未落地前用户已主动滚动：本拍不覆盖用户滚动位置。
                _settingsPendingAnchor = null;
            }
            _settingsLastKnownOffsetY = offsetY;
        }
        OnSettingsDeferredViewportChanged();
    }

    private void OnSettingsCardEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e) =>
        OnSettingsDeferredViewportChanged();

    private void OnSettingsDeferredViewportChanged()
    {
        if (_vm is not { SettingsOpen: true } || _settingsCards is null) return;
        _settingsBandDirty = true;
        EvaluateSettingsDeferredBand("scroll");
    }

    private void StartSettingsDeferredTimer()
    {
        if (_settingsDeferredTimer is not null) return;
        _settingsDeferredTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Background,
            OnSettingsDeferredTimerTick);
        _settingsDeferredTimer.Start();
    }

    private void StopSettingsDeferredTimer()
    {
        _settingsDeferredTimer?.Stop();
        _settingsDeferredTimer = null;
    }

    private void OnSettingsDeferredTimerTick(object? sender, EventArgs e)
    {
        if (_shutdownStarted)
        {
            StopSettingsDeferredTimer();
            return;
        }
        if (_vm is not { SettingsOpen: true } || _settingsCards is null)
        {
            StopSettingsDeferredTimer();
            return;
        }
        _settingsDeferredRound++;
        if (!_settingsInitialBandEvaluated)
        {
            EvaluateSettingsDeferredBand("timer");
            if (!_settingsInitialBandEvaluated) return;
        }
        if (!HasUnrealizedSettingsCards())
        {
            StopSettingsDeferredTimer();
            return;
        }
        if (!CanMountSettingsCardNow()) return;
        if (TryMountPendingSettingsFilterCard())
        {
            if (_settingsPendingMounts.Count == 0 && FindSettingsBandMountKey() is null)
                StopSettingsDeferredTimer();
            return;
        }
        if (TryMountSettingsBandCard("timer"))
        {
            if (_settingsPendingMounts.Count == 0 && FindSettingsBandMountKey() is null)
                StopSettingsDeferredTimer();
            return;
        }
        // 预加载带内没有可挂卡：离屏卡不主动挂，等滚动 / 过滤 / 诊断重新触发。
        StopSettingsDeferredTimer();
    }

    private bool EnsureSettingsDeferredHooked()
    {
        if (_settingsScroll is { } attached && _settingsCards is not null && attached.IsAttachedToVisualTree())
            return true;
        if (_settingsScroll is not null || _settingsCards is not null) DetachSettingsDeferredHooked();

        if (FindNamed<ScrollViewer>("SettingsScroll") is not { } scroll)
        {
            StartTrace.Mark("settings.deferred.map.miss scroll");
            return false;
        }
        if (scroll.Content is not Panel panel)
        {
            StartTrace.Mark("settings.deferred.map.miss panel");
            return false;
        }
        var shells = new Dictionary<string, Border>(StringComparer.Ordinal);
        foreach (var border in panel.Children.OfType<Border>().Where(b => b.Classes.Contains("card")))
        {
            var key = SettingsDeferredPolicy.ResolveCardKey(border.Name, SettingsCardTitleOf(border));
            if (key is null)
            {
                StartTrace.Mark($"settings.deferred.map.unknown name={border.Name ?? "<null>"}");
                continue;
            }
            if (!shells.TryAdd(key, border))
                StartTrace.Mark($"settings.deferred.map.dup key={key} name={border.Name ?? "<null>"}");
        }
        var deferred = new Dictionary<string, DeferredContent>(StringComparer.Ordinal);
        foreach (var control in panel.GetVisualDescendants().OfType<DeferredContent>())
        {
            if (!string.IsNullOrEmpty(control.Name)) deferred[control.Name!] = control;
        }
        var cards = new List<SettingsDeferredCard>(SettingsDeferredPolicy.CardSpecs.Length);
        foreach (var spec in SettingsDeferredPolicy.CardSpecs)
        {
            if (!shells.TryGetValue(spec.Key, out var shell))
            {
                StartTrace.Mark($"settings.deferred.map.miss key={spec.Key} shell={spec.ShellName}");
                return false;
            }
            var card = new SettingsDeferredCard { Key = spec.Key, Shell = shell };
            for (var i = 0; i < spec.LeafNames.Length; i++)
            {
                if (!deferred.TryGetValue(spec.LeafNames[i], out var content))
                {
                    StartTrace.Mark($"settings.deferred.map.miss key={spec.Key} leaf={spec.LeafNames[i]}");
                    return false;
                }
                card.Leaves.Add(new SettingsDeferredLeaf
                {
                    Key = $"{spec.Key}#{i}",
                    CardKey = spec.Key,
                    Content = content,
                });
            }
            cards.Add(card);
        }
        _settingsScroll = scroll;
        _settingsContentPanel = panel;
        _settingsCards = cards;
        _settingsDeferredMeasureInFlight = false;
        _settingsDeferredLastMountCompletedTicks = 0;
        scroll.ScrollChanged += OnSettingsScrollChanged;
        scroll.EffectiveViewportChanged += OnSettingsCardEffectiveViewportChanged;
        foreach (var card in cards)
        {
            if (card.Leaves.Count == 0) continue;
            card.Shell.EffectiveViewportChanged += OnSettingsCardEffectiveViewportChanged;
        }
        return true;
    }

    private static string? SettingsCardTitleOf(Border shell)
    {
        if (shell.Child is not Panel stack || stack.Children.Count == 0) return null;
        return stack.Children[0] switch
        {
            TextBlock { Text: { Length: > 0 } text } => text,
            CheckBox { Content: string text } when text.Length > 0 => text,
            _ => null,
        };
    }

    private void DetachSettingsDeferredHooked()
    {
        if (_settingsScroll is { } scroll)
        {
            scroll.ScrollChanged -= OnSettingsScrollChanged;
            scroll.EffectiveViewportChanged -= OnSettingsCardEffectiveViewportChanged;
        }
        if (_settingsCards is { } cards)
        {
            foreach (var card in cards)
                if (card.Leaves.Count > 0)
                    card.Shell.EffectiveViewportChanged -= OnSettingsCardEffectiveViewportChanged;
        }
        _settingsScroll = null;
        _settingsContentPanel = null;
        _settingsCards = null;
        _settingsPendingAnchor = null;
        _settingsDeferredMountedKeys.Clear();
        _settingsDeferredRealizedTicks.Clear();
        _settingsDeferredTiming.Reset();
        _settingsBandScratch.Clear();
        _settingsDeferredMeasureInFlight = false;
        _settingsDeferredLastMountCompletedTicks = 0;
        _settingsPendingMounts.Clear();
    }

    private SettingsDeferredCard? FindSettingsCard(string key)
    {
        if (_settingsCards is null) return null;
        foreach (var card in _settingsCards)
            if (string.Equals(card.Key, key, StringComparison.Ordinal)) return card;
        return null;
    }

    private bool MountSettingsCardByKey(string key, string source)
    {
        if (FindSettingsCard(key) is not { } card) return false;
        if (!CanMountSettingsCardNow())
        {
            // 单帧门禁：当前有叶子在等测量，入队等下一拍，不叠帧。
            QueueSettingsPendingMount(key, source);
            return false;
        }
        return MountSettingsCard(card, source);
    }

    private void QueueSettingsPendingMount(string key, string source)
    {
        var exists = false;
        foreach (var entry in _settingsPendingMounts)
        {
            if (!string.Equals(entry.Key, key, StringComparison.Ordinal)) continue;
            exists = true;
            break;
        }
        if (!exists) _settingsPendingMounts.Add((key, source));
        StartSettingsDeferredTimer();
    }

    private bool CanMountSettingsCardNow()
    {
        if (_settingsDeferredMeasureInFlight) return false;
        if (_settingsDeferredLastMountCompletedTicks == 0) return true;
        return Stopwatch.GetElapsedTime(_settingsDeferredLastMountCompletedTicks).TotalMilliseconds >=
               SettingsDeferredMinMountIntervalMs;
    }

    private bool MountSettingsCard(SettingsDeferredCard card, string source)
    {
        SettingsDeferredLeaf? leaf = null;
        foreach (var candidate in card.Leaves)
        {
            // 隐藏叶子先跳过：过滤只命中 B 时不构建 / 实现 A，也不计 mountOp。
            if (!SettingsDeferredPolicy.IsMountCandidate(
                    candidate.Content.IsRealized, candidate.Content.IsEffectivelyVisible))
                continue;
            leaf = candidate;
            break;
        }
        if (leaf is null) return false;
        if (_settingsPendingAnchor is null && CaptureSettingsAnchor() is { } anchor)
            _settingsPendingAnchor = anchor;
        var started = Stopwatch.GetTimestamp();
        leaf.Content.IsActive = true;
        var builtAt = Stopwatch.GetTimestamp();
        if (!leaf.Content.IsRealized) return false;
        var buildMs = Stopwatch.GetElapsedTime(started, builtAt).TotalMilliseconds;
        leaf.Content.ClearValue(Layoutable.MinHeightProperty);
        if (card.Leaves.Count == 1) card.Shell.ClearValue(Layoutable.MinHeightProperty);
        leaf.PendingBuildMs = buildMs;
        leaf.PendingSource = source;
        leaf.PendingStartedAt = started;
        leaf.PendingMeasure = leaf.Content.IsEffectivelyVisible;
        leaf.PendingLayoutPasses = 0;
        if (leaf.PendingMeasure)
        {
            _settingsDeferredMeasureInFlight = true;
        }
        else
        {
            // 折叠 / 隐藏卡不参与布局测量：只记构建耗时，不占用同步门。
            FinishSettingsLeafMeasure(card, leaf, totalMs: buildMs);
            _settingsDeferredLastMountCompletedTicks = Stopwatch.GetTimestamp();
        }
        if (!_settingsDeferredMountedKeys.Contains(card.Key))
        {
            _settingsDeferredMountedKeys.Add(card.Key);
            _settingsDeferredRealizedTicks.Add(_settingsDeferredRound);
        }
        _settingsDeferredMountOperations++;
        return true;
    }

    private bool HasUnrealizedSettingsCards()
    {
        if (_settingsCards is null) return false;
        foreach (var card in _settingsCards)
            if (card.HasUnrealizedLeaf) return true;
        return false;
    }

    private void ApplySettingsPlaceholders(bool force)
    {
        if (_settingsScroll is not { } scroll || _settingsCards is null) return;
        var width = scroll.Viewport.Width;
        if (!(width > 0)) return;
        if (!force && !double.IsNaN(_settingsPlaceholderWidth) && Math.Abs(width - _settingsPlaceholderWidth) <= 0.5)
            return;
        _settingsPlaceholderWidth = width;
        foreach (var card in _settingsCards)
        {
            if (card.Leaves.Count == 0) continue;
            if (card.Leaves.Count == 1)
            {
                var leaf = card.Leaves[0];
                if (leaf.Content.IsRealized) continue;
                card.Shell.MinHeight = ResolveSettingsPlaceholderHeight(card.Key, width);
                continue;
            }
            // 多叶子卡：叶子各自占位，卡总高由标题 + 叶子占位自然合成。
            card.Shell.ClearValue(Layoutable.MinHeightProperty);
            foreach (var leaf in card.Leaves)
            {
                if (leaf.Content.IsRealized)
                {
                    leaf.Content.ClearValue(Layoutable.MinHeightProperty);
                    continue;
                }
                leaf.Content.MinHeight = ResolveSettingsLeafPlaceholderHeight(leaf.Key, width);
            }
        }
    }

    private static double ResolveSettingsPlaceholderHeight(string key, double width)
    {
        if (width > 0 && SettingsDeferredHeightCache.TryGetValue(key, out var cached) &&
            cached.Height > 0 && SettingsDeferredPolicy.WidthMatchesForCache(cached.Width, width))
            return cached.Height;
        return EstimateSettingsCardHeight(key);
    }

    private static double ResolveSettingsLeafPlaceholderHeight(string leafKey, double width)
    {
        if (width > 0 && SettingsDeferredHeightCache.TryGetValue(leafKey, out var cached) &&
            cached.Height > 0 && SettingsDeferredPolicy.WidthMatchesForCache(cached.Width, width))
            return cached.Height;
        return EstimateSettingsLeafHeight(leafKey);
    }

    private static double EstimateSettingsCardHeight(string key) => key switch
    {
        "auth" => 128,
        "wallpaper" => 132,
        "font" => 312,
        "terminal" => 430,
        "theme" => 190,
        "diagnostics" => 46,
        _ => 120,
    };

    private static double EstimateSettingsLeafHeight(string leafKey) => leafKey switch
    {
        "font#0" => 132,
        "font#1" => 150,
        "terminal#0" => 220,
        "terminal#1" => 180,
        _ => 120,
    };

    private void EvaluateSettingsDeferredBand(string source)
    {
        if (_inSettingsDeferredBand) return;
        if (_vm is not { SettingsOpen: true }) return;
        if (_settingsScroll is not { } scroll || _settingsContentPanel is null || _settingsCards is null) return;
        if (!HasUnrealizedSettingsCards())
        {
            _settingsBandDirty = false;
            _settingsInitialBandEvaluated = true;
            StopSettingsDeferredTimer();
            return;
        }
        if (!scroll.IsEffectivelyVisible || scroll.Bounds.Height <= 0 || scroll.Viewport.Height <= 0) return;
        _inSettingsDeferredBand = true;
        try
        {
            _settingsBandDirty = false;
            _settingsInitialBandEvaluated = true;
            // 视口 / 滚动 / 打开触发同帧最多挂 1 个叶子块；其余留在预加载带内等下一拍。
            if (CanMountSettingsCardNow())
            {
                if (_settingsPendingMounts.Count > 0)
                    TryMountPendingSettingsFilterCard();
                else
                    TryMountSettingsBandCard(source);
            }
        }
        finally
        {
            _inSettingsDeferredBand = false;
        }
        if (_settingsPendingMounts.Count > 0 || FindSettingsBandMountKey() is not null)
            StartSettingsDeferredTimer();
        else if (!HasUnrealizedSettingsCards())
            StopSettingsDeferredTimer();
    }

    private string? FindSettingsBandMountKey()
    {
        if (_settingsScroll is not { } scroll || _settingsContentPanel is not { } panel || _settingsCards is null)
            return null;
        if (!scroll.IsEffectivelyVisible || scroll.Bounds.Height <= 0 || scroll.Viewport.Height <= 0) return null;
        var offsetY = scroll.Offset.Y;
        var viewport = scroll.Viewport.Height;
        var bandTop = offsetY - viewport;
        var bandBottom = offsetY + viewport * 2;
        _settingsBandScratch.Clear();
        foreach (var card in _settingsCards)
        {
            if (!SettingsDeferredPolicy.IsBandCandidate(
                    card.Leaves.Count > 0, card.IsFullyRealized, card.AnyLeafVisible))
                continue;
            if (!card.Shell.IsEffectivelyVisible) continue;
            if (card.Shell.TranslatePoint(new Point(0, 0), panel) is not { } origin) continue;
            var height = card.Shell.Bounds.Height;
            if (!(height > 0)) height = card.Shell.MinHeight;
            if (!(height > 0)) height = EstimateSettingsCardHeight(card.Key);
            _settingsBandScratch.Add((card.Key, origin.Y, height));
        }
        return SettingsDeferredPolicy.SelectBandMountKey(_settingsBandScratch, bandTop, bandBottom);
    }

    private bool TryMountSettingsBandCard(string source)
    {
        if (!CanMountSettingsCardNow()) return false;
        if (FindSettingsBandMountKey() is not { } key) return false;
        return MountSettingsCardByKey(key, source);
    }

    private bool TryMountPendingSettingsFilterCard()
    {
        while (_settingsPendingMounts.Count > 0)
        {
            var entry = _settingsPendingMounts[0];
            _settingsPendingMounts.RemoveAt(0);
            // 隐藏叶子不算可挂目标：只处理可见未实现的卡，避免过滤队列空转。
            if (FindSettingsCard(entry.Key) is not { HasUnrealizedVisibleLeaf: true } card) continue;
            if (!MountSettingsCard(card, entry.Source)) continue;
            // 拆分卡还有第二个可见子块：留在队首按下一拍继续挂。
            if (card.HasUnrealizedVisibleLeaf) _settingsPendingMounts.Insert(0, entry);
            return true;
        }
        return false;
    }

    private void FlushSettingsDeferredLayout()
    {
        if (_settingsScroll is not { } scroll || _settingsCards is null) return;
        var measured = false;
        foreach (var card in _settingsCards)
        {
            foreach (var leaf in card.Leaves)
            {
                if (!leaf.PendingMeasure || !leaf.Content.IsRealized) continue;
                var visible = leaf.Content.IsEffectivelyVisible;
                var height = leaf.Content.Bounds.Height;
                if (visible && height <= 0)
                {
                    leaf.PendingLayoutPasses++;
                    if (SettingsDeferredPolicy.LeafAwaitingMeasure(visible, height, leaf.PendingLayoutPasses))
                        continue;
                }
                else if (SettingsDeferredPolicy.LeafAwaitingMeasure(visible, height))
                {
                    continue;
                }
                if (height <= 0 || !visible)
                {
                    // 折叠 / 隐藏或连续 3 拍仍零高度：立即 Finish 释放同步门，不写高度缓存。
                    FinishSettingsLeafMeasure(card, leaf,
                        Stopwatch.GetElapsedTime(leaf.PendingStartedAt).TotalMilliseconds);
                    measured = true;
                    continue;
                }
                var width = scroll.Viewport.Width;
                if (width <= 1) width = card.Shell.Bounds.Width;
                if (card.Leaves.Count == 1)
                    SettingsDeferredHeightCache[card.Key] = (Math.Round(width), card.Shell.Bounds.Height);
                else
                    SettingsDeferredHeightCache[leaf.Key] = (Math.Round(width), leaf.Content.Bounds.Height);
                FinishSettingsLeafMeasure(card, leaf,
                    Stopwatch.GetElapsedTime(leaf.PendingStartedAt).TotalMilliseconds);
                measured = true;
            }
        }
        if (measured && _settingsCards.All(c => c.Leaves.All(l => !l.PendingMeasure)))
        {
            _settingsDeferredMeasureInFlight = false;
            _settingsDeferredLastMountCompletedTicks = Stopwatch.GetTimestamp();
        }
        if (_settingsPendingAnchor is not { } anchor)
        {
            _settingsLastKnownOffsetY = scroll.Offset.Y;
            return;
        }
        _settingsPendingAnchor = null;
        if (Math.Abs(scroll.Offset.Y - anchor.OffsetY) > 0.5)
        {
            _settingsLastKnownOffsetY = scroll.Offset.Y;
            return;
        }
        if (_settingsContentPanel is not { } panel || !anchor.Card.Shell.IsAttachedToVisualTree())
        {
            _settingsLastKnownOffsetY = scroll.Offset.Y;
            return;
        }
        if (anchor.Card.Shell.TranslatePoint(new Point(0, 0), panel) is not { } origin)
        {
            _settingsLastKnownOffsetY = scroll.Offset.Y;
            return;
        }
        var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        var desired = Math.Clamp(origin.Y + anchor.Inner, 0, max);
        if (Math.Abs(desired - scroll.Offset.Y) > 0.5)
        {
            _settingsLastKnownOffsetY = desired;
            scroll.Offset = new Vector(0, desired);
        }
        else
        {
            _settingsLastKnownOffsetY = scroll.Offset.Y;
        }
    }

    private void FinishSettingsLeafMeasure(SettingsDeferredCard card, SettingsDeferredLeaf leaf, double totalMs)
    {
        leaf.PendingMeasure = false;
        var layoutMs = Math.Max(0, totalMs - leaf.PendingBuildMs);
        card.AccumBuildMs += leaf.PendingBuildMs;
        card.AccumLayoutMs += layoutMs;
        _settingsDeferredTiming.Record(card.Key, leaf.PendingSource, card.AccumBuildMs, card.AccumLayoutMs);
    }

    private (SettingsDeferredCard Card, double Inner, double OriginY, double OffsetY)? CaptureSettingsAnchor()
    {
        if (_settingsScroll is not { } scroll || _settingsContentPanel is not { } panel || _settingsCards is null)
            return null;
        var offsetY = scroll.Offset.Y;
        _settingsLastKnownOffsetY = offsetY;
        foreach (var card in _settingsCards)
        {
            if (!card.Shell.IsEffectivelyVisible) continue;
            // 未布局卡（高度 0）不能当锚点。
            if (!(card.Shell.Bounds.Height > 0.5)) continue;
            if (card.Shell.TranslatePoint(new Point(0, 0), panel) is not { } origin) continue;
            var bottom = origin.Y + card.Shell.Bounds.Height;
            if (bottom > offsetY + 0.5)
                return (card, offsetY - origin.Y, origin.Y, offsetY);
        }
        return null;
    }

    /// <summary>首帧后一次性设置控件预热（离屏构建 + 测量后立即移除；失败不影响窗口）。</summary>
    private void ScheduleSettingsWarmup()
    {
        if (_settingsWarmupStarted) return;
        _settingsWarmupStarted = true;
        Dispatcher.UIThread.Post(RunSettingsWarmupOnce, DispatcherPriority.Background);
    }

    private void RunSettingsWarmupOnce()
    {
        if (_shutdownStarted) return;
        try
        {
            if (this.FindControl<Panel>("AppContent") is not { } hostRoot)
            {
                StartTrace.Mark("settings.warmup.skip no-host");
                return;
            }
            var clock = Stopwatch.StartNew();
            var stack = BuildSettingsWarmupStack();
            var host = new Border
            {
                Width = 420,
                Height = 1200,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Opacity = 0,
                IsHitTestVisible = false,
                ClipToBounds = true,
                Child = stack,
            };
            hostRoot.Children.Add(host);
            try
            {
                host.Measure(new Size(420, 1200));
                host.Arrange(new Rect(0, 0, 420, 1200));
            }
            finally
            {
                hostRoot.Children.Remove(host);
                stack.Children.Clear();
            }
            _settingsWarmupMs = clock.Elapsed.TotalMilliseconds;
            StartTrace.Mark($"settings.warmup ms={_settingsWarmupMs:0.0}");
        }
        catch (Exception ex)
        {
            _settingsWarmupMs = 0;
            StartTrace.Mark($"settings.warmup.fail {ex.GetType().Name}");
        }
    }

    private static StackPanel BuildSettingsWarmupStack()
    {
        var stack = new StackPanel { Width = 420, Spacing = 8 };
        var combo = new ComboBox { Width = 280, ItemsSource = new[] { "选项 A", "选项 B" }, SelectedIndex = 0 };
        combo.Classes.Add("headerSelect");
        var editableCombo = new ComboBox
        {
            Width = 280, IsEditable = true, ItemsSource = new[] { "选项 A", "选项 B" }, SelectedIndex = 0,
            Text = "选项 A",
        };
        editableCombo.Classes.Add("headerSelect");
        var slider = new Slider { Minimum = 0, Maximum = 28, Width = 200, Value = 13 };
        var popCheck = new CheckBox { Content = "预热", IsChecked = true };
        popCheck.Classes.Add("popCheck");
        var tipCheck = new CheckBox { Content = "预热提示", IsChecked = false };
        tipCheck.Classes.Add("popCheck");
        ToolTip.SetTip(tipCheck, "预热提示");
        var optionBtn = new Button { Content = "应用" };
        optionBtn.Classes.Add("optionBtn");
        var miniBtn = new Button { Content = "信任" };
        miniBtn.Classes.Add("miniBtn");
        var rowBtn = new Button { Content = "主题包" };
        rowBtn.Classes.Add("rowBtn");
        stack.Children.Add(combo);
        stack.Children.Add(editableCombo);
        stack.Children.Add(slider);
        stack.Children.Add(popCheck);
        stack.Children.Add(tipCheck);
        stack.Children.Add(optionBtn);
        stack.Children.Add(miniBtn);
        stack.Children.Add(rowBtn);
        return stack;
    }
}
