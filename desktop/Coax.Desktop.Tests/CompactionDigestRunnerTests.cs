using System.Net;
using System.Net.Sockets;
using System.Text;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 压缩记忆合并的端到端口径：真的起一个本地 chat/completions 桩，验证
/// ① 合并成功后写 store.md 并按已消费字节截断日志；
/// ② 模型失败时两个文件原样保留；
/// ③ 条数不够 / 未配置 LLM 时连锁都不碰。
/// 桩只在本机 loopback 上，不触网。
/// </summary>
public sealed class CompactionDigestRunnerTests
{
    private const string Header = "# Context compactions\n\nNewest entries are appended at the bottom.\n\n";

    private static string LogText(int entries)
    {
        var sb = new StringBuilder(Header);
        for (var i = 0; i < entries; i++)
        {
            sb.Append($"<!-- chatacp-compaction: ck-{i} -->\n## Context compacted — 2026-12-15 10:00:00\n\n");
            sb.Append($"### Summary\n\n第 {i} 次压缩的摘要。\n\n---\n\n");
        }
        return sb.ToString();
    }

    private static (string Dir, string LogPath, string StorePath) Workspace(int entries)
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-digest-" + Guid.NewGuid().ToString("n")[..8]);
        var dir = Path.Combine(root, ".vscode", ".wci", "memory");
        Directory.CreateDirectory(dir);
        var logPath = Path.Combine(dir, "compactions.md");
        var storePath = Path.Combine(dir, "store.md");
        File.WriteAllText(logPath, LogText(entries));
        return (root, logPath, storePath);
    }

    /// <summary>最小 chat/completions 桩：<paramref name="reply"/> 是模型回到 content 里的文本。</summary>
    private sealed class Stub : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string BaseUrl { get; }
        public int Calls { get; private set; }

        public Stub(Func<string> reply, int statusCode = 200)
        {
            var port = FreePort();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch { return; }
                    Calls++;
                    context.Response.StatusCode = statusCode;
                    var body = statusCode == 200
                        ? "{\"choices\":[{\"message\":{\"content\":" + JsonQuote(reply()) + "}}]}"
                        : "{\"error\":\"boom\"}";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
        }

        private static string JsonQuote(string text) => System.Text.Json.JsonSerializer.Serialize(text);

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch (Exception) { /* 已停 */ }
            try { _listener.Close(); } catch (Exception) { /* 已关 */ }
        }
    }

    private static CompactionDigestOptions Options(string baseUrl) =>
        new(true, baseUrl, null, "stub-model", TimeoutMs: 20_000);

    [Fact]
    public async Task MergesIntoStoreAndTruncatesConsumedLog()
    {
        var (root, logPath, storePath) = Workspace(CompactionDigest.TriggerEntries + 2);
        using var stub = new Stub(() => "# 项目记忆\n\n- 构建：`pwsh -File build.ps1 -Dev -Fast`\n");
        var result = await new CompactionDigestRunner(Options(stub.BaseUrl)).RunAsync(root);

        Assert.True(result.Ran, result.Reason);
        Assert.Equal(CompactionDigest.TriggerEntries + 2, result.Entries);
        Assert.True(File.Exists(storePath));
        Assert.Contains("build.ps1", await File.ReadAllTextAsync(storePath));
        // 已消费的条目全部清掉（这里没有并发追加）。
        Assert.Equal("", await File.ReadAllTextAsync(logPath));
    }

    [Fact]
    public async Task KeepsBothFilesWhenLlmFails()
    {
        var (root, logPath, storePath) = Workspace(CompactionDigest.TriggerEntries + 1);
        var before = await File.ReadAllTextAsync(logPath);
        using var stub = new Stub(() => "{}", statusCode: 500);
        var result = await new CompactionDigestRunner(Options(stub.BaseUrl)).RunAsync(root);

        Assert.False(result.Ran);
        Assert.Equal("llm_failed", result.Reason);
        Assert.False(File.Exists(storePath));
        Assert.Equal(before, await File.ReadAllTextAsync(logPath));
    }

    [Fact]
    public async Task TooFewEntriesNeverCallsTheModel()
    {
        var (root, _, storePath) = Workspace(CompactionDigest.TriggerEntries);
        using var stub = new Stub(() => "不应该被调用");
        var result = await new CompactionDigestRunner(Options(stub.BaseUrl)).RunAsync(root);

        Assert.False(result.Ran);
        Assert.Equal("too_few_entries", result.Reason);
        Assert.Equal(0, stub.Calls);
        Assert.False(File.Exists(storePath));
    }

    [Fact]
    public async Task UnconfiguredLlmSkips()
    {
        var (root, _, _) = Workspace(CompactionDigest.TriggerEntries + 5);
        var runner = new CompactionDigestRunner(new CompactionDigestOptions(true, null, null, null));
        var result = await runner.RunAsync(root);
        Assert.False(result.Ran);
        Assert.Equal("llm_unconfigured", result.Reason);
    }

    [Fact]
    public async Task AppendsTailAppendedDuringMerge()
    {
        var (root, logPath, _) = Workspace(CompactionDigest.TriggerEntries + 1);
        // 模型跑到一半时别的窗口又追加了一条：截断必须把它留下来。
        using var stub = new Stub(() => "# 记忆\n");
        var appending = Task.Run(async () =>
        {
            await Task.Delay(60);
            await File.AppendAllTextAsync(logPath,
                "<!-- chatacp-compaction: ck-late -->\n## Context compacted — 2026-12-15 11:00:00\n\n### Summary\n\n后来的条目。\n");
        });
        var result = await new CompactionDigestRunner(Options(stub.BaseUrl)).RunAsync(root);
        await appending;

        Assert.True(result.Ran, result.Reason);
        var tail = await File.ReadAllTextAsync(logPath);
        Assert.Contains("后来的条目", tail);
    }

    [Fact]
    public async Task TruncateFailure_KeepsOldLogIntact_And_StoreStillWritten()
    {
        var (root, logPath, storePath) = Workspace(CompactionDigest.TriggerEntries + 2);
        var before = await File.ReadAllTextAsync(logPath);
        using var stub = new Stub(() => "# 项目记忆\n");
        var firstMoves = 0;
        try
        {
            // 第 1 次换名是 store.md，第 2 次是 compactions.md → 注入失败，旧日志保持完整。
            AtomicFile.BeforeMoveAttemptForTest = attempt =>
            {
                if (attempt != 0) return;
                firstMoves++;
                if (firstMoves == 2) throw new IOException("injected truncate failure");
            };
            var result = await new CompactionDigestRunner(Options(stub.BaseUrl)).RunAsync(root);
            Assert.True(result.Ran, result.Reason);
        }
        finally
        {
            AtomicFile.BeforeMoveAttemptForTest = null;
        }
        Assert.True(File.Exists(storePath));
        Assert.Equal(before, await File.ReadAllTextAsync(logPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(logPath)!, "*.tmp-*"));
    }
}
