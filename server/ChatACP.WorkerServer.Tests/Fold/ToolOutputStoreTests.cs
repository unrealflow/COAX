using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>工具正文的完整保留：超过内存上限落盘，读取回填原始正文，释放时清理临时文件。</summary>
public sealed class ToolOutputStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "coax-tool-output-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task KeepsSmallTextInMemory()
    {
        using var store = new ToolOutputStore(memoryLimit: 16, directory: _directory);
        var text = "small output";
        store.Set(text);
        Assert.False(store.IsSpilled);
        Assert.Equal(text.Length, store.Length);
        Assert.Equal(text, store.InMemoryText);
        Assert.Equal(text, await store.ReadAsync());
    }

    [Fact]
    public async Task SpillsLargeTextAndReadsItBack()
    {
        using var store = new ToolOutputStore(memoryLimit: 16, directory: _directory);
        var text = string.Concat(Enumerable.Repeat("0123456789", 4000)) + "\nLAST-LINE";
        store.Set(text);

        Assert.True(store.IsSpilled);
        Assert.Equal("", store.InMemoryText);
        Assert.Equal(text.Length, store.Length);
        Assert.Equal(text, await store.ReadAsync());
    }

    [Fact]
    public async Task ReplacingSpilledTextKeepsTheSameFile()
    {
        using var store = new ToolOutputStore(memoryLimit: 4, directory: _directory);
        var first = new string('f', 40_000);
        var second = new string('s', 45_000);
        await store.SetAsync(first);
        var files = Directory.GetFiles(_directory);
        await store.SetAsync(second);
        Assert.Equal(files.Length, Directory.GetFiles(_directory).Length);
        Assert.Equal(second, await store.ReadAsync());
    }

    [Fact]
    public async Task Dispose_Schedules_Spill_Delete_After_Pending_Write()
    {
        var store = new ToolOutputStore(memoryLimit: 4, directory: _directory);
        await store.SetAsync(new string('q', 40_000));
        Assert.True(store.IsSpilled);
        store.Dispose();
        Assert.False(store.IsSpilled);
        // 删除挂在写任务之后（不在 UI 线程同步等待）：轮询等后台删除落地。
        for (var i = 0; i < 80; i++)
        {
            if (!Directory.Exists(_directory) || Directory.GetFiles(_directory).Length == 0) break;
            await Task.Delay(25);
        }
        Assert.Empty(Directory.Exists(_directory) ? Directory.GetFiles(_directory) : []);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory)) return;
        var full = Path.GetFullPath(_directory);
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(full).StartsWith("coax-tool-output-tests-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("refusing to delete outside the test temp directory: " + full);
        }
        Directory.Delete(full, recursive: true);
    }
}
