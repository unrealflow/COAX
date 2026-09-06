using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ChatACP.WorkerServer;

/// <summary>runtime.json 形状（~/.chatacp/worker-server/runtime.json，设计文档 §8.1）。</summary>
public sealed class RuntimeStateFile
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("secret")] public string Secret { get; set; } = "";
    [JsonPropertyName("startedAt")] public long StartedAt { get; set; }
}

/// <summary>
/// 单实例锁 + token/secret 持久化。server.lock 用 FileShare.None 独占到进程退出
/// （第二实例静默退出）；runtime.json 首次启动生成 48 hex token + secret。
/// </summary>
public sealed class RuntimeState : IDisposable
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp", "worker-server");

    /// <summary>runtime.json 绝对路径（设置弹窗 Server 区展示用）。</summary>
    public static string RuntimeJsonPath => Path.Combine(Dir, "runtime.json");

    private FileStream? _lockStream;

    public string Token { get; private set; } = "";
    public string Secret { get; private set; } = "";
    public RuntimeStateFile File { get; private set; } = new();

    /// <summary>取独占锁；false = 已有实例在跑（本进程应退出）。</summary>
    public bool TryAcquireLock()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            _lockStream = new FileStream(
                Path.Combine(Dir, "server.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>加载或初始化 runtime.json（token/secret 复用已有值，端口/pid 每次更新）。</summary>
    public RuntimeStateFile LoadOrCreate(int port)
    {
        var path = Path.Combine(Dir, "runtime.json");
        JsonObject? existing = null;
        try
        {
            if (System.IO.File.Exists(path))
                existing = JsonNode.Parse(System.IO.File.ReadAllText(path)) as JsonObject;
        }
        catch
        {
            existing = null;
        }

        Token = existing?["token"]?.GetValue<string>() ?? RandomHex(48);
        Secret = existing?["secret"]?.GetValue<string>() ?? RandomHex(48);
        var state = new RuntimeStateFile
        {
            Pid = Environment.ProcessId,
            Port = port,
            Url = $"http://127.0.0.1:{port}",
            Token = Token,
            Secret = Secret,
            StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        File = state;
        var tmp = path + ".tmp";
        System.IO.File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(state,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        System.IO.File.Move(tmp, path, overwrite: true);
        try
        {
            if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            /* POSIX only */
        }
        return state;
    }

    private static string RandomHex(int chars)
    {
        var bytes = RandomNumberGenerator.GetBytes(chars / 2);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public void Dispose()
    {
        _lockStream?.Dispose();
        _lockStream = null;
    }
}

/// <summary>Bearer 鉴权：主 token（面板/插件）+ per-worker 派生 token（HMAC(secret, workerId)，§5.3）。</summary>
public enum AuthCategory
{
    None,
    /// <summary>主 token：面板 / CLI / e2e。</summary>
    Master,
    /// <summary>派生 token：agent 进程（worker 或 hub）。</summary>
    Worker,
}

/// <summary>Bearer 鉴权：主 token（面板/插件）+ per-worker 派生 token（HMAC(secret, workerId)，§5.3）。</summary>
public static class AuthCheck
{
    public const string ItemCategory = "chatacp.auth.category";
    public const string ItemWorkerId = "chatacp.auth.workerId";

    public readonly record struct AuthResult(AuthCategory Category, string? WorkerId);

    /// <summary>
    /// 鉴权并返回调用方类别：token 类别是唯一权威身份来源。主 token → Master；
    /// 其余 token 必须命中 workerIdHeader 的派生 HMAC → Worker(workerId)。
    /// </summary>
    public static AuthResult Authenticate(string? authHeader, string masterToken, string secret, string? workerIdHeader)
    {
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return default;
        var token = authHeader["Bearer ".Length..].Trim();
        if (token.Length == 0) return default;

        if (IsMasterToken(token, masterToken)) return new AuthResult(AuthCategory.Master, null);

        // 非 master token：必须携带 workerId 且派生 HMAC 精确匹配（恒时比较，§5.3）
        if (string.IsNullOrEmpty(workerIdHeader) || string.IsNullOrEmpty(secret))
            return default;
        var expected = ChatACP.WorkerServer.Core.Acp.WorkerToken.DeriveWorkerToken(secret, workerIdHeader);
        var ok = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(expected));
        return ok ? new AuthResult(AuthCategory.Worker, workerIdHeader) : default;
    }

    private static bool IsMasterToken(string token, string masterToken)
    {
        if (string.IsNullOrEmpty(masterToken) || token.Length != masterToken.Length) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(masterToken));
    }

    public static bool IsValid(string? authHeader, string masterToken, string secret, string? workerIdHeader, bool callerIsWorker = false)
        => Authenticate(authHeader, masterToken, secret, workerIdHeader).Category != AuthCategory.None;
}
