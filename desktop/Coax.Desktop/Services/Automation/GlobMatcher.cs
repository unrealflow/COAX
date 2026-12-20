using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services;

/// <summary>自动化路径 Glob 匹配（U-06 自 AutomationService 拆出的静态辅助，行为等价）。</summary>
internal static class GlobMatcher
{
    private const int GlobCacheLimit = 256;
    private static readonly ConcurrentDictionary<string, Regex> GlobCache = new(StringComparer.Ordinal);

    /// <summary>
    /// glob 匹配：用 <see cref="RegexOptions.NonBacktracking"/> 保证线性时间（病态输入不回溯爆炸），
    /// 另带 200 ms 超时兜底；编译结果按 pattern 缓存。
    /// </summary>
    internal static bool GlobMatch(string pattern, string text)
    {
        if (pattern == "*") return true;
        if (!GlobCache.TryGetValue(pattern, out var regex))
        {
            var compiled = Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".");
            var created = new Regex(
                compiled,
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking,
                TimeSpan.FromMilliseconds(200));
            if (GlobCache.Count >= GlobCacheLimit) GlobCache.Clear();
            regex = GlobCache.GetOrAdd(pattern, created);
        }
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

}
