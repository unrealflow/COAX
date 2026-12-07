namespace Coax.Acp;

/// <summary>
/// WebSearch 结果的引用网站：从正文里的 http(s) 链接取主机名并按域名去重，
/// 供动词组头按「网站数」而不是「调用次数」计数（Grok verb_group.rs 的 <c>sources</c>）。
/// </summary>
public static class WebSources
{
    private static readonly char[] Terminators =
        [' ', '\t', '\r', '\n', '"', '\'', '<', '>', ')', ']', '}', ',', ';', '，', '。', '）', '】', '」'];

    public static IReadOnlyList<string> Extract(string text)
    {
        var hosts = new List<string>();
        if (string.IsNullOrEmpty(text)) return hosts;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var at = 0;
        while (at < text.Length)
        {
            var scheme = text.IndexOf("http", at, StringComparison.OrdinalIgnoreCase);
            if (scheme < 0) break;
            var start = scheme;
            if (!text.AsSpan(scheme).StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !text.AsSpan(scheme).StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                at = scheme + 4;
                continue;
            }

            var end = text.IndexOfAny(Terminators, start);
            if (end < 0) end = text.Length;
            var url = text[start..end].TrimEnd('.', ':');
            at = end;

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
            var host = uri.Host;
            if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
            if (host.Length == 0) continue;
            if (seen.Add(host)) hosts.Add(host);
        }
        return hosts;
    }
}
