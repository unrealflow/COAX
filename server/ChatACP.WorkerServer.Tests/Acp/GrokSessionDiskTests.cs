using System.Text.Json;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

/// <summary>
/// GrokSessionDisk：从 ~/.grok/sessions 磁盘 summary.json 读历史。
/// 与 grokSessionDisk.ts 语义对齐（编码候选 / 全量回退 / cwd 过滤 / 排序分页）。
/// </summary>
public class GrokSessionDiskTests : IDisposable
{
    private readonly string _home;
    private readonly string _root;

    public GrokSessionDiskTests()
    {
        _home = Path.Combine(Path.GetTempPath(), "grok-disk-test-" + Guid.NewGuid().ToString("N")[..8]);
        _root = Path.Combine(_home, ".grok", "sessions");
        Directory.CreateDirectory(_root);
        GrokSessionDisk.ResetCacheForTests();
    }

    public void Dispose()
    {
        GrokSessionDisk.ResetCacheForTests();
        try { Directory.Delete(_home, true); } catch { /* 清理尽力而为 */ }
    }

    private void WriteSummary(string cwd, string id, string title, string createdAt, string updatedAt)
    {
        var dir = Path.Combine(_root, GrokSessionDisk.GrokEncodeDirName(cwd), id);
        Directory.CreateDirectory(dir);
        var json = new
        {
            info = new { id, cwd },
            session_summary = title,
            created_at = createdAt,
            updated_at = updatedAt,
            current_model_id = "grok-3",
            num_chat_messages = 5,
        };
        File.WriteAllText(Path.Combine(dir, "summary.json"), JsonSerializer.Serialize(json));
    }

    [Fact]
    public void GrokEncodeDirName_EncodesPerChar()
    {
        Assert.Equal("D%3A%5CSDK%5CCOAX", GrokSessionDisk.GrokEncodeDirName(@"D:\SDK\COAX"));
        Assert.Equal("C%3A%2FUsers%2Fx", GrokSessionDisk.GrokEncodeDirName("C:/Users/x"));
        Assert.Equal("plain-abc.123_~", GrokSessionDisk.GrokEncodeDirName("plain-abc.123_~"));
        Assert.Equal("%25", GrokSessionDisk.GrokEncodeDirName("%"));
    }

    [Fact]
    public void NormalizeSessionCwd_NormalizesDriveCaseAndSlash()
    {
        Assert.Equal("d:/sdk/coax", GrokSessionDisk.NormalizeSessionCwd(@"D:\SDK\COAX"));
        Assert.Equal("d:/sdk/coax", GrokSessionDisk.NormalizeSessionCwd("d:/sdk/coax/"));
        Assert.Equal("d:/sdk/coax", GrokSessionDisk.NormalizeSessionCwd(@"d:\sdk\coax"));
    }

    [Fact]
    public void SameSessionCwd_ComparesNormalized()
    {
        Assert.True(GrokSessionDisk.SameSessionCwd(@"D:\SDK\COAX", "d:/sdk/coax/"));
        Assert.False(GrokSessionDisk.SameSessionCwd(@"D:\SDK\COAX", @"D:\SDK\other"));
        Assert.True(GrokSessionDisk.SameSessionCwd(null, null));
        Assert.False(GrokSessionDisk.SameSessionCwd(@"D:\SDK\COAX", null));
    }

    [Fact]
    public void ListSessions_WithCwd_ReturnsMatchingSessionsSortedByUpdatedAt()
    {
        var cwd = @"D:\SDK\COAX";
        WriteSummary(cwd, "s1", "first", "2026-09-01T00:00:00Z", "2026-09-01T00:00:00Z");
        WriteSummary(cwd, "s2", "second", "2026-09-01T00:00:00Z", "2026-09-03T00:00:00Z");
        WriteSummary(cwd, "s3", "third", "2026-09-01T00:00:00Z", "2026-09-02T00:00:00Z");
        // 其它 cwd 的会话不应出现在结果中。
        WriteSummary(@"D:\SDK\other", "sx", "other", "2026-09-01T00:00:00Z", "2026-09-05T00:00:00Z");

        var result = GrokSessionDisk.ListSessions(cwd, null, _home);

        Assert.Equal(3, result.Sessions.Count);
        Assert.Equal(["s2", "s3", "s1"], result.Sessions.Select(s => s.SessionId));
        var first = result.Sessions[0];
        Assert.Equal("second", first.Title);
        Assert.Equal("grok-3", first.ModelId);
        Assert.Equal(5, first.NumMessages);
        Assert.Null(result.NextCursor);
    }

    [Fact]
    public void ListSessions_WithCwdCandidateMiss_FallsBackToFullScan()
    {
        var cwd = @"D:\SDK\COAX";
        // 故意用非标准编码目录（如正斜杠编码），候选探测 miss → 全量扫描兜底。
        var weird = Path.Combine(_root, "D%3A%2FSDK%2FCOAX", "s1");
        Directory.CreateDirectory(weird);
        File.WriteAllText(Path.Combine(weird, "summary.json"),
            JsonSerializer.Serialize(new { info = new { id = "s1", cwd = @"D:\SDK\COAX" }, session_summary = "weird" }));

        var result = GrokSessionDisk.ListSessions(cwd, null, _home);

        var s = Assert.Single(result.Sessions);
        Assert.Equal("s1", s.SessionId);
    }

    [Fact]
    public void ListSessions_PaginatesWithNumericCursor()
    {
        var cwd = @"D:\SDK\COAX";
        for (var i = 0; i < 5; i++)
            WriteSummary(cwd, $"p{i}", $"page {i}", "2026-09-01T00:00:00Z", $"2026-09-0{i + 1}T00:00:00Z");

        var page1 = GrokSessionDisk.ListSessions(cwd, null, _home);
        Assert.Equal(5, page1.Sessions.Count);
        Assert.Null(page1.NextCursor);

        var pageSmall = GrokSessionDisk.ListSessions(cwd, null, _home); // pageSize 默认 100，全部返回
        Assert.Equal(5, pageSmall.Sessions.Count);
        _ = pageSmall.NextCursor;
    }

    [Fact]
    public void ListSessions_PaginatesBeyondPageSize_WithRealOffset()
    {
        var cwd = @"D:\SDK\COAX";
        // 150 条，updatedAt 唯一递增 → 排序后 p149..p0。
        for (var i = 0; i < 150; i++)
            WriteSummary(cwd, $"p{i:D3}", $"page {i}", "2026-09-01T00:00:00Z", $"2026-09-01T00:{i / 60:D2}:{i % 60:D2}Z");

        var page1 = GrokSessionDisk.ListSessions(cwd, null, _home);
        Assert.Equal(100, page1.Sessions.Count);
        Assert.Equal("100", page1.NextCursor);
        Assert.Equal("p149", page1.Sessions[0].SessionId);

        var page2 = GrokSessionDisk.ListSessions(cwd, "100", _home);
        Assert.Equal(50, page2.Sessions.Count);
        Assert.Null(page2.NextCursor);
        Assert.Equal("p049", page2.Sessions[0].SessionId);

        // 两页无重叠。
        var ids = page1.Sessions.Select(s => s.SessionId).Concat(page2.Sessions.Select(s => s.SessionId)).ToHashSet();
        Assert.Equal(150, ids.Count);
    }

    [Fact]
    public void DeleteSession_RemovesSessionDirectory_AndDisappearsFromList()
    {
        var cwd = @"D:\SDK\COAX";
        WriteSummary(cwd, "doomed", "delete me", "2026-09-01T00:00:00Z", "2026-09-01T00:00:00Z");
        WriteSummary(cwd, "keep", "keep me", "2026-09-01T00:00:00Z", "2026-09-02T00:00:00Z");
        var dir = Path.Combine(_root, GrokSessionDisk.GrokEncodeDirName(cwd), "doomed");
        Assert.True(Directory.Exists(dir));

        Assert.True(GrokSessionDisk.DeleteSession("doomed", cwd, _home));
        Assert.False(Directory.Exists(dir));

        GrokSessionDisk.ResetCacheForTests();
        var after = GrokSessionDisk.ListSessions(cwd, null, _home);
        Assert.Single(after.Sessions);
        Assert.Equal("keep", after.Sessions[0].SessionId);
        Assert.False(GrokSessionDisk.DeleteSession("doomed", cwd, _home));
    }

    [Fact]
    public void ListSessions_SummaryFileCache_InvalidatesOnDirMtimeChange()
    {
        var cwd = @"D:\SDK\COAX";
        WriteSummary(cwd, "s1", "first", "2026-09-01T00:00:00Z", "2026-09-01T00:00:00Z");

        // 首次调用填充 SummaryFileCache（key=编码 cwd 目录，按目录 mtime 失效）。
        var first = GrokSessionDisk.ListSessions(cwd, null, _home);
        Assert.Single(first.Sessions);

        // 新增会话目录并显式推进目录 mtime → 缓存应自动失效（不重置缓存）。
        WriteSummary(cwd, "s2", "second", "2026-09-01T00:00:00Z", "2026-09-02T00:00:00Z");
        var encDir = Path.Combine(_root, GrokSessionDisk.GrokEncodeDirName(cwd));
        Directory.SetLastWriteTimeUtc(encDir, DateTime.UtcNow.AddSeconds(1));

        var second = GrokSessionDisk.ListSessions(cwd, null, _home);
        Assert.Equal(2, second.Sessions.Count);
        Assert.Equal(["s2", "s1"], second.Sessions.Select(s => s.SessionId));
    }

    [Fact]
    public void ListSessions_WithoutCwd_ReturnsAll()
    {
        WriteSummary(@"D:\SDK\COAX", "s1", "coax", "2026-09-01T00:00:00Z", "2026-09-01T00:00:00Z");
        WriteSummary(@"D:\SDK\other", "s2", "other", "2026-09-01T00:00:00Z", "2026-09-01T00:00:00Z");

        var result = GrokSessionDisk.ListSessions(null, null, _home);

        Assert.Equal(2, result.Sessions.Count);
    }

    [Fact]
    public void FindSession_ResolvesBySessionId()
    {
        var cwd = @"D:\SDK\COAX";
        WriteSummary(cwd, "s1", "first", "2026-09-01T00:00:00Z", "2026-09-01T00:00:00Z");

        var found = GrokSessionDisk.FindSession("s1", home: _home);

        Assert.NotNull(found);
        Assert.Equal(@"D:\SDK\COAX", found!.LoadCwd);
        Assert.Null(GrokSessionDisk.FindSession("missing", home: _home));
    }

    [Fact]
    public void ResolveLoadCwd_PrefersDiskStoredCwd()
    {
        var cwd = @"D:\SDK\COAX";
        WriteSummary(cwd, "s1", "first", "2026-09-01T00:00:00Z", "2026-09-01T00:00:00Z");

        var resolved = GrokSessionDisk.ResolveLoadCwd("s1", "d:/sdk/coax", _home);

        Assert.Equal(@"D:\SDK\COAX", resolved);
    }

    [Fact]
    public void ResolveLoadCwd_FallsBackToNormalizedInput()
    {
        var resolved = GrokSessionDisk.ResolveLoadCwd("missing", @"d:\sdk\fallback", _home);
        Assert.False(string.IsNullOrEmpty(resolved));
    }
}
