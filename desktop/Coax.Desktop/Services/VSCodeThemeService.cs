using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Media;

namespace Coax.Desktop.Services;

/// <summary>
/// 从本机 VSCode 解析出的宿主主题令牌（ChatACP 在 VSCode 内读的就是这些键）。
/// </summary>
public sealed record HostTheme(
    string Name,
    string Source,
    bool Dark,
    Color Background,
    Color Panel,
    Color PanelAlt,
    Color Text,
    Color Muted,
    Color Line,
    Color Accent,
    Color AccentAlt,
    Color Secondary,
    Color Highlight,
    Color SelectionInactive,
    Color EditorSelection,
    Color Ok,
    Color Warn,
    Color Err,
    Color Running,
    Color Purple);

/// <summary>
/// 读用户当前的 VSCode 主题：<c>workbench.colorTheme</c> → 主题扩展 package.json 的
/// <c>contributes.themes[].path</c> → 主题 JSON 的 <c>colors</c>，再叠
/// <c>workbench.colorCustomizations</c>。
///
/// 这是「对标原版」的关键一环：ChatACP 在 VSCode 里的 <c>--nx-*</c> 变量全部来自宿主主题
/// （见 nx 样式表的 <c>:root</c>），桌面端没有宿主，不导入这些令牌就只能猜色。
/// 找不到 VSCode / 主题不可解析时返回 null，由调用方退回内置经典色板。
/// </summary>
public static class VSCodeThemeService
{
    private static readonly object Gate = new();
    private static readonly JsonDocumentOptions Jsonc = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static HostTheme? _cached;
    private static bool _probed;

    /// <summary>探测一次并缓存（主题文件在会话内不会变）。</summary>
    public static HostTheme? Detect()
    {
        lock (Gate)
        {
            if (!_probed)
            {
                _probed = true;
                _cached = Probe();
            }
            return _cached;
        }
    }

    private static IEnumerable<(string AppData, string Extensions)> Candidates()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return (Path.Combine(roaming, "Code"), Path.Combine(home, ".vscode", "extensions"));
        yield return (Path.Combine(roaming, "Code - Insiders"), Path.Combine(home, ".vscode-insiders", "extensions"));
        yield return (Path.Combine(roaming, "VSCodium"), Path.Combine(home, ".vscode-oss", "extensions"));
    }

    private static HostTheme? Probe()
    {
        foreach (var (appData, extensions) in Candidates())
        {
            var settingsPath = Path.Combine(appData, "User", "settings.json");
            if (!File.Exists(settingsPath)) continue;

            JsonObject? settings;
            try { settings = Parse(settingsPath); }
            catch { continue; }
            if (settings is null) continue;

            var label = Str(settings, "workbench.colorTheme");
            if (string.IsNullOrWhiteSpace(label)) continue;

            var themePath = FindThemeFile(extensions, label!);
            var colors = new JsonObject();
            var name = label!;
            if (themePath is not null)
            {
                var doc = Parse(themePath);
                if (doc?["colors"] is JsonObject declared)
                    foreach (var kv in declared.ToList())
                        colors[kv.Key] = kv.Value?.DeepClone();
                name = Str(doc, "name") ?? name;
            }

            // VSCode 的 colorCustomizations 盖在主题之上。
            if (settings["workbench.colorCustomizations"] is JsonObject custom)
                foreach (var kv in custom.ToList())
                    colors[kv.Key] = kv.Value?.DeepClone();

            // nx 的经典基色：`--chatacp-mix-bg = color-mix(pack-bg W%, var(--vscode-sideBar-background,
            // var(--vscode-editor-background, #1e1e1e)))`，外壳（webview 的 body）与左栏取的都是
            // sideBar.background；editor.background 只是 sideBar 缺失时的兜底。
            var panel = Hex(colors, "sideBar.background")
                        ?? Hex(colors, "editor.background")
                        ?? Color.Parse("#1e1e1e");
            var background = panel;
            var editorBg = Hex(colors, "editor.background") ?? background;
            var panelAlt = Hex(colors, "input.background")
                           ?? Hex(colors, "dropdown.background")
                           ?? Color.Parse("#2d2d30");
            var text = Hex(colors, "foreground") ?? Color.Parse("#cccccc");
            var muted = Hex(colors, "descriptionForeground") ?? text;
            var line = Hex(colors, "panel.border")
                       ?? Hex(colors, "contrastBorder")
                       ?? Color.Parse("#3e4452");
            var accent = Hex(colors, "focusBorder")
                         ?? Hex(colors, "button.background")
                         ?? Color.Parse("#0078d4");
            var accentAlt = Hex(colors, "button.hoverBackground") ?? accent;
            var secondary = Hex(colors, "textLink.foreground")
                            ?? Hex(colors, "button.background")
                            ?? Color.Parse("#3794ff");
            var highlight = Hex(colors, "list.activeSelectionBackground")
                            ?? Hex(colors, "editor.selectionBackground")
                            ?? Color.Parse("#264f78");
            // VSCode 把 editor.inactiveSelectionBackground 注册成 editor.selectionBackground
            // 的 50% 透明度版本（workbench: ai(yb,.5)，ai = 透明度因子）。缺省时必须自己减半：
            // 照抄 editor.selectionBackground 会让助手气泡亮出一大截（本机主题里它是 #67769660）。
            var selection = Hex(colors, "editor.inactiveSelectionBackground")
                            ?? HalfAlpha(Hex(colors, "editor.selectionBackground") ?? Color.Parse("#264f78"));
            // 正文选中带用 editor.selectionBackground 本身（ChatACP `.md-body *::selection` 取的就是它）。
            var editorSelection = Hex(colors, "editor.selectionBackground") ?? Color.Parse("#264f78");
            var ok = Hex(colors, "testing.iconPassed") ?? Color.Parse("#73c991");
            var warn = Hex(colors, "editorWarning.foreground") ?? Color.Parse("#cca700");
            // 下面三个当前主题都没定义，VSCode 用注册表默认值注入 --vscode-*，因此 nx 的
            // `var(--vscode-X, 兜底)` 兜底永不生效 —— 实际渲染色就是这里的注册表默认。
            var err = Hex(colors, "errorForeground") ?? Color.Parse("#f48771");
            var running = Hex(colors, "charts.blue") ?? Color.Parse("#59a4f9");
            var purple = Hex(colors, "charts.purple") ?? Color.Parse("#b180d7");

            return new HostTheme(
                name,
                themePath ?? settingsPath,
                Luminance(background) < 0.5,
                background, panel, panelAlt, text, muted, line,
                accent, accentAlt, secondary, highlight, selection, editorSelection,
                ok, warn, err, running, purple);
        }
        return null;
    }

    /// <summary>按 label 在扩展目录里找主题文件（<c>contributes.themes[].label → path</c>）。</summary>
    private static string? FindThemeFile(string extensionsRoot, string label)
    {
        if (!Directory.Exists(extensionsRoot)) return null;
        foreach (var dir in Directory.EnumerateDirectories(extensionsRoot))
        {
            var manifest = Path.Combine(dir, "package.json");
            if (!File.Exists(manifest)) continue;
            JsonObject? o;
            try { o = Parse(manifest); }
            catch { continue; }
            if (o?["contributes"]?["themes"] is not JsonArray themes) continue;
            foreach (var item in themes)
            {
                if (item is not JsonObject theme) continue;
                if (!string.Equals(Str(theme, "label"), label, StringComparison.OrdinalIgnoreCase)) continue;
                var relative = Str(theme, "path");
                if (relative is null) continue;
                var full = Path.GetFullPath(Path.Combine(dir, relative));
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    private static JsonObject? Parse(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonNode.Parse(stream, documentOptions: Jsonc) as JsonObject;
    }

    /// <summary>VSCode 的 <c>ai(color, .5)</c>：保留 RGB、alpha 乘 0.5。</summary>
    private static Color HalfAlpha(Color c)
        => Color.FromArgb((byte)Math.Round(c.A * 0.5), c.R, c.G, c.B);

    private static string? Str(JsonObject? o, string key)
        => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static Color? Hex(JsonObject colors, string key) => TryHex(Str(colors, key));

    /// <summary>
    /// VSCode 的 8 位写法是 <c>#RRGGBBAA</c>，与 Avalonia 的 <c>#AARRGGBB</c> 顺序相反，
    /// 因此不能用 <see cref="Color.Parse(string)"/>，必须自己拆通道。
    /// </summary>
    private static Color? TryHex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith('#')) s = s[1..];
        try
        {
            byte B(int i) => Convert.ToByte(s.Substring(i, 2), 16);
            byte N(int i) => Convert.ToByte(new string(s[i], 2), 16);
            return s.Length switch
            {
                8 => Color.FromArgb(B(6), B(0), B(2), B(4)),
                6 => Color.FromRgb(B(0), B(2), B(4)),
                4 => Color.FromArgb(N(3), N(0), N(1), N(2)),
                3 => Color.FromRgb(N(0), N(1), N(2)),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    private static double Luminance(Color c)
        => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
}
