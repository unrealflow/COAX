using System.Text.RegularExpressions;

namespace ChatACP.WorkerServer.Core.Acp;

/// <summary>
/// sanitizeEnv 移植（src/acp-module/acp/client.ts:642-696）：
/// 构造一个接近「用户手开终端」的最小环境——白名单继承宿主 env，剥离
/// VSCODE_* / ELECTRON_* / NODE_DEBUG 等 ext host 噪声；代理变量仅在显式
/// 设置时透传；一条代理变量都不剩时，从系统（Windows 注册表）探测代理注入。
/// </summary>
public static class EnvSanitize
{
    /// <summary>精确白名单（client.ts allow 集合逐键对齐）。</summary>
    public static readonly string[] AllowExact =
    [
        // PATH-like
        "PATH", "Path", "PATHEXT",
        // User identity / home
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "HOME", "USERNAME", "USER",
        // Temp
        "TEMP", "TMP", "TMPDIR",
        // Windows system dirs
        "SYSTEMROOT", "SystemRoot", "WINDIR", "COMSPEC", "ComSpec",
        "APPDATA", "LOCALAPPDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMDATA",
        // Locale / encoding
        "LANG", "LC_ALL", "LC_CTYPE", "TZ",
        // Color / TTY
        "TERM", "COLORTERM", "FORCE_COLOR", "NO_COLOR",
        // npm / node config that some tools genuinely need
        "NPM_CONFIG_USERCONFIG", "NPM_CONFIG_PREFIX", "NODE_PATH",
    ];

    /// <summary>Agent auth / vendor 键前缀（大写比较）。</summary>
    public static readonly string[] AllowPrefixes =
    [
        "ACP_", "MYFLICKER_", "NEOVATE_", "WANQING_", "XAI_",
        "GROK_", "OPENAI_", "ANTHROPIC_", "REASONIX_",
    ];

    private static readonly Regex ProxyExactRegex =
        new(@"^(HTTP_PROXY|HTTPS_PROXY|NO_PROXY|ALL_PROXY|http_proxy|https_proxy|no_proxy)$",
            RegexOptions.Compiled);

    /// <summary>
    /// 系统代理探测委托（可注入 mock）。默认实现：Windows 注册表
    /// Internet Settings（30s 缓存）；探测不出返回空字典。
    /// </summary>
    public static Func<IDictionary<string, string>> SystemProxyProvider { get; set; } =
        DetectSystemProxyEnvCached;

    // ───────────────────────────── sanitize ─────────────────────────────

    /// <summary>白名单过滤 + 系统代理兜底（client.ts sanitizeEnv 语义）。</summary>
    public static Dictionary<string, string> Sanitize(IEnumerable<KeyValuePair<string, string?>> env)
    {
        var allow = new HashSet<string>(AllowExact, StringComparer.Ordinal);
        var outEnv = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (key, value) in env)
        {
            if (value is null) continue;
            if (allow.Contains(key)) { outEnv[key] = value; continue; }
            var upper = key.ToUpperInvariant();
            if (AllowPrefixes.Any(upper.StartsWith)) { outEnv[key] = value; continue; }
            if (ProxyExactRegex.IsMatch(key)) { outEnv[key] = value; continue; }
        }

        // If no proxy vars survived sanitization, inject the system proxy from
        // the Windows registry so the agent child can reach the internet.
        var hasProxy =
            outEnv.ContainsKey("HTTP_PROXY") || outEnv.ContainsKey("HTTPS_PROXY") ||
            outEnv.ContainsKey("http_proxy") || outEnv.ContainsKey("https_proxy");
        if (!hasProxy)
        {
            try
            {
                foreach (var (k, v) in SystemProxyProvider())
                {
                    if (!string.IsNullOrEmpty(v) && !outEnv.ContainsKey(k)) outEnv[k] = v;
                }
            }
            catch
            {
                // 探测失败不影响 spawn（fail-open：代理只是兜底）。
            }
        }

        return outEnv;
    }

    /// <summary>便捷入口：当前进程 env → sanitize。</summary>
    public static Dictionary<string, string> SanitizeProcessEnv() =>
        Sanitize(CollectProcessEnv());

    public static List<KeyValuePair<string, string?>> CollectProcessEnv()
    {
        var list = new List<KeyValuePair<string, string?>>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables(EnvironmentVariableTarget.Process))
        {
            list.Add(new KeyValuePair<string, string?>(
                (string)entry.Key, entry.Value as string));
        }
        return list;
    }

    /// <summary>
    /// 拉起 Grok 时强制使用所在机器的系统代理：检测到系统代理启用就把 HTTP(S)_PROXY/NO_PROXY 写入环境；
    /// 系统代理未启用时保留调用方已有 env（不主动清掉显式代理）。本地与远端启动路径共用同一口径。
    /// </summary>
    public static void ApplyMachineSystemProxy(IDictionary<string, string> env)
    {
        var detected = DetectSystemProxyEnvCached();
        if (detected.Count == 0) return;
        foreach (var (k, v) in detected)
        {
            if (!string.IsNullOrEmpty(v)) env[k] = v;
        }
    }

    // ─────────────────────── system proxy detection ───────────────────────

    private const int CacheTtlMs = 30_000;
    private static readonly object CacheLock = new();
    private static IDictionary<string, string>? _cached;
    private static long _cacheExpiresAt;

    /// <summary>清空系统代理缓存（测试用）。</summary>
    public static void ClearSystemProxyCache()
    {
        lock (CacheLock) { _cached = null; _cacheExpiresAt = 0; }
    }

    public static IDictionary<string, string> DetectSystemProxyEnvCached()
    {
        lock (CacheLock)
        {
            var now = Environment.TickCount64;
            if (_cached is not null && now < _cacheExpiresAt) return _cached;
            var detected = DetectSystemProxyEnv();
            _cached = detected;
            _cacheExpiresAt = now + CacheTtlMs;
            return detected;
        }
    }

    /// <summary>
    /// 探测 OS 级代理（Windows 注册表；与 src/shared/systemProxy.ts 对齐），
    /// 返回 HTTP(S)_PROXY / NO_PROXY 大小写成对的 env 键值。
    /// </summary>
    public static IDictionary<string, string> DetectSystemProxyEnv()
    {
        if (!OperatingSystem.IsWindows()) return new Dictionary<string, string>();

        var raw = RegQueryInternetSettings();
        if (string.IsNullOrEmpty(raw)) return new Dictionary<string, string>();

        var enabled = ParseRegValue(raw, "ProxyEnable");
        var server = ParseRegValue(raw, "ProxyServer");
        var proxyOverride = ParseRegValue(raw, "ProxyOverride");
        if (enabled != "0x1" || string.IsNullOrWhiteSpace(server)) return new Dictionary<string, string>();

        string? httpProxy = null, httpsProxy = null;
        var trimmed = server.Trim();
        if (!trimmed.Contains('='))
        {
            // Simple form: "host:port" → same for http and https.
            var url = NormalizeUrl(trimmed);
            if (url is null) return new Dictionary<string, string>();
            httpProxy = url;
            httpsProxy = url;
        }
        else
        {
            // Protocol-specific form: "http=host:port;https=host:port;ftp=..."
            var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var segment in trimmed.Split(';'))
            {
                var eq = segment.IndexOf('=');
                if (eq <= 0) continue;
                var key = segment[..eq].Trim();
                var val = segment[(eq + 1)..].Trim();
                entries[key] = val;
            }
            var shared = NormalizeUrl(entries.TryGetValue("proxy", out var p) ? p :
                                      entries.TryGetValue("all", out var a) ? a : null);
            httpProxy = NormalizeUrl(entries.TryGetValue("http", out var h) ? h : null) ?? shared;
            httpsProxy = NormalizeUrl(entries.TryGetValue("https", out var s) ? s : null) ?? shared ?? httpProxy;
        }

        if (httpProxy is null && httpsProxy is null) return new Dictionary<string, string>();

        var noProxy = NormalizeNoProxy(proxyOverride);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (httpProxy is not null) { result["HTTP_PROXY"] = httpProxy; result["http_proxy"] = httpProxy; }
        if (httpsProxy is not null) { result["HTTPS_PROXY"] = httpsProxy; result["https_proxy"] = httpsProxy; }
        if (noProxy is not null) { result["NO_PROXY"] = noProxy; result["no_proxy"] = noProxy; }
        return result;
    }

    /// <summary>`reg query HKCU\...\Internet Settings`（与 TS execQuiet 同语义；失败返回 null）。</summary>
    /// <remarks>可 override 以便单测注入注册表输出。</remarks>
    public static Func<string?> RegQueryInternetSettingsImpl { get; set; } = DefaultRegQuery;

    private static string? DefaultRegQuery()
    {
        try
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "reg",
                Arguments = "query \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 ? stdout.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? RegQueryInternetSettings() => RegQueryInternetSettingsImpl();

    internal static string? ParseRegValue(string output, string name)
    {
        // 匹配 "  ProxyEnable    REG_DWORD    0x1" 形态（大小写不敏感行首）。
        var m = Regex.Match(output,
            $@"^\s*{Regex.Escape(name)}\s+REG_\w+\s+(.+)$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    private static readonly Regex UrlSchemeRegex = new(@"^[a-zA-Z][a-zA-Z\d+.\-]*://", RegexOptions.Compiled);

    internal static string? NormalizeUrl(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        try
        {
            var candidate = UrlSchemeRegex.IsMatch(trimmed) ? trimmed : $"http://{trimmed}";
            return new Uri(candidate).ToString();
        }
        catch
        {
            return null;
        }
    }

    internal static string? NormalizeNoProxy(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        var values = new List<string>();
        foreach (var item in trimmed.Split(';', ','))
        {
            var entry = item.Trim();
            if (entry.Length == 0) continue;
            if (entry.Equals("<local>", StringComparison.OrdinalIgnoreCase))
            {
                values.Add("localhost");
                values.Add("127.0.0.1");
                values.Add("::1");
                continue;
            }
            values.Add(entry);
        }
        return values.Count > 0 ? string.Join(",", values) : null;
    }
}
