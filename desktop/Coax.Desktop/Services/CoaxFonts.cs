using Avalonia;
using Avalonia.Controls;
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
        // 先算完所有键值，再统一比较并批量写入，避免边算边写触发多次资源通知。
        var uiFont = new FontFamily(spec.UiFont);
        var uiFontText = uiFont.ToString();
        var values = new List<(string Key, object Value)>(28)
        {
            ("CoaxFontUi", uiFont),
        };
        // G6：设置页存的是「100% 下的逻辑字号」，实际字号再乘系统文字缩放；
        // 派生档位一律按放大后的正文算，免得 200% 时标题与正文挤到一起。
        var chat = TextScale.Point(spec.Chat);
        var thought = TextScale.Point(spec.Thought);
        var mono = TextScale.Point(spec.Mono);
        var chrome = TextScale.Point(spec.Chrome);
        values.Add(("CoaxFsChat", chat));
        values.Add(("CoaxFsInput", TextScale.Point(spec.Input)));
        values.Add(("CoaxFsChrome", chrome));
        values.Add(("CoaxFsMono", mono));
        // X-11：小字号与徽标专用令牌（随界面 / 等宽字号缩放，并设可读下限）。
        values.Add(("CoaxFsBadge", Math.Round(Math.Max(10, chrome * 0.83), 1)));
        values.Add(("CoaxFsCaption", Math.Round(Math.Max(11, chrome * 0.92), 1)));
        values.Add(("CoaxFsMonoSmall", Math.Round(Math.Max(10.5, mono * 0.88), 1)));
        values.Add(("CoaxFsBrand", TextScale.Point(26)));
        // 派生档位跟着主字号缩放：行高 1.6 / 思考 1.55 / 代码与行内 0.87–0.92em /
        // 标题 1.31·1.15·1.04em（ChatACP 的 `.md-body` 用 em 相对正文，代码块上与代码区字号联动）。
        values.Add(("CoaxFsChatLine", Math.Round(chat * 1.6, 1)));
        values.Add(("CoaxThoughtTailHeight", Math.Round(chat * 1.6 * 3, 1)));
        values.Add(("CoaxFsThought", thought));
        values.Add(("CoaxFsThoughtLine", Math.Round(thought * 1.55, 1)));
        values.Add(("CoaxFsThoughtMeta", Math.Round(Math.Max(10, thought * 0.88), 1)));
        values.Add(("CoaxFsCode", mono));
        values.Add(("CoaxFsInlineCode", Math.Round(chat * 0.92, 1)));
        values.Add(("CoaxFsH1", Math.Round(chat * 1.31, 1)));
        values.Add(("CoaxFsH2", Math.Round(chat * 1.15, 1)));
        values.Add(("CoaxFsH3", Math.Round(chat * 1.04, 1)));
        // 浮层宽度按同一倍率放大；上限由窗口宽度在 SizeChanged 里更新。
        values.Add(("CoaxTextScale", TextScale.Factor));
        values.Add(("CoaxOverlayW620", TextScale.Point(620)));
        values.Add(("CoaxOverlayW430", TextScale.Point(430)));
        values.Add(("CoaxOverlayW640", TextScale.Point(640)));
        values.Add(("CoaxOverlayW880", TextScale.Point(880)));
        values.Add(("CoaxOverlayW980", TextScale.Point(980)));
        // 内容列上限与字号同倍率（基数见 MainWindow.FlyoutLayout 的 ComposerMaxWidthBase /
        // ChatColumnMetrics.MaxWidthBase）：XAML 的 MaxWidth 也要跟着放大，否则命令式写入的宽度被它夹回 952。
        values.Add(("CoaxComposerMaxWidth", TextScale.Point(952)));
        values.Add(("CoaxChatColumnMaxWidth", ChatColumnMetrics.MaxWidth));

        // 浮层上限先给一个保守值；窗口起来后由 MainWindow 的 SizeChanged 按实际宽度更新。
        if (!res.ContainsKey("CoaxOverlayMaxW")) values.Add(("CoaxOverlayMaxW", 1200.0));

        var changed = new List<(string Key, object Value)>();
        foreach (var (key, value) in values)
        {
            if (res.TryGetResource(key, null, out var current))
            {
                if (value is FontFamily)
                {
                    // 每次新建 FontFamily 引用都不同，按实际字体字符串比较。
                    if (current is FontFamily currentFont &&
                        string.Equals(currentFont.ToString(), uiFontText, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }
                else if (value is double targetDouble &&
                         current is double currentDouble &&
                         currentDouble.Equals(targetDouble))
                {
                    continue;
                }
            }
            changed.Add((key, value));
        }

        if (changed.Count == 0) return;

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

    /// <summary>无窗口宿主（探针 / 单测）的安全入口：<c>Application.Current</c> 缺失时跳过。</summary>
    public static void Apply(Spec spec)
    {
        if (Application.Current is { } app) Apply(app, spec);
    }
}
