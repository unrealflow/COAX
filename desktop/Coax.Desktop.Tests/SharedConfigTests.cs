using System;
using System.IO;
using System.Threading;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// <see cref="SharedConfig"/>（P-01）：用 <c>CHATACP_HOME</c> 重定向到临时 home，
/// 覆盖缺失创建、损坏隔离拒绝写盘、锁内重读重放合并与 .bak 口径。
/// </summary>
public sealed class SharedConfigTests : IDisposable
{
    private readonly string? _previousHome;
    private readonly string _home;

    public SharedConfigTests()
    {
        _previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        _home = Path.Combine(Path.GetTempPath(), "coax-shared-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable("CHATACP_HOME", _home);
    }

    public void Dispose()
    {
        SharedConfig.AgentsCacheEnabledForTest = true;
        Environment.SetEnvironmentVariable("CHATACP_HOME", _previousHome);
        try { Directory.Delete(_home, true); } catch (Exception) { /* 测试清理 */ }
    }

    private string PathOf(string name) => Path.Combine(_home, name);

    [Fact]
    public void Missing_File_Loads_Empty_And_Save_Creates()
    {
        var path = PathOf("agents.json");
        var config = SharedConfig.Load("agents.json");
        Assert.False(config.IsCorrupt);
        Assert.Null(config.QuarantinedPath);
        Assert.Empty(config.Root);

        var revisionBefore = SharedConfig.Revision;
        config.Set(JsonValue.Create("v1"), "demo", "value");
        Assert.True(config.Save());
        Assert.True(SharedConfig.Revision > revisionBefore);
        Assert.True(File.Exists(path));

        var disk = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal("v1", disk["demo"]!["value"]!.GetValue<string>());
        Assert.Equal("v1", SharedConfig.Load("agents.json").GetString("demo", "value"));
    }

    [Fact]
    public void Corrupt_Json_Is_Quarantined_And_Save_Refuses_To_Overwrite()
    {
        var path = PathOf("agents.json");
        var bakPath = path + ".bak";
        File.WriteAllText(path, "{ broken json");
        File.WriteAllText(bakPath, "{\"sentinel\":true}");

        var config = SharedConfig.Load("agents.json");
        Assert.True(config.IsCorrupt);
        Assert.NotNull(config.QuarantinedPath);
        Assert.True(File.Exists(config.QuarantinedPath));
        Assert.Equal("{ broken json", File.ReadAllText(config.QuarantinedPath!));
        Assert.False(File.Exists(path));
        Assert.Empty(config.Root);

        config.Set(JsonValue.Create("x"), "demo", "value");
        var revisionBefore = SharedConfig.Revision;
        Assert.False(config.Save());
        Assert.NotNull(config.LastSaveError);
        Assert.Contains(config.QuarantinedPath!, config.LastSaveError!);
        Assert.Contains("quarantined", config.SaveFailureText);
        Assert.Equal(revisionBefore, SharedConfig.Revision);
        Assert.False(File.Exists(path));
        Assert.Equal("{\"sentinel\":true}", File.ReadAllText(bakPath));
    }

    [Fact]
    public void NonObject_Json_Is_Treated_As_Corrupt()
    {
        var path = PathOf("auto-continue.json");
        File.WriteAllText(path, "[]");

        var config = SharedConfig.Load("auto-continue.json");
        Assert.True(config.IsCorrupt);
        Assert.NotNull(config.QuarantinedPath);
        Assert.Equal("[]", File.ReadAllText(config.QuarantinedPath!));
        Assert.False(File.Exists(path));

        config.Set(JsonValue.Create(true), "enabled");
        Assert.False(config.Save());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Unreadable_Or_Unquarantinable_File_Refuses_Overwrite()
    {
        var path = PathOf("agents.json");
        File.WriteAllText(path, "{ broken json");
        // 持有读共享句柄（不允许 Delete）：Load 能读、解析失败后 TryQuarantine 的换名会失败。
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var config = SharedConfig.Load("agents.json");
            Assert.True(config.IsCorrupt);
            Assert.Null(config.QuarantinedPath);
            config.Set(JsonValue.Create("x"), "demo", "value");
            Assert.False(config.Save());
            Assert.True(File.Exists(path));
        }
        Assert.Equal("{ broken json", File.ReadAllText(path));
    }

    [Fact]
    public void Two_Instances_Saving_Different_Keys_Are_Merged()
    {
        var a = SharedConfig.Load("agents.json");
        var b = SharedConfig.Load("agents.json");
        a.Set(JsonValue.Create(1), "ownerA", "n");
        b.Set(JsonValue.Create(2), "ownerB", "n");

        Assert.True(a.Save());
        Assert.True(b.Save());

        var disk = JsonNode.Parse(File.ReadAllText(PathOf("agents.json")))!.AsObject();
        Assert.Equal(1, disk["ownerA"]!["n"]!.GetValue<int>());
        Assert.Equal(2, disk["ownerB"]!["n"]!.GetValue<int>());
    }

    [Fact]
    public void Update_Replays_Against_Latest_Disk_Root()
    {
        var a = SharedConfig.Load("agents.json");
        var other = SharedConfig.Load("agents.json");
        other.Set(JsonValue.Create("keep"), "external", "k");
        Assert.True(other.Save());

        // a 在 other 写盘之前 Load：旧根里没有 external，锁内重读后仍应保留。
        a.Update(root =>
        {
            if (root["mine"] is not JsonObject obj)
            {
                obj = new JsonObject();
                root["mine"] = obj;
            }
            obj["x"] = 5;
            root["mine"] = obj;
        });
        Assert.True(a.Save());

        var disk = JsonNode.Parse(File.ReadAllText(PathOf("agents.json")))!.AsObject();
        Assert.Equal("keep", disk["external"]!["k"]!.GetValue<string>());
        Assert.Equal(5, disk["mine"]!["x"]!.GetValue<int>());
    }

    [Fact]
    public void Remove_Is_Replayed_And_Bak_Keeps_Previous_File()
    {
        var first = SharedConfig.Load("agents.json");
        first.Set(JsonValue.Create("one"), "section", "keep");
        first.Set(JsonValue.Create("two"), "section", "drop");
        Assert.True(first.Save());

        var second = SharedConfig.Load("agents.json");
        second.Remove("section", "drop");
        Assert.True(second.Save());

        var disk = JsonNode.Parse(File.ReadAllText(PathOf("agents.json")))!.AsObject();
        Assert.Equal("one", disk["section"]!["keep"]!.GetValue<string>());
        Assert.Null(disk["section"]!["drop"]);

        var bak = JsonNode.Parse(File.ReadAllText(PathOf("agents.json") + ".bak"))!.AsObject();
        Assert.Equal("two", bak["section"]!["drop"]!.GetValue<string>());
    }

    [Fact]
    public void Lock_Timeout_Reports_Failure_And_Keeps_Disk_Untouched()
    {
        var path = PathOf("agents.json");
        var config = SharedConfig.Load("agents.json");
        config.Set(JsonValue.Create("v"), "demo", "value");
        using (var lockFile = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                   FileShare.None))
        {
            Assert.False(config.Save());
            Assert.Contains("Timed out acquiring the config write lock", config.LastSaveError!);
        }
        Assert.False(File.Exists(path));
        Assert.True(config.Save());
        Assert.Null(config.LastSaveError);
    }

    [Fact]
    public void Corrupt_Disk_At_Save_Time_Is_Quarantined_Before_Write()
    {
        var path = PathOf("agents.json");
        var config = SharedConfig.Load("agents.json");
        File.WriteAllText(path, "not json");

        config.Set(JsonValue.Create("x"), "demo", "value");
        Assert.True(config.Save());
        var quarantined = Directory.GetFiles(_home, "agents.json.corrupt-*");
        Assert.Single(quarantined);
        Assert.Equal("not json", File.ReadAllText(quarantined[0]));
        var disk = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal("x", disk["demo"]!["value"]!.GetValue<string>());
    }

    [Fact]
    public void Corrupt_Disk_At_Save_Time_With_Failed_Quarantine_Refuses_Write()
    {
        var path = PathOf("agents.json");
        var config = SharedConfig.Load("agents.json");
        File.WriteAllText(path, "not json");
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            config.Set(JsonValue.Create("x"), "demo", "value");
            Assert.False(config.Save());
        }
        Assert.Equal("not json", File.ReadAllText(path));
    }

    [Fact]
    public void AgentsReadOnly_Caches_Root_And_Sees_External_Changes()
    {
        var path = PathOf("agents.json");
        File.WriteAllText(path, "{\"ui\":{\"enabled\":true}}");
        var root1 = SharedConfig.AgentsReadOnly.Root;
        Assert.True(SharedConfig.AgentsReadOnly.GetBool("ui", "enabled"));
        Assert.Same(root1, SharedConfig.AgentsReadOnly.Root);

        // 外部改盘（长度变化）：缓存键变化后可见新值。
        File.WriteAllText(path, "{\"ui\":{\"enabled\":false,\"extra\":\"changed-length\"}}");
        Assert.False(SharedConfig.AgentsReadOnly.GetBool("ui", "enabled"));
        Assert.NotSame(root1, SharedConfig.AgentsReadOnly.Root);
    }

    [Fact]
    public void Agents_Returns_Independent_Clone_And_Save_Invalidates_Cache()
    {
        var path = PathOf("agents.json");
        File.WriteAllText(path, "{\"ui\":{\"enabled\":true}}");
        Assert.True(SharedConfig.AgentsReadOnly.GetBool("ui", "enabled"));

        var writer = SharedConfig.Agents;
        writer.Set(JsonValue.Create("v"), "demo", "value");
        // 未 Save 前缓存根不被污染。
        Assert.Null(SharedConfig.AgentsReadOnly.GetString("demo", "value"));
        Assert.True(writer.Save());
        Assert.Equal("v", SharedConfig.AgentsReadOnly.GetString("demo", "value"));
        Assert.NotSame(SharedConfig.Agents, SharedConfig.Agents);
    }

    [Fact]
    public void Agents_Invalidate_Cache_Forces_Reload_Even_Same_Length()
    {
        var path = PathOf("agents.json");
        File.WriteAllText(path, "{\"ui\":{\"mode\":\"aaaa\"}}");
        Assert.Equal("aaaa", SharedConfig.AgentsReadOnly.GetString("ui", "mode"));
        File.WriteAllText(path, "{\"ui\":{\"mode\":\"bbbb\"}}");
        // 同一毫秒 tick 内等长改写：ReloadAgents 显式失效后必须读到新值。
        SharedConfig.InvalidateAgentsCache();
        Assert.Equal("bbbb", SharedConfig.AgentsReadOnly.GetString("ui", "mode"));
    }

    [Fact]
    public void Agents_Hash_Matches_Disk_And_CacheDisabled_Path()
    {
        var path = PathOf("agents.json");
        Assert.Equal("missing", SharedConfig.AgentsHash);
        Assert.Equal("missing", SharedConfig.ComputeAgentsHashFromDisk());
        File.WriteAllText(path, "{\"ui\":{\"enabled\":true}}");
        Assert.Equal(SharedConfig.ComputeAgentsHashFromDisk(), SharedConfig.AgentsHash);
        Assert.Matches("^[0-9a-f]{16}$", SharedConfig.AgentsHash);
        try
        {
            SharedConfig.AgentsCacheEnabledForTest = false;
            Assert.Equal(SharedConfig.ComputeAgentsHashFromDisk(), SharedConfig.AgentsHash);
            Assert.True(SharedConfig.AgentsReadOnly.GetBool("ui", "enabled"));
            Assert.Null(SharedConfig.AgentsReadOnly.GetString("missing", "key"));
        }
        finally
        {
            SharedConfig.AgentsCacheEnabledForTest = true;
        }
    }

    [Fact]
    public void Agents_SaveFailure_Does_Not_Change_Cache()
    {
        var path = PathOf("agents.json");
        Directory.CreateDirectory(path); // 目录占住 agents.json：保存换名失败
        Assert.Null(SharedConfig.AgentsReadOnly.GetString("demo", "value"));
        var writer = SharedConfig.Agents;
        writer.Set(JsonValue.Create("v"), "demo", "value");
        Assert.False(writer.Save());
        Assert.Contains("Write failed", writer.SaveFailureText);
        // 写盘失败不改缓存：读者仍看到缓存里的空根。
        Assert.Null(SharedConfig.AgentsReadOnly.GetString("demo", "value"));
    }

    [Fact]
    public void Save_Invalidates_AutoContinue_Cache()
    {
        var autoPath = PathOf("auto-continue.json");
        File.WriteAllText(autoPath, "{\"pattern\":\"aaaa\"}");
        SharedConfig.InvalidateAutoContinueCache();
        var first = SharedConfig.AutoContinue;
        Assert.Equal("aaaa", first.GetString("pattern"));
        Assert.NotSame(first.Root, SharedConfig.AutoContinue.Root);

        // 等长改写并回填 mtime：stat 键（长度 / mtime）不变，Save 路径必须让缓存失效后重读。
        var mtime = File.GetLastWriteTimeUtc(autoPath);
        File.WriteAllText(autoPath, "{\"pattern\":\"bbbb\"}");
        File.SetLastWriteTimeUtc(autoPath, mtime);
        var writer = SharedConfig.Load("settings.json");
        writer.Set(JsonValue.Create("v"), "demo", "value");
        Assert.True(writer.Save());
        Assert.Equal("bbbb", SharedConfig.AutoContinue.GetString("pattern"));
        SharedConfig.InvalidateAutoContinueCache();
    }

    [Fact]
    public void AutoContinue_Returns_Independent_Clone_And_UnSaved_Set_Does_Not_Leak()
    {
        var autoPath = PathOf("auto-continue.json");
        File.WriteAllText(autoPath, "{\"pattern\":\"aaaa\"}");
        SharedConfig.InvalidateAutoContinueCache();

        var reader = SharedConfig.AutoContinue;
        var writer = SharedConfig.AutoContinue;
        Assert.Equal("aaaa", reader.GetString("pattern"));
        Assert.NotSame(reader.Root, writer.Root);
        writer.Set(JsonValue.Create("bbbb"), "pattern");
        // 未 Save 前不得污染缓存根，也不得影响其他读方。
        Assert.Equal("aaaa", SharedConfig.AutoContinue.GetString("pattern"));
        Assert.Equal("aaaa", reader.GetString("pattern"));
        Assert.Contains("aaaa", File.ReadAllText(autoPath), StringComparison.Ordinal);

        Assert.True(writer.Save());
        Assert.Equal("bbbb", SharedConfig.AutoContinue.GetString("pattern"));
        SharedConfig.InvalidateAutoContinueCache();
    }

    [Fact]
    public void AutoContinue_Corrupt_File_Is_Not_Cached_And_Save_Refuses()
    {
        var autoPath = PathOf("auto-continue.json");
        File.WriteAllText(autoPath, "not json");
        SharedConfig.InvalidateAutoContinueCache();

        // 隔离成功：首次读标 IsCorrupt，Save 拒绝覆盖，损坏内容保留在隔离副本里。
        var first = SharedConfig.AutoContinue;
        Assert.True(first.IsCorrupt);
        Assert.NotNull(first.QuarantinedPath);
        Assert.True(File.Exists(first.QuarantinedPath!));
        first.Set(JsonValue.Create("x"), "demo", "value");
        Assert.False(first.Save());
        Assert.Contains("corrupt", first.SaveFailureText);

        // 隔离被占住（原文件无法改名）：第二次读不得命中「空根 + isCorrupt:false」的缓存。
        File.WriteAllText(autoPath, "not json");
        SharedConfig.InvalidateAutoContinueCache();
        using (var blocker = new FileStream(autoPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var second = SharedConfig.AutoContinue;
            Assert.True(second.IsCorrupt);
            Assert.Null(second.QuarantinedPath);
            var third = SharedConfig.AutoContinue;
            Assert.True(third.IsCorrupt);
            Assert.False(third.Save());
            Assert.Equal("not json", File.ReadAllText(autoPath));
        }
        SharedConfig.InvalidateAutoContinueCache();
    }
}
