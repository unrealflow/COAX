using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>A1 终端宿主进程的管道名与启动参数编解码。</summary>
internal static class PtyHostProtocol
{
    /// <summary>
    /// 管道名随「程序目录 + 配置根」隔离：dev2、发布版、mock 取证各自有独立宿主，
    /// 不会把别人的 shell 接回来。<c>COAX_PTY_PIPE</c> 可显式覆盖（探针隔离）。
    /// </summary>
    public static string PipeName { get; } = ResolvePipeName();

    /// <summary>宿主进程的命令行开关（同程序自身以 <c>--pty-host</c> 进入宿主模式）。</summary>
    public const string HostSwitch = "--pty-host";

    private static string ResolvePipeName()
    {
        if (Environment.GetEnvironmentVariable("COAX_PTY_PIPE") is { Length: > 0 } custom) return custom;
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory) ?? "";
        var root = exeDir + "|" + SharedConfig.Home;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToLowerInvariant())))[..12];
        return "coax-pty-" + Environment.UserName.Replace('\\', '_') + "-" + key;
    }

    public static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    public static string UnB64(string text)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(text)); }
        catch (FormatException) { return ""; }
    }

    /// <summary>启动选项 → 单行 JSON（独立宿主按同一份参数起 shell，AOT 下不用反射序列化）。</summary>
    public static string EncodeOptions(TerminalStartOptions options)
    {
        var root = new JsonObject
        {
            ["cwd"] = options.Cwd,
            ["shell"] = options.ShellPath,
            ["args"] = options.ShellArgs,
            ["init"] = options.InitScript,
            ["cols"] = options.Columns,
            ["rows"] = options.Rows,
            ["profile"] = options.ProfileId,
            ["preserve"] = options.PreserveShellProfile,
        };
        if (options.Env is { Count: > 0 } env)
        {
            var node = new JsonObject();
            foreach (var (key, value) in env) node[key] = value;
            root["env"] = node;
        }
        return root.ToJsonString();
    }

    public static TerminalStartOptions DecodeOptions(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return new TerminalStartOptions();
            IReadOnlyDictionary<string, string>? env = null;
            if (root["env"] is JsonObject envNode)
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in envNode)
                    if ((string?)value is { } text) map[key] = text;
                if (map.Count > 0) env = map;
            }
            return new TerminalStartOptions
            {
                Cwd = (string?)root["cwd"] ?? "",
                ShellPath = (string?)root["shell"],
                ShellArgs = (string?)root["args"],
                InitScript = (string?)root["init"],
                Columns = (int?)root["cols"] ?? 0,
                Rows = (int?)root["rows"] ?? 0,
                ProfileId = (string?)root["profile"],
                PreserveShellProfile = (bool?)root["preserve"] ?? false,
                Env = env,
            };
        }
        catch (Exception)
        {
            return new TerminalStartOptions();
        }
    }

    /// <summary>shell 集成 nonce：会话第一次启动时写进环境，重挂接要沿用同一个串。</summary>
    public static string? NonceOf(TerminalStartOptions options) =>
        options.Env is { } env && env.TryGetValue("COAX_TERM_NONCE", out var nonce) && nonce.Length > 0 ? nonce : null;
}
