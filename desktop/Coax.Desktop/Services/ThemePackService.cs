using System.Globalization;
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

    /// <summary>ChatACP 配置根：<c>CHATACP_HOME</c> 可重定向（取证运行用独立 home，避免污染用户配置）。</summary>
    public static string ChatAcpHome => Environment.GetEnvironmentVariable("CHATACP_HOME") is { Length: > 0 } custom
        ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp");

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

    /// <summary>
    /// 导入主题包：<paramref name="sourcePath"/> 可以是包含 theme.json 的目录，也可以是 zip。
    /// 同名 id 视为更新（覆盖同名文件）。zip 先解到临时目录再拷贝，坏包不会在 packs 根留下半截目录。
    /// </summary>
    public static ThemePack Import(string sourcePath)
    {
        var source = Path.GetFullPath(sourcePath);
        string? temp = null;
        try
        {
            string packDir;
            if (Directory.Exists(source))
            {
                packDir = FindPackDir(source);
            }
            else if (File.Exists(source))
            {
                if (!string.Equals(Path.GetExtension(source), ".zip", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("只支持主题包目录或 .zip");
                temp = Path.Combine(Path.GetTempPath(), "coax-theme-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temp);
                System.IO.Compression.ZipFile.ExtractToDirectory(source, temp, overwriteFiles: true);
                packDir = FindPackDir(temp);
            }
            else
            {
                throw new FileNotFoundException("找不到主题包路径", source);
            }

            var json = JsonNode.Parse(File.ReadAllText(Path.Combine(packDir, "theme.json"))) as JsonObject
                       ?? throw new InvalidDataException("theme.json 不是 JSON 对象");
            var id = SafeId(Str(json, "id") ?? Path.GetFileName(packDir));
            if (id.Length == 0) throw new InvalidDataException("Theme pack id is empty");

            Directory.CreateDirectory(PacksRoot);
            var dest = Path.Combine(PacksRoot, id);
            CopyTree(packDir, dest);
            return List().FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
                   ?? new ThemePack(id, Str(json, "name") ?? id, dest, null);
        }
        finally
        {
            if (temp is not null)
            {
                try { Directory.Delete(temp, recursive: true); }
                catch { /* 临时目录清理失败不影响导入结果 */ }
            }
        }
    }

    /// <summary>包目录根或唯一子目录里找 theme.json（zip 常带一层顶层文件夹）。</summary>
    private static string FindPackDir(string root)
    {
        if (File.Exists(Path.Combine(root, "theme.json"))) return root;
        var candidates = Directory.EnumerateDirectories(root)
            .Where(dir => File.Exists(Path.Combine(dir, "theme.json")))
            .Take(2)
            .ToArray();
        if (candidates.Length == 1) return candidates[0];
        throw new InvalidDataException("主题包缺少 theme.json（应在目录根或唯一子目录）");
    }

    /// <summary>目录名只留路径安全字符，避免 id 里的 ../ 跳出 packs 根。</summary>
    private static string SafeId(string raw)
    {
        var chars = raw.Trim().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray();
        return new string(chars).Trim('.', '-', '_');
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(from))
        {
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            CopyTree(dir, Path.Combine(to, info.Name));
        }
    }

    /// <summary>
    /// 读一个包：颜色令牌 + 图片 + css 覆盖值，合成可直接应用的色板。
    /// <paramref name="weight"/> 是 ChatACP 的 <c>imageWeight</c>（0–1）：先按它把包色与经典
    /// 基线插值（对齐 <c>apply.ts::packClassicMixCss</c> 的 <c>color-mix(pack N%, classic)</c>），
    /// 因此 0 得经典外观、1 得包原色。
    /// </summary>
    /// <param name="classic">
    /// 「经典」基线：由 <see cref="VSCodeThemeService"/> 读到的宿主主题令牌构造，
    /// 缺省用内置兜底色板。包色与它按 <paramref name="weight"/> 插值。
    /// </param>
    public static CoaxPalette Load(ThemePack pack, double weight = 1.0,
                                   double chromeOpacity = 0.55, int chromeBlurPx = 16,
                                   CoaxPalette? classic = null)
    {
        var fallback = classic ?? CoaxPalette.Fallback;
        var o = JsonNode.Parse(File.ReadAllText(Path.Combine(pack.Directory, "theme.json"))) as JsonObject
                ?? new JsonObject();
        var colors = o["colors"] as JsonObject ?? new JsonObject();
        var art = o["art"] as JsonObject;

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
            pack.ImagePath,
            chromeOpacity,
            chromeBlurPx,
            Fraction(art?["focusX"], 0.62),
            Fraction(art?["focusY"], 0.45),
            // 语义色/选中底不是包的颜色，跟随宿主机线走（Blend 只插值包定义的那 11 个键）。
            SelectionInactive: fallback.SelectionInactive,
            OkColor: fallback.OkColor,
            WarnColor: fallback.WarnColor,
            ErrColor: fallback.ErrColor,
            RunningColor: fallback.RunningColor,
            PurpleColor: fallback.PurpleColor,
            HostSource: fallback.HostSource);

        var resolved = ApplyCssParts(palette, Path.Combine(pack.Directory, "theme.css"));
        var blended = Blend(resolved, fallback, Math.Clamp(weight, 0, 1));
        // nx 的页面底色是 `body{background:var(--nx-bg)}`，而 `--nx-bg` 是
        // `color-mix(pack-bg N%, 宿主 sideBar-bg)`：宿主底色不透明，混合结果因此也不透明，
        // 铺在 webview 默认背景上。Avalonia 的窗口 / 面板底色就是页面底色本身，
        // 包底色带 alpha 时会直接透出下层（第二主题会漏出第一主题的窗口底色），
        // 所以这里按 CSS 的等效规则把它合到经典底色上。
        var bgAlpha = blended.Background.A / 255.0;
        if (bgAlpha < 0.999)
        {
            var opaque = Avalonia.Media.Color.FromArgb(255, blended.Background.R,
                blended.Background.G, blended.Background.B);
            blended = blended with { Background = CoaxPalette.Mix(fallback.Background, opaque, bgAlpha) };
        }
        return blended;
    }

    /// <summary>
    /// nx `apply.ts`：包 `art.focusX/focusY` 小于等于 1 视为比例，大于 1 视为百分比。
    /// </summary>
    private static double Fraction(JsonNode? node, double fallback)
    {
        if (node is not JsonValue value || !value.TryGetValue<double>(out var d) || double.IsNaN(d))
            return fallback;
        if (d > 1) d /= 100;
        return Math.Clamp(d, 0, 1);
    }

    /// <summary>
    /// 把包色叠到经典基线上：<c>classic*(1-w) + pack*w</c>。
    /// 文案与背景图取自包自身，不参与插值。
    /// </summary>
    private static CoaxPalette Blend(CoaxPalette pack, CoaxPalette classic, double weight)
    {
        if (weight >= 1) return pack;
        Avalonia.Media.Color M(Avalonia.Media.Color classicColor, Avalonia.Media.Color packColor) =>
            CoaxPalette.Mix(classicColor, packColor, weight);

        return pack with
        {
            Background = M(classic.Background, pack.Background),
            Panel = M(classic.Panel, pack.Panel),
            PanelAlt = M(classic.PanelAlt, pack.PanelAlt),
            Accent = M(classic.Accent, pack.Accent),
            AccentAlt = M(classic.AccentAlt, pack.AccentAlt),
            Secondary = M(classic.Secondary, pack.Secondary),
            Highlight = M(classic.Highlight, pack.Highlight),
            Text = M(classic.Text, pack.Text),
            Muted = M(classic.Muted, pack.Muted),
            Line = M(classic.Line, pack.Line),
        };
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
        if (raw.Length == 0) return null;
        return TryParseCss(raw);
    }

    private static Avalonia.Media.Color Col(JsonObject colors, string key, Avalonia.Media.Color fallback)
    {
        var raw = Str(colors, key);
        if (raw is null) return fallback;
        return TryParseCss(raw) ?? fallback;
    }

    /// <summary>
    /// theme.json / theme.css 里写的是 CSS 颜色：主题包会用 <c>rgba(…)</c> 表达半透明面板与描边
    /// （例如 <c>"panel": "#1e1e1e55"</c>、<c>"background": "rgba(205, 231, 242, 0)"</c>）。
    /// Avalonia 的 <see cref="Avalonia.Media.Color.Parse"/> 只认十六进制与颜色名，
    /// 直接抛异常会让整条色值退回经典值，这里补上 rgb()/rgba() 的解析。
    /// </summary>
    private static Avalonia.Media.Color? TryParseCss(string raw)
    {
        raw = raw.Trim();
        if (raw.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
        {
            var open = raw.IndexOf('(');
            var close = raw.LastIndexOf(')');
            if (open < 0 || close <= open) return null;
            var parts = raw[(open + 1)..close].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 3) return null;
            if (!byte.TryParse(parts[0], out var r)
                || !byte.TryParse(parts[1], out var g)
                || !byte.TryParse(parts[2], out var b)) return null;
            var a = (byte)255;
            if (parts.Length >= 4)
            {
                if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var av))
                    return null;
                a = (byte)Math.Round(Math.Clamp(av, 0, 1) * 255);
            }
            return Avalonia.Media.Color.FromArgb(a, r, g, b);
        }
        try { return Avalonia.Media.Color.Parse(raw); }
        catch { return null; }
    }

    private static string? Str(JsonObject? o, string key)
    {
        if (o?[key] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return null;
    }
}
