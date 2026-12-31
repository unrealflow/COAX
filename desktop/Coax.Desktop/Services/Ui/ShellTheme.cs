using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// 窗口级主题（§九 X3）：主题包、壁纸与工作台资源字典在全进程只有这一份。
/// 切工作区 / 切 agent 不重建、不重解析、不重解码 —— 各工作区 VM 只把绑定转发到这里。
/// </summary>
public sealed partial class ShellTheme : ObservableObject
{
    /// <summary>进程级唯一实例；窗口关闭也不释放（主题属于进程外观，不属于某个工作区）。</summary>
    public static ShellTheme Shared { get; } = new();

    /// <summary>UI 调度边界（组合根可替换；默认 Avalonia 实现）。</summary>
    public static IUiDispatcher Ui { get; set; } = UiDefaults.Ui;

    /// <summary>主题色板 / 壁纸落定后的同步回调（UI 线程）：设置高度缓存等旁路在这里失效。</summary>
    public event Action? ThemeApplied;

    private ShellTheme() { }

    public ObservableCollection<string> ThemePacks { get; } = [];

    /// <summary>主题菜单 / 设置页的包列表（带当前选中态）。</summary>
    public ObservableCollection<ThemePackOption> ThemePackOptions { get; } = [];

    private string? _selectedPackName;

    /// <summary>主题应用版本：每次色板落定递增，供字体 / 高度缓存等旁路感知。</summary>
    [ObservableProperty]
    private int _applyVersion;

    /// <summary>当前生效主题 id（内置 coax-dark / coax-light 或外部包 id）。</summary>
    [ObservableProperty]
    private string _themeId = CoaxPalette.DarkId;

    public bool IsBuiltinDarkSelected =>
        string.Equals(ThemeId, CoaxPalette.DarkId, StringComparison.OrdinalIgnoreCase);

    public bool IsBuiltinLightSelected =>
        string.Equals(ThemeId, CoaxPalette.LightId, StringComparison.OrdinalIgnoreCase);

    partial void OnThemeIdChanged(string value)
    {
        OnPropertyChanged(nameof(IsBuiltinDarkSelected));
        OnPropertyChanged(nameof(IsBuiltinLightSelected));
    }

    [ObservableProperty]
    private string _themeTitle = "Coax Dark";

    [ObservableProperty]
    private string _themeSubtitle = "内置 Dark 主题";

    [ObservableProperty]
    private string? _wallpaperPath;

    /// <summary>主题包背景图（Avalonia 位图；无包时为 null）。</summary>
    [ObservableProperty]
    private Bitmap? _wallpaper;

    [ObservableProperty]
    private double _wallpaperOpacity = 0.35;

    /// <summary>壁纸画刷：nx 的 `background-size:cover` + `background-position:focusX% focusY%`。</summary>
    [ObservableProperty]
    private ImageBrush? _wallpaperBrush;

    /// <summary>
    /// 壁纸上方的洗色层强度：ChatACP 的 <c>opacity: calc(image-weight * 0.55)</c>。
    /// 没有背景图时置 0（经典外观不加任何额外图层）。
    /// </summary>
    [ObservableProperty]
    private double _wallpaperWashOpacity;

    /// <summary>
    /// 工作台的独立资源字典（nx <c>theme.workersUiTheme</c>）：宿主把它挂到工作台面板的
    /// <c>Resources</c> 上，该子树里的 <c>Coax*</c> 令牌整体改从工作台主题包解析。
    /// </summary>
    [ObservableProperty]
    private IResourceDictionary? _workersResources;

    /// <summary>工作台主题包的背景图（与整窗壁纸各自独立）。</summary>
    [ObservableProperty]
    private Bitmap? _workersWallpaper;

    [ObservableProperty]
    private ImageBrush? _workersWallpaperBrush;

    [ObservableProperty]
    private double _workersWallpaperOpacity;

    [ObservableProperty]
    private double _workersWallpaperWashOpacity;

    /// <summary>
    /// 主区壁纸层下的不透明底：取主区主题包（workersUiTheme）的底色，把窗口级（侧栏主题包）
    /// 的底色挡住 —— 右侧所有页面共用这套底，与 nx 编辑器 webview 独立取 workersUiTheme 同构。
    /// </summary>
    [ObservableProperty]
    private IBrush? _workersBgBrush;

    /// <summary>
    /// 主区洗色画刷：与 <c>CoaxWashBrush</c> 同一配方，但取主区主题包（workersUiTheme）的底色 ——
    /// 主区壁纸层在公共资源树之外，DynamicResource 拿不到工作台包的画刷，由宿主直接构造。
    /// </summary>
    [ObservableProperty]
    private IBrush? _workersWashBrush;

    [ObservableProperty]
    private double _imageWeight = 0.75;

    /// <summary>nx `theme.chromeBlur`：chrome 面的 backdrop 模糊半径（px，0 关闭）。</summary>
    [ObservableProperty]
    private double _chromeBlur = 16;

    public string ImageWeightText => $"{ImageWeight:0.00}（0–1）";

    partial void OnImageWeightChanged(double value) => OnPropertyChanged(nameof(ImageWeightText));

    private readonly SharedConfig.ReadOnlyConfig _agentsConfig = SharedConfig.AgentsReadOnly;
    private Size _wallpaperViewport;
    private double _wallpaperFocusX = 0.62;
    private double _wallpaperFocusY = 0.45;
    private Size _workersViewport;
    private double _workersFocusX = 0.62;
    private double _workersFocusY = 0.45;

    /// <summary>
    /// 一次主题解析的产物。主题属于窗口而不是工作区：配置没变时不该重新扫主题包、
    /// 重解析 CSS、重解码壁纸——那会让切换像「主题被重新加载」。
    /// </summary>
    private sealed class ThemeFrame
    {
        public string Key = "";
        public IReadOnlyList<string> PackNames = Array.Empty<string>();
        public string? SelectedPackName;
        public ThemePack? Pack;
        public ThemePack? WorkersPack;
        public CoaxPalette Palette = null!;
        public CoaxPalette WorkersPalette = null!;
        public double Weight;
        public double ChromeOpacity;
        public int ChromeBlur;
        public IResourceDictionary? WorkersResources;
        public IBrush? WorkersWashBrush;
        public IBrush? WorkersBgBrush;
        public string Log = "";
        public bool AppliedToApp;
        public bool Adopted;
    }

    private static ThemeFrame? _frame;

    /// <summary>已解码的壁纸（按图片路径）：各工作区共用同一份位图，切过去不用再解码。</summary>
    private static readonly Dictionary<string, Bitmap> WallpaperCache = new(StringComparer.OrdinalIgnoreCase);
    // 键按最近使用排序：反复换主题时壁纸路径会越攒越多，进程级字典必须有界。
    private static readonly List<string> WallpaperOrder = [];
    private const int WallpaperCacheLimit = 2;
    private readonly HashSet<Bitmap> _wallpaperRetired = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// 探针：把一张真实壁纸同时贴到会话区与主区（只在内存里生效，不写设置 / 主题包）。
    /// 解码完成后由 <see cref="UpdateChatWallpaperGeometry"/> 按 cover 重算画刷。
    /// </summary>
    public void ApplyProbeWallpaper(string path, double opacity = 0.85)
    {
        WallpaperOpacity = opacity;
        WorkersWallpaperOpacity = opacity;
        WallpaperWashOpacity = opacity * 0.55;
        WorkersWallpaperWashOpacity = opacity * 0.55;
        _wallpaperFocusX = 0.5;
        _wallpaperFocusY = 0.5;
        _workersFocusX = 0.5;
        _workersFocusY = 0.5;
        ApplyChatWallpaper(path);
        ApplyWorkersWallpaper(path);
    }

    /// <summary>探针收尾：清掉内存里的壁纸，恢复无背景图主题。</summary>
    public void ClearProbeWallpaper()
    {
        WallpaperOpacity = 8280 / 10000.0;
        WorkersWallpaperOpacity = WallpaperOpacity;
        ApplyChatWallpaper(null);
        ApplyWorkersWallpaper(null);
        // 两侧都清空后再按当前无壁纸状态修剪一次缓存。
        TrimWallpaperCache(keepPath: null);
    }

    /// <summary>
    /// 应用主题。首次调用做完整解析；之后同 key 且已应用时直接返回（不读盘、不重解析）。    /// <paramref name="announce"/> 非空且本次真的重新应用时，把主题摘要交给它（宿主写日志 + toast）。
    /// </summary>
    public void Apply(string? name, bool force = false, Action<string>? announce = null)
    {
        // ChatACP 的 imageWeight 是 0–1 小数（themePrefs.ts 缺省 0.75）：它同时决定
        // 壁纸透明度与「包色 ⇄ 经典色」的插值比例（apply.ts::packClassicMixCss）。
        var weight = Math.Clamp(_agentsConfig.GetDouble("theme", "imageWeight") ?? 0.75, 0, 1);
        // nx `themePrefs.ts` 缺省 chromeOpacity .55 / chromeBlurPx 16（blur 取整、夹到 0–40）。
        var chromeOpacity = Math.Clamp(_agentsConfig.GetDouble("theme", "chromeOpacity") ?? 0.55, 0, 1);
        var chromeBlur = (int)Math.Round(Math.Clamp(_agentsConfig.GetDouble("theme", "chromeBlur") ?? 16, 0, 40));
        var workersName = _agentsConfig.GetString("theme", "workersUiTheme") ?? "";
        var key = string.Join('\u001f', name ?? "", workersName,
            weight.ToString("0.###"), chromeOpacity.ToString("0.###"), chromeBlur.ToString());

        if (!force && _frame is { } cached && cached.Key == key)
        {
            // 已应用过就什么都不做：切工作区的新 VM 只是转发绑定，主题状态本来就在这份对象里。
            if (cached.Adopted) return;
            Adopt(cached, defer: false, announce: null);
            return;
        }

        StartTrace.Mark("theme.resolve.begin");
        var frame = Resolve(name, workersName, weight, chromeOpacity, chromeBlur);
        StartTrace.Mark("theme.resolve.end");
        frame.Key = key;
        _frame = frame;
        Adopt(frame, defer: true, announce: announce);
    }

    /// <summary>
    /// 窗口创建前把主题色板写进 <c>Application.Resources</c>（P1 启动骨架）：
    /// 此时窗口树还不存在，写键只是字典赋值；等树建好后由 VM 的 <see cref="Apply"/> 命中同一份缓存，
    /// 只补写可观察属性与壁纸，不再触发整屏 DynamicResource 重解析。
    /// </summary>
    public void PrimeBeforeWindow()
    {
        if (Application.Current is not { } app) return;
        if (_frame is { AppliedToApp: true }) return;
        var name = _agentsConfig.GetString("theme", "uiTheme");
        var workersName = _agentsConfig.GetString("theme", "workersUiTheme") ?? "";
        var weight = Math.Clamp(_agentsConfig.GetDouble("theme", "imageWeight") ?? 0.75, 0, 1);
        var chromeOpacity = Math.Clamp(_agentsConfig.GetDouble("theme", "chromeOpacity") ?? 0.55, 0, 1);
        var chromeBlur = (int)Math.Round(Math.Clamp(_agentsConfig.GetDouble("theme", "chromeBlur") ?? 16, 0, 40));

        StartTrace.Mark("theme.prime.begin");
        var frame = Resolve(name, workersName, weight, chromeOpacity, chromeBlur);
        frame.Key = string.Join('\u001f', name ?? "", workersName,
            weight.ToString("0.###"), chromeOpacity.ToString("0.###"), chromeBlur.ToString());
        frame.Palette.Apply(app);
        frame.AppliedToApp = true;
        // Adopted 保持 false：VM 接管时仍要走 Adopt，把壁纸、工作台资源与可观察属性补齐。
        _frame = frame;
        StartTrace.Mark("theme.prime.end");
    }

    /// <summary>重新扫描主题包目录（导入 / 删除 / 启动时刷新下拉）。</summary>
    public void ReloadPacks()
    {
        var packs = ThemePackService.List();
        SyncPackList(packs.Select(p => p.Name).ToArray(), _selectedPackName);
    }

    private void SyncPackList(IReadOnlyList<string> names, string? selectedPackName)
    {
        _selectedPackName = selectedPackName;
        var same = ThemePacks.Count == names.Count;
        if (same)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (!string.Equals(ThemePacks[i], names[i], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }
        }
        if (!same)
        {
            ThemePacks.Clear();
            foreach (var name in names) ThemePacks.Add(name);
        }

        var optionsSame = ThemePackOptions.Count == names.Count;
        if (optionsSame)
        {
            for (var i = 0; i < names.Count; i++)
            {
                var selected = string.Equals(names[i], selectedPackName, StringComparison.Ordinal);
                if (!string.Equals(ThemePackOptions[i].Name, names[i], StringComparison.Ordinal)
                    || ThemePackOptions[i].IsSelected != selected)
                {
                    optionsSame = false;
                    break;
                }
            }
        }
        if (optionsSame) return;

        ThemePackOptions.Clear();
        foreach (var name in names)
            ThemePackOptions.Add(new ThemePackOption(
                name, string.Equals(name, selectedPackName, StringComparison.Ordinal)));
    }

    /// <summary>读主题包并合成色板：纯解析，不碰 Application 资源与可观察属性。</summary>
    private ThemeFrame Resolve(string? name, string workersName, double weight,
        double chromeOpacity, int chromeBlur)
    {
        // 内置 Light/Dark：纯内存色板，直接短路 —— 不枚举 theme-packs、不读 theme.css、
        // 不探测 VSCode 宿主主题、不解码壁纸。
        if (CoaxPalette.TryGetBuiltin(name, out var builtin))
            return ResolveBuiltin(builtin, workersName, weight, chromeOpacity, chromeBlur);

        StartTrace.Mark("theme.resolve.packs");
        var packs = ThemePackService.List();
        var packNames = packs.Select(p => p.Name).ToArray();

        ThemePack? pack = null;
        if (!string.IsNullOrWhiteSpace(name))
            pack = FindPack(packs, name);

        var classic = CoaxPalette.BuiltinDark;
        CoaxPalette palette;
        if (pack is not null)
        {
            StartTrace.Mark("theme.resolve.host");
            var host = VSCodeThemeService.Detect();
            if (host is not null) classic = CoaxPalette.FromHost(host);
            StartTrace.Mark("theme.resolve.load");
            try { palette = ThemePackService.Load(pack, weight, chromeOpacity, chromeBlur, classic); }
            catch { palette = classic; }
        }
        else
        {
            // 缺失 / 无效 uiTheme：落到内置 Dark，不再走宿主主题扫描。
            palette = CoaxPalette.BuiltinDark;
        }
        palette = palette with { ChromeOpacity = chromeOpacity, ChromeBlurPx = chromeBlur };

        // nx `theme.workersUiTheme`：Workers webview 用另一个主题包（颜色与背景图都与侧栏独立），
        // 未配置时回退 `theme.uiTheme`（apply.ts 侧同样回退）。
        var workersKey = string.IsNullOrWhiteSpace(workersName) ? pack?.Id : workersName;
        ThemePack? workersPack = null;
        CoaxPalette workersPalette;
        if (!string.IsNullOrWhiteSpace(workersKey)
            && CoaxPalette.TryGetBuiltin(workersKey, out var builtinWorkers))
        {
            workersPalette = builtinWorkers with { ChromeOpacity = chromeOpacity, ChromeBlurPx = chromeBlur };
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(workersKey))
                workersPack = FindPack(packs, workersKey);
            if (workersPack is null)
            {
                workersPalette = palette;
            }
            else
            {
                StartTrace.Mark("theme.resolve.workerload");
                try { workersPalette = ThemePackService.Load(workersPack, weight, chromeOpacity, chromeBlur, classic); }
                catch { workersPalette = palette; }
            }
        }

        string themeLog;
        if (pack is null)
        {
            themeLog = string.IsNullOrWhiteSpace(name)
                ? $"主题包：内置 Dark（回退：未配置 theme.uiTheme，{CoaxPalette.DarkId}）"
                : $"主题包：内置 Dark（回退：未找到 theme.uiTheme='{name}'，{CoaxPalette.DarkId}）";
        }
        else
        {
            themeLog =
                $"主题包：外部包 {palette.Name}（id={pack.Id}，权重 {weight:0.00}，chrome {chromeOpacity:0.00}/{chromeBlur}px）";
            themeLog += classic.HostSource is null
                ? "，宿主主题：未检测到（用内置 Dark 作基线）"
                : $"，宿主主题：{classic.Name}（{classic.HostSource}）";
        }
        themeLog += palette.ImagePath is null
            ? "，无背景图"
            : $"，含背景图，壁纸焦点 {palette.WallpaperFocusX:0.00}/{palette.WallpaperFocusY:0.00}";
        if (workersPack is not null)
            themeLog += $"，工作台包 {workersPalette.Name}（workersUiTheme）";
        else if (CoaxPalette.IsBuiltinId(workersPalette.Id) && workersPalette.Id != palette.Id)
            themeLog += $"，工作台内置 {(workersPalette.Dark ? "Dark" : "Light")}（{workersPalette.Id}）";
        else
            themeLog += "，工作台跟随侧栏主题";

        return new ThemeFrame
        {
            PackNames = packNames,
            SelectedPackName = pack?.Name,
            Pack = pack,
            WorkersPack = workersPack,
            Palette = palette,
            WorkersPalette = workersPalette,
            Weight = weight,
            ChromeOpacity = chromeOpacity,
            ChromeBlur = chromeBlur,
            WorkersWashBrush = WashGradient(workersPalette.Background),
            WorkersBgBrush = new SolidColorBrush(workersPalette.Background),
            Log = themeLog,
        };
    }

    /// <summary>内置主题解析：只构造内存色板，不做任何磁盘访问。</summary>
    private ThemeFrame ResolveBuiltin(CoaxPalette builtin, string workersName, double weight,
        double chromeOpacity, int chromeBlur)
    {
        StartTrace.Mark("theme.resolve.builtin");
        var palette = builtin with { ChromeOpacity = chromeOpacity, ChromeBlurPx = chromeBlur };
        // 内置主题不加载外部工作台包：workersUiTheme 是内置 id 时用该内置项，否则跟随主主题。
        var workersPalette = CoaxPalette.TryGetBuiltin(workersName, out var builtinWorkers)
            ? builtinWorkers with { ChromeOpacity = chromeOpacity, ChromeBlurPx = chromeBlur }
            : palette;

        var log = $"主题包：内置 {(builtin.Dark ? "Dark" : "Light")}（{builtin.Id}，纯内存色板，无壁纸）";
        if (workersPalette.Id == palette.Id)
        {
            log += "，工作台跟随侧栏主题";
            if (!string.IsNullOrWhiteSpace(workersName))
                log += "（内置路径不加载外部 workersUiTheme 包）";
        }
        else
        {
            log += $"，工作台内置 {(workersPalette.Dark ? "Dark" : "Light")}（{workersPalette.Id}）";
        }

        return new ThemeFrame
        {
            PackNames = ThemePacks.ToArray(),
            SelectedPackName = null,
            Palette = palette,
            WorkersPalette = workersPalette,
            Weight = weight,
            ChromeOpacity = chromeOpacity,
            ChromeBlur = chromeBlur,
            WorkersWashBrush = WashGradient(workersPalette.Background),
            WorkersBgBrush = new SolidColorBrush(workersPalette.Background),
            Log = log,
        };
    }

    private static ThemePack? FindPack(IReadOnlyList<ThemePack> packs, string key) =>
        packs.FirstOrDefault(p => string.Equals(p.Id, key, StringComparison.OrdinalIgnoreCase))
        ?? packs.FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>把解析结果灌进这份共享对象；应用级资源（Application.Current）整进程只写一次。</summary>
    private void Adopt(ThemeFrame frame, bool defer, Action<string>? announce)
    {
        void Apply()
        {
            var themeClock = Stopwatch.StartNew();
            if (!frame.AppliedToApp && Application.Current is { } app)
            {
                frame.Palette.Apply(app);
                frame.AppliedToApp = true;
            }
            // 工作台子树整体改用工作台主题包：宿主把它挂到工作台面板的 Resources 上。
            frame.WorkersResources ??= BuildWorkersResources(frame.WorkersPalette);
            SyncPackList(frame.PackNames, frame.SelectedPackName);
            WorkersResources = frame.WorkersResources;
            ThemeId = frame.Palette.Id;
            ThemeTitle = frame.Palette.Title;
            ThemeSubtitle = frame.Palette.SubtitleText;
            WallpaperPath = frame.Palette.ImagePath;
            _wallpaperFocusX = frame.Palette.WallpaperFocusX;
            _wallpaperFocusY = frame.Palette.WallpaperFocusY;
            StartTrace.Mark($"theme.apply.props {themeClock.Elapsed.TotalMilliseconds:0.00}");
            ApplyChatWallpaper(frame.Palette.ImagePath);
            UpdateChatWallpaperGeometry(_wallpaperViewport);
            StartTrace.Mark($"theme.apply.chatwall {themeClock.Elapsed.TotalMilliseconds:0.00}");
            ImageWeight = frame.Weight;
            ChromeBlur = frame.ChromeBlur;
            WallpaperOpacity = frame.Palette.ImagePath is null ? 0.0 : frame.Weight;
            WallpaperWashOpacity = frame.Palette.ImagePath is null ? 0.0 : frame.Weight * 0.55;
            ApplyWorkersWallpaper(frame.WorkersPalette.ImagePath);
            _workersFocusX = frame.WorkersPalette.WallpaperFocusX;
            _workersFocusY = frame.WorkersPalette.WallpaperFocusY;
            WorkersWallpaperOpacity = frame.WorkersPalette.ImagePath is null ? 0.0 : frame.Weight;
            WorkersWallpaperWashOpacity = frame.WorkersPalette.ImagePath is null ? 0.0 : frame.Weight * 0.55;
            UpdateMainWallpaperGeometry(_workersViewport);
            StartTrace.Mark($"theme.apply.workerswall {themeClock.Elapsed.TotalMilliseconds:0.00}");
            WorkersWashBrush = frame.WorkersWashBrush;
            WorkersBgBrush = frame.WorkersBgBrush;
            // 终端只出现在右栏：默认字色跟工作台主题包（第二主题）的前景，而不是窗口级那份。
            TerminalThemeDefaults.SetForeground(UiColor.FromColor(frame.WorkersPalette.Text));
            frame.Adopted = true;
            ApplyVersion++;
            RaiseThemeApplied();
            announce?.Invoke(frame.Log);
        }
        if (defer)
        {
            try
            {
                Ui.Post(Apply);
            }
            catch (Exception)
            {
                // 调度器不可用（关闭中）：同步尝试一次，避免主题应用被中断。
                Apply();
            }
        }
        else
        {
            Apply();
        }
    }

    /// <summary>主题落定通知：非 UI 线程经 Ui.Post 投递；逐个订阅者隔离异常，不影响 announce。</summary>
    private void RaiseThemeApplied()
    {
        var handlers = ThemeApplied;
        if (handlers is null) return;
        if (!Ui.CheckAccess())
        {
            try
            {
                Ui.Post(() => NotifyThemeSubscribers(handlers));
                return;
            }
            catch (Exception)
            {
                // 调度器不可用：退回当前线程同步通知，仍然逐个隔离。
            }
        }
        NotifyThemeSubscribers(handlers);
    }

    /// <summary>测试缝：逐个通知主题订阅者，单个异常不中断其余订阅者。</summary>
    internal static void NotifyThemeSubscribers(Action? handlers)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex)
            {
                StartTrace.Mark($"theme.applied.subscriber.fail {ex.GetType().Name}");
            }
        }
    }

    private static IResourceDictionary BuildWorkersResources(CoaxPalette workersPalette)
    {
        var workersRes = new ResourceDictionary();
        workersPalette.Apply(workersRes);
        return workersRes;
    }

    /// <summary>
    /// 复刻 nx 的壁纸摆位。Avalonia 没有 background-position，等价做法是先算出「覆盖视口时
    /// 真正可见的那块源图矩形」（宽高比与视口一致），交给 <see cref="ImageBrush.SourceRect"/>，
    /// 再用 Fill 拉满视口；可见矩形左上角的溢出分配比例即 CSS 的 focusX/focusY。
    /// 视口变化（窗口缩放）要重算，故由宿主在 SizeChanged 里回调。
    /// </summary>
    public void UpdateChatWallpaperGeometry(Size viewport)
    {
        if (viewport.Width > 0 && viewport.Height > 0) _wallpaperViewport = viewport;
        WallpaperBrush = CoverBrush(Wallpaper, _wallpaperViewport, _wallpaperFocusX, _wallpaperFocusY);
    }

    /// <summary>视图回调只带两个标量时走这里（ViewModel 不引用 Avalonia 的 <c>Size</c>）。</summary>
    public void UpdateChatWallpaperGeometry(double width, double height) =>
        UpdateChatWallpaperGeometry(new Size(width, height));

    /// <summary>
    /// 主区（编辑器区）壁纸的视口：右侧所有面板（文件 / 终端 / 检查器 / 工作台）共用一张
    /// <c>theme.workersUiTheme</c> 背景图，cover 摆位对齐主区矩形 —— 对标 ChatACP 原版里
    /// 编辑器 webview 独立挂壁纸、侧栏 webview 独立挂壁纸的规则。
    /// </summary>
    public void UpdateMainWallpaperGeometry(Size viewport)
    {
        if (viewport.Width > 0 && viewport.Height > 0) _workersViewport = viewport;
        WorkersWallpaperBrush = CoverBrush(WorkersWallpaper, _workersViewport, _workersFocusX, _workersFocusY);
    }

    /// <summary>视图回调只带两个标量时走这里（ViewModel 不引用 Avalonia 的 <c>Size</c>）。</summary>
    public void UpdateMainWallpaperGeometry(double width, double height) =>
        UpdateMainWallpaperGeometry(new Size(width, height));

    /// <summary>
    /// 与 <c>CoaxWashBrush</c> 同一配方（apply.ts::backgroundLayerCss 的 body::before 洗色），
    /// 供主区壁纸层取工作台主题包的底色。
    /// </summary>
    private static LinearGradientBrush WashGradient(Color bg)
    {
        Color WithAlpha(double a) =>
            Color.FromArgb((byte)Math.Round(255 * Math.Clamp(a, 0, 1)), bg.R, bg.G, bg.B);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(WithAlpha(0.45), 0),
                new GradientStop(WithAlpha(0.12), 0.45),
                new GradientStop(WithAlpha(0.0), 1),
            },
        };
    }

    private static ImageBrush? CoverBrush(Bitmap? bitmap, Size viewport, double focusX, double focusY)
    {
        if (bitmap is null || viewport.Width <= 0 || viewport.Height <= 0) return null;
        double iw = bitmap.PixelSize.Width, ih = bitmap.PixelSize.Height;
        if (iw <= 0 || ih <= 0) return null;

        var scale = Math.Max(viewport.Width / iw, viewport.Height / ih);
        var sw = Math.Clamp(viewport.Width / (iw * scale), 0.0001, 1);
        var sh = Math.Clamp(viewport.Height / (ih * scale), 0.0001, 1);
        var sx = Math.Clamp(focusX * (1 - sw), 0, 1 - sw);
        var sy = Math.Clamp(focusY * (1 - sh), 0, 1 - sh);

        return new ImageBrush(bitmap)
        {
            Stretch = Stretch.Fill,
            SourceRect = new RelativeRect(sx, sy, sw, sh, RelativeUnit.Relative),
            DestinationRect = new RelativeRect(0, 0, 1, 1, RelativeUnit.Relative),
        };
    }

    /// <summary>
    /// 读背景图。nx 的 `backdrop-filter` 只模糊页头/输入壳**自己的背板**，页面壁纸本身是清晰的；
    /// 早前版本把整张图预缩到 160px 宽当「全局柔化」，等于把页面壁纸也糊掉了
    /// （参考侧栏透出的壁纸有明确纹理，1/9 宽放大后只剩色块）。这里按窗口量级解码，
    /// 摆位交给 <see cref="UpdateChatWallpaperGeometry"/>。
    /// </summary>
    private static Bitmap? LoadBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, 1440);
        }
        catch
        {
            try { return new Bitmap(path); }
            catch { return null; }
        }
    }

    // 壁纸解码移出 UI 线程：主题包图片可达数 MB，首帧不再等它；代际号丢掉过期结果。
    // 解码结果按路径进进程级缓存：切工作区不新建主题对象，壁纸还是同一张图，不该再解一遍。
    private int _chatWallpaperGeneration;
    private int _workersWallpaperGeneration;
    private string? _workersWallpaperPath;

    private void ApplyChatWallpaper(string? path)
    {
        var generation = ++_chatWallpaperGeneration;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Wallpaper = null;
            UpdateChatWallpaperGeometry(_wallpaperViewport);
            TrimWallpaperCache(keepPath: null);
            return;
        }
        if (CachedWallpaper(path) is { } cached)
        {
            Wallpaper = cached;
            UpdateChatWallpaperGeometry(_wallpaperViewport);
            TrimWallpaperCache(keepPath: path);
            return;
        }
        _ = DecodeWallpaperAsync(path, bitmap =>
        {
            if (generation != _chatWallpaperGeneration)
            {
                // 过期解码结果不入缓存 / 不贴壁纸，但仍按当前壁纸修剪一次缓存。
                TrimWallpaperCache(keepPath: WallpaperPath);
                return;
            }
            if (bitmap is not null) CacheWallpaper(path, bitmap);
            Wallpaper = bitmap;
            UpdateChatWallpaperGeometry(_wallpaperViewport);
            TrimWallpaperCache(keepPath: bitmap is null ? null : path);
            StartTrace.Mark("wallpaper.chat.decoded");
        });
    }

    private void ApplyWorkersWallpaper(string? path)
    {
        var generation = ++_workersWallpaperGeneration;
        _workersWallpaperPath = path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            WorkersWallpaper = null;
            UpdateMainWallpaperGeometry(_workersViewport);
            TrimWallpaperCache(keepPath: null);
            return;
        }
        if (CachedWallpaper(path) is { } cached)
        {
            WorkersWallpaper = cached;
            UpdateMainWallpaperGeometry(_workersViewport);
            TrimWallpaperCache(keepPath: path);
            return;
        }
        _ = DecodeWallpaperAsync(path, bitmap =>
        {
            if (generation != _workersWallpaperGeneration)
            {
                // 过期解码结果不入缓存 / 不贴壁纸，但仍按当前壁纸修剪一次缓存。
                TrimWallpaperCache(keepPath: _workersWallpaperPath);
                return;
            }
            if (bitmap is not null) CacheWallpaper(path, bitmap);
            WorkersWallpaper = bitmap;
            UpdateMainWallpaperGeometry(_workersViewport);
            TrimWallpaperCache(keepPath: bitmap is null ? null : path);
            StartTrace.Mark("wallpaper.workers.decoded");
        });
    }

    /// <summary>缓存命中并把该路径提到最近使用。</summary>
    private static Bitmap? CachedWallpaper(string path)
    {
        if (!WallpaperCache.TryGetValue(path, out var bitmap)) return null;
        WallpaperOrder.Remove(path);
        WallpaperOrder.Add(path);
        return bitmap;
    }

    /// <summary>写入缓存；同路径重复解码时替换旧位图并延后释放旧值。</summary>
    private void CacheWallpaper(string path, Bitmap bitmap)
    {
        if (WallpaperCache.TryGetValue(path, out var previous) && !ReferenceEquals(previous, bitmap))
        {
            WallpaperOrder.Remove(path);
            WallpaperCache.Remove(path);
            RetireWallpaper(previous);
        }
        WallpaperCache[path] = bitmap;
        WallpaperOrder.Remove(path);
        WallpaperOrder.Add(path);
        TrimWallpaperCache(keepPath: path);
    }

    /// <summary>
    /// 淘汰最久未用且已离场的壁纸：当前两层正在用的与 <paramref name="keepPath"/> 保留，
    /// 真被淘汰的位图延后一拍释放。
    /// </summary>
    private void TrimWallpaperCache(string? keepPath)
    {
        while (WallpaperOrder.Count > WallpaperCacheLimit)
        {
            var evictIndex = -1;
            for (var i = 0; i < WallpaperOrder.Count; i++)
            {
                var key = WallpaperOrder[i];
                if (string.Equals(key, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!WallpaperCache.TryGetValue(key, out var bitmap))
                {
                    evictIndex = i;
                    break;
                }
                if (ReferenceEquals(bitmap, Wallpaper) || ReferenceEquals(bitmap, WorkersWallpaper)) continue;
                evictIndex = i;
                break;
            }
            if (evictIndex < 0) return;
            var oldest = WallpaperOrder[evictIndex];
            WallpaperOrder.RemoveAt(evictIndex);
            if (WallpaperCache.Remove(oldest, out var evicted))
                RetireWallpaper(evicted);
        }
    }

    /// <summary>
    /// 延后一拍 Dispose：等属性绑定与当前帧替换完成后再释放，避免渲染线程仍采样旧位图；
    /// 若位图又回到当前壁纸或缓存里则跳过释放。
    /// </summary>
    private void RetireWallpaper(Bitmap bitmap)
    {
        if (!_wallpaperRetired.Add(bitmap)) return;
        void Release()
        {
            _wallpaperRetired.Remove(bitmap);
            if (ReferenceEquals(bitmap, Wallpaper) || ReferenceEquals(bitmap, WorkersWallpaper)) return;
            // 画刷源可能仍绑定在可视树上：取不到当前画刷 / Source 时按仍在引用处理。
            if (BrushUsesBitmap(WallpaperBrush, bitmap) || BrushUsesBitmap(WorkersWallpaperBrush, bitmap)) return;
            foreach (var cached in WallpaperCache.Values)
                if (ReferenceEquals(cached, bitmap)) return;
            // 无法确认渲染线程 / 绑定已完全脱离时宁可保留不释放，避免画面采样已 Dispose 的位图。
            bitmap.Dispose();
        }
        try
        {
            Ui.Post(Release, UiDispatchPriority.Background);
        }
        catch (Exception)
        {
            // 调度器不可用（关闭中）：保留在延迟列表里不释放，避免中断主题应用。
        }
    }

    private static bool BrushUsesBitmap(ImageBrush? brush, Bitmap bitmap)
    {
        try
        {
            return brush is not null && ReferenceEquals(brush.Source, bitmap);
        }
        catch (Exception)
        {
            // 画刷状态不可取得：按仍在引用处理，宁可保留不释放。
            return true;
        }
    }

    private static async Task DecodeWallpaperAsync(string path, Action<Bitmap?> apply)
    {
        var bitmap = await Task.Run(() => LoadBitmap(path)).ConfigureAwait(true);
        apply(bitmap);
    }
}
