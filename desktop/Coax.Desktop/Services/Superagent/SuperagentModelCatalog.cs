using System.Globalization;
using System.IO;
using System.Text;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 一次模型目录加载的诊断（供设置页 / 健康面板展示）。
/// <see cref="Files"/> 是实际读到的文件，<see cref="Skipped"/> 是跳过原因计数（不含密钥）。
/// </summary>
public sealed record SuperagentCatalogDiagnostics(
    IReadOnlyList<string> Files,
    int GrokEntries,
    int DshEntries,
    int DuplicateMerges,
    IReadOnlyDictionary<string, int> Skipped,
    string? DshSettingsFile = null)
{
    public static SuperagentCatalogDiagnostics Empty { get; } =
        new([], 0, 0, 0, new Dictionary<string, int>(StringComparer.Ordinal));

    public string Summary
    {
        get
        {
            var text = $"grok={GrokEntries} · dsh={DshEntries} · merged={DuplicateMerges}";
            if (Skipped.Count == 0) return text;
            var parts = Skipped.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}");
            return text + " · skipped: " + string.Join(", ", parts);
        }
    }
}

/// <summary>
/// Super-agent 模型目录：只收录自定义 Anthropic Messages 协议端点。
/// <para>
/// 来源一 <c>%USERPROFILE%\.grok\config.toml</c> 的 <c>[model.&lt;key&gt;]</c> 表：
/// 必须同时有 <c>base_url</c> 且 <c>api_backend = "messages"</c>，只有内置模型字段的表跳过。
/// 来源二 <c>%USERPROFILE%\.dsh\settings.yaml</c>（缺省退 imported / 最新含 <c>llm-pi-ai:</c> 的 .bak）：
/// <c>llm-pi-ai.providers.*</c> 中 <c>api = "anthropic-messages"</c> 的 provider，
/// <c>models[]</c> 逐条展开。
/// </para>
/// <para>
/// 两条来源按（协议, 规范化 baseURL, 模型 id）去重；解析失败一律降级为空目录 + 诊断，不抛异常（启动路径）。
/// 目录只读，不回写 Grok / dsh 配置。
/// </para>
/// </summary>
public static class SuperagentModelCatalog
{
    /// <summary>目录只收录这一种协议；去重键把它也算进去。</summary>
    internal const string Protocol = "anthropic-messages";

    private static readonly object Gate = new();
    private static IReadOnlyList<SuperagentModel> _snapshot = [];
    private static SuperagentCatalogDiagnostics _diagnostics = SuperagentCatalogDiagnostics.Empty;
    private static bool _loaded;

    /// <summary>重新读取两个来源并刷新快照；失败时返回空列表并留下诊断。</summary>
    public static IReadOnlyList<SuperagentModel> Load()
    {
        IReadOnlyList<SuperagentModel> models;
        SuperagentCatalogDiagnostics diagnostics;
        try
        {
            models = LoadCore(out diagnostics);
        }
        catch (Exception ex)
        {
            models = [];
            diagnostics = SuperagentCatalogDiagnostics.Empty with
            {
                Skipped = new Dictionary<string, int>(StringComparer.Ordinal) { ["load-error:" + ex.GetType().Name] = 1 },
            };
        }

        lock (Gate)
        {
            _snapshot = models;
            _diagnostics = diagnostics;
            _loaded = true;
        }

        return models;
    }

    /// <summary>按 <c>Key</c> 查；也接受模型 id / 显示名（大小写不敏感），未命中返回 null。</summary>
    public static SuperagentModel? TryGet(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var models = Snapshot();
        foreach (var model in models)
        {
            if (model.Key == key) return model;
        }
        foreach (var model in models)
        {
            if (string.Equals(model.ModelId, key, StringComparison.OrdinalIgnoreCase)) return model;
        }
        foreach (var model in models)
        {
            if (string.Equals(model.DisplayName, key, StringComparison.OrdinalIgnoreCase)) return model;
        }
        return null;
    }

    /// <summary>最近一次 <see cref="Load"/> 的诊断；未加载过时先加载一次。</summary>
    public static SuperagentCatalogDiagnostics Diagnostics
    {
        get
        {
            if (Volatile.Read(ref _loaded)) return _diagnostics;
            _ = Snapshot();
            return _diagnostics;
        }
    }

    private static IReadOnlyList<SuperagentModel> Snapshot()
    {
        if (Volatile.Read(ref _loaded)) return _snapshot;
        lock (Gate)
        {
            if (!_loaded)
            {
                try
                {
                    _snapshot = LoadCore(out _diagnostics);
                }
                catch (Exception ex)
                {
                    _snapshot = [];
                    _diagnostics = SuperagentCatalogDiagnostics.Empty with
                    {
                        Skipped = new Dictionary<string, int>(StringComparer.Ordinal)
                        {
                            ["load-error:" + ex.GetType().Name] = 1,
                        },
                    };
                }
                _loaded = true;
            }
            return _snapshot;
        }
    }

    private static IReadOnlyList<SuperagentModel> LoadCore(out SuperagentCatalogDiagnostics diagnostics)
    {
        var files = new List<string>();
        var grok = TryRead(DefaultGrokConfigPath, files);
        var credentials = TryRead(DefaultCredentialsPath, files);

        var models = Parse(grok, null, credentials, DefaultDshDir, null, out diagnostics);
        if (diagnostics.DshSettingsFile is { } dshFile && !files.Contains(dshFile))
            files.Add(dshFile);
        diagnostics = diagnostics with { Files = files };
        return models;
    }

    /// <summary>测试与取证入口：直接喂两份配置文本；<paramref name="directoryForBak"/> 仅在 dshYaml 为 null 时使用。</summary>
    internal static IReadOnlyList<SuperagentModel> Parse(
        string? grokToml, string? dshYaml, string? credentialsYaml, string? directoryForBak)
        => Parse(grokToml, dshYaml, credentialsYaml, directoryForBak, null, out _);

    internal static IReadOnlyList<SuperagentModel> Parse(
        string? grokToml,
        string? dshYaml,
        string? credentialsYaml,
        string? directoryForBak,
        Func<string, string?>? env)
        => Parse(grokToml, dshYaml, credentialsYaml, directoryForBak, env, out _);

    internal static IReadOnlyList<SuperagentModel> Parse(
        string? grokToml,
        string? dshYaml,
        string? credentialsYaml,
        string? directoryForBak,
        Func<string, string?>? env,
        out SuperagentCatalogDiagnostics diagnostics)
    {
        env ??= Environment.GetEnvironmentVariable;
        var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
        var drafts = new Dictionary<string, Draft>(StringComparer.Ordinal);
        var merges = 0;

        void Add(Draft draft)
        {
            if (drafts.TryGetValue(draft.Key, out var existing))
            {
                Merge(existing, draft);
                merges++;
                return;
            }
            drafts[draft.Key] = draft;
        }

        var grokEntries = 0;
        var dshEntries = 0;
        string? dshFile = null;

        // 1) Grok config.toml
        if (grokToml is not null)
        {
            try
            {
                var grokSkipped = new Dictionary<string, int>(StringComparer.Ordinal);
                var grokDrafts = ParseGrok(grokToml, env, grokSkipped);
                grokEntries = grokDrafts.Count;
                MergeCounts(skipped, grokSkipped);
                foreach (var draft in grokDrafts) Add(draft);
            }
            catch (Exception ex)
            {
                Count(skipped, "grok-parse-error:" + ex.GetType().Name);
            }
        }

        // 2) dsh settings（文本优先；否则按 settings.yaml → imported → 最新 .bak 找第一个有 provider 的）
        var credentials = ParseCredentials(credentialsYaml, skipped);
        if (dshYaml is not null)
        {
            try
            {
                var dshSkipped = new Dictionary<string, int>(StringComparer.Ordinal);
                var dshDrafts = ParseDsh(dshYaml, env, credentials, dshSkipped);
                dshEntries = dshDrafts.Count;
                MergeCounts(skipped, dshSkipped);
                foreach (var draft in dshDrafts) Add(draft);
            }
            catch (Exception ex)
            {
                Count(skipped, "dsh-parse-error:" + ex.GetType().Name);
            }
        }
        else if (!string.IsNullOrWhiteSpace(directoryForBak))
        {
            foreach (var candidate in DshCandidates(directoryForBak))
            {
                string text;
                try
                {
                    text = File.ReadAllText(candidate);
                }
                catch (Exception)
                {
                    Count(skipped, "dsh-file-unreadable");
                    continue;
                }
                if (!text.Contains("llm-pi-ai:", StringComparison.Ordinal)) continue;

                var dshSkipped = new Dictionary<string, int>(StringComparer.Ordinal);
                List<Draft> dshDrafts;
                try
                {
                    dshDrafts = ParseDsh(text, env, credentials, dshSkipped);
                }
                catch (Exception ex)
                {
                    Count(skipped, "dsh-parse-error:" + ex.GetType().Name);
                    continue;
                }
                if (dshDrafts.Count == 0)
                {
                    Count(skipped, "dsh-empty-settings");
                    continue;
                }
                dshEntries = dshDrafts.Count;
                MergeCounts(skipped, dshSkipped);
                dshFile = candidate;
                foreach (var draft in dshDrafts) Add(draft);
                break;
            }
        }

        var models = drafts.Values
            .Select(ToModel)
            .OrderBy(model => model.Source == SuperagentModel.SourceDsh ? 1 : 0)
            .ThenBy(model => model.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(model => model.ModelId, StringComparer.Ordinal)
            .ToList();

        diagnostics = new SuperagentCatalogDiagnostics([], grokEntries, dshEntries, merges, skipped, dshFile);
        return models;
    }

    private static SuperagentModel ToModel(Draft draft) => new(
        Key: draft.Key,
        DisplayName: string.IsNullOrWhiteSpace(draft.DisplayName) ? draft.ModelId : draft.DisplayName.Trim(),
        ModelId: draft.ModelId,
        BaseUrl: draft.BaseUrl,
        ApiKey: draft.ApiKey,
        ApiKeyEnv: draft.ApiKeyEnv,
        ContextWindow: draft.ContextWindow,
        MaxOutputTokens: draft.MaxOutputTokens,
        ReasoningEfforts: draft.ReasoningEfforts,
        ExtraHeaders: draft.ExtraHeaders,
        Source: draft.FromGrok ? (draft.FromDsh ? SuperagentModel.SourceMerged : SuperagentModel.SourceGrok) : SuperagentModel.SourceDsh);

    /// <summary>同一 (协议, baseURL, 模型 id) 的两条来源合并：有值的一方补空，ExtraHeaders 并集。</summary>
    private static void Merge(Draft target, Draft extra)
    {
        target.FromDsh |= extra.FromDsh;
        if (string.IsNullOrWhiteSpace(target.DisplayName)) target.DisplayName = extra.DisplayName;
        if (string.IsNullOrWhiteSpace(target.ApiKey)) target.ApiKey = extra.ApiKey;
        if (string.IsNullOrWhiteSpace(target.ApiKeyEnv)) target.ApiKeyEnv = extra.ApiKeyEnv;
        if (target.ContextWindow is null) target.ContextWindow = extra.ContextWindow;
        if (target.MaxOutputTokens is null) target.MaxOutputTokens = extra.MaxOutputTokens;
        if (target.ReasoningEfforts.Count == 0)
        {
            foreach (var kv in extra.ReasoningEfforts) target.ReasoningEfforts[kv.Key] = kv.Value;
        }
        foreach (var kv in extra.ExtraHeaders)
            target.ExtraHeaders[kv.Key] = kv.Value;
    }

    private static List<Draft> ParseGrok(string toml, Func<string, string?> env, Dictionary<string, int> skipped)
    {
        var list = new List<Draft>();
        var root = TomlLite.Parse(toml, out var unterminated);
        if (unterminated > 0) Count(skipped, "grok-unterminated-value", unterminated);
        if (Get(root, "model") is not Dictionary<string, object?> tables) return list;

        foreach (var kv in tables)
        {
            if (kv.Value is not Dictionary<string, object?> table)
            {
                Count(skipped, "grok-model-table-invalid");
                continue;
            }

            var baseUrl = Str(table, "base_url");
            var backend = Str(table, "api_backend");
            if (string.IsNullOrWhiteSpace(baseUrl) && string.IsNullOrWhiteSpace(backend))
            {
                // [model.<内置模型>] 只覆盖 api_key 等字段：不是自定义端点。
                Count(skipped, "grok-builtin-override");
                continue;
            }
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                Count(skipped, "grok-missing-base-url");
                continue;
            }
            if (!string.Equals(backend?.Trim(), "messages", StringComparison.OrdinalIgnoreCase))
            {
                Count(skipped, "grok-api-backend-not-messages");
                continue;
            }

            var normalized = NormalizeBaseUrl(baseUrl);
            if (normalized.Length == 0)
            {
                Count(skipped, "grok-invalid-base-url");
                continue;
            }

            var modelId = Str(table, "model")?.Trim();
            if (string.IsNullOrWhiteSpace(modelId)) modelId = kv.Key;
            var draft = new Draft
            {
                BaseUrl = normalized,
                ModelId = modelId,
                DisplayName = Str(table, "name") ?? kv.Key,
                FromGrok = true,
            };

            var apiKey = Str(table, "api_key");
            if (!string.IsNullOrWhiteSpace(apiKey)) draft.ApiKey = apiKey.Trim();
            var (envName, envValue) = ReadEnvKey(Get(table, "env_key"), env);
            if (envName is not null) draft.ApiKeyEnv = envName;
            if (draft.ApiKey is null && !string.IsNullOrWhiteSpace(envValue)) draft.ApiKey = envValue;

            draft.ContextWindow = PositiveInt(Get(table, "context_window"));
            draft.MaxOutputTokens = PositiveInt(Get(table, "max_completion_tokens"));
            var effort = Str(table, "reasoning_effort");
            if (!string.IsNullOrWhiteSpace(effort)) draft.ReasoningEfforts["default"] = effort.Trim();
            ReadHeaders(Get(table, "extra_headers"), draft.ExtraHeaders);
            list.Add(draft);
        }

        return list;
    }

    private static List<Draft> ParseDsh(
        string yaml,
        Func<string, string?> env,
        IReadOnlyDictionary<string, string> credentials,
        Dictionary<string, int> skipped)
    {
        var list = new List<Draft>();
        var parsed = YamlLite.Parse(yaml, out var depthLimitHit);
        if (depthLimitHit) Count(skipped, "dsh-yaml-depth-limit");
        if (parsed is not Dictionary<string, object?> root) return list;
        if (Get(root, "llm-pi-ai") is not Dictionary<string, object?> llm) return list;
        if (Get(llm, "providers") is not Dictionary<string, object?> providers) return list;

        foreach (var providerEntry in providers)
        {
            if (providerEntry.Value is not Dictionary<string, object?> provider)
            {
                Count(skipped, "dsh-provider-invalid");
                continue;
            }

            var api = Str(provider, "api");
            if (!string.Equals(api?.Trim(), Protocol, StringComparison.OrdinalIgnoreCase))
            {
                Count(skipped, "dsh-api-not-anthropic-messages");
                continue;
            }

            var normalized = NormalizeBaseUrl(Str(provider, "baseURL"));
            if (normalized.Length == 0)
            {
                Count(skipped, "dsh-invalid-base-url");
                continue;
            }

            var apiKey = Str(provider, "apiKey");
            var apiKeyEnv = Str(provider, "apiKeyEnv");
            if (string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(apiKeyEnv))
            {
                apiKey = credentials.TryGetValue(apiKeyEnv.Trim(), out var fromRefs) ? fromRefs : null;
                if (string.IsNullOrWhiteSpace(apiKey)) apiKey = env(apiKeyEnv.Trim());
            }

            if (Get(provider, "models") is not List<object?> models)
            {
                Count(skipped, "dsh-provider-without-models");
                continue;
            }

            foreach (var item in models)
            {
                if (item is not Dictionary<string, object?> model)
                {
                    Count(skipped, "dsh-model-invalid");
                    continue;
                }

                var modelId = Str(model, "id")?.Trim();
                if (string.IsNullOrWhiteSpace(modelId))
                {
                    Count(skipped, "dsh-model-missing-id");
                    continue;
                }

                var draft = new Draft
                {
                    BaseUrl = normalized,
                    ModelId = modelId,
                    DisplayName = Str(model, "name") ?? modelId,
                    FromDsh = true,
                };
                if (!string.IsNullOrWhiteSpace(apiKey)) draft.ApiKey = apiKey.Trim();
                if (!string.IsNullOrWhiteSpace(apiKeyEnv)) draft.ApiKeyEnv = apiKeyEnv.Trim();
                draft.ContextWindow = PositiveInt(Get(model, "contextWindow"));
                if (Get(model, "reasoningEfforts") is Dictionary<string, object?> efforts)
                {
                    foreach (var kv in efforts)
                    {
                        var value = ScalarString(kv.Value);
                        if (!string.IsNullOrWhiteSpace(value)) draft.ReasoningEfforts[kv.Key] = value;
                    }
                }
                list.Add(draft);
            }
        }

        return list;
    }

    private static Dictionary<string, string> ParseCredentials(string? yaml, Dictionary<string, int> skipped)
    {
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(yaml)) return refs;

        try
        {
            var parsed = YamlLite.Parse(yaml, out var depthLimitHit);
            if (depthLimitHit) Count(skipped, "dsh-credentials-depth-limit");
            if (parsed is not Dictionary<string, object?> root) return refs;
            if (Get(root, "refs") is not Dictionary<string, object?> declared) return refs;
            foreach (var kv in declared)
            {
                var value = kv.Value is Dictionary<string, object?> nested
                    ? ScalarString(Get(nested, "value"))
                    : ScalarString(kv.Value);
                if (!string.IsNullOrWhiteSpace(value)) refs[kv.Key] = value;
            }
        }
        catch (Exception ex)
        {
            Count(skipped, "dsh-credentials-parse-error:" + ex.GetType().Name);
        }
        return refs;
    }

    /// <summary>按 settings.yaml → settings.yaml.imported → 最新 .bak 排列的候选文件。</summary>
    private static IEnumerable<string> DshCandidates(string directory)
    {
        var main = Path.Combine(directory, "settings.yaml");
        if (File.Exists(main)) yield return main;

        var imported = Path.Combine(directory, "settings.yaml.imported");
        if (File.Exists(imported)) yield return imported;

        if (!Directory.Exists(directory)) yield break;
        IEnumerable<string> baks;
        try
        {
            baks = Directory.EnumerateFiles(directory, "settings.yaml.*")
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Select(info => info.FullName)
                .ToList();
        }
        catch (Exception)
        {
            yield break;
        }

        foreach (var path in baks)
        {
            if (string.Equals(path, main, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, imported, StringComparison.OrdinalIgnoreCase))
                continue;
            yield return path;
        }
    }

    private static void ReadHeaders(object? node, Dictionary<string, string> target)
    {
        if (node is not Dictionary<string, object?> headers) return;
        foreach (var kv in headers)
        {
            var value = ScalarString(kv.Value);
            if (!string.IsNullOrWhiteSpace(value)) target[kv.Key] = value;
        }
    }

    /// <summary><c>env_key</c> 可以是字符串或字符串数组；取第一个在环境里非空的变量。</summary>
    private static (string? Name, string? Value) ReadEnvKey(object? node, Func<string, string?> env)
    {
        var names = new List<string>();
        if (node is string single)
        {
            names.Add(single);
        }
        else if (node is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is string name) names.Add(name);
            }
        }

        foreach (var name in names)
        {
            var trimmed = name.Trim();
            if (trimmed.Length == 0) continue;
            var value = env(trimmed);
            if (!string.IsNullOrWhiteSpace(value)) return (trimmed, value);
        }

        return names.Count > 0 ? (names[0].Trim(), null) : (null, null);
    }

    internal static string NormalizeBaseUrl(string? raw)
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

    private static string DefaultGrokConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "config.toml");

    private static string DefaultDshDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");

    private static string DefaultCredentialsPath => Path.Combine(DefaultDshDir, ".credentials.yaml");

    private static string? TryRead(string path, List<string> files)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            files.Add(path);
            return text;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? Str(Dictionary<string, object?> table, string key)
        => table.TryGetValue(key, out var value) ? ScalarString(value) : null;

    /// <summary>安全读取：字典索引器在缺键时会抛 <see cref="KeyNotFoundException"/>，解析路径不能抛。</summary>
    private static object? Get(Dictionary<string, object?> table, string key)
        => table.TryGetValue(key, out var value) ? value : null;

    internal static string? ScalarString(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    private static int? PositiveInt(object? value)
    {
        switch (value)
        {
            case long l when l > 0 && l <= int.MaxValue: return (int)l;
            case double d when d > 0 && d <= int.MaxValue: return (int)d;
            case string s when int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0:
                return parsed;
            default: return null;
        }
    }

    private static void Count(Dictionary<string, int> counts, string reason)
        => Count(counts, reason, 1);

    private static void Count(Dictionary<string, int> counts, string reason, int amount)
        => counts[reason] = counts.TryGetValue(reason, out var n) ? n + amount : amount;

    private static void MergeCounts(Dictionary<string, int> target, Dictionary<string, int> extra)
    {
        foreach (var kv in extra) target[kv.Key] = target.TryGetValue(kv.Key, out var n) ? n + kv.Value : kv.Value;
    }

    /// <summary>合并前的草稿；<see cref="Key"/> 是 <c>baseUrl|modelId</c>，回复后作为目录 key。</summary>
    private sealed class Draft
    {
        public required string BaseUrl { get; init; }
        public required string ModelId { get; init; }
        public required string DisplayName { get; set; }
        public bool FromGrok { get; init; }
        public bool FromDsh { get; set; }
        public string? ApiKey { get; set; }
        public string? ApiKeyEnv { get; set; }
        public int? ContextWindow { get; set; }
        public int? MaxOutputTokens { get; set; }
        public Dictionary<string, string> ReasoningEfforts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ExtraHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Key => IdentityBaseUrl(BaseUrl) + "|" + ModelId;
    }

    /// <summary>
    /// 去重用的端点身份：忽略末尾的 <c>/v1</c>。Grok 配置把 prefix 写进 <c>base_url</c>
    /// （<c>...:17889/v1</c>），dsh 的 <c>baseURL</c> 不写（<c>...:17889</c>），两者是同一个端点。
    /// 展示 / 请求用的 <see cref="Draft.BaseUrl"/> 仍保留原路径，客户端再决定是否补 <c>/v1</c>。
    /// </summary>
    private static string IdentityBaseUrl(string normalized)
    {
        var identity = normalized;
        while (identity.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            identity = identity[..^3];
        return identity;
    }
}

/// <summary>
/// 只覆盖 Grok <c>config.toml</c> 用到的 TOML 子集：
/// 表头（含 <c>[model.&lt;key&gt;.extra_headers]</c>）、字符串 / 数字 / 布尔、数组、inline table、注释。
/// 不支持日期、多行字符串与 <c>[[数组表]]</c>；解析失败的分支静默跳过，不抛异常。
/// </summary>
internal static class TomlLite
{
    public static Dictionary<string, object?> Parse(string text) => Parse(text, out _);

    /// <summary><paramref name="unterminatedValues"/> 统计「续行到下一个表头仍未闭合」的值个数。</summary>
    public static Dictionary<string, object?> Parse(string text, out int unterminatedValues)
    {
        unterminatedValues = 0;
        var root = new Dictionary<string, object?>(StringComparer.Ordinal);
        var current = root;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var index = 0;

        while (index < lines.Length)
        {
            var line = StripComment(lines[index]).Trim();
            index++;
            if (line.Length == 0) continue;
            if (line.StartsWith("[[", StringComparison.Ordinal)) continue;

            if (line[0] == '[')
            {
                var close = line.IndexOf(']');
                if (close <= 1) continue;
                current = EnsureTable(root, SplitPath(line[1..close]));
                continue;
            }

            var equals = FindSeparator(line, '=');
            if (equals <= 0) continue;
            var path = SplitPath(line[..equals]);
            if (path.Count == 0) continue;

            var valueText = line[(equals + 1)..].Trim();
            while (!IsValueComplete(valueText) && index < lines.Length)
            {
                // 多行数组 / inline table 续行；遇到下一个表头说明值没写完，停止并让调用方计诊断。
                var next = StripComment(lines[index]).TrimStart();
                if (next.StartsWith("[", StringComparison.Ordinal))
                {
                    unterminatedValues++;
                    break;
                }
                valueText += "\n" + StripComment(lines[index]);
                index++;
            }
            if (!IsValueComplete(valueText)) continue;
            Assign(current, path, ParseValue(valueText));
        }

        return root;
    }

    private static Dictionary<string, object?> EnsureTable(Dictionary<string, object?> root, List<string> path)
    {
        var current = root;
        foreach (var segment in path)
        {
            if (!current.TryGetValue(segment, out var existing) || existing is not Dictionary<string, object?> next)
            {
                next = new Dictionary<string, object?>(StringComparer.Ordinal);
                current[segment] = next;
            }
            current = next;
        }
        return current;
    }

    private static void Assign(Dictionary<string, object?> table, List<string> path, object? value)
    {
        var target = EnsureTable(table, path[..^1]);
        target[path[^1]] = value;
    }

    private static List<string> SplitPath(string text)
    {
        var parts = new List<string>();
        var start = 0;
        var quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == '.')
            {
                parts.Add(Unquote(text[start..i]));
                start = i + 1;
            }
        }
        parts.Add(Unquote(text[start..]));
        return parts.Where(p => p.Length > 0).ToList();
    }

    private static string Unquote(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length >= 2)
        {
            if (trimmed[0] == '"' && trimmed[^1] == '"') return Unescape(trimmed[1..^1]);
            if (trimmed[0] == '\'' && trimmed[^1] == '\'') return trimmed[1..^1];
        }
        return trimmed;
    }

    private static object? ParseValue(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        switch (trimmed[0])
        {
            case '"':
            case '\'':
                return Unquote(trimmed);
            case '[':
                return ParseArray(trimmed);
            case '{':
                return ParseInlineTable(trimmed);
        }
        if (trimmed == "true") return true;
        if (trimmed == "false") return false;
        var numeric = trimmed.Replace("_", "", StringComparison.Ordinal);
        if (long.TryParse(numeric, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) return integer;
        if (double.TryParse(numeric, NumberStyles.Float, CultureInfo.InvariantCulture, out var real)) return real;
        return trimmed;
    }

    private static List<object?> ParseArray(string text)
    {
        var list = new List<object?>();
        foreach (var part in SplitTopLevel(text, '[', ']'))
        {
            if (part.Trim().Length == 0) continue;
            list.Add(ParseValue(part));
        }
        return list;
    }

    private static Dictionary<string, object?> ParseInlineTable(string text)
    {
        var table = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var part in SplitTopLevel(text, '{', '}'))
        {
            var equals = FindSeparator(part, '=');
            if (equals <= 0) continue;
            var path = SplitPath(part[..equals]);
            if (path.Count > 0) Assign(table, path, ParseValue(part[(equals + 1)..]));
        }
        return table;
    }

    /// <summary>去掉外层括号后按顶层逗号切分（字符串与嵌套括号里的逗号不算）。</summary>
    private static List<string> SplitTopLevel(string text, char open, char close)
    {
        var start = text.IndexOf(open);
        var end = text.LastIndexOf(close);
        var parts = new List<string>();
        if (start < 0 || end <= start) return parts;

        var inner = text[(start + 1)..end];
        var depth = 0;
        var quote = '\0';
        var escaped = false;
        var segmentStart = 0;
        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"') { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c is '[' or '{') { depth++; continue; }
            if (c is ']' or '}') { depth--; continue; }
            if (c == ',' && depth == 0)
            {
                parts.Add(inner[segmentStart..i]);
                segmentStart = i + 1;
            }
        }
        parts.Add(inner[segmentStart..]);
        return parts;
    }

    private static int FindSeparator(string text, char separator)
    {
        var quote = '\0';
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"') { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == separator) return i;
        }
        return -1;
    }

    private static bool IsValueComplete(string text)
    {
        var depth = 0;
        var quote = '\0';
        var escaped = false;
        foreach (var c in text)
        {
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"') { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth--;
        }
        return quote == '\0' && depth <= 0;
    }

    private static string StripComment(string text)
    {
        var quote = '\0';
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"') { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == '#') return text[..i];
        }
        return text;
    }

    private static string Unescape(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal)) return text;
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '\\' || i + 1 >= text.Length)
            {
                builder.Append(c);
                continue;
            }
            i++;
            builder.Append(text[i] switch
            {
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'b' => '\b',
                'f' => '\f',
                'e' => '\u001b',
                '"' => '"',
                '\\' => '\\',
                _ => text[i],
            });
        }
        return builder.ToString();
    }
}

/// <summary>
/// 只覆盖 dsh <c>settings.yaml</c> / <c>.credentials.yaml</c> 用到的 YAML 子集：
/// 缩进映射、<c>- </c> 列表、单 / 双引号标量与标量数字 / 布尔、注释。
/// 没有 flow collection（<c>{}</c> / <c>[]</c>）与块标量；解析失败降级为 null，不抛异常。
/// </summary>
internal static class YamlLite
{
    private const int MaxDepth = 64;

    private readonly record struct Entry(int Indent, string Text);

    private sealed class ParseState
    {
        public bool DepthLimitHit;
    }

    public static object? Parse(string text) => Parse(text, out _);

    /// <summary><paramref name="depthLimitHit"/> 为真时说明嵌套超过 64 层，已返回截断后的部分结果。</summary>
    public static object? Parse(string text, out bool depthLimitHit)
    {
        var lines = ReadEntries(text);
        depthLimitHit = false;
        if (lines.Count == 0) return null;
        var index = 0;
        var state = new ParseState();
        var result = ParseBlock(lines, ref index, lines[0].Indent, state, 0);
        depthLimitHit = state.DepthLimitHit;
        return result;
    }

    private static List<Entry> ReadEntries(string text)
    {
        var result = new List<Entry>();
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var stripped = StripComment(raw);
            if (stripped.Trim().Length == 0) continue;
            var indent = 0;
            while (indent < stripped.Length && (stripped[indent] == ' ' || stripped[indent] == '\t')) indent++;
            result.Add(new Entry(indent, stripped[indent..].TrimEnd()));
        }
        return result;
    }

    private static object? ParseBlock(List<Entry> lines, ref int index, int indent, ParseState state, int depth)
    {
        if (depth >= MaxDepth)
        {
            state.DepthLimitHit = true;
            return null;
        }
        if (index >= lines.Count || lines[index].Indent < indent) return null;
        var actualIndent = lines[index].Indent;
        if (IsSequence(lines[index].Text)) return ParseSequence(lines, ref index, actualIndent, state, depth);
        return ParseMapping(lines, ref index, actualIndent, state, depth);
    }

    private static Dictionary<string, object?> ParseMapping(
        List<Entry> lines, ref int index, int indent, ParseState state, int depth)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (index < lines.Count && lines[index].Indent == indent && !IsSequence(lines[index].Text))
            ParseEntry(lines, ref index, map, state, depth);
        return map;
    }

    private static void ParseEntry(
        List<Entry> lines, ref int index, Dictionary<string, object?> map, ParseState state, int depth)
    {
        var entry = lines[index];
        var (key, rest) = SplitKeyValue(entry.Text);
        index++;
        if (key.Length == 0) return;
        if (rest.Length > 0)
        {
            map[key] = ParseScalar(rest);
            return;
        }
        map[key] = index < lines.Count && lines[index].Indent > entry.Indent
            ? ParseBlock(lines, ref index, lines[index].Indent, state, depth + 1)
            : null;
    }

    private static List<object?> ParseSequence(
        List<Entry> lines, ref int index, int indent, ParseState state, int depth)
    {
        var list = new List<object?>();
        while (index < lines.Count && lines[index].Indent == indent && IsSequence(lines[index].Text))
        {
            var entry = lines[index];
            var rest = entry.Text.Length > 1 ? entry.Text[1..].Trim() : "";
            index++;
            if (rest.Length == 0)
            {
                list.Add(index < lines.Count && lines[index].Indent > entry.Indent
                    ? ParseBlock(lines, ref index, lines[index].Indent, state, depth + 1)
                    : null);
                continue;
            }

            var (key, value) = SplitKeyValue(rest);
            if (key.Length == 0)
            {
                list.Add(ParseScalar(rest));
                continue;
            }

            var item = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (value.Length > 0)
            {
                item[key] = ParseScalar(value);
            }
            else if (index < lines.Count && lines[index].Indent > entry.Indent + 1)
            {
                item[key] = ParseBlock(lines, ref index, lines[index].Indent, state, depth + 1);
            }
            else
            {
                item[key] = null;
            }

            // 同一列表项的后续键（比 "- " 更深，且还没到下一个 "- "）。
            while (index < lines.Count && lines[index].Indent > entry.Indent && !IsSequence(lines[index].Text))
                ParseEntry(lines, ref index, item, state, depth + 1);

            list.Add(item);
        }
        return list;
    }

    private static bool IsSequence(string text)
        => text == "-" || text.StartsWith("- ", StringComparison.Ordinal);

    private static (string Key, string Value) SplitKeyValue(string text)
    {
        var quote = '\0';
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"') { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c != ':') continue;
            if (i + 1 < text.Length && text[i + 1] != ' ' && text[i + 1] != '\t') continue;
            return (Unquote(text[..i]), text[(i + 1)..].Trim());
        }
        return ("", text);
    }

    private static object? ParseScalar(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
            return trimmed[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            return Unescape(trimmed[1..^1]);
        if (trimmed is "null" or "Null" or "NULL" or "~") return null;
        if (trimmed is "true" or "True" or "TRUE") return true;
        if (trimmed is "false" or "False" or "FALSE") return false;
        var numeric = trimmed.Replace("_", "", StringComparison.Ordinal);
        if (long.TryParse(numeric, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) return integer;
        if (double.TryParse(numeric, NumberStyles.Float, CultureInfo.InvariantCulture, out var real)) return real;
        if (trimmed == "{}") return new Dictionary<string, object?>(StringComparer.Ordinal);
        if (trimmed == "[]") return new List<object?>();
        return trimmed;
    }

    private static string Unquote(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length >= 2)
        {
            if (trimmed[0] == '\'' && trimmed[^1] == '\'') return trimmed[1..^1].Replace("''", "'", StringComparison.Ordinal);
            if (trimmed[0] == '"' && trimmed[^1] == '"') return Unescape(trimmed[1..^1]);
        }
        return trimmed;
    }

    private static string Unescape(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal)) return text;
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '\\' || i + 1 >= text.Length)
            {
                builder.Append(c);
                continue;
            }
            i++;
            builder.Append(text[i] switch
            {
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                '"' => '"',
                '\\' => '\\',
                _ => text[i],
            });
        }
        return builder.ToString();
    }

    /// <summary>去掉行内注释；引号内的 <c>#</c> 不算注释。</summary>
    private static string StripComment(string text)
    {
        var quote = '\0';
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"') { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == '#' && (i == 0 || char.IsWhiteSpace(text[i - 1]))) return text[..i];
        }
        return text;
    }
}
