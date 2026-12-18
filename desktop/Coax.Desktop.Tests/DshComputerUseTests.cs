using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// DshComputerUse：复用 dsh 桌面版 Computer Use 的定位 / profile 清单 / MCP 条目。
/// 只测纯逻辑与临时目录，不启动任何进程。
/// </summary>
public sealed class DshComputerUseTests
{
    private static string TempHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "coax-cua-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        return home;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (Exception) { /* 临时目录 */ }
    }

    [Fact]
    public void ResolveHome_PrefersSettingThenEnvThenProfile()
    {
        var profile = Path.Combine(Path.GetTempPath(), "user");
        Assert.Equal(Path.GetFullPath(@"D:\custom"), DshComputerUse.ResolveHome(@"D:\custom", @"D:\env", profile));
        Assert.Equal(Path.GetFullPath(@"D:\env"), DshComputerUse.ResolveHome("", @"D:\env", profile));
        Assert.Equal(Path.GetFullPath(Path.Combine(profile, ".dsh")), DshComputerUse.ResolveHome(null, null, profile));
    }

    [Fact]
    public void DefaultEnabled_IsOn()
    {
        // 缺省开启：装好桌面版就该能用，不需要先找开关（关掉的偏好写回 agents.json）。
        Assert.True(DshComputerUse.DefaultEnabled);
    }

    [Fact]
    public void Detect_OnThisMachine_FindsDesktopInstall()
    {
        // 本机回归：安装目录若存在，探测必须命中（否则「复用 dsh 的 Computer Use」就是空转）。
        var (install, error) = DshComputerUse.Detect(null, null);
        if (install is null)
        {
            // 没装桌面版的机器：允许失败，但必须给原因。
            Assert.NotNull(error);
            return;
        }
        Assert.Null(error);
        Assert.True(File.Exists(install.Launcher), install.Launcher);
        Assert.StartsWith(install.Home, install.Home);
        Assert.True(Directory.Exists(install.Home), install.Home);
        Assert.True(File.Exists(DshComputerUse.ManifestPath(install.Home)));
    }

    [Fact]
    public void ResolveEffectiveHome_IsolatesUnlessConfigured()
    {
        var profile = Path.Combine(Path.GetTempPath(), "user");
        // 只设了 DSH_HOME：仍然隔离到 <DSH_HOME>\cua-mcp。
        Assert.Equal(Path.Combine(@"D:\env", "cua-mcp"),
            DshComputerUse.ResolveEffectiveHome(null, @"D:\env", profile));
        // 连 env 都没有：<userprofile>\.dsh\cua-mcp
        Assert.Equal(Path.Combine(Path.GetFullPath(Path.Combine(profile, ".dsh")), "cua-mcp"),
            DshComputerUse.ResolveEffectiveHome("", null, profile));
        // 显式设置原样使用（想共用桌面版 home 就写这个）。
        Assert.Equal(Path.GetFullPath(@"D:\shared"),
            DshComputerUse.ResolveEffectiveHome(@"D:\shared", @"D:\env", profile));
    }

    [Fact]
    public void IsolatedHome_DoesNotShareDesktopHome()
    {
        var baseHome = @"C:\Users\me\.dsh";
        var isolated = DshComputerUse.IsolatedHome(baseHome);
        Assert.Equal(Path.Combine(baseHome, "cua-mcp"), isolated);
        Assert.NotEqual(baseHome, isolated);
        // 清单落在隔离 home 的 profiles 下，不碰桌面版自己的 profile 目录。
        Assert.StartsWith(isolated, DshComputerUse.ManifestPath(isolated));
    }

    [Fact]
    public void EnsureProfile_WritesOfficialManifestOnce()
    {
        var home = TempHome();
        try
        {
            Assert.True(DshComputerUse.EnsureProfile(home, out var error));
            Assert.Null(error);
            var path = DshComputerUse.ManifestPath(home);
            Assert.True(File.Exists(path));
            var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.Equal("dsh-profile-cua-mcp", (string?)root["name"]);
            var bundles = root["dsh"]!["profile"]!["bundles"]!.AsArray();
            Assert.Equal(DshComputerUse.BundleId, (string?)bundles[0]);

            // 第二次不写（幂等）；用户手改过的合法清单也不覆盖。
            Assert.False(DshComputerUse.EnsureProfile(home, out _));
            File.WriteAllText(path, "{ \"dsh\": { \"profile\": { \"bundles\": [\"@deepseek-ai/dsh-x\"] } } }");
            Assert.False(DshComputerUse.EnsureProfile(home, out _));
            Assert.Contains("dsh-x", File.ReadAllText(path));
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void EnsureProfile_RepairsCorruptManifest()
    {
        var home = TempHome();
        try
        {
            var path = DshComputerUse.ManifestPath(home);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ not json");
            Assert.True(DshComputerUse.EnsureProfile(home, out _));
            Assert.Equal("dsh-profile-cua-mcp", (string?)JsonNode.Parse(File.ReadAllText(path))!["name"]);
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public void BuildRelayServerEntry_IsHttpWithBearer()
    {
        var entry = DshComputerUse.BuildRelayServerEntry("http://127.0.0.1:5000/mcp/cua", "tok");

        Assert.Equal("http", (string?)entry["type"]);
        Assert.Equal(DshComputerUse.ServerName, (string?)entry["name"]);
        Assert.Equal("http://127.0.0.1:5000/mcp/cua", (string?)entry["url"]);
        Assert.Null(entry["command"]);
        var header = entry["headers"]!.AsArray()[0]!;
        Assert.Equal("Authorization", (string?)header["name"]);
        Assert.Equal("Bearer tok", (string?)header["value"]);
    }

    [Fact]
    public void BuildSpawnConfig_BindsWorkspaceConsentArgsAndPermissionMode()
    {
        var install = new DshCuaInstall(@"C:\Apps\DeepSeek Harness.exe",
            ["--expose-internals", @"C:\Apps\resources\cli.js"], @"C:\Users\me\.dsh", "desktop");
        var config = DshComputerUse.BuildSpawnConfig(install, @"D:\ws", "allow");

        Assert.Equal(install.Launcher, config.Launcher);
        Assert.Equal(["--expose-internals", @"C:\Apps\resources\cli.js", "--profile", "cua-mcp"], config.Args);
        Assert.Equal(@"D:\ws", config.Cwd);
        Assert.Equal("1", config.Env["ELECTRON_RUN_AS_NODE"]);
        Assert.Equal(@"C:\Users\me\.dsh", config.Env["DSH_HOME"]);
        Assert.Equal(@"D:\ws", config.Env["DSH_CUA_WORKSPACE"]);
        Assert.Equal("allow", config.Env["DSH_CUA_CONSENT"]);
        Assert.Equal("read-only", config.Env["DSH_PERMISSION_MODE"]);
    }

    [Fact]
    public void BuildSpawnConfig_FallsBackToAllowForUnknownConsent()
    {
        var install = new DshCuaInstall(@"C:\x.exe", [], @"C:\home", "desktop");
        var config = DshComputerUse.BuildSpawnConfig(install, @"D:\ws", "nonsense");
        Assert.Equal("allow", config.Env["DSH_CUA_CONSENT"]);
        Assert.Equal("allow", DshComputerUse.NormalizeConsent("nonsense"));
        Assert.Equal("elicit", DshComputerUse.NormalizeConsent("elicit"));

        var json = config.ToJson();
        Assert.Equal(@"C:\x.exe", (string?)json["launcher"]);
        Assert.Equal(@"D:\ws", (string?)json["cwd"]);
        Assert.Equal("allow", (string?)json["env"]!["DSH_CUA_CONSENT"]);
        Assert.Equal("--profile", (string?)json["args"]![0]);
    }

    [Fact]
    public void FromDesktopRoot_RequiresBothExeAndCli()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-desktop-" + Guid.NewGuid().ToString("N"));
        try
        {
            // app.asar 是文件（cli.js 在它内部，真实文件系统看不到），这里只造 asar 本体。
            var asar = Path.Combine(root, "resources", "app.asar");
            Directory.CreateDirectory(Path.GetDirectoryName(asar)!);
            Assert.Null(DshComputerUse.FromDesktopRoot(root, "home"));

            File.WriteAllText(asar, "ASAR");
            Assert.Null(DshComputerUse.FromDesktopRoot(root, "home"));

            File.WriteAllText(Path.Combine(root, "DeepSeek Harness.exe"), "MZ");
            var install = DshComputerUse.FromDesktopRoot(root, "home");
            Assert.NotNull(install);
            Assert.Equal(Path.Combine(root, "DeepSeek Harness.exe"), install!.Launcher);
            Assert.Equal(Path.Combine(asar, "dsh", "node_modules", "@deepseek-ai",
                "dsh-desktop-host", "lib", "cli.js"), install.LauncherArgs[1]);

            // 从 cli/bin/dsh.cmd 上溯四级也要落到同一个根。
            var launcher = Path.Combine(root, "resources", "runtime", "cli", "bin", "dsh.cmd");
            Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
            File.WriteAllText(launcher, "@echo off");
            Assert.Equal(install.Launcher, DshComputerUse.FromLauncherPath(launcher, "home")!.Launcher);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void IsWebOnlyWrapper_RejectsNpxPin()
    {
        // 本机 PATH 上的 dsh.cmd 就是这一形态：npx @deepseek-ai/dsh web %*
        Assert.True(DshComputerUse.IsWebOnlyWrapper("npx @deepseek-ai/dsh web %*"));
        Assert.False(DshComputerUse.IsWebOnlyWrapper("@echo off\n\"%~dp0..\\DeepSeek Harness.exe\" --expose-internals cli.js %*"));
        Assert.False(DshComputerUse.IsWebOnlyWrapper(""));
        Assert.False(DshComputerUse.IsWebOnlyWrapper(null));
    }

    [Fact]
    public void CandidateRoots_DeduplicatesAndKeepsOrder()
    {
        var roots = DshComputerUse.CandidateRoots(@"D:\override",
            [@"D:\running\DeepSeek Harness.exe", @"D:\running\DeepSeek Harness.exe"],
            @"C:\Users\me\AppData\Local", @"C:\Program Files");
        Assert.Equal(@"D:\override", roots[0]);
        Assert.Equal(1, roots.Count(r => r == @"D:\running"));
        Assert.Contains(Path.Combine(@"C:\Users\me\AppData\Local", "Programs", "DeepSeek Harness"), roots);
    }
}
