using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>B3-3（C-15）：GrokTranscriptLog 释放路径（句柄 / CTS / 索引任务）与长度探针。</summary>
[Collection("hibernation-serial")]
public sealed class GrokTranscriptLogDisposeTests
{
    private static readonly string Cwd = Path.Combine(Path.GetTempPath(), "coax-transcript-ws");

    [Fact]
    public async Task DisposeAsync_Closes_Handle_And_Is_Idempotent()
    {
        var fixture = Fixture();
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            Assert.True(log.ReadTail().Count > 0);

            await log.DisposeAsync();
            await log.DisposeAsync(); // 幂等
            log.Cancel();             // 释放后 Cancel 无副作用

            using var exclusive = new FileStream(fixture.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(exclusive.Length > 0);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Sync_Dispose_Closes_Handle()
    {
        var fixture = Fixture();
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;
            Assert.True(log.ReadTail().Count > 0);

            log.Dispose();
            log.Dispose(); // 幂等

            // 同步 Dispose 把索引观察放后台：轮询到后台扫描退出后应能独占打开。
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (true)
            {
                try
                {
                    using var exclusive = new FileStream(fixture.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    Assert.True(exclusive.Length > 0);
                    break;
                }
                catch (IOException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(20);
                }
            }
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Read_After_Dispose_Throws_Instead_Of_Reopening_Handle()
    {
        var fixture = Fixture();
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(log);
            await log!.IndexReady;

            // 数据句柄尚未因读页落地：释放后读不得静默重开句柄。
            log.Dispose();
            Assert.Throws<ObjectDisposedException>(() => log.ReadTail());

            using var exclusive = new FileStream(fixture.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(exclusive.Length > 0);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Length_Matches_FileInfo_And_Tracks_Append_And_Deleted_Throws()
    {
        var fixture = Fixture();
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        var log = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
        try
        {
            Assert.NotNull(log);
            Assert.Equal(new FileInfo(fixture.File).Length, log!.Length);

            File.AppendAllText(fixture.File, Line("appended") + "\n", new UTF8Encoding(false));
            Assert.Equal(new FileInfo(fixture.File).Length, log.Length);

            // 未打开数据句柄前删除档案：长度探针必须抛 FileNotFoundException（与既有读尾失败口径一致）。
            File.Delete(fixture.File);
            Assert.Throws<FileNotFoundException>(() => log.Length);
        }
        finally
        {
            if (log is not null) log.Dispose();
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Retire_Replaced_Runtime_Releases_Transcript_Handle()
    {
        var fixture = Fixture();
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "retire",
                Session = new GrokSession(new GrokSessionOptions { Cwd = Cwd }),
            };
            runtime.Transcript = GrokTranscriptLog.Open(fixture.SessionId, Cwd);
            Assert.NotNull(runtime.Transcript);
            await runtime.Transcript!.IndexReady;
            Assert.True(runtime.Transcript.ReadTail().Count > 0);
            runtime.Rows.Add(new AssistantRow("旧行"));

            // 恢复成功退役旧 runtime：摘行并释放休眠 / 回收期为重新激活保留的档案句柄与后台索引（C-15）。
            await MainWindowViewModel.RetireReplacedRuntimeCoreAsync(runtime);

            Assert.Null(runtime.Transcript);
            Assert.True(runtime.RowsDetached);
            await WaitForExclusiveAsync(fixture.File);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    [Fact]
    public async Task Create_And_Dispose_1000_Instances_Keeps_Handles_Stable()
    {
        var fixture = Fixture();
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = fixture.Home;
        try
        {
            using (var warm = Assert.IsType<GrokTranscriptLog>(GrokTranscriptLog.Open(fixture.SessionId, Cwd)))
            {
                warm.ReadTail();
                await warm.DisposeAsync();
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var before = Process.GetCurrentProcess().HandleCount;

            for (var i = 0; i < 1000; i++)
            {
                var log = Assert.IsType<GrokTranscriptLog>(GrokTranscriptLog.Open(fixture.SessionId, Cwd));
                log.ReadTail();
                if (i % 2 == 0) await log.DisposeAsync();
                else log.Dispose();
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var after = Process.GetCurrentProcess().HandleCount;
            Assert.True(after - before < 200, $"handle count grew {before} -> {after}");
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            Cleanup(fixture.Home);
        }
    }

    private static (string Home, string SessionId, string File) Fixture()
    {
        var home = Path.Combine(Path.GetTempPath(), "coax-transcript-dispose-" + Guid.NewGuid().ToString("N"));
        var sessionId = Guid.NewGuid().ToString();
        var dir = Path.Combine(home, ".grok", "sessions", GrokSessionDisk.GrokEncodeDirName(Cwd), sessionId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sessionId, ["cwd"] = Cwd },
            ["session_summary"] = "transcript-dispose-test",
            ["updated_at"] = "2026-12-12T00:00:00Z",
            ["num_chat_messages"] = 1,
        }.ToJsonString());
        var file = Path.Combine(dir, "updates.jsonl");
        File.WriteAllText(file,
            string.Concat(Enumerable.Range(0, 12).Select(i => Line($"m{i}") + "\n")),
            new UTF8Encoding(false));
        return (home, sessionId, file);
    }

    private static string Line(string text) =>
        new JsonObject
        {
            ["timestamp"] = 1,
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = "s",
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "agent_message_chunk",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                },
            },
        }.ToJsonString();

    private static async Task WaitForExclusiveAsync(string file)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (true)
        {
            try
            {
                using var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Assert.True(exclusive.Length > 0);
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
        }
    }

    private static void Cleanup(string home)
    {
        try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 测试清理 */ }
    }
}
