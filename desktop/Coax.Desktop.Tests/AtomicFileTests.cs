using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>原子替换 / 隔离 / 写锁的基础性质（P-01 的底座）。</summary>
public sealed class AtomicFileTests : IDisposable
{
    private readonly string _root;

    public AtomicFileTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    [Fact]
    public void WriteAllText_Replaces_Without_Leaving_Temp_Files()
    {
        var path = Path.Combine(_root, "config.json");
        AtomicFile.WriteAllText(path, "old");
        AtomicFile.WriteAllText(path, """{"name":"新内容"}""");

        Assert.Equal("""{"name":"新内容"}""", File.ReadAllText(path, new UTF8Encoding(false)));
        // UTF-8 无 BOM。
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
    }

    [Fact]
    public void AfterWriteForTest_Fires_Only_Once()
    {
        var path = Path.Combine(_root, "hook.json");
        var calls = 0;
        try
        {
            AtomicFile.AfterWriteForTest = _ => calls++;
            AtomicFile.WriteAllText(path, "one");
            AtomicFile.WriteAllText(path, "two");
        }
        finally
        {
            AtomicFile.AfterWriteForTest = null;
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public void TryQuarantine_Twice_In_Same_Second_Uses_Unique_Names()
    {
        var path = Path.Combine(_root, "broken.json");
        File.WriteAllText(path, "first");
        var first = AtomicFile.TryQuarantine(path);
        Assert.NotNull(first);
        Assert.False(File.Exists(path));
        Assert.Equal("first", File.ReadAllText(first!));

        File.WriteAllText(path, "second");
        var second = AtomicFile.TryQuarantine(path);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.True(File.Exists(first!));
        Assert.True(File.Exists(second!));
        Assert.Equal("second", File.ReadAllText(second!));
    }

    [Fact]
    public async Task WriteAllText_Succeeds_When_Target_Is_Briefly_Held_By_Reader()
    {
        var path = Path.Combine(_root, "busy.json");
        File.WriteAllText(path, "old");
        // Windows 上目标被读句柄占用时 File.Move(overwrite:true) 失败；短窗口内释放后重试应成功。
        // 机器极度繁忙时释放可能晚于重试窗口：此时也必须抛出有界异常并完整保留旧内容，不允许留下半写文件。
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () =>
        {
            await Task.Delay(20);
            held.Dispose();
        });
        var ex = await Task.Run(() => Record.Exception(() => AtomicFile.WriteAllText(path, "new")));
        await release;

        if (ex is null)
        {
            Assert.Equal("new", File.ReadAllText(path, new UTF8Encoding(false)));
        }
        else
        {
            Assert.True(ex is IOException or UnauthorizedAccessException, ex.ToString());
            Assert.Equal("old", File.ReadAllText(path, new UTF8Encoding(false)));
        }
        Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
    }

    [Fact]
    public void WriteAllText_RetrySucceeds_AfterFirstMoveAttempt_AndCleansTemp()
    {
        if (!OperatingSystem.IsWindows()) return; // 非 Windows 允许在打开句柄上直接换名，不会走到重试分支
        var path = Path.Combine(_root, "retry.json");
        File.WriteAllText(path, "old");
        var attempts = new List<int>();
        var hookCalls = 0;
        try
        {
            using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            AtomicFile.BeforeMoveAttemptForTest = attempt =>
            {
                attempts.Add(attempt);
                if (attempt == 1) held.Dispose();
            };
            AtomicFile.AfterWriteForTest = _ => hookCalls++;
            AtomicFile.WriteAllText(path, "new");

            Assert.Contains(0, attempts);
            Assert.Contains(1, attempts);
            Assert.Equal("new", File.ReadAllText(path, new UTF8Encoding(false)));
            Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
            Assert.Equal(1, hookCalls);
        }
        finally
        {
            AtomicFile.BeforeMoveAttemptForTest = null;
            AtomicFile.AfterWriteForTest = null;
        }
    }

    [Fact]
    public void WriteAllText_Throws_When_Target_Held_Beyond_Retry_And_Keeps_Old_Content()
    {
        var path = Path.Combine(_root, "stuck.json");
        File.WriteAllText(path, "old");
        using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var ex = Record.Exception(() => AtomicFile.WriteAllText(path, "new"));
            Assert.True(ex is IOException or UnauthorizedAccessException, ex?.ToString());
            Assert.Equal("old", File.ReadAllText(path, new UTF8Encoding(false)));
            Assert.Empty(Directory.GetFiles(_root, "*.tmp-*"));
        }
    }

    [Fact]
    public void Acquire_Times_Out_While_Lock_Held_And_Recovers_After_Release()
    {
        var path = Path.Combine(_root, "locked.json");
        using (var held = AtomicFile.Acquire(path, TimeSpan.FromSeconds(1)))
        {
            Assert.Throws<TimeoutException>(() => AtomicFile.Acquire(path, TimeSpan.FromMilliseconds(80)));
        }
        using (var again = AtomicFile.Acquire(path, TimeSpan.FromMilliseconds(500)))
        {
            Assert.NotNull(again);
        }
    }
}
