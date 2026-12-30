using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Desktop.Services.Mail;

namespace Coax.MailService;

/// <summary>
/// Coax.MailService 入口：`--stdio`（默认）把邮箱能力以 MCP 服务暴露给桌面 / 第三方；
/// `--selftest` 跑离线自检（协议协商 / 工具清单 / 凭据加密与迁移），不联网。
/// </summary>
internal static class Program
{
    // .NET 11 的 async Main 在 NativeAOT 下会引用不存在的 AsyncHelpers.HandleAsyncEntryPoint。
    public static int Main(string[] args) => MainAsync(args).GetAwaiter().GetResult();

    private static async Task<int> MainAsync(string[] args)
    {
        var home = ServiceHost.ResolveHome(args);
        if (args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
            return await SelfTest.RunAsync(home).ConfigureAwait(false);

        var parentPid = OptionValue(args, "--parent") is { } value && int.TryParse(value, out var pid) ? pid : (int?)null;
        using var host = new ServiceHost(home, parentPid);
        if (!host.TryAcquire(out var existingPid))
        {
            Console.Error.WriteLine($"coax-mail: 已有实例在运行（pid={existingPid}），本进程退出");
            return 0;
        }

        host.Start();
        var inbox = new MailInboxService(
            home,
            new Coax.Desktop.Services.Mail.MailKitTransport(),
            (request, _) =>
            {
                var entry = Coax.Desktop.Services.Mail.MailEventStore.Add(home, request);
                return Task.FromResult(Coax.Desktop.Services.Mail.MailDispatchResult.Sent(entry.Id));
            },
            log: line => Console.Error.WriteLine("coax-mail: " + line));
        try
        {
            if (Environment.GetEnvironmentVariable("COAX_MAIL_DISABLE") != "1")
                inbox.Start(PollInterval());
            await new McpStdioServer(new MailTools(home, inbox), host).RunAsync(CancellationToken.None).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("coax-mail: " + ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
        finally
        {
            await inbox.DisposeAsync().ConfigureAwait(false);
            host.Stop();
        }
    }

    private static TimeSpan PollInterval()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("COAX_MAIL_POLL_SECONDS"), out var value)
            ? value
            : 60;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 15, 3600));
    }

    internal static string? OptionValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..];
        }
        return null;
    }
}

/// <summary>
/// 进程级宿主：单实例（按 home 取互斥名）、MCP 清单、父进程守望。
/// 清单 <c>~/.chatacp/mail-mcp.json</c> 只放 pid / transport / home，不放任何 token。
/// </summary>
internal sealed class ServiceHost : IDisposable
{
    private const string ManifestName = "mail-mcp.json";
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _stop = new();
    private readonly int? _parentPid;
    private bool _manifestWritten;

    public ServiceHost(string home, int? parentPid)
    {
        Home = home;
        _parentPid = parentPid;
        _mutex = new Mutex(initiallyOwned: true, MutexName(home), out var createdNew);
        OwnsMutex = createdNew;
    }

    public string Home { get; }

    public bool OwnsMutex { get; }

    public bool TryAcquire(out int existingPid)
    {
        existingPid = 0;
        if (OwnsMutex) return true;
        try
        {
            var manifest = JsonNode.Parse(File.ReadAllText(PathOf(Home))) as JsonObject;
            existingPid = manifest?["pid"] is JsonValue v && v.TryGetValue<int>(out var pid) ? pid : 0;
        }
        catch (Exception)
        {
            // 清单缺失 / 损坏时只报「已有实例」。
        }
        return false;
    }

    public void Start()
    {
        WriteManifest();
        if (_parentPid is { } pid) _ = Task.Run(() => WatchParentAsync(pid));
    }

    public void Stop()
    {
        _stop.Cancel();
        if (_manifestWritten) RemoveManifestIfOurs();
        try { _mutex.ReleaseMutex(); } catch (Exception) { /* 未持有 */ }
        _mutex.Dispose();
    }

    public void Dispose()
    {
        _stop.Dispose();
    }

    public static string ResolveHome(string[] args)
    {
        if (Program.OptionValue(args, "--home") is { Length: > 0 } custom) return Path.GetFullPath(custom);
        if (Environment.GetEnvironmentVariable("CHATACP_HOME") is { Length: > 0 } env) return Path.GetFullPath(env);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chatacp");
    }

    private static string PathOf(string home) => Path.Combine(home, ManifestName);

    private static string MutexName(string home)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(home.ToLowerInvariant())))[..16];
        return @"Local\coax-mail-service-" + hash;
    }

    private void WriteManifest()
    {
        try
        {
            var payload = new JsonObject
            {
                ["version"] = 1,
                ["pid"] = Environment.ProcessId,
                ["transport"] = "stdio",
                ["home"] = Home,
                ["startedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            };
            Coax.Desktop.Services.AtomicFile.WriteAllText(PathOf(Home), payload.ToJsonString());
            _manifestWritten = true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("coax-mail: 清单写入失败：" + ex.Message);
        }
    }

    private void RemoveManifestIfOurs()
    {
        try
        {
            var path = PathOf(Home);
            if (!File.Exists(path)) return;
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var pid = node?["pid"] is JsonValue v && v.TryGetValue<int>(out var value) ? value : 0;
            if (pid == Environment.ProcessId) File.Delete(path);
        }
        catch (Exception)
        {
            // 删不掉就留着；pid 校验会兜住。
        }
    }

    private async Task WatchParentAsync(int pid)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                using var parent = Process.GetProcessById(pid);
                if (!parent.HasExited) continue;
            }
            catch (Exception)
            {
                // 父进程不存在 → 收工。
            }
            Environment.Exit(0);
        }
    }
}
