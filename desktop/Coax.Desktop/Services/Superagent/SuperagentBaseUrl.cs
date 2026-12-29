using System;
using System.Text;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 模型端点规范化：目录解析（Grok / dsh 配置）与请求地址共用同一口径。
/// <para>
/// 独立成文件是因为 <c>Coax.SuperAgent</c> 子进程按源码链接共用本实现（不引用桌面程序集），
/// <see cref="SuperagentModelCatalog"/> 仍在同命名空间内委托到这里，测试入口不变。
/// </para>
/// </summary>
public static class SuperagentBaseUrl
{
    public static string Normalize(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            // 配置里省略 scheme 的端点：本机回环按 http，其它按 https。
            var loopback = text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                           text.StartsWith("127.", StringComparison.Ordinal) ||
                           text.StartsWith("[::1]", StringComparison.Ordinal);
            text = (loopback ? "http" : "https") + "://" + text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return "";

        var path = uri.AbsolutePath.TrimEnd('/');
        // 历史配置里偶有 /v1/v1：保留一个。
        while (path.EndsWith("/v1/v1", StringComparison.OrdinalIgnoreCase))
            path = path[..^3];

        var builder = new StringBuilder(uri.Scheme.Length + uri.Host.Length + path.Length + 16);
        builder.Append(uri.Scheme.ToLowerInvariant()).Append("://").Append(uri.Host.ToLowerInvariant());
        if (!uri.IsDefaultPort) builder.Append(':').Append(uri.Port);
        builder.Append(path);
        return builder.ToString();
    }
}
