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
public static class AuthCheck
{
    public static bool IsValid(string? authHeader, string masterToken, string secret, string? workerIdHeader, bool callerIsWorker = false)
    {
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;
        var token = authHeader["Bearer ".Length..].Trim();
        if (token.Length == 0) return false;
        // worker caller 必须用派生 token（HMAC(secret, workerId)）——主 token 不放行，防 worker 提权（§5.3）
        if (callerIsWorker || (!string.IsNullOrEmpty(workerIdHeader) && !string.IsNullOrEmpty(secret) &&
            !string.Equals(token, masterToken, StringComparison.Ordinal)))
        {
            if (string.IsNullOrEmpty(workerIdHeader) || string.IsNullOrEmpty(secret)) return false;
            var expected = ChatACP.WorkerServer.Core.Acp.WorkerToken.DeriveWorkerToken(secret, workerIdHeader);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(expected));
        }
        return string.Equals(token, masterToken, StringComparison.Ordinal);
    }
}
