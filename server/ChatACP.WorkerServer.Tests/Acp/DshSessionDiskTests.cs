using System.Text;
using System.Text.Json;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;
using ZstdSharp;

namespace ChatACP.WorkerServer.Tests.Acp;

/// <summary>
/// DshSessionDisk：从 ~/.dsh/sessions 磁盘读 dsh 会话摘要
/// （sidecar 优先 / 首帧 zstd / 明文 jsonl 头部），与 dshSessionDisk.ts 语义对齐。
/// 磁盘布局：&lt;root&gt;/&lt;group&gt;/&lt;id&gt;/session.jsonl[.zstd]（+ summary.json sidecar）。
/// </summary>
public class DshSessionDiskTests : IDisposable
{
    private readonly string _home;
    private readonly string _root;

    public DshSessionDiskTests()
    {
        _home = Path.Combine(Path.GetTempPath(), "dsh-disk-test-" + Guid.NewGuid().ToString("N")[..8]);
        _root = Path.Combine(_home, ".dsh", "sessions");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch { /* 清理尽力而为 */ }
    }

    private string GroupDir(string cwd)
        => Path.Combine(_root, "--" + cwd.Replace("\\", "-").Replace(":", "-") + "--");

    private string SessionDir(string cwd, string id)
        => Path.Combine(GroupDir(cwd), id);

    private static void WritePlainLog(string dir, string sessionId, string cwd, long createdAt, string title, string firstUserText)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>
        {
            JsonSerializer.Serialize(new { type = "session", id = sessionId, cwd, createdAt }),
            JsonSerializer.Serialize(new { type = "session/title", data = new { title } }),
            JsonSerializer.Serialize(new { type = "user/message", data = new { content = firstUserText } }),
        };
        File.WriteAllLines(Path.Combine(dir, "session.jsonl"), lines);
    }

    private static void WriteZstdLog(string dir, string sessionId, string cwd, long createdAt, string title, string firstUserText)
    {
        Directory.CreateDirectory(dir);
        var header = JsonSerializer.Serialize(new { type = "session", id = sessionId, cwd, createdAt });
        var append = JsonSerializer.Serialize(new { type = "session/title", data = new { title } })
            + "\n" + JsonSerializer.Serialize(new { type = "user/message", data = new { content = firstUserText } }) + "\n";
        using var compressor = new Compressor();
        var frame1 = compressor.Wrap(Encoding.UTF8.GetBytes(header + "\n")).ToArray();
        var frame2 = compressor.Wrap(Encoding.UTF8.GetBytes(append)).ToArray();
        var combined = new byte[frame1.Length + frame2.Length];
        frame1.CopyTo(combined, 0);
        frame2.CopyTo(combined, frame1.Length);
        File.WriteAllBytes(Path.Combine(dir, "session.jsonl.zstd"), combined);
    }

    private static void SetMtime(string path, DateTime utc)
        => File.SetLastWriteTimeUtc(path, utc);

    [Fact]
    public void GetDshSessionsRoot_UsesDshHomeOrHomeDotDsh()
    {
        Assert.Equal(Path.Combine(_home, ".dsh", "sessions"), DshSessionDisk.GetDshSessionsRoot(_home));
    }

    [Fact]
    public void ListSessions_WithSidecarFresh_ReadsSidecar()
    {
        var dir = SessionDir(@"D:\SDK\COAX", "d1");
        WritePlainLog(dir, "d1", @"D:\SDK\COAX", 1700000000000, "head title", "hello world");
        SetMtime(Path.Combine(dir, "session.jsonl"), DateTime.UtcNow.AddMinutes(-10));
        // sidecar mtime >= 日志 mtime → 命中 sidecar。
        var sidecar = new { sessionId = "d1", cwd = @"D:\SDK\COAX", title = "sidecar title", createdAt = "2023-11-14T22:13:20Z", updatedAt = "2023-11-15T00:00:00Z" };
        File.WriteAllText(Path.Combine(dir, "summary.json"), JsonSerializer.Serialize(sidecar));
        SetMtime(Path.Combine(dir, "summary.json"), DateTime.UtcNow);

        var result = DshSessionDisk.ListSessions(@"D:\SDK\COAX", null, _home);

        var s = Assert.Single(result.Sessions);
        Assert.Equal("d1", s.SessionId);
        Assert.Equal("sidecar title", s.Title);
        Assert.Equal("2023-11-15T00:00:00Z", s.UpdatedAt);
    }

    [Fact]
    public void ListSessions_WithStaleSidecar_FallsBackToHead()
    {
        var dir = SessionDir(@"D:\SDK\COAX", "d1");
        WritePlainLog(dir, "d1", @"D:\SDK\COAX", 1700000000000, "head title", "hello world");
        SetMtime(Path.Combine(dir, "session.jsonl"), DateTime.UtcNow);
        // sidecar mtime < 日志 mtime → 过期，走头部解析。
        var sidecar = new { sessionId = "d1", title = "stale" };
        File.WriteAllText(Path.Combine(dir, "summary.json"), JsonSerializer.Serialize(sidecar));
        SetMtime(Path.Combine(dir, "summary.json"), DateTime.UtcNow.AddMinutes(-30));

        var result = DshSessionDisk.ListSessions(@"D:\SDK\COAX", null, _home);

        var s = Assert.Single(result.Sessions);
        Assert.Equal("d1", s.SessionId);
        Assert.Equal("head title", s.Title); // 来自头部解析而非过期 sidecar
        Assert.Equal(@"D:\SDK\COAX", s.Cwd);
        Assert.Equal("2023-11-14T22:13:20.0000000Z", s.CreatedAt);
    }

    [Fact]
    public void ListSessions_ZstdSlowPath_DecompressesFirstFrames()
    {
        var dir = SessionDir(@"D:\SDK\COAX", "dz1");
        WriteZstdLog(dir, "dz1", @"D:\SDK\COAX", 1700000000000, "zstd title", "zstd first user");
        SetMtime(Path.Combine(dir, "session.jsonl.zstd"), DateTime.UtcNow);

        var result = DshSessionDisk.ListSessions(@"D:\SDK\COAX", null, _home);

        var s = Assert.Single(result.Sessions);
        Assert.Equal("dz1", s.SessionId);
        Assert.Equal("zstd title", s.Title);
        Assert.Equal(@"D:\SDK\COAX", s.Cwd);
        Assert.Equal("2023-11-14T22:13:20.0000000Z", s.CreatedAt);
        // 慢路径自动写回 sidecar（best-effort）。
        Assert.True(File.Exists(Path.Combine(dir, "summary.json")));
    }

    [Fact]
    public void ListSessions_PlainLog_WithNoSidecar_UsesHead()
    {
        var dir = SessionDir(@"D:\SDK\COAX", "dp1");
        WritePlainLog(dir, "dp1", @"D:\SDK\COAX", 1700000000000, "plain title", "plain first user");
        SetMtime(Path.Combine(dir, "session.jsonl"), DateTime.UtcNow);

        var result = DshSessionDisk.ListSessions(@"D:\SDK\COAX", null, _home);

        var s = Assert.Single(result.Sessions);
        Assert.Equal("dp1", s.SessionId);
        Assert.Equal("plain title", s.Title);
    }

    [Fact]
    public void ListSessions_FiltersByCwd_AndSortsByUpdatedAtDesc()
    {
        var dir1 = SessionDir(@"D:\SDK\COAX", "d1");
        WritePlainLog(dir1, "d1", @"D:\SDK\COAX", 1700000000000, "first", "u1");
        SetMtime(Path.Combine(dir1, "session.jsonl"), DateTime.UtcNow.AddMinutes(-5));

        var dir2 = SessionDir(@"D:\SDK\COAX", "d2");
        WritePlainLog(dir2, "d2", @"D:\SDK\COAX", 1700000000000, "second", "u2");
        SetMtime(Path.Combine(dir2, "session.jsonl"), DateTime.UtcNow);

        // 其它 cwd 的会话不应出现。
        var other = SessionDir(@"D:\SDK\other", "dx");
        WritePlainLog(other, "dx", @"D:\SDK\other", 1700000000000, "other", "ux");

        var result = DshSessionDisk.ListSessions(@"D:\SDK\COAX", null, _home);

        Assert.Equal(2, result.Sessions.Count);
        Assert.Equal(["d2", "d1"], result.Sessions.Select(s => s.SessionId));
    }

    [Fact]
    public void ListSessions_WithoutCwd_ReturnsAllGroups()
    {
        var dir1 = SessionDir(@"D:\SDK\COAX", "d1");
        WritePlainLog(dir1, "d1", @"D:\SDK\COAX", 1700000000000, "first", "u1");
        var other = SessionDir(@"D:\SDK\other", "dx");
        WritePlainLog(other, "dx", @"D:\SDK\other", 1700000000000, "other", "ux");

        var result = DshSessionDisk.ListSessions(null, null, _home);

        Assert.Equal(2, result.Sessions.Count);
    }

    [Fact]
    public void ListSessions_PaginatesBeyondPageSize_WithRealOffset()
    {
        var cwd = @"D:\SDK\COAX";
        // 150 条，日志 mtime 唯一递增 → updatedAt 降序后 d000..d149。
        for (var i = 0; i < 150; i++)
        {
            var dir = SessionDir(cwd, $"d{i:D3}");
            WritePlainLog(dir, $"d{i:D3}", cwd, 1700000000000, $"title {i}", "u");
            SetMtime(Path.Combine(dir, "session.jsonl"), DateTime.UtcNow.AddMinutes(-i));
        }

        var page1 = DshSessionDisk.ListSessions(cwd, null, _home);
        Assert.Equal(100, page1.Sessions.Count);
        Assert.Equal("100", page1.NextCursor);
        Assert.Equal("d000", page1.Sessions[0].SessionId);

        var page2 = DshSessionDisk.ListSessions(cwd, "100", _home);
        Assert.Equal(50, page2.Sessions.Count);
        Assert.Null(page2.NextCursor);
        Assert.Equal("d100", page2.Sessions[0].SessionId);

        // 两页无重叠。
        var ids = page1.Sessions.Select(s => s.SessionId).Concat(page2.Sessions.Select(s => s.SessionId)).ToHashSet();
        Assert.Equal(150, ids.Count);
    }
}
