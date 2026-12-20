using Avalonia;
using Avalonia.Media;

namespace Coax.Desktop.Services;

/// <summary>
/// 字体与字号的唯一写入口（P1 启动骨架）：窗口创建前 <see cref="Apply(Application, Spec)"/> 写一次，
/// 首帧就是最终字号；视图模型接管后按属性值再写一次同值。
/// 这些键都是 <c>DynamicResource</c> 的消费对象，窗口树已建好后再写会触发整屏重新解析（见启动基线）。
/// </summary>
public static class CoaxFonts
{
    public const string DefaultUiFont = "LXGW WenKai,Cascadia Mono";

    /// <summary>旧版本把默认值一并写回了配置；这一档按「没选过」处理，否则新默认对老配置不生效。</summary>
    public const string LegacyDefaultUiFont = "Inter,Segoe UI,system-ui,sans-serif";

    /// <summary>一组字体设置（100% 逻辑字号；实际写资源时乘系统文字缩放）。</summary>
    public sealed record Spec(string UiFont, double Chat, double Input, double Chrome, double Mono, double Thought);

    /// <summary>启动前从 <c>agents.json</c> 读一次（缺省与 XAML 内默认值一致）。</summary>
    public static Spec ReadSpec()
    {
        var config = SharedConfig.AgentsReadOnly;
        var configured = config.GetString("ui", "fontFamily");
        var ui = string.IsNullOrWhiteSpace(configured) || configured == LegacyDefaultUiFont
            ? DefaultUiFont
            : configured;
        return new Spec(ui,
            Math.Clamp(config.GetDouble("ui", "chatFontSize") ?? 13, 9, 28),
            Math.Clamp(config.GetDouble("ui", "inputFontSize") ?? 13, 9, 28),
            Math.Clamp(config.GetDouble("ui", "chromeFontSize") ?? 12, 9, 28),
            Math.Clamp(config.GetDouble("ui", "monoFontSize") ?? 12, 9, 28),
            Math.Clamp(config.GetDouble("ui", "thoughtFontSize") ?? 12, 9, 28));
    }

    /// <summary>把字体设置写进 <c>Application.Resources</c>（DynamicResource 引用即时生效）。</summary>
    public static void Apply(Application app, Spec spec)
    {
        var res = app.Resources;
        res["CoaxFontUi"] = new FontFamily(spec.UiFont);
        // G6：设置页存的是「100% 下的逻辑字号」，实际字号再乘系统文字缩放；
        // 派生档位一律按放大后的正文算，免得 200% 时标题与正文挤到一起。
        var chat = TextScale.Point(spec.Chat);
        var thought = TextScale.Point(spec.Thought);
        var mono = TextScale.Point(spec.Mono);
        var chrome = TextScale.Point(spec.Chrome);
        res["CoaxFsChat"] = chat;
        res["CoaxFsInput"] = TextScale.Point(spec.Input);
        res["CoaxFsChrome"] = chrome;
        res["CoaxFsMono"] = mono;
        // X-11：小字号与徽标专用令牌（随界面 / 等宽字号缩放，并设可读下限）。
        res["CoaxFsBadge"] = Math.Round(Math.Max(10, chrome * 0.83), 1);
        res["CoaxFsCaption"] = Math.Round(Math.Max(11, chrome * 0.92), 1);
        res["CoaxFsMonoSmall"] = Math.Round(Math.Max(10.5, mono * 0.88), 1);
        res["CoaxFsBrand"] = TextScale.Point(26);
        // 派生档位跟着主字号缩放：行高 1.6 / 思考 1.55 / 代码与行内 0.87–0.92em /
        // 标题 1.31·1.15·1.04em（ChatACP 的 `.md-body` 用 em 相对正文，代码块上与代码区字号联动）。
        res["CoaxFsChatLine"] = Math.Round(chat * 1.6, 1);
        res["CoaxThoughtTailHeight"] = Math.Round(chat * 1.6 * 3, 1);
        res["CoaxFsThought"] = thought;
        res["CoaxFsThoughtLine"] = Math.Round(thought * 1.55, 1);
        res["CoaxFsThoughtMeta"] = Math.Round(Math.Max(10, thought * 0.88), 1);
        res["CoaxFsCode"] = mono;
        res["CoaxFsInlineCode"] = Math.Round(chat * 0.92, 1);
        res["CoaxFsH1"] = Math.Round(chat * 1.31, 1);
        res["CoaxFsH2"] = Math.Round(chat * 1.15, 1);
        res["CoaxFsH3"] = Math.Round(chat * 1.04, 1);
        // 浮层宽度按同一倍率放大；上限由窗口宽度在 SizeChanged 里更新。
        res["CoaxTextScale"] = TextScale.Factor;
        res["CoaxOverlayW620"] = TextScale.Point(620);
        res["CoaxOverlayW430"] = TextScale.Point(430);
        res["CoaxOverlayW640"] = TextScale.Point(640);
        res["CoaxOverlayW880"] = TextScale.Point(880);
        res["CoaxOverlayW980"] = TextScale.Point(980);
        // 内容列上限与字号同倍率（基数见 MainWindow.FlyoutLayout 的 ComposerMaxWidthBase /
        // ChatColumnMaxWidthBase）：XAML 的 MaxWidth 也要跟着放大，否则命令式写入的宽度被它夹回 952。
        res["CoaxComposerMaxWidth"] = TextScale.Point(952);
        res["CoaxChatColumnMaxWidth"] = TextScale.Point(920);

        // 浮层上限先给一个保守值；窗口起来后由 MainWindow 的 SizeChanged 按实际宽度更新。
        if (!res.ContainsKey("CoaxOverlayMaxW")) res["CoaxOverlayMaxW"] = 1200.0;
    }

    /// <summary>无窗口宿主（探针 / 单测）的安全入口：<c>Application.Current</c> 缺失时跳过。</summary>
    public static void Apply(Spec spec)
    {
        if (Application.Current is { } app) Apply(app, spec);
    }
}
