using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Notifications;

/// <summary>
/// COAX 自己的通知渠道清单：<c>~/.chatacp/coax-channels.jsonc</c>（JSONC，支持注释）。
/// 与 ChatACP 的 <c>.vscode/chatacp-cron.jsonc</c> / <c>agents.json</c> 都不共享；
/// 管理面板只改这一份文件，投递仍走 <see cref="FeishuCard"/> 的三路链。
/// </summary>
public static class FeishuChannelStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>写文件时固定带上的注释头；行内注释在面板保存后不保留。</summary>
    private const string FileHeader =
        "// COAX 通知渠道（JSONC）：面板保存会重写本文件，行内注释不会保留。\n" +
        "// 字段：name / webhook / signSecret / chatId / appId / appSecret / domain / enabled。\n";

    /// <summary>渠道文件；<c>CHATACP_HOME</c> 可重定向，取证运行用独立 home。</summary>
    public static string FilePath => Path.Combine(SharedConfig.Home, "coax-channels.jsonc");

    /// <summary>显式配置的渠道（含停用项）。</summary>
    public static IReadOnlyList<FeishuChannel> List() => ReadAll();

    /// <summary>读渠道数组；文件缺失 / JSON 损坏按空表处理，渠道配置不该拖垮主界面。</summary>
    private static IReadOnlyList<FeishuChannel> ReadAll()
    {
        if (LoadRoot()?["channels"] is not JsonArray array) return [];
        var list = new List<FeishuChannel>();
        foreach (var item in array)
        {
            if (item is not JsonObject o) continue;
            var name = Str(o, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new FeishuChannel(
                name!,
                Str(o, "webhook"),
                Str(o, "signSecret"),
                Str(o, "chatId"),
                Str(o, "appId"),
                Str(o, "appSecret"),
                string.Equals(Str(o, "domain"), "lark", StringComparison.OrdinalIgnoreCase) ? "lark" : "feishu",
                o["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var enabled) || enabled));
        }
        return list;
    }

    /// <summary>返回首个校验错误；通过返回 null。错误文案不含任何 secret。</summary>
    public static string? Validate(FeishuChannel channel)
    {
        var name = channel.Name?.Trim() ?? "";
        if (name.Length == 0) return "Channel name is required";
        if (name.Length > 64) return "Channel name cannot exceed 64 characters";
        if (!string.IsNullOrWhiteSpace(channel.Webhook)
            && !(channel.Webhook.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                 || channel.Webhook.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            return "Webhook must be an http(s) URL";
        var hasApp = !string.IsNullOrWhiteSpace(channel.AppId) || !string.IsNullOrWhiteSpace(channel.AppSecret);
        if (hasApp)
        {
            if (string.IsNullOrWhiteSpace(channel.ChatId)
                || string.IsNullOrWhiteSpace(channel.AppId)
                || string.IsNullOrWhiteSpace(channel.AppSecret))
                return "OpenAPI requires chatId, appId and appSecret";
        }
        if (string.IsNullOrWhiteSpace(channel.Webhook) && string.IsNullOrWhiteSpace(channel.ChatId))
            return "Fill in at least a webhook or a chatId (lark-cli)";
        return null;
    }

    /// <summary>按 <c>name</c> 新增或更新；保留同一条目里的未知字段。</summary>
    public static void Upsert(FeishuChannel channel)
    {
        lock (Gate)
        {
            var root = LoadRoot() ?? new JsonObject();
            var array = root["channels"] as JsonArray ?? new JsonArray();
            var name = channel.Name.Trim();
            var index = -1;
            JsonObject? target = null;
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is not JsonObject item) continue;
                var itemName = Str(item, "name");
                if (!string.Equals(itemName?.Trim(), name, StringComparison.OrdinalIgnoreCase)) continue;
                index = i;
                target = item;
                break;
            }
            target ??= new JsonObject();
            target["name"] = name;
            SetOrRemove(target, "webhook", channel.Webhook);
            SetOrRemove(target, "signSecret", channel.SignSecret);
            SetOrRemove(target, "chatId", channel.ChatId);
            SetOrRemove(target, "appId", channel.AppId);
            SetOrRemove(target, "appSecret", channel.AppSecret);
            if (string.Equals(channel.Domain, "lark", StringComparison.OrdinalIgnoreCase)) target["domain"] = "lark";
            else target.Remove("domain");
            if (channel.Enabled) target.Remove("enabled");
            else target["enabled"] = false;
            // 命中已有条目时已就地改过；JsonNode 不能有两个 parent，
            // 把同一个节点再赋回数组会抛「The node already has a parent」。
            // 强转 JsonNode 走非泛型 Add，避免 AOT 下的 IL2026/IL3050（泛型 Add<T> 依赖反射序列化）。
            if (index < 0) array.Add((JsonNode)target);
            root["version"] = 1;
            root["channels"] = array;
            Save(root);
        }
    }

    /// <summary>按 <c>name</c> 删除；不存在返回 false。</summary>
    public static bool Delete(string name)
    {
        lock (Gate)
        {
            var root = LoadRoot();
            if (root?["channels"] is not JsonArray array) return false;
            var removed = false;
            for (var i = array.Count - 1; i >= 0; i--)
            {
                if (array[i] is not JsonObject item) continue;
                var itemName = Str(item, "name");
                if (!string.Equals(itemName?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                array.RemoveAt(i);
                removed = true;
            }
            if (!removed) return false;
            Save(root!);
            return true;
        }
    }

    /// <summary>把 secret / token 从任意字符串里抹掉（测试结果与日志共用）。</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var redacted = text;
        foreach (var channel in List())
        {
            foreach (var secret in new[] { channel.Webhook, channel.SignSecret, channel.AppSecret })
            {
                if (string.IsNullOrWhiteSpace(secret) || secret.Length < 6) continue;
                redacted = redacted.Replace(secret, "***", StringComparison.Ordinal);
            }
        }
        return redacted;
    }

    public static string KindOf(FeishuChannel channel) =>
        channel.HasOpenApi ? "OpenAPI"
        : channel.HasChatId ? "lark-cli"
        : channel.HasWebhook ? "webhook"
        : "Not configured";

    public static string EndpointOf(FeishuChannel channel)
    {
        if (channel.HasOpenApi) return $"chat {Mask(channel.ChatId)} · app {Mask(channel.AppId)}";
        if (channel.HasChatId) return $"chat {Mask(channel.ChatId)}";
        if (channel.HasWebhook) return $"webhook {MaskHost(channel.Webhook)}";
        return "No endpoint configured";
    }

    /// <summary>读 JSONC：注释与尾逗号先剥掉再交给 System.Text.Json。</summary>
    private static JsonObject? LoadRoot()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var json = StripJsonc(File.ReadAllText(FilePath));
            return string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>写 JSONC：固定两行文件头 + 缩进 JSON。</summary>
    private static void Save(JsonObject root) =>
        AtomicFile.WriteAllText(FilePath, FileHeader + root.ToJsonString(WriteOptions) + "\n");

    /// <summary>去掉 // 与 /* */ 注释（字符串内不处理），再去尾逗号；不改动其它字符位置以外的内容。</summary>
    private static string StripJsonc(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < text.Length)
                {
                    sb.Append(text[++i]);
                    continue;
                }
                if (c == '"') inString = false;
                continue;
            }
            if (c == '"')
            {
                inString = true;
                sb.Append(c);
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i += 2;
                while (i < text.Length && text[i] != '\n') i++;
                if (i < text.Length) sb.Append('\n');
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i++;
                sb.Append(' ');
                continue;
            }
            sb.Append(c);
        }
        return RemoveTrailingCommas(sb.ToString());
    }

    /// <summary>删掉 } / ] 前的尾逗号（JSONC 允许），字符串内的逗号不动。</summary>
    private static string RemoveTrailingCommas(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < text.Length)
                {
                    sb.Append(text[++i]);
                    continue;
                }
                if (c == '"') inString = false;
                continue;
            }
            if (c == '"')
            {
                inString = true;
                sb.Append(c);
                continue;
            }
            if (c == ',')
            {
                var j = i + 1;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j < text.Length && (text[j] == '}' || text[j] == ']')) continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static void SetOrRemove(JsonObject target, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) target.Remove(key);
        else target[key] = value.Trim();
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Mask(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "-";
        var text = value.Trim();
        if (text.Length <= 6) return "***";
        return text[..3] + "***" + text[^2..];
    }

    private static string MaskHost(string? webhook)
    {
        if (string.IsNullOrWhiteSpace(webhook)) return "-";
        if (!Uri.TryCreate(webhook, UriKind.Absolute, out var uri)) return "***";
        return uri.Host + uri.AbsolutePath[..Math.Min(uri.AbsolutePath.Length, 12)] + "…";
    }
}
