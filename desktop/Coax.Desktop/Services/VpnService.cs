using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services;

/// <summary>VPN 状态快照（面板与状态栏共用；不适用字段为 null）。</summary>
public sealed record VpnStatus(bool Enabled, bool Running, int? Pid, string? MixedPort, string? ExternalController,
    string? Mode, string? Error, string? SubscriptionUpdatedAt);

/// <summary>可切换的代理组（Selector / URLTest / Fallback / LoadBalance / Relay）。</summary>
public sealed record VpnProxyGroup(string Name, string Type, string Now, IReadOnlyList<string> All);

/// <summary>
/// VPN 管理器：配置读取（<c>~/.chatacp/agents.json</c> 的 vpn 块）+ mihomo 进程生命周期 +
/// 订阅/核心下载 + 状态栏文本。
///
/// 数据目录与 ChatACP 扩展同一份 <c>~/.chatacp/vpn/</c>，实测布局（本机 assets）：
/// <c>config.yaml</c>（运行时配置，ChatACP 生成，含订阅节点与 dns/rules）、
/// <c>subscription.yaml</c>（订阅正文原样）、<c>bin/mihomo.exe</c>（内核）、
/// <c>runtime.json</c>（pid / corePath / mixedPort / externalController）。
/// 因此内核优先取 <c>bin/mihomo.exe</c>，其次兼容 <c>core/mihomo.exe</c>。
///
/// 全部网络与进程操作 fail-soft：失败只落 <see cref="VpnStatus.Error"/> 与日志，不向调用方抛异常。
/// </summary>
public sealed class VpnService : IAsyncDisposable
{
    private const int MaxLogLines = 200;

    /// <summary>mihomo 内核约 47MB：小于 1MB 一律视为下载失败（错误页/被拦截）。</summary>
    private const long MinCoreBytes = 1024L * 1024;

    /// <summary>config.yaml 首行标记：用来区分「我们自己生成的」与 ChatACP 的运行时配置。</summary>
    private const string ConfigMarker = "Coax VPN runtime";

    private const string ConfigHeader =
        "# Coax VPN runtime — managed; do not set system proxy / TUN(nodes come from the subscription; runtime keys are overridden by the vpn block in agents.json)";

    private static readonly string[] SelectorTypes = ["Selector", "URLTest", "Fallback", "LoadBalance", "Relay"];

    private readonly string _cwd;
    private readonly string _dataDir;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly List<string> _lines = [];

    private Process? _proc;
    private Timer? _timer;
    private int _timerHours = -1;
    private string? _currentNode;
    private VpnStatus _status;
    private bool _disposed;

    /// <param name="cwd">进程工作目录（无 mihomo 数据目录时回退到它）。</param>
    /// <param name="log">状态日志回调（面板与宿主共用）。</param>
    /// <param name="dataDir">数据目录覆盖（默认 <c>~/.chatacp/vpn</c>；测试/多实例时用）。</param>
    private static VpnService? _shared;
    private static readonly object SharedGate = new();

    /// <summary>
    /// 进程级单例（§5.7.5.7）：VPN 是全局代理，配置与 mihomo 数据目录都在 <c>~/.chatacp</c>，
    /// 每个工作区各起一份会抢同一个 mixed-port。会话 / 终端仍按工作区各一份，VPN 不复制。
    /// </summary>
    public static VpnService Shared(string cwd, Action<string>? log = null)
    {
        lock (SharedGate)
        {
            return _shared ??= new VpnService(cwd, log);
        }
    }
    public VpnService(string cwd, Action<string>? log = null, string? dataDir = null)
    {
        _cwd = cwd ?? "";
        _log = log;
        _dataDir = string.IsNullOrWhiteSpace(dataDir) ? Path.Combine(HomeDir, ".chatacp", "vpn") : dataDir!;
        var cfg = ReadConfig();
        _status = Build(cfg, false, null, cfg.Mode, null);
        AppendLog($"Data directory {_dataDir} (enabled={cfg.Enabled} autoStart={cfg.AutoStart} " +
                  $"mixed-port={cfg.MixedPort} core={(ResolveCore() ?? "missing")})");
    }

    /// <summary>
    /// 首帧后再做联网相关的启动（§2-2）：周期刷新定时器与 autoStart 都不参与窗口出现前的关键路径。
    /// 用户在此之前手动点 VPN 面板的启动仍走 <see cref="StartAsync"/>。
    /// </summary>
    public void StartDeferred()
    {
        try
        {
            var cfg = ReadConfig();
            EnsureTimer(cfg);
            // 首次快照后按 autoStart 拉起：enabled 为假或核心缺失时只记日志，不联网。
            _ = AutoStartAsync(cfg);
        }
        catch (Exception ex)
        {
            _log?.Invoke("VPN delayed start failed: " + ex.Message);
        }
    }

    /// <summary>状态栏一行文本。</summary>
    public string StatusText
    {
        get
        {
            var error = _status.Error;
            if (_status.Running)
            {
                var text = $"VPN running mixed={_status.MixedPort ?? "?"} node={_currentNode ?? "?"}";
                return error is null ? text : $"{text} · {error}";
            }
            if (!_status.Enabled) return error is null ? "VPN disabled" : $"VPN disabled · {error}";
            return error is null ? "VPN enabled (not running)" : $"VPN not running · {error}";
        }
    }

    public bool Enabled => _status.Enabled;

    public bool Running => _status.Running;

    public string? MixedPort => _status.MixedPort;

    public string? ExternalController => _status.ExternalController;

    /// <summary>当前状态快照（与 <see cref="RefreshAsync"/> 返回值同源，面板只读展示用）。</summary>
    public VpnStatus Status => _status;

    /// <summary>最近状态变化（含 mihomo stdout），最新在末尾；窗口 <see cref="MaxLogLines"/> 行。</summary>
    public IReadOnlyList<string> Log
    {
        get { lock (_gate) return _lines.ToArray(); }
    }

    /// <summary>状态变化通知（进程退出、订阅更新、节点切换等）；订阅方需自行切回 UI 线程。</summary>
    public event Action? Changed;

    // ───────────────────────────── 配置与路径 ─────────────────────────────

    private static string HomeDir
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) home = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
            if (string.IsNullOrEmpty(home)) home = Environment.CurrentDirectory;
            return home;
        }
    }

    private string ConfigPath => Path.Combine(_dataDir, "config.yaml");

    /// <summary>内核：ChatACP 实际装在 bin/（runtime.json 的 corePath 也是这里）。</summary>
    private string BinCorePath => Path.Combine(_dataDir, "bin", "mihomo.exe");

    private string BinCoreAltPath => Path.Combine(_dataDir, "bin", "mihomo-windows-amd64.exe");

    private string KindCorePath => Path.Combine(_dataDir, "core", "mihomo.exe");

    /// <summary>已存在的内核；都没有则返回 null。</summary>
    private string? ResolveCore()
    {
        foreach (var path in new[] { BinCorePath, BinCoreAltPath, KindCorePath })
        {
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>下载落点：已有内核就地覆盖，否则用 core/mihomo.exe。</summary>
    private string CoreWritePath() => ResolveCore() ?? KindCorePath;

    private string SubsDir => Path.Combine(_dataDir, "subscriptions");

    /// <summary>订阅正文原样（ChatACP 用的就是这个文件名）。</summary>
    private string RawSubPath => Path.Combine(_dataDir, "subscription.yaml");

    private string LatestSubPath => Path.Combine(SubsDir, "latest.yaml");

    /// <summary>vpn 块只读视图；每次现读盘，面板改完配置无需重启。</summary>
    internal sealed record VpnConfig(bool Enabled, string? SubscriptionUrl, int MixedPort, string ExternalController,
        bool AutoStart, int RefreshIntervalHours, string Mode, string Secret,
        IReadOnlyList<string> CoreAllowedHosts, string? CoreSha256);

    internal static VpnConfig ReadConfigForTest() => ReadConfig();

    private static VpnConfig ReadConfig()
    {
        try
        {
            var c = SharedConfig.AgentsReadOnly;
            var port = c.GetInt("vpn", "mixedPort") ?? 7890;
            var hours = c.GetInt("vpn", "refreshIntervalHours") ?? 0;
            var controller = (c.GetString("vpn", "externalController") ?? "").Trim();
            var mode = (c.GetString("vpn", "mode") ?? "rule").Trim().ToLowerInvariant();
            var allowedHosts = c.GetStrings("vpn", "coreAllowedHosts");
            if (allowedHosts.Length == 0)
            {
                var joined = c.GetString("vpn", "coreAllowedHosts") ?? "";
                allowedHosts = joined.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                    .Select(h => h.Trim()).Where(h => h.Length > 0).ToArray();
            }
            var sha = (c.GetString("vpn", "coreSha256") ?? "").Trim();
            return new VpnConfig(
                Enabled: c.GetBool("vpn", "enabled") ?? false,
                SubscriptionUrl: c.GetString("vpn", "subscriptionUrl"),
                MixedPort: port is > 0 and < 65536 ? port : 7890,
                ExternalController: controller.Length > 0 ? controller : "127.0.0.1:9090",
                AutoStart: c.GetBool("vpn", "autoStart") ?? false,
                RefreshIntervalHours: hours > 0 ? hours : 0,
                Mode: mode is "rule" or "global" or "direct" ? mode : "rule",
                Secret: (c.GetString("vpn", "secret") ?? "").Trim(),
                CoreAllowedHosts: allowedHosts,
                CoreSha256: sha.Length > 0 ? sha : null);
        }
        catch
        {
            // 配置不可读时按「未启用 + 默认端口」走，面板仍可用
            return new VpnConfig(false, null, 7890, "127.0.0.1:9090", false, 0, "rule", "", [], null);
        }
    }

    private MihomoApi NewApi(VpnConfig cfg) => new(cfg.ExternalController, cfg.Secret, AppendLog);

    // ───────────────────────────── 对外操作 ─────────────────────────────

    /// <summary>重读配置 + 探测控制器可达性 + 刷新进程状态；不启动任何进程。</summary>
    public async Task<VpnStatus> RefreshAsync(CancellationToken ct = default)
    {
        var cfg = ReadConfig();
        EnsureTimer(cfg);

        var proc = _proc;
        var running = proc is { HasExited: false };
        var pid = TryPid(proc);
        var mode = cfg.Mode;
        string? error = null;

        var api = NewApi(cfg);
        var version = await api.GetVersionAsync(ct).ConfigureAwait(false);
        if (version is not null)
        {
            var configs = await api.GetConfigsAsync(ct).ConfigureAwait(false);
            var reported = Str(configs, "mode");
            if (!string.IsNullOrEmpty(reported)) mode = reported;
            await FetchGroupsAsync(api, ct).ConfigureAwait(false);
            // 控制器可达即视为运行中：也可能是 ChatACP / clash-verge 拉起的同一实例
            running = true;
        }
        else if (proc is { HasExited: true })
        {
            error = $"core-exited({SafeExitCode(proc)})";
        }

        SetStatus(Build(cfg, running, pid, mode, error));
        return _status;
    }

    /// <summary>
    /// 起 mihomo 进程（缺核心时返回 <c>Error=need-core</c>，不自动联网下载）。
    /// 不按 <c>enabled</c> 拦截：启动是用户的显式动作，enabled 只表达「是否随宿主自动拉起」。
    /// </summary>
    public async Task<VpnStatus> StartAsync(CancellationToken ct = default)
    {
        var cfg = ReadConfig();
        EnsureTimer(cfg);

        if (_proc is { HasExited: false })
        {
            SetStatus(Build(cfg, true, TryPid(_proc), _status.Mode, null));
            return _status;
        }
        _proc?.Dispose();
        _proc = null;

        var core = ResolveCore();
        if (core is null)
        {
            AppendLog($"Missing the mihomo core ({BinCorePath} / {KindCorePath}); download it from the panel");
            SetStatus(Build(cfg, false, null, _status.Mode, "need-core"));
            return _status;
        }

        try
        {
            Directory.CreateDirectory(_dataDir);
            // mihomo 需要 -f 指向的配置已存在；缺失时用已有订阅正文生成一份运行时配置
            if (!File.Exists(ConfigPath)) WriteInitialConfig(cfg);

            // -d 数据目录（订阅/缓存/规则集都落这里）。-f 必须是绝对路径：mihomo 对相对 -f
            // 是按进程 CWD 解析的（实测会跑到宿主工作目录去新建一份空白 config.yaml）
            var psi = BuildStartInfo(core, _dataDir, ConfigPath,
                Directory.Exists(_dataDir) ? _dataDir : _cwd);
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppendLog($"mihomo {e.Data}"); };
            proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppendLog($"mihomo! {e.Data}"); };
            proc.Exited += (_, _) => OnProcessExited();
            if (!proc.Start())
            {
                AppendLog("mihomo failed to start");
                proc.Dispose();
                SetStatus(Build(cfg, false, null, _status.Mode, "core-start-failed"));
                return _status;
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _proc = proc;
            AppendLog($"已启动 mihomo pid={proc.Id} core={core} mixed-port={cfg.MixedPort} controller={cfg.ExternalController}");

            // 立刻退出说明配置/端口有问题：把退出码如实带回面板，而不是谎报运行中
            await Task.WhenAny(proc.WaitForExitAsync(CancellationToken.None), Task.Delay(900)).ConfigureAwait(false);
            if (proc.HasExited)
            {
                SetStatus(Build(cfg, false, null, _status.Mode, $"core-exited({SafeExitCode(proc)})"));
                return _status;
            }

            var api = NewApi(cfg);
            var version = await api.GetVersionAsync(ct).ConfigureAwait(false);
            if (version is null)
            {
                SetStatus(Build(cfg, true, proc.Id, _status.Mode, "controller-unreachable"));
                return _status;
            }
            await FetchGroupsAsync(api, ct).ConfigureAwait(false);
            SetStatus(Build(cfg, true, proc.Id, _status.Mode, null));
        }
        catch (Exception ex)
        {
            AppendLog($"Start failed: {ex.GetType().Name} {ex.Message}");
            SetStatus(Build(cfg, false, null, _status.Mode, "core-start-failed"));
        }
        return _status;
    }

    /// <summary>Kill 整个进程树（mihomo 可能派生规则集下载等子进程）。</summary>
    public Task StopAsync(CancellationToken ct = default)
    {
        var cfg = ReadConfig();
        var proc = _proc;
        _proc = null;
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to stop the process: {ex.Message}");
            }
            proc.Dispose();
        }
        _currentNode = null;
        AppendLog("mihomo stopped");
        SetStatus(Build(cfg, false, null, _status.Mode, null));
        return Task.CompletedTask;
    }

    /// <summary>
    /// GET <c>subscriptionUrl</c>（UA <c>clash-verge/v1.0</c>，30s 超时）：正文落
    /// <c>subscription.yaml</c> + <c>subscriptions/latest.yaml</c> + 带时间戳副本，再重写
    /// <c>config.yaml</c>。
    ///
    /// config.yaml 口径与 ChatACP 生成的运行时配置同构：正文本身是完整配置（含
    /// proxies/proxy-groups/rules）时以正文为底板，只覆盖运行时键（mixed-port /
    /// external-controller / mode / log-level / allow-lan）并关掉 TUN；正文只有节点表时
    /// 退回内置基线（文件型 proxy-provider 指向 latest.yaml）。
    /// </summary>
    public async Task<VpnStatus> UpdateSubscriptionAsync(CancellationToken ct = default)
    {
        var cfg = ReadConfig();
        EnsureTimer(cfg);

        var url = (cfg.SubscriptionUrl ?? "").Trim();
        if (url.Length == 0)
        {
            AppendLog("subscriptionUrl is not configured");
            SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, "need-subscription"));
            return _status;
        }

        try
        {
            Directory.CreateDirectory(SubsDir);
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "clash-verge/v1.0");
            var body = await client.GetStringAsync(url, ct).ConfigureAwait(false);
            var text = NormalizeSubscription(body);
            if (text.Length < 32 || !text.Contains("proxies", StringComparison.OrdinalIgnoreCase))
            {
                AppendLog($"The subscription has no proxies section ({text.Length} chars); discarded");
                SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, "subscription-invalid"));
                return _status;
            }

            var utf8 = new UTF8Encoding(false);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(RawSubPath, text, utf8, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(SubsDir, stamp + ".yaml"), text, utf8, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(LatestSubPath, text, utf8, ct).ConfigureAwait(false);
            WriteConfig(cfg, text);
            AppendLog($"Subscription updated (~{CountProxies(text)} nodes) → {RawSubPath}, source {Redact(url)}");
            SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, null));
        }
        catch (Exception ex)
        {
            // 异常消息里可能带上完整订阅地址（含 token）：先脱敏再记
            AppendLog($"Subscription update failed: {ex.GetType().Name} {Redact(ex.Message)}");
            SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, "subscription-failed"));
        }
        return _status;
    }

    /// <summary>
    /// 下载内核（临时文件 + 校验 &gt; 1MB + SHA-256 + 移动）；已有内核就地覆盖。
    /// 只接受 https，主机必须在 <c>vpn.coreAllowedHosts</c> 内，且 <c>vpn.coreSha256</c> 必须已配置并与下载内容一致（fail-closed）。
    /// </summary>
    public async Task<VpnStatus> DownloadCoreAsync(string url, CancellationToken ct = default)
    {
        var cfg = ReadConfig();
        EnsureTimer(cfg);

        var target = CoreWritePath();
        var result = await DownloadCoreFileAsync(url, target, cfg.CoreAllowedHosts, cfg.CoreSha256, AppendLog, ct)
            .ConfigureAwait(false);
        if (result.Error is not null)
        {
            SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, result.Error));
            return _status;
        }

        AppendLog($"Core written to {target} ({result.Size / 1024 / 1024} MB)");
        SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, null));
        return _status;
    }

    /// <summary>测试用下载流钩子（跳过真实网络）；生产路径为 null。</summary>
    internal static Func<Uri, CancellationToken, Task<Stream>>? DownloadStreamForTest { get; set; }

    internal sealed record CoreDownloadResult(string? Error, long Size);

    /// <summary>
    /// 内核下载的纯 IO 部分：策略校验 → 流式下载 + SHA-256 → 大小 / 哈希校验 → 落盘。
    /// 失败时清理临时文件，保证目标路径不出现未校验产物。
    /// </summary>
    internal static async Task<CoreDownloadResult> DownloadCoreFileAsync(
        string? url, string targetPath, IReadOnlyList<string> allowedHosts, string? expectedSha256,
        Action<string>? log, CancellationToken ct)
    {
        var link = (url ?? "").Trim();
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            log?.Invoke("The core download URL must be https");
            return new CoreDownloadResult("core-url-invalid", 0);
        }
        if (!IsAllowedCoreHost(uri.Host, allowedHosts))
        {
            log?.Invoke($"Core download host {uri.Host} is not in vpn.coreAllowedHosts; rejected");
            return new CoreDownloadResult("core-host-not-allowed", 0);
        }
        if (!IsValidSha256(expectedSha256, out var expected))
        {
            log?.Invoke("No valid vpn.coreSha256 (64 hex characters); the core download was rejected");
            return new CoreDownloadResult("core-hash-missing", 0);
        }

        var tmp = targetPath + ".download";
        HttpClient? client = null;
        HttpResponseMessage? res = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            Stream src;
            if (DownloadStreamForTest is { } hook)
            {
                src = await hook(uri, ct).ConfigureAwait(false);
            }
            else
            {
                // 内核 47MB 级：这里的超时必须长于 API 的 8s，否则必然半途超时
                client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Coax.Desktop/1.0");
                res = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                res.EnsureSuccessStatusCode();
                src = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            }

            string actual;
            long size;
            await using (src)
            {
                await using var dst = File.Create(tmp);
                actual = await CopyAndHashAsync(src, dst, ct).ConfigureAwait(false);
                size = dst.Length;
            }

            if (size < MinCoreBytes)
            {
                TryDelete(tmp);
                log?.Invoke($"The core file is only {size} bytes; treating it as a failed download");
                return new CoreDownloadResult("core-download-invalid", size);
            }
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(tmp);
                log?.Invoke($"Core SHA-256 mismatch (expected {expected}, got {actual}); the download was deleted");
                return new CoreDownloadResult("core-hash-mismatch", size);
            }

            File.Move(tmp, targetPath, overwrite: true);
            return new CoreDownloadResult(null, size);
        }
        catch (Exception ex)
        {
            TryDelete(tmp);
            // 运行中的 mihomo.exe 被占用时 Move 会失败：提示先停止再更新内核
            log?.Invoke($"Core download failed: {ex.GetType().Name} {ex.Message}");
            return new CoreDownloadResult("core-download-failed", 0);
        }
        finally
        {
            res?.Dispose();
            client?.Dispose();
        }
    }

    internal static bool IsAllowedCoreHost(string? host, IReadOnlyList<string> allowedHosts)
    {
        var h = (host ?? "").Trim();
        if (h.Length == 0 || allowedHosts is null || allowedHosts.Count == 0) return false;
        foreach (var item in allowedHosts)
        {
            var allowed = (item ?? "").Trim();
            if (allowed.Length == 0) continue;
            if (string.Equals(h, allowed, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static bool IsValidSha256(string? value, out string normalized)
    {
        normalized = (value ?? "").Trim().ToLowerInvariant();
        if (normalized.StartsWith("sha256:", StringComparison.Ordinal))
            normalized = normalized["sha256:".Length..].Trim();
        if (normalized.Length != 64) return false;
        foreach (var c in normalized)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    /// <summary>流式复制并同时计算 SHA-256，返回小写十六进制。</summary>
    internal static async Task<string> CopyAndHashAsync(Stream src, Stream dst, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        while (true)
        {
            var n = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            hash.AppendData(buffer, 0, n);
            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    internal static ProcessStartInfo BuildStartInfo(string corePath, string dataDir, string configPath,
        string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = corePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-d");
        psi.ArgumentList.Add(dataDir);
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(configPath);
        return psi;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 临时文件清理失败不影响结论 */ }
    }

    /// <summary>列可切换的代理组；控制器不可达时返回空表（fail-soft）。</summary>
    public async Task<IReadOnlyList<VpnProxyGroup>> GetGroupsAsync(CancellationToken ct = default)
    {
        var cfg = ReadConfig();
        try
        {
            return await FetchGroupsAsync(NewApi(cfg), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppendLog($"Failed to read proxy groups: {ex.GetType().Name} {ex.Message}");
            return [];
        }
    }

    /// <summary>切换某个组的当前节点；成功返回 true。</summary>
    public async Task<bool> SelectAsync(string group, string proxy, CancellationToken ct = default)
    {
        var cfg = ReadConfig();
        if (string.IsNullOrWhiteSpace(group) || string.IsNullOrWhiteSpace(proxy)) return false;
        try
        {
            var api = NewApi(cfg);
            var ok = await api.SelectProxyAsync(group, proxy, ct).ConfigureAwait(false);
            AppendLog(ok ? $"Switched {group} → {proxy}" : $"Switch failed {group} → {proxy}");
            if (!ok)
            {
                SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, "select-failed"));
                return false;
            }
            _currentNode = proxy;
            await FetchGroupsAsync(api, ct).ConfigureAwait(false);
            SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, null));
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"Switch failed: {ex.GetType().Name} {ex.Message}");
            SetStatus(Build(cfg, IsRunning(), TryPid(_proc), _status.Mode, "select-failed"));
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
        _timer = null;
        var proc = _proc;
        _proc = null;
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
        }
        catch
        {
            // 退出路径上的清理失败无需上报
        }
        proc.Dispose();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// 进程级收尾：应用退出时释放共享实例。工作区运行时的 Dispose 不碰 VPN——
    /// 否则关掉任意一个工作区都会把其它工作区共用的 mihomo 一并停掉。
    /// </summary>
    public static async ValueTask DisposeSharedAsync()
    {
        var shared = _shared;
        _shared = null;
        if (shared is not null) await shared.DisposeAsync().ConfigureAwait(false);
    }

    // ───────────────────────────── 内部实现 ─────────────────────────────

    private async Task AutoStartAsync(VpnConfig cfg)
    {
        if (!cfg.Enabled || !cfg.AutoStart)
        {
            if (cfg.Enabled && !cfg.AutoStart) AppendLog("autoStart is off; waiting for a manual start");
            return;
        }
        if (ResolveCore() is null)
        {
            AppendLog("autoStart is on but the core is missing; skipping auto start");
            return;
        }
        try { await StartAsync().ConfigureAwait(false); }
        catch (Exception ex) { AppendLog($"autoStart failed: {ex.GetType().Name} {ex.Message}"); }
    }

    private async Task<IReadOnlyList<VpnProxyGroup>> FetchGroupsAsync(MihomoApi api, CancellationToken ct)
    {
        var doc = await api.GetProxiesAsync(ct).ConfigureAwait(false);
        var list = new List<VpnProxyGroup>();
        if (doc?["proxies"] is not JsonObject proxies) return list;

        foreach (var (name, node) in proxies)
        {
            if (node is not JsonObject p) continue;
            var type = Str(p, "type") ?? "";
            if (!SelectorTypes.Contains(type, StringComparer.Ordinal)) continue;
            var all = new List<string>();
            if (p["all"] is JsonArray arr)
            {
                foreach (var item in arr)
                    if (item is JsonValue v && v.TryGetValue<string>(out var s)) all.Add(s);
            }
            if (all.Count == 0) continue;
            list.Add(new VpnProxyGroup(name, type, Str(p, "now") ?? "", all));
        }

        if (list.Count > 0 && _currentNode != list[0].Now)
        {
            _currentNode = list[0].Now;
            Raise();
        }
        return list;
    }

    /// <summary>config.yaml 缺失时的兜底：有订阅正文就按正文生成，否则写内置基线。</summary>
    private void WriteInitialConfig(VpnConfig cfg)
    {
        string? body = null;
        try
        {
            if (File.Exists(RawSubPath)) body = File.ReadAllText(RawSubPath);
            else if (File.Exists(LatestSubPath)) body = File.ReadAllText(LatestSubPath);
        }
        catch
        {
            // 读不动正文就退回基线配置
        }
        WriteConfig(cfg, body);
    }

    /// <summary>写 config.yaml：先备份非自己生成的原文件，再落运行时配置。</summary>
    private void WriteConfig(VpnConfig cfg, string? body)
    {
        Directory.CreateDirectory(_dataDir);
        BackupForeignConfig();
        var text = LooksLikeFullConfig(body) ? BuildRuntimeConfig(body!, cfg) : MinimalProviderConfig(cfg);
        File.WriteAllText(ConfigPath, text, new UTF8Encoding(false));
    }

    /// <summary>原 config.yaml 不是我们生成的（ChatACP 的运行时配置）→ 先留一份 .bak，避免覆盖无法回退。</summary>
    private void BackupForeignConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            var head = File.ReadLines(ConfigPath).FirstOrDefault() ?? "";
            if (head.Contains(ConfigMarker, StringComparison.Ordinal)) return;
            File.Copy(ConfigPath, ConfigPath + ".bak", overwrite: true);
            AppendLog($"Existing config.yaml was created by another app; backed up to {Path.GetFileName(ConfigPath)}.bak");
        }
        catch
        {
            // 备份失败不阻塞订阅更新
        }
    }

    /// <summary>订阅正文是否为完整 clash 配置（少了 proxy-groups / rules 就退回基线）。</summary>
    private static bool LooksLikeFullConfig(string? body) =>
        !string.IsNullOrWhiteSpace(body) &&
        body.Contains("\nproxies:", StringComparison.OrdinalIgnoreCase) &&
        body.Contains("\nproxy-groups:", StringComparison.OrdinalIgnoreCase) &&
        body.Contains("\nrules:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 以订阅正文为底板生成运行时配置：正文的 dns / proxies / proxy-groups / rules 原样保留，
    /// 只按行覆盖顶层运行时键，并统一关掉 TUN（与 ChatACP 生成的 config.yaml 同构）。
    /// 逐行处理顶层键、嵌套块原样透传 —— 不引入 YAML 依赖，够用即可。
    /// </summary>
    private static string BuildRuntimeConfig(string body, VpnConfig cfg)
    {
        var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var overrides = new (string Key, string Value)[]
        {
            ("mixed-port", cfg.MixedPort.ToString(CultureInfo.InvariantCulture)),
            ("allow-lan", "false"),
            ("mode", cfg.Mode),
            ("log-level", "info"),
            ("external-controller", cfg.ExternalController),
            ("unified-delay", "true"),
            ("tcp-concurrent", "true"),
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        var tunWritten = false;

        void WriteTun()
        {
            if (tunWritten) return;
            sb.Append("tun:\n  enable: false\n");
            tunWritten = true;
        }

        sb.Append(ConfigHeader).Append('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var key = TopLevelKey(lines[i]);
            if (key is null)
            {
                sb.Append(lines[i]).Append('\n');
                continue;
            }
            if (key is "tun" or "bind-address")
            {
                // TUN 一律关（VPN 只提供 mixed-port 代理，不动系统路由）；bind-address 由 allow-lan 语义取代
                i = SkipBlock(lines, i);
                continue;
            }
            var hit = Array.FindIndex(overrides, o => o.Key == key);
            if (hit >= 0)
            {
                seen.Add(key);
                sb.Append(key).Append(": ").Append(overrides[hit].Value).Append('\n');
                if (key == "external-controller") WriteTun();
                i = SkipBlock(lines, i);
                continue;
            }
            sb.Append(lines[i]).Append('\n');
        }
        foreach (var (key, value) in overrides)
        {
            if (seen.Contains(key)) continue;
            sb.Append(key).Append(": ").Append(value).Append('\n');
            if (key == "external-controller") WriteTun();
        }
        WriteTun();
        return sb.ToString();
    }

    /// <summary>顶层键名（无缩进、非注释）；不匹配返回 null。</summary>
    private static string? TopLevelKey(string line)
    {
        if (line.Length == 0 || line[0] is ' ' or '\t' or '#') return null;
        var colon = line.IndexOf(':');
        if (colon <= 0) return null;
        var key = line[..colon];
        foreach (var c in key)
        {
            if (!(char.IsLetterOrDigit(c) || c is '-' or '_' or '.')) return null;
        }
        return key;
    }

    /// <summary>跳过某个顶层键自带的缩进块（含块前后空行），返回块最后一行下标。</summary>
    private static int SkipBlock(string[] lines, int index)
    {
        var i = index;
        while (i + 1 < lines.Length)
        {
            var next = lines[i + 1];
            if (next.Length > 0 && next[0] != ' ' && next[0] != '\t') break;
            i++;
        }
        return i;
    }

    /// <summary>内置基线配置：节点以文件型 proxy-provider 接 latest.yaml（正文不是完整配置时用）。</summary>
    private static string MinimalProviderConfig(VpnConfig cfg)
    {
        var sb = new StringBuilder();
        sb.Append(ConfigHeader).Append('\n');
        sb.Append($"mixed-port: {cfg.MixedPort}\n");
        sb.Append("allow-lan: false\n");
        sb.Append("log-level: info\n");
        sb.Append($"mode: {cfg.Mode}\n");
        sb.Append($"external-controller: {cfg.ExternalController}\n");
        sb.Append("tun:\n  enable: false\n");
        sb.Append("proxy-providers:\n");
        sb.Append("  sub:\n");
        sb.Append("    type: file\n");
        sb.Append("    path: ./subscriptions/latest.yaml\n");
        sb.Append("    health-check:\n");
        sb.Append("      enable: true\n");
        sb.Append("      url: http://www.gstatic.com/generate_204\n");
        sb.Append("      interval: 300\n");
        sb.Append("proxy-groups:\n");
        sb.Append("  - name: PROXY\n");
        sb.Append("    type: select\n");
        sb.Append("    use:\n");
        sb.Append("      - sub\n");
        sb.Append("rules:\n");
        sb.Append("  - GEOIP,CN,DIRECT\n");
        sb.Append("  - MATCH,PROXY\n");
        return sb.ToString();
    }

    /// <summary>部分机场返回 base64 包裹的 clash 配置：解一层，解不出就按原文用。</summary>
    private static string NormalizeSubscription(string body)
    {
        var text = (body ?? "").Trim();
        if (text.Contains("proxies", StringComparison.OrdinalIgnoreCase)) return text;
        try
        {
            var compact = Regex.Replace(text, @"\s+", "");
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(compact));
            if (decoded.Contains("proxies", StringComparison.OrdinalIgnoreCase)) return decoded;
        }
        catch
        {
            // 不是 base64，按原文交给后续校验
        }
        return text;
    }

    /// <summary>粗算节点数，仅用于日志。</summary>
    private static int CountProxies(string text) =>
        Regex.Matches(text, @"^\s*-\s*(\{\s*)?name\s*:", RegexOptions.Multiline).Count;

    /// <summary>只保留 scheme + host：订阅地址常带 token，不能进日志。</summary>
    private static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        try
        {
            var at = text.IndexOf("://", StringComparison.Ordinal);
            if (at < 0) return text;
            var rest = text[(at + 3)..];
            var slash = rest.IndexOf('/');
            var host = slash < 0 ? rest : rest[..slash];
            return $"{text[..(at + 3)]}{host}/…";
        }
        catch
        {
            return "(redacted)";
        }
    }

    private void EnsureTimer(VpnConfig cfg)
    {
        var hours = cfg.RefreshIntervalHours;
        if (hours <= 0)
        {
            if (_timer is not null)
            {
                _timer.Dispose();
                _timer = null;
                _timerHours = 0;
            }
            return;
        }
        if (_timer is not null && _timerHours == hours) return;
        _timer?.Dispose();
        var period = TimeSpan.FromHours(hours);
        // dueTime = period：启动后不立即联网，只在下一个到点刷新
        _timer = new Timer(_ => _ = RefreshSubscriptionTickAsync(), null, period, period);
        _timerHours = hours;
    }

    private async Task RefreshSubscriptionTickAsync()
    {
        if (_disposed) return;
        try { await UpdateSubscriptionAsync().ConfigureAwait(false); }
        catch (Exception ex) { AppendLog($"Scheduled subscription refresh failed: {ex.GetType().Name} {ex.Message}"); }
    }

    private bool IsRunning() => _proc is { HasExited: false };

    private static int? TryPid(Process? proc)
    {
        try { return proc is { HasExited: false } ? proc.Id : null; }
        catch { return null; }
    }

    private static string SafeExitCode(Process proc)
    {
        try { return proc.ExitCode.ToString(CultureInfo.InvariantCulture); }
        catch { return "?"; }
    }

    /// <summary>订阅时间：ChatACP 的 subscription.yaml 与自己写的 latest.yaml 取较新者。</summary>
    private string? SubUpdatedAt()
    {
        try
        {
            DateTime? newest = null;
            foreach (var path in new[] { RawSubPath, LatestSubPath })
            {
                if (!File.Exists(path)) continue;
                var time = File.GetLastWriteTime(path);
                if (newest is null || time > newest) newest = time;
            }
            return newest?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private VpnStatus Build(VpnConfig cfg, bool running, int? pid, string? mode, string? error) =>
        new(cfg.Enabled, running, pid, cfg.MixedPort.ToString(CultureInfo.InvariantCulture), cfg.ExternalController,
            mode ?? cfg.Mode, error, SubUpdatedAt());

    private void SetStatus(VpnStatus status)
    {
        lock (_gate) _status = status;
        Raise();
    }

    private void OnProcessExited()
    {
        if (_disposed) return;
        AppendLog("mihomo process exited");
        SetStatus(Build(ReadConfig(), false, null, _status.Mode, _status.Error));
    }

    private void AppendLog(string line)
    {
        var text = $"{DateTime.Now:HH:mm:ss} {line}";
        lock (_gate)
        {
            _lines.Add(text);
            if (_lines.Count > MaxLogLines) _lines.RemoveRange(0, _lines.Count - MaxLogLines);
        }
        try { _log?.Invoke(text); } catch { /* 宿主日志回调异常不影响服务 */ }
        Raise();
    }

    private void Raise()
    {
        try { Changed?.Invoke(); } catch { /* 订阅方（UI）异常不影响服务 */ }
    }

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
