using Avalonia;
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
    string? ImagePath)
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

    // 与 ChatACP 同源的语义色（VS Code charts / testing tokens）。
    public static Color Ok => Color.Parse("#3fb950");
    public static Color Err => Color.Parse("#f85149");
    public static Color Warn => Color.Parse("#d29922");
    public static Color Running => Color.Parse("#2f81f7");
    public static Color Purple => Color.Parse("#a371f7");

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

    /// <summary>把半透明色叠在不透明底色上（等价 CSS 的 color-mix(..., transparent) 落到页面底色）。</summary>
    public Color Over(Color top, double alpha, Color backdrop) =>
        Mix(backdrop, Color.FromArgb(255, top.R, top.G, top.B), alpha);

    public Color Alpha(Color c, double alpha) => Color.FromArgb((byte)Math.Round(255 * Math.Clamp(alpha, 0, 1)), c.R, c.G, c.B);

    public double Luminance => (0.2126 * Text.R + 0.7152 * Text.G + 0.0722 * Text.B) / 255.0;

    public void Apply(Application app)
    {
        var res = app.Resources;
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
        B("CoaxAccentFg", LuminanceOf(Accent) > 0.6 ? Color.Parse("#101216") : Colors.White);

        B("CoaxOk", Ok);
        B("CoaxErr", Err);
        B("CoaxWarn", Warn);
        B("CoaxRunning", Running);
        B("CoaxPurple", Purple);

        // 气泡：`.msg.user`（成功色 24% / 边 40%）、`.msg.assistant`（面板 42% / 线 70%）。
        B("CoaxUserBg", Over(Ok, 0.24, bg));
        B("CoaxUserBorder", Over(Ok, 0.40, bg));
        B("CoaxUserLabel", Mix(Ok, Text, 0.25));
        B("CoaxAgentBg", Over(PanelAlt, 0.42, Color.FromArgb(255, bg.R, bg.G, bg.B)));
        B("CoaxAgentBorder", Over(Line, 0.70, bg));
        B("CoaxLabel", Over(Text, 0.55, bg));
        B("CoaxLink", Mix(Secondary, Text, 0.15));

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
        B("CoaxComposerBg", Over(PanelAlt, 0.92, bg));
        B("CoaxRowHoverBg", Over(Text, 0.06, bg));
        B("CoaxMenuBg", Over(Mix(Panel, bg, 0.04), 1.0, bg));
        B("CoaxRailColor", Over(Line, 0.85, bg));

        // next.css 里的次级混色（边框/描边/珠/胶囊），逐个预计算。
        B("CoaxLine55", Over(Line, 0.55, bg));
        B("CoaxLine45", Over(Line, 0.45, bg));
        B("CoaxLine70", Over(Line, 0.70, bg));
        // next.css `.workers-nav`（工作台左栏）：右边线 line 82%，底色 panel 82%。
        B("CoaxLine82", Over(Line, 0.82, bg));
        B("CoaxNavBg", Over(Panel, 0.82, bg));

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
        B("CoaxFg09", Over(Text, 0.09, bg));
        B("CoaxFg05", Over(Text, 0.05, bg));
        B("CoaxFg035", Over(Text, 0.035, bg));
        B("CoaxMuted65", Over(Muted, 0.65, bg));
        B("CoaxPurple13", Over(Purple, 0.13, bg));
        B("CoaxPurpleBorder", Over(Purple, 0.45, bg));
        B("CoaxPurpleBorder32", Over(Purple, 0.32, bg));
        B("CoaxOkBg18", Over(Ok, 0.18, bg));
        B("CoaxOkBg26", Over(Ok, 0.26, bg));
        B("CoaxWarnBg18", Over(Warn, 0.18, bg));
        // next.css `.mini-btn.undo`（err 12% 底 / 35% 边）与 hover（err 22%）。
        B("CoaxErrBg12", Over(Err, 0.12, bg));
        B("CoaxErrBg22", Over(Err, 0.22, bg));
        B("CoaxErrBorder", Over(Err, 0.35, bg));
        // 待办清单与状态胶囊：`.plan-row` 左边 3px purple 85%、`.plan-box` 边框 fg 28%、
        // 进行中 running 62%/16%、完成 ok 65%/20%（均按 nx 的 mix 配方）。
        B("CoaxFg28", Over(Text, 0.28, bg));
        B("CoaxPurple85", Over(Purple, 0.85, bg));
        B("CoaxPurple80", Over(Purple, 0.80, bg));
        B("CoaxRunning62", Over(Running, 0.62, bg));
        B("CoaxRunning16", Over(Running, 0.16, bg));
        B("CoaxOk65", Over(Ok, 0.65, bg));
        B("CoaxOkBg20", Over(Ok, 0.20, bg));
        // nx accent 实心主按钮的 hover：`color-mix(in srgb, accent 88%, bg)`。
        B("CoaxAccent88", Mix(bg, Accent, 0.88));
        // 珠描边：nx 里各 kind 用 42%~45% 的同色描边。
        B("CoaxRunningBorder", Over(Running, 0.45, bg));
        B("CoaxWarnBorder", Over(Warn, 0.45, bg));
        B("CoaxOkBorder", Over(Ok, 0.42, bg));

        // 第三轮补齐：nx 各组件用到的次级混色（一一对应 CSS 的 color-mix 配方）。
        B("CoaxFg07", Over(Text, 0.07, bg));
        B("CoaxFg10", Over(Text, 0.10, bg));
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
        B("CoaxPurple82", Mix(Purple, Text, 0.18));
        B("CoaxLine80", Over(Line, 0.80, bg));
        B("CoaxLine85", Over(Line, 0.85, bg));
        B("CoaxLine88", Over(Line, 0.88, bg));
        B("CoaxLine90", Over(Line, 0.90, bg));
        B("CoaxLine95", Over(Line, 0.95, bg));
        B("CoaxAccent12", Over(Accent, 0.12, bg));
        B("CoaxAccent14", Over(Accent, 0.14, bg));
        B("CoaxAccent16", Over(Accent, 0.16, bg));
        B("CoaxAccent20", Over(Accent, 0.20, bg));
        B("CoaxAccent22", Over(Accent, 0.22, bg));
        B("CoaxAccent30", Over(Accent, 0.30, bg));
        B("CoaxAccent32", Over(Accent, 0.32, bg));
        // 多步提问：`.elic-dot--answered` 底 accent 26%、`.elic-progress` 边 accent 40%、
        // `.elic-option--active .elic-option-desc` 用 color-mix(accent 65%, fg)。
        B("CoaxAccent26", Over(Accent, 0.26, bg));
        B("CoaxAccent40", Over(Accent, 0.40, bg));
        B("CoaxAccent65", Mix(Accent, Text, 0.35));
        B("CoaxAccent45", Over(Accent, 0.45, bg));
        B("CoaxAccent55", Over(Accent, 0.55, bg));
        B("CoaxOkBg04", Over(Ok, 0.04, bg));
        B("CoaxOkBg07", Over(Ok, 0.07, bg));
        B("CoaxOkBg08", Over(Ok, 0.08, bg));
        B("CoaxOkBg10", Over(Ok, 0.10, bg));
        B("CoaxOkBorder30", Over(Ok, 0.30, bg));
        B("CoaxOkBorder45", Over(Ok, 0.45, bg));
        B("CoaxOkRing16", Over(Ok, 0.16, bg));
        B("CoaxWarnBg08", Over(Warn, 0.08, bg));
        B("CoaxWarnBg26", Over(Warn, 0.26, bg));
        B("CoaxWarnBorder50", Over(Warn, 0.50, bg));
        B("CoaxErrBg07", Over(Err, 0.07, bg));
        B("CoaxErrBg08", Over(Err, 0.08, bg));
        B("CoaxErrBorder45", Over(Err, 0.45, bg));
        B("CoaxRunningBg08", Over(Running, 0.08, bg));
        B("CoaxFg03", Over(Text, 0.03, bg));
        B("CoaxRunningBg14", Over(Running, 0.14, bg));
        B("CoaxOkBg14", Over(Ok, 0.14, bg));
        B("CoaxPurpleBg14", Over(Purple, 0.14, bg));
        B("CoaxWarnBg14", Over(Warn, 0.14, bg));
        B("CoaxRunning45", Over(Running, 0.45, bg));
        B("CoaxWarnBorder45", Over(Warn, 0.45, bg));
        B("CoaxOk80Muted", Mix(Muted, Ok, 0.80));
        B("CoaxErr85Muted", Mix(Muted, Err, 0.85));
        B("CoaxPanel55", Over(Panel, 0.55, bg));
        B("CoaxPanel78", Over(Panel, 0.78, bg));
        B("CoaxPanel88", Over(Panel, 0.88, bg));
        B("CoaxPanel92", Over(Panel, 0.92, bg));
        // `.ins-card{background:color-mix(in srgb,var(--nx-panel-alt) 55%,transparent)}`。
        B("CoaxPanelAlt55", Over(PanelAlt, 0.55, bg));

        // 渐变与动画令牌
        res["CoaxHeaderBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Mix(Panel, Accent, 0.08), 0),
                new GradientStop(Panel, 1),
            },
        };
        res["CoaxBgBrush"] = new SolidColorBrush(bg);
        // `.changes` 的横向渐变：成功色 8% 自左向右淡出，叠在面板色上。
        res["CoaxChangesBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Over(Ok, 0.08, Over(Panel, 0.92, bg)), 0),
                new GradientStop(Over(Panel, 0.92, bg), 0.45),
                new GradientStop(Over(Panel, 0.92, bg), 1),
            },
        };
        // `.plan-row` 的纵向渐变：紫色 7% 起，46% 处淡尽，下垫 fg 3%。
        res["CoaxPlanBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Over(Purple, 0.07, Over(Text, 0.03, bg)), 0),
                new GradientStop(Over(Text, 0.03, bg), 0.46),
                new GradientStop(Over(Text, 0.03, bg), 1),
            },
        };
        // `.usage-fill`：accent 70% 与 running 混色渐变到纯 accent。
        res["CoaxUsageBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Mix(Running, Accent, 0.7), 0),
                new GradientStop(Accent, 1),
            },
        };
        res["CoaxWashBrush"] = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, -0.1, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, -0.1, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.8, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.4, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Alpha(Accent, 0.10), 0),
                new GradientStop(Alpha(Accent, 0.0), 1),
            },
        };

        // 渐变需要 Color 形态（SolidColorBrush 不能直接进 GradientStop）。
        res["CoaxAccentColor"] = Accent;
        res["CoaxPurpleColor"] = Purple;

        // nx `.usage-bar{box-shadow:inset 0 0 0 1px fg 8%}`：描边色要按主题算，故整条阴影作资源给出。
        var fg08 = Alpha(Text, 0.08);
        res["CoaxUsageBarShadow"] = BoxShadows.Parse(
            $"inset 0 0 0 1 #{fg08.R:X2}{fg08.G:X2}{fg08.B:X2}{fg08.A:X2}");

        S("CoaxThemeId", Id);
        S("CoaxThemeName", Name);
        S("CoaxThemeSubtitle", SubtitleText);
    }

    private static double LuminanceOf(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
}
