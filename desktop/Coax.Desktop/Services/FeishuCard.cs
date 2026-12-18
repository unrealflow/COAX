using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services;

/// <summary>飞书投递渠道（<c>~/.chatacp/coax-channels.jsonc</c>）。</summary>
public sealed record FeishuChannel(
    string Name,
    string? Webhook = null,
    string? SignSecret = null,
    string? ChatId = null,
    string? AppId = null,
    string? AppSecret = null,
    string Domain = "feishu",
    bool Enabled = true)
{
    public bool HasOpenApi =>
        !string.IsNullOrWhiteSpace(ChatId) &&
        !string.IsNullOrWhiteSpace(AppId) &&
        !string.IsNullOrWhiteSpace(AppSecret);

    public bool HasChatId => !string.IsNullOrWhiteSpace(ChatId);

    public bool HasWebhook => !string.IsNullOrWhiteSpace(Webhook);
}

public enum FeishuCardStatus
{
    Passed,
    Failed,
    Error,
    Info,
}

public sealed record FeishuCardOptions(
    string JobName,
    FeishuCardStatus Status,
    string FinalText,
    string? LogPath = null,
    IReadOnlyList<string>? Meta = null,
    string? Title = null,
    string? Subtitle = null);

public sealed record FeishuPushResult(bool Ok, string? Via, string? Error);

/// <summary>
/// 飞书交互卡片（对齐 ChatACP <c>feishuPush.ts</c>）：Zenith 形态的
/// <c>config + header + markdown/hr/note</c>，投递链 OpenAPI → lark-cli → webhook，先成功者胜。
/// 绝不抛异常；日志不出现 webhook / appSecret。
/// </summary>
public static class FeishuCard
{
    private const int FinalTextMax = 4000;
    private const int BodySnippetMax = 200;
    private const int PushTimeoutMs = 10_000;
    private const int CliTimeoutMs = 20_000;

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>渠道数组里的「全部启用渠道」哨兵；空数组表示不推送（对齐 ChatACP）。</summary>
    public const string AllChannels = "*";

    /// <summary>与 <see cref="AllChannels"/> 等价的别名，便于在工具参数里表达「全部」。</summary>
    public const string AllChannelsAlias = "@all";

    /// <summary>是否是「全部启用渠道」哨兵（去空白、大小写不敏感）。</summary>
    public static bool IsAllChannels(string? name)
    {
        var value = name?.Trim();
        return value is { Length: > 0 }
            && (value == AllChannels || string.Equals(value, AllChannelsAlias, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>读取显式渠道数组（含停用项）；管理面板用它展示，投递侧再过滤停用。</summary>
    public static IReadOnlyList<FeishuChannel> ReadConfigured() =>
        Services.Notifications.FeishuChannelStore.List();

    /// <summary>
    /// 解析投递渠道：空 / 未声明 = 不推送；<c>*</c> / <c>@all</c> = 全部启用渠道；
    /// 具名渠道按名字匹配（面板测试可点名停用渠道）。
    /// </summary>
    public static IReadOnlyList<FeishuChannel> ResolveChannels(IReadOnlyList<string>? wanted = null)
    {
        var list = ReadConfigured().ToList();
        if (wanted is { Count: > 0 })
        {
            if (wanted.Any(IsAllChannels)) return list.Where(c => c.Enabled).ToList();
            // 管理面板的「测试」显式点名：停用渠道也要能发出去验证。
            return list.Where(c => wanted.Any(w =>
                string.Equals(w, c.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        }
        return [];
    }

    /// <summary>构建并投递；返回首个成功渠道。空渠道 / 未配置渠道时 <c>Ok=false</c> 且不打扰调用方。</summary>
    public static async Task<FeishuPushResult> SendAsync(
        FeishuCardOptions options, IReadOnlyList<string>? wantedChannels = null,
        CancellationToken ct = default)
    {
        var channels = ResolveChannels(wantedChannels);
        if (channels.Count == 0)
            return new FeishuPushResult(false, null, "未声明渠道或渠道未配置");
        var card = Build(options);
        var errors = new List<string>();
        foreach (var channel in channels)
        {
            var result = await DeliverAsync(card, channel, ct).ConfigureAwait(false);
            if (result.Ok) return result;
            errors.Add($"{channel.Name}: {result.Error}");
        }
        return new FeishuPushResult(false, null, string.Join("；", errors));
    }

    /// <summary>Zenith 形态卡片：config + header + markdown + hr + note。</summary>
    public static JsonObject Build(FeishuCardOptions options)
    {
        var body = Truncate(NormalizeMarkdown(options.FinalText ?? ""));
        var elements = new JsonArray
        {
            (JsonNode)new JsonObject { ["tag"] = "markdown", ["content"] = body.Length > 0 ? body : "_(无输出)_" },
        };

        var meta = (options.Meta ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        if (meta.Count > 0)
        {
            elements.Add((JsonNode)new JsonObject { ["tag"] = "hr" });
            elements.Add((JsonNode)new JsonObject
            {
                ["tag"] = "markdown",
                ["content"] = "<font color='grey'>" + string.Join(" · ", meta) + "</font>",
            });
        }
        if (!string.IsNullOrWhiteSpace(options.LogPath))
        {
            elements.Add((JsonNode)new JsonObject
            {
                ["tag"] = "note",
                ["elements"] = new JsonArray(new JsonObject
                {
                    ["tag"] = "plain_text",
                    ["content"] = "log: " + options.LogPath,
                }),
            });
        }

        return new JsonObject
        {
            ["config"] = new JsonObject { ["enable_forward"] = true, ["width_mode"] = "fill" },
            ["header"] = new JsonObject
            {
                ["template"] = StatusTemplate(options.Status),
                ["title"] = new JsonObject
                {
                    ["tag"] = "plain_text",
                    ["content"] = options.Title ?? ("Coax Automation · " + options.JobName),
                },
                ["subtitle"] = new JsonObject
                {
                    ["tag"] = "plain_text",
                    ["content"] = options.Subtitle ??
                        (StatusIcon(options.Status) + " " + StatusLabel(options.Status) + " ｜ " + NowString()),
                },
            },
            ["elements"] = elements,
        };
    }

    /// <summary>飞书 Markdown 没有表格组件：把 <c>| a | b |</c> 管道表改写成 <c>- 列：值；列：值</c>。围栏代码不动。</summary>
    public static string NormalizeMarkdown(string text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
        var rewritten = new List<string>(lines.Length);
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                rewritten.Add(line);
                continue;
            }
            var next = i + 1 < lines.Length ? lines[i + 1] : null;
            if (!inFence && line.Contains('|') && next is not null && IsTableSeparator(next))
            {
                var headers = TableCells(line);
                var rows = new List<string[]>();
                var j = i + 2;
                while (j < lines.Length && lines[j].Trim().Length > 0 && lines[j].Contains('|'))
                {
                    rows.Add(TableCells(lines[j]));
                    j++;
                }
                if (rows.Count == 0)
                {
                    rewritten.Add(string.Join(" · ", headers.Where(h => h.Length > 0)));
                }
                else
                {
                    foreach (var cells in rows)
                    {
                        var parts = new List<string>();
                        for (var k = 0; k < headers.Length; k++)
                        {
                            var cell = k < cells.Length ? cells[k].Trim() : "";
                            if (cell.Length == 0) continue;
                            parts.Add(headers[k].Length > 0 ? headers[k] + "：" + cell : cell);
                        }
                        rewritten.Add("- " + string.Join("；", parts));
                    }
                }
                i = j - 1;
                continue;
            }
            rewritten.Add(line);
        }
        return string.Join("\n", rewritten);
    }

    private static string Truncate(string text)
    {
        if (text.Length <= FinalTextMax) return text;
        // 先找段落边界，再找行边界；半行表格与半句话在飞书里很难看。
        var cut = text.LastIndexOf("\n\n", FinalTextMax, StringComparison.Ordinal);
        if (cut < FinalTextMax * 0.6) cut = text.LastIndexOf('\n', FinalTextMax);
        if (cut < FinalTextMax * 0.6) cut = FinalTextMax;
        var body = text[..cut].TrimEnd();
        var fences = body.Split('\n').Count(l => l.TrimStart().StartsWith("```", StringComparison.Ordinal));
        if (fences % 2 == 1) body += "\n```";
        return body + "\n\n…（已截断）";
    }

    private static async Task<FeishuPushResult> DeliverAsync(JsonObject card, FeishuChannel channel,
        CancellationToken ct)
    {
        var errors = new List<string>();
        if (channel.HasOpenApi)
        {
            var r = await PushViaOpenApiAsync(card, channel, ct).ConfigureAwait(false);
            if (r.Ok) return r;
            errors.Add("openapi: " + (r.Error ?? "unknown"));
        }
        if (channel.HasChatId)
        {
            var r = await PushViaLarkCliAsync(card, channel, ct).ConfigureAwait(false);
            if (r.Ok) return r;
            errors.Add("lark-cli: " + (r.Error ?? "unknown"));
        }
        if (channel.HasWebhook)
        {
            var r = await PostToWebhookAsync(card, channel, ct).ConfigureAwait(false);
            if (r.Ok) return r;
            errors.Add("webhook: " + (r.Error ?? "unknown"));
        }
        return errors.Count > 0
            ? new FeishuPushResult(false, null, string.Join("；", errors))
            : new FeishuPushResult(false, null, "渠道未配置：需要 chatId 或 webhook");
    }

    private static async Task<FeishuPushResult> PostToWebhookAsync(JsonObject card, FeishuChannel channel,
        CancellationToken ct)
    {
        try
        {
            var body = new JsonObject { ["msg_type"] = "interactive", ["card"] = card.DeepClone() };
            if (!string.IsNullOrWhiteSpace(channel.SignSecret))
            {
                var timestamp = (DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString();
                body["timestamp"] = timestamp;
                body["sign"] = Sign(timestamp, channel.SignSecret!);
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(PushTimeoutMs);
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(channel.Webhook!, content, cts.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var snippet = text.Length > BodySnippetMax ? text[..BodySnippetMax] : text;
            if (!response.IsSuccessStatusCode)
                return new FeishuPushResult(false, null, $"HTTP {(int)response.StatusCode}: {snippet}");
            try
            {
                var json = JsonNode.Parse(text) as JsonObject;
                var code = json?["StatusCode"] is JsonValue sc && sc.TryGetValue<int>(out var s1) ? s1
                    : json?["code"] is JsonValue c && c.TryGetValue<int>(out var s2) ? s2 : 0;
                if (code != 0) return new FeishuPushResult(false, null, $"feishu code={code}: {snippet}");
            }
            catch (Exception) { /* 非 JSON 2xx 视为送达 */ }
            return new FeishuPushResult(true, "webhook", null);
        }
        catch (OperationCanceledException)
        {
            return new FeishuPushResult(false, null, "推送超时（10s）");
        }
        catch (Exception ex)
        {
            return new FeishuPushResult(false, null, ex.GetType().Name);
        }
    }

    private static async Task<FeishuPushResult> PushViaOpenApiAsync(JsonObject card, FeishuChannel channel,
        CancellationToken ct)
    {
        var baseUrl = channel.Domain == "lark" ? "https://open.larksuite.com" : "https://open.feishu.cn";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(PushTimeoutMs);
            var tokenBody = new JsonObject
            {
                ["app_id"] = channel.AppId,
                ["app_secret"] = channel.AppSecret,
            };
            using var tokenContent = new StringContent(tokenBody.ToJsonString(), Encoding.UTF8, "application/json");
            using var tokenResponse = await Http.PostAsync(
                baseUrl + "/open-apis/auth/v3/tenant_access_token/internal", tokenContent, cts.Token)
                .ConfigureAwait(false);
            var tokenText = await tokenResponse.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!tokenResponse.IsSuccessStatusCode)
                return new FeishuPushResult(false, null, $"tenant_access_token HTTP {(int)tokenResponse.StatusCode}");
            var tokenJson = JsonNode.Parse(tokenText) as JsonObject;
            var code = tokenJson?["code"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? c : -1;
            var token = tokenJson?["tenant_access_token"]?.GetValue<string>();
            if (code != 0 || string.IsNullOrEmpty(token))
                return new FeishuPushResult(false, null, $"tenant_access_token code={code}");

            var sendBody = new JsonObject
            {
                ["receive_id"] = channel.ChatId,
                ["msg_type"] = "interactive",
                ["content"] = card.ToJsonString(),
            };
            using var request = new HttpRequestMessage(HttpMethod.Post,
                baseUrl + "/open-apis/im/v1/messages?receive_id_type=chat_id")
            {
                Content = new StringContent(sendBody.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await Http.SendAsync(request, cts.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var snippet = text.Length > BodySnippetMax ? text[..BodySnippetMax] : text;
            if (!response.IsSuccessStatusCode)
                return new FeishuPushResult(false, null, $"OpenAPI HTTP {(int)response.StatusCode}: {snippet}");
            try
            {
                var json = JsonNode.Parse(text) as JsonObject;
                if (json?["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var sendCode) && sendCode != 0)
                    return new FeishuPushResult(false, null, $"OpenAPI code={sendCode}: {snippet}");
            }
            catch (Exception) { /* 非 JSON 2xx 视为送达 */ }
            return new FeishuPushResult(true, "openapi", null);
        }
        catch (OperationCanceledException)
        {
            return new FeishuPushResult(false, null, "推送超时（10s）");
        }
        catch (Exception ex)
        {
            return new FeishuPushResult(false, null, ex.GetType().Name);
        }
    }

    private static async Task<FeishuPushResult> PushViaLarkCliAsync(JsonObject card, FeishuChannel channel,
        CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), $"coax-feishu-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(file, card.ToJsonString(),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new FeishuPushResult(false, null, "写入卡片临时文件失败: " + ex.GetType().Name);
        }

        var errors = new List<string>();
        try
        {
            foreach (var asKind in new[] { "bot", "user" })
            {
                var (ok, stdout, stderr) = await RunLarkCliAsync(
                    ["im", "+messages-send", "--chat-id", channel.ChatId!,
                     "--msg-type", "interactive", "--content", "@" + file, "--as", asKind],
                    ct).ConfigureAwait(false);
                if (!ok)
                {
                    errors.Add($"{asKind}: {(stderr.Length > 0 ? stderr : "exit≠0")}");
                    continue;
                }
                try
                {
                    var json = JsonNode.Parse(stdout) as JsonObject;
                    if (json?["ok"] is JsonValue v && v.TryGetValue<bool>(out var passed) && !passed)
                    {
                        errors.Add($"{asKind}: ok=false");
                        continue;
                    }
                }
                catch (Exception) { /* 有的版本成功时打印人类可读文本，exit 0 为准 */ }
                return new FeishuPushResult(true, "lark-cli:" + asKind, null);
            }
            return new FeishuPushResult(false, null, "lark-cli 发送失败（" + string.Join("；", errors) + "）");
        }
        finally
        {
            try { File.Delete(file); } catch (Exception) { /* 临时文件清理失败不影响结果 */ }
        }
    }

    internal static async Task<(bool Ok, string Stdout, string Stderr)> RunLarkCliAsync(
        IReadOnlyList<string> args, CancellationToken ct)
    {
        ProcessStartInfo psi;
        try
        {
            psi = BuildLarkStartInfo(args);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
        if (RunnerForTest is { } runner)
        {
            try { return runner(psi); }
            catch (Exception ex) { return (false, "", ex.GetType().Name); }
        }

        try
        {
            using var process = new Process { StartInfo = psi };
            process.Start();
            var outTask = process.StandardOutput.ReadToEndAsync(ct);
            var errTask = process.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CliTimeoutMs);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stdout = await outTask.ConfigureAwait(false);
            var stderr = await errTask.ConfigureAwait(false);
            return (process.ExitCode == 0, stdout, Clip(stderr));
        }
        catch (OperationCanceledException)
        {
            return (false, "", "lark-cli 超时");
        }
        catch (Exception ex)
        {
            return (false, "", ex.GetType().Name);
        }
    }

    /// <summary>单测钩子：替代真实进程执行，参数为已构造好的启动信息。</summary>
    internal static Func<ProcessStartInfo, (bool Ok, string Stdout, string Stderr)>? RunnerForTest { get; set; }

    /// <summary>P2-10：shim 入口解析正则超时（与 HostToolBridge.RegexMatchTimeout 同值 2 s；测试可缩短）。</summary>
    internal static TimeSpan ShimRegexTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 解析 lark-cli 的真实入口并构造启动信息（不经 cmd.exe，也不读取 COMSPEC）：
    /// PATH 上的 <c>lark-cli.exe</c> 直接执行；<c>.cmd</c> / <c>.bat</c> npm shim
    /// 解析其引用的 <c>node_modules\...\*.js</c> 入口后以 node 执行。解析失败抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    internal static ProcessStartInfo BuildLarkStartInfo(IReadOnlyList<string> args, string? pathEnv = null)
    {
        var found = FindLarkLauncher(pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "");
        if (found is null)
            throw new InvalidOperationException("未找到 lark-cli 启动器（PATH 中没有 lark-cli.exe / lark-cli.cmd）");

        if (found.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            found.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var entry = TryResolveShimEntry(found);
            if (entry is null)
                throw new InvalidOperationException("lark-cli shim 无法解析到 node_modules 入口：" + found);
            var psi = NewStartInfo("node");
            psi.ArgumentList.Add(entry);
            foreach (var a in args) psi.ArgumentList.Add(a);
            return psi;
        }

        var direct = NewStartInfo(found);
        foreach (var a in args) direct.ArgumentList.Add(a);
        return direct;
    }

    private static ProcessStartInfo NewStartInfo(string fileName) => new()
    {
        FileName = fileName,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };

    private static string? FindLarkLauncher(string pathEnv)
    {
        var names = OperatingSystem.IsWindows()
            ? new[] { "lark-cli.exe", "lark-cli.cmd", "lark-cli.bat" }
            : new[] { "lark-cli" };
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0) continue;
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (Exception)
                {
                    // 非法 PATH 条目跳过
                }
            }
        }
        return null;
    }

    private static string? TryResolveShimEntry(string shimPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(shimPath);
        }
        catch (Exception)
        {
            return null;
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(shimPath)) ?? "";
        if (dir.Length > 0)
        {
            var expanded = dir + Path.DirectorySeparatorChar;
            text = text.Replace("%~dp0", expanded, StringComparison.OrdinalIgnoreCase)
                       .Replace("%dp0%", expanded, StringComparison.OrdinalIgnoreCase);
        }
        const string pattern = @"(?<q>""[^""]*node_modules[^""]+?\.(?:c?js|mjs)"")|(?<u>[^\s""']*node_modules[^\s""']+?\.(?:c?js|mjs))";
        try
        {
            foreach (Match m in Regex.Matches(text, pattern, RegexOptions.IgnoreCase, ShimRegexTimeout))
            {
                var raw = m.Groups["q"].Success
                    ? m.Groups["q"].Value.Trim('"')
                    : m.Groups["u"].Value.Trim();
                if (raw.StartsWith('%')) continue;
                var candidate = raw.Replace('/', Path.DirectorySeparatorChar);
                if (!Path.IsPathRooted(candidate)) candidate = Path.Combine(dir, candidate);
                try
                {
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch (Exception)
                {
                    // 非法路径跳过
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // P2-10：shim 文本病态导致正则超时按解析失败处理（上层抛 InvalidOperationException）。
            return null;
        }
        return null;
    }

    private static string Clip(string text) =>
        text.Length > BodySnippetMax ? text[..BodySnippetMax] : text.Trim();

    private static string Sign(string timestamp, string signSecret)
    {
        var key = timestamp + "\n" + signSecret;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return Convert.ToBase64String(hmac.ComputeHash([]));
    }

    private static string StatusTemplate(FeishuCardStatus status) => status switch
    {
        FeishuCardStatus.Passed => "green",
        FeishuCardStatus.Failed => "red",
        FeishuCardStatus.Error => "orange",
        _ => "indigo",
    };

    private static string StatusIcon(FeishuCardStatus status) => status switch
    {
        FeishuCardStatus.Passed => "✅",
        FeishuCardStatus.Failed => "❌",
        FeishuCardStatus.Error => "⚠️",
        _ => "✨",
    };

    private static string StatusLabel(FeishuCardStatus status) => status switch
    {
        FeishuCardStatus.Passed => "完成",
        FeishuCardStatus.Failed => "失败",
        FeishuCardStatus.Error => "错误",
        _ => "信息",
    };

    private static string NowString() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    private static string[] TableCells(string line)
    {
        var body = line.Trim();
        if (body.StartsWith("|")) body = body[1..];
        if (body.EndsWith("|")) body = body[..^1];
        return body.Split('|').Select(c => c.Trim()).ToArray();
    }

    private static bool IsTableSeparator(string line)
    {
        var s = line.Trim();
        if (!s.Contains('-') || !s.All(c => c is '|' or ' ' or ':' or '-')) return false;
        return s.TrimStart('|').TrimStart().StartsWith("---");
    }
}
