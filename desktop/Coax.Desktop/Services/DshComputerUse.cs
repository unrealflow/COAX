using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Coax.Desktop.Services;

/// <summary>
/// dsh 桌面版 Computer Use 的自描述安装：启动器 + 参数 + Harness home。
/// <para>
/// <see cref="Launcher"/> 是**能直接 CreateProcess 的可执行文件**（Windows 上不能是 .cmd/.bat：
/// ACP 的 stdio MCP 由 agent 直接 spawn，CreateProcess 不认 PATHEXT），<see cref="LauncherArgs"/>
/// 里带着 profile 参数之前的固定前缀。
/// </para>
/// </summary>
/// <param name="Launcher">可执行文件绝对路径。</param>
/// <param name="LauncherArgs">固定前缀参数（例如 <c>--expose-internals &lt;cli.js&gt;</c>）。</param>
/// <param name="Home">Harness home（<c>$DSH_HOME</c>），profile 清单与助手都在这里解析。</param>
/// <param name="Source">命中的来源，写进设置页供排查（desktop / path / override）。</param>
public sealed record DshCuaInstall(string Launcher, IReadOnlyList<string> LauncherArgs, string Home, string Source)
{
    /// <summary>给用户看的一行摘要。</summary>
    public string Summary => $"{Launcher}（{Source}）";
}

/// <summary>
/// 复用 **dsh 桌面版自带的 Computer Use**（<c>dsh --profile cua-mcp</c>），COAX 侧不实现第二套
/// 输入注入 / 截图 / 无障碍栈。
/// <para>
/// 背景（dsh 0.3.0-rc.2）：官方提供 <c>cua-mcp</c> profile —— 一个 stdio MCP server，向任意 MCP 客户端
/// 提供 <c>cua_get_api_reference</c> / <c>cua_run_code</c> / <c>cua_reset</c>。桌面版安装目录里既有
/// CLI 入口（<c>resources/runtime/cli/bin/dsh.cmd</c> → <c>DeepSeek Harness.exe</c> 以 Node 模式跑
/// <c>dsh-desktop-host/lib/cli.js</c>），也有已编译的原生助手
/// （<c>app.asar.unpacked/.../dsh-cua-windows/native/bin/win-x64/dsh-cua-windows.exe</c>）。
/// 所以「用 dsh 的 Computer Use」＝把这条 cua-mcp 命令交给 Coax.AcpHost 的 HTTP 中转按需拉起，
/// 会话 mcpServers 里挂的是指向 <c>/mcp/cua</c> 的 HTTP 条目，不需要再装一套工具。
/// </para>
/// <para>
/// 这里只做三件事：定位安装、幂等补齐 <c>cua-mcp</c> profile 清单、拼出 HTTP 条目与按需启动配置。
/// 全部是纯函数 + 少量文件系统调用，可直接单测。
/// </para>
/// </summary>
public static class DshComputerUse
{
    /// <summary>
    /// 缺省是否开启。装好桌面版就有能力，默认让它工作；关掉的偏好写回 agents.json 后照旧关闭。
    /// 放在服务层是为了让这条策略可断言（VM 里读配置的地方不好测）。
    /// </summary>
    public const bool DefaultEnabled = true;

    /// <summary>下发到 ACP 的服务器名（会话里三个工具就挂在它下面）。</summary>
    public const string ServerName = "dsh-cua";

    /// <summary>dsh 官方模板名：<c>dsh --profile cua-mcp</c>。</summary>
    public const string ProfileName = "cua-mcp";

    /// <summary>该 profile 只组合这一个 bundle。</summary>
    public const string BundleId = "@deepseek-ai/dsh-cua-mcp";

    /// <summary>供设置页展示的工具清单（顺序与 <c>tools/list</c> 一致）。</summary>
    public const string ToolNames = "cua_get_api_reference / cua_run_code / cua_reset";

    /// <summary>
    /// dsh 官方文档给出的 profile 清单：bundle 是安装自带的运行时依赖，
    /// 写这份 manifest 不装任何包，只是让 launcher 知道该 profile 组合哪一层。
    /// </summary>
    public const string ManifestJson =
        "{ \"name\": \"dsh-profile-cua-mcp\", \"private\": true, \"dependencies\": {}, " +
        "\"dsh\": { \"profile\": { \"bundles\": [\"@deepseek-ai/dsh-cua-mcp\"] } } }";

    /// <summary>同意方式：由客户端每次询问，或整场直接授权（dsh 侧只有这两种）。</summary>
    public static readonly string[] ConsentModes = ["allow", "elicit"];

    public static bool IsConsentMode(string? value) =>
        value is not null && ConsentModes.Contains(value, StringComparer.Ordinal);

    /// <summary>
    /// cua-mcp 默认使用的**独立** Harness home 目录名。
    /// <para>
    /// dsh 官方 README 要求「给这个 server 一个不与未压缩会话日志共享的 Harness home」：cua-mcp 会把
    /// zstd 压缩的会话日志写进 <c>sessions</c>，而设了 <c>compression: none</c> 的 profile（如 sdk-minimal）
    /// 在同一目录上查会话会失败。所以缺省不蹭桌面版的 <c>~/.dsh</c>，而是在它下面单开一个。
    /// </para>
    /// </summary>
    public const string IsolatedHomeFolder = "cua-mcp";

    /// <summary>默认 home：<c>&lt;base&gt;\cua-mcp</c>（隔离）；用户显式给了 home 时由调用方直接用那个。</summary>
    public static string IsolatedHome(string baseHome) => Path.Combine(baseHome, IsolatedHomeFolder);

    /// <summary>Harness home 解析：显式设置 → <c>DSH_HOME</c> → <c>%USERPROFILE%\.dsh</c>。</summary>
    public static string ResolveHome(string? configured, string? envHome, string userProfile)
    {
        var home = FirstNonEmpty(configured, envHome);
        if (home is not null) return Path.GetFullPath(home);
        return Path.GetFullPath(Path.Combine(userProfile, ".dsh"));
    }

    /// <summary>
    /// COAX 实际使用的 home：显式设置原样用；否则 <c>&lt;基础 home&gt;\cua-mcp</c>（隔离）。
    /// 基础 home 仍按 <c>DSH_HOME</c> → <c>~/.dsh</c> 解析，只是不直接写进去。
    /// </summary>
    public static string ResolveEffectiveHome(string? configuredHome, string? envHome, string userProfile) =>
        string.IsNullOrWhiteSpace(configuredHome)
            ? IsolatedHome(ResolveHome(null, envHome, userProfile))
            : Path.GetFullPath(configuredHome);
    /// <summary>profile 清单路径：<c>&lt;home&gt;\profiles\cua-mcp\package.json</c>。</summary>
    public static string ManifestPath(string home) =>
        Path.Combine(home, "profiles", ProfileName, "package.json");

    /// <summary>
    /// 幂等补齐 profile 清单：已存在且能解析成合法 JSON 就原样保留（用户可能自己改过 bundle 列表）；
    /// 缺失或坏文件才写官方内容。返回 <c>true</c> 表示本次有写入。
    /// </summary>
    public static bool EnsureProfile(string home, out string? error)
    {
        error = null;
        var path = ManifestPath(home);
        try
        {
            if (File.Exists(path))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing && existing["dsh"] is JsonObject)
                        return false;
                }
                catch (Exception)
                {
                    // 坏文件（截断 / 手写错误）：按缺失处理，下面写官方内容。
                }
            }
            AtomicFile.WriteAllText(path, ManifestJson);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 会话级 MCP 条目（HTTP 中转）：指向 Coax.AcpHost 的 <c>/mcp/cua</c>，由宿主在真正调用工具时
    /// 按需拉起 dsh 的 <c>cua-mcp</c> stdio 子进程；agent / Grok leader 不再直接持有 dsh-cua 进程。
    /// </summary>
    public static JsonObject BuildRelayServerEntry(string url, string token) => new()
    {
        ["type"] = "http",
        ["name"] = ServerName,
        ["url"] = url,
        ["headers"] = new JsonArray
        {
            (JsonNode)new JsonObject { ["name"] = "Authorization", ["value"] = "Bearer " + token },
        },
    };

    /// <summary>同意方式兜底：缺省或未知值统一按 <c>allow</c>（整场授权）。</summary>
    public static string NormalizeConsent(string? consent) => IsConsentMode(consent) ? consent! : "allow";

    /// <summary>
    /// dsh-cua 子进程的启动配置：launcher + 固定参数 + 工作区绑定的 env，由 AcpHost 在真正
    /// <c>tools/call</c> 时通过命名管道向桌面进程实时获取。
    /// <para>
    /// 注意 <c>DSH_CUA_WORKSPACE</c> 是必填项（profile 启动时创建该目录并把程序的工作目录与
    /// workspace-write 根都落在那里），所以配置绑定发起会话的工作区。
    /// </para>
    /// <para>
    /// <c>DSH_PERMISSION_MODE</c> 固定为 <c>read-only</c>：缺省 <c>workspace-write</c> 会在启动程序前
    /// 给工作区写 windows-acl 授权，未提权的客户端进程没有改 DACL 的权限，整次调用直接失败。
    /// read-only 不签发写入授权，Computer Use 的观察与操作不受影响。
    /// </para>
    /// </summary>
    public static DshCuaSpawnConfig BuildSpawnConfig(DshCuaInstall install, string workspace, string consent)
    {
        var args = new List<string>(install.LauncherArgs) { "--profile", ProfileName };
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ELECTRON_RUN_AS_NODE"] = "1",
            ["DSH_HOME"] = install.Home,
            ["DSH_CUA_WORKSPACE"] = workspace,
            ["DSH_CUA_CONSENT"] = NormalizeConsent(consent),
            ["DSH_PERMISSION_MODE"] = "read-only",
        };
        return new DshCuaSpawnConfig(install.Launcher, args, workspace, env);
    }

    /// <summary>
    /// 从桌面版安装根目录推出启动器：<c>&lt;root&gt;\DeepSeek Harness.exe</c> +
    /// <c>&lt;root&gt;\resources\app.asar\dsh\node_modules\@deepseek-ai\dsh-desktop-host\lib\cli.js</c>。
    /// 两者缺一就返回 <c>null</c>（安装被挪走 / 升级换了布局）。
    /// </summary>
    public static DshCuaInstall? FromDesktopRoot(string root, string home, string source = "desktop")
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        var exe = Path.Combine(root, "DeepSeek Harness.exe");
        // app.asar 是**文件**：里面的 cli.js 只有 Electron 自己的 fs 能读，File.Exists 永远为假。
        // 所以存在性只校验 exe 与 asar 本体，cli.js 路径按安装布局拼出来直接交给 Electron。
        var asar = Path.Combine(root, "resources", "app.asar");
        if (!File.Exists(exe) || !File.Exists(asar)) return null;
        var cli = Path.Combine(asar, "dsh", "node_modules", "@deepseek-ai", "dsh-desktop-host", "lib", "cli.js");
        return new DshCuaInstall(exe, ["--expose-internals", cli], home, source);
    }

    /// <summary>
    /// 从 <c>resources/runtime/cli/bin/dsh.cmd</c> 反推安装根（<c>cli/bin</c> 上溯四级），
    /// 再走 <see cref="FromDesktopRoot"/>。命令行是 .cmd，不能直接交给 agent。
    /// </summary>
    public static DshCuaInstall? FromLauncherPath(string launcherPath, string home, string source = "path")
    {
        if (string.IsNullOrWhiteSpace(launcherPath) || !File.Exists(launcherPath)) return null;
        var bin = Path.GetDirectoryName(Path.GetFullPath(launcherPath));
        if (bin is null) return null;
        // cli/bin → cli → runtime → resources → 安装根
        var cli = Path.GetDirectoryName(bin);
        var runtime = cli is null ? null : Path.GetDirectoryName(cli);
        var resources = runtime is null ? null : Path.GetDirectoryName(runtime);
        var root = resources is null ? null : Path.GetDirectoryName(resources);
        return root is null ? null : FromDesktopRoot(root, home, source);
    }

    /// <summary>
    /// <c>npx ... web</c> 形态的包装器：把子命令钉死成 <c>web</c>，不能当 stdio profile 启动器用
    /// （<c>dsh.cmd</c> 里就是 <c>npx @deepseek-ai/dsh web %*</c>）。
    /// </summary>
    public static bool IsWebOnlyWrapper(string? scriptText) =>
        scriptText is not null &&
        scriptText.Contains(" web %*", StringComparison.OrdinalIgnoreCase) &&
        !scriptText.Contains("--profile", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 本机探测：显式设置 → 注册表卸载项 → 运行中的主进程 → 常见安装位置，并补齐 profile 清单。
    /// <para>
    /// 平台相关的部分（注册表 / 进程枚举）留在服务层，ViewModels 只拿结果，
    /// 免得把系统标识符塞进视图模型的依赖守卫里。
    /// </para>
    /// </summary>
    /// <param name="configuredPath">设置里显式指定的安装根 / 可执行文件（留空走自动探测）。</param>
    /// <param name="configuredHome">设置里显式指定的 Harness home（留空走隔离默认值）。</param>
    /// <returns>命中的安装（含实际 home）与失败原因；两者至少一个非空。</returns>
    public static (DshCuaInstall? Install, string? Error) Detect(string? configuredPath, string? configuredHome)
    {
        var home = ResolveEffectiveHome(configuredHome,
            Environment.GetEnvironmentVariable("DSH_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var candidates = CandidateRoots(configuredPath, RegistryRoots().Concat(RunningHostExecutables()),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        var install = DetectInstall(home, candidates);
        if (install is null)
        {
            return (null, LocatePathLauncher() is { } launcher
                ? $"PATH 上的 {launcher} 不是桌面版 CLI 入口（npx web 包装器），请指定 DeepSeek Harness 安装目录"
                : "未找到 DeepSeek Harness 桌面版（settings：computerUse.dshPath）");
        }
        if (!EnsureProfile(install.Home, out var error) && error is not null)
            return (install, "profile 清单写入失败：" + error);
        return (install, null);
    }
    /// <summary>按 <see cref="FromDesktopRoot"/> 的候选根目录清单探测（越靠前越优先）。</summary>
    public static DshCuaInstall? DetectInstall(string home, IEnumerable<string?> candidates)
    {
        foreach (var root in candidates)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (FromDesktopRoot(root, home) is { } install) return install;
        }
        return null;
    }

    /// <summary>
    /// 桌面版安装根候选：显式覆盖 → 已运行进程所在目录 → 常见安装位置。
    /// 不含 PATH 扫描（<c>npx</c> 包装器会把 <c>--profile</c> 吃掉），PATH 命中由调用方单独判定。
    /// </summary>
    public static IReadOnlyList<string> CandidateRoots(string? configuredLauncher,
        IEnumerable<string> runningHostPaths, string? localAppData, string? programFiles)
    {
        var roots = new List<string?>();
        if (configuredLauncher is { Length: > 0 })
        {
            // 显式设置既可以是安装根，也可以直接是 exe 或 cli/bin/dsh.cmd。
            var full = configuredLauncher.Trim();
            if (File.Exists(full))
            {
                roots.Add(Path.GetDirectoryName(full));
                roots.Add(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(
                    Path.GetDirectoryName(full) ?? full) ?? full) ?? full));
            }
            else roots.Add(full);
        }
        foreach (var path in runningHostPaths)
        {
            if (!string.IsNullOrWhiteSpace(path)) roots.Add(Path.GetDirectoryName(path));
        }
        foreach (var baseDir in new[] { localAppData, programFiles })
        {
            if (string.IsNullOrWhiteSpace(baseDir)) continue;
            roots.Add(Path.Combine(baseDir, "Programs", "DeepSeek Harness"));
            roots.Add(Path.Combine(baseDir, "DeepSeek Harness"));
        }
        return roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>注册表卸载项里的安装根（<c>DisplayName</c> 命中 DeepSeek Harness）。</summary>
    private static IReadOnlyList<string> RegistryRoots()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var roots = new List<string>();
        (RegistryHive Hive, RegistryView View)[] views =
        [
            (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        ];
        foreach (var (hive, view) in views)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(UninstallKeyPath, writable: false);
                if (uninstall is null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(name, writable: false);
                        if (entry?.GetValue("DisplayName") is not string display) continue;
                        if (!display.Contains("DeepSeek Harness", StringComparison.OrdinalIgnoreCase)) continue;
                        if (entry.GetValue("InstallLocation") is string dir && !string.IsNullOrWhiteSpace(dir))
                            roots.Add(dir);
                    }
                    catch (Exception)
                    {
                        // 单个卸载项不可读（权限 / 损坏）就跳过。
                    }
                }
            }
            catch (Exception)
            {
                // 注册表不可用（受限策略）也不影响后面的目录候选。
            }
        }
        return roots;
    }

    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>桌面版主进程的可执行文件：正开着就能顺着它找到安装根。</summary>
    private static IReadOnlyList<string> RunningHostExecutables()
    {
        var dirs = new List<string>();
        try
        {
            foreach (var process in Process.GetProcessesByName("DeepSeek Harness"))
            {
                try
                {
                    if (process.MainModule?.FileName is { Length: > 0 } file) dirs.Add(file);
                }
                catch (Exception)
                {
                    // 别的会话 / 权限不足：拿不到主模块就跳过。
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception)
        {
            // 进程枚举失败不该让探测整体失败。
        }
        return dirs;
    }

    /// <summary>PATH 上第一个 dsh 启动器（只用来给探测失败写一条更具体的原因）。</summary>
    private static string? LocatePathLauncher()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "dsh.cmd", "dsh.bat", "dsh.exe" })
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (Exception)
                {
                    // 非法目录名跳过。
                }
            }
        }
        return null;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>dsh-cua 子进程启动配置（AcpHost 中转通过命名管道实时获取）。</summary>
public sealed record DshCuaSpawnConfig(
    string Launcher, IReadOnlyList<string> Args, string Cwd, IReadOnlyDictionary<string, string> Env)
{
    public JsonObject ToJson()
    {
        var args = new JsonArray();
        foreach (var arg in Args) args.AddValue(arg);
        var env = new JsonObject();
        foreach (var kv in Env) env[kv.Key] = kv.Value;
        return new JsonObject
        {
            ["launcher"] = Launcher,
            ["args"] = args,
            ["cwd"] = Cwd,
            ["env"] = env,
        };
    }
}

/// <summary>桌面进程对 AcpHost「cua.config」请求的应答。</summary>
public sealed record DshCuaConfigResult(DshCuaSpawnConfig? Config, string? Error)
{
    public static DshCuaConfigResult Ok(DshCuaSpawnConfig config) => new(config, null);
    public static DshCuaConfigResult Fail(string error) => new(null, error);
}
