using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>主题包条目（<c>~/.chatacp/theme-packs</c> 下的一个目录）。</summary>
public sealed record ThemePack(string Id, string Name, string Directory, string? ImagePath)
{
    public override string ToString() => Name;
}

/// <summary>
/// 主题包读取（决策 §11-7）：兼容 ChatACP 现有主题包，重点在背景图片。
/// 读 <c>theme.json</c> 的颜色令牌与图片；<c>theme.css</c> 按 key 直接读值
/// （header / composer / sidebar 的 background-color），不做选择器语义与优先级。
/// </summary>
public static class ThemePackService
{
    public static string PacksRoot => Path.Combine(ChatAcpHome, "theme-packs");

    public static string ChatAcpHome => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp");

    public static IReadOnlyList<ThemePack> List()
    {
        var root = PacksRoot;
        var packs = new List<ThemePack>();
        if (!Directory.Exists(root)) return packs;

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var jsonPath = Path.Combine(dir, "theme.json");
            if (!File.Exists(jsonPath)) continue;
            try
            {
                var o = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
                if (o is null) continue;
                var id = Str(o, "id") ?? Path.GetFileName(dir);
                var name = Str(o, "name") ?? id;
                var image = Str(o, "image");
                var imagePath = image is null ? null : Path.Combine(dir, image);
                if (imagePath is not null && !File.Exists(imagePath)) imagePath = null;
                packs.Add(new ThemePack(id, name, dir, imagePath));
            }
            catch
            {
                // 坏包跳过：一个包解析失败不应让设置面板整体不可用。
            }
        }

        return packs.OrderBy(p => p.Name, StringComparer.CurrentCulture).ToList();
    }

    /// <summary>读一个包：颜色令牌 + 图片 + css 覆盖值，合成可直接应用的色板。</summary>
    public static CoaxPalette Load(ThemePack pack)
    {
        var fallback = CoaxPalette.Fallback;
        var o = JsonNode.Parse(File.ReadAllText(Path.Combine(pack.Directory, "theme.json"))) as JsonObject
                ?? new JsonObject();
        var colors = o["colors"] as JsonObject ?? new JsonObject();

        var palette = new CoaxPalette(
            pack.Id,
            Str(o, "name") ?? pack.Name,
            Str(o, "brandSubtitle"),
            !string.Equals(Str(o, "appearance"), "light", StringComparison.OrdinalIgnoreCase),
            Col(colors, "background", fallback.Background),
            Col(colors, "panel", fallback.Panel),
            Col(colors, "panelAlt", fallback.PanelAlt),
            Col(colors, "accent", fallback.Accent),
            Col(colors, "accentAlt", fallback.AccentAlt),
            Col(colors, "secondary", fallback.Secondary),
            Col(colors, "highlight", fallback.Highlight),
            Col(colors, "text", fallback.Text),
            Col(colors, "muted", fallback.Muted),
            Col(colors, "line", fallback.Line),
            pack.ImagePath);

        return ApplyCssParts(palette, Path.Combine(pack.Directory, "theme.css"));
    }

    /// <summary>
    /// <c>theme.css</c> 的按键读值：取出 <c>[data-ds-part="x"]</c> 块里的
    /// <c>background-color</c>，只认纯色（rgba 会与图片叠加出脏色，忽略并记日志）。
    /// </summary>
    public static CoaxPalette ApplyCssParts(CoaxPalette palette, string cssPath)
    {
        if (!File.Exists(cssPath)) return palette;

        string css;
        try { css = File.ReadAllText(cssPath); }
        catch { return palette; }

        var header = PartColor(css, "header");
        var composer = PartColor(css, "composer");

        return palette with
        {
            Panel = header ?? palette.Panel,
            PanelAlt = composer ?? palette.PanelAlt,
        };
    }

    private static Avalonia.Media.Color? PartColor(string css, string part)
    {
        var marker = $"[data-ds-part=\"{part}\"]";
        var at = css.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        while (at >= 0)
        {
            var open = css.IndexOf('{', at);
            var close = open < 0 ? -1 : css.IndexOf('}', open);
            if (open < 0 || close < 0) return null;
            var block = css[(open + 1)..close];
            var hit = Value(block, "background-color");
            if (hit is not null) return hit;
            at = css.IndexOf(marker, at + marker.Length, StringComparison.OrdinalIgnoreCase);
        }
        return null;
    }

    private static Avalonia.Media.Color? Value(string block, string property)
    {
        var at = block.IndexOf(property, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var colon = block.IndexOf(':', at);
        if (colon < 0) return null;
        var end = block.IndexOf(';', colon);
        if (end < 0) end = block.Length;
        var raw = block[(colon + 1)..end].Trim();
        if (raw.Length == 0 || raw.StartsWith("rgba", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("hsl", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("var(", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("color-mix", StringComparison.OrdinalIgnoreCase))
            return null;
        try { return Avalonia.Media.Color.Parse(raw); }
        catch { return null; }
    }

    private static Avalonia.Media.Color Col(JsonObject colors, string key, Avalonia.Media.Color fallback)
    {
        var raw = Str(colors, key);
        if (raw is null) return fallback;
        try { return Avalonia.Media.Color.Parse(raw); }
        catch { return fallback; }
    }

    private static string? Str(JsonObject? o, string key)
    {
        if (o?[key] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }
}
