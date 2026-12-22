using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// 一条终端 profile（D5）：启动哪个可执行文件、带什么参数、从哪里来。
/// 用户配置与自动探测共用这一种形态，<see cref="Source"/> 标 <c>detected</c> / <c>config</c> / <c>builtin</c>。
/// <para>
/// <see cref="Cwd"/> / <see cref="Env"/>（<c>K=V;K2=V2</c>）/ <see cref="Icon"/> / <see cref="Color"/> /
/// <see cref="OverrideName"/> / <see cref="PreserveProfile"/> 只在 <c>coax-terminal.json</c> 里配置（R5）。
/// </para>
/// </summary>
public sealed record TerminalProfileConfig(
    string Id, string Name, string Path, string Args = "", string Source = "builtin", bool IsDefault = false,
    string? Cwd = null, string? Env = null, string? Icon = null, string? Color = null,
    string? OverrideName = null, bool PreserveProfile = false)
{
    /// <summary>菜单与页签上显示的名字（<see cref="OverrideName"/> 优先）。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(OverrideName) ? Name : OverrideName;

    /// <summary>解析 <c>K=V;K2=V2</c>；没有配置时返回 null（不额外覆盖环境）。</summary>
    public IReadOnlyDictionary<string, string>? Environment
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Env)) return null;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in Env.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                var key = pair[..eq].Trim();
                if (key.Length == 0) continue;
                map[key] = pair[(eq + 1)..];
            }
            return map.Count == 0 ? null : map;
        }
    }
}

/// <summary>
/// 终端外观 / 行为设置，持久化在 <c>~/.chatacp/coax-terminal.json</c>（D5，与 agents.json 解耦）。
/// <para>
/// 只写自己拥有的键：字体族、字号、行高、最小对比度、关闭确认、默认 profile 与 profile 列表。
/// 设置变化发 <see cref="Changed"/>，<see cref="Controls.TerminalRowView"/> 与面板据此重测网格。
/// </para>
/// </summary>
public static class TerminalSettings
{
    // 磁盘读写串行：后台 DiffersFromDisk 与 Apply / Load / TrustWorkspace 不交叉。
    private static readonly object DiskGate = new();

    public const string FileName = "coax-terminal.json";
    public const string DefaultFontFamily = "Cascadia Mono,Consolas,monospace";
    public const double MinContrastRatio = 4.5;

    /// <summary>字号沿用主题 <c>CoaxFsMono</c>（0 = 跟随主题）。</summary>
    public static double FontSize { get; private set; }

    public static string FontFamily { get; private set; } = DefaultFontFamily;

    /// <summary>行高倍率（1.0 = 字体自然行高）。</summary>
    public static double LineHeight { get; private set; } = 1.0;

    /// <summary>最小对比度 4.5（R2）：低于门槛的前景往亮/暗端推到刚好达标。</summary>
    public static bool MinContrast { get; private set; } = true;

    /// <summary>关闭仍在运行的终端页签时先确认（R1）。</summary>
    public static bool CloseConfirm { get; private set; } = true;

    /// <summary>A1：关闭页签时保留进程（分离），重新打开时接着用；关掉则照旧结束进程。</summary>
    public static bool ParkOnClose { get; private set; } = true;

    /// <summary>忽略 shell 的 bracketed paste 请求（R1：<c>ignoreBracketedPasteMode</c>）。</summary>
    public static bool IgnoreBracketedPasteMode { get; private set; }

    /// <summary>多行粘贴先确认（R1）；bracketed paste 生效时粘贴不会被逐行执行，无需确认。</summary>
    public static bool PasteWarning { get; private set; } = true;

    /// <summary>视觉 bell 持续毫秒（R1：<c>bellDuration</c>，0 = 不闪）。</summary>
    public static double BellDuration { get; private set; } = 120;

    /// <summary>右键行为（R1）：<c>default</c> / <c>copyPaste</c> / <c>paste</c> / <c>selectWord</c> / <c>nothing</c>。</summary>
    public static string RightClickBehavior { get; private set; } = "default";

    /// <summary>用户自定义键位 → 写入序列（R1：<c>sendSequence</c>），键名如 <c>ctrl+alt+1</c>。</summary>
    public static IReadOnlyDictionary<string, string> SendSequences { get; private set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>光标样式默认值（R5）：auto / block / block-outline / underline / underline-outline / bar / bar-outline。</summary>
    public static string CursorStyle { get; private set; } = "auto";

    /// <summary>光标闪烁默认值（R5）；DECSCUSR 仍可覆盖。</summary>
    public static bool CursorBlink { get; private set; } = true;

    /// <summary>East Asian Ambiguous 字符按双宽计算（R9）。</summary>
    public static bool AmbiguousIsWide { get; private set; }

    /// <summary>Unicode 宽度表版本（R9）：6 / 11 / 15；6 把 emoji 按窄字符处理。</summary>
    public static int UnicodeVersion { get; private set; } = 11;

    /// <summary>重叠字形按细胞宽度裁剪（R9，渲染侧开关）。</summary>
    public static bool RescaleOverlappingGlyphs { get; private set; }

    /// <summary>固定网格尺寸（R4）：开启后忽略面板测量，始终用 <see cref="FixedColumns"/>×<see cref="FixedRows"/>。</summary>
    public static bool FixedDimensions { get; private set; }

    public static int FixedColumns { get; private set; } = 120;

    public static int FixedRows { get; private set; } = 30;

    /// <summary>启动时注入 shell 集成（R3；关闭后不写 OSC 133/633）。</summary>
    public static bool ShellIntegration { get; private set; } = true;

    /// <summary>agent 可写终端（R8）：默认关，开启后每次写入仍需审批。</summary>
    public static bool AgentTerminalSend { get; private set; }

    /// <summary>agent 写终端前逐次审批（R8）。</summary>
    public static bool AgentTerminalSendApproval { get; private set; } = true;

    /// <summary>已信任的工作区（R5）；受限模式下不执行工作区来源的启动脚本。</summary>
    public static IReadOnlyList<string> TrustedWorkspaces { get; private set; } = [];

    /// <summary>默认 profile id；空串时取探测结果里的第一条（pwsh 7 优先）。</summary>
    public static string DefaultProfileId { get; private set; } = "";

    /// <summary>用户配置的 profile（可覆盖探测项，按 id 匹配）。</summary>
    public static IReadOnlyList<TerminalProfileConfig> ConfiguredProfiles { get; private set; } = [];

    /// <summary>设置变化（字体 / 行高 / 对比度 / 关闭确认）。订阅方负责重测与重绘。</summary>
    public static event Action? Changed;

    static TerminalSettings() => Load();

    public static string FilePath => Path.Combine(SharedConfig.Home, FileName);

    public static void Load()
    {
        lock (DiskGate)
        {
            var config = SharedConfig.Load(FileName);
            FontFamily = config.GetString("terminal", "fontFamily") is { Length: > 0 } family
                ? family
                : DefaultFontFamily;
            FontSize = Math.Clamp(config.GetDouble("terminal", "fontSize") ?? 0, 0, 40);
            LineHeight = Math.Clamp(config.GetDouble("terminal", "lineHeight") ?? 1.0, 0.8, 2.0);
            MinContrast = config.GetBool("terminal", "minContrast") ?? true;
            CloseConfirm = config.GetBool("terminal", "closeConfirm") ?? true;
            ParkOnClose = config.GetBool("terminal", "parkOnClose") ?? true;
            IgnoreBracketedPasteMode = config.GetBool("terminal", "ignoreBracketedPasteMode") ?? false;
            PasteWarning = config.GetBool("terminal", "pasteWarning") ?? true;
            BellDuration = Math.Clamp(config.GetDouble("terminal", "bellDuration") ?? 120, 0, 5000);
            RightClickBehavior = NormalizeRightClick(config.GetString("terminal", "rightClickBehavior"));
            SendSequences = ReadSequences(config);
            CursorStyle = NormalizeCursorStyle(config.GetString("terminal", "cursorStyle"));
            CursorBlink = config.GetBool("terminal", "cursorBlink") ?? true;
            AmbiguousIsWide = config.GetBool("terminal", "ambiguousIsWide") ?? false;
            UnicodeVersion = NormalizeUnicodeVersion(config.GetInt("terminal", "unicodeVersion"));
            RescaleOverlappingGlyphs = config.GetBool("terminal", "rescaleOverlappingGlyphs") ?? false;
            FixedDimensions = config.GetBool("terminal", "fixedDimensions") ?? false;
            FixedColumns = Math.Clamp(config.GetInt("terminal", "fixedColumns") ?? 120, 20, 400);
            FixedRows = Math.Clamp(config.GetInt("terminal", "fixedRows") ?? 30, 6, 200);
            ShellIntegration = config.GetBool("terminal", "shellIntegration") ?? true;
            AgentTerminalSend = config.GetBool("terminal", "agentTerminalSend") ?? false;
            AgentTerminalSendApproval = config.GetBool("terminal", "agentTerminalSendApproval") ?? true;
            TrustedWorkspaces = config.GetStrings("terminal", "trustedWorkspaces");
            DefaultProfileId = config.GetString("terminal", "defaultProfile") ?? "";
            ConfiguredProfiles = ReadProfiles(config);
        }
    }

    /// <summary>规范化右键行为；未知值按 <c>default</c>（弹菜单）。</summary>
    public static string NormalizeRightClick(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "copypaste" => "copyPaste",
        "paste" => "paste",
        "selectword" => "selectWord",
        "nothing" => "nothing",
        _ => "default",
    };

    /// <summary>规范化光标样式；未知值按 <c>auto</c>。</summary>
    public static string NormalizeCursorStyle(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "block" => "block",
        "block-outline" => "block-outline",
        "underline" => "underline",
        "underline-outline" => "underline-outline",
        "bar" => "bar",
        "bar-outline" => "bar-outline",
        _ => "auto",
    };

    /// <summary>宽度表版本只认 6 / 11 / 15，其余按 11。</summary>
    public static int NormalizeUnicodeVersion(int? value) => value is 6 or 15 ? value.Value : 11;

    /// <summary>把 <c>sendSequence</c> 对象读成「小写键名 → 序列」；值允许 \u 转义。</summary>
    private static Dictionary<string, string> ReadSequences(SharedConfig config)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var source = config.Root["sendSequence"] as System.Text.Json.Nodes.JsonObject;
        if (source is null && config.Root["terminal"] is System.Text.Json.Nodes.JsonObject term)
            source = term["sendSequence"] as System.Text.Json.Nodes.JsonObject;
        if (source is null) return map;
        foreach (var pair in source)
        {
            if (pair.Value is System.Text.Json.Nodes.JsonValue v &&
                v.TryGetValue<string>(out var text) && text.Length > 0)
                map[pair.Key.Trim().ToLowerInvariant()] = text;
        }
        return map;
    }

    /// <summary>工作区是否已信任（R5）：路径等于或位于已信任目录之下。</summary>
    public static bool IsWorkspaceTrusted(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string full;
        try { full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return false; }
        foreach (var raw in TrustedWorkspaces)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trusted = raw.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, trusted, StringComparison.OrdinalIgnoreCase)) return true;
            if (full.StartsWith(trusted + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>信任一个工作区并写回配置（R5）；受限模式随后放开工作区脚本。写盘失败返回 false。</summary>
    public static bool TrustWorkspace(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        bool saved;
        lock (DiskGate)
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var list = TrustedWorkspaces.Where(p => !string.Equals(p, full, StringComparison.OrdinalIgnoreCase)).ToList();
            list.Add(full);
            TrustedWorkspaces = list;
            var config = SharedConfig.Load(FileName);
            var array = new System.Text.Json.Nodes.JsonArray();
            foreach (var item in list) array.AddValue(item);
            config.Set(array, "terminal", "trustedWorkspaces");
            saved = config.Save();
        }
        Changed?.Invoke();
        return saved;
    }

    private static List<TerminalProfileConfig> ReadProfiles(SharedConfig config)
    {
        var list = new List<TerminalProfileConfig>();
        if (config.Root["profiles"] is not JsonArray rows) return list;
        foreach (var node in rows)
        {
            if (node is not JsonObject row) continue;
            var id = row["id"]?.GetValue<string>();
            var path = row["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(path)) continue;
            list.Add(new TerminalProfileConfig(
                id.Trim(),
                (row["name"]?.GetValue<string>() ?? id).Trim(),
                path.Trim(),
                row["args"]?.GetValue<string>() ?? "",
                "config",
                Cwd: row["cwd"]?.GetValue<string>(),
                Env: row["env"]?.GetValue<string>(),
                Icon: row["icon"]?.GetValue<string>(),
                Color: row["color"]?.GetValue<string>(),
                OverrideName: row["overrideName"]?.GetValue<string>(),
                PreserveProfile: row["preserveProfile"]?.GetValue<bool>() ?? false));
        }
        return list;
    }

    /// <summary>写回设置（外观 / 行为 / 光标 / 宽度；未传的键保持原值）。写盘失败返回 false。</summary>
    public static bool Apply(string? fontFamily, double fontSize, double lineHeight, bool minContrast,
        bool closeConfirm, string? defaultProfileId = null,
        bool? ignoreBracketedPasteMode = null, bool? pasteWarning = null, double? bellDuration = null,
        string? rightClickBehavior = null, string? cursorStyle = null, bool? cursorBlink = null,
        bool? ambiguousIsWide = null, int? unicodeVersion = null, bool? rescaleOverlappingGlyphs = null)
    {
        bool saved;
        lock (DiskGate)
        {
            FontFamily = string.IsNullOrWhiteSpace(fontFamily) ? DefaultFontFamily : fontFamily.Trim();
            FontSize = Math.Clamp(fontSize, 0, 40);
            LineHeight = Math.Clamp(lineHeight, 0.8, 2.0);
            MinContrast = minContrast;
            CloseConfirm = closeConfirm;
            if (defaultProfileId is not null) DefaultProfileId = defaultProfileId.Trim();
            if (ignoreBracketedPasteMode is { } ignore) IgnoreBracketedPasteMode = ignore;
            if (pasteWarning is { } warn) PasteWarning = warn;
            if (bellDuration is { } bell) BellDuration = Math.Clamp(bell, 0, 5000);
            if (rightClickBehavior is not null) RightClickBehavior = NormalizeRightClick(rightClickBehavior);
            if (cursorStyle is not null) CursorStyle = NormalizeCursorStyle(cursorStyle);
            if (cursorBlink is { } blink) CursorBlink = blink;
            if (ambiguousIsWide is { } ambiguous) AmbiguousIsWide = ambiguous;
            if (unicodeVersion is { } version) UnicodeVersion = NormalizeUnicodeVersion(version);
            if (rescaleOverlappingGlyphs is { } rescale) RescaleOverlappingGlyphs = rescale;

            var config = SharedConfig.Load(FileName);
            config.Set(FontFamily, "terminal", "fontFamily");
            config.Set(FontSize, "terminal", "fontSize");
            config.Set(LineHeight, "terminal", "lineHeight");
            config.Set(MinContrast, "terminal", "minContrast");
            config.Set(CloseConfirm, "terminal", "closeConfirm");
            config.Set(DefaultProfileId, "terminal", "defaultProfile");
            config.Set(IgnoreBracketedPasteMode, "terminal", "ignoreBracketedPasteMode");
            config.Set(PasteWarning, "terminal", "pasteWarning");
            config.Set(BellDuration, "terminal", "bellDuration");
            config.Set(RightClickBehavior, "terminal", "rightClickBehavior");
            config.Set(CursorStyle, "terminal", "cursorStyle");
            config.Set(CursorBlink, "terminal", "cursorBlink");
            config.Set(AmbiguousIsWide, "terminal", "ambiguousIsWide");
            config.Set(UnicodeVersion, "terminal", "unicodeVersion");
            config.Set(RescaleOverlappingGlyphs, "terminal", "rescaleOverlappingGlyphs");
            saved = config.Save();
        }
        ProfileCatalog.Invalidate();
        Changed?.Invoke();
        return saved;
    }

    /// <summary>
    /// 设置页改动即时生效（§6.6）：只更新内存值并发 <see cref="Changed"/>，不写文件；
    /// 用户点「应用终端设置并写回」时才走 <see cref="Apply"/> 落盘。
    /// </summary>
    public static void Preview(string? fontFamily, double fontSize, double lineHeight, bool minContrast,
        bool closeConfirm, bool? ignoreBracketedPasteMode = null, bool? pasteWarning = null,
        double? bellDuration = null, string? rightClickBehavior = null, string? cursorStyle = null,
        bool? cursorBlink = null)
    {
        FontFamily = string.IsNullOrWhiteSpace(fontFamily) ? DefaultFontFamily : fontFamily.Trim();
        FontSize = Math.Clamp(fontSize, 0, 40);
        LineHeight = Math.Clamp(lineHeight, 0.8, 2.0);
        MinContrast = minContrast;
        CloseConfirm = closeConfirm;
        if (ignoreBracketedPasteMode is { } ignore) IgnoreBracketedPasteMode = ignore;
        if (pasteWarning is { } warn) PasteWarning = warn;
        if (bellDuration is { } bell) BellDuration = Math.Clamp(bell, 0, 5000);
        if (rightClickBehavior is not null) RightClickBehavior = NormalizeRightClick(rightClickBehavior);
        if (cursorStyle is not null) CursorStyle = NormalizeCursorStyle(cursorStyle);
        if (cursorBlink is { } blink) CursorBlink = blink;
        Changed?.Invoke();
    }

    /// <summary>
    /// X-03：给定设置页当前值与磁盘上的 coax-terminal.json 是否不一致。
    /// 打开设置面板与写盘失败时用来判定保存提示；只读文件，不改内存值。
    /// </summary>
    public static bool DiffersFromDisk(string? fontFamily, double fontSize, double lineHeight, bool minContrast,
        bool closeConfirm, bool ignoreBracketedPasteMode, bool pasteWarning, double bellDuration,
        string? rightClickBehavior, string? cursorStyle, bool cursorBlink)
    {
        lock (DiskGate)
        {
            var config = SharedConfig.Load(FileName);
            var savedFamily = config.GetString("terminal", "fontFamily") is { Length: > 0 } family
                ? family
                : DefaultFontFamily;
            var currentFamily = string.IsNullOrWhiteSpace(fontFamily) ? DefaultFontFamily : fontFamily.Trim();
            if (!string.Equals(savedFamily, currentFamily, StringComparison.Ordinal)) return true;
            if (Math.Clamp(fontSize, 0, 40) != Math.Clamp(config.GetDouble("terminal", "fontSize") ?? 0, 0, 40)) return true;
            if (Math.Clamp(lineHeight, 0.8, 2.0) != Math.Clamp(config.GetDouble("terminal", "lineHeight") ?? 1.0, 0.8, 2.0)) return true;
            if (minContrast != (config.GetBool("terminal", "minContrast") ?? true)) return true;
            if (closeConfirm != (config.GetBool("terminal", "closeConfirm") ?? true)) return true;
            if (ignoreBracketedPasteMode != (config.GetBool("terminal", "ignoreBracketedPasteMode") ?? false)) return true;
            if (pasteWarning != (config.GetBool("terminal", "pasteWarning") ?? true)) return true;
            if (Math.Clamp(bellDuration, 0, 5000) != Math.Clamp(config.GetDouble("terminal", "bellDuration") ?? 120, 0, 5000)) return true;
            if (NormalizeRightClick(rightClickBehavior) != NormalizeRightClick(config.GetString("terminal", "rightClickBehavior"))) return true;
            if (NormalizeCursorStyle(cursorStyle) != NormalizeCursorStyle(config.GetString("terminal", "cursorStyle"))) return true;
            if (cursorBlink != (config.GetBool("terminal", "cursorBlink") ?? true)) return true;
            return false;
        }
    }

    /// <summary>命令行展示文本（设置页摘要与探针用）。</summary>
    public static string Summary =>
        $"{FontFamily} {(FontSize <= 0 ? "主题字号" : FontSize.ToString("0.#") + "px")} " +
        $"行高 {LineHeight:0.##} 对比度{(MinContrast ? "4.5" : "关")} 关闭确认{(CloseConfirm ? "开" : "关")} " +
        $"光标 {CursorStyle}{(CursorBlink ? "" : "(不闪)")} 右键 {RightClickBehavior} " +
        $"bell {BellDuration:0}ms 宽度{(AmbiguousIsWide ? "A=2" : "A=1")}/U{UnicodeVersion}";
}

/// <summary>
/// profile 目录：探测本机可用 shell，再叠加 <see cref="TerminalSettings.ConfiguredProfiles"/>。
/// 探测只在第一次需要时执行（会调用 <c>wsl.exe -l -q</c>），结果缓存到设置变化为止。
/// </summary>
public static class ProfileCatalog
{
    private static readonly object Gate = new();
    private static List<TerminalProfileConfig>? _all;

    public static void Invalidate()
    {
        lock (Gate) _all = null;
    }

    public static IReadOnlyList<TerminalProfileConfig> All
    {
        get
        {
            lock (Gate) return _all ??= Build();
        }
    }

    /// <summary>默认 profile：配置指定的 id → 探测到的 pwsh 7 → 第一条。</summary>
    public static TerminalProfileConfig? Default
    {
        get
        {
            var all = All;
            if (all.Count == 0) return null;
            if (TerminalSettings.DefaultProfileId is { Length: > 0 } id)
            {
                var picked = all.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
                if (picked is not null) return picked;
            }
            return all[0];
        }
    }

    public static TerminalProfileConfig? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return Default;
        return All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private static List<TerminalProfileConfig> Build()
    {
        var detected = Detect();
        // 用户配置优先：同 id 覆盖探测项，其余追加。
        var merged = new List<TerminalProfileConfig>();
        foreach (var custom in TerminalSettings.ConfiguredProfiles)
        {
            merged.Add(custom);
        }
        foreach (var item in detected)
        {
            if (merged.Any(p => string.Equals(p.Id, item.Id, StringComparison.OrdinalIgnoreCase))) continue;
            merged.Add(item);
        }
        // 默认项排在最前：新建终端菜单第一项就是它。
        var fallback = merged.FirstOrDefault(p => p.Id == "pwsh") ?? merged.FirstOrDefault();
        if (fallback is not null)
        {
            merged.Remove(fallback);
            merged.Insert(0, fallback with { IsDefault = true });
        }
        return merged;
    }

    /// <summary>探测本机 shell（一次）。不存在的路径不进列表。</summary>
    public static List<TerminalProfileConfig> Detect()
    {
        var list = new List<TerminalProfileConfig>();
        void Add(string id, string name, string? path, string args = "")
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            list.Add(new TerminalProfileConfig(id, name, path, args, "detected"));
        }

        Add("pwsh", "PowerShell 7", FindOnPath("pwsh.exe"));
        var winPs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        Add("powershell", "Windows PowerShell", winPs);
        Add("cmd", "命令提示符", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "cmd.exe"));

        // Git Bash：常见安装位置 + PATH 里的 bash.exe（排除 System32 的 WSL bash）。
        foreach (var candidate in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         "Git", "bin", "bash.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         "Git", "bin", "bash.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                         "Programs", "Git", "bin", "bash.exe"),
                 })
        {
            Add("git-bash", "Git Bash", candidate, "--login -i");
        }

        var wsl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
        if (File.Exists(wsl))
        {
            foreach (var distro in ListWslDistros(wsl))
                Add("wsl-" + Slug(distro), "WSL · " + distro, wsl, "-d \"" + distro + "\"");
        }

        Add("nushell", "NuShell", FindOnPath("nu.exe"));
        return list;
    }

    private static IEnumerable<string> ListWslDistros(string wsl)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(wsl, "-l -q")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.Unicode,
            };
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) yield break;
            if (!process.WaitForExit(1500))
            {
                try { process.Kill(true); } catch { /* 已退出 */ }
                yield break;
            }
            while (process.StandardOutput.ReadLine() is { } line)
            {
                var name = line.Trim('\0', '\r', '\n', ' ');
                if (name.Length > 0) yield return name;
            }
        }
        finally { /* 无 distro / 无权限：列表为空 */ }
    }

    private static string Slug(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) ? c : '-');
        return sb.ToString().Trim('-');
    }

    private static string? FindOnPath(string fileName)
    {
        var pathExts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Directory.Exists(dir)) continue;
            var full = Path.Combine(dir, fileName);
            if (File.Exists(full)) return full;
            foreach (var ext in pathExts)
            {
                var withExt = Path.Combine(dir, fileName + ext.ToLowerInvariant());
                if (File.Exists(withExt)) return withExt;
            }
        }
        return null;
    }
}
