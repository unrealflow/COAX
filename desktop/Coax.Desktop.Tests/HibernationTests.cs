using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 进程级专用字节读数：并行用例的分配会串进 before/after 差值，本组独占运行。
/// </summary>
[CollectionDefinition("hibernation-serial", DisableParallelization = true)]
public sealed class HibernationSerialCollection
{
}

/// <summary>
/// F7: hibernation releases the transcript (no second copy on disk), wake reloads the tail page
/// from the Grok source file, restores the draft, and the release shows up as a managed-heap drop.
/// </summary>
[Collection("hibernation-serial")]
public sealed class HibernationTests
{
    [Fact]
    public void Release_DropsRows_AndWakeMarksRestored()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "hib-1",
            Session = null!,
        };
        runtime.Rows.Add(new UserRow("问题"));
        runtime.Rows.Add(new AssistantRow("回答"));

        runtime.ReleaseTranscriptForHibernation();

        Assert.True(runtime.HibernationReleased);
        Assert.Equal(2, runtime.HibernationReleasedRows);
        Assert.Empty(runtime.Rows);

        runtime.MarkTranscriptRestored();
        Assert.False(runtime.HibernationReleased);
    }

    /// <summary>
    /// F7 验收：释放后行集合为空、托管堆下降（约 9.8 MB 正文）。历史只有源文件一份，
    /// 释放不再等待额外写入，也不落第二份正文。
    /// </summary>
    [Fact]
    public void Release_DropsHeapWithoutArchive()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "hib-heap",
            Session = null!,
        };
        // 驻留一段真实体量的正文：正文驻留托管堆，释放后才能看到托管堆下降。
        var line = new string('x', 8 * 1024);
        for (var i = 0; i < 1200; i++) runtime.Rows.Add(new AssistantRow($"{i:D4} {line}"));
        Assert.True(runtime.Rows.Count >= 1200);

        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        var privateBefore = MemoryGuard.PrivateMb;
        HibernationService.Enter("hib-heap", "draft");
        runtime.ReleaseTranscriptForHibernation();
        Assert.Empty(runtime.Rows);

        for (var i = 0; i < 3; i++)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        var heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        Console.WriteLine($"F7 privateMb={privateBefore}->{MemoryGuard.PrivateMb} " +
                          $"heapMb={heapBefore / (1024 * 1024)}->{heapAfter / (1024 * 1024)}");
        Assert.True(heapBefore - heapAfter >= 6 * 1024 * 1024,
            $"managed heap must drop: before={heapBefore} after={heapAfter}");
        HibernationService.Wake();
    }

    /// <summary>
    /// F7 验收：真实源文件（updates.jsonl）重载 400 行。唤醒走
    /// <see cref="MainWindowViewModel.RestoreAfterHibernationAsync"/> + 「显示更早」，
    /// 从源文件尾部重读被释放的那一页并放回草稿。全程不落第二份正文。
    /// </summary>
    [Fact]
    public async Task WakeFromHibernation_ReloadsFromTranscriptSource()
    {
        var home = Path.Combine(Path.GetTempPath(), "coax-hib-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(Path.GetTempPath(), "coax-hib-ws");
        var sessionId = Guid.NewGuid().ToString();
        var sessionDir = Path.Combine(home, ".grok", "sessions",
            GrokSessionDisk.GrokEncodeDirName(cwd), sessionId);
        Directory.CreateDirectory(sessionDir);
        File.WriteAllText(Path.Combine(sessionDir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sessionId, ["cwd"] = cwd },
            ["session_summary"] = "hibernation",
            ["updated_at"] = "2026-12-12T00:00:00Z",
            ["num_chat_messages"] = 420,
        }.ToJsonString());
        WriteUpdates(Path.Combine(sessionDir, "updates.jsonl"), sessionId, turns: 210);

        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = home;
        try
        {
            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "hib-source",
                Session = null!,
            };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = GrokTranscriptLog.Open(sessionId, cwd);
            Assert.NotNull(runtime.Transcript);
            await runtime.Transcript!.IndexReady;

            // 首屏：从源文件尾部读一页（与产品载入同一条 Reveal 路径）。
            runtime.TranscriptCursor = runtime.Transcript.Length;
            await stream.LoadEarlierCommand.ExecuteAsync(null);
            var rows = runtime.Rows.Count;
            Assert.Equal(SessionRuntime.MaxRows, rows);
            Assert.True(runtime.Rows.All(r => r.FromTranscript));
            await runtime.Transcript.EnsureIndexedAsync();

            // 释放前留档：目录文件集合 + 源文件哈希 + 逐行内容。
            var filesBefore = SnapshotFiles(sessionDir);
            var sourceHash = HashFile(Path.Combine(sessionDir, "updates.jsonl"));
            var rowsBefore = SnapshotRows(runtime);

            var snapshot = HibernationService.Enter("hib-source", "draft from hibernation");
            runtime.ReleaseTranscriptForHibernation();
            stream.ForgetDisplaySnapshot(runtime);
            Assert.Equal(rows, runtime.HibernationReleasedRows);
            Assert.Empty(runtime.Rows);
            Assert.True(snapshot.PrivateMb >= 0);

            // 释放不落第二份正文：目录文件集合与源文件字节不变（仅允许既有 sidecar 原样保留）。
            Assert.Equal(filesBefore, SnapshotFiles(sessionDir));
            Assert.Equal(sourceHash, HashFile(Path.Combine(sessionDir, "updates.jsonl")));

            // 唤醒：与 WakeFromHibernationCommand 共用 RestoreAfterHibernationAsync。
            var draft = await MainWindowViewModel.RestoreAfterHibernationAsync(runtime,
                () => stream.LoadEarlierCommand.ExecuteAsync(null));

            Assert.Equal("draft from hibernation", draft);
            Assert.Equal(SessionRuntime.MaxRows, runtime.Rows.Count);
            Assert.True(runtime.Rows.All(r => r.FromTranscript));
            Assert.False(runtime.HibernationReleased);
            Assert.False(HibernationService.IsHibernating);

            // 唤醒同样不新增正文副本，源文件字节不变；行内容与释放前逐行一致。
            Assert.Equal(filesBefore, SnapshotFiles(sessionDir));
            Assert.Equal(sourceHash, HashFile(Path.Combine(sessionDir, "updates.jsonl")));
            Assert.Equal(rowsBefore, SnapshotRows(runtime));
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    /// <summary>会话目录下每个文件的相对路径 + 内容哈希（证明没有新增正文副本）。</summary>
    private static Dictionary<string, string> SnapshotFiles(string sessionDir) =>
        Directory.GetFiles(sessionDir, "*", SearchOption.AllDirectories)
            .Select(path => (Path.GetRelativePath(sessionDir, path), HashFile(path)))
            .OrderBy(pair => pair.Item1, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal);

    private static string HashFile(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>逐行身份 / 顺序 / 正文快照：唤醒后必须与释放前完全一致。</summary>
    private static List<string> SnapshotRows(SessionRuntime runtime) =>
        runtime.Rows.Select(row => row switch
        {
            UserRow user => $"user:{user.Text}",
            AssistantRow assistant => $"assistant:{assistant.Text}",
            ThoughtRow thought => $"thought:{thought.Text}",
            _ => row.GetType().Name,
        }).ToList();

    /// <summary>写 420 条会话更新（user / agent 交替）：每两行一条消息，正文合计留在 LiveChars 预算内。</summary>
    private static void WriteUpdates(string path, string sessionId, int turns)
    {
        var text = new string('h', 2100);
        var sb = new StringBuilder();
        for (var i = 0; i < turns; i++)
        {
            Emit(sb, sessionId, new JsonObject
            {
                ["sessionUpdate"] = "user_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"{i:D3} {text}" },
            });
            Emit(sb, sessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"{i:D3} {text}" },
            });
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void Emit(StringBuilder sb, string sessionId, JsonObject update) =>
        sb.Append(new JsonObject
        {
            ["timestamp"] = 1,
            ["method"] = "session/update",
            ["params"] = new JsonObject { ["sessionId"] = sessionId, ["update"] = update },
        }.ToJsonString()).Append('\n');
}
