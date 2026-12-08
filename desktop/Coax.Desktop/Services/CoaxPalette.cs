using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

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
    string? HostSource = null)         // 宿主主题来源（设置面板与主题日志里显示）
{
    /// <summary>无主题包时的默认外观（对齐 ChatACP 内置 vscode-dark 包）。</summary>
    public static CoaxPalette Fallback { get; } = new(
        "coax-default",
        "Coax",
        "Grok Build 桌面版",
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
        null,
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
    public void Apply(Application app) => Apply(app.Resources);

    /// <summary>
    /// 写到指定资源字典。工作台子树挂自己的字典（对应 nx 的 <c>theme.workersUiTheme</c>：
    /// Workers webview 与侧栏各持一个主题包，颜色与背景图互不影响）。
    /// </summary>
    public void Apply(IResourceDictionary res)
    {
        var bg = Background;

        void B(string key, Color c) => res[key] = new SolidColorBrush(c);
        void S(string key, string s) => res[key] = s;

        B("CoaxBg", bg);
        B("CoaxPanel", Panel);
        B("CoaxPanelAlt", PanelAlt);
        B("CoaxFg", Text);
        B("CoaxMuted", Muted);
        B("CoaxLine", Line);
        B("CoaxAccent", Accent);
        B("CoaxAccentAlt", AccentAlt);
        B("CoaxSecondary", Secondary);
        B("CoaxHighlight", Highlight);
        var accentFg = LuminanceOf(Accent) > 0.6 ? Color.Parse("#101216") : Colors.White;
        B("CoaxAccentFg", accentFg);

        B("CoaxOk", OkValue);
        B("CoaxErr", ErrValue);
        B("CoaxWarn", WarnValue);
        B("CoaxRunning", RunningValue);
        B("CoaxPurple", PurpleValue);

        // 用户气泡权威 = extension.js 注入的覆盖规则（它排在 nx 样式表之后，且带 !important）：
        //   `.messages .msg.user{background:color-mix(var(--chatacp-mix-accent) 28%,transparent) !important}`
        // nx 自带的 `.next-app .msg.user{background:…--nx-ok 24%…}` 因此不会生效；
        // 参考图实测卡内 rgb(48,51,62) 落在 accent 28%（49,52,63）上，ok 24% 会给 (49,78,60)。
        // 边框仍走 nx 的 `.msg.user{border:1px solid color-mix(--nx-ok 40%,transparent)}`（参考图边缘发绿）。
        B("CoaxUserBg", Over(Accent, 0.28, bg));
        B("CoaxUserBorder", Over(OkValue, 0.40, bg));
        B("CoaxUserLabel", Text);
        // color-mix 会把源色自身的 alpha 一并乘进比例，宿主选中底常带 alpha（#67769660→减半后 0.19），
        // 所以这里用 42% × alpha，而不是固定 42%，否则气泡会比参考图亮 25 级。
        B("CoaxAgentBg", Over(SelectionInactiveColor, SelectionInactiveColor.A / 255.0 * 0.42,
                              Color.FromArgb(255, bg.R, bg.G, bg.B)));
        B("CoaxAgentBorder", Over(Line, 0.70, bg));
        B("CoaxLabel", Over(Text, 0.55, bg));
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
        B("CoaxMuted65", Over(Muted, 0.65, bg));
        B("CoaxMuted70", Over(Muted, 0.70, bg));
        // 正文级说明文字（空态描述、设置项说明、品牌副标题这类 10-12px 次级文案）需要比
        // 装饰性 muted 更亮一档；65/45 只用于描边、圆珠与图标。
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
        B("CoaxPurple80", Over(PurpleValue, 0.80, bg));
        B("CoaxRunning62", Over(RunningValue, 0.62, bg));
        B("CoaxRunning16", Over(RunningValue, 0.16, bg));
        B("CoaxOk65", Over(OkValue, 0.65, bg));
        B("CoaxOkBg20", Over(OkValue, 0.20, bg));
        // nx accent 实心主按钮的 hover：`color-mix(in srgb, accent 88%, bg)`。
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
        B("CoaxSelectChevron", Color.FromRgb(0x81, 0x85, 0x8C));
        // `.send-btn:hover:not(:disabled){background:color-mix(in srgb,accent 84%,#fff)}`。
        B("CoaxSendHover", Mix(Accent, Colors.White, 0.16));
        // `.send-btn.cancel:hover:not(:disabled){background:color-mix(in srgb,err 34%,transparent)}`。
        B("CoaxErrBg34", Over(ErrValue, 0.34, bg));
        // nx `select:focus{box-shadow:0 0 0 1px color-mix(in srgb,accent 45%,transparent)}`：
        // 焦点环是 BoxShadows，必须存解析好的 BoxShadows 而不是画刷。
        var accent45 = Alpha(Accent, 0.45);
        res["CoaxFocusRing"] = BoxShadows.Parse(
            $"0 0 0 1 #{accent45.A:X2}{accent45.R:X2}{accent45.G:X2}{accent45.B:X2}");
        // nx `.composer-shell:focus-within{box-shadow:0 0 0 3px color-mix(accent 14%,transparent),
        // 0 1px 2px #00000038, 0 6px 20px #00000047, 0 16px 40px #0000002e}`。
        // 外投影收成能落在页边距里的三档（2 / 8 / 18），远层保留但只贡献边缘的过渡。
        var accent14 = Alpha(Accent, 0.14);
        res["CoaxComposerFocusShadow"] = BoxShadows.Parse(
            $"0 0 0 3 #{accent14.A:X2}{accent14.R:X2}{accent14.G:X2}{accent14.B:X2}, " +
            "0 0 0 1 #59000000, 0 1 2 0 #5C000000, 0 2 10 0 #47000000, 0 6 16 0 #33000000, 0 12 28 0 #26000000");
        // nx `… #send:not(:disabled){box-shadow:0 0 0 1px accent 40%}` / `:hover` 62%。
        var accent40 = Alpha(Accent, 0.40);
        var accent62 = Alpha(Accent, 0.62);
        res["CoaxSendRing"] = BoxShadows.Parse(
            $"0 0 0 1 #{accent40.A:X2}{accent40.R:X2}{accent40.G:X2}{accent40.B:X2}");
        res["CoaxSendRingHover"] = BoxShadows.Parse(
            $"0 0 0 1 #{accent62.A:X2}{accent62.R:X2}{accent62.G:X2}{accent62.B:X2}");

        // ── Fluent 控件基态：盖掉主题自带的半透明白 / 纯白 ──
        // Avalonia.Themes.Fluent 的暗色 Button/ToggleButton/RepeatButton 把 hover 底写成
        // #FFFFFFFF、按下 #66FFFFFF，CheckBox 按下也落 #66FFFFFF，Tab 选中文字是纯白。
        // 没有单独声明状态的类（以及所有类的按下态）点击后就会留一块白。
        // 下面直接覆盖各控件 ControlTheme 读取的资源键：应用资源先于主题字典命中，
        // 控件自己的 `:pointerover` / `:pressed` 类样式仍然优先。
        var btnBase = Over(Text, 0.06, bg);
        var btnHover = Over(Text, 0.12, bg);
        var btnPressed = Over(Text, 0.20, bg);
        var btnDisabled = Over(Text, 0.03, bg);
        var controlEdge = Over(Text, 0.35, bg);
        var controlEdgeHover = Over(Accent, 0.70, bg);
        var accentHover = Mix(bg, Accent, 0.88);
        var accentPressed = Mix(bg, Accent, 0.80);
        var accentDisabled = Over(Text, 0.12, bg);

        // Button / ToggleButton / RepeatButton 共用同一套状态键（前缀不同）。
        void ButtonStates(string prefix)
        {
            B(prefix + "Background", btnBase);
            B(prefix + "BackgroundPointerOver", btnHover);
            B(prefix + "BackgroundPressed", btnPressed);
            B(prefix + "BackgroundDisabled", btnDisabled);
            B(prefix + "BorderBrush", Colors.Transparent);
            B(prefix + "BorderBrushPointerOver", Colors.Transparent);
            B(prefix + "BorderBrushPressed", Colors.Transparent);
            B(prefix + "BorderBrushDisabled", Colors.Transparent);
            B(prefix + "Foreground", Text);
            B(prefix + "ForegroundPointerOver", Text);
            B(prefix + "ForegroundPressed", Text);
            B(prefix + "ForegroundDisabled", Muted);
        }

        ButtonStates("Button");
        ButtonStates("ToggleButton");
        ButtonStates("RepeatButton");

        // 切换态的选中 / 不确定：实心 accent，不用主题默认的 #0078D7。
        B("ToggleButtonBackgroundChecked", Accent);
        B("ToggleButtonBackgroundCheckedPointerOver", accentHover);
        B("ToggleButtonBackgroundCheckedPressed", accentPressed);
        B("ToggleButtonBackgroundCheckedDisabled", accentDisabled);
        B("ToggleButtonBackgroundIndeterminate", Over(Accent, 0.30, bg));
        B("ToggleButtonBackgroundIndeterminatePointerOver", Over(Accent, 0.38, bg));
        B("ToggleButtonBackgroundIndeterminatePressed", Over(Accent, 0.46, bg));
        B("ToggleButtonBackgroundIndeterminateDisabled", accentDisabled);
        B("ToggleButtonBorderBrushChecked", Colors.Transparent);
        B("ToggleButtonBorderBrushCheckedPointerOver", Colors.Transparent);
        B("ToggleButtonBorderBrushCheckedPressed", Colors.Transparent);
        B("ToggleButtonBorderBrushCheckedDisabled", Colors.Transparent);
        B("ToggleButtonBorderBrushIndeterminate", Colors.Transparent);
        B("ToggleButtonBorderBrushIndeterminatePointerOver", Colors.Transparent);
        B("ToggleButtonBorderBrushIndeterminatePressed", Colors.Transparent);
        B("ToggleButtonBorderBrushIndeterminateDisabled", Colors.Transparent);
        B("ToggleButtonForegroundChecked", accentFg);
        B("ToggleButtonForegroundCheckedPointerOver", accentFg);
        B("ToggleButtonForegroundCheckedPressed", accentFg);
        B("ToggleButtonForegroundCheckedDisabled", Muted);
        B("ToggleButtonForegroundIndeterminate", Text);
        B("ToggleButtonForegroundIndeterminatePointerOver", Text);
        B("ToggleButtonForegroundIndeterminatePressed", Text);
        B("ToggleButtonForegroundIndeterminateDisabled", Muted);

        // `.accent` 按钮（Fluent 的 ControlTheme 分支）：与主题强调色同源。
        B("AccentButtonBackground", Accent);
        B("AccentButtonBackgroundPointerOver", accentHover);
        B("AccentButtonBackgroundPressed", accentPressed);
        B("AccentButtonBackgroundDisabled", accentDisabled);
        B("AccentButtonBorderBrush", Colors.Transparent);
        B("AccentButtonBorderBrushPointerOver", Colors.Transparent);
        B("AccentButtonBorderBrushPressed", Colors.Transparent);
        B("AccentButtonBorderBrushDisabled", Colors.Transparent);
        B("AccentButtonForeground", accentFg);
        B("AccentButtonForegroundPointerOver", accentFg);
        B("AccentButtonForegroundPressed", accentFg);
        B("AccentButtonForegroundDisabled", Muted);

        // CheckBox：未选中的描边、按下时的方框底、选中 / 不确定态的填充都改走主题色。
        B("CheckBoxBackgroundUnchecked", Colors.Transparent);
        B("CheckBoxBackgroundUncheckedPointerOver", Colors.Transparent);
        B("CheckBoxBackgroundUncheckedPressed", Over(Text, 0.06, bg));
        B("CheckBoxBackgroundUncheckedDisabled", Colors.Transparent);
        B("CheckBoxBorderBrushUnchecked", Colors.Transparent);
        B("CheckBoxBorderBrushUncheckedPointerOver", Colors.Transparent);
        B("CheckBoxBorderBrushUncheckedPressed", Colors.Transparent);
        B("CheckBoxBorderBrushUncheckedDisabled", Colors.Transparent);
        B("CheckBoxBackgroundChecked", Colors.Transparent);
        B("CheckBoxBackgroundCheckedPointerOver", Colors.Transparent);
        B("CheckBoxBackgroundCheckedPressed", Colors.Transparent);
        B("CheckBoxBackgroundCheckedDisabled", Colors.Transparent);
        B("CheckBoxBorderBrushChecked", Colors.Transparent);
        B("CheckBoxBorderBrushCheckedPointerOver", Colors.Transparent);
        B("CheckBoxBorderBrushCheckedPressed", Colors.Transparent);
        B("CheckBoxBorderBrushCheckedDisabled", Colors.Transparent);
        B("CheckBoxBackgroundIndeterminate", Colors.Transparent);
        B("CheckBoxBackgroundIndeterminatePointerOver", Colors.Transparent);
        B("CheckBoxBackgroundIndeterminatePressed", Colors.Transparent);
        B("CheckBoxBackgroundIndeterminateDisabled", Colors.Transparent);
        B("CheckBoxBorderBrushIndeterminate", Colors.Transparent);
        B("CheckBoxBorderBrushIndeterminatePointerOver", Colors.Transparent);
        B("CheckBoxBorderBrushIndeterminatePressed", Colors.Transparent);
        B("CheckBoxBorderBrushIndeterminateDisabled", Colors.Transparent);
        B("CheckBoxCheckBackgroundFillUnchecked", Colors.Transparent);
        B("CheckBoxCheckBackgroundFillUncheckedPointerOver", Colors.Transparent);
        B("CheckBoxCheckBackgroundFillUncheckedPressed", Over(Text, 0.12, bg));
        B("CheckBoxCheckBackgroundFillUncheckedDisabled", Colors.Transparent);
        B("CheckBoxCheckBackgroundStrokeUnchecked", controlEdge);
        B("CheckBoxCheckBackgroundStrokeUncheckedPointerOver", controlEdgeHover);
        B("CheckBoxCheckBackgroundStrokeUncheckedPressed", Accent);
        B("CheckBoxCheckBackgroundStrokeUncheckedDisabled", Over(Text, 0.18, bg));
        B("CheckBoxCheckBackgroundFillChecked", Accent);
        B("CheckBoxCheckBackgroundFillCheckedPointerOver", accentHover);
        B("CheckBoxCheckBackgroundFillCheckedPressed", accentPressed);
        B("CheckBoxCheckBackgroundFillCheckedDisabled", accentDisabled);
        B("CheckBoxCheckBackgroundStrokeChecked", Accent);
        B("CheckBoxCheckBackgroundStrokeCheckedPointerOver", accentHover);
        B("CheckBoxCheckBackgroundStrokeCheckedPressed", accentPressed);
        B("CheckBoxCheckBackgroundStrokeCheckedDisabled", accentDisabled);
        B("CheckBoxCheckBackgroundFillIndeterminate", Accent);
        B("CheckBoxCheckBackgroundFillIndeterminatePointerOver", accentHover);
        B("CheckBoxCheckBackgroundFillIndeterminatePressed", accentPressed);
        B("CheckBoxCheckBackgroundFillIndeterminateDisabled", accentDisabled);
        B("CheckBoxCheckBackgroundStrokeIndeterminate", Accent);
        B("CheckBoxCheckBackgroundStrokeIndeterminatePointerOver", accentHover);
        B("CheckBoxCheckBackgroundStrokeIndeterminatePressed", accentPressed);
        B("CheckBoxCheckBackgroundStrokeIndeterminateDisabled", accentDisabled);
        B("CheckBoxCheckGlyphForegroundUnchecked", Colors.Transparent);
        B("CheckBoxCheckGlyphForegroundUncheckedPointerOver", Text);
        B("CheckBoxCheckGlyphForegroundUncheckedPressed", Text);
        B("CheckBoxCheckGlyphForegroundUncheckedDisabled", Colors.Transparent);
        B("CheckBoxCheckGlyphForegroundChecked", accentFg);
        B("CheckBoxCheckGlyphForegroundCheckedPointerOver", accentFg);
        B("CheckBoxCheckGlyphForegroundCheckedPressed", accentFg);
        B("CheckBoxCheckGlyphForegroundCheckedDisabled", Muted);
        B("CheckBoxCheckGlyphForegroundIndeterminate", accentFg);
        B("CheckBoxCheckGlyphForegroundIndeterminatePointerOver", accentFg);
        B("CheckBoxCheckGlyphForegroundIndeterminatePressed", accentFg);
        B("CheckBoxCheckGlyphForegroundIndeterminateDisabled", Muted);
        B("CheckBoxForegroundUnchecked", Text);
        B("CheckBoxForegroundUncheckedPointerOver", Text);
        B("CheckBoxForegroundUncheckedPressed", Text);
        B("CheckBoxForegroundUncheckedDisabled", Muted);
        B("CheckBoxForegroundChecked", Text);
        B("CheckBoxForegroundCheckedPointerOver", Text);
        B("CheckBoxForegroundCheckedPressed", Text);
        B("CheckBoxForegroundCheckedDisabled", Muted);
        B("CheckBoxForegroundIndeterminate", Text);
        B("CheckBoxForegroundIndeterminatePointerOver", Text);
        B("CheckBoxForegroundIndeterminatePressed", Text);
        B("CheckBoxForegroundIndeterminateDisabled", Muted);

        // RadioButton：外圈描边与选中实心都走主题色，避免白描边与 #0078D7 默认强调色。
        B("RadioButtonBackground", Colors.Transparent);
        B("RadioButtonBackgroundPointerOver", Colors.Transparent);
        B("RadioButtonBackgroundPressed", Over(Text, 0.06, bg));
        B("RadioButtonBackgroundDisabled", Colors.Transparent);
        B("RadioButtonBorderBrush", Colors.Transparent);
        B("RadioButtonBorderBrushPointerOver", Colors.Transparent);
        B("RadioButtonBorderBrushPressed", Colors.Transparent);
        B("RadioButtonBorderBrushDisabled", Colors.Transparent);
        B("RadioButtonOuterEllipseStroke", controlEdge);
        B("RadioButtonOuterEllipseStrokePointerOver", controlEdgeHover);
        B("RadioButtonOuterEllipseStrokePressed", Accent);
        B("RadioButtonOuterEllipseStrokeDisabled", Over(Text, 0.18, bg));
        B("RadioButtonOuterEllipseFill", Colors.Transparent);
        B("RadioButtonOuterEllipseFillPointerOver", Colors.Transparent);
        B("RadioButtonOuterEllipseFillPressed", Colors.Transparent);
        B("RadioButtonOuterEllipseFillDisabled", Colors.Transparent);
        B("RadioButtonOuterEllipseCheckedFill", Accent);
        B("RadioButtonOuterEllipseCheckedFillPointerOver", accentHover);
        B("RadioButtonOuterEllipseCheckedFillPressed", accentPressed);
        B("RadioButtonOuterEllipseCheckedFillDisabled", accentDisabled);
        B("RadioButtonOuterEllipseCheckedStroke", Accent);
        B("RadioButtonOuterEllipseCheckedStrokePointerOver", accentHover);
        B("RadioButtonOuterEllipseCheckedStrokePressed", accentPressed);
        B("RadioButtonOuterEllipseCheckedStrokeDisabled", accentDisabled);
        B("RadioButtonCheckGlyphFill", accentFg);
        B("RadioButtonCheckGlyphFillPointerOver", accentFg);
        B("RadioButtonCheckGlyphFillPressed", accentFg);
        B("RadioButtonCheckGlyphFillDisabled", Muted);
        B("RadioButtonCheckGlyphStroke", Colors.Transparent);
        B("RadioButtonCheckGlyphStrokePointerOver", Colors.Transparent);
        B("RadioButtonCheckGlyphStrokePressed", Colors.Transparent);
        B("RadioButtonCheckGlyphStrokeDisabled", Colors.Transparent);
        B("RadioButtonForeground", Text);
        B("RadioButtonForegroundPointerOver", Text);
        B("RadioButtonForegroundPressed", Text);
        B("RadioButtonForegroundDisabled", Muted);

        // TabItem：选中底 / 悬停底 / 指示条都走主题色，文字不再落到纯白。
        B("TabItemHeaderBackgroundUnselected", Colors.Transparent);
        B("TabItemHeaderBackgroundUnselectedPointerOver", Over(Text, 0.09, bg));
        B("TabItemHeaderBackgroundUnselectedPressed", Over(Text, 0.14, bg));
        B("TabItemHeaderBackgroundDisabled", Colors.Transparent);
        B("TabItemHeaderBackgroundSelected", Over(Text, 0.06, bg));
        B("TabItemHeaderBackgroundSelectedPointerOver", Over(Text, 0.10, bg));
        B("TabItemHeaderBackgroundSelectedPressed", Over(Text, 0.14, bg));
        B("TabItemHeaderForegroundUnselected", Muted);
        B("TabItemHeaderForegroundUnselectedPointerOver", Text);
        B("TabItemHeaderForegroundUnselectedPressed", Text);
        B("TabItemHeaderForegroundDisabled", Muted);
        B("TabItemHeaderForegroundSelected", Text);
        B("TabItemHeaderForegroundSelectedPointerOver", Text);
        B("TabItemHeaderForegroundSelectedPressed", Text);
        B("TabItemHeaderSelectedPipeFill", Accent);

        // MenuFlyoutItem（MenuItem 的浮层外观）：悬停 / 按下用主题前景混色，不用白色叠层。
        B("MenuFlyoutItemBackground", Colors.Transparent);
        B("MenuFlyoutItemBackgroundPointerOver", Over(Text, 0.08, bg));
        B("MenuFlyoutItemBackgroundPressed", Over(Text, 0.14, bg));
        B("MenuFlyoutItemBackgroundDisabled", Colors.Transparent);
        B("MenuFlyoutItemForeground", Text);
        B("MenuFlyoutItemForegroundPointerOver", Text);
        B("MenuFlyoutItemForegroundPressed", Text);
        B("MenuFlyoutItemForegroundDisabled", Muted);
        B("MenuFlyoutItemKeyboardAcceleratorTextForeground", Muted);
        B("MenuFlyoutItemKeyboardAcceleratorTextForegroundPointerOver", Muted);
        B("MenuFlyoutItemKeyboardAcceleratorTextForegroundPressed", Muted);
        B("MenuFlyoutItemKeyboardAcceleratorTextForegroundDisabled", Over(Text, 0.30, bg));

        // 键盘焦点环：Fluent 的 FocusAdornerTemplate 取这两支画刷（外 2px / 内 1px）。
        // 主题默认是 #FFFFFFFF + #99000000，键盘 Tab 时就是一圈白框；换成强调色 + 页底护边。
        B("SystemControlFocusVisualPrimaryBrush", Accent);
        B("SystemControlFocusVisualSecondaryBrush", Over(bg, 0.92, bg));

        // ── 终端（内嵌 pwsh 面板）──
        // 右栏四类页签（工作台 / 文件 / 终端 / 检查器）是同一块第二主题表面：
        // 终端底走与 `.workers-nav` 同一支玻璃配方（panel × chromeOpacity 的半透明），
        // 壁纸从底下透出来；字色跟随主题前景，浅色主题里不再出现「深底浅字」的黑框。
        B("CoaxTermBg", Alpha(Panel, ChromeOpacity));
        B("CoaxTermFg", Text);
        B("CoaxTermMuted", Muted);

        // ── 代码高亮（VSCode Dark+ 亮色组；浅色主题下的深色值在深底上不可读）──
        B("CoaxTokKeyword", Color.Parse("#569cd6"));
        B("CoaxTokString", Color.Parse("#ce9178"));
        B("CoaxTokComment", Color.Parse("#6a9955"));
        B("CoaxTokNumber", Color.Parse("#b5cea8"));
        B("CoaxTokSymbol", Color.Parse("#dcdcaa"));
        B("CoaxTokType", Color.Parse("#4ec9b0"));
        // 行内代码前景：参考端（VS Code 的 textPreformat 语义）是暖色，实测取色 #CC9962，
        // 与正文灰拉开距离；同族偏冷色在深底上读起来仍是"纯色"。
        B("CoaxInlineCodeFg", Color.Parse("#cc9962"));
        // 文件引用（`path:line` 形态的行内代码）在参考端会变成锚点，取链接蓝 #6DB0F1。
        B("CoaxFileRefFg", Color.Parse("#6db0f1"));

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
}


