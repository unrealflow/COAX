namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super-agent 模型目录的一项（只读，不回写 Grok / dsh 配置）。
/// <para>
/// 凭据同时暴露 <see cref="ApiKey"/>（解析后的明文）与 <see cref="ApiKeyEnv"/>（来源环境变量名），
/// 日志与异常信息只能输出 <see cref="DisplayName"/> / <see cref="ModelId"/> / <see cref="Source"/>：
/// <see cref="ToString"/> 已按此收口，不要直接序列化整个对象或拼接 <see cref="ApiKey"/>。
/// </para>
/// </summary>
public sealed record SuperagentModel(
    string Key,
    string DisplayName,
    string ModelId,
    string BaseUrl,
    string? ApiKey,
    string? ApiKeyEnv,
    int? ContextWindow,
    int? MaxOutputTokens,
    IReadOnlyDictionary<string, string> ReasoningEfforts,
    IReadOnlyDictionary<string, string> ExtraHeaders,
    string Source)
{
    /// <summary>可用凭据是否已解析出来（无 key 时 Super-agent 不能启动，设置页显示「模型未配置」）。</summary>
    public bool HasCredentials => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>来源登记表：<c>grok</c> / <c>dsh</c> / <c>grok+dsh</c>。</summary>
    public const string SourceGrok = "grok";
    public const string SourceDsh = "dsh";
    public const string SourceMerged = "grok+dsh";

    /// <summary>诊断 / 日志用；刻意不含 base URL 之外的细节，也不含 key。</summary>
    public override string ToString() => $"{DisplayName} [{ModelId}] ({Source})";
}
