using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Coax.Desktop.Services;

/// <summary>
/// 对标 ChatACP <c>next.css</c> 的主题桥：把主题包的颜色算成 Avalonia 资源。
///
/// ChatACP 用 CSS <c>color-mix</c> 现场混色（用户气泡 = 成功色 24% 叠在页面上、
/// 助手气泡 = 面板色 42% 叠加……）。Avalonia 没有 color-mix，因此这些混色在
/// <see cref="Apply"/> 里预计算成 <c>SolidColorBrush</c>，键名与用途一一对应，
/// 换主题只需重新应用一次。
/// </summary>
public sealed record CoaxPalette(
    string Id,
    string Name,
    string? Subtitle,
    bool Dark,
    Color Background,
    Color Panel,
    Color PanelAlt,
    Color Accent,
    Color AccentAlt,
    Color Secondary,
    Color Highlight,
    Color Text,
    Color Muted,
    Color Line,
    string? ImagePath,
    // nx 的 chrome 玻璃参数（agents.json 的 theme.chromeOpacity / theme.chromeBlur，
    // 经 `--chatacp-chrome-opacity-pct` / `--chatacp-chrome-blur` 注入）：
    // 页头 / 输入壳 / 侧栏导航的底色都是 color-mix(chrome-fill N%, transparent)。
    double ChromeOpacity = 0.55,
    double ChromeBlurPx = 16,
    // nx `apply.ts` 的壁纸摆位（包 `art.focusX/focusY`，缺省 .62/.45），
    // 等价 CSS `background-position: focusX% focusY%`。
    double WallpaperFocusX = 0.62,
    double WallpaperFocusY = 0.45,
    // ── 宿主（VSCode）主题令牌 ──
    // nx 的 `--nx-*` 全部取自宿主主题（editor/sideBar/input/panel.border/focusBorder…），
    // 主题包只按 imageWeight 在其上叠一层 tint。桌面端没有 VSCode 内建令牌，因此由
    // VSCodeThemeService 读用户当前主题注入；宿主不可得时为 null（用内置语义色）。
    Color? SelectionInactive = null,   // editor.inactiveSelectionBackground（助手气泡底）
    Color? TextSelection = null,       // editor.selectionBackground（正文选中带）
    Color? OkColor = null,             // testing.iconPassed
    Color? WarnColor = null,           // editorWarning.foreground
    Color? ErrColor = null,            // errorForeground
    Color? RunningColor = null,        // charts.blue
    Color? PurpleColor = null,         // charts.purple
    string? HostSource = null,         // 宿主主题来源（设置面板与主题日志里显示）
    // 代码高亮 / 行内代码 / 文件引用 / 铃铛 / 下拉箭头：默认取 VSCode Dark+ 取值，
    // 内置 Light 主题显式覆盖成浅色底上可读的取值。
    Color? TokKeyword = null,
    Color? TokString = null,
    Color? TokComment = null,
    Color? TokNumber = null,
    Color? TokSymbol = null,
    Color? TokType = null,
    Color? InlineCodeColor = null,
    Color? FileRefColor = null,
    Color? BellColor = null,
    Color? SelectChevronColor = null)
{
    /// <summary>内置 Dark 的保留 id（写回 agents.json 的 theme.uiTheme）。</summary>
    public const string DarkId = "coax-dark";

    /// <summary>内置 Light 的保留 id（写回 agents.json 的 theme.uiTheme）。</summary>
    public const string LightId = "coax-light";

    /// <summary>内置 Dark：纯内存构造的默认深色主题（沿用原 Fallback 色值）。</summary>
    public static CoaxPalette BuiltinDark { get; } = new(
        DarkId,
        "Coax Dark",
        "内置 Dark 主题",
        true,
        Color.Parse("#1b1d22"),
        Color.Parse("#212429"),
        Color.Parse("#2a2e35"),
        Color.Parse("#0e7ad4"),
        Color.Parse("#1a8ad4"),
        Color.Parse("#3794ff"),
        Color.Parse("#3794ff"),
        Color.Parse("#d4d7dd"),
        Color.Parse("#9aa1ad"),
        Color.Parse("#33373f"),
        null);

    /// <summary>
    /// 内置 Light：纯内存构造的默认浅色主题（对标 ZCode 的 pierre-light 基线）。
    /// 页面底、面板、次要面板按参考调研取冷灰阶梯（不过亮），字段/卡片/选中态各自成形；
    /// 主文本、次级文本、占位与语义色对页面/面板/字段底均校准到 4.5:1 以上。
    /// </summary>
    public static CoaxPalette BuiltinLight { get; } = new(
        LightId,
        "Coax Light",
        "内置 Light 主题",
        false,
        Color.Parse("#f6f7f9"),
        Color.Parse("#eef0f4"),
        Color.Parse("#e7eaef"),
        Color.Parse("#08529f"),
        Color.Parse("#07498f"),
        Color.Parse("#08529f"),
        Color.Parse("#dbe8f8"),
        Color.Parse("#1b1f24"),
        Color.Parse("#58616d"),
        Color.Parse("#c2cbd7"),
        null,
        SelectionInactive: Color.Parse("#e9edf2"),
        TextSelection: Color.Parse("#b8d9fa"),
        OkColor: Color.Parse("#11602a"),
        WarnColor: Color.Parse("#754b00"),
        ErrColor: Color.Parse("#83121a"),
        RunningColor: Color.Parse("#0758b9"),
        PurpleColor: Color.Parse("#6f41c4"),
        TokKeyword: Color.Parse("#0000ff"),
        TokString: Color.Parse("#a31515"),
        TokComment: Color.Parse("#007a33"),
        TokNumber: Color.Parse("#086f4a"),
        TokSymbol: Color.Parse("#795e26"),
        TokType: Color.Parse("#1b6f86"),
        InlineCodeColor: Color.Parse("#a31515"),
        FileRefColor: Color.Parse("#0451a5"),
        BellColor: Color.Parse("#754b00"),
        SelectChevronColor: Color.Parse("#58616d"));

    /// <summary>无主题包时的默认外观（内置 Dark）。</summary>
    public static CoaxPalette Fallback => BuiltinDark;

    /// <summary>保留 id → 内置色板；不从磁盘读任何包。</summary>
    public static bool TryGetBuiltin(string? id, out CoaxPalette palette)
    {
        if (string.Equals(id?.Trim(), DarkId, StringComparison.OrdinalIgnoreCase))
        {
            palette = BuiltinDark;
            return true;
        }
        if (string.Equals(id?.Trim(), LightId, StringComparison.OrdinalIgnoreCase))
        {
            palette = BuiltinLight;
            return true;
        }
        palette = null!;
        return false;
    }

    /// <summary>是否为内置主题保留 id（coax-dark / coax-light）。</summary>
    public static bool IsBuiltinId(string? id) => TryGetBuiltin(id, out _);

    /// <summary>
    /// 用 VSCode 宿主主题令牌构造「经典」基线色板：nx `:root`（样式表开头）的取色口径是
    /// <c>--nx-bg = --chatacp-mix-bg（经典态回退到 sideBar.background，再退 editor.background）</c>、
    /// <c>--nx-panel = sideBar.background</c>、<c>--nx-panel-alt = input.background</c>、
    /// <c>--nx-fg = foreground</c>、<c>--nx-muted = descriptionForeground</c>、
    /// <c>--nx-line = panel.border</c>、<c>--nx-accent = focusBorder</c>。没有宿主
    /// （未装 VSCode / 主题不可解析）时退回 <see cref="Fallback"/>。
    /// </summary>
    public static CoaxPalette FromHost(HostTheme host) => new(
        "vscode-host",
        host.Name,
        "宿主主题",
        host.Dark,
        host.Background,
        host.Panel,
        host.PanelAlt,
        host.Accent,
        host.AccentAlt,
        host.Secondary,
        host.Highlight,
        host.Text,
        host.Muted,
        host.Line,
        null,
        SelectionInactive: host.SelectionInactive,
        TextSelection: host.EditorSelection,
        OkColor: host.Ok,
        WarnColor: host.Warn,
        ErrColor: host.Err,
        RunningColor: host.Running,
        PurpleColor: host.Purple,
        HostSource: host.Source);

    // 与 ChatACP 同源的语义色（VS Code charts / testing tokens）。
    public static Color Ok => Color.Parse("#3fb950");
    public static Color Err => Color.Parse("#f85149");
    public static Color Warn => Color.Parse("#d29922");
    public static Color Running => Color.Parse("#2f81f7");
    public static Color Purple => Color.Parse("#a371f7");

    /// <summary>上下文压缩橙（ChatACP <c>--nx-compact</c> = VSCode charts.orange，默认 #d18616）。</summary>
    public static Color Compact => Color.Parse("#d18616");

    /// <summary>
    /// 助手气泡底：nx `.next-app .msg.assistant{background:color-mix(editor-inactiveSelectionBackground 42%,transparent)}`。
    /// 宿主不可得时用 VSCode 注册表默认的选中色底 #3a3d41（不透明，等效 alpha 走满 42%）。
    /// </summary>
    public Color SelectionInactiveColor => SelectionInactive ?? Color.Parse("#3a3d41");

    /// <summary>
    /// 正文选中带：ChatACP `.md-body *::selection{background:color-mix(editor.selectionBackground 80%,transparent)}`。
    /// 源色可能自带 alpha，<see cref="Alpha"/> 会把它一并乘进 80%。
    /// </summary>
    public Color TextSelectionColor => TextSelection ?? Color.Parse("#264f78");

    /// <summary>成功色：宿主主题的 <c>testing.iconPassed</c>（注册表默认 #73c991）。</summary>
    public Color OkValue => OkColor ?? Ok;

    /// <summary>警示色：宿主主题的 <c>editorWarning.foreground</c>（注册表默认 #cca700）。</summary>
    public Color WarnValue => WarnColor ?? Warn;

    /// <summary>错误色：宿主主题的 <c>errorForeground</c>（注册表默认 #f48771）。</summary>
    public Color ErrValue => ErrColor ?? Err;

    /// <summary>运行色：宿主主题的 <c>charts.blue</c>（注册表默认 #59a4f9）。</summary>
    public Color RunningValue => RunningColor ?? Running;

    /// <summary>强调紫：宿主主题的 <c>charts.purple</c>（注册表默认 #b180d7）。</summary>
    public Color PurpleValue => PurpleColor ?? Purple;

    private static readonly Color DarkTokKeyword = Color.Parse("#569cd6");
    private static readonly Color DarkTokString = Color.Parse("#ce9178");
    private static readonly Color DarkTokComment = Color.Parse("#6a9955");
    private static readonly Color DarkTokNumber = Color.Parse("#b5cea8");
    private static readonly Color DarkTokSymbol = Color.Parse("#dcdcaa");
    private static readonly Color DarkTokType = Color.Parse("#4ec9b0");
    private static readonly Color DarkInlineCode = Color.Parse("#cc9962");
    private static readonly Color DarkFileRef = Color.Parse("#6db0f1");
    private static readonly Color DarkBell = Color.Parse("#e5c07b");
    private static readonly Color DarkSelectChevron = Color.FromRgb(0x81, 0x85, 0x8C);
    private static readonly Color LightCompact = Color.Parse("#965400");

    public Color TokKeywordValue => TokKeyword ?? DarkTokKeyword;
    public Color TokStringValue => TokString ?? DarkTokString;
    public Color TokCommentValue => TokComment ?? DarkTokComment;
    public Color TokNumberValue => TokNumber ?? DarkTokNumber;
    public Color TokSymbolValue => TokSymbol ?? DarkTokSymbol;
    public Color TokTypeValue => TokType ?? DarkTokType;
    public Color InlineCodeValue => InlineCodeColor ?? DarkInlineCode;
    public Color FileRefValue => FileRefColor ?? DarkFileRef;
    public Color BellValue => BellColor ?? DarkBell;
    public Color SelectChevronValue => SelectChevronColor ?? DarkSelectChevron;

    public string Title => Name;

    public string SubtitleText => string.IsNullOrWhiteSpace(Subtitle) ? "Grok Build 桌面版" : Subtitle!;

    /// <summary>按 <c>a*(1-t) + b*t</c> 混色。</summary>
    public static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    /// <summary>
    /// 把半透明色叠在不透明底色上（等价 CSS 的 <c>color-mix(C N%, 底色)</c> 落到页面底色）。
    /// CSS 的百分比是乘在源色自身的 alpha 上：源色本来半透明（主题包里 <c>panel</c>/<c>line</c>
    /// 常用 <c>#RRGGBBAA</c>）时，<c>color-mix(line 90%, transparent)</c> 的等效 alpha 是
    /// <c>line.A × 0.90</c>，因此这里同样先乘源 alpha 再混色。
    /// </summary>
    public Color Over(Color top, double alpha, Color backdrop) =>
        Mix(backdrop, Color.FromArgb(255, top.R, top.G, top.B), Math.Clamp(alpha * (top.A / 255.0), 0, 1));

    /// <summary>等价 <c>color-mix(in srgb, C N%, transparent)</c>：alpha = C 自身 alpha × N。</summary>
    public Color Alpha(Color c, double alpha) =>
        Color.FromArgb((byte)Math.Round(255 * Math.Clamp(alpha * (c.A / 255.0), 0, 1)), c.R, c.G, c.B);

    public double Luminance => (0.2126 * Text.R + 0.7152 * Text.G + 0.0722 * Text.B) / 255.0;

    /// <summary>整窗资源：写到 <c>Application.Resources</c>，窗口下所有子树共用。</summary>
    public void Apply(Application app)
    {
        // 先写进无 owner 的临时字典，再统一比较并批量提交，避免上百个键逐个触发全树重解析。
        var tmp = new ResourceDictionary();
        Apply(tmp);
        var res = app.Resources;
        var changed = new List<(object Key, object? Value)>();
        foreach (var (key, value) in tmp)
        {
            if (res.TryGetResource(key, null, out var current) && PaletteValueEquals(current, value))
                continue;
            changed.Add((key, value));
        }

        if (changed.Count > 0)
        {
            // SetItems 合并写入整批键，只触发 1 次 ResourcesChanged，避免逐键全树重解析。
            if (app.Resources is ResourceDictionary dict)
            {
                dict.SetItems(changed.Select(item => new KeyValuePair<object, object?>(item.Key, item.Value)));
            }
            else
            {
                foreach (var (key, value) in changed) res[key] = value;
            }
        }

        // Semi 的控件别名由 StaticResource 冻结在加载时的主题字典上；切到 Light 变体后
        // Semi 控件的基础资源（阴影、字号外尺寸等）也跟随亮色，不能只靠覆盖 SemiColor*。
        var variant = Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        if (!Equals(app.RequestedThemeVariant, variant)) app.RequestedThemeVariant = variant;
    }

    private static bool PaletteValueEquals(object? current, object? value)
    {
        if (ReferenceEquals(current, value)) return true;
        if (current is null || value is null) return false;

        if (current is SolidColorBrush currentBrush && value is SolidColorBrush valueBrush)
            return currentBrush.Color == valueBrush.Color &&
                   currentBrush.Opacity.Equals(valueBrush.Opacity);
        if (current is LinearGradientBrush currentLinear && value is LinearGradientBrush valueLinear)
        {
            return currentLinear.StartPoint == valueLinear.StartPoint &&
                   currentLinear.EndPoint == valueLinear.EndPoint &&
                   currentLinear.SpreadMethod == valueLinear.SpreadMethod &&
                   currentLinear.Opacity.Equals(valueLinear.Opacity) &&
                   GradientStopsEqual(currentLinear.GradientStops, valueLinear.GradientStops);
        }
        if (current is RadialGradientBrush currentRadial && value is RadialGradientBrush valueRadial)
        {
            return currentRadial.Center == valueRadial.Center &&
                   currentRadial.GradientOrigin == valueRadial.GradientOrigin &&
                   currentRadial.RadiusX.Equals(valueRadial.RadiusX) &&
                   currentRadial.RadiusY.Equals(valueRadial.RadiusY) &&
                   currentRadial.SpreadMethod == valueRadial.SpreadMethod &&
                   currentRadial.Opacity.Equals(valueRadial.Opacity) &&
                   GradientStopsEqual(currentRadial.GradientStops, valueRadial.GradientStops);
        }
        return current.Equals(value);
    }

    private static bool GradientStopsEqual(GradientStops? a, GradientStops? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var left = a[i];
            var right = b[i];
            if (left.Color != right.Color || !left.Offset.Equals(right.Offset)) return false;
        }
        return true;
    }

    /// <summary>
    /// 写到指定资源字典。工作台子树挂自己的字典（对应 nx 的 <c>theme.workersUiTheme</c>：
    /// Workers webview 与侧栏各持一个主题包，颜色与背景图互不影响）。
    /// </summary>
    public void Apply(IResourceDictionary res)
    {
        var bg = Background;

        void B(string key, Color c) => res[key] = new SolidColorBrush(c);
        void S(string key, string s) => res[key] = s;
        void D(string key, double d) => res[key] = d;

        B("CoaxBg", bg);
        B("CoaxPanel", Panel);
        B("CoaxPanelAlt", PanelAlt);
        B("CoaxFg", Text);
        B("CoaxMuted", Muted);
        B("CoaxLine", Line);
        // 控件轮廓用强描边：亮色按 Line 向 Muted 混 70%（对字段底 ≥3:1），暗色保持既有 Line 档位。
        B("CoaxLineStrong", Dark ? Line : Mix(Line, Muted, 0.70));
        // 输入框悬停/聚焦描边：亮色聚焦保持实 Accent，暗色沿用既有 Line / Accent45 观感。
        B("CoaxInputHoverBorder", Dark ? Line : Mix(Line, Muted, 0.85));
        B("CoaxInputFocusBorder", Dark ? Over(Accent, 0.45, bg) : Accent);
        B("CoaxAccent", Accent);
        B("CoaxAccentAlt", AccentAlt);
        B("CoaxSecondary", Secondary);
        B("CoaxHighlight", Highlight);
        var accentFg = LuminanceOf(Accent) > 0.6 ? Color.Parse("#101216") : Colors.White;
        B("CoaxAccentFg", accentFg);

        B("CoaxOk", OkValue);
        B("CoaxErr", ErrValue);
        // 页面错误态（PagePanels / 顶层四页）：此前引用了这两个键但色板里没有，DynamicResource
        // 静默失配导致错误条既无底色也不变红。
        B("CoaxDanger", ErrValue);
        B("CoaxDanger16", Alpha(ErrValue, 0.16));
        B("CoaxWarn", WarnValue);
        B("CoaxRunning", RunningValue);
        B("CoaxPurple", PurpleValue);

        // 主从工作区（Master-Worker）标识色：沿用紫色语义但独立成组 token，
        // 侧栏整组底色 / 左侧强调条 / 实心 MW 徽章与会话槽位徽章都走这一组。
        var mwAccent = PurpleValue;
        B("CoaxMwAccent", mwAccent);
        B("CoaxMwAccentFg", BestContrastForeground(mwAccent));
        B("CoaxMwGroupBg", Alpha(mwAccent, Dark ? 0.16 : 0.11));
        B("CoaxMwGroupBgActive", Alpha(mwAccent, Dark ? 0.26 : 0.18));
        B("CoaxMwGroupBorder", Alpha(mwAccent, Dark ? 0.50 : 0.42));
        B("CoaxMwWorkerBg", Alpha(mwAccent, Dark ? 0.28 : 0.14));
        B("CoaxMwWorkerBorder", Alpha(mwAccent, Dark ? 0.65 : 0.50));
        B("CoaxMwText", Mix(mwAccent, Text, Dark ? 0.35 : 0.25));

        // 上下文压缩卡（ChatACP `.compaction-*`：橙色强调边 + 顶部 7% 渐变）。
        var compact = Dark ? Compact : LightCompact;
        B("CoaxCompact", compact);
        B("CoaxCompactBrush", compact);
        B("CoaxCompactEdge", Alpha(compact, 0.80));
        B("CoaxCompactLine", Alpha(compact, 0.30));
        B("CoaxCompactHair", Alpha(compact, 0.22));
        B("CoaxCompactWash", Alpha(compact, 0.07));
        // 渐变停靠点的 Color 属性要 Color 值，DynamicResource 传画笔会 InvalidCastException。
        res["CoaxCompactWashColor"] = Alpha(compact, 0.07);
        B("CoaxCompactTitle", Mix(compact, Text, 0.22));
        B("CoaxCompactFade", Mix(compact, Text, 0.40));
        B("CoaxCompactBody", Alpha(Text, 0.04));
        // 卡片底色：ChatACP `color-mix(fg 3%)` 叠在页面底色上，渐变只覆盖上半截。
        B("CoaxCompactBase", Alpha(Text, 0.03));

        // 用户气泡权威 = extension.js 注入的覆盖规则（它排在 nx 样式表之后，且带 !important）：
        //   `.messages .msg.user{background:color-mix(var(--chatacp-mix-accent) 28%,transparent) !important}`
        // nx 自带的 `.next-app .msg.user{background:…--nx-ok 24%…}` 因此不会生效；
        // 参考图实测卡内 rgb(48,51,62) 落在 accent 28%（49,52,63）上，ok 24% 会给 (49,78,60)。
        // 边框仍走 nx 的 `.msg.user{border:1px solid color-mix(--nx-ok 40%,transparent)}`（参考图边缘发绿）。
        // 亮色下用户气泡取更浅的 accent 叠层：28% 时气泡内 muted 文案与紫标签低于 4.5:1。
        B("CoaxUserBg", Dark ? Over(Accent, 0.28, bg) : Over(Accent, 0.16, bg));
        B("CoaxUserBorder", Over(OkValue, 0.40, bg));
        B("CoaxUserLabel", Text);
        // color-mix 会把源色自身的 alpha 一并乘进比例，宿主选中底常带 alpha（#67769660→减半后 0.19），
        // 所以这里用 42% × alpha，而不是固定 42%，否则气泡会比参考图亮 25 级。
        B("CoaxAgentBg", Over(SelectionInactiveColor, SelectionInactiveColor.A / 255.0 * 0.42,
                              Color.FromArgb(255, bg.R, bg.G, bg.B)));
        B("CoaxAgentBorder", Over(Line, 0.70, bg));
        B("CoaxLabel", Dark ? Over(Text, 0.55, bg) : Over(Text, 0.70, bg));
        B("CoaxLink", Mix(Secondary, Text, 0.15));
        // `.msg{box-shadow:0 1px 0 color-mix(in srgb,var(--nx-fg) 4%,transparent)}`：
        // 卡片下沿一条 1px 高光，随主题前景色走，因此存成带 alpha 的 BoxShadows 资源。
        res["CoaxMsgShadow"] = new BoxShadows(new BoxShadow
        {
            OffsetX = 0,
            OffsetY = 1,
            Blur = 0,
            Spread = 0,
            Color = Alpha(Text, 0.04),
        });

        // 工具行 / 卡片 / 变更条 / 输入卡（对应 next.css 各自的 mix 配方）。
        B("CoaxToolBg", Over(Text, 0.035, bg));
        B("CoaxToolBorder", Over(Text, 0.08, bg));
        B("CoaxToolDetailBg", Over(Text, 0.04, bg));
        B("CoaxCardBg", Over(Mix(bg, Accent, 0.08), 1.0, bg));
        B("CoaxCardBorder", Over(Text, 0.14, bg));
        B("CoaxChipBg", Over(Text, 0.18, bg));
        B("CoaxChipBorder", Over(Line, 0.90, bg));
        B("CoaxChangeBg", Over(Text, 0.04, bg));
        B("CoaxChangeBorder", Over(Text, 0.07, bg));
        // nx `.composer-shell{background:color-mix(panel-alt var(--chatacp-chrome-opacity-pct),transparent)}`：
        // 玻璃壳是真半透明（chromeOpacity 0 时整壳透明，只剩 inset 高光与投影），
        // 不能预乘到页面底色上，否则用户设 0 也还是块不透明的板。
        B("CoaxComposerBg", Alpha(PanelAlt, ChromeOpacity));
        // 输入卡的玻璃边缘：卡片四周只有 16 / 18px 的页边距，nx 的三层外投影大部分落在窗口之外被裁掉，
        // 加上半透明底与壁纸混在一起时，卡片的轮廓完全读不出来（实测左缘 x=0..40 的亮度是一条平滑斜坡，
        // 边界处没有台阶）。所以轮廓交给这一道 1px 亮边：主题前景色 16%，深色主题偏亮、浅色主题偏深。
        B("CoaxComposerEdge", Alpha(Text, 0.22));
        B("CoaxRowHoverBg", Over(Text, 0.06, bg));
        B("CoaxMenuBg", Over(Mix(Panel, bg, 0.04), 1.0, bg));
        B("CoaxRailColor", Over(Line, 0.85, bg));
        // 右栏底部状态栏（对标 VS Code statusBar）：条底取 bg / panel 混色，前景比 muted 略亮一档，
        // 图标与文字同色系；所有主题包与右栏第二主题都经 Apply 生成同一组令牌。
        B("CoaxStatusBarBg", Mix(bg, Panel, 0.82));
        B("CoaxStatusBarFg", Mix(Muted, Text, 0.28));
        B("CoaxStatusBarIcon", Mix(Muted, Text, 0.18));
        B("CoaxStatusBarLine", Over(Line, 0.70, bg));
        B("CoaxStatusBarHover", Over(Text, 0.09, bg));

        // next.css 里的次级混色（边框/描边/珠/胶囊），逐个预计算。
        B("CoaxLine55", Over(Line, 0.55, bg));
        B("CoaxLine45", Over(Line, 0.45, bg));
        B("CoaxLine70", Over(Line, 0.70, bg));
        // next.css `.workers-nav`（工作台左栏）：右边线 line 82%；
        // 底色同 chrome 玻璃（`color-mix(panel var(--chatacp-chrome-opacity-pct), transparent)`）。
        B("CoaxLine82", Over(Line, 0.82, bg));
        B("CoaxNavBg", Alpha(Panel, ChromeOpacity));
        // 窄窗手动展开的侧栏盖在中栏上：半透明的 chrome 玻璃会让底下的聊天内容透上来，
        // 覆盖层必须自己是不透光的板（99% panel，留 1% 接住壁纸色调）。
        B("CoaxNavOverlayBg", Over(Panel, 0.99, bg));

        // next.css `.transcript{background:radial-gradient(ellipse 80% 40% at 50% -10%,accent 6%,transparent 70%)}`：
        // Avalonia 无 CSS 渐变函数，用径向画刷按同一圆心/半径复刻（渐隐到全透明）。
        res["CoaxTranscriptGlow"] = new RadialGradientBrush
        {
            GradientOrigin = new RelativePoint(0.5, -0.1, RelativeUnit.Relative),
            Center = new RelativePoint(0.5, -0.1, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.8, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.4, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Alpha(Accent, 0.06), 0),
                new GradientStop(Alpha(Accent, 0), 0.7),
            },
        };
        B("CoaxFg16", Over(Text, 0.16, bg));
        B("CoaxFg14", Over(Text, 0.14, bg));
        B("CoaxFg10", Over(Text, 0.10, bg));
        B("CoaxFg09", Over(Text, 0.09, bg));
        B("CoaxFg05", Over(Text, 0.05, bg));
        B("CoaxFg035", Over(Text, 0.035, bg));
        // 思考正文块底（nx 5.35% 前景混色）；此前引用方写了未定义键，动态资源静默为空。
        B("CoaxFg0535", Over(Text, 0.0535, bg));
        B("CoaxMuted65", Dark ? Over(Muted, 0.65, bg) : Muted);
        B("CoaxMuted70", Dark ? Over(Muted, 0.70, bg) : Mix(Muted, Text, 0.15));
        // 正文级说明文字（空态描述、设置项说明、品牌副标题这类 10-12px 次级文案）需要比
        // 装饰性 muted 更亮一档；Muted65 亮色已接回 Muted，Muted45 只用于描边与滚动条。
        B("CoaxMutedBody", Mix(Muted, Text, 0.22));
        // nx `.spine-row[data-kind='think'] .spine-bead`：muted 45% 描边。
        B("CoaxMuted45", Over(Muted, 0.45, bg));
        // ── 微标签 / 胶囊 / 分段控件（页头的 AGENT·MODEL·MODE，composer 的下拉）──
        // nx 的 `[data-ds-part]` 微标签用 muted 弱化前景；胶囊 = fg 6% 底 + fg 11% 边。
        // 微标签（MODEL / REASONING EFFORT 这类 10px 大写字）此前压到 muted 的 55%，实测对比度约 3.2:1，
        // 在深色面板上读不清。小字需要的对比度更高，不是更低：直接用 muted 本色（约 6:1），
        // 层级靠字号与字距区分。
        B("CoaxMicroLabel", Muted);
        B("CoaxMicroFg", Mix(Muted, Text, 0.30));
        B("CoaxPillBg", Over(Text, 0.06, bg));
        B("CoaxPillBorder", Over(Text, 0.11, bg));
        B("CoaxSegBg", Over(Text, 0.045, bg));
        // nx `[data-ds-part="composer"]{background:panel-alt 88%}`。
        B("CoaxPanelAlt88", Over(PanelAlt, 0.88, bg));
        B("CoaxPurple13", Over(PurpleValue, 0.13, bg));
        B("CoaxPurpleBorder", Over(PurpleValue, 0.45, bg));
        B("CoaxPurpleBorder32", Over(PurpleValue, 0.32, bg));
        B("CoaxOkBg18", Over(OkValue, 0.18, bg));
        B("CoaxOkBg26", Over(OkValue, 0.26, bg));
        B("CoaxWarnBg18", Over(WarnValue, 0.18, bg));
        // next.css `.mini-btn.undo`（err 12% 底 / 35% 边）与 hover（err 22%）。
        B("CoaxErrBg12", Over(ErrValue, 0.12, bg));
        B("CoaxErrBg22", Over(ErrValue, 0.22, bg));
        B("CoaxErrBorder", Over(ErrValue, 0.35, bg));
        // 待办清单与状态胶囊：`.plan-row` 左边 3px purple 85%、`.plan-box` 边框 fg 28%、
        // 进行中 running 62%/16%、完成 ok 65%/20%（均按 nx 的 mix 配方）。
        B("CoaxFg28", Over(Text, 0.28, bg));
        B("CoaxPurple85", Over(PurpleValue, 0.85, bg));
        B("CoaxPurple80", Dark ? Over(PurpleValue, 0.80, bg) : Mix(PurpleValue, Text, 0.15));
        B("CoaxRunning62", Over(RunningValue, 0.62, bg));
        B("CoaxRunning16", Over(RunningValue, 0.16, bg));
        B("CoaxOk65", Dark ? Over(OkValue, 0.65, bg) : Mix(OkValue, Text, 0.15));
        B("CoaxOkBg20", Over(OkValue, 0.20, bg));
        // nx accent 实心主按钮的 hover：`color-mix(in srgb, accent 88%, bg)`。
        // 亮色 Git HEAD ref 底取 14% accent：22% 时 chip 内的 muted 文本只有 ~4.1:1。
        B("CoaxRefHeadBg", Dark ? Over(Accent, 0.22, bg) : Over(Accent, 0.14, bg));
        B("CoaxAccent88", Mix(bg, Accent, 0.88));
        // 珠描边：nx 里各 kind 用 42%~45% 的同色描边。
        B("CoaxRunningBorder", Over(RunningValue, 0.45, bg));
        B("CoaxWarnBorder", Over(WarnValue, 0.45, bg));
        B("CoaxOkBorder", Over(OkValue, 0.42, bg));

        // 第三轮补齐：nx 各组件用到的次级混色（一一对应 CSS 的 color-mix 配方）。
        B("CoaxFg07", Over(Text, 0.07, bg));
        B("CoaxFg08", Over(Text, 0.08, bg));
        B("CoaxFg10", Over(Text, 0.10, bg));
        B("CoaxFg26", Over(Text, 0.26, bg));
        B("CoaxFg12", Over(Text, 0.12, bg));
        B("CoaxFg14", Over(Text, 0.14, bg));
        B("CoaxFg18", Over(Text, 0.18, bg));
        B("CoaxFg22", Over(Text, 0.22, bg));
        B("CoaxFg34", Over(Text, 0.34, bg));
        // 多步提问：nx `.elic-dot` 描边用 fg 30%，`.elic-marker` 描边用 fg 32%。
        B("CoaxFg30", Over(Text, 0.30, bg));
        B("CoaxFg32", Over(Text, 0.32, bg));
        B("CoaxMuted75", Mix(Muted, Text, 0.25));
        // `.ins-status-dot.status-starting{background:color-mix(in srgb,var(--nx-muted) 55%,var(--nx-fg))}`。
        B("CoaxMuted55", Mix(Muted, Text, 0.45));
        B("CoaxRowDotStarting", Mix(Muted, Text, 0.40));
        B("CoaxPurple82", Mix(PurpleValue, Text, 0.18));
        B("CoaxLine80", Over(Line, 0.80, bg));
        B("CoaxLine85", Over(Line, 0.85, bg));
        B("CoaxLine88", Over(Line, 0.88, bg));
        B("CoaxLine90", Over(Line, 0.90, bg));
        // nx 的边框写在 `color-mix(line 90%, transparent)` 这类半透明色上（搜索胶囊、输入描边），
        // Over 版本会把结果压成不透明；这里另存一套真·半透明键，保持「描边透出底色」的层次。
        B("CoaxLineA90", Alpha(Line, 0.90));
        B("CoaxLineA70", Alpha(Line, 0.70));
        B("CoaxPanelAltA60", Alpha(PanelAlt, 0.60));
        B("CoaxLine95", Over(Line, 0.95, bg));
        B("CoaxAccent12", Over(Accent, 0.12, bg));
        B("CoaxAccent14", Over(Accent, 0.14, bg));
        B("CoaxAccent16", Over(Accent, 0.16, bg));
        B("CoaxAccent20", Over(Accent, 0.20, bg));
        B("CoaxAccent22", Over(Accent, 0.22, bg));
        B("CoaxAccent30", Over(Accent, 0.30, bg));
        // 正文选中带与全局 ::selection 分两档（ChatACP next.css）：
        // 会话正文走 editor.selectionBackground 80%，输入框等通用控件走 accent 30%。
        // 两者都保留半透明 alpha，落在气泡 / 代码块 / 页面底上各自合成。
        B("CoaxTextSelection", Alpha(TextSelectionColor, 0.80));
        B("CoaxAccentSelection", Alpha(Accent, 0.30));
        // 选区底色：会话流与终端共用（设计文档 §7.3 / §11-13）。
        B("CoaxSelectionBg", Over(Accent, 0.32, bg));
        B("CoaxSelectionInactive", Over(SelectionInactiveColor, 0.55, bg));
        B("CoaxAccent32", Over(Accent, 0.32, bg));
        // 多步提问：`.elic-dot--answered` 底 accent 26%、`.elic-progress` 边 accent 40%、
        // `.elic-option--active .elic-option-desc` 用 color-mix(accent 65%, fg)。
        B("CoaxAccent26", Over(Accent, 0.26, bg));
        B("CoaxAccent40", Over(Accent, 0.40, bg));
        B("CoaxAccent65", Mix(Accent, Text, 0.35));
        B("CoaxAccent45", Over(Accent, 0.45, bg));
        B("CoaxAccent55", Over(Accent, 0.55, bg));
        B("CoaxOkBg04", Over(OkValue, 0.04, bg));
        B("CoaxOkBg07", Over(OkValue, 0.07, bg));
        B("CoaxOkBg08", Over(OkValue, 0.08, bg));
        B("CoaxOkBg10", Over(OkValue, 0.10, bg));
        B("CoaxOkBorder30", Over(OkValue, 0.30, bg));
        B("CoaxOkBorder45", Over(OkValue, 0.45, bg));
        B("CoaxOkRing16", Over(OkValue, 0.16, bg));
        B("CoaxWarnBg08", Over(WarnValue, 0.08, bg));
        B("CoaxWarnBg26", Over(WarnValue, 0.26, bg));
        B("CoaxWarnBorder50", Over(WarnValue, 0.50, bg));
        B("CoaxErrBg07", Over(ErrValue, 0.07, bg));
        B("CoaxErrBg08", Over(ErrValue, 0.08, bg));
        B("CoaxErrBorder45", Over(ErrValue, 0.45, bg));
        B("CoaxRunningBg08", Over(RunningValue, 0.08, bg));
        B("CoaxFg03", Over(Text, 0.03, bg));
        B("CoaxRunningBg14", Over(RunningValue, 0.14, bg));
        B("CoaxOkBg14", Over(OkValue, 0.14, bg));
        B("CoaxPurpleBg14", Over(PurpleValue, 0.14, bg));
        B("CoaxWarnBg14", Over(WarnValue, 0.14, bg));

        // 消息 Goal 键（用户气泡右上角）四态底色：落在半透明气泡上，按 ChatACP 用透明 alpha
        // 叠层（color-mix(N%, transparent)），不按页面底色预混，否则在气泡表面偏色。
        B("CoaxGoalBgActive", Alpha(PurpleValue, 0.16));
        B("CoaxGoalBgDone", Alpha(OkValue, 0.12));
        B("CoaxGoalBgPaused", Alpha(WarnValue, 0.14));
        B("CoaxGoalBgCancelled", Alpha(Text, 0.08));
        // 气泡整体标记（ChatACP `.msg.user.is-goal`）：紫底 22% / 紫边 46%；取消态转灰 7% / 24%。
        B("CoaxGoalBubbleBg", Alpha(PurpleValue, 0.22));
        B("CoaxGoalBubbleBorder", Alpha(PurpleValue, 0.46));
        B("CoaxGoalBubbleCancelledBg", Alpha(Text, 0.07));
        B("CoaxGoalBubbleCancelledBorder", Alpha(Text, 0.24));
        // 浮层里 Goal 行的状态丸（ChatACP `.goal-state`）：紫 18% / 绿 16% / 琥珀 16% / 灰 8%。
        B("CoaxGoalStateBg", Alpha(PurpleValue, 0.18));
        B("CoaxGoalStateDoneBg", Alpha(OkValue, 0.16));
        B("CoaxGoalStatePausedBg", Alpha(WarnValue, 0.16));
        B("CoaxGoalStateCancelledBg", Alpha(Text, 0.08));
        // Goal 行首的状态盒（ChatACP `.plan-box` 的 goal 变体）。
        B("CoaxGoalBoxActive", Alpha(PurpleValue, 0.62));
        B("CoaxGoalBoxActiveBg", Alpha(PurpleValue, 0.16));
        B("CoaxGoalBoxPaused", Alpha(WarnValue, 0.65));
        B("CoaxGoalBoxPausedBg", Alpha(WarnValue, 0.16));
        B("CoaxGoalBoxCancelled", Alpha(Text, 0.30));
        B("CoaxGoalBoxCancelledBg", Alpha(Text, 0.06));
        // 工具提示：Semi 默认 TertiaryActive 浅灰底 + 黑/白字，与本仓全局 TextBlock 前景叠加后不可读；
        // 改用主题浮层底 + 正文色，深浅主题都保住对比度（见 CoaxControls 的 ToolTip 样式）。
        B("CoaxToolTipBg", Over(Panel, 0.98, bg));
        B("CoaxToolTipBorder", Alpha(Text, 0.16));
        B("ToolTipBackground", Over(Panel, 0.98, bg));
        B("ToolTipForeground", Text);
        B("ToolTipBorderBrush", Alpha(Text, 0.16));
        B("CoaxRunning45", Over(RunningValue, 0.45, bg));
        B("CoaxWarnBorder45", Over(WarnValue, 0.45, bg));
        B("CoaxOk80Muted", Mix(Muted, OkValue, 0.80));
        B("CoaxErr85Muted", Mix(Muted, ErrValue, 0.85));
        B("CoaxPanel55", Over(Panel, 0.55, bg));
        B("CoaxPanel78", Over(Panel, 0.78, bg));
        B("CoaxPanel88", Over(Panel, 0.88, bg));
        B("CoaxPanel92", Over(Panel, 0.92, bg));
        // `.ins-card{background:color-mix(in srgb,var(--nx-panel-alt) 55%,transparent)}`。
        B("CoaxPanelAlt55", Over(PanelAlt, 0.55, bg));

        // ── 第五轮：对齐 ChatACP next.css 页头 / 输入卡 / 状态胶囊的实测配方 ──
        // `.status-pill{background:var(--vscode-badge-background,rgba(127,127,127,.35))}`：
        // 参考截图实测胶囊内底 #1D2128 比页头底 #20242E 略深（各通道 −3 左右）且不带色偏，
        // 形状靠 1px line 90% 描边给出 —— 所以是「面板压暗 5%」，不是混入前景色变亮。
        B("CoaxStatusPillBg", Over(Color.FromArgb(255, 0, 0, 0), 0.05, Panel));
        // `.status-pill[data-state='running'|'starting'|'busy']{border-color:running 35%}`。
        B("CoaxRunning35", Over(RunningValue, 0.35, bg));
        // 同组 `.status-dot{box-shadow:0 0 0 3px running 20%}`（7px 点 + 3px 环 = 13px）。
        B("CoaxRunningBg20", Over(RunningValue, 0.20, bg));
        // `[data-state='error'] .status-dot{box-shadow:0 0 0 3px err 18%}`。
        B("CoaxErrBg18", Over(ErrValue, 0.18, bg));
        // `input,select,textarea{background:var(--nx-panel-alt)}`：输入卡里下拉字段的底色。
        // nx 覆盖块 `select.header-select{background-color:color-mix(mix-panel-alt
        // var(--chatacp-field-opacity-pct), sidebar-bg)}`，field-opacity-pct 固定 92%：
        // 字段是**故意做成近不透明**的（避免 Windows 上原生白底闪一下）。
        B("CoaxFieldBg", Over(PanelAlt, 0.92, bg));
        // nx `.header,.topbar{border-bottom-color:color-mix(line 80%,transparent)}`。
        B("CoaxHeaderLine", Alpha(Line, 0.80));
        // ContextDonut 轨道：nx `stroke:var(--vscode-editorWidget-border,#444)` 的等价弱化描边。
        B("CoaxRingTrack", Over(Text, 0.30, bg));
        // nx 的 select-chevron 是内联 SVG，描边写死 #81858C（不取主题变量），这里照抄同一字面值。
        B("CoaxSelectChevron", SelectChevronValue);
        // `.send-btn:hover:not(:disabled){background:color-mix(in srgb,accent 84%,#fff)}`。
        // 亮色下向白色混会降低白字对比度，改为向正文色压深一档。
        B("CoaxSendHover", Dark ? Mix(Accent, Colors.White, 0.16) : Mix(Accent, Text, 0.12));
        // `.send-btn.cancel:hover:not(:disabled){background:color-mix(in srgb,err 34%,transparent)}`。
        B("CoaxErrBg34", Over(ErrValue, 0.34, bg));
        // nx `select:focus{box-shadow:0 0 0 1px color-mix(in srgb,accent 45%,transparent)}`：
        // 焦点环是 BoxShadows，必须存解析好的 BoxShadows 而不是画刷。
        var accent45 = Alpha(Accent, 0.45);
        res["CoaxFocusRing"] = BoxShadows.Parse(
            $"0 0 0 1 #{accent45.A:X2}{accent45.R:X2}{accent45.G:X2}{accent45.B:X2}");
        // nx `.composer-shell:focus-within{box-shadow:0 0 0 3px color-mix(accent 14%,transparent),
        // 0 1px 2px #00000038, 0 6px 20px #00000047, 0 16px 40px #0000002e}`。
        // 每层 Blur>0 的 BoxShadow 在 Skia/GPU 上都会生成离屏层与模糊 pass（实测 4 层≈6-8 个 scratch RT）；
        // 因此外投影合并为 2 层（2 / 18），焦点环与 1px 描边保留为非模糊层。
        var accent14 = Alpha(Accent, 0.14);
        res["CoaxComposerFocusShadow"] = BoxShadows.Parse(
            $"0 0 0 3 #{accent14.A:X2}{accent14.R:X2}{accent14.G:X2}{accent14.B:X2}, " +
            "0 0 0 1 #59000000, 0 1 2 0 #5C000000, 0 6 18 0 #3D000000");
        // nx `… #send:not(:disabled){box-shadow:0 0 0 1px accent 40%}` / `:hover` 62%。
        var accent40 = Alpha(Accent, 0.40);
        var accent62 = Alpha(Accent, 0.62);
        res["CoaxSendRing"] = BoxShadows.Parse(
            $"0 0 0 1 #{accent40.A:X2}{accent40.R:X2}{accent40.G:X2}{accent40.B:X2}");
        res["CoaxSendRingHover"] = BoxShadows.Parse(
            $"0 0 0 1 #{accent62.A:X2}{accent62.R:X2}{accent62.G:X2}{accent62.B:X2}");


        // X-09：自定义类 :focus-visible 描边（与 optionBtn 同源，不叠加 BoxShadow）。
        B("CoaxFocusVisibleBrush", Accent);

        // X-12：浮层 / 卡片 / 输入壳阴影、遮罩、文件类型色与特殊前景统一走语义资源。
        res["CoaxShadowPop"] = BoxShadows.Parse(
            "inset 0 1 0 0 #0FFFFFFF, 0 4 12 #0000002e, 0 16 40 #0000003d");
        res["CoaxShadowPopSoft"] = BoxShadows.Parse(
            "inset 0 1 0 0 #0FFFFFFF, 0 4 12 0 #2E000000, 0 16 40 0 #3D000000");
        res["CoaxShadowCard"] = BoxShadows.Parse("0 1 2 #00000022, 0 4 16 #00000014");
        res["CoaxShadowCardAlt"] = BoxShadows.Parse("0 1 2 #0000001f, 0 4 16 #00000014");
        res["CoaxShadowBtn"] = BoxShadows.Parse("0 1 3 #00000040");
        // 每层 Blur>0 的 BoxShadow 在 Skia/GPU 上都会生成离屏层与模糊 pass（实测 4 层≈6-8 个 scratch RT）；
        // 4 层外投影合并为 2 层（2 / 18），保留近层收紧与远层扩散的层次。
        res["CoaxShadowComposer"] = BoxShadows.Parse(
            "inset 0 1 0 0 #14FFFFFF, 0 0 0 1 #59000000, 0 1 2 0 #5C000000, 0 6 18 0 #3D000000");
        res["CoaxShadowPopPlain"] = BoxShadows.Parse("0 4 12 #0000002e, 0 16 40 #0000003d");
        res["CoaxShadowToast"] = BoxShadows.Parse("0 4 16 #00000047");
        res["CoaxShadowToastSm"] = BoxShadows.Parse("0 4 14 #00000047");
        res["CoaxShadowUp"] = BoxShadows.Parse("0 -6 16 #0000001f");
        res["CoaxShadowRail"] = BoxShadows.Parse("0 0 0 1 #4D000000, 8 0 24 0 #59000000");
        res["CoaxShadowQuick"] = BoxShadows.Parse("0 12 40 #00000055");
        res["CoaxOkHalo"] = BoxShadows.Parse("0 0 0 3 #2E00A44A");

        // 遮罩保留 alpha，不按页面底色预混（落点随壁纸 / 内容变化）。
        B("CoaxScrim40", Color.Parse("#66000000"));
        B("CoaxScrim55", Color.Parse("#00000055"));
        B("CoaxScrimB0", Color.Parse("#000000B0"));
        B("CoaxScrimAA", Color.Parse("#AA000000"));

        // 文件类型图标色收拢到一处：Scoped.Sidebar 与 Scoped.Details 共用同一组资源。
        // 亮色改用压深后的同色系（原深色柔和色在浅底上仅 2.0–3.1:1）。
        if (Dark)
        {
            B("CoaxFtCode", Color.Parse("#FFD19A5B"));
            B("CoaxFtCfg", Color.Parse("#FF8FBC8F"));
            B("CoaxFtScript", Color.Parse("#FF9F80C9"));
            B("CoaxFtDoc", Color.Parse("#FF7DA8DF"));
            B("CoaxFtImg", Color.Parse("#FF87B98A"));
            B("CoaxFtProj", Color.Parse("#FFC586C0"));
        }
        else
        {
            B("CoaxFtCode", Color.Parse("#FF8A4B0F"));
            B("CoaxFtCfg", Color.Parse("#FF2E6B34"));
            B("CoaxFtScript", Color.Parse("#FF6B3FA0"));
            B("CoaxFtDoc", Color.Parse("#FF205F9E"));
            B("CoaxFtImg", Color.Parse("#FF2F7036"));
            B("CoaxFtProj", Color.Parse("#FF8F3F86"));
        }

        B("CoaxCapCloseHover", Color.Parse("#E81123"));
        B("CoaxAvatarFg", Color.Parse("#FFFFFFFF"));

        // ── Semi.Avalonia 主题层（12.1.0.2）──
        // 键名与类型对齐 Semi 的 Tokens/Palette/Dark.axaml：SemiColor* 全是 SolidColorBrush，
        // 控件模板的 Background / BorderBrush / Foreground 直接消费，写成 Color 会类型不匹配。
        // CoaxPalette.Apply 晚于 SemiTheme 的资源字典执行，Application.Resources 的同名覆盖生效。

        // 表面：Background0 是窗口底，Background1/2 是面板与浮层；Fill 是叠在控件上的交互层。
        // 一律用 alpha 画刷在本层合成，不按页面底色预混（AGENT §2）。
        B("SemiColorBackground0", bg);
        B("SemiColorBackground1", Panel);
        B("SemiColorBackground2", PanelAlt);
        B("SemiColorBackground3", PanelAlt);
        B("SemiColorBackground4", PanelAlt);
        B("SemiColorFill0", Alpha(Text, 0.12));
        B("SemiColorFill1", Alpha(Text, 0.16));
        B("SemiColorFill2", Alpha(Text, 0.20));
        B("SemiColorBorder", Dark ? Alpha(Text, 0.10) : Line);
        B("SemiColorText0", Text);
        B("SemiColorText1", Alpha(Text, 0.80));
        B("SemiColorText2", Dark ? Alpha(Text, 0.60) : Muted);
        B("SemiColorText3", Dark ? Alpha(Text, 0.35) : Mix(Line, Muted, 0.70));
        B("SemiColorDisabledText", Dark ? Alpha(Text, 0.42) : Muted);
        B("SemiColorDisabledFill", Dark ? Alpha(Text, 0.04) : Over(PanelAlt, 0.55, bg));
        B("SemiColorDisabledBackground", PanelAlt);
        B("SemiColorDisabledBorder", Line);
        B("SemiColorWhite", Colors.White);
        B("SemiColorBlack", Colors.Black);

        // 语义色族：Semi 的 Primary / Secondary / Information 在 COAX 里收敛到同一个 accent；
        // 每个族带 Pointerover / Active / Disabled 与 20/30/40% 的 Light 档位。
        // 亮色的 hover/active 需要压深而不是向白色混，否则白字对比度会掉到 4.5 以下。
        void Semantic(string baseName, Color c)
        {
            B(baseName, c);
            B(baseName + "Pointerover", Mix(c, Dark ? Colors.White : Text, Dark ? 0.16 : 0.12));
            B(baseName + "Active", Mix(c, Dark ? Colors.White : Text, Dark ? 0.28 : 0.22));
            B(baseName + "Disabled", Over(c, 0.35, bg));
            B(baseName + "Light", Alpha(c, 0.20));
            B(baseName + "LightPointerover", Alpha(c, 0.30));
            B(baseName + "LightActive", Alpha(c, 0.40));
        }

        Semantic("SemiColorPrimary", Accent);
        Semantic("SemiColorSecondary", Accent);
        Semantic("SemiColorTertiary", Muted);
        Semantic("SemiColorInformation", RunningValue);
        Semantic("SemiColorSuccess", OkValue);
        Semantic("SemiColorWarning", WarnValue);
        Semantic("SemiColorDanger", ErrValue);

        // 窗口 / 浮层 / 焦点环：COAX 的底色由各面板自己铺，窗口默认底跟随页面底。
        B("WindowDefaultBackground", bg);
        B("WindowDefaultForeground", Text);
        B("ComboBoxPopupBackground", Panel);
        B("ComboBoxPopupBorderBrush", Line);
        B("AdornerLayerBorderBrush", Alpha(Accent, 0.40));
        B("AdornerLayerSolidBorderBrush", Text);

        // 禁用透明度与兼容键：模板读不到会落到 Semi 默认值。
        D("ThemeDisabledOpacity", Dark ? 0.42 : 0.78);
        D("CoaxCrumbDisabledOpacity", Dark ? 1.0 : 0.78);
        B("ThemeForegroundBrush", Text);
        // 全局兜底样式（SemiCompat）使用的控件前景/占位/光标/默认按钮字色：
        // 暗色沿用 Semi Dark 冻结别名的既有有效值，避免改变深色观感；亮色接 COAX 亮色令牌。
        B("CoaxControlText", Dark ? Color.Parse("#F9F9F9") : Text);
        B("CoaxPlaceholder", Dark ? Alpha(Color.Parse("#F9F9F9"), 0.60) : Muted);
        B("CoaxCaret", Dark ? Colors.White : Text);
        B("CoaxDefaultButtonFg", Dark ? Color.Parse("#54A9FF") : Text);
        D("CoaxPlaceholderOpacity", Dark ? 0.70 : 1.0);
        D("CoaxSearchPlaceholderOpacity", Dark ? 0.75 : 1.0);
        D("CoaxCancelledTextOpacity", Dark ? 0.55 : 1.0);
        D("CoaxDoneTextOpacity", Dark ? 0.62 : 1.0);
        D("CoaxCollapsedRowOpacity", Dark ? 0.88 : 1.0);
        D("CoaxPlanSummaryOpacity", Dark ? 0.70 : 1.0);
        // 亮色下小字/图标按钮的静息与禁用透明度：暗色保留原值，亮色按落点底色核算对比度。
        D("CoaxConfigLabelOpacity", Dark ? 0.50 : 1.0);
        D("CoaxSendDisabledOpacity", Dark ? 0.45 : 0.82);
        D("CoaxCreateDisabledOpacity", Dark ? 0.50 : 0.82);
        D("CoaxHistoryDisabledOpacity", Dark ? 0.45 : 0.92);
        D("CoaxIconDisabledOpacity", Dark ? 0.35 : 0.78);
        D("CoaxMsgActionOpacity", Dark ? 0.55 : 1.0);
        D("CoaxRowActionOpacity", Dark ? 0.55 : 0.80);
        D("CoaxTabCloseOpacity", Dark ? 0.75 : 1.0);
        D("CoaxSectionArrowOpacity", Dark ? 0.70 : 1.0);

        // 亮色 Semi 控件别名：Semi 的控件资源用 StaticResource 指向 SemiColor*，加载时已按
        // Dark 字典冻结，所以只改 SemiColor* 压不住 #F9F9F9 占位符/下拉项/禁用字。这里直接把
        // 每个控件消费的别名映射到 COAX 亮色令牌（深色分支保持既有值不动）。
        if (!Dark)
        {
            var fieldBg = Over(PanelAlt, 0.92, bg);
            var fieldHover = Over(Text, 0.04, fieldBg);
            var fieldPressed = Over(Text, 0.08, fieldBg);
            var panelHover = Over(Text, 0.06, Panel);
            var panelPressed = Over(Text, 0.10, Panel);
            var accentHover = Mix(Accent, Text, 0.12);
            var accentActive = Mix(Accent, Text, 0.22);
            var borderStrong = Mix(Line, Muted, 0.70);
            var disabledBg = Over(PanelAlt, 0.55, bg);
            var disabledAccent = Mix(Accent, bg, 0.35);
            // 禁用文案本身取比 muted 更深一档，叠加 78% 控件透明度后仍 ≥4.5:1。
            var disabledText = Mix(Muted, Text, 0.45);

            // TextBox：占位符、光标、选区与禁用态
            B("TextBoxTextCaretBrush", Text);
            B("TextBoxForeground", Text);
            B("TextBoxPlaceholderForeground", Muted);
            B("TextBoxInnerForeground", Muted);
            B("TextBoxDefaultBackground", fieldBg);
            B("TextBoxDefaultBorderBrush", borderStrong);
            B("TextBoxPointeroverBackground", fieldHover);
            B("TextBoxPointeroverBorderBrush", Accent);
            B("TextBoxPressedBackground", fieldPressed);
            B("TextBoxFocusBorderBrush", Accent);
            B("TextBoxDisabledBackground", disabledBg);
            B("TextBoxDisabledForeground", disabledText);
            B("TextBoxDisabledBorderBrush", Line);
            B("TextBoxBorderedDefaultBackground", Colors.Transparent);
            B("TextBoxBorderedDefaultBorderBrush", borderStrong);
            B("TextBoxBorderedPointeroverBackground", Colors.Transparent);
            B("TextBoxBorderedPointeroverBorderBrush", Accent);
            B("TextBoxSelectionBackground", Alpha(Accent, 0.30));
            B("TextBoxSelectionForeground", Text);

            // ComboBox：选择框、占位符、箭头、弹层与下拉项
            B("ComboBoxSelectorBackground", fieldBg);
            B("ComboBoxSelectorPlaceHolderForeground", Muted);
            B("ComboBoxSelectorPointeroverBackground", fieldHover);
            B("ComboBoxSelectorFocusBackground", fieldHover);
            B("ComboBoxSelectorPressedBackground", fieldPressed);
            B("ComboBoxSelectorDisabledBackground", disabledBg);
            B("ComboBoxSelectorDisabledBorderBrush", Line);
            B("ComboBoxSelectorBorderBrush", borderStrong);
            B("ComboBoxSelectorPointeroverBorderBrush", Accent);
            B("ComboBoxSelectorFocusBorderBrush", Accent);
            B("ComboBoxSelectorPressedBorderBrush", Accent);
            B("ComboBoxIconDefaultForeground", Muted);
            B("ComboBoxIconPointeroverForeground", Text);
            B("ComboBoxIconFocusForeground", Text);
            B("ComboBoxIconPressedForeground", Text);
            B("ComboBoxIconDisabledForeground", disabledText);
            B("ComboBoxDisabledForeground", disabledText);
            B("ComboBoxPopupBackground", Panel);
            B("ComboBoxPopupBorderBrush", Line);
            B("ComboBoxItemForeground", Text);
            B("ComboBoxItemBackground", Colors.Transparent);
            B("ComboBoxItemPointeroverForeground", Text);
            B("ComboBoxItemPointeroverBackground", panelHover);
            B("ComboBoxItemFocusForeground", Text);
            B("ComboBoxItemFocusBackground", panelHover);
            B("ComboBoxItemPressedForeground", Text);
            B("ComboBoxItemPressedBackground", panelPressed);
            B("ComboBoxItemSelectedForeground", Text);
            B("ComboBoxItemSelectedBackground", Highlight);
            B("ComboBoxItemSelectedPointeroverBackground", Over(Accent, 0.20, Panel));
            B("ComboBoxItemDisabledBackground", Colors.Transparent);
            B("ComboBoxItemSelectedDisabledBackground", disabledBg);
            B("ComboBoxSelectorBorderedBackground", Colors.Transparent);
            B("ComboBoxSelectorBorderedBorderBrush", borderStrong);
            B("ComboBoxSelectorBorderedPointeroverBackground", Colors.Transparent);
            B("ComboBoxSelectorBorderedPointeroverBorderBrush", Accent);
            B("ComboBoxSelectorBorderedFocusBackground", Colors.Transparent);
            B("ComboBoxSelectorBorderedFocusBorderBrush", Accent);
            B("ComboBoxSelectorBorderedPressedBackground", Colors.Transparent);
            B("ComboBoxSelectorBorderedPressedBorderBrush", accentActive);

            // CheckBox：文字、方框、勾选与禁用态
            B("CheckBoxForeground", Text);
            B("CheckBoxDisabledForeground", disabledText);
            B("CheckBoxGlyphFill", accentFg);
            B("CheckBoxDefaultBackground", Colors.Transparent);
            B("CheckBoxDefaultBorderBrush", borderStrong);
            B("CheckBoxPointeroverBackground", Over(Accent, 0.08, Panel));
            B("CheckBoxPointeroverBorderBrush", Accent);
            B("CheckBoxPressedBackground", Over(Accent, 0.14, Panel));
            B("CheckBoxPressedBorderBrush", accentActive);
            B("CheckBoxCheckedDefaultBackground", Accent);
            B("CheckBoxCheckedDefaultBorderBrush", Accent);
            B("CheckBoxCheckedPointeroverBackground", accentHover);
            B("CheckBoxCheckedPointeroverBorderBrush", accentHover);
            B("CheckBoxCheckedPressedBackground", accentActive);
            B("CheckBoxCheckedPressedBorderBrush", accentActive);
            B("CheckBoxDefaultDisabledBackground", disabledBg);
            B("CheckBoxDefaultDisabledBorderBrush", Line);
            B("CheckBoxCheckedDisabledBackground", disabledAccent);
            B("CheckBoxCheckedDisabledBorderBrush", disabledAccent);
            B("CheckBoxCardCheckedBackground", Highlight);
            B("CheckBoxCardCheckedBorderBrush", Accent);
            B("CheckBoxCardCheckedDisabledBorderBrush", disabledAccent);
            B("CheckBoxCardPointeroverBackground", panelHover);
            B("CheckBoxCardPressedBackground", panelPressed);
            B("CheckBoxCardCheckedPointeroverBorderBrush", accentHover);
            B("CheckBoxCardCheckedPressedBorderBrush", accentActive);

            // Button：默认/实心/描边/无边框/禁用
            B("ButtonDefaultPrimaryForeground", Text);
            B("ButtonDefaultSecondaryForeground", Secondary);
            B("ButtonDefaultTertiaryForeground", Text);
            B("ButtonDefaultSuccessForeground", OkValue);
            B("ButtonDefaultWarningForeground", WarnValue);
            B("ButtonDefaultDangerForeground", ErrValue);
            B("ButtonDefaultDisabledForeground", disabledText);
            B("ButtonDefaultBackground", Colors.Transparent);
            B("ButtonDefaultPointeroverBackground", panelHover);
            B("ButtonDefaultPressedBackground", panelPressed);
            B("ButtonDefaultBorderBrush", Colors.Transparent);
            B("ButtonDefaultPointeroverBorderBrush", Colors.Transparent);
            B("ButtonDefaultPressedBorderBrush", Colors.Transparent);
            B("ButtonDefaultDisabledBorderBrush", Colors.Transparent);
            B("ButtonSolidForeground", Colors.White);
            B("ButtonSolidPrimaryBackground", Accent);
            B("ButtonSolidPrimaryPointeroverBackground", accentHover);
            B("ButtonSolidPrimaryPressedBackground", accentActive);
            B("ButtonSolidPrimaryPressedForeground", accentFg);
            B("ButtonSolidPrimaryBorderBrush", Accent);
            B("ButtonSolidPrimaryPointeroverBorderBrush", accentHover);
            B("ButtonSolidPrimaryPressedBorderBrush", accentActive);
            B("ButtonSolidSecondaryBackground", Secondary);
            B("ButtonSolidSecondaryPointeroverBackground", Mix(Secondary, Text, 0.12));
            B("ButtonSolidSecondaryPressedBackground", Mix(Secondary, Text, 0.22));
            B("ButtonSolidSecondaryBorderBrush", Secondary);
            B("ButtonSolidSecondaryPointeroverBorderBrush", Mix(Secondary, Text, 0.12));
            B("ButtonSolidSecondaryPressedBorderBrush", Mix(Secondary, Text, 0.22));
            B("ButtonSolidTertiaryBackground", Muted);
            B("ButtonSolidTertiaryPointeroverBackground", Mix(Muted, Text, 0.12));
            B("ButtonSolidTertiaryPressedBackground", Mix(Muted, Text, 0.22));
            B("ButtonSolidTertiaryBorderBrush", Muted);
            B("ButtonSolidTertiaryPointeroverBorderBrush", Mix(Muted, Text, 0.12));
            B("ButtonSolidTertiaryPressedBorderBrush", Mix(Muted, Text, 0.22));
            B("ButtonSolidSuccessBackground", OkValue);
            B("ButtonSolidSuccessPointeroverBackground", Mix(OkValue, Text, 0.12));
            B("ButtonSolidSuccessPressedBackground", Mix(OkValue, Text, 0.22));
            B("ButtonSolidSuccessBorderBrush", OkValue);
            B("ButtonSolidSuccessPointeroverBorderBrush", Mix(OkValue, Text, 0.12));
            B("ButtonSolidSuccessPressedBorderBrush", Mix(OkValue, Text, 0.22));
            B("ButtonSolidWarningBackground", WarnValue);
            B("ButtonSolidWarningPointeroverBackground", Mix(WarnValue, Text, 0.12));
            B("ButtonSolidWarningPressedBackground", Mix(WarnValue, Text, 0.22));
            B("ButtonSolidWarningBorderBrush", WarnValue);
            B("ButtonSolidWarningPointeroverBorderBrush", Mix(WarnValue, Text, 0.12));
            B("ButtonSolidWarningPressedBorderBrush", Mix(WarnValue, Text, 0.22));
            B("ButtonSolidDangerBackground", ErrValue);
            B("ButtonSolidDangerPointeroverBackground", Mix(ErrValue, Text, 0.12));
            B("ButtonSolidDangerPressedBackground", Mix(ErrValue, Text, 0.22));
            B("ButtonSolidDangerBorderBrush", ErrValue);
            B("ButtonSolidDangerPointeroverBorderBrush", Mix(ErrValue, Text, 0.12));
            B("ButtonSolidDangerPressedBorderBrush", Mix(ErrValue, Text, 0.22));
            B("ButtonSolidDisabledForeground", disabledText);
            B("ButtonSolidDisabledBackground", disabledBg);
            B("ButtonSolidDisabledBorderBrush", Colors.Transparent);
            B("ButtonOutlineBackground", Colors.Transparent);
            B("ButtonOutlineBorderBrush", borderStrong);
            B("ButtonOutlinePointeroverBackground", panelHover);
            B("ButtonOutlinePressedBackground", panelPressed);
            B("ButtonOutlineSuccessBorderBrush", OkValue);
            B("ButtonOutlineWarningBorderBrush", WarnValue);
            B("ButtonOutlineDangerBorderBrush", ErrValue);
            B("ButtonBorderlessBackground", Colors.Transparent);
            B("ButtonBorderlessBorderBrush", Colors.Transparent);
            B("ButtonInputInnerForeground", Muted);
            B("ButtonInputInnerPointeroverForeground", Accent);
            B("ButtonInputInnerPressedForeground", accentActive);

            // Menu / ContextMenu
            B("MenuFlyoutBackground", Panel);
            B("MenuFlyoutBorderBrush", Line);
            B("MenuFlyoutScrollViewerIconForeground", Muted);
            B("MenuBackground", Colors.Transparent);
            B("MenuItemBackground", Colors.Transparent);
            B("MenuItemForeground", Text);
            B("MenuItemSeparatorBackground", Line);
            B("MenuItemPointeroverForeground", Text);
            B("MenuItemPointeroverBackground", panelHover);
            B("MenuItemPressedBackground", panelPressed);
            B("MenuItemInputGestureTextForeground", Muted);
            B("MenuItemExpandIconForeground", Muted);
            B("MenuItemExpandIconOpenForeground", Text);
            B("MenuItemDisabledForeground", Muted);
            B("MenuItemDisabledInputGestureTextForeground", Muted);
            B("MenuItemDisabledExpandIconForeground", Muted);

            // ListBox / Flyout / AutoComplete / 卡片 / 校验错误
            B("ListBoxItemDisabledForeground", Muted);
            B("ListBoxItemDefaultBackground", Colors.Transparent);
            B("ListBoxItemPointeroverForeground", Text);
            B("ListBoxItemPointeroverBackground", panelHover);
            B("ListBoxItemPressedForeground", Text);
            B("ListBoxItemPressedBackground", panelPressed);
            B("ListBoxItemSelectedForeground", Text);
            B("ListBoxItemSelectedBackground", Highlight);
            B("ListBoxItemSelectedPointeroverBackground", Over(Accent, 0.20, Panel));
            B("ListBoxItemDisabledBackground", Colors.Transparent);
            B("ListBoxItemSelectedDisabledBackground", disabledBg);
            B("FlyoutBackground", Panel);
            B("FlyoutForeground", Text);
            B("FlyoutBorderBrush", Line);
            B("AutoCompleteBoxPopupBackground", Panel);
            B("AutoCompleteBoxPopupBorderBrush", Line);
            B("BorderCardBackground", Panel);
            B("BorderCardBorderBrush", Line);
            B("DataValidationErrorsForeground", ErrValue);
            B("DataValidationErrorsBackground", Over(ErrValue, 0.12, Panel));
            B("DataValidationErrorsBorderBrush", Over(ErrValue, 0.35, Panel));
            B("DataValidationErrorsPointeroverBackground", Over(ErrValue, 0.16, Panel));
            B("DataValidationErrorsPointeroverBorderBrush", Over(ErrValue, 0.45, Panel));
            B("DataValidationErrorsPressedBackground", Over(ErrValue, 0.20, Panel));
            B("DataValidationErrorsPressedBorderBrush", Over(ErrValue, 0.55, Panel));
            B("DataValidationErrorsSelectedBackground", Over(ErrValue, 0.12, Panel));
            B("DataValidationErrorsSelectedBorderBrush", ErrValue);
            B("DataValidationErrorsPointerOverBackground", Over(ErrValue, 0.16, Panel));
            B("DataValidationErrorsPointerOverBorderBrush", Over(ErrValue, 0.45, Panel));

            // TabItem / RadioButton / Slider
            B("TabItemLinePipeBackground", Colors.Transparent);
            B("TabItemLinePipeSelectedBackground", Accent);
            B("TabItemLinePipePointeroverBorderBrush", Line);
            B("TabItemLinePipePressedBorderBrush", borderStrong);
            B("TabItemLineHeaderForeground", Muted);
            B("TabItemLineHeaderPointeroverForeground", Text);
            B("TabItemLineHeaderSelectedForeground", Text);
            B("TabItemLineHeaderSelectedBackground", Highlight);
            B("TabItemLineHeaderPointeroverBackground", panelHover);
            B("TabItemLineHeaderPressedBackground", panelPressed);
            B("TabItemCardHeaderSelectedBackground", bg);
            B("TabItemCardHeaderPointeroverBackground", panelHover);
            B("TabItemCardHeaderPressedBackground", panelPressed);
            B("TabItemButtonHeaderSelectedForeground", Accent);
            B("TabItemButtonHeaderSelectedBackground", Highlight);
            B("TabItemButtonHeaderPointeroverBackground", panelHover);
            B("TabItemButtonHeaderPressedBackground", panelPressed);
            B("TabItemIconSelectedForeground", Accent);
            B("TabItemHeaderDisabledForeground", Muted);
            B("RadioButtonDisabledForeground", Muted);
            B("RadioButtonForeground", Text);
            B("RadioButtonDefaultBackground", Colors.Transparent);
            B("RadioButtonDefaultBorderBrush", borderStrong);
            B("RadioButtonGroupBackground", Over(Text, 0.06, Panel));
            B("RadioButtonUncheckIconDefaultBackground", Colors.Transparent);
            B("RadioButtonUncheckIconPointeroverBackground", panelHover);
            B("RadioButtonUncheckIconPressedBackground", panelPressed);
            B("RadioButtonUncheckIconDisabledBackground", disabledBg);
            B("RadioButtonUncheckIconDefaultBorderBrush", borderStrong);
            B("RadioButtonUncheckIconPointeroverBorderBrush", Accent);
            B("RadioButtonUncheckIconPressedBorderBrush", accentActive);
            B("RadioButtonUncheckIconDisabledBorderBrush", Line);
            B("RadioButtonCheckIconDefaultBackground", Accent);
            B("RadioButtonCheckIconPointeroverBackground", accentHover);
            B("RadioButtonCheckIconPressedBackground", accentActive);
            B("RadioButtonCheckIconDisabledBackground", disabledAccent);
            B("RadioButtonCheckIconDefaultBorderBrush", Accent);
            B("RadioButtonCheckIconPointeroverBorderBrush", accentHover);
            B("RadioButtonCheckIconPressedBorderBrush", accentActive);
            B("RadioButtonCheckIconDisabledBorderBrush", disabledAccent);
            B("RadioButtonCheckGlyphFill", accentFg);
            B("RadioButtonButtonUncheckedForeground", Text);
            B("RadioButtonButtonUncheckedPointeroverBackground", panelHover);
            B("RadioButtonButtonUncheckedDisabledForeground", Muted);
            B("RadioButtonButtonCheckedBackground", Highlight);
            B("RadioButtonButtonCheckedForeground", Accent);
            B("RadioButtonButtonCheckedDisabledForeground", Muted);
            B("RadioButtonCardDefaultBackground", Colors.Transparent);
            B("RadioButtonCardDefaultBorderBrush", Colors.Transparent);
            B("RadioButtonCardCheckedBackground", Highlight);
            B("RadioButtonCardCheckDefaultBorderBrush", Accent);
            B("RadioButtonCardCheckPointeroverBorderBrush", accentHover);
            B("RadioButtonCardCheckPressedBorderBrush", accentActive);
            B("RadioButtonCardUncheckPointeroverBackground", panelHover);
            B("RadioButtonCardUncheckPressedBackground", panelPressed);
            B("SliderTrackForeground", Accent);
            B("SliderTrackBackground", Over(Text, 0.16, Panel));
            B("SliderTickForeground", Mix(Line, Muted, 0.50));
            B("SliderThumbBackground", Colors.White);
            B("SliderThumbBorderBrush", Accent);
            B("SliderThumbPointeroverBorderBrush", accentHover);
            B("SliderThumbPressedBorderBrush", accentActive);
            B("SliderTrackDisabledForeground", Mix(Line, Muted, 0.35));
            B("SliderThumbDisabledBorderBrush", Mix(Accent, bg, 0.45));
            B("SliderTrackDisabledBackground", Over(Text, 0.06, Panel));
        }

        // ── 终端（内嵌 pwsh 面板）──
        // 右栏四类页签（工作台 / 文件 / 终端 / 检查器）是同一块第二主题表面：
        // 终端底走与 `.workers-nav` 同一支玻璃配方（panel × chromeOpacity 的半透明），
        // 壁纸从底下透出来；字色跟随主题前景，浅色主题里不再出现「深底浅字」的黑框。
        B("CoaxTermBg", Alpha(Panel, ChromeOpacity));
        B("CoaxTermFg", Text);
        B("CoaxTermMuted", Muted);

        // ── 代码高亮：默认 VSCode Dark+ 组，内置 Light 主题在色板里换成浅底可读值 ──
        B("CoaxTokKeyword", TokKeywordValue);
        B("CoaxTokString", TokStringValue);
        B("CoaxTokComment", TokCommentValue);
        B("CoaxTokNumber", TokNumberValue);
        B("CoaxTokSymbol", TokSymbolValue);
        B("CoaxTokType", TokTypeValue);
        // 行内代码前景：参考端（VS Code 的 textPreformat 语义）是暖色，实测取色 #CC9962，
        // 与正文灰拉开距离；同族偏冷色在深底上读起来仍是"纯色"。
        B("CoaxInlineCodeFg", InlineCodeValue);
        // 文件引用（`path:line` 形态的行内代码）在参考端会变成锚点，取链接蓝 #6DB0F1。
        B("CoaxFileRefFg", FileRefValue);

        // D3：状态色审计落点 —— 终端铃铛闪光 / 旧面板提示边框共用一支暖黄（不散落字面值）。
        B("CoaxBell", BellValue);

        // ── 滚动条：nx `::-webkit-scrollbar{width:10px}`，thumb fg 22%
        //（2px 透明边把可见宽收成 6）、hover 34%。──
        B("CoaxScrollThumb", Over(Text, 0.22, bg));
        B("CoaxScrollThumbHover", Over(Text, 0.34, bg));
        B("CoaxScrollTrack", Over(Text, 0.03, bg));

        // 空态品牌辉光（dsh heroGlow 手法）：accent 椭圆，中心亮、边缘全透明。
        res["CoaxMarkGlow"] = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Alpha(Accent, 0.15), 0),
                new GradientStop(Alpha(Accent, 0), 0.74),
            },
        };

        // 品牌标记渐变：AcpMark.tsx 的 `#a5f3fc 0% → #c4b5fd 50% → #f5d0fe 100%`，
        // 原图是 24 视框上的 `x1=3 y1=2 x2=21 y2=22 userSpaceOnUse`，这里折算成相对起止点。
        res["CoaxBrandBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.125, 0.083, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.875, 0.917, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#a5f3fc"), 0),
                new GradientStop(Color.Parse("#c4b5fd"), 0.5),
                new GradientStop(Color.Parse("#f5d0fe"), 1),
            },
        };

        // nx 的 chrome 覆盖块用 `!important` 把页头底色换成
        // `color-mix(chrome-fill var(--chatacp-chrome-opacity-pct),transparent)`（chrome-fill = mix-panel），
        // 原先那条 accent 8% 的纵向渐变随之失效 —— 参考截图里页头是平的，正是这条覆盖的结果。
        B("CoaxHeaderBrush", Alpha(Panel, ChromeOpacity));
        // 顶层四页（TODO / 自动化 / 通知渠道 / 邮箱）的玻璃表面：全部保持真半透明、不按页面底预混，
        // 这样壁纸 + 洗色透出的同时 chromeOpacity 直接调节覆盖强度（0 = 只剩模糊壁纸）。
        // 行态用前景色 / accent 的 alpha 版本，暗色与内置 Light 都能在玻璃上成立。
        B("CoaxGlassTint", Alpha(Panel, ChromeOpacity));
        B("CoaxGlassRow", Alpha(Text, 0.035));
        B("CoaxGlassRowHover", Alpha(Text, 0.07));
        B("CoaxGlassRowSelected", Alpha(Accent, 0.16));
        B("CoaxGlassLine", Alpha(Line, 0.55));
        B("CoaxGlassEdge", Alpha(Text, 0.10));
        B("CoaxGlassOk", Alpha(OkValue, 0.16));
        B("CoaxGlassErr", Alpha(ErrValue, 0.16));
        B("CoaxGlassAccent", Alpha(Accent, 0.16));
        B("CoaxGlassNeutral", Alpha(Text, 0.08));
        res["CoaxBgBrush"] = new SolidColorBrush(bg);
        // `.changes` 的横向渐变：成功色 8% 自左向右淡出 + `color-mix(panel var(--chatacp-chrome-opacity-pct),
        // transparent)` 的 chrome 底色。底色保持真半透明：玻璃（blur + saturate）由视图里的
        // ChangesGlass 承担，这里若按页底色预乘成实色，这条带在亮壁纸上就是一块横贯中栏的深色平涂。
        var changesBase = Alpha(Panel, ChromeOpacity);
        res["CoaxChangesBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Alpha(Over(OkValue, 0.08, Panel), ChromeOpacity), 0),
                new GradientStop(changesBase, 0.45),
                new GradientStop(changesBase, 1),
            },
        };
        // `.plan-row` 的纵向渐变：紫色 7% 起，46% 处淡尽，下垫 fg 3%。
        res["CoaxPlanBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Over(PurpleValue, 0.07, Over(Text, 0.03, bg)), 0),
                new GradientStop(Over(Text, 0.03, bg), 0.46),
                new GradientStop(Over(Text, 0.03, bg), 1),
            },
        };
        // ChatACP `apply.ts::backgroundLayerCss` 的 `body::before`：壁纸之上再压一道
        // 左→右的缓和洗色（sidebar 底色 45% → 45% 处 12% → 右侧全透明），
        // 强度由 `opacity: image-weight * 0.55` 单独缩放（见 VM 的 WallpaperWashOpacity）。
        // 用底色而非 accent：它只负责压低左侧对比度让正文可读，不该给整个表面染色。
        res["CoaxWashBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Alpha(bg, 0.45), 0),
                new GradientStop(Alpha(bg, 0.12), 0.45),
                new GradientStop(Alpha(bg, 0.0), 1),
            },
        };

        // 渐变需要 Color 形态（SolidColorBrush 不能直接进 GradientStop）。
        res["CoaxAccentColor"] = Accent;
        res["CoaxPurpleColor"] = PurpleValue;

        S("CoaxThemeId", Id);
        S("CoaxThemeName", Name);
        S("CoaxThemeSubtitle", SubtitleText);
    }

    private static double LuminanceOf(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    /// <summary>实心徽章文字色：按 WCAG 相对亮度在白 / 深墨之间选对比度更高的一侧。</summary>
    private static Color BestContrastForeground(Color background)
    {
        static double Linear(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        var lb = 0.2126 * Linear(background.R) + 0.7152 * Linear(background.G) + 0.0722 * Linear(background.B);
        var white = Colors.White;
        var ink = Color.Parse("#101216");
        var li = 0.2126 * Linear(ink.R) + 0.7152 * Linear(ink.G) + 0.0722 * Linear(ink.B);
        var whiteContrast = 1.05 / (lb + 0.05);
        var inkContrast = (Math.Max(lb, li) + 0.05) / (Math.Min(lb, li) + 0.05);
        return whiteContrast >= inkContrast ? white : ink;
    }
}


