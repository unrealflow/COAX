using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// <c>config.read</c> 的纯逻辑：只允许读 <c>~/.chatacp/cron.json</c> 与
/// <c>~/.chatacp/coax-channels.jsonc</c>，返回前对 appSecret / signSecret / webhook 脱敏。
/// 白名单之外的路径（含工作区文件）一律拒绝，避免把配置读取放大成任意文件读取。
/// </summary>
internal static class SuperagentConfigRead
{
    public const string CronTarget = "cron.json";
    public const string ChannelsTarget = "coax-channels.jsonc";
    public const int MaxBytes = 256 * 1024;

    private static readonly Regex SecretPair = new(
        "\"(?<key>appSecret|signSecret)\"\\s*:\\s*\"(?:[^\"\\\\]|\\\\.)*\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WebhookPair = new(
        "\"webhook\"\\s*:\\s*\"(?<value>(?:[^\"\\\\]|\\\\.)*)\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static SuperagentOutcome Read(string? target) => Read(target, SharedConfig.Home, MaxBytes);

    /// <summary>target 归一化成白名单文件；未知 target 返回 null。</summary>
    public static string? ResolvePath(string? target, string home)
    {
        var key = (target ?? "").Trim().ToLowerInvariant();
        var file = key switch
        {
            "cron" or "cron.json" => CronTarget,
            "channels" or "coax-channels" or "coax-channels.jsonc" => ChannelsTarget,
            _ => null,
        };
        return file is null ? null : Path.Combine(home, file);
    }

    public static SuperagentOutcome Read(string? target, string home, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(target))
            return SuperagentOutcome.Fail("CONFIG_TARGET_REQUIRED", "target 不能为空");
        if (ResolvePath(target, home) is not { } path)
            return SuperagentOutcome.Fail("CONFIG_UNKNOWN_TARGET",
                "只允许读取 cron.json 与 coax-channels.jsonc（其他路径不在白名单）");
        if (!File.Exists(path))
            return SuperagentOutcome.Fail("CONFIG_NOT_FOUND", "配置文件不存在：" + path);

        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("CONFIG_READ_FAILED", "读取失败：" + ex.Message);
        }

        var cap = Math.Max(1024, maxBytes);
        var truncated = text.Length > cap;
        if (truncated) text = text[..cap];
        return SuperagentOutcome.Ok(new JsonObject
        {
            ["target"] = Path.GetFileName(path),
            ["path"] = path,
            ["content"] = Redact(text),
            ["truncated"] = truncated,
            ["redacted"] = true,
        });
    }

    /// <summary>appSecret / signSecret 整值替换；webhook 保留 scheme + host，路径与 token 替换。</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var masked = SecretPair.Replace(text,
            match => "\"" + match.Groups["key"].Value + "\":\"***\"");
        return WebhookPair.Replace(masked,
            match => "\"webhook\":\"" + MaskUrl(match.Groups["value"].Value) + "\"");
    }

    private static string MaskUrl(string value)
    {
        var text = value.Trim();
        if (text.Length == 0) return "";
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
            ? uri.Scheme + "://" + uri.Authority + "/***"
            : "***";
    }
}
