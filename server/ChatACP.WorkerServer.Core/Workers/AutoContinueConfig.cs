using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Workers;

// ─────────────────────────────────────────────────────────────────────────────
// auto-continue 配置（shared/autoContinue.ts 移植；§5.2/§6.14）：
// ~/.chatacp/auto-continue.json — 运行时零内置默认；文件缺失 → null（不武装）。
// enabled 仅显式 true 且配置完整合法才开启；坏 JSON / 字段缺失 / 空 patterns /
// 空 prompt / maxConsecutive 越界 → fail-closed（null）。普通条目 = 大小写不敏感
// 子串；/…/ = 正则作用于原始 message；坏正则剔除。
// ─────────────────────────────────────────────────────────────────────────────

public sealed class AutoContinueSettings
{
    public required List<string> Patterns { get; init; }
    public required int MaxConsecutive { get; init; }
    public required string Prompt { get; init; }
}

public static class AutoContinueConfig
{
    private static readonly object Lock = new();
    private static (DateTimeOffset MtimeUtc, long Size, AutoContinueSettings? Settings)? _cache;
    private static string? _pathOverride;

    /// <summary>测试注入路径。</summary>
    public static void SetPathOverride(string? path)
    {
        lock (Lock)
        {
            _pathOverride = path;
            _cache = null;
        }
    }

    public static string DefaultPath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".chatacp");
            return Path.Combine(dir, "auto-continue.json");
        }
    }

    /// <summary>加载（mtime 缓存热生效）；未武装返回 null。</summary>
    public static AutoContinueSettings? Load()
    {
        var path = _pathOverride ?? DefaultPath;
        lock (Lock)
        {
            (DateTimeOffset, long)? stat = null;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists) stat = (fi.LastWriteTimeUtc, fi.Length);
            }
            catch
            {
                stat = null;
            }
            if (stat is null)
            {
                _cache = default;
                return null;
            }
            if (_cache is { } c && c.MtimeUtc == stat.Value.Item1 && c.Size == stat.Value.Item2)
                return c.Settings;
            AutoContinueSettings? settings = null;
            try
            {
                settings = Parse(File.ReadAllText(path));
            }
            catch
            {
                settings = null; // fail-closed
            }
            _cache = (stat.Value.Item1, stat.Value.Item2, settings);
            return settings;
        }
    }

    internal static AutoContinueSettings? Parse(string json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null; // 坏 JSON → fail-closed
        }
        if (root is null) return null;
        if (root["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var enabled) || !enabled)
            return null; // false/缺失/其它值 → 关闭
        if (root["patterns"] is not JsonArray patternsArr || patternsArr.Count == 0)
            return null; // 空 patterns → 不武装
        if (root["prompt"] is not JsonValue pv || !pv.TryGetValue<string>(out var prompt) || prompt.Length == 0)
            return null; // 空 prompt → 不武装
        if (root["maxConsecutive"] is not JsonValue mv || !mv.TryGetValue<double>(out var mcRaw))
            return null;
        if (!double.IsFinite(mcRaw) || Math.Floor(mcRaw) != mcRaw) return null; // 非整数 → fail-closed
        var maxConsecutive = (int)mcRaw;
        if (maxConsecutive < 1 || maxConsecutive > 10) return null; // 越界 → fail-closed，不 clamp

        var patterns = new List<string>();
        foreach (var n in patternsArr)
        {
            if (n is not JsonValue v || !v.TryGetValue<string>(out var raw) || raw.Trim().Length == 0)
                continue;
            var p = raw.Trim();
            if (p.Length > 2 && p.StartsWith('/') && p.EndsWith('/'))
            {
                var body = p[1..^1];
                try
                {
                    _ = new System.Text.RegularExpressions.Regex(body); // 坏正则剔除
                    patterns.Add("\0regex\0" + body); // 标记为正则
                }
                catch
                {
                    // ignore bad regex
                }
            }
            else
            {
                patterns.Add(p); // 大小写不敏感子串
            }
        }
        if (patterns.Count == 0) return null;
        return new AutoContinueSettings { Patterns = patterns, MaxConsecutive = maxConsecutive, Prompt = prompt };
    }

    /// <summary>匹配（返回命中的 pattern 原文；不命中 null）。</summary>
    public static string? Match(string message, List<string> patterns)
    {
        foreach (var p in patterns)
        {
            if (p.StartsWith("\0regex\0", StringComparison.Ordinal))
            {
                try
                {
                    if (System.Text.RegularExpressions.Regex.IsMatch(
                            message, p["\0regex\0".Length..],
                            System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)))
                        return p["\0regex\0".Length..];
                }
                catch
                {
                    // ignore
                }
            }
            else if (message.Contains(p, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }
        return null;
    }
}
