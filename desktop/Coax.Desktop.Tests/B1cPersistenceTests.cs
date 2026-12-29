using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Persistence;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B1-C / B1-4（P-02..P-05）：AtomicFile 底座、PersistStore、LayoutStore / SessionArchiveStore /
/// TerminalRestoreStore / SuperagentStore 的锁内读改写、损坏隔离与重建。
/// </summary>
public sealed class B1cPersistenceTests : IDisposable
{
    private readonly string _root;
    private readonly string? _previousHome;
    private readonly string _home;

    public B1cPersistenceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-b1c-persist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        _home = Path.Combine(_root, "home");
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("CHATACP_HOME", _home);
    }

    public void Dispose()
    {
        AtomicFile.AfterWriteForTest = null;
        AtomicFile.BeforeMoveAttemptForTest = null;
        Environment.SetEnvironmentVariable("CHATACP_HOME", _previousHome);
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    // ─────────────────────────── AtomicFile ───────────────────────────

    [Fact]
    public async Task AtomicFile_Bytes_Stream_And_Async_Overloads_Leave_No_Temp()
    {
        var dir = Path.Combine(_root, "atomic");
        Directory.CreateDirectory(dir);

        var bytesPath = Path.Combine(dir, "a.bin");
        AtomicFile.WriteAllBytes(bytesPath, [1, 2, 3]);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(bytesPath));

        var streamPath = Path.Combine(dir, "b.bin");
        using (var source = new MemoryStream([4, 5, 6, 7]))
            AtomicFile.Write(streamPath, source);
        Assert.Equal([4, 5, 6, 7], File.ReadAllBytes(streamPath));

        var asyncPath = Path.Combine(dir, "c.txt");
        await AtomicFile.WriteAllTextAsync(asyncPath, "异步内容");
        Assert.Equal("异步内容", File.ReadAllText(asyncPath, new UTF8Encoding(false)));

        await AtomicFile.WriteAllBytesAsync(Path.Combine(dir, "d.bin"), [8, 9]);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
    }

    [Fact]
    public void AtomicFile_MoveFailure_Keeps_Old_Content_And_Removes_Temp()
    {
        var path = Path.Combine(_root, "fail-move.txt");
        AtomicFile.WriteAllText(path, "old");
        try
        {
            AtomicFile.BeforeMoveAttemptForTest = _ => throw new IOException("injected move failure");
            var ex = Record.Exception(() => AtomicFile.WriteAllText(path, "new"));
            Assert.NotNull(ex);
            Assert.Contains("injected", ex!.Message);
        }
        finally
        {
            AtomicFile.BeforeMoveAttemptForTest = null;
        }
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
    }

    [Fact]
    public void Acquire_Records_Holder_Info_And_Timeout_Message_Names_Lock()
    {
        var path = Path.Combine(_root, "locked.json");
        using (AtomicFile.Acquire(path, TimeSpan.FromSeconds(1)))
        {
            string holder;
            using (var stream = new FileStream(path + ".lock", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream))
                holder = reader.ReadToEnd();
            Assert.Contains("pid=", holder);
            Assert.Contains("name=", holder);
            Assert.Contains("at=", holder);

            var ex = Assert.Throws<TimeoutException>(() => AtomicFile.Acquire(path, TimeSpan.FromMilliseconds(80)));
            Assert.Contains(path + ".lock", ex.Message);
            Assert.Contains("pid=", ex.Message);
        }
        using var again = AtomicFile.Acquire(path, TimeSpan.FromMilliseconds(500));
        Assert.NotNull(again);
    }

    // ─────────────────────────── PersistStore ───────────────────────────

    private static JsonObject Parse(string text) => PersistStore.ParseJsonObject(text);
    private static long GetRev(JsonObject root) => PersistStore.GetJsonRev(root);
    private static string Serialize(JsonObject root, long rev) => PersistStore.SerializeJson(root, rev);

    [Fact]
    public void PersistStore_Load_Reports_Three_States_And_Quarantines_Corrupt()
    {
        var path = Path.Combine(_root, "store.json");

        var missing = PersistStore.Load(path, Parse, static () => new JsonObject { ["fresh"] = true });
        Assert.Equal(PersistLoadStatus.Missing, missing.Status);
        Assert.True(missing.Value["fresh"]!.GetValue<bool>());
        Assert.Null(missing.QuarantinedPath);

        File.WriteAllText(path, "{\"__rev\":2,\"a\":1}");
        var ok = PersistStore.Load(path, Parse, static () => new JsonObject());
        Assert.Equal(PersistLoadStatus.Ok, ok.Status);
        Assert.Equal(2, ok.Value["__rev"]!.GetValue<long>());
        Assert.Equal(1, ok.Value["a"]!.GetValue<int>());

        File.WriteAllText(path, "{ not json");
        var corrupt = PersistStore.Load(path, Parse, static () => new JsonObject());
        Assert.Equal(PersistLoadStatus.Corrupt, corrupt.Status);
        Assert.NotNull(corrupt.QuarantinedPath);
        Assert.True(File.Exists(corrupt.QuarantinedPath));
        Assert.Equal("{ not json", File.ReadAllText(corrupt.QuarantinedPath!));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void PersistStore_Mutate_Quarantines_Corrupt_And_Rebuilds()
    {
        var path = Path.Combine(_root, "rebuild.json");
        File.WriteAllText(path, "{ broken");
        var value = PersistStore.Mutate(path, Parse, static () => new JsonObject(),
            root => { root["rebuilt"] = true; return root; }, Serialize, GetRev);

        Assert.True(value["rebuilt"]!.GetValue<bool>());
        Assert.Equal(1, value["__rev"]!.GetValue<long>());
        Assert.Single(Directory.GetFiles(_root, "rebuild.json.corrupt-*"));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void PersistStore_Mutate_Retries_On_Rev_Conflict_And_Merges()
    {
        var path = Path.Combine(_root, "conflict.json");
        File.WriteAllText(path, "{\"__rev\":1,\"base\":1}");
        var attempts = 0;
        var result = PersistStore.Mutate(path, Parse, static () => new JsonObject(), root =>
        {
            if (attempts++ == 0)
            {
                // 模拟非协作写入者在 mutate 期间把磁盘改成 rev=2。
                File.WriteAllText(path, "{\"__rev\":2,\"base\":1,\"other\":2}");
            }
            root["mine"] = 3;
            return root;
        }, Serialize, GetRev);

        Assert.Equal(2, attempts);
        Assert.Equal(3, result["mine"]!.GetValue<int>());
        Assert.Equal(2, result["other"]!.GetValue<int>());
        Assert.Equal(3, result["__rev"]!.GetValue<long>());
    }

    [Fact]
    public void PersistStore_Mutate_WriteFailure_Throws_And_Keeps_Old_Content()
    {
        var path = Path.Combine(_root, "write-fail.json");
        File.WriteAllText(path, "{\"__rev\":1,\"keep\":true}");
        try
        {
            AtomicFile.BeforeMoveAttemptForTest = _ => throw new IOException("injected move failure");
            var ex = Assert.ThrowsAny<IOException>(() => PersistStore.Mutate(path, Parse,
                static () => new JsonObject(),
                root => { root["changed"] = true; return root; }, Serialize, GetRev));
            Assert.Contains("injected", ex.Message);
        }
        finally
        {
            AtomicFile.BeforeMoveAttemptForTest = null;
        }
        Assert.Equal("{\"__rev\":1,\"keep\":true}", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
    }

    [Fact]
    public async Task PersistStore_Concurrent_Mutate_Merges_All_Changes()
    {
        var path = Path.Combine(_root, "concurrent.json");
        // 50 个写者串行过锁，慢 runner 上排队会超过默认 2 s，这里放宽等待；断言仍是合并完整性。
        var lockTimeout = TimeSpan.FromSeconds(30);
        var tasks = Enumerable.Range(0, 50).Select(i => Task.Run(() =>
            PersistStore.Mutate(path, Parse, static () => new JsonObject(),
                root => { root[$"k{i}"] = i; return root; }, Serialize, GetRev, maxAttempts: 5,
                lockTimeout: lockTimeout))).ToArray();
        await Task.WhenAll(tasks);

        var loaded = PersistStore.Load(path, Parse, static () => new JsonObject());
        Assert.Equal(PersistLoadStatus.Ok, loaded.Status);
        Assert.Equal(50, loaded.Value["__rev"]!.GetValue<long>());
        for (var i = 0; i < 50; i++)
            Assert.Equal(i, loaded.Value[$"k{i}"]!.GetValue<int>());
        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
    }

    // ─────────────────────────── LayoutStore ───────────────────────────

    [Fact]
    public void LayoutStore_Corrupt_Is_Quarantined_Then_Rebuilt_By_Save()
    {
        var storePath = LayoutStore.StorePath;
        File.WriteAllText(storePath, "{ broken layout");
        var loaded = LayoutStore.Load();
        Assert.True(LayoutStore.WasCorrupt);
        Assert.Equal(280, loaded.SidebarWidth);
        Assert.False(File.Exists(storePath));
        Assert.Single(Directory.GetFiles(_home, "coax-layout.json.corrupt-*"));

        loaded.SidebarWidth = 333;
        LayoutStore.Save(loaded);
        Assert.True(File.Exists(storePath));
        var reread = LayoutStore.Load();
        Assert.False(LayoutStore.WasCorrupt);
        Assert.Equal(333, reread.SidebarWidth);
        Assert.True(reread.Rev >= 1);
        var disk = JsonNode.Parse(File.ReadAllText(storePath))!.AsObject();
        Assert.True(disk["Rev"]!.GetValue<long>() >= 1);
    }

    [Fact]
    public void LayoutStore_WorkspaceKey_Normalizes_Path_Bookkeeping()
    {
        var a = Path.Combine(_root, "ws", "sub");
        var b = Path.Combine(_root, "ws", "other", "..", "sub") + Path.DirectorySeparatorChar;
        Assert.Equal(LayoutStore.WorkspaceKey(a), LayoutStore.WorkspaceKey(b));
        Assert.Equal("", LayoutStore.WorkspaceKey("  "));
    }

    // ─────────────────────────── SessionArchiveStore ───────────────────────────

    [Fact]
    public void SessionArchive_Corrupt_Is_Quarantined_And_Write_Rebuilds()
    {
        var home = Path.Combine(_root, "archive-corrupt");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, SessionArchiveStore.FileName), "{ bad");
        Assert.Empty(SessionArchiveStore.Load(home, "ws"));
        Assert.Single(Directory.GetFiles(home, SessionArchiveStore.FileName + ".corrupt-*"));

        Assert.Equal(1, SessionArchiveStore.Add(home, "ws", ["s1"]));
        Assert.Equal(["s1"], SessionArchiveStore.Load(home, "ws").ToArray());
        var disk = JsonNode.Parse(File.ReadAllText(Path.Combine(home, SessionArchiveStore.FileName)))!.AsObject();
        Assert.True(disk["__rev"]!.GetValue<long>() >= 1);
    }

    [Fact]
    public void SessionArchive_Reads_Legacy_Raw_Cwd_Bucket_And_Migrates_On_Write()
    {
        var home = Path.Combine(_root, "archive-legacy");
        Directory.CreateDirectory(home);
        var cwd = Path.Combine(_root, "legacy-ws") + Path.DirectorySeparatorChar;
        Assert.NotEqual(cwd, LayoutStore.WorkspaceKey(cwd));
        var file = new JsonObject
        {
            ["__rev"] = 1,
            [cwd] = new JsonArray(JsonValue.Create("old-1")),
        };
        File.WriteAllText(Path.Combine(home, SessionArchiveStore.FileName), file.ToJsonString());

        Assert.Equal(["old-1"], SessionArchiveStore.Load(home, cwd).ToArray());
        Assert.Equal(1, SessionArchiveStore.Add(home, cwd, ["new-1"]));
        var loaded = SessionArchiveStore.Load(home, cwd);
        Assert.Equal(["new-1", "old-1"], loaded.OrderBy(x => x).ToArray());

        var disk = JsonNode.Parse(File.ReadAllText(Path.Combine(home, SessionArchiveStore.FileName)))!.AsObject();
        Assert.Null(disk[cwd]);
        var normalized = LayoutStore.WorkspaceKey(cwd);
        Assert.NotNull(disk[normalized]);
        Assert.Equal(["new-1", "old-1"],
            disk[normalized]!.AsArray().Select(n => n!.GetValue<string>()).OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task SessionArchive_Concurrent_Add_And_Remove_Do_Not_Lose_Sessions()
    {
        var home = Path.Combine(_root, "archive-concurrent");
        Directory.CreateDirectory(home);
        // 50 个写者串行过锁，慢 runner 上排队会超过默认 2 s。
        var lockTimeout = TimeSpan.FromSeconds(30);
        var addTasks = Enumerable.Range(0, 50)
            .Select(i => Task.Run(() => SessionArchiveStore.Add(home, "ws", [$"s{i:D2}"], lockTimeout))).ToArray();
        await Task.WhenAll(addTasks);
        Assert.Equal(50, SessionArchiveStore.Load(home, "ws").Count);

        var removeTasks = Enumerable.Range(0, 25)
            .Select(i => Task.Run(() => SessionArchiveStore.Remove(home, "ws", $"s{i:D2}", lockTimeout))).ToArray();
        await Task.WhenAll(removeTasks);
        var remaining = SessionArchiveStore.Load(home, "ws");
        Assert.Equal(25, remaining.Count);
        for (var i = 25; i < 50; i++) Assert.Contains($"s{i:D2}", remaining);
        Assert.Empty(Directory.GetFiles(home, "*.tmp-*"));
    }

    [Fact]
    public void Archive_Persist_Success_Writes_And_Marks_Ok()
    {
        var home = Path.Combine(_root, "archive-ok");
        Directory.CreateDirectory(home);
        var archived = new HashSet<string>(StringComparer.Ordinal) { "s1" };
        Assert.True(MainWindowViewModel.TryPersistArchivedSessions(home, "ws", archived, ["s1"], [], out var error));
        Assert.Equal("", error);
        Assert.Equal(["s1"], SessionArchiveStore.Load(home, "ws").ToArray());
    }

    [Fact]
    public void Archive_Persist_Failure_Rolls_Back_Added_And_Removed_Ids()
    {
        var home = Path.Combine(_root, "archive-rollback");
        Directory.CreateDirectory(home);
        var archived = new HashSet<string>(StringComparer.Ordinal) { "keep", "remove-me" };
        archived.Remove("remove-me");
        using var held = AtomicFile.Acquire(Path.Combine(home, SessionArchiveStore.FileName),
            TimeSpan.FromSeconds(1));
        var ok = MainWindowViewModel.TryPersistArchivedSessions(home, "ws", archived,
            ["new-a", "new-b"], ["remove-me"], out var error);
        Assert.False(ok);
        Assert.Contains("写锁等待超时", error);
        // 回滚到调用前状态：新增的移除、移除的恢复。
        Assert.Equal(["keep", "remove-me"], archived.OrderBy(x => x).ToArray());
    }

    // ─────────────────────────── TerminalRestoreStore ───────────────────────────

    [Fact]
    public async Task TerminalRestore_Concurrent_Save_Preserves_All_Workspaces_And_No_Fixed_Tmp()
    {
        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
            TerminalRestoreStore.Save($"ws-{i}", [("终端", [$"line-{i}"])],
                TimeSpan.FromSeconds(30)))).ToArray();
        await Task.WhenAll(tasks);

        for (var i = 0; i < 20; i++)
        {
            var lines = TerminalRestoreStore.Load($"ws-{i}", 0);
            Assert.Equal([$"line-{i}"], lines);
        }
        Assert.False(File.Exists(TerminalRestoreStore.StorePath + ".tmp"));
        Assert.Empty(Directory.GetFiles(_home, "*.tmp-*"));
    }

    [Fact]
    public void TerminalRestore_Corrupt_Is_Quarantined_And_Rebuilt_With_Caps()
    {
        File.WriteAllText(TerminalRestoreStore.StorePath, "{ not json");
        Assert.Empty(TerminalRestoreStore.LoadEntries("ws"));
        Assert.Single(Directory.GetFiles(_home, "coax-terminal-restore.json.corrupt-*"));

        var many = Enumerable.Range(0, TerminalRestoreStore.MaxLines + 50)
            .Select(i => $"line-{i:D3}-" + new string('x', 100)).ToList();
        TerminalRestoreStore.Save("ws", [("终端", many)]);
        var loaded = TerminalRestoreStore.Load("ws", 0);
        Assert.Equal(TerminalRestoreStore.MaxLines, loaded.Count);
        Assert.Equal("line-050-", loaded[0][..9]);

        // 单页签字节上限：超限从头部丢，保留最近的输出。
        var huge = Enumerable.Range(0, 100).Select(i => $"{i:D3}-" + new string('y', 1990)).ToList();
        TerminalRestoreStore.Save("ws-big", [("终端", huge)]);
        var bigLoaded = TerminalRestoreStore.Load("ws-big", 0);
        Assert.True(bigLoaded.Count < 100);
        Assert.True(bigLoaded.Sum(line => line.Length * 2 + 2) <= 64 * 1024);
        Assert.EndsWith(new string('y', 1990), bigLoaded[^1]);
    }

    // ─────────────────────────── SuperagentStore ───────────────────────────

    [Fact]
    public void SuperagentStore_Quarantine_Once_And_State_Rebuild()
    {
        var dir = Path.Combine(_root, "superagent");
        var store = new SuperagentStore(dir);
        Directory.CreateDirectory(dir);
        File.WriteAllText(store.SessionPath, "{ bad json");

        var first = store.LoadSnapshot();
        var second = store.LoadSnapshot();
        Assert.True(first.IsCorrupt);
        Assert.Empty(second.Turns);
        Assert.Single(Directory.GetFiles(dir, "session.json.corrupt-*"));

        File.WriteAllText(store.StatePath, "{ bad state");
        store.MarkNotified("k1");
        Assert.True(store.HasNotified("k1"));
        Assert.Single(Directory.GetFiles(dir, "state.json.corrupt-*"));
        Assert.True(File.Exists(store.StatePath));
    }

    [Fact]
    public async Task SuperagentStore_Concurrent_Saves_Keep_File_Valid_And_Rev_Increments()
    {
        var dir = Path.Combine(_root, "superagent-concurrent");
        var store = new SuperagentStore(dir);
        var at = DateTimeOffset.UtcNow;
        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
        {
            if (i % 2 == 0)
                store.SaveSession([new SuperagentTurn($"p{i}", $"r{i}", [], at)], []);
            else
                store.SaveTurns([new SuperagentTurn($"p{i}", $"r{i}", [], at)]);
        })).ToArray();
        await Task.WhenAll(tasks);

        var root = JsonNode.Parse(File.ReadAllText(store.SessionPath))!.AsObject();
        Assert.Equal(SuperagentStore.SchemaVersion, root["v"]!.GetValue<int>());
        Assert.Equal(20, root["__rev"]!.GetValue<long>());
        Assert.Single(store.LoadTurns());
        Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
    }

    [Fact]
    public void SuperagentStore_SaveTurns_Preserves_Compactions_And_AgentSession()
    {
        var dir = Path.Combine(_root, "superagent-preserve");
        var store = new SuperagentStore(dir);
        var at = DateTimeOffset.UtcNow;
        store.SaveSession([new SuperagentTurn("p0", "r0", [], at)],
            [new SuperagentCompaction(at, "摘要", at, at, 100, 10, "m", 5)],
            "{\"agent\":1}", "model-x");
        store.SaveTurns([new SuperagentTurn("p1", "r1", [], at)]);

        var snapshot = store.LoadSnapshot();
        Assert.Single(snapshot.Compactions);
        Assert.Equal("摘要", snapshot.Compactions[0].Summary);
        Assert.Equal("{\"agent\":1}", snapshot.AgentSessionJson);
        Assert.Equal("model-x", snapshot.AgentSessionModel);
    }
}
