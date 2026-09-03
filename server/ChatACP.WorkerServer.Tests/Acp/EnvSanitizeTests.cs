using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

public class EnvSanitizeTests
{
    private static Dictionary<string, string?> Env(params (string Key, string? Value)[] pairs)
    {
        var d = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs) d[key] = value;
        return d;
    }

    [Fact]
    public void Strips_Vscode_Electron_NodeDebug_Noise()
    {
        var result = EnvSanitize.Sanitize(Env(
            ("PATH", "C:/bin"),
            ("VSCODE_PID", "1234"),
            ("VSCODE_CWD", "C:/vscode"),
            ("VSCODE_NLS_CONFIG", "{}"),
            ("ELECTRON_RUN_AS_NODE", "1"),
            ("ELECTRON_NO_ATTACH_CONSOLE", "1"),
            ("NODE_DEBUG", "stream,net"),
            ("NODE_OPTIONS", "--inspect"),
            ("CHROME_CRASHPAD_PIPE_NAME", "x"),
            ("GDK_BACKEND", "x11")
        ));

        Assert.DoesNotContain("VSCODE_PID", result.Keys);
        Assert.DoesNotContain("VSCODE_CWD", result.Keys);
        Assert.DoesNotContain("ELECTRON_RUN_AS_NODE", result.Keys);
        Assert.DoesNotContain("NODE_DEBUG", result.Keys);
        Assert.DoesNotContain("NODE_OPTIONS", result.Keys);
        Assert.DoesNotContain("CHROME_CRASHPAD_PIPE_NAME", result.Keys);
        Assert.Equal("C:/bin", result["PATH"]);
    }

    [Fact]
    public void Keeps_Whitelist_And_Auth_Prefixes()
    {
        var result = EnvSanitize.Sanitize(Env(
            ("PATH", "C:/bin"),
            ("Path", "C:/other"),
            ("PATHEXT", ".COM;.EXE"),
            ("USERPROFILE", "C:/Users/u"),
            ("TEMP", "C:/Temp"),
            ("APPDATA", "C:/Users/u/AppData/Roaming"),
            ("LOCALAPPDATA", "C:/Users/u/AppData/Local"),
            ("COMSPEC", "C:/Windows/cmd.exe"),
            ("SYSTEMROOT", "C:/Windows"),
            ("XAI_API_KEY", "k1"),
            ("GROK_COOKIE", "c"),
            ("OPENAI_API_KEY", "k2"),
            ("ANTHROPIC_API_KEY", "k3"),
            ("ACP_FOO", "v"),
            ("MYFLICKER_TOKEN", "t"),
            ("REASONIX_KEY", "rk")
        ));

        Assert.Equal("C:/other", result["Path"]);
        Assert.Equal("C:/Users/u", result["USERPROFILE"]);
        Assert.Equal("C:/Temp", result["TEMP"]);
        Assert.Equal("C:/Users/u/AppData/Roaming", result["APPDATA"]);
        Assert.Equal("k1", result["XAI_API_KEY"]);
        Assert.Equal("c", result["GROK_COOKIE"]);
        Assert.Equal("k2", result["OPENAI_API_KEY"]);
        Assert.Equal("k3", result["ANTHROPIC_API_KEY"]);
        Assert.Equal("v", result["ACP_FOO"]);
        Assert.Equal("t", result["MYFLICKER_TOKEN"]);
        Assert.Equal("rk", result["REASONIX_KEY"]);
    }

    [Fact]
    public void Passes_Through_User_Proxy_Vars_When_Set()
    {
        var result = EnvSanitize.Sanitize(Env(
            ("PATH", "C:/bin"),
            ("HTTPS_PROXY", "http://10.0.0.1:8080"),
            ("no_proxy", "localhost")
        ));

        Assert.Equal("http://10.0.0.1:8080", result["HTTPS_PROXY"]);
        Assert.Equal("localhost", result["no_proxy"]);
        // 已有代理 → 不再调用系统代理探测。
        Assert.DoesNotContain("HTTP_PROXY", result.Keys);
    }

    [Fact]
    public void Injects_System_Proxy_When_None_Present()
    {
        var providerCalls = 0;
        EnvSanitize.SystemProxyProvider = () =>
        {
            Interlocked.Increment(ref providerCalls);
            return new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = "http://127.0.0.1:7890",
                ["HTTPS_PROXY"] = "http://127.0.0.1:7890",
                ["NO_PROXY"] = "localhost,127.0.0.1",
            };
        };
        try
        {
            var result = EnvSanitize.Sanitize(Env(
                ("PATH", "C:/bin"),
                ("VSCODE_PID", "1")
            ));

            Assert.Equal(1, providerCalls);
            Assert.Equal("http://127.0.0.1:7890", result["HTTP_PROXY"]);
            Assert.Equal("http://127.0.0.1:7890", result["HTTPS_PROXY"]);
            Assert.Equal("localhost,127.0.0.1", result["NO_PROXY"]);
        }
        finally
        {
            EnvSanitize.SystemProxyProvider = EnvSanitize.DetectSystemProxyEnvCached;
        }
    }

    [Fact]
    public void Does_Not_Invoke_Provider_When_Proxy_Already_Set()
    {
        var providerCalls = 0;
        EnvSanitize.SystemProxyProvider = () =>
        {
            Interlocked.Increment(ref providerCalls);
            return new Dictionary<string, string>();
        };
        try
        {
            var result = EnvSanitize.Sanitize(Env(
                ("PATH", "C:/bin"),
                ("http_proxy", "http://10.0.0.9:3128")
            ));

            Assert.Equal(0, providerCalls);
            Assert.Equal("http://10.0.0.9:3128", result["http_proxy"]);
        }
        finally
        {
            EnvSanitize.SystemProxyProvider = EnvSanitize.DetectSystemProxyEnvCached;
        }
    }

    [Fact]
    public void SanitizeProcessEnv_DoesNotThrow()
    {
        var result = EnvSanitize.SanitizeProcessEnv();
        // 当前进程至少有 SYSTEMROOT / SystemRoot（Windows）；PATH 一定在白名单。
        Assert.True(result.Count > 0);
    }

    // ───────────────────── registry parsing（可注入注册表输出）─────────────────────

    private const string RegOutputSimple = """
        HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings
            ProxyEnable    REG_DWORD    0x1
            ProxyServer    REG_SZ    127.0.0.1:7890
            ProxyOverride    REG_SZ    <local>;*.corp.example.com
        """;

    private const string RegOutputProtocol = """
        HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings
            ProxyEnable    REG_DWORD    0x1
            ProxyServer    REG_SZ    http=10.0.0.1:8080;https=10.0.0.2:8443;ftp=10.0.0.3:21
        """;

    private const string RegOutputDisabled = """
        HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings
            ProxyEnable    REG_DWORD    0x0
            ProxyServer    REG_SZ    127.0.0.1:7890
        """;

    [Fact]
    public void DetectSystemProxy_SimpleForm()
    {
        if (!OperatingSystem.IsWindows()) return;
        EnvSanitize.RegQueryInternetSettingsImpl = () => RegOutputSimple;
        try
        {
            var env = EnvSanitize.DetectSystemProxyEnv();
            Assert.Equal("http://127.0.0.1:7890/", env["HTTP_PROXY"]);
            Assert.Equal("http://127.0.0.1:7890/", env["HTTPS_PROXY"]);
            Assert.Equal("http://127.0.0.1:7890/", env["http_proxy"]);
            Assert.Equal("localhost,127.0.0.1,::1,*.corp.example.com", env["NO_PROXY"]);
        }
        finally
        {
            EnvSanitize.RegQueryInternetSettingsImpl = EnvSanitizeTests.DefaultRegQuery;
        }
    }

    [Fact]
    public void DetectSystemProxy_ProtocolSpecificForm()
    {
        if (!OperatingSystem.IsWindows()) return;
        EnvSanitize.RegQueryInternetSettingsImpl = () => RegOutputProtocol;
        try
        {
            var env = EnvSanitize.DetectSystemProxyEnv();
            Assert.Equal("http://10.0.0.1:8080/", env["HTTP_PROXY"]);
            Assert.Equal("http://10.0.0.2:8443/", env["HTTPS_PROXY"]);
        }
        finally
        {
            EnvSanitize.RegQueryInternetSettingsImpl = EnvSanitizeTests.DefaultRegQuery;
        }
    }

    [Fact]
    public void DetectSystemProxy_Disabled_ReturnsEmpty()
    {
        if (!OperatingSystem.IsWindows()) return;
        EnvSanitize.RegQueryInternetSettingsImpl = () => RegOutputDisabled;
        try
        {
            var env = EnvSanitize.DetectSystemProxyEnv();
            Assert.Empty(env);
        }
        finally
        {
            EnvSanitize.RegQueryInternetSettingsImpl = EnvSanitizeTests.DefaultRegQuery;
        }
    }

    [Fact]
    public void DetectSystemProxy_RegFailure_ReturnsEmpty()
    {
        if (!OperatingSystem.IsWindows()) return;
        EnvSanitize.RegQueryInternetSettingsImpl = () => null;
        try
        {
            var env = EnvSanitize.DetectSystemProxyEnv();
            Assert.Empty(env);
        }
        finally
        {
            EnvSanitize.RegQueryInternetSettingsImpl = EnvSanitizeTests.DefaultRegQuery;
        }
    }

    internal static string? DefaultRegQuery() => null;
}
