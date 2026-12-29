using System.Diagnostics;
using System.Text.Json;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Desktop.Services;
using Xunit;
using Xunit.Abstractions;

namespace Coax.Desktop.Tests;

/// <summary>
/// 会话历史分批加载（2026-12-29）：分批读的结果、顺序、续读与内容缓存必须与整盘一遍等价。
/// 用 <see cref="GrokSessionDisk.HomeOverride"/> 指向临时 home，并按独立 cwd 过滤，
/// 不碰真实 <c>~/.grok/sessions</c>。
/// </summary>
public sealed class SessionBatchedLoadTests
{
    private readonly ITestOutputHelper _out;

    public SessionBatchedLoadTests(ITestOutputHelper output) => _out = output;

    private sealed class TempHome : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "coax-batch-" + Guid.NewGuid().ToString("N"));
        public string SessionsRoot => Path.Combine(Root, ".grok", "sessions");

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    private sealed class HomeScope : IDisposable
    {
        private readonly string? _previous;

        public HomeScope(string home)
        {
            _previous = GrokSessionDisk.HomeOverride;
            GrokSessionDisk.HomeOverride = home;
            GrokSessionDisk.ResetCacheForTests();
            GrokSessionDisk.ResetReadStats();
        }

        public void Dispose()
        {
            GrokSessionDisk.HomeOverride = _previous;
            GrokSessionDisk.ResetCacheForTests();
        }
    }

    private static string CwdOf(string name) => Path.Combine(Path.GetTempPath(), "coax-batch-ws", name);

    private static string WriteSummary(TempHome home, string cwd, string id, string? title, DateTime updatedAt,
        int messages = 12, string? cwdDir = null)
    {
        var dir = Path.Combine(home.SessionsRoot,
            GrokSessionDisk.GrokEncodeDirName(cwdDir ?? cwd), id);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "summary.json");
        var payload = new
        {
            info = new { id, cwd },
            session_summary = title,
            created_at = updatedAt.ToString("O"),
            updated_at = updatedAt.ToString("O"),
            current_model_id = "mock-model",
            num_chat_messages = messages,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload));
        File.SetLastWriteTimeUtc(path, updatedAt);
        return path;
    }

    [Fact]
    public void BatchedReadReturnsSameOrderAsSinglePass()
    {
        using var home = new TempHome();
        using var scope = new HomeScope(home.Root);
        var cwd = CwdOf("order");
        var stamp = new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
        var ids = Enumerable.Range(0, 26).Select(i => $"order-{i:00}").ToArray();
        for (var i = 0; i < ids.Length; i++)
            WriteSummary(home, cwd, ids[i], "s" + i, stamp.AddMinutes(i));

        var batches = SessionDiscovery.ReadBatches(cwd, filesPerBatch: 6).ToList();
        var streamed = batches.SelectMany(b => b.Items).Select(s => s.SessionId).ToList();
        var full = SessionDiscovery.ReadAll(cwd).Select(s => s.SessionId).ToList();

        Assert.Equal(full, streamed);
        Assert.Equal(ids.Reverse(), streamed);
        Assert.True(batches.Count > 1, $"batch count = {batches.Count}");
        Assert.True(batches[^1].Done);
        Assert.All(batches.Take(batches.Count - 1), b => Assert.False(b.Done));
        // 每批内部也从新到旧；进度按文件数单调前进。
        foreach (var batch in batches)
        {
            var times = batch.Items.Select(s => s.UpdatedAt).ToList();
            Assert.Equal(times.OrderByDescending(t => t, StringComparer.Ordinal).ToList(), times);
        }
        Assert.Equal(batches.Count, batches.Select(b => b.FilesRead).Distinct().Count());
        Assert.Equal(26, batches[^1].FilesRead);
        Assert.Equal(26, batches[^1].FilesTotal);
    }

    [Fact]
    public void ResumeFromFileOffsetContinuesOlderBatches()
    {
        using var home = new TempHome();
        using var scope = new HomeScope(home.Root);
        var cwd = CwdOf("resume");
        var stamp = new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 18; i++)
            WriteSummary(home, cwd, $"resume-{i:00}", "r" + i, stamp.AddMinutes(i));

        var all = SessionDiscovery.ReadBatches(cwd, filesPerBatch: 6).ToList();
        var firstPage = all[0].Items.Select(s => s.SessionId).ToList();
        var rest = SessionDiscovery.ReadBatches(cwd, filesPerBatch: 6, startFile: all[0].FilesRead)
            .SelectMany(b => b.Items)
            .Select(s => s.SessionId)
            .ToList();

        Assert.Equal(6, firstPage.Count);
        Assert.Equal(SessionDiscovery.ReadAll(cwd).Select(s => s.SessionId), firstPage.Concat(rest));
    }

    [Fact]
    public void SameSessionInTwoCwdDirsKeepsNewestCopy()
    {
        using var home = new TempHome();
        using var scope = new HomeScope(home.Root);
        var cwd = CwdOf("dedupe");
        var stamp = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        WriteSummary(home, cwd, "dup-1", "older", stamp.AddMinutes(1), cwdDir: cwd + "-legacy");
        WriteSummary(home, cwd, "dup-1", "newer", stamp.AddMinutes(9));

        var streamed = SessionDiscovery.ReadBatches(cwd, filesPerBatch: 1)
            .SelectMany(b => b.Items)
            .Where(s => s.SessionId == "dup-1")
            .ToList();

        Assert.Single(streamed);
        Assert.Equal("newer", streamed[0].Title);
        Assert.Single(SessionDiscovery.ReadAll(cwd));
    }

    [Fact]
    public void ContentCacheSkipsReparseAndInvalidatesOnRewrite()
    {
        using var home = new TempHome();
        using var scope = new HomeScope(home.Root);
        var cwd = CwdOf("cache");
        var stamp = new DateTime(2026, 12, 23, 11, 0, 0, DateTimeKind.Utc);
        var path = WriteSummary(home, cwd, "cache-1", "first", stamp, messages: 7);
        for (var i = 0; i < 4; i++)
            WriteSummary(home, cwd, $"cache-{i + 2}", "other", stamp.AddMinutes(i + 1));

        var first = SessionDiscovery.ReadAll(cwd);
        Assert.Equal(5, first.Count);
        Assert.Equal(5, GrokSessionDisk.SummaryParseCount);
        Assert.True(GrokSessionDisk.SummaryBytesRead > 0);

        var warmParses = GrokSessionDisk.SummaryParseCount;
        var second = SessionDiscovery.ReadAll(cwd);
        Assert.Equal(first.Select(s => s.SessionId), second.Select(s => s.SessionId));
        Assert.Equal(warmParses, GrokSessionDisk.SummaryParseCount);
        Assert.True(GrokSessionDisk.SummaryCacheHitCount >= 5);

        // 改写同一个 summary（mtime + size 都变）：只重读这一条。
        WriteSummary(home, cwd, "cache-1", "rewritten title", stamp.AddHours(1), messages: 9);
        var third = SessionDiscovery.ReadAll(cwd);
        Assert.Equal(warmParses + 1, GrokSessionDisk.SummaryParseCount);
        var updated = third.Single(s => s.SessionId == "cache-1");
        Assert.Equal("rewritten title", updated.Title);
        Assert.Equal(9, updated.NumMessages);
        Assert.Equal("cache-1", third[0].SessionId);
    }

    /// <summary>旧实现的目录枚举：从每个 cwd 目录无条件递归深度 ≤ 5、列全部文件。</summary>
    private static (int Files, long Ms) LegacyRecursiveWalk(string sessionsRoot)
    {
        var files = new List<string>();
        var clock = Stopwatch.StartNew();
        void Walk(string dir, int depth)
        {
            if (depth > 5) return;
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); } catch (Exception) { return; }
            foreach (var full in entries)
            {
                try
                {
                    if (Directory.Exists(full)) Walk(full, depth + 1);
                    else if (Path.GetFileName(full) == "summary.json") files.Add(full);
                }
                catch (Exception)
                {
                    // 单条目不可读跳过。
                }
            }
        }
        foreach (var cwdDir in Directory.GetDirectories(sessionsRoot)) Walk(cwdDir, 0);
        clock.Stop();
        return (files.Count, clock.ElapsedMilliseconds);
    }

    [Fact]
    public void RealHistoryFirstBatchIsCheaperThanWholeDisk()
    {
        // 真实历史才有意义：没有 ~/.grok/sessions 的机器上只验证分批路径本身。
        var realRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "sessions");
        if (!Directory.Exists(realRoot))
        {
            _out.WriteLine("no real ~/.grok/sessions: skipped timing");
            return;
        }

        using var scope = new HomeScope(Path.GetTempPath());

        var legacy = LegacyRecursiveWalk(realRoot);

        var clock = Stopwatch.StartNew();
        var indexCount = SessionDiscovery.HomeCandidates()
            .Sum(home => GrokSessionDisk.SummaryFileEntries(null, home).Count);
        clock.Stop();
        var indexMs = clock.Elapsed.TotalMilliseconds;

        clock.Restart();
        var firstBatch = SessionDiscovery.ReadBatches(null).First();
        clock.Stop();
        var firstMs = clock.Elapsed.TotalMilliseconds;
        var firstParses = GrokSessionDisk.SummaryParseCount;
        var firstBytes = GrokSessionDisk.SummaryBytesRead;

        clock.Restart();
        var full = SessionDiscovery.ReadAll(null);
        clock.Stop();
        var fullMs = clock.Elapsed.TotalMilliseconds;
        var fullParses = GrokSessionDisk.SummaryParseCount - firstParses;

        GrokSessionDisk.ResetReadStats();
        clock.Restart();
        var warm = SessionDiscovery.ReadAll(null);
        clock.Stop();
        var warmMs = clock.Elapsed.TotalMilliseconds;
        var warmParses = GrokSessionDisk.SummaryParseCount;

        _out.WriteLine($"real history: legacy recursive walk {legacy.Files} files in {legacy.Ms} ms");
        _out.WriteLine($"real history: index {indexCount} entries in {indexMs:0.0} ms");
        _out.WriteLine($"real history: firstBatch {firstBatch.Items.Count} items / {firstParses} parses / " +
                       $"{firstBytes} bytes in {firstMs:0.0} ms");
        _out.WriteLine($"real history: full pass +{fullParses} parses in {fullMs:0.0} ms " +
                       $"(total {full.Count} sessions)");
        _out.WriteLine($"real history: warm cache {warmParses} parses in {warmMs:0.0} ms");

        Assert.Equal(full.Select(s => s.SessionId),
            SessionDiscovery.ReadBatches(null, filesPerBatch: 256).SelectMany(b => b.Items).Select(s => s.SessionId));
        Assert.Equal(full.Select(s => s.SessionId), warm.Select(s => s.SessionId));
        Assert.Equal(0, warmParses);
        Assert.True(indexCount >= legacy.Files, $"index {indexCount} < legacy {legacy.Files}");
        Assert.True(firstMs < fullMs, $"first batch {firstMs:0.0} ms vs full {fullMs:0.0} ms");
        Assert.True(firstBatch.Items.Count <= SessionDiscovery.DefaultBatchFiles);
        Assert.True(firstBatch.Items.Count <= full.Count);
        Assert.True(firstParses <= SessionDiscovery.DefaultBatchFiles);
    }
}
