using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ChatACP.WorkerServer.Core.Workers;

/// <summary>权限请求前的匹配结论：自动允许 / 自动拒绝 / 交给用户确认。</summary>
public enum ConfirmVerdict
{
    Ask,
    Allow,
    Deny,
}

/// <summary>
/// 审批策略（ChatACP 的 <c>confirmPolicy</c> / <c>confirmPatterns</c> 语义移植）：
/// <c>confirmPolicy</c> 是未命中任何规则时的默认档（ask / allow / deny），
/// <c>confirmPatterns</c> 是按工具名 / 标题 / 路径匹配的规则表。
///
/// 规则写法（字符串）：<c>allow:&lt;glob&gt;</c>、<c>deny:&lt;glob&gt;</c>、<c>ask:&lt;glob&gt;</c>，
/// 前缀 <c>re:</c> 改为正则（<c>deny:re:^Bash\b</c>）；不带动作前缀等价 <c>allow:</c>。
/// 对象写法：<c>{"pattern":"…","action":"deny","regex":true}</c>。
/// <b>拒绝优先</b>：先扫全部 deny 规则再扫 allow，避免一条宽泛的 allow 把写操作放过去。
/// glob 的 <c>*</c> 匹配任意长度、<c>?</c> 匹配单字符，忽略大小写。
/// </summary>
public sealed class ConfirmPolicy
{
    public static ConfirmPolicy Ask { get; } = new(ConfirmVerdict.Ask, [], [], []);

    private readonly List<ConfirmRule> _allow;
    private readonly List<ConfirmRule> _deny;
    private readonly List<ConfirmRule> _ask;

    private ConfirmPolicy(ConfirmVerdict fallback, List<ConfirmRule> allow, List<ConfirmRule> deny,
        List<ConfirmRule> ask)
    {
        Default = fallback;
        _allow = allow;
        _deny = deny;
        _ask = ask;
    }

    public ConfirmVerdict Default { get; }

    public int RuleCount => _allow.Count + _deny.Count + _ask.Count;

    /// <summary>解析配置；缺失 / 类型不符 / 坏正则都按 ask 兜底，不抛。</summary>
    public static ConfirmPolicy Parse(string? policy, JsonNode? patterns)
    {
        var fallback = policy?.Trim().ToLowerInvariant() switch
        {
            "allow" or "auto" or "yolo" => ConfirmVerdict.Allow,
            "deny" or "never" or "dontask" or "dont-ask" => ConfirmVerdict.Deny,
            _ => ConfirmVerdict.Ask,
        };

        var allow = new List<ConfirmRule>();
        var deny = new List<ConfirmRule>();
        var ask = new List<ConfirmRule>();
        switch (patterns)
        {
            case JsonArray array:
                foreach (var item in array) Add(item, allow, deny, ask);
                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    Add(JsonValue.Create(part), allow, deny, ask);
                break;
        }

        return new ConfirmPolicy(fallback, allow, deny, ask);
    }

    private static void Add(JsonNode? node, List<ConfirmRule> allow, List<ConfirmRule> deny, List<ConfirmRule> ask)
    {
        var (pattern, verdict, regex) = node switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) => SplitString(text),
            JsonObject obj => (
                obj["pattern"]?.GetValue<string>() ?? obj["glob"]?.GetValue<string>() ?? "",
                ParseVerdict(obj["action"]?.GetValue<string>() ?? obj["verdict"]?.GetValue<string>()),
                obj["regex"]?.GetValue<bool>() ?? false),
            _ => ("", ConfirmVerdict.Allow, false),
        };

        pattern = pattern.Trim();
        if (pattern.Length == 0) return;
        ConfirmRule rule;
        try
        {
            rule = new ConfirmRule(pattern, regex, verdict);
        }
        catch (Exception)
        {
            return; // 坏正则直接丢弃：宁可不自动决定，也不误放行。
        }

        (verdict switch
        {
            ConfirmVerdict.Deny => deny,
            ConfirmVerdict.Ask => ask,
            _ => allow,
        }).Add(rule);
    }

    /// <summary>识别 <c>re:</c> 与方法前缀；方法前缀后仍可再写 <c>re:</c>。</summary>
    private static (string Pattern, ConfirmVerdict Verdict, bool Regex) SplitString(string text)
    {
        var rest = text.Trim();
        var verdict = ConfirmVerdict.Allow;
        foreach (var (prefix, value) in new[]
                 {
                     ("allow:", ConfirmVerdict.Allow), ("deny:", ConfirmVerdict.Deny),
                     ("ask:", ConfirmVerdict.Ask),
                 })
        {
            if (!rest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            verdict = value;
            rest = rest[prefix.Length..].Trim();
            break;
        }

        var regex = false;
        if (rest.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
        {
            regex = true;
            rest = rest[3..];
        }
        return (rest, verdict, regex);
    }

    private static ConfirmVerdict ParseVerdict(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "deny" or "denied" or "reject" => ConfirmVerdict.Deny,
        "ask" or "prompt" => ConfirmVerdict.Ask,
        _ => ConfirmVerdict.Allow,
    };

    /// <summary>按「拒绝 → 显式询问 → 允许 → 默认档」给出结论；候选通常是工具名、标题、路径。</summary>
    public ConfirmVerdict Decide(params string?[] candidates)
    {
        var texts = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!).ToList();
        if (texts.Count == 0) return Default;
        foreach (var rule in _deny)
            if (texts.Any(rule.Matches)) return ConfirmVerdict.Deny;
        foreach (var rule in _ask)
            if (texts.Any(rule.Matches)) return ConfirmVerdict.Ask;
        foreach (var rule in _allow)
            if (texts.Any(rule.Matches)) return ConfirmVerdict.Allow;
        return Default;
    }

    /// <summary>取证 / 诊断用：给出结论与命中的规则（未命中时写 default）。</summary>
    public (ConfirmVerdict Verdict, string Reason) Explain(params string?[] candidates)
    {
        var texts = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!).ToList();
        foreach (var rule in _deny)
        {
            var hit = texts.FirstOrDefault(rule.Matches);
            if (hit is not null) return (ConfirmVerdict.Deny, $"deny:{rule.Pattern} ~ '{hit}'");
        }
        foreach (var rule in _ask)
        {
            var hit = texts.FirstOrDefault(rule.Matches);
            if (hit is not null) return (ConfirmVerdict.Ask, $"ask:{rule.Pattern} ~ '{hit}'");
        }
        foreach (var rule in _allow)
        {
            var hit = texts.FirstOrDefault(rule.Matches);
            if (hit is not null) return (ConfirmVerdict.Allow, $"allow:{rule.Pattern} ~ '{hit}'");
        }
        return (Default, "default:" + Default.ToString().ToLowerInvariant());
    }
}

/// <summary>一条规则：glob 或正则。</summary>
public sealed class ConfirmRule
{
    private readonly Regex? _regex;

    public ConfirmRule(string pattern, bool isRegex, ConfirmVerdict verdict)
    {
        Pattern = pattern;
        IsRegex = isRegex;
        Verdict = verdict;
        if (isRegex)
        {
            _regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250));
        }
        else
        {
            _regex = new Regex(GlobToRegex(pattern), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250));
        }
    }

    public string Pattern { get; }

    public bool IsRegex { get; }

    public ConfirmVerdict Verdict { get; }

    public bool Matches(string text)
    {
        try { return _regex!.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static string GlobToRegex(string glob)
    {
        var sb = new System.Text.StringBuilder("\\A");
        foreach (var c in glob)
        {
            sb.Append(c switch
            {
                '*' => ".*",
                '?' => ".",
                _ => Regex.Escape(c.ToString()),
            });
        }
        return sb.Append("\\z").ToString();
    }
}
